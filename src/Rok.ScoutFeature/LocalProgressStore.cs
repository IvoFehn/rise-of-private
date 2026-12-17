using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Npgsql;
using Rok.Inventory;
using Rok.PowerV131;

public sealed record LocalProgressResource(int Type,long Before,long After);
public sealed record LocalProgressClaimEntry(string Key,LocalProgressLoot[] Loot,long Exp=0,long GemsCost=0);
public sealed record LocalProgressRewardTerms(string Revision,string[] ClaimKeys,LocalProgressLoot[] Loot,long GemsCost,LocalProgressResource[] Resources,long CommittedMs);
public sealed record LocalProgressGrant(bool Success,string Reason,LocalProgressResource[] Resources,long ItemEventId,LocalProgressLoot[] Loot,string[] Keys)
{
    public static LocalProgressGrant Deny(string reason)=>new(false,reason,[],0,[],[]);
}

// Set by Program.cs when the "achievements" or "battlePass" section is enabled.
public static class LocalProgressService{public static LocalProgressStore? Current{get;set;}}

// Durable state of local-achievements-v1 and local-battle-pass-v1. Every reward is
// paid exactly once: one claim row per claim key (unique per character), written
// in the same transaction as the resource credit and, for items, the shared
// inventory continuation (kind local-progress-reward-r1).
public sealed partial class LocalProgressStore:IDisposable
{
    public const string RewardKind="local-progress-reward-r1";
    public const string AuditKind="local_progress_reward";
    public const int Ok=1,BadParam=4,Forbidden=8,ResNotEnough=110;
    private static readonly string[] ResourceKinds=["food","wood","stone","gold","gems"];
    private readonly NpgsqlDataSource _data;
    private readonly NativeItemContinuationStore? _inventory;
    private readonly Func<long,long,PowerSnapshot?>? _power;
    private readonly TimeProvider _clock;
    public LocalProgressRules Rules {get;}
    public LocalProgressCatalog Catalog {get;}
    public LocalProgressJournal Journal {get;}
    public bool ItemRewardsEnabled=>_inventory is not null;

    public LocalProgressStore(string connection,LocalProgressRules rules,LocalProgressCatalog catalog,NativeItemContinuationStore? inventory=null,
        Func<long,long,PowerSnapshot?>? power=null,TimeProvider? clock=null)
    {
        var c=new NpgsqlConnectionStringBuilder(connection);
        if(c.Host!="127.0.0.1" || c.Port!=15432 || string.IsNullOrWhiteSpace(c.Password) || !Regex.IsMatch(c.Database??"","^rok_dgwt_[a-f0-9]{32}$"))
            throw new ArgumentException("Owned authenticated loopback progress database required");
        _data=NpgsqlDataSource.Create(c.ToString());
        Rules=rules;Catalog=catalog;_inventory=inventory;_power=power;_clock=clock??TimeProvider.System;
        Journal=new(_data,catalog.UnitTypes,_clock);
        Initialize();
    }
    public void Dispose()=>_data.Dispose();
    private long NowMs=>_clock.GetUtcNow().ToUnixTimeMilliseconds();

    // Additive tables only; no schema_revisions row (retained inventory checks).
    private void Initialize()
    {
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();
        Exec(db,tx,"SELECT pg_advisory_xact_lock(726519100)");
        Exec(db,tx,LocalProgressJournal.Schema);
        Exec(db,tx,"""
            CREATE TABLE IF NOT EXISTS local_progress_v1_claims(
             id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
             account_id bigint NOT NULL REFERENCES accounts(id),character_id bigint NOT NULL REFERENCES characters(id),
             claim_key text NOT NULL CHECK(claim_key ~ '^(achieve|score|great|bp):[A-Za-z0-9:_-]{1,120}$'),
             revision text NOT NULL,loot jsonb NOT NULL CHECK(jsonb_typeof(loot)='array'),
             exp bigint NOT NULL DEFAULT 0 CHECK(exp>=0),gems_cost bigint NOT NULL DEFAULT 0 CHECK(gems_cost>=0),
             item_operation_key text,created_ms bigint NOT NULL,UNIQUE(character_id,claim_key));
            CREATE INDEX IF NOT EXISTS local_progress_v1_claims_item ON local_progress_v1_claims(character_id,item_operation_key) WHERE item_operation_key IS NOT NULL;
            CREATE TABLE IF NOT EXISTS local_achievement_v1_completed(
             character_id bigint NOT NULL REFERENCES characters(id),achievement_id integer NOT NULL,
             completed_ms bigint NOT NULL CHECK(completed_ms>0),PRIMARY KEY(character_id,achievement_id));
            CREATE TABLE IF NOT EXISTS local_achievement_v1_wall(
             character_id bigint NOT NULL REFERENCES characters(id),achievement_id integer NOT NULL,
             added_ms bigint NOT NULL,PRIMARY KEY(character_id,achievement_id));
            CREATE TABLE IF NOT EXISTS local_battle_pass_v1_weeks(
             character_id bigint NOT NULL REFERENCES characters(id),season_id integer NOT NULL,week integer NOT NULL,
             power_base bigint NOT NULL CHECK(power_base>=0),created_ms bigint NOT NULL,PRIMARY KEY(character_id,season_id,week));
            """);
        tx.Commit();
    }

    private PowerSnapshot? Power(long account,long character)
    {
        if(_power is null)return null;
        try{return _power(account,character);}
        catch(Exception e) when(e is InvalidDataException or UnauthorizedAccessException or NpgsqlException){return null;}
    }
    private void Owned(NpgsqlConnection db,NpgsqlTransaction tx,long account,long character)
    {
        if(Scalar(db,tx,"SELECT id FROM characters WHERE id=$1 AND account_id=$2",character,account) is not long)
            throw new UnauthorizedAccessException("Foreign progress character");
        Exec(db,tx,"SELECT pg_advisory_xact_lock(726519101,$1)",checked((int)character));
    }
    private static HashSet<string> ClaimKeys(NpgsqlConnection db,NpgsqlTransaction tx,long character,string prefix)
    {
        var keys=new HashSet<string>(StringComparer.Ordinal);
        using var c=Cmd(db,tx,"SELECT claim_key FROM local_progress_v1_claims WHERE character_id=$1 AND starts_with(claim_key,$2)",character,prefix);
        using var r=c.ExecuteReader();while(r.Read())keys.Add(r.GetString(0));
        return keys;
    }

    // Pays the entries returned by build (evaluated under the character lock).
    // Resources are credited directly; items go through the shared inventory.
    public LocalProgressGrant Grant(long account,long character,bool itemsDeliverable,
        Func<NpgsqlConnection,NpgsqlTransaction,(string? Denial,LocalProgressClaimEntry[] Entries)> build,Action? beforeCommit=null)
    {
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();
        Owned(db,tx,account,character);
        var (denial,entries)=build(db,tx);
        if(denial is not null)return LocalProgressGrant.Deny(denial);
        if(entries.Length==0)return LocalProgressGrant.Deny("nothing-to-claim");
        var keys=entries.Select(e=>e.Key).ToArray();
        if(keys.Distinct(StringComparer.Ordinal).Count()!=keys.Length)throw new InvalidDataException("Duplicate claim key");
        if((long)Scalar(db,tx,"SELECT count(*) FROM local_progress_v1_claims WHERE character_id=$1 AND claim_key=ANY($2)",character,keys)! !=0)
            return LocalProgressGrant.Deny("already-claimed");
        var loot=entries.SelectMany(e=>e.Loot).ToArray();
        if(loot.Any(l=>!Catalog.Admitted(l)))return LocalProgressGrant.Deny("unadmitted-loot");
        var gemsCost=entries.Sum(e=>e.GemsCost);
        var resources=new List<LocalProgressResource>();
        foreach(var type in loot.Where(l=>l.Type==1).Select(l=>l.SubType).Append(gemsCost>0?5:0).Where(t=>t>0).Distinct().Order())
        {
            var before=Scalar(db,tx,"SELECT amount FROM resources WHERE character_id=$1 AND kind=$2",character,ResourceKinds[type-1]) as long?
                ??throw new InvalidDataException("Owned resource row required");
            long after;
            try{after=checked(before+loot.Where(l=>l.Type==1 && l.SubType==type).Sum(l=>l.Value)-(type==5?gemsCost:0));}
            catch(OverflowException){return LocalProgressGrant.Deny("resource-overflow");}
            if(after<0)return LocalProgressGrant.Deny("gems-not-enough");
            resources.Add(new(type,before,after));
        }
        var itemGains=loot.Where(l=>l.Type==2).GroupBy(l=>l.SubType).OrderBy(g=>g.Key).Select(g=>(Id:g.Key,Count:g.Sum(l=>l.Value))).ToArray();
        var now=NowMs;
        string? itemKey=itemGains.Length>0?"progress:"+Guid.NewGuid().ToString("N"):null;
        void Target()
        {
            foreach(var r in resources)
                if(Exec(db,tx,"UPDATE resources SET amount=$4 WHERE character_id=$1 AND kind=$2 AND amount=$3",character,ResourceKinds[r.Type-1],r.Before,r.After)!=1)
                    throw new InvalidDataException("Exact owned resource balance changed");
            foreach(var e in entries)
                Exec(db,tx,"INSERT INTO local_progress_v1_claims(account_id,character_id,claim_key,revision,loot,exp,gems_cost,item_operation_key,created_ms) VALUES($1,$2,$3,$4,$5::jsonb,$6,$7,$8,$9)",
                    account,character,e.Key,Revision(e.Key),JsonSerializer.Serialize(e.Loot),e.Exp,e.GemsCost,(object?)itemKey??DBNull.Value,now);
            Exec(db,tx,"INSERT INTO actions(character_id,kind,detail,created_at) VALUES($1,$2,$3,$4)",character,AuditKind,
                JsonSerializer.Serialize(new{keys,itemKey,gemsCost}),DateTimeOffset.FromUnixTimeMilliseconds(now));
        }
        long itemEvent=0;
        if(itemGains.Length>0)
        {
            if(!itemsDeliverable || _inventory is null){tx.Rollback();return LocalProgressGrant.Deny("item-rewards-not-deliverable");}
            var inventory=_inventory.Verify(db,tx,account,character);
            var changes=new List<NativeItemCountChange>();
            foreach(var (id,count) in itemGains)
            {
                long before=0;
                using(var c=Cmd(db,tx,"SELECT item_count,expire_raw FROM native_item_state WHERE character_id=$1 AND item_id=$2",character,id))
                using(var r=c.ExecuteReader())
                    if(r.Read()){if(!r.IsDBNull(1)){r.Close();tx.Rollback();return LocalProgressGrant.Deny("unknown-item-expiry");}before=r.GetInt64(0);}
                try{changes.Add(new(id,before,checked(before+count)));}catch(OverflowException){tx.Rollback();return LocalProgressGrant.Deny("item-overflow");}
            }
            var terms=new LocalProgressRewardTerms(LocalProgressRules.AchievementRevision+"|"+LocalProgressRules.BattlePassRevision,keys,loot,gemsCost,resources.ToArray(),now);
            var command=_inventory.Command(account,character,itemKey!,inventory.Revision,now,RewardKind,changes.ToArray(),JsonSerializer.SerializeToElement(terms));
            try{itemEvent=_inventory.Write(db,tx,command,Target).ItemEventId;}
            catch(InvalidOperationException){tx.Rollback();return LocalProgressGrant.Deny("item-inventory-not-admitted-for-role");}
        }
        else Target();
        beforeCommit?.Invoke();
        tx.Commit();
        return new(true,itemEvent>0?"claimed-with-items":"claimed",resources.ToArray(),itemEvent,loot,keys);
    }
    private static string Revision(string key)=>key.StartsWith("bp:",StringComparison.Ordinal)?LocalProgressRules.BattlePassRevision:LocalProgressRules.AchievementRevision;

    // Inventory rule (NativeBuildingSpeedups replays every continuation of this
    // kind): the item delta is exactly the loot of the claim rows written with
    // this operation key in the same transaction; independent of current config.
    public static void VerifyItemClaim(NativeItemContinuationCommand command,Func<string,object[],object?> scalar)
    {
        var terms=command.Terms.Deserialize<LocalProgressRewardTerms>()??throw new InvalidDataException("Progress reward terms absent");
        if(NativeItemContinuationStore.Canonical(JsonSerializer.SerializeToElement(terms))!=NativeItemContinuationStore.Canonical(command.Terms) ||
           terms.ClaimKeys is null || terms.Loot is null || terms.Resources is null || terms.ClaimKeys.Length==0 || terms.CommittedMs!=command.CommittedMs)
            throw new InvalidDataException("Exact progress reward terms required");
        var stored=scalar("SELECT coalesce(jsonb_agg(jsonb_build_object('key',claim_key,'loot',loot,'cost',gems_cost) ORDER BY id),'[]'::jsonb)::text FROM local_progress_v1_claims WHERE character_id=$1 AND item_operation_key=$2 AND created_ms=$3",
            [command.CharacterId,command.OperationKey,command.CommittedMs]) as string??"[]";
        var rows=JsonSerializer.Deserialize<StoredClaim[]>(stored)!;
        if(!rows.Select(r=>r.key).SequenceEqual(terms.ClaimKeys) || rows.Sum(r=>r.cost)!=terms.GemsCost ||
           NativeItemContinuationStore.Canonical(JsonSerializer.SerializeToElement(rows.SelectMany(r=>r.loot)))!=NativeItemContinuationStore.Canonical(JsonSerializer.SerializeToElement(terms.Loot)))
            throw new InvalidDataException("Progress claim rows differ from the inventory journal");
        var items=terms.Loot.Where(l=>l.Type==2).GroupBy(l=>l.SubType).OrderBy(g=>g.Key).Select(g=>(Id:g.Key,Count:g.Sum(l=>l.Value))).ToArray();
        if(!command.Changes.Select(c=>(c.Id,checked(c.After-c.Before))).SequenceEqual(items))
            throw new InvalidDataException("Progress claim item delta differs");
        var gains=terms.Loot.Where(l=>l.Type==1).Select(l=>l.SubType).Append(terms.GemsCost>0?5:0).Where(t=>t>0).Distinct().Order()
            .Select(t=>(Type:t,Value:terms.Loot.Where(l=>l.Type==1 && l.SubType==t).Sum(l=>l.Value)-(t==5?terms.GemsCost:0))).ToArray();
        if(!terms.Resources.Select(r=>(r.Type,checked(r.After-r.Before))).SequenceEqual(gains) || terms.Resources.Any(r=>r.Before<0 || r.After<0))
            throw new InvalidDataException("Progress claim resource credit differs");
    }
    public static long InventoryClaimCount(long character,Func<string,object[],object?> scalar)
    {
        if(scalar("SELECT to_regclass('public.local_progress_v1_claims') IS NOT NULL",[]) is not true)return 0;
        return scalar("SELECT count(DISTINCT item_operation_key) FROM local_progress_v1_claims WHERE character_id=$1 AND item_operation_key IS NOT NULL",[character]) is long n?n:0;
    }
    private sealed record StoredClaim(string key,LocalProgressLoot[] loot,long cost);

    private static NpgsqlCommand Cmd(NpgsqlConnection db,NpgsqlTransaction? tx,string sql,params object[] args)
    {var c=new NpgsqlCommand(sql,db,tx);foreach(var v in args)c.Parameters.AddWithValue(v);return c;}
    private static object? Scalar(NpgsqlConnection db,NpgsqlTransaction? tx,string sql,params object[] args)
    {using var c=Cmd(db,tx,sql,args);var v=c.ExecuteScalar();return v is DBNull?null:v;}
    private static int Exec(NpgsqlConnection db,NpgsqlTransaction? tx,string sql,params object[] args)
    {using var c=Cmd(db,tx,sql,args);return c.ExecuteNonQuery();}
    private static string Text(long value)=>value.ToString(CultureInfo.InvariantCulture);
}
