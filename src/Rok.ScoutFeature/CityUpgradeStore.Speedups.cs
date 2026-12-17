using System.Text.Json;
using Npgsql;
using Rok.Inventory;
namespace Rok.CityUpgradeV286;

public sealed partial class CityUpgradeStore
{
    public bool SpeedupsEnabled=>_speedups is not null;
    // Own rule local-alliance-v1: alliance help reductions also shorten the deadline.
    private CityUpgradeJob WithEffectiveDue(NpgsqlConnection db,NpgsqlTransaction tx,CityUpgradeJob job)
        =>_speedups is not null?job with{EffectiveDue=_speedups.EffectiveDue(db,tx,job)}
         :Rok.Persistence.LocalHelpEffects.Reduction(db,tx,Rok.Persistence.LocalHelpEffects.City,job.Id) is var help && help>0?job with{EffectiveDue=checked(job.Due-help)}:job;
    public NativeBuildingSpeedupResult Speedup(long account,long character,string building,string key,(int Id,long Count)[] items,Action? beforeCommit=null)
    {
        if(_speedups is null)return new(false,"speedup-not-admitted");
        if(!System.Text.RegularExpressions.Regex.IsMatch(key,"^[a-f0-9]{32}$"))throw new ArgumentException("Unique received-command key required");
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();
        Own(db,tx,account,character);
        var inventory=_speedups.Inventory.Verify(db,tx,account,character);
        // A retry of this INTERNAL command is recognized; a second received
        // API102 payload is a new command, since the original has no request ID.
        var old=Scalar(db,tx,"SELECT command::text FROM native_item_continuations WHERE character_id=$1 AND operation_key=$2",character,key) as string;
        if(old is not null)
        {
            var command=JsonSerializer.Deserialize<NativeItemContinuationCommand>(old)!;
            if(!NativeBuildingSpeedups.IsUse(command.Kind))throw new NativeItemOperationConflictException();
            var terms=command.Terms.Deserialize<NativeBuildingSpeedupTerms>()!;
            CityUpgradeJob original;
            using(var cmd=Cmd(db,tx,"SELECT "+JobColumns+" FROM native_city_upgrade_v286_jobs WHERE id=$1 AND character_id=$2",terms.JobId,character))
            using(var r=cmd.ExecuteReader()){if(!r.Read())throw new InvalidDataException("Speedup replay target absent");original=ReadJob(r);}
            if(!NativeBuildingSpeedups.IsUse(command.Kind) || original.Building!=building ||
               !command.Changes.Select(c=>(c.Id,c.Before-c.After)).SequenceEqual(items.OrderBy(i=>i.Id)))
                throw new NativeItemOperationConflictException();
            var evt=(long)Scalar(db,tx,"SELECT item_event_id FROM native_item_continuations WHERE character_id=$1 AND operation_key=$2",character,key)!;
            original=WithEffectiveDue(db,tx,original);tx.Commit();return new(true,"internal-command-replay",original,evt,true);
        }
        CityUpgradeJob? job;
        using(var cmd=Cmd(db,tx,"SELECT "+JobColumns+" FROM native_city_upgrade_v286_jobs WHERE character_id=$1 AND building_id=$2 AND state='upgrading' FOR UPDATE",character,building))
        using(var r=cmd.ExecuteReader())job=r.Read()?ReadJob(r):null;
        if(job is null)return new(false,"no-owned-running-upgrade");
        ValidateTerms(job);job=WithEffectiveDue(db,tx,job);
        long reduction;
        try{reduction=_speedups.Reduction(items);}
        catch(Exception e) when(e is InvalidDataException or OverflowException){return new(false,"unadmitted-speedup-items");}
        var now=Now;
        // Expired work is completed by the simulation without charging an item.
        if(now>=job.Deadline)return new(false,"upgrade-already-due");
        // Original excess-time compensation is unknown. Reject before any
        // item, deadline or notification changes; do not silently discard it.
        // local-speedup-v1 (own rule): the excess of the last item is forfeited.
        if(reduction>checked(job.Deadline-now) && LocalSpeedupPolicy.Current is not {ItemOverflowForfeit:true,BuildingItems:true})
            return new(false,"excess-time-compensation-unverified");
        var changes=new List<NativeItemCountChange>();
        foreach(var item in items.OrderBy(i=>i.Id))
        {
            var count=Scalar(db,tx,"SELECT item_count FROM native_item_state WHERE character_id=$1 AND item_id=$2 AND expire_raw IS NULL",character,item.Id) as long?;
            if(count is null || count<item.Count)return new(false,"insufficient-items-or-unknown-expiry");
            changes.Add(new(item.Id,count.Value,checked(count.Value-item.Count)));
        }
        var after=checked(job.Deadline-reduction);
        var termsNew=new NativeBuildingSpeedupTerms(job.Id,job.TermsSha256,job.Deadline,after,reduction);
        var kind=after<=now?NativeBuildingSpeedups.CompletionKind:NativeBuildingSpeedups.UseKind;
        var request=_speedups.Inventory.Command(account,character,key,inventory.Revision,now,kind,changes.ToArray(),JsonSerializer.SerializeToElement(termsNew));
        var adjusted=job with{EffectiveDue=after};
        var result=_speedups.Inventory.Write(db,tx,request,()=>
        {
            if(Exec(db,tx,"UPDATE buildings SET build_end_ms=$4 WHERE character_id=$1 AND id=$2 AND state=2 AND level=$5 AND build_end_ms=$3 AND kind=$6 AND native_schema=0 AND coalesce(x,0)=$7 AND coalesce(y,0)=$8",character,building,job.Deadline,after,job.FromLevel,Kind(job.Type),job.X,job.Y)!=1)
                throw new InvalidDataException("Exact pending building changed");
            Event(db,tx,adjusted,"speedup:"+key,now);
            if(after<=now)adjusted=CompleteLocked(db,tx,adjusted,now);
        });
        beforeCommit?.Invoke();tx.Commit();return new(true,"original-item-seconds-applied",adjusted,result.ItemEventId);
    }
}
