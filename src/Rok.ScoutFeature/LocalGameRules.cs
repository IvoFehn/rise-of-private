using System.Text.Json;
using Rok.ConstructionV231;

// Documented OWN server rules (docs/LOCAL_SERVER_RULES.md, "local-game-v1").
// Enabled only when ROK_LOCAL_GAME_RULES points to config/local-game-rules.json.
// Original table values stay authoritative; only the admission scope, queue and
// derived policies below are our own decisions and must be revisable later.
// Own troop rules (docs/local-rules/troops.md). Civilization must match the
// civilization the login frames announce (currently fixed 1 = Rome).
public sealed record LocalTroopSettings(string Revision,int Civilization,bool Promotion);

public sealed record LocalGameRules(string Revision,string Sha256,bool AllOrdinaryBuildings,LocalTroopSettings? Troops=null)
{
    // Optional own production rule (docs/local-rules/resource-production.md); absent = off.
    public LocalResourceProductionSettings? ResourceProduction { get; init; }

    private static readonly string[] SpecialCostFields=["LostLand","TimeLimit","Crystal","Amber","Gem","ItemType1","ItemCnt1","NeedBagItem"];
    // Optional own second-queue rule (docs/local-rules/build-queue.md); null keeps one queue.
    public LocalBuildQueue? BuildQueue { get; init; }
    // Own rule local-research-v1 (docs/local-rules/research.md); null when the
    // optional "research" section is absent or disabled.
    public LocalResearchRules? Research { get; init; }
    // Own rule local-sdk-services-v1 (docs/local-rules/sdk-services.md); null when off.
    public LocalSdkServiceRules? SdkServices { get; init; }
    // Own rule local-quests-v1 (docs/local-rules/quests.md); null when "quests" is absent or disabled.
    public LocalQuestSettings? Quests { get; init; }
    // Own rule local-alliance-v1 (docs/local-rules/alliance.md); null when absent or disabled.
    public LocalAllianceSettings? Alliance { get; init; }
    // Own rule local-lgim-v1 (docs/local-rules/lgim-chat.md); null when absent or disabled.
    public LocalLgimSettings? Lgim { get; init; }

    public static LocalGameRules? Current { get; } = Load(Environment.GetEnvironmentVariable("ROK_LOCAL_GAME_RULES"));
    // Own rule local-build-rejections-v1 (docs/local-rules/build-rejections.md):
    // optional buildings.clientBuildingSchema (0 = original schema-0 rows); null keeps 1.
    public int? ClientBuildingSchema { get; init; }
    // Own rule local-building-items-v1 (docs/local-rules/building-items.md): optional
    // buildings.admitItemCostRows also admits upgrade rows whose only special cost is the
    // original item (ItemType1/ItemCnt1). Absent or false keeps them refused.
    public bool AdmitItemCostRows { get; init; }
    // Own rule local-guard-tower-v1 (docs/local-rules/building-items.md, "Wachturm"): optional
    // buildings.provisionGuardTower gives every playable character its level-1 Watchtower at login.
    public bool ProvisionGuardTower { get; init; }

    public static LocalGameRules? Load(string? path)
    {
        if(string.IsNullOrWhiteSpace(path))return null;
        var bytes=File.ReadAllBytes(path);using var doc=JsonDocument.Parse(bytes);var root=doc.RootElement;
        if(root.GetProperty("clientBuild").GetString()!="1.1.12.20")throw new InvalidDataException("Local game rules require client 1.1.12.20");
        var revision=root.GetProperty("revision").GetString()??throw new InvalidDataException("Local game rule revision required");
        if(!revision.StartsWith("local-game-",StringComparison.Ordinal))throw new InvalidDataException("Local game rule revision must start with local-game-");
        var buildings=root.GetProperty("buildings");
        LocalResourceProductionSettings? production=null;
        if(root.TryGetProperty("resourceProduction",out var p) && p.GetProperty("enabled").GetBoolean())
            production=new(p.GetProperty("revision").GetString()??throw new InvalidDataException("Production revision required"),
                p.GetProperty("produceWhileUpgrading").GetBoolean(),
                // local-resource-production-v2: optional, absent = no bonuses (v1 behaviour).
                p.TryGetProperty("applyBuffs",out var applyBuffs) && applyBuffs.GetBoolean());
        return new(revision,ConstructionRules.Hash(bytes),buildings.GetProperty("admitAllOrdinaryRows").GetBoolean(),LoadTroops(root))
            {ResourceProduction=production,BuildQueue=LocalBuildQueue.Parse(root),Research=LocalResearchRules.Load(root),
             Commanders=root.TryGetProperty("commanders",out var commanders)?LocalCommanderSettings.Parse(commanders):null,
             SdkServices=LocalSdkServiceRules.Load(root),Quests=LocalQuestSettings.Load(root),Alliance=LocalAllianceSettings.Load(root),
             Hospital=LocalHospitalSettings.Parse(root),
             Equipment=root.TryGetProperty("equipment",out var equipment)?LocalEquipmentSettings.Parse(equipment):null,
             ClientBuildingSchema=buildings.TryGetProperty("clientBuildingSchema",out var schema)
                 ?schema.GetInt32() is 0 or 1?schema.GetInt32():throw new InvalidDataException("buildings.clientBuildingSchema must be 0 or 1"):null,
             AdmitItemCostRows=buildings.TryGetProperty("admitItemCostRows",out var itemRows) && itemRows.GetBoolean(),
             ProvisionGuardTower=buildings.TryGetProperty("provisionGuardTower",out var tower) && tower.GetBoolean(),
             Formation=LocalFormationSettings.Load(root),
             Lgim=LocalLgimSettings.Load(root)};
    }

    // Optional section; absent or admitAllOrdinaryUnits=false keeps the old T1 paths only.
    private static LocalTroopSettings? LoadTroops(JsonElement root)
    {
        if(!root.TryGetProperty("troops",out var troops) || !troops.GetProperty("admitAllOrdinaryUnits").GetBoolean())return null;
        var revision=troops.GetProperty("revision").GetString()??"";
        if(!revision.StartsWith("local-troops-",StringComparison.Ordinal))throw new InvalidDataException("Local troop rule revision must start with local-troops-");
        var civilization=troops.GetProperty("civilization").GetInt32();
        if(civilization is <1 or >15)throw new InvalidDataException("Local troop civilization out of range");
        return new(revision,civilization,troops.GetProperty("promotion").GetBoolean());
    }

    // Optional own rule local-commanders-v1 (docs/local-rules/commanders.md).
    public LocalCommanderSettings? Commanders {get;init;}
    // Optional own rule local-hospital-v1 (docs/local-rules/hospital.md).
    public LocalHospitalSettings? Hospital {get;init;}
    // Optional own rule local-equipment-v1 (docs/local-rules/equipment.md); needs commanders.
    public LocalEquipmentSettings? Equipment {get;init;}
    // Optional own rule local-formation-v1 (docs/local-rules/formation.md); needs commanders.
    public LocalFormationSettings? Formation {get;init;}

    // An ordinary row has only resource/time costs: no item, gem, crystal or
    // Lost Kingdom requirement. Those variants need their own documented rules.
    public static bool IsOrdinary(Dictionary<string,JsonElement> row)=>
        row["Schema"].GetInt64()==0 && row["Enable"].GetInt64()==1 && row["BuildingTime"].GetInt64()>=1 &&
        SpecialCostFields.All(k=>row[k].GetInt64()==0);

    // local-building-items-v1: an upgrade row (Level 2+) whose only special cost is one
    // original item (ItemType1 x ItemCnt1); no Lost Kingdom, crystal, amber, gem or time limit.
    public static bool IsItemCostUpgrade(Dictionary<string,JsonElement> row)=>
        row["Schema"].GetInt64()==0 && row["Enable"].GetInt64()==1 && row["BuildingTime"].GetInt64()>=1 && row["Level"].GetInt64()>=2 &&
        row["ItemType1"].GetInt64()>0 && row["ItemCnt1"].GetInt64()>0 &&
        SpecialCostFields.Where(k=>k is not ("ItemType1" or "ItemCnt1")).All(k=>row[k].GetInt64()==0);

    // Original citysize_CitySize rows give the minimum Hall level of each age.
    public static Dictionary<int,int> CitySizes(IEnumerable<Dictionary<string,JsonElement>> rows)
    {
        var ages=rows.Select(r=>(Level:r["Level"].GetInt32(),Size:r["Size"].GetInt32())).OrderBy(r=>r.Level).ToArray();
        if(ages.Length==0 || ages[0].Level!=1)throw new InvalidDataException("Original city size table must start at Hall 1");
        var result=new Dictionary<int,int>();
        for(var hall=1;hall<=25;hall++)result[hall]=ages.Last(a=>a.Level<=hall).Size;
        return result;
    }
}

public sealed record LocalResourceProductionSettings(string Revision,bool ProduceWhileUpgrading,bool ApplyBuffs=false);
// Normal research (technique_technique) without the historical pinned
// nativeTechniqueResearch admission. The original client presents one research
// slot by default (TechniqueHandler.ProcessSlotCount); other values stay refused.
public sealed record LocalResearchRules(string Revision,int MaxActive,bool ApplyBuffs)
{
    public static LocalResearchRules? Load(JsonElement root)
    {
        if(!root.TryGetProperty("research",out var research) || !research.GetProperty("enabled").GetBoolean())return null;
        var revision=research.GetProperty("revision").GetString()??"";
        if(!System.Text.RegularExpressions.Regex.IsMatch(revision,"^local-research-v[0-9]{1,4}$"))
            throw new InvalidDataException("Local research revision must be local-research-v<n>");
        var maxActive=research.GetProperty("maxActive").GetInt32();
        if(maxActive!=1)throw new InvalidDataException("Only the original single research slot is presented to the client");
        return new(revision,maxActive,research.GetProperty("applyBuffs").GetBoolean());
    }
}
