using System.Globalization;
using System.Text.Json;
using Npgsql;
using Rok.CityUpgradeV286;
using Rok.Inventory;

// Inventory continuation rule for building upgrade item costs (own rule local-building-items-v1,
// docs/local-rules/building-items.md). Every item change is proven by exactly one captured city
// upgrade job whose terms name its operation key, item, count and the original row.
public sealed partial class NativeBuildingSpeedups
{
    private void VerifyBuildingItemCommand(NpgsqlConnection db,NpgsqlTransaction tx,NativeItemContinuationCommand command)
    {
        var terms=command.Terms.Deserialize<CityUpgradeStore.BuildingItemTerms>()??throw new InvalidDataException("Building item terms absent");
        if(NativeItemContinuationStore.Canonical(JsonSerializer.SerializeToElement(terms))!=NativeItemContinuationStore.Canonical(command.Terms))
            throw new InvalidDataException("Building item term shape differs");
        if(terms.Revision!=CityUpgradeStore.BuildingItemRevision || command.Changes.Length!=1 || command.Changes[0].Id!=terms.ItemId ||
           terms.Consumed<=0 || terms.Consumed>terms.Required || command.Changes[0].Before-command.Changes[0].After!=terms.Consumed)
            throw new InvalidDataException("Building item change differs from its terms");
        CityUpgradeJob job;
        using(var c=Cmd(db,tx,"SELECT "+CityUpgradeStore.JobColumns+" FROM native_city_upgrade_v286_jobs WHERE character_id=$1 AND account_id=$2 AND building_id=$3 AND to_level=$4 AND terms->'itemCost'->>'operationKey'=$5",
            command.CharacterId,command.AccountId,terms.BuildingId,terms.ToLevel,command.OperationKey))
        using(var r=c.ExecuteReader())
        {
            if(!r.Read())throw new InvalidDataException("Item-cost upgrade job absent");
            job=CityUpgradeStore.ReadJob(r);
            if(r.Read())throw new InvalidDataException("Item-cost operation bound to several jobs");
        }
        CityUpgradeStore.ValidateCapturedTerms(_buildings,job);
        using var captured=JsonDocument.Parse(job.Terms);var item=captured.RootElement.GetProperty("itemCost");
        if(job.Type!=terms.Type || item.GetProperty("itemId").GetInt32()!=terms.ItemId || item.GetProperty("required").GetInt64()!=terms.Required ||
           item.GetProperty("consumed").GetInt64()!=terms.Consumed || item.GetProperty("owned").GetInt64()!=command.Changes[0].Before ||
           CityUpgradeStore.BegunAt(job)!=command.CommittedMs)
            throw new InvalidDataException("Item-cost upgrade job differs from its item change");
    }
    // Reverse direction: every job that consumed owned items has exactly its item change.
    private static void VerifyBuildingItemSnapshot(NpgsqlConnection db,NpgsqlTransaction tx,long character)
    {
        var jobs=(long)Scalar(db,tx,"SELECT count(*) FROM native_city_upgrade_v286_jobs WHERE character_id=$1 AND (terms->'itemCost'->>'consumed')::bigint>0",character)!;
        var items=(long)Scalar(db,tx,"SELECT count(*) FROM native_item_continuations WHERE character_id=$1 AND command->>'Kind'=$2",character,CityUpgradeStore.BuildingItemKind)!;
        if(jobs!=items)throw new InvalidDataException("Unlinked building item costs: "+jobs.ToString(CultureInfo.InvariantCulture)+" jobs, "+items.ToString(CultureInfo.InvariantCulture)+" item changes");
    }
}
