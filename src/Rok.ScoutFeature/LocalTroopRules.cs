using System.Text.Json;
using Rok.ProtocolInputs;

namespace Rok.TrainingV105;

// Original terms of one trainable unit (training_Training, schema 0).
public sealed record LocalUnitTerms(int UnitId,int Type,int Tier,long Food,long Wood,long Stone,long Gold,long Seconds,long Power,
    int BuildingType,int BuildingLevel,int TechType,int TechLevel);

// Terms frozen into every local job; a later rule edit never changes a running job.
// FromUnitId is set for a promotion (ApiPromoteBeginReq 310); costs are per unit.
public sealed record LocalTroopTerms(string Revision,int UnitId,int? FromUnitId,int BuildingType,int BuildingLevel,int Capacity,
    int TechType,int TechLevel,long FoodPerUnit,long WoodPerUnit,long StonePerUnit,long GoldPerUnit,long SecondsPerUnit);

// Own rule local-troops-v1 (docs/local-rules/troops.md). Values come from the
// pinned original catalogue; only the admission scope is our decision:
// the 20 ordinary units (4 types x T1-T5) of the configured civilization,
// with civilization_CivUnits replacing the generic T4/T5 unit of that type.
public sealed class LocalTroopRules
{
    public const string Prefix="local-troops-";
    public string Revision { get; }
    public int Civilization { get; }
    public bool Promotion { get; }
    public IReadOnlyDictionary<int,LocalUnitTerms> Units { get; }
    private readonly IReadOnlyDictionary<(int Type,int Level),int> _capacity;
    // Characters created by new-character-v1 store their own civilization;
    // their unit set is derived from the same pinned input on first use.
    private VerifiedNativeRuleInput? _input;private LocalTroopSettings? _settings;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<int,LocalTroopRules> _byCivilization=new();
    public LocalTroopRules For(int civilization)=>civilization==Civilization || _input is null || _settings is null || civilization is <1 or >15?this:
        _byCivilization.GetOrAdd(civilization,c=>FromOriginal(_input,_settings with{Civilization=c}));

    private LocalTroopRules(string revision,int civilization,bool promotion,Dictionary<int,LocalUnitTerms> units,Dictionary<(int,int),int> capacity)
    {Revision=revision;Civilization=civilization;Promotion=promotion;Units=units;_capacity=capacity;}

    public static LocalTroopRules FromOriginal(VerifiedNativeRuleInput input,LocalTroopSettings settings)
    {
        if(input.CatalogSha256!=VerifiedNativeRuleInput.OriginalCatalogSha256)throw new InvalidDataException("Pinned original catalogue required");
        if(!settings.Revision.StartsWith(Prefix,StringComparison.Ordinal))throw new InvalidDataException("Local troop revision required");
        var civ=input.Table("civilization_CivUnits").Where(r=>r["CivID"].GetInt32()==settings.Civilization)
            .Select(r=>(From:r["OriginalUnits"].GetInt32(),To:r["TargetUnits"].GetInt32())).ToArray();
        var replaced=civ.Select(c=>c.From).ToHashSet();var special=civ.Select(c=>c.To).ToHashSet();
        var units=new Dictionary<int,LocalUnitTerms>();
        foreach(var row in input.Table("training_Training",schemaZero:true))
        {
            var id=row["Id"].GetInt32();
            if(!(id is >=1 and <=20 && !replaced.Contains(id)) && !special.Contains(id))continue;
            long n(string key)=>row[key].GetInt64();
            var seconds=row["Time"].GetDouble();
            var type=(int)n("Type");var tier=(int)n("Tier");
            if(type is <1 or >4 || tier is <1 or >5 || n("BuildingType")!=type+8 || n("BuildingLevel")<1 ||
               !double.IsFinite(seconds) || seconds!=Math.Truncate(seconds) || seconds<1 || seconds>2_592_000 ||
               new[]{"Food","Wood","Stone","Coin"}.Any(k=>n(k)<0) || n("Power")<1 || n("TechType")<0 || n("TechLevel")<0 ||
               (n("TechType")==0)!=(n("TechLevel")==0) || (tier==1)!=(n("TechType")==0))
                throw new InvalidDataException("Unexpected original training row "+id);
            units.Add(id,new(id,type,tier,n("Food"),n("Wood"),n("Stone"),n("Coin"),(long)seconds,n("Power"),
                (int)n("BuildingType"),(int)n("BuildingLevel"),(int)n("TechType"),(int)n("TechLevel")));
        }
        // Exactly one unit per type and tier for the chosen civilization.
        if(units.Count!=20 || units.Values.Select(u=>(u.Type,u.Tier)).Distinct().Count()!=20)
            throw new InvalidDataException("Original training rows do not form one T1-T5 set per type");
        var capacity=new Dictionary<(int,int),int>();
        foreach(var row in input.Table("trainingbuilding_Training",schemaZero:true))
        {
            var type=row["Type"].GetInt32();var level=row["Level"].GetInt32();var limit=row["TrainLimit"].GetInt32();
            if(type is <9 or >12 || row["TrainType"].GetInt32()!=type-8 || level<1 || limit<1)
                throw new InvalidDataException("Unexpected original training capacity row");
            capacity.Add((type,level),limit);
        }
        // Existing accepted T1 base rows must stay identical.
        if(units[1] is not {Food:50,Wood:50,Stone:0,Gold:0,Seconds:15,Power:1,BuildingType:9} || capacity[(9,1)]!=20 || capacity[(9,2)]!=50)
            throw new InvalidDataException("Original T1 infantry base terms differ");
        return new(settings.Revision,settings.Civilization,settings.Promotion,units,capacity){_input=input,_settings=settings};
    }

    public int? Capacity(int buildingType,int level)=>_capacity.TryGetValue((buildingType,level),out var limit)?limit:null;

    // Own promotion rule: cost per unit = max(0, target - source) per resource,
    // time per unit = target time - source time; same type, higher tier only.
    public LocalTroopTerms? PromotionTerms(int fromUnit,int toUnit,int buildingLevel,int capacity)
    {
        if(!Promotion || !Units.TryGetValue(fromUnit,out var source) || !Units.TryGetValue(toUnit,out var target) ||
           source.Type!=target.Type || source.Tier>=target.Tier || target.Seconds-source.Seconds<1)return null;
        return new(Revision,toUnit,fromUnit,target.BuildingType,buildingLevel,capacity,target.TechType,target.TechLevel,
            Math.Max(0,target.Food-source.Food),Math.Max(0,target.Wood-source.Wood),Math.Max(0,target.Stone-source.Stone),
            Math.Max(0,target.Gold-source.Gold),target.Seconds-source.Seconds);
    }

    public LocalTroopTerms TrainingTerms(LocalUnitTerms unit,int buildingLevel,int capacity)
        =>new(Revision,unit.UnitId,null,unit.BuildingType,buildingLevel,capacity,unit.TechType,unit.TechLevel,
            unit.Food,unit.Wood,unit.Stone,unit.Gold,unit.Seconds);

    public static int? FromUnit(TrainingJob job)
    {
        if(!job.RuleRevision.StartsWith(Prefix,StringComparison.Ordinal))return null;
        using var doc=JsonDocument.Parse(job.RuleJson);
        return doc.RootElement.TryGetProperty("FromUnitId",out var from) && from.ValueKind==JsonValueKind.Number?from.GetInt32():null;
    }
}
