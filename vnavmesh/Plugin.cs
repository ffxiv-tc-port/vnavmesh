using Dalamud.Common;
using Dalamud.Game.Command;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using Navmesh.Movement;
using System;
using System.IO;
using System.Numerics;
using System.Reflection;
using System.Runtime.ExceptionServices;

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
        // 與上游不同：包起來。ClientStructs 與 Dalamud 共用同一份（Private=false），Dalamud 啟動時已 Setup／Register／Resolve 過，
        // 這三步實際上都是空操作；反射摸 Dalamud internal 型別一旦對不上，不包的話整個插件載入失敗。
        Exception? csSetupError = null;
        try
        {
            var dalamudRoot = dalamud.GetType().Assembly.
                    GetType("Dalamud.Service`1", true)!.MakeGenericType(dalamud.GetType().Assembly.GetType("Dalamud.Dalamud", true)!).
                    GetMethod("Get")!.Invoke(null, BindingFlags.Default, null, Array.Empty<object>(), null);
            var dalamudStartInfo = (DalamudStartInfo)dalamudRoot?.GetType().GetProperty("StartInfo", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(dalamudRoot)!;
            InteropGenerator.Runtime.Resolver.GetInstance.Setup(0, dalamudStartInfo.GameVersion?.ToString() ?? "", new(Path.Combine(dalamud.ConfigDirectory.FullName, "cs.json")));
            FFXIVClientStructs.Interop.Generated.Addresses.Register();
            InteropGenerator.Runtime.Resolver.GetInstance.Resolve();
        }
        catch (Exception ex)
        {
            csSetupError = ex;
        }

        dalamud.Create<Service>();
        if (csSetupError != null)
            Service.Log.Information($"[Plugin] 略過 ClientStructs 位址解析的重複初始化（{csSetupError.GetType().Name}: {csSetupError.Message}）；Dalamud 啟動時已解析過，導航功能不受影響。");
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
        _dtrProvider.SetToggleWindowAction(() => _wndMain.IsOpen ^= true);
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
        var pt = MapUtils.FlagToPoint(_navmeshManager.Query);
        if (pt == null)
            return;
        _asyncMove.MoveTo(pt.Value, fly);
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
