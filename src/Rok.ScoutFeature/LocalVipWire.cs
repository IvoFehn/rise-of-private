using System.Text.Json;
using Rok.CityUpgradeV286;

// local-vip-v1 wire. Original client contract (VipHandler, client 1.1.12.20):
//  - ApiVipNtf (8600) carries level/points; LastFreePointGet and
//    LastFreeGiftGetTime are milliseconds; a claim is offered when the value is
//    before today's UTC midnight.
//  - ApiVipFreePointGetReq (8602) has no payload. VipHandler.ClaimPoint registers a
//    callback without an Ack name, so NetMessageMgr resolves it only through
//    ApiCommAck{Api=8602}; the callback (any Code) opens VIPNotice and clears
//    UIObjectVIPMainPage.m_isOpeningBox. Unanswered, the request times out.
//    The client sends it only while VipData.CanGetFreePoint (LastFreePointGet
//    before today's UTC midnight) and only from the chest button Top/btn_Chest.
//  - VIP point items are used through ApiUseItemReq (100) {Id,Cnt}.
// Without local-vip-shop-v1 the daily VIP chest (8601) is not offered:
// LastFreeGiftGetTime is sent as "now" (own presentation rule). With it, the
// chest time, NormalPoint and the SVIP flags come from the VIP shop state
// (docs/local-rules/vip-shop.md).
public sealed class LocalVipWire(VersionedProtocolAdapter protocol,CityUpgradeStore cities)
{
    public const int UseItemReq=100,VipFreePointGetReq=8602;
    public bool Enabled=>cities.VipEnabled;
    private static (long Account,long Character) Owner(INativeGameStore? actor)
    {
        if(actor is not PostgresNativeGameStore || !long.TryParse(actor.AppUid,out var account) || account<=0 || actor.PlayerId<=1_000_000)
            throw new UnauthorizedAccessException("Authenticated original VIP actor required");
        return(account,checked(actor.PlayerId-1_000_000));
    }
    public byte[] Notification(LocalVipState state,long nowMs,LocalVipShopState? shop=null)
    {
        var rules=LocalShopRules.VipRules!;var vipShop=LocalVipShopRules.Current;
        // Own rule: SVIP (vip_VIP.BlackMarketUnlock) opens black market and wheel;
        // ExtraAvailable is the flag the original VipHandler keeps as SVipIsOn.
        var svip=vipShop is not null && shop is not null && vipShop.SvipActive(state.Points);
        var today=nowMs-nowMs%86_400_000;
        return protocol.Frame("ApiVipNtf",new Dictionary<string,object?>
        {
            ["VipLevel"]=rules.LevelFor(state.Points).Level,["VipExp"]=state.Points,
            ["LastFreeGiftGetTime"]=vipShop is {FreeChest:true} && shop is not null?shop.LastFreeChestMs:nowMs,
            ["LastVipGiftGetTime"]=0L,["ContinuousLogin"]=state.ConsecutiveDays,["LastFreePointGet"]=state.LastFreePointMs,
            ["Show"]=true,["HideAsGift"]=false,["NormalPoint"]=svip?vipShop!.NormalPoints(state.Points,shop!.NormalSpent):0L,
            ["ExtraAvailable"]=svip,["BlackMarketOpen"]=svip && vipShop!.BlackMarketEnabled,
            ["FreeRouletteChance"]=svip && vipShop!.RouletteEnabled && vipShop.RouletteFreeDaily && shop!.LastFreeRouletteMs<today,
            ["BlackMarketUpdated"]=false
        });
    }
    // ApiVipNtf, then under local-vip-shop-v1 the "vip" BuffNtf group (only while
    // LocalBuffs applies it) and the SVIP coin balance (ResType VIPSpecialPoint 15).
    public byte[] StateFrames(LocalVipState state,long nowMs,LocalVipShopState? shop)
    {
        var frames=new List<byte>(Notification(state,nowMs,shop));
        if(LocalVipShopRules.Current is not {} vipShop)return frames.ToArray();
        if(vipShop.BuffsEnabled && Rok.Persistence.LocalBuffs.Current is not null)
            frames.AddRange(protocol.Frame("ApiBuffNtf",new Dictionary<string,object?>
                {["Key"]=LocalVipShopRules.BuffSourceKey,["Buff"]=new Dictionary<string,object?>{["Nodes"]=vipShop.BuffNodes(state.Points)}}));
        if(shop is not null)frames.AddRange(SpecialPoints(shop.SpecialPoints));
        return frames.ToArray();
    }
    public byte[] SpecialPoints(long value)=>protocol.Frame("ApiResourceNtf",new Dictionary<string,object?>
        {["Res"]=new object[]{new Dictionary<string,object?>{["Type"]=LocalVipShopRules.SpecialPointCurrency,["Value"]=value}}});
    private LocalVipShopState? Shop((long Account,long Character) owner)=>cities.VipShopEnabled?cities.VipShopSnapshot(owner.Account,owner.Character).Shop:null;
    public byte[] Login(INativeGameStore? actor)
    {
        var owner=Owner(actor);
        var state=cities.VipLogin(owner.Account,owner.Character);
        return StateFrames(state,DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),Shop(owner));
    }
    // VIP point item use is recognized only for the original OpType 23 items.
    public static int? VipItem(VersionedProtocolAdapter.GatewayFrame request,out long count)
    {
        count=0;
        if(request.ApiId!=UseItemReq || !request.PayloadFullyKnown || request.PayloadHasDuplicateScalars || request.Fields is not {} f ||
           !f.Keys.Order().SequenceEqual(new[]{"Cnt","Id"}) || f["Id"] is not int id || LocalShopRules.VipRules?.PointItems.ContainsKey(id)!=true)return null;
        count=f["Cnt"] switch{long l=>l,int i=>i,_=>0};
        return id;
    }
    public bool Handles(VersionedProtocolAdapter.GatewayFrame request)=>Enabled &&
        (request.ApiId==VipFreePointGetReq || VipItem(request,out _) is not null);
    public byte[] Ack(int api,int code)=>protocol.Frame("ApiCommAck",new Dictionary<string,object?>{["Api"]=api,["Code"]=code});
    public (byte[]? Denial,byte[]? After,LocalVipResult? Result) Execute(VersionedProtocolAdapter.GatewayFrame request,INativeGameStore? actor,string key,bool itemsDeliverable)
    {
        var owner=Owner(actor);var now=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if(request.ApiId==VipFreePointGetReq)
        {
            var claim=cities.ClaimVipDailyPoints(owner.Account,owner.Character,key);
            // State first (CanGetFreePoint false, new VipExp), then the CommAck that resolves the
            // client callback. A refusal keeps the state unchanged and answers Code 8 (local code).
            if(claim.State is null)return(Ack(request.ApiId,8),null,claim);
            return(null,StateFrames(claim.State,now,Shop(owner)).Concat(Ack(request.ApiId,claim.Success?1:8)).ToArray(),claim);
        }
        if(VipItem(request,out var count) is not int item)return(Ack(request.ApiId,4),null,null);
        if(!itemsDeliverable)return(Ack(request.ApiId,8),null,null);
        var result=cities.UseVipPointItems(owner.Account,owner.Character,item,count,key);
        if(!result.Success || result.State is null)return(Ack(request.ApiId,8),null,result); // Local denial; original codes unknown.
        // Item update (by the caller) precedes VIP state and the success acknowledgement.
        return(null,StateFrames(result.State,now,Shop(owner)).Concat(Ack(request.ApiId,1)).ToArray(),result);
    }
}
