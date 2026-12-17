using System.Collections;

// Own rule local-alliance-ext-v1: protocol side of alliance technique (2076-2086),
// warehouse/fund (2051-2055, 2088) and alliance gifts (2065-2075). Shapes follow the
// 1.1.12.20 descriptor and the original client callbacks (AllianceResearchHandler,
// AllianceGiftHandler, AllianceHandler warehouse protos); see docs/local-rules/alliance.md.
public sealed partial class LocalAllianceWire
{
    private static readonly HashSet<string> TechniqueApis=new(StringComparer.Ordinal){"ApiAsTechDonateReq","ApiAsTechniqueUpgradeReq","ApiAsSetTechniqueRecommend","ApiAsRankInAllianceReq"};
    private static readonly HashSet<string> GiftApis=new(StringComparer.Ordinal){"ApiAsOpenGiftReq","ApiAsOpenBigGiftReq","ApiAsDeleteGiftReq"};
    private bool HandlesExt(string api)=>store.Rules.Ext is {} ext &&
        (ext.Settings.Technique && TechniqueApis.Contains(api) || ext.Settings.Gifts && GiftApis.Contains(api) || ext.Settings.Warehouse && api=="ApiAsHarvestResReq");
    // Gift openings book items: the socket inserts the item deliveries between Head and Tail.
    public bool IsItemApi(string? api)=>store.Rules.Ext is {Settings.Gifts:true} && api is "ApiAsOpenGiftReq" or "ApiAsOpenBigGiftReq" || IsSocialItemApi(api); // + local-alliance-v3 shop

    // ---- shapes ----
    private static Dictionary<string,object?> TechNode(LocalAllianceTechNode n)=>new()
        {["Type"]=n.Type,["Level"]=n.Level,["StartTime"]=n.Start,["EndTime"]=n.End,["SciencePoint"]=checked((int)n.Points)};
    private byte[] TechniqueInfo(long me)
    {
        var info=store.TechniqueInfo(me);
        // AllianceResearchHandler._BuildResearchInfo: Recommend, RecommendType, DonateTm (gem donations today),
        // DonateCDTs (seconds, 0 = all chances), DailyDonatePoints, List (SkillList stays empty: no alliance skills).
        return protocol.Frame("ApiAsTechniqueInfoAck",new Dictionary<string,object?>
        {
            ["List"]=info.Nodes.Select(n=>(object)TechNode(n)).ToArray(),["Recommend"]=info.Recommend,["RecommendType"]=info.RecommendType,
            ["DonateTm"]=info.GemDonations,["DonateCDTs"]=info.CdFullSeconds,["DailyDonatePoints"]=checked((int)info.DailyPoints)
        });
    }
    private static object[] ResList(IEnumerable<(int Type,long Value)> values)=>values.Select(v=>(object)new Dictionary<string,object?>{["Type"]=v.Type,["Value"]=v.Value}).ToArray();
    private Dictionary<string,object?> WarehouseFields(LocalAllianceWarehouse w)=>new()
    {
        ["Res"]=ResList(w.Resources),["ResSpeed"]=ResList(w.Speed),["ResLimit"]=ResList(w.Limits),
        ["History"]=w.History.Select(h=>(object)new Dictionary<string,object?>
        {
            ["Name"]=h.Name,["Avatar"]="1",["ResCost"]=ResList(h.Costs),["Time"]=h.Created,["EventType"]=h.EventType,
            ["PlayerId"]=LocalAllianceStore.PlayerIdBase+h.Character,["SubType"]=h.SubType
        }).ToArray(),
        ["LastHarvestTime"]=0L
    };
    private byte[] WarehouseAck(string api,long me)
    {
        var alliance=store.AllianceOf(me);
        return alliance==0?protocol.Frame(api,new Dictionary<string,object?>{["LastHarvestTime"]=0L}):protocol.Frame(api,WarehouseFields(store.Warehouse(alliance)));
    }
    private byte[] AsRes(long alliance)
    {
        var w=store.Warehouse(alliance);
        return protocol.Frame("ApiAsResNtf",new Dictionary<string,object?>{["Res"]=ResList(w.Resources),["AllianceId"]=alliance});
    }
    // AllianceId is always set: NetCallbacks routes gift Ntfs by TopKVKHandler.IsTopKvkAllianceId(AllianceId).
    private static Dictionary<string,object?> GiftInfo(LocalAllianceGiftState s)=>new()
    {
        ["GiftLevel"]=s.Level,["Progress"]=checked((int)s.Progress),["ProgressMax"]=checked((int)s.LevelMax),
        ["GiftProgress"]=checked((int)s.BoxProgress),["GiftProgressMax"]=checked((int)s.BoxMax),["AllianceId"]=s.Alliance
    };
    // Node.GiftId is the gift TYPE (alliancegift_Gift.GiftType), not the row ID: the client keeps
    // AllianceGiftHandler.GiftTypeConfig = first alliancegift_Gift row per GiftType (Proto 3, ls.dat 1.1.12.20) and
    // indexes it with gift_id = Node.GiftId (GetNormalGiftName L505 .LC_N, GetGiftQuality L198 .GiftType,
    // UIObjectAllianceGiftMainPage L742ff). A row ID (e.g. 51) has no entry there -> Lua error.
    // The row ID stays server-side (gacha of the alliance gift level).
    private static Dictionary<string,object?> GiftNode(LocalAllianceGift g)
    {
        var node=new Dictionary<string,object?>
        {
            ["Id"]=checked((uint)g.Id),["GiftId"]=g.GiftType,["StartTime"]=g.Created,["Opened"]=g.Opened is not null,["Duang"]=false,
            ["PlayerName"]=g.PlayerName,["PackageId"]=g.PackageId,["Title"]=g.Title,["TabTitle"]=g.TabTitle
        };
        if(g.Opened is not null){node["ItemId"]=g.ItemId;node["ItemCnt"]=g.ItemCount;node["Point"]=g.LevelPoint;node["GiftPoint"]=g.BoxPoint;}
        return node;
    }
    private static Dictionary<string,object?> BigNode(LocalAllianceBigGift b)=>new()
        {["Type"]=b.BoxType,["StartTime"]=b.Created,["Id"]=checked((uint)b.Id),["AllianceId"]=b.Alliance};
    private byte[] GiftAck(string api,long me)
    {
        var alliance=store.AllianceOf(me);
        var state=alliance==0?new LocalAllianceGiftState(0,1,0,store.Rules.GiftLevelMax,0,store.Rules.GiftBoxMax):store.GiftState(alliance);
        return protocol.Frame(api,new Dictionary<string,object?>
        {
            ["Info"]=GiftInfo(state),["BigGifts"]=store.BigGifts(me).Select(b=>(object)BigNode(b)).ToArray(),
            ["MemberGifts"]=store.MemberGifts(me).Select(g=>(object)GiftNode(g)).ToArray()
        });
    }
    private byte[] BuffNtf(long me)=>protocol.Frame("ApiBuffNtf",new Dictionary<string,object?>
    {
        ["Key"]=LocalAllianceStore.BuffSourceKey,
        ["Buff"]=new Dictionary<string,object?>{["Nodes"]=store.BuffEntries(me).Select(e=>(object)new Dictionary<string,object?>
        {
            ["Key"]=LocalAllianceStore.BuffSourceKey+"."+e.TechniqueType.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["Op"]=e.Op,["Type"]=e.BuffType,["Vf"]=e.Value,["Expire"]=0L
        }).ToArray()}
    });
    private static byte[] Concat(params byte[][] parts)=>parts.SelectMany(p=>p).ToArray();

    // ---- requests ----
    private byte[]? ExtReply(VersionedProtocolAdapter.GatewayFrame request,(long Account,long Character) owner)
    {
        if(request.ApiName is not {} api || !HandlesExt(api))return null;
        var f=request.Fields;var (account,me)=owner;
        switch(api)
        {
            case "ApiAsTechDonateReq":
            {
                var d=store.Donate(account,me,(int)L(f,"Type"),(int)L(f,"Level"),(int)L(f,"DonateType"));
                if(d.Code!=LocalAllianceCodes.Ok)return Ack(request,d.Code);
                // local-alliance-v3: the wallet frame also carries the personal credits (ResType Fund, +IncFund) for the shop.
                return Concat(store.Rules.Social is {Settings.Shop:true}?WalletWithCredits(me):Wallet(me),protocol.Frame("ApiAsTechDonateAck",new Dictionary<string,object?>
                {
                    ["TechNode"]=TechNode(d.Node!),["IncPoint"]=checked((int)d.Points),["IncFund"]=d.Fund,["DonateTm"]=d.GemDonations,
                    ["DonateCDTs"]=d.CdFullSeconds,["BoomTm"]=d.Boom,["DailyDonatePoints"]=checked((int)d.DailyPoints)
                }));
            }
            case "ApiAsTechniqueUpgradeReq":return Ack(request,store.StartResearch(account,me,(int)L(f,"Type")).Code);
            case "ApiAsSetTechniqueRecommend":return Ack(request,store.SetRecommend(account,me,(int)L(f,"Type"),(int)L(f,"RecommendType")).Code);
            case "ApiAsRankInAllianceReq":
            {
                var alliance=store.AllianceOf(me);var now=store.Now;
                var names=List(f,"List").Select(v=>Convert.ToInt32(v,System.Globalization.CultureInfo.InvariantCulture)).Distinct().ToArray();
                if(names.Length==0)names=[1,2,3];
                return protocol.Frame("ApiAsRankInAllianceAck",new Dictionary<string,object?>{["List"]=names.Select(n=>(object)new Dictionary<string,object?>
                {
                    // Own rule: rank 1 = today, 2 = this week (UTC, Monday), other = whole membership.
                    ["RankName"]=n,
                    ["RankList"]=(alliance==0?Array.Empty<(long Character,long Points)>():store.DonationRanking(alliance,n==1?LocalResetClock.Utc.DayStartMs(LocalResetClock.Utc.DayIndex(now))
                        :n==2?LocalResetClock.Utc.DayStartMs(LocalResetClock.Utc.WeekStartDay(now)):0))
                        .Select(r=>(object)new Dictionary<string,object?>{["PlyId"]=LocalAllianceStore.PlayerIdBase+r.Character,["Point"]=checked((int)Math.Min(r.Points,int.MaxValue))}).ToArray()
                }).ToArray()});
            }
            case "ApiAsHarvestResReq":return WarehouseAck("ApiAsHarvestResAck",me);
            case "ApiAsDeleteGiftReq":store.DeleteGifts(account,me);return GiftAck("ApiAsDeleteGiftAck",me);
            case "ApiAsOpenGiftReq" or "ApiAsOpenBigGiftReq":
            {
                var r=GiftItemReply(request,account,me);
                return Concat(r.Head,r.Tail);
            }
        }
        return null;
    }
    // ApiAsOpenGiftReq / ApiAsOpenBigGiftReq: Head = absolute resource balances, Tail = Ack.
    public LocalEventReply GiftItemReply(VersionedProtocolAdapter.GatewayFrame request,long account,long me)
    {
        if(IsSocialItemApi(request.ApiName))return SocialItemReply(request,account,me); // local-alliance-v3 shop buy/recycle
        if(request.ApiName=="ApiAsOpenGiftReq")
        {
            var ids=List(request.Fields,"Ids").Select(v=>Convert.ToInt64(v,System.Globalization.CultureInfo.InvariantCulture)).ToArray();
            var r=store.OpenGifts(account,me,ids);
            if(r.Code!=LocalAllianceCodes.Ok)return new(Ack(request,r.Code),0,[]);
            return new(Resources(r.Resources),r.ItemEventId,protocol.Frame("ApiAsOpenGiftAck",new Dictionary<string,object?>
                {["Gifts"]=r.Opened.Select(g=>(object)GiftNode(g)).ToArray(),["Expired"]=r.Expired.Select(id=>(object)checked((uint)id)).ToArray()}));
        }
        var big=store.OpenBigGift(account,me);
        if(big.Code!=LocalAllianceCodes.Ok)return new(Ack(request,big.Code),0,[]);
        return new(Resources(big.Resources),big.ItemEventId,protocol.Frame("ApiAsOpenBigGiftAck",new Dictionary<string,object?>
        {
            ["Id"]=checked((uint)big.Id),
            ["Loots"]=new Dictionary<string,object?>{["Loots"]=big.Loots.Select(l=>(object)new Dictionary<string,object?>{["Type"]=l.Type,["SubType"]=l.SubType,["Value"]=l.Value}).ToArray()}
        }));
    }
    private byte[] Resources(LocalRewardResource[] resources)=>resources.Length==0?[]:protocol.Frame("ApiResourceNtf",new Dictionary<string,object?>
        {["Res"]=resources.OrderBy(r=>r.Type).Select(r=>(object)new Dictionary<string,object?>{["Type"]=r.Type,["Value"]=r.After}).ToArray()});

    // ---- push ----
    private byte[] ExtBootstrap(long me)
    {
        if(store.Rules.Ext is not {} ext || store.AllianceOf(me)==0)return [];
        return ext.Settings.TechniqueBuffs && store.BuffEntries(me).Length>0?BuffNtf(me):[];
    }
    private byte[] ExtFrame(LocalAllianceEvent e,long me)
    {
        if(store.Rules.Ext is not {} ext)return [];
        switch(e.Kind)
        {
            case "tech_node" when ext.Settings.Technique:return protocol.Frame("ApiAsTechniqueNodeNtf",TechNode(store.TechNode(e.Alliance,(int)e.Subject)));
            case "tech_full" when ext.Settings.Technique:return protocol.Frame("ApiAsTechniqueFullNtf",TechNode(store.TechNode(e.Alliance,(int)e.Subject)));
            case "tech_recommend" when ext.Settings.Technique:
            {
                var info=store.TechniqueInfo(me);
                return protocol.Frame("ApiAsTechniqueRecommendNtf",new Dictionary<string,object?>{["Recommend"]=info.Recommend,["RecommendType"]=info.RecommendType});
            }
            case "tech_buff" when ext.Settings.TechniqueBuffs:return BuffNtf(me);
            case "as_res" when ext.Settings.Warehouse:return store.AllianceOf(me)==e.Alliance?AsRes(e.Alliance):[];
            case "gift_info" when ext.Settings.Gifts:
                return store.AllianceOf(me)==e.Alliance?protocol.Frame("ApiAsGiftUpdateNtf",GiftInfo(store.GiftState(e.Alliance))):[];
            case "gift_new" when ext.Settings.Gifts:
            {
                if(store.Gift(e.Subject) is not {} gift || gift.Alliance!=store.AllianceOf(me))return [];
                var s=store.GiftState(gift.Alliance);
                return protocol.Frame("ApiAsNewGiftNodeNtf",new Dictionary<string,object?>
                    {["Node"]=GiftNode(gift),["Progress"]=checked((int)s.Progress),["GiftProgress"]=checked((int)s.BoxProgress),["AllianceId"]=gift.Alliance});
            }
            case "gift_big" when ext.Settings.Gifts:
                return store.BigGift(e.Subject) is {Opened:null} big && big.Alliance==store.AllianceOf(me)?protocol.Frame("ApiAsNewBigGiftNodeNtf",BigNode(big)):[];
        }
        return [];
    }
}
