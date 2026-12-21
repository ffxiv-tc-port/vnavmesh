using DotRecast.Core;
using DotRecast.Core.Numerics;
using DotRecast.Detour;
using DotRecast.Detour.Extras.Jumplink;
using DotRecast.Recast;
using Navmesh.NavVolume;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;

namespace Navmesh;

// utility for building a navmesh from scene data
// individual tiles can be built concurrently
public class NavmeshBuilder
{
    public record struct Intermediates(RcHeightfield SolidHeightfield, RcCompactHeightfield CompactHeightfield, RcContourSet ContourSet, RcPolyMesh PolyMesh, RcPolyMeshDetail? DetailMesh);

    public RcContext Telemetry = new();
    public NavmeshSettings Settings;
    public SceneExtractor Scene;
    public Vector3 BoundsMin;
    public Vector3 BoundsMax;
    public int NumTilesX;
    public int NumTilesZ;
    public Navmesh Navmesh; // should not be accessed while building tiles

    private NavmeshCustomization customization;

    private int _walkableClimbVoxels;
    private int _walkableHeightVoxels;
    private int _walkableRadiusVoxels;
    private float _walkableNormalThreshold;
    private int _borderSizeVoxels;
    private float _borderSizeWorld;
    private int _tileSizeXVoxels;
    private int _tileSizeZVoxels;
    private int _voxelizerNumX = 1;
    private int _voxelizerNumY = 1;
    private int _voxelizerNumZ = 1;

    // BuildTiles 把 tile 分給多條背景執行緒，所以這個計數只用 Interlocked 累加。
    private int _tilesBuilt;
    public int TilesBuilt => Volatile.Read(ref _tilesBuilt);

    /// <summary>產生向上跳躍連結（建置前設定）。false 時建置流程與網格逐位元組和沒有這個功能時相同。</summary>
    public bool UpwardJumpLinks { get; init; }
    private int _upwardJumpLinksAdded;
    private int _upwardJumpLinksSkipped;
    public int UpwardJumpLinksAdded => Volatile.Read(ref _upwardJumpLinksAdded);
    /// <summary>端點不全在同一塊 tile 而略過的條數（產生器只在 tile 內部取點，預期恆 0）。</summary>
    public int UpwardJumpLinksSkipped => Volatile.Read(ref _upwardJumpLinksSkipped);

    // 不保留中間資料時各建置執行緒輪流重用的大陣列；份數不超過同時建置的 tile 數，BuildTiles 結束即放掉。
    // 高度場的 span 分頁另外放在所有 tile 共用的 _spanPages：每塊只佔它真的用到的頁數。
    private sealed class TileScratch
    {
        public uint[]? Columns;
        public Voxelizer? Voxelizer;
        public readonly RcBuildScratch Recast = new();
    }

    private readonly ConcurrentBag<TileScratch> _tileScratch = new();
    private readonly RcSpanPageSource _spanPages = new();

    public NavmeshBuilder(SceneDefinition scene, NavmeshCustomization customization)
    {
        Settings = customization.Settings;
        var flyable = customization.IsFlyingSupported(scene);
        this.customization = customization;

        // load all meshes
        Scene = new(scene);
        customization.CustomizeScene(Scene);

        BoundsMin = new(-1024);
        BoundsMax = new(1024);
        NumTilesX = NumTilesZ = Settings.NumTiles[0];
        Service.Log.Debug($"starting building {NumTilesX}x{NumTilesZ} navmesh, customization = {customization.GetType()} v{customization.Version}");

        // create empty navmesh
        var navmeshParams = new DtNavMeshParams();
        navmeshParams.orig = BoundsMin.SystemToRecast();
        navmeshParams.tileWidth = (BoundsMax.X - BoundsMin.X) / NumTilesX;
        navmeshParams.tileHeight = (BoundsMax.Z - BoundsMin.Z) / NumTilesZ;
        navmeshParams.maxTiles = NumTilesX * NumTilesZ;
        navmeshParams.maxPolys = 1 << DtNavMesh.DT_POLY_BITS;

        var navmesh = new DtNavMesh(navmeshParams, Settings.PolyMaxVerts);
        var volume = flyable ? new VoxelMap(BoundsMin, BoundsMax, Settings.NumTiles) : null;
        Navmesh = new(customization.Version, navmesh, volume);

        // calculate derived parameters
        _walkableClimbVoxels = (int)MathF.Floor(Settings.AgentMaxClimb / Settings.CellHeight);
        _walkableHeightVoxels = (int)MathF.Ceiling(Settings.AgentHeight / Settings.CellHeight);
        _walkableRadiusVoxels = (int)MathF.Ceiling(Settings.AgentRadius / Settings.CellSize);
        _walkableNormalThreshold = Settings.AgentMaxSlopeDeg.Degrees().Cos();
        _borderSizeVoxels = 3 + _walkableRadiusVoxels;
        _borderSizeWorld = _borderSizeVoxels * Settings.CellSize;
        _tileSizeXVoxels = (int)MathF.Ceiling(navmeshParams.tileWidth / Settings.CellSize) + 2 * _borderSizeVoxels;
        _tileSizeZVoxels = (int)MathF.Ceiling(navmeshParams.tileHeight / Settings.CellSize) + 2 * _borderSizeVoxels;
        if (volume != null)
        {
            _voxelizerNumY = Settings.NumTiles[0];
            for (int i = 1; i < Settings.NumTiles.Length; ++i)
            {
                var n = Settings.NumTiles[i];
                _voxelizerNumX *= n;
                _voxelizerNumY *= n;
                _voxelizerNumZ *= n;
            }
        }
    }

    // TODO this is kinda more complicated than it needs to be because we're trying to maintain tile order in the output mesh
    // keepIntermediates=false：各 tile 的高度場等中間資料建完即放掉並回傳空清單（只有偵錯視窗要看它們）；建出的網格不變。
    // cancel：已取消時，還沒拿到號誌的 tile 不再建置、不呼叫 onTileFinished（工作以 Canceled 結束）。
    public List<RcBuilderResult> BuildTiles(Action? onTileFinished = null, bool keepIntermediates = true, CancellationToken cancel = default)
    {
        var tasks = new List<Task<(DtMeshData?, VoxelMap?, RcBuilderResult?, int, int)>>();

        int threadCount;

        var maxThreads = Environment.ProcessorCount;
        var wantedThreads = Service.Config.BuildMaxCores;
        if (wantedThreads <= 0)
            threadCount = maxThreads + wantedThreads;
        else
            threadCount = wantedThreads;
        threadCount = Math.Clamp(threadCount, 1, maxThreads);

        var sem = new SemaphoreSlim(threadCount, threadCount);

        for (var z = 0; z < NumTilesZ; z++)
        {
            for (var x = 0; x < NumTilesX; x++)
            {
                var z0 = z;
                var x0 = x;
                tasks.Add(Task.Run(async () =>
                {
                    await sem.WaitAsync();
                    TileScratch? scratch = null;
                    try
                    {
                        cancel.ThrowIfCancellationRequested();
                        if (!keepIntermediates && !_tileScratch.TryTake(out scratch))
                            scratch = new TileScratch();
                        var (tile, vox, rc) = BuildTile(x0, z0, scratch);

                        VoxelMap? thisVolume = null;
                        if (vox != null)
                        {
                            thisVolume = new VoxelMap(BoundsMin, BoundsMax, Settings.NumTiles);
                            thisVolume.Build(vox, x0, z0);
                            thisVolume.CompactTiles();
                            if (scratch != null)
                            {
                                vox.Clear();
                                scratch.Voxelizer = vox;
                            }
                        }

                        onTileFinished?.Invoke();
                        return (tile, thisVolume, keepIntermediates ? rc : null, x0, z0);
                    }
                    finally
                    {
                        if (scratch != null)
                            _tileScratch.Add(scratch);
                        sem.Release();
                    }
                }));
            }
        }

        var results = new List<RcBuilderResult>();

        foreach (var t in tasks)
        {
            t.Wait();
            var (tile, vox, result, tileX, tileZ) = t.Result;
            if (tile != null)
                Navmesh.Mesh.AddTile(tile, 0, 0);
            if (Navmesh.Volume != null && vox != null)
                MergeTile(Navmesh.Volume, tileX, tileZ, vox);

            if (result != null)
                results.Add(result);
        }

        _tileScratch.Clear();
        _spanPages.Clear();
        return results;
    }

    private static void MergeTile(VoxelMap parent, int x, int z, VoxelMap child)
    {
        var shift = parent.RootTile.Subdivision.Count;

        for (ushort i = 0; i < child.RootTile.NumCells; i++)
        {
            var contents = child.RootTile.GetCell(i);
            if ((contents & VoxelMap.VoxelOccupiedBit) == 0)
                continue; // empty

            if ((contents & VoxelMap.VoxelIdMask) != VoxelMap.VoxelIdMask)
                contents += (ushort)shift;

            parent.RootTile.SetCell(i, contents);
        }
        parent.RootTile.Subdivision.AddRange(child.RootTile.Subdivision);
    }

    // this can be called concurrently; returns intermediate data that can be discarded if not used
    public (DtMeshData?, Voxelizer?, RcBuilderResult) BuildTile(int x, int z) => BuildTile(x, z, null);

    // scratch != null：高度場、緊湊高度場與體素器都借用 scratch 的陣列，回傳的 RcBuilderResult 在同一份 scratch 建下一塊前就失效。
    private (DtMeshData?, Voxelizer?, RcBuilderResult) BuildTile(int x, int z, TileScratch? scratch)
    {
        var timer = Timer.Create();

        // 0. calculate tile bounds
        // we expand the heighfield bounding box by border size to find the extents of geometry we need to build this tile
        // this is done in order to make sure that the navmesh tiles connect correctly at the borders, and the obstacles close to the border work correctly with the dilation process
        // no polygons (or contours) will be created on the border area
        float widthWorld = Navmesh.Mesh.GetParams().tileWidth;
        float heightWorld = Navmesh.Mesh.GetParams().tileHeight;
        var tileBoundsMin = new Vector3(BoundsMin.X + x * widthWorld, BoundsMin.Y, BoundsMin.Z + z * heightWorld);
        var tileBoundsMax = new Vector3(tileBoundsMin.X + widthWorld, BoundsMax.Y, tileBoundsMin.Z + heightWorld);
        tileBoundsMin.X -= _borderSizeWorld;
        tileBoundsMin.Z -= _borderSizeWorld;
        tileBoundsMax.X += _borderSizeWorld;
        tileBoundsMax.Z += _borderSizeWorld;

        // 1. voxelize raw geometry
        // this creates a 'solid heightfield', which is a grid of sorted linked lists of spans
        // each span contains an 'area id', which is either walkable (if normal is good) or not (otherwise); areas outside spans contains no geometry at all
        var shf = new RcHeightfield(_tileSizeXVoxels, _tileSizeZVoxels, tileBoundsMin.SystemToRecast(), tileBoundsMax.SystemToRecast(), Settings.CellSize, Settings.CellHeight, _borderSizeVoxels, scratch?.Columns, scratch != null ? _spanPages : null);
        var vox = Navmesh.Volume != null ? scratch?.Voxelizer ?? new Voxelizer(_voxelizerNumX, _voxelizerNumY, _voxelizerNumZ) : null;
        if (scratch != null)
        {
            scratch.Columns = null;
            scratch.Voxelizer = null;
        }
        var rasterizer = new NavmeshRasterizer(shf, _walkableNormalThreshold, _walkableClimbVoxels, _walkableHeightVoxels, Settings.Filtering.HasFlag(NavmeshSettings.Filter.Interiors), vox, Telemetry);
        rasterizer.Rasterize(Scene, SceneExtractor.MeshType.FileMesh | SceneExtractor.MeshType.CylinderMesh | SceneExtractor.MeshType.AnalyticShape, true, true); // rasterize normal geometry
        rasterizer.Rasterize(Scene, SceneExtractor.MeshType.Terrain | SceneExtractor.MeshType.AnalyticPlane, false, true); // rasterize terrain and bounding planes

        // 2. perform a bunch of postprocessing on a heightfield
        if (Settings.Filtering.HasFlag(NavmeshSettings.Filter.LowHangingObstacles))
        {
            // mark non-walkable spans as walkable if their maximum is within climb distance of the span below
            // this allows climbing stairs, walking over curbs, etc
            RcFilters.FilterLowHangingWalkableObstacles(Telemetry, _walkableClimbVoxels, shf);
        }

        if (Settings.Filtering.HasFlag(NavmeshSettings.Filter.LedgeSpans))
        {
            // mark 'ledge' spans as non-walkable - spans that have too large height distance to the neighbour
            // this reduces the impact of voxelization error
            RcFilters.FilterLedgeSpans(Telemetry, _walkableHeightVoxels, _walkableClimbVoxels, shf);
        }

        if (Settings.Filtering.HasFlag(NavmeshSettings.Filter.WalkableLowHeightSpans))
        {
            // mark walkable spans of very low height (smaller than agent height) as non-walkable (TODO: do we still need it?)
            RcFilters.FilterWalkableLowHeightSpans(Telemetry, _walkableHeightVoxels, shf);
        }

        // 3. create a 'compact heightfield' structure
        // this is very similar to a normal heightfield, except that spans are now stored in a single array, and grid cells just contain consecutive ranges
        // this also contains connectivity data (links to neighbouring cells)
        // note that spans from null areas are not added to the compact heightfield
        // also note that for each span, y is equal to the solid span's smax (makes sense - in solid, walkable voxel is one containing walkable geometry, so free area is 'above')
        // h is not really used beyond connectivity calculations (it's a distance to the next span - potentially of null area - or to maxheight)
        var chf = RcCompacts.BuildCompactHeightfield(Telemetry, _walkableHeightVoxels, _walkableClimbVoxels, shf, scratch?.Recast);

        // 4. mark spans that are too close to unwalkable as unwalkable, to account for actor's non-zero radius
        // this changes area of some spans from walkable to non-walkable
        // note that before this step, compact heightfield has no non-walkable spans
        // 向上跳躍要找的懸崖邊緣正是侵蝕會清掉的那一圈，所以先留一份侵蝕前的 areas。
        int[]? preErosionAreas = UpwardJumpLinks ? chf.areas.AsSpan(0, chf.spanCount).ToArray() : null;
        RcAreas.ErodeWalkableArea(Telemetry, _walkableRadiusVoxels, chf);
        // note: this is the good time to mark convex poly areas with custom area ids

        // 5. build connected regions; this assigns region ids to spans in the compact heightfield
        // there are different algorithms with different tradeoffs
        var regionMinArea = (int)(Settings.RegionMinSize * Settings.RegionMinSize);
        var regionMergeArea = (int)(Settings.RegionMergeSize * Settings.RegionMergeSize);
        if (Settings.Partitioning == RcPartition.WATERSHED)
        {
            RcRegions.BuildDistanceField(Telemetry, chf);
            RcRegions.BuildRegions(Telemetry, chf, regionMinArea, regionMergeArea);
        }
        else if (Settings.Partitioning == RcPartition.MONOTONE)
        {
            RcRegions.BuildRegionsMonotone(Telemetry, chf, regionMinArea, regionMergeArea);
        }
        else
        {
            RcRegions.BuildLayerRegions(Telemetry, chf, regionMinArea);
        }

        // 6. build contours around regions, then simplify them to reduce vertex count
        // contour set is just a list of contours, each of which is (when projected to XZ plane) a simple non-convex polygon that belong to a single region with a single area id
        var polyMaxEdgeLenVoxels = (int)(Settings.PolyMaxEdgeLen / Settings.CellSize);
        var cset = RcContours.BuildContours(Telemetry, chf, Settings.PolyMaxSimplificationError, polyMaxEdgeLenVoxels, RcBuildContoursFlags.RC_CONTOUR_TESS_WALL_EDGES);

        // 7. triangulate contours to build a mesh of convex polygons with adjacency information
        var pmesh = RcMeshs.BuildPolyMesh(Telemetry, cset, Settings.PolyMaxVerts);
        for (int i = 0; i < pmesh.npolys; ++i)
            pmesh.flags[i] = 1;

        // 8. split polygonal mesh into triangular mesh with correct height
        // this step is optional
        var detailSampleDist = Settings.DetailSampleDist < 0.9f ? 0 : Settings.CellSize * Settings.DetailSampleDist;
        var detailSampleMaxError = Settings.CellHeight * Settings.DetailMaxSampleError;
        RcPolyMeshDetail? dmesh = RcMeshDetails.BuildPolyMeshDetail(Telemetry, pmesh, chf, detailSampleDist, detailSampleMaxError);

        // 9. create detour navmesh data
        var navmeshConfig = new DtNavMeshCreateParams()
        {
            verts = pmesh.verts,
            vertCount = pmesh.nverts,
            polys = pmesh.polys,
            polyFlags = pmesh.flags,
            polyAreas = pmesh.areas,
            polyCount = pmesh.npolys,
            nvp = pmesh.nvp,

            detailMeshes = dmesh?.meshes,
            detailVerts = dmesh?.verts,
            detailVertsCount = dmesh?.nverts ?? 0,
            detailTris = dmesh?.tris,
            detailTriCount = dmesh?.ntris ?? 0,

            tileX = x,
            tileZ = z,
            tileLayer = 0, // TODO: do we care to use layers?..
            bmin = pmesh.bmin,
            bmax = pmesh.bmax,

            walkableHeight = Settings.AgentHeight,
            walkableRadius = Settings.AgentRadius,
            walkableClimb = Settings.AgentMaxClimb,
            cs = Settings.CellSize,
            ch = Settings.CellHeight,

            buildBvTree = true, // TODO: false if using layers?
        };
        customization.CustomizeSettings(navmeshConfig);

        var builderResult = new RcBuilderResult(x, z, shf, chf, cset, pmesh, dmesh, Telemetry);
        var bl = new JumpLinkBuilder([builderResult]);

        void addConnections(List<JumpLink> links)
        {
            foreach (var link in links)
            {
                RcVec3f prev = default;
                for (var i = 0; i < link.startSamples.Length; i++)
                {
                    var p = link.startSamples[i].p;
                    var q = link.endSamples[i].p;
                    if (i == 0 || RcVecUtils.Dist2D(prev, p) > Settings.AgentRadius)
                    {
                        navmeshConfig.AddOffMeshConnection(p.RecastToSystem(), q.RecastToSystem(), Settings.AgentRadius, false);
                        prev = p;
                    }
                }
            }
        }

        if (Settings.GenerateEdgeClimbLinks)
        {
            var cfg = new JumpLinkBuilderConfig(
                Settings.CellSize,
                Settings.CellHeight,
                Settings.AgentRadius,
                Settings.AgentHeight,
                Settings.AgentMaxClimb,
                Settings.GroundTolerance,
                -Settings.AgentRadius * 0.2f,
                Settings.CellSize + 2 * Settings.AgentRadius + Settings.ClimbDownDistance,
                -Settings.ClimbDownMaxHeight,
                -Settings.ClimbDownMinHeight,
                0
            );
            addConnections(bl.Build(cfg, JumpLinkType.EDGE_CLIMB_DOWN));
        }

        if (Settings.GenerateEdgeJumpLinks)
        {
            var cfg = new JumpLinkBuilderConfig(
                Settings.CellSize,
                Settings.CellHeight,
                Settings.AgentRadius,
                Settings.AgentHeight,
                Settings.AgentMaxClimb,
                Settings.GroundTolerance,
                -Settings.AgentRadius * 0.2f,
                Settings.EdgeJumpEndDistance,
                -Settings.EdgeJumpMaxDrop,
                -Settings.EdgeJumpMinDrop,
                Settings.EdgeJumpHeight
            );
            addConnections(bl.Build(cfg, JumpLinkType.EDGE_JUMP));
        }

        if (preErosionAreas != null)
        {
            foreach (var link in global::Navmesh.UpwardJumpLinks.Generate(chf, preErosionAreas, _walkableClimbVoxels, _walkableHeightVoxels))
            {
                if (navmeshConfig.TryAddOffMeshConnectionInTile(link.Start, link.End, Settings.AgentRadius, (int)Navmesh.AreaId.UpwardJump, Navmesh.PolyFlagUpwardJump))
                    Interlocked.Increment(ref _upwardJumpLinksAdded);
                else
                    Interlocked.Increment(ref _upwardJumpLinksSkipped);
            }
        }

        var navmeshData = DtNavMeshBuilder.CreateNavMeshData(navmeshConfig);
        if (scratch != null)
            scratch.Columns = shf.ReleaseStorage();

        Interlocked.Increment(ref _tilesBuilt);
        Service.Log.Verbose($"built navmesh tile {x}x{z} in {timer.Value().TotalMilliseconds}ms");
        return (navmeshData, vox, builderResult);
    }
}
