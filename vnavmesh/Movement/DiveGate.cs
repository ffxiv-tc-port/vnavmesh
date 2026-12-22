using System;

namespace Navmesh.Movement;

// 自動潛水（設定 AutoDiveFromSurface）的純邏輯：不碰 Dalamud 與遊戲記憶體，離線探針直接編譯這一份。只在框架執行緒呼叫。
// 契約：同一條路徑（路徑陣列）兩次呼叫至少隔 CooldownMs、連續失敗最多 MaxAttempts 次；呼叫後 PauseMs 內回 Pause（暫停水平推進），
// 期間看到 Diving 就算成功並歸零；第 MaxAttempts 次的暫停結束仍沒潛水、而且還需要潛水＝只回一次 Exhausted，之後恆 None。
// 成敗只看 Diving，不看遊戲函式的回傳值。Step 不配置記憶體。
internal sealed class DiveGate
{
    public const int CooldownMs = 4500;
    public const int PauseMs = 2000;
    public const int MaxAttempts = 3;
    public const int WalkWriteFreshMs = 500;
    public const float MinDrop = 1.0f;

    public enum Decision { None, Call, Pause, Succeeded, Unavailable, Exhausted }

    public struct Input
    {
        public bool FeatureOn;
        public bool PathRunning;
        public bool MovementAllowed;
        public bool Yielding;
        public bool Swimming;
        public bool Diving;
        public bool InFlight;
        public bool Busy;
        public bool FlyPath;
        public float PlayerY;
        public float NextY;
        /// <summary>RMIWalk detour 最後一次在 movementAllowed 為真時寫入方向的時刻（同 nowMs 的時鐘）。</summary>
        public long LastWalkWriteMs;
        public bool OnFrameworkThread;
        /// <summary>特徵碼交叉驗證過、已解鎖（或判不出來）、碰撞模組非 0。</summary>
        public bool TriggerReady;
    }

    private object? _segment;
    private int _attempts;
    private long _lastCallMs = long.MinValue / 2;
    private long _pauseUntilMs = long.MinValue / 2;
    private bool _exhausted;
    private bool _unavailableReported;

    public int Attempts => _attempts;

    /// <summary>除了「剛寫過走路方向」與冷卻以外，現在是不是「該潛下去」的狀態。</summary>
    public static bool Wants(in Input s)
        => s.FeatureOn && s.PathRunning && s.MovementAllowed && !s.Yielding && s.OnFrameworkThread
        && s.Swimming && !s.Diving && !s.InFlight && !s.Busy
        && s.FlyPath && s.PlayerY - s.NextY >= MinDrop;

    public void Reset(object? segment)
    {
        _segment = segment;
        _attempts = 0;
        _lastCallMs = long.MinValue / 2;
        _pauseUntilMs = long.MinValue / 2;
        _exhausted = false;
        _unavailableReported = false;
    }

    /// <param name="segment">目前路徑的識別（路徑陣列）；換了就重新計數。</param>
    public Decision Step(long nowMs, in Input s, object segment)
    {
        if (!ReferenceEquals(segment, _segment))
            Reset(segment);

        if (s.Diving)
        {
            var had = _attempts > 0;
            _attempts = 0;
            _pauseUntilMs = long.MinValue / 2;
            return had ? Decision.Succeeded : Decision.None;
        }
        if (_exhausted)
            return Decision.None;
        if (nowMs < _pauseUntilMs)
            return Decision.Pause;
        if (!Wants(s))
            return Decision.None;
        if (_attempts >= MaxAttempts)
        {
            _exhausted = true;
            return Decision.Exhausted;
        }
        if (!s.TriggerReady)
        {
            if (_unavailableReported)
                return Decision.None;
            _unavailableReported = true;
            return Decision.Unavailable;
        }
        if (nowMs - s.LastWalkWriteMs > WalkWriteFreshMs || nowMs - _lastCallMs < CooldownMs)
            return Decision.None;

        ++_attempts;
        _lastCallMs = nowMs;
        _pauseUntilMs = nowMs + PauseMs;
        return Decision.Call;
    }

    // ---- 特徵碼交叉驗證（純函式；DiveTrigger 只把掃到的位址與位元組交進來） ----

    public const int SigBLength = 42;

    public readonly record struct BDecoded(nint PlayerController1, nint Dive, nint PlayerController2, nint Surface);

    // B＝85 C0 75 ?? | 48 8D 0D [rel] | E8 [rel] | E9 ?? ?? ?? ?? | 83 F8 01 | 0F 85 ?? ?? ?? ?? | 48 8D 0D [rel] | E8 [rel]
    public static BDecoded DecodeB(ReadOnlySpan<byte> b, nint at)
    {
        if (b.Length < SigBLength)
            throw new ArgumentException("B 的位元組不足", nameof(b));
        static nint Rel(ReadOnlySpan<byte> b, nint at, int off) => at + off + 4 + BitConverter.ToInt32(b.Slice(off, 4));
        return new(Rel(b, at, 7), Rel(b, at, 12), Rel(b, at, 33), Rel(b, at, 38));
    }

    /// <summary>回 null＝三個條件都成立（可以啟用）；否則回停用原因。</summary>
    public static string? Validate(nint diveFromA, in BDecoded b, nint control, int controlSize)
    {
        if (diveFromA == 0 || diveFromA != b.Dive)
            return $"A 與 B 解出的潛水函式不同（A=0x{diveFromA:X}、B=0x{b.Dive:X}）";
        if (b.PlayerController1 != b.PlayerController2)
            return $"B 的兩個 PlayerController 不同（0x{b.PlayerController1:X}、0x{b.PlayerController2:X}）";
        if (control == 0 || b.PlayerController1 < control || b.PlayerController1 >= control + controlSize)
            return $"PlayerController 0x{b.PlayerController1:X} 不在 Control [0x{control:X}, +0x{controlSize:X}) 之內";
        return null;
    }
}
