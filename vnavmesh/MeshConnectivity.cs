using DotRecast.Detour;
using System;
using System.Collections.Generic;
using System.Numerics;

namespace Navmesh;

// 本檔契約：一代網格一份（掛在 NavmeshManager.MeshGeneration 上），建好後不可變 ⇒ 任何執行緒可並行讀。
// - 有向：沿 Detour 的多邊形連結走（含 off-mesh 連結；單向連結只算單向），與預設尋路篩選器一致——
//   includeJumps=false 時向上跳躍連結的多邊形當作不存在。所以「走得到」＝FindPath 能不能到（不計搜尋節點上限）。
// - 刻意不用 PathShortening.BuildComponents 的無向分量：多數自訂連結是單向的，無向會把「跳得下去、走不回來」判成相連。
// - 分量編號＝Tarjan 產生順序（反拓樸序）：a 走得到 b 時 b 的編號不大於 a ⇒ b > a 直接判不連通。
public sealed class MeshConnectivity
{
    private readonly DtNavMesh _nav;
    private readonly int[] _bases;     // tile.index → 該 tile 第一個多邊形的節點編號
    private readonly int[] _comp;      // 節點 → 強連通分量
    private readonly int[] _dagStart;  // 分量 → _dagTo 的起點（長度＝分量數＋1）
    private readonly int[] _dagTo;     // 分量間的邊（去重）
    private readonly int[] _compSize;

    public int PolyCount => _comp.Length;
    public int ComponentCount => _compSize.Length;
    public int LargestComponent { get; }
    public int DagEdges => _dagTo.Length;
    public double BuildMs { get; }
    /// <summary>常駐陣列的位元組數（不含物件標頭）。</summary>
    public long RetainedBytes => 4L * (_bases.Length + _comp.Length + _dagStart.Length + _dagTo.Length + _compSize.Length);

    private MeshConnectivity(DtNavMesh nav, int[] bases, int[] comp, int[] dagStart, int[] dagTo, int[] compSize, double ms)
    {
        _nav = nav;
        _bases = bases;
        _comp = comp;
        _dagStart = dagStart;
        _dagTo = dagTo;
        _compSize = compSize;
        BuildMs = ms;
        var largest = 0;
        foreach (var s in compSize)
            largest = Math.Max(largest, s);
        LargestComponent = largest;
    }

    /// <summary>多邊形所屬分量；ref 無效回 -1。</summary>
    public int ComponentOf(long polyRef)
    {
        if (polyRef == 0 || _nav.GetTileAndPolyByRef(polyRef, out var tile, out var poly).Failed() || tile.index >= _bases.Length)
            return -1;
        var node = _bases[tile.index] + poly.index;
        return (uint)node < (uint)_comp.Length ? _comp[node] : -1;
    }

    /// <summary>從分量 a 沿有向連結走不走得到分量 b。</summary>
    public bool Reaches(int a, int b)
    {
        if (a < 0 || b < 0)
            return false;
        if (a == b)
            return true;
        if (b > a)
            return false;
        var seen = new HashSet<int> { a };
        var stack = new Stack<int>();
        stack.Push(a);
        while (stack.Count > 0)
        {
            var c = stack.Pop();
            for (var i = _dagStart[c]; i < _dagStart[c + 1]; ++i)
            {
                var n = _dagTo[i];
                if (n == b)
                    return true;
                if (n > b && seen.Add(n))
                    stack.Push(n);
            }
        }
        return false;
    }

    public static MeshConnectivity Build(DtNavMesh nav, bool includeJumps)
    {
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        var maxTiles = nav.GetMaxTiles();
        var tiles = new DtMeshTile?[maxTiles];
        var bases = new int[maxTiles];
        var total = 0;
        for (var i = 0; i < maxTiles; ++i)
        {
            var tile = nav.GetTile(i);
            if (tile == null || tile.index >= maxTiles)
                continue;
            tiles[tile.index] = tile;
            bases[tile.index] = total;
            total += tile.data?.header?.polyCount ?? 0;
        }
        var nodeTile = new int[total];
        for (var i = 0; i < maxTiles; ++i)
        {
            var count = tiles[i]?.data?.header?.polyCount ?? 0;
            for (var p = 0; p < count; ++p)
                nodeTile[bases[i] + p] = i;
        }

        bool Excluded(DtPoly poly) => !includeJumps && (poly.flags & Navmesh.PolyFlagUpwardJump) != 0;

        // 迭代式 Tarjan：cursor[u]＝u 下一條要看的連結。
        var index = new int[total];
        Array.Fill(index, -1);
        var low = new int[total];
        var comp = new int[total];
        Array.Fill(comp, -1);
        var cursor = new int[total];
        var onStack = new bool[total];
        var sccStack = new int[total];
        var callStack = new int[total];
        int sp = 0, counter = 0, compCount = 0;

        DtPoly PolyOf(int node) => tiles[nodeTile[node]]!.data.polys[node - bases[nodeTile[node]]];

        void Enter(int v, ref int csp)
        {
            index[v] = low[v] = counter++;
            sccStack[sp++] = v;
            onStack[v] = true;
            var t = tiles[nodeTile[v]]!;
            cursor[v] = t.polyLinks[v - bases[nodeTile[v]]];
            callStack[csp++] = v;
        }

        for (var s = 0; s < total; ++s)
        {
            if (index[s] != -1)
                continue;
            if (Excluded(PolyOf(s)))
            {
                index[s] = counter++;
                comp[s] = compCount++;
                continue;
            }
            var csp = 0;
            Enter(s, ref csp);
            while (csp > 0)
            {
                var u = callStack[csp - 1];
                var tile = tiles[nodeTile[u]]!;
                var l = cursor[u];
                if (l != DtNavMesh.DT_NULL_LINK)
                {
                    cursor[u] = tile.links[l].next;
                    var nb = tile.links[l].refs;
                    if (nb == 0)
                        continue;
                    nav.GetTileAndPolyByRefUnsafe(nb, out var nbTile, out var nbPoly);
                    if (Excluded(nbPoly))
                        continue;
                    var v = bases[nbTile.index] + nbPoly.index;
                    if (index[v] == -1)
                        Enter(v, ref csp);
                    else if (onStack[v])
                        low[u] = Math.Min(low[u], index[v]);
                    continue;
                }
                --csp;
                if (low[u] == index[u])
                {
                    int w;
                    do
                    {
                        w = sccStack[--sp];
                        onStack[w] = false;
                        comp[w] = compCount;
                    } while (w != u);
                    ++compCount;
                }
                if (csp > 0)
                {
                    var parent = callStack[csp - 1];
                    low[parent] = Math.Min(low[parent], low[u]);
                }
            }
        }

        var compSize = new int[compCount];
        foreach (var c in comp)
            ++compSize[c];

        // 縮點後的邊：只收跨分量的，排序去重成 CSR。
        var edges = new List<long>();
        for (var u = 0; u < total; ++u)
        {
            var tile = tiles[nodeTile[u]]!;
            var poly = tile.data.polys[u - bases[nodeTile[u]]];
            if (Excluded(poly))
                continue;
            for (var l = tile.polyLinks[poly.index]; l != DtNavMesh.DT_NULL_LINK; l = tile.links[l].next)
            {
                var nb = tile.links[l].refs;
                if (nb == 0)
                    continue;
                nav.GetTileAndPolyByRefUnsafe(nb, out var nbTile, out var nbPoly);
                if (Excluded(nbPoly))
                    continue;
                var cv = comp[bases[nbTile.index] + nbPoly.index];
                if (cv != comp[u])
                    edges.Add(((long)comp[u] << 32) | (uint)cv);
            }
        }
        edges.Sort();
        var dagStart = new int[compCount + 1];
        var dagTo = new List<int>(edges.Count);
        long prev = -1;
        foreach (var e in edges)
        {
            if (e == prev)
                continue;
            prev = e;
            ++dagStart[(int)(e >> 32) + 1];
            dagTo.Add((int)(e & 0xFFFFFFFF));
        }
        for (var c = 0; c < compCount; ++c)
            dagStart[c + 1] += dagStart[c];

        return new(nav, bases, comp, dagStart, [.. dagTo], compSize, System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds);
    }

    /// <summary>ResolveNear 的結果：Found＝point 有效；NotFound＝半徑內沒有 from 走得到的網格點；NoStart＝from 吸附不到網格。</summary>
    public enum NearStatus { Found, NotFound, NoStart }

    /// <summary>
    /// 在 target 的 XZ 附近（由近而遠、上限 radiusXZ）找 from 走得到的網格點。水平距離優先；
    /// 水平距離相差 <see cref="SameSpotXZ"/> 以內的候選（例如上下多層）取 Y 最接近 target.Y 的。
    /// </summary>
    public NearStatus ResolveNear(NavmeshQuery q, Vector3 target, Vector3 from, float radiusXZ, out Vector3 point)
    {
        point = default;
        var fromRef = q.FindNearestMeshPoly(from);
        if (fromRef == 0)
            fromRef = q.FindNearestMeshPoly(from, 5, NavmeshManager.RelaxedSnapHalfY);
        var fromComp = ComponentOf(fromRef);
        if (fromComp < 0)
            return NearStatus.NoStart;

        var reach = new Dictionary<int, bool>();
        var candidates = new List<(Vector3 Pt, float XZ)>();
        var r = MathF.Min(radiusXZ, NearFirstRadius);
        while (true)
        {
            candidates.Clear();
            var minXZ = float.MaxValue;
            foreach (var p in q.FindIntersectingMeshPolys(target, new(r, NearHalfY, r)))
            {
                var c = ComponentOf(p);
                if (!reach.TryGetValue(c, out var ok))
                    reach[c] = ok = Reaches(fromComp, c);
                if (!ok || q.FindNearestPointOnMeshPoly(target, p) is not { } pt)
                    continue;
                var dxz = Vector2.Distance(new(pt.X, pt.Z), new(target.X, target.Z));
                candidates.Add((pt, dxz));
                minXZ = MathF.Min(minXZ, dxz);
            }
            // 框是正方形：只有水平距離 ≤ r 的才保證沒有更近的漏在框外。
            if (minXZ <= r)
            {
                var bestY = float.MaxValue;
                foreach (var (pt, dxz) in candidates)
                {
                    var dy = MathF.Abs(pt.Y - target.Y);
                    if (dxz <= minXZ + SameSpotXZ && dy < bestY)
                    {
                        bestY = dy;
                        point = pt;
                    }
                }
                return NearStatus.Found;
            }
            if (r >= radiusXZ)
                return NearStatus.NotFound;
            r = MathF.Min(radiusXZ, r * 4);
        }
    }

    public const float NearFirstRadius = 4;
    /// <summary>垂直搜尋半邊長；與 Query.Mesh.PointOnFloor 相同（呼叫端常不知道高度）。</summary>
    public const float NearHalfY = 2048;
    public const float SameSpotXZ = 0.5f;
    public const float MaxRadiusXZ = 512;
}
