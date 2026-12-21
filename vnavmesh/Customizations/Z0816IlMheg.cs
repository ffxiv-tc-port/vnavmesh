using System.Collections.Generic;

namespace Navmesh.Customizations;

// 座標取自 AtmoOmen/Navex@9ecb712（Copyright (c) 2026 AtmoOmen (Navex).，BSD-3-Clause，全文見 repo 根 THIRD-PARTY-NOTICES.md）。
// 我方網格上這兩點互相走不到；兩端分屬不同 tile，建置期加不進去，改在載入後接上。
// 走路過去，用 None（不打折、不壓低全區成本倍率）。
[CustomizationTerritory(816)]
internal class Z0816IlMheg : NavmeshCustomization
{
    public override int Version => 1;

    public override void CustomizeMesh(Navmesh mesh, List<uint> festivalLayers)
    {
        LinkPoints(mesh, new(503.8994f, 147.78073f, 51.210533f), new(520f, 147.2f, 36f), Navmesh.AreaId.None);
        LinkPoints(mesh, new(520f, 147.2f, 36f), new(503.8994f, 147.78073f, 51.210533f), Navmesh.AreaId.None);
    }
}
