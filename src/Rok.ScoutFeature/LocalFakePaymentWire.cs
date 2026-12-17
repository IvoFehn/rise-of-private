using Rok.CityUpgradeV286;

// Original client purchase path (IAPHandler.Pay, client 1.1.12.20):
//   buy click -> ApiVoucherPayCheckReq{PkgId} (2137) -> callback on ApiVoucherPayCheckAck.
//   If CanUse and Vouchers is non-empty but no CN coin and no owned voucher
//   item (ItemSubID 1804) matches, the callback returns without calling the
//   payment SDK. local-fake-payment-v1 delivers the package at that request and
//   answers with such an acknowledgement; ApiIapArrivedNtf (2103) then makes the
//   client show the reward and refetch ApiIapReq (2101).
// ApiVoucherPayReq (2126) and ApiFreeIapPackGetReq (2124) are delivered the same
// way if the client ever sends them. Everything else stays unhandled.
public sealed class LocalFakePaymentWire(VersionedProtocolAdapter protocol,CityUpgradeStore cities)
{
    public const int IapReq=2101,VipIapReq=2104,FreeIapPackGetReq=2124,VoucherPayReq=2126,VoucherPayCheckReq=2137,SetDailyThemeReq=2127,GetDailyDetailReq=2128;
    public bool Handles(int api)=>cities.FakePaymentEnabled && (api is IapReq or FreeIapPackGetReq or VoucherPayReq or VoucherPayCheckReq ||
        api==VipIapReq && LocalShopRules.Catalog!.Policy.VipIapList || api is SetDailyThemeReq or GetDailyDetailReq && LocalShopRules.Catalog!.Daily is not null) ||
        LocalShopExtras.Current?.HandlesApi(api,cities.FakePaymentEnabled)==true; // local-shop-extras-v1: 521, 2109, 2111, 6585
    public static bool Grants(int api)=>api is FreeIapPackGetReq or VoucherPayReq or VoucherPayCheckReq or LocalShopExtras.CdKeyLoot or LocalShopExtras.CardDaily or
        LocalShopExtras.GrowthFund or LocalShopExtras.FirstPayReward;
    public byte[] Ack(int api,int code)=>protocol.Frame("ApiCommAck",new Dictionary<string,object?>{["Api"]=api,["Code"]=code});
    // ApiVoucherPayCheckAck that ends IAPHandler.Pay without the payment SDK (CanUse, no matching voucher).
    private byte[] NoPayment()=>protocol.Frame("ApiVoucherPayCheckAck",new Dictionary<string,object?>
        {["Vouchers"]=new object[]{new Dictionary<string,object?>{["VoucherId"]=0,["Cnt"]=0}},["CanUse"]=true});
    private static (long Account,long Character) Owner(INativeGameStore? actor)
    {
        if(actor is not PostgresNativeGameStore || !long.TryParse(actor.AppUid,out var account) || account<=0 || actor.PlayerId<=1_000_000)
            throw new UnauthorizedAccessException("Authenticated original purchase actor required");
        return(account,checked(actor.PlayerId-1_000_000));
    }
    public byte[] List(VersionedProtocolAdapter.GatewayFrame request,INativeGameStore? actor)
    {
        var owner=Owner(actor);
        if(request.ApiId==VipIapReq)return protocol.Frame("ApiVipIapAck",cities.VipIapList(owner.Account,owner.Character));
        // local-iap-daily-v1: GetRedCount (IAPHandler proto 102) reads DailyFreeGift.Opened for the daily tab, so the tab is
        // only offered together with ApiDailyFreeGiftNtf (local-events-v1 daily gift); without it the IapAck stays unchanged.
        var gift=LocalShopRules.Catalog?.Daily is not null && LocalEventService.Current is { } events && events.DailyGift(owner.Character) is { } g
            ?new LocalEventWire(protocol,events).DailyGift("ApiDailyFreeGiftNtf",g):null;
        if(request.ApiId==SetDailyThemeReq)
        {
            // IAPHandler proto 162 waits for CommAck; the page refreshes from ApiIapDailyDetailNtf (proto 84).
            var theme=request.Fields?.GetValueOrDefault("ThemeId") is int t?t:0;
            if(gift is null || !cities.SetIapDailyTheme(owner.Account,owner.Character,theme))return Ack(request.ApiId,4);
            return protocol.Frame("ApiIapDailyDetailNtf",cities.IapDaily(owner.Account,owner.Character)).Concat(Ack(request.ApiId,1)).ToArray();
        }
        if(request.ApiId==GetDailyDetailReq)
            return gift is null?Ack(request.ApiId,8):protocol.Frame("ApiIapGetDailyDetailAck",cities.IapDaily(owner.Account,owner.Character));
        var iap=cities.IapList(owner.Account,owner.Character,gift is not null);
        byte[] firstPay=[];
        if(LocalShopExtras.Current is { } extras)
        {
            // local-shop-extras-v1: growth fund, card tab, first-purchase flags; FirstPayNtf (only source of the first-pay tab).
            extras.PatchIapList(iap,owner.Character,LocalShopRules.Catalog!);
            if(extras.FirstPayNtf(owner.Character) is { } ntf)firstPay=protocol.Frame("ApiFirstPayNtf",ntf);
        }
        var list=protocol.Frame("ApiIapAck",iap);
        return (gift??[]).Concat(firstPay).Concat(list).ToArray();
    }
    public int? PackageId(VersionedProtocolAdapter.GatewayFrame request)
    {
        if(!request.PayloadFullyKnown || request.PayloadHasDuplicateScalars || request.Fields is not {} f)return null;
        var value=request.ApiId==VoucherPayCheckReq?f.GetValueOrDefault("PkgId"):f.GetValueOrDefault("PackageId");
        return value is int id && id>0?id:null;
    }
    // Before: absolute balances. After: arrival notification and acknowledgement.
    public (byte[]? Denial,byte[]? Before,byte[]? After,LocalIapGrantResult? Result) Grant(VersionedProtocolAdapter.GatewayFrame request,INativeGameStore? actor,string key,bool itemsDeliverable)
    {
        var owner=Owner(actor);
        if(LocalShopExtras.Current is { } extras && (request.ApiId is LocalShopExtras.CdKeyLoot or LocalShopExtras.CardDaily or LocalShopExtras.GrowthFund or LocalShopExtras.FirstPayReward ||
           request.ApiId==VoucherPayCheckReq && PackageId(request) is int own && extras.OwnsPackage(own)))
            return Extras(extras,request,actor,owner,key,itemsDeliverable);
        if(PackageId(request) is not int packageId)return(Ack(request.ApiId,4),null,null,null);
        // Item notifications need the bootstrapped item cursor of this connection.
        if(LocalShopRules.Catalog?.Find(packageId) is {} offered && offered.GrantItems.Length>0 && !itemsDeliverable)
            return(Ack(request.ApiId,8),null,null,null);

        var result=cities.GrantIapPackage(owner.Account,owner.Character,request.ApiId,packageId,key);
        if(!result.Success || result.Package is null)return(Ack(request.ApiId,8),null,null,result); // Local denial; original codes unknown.
        // local-alliance-ext-v1: {asgift,...} content becomes alliance gifts (after the committed purchase,
        // idempotent per purchase key); a gift failure never undoes the delivered purchase.
        if(!result.Replayed && LocalAllianceHooks.Purchased is {} purchased)
            try{purchased(owner.Character,result.Package,key);}
            catch(Exception error) when(error is InvalidDataException or InvalidOperationException or ArgumentException or Npgsql.NpgsqlException){}
        var before=protocol.Frame("ApiResourceNtf",((PostgresNativeGameStore)actor!).BuildingResources(owner.Character.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        var arrived=protocol.Frame("ApiIapArrivedNtf",new Dictionary<string,object?>
        {
            ["PackageId"]=packageId,["Theme"]=(int)result.Package.Row["Theme"].GetInt64(),
            ["Loots"]=LocalFakePaymentCatalog.GrantedLoots(result.Package),["FirstCharge"]=result.FirstPurchase
        });
        var ack=request.ApiId==VoucherPayCheckReq
            ?protocol.Frame("ApiVoucherPayCheckAck",new Dictionary<string,object?>
                {["Vouchers"]=new object[]{new Dictionary<string,object?>{["VoucherId"]=0,["Cnt"]=0}},["CanUse"]=true})
            :Ack(request.ApiId,1);
        // local-shop-extras-v1: the first purchase makes the first-purchase reward claimable (FirstPayNtf before the arrival).
        var firstPay=LocalShopExtras.Current?.FirstPayNtf(owner.Character) is { } fp?protocol.Frame("ApiFirstPayNtf",fp):[];
        return(null,before,firstPay.Concat(arrived).Concat(ack).ToArray(),result);
    }

    // local-shop-extras-v1 (LocalShopExtras.cs): gift codes, growth fund/card purchases and claims, first-purchase reward.
    // Before: absolute balances; the caller then writes the committed item events; After: state and the expected answer.
    private (byte[]? Denial,byte[]? Before,byte[]? After,LocalIapGrantResult? Result) Extras(LocalShopExtras extras,VersionedProtocolAdapter.GatewayFrame request,
        INativeGameStore? actor,(long Account,long Character) owner,string key,bool itemsDeliverable)
    {
        var f=request.Fields??new Dictionary<string,object?>();
        static int I(object? v)=>v switch{int i=>i,long l when l is >=int.MinValue and <=int.MaxValue=>(int)l,_=>0};
        byte[] Balances()=>protocol.Frame("ApiResourceNtf",((PostgresNativeGameStore)actor!).BuildingResources(owner.Character.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        LocalIapGrantResult Done(LocalShopExtrasResult r)=>new(true,r.Reason,null,r.Reward?.ItemEventId??0);
        if(!request.PayloadFullyKnown || request.PayloadHasDuplicateScalars)return(Ack(request.ApiId,4),null,null,null);
        switch(request.ApiId)
        {
            case LocalShopExtras.CdKeyLoot:
            {
                var r=extras.RedeemGiftCode(owner.Account,owner.Character,f.GetValueOrDefault("Cdkey") as string,itemsDeliverable);
                if(r.Code!=1)return(Ack(request.ApiId,r.Code),null,null,null); // CommAck: client "code wrong"
                var loots=r.Reason=="success"?extras.Settings.GiftCodes.First(c=>c.Code==((f.GetValueOrDefault("Cdkey") as string??"").Trim().ToUpperInvariant())).Loots:[];
                var ack=protocol.Frame("ApiCdKeyLootAck",new Dictionary<string,object?>{["Code"]=1,["Msg"]=r.Reason,
                    ["Loots"]=loots.Select(l=>(object)new Dictionary<string,object?>{["Type"]=l.Type,["SubType"]=l.SubType,["Value"]=l.Value}).ToArray()});
                if(r.Reason!="success")return(ack,null,null,null);
                return(null,Balances(),ack,Done(r));
            }
            case LocalShopExtras.GrowthFund:
            {
                var r=extras.ClaimFund(owner.Account,owner.Character,I(f.GetValueOrDefault("Lvl")));
                if(r.Code!=1)return(Ack(request.ApiId,r.Code),null,null,null); // CommAck: ignored by the client (no change)
                return(null,Balances(),protocol.Frame("ApiGetIapGrowthFundAck",extras.FundAck(owner.Character)),Done(r));
            }
            case LocalShopExtras.CardDaily:
            {
                var package=I(f.GetValueOrDefault("PackageId"));
                if(!itemsDeliverable)return(Ack(request.ApiId,8),null,null,null);
                var r=extras.ClaimCard(owner.Account,owner.Character,package);
                if(r.Code!=1)return(Ack(request.ApiId,r.Code),null,null,null);
                var ack=protocol.Frame("ApiGetIapCardDailyItemAck",new Dictionary<string,object?>{["PackageId"]=package,["CardClaimTime"]=extras.Rewards.NowMs,
                    ["Loots"]=new Dictionary<string,object?>{["Loots"]=extras.Cards[package].Daily.Select(l=>(object)new Dictionary<string,object?>{["Type"]=l.Type,["SubType"]=l.SubType,["Value"]=l.Value}).ToArray()}});
                // local-amber-card-v1: the Heliamber card pays into the season wallet, so its absolute balance (ResType 18) follows.
                var season=package==extras.AmberCardId && LocalLostLandResources.Wallet?.Balances(owner.Character) is {Count:>0} wallet
                    ?protocol.Frame("ApiResourceNtf",new Dictionary<string,object?>{["Res"]=wallet.Select(w=>(object)new Dictionary<string,object?>{["Type"]=w.Type,["Value"]=w.Value}).ToArray()}):[];
                return(null,Balances().Concat(season).ToArray(),ack,Done(r));
            }
            case LocalShopExtras.FirstPayReward:
            {
                if(!itemsDeliverable)return(Ack(request.ApiId,8),null,null,null);
                var r=extras.ClaimFirstPay(owner.Account,owner.Character,I(f.GetValueOrDefault("Level")));
                if(r.Code!=1)return(Ack(request.ApiId,r.Code),null,null,null);
                var ntf=extras.FirstPayNtf(owner.Character) is { } n?protocol.Frame("ApiFirstPayNtf",n):[];
                return(null,Balances(),ntf.Concat(Ack(request.ApiId,1)).ToArray(),Done(r));
            }
            default:
            {
                // ApiVoucherPayCheckReq for an own package (growth fund) or a card: free delivery, then the usual arrival.
                var package=PackageId(request)!.Value;
                if(!itemsDeliverable)return(Ack(request.ApiId,8),null,null,null);
                var r=extras.Cards.ContainsKey(package)?extras.BuyCard(owner.Account,owner.Character,package,key):extras.BuyFund(owner.Account,owner.Character,key);
                // local-amber-card-v1: a refused Heliamber card (stale tab after the season, sold out) answers like a delivery
                // without vouchers; IAPHandler.Pay starts the payment SDK on every acknowledgement without CanUse.
                if(r.Code!=1)return(package==extras.AmberCardId?NoPayment():Ack(request.ApiId,r.Code),null,null,null);
                var loots=extras.Cards.TryGetValue(package,out var card)?LocalFakePaymentCatalog.GrantedLoots(card.Package):new Dictionary<string,object?>{["Loots"]=Array.Empty<object>()};
                var firstPay=extras.FirstPayNtf(owner.Character) is { } fp?protocol.Frame("ApiFirstPayNtf",fp):[];
                var arrived=protocol.Frame("ApiIapArrivedNtf",new Dictionary<string,object?>{["PackageId"]=package,["Theme"]=0,["Loots"]=loots,["FirstCharge"]=false});
                return(null,Balances(),firstPay.Concat(arrived).Concat(NoPayment()).ToArray(),Done(r));
            }
        }
    }
}
