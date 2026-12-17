using System.Globalization;
using System.Text.Json;
using Npgsql;

namespace Rok.TrainingV105;

// Durable jobs of the own rule local-troops-v1. Separate tables keep the
// accepted native_training_v87_* schema, its constraint authentication and old
// jobs untouched. Every method runs inside the caller's transaction after the
// character -> building locks taken by TrainingStore.
// Stock locations: unit 1 -> armies, units 2-4 -> native_training_unit_stock
// (existing T1 tables), every other unit -> local_troop_stock.
internal sealed class LocalTroopTraining(LocalTroopRules rules,Action<NpgsqlConnection,NpgsqlTransaction,long,long> power)
{
    internal LocalTroopRules Rules=>rules;
    private const string Columns="id,account_id,character_id,building_id,unit_id,unit_count,start_ms,due_ms,total_ms,state,rule_revision,rule_json::text";

    internal static void Install(NpgsqlConnection db,NpgsqlTransaction tx)=>Exec(db,tx,"""
        CREATE TABLE IF NOT EXISTS public.local_troop_training_jobs(
          id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
          account_id bigint NOT NULL REFERENCES accounts(id),
          character_id bigint NOT NULL REFERENCES characters(id),
          building_id text NOT NULL CHECK(length(building_id) BETWEEN 1 AND 128),
          unit_id integer NOT NULL CHECK(unit_id>0),
          from_unit_id integer NULL CHECK(from_unit_id IS NULL OR from_unit_id>0),
          unit_count bigint NOT NULL CHECK(unit_count>0),
          food bigint NOT NULL CHECK(food>=0),wood bigint NOT NULL CHECK(wood>=0),
          stone bigint NOT NULL CHECK(stone>=0),gold bigint NOT NULL CHECK(gold>=0),
          start_ms bigint NOT NULL,due_ms bigint NOT NULL,total_ms bigint NOT NULL CHECK(total_ms>0),
          state text NOT NULL CHECK(state IN ('queued','ready','claimed','cancelled')),
          rule_revision text NOT NULL,rule_json jsonb NOT NULL,finished_ms bigint NULL,
          CHECK(due_ms=start_ms+total_ms),
          CHECK((state IN ('claimed','cancelled'))=(finished_ms IS NOT NULL)));
        CREATE UNIQUE INDEX IF NOT EXISTS local_troop_training_active_building
          ON public.local_troop_training_jobs(character_id,building_id) WHERE state IN ('queued','ready');
        CREATE TABLE IF NOT EXISTS public.local_troop_training_outbox(
          id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
          job_id bigint NOT NULL REFERENCES public.local_troop_training_jobs(id),
          account_id bigint NOT NULL,character_id bigint NOT NULL,
          kind text NOT NULL CHECK(kind IN ('begin','ready','claim','cancel')),
          created_ms bigint NOT NULL,payload jsonb NOT NULL,UNIQUE(job_id,kind));
        CREATE TABLE IF NOT EXISTS public.local_troop_stock(
          character_id bigint NOT NULL REFERENCES characters(id),
          unit_id integer NOT NULL CHECK(unit_id>4),
          unit_count bigint NOT NULL CHECK(unit_count>=0),
          PRIMARY KEY(character_id,unit_id));
        ALTER TABLE public.native_training_unit_stock DROP CONSTRAINT IF EXISTS native_training_unit_stock_unit_id_check;
        ALTER TABLE public.native_training_unit_stock ADD CONSTRAINT native_training_unit_stock_unit_id_check CHECK(unit_id IN (2,3,4));
        """);

    private static NpgsqlCommand Cmd(NpgsqlConnection db,NpgsqlTransaction tx,string sql,params object[] values)
    {var cmd=new NpgsqlCommand(sql,db,tx);foreach(var value in values)cmd.Parameters.Add(new NpgsqlParameter{Value=value});return cmd;}
    private static int Exec(NpgsqlConnection db,NpgsqlTransaction tx,string sql,params object[] values)
    {using var c=Cmd(db,tx,sql,values);return c.ExecuteNonQuery();}
    private static object? Scalar(NpgsqlConnection db,NpgsqlTransaction tx,string sql,params object[] values)
    {using var c=Cmd(db,tx,sql,values);return c.ExecuteScalar();}
    private static TrainingJob Job(NpgsqlDataReader r)=>new(r.GetInt64(0),r.GetInt64(1),r.GetInt64(2),r.GetString(3),r.GetInt32(4),r.GetInt64(5),
        r.GetInt64(6),r.GetInt64(7),r.GetInt64(8),r.GetString(9),r.GetString(10),r.GetString(11));
    private static void Event(NpgsqlConnection db,NpgsqlTransaction tx,TrainingJob job,string kind,long now)
        =>Exec(db,tx,"INSERT INTO public.local_troop_training_outbox(job_id,account_id,character_id,kind,created_ms,payload) VALUES($1,$2,$3,$4,$5,$6::jsonb)",
            job.Id,job.Account,job.Character,kind,now,JsonSerializer.Serialize(job));

    internal static TrainingJob? Active(NpgsqlConnection db,NpgsqlTransaction tx,long character,string building)
    {
        using var c=Cmd(db,tx,$"SELECT {Columns} FROM public.local_troop_training_jobs WHERE character_id=$1 AND building_id=$2 AND state IN ('queued','ready')",character,building);
        using var r=c.ExecuteReader();return r.Read()?Job(r):null;
    }
    internal static TrainingJob? LastClaimed(NpgsqlConnection db,NpgsqlTransaction tx,long character,string building,out long finished)
    {
        finished=0;
        using var c=Cmd(db,tx,$"SELECT {Columns},finished_ms FROM public.local_troop_training_jobs WHERE character_id=$1 AND building_id=$2 AND state='claimed' ORDER BY id DESC LIMIT 1",character,building);
        using var r=c.ExecuteReader();if(!r.Read())return null;finished=r.GetInt64(12);return Job(r);
    }

    // Highest completed level of a technique type; state 2 keeps the completed
    // level while the next level is researched. No research table = level 0.
    private static long TechniqueLevel(NpgsqlConnection db,NpgsqlTransaction tx,long character,int type)
    {
        if(Scalar(db,tx,"SELECT to_regclass('public.technique_states') IS NULL") is true)return 0;
        return Scalar(db,tx,"SELECT coalesce(max(level),0)::bigint FROM public.technique_states WHERE character_id=$1 AND type=$2 AND native_schema=0 AND state IN (1,2)",character,type) is long level?level:0;
    }
    private static long Balance(NpgsqlConnection db,NpgsqlTransaction tx,long character,string kind)
        =>Scalar(db,tx,"SELECT amount FROM resources WHERE character_id=$1 AND kind=$2",character,kind) is long n?n:throw new InvalidDataException("Owned resource row missing.");

    internal static void AddStock(NpgsqlConnection db,NpgsqlTransaction tx,long character,int unit,long count)
    {
        if(unit==1)
        {
            if(Exec(db,tx,"UPDATE armies SET unit_count=unit_count+$2 WHERE character_id=$1 AND unit_id=1",character,count)!=1)throw new InvalidDataException("Infantry stock target changed.");
        }
        else Exec(db,tx,(unit<=4
            ?"INSERT INTO native_training_unit_stock(character_id,unit_id,unit_count) VALUES($1,$2,$3) ON CONFLICT(character_id,unit_id) DO UPDATE SET unit_count=native_training_unit_stock.unit_count+EXCLUDED.unit_count"
            :"INSERT INTO local_troop_stock(character_id,unit_id,unit_count) VALUES($1,$2,$3) ON CONFLICT(character_id,unit_id) DO UPDATE SET unit_count=local_troop_stock.unit_count+EXCLUDED.unit_count"),
            character,unit,count);
    }
    internal static bool TakeStock(NpgsqlConnection db,NpgsqlTransaction tx,long character,int unit,long count)
        =>Exec(db,tx,unit==1?"UPDATE armies SET unit_count=unit_count-$3 WHERE character_id=$1 AND unit_id=$2 AND unit_count>=$3":
            unit<=4?"UPDATE native_training_unit_stock SET unit_count=unit_count-$3 WHERE character_id=$1 AND unit_id=$2 AND unit_count>=$3":
            "UPDATE local_troop_stock SET unit_count=unit_count-$3 WHERE character_id=$1 AND unit_id=$2 AND unit_count>=$3",character,unit,count)==1;

    internal TrainingResult Begin(NpgsqlConnection db,NpgsqlTransaction tx,long now,long account,long character,string building,
        string kind,int level,int? state,long? schema,int unit,int? fromUnit,long count)
    {
        if(Active(db,tx,character,building) is { } active)
        {
            // Same intent is replayed without debit; anything else is busy.
            var same=active.Account==account && active.Unit==unit && active.Count==count && LocalTroopRules.FromUnit(active)==fromUnit;
            return new(same,same?"replayed":"building-busy",active,same);
        }
        // Stored civilization (new-character-v1); historical characters (0) keep the configured one.
        var civ=Scalar(db,tx,"SELECT civilization FROM characters WHERE id=$1",character) is int civilization && civilization is >=1 and <=15
            ?rules.For(civilization):rules;
        if(!civ.Units.TryGetValue(unit,out var target))return new(false,"unsupported-or-invalid-training",null);
        if(kind!=target.BuildingType.ToString(CultureInfo.InvariantCulture) || state!=1 || schema!=0 || level<target.BuildingLevel)
            return new(false,"owned-training-building-required",null);
        if(civ.Capacity(target.BuildingType,level) is not { } capacity)return new(false,"owned-training-building-required",null);
        var extra=count>capacity?LocalTrainingCapacity.Use(db,tx,character,count-capacity):0; // local-item-use-v2 training capacity items
        if(count<1 || count>capacity+extra)return new(false,"training-count-limit",null);
        if(target.TechType>0 && TechniqueLevel(db,tx,character,target.TechType)<target.TechLevel)return new(false,"technique-required",null);
        LocalTroopTerms terms;
        if(fromUnit is { } from)
        {
            if(civ.PromotionTerms(from,unit,level,capacity) is not { } promotion)return new(false,"invalid-promotion",null);
            terms=promotion;
        }
        else terms=civ.TrainingTerms(target,level,capacity);
        if(unit==1 && (Scalar(db,tx,"SELECT count(*) FROM armies WHERE character_id=$1 AND unit_id=1",character) is not long armyCount || armyCount!=1))
            return new(false,"single-owned-unit1-stock-required",null);
        var costs=new[]{("food",checked(terms.FoodPerUnit*count)),("wood",checked(terms.WoodPerUnit*count)),
            ("stone",checked(terms.StonePerUnit*count)),("gold",checked(terms.GoldPerUnit*count))};
        foreach(var (resource,amount) in costs)
            if(amount>0 && Balance(db,tx,character,resource)<amount)return new(false,"insufficient-resources",null);
        // Caller rolls back on failure, so a partial take/debit never commits.
        if(fromUnit is { } source && !TakeStock(db,tx,character,source,count))return new(false,"insufficient-units",null);
        foreach(var (resource,amount) in costs)
            if(amount>0 && Exec(db,tx,"UPDATE resources SET amount=amount-$3 WHERE character_id=$1 AND kind=$2 AND amount>=$3",character,resource,amount)!=1)
                throw new InvalidDataException("Resource reservation changed under owner lock.");
        // Own rule local-research-v1: completed techniques' Training_Speed (2200), client
        // formula ceil(T/(1+b)); the applied bonus is frozen into the job's rule_json.
        var baseTotal=checked(terms.SecondsPerUnit*count*1000);
        var trainingSpeed=Rok.Persistence.LocalBuffs.Current?.GetBuff(db,tx,character,Rok.Persistence.LocalBuffTypes.TrainingSpeed)??0;
        var total=Rok.Persistence.LocalBuffs.ApplyCeiling(baseTotal,trainingSpeed);TrainingJob job;
        var ruleJson=JsonSerializer.Serialize(terms);
        if(total!=baseTotal)
        {
            var node=System.Text.Json.Nodes.JsonNode.Parse(ruleJson)!.AsObject();
            node["localBuff"]=new System.Text.Json.Nodes.JsonObject{["revision"]=Rok.Persistence.LocalBuffs.Revision,
                ["buffType"]=Rok.Persistence.LocalBuffTypes.TrainingSpeed,["value"]=trainingSpeed,
                ["baseDurationMs"]=baseTotal,["durationMs"]=total,["rounding"]="ceil-second"};
            ruleJson=node.ToJsonString();
        }
        // Own rule local-fte-v1: the intro's single training (v1 steps 30-32 have no speed-up step)
        // lasts at most introTrainingSeconds; recorded in rule_json, later trainings are unchanged.
        if(fromUnit is null && LocalFteStore.Current is {Rules.IntroTrainingSeconds:>0} fte && total>fte.Rules.IntroTrainingSeconds*1000L &&
           Scalar(db,tx,"SELECT count(*) FROM public.local_troop_training_jobs WHERE character_id=$1",character) is 0L && fte.InTutorial(character))
        {
            var node=System.Text.Json.Nodes.JsonNode.Parse(ruleJson)!.AsObject();
            node["localFte"]=new System.Text.Json.Nodes.JsonObject{["revision"]=fte.Rules.Revision,["durationMs"]=fte.Rules.IntroTrainingSeconds*1000L,["ruleDurationMs"]=total};
            ruleJson=node.ToJsonString();total=fte.Rules.IntroTrainingSeconds*1000L;
        }
        using(var cmd=Cmd(db,tx,$"""
            INSERT INTO public.local_troop_training_jobs(account_id,character_id,building_id,unit_id,from_unit_id,unit_count,food,wood,stone,gold,start_ms,due_ms,total_ms,state,rule_revision,rule_json)
            VALUES($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11,$12,$13,'queued',$14,$15::jsonb) RETURNING {Columns}
            """,account,character,building,unit,fromUnit is { } f?(object)f:DBNull.Value,count,costs[0].Item2,costs[1].Item2,costs[2].Item2,costs[3].Item2,
            now,checked(now+total),total,terms.Revision,ruleJson))
        using(var r=cmd.ExecuteReader()){if(!r.Read())throw new InvalidDataException("Local training insert missing.");job=Job(r);}
        Event(db,tx,job,"begin",now);
        if(fromUnit is not null)power(db,tx,account,character); // promoted units left the stock
        return new(true,"started",job);
    }

    internal static TrainingJob Ready(NpgsqlConnection db,NpgsqlTransaction tx,TrainingJob job,long now)
    {
        if(job.State!="queued" || now<job.Due)return job;
        Exec(db,tx,"UPDATE public.local_troop_training_jobs SET state='ready' WHERE id=$1 AND state='queued'",job.Id);
        job=job with{State="ready"};Event(db,tx,job,"ready",now);return job;
    }
    internal static List<(long Account,long Character,string Building)> Due(NpgsqlConnection db,NpgsqlTransaction tx,long now)
    {
        var due=new List<(long,long,string)>();
        using var cmd=Cmd(db,tx,"SELECT account_id,character_id,building_id FROM public.local_troop_training_jobs WHERE state='queued' AND due_ms<=$1 ORDER BY character_id,id LIMIT 100",now);
        using var r=cmd.ExecuteReader();while(r.Read())due.Add((r.GetInt64(0),r.GetInt64(1),r.GetString(2)));
        return due;
    }

    internal TrainingResult Claim(NpgsqlConnection db,NpgsqlTransaction tx,TrainingJob job,long now)
    {
        job=Ready(db,tx,job,now);if(job.State!="ready")return new(false,"training-not-ready",job);
        AddStock(db,tx,job.Character,job.Unit,job.Count);
        if(Exec(db,tx,"UPDATE public.local_troop_training_jobs SET state='claimed',finished_ms=$2 WHERE id=$1 AND state='ready'",job.Id,now)!=1)
            throw new InvalidDataException("Local training claim conflict.");
        job=job with{State="claimed"};Event(db,tx,job,"claim",now);power(db,tx,job.Account,job.Character);
        return new(true,"claimed",job);
    }

    // Own cancel rule: half of every paid resource (rounded down) is returned;
    // a promotion also returns all source units. Only queued jobs before due.
    internal TrainingResult Cancel(NpgsqlConnection db,NpgsqlTransaction tx,TrainingJob job,long now)
    {
        if(job.State!="queued" || now<job.Start || now>=job.Due)return new(false,"training-not-cancellable",job);
        long food,wood,stone,gold;int? from;
        using(var cmd=Cmd(db,tx,"SELECT food,wood,stone,gold,from_unit_id FROM public.local_troop_training_jobs WHERE id=$1 FOR UPDATE",job.Id))
        using(var r=cmd.ExecuteReader())
        {
            if(!r.Read())throw new InvalidDataException("Local training job vanished.");
            food=r.GetInt64(0);wood=r.GetInt64(1);stone=r.GetInt64(2);gold=r.GetInt64(3);from=r.IsDBNull(4)?null:r.GetInt32(4);
        }
        foreach(var (resource,paid) in new[]{("food",food),("wood",wood),("stone",stone),("gold",gold)})
            if(paid/2>0 && Exec(db,tx,"UPDATE resources SET amount=amount+$3 WHERE character_id=$1 AND kind=$2",job.Character,resource,paid/2)!=1)
                throw new InvalidDataException("Exact owned refund resource required.");
        if(from is { } source)AddStock(db,tx,job.Character,source,job.Count);
        if(Exec(db,tx,"UPDATE public.local_troop_training_jobs SET state='cancelled',finished_ms=$2 WHERE id=$1 AND state='queued'",job.Id,now)!=1)
            throw new InvalidDataException("Local cancellation state conflict.");
        job=job with{State="cancelled"};Event(db,tx,job,"cancel",now);
        if(from is not null)power(db,tx,job.Account,job.Character);
        return new(true,"cancelled",job);
    }

    // core-100: home troop stock of a character from the same sources as the 1234 troop list (TrainingStore.Snapshot):
    // armies T1 infantry, native_training_unit_stock and local_troop_stock, one entry per unit.
    public static IReadOnlyList<(int Unit,long Count)> HomeUnits(NpgsqlDataSource data,long character)
    {
        using var db=data.OpenConnection();using var tx=db.BeginTransaction(System.Data.IsolationLevel.RepeatableRead);
        var units=new Dictionary<int,long>{[1]=Convert.ToInt64(Scalar(db,tx,"SELECT coalesce(sum(unit_count),0)::bigint FROM armies WHERE character_id=$1 AND unit_id=1",character),CultureInfo.InvariantCulture)};
        foreach(var table in new[]{"native_training_unit_stock","local_troop_stock"})
        {
            if(Scalar(db,tx,$"SELECT to_regclass('public.{table}') IS NOT NULL") is not true)continue;
            using var cmd=Cmd(db,tx,$"SELECT unit_id,unit_count FROM public.{table} WHERE character_id=$1 AND unit_count>0",character);
            using var r=cmd.ExecuteReader();
            while(r.Read())units[r.GetInt32(0)]=units.GetValueOrDefault(r.GetInt32(0))+r.GetInt64(1);
        }
        tx.Commit();
        return units.OrderBy(p=>p.Key).Select(p=>(p.Key,p.Value)).ToArray();
    }

    internal static (TrainingJob[] Jobs,long Cursor,TrainingUnitStock[] Stocks) Snapshot(NpgsqlConnection db,NpgsqlTransaction tx,long account,long character)
    {
        var jobs=new List<TrainingJob>();
        using(var cmd=Cmd(db,tx,$"SELECT {Columns} FROM public.local_troop_training_jobs WHERE account_id=$1 AND character_id=$2 AND state IN ('queued','ready') ORDER BY id",account,character))
        using(var r=cmd.ExecuteReader())while(r.Read())jobs.Add(Job(r));
        var cursor=(long)Scalar(db,tx,"SELECT coalesce(max(id),0) FROM public.local_troop_training_outbox WHERE account_id=$1 AND character_id=$2",account,character)!;
        var stocks=new List<TrainingUnitStock>();
        using(var cmd=Cmd(db,tx,"SELECT unit_id,unit_count FROM public.local_troop_stock WHERE character_id=$1 AND unit_count>0 ORDER BY unit_id",character))
        using(var r=cmd.ExecuteReader())while(r.Read())stocks.Add(new(r.GetInt32(0),r.GetInt64(1)));
        return(jobs.ToArray(),cursor,stocks.ToArray());
    }
}
