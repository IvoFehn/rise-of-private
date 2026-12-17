using System.Text.Json;
using Npgsql;
using Rok.Inventory;

namespace Rok.CityUpgradeV286;

public sealed partial class CityUpgradeStore
{
    public bool ItemPurchasesEnabled=>_speedups?.PurchasesEnabled==true;
    public NativeShopPurchaseResult BuyItem(long account,long character,int id,long count,string key,Action? afterPayment=null,Action? beforeCommit=null)
    {
        if(!ItemPurchasesEnabled)return new(false,"shop-purchase-not-admitted");
        if(!System.Text.RegularExpressions.Regex.IsMatch(key,"^[a-f0-9]{32}$"))throw new ArgumentException("Unique received-command key required");
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();
        Own(db,tx,account,character);
        var inventory=_speedups!.Inventory.Verify(db,tx,account,character);
        var old=Scalar(db,tx,"SELECT command::text FROM native_item_continuations WHERE character_id=$1 AND operation_key=$2",character,key) as string;
        long Gems()=>Scalar(db,tx,"SELECT amount FROM resources WHERE character_id=$1 AND kind='gems'",character) is long value && value>=0
            ?value:throw new InvalidDataException("Owned nonnegative gem balance required");
        if(old is not null)
        {
            var command=JsonSerializer.Deserialize<NativeItemContinuationCommand>(old)!;
            if(command.Kind!=NativeBuildingSpeedups.PurchaseKind)throw new NativeItemOperationConflictException();
            var terms=command.Terms.Deserialize<NativeShopPurchaseTerms>()!;
            if(terms.Quote.ItemId!=id || terms.Count!=count)throw new NativeItemOperationConflictException();
            var evt=(long)Scalar(db,tx,"SELECT item_event_id FROM native_item_continuations WHERE character_id=$1 AND operation_key=$2",character,key)!;
            var currentGems=Gems();tx.Commit();return new(true,"internal-command-replay",evt,currentGems,true);
        }
        if(count<=0)return new(false,"invalid-purchase-quantity");
        NativeShopQuote quote;
        try{quote=_speedups.PurchaseQuote(id);}catch(InvalidDataException){return new(false,"unadmitted-shop-item");}
        if(count!=1 && quote.Revision==NativeShopPurchaseRules.LegacyRevision)return new(false,"unverified-purchase-quantity");
        if(count>long.MaxValue/quote.UnitGems)return new(false,"purchase-total-overflow");
        var total=checked(count*quote.UnitGems);
        var gems=Gems();
        if(gems<total)return new(false,"insufficient-gems");
        long before=0;
        using(var c=Cmd(db,tx,"SELECT item_count,expire_raw FROM native_item_state WHERE character_id=$1 AND item_id=$2",character,id))
        using(var r=c.ExecuteReader())
        {
            if(r.Read()){if(!r.IsDBNull(1))return new(false,"unknown-item-expiry");before=r.GetInt64(0);}
        }
        if(before>long.MaxValue-count)return new(false,"item-count-overflow");
        var now=Now;var after=checked(gems-total);
        var termsNew=new NativeShopPurchaseTerms(101,quote,count,total,gems,after);
        var request=_speedups.Inventory.Command(account,character,key,inventory.Revision,now,NativeBuildingSpeedups.PurchaseKind,
            [new(id,before,checked(before+count))],JsonSerializer.SerializeToElement(termsNew));
        var result=_speedups.Inventory.Write(db,tx,request,()=>
        {
            if(Exec(db,tx,"UPDATE resources SET amount=$3 WHERE character_id=$1 AND kind='gems' AND amount=$2",character,gems,after)!=1)
                throw new InvalidDataException("Exact owned gem balance changed");
            LocalProgressBus.Record(db,tx,character,"gems_spent",gems-after,"item-purchase",key,occurredMs:now); // E2 bus
            afterPayment?.Invoke();
            Exec(db,tx,"INSERT INTO actions(character_id,kind,detail,created_at) VALUES($1,$2,$3,$4)",
                character,NativeBuildingSpeedups.PurchaseAuditKind,NativeBuildingSpeedups.PurchaseAudit(request),
                DateTimeOffset.FromUnixTimeMilliseconds(now));
        });
        beforeCommit?.Invoke();tx.Commit();return new(true,"original-shop-item-purchased",result.ItemEventId,after);
    }
}
