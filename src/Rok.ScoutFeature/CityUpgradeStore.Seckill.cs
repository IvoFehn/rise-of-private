using System.Text.Json;
using System.Text.Json.Nodes;
using Npgsql;

namespace Rok.CityUpgradeV286;

// local-seckill-v1: "Sofort" building upgrade (ApiUpgradeBuildingReq Seckill=true).
// Price = original client formula over autobuy_Building (LocalSeckillPricing):
// missing resources plus the original BuildingTime reduced by Building_Speed
// (local-research-v1, 0 when off) exactly as the client dialog shows it.
// Available resources up to the original cost are spent, the shortfall is paid
// in gems, and the captured (buffed) duration is placed so that it ends now.
// Own rule, docs/local-rules/shop-vip.md.
public sealed partial class CityUpgradeStore
{
    public const string SeckillAuditKind="local_seckill_v1";
    public static bool IsInstant(CityUpgradeJob job)
    {
        using var terms=JsonDocument.Parse(job.Terms);
        return terms.RootElement.TryGetProperty("instant",out _);
    }
    // An instant job's start lies one captured duration before its completion
    // (due = start + duration), but it was requested at its completion. Order
    // checks over a building's job history use this time.
    public static long BegunAt(CityUpgradeJob job)=>IsInstant(job)?job.Due:job.Start;
    private static long InstantGems(Dictionary<string,JsonElement> row,Dictionary<string,long> shortfall,double buildingSpeed)
        =>(LocalShopRules.Pricing??throw new InvalidOperationException("Seckill pricing absent"))
            .BuildingInstant(row["BuildingTime"].GetInt64(),shortfall,buildingSpeed);
    private static string WithInstantTerms(string terms,long gems,Dictionary<string,long> shortfall)
    {
        var node=JsonNode.Parse(terms)!.AsObject();
        node["instant"]=new JsonObject
        {
            ["revision"]=LocalSeckillPricing.Revision,["gems"]=gems,
            ["shortfall"]=JsonSerializer.SerializeToNode(shortfall.OrderBy(p=>p.Key,StringComparer.Ordinal).ToDictionary(p=>p.Key,p=>p.Value)),
            ["pricingSha256"]=LocalShopRules.Pricing!.TableSha256
        };
        return node.ToJsonString();
    }
    // The job row is inserted already completed (completed_ms = due = now): the
    // one-active-upgrade index only covers state 'upgrading', so an instant
    // upgrade never occupies the queue. Same building/event/power effects as
    // CompleteLocked.
    private CityUpgradeJob CompleteInstantly(NpgsqlConnection db,NpgsqlTransaction tx,CityUpgradeJob job,long gems,string terms,long now)
    {
        if(job.State!="completed" || job.Due!=now || !JsonDocument.Parse(terms).RootElement.TryGetProperty("instant",out _))
            throw new InvalidDataException("Captured instant job required");
        ValidateTerms(job);
        if(gems>0 && Exec(db,tx,"UPDATE resources SET amount=amount-$2 WHERE character_id=$1 AND kind='gems' AND amount>=$2",job.Character,gems)!=1)
            throw new InvalidDataException("Owned gem payment lost lock");
        LocalProgressBus.Record(db,tx,job.Character,"gems_spent",gems,"local-seckill",job.Id.ToString(System.Globalization.CultureInfo.InvariantCulture),occurredMs:now); // E2 bus
        if(Exec(db,tx,"UPDATE buildings SET level=$6,state=1,build_end_ms=NULL WHERE character_id=$1 AND id=$2 AND kind=$7 AND native_schema=0 AND level=$8 AND state=2 AND coalesce(x,0)=$3 AND coalesce(y,0)=$4 AND build_end_ms=$5",
            job.Character,job.Building,job.X,job.Y,job.Due,job.ToLevel,Kind(job.Type),job.FromLevel)!=1)
            throw new InvalidDataException("Exact captured instant building absent");
        Exec(db,tx,"INSERT INTO actions(character_id,kind,detail,created_at) VALUES($1,$2,$3,$4)",job.Character,SeckillAuditKind,
            JsonSerializer.Serialize(new{jobId=job.Id,gems,termsSha256=job.TermsSha256}),DateTimeOffset.FromUnixTimeMilliseconds(now));
        Event(db,tx,job,"complete",now);
        _finish(db,tx,job.Account,job.Character,job.Id);
        return job;
    }
}
