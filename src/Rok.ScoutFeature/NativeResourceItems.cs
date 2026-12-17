using System.Text.Json;
using Npgsql;
using Rok.Inventory;
using Rok.CityUpgradeV286;
using Rok.ProtocolInputs;

// Fixed AddRes items only. Choice boxes, timed/event items, capacity formulas
// and original denial codes are separate, unverified rules.
public sealed class NativeResourceItemRules
{
    public const string Revision="original-fixed-resource-items-r1";
    public bool Enabled {get;}
    public string PolicySha256 {get;}
    private readonly Dictionary<int,NativeResourceItemQuote> _effects=[];
    private readonly Dictionary<int,NativeShopQuote> _shops=[];
    public IReadOnlyCollection<NativeResourceItemQuote> Quotes=>_effects.Values;
    public NativeResourceItemRules(JsonElement config,VerifiedNativeRuleInput input)
    {
        Enabled=config.GetProperty("enabled").GetBoolean();
        if(config.GetProperty("revision").GetString()!=Revision ||
           config.GetProperty("catalogueSha256").GetString()!=input.CatalogSha256 ||
           config.GetProperty("schema").GetInt32()!=0 ||
           !config.GetProperty("itemIds").EnumerateArray().Select(v=>v.GetInt32()).SequenceEqual(Enumerable.Range(1,24)) ||
           !config.GetProperty("apis").EnumerateArray().Select(v=>v.GetInt32()).SequenceEqual(new[]{100,7993}) ||
           config.GetProperty("originalDenialMappingsAccepted").GetBoolean() ||
           config.GetProperty("overrides").GetArrayLength()!=0)
            throw new InvalidDataException("Exact sourced fixed-resource family policy required");
        PolicySha256=NativeItemDocumentCodec.Hash(NativeItemContinuationStore.Canonical(
            JsonSerializer.SerializeToElement(config.EnumerateObject().Where(p=>p.Name is not ("enabled" or "verification" or "source" or "scope")).ToDictionary(p=>p.Name,p=>p.Value))));
        var items=input.Table("items_items").ToDictionary(r=>r["ID"].GetInt32());
        foreach(var shop in input.Table("shop_shop",schemaZero:true))
        {
            var id=shop["ID"].GetInt32();if(id is <1 or >24)continue;
            var item=items[id];var type=item["Target"].GetInt32();var value=item["OpValue"].GetInt64();
            var level=item["uselevel"].GetInt32();var price=shop["RealPrice"].GetInt64();
            if(shop["InShop"].GetInt32()!=1 || shop["ShopPage"].GetInt32()!=2 ||
               shop["ItemID"].GetString()!=item["ItemID"].GetString() || shop["OriPrice"].GetInt64()!=price ||
               shop["Discount"].GetString()!="100%" || price<=0 ||
               item["Use"].GetInt32()!=1 || item["Item"].GetInt32()!=1 || item["OpType"].GetInt32()!=1 ||
               item["SubType"].GetInt32()!=2 || type!=(id-1)/6+1 || value<=0 ||
               level!=(type==4?10:type==3?4:1) ||
               new[]{"LastTime","MaxUseLimit","ChangeID","Version","Event","RedDot"}.Any(k=>item[k].GetInt64()!=0) ||
               item["ZoneX"].GetString()!="all" || item["ItemHide"].GetString()!="" || item["LimitedChannel"].GetString()!="")
                throw new InvalidDataException("Original fixed-resource item/shop row differs");
            string RowHash(Dictionary<string,JsonElement> row)=>NativeItemDocumentCodec.Hash(
                NativeItemContinuationStore.Canonical(JsonSerializer.SerializeToElement(row)));
            _effects.Add(id,new(id,item["ItemID"].GetString()!,type,value,level,input.CatalogSha256,RowHash(item),Revision,PolicySha256));
            // Keep the old purchase receipt shape immutable. Seconds is zero for
            // resources; the separately captured effect quote defines their use.
            _shops.Add(id,new(id,item["ItemID"].GetString()!,0,price,0,input.CatalogSha256,RowHash(shop),RowHash(item),Revision,PolicySha256));
        }
        if(_effects.Count!=24)throw new InvalidDataException("Complete fixed-resource family required");
    }
    public NativeResourceItemQuote Get(int id)=>_effects.TryGetValue(id,out var q)?q:throw new InvalidDataException("Unadmitted fixed-resource item");
    public NativeShopQuote Shop(int id)=>_shops.TryGetValue(id,out var q)?q:throw new InvalidDataException("Unadmitted resource shop item");
    public static string ResourceKind(int type)=>type switch {1=>"food",2=>"wood",3=>"stone",4=>"gold",_=>throw new InvalidDataException("Unadmitted resource type")};
}
public sealed record NativeResourceItemQuote(int ItemId,string ItemKey,int ResourceType,long UnitValue,int MinCityLevel,
    string CatalogueSha256,string ItemRowSha256,string Revision,string PolicySha256);
public sealed record NativeResourceSelection(NativeResourceItemQuote Quote,long Count);
public sealed record NativeResourceChange(int Type,long Before,long After);
public sealed record NativeResourceBalance(int Type,long Value);
public sealed record NativeResourceUseTerms(int Api,int CityLevel,NativeResourceSelection[] Items,NativeResourceChange[] Resources);
public sealed record NativeResourceUseResult(bool Success,string Reason,long ItemEventId=0,NativeResourceBalance[]? Resources=null,bool Replayed=false);

public sealed partial class NativeBuildingSpeedups
{
    public const string ResourceUseKind="original-fixed-resource-use-r1";
    public const string ResourceUseAuditKind="native_fixed_resource_use_r1";
    private readonly NativeResourceItemRules? _resourceItems;
    public bool ResourceItemsEnabled=>_resourceItems?.Enabled==true;
    internal NativeResourceItemQuote ResourceQuote(int id)=>_resourceItems?.Get(id)??throw new InvalidDataException("Fixed-resource rules absent");
    internal static string ResourceUseAudit(NativeItemContinuationCommand command)=>NativeItemContinuationStore.Canonical(
        JsonSerializer.SerializeToElement(new{command.OperationKey,
            CommandSha256=NativeItemDocumentCodec.Hash(NativeItemContinuationStore.Canonical(JsonSerializer.SerializeToElement(command))),
            command.CommittedMs,Api=command.Terms.GetProperty("Api").GetInt32()}));
    private void VerifyResourceCityLevel(NpgsqlConnection db,NpgsqlTransaction tx,NativeItemContinuationCommand command,int level)
    {
        var origin=_retained.RetainedCityHallLevel(command.CharacterId);
        if(level<origin)throw new InvalidDataException("Resource city level predates retained origin");
        if(level==origin)return;
        var jobs=new List<CityUpgradeJob>();
        using(var c=Cmd(db,tx,"SELECT "+CityUpgradeStore.JobColumns+" FROM native_city_upgrade_v286_jobs WHERE character_id=$1 AND account_id=$2 AND building_id='1' AND type=1 AND to_level>$3 AND to_level<=$4 ORDER BY to_level",
            command.CharacterId,command.AccountId,origin,level))
        using(var r=c.ExecuteReader())while(r.Read())jobs.Add(CityUpgradeStore.ReadJob(r));
        var proven=origin;
        foreach(var job in jobs)
        {
            CityUpgradeStore.ValidateCapturedTerms(_buildings,job);
            if(job.FromLevel!=proven || job.State!="completed" ||
               Scalar(db,tx,"SELECT completed_ms FROM native_city_upgrade_v286_jobs WHERE id=$1",job.Id) is not long completed ||
               completed>command.CommittedMs)
                throw new InvalidDataException("Resource prerequisite Hall completion absent at commit");
            proven=job.ToLevel;
        }
        if(proven!=level)throw new InvalidDataException("Resource city level has no completed source chain");
        // Validate owned current Hall plus all completion/power/outbox records;
        // later upgrades do not invalidate an earlier qualified consumption.
        VerifyCompletionChain(db,tx,jobs[0]);
    }
    private void VerifyResourceUse(NpgsqlConnection db,NpgsqlTransaction tx,NativeItemContinuationCommand command)
    {
        var terms=command.Terms.Deserialize<NativeResourceUseTerms>()??throw new InvalidDataException("Resource use terms absent");
        if(NativeItemContinuationStore.Canonical(JsonSerializer.SerializeToElement(terms))!=NativeItemContinuationStore.Canonical(command.Terms) ||
           terms.Items is null || terms.Resources is null || terms.Items.Length is <1 or >24 ||
           terms.Api is not (100 or 7993) || terms.Api==100 && terms.Items.Length!=1 ||
           terms.CityLevel<1 || command.Changes.Length!=terms.Items.Length ||
           terms.Items.Any(i=>i is null || i.Quote is null || i.Count<=0) ||
           !terms.Items.Select(i=>i.Quote.ItemId).SequenceEqual(terms.Items.Select(i=>i.Quote.ItemId).Distinct().Order()))
            throw new InvalidDataException("Exact fixed-resource use terms required");
        VerifyResourceCityLevel(db,tx,command,terms.CityLevel);
        var gains=new SortedDictionary<int,long>();
        for(var n=0;n<terms.Items.Length;n++)
        {
            var item=terms.Items[n];var q=ResourceQuote(item.Quote.ItemId);var change=command.Changes[n];
            if(item.Quote!=q || terms.CityLevel<q.MinCityLevel || change.Id!=q.ItemId ||
               change.Before<item.Count || change.After!=checked(change.Before-item.Count))
                throw new InvalidDataException("Sourced resource effect, level or stock differs");
            gains[q.ResourceType]=checked(gains.GetValueOrDefault(q.ResourceType)+checked(q.UnitValue*item.Count));
        }
        if(!terms.Resources.Select(r=>r.Type).SequenceEqual(gains.Keys) ||
           terms.Resources.Any(r=>r.Before<0 || r.After!=checked(r.Before+gains[r.Type])))
            throw new InvalidDataException("Exact resource credit differs");
        if((long)Scalar(db,tx,"SELECT count(*) FROM actions WHERE character_id=$1 AND kind=$2 AND detail=$3 AND created_at=$4",
            command.CharacterId,ResourceUseAuditKind,ResourceUseAudit(command),DateTimeOffset.FromUnixTimeMilliseconds(command.CommittedMs))! !=1)
            throw new InvalidDataException("Atomic resource credit audit absent or changed");
    }
}
