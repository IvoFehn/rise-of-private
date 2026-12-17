using System.Text.Json;
using System.Text.Json.Nodes;
using Npgsql;

// local-speedup-v1: "Sofort" new building (ApiNewBuildingReq Seckill=true).
// Same price rule as the instant upgrade of local-seckill-v1: original client
// formula over autobuy_Building for the full BuildingTime plus every resource
// shortfall. The job is captured with start = now - duration (due = now) and the
// regular construction simulation completes it. Own rule, docs/local-rules/speedups.md.
public static class LocalInstantConstruction
{
    public static bool Allowed=>LocalSpeedupPolicy.Current is {SeckillNewBuilding:true} && LocalSpeedupRuntime.Pricing is not null;
    // buildingSpeed: local-research-v1 Building_Speed, applied like the instant upgrade (integration wave2).
    public static long Gems(Dictionary<string,JsonElement> row,Dictionary<string,long> shortfall,double buildingSpeed=0)
        =>(LocalSpeedupRuntime.Pricing??throw new InvalidOperationException("Speedup pricing absent")).BuildingInstant(row["BuildingTime"].GetInt64(),shortfall,buildingSpeed);
    public static bool CanPay(NpgsqlConnection db,NpgsqlTransaction tx,long character,long gems)
    {
        using var c=new NpgsqlCommand("SELECT amount FROM resources WHERE character_id=$1 AND kind='gems'",db,tx);
        c.Parameters.AddWithValue(character);
        return c.ExecuteScalar() is long balance && balance>=gems;
    }
    public static void Pay(NpgsqlConnection db,NpgsqlTransaction tx,long character,long gems,string? key=null)
    {
        if(gems<=0)return;
        using var c=new NpgsqlCommand("UPDATE resources SET amount=amount-$2 WHERE character_id=$1 AND kind='gems' AND amount>=$2",db,tx);
        c.Parameters.AddWithValue(character);c.Parameters.AddWithValue(gems);
        if(c.ExecuteNonQuery()!=1)throw new InvalidDataException("Owned gem payment lost lock");
        // Integration wave2: gems spent reach the local-events-v1 progress bus (no-op without it).
        if(key is not null)LocalProgressBus.Record(db,tx,character,"gems_spent",gems,"local-instant-construction",key);
    }
    public static string WithTerms(string terms,long gems,Dictionary<string,long> shortfall)
    {
        var node=JsonNode.Parse(terms)!.AsObject();
        node["instant"]=new JsonObject
        {
            ["revision"]=LocalSpeedupPolicy.Revision,["gems"]=gems,
            ["shortfall"]=JsonSerializer.SerializeToNode(shortfall.OrderBy(p=>p.Key,StringComparer.Ordinal).ToDictionary(p=>p.Key,p=>p.Value)),
            ["pricingSha256"]=LocalSpeedupRuntime.Pricing!.TableSha256
        };
        return node.ToJsonString();
    }
}
