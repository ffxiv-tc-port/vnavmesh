using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Components;
using Dalamud.Interface.Utility.Raii;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

namespace Navmesh;

public class Config
{
    private const int _version = 1;

    public bool AutoLoadNavmesh = true;
    public bool EnableDTR = true;
    public bool ShowQueryStatusInDTR = true;
    // 資訊列點擊動作（DTRProvider）；預設＝以前的行為（左右鍵都開關主視窗）。
    public DtrClickAction DtrLeftClickIdle = DtrClickAction.ToggleMainWindow;
    public DtrClickAction DtrLeftClickMoving = DtrClickAction.ToggleMainWindow;
    public DtrClickAction DtrRightClick = DtrClickAction.ToggleMainWindow;
    public bool AlignCameraToMovement;
    public float AlignCameraHeight = -15;
    public bool ShowWaypoints;
    public bool ShortenPaths = true;
    public bool FastFlyPaths = true;
    // 飛行搜尋調校（NavmeshQuery.FlyPathTuning）：開關關著時下面三個值全部不讀。
    public bool FlyPathTuning;
    public float FlyHeuristicWeight = 1.5f;
    public float FlyRaycastRange = 25;
    public int FlyMaxSteps = 200000;
    public bool FlyMeshFallback;
    public bool FlyStringPull = true;
    // 高空路線（NavmeshQuery.FlyHighRoute）：開關關著時下面兩個值不讀。
    public bool FlyHighRoute = true;
    public float FlyHighRouteMargin = 10;
    public float FlyHighRouteMaxDetour = 25;
    public bool CancelMoveOnUserInput;
    public bool StopOnStuck = false;
    // 🔑 3.0 是同一個換算：0.05 碼/幀 × 60 fps = 3.0 碼/秒，也就是這條判定在改成「每秒」
    //    之前實際使用了很久的那個行為。
    // ⚠️ 這是**改預設值**：既有使用者的設定檔裡已經有 StuckTolerance 這個鍵（Config.Load
    //    逐鍵 SetValue），所以他們的值**不會被改動**，只有全新安裝吃得到。
    //    另外 StopOnStuck 出廠是關的 ⇒ 這個值只影響「自己把它打開、又沒動過滑桿」的人。
    public float StuckTolerance = 3f;
    public int StuckTimeoutMs = 500;
    public bool RetryOnStuck = true;
    public float RandomnessMultiplier = 1f;
    public int BuildMaxCores = 1;
    // 只刪現版永遠不會讀的快取檔（判準見 MeshCacheCleanup），所以預設開。
    public bool AutoCleanMeshCache = true;

    // 使用者停用的自訂捷徑（鍵＝territory + 兩端座標，見 CustomLinkTracker.MakeKey）；
    // 預設全開（空集合）。⚠️ 執行緒約定：網格建置（背景執行緒）只讀取這個欄位的參考；
    // UI 修改時必須整組替換成新的 HashSet（copy-on-write，見 CustomLinksUI.SetLinkEnabled），
    // 不可就地 Add/Remove，否則與背景讀取並行會壞。
    public HashSet<string> DisabledCustomLinks = [];

    // 曾在建置中觀察到的自訂捷徑目錄（含上次建置的預檢結果），僅供「自訂捷徑」分頁
    // 顯示；只在主執行緒讀寫（CustomLinksUI.Draw 併入 CustomLinkTracker 的新結果時更新）。
    public List<CustomLinkRecord> CustomLinkCatalog = [];

    // 依宇宙探索全服建設階段（CosmicProgress.DevGrade）自動略過尚未開通的自訂捷徑，
    // 使用者不必在「自訂捷徑」分頁一條一條手動取消勾選。關閉後只剩端點預檢把關
    // （見 NavmeshCustomization.LinkPoints／TryResolveLinkEndpoint）。
    public bool GateCustomLinksByDevGrade = true;

    // 向上跳躍連結（UpwardJumpLinks）：網格多產生跳上矮台的連結，只有 SimpleMove 會走；改了會重載網格（另存快取）。
    public bool UpwardJumpLinks;
    // 卡住自動重算（FollowPath.StepStuckRepath）：只對 SimpleMove 自己算的路徑；預設關＝行為不變。
    public bool AutoRepathOnStuck;
    // 越過即前進（FollowPath.PassedWaypoint）：預設關＝路徑點只看距離，行為不變。
    public bool AdvancePastWaypoints;
    // 水面游泳時自動潛水（FollowPath.StepAutoDive）：預設關＝行為不變。
    public bool AutoDiveFromSurface;

    private static readonly int realMaxCores = Environment.ProcessorCount;

    public event Action? Modified;

    public void NotifyModified() => Modified?.Invoke();

    // 🔴 經由 IPC 進來的設定變更**只改執行期的值，不寫進設定檔**。
    // 🔴🔴 這張表被三種執行緒碰：SetFromIPC 走 <b>IPC 端點＝呼叫端的執行緒</b>（沒有任何
    //    「一定在 Framework 執行緒」的保證）、DrawIPCOverrideMarker 每幀從繪製執行緒讀、
    //    Save() 從 Framework 執行緒 foreach 走訪。
    // 🔑 一律用 _ipcGate 保護；<b>鎖內絕不呼叫 ImGui、絕不做檔案 I/O</b> —— Save() 只在鎖內拍快照。
    [Newtonsoft.Json.JsonIgnore] private readonly Dictionary<string, bool> _ipcOverrides = [];
    [Newtonsoft.Json.JsonIgnore] private readonly object _ipcGate = new();

    public void SetAutoLoadNavmeshFromIPC(bool v) => SetFromIPC(ref AutoLoadNavmesh, v, nameof(AutoLoadNavmesh));
    public void SetEnableDTRFromIPC(bool v) => SetFromIPC(ref EnableDTR, v, nameof(EnableDTR));
    public void SetAlignCameraToMovementFromIPC(bool v) => SetFromIPC(ref AlignCameraToMovement, v, nameof(AlignCameraToMovement));

    private void SetFromIPC(ref bool field, bool value, string name)
    {
        // 只在第一次覆寫時記下使用者的值；之後 IPC 再怎麼改都不影響存檔內容。
        // 🔴 ContainsKey ＋ 索引指派是兩步，中間被插入就會把 IPC 的值當成「使用者的值」記下去。
        lock (_ipcGate)
        {
            if (!_ipcOverrides.ContainsKey(name))
                _ipcOverrides[name] = field;
        }
        field = value;
        // 🔴 刻意不呼叫 NotifyModified() —— 呼叫它就等於把 IPC 的值寫進設定檔。
    }

    // 使用者自己動了這個設定 ⇒ 他的選擇重新成為權威，丟掉 IPC 覆寫。
    public void ClearIPCOverride(string name)
    {
        lock (_ipcGate)
            _ipcOverrides.Remove(name);
    }

    // 有 IPC 覆寫在生效時，在該列右邊放一個灰字標記 ——「另一個外掛正在暫時改這個設定」
    // 本身要在列上看得見；tooltip 藏的是「為什麼」，不是「有沒有」。
    private void DrawIPCOverrideMarker(string name)
    {
        // 🔑 只有取值這一步進鎖；下面的 ImGui 呼叫全部在鎖外（鎖內呼叫外部程式碼會擴大死鎖面）。
        bool saved;
        bool has;
        lock (_ipcGate)
            has = _ipcOverrides.TryGetValue(name, out saved);
        if (!has)
            return;
        ImGui.SameLine();
        ImGui.TextDisabled("(IPC)");
        if (!ImGui.IsItemHovered())
            return;
        using var tooltip = ImRaii.Tooltip();
        ImGui.TextUnformatted("Another plugin changed this setting through IPC.".Loc());
        ImGui.TextUnformatted("The change only applies to the current session and is not written to your config file.".Loc());
        ImGui.TextUnformatted("Your saved value: ??".Loc(saved ? "ON" : "OFF"));
        ImGui.TextUnformatted("Toggle it here to make your own choice authoritative again.".Loc());
    }

    public void Draw()
    {
        if (ImGui.Checkbox("Automatically load/build navigation data when changing zones".Loc(), ref AutoLoadNavmesh))
        {
            ClearIPCOverride(nameof(AutoLoadNavmesh));
            NotifyModified();
        }
        DrawIPCOverrideMarker(nameof(AutoLoadNavmesh));
        if (ImGui.Checkbox("Enable DTR bar".Loc(), ref EnableDTR))
        {
            ClearIPCOverride(nameof(EnableDTR));
            NotifyModified();
        }
        DrawIPCOverrideMarker(nameof(EnableDTR));
        if (ImGui.Checkbox("Show detailed query status in DTR".Loc(), ref ShowQueryStatusInDTR))
            NotifyModified();
        using (ImRaii.PushIndent())
        {
            DtrActionCombo("DTR left click (not moving)".Loc(), ref DtrLeftClickIdle);
            DtrActionCombo("DTR left click (while moving)".Loc(), ref DtrLeftClickMoving);
            DtrActionCombo("DTR right click".Loc(), ref DtrRightClick);
        }
        if (ImGui.Checkbox("Align camera to movement direction".Loc(), ref AlignCameraToMovement))
        {
            ClearIPCOverride(nameof(AlignCameraToMovement));
            NotifyModified();
        }
        DrawIPCOverrideMarker(nameof(AlignCameraToMovement));
        using (ImRaii.Disabled(!AlignCameraToMovement))
        {
            ImGui.SetNextItemWidth(UiScale.Px(200));
            ImGui.SliderFloat("Camera height (degrees)".Loc(), ref AlignCameraHeight, -75, 75);
            if (ImGui.IsItemDeactivatedAfterEdit())
                NotifyModified();
        }
        if (ImGui.Checkbox("Show active waypoints".Loc(), ref ShowWaypoints))
            NotifyModified();
        CheckboxWithHelp("Jump up onto low ledges".Loc(), ref UpwardJumpLinks, "The walking navmesh also gets one-way links for jumping up onto ledges about 0.75 to 1.5 yalms high that cannot be walked up. Only routes started with move-to (SimpleMove, including other plugins that use it) take these links, and only when walking around is much longer; the character jumps once at the takeoff point and tries at most once more. Other plugins that ask for a path to follow themselves get the same routes as with this off. Changing this reloads the navmesh of the current area (the first time it is built again and saved as a separate cache file). Off = unchanged.".Loc());
        CheckboxWithHelp("Find shorter ground paths".Loc(), ref ShortenPaths, "Ground paths are also searched with two more accurate methods, and the shortest valid result is used. The chosen route is never longer than the previous method's, at the cost of a little extra computation per search. When the destination cannot be reached, the path heads for the closest reachable point right away instead of searching the whole area first. Turn this off to use only the previous method. Flying paths are not affected.".Loc());
        if (ImGui.CollapsingHeader("Flying pathfinding (advanced)###vnavFlyAdvanced".Loc()))
        {
            CheckboxWithHelp("Faster flying path search".Loc(), ref FastFlyPaths, "Flying paths are searched with a faster method: line-of-sight checks are deferred until they are needed, and the search is steered more directly toward the destination. Long flights that used to take several seconds to plan usually take well under a second now; the route may be slightly longer (usually under 1%, at most a few percent). When the destination is sealed off, the path still ends at the closest point found, after the same number of search steps as before but in less time. Turn this off to use only the previous method. Ground paths are not affected.".Loc());
            CheckboxWithHelp("Tune flying path search".Loc(), ref FlyPathTuning, "Uses the three values below for flying path searches (from a community fork). On large maps a flight that took seconds to plan usually takes a fraction of that, and a destination that cannot be reached is given up on after about a quarter of a second instead of about four; the route is usually 2-3% longer, occasionally up to about a fifth. Meant to be used with faster flying path search on: with the previous method the route can now and then cut through the edge of a rock, which that method already does occasionally. Off = the search is unchanged and the values below are ignored. Ground paths are not affected.".Loc());
            if (FlyPathTuning)
            {
                using var indent = ImRaii.PushIndent();
                SliderFloatWithHelp("Pull toward the destination (heuristic weight)".Loc(), ref FlyHeuristicWeight, 1f, 3f, "%.2f", "Higher = the search heads more directly for the destination and explores less, but the route may be longer. Without tuning the previous method uses 1 and the faster flying path search uses 1.1. Suggested: 1.5.".Loc());
                SliderFloatWithHelp("Line-of-sight check range during search (yalms)".Loc(), ref FlyRaycastRange, 0f, 100f, "%.0f", "How far the search may look for a straight shortcut while it runs. 0 = no limit (what is used without tuning). A long check walks every voxel on the line, which is where much of the time goes. Suggested: 25.".Loc());
                SliderIntWithHelp("Search step limit".Loc(), ref FlyMaxSteps, 10000, 1000000, "How many steps the search may take before it stops at the closest point found. 1000000 = what is used without tuning. A destination that cannot be reached at all always runs to this limit. Suggested: 200000.".Loc());
            }
            CheckboxWithHelp("Straighten flying paths".Loc(), ref FlyStringPull, "After a flying path is found, waypoints that can be skipped are removed: from each point the route goes straight to the farthest later point that is in clear line of sight (checked against the same flight map the search uses), stopping at the first point that is blocked. Points are only removed, so the route never gets longer, and the start, the end and whether the destination is reached stay the same. In tests on real maps paths usually lost about one point in eight and were up to about 1% shorter; with flying path search tuning on, paths had less than half as many points and were usually 1-2% shorter, occasionally up to about 14%. The extra planning time is about a millisecond at most. The climb-first high route is already straight and is not changed. Off = unchanged. Ground paths are not affected.".Loc());
            CheckboxWithHelp("When a flight cannot reach the destination, follow the walking route".Loc(), ref FlyMeshFallback, "When a flying path search stops short of the destination (for example flying out of an underground area whose exit leads away from the destination), the walking navmesh is asked for a route and the flight follows it, low along the ground, one short search per leg. If that route cannot be followed either, the path is the same as with this off: it stops at the closest point found. Only runs after the flying search has already failed, and usually costs under a tenth of a second more in that case (rarely close to a second). Each use writes one line to the log. Off = unchanged.".Loc());
            CheckboxWithHelp("When the sky above is clear, climb first and fly over obstacles".Loc(), ref FlyHighRoute, "Flights first climb (at most 45 degrees) to a height that clears everything along the way, fly straight across in the air, and descend near the destination, keeping well away from trees, rocks and walls. The usual search is used instead when something is directly above the start or the destination (under a tree, a roof, inside a cave, or at the map's height limit), while diving, when the distance is too short to climb and come back down, or when this route would be too much longer than the usual one. Each use writes one line to the log. Off = unchanged.".Loc());
            if (FlyHighRoute)
            {
                using var indent = ImRaii.PushIndent();
                SliderFloatWithHelp("Clearance around the flight (yalms)".Loc(), ref FlyHighRouteMargin, 2f, 30f, "%.0f", "While flying level, at least this much empty space is kept above, below and to both sides. Higher = flies higher and is less likely to scrape anything, but fewer flights can use the high route. Suggested: 10.".Loc());
                SliderFloatWithHelp("Use it only if at most this much longer (%)".Loc(), ref FlyHighRouteMaxDetour, 0f, 100f, "%.0f", "The high route is not used when it is more than this much longer than the usual route. When it is within this much of the straight-line distance it is used right away without running the usual search (so it cannot be more than this much longer than the usual route either). Suggested: 25.".Loc());
            }
        }
        if (ImGui.Checkbox("Cancel current path on player movement input".Loc(), ref CancelMoveOnUserInput))
            NotifyModified();
        if (ImGui.Checkbox("Stop pathing when stuck".Loc(), ref StopOnStuck))
            NotifyModified();
        CheckboxWithHelp("Re-plan from here when stuck".Loc(), ref AutoRepathOnStuck, "When a move-to route (SimpleMove, including other plugins that use it) makes no progress for 2.5 seconds, a new route is planned from where you are; the old route keeps going until the new one is ready. At most 3 times for the same destination, then it gives up and the route stays as it is. Routes sent by other plugins with Path.MoveTo are never re-planned. If \"Stop pathing when stuck\" is on, it stops the route first and this does nothing. Off = unchanged.".Loc());

        SliderIntWithHelp("Max cores used during mesh build".Loc(), ref BuildMaxCores, -8, realMaxCores, "0 = use all available; positive number = use that many cores; negative number = leave that many cores idle".Loc());

        if (StopOnStuck)
        {
            // 🔑 下限 0.05、對數刻度，理由是**讓每一個實際存在的值都拉得到**：
            //    舊設定檔（以及所有沒動過這一格的舊使用者）存的是 0.05，
            //    而舊滑桿的下限是 0.5 ⇒ 那些人一旦碰到滑桿就跳到 0.5，再也回不去原本的值。
            //    線性刻度在 0.05~3 之間對小數值完全沒有解析度，所以用 Logarithmic。
            ImGui.SliderFloat("Stuck tolerance (yalms/second)".Loc(), ref StuckTolerance, 0.05f, 3f, "%.2f", ImGuiSliderFlags.Logarithmic);
            if (ImGui.IsItemDeactivatedAfterEdit())
                NotifyModified();
            if (ImGui.IsItemHovered())
                CustomLinksUI.WrappedTooltip("The minimum speed, in yalms per second, the object must maintain to avoid being considered stuck.".Loc());
            ImGuiComponents.HelpMarker("Speed below which you count as stuck, in yalms per second. Default 3 (about half of normal running speed). Values below ~0.5 mean the character has to be completely frozen before this triggers.".Loc());

            ImGui.SliderInt("Stuck timeout (ms)".Loc(), ref StuckTimeoutMs, 100, 10_000);
            if (ImGui.IsItemDeactivatedAfterEdit())
                NotifyModified();
            if (ImGui.IsItemHovered())
                CustomLinksUI.WrappedTooltip("How long you can remain under the stuck threshold before stopping.".Loc());

            if (ImGui.Checkbox("Retry pathing after stop".Loc(), ref RetryOnStuck))
                NotifyModified();
            if (ImGui.IsItemHovered())
                CustomLinksUI.WrappedTooltip("If enabled, the agent will attempt to re-path after being considered stuck.".Loc());
        }

        ImGui.SetNextItemWidth(UiScale.Px(200));
        ImGui.SliderFloat("Randomness Multiplier".Loc(), ref RandomnessMultiplier, 0f, 1.0f, "%.2f");
        if (ImGui.IsItemDeactivatedAfterEdit())
            NotifyModified();
        CheckboxWithHelp("Advance once a waypoint is passed".Loc(), ref AdvancePastWaypoints, "Besides reaching a waypoint, the route also moves on to the next one once you have gone past it (within about 1.2 yalms on the ground, 2.5 in the air), so a fast mount that overshoots a waypoint does not turn back to touch it. Not used for the destination, for turns sharper than 60 degrees, for jump points, shortcuts and fixed client paths, or while you are steering by hand. Applies to every route, including those sent by other plugins. Off = unchanged.".Loc());
        CheckboxWithHelp("Dive automatically when the route goes underwater".Loc(), ref AutoDiveFromSurface, "When you are swimming on the surface of water you can dive in, following a flying route (other plugins use flying routes for underwater destinations) whose next point is at least 1 yalm below you, vnavmesh does what pressing \"Flying/Diving: Descend\" does. At most 3 tries, 4.5 seconds apart; if you are still not diving after that, the path stops and a chat message tells you to dive yourself. Diving must already be unlocked on the character. Flying into the water from above and surfacing are handled by the game itself and are not affected. Off = unchanged.".Loc());
    }

    private static readonly DtrClickAction[] DtrActions = Enum.GetValues<DtrClickAction>();

    private static string DtrActionName(DtrClickAction a) => a switch
    {
        DtrClickAction.MoveToFlag => "Move to map flag".Loc(),
        DtrClickAction.PauseResume => "Pause / resume movement".Loc(),
        DtrClickAction.StopMovement => "Stop movement".Loc(),
        DtrClickAction.ReloadNavmesh => "Reload navmesh".Loc(),
        _ => "Open / close main window".Loc(),
    };

    private void DtrActionCombo(string label, ref DtrClickAction value)
    {
        ImGui.SetNextItemWidth(UiScale.Px(200));
        using (var combo = ImRaii.Combo(label, DtrActionName(value)))
        {
            if (combo)
            {
                foreach (var a in DtrActions)
                {
                    if (ImGui.Selectable(DtrActionName(a), a == value) && a != value)
                    {
                        value = a;
                        NotifyModified();
                    }
                }
            }
        }
        if (value == DtrClickAction.PauseResume)
            ImGuiComponents.HelpMarker("Pausing turns off \"Allow movement\" while keeping the path; click again to resume. It is turned back on automatically when the path ends.".Loc());
    }

    // 勾選框＋說明圖示；改了就 NotifyModified。
    private void CheckboxWithHelp(string label, ref bool value, string help)
    {
        if (ImGui.Checkbox(label, ref value))
            NotifyModified();
        ImGuiComponents.HelpMarker(help);
    }

    // 滑桿放開才 NotifyModified，後接說明圖示。
    private void SliderFloatWithHelp(string label, ref float value, float min, float max, string format, string help)
    {
        ImGui.SetNextItemWidth(UiScale.Px(200));
        ImGui.SliderFloat(label, ref value, min, max, format);
        if (ImGui.IsItemDeactivatedAfterEdit())
            NotifyModified();
        ImGuiComponents.HelpMarker(help);
    }

    private void SliderIntWithHelp(string label, ref int value, int min, int max, string help)
    {
        ImGui.SetNextItemWidth(UiScale.Px(200));
        ImGui.SliderInt(label, ref value, min, max);
        if (ImGui.IsItemDeactivatedAfterEdit())
            NotifyModified();
        ImGuiComponents.HelpMarker(help);
    }

    public void Save(FileInfo file)
    {
        try
        {
            var payload = JObject.FromObject(this);
            // 把被 IPC 暫時覆寫的欄位換回使用者自己設定的值 —— 存檔內容永遠是使用者的選擇。
            // 🔴 鎖內只拍快照：直接 foreach 這張表，被 IPC 端點並行改動時會擲 InvalidOperationException，
            //    而那個例外會被下面的 catch 吞成「存檔失敗」——使用者的設定就這樣沒存到。
            KeyValuePair<string, bool>[] snapshot;
            lock (_ipcGate)
                snapshot = [.. _ipcOverrides];
            foreach (var (name, userValue) in snapshot)
                payload[name] = userValue;
            JObject jContents = new()
            {
                { "Version", _version },
                { "Payload", payload }
            };
            if (_backupOwed && File.Exists(file.FullName))
            {
                BackupUnreadable(file);
                if (_backupOwed)
                    throw new IOException("原檔還沒能備份，這次不覆寫");
            }
            // 先寫暫存檔再換名：寫到一半遊戲結束不會留下半截檔（半截檔下次載入會整份回預設）。
            Dalamud.Utility.FilesystemUtil.WriteAllTextSafe(file.FullName, jContents.ToString());
        }
        catch (Exception e)
        {
            Service.Log.Error($"Failed to save config to {file.FullName}: {e}");
        }
    }

    public void Load(FileInfo file)
    {
        // 載入設定檔＝重新確立「使用者的值」，任何殘留的 IPC 覆寫都作廢。
        lock (_ipcGate)
            _ipcOverrides.Clear();
        // 沒改過設定就不會有檔案：沿用預設值，不是錯誤。
        if (!file.Exists)
            return;
        try
        {
            var contents = File.ReadAllText(file.FullName);
            var json = JObject.Parse(contents);
            var version = (int?)json["Version"] ?? 0;
            if (json["Payload"] is JObject payload)
            {
                payload = ConvertConfig(payload, version);
                var thisType = GetType();
                foreach (var (f, data) in payload)
                {
                    var thisField = thisType.GetField(f);
                    if (thisField != null)
                    {
                        var value = data?.ToObject(thisField.FieldType);
                        if (value != null)
                        {
                            thisField.SetValue(this, value);
                        }
                    }
                }
            }
            else
            {
                Service.Log.Information($"[Config] {file.Name} 沒有 Payload 物件（格式不符），本次全部設定使用預設值。");
                BackupUnreadable(file);
            }
        }
        catch (Exception e)
        {
            Service.Log.Error($"Failed to load config from {file.FullName}: {e}");
            BackupUnreadable(file);
        }
    }

    private static bool _backupOwed;

    // 讀壞（部分載入或整檔回預設）的原檔在下一次存檔時會被整份覆寫 ⇒ 先複製一份。失敗只記錄、不擲，記在 _backupOwed 由 Save 補。
    // 使用者不改設定時同一份壞檔每次載入都會走到這裡 ⇒ 內容相同的備份只留一份（逐位元組比對，不看檔名時間）。
    private static void BackupUnreadable(FileInfo file)
    {
        _backupOwed = false;
        var backup = file.FullName + ".bad-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        try
        {
            var original = File.ReadAllBytes(file.FullName);
            if (file.Directory is { } dir)
            {
                foreach (var old in dir.EnumerateFiles(file.Name + ".bad-*"))
                {
                    if (old.Length == original.Length && File.ReadAllBytes(old.FullName).AsSpan().SequenceEqual(original))
                    {
                        Service.Log.Information($"[Config] 設定檔沒有完整讀進來；相同內容已備份過（{old.Name}），這次不再另存（之後改任何設定都會整份覆寫原檔）。");
                        return;
                    }
                }
            }
            File.Copy(file.FullName, backup, overwrite: false);
            Service.Log.Information($"[Config] 設定檔沒有完整讀進來，原檔已備份為 {Path.GetFileName(backup)}（之後改任何設定都會整份覆寫原檔）。");
        }
        catch (Exception ex)
        {
            Service.Log.Information($"[Config] 設定檔沒有完整讀進來，而且備份原檔失敗（{ex.GetType().Name}: {ex.Message}）；存檔前會再試一次，備份不成就不覆寫原檔。");
            _backupOwed = true;
        }
    }

    private static JObject ConvertConfig(JObject payload, int version)
    {
        return payload;
    }
}
