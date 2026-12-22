using Dalamud.Game.ClientState.Conditions;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;

namespace Navmesh.Movement;

// 路徑點 + 它所屬的連結種類。Type 決定走到這一點時要不要停下來等客戶端把固定路徑播完。
// 無參數種類的建構子沿用 AreaId.Default(= 全部位元),CheckCondition 對它一律回 false,
// 也就是「照一般走路處理」—— 從 IPC 進來的舊式 List<Vector3> 就是走這條。
public readonly record struct Waypoint(Vector3 Position, Navmesh.AreaId Type)
{
    public Waypoint(Vector3 Position) : this(Position, Navmesh.AreaId.Default) { }
}

public class FollowPath : IDisposable
{
    public bool MovementAllowed = true;
    public bool IgnoreDeltaY = false;
    public float Tolerance = 0.25f;
    public float DestinationTolerance = 0;

    // 🔴 上面兩個公開欄位（MovementAllowed / Tolerance）是**使用者的值**。
    // 🔑 真正驅動行為的是下面這兩個唯讀屬性：**租約值 ?? 使用者的值**。
    //    別的外掛改走租約端點之後，放約／逾時就自動還原，不需要任何人記得還。
    // 🔴 讀取端**全部**都必須走這兩個屬性 —— 漏掉任何一個讀取點，
    //    表現就是「租約壓著，但那條路徑照跑」＝壓制部分失效，而且完全靜默。
    public bool EffectiveMovementAllowed => MovementLeases.ResolveMovementAllowed(MovementAllowed);
    public float EffectiveTolerance => MovementLeases.ResolveTolerance(Tolerance);

    // 🔴 台服保險絲:等待客戶端固定路徑(宇宙快線／副本轉場)開始的逾時。
    // 上游用 ConditionFlag.Jumping61 與 Unknown101 判斷「客戶端正在把我搬過去」,那是
    // **國際服客戶端的觀察**;台服對不對得上無法離線證明。若對不上,ClientPath 那一點的
    // proceed 永遠是 false ⇒ 跟隨路徑會**停在出發點一動也不動**,而且完全沒有訊息。
    // ⇒ 假設不成立時的後果從「靜默卡死」變成「繞遠路 + 一行診斷」。
    private static readonly TimeSpan ClientPathWaitTimeout = TimeSpan.FromSeconds(15);
    private DateTime? _clientPathWaitSince;
    private bool _clientPathWaitReported;

    private IDalamudPluginInterface _dalamud;
    private NavmeshManager _manager;
    private OverrideCamera _camera = new();
    private OverrideMovement _movement = new();
    private DateTime _nextJump;

    // 向上跳躍連結（只在框架執行緒讀寫）：每一段（路徑陣列＋落點索引）最多跳 MaxUpwardJumpAttempts 次，用完交給卡住診斷。
    private const int MaxUpwardJumpAttempts = 2;
    private const long UpwardJumpRetryMs = 1000;
    private const float UpwardJumpLandedSlack = 0.3f;
    private Waypoint[]? _jumpPathAll;
    private int _jumpIndex;
    private int _jumpAttempts;
    private long _jumpLastMs;

    // 自動潛水（設定 AutoDiveFromSurface，只在框架執行緒讀寫）：判斷在 DiveGate、原生呼叫在 DiveTrigger。
    private readonly DiveTrigger _dive = new();
    private readonly DiveGate _diveGate = new();
    private bool _diveHealthReported;

    // 「路徑要飛但沒上坐騎」的診斷節流。這個分支每幀都會走到,無節流地寫 log 就是洗版。
    // 要使用者回報的診斷，寫 Information。
    private static readonly TimeSpan NeedMountLogInterval = TimeSpan.FromSeconds(10);
    private DateTime _lastNeedMountLog = DateTime.MinValue;

    // 停止診斷（只寫 log，不參與任何判斷）。Move 可能跑在 IPC 呼叫端執行緒；這些都是對齊的純量，
    // 與框架執行緒的讀寫交錯最多讓一行診斷的數字差一點，不影響行為。
    private long _pathStartTimestamp; // Stopwatch 時戳；0＝還沒有路徑開始過
    private long _pathStartDetourCalls;
    private long _pathStartAdditiveCalls;
    private int _pathFrames;
    private readonly IntervalLogGate _inputCancelGate = new(StopLog.IntervalMs);

    private Vector3? posPreviousFrame;

    private int _millisecondsWithNoSignificantMovement = 0;

    /// <summary>
    /// 目前的路徑點序列。<b>不可變</b>：消耗一個點＝換一個新的 <see cref="PathSnapshot"/> 上去，
    /// 從來不就地改動已經發佈出去的那一份。
    /// 🔑 參考型別的指派是原子的 ⇒ 任何讀者拿到的永遠是完整一致的一份，不會是半舊半新。
    /// </summary>
    private sealed class PathSnapshot : IReadOnlyList<Waypoint>
    {
        public static readonly PathSnapshot Empty = new([], 0, null, false);

        public readonly Waypoint[] All;
        public readonly int Consumed;
        /// <summary>送這條路徑的擁有者（帶 owner 的 IPC 端點給的字串）；null＝沒有擁有者（舊端點、指令、內部）。消耗路徑點與接續都沿用。</summary>
        public readonly string? Owner;
        /// <summary>SimpleMove 自己算的路徑（卡住自動重算只對它做）；Path.MoveTo 送來的是呼叫端自己的路線，不重算。消耗路徑點與接續都沿用。</summary>
        public readonly bool Replannable;

        private PathSnapshot(Waypoint[] all, int consumed, string? owner, bool replannable)
        {
            All = all;
            Consumed = consumed;
            Owner = owner;
            Replannable = replannable;
        }

        public static PathSnapshot Create(List<Waypoint> waypoints, string? owner, bool replannable)
            => waypoints.Count == 0 ? Empty : new([.. waypoints], 0, owner, replannable);

        /// <summary>直接接手 <paramref name="all"/>（呼叫端之後不可再改它）。</summary>
        public static PathSnapshot FromArray(Waypoint[] all, string? owner, bool replannable)
            => all.Length == 0 ? Empty : new(all, 0, owner, replannable);

        public int Count => All.Length - Consumed;

        /// <summary>剩下的第 <paramref name="index"/> 個路徑點（0 ＝ 隊首）。</summary>
        public Waypoint this[int index] => All[Consumed + index];

        /// <summary>終點（＝剩下的最後一個）。只在 <see cref="Count"/> &gt; 0 時有意義。</summary>
        public Waypoint Last => All[^1];

        /// <summary>吃掉隊首一個點。</summary>
        public PathSnapshot Advance() => Consumed + 1 >= All.Length ? Empty : new(All, Consumed + 1, Owner, Replannable);

        public List<Vector3> Positions()
        {
            var res = new List<Vector3>(Count);
            for (var i = Consumed; i < All.Length; ++i)
                res.Add(All[i].Position);
            return res;
        }

        public IEnumerator<Waypoint> GetEnumerator()
        {
            for (var i = Consumed; i < All.Length; ++i)
                yield return All[i];
        }

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private PathSnapshot _path = PathSnapshot.Empty;

    /// <summary>
    /// 目前剩下的路徑點。<b>回的是一份不可變快照</b>，拿到之後想怎麼走訪都安全，
    /// 也不會因為框架執行緒同時在消耗路徑點而變短。
    /// </summary>
    public IReadOnlyList<Waypoint> Waypoints => Volatile.Read(ref _path);

    /// <summary>還剩幾個路徑點。IPC 的 Path.IsRunning / Path.NumWaypoints 用這個。</summary>
    public int WaypointCount => Volatile.Read(ref _path).Count;

    /// <summary>剩下的路徑點座標。IPC 的 Path.ListWaypoints 用這個。</summary>
    public List<Vector3> WaypointPositions() => Volatile.Read(ref _path).Positions();

    /// <summary>目前路徑的擁有者；沒有路徑或路徑沒有擁有者回 null。任何執行緒可讀。</summary>
    public string? CurrentOwner => Volatile.Read(ref _path) is { Count: > 0 } p ? p.Owner : null;

    // -- 「路徑在跑卻沒有進展」診斷（見 WatchForStuck）------------------------------
    // 🔑 刻意**不**掛在 Service.Config.StopOnStuck 底下 —— 那個開關預設是 false，
    //    掛上去等於這份診斷對絕大多數使用者永遠不會跑。
    // 只在「本來就應該在動」的時候累計，排除條件見 WatchForStuck；計時與觸發判準見 ProgressStallWatch。
    private readonly ProgressStallWatch _stuckWatch = new();
    // 「路徑在跑但移動被關掉／被租約壓住」是另一種形狀：那種情況角色本來就不該動，
    // 卡住偵測會排除掉它，所以獨立計時、門檻放寬。
    private static readonly TimeSpan SuppressedReportThreshold = TimeSpan.FromSeconds(30);
    private DateTime? _suppressedSince;
    private DateTime _lastSuppressedReport = DateTime.MinValue;

    // IPC Path.NoProgressMs 的發佈值（Stopwatch 時戳，NoProgressGauge.NotCounting＝不計時）：框架執行緒每幀寫、任何執行緒讀。
    private long _noProgressAnchorTs;
    private long _lastHeldTs; // 只有框架執行緒讀寫

    /// <summary>參數：終點、是否飛行、終點容許距離、原路徑的擁有者（重試沿用）。</summary>
    public event Action<Vector3, bool, float, string?>? OnStuck;

    /// <summary>
    /// 卡住自動重算（框架執行緒）。參數：終點、是否飛行、終點容許距離、擁有者、要替換的路徑識別（交給 <see cref="MoveReplacing"/>）。
    /// 路徑不先停：新路線算好之前照走舊的，Path.IsRunning 不會中途變 false。
    /// </summary>
    public event Action<Vector3, bool, float, string?, object>? OnStuckRepath;
    private readonly StuckRepathGate _repathGate = new(); // 只在框架執行緒讀寫

    // -- 手動移動時讓位（租約選項，見 InputYieldGate）------------------------------
    // 以下全部只在框架執行緒讀寫，除了 _yieldingToInput（IPC Path.IsYieldingToInput 從呼叫端執行緒讀）。
    // 讓位期間路徑原封不動留著 ⇒ Path.IsRunning／NumWaypoints 照舊回「路徑還在」。
    private readonly InputYieldGate _inputYield = new();
    private Waypoint[]? _yieldPathAll; // 讓位所屬那條路徑；路徑被別人換掉就作廢
    private Task<List<Waypoint>>? _rejoinTask;
    private CancellationTokenSource? _rejoinCts;
    private int _rejoinAbsIndex;
    private long _rejoinStartedAt;
    private volatile bool _yieldingToInput;
    private const float DirectRejoinDistance = 3f; // 碼；接回點這麼近就直接走過去、不重新尋路
    private const long RejoinTimeoutMs = 10_000;

    private bool InputYieldActive => _inputYield.Yielding || _rejoinTask != null;

    /// <summary>正在為手動移動讓位（含停手後等接續路線算好）。可從任何執行緒讀。</summary>
    public bool IsYieldingToInput => _yieldingToInput;

    // entries in dalamud shared data cache must be reference types, so we use an array
    private readonly bool[] _sharedPathIsRunning;

    private const string _sharedPathTag = "vnav.PathIsRunning";

    public FollowPath(IDalamudPluginInterface dalamud, NavmeshManager manager)
    {
        _dalamud = dalamud;
        _sharedPathIsRunning = _dalamud.GetOrCreateData<bool[]>(_sharedPathTag, () => [false]);
        _manager = manager;
        _manager.OnNavmeshChanged += OnNavmeshChanged;
        OnNavmeshChanged(_manager.Navmesh, _manager.Query);
        Service.ClientState.Login += OnLogin;
        Service.ClientState.TerritoryChanged += OnTerritoryChanged;
    }

    public void Dispose()
    {
        UpdateSharedState(false);
        _dalamud.RelinquishData(_sharedPathTag);
        _manager.OnNavmeshChanged -= OnNavmeshChanged;
        Service.ClientState.Login -= OnLogin;
        Service.ClientState.TerritoryChanged -= OnTerritoryChanged;
        CancelRejoin();
        _camera.Dispose();
        _movement.Dispose();
    }

    // A path left over from before a relog/character-switch (e.g. interrupted mid-navigation)
    // otherwise survives Update()'s `player == null` early-return during the login transition
    // and resumes immediately toward the stale destination the instant the new character's
    // LocalPlayer becomes valid - fighting the player's own input (including jump) right at
    // login. Stop() also disables the movement/camera overrides, not just clearing Waypoints.
    private void OnLogin()
    {
        var cleared = WaypointCount;
        Stop();
        _movement.Enabled = _camera.Enabled = false;
        if (cleared > 0)
            ReportStop("登入或切換角色", false, cleared);
    }

    private void OnTerritoryChanged(ushort territory) => MovementLeases.ClearYieldOnInput($"換區（{territory}）");

    private void UpdateSharedState(bool isRunning) => _sharedPathIsRunning[0] = isRunning;

    public void Update(IFramework fwk)
    {
        // 每幀掃一次逾時的租約。🔑 不能只靠讀取端順便掃：讀取端只在路徑跑著時才會被走到，
        // 而「被壓著不動」正是最沒有讀取的狀態 ⇒ 逾時訊息會遲到很久甚至永遠不出現。
        MovementLeases.Sweep();

        var player = Service.ObjectTable.LocalPlayer;
        if (player == null)
        {
            ResetStuckWatch(); // 沒有角色時不累計「沒有進展」，否則登入/切角完成的那一刻會補噴一行
            return;
        }

        // 防護性早退:玩家昏迷(Unconscious)時不驅動移動/鏡頭,也不會走到下面的
        // ExecuteJump() —— 那支是直接呼叫原生的 ActionManager::UseAction,不在
        // OverrideMovement 的守衛範圍內(那裡只蓋 RMIWalk / RMIFly 兩個輸入 hook)。
        // 路徑點刻意不清掉:復活之後自己接著走完,昏迷期間只是「什麼都不做」。
        if (Service.Condition[ConditionFlag.Unconscious])
        {
            _movement.Enabled = _camera.Enabled = false;
            ResetStuckWatch(); // 昏迷期間不動是正常的
            return;
        }

        // 這一幀固定用同一個容許值（迴圈中途被別的執行緒改掉的話，
        // 同一幀內前後幾個路徑點會用不同的判定標準）。
        var tolerance = EffectiveTolerance;

        // 🔑 整幀只取一次路徑快照，之後全程用這份區域變數 —— 下半段的每一個判斷
        //    （剩幾個點、隊首在哪、終點在哪）因此一定描述同一份路徑。
        var started = Volatile.Read(ref _path);
        var path = started;
        var advancePast = Service.Config.AdvancePastWaypoints && !InputYieldActive;

        while (path.Count > 0)
        {
            var (a, areaId) = path[0];
            var b = player.Position;
            var c = posPreviousFrame ?? b;

            if (DestinationTolerance > 0 && (b - path.Last.Position).Length() <= DestinationTolerance)
            {
                path = PathSnapshot.Empty;
                break;
            }

            // 這一點屬於客戶端固定路徑 ⇒ 不看距離,改看遊戲狀態決定何時前進。
            if (CheckCondition(areaId, out var proceed))
            {
                if (proceed)
                {
                    ResetClientPathWait();
                    path = path.Advance();
                }
                else if (WaitedTooLongForClientPath(areaId))
                {
                    // 保險絲跳脫:放行這一點,退化成一般走路。
                    path = path.Advance();
                    continue;
                }

                break;
            }
            ResetClientPathWait();

            if (IgnoreDeltaY)
            {
                a.Y = 0;
                b.Y = 0;
                c.Y = 0;
            }

            if (DistanceToLineSegment(a, b, c) > tolerance && !(advancePast && PassedWaypoint(path, player.Position)))
                break;

            path = path.Advance();
        }

        // 路徑點只在上面那個迴圈裡被消耗，所以發佈點放這裡就蓋得到 Update 的所有分支
        //（包含下面 need-mount / 使用者輸入 / OnStuck 三個中途 return）。
        // 🔴 條件式發佈：這一幀進行到一半時，別的執行緒（Path.MoveTo / Path.Stop）可能已經
        //    整份換掉了 _path。那時我們手上這份是舊路徑的後綴，寫回去等於把對方的新路徑吃掉。
        //    CompareExchange 讓「對方後來居上」這件事變成：我們這一幀的消耗作廢、對方的路徑留著。
        if (!ReferenceEquals(path, started))
            Interlocked.CompareExchange(ref _path, path, started);
        WatchForStuck(path, player.Position, tolerance);

        if (path.Count == 0)
        {
            if (InputYieldActive)
                EndInputYield("路徑已清空（抵達終點、被停止或換區）");
            _repathGate.Reset();
            posPreviousFrame = player.Position;
            _movement.Enabled = _camera.Enabled = false;
            _camera.SpeedH = _camera.SpeedV = default;
            _movement.DesiredPosition = player.Position;
            UpdateSharedState(false);
        }
        else
        {
            // 讓位中角色不動是使用者造成的，不算卡住。
            if (InputYieldActive)
            {
                _millisecondsWithNoSignificantMovement = 0;
            }
            else if (Service.Config.StopOnStuck && posPreviousFrame.HasValue)
            {
                float delta = fwk.UpdateDelta.Milliseconds / 1000f;
                float distance = Vector3.Distance(player.Position, posPreviousFrame.Value) / delta;
                if (distance <= Service.Config.StuckTolerance)
                {
                    _millisecondsWithNoSignificantMovement += fwk.UpdateDelta.Milliseconds;
                }
                else
                {
                    _millisecondsWithNoSignificantMovement = 0;
                }

                if (_millisecondsWithNoSignificantMovement >= Service.Config.StuckTimeoutMs)
                {
                    var destination = path.Last.Position;
                    var owner = path.Owner;
                    // 既有的「卡住就停下」機制(預設關閉)。不留痕跡的話，使用者看到的只是路徑忽然被清掉、外掛重新規劃一次。
                    Service.Log.Information(
                        $"[vnav卡住診斷] 既有的 StopOnStuck 機制觸發：連續 {_millisecondsWithNoSignificantMovement} 毫秒"
                      + $"的速度低於 {Service.Config.StuckTolerance:f2} 碼/秒(門檻 {Service.Config.StuckTimeoutMs} 毫秒)，"
                      + $"已停止跟隨並清空剩餘的 {path.Count} 個路徑點。目前位置 {player.Position:f1}，終點 {destination:f1}。"
                      + $"⇒ 接下來會不會自動重算路徑，取決於設定裡的「停止後重試」(目前 {(Service.Config.RetryOnStuck ? "開" : "關")})。");
                    Stop();
                    OnStuck?.Invoke(destination, !IgnoreDeltaY, DestinationTolerance, owner);
                    return;
                }
            }

            posPreviousFrame = player.Position;
            ++_pathFrames;

            if (UpdateInputYield(ref path, player.Position))
                return;

            OverrideAFK.ResetTimers();
            _movement.Enabled = EffectiveMovementAllowed;
            _movement.DesiredPosition = path[0].Position;
            if (_movement.DesiredPosition.Y > player.Position.Y && !Service.Condition[Dalamud.Game.ClientState.Conditions.ConditionFlag.InFlight] && !Service.Condition[Dalamud.Game.ClientState.Conditions.ConditionFlag.Diving] && !IgnoreDeltaY) //Only do this bit if on a flying path
            {
                // walk->fly transition (TODO: reconsider?)
                if (Service.Condition[Dalamud.Game.ClientState.Conditions.ConditionFlag.Mounted])
                    ExecuteJump(); // Spam jump to take off
                else
                {
                    // 🔴 vnavmesh 不會替使用者上坐騎。艦隊裡多個消費端會傳 fly:true 卻不自己召喚坐騎，
                    // 這條分支因此是實務上最常見的「不會動」來源 ⇒ 仍然停住，但留一行診斷。
                    ReportNeedMount(player.Position.Y, path.Count);
                    _movement.Enabled = false; // Don't move, since it'll just run on the spot
                    return;
                }
            }

            if (Service.Config.AutoDiveFromSurface && StepAutoDive(path, player.Position))
                return;

            if (Service.Config.AutoRepathOnStuck && path.Replannable)
                StepStuckRepath(path, player.Position);
            else
                _repathGate.Reset();

            if (IgnoreDeltaY && _movement.Enabled && path.Consumed > 0 && path.All[path.Consumed - 1].Type == Navmesh.AreaId.UpwardJump)
                TryUpwardJump(path, player.Position);

            _camera.Enabled = Service.Config.AlignCameraToMovement;
            _camera.SpeedH = _camera.SpeedV = 360.Degrees();
            _camera.DesiredAzimuth = Angle.FromDirectionXZ(_movement.DesiredPosition - player.Position) + 180.Degrees();
            _camera.DesiredAltitude = Service.Config.AlignCameraHeight.Degrees();
        }
    }

    // 回傳「這一點要不要交給遊戲狀態決定」;true 代表本點屬於客戶端固定路徑,
    // 此時 proceed 才是「現在可以前進了嗎」。false 代表照一般走路的距離判斷處理。
    private static bool CheckCondition(Navmesh.AreaId areaId, out bool proceed)
    {
        proceed = false;

        switch (areaId)
        {
            case Navmesh.AreaId.Warp:
                // TODO: 以太之光傳送尚未實作
                return false;
            case Navmesh.AreaId.ClientPath:
                // 61 是多數副本的 clientpath,101 是宇宙快線
                proceed = Service.Condition.Any(ConditionFlag.Jumping61, ConditionFlag.Unknown101);
                return true;
            case Navmesh.AreaId.ClientPathEnd:
                // 這裡也要判:否則「連續兩段 clientpath」的路徑會提早結束(宇宙探索很常見)
                proceed = !Service.Condition.Any(ConditionFlag.Jumping61, ConditionFlag.Unknown101);
                return true;
            default:
                return false;
        }
    }

    private void ResetClientPathWait()
    {
        _clientPathWaitSince = null;
        _clientPathWaitReported = false;
    }

    // 見 ClientPathWaitTimeout 的說明:等太久就放行,並把當下真正亮著的 ConditionFlag 印出來。
    // ⚠️ 只對 ClientPath(出發點)計時。ClientPathEnd 的等待長度是「這趟纜車開多久」,
    //    沒有合理的上限;而且旗標判斷若整個對不上,ClientPathEnd 的 !Any(...) 會立刻成立,
    //    根本不會卡住 —— 會卡死的只有出發點這一側。
    private bool WaitedTooLongForClientPath(Navmesh.AreaId areaId)
    {
        if (areaId != Navmesh.AreaId.ClientPath)
            return false;

        var now = DateTime.Now;
        _clientPathWaitSince ??= now;
        if (now - _clientPathWaitSince.Value < ClientPathWaitTimeout)
            return false;

        if (!_clientPathWaitReported)
        {
            _clientPathWaitReported = true;
            var active = Enum.GetValues<ConditionFlag>().Distinct().Where(f => Service.Condition[f]).ToList();
            Service.Log.Information(
                $"[FollowPath] 等待客戶端固定路徑開始已超過 {ClientPathWaitTimeout.TotalSeconds:f0} 秒仍未觸發," +
                $"放行該路徑點並退回一般走路。目前亮著的 ConditionFlag:" +
                $"{(active.Count == 0 ? "(無)" : string.Join("、", active.Select(f => $"{f}({(int)f})")))}。" +
                $"⇒ 若台服的宇宙快線/副本轉場旗標不是 Jumping61(61) 或 Unknown101(101),正確值就在這份清單裡。");
        }
        ResetClientPathWait();
        return true;
    }

    // 「越過即前進」的路徑層級守門：終點、路徑第一點（沒有這一段的起點）、跳躍／捷徑／客戶端路徑的點都不套用。
    private bool PassedWaypoint(PathSnapshot path, Vector3 playerPos)
    {
        if (path.Count < 2 || path.Consumed == 0)
            return false;
        var start = path.All[path.Consumed - 1];
        var end = path[0];
        return IsPlainArea(start.Type) && IsPlainArea(end.Type)
            && WaypointPassGate.Passed(start.Position, end.Position, path[1].Position, playerPos, IgnoreDeltaY);
    }

    private static bool IsPlainArea(Navmesh.AreaId t) => t is Navmesh.AreaId.None or Navmesh.AreaId.Default;

    private static float DistanceToLineSegment(Vector3 v, Vector3 a, Vector3 b)
    {
        var ab = b - a;
        var av = v - a;

        if (ab.Length() == 0 || Vector3.Dot(av, ab) <= 0)
            return av.Length();

        var bv = v - b;
        if (Vector3.Dot(bv, ab) >= 0)
            return bv.Length();

        return Vector3.Cross(ab, av).Length() / ab.Length();
    }

    public void Stop()
    {
        UpdateSharedState(false);
        _millisecondsWithNoSignificantMovement = 0;
        // 🔴 Stop() 也會從 IPC 的 Path.Stop 進來，也就是**呼叫端的執行緒**。一次參考指派就
        //    同時完成「清空」與「對外發佈」，所以 Path.Stop 之後 Path.IsRunning 立刻回 false，
        //    不必等到下一幀。
        Volatile.Write(ref _path, PathSnapshot.Empty);
        ResetStuckWatch();
    }

    /// <summary>IPC Path.Stop：行為就是 <see cref="Stop"/>，另把呼叫端插件寫進 log。跑在呼叫端的執行緒。</summary>
    public void StopFromIpc()
    {
        var cleared = WaypointCount;
        Stop();
        // 刻意不記「本來就沒有路徑」的 Stop：有插件每幀呼叫，它什麼都沒停掉，記下來只是洗版加上每幀走訪堆疊。
        if (cleared > 0)
            ReportStop("IPC:Path.Stop", true, cleared);
    }

    /// <summary>
    /// IPC Path.StopIfOwner：只在目前路徑的擁有者正好是 <paramref name="owner"/>（序數比對）時清空，回是否清掉了。
    /// 跑在呼叫端的執行緒；用 CompareExchange 對「讀到的那一份」清空，期間被別人換上的新路徑不會被清掉。
    /// </summary>
    public bool StopIfOwner(string owner)
    {
        while (true)
        {
            var current = Volatile.Read(ref _path);
            if (current.Count == 0 || !string.Equals(current.Owner, owner, StringComparison.Ordinal))
                return false;
            if (!ReferenceEquals(Interlocked.CompareExchange(ref _path, PathSnapshot.Empty, current), current))
                continue; // 框架執行緒剛消耗一個點（同一個擁有者）或別人換了路徑：重讀再判
            UpdateSharedState(false);
            // 清空與寫共享旗標之間別人剛好換上新路徑：旗標要跟著它。
            if (WaypointCount > 0)
                UpdateSharedState(true);
            _millisecondsWithNoSignificantMovement = 0;
            ResetStuckWatch();
            ReportStop($"IPC:Path.StopIfOwner({owner})", true, current.Count);
            return true;
        }
    }

    /// <summary>/vnav stop（與資訊列的停止動作）：行為就是 <see cref="Stop"/>。很少下，沒有路徑也記一行。</summary>
    public void StopFromCommand(string source = "指令:vnav-stop")
    {
        var cleared = WaypointCount;
        Stop();
        ReportStop(source, true, cleared);
    }

    private double PathElapsedMs()
    {
        var start = Volatile.Read(ref _pathStartTimestamp);
        return start == 0 ? -1 : System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds;
    }

    // 先停再記：任何診斷失敗都不能讓停止少做或晚做。
    private void ReportStop(string reason, bool identifyCaller, int cleared)
    {
        try
        {
            var (plugin, asm) = identifyCaller ? StopLog.IdentifyCaller() : ("內部", "-");
            var body = StopDiagnostics.FormatStop(reason, plugin, asm, cleared, cleared > 0 ? PathElapsedMs() : -1);
            StopLog.Emit(reason + "|" + plugin, body);
        }
        catch (Exception ex)
        {
            Service.Log.Debug($"{StopDiagnostics.StopPrefix} 診斷失敗：{ex.Message}");
        }
    }

    /// <summary>
    /// 輸入取消／讓位／接續。回 <see langword="true"/>＝這一幀到此為止（已停止，或正在讓位）。
    /// 沒有任何租約要求讓位時，行為與舊的「偵測到輸入就 Stop」逐幀相同。框架執行緒。
    /// </summary>
    private bool UpdateInputYield(ref PathSnapshot path, Vector3 playerPos)
    {
        if (InputYieldActive && !ReferenceEquals(path.All, _yieldPathAll))
            EndInputYield("路徑被換成新的，改走新路徑");

        var cancelOnInput = Service.Config.CancelMoveOnUserInput;
        var userInput = _movement.UserInput;
        var yieldOption = cancelOnInput && (userInput || InputYieldActive) && MovementLeases.ResolveYieldOnInput();
        var now = Environment.TickCount64;
        var startedAt = _inputYield.StartedAt;
        var rejoined = false;

        switch (_inputYield.Step(now, cancelOnInput, yieldOption, userInput))
        {
            case InputYieldEvent.Cancel:
                EndInputYield(null);
                Stop();
                ReportInputCancel(path);
                return true;
            case InputYieldEvent.Started:
                CancelRejoin();
                _yieldPathAll = path.All;
                _yieldingToInput = true;
                Service.Log.Information(
                    $"[輸入讓位] 偵測到手動移動：暫停跟隨、路徑保留（剩 {path.Count} 個路徑點，終點 {path.Last.Position:f1}，Path.IsRunning 仍回 true）。"
                  + $"停手 {InputYieldGate.ResumeQuietMs} 毫秒後從目前位置接續，最長讓位 {InputYieldGate.MaxYieldMs / 1000} 秒。要求讓位的租約：{MovementLeases.DescribeYieldOnInput()}。");
                break;
            case InputYieldEvent.Expired:
                Service.Log.Information(
                    $"[輸入讓位] 讓位已滿 {InputYieldGate.MaxYieldMs / 1000} 秒（使用者一直在操作）：照舊停止並清掉剩下的 {path.Count} 個路徑點（Path.IsRunning 變 false）。"
                  + $"目前位置 {playerPos:f1}，終點 {path.Last.Position:f1}。要求讓位的租約：{MovementLeases.DescribeYieldOnInput()}。");
                EndInputYield(null);
                Stop();
                return true;
            case InputYieldEvent.Resumed:
            case InputYieldEvent.Revoked:
                BeginRejoin(path, playerPos, (now - startedAt) / 1000.0, yieldOption);
                rejoined = _rejoinTask == null;
                break;
        }

        if (_rejoinTask != null && PollRejoin(playerPos))
            rejoined = true;

        if (InputYieldActive)
        {
            // 讓位中：hook 照開以便偵測使用者何時停手，但不驅動移動與鏡頭。
            _movement.SuppressOverride = true;
            _movement.Enabled = EffectiveMovementAllowed;
            _camera.Enabled = false;
            return true;
        }

        _yieldingToInput = false;
        _movement.SuppressOverride = false;
        if (!rejoined)
            return false;

        // 接續可能換上了新的路徑陣列：這一幀剩下的部分改用它。
        path = Volatile.Read(ref _path);
        return path.Count == 0;
    }

    /// <summary>停手（或選項被撤銷）後接回原路徑：最近的路徑點夠近就直接走過去，否則從目前位置重新尋路到那一點。</summary>
    private void BeginRejoin(PathSnapshot path, Vector3 playerPos, double yieldedSeconds, bool stillRequested)
    {
        var barrier = path.Count - 1;
        for (var i = 0; i < path.Count; ++i)
            if (CheckCondition(path[i].Type, out _) || path[i].Type == Navmesh.AreaId.UpwardJump)
            {
                barrier = i;
                break;
            }

        var positions = new List<Vector3>(barrier + 1);
        for (var i = 0; i <= barrier; ++i)
            positions.Add(path[i].Position);
        var index = InputYieldGate.ChooseRejoinIndex(positions, barrier, playerPos, IgnoreDeltaY);
        var target = path[index].Position;
        var offset = target - playerPos;
        if (IgnoreDeltaY)
            offset.Y = 0;
        var distance = offset.Length();

        _yieldPathAll = path.All;
        _rejoinAbsIndex = path.Consumed + index;
        _rejoinStartedAt = Environment.TickCount64;

        var query = _manager.Query != null && distance > DirectRejoinDistance;
        Service.Log.Information(
            $"[輸入讓位] {(stillRequested ? $"停手 {InputYieldGate.ResumeQuietMs} 毫秒" : "讓位條件已撤銷（租約放開／設成關，或使用者關掉輸入取消）且沒在按")}，從目前位置 {playerPos:f1} 接續"
          + $"（讓位 {yieldedSeconds:f1} 秒；接回剩餘第 {index + 1}/{path.Count} 個路徑點，距離 {distance:f1} 碼，{(query ? "重新尋路接回" : "直接走過去")}）。"
          + $"要求讓位的租約：{MovementLeases.DescribeYieldOnInput()}。");

        if (query)
        {
            try
            {
                _rejoinCts = new CancellationTokenSource();
                _rejoinTask = _manager.QueryPath(playerPos, target, !IgnoreDeltaY, 0, _rejoinCts.Token);
                return;
            }
            catch (Exception ex)
            {
                _rejoinTask = null;
                _rejoinCts = null;
                Service.Log.Information($"[輸入讓位] 接續用的尋路無法開始（{ex.Message}），改為直接走向接回點。");
            }
        }

        InstallRejoin([]);
        _yieldPathAll = null;
    }

    /// <summary>回 <see langword="true"/>＝接續路線處理完了（已換上或放棄）。</summary>
    private bool PollRejoin(Vector3 playerPos)
    {
        var task = _rejoinTask!;
        if (!task.IsCompleted)
        {
            if (Environment.TickCount64 - _rejoinStartedAt < RejoinTimeoutMs)
                return false;
            Service.Log.Information($"[輸入讓位] 接續用的尋路超過 {RejoinTimeoutMs / 1000} 秒沒有結果，改為從 {playerPos:f1} 直接走向接回點。");
            CancelRejoin();
            InstallRejoin([]);
        }
        else
        {
            _rejoinTask = null;
            _rejoinCts = null;
            if (task.Status == TaskStatus.RanToCompletion && task.Result.Count > 0)
            {
                Service.Log.Debug($"[輸入讓位] 接續路線算好：{task.Result.Count} 個路徑點。");
                InstallRejoin([.. task.Result]);
            }
            else
            {
                var why = task.Status == TaskStatus.RanToCompletion ? "找不到路" : task.IsCanceled ? "被取消" : task.Exception?.GetBaseException().Message;
                Service.Log.Information($"[輸入讓位] 接續用的尋路沒有結果（{why}），改為從 {playerPos:f1} 直接走向接回點。");
                InstallRejoin([]);
            }
        }

        _yieldPathAll = null;
        return true;
    }

    // 把 prefix ＋ 原路徑從接回點起的剩餘部分換上去；原路徑已經被別人換掉就什麼都不做。
    private void InstallRejoin(Waypoint[] prefix)
    {
        var current = Volatile.Read(ref _path);
        if (!ReferenceEquals(current.All, _yieldPathAll) || current.Count == 0)
            return;

        var from = Math.Max(current.Consumed, _rejoinAbsIndex);
        if (current.Consumed > _rejoinAbsIndex)
            prefix = [];
        if (prefix.Length == 0 && from == current.Consumed)
            return;

        var all = new Waypoint[prefix.Length + current.All.Length - from];
        prefix.CopyTo(all, 0);
        Array.Copy(current.All, from, all, prefix.Length, current.All.Length - from);
        Interlocked.CompareExchange(ref _path, PathSnapshot.FromArray(all, current.Owner, current.Replannable), current);
    }

    private void CancelRejoin()
    {
        // 只 Cancel 不 Dispose：QueryPath 的 linked CTS 還掛著它的註冊。
        _rejoinCts?.Cancel();
        _rejoinCts = null;
        _rejoinTask = null;
    }

    private void EndInputYield(string? reason)
    {
        var was = InputYieldActive;
        _inputYield.Reset();
        CancelRejoin();
        _yieldPathAll = null;
        _yieldingToInput = false;
        _movement.SuppressOverride = false;
        if (was && reason != null)
            Service.Log.Information($"[輸入讓位] 讓位結束：{reason}。");
    }

    private static readonly (Dalamud.Game.ClientState.Keys.VirtualKey Key, string Name)[] MovementKeys =
    [
        (Dalamud.Game.ClientState.Keys.VirtualKey.W, "W"),
        (Dalamud.Game.ClientState.Keys.VirtualKey.A, "A"),
        (Dalamud.Game.ClientState.Keys.VirtualKey.S, "S"),
        (Dalamud.Game.ClientState.Keys.VirtualKey.D, "D"),
        (Dalamud.Game.ClientState.Keys.VirtualKey.Q, "Q"),
        (Dalamud.Game.ClientState.Keys.VirtualKey.E, "E"),
        (Dalamud.Game.ClientState.Keys.VirtualKey.UP, "↑"),
        (Dalamud.Game.ClientState.Keys.VirtualKey.DOWN, "↓"),
        (Dalamud.Game.ClientState.Keys.VirtualKey.LEFT, "←"),
        (Dalamud.Game.ClientState.Keys.VirtualKey.RIGHT, "→"),
        (Dalamud.Game.ClientState.Keys.VirtualKey.R, "R"),
        (Dalamud.Game.ClientState.Keys.VirtualKey.NUMLOCK, "NumLock"),
    ];

    // 框架執行緒。讀的是取消當下的輸入快照，不是 detour 取樣那一刻的；兩者最多差一幀。
    private void ReportInputCancel(PathSnapshot path)
    {
        try
        {
            var information = _inputCancelGate.TryPass(StopLog.NowMs, out var suppressed);
            var line = StopDiagnostics.FormatInputCancel(BuildInputCancelReport(path), information, suppressed);
            if (information)
                Service.Log.Information(line);
            else
                Service.Log.Debug(line);
        }
        catch (Exception ex)
        {
            Service.Log.Debug($"{StopDiagnostics.InputCancelPrefix} 診斷失敗：{ex.Message}");
        }
    }

    private unsafe InputCancelReport BuildInputCancelReport(PathSnapshot path)
    {
        var s = _movement.LastUserInputSample;
        var o = _movement.LastOverrideWrite;
        var startCalls = _pathStartDetourCalls;
        var r = new InputCancelReport
        {
            HasSample = s.Valid,
            Fly = s.Fly,
            Left = s.Left,
            Forward = s.Forward,
            Up = s.Up,
            Additive = s.Additive,
            GameReadsInput = s.GameReadsInput,
            SampleSeq = s.Seq,
            SampleBeforePathStart = s.Seq <= startCalls,
            HasOverride = o.Valid,
            OverrideFly = o.Fly,
            OverrideLeft = o.Left,
            OverrideForward = o.Forward,
            OverrideUp = o.Up,
            OverrideSeq = o.Seq,
            CallsSincePathStart = _movement.DetourCalls - startCalls,
            AdditiveCallsSincePathStart = _movement.AdditiveDetourCalls - _pathStartAdditiveCalls,
            MsSincePathStart = PathElapsedMs(),
            FramesSincePathStart = _pathFrames,
            Remaining = path.Count,
            InFlight = Service.Condition[ConditionFlag.InFlight],
            Mounted = Service.Condition[ConditionFlag.Mounted],
            Diving = Service.Condition[ConditionFlag.Diving],
            LeftStick = Service.GamepadState.LeftStick,
        };

        var keys = new KeyReading[MovementKeys.Length];
        for (var i = 0; i < MovementKeys.Length; ++i)
        {
            var (vk, name) = MovementKeys[i];
            keys[i] = new(name, Service.KeyState.IsVirtualKeyValid(vk) ? (sbyte)(Service.KeyState[vk] ? 1 : 0) : (sbyte)-1);
        }
        r.Keys = keys;

        // 位址解不出來時 CS 的包裝會擲例外，先判位址；判不到就留「?」。
        if (FFXIVClientStructs.FFXIV.Client.Game.Control.InputManager.Addresses.IsAutoRunning.Value != 0)
            r.AutoRun = (sbyte)(FFXIVClientStructs.FFXIV.Client.Game.Control.InputManager.IsAutoRunning() ? 1 : 0);
        if (FFXIVClientStructs.FFXIV.Client.Game.Control.InputManager.Addresses.GetMouseButtonHoldState.Value != 0)
            r.MouseButtons = (sbyte)((byte)*FFXIVClientStructs.FFXIV.Client.Game.Control.InputManager.GetMouseButtonHoldState() & 0x7F);
        return r;
    }

    // 路徑要飛、但玩家沒上坐騎 ⇒ 停在原地。這個方法每幀都會被呼叫,所以照本 repo 既有慣例
    //(OverrideMovement.OnDetourError)用時間戳節流,不引入新相依。
    private void ReportNeedMount(float currentY, int remaining)
    {
        var now = DateTime.UtcNow;
        if (now - _lastNeedMountLog < NeedMountLogInterval)
            return;
        _lastNeedMountLog = now;
        Service.Log.Information(
            $"[FollowPath] 這是一條飛行路徑,下一個路徑點比你高 {_movement.DesiredPosition.Y - currentY:f1} 公尺," +
            $"但你沒有騎乘坐騎,所以停在原地不動(剩餘路徑點 {remaining} 個)。" +
            $"⇒ vnavmesh 不會自動幫你上坐騎:請自己召喚坐騎起飛,移動就會繼續。");
    }

    // 「角色現在不該動」是正常的那些狀態。卡住偵測在這些狀態下不累計。
    private static bool InTransition =>
        Service.Condition[ConditionFlag.BetweenAreas]
        || Service.Condition[ConditionFlag.BetweenAreas51]
        || Service.Condition[ConditionFlag.WatchingCutscene]
        || Service.Condition[ConditionFlag.OccupiedInCutSceneEvent]
        || Service.Condition[ConditionFlag.Casting]
        || Service.Condition[ConditionFlag.Jumping61]
        || Service.Condition[ConditionFlag.Unknown101];

    // 任何執行緒可呼叫（Move／Stop／StopIfOwner 從 IPC 呼叫端進來）：只登記重設，
    // 真正歸零在框架執行緒的 WatchForStuck 開頭（見 ProgressStallWatch.Reset）。
    private void ResetStuckWatch()
    {
        _stuckWatch.Reset();
        Volatile.Write(ref _noProgressAnchorTs, NoProgressGauge.NotCounting);
    }

    private void PauseStuckWatch()
    {
        _stuckWatch.Pause();
        Volatile.Write(ref _noProgressAnchorTs, NoProgressGauge.NotCounting);
    }

    // 遊戲讓角色停著、會自己結束的狀態（詠唱、上下坐騎、被強制移動、被控制）。只用在 IPC Path.NoProgressMs，
    // 不併進 InTransition，卡住診斷 log 的行為不變。刻意不含一般跳躍：沒法起飛時每 100 毫秒連跳，含了就永遠判不出卡住。
    private static bool HeldInPlaceByGame =>
        Service.Condition[ConditionFlag.Casting87]
        || Service.Condition[ConditionFlag.Mounting]
        || Service.Condition[ConditionFlag.Mounting71]
        || Service.Condition[ConditionFlag.MountOrOrnamentTransition]
        || Service.Condition[ConditionFlag.BeingMoved]
        || Service.Condition[ConditionFlag.SufferingStatusAffliction]
        || Service.Condition[ConditionFlag.SufferingStatusAffliction2];

    /// <summary>IPC Path.NoProgressMs：路徑在跑、而且應該在動時，距上次有進展的毫秒數；其餘一律 0。任何執行緒可讀。</summary>
    public int NoProgressMs() => NoProgressMsCore(Volatile.Read(ref _path));

    /// <summary>IPC Path.NoProgressMsOwned：目前路徑的擁有者是 <paramref name="owner"/>（已正規化）才回 <see cref="NoProgressMs"/>，否則 0。</summary>
    public int NoProgressMsFor(string? owner)
    {
        var path = Volatile.Read(ref _path);
        return path.Count > 0 && NoProgressGauge.IsOwner(path.Owner, owner) ? NoProgressMsCore(path) : 0;
    }

    // 🔴 先讀路徑再讀開始時戳：Move 先寫時戳才發佈路徑，讀到新路徑就一定讀到新時戳。
    private int NoProgressMsCore(PathSnapshot path)
        => NoProgressGauge.ElapsedMs(System.Diagnostics.Stopwatch.GetTimestamp(), Volatile.Read(ref _noProgressAnchorTs),
            Volatile.Read(ref _pathStartTimestamp), path.Count, System.Diagnostics.Stopwatch.Frequency);

    /// <summary>
    /// 路徑卡住偵測。每幀由框架執行緒呼叫（見 <see cref="Update"/>，在消耗路徑點的迴圈之後）。
    /// 🔴 <b>純觀測</b>：偵測到也不中止、不重試、不改路徑，只寫一行 Information。
    /// </summary>
    private void WatchForStuck(PathSnapshot path, Vector3 playerPos, float tolerance)
    {
        if (_stuckWatch.TakeResetApplied())
        {
            _suppressedSince = null;
            _lastSuppressedReport = DateTime.MinValue;
        }

        if (path.Count == 0)
        {
            ResetStuckWatch();
            return;
        }

        var now = DateTime.Now;

        // (a) 移動被關掉／被租約壓住：角色本來就不該動，所以不算「卡住」。
        //     但這是「路徑照算、Path.IsRunning 回 true、角色站著不動、log 零字」的頭號來源，
        //     所以獨立計時、獨立記一行，把「是誰壓著」寫出來。
        if (!EffectiveMovementAllowed)
        {
            PauseStuckWatch();
            _suppressedSince ??= now;
            var suppressed = now - _suppressedSince.Value;
            if (suppressed >= SuppressedReportThreshold && now - _lastSuppressedReport >= ProgressStallWatch.ReportInterval)
            {
                _lastSuppressedReport = now;
                ReportSuppressed(path, suppressed, playerPos);
            }
            return;
        }
        _suppressedSince = null;
        _lastSuppressedReport = DateTime.MinValue;

        if (InputYieldActive)
        {
            PauseStuckWatch();
            return;
        }

        // (b) 正在等客戶端把角色搬過去(傳送台／宇宙快線／副本轉場)，或正在切區域／過場動畫：
        //     這些狀態下不動是正常的。等客戶端固定路徑的逾時另有自己的保險絲與診斷
        //     (WaitedTooLongForClientPath)，這裡不重複計時。
        if (CheckCondition(path[0].Type, out _) || InTransition)
        {
            PauseStuckWatch();
            return;
        }

        var head = path[0].Position;
        if (_stuckWatch.Tick(now, playerPos, head, out var noProgress, out var sameHead))
            ReportStuck(path, noProgress, sameHead, playerPos, head, tolerance);
        Volatile.Write(ref _noProgressAnchorTs, NoProgressGauge.Anchor(_stuckWatch.NoProgressSince, now,
            System.Diagnostics.Stopwatch.GetTimestamp(), System.Diagnostics.Stopwatch.Frequency, HeldInPlaceByGame, ref _lastHeldTs));
    }

    private void ReportStuck(PathSnapshot path, TimeSpan noProgress, TimeSpan sameHead, Vector3 playerPos, Vector3 head, float tolerance)
    {
        var dest = path.Last.Position;
        var progress = _manager.LoadTaskProgress;
        var meshStr = _manager.Navmesh != null ? "已載入" : "未載入";
        var progressStr = progress < 0 ? "未在建置" : $"建置中 {progress * 100:f0}%";
        Service.Log.Information(
            $"[vnav卡住診斷] 路徑在跑但沒有進展：位置停滯 {noProgress.TotalSeconds:f0} 秒、"
          + $"隊首路徑點停滯 {sameHead.TotalSeconds:f0} 秒。目前位置 {playerPos:f1}，"
          + $"下一個路徑點 {head:f1}(距離 {Vector3.Distance(playerPos, head):f1} 碼)，"
          + $"終點 {dest:f1}(距離 {Vector3.Distance(playerPos, dest):f1} 碼)，剩餘 {path.Count} 個路徑點。"
          + $"容許值={tolerance:f2}(使用者值 {Tolerance:f2})，移動開關={EffectiveMovementAllowed}(使用者值 {MovementAllowed})，"
          + $"飛行路徑={!IgnoreDeltaY}，移動覆寫已啟用={_movement.Enabled}，偵測到使用者輸入={_movement.UserInput}，"
          + $"導航網格={meshStr}({progressStr})；騎乘={Service.Condition[ConditionFlag.Mounted]}、"
          + $"飛行中={Service.Condition[ConditionFlag.InFlight]}、潛水={Service.Condition[ConditionFlag.Diving]}、"
          + $"詠唱中={Service.Condition[ConditionFlag.Casting]}、"
          + $"區域切換={Service.Condition[ConditionFlag.BetweenAreas]}/{Service.Condition[ConditionFlag.BetweenAreas51]}。"
          + $"⇒ 這一行只是診斷，vnavmesh 沒有因此中止、重試或改變任何路徑。");
    }

    private void ReportSuppressed(PathSnapshot path, TimeSpan suppressed, Vector3 playerPos)
    {
        var dest = path.Last.Position;
        var leases = MovementLeases.Snapshot();
        var who = leases.Length == 0
            ? "目前沒有任何租約 ⇒ 是使用者自己在「Navmesh manager」分頁取消了 Allow movement，或有插件用舊端點 Path.SetMovementAllowed(false) 寫死了它"
            : string.Join("、", leases.Select(l => $"{l.Owner}(剩 {l.RemainingMs / 1000} 秒{(l.MovementAllowed == false ? "，要求不准動" : "")})"));
        Service.Log.Information(
            $"[vnav卡住診斷] 路徑已經排定 {suppressed.TotalSeconds:f0} 秒，但移動開關是關著的，所以角色不會動："
          + $"實際值={EffectiveMovementAllowed}，使用者值={MovementAllowed}；租約狀況：{who}。"
          + $"目前位置 {playerPos:f1}，終點 {dest:f1}，剩餘 {path.Count} 個路徑點。"
          + $"⇒ 這不是尋路壞掉：路徑算好了、Path.IsRunning 也回 true，純粹是移動被壓住。");
    }
    // 讓位、移動被壓住、轉場時 NoProgressMs 本來就是 0，不會觸發；StopOnStuck 開著時它先停掉路徑，這裡就走不到。
    private void StepStuckRepath(PathSnapshot path, Vector3 playerPos)
    {
        var noProgress = NoProgressMsCore(path);
        var dest = path.Last.Position;
        switch (_repathGate.Step(Environment.TickCount64, noProgress, dest))
        {
            case StuckRepathGate.Decision.Repath:
                Service.Log.Information($"[卡住重算] {noProgress / 1000f:f1} 秒沒有進展，第 {_repathGate.Attempts}/{StuckRepathGate.MaxAttempts} 次從目前位置 {playerPos:f1} 重算到終點 {dest:f1}（剩 {path.Count} 個路徑點；新路線算好前照走舊的）。");
                OnStuckRepath?.Invoke(dest, !IgnoreDeltaY, DestinationTolerance, path.Owner, path.All);
                break;
            case StuckRepathGate.Decision.Exhausted:
                Service.Log.Information($"[卡住重算] 已重算 {StuckRepathGate.MaxAttempts} 次仍沒有進展，這條路線不再重算；路徑照舊保留，交給卡住診斷。目前位置 {playerPos:f1}，終點 {dest:f1}。");
                break;
        }
    }

    /// <summary>
    /// 卡住重算的結果：目前路徑還是 <paramref name="replaces"/>（同一個陣列）才換上，回是否換上了。
    /// 期間被 Path.Stop、Path.MoveTo、新的 SimpleMove 或讓位接續換掉＝丟掉結果，免得停掉的路徑又動起來。框架執行緒。
    /// </summary>
    public bool MoveReplacing(object replaces, List<Waypoint> waypoints)
    {
        if (waypoints.Count == 0)
            return false;
        while (true)
        {
            var current = Volatile.Read(ref _path);
            if (current.Count == 0 || !ReferenceEquals(current.All, replaces))
                return false;
            // 同 Move：重設與時戳寫在發佈之前。CAS 失敗時多做的重設只落在別人剛換上（也會自己重設）或已清空的路徑上。
            ResetClientPathWait();
            ResetStuckWatch();
            _pathFrames = 0;
            Volatile.Write(ref _pathStartTimestamp, System.Diagnostics.Stopwatch.GetTimestamp());
            var next = PathSnapshot.Create(waypoints, current.Owner, true);
            if (ReferenceEquals(Interlocked.CompareExchange(ref _path, next, current), current))
                return true;
            // 別的執行緒剛清空或整份換掉：重讀後上面的判斷就回 false
        }
    }

    // 隊首是向上跳躍連結的落點（起跳點剛被消耗）：跑到起跳距離內就跳。已經在上面、空中、潛水時不跳。
    private void TryUpwardJump(PathSnapshot path, Vector3 playerPos)
    {
        if (!ReferenceEquals(path.All, _jumpPathAll) || path.Consumed != _jumpIndex)
        {
            _jumpPathAll = path.All;
            _jumpIndex = path.Consumed;
            _jumpAttempts = 0;
            _jumpLastMs = long.MinValue / 2;
        }

        var takeoff = path.All[path.Consumed - 1].Position;
        var landing = path[0].Position;
        if (playerPos.Y >= landing.Y - UpwardJumpLandedSlack
            || Service.Condition[ConditionFlag.Jumping] || Service.Condition[ConditionFlag.InFlight] || Service.Condition[ConditionFlag.Diving])
            return;
        var toLanding = new Vector2(landing.X - playerPos.X, landing.Z - playerPos.Z).Length();
        var planned = new Vector2(landing.X - takeoff.X, landing.Z - takeoff.Z).Length();
        var now = Environment.TickCount64;
        if (toLanding <= 0.5f || toLanding > planned + 0.15f || now - _jumpLastMs < UpwardJumpRetryMs)
            return;

        if (_jumpAttempts >= MaxUpwardJumpAttempts)
        {
            if (_jumpAttempts++ == MaxUpwardJumpAttempts)
                Service.Log.Information($"[向上跳躍] 跳了 {MaxUpwardJumpAttempts} 次仍沒上到落點 {landing:f1}（目前 {playerPos:f1}），不再跳；接下來由卡住診斷處理。");
            return;
        }
        if (!ExecuteJump())
            return;
        ++_jumpAttempts;
        _jumpLastMs = now;
        Service.Log.Information($"[向上跳躍] 第 {_jumpAttempts}/{MaxUpwardJumpAttempts} 次起跳：位置 {playerPos:f1}，落點 {landing:f1}（距離 {toLanding:f1} 碼，高 {landing.Y - playerPos.Y:f1} 碼）。");
    }

    /// <summary>水面游泳、飛行路徑的下一點在水下時替使用者潛水。回 true＝路徑已停止、這一幀到此為止。框架執行緒。</summary>
    private bool StepAutoDive(PathSnapshot path, Vector3 playerPos)
    {
        if (_dive.DisabledReason != null && !_diveHealthReported)
        {
            _diveHealthReported = true;
            FeatureHealth.Report("movement.dive",
                "Automatic diving from the water surface is off (game function check failed): press \"Flying/Diving: Descend\" yourself where the route goes underwater.",
                $"[自動潛水] 停用（插件其餘功能不受影響）：{_dive.DisabledReason}");
        }

        var now = Environment.TickCount64;
        var input = new DiveGate.Input
        {
            FeatureOn = true,
            PathRunning = path.Count > 0,
            MovementAllowed = EffectiveMovementAllowed,
            Yielding = InputYieldActive,
            Swimming = Service.Condition[ConditionFlag.Swimming],
            Diving = Service.Condition[ConditionFlag.Diving],
            InFlight = Service.Condition[ConditionFlag.InFlight],
            Busy = InTransition || HeldInPlaceByGame || Service.Condition[ConditionFlag.Jumping],
            FlyPath = !IgnoreDeltaY,
            PlayerY = playerPos.Y,
            NextY = path[0].Position.Y,
            LastWalkWriteMs = _movement.LastWalkWriteMs,
            OnFrameworkThread = Service.Framework.IsInFrameworkUpdateThread,
        };
        bool? unlocked = null;
        var collisionReady = false;
        if (DiveGate.Wants(input))
        {
            unlocked = DiveTrigger.DiveUnlocked();
            collisionReady = DiveTrigger.CollisionReady;
            input.TriggerReady = _dive.DisabledReason == null && unlocked != false && collisionReady;
        }

        switch (_diveGate.Step(now, input, path.All))
        {
            case DiveGate.Decision.Call:
                var ret = _dive.TryDive();
                _movement.SuppressOverride = true;
                Service.Log.Information($"[自動潛水] 第 {_diveGate.Attempts}/{DiveGate.MaxAttempts} 次呼叫遊戲的潛水函式：回傳 {(ret is { } r ? r.ToString() : "沒有呼叫")}；"
                    + $"位置 {playerPos:f1}，下一個路徑點 {path[0].Position:f1}（低 {playerPos.Y - path[0].Position.Y:f1} 米），騎乘={Service.Condition[ConditionFlag.Mounted]}，已解鎖潛水={unlocked?.ToString() ?? "?"}。");
                break;
            case DiveGate.Decision.Pause:
                _movement.SuppressOverride = true;
                break;
            case DiveGate.Decision.Succeeded:
                Service.Log.Information($"[自動潛水] 已潛入水中，繼續跟隨路徑（位置 {playerPos:f1}）。");
                break;
            case DiveGate.Decision.Unavailable:
                var why = _dive.DisabledReason != null ? "game function check failed"
                    : unlocked == false ? "diving is not unlocked on this character"
                    : "collision data is not ready";
                Service.Log.Information($"[自動潛水] 這段路線要潛到水下但沒有呼叫：{why}（{_dive.DisabledReason ?? "-"}）；已解鎖潛水={unlocked?.ToString() ?? "?"}，碰撞模組={collisionReady}。路徑照舊保留。");
                var unavailableMsg = "This part of the route goes underwater, but automatic diving is unavailable (??). Press \"Flying/Diving: Descend\" to dive yourself; the path continues once you are underwater.".Loc(why.Loc());
                Service.ChatGui.Print($"[{Service.PluginInterface.Manifest.Name}] {unavailableMsg}");
                break;
            case DiveGate.Decision.Exhausted:
                var cleared = path.Count;
                Stop();
                Service.Log.Information($"[自動潛水] 試了 {DiveGate.MaxAttempts} 次仍沒有潛水，停止跟隨並清掉剩下的 {cleared} 個路徑點。"
                    + $"位置 {playerPos:f1}，下一個路徑點 {path[0].Position:f1}；游泳={input.Swimming}，騎乘={Service.Condition[ConditionFlag.Mounted]}，已解鎖潛水={unlocked?.ToString() ?? "?"}，碰撞模組={collisionReady}。");
                ReportStop("自動潛水失敗", false, cleared);
                var exhaustedMsg = "Tried to dive ?? times without success, so the path was stopped. Press \"Flying/Diving: Descend\" to dive yourself, then start moving again.".Loc(DiveGate.MaxAttempts);
                Service.ChatGui.Print($"[{Service.PluginInterface.Manifest.Name}] {exhaustedMsg}");
                return true;
        }
        return false;
    }

    /// <summary>回 true＝這一次真的送出了跳躍（潛水、位址解不出來、100 毫秒節流內都回 false）。</summary>
    private unsafe bool ExecuteJump()
    {
        // Unable to jump while diving, prevents spamming error messages.
        if (Service.Condition[Dalamud.Game.ClientState.Conditions.ConditionFlag.Diving])
            return false;

        // 任一位址解不出來時下面兩個呼叫都會擲例外，而這裡在每幀的跟隨路徑上：只停用跳躍。
        if (ActionManager.Addresses.Instance.Value == 0 || ActionManager.Addresses.UseAction.Value == 0)
        {
            FeatureHealth.Report("action.jump",
                "Jumping while following a path is off (action address not found): the character may get stuck where a jump is needed.",
                "[FollowPath] ActionManager／UseAction 的位址解不出來（遊戲改版後常見），只停用跟隨路徑時的跳躍：路徑照常跟隨，需要跳躍的地方可能卡住。");
            return false;
        }

        if (DateTime.Now >= _nextJump)
        {
            ActionManager.Instance()->UseAction(ActionType.GeneralAction, 2);
            _nextJump = DateTime.Now.AddMilliseconds(100);
            return true;
        }
        return false;
    }

    // 舊式入口:整條路徑都當成一般走路點(AreaId.Default)。
    // 🔴 IPC 的 Path.MoveTo 一直是 List<Vector3>,保留這個多載才不會讓既有消費端斷掉。
    public void Move(List<Vector3> waypoints, bool ignoreDeltaY, float destTolerance = 0, string? owner = null)
        => Move(waypoints.Select(w => new Waypoint(w)).ToList(), ignoreDeltaY, destTolerance, owner);

    /// <param name="owner">null＝沒有擁有者（舊端點、指令、內部）；只有 <see cref="StopIfOwner"/> 看它，其他行為與擁有者無關。</param>
    /// <param name="replannable">true＝SimpleMove 自己算的路徑（設定開著時卡住會自動重算）。</param>
    public void Move(List<Waypoint> waypoints, bool ignoreDeltaY, float destTolerance = 0, string? owner = null, bool replannable = false)
    {
        UpdateSharedState(true);
        ResetClientPathWait();
        ResetStuckWatch();

        // 診斷用：寫在發佈路徑之前，讀到新路徑的人一定也讀得到這幾個值。
        _pathStartDetourCalls = _movement.DetourCalls;
        _pathStartAdditiveCalls = _movement.AdditiveDetourCalls;
        _pathFrames = 0;
        Volatile.Write(ref _pathStartTimestamp, System.Diagnostics.Stopwatch.GetTimestamp());

        // 🔑 Create 會把呼叫端的 List **抄成自己的陣列**，之後誰都不再碰那個 List：
        //    呼叫端事後繼續改它不影響我們，框架執行緒消耗路徑點也不會回頭動到它。
        //    (Move 會從 IPC 的 Path.MoveTo 進來，也就是呼叫端的執行緒。)
        // 🔑 一次參考指派就同時完成「換上新路徑」與「對外發佈」，中間沒有任何可觀察的中間態。
        // 🔴 兩個參數必須寫在發佈之前：讀到新路徑的框架執行緒才保證讀到新值（否則上一筆的終點容許距離可能當幀清掉新路徑）。
        IgnoreDeltaY = ignoreDeltaY;
        DestinationTolerance = destTolerance;
        Volatile.Write(ref _path, PathSnapshot.Create(waypoints, owner, replannable));
    }

    private void OnNavmeshChanged(Navmesh? navmesh, NavmeshQuery? query)
    {
        var cleared = WaypointCount;
        UpdateSharedState(false);
        Volatile.Write(ref _path, PathSnapshot.Empty);
        ResetStuckWatch();
        if (cleared > 0)
            ReportStop(navmesh == null ? "導航網格卸載" : "導航網格換新", false, cleared);
    }
}
