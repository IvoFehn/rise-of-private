using System.Text.Json;
using Npgsql;
using Rok.Inventory;
using Rok.ProtocolInputs;

// Original UIObjectShop sends the selected quantity and displays Count * RealPrice.
// Input text clamps at 9999; the original plus button has no such bound.
// No original server quantity limit or overflow error mapping is inferred.
public sealed class NativeShopPurchaseRules
{
    public const string Revision = "original-basic-speedup-shop-r2";
    public const string LegacyRevision = "original-basic-speedup-shop-r1";
    public string ActiveRevision { get; }
    public bool MultipleQuantities => ActiveRevision == Revision;
    public bool Enabled { get; }
    public string PolicySha256 { get; }
    private readonly Dictionary<int,NativeShopQuote> _quotes = [];
    private readonly Dictionary<int,NativeShopQuote> _legacyQuotes = [];
    public IReadOnlyCollection<NativeShopQuote> Quotes => _quotes.Values;
    public NativeShopPurchaseRules(JsonElement config,VerifiedNativeRuleInput input)
    {
        Enabled=config.GetProperty("enabled").GetBoolean();
        ActiveRevision=config.GetProperty("revision").GetString()!;
        var route=config.GetProperty("route").GetString();
        if(!((ActiveRevision==Revision && route=="original-shop-positive-quantity") ||
             (ActiveRevision==LegacyRevision && route=="original-buy-and-use-single-item")) ||
           config.GetProperty("catalogueSha256").GetString()!=input.CatalogSha256 ||
           config.GetProperty("schema").GetInt32()!=0 ||
           config.GetProperty("originalDenialMappingsAccepted").GetBoolean() ||
           config.GetProperty("overrides").GetArrayLength()!=0)
            throw new InvalidDataException("Explicit original shop purchase policy required");
        // Activation can be disabled without invalidating stored purchases.
        PolicySha256=NativeItemDocumentCodec.Hash(NativeItemContinuationStore.Canonical(
            JsonSerializer.SerializeToElement(config.EnumerateObject().Where(p=>p.Name!="enabled").ToDictionary(p=>p.Name,p=>p.Value))));
        // Reconstruct the exact old policy for immutable r1 receipts. Its known
        // digest prevents projecting changed configuration onto historical buys.
        var legacy=config.EnumerateObject().Where(p=>p.Name!="enabled").ToDictionary(p=>p.Name,p=>p.Value.Clone());
        legacy["revision"]=JsonSerializer.SerializeToElement(LegacyRevision);
        legacy["route"]=JsonSerializer.SerializeToElement("original-buy-and-use-single-item");
        var legacyHash=NativeItemDocumentCodec.Hash(NativeItemContinuationStore.Canonical(JsonSerializer.SerializeToElement(legacy)));
        if(legacyHash!="2ec7d225e50b366f1aae683f5eb8dc5ec5696d8be8727033492dc4f5df4d0f73")
            throw new InvalidDataException("Historical shop policy differs");
        var items=input.Table("items_items").ToDictionary(r=>r["ID"].GetInt32());
        foreach(var shop in input.Table("shop_shop",schemaZero:true))
        {
            var id=shop["ID"].GetInt32();
            if(id is <34 or >43)continue;
            var item=items[id];var price=shop["RealPrice"].GetInt64();
            if(shop["InShop"].GetInt32()!=1 || shop["ShopPage"].GetInt32()!=3 ||
               shop["ItemID"].GetString()!=item["ItemID"].GetString() ||
               shop["OriPrice"].GetInt64()!=price || shop["Discount"].GetString()!="100%" || price<=0 ||
               item["Item"].GetInt32()!=1 || item["OpType"].GetInt32()!=3 || item["SubType"].GetInt32()!=3 ||
               item["Target"].GetInt32()!=1 || item["LastTime"].GetInt64()!=0 ||
               item["LimitedChannel"].GetString()!="" || item["ItemHide"].GetString()!="")
                throw new InvalidDataException("Original basic speedup shop/item row differs");
            string RowHash(Dictionary<string,JsonElement> row)=>NativeItemDocumentCodec.Hash(
                NativeItemContinuationStore.Canonical(JsonSerializer.SerializeToElement(row)));
            _quotes.Add(id,new(id,item["ItemID"].GetString()!,0,price,item["OpValue"].GetInt64(),
                input.CatalogSha256,RowHash(shop),RowHash(item),ActiveRevision,PolicySha256));
            _legacyQuotes.Add(id,_quotes[id] with {Revision=LegacyRevision,PolicySha256=legacyHash});
        }
        if(_quotes.Count!=10)throw new InvalidDataException("Complete original basic speedup shop family required");
    }
    public NativeShopQuote ForReceipt(int id,string revision)=>revision==LegacyRevision
        ?(_legacyQuotes.TryGetValue(id,out var row)?row:throw new InvalidDataException("Historical shop item absent"))
        :revision==Revision && MultipleQuantities?Get(id):throw new InvalidDataException("Unknown purchase revision");
    public bool Has(int id)=>_quotes.ContainsKey(id);
    public NativeShopQuote Get(int id)=>_quotes.TryGetValue(id,out var row)?row:
        throw new InvalidDataException("Item is outside the sourced shop purchase route");
}
public sealed record NativeShopQuote(int ItemId,string ItemKey,int Schema,long UnitGems,long Seconds,
    string CatalogueSha256,string ShopRowSha256,string ItemRowSha256,string Revision,string PolicySha256);
public sealed record NativeShopPurchaseTerms(int Api,NativeShopQuote Quote,long Count,long TotalGems,long GemsBefore,long GemsAfter);
public sealed record NativeShopPurchaseResult(bool Success,string Reason,long ItemEventId=0,long Gems=0,bool Replayed=false);

public sealed partial class NativeBuildingSpeedups
{
    // Receipt shape is unchanged; quote revisions distinguish quantity rules.
    public const string PurchaseKind="original-basic-speedup-shop-purchase-r1";
    public const string PurchaseAuditKind="native_item_shop_purchase_r1";
    private readonly NativeShopPurchaseRules? _purchases;
    // local-item-shop-v1 adds every other Schema-0 shop row; the sourced
    // families (resources 1-24, basic speedups 34-43) keep their own quotes.
    public bool PurchasesEnabled=>_purchases?.Enabled==true || ResourceItemsEnabled || LocalShopRules.ItemShopPurchases;
    internal NativeShopQuote PurchaseQuote(int id)=>id is >=1 and <=24 && ResourceItemsEnabled?_resourceItems!.Shop(id):
        _purchases?.Enabled==true && _purchases.Has(id)?_purchases.Get(id):
        LocalShopRules.ItemShopPurchases && LocalShopRules.ItemShop!.Find(id) is {} local?local:
        _purchases?.Enabled==true?_purchases.Get(id):throw new InvalidDataException("Shop purchase rules disabled or absent");
    private NativeShopQuote PurchaseReceiptQuote(int id,string revision)=>revision==NativeResourceItemRules.Revision
        ?_resourceItems?.Shop(id)??throw new InvalidDataException("Historical resource purchase rules absent")
        :revision==LocalItemShopCatalog.Revision
        ?LocalShopRules.ItemShop?.Find(id)??throw new InvalidDataException("Local item shop catalogue absent")
        :_purchases?.ForReceipt(id,revision)??throw new InvalidDataException("Shop rules absent");
    internal static string PurchaseAudit(NativeItemContinuationCommand command)=>NativeItemContinuationStore.Canonical(
        JsonSerializer.SerializeToElement(new{command.OperationKey,
            CommandSha256=NativeItemDocumentCodec.Hash(NativeItemContinuationStore.Canonical(JsonSerializer.SerializeToElement(command))),
            command.CommittedMs,Api=101}));
    private void VerifyPurchase(NpgsqlConnection db,NpgsqlTransaction tx,NativeItemContinuationCommand command)
    {
        var terms=command.Terms.Deserialize<NativeShopPurchaseTerms>()??throw new InvalidDataException("Purchase terms absent");
        if(NativeItemContinuationStore.Canonical(JsonSerializer.SerializeToElement(terms))!=NativeItemContinuationStore.Canonical(command.Terms) ||
           terms.Quote is null || command.Changes.Length!=1 || terms.Api!=101 || terms.Count<=0 ||
           (terms.Quote.Revision==NativeShopPurchaseRules.LegacyRevision && terms.Count!=1))
            throw new InvalidDataException("Exact versioned original purchase terms required");
        var change=command.Changes[0];
        var quote=PurchaseReceiptQuote(change.Id,terms.Quote.Revision);
        var total=checked(quote.UnitGems*terms.Count);
        if(terms.Quote!=quote || change.After!=checked(change.Before+terms.Count) ||
           terms.TotalGems!=total || terms.GemsBefore<total ||
           terms.GemsAfter!=checked(terms.GemsBefore-total))
            throw new InvalidDataException("Sourced purchase price, count or payment differs");
        if((long)Scalar(db,tx,"SELECT count(*) FROM actions WHERE character_id=$1 AND kind=$2 AND detail=$3 AND created_at=$4",
            command.CharacterId,PurchaseAuditKind,PurchaseAudit(command),DateTimeOffset.FromUnixTimeMilliseconds(command.CommittedMs))! !=1)
            throw new InvalidDataException("Atomic purchase payment audit absent or changed");
    }
}
