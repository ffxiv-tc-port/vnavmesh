using System.Collections.Generic;

namespace Navmesh.Customizations;

// 座標取自 AtmoOmen/Navex@9ecb712（Copyright (c) 2026 AtmoOmen (Navex).，BSD-3-Clause，全文見 repo 根 THIRD-PARTY-NOTICES.md）。
// 一王、二王後的上下傳送：我方網格上每一段的兩端都分屬互不相通的區塊。
// Navex 另有兩王後門檻的雙向連結與移除門口碰撞，我方網格上兩端本來就直線走得到，不收。
[CustomizationTerritory(1292)]
internal class Z1292TheMesoTerminal : NavmeshCustomization
{
    public override int Version => 1;

    public override void CustomizeMesh(Navmesh mesh, List<uint> festivalLayers)
    {
        // 一王後傳送：上、下
        LinkPoints(mesh, new(265.03302f, -581.89984f, -45.60021f), new(255.37949f, -498.9004f, -49.545013f));
        LinkPoints(mesh, new(251.81793f, -498.9004f, -45.98494f), new(261.6262f, -581.89984f, -41.988052f));
        // 二王後傳送：上、下
        LinkPoints(mesh, new(-71.39022f, -483.9f, -149.2653f), new(-156.8487f, -398.9f, 113.30165f));
        LinkPoints(mesh, new(-152.33615f, -398.9f, 115.94488f), new(-68.12604f, -483.9f, -145.6464f));
    }
}
