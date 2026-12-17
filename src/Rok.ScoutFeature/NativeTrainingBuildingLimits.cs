using System.Security.Cryptography;
using System.Text.Json;

namespace Rok.TrainingV105;

// Deliberately not a general level>=minimum admission. Only the two original
// schema-zero infantry/barracks rows below are admitted; no bonus interpretation.
public sealed record NativeTrainingBuildingLimit(int RowId,int BuildingType,int Level,int Schema,int UnitId,int Capacity,string SourceSha256,string Revision);

public sealed class NativeTrainingBuildingLimits
{
    public const string CatalogueSha256="786e1ccd4e07cdadf5443b1b37d995556ae6fe65448b857867686d28bbd3972b";
    public const string Revision="native-barracks-t1-building-limits-r1";
    public const string CountConstraint="native_training_barracks2_count_v1";
    private readonly IReadOnlyDictionary<int,NativeTrainingBuildingLimit> _limits;
    private NativeTrainingBuildingLimits(IReadOnlyDictionary<int,NativeTrainingBuildingLimit> limits)=>_limits=limits;

    public static NativeTrainingBuildingLimits Load(string cataloguePath)
    {
        var bytes=File.ReadAllBytes(cataloguePath);
        if(Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant()!=CatalogueSha256)
            throw new InvalidDataException("Exact original training catalogue required.");
        using var doc=JsonDocument.Parse(bytes);
        var tables=doc.RootElement.GetProperty("tables");
        static Dictionary<string,int> Columns(JsonElement table)=>table.GetProperty("columns").EnumerateArray()
            .Select((c,i)=>(Name:c.GetProperty("name").GetString()!,Index:i)).ToDictionary(c=>c.Name,c=>c.Index,StringComparer.Ordinal);
        var training=tables.EnumerateArray().Single(t=>t.GetProperty("name").GetString()=="training_Training");
        var c=Columns(training);
        var unit=training.GetProperty("rows").EnumerateArray().Single(r=>r[c["Id"]].GetInt32()==1 && r[c["Schema"]].GetInt32()==0);
        foreach(var term in new Dictionary<string,int>{{"Food",50},{"Wood",50},{"Stone",0},{"Coin",0},{"Tier",1},{"Power",1},{"BuildingType",9},{"BuildingLevel",1},{"TechType",0},{"TechLevel",0},{"Type",1}})
            if(unit[c[term.Key]].GetInt32()!=term.Value)throw new InvalidDataException("Original infantry terms differ.");
        if(unit[c["Time"]].GetDouble()!=15)throw new InvalidDataException("Original infantry time differs.");
        var table=tables.EnumerateArray().Single(t=>t.GetProperty("name").GetString()=="trainingbuilding_Training");
        c=Columns(table);
        var limits=new Dictionary<int,NativeTrainingBuildingLimit>();
        foreach(var level in new[]{1,2})
        {
            var row=table.GetProperty("rows").EnumerateArray().Single(r=>r[c["Type"]].GetInt32()==9 && r[c["Level"]].GetInt32()==level && r[c["Schema"]].GetInt32()==0);
            var capacity=level==1?20:50;
            if(row[c["Id"]].GetInt32()!=level || row[c["TrainType"]].GetInt32()!=1 || row[c["TrainLimit"]].GetInt32()!=capacity)
                throw new InvalidDataException("Original barracks capacity differs.");
            limits.Add(level,new(level,9,level,0,1,capacity,CatalogueSha256,Revision));
        }
        return new(limits);
    }

    // PURE PROPOSED CONTRACT ONLY. No runtime reader/ledger adapter is wired.
    // Inputs must be supplied from coordinator-approved pins and locked DB reads,
    // never request JSON or environment-provided booleans.
    public static bool AuthenticateCountMigration(string expectedExpression,string actualExpression,bool validated,bool hasResidualCountCheck,
        string approvedId,string ledgerId,string approvedChecksum,string ledgerChecksum,bool applied,string schema,string table,string constraint,string type)
        =>!string.IsNullOrWhiteSpace(expectedExpression) && string.Equals(expectedExpression,actualExpression,StringComparison.Ordinal) &&
          validated && !hasResidualCountCheck && applied && !string.IsNullOrWhiteSpace(approvedId) && approvedId==ledgerId &&
          System.Text.RegularExpressions.Regex.IsMatch(approvedChecksum??"","^[a-f0-9]{64}$") && approvedChecksum==ledgerChecksum &&
          schema=="public" && table=="native_training_v87_jobs" && constraint==CountConstraint && type=="c";

    // Caller authenticates the character and the continued existence of its
    // building row under the same transaction before calling this pure helper.
    public static TrainingResult ReplayPending(TrainingJob active,long account,long character,string building,int unit,long count)
    {
        if(active.Account!=account || active.Character!=character || active.Building!=building || active.State is not ("queued" or "ready"))
            return new(false,"invalid-pending-training",null);
        try
        {
            using var document=JsonDocument.Parse(active.RuleJson);
            var json=document.RootElement;
            if(json.ValueKind!=JsonValueKind.Object)return new(false,"invalid-pending-training",null);
            var required=new[]{"Revision","Food","Wood","Seconds","Capacity","UnitId","BuildingType","BuildingLevel"};
            var allowed=required.Concat(new[]{"BuildingLimit","BaseRevision"}).ToHashSet(StringComparer.Ordinal);
            if(required.Any(name=>!json.TryGetProperty(name,out var value) || value.ValueKind==JsonValueKind.Null) ||
                json.EnumerateObject().Any(p=>!allowed.Contains(p.Name)) ||
                json.EnumerateObject().Select(p=>p.Name).Distinct(StringComparer.Ordinal).Count()!=json.EnumerateObject().Count())
                return new(false,"invalid-pending-training",null);
            var terms=JsonSerializer.Deserialize<TrainingRule>(active.RuleJson);
            if(terms is null || terms.UnitId is <1 or >4 || active.Unit!=terms.UnitId || terms.BuildingType!=terms.UnitId+8 ||
                terms.Food!=(terms.UnitId==1?50:terms.UnitId==3?40:60) || terms.Wood!=(terms.UnitId==1?50:terms.UnitId==2?40:60) || terms.Seconds!=15 ||
                string.IsNullOrWhiteSpace(terms.Revision) || terms.Revision!=active.RuleRevision || active.Id<1 || active.Count<1 || active.Count>terms.Capacity ||
                !Rok.Persistence.LocalBuffs.IsSpeedResult(checked(terms.Seconds*active.Count*1000),active.Total) || active.Due!=checked(active.Start+active.Total))
                return new(false,"invalid-pending-training",null);
            if(terms.BuildingLimit is { } limit)
            {
                if(!json.TryGetProperty("BuildingLimit",out var frozenLimit) || frozenLimit.ValueKind!=JsonValueKind.Object ||
                    new[]{"RowId","BuildingType","Level","Schema","UnitId","Capacity","SourceSha256","Revision"}.Any(name=>!frozenLimit.TryGetProperty(name,out var value) || value.ValueKind==JsonValueKind.Null) ||
                    frozenLimit.EnumerateObject().Select(p=>p.Name).Distinct(StringComparer.Ordinal).Count()!=frozenLimit.EnumerateObject().Count() ||
                    terms.UnitId!=1 || terms.BuildingLevel is not (1 or 2) || string.IsNullOrWhiteSpace(terms.BaseRevision) ||
                    limit!=new NativeTrainingBuildingLimit(terms.BuildingLevel,9,terms.BuildingLevel,0,1,terms.BuildingLevel==1?20:50,CatalogueSha256,Revision) ||
                    terms.Capacity!=limit.Capacity || terms.Revision!=$"{terms.BaseRevision}|{Revision}:row{limit.RowId}")
                    return new(false,"invalid-pending-training",null);
            }
            else if(terms.BaseRevision is not null || terms.Capacity!=20 || terms.BuildingLevel!=1)
                return new(false,"invalid-pending-training",null);
        }
        catch(Exception error) when(error is JsonException or NotSupportedException or InvalidOperationException or OverflowException)
        {return new(false,"invalid-pending-training",null);}
        var same=active.Unit==unit && active.Count==count;
        return new(same,same?"replayed":"building-busy",active,same);
    }

    // Caller must first authenticate/lock the owning character and read ONLY
    // its building row. This pure contract never confers ownership itself.
    public static TrainingRule? Admit(TrainingRule basis,NativeTrainingBuildingLimits? limits,string kind,int level,int state,long schema)
    {
        if(kind!=basis.BuildingType.ToString(System.Globalization.CultureInfo.InvariantCulture) || state!=1 || schema!=0)return null;
        if(limits is null || basis.UnitId!=1)
            return level==basis.BuildingLevel?basis:null;
        if(basis.BuildingType!=9 || basis.BuildingLevel!=1 || basis.Capacity!=20 || basis.Food!=50 || basis.Wood!=50 || basis.Seconds!=15 || string.IsNullOrWhiteSpace(basis.Revision))
            throw new InvalidDataException("Original infantry basis changed.");
        if(!limits._limits.TryGetValue(level,out var limit))return null;
        return basis with {Capacity=limit.Capacity,BuildingLevel=level,Revision=$"{basis.Revision}|{limit.Revision}:row{limit.RowId}",BuildingLimit=limit,BaseRevision=basis.Revision};
    }
}
