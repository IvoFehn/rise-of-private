using System.Collections.ObjectModel;
using System.Security.Cryptography;
using System.Text.Json;

namespace Rok.GameRules;

// Pure projections of original catalog selectors and original UI predictors.
// Inventory mutation, XP grants, talent awards and event delivery are separate
// operations; these projections do not constitute gameplay admission.
public sealed class NativeHeroExperienceRules
{
    public const string OriginalCatalogSha256="0003eca054f495394c7da3df8716322fc05ce71150c622bfe8dc53ebd8fb588e";
    public const string OriginalExcelSha256="4a2976ebbb6e5329ba82bb9aeb019f7265185d516fcf04f35032125d7028ae59";
    private readonly Dictionary<long,int> _rarity=new();
    private readonly Dictionary<(long Schema,int Level),NativeHeroExperienceLevel> _levels=new();
    private readonly Dictionary<int,NativeHeroStarCap> _stars=new();
    private readonly Dictionary<(long Schema,int Level),NativeTownCommanderCap> _towns=new();
    private readonly Dictionary<int,NativeExperienceItem> _items=new();
    public ReadOnlyCollection<NativeHeroExperienceLevel> SourceLevels {get;}
    public ReadOnlyCollection<NativeExperienceItem> Items {get;}

    public NativeHeroExperienceRules(string path)
    {
        var bytes=File.ReadAllBytes(path);
        if(Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant()!=OriginalCatalogSha256)
            throw new InvalidDataException("Original experience catalog differs; overrides require a separately verified revision");
        using var json=JsonDocument.Parse(bytes);var root=json.RootElement;
        if(root.GetProperty("clientBuild").GetString()!="1.1.12.20" || root.GetProperty("sourceSha256").GetString()!=OriginalExcelSha256)
            throw new InvalidDataException("Wrong original experience source");
        var tables=root.GetProperty("tables").EnumerateArray().ToDictionary(t=>t.GetProperty("name").GetString()!,StringComparer.Ordinal);
        if(tables.Count!=5 || tables.Values.Sum(t=>t.GetProperty("rows").GetArrayLength())!=12326)throw new InvalidDataException("Incomplete original experience catalog");
        List<Dictionary<string,JsonElement>> Rows(string name,int count)
        {
            var table=tables[name];var columns=table.GetProperty("columns").EnumerateArray().Select(c=>c.GetProperty("name").GetString()!).ToArray();
            var values=table.GetProperty("rows").EnumerateArray().ToArray();
            if(values.Length!=count || columns.Distinct(StringComparer.Ordinal).Count()!=columns.Length)throw new InvalidDataException("Original table shape differs");
            return values.Select(row=>
            {
                if(row.GetArrayLength()!=columns.Length)throw new InvalidDataException("Original row width differs");
                return columns.Select((name,i)=>(name,Value:row[i])).ToDictionary(c=>c.name,c=>c.Value,StringComparer.Ordinal);
            }).ToList();
        }
        foreach(var row in Rows("hero_Hero",3293).Where(r=>r["Star"].GetInt32()==1))
        {
            var hero=row["HeroID"].GetInt64();var rare=row["Rare"].GetInt32();
            if(hero<=0 || rare is <1 or >5 || _rarity.TryGetValue(hero,out var previous) && previous!=rare)throw new InvalidDataException("Ambiguous original hero rarity");
            _rarity[hero]=rare;
        }
        foreach(var row in Rows("hero_HeroExp",120))
        {
            var exp=Enumerable.Range(1,5).Select(r=>row["Exp"+r].GetInt64()).ToArray();
            var value=new NativeHeroExperienceLevel(row["Schema"].GetInt64(),row["Level"].GetInt32(),Array.AsReadOnly(exp),row["Talent"].GetInt32());
            if(value.Level is <1 or >60 || value.Talent<0 || exp.Any(v=>v<0) || !_levels.TryAdd((value.Schema,value.Level),value))throw new InvalidDataException("Invalid original XP selector");
        }
        foreach(var row in Rows("hero_Star",6))
        {
            var value=new NativeHeroStarCap(row["Star"].GetInt32(),row["LevelLimit"].GetInt32(),row["Talent"].GetInt32());
            if(value.Star is <1 or >6 || value.LevelLimit is <1 or >60 || !_stars.TryAdd(value.Star,value))throw new InvalidDataException("Invalid original star selector");
        }
        foreach(var row in Rows("buildingfunction_towncenter",50))
        {
            var value=new NativeTownCommanderCap(row["Schema"].GetInt64(),row["Level"].GetInt32(),row["CommanderLevel"].GetInt32(),row["DeerHuntCommanderLevel"].GetInt32(),row["SLG2_CommanderLevel"].GetInt32());
            if(value.Level<1 || value.Normal<1 || !_towns.TryAdd((value.Schema,value.Level),value))throw new InvalidDataException("Invalid original town-center selector");
        }
        foreach(var row in Rows("items_items",8857).Where(r=>r["OpType"].GetInt32()==16))
        {
            var value=new NativeExperienceItem(row["ID"].GetInt32(),row["OpValue"].GetInt64());
            if(value.Id<=0 || value.Experience<=0 || !_items.TryAdd(value.Id,value))throw new InvalidDataException("Invalid original experience item");
        }
        if(_items.Count!=7 || _rarity.Count!=560 || !_levels.Keys.Select(k=>k.Schema).Distinct().Order().SequenceEqual(new long[]{0,30008}))throw new InvalidDataException("Original experience selection inventory differs");
        SourceLevels=Array.AsReadOnly(_levels.Values.OrderBy(r=>r.Schema).ThenBy(r=>r.Level).ToArray());
        Items=Array.AsReadOnly(_items.Values.OrderBy(r=>r.Id).ToArray());
    }

    private static void NormalSchema(long schema)
    {if(schema!=0)throw new NotSupportedException("Only original schema0 has its native selector gate; schema30008 remains a separate original variant");}
    public int Rarity(long hero)=>_rarity.TryGetValue(hero,out var rare)?rare:throw new InvalidDataException("Unknown original hero default-star selector");
    public NativeHeroExperienceLevel Level(int level,long schema=0)
    {
        NormalSchema(schema);return _levels.TryGetValue((schema,level),out var value)?value:throw new ArgumentOutOfRangeException(nameof(level));
    }
    public long RequiredExperience(long hero,int targetLevel,long schema=0)=>Level(targetLevel,schema).ExperienceByRarity[Rarity(hero)-1];
    // These two out-of-range results are observed diagnostic behavior, never
    // accepted character levels. The runtime has a terminal61 sentinel.
    public long DiagnosticRequiredExperience(long hero,int targetLevel,long schema=0)
    {
        NormalSchema(schema);_=Rarity(hero);
        return targetLevel switch {0=>1,61=>0,_=>RequiredExperience(hero,targetLevel,schema)};
    }
    public NativeHeroStarCap Star(int star)=>_stars.TryGetValue(star,out var value)?value:throw new ArgumentOutOfRangeException(nameof(star));
    public NativeTownCommanderCap Town(int level,long schema=0)
    {
        NormalSchema(schema);return _towns.TryGetValue((schema,level),out var value)?value:throw new ArgumentOutOfRangeException(nameof(level));
    }
    public NativeExperienceItem Item(int id)=>_items.TryGetValue(id,out var value)?value:throw new InvalidDataException("Item is not an original experience item");
    public int NormalLevelLimit(int star,int townLevel,bool originalLevelLockEnabled,long schema=0)
    {
        NormalSchema(schema);return originalLevelLockEnabled?Math.Min(Star(star).LevelLimit,Town(townLevel,schema).Normal):Star(star).LevelLimit;
    }
    public NativeHeroExperiencePreview Preview(long hero,int level,long levelExp,int star,int townLevel,bool originalLevelLockEnabled,long itemExperience,long schema=0)
    {
        NormalSchema(schema);var starLimit=Star(star).LevelLimit;var limit=NormalLevelLimit(star,townLevel,originalLevelLockEnabled,schema);
        if(level<1 || level>starLimit || levelExp<0 || itemExperience<=0)throw new ArgumentOutOfRangeException(nameof(level));
        var next=level<60?RequiredExperience(hero,level+1,schema):0;
        if(level<starLimit && levelExp>=next)throw new InvalidDataException("Stored experience already crosses the next original level");
        long remaining=0;
        for(var target=level+1;target<=limit;target++)remaining=checked(remaining+RequiredExperience(hero,target,schema));
        remaining=checked(remaining-levelExp);
        // Original GetMultipleCount uses the star cap directly, while original
        // GetLevelLimit/NeedWarningPop also apply the dynamic town lock.
        long suggested=0;
        if(level<starLimit)
        {
            var toNext=checked(next-levelExp);
            suggested=Math.Max(1,level+1==starLimit?toNext/itemExperience:toNext/itemExperience+(toNext%itemExperience==0?0:1));
        }
        var overflow=checked(itemExperience-remaining);
        return new(next,suggested,limit,remaining,overflow,overflow>=500);
    }
}

public sealed record NativeHeroExperienceLevel(long Schema,int Level,ReadOnlyCollection<long> ExperienceByRarity,int Talent);
public sealed record NativeHeroStarCap(int Star,int LevelLimit,int Talent);
public sealed record NativeTownCommanderCap(long Schema,int Level,int Normal,int DeerHunter,int Slg2);
public sealed record NativeExperienceItem(int Id,long Experience);
public sealed record NativeHeroExperiencePreview(long NextLevelExperience,long SuggestedItemCount,int LevelLimit,long RemainingToCap,long OverflowExperience,bool OverflowWarning);
