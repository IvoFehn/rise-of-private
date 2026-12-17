using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

// Delivery-time repair of stored battle report bodies (mail Type "Battle"). Reports written before
// fix/fort-rally-report (fort/rally reports) and before 0d5666f (barbarian reports) carry the enemy
// commander as a hero_Hero row ID (pve_troops_EnemyTroops.Hero1ID, e.g. 10021). BattleReport.ls
// InitBattleDatas (source lines 631-638) resolves HeroHandler.GetHeroConfig(CIdt.HId, max(HSt,1)) and
// indexes the result: an unknown pair force-exits the client when the mail is opened. Every commander
// pair (SelfChar and Attacks.*.CIdt, main and assist) that is not a hero_Hero (HeroID, Star) is mapped:
// a row ID to its HeroID/Star, a known HeroID with an unknown star to its lowest star, anything else
// to 0 ("no commander", lines 635/644). Empty presence-sensitive lists of an NPC attack (rob, damage and
// extra loot) are removed. The stored row is never changed; a body that needs nothing is returned as is.
public sealed class LocalBattleReportRepair(IReadOnlySet<(int HeroId,int Star)> configs,IReadOnlyDictionary<int,(int HeroId,int Star)> rows)
{
    private static readonly string[] NpcEmptyLists=["SelfRobRess","OppsitRobRess","NpcDamageLoot","ExtraLoot","NpcKillLoot"];

    public static LocalBattleReportRepair From(LocalCombatRules rules)=>new(rules.HeroConfigs,rules.HeroRows);

    public byte[] Repair(string type,byte[] body)
    {
        if(type!="Battle" || body.Length==0 || body[0]!=(byte)'{')return body;
        JsonObject? root;
        try{root=JsonNode.Parse(body) as JsonObject;}
        catch(JsonException){return body;}
        if(root is null)return body;
        var changed=false;
        if(root["SelfChar"] is JsonObject self)changed|=Fix(self,"HId","HSt")|Fix(self,"HId2","HSt2");
        if(root["Attacks"] is JsonObject attacks)
            foreach(var (_,node) in attacks)
            {
                if(node is not JsonObject attack || attack["CIdt"] is not JsonObject id)continue;
                changed|=Fix(id,"HId","HSt")|Fix(id,"HId2","HSt2");
                if(!Long(id["PId"],out var player) || player!=LocalCombatRules.NpcPlayer)continue;
                foreach(var key in NpcEmptyLists)
                    if(attack[key] is JsonArray {Count:0}){attack.Remove(key);changed=true;}
            }
        return changed?Encoding.UTF8.GetBytes(root.ToJsonString()):body;
    }

    public bool Resolves(int heroId,int star)=>heroId<=0 || configs.Contains((heroId,Math.Max(1,star)));

    private bool Fix(JsonObject o,string idKey,string starKey)
    {
        if(!Int(o[idKey],out var id) || id<=0)return false;
        var star=Int(o[starKey],out var s)?Math.Max(1,s):1;
        if(configs.Contains((id,star)))return false;
        if(rows.TryGetValue(id,out var row)){o[idKey]=row.HeroId;o[starKey]=row.Star;return true;}
        var stars=configs.Where(c=>c.HeroId==id).Select(c=>c.Star).ToArray();
        if(stars.Length>0){o[starKey]=stars.Min();return true;}
        o[idKey]=0;return true;
    }
    private static bool Long(JsonNode? n,out long value)
    {
        value=0;
        if(n is not JsonValue v)return false;
        if(v.TryGetValue<long>(out value))return true;
        if(v.TryGetValue<int>(out var i)){value=i;return true;}
        if(v.TryGetValue<double>(out var d) && Math.Abs(d)<9e15){value=(long)d;return true;}
        return false;
    }
    private static bool Int(JsonNode? n,out int value)
    {
        var ok=Long(n,out var v);value=ok && v is >=int.MinValue and <=int.MaxValue?(int)v:0;return ok && value==v;
    }
}
