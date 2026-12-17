using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Rok.ProtocolInputs;

namespace Rok.Persistence;

// Declared original terms of the normal technique table (technique_technique,
// schema 0) plus one explicit local execution policy. The values are the
// physical original row values; what the original server does with them is not
// recovered by this type. Prerequisite interpretation, queue ownership,
// discounts, cancellation and completion delivery stay explicitly unknown and
// are named as local policy, never asserted as original rules.
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record NativeTechniqueRuleSet(string Verification,string SourceTable,string SourceDocumentRevision,
    string SourceCatalogSha256,long Schema,string Scope,NativeTechniqueExecutionPolicy Execution,
    NativeTechniqueRuleRow[] Rows)
{
    public const string OriginalTable="technique_technique";
    public const long OriginalSchema=0;
    public const int OriginalRowCount=410;
    // SHA-256 over the declared rows in a form both this type and
    // scripts/Prepare-NativeTechniqueRules.py compute identically. Editing any
    // declared value, duration, cost, power or prerequisite breaks this pin.
    public const string OriginalRowsSha256="17639185bd07a890f3846e65d35acab67643cfddfaf7d8c50b0f0e1d4d1c93ac";
    public const string OriginalCatalogSha256="85621da0e58d41b2ed6b6007c6a70e8f8411eae287d307255b98a52f2dcaef8b";
    public const string OriginalDocumentRevision="declared-terms-85621da0e58d41b2";
    public const string RecoveredDocumentRevision="declared-original-technique-schema0-r1";
    private const string OriginalRealValuesSha256="415345ece6db4e45ad16f2dc0bd097278dc0c11aa7ca5a43a07d59e83c6e39d4";
    private static readonly string[] NumberColumns=("ID Type Level Wood Food Coin Stone Power Class CostTime BuildLevel "+
        "PreType1 PreType2 PreType3 PreType4 PreLevel1 PreLevel2 PreLevel3 PreLevel4 BuffType BuffType2").Split(' ');
    private static readonly string[] ValueColumns=new[]{"BuffValue","BuffValue2"};
    private static readonly string[] TextColumns=new[]{"Pic","LC_D","LC_N","LC_I"};
    // Fixed digest order. Append-only; never reorder an existing entry.
    private static readonly string[] DigestColumns=("ID Type Level Wood Food Coin Stone Power Class CostTime BuildLevel "+
        "PreType1 PreType2 PreType3 PreType4 PreLevel1 PreLevel2 PreLevel3 PreLevel4 BuffType BuffType2 "+
        "Pic LC_D LC_N LC_I").Split(' ');
    private static readonly string[] CostColumns=new[]{"Food","Wood","Coin","Stone"};

    // Recovery binds the original full catalogue instead of pretending the
    // missing historical research-only catalogue was recovered.
    public static NativeTechniqueRuleSet FromVerifiedOriginalInput(VerifiedNativeRuleInput input,
        NativeTechniqueExecutionPolicy execution)
    {
        var rows=input.Table(OriginalTable).OrderBy(r=>r["ID"].GetInt64()).Select((row,index)=>
            new NativeTechniqueRuleRow(index,
                NumberColumns.ToDictionary(c=>c,c=>row[c].GetInt64(),StringComparer.Ordinal),
                ValueColumns.ToDictionary(c=>c,c=>row[c].GetDouble(),StringComparer.Ordinal),
                TextColumns.ToDictionary(c=>c,c=>row[c].GetString()??throw new InvalidDataException("Missing original technique text"),StringComparer.Ordinal))).ToArray();
        var result=new NativeTechniqueRuleSet("original-table-data",OriginalTable,RecoveredDocumentRevision,
            input.CatalogSha256,OriginalSchema,
            "Declared normal technique rows from the admitted original full catalogue; effective bonuses and original server execution semantics remain unresolved.",
            execution,rows);
        result.Validate();return result;
    }

    public void Validate()
    {
        var historical=SourceCatalogSha256==OriginalCatalogSha256 && SourceDocumentRevision==OriginalDocumentRevision;
        var recovered=SourceCatalogSha256==VerifiedNativeRuleInput.OriginalCatalogSha256 && SourceDocumentRevision==RecoveredDocumentRevision;
        if(Verification!="original-table-data" || SourceTable!=OriginalTable || Schema!=OriginalSchema ||
            (!historical && !recovered) ||
            string.IsNullOrWhiteSpace(Scope) || Execution is null || Rows is null || Rows.Length!=OriginalRowCount)
            throw new InvalidDataException("Unsupported original technique source/provenance");
        Execution.Validate();
        var identities=new HashSet<long>();
        var byTypeLevel=new HashSet<(long,long)>();
        for(var i=0;i<Rows.Length;i++)
        {
            var row=Rows[i];
            if(row is null || row.RowIndex!=i || row.Numbers is null || row.Values is null || row.Strings is null ||
                row.Numbers.Count!=NumberColumns.Length || row.Values.Count!=ValueColumns.Length || row.Strings.Count!=TextColumns.Length ||
                !NumberColumns.All(row.Numbers.ContainsKey) || !ValueColumns.All(row.Values.ContainsKey) ||
                !TextColumns.All(row.Strings.ContainsKey) || row.Strings.Values.Any(v=>v is null || v.Any(c=>c>127)) ||
                row.Values.Values.Any(v=>!double.IsFinite(v)))
                throw new InvalidDataException("Original technique row shape/order differs");
            var n=row.Numbers;
            if(n["ID"]<1 || n["Type"]<1 || n["Level"]<1 || !identities.Add(n["ID"]) || !byTypeLevel.Add((n["Type"],n["Level"])) ||
                CostColumns.Any(c=>n[c]<0) || n["CostTime"]<0 || n["BuildLevel"]<0 || n["BuildLevel"]>1000 || n["Power"]<0 ||
                n["BuffType"]<0 || n["BuffType2"]<0 || n["Class"]<0)
                throw new InvalidDataException("Invalid or ambiguous original technique row");
            for(var slot=1;slot<=4;slot++)
                if(n["PreType"+slot]<0 || n["PreLevel"+slot]<0 || (n["PreType"+slot]==0)!=(n["PreLevel"+slot]==0))
                    throw new InvalidDataException("Invalid technique prerequisite type/level pair");
        }
        if(RowsDigest(CanonicalCopy().Rows)!=OriginalRowsSha256)
            throw new InvalidDataException("Declared original technique values changed; a new rule revision is required");
        if(recovered)
        {
            var realValues=string.Concat(Rows.OrderBy(r=>r.Id).Select(r=>r.Id.ToString(System.Globalization.CultureInfo.InvariantCulture)+"|"+
                string.Join('|',ValueColumns.Select(c=>BitConverter.DoubleToInt64Bits(r.Values[c]).ToString("x16",System.Globalization.CultureInfo.InvariantCulture)))+"\n"));
            if(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(realValues))).ToLowerInvariant()!=OriginalRealValuesSha256)
                throw new InvalidDataException("Declared original technique real values changed");
        }
    }
    public NativeTechniqueRuleSet CanonicalCopy()=>this with{Execution=Execution with{},
        Rows=Rows.Select(r=>new NativeTechniqueRuleRow(r.RowIndex,
            new Dictionary<string,long>(r.Numbers.OrderBy(p=>p.Key,StringComparer.Ordinal),StringComparer.Ordinal),
            new Dictionary<string,double>(r.Values.OrderBy(p=>p.Key,StringComparer.Ordinal),StringComparer.Ordinal),
            new Dictionary<string,string>(r.Strings.OrderBy(p=>p.Key,StringComparer.Ordinal),StringComparer.Ordinal))).ToArray()};

    /// <summary>Exact declared identity only; no schema fallback and no ID arithmetic.</summary>
    public NativeTechniqueRuleRow Resolve(long schema,long id)
    {
        Validate();
        if(schema!=OriginalSchema)throw new InvalidDataException("Unknown technique schema; no inferred fallback");
        var original=Rows.SingleOrDefault(r=>r.Numbers["ID"]==id)
            ??throw new InvalidDataException("Exact original technique id is absent; no inferred fallback");
        return original.Copy();
    }
    public NativeTechniqueRuleRow? TryResolve(long schema,long id)
    {
        if(schema!=OriginalSchema)return null;
        return Rows.FirstOrDefault(r=>r.Numbers["ID"]==id)?.Copy();
    }
    /// <summary>Exact declared type/level row; the client and the declared prerequisites use this identity.</summary>
    public NativeTechniqueRuleRow? TryTypeLevel(long schema,long type,long level)
    {
        if(schema!=OriginalSchema)return null;
        return Rows.FirstOrDefault(r=>r.Numbers["Type"]==type && r.Numbers["Level"]==level)?.Copy();
    }
    /// <summary>Whether the declared table holds any level of this exact technique type.</summary>
    public bool HasType(long type)=>type>0 && Rows.Any(r=>r.Numbers["Type"]==type);
    public static string RowsDigest(System.Collections.Generic.IEnumerable<NativeTechniqueRuleRow> rows)
    {
        var builder=new StringBuilder();
        foreach(var row in rows.OrderBy(r=>r.Numbers["ID"]))
        {
            for(var index=0;index<DigestColumns.Length;index++)
            {
                if(index!=0)builder.Append('|');
                var column=DigestColumns[index];
                builder.Append(row.Numbers.TryGetValue(column,out var number)?number.ToString(System.Globalization.CultureInfo.InvariantCulture):row.Strings[column]);
            }
            builder.Append('\n');
        }
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString()))).ToLowerInvariant();
    }
}

// One explicit local policy. The original server's queue size is unknown; the
// academy identity that BuildLevel names is a local reading of the observed
// original client dialog, not a recovered server rule.
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record NativeTechniqueExecutionPolicy(int MaxActive,string Verification,string Source,
    long AcademySchema,long AcademyType,string Scope)
{
    public void Validate()
    {
        if(MaxActive is <1 or >128 || Verification!="local-test-policy" || string.IsNullOrWhiteSpace(Source) ||
            AcademySchema<0 || AcademyType<1 || string.IsNullOrWhiteSpace(Scope))
            throw new InvalidDataException("Explicit local technique execution policy provenance required");
    }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record NativeTechniqueRuleRow(int RowIndex,Dictionary<string,long> Numbers,
    Dictionary<string,double> Values,Dictionary<string,string> Strings)
{
    public NativeTechniqueRuleRow Copy()=>new(RowIndex,new(Numbers,StringComparer.Ordinal),
        new(Values,StringComparer.Ordinal),new(Strings,StringComparer.Ordinal));
    [JsonIgnore] public long Id=>Numbers["ID"];
    [JsonIgnore] public long Type=>Numbers["Type"];
    [JsonIgnore] public long Level=>Numbers["Level"];
    [JsonIgnore] public long Power=>Numbers["Power"];
    [JsonIgnore] public long RequiredAcademyLevel=>Numbers["BuildLevel"];
    [JsonIgnore] public long DurationMilliseconds=>checked(Numbers["CostTime"]*1000);
    [JsonIgnore] public TechniqueResourceCosts Costs=>new(Numbers["Food"],Numbers["Wood"],Numbers["Coin"],Numbers["Stone"]);
    [JsonIgnore] public TechniquePrerequisite[] Prerequisites=>Enumerable.Range(1,4)
        .Where(slot=>Numbers["PreType"+slot]!=0)
        .Select(slot=>new TechniquePrerequisite(slot,Numbers["PreType"+slot],Numbers["PreLevel"+slot])).ToArray();
}
public sealed record TechniqueResourceCosts(long Food,long Wood,long Coin,long Stone);
public sealed record TechniquePrerequisite(int Slot,long Type,long Level);
