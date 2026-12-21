using System.Numerics;

namespace Navmesh.Movement;

// 卡住自動重算（設定 AutoRepathOnStuck）的純邏輯：不碰 Dalamud 與遊戲記憶體，離線探針直接編譯這一份。只在框架執行緒呼叫。
// 契約：同一終點（相差 ≤0.5 米）最多重算 MaxAttempts 次，兩次至少隔 TriggerMs；用完只回一次 Exhausted，之後恆 None；
// 終點換了或 Reset（路徑清空、不是可重算的路徑）才重新計數。Step 不配置記憶體。
internal sealed class StuckRepathGate
{
    public const int TriggerMs = 2500;
    public const int MaxAttempts = 3;
    private const float SameDestinationSq = 0.5f * 0.5f;

    public enum Decision { None, Repath, Exhausted }

    private int _attempts;
    private bool _exhaustedReported;
    private long _lastMs = long.MinValue / 2;
    private Vector3 _dest;

    public int Attempts => _attempts;

    public void Reset()
    {
        _attempts = 0;
        _exhaustedReported = false;
        _lastMs = long.MinValue / 2;
    }

    /// <param name="noProgressMs">FollowPath 的「多久沒有進展」（同 IPC Path.NoProgressMs，讓位、移動被壓住、轉場時為 0）。</param>
    public Decision Step(long nowMs, int noProgressMs, Vector3 dest)
    {
        if (_attempts > 0 && Vector3.DistanceSquared(dest, _dest) > SameDestinationSq)
            Reset();
        if (noProgressMs < TriggerMs || nowMs - _lastMs < TriggerMs)
            return Decision.None;
        _dest = dest;
        _lastMs = nowMs;
        if (_attempts < MaxAttempts)
        {
            ++_attempts;
            return Decision.Repath;
        }
        if (_exhaustedReported)
            return Decision.None;
        _exhaustedReported = true;
        return Decision.Exhausted;
    }
}
