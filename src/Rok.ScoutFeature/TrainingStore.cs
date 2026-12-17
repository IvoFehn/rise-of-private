using Npgsql;
using System.Data;
using System.Text.Json;
using System.Security.Cryptography;

namespace Rok.TrainingV105;

// The accepted base rule remains the original V86 schema-zero Barracks/Infantry
// path. Stable cavalry is an opt-in, separately source-pinned rule.
[method: System.Text.Json.Serialization.JsonConstructor]
public sealed record TrainingRule(string Revision,long Food,long Wood,long Seconds,int Capacity,
    int UnitId=1,int BuildingType=9,int BuildingLevel=1,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] NativeTrainingBuildingLimit? BuildingLimit=null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? BaseRevision=null)
{
    public TrainingRule(string revision,long food,long wood,long seconds,int capacity,int unitId,int buildingType,int buildingLevel)
        :this(revision,food,wood,seconds,capacity,unitId,buildingType,buildingLevel,null,null) { }
    public void Deconstruct(out string revision,out long food,out long wood,out long seconds,out int capacity,out int unitId,out int buildingType,out int buildingLevel)
    { revision=Revision;food=Food;wood=Wood;seconds=Seconds;capacity=Capacity;unitId=UnitId;buildingType=BuildingType;buildingLevel=BuildingLevel; }
    public static TrainingRule Load(string globalPath,string witnessPath)
    {
        using var witness=JsonDocument.Parse(File.ReadAllText(witnessPath));
        var w=witness.RootElement;
        if(!w.GetProperty("verified").GetBoolean() || !w.GetProperty("originalNativeUiCostAccepted").GetBoolean())
            throw new InvalidDataException("Original native training cost gate required.");
        foreach(var pin in w.GetProperty("sources").EnumerateArray())
            if(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(pin.GetProperty("path").GetString()!))).ToLowerInvariant()!=pin.GetProperty("sha256").GetString())
                throw new InvalidDataException("Original training witness drift.");
        using var doc=JsonDocument.Parse(File.ReadAllText(globalPath));
        if(doc.RootElement.GetProperty("clientBuild").GetString()!="1.1.12.20")throw new InvalidDataException("Exact training client build required.");
        var r=doc.RootElement.GetProperty("nativeTrainingV87");
        var rule=new TrainingRule(doc.RootElement.GetProperty("revision").GetString()!,r.GetProperty("foodPerUnit").GetInt64(),r.GetProperty("woodPerUnit").GetInt64(),r.GetProperty("secondsPerUnit").GetInt64(),r.GetProperty("capacity").GetInt32());
        if(rule.Food!=w.GetProperty("foodPerUnit").GetInt64() || rule.Wood!=w.GetProperty("woodPerUnit").GetInt64() || rule.Seconds!=w.GetProperty("secondsPerUnit").GetInt64() || rule.Capacity!=w.GetProperty("capacity").GetInt32())
            throw new InvalidDataException("Changed training display requires a separately accepted native update path.");
        return rule;
    }

    public static TrainingRule LoadCavalry(string globalPath,string cataloguePath,string manifestPath)
    {
        using var global=JsonDocument.Parse(File.ReadAllBytes(globalPath));
        if(global.RootElement.GetProperty("clientBuild").GetString()!="1.1.12.20")
            throw new InvalidDataException("Exact training client build required.");
        var settings=global.RootElement.GetProperty("nativeTrainingCavalryT1");
        var rule=new TrainingRule(settings.GetProperty("revision").GetString()!,
            settings.GetProperty("foodPerUnit").GetInt64(),settings.GetProperty("woodPerUnit").GetInt64(),
            settings.GetProperty("secondsPerUnit").GetInt64(),settings.GetProperty("capacity").GetInt32(),
            settings.GetProperty("unitId").GetInt32(),settings.GetProperty("buildingType").GetInt32(),
            settings.GetProperty("buildingLevel").GetInt32());
        using var catalog=JsonDocument.Parse(File.ReadAllBytes(cataloguePath));
        if(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(cataloguePath))).ToLowerInvariant()!="786e1ccd4e07cdadf5443b1b37d995556ae6fe65448b857867686d28bbd3972b")
            throw new InvalidDataException("Exact original training catalogue required.");
        using var manifest=JsonDocument.Parse(File.ReadAllBytes(manifestPath));
        if(manifest.RootElement.GetProperty("clientVersion").GetString()!="1.1.12.20" ||
           manifest.RootElement.GetProperty("sourceExcelSha256").GetString()!="4a2976ebbb6e5329ba82bb9aeb019f7265185d516fcf04f35032125d7028ae59")
            throw new InvalidDataException("Exact original training catalogue required.");
        var training=catalog.RootElement.GetProperty("tables").EnumerateArray().Single(t=>t.GetProperty("name").GetString()=="training_Training");
        var columns=training.GetProperty("columns").EnumerateArray().Select((c,i)=>(Name:c.GetProperty("name").GetString()!,Index:i)).ToDictionary(x=>x.Name,x=>x.Index,StringComparer.Ordinal);
        var row=training.GetProperty("rows").EnumerateArray().Single(r=>r[columns["Id"]].GetInt64()==2 && r[columns["Schema"]].GetInt64()==0);
        bool original(long value,string name)=>row[columns[name]].GetInt64()==value;
        if(rule.UnitId!=2 || rule.BuildingType!=10 || rule.BuildingLevel!=1 || rule.Food!=60 || rule.Wood!=40 || rule.Seconds!=15 || rule.Capacity!=20 ||
           !original(rule.UnitId,"Id") || !original(rule.BuildingType,"BuildingType") || !original(rule.BuildingLevel,"BuildingLevel") ||
           !original(rule.Food,"Food") || !original(rule.Wood,"Wood") || row[columns["Time"]].GetDouble()!=rule.Seconds ||
           row[columns["TechLevel"]].GetInt64()!=0 || row[columns["Power"]].GetInt64()!=1)
            throw new InvalidDataException("Stable cavalry rule differs from the pinned original row.");
        var limit=catalog.RootElement.GetProperty("tables").EnumerateArray().Single(t=>t.GetProperty("name").GetString()=="trainingbuilding_Training");
        var limitColumns=limit.GetProperty("columns").EnumerateArray().Select((c,i)=>(Name:c.GetProperty("name").GetString()!,Index:i)).ToDictionary(x=>x.Name,x=>x.Index,StringComparer.Ordinal);
        var limitRow=limit.GetProperty("rows").EnumerateArray().Single(r=>r[limitColumns["Type"]].GetInt64()==10 && r[limitColumns["Level"]].GetInt64()==1 && r[limitColumns["Schema"]].GetInt64()==0);
        if(limitRow[limitColumns["TrainType"]].GetInt64()!=2 || limitRow[limitColumns["TrainLimit"]].GetInt32()!=rule.Capacity)
            throw new InvalidDataException("Stable cavalry capacity differs from the pinned original row.");
        return rule;
    }
}

public sealed record TrainingJob(long Id,long Account,long Character,string Building,int Unit,long Count,long Start,long Due,long Total,string State,string RuleRevision,string RuleJson);
public sealed record TrainingResult(bool Success,string Reason,TrainingJob? Job,bool Replayed=false);
public sealed record TrainingUnitStock(int Unit,long Count);
public sealed record TrainingSnapshot(long Cursor,TrainingJob[] Jobs,long Food,long Wood,long Stock,TrainingUnitStock[] UnitStocks,long? Stone=null,long? Gold=null,
    IReadOnlyDictionary<int,long>? Wounded=null)
{
    public long Character {get;init;} // local-item-use-v2: TrainingAdd/TrainingTimes of ApiTrainingStatusNtf
}

public sealed class TrainingStore : IDisposable
{
    private readonly NpgsqlDataSource _data;
    private readonly TrainingRule _rules;
    private readonly IReadOnlyDictionary<int,TrainingRule> _additionalRules;
    private readonly TimeProvider _clock;
    private readonly NativeTrainingBuildingLimits? _buildingLimits;
    private readonly NativeTrainingCountMigrationAdmission? _countAdmission;
    private readonly Action<NpgsqlConnection,NpgsqlTransaction,TrainingJob>? _beforeBeginCommit;
    private readonly Action<NpgsqlConnection,NpgsqlTransaction,long,long,long> _claimObserver;
    private LocalTroopTraining? _local;
    public bool LocalTroops=>_local is not null;
    public bool LocalPromotion=>_local?.Rules.Promotion is true;
    // Own rule local-hospital-v1: wounded counts (Unit.BadHurt) and their event
    // cursor, read in the snapshot transaction. Null keeps the previous snapshot.
    public Func<NpgsqlConnection,NpgsqlTransaction,long,(IReadOnlyDictionary<int,long> Wounded,long Cursor)>? HospitalView {get;set;}
    // Own rule local-troops-*: additive tables, enabled once at startup.
    public void EnableLocalTroops(LocalTroopRules rules,Action<NpgsqlConnection,NpgsqlTransaction,long,long> powerObserver)
    {
        if(_local is not null)throw new InvalidOperationException("Local troops already enabled.");
        using(var db=_data.OpenConnection())using(var tx=db.BeginTransaction()){LocalTroopTraining.Install(db,tx);tx.Commit();}
        _local=new(rules,powerObserver??throw new ArgumentNullException(nameof(powerObserver)));
    }
    public TrainingStore(string connection,TrainingRule rules,Action<NpgsqlConnection,NpgsqlTransaction,long,long,long> claimObserver,TimeProvider? clock=null)
        :this(connection,rules,(TrainingRule?)null,claimObserver,clock){}
    public TrainingStore(string connection,TrainingRule rules,TrainingRule? cavalryRules,Action<NpgsqlConnection,NpgsqlTransaction,long,long,long> claimObserver,TimeProvider? clock=null)
        :this(connection,rules,cavalryRules is null?Array.Empty<TrainingRule>():new[]{cavalryRules},claimObserver,clock){}
    public TrainingStore(string connection,TrainingRule rules,IReadOnlyList<TrainingRule> additionalRules,Action<NpgsqlConnection,NpgsqlTransaction,long,long,long> claimObserver,TimeProvider? clock=null)
        :this(connection,rules,additionalRules,null,claimObserver,clock){}
    // Preserve the original CLR signature for existing compiled callers as well
    // as source overloads. Explicit seven-argument calls select this forwarding
    // overload; omitted optional arguments/named countAdmission use the new one.
    public TrainingStore(string connection,TrainingRule rules,IReadOnlyList<TrainingRule> additionalRules,NativeTrainingBuildingLimits? buildingLimits,Action<NpgsqlConnection,NpgsqlTransaction,long,long,long> claimObserver,TimeProvider? clock,Action<NpgsqlConnection,NpgsqlTransaction,TrainingJob>? beforeBeginCommit)
        :this(connection,rules,additionalRules,buildingLimits,claimObserver,clock,beforeBeginCommit,null){}
    public TrainingStore(string connection,TrainingRule rules,IReadOnlyList<TrainingRule> additionalRules,NativeTrainingBuildingLimits? buildingLimits,Action<NpgsqlConnection,NpgsqlTransaction,long,long,long> claimObserver,TimeProvider? clock=null,Action<NpgsqlConnection,NpgsqlTransaction,TrainingJob>? beforeBeginCommit=null,NativeTrainingCountMigrationAdmission? countAdmission=null)
    {
        var config=new NpgsqlConnectionStringBuilder(connection);
        if(config.Host!="127.0.0.1" || config.Port!=15432 || string.IsNullOrEmpty(config.Password) ||
           !System.Text.RegularExpressions.Regex.IsMatch(config.Database??"","^rok_dgwt_[a-f0-9]{32}$"))throw new ArgumentException("Owned authenticated loopback PostgreSQL required.");
        if(rules.Food!=50 || rules.Wood!=50 || rules.Seconds!=15 || rules.Capacity!=20 || string.IsNullOrWhiteSpace(rules.Revision))throw new ArgumentException("Only original native V86 rule case is currently accepted.");
        if(rules.UnitId!=1 || rules.BuildingType!=9 || rules.BuildingLevel!=1)throw new ArgumentException("Original barracks infantry base case changed.");
        foreach(var extra in additionalRules)
            if(extra.UnitId is not (2 or 3 or 4) || extra.BuildingType!=extra.UnitId+8 || extra.BuildingLevel!=1 ||
               extra.Food!=(extra.UnitId==3?40:60) || extra.Wood!=(extra.UnitId==2?40:60) || extra.Seconds!=15 ||
               extra.Capacity!=20 || string.IsNullOrWhiteSpace(extra.Revision) || extra.Revision==rules.Revision)
                throw new ArgumentException("Only separately revisioned original schema-zero T1 training rows may be added.");
        _additionalRules=additionalRules.ToDictionary(r=>r.UnitId);
        _claimObserver=claimObserver??throw new ArgumentNullException(nameof(claimObserver));
        _buildingLimits=buildingLimits;_beforeBeginCommit=beforeBeginCommit;_countAdmission=countAdmission;
        _rules=rules;_clock=clock??TimeProvider.System;_data=NpgsqlDataSource.Create(connection);
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();
        var newStock=Scalar(db,tx,"SELECT to_regclass('public.native_training_unit_stock') IS NULL") is true;
        Exec(db,tx,"""
            CREATE TABLE IF NOT EXISTS public.native_training_v87_jobs(
              id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
              account_id bigint NOT NULL REFERENCES accounts(id),
              character_id bigint NOT NULL REFERENCES characters(id),
              building_id text NOT NULL,unit_id integer NOT NULL CHECK(unit_id IN (1,2,3)),
              unit_count bigint NOT NULL CHECK(unit_count BETWEEN 1 AND 20),
              start_ms bigint NOT NULL,due_ms bigint NOT NULL,total_ms bigint NOT NULL CHECK(total_ms>0),
              state text NOT NULL CHECK(state IN ('queued','ready','claimed')),
              rule_revision text NOT NULL,rule_json jsonb NOT NULL,
              claimed_ms bigint NULL,CHECK(due_ms=start_ms+total_ms),
              CHECK((state='claimed')=(claimed_ms IS NOT NULL)));
            CREATE UNIQUE INDEX IF NOT EXISTS native_training_v87_active_building
              ON public.native_training_v87_jobs(character_id,building_id) WHERE state IN ('queued','ready');
            CREATE TABLE IF NOT EXISTS public.native_training_v87_outbox(
              id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
              job_id bigint NOT NULL REFERENCES public.native_training_v87_jobs(id),
              account_id bigint NOT NULL,character_id bigint NOT NULL,
              kind text NOT NULL CHECK(kind IN ('begin','ready','claim')),
              created_ms bigint NOT NULL,payload jsonb NOT NULL,UNIQUE(job_id,kind));
            CREATE TABLE IF NOT EXISTS native_training_cavalry_stock(
              character_id bigint PRIMARY KEY REFERENCES characters(id),
              unit_count bigint NOT NULL CHECK(unit_count>=0));
            CREATE TABLE IF NOT EXISTS native_training_unit_stock(
              character_id bigint NOT NULL REFERENCES characters(id),
              unit_id integer NOT NULL CHECK(unit_id IN (2,3)),
              unit_count bigint NOT NULL CHECK(unit_count>=0),
              PRIMARY KEY(character_id,unit_id));
            """);
        if(newStock)
            Exec(db,tx,"INSERT INTO native_training_unit_stock(character_id,unit_id,unit_count) SELECT character_id,2,unit_count FROM native_training_cavalry_stock");
        Exec(db,tx,"ALTER TABLE public.native_training_v87_jobs DROP CONSTRAINT IF EXISTS native_training_v87_jobs_unit_id_check");
        Exec(db,tx,_additionalRules.ContainsKey(4)
            ?"ALTER TABLE public.native_training_v87_jobs ADD CONSTRAINT native_training_v87_jobs_unit_id_check CHECK(unit_id IN (1,2,3,4))"
            :"ALTER TABLE public.native_training_v87_jobs ADD CONSTRAINT native_training_v87_jobs_unit_id_check CHECK(unit_id IN (1,2,3))");
        if(_additionalRules.ContainsKey(4))
        {
            Exec(db,tx,"ALTER TABLE native_training_unit_stock DROP CONSTRAINT IF EXISTS native_training_unit_stock_unit_id_check");
            Exec(db,tx,"ALTER TABLE native_training_unit_stock ADD CONSTRAINT native_training_unit_stock_unit_id_check CHECK(unit_id IN (2,3,4))");
        }
        tx.Commit();
    }
    private long Now=>_clock.GetUtcNow().ToUnixTimeMilliseconds();
    private static NpgsqlCommand Cmd(NpgsqlConnection db,NpgsqlTransaction tx,string sql,params object[] values)
    {var cmd=new NpgsqlCommand(sql,db,tx);foreach(var value in values)cmd.Parameters.Add(new NpgsqlParameter{Value=value});return cmd;}
    private static int Exec(NpgsqlConnection db,NpgsqlTransaction tx,string sql,params object[] values)
    {using var c=Cmd(db,tx,sql,values);return c.ExecuteNonQuery();}
    private static object? Scalar(NpgsqlConnection db,NpgsqlTransaction tx,string sql,params object[] values)
    {using var c=Cmd(db,tx,sql,values);return c.ExecuteScalar();}
    private static void Own(NpgsqlConnection db,NpgsqlTransaction tx,long account,long character)
    {
        // Match the existing game modules' character lock to serialize money,
        // army and training changes across both adapters and connections.
        if(Scalar(db,tx,"SELECT id FROM characters WHERE id=$1 AND account_id=$2 FOR UPDATE",character,account) is not long)
            throw new UnauthorizedAccessException("Character is not owned by this account.");
    }
    private const string Columns="id,account_id,character_id,building_id,unit_id,unit_count,start_ms,due_ms,total_ms,state,rule_revision,rule_json::text";
    private static TrainingJob Job(NpgsqlDataReader r)=>new(r.GetInt64(0),r.GetInt64(1),r.GetInt64(2),r.GetString(3),r.GetInt32(4),r.GetInt64(5),r.GetInt64(6),r.GetInt64(7),r.GetInt64(8),r.GetString(9),r.GetString(10),r.GetString(11));
    private static TrainingJob? Active(NpgsqlConnection db,NpgsqlTransaction tx,long character,string building)
    {using var c=Cmd(db,tx,$"SELECT {Columns} FROM public.native_training_v87_jobs WHERE character_id=$1 AND building_id=$2 AND state IN ('queued','ready')",character,building);using var r=c.ExecuteReader();return r.Read()?Job(r):null;}
    private static long Balance(NpgsqlConnection db,NpgsqlTransaction tx,long character,string kind)
    =>Scalar(db,tx,"SELECT amount FROM resources WHERE character_id=$1 AND kind=$2",character,kind) is long n?n:throw new InvalidDataException("Owned resource row missing.");
    private static void Event(NpgsqlConnection db,NpgsqlTransaction tx,TrainingJob job,string kind,long now)
    =>Exec(db,tx,"INSERT INTO public.native_training_v87_outbox(job_id,account_id,character_id,kind,created_ms,payload) VALUES($1,$2,$3,$4,$5,$6::jsonb)",job.Id,job.Account,job.Character,kind,now,JsonSerializer.Serialize(job));
    public TrainingResult Begin(long account,long character,string building,int unit,long count,bool instant,bool discount)
        =>Reported("ApiTrainingBeginReq",building,unit,count,Begin(account,character,building,unit,null,count,instant,discount));
    // ApiPromoteBeginReq 310: only under the own local troop rules.
    public TrainingResult Promote(long account,long character,string building,int fromUnit,int toUnit,long count,bool instant,bool discount)
        =>Reported("ApiPromoteBeginReq",building,toUnit,count,_local is null?new(false,"unsupported-or-invalid-training",null):Begin(account,character,building,toUnit,fromUnit,count,instant,discount));
    private static TrainingResult Reported(string api,string building,int unit,long count,TrainingResult result)
    {
        if(!result.Success)Rok.Persistence.LocalRejectionLog.Report(api,result.Reason,unit,building:building,extra:"count="+count.ToString(System.Globalization.CultureInfo.InvariantCulture));
        return result;
    }
    private TrainingResult Begin(long account,long character,string building,int unit,int? fromUnit,long count,bool instant,bool discount)
    {
        var rule=unit==1?_rules:_additionalRules.GetValueOrDefault(unit);
        if(string.IsNullOrEmpty(building) || building.Length>128 || count<1)return new(false,"invalid-training",null);
        if(instant || discount)return new(false,"unsupported-or-invalid-training",null);
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();Own(db,tx,account,character);
        // Keep the character -> owned building lock order. Current level/state/
        // reader admission gates NEW jobs, not an already committed intent.
        var ownedBuilding=false;string kind="";int level=0;int? state=null;long? schema=null;
        using(var cmd=Cmd(db,tx,"SELECT kind,level,state,native_schema FROM buildings WHERE character_id=$1 AND id=$2 FOR UPDATE",character,building))
        using(var row=cmd.ExecuteReader())
            if(row.Read())
            {
                ownedBuilding=true;
                kind=row.IsDBNull(0)?"":row.GetString(0);level=row.IsDBNull(1)?0:row.GetInt32(1);
                state=row.IsDBNull(2)?null:row.GetInt32(2);schema=row.IsDBNull(3)?null:row.GetInt64(3);
            }
        if(!ownedBuilding)return new(false,"owned-level1-training-building-required",null);
        if(Active(db,tx,character,building) is { } active)
        {
            if(fromUnit is not null)return new(false,"building-busy",active); // an older job never replays a promotion
            var replay=NativeTrainingBuildingLimits.ReplayPending(active,account,character,building,unit,count);
            tx.Commit();return replay; // No Ready transition, debit, insert or event.
        }
        if(_local is not null)
        {
            // Local rules admit every NEW job; old v87 jobs above keep their frozen path.
            var local=_local.Begin(db,tx,Now,account,character,building,kind,level,state,schema,unit,fromUnit,count);
            if(local.Success)tx.Commit();
            return local;
        }
        if(rule is null)return new(false,"unsupported-or-invalid-training",null);
        // Finite bound applies only to NEW admission; frozen replay above never
        // multiplies the request count or substitutes today's rule for terms.
        var outerCapacity=unit==1 && _buildingLimits is not null?50:rule.Capacity;
        if(count>outerCapacity)return new(false,"training-count-limit",null);
        var admitted=state is { } completedState && schema is { } nativeSchema
            ?NativeTrainingBuildingLimits.Admit(rule,_buildingLimits,kind,level,completedState,nativeSchema):null;
        if(admitted is null)return new(false,"owned-level1-training-building-required",null);
        rule=admitted;
        if(count>rule.Capacity)return new(false,"training-count-limit",null);
        // Only the sealed parent-pin authority may authenticate NEW >20 admission.
        // Read/lock schema and ledger in THIS transaction before any debit. Default
        // constructors stay denied even if the database was migrated. Frozen replay
        // above is independent of current policy and does not invoke this reader.
        if(count>20 && (_countAdmission is null || !_countAdmission.IsAdmitted(db,tx)))
            return new(false,"training-count-migration-required",null);
        if(unit==1 && (Scalar(db,tx,"SELECT count(*) FROM armies WHERE character_id=$1 AND unit_id=1",character) is not long armyCount || armyCount!=1))
            return new(false,"single-owned-unit1-stock-required",null);
        var food=checked(rule.Food*count);var wood=checked(rule.Wood*count);
        if(Balance(db,tx,character,"food")<food || Balance(db,tx,character,"wood")<wood)return new(false,"insufficient-resources",null);
        Exec(db,tx,"UPDATE resources SET amount=amount-$3 WHERE character_id=$1 AND kind=$2",character,"food",food);
        Exec(db,tx,"UPDATE resources SET amount=amount-$3 WHERE character_id=$1 AND kind=$2",character,"wood",wood);
        // Own rule local-research-v1: completed techniques' Training_Speed, if configured.
        var now=Now;var baseTotal=checked(rule.Seconds*count*1000);
        var trainingSpeed=Rok.Persistence.LocalBuffs.Current?.GetBuff(db,tx,character,Rok.Persistence.LocalBuffTypes.TrainingSpeed)??0;
        var total=Rok.Persistence.LocalBuffs.ApplyCeiling(baseTotal,trainingSpeed);TrainingJob job;
        using(var cmd=Cmd(db,tx,$"INSERT INTO public.native_training_v87_jobs(account_id,character_id,building_id,unit_id,unit_count,start_ms,due_ms,total_ms,state,rule_revision,rule_json) VALUES($1,$2,$3,$4,$5,$6,$7,$8,'queued',$9,$10::jsonb) RETURNING {Columns}",account,character,building,unit,count,now,checked(now+total),total,rule.Revision,JsonSerializer.Serialize(rule)))
        using(var r=cmd.ExecuteReader()){if(!r.Read())throw new InvalidDataException("Training insert missing.");job=Job(r);}
        Rok.Persistence.LocalBuffs.Record(db,tx,"training",job.Id,character,Rok.Persistence.LocalBuffTypes.TrainingSpeed,trainingSpeed,baseTotal,total,"ceil-second",now);
        Event(db,tx,job,"begin",now);_beforeBeginCommit?.Invoke(db,tx,job);tx.Commit();return new(true,"started",job);
    }
    private static TrainingJob Ready(NpgsqlConnection db,NpgsqlTransaction tx,TrainingJob job,long now)
    {
        if(job.State!="queued" || now<job.Due)return job;
        Exec(db,tx,"UPDATE public.native_training_v87_jobs SET state='ready' WHERE id=$1 AND state='queued'",job.Id);
        job=job with{State="ready"};Event(db,tx,job,"ready",now);return job;
    }
    public int AdvanceDue(CancellationToken cancellation=default)
    {
        var now=Now;var due=new List<(long Account,long Character,string Building)>();
        using(var db=_data.OpenConnection())using(var tx=db.BeginTransaction(IsolationLevel.RepeatableRead))
        using(var cmd=Cmd(db,tx,"SELECT account_id,character_id,building_id FROM public.native_training_v87_jobs WHERE state='queued' AND due_ms<=$1 ORDER BY character_id,id LIMIT 100",now))
        using(var r=cmd.ExecuteReader()){while(r.Read())due.Add((r.GetInt64(0),r.GetInt64(1),r.GetString(2)));}
        var completed=0;
        foreach(var item in due)
        {
            cancellation.ThrowIfCancellationRequested();using var db=_data.OpenConnection();using var tx=db.BeginTransaction();Own(db,tx,item.Account,item.Character);
            if(Active(db,tx,item.Character,item.Building) is {State:"queued"} job && now>=job.Due){Ready(db,tx,job,now);completed++;}
            tx.Commit();
        }
        if(_local is null)return completed;
        List<(long Account,long Character,string Building)> localDue;
        using(var db=_data.OpenConnection())using(var tx=db.BeginTransaction(IsolationLevel.RepeatableRead))localDue=LocalTroopTraining.Due(db,tx,now);
        foreach(var item in localDue)
        {
            cancellation.ThrowIfCancellationRequested();using var db=_data.OpenConnection();using var tx=db.BeginTransaction();Own(db,tx,item.Account,item.Character);
            if(LocalTroopTraining.Active(db,tx,item.Character,item.Building) is {State:"queued"} job && now>=job.Due){LocalTroopTraining.Ready(db,tx,job,now);completed++;}
            tx.Commit();
        }
        return completed;
    }
    // Null when the building has no active local job: the caller keeps the
    // original v87 cancellation path for older jobs.
    public TrainingResult? CancelLocal(long account,long character,string building)
    {
        if(_local is null || string.IsNullOrEmpty(building) || building.Length>128)return null;
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();Own(db,tx,account,character);
        if(Scalar(db,tx,"SELECT id FROM buildings WHERE character_id=$1 AND id=$2 FOR UPDATE",character,building) is not string)return null;
        if(LocalTroopTraining.Active(db,tx,character,building) is not { } job)return null;
        var result=_local.Cancel(db,tx,job,Now);
        if(result.Success)tx.Commit();
        return result;
    }
    public TrainingResult Claim(long account,long character,string building)
    {
        if(string.IsNullOrEmpty(building) || building.Length>128)return new(false,"invalid-building",null);
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();Own(db,tx,account,character);
        var now=Now;var job=Active(db,tx,character,building);
        if(job is null && _local is not null)
        {
            if(LocalTroopTraining.Active(db,tx,character,building) is { } local)
            {
                var claimed=_local.Claim(db,tx,local,now);
                if(claimed.Success)tx.Commit();
                return claimed;
            }
            if(LocalTroopTraining.LastClaimed(db,tx,character,building,out var localFinished) is { } replayed)
            {
                long? oldClaim;
                using(var cmd=Cmd(db,tx,"SELECT max(claimed_ms) FROM public.native_training_v87_jobs WHERE character_id=$1 AND building_id=$2 AND state='claimed'",character,building))
                    oldClaim=cmd.ExecuteScalar() is long value?value:null;
                if(oldClaim is null || oldClaim<=localFinished)return new(true,"claim-replayed",replayed,true);
            }
        }
        if(job is null)
        {
            using var cmd=Cmd(db,tx,$"SELECT {Columns} FROM public.native_training_v87_jobs WHERE character_id=$1 AND building_id=$2 AND state='claimed' ORDER BY id DESC LIMIT 1",character,building);
            using var r=cmd.ExecuteReader();if(!r.Read())return new(false,"no-training",null);job=Job(r);return new(true,"claim-replayed",job,true);
        }
        job=Ready(db,tx,job,now);if(job.State!="ready")return new(false,"training-not-ready",job);
        if(job.Unit==1)
        {
            if(Exec(db,tx,"UPDATE armies SET unit_count=unit_count+$2 WHERE character_id=$1 AND unit_id=1",character,job.Count)!=1)throw new InvalidDataException("Infantry stock target changed.");
        }
        else if(_additionalRules.ContainsKey(job.Unit))
            Exec(db,tx,"INSERT INTO native_training_unit_stock(character_id,unit_id,unit_count) VALUES($1,$2,$3) ON CONFLICT(character_id,unit_id) DO UPDATE SET unit_count=native_training_unit_stock.unit_count+EXCLUDED.unit_count",character,job.Unit,job.Count);
        else throw new InvalidDataException("Admitted training unit disappeared.");
        if(Exec(db,tx,"UPDATE public.native_training_v87_jobs SET state='claimed',claimed_ms=$2 WHERE id=$1 AND state='ready'",job.Id,now)!=1)throw new InvalidDataException("Training claim conflict.");
        job=job with{State="claimed"};Event(db,tx,job,"claim",now);_claimObserver(db,tx,account,character,job.Id);tx.Commit();return new(true,"claimed",job);
    }
    public TrainingSnapshot Snapshot(long account,long character)
    {
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction(IsolationLevel.RepeatableRead);
        if(Scalar(db,tx,"SELECT EXISTS(SELECT 1 FROM characters WHERE id=$1 AND account_id=$2)",character,account) is not true)throw new UnauthorizedAccessException("Snapshot owner mismatch.");
        var jobs=new List<TrainingJob>();using(var cmd=Cmd(db,tx,$"SELECT {Columns} FROM public.native_training_v87_jobs WHERE account_id=$1 AND character_id=$2 AND state IN ('queued','ready') ORDER BY id",account,character))
        using(var r=cmd.ExecuteReader()){while(r.Read())jobs.Add(Job(r));}
        var cursor=(long)Scalar(db,tx,"SELECT coalesce(max(id),0) FROM public.native_training_v87_outbox WHERE account_id=$1 AND character_id=$2",account,character)!;
        var stock=(long)Scalar(db,tx,"SELECT coalesce(sum(unit_count),0)::bigint FROM armies WHERE character_id=$1 AND unit_id=1",character)!;
        var units=new List<TrainingUnitStock>{new(1,stock)};
        using(var command=Cmd(db,tx,"SELECT unit_id,unit_count FROM native_training_unit_stock WHERE character_id=$1 AND unit_count>0 ORDER BY unit_id",character))
        using(var reader=command.ExecuteReader())while(reader.Read())units.Add(new(reader.GetInt32(0),reader.GetInt64(1)));
        if(_local is not null)
        {
            // Both outbox ids only grow, so their sum is a monotonic delivery cursor.
            var local=LocalTroopTraining.Snapshot(db,tx,account,character);
            jobs.AddRange(local.Jobs);units.AddRange(local.Stocks);cursor=checked(cursor+local.Cursor);
            var hospital=HospitalView?.Invoke(db,tx,character);
            if(hospital is { } wounded)cursor=checked(cursor+wounded.Cursor);
            var full=new TrainingSnapshot(cursor,jobs.ToArray(),Balance(db,tx,character,"food"),Balance(db,tx,character,"wood"),stock,units.ToArray(),
                Balance(db,tx,character,"stone"),Balance(db,tx,character,"gold"),hospital?.Wounded){Character=character};
            tx.Commit();return full;
        }
        var result=new TrainingSnapshot(cursor,jobs.ToArray(),Balance(db,tx,character,"food"),Balance(db,tx,character,"wood"),stock,units.ToArray()){Character=character};tx.Commit();return result;
    }
    public void Dispose()=>_data.Dispose();
}
