using System.Globalization;
using System.Text.Json;
using Npgsql;
using Rok.Inventory;

namespace Rok.CityUpgradeV286;

// local-speedup-v1 (own rules, docs/local-rules/speedups.md):
// - speedup items on running new constructions, trainings and researches
//   (city upgrades keep the original item path in CityUpgradeStore.Speedups);
// - gem completion ("SCHNELLER"/gold button) of running city upgrades, new
//   constructions, trainings and researches, priced with the client formula
//   CalcAutoBuyPrice(SPEEDUP, COMMON, remaining seconds rounded up);
// - cancel of a running upgrade/new construction with a configured refund.
// Deadlines of construction/training/research jobs are moved by shifting start
// and due together, so every captured duration and existing check stays valid;
// the regular simulations then complete due jobs. City upgrades store the gem
// reduction (NativeBuildingSpeedups.LocalCityReduction) and complete inline.
public sealed partial class CityUpgradeStore
{
    public const string LocalSpeedupItemKind="local-speedup-item-r1";
    public const string LocalSpeedupAuditKind="local_speedup_v1";
    internal static void EnsureLocalSpeedupTables(NpgsqlConnection db,NpgsqlTransaction tx)=>Exec(db,tx,"""
        CREATE TABLE IF NOT EXISTS local_speedup_v1_events(
         id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,character_id bigint NOT NULL REFERENCES characters(id),
         operation_key text NOT NULL,target text NOT NULL CHECK(target IN ('city','construction','training','research')),
         action text NOT NULL CHECK(action IN ('items','gems','cancel')),job_id bigint NOT NULL,terms jsonb NOT NULL,
         item_operation_key text,created_ms bigint NOT NULL,UNIQUE(character_id,operation_key),UNIQUE(character_id,item_operation_key));
        """);
    private static bool TableExists(NpgsqlConnection db,NpgsqlTransaction tx,string table)=>Scalar(db,tx,"SELECT to_regclass($1) IS NOT NULL","public."+table) is true;

    // One running job of a target, locked FOR UPDATE.
    // Table: set for a local-troops-v1 job (local_troop_training_jobs, integration wave2).
    // Help: local-alliance-v1 reduction of a construction; Due is then the helped (effective) deadline.
    private sealed record LocalRunning(string Target,long Id,string Ref,long Start,long Due,int Type,int X,int Y,int Level,string Terms,string? Table=null,long Help=0);
    private const string LocalTroopJobs="local_troop_training_jobs";
    // Integration wave2: a queued local-troops-v1 job (T1-T5 training or promotion) of the barracks-type building.
    private static LocalRunning? FindLocalTraining(NpgsqlConnection db,NpgsqlTransaction tx,long character,string id)
    {
        if(!TableExists(db,tx,LocalTroopJobs))return null;
        using var c=Cmd(db,tx,"SELECT id,start_ms,due_ms,unit_id FROM local_troop_training_jobs WHERE character_id=$1 AND building_id=$2 AND state='queued' FOR UPDATE",character,id);
        using var r=c.ExecuteReader();
        if(!r.Read())return null;
        var job=new LocalRunning("training",r.GetInt64(0),id,r.GetInt64(1),r.GetInt64(2),r.GetInt32(3),0,0,0,"{}",LocalTroopJobs);
        if(r.Read())throw new InvalidDataException("Ambiguous running local training job");
        return job;
    }
    private static LocalRunning? FindRunning(NpgsqlConnection db,NpgsqlTransaction tx,long character,string target,string id)
    {
        var found=FindOriginalRunning(db,tx,character,target,id);
        return found is null && target=="training"?FindLocalTraining(db,tx,character,id):found;
    }
    private static LocalRunning? FindOriginalRunning(NpgsqlConnection db,NpgsqlTransaction tx,long character,string target,string id)
    {
        (string Sql,Func<NpgsqlDataReader,LocalRunning> Read)? query=target switch
        {
            "construction"=>("SELECT id,start_ms,due_ms,type,x,y,terms::text FROM native_construction_v231_jobs WHERE character_id=$1 AND building_id=$2 AND state='building' FOR UPDATE",
                r=>new(target,r.GetInt64(0),id,r.GetInt64(1),r.GetInt64(2),r.GetInt32(3),r.GetInt32(4),r.GetInt32(5),0,r.GetString(6))),
            "training"=>("SELECT id,start_ms,due_ms,unit_id FROM native_training_v87_jobs WHERE character_id=$1 AND building_id=$2 AND state='queued' FOR UPDATE",
                r=>new(target,r.GetInt64(0),id,r.GetInt64(1),r.GetInt64(2),r.GetInt32(3),0,0,0,"{}")),
            "research"=>("SELECT id,started_ms,due_ms,type,to_level FROM technique_researches WHERE character_id=$1 AND technique_id=$2 AND completed_ms IS NULL FOR UPDATE",
                r=>new(target,r.GetInt64(0),id,r.GetInt64(1),r.GetInt64(2),r.GetInt32(3),0,0,r.GetInt32(4),"{}")),
            _=>null
        };
        var table=target switch{"construction"=>"native_construction_v231_jobs","training"=>"native_training_v87_jobs","research"=>"technique_researches",_=>""};
        if(query is null || !TableExists(db,tx,table))return null;
        LocalRunning job;
        using(var c=Cmd(db,tx,query.Value.Sql,character,id))using(var r=c.ExecuteReader())
        {
            if(!r.Read())return null;job=query.Value.Read(r);
            if(r.Read())throw new InvalidDataException("Ambiguous running "+target+" job");
        }
        // Integration wave2: alliance helps keep due_ms and shorten build_end_ms (local-alliance-v1).
        if(target=="construction" && Rok.Persistence.LocalHelpEffects.Reduction(db,tx,Rok.Persistence.LocalHelpEffects.Construction,job.Id) is var help && help>0)
            job=job with{Due=checked(job.Due-help),Help=help};
        return job;
    }
    // Moves start and due back by (Due - after); every captured duration stays.
    private static void Shift(NpgsqlConnection db,NpgsqlTransaction tx,long character,LocalRunning job,long after)
    {
        var by=checked(job.Due-after);
        if(by<=0 || job.Start<by)throw new InvalidDataException("Invalid local deadline shift");
        switch(job.Target)
        {
            case "construction":
                if(Exec(db,tx,"UPDATE native_construction_v231_jobs SET start_ms=start_ms-$3,due_ms=due_ms-$3 WHERE id=$1 AND character_id=$2 AND state='building' AND due_ms=$4",job.Id,character,by,checked(job.Due+job.Help))!=1 ||
                   Exec(db,tx,"UPDATE buildings SET build_end_ms=$3 WHERE character_id=$1 AND id=$2 AND level=0 AND state=3 AND build_end_ms=$4",character,job.Ref,after,job.Due)!=1)
                    throw new InvalidDataException("Exact running construction changed");
                break;
            case "training" when job.Table==LocalTroopJobs:
                // due_ms=start_ms+total_ms stays; the training tick marks the job ready when due.
                if(Exec(db,tx,"UPDATE local_troop_training_jobs SET start_ms=start_ms-$3,due_ms=due_ms-$3 WHERE id=$1 AND character_id=$2 AND state='queued' AND due_ms=$4",job.Id,character,by,job.Due)!=1)
                    throw new InvalidDataException("Exact running local training changed");
                break;
            case "training":
                if(Exec(db,tx,"UPDATE native_training_v87_jobs SET start_ms=start_ms-$3,due_ms=due_ms-$3 WHERE id=$1 AND character_id=$2 AND state='queued' AND due_ms=$4",job.Id,character,by,job.Due)!=1)
                    throw new InvalidDataException("Exact running training changed");
                break;
            case "research":
                if(Exec(db,tx,"UPDATE technique_researches SET started_ms=started_ms-$3,due_ms=due_ms-$3 WHERE id=$1 AND character_id=$2 AND completed_ms IS NULL AND due_ms=$4",job.Id,character,by,job.Due)!=1 ||
                   Exec(db,tx,"UPDATE durable_jobs SET due_ms=$3 WHERE character_id=$1 AND kind='technique_upgrade' AND completed_ms IS NULL AND payload->>'researchId'=$2 AND due_ms=$4",character,job.Id.ToString(CultureInfo.InvariantCulture),after,job.Due)!=1)
                    throw new InvalidDataException("Exact running research changed");
                break;
            default:throw new InvalidDataException("Unknown local speedup target");
        }
    }
    private static int ItemTarget(string target)=>target switch
    {"construction"=>LocalSpeedupItems.Building,"training"=>LocalSpeedupItems.Training,"research"=>LocalSpeedupItems.Technique,_=>throw new InvalidDataException("Unknown item target")};
    private static bool Admits(LocalSpeedupPolicy p,string target,bool items)=>target switch
    {
        "construction" or "city"=>items?p.BuildingItems:p.SeckillRunning,
        "training"=>items?p.TrainingItems:p.SeckillTraining,
        "research"=>items?p.ResearchItems:p.SeckillResearch,
        _=>false
    };
    private static void Audit(NpgsqlConnection db,NpgsqlTransaction tx,long character,string detail,long now)
        =>Exec(db,tx,"INSERT INTO actions(character_id,kind,detail,created_at) VALUES($1,$2,$3,$4)",character,LocalSpeedupAuditKind,detail,DateTimeOffset.FromUnixTimeMilliseconds(now));
    private static void Key(string key)
    {if(!System.Text.RegularExpressions.Regex.IsMatch(key,"^[a-f0-9]{32}$"))throw new ArgumentException("Unique received-command key required");}
    // Remaining seconds, rounded up (own rule), priced with CalcAutoBuyPrice(2,1,s).
    public static long RemainingGems(long remainingMs)
        =>remainingMs<=0?0:(LocalSpeedupRuntime.Pricing??throw new InvalidOperationException("Speedup pricing absent"))
            .Price(LocalSeckillPricing.TypeSpeedup,LocalSeckillPricing.SubTypeSpeedupCommon,checked((remainingMs+999)/1000));

    // Building API target: a running city upgrade or a running new construction.
    public string? BuildingTarget(long account,long character,string building)
    {
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();Own(db,tx,account,character);
        var target=Scalar(db,tx,"SELECT EXISTS(SELECT 1 FROM native_city_upgrade_v286_jobs WHERE character_id=$1 AND building_id=$2 AND state='upgrading')",character,building) is true?"city":
            FindRunning(db,tx,character,"construction",building) is not null?"construction":null;
        tx.Commit();return target;
    }

    public LocalSpeedupResult LocalItemSpeedup(long account,long character,string target,string id,string key,(int Id,long Count)[] items,Action? beforeCommit=null)
    {
        var policy=LocalSpeedupPolicy.Current;var effects=LocalSpeedupRuntime.Items;
        if(policy is null || effects is null || _speedups is null || !Admits(policy,target,true) || target=="city")return new(false,"local-speedup-not-admitted");
        Key(key);
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();
        Own(db,tx,account,character);EnsureLocalSpeedupTables(db,tx);
        var inventory=_speedups.Inventory.Verify(db,tx,account,character);
        var job=FindRunning(db,tx,character,target,id);
        if(job is null)return new(false,"no-owned-running-job");
        long reduction;
        try{reduction=effects.ReductionMs(ItemTarget(target),items);}
        catch(Exception e) when(e is InvalidDataException or OverflowException){return new(false,"unadmitted-speedup-items");}
        var now=Now;
        if(now>=job.Due)return new(false,"job-already-due");
        if(reduction>job.Due-now && !policy.ItemOverflowForfeit)return new(false,"excess-time-compensation-unverified");
        var changes=new List<NativeItemCountChange>();var uses=new List<LocalSpeedupItemUse>();
        foreach(var item in items.OrderBy(i=>i.Id))
        {
            var count=Scalar(db,tx,"SELECT item_count FROM native_item_state WHERE character_id=$1 AND item_id=$2 AND expire_raw IS NULL",character,item.Id) as long?;
            if(count is null || count<item.Count)return new(false,"insufficient-items-or-unknown-expiry");
            changes.Add(new(item.Id,count.Value,checked(count.Value-item.Count)));
            uses.Add(new(item.Id,item.Count,effects.Items[item.Id].Seconds));
        }
        var after=Math.Max(checked(job.Due-reduction),now);
        var terms=new LocalSpeedupTerms(LocalSpeedupPolicy.Revision,target,"items",job.Id,uses.ToArray(),reduction,job.Due-after,0,job.Due,after,now,null);
        var termsJson=NativeItemContinuationStore.Canonical(JsonSerializer.SerializeToElement(terms));
        var itemKey="lsp:"+key;
        var request=_speedups.Inventory.Command(account,character,itemKey,inventory.Revision,now,LocalSpeedupItemKind,changes.ToArray(),JsonSerializer.SerializeToElement(terms));
        var result=_speedups.Inventory.Write(db,tx,request,()=>
        {
            Shift(db,tx,character,job,after);
            Exec(db,tx,"INSERT INTO local_speedup_v1_events(character_id,operation_key,target,action,job_id,terms,item_operation_key,created_ms) VALUES($1,$2,$3,'items',$4,$5::jsonb,$6,$7)",
                character,key,target,job.Id,termsJson,itemKey,now);
            Audit(db,tx,character,termsJson,now);
        });
        beforeCommit?.Invoke();tx.Commit();
        return new(true,"local-items-applied",target,job.Id,after,0,result.ItemEventId,after<=now);
    }

    public LocalSpeedupResult LocalGemComplete(long account,long character,string target,string id,string key,Action? beforeCommit=null)
    {
        var policy=LocalSpeedupPolicy.Current;
        if(policy is null || LocalSpeedupRuntime.Pricing is null || !Admits(policy,target,false))return new(false,"local-seckill-not-admitted");
        Key(key);
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();
        Own(db,tx,account,character);EnsureLocalSpeedupTables(db,tx);
        if(_speedups is not null)_speedups.Inventory.Verify(db,tx,account,character);
        var now=Now;long jobId,before;CityUpgradeJob? city=null;LocalRunning? job=null;
        if(target=="city")
        {
            using(var c=Cmd(db,tx,"SELECT "+JobColumns+" FROM native_city_upgrade_v286_jobs WHERE character_id=$1 AND building_id=$2 AND state='upgrading' FOR UPDATE",character,id))
            using(var r=c.ExecuteReader())city=r.Read()?ReadJob(r):null;
            if(city is null)return new(false,"no-owned-running-job");
            ValidateTerms(city);city=WithEffectiveDue(db,tx,city);jobId=city.Id;before=city.Deadline;
        }
        else
        {
            job=FindRunning(db,tx,character,target,id);
            if(job is null)return new(false,"no-owned-running-job");
            jobId=job.Id;before=job.Due;
        }
        if(now>=before)return new(false,"job-already-due");
        var gems=RemainingGems(before-now);
        if(Scalar(db,tx,"SELECT amount FROM resources WHERE character_id=$1 AND kind='gems'",character) is not long balance || balance<gems)
            return new(false,"insufficient-gems");
        var terms=new LocalSpeedupTerms(LocalSpeedupPolicy.Revision,target,"gems",jobId,[],before-now,before-now,gems,before,now,now,LocalSpeedupRuntime.Pricing.TableSha256);
        var termsJson=NativeItemContinuationStore.Canonical(JsonSerializer.SerializeToElement(terms));
        if(gems>0 && Exec(db,tx,"UPDATE resources SET amount=amount-$2 WHERE character_id=$1 AND kind='gems' AND amount>=$2",character,gems)!=1)
            throw new InvalidDataException("Owned gem payment lost lock");
        LocalProgressBus.Record(db,tx,character,"gems_spent",gems,"local-speedup",key,occurredMs:now); // integration wave2: events bus
        Exec(db,tx,"INSERT INTO local_speedup_v1_events(character_id,operation_key,target,action,job_id,terms,created_ms) VALUES($1,$2,$3,'gems',$4,$5::jsonb,$6)",
            character,key,target,jobId,termsJson,now);
        Audit(db,tx,character,termsJson,now);
        if(city is not null)
        {
            // Same effect as a finishing item: the effective deadline becomes now.
            if(Exec(db,tx,"UPDATE buildings SET build_end_ms=$3 WHERE character_id=$1 AND id=$2 AND state=2 AND level=$4 AND build_end_ms=$5",character,id,now,city.FromLevel,city.Deadline)!=1)
                throw new InvalidDataException("Exact pending building changed");
            var adjusted=city with{EffectiveDue=now};
            if(_speedups is not null && _speedups.EffectiveDue(db,tx,city)!=now)throw new InvalidDataException("Gem reduction does not reach now");
            CompleteLocked(db,tx,adjusted,now);
        }
        else Shift(db,tx,character,job!,now);
        beforeCommit?.Invoke();tx.Commit();
        return new(true,"local-gems-applied",target,jobId,now,gems,0,true);
    }

    // Cancel a running upgrade or new construction. The job and its 'begin'
    // event are removed (the full row is kept in local_speedup_v1_events) and
    // the configured share of the captured original costs is refunded.
    public LocalCancelResult LocalCancelBuilding(long account,long character,string building,string key,Action? beforeCommit=null)
    {
        var policy=LocalSpeedupPolicy.Current;
        if(policy is not {CancelBuilding:true})return new(false,"local-cancel-not-admitted");
        Key(key);
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();
        Own(db,tx,account,character);EnsureLocalSpeedupTables(db,tx);
        if(_speedups is not null)_speedups.Inventory.Verify(db,tx,account,character);
        var now=Now;
        CityUpgradeJob? city;
        using(var c=Cmd(db,tx,"SELECT "+JobColumns+" FROM native_city_upgrade_v286_jobs WHERE character_id=$1 AND building_id=$2 AND state='upgrading' FOR UPDATE",character,building))
        using(var r=c.ExecuteReader())city=r.Read()?ReadJob(r):null;
        string target;long jobId;string terms;string row;int type,x,y,level;
        if(city is not null)
        {
            ValidateTerms(city);city=WithEffectiveDue(db,tx,city);
            // Item seconds already applied are part of the inventory proof chain
            // of this job; such a job cannot be removed (own rule).
            if(Scalar(db,tx,"SELECT EXISTS(SELECT 1 FROM native_city_upgrade_v286_outbox WHERE job_id=$1 AND kind<>'begin')",city.Id) is true ||
               TableExists(db,tx,"native_item_continuations") &&
               Scalar(db,tx,"SELECT EXISTS(SELECT 1 FROM native_item_continuations WHERE character_id=$1 AND command->'Terms'->>'JobId'=$2 AND command->>'Kind' IN ($3,$4))",
                   character,city.Id.ToString(CultureInfo.InvariantCulture),NativeBuildingSpeedups.UseKind,NativeBuildingSpeedups.CompletionKind) is true)
                return new(false,"speedup-items-already-applied");
            // local-building-items-v1: consumed upgrade items are bound to this job (no refund rule).
            if(ConsumedItems(city.Terms))return new(false,"upgrade-items-consumed");
            if(now>=city.Deadline)return new(false,"job-already-due");
            target="city";jobId=city.Id;terms=city.Terms;type=city.Type;x=city.X;y=city.Y;level=city.FromLevel;
            row=JsonSerializer.Serialize(city);
        }
        else
        {
            var job=FindRunning(db,tx,character,"construction",building);
            if(job is null)return new(false,"no-owned-running-job");
            if(now>=job.Due)return new(false,"job-already-due");
            // Integration wave2: a construction helped by alliance members is not cancelled (own rule).
            if(job.Help>0 || Scalar(db,tx,"SELECT EXISTS(SELECT 1 FROM native_construction_v231_outbox WHERE job_id=$1 AND kind LIKE 'help:%')",job.Id) is true)
                return new(false,"alliance-help-already-applied");
            if(Scalar(db,tx,"SELECT EXISTS(SELECT 1 FROM native_construction_v231_outbox WHERE job_id=$1 AND kind<>'begin')",job.Id) is true)
                throw new InvalidDataException("Running construction already has a completion");
            target="construction";jobId=job.Id;terms=job.Terms;type=job.Type;x=job.X;y=job.Y;level=0;
            row=JsonSerializer.Serialize(job);
        }
        using var captured=JsonDocument.Parse(terms);var costs=captured.RootElement.GetProperty("costs");
        var refund=new SortedDictionary<string,long>(StringComparer.Ordinal);
        foreach(var kind in new[]{"food","wood","stone","gold"})
            refund[kind]=checked(costs.GetProperty(kind).GetInt64()*policy.CancelRefundPercent)/100;
        // local-crystal-v1 / local-amber-v1: the same share of the captured crystal/Heliamber goes back to the season wallet;
        // without that wallet the job is not cancelled.
        var seasonRefund=new SortedDictionary<int,long>();
        if(captured.RootElement.TryGetProperty("lostLandCost",out var season))
        {
            if(LocalLostLandResources.Wallet is null)return new(false,"season-wallet-off");
            foreach(var (resource,field) in new[]{(LocalLostLandResources.Crystal,"crystal"),(LocalLostLandResources.Amber,"amber")})
                if(checked(season.GetProperty(field).GetInt64()*policy.CancelRefundPercent)/100 is var back && back>0)seasonRefund[resource]=back;
        }
        var detail=JsonSerializer.Serialize(new{Revision=LocalSpeedupPolicy.Revision,Target=target,Action="cancel",JobId=jobId,
            Percent=policy.CancelRefundPercent,Refund=refund,SeasonRefund=seasonRefund,Job=JsonDocument.Parse(row).RootElement,CommittedMs=now});
        Exec(db,tx,"INSERT INTO local_speedup_v1_events(character_id,operation_key,target,action,job_id,terms,created_ms) VALUES($1,$2,$3,'cancel',$4,$5::jsonb,$6)",
            character,key,target,jobId,detail,now);
        if(target=="city")
        {
            if(Exec(db,tx,"DELETE FROM native_city_upgrade_v286_outbox WHERE job_id=$1 AND kind='begin'",jobId)!=1 ||
               Exec(db,tx,"DELETE FROM native_city_upgrade_v286_jobs WHERE id=$1 AND state='upgrading'",jobId)!=1 ||
               Exec(db,tx,"UPDATE buildings SET state=1,build_end_ms=NULL WHERE character_id=$1 AND id=$2 AND state=2 AND level=$3 AND build_end_ms=$4",character,building,level,city!.Deadline)!=1)
                throw new InvalidDataException("Exact running upgrade changed");
        }
        else
        {
            if(Exec(db,tx,"DELETE FROM native_construction_v231_outbox WHERE job_id=$1 AND kind='begin'",jobId)!=1 ||
               Exec(db,tx,"DELETE FROM native_construction_v231_jobs WHERE id=$1 AND state='building'",jobId)!=1 ||
               Exec(db,tx,"DELETE FROM buildings WHERE character_id=$1 AND id=$2 AND level=0 AND state=3",character,building)!=1)
                throw new InvalidDataException("Exact running construction changed");
        }
        foreach(var (kind,amount) in refund)
            if(amount>0 && Exec(db,tx,"UPDATE resources SET amount=amount+$3 WHERE character_id=$1 AND kind=$2",character,kind,amount)!=1)
                throw new InvalidDataException("Owned resource row missing");
        try{foreach(var (resource,amount) in seasonRefund)LocalLostLandResources.Wallet!.Add(db,tx,character,resource,amount,now,"cancel-refund",new{Target=target,JobId=jobId});}
        catch(InvalidOperationException){return new(false,"season-wallet-off");} // resource switched off: nothing is committed
        Audit(db,tx,character,detail,now);
        beforeCommit?.Invoke();tx.Commit();
        return new(true,"local-cancelled",target,jobId,type,x,y,level,refund);
    }
}
public sealed record LocalSpeedupResult(bool Success,string Reason,string? Target=null,long JobId=0,long AfterDue=0,long Gems=0,long ItemEventId=0,bool Due=false);
public sealed record LocalCancelResult(bool Success,string Reason,string? Target=null,long JobId=0,int Type=0,int X=0,int Y=0,int Level=0,IReadOnlyDictionary<string,long>? Refund=null);
