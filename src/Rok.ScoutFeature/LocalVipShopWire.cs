using Rok.CityUpgradeV286;

// Wire of local-item-shop-v1 and local-vip-shop-v1 (docs/local-rules/vip-shop.md).
// Original client contract, client 1.1.12.20 (Lua constants only):
//  - ShopHandler: ApiShopExtListReq (107) -> ApiShopExtListAck (108) List[ShopExt];
//    the client merges rows of its own Schema into shop_shop (SaleData).
//  - VipHandler.ClaimDaily: ApiVipGiftGetReq (8601) has no payload and waits
//    for ApiCommAck{Api=8601}; the VIP UI finishes its opening animation and
//    shows rewards in that callback. ApiVipNtf carries the claim time (ms).
//  - ApiVipShopDetailReq (8603) -> 8604; UIObjectVIPShop.Buy sends
//    ApiVipShopBuyReq{SlotId,Type,SubType,Amount} (8605) and on success calls
//    DecVipShopItem; ApiVipShopItemNtf (8606) is never sent (empty handler).
//  - ApiVipRouletteInfoReq (8607) -> 8608 {FreeClaimed,Slots,Price};
//    ApiVipRouletteRollReq{Times,Free} (8609) -> 8610 {Result=slot ids}.
//  - ApiVipBlackMarketDetailReq (8611) -> 8612 {Items,NextRefreshTime};
//    ApiVipBlackMarketBuyReq{Id,Count} (8613); 8614 sets Num per Id.
public sealed class LocalVipShopWire(VersionedProtocolAdapter protocol,CityUpgradeStore cities,LocalVipWire vip)
{
    public const int ShopExtListReq=107,VipGiftGetReq=8601,ShopDetailReq=8603,ShopBuyReq=8605,RouletteInfoReq=8607,RouletteRollReq=8609,
        BlackMarketDetailReq=8611,BlackMarketBuyReq=8613;
    public bool Handles(int api)=>api==ShopExtListReq?LocalShopRules.ItemShopExtList:
        cities.VipShopEnabled && api is VipGiftGetReq or ShopDetailReq or ShopBuyReq or RouletteInfoReq or RouletteRollReq or BlackMarketDetailReq or BlackMarketBuyReq;
    public static bool IsList(int api)=>api is ShopExtListReq or ShopDetailReq or RouletteInfoReq or BlackMarketDetailReq;
    public byte[] Ack(int api,object code)=>protocol.Frame("ApiCommAck",new Dictionary<string,object?>{["Api"]=api,["Code"]=code});
    private static (long Account,long Character) Owner(INativeGameStore? actor)
    {
        if(actor is not PostgresNativeGameStore || !long.TryParse(actor.AppUid,out var account) || account<=0 || actor.PlayerId<=1_000_000)
            throw new UnauthorizedAccessException("Authenticated original VIP shop actor required");
        return(account,checked(actor.PlayerId-1_000_000));
    }
    private static long? Number(VersionedProtocolAdapter.GatewayFrame request,string name)=>
        request.Fields?.GetValueOrDefault(name) switch{int i=>i,long l=>l,_=>null};
    private static bool Clean(VersionedProtocolAdapter.GatewayFrame request)=>request.PayloadFullyKnown && !request.PayloadHasDuplicateScalars && request.Fields is not null;
    public byte[] ShopExtList()=>protocol.Frame("ApiShopExtListAck",new Dictionary<string,object?>
        {["List"]=LocalShopRules.ItemShop!.ExtList.Cast<object>().ToArray()});
    // Lists answer directly; Execute performs the state-changing requests.
    public byte[] List(VersionedProtocolAdapter.GatewayFrame request,INativeGameStore? actor)
    {
        if(request.ApiId==ShopExtListReq)return ShopExtList();
        var owner=Owner(actor);
        return request.ApiId switch
        {
            ShopDetailReq=>protocol.Frame("ApiVipShopDetailAck",cities.VipShopDetail(owner.Account,owner.Character)),
            RouletteInfoReq=>protocol.Frame("ApiVipRouletteInfoAck",cities.RouletteInfo(owner.Account,owner.Character)),
            BlackMarketDetailReq=>protocol.Frame("ApiVipBlackMarketDetailAck",cities.BlackMarketDetail(owner.Account,owner.Character)),
            _=>throw new InvalidOperationException("Not a VIP shop list request")
        };
    }
    private byte[] Resources(LocalVipShopTerms terms)=>terms.Resources.Length==0?[]:protocol.Frame("ApiResourceNtf",new Dictionary<string,object?>
        {["Res"]=terms.Resources.Select(r=>(object)new Dictionary<string,object?>{["Type"]=r.Type,["Value"]=r.After}).ToArray()});
    private byte[] State(LocalVipShopResult result,long now)=>result.Vip is null?[]:vip.StateFrames(result.Vip,now,result.Shop);
    // Before: committed balances; the caller then writes the item events; After: state and acknowledgement.
    public (byte[]? Denial,byte[]? Before,byte[]? After,LocalVipShopResult? Result) Execute(VersionedProtocolAdapter.GatewayFrame request,INativeGameStore? actor,string key,bool itemsDeliverable)
    {
        var owner=Owner(actor);var now=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        switch(request.ApiId)
        {
            case VipGiftGetReq:
            {
                if(!itemsDeliverable)return(Ack(VipGiftGetReq,8),null,null,null);
                var claim=cities.ClaimFreeVipChest(owner.Account,owner.Character,key);
                if(!claim.Success)return(State(claim,now).Concat(Ack(VipGiftGetReq,8)).ToArray(),null,null,claim);
                return(null,Resources(claim.Terms!),State(claim,now).Concat(Ack(VipGiftGetReq,1)).ToArray(),claim);
            }
            case ShopBuyReq:
            {
                if(!Clean(request) || Number(request,"SlotId") is not long slot || Number(request,"Type") is not long type ||
                   Number(request,"SubType") is not long subType || Number(request,"Amount") is not long amount)return(Ack(ShopBuyReq,4),null,null,null);
                if(!itemsDeliverable)return(Ack(ShopBuyReq,8),null,null,null);
                var buy=cities.BuyVipShopSlot(owner.Account,owner.Character,(int)slot,(int)type,(int)subType,amount,key);
                // Original UIObjectVIPShop opens GemLacked on GsResNotEnough (schema value 110).
                if(!buy.Success)return(Ack(ShopBuyReq,buy.Reason=="insufficient-gems"?"GsResNotEnough":8),null,null,buy);
                return(null,Resources(buy.Terms!),Ack(ShopBuyReq,1),buy);
            }
            case BlackMarketBuyReq:
            {
                if(!Clean(request) || Number(request,"Id") is not long id || Number(request,"Count") is not long count)return(Ack(BlackMarketBuyReq,4),null,null,null);
                if(!itemsDeliverable)return(Ack(BlackMarketBuyReq,8),null,null,null);
                var buy=cities.BuyBlackMarketOffer(owner.Account,owner.Character,(int)id,count,key);
                if(!buy.Success)return(Ack(BlackMarketBuyReq,buy.Reason=="insufficient-special-points"?"GsResNotEnough":8),null,null,buy);
                var offer=LocalVipShopRules.Current!.Offers(owner.Character,buy.Terms!.PeriodMs).Single(o=>o.Id==id);
                var itemNtf=protocol.Frame("ApiVipBlackMarketItemNtf",new Dictionary<string,object?>
                    {["Items"]=new object[]{CityUpgradeStore.BlackMarketItem(offer,RemainingAfter(owner,offer))}});
                return(null,vip.SpecialPoints(buy.Shop!.SpecialPoints),itemNtf.Concat(Ack(BlackMarketBuyReq,1)).ToArray(),buy);
            }
            case RouletteRollReq:
            {
                if(!Clean(request))return(Ack(RouletteRollReq,4),null,null,null);
                var times=(int)(Number(request,"Times")??0);var free=request.Fields!.GetValueOrDefault("Free") is true;
                var roll=cities.RollVipRoulette(owner.Account,owner.Character,times,free,key);
                if(!roll.Success)return(Ack(RouletteRollReq,8),null,null,roll);
                var ack=protocol.Frame("ApiVipRouletteRollAck",new Dictionary<string,object?>{["Result"]=roll.Terms!.Roulette.Cast<object>().ToArray()});
                return(null,null,State(roll,now).Concat(ack).ToArray(),roll);
            }
            default:throw new InvalidOperationException("Not a VIP shop command");
        }
    }
    private long RemainingAfter((long Account,long Character) owner,LocalBlackMarketOffer offer)
    {
        var detail=cities.BlackMarketDetail(owner.Account,owner.Character);
        return ((object[])detail["Items"]!).Cast<Dictionary<string,object?>>().Where(i=>i["Id"] is int id && id==offer.Id).Select(i=>(long)i["Num"]!).DefaultIfEmpty(0).Single();
    }
}
