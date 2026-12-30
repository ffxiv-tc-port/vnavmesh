using System.Collections.Generic;

namespace Navmesh.Customizations;

// The Aery(邪龍王座龍巢神殿):二王後倒下的柱子末端與對岸平台的網格不連通(落差約 1.5、水平約 3.5),
// 尋路會改走繞回低處的跳躍路線。單向連結只在柱子已倒下的網格上通過預檢;柱子還沒倒時端點吸附失敗、略過。
[CustomizationTerritory(1065)]
internal class Z1065TheAery : NavmeshCustomization
{
    public override int Version => 1;

    public override void CustomizeMesh(Navmesh mesh, List<uint> festivalLayers)
    {
        LinkPoints(mesh, new(-40.25f, 109.75f, -37.75f), new(-37.75f, 108.25f, -39.5f), Navmesh.AreaId.Shortcut);
    }
}
