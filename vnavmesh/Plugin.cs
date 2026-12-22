using Dalamud.Game.Command;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using Navmesh.Movement;
using System;
using System.IO;
using System.Numerics;
using System.Runtime.ExceptionServices;
using System.Threading.Tasks;

namespace Navmesh;

public sealed class Plugin : IDalamudPlugin
{
    private WindowSystem WindowSystem = new("vnavmesh");
    private NavmeshManager _navmeshManager;
    private FollowPath _followPath;
    private AsyncMoveRequest _asyncMove;
    private DTRProvider _dtrProvider;
    private MainWindow _wndMain;
    private IPCProvider _ipcProvider;

    public Plugin(IDalamudPluginInterface dalamud)
    {
        if (!dalamud.ConfigDirectory.Exists)
            dalamud.ConfigDirectory.Create();
        // 與上游不同：不重做 ClientStructs 的 Setup／Register／Resolve——與 Dalamud 共用同一份，Dalamud 載入插件前已做完。
        dalamud.Create<Service>();
        Localization.Init(dalamud.AssemblyLocation.DirectoryName);
        Service.Config.Load(dalamud.ConfigFile);
        Service.Config.Modified += () => Service.Config.Save(dalamud.ConfigFile);

        _navmeshManager = new(new($"{dalamud.ConfigDirectory.FullName}/meshcache"));
        _followPath = new(dalamud, _navmeshManager);
        _asyncMove = new(_navmeshManager, _followPath);
        _dtrProvider = new(_navmeshManager, _asyncMove, _followPath);
        _wndMain = new(_navmeshManager, _followPath, _asyncMove, _dtrProvider, dalamud.ConfigDirectory.FullName) { IsOpen = dalamud.IsDev };
        _ipcProvider = new(_navmeshManager, _followPath, _asyncMove, _wndMain, _dtrProvider);

        WindowSystem.AddWindow(_wndMain);
        // 主視窗比 DTRProvider 晚建立，所以 DTR 的點擊動作在這裡才注入。
        _dtrProvider.SetToggleWindowAction(() => _wndMain.IsOpen ^= true, () => MoveToFlagGround(true));
        //_wndMain.IsOpen = true;

        dalamud.UiBuilder.Draw += Draw;
        dalamud.UiBuilder.OpenConfigUi += () => _wndMain.IsOpen = true;

        var cmd = new CommandInfo(OnCommand)
        {
            HelpMessage = """
            Opens the debug menu.
            /vnav moveto <X> <Y> <Z> → move to raw coordinates
            /vnav movedir <X> <Y> <Z> → move this many units over (relative to player facing)
            /vnav movetarget → move to target's position
            /vnav moveflag → move to flag position
            /vnav flyto <X> <Y> <Z> → fly to raw coordinates
            /vnav flydir <X> <Y> <Z> → fly this many units over (relative to player facing)
            /vnav flytarget → fly to target's position
            /vnav flyflag → fly to flag position
            /vnav stop → stop all movement
            /vnav reload → reload current territory's navmesh from cache
            /vnav rebuild → rebuild current territory's navmesh from scratch
            /vnav aligncamera → toggle aligning camera to movement direction
            /vnav aligncamera true|yes|enable → enable aligning camera to movement direction
            /vnav aligncamera false|no|disable → disable aligning camera to movement direction
            /vnav dtr → toggle dtr status
            """,

            ShowInHelp = true,
        };
        Service.CommandManager.AddHandler("/vnav", cmd);
        Service.CommandManager.AddHandler("/vnavmesh", new CommandInfo(OnCommand) { HelpMessage = cmd.HelpMessage, ShowInHelp = false }); // legacy

        Service.Framework.Update += OnUpdate;
    }

    public void Dispose()
    {
        _disposed = true;
        Service.Framework.Update -= OnUpdate;

        Service.CommandManager.RemoveHandler("/vnav");
        Service.CommandManager.RemoveHandler("/vnavmesh");
        Service.PluginInterface.UiBuilder.Draw -= Draw;
        WindowSystem.RemoveAllWindows();

        _ipcProvider.Dispose();
        _wndMain.Dispose();
        _dtrProvider.Dispose();
        _asyncMove.Dispose();
        _followPath.Dispose();
        _navmeshManager.Dispose();
    }

    public static void DuoLog(Exception ex)
    {
        DuoLog(ex, ex.Message);
        // 不用 throw ex：重擲同一實例會把 ex 的原始堆疊蓋成這一行。
        ExceptionDispatchInfo.Capture(ex).Throw();
    }

    public static void DuoLog(Exception ex, string message)
    {
        Service.ChatGui.Print($"[{Service.PluginInterface.Manifest.Name}] {message}");
        Service.Log.Error(ex, message);
    }

    private void OnUpdate(IFramework fwk)
    {
        _navmeshManager.Update();
        _followPath.Update(fwk);
        _asyncMove.Update();
        _dtrProvider.Update();
        // 地圖標記(旗子)座標的快照更新。IPC 的 Query.Mesh.FlagToPoint 跑在**呼叫端的執行緒**上，
        // 在那條執行緒上讀原生的 AgentMap 就是跨執行緒解參，所以要由這裡代勞。
        // 🔑 刻意放**最後**：萬一它擲(受管理的)例外，例外會逃出 OnUpdate ⇒ 放第一行的話
        //    上面四個 Update 就一次都跑不到，整個外掛等於停擺。
        MapUtils.Update();
    }

    private void Draw()
    {
        _wndMain.StartFrame();
        WindowSystem.Draw();
        _wndMain.EndFrame();
    }

    private void OnCommand(string command, string arguments)
    {
        Service.Log.Debug($"cmd: '{command}', args: '{arguments}'");
        if (arguments.Length == 0)
        {
            _wndMain.IsOpen ^= true;
            return;
        }

        var args = arguments.Split(' ');
        switch (args[0])
        {
            case "reload":
                _navmeshManager.Reload(true);
                break;
            case "rebuild":
                _navmeshManager.Reload(false);
                break;
            case "moveto":
                MoveToCommand(args, false, false);
                break;
            case "movedir":
                if (args.Length > 3)
                    MoveToCommand(args, true, false);
                break;
            case "movetarget":
                var moveTarget = Service.TargetManager.Target;
                if (moveTarget != null)
                    _asyncMove.MoveTo(moveTarget.Position, false);
                break;
            case "moveflag":
                MoveFlagCommand(false);
                break;
            case "flyto":
                MoveToCommand(args, false, true);
                break;
            case "flydir":
                if (args.Length > 3)
                    MoveToCommand(args, true, true);
                break;
            case "flytarget":
                var flyTarget = Service.TargetManager.Target;
                if (flyTarget != null)
                    _asyncMove.MoveTo(flyTarget.Position, true);
                break;
            case "flyflag":
                MoveFlagCommand(true);
                break;
            case "stop":
                _followPath.StopFromCommand();
                //_navmeshManager.CancelAllQueries();
                break;
            case "aligncamera":
                if (args.Length == 1)
                    Service.Config.AlignCameraToMovement ^= true;
                else
                    AlignCameraCommand(args[1]);
                // 指令是使用者自己下的 ⇒ 他的值重新成為權威，丟掉可能存在的 IPC 覆寫。
                Service.Config.ClearIPCOverride(nameof(Config.AlignCameraToMovement));
                Service.Config.NotifyModified();
                break;
            case "dtr":
                Service.Config.EnableDTR ^= true;
                Service.Config.ClearIPCOverride(nameof(Config.EnableDTR));
                Service.Config.NotifyModified();
                break;
        }
    }

    private void MoveToCommand(string[] args, bool relativeToPlayer, bool fly)
    {
        var originActor = relativeToPlayer ? Service.ObjectTable.LocalPlayer : null;
        var origin = originActor?.Position ?? new();
        var offset = new Vector3(
            float.Parse(args[1], System.Globalization.CultureInfo.InvariantCulture),
            float.Parse(args[2], System.Globalization.CultureInfo.InvariantCulture),
            float.Parse(args[3], System.Globalization.CultureInfo.InvariantCulture));
        _asyncMove.MoveTo(origin + offset, fly);
    }

    private void MoveFlagCommand(bool fly)
    {
        if (_navmeshManager.Query == null)
            return;
        if (fly)
        {
            var pt = MapUtils.FlagToPoint(_navmeshManager.Query);
            if (pt != null)
                _asyncMove.MoveTo(pt.Value, true);
            return;
        }
        MoveToFlagGround(false);
    }

    /// <summary>
    /// 地面「走到地圖標記」，/vnav moveflag 與 DTR 共用（框架執行緒）。
    /// 回傳 false＝沒有網格或沒有標記，什麼都沒做；true＝已接手（落點可能延後到連通索引好了才決定）。
    /// </summary>
    private bool MoveToFlagGround(bool fromDtr)
    {
        if (_navmeshManager.Query == null || MapUtils.CurrentFlagPosition() is not { } flag)
            return false;
        var seq = ++_moveFlagSeq;
        var index = _navmeshManager.Current.ConnectivityTask();
        if (index.IsCompleted)
            MoveToFlagReachable(flag, fromDtr);
        else
            _ = MoveFlagAfterIndex(index, flag, seq, fromDtr);
        return true;
    }

    /// <summary>地面 moveflag 在旗標附近找走得到的落點的半徑（米）。</summary>
    private const float MoveFlagReachRadius = 50;
    /// <summary>這一代的連通索引還在建時，moveflag 最多等這麼久再決定落點。</summary>
    private static readonly TimeSpan MoveFlagIndexWait = TimeSpan.FromSeconds(3);
    private int _moveFlagSeq;
    private volatile bool _disposed;
    private string? _moveFlagNoticeKey;

    // 等索引的期間又下了一次 moveflag＝只做最新那一次。
    private async Task MoveFlagAfterIndex(Task index, Vector2 flag, int seq, bool fromDtr)
    {
        try
        {
            await Task.WhenAny(index, Task.Delay(MoveFlagIndexWait)).ConfigureAwait(false);
            if (_disposed || Service.Framework.IsFrameworkUnloading)
                return;
            await Service.Framework.RunOnFrameworkThread(() =>
            {
                if (!_disposed && seq == _moveFlagSeq)
                    MoveToFlagReachable(flag, fromDtr);
            });
        }
        catch (Exception ex)
        {
            Service.Log.Error(ex, "[moveflag] 等待連通索引後移動失敗");
        }
    }

    // 框架執行緒。旗標正下方的舊落點走得到就照舊；走不到（或沒有）才改走附近走得到的點；都不行退回舊落點並提示一次。
    private void MoveToFlagReachable(Vector2 flag, bool fromDtr)
    {
        if (_navmeshManager.Query is not { } q || Service.ObjectTable.LocalPlayer is not { } player)
            return;
        var from = player.Position;
        var target = new Vector3(flag.X, 1024, flag.Y);
        var old = q.FindPointOnFloor(target);
        if (old != null && _navmeshManager.IsConnected(from, old.Value, 5, 5) == 1)
        {
            _asyncMove.MoveTo(old.Value, false);
            return;
        }
        var status = _navmeshManager.ResolveReachableNear(target, from, MoveFlagReachRadius, out var reachable);
        if (status == NavmeshManager.ReachableNearStatus.Found)
        {
            Service.Log.Information($"[moveflag] 旗標正下方的落點 {(old?.ToString() ?? "（沒有）")} 從目前位置走不到，改走到 {reachable}（離旗標水平 {Vector2.Distance(new(reachable.X, reachable.Z), flag):f1} 米）");
            _asyncMove.MoveTo(reachable, false);
            return;
        }
        if (old == null)
        {
            if (fromDtr)
                Service.ChatGui.Print($"[{Service.PluginInterface.Manifest.Name}] {"No map flag, or no navmesh for this zone yet.".Loc()}");
            return;
        }
        var reason = status switch
        {
            NavmeshManager.ReachableNearStatus.NoStart => "you are not standing on the navmesh".Loc(),
            NavmeshManager.ReachableNearStatus.NotReady => "the connectivity index for this zone is not ready yet".Loc(),
            _ => "nothing within ?? m of the flag connects to where you are".Loc(MoveFlagReachRadius.ToString("f0")),
        };
        var key = $"{flag}|{status}";
        if (key != _moveFlagNoticeKey)
        {
            _moveFlagNoticeKey = key;
            var notice = fromDtr
                ? "Move to map flag: no reachable spot near the flag (??); walking toward the point under the flag instead, which may stop short.".Loc(reason)
                : "/vnav moveflag: no reachable spot near the flag (??); walking toward the point under the flag instead, which may stop short.".Loc(reason);
            Service.ChatGui.Print($"[{Service.PluginInterface.Manifest.Name}] {notice}");
        }
        Service.Log.Information($"[moveflag] 旗標附近找不到走得到的落點（{status}），退回旗標正下方的落點 {old.Value}");
        _asyncMove.MoveTo(old.Value, false);
    }

    private void AlignCameraCommand(string arg)
    {
        arg = arg.ToLower();
        if (arg == "true" || arg == "yes" || arg == "enable")
            Service.Config.AlignCameraToMovement = true;
        else if (arg == "false" || arg == "no" || arg == "disable")
            Service.Config.AlignCameraToMovement = false;
        return;
    }
}
