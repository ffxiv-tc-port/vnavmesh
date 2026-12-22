// Copyright (c) 2026 AtmoOmen (Navex). BSD-3-Clause，全文見 THIRD-PARTY-NOTICES。
// 改寫自 AtmoOmen/Navex@9ecb712 的 NavigationMoveExecutor.cs（IsGroundStepReached／Is3DStepReached 的「越過終點」分支）。
// 修改：另加轉角角度上限（下一段轉向超過 MaxTurnDegrees 不套用）；只留這一個分支，距離判定仍用 FollowPath 原本的。
using System;
using System.Numerics;

namespace Navmesh.Movement;

// 契約：純函式、不配置；呼叫端負責「不是終點、前一點與這一點都是一般地形、不在讓位中」這些路徑層級的守門。
public static class WaypointPassGate
{
    public const float GroundCaptureRadius = 1.2f;
    public const float GroundMaxDeltaY = 1.5f;
    public const float AirCaptureRadius = 2.5f;
    public const float MaxTurnDegrees = 60;
    private const float MinSegmentLengthSq = 0.01f;
    private static readonly float MaxTurnCosSq = MathF.Cos(MaxTurnDegrees * MathF.PI / 180) * MathF.Cos(MaxTurnDegrees * MathF.PI / 180);

    /// <summary>
    /// 角色已越過 start→end 這段的終點（投影在 end 之後）、離 end 在擷取半徑內，且 end→next 的轉向不超過 <see cref="MaxTurnDegrees"/>。
    /// <paramref name="flatten"/>＝地面路徑：只比 XZ，另要求和 end 的高度差不超過 <see cref="GroundMaxDeltaY"/>。
    /// </summary>
    public static bool Passed(Vector3 start, Vector3 end, Vector3 next, Vector3 pos, bool flatten)
    {
        if (flatten)
        {
            if (MathF.Abs(end.Y - pos.Y) > GroundMaxDeltaY)
                return false;
            start.Y = end.Y = next.Y = pos.Y = 0;
        }

        var seg = end - start;
        var segLenSq = seg.LengthSquared();
        if (segLenSq <= MinSegmentLengthSq || Vector3.Dot(pos - end, seg) < 0)
            return false;

        var radius = flatten ? GroundCaptureRadius : AirCaptureRadius;
        if (Vector3.DistanceSquared(pos, end) > radius * radius)
            return false;

        var nextSeg = next - end;
        var nextLenSq = nextSeg.LengthSquared();
        if (nextLenSq <= MinSegmentLengthSq)
            return false;
        var turnDot = Vector3.Dot(seg, nextSeg);
        return turnDot > 0 && turnDot * turnDot >= MaxTurnCosSq * segLenSq * nextLenSq;
    }
}
