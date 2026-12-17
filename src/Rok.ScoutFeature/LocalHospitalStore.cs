using System.Data;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Npgsql;
using Rok.Inventory;
using Rok.TrainingV105;

public static class LocalHospitalService{public static LocalHospitalStore? Current{get;set;}}

public sealed record LocalHealUnitCount(int UnitId,long Count);
public sealed record LocalHealJob(long Id,long Account,long Character,string Building,LocalHealUnitCount[] Units,long Food,long Wood,long Stone,long Gold,long Gems,
    long Start,long Due,long Total,string State,string RuleRevision)
{
    public long UnitTotal=>Units.Sum(u=>u.Count);
}
public sealed record LocalHealResult(bool Success,int Code,string Reason,LocalHealJob? Job=null,long? Gems=null,long ItemEventId=0,bool Replayed=false);
public sealed record LocalWoundResult(int UnitId,long Requested,long Admitted,long Died,long Capacity,long OccupiedAfter);
public sealed record LocalHospitalSnapshot(long Cursor,LocalHealJob? Job,IReadOnlyDictionary<int,long> Wounded,long Capacity,long[] ReadyJobsAfter);
public sealed record LocalHealingSpeedupTerms(long JobId,long BeforeDue,long AfterDue,long ReductionMs,string RuleRevision);
public sealed record LocalHealingTestItemTerms(string Purpose,bool EarnedReward,int[] ItemIds,long Count);

// Durable state of the own rule local-hospital-v1 (docs/local-rules/hospital.md).
// Wounded units are kept apart from the healthy stock (armies /
// native_training_unit_stock / local_troop_stock) and therefore count neither in
// marches nor in troop power. One healing job per character over all hospitals.
// local_hospital_events is the delivery outbox (cursor) and, for item changes,
// the ledger that the shared inventory continuation verifies.
public sealed class LocalHospitalStore:IDisposable
{
    public const string SpeedupKind="local-healing-speedup-v1";
    public const string TestItemKind="explicit-healing-speedup-test-allocation";
    public const int Ok=1,BadParam=4,Forbid=8,ResNotEnough=110,ProgLimit=112,ProgNoFound=116,ProgNotOver=118,NotHealing=427;
    private const string JobColumns="id,account_id,character_id,building_id,units::text,food,wood,stone,gold,gems,start_ms,due_ms,total_ms,state,rule_revision";
    private readonly NpgsqlDataSource _data;
    private readonly NativeBuildingSpeedups? _items;
    private readonly Action<NpgsqlConnection,NpgsqlTransaction,long,long> _power;
    private readonly TimeProvider _clock;
    public LocalHospitalRules Rules {get;}
    public bool SpeedupItemsEnabled=>_items is not null && Rules.Settings.SpeedupItems;

    public LocalHospitalStore(string connection,LocalHospitalRules rules,NativeBuildingSpeedups? items,Action<NpgsqlConnection,NpgsqlTransaction,long,long> power,TimeProvider? clock=null)
    {
        var config=new NpgsqlConnectionStringBuilder(connection);
        if(config.Host!="127.0.0.1" || string.IsNullOrEmpty(config.Password) || !Regex.IsMatch(config.Database??"","^rok_dgwt_[a-f0-9]{32}$"))
            throw new ArgumentException("Owned authenticated loopback PostgreSQL required.");
        Rules=rules;_items=items;_power=power;_clock=clock??TimeProvider.System;_data=NpgsqlDataSource.Create(connection);
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();Install(db,tx);tx.Commit();
    }
    public void Dispose()=>_data.Dispose();
    private long Now=>_clock.GetUtcNow().ToUnixTimeMilliseconds();

    // Additive tables only; existing tables and rows stay untouched.
    public static void Install(NpgsqlConnection db,NpgsqlTransaction tx)
    {
        Exec(db,tx,"SELECT pg_advisory_xact_lock(726519413)");
        Exec(db,tx,"""
            CREATE TABLE IF NOT EXISTS public.local_wounded_units(
              character_id bigint NOT NULL REFERENCES characters(id),
              unit_id integer NOT NULL CHECK(unit_id>0),
              wounded_count bigint NOT NULL CHECK(wounded_count>=0),
              PRIMARY KEY(character_id,unit_id));
            CREATE TABLE IF NOT EXISTS public.local_healing_jobs(
              id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
              account_id bigint NOT NULL REFERENCES accounts(id),
              character_id bigint NOT NULL REFERENCES characters(id),
              building_id text NOT NULL CHECK(length(building_id) BETWEEN 1 AND 128),
              units jsonb NOT NULL,unit_total bigint NOT NULL CHECK(unit_total>0),
              food bigint NOT NULL CHECK(food>=0),wood bigint NOT NULL CHECK(wood>=0),
              stone bigint NOT NULL CHECK(stone>=0),gold bigint NOT NULL CHECK(gold>=0),gems bigint NOT NULL CHECK(gems>=0),
              start_ms bigint NOT NULL,due_ms bigint NOT NULL,total_ms bigint NOT NULL CHECK(total_ms>0),
              state text NOT NULL CHECK(state IN ('queued','ready','claimed','cancelled')),
              rule_revision text NOT NULL,rule_json jsonb NOT NULL,finished_ms bigint NULL,
              CHECK(due_ms>=start_ms AND due_ms<=start_ms+total_ms),
              CHECK((state IN ('claimed','cancelled'))=(finished_ms IS NOT NULL)));
            CREATE UNIQUE INDEX IF NOT EXISTS local_healing_one_active
              ON public.local_healing_jobs(character_id) WHERE state IN ('queued','ready');
            CREATE TABLE IF NOT EXISTS public.local_hospital_events(
              id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
              character_id bigint NOT NULL REFERENCES characters(id),
              job_id bigint NULL REFERENCES public.local_healing_jobs(id),
              kind text NOT NULL CHECK(kind IN ('wounded','died','fixture','begin','ready','speedup','seckill','claim','cancel','test-items','help')),
              operation_key text NULL,item_command_sha256 text NULL,
              created_ms bigint NOT NULL,payload jsonb NOT NULL,
              UNIQUE(character_id,operation_key));
            ALTER TABLE public.local_hospital_events DROP CONSTRAINT IF EXISTS local_hospital_events_kind_check;
            ALTER TABLE public.local_hospital_events ADD CONSTRAINT local_hospital_events_kind_check
              CHECK(kind IN ('wounded','died','fixture','begin','ready','speedup','seckill','claim','cancel','test-items','help'));
            """);
    }

    // ---------- read side ----------
    // Used by TrainingStore.Snapshot inside its own transaction: wounded counts
    // for Unit.BadHurt and the event cursor; absent tables = nothing wounded.
    public static (IReadOnlyDictionary<int,long> Wounded,long Cursor) View(NpgsqlConnection db,NpgsqlTransaction tx,long character)
    {
        if(Scalar(db,tx,"SELECT to_regclass('public.local_hospital_events') IS NULL") is true)return(new SortedDictionary<int,long>(),0);
        return(Wounded(db,tx,character),(long)Scalar(db,tx,"SELECT coalesce(max(id),0)::bigint FROM public.local_hospital_events WHERE character_id=$1",character)!);
    }
    private static SortedDictionary<int,long> Wounded(NpgsqlConnection db,NpgsqlTransaction tx,long character)
    {
        var result=new SortedDictionary<int,long>();
        using var c=Cmd(db,tx,"SELECT unit_id,wounded_count FROM public.local_wounded_units WHERE character_id=$1 AND wounded_count>0 ORDER BY unit_id",character);
        using var r=c.ExecuteReader();while(r.Read())result[r.GetInt32(0)]=r.GetInt64(1);
        return result;
    }
    public long Capacity(NpgsqlConnection db,NpgsqlTransaction tx,long character)
    {
        var levels=new List<int>();
        using(var c=Cmd(db,tx,"SELECT level FROM buildings WHERE character_id=$1 AND kind=$2 AND native_schema=0 AND state IN (1,2) AND level>=1",character,
            LocalHospitalRules.HospitalBuildingType.ToString(CultureInfo.InvariantCulture)))
        using(var r=c.ExecuteReader())while(r.Read())levels.Add(r.GetInt32(0));
        var buff=Rok.Persistence.LocalBuffs.Current?.GetBuff(db,tx,character,LocalHospitalRules.HospitalCapacityBuff)??0;
        return Rules.TotalCapacity(levels,buff);
    }
    // Own rule: units being healed still occupy hospital space.
    public static long Occupied(NpgsqlConnection db,NpgsqlTransaction tx,long character)
        =>Convert.ToInt64(Scalar(db,tx,"""
            SELECT (SELECT coalesce(sum(wounded_count),0) FROM public.local_wounded_units WHERE character_id=$1)+
                   (SELECT coalesce(sum(unit_total),0) FROM public.local_healing_jobs WHERE character_id=$1 AND state IN ('queued','ready'))
            """,character),CultureInfo.InvariantCulture);
    private static LocalHealJob ReadJob(NpgsqlDataReader r)=>new(r.GetInt64(0),r.GetInt64(1),r.GetInt64(2),r.GetString(3),
        JsonSerializer.Deserialize<LocalHealUnitCount[]>(r.GetString(4))!,r.GetInt64(5),r.GetInt64(6),r.GetInt64(7),r.GetInt64(8),r.GetInt64(9),
        r.GetInt64(10),r.GetInt64(11),r.GetInt64(12),r.GetString(13),r.GetString(14));
    private static LocalHealJob? Active(NpgsqlConnection db,NpgsqlTransaction tx,long character,bool lockRow=false)
    {
        using var c=Cmd(db,tx,$"SELECT {JobColumns} FROM public.local_healing_jobs WHERE character_id=$1 AND state IN ('queued','ready')"+(lockRow?" FOR UPDATE":""),character);
        using var r=c.ExecuteReader();return r.Read()?ReadJob(r):null;
    }
    public LocalHospitalSnapshot Snapshot(long account,long character,long after=0)
    {
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction(IsolationLevel.RepeatableRead);
        if(Scalar(db,tx,"SELECT EXISTS(SELECT 1 FROM characters WHERE id=$1 AND account_id=$2)",character,account) is not true)
            throw new UnauthorizedAccessException("Hospital snapshot owner mismatch");
        var view=View(db,tx,character);var ready=new List<long>();
        using(var c=Cmd(db,tx,"SELECT job_id FROM public.local_hospital_events WHERE character_id=$1 AND kind='ready' AND id>$2 ORDER BY id",character,after))
        using(var r=c.ExecuteReader())while(r.Read())ready.Add(r.GetInt64(0));
        var snapshot=new LocalHospitalSnapshot(view.Cursor,Active(db,tx,character),view.Wounded,Capacity(db,tx,character),ready.ToArray());
        tx.Commit();return snapshot;
    }
    public long Balance(long character,string kind)
    {
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction(IsolationLevel.RepeatableRead);
        var value=Balance(db,tx,character,kind);tx.Commit();return value;
    }

    // ---------- combat / fixture API ----------
    // Internal API for the later battle calculator: call inside the battle's
    // transaction after the units left the healthy stock. Units beyond the
    // free hospital capacity die (own rule); both parts are logged as events.
    public LocalWoundResult AddWounded(NpgsqlConnection db,NpgsqlTransaction tx,long character,int unit,long count,string source)
    {
        if(!Rules.IsUnit(unit) || count<1)throw new ArgumentException("Known unit and positive count required");
        if(string.IsNullOrWhiteSpace(source) || source.Length>64)throw new ArgumentException("Wound source required");
        if(Scalar(db,tx,"SELECT id FROM characters WHERE id=$1 FOR UPDATE",character) is not long)throw new UnauthorizedAccessException("Unknown character");
        var capacity=Capacity(db,tx,character);var occupied=Occupied(db,tx,character);
        var admitted=Math.Min(count,Math.Max(0,capacity-occupied));var died=count-admitted;var now=Now;
        if(admitted>0)
        {
            Exec(db,tx,"INSERT INTO public.local_wounded_units(character_id,unit_id,wounded_count) VALUES($1,$2,$3) ON CONFLICT(character_id,unit_id) DO UPDATE SET wounded_count=local_wounded_units.wounded_count+EXCLUDED.wounded_count",
                character,unit,admitted);
            Event(db,tx,character,null,"wounded",now,new{UnitId=unit,Count=admitted,Source=source,Capacity=capacity,OccupiedBefore=occupied});
        }
        if(died>0)Event(db,tx,character,null,"died",now,new{UnitId=unit,Count=died,Source=source,Capacity=capacity,OccupiedBefore=occupied+admitted,Rule="overflow-dies"});
        return new(unit,count,admitted,died,capacity,occupied+admitted);
    }
    // Several unit types at once: higher tier (then higher power, then id) is
    // admitted first. Own ordering; the original order is unknown.
    public IReadOnlyList<LocalWoundResult> AddWounded(NpgsqlConnection db,NpgsqlTransaction tx,long character,IEnumerable<(int Unit,long Count)> units,string source)
        =>units.GroupBy(u=>u.Unit).Select(g=>(Unit:g.Key,Count:g.Sum(x=>x.Count)))
            .OrderByDescending(u=>Rules.Units.TryGetValue(u.Unit,out var t)?t.Tier:0).ThenByDescending(u=>Rules.Units.TryGetValue(u.Unit,out var t)?t.Power:0).ThenBy(u=>u.Unit)
            .Select(u=>AddWounded(db,tx,character,u.Unit,u.Count,source)).ToArray();
    public LocalWoundResult AddWounded(long character,int unit,long count,string source)
    {
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();
        var result=AddWounded(db,tx,character,unit,count,source);tx.Commit();return result;
    }

    // Plainly labelled test fixture (hospital.testFixture=true), never a game
    // result: wounds units taken from the healthy stock ("stock") or creates
    // them directly ("grant"). Each call is logged as kind 'fixture'.
    public LocalWoundResult Fixture(long account,long character,int unit,long count,bool fromStock)
    {
        if(!Rules.Settings.TestFixture)throw new InvalidOperationException("hospital.testFixture is disabled");
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();Own(db,tx,account,character);
        if(fromStock && !LocalTroopTraining.TakeStock(db,tx,character,unit,count))throw new InvalidDataException("Not enough healthy units for the fixture");
        var result=AddWounded(db,tx,character,unit,count,"explicit-local-hospital-test");
        Event(db,tx,character,null,"fixture",Now,new{Purpose="explicit-local-hospital-test",EarnedReward=false,UnitId=unit,Count=count,FromStock=fromStock,result.Admitted,result.Died});
        if(fromStock)_power(db,tx,account,character);
        tx.Commit();return result;
    }
    // Once-only explicit healing speedup items for client tests (no reward).
    public NativeItemContinuationResult? GrantTestItems(long account,long character,long count,string key)
    {
        if(!Rules.Settings.TestFixture || _items is null || count is <1 or >100)return null;
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();Own(db,tx,account,character);
        if(Scalar(db,tx,"SELECT EXISTS(SELECT 1 FROM public.local_hospital_events WHERE character_id=$1 AND kind='test-items')",character) is true)return null;
        var inventory=_items.Inventory.Verify(db,tx,account,character);
        int[] ids=[91,92,93,96];
        var changes=ids.Select(id=>{var before=ItemCount(db,tx,character,id);return new NativeItemCountChange(id,before,checked(before+count));}).ToArray();
        var opKey="hospital-test-items:"+key;var now=Now;
        var command=_items.Inventory.Command(account,character,opKey,inventory.Revision,now,TestItemKind,changes,
            JsonSerializer.SerializeToElement(new LocalHealingTestItemTerms("explicit-local-hospital-test",false,ids,count)));
        var result=_items.Inventory.Write(db,tx,command,()=>
            Event(db,tx,character,null,"test-items",now,new{Purpose="explicit-local-hospital-test",EarnedReward=false,ItemIds=ids,Count=count},opKey,LocalCommanderStore.CommandSha256(command)));
        tx.Commit();return result;
    }

    // ---------- healing ----------
    private (bool Ok,int Code) Hospital(NpgsqlConnection db,NpgsqlTransaction tx,long character,string building,bool requireIdle)
    {
        using var c=Cmd(db,tx,"SELECT kind,level,state,native_schema FROM buildings WHERE character_id=$1 AND id=$2 FOR UPDATE",character,building);
        using var r=c.ExecuteReader();
        if(!r.Read())return(false,NotHealing);
        var kind=r.IsDBNull(0)?"":r.GetString(0);var level=r.IsDBNull(1)?0:r.GetInt32(1);var state=r.IsDBNull(2)?0:r.GetInt32(2);var schema=r.IsDBNull(3)?-1:r.GetInt64(3);
        if(kind!=LocalHospitalRules.HospitalBuildingType.ToString(CultureInfo.InvariantCulture) || level<1 || schema!=0)return(false,NotHealing);
        // Own rule: a new healing job needs a hospital that is not being upgraded.
        if(requireIdle && state!=1)return(false,NotHealing);
        return(true,Ok);
    }
    public LocalHealResult Begin(long account,long character,string building,IReadOnlyList<LocalHealUnitCount> request,bool instant)
    {
        if(string.IsNullOrEmpty(building) || building.Length>128 || request.Count is <1 or >64 || request.Any(u=>u.Count<1) ||
           request.Select(u=>u.UnitId).Distinct().Count()!=request.Count)return new(false,BadParam,"invalid-healing");
        if(request.Any(u=>!Rules.IsUnit(u.UnitId)))return new(false,ProgNoFound,"unknown-unit");
        if(instant && !Rules.Settings.Seckill)return new(false,Forbid,"seckill-disabled");
        var units=request.OrderBy(u=>u.UnitId).ToArray();
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();Own(db,tx,account,character);
        var hospital=Hospital(db,tx,character,building,true);
        if(!hospital.Ok)return new(false,hospital.Code,"hospital-required");
        if(Active(db,tx,character,true) is { } active)
        {
            // The same intent is replayed without debit; anything else is busy.
            var same=!instant && active.Building==building && active.State=="queued" && active.Units.SequenceEqual(units);
            return same?new(true,Ok,"replayed",active,Replayed:true):new(false,ProgLimit,"healing-busy",active);
        }
        var wounded=Wounded(db,tx,character);
        if(units.Any(u=>wounded.GetValueOrDefault(u.UnitId)<u.Count))return new(false,ProgNoFound,"not-enough-wounded");
        var perUnit=units.ToDictionary(u=>u.UnitId,u=>Rules.CostPerUnit(u.UnitId));
        var cost=units.Aggregate(new LocalHealCost(0,0,0,0),(sum,u)=>sum+perUnit[u.UnitId]*u.Count);
        var speed=Rok.Persistence.LocalBuffs.Current?.GetBuff(db,tx,character,LocalHospitalRules.HealSpeedBuff)??0;
        var (baseMs,ms)=Rules.Duration(units.Select(u=>(u.UnitId,u.Count)),speed);
        var now=Now;long gems=0;var paid=cost;Dictionary<string,long>? shortfall=null;
        if(instant)
        {
            // Available resources up to the cost are spent; the shortfall and the
            // whole (buffed) time are paid in gems (client GetHealingCost secPrice).
            shortfall=new();var spend=new Dictionary<string,long>();
            foreach(var (kind,amount) in cost.Items()){var have=Balance(db,tx,character,kind);spend[kind]=Math.Min(have,amount);shortfall[kind]=amount-spend[kind];}
            gems=Rules.InstantGems(ms/1000,shortfall);
            if(Balance(db,tx,character,"gems")<gems)return new(false,ResNotEnough,"insufficient-gems");
            paid=new(spend["food"],spend["wood"],spend["stone"],spend["gold"]);
        }
        else if(cost.Items().Any(c=>c.Amount>0 && Balance(db,tx,character,c.Kind)<c.Amount))return new(false,ResNotEnough,"insufficient-resources");
        foreach(var (kind,amount) in paid.Items())
            if(amount>0 && Exec(db,tx,"UPDATE resources SET amount=amount-$3 WHERE character_id=$1 AND kind=$2 AND amount>=$3",character,kind,amount)!=1)
                throw new InvalidDataException("Resource reservation changed under owner lock");
        if(gems>0 && Exec(db,tx,"UPDATE resources SET amount=amount-$2 WHERE character_id=$1 AND kind='gems' AND amount>=$2",character,gems)!=1)
            throw new InvalidDataException("Gem payment changed under owner lock");
        foreach(var u in units)
            if(Exec(db,tx,"UPDATE public.local_wounded_units SET wounded_count=wounded_count-$3 WHERE character_id=$1 AND unit_id=$2 AND wounded_count>=$3",character,u.UnitId,u.Count)!=1)
                throw new InvalidDataException("Wounded stock changed under owner lock");
        var terms=JsonSerializer.Serialize(new
        {
            Revision=Rules.Revision,Rules.Settings.CostShare,CostPerUnit=perUnit.OrderBy(p=>p.Key).Select(p=>new{UnitId=p.Key,p.Value.Food,p.Value.Wood,p.Value.Stone,p.Value.Gold}),
            HealSpeed=speed,BaseDurationMs=baseMs,DurationMs=ms,Rounding="ceil-second",MinimumSeconds=Rules.Settings.MinimumHealSeconds,
            Instant=instant?new{Gems=gems,Shortfall=shortfall,PricingSha256=Rules.Pricing.TableSha256}:null
        });
        LocalHealJob job;
        using(var c=Cmd(db,tx,$"""
            INSERT INTO public.local_healing_jobs(account_id,character_id,building_id,units,unit_total,food,wood,stone,gold,gems,start_ms,due_ms,total_ms,state,rule_revision,rule_json,finished_ms)
            VALUES($1,$2,$3,$4::jsonb,$5,$6,$7,$8,$9,$10,$11,$12,$13,$14,$15,$16::jsonb,$17) RETURNING {JobColumns}
            """,account,character,building,JsonSerializer.Serialize(units),units.Sum(u=>u.Count),paid.Food,paid.Wood,paid.Stone,paid.Gold,gems,
            instant?now-ms:now,now+(instant?0:ms),ms,instant?"claimed":"queued",Rules.Revision,terms,instant?(object)now:DBNull.Value))
        using(var r=c.ExecuteReader()){if(!r.Read())throw new InvalidDataException("Healing insert missing");job=ReadJob(r);}
        Event(db,tx,character,job.Id,"begin",now,job);
        if(instant)
        {
            foreach(var u in units)LocalTroopTraining.AddStock(db,tx,character,u.UnitId,u.Count);
            Event(db,tx,character,job.Id,"seckill",now,new{Gems=gems,Shortfall=shortfall});
            _power(db,tx,account,character);
        }
        tx.Commit();return new(true,Ok,instant?"healed-instantly":"started",job,instant?gems:null);
    }
    private static LocalHealJob Ready(NpgsqlConnection db,NpgsqlTransaction tx,LocalHealJob job,long now)
    {
        if(job.State!="queued" || now<job.Due)return job;
        if(Exec(db,tx,"UPDATE public.local_healing_jobs SET state='ready' WHERE id=$1 AND state='queued'",job.Id)!=1)throw new InvalidDataException("Healing ready conflict");
        job=job with{State="ready"};Event(db,tx,job.Character,job.Id,"ready",now,job);return job;
    }
    public int AdvanceDue(CancellationToken cancellation=default)
    {
        var now=Now;var due=new List<(long Account,long Character)>();
        using(var db=_data.OpenConnection())using(var tx=db.BeginTransaction(IsolationLevel.RepeatableRead))
        using(var c=Cmd(db,tx,"SELECT account_id,character_id FROM public.local_healing_jobs WHERE state='queued' AND due_ms<=$1 ORDER BY id LIMIT 100",now))
        using(var r=c.ExecuteReader())while(r.Read())due.Add((r.GetInt64(0),r.GetInt64(1)));
        var count=0;
        foreach(var item in due)
        {
            cancellation.ThrowIfCancellationRequested();
            using var db=_data.OpenConnection();using var tx=db.BeginTransaction();Own(db,tx,item.Account,item.Character);
            if(Active(db,tx,item.Character,true) is {State:"queued"} job && now>=job.Due){Ready(db,tx,job,now);count++;}
            tx.Commit();
        }
        return count;
    }
    // ApiHealingEndReq 336: healed units return to the healthy stock.
    public LocalHealResult Claim(long account,long character,string building)
    {
        if(string.IsNullOrEmpty(building) || building.Length>128)return new(false,BadParam,"invalid-building");
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();Own(db,tx,account,character);
        if(!Hospital(db,tx,character,building,false).Ok)return new(false,NotHealing,"hospital-required");
        if(Active(db,tx,character,true) is not { } job)return new(false,ProgNoFound,"no-healing");
        var now=Now;job=Ready(db,tx,job,now);
        if(job.State!="ready"){tx.Commit();return new(false,ProgNotOver,"healing-not-ready",job);}
        foreach(var u in job.Units)LocalTroopTraining.AddStock(db,tx,character,u.UnitId,u.Count);
        if(Exec(db,tx,"UPDATE public.local_healing_jobs SET state='claimed',finished_ms=$2 WHERE id=$1 AND state='ready'",job.Id,now)!=1)throw new InvalidDataException("Healing claim conflict");
        job=job with{State="claimed"};Event(db,tx,character,job.Id,"claim",now,job);_power(db,tx,account,character);
        tx.Commit();return new(true,Ok,"claimed",job);
    }
    // ApiHealingCancelReq 335 (own rule): only a running job; every paid
    // resource is refunded in full and the units return to the wounded.
    public LocalHealResult Cancel(long account,long character,string building)
    {
        if(string.IsNullOrEmpty(building) || building.Length>128)return new(false,BadParam,"invalid-building");
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();Own(db,tx,account,character);
        if(!Hospital(db,tx,character,building,false).Ok)return new(false,NotHealing,"hospital-required");
        if(Active(db,tx,character,true) is not { } job)return new(false,ProgNoFound,"no-healing");
        var now=Now;
        if(job.State!="queued" || now>=job.Due)return new(false,Forbid,"healing-not-cancellable",job);
        foreach(var (kind,amount) in new[]{("food",job.Food),("wood",job.Wood),("stone",job.Stone),("gold",job.Gold)})
            if(amount>0 && Exec(db,tx,"UPDATE resources SET amount=amount+$3 WHERE character_id=$1 AND kind=$2",character,kind,amount)!=1)
                throw new InvalidDataException("Owned refund resource row required");
        foreach(var u in job.Units)
            Exec(db,tx,"INSERT INTO public.local_wounded_units(character_id,unit_id,wounded_count) VALUES($1,$2,$3) ON CONFLICT(character_id,unit_id) DO UPDATE SET wounded_count=local_wounded_units.wounded_count+EXCLUDED.wounded_count",
                character,u.UnitId,u.Count);
        if(Exec(db,tx,"UPDATE public.local_healing_jobs SET state='cancelled',finished_ms=$2 WHERE id=$1 AND state='queued'",job.Id,now)!=1)throw new InvalidDataException("Healing cancel conflict");
        job=job with{State="cancelled"};Event(db,tx,character,job.Id,"cancel",now,new{job.Id,Refund=new{job.Food,job.Wood,job.Stone,job.Gold}});
        tx.Commit();return new(true,Ok,"cancelled",job);
    }
    // ApiHealingSeckillReq 333: finish the running job with gems for the
    // remaining time; units return directly to the healthy stock.
    public LocalHealResult Seckill(long account,long character,string building)
    {
        if(!Rules.Settings.Seckill)return new(false,Forbid,"seckill-disabled");
        if(string.IsNullOrEmpty(building) || building.Length>128)return new(false,BadParam,"invalid-building");
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();Own(db,tx,account,character);
        if(!Hospital(db,tx,character,building,false).Ok)return new(false,NotHealing,"hospital-required");
        if(Active(db,tx,character,true) is not { } job)return new(false,ProgNoFound,"no-healing");
        var now=Now;
        if(job.State!="queued" || now>=job.Due)return new(false,Forbid,"healing-already-due",job);
        var seconds=(job.Due-now+999)/1000;
        var gems=Rules.InstantGems(seconds,new Dictionary<string,long>());
        if(Balance(db,tx,character,"gems")<gems)return new(false,ResNotEnough,"insufficient-gems",job);
        if(gems>0 && Exec(db,tx,"UPDATE resources SET amount=amount-$2 WHERE character_id=$1 AND kind='gems' AND amount>=$2",character,gems)!=1)
            throw new InvalidDataException("Gem payment changed under owner lock");
        foreach(var u in job.Units)LocalTroopTraining.AddStock(db,tx,character,u.UnitId,u.Count);
        if(Exec(db,tx,"UPDATE public.local_healing_jobs SET state='claimed',finished_ms=$2,due_ms=$2,gems=gems+$3 WHERE id=$1 AND state='queued'",job.Id,now,gems)!=1)
            throw new InvalidDataException("Healing seckill conflict");
        job=job with{State="claimed",Due=now,Gems=job.Gems+gems};
        Event(db,tx,character,job.Id,"seckill",now,new{Gems=gems,RemainingSeconds=seconds});
        _power(db,tx,account,character);
        tx.Commit();return new(true,Ok,"healed-instantly",job,gems);
    }
    // ApiSpeedupReq Type 4 (Healing): original item seconds shorten the running
    // job. Own rule: excess time is forfeited; reaching zero makes it ready.
    public LocalHealResult Speedup(long account,long character,string target,string key,(int Id,long Count)[] items)
    {
        if(!SpeedupItemsEnabled)return new(false,Forbid,"speedup-not-admitted");
        if(!Regex.IsMatch(key,"^[a-f0-9]{32}$"))throw new ArgumentException("Unique received-command key required");
        long reduction;
        try{reduction=Rules.ReductionMs(items);}
        catch(Exception e) when(e is InvalidDataException or OverflowException){return new(false,Forbid,"unadmitted-speedup-items");}
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();Own(db,tx,account,character);
        var inventory=_items!.Inventory.Verify(db,tx,account,character);
        if(Active(db,tx,character,true) is not { } job)return new(false,Forbid,"no-healing");
        if(target!=job.Building && !Hospital(db,tx,character,target,false).Ok)return new(false,Forbid,"target-not-hospital");
        var now=Now;
        if(job.State!="queued" || now>=job.Due)return new(false,Forbid,"healing-already-due",job);
        var changes=new List<NativeItemCountChange>();
        foreach(var (id,count) in items.OrderBy(i=>i.Id))
        {
            var have=Scalar(db,tx,"SELECT item_count FROM native_item_state WHERE character_id=$1 AND item_id=$2 AND expire_raw IS NULL",character,id) as long?;
            if(have is null || have<count)return new(false,Forbid,"insufficient-items-or-unknown-expiry",job);
            changes.Add(new(id,have.Value,checked(have.Value-count)));
        }
        var after=Math.Max(now,job.Due-reduction);var opKey="hospital-speedup:"+key;
        var command=_items.Inventory.Command(account,character,opKey,inventory.Revision,now,SpeedupKind,changes.ToArray(),
            JsonSerializer.SerializeToElement(new LocalHealingSpeedupTerms(job.Id,job.Due,after,reduction,Rules.Revision)));
        var adjusted=job with{Due=after};
        var result=_items.Inventory.Write(db,tx,command,()=>
        {
            if(Exec(db,tx,"UPDATE public.local_healing_jobs SET due_ms=$3 WHERE id=$1 AND state='queued' AND due_ms=$2",job.Id,job.Due,after)!=1)
                throw new InvalidDataException("Healing job changed under owner lock");
            Event(db,tx,character,job.Id,"speedup",now,new{JobId=job.Id,BeforeDue=job.Due,AfterDue=after,ReductionMs=reduction,Forfeited=Math.Max(0,reduction-(job.Due-now))},
                opKey,LocalCommanderStore.CommandSha256(command));
            adjusted=Ready(db,tx,adjusted,now);
        });
        tx.Commit();return new(true,Ok,"original-item-seconds-applied",adjusted,null,result.ItemEventId);
    }

    // ---------- inventory continuation proofs ----------
    // Every hospital item change has exactly one ledger event with the command
    // hash, written in the same transaction (works with the switch turned off).
    public static bool IsItemKind(string kind)=>kind is SpeedupKind or TestItemKind;
    public static void VerifyItemCommand(NativeItemContinuationCommand command,Func<string,object[],object?> scalar)
    {
        if(scalar("SELECT to_regclass('public.local_hospital_events') IS NOT NULL",[]) is not true ||
           scalar("SELECT item_command_sha256 FROM public.local_hospital_events WHERE character_id=$1 AND operation_key=$2",[command.CharacterId,command.OperationKey]) as string
           !=LocalCommanderStore.CommandSha256(command))
            throw new InvalidDataException("Hospital item change has no exact ledger event");
        if(command.Kind==SpeedupKind)
        {
            var terms=command.Terms.Deserialize<LocalHealingSpeedupTerms>()??throw new InvalidDataException("Healing speedup terms absent");
            if(command.Changes.Any(c=>c.After>=c.Before) || terms.AfterDue>terms.BeforeDue || terms.ReductionMs<=0)
                throw new InvalidDataException("Healing speedup item change differs");
        }
        else if(command.Changes.Any(c=>c.After<=c.Before) ||
            (long)scalar("SELECT count(*) FROM native_item_continuations WHERE character_id=$1 AND command->>'Kind'=$2",[command.CharacterId,TestItemKind])! !=1)
            throw new InvalidDataException("Exact once-only hospital test items required");
    }
    public static void VerifyItemSnapshot(long character,Func<string,object[],object?> scalar)
    {
        var ledger=scalar("SELECT to_regclass('public.local_hospital_events') IS NOT NULL",[]) is true
            ?(long)scalar("SELECT count(*) FROM public.local_hospital_events WHERE character_id=$1 AND item_command_sha256 IS NOT NULL",[character])!:0L;
        if(ledger!=(long)scalar("SELECT count(*) FROM native_item_continuations WHERE character_id=$1 AND command->>'Kind' IN ($2,$3)",[character,SpeedupKind,TestItemKind])!)
            throw new InvalidDataException("Unlinked hospital item ledger events");
    }

    // Own rule local-alliance-v1: an alliance help shortens the running job
    // like a speedup without items; the new event makes the socket push the status.
    public static void ApplyHelp(NpgsqlConnection db,NpgsqlTransaction tx,long character,long job,long before,long after,long now)
    {
        if(Exec(db,tx,"UPDATE public.local_healing_jobs SET due_ms=$3 WHERE id=$1 AND character_id=$4 AND state='queued' AND due_ms=$2",job,before,after,character)!=1)
            throw new InvalidDataException("Helped healing job changed");
        Event(db,tx,character,job,"help",now,new{JobId=job,BeforeDue=before,AfterDue=after,ReductionMs=before-after});
    }

    // ---------- helpers ----------
    private static void Event(NpgsqlConnection db,NpgsqlTransaction tx,long character,long? job,string kind,long now,object payload,string? key=null,string? sha=null)
        =>Exec(db,tx,"INSERT INTO public.local_hospital_events(character_id,job_id,kind,operation_key,item_command_sha256,created_ms,payload) VALUES($1,$2,$3,$4,$5,$6,$7::jsonb)",
            character,job is { } j?(object)j:DBNull.Value,kind,key is null?DBNull.Value:(object)key,sha is null?DBNull.Value:(object)sha,now,JsonSerializer.Serialize(payload));
    private static long ItemCount(NpgsqlConnection db,NpgsqlTransaction tx,long character,int id)
        =>Scalar(db,tx,"SELECT item_count FROM native_item_state WHERE character_id=$1 AND item_id=$2 AND expire_raw IS NULL",character,id) as long? ?? 0;
    private static long Balance(NpgsqlConnection db,NpgsqlTransaction tx,long character,string kind)
        =>Scalar(db,tx,"SELECT amount FROM resources WHERE character_id=$1 AND kind=$2",character,kind) is long n?n:0;
    private static void Own(NpgsqlConnection db,NpgsqlTransaction tx,long account,long character)
    {
        if(Scalar(db,tx,"SELECT id FROM characters WHERE id=$1 AND account_id=$2 FOR UPDATE",character,account) is not long)
            throw new UnauthorizedAccessException("Character is not owned by this account.");
    }
    private static NpgsqlCommand Cmd(NpgsqlConnection db,NpgsqlTransaction tx,string sql,params object[] values)
    {var c=new NpgsqlCommand(sql,db,tx);foreach(var v in values)c.Parameters.Add(new NpgsqlParameter{Value=v});return c;}
    private static int Exec(NpgsqlConnection db,NpgsqlTransaction tx,string sql,params object[] values){using var c=Cmd(db,tx,sql,values);return c.ExecuteNonQuery();}
    private static object? Scalar(NpgsqlConnection db,NpgsqlTransaction tx,string sql,params object[] values){using var c=Cmd(db,tx,sql,values);return c.ExecuteScalar();}
}

public sealed class LocalHospitalSimulation(ILogger<LocalHospitalSimulation> logger):BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer=new PeriodicTimer(TimeSpan.FromMilliseconds(250));
        try
        {
            do
            {
                if(LocalHospitalService.Current is not { } store)continue;
                try{var count=store.AdvanceDue(stoppingToken);if(count>0)logger.LogInformation("Local healing ready: {Count}",count);}
                catch(OperationCanceledException) when(stoppingToken.IsCancellationRequested){break;}
                catch(Exception error){logger.LogError("Healing advancement retained for retry: {ErrorType}",error.GetType().Name);}
            }while(await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch(OperationCanceledException) when(stoppingToken.IsCancellationRequested){}
    }
}
