using System.Text.Json;
using Npgsql;
using Rok.Inventory;

namespace Rok.CityUpgradeV286;

// local-vip-v1 state: VIP points, consecutive login days (UTC days) and the
// daily free point claim. VIP point items are consumed through the shared
// inventory continuation (kind local-vip-point-item-r1). Own rule,
// docs/local-rules/shop-vip.md.
public sealed partial class CityUpgradeStore
{
    public const string VipItemKind="local-vip-point-item-r1";
    public const string VipAuditKind="local_vip_v1";
    public bool VipEnabled=>LocalShopRules.VipRules is not null;
    private const long DayMs=86_400_000;
    internal static void EnsureVipTables(NpgsqlConnection db,NpgsqlTransaction tx)=>Exec(db,tx,"""
        CREATE TABLE IF NOT EXISTS local_vip_v1_state(
         character_id bigint PRIMARY KEY REFERENCES characters(id),vip_points bigint NOT NULL CHECK(vip_points>=0),
         consecutive_days integer NOT NULL CHECK(consecutive_days>=1),last_login_day bigint NOT NULL,
         last_free_point_ms bigint NOT NULL,updated_ms bigint NOT NULL);
        CREATE TABLE IF NOT EXISTS local_vip_v1_events(
         id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,character_id bigint NOT NULL REFERENCES characters(id),
         operation_key text NOT NULL,kind text NOT NULL CHECK(kind IN ('daily-points','item-points')),terms jsonb NOT NULL,
         item_operation_key text,created_ms bigint NOT NULL,UNIQUE(character_id,operation_key),UNIQUE(character_id,item_operation_key));
        """);
    private static LocalVipState? ReadVip(NpgsqlConnection db,NpgsqlTransaction tx,long character)
    {
        using var c=Cmd(db,tx,"SELECT vip_points,consecutive_days,last_login_day,last_free_point_ms FROM local_vip_v1_state WHERE character_id=$1",character);
        using var r=c.ExecuteReader();
        return r.Read()?new(r.GetInt64(0),r.GetInt32(1),r.GetInt64(2),r.GetInt64(3)):null;
    }
    // Called once per native login: creates the state and counts UTC login days.
    public LocalVipState VipLogin(long account,long character)
    {
        var rules=LocalShopRules.VipRules??throw new InvalidOperationException("VIP disabled");
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();
        Own(db,tx,account,character);EnsureVipTables(db,tx);
        var now=Now;var today=now/DayMs;var old=ReadVip(db,tx,character);
        LocalVipState state;
        if(old is null)
        {
            state=new(0,1,today,0);
            Exec(db,tx,"INSERT INTO local_vip_v1_state VALUES($1,0,1,$2,0,$3)",character,today,now);
        }
        else
        {
            var days=old.LastLoginDay==today?old.ConsecutiveDays:old.LastLoginDay==today-1?checked(old.ConsecutiveDays+1):1;
            state=old with{ConsecutiveDays=days,LastLoginDay=today};
            Exec(db,tx,"UPDATE local_vip_v1_state SET consecutive_days=$2,last_login_day=$3,updated_ms=$4 WHERE character_id=$1",character,days,today,now);
        }
        tx.Commit();_ = rules;return state;
    }
    public LocalVipResult ClaimVipDailyPoints(long account,long character,string key)
    {
        var rules=LocalShopRules.VipRules;
        if(rules is not {DailyPoints:true})return new(false,"vip-daily-points-disabled");
        if(!System.Text.RegularExpressions.Regex.IsMatch(key,"^[a-f0-9]{32}$"))throw new ArgumentException("Unique received-command key required");
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();
        Own(db,tx,account,character);EnsureVipTables(db,tx);
        var state=ReadVip(db,tx,character);
        if(state is null)return new(false,"vip-login-required");
        var now=Now;
        // Original client: claimable when the last claim is before today's UTC midnight.
        if(state.LastFreePointMs>=now-now%DayMs)return new(false,"vip-points-already-claimed",state);
        var points=rules.DailyPointsFor(state.ConsecutiveDays);
        var after=state with{Points=checked(state.Points+points),LastFreePointMs=now};
        var terms=JsonSerializer.Serialize(new{Revision=LocalVipRules.Revision,state.ConsecutiveDays,Points=points,Before=state.Points,After=after.Points,CommittedMs=now});
        Rok.Persistence.LocalBuffs.NotifyChanging(db,tx,character,now); // local-resource-production-v2
        Exec(db,tx,"UPDATE local_vip_v1_state SET vip_points=$2,last_free_point_ms=$3,updated_ms=$3 WHERE character_id=$1 AND vip_points=$4",character,after.Points,now,state.Points);
        Exec(db,tx,"INSERT INTO local_vip_v1_events(character_id,operation_key,kind,terms,created_ms) VALUES($1,$2,'daily-points',$3::jsonb,$4)",character,key,terms,now);
        Exec(db,tx,"INSERT INTO actions(character_id,kind,detail,created_at) VALUES($1,$2,$3,$4)",character,VipAuditKind,terms,DateTimeOffset.FromUnixTimeMilliseconds(now));
        tx.Commit();return new(true,"vip-daily-points-claimed",after);
    }
    public LocalVipResult UseVipPointItems(long account,long character,int item,long count,string key,Action? beforeCommit=null)
    {
        var rules=LocalShopRules.VipRules;
        if(rules is not {ItemPoints:true} || _speedups is null)return new(false,"vip-point-items-disabled");
        if(!System.Text.RegularExpressions.Regex.IsMatch(key,"^[a-f0-9]{32}$"))throw new ArgumentException("Unique received-command key required");
        if(!rules.PointItems.TryGetValue(item,out var unit))return new(false,"not-a-vip-point-item");
        if(count<=0 || count>long.MaxValue/unit)return new(false,"invalid-vip-item-count");
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();
        Own(db,tx,account,character);EnsureVipTables(db,tx);
        var state=ReadVip(db,tx,character);
        if(state is null)return new(false,"vip-login-required");
        var inventory=_speedups.Inventory.Verify(db,tx,account,character);
        var before=Scalar(db,tx,"SELECT item_count FROM native_item_state WHERE character_id=$1 AND item_id=$2 AND expire_raw IS NULL",character,item) as long?;
        if(before is null || before<count)return new(false,"insufficient-items-or-unknown-expiry",state);
        var now=Now;var points=checked(count*unit);
        var after=state with{Points=checked(state.Points+points)};
        var terms=new LocalVipItemTerms(LocalVipRules.Revision,item,count,unit,state.Points,after.Points,now);
        var termsJson=NativeItemContinuationStore.Canonical(JsonSerializer.SerializeToElement(terms));
        var itemKey="vip:"+key;
        var request=_speedups.Inventory.Command(account,character,itemKey,inventory.Revision,now,VipItemKind,
            [new(item,before.Value,before.Value-count)],JsonSerializer.SerializeToElement(terms));
        var result=_speedups.Inventory.Write(db,tx,request,()=>
        {
            Rok.Persistence.LocalBuffs.NotifyChanging(db,tx,character,now); // local-resource-production-v2
            if(Exec(db,tx,"UPDATE local_vip_v1_state SET vip_points=$2,updated_ms=$3 WHERE character_id=$1 AND vip_points=$4",character,after.Points,now,state.Points)!=1)
                throw new InvalidDataException("Exact VIP points changed");
            Exec(db,tx,"INSERT INTO local_vip_v1_events(character_id,operation_key,kind,terms,item_operation_key,created_ms) VALUES($1,$2,'item-points',$3::jsonb,$4,$5)",
                character,key,termsJson,itemKey,now);
            Exec(db,tx,"INSERT INTO actions(character_id,kind,detail,created_at) VALUES($1,$2,$3,$4)",character,VipAuditKind,termsJson,DateTimeOffset.FromUnixTimeMilliseconds(now));
        });
        beforeCommit?.Invoke();tx.Commit();
        return new(true,"vip-point-items-used",after,result.ItemEventId);
    }
}
public sealed record LocalVipState(long Points,int ConsecutiveDays,long LastLoginDay,long LastFreePointMs);
public sealed record LocalVipItemTerms(string Revision,int ItemId,long Count,long UnitPoints,long PointsBefore,long PointsAfter,long CommittedMs);
public sealed record LocalVipResult(bool Success,string Reason,LocalVipState? State=null,long ItemEventId=0);
