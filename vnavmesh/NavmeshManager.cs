using Dalamud.Game.ClientState.Conditions;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.LayoutEngine;
using FFXIVClientStructs.FFXIV.Common.Component.BGCollision.Math;
using Navmesh.Movement;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace Navmesh;

// manager that loads navmesh matching current zone and performs async pathfinding queries
public sealed class NavmeshManager : IDisposable
{
    public bool UseRaycasts = true;
    public bool UseStringPulling = true;

    // 🔴 CurrentKey 不是「只有框架執行緒碰」的狀態 —— 讀取點橫跨三條執行緒。
    // 刻意**不**把欄位標成 volatile：與 _generation / _loadTaskProgress / _numActivePathfinds
    // 統一採「欄位是普通的、每個存取點自己講清楚」這一種形狀（那三個是 CS0420 迫使的，
    // 這個為了一致）。
    private string _currentKey = "";

    /// <summary>unique string representing currently loaded navmesh（空字串＝什麼都沒載入）</summary>
    public string CurrentKey => Volatile.Read(ref _currentKey);

    // 只給 log 顯示的中文區域名，與 _currentKey 一起換；不參與任何比對。
    private string _currentZoneLabel = "";

    // 目前區域鍵裡的住宅分區（0＝不分區），與 _currentKey 一起換；只在框架執行緒讀寫，建置時抄進 SceneDefinition 組快取鍵。
    private byte _currentDivision;

    // 目前（或建置中）網格是否帶向上跳躍連結；Reload 時從設定抄下。Update 發現設定不同才重載 ⇒ 設定關且沒動過時永不因此重建。
    private bool _meshUpwardJumps;

    /// <summary>
    /// 同一代的導航網格與查詢物件，<b>永遠成對</b>。
    /// 🔑 參考型別的指派是原子的 ⇒ 讀到的永遠是完整的一代，不會是半舊半新。
    /// </summary>
    public sealed class MeshGeneration(Navmesh? mesh, NavmeshQuery? query, long epoch = 0)
    {
        public readonly Navmesh? Mesh = mesh;
        public readonly NavmeshQuery? Query = query;
        /// <summary>發佈這一代時的 <see cref="MeshEpoch"/>。</summary>
        public readonly long Epoch = epoch;

        // 連通索引跟著這一代：換代＝新物件＝重建，不會沿用舊網格的索引。
        private Task<MeshConnectivity?>? _connectivity;

        /// <summary>這一代的連通索引；第一次呼叫時在執行緒池開始建，從不阻塞。沒有網格或建置失敗＝結果 null。任何執行緒可呼叫。</summary>
        public Task<MeshConnectivity?> ConnectivityTask()
        {
            if (Volatile.Read(ref _connectivity) is { } existing)
                return existing;
            if (Mesh == null)
                return Task.FromResult<MeshConnectivity?>(null);
            var tcs = new TaskCompletionSource<MeshConnectivity?>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (Interlocked.CompareExchange(ref _connectivity, tcs.Task, null) is { } raced)
                return raced;
            var mesh = Mesh.Mesh;
            var epoch = Epoch;
            Task.Run(() =>
            {
                try
                {
                    var c = MeshConnectivity.Build(mesh, false);
                    Service.Log.Information($"[NavmeshManager] 連通索引建好（世代 {epoch}）：多邊形 {c.PolyCount}、分量 {c.ComponentCount}、最大分量 {c.LargestComponent}、分量間連結 {c.DagEdges}、{c.BuildMs:f0} ms、常駐約 {c.RetainedBytes / 1024} KB");
                    tcs.SetResult(c);
                }
                catch (Exception ex)
                {
                    Service.Log.Error(ex, $"[NavmeshManager] 連通索引建置失敗（世代 {epoch}）；這一代的 Query.Mesh.IsConnected 一律回 -1、ReachablePointNear 退回 PointOnFloor");
                    tcs.SetResult(null);
                }
            });
            return tcs.Task;
        }

        /// <summary>索引建好了才回，否則回 null 並（第一次時）開始建。</summary>
        public MeshConnectivity? ConnectivityIfReady() => ConnectivityTask() is { IsCompletedSuccessfully: true } t ? t.Result : null;
    }

    private static readonly MeshGeneration NoMesh = new(null, null);
    private MeshGeneration _generation = NoMesh;

    // 每次 PublishMesh（含清空）加一，只增不減；IPC Nav.MeshEpoch 與 Nav.PathfindWithStatus 的世代。
    private long _meshEpoch;

    public long MeshEpoch => Interlocked.Read(ref _meshEpoch);

    /// <summary>一次取得同一代的網格與查詢物件。<b>同一個流程裡要用到兩者時一律走這支</b>，不要分兩次讀下面兩個屬性。</summary>
    public MeshGeneration Current => Volatile.Read(ref _generation);

    public Navmesh? Navmesh => Current.Mesh;
    public NavmeshQuery? Query => Current.Query;
    public event Action<Navmesh?, NavmeshQuery?>? OnNavmeshChanged;

    /// <summary>
    /// 發佈新的一代，然後才通知訂閱者。
    /// ⚠️ 順序刻意是「先發佈再通知」。
    /// </summary>
    private void PublishMesh(Navmesh? mesh, NavmeshQuery? query)
    {
        var epoch = Interlocked.Increment(ref _meshEpoch);
        Volatile.Write(ref _generation, mesh == null && query == null ? NoMesh : new MeshGeneration(mesh, query, epoch));
        OnNavmeshChanged?.Invoke(mesh, query);
    }

    // 建置進度被「N 條建置執行緒」寫、被框架／繪製／IPC 呼叫端讀。
    // float 沒有 Interlocked.Increment/Add，但有 Interlocked.CompareExchange(ref float,...)
    // ⇒ 用 CAS 迴圈累加(見 AddLoadProgress)。
    // 每次載入各自一份、開始時換上、結束時只拿掉自己那份：被取消的建置還在收尾的 tile 只改自己那份，不動下一次的進度。
    private sealed class LoadProgress
    {
        public float Value;
    }

    private LoadProgress? _loadTaskProgress;

    // negative if load task is not running, otherwise in [0, 1] range
    public float LoadTaskProgress => Volatile.Read(ref _loadTaskProgress) is { } p ? Volatile.Read(ref p.Value) : -1;

    /// <summary>
    /// 把建置進度往上加。<b>會從多條建置執行緒同時被呼叫</b>，所以走 CAS 迴圈而不是 +=。
    /// </summary>
    private static void AddLoadProgress(LoadProgress progress, float delta)
    {
        // 讀到的舊值是別條執行緒剛寫的也沒關係：CompareExchange 回傳「比較當時的實際值」，
        // 與預期不符就代表有人插隊，重跑一次即可。競爭者最多 BuildMaxCores 條，而且
        // **每塊 tile 才呼叫一次(不是每幀)**，所以這個迴圈實際上幾乎不會轉第二圈。
        float old, updated;
        do
        {
            old = Volatile.Read(ref progress.Value);
            updated = old + delta;
        }
        while (Interlocked.CompareExchange(ref progress.Value, updated, old) != old);
    }

    // 🔴 這個欄位的每一個存取點都自己標明同步手法，不要再加裸讀寫：
    //   換上新的 ＝ Reload 的 Interlocked.Exchange（順手接手孤兒）
    //   清掉     ＝ ClearState 的 Interlocked.Exchange（贏者負責取消）
    //   讀       ＝ QueryPath 的 Volatile.Read（只讀一次，之後全程用區域變數）
    private CancellationTokenSource? _currentCTS; // this is signalled when mesh is unloaded, all pathfinding tasks that use it are then cancelled

    // 兩個 CTS 分工，不可合併成一個：
    //   _currentCTS  ＝「網格生命週期」。ClearState/Reload 用它，**載入工作本身也綁在它上面**。
    //   _pathfindCTS ＝「尋路批次」。CancelAllPathfinds 只取消這一個。
    // 尋路工作同時連結兩者，所以「網格被卸掉時尋路也要一起取消」的原有語意完全保留。
    private CancellationTokenSource _pathfindCTS = new();
    private Task _lastLoadQueryTask; // we limit the concurrency to max 1 running task (otherwise we'd need multiple Query objects, which aren't lightweight); note that each task completes on main thread!

    // _numActivePathfinds 被三種執行緒碰，所以讀寫兩側都要明確同步。
    // 讀取點跑在呼叫端執行緒上也**不套任何閘門**：這是純量原子讀，而 Nav.PathfindInProgress
    // 是會被輪詢的布林端點 —— 對它套會阻塞的閘門本身就是紅線。
    private int _numActivePathfinds;

    public bool PathfindInProgress => Volatile.Read(ref _numActivePathfinds) > 0;

    // 每次 Nav.PathfindCancelAll 加一（只增不減，任何執行緒可讀）。AsyncMoveRequest 在請求送出時記下它，
    // 之後比現值小＝那筆請求在取消之前送出，不再算路也不再移動。網格卸載／重載不加，排隊的同終點重送照舊重算。
    private long _pathfindCancelGeneration;

    public long PathfindCancelGeneration => Interlocked.Read(ref _pathfindCancelGeneration);

    /// <summary>
    /// 進行中以外、還在排隊的尋路筆數。
    /// </summary>
    public int NumQueuedPathfindRequests
    {
        get
        {
            var active = Volatile.Read(ref _numActivePathfinds);
            return active > 0 ? active - 1 : 0;
        }
    }

    private DirectoryInfo _cacheDir;

    // 寫進快取檔頭、讀快取時比對（見 Navmesh.Deserialize）。空字串＝取不到，不比對。
    private readonly string _gameVersion = "";

    // 🔴 IPC 全量重建的節流狀態。詳見 RebuildFromIPC 的說明。
    public static readonly TimeSpan IPCRebuildMinInterval = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan IPCRebuildHardCap = TimeSpan.FromMinutes(5);
    private DateTime _lastIPCRebuild = DateTime.MinValue;
    private DateTime _lastIPCRebuildSkipLog = DateTime.MinValue;
    private int _ipcRebuildSkipCount;

    // 🔑 鎖只蓋「取舊值＋排程＋寫回」三件事。Service.Framework.Run 在本 pin 一律是
    //    FrameworkThreadTaskFactory.StartNew(...)，
    //    **永遠只把工作排進佇列、不會就地執行 delegate**，所以持鎖期間不碰 ImGui、
    //    不做檔案 I/O、也不會重入這把鎖。
    private readonly object _taskChainLock = new();

    // -- 「尋路送出後遲遲沒有結果」診斷（見 ReportPathfindStall）-------------------
    // 🔴 純觀測：不取消、不重試、不動網格。
    private static readonly TimeSpan PathfindStallThreshold = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan PathfindStallReportInterval = TimeSpan.FromSeconds(30);
    private DateTime? _pathfindBusySince;
    private DateTime _lastPathfindStallReport = DateTime.MinValue;

    public unsafe NavmeshManager(DirectoryInfo cacheDir)
    {
        _cacheDir = cacheDir;
        _gameVersion = ReadGameVersion();
        cacheDir.Create(); // ensure directory exists

        // prepare a task with correct task scheduler that other tasks can be chained off
        _lastLoadQueryTask = Service.Framework.Run(() => Log("Tasks kicked off"));

        // 延後開始：載入時讓第一張網格先讀快取／建置，避免搶磁碟。
        if (Service.Config.AutoCleanMeshCache)
            StartCacheCleanup(automatic: true, TimeSpan.FromMinutes(1));
    }

    public void Dispose()
    {
        Log("Disposing");
        _cleanupCts.Cancel(); // 刻意不 Dispose：清理工作可能還在讀 Token
        ClearState();
    }

    public const string MeshCacheExtension = MeshCacheCleanup.Extension;

    // 正在讀或寫的快取檔名（含副檔名），清理時跳過；空字串＝沒有。任何執行緒用 Volatile 讀寫。
    private string _activeCacheFileName = "";
    private readonly CancellationTokenSource _cleanupCts = new();
    private int _cleanupRunning;
    private MeshCacheCleanup.Result? _lastCleanup;

    /// <summary>最近一次「清理用不到的快取」的結果；null＝這次載入還沒跑過（或之後被全部清除）。</summary>
    internal MeshCacheCleanup.Result? LastCacheCleanup => Volatile.Read(ref _lastCleanup);
    public bool CacheCleanupRunning => Volatile.Read(ref _cleanupRunning) != 0;

    // 契約：任何執行緒可呼叫、不擲例外；已有一次在跑就回 false。檔案 I/O 全在執行緒池，卸載時取消。
    public bool StartCacheCleanup(bool automatic, TimeSpan delay)
    {
        if (Interlocked.CompareExchange(ref _cleanupRunning, 1, 0) != 0)
            return false;
        var token = _cleanupCts.Token;
        var cacheDir = _cacheDir;
        var gameVersion = _gameVersion;
        _ = Task.Run(async () =>
        {
            try
            {
                if (delay > TimeSpan.Zero)
                    await Task.Delay(delay, token).ConfigureAwait(false);
                var r = MeshCacheCleanup.Run(MeshCacheCleanup.EnumerateCacheFiles(cacheDir),
                    name => string.Equals(name, Volatile.Read(ref _activeCacheFileName), StringComparison.OrdinalIgnoreCase),
                    Navmesh.Magic, Navmesh.Version, gameVersion, token);
                Volatile.Write(ref _lastCleanup, r);
                Service.Log.Information($"[NavmeshManager] {(automatic ? "自動" : "手動")}清理用不到的導航網格快取：刪除 {r.Deleted} 個 {MeshCacheExtension} 檔（{r.DeletedBytes / 1048576.0:f1} MB；舊檔名格式 {r.OldKeyFormat}、舊快取格式 {r.OldFormatVersion}、其他遊戲版本 {r.OtherGameVersion}），{r.Failed} 個刪不掉已保留；剩 {r.RemainingFiles} 個（{r.RemainingBytes / 1048576.0:f1} MB）。");
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                try
                {
                    Service.Log.Information($"[NavmeshManager] 清理導航網格快取失敗（{ex.GetType().Name}: {ex.Message}），這次沒清完；快取照常使用。");
                }
                catch (Exception)
                {
                }
            }
            finally
            {
                Volatile.Write(ref _cleanupRunning, 0);
            }
        });
        return true;
    }

    // 契約：只看快取目錄最上層、副檔名正好是 .navmesh 的檔；不遞迴、不碰其他檔。任何執行緒可呼叫，失敗回 (0, 0)。
    public (int Files, long Bytes) CountMeshCacheFiles()
    {
        int files = 0;
        long bytes = 0;
        try
        {
            foreach (var f in MeshCacheFiles())
            {
                ++files;
                bytes += f.Length;
            }
        }
        catch (Exception ex)
        {
            Service.Log.Debug($"[NavmeshManager] 列舉網格快取失敗：{ex.Message}");
        }
        return (files, bytes);
    }

    // 只在使用者按下確認後呼叫（背景執行緒）。刪不掉的（正在建置寫入或讀取中）略過並計數；已載入的網格在記憶體裡，不受影響。
    public (int Deleted, int Failed, long Bytes) DeleteMeshCacheFiles()
    {
        int deleted = 0, failed = 0;
        long bytes = 0;
        List<FileInfo> files;
        try
        {
            files = [.. MeshCacheFiles()];
        }
        catch (Exception ex)
        {
            Service.Log.Information($"[NavmeshManager] 清除網格快取：列舉快取目錄失敗（{ex.GetType().Name}: {ex.Message}），一個檔都沒刪。");
            return (0, 0, 0);
        }
        foreach (var f in files)
        {
            try
            {
                var len = f.Length;
                f.Delete();
                ++deleted;
                bytes += len;
            }
            catch (Exception ex)
            {
                ++failed;
                Service.Log.Debug($"[NavmeshManager] 清除網格快取：{f.Name} 刪不掉（{ex.GetType().Name}: {ex.Message}）");
            }
        }
        Volatile.Write(ref _lastCleanup, null); // 舊的剩餘數已不準
        Service.Log.Information($"[NavmeshManager] 使用者清除網格快取：刪除 {deleted} 個 {MeshCacheExtension} 檔（{bytes / 1048576.0:f1} MB），{failed} 個刪不掉（使用中）已保留；各區域下次載入時重新建置。");
        return (deleted, failed, bytes);
    }

    private IEnumerable<FileInfo> MeshCacheFiles() => MeshCacheCleanup.EnumerateCacheFiles(_cacheDir);

    public void Update()
    {
        CosmicProgress.Update(); // 主執行緒；見 CosmicProgress 的執行緒約定
        ReportPathfindStall();

        var curKey = GetCurrentKey(out var curTerritory, out var curDivision);
        var prevKey = CurrentKey;
        if (curKey != prevKey)
        {
            // navmesh needs to be reloaded
            if (!Service.Config.AutoLoadNavmesh)
            {
                if (prevKey.Length == 0)
                    return; // nothing is loaded, and auto-load is forbidden
                curKey = ""; // just unload existing mesh
            }
            Log($"Starting transition from '{prevKey}' to '{curKey}'");
            Volatile.Write(ref _currentZoneLabel, curKey.Length > 0 ? ZoneLogLabel(curTerritory) : "");
            Volatile.Write(ref _currentKey, curKey);
            _currentDivision = curKey.Length > 0 ? curDivision : (byte)0;
            Reload(true);
            // mesh load is now in progress
        }
        else if (prevKey.Length > 0 && Service.Config.UpwardJumpLinks != Volatile.Read(ref _meshUpwardJumps))
        {
            Service.Log.Information($"[NavmeshManager] 設定「向上跳躍連結」改為{(Service.Config.UpwardJumpLinks ? "開" : "關")}，重新載入導航網格（另存一份快取，不覆蓋原本的）。");
            Reload(true);
        }
    }

    public bool Reload(bool allowLoadFromCache)
    {
        var upwardJumps = Service.Config.UpwardJumpLinks;
        Volatile.Write(ref _meshUpwardJumps, upwardJumps);
        ClearState();
        if (CurrentKey.Length > 0)
        {
            var cts = new CancellationTokenSource();
            // 🔴 上一行的 ClearState() 已經把 _currentCTS 換成 null，所以**序列化執行時這個
            //    交換一定回 null**，下面那個 if 是死路 —— 加它是為了競爭時不要漏掉一個孤兒。
            // 🔑 用 Exchange 接手：語意與 ClearState 一致 —— 誰裝上新的，就負責取消前一個。
            //    Dispose 同樣排到工作佇列尾端（linked CTS 還握著對它的註冊，等佇列排空才釋放）。
            var orphan = Interlocked.Exchange(ref _currentCTS, cts);
            if (orphan != null)
            {
                // 走到這裡代表真的有兩處同時要求重新載入。要使用者回報的診斷；
                // 這條路徑不該常見，出現就值得追。
                Service.Log.Information(
                    "[NavmeshManager] 偵測到同時有兩處要求重新載入導航網格："
                  + "前一個生命週期 token 沒有經過 ClearState 就被取代，已就地取消它，"
                  + "避免它綁著的建置工作把過期的網格發佈出來。");
                orphan.Cancel();
                ExecuteWhenIdle(orphan.Dispose, default);
            }
            ExecuteWhenIdle(async cancel =>
            {
                var progress = new LoadProgress();
                Volatile.Write(ref _loadTaskProgress, progress);

                using var resetLoadProgress = new OnDispose(() => Interlocked.CompareExchange(ref _loadTaskProgress, null, progress));

                var waitStart = DateTime.Now;

                while (InCutscene)
                {
                    if ((DateTime.Now - waitStart).TotalSeconds >= 5)
                    {
                        waitStart = DateTime.Now;
                        Log("waiting for cutscene");
                    }
                    await Service.Framework.DelayTicks(1, cancel);
                }

                var (cacheKey, scene) = await Service.Framework.Run(() =>
                {
                    var scene = new SceneDefinition();
                    scene.FillFromActiveLayout();
                    scene.HousingDivision = _currentDivision;
                    var cacheKey = GetCacheKey(scene, upwardJumps);
                    return (cacheKey, scene);
                }, cancel);

                if (cacheKey.Length == 0)
                {
                    // GetCacheKey() only returns an empty string when the layout was unavailable, i.e. it
                    // vanished while this build was queued behind another task or waiting out a cutscene.
                    // Abort rather than build an empty mesh and persist it under a junk cache name, and
                    // re-arm CurrentKey so Update() kicks off a fresh transition once a layout is back.
                    Service.Log.Information($"[NavmeshManager] Layout unavailable when starting build for「{Volatile.Read(ref _currentZoneLabel)}」('{CurrentKey}'); aborting build, will retry once a layout is loaded");
                    Volatile.Write(ref _currentZoneLabel, "");
                    Volatile.Write(ref _currentKey, "");
                    return;
                }

                Log($"Kicking off build for '{cacheKey}' (reload={allowLoadFromCache})");
                Volatile.Write(ref _activeCacheFileName, cacheKey + MeshCacheExtension);
                Navmesh navmesh;
                try
                {
                    navmesh = await Task.Run(() => BuildNavmesh(scene, cacheKey, upwardJumps, allowLoadFromCache, progress, cancel), cancel);
                }
                finally
                {
                    Volatile.Write(ref _activeCacheFileName, "");
                }
                // 已作廢的一代不發佈：發佈會觸發 OnNavmeshChanged，而排在後面的清除會再發佈一次 null。
                if (cancel.IsCancellationRequested)
                {
                    Log($"Mesh for '{cacheKey}' cancelled before publish; discarding");
                    return;
                }
                Log($"Mesh loaded: '{cacheKey}'");
                PublishMesh(navmesh, new(navmesh));
            }, cts.Token);
        }
        return true;
    }

    /// <summary>
    /// 🔴 給 IPC 的 Nav.Rebuild 專用入口：帶最小間隔節流的全量重建（不吃快取）。
    /// </summary>
    /// <returns>true 表示這次真的送出重建；false 表示被節流略過。</returns>
    public bool RebuildFromIPC()
    {
        var now = DateTime.Now;
        var since = now - _lastIPCRebuild;
        var buildInProgress = LoadTaskProgress >= 0;

        if ((since < IPCRebuildMinInterval || buildInProgress) && since < IPCRebuildHardCap)
        {
            // 這支跑在 IPC 呼叫端的執行緒上(Nav.Rebuild)，兩個外掛同時打就是兩條執行緒。
            // ++ 是讀-改-寫 ⇒ 裸寫會少算。這只是診斷用的次數，但少算沒有任何好處。
            var skipped = Interlocked.Increment(ref _ipcRebuildSkipCount);
            // 要使用者回報的診斷，但節流到最多每 5 秒一行，
            // 免得呼叫端每秒打一次就把 log 洗掉。
            if ((now - _lastIPCRebuildSkipLog).TotalSeconds >= 5)
            {
                _lastIPCRebuildSkipLog = now;
                Service.Log.Information(
                    $"[NavmeshManager] 已略過插件透過 IPC 要求的全量重建 {skipped} 次："
                  + $"距上次重建 {since.TotalSeconds:f1} 秒，未達 {IPCRebuildMinInterval.TotalSeconds:f0} 秒的最小間隔"
                  + (buildInProgress ? "，且目前仍在建置中" : "")
                  + "。全量重建期間玩家不會移動，呼叫端若以「卡住」當觸發條件會自我維持。"
                  + "使用者自己按 UI 的 Rebuild 或 /vnav rebuild 不受此限。");
                Interlocked.Exchange(ref _ipcRebuildSkipCount, 0);
            }
            return false;
        }

        _lastIPCRebuild = now;
        _lastIPCRebuildSkipLog = DateTime.MinValue; // 讓下一次被略過時立刻有一行說明，不必等 5 秒
        Interlocked.Exchange(ref _ipcRebuildSkipCount, 0);
        return Reload(false);
    }

    internal void ReplaceMesh(Navmesh mesh)
    {
        Log($"Mesh replaced");
        PublishMesh(mesh, new(mesh));
    }

    /// <summary>
    /// IPC 的 Nav.PathfindCancelAll 專用入口：**只取消進行中/排隊中的尋路，不動導航網格**。
    /// 🔴 這裡**刻意沒有任何節流**。對一個「取消」動作加節流，會讓取消靜默地不發生，
    ///    那比多做幾次工作糟得多。（有節流的是 RebuildFromIPC，那是全量重建，兩者不要混。）
    /// </summary>
    public void CancelAllPathfinds()
    {
        // 放在提早返回之前：算完還沒開始走、或只在 AsyncMoveRequest 排隊的請求不計入下面的筆數，也要一起作廢。
        Interlocked.Increment(ref _pathfindCancelGeneration);

        // 只讀一次：這支跑在 IPC 呼叫端的執行緒上，而計數是別的執行緒在遞減。
        // 讀兩次(判斷一次、印訊息時又一次)的話，中間遞減完就會印出「已取消 0 筆」。
        var cancelled = Volatile.Read(ref _numActivePathfinds);
        if (cancelled <= 0)
            return; // 沒有進行中或排隊中的尋路（見上面說明：這不是節流）

        // 換 CTS 是**讀-改-寫**，而這支可以被兩條 IPC 呼叫端執行緒同時踩到。
        // Interlocked.Exchange 讓「取舊值」與「寫新值」變成一步 ⇒ 每個舊 CTS 只會有
        // 一條執行緒拿到，Cancel/Dispose 也就只會各做一次。
        var cts = Interlocked.Exchange(ref _pathfindCTS, new CancellationTokenSource());
        cts.Cancel();

        // 舊 CTS 的 Dispose 排到工作佇列尾端 —— 與 ClearState 對 _currentCTS 的處理同一個
        // 理由：QueryPath 建立的 linked CTS 還握著對它的註冊，等佇列排空才釋放最安全。
        ExecuteWhenIdle(cts.Dispose, default);

        Log($"Cancelled {cancelled} pathfind(s); navmesh left loaded");
        // 取消已經做完才記；記 log 失敗不可以變成丟回呼叫端的例外。
        try
        {
            var (plugin, asm) = StopLog.IdentifyCaller();
            StopLog.Emit("Nav.PathfindCancelAll|" + plugin,
                $"[NavmeshManager] Nav.PathfindCancelAll: 已取消 {cancelled} 筆尋路，導航網格保持載入(Nav.IsReady 不會變 false)" + StopDiagnostics.CallerFields(plugin, asm));
        }
        catch (Exception ex)
        {
            Service.Log.Debug($"[NavmeshManager] Nav.PathfindCancelAll 診斷失敗：{ex.Message}");
        }
    }

    private static bool InCutscene => Service.Condition[ConditionFlag.WatchingCutscene] || Service.Condition[ConditionFlag.OccupiedInCutSceneEvent];

    // ⚠️ 參數順序刻意與上游一致(range 在 externalCancel 之前),讓日後追上游不必再改一次。
    //    順序換了但型別不相容(float vs CancellationToken),舊的位置引數呼叫會編譯失敗而不是靜默錯位。
    /// <param name="allowUpwardJumps">只有 SimpleMove（AsyncMoveRequest）傳 true：地面路徑可走向上跳躍連結（網格沒有跳躍連結時無效果）。</param>
    public Task<List<Waypoint>> QueryPath(Vector3 from, Vector3 to, bool flying, float range = 0, CancellationToken externalCancel = default, Vector3? avoidCenter = null, float avoidRadius = 0, bool allowUpwardJumps = false)
    {
        return RunPathfind(async cancel => (await PathBody(from, to, flying, range, avoidCenter, avoidRadius, allowUpwardJumps, false, cancel)).Path, externalCancel);
    }

    /// <summary>一次尋路的結果：路徑、分類、算的那一代。NoMesh＝沒有網格（只在 statusMode 時回，否則擲例外）。</summary>
    private readonly record struct PathResult(List<Waypoint> Path, NavmeshQuery.PathOutcome Outcome, long Epoch, bool NoMesh);

    // 與 Nav.Pathfind 同一套演算法。statusMode（Nav.PathfindWithStatus）只多兩件事：沒有網格回 NoMesh 不擲；
    // 地面起／終點吸附不到時改用放寬的垂直範圍再試一次。必須在工作鏈這一節的框架執行緒上呼叫（讀潛水狀態）。
    private async Task<PathResult> PathBody(Vector3 from, Vector3 to, bool flying, float range, Vector3? avoidCenter, float avoidRadius, bool allowUpwardJumps, bool statusMode, CancellationToken cancel)
    {
        Log($"Kicking off pathfind from {from} to {to}");
        // 這裡（第一個 await 之前）還在框架執行緒上：遊戲狀態在這裡讀好再帶進尋路。
        var diving = flying && Service.Condition[ConditionFlag.Diving];
        var result = await Task.Run(() =>
        {
            cancel.ThrowIfCancellationRequested();
            // 🔴 這一段跑在執行緒池上，而 ClearState 跑在框架執行緒 —— 所以只讀一次。
            //    分兩次讀（檢查一次、使用一次）時，中間被清掉就會擲 NullReferenceException，
            //    把下面那句寫給呼叫端看的說明蓋掉。取到之後那個物件是不可變的一代，繼續用它安全。
            var gen = Current;
            var q = gen.Query;
            if (q == null)
            {
                if (statusMode)
                    return new PathResult([], NavmeshQuery.PathOutcome.Failed, gen.Epoch, true);
                throw new Exception($"Can't pathfind, navmesh did not build successfully");
            }
            Log($"Executing pathfind from {from} to {to}");
            // ⚠️ 迴避圓目前只支援地面路徑(飛行路徑要繞圓得改 VoxelPathfind),
            //    所以這裡**明講**它沒生效,而不是安靜地忽略參數。
            if (flying && avoidCenter != null && avoidRadius > 0)
                Service.Log.Information($"[NavmeshManager] 飛行路徑尚未支援迴避圓(中心 {avoidCenter} 半徑 {avoidRadius:f1}),本次忽略該參數。");
            var avoid = !flying && avoidCenter != null && avoidRadius > 0;
            NavmeshQuery.TeleportAwareFilter? meshFilter = avoid
                ? new NavmeshQuery.AvoidRadiusFilter(avoidCenter!.Value, avoidRadius) { AllowUpwardJumps = allowUpwardJumps }
                : allowUpwardJumps ? NavmeshQuery.UpwardJumpFilter : null;
            ApplyPathOptions(q);
            var path = flying ? q.PathfindVolume(from, to, UseRaycasts, UseStringPulling, cancel, diving) : q.PathfindMesh(from, to, UseRaycasts, UseStringPulling, cancel, range, meshFilter);
            var outcome = q.LastOutcome;
            if (statusMode && !flying && (outcome is NavmeshQuery.PathOutcome.NoStartPoint or NavmeshQuery.PathOutcome.NoEndPoint))
            {
                var f = SnapRelaxed(q, from);
                var t = SnapRelaxed(q, to);
                if (f == null || t == null)
                    outcome = f == null ? NavmeshQuery.PathOutcome.NoStartPoint : NavmeshQuery.PathOutcome.NoEndPoint;
                else
                {
                    path = q.PathfindMesh(f.Value, t.Value, UseRaycasts, UseStringPulling, cancel, range, meshFilter);
                    outcome = q.LastOutcome;
                }
            }
            return new PathResult(path, outcome, gen.Epoch, false);
        }, cancel);
        Log($"Pathfinding done: {result.Path.Count} waypoints");
        return result;
    }

    /// <summary>放寬吸附的垂直半邊長（米）；水平與舊端點同為 5。</summary>
    public const float RelaxedSnapHalfY = 32;

    // 舊吸附（5,5,5）找得到就用原座標；找不到才用（5,32,5）找最近的網格點。
    private static Vector3? SnapRelaxed(NavmeshQuery q, Vector3 p)
        => q.FindNearestMeshPoly(p) != 0 ? p : q.FindNearestPointOnMesh(p, 5, RelaxedSnapHalfY);

    // 只要座標、不要 area id 的版本。🔴 IPC 的 Nav.Pathfind / PathfindWithTolerance /
    // PathfindCancelable 一直回 List<Vector3>,全艦隊消費端都照這個型別寫,**不可以改**。
    public async Task<List<Vector3>> QueryPathBasic(Vector3 from, Vector3 to, bool flying, float range = 0, CancellationToken externalCancel = default, Vector3? avoidCenter = null, float avoidRadius = 0)
    {
        var result = await QueryPath(from, to, flying, range, externalCancel, avoidCenter, avoidRadius);
        return [.. result.Select(w => w.Position)];
    }

    /// <summary>IPC Nav.PathfindWithStatus 的狀態碼。🔴 跨插件契約：數值只增不改。</summary>
    public enum PathfindStatus { Complete = 0, Partial = 1, WithinRange = 2, NoStartPoint = 3, NoEndPoint = 4, NotReady = 5, Cancelled = 6, Error = 7 }

    // 帶擁有者、排隊或算路中的 Nav.PathfindWithStatus（只給 Nav.PathfindCancelOwned 找）。鎖內只動清單與旗標。
    private sealed class OwnedPathfind(string owner, CancellationTokenSource cts)
    {
        public readonly string Owner = owner;
        public readonly CancellationTokenSource Cts = cts;
        private int _cancelled;
        public bool MarkCancelled() => Interlocked.Exchange(ref _cancelled, 1) == 0;
    }

    private readonly object _ownedPathfindsLock = new();
    private readonly List<OwnedPathfind> _ownedPathfinds = [];

    /// <summary>
    /// IPC Nav.PathfindWithStatus：演算法同 Nav.Pathfind（地面不走向上跳躍連結），永不擲例外、Task 永不 Faulted／Canceled。
    /// 部分路徑與「停在容許範圍內」不接原終點；GapToTarget＝最後一點到 <paramref name="to"/> 的水平距離，沒有路徑＝-1。
    /// 取消來源：呼叫端 token、Nav.PathfindCancelAll、網格卸載／重載、<see cref="CancelOwnedPathfinds"/>；算完時世代已變也算取消。
    /// </summary>
    public async Task<(List<Vector3> Path, int Status, long Epoch, float GapToTarget)> QueryPathWithStatus(Vector3 from, Vector3 to, bool flying, float range, string? owner, CancellationToken externalCancel)
    {
        var epoch = MeshEpoch;
        CancellationTokenSource? linked = null;
        OwnedPathfind? entry = null;
        try
        {
            linked = CancellationTokenSource.CreateLinkedTokenSource(externalCancel);
            if (owner != null)
            {
                entry = new(owner, linked);
                lock (_ownedPathfindsLock)
                    _ownedPathfinds.Add(entry);
            }

            Task<PathResult> task;
            try
            {
                task = RunPathfind(cancel => PathBody(from, to, flying, range, null, 0, false, true, cancel), linked.Token);
            }
            catch (Exception) when (Volatile.Read(ref _currentCTS) == null)
            {
                return ([], (int)PathfindStatus.NotReady, epoch, -1);
            }

            var r = await task;
            epoch = r.Epoch;
            if (r.NoMesh)
                return ([], (int)PathfindStatus.NotReady, epoch, -1);
            if (r.Epoch != MeshEpoch)
                return ([], (int)PathfindStatus.Cancelled, epoch, -1);

            var status = r.Outcome switch
            {
                NavmeshQuery.PathOutcome.Complete => PathfindStatus.Complete,
                NavmeshQuery.PathOutcome.Partial => PathfindStatus.Partial,
                NavmeshQuery.PathOutcome.NoStartPoint => PathfindStatus.NoStartPoint,
                NavmeshQuery.PathOutcome.NoEndPoint => PathfindStatus.NoEndPoint,
                _ => PathfindStatus.Error,
            };
            if (status is not (PathfindStatus.Complete or PathfindStatus.Partial) || r.Path.Count == 0)
                return ([], (int)(status is PathfindStatus.Complete or PathfindStatus.Partial ? PathfindStatus.Error : status), epoch, -1);

            var path = new List<Vector3>(r.Path.Count);
            foreach (var w in r.Path)
                path.Add(w.Position);
            if (status == PathfindStatus.Partial)
            {
                // 最後一點是補上的原終點（走不到）；只有它一點時沒有可交的路徑。
                path.RemoveAt(path.Count - 1);
                if (path.Count == 0)
                    return ([], (int)PathfindStatus.Error, epoch, -1);
                if (range > 0 && Vector3.Distance(path[^1], to) <= range * 1.01f + 0.01f)
                    status = PathfindStatus.WithinRange;
            }
            var last = path[^1];
            return (path, (int)status, epoch, Vector2.Distance(new(last.X, last.Z), new(to.X, to.Z)));
        }
        catch (Exception ex) when (IsCancellation(ex))
        {
            return ([], (int)PathfindStatus.Cancelled, epoch, -1);
        }
        catch (Exception ex)
        {
            Service.Log.Error($"[NavmeshManager] Nav.PathfindWithStatus 內部錯誤（{from} -> {to}）：{ex}");
            return ([], (int)PathfindStatus.Error, epoch, -1);
        }
        finally
        {
            if (entry != null)
                lock (_ownedPathfindsLock)
                    _ownedPathfinds.Remove(entry);
            linked?.Dispose();
        }
    }

    // 工作鏈上的取消有兩種樣子：OperationCanceledException，或 t.Result 包出來的只含取消的 AggregateException。
    private static bool IsCancellation(Exception ex)
        => ex is OperationCanceledException
        || ex is AggregateException agg && agg.Flatten().InnerExceptions is { Count: > 0 } inner && inner.All(e => e is OperationCanceledException);

    /// <summary>IPC Nav.PathfindCancelOwned：只取消這個擁有者排隊或算路中的 Nav.PathfindWithStatus，回這次新取消的筆數。任何執行緒可呼叫。</summary>
    public int CancelOwnedPathfinds(string? owner)
    {
        if (owner == null)
            return 0;
        List<OwnedPathfind>? hit = null;
        lock (_ownedPathfindsLock)
        {
            foreach (var e in _ownedPathfinds)
                if (e.Owner == owner && e.MarkCancelled())
                    (hit ??= []).Add(e);
        }
        if (hit == null)
            return 0;
        // 鎖外取消：Cancel 會同步跑註冊的回呼。
        foreach (var e in hit)
        {
            try
            {
                e.Cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // 剛好算完、已釋放：結果照常交回。
            }
        }
        Log($"Nav.PathfindCancelOwned({owner}): cancelled {hit.Count}");
        return hit.Count;
    }

    /// <summary>
    /// IPC Query.Mesh.IsConnected：1＝from 沿預設篩選器（不走向上跳躍連結）走得到 to、0＝走不到、
    /// -1＝不知道（沒有網格、這一代的連通索引還在建、任一點吸附不到）。不擲、不阻塞；任何執行緒可呼叫。
    /// </summary>
    public int IsConnected(Vector3 from, Vector3 to, float halfExtentXZ, float halfExtentY)
    {
        try
        {
            var gen = Current;
            if (gen.Query is not { } q || gen.ConnectivityIfReady() is not { } conn)
                return -1;
            var a = conn.ComponentOf(q.FindNearestMeshPoly(from, halfExtentXZ, halfExtentY));
            var b = conn.ComponentOf(q.FindNearestMeshPoly(to, halfExtentXZ, halfExtentY));
            return a < 0 || b < 0 ? -1 : conn.Reaches(a, b) ? 1 : 0;
        }
        catch (Exception ex)
        {
            Service.Log.Error($"[NavmeshManager] Query.Mesh.IsConnected 內部錯誤（{from} -> {to}）：{ex}");
            return -1;
        }
    }

    /// <summary>ResolveReachableNear 的結果；NotReady＝沒有網格或連通索引還在建。</summary>
    public enum ReachableNearStatus { Found, NotFound, NoStart, NotReady }

    /// <summary>在 target 的 XZ 附近找 from 走得到的網格點（規則見 <see cref="MeshConnectivity.ResolveNear"/>）；radiusXZ 夾在 0.5～512 米。不擲、不阻塞。</summary>
    public ReachableNearStatus ResolveReachableNear(Vector3 target, Vector3 from, float radiusXZ, out Vector3 point)
    {
        point = default;
        var gen = Current;
        if (gen.Query is not { } q || gen.ConnectivityIfReady() is not { } conn)
            return ReachableNearStatus.NotReady;
        var r = float.IsNaN(radiusXZ) ? 0.5f : Math.Clamp(radiusXZ, 0.5f, MeshConnectivity.MaxRadiusXZ);
        return conn.ResolveNear(q, target, from, r, out point) switch
        {
            MeshConnectivity.NearStatus.Found => ReachableNearStatus.Found,
            MeshConnectivity.NearStatus.NoStart => ReachableNearStatus.NoStart,
            _ => ReachableNearStatus.NotFound,
        };
    }

    /// <summary>
    /// IPC Query.Mesh.ReachablePointNear：找到回點；索引建好、起點也吸附得到但半徑內沒有走得到的點回 null；
    /// 不知道（索引還在建、起點吸附不到）時退回 Query.Mesh.PointOnFloor(target, min(radiusXZ, 5)) 的結果。沒有網格回 null。不擲、不阻塞。
    /// </summary>
    public Vector3? ReachablePointNear(Vector3 target, Vector3 from, float radiusXZ)
    {
        try
        {
            var status = ResolveReachableNear(target, from, radiusXZ, out var point);
            if (status == ReachableNearStatus.Found)
                return point;
            if (status == ReachableNearStatus.NotFound)
                return null;
            return Current.Query?.FindPointOnFloor(target, float.IsNaN(radiusXZ) ? 5 : Math.Clamp(radiusXZ, 0.5f, 5));
        }
        catch (Exception ex)
        {
            Service.Log.Error($"[NavmeshManager] Query.Mesh.ReachablePointNear 內部錯誤（{target} 自 {from}）：{ex}");
            return null;
        }
    }

    /// <summary>
    /// 地面尋路後繞開仇恨區域（契約見 <see cref="ZoneDetour"/>、<see cref="ZoneDetourFlags"/>）。
    /// 與 <see cref="QueryPath"/> 同一條工作鏈、同三種取消來源（網格卸載、Nav.PathfindCancelAll、呼叫端），
    /// 也同樣計入 Nav.PathfindInProgress。<paramref name="zones"/> 之後不可再被呼叫端改動。
    /// </summary>
    public Task<ZoneDetourResult> QueryPathAroundZones(Vector3 from, Vector3 to, float[]? zones, float horizon, CancellationToken externalCancel = default)
    {
        return RunPathfind(async cancel =>
        {
            Log($"Kicking off zone-avoiding pathfind from {from} to {to}");
            return await Task.Run(() =>
            {
                cancel.ThrowIfCancellationRequested();
                var q = Query;
                if (q == null)
                    throw new Exception($"Can't pathfind, navmesh did not build successfully");
                var timer = Timer.Create();
                ApplyPathOptions(q);
                var detail = q.PathfindMeshDetailed(from, to, UseRaycasts, UseStringPulling);
                var result = ZoneDetour.Repair(q, detail, from, to, zones, horizon, cancel);
                ReportZoneQuery(from, to, horizon, detail, result, timer.Value());
                return result;
            }, cancel);
        }, externalCancel);
    }

    // 尋路共用外殼：計入 Nav.PathfindInProgress，排進唯一工作鏈；body 收到的 token 是三種來源合併後的那一個。
    private Task<T> RunPathfind<T>(Func<CancellationToken, Task<T>> body, CancellationToken externalCancel)
    {
        var meshCTS = Volatile.Read(ref _currentCTS);
        if (meshCTS == null)
            throw new Exception($"Can't initiate query - navmesh is not loaded");

        // 工作可以被三種來源取消：網格被卸掉(_currentCTS)、外掛端要求取消全部尋路
        // (_pathfindCTS，走 CancelAllPathfinds)、呼叫端自己的 token(externalCancel)。
        // _pathfindCTS 同樣只讀一次：CancelAllPathfinds 會用 Interlocked.Exchange 換掉它，
        // 讀兩次有可能一次拿到舊的、一次拿到新的。
        var pathfindCTS = Volatile.Read(ref _pathfindCTS);
        var combined = CancellationTokenSource.CreateLinkedTokenSource(meshCTS.Token, pathfindCTS.Token, externalCancel);
        Interlocked.Increment(ref _numActivePathfinds);
        var task = ExecuteWhenIdle(body, combined.Token);

        // 🔴 遞減與 linked CTS 的釋放**必須掛在工作的完成回呼上**，不能只放在 body 裡：
        //    ExecuteWhenIdle 輪到這一節時 token 已取消，就直接轉成 Canceled、**完全不執行 body**
        //    ⇒ 寫在 body 裡的話永遠不會跑。
        _ = task.ContinueWith(_ =>
        {
            Interlocked.Decrement(ref _numActivePathfinds);
            combined.Dispose();
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return task;
    }

    // 設定每次尋路前讀一次；查詢物件只在尋路工作鏈上用，所以直接寫屬性。
    private static void ApplyPathOptions(NavmeshQuery q)
    {
        q.ShortenPaths = Service.Config.ShortenPaths;
        q.FastFlyPaths = Service.Config.FastFlyPaths;
        q.FlyPathTuning = Service.Config.FlyPathTuning;
        q.FlyHeuristicWeight = Service.Config.FlyHeuristicWeight;
        q.FlyRaycastRange = Service.Config.FlyRaycastRange;
        q.FlyMaxSteps = Service.Config.FlyMaxSteps;
        q.FlyMeshFallback = Service.Config.FlyMeshFallback;
        q.FlyStringPull = Service.Config.FlyStringPull;
        q.FlyHighRoute = Service.Config.FlyHighRoute;
        q.FlyHighRouteMargin = Service.Config.FlyHighRouteMargin;
        q.FlyHighRouteMaxDetour = Service.Config.FlyHighRouteMaxDetour;
    }

    /// <summary>IPC Nav.PathfindAroundZones 的形狀。區域陣列在呼叫端執行緒上當場複製（呼叫端可能重用同一個陣列）。</summary>
    public async Task<(List<Vector3> Path, int Flags, int Repaired, int Unavoidable)> QueryPathAroundZonesBasic(Vector3 from, Vector3 to, float[]? zones, float horizon)
    {
        var copy = zones == null ? null : (float[])zones.Clone();
        var result = await QueryPathAroundZones(from, to, copy, horizon);
        return (result.Path, result.Flags, result.Repaired, result.Unavoidable);
    }

    // 只在尋路工作鏈上呼叫（一次一筆），所以這兩個欄位不必同步。
    private bool _zoneQueryAnnounced;
    private DateTime _lastZoneErrorLog = DateTime.MinValue;

    private void ReportZoneQuery(Vector3 from, Vector3 to, float horizon, NavmeshQuery.MeshPathDetail detail, ZoneDetourResult r, TimeSpan elapsed)
    {
        if (detail.Failure != null)
            Service.Log.Error($"Failed to find a path from {from} to {to}: {detail.Failure}");
        else if (detail.StraightPathFailed)
            Service.Log.Error($"Failed to find a path from {from} to {to}: failed to find straight path");

        var summary = $"區域 {r.Zones} 個（豁免 {r.ExemptZones}）、horizon {(horizon > 0 ? $"{horizon:f0} 米" : "不限")}、修補 {r.Repaired} 段、避不開 {r.Unavoidable}、"
            + $"旗標 0x{r.Flags:X}、輪數 {r.Rounds}、路長 {r.OriginalLength:f1} -> {r.FinalLength:f1} 米、耗時 {elapsed.TotalMilliseconds:f1} ms、減傷 {r.Mitigated} 段";
        Log($"Zone-avoiding pathfind {from} -> {to}: {summary}");
        if (!_zoneQueryAnnounced)
        {
            _zoneQueryAnnounced = true;
            Service.Log.Information($"[NavmeshManager] 本次啟動第一次收到繞開仇恨範圍的尋路請求（Nav.PathfindAroundZones）：{summary}");
        }

        if ((r.Flags & ZoneDetourFlags.ExceptionFallback) != 0)
        {
            var now = DateTime.Now;
            if (now - _lastZoneErrorLog >= TimeSpan.FromSeconds(60))
            {
                _lastZoneErrorLog = now;
                Service.Log.Error($"[NavmeshManager] 繞開仇恨範圍的修補擲例外，已回傳原路（60 秒內不再重複記錄）：{r.Failure}");
            }
        }
    }

    // note: pixelSize should be power-of-2
    // 🔴 IPC 的 Nav.BuildBitmap / Nav.BuildBitmapBounded 會從**呼叫端的執行緒**進來，而這支要
    //    同時用到網格與查詢物件 ⇒ 一開始就把整代抓進區域變數，之後全程用那一份。
    public (Vector3 min, Vector3 max) BuildBitmap(Vector3 startingPos, string filename, float pixelSize, AABB? mapBounds = null)
    {
        var gen = Current;
        if (gen.Mesh is not { } navmesh || gen.Query is not { } query)
            throw new InvalidOperationException($"Can't build bitmap - navmesh creation is in progress");

        bool inBounds(Vector3 vert) => mapBounds is not AABB aabb || vert.X >= aabb.Min.X && vert.Y >= aabb.Min.Y && vert.Z >= aabb.Min.Z && vert.X <= aabb.Max.X && vert.Y <= aabb.Max.Y && vert.Z <= aabb.Max.Z;

        var startPoly = query.FindNearestMeshPoly(startingPos);
        var reachablePolys = query.FindReachableMeshPolys(startPoly);

        HashSet<long> polysInbounds = [];

        Vector3 min = new(1024), max = new(-1024);
        foreach (var p in reachablePolys)
        {
            navmesh.Mesh.GetTileAndPolyByRefUnsafe(p, out var tile, out var poly);
            for (int i = 0; i < poly.vertCount; ++i)
            {
                var v = NavmeshBitmap.GetVertex(tile, poly.verts[i]);
                if (!inBounds(v))
                    goto cont;

                min = Vector3.Min(min, v);
                max = Vector3.Max(max, v);
                //Service.Log.Debug($"{p:X}.{i}= {v}");
            }

            polysInbounds.Add(p);

        cont:;
        }
        //Service.Log.Debug($"bounds: {min}-{max}");

        var bitmap = new NavmeshBitmap(min, max, pixelSize);
        foreach (var p in polysInbounds)
        {
            bitmap.RasterizePolygon(navmesh.Mesh, p);
        }
        bitmap.Save(filename);
        Service.Log.Debug($"Generated nav bitmap '{filename}' @ {startingPos}: {bitmap.MinBounds}-{bitmap.MaxBounds}");
        return (bitmap.MinBounds, bitmap.MaxBounds);
    }

    // if non-empty string is returned, active layout is ready（territoryId 只在回非空字串時有意義）
    private unsafe string GetCurrentKey(out uint territoryId, out byte division)
    {
        territoryId = 0;
        division = 0;
        // LayoutWorld legitimately returns null (title screen / between zones); LayoutWorldOrNull() also
        // returns null instead of throwing when its signature failed to resolve (and reports that once).
        // An empty key is the established "nothing loaded" value here. Runs every frame, so no logging.
        var world = LayoutUtils.LayoutWorldOrNull();
        if (world == null)
            return ""; // layout world not available

        var layout = world->ActiveLayout;
        if (layout == null || layout->InitState != 7 || layout->FestivalStatus is > 0 and < 5)
            return ""; // layout not ready

        var filter = LayoutUtils.FindFilter(layout);
        var filterKey = filter != null ? filter->Key : 0;
        territoryId = filter != null ? filter->TerritoryTypeId : layout->TerritoryTypeId;

        // 輸入與上一次相同就回上一次組好的字串。共享群組照樣每幀問遊戲函式一次（任務進度改變地形要當幀看得到）。
        var festivals = MemoryMarshal.Cast<FFXIVClientStructs.FFXIV.Client.Game.GameMain.Festival, ulong>(layout->ActiveFestivals);
        var memo = _keyMemo;
        var housing = memo != null && memo.Territory == territoryId ? memo.Housing : IsHousingWard(territoryId);
        if (!housing)
            ResetHousingWait();
        else if (!TryGetHousingDivision(layout, out division))
            return "";
        var sgsCount = -1;
        if (memo != null && memo.Territory == territoryId && memo.Division == division && memo.FilterKey == filterKey && memo.Festivals01 == festivals[0] && memo.Festivals23 == festivals[1])
        {
            if (memo.Sgs == null)
                return memo.Key;
            sgsCount = LayoutUtils.FillZoneSharedGroupsEnabled(territoryId, ref _sgsBuffer);
            if (_sgsBuffer.AsSpan(0, sgsCount).SequenceEqual(memo.Sgs))
                return memo.Key;
        }

        var key = BuildCurrentKey(layout, territoryId, filterKey, sgsCount, out var sgs);
        if (key.Length > 0 && division != 0)
            key += $"//div{division}";
        _keyMemo = new(territoryId, housing, division, filterKey, festivals[0], festivals[1], sgs, key);
        return key;
    }

    // 住宅區的原區域與擴建區是同一個 TerritoryType（同一個 Bg），兩邊相距約 700 米、各自載入自己的配置 ⇒ 網格要分開存。
    private static bool IsHousingWard(uint territoryId)
        => Service.LuminaRow<Lumina.Excel.Sheets.TerritoryType>(territoryId)?.TerritoryIntendedUse.RowId == 13;

    // 0＝不分區（照舊用一個鍵）：位址解不出來時退回改版前的行為，不讓住宅區整個沒網格。
    internal static unsafe byte CurrentHousingDivision()
    {
        if (!HousingDivisionResolved)
        {
            FeatureHealth.Report("housing.division",
                "Housing wards: cannot tell whether you are in the subdivision (usually right after a game update); the subdivision shares one navmesh with the main area as before.",
                "[NavmeshManager] HousingManager 的分區位址解不出來（遊戲改版後常見）：住宅區的擴建區照舊與原區域共用同一份導航網格，"
              + "在擴建區可能走不到。請等待插件更新，並連同這一行回報。");
            return 0;
        }
        var hm = HousingManager.Instance();
        return hm != null ? hm->GetCurrentDivision() : (byte)0;
    }

    private static unsafe bool HousingDivisionResolved
        => HousingManager.Addresses.Instance.Value != 0 && HousingManager.MemberFunctionPointers.GetCurrentDivision != null;

    private const long HousingWaitLimitMs = 15000;
    private long _housingWaitSince; // 0＝沒在等；與 _housingWaitLogged 都只在框架執行緒讀寫
    private bool _housingWaitLogged;

    /// <summary>
    /// false＝住宅區配置還在換分區，這一幀回空鍵（＝沒有網格，與換區中相同）。
    /// 等超過 <see cref="HousingWaitLimitMs"/> 就放棄等、回 true 且 division＝0（改版前的單一鍵），保證不會永遠沒網格。
    /// </summary>
    private unsafe bool TryGetHousingDivision(LayoutManager* layout, out byte division)
    {
        division = 0;
        if (Service.Condition[ConditionFlag.BetweenAreas] || Service.Condition[ConditionFlag.BetweenAreas51])
        {
            ResetHousingWait(); // 換分區的淡出淡入有遊戲自己的上界，不計入等待
            return false;
        }

        division = CurrentHousingDivision();
        if (division == 0 && !HousingDivisionResolved)
            return true;

        // 配置還沒串流到玩家所在的那一區時，建出來的會是另一區的網格。
        var ready = division != 0;
        if (ready && Service.ObjectTable.LocalPlayer is { } player)
        {
            var origin = layout->LastUpdatedStreamingOrigin;
            ready = origin == Vector3.Zero || Vector3.DistanceSquared(origin, player.Position) <= 400f * 400f;
        }
        if (ready)
        {
            ResetHousingWait();
            return true;
        }

        var now = Environment.TickCount64;
        if (_housingWaitSince == 0)
            _housingWaitSince = now;
        if (now - _housingWaitSince < HousingWaitLimitMs)
            return false;

        if (!_housingWaitLogged)
        {
            _housingWaitLogged = true;
            Service.Log.Information($"[NavmeshManager] 住宅區等場景配置換到目前所在區域超過 {HousingWaitLimitMs / 1000} 秒（分區={division}，1＝原區域、2＝擴建區），改用不分區的導航網格；在擴建區可能走不到，請連同這一行回報。");
        }
        division = 0;
        return true;
    }

    private void ResetHousingWait()
    {
        _housingWaitSince = 0;
        _housingWaitLogged = false;
    }

    // 區域鍵是「區域、住宅分區、篩選鍵、四格節慶、各共享群組狀態」的純函式（TerritoryType／ZoneSharedGroup 表在執行期不變）。
    // 只在框架執行緒讀寫。Sgs 為 null＝這組輸入在問共享群組之前就回空字串。
    private sealed class KeyMemo(uint territory, bool housing, byte division, uint filterKey, ulong festivals01, ulong festivals23, uint[]? sgs, string key)
    {
        public readonly uint Territory = territory;
        public readonly bool Housing = housing;
        public readonly byte Division = division;
        public readonly uint FilterKey = filterKey;
        public readonly ulong Festivals01 = festivals01;
        public readonly ulong Festivals23 = festivals23;
        public readonly uint[]? Sgs = sgs;
        public readonly string Key = key;
    }

    private KeyMemo? _keyMemo;
    private uint[]? _sgsBuffer;

    // sgsCount ≥ 0＝這一幀已經問過遊戲函式，結果在 _sgsBuffer 前 sgsCount 格，不問第二次。
    private unsafe string BuildCurrentKey(LayoutManager* layout, uint territoryId, uint filterKey, int sgsCount, out uint[]? sgs)
    {
        sgs = null;
        var terrRow = Service.LuminaRow<Lumina.Excel.Sheets.TerritoryType>(territoryId);

        // Bg 為空＝沒有地形可走（區域切換之間的佔位列），與「什麼都沒載入」等價。
        if (string.IsNullOrEmpty(terrRow?.Bg.ToString()))
            return "";

        // CE always has a festival layer (i hope). the non-festival layout is briefly loaded when entering the zone, which triggers a useless mesh build (which is also expensive because the zone is large)
        if (terrRow?.TerritoryIntendedUse.RowId == 60)
        {
            var fest = layout->ActiveFestivals[0];
            if (fest.Id == 0 && fest.Phase == 0)
                return "";
        }

        sgs = sgsCount >= 0 ? _sgsBuffer.AsSpan(0, sgsCount).ToArray() : LayoutUtils.GetZoneSharedGroupsEnabled(territoryId);

        return $"{terrRow?.Bg}//{filterKey:X}//{LayoutUtils.FestivalsString(layout->ActiveFestivals)}//{LayoutUtils.SharedGroupStatesString(sgs)}";
    }

    /// <param name="upwardJumps">網格帶向上跳躍連結時快取鍵多一段 __jump（MeshCacheCleanup.ProducibleName 要同步）；false 時與原格式逐字相同。</param>
    internal static unsafe string GetCacheKey(SceneDefinition scene, bool upwardJumps = false)
    {
        // note: festivals are active globally, but majority of zones don't have festival-specific layers, so we only want real ones in the cache key
        // LayoutWorld.Instance() is [StaticAddress(..., isPointer: true)] and can legitimately be null.
        // The layout can also be torn down between the reload being queued and the build actually
        // starting (zone change, logout, the cutscene wait above). LayoutUtils.FindFilter() dereferences
        // its argument unconditionally, so both have to be checked here. An empty string is an
        // unambiguous sentinel: a real key always contains the "__" separators below.
        var world = LayoutUtils.LayoutWorldOrNull();
        var layout = world != null ? world->ActiveLayout : null;
        if (layout == null)
            return "";

        var filter = LayoutUtils.FindFilter(layout);
        var filterKey = filter != null ? filter->Key : 0;
        var terrId = filter != null ? filter->TerritoryTypeId : layout->TerritoryTypeId;
        var terrRow = Service.LuminaRow<Lumina.Excel.Sheets.TerritoryType>(terrId);

        // 與 GetCurrentKey 同一條不變式：沒有 Bg 就沒有可建置的場景，空字串讓呼叫端中止建置。
        if (string.IsNullOrEmpty(terrRow?.Bg.ToString()))
            return "";

        // 排隊期間換了分區：配置已不是這個分區的，中止並讓 Update 依新分區重來（不把別區的網格存成這區的快取）。
        if (scene.HousingDivision != 0 && CurrentHousingDivision() != scene.HousingDivision)
            return "";

        var divisionPart = scene.HousingDivision != 0 ? $"__div{scene.HousingDivision}" : "";
        return $"{terrRow?.Bg.ToString().Replace('/', '_')}__{filterKey:X}__{HexNumbers(scene.FestivalLayers)}__{CacheKeySharedGroupPart(scene)}{divisionPart}{(upwardJumps ? "__jump" : "")}";
    }

    private static string HexNumbers<T>(IEnumerable<T> nums) where T : INumber<T> => string.Join('.', nums.Select(n => n.ToString("X", CultureInfo.InvariantCulture)));

    /// <summary>
    /// 快取鍵的共享群組段。正常時與原本格式逐字相同（既有快取照用）；有未知群組時改成「scene＋場景內容雜湊」：
    /// 正常段只含 0-9A-F 與「.」所以不會撞名，而內容相同才共用 ⇒ 不同任務狀態建出的網格不會互相借用。
    /// </summary>
    internal static string CacheKeySharedGroupPart(SceneDefinition scene)
        => scene.ZoneSGs.Contains(LayoutUtils.SharedGroupStateUnknown)
            ? $"scene{scene.ContentFingerprint()}"
            : HexNumbers(scene.ZoneSGs);

    // 只給 log 顯示；快取檔名與區域切換比對一律用原本的鍵字串（改鍵＝既有快取全部失效、每張圖重建一次）。
    // 查表失敗只回「?」，不能擋到建網格。
    internal static string ZoneLogLabel(uint territoryId)
    {
        string? name = null;
        try
        {
            name = Service.LuminaRow<Lumina.Excel.Sheets.TerritoryType>(territoryId)?.PlaceName.ValueNullable?.Name.ExtractText();
        }
        catch (Exception)
        {
        }
        return $"{(string.IsNullOrEmpty(name) ? "?" : name)} #{territoryId}";
    }

    // 與 Navmesh.Serialize 同一個判準。刻意不用 DtNavMesh.GetTileCount()：從快取反序列化的網格它恆為 0。
    private static int CountTilesWithData(DotRecast.Detour.DtNavMesh mesh)
    {
        var n = 0;
        for (int i = 0; i < mesh.GetMaxTiles(); ++i)
            if (mesh.GetTile(i)?.data?.header != null)
                ++n;
        return n;
    }

    private void ClearState()
    {
        // 🔑 Interlocked.Exchange 把「取舊值」與「寫 null」合成一步 ⇒ 舊 CTS 只會有一條
        //    執行緒拿到，Cancel/Dispose 也就各只做一次。
        //    ⚠️ 語意是「第一個到的人負責取消，其他人提前返回」，由原子交換裁決誰是第一個。
        var cts = Interlocked.Exchange(ref _currentCTS, null);
        if (cts == null)
            return; // already cleared

        cts.Cancel();
        Log("Queueing state clear");
        ExecuteWhenIdle(() =>
        {
            Log("Clearing state");
            // 🔴 刻意不在這裡把 _numActivePathfinds 歸零：計數由完成回呼遞減，一增一減已嚴格配對。
            //    Reload/CancelAllPathfinds 之後呼叫端會馬上送出新的尋路，歸零會把那筆新工作的計數一起清掉，
            //    之後它完成時再遞減就變負數，Nav.PathfindInProgress 於是在尋路進行中謊報 false。
            cts.Dispose();
            PublishMesh(null, null);
        }, default);
    }

    private Navmesh BuildNavmesh(SceneDefinition scene, string cacheKey, bool upwardJumps, bool allowLoadFromCache, LoadProgress progress, CancellationToken cancel)
    {
        Log($"Build task started: '{cacheKey}'");
        var customization = NavmeshCustomizationRegistry.ForTerritory(scene.TerritoryID);
        Log($"Customization for '{scene.TerritoryID}': {customization.GetType()}");
        customization.CurrentTerritory = scene.TerritoryID; // 供 LinkPoints 產生「territory + 座標」的捷徑識別鍵
        customization.CurrentScene = scene; // 供自訂化以「當下 layout 有沒有這個碰撞模型」判斷路線是否開通

        var layers = scene.FestivalLayers.ToList();
        var zone = ZoneLogLabel(scene.TerritoryID);

        // try reading from cache
        var cache = new FileInfo($"{_cacheDir.FullName}/{cacheKey}.navmesh");
        var rebuildReason = allowLoadFromCache ? "沒有快取檔" : "要求重建、不讀快取";
        if (allowLoadFromCache && cache.Exists)
        {
            try
            {
                Log($"Loading cache: {cache.FullName}");
                var loadTimer = Timer.Create();
                using var stream = cache.OpenRead();
                using var reader = new BinaryReader(stream);
                var mesh = Navmesh.Deserialize(reader, customization.Version, _gameVersion);
                if (cancel.IsCancellationRequested)
                {
                    Log($"Cache read for '{cacheKey}' cancelled after {loadTimer.Value().TotalMilliseconds:f0} ms; discarding");
                    cancel.ThrowIfCancellationRequested();
                }
                var tilesWithData = CountTilesWithData(mesh.Mesh);
                customization.CustomizeMesh(mesh, layers);
                // 放在 CustomizeMesh 之後：它擲例外會退回重建，這行只在快取真的被採用時出現。
                Service.Log.Information($"[NavmeshManager] navmesh「{zone}」讀取快取：{mesh.Mesh.GetMaxTiles()} 個 tile（{tilesWithData} 個有資料）、耗時 {loadTimer.Value().TotalMilliseconds:f0} ms（快取鍵 {cacheKey}）");
                return mesh;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Log($"Failed to load cache: {ex}");
                rebuildReason = $"快取無法使用：{ex.Message}";
            }
        }
        cancel.ThrowIfCancellationRequested();

        // cache doesn't exist or can't be used for whatever reason - build navmesh from scratch
        var builder = new NavmeshBuilder(scene, customization) { UpwardJumpLinks = upwardJumps };
        var deltaProgress = 0.99f / (builder.NumTilesX * builder.NumTilesZ);
        var buildTimer = Timer.Create();
        builder.BuildTiles(() =>
        {
            AddLoadProgress(progress, deltaProgress);
            cancel.ThrowIfCancellationRequested();
        }, keepIntermediates: false, cancel);
        // 逐 tile 那行是 Verbose，整次建置只有這一行給使用者回報。
        Service.Log.Information($"[NavmeshManager] navmesh「{zone}」建好：{builder.TilesBuilt} 個 tile（{CountTilesWithData(builder.Navmesh.Mesh)} 個有資料）、耗時 {buildTimer.Value().TotalMilliseconds:f0} ms（{rebuildReason}；快取鍵 {cacheKey}）{(upwardJumps ? $"；向上跳躍連結 {builder.UpwardJumpLinksAdded} 條（跨 tile 略過 {builder.UpwardJumpLinksSkipped} 條）" : "")}");

        WriteCache(builder.Navmesh, cache, zone);
        customization.CustomizeMesh(builder.Navmesh, layers);
        deltaProgress += 0.01f;
        return builder.Navmesh;
    }

    // 每個 sqpack 庫（ffxiv、ex1…）各自的 .ver 都串進去：改版時各庫的版號不一定一起動。
    // 契約：不擲例外；取不到回空字串（＝不比對遊戲版本，快取照舊沿用）並記一行 Information。
    internal static string ReadGameVersion()
    {
        try
        {
            var repos = Service.DataManager.GameData.Repositories;
            var version = string.Join(';', repos.OrderBy(r => r.Key, StringComparer.Ordinal).Select(r => $"{r.Key}={r.Value.Version?.Trim()}"));
            if (repos.Count > 0 && repos.Values.All(r => !string.IsNullOrWhiteSpace(r.Version)))
                return version;
            Service.Log.Information($"[NavmeshManager] 讀不到完整的遊戲版本（{version}），導航網格快取不比對遊戲版本：改版後若區域碰撞有變，請用 /vnav rebuild。");
        }
        catch (Exception ex)
        {
            Service.Log.Information($"[NavmeshManager] 讀不到遊戲版本（{ex.GetType().Name}: {ex.Message}），導航網格快取不比對遊戲版本：改版後若區域碰撞有變，請用 /vnav rebuild。");
        }
        return "";
    }

    // 契約：不擲例外。寫不進去（被鎖、磁碟滿、兩個客戶端同時建同一區）只記一行 Information，剛建好的網格照用；
    // 先在記憶體序列化完、再「暫存檔→換名」寫入，目標檔不會是半截。
    private void WriteCache(Navmesh mesh, FileInfo cache, string zone)
    {
        try
        {
            Service.Log.Debug($"Writing cache: {cache.FullName}");
            byte[] bytes;
            using (var ms = new MemoryStream())
            {
                using (var writer = new BinaryWriter(ms, System.Text.Encoding.UTF8, true))
                    mesh.SerializeWithGameVersion(writer, _gameVersion);
                bytes = ms.ToArray();
            }
            Dalamud.Utility.FilesystemUtil.WriteAllBytesSafe(cache.FullName, bytes);
        }
        catch (Exception ex)
        {
            // WriteAllBytesSafe 的暫存檔＝目標＋".tmp"；別的客戶端正開著時刪不掉，留給它自己換名。
            try
            {
                File.Delete(cache.FullName + ".tmp");
            }
            catch (Exception)
            {
            }
            Service.Log.Information($"[NavmeshManager] navmesh「{zone}」寫入快取失敗（{ex.GetType().Name}: {ex.Message}）：這次建好的網格照用，下次進這一區會再建一次（快取鍵 {Path.GetFileNameWithoutExtension(cache.Name)}）");
        }
    }

    // 見 _taskChainLock 的說明：三個多載的讀-改-寫都必須在同一把鎖裡。
    // 不變式：每一節都等前一節做完才判 token；token 刻意不交給 Framework.Run ——
    // 開跑前被取消時排程器會把那一節當場轉成 Canceled、不等前一節，鏈上就會同時跑兩節。
    // 已取消＝擲 OperationCanceledException（async lambda 轉成 Canceled），task 不執行。
    private void ExecuteWhenIdle(Action task, CancellationToken token)
    {
        lock (_taskChainLock)
        {
            var prev = _lastLoadQueryTask;
            _lastLoadQueryTask = Service.Framework.Run(async () =>
            {
                await prev.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
                _ = prev.Exception;
                token.ThrowIfCancellationRequested();
                task();
            });
        }
    }

    private void ExecuteWhenIdle(Func<CancellationToken, Task> task, CancellationToken token)
    {
        lock (_taskChainLock)
        {
            var prev = _lastLoadQueryTask;
            _lastLoadQueryTask = Service.Framework.Run(async () =>
            {
                await prev.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
                _ = prev.Exception;
                token.ThrowIfCancellationRequested();
                var t = task(token);
                await t.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
                LogTaskError(t);
            });
        }
    }

    private Task<T> ExecuteWhenIdle<T>(Func<CancellationToken, Task<T>> task, CancellationToken token)
    {
        lock (_taskChainLock)
        {
            var prev = _lastLoadQueryTask;
            var res = Service.Framework.Run(async () =>
            {
                await prev.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
                _ = prev.Exception;
                token.ThrowIfCancellationRequested();
                var t = task(token);
                await ((Task)t).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
                LogTaskError(t);
                // 網格搜尋途中不看 token：算完時已被取消（換區、重載、CancelAll、呼叫端）的結果屬於作廢的請求，與開跑前取消同樣交回 Canceled。
                if (t.IsCompletedSuccessfully)
                    token.ThrowIfCancellationRequested();
                return t.Result;
            });
            _lastLoadQueryTask = res;
            return res;
        }
    }

    /// <summary>
    /// 「尋路送出後遲遲沒有結果」的診斷。每幀由框架執行緒呼叫(見 Update)。
    /// </summary>
    private void ReportPathfindStall()
    {
        var active = Volatile.Read(ref _numActivePathfinds);
        if (active <= 0)
        {
            _pathfindBusySince = null;
            _lastPathfindStallReport = DateTime.MinValue; // 下一次卡住立刻有一行，不必等節流窗
            return;
        }

        var now = DateTime.Now;
        _pathfindBusySince ??= now;
        var stalled = now - _pathfindBusySince.Value;
        if (stalled < PathfindStallThreshold || now - _lastPathfindStallReport < PathfindStallReportInterval)
            return;
        _lastPathfindStallReport = now;

        var progress = LoadTaskProgress;
        var progressStr = progress < 0 ? "未在建置" : $"建置中 {progress * 100:f0}%";
        var meshStr = Navmesh != null ? "已載入" : "未載入";
        Service.Log.Information(
            $"[vnav卡住診斷] 尋路佇列已經 {stalled.TotalSeconds:f0} 秒沒有排空：進行中＋排隊中共 {active} 筆"
          + $"(其中排隊 {active - 1} 筆)。導航網格={meshStr}，區域「{Volatile.Read(ref _currentZoneLabel)}」、區域鍵「{CurrentKey}」，{progressStr}，"
          + $"過場動畫中={InCutscene}。"
          + $"⇒ 顯示「建置中」時尋路是排在建置後面等，屬正常；顯示「未在建置」而這一行持續出現，"
          + $"代表尋路工作本身沒有完成(飛行路徑在大區域可能真的要跑很久)。");
    }

    private static void Log(string message) => Service.Log.Debug($"[NavmeshManager] [{Thread.CurrentThread.ManagedThreadId}] {message}");
    // 取消不是錯誤：區域切換／重新載入會當幀取消建網格，而 NavmeshBuilder 是用
    // t.Wait() 收工作，取消會被包成 AggregateException ⇒ IsFaulted 為真。
    private static void LogTaskError(Task task)
    {
        if (!task.IsFaulted)
            return;

        var inner = task.Exception!.Flatten().InnerExceptions;
        if (inner.Count > 0 && inner.All(e => e is OperationCanceledException))
            Service.Log.Debug("[NavmeshManager] 導航網格建置被取消(區域切換或重新載入時的正常現象)");
        else
            Service.Log.Error($"[NavmeshManager] Task failed with error: {task.Exception}");
    }
}
