using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Npgsql;
using Rok.ProtocolInputs;

// Own rule local-shop-extras-v1 (docs/local-rules/shop-vip.md, "Shop-Erweiterungen local-shop-extras-v1"). Section
// "shopExtras" of ROK_LOCAL_GAME_RULES; missing or "enabled": false keeps every request where it was before (idle net).
// Needs itemUse (LocalItemUseStore: the shared reward booking LocalRewardGranter); growth fund, cards and first-purchase
// reward also need fakePayment (purchases are free, local-fake-payment-v1). Client contracts (1.1.12.20, static Lua):
//  - Gift codes: ApiCdKeyLootReq 521 {Cdkey} (UIObjectGiftExchangeInputPage proto 5, expectedApi ApiCdKeyLootAck 522;
//    callback proto 6: a CommAck shows "code wrong", the typed Ack with Msg "success" the notify CdKey.success, other
//    Msg values LC_COMMON_REDEEM_* texts: record_not_found, cdkey_already_used, cdkey_expired). The input field enables
//    the button only at exactly m_CharacterLimit (10) characters.
//  - Growth fund (tab type 6, IAPHandler 38, UIObjectAllUIIAPNew 134/135): IapList.GrowthFund{Status Init 0 / Open 1 /
//    Over 2 (hidden), VipLvl (compared), PackageId/IapId (Pay), Type 6, Rewards[{Lvl = City Hall level, Loots.Loots[1]
//    = gems shown, SubTitle = text key with the level, Gained}]}; claim ApiGetIapGrowthFundReq 2111 {Lvl} expects the
//    typed ApiGetIapGrowthFundAck 2112 {Status, Gained[levels]} (SetGrowthFundData); a CommAck is ignored.
//  - Cards (tab type 5, UIObjectAllUIIAPNew 129): IapPackage of the Card tab with CardLastTime (ms), CardExpireTime (ms,
//    compared), CardClaimTime (ms), DailyLoots; claimable while CardExpireTime >= now and the claim day lies before
//    today; claim ApiGetIapCardDailyItemReq 2109 {PackageId} expects ApiGetIapCardDailyItemAck 2110 {PackageId,
//    CardClaimTime, Loots} (RoutineRewardsCollect popup). Packages: IAPConfig_Template PackageType 3 (ValidTime s).
//  - First purchase reward (tab type 139, IAPHandler 67/38, UIObjectAllUIIAPNew 69): only from ApiFirstPayNtf 6586
//    FirstPay{Type, Stage = t1*10+t2 (0 not paid, 1 claimable, 2 claimed), Loots (required), FirstLoots}; tab shown while
//    t1<=1 or t2<=1; claim ApiGetFirstPayRewardReq 6585 {Level 1|2} (empty callback, CommAck).
//  - Heliamber Season Supply (local-amber-card-v1, tab type AmberIAP 170, UIObjectAllUIIAPNew.InitTabAmber): the card
//    package (IAPConfig_Template 25101501, PackageType 3, DailyItems {res,18,8000}) in its own tab; same card fields and claim
//    (IAPHandler.SetClaimTime with TabType 170). The locked Heliamber Mine (Extra) 50 tells "Can be unlocked by purchasing
//    the Heliamber Season Supply" (LC_KINGDOMWAR_AMBER_FACTORY_TIPS, KVKPVECanyonHandler.GetBuildingConditionTips); the card
//    text promises "Receive: 1 Heliamber Mine" (LC_STORE_IAP_AMBER_CARD_BUFF1); KVKPVECanyonHandler.CheckCanBuildIronWorks4
//    needs DyConst can_build_green_crystal_ore.
// Own rules (no original server data): see the doc table. Every grant is one LocalRewardGranter booking (ledger source
// shop-gift-code / shop-growth-fund / shop-card / shop-first-pay), purchases stay free. The Heliamber card (own rule
// local-amber-card-v1) is sold and claimable only while the character's Heliamber season runs, once per season (Limited 1),
// pays its daily Heliamber into the season wallet and, while active, unlocks the Heliamber Mine (Extra).
public sealed record LocalGiftCode(string Code,LocalLoot[] Loots,long ExpiresMs);
public sealed record LocalGrowthFundSettings(int PackageId,int PricePackage,int VipLevel,string SubTitle,(int Level,long Gems)[] Rewards);
public sealed record LocalFirstPaySettings(int TabId,LocalLoot[] Day1,LocalLoot[] Day2);
public sealed record LocalAmberCardSettings(int PackageId,int TabId);
public sealed record LocalShopExtrasSettings(string Revision,LocalGiftCode[] GiftCodes,LocalGrowthFundSettings? GrowthFund,int[] Cards,int CardTabId,LocalFirstPaySettings? FirstPay,
    LocalAmberCardSettings? AmberCard=null)
{
    public const string RevisionPrefix="local-shop-extras-";
    public const int GiftCodeLength=10; // UIObjectGiftExchangeInputPage m_CharacterLimit
    public static LocalShopExtrasSettings? Current {get;}=Load(Environment.GetEnvironmentVariable("ROK_LOCAL_GAME_RULES"));
    public static LocalShopExtrasSettings? Load(string? path)
    {
        if(string.IsNullOrWhiteSpace(path))return null;
        using var doc=JsonDocument.Parse(File.ReadAllBytes(path));
        return Parse(doc.RootElement);
    }
    private static LocalLoot[] Loots(JsonElement e)
    {
        var loots=e.EnumerateArray().Select(l=>new LocalLoot(l[0].GetInt32(),l[1].GetInt32(),l[2].GetInt64())).ToArray();
        if(loots.Length==0 || loots.Any(l=>l.Value<=0 || l.Type is not (1 or 2) || l.Type==1 && l.SubType is <1 or >5))
            throw new InvalidDataException("Loot lists need resource (1,1..5,n) or item (2,id,n) entries");
        return loots;
    }
    private static bool On(JsonElement s,string name,out JsonElement section)=>s.TryGetProperty(name,out section) && section.GetProperty("enabled").GetBoolean();
    public static LocalShopExtrasSettings? Parse(JsonElement root)
    {
        if(!root.TryGetProperty("shopExtras",out var s) || !s.GetProperty("enabled").GetBoolean())return null;
        var revision=s.GetProperty("revision").GetString()??"";
        if(!revision.StartsWith(RevisionPrefix,StringComparison.Ordinal))throw new InvalidDataException("Shop extras revision must start with "+RevisionPrefix);
        var codes=new List<LocalGiftCode>();
        if(s.TryGetProperty("giftCodes",out var g))
            foreach(var c in g.EnumerateArray())
            {
                var code=(c.GetProperty("code").GetString()??"").Trim().ToUpperInvariant();
                if(code.Length!=GiftCodeLength || !code.All(char.IsAsciiLetterOrDigit))
                    throw new InvalidDataException("A gift code must be exactly "+GiftCodeLength+" ASCII letters/digits: "+code);
                codes.Add(new(code,Loots(c.GetProperty("loots")),c.TryGetProperty("expiresMs",out var e)?e.GetInt64():0));
            }
        if(codes.Select(c=>c.Code).Distinct().Count()!=codes.Count)throw new InvalidDataException("Gift codes must be unique");
        LocalGrowthFundSettings? fund=null;
        if(On(s,"growthFund",out var f))
        {
            var rewards=f.GetProperty("rewards").EnumerateArray().Select(r=>(r[0].GetInt32(),r[1].GetInt64())).ToArray();
            if(rewards.Length==0 || rewards.Select(r=>r.Item1).Distinct().Count()!=rewards.Length || rewards.Any(r=>r.Item1 is <1 or >25 || r.Item2<=0))
                throw new InvalidDataException("Growth fund rewards: distinct City Hall levels 1..25 with positive gems");
            fund=new(f.GetProperty("packageId").GetInt32(),f.GetProperty("pricePackage").GetInt32(),f.GetProperty("vipLevel").GetInt32(),
                f.GetProperty("subTitle").GetString()??"",rewards.OrderBy(r=>r.Item1).ToArray());
        }
        int[] cards=[];var cardTab=5;
        if(On(s,"cards",out var c2))
        {
            cards=c2.GetProperty("packages").EnumerateArray().Select(x=>x.GetInt32()).ToArray();
            cardTab=c2.GetProperty("tabId").GetInt32();
            if(cards.Length==0 || cards.Distinct().Count()!=cards.Length)throw new InvalidDataException("Distinct card packages required");
        }
        LocalFirstPaySettings? first=null;
        if(On(s,"firstPay",out var p))first=new(p.GetProperty("tabId").GetInt32(),Loots(p.GetProperty("day1")),Loots(p.GetProperty("day2")));
        LocalAmberCardSettings? amber=null;
        if(On(s,"amberCard",out var a))
        {
            amber=new(a.GetProperty("package").GetInt32(),a.GetProperty("tabId").GetInt32());
            if(cards.Contains(amber.PackageId) || cards.Length>0 && cardTab==amber.TabId)throw new InvalidDataException("The Heliamber card needs its own package and tab");
        }
        return new(revision,codes.ToArray(),fund,cards,cardTab,first,amber);
    }
}
public sealed record LocalCardPackage(LocalIapPackage Package,long ValidSeconds,LocalLoot[] Daily);
public sealed record LocalShopExtrasResult(int Code,string Reason,LocalRewardResult? Reward=null,byte[]? Extra=null);

public sealed class LocalShopExtras
{
    public const string GiftSource="shop-gift-code",FundSource="shop-growth-fund",CardSource="shop-card",FirstSource="shop-first-pay";
    public const int CdKeyLoot=521,CardDaily=2109,GrowthFund=2111,FirstPayReward=6585;
    public static readonly string[] Requests=["ApiCdKeyLootReq","ApiGetIapCardDailyItemReq","ApiGetIapGrowthFundReq","ApiGetFirstPayRewardReq"];
    public static LocalShopExtras? Current {get;private set;}
    public LocalShopExtrasSettings Settings {get;}
    private readonly Dictionary<int,LocalCardPackage> _cards=[];
    private readonly Dictionary<int,Dictionary<string,JsonElement>> _tabs;
    public string FundIapId {get;}="";
    public IReadOnlyDictionary<int,LocalCardPackage> Cards=>_cards;
    public const int AmberTabType=170; // IAPData.TabType.AmberIAP
    public const string AmberMineDyConst="can_build_green_crystal_ore"; // KVKPVECanyonHandler.CheckCanBuildIronWorks4 (presence test)
    public int AmberCardId=>Settings.AmberCard?.PackageId??0;
    // local-amber-card-v1: open and close time of the character's running Heliamber season (LocalEndgameStore), null = none.
    public static Func<long,(long OpenMs,long CloseMs)?>? AmberSeasonWindow {get;set;}
    private Func<LocalRewardGranter?> _rewards=()=>LocalItemUseStore.Current?.Rewards;
    public LocalRewardGranter Rewards=>_rewards()??throw new InvalidOperationException("local-shop-extras-v1 needs itemUse (shared reward booking)");
    private static readonly Regex Entry=new(@"\{\s*(item|res)\s*,\s*(\d+)\s*,\s*(\d+)\s*\}",RegexOptions.CultureInvariant);

    public LocalShopExtras(LocalShopExtrasSettings settings,VerifiedNativeRuleInput input,Func<LocalRewardGranter?>? rewards=null)
        :this(settings,input.Table("IAPConfig_Template"),input.Table("IAPConfig_IAPTabs"),input.Table("IAPConfig_IAPPrice"),rewards){}
    public LocalShopExtras(LocalShopExtrasSettings settings,IEnumerable<Dictionary<string,JsonElement>> templates,IEnumerable<Dictionary<string,JsonElement>> tabs,
        IEnumerable<Dictionary<string,JsonElement>> prices,Func<LocalRewardGranter?>? rewards=null)
    {
        Settings=settings;if(rewards is not null)_rewards=rewards;
        _tabs=tabs.ToDictionary(r=>r["ID"].GetInt32());
        var byId=templates.Where(r=>r["PackageID"].GetInt64() is >0 and <=int.MaxValue).ToDictionary(r=>(int)r["PackageID"].GetInt64());
        var priceIds=prices.ToDictionary(r=>r["price_id"].GetInt64(),r=>r["gplay_id"].GetString()??"");
        static LocalLoot[] Parse(string text)
        {
            var loots=Entry.Matches(text).Select(m=>new LocalLoot(m.Groups[1].Value=="item"?2:1,int.Parse(m.Groups[2].Value,CultureInfo.InvariantCulture),
                long.Parse(m.Groups[3].Value,CultureInfo.InvariantCulture))).ToArray();
            if(loots.Length!=Regex.Matches(text,@"\{").Count)throw new InvalidDataException("Unparsed package content "+text);
            return loots;
        }
        foreach(var id in settings.Cards)
        {
            if(!byId.TryGetValue(id,out var row) || row["PackageType"].GetInt64()!=3 || row["ValidTime"].GetInt64()<=0)
                throw new InvalidDataException("Card package "+id+" is no original PackageType 3 card");
            var daily=Parse(row["DailyItems"].GetString()??"");var content=Parse(row["Items"].GetString()??"");
            if(daily.Length==0)throw new InvalidDataException("Card package "+id+" has no daily items");
            var limited=row["Limited"].GetInt64();
            var package=new LocalIapPackage(id,settings.CardTabId,_cards.Count+1,priceIds.GetValueOrDefault(row["PriceID"].GetInt64(),""),row["Gem"].GetInt64(),
                limited>0?limited:9999,row["LimitedCD"].GetInt64(),content.Select(l=>(l.Type,l.SubType,l.Value)).ToArray(),row);
            _cards.Add(id,new(package,row["ValidTime"].GetInt64(),daily));
        }
        if(settings.Cards.Length>0 && !_tabs.ContainsKey(settings.CardTabId))throw new InvalidDataException("Unknown card tab");
        if(settings.AmberCard is { } amber)
        {
            if(!_tabs.TryGetValue(amber.TabId,out var tab) || tab["TabType"].GetInt32()!=AmberTabType)throw new InvalidDataException("Heliamber card tab must be an original AmberIAP tab");
            if(!byId.TryGetValue(amber.PackageId,out var row) || row["PackageType"].GetInt64()!=3 || row["ValidTime"].GetInt64()<=0)
                throw new InvalidDataException("Heliamber card "+amber.PackageId+" is no original PackageType 3 card");
            var daily=Parse(row["DailyItems"].GetString()??"");var content=Parse(row["Items"].GetString()??"");
            if(daily is not [{Type:1,SubType:LocalLostLandResources.Amber,Value:>0}] || content.Length>0)
                throw new InvalidDataException("Heliamber card "+amber.PackageId+" must pay exactly one daily Heliamber entry and no content");
            var limited=row["Limited"].GetInt64();
            var package=new LocalIapPackage(amber.PackageId,amber.TabId,1,priceIds.GetValueOrDefault(row["PriceID"].GetInt64(),""),row["Gem"].GetInt64(),
                limited>0?limited:9999,row["LimitedCD"].GetInt64(),[],row);
            _cards.Add(amber.PackageId,new(package,row["ValidTime"].GetInt64(),daily));
        }
        if(settings.GrowthFund is { } fund)
        {
            if(byId.ContainsKey(fund.PackageId) || _cards.ContainsKey(fund.PackageId))throw new InvalidDataException("Growth fund package id must be an own id outside IAPConfig_Template");
            if(!byId.TryGetValue(fund.PricePackage,out var priceRow))throw new InvalidDataException("Unknown growth fund price package");
            FundIapId=priceIds.GetValueOrDefault(priceRow["PriceID"].GetInt64(),"");
            if(!_tabs.ContainsKey(6))throw new InvalidDataException("Original growth fund tab 6 required");
        }
        if(settings.FirstPay is { } first && !_tabs.ContainsKey(first.TabId))throw new InvalidDataException("Unknown first-pay tab");
    }
    public static void Install(LocalShopExtrasSettings? settings,VerifiedNativeRuleInput input)=>Current=settings is null?null:new(settings,input);
    internal static void InstallForTest(LocalShopExtras? extras)=>Current=extras;

    // Without itemUse (no shared reward booking) nothing is taken over: the requests stay with the idle net.
    public bool HandlesApi(int api,bool fakePayment)=>_rewards() is not null && api switch
    {
        CdKeyLoot=>Settings.GiftCodes.Length>0,
        CardDaily=>fakePayment && _cards.Count>0,
        GrowthFund=>fakePayment && Settings.GrowthFund is not null,
        FirstPayReward=>fakePayment && Settings.FirstPay is not null,
        _=>false
    };
    public bool OwnsPackage(int id)=>_rewards() is not null && (_cards.ContainsKey(id) || Settings.GrowthFund?.PackageId==id);
    private (long OpenMs,long CloseMs)? AmberSeason(long character)=>AmberCardId!=0 && LocalLostLandResources.Wallet is not null?AmberSeasonWindow?.Invoke(character):null;

    // ---------------------------------------------------------------- storage
    private static void Ensure(NpgsqlConnection db,NpgsqlTransaction? tx)=>LocalRewardGranter.Exec(db,tx,"""
        CREATE TABLE IF NOT EXISTS local_shop_cards(
          character_id bigint NOT NULL REFERENCES characters(id),package_id integer NOT NULL,expire_ms bigint NOT NULL,claim_ms bigint NOT NULL DEFAULT 0,
          buy_count integer NOT NULL DEFAULT 0,updated_ms bigint NOT NULL,PRIMARY KEY(character_id,package_id));
        """);
    private static long DayOf(long ms)=>LocalResetClock.Utc.DayIndex(ms);
    public sealed record CardState(long ExpireMs,long ClaimMs,int BuyCount);
    public Dictionary<int,CardState> CardStates(NpgsqlConnection db,NpgsqlTransaction? tx,long character)
    {
        var result=new Dictionary<int,CardState>();
        if(LocalRewardGranter.Scalar(db,tx,"SELECT to_regclass('local_shop_cards') IS NOT NULL") is not true)return result;
        using var c=LocalRewardGranter.Cmd(db,tx,"SELECT package_id,expire_ms,claim_ms,buy_count FROM local_shop_cards WHERE character_id=$1",character);
        using var r=c.ExecuteReader();
        while(r.Read())result[r.GetInt32(0)]=new(r.GetInt64(1),r.GetInt64(2),r.GetInt32(3));
        return result;
    }
    private static bool AnyPurchase(NpgsqlConnection db,NpgsqlTransaction? tx,long character)=>
        LocalRewardGranter.Scalar(db,tx,"SELECT to_regclass('local_fake_payment_v1_purchases') IS NOT NULL") is true &&
        LocalRewardGranter.Scalar(db,tx,"SELECT EXISTS(SELECT 1 FROM local_fake_payment_v1_purchases WHERE character_id=$1)",character) is true ||
        LocalRewardGranter.Scalar(db,tx,"SELECT EXISTS(SELECT 1 FROM local_reward_ledger WHERE character_id=$1 AND (source=$2 AND grant_key LIKE 'buy:%' OR source=$3 AND grant_key='buy'))",
            character,CardSource,FundSource) is true;
    private static string[] Keys(NpgsqlConnection db,NpgsqlTransaction? tx,long character,string source)
    {
        var list=new List<string>();
        using var c=LocalRewardGranter.Cmd(db,tx,"SELECT grant_key,created_ms FROM local_reward_ledger WHERE character_id=$1 AND source=$2 ORDER BY id",character,source);
        using var r=c.ExecuteReader();while(r.Read())list.Add(r.GetString(0)+"@"+r.GetInt64(1).ToString(CultureInfo.InvariantCulture));
        return list.ToArray();
    }
    private static int HallLevel(NpgsqlConnection db,NpgsqlTransaction? tx,long character)=>
        LocalRewardGranter.Scalar(db,tx,"SELECT max(level) FROM buildings WHERE character_id=$1 AND kind='city_hall'",character) is int l?l:0;
    private static string Key()=>Guid.NewGuid().ToString("N");

    // ---------------------------------------------------------------- gift codes (521)
    public LocalShopExtrasResult RedeemGiftCode(long account,long character,string? raw,bool itemsDeliverable)
    {
        var text=(raw??"").Trim().ToUpperInvariant();
        var code=Settings.GiftCodes.FirstOrDefault(c=>c.Code==text);
        if(code is null)return new(LocalRewardGranter.Ok,"record_not_found");
        var rewards=Rewards;
        if(code.ExpiresMs>0 && rewards.NowMs>code.ExpiresMs)return new(LocalRewardGranter.Ok,"cdkey_expired");
        if(code.Loots.Any(l=>l.Type==2) && !itemsDeliverable)return new(LocalRewardGranter.Forbidden,"items-not-ready");
        if(rewards.Exists(character,GiftSource,code.Code))return new(LocalRewardGranter.Ok,"cdkey_already_used");
        var granted=rewards.Grant(account,character,GiftSource,code.Code,code.Loots,meta:new{rule=Settings.Revision,code=code.Code});
        if(!granted.Success)return new(LocalRewardGranter.Forbidden,granted.Reason,granted);
        return new(LocalRewardGranter.Ok,granted.Replayed?"cdkey_already_used":"success",granted);
    }

    // ---------------------------------------------------------------- growth fund
    public (int Status,int[] Gained) FundState(NpgsqlConnection db,NpgsqlTransaction? tx,long character)
    {
        var fund=Settings.GrowthFund!;var keys=Keys(db,tx,character,FundSource).Select(k=>k.Split('@')[0]).ToArray();
        if(!keys.Contains("buy"))return(0,[]);
        var gained=keys.Where(k=>k.StartsWith("lvl:",StringComparison.Ordinal)).Select(k=>int.Parse(k[4..],CultureInfo.InvariantCulture)).Order().ToArray();
        return(gained.Length>=fund.Rewards.Length?2:1,gained);
    }
    public LocalShopExtrasResult BuyFund(long account,long character,string key)
    {
        var fund=Settings.GrowthFund!;var rewards=Rewards;
        var vip=LocalShopRules.VipRules;
        using(var db=rewards.Open())
            if(FundState(db,null,character).Status!=0)return new(LocalRewardGranter.Forbidden,"growth-fund-owned");
        if(fund.VipLevel>0 && (vip is null || VipLevel(account,character)<fund.VipLevel))return new(LocalRewardGranter.Forbidden,"vip-level-too-low");
        var granted=rewards.Grant(account,character,FundSource,"buy",[],meta:new{rule=Settings.Revision,package=fund.PackageId,purchaseKey=key});
        return granted.Success && !granted.Replayed?new(LocalRewardGranter.Ok,"growth-fund-bought",granted):new(LocalRewardGranter.Forbidden,granted.Replayed?"growth-fund-owned":granted.Reason,granted);
    }
    private static int VipLevel(long account,long character)
    {
        try
        {
            using var db=LocalItemUseStore.Current!.OpenRewards();
            if(LocalRewardGranter.Scalar(db,null,"SELECT to_regclass('local_vip_v1_state') IS NOT NULL") is not true)return 0;
            var points=LocalRewardGranter.Scalar(db,null,"SELECT vip_points FROM local_vip_v1_state WHERE character_id=$1",character) as long? ?? 0;
            return LocalShopRules.VipRules!.LevelFor(points).Level;
        }
        catch(PostgresException){return 0;}
    }
    public LocalShopExtrasResult ClaimFund(long account,long character,int level)
    {
        var fund=Settings.GrowthFund!;var rewards=Rewards;
        var reward=fund.Rewards.FirstOrDefault(r=>r.Level==level);
        if(reward.Level==0)return new(LocalRewardGranter.BadParam,"unknown-level");
        using(var db=rewards.Open())
        {
            var state=FundState(db,null,character);
            if(state.Status==0)return new(LocalRewardGranter.Forbidden,"growth-fund-not-bought");
            if(state.Gained.Contains(level))return new(LocalRewardGranter.Forbidden,"already-claimed");
            if(HallLevel(db,null,character)<level)return new(LocalRewardGranter.Forbidden,"city-hall-too-low");
        }
        var granted=rewards.Grant(account,character,FundSource,"lvl:"+level.ToString(CultureInfo.InvariantCulture),[new LocalLoot(1,5,reward.Gems)],meta:new{rule=Settings.Revision,level});
        return granted.Success && !granted.Replayed?new(LocalRewardGranter.Ok,"claimed",granted):new(LocalRewardGranter.Forbidden,granted.Replayed?"already-claimed":granted.Reason,granted);
    }
    public Dictionary<string,object?> FundAck(long character)
    {
        using var db=Rewards.Open();var s=FundState(db,null,character);
        return new(){["Status"]=s.Status,["Gained"]=s.Gained.Cast<object>().ToArray()};
    }

    // ---------------------------------------------------------------- cards (2109)
    public LocalShopExtrasResult BuyCard(long account,long character,int packageId,string key)
    {
        var card=_cards[packageId];var rewards=Rewards;var now=rewards.NowMs;
        var season=packageId==AmberCardId?AmberSeason(character):null;
        if(packageId==AmberCardId && season is null)return new(LocalRewardGranter.Forbidden,"heliamber-season-not-running");
        var gains=new List<LocalLoot>();
        if(card.Package.GrantGems>0)gains.Add(new(1,5,card.Package.GrantGems));
        gains.AddRange(card.Package.GrantResources.Select(r=>new LocalLoot(1,r.Type,r.Count)));
        gains.AddRange(card.Package.GrantItems.Select(i=>new LocalLoot(2,i.Id,i.Count)));
        var limited=card.Package.Row["Limited"].GetInt64();
        var granted=rewards.Grant(account,character,CardSource,"buy:"+packageId.ToString(CultureInfo.InvariantCulture)+":"+key,gains,null,(db,tx)=>
        {
            Ensure(db,tx);
            var old=CardStates(db,tx,character).GetValueOrDefault(packageId);
            if(limited>0 && (season is { } window?SeasonBuys(db,tx,character,packageId,window.OpenMs):old?.BuyCount??0)>=limited)throw new LocalRewardDenied("card-sold-out");
            // Own rule: a card bought while active is extended from its current end, otherwise it runs from now.
            var start=old is not null && old.ExpireMs>=now?old.ExpireMs:now;
            LocalRewardGranter.Exec(db,tx,"""
                INSERT INTO local_shop_cards(character_id,package_id,expire_ms,claim_ms,buy_count,updated_ms) VALUES($1,$2,$3,0,1,$4)
                ON CONFLICT(character_id,package_id) DO UPDATE SET expire_ms=excluded.expire_ms,buy_count=local_shop_cards.buy_count+1,updated_ms=excluded.updated_ms
                """,character,packageId,checked(start+card.ValidSeconds*1000),now);
        },new{rule=Settings.Revision,package=packageId,validSeconds=card.ValidSeconds});
        return granted.Success?new(LocalRewardGranter.Ok,"card-bought",granted):new(LocalRewardGranter.Forbidden,granted.Reason,granted);
    }
    public LocalShopExtrasResult ClaimCard(long account,long character,int packageId)
    {
        if(!_cards.TryGetValue(packageId,out var card))return new(LocalRewardGranter.BadParam,"unknown-card");
        var rewards=Rewards;var now=rewards.NowMs;
        // local-amber-card-v1: the daily Heliamber goes into the season wallet (no city resource), only while the season runs.
        var amber=packageId==AmberCardId;
        if(amber && AmberSeason(character) is null)return new(LocalRewardGranter.Forbidden,"heliamber-season-not-running");
        var granted=rewards.Grant(account,character,CardSource,"claim:"+packageId.ToString(CultureInfo.InvariantCulture)+":"+DayOf(now).ToString(CultureInfo.InvariantCulture),amber?[]:card.Daily,null,(db,tx)=>
        {
            Ensure(db,tx);
            var state=CardStates(db,tx,character).GetValueOrDefault(packageId);
            if(state is null || state.ExpireMs<now)throw new LocalRewardDenied("card-not-active");
            if(state.ClaimMs>0 && DayOf(state.ClaimMs)>=DayOf(now))throw new LocalRewardDenied("card-claimed-today");
            LocalRewardGranter.Exec(db,tx,"UPDATE local_shop_cards SET claim_ms=$3,updated_ms=$3 WHERE character_id=$1 AND package_id=$2",character,packageId,now);
            if(amber)
            {
                LocalRewardGranter.Exec(db,tx,"SELECT 1 FROM characters WHERE id=$1 FOR UPDATE",character);
                LocalLostLandResources.Wallet!.Add(db,tx,character,LocalLostLandResources.Amber,card.Daily[0].Value,now,CardSource,new{package=packageId});
            }
        },new{rule=Settings.Revision,package=packageId,heliamber=amber?card.Daily[0].Value:0});
        if(!granted.Success || granted.Replayed)return new(LocalRewardGranter.Forbidden,granted.Replayed?"card-claimed-today":granted.Reason,granted);
        return new(LocalRewardGranter.Ok,"card-claimed",granted);
    }

    // local-amber-card-v1: Limited counts per Heliamber season (IAPConfig_Template Reset 4; own reading), i.e. purchases since it opened.
    private static long SeasonBuys(NpgsqlConnection db,NpgsqlTransaction? tx,long character,int packageId,long openMs)=>
        LocalRewardGranter.Scalar(db,tx,"SELECT count(*) FROM local_reward_ledger WHERE character_id=$1 AND source=$2 AND grant_key LIKE $3 AND created_ms>=$4",
            character,CardSource,"buy:"+packageId.ToString(CultureInfo.InvariantCulture)+":%",openMs) is long n?n:0;
    // DyConst can_build_green_crystal_ore while the character's Heliamber card is active in a running Heliamber season.
    public bool AmberMineUnlocked(long character)
    {
        if(_rewards() is null || AmberSeason(character) is null)return false;
        using var db=Rewards.Open();
        return CardStates(db,null,character).GetValueOrDefault(AmberCardId) is { } state && state.ExpireMs>=Rewards.NowMs;
    }

    // ---------------------------------------------------------------- first purchase reward (6585 / 6586)
    public int FirstPayStage(NpgsqlConnection db,NpgsqlTransaction? tx,long character,long now)
    {
        var keys=Keys(db,tx,character,FirstSource).ToDictionary(k=>k.Split('@')[0],k=>long.Parse(k.Split('@')[1],CultureInfo.InvariantCulture));
        if(!keys.ContainsKey("day1"))return AnyPurchase(db,tx,character)?10:0;
        if(keys.ContainsKey("day2"))return 22;
        return DayOf(now)>DayOf(keys["day1"])?21:20;
    }
    public LocalShopExtrasResult ClaimFirstPay(long account,long character,int level)
    {
        var first=Settings.FirstPay!;var rewards=Rewards;var now=rewards.NowMs;
        int stage;using(var db=rewards.Open())stage=FirstPayStage(db,null,character,now);
        var claimable=level==1?stage/10==1:level==2 && stage%10==1;
        if(!claimable)return new(LocalRewardGranter.Forbidden,"first-pay-not-claimable");
        var granted=rewards.Grant(account,character,FirstSource,level==1?"day1":"day2",level==1?first.Day1:first.Day2,meta:new{rule=Settings.Revision,level});
        return granted.Success && !granted.Replayed?new(LocalRewardGranter.Ok,"first-pay-claimed",granted):new(LocalRewardGranter.Forbidden,granted.Replayed?"already-claimed":granted.Reason,granted);
    }
    private static Dictionary<string,object?> LootList(IEnumerable<LocalLoot> loots)=>new()
        {["Loots"]=loots.Select(l=>(object)new Dictionary<string,object?>{["Type"]=l.Type,["SubType"]=l.SubType,["Value"]=l.Value}).ToArray()};
    private string S(Dictionary<string,JsonElement> r,string k)=>r.TryGetValue(k,out var v) && v.ValueKind==JsonValueKind.String?v.GetString()??"":"";
    private long L(Dictionary<string,JsonElement> r,string k)=>r.TryGetValue(k,out var v) && v.ValueKind==JsonValueKind.Number?v.GetInt64():0;
    public Dictionary<string,object?>? FirstPayNtf(long character)
    {
        if(Settings.FirstPay is not { } first || _rewards() is null)return null;
        int stage;using(var db=Rewards.Open())stage=FirstPayStage(db,null,character,Rewards.NowMs);
        var tab=_tabs[first.TabId];
        return new()
        {
            ["FirstPay"]=new Dictionary<string,object?>
            {
                ["Sort"]=(int)L(tab,"TabOrder"),["Type"]=(int)L(tab,"TabType"),["Title"]=S(tab,"TabTitle"),["TopText1"]=S(tab,"TopText1"),
                ["TopText2"]=S(tab,"TopText2"),["TopText3"]=S(tab,"TopText3"),["DESC"]=S(tab,"DESC"),["Icon"]=S(tab,"Icon"),["Info"]=S(tab,"Info"),
                ["Loots"]=LootList(first.Day2),["FirstLoots"]=LootList(first.Day1),["Stage"]=stage,["Show"]=stage!=22,["Complete"]=stage==22,
                ["HideTime"]=true,["rewards"]=Array.Empty<object>()
            }
        };
    }

    // ---------------------------------------------------------------- ApiIapAck additions
    public void PatchIapList(Dictionary<string,object?> list,long character,LocalFakePaymentCatalog catalog)
    {
        if(_rewards() is null)return; // without itemUse nothing is added
        using var db=Rewards.Open();var now=Rewards.NowMs;
        if(Settings.GrowthFund is { } fund)
        {
            var tab=_tabs[6];var (status,gained)=FundState(db,null,character);
            list["GrowthFund"]=new Dictionary<string,object?>
            {
                ["Status"]=status,["VipLvl"]=fund.VipLevel,["PackageId"]=fund.PackageId,["IapId"]=FundIapId,["Sort"]=(int)L(tab,"TabOrder"),["Type"]=6,
                ["Title"]=S(tab,"TabTitle"),["TopText1"]=S(tab,"TopText1"),["TopText2"]=S(tab,"TopText2"),["TopText3"]=S(tab,"TopText3"),["Desc"]=S(tab,"DESC"),
                ["Rewards"]=fund.Rewards.Select(r=>(object)new Dictionary<string,object?>
                {
                    ["Lvl"]=r.Level,["Loots"]=LootList([new LocalLoot(1,5,r.Gems)]),["Title"]="",["SubTitle"]=fund.SubTitle,["Gained"]=gained.Contains(r.Level)
                }).ToArray(),
                ["Icon"]=S(tab,"Icon"),["Info"]=S(tab,"Info"),["HideTime"]=true,["ItemID"]=0,["KoreaIapId"]="",["VoucherIds"]=Array.Empty<object>()
            };
        }
        if(_cards.Count>0)
        {
            var states=CardStates(db,null,character);
            // local-amber-card-v1: the Heliamber card tab only while the character's Heliamber season runs.
            var season=AmberSeason(character);
            foreach(var group in _cards.Values.GroupBy(c=>c.Package.TabId).Where(g=>g.Key!=Settings.AmberCard?.TabId || season is not null))
            {
                long Bought(int id)=>id==AmberCardId?SeasonBuys(db,null,character,id,season!.Value.OpenMs):states.GetValueOrDefault(id)?.BuyCount??0;
                var tab=catalog.TabFor(group.Key,group.Select(c=>c.Package),Bought);
                foreach(var entry in ((object[])tab["List"]!).Cast<Dictionary<string,object?>>())
                {
                    var id=(int)entry["PackageId"]!;var card=_cards[id];var state=states.GetValueOrDefault(id);
                    entry["CardLastTime"]=checked(card.ValidSeconds*1000);entry["CardExpireTime"]=state?.ExpireMs??0L;entry["CardClaimTime"]=state?.ClaimMs??0L;
                    entry["DailyLoots"]=LootList(card.Daily);entry["LifeLimit"]=0;
                    // InitTabAmber counts the sale down in its last day (EndTime); the card is sold until the season closes.
                    if(id==AmberCardId)entry["EndTime"]=season!.Value.CloseMs;
                }
                list["List"]=((object?[])list["List"]!).Append(tab).ToArray();
            }
        }
        if(Settings.FirstPay is not null)
        {
            var stage=FirstPayStage(db,null,character,now);
            if(stage>0){list["FirstCharged"]=true;list["IsFirstPayed"]=true;}
        }
    }
}
