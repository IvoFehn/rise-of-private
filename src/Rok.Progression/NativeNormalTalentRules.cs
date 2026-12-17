using System.Collections.ObjectModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using Rok.Inventory;
using Rok.Persistence;

namespace Rok.Progression;

// Original normal-mode data and client contracts. This does not claim the
// original server's reset, template, reward or combat-buff rules are known.
public sealed class NativeNormalTalentRules
{
    public const string Source="native-normal-talent-single-v1";
    public const string OriginalDataSha="83cd6ea43676df628b07c764fc35af067f6720b8684b608b7edbfd911978e71c";
    public const string NativeReadSha="10c594b4c6b7358d82b5700482af6c916766ecd356bf5b0c2145212e80acd6b5";
    private readonly Dictionary<int,NativeNormalTalentNode> _nodes;
    private readonly Dictionary<int,HashSet<int>> _heroTrees;
    public string Json {get;}
    public string Sha256 {get;}
    public string Revision {get;}
    public IEnumerable<int> HeroIds=>_heroTrees.Keys;
    public IReadOnlyCollection<NativeNormalTalentNode> Nodes=>Array.AsReadOnly(_nodes.Values.OrderBy(n=>n.Id).ToArray());
    public NativeNormalTalentRules(string configurationPath,string originalDataPath,string nativeReadPath):this(File.ReadAllText(configurationPath),originalDataPath,nativeReadPath,true){}
    private NativeNormalTalentRules(string json,string originalDataPath,string nativeReadPath,bool snapshot)
    {
        Json=NativeHeroXpRules.Canonical(json);Sha256=NativeItemDocumentCodec.Hash(Json);
        using var config=JsonDocument.Parse(Json);var root=config.RootElement;
        Revision=root.GetProperty("revision").GetString()!;
        if((Revision is not ("staged-native-normal-talent-single-v1" or "staged-native-talent-pages-v1") && !NativeSkillConfigurationAdmission.IsSkillRevision(Revision)) || root.GetProperty("clientBuild").GetString()!="1.1.12.20")throw new InvalidDataException("Explicit original normal talent revision/build required");
        if(NativeSkillConfigurationAdmission.IsSkillRevision(Revision))NativeSkillConfigurationAdmission.Require(Json);
        var settings=root.GetProperty("heroTalents");
        var expected=new[]{"scope","pointCost","sourceExcelSha256","sourceDataSha256","sourceNativeReadSha256","originalServerPointRuleFullyKnown","mapRows","heroRows"};
        if(!settings.EnumerateObject().Select(p=>p.Name).Order().SequenceEqual(expected.Order()))throw new InvalidDataException("Unknown normal talent configuration field");
        if(settings.GetProperty("scope").GetString()!="normal-single-upgrade" || settings.GetProperty("pointCost").GetInt32()!=1 || settings.GetProperty("originalServerPointRuleFullyKnown").GetBoolean() || settings.GetProperty("sourceExcelSha256").GetString()!="4a2976ebbb6e5329ba82bb9aeb019f7265185d516fcf04f35032125d7028ae59" || settings.GetProperty("sourceDataSha256").GetString()!=OriginalDataSha || settings.GetProperty("sourceNativeReadSha256").GetString()!=NativeReadSha)
            throw new InvalidDataException("Only proved original normal single-upgrade defaults admitted");
        var original=File.ReadAllBytes(originalDataPath);var native=File.ReadAllBytes(nativeReadPath);
        if(NativeItemDocumentCodec.Hash(original)!=OriginalDataSha || NativeItemDocumentCodec.Hash(native)!=NativeReadSha)throw new InvalidDataException("Pinned original data/native read witness differs");
        using var data=JsonDocument.Parse(original);using var proof=JsonDocument.Parse(native);
        if(!proof.RootElement.GetProperty("verified").GetBoolean() || !proof.RootElement.GetProperty("loadedConditionConversionNativelyAccepted").GetBoolean() || !proof.RootElement.GetProperty("nativeSelectedPageBudgetQueriesAccepted").GetBoolean() || proof.RootElement.GetProperty("loadedNormalTalentRows").GetInt32()!=348)
            throw new InvalidDataException("Accepted actual original table/page queries required");
        foreach(var name in new[]{"mapRows","heroRows"})
            if(NativeHeroXpRules.Canonical(settings.GetProperty(name).GetRawText())!=NativeHeroXpRules.Canonical(data.RootElement.GetProperty(name).GetRawText()))
                throw new InvalidDataException("Talent configuration changes client-displayed original data without a native content update gate");
        _nodes=settings.GetProperty("mapRows").EnumerateArray().ToDictionary(r=>r.GetProperty("ID").GetInt32(),r=>new NativeNormalTalentNode(r.GetProperty("ID").GetInt32(),r.GetProperty("Node").GetInt32(),r.GetProperty("TreeType").GetInt32(),r.GetProperty("MaxLv").GetInt32(),Array.AsReadOnly(r.GetProperty("Condition").GetString()!.Split(';').Select(int.Parse).Where(x=>x!=0).ToArray())));
        _heroTrees=settings.GetProperty("heroRows").EnumerateArray().ToDictionary(r=>r.GetProperty("HeroId").GetInt32(),r=>new HashSet<int>(Enumerable.Range(1,3).Select(i=>r.GetProperty("TalentTree"+i).GetInt32())));
        if(_nodes.Count!=348 || _heroTrees.Count!=192 || _nodes.Values.Any(n=>n.MaxLevel<1 || n.Prerequisites.Any(p=>!_nodes.TryGetValue(p,out var parent) || parent.Tree!=n.Tree)))throw new InvalidDataException("Original normal catalogue graph differs");
        var visited=new HashSet<int>();var visiting=new HashSet<int>();
        foreach(var id in _nodes.Keys)Walk(id);
        void Walk(int id)
        {
            if(visited.Contains(id))return;
            if(!visiting.Add(id))throw new InvalidDataException("Original normal talent prerequisites are cyclic");
            foreach(var parent in _nodes[id].Prerequisites)Walk(parent);
            visiting.Remove(id);visited.Add(id);
        }
    }
    public static NativeNormalTalentRules Restore(string json,string originalDataPath,string nativeReadPath)=>new(json,originalDataPath,nativeReadPath,true);
    public bool IsAllowed(int hero,int talent)=>_heroTrees.TryGetValue(hero,out var trees) && _nodes.TryGetValue(talent,out var node) && trees.Contains(node.Tree);
    public NativeHeroDocument Upgrade(NativeHeroDocument before,NativeNormalTalentRequest request,NativeHeroDocumentCodec codec)
    {
        if(codec.Validate(before.Json,before.RealmSchema)!=before)throw new InvalidDataException("Talent input hero metadata differs");
        if(before.HeroId!=request.HeroId || before.RealmSchema!=0 || !IsAllowed(before.HeroId,request.TalentId))throw new NativeTalentUnavailableException("Talent is outside the owned hero's original normal trees");
        var state=JsonNode.Parse(before.Json)!.AsObject();
        if(state["Locked"]?.GetValue<bool>()!=false || state["State"]?.GetValue<int>()!=1)throw new NativeTalentUnavailableException("Playable normal hero state is unavailable");
        var pages=state["Pages"]?.AsArray()??throw new InvalidDataException("Owned normal talent pages missing");
        if(pages.Count!=3 || !pages.Select(p=>p!["PageIdx"]!.GetValue<int>()).Order().SequenceEqual(new[]{0,1,2}))throw new NativeTalentUnavailableException("Original three normal talent pages required");
        var earned=state["TalentPoints"]!.GetValue<int>();var target=request.PageIdx??state["CurrentPage"]!.GetValue<int>();
        Dictionary<int,int>? selected=null;JsonArray? entries=null;
        foreach(var page in pages)
        {
            var talents=page!["Talents"]!.AsArray();var levels=talents.ToDictionary(t=>t!["Id"]!.GetValue<int>(),t=>t!["Level"]!.GetValue<int>());
            foreach(var pair in levels)
            {
                if(!IsAllowed(before.HeroId,pair.Key) || pair.Value>_nodes[pair.Key].MaxLevel || _nodes[pair.Key].Prerequisites.Any(p=>levels.GetValueOrDefault(p)<_nodes[p].MaxLevel))
                    throw new InvalidDataException("Stored talent allocation violates its original tree/cap/prerequisites");
            }
            if(levels.Values.Sum()>earned)throw new InvalidDataException("Stored talent page exceeds earned point budget");
            if(page["PageIdx"]!.GetValue<int>()==target){selected=levels;entries=talents;}
        }
        if(selected is null || entries is null)throw new NativeTalentUnavailableException("Requested normal page is absent");
        var node=_nodes[request.TalentId];var level=selected.GetValueOrDefault(node.Id);
        if(level>=node.MaxLevel)throw new NativeTalentUnavailableException("Original talent maximum reached");
        if(node.Prerequisites.Any(p=>selected.GetValueOrDefault(p)<_nodes[p].MaxLevel))throw new NativeTalentUnavailableException("All original predecessor nodes must be at their maximum");
        if(earned-selected.Values.Sum()<1)throw new NativeTalentInsufficientPointsException();
        if(level==0)entries.Add(new JsonObject{{"Id",node.Id},{"Level",1}});
        else entries.Single(t=>t!["Id"]!.GetValue<int>()==node.Id)!["Level"]=checked(level+1);
        return codec.Validate(state.ToJsonString(),before.RealmSchema);
    }
}
public sealed record NativeNormalTalentNode(int Id,int NodeId,int Tree,int MaxLevel,IReadOnlyList<int> Prerequisites);
public sealed record NativeNormalTalentRequest
{
    public int HeroId {get;}
    public int TalentId {get;}
    public int? PageIdx {get;}
    public string Json {get;}
    public string Sha256 {get;}
    public NativeNormalTalentRequest(int heroId,int talentId,int? pageIdx)
    {
        if(heroId<1 || talentId<1 || pageIdx is <0 or >2)throw new ArgumentOutOfRangeException(nameof(heroId),"Positive original IDs and optional normal page0..2 required");
        HeroId=heroId;TalentId=talentId;PageIdx=pageIdx;
        Json=pageIdx.HasValue?$"{{\"Id\":{heroId},\"PageIdx\":{pageIdx.Value},\"TalentId\":{talentId}}}":$"{{\"Id\":{heroId},\"TalentId\":{talentId}}}";
        Sha256=NativeItemDocumentCodec.Hash(Json);
    }
    public static NativeNormalTalentRequest Restore(string json)
    {
        using var d=JsonDocument.Parse(json);var r=d.RootElement;
        if(r.ValueKind!=JsonValueKind.Object)throw new InvalidDataException("Original single talent request must be an object");
        var names=r.EnumerateObject().Select(p=>p.Name).ToArray();
        if(names.Distinct().Count()!=names.Length || !names.Contains("Id") || !names.Contains("TalentId") || names.Except(new[]{"Id","TalentId","PageIdx"}).Any())throw new InvalidDataException("Unknown or duplicate original normal request fields");
        return new(r.GetProperty("Id").GetInt32(),r.GetProperty("TalentId").GetInt32(),r.TryGetProperty("PageIdx",out var page)?page.GetInt32():null);
    }
}
