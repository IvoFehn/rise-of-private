using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Npgsql;
using Rok.Inventory;

// WP-X (docs/local-rules/events.md): one idempotent booking of gains and costs
// for every own reward source (events, daily gift, later achievements/battle
// pass). Loot uses the original Loot{Type,SubType,Value} / rewards_Rewards shape:
// Type 1 = resource (SubType 1..5 food, wood, stone, gold, gems), Type 2 = item
// (items_items ID). Resources are written exactly (amount=before), items through
// the shared inventory continuation (kind local-reward-r1), both in ONE
// transaction together with a ledger row keyed by (character, source, key).
// A repeated key changes nothing and reports Replayed.
public sealed record LocalLoot(int Type,int SubType,long Value);
public sealed record LocalRewardResource(int Type,long Before,long After);
public sealed record LocalRewardTerms(string Revision,string Source,string Key,LocalLoot[] Gains,LocalLoot[] Costs,LocalRewardResource[] Resources);
public sealed record LocalRewardResult(bool Success,string Reason,LocalRewardResource[] Resources,long ItemEventId,bool Replayed,long LedgerId=0);
public sealed record LocalRewardLedgerRow(long Id,string Source,string Key,LocalLoot[] Gains,LocalLoot[] Costs,JsonElement? Meta,long CreatedMs);
// Thrown from an in-transaction condition: the booking is rolled back without change.
public sealed class LocalRewardDenied(string reason):Exception(reason){public string Reason=>Message;}

public sealed class LocalRewardGranter : IDisposable
{
    public const string Kind="local-reward-r1";
    public const string Revision="local-reward-v1";
    public const int Ok=1,BadParam=4,Forbidden=8,ResNotEnough=110;
    private static readonly string[] ResourceKinds=["food","wood","stone","gold","gems"];
    private readonly NpgsqlDataSource _data;
    private readonly Func<int,bool> _isItem;
    private readonly NativeItemContinuationStore? _inventory;
    private readonly TimeProvider _clock;
    public bool ItemsEnabled=>_inventory is not null;

    public LocalRewardGranter(string connection,Func<int,bool> isItem,NativeItemContinuationStore? inventory=null,TimeProvider? clock=null)
    {
        var c=new NpgsqlConnectionStringBuilder(connection);
        if(c.Host!="127.0.0.1" || c.Port!=15432 || string.IsNullOrWhiteSpace(c.Password) || !Regex.IsMatch(c.Database??"","^rok_dgwt_[a-f0-9]{32}$"))
            throw new ArgumentException("Owned authenticated loopback reward database required");
        _data=NpgsqlDataSource.Create(c.ToString());_isItem=isItem;_inventory=inventory;_clock=clock??TimeProvider.System;
        Initialize();
    }
    public void Dispose()=>_data.Dispose();
    public long NowMs=>_clock.GetUtcNow().ToUnixTimeMilliseconds();
    public NpgsqlConnection Open()=>_data.OpenConnection();

    // Additive table only; no schema_revisions row (retained inventory checks compare it).
    private void Initialize()
    {
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();
        Exec(db,tx,"SELECT pg_advisory_xact_lock(726519100)");
        Exec(db,tx,"""
            CREATE TABLE IF NOT EXISTS local_reward_ledger(
             id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
             account_id bigint NOT NULL,character_id bigint NOT NULL,
             source text NOT NULL CHECK(length(source) BETWEEN 1 AND 128),
             grant_key text NOT NULL CHECK(length(grant_key) BETWEEN 1 AND 256),
             terms jsonb NOT NULL,meta jsonb,item_operation_key text,created_ms bigint NOT NULL,
             UNIQUE(character_id,source,grant_key));
            CREATE INDEX IF NOT EXISTS local_reward_ledger_item ON local_reward_ledger(character_id,item_operation_key) WHERE item_operation_key IS NOT NULL;
            """);
        tx.Commit();
    }

    public bool Admitted(LocalLoot l)=>l.Value>0 && (l.Type==1 && l.SubType is >=1 and <=5 || l.Type==2 && _isItem(l.SubType));

    // Grants gains and charges costs exactly once for (character, source, key).
    // inTransaction runs after the owner lock inside the booking transaction
    // (claim conditions, own state rows); a LocalRewardDenied rolls back.
    public LocalRewardResult Grant(long account,long character,string source,string key,IReadOnlyList<LocalLoot> gains,
        IReadOnlyList<LocalLoot>? costs=null,Action<NpgsqlConnection,NpgsqlTransaction>? inTransaction=null,object? meta=null)
    {
        if(!Regex.IsMatch(source,"^[A-Za-z0-9_.:-]{1,128}$") || !Regex.IsMatch(key,"^[A-Za-z0-9_.:|-]{1,256}$"))
            throw new ArgumentException("Reward source and key must be plain identifiers");
        var cost=(costs??[]).ToArray();var gain=gains.ToArray();
        if(gain.Concat(cost).Any(l=>!Admitted(l)))return new(false,"unadmitted-loot",[],0,false);
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();
        if(Scalar(db,tx,"SELECT id FROM characters WHERE id=$1 AND account_id=$2",character,account) is not long)
            throw new UnauthorizedAccessException("Foreign reward booking");
        Lock(db,tx,character);
        if(Scalar(db,tx,"SELECT id FROM local_reward_ledger WHERE character_id=$1 AND source=$2 AND grant_key=$3",character,source,key) is long existing)
        {tx.Rollback();return new(true,"replayed",[],0,true,existing);}
        try{inTransaction?.Invoke(db,tx);}
        catch(LocalRewardDenied denied){tx.Rollback();return new(false,denied.Reason,[],0,false);}
        // Resource deltas per type: gains minus costs; a cost never exceeds the balance.
        var resources=new List<LocalRewardResource>();
        foreach(var type in gain.Concat(cost).Where(l=>l.Type==1).Select(l=>l.SubType).Distinct().Order())
        {
            var before=Scalar(db,tx,"SELECT amount FROM resources WHERE character_id=$1 AND kind=$2 FOR UPDATE",character,ResourceKinds[type-1]) as long?
                ??throw new InvalidDataException("Owned resource row required");
            long after;
            try{after=checked(before+gain.Where(l=>l.Type==1 && l.SubType==type).Sum(l=>l.Value)-cost.Where(l=>l.Type==1 && l.SubType==type).Sum(l=>l.Value));}
            catch(OverflowException){tx.Rollback();return new(false,"resource-overflow",[],0,false);}
            if(after<0){tx.Rollback();return new(false,type==5?"gems-not-enough":"resources-not-enough",[],0,false);}
            if(after!=before)resources.Add(new(type,before,after));
        }
        var items=gain.Where(l=>l.Type==2).Select(l=>(l.SubType,l.Value)).Concat(cost.Where(l=>l.Type==2).Select(l=>(l.SubType,-l.Value)))
            .GroupBy(p=>p.Item1).Select(g=>(Id:g.Key,Delta:g.Sum(p=>p.Item2))).Where(p=>p.Delta!=0).OrderBy(p=>p.Id).ToArray();
        var now=NowMs;
        var terms=new LocalRewardTerms(Revision,source,key,gain,cost,resources.ToArray());
        var termsJson=JsonSerializer.Serialize(terms);
        var metaJson=meta is null?null:JsonSerializer.Serialize(meta);
        long ledgerId=0;
        void Target(string? operationKey)
        {
            foreach(var r in resources)
                if(Exec(db,tx,"UPDATE resources SET amount=$4 WHERE character_id=$1 AND kind=$2 AND amount=$3",character,ResourceKinds[r.Type-1],r.Before,r.After)!=1)
                    throw new InvalidDataException("Exact owned resource balance changed");
            ledgerId=(long)Scalar(db,tx,"INSERT INTO local_reward_ledger(account_id,character_id,source,grant_key,terms,meta,item_operation_key,created_ms) VALUES($1,$2,$3,$4,$5::jsonb,$6::jsonb,$7,$8) RETURNING id",
                account,character,source,key,termsJson,(object?)metaJson??DBNull.Value,(object?)operationKey??DBNull.Value,now)!;
            var gemsSpent=resources.Where(r=>r.Type==5 && r.After<r.Before).Sum(r=>r.Before-r.After);
            if(gemsSpent>0)LocalProgressBus.Record(db,tx,character,"gems_spent",gemsSpent,"local_reward_ledger",ledgerId.ToString(CultureInfo.InvariantCulture),occurredMs:now);
        }
        long itemEvent=0;
        if(items.Length>0)
        {
            if(_inventory is null){tx.Rollback();return new(false,"item-rewards-not-admitted",[],0,false);}
            var inventory=_inventory.Verify(db,tx,account,character);
            var changes=new List<NativeItemCountChange>();
            foreach(var (id,delta) in items)
            {
                long before=0;
                using(var c=Cmd(db,tx,"SELECT item_count,expire_raw FROM native_item_state WHERE character_id=$1 AND item_id=$2",character,id))
                using(var r=c.ExecuteReader())
                    if(r.Read()){if(!r.IsDBNull(1)){r.Close();tx.Rollback();return new(false,"unknown-item-expiry",[],0,false);}before=r.GetInt64(0);}
                long after;
                try{after=checked(before+delta);}catch(OverflowException){tx.Rollback();return new(false,"item-overflow",[],0,false);}
                if(after<0){tx.Rollback();return new(false,"items-not-enough",[],0,false);}
                changes.Add(new(id,before,after));
            }
            var operationKey="local-reward:"+Guid.NewGuid().ToString("N");
            var command=_inventory.Command(account,character,operationKey,inventory.Revision,now,Kind,changes.ToArray(),JsonSerializer.SerializeToElement(terms));
            itemEvent=_inventory.Write(db,tx,command,()=>Target(operationKey)).ItemEventId;
        }
        else Target(null);
        tx.Commit();
        return new(true,itemEvent>0?"granted-with-items":"granted",resources.ToArray(),itemEvent,false,ledgerId);
    }

    // ---- Ledger reads (claim state is the ledger itself) -------------------------------------
    public bool Exists(long character,string source,string key)
    {
        using var db=_data.OpenConnection();
        return Scalar(db,null,"SELECT EXISTS(SELECT 1 FROM local_reward_ledger WHERE character_id=$1 AND source=$2 AND grant_key=$3)",character,source,key) is true;
    }
    public LocalRewardLedgerRow[] Rows(long character,string source,string keyPrefix="")
    {
        using var db=_data.OpenConnection();
        var list=new List<LocalRewardLedgerRow>();
        using var c=Cmd(db,null,"SELECT id,source,grant_key,terms::text,meta::text,created_ms FROM local_reward_ledger WHERE character_id=$1 AND source=$2 AND left(grant_key,length($3))=$3 ORDER BY id",character,source,keyPrefix);
        using var r=c.ExecuteReader();
        while(r.Read())
        {
            var terms=JsonSerializer.Deserialize<LocalRewardTerms>(r.GetString(3))!;
            JsonElement? meta=r.IsDBNull(4)?null:JsonSerializer.Deserialize<JsonElement>(r.GetString(4));
            list.Add(new(r.GetInt64(0),r.GetString(1),r.GetString(2),terms.Gains,terms.Costs,meta,r.GetInt64(5)));
        }
        return list.ToArray();
    }
    public long Balance(long character,int resourceType)
    {
        using var db=_data.OpenConnection();
        return Scalar(db,null,"SELECT amount FROM resources WHERE character_id=$1 AND kind=$2",character,ResourceKinds[resourceType-1]) as long? ?? 0;
    }

    // ---- Inventory continuation rule (replayed by NativeBuildingSpeedups) -------------------
    // The item delta must equal gains minus costs of exactly one ledger row with
    // this operation key, committed in the same transaction.
    public static void VerifyItemCommand(NativeItemContinuationCommand command,Func<string,object[],object?> scalar)
    {
        var terms=command.Terms.Deserialize<LocalRewardTerms>()??throw new InvalidDataException("Reward terms absent");
        if(NativeItemContinuationStore.Canonical(JsonSerializer.SerializeToElement(terms))!=NativeItemContinuationStore.Canonical(command.Terms) ||
           terms.Revision!=Revision || terms.Gains is null || terms.Costs is null || terms.Resources is null)
            throw new InvalidDataException("Exact reward terms required");
        var stored=scalar("SELECT terms::text FROM local_reward_ledger WHERE character_id=$1 AND account_id=$2 AND item_operation_key=$3 AND created_ms=$4 AND source=$5 AND grant_key=$6",
            [command.CharacterId,command.AccountId,command.OperationKey,command.CommittedMs,terms.Source,terms.Key]) as string
            ??throw new InvalidDataException("Reward ledger row absent");
        if(NativeItemContinuationStore.Canonical(JsonSerializer.Deserialize<JsonElement>(stored))!=NativeItemContinuationStore.Canonical(command.Terms))
            throw new InvalidDataException("Reward ledger row differs from the inventory journal");
        var items=terms.Gains.Where(l=>l.Type==2).Select(l=>(l.SubType,l.Value)).Concat(terms.Costs.Where(l=>l.Type==2).Select(l=>(l.SubType,-l.Value)))
            .GroupBy(p=>p.Item1).Select(g=>(Id:g.Key,Delta:g.Sum(p=>p.Item2))).Where(p=>p.Delta!=0).OrderBy(p=>p.Id).ToArray();
        if(!command.Changes.Select(c=>(c.Id,checked(c.After-c.Before))).SequenceEqual(items) || command.Changes.Any(c=>c.After<0))
            throw new InvalidDataException("Reward item delta differs");
        var resources=terms.Gains.Where(l=>l.Type==1).Select(l=>(l.SubType,l.Value)).Concat(terms.Costs.Where(l=>l.Type==1).Select(l=>(l.SubType,-l.Value)))
            .GroupBy(p=>p.Item1).Select(g=>(Type:g.Key,Delta:g.Sum(p=>p.Item2))).Where(p=>p.Delta!=0).OrderBy(p=>p.Type).ToArray();
        if(!terms.Resources.Select(r=>(r.Type,checked(r.After-r.Before))).SequenceEqual(resources) || terms.Resources.Any(r=>r.Before<0 || r.After<0))
            throw new InvalidDataException("Reward resource booking differs");
    }
    public static long InventoryGrantCount(long character,Func<string,object[],object?> scalar)
    {
        // Databases without this feature have no ledger and no item grants.
        if(scalar("SELECT to_regclass('public.local_reward_ledger') IS NOT NULL",[]) is not true)return 0;
        return scalar("SELECT count(*) FROM local_reward_ledger WHERE character_id=$1 AND item_operation_key IS NOT NULL",[character]) is long n?n:0;
    }

    // ---- Helpers ----------------------------------------------------------------------------
    private static void Lock(NpgsqlConnection db,NpgsqlTransaction tx,long character)=>
        Exec(db,tx,"SELECT pg_advisory_xact_lock(726519101,$1)",checked((int)character));
    internal static NpgsqlCommand Cmd(NpgsqlConnection db,NpgsqlTransaction? tx,string sql,params object[] args)
    {var c=new NpgsqlCommand(sql,db,tx);foreach(var v in args)c.Parameters.AddWithValue(v);return c;}
    internal static object? Scalar(NpgsqlConnection db,NpgsqlTransaction? tx,string sql,params object[] args)
    {using var c=Cmd(db,tx,sql,args);var v=c.ExecuteScalar();return v is DBNull?null:v;}
    internal static int Exec(NpgsqlConnection db,NpgsqlTransaction? tx,string sql,params object[] args)
    {using var c=Cmd(db,tx,sql,args);return c.ExecuteNonQuery();}
}

// Own daily/weekly reset scheduler (UTC with a configurable offset; week start
// configurable). All daily/weekly keys of events, daily gift, wheel free spins
// and later achievements/battle pass derive from it.
public sealed record LocalResetClock(int DayOffsetSeconds,DayOfWeek WeekStart)
{
    public static readonly LocalResetClock Utc=new(0,DayOfWeek.Monday);
    public long DayIndex(long ms)=>FloorDiv(FloorDiv(ms,1000)-DayOffsetSeconds,86400);
    public long DayStartMs(long day)=>checked((day*86400+DayOffsetSeconds)*1000);
    public long NextDayResetMs(long ms)=>DayStartMs(DayIndex(ms)+1);
    // Day 0 (1970-01-01) is a Thursday.
    public long WeekStartDay(long ms){var d=DayIndex(ms);var dow=(int)((d%7+7+4)%7);return d-((dow-(int)WeekStart+7)%7);}
    public long NextWeekResetMs(long ms)=>DayStartMs(WeekStartDay(ms)+7);
    public string DayKey(long ms)=>"d"+DayIndex(ms).ToString(CultureInfo.InvariantCulture);
    public string WeekKey(long ms)=>"w"+WeekStartDay(ms).ToString(CultureInfo.InvariantCulture);
    private static long FloorDiv(long a,long b)=>a>=0?a/b:-((-a+b-1)/b);
}
