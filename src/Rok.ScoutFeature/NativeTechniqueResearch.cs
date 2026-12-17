using System.Text.Json;
using Rok.Persistence;
using Rok.ProtocolInputs;

// Additive admission through the same central configuration used by the other
// recovered features. Retained progression/basis snapshots stay immutable.
public static class NativeTechniqueResearch
{
    public static NativeBasisRules? FromConfiguration(string? path,VerifiedNativeRuleInput input)
        =>FromConfiguration(path,input,LocalGameRules.Current);
    public static NativeBasisRules? FromConfiguration(string? path,VerifiedNativeRuleInput input,LocalGameRules? local)
    {
        if(path is null)return null;
        if(local?.Research is { } research)return FromLocalRules(path,input,local,research);
        var bytes=File.ReadAllBytes(path);using var doc=JsonDocument.Parse(bytes);
        if(!doc.RootElement.TryGetProperty("nativeTechniqueResearch",out var policy))return null;
        if(doc.RootElement.GetProperty("clientBuild").GetString()!=VerifiedNativeProtocolInput.ClientVersion ||
           policy.GetProperty("revision").GetString()!="native-normal-technique-r1" ||
           policy.GetProperty("catalogueSha256").GetString()!=input.CatalogSha256 ||
           policy.GetProperty("table").GetString()!=NativeTechniqueRuleSet.OriginalTable ||
           policy.GetProperty("schema").GetInt64()!=0 || policy.GetProperty("maxActive").GetInt32()!=1 ||
           policy.GetProperty("academyType").GetInt64()!=13 || policy.GetProperty("overrides").GetArrayLength()!=0 ||
           policy.GetProperty("originalQueueRulesAccepted").GetBoolean() ||
           policy.GetProperty("effectiveBonusesAccepted").GetBoolean())
            throw new InvalidDataException("Explicit normal-technique original-row admission required");
        var source=NativeBasisRules.Load(path);
        if(source.Techniques is not null)throw new InvalidDataException("Ambiguous technique configuration");
        var hash=Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)).ToLowerInvariant();
        var techniques=NativeTechniqueRuleSet.FromVerifiedOriginalInput(input,new(1,"local-test-policy",
            "Original Campus13 and declared BuildLevel/PreType/PreLevel; original queue ownership remains unknown.",0,13,
            "One ordinary research, declared costs/time, no discount, instant completion or cancellation. Effective technology/civilization/alliance bonuses require later original gates."));
        var rules=source with{Revision="native-normal-technique-r1:"+hash,Techniques=techniques};
        rules.RequireAcceptedClientDisplay();return rules;
    }

    // Own rule local-research-v1 (docs/local-rules/research.md): all 410 declared
    // original rows from the admitted catalogue, without the historical pinned
    // nativeTechniqueResearch section. The extension file only supplies the
    // basis snapshot; a pinned section, if present, is superseded here.
    public static NativeBasisRules FromLocalRules(string path,VerifiedNativeRuleInput input,LocalGameRules local,LocalResearchRules research)
    {
        var bytes=File.ReadAllBytes(path);
        var source=NativeBasisRules.Load(path);
        if(source.Techniques is not null)throw new InvalidDataException("Ambiguous technique configuration");
        var hash=Rok.ConstructionV231.ConstructionRules.Hash(System.Text.Encoding.UTF8.GetBytes(
            Rok.ConstructionV231.ConstructionRules.Hash(bytes)+"|"+local.Sha256+"|"+research.Revision+"|"+research.ApplyBuffs));
        var techniques=NativeTechniqueRuleSet.FromVerifiedOriginalInput(input,new(research.MaxActive,"local-test-policy",
            "Own rule "+research.Revision+": original Campus13 BuildLevel and declared PreType/PreLevel; one research slot as presented by the original client.",0,13,
            research.ApplyBuffs
                ?"Declared costs/power; CostTime shortened by completed techniques' Research_Speed with the original client formula; no discount, instant completion or cancellation."
                :"Declared costs/time/power; no bonus, discount, instant completion or cancellation."));
        var rules=source with{Revision=research.Revision+":"+hash,Techniques=techniques};
        rules.RequireAcceptedClientDisplay();return rules;
    }

    // Original buffcount_BuffCount Op per BuffId, carried by the BuffNtf nodes.
    public static IReadOnlyDictionary<int,int> BuffOperations(VerifiedNativeRuleInput input)
        =>input.Table("buffcount_BuffCount").Where(r=>r["BuffId"].GetInt64()>0)
            .GroupBy(r=>r["BuffId"].GetInt32()).ToDictionary(g=>g.Key,g=>g.Select(r=>r["Op"].GetInt32()).Distinct().Single());
}
