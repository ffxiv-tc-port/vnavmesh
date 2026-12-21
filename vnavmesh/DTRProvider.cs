using Dalamud.Game.Gui.Dtr;
using Dalamud.Game.Text.SeStringHandling;
using Dalamud.Game.Text.SeStringHandling.Payloads;
using Navmesh.Movement;
using System;

namespace Navmesh;

// 資訊列點擊動作。數值存進設定檔 ⇒ 只能往後加、不可重排；認不得的值當成 ToggleMainWindow。
public enum DtrClickAction
{
    ToggleMainWindow,
    MoveToFlag,
    PauseResume,
    StopMovement,
    ReloadNavmesh,
}

public class DTRProvider : IDisposable
{
    private NavmeshManager _manager;
    private AsyncMoveRequest _asyncMove;
    private FollowPath _followPath;
    private IDtrBarEntry _dtrBarEntry;

    // 上一次寫進資訊列時的輸入；null＝還沒寫過。只在框架執行緒讀寫。
    // 建置進度以畫面上的百分比字串當鍵：進度每塊 tile 都在變，顯示只到整數百分比。
    private (bool Building, bool HasMesh, bool Moving, int Queued, bool Degraded, bool Paused, DtrClickAction Left, DtrClickAction Right)? _lastKey;
    private string _lastPercent = "";

    public DTRProvider(NavmeshManager manager, AsyncMoveRequest asyncMove, FollowPath followPath)
    {
        _manager = manager;
        _asyncMove = asyncMove;
        _followPath = followPath;
        _dtrBarEntry = Service.DtrBar.Get("vnavmesh");
    }

    private Action? _toggleWindow;

    // 「暫停」改的是使用者的移動開關（FollowPath.MovementAllowed）；路徑結束時由 Update 還原，免得之後的路徑都不動。
    private bool _pausedByDtr;

    /// <summary>
    /// 開關主視窗的動作（vnavmesh 沒有獨立設定視窗）。由 Plugin 在建立視窗之後注入。
    /// </summary>
    public void SetToggleWindowAction(Action toggleWindow)
    {
        _toggleWindow = toggleWindow;
        _dtrBarEntry.OnClick = OnClick;
    }

    private bool IsMoving => _asyncMove.TaskInProgress || _followPath.WaypointCount > 0;

    private DtrClickAction ActionFor(bool right, bool moving)
        => right ? Service.Config.DtrRightClick : moving ? Service.Config.DtrLeftClickMoving : Service.Config.DtrLeftClickIdle;

    private void OnClick(DtrInteractionEvent e)
    {
        try
        {
            Execute(ActionFor(e.ClickType == MouseClickType.Right, IsMoving));
        }
        catch (Exception ex)
        {
            Service.Log.Error(ex, "[DTR] 點擊動作失敗");
        }
    }

    private void Execute(DtrClickAction action)
    {
        switch (action)
        {
            case DtrClickAction.MoveToFlag:
                var pt = _manager.Query is { } q ? MapUtils.FlagToPoint(q) : null;
                if (pt != null)
                    _asyncMove.MoveTo(pt.Value, false);
                else
                    Service.ChatGui.Print($"[{Service.PluginInterface.Manifest.Name}] {"No map flag, or no navmesh for this zone yet.".Loc()}");
                break;
            case DtrClickAction.PauseResume:
                if (_pausedByDtr && !_followPath.MovementAllowed)
                {
                    _followPath.MovementAllowed = true;
                    _pausedByDtr = false;
                    Service.Log.Information("[DTR] 繼續移動");
                }
                else if (IsMoving && _followPath.MovementAllowed)
                {
                    _followPath.MovementAllowed = false;
                    _pausedByDtr = true;
                    Service.Log.Information("[DTR] 暫停移動（路徑保留；再按一次繼續，路徑結束時自動恢復）");
                }
                break;
            case DtrClickAction.StopMovement:
                _followPath.StopFromCommand("資訊列:停止");
                break;
            case DtrClickAction.ReloadNavmesh:
                _manager.Reload(true);
                break;
            default:
                _toggleWindow?.Invoke();
                break;
        }
    }

    private static string ActionLabel(DtrClickAction a) => a switch
    {
        DtrClickAction.MoveToFlag => "走到地圖標記",
        DtrClickAction.PauseResume => "暫停／繼續移動",
        DtrClickAction.StopMovement => "停止移動",
        DtrClickAction.ReloadNavmesh => "重新載入導航網格",
        _ => "開啟／關閉 vnavmesh 主視窗",
    };

    public void Dispose()
    {
        _dtrBarEntry.Remove();
    }

    public void Update()
    {
        // 使用者在別處重新允許移動、或路徑已結束 ⇒ 暫停作廢（後者要把開關還原）。
        if (_pausedByDtr && (_followPath.MovementAllowed || !IsMoving))
        {
            _followPath.MovementAllowed = true;
            _pausedByDtr = false;
        }

        _dtrBarEntry.Shown = Service.Config.EnableDTR;
        if (_dtrBarEntry.Shown)
        {
            // DTR 是很擠的空間：狀態用圖示表達，不寫「Mesh: 」這種每次都一樣的前綴。
            //   Aethernet（網路節點）＝ 網格就緒
            //   FlyZone            ＝ 正在尋路或移動中
            //   Warning            ＝ 建置中（後面帶百分比，那是數字不是狀態，硬塞圖示會丟資訊）
            //   NoCircle           ＝ 沒有網格
            var loadProgress = _manager.LoadTaskProgress;
            var asyncMoveActive = _asyncMove.TaskInProgress;
            var isMoving = _followPath.WaypointCount > 0;
            // 文字、提示與快取鍵都用同一份快照：分開讀的話網格在中途換代會讓快取卡在舊畫面。
            var hasMesh = _manager.Navmesh != null;
            var numQueued = Service.Config.ShowQueryStatusInDTR ? _manager.NumQueuedPathfindRequests : 0;
            var degraded = FeatureHealth.Entries.Count > 0;

            // 值沒變就不重設；節點重建或重新顯示時 Dalamud 會用保存的 Text 自己重寫。
            Span<char> percent = stackalloc char[64];
            var percentLen = 0;
            if (loadProgress >= 0 && !(loadProgress * 100).TryFormat(percent, out percentLen, "f0"))
                percentLen = -1;
            var paused = _pausedByDtr;
            var cfg = Service.Config;
            var key = (loadProgress >= 0, hasMesh, asyncMoveActive || isMoving, numQueued, degraded, paused, (asyncMoveActive || isMoving) ? cfg.DtrLeftClickMoving : cfg.DtrLeftClickIdle, cfg.DtrRightClick);
            if (percentLen >= 0 && _lastKey == key && percent[..percentLen].SequenceEqual(_lastPercent))
                return;
            _lastKey = percentLen >= 0 ? key : null;
            _lastPercent = percentLen > 0 ? new string(percent[..percentLen]) : "";

            BitmapFontIcon icon;
            var detail = string.Empty;

            if (loadProgress >= 0)
            {
                icon = BitmapFontIcon.Warning;
                detail = $"{loadProgress * 100:f0}%";
            }
            else if (!hasMesh)
            {
                icon = BitmapFontIcon.NoCircle;
            }
            else if (asyncMoveActive || isMoving)
            {
                icon = BitmapFontIcon.FlyZone;
            }
            else
            {
                icon = BitmapFontIcon.Aethernet;
            }

            // 佇列深度是「有幾件事在排隊」，圖示表達不了，只在真的有排隊時才佔位。
            if (numQueued > 0)
                detail = detail.Length > 0 ? $"{detail} +{numQueued}" : $"+{numQueued}";

            _dtrBarEntry.Text = detail.Length > 0
                ? new SeString(new IconPayload(icon), new TextPayload(detail))
                : new SeString(new IconPayload(icon));

            // 圖示化之後光看畫面認不出是哪個外掛，所以提示要把「這是什麼、圖示代表什麼」講完整。
            var state = loadProgress >= 0 ? $"導航網格建置中 {loadProgress * 100:f0}%"
                      : !hasMesh ? "沒有導航網格"
                      : asyncMoveActive || isMoving ? (paused ? "尋路／移動中（已從資訊列暫停）" : "尋路／移動中")
                      : "導航網格就緒";
            _dtrBarEntry.Tooltip = new SeString(new TextPayload(
                $"vnavmesh — 導航網格\n目前：{state}\n\n" +
                "圖示：乙太網＝就緒／飛行區＝尋路中／警告＝建置中／禁止＝沒有網格\n" +
                ClickHint(key.Item7, key.Item8) +
                (degraded ? "\n\n部分功能因遊戲改版後位址對不上而停用，詳見 vnavmesh 主視窗（/vnav）。" : "")));
        }
    }

    // 左右鍵同一個動作時合成一行，預設設定下的提示與以前一字不差。
    private static string ClickHint(DtrClickAction left, DtrClickAction right)
        => left == right ? $"左鍵／右鍵：{ActionLabel(left)}" : $"左鍵：{ActionLabel(left)}\n右鍵：{ActionLabel(right)}";
}
