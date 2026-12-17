using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Rok.Persistence;

// Full original table data, not a claim that every row is executable or that
// server-only queue/discount rules have been recovered. Explicit ID/schema
// identity prevents silently substituting one season's row for another.
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record NativeBuildingRuleSet(string Verification,string SourceTable,string SourceSha256,
    string OriginalRowsSha256,string Scope,NativeBuildingRuleRow[] Rows,NativeBuildingOverride[] Overrides)
{
    public const string OriginalTableSha256="4a2976ebbb6e5329ba82bb9aeb019f7265185d516fcf04f35032125d7028ae59";
    public const string OriginalRowsHash="afc11216d9239c7506ee226fc31bd206f658d0695e4c1f524b9dcdbf17dec313";
    public const string OriginalScope="All original table values; gameplay and executable variants require individual native gates.";
    private static readonly HashSet<string> NumberColumns=new("ID Gem Type Wood Food Coin ShowBuildingName NeedBagItem Stone Model Level Amber Power Width Class PreType3 ItemCnt1 BuildingTime Enable Schema PreLevel3 TimeLimit ItemType1 PreType2 Crystal PreType1 Length LostLand PreLevel1 PreLevel2 SubClass CanRemove".Split(' '),StringComparer.Ordinal);
    private static readonly HashSet<string> StringColumns=new(new[]{"LC_D","LC_T","LC_I","ZoneX"},StringComparer.Ordinal);
    private static readonly HashSet<string> MutableColumns=new("Food Wood Stone Coin Crystal Amber Gem BuildingTime PreType1 PreLevel1 PreType2 PreLevel2 PreType3 PreLevel3 ItemType1 ItemCnt1".Split(' '),StringComparer.Ordinal);
    private static readonly string[] CostColumns={"Food","Wood","Stone","Coin","Crystal","Amber","Gem"};
    private static readonly string[] BooleanColumns={"Enable","NeedBagItem","TimeLimit","LostLand","CanRemove","ShowBuildingName"};

    public void Validate()
    {
        if(Verification!="original-table-data" || SourceTable!="building_Building" ||
            SourceSha256!=OriginalTableSha256 || OriginalRowsSha256!=OriginalRowsHash ||
            Scope!=OriginalScope || Rows is null || Rows.Length!=3511 || Overrides is null)
            throw new InvalidDataException("Unsupported original building source/provenance");
        var byId=new Dictionary<(long,long),NativeBuildingRuleRow>();
        var identities=new HashSet<(long,long,long)>();
        for(var i=0;i<Rows.Length;i++)
        {
            var row=Rows[i];
            if(row is null || row.RowIndex!=i || row.Numbers is null || row.Strings is null ||
                !NumberColumns.SetEquals(row.Numbers.Keys) || !StringColumns.SetEquals(row.Strings.Keys) ||
                row.Strings.Values.Any(v=>v is null || v.Any(c=>c>127)))
                throw new InvalidDataException("Original building shape/order differs");
            CheckValues(row);
            var n=row.Numbers;
            if(n["ID"]<1 || n["Type"]<1 || n["Schema"]<0 || n["Level"]<1 ||
                !byId.TryAdd((n["ID"],n["Schema"]),row) || !identities.Add((n["Schema"],n["Type"],n["Level"])))
                throw new InvalidDataException("Ambiguous building identity");
        }
        var raw=JsonSerializer.Serialize(CanonicalCopy().Rows,NativeBasisRules.JsonOptions);
        var hash=Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw))).ToLowerInvariant();
        if(hash!=OriginalRowsHash)
            throw new InvalidDataException("Original building defaults changed; use explicit overrides");
        var effective=byId.ToDictionary(p=>p.Key,p=>p.Value.Copy());
        var seen=new HashSet<(long,long,string)>();
        foreach(var change in Overrides)
        {
            if(change is null || change.Column is null || !MutableColumns.Contains(change.Column) || change.Value<0 ||
                !byId.TryGetValue((change.Id,change.Schema),out var original) ||
                original.Numbers[change.Column]==change.Value || !seen.Add((change.Id,change.Schema,change.Column)))
                throw new InvalidDataException("Invalid, duplicate or no-op building override");
            effective[(change.Id,change.Schema)].Numbers[change.Column]=change.Value;
        }
        foreach(var row in effective.Values)CheckValues(row);
    }
    public NativeBuildingRuleSet CanonicalCopy()=>this with{Rows=Rows.Select(r=>new NativeBuildingRuleRow(r.RowIndex,
        new Dictionary<string,long>(r.Numbers.OrderBy(p=>p.Key,StringComparer.Ordinal),StringComparer.Ordinal),
        new Dictionary<string,string>(r.Strings.OrderBy(p=>p.Key,StringComparer.Ordinal),StringComparer.Ordinal))).ToArray()};
    private static void CheckValues(NativeBuildingRuleRow row)
    {
        var n=row.Numbers;
        if(CostColumns.Any(c=>n[c]<0) || n["BuildingTime"]<0 || n["BuildingTime"]>long.MaxValue/1000 ||
            BooleanColumns.Any(c=>n[c] is not (0 or 1)))
            throw new InvalidDataException("Invalid costs, flags or duration");
        for(var i=1;i<=3;i++)
            if(n["PreType"+i]<0 || n["PreLevel"+i]<0 || (n["PreType"+i]==0)!=(n["PreLevel"+i]==0))
                throw new InvalidDataException("Invalid prerequisite type/level pair");
        if(n["ItemType1"]<0 || n["ItemCnt1"]<0 || (n["ItemType1"]==0)!=(n["ItemCnt1"]==0))
            throw new InvalidDataException("Invalid item type/count pair");
    }
    public NativeBuildingRuleRow Resolve(long schema,long type,long level)
    {
        Validate();
        var original=Rows.SingleOrDefault(r=>r.Numbers["Schema"]==schema && r.Numbers["Type"]==type && r.Numbers["Level"]==level)
            ??throw new InvalidDataException("Exact building schema/type/level is absent; no inferred fallback");
        var row=original.Copy();
        foreach(var change in Overrides.Where(c=>c.Id==row.Numbers["ID"] && c.Schema==schema))
            row.Numbers[change.Column]=change.Value;
        return row;
    }
}
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record NativeBuildingOverride(long Id,long Schema,string Column,long Value);
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record NativeBuildingRuleRow(int RowIndex,Dictionary<string,long> Numbers,Dictionary<string,string> Strings)
{
    public NativeBuildingRuleRow Copy()=>new(RowIndex,new(Numbers,StringComparer.Ordinal),new(Strings,StringComparer.Ordinal));
    [JsonIgnore] public long DurationMilliseconds=>checked(Numbers["BuildingTime"]*1000);
    [JsonIgnore] public BuildingResourceCosts Costs=>new(Numbers["Food"],Numbers["Wood"],Numbers["Stone"],
        Numbers["Coin"],Numbers["Crystal"],Numbers["Amber"],Numbers["Gem"]);
    [JsonIgnore] public BuildingPrerequisite[] Prerequisites=>Enumerable.Range(1,3)
        .Where(i=>Numbers["PreType"+i]!=0).Select(i=>new BuildingPrerequisite(i,Numbers["PreType"+i],Numbers["PreLevel"+i])).ToArray();
}
public sealed record BuildingResourceCosts(long Food,long Wood,long Stone,long Coin,long Crystal,long Amber,long Gem);
public sealed record BuildingPrerequisite(int Slot,long Type,long Level);
