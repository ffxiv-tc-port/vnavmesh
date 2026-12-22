using FFXIVClientStructs.FFXIV.Client.Game.Control;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using FFXIVClientStructs.FFXIV.Client.System.Framework;
using System;

namespace Navmesh.Movement;

// 呼叫遊戲自己的「開始潛水」函式（按「飛行/潛水：下降」鍵時遊戲呼叫的同一支）：前提檢查、動畫、封包都由它自己做，
// 插件不寫遊戲記憶體、不組封包。改版日檢查：~/.claude/tools/sigscan/vnav_dive_sig_check.py（DIVE_SIG_DONE status=ok 才出貨）。
// 契約：建構子不擲例外；特徵碼 A／B 各正好 1 處、交叉驗證（DiveGate.Validate）都過才可用，否則 DisabledReason 非 null、永不呼叫。
// 跨幀只存程式碼位址與 PlayerController 相對 Control 的位移，物件位址每次呼叫前重算。
internal sealed unsafe class DiveTrigger
{
    private const string SigDive = "48 89 5C 24 ?? 57 48 81 EC ?? ?? ?? ?? 48 8B 05 ?? ?? ?? ?? 48 33 C4 48 89 84 24 ?? ?? ?? ?? 48 8B 1D ?? ?? ?? ?? 48 8D 54 24";
    private const string SigActorControlBranch = "85 C0 75 ?? 48 8D 0D ?? ?? ?? ?? E8 ?? ?? ?? ?? E9 ?? ?? ?? ?? 83 F8 01 0F 85 ?? ?? ?? ?? 48 8D 0D ?? ?? ?? ?? E8";
    public const uint DiveUnlockLink = 340;

    private readonly nint _dive;
    private readonly nint _pcOffset;

    public string? DisabledReason { get; }

    public DiveTrigger()
    {
        try
        {
            DisabledReason = Resolve(out _dive, out _pcOffset);
        }
        catch (Exception ex)
        {
            _dive = 0;
            DisabledReason = $"解析時發生例外：{ex.Message}";
        }
        if (DisabledReason == null)
            Service.Log.Information($"[自動潛水] 潛水函式 0x{_dive:X}，PlayerController＝Control+0x{_pcOffset:X}（設定關著時不會呼叫）");
        else
            Service.Log.Information($"[自動潛水] 特徵碼交叉驗證不過，自動潛水停用：{DisabledReason}");
    }

    private static string? Resolve(out nint dive, out nint pcOffset)
    {
        dive = pcOffset = 0;
        var a = Service.SigScanner.ScanAllText(SigDive);
        if (a.Length != 1)
            return $"特徵碼 A 命中 {a.Length} 處（要正好 1 處）";
        var b = Service.SigScanner.ScanAllText(SigActorControlBranch);
        if (b.Length != 1)
            return $"特徵碼 B 命中 {b.Length} 處（要正好 1 處）";
        if (Control.Addresses.Instance.Value == 0)
            return "Control 位址解不出來";

        // 只讀剛比對過的那段程式碼位元組。
        var decoded = DiveGate.DecodeB(new ReadOnlySpan<byte>((void*)b[0], DiveGate.SigBLength), b[0]);
        var control = (nint)Control.Instance();
        var reason = DiveGate.Validate(a[0], decoded, control, sizeof(Control));
        if (reason != null)
            return reason;
        dive = a[0];
        pcOffset = decoded.PlayerController1 - control;
        return null;
    }

    /// <summary>潛水前提檢查會把 Framework 的碰撞模組（CS Framework.BGCollisionModule）當 this 傳給射線函式、自己不判 null。</summary>
    public static bool CollisionReady
    {
        get
        {
            if (Framework.Addresses.Instance.Value == 0)
                return false;
            var fw = Framework.Instance();
            return fw != null && fw->BGCollisionModule != null;
        }
    }

    /// <summary>true／false＝已解鎖／未解鎖；null＝位址解不出來、判不出來（交給遊戲自己檢查）。</summary>
    public static bool? DiveUnlocked()
    {
        if (UIState.Addresses.Instance.Value == 0 || UIState.Addresses.IsUnlockLinkUnlocked.Value == 0)
            return null;
        return UIState.Instance()->IsUnlockLinkUnlocked(DiveUnlockLink);
    }

    /// <summary>
    /// 只在框架執行緒呼叫。回 null＝沒有呼叫（停用、位址解不出來或碰撞模組是 0）；否則是遊戲函式的回傳值（只供診斷，成敗看 Diving）。
    /// </summary>
    public bool? TryDive()
    {
        if (DisabledReason != null || _dive == 0 || Control.Addresses.Instance.Value == 0 || !CollisionReady)
            return null;
        var pc = (nint)Control.Instance() + _pcOffset;
        return ((delegate* unmanaged<nint, byte>)_dive)(pc) != 0;
    }
}
