using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Rok.TrainingV105;
using Rok.ConstructionV231;

// A single extension of the global candidate rules, backed by the exact
// original catalogue and independently observed original training displays.
public static class FeatureTrainingRules
{
    public static TrainingRule[] Load(string? path,string catalogue,string manifest)
    {
        if(path is null)return Array.Empty<TrainingRule>();
        var bytes=File.ReadAllBytes(path);using var doc=JsonDocument.Parse(bytes);
        if(!doc.RootElement.TryGetProperty("nativeT1Training",out var policy))return Array.Empty<TrainingRule>();
        if(!policy.EnumerateObject().Select(p=>p.Name).Order().SequenceEqual(new[]{"revision","baseConfiguration","units","displayWitness"}.Order()) ||
           policy.GetProperty("revision").GetString()!="native-t1-training-catalogue-r1" ||
           !policy.GetProperty("units").EnumerateArray().Select(v=>v.GetInt32()).SequenceEqual(new[]{2,3}))
            throw new InvalidDataException("Bounded original T1 training policy required.");
        var prior=policy.GetProperty("baseConfiguration");Check(prior);
        using var baseline=JsonDocument.Parse(File.ReadAllBytes(prior.GetProperty("path").GetString()!));
        var normalized=JsonNode.Parse(bytes)!.AsObject();normalized.Remove("nativeT1Training");
        if(normalized.ContainsKey("nativeBuildingUpgrades"))
        {
            FeatureUpgradeRules.Load(path,catalogue);
            normalized.Remove("nativeBuildingUpgrades");
        }
        using var normalizedDoc=JsonDocument.Parse(normalized.ToJsonString());
        if(ConstructionRules.TermsHash(normalizedDoc.RootElement)!=ConstructionRules.TermsHash(baseline.RootElement))
            throw new InvalidDataException("Unrelated global rule changed with T1 training.");
        using var data=JsonDocument.Parse(File.ReadAllBytes(catalogue));
        if(Hash(catalogue)!="786e1ccd4e07cdadf5443b1b37d995556ae6fe65448b857867686d28bbd3972b")
            throw new InvalidDataException("Exact original catalogue required.");
        using var provenance=JsonDocument.Parse(File.ReadAllBytes(manifest));
        if(provenance.RootElement.GetProperty("clientVersion").GetString()!="1.1.12.20" ||
           provenance.RootElement.GetProperty("sourceExcelSha256").GetString()!="4a2976ebbb6e5329ba82bb9aeb019f7265185d516fcf04f35032125d7028ae59")
            throw new InvalidDataException("Exact original Excel source required.");
        var witness=policy.GetProperty("displayWitness");Check(witness);
        using var proof=JsonDocument.Parse(File.ReadAllBytes(witness.GetProperty("path").GetString()!));var w=proof.RootElement;
        if(!w.GetProperty("recorded").GetBoolean() || !w.GetProperty("runtimeAuditPassed").GetBoolean() ||
           !w.GetProperty("originalTrainingDisplayAccepted").GetBoolean() || w.GetProperty("trainingUnit").GetInt32()!=3 ||
           !w.GetProperty("sqlBeforeAfterIdentical").GetBoolean() || w.GetProperty("wholeOriginalFunctionsCompared").GetInt32()!=22 ||
           w.GetProperty("clientBuild").GetString()!="1.1.12.20" || w.GetProperty("globalInputUsed").GetBoolean() || w.GetProperty("forcedForegroundUsed").GetBoolean())
            throw new InvalidDataException("Independent unchanged native archer training display required.");
        foreach(var pin in w.GetProperty("sourcePins").EnumerateArray())Check(pin);
        var shown=w.GetProperty("result").GetProperty("after");
        var result=new List<TrainingRule>();
        foreach(var unit in new[]{2,3})
        {
            var row=Row(data.RootElement,"training_Training",("Schema",0),("Id",unit));
            var limit=Row(data.RootElement,"trainingbuilding_Training",("Schema",0),("Type",unit+8),("Level",1));
            long number(string field)=>row[field].GetInt64();
            var seconds=row["Time"].GetDouble();
            if(number("Tier")!=1 || number("Type")!=unit || number("BuildingType")!=unit+8 || number("BuildingLevel")!=1 ||
               number("TechLevel")!=0 || number("Coin")!=0 || number("Stone")!=0 || number("Power")!=1 ||
               seconds!=15 || limit["TrainType"].GetInt32()!=unit || limit["TrainLimit"].GetInt32()!=20)
                throw new InvalidDataException("Unadmitted original T1 training row.");
            if(unit==3)
            {
                foreach(var key in new[]{"Id","Schema","Tier","Food","Wood","Time","BuildingType","BuildingLevel","TechLevel","Power"})
                    if(shown.GetProperty("unitData").GetProperty(key).GetDouble()!=row[key].GetDouble())throw new InvalidDataException("Native training display differs from original row.");
                var cost=shown.GetProperty("cost").GetProperty("values");var panel=shown.GetProperty("panel");
                if(cost.GetProperty("Food").GetInt64()!=number("Food") || cost.GetProperty("Wood").GetInt64()!=number("Wood") ||
                   cost.GetProperty("Time").GetDouble()!=seconds || panel.GetProperty("maxTrainNum").GetInt32()!=20 ||
                   panel.GetProperty("trainTimeText").GetString()!="00:00:15")throw new InvalidDataException("Original native costs, time and limit required.");
            }
            result.Add(new("native-t1-training-catalogue-r1:unit"+unit,number("Food"),number("Wood"),(long)seconds,20,unit,unit+8,1));
        }
        return result.ToArray();
    }
    private static Dictionary<string,JsonElement> Row(JsonElement catalogue,string name,params (string Field,int Value)[] keys)
    {
        var table=catalogue.GetProperty("tables").EnumerateArray().Single(t=>t.GetProperty("name").GetString()==name);
        var columns=table.GetProperty("columns").EnumerateArray().Select(c=>c.GetProperty("name").GetString()!).ToArray();
        return table.GetProperty("rows").EnumerateArray().Select(r=>columns.Select((c,i)=>(c,r[i])).ToDictionary(v=>v.c,v=>v.Item2))
            .Single(r=>keys.All(k=>r[k.Field].GetInt64()==k.Value));
    }
    private static string Hash(string path)=>Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();
    private static void Check(JsonElement pin)
    {if(Hash(pin.GetProperty("path").GetString()!)!=pin.GetProperty("sha256").GetString())throw new InvalidDataException("Preserved native training witness drift.");}
}
