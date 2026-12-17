using System.Text.Json;
using Npgsql;
using Rok.Inventory;

namespace Rok.CityUpgradeV286;

public sealed partial class CityUpgradeStore
{
    public bool ResourceItemsEnabled=>_speedups?.ResourceItemsEnabled==true;
    public NativeResourceUseResult UseResourceItems(long account,long character,int api,(int Id,long Count)[] items,string key,
        Action? afterCredit=null,Action? beforeCommit=null)
    {
        if(!ResourceItemsEnabled)return new(false,"resource-items-not-admitted");
        if(!System.Text.RegularExpressions.Regex.IsMatch(key,"^[a-f0-9]{32}$"))throw new ArgumentException("Unique received-command key required");
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();
        Own(db,tx,account,character);
        var inventory=_speedups!.Inventory.Verify(db,tx,account,character);
        long Balance(int type)=>Scalar(db,tx,"SELECT amount FROM resources WHERE character_id=$1 AND kind=$2",
            character,NativeResourceItemRules.ResourceKind(type)) is long value && value>=0
                ?value:throw new InvalidDataException("Owned nonnegative resource balance required");
        var old=Scalar(db,tx,"SELECT command::text FROM native_item_continuations WHERE character_id=$1 AND operation_key=$2",character,key) as string;
        if(old is not null)
        {
            var command=JsonSerializer.Deserialize<NativeItemContinuationCommand>(old)!;
            if(command.Kind!=NativeBuildingSpeedups.ResourceUseKind)throw new NativeItemOperationConflictException();
            var prior=command.Terms.Deserialize<NativeResourceUseTerms>()!;
            if(prior.Api!=api || !prior.Items.Select(i=>(i.Quote.ItemId,i.Count)).SequenceEqual(items.OrderBy(i=>i.Id)))
                throw new NativeItemOperationConflictException();
            var evt=(long)Scalar(db,tx,"SELECT item_event_id FROM native_item_continuations WHERE character_id=$1 AND operation_key=$2",character,key)!;
            var current=prior.Resources.Select(r=>new NativeResourceBalance(r.Type,Balance(r.Type))).ToArray();
            tx.Commit();return new(true,"internal-command-replay",evt,current,true);
        }
        if(api is not (100 or 7993) || api==100 && items.Length!=1 || items.Length is <1 or >24 ||
           items.Any(i=>i.Id<=0 || i.Count<=0) || items.Select(i=>i.Id).Distinct().Count()!=items.Length)
            return new(false,"invalid-resource-selection");
        var level=(int?)Scalar(db,tx,"SELECT level FROM buildings WHERE character_id=$1 AND kind='city_hall' AND native_schema=0",character)
            ??throw new InvalidDataException("Owned original city hall required");
        var selected=new List<NativeResourceSelection>();var changes=new List<NativeItemCountChange>();
        var gains=new SortedDictionary<int,long>();var resources=new List<NativeResourceChange>();
        try
        {
            foreach(var item in items.OrderBy(i=>i.Id))
            {
                NativeResourceItemQuote quote;
                try{quote=_speedups.ResourceQuote(item.Id);}catch(InvalidDataException){return new(false,"unadmitted-resource-item");}
                if(level<quote.MinCityLevel)return new(false,"resource-city-level-required");
                var before=Scalar(db,tx,"SELECT item_count FROM native_item_state WHERE character_id=$1 AND item_id=$2 AND expire_raw IS NULL",character,item.Id) as long?;
                if(before is null || before<item.Count)return new(false,"insufficient-items-or-unknown-expiry");
                gains[quote.ResourceType]=checked(gains.GetValueOrDefault(quote.ResourceType)+checked(item.Count*quote.UnitValue));
                selected.Add(new(quote,item.Count));changes.Add(new(item.Id,before.Value,checked(before.Value-item.Count)));
            }
            foreach(var gain in gains)
            {
                var before=Balance(gain.Key);resources.Add(new(gain.Key,before,checked(before+gain.Value)));
            }
        }
        catch(OverflowException){return new(false,"resource-credit-overflow");}
        var terms=new NativeResourceUseTerms(api,level,selected.ToArray(),resources.ToArray());
        var now=Now;
        var request=_speedups.Inventory.Command(account,character,key,inventory.Revision,now,NativeBuildingSpeedups.ResourceUseKind,
            changes.ToArray(),JsonSerializer.SerializeToElement(terms));
        var result=_speedups.Inventory.Write(db,tx,request,()=>
        {
            foreach(var resource in resources)
                if(Exec(db,tx,"UPDATE resources SET amount=$4 WHERE character_id=$1 AND kind=$2 AND amount=$3",
                    character,NativeResourceItemRules.ResourceKind(resource.Type),resource.Before,resource.After)!=1)
                    throw new InvalidDataException("Exact owned resource balance changed");
            afterCredit?.Invoke();
            Exec(db,tx,"INSERT INTO actions(character_id,kind,detail,created_at) VALUES($1,$2,$3,$4)",
                character,NativeBuildingSpeedups.ResourceUseAuditKind,NativeBuildingSpeedups.ResourceUseAudit(request),
                DateTimeOffset.FromUnixTimeMilliseconds(now));
        });
        beforeCommit?.Invoke();tx.Commit();
        return new(true,"original-fixed-resources-applied",result.ItemEventId,resources.Select(r=>new NativeResourceBalance(r.Type,r.After)).ToArray());
    }
}
