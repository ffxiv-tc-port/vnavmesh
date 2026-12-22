using FFXIVClientStructs.FFXIV.Common.Component.BGCollision.Math;
using Navmesh.Movement;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;

namespace Navmesh;

class IPCProvider : IDisposable
{
    private List<Action> _disposeActions = new();
    private readonly FirstCallerRegistry _noProgressCallers = new();
    private readonly FirstCallerRegistry _statusCallers = new();

    public IPCProvider(NavmeshManager navmeshManager, FollowPath followPath, AsyncMoveRequest move, MainWindow mainWindow, DTRProvider dtr)
    {
        RegisterFunc("Nav.IsReady", () => navmeshManager.Navmesh != null);
        RegisterFunc("Nav.BuildProgress", () => navmeshManager.LoadTaskProgress);
        RegisterFunc("Nav.Reload", () => navmeshManager.Reload(true));
        // 🔴 刻意不是 Reload(false)：外掛端的重建幾乎都是「偵測到卡住就重建」的形狀，
        //    而全量重建期間玩家本來就動不了 ⇒ 卡住判定不會解除 ⇒ 下一 tick 又要求重建，
        //    形成自我維持迴圈。RebuildFromIPC 帶最小
        //    間隔節流並印 Information 級說明。使用者手動觸發的重建走 Reload(false)，不受影響。
        RegisterFunc("Nav.Rebuild", () => navmeshManager.RebuildFromIPC());
        RegisterFunc("Nav.Pathfind", (Vector3 from, Vector3 to, bool fly) => navmeshManager.QueryPathBasic(from, to, fly));
        RegisterFunc("Nav.PathfindWithTolerance", (Vector3 from, Vector3 to, bool fly, float range) => navmeshManager.QueryPathBasic(from, to, fly, range));
        RegisterFunc("Nav.PathfindAvoid", (Vector3 from, Vector3 to, bool fly, Vector3 avoidCenter, float avoidRadius) => navmeshManager.QueryPathBasic(from, to, fly, avoidCenter: avoidCenter, avoidRadius: avoidRadius));
        RegisterFunc("Nav.PathfindCancelable", (Vector3 from, Vector3 to, bool fly, CancellationToken cancel) => navmeshManager.QueryPathBasic(from, to, fly, externalCancel: cancel));
        // 地面尋路＋繞開仇恨區域。zones 每筆 ZoneAvoidance.ZoneStride 個 float，horizon ≤ 0＝整條路徑；
        // 回傳 (路徑, ZoneDetourFlags, 修補段數, 避不開的區域數)。🔴 跨插件契約：要改形狀就換新名字，不要同名改型別。
        RegisterFunc("Nav.PathfindAroundZones", (Vector3 from, Vector3 to, float[] zones, float horizon) => navmeshManager.QueryPathAroundZonesBasic(from, to, zones, horizon));
        // 🔑 只取消尋路，**不動導航網格**。
        // 🔴 這條路徑上**不可以加節流** —— 對「取消」加節流會讓取消靜默地不發生，比現況更糟。
        //    帶節流的是 Nav.Rebuild（RebuildFromIPC，全量重建），兩者不要混。
        RegisterAction("Nav.PathfindCancelAll", navmeshManager.CancelAllPathfinds);
        RegisterFunc("Nav.PathfindInProgress", () => navmeshManager.PathfindInProgress);
        RegisterFunc("Nav.PathfindNumQueued", () => navmeshManager.NumQueuedPathfindRequests);
        RegisterFunc("Nav.IsAutoLoad", () => Service.Config.AutoLoadNavmesh);
        // 🔴 SetXxxFromIPC 只改執行期的值，**不寫進使用者的設定檔**（見 Config._ipcOverrides）。
        //    寫進設定檔的話，別的外掛改一次就永久改掉使用者的設定，而呼叫端沒有一個會還原。
        RegisterAction("Nav.SetAutoLoad", (bool v) => Service.Config.SetAutoLoadNavmeshFromIPC(v));
        RegisterFunc("Nav.BuildBitmap", (Vector3 startingPos, string filename, float pixelSize) => navmeshManager.BuildBitmap(startingPos, filename, pixelSize));
        RegisterFunc("Nav.BuildBitmapBounded", (Vector3 startingPos, string filename, float pixelSize, Vector3 minBounds, Vector3 maxBounds) => navmeshManager.BuildBitmap(startingPos, filename, pixelSize, new AABB { Min = minBounds, Max = maxBounds }));

        // 🔴 **重建期間回不可用值**：ClearState 把那一代換成 (null, null) ⇒ 這三支各自回 null，
        //     也就是它們本來就在回的「查不到」。
        // 🔑 「查一個點」與「算一條路」並行是安全的；**日後若有人把會碰節點池的
        //     函式（FindPath / FindStraightPath / Raycast…）接成 IPC 端點，這個結論就不成立了**。
        RegisterFunc("Query.Mesh.NearestPoint", (Vector3 p, float halfExtentXZ, float halfExtentY) => navmeshManager.Query?.FindNearestPointOnMesh(p, halfExtentXZ, halfExtentY));
        // 🔴🔴 第 2 個參數(allowUnlandable)**刻意不接進去**,維持「被忽略」。
        //    上游把它接成 FindPointOnFloor 的 allowUnreachable,而那個旗標只有 FloodFill/Prune(我方未取)會設。
        //    現在接上去是 no-op;但那一套一旦落地就會**突然開始生效**:艦隊裡多個 repo 在這個參數傳 false,
        //    屆時它們會拿到 null 並靜默拒絕出發 ⇒ 要接這個參數,必須先把那些呼叫點一起處理。
        RegisterFunc("Query.Mesh.PointOnFloor", (Vector3 p, bool allowUnlandable, float halfExtentXZ) => navmeshManager.Query?.FindPointOnFloor(p, halfExtentXZ));
        RegisterFunc("Query.Mesh.FlagToPoint", () => navmeshManager.Query is { } q ? MapUtils.FlagToPoint(q) : null);

        RegisterAction("Path.MoveTo", (List<Vector3> waypoints, bool fly) => followPath.Move(waypoints, !fly));
        RegisterAction("Path.Stop", followPath.StopFromIpc);
        // 🔴🔴 這三支跑在**呼叫端的執行緒**上，而框架執行緒每幀在 FollowPath.Update 裡消耗路徑點。
        //    FollowPath 的路徑點已經是**不可變快照**（見 FollowPath.PathSnapshot）：消耗一個點＝
        //    換一個新的快照上去，從來不就地改動已經發佈出去的那一份 ⇒ 這裡讀到的永遠是完整一致
        //    的一份，不會撕裂、也不會在走訪途中擲 InvalidOperationException(集合已變更)。
        // ⚠️ 讀到的那一份最多落後一幀；Path.MoveTo / Path.Stop 是同一個參考指派，「MoveTo 之後立刻問 IsRunning」的既有形狀答案不變。
        RegisterFunc("Path.IsRunning", () => followPath.WaypointCount > 0);
        RegisterFunc("Path.NumWaypoints", () => followPath.WaypointCount);
        // 🔴 對外一律是 List<Vector3>。FollowPath 內部的路徑點是 Waypoint(座標 + 連結種類),
        //    直接回傳會**靜默改變 IPC 型別**,全艦隊消費端(AutoDuty/BOCCHI/Lifestream/…)一起壞。
        RegisterFunc("Path.ListWaypoints", followPath.WaypointPositions);
        // 🔑 Get 回的是**實際生效**的值（租約值 ?? 使用者的值），不是使用者那一格欄位。
        //    型別沒變（bool / float），而且一把租約都沒有時兩者恆等。
        //    刻意這樣做的理由：會說謊的 getter 正是「路徑照算、角色不動、log 零字」那個
        //    靜默失效的來源 —— 呼叫端問的是「vnavmesh 現在會不會動我」，就該回答那件事。
        RegisterFunc("Path.GetMovementAllowed", () => followPath.EffectiveMovementAllowed);
        RegisterAction("Path.SetMovementAllowed", (bool v) => followPath.MovementAllowed = v);
        RegisterFunc("Path.GetAlignCamera", () => Service.Config.AlignCameraToMovement);
        RegisterAction("Path.SetAlignCamera", (bool v) => Service.Config.SetAlignCameraToMovementFromIPC(v));
        RegisterFunc("Path.GetTolerance", () => followPath.EffectiveTolerance);
        RegisterAction("Path.SetTolerance", (float v) => followPath.Tolerance = v);

        // -- 移動租約（見 Movement/MovementLeases.cs）--------------------------------
        // 🔑 用法：Acquire 拿一把 Guid 憑證 → SetLeasedMovementAllowed(憑證, false) 壓住 →
        //    每 30 秒 RenewSuppression(憑證) 心跳 → 做完 ReleaseSuppression(憑證)。
        // 📌 全部端點回的都是不可為 null 的值型別，失敗回 Guid.Empty / false，**永不回 null**
        //    （回 null 時 CallGateChannel 對值型別擲的是看起來與 IPC 無關的 NullReferenceException）。
        RegisterFunc("Path.AcquireSuppression", (string owner) => MovementLeases.Acquire(owner, MovementLeases.DefaultLeaseMilliseconds));
        RegisterFunc("Path.AcquireSuppressionFor", (string owner, int milliseconds) => MovementLeases.Acquire(owner, milliseconds));
        RegisterFunc("Path.ReleaseSuppression", (Guid lease) => MovementLeases.Release(lease));
        RegisterFunc("Path.RenewSuppression", (Guid lease) => MovementLeases.Renew(lease));
        RegisterFunc("Path.RenewSuppressionFor", (Guid lease, int milliseconds) => MovementLeases.Renew(lease, milliseconds));
        // 🔴 傳 true 的語意是「我這把不再要求別動」，**不是**「我要求放行」——
        //    使用者自己在「Navmesh manager」分頁取消勾選的「Allow movement」不會被 IPC 蓋掉。
        RegisterFunc("Path.SetLeasedMovementAllowed", (Guid lease, bool allowed) => MovementLeases.SetMovementAllowed(lease, allowed));
        RegisterFunc("Path.SetLeasedTolerance", (Guid lease, float tolerance) => MovementLeases.SetTolerance(lease, tolerance));
        // true＝手動移動時讓位（路徑保留、IsRunning 仍 true）、停手後從目前位置接續；讓位滿 30 秒照舊停止。
        // 使用者關掉「偵測到移動輸入就取消路徑」時不生效。換區時清掉 ⇒ 呼叫端每次送移動前設一次（冪等）。
        RegisterFunc("Path.SetLeasedYieldOnInput", (Guid lease, bool yieldOnInput) => MovementLeases.SetYieldOnInput(lease, yieldOnInput));
        RegisterFunc("Path.IsYieldingToInput", () => followPath.IsYieldingToInput);

        RegisterFunc("SimpleMove.PathfindAndMoveTo", (Vector3 dest, bool fly) => move.MoveTo(dest, fly));
        RegisterFunc("SimpleMove.PathfindAndMoveCloseTo", (Vector3 dest, bool fly, float range) => move.MoveTo(dest, fly, range));
        RegisterFunc("SimpleMove.PathfindInProgress", () => move.TaskInProgress);

        // -- 帶擁有者的端點（舊端點一支都不改）------------------------------------------
        // 契約：owner 由呼叫端給（建議用自己的 InternalName，要分流程可加後綴），序數比對、不 trim；null／空白＝沒有擁有者。
        // 擁有者只影響 Path.StopIfOwner 停誰；後到者照舊取代（擁有者跟著換），Path.Stop／Nav.PathfindCancelAll 照舊全停（含有擁有者的）。
        RegisterFunc("SimpleMove.PathfindAndMoveToOwned", (Vector3 dest, bool fly, string owner) => move.MoveTo(dest, fly, 0, AsyncMoveRequest.NormalizeOwner(owner)));
        RegisterFunc("SimpleMove.PathfindAndMoveCloseToOwned", (Vector3 dest, bool fly, float range, string owner) => move.MoveTo(dest, fly, range, AsyncMoveRequest.NormalizeOwner(owner)));
        RegisterFunc("SimpleMove.PathfindInProgressOwned", (string owner) => AsyncMoveRequest.NormalizeOwner(owner) is { } o && move.TaskInProgressFor(o));
        RegisterAction("Path.MoveToOwned", (List<Vector3> waypoints, bool fly, string owner) => followPath.Move(waypoints, !fly, 0, AsyncMoveRequest.NormalizeOwner(owner)));
        RegisterFunc("Path.IsRunningOwned", (string owner) => AsyncMoveRequest.NormalizeOwner(owner) is { } o && followPath.CurrentOwner == o);
        // 回 true＝停掉了這個擁有者的路徑、或撤掉／取消了它排隊或算路中的請求；別人的、沒有擁有者的一律不碰。
        RegisterFunc("Path.StopIfOwner", (string owner) => move.StopIfOwner(owner));

        // -- 「路徑多久沒有進展」（唯讀，給消費端判斷卡住；vnavmesh 自己不因此停或重算）-------------
        // 契約：int 毫秒；沒有路徑、處在可以不動的狀態（見 FollowPath.WatchForStuck 與 HeldInPlaceByGame）、非擁有者一律 0。
        // 🔴 跨插件契約：要改形狀就換新名字，不要同名改型別。舊版 vnavmesh 沒有這兩支 ⇒ 呼叫端要接住 IpcNotReadyError 當 0。
        RegisterFunc("Path.NoProgressMs", () =>
        {
            NoteFirstCaller(_noProgressCallers, "Path.NoProgressMs", null);
            return followPath.NoProgressMs();
        });
        RegisterFunc("Path.NoProgressMsOwned", (string owner) =>
        {
            var o = AsyncMoveRequest.NormalizeOwner(owner);
            NoteFirstCaller(_noProgressCallers, "Path.NoProgressMsOwned", o);
            return followPath.NoProgressMsFor(o);
        });

        // -- 帶狀態的尋路、網格世代、只取消自己的尋路（舊端點一支都不改）----------------------------
        // 🔴 跨插件契約：要改形狀就換新名字，不要同名改型別。舊版 vnavmesh 沒有這幾支＝IpcNotReadyError，呼叫端退回舊端點。
        // 世代：每次發佈網格或清空（換區、重載、重建、卸載）加一；只增不減。高頻可讀、不擲。
        RegisterFunc("Nav.MeshEpoch", () => navmeshManager.MeshEpoch);
        // 回 (路徑, 狀態, 算的那一代, 最後一點到終點的水平距離)；狀態碼見 NavmeshManager.PathfindStatus。不擲例外。
        RegisterFunc("Nav.PathfindWithStatus", (Vector3 from, Vector3 to, bool fly, float range, string owner, CancellationToken cancel) =>
        {
            var o = AsyncMoveRequest.NormalizeOwner(owner);
            NoteFirstCaller(_statusCallers, "Nav.PathfindWithStatus", o);
            return navmeshManager.QueryPathWithStatus(from, to, fly, range, o, cancel);
        });
        // 只取消該擁有者的 Nav.PathfindWithStatus；不碰 SimpleMove（用 Path.StopIfOwner）與已在走的路徑。null／空白回 0。
        RegisterFunc("Nav.PathfindCancelOwned", (string owner) => navmeshManager.CancelOwnedPathfinds(AsyncMoveRequest.NormalizeOwner(owner)));
        // 同 Path.MoveToOwned，但 epoch 不等於目前世代時不換路徑、回 false。呼叫端在框架執行緒呼叫時與換代沒有競態。
        RegisterFunc("Path.MoveToOwnedIfEpoch", (List<Vector3> waypoints, bool fly, string owner, long epoch) =>
        {
            if (epoch != navmeshManager.MeshEpoch)
                return false;
            followPath.Move(waypoints, !fly, 0, AsyncMoveRequest.NormalizeOwner(owner));
            return true;
        });

        // -- 連通查詢（每一代網格第一次查詢時在背景建索引；舊端點一支都不改）------------------------
        // 🔴 跨插件契約：要改形狀就換新名字。舊版 vnavmesh 沒有這兩支＝IpcNotReadyError，呼叫端退回 PointOnFloor／不判連通。
        // 1 走得到、0 走不到、-1 不知道（沒有網格、索引還在建、吸附不到）。與預設尋路篩選器一致：不走向上跳躍連結。
        RegisterFunc("Query.Mesh.IsConnected", (Vector3 from, Vector3 to, float halfExtentXZ, float halfExtentY) => navmeshManager.IsConnected(from, to, halfExtentXZ, halfExtentY));
        // target 附近 from 走得到的網格點；半徑內沒有回 null；索引還在建或 from 吸附不到時照回 PointOnFloor 的結果。
        RegisterFunc("Query.Mesh.ReachablePointNear", (Vector3 target, Vector3 from, float radiusXZ) => navmeshManager.ReachablePointNear(target, from, radiusXZ));

        RegisterFunc("Window.IsOpen", () => mainWindow.IsOpen);
        RegisterAction("Window.SetOpen", (bool v) => mainWindow.IsOpen = v);

        RegisterFunc("DTR.IsShown", () => Service.Config.EnableDTR);
        RegisterAction("DTR.SetShown", (bool v) => Service.Config.SetEnableDTRFromIPC(v));
    }

    public void Dispose()
    {
        foreach (var a in _disposeActions)
            a();
        // 端點都拆掉了，留著的租約沒有任何人能再放開它 —— 一起丟掉並寫一行 log。
        MovementLeases.ReleaseAll("vnavmesh 正在卸載");
    }

    // 每個插件第一次用這個端點時記一行 Information（誰在用）。診斷失敗不能影響回傳值。
    private static void NoteFirstCaller(FirstCallerRegistry registry, string endpoint, string? owner)
    {
        try
        {
            if (!registry.ShouldIdentify(owner, Environment.TickCount64))
                return;
            var (plugin, asm) = StopLog.IdentifyCaller();
            if (!registry.FirstUse(endpoint, plugin))
                return;
            Service.Log.Information($"[IPC] 插件 {plugin} 開始使用 vnavmesh.{endpoint}（組件={asm}，擁有者={owner ?? "-"}）。每個插件只記這一次。");
        }
        catch (Exception ex)
        {
            Service.Log.Debug($"[IPC] {endpoint} 呼叫端診斷失敗：{ex.Message}");
        }
    }

    private void RegisterFunc<TRet>(string name, Func<TRet> func)
    {
        var p = Service.PluginInterface.GetIpcProvider<TRet>("vnavmesh." + name);
        p.RegisterFunc(func);
        _disposeActions.Add(p.UnregisterFunc);
    }

    private void RegisterFunc<TRet, T1>(string name, Func<T1, TRet> func)
    {
        var p = Service.PluginInterface.GetIpcProvider<T1, TRet>("vnavmesh." + name);
        p.RegisterFunc(func);
        _disposeActions.Add(p.UnregisterFunc);
    }

    private void RegisterFunc<TRet, T1, T2>(string name, Func<T1, T2, TRet> func)
    {
        var p = Service.PluginInterface.GetIpcProvider<T1, T2, TRet>("vnavmesh." + name);
        p.RegisterFunc(func);
        _disposeActions.Add(p.UnregisterFunc);
    }

    private void RegisterFunc<TRet, T1, T2, T3>(string name, Func<T1, T2, T3, TRet> func)
    {
        var p = Service.PluginInterface.GetIpcProvider<T1, T2, T3, TRet>("vnavmesh." + name);
        p.RegisterFunc(func);
        _disposeActions.Add(p.UnregisterFunc);
    }

    private void RegisterFunc<TRet, T1, T2, T3, T4>(string name, Func<T1, T2, T3, T4, TRet> func)
    {
        var p = Service.PluginInterface.GetIpcProvider<T1, T2, T3, T4, TRet>("vnavmesh." + name);
        p.RegisterFunc(func);
        _disposeActions.Add(p.UnregisterFunc);
    }

    private void RegisterFunc<TRet, T1, T2, T3, T4, T5>(string name, Func<T1, T2, T3, T4, T5, TRet> func)
    {
        var p = Service.PluginInterface.GetIpcProvider<T1, T2, T3, T4, T5, TRet>("vnavmesh." + name);
        p.RegisterFunc(func);
        _disposeActions.Add(p.UnregisterFunc);
    }

    private void RegisterFunc<TRet, T1, T2, T3, T4, T5, T6>(string name, Func<T1, T2, T3, T4, T5, T6, TRet> func)
    {
        var p = Service.PluginInterface.GetIpcProvider<T1, T2, T3, T4, T5, T6, TRet>("vnavmesh." + name);
        p.RegisterFunc(func);
        _disposeActions.Add(p.UnregisterFunc);
    }

    private void RegisterAction(string name, Action func)
    {
        var p = Service.PluginInterface.GetIpcProvider<object>("vnavmesh." + name);
        p.RegisterAction(func);
        _disposeActions.Add(p.UnregisterAction);
    }

    private void RegisterAction<T1>(string name, Action<T1> func)
    {
        var p = Service.PluginInterface.GetIpcProvider<T1, object>("vnavmesh." + name);
        p.RegisterAction(func);
        _disposeActions.Add(p.UnregisterAction);
    }

    private void RegisterAction<T1, T2, T3>(string name, Action<T1, T2, T3> func)
    {
        var p = Service.PluginInterface.GetIpcProvider<T1, T2, T3, object>("vnavmesh." + name);
        p.RegisterAction(func);
        _disposeActions.Add(p.UnregisterAction);
    }

    private void RegisterAction<T1, T2>(string name, Action<T1, T2> func)
    {
        var p = Service.PluginInterface.GetIpcProvider<T1, T2, object>("vnavmesh." + name);
        p.RegisterAction(func);
        _disposeActions.Add(p.UnregisterAction);
    }
}
