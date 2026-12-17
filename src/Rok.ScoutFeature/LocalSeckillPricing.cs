using System.Text.Json;

// Gem price for instant completion ("Sofort"), revision local-seckill-v1.
// Port of the original client function Utils.CalcAutoBuyPrice (Utils.ls proto
// 120, client 1.1.12.20) over the original table autobuy_Building:
//   Type 1 = resources (SubType 1..4 = food/wood/stone/gold), Type 2 = time
//   (SubType 1 = common speedup, Value in seconds). Rows of the player's schema,
//   falling back to schema 0 when that schema has no rows.
//   cost(a)  = 0 for a<=0, else min(largest(a).Cost + cost(a - largest(a).Value), greedy(a))
//   largest(a) = row with the greatest Value <= a, else the first (smallest) row
//   greedy(a)  = repeatedly take the first row with Value > a, else the last row
// The client (UIObjectUpgradeBuilding proto 15) shows for an instant upgrade:
//   sum over resources of cost(RSS, type, need - have) for each shortfall
//   + cost(SPEEDUP, COMMON, floor(BuildingTime / (1 + Building_Speed) + 0.5)).
// The server applying the same price is our own rule (docs/local-rules/shop-vip.md).
public sealed class LocalSeckillPricing
{
    public const string Revision="local-seckill-v1";
    public const int TypeResource=1,TypeSpeedup=2,SubTypeSpeedupCommon=1;
    private readonly Dictionary<(long Schema,int Type,int SubType),(long Cost,long Value)[]> _rows;
    public string TableSha256 {get;}
    public LocalSeckillPricing(IEnumerable<Dictionary<string,JsonElement>> autobuyRows)
    {
        var rows=autobuyRows.ToArray();
        if(rows.Length==0)throw new InvalidDataException("Original autobuy_Building rows required");
        _rows=rows.GroupBy(r=>(r["Schema"].GetInt64(),r["Type"].GetInt32(),r["SubType"].GetInt32()))
            // Original order is the table order (ascending Id); keep it.
            .ToDictionary(g=>g.Key,g=>g.OrderBy(r=>r["Id"].GetInt64()).Select(r=>(r["Cost"].GetInt64(),r["Value"].GetInt64())).ToArray());
        foreach(var list in _rows.Values)
            if(list.Any(r=>r.Cost<0 || r.Value<=0))throw new InvalidDataException("Invalid original autobuy row");
        TableSha256=Rok.Inventory.NativeItemDocumentCodec.Hash(JsonSerializer.Serialize(
            _rows.OrderBy(p=>p.Key).Select(p=>new{p.Key.Schema,p.Key.Type,p.Key.SubType,Rows=p.Value.Select(r=>new[]{r.Cost,r.Value})})));
    }
    private (long Cost,long Value)[] List(int type,int subType,long schema=0)
    {
        if(_rows.TryGetValue((schema,type,subType),out var list) && list.Length>0)return list;
        if(schema!=0 && _rows.TryGetValue((0,type,subType),out list) && list.Length>0)return list;
        throw new InvalidDataException("No original autobuy rows for type "+type+"/"+subType);
    }
    public long Price(int type,int subType,long amount,long schema=0)
    {
        if(amount==0)return 0; // Original: count 0 returns 0 before any lookup.
        var list=List(type,subType,schema);
        return Cost(amount,list,0);
    }
    private static (long Cost,long Value) Largest(long amount,(long Cost,long Value)[] list)
    {
        (long Cost,long Value)? best=null;
        foreach(var row in list)if(row.Value<=amount && (best is null || best.Value.Value<row.Value))best=row;
        return best??list[0];
    }
    private static (long Cost,long Value) Covering(long amount,(long Cost,long Value)[] list)
    {
        foreach(var row in list)if(amount<row.Value)return row;
        return list[^1];
    }
    private static long Greedy(long amount,(long Cost,long Value)[] list)
    {
        long total=0;
        while(amount>0){var row=Covering(amount,list);total=checked(total+row.Cost);amount-=row.Value;}
        return total;
    }
    private static long Cost(long amount,(long Cost,long Value)[] list,int depth)
    {
        if(amount<=0)return 0;
        if(depth>4096)throw new InvalidDataException("Autobuy price recursion limit");
        var row=Largest(amount,list);
        var first=checked(row.Cost+Cost(amount-row.Value,list,depth+1));
        var greedy=Greedy(amount,list);
        return first<=greedy?first:greedy;
    }
    // Resource keys follow the resources table: food, wood, stone, gold.
    public static int ResourceSubType(string kind)=>kind switch{"food"=>1,"wood"=>2,"stone"=>3,"gold"=>4,_=>throw new InvalidDataException("Unknown autobuy resource "+kind)};
    public long BuildingInstant(long buildingTimeSeconds,IReadOnlyDictionary<string,long> shortfall,double buildingSpeedBuff=0,long schema=0)
    {
        if(buildingTimeSeconds<0)throw new InvalidDataException("Negative building time");
        long gems=0;
        foreach(var (kind,missing) in shortfall.OrderBy(p=>ResourceSubType(p.Key)))
            if(missing>0)gems=checked(gems+Price(TypeResource,ResourceSubType(kind),missing,schema));
        var seconds=(long)Math.Floor(buildingTimeSeconds*(1/(1+buildingSpeedBuff))+0.5);
        return checked(gems+Price(TypeSpeedup,SubTypeSpeedupCommon,seconds,schema));
    }
}
