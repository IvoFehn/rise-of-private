using System.Text.Json;
using Npgsql;
using Rok.Inventory;

namespace Rok.CityUpgradeV286;

// local-endgame-v1 kingdom migration: passports (item 136, ITM_TELEPORT_5) through the one shared
// original inventory. Item count, home kingdom, castle and the receipt local_endgame_migrations
// commit in ONE transaction (proof: NativeBuildingSpeedups.MigrationKind).
public sealed partial class CityUpgradeStore
{
    public bool EndgameItemsEnabled=>_speedups is not null;
    // 'denial' runs first (1 = admitted) and decides the passport count read through 'passports'.
    public LocalMigrationItemResult MigrateWithPasses(long account,long character,int itemId,string key,
        Func<NpgsqlConnection,NpgsqlTransaction,long,int> denial,Func<NpgsqlConnection,NpgsqlTransaction,long,LocalMigrationTerms> apply,Func<int> passports)
    {
        if(!System.Text.RegularExpressions.Regex.IsMatch(key,"^[a-f0-9]{32}$"))throw new ArgumentException("Unique received-command key required");
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();
        var now=Now;
        Own(db,tx,account,character);
        var code=denial(db,tx,now);
        if(code!=1)return new(false,code);
        var count=passports();
        if(count<=0)
        {
            var free=apply(db,tx,now);tx.Commit();return new(true,1,free);
        }
        if(_speedups is null)return new(false,8);
        var inventory=_speedups.Inventory.Verify(db,tx,account,character);
        var before=Scalar(db,tx,"SELECT item_count FROM native_item_state WHERE character_id=$1 AND item_id=$2 AND expire_raw IS NULL",character,itemId) as long? ?? 0;
        if(before<count)return new(false,151); // Own mapping: GsItemUseErr for missing passports (client checks the count itself).
        LocalMigrationTerms? applied=null;
        // Terms are written by 'apply' (receipt) and must equal the command terms; build the command after apply.
        var probe=apply(db,tx,now);applied=probe;
        var request=_speedups.Inventory.Command(account,character,key,inventory.Revision,now,NativeBuildingSpeedups.MigrationKind,
            [new NativeItemCountChange(itemId,before,before-count)],JsonSerializer.SerializeToElement(probe));
        var result=_speedups.Inventory.Write(db,tx,request,()=>{});
        tx.Commit();
        return new(true,1,applied,result.ItemEventId);
    }
    // local-kvk-v1 return home: one item consumed together with the move (receipt local_kvk_moves.operation_key/item_id).
    // Code -1 = item not owned (caller returns without an item).
    public LocalMigrationItemResult KvkHomeWithItem(long account,long character,int itemId,string key,
        Func<NpgsqlConnection,NpgsqlTransaction,long,int> denial,Func<NpgsqlConnection,NpgsqlTransaction,long,int,long> apply)
    {
        if(_speedups is null)return new(false,-1);
        if(!System.Text.RegularExpressions.Regex.IsMatch(key,"^[a-f0-9]{32}$"))throw new ArgumentException("Unique received-command key required");
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();
        Own(db,tx,account,character);
        var before=Scalar(db,tx,"SELECT item_count FROM native_item_state WHERE character_id=$1 AND item_id=$2 AND expire_raw IS NULL",character,itemId) as long? ?? 0;
        if(before<1)return new(false,-1);
        var code=denial(db,tx,Now);
        if(code!=1)return new(false,code);
        var inventory=_speedups.Inventory.Verify(db,tx,account,character);
        var committed=apply(db,tx,Now,itemId);
        var request=_speedups.Inventory.Command(account,character,key,inventory.Revision,committed,NativeBuildingSpeedups.KvkHomeKind,
            [new NativeItemCountChange(itemId,before,before-1)],JsonSerializer.SerializeToElement(new LocalKvkHomeTerms(itemId,"local-kvk-v1")));
        var result=_speedups.Inventory.Write(db,tx,request,()=>{});
        tx.Commit();
        return new(true,1,null,result.ItemEventId);
    }
    // Plainly labelled, once-only test allocation of passports; never a gameplay reward.
    public NativeItemContinuationResult? GrantMigrationTestPasses(long account,long character,int itemId,int count,string key)
    {
        if(_speedups is null || count<=0)return null;
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();
        Own(db,tx,account,character);
        if(Scalar(db,tx,"SELECT EXISTS(SELECT 1 FROM native_item_continuations WHERE character_id=$1 AND command->>'Kind'=$2)",character,NativeBuildingSpeedups.MigrationTestKind) is true)
            return null;
        var inventory=_speedups.Inventory.Verify(db,tx,account,character);
        var before=Scalar(db,tx,"SELECT item_count FROM native_item_state WHERE character_id=$1 AND item_id=$2 AND expire_raw IS NULL",character,itemId) as long? ?? 0;
        var command=_speedups.Inventory.Command(account,character,key,inventory.Revision,Now,NativeBuildingSpeedups.MigrationTestKind,
            [new NativeItemCountChange(itemId,before,checked(before+count))],
            JsonSerializer.SerializeToElement(new LocalMigrationTestTerms("explicit-local-endgame-migration-test",false,count,itemId)));
        var result=_speedups.Inventory.Write(db,tx,command,()=>{});
        tx.Commit();return result;
    }
}
public sealed record LocalMigrationItemResult(bool Success,int Code,LocalMigrationTerms? Terms=null,long ItemEventId=0);
public sealed record LocalMigrationTerms(int FromHome,int ToHome,int ItemId,int ItemCount,double FromX,double FromY,double ToX,double ToY,string RuleRevision);
public sealed record LocalMigrationTestTerms(string Purpose,bool EarnedReward,int Count,int ItemId);
public sealed record LocalKvkHomeTerms(int ItemId,string RuleRevision);
