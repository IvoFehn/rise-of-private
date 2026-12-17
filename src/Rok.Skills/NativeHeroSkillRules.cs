using System.Collections.ObjectModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using Rok.Inventory;
using Rok.Persistence;
using Rok.Progression;

namespace Rok.Skills;

// The original client determines costs, slot identity and caps. Multiple-slot
// selection probabilities and the original server's mode policy are unknown.
// This projection books no items and emits no network messages.
public sealed class NativeHeroSkillRules
{
    public const string Source="native-skill-single-candidate-v1";
    public const string OriginalDataSha256="86266dd073f692c91946956e98d805fbff81172009dc986e69ae81b0ab997c70";
    public const string ContractSha256="a64ec9a9532c7c0e68075b3fc4e298ca2aa76894bb902ec68b0c21f3d51f9f70";
    private readonly string _dataPath,_contractPath;
    private readonly Dictionary<int,int[]> _costs;
    public string Json {get;}
    public string Sha256 {get;}
    public string Revision {get;}
    public NativeHeroSkillRules(string configurationPath,string originalDataPath,string contractPath)
        :this(File.ReadAllText(configurationPath),originalDataPath,contractPath,true){}
    private NativeHeroSkillRules(string json,string originalDataPath,string contractPath,bool snapshot)
    {
        Json=NativeHeroXpRules.Canonical(json);Sha256=NativeItemDocumentCodec.Hash(Json);
        _dataPath=Path.GetFullPath(originalDataPath);_contractPath=Path.GetFullPath(contractPath);CheckPins();
        using var global=JsonDocument.Parse(Json);var root=global.RootElement;
        Revision=root.GetProperty("revision").GetString()!;
        if(!NativeSkillConfigurationAdmission.IsSkillRevision(Revision) || root.GetProperty("clientBuild").GetString()!="1.1.12.20")
            throw new InvalidDataException("Exact staged skill revision/client required");
        NativeSkillConfigurationAdmission.Require(Json);
        var rules=root.GetProperty("heroSkills");
        var names=new[]{"scope","sourceExcelSha256","sourceDataSha256","sourceContractSha256","costRows","originalServerSelectionProbabilitiesKnown","multipleCandidates","clientDisplayOverrides","expiry","nativeUpgradeAccepted"};
        if(!rules.EnumerateObject().Select(p=>p.Name).Order().SequenceEqual(names.Order()) ||
            rules.GetProperty("scope").GetString()!="normal-hero14-star1-single-candidate" ||
            rules.GetProperty("sourceExcelSha256").GetString()!=NativeHeroExperienceSource ||
            rules.GetProperty("sourceDataSha256").GetString()!=OriginalDataSha256 ||
            rules.GetProperty("sourceContractSha256").GetString()!=ContractSha256 ||
            rules.GetProperty("originalServerSelectionProbabilitiesKnown").GetBoolean() ||
            rules.GetProperty("nativeUpgradeAccepted").GetBoolean() ||
            new[]{"multipleCandidates","clientDisplayOverrides","expiry"}.Any(k=>rules.GetProperty(k).GetString()!="unverified-unavailable"))
            throw new InvalidDataException("Only original bounded skill defaults admitted; client overrides require their own native update gate");
        using var data=JsonDocument.Parse(File.ReadAllBytes(_dataPath));var d=data.RootElement;
        if(d.GetProperty("clientBuild").GetString()!="1.1.12.20" || d.GetProperty("sourceExcelSha256").GetString()!=NativeHeroExperienceSource ||
           d.GetProperty("sourceContractSha256").GetString()!=ContractSha256)
            throw new InvalidDataException("Original skill data provenance differs");
        var tables=d.GetProperty("tableRows");var originalCosts=tables.GetProperty("hero_Skill");
        if(NativeHeroXpRules.Canonical(rules.GetProperty("costRows").GetRawText())!=NativeHeroXpRules.Canonical(originalCosts.GetRawText()))
            throw new InvalidDataException("Changed original client-displayed costs lack a native content update gate");
        _costs=originalCosts.EnumerateArray().ToDictionary(r=>r.GetProperty("SkillNum").GetInt32(),r=>Enumerable.Range(1,5).Select(i=>r.GetProperty("NeedPieceNum"+i).GetInt32()).ToArray());
        if(_costs.Count!=20 || !_costs.Keys.Order().SequenceEqual(Enumerable.Range(1,20)) || _costs.Values.Any(r=>r.Any(x=>x<=0)))
            throw new InvalidDataException("Incomplete original skill cost table");
        var hero=tables.GetProperty("hero_Hero").EnumerateArray().Single(r=>r.GetProperty("HeroID").GetInt32()==14 && r.GetProperty("Star").GetInt32()==1);
        var piece=tables.GetProperty("hero_Piece").EnumerateArray().Single();
        var skills=tables.GetProperty("skill_Skill").EnumerateArray().Where(r=>r.GetProperty("Class").GetInt32()==33).ToArray();
        if(hero.GetProperty("Rare").GetInt32()!=4 || hero.GetProperty("PieceID").GetInt32()!=10140 || hero.GetProperty("Skill1").GetInt32()!=33 ||
           Enumerable.Range(2,3).Any(i=>hero.GetProperty("Skill"+i).GetInt32()!=0) || piece.GetProperty("ID").GetInt32()!=10140 || piece.GetProperty("HeroID").GetInt32()!=14 ||
           skills.Length!=5 || !skills.Select(r=>r.GetProperty("Level").GetInt32()).Order().SequenceEqual(Enumerable.Range(1,5)) || skills.Any(r=>r.GetProperty("MaxLevel").GetInt32()!=5))
            throw new InvalidDataException("Unambiguous Hero14/star1 original candidate differs");
        using var contract=JsonDocument.Parse(File.ReadAllBytes(_contractPath));var proof=contract.RootElement;
        if(!proof.GetProperty("verified").GetBoolean() || !proof.GetProperty("staticOnly").GetBoolean() || proof.GetProperty("translatedOriginalCases").GetInt32()!=4036 ||
           !proof.GetProperty("ackUsesSlotNotCatalogClass").GetBoolean() || !proof.GetProperty("commAckFlagTrueMeansNoSkillSuccess").GetBoolean() || proof.GetProperty("nativeSkillUpgradeAccepted").GetBoolean())
            throw new InvalidDataException("Passed static original skill contract required");
    }
    private const string NativeHeroExperienceSource="4a2976ebbb6e5329ba82bb9aeb019f7265185d516fcf04f35032125d7028ae59";
    public static NativeHeroSkillRules Restore(string json,string originalDataPath,string contractPath)=>new(json,originalDataPath,contractPath,true);
    private void CheckPins()
    {
        if(NativeItemDocumentCodec.Hash(File.ReadAllBytes(_dataPath))!=OriginalDataSha256 || NativeItemDocumentCodec.Hash(File.ReadAllBytes(_contractPath))!=ContractSha256)
            throw new InvalidDataException("Pinned original skill data/contract changed");
    }
    public int Cost(int rarity,IEnumerable<int> ownedSkillLevels)
    {
        CheckPins();var levels=ownedSkillLevels.ToArray();
        if(rarity is <1 or >5 || levels.Length is <1 or >4 || levels.Any(l=>l is <1 or >5))throw new ArgumentOutOfRangeException(nameof(ownedSkillLevels));
        return _costs[checked(1+levels.Sum(l=>l-1))][rarity-1];
    }
    public NativeHeroSkillProjection Project(NativeHeroDocument before,NativeHeroSkillRequest request,NativeHeroDocumentCodec codec)
    {
        CheckPins();
        if(codec.Validate(before.Json,before.RealmSchema)!=before)throw new InvalidDataException("Owned skill document metadata differs");
        if(before.RealmSchema!=0 || before.HeroId!=14 || before.Star!=1 || request.HeroId!=14 || request.PieceId!=10140)
            throw new NativeHeroSkillUnavailableException("This revision admits only original normal Hero14/star1 sculpture10140");
        var state=JsonNode.Parse(before.Json)!.AsObject();
        if(state["Locked"]?.GetValue<bool>()!=false || state["State"]?.GetValue<int>()!=1 ||
           new[]{"MiniSkillIdx","MiniSkillLv"}.Any(k=>state[k] is not null && state[k]!.GetValue<int>()!=0))
            throw new NativeHeroSkillUnavailableException("Only the owned free normal hero without mini skills is admitted");
        var skills=state["Skills"]?.AsArray()??throw new NativeHeroSkillUnavailableException("Original skill list absent");
        if(skills.Count!=1 || skills[0]?["Id"]?.GetValue<int>()!=1 || skills[0]?["SkillId"]?.GetValue<int>()!=33)
            throw new NativeHeroSkillUnavailableException("Exactly one original unlocked slot is required; multiple-candidate probabilities are unknown");
        var level=skills[0]!["Level"]!.GetValue<int>();
        if(level is <1 or >5)throw new InvalidDataException("Stored skill rank exceeds original cap");
        if(level==5)throw new NativeHeroSkillUnavailableException("No original upgradable candidate remains");
        var cost=Cost(4,new[]{level});skills[0]!["Level"]=checked(level+1);
        var after=codec.Validate(state.ToJsonString(),before.RealmSchema);
        var ack=NativeHeroXpRules.Canonical(JsonSerializer.Serialize(new{Id=14,SkillId=1,Level=level+1}));
        return new(before,after,request,cost,1,level+1,ack,Revision,Sha256);
    }
}
public sealed record NativeHeroSkillProjection(NativeHeroDocument Before,NativeHeroDocument After,NativeHeroSkillRequest Request,
    int SculptureCost,int Slot,int Level,string DedicatedAckJson,string RuleRevision,string RuleSha256);
public sealed record NativeHeroSkillRequest
{
    public int HeroId {get;}
    public int PieceId {get;}
    public string Json {get;}
    public string Sha256 {get;}
    public NativeHeroSkillRequest(int heroId,int pieceId)
    {
        if(heroId<1 || pieceId<1)throw new ArgumentOutOfRangeException(nameof(heroId));
        HeroId=heroId;PieceId=pieceId;Json=NativeHeroXpRules.Canonical(JsonSerializer.Serialize(new{Id=heroId,PieceId=pieceId}));Sha256=NativeItemDocumentCodec.Hash(Json);
    }
    public static NativeHeroSkillRequest Restore(string json)
    {
        var canonical=NativeHeroXpRules.Canonical(json);using var doc=JsonDocument.Parse(canonical);var root=doc.RootElement;
        if(root.ValueKind!=JsonValueKind.Object)throw new InvalidDataException("Original skill request must be an object");
        var id=root.GetProperty("Id");var piece=root.GetProperty("PieceId");
        if(id.ValueKind!=JsonValueKind.Number || piece.ValueKind!=JsonValueKind.Number || !id.TryGetInt32(out var heroId) || !piece.TryGetInt32(out var pieceId))
            throw new InvalidDataException("Original skill request requires exact int32 identities");
        var r=new NativeHeroSkillRequest(heroId,pieceId);
        if(canonical!=r.Json)throw new InvalidDataException("Unexpected original370 field/type/quantity");return r;
    }
}
public sealed class NativeHeroSkillUnavailableException(string message):Exception(message);
