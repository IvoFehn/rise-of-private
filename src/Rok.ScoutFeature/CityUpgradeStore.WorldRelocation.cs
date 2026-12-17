using System.Text.Json;
using Npgsql;
using Rok.Inventory;
using Rok.Persistence;

namespace Rok.CityUpgradeV286;

// Teleport item use through the one shared original inventory. The item count,
// the castle move and the relocation receipt commit in ONE transaction.
public sealed partial class CityUpgradeStore
{
    public bool WorldRelocationItemsEnabled=>_speedups is not null;
    public WorldRelocationItemResult RelocateWithItem(long account,long character,string key,
        Func<NpgsqlConnection,NpgsqlTransaction,WorldRelocationPlan> plan,
        Func<NpgsqlConnection,NpgsqlTransaction,WorldRelocationPlan,long,int?,WorldObject> apply)
    {
        if(_speedups is null)return new(false,8);
        if(!System.Text.RegularExpressions.Regex.IsMatch(key,"^[a-f0-9]{32}$"))throw new ArgumentException("Unique received-command key required");
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();
        Own(db,tx,account,character);
        var inventory=_speedups.Inventory.Verify(db,tx,account,character);
        WorldRelocationPlan p;
        try{p=plan(db,tx);}
        catch(WorldRelocationDeniedException denied){return new(false,denied.Code);}
        var before=Scalar(db,tx,"SELECT item_count FROM native_item_state WHERE character_id=$1 AND item_id=$2 AND expire_raw IS NULL",character,p.ItemId) as long?;
        if(before is null or <1)return new(false,151); // Own mapping: GsItemUseErr for a missing teleport item.
        var now=Now;
        var terms=new WorldRelocationTerms(p.ItemId,p.Type,p.FromX,p.FromY,p.ToX,p.ToY,p.RuleRevision);
        var request=_speedups.Inventory.Command(account,character,key,inventory.Revision,now,NativeBuildingSpeedups.WorldRelocationKind,
            [new NativeItemCountChange(p.ItemId,before.Value,before.Value-1)],JsonSerializer.SerializeToElement(terms));
        WorldObject? moved=null;
        var result=_speedups.Inventory.Write(db,tx,request,()=>moved=apply(db,tx,p,now,p.ItemId));
        tx.Commit();
        return new(true,1,moved,p,result.ItemEventId);
    }
    // Plainly labelled, once-only test allocation; never a gameplay reward.
    public NativeItemContinuationResult? GrantWorldTeleportTestItems(long account,long character,int count,int pointItem,int randomItem,string key,int newbieItem=0)
    {
        if(_speedups is null)return null;
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();
        Own(db,tx,account,character);
        if(Scalar(db,tx,"SELECT EXISTS(SELECT 1 FROM native_item_continuations WHERE character_id=$1 AND command->>'Kind'=$2)",character,NativeBuildingSpeedups.WorldTeleportTestKind) is true)
            return null;
        var inventory=_speedups.Inventory.Verify(db,tx,account,character);
        long Count(int id)=>Scalar(db,tx,"SELECT item_count FROM native_item_state WHERE character_id=$1 AND item_id=$2 AND expire_raw IS NULL",character,id) as long? ?? 0;
        var ids=(newbieItem>0?new[]{pointItem,randomItem,newbieItem}:new[]{pointItem,randomItem}).Distinct().Order().ToArray();
        var changes=ids.Select(id=>{var b=Count(id);return new NativeItemCountChange(id,b,checked(b+count));}).ToArray();
        var command=_speedups.Inventory.Command(account,character,key,inventory.Revision,Now,NativeBuildingSpeedups.WorldTeleportTestKind,changes,
            JsonSerializer.SerializeToElement(new WorldTeleportTestTerms("explicit-local-world-teleport-test",false,count,ids)));
        var result=_speedups.Inventory.Write(db,tx,command,()=>{});
        tx.Commit();return result;
    }
}
public sealed record WorldRelocationItemResult(bool Success,int Code,WorldObject? Castle=null,WorldRelocationPlan? Plan=null,long ItemEventId=0);
public sealed record WorldRelocationTerms(int ItemId,int RelocateType,double FromX,double FromY,double ToX,double ToY,string RuleRevision);
public sealed record WorldTeleportTestTerms(string Purpose,bool EarnedReward,int Count,int[] ItemIds);
