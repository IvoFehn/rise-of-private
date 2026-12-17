using System.Text.Json;
using System.Text.RegularExpressions;
using Rok.ProtocolInputs;

// Own documented rules for the shop (local-fake-payment-v1) and instant
// completion with gems (local-seckill-v1), see docs/local-rules/shop-vip.md.
// Read from the same file as LocalGameRules (ROK_LOCAL_GAME_RULES). Missing
// sections or "enabled": false keep the previous server behavior unchanged.
public sealed record LocalShopRules(string Sha256,LocalFakePaymentPolicy? FakePayment,LocalSeckillPolicy? Seckill,LocalVipPolicy? Vip=null)
{
    public static LocalShopRules? Current {get;} = Load(Environment.GetEnvironmentVariable("ROK_LOCAL_GAME_RULES"));
    // Built from the authenticated original tables at host start (Program.cs).
    public static LocalFakePaymentCatalog? Catalog {get;private set;}
    public static LocalSeckillPricing? Pricing {get;private set;}
    public static LocalVipRules? VipRules {get;private set;}
    public static bool SeckillBuildingUpgrades=>Current?.Seckill is {Enabled:true,BuildingUpgrade:true} && Pricing is not null;
    // local-item-shop-v1 (docs/local-rules/vip-shop.md). The catalogue is built
    // whenever original input is present, so stored receipts stay verifiable
    // after the rule is switched off; the policy only gates new requests.
    public static LocalItemShopCatalog? ItemShop {get;private set;}
    public LocalItemShopPolicy? ItemShopPolicy {get;init;}
    public static bool ItemShopPurchases=>Current?.ItemShopPolicy is {PurchaseAllRows:true} && ItemShop is not null;
    public static bool ItemShopExtList=>Current?.ItemShopPolicy is {ExtList:true} && ItemShop is not null;
    // local-vip-shop-v1 section, installed with the original tables.
    public JsonElement? VipShopSection {get;init;}
    // local-iap-daily-v1 (docs/local-rules/shop-vip.md): shop tab "Tagesangebot" (fakePayment.daily).
    public LocalFakePaymentDaily? FakePaymentDaily {get;init;}

    public static LocalShopRules? Load(string? path)
    {
        if(string.IsNullOrWhiteSpace(path))return null;
        var bytes=File.ReadAllBytes(path);using var doc=JsonDocument.Parse(bytes);var root=doc.RootElement;
        if(root.GetProperty("clientBuild").GetString()!="1.1.12.20")throw new InvalidDataException("Local shop rules require client 1.1.12.20");
        LocalFakePaymentPolicy? payment=null;LocalSeckillPolicy? seckill=null;LocalVipPolicy? vip=null;LocalFakePaymentDaily? daily=null;
        if(root.TryGetProperty("fakePayment",out var p) && p.GetProperty("enabled").GetBoolean())
        {
            var revision=p.GetProperty("revision").GetString();
            if(revision!=LocalFakePaymentPolicy.Revision)throw new InvalidDataException("Unknown fake payment revision");
            var route=p.GetProperty("route").GetString()??"";
            if(route!="voucher-check-direct")throw new InvalidDataException("Unknown fake payment route");
            var gifts=p.GetProperty("allianceGifts").GetString();
            if(gifts!="skip")throw new InvalidDataException("Only skipped alliance gifts are implemented");
            var tabs=p.GetProperty("tabs").EnumerateArray().Select(t=>new LocalFakePaymentTab(t.GetProperty("tabId").GetInt32(),
                t.GetProperty("packages").EnumerateArray().Select(chain=>chain.EnumerateArray().Select(x=>x.GetInt32()).ToArray()).ToArray())).ToArray();
            if(tabs.Length==0 || tabs.Select(t=>t.TabId).Distinct().Count()!=tabs.Length ||
               tabs.Any(t=>t.Chains.Length==0 || t.Chains.Any(c=>c.Length==0)))throw new InvalidDataException("Explicit fake payment tabs required");
            var all=tabs.SelectMany(t=>t.Chains.SelectMany(c=>c)).ToArray();
            if(all.Distinct().Count()!=all.Length)throw new InvalidDataException("A package may appear once");
            payment=new(route,p.GetProperty("unlimitedDisplayLimit").GetInt32(),p.GetProperty("vipIapList").GetBoolean(),tabs);
            if(p.TryGetProperty("daily",out var d) && d.GetProperty("enabled").GetBoolean())
            {
                if(d.GetProperty("revision").GetString()!=LocalFakePaymentDaily.Revision)throw new InvalidDataException("Unknown IAP daily revision");
                var themes=d.GetProperty("themes").EnumerateArray().Select(t=>(Hero:t.GetProperty("hero").GetInt32(),Block:t.GetProperty("block").GetInt32())).ToArray();
                var defaultHero=d.GetProperty("defaultHero").GetInt32();
                if(themes.Length==0 || themes.Select(t=>t.Hero).Distinct().Count()!=themes.Length || themes.Select(t=>t.Block).Distinct().Count()!=themes.Length ||
                   themes.Any(t=>t.Block is <0 or >99) || !themes.Any(t=>t.Hero==defaultHero))throw new InvalidDataException("Explicit IAP daily themes required");
                daily=new(d.GetProperty("tabId").GetInt32(),themes,defaultHero);
            }
        }
        if(root.TryGetProperty("seckill",out var s) && s.GetProperty("enabled").GetBoolean())
        {
            if(s.GetProperty("revision").GetString()!=LocalSeckillPricing.Revision)throw new InvalidDataException("Unknown seckill revision");
            seckill=new(true,s.GetProperty("buildingUpgrade").GetBoolean());
        }
        if(root.TryGetProperty("vip",out var v) && v.GetProperty("enabled").GetBoolean())
        {
            if(v.GetProperty("revision").GetString()!=LocalVipRules.Revision)throw new InvalidDataException("Unknown VIP revision");
            vip=new(v.GetProperty("dailyPoints").GetBoolean(),v.GetProperty("pointItems").GetBoolean());
        }
        LocalItemShopPolicy? itemShop=null;
        if(root.TryGetProperty("itemShop",out var i) && i.GetProperty("enabled").GetBoolean())
        {
            if(i.GetProperty("revision").GetString()!=LocalItemShopCatalog.Revision)throw new InvalidDataException("Unknown item shop revision");
            itemShop=new(i.GetProperty("extList").GetBoolean(),i.GetProperty("purchaseAllRows").GetBoolean());
        }
        JsonElement? vipShop=root.TryGetProperty("vipShop",out var vs) && vs.GetProperty("enabled").GetBoolean()?vs.Clone():null;
        if(vipShop is not null && vip is null)throw new InvalidDataException("local-vip-shop-v1 requires the vip section");
        return new(Rok.ConstructionV231.ConstructionRules.Hash(bytes),payment,seckill,vip){ItemShopPolicy=itemShop,VipShopSection=vipShop,FakePaymentDaily=daily};
    }
    public static void Install(LocalShopRules? rules,VerifiedNativeRuleInput input)
    {
        ItemShop=new(input);
        if(rules is null)return;
        if(rules.Vip is not null)VipRules=new(input.Table("vip_VIP"),input.Table("vip_VIP_point"),input.Table("items_items"),rules.Vip.DailyPoints,rules.Vip.PointItems);
        var vipShop=rules.VipShopSection is {} section && VipRules is not null
            ?LocalVipShopRules.FromSection(section,VipRules,input.Table("vip_VIP"),input.Table("rewards_Rewards"),input.Table("buffcount_BuffCount"),
                input.Table("items_items").Select(r=>r["ID"].GetInt32()).ToHashSet()):null;
        LocalVipShopRules.Install(vipShop);
        if(rules.FakePayment is not null)Catalog=new(rules.FakePayment,input,vipShop is {PremiumPackages:true}?vipShop.PremiumPackageIds:null,rules.FakePaymentDaily);
        if(rules.Seckill is not null)Pricing=new(input.Table("autobuy_Building"));
        LocalShopExtras.Install(LocalShopExtrasSettings.Current,input); // local-shop-extras-v1 (LocalShopExtras.cs)
    }
    // Component checks only.
    internal static void InstallForTest(LocalFakePaymentCatalog? catalog,LocalSeckillPricing? pricing,LocalVipRules? vip=null){Catalog=catalog;Pricing=pricing;VipRules=vip;}
    internal static void InstallItemShopForTest(LocalItemShopCatalog? shop)=>ItemShop=shop;
}
public sealed record LocalFakePaymentPolicy(string Route,int UnlimitedDisplayLimit,bool VipIapList,LocalFakePaymentTab[] Tabs)
{
    public const string Revision="local-fake-payment-v1";
}
public sealed record LocalFakePaymentTab(int TabId,int[][] Chains);
// local-iap-daily-v1: themes = (commander, IAPConfig_Template block); package id = 2000000 + block*100 + tier*10 + weekday+1
// (tiers 1..3 = LC_EVENT_IAP_ACTIVITY4_CHEST1..3, weekday 0 = Sunday, UTC).
public sealed record LocalFakePaymentDaily(int TabId,(int Hero,int Block)[] Themes,int DefaultHero)
{
    public const string Revision="local-iap-daily-v1";
    public static int PackageId(int block,int tier,int weekday)=>2_000_000+block*100+tier*10+weekday+1;
}
public sealed record LocalSeckillPolicy(bool Enabled,bool BuildingUpgrade);
public sealed record LocalVipPolicy(bool DailyPoints,bool PointItems);
public sealed record LocalItemShopPolicy(bool ExtList,bool PurchaseAllRows);

// One sellable original package. Content comes only from IAPConfig_Template.
public sealed record LocalIapPackage(int PackageId,int TabId,int Sort,string IapId,long Gem,long Limit,long LimitedCd,
    (int Type,int Id,long Count)[] Content,Dictionary<string,JsonElement> Row)
{
    // local-vip-shop-v1: VIP premium package of this vip_VIP level (ApiVipIapAck).
    public int? VipLevel {get;init;}
    // What we actually grant: gems (Gem column plus res,5), the other resources
    // and items. Alliance gifts (asgift) are listed but not granted (own rule).
    public long GrantGems=>checked(Gem+Content.Where(c=>c.Type==1 && c.Id==5).Sum(c=>c.Count));
    public (int Type,long Count)[] GrantResources=>Content.Where(c=>c.Type==1 && c.Id is >=1 and <=4)
        .GroupBy(c=>c.Id).Select(g=>(g.Key,g.Sum(c=>c.Count))).OrderBy(g=>g.Key).ToArray();
    public (int Id,long Count)[] GrantItems=>Content.Where(c=>c.Type==2).GroupBy(c=>c.Id)
        .Select(g=>(g.Key,g.Sum(c=>c.Count))).OrderBy(g=>g.Item1).ToArray();
}

public sealed class LocalFakePaymentCatalog
{
    public LocalFakePaymentPolicy Policy {get;}
    public string PolicySha256 {get;}
    private readonly Dictionary<int,LocalIapPackage> _packages=[];
    private readonly Dictionary<int,Dictionary<string,JsonElement>> _tabs;
    public IReadOnlyDictionary<int,LocalIapPackage> Packages=>_packages;
    // LootType: LootRes=1, LootItem=2, LootAsGift=4 (original enum .LootType).
    private static readonly Regex Entry=new(@"\{\s*(item|res|asgift)\s*,\s*(\d+)\s*,\s*(\d+)\s*\}",RegexOptions.CultureInvariant);
    public LocalFakePaymentCatalog(LocalFakePaymentPolicy policy,VerifiedNativeRuleInput input,IReadOnlyDictionary<int,int>? vipPackages=null,LocalFakePaymentDaily? daily=null)
        :this(policy,input.Table("IAPConfig_Template"),input.Table("IAPConfig_IAPTabs"),input.Table("IAPConfig_IAPPrice"),
            input.Table("items_items").Select(r=>r["ID"].GetInt32()).ToHashSet(),vipPackages,daily) { }
    public LocalFakePaymentDaily? Daily {get;}
    public LocalFakePaymentCatalog(LocalFakePaymentPolicy policy,IEnumerable<Dictionary<string,JsonElement>> templates,
        IEnumerable<Dictionary<string,JsonElement>> tabs,IEnumerable<Dictionary<string,JsonElement>> prices,ISet<int> items,
        IReadOnlyDictionary<int,int>? vipPackages=null,LocalFakePaymentDaily? daily=null)
    {
        Policy=policy;
        PolicySha256=Rok.Inventory.NativeItemDocumentCodec.Hash(JsonSerializer.Serialize(policy));
        // A few event rows exceed the int32 protocol PackageId; they cannot be offered.
        var byId=templates.Where(r=>r["PackageID"].GetInt64() is >0 and <=int.MaxValue).ToDictionary(r=>(int)r["PackageID"].GetInt64());
        var priceIds=prices.ToDictionary(r=>r["price_id"].GetInt64(),r=>r["gplay_id"].GetString()??"");
        _tabs=tabs.ToDictionary(r=>r["ID"].GetInt32());
        // IAPHandler.GetRedCount iterates GetIAPData(SmallLimited|SmallLimitedNew).Themes (theme data of the
        // original Daily section). A plain IapTabList has no Themes, so such a tab crashes the client HUD.
        foreach(var tab in policy.Tabs)
            if(_tabs.TryGetValue(tab.TabId,out var row) && row["TabType"].GetInt32() is 2 or 51)
                throw new InvalidDataException("Theme tab type "+row["TabType"].GetInt32()+" (tab "+tab.TabId+") needs the original Daily section; not offered");
        void Add(int id,int tabId,int sort,int? vipLevel)
        {
            if(!byId.TryGetValue(id,out var row))throw new InvalidDataException("Unknown original IAP package "+id);
            if(row["Free"].GetInt64()!=0 || row["RequireItems"].GetString()!="" || row["DailyItems"].GetString()!="")
                throw new InvalidDataException("Package variant outside local-fake-payment-v1: "+id);
            var content=Entry.Matches(row["Items"].GetString()??"").Select(m=>(
                Type:m.Groups[1].Value switch{"item"=>2,"res"=>1,_=>4},Id:int.Parse(m.Groups[2].Value),Count:long.Parse(m.Groups[3].Value))).ToArray();
            // Every brace entry must be understood; nothing is silently dropped.
            if(content.Length!=Regex.Matches(row["Items"].GetString()??"",@"\{").Count)throw new InvalidDataException("Unparsed package content "+id);
            if(content.Any(c=>c.Count<=0 || c.Type==1 && c.Id is <1 or >5 || c.Type==2 && !items.Contains(c.Id)))
                throw new InvalidDataException("Unadmitted package content "+id);
            var limited=row["Limited"].GetInt64();
            _packages.Add(id,new(id,tabId,sort,priceIds.GetValueOrDefault(row["PriceID"].GetInt64(),""),row["Gem"].GetInt64(),
                limited>0?limited:policy.UnlimitedDisplayLimit,row["LimitedCD"].GetInt64(),content,row){VipLevel=vipLevel});
        }
        foreach(var tab in policy.Tabs)
        {
            if(!_tabs.ContainsKey(tab.TabId))throw new InvalidDataException("Unknown original IAP tab "+tab.TabId);
            var sort=0;
            foreach(var chain in tab.Chains)
            {
                sort++;
                foreach(var id in chain)Add(id,tab.TabId,sort,null);
            }
        }
        // local-iap-daily-v1: every theme has three chests for each weekday (daily limit via LimitedCD 86400).
        if(daily is not null)
        {
            if(!_tabs.TryGetValue(daily.TabId,out var dailyTab) || dailyTab["TabType"].GetInt32()!=51)throw new InvalidDataException("IAP daily tab must be TabType 51 (SmallLimitedNew)");
            foreach(var (hero,block) in daily.Themes)
                for(var tier=1;tier<=3;tier++)
                    for(var weekday=0;weekday<7;weekday++)
                    {
                        var id=LocalFakePaymentDaily.PackageId(block,tier,weekday);
                        if(!byId.TryGetValue(id,out var row) || row["LimitedCD"].GetInt64()!=86400 ||
                           !(row["Title"].GetString()??"").EndsWith("CHEST"+tier+"_NAME",StringComparison.Ordinal))
                            throw new InvalidDataException("IAP daily package "+id+" (theme "+hero+") is no daily chest "+tier);
                        // Chests of tab 3 (Pakete) stay there; they are the same original package.
                        if(!_packages.ContainsKey(id))Add(id,daily.TabId,tier,null);
                    }
            Daily=daily;
        }
        // VIP premium packages (vip_VIP.PackageID, own rule local-vip-shop-v1); tab 0 = not in ApiIapAck.
        if(vipPackages is not null)
            foreach(var (level,id) in vipPackages.OrderBy(p=>p.Key))Add(id,0,level,level);
    }
    // ApiVipIapAck (2105): one premium package per VIP level.
    public Dictionary<string,object?> VipIapList(Func<int,long> bought)=>new()
    {
        ["List"]=_packages.Values.Where(p=>p.VipLevel is not null).OrderBy(p=>p.VipLevel).Select(p=>(object)new Dictionary<string,object?>
        {
            ["VipLevel"]=p.VipLevel!.Value,["PackageId"]=p.PackageId,["IapId"]=p.IapId,["Loots"]=LootList(p.Content.Where(c=>c.Type!=4)),
            ["BuyCount"]=(int)Math.Min(bought(p.PackageId),int.MaxValue),
            ["ItemID"]=p.Row["ItemID"].ValueKind==JsonValueKind.Number?(int)p.Row["ItemID"].GetInt64():0,["VoucherIds"]=Array.Empty<object>()
        }).ToArray()
    };
    public LocalIapPackage? Find(int id)=>_packages.GetValueOrDefault(id);
    // Purchase window: LimitedCD 0 or >= 9999999999 never resets, otherwise
    // fixed UTC windows of LimitedCD seconds (own rule).
    public static long WindowStartMs(long limitedCd,long nowMs)
    {
        if(limitedCd<=0 || limitedCd>=9_999_999_999)return 0;
        var span=checked(limitedCd*1000);return nowMs-nowMs%span;
    }
    public static long WindowEndMs(long limitedCd,long nowMs)
    {
        if(limitedCd<=0 || limitedCd>=9_999_999_999)return 0;
        return checked(WindowStartMs(limitedCd,nowMs)+limitedCd*1000);
    }
    public bool Visible(LocalIapPackage package,Func<int,long> bought)
    {
        // A chain shows its first package that is not sold out, else its last one.
        var chain=Policy.Tabs.Single(t=>t.TabId==package.TabId).Chains.Single(c=>c.Contains(package.PackageId));
        var shown=chain.FirstOrDefault(id=>bought(id)<_packages[id].Limit,chain[^1]);
        return shown==package.PackageId;
    }
    private static Dictionary<string,object?> LootList(IEnumerable<(int Type,int Id,long Count)> loots)=>new()
    {["Loots"]=loots.Select(l=>(object)new Dictionary<string,object?>{["Type"]=l.Type,["SubType"]=l.Id,["Value"]=l.Count}).ToArray()};
    public static Dictionary<string,object?> GrantedLoots(LocalIapPackage package)
    {
        var loots=new List<(int,int,long)>();
        if(package.GrantGems>0)loots.Add((1,5,package.GrantGems));
        loots.AddRange(package.GrantResources.Select(r=>(1,r.Type,r.Count)));
        loots.AddRange(package.GrantItems.Select(i=>(2,i.Id,i.Count)));
        return LootList(loots);
    }
    // Far future in both seconds and milliseconds of any plausible client clock.
    public const long FarFuture=4_102_444_800_000;
    public Dictionary<string,object?> IapList(Func<int,long> bought,bool anyPurchase,(int Hero,int Weekday,long DayId)? daily=null)
    {
        var list=new List<object?>();
        foreach(var tab in Policy.Tabs)
        {
            var packages=_packages.Values.Where(p=>p.TabId==tab.TabId && Visible(p,bought)).OrderBy(p=>p.Sort).ToArray();
            list.Add(TabList(tab.TabId,packages,bought));
        }
        var result=new Dictionary<string,object?>
        {
            ["List"]=list.ToArray(),
            // Required companion sections; hidden/closed (own presentation choice).
            // IAPHandler proto 38 (line 790) adds an AccPay side tab when Stage > -1; with no Type/Title it was an empty,
            // unlabeled tab (client test bpmat-001). Stage -1 = no accumulated-payment tab.
            ["AccPay"]=new Dictionary<string,object?>{["Stage"]=-1,["Show"]=false,["Complete"]=false},
            ["GrowthFund"]=new Dictionary<string,object?>{["Status"]=2}, // GrowthFundStatus.Over
            ["Subscribe"]=new Dictionary<string,object?>{["Available"]=false},
            ["FirstCharged"]=anyPurchase,["IsFirstPayed"]=anyPurchase,["PackRetryCd"]=0L
        };
        // local-iap-daily-v1: only the Daily section. IAPHandler proto 38 (lines 890-896) builds the side tab itself from
        // Daily.DailyTab; an extra TabType 51 entry in List showed the tab twice (client test bpmat-001).
        // GetIAPData(51) returns Daily (UIObjectAllUIIAPNew proto 122, GetRedCount proto 102 iterates Themes).
        if(daily is { } d)result["Daily"]=DailyDetail(d.Hero,d.Weekday,d.DayId,bought);
        return result;
    }
    private static string S(Dictionary<string,JsonElement> r,string k)=>r[k].ValueKind==JsonValueKind.String?r[k].GetString()??"":"";
    private static long L(Dictionary<string,JsonElement> r,string k)=>r[k].ValueKind==JsonValueKind.Number?r[k].GetInt64():0;
    // local-shop-extras-v1: original tab list for packages outside the policy tabs (monthly cards).
    public Dictionary<string,object?> TabFor(int tabId,IEnumerable<LocalIapPackage> packages,Func<int,long> bought)=>
        _tabs.ContainsKey(tabId)?TabList(tabId,packages,bought):throw new InvalidDataException("Unknown original IAP tab "+tabId);
    private Dictionary<string,object?> TabList(int tabId,IEnumerable<LocalIapPackage> packages,Func<int,long> bought)
    {
        var t=_tabs[tabId];
        return new()
        {
            ["List"]=packages.Select(p=>
            {
                var r=p.Row;
                return (object)new Dictionary<string,object?>
                {
                    // Alliance gifts are not granted (own rule), so they are not advertised.
                    ["PackageId"]=p.PackageId,["IapId"]=p.IapId,["Gem"]=p.Gem,["Loots"]=LootList(p.Content.Where(c=>c.Type!=4)),
                    ["Limit"]=(int)p.Limit,["BuyCount"]=(int)Math.Min(bought(p.PackageId),int.MaxValue),["Theme"]=(int)L(r,"Theme"),
                    ["Icon"]=S(r,"PackageIcon"),["Title"]=S(r,"Title"),["Subtitle"]=S(r,"Subtitle"),["Desc"]=S(r,"Desc"),
                    ["Discount"]=(int)L(r,"Discount"),["OpenTime"]=0L,["EndTime"]=FarFuture,["TabID"]=tabId,["Sort"]=p.Sort,
                    ["Type"]=(int)L(r,"PackageType"),["Hot"]=false,["HideTime"]=true,["Img"]=S(r,"Img"),["Img2"]=S(r,"Img2"),
                    ["Img3"]=S(r,"Img3"),["Reset"]=(int)L(r,"Reset"),["ItemID"]=(int)L(r,"ItemID"),["RedPoint"]=(int)L(r,"RedPoint"),
                    ["Free"]=false,["VoucherIds"]=Array.Empty<object>()
                };
            }).ToArray(),
            ["Sort"]=(int)L(t,"TabOrder"),["Type"]=(int)L(t,"TabType"),["Title"]=S(t,"TabTitle"),
            ["TopText1"]=S(t,"TopText1"),["TopText2"]=S(t,"TopText2"),["TopText3"]=S(t,"TopText3"),["DESC"]=S(t,"DESC"),
            ["Icon"]=S(t,"Icon"),["Info"]=S(t,"Info"),["HideTime"]=L(t,"HideTime")!=0,["Festival"]=(int)L(t,"Festival"),
            ["TimeColor"]=S(t,"TimeColor"),["GemTextColor"]=S(t,"GemTextColor"),["TitleSize"]=(int)L(t,"TitleSize"),
            ["SubTitleSize"]=(int)L(t,"SubTitleSize"),["TitleColor"]=S(t,"TitleColor"),["SubTitleColor"]=S(t,"SubTitleColor"),
            ["LeftTimesColor"]=S(t,"LeftTimesColor"),["HideSoldOutTab"]=(int)L(t,"HideSoldOutTab"),["VFX"]=S(t,"VFX")
        };
    }
    // local-iap-daily-v1 packages of a theme on a weekday (chests 1..3).
    public LocalIapPackage[] DailyPackages(int hero,int weekday)
    {
        var d=Daily??throw new InvalidOperationException("IAP daily disabled");
        var block=d.Themes.Single(t=>t.Hero==hero).Block;
        return Enumerable.Range(1,3).Select(tier=>_packages[LocalFakePaymentDaily.PackageId(block,tier,weekday)]).ToArray();
    }
    // IapDailyDetailInfo (ApiIapAck.Daily, 2129, 2130). Base is not read by the client Lua; all themes unlocked (own rule).
    public Dictionary<string,object?> DailyDetail(int hero,int weekday,long dayId,Func<int,long> bought)
    {
        var d=Daily??throw new InvalidOperationException("IAP daily disabled");
        var packages=DailyPackages(hero,weekday);
        return new()
        {
            ["Base"]=new Dictionary<string,object?>{["DayId"]=(int)dayId,["ThemeId"]=hero,["ThemeChosed"]=true,
                ["Bought"]=packages.Where(p=>bought(p.PackageId)>0).Select(p=>(object)p.PackageId).ToArray(),
                ["ThemePacks"]=packages.Select(p=>(object)p.PackageId).ToArray()},
            ["Themes"]=d.Themes.Select((t,i)=>(object)new Dictionary<string,object?>{["ThemeId"]=t.Hero,["Status"]=1,["Order"]=i+1,["IsNew"]=false}).ToArray(),
            ["DailyTab"]=TabList(d.TabId,packages,bought)
        };
    }
}
