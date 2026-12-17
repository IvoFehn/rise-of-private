using System.Text.Json;
using Npgsql;
using Rok.Inventory;

namespace Rok.CityUpgradeV286;

// local-vip-shop-v1 (own rules, docs/local-rules/vip-shop.md): daily free VIP
// chest (vip_VIP.FreeGiftReward), VIP shop, SVIP black market and SVIP wheel.
// Every change is one transaction with an exact event row; item deliveries use
// the shared inventory continuation (kind local-vip-shop-item-r1) and are proven
// from the stored rows only, so switching the rule off keeps history valid.
public sealed partial class CityUpgradeStore
{
    public const string VipShopItemKind="local-vip-shop-item-r1";
    public const string VipShopAuditKind="local_vip_shop_v1";
    public bool VipShopEnabled=>LocalVipShopRules.Current is not null && VipEnabled;
    internal static void EnsureVipShopTables(NpgsqlConnection db,NpgsqlTransaction tx)=>Exec(db,tx,"""
        CREATE TABLE IF NOT EXISTS local_vip_shop_v1_state(
         character_id bigint PRIMARY KEY REFERENCES characters(id),special_points bigint NOT NULL CHECK(special_points>=0),
         normal_spent bigint NOT NULL CHECK(normal_spent>=0),last_free_chest_ms bigint NOT NULL,
         last_free_roulette_ms bigint NOT NULL,updated_ms bigint NOT NULL);
        CREATE TABLE IF NOT EXISTS local_vip_shop_v1_events(
         id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,character_id bigint NOT NULL REFERENCES characters(id),
         operation_key text NOT NULL,kind text NOT NULL CHECK(kind IN ('free-chest','vip-shop','black-market','roulette')),
         offer_id integer NOT NULL,period_ms bigint NOT NULL,count bigint NOT NULL CHECK(count>0),terms jsonb NOT NULL,
         item_operation_key text,created_ms bigint NOT NULL,UNIQUE(character_id,operation_key),UNIQUE(character_id,item_operation_key));
        """);
    private static LocalVipShopState ShopState(NpgsqlConnection db,NpgsqlTransaction tx,long character,long now)
    {
        using(var c=Cmd(db,tx,"SELECT special_points,normal_spent,last_free_chest_ms,last_free_roulette_ms FROM local_vip_shop_v1_state WHERE character_id=$1",character))
        using(var r=c.ExecuteReader())
            if(r.Read())return new(r.GetInt64(0),r.GetInt64(1),r.GetInt64(2),r.GetInt64(3));
        Exec(db,tx,"INSERT INTO local_vip_shop_v1_state VALUES($1,0,0,0,0,$2)",character,now);
        return new(0,0,0,0);
    }
    private (NpgsqlConnection Db,NpgsqlTransaction Tx,LocalVipState? Vip,LocalVipShopState Shop,long Now) OpenVipShop(long account,long character)
    {
        var db=_data.OpenConnection();var tx=db.BeginTransaction();
        try
        {
            Own(db,tx,account,character);EnsureVipTables(db,tx);EnsureVipShopTables(db,tx);
            var now=Now;return(db,tx,ReadVip(db,tx,character),ShopState(db,tx,character,now),now);
        }
        catch{tx.Dispose();db.Dispose();throw;}
    }
    public (LocalVipState? Vip,LocalVipShopState Shop) VipShopSnapshot(long account,long character)
    {
        var (db,tx,vip,shop,_)=OpenVipShop(account,character);
        using(db)using(tx){tx.Commit();return(vip,shop);}
    }
    private static long Bought(NpgsqlConnection db,NpgsqlTransaction tx,long character,string kind,int offer,long period)=>
        (long)Scalar(db,tx,"SELECT coalesce(sum(count),0)::bigint FROM local_vip_shop_v1_events WHERE character_id=$1 AND kind=$2 AND offer_id=$3 AND period_ms=$4",
            character,kind,offer,period)!;

    // ApiVipShopDetailAck: own catalogue, Amount = remaining stock of the window.
    public Dictionary<string,object?> VipShopDetail(long account,long character)
    {
        var rules=LocalVipShopRules.Current??throw new InvalidOperationException("VIP shop disabled");
        var (db,tx,_,_,now)=OpenVipShop(account,character);
        using(db)using(tx)
        {
            var period=LocalVipShopRules.PeriodStart(rules.ShopRefreshSeconds,now);
            var items=rules.Slots.Select(s=>(object)new Dictionary<string,object?>
            {
                ["SlotId"]=s.Slot,["Type"]=s.Type,["SubType"]=s.SubType,["Price"]=(int)s.Price,["DisCount"]=s.Discount,
                ["Amount"]=(int)Math.Max(0,s.Amount-Bought(db,tx,character,"vip-shop",s.Slot,period)),["VipLvl"]=s.VipLevel,
                ["Weight"]=s.Weight,["PriceType"]=s.PriceType
            }).ToArray();
            tx.Commit();
            return new()
            {
                ["Refresh"]=new Dictionary<string,object?>{["Next"]=LocalVipShopRules.PeriodEnd(rules.ShopRefreshSeconds,now),["Method"]="",["Value"]=0L},
                ["Items"]=items
            };
        }
    }
    public Dictionary<string,object?> BlackMarketDetail(long account,long character)
    {
        var rules=LocalVipShopRules.Current??throw new InvalidOperationException("VIP shop disabled");
        var (db,tx,vip,_,now)=OpenVipShop(account,character);
        using(db)using(tx)
        {
            var period=LocalVipShopRules.PeriodStart(rules.BlackMarketRefreshSeconds,now);
            // A locked market lists nothing (own rule); the client asks only as SVIP.
            var items=rules.BlackMarketEnabled && vip is not null && rules.SvipActive(vip.Points)
                ?rules.Offers(character,period).Select(o=>(object)BlackMarketItem(o,Math.Max(0,o.Num-Bought(db,tx,character,"black-market",o.Id,period)))).ToArray()
                :[];
            tx.Commit();
            return new(){["Items"]=items,["NextRefreshTime"]=LocalVipShopRules.PeriodEnd(rules.BlackMarketRefreshSeconds,now)};
        }
    }
    public static Dictionary<string,object?> BlackMarketItem(LocalBlackMarketOffer o,long left)=>new()
    {
        ["Id"]=o.Id,["Weight"]=o.Weight,["Type"]=o.Type,["SubType"]=o.SubType,["Price"]=o.Price,
        ["Discount"]=o.Discount,["Num"]=left,["Special"]=o.Special
    };
    public Dictionary<string,object?> RouletteInfo(long account,long character)
    {
        var rules=LocalVipShopRules.Current??throw new InvalidOperationException("VIP shop disabled");
        var (db,tx,_,shop,now)=OpenVipShop(account,character);
        using(db)using(tx)
        {
            tx.Commit();
            return new()
            {
                ["FreeClaimed"]=!rules.RouletteFreeDaily || shop.LastFreeRouletteMs>=now-now%DayMs,
                ["Slots"]=rules.Wheel.Select(w=>(object)new Dictionary<string,object?>
                    {["Id"]=w.Id,["Point"]=w.Point,["Weight"]=w.Weight,["Color"]=w.Color,["Rank"]=w.Rank}).ToArray(),
                ["Price"]=rules.RoulettePrice
            };
        }
    }

    public LocalVipShopResult ClaimFreeVipChest(long account,long character,string key,Action? beforeCommit=null)
    {
        var rules=LocalVipShopRules.Current;
        if(rules is not {FreeChest:true} || !VipEnabled)return new(false,"vip-free-chest-disabled");
        RequireKey(key);
        var (db,tx,vip,shop,now)=OpenVipShop(account,character);
        using(db)using(tx)
        {
            if(Replay(db,tx,character,key,"free-chest",0) is {} replay){tx.Commit();return replay;}
            if(vip is null)return new(false,"vip-login-required");
            // Original client: claimable when the last claim is before today's UTC midnight.
            if(shop.LastFreeChestMs>=now-now%DayMs)return new(false,"vip-chest-already-claimed",vip,shop);
            var level=rules.Level(vip.Points);
            return Commit(db,tx,account,character,key,"free-chest",level,1,now-now%DayMs,vip,shop,shop with{LastFreeChestMs=now},
                rules.FreeChestFor(vip.Points),null,[],now,beforeCommit);
        }
    }
    public LocalVipShopResult BuyVipShopSlot(long account,long character,int slotId,int type,int subType,long amount,string key,Action? beforeCommit=null)
    {
        var rules=LocalVipShopRules.Current;
        if(rules is not {ShopEnabled:true} || !VipEnabled)return new(false,"vip-shop-disabled");
        RequireKey(key);
        var slot=rules.Slots.FirstOrDefault(s=>s.Slot==slotId);
        if(slot is null || slot.Type!=type || slot.SubType!=subType)return new(false,"vip-shop-slot-differs");
        if(amount<=0 || amount>slot.Amount)return new(false,"invalid-vip-shop-amount");
        var (db,tx,vip,shop,now)=OpenVipShop(account,character);
        using(db)using(tx)
        {
            if(Replay(db,tx,character,key,"vip-shop",slotId) is {} replay){tx.Commit();return replay;}
            if(vip is null)return new(false,"vip-login-required");
            if(rules.Level(vip.Points)<slot.VipLevel)return new(false,"vip-level-too-low",vip,shop);
            var period=LocalVipShopRules.PeriodStart(rules.ShopRefreshSeconds,now);
            if(checked(Bought(db,tx,character,"vip-shop",slotId,period)+amount)>slot.Amount)return new(false,"vip-shop-sold-out",vip,shop);
            var total=checked(slot.Price*amount);
            return Commit(db,tx,account,character,key,"vip-shop",slotId,amount,period,vip,shop,shop,
                [new(slot.Type,slot.SubType,amount)],new(LocalVipShopRules.GemCurrency,slot.Price,total,0,0),[],now,beforeCommit);
        }
    }
    public LocalVipShopResult BuyBlackMarketOffer(long account,long character,int offerId,long count,string key,Action? beforeCommit=null)
    {
        var rules=LocalVipShopRules.Current;
        if(rules is not {BlackMarketEnabled:true} || !VipEnabled)return new(false,"black-market-disabled");
        RequireKey(key);
        if(count<=0)return new(false,"invalid-black-market-count");
        var (db,tx,vip,shop,now)=OpenVipShop(account,character);
        using(db)using(tx)
        {
            if(Replay(db,tx,character,key,"black-market",offerId) is {} replay){tx.Commit();return replay;}
            if(vip is null)return new(false,"vip-login-required");
            if(!rules.SvipActive(vip.Points))return new(false,"black-market-locked",vip,shop);
            var period=LocalVipShopRules.PeriodStart(rules.BlackMarketRefreshSeconds,now);
            var offer=rules.Offers(character,period).FirstOrDefault(o=>o.Id==offerId);
            if(offer is null)return new(false,"black-market-offer-not-listed",vip,shop);
            if(count>offer.Num || checked(Bought(db,tx,character,"black-market",offerId,period)+count)>offer.Num)return new(false,"black-market-sold-out",vip,shop);
            var total=checked(offer.Price*count);
            if(shop.SpecialPoints<total)return new(false,"insufficient-special-points",vip,shop);
            var after=shop with{SpecialPoints=shop.SpecialPoints-total};
            return Commit(db,tx,account,character,key,"black-market",offerId,count,period,vip,shop,after,
                [new(offer.Type,offer.SubType,count)],new(LocalVipShopRules.SpecialPointCurrency,offer.Price,total,shop.SpecialPoints,after.SpecialPoints),[],now,beforeCommit);
        }
    }
    public LocalVipShopResult RollVipRoulette(long account,long character,int times,bool free,string key,Func<long>? roll=null,Action? beforeCommit=null)
    {
        var rules=LocalVipShopRules.Current;
        if(rules is not {RouletteEnabled:true} || !VipEnabled)return new(false,"roulette-disabled");
        RequireKey(key);
        if(free)times=Math.Max(times,1);
        if(free?times!=1:!rules.RouletteTimes.Contains(times))return new(false,"invalid-roulette-times");
        var (db,tx,vip,shop,now)=OpenVipShop(account,character);
        using(db)using(tx)
        {
            if(Replay(db,tx,character,key,"roulette",times) is {} replay){tx.Commit();return replay;}
            if(vip is null)return new(false,"vip-login-required");
            if(!rules.SvipActive(vip.Points))return new(false,"roulette-locked",vip,shop);
            LocalVipShopPayment? payment=null;var after=shop;
            if(free)
            {
                if(!rules.RouletteFreeDaily || shop.LastFreeRouletteMs>=now-now%DayMs)return new(false,"roulette-free-spin-used",vip,shop);
                after=after with{LastFreeRouletteMs=now};
            }
            else
            {
                var normal=rules.NormalPoints(vip.Points,shop.NormalSpent);var total=checked(rules.RoulettePrice*times);
                if(normal<total)return new(false,"insufficient-normal-points",vip,shop);
                payment=new(LocalVipShopRules.NormalPointCurrency,rules.RoulettePrice,total,normal,normal-total);
                after=after with{NormalSpent=checked(shop.NormalSpent+total)};
            }
            Func<long> next=roll??(()=>rules.RandomRoll());
            var slots=Enumerable.Range(0,times).Select(_=>rules.SpinAt(next())).ToArray();
            after=after with{SpecialPoints=checked(after.SpecialPoints+slots.Sum(s=>s.Point))};
            return Commit(db,tx,account,character,key,"roulette",times,times,now-now%DayMs,vip,shop,after,[],payment,
                slots.Select(s=>s.Id).ToArray(),now,beforeCommit);
        }
    }

    private static void RequireKey(string key)
    {if(!System.Text.RegularExpressions.Regex.IsMatch(key,"^[a-f0-9]{32}$"))throw new ArgumentException("Unique received-command key required");}
    private LocalVipShopResult? Replay(NpgsqlConnection db,NpgsqlTransaction tx,long character,string key,string kind,int offer)
    {
        string? stored;string? itemKey;
        using(var c=Cmd(db,tx,"SELECT terms::text,item_operation_key,kind,offer_id FROM local_vip_shop_v1_events WHERE character_id=$1 AND operation_key=$2",character,key))
        using(var r=c.ExecuteReader())
        {
            if(!r.Read())return null;
            if(r.GetString(2)!=kind || r.GetInt32(3)!=offer)throw new NativeItemOperationConflictException();
            stored=r.GetString(0);itemKey=r.IsDBNull(1)?null:r.GetString(1);
        }
        var evt=itemKey is null?0:(long)Scalar(db,tx,"SELECT item_event_id FROM native_item_continuations WHERE character_id=$1 AND operation_key=$2",character,itemKey)!;
        return new(true,"internal-command-replay",ReadVip(db,tx,character),ShopState(db,tx,character,Now),evt,JsonSerializer.Deserialize<LocalVipShopTerms>(stored),true);
    }
    private LocalVipShopResult Commit(NpgsqlConnection db,NpgsqlTransaction tx,long account,long character,string key,string kind,int offer,long count,long period,
        LocalVipState vip,LocalVipShopState shop,LocalVipShopState after,IReadOnlyList<LocalVipReward> rewards,LocalVipShopPayment? payment,int[] roulette,long now,Action? beforeCommit)
    {
        var rules=LocalVipShopRules.Current!;
        // Resources: rewarded resources plus the gem payment, exact before/after.
        var deltas=new SortedDictionary<int,long>();
        foreach(var r in rewards.Where(r=>r.Type==1))deltas[r.SubType]=checked(deltas.GetValueOrDefault(r.SubType)+r.Value);
        if(payment is {Currency:LocalVipShopRules.GemCurrency})deltas[5]=checked(deltas.GetValueOrDefault(5)-payment.Total);
        long Balance(int type)=>Scalar(db,tx,"SELECT amount FROM resources WHERE character_id=$1 AND kind=$2",character,ResourceKind(type)) is long value && value>=0
            ?value:throw new InvalidDataException("Owned nonnegative resource balance required");
        var resources=new List<LocalIapResourceChange>();
        foreach(var (type,delta) in deltas.Where(d=>d.Value!=0))
        {
            var before=Balance(type);var value=before+delta;
            if(value<0)return new(false,type==5?"insufficient-gems":"insufficient-resources",vip,shop);
            resources.Add(new(type,before,value));
        }
        if(payment is {Currency:LocalVipShopRules.GemCurrency})
            payment=payment with{Before=resources.Single(r=>r.Type==5).Before,After=resources.Single(r=>r.Type==5).After};
        var items=rewards.Where(r=>r.Type==2).GroupBy(r=>r.SubType).Select(g=>new LocalIapItemGrant(g.Key,g.Sum(r=>r.Value))).OrderBy(i=>i.Id).ToArray();
        NativeItemContinuationSnapshot? inventory=null;var changes=new List<NativeItemCountChange>();
        if(items.Length>0)
        {
            if(_speedups is null)return new(false,"item-inventory-not-configured",vip,shop);
            inventory=_speedups.Inventory.Verify(db,tx,account,character);
            // Roles without a retained inventory baseline cannot receive items yet.
            if(inventory.Revision<1)return new(false,"item-inventory-not-admitted",vip,shop);
            foreach(var item in items)
            {
                long before=0;
                using(var c=Cmd(db,tx,"SELECT item_count,expire_raw FROM native_item_state WHERE character_id=$1 AND item_id=$2",character,item.Id))
                using(var r=c.ExecuteReader())
                    if(r.Read()){if(!r.IsDBNull(1))return new(false,"unknown-item-expiry",vip,shop);before=r.GetInt64(0);}
                if(before>long.MaxValue-item.Count)return new(false,"item-count-overflow",vip,shop);
                changes.Add(new(item.Id,before,before+item.Count));
            }
        }
        var terms=new LocalVipShopTerms(LocalVipShopRules.Revision,rules.PolicySha256,kind,rules.Level(vip.Points),offer,count,period,items,resources.ToArray(),payment,
            shop.SpecialPoints,after.SpecialPoints,shop.NormalSpent,after.NormalSpent,roulette,now);
        var termsJson=NativeItemContinuationStore.Canonical(JsonSerializer.SerializeToElement(terms));
        var itemKey=items.Length>0?"vipshop:"+key:null;
        void Apply()
        {
            foreach(var change in resources)
                if(Exec(db,tx,"UPDATE resources SET amount=$4 WHERE character_id=$1 AND kind=$2 AND amount=$3",character,ResourceKind(change.Type),change.Before,change.After)!=1)
                    throw new InvalidDataException("Exact owned resource balance changed");
            if(Exec(db,tx,"""
                UPDATE local_vip_shop_v1_state SET special_points=$2,normal_spent=$3,last_free_chest_ms=$4,last_free_roulette_ms=$5,updated_ms=$6
                WHERE character_id=$1 AND special_points=$7 AND normal_spent=$8 AND last_free_chest_ms=$9 AND last_free_roulette_ms=$10
                """,character,after.SpecialPoints,after.NormalSpent,after.LastFreeChestMs,after.LastFreeRouletteMs,now,
                shop.SpecialPoints,shop.NormalSpent,shop.LastFreeChestMs,shop.LastFreeRouletteMs)!=1)
                throw new InvalidDataException("Exact VIP shop state changed");
            Exec(db,tx,"INSERT INTO local_vip_shop_v1_events(character_id,operation_key,kind,offer_id,period_ms,count,terms,item_operation_key,created_ms) VALUES($1,$2,$3,$4,$5,$6,$7::jsonb,$8,$9)",
                character,key,kind,offer,period,count,termsJson,(object?)itemKey??DBNull.Value,now);
            Exec(db,tx,"INSERT INTO actions(character_id,kind,detail,created_at) VALUES($1,$2,$3,$4)",character,VipShopAuditKind,termsJson,DateTimeOffset.FromUnixTimeMilliseconds(now));
        }
        long eventId=0;
        if(items.Length>0)
        {
            var request=_speedups!.Inventory.Command(account,character,itemKey!,inventory!.Revision,now,VipShopItemKind,changes.ToArray(),JsonSerializer.SerializeToElement(terms));
            eventId=_speedups.Inventory.Write(db,tx,request,Apply).ItemEventId;
        }
        else Apply();
        beforeCommit?.Invoke();tx.Commit();
        return new(true,"local-vip-shop-"+kind,vip,after,eventId,terms);
    }
    private static string ResourceKind(int type)=>type==5?"gems":NativeResourceItemRules.ResourceKind(type);
}
public sealed record LocalVipShopState(long SpecialPoints,long NormalSpent,long LastFreeChestMs,long LastFreeRouletteMs);
// Currency: 5 gems, 15 VIPSpecialPoint (SVIP coins), 0 NormalPoint (wheel).
public sealed record LocalVipShopPayment(int Currency,long Price,long Total,long Before,long After);
public sealed record LocalVipShopTerms(string Revision,string PolicySha256,string Kind,int VipLevel,int OfferId,long Count,long PeriodMs,
    LocalIapItemGrant[] Items,LocalIapResourceChange[] Resources,LocalVipShopPayment? Payment,long SpecialBefore,long SpecialAfter,
    long NormalSpentBefore,long NormalSpentAfter,int[] Roulette,long CommittedMs);
public sealed record LocalVipShopResult(bool Success,string Reason,LocalVipState? Vip=null,LocalVipShopState? Shop=null,long ItemEventId=0,
    LocalVipShopTerms? Terms=null,bool Replayed=false);
