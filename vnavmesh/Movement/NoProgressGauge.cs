using System;
using System.Collections.Generic;

namespace Navmesh.Movement;

// IPC Path.NoProgressMs／Path.NoProgressMsOwned 的純邏輯：不碰 Dalamud 與遊戲記憶體，離線探針直接編譯這一份。
// 時間一律是 Stopwatch 時戳（單調）；框架執行緒每幀算出錨點、Volatile 發佈一個 long，IPC 端只讀它換算毫秒。
// 契約：沒有路徑、不在計時、非擁有者、時間倒退一律回 0；結果夾在 [0, int.MaxValue]，不擲例外。

/// <summary>「路徑多久沒有進展」的錨點計算與讀取換算。</summary>
internal static class NoProgressGauge
{
    /// <summary>發佈值為此＝這一幀不計時（沒有路徑，或處在可以不動的狀態）。</summary>
    public const long NotCounting = 0;

    /// <summary>
    /// 框架執行緒：由 <see cref="ProgressStallWatch.NoProgressSince"/> 算出這一幀要發佈的錨點時戳。
    /// <paramref name="heldByGame"/> 為 true＝遊戲讓角色停著（只影響本端點，不影響卡住診斷 log）：
    /// 這一幀不計時，並把 <paramref name="lastHeldTs"/> 推到現在，解除後從那一刻重新起算。
    /// </summary>
    public static long Anchor(DateTime? stallSince, DateTime now, long nowTs, long frequency, bool heldByGame, ref long lastHeldTs)
    {
        if (heldByGame)
        {
            lastHeldTs = nowTs;
            return NotCounting;
        }
        if (stallSince is not { } since || nowTs <= 0 || frequency <= 0)
            return NotCounting;

        var ageTs = Math.Max(0.0, (now - since).TotalSeconds) * frequency;
        var anchor = ageTs >= nowTs ? 1 : nowTs - (long)ageTs;
        return Math.Max(Math.Max(anchor, lastHeldTs), 1);
    }

    /// <summary>
    /// 任何執行緒：把發佈的錨點換成毫秒。<paramref name="pathStartTs"/> 是目前路徑開始的時戳，
    /// 取兩者較晚者 ⇒ 剛換上的新路徑不會讀到上一條路徑留下、還沒被下一幀蓋掉的錨點。
    /// </summary>
    public static int ElapsedMs(long nowTs, long anchorTs, long pathStartTs, int waypointCount, long frequency)
    {
        if (waypointCount <= 0 || anchorTs <= NotCounting || frequency <= 0)
            return 0;
        var start = Math.Max(anchorTs, pathStartTs);
        if (nowTs <= start)
            return 0;
        var ms = (nowTs - start) * 1000.0 / frequency;
        return ms >= int.MaxValue ? int.MaxValue : (int)ms;
    }

    /// <summary>Owned 版的擁有者判斷：<paramref name="queryOwner"/> 已正規化（null＝沒給），序數比對。</summary>
    public static bool IsOwner(string? currentOwner, string? queryOwner)
        => queryOwner != null && string.Equals(currentOwner, queryOwner, StringComparison.Ordinal);
}

/// <summary>
/// 「哪個插件在用這個端點」的首次記錄判斷。IPC 從呼叫端執行緒進來，所以自帶鎖；鎖內只碰集合與計數。
/// 走訪堆疊很貴、而消費端多半每幀呼叫 ⇒ 帶擁有者的只在第一次看到該擁有者時走訪；
/// 沒擁有者的每 <see cref="SampleIntervalMs"/> 抽樣連續 <see cref="SampleBurst"/> 次，同一幀排在後面的插件也抽得到。
/// </summary>
internal sealed class FirstCallerRegistry
{
    public const long SampleIntervalMs = 10_000;
    public const int SampleBurst = 8;
    public const int MaxKeys = 64;

    private readonly object _lock = new();
    private readonly HashSet<string> _owners = new(StringComparer.Ordinal);
    private readonly HashSet<string> _plugins = new(StringComparer.Ordinal);
    private bool _sampledOnce;
    private long _lastSampleMs;
    private int _burstLeft;

    /// <summary>這次呼叫要不要走訪堆疊找呼叫端。</summary>
    public bool ShouldIdentify(string? owner, long nowMs)
    {
        lock (_lock)
        {
            if (owner != null)
                return _owners.Count < MaxKeys && _owners.Add(owner);
            if (_burstLeft > 0)
            {
                --_burstLeft;
                return true;
            }
            if (_sampledOnce && nowMs - _lastSampleMs < SampleIntervalMs)
                return false;
            _sampledOnce = true;
            _lastSampleMs = nowMs;
            _burstLeft = SampleBurst - 1;
            return true;
        }
    }

    /// <summary>true＝這個插件第一次用這個端點，要記一行。</summary>
    public bool FirstUse(string endpoint, string plugin)
    {
        lock (_lock)
            return _plugins.Count < MaxKeys && _plugins.Add(endpoint + "|" + plugin);
    }
}
