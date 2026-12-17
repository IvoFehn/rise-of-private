using System.Text.Json;
using System.Text.Json.Nodes;
using Rok.Inventory;
using Rok.Persistence;

namespace Rok.Progression;

// Payment intent follows the original confirmation's one reset item / shop
// price. Complete original server economics remain unaccepted. Unsupported
// stale-intent, no-op and raw expiry cases cannot silently become free actions.
public sealed class NativeTalentPageRules
{
    public const string Source = "native-talent-page-action-v1";
    public const string PriceProofSha = "0015e937b7d8a77a42e9904a26b5961a83ef07b7ea8cb556c31779b702a99582";
    public const string ProjectionProofSha = "e62462fa8ac933bf42c1c8574be21200317298a67eec790e75b3fab989027767";
    public string Revision { get; }
    public string Json { get; }
    public string Sha256 { get; }
    private readonly NativeTalentPageProjection _projection;
    public NativeTalentPageRules(string config,string original,string native,string staticPath,string confirm,string price,string projection)
        :this(File.ReadAllText(config),original,native,staticPath,confirm,price,projection,true) { }
    private NativeTalentPageRules(string json,string original,string native,string staticPath,string confirm,string price,string projection,bool snapshot)
    {
        Json=NativeHeroXpRules.Canonical(json);Sha256=NativeItemDocumentCodec.Hash(Json);
        using var d=JsonDocument.Parse(Json);var root=d.RootElement;Revision=root.GetProperty("revision").GetString()!;
        if((Revision!="staged-native-talent-pages-v1" && !NativeSkillConfigurationAdmission.IsSkillRevision(Revision)) || root.GetProperty("clientBuild").GetString()!="1.1.12.20")throw new InvalidDataException("Explicit original page action revision/build required");
        if(NativeSkillConfigurationAdmission.IsSkillRevision(Revision))NativeSkillConfigurationAdmission.Require(Json);
        var settings=root.GetProperty("heroPageActions");
        var fields=new[]{"scope","resetItemId","resetItemCount","purchaseGemCost","sourceStaticContractSha256","sourceConfirmationContractSha256","sourceNativePriceSha256","sourceProjectionSha256","originalServerPaymentRuleFullyKnown","samePageSwitch","emptyPageReset","remoteOwnership","namePolicy"};
        if(!settings.EnumerateObject().Select(p=>p.Name).Order().SequenceEqual(fields.Order()) ||
            settings.GetProperty("scope").GetString()!="normal-owned-page-actions-client-contract-derived" ||
            settings.GetProperty("resetItemId").GetInt32()!=131 || settings.GetProperty("resetItemCount").GetInt32()!=1 || settings.GetProperty("purchaseGemCost").GetInt64()!=1000 ||
            settings.GetProperty("sourceStaticContractSha256").GetString()!=NativeTalentPageProjection.StaticContractSha ||
            settings.GetProperty("sourceConfirmationContractSha256").GetString()!=NativeTalentPageProjection.ConfirmationContractSha ||
            settings.GetProperty("sourceNativePriceSha256").GetString()!=PriceProofSha || settings.GetProperty("sourceProjectionSha256").GetString()!=ProjectionProofSha ||
            settings.GetProperty("originalServerPaymentRuleFullyKnown").GetBoolean() ||
            new[]{"samePageSwitch","emptyPageReset","remoteOwnership"}.Any(k=>settings.GetProperty(k).GetString()!="unverified-unavailable") ||
            settings.GetProperty("namePolicy").GetString()!="original-talent-callback-preserves-name;server-policy-unverified")
            throw new InvalidDataException("Only exact evidenced original displayed page defaults admitted; override requires native content gate");
        if(NativeItemDocumentCodec.Hash(File.ReadAllBytes(price))!=PriceProofSha || NativeItemDocumentCodec.Hash(File.ReadAllBytes(projection))!=ProjectionProofSha)
            throw new InvalidDataException("Original price/projection proof changed");
        using var p=JsonDocument.Parse(File.ReadAllBytes(price));using var q=JsonDocument.Parse(File.ReadAllBytes(projection));
        if(!p.RootElement.GetProperty("verified").GetBoolean() || !p.RootElement.GetProperty("nativeShopPriceQueryAccepted").GetBoolean() || p.RootElement.GetProperty("actualRuntimePrice").GetInt32()!=1000 ||
            !q.RootElement.GetProperty("verified").GetBoolean() || !q.RootElement.GetProperty("originalHeroStateProjectionImplemented").GetBoolean())throw new InvalidDataException("Accepted original price and pure projection required");
        _projection=new(staticPath,confirm,NativeNormalTalentRules.Restore(Json,original,native));
    }
    public static NativeTalentPageRules Restore(string json,string original,string native,string staticPath,string confirm,string price,string projection)=>new(json,original,native,staticPath,confirm,price,projection,true);
    public NativeTalentPagePlan Plan(NativeHeroDocument before,NativeTalentPageCommand request,NativeItemDocument? item,long gems,NativeHeroDocumentCodec heroes,NativeItemDocumentCodec items)
    {
        if(gems<0)throw new InvalidDataException("Nonnegative owned gems required");
        var projected=_projection.Project(before,request,heroes);var payment=new NativeTalentPagePayment("none",gems,gems,item,null,0,0);
        using var d=JsonDocument.Parse(before.Json);var state=d.RootElement;
        if(request.Api==394)
        {
            if(request.Name!.Contains('\0'))throw new NativeTalentPageUnavailableException("PostgreSQL jsonb cannot represent a NUL name; original server name policy remains unverified");
            payment=payment with{ItemBefore=null};
        }
        else
        {
            if(request.Api==376 && !state.GetProperty("Pages").EnumerateArray().Single(p=>p.GetProperty("PageIdx").GetInt32()==projected.ResolvedPageIdx).GetProperty("Talents").EnumerateArray().Any())
                throw new NativeTalentPageUnavailableException("Empty reset original server semantics unavailable");
            if(request.Api==377 && state.GetProperty("CurrentPage").GetInt32()==projected.ResolvedPageIdx)
                throw new NativeTalentPageUnavailableException("Same-page switch original server semantics unavailable");
            if(item is not null && (items.ValidateInfo(item.Json)!=item || item.Id!=131))throw new InvalidDataException("Exact owned reset item required");
            if(item?.Expire is not null)throw new NativeTalentPageUnavailableException("Raw expiry consumption policy unavailable");
            if(request.Buy==true)
            {
                if(item?.Count>0)throw new NativeTalentPageUnavailableException("Original dialog would use owned item; stale purchase intent is unadmitted");
                if(gems<1000)throw new NativeTalentPageInsufficientGemsException();
                payment=payment with{Kind="gems",GemsAfter=checked(gems-1000),GemCost=1000};
            }
            else
            {
                if(item is null || item.Count<1)throw new NativeTalentPageInsufficientItemsException();
                payment=payment with{Kind="item",ItemAfter=items.ValidateInfo($"{{\"Id\":131,\"Cnt\":{checked(item.Count-1)}}}"),ItemCost=1};
            }
        }
        return new(projected.Hero,payment);
    }
}
public sealed record NativeTalentPagePlan(NativeHeroDocument Hero,NativeTalentPagePayment Payment);
public sealed record NativeTalentPagePayment(string Kind,long GemsBefore,long GemsAfter,NativeItemDocument? ItemBefore,NativeItemDocument? ItemAfter,int ItemCost,long GemCost)
{
    public string Json=>NativeHeroXpRules.Canonical(new JsonObject{
        ["Kind"]=Kind,["GemsBefore"]=GemsBefore,["GemsAfter"]=GemsAfter,["ItemCost"]=ItemCost,["GemCost"]=GemCost,
        ["ItemBefore"]=ItemBefore is null?new JsonArray():new JsonArray(JsonNode.Parse(ItemBefore.Json)),
        ["ItemAfter"]=ItemAfter is null?new JsonArray():new JsonArray(JsonNode.Parse(ItemAfter.Json))}.ToJsonString());
}
public sealed class NativeTalentPageUnavailableException(string message):InvalidOperationException(message);
public sealed class NativeTalentPageInsufficientItemsException():InvalidOperationException("Owned reset item131 insufficient");
public sealed class NativeTalentPageInsufficientGemsException():InvalidOperationException("Owned gems insufficient");
public sealed class NativeTalentPageRevisionConflictException():InvalidOperationException("Page input revision/balance changed");
public sealed class NativeTalentPageOperationConflictException():InvalidOperationException("Page command identity changed");
