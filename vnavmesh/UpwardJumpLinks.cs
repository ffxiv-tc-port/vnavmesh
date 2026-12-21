// Copyright (c) 2026 AtmoOmen (Navex). BSD-3-Clause，全文見 THIRD-PARTY-NOTICES。
// 改寫自 AtmoOmen/Navex@9ecb712 的 UpwardJumpLinkGenerator.cs 與 WorldCharacterPhysics.cs。
// 修改：改用侵蝕前的 areas 找邊緣，再把起跳點／落點推到侵蝕後仍可走的 span；方向位移改用 Recast 的
// GetDirOffsetX/Y（原碼 X 方向與 GetCon 相反）；攀爬／淨高改用本網格的設定。
using DotRecast.Recast;
using System;
using System.Collections.Generic;
using System.Numerics;

namespace Navmesh;

// 契約：只讀 chf；preErosionAreas＝ErodeWalkableArea 之前 chf.areas 的複本，chf.areas 本身是侵蝕後的值。
// 產生的兩端都落在本 tile 內部（不含 border）且侵蝕後可走，所以連得上本 tile 的多邊形。
internal static class UpwardJumpLinks
{
    public readonly record struct Link(Vector3 Start, Vector3 End);

    private readonly record struct EdgeClusterKey(int Dir, int StartX, int StartY, int StartZ, int EndX, int EndY, int EndZ);

    // 角色物理（國服觀察值，沿用 Navex）。
    private const float MoveSpeed = 6f;
    private const float Gravity = 30f;
    private const float JumpSpeed = 10.4f;
    private const float CollisionSphereRadius = 0.5f;
    private const float CharacterHeight = 1.01f + CollisionSphereRadius;
    private const float MaxSafeJumpHeight = 1.50f;

    private const float BodyBottomClearance = 0.30f;
    private const float MinTakeoffBackDist = 0.40f;
    private const float MaxTakeoffBackDist = 2.00f;
    private const float TakeoffSafetyMargin = 0.25f;
    private const int MaxBackSteps = 10;
    private const int MaxLandingPushSteps = 4;

    public static List<Link> Generate(RcCompactHeightfield chf, int[] preErosionAreas, int walkableClimbVoxels, int walkableHeightVoxels)
    {
        var results = new List<Link>();
        if (chf.spanCount == 0)
            return results;

        var cs = chf.cs;
        var ch = chf.ch;
        var border = chf.borderSize;
        var minJumpVoxels = walkableClimbVoxels + 1;
        var maxJumpVoxels = (int)MathF.Floor(MaxSafeJumpHeight / ch);
        var bodyVoxels = (int)MathF.Ceiling(CharacterHeight / ch);
        var bodyBottomOffsetVoxels = (int)MathF.Floor(BodyBottomClearance / ch);
        var maxClimb = walkableClimbVoxels * ch;
        if (maxJumpVoxels < minJumpVoxels)
            return results;

        var maxStepCells = Math.Clamp((int)MathF.Ceiling(1.0f / cs), 1, 4);
        var visited = new HashSet<EdgeClusterKey>();
        var maxX = chf.width - border;
        var maxZ = chf.height - border;

        for (var z = border; z < maxZ; ++z)
        {
            for (var x = border; x < maxX; ++x)
            {
                var cell = chf.cells[z * chf.width + x];
                for (int i = cell.index, end = cell.index + cell.count; i < end; ++i)
                {
                    if (preErosionAreas[i] == RcConstants.RC_NULL_AREA)
                        continue;
                    var span = chf.spans[i];

                    for (var dir = 0; dir < 4; ++dir)
                    {
                        if (RcCommons.GetCon(ref chf.spans[i], dir) != RcConstants.RC_NOT_CONNECTED)
                            continue;

                        var dx = RcCommons.GetDirOffsetX(dir);
                        var dz = RcCommons.GetDirOffsetY(dir);

                        if (!TryFindLandingSpan(chf, preErosionAreas, x, z, span.y, span.h, dx, dz, maxStepCells, minJumpVoxels, maxJumpVoxels, walkableHeightVoxels, bodyVoxels, out var edgeLandX, out var edgeLandZ, out var edgeLandY, out var edgeLandIdx))
                            continue;

                        if (!TryComputeTakeoffDistanceWindow((edgeLandY - span.y) * ch, out var minDist, out var maxDist))
                            continue;

                        var edgeToLandDist = (Math.Abs(edgeLandX - x) + Math.Abs(edgeLandZ - z)) * cs;
                        var idealTotalDist = Math.Clamp(minDist + TakeoffSafetyMargin, minDist, MathF.Max(minDist, maxDist - 0.2f));
                        var desiredBackDist = Math.Clamp(idealTotalDist - edgeToLandDist, MinTakeoffBackDist, MaxTakeoffBackDist);
                        var backSteps = Math.Clamp((int)MathF.Round(desiredBackDist / cs), 2, MaxBackSteps);

                        if (!TryFindRunUpTakeoffSpan(chf, preErosionAreas, x, z, span.y, -dx, -dz, backSteps, walkableClimbVoxels, walkableHeightVoxels, out var takeoffX, out var takeoffZ, out var takeoffY))
                            continue;

                        if (!TryPushLandingInward(chf, preErosionAreas, edgeLandX, edgeLandZ, edgeLandY, edgeLandIdx, dx, dz, walkableClimbVoxels, walkableHeightVoxels, out var landX, out var landZ, out var landY))
                            continue;

                        var totalDeltaY = (landY - takeoffY) * ch;
                        if (totalDeltaY <= maxClimb || totalDeltaY > MaxSafeJumpHeight
                            || !TryComputeTakeoffDistanceWindow(totalDeltaY, out var actualMinDist, out var actualMaxDist))
                            continue;

                        var totalSteps = Math.Abs(landX - takeoffX) + Math.Abs(landZ - takeoffZ);
                        var totalDist = totalSteps * cs;
                        if (totalDist < actualMinDist || totalDist > actualMaxDist)
                            continue;

                        if (!HasClearParabolicTrajectory(chf, takeoffX, takeoffZ, takeoffY, dx, dz, totalSteps, bodyVoxels, bodyBottomOffsetVoxels))
                            continue;

                        var start = new Vector3(chf.bmin.X + (takeoffX + 0.5f) * cs, chf.bmin.Y + takeoffY * ch, chf.bmin.Z + (takeoffZ + 0.5f) * cs);
                        var target = new Vector3(chf.bmin.X + (landX + 0.5f) * cs, chf.bmin.Y + landY * ch, chf.bmin.Z + (landZ + 0.5f) * cs);
                        var key = new EdgeClusterKey(dir, Quantize(start.X), Quantize(start.Y), Quantize(start.Z), Quantize(target.X), Quantize(target.Y), Quantize(target.Z));
                        if (visited.Add(key))
                            results.Add(new(start, target));
                    }
                }
            }
        }
        return results;
    }

    private static bool InInterior(RcCompactHeightfield chf, int x, int z)
        => x >= chf.borderSize && x < chf.width - chf.borderSize && z >= chf.borderSize && z < chf.height - chf.borderSize;

    private static float EvaluateJumpHeight(float t) => JumpSpeed * t - 0.5f * Gravity * t * t;

    private static bool TryComputeTakeoffDistanceWindow(float deltaY, out float minDistance, out float maxDistance)
    {
        minDistance = maxDistance = 0;
        if (deltaY <= 0)
            return false;
        var discriminant = JumpSpeed * JumpSpeed - 2f * Gravity * deltaY;
        if (discriminant < 0)
            return false;
        var sqrt = MathF.Sqrt(discriminant);
        minDistance = MoveSpeed * (JumpSpeed - sqrt) / Gravity + CollisionSphereRadius;
        maxDistance = MoveSpeed * (JumpSpeed + sqrt) / Gravity;
        return maxDistance > minDistance;
    }

    // 從邊緣往回找助跑起點：每一步高低差在可攀爬範圍內；走滿 backSteps 後若該點被侵蝕掉，繼續往回直到侵蝕後可走或用完 MaxBackSteps。
    private static bool TryFindRunUpTakeoffSpan(RcCompactHeightfield chf, int[] preAreas, int edgeX, int edgeZ, int edgeY, int backDx, int backDz, int backSteps, int climbVoxels, int heightVoxels, out int takeoffX, out int takeoffZ, out int takeoffY)
    {
        takeoffX = edgeX;
        takeoffZ = edgeZ;
        takeoffY = edgeY;
        var prevY = edgeY;
        for (var step = 1; step <= MaxBackSteps; ++step)
        {
            var cx = edgeX + backDx * step;
            var cz = edgeZ + backDz * step;
            if (!InInterior(chf, cx, cz))
                return false;

            var cell = chf.cells[cz * chf.width + cx];
            var bestIdx = -1;
            var bestDelta = int.MaxValue;
            for (int i = cell.index, end = cell.index + cell.count; i < end; ++i)
            {
                if (preAreas[i] == RcConstants.RC_NULL_AREA || chf.spans[i].h < heightVoxels)
                    continue;
                var delta = Math.Abs(chf.spans[i].y - prevY);
                if (delta <= climbVoxels && delta < bestDelta)
                {
                    bestDelta = delta;
                    bestIdx = i;
                }
            }
            if (bestIdx < 0)
                return false;

            prevY = chf.spans[bestIdx].y;
            takeoffX = cx;
            takeoffZ = cz;
            takeoffY = prevY;
            if (step >= backSteps && chf.areas[bestIdx] != RcConstants.RC_NULL_AREA)
                return true;
        }
        return false;
    }

    // 落點在上層平台的邊緣，侵蝕後必定不可走：沿跳躍方向往內推，直到侵蝕後可走的 span（高低差在可攀爬範圍內）。
    private static bool TryPushLandingInward(RcCompactHeightfield chf, int[] preAreas, int edgeX, int edgeZ, int edgeY, int edgeIdx, int dx, int dz, int climbVoxels, int heightVoxels, out int landX, out int landZ, out int landY)
    {
        landX = edgeX;
        landZ = edgeZ;
        landY = edgeY;
        if (chf.areas[edgeIdx] != RcConstants.RC_NULL_AREA)
            return true;

        var prevY = edgeY;
        for (var step = 1; step <= MaxLandingPushSteps; ++step)
        {
            var cx = edgeX + dx * step;
            var cz = edgeZ + dz * step;
            if (!InInterior(chf, cx, cz))
                return false;

            var cell = chf.cells[cz * chf.width + cx];
            var bestIdx = -1;
            var bestDelta = int.MaxValue;
            for (int i = cell.index, end = cell.index + cell.count; i < end; ++i)
            {
                if (preAreas[i] == RcConstants.RC_NULL_AREA || chf.spans[i].h < heightVoxels)
                    continue;
                var delta = Math.Abs(chf.spans[i].y - prevY);
                if (delta <= climbVoxels && delta < bestDelta)
                {
                    bestDelta = delta;
                    bestIdx = i;
                }
            }
            if (bestIdx < 0)
                return false;

            prevY = chf.spans[bestIdx].y;
            landX = cx;
            landZ = cz;
            landY = prevY;
            if (chf.areas[bestIdx] != RcConstants.RC_NULL_AREA)
                return true;
        }
        return false;
    }

    private static bool HasClearParabolicTrajectory(RcCompactHeightfield chf, int takeoffX, int takeoffZ, int takeoffY, int dx, int dz, int totalSteps, int bodyVoxels, int bodyBottomOffsetVoxels)
    {
        var cs = chf.cs;
        var ch = chf.ch;
        for (var step = 1; step < totalSteps; ++step)
        {
            var cx = takeoffX + dx * step;
            var cz = takeoffZ + dz * step;
            if (!InInterior(chf, cx, cz))
                return false;

            var arcFootY = takeoffY + (int)MathF.Floor(EvaluateJumpHeight(step * cs / MoveSpeed) / ch);
            var bodyMinY = arcFootY + bodyBottomOffsetVoxels;
            var bodyMaxY = arcFootY + bodyVoxels;

            var cell = chf.cells[cz * chf.width + cx];
            if (cell.count == 0)
                continue;

            var clear = false;
            for (int i = cell.index, end = cell.index + cell.count; i < end; ++i)
            {
                var s = chf.spans[i];
                if (s.y <= bodyMinY && s.y + s.h >= bodyMaxY)
                {
                    clear = true;
                    break;
                }
            }
            if (!clear)
                return false;
        }
        return true;
    }

    private static bool TryFindLandingSpan(RcCompactHeightfield chf, int[] preAreas, int startX, int startZ, int startY, int startH, int dx, int dz, int maxStepCells, int minJumpVoxels, int maxJumpVoxels, int heightVoxels, int bodyVoxels, out int landX, out int landZ, out int landY, out int landIdx)
    {
        landX = landZ = landY = 0;
        landIdx = -1;
        var startCeiling = startY + startH;
        for (var step = 1; step <= maxStepCells; ++step)
        {
            var nx = startX + dx * step;
            var nz = startZ + dz * step;
            if (!InInterior(chf, nx, nz))
                return false;

            var cell = chf.cells[nz * chf.width + nx];
            var bestIdx = -1;
            for (int ni = cell.index, nEnd = cell.index + cell.count; ni < nEnd; ++ni)
            {
                if (preAreas[ni] == RcConstants.RC_NULL_AREA)
                    continue;
                var s = chf.spans[ni];
                var dy = s.y - startY;
                if (dy < minJumpVoxels || dy > maxJumpVoxels || s.h < heightVoxels || startCeiling < s.y + bodyVoxels)
                    continue;
                if (bestIdx < 0 || s.y < chf.spans[bestIdx].y)
                    bestIdx = ni;
            }
            if (bestIdx >= 0)
            {
                landX = nx;
                landZ = nz;
                landY = chf.spans[bestIdx].y;
                landIdx = bestIdx;
                return true;
            }
        }
        return false;
    }

    private static int Quantize(float value) => (int)MathF.Floor(value);
}
