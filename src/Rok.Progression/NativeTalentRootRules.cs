using System.Text.Json;
using System.Text.Json.Nodes;
using Rok.Inventory;
using Rok.Persistence;

namespace Rok.Progression;

// Narrow staged rule: the original client/catalog prove this one normal-mode
// root. They do not establish the original server's full talent rule engine.
public sealed class NativeTalentRootRules
{
    public const string Source="native-talent-root-allocation-v1";
    public string Revision {get;}
    public string Json {get;}
    public string Sha256 {get;}
    public string RootEvidenceSha256 {get;}

    public NativeTalentRootRules(string globalConfigurationPath,string rootEvidencePath):this(File.ReadAllText(globalConfigurationPath),rootEvidencePath,true){}
    private NativeTalentRootRules(string globalJson,string rootEvidencePath,bool fromSnapshot)
    {
        Json=NativeHeroXpRules.Canonical(globalJson);
        Sha256=NativeItemDocumentCodec.Hash(Json);
        using var root=JsonDocument.Parse(Json);var config=root.RootElement;
        if(config.GetProperty("clientBuild").GetString()!="1.1.12.20")throw new InvalidDataException("Original talent client build differs");
        Revision=config.GetProperty("revision").GetString()!;
        if(Revision!="staged-native-hero-talent-root-v1")throw new InvalidDataException("Unadmitted talent revision");
        var talent=config.GetProperty("heroTalents");
        if(talent.EnumerateObject().Select(x=>x.Name).Order().SequenceEqual(new[]{"mapRow","originalServerPointRuleFullyKnown","pointCost","scope","sourceExcelSha256","sourceRuleSha256"}.Order()) is false)
            throw new InvalidDataException("Unknown staged talent configuration field");
        var evidence=File.ReadAllBytes(rootEvidencePath);
        RootEvidenceSha256=NativeItemDocumentCodec.Hash(evidence);
        if(talent.GetProperty("sourceRuleSha256").GetString()!=RootEvidenceSha256 ||
            talent.GetProperty("sourceExcelSha256").GetString()!="4a2976ebbb6e5329ba82bb9aeb019f7265185d516fcf04f35032125d7028ae59" ||
            talent.GetProperty("scope").GetString()!="hero14-page1-root501-only" ||
            talent.GetProperty("pointCost").GetInt32()!=1 ||
            talent.GetProperty("originalServerPointRuleFullyKnown").GetBoolean())
            throw new InvalidDataException("Only observed original client root is admitted");
        using var original=JsonDocument.Parse(evidence);
        var witness=original.RootElement;
        if(!witness.GetProperty("verifiedSourceRows").GetBoolean() || witness.GetProperty("heroId").GetInt32()!=14 ||
            witness.GetProperty("pageIdx").GetInt32()!=1 || witness.GetProperty("talentId").GetInt32()!=501 ||
            witness.GetProperty("sourceExcelSha256").GetString()!=talent.GetProperty("sourceExcelSha256").GetString() ||
            NativeHeroXpRules.Canonical(witness.GetProperty("mapRow").GetRawText())!=NativeHeroXpRules.Canonical(talent.GetProperty("mapRow").GetRawText()))
            throw new InvalidDataException("Staged root differs from original table witness");
        var map=talent.GetProperty("mapRow");
        if(map.GetProperty("ID").GetInt32()!=501 || map.GetProperty("TreeType").GetInt32()!=5 ||
            map.GetProperty("TreeIndex").GetInt32()!=1 || map.GetProperty("Node").GetInt32()!=152 ||
            map.GetProperty("MaxLv").GetInt32()!=1 || map.GetProperty("Condition").GetString()!="0")
            throw new InvalidDataException("Original root node constraints differ");
    }
    public static NativeTalentRootRules Restore(string globalJson,string rootEvidencePath)=>new(globalJson,rootEvidencePath,true);
    public NativeHeroDocument Allocate(NativeHeroDocument before,NativeHeroDocumentCodec codec)
    {
        if(before.HeroId!=14 || before.RealmSchema!=0)throw new NativeTalentUnavailableException("Only original Hero14 normal-mode root is established");
        var document=codec.Validate(before.Json,before.RealmSchema);
        if(document!=before)throw new InvalidDataException("Owned hero metadata differs");
        var state=JsonNode.Parse(before.Json)!.AsObject();
        if(state["Locked"]!.GetValue<bool>() || state["State"]!.GetValue<int>()!=1 ||
            state["CurrentPage"]!.GetValue<int>()!=1)
            throw new NativeTalentUnavailableException("Original active page/state unverified");
        var points=state["TalentPoints"]!.GetValue<int>();
        var pages=state["Pages"]!.AsArray();
        var used=0;
        foreach(var page in pages)
            foreach(var node in page!["Talents"]!.AsArray())used=checked(used+node!["Level"]!.GetValue<int>());
        if(points-used<1)throw new NativeTalentInsufficientPointsException();
        var selected=pages.Single(p=>p!["PageIdx"]!.GetValue<int>()==1)!.AsObject();
        if(selected["Talents"]!.AsArray().Count!=0)
            throw new NativeTalentUnavailableException("Other allocation dependencies remain unverified");
        selected["Talents"]!.AsArray().Add(new JsonObject{{"Id",501},{"Level",1}});
        return codec.Validate(state.ToJsonString(),before.RealmSchema);
    }
}
public sealed class NativeTalentUnavailableException(string reason):Exception(reason);
public sealed class NativeTalentInsufficientPointsException():Exception("No earned talent point remains");
public sealed class NativeTalentRevisionConflictException():Exception("Owned talent hero revision changed");
public sealed class NativeTalentOperationConflictException():Exception("Talent command key has another meaning");
