using System.Collections.ObjectModel;
using System.Security.Cryptography;
using System.Text.Json;

namespace Rok.Persistence;

// Original scalar selections and the plain legacy hero baseline only. These
// projections are not governor totals or an admission check for advanced heroes.
public sealed class NativeScalarPowerCatalog
{
    public const string OriginalCatalogSha256="2b8c43ff7b85f372015c17de4967ccfd9be27cb761cd81596eaa255400f991aa";
    public const string OriginalExcelSha256="4a2976ebbb6e5329ba82bb9aeb019f7265185d516fcf04f35032125d7028ae59";
    private readonly Dictionary<(long Hero,long Star),NativeScalarPowerValue> _heroes=new();
    private readonly Dictionary<(long Schema,long Level),NativeScalarPowerValue> _levels=new();
    private readonly Dictionary<(long Skill,long Level),NativeScalarPowerValue> _skills=new();
    private readonly Dictionary<(long Schema,long Unit),NativeScalarPowerValue> _units=new();
    public ReadOnlyCollection<NativeScalarPowerCell> Cells {get;}

    public NativeScalarPowerCatalog(string path)
    {
        var bytes=File.ReadAllBytes(path);
        if(Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant()!=OriginalCatalogSha256)
            throw new InvalidDataException("Original scalar catalog bytes differ; overrides need a separate verified revision");
        using var doc=JsonDocument.Parse(bytes);var root=doc.RootElement;
        if(root.GetProperty("clientBuild").GetString()!="1.1.12.20" || root.GetProperty("sourceSha256").GetString()!=OriginalExcelSha256)
            throw new InvalidDataException("Wrong original power source");
        var tables=root.GetProperty("tables").EnumerateArray().ToDictionary(t=>t.GetProperty("name").GetString()!,StringComparer.Ordinal);
        if(tables.Count!=43 || tables.Values.Sum(t=>t.GetProperty("rows").GetArrayLength())!=32117)
            throw new InvalidDataException("Incomplete original power catalog");
        var cells=new List<NativeScalarPowerCell>();
        void Index(string name,string first,string second,string id,Dictionary<(long,long),NativeScalarPowerValue> target,int count)
        {
            var t=tables[name];var columns=t.GetProperty("columns").EnumerateArray().ToArray();
            var indices=columns.Select((c,i)=>(Name:c.GetProperty("name").GetString()!,Index:i)).ToDictionary(c=>c.Name,c=>c.Index,StringComparer.Ordinal);
            foreach(var field in new[]{first,second,id,"Power"})
                if(columns[indices[field]].GetProperty("type").GetString()!="int64")throw new InvalidDataException("Power key/value type differs");
            var rows=t.GetProperty("rows").EnumerateArray().ToArray();if(rows.Length!=count)throw new InvalidDataException("Original power row count differs");
            var grouped=new Dictionary<(long,long),List<NativeScalarPowerCell>>();
            for(var index=0;index<rows.Length;index++)
            {
                var r=rows[index];if(r.GetArrayLength()!=columns.Length)throw new InvalidDataException("Power row width differs");
                var key=(r[indices[first]].GetInt64(),r[indices[second]].GetInt64());var power=r[indices["Power"]].GetInt64();
                if(key.Item1<0 || key.Item2<0 || power<0)throw new InvalidDataException("Negative original scalar key/value");
                var cell=new NativeScalarPowerCell(name,index,r[indices[id]].GetInt64(),key.Item1,key.Item2,power);
                cells.Add(cell);if(!grouped.TryGetValue(key,out var bucket))grouped[key]=bucket=new();bucket.Add(cell);
            }
            foreach(var (key,bucket) in grouped)
            {
                if(bucket.Select(c=>c.Power).Distinct().Count()!=1)throw new InvalidDataException("Ambiguous scalar power for duplicate original selector");
                // Original hero/active-skill duplicate rows have the same scalar
                // Power. Keep every provenance row; do not choose other columns.
                target[key]=new(bucket[0].Power,Array.AsReadOnly(bucket.ToArray()));
            }
        }
        Index("hero_Hero","HeroID","Star","ID",_heroes,3293);
        Index("hero_HeroExp","Schema","Level","Level",_levels,120);
        Index("training_Training","Schema","Id","Id",_units,214);
        Index("skill_Skill","Class","Level","Id",_skills,2106);
        // HeroHandler.MergeConfig indexes passive skills by Id/Level after the
        // active Class/Level map. The pinned catalogs contain no cross-overlap.
        Index("skill_Passive","Id","Level","Id",_skills,4115);
        Cells=Array.AsReadOnly(cells.ToArray());
    }

    public NativeScalarPowerValue HeroDefaultStar(long heroId)
    {
        if(heroId<1)throw new ArgumentOutOfRangeException(nameof(heroId));
        return _heroes.TryGetValue((heroId,1),out var value)?value:throw new InvalidDataException("Unknown original hero default-star row");
    }
    public NativeScalarPowerValue HeroLevelCell(long schema,long level)
    {
        if(schema<0 || level<1)throw new ArgumentOutOfRangeException(nameof(level));
        return _levels.TryGetValue((schema,level),out var value)?value:throw new InvalidDataException("Unknown exact original hero-level cell");
    }
    public NativeScalarPowerValue LegacySkillCell(long skill,long level)
    {
        if(skill<1 || level<1)throw new ArgumentOutOfRangeException(nameof(skill));
        if(IsEditorSkill(skill))throw new NotSupportedException("Editor skill v2/v3 is not a legacy skill power row");
        // Missing levels use a pairs-based fallback in the original client.
        // Until that path is proven, reject rather than invent a selected row.
        return _skills.TryGetValue((skill,level),out var value)?value:throw new InvalidDataException("Unknown exact original legacy skill level");
    }
    public static bool IsEditorSkill(long skill)=>(skill is >=13000 and <=29999 or >=1300000 and <=2999999)
        || (skill is >=100000 and <=11999999 or >=10000000 and <=1199999999);

    public NativeLegacyHeroBaseline ProjectPlainLegacyHero(long heroId,long level,IEnumerable<NativeLegacySkillPowerInput> skills,long schema=0)
    {
        if(schema!=0)throw new NotSupportedException("Nonzero hero experience schema selection requires its original runtime gate");
        var basic=HeroDefaultStar(heroId);var experience=HeroLevelCell(schema,level);
        var slots=new HashSet<int>();var selected=new List<NativeLegacySkillPowerEntry>();long skillPower=0;
        foreach(var skill in skills.OrderBy(s=>s.Slot))
        {
            if(skill.Slot<1 || !slots.Add(skill.Slot))throw new InvalidDataException("Duplicate or invalid stored hero skill slot");
            var value=LegacySkillCell(skill.SkillId,skill.Level);skillPower=checked(skillPower+value.Power);
            selected.Add(new(skill.Slot,skill.SkillId,skill.Level,value));
        }
        return new(heroId,level,schema,basic.Power,experience.Power,skillPower,checked(basic.Power+experience.Power+skillPower),basic,experience,Array.AsReadOnly(selected.ToArray()));
    }

    public NativeUnitPowerProjection ProjectUnit(long schema,long unitId,long count)
    {
        if(schema<0 || unitId<1 || count<0)throw new ArgumentOutOfRangeException(nameof(count));
        var sourceSchema=schema;
        if(!_units.TryGetValue((schema,unitId),out var row))
        {
            sourceSchema=0;_units.TryGetValue((0,unitId),out row);
        }
        // Original GetUnitPower returns zero when GetUnitData returns nil.
        // Unknown units remain explicit and must not be admitted as game state.
        return new(schema,unitId,count,row is null?null:sourceSchema,row?.Power??0,checked((row?.Power??0)*count),row);
    }
}
public sealed record NativeScalarPowerCell(string Table,int RowIndex,long RowId,long FirstKey,long SecondKey,long Power);
public sealed record NativeScalarPowerValue(long Power,ReadOnlyCollection<NativeScalarPowerCell> SourceRows);
public sealed record NativeLegacySkillPowerInput(int Slot,long SkillId,long Level);
public sealed record NativeLegacySkillPowerEntry(int Slot,long SkillId,long Level,NativeScalarPowerValue Value);
public sealed record NativeLegacyHeroBaseline(long HeroId,long Level,long Schema,long BasePower,long LevelPower,long SkillPower,long BaselinePower,
    NativeScalarPowerValue BaseSource,NativeScalarPowerValue LevelSource,ReadOnlyCollection<NativeLegacySkillPowerEntry> Skills);
public sealed record NativeUnitPowerProjection(long RequestedSchema,long UnitId,long Count,long? SourceSchema,long PowerPerUnit,long Power,NativeScalarPowerValue? Source);
