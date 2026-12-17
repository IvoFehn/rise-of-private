using System.Collections.ObjectModel;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Rok.GameRules;
using Rok.Inventory;
using Rok.Persistence;

namespace Rok.Progression;

// Historical revisions retain their strict within-level policy. A separate
// staged revision may calculate one exact threshold below the star cap.
// The gateway must retain its independently accepted policy until native gates.
public sealed class NativeHeroXpRules
{
    private readonly NativeHeroExperienceRules _original;
    private readonly bool _exactSingleThreshold;
    public string Revision {get;}
    public string Json {get;}
    public string Sha256 {get;}
    public NativeHeroXpRules(string globalRulesPath,string originalCatalogPath):this(File.ReadAllText(globalRulesPath),new NativeHeroExperienceRules(originalCatalogPath)){}
    private NativeHeroXpRules(string json,NativeHeroExperienceRules original)
    {
        _original=original;Json=Canonical(json);Sha256=NativeItemDocumentCodec.Hash(Json);
        using var parsed=JsonDocument.Parse(Json);var root=parsed.RootElement;
        if(root.GetProperty("clientBuild").GetString()!="1.1.12.20")throw new InvalidDataException("Exact original XP client build required");
        Revision=root.GetProperty("revision").GetString()!;
        if(string.IsNullOrWhiteSpace(Revision) || Revision.Length>128)throw new InvalidDataException("Explicit immutable global revision required");
        var xp=root.GetProperty("heroExperience");
        var names=new[]{"sourceCatalogSha256","withinLevelPolicy","levelTransitions","overflow","expiry"};
        if(xp.ValueKind!=JsonValueKind.Object || !xp.EnumerateObject().Select(p=>p.Name).Order().SequenceEqual(names.Order()) ||
           xp.GetProperty("sourceCatalogSha256").GetString()!=NativeHeroExperienceRules.OriginalCatalogSha256 ||
           xp.GetProperty("withinLevelPolicy").GetString()!="original-item-xp-strictly-below-next-level" ||
           new[]{"overflow","expiry"}.Any(k=>xp.GetProperty(k).GetString()!="unverified-unavailable") ||
           xp.GetProperty("levelTransitions").GetString() is not ("unverified-unavailable" or "staged-exact-single-threshold-below-cap-v1"))
            throw new InvalidDataException("Unsupported or unverified original XP policy/override");
        _exactSingleThreshold=xp.GetProperty("levelTransitions").GetString()=="staged-exact-single-threshold-below-cap-v1";
    }
    public static NativeHeroXpRules Restore(string json,string originalCatalogPath)=>new(json,new NativeHeroExperienceRules(originalCatalogPath));
    public bool IsOriginalExperienceItem(int id)=>_original.Items.Any(item=>item.Id==id);
    public NativeHeroDocument Advance(NativeHeroDocument before,NativeHeroXpRequest request,NativeHeroDocumentCodec codec,out long granted)
    {
        if(before.RealmSchema!=0)throw new NativeHeroXpUnavailableException("Original realm variant lacks a native XP selector gate");
        if(before.HeroId!=request.HeroId)throw new InvalidDataException("Original XP hero differs from owned document");
        using var parsed=JsonDocument.Parse(before.Json);var state=parsed.RootElement;
        var exp=state.GetProperty("Exp").GetInt64();var level=state.GetProperty("Level").GetInt32();
        // Battle/garrison and locked-state rules still require their own gates.
        if(state.GetProperty("Locked").GetBoolean() || state.GetProperty("State").GetInt32()!=1)
            throw new NativeHeroXpUnavailableException("Hero state has not been admitted for XP consumption");
        if(level>=_original.Star(before.Star).LevelLimit)throw new NativeHeroXpUnavailableException("Original level-cap action semantics unavailable");
        var next=_original.RequiredExperience(before.HeroId,level+1);
        if(exp<0 || exp>=next)throw new InvalidDataException("Owned XP already violates the original next-level threshold");
        granted=0;foreach(var item in request.Items)granted=checked(granted+checked(_original.Item(item.Id).Experience*item.Count));
        var afterExp=checked(exp+granted);
        var node=JsonNode.Parse(before.Json)!;
        if(afterExp>=next)
        {
            if(!_exactSingleThreshold || afterExp!=next || level+1>=_original.Star(before.Star).LevelLimit)
                throw new NativeHeroXpUnavailableException("This revision does not admit residual XP, multiple levels or cap transitions");
            var result=new NativeHeroExactLevelTransition(_original).Project(new(before.HeroId,level,exp,before.Star,state.GetProperty("TalentPoints").GetInt32(),granted));
            node["Level"]=result.Level;node["Exp"]=result.Experience;node["TalentPoints"]=result.TotalTalentPoints;
        }
        else node["Exp"]=afterExp;
        return codec.Validate(node.ToJsonString(),before.RealmSchema);
    }
    public static string Canonical(string json)
    {
        using var parsed=JsonDocument.Parse(json,new JsonDocumentOptions{MaxDepth=32});using var stream=new MemoryStream();
        using(var w=new Utf8JsonWriter(stream))Write(w,parsed.RootElement);return Encoding.UTF8.GetString(stream.ToArray());
        static void Write(Utf8JsonWriter w,JsonElement v)
        {
            if(v.ValueKind==JsonValueKind.Object)
            {
                var rows=v.EnumerateObject().ToArray();if(rows.Select(p=>p.Name).Distinct(StringComparer.Ordinal).Count()!=rows.Length)throw new InvalidDataException("Duplicate rule/request key");
                w.WriteStartObject();foreach(var p in rows.OrderBy(p=>p.Name,StringComparer.Ordinal)){w.WritePropertyName(p.Name);Write(w,p.Value);}w.WriteEndObject();
            }
            else if(v.ValueKind==JsonValueKind.Array){w.WriteStartArray();foreach(var x in v.EnumerateArray())Write(w,x);w.WriteEndArray();}
            else v.WriteTo(w);
        }
    }
}
public sealed class NativeHeroXpRequest
{
    public int HeroId {get;}
    public ReadOnlyCollection<NativeHeroXpCost> Items {get;}
    public string Json {get;}
    public string Sha256 {get;}
    public NativeHeroXpRequest(int heroId,int itemId,int itemCount,IEnumerable<NativeHeroXpCost>? batch=null)
    {
        if(heroId<=0)throw new ArgumentException("Original positive HeroId required");HeroId=heroId;
        var rows=batch?.ToArray()??[];var fields=new Dictionary<string,object?>{["HeroId"]=heroId,["ItemId"]=itemId,["ItemCnt"]=itemCount};
        if(rows.Length>0)
        {
            if(itemId!=0 || itemCount!=0)throw new ArgumentException("Original batch form requires explicit zero scalars");
            fields["Items"]=rows.OrderBy(x=>x.Id).Select(x=>new{ItemId=x.Id,ItemCnt=x.Count}).ToArray();
        }
        else rows=[new(itemId,itemCount)];
        if(rows.Length>7 || rows.Any(x=>x.Id<=0 || x.Count<=0) || rows.Select(x=>x.Id).Distinct().Count()!=rows.Length)throw new ArgumentException("Positive unique bounded original XP quantities required");
        Items=Array.AsReadOnly(rows.OrderBy(x=>x.Id).ToArray());Json=NativeHeroXpRules.Canonical(JsonSerializer.Serialize(fields));Sha256=NativeItemDocumentCodec.Hash(Json);
    }
    public static NativeHeroXpRequest Restore(string json)
    {
        var canonical=NativeHeroXpRules.Canonical(json);using var parsed=JsonDocument.Parse(canonical);var root=parsed.RootElement;
        var batch=root.TryGetProperty("Items",out var items)?items.EnumerateArray().Select(x=>new NativeHeroXpCost(x.GetProperty("ItemId").GetInt32(),x.GetProperty("ItemCnt").GetInt32())).ToArray():null;
        var r=new NativeHeroXpRequest(root.GetProperty("HeroId").GetInt32(),root.GetProperty("ItemId").GetInt32(),root.GetProperty("ItemCnt").GetInt32(),batch);
        if(canonical!=r.Json)throw new InvalidDataException("Unexpected original391 field/empty batch/shape");return r;
    }
}
public sealed record NativeHeroXpCost(int Id,int Count);
public sealed class NativeHeroXpUnavailableException(string message):Exception(message);
public sealed class NativeHeroXpInsufficientItemsException():Exception("Owned original XP-item quantity is insufficient");
public sealed class NativeHeroXpRevisionConflictException():Exception("Owned hero/inventory revision differs");
public sealed class NativeHeroXpOperationConflictException():Exception("Internal command identity already has different parameters");
