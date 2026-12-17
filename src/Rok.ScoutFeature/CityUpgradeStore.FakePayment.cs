using System.Text.Json;
using Npgsql;
using Rok.Inventory;

namespace Rok.CityUpgradeV286;

// local-fake-payment-v1: an original shop package is delivered for free in one
// transaction (gems, resources, items). Own rule, docs/local-rules/shop-vip.md.
// Each delivery is stored with its captured terms; switching the rule off keeps
// old deliveries verifiable (NativeBuildingSpeedups.FakePayment.cs).
public sealed partial class CityUpgradeStore
{
    public const string FakePaymentKind="local-fake-payment-iap-r1";
    public const string FakePaymentAuditKind="local_fake_payment_v1";
    public const string FakePaymentTable="local_fake_payment_v1_purchases";
    public bool FakePaymentEnabled=>LocalShopRules.Catalog is not null;
    public bool FakePaymentItemsAvailable=>_speedups is not null;
    internal static void EnsureFakePaymentTable(NpgsqlConnection db,NpgsqlTransaction tx)=>Exec(db,tx,"""
        CREATE TABLE IF NOT EXISTS local_fake_payment_v1_purchases(
         id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
         account_id bigint NOT NULL REFERENCES accounts(id),character_id bigint NOT NULL REFERENCES characters(id),
         operation_key text NOT NULL,package_id integer NOT NULL,api integer NOT NULL,revision text NOT NULL,
         terms jsonb NOT NULL,terms_sha256 text NOT NULL CHECK(length(terms_sha256)=64),item_operation_key text,
         created_ms bigint NOT NULL,UNIQUE(character_id,operation_key),UNIQUE(character_id,item_operation_key));
        """);
    private static List<(int Package,long Created)> Purchases(NpgsqlConnection db,NpgsqlTransaction tx,long character)
    {
        var result=new List<(int,long)>();
        if(Scalar(db,tx,"SELECT to_regclass('local_fake_payment_v1_purchases') IS NOT NULL") is not true)return result;
        using var c=Cmd(db,tx,"SELECT package_id,created_ms FROM local_fake_payment_v1_purchases WHERE character_id=$1",character);
        using var r=c.ExecuteReader();while(r.Read())result.Add((r.GetInt32(0),r.GetInt64(1)));
        return result;
    }
    // Purchases of a package inside its current reset window.
    private static long Bought(List<(int Package,long Created)> rows,LocalIapPackage package,long now)
    {
        var start=LocalFakePaymentCatalog.WindowStartMs(package.LimitedCd,now);
        return rows.LongCount(r=>r.Package==package.PackageId && r.Created>=start);
    }
    public Dictionary<string,object?> IapList(long account,long character,bool withDaily=false)
    {
        var catalog=LocalShopRules.Catalog??throw new InvalidOperationException("Fake payment disabled");
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();
        Own(db,tx,account,character);
        var rows=Purchases(db,tx,character);var now=Now;
        var daily=withDaily && catalog.Daily is not null?DailyKey(db,tx,character,now):((int,int,long)?)null;
        tx.Commit();
        return catalog.IapList(id=>catalog.Find(id) is {} p?Bought(rows,p,now):0,rows.Count>0,daily);
    }

    // local-iap-daily-v1: chosen theme per character (own table), UTC day (DayOfWeek 0 = Sunday).
    private (int Hero,int Weekday,long DayId) DailyKey(NpgsqlConnection db,NpgsqlTransaction tx,long character,long now)
    {
        var daily=LocalShopRules.Catalog!.Daily!;
        EnsureIapDailyTable(db,tx);
        var stored=Scalar(db,tx,"SELECT theme_id FROM local_iap_daily_v1_theme WHERE character_id=$1",character) as int?;
        var hero=stored is int h && daily.Themes.Any(t=>t.Hero==h)?h:daily.DefaultHero;
        var day=DateTimeOffset.FromUnixTimeMilliseconds(now).UtcDateTime;
        return (hero,(int)day.DayOfWeek,now/86_400_000);
    }
    private static void EnsureIapDailyTable(NpgsqlConnection db,NpgsqlTransaction tx)=>Exec(db,tx,"""
        CREATE TABLE IF NOT EXISTS local_iap_daily_v1_theme(
         character_id bigint PRIMARY KEY REFERENCES characters(id),theme_id integer NOT NULL,updated_ms bigint NOT NULL);
        """);
    // IapDailyDetailInfo of the current day (2129/2130).
    public Dictionary<string,object?> IapDaily(long account,long character)
    {
        var catalog=LocalShopRules.Catalog??throw new InvalidOperationException("Fake payment disabled");
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();
        Own(db,tx,account,character);
        var rows=Purchases(db,tx,character);var now=Now;var key=DailyKey(db,tx,character,now);tx.Commit();
        return catalog.DailyDetail(key.Hero,key.Weekday,key.DayId,id=>catalog.Find(id) is {} p?Bought(rows,p,now):0);
    }
    // ApiIapSetDailyThemeReq 2127: false for a theme that is not offered.
    public bool SetIapDailyTheme(long account,long character,int hero)
    {
        if(LocalShopRules.Catalog?.Daily is not {} daily || !daily.Themes.Any(t=>t.Hero==hero))return false;
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();
        Own(db,tx,account,character);EnsureIapDailyTable(db,tx);
        Exec(db,tx,"""
            INSERT INTO local_iap_daily_v1_theme VALUES($1,$2,$3)
            ON CONFLICT(character_id) DO UPDATE SET theme_id=excluded.theme_id,updated_ms=excluded.updated_ms
            """,character,hero,Now);
        tx.Commit();return true;
    }
    // ApiVipIapAck: VIP premium packages (local-vip-shop-v1) with their purchase counts.
    public Dictionary<string,object?> VipIapList(long account,long character)
    {
        var catalog=LocalShopRules.Catalog??throw new InvalidOperationException("Fake payment disabled");
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();
        Own(db,tx,account,character);
        var rows=Purchases(db,tx,character);var now=Now;tx.Commit();
        return catalog.VipIapList(id=>catalog.Find(id) is {} p?Bought(rows,p,now):0);
    }
    public LocalIapGrantResult GrantIapPackage(long account,long character,int api,int packageId,string key,Action? beforeCommit=null)
    {
        var catalog=LocalShopRules.Catalog;
        if(catalog is null)return new(false,"fake-payment-disabled");
        if(!System.Text.RegularExpressions.Regex.IsMatch(key,"^[a-f0-9]{32}$"))throw new ArgumentException("Unique received-command key required");
        var package=catalog.Find(packageId);
        if(package is null)return new(false,"package-not-offered");
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();
        Own(db,tx,account,character);
        EnsureFakePaymentTable(db,tx);
        var replay=Scalar(db,tx,"SELECT terms::text FROM local_fake_payment_v1_purchases WHERE character_id=$1 AND operation_key=$2",character,key) as string;
        if(replay is not null)
        {
            var old=JsonSerializer.Deserialize<LocalIapGrantTerms>(replay)!;
            if(old.PackageId!=packageId || old.Api!=api)throw new NativeItemOperationConflictException();
            var oldItemKey=Scalar(db,tx,"SELECT item_operation_key FROM local_fake_payment_v1_purchases WHERE character_id=$1 AND operation_key=$2",character,key) as string;
            var evt=oldItemKey is null?0:(long)Scalar(db,tx,"SELECT item_event_id FROM native_item_continuations WHERE character_id=$1 AND operation_key=$2",character,oldItemKey)!;
            tx.Commit();return new(true,"internal-command-replay",package,evt,true);
        }
        var now=Now;
        // Own rule local-vip-shop-v1: a VIP premium package needs at least its VIP level.
        if(package.VipLevel is int vipLevel)
        {
            EnsureVipTables(db,tx);
            if(ReadVip(db,tx,character) is not {} vipState || LocalShopRules.VipRules is not {} vipRules)return new(false,"vip-login-required",package);
            if(vipRules.LevelFor(vipState.Points).Level<vipLevel)return new(false,"vip-level-too-low",package);
        }
        var limited=package.Row["Limited"].GetInt64();var history=Purchases(db,tx,character);
        if(limited>0 && Bought(history,package,now)>=limited)return new(false,"package-sold-out",package);
        // local-build-queue-v3: the queue item (AutoBuildingQueue) is applied on receipt instead of entering the bag.
        var queue=LocalBuildQueue.Current is {ThirdQueue:true} q?q:null;
        var grantsQueue=queue is not null && package.GrantItems.Any(i=>i.Id==LocalBuildQueue.ThirdQueueItem);
        var items=grantsQueue?package.GrantItems.Where(i=>i.Id!=LocalBuildQueue.ThirdQueueItem).ToArray():package.GrantItems;
        if(grantsQueue && queue!.HasThird(db,tx,character))return new(false,"third-queue-owned",package);
        if(items.Length>0 && _speedups is null)return new(false,"item-inventory-not-configured",package);
        long Balance(string kind)=>Scalar(db,tx,"SELECT amount FROM resources WHERE character_id=$1 AND kind=$2",character,kind) is long value && value>=0
            ?value:throw new InvalidDataException("Owned nonnegative resource balance required");
        var resources=new List<LocalIapResourceChange>();
        try
        {
            if(package.GrantGems>0){var before=Balance("gems");resources.Add(new(5,before,checked(before+package.GrantGems)));}
            foreach(var (type,count) in package.GrantResources)
            {var before=Balance(NativeResourceItemRules.ResourceKind(type));resources.Add(new(type,before,checked(before+count)));}
        }
        catch(OverflowException){return new(false,"resource-credit-overflow",package);}
        NativeItemContinuationSnapshot? inventory=null;var changes=new List<NativeItemCountChange>();
        if(items.Length>0)
        {
            inventory=_speedups!.Inventory.Verify(db,tx,account,character);
            foreach(var (id,count) in items)
            {
                long before=0;
                using(var c=Cmd(db,tx,"SELECT item_count,expire_raw FROM native_item_state WHERE character_id=$1 AND item_id=$2",character,id))
                using(var r=c.ExecuteReader())
                    if(r.Read()){if(!r.IsDBNull(1))return new(false,"unknown-item-expiry",package);before=r.GetInt64(0);}
                if(before>long.MaxValue-count)return new(false,"item-count-overflow",package);
                changes.Add(new(id,before,before+count));
            }
        }
        var terms=new LocalIapGrantTerms(api,packageId,LocalFakePaymentPolicy.Revision,catalog.PolicySha256,
            NativeItemDocumentCodec.Hash(NativeItemContinuationStore.Canonical(JsonSerializer.SerializeToElement(package.Row))),
            resources.ToArray(),items.Select(i=>new LocalIapItemGrant(i.Id,i.Count)).ToArray(),
            package.Content.Any(c=>c.Type==4),now);
        var termsJson=NativeItemContinuationStore.Canonical(JsonSerializer.SerializeToElement(terms));
        var termsHash=NativeItemDocumentCodec.Hash(termsJson);
        var itemKey=items.Length>0?"iap:"+key:null;
        void Apply()
        {
            foreach(var change in resources)
                if(Exec(db,tx,"UPDATE resources SET amount=$4 WHERE character_id=$1 AND kind=$2 AND amount=$3",character,
                    change.Type==5?"gems":NativeResourceItemRules.ResourceKind(change.Type),change.Before,change.After)!=1)
                    throw new InvalidDataException("Exact owned resource balance changed");
            Exec(db,tx,"INSERT INTO local_fake_payment_v1_purchases(account_id,character_id,operation_key,package_id,api,revision,terms,terms_sha256,item_operation_key,created_ms) VALUES($1,$2,$3,$4,$5,$6,$7::jsonb,$8,$9,$10)",
                account,character,key,packageId,api,LocalFakePaymentPolicy.Revision,termsJson,termsHash,(object?)itemKey??DBNull.Value,now);
            Exec(db,tx,"INSERT INTO actions(character_id,kind,detail,created_at) VALUES($1,$2,$3,$4)",
                character,FakePaymentAuditKind,termsJson,DateTimeOffset.FromUnixTimeMilliseconds(now));
            if(grantsQueue)
            {
                Exec(db,tx,LocalBuildQueue.ThirdTableSql);
                Exec(db,tx,"INSERT INTO local_build_queue_third(character_id,package_id,operation_key,granted_ms) VALUES($1,$2,$3,$4)",character,packageId,key,now);
            }
        }
        long eventId=0;
        if(items.Length>0)
        {
            var request=_speedups!.Inventory.Command(account,character,itemKey!,inventory!.Revision,now,FakePaymentKind,
                changes.ToArray(),JsonSerializer.SerializeToElement(terms));
            eventId=_speedups.Inventory.Write(db,tx,request,Apply).ItemEventId;
        }
        else Apply();
        beforeCommit?.Invoke();tx.Commit();
        return new(true,"local-fake-payment-delivered",package,eventId,false,terms,history.Count==0);
    }
}
public sealed record LocalIapResourceChange(int Type,long Before,long After);
public sealed record LocalIapItemGrant(int Id,long Count);
public sealed record LocalIapGrantTerms(int Api,int PackageId,string Revision,string PolicySha256,string TemplateRowSha256,
    LocalIapResourceChange[] Resources,LocalIapItemGrant[] Items,bool AllianceGiftsSkipped,long CommittedMs);
public sealed record LocalIapGrantResult(bool Success,string Reason,LocalIapPackage? Package=null,long ItemEventId=0,bool Replayed=false,LocalIapGrantTerms? Terms=null,bool FirstPurchase=false);
