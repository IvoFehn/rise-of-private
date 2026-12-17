using System.Text.Json;

namespace Rok.CityUpgradeV286;

// Own rules local-crystal-v1 / local-amber-v1 (docs/local-rules/endgame.md): upgrades of the Lost Kingdom season
// buildings (Crystal Mine 43, Crystal Research Center 44, Heliamber mines 47-49) from level 2 cost crystal
// (column Crystal) or Heliamber (column Amber) besides resources. Admitted while LocalLostLandResources admits
// the building for the character; the costs come from the season wallet in the same transaction and are captured
// in the job terms ("lostLandCost"), so completion does not depend on the season. No instant upgrade (the client
// hides it for 43/44/47-50, UIObjectUpgradeBuilding) and no crystal discount (buff 16011 has no server source).
public sealed partial class CityUpgradeStore
{
    private bool LostLandUpgrade(long character,int type,int toLevel)=>
        LocalLostLandResources.Admitted(character,type) && _rules.Original.Buildings.ContainsKey((type,toLevel));
    // Season rows may carry LostLand/Crystal/Amber; every other special field stays refused.
    private static bool LostLandUpgradeRefused(Dictionary<string,JsonElement> row)=>
        N(row,"Enable")!=1 || new[]{"TimeLimit","Gem","NeedBagItem","ItemType1","ItemCnt1"}.Any(k=>N(row,k)!=0);
}
