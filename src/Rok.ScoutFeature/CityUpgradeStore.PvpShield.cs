using System.Text.Json;
using Npgsql;
using Rok.Inventory;

namespace Rok.CityUpgradeV286;

// local-pvp-v1 peace shield items (items_items OpType 8) through the one shared
// original inventory: item count, shield end and the receipt local_pvp_shield_uses
// commit in ONE transaction (proof: NativeBuildingSpeedups.PvpShieldKind).
public sealed partial class CityUpgradeStore
{
    public LocalPvpShieldResult UseShieldItem(long account,long character,int itemId,long seconds,string revision,string key,
        Func<NpgsqlConnection,NpgsqlTransaction,long,int> denial,Func<NpgsqlConnection,NpgsqlTransaction,long,(long Start,long End)> apply)
    {
        if(_speedups is null)return new(false,8);
        if(!System.Text.RegularExpressions.Regex.IsMatch(key,"^[a-f0-9]{32}$"))throw new ArgumentException("Unique received-command key required");
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();
        var now=Now;
        // The PvP gate (inside 'denial') is taken before the character lock, as in every march transaction.
        var code=denial(db,tx,now);
        if(code!=1)return new(false,code);
        Own(db,tx,account,character);
        var inventory=_speedups.Inventory.Verify(db,tx,account,character);
        var before=Scalar(db,tx,"SELECT item_count FROM native_item_state WHERE character_id=$1 AND item_id=$2 AND expire_raw IS NULL",character,itemId) as long?;
        if(before is null or <1)return new(false,151); // Own mapping as for teleports: GsItemUseErr for a missing item.
        var terms=new LocalPvpShieldTerms(itemId,seconds,revision);
        var request=_speedups.Inventory.Command(account,character,key,inventory.Revision,now,NativeBuildingSpeedups.PvpShieldKind,
            [new NativeItemCountChange(itemId,before.Value,before.Value-1)],JsonSerializer.SerializeToElement(terms));
        (long Start,long End) applied=default;
        var result=_speedups.Inventory.Write(db,tx,request,()=>applied=apply(db,tx,now));
        tx.Commit();
        return new(true,1,applied.Start,applied.End,result.ItemEventId);
    }
}
public sealed record LocalPvpShieldResult(bool Success,int Code,long Start=0,long End=0,long ItemEventId=0);
public sealed record LocalPvpShieldTerms(int ItemId,long Seconds,string RuleRevision);
