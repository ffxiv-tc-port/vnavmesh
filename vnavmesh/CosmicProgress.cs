using FFXIVClientStructs.FFXIV.Client.Game.WKS;

namespace Navmesh;

/// <summary>宇宙探索（月面基地／渴望灣）的全服建設階段。</summary>
/// <remarks>資料來源：WKSManager.DevGrade（FFXIVClientStructs 注明為 WKSDevGrade 表的 RowId）。
/// 🔴 執行緒約定：Update() 只由主（framework）執行緒呼叫（NavmeshManager.Update）；
/// DevGrade 由網格建置的背景執行緒讀取。以 int 欄位存放，讀寫本身是原子的，不必上鎖 ——
/// 最壞情況是建置當下剛好跨階段而讀到舊值，下一次重建就會修正。
/// ⚠️ 安全邊界：只讀 WKSManager 的一個 scalar 欄位（0x52 的 ushort），不解參考它底下
/// 任何子模組指標（MissionModule／MechaEventModule 之類在台服未逐一驗證過結構）。
/// Instance() 為 null 時保留上一次的已知值。</remarks>
internal static class CosmicProgress
{
    // 0 = 尚未觀察到（未登入，或還沒載入過宇宙探索模組）。
    public static int DevGrade { get; private set; }

    // 各「期」的建設階段門檻，取自 WKSPioneeringTrail 表
    // （第1期=0、第2期=4、第3期=8、第4期=14、第5期=18…）。索引＝期數-1。
    // ⚠️ 這張表**只用於顯示**「目前第幾期」。捷徑閘門用的是各群組自己帶的門檻值，
    // 兩者不互相依賴 —— 就算日後資料片改動期數編排，捷徑閘門也不會跟著錯。
    private static readonly int[] PhaseThresholds = [0, 4, 8, 14, 18, 21, 24, 30, 33, 37, 43, 49, 55, 58, 62, 62];

    // 目前是第幾期（1 起算）；尚未觀察到時回 0。
    public static int CurrentPhase => PhaseForGrade(DevGrade);

    // 門檻值對應到第幾期，供顯示用；對不上時回 0。
    public static int PhaseForThreshold(int minDevGrade)
    {
        for (var i = 0; i < PhaseThresholds.Length; ++i)
            if (PhaseThresholds[i] == minDevGrade)
                return i + 1;
        return 0;
    }

    // 建設階段是否還沒達到 minDevGrade。
    // ⚠️ 刻意「不確定就放行」：DevGrade 尚未觀察到（0）時一律回 false，讓端點預檢照常
    // 把關 —— 這樣即使這整套推論是錯的，最壞也只是回到加入閘門之前的行為，不會把本來
    // 能用的捷徑全部關掉。
    public static bool IsBelow(int minDevGrade, out int current)
    {
        current = DevGrade;
        return current > 0 && current < minDevGrade;
    }

    public static unsafe void Update()
    {
        // 位址解不出來時 Instance() 會擲例外，而這裡是 NavmeshManager.Update 的第一步（擲出＝整個外掛每幀停擺）。
        // 只停用建設階段追蹤：DevGrade 維持「尚未觀察到」，捷徑閘門照既有設計放行，改由場景偵測與端點預檢把關。
        if (WKSManager.Addresses.Instance.Value == 0)
        {
            FeatureHealth.Report("wks.devGrade",
                "Cosmic exploration construction stage tracking is off (address not found): custom links are gated by scene detection and endpoint checks only.",
                "[CosmicProgress] WKSManager 的位址解不出來（遊戲改版後常見），只停用宇宙探索建設階段追蹤："
              + "階段視為尚未觀察到，自訂捷徑改由場景偵測與端點預檢把關，導航本身不受影響。");
            return;
        }

        var mgr = WKSManager.Instance();
        if (mgr == null)
            return; // 保留上次已知值

        int grade = mgr->DevGrade;
        if (grade <= 0 || grade == DevGrade)
            return;

        DevGrade = grade;

        // 只影響 log 文案：DevGrade 是每個星球各一個值，換星球時跳動不是推進，
        // 所以「推進」只拿同一區域上次記到的值比。網格快取跟著 festival 層自然失效，不靠這裡。
        var territory = (uint)Service.ClientState.TerritoryType;
        var name = Service.LuminaRow<Lumina.Excel.Sheets.TerritoryType>(territory)?.PlaceName.ValueNullable?.Name.ExtractText();
        var zone = string.IsNullOrEmpty(name) ? $"區域 {territory}" : name;
        var hadPrev = _lastGradeByTerritory.TryGetValue(territory, out var prevHere);
        _lastGradeByTerritory[territory] = grade;

        if (hadPrev && prevHere != grade)
            Service.Log.Information($"[CosmicProgress] {zone}的宇宙探索建設階段推進：{prevHere} -> {grade}（第 {CurrentPhase} 期）。自訂捷徑閘門會在下次建置網格時套用新階段。");
        else
            Service.Log.Information($"[CosmicProgress] 目前在{zone}，宇宙探索建設階段：{grade}（第 {CurrentPhase} 期）。");
    }

    // 只供 log 判斷「同一區域是否推進」；主執行緒專用（見類別的執行緒約定）。
    private static readonly System.Collections.Generic.Dictionary<uint, int> _lastGradeByTerritory = [];

    private static int PhaseForGrade(int grade)
    {
        if (grade <= 0)
            return 0;
        var phase = 0;
        for (var i = 0; i < PhaseThresholds.Length; ++i)
            if (grade >= PhaseThresholds[i])
                phase = i + 1;
        return phase;
    }
}
