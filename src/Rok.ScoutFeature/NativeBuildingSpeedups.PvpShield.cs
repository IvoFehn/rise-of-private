using System.Text.Json;
using Npgsql;
using Rok.CityUpgradeV286;
using Rok.Inventory;

// Inventory proof for local-pvp-v1 peace shields: every shield item command must
// match exactly one durable receipt in local_pvp_shield_uses (same key, item,
// duration and commit time). Depends only on stored rows, never on the config.
public sealed partial class NativeBuildingSpeedups
{
    public const string PvpShieldKind="local-pvp-shield-v1";
    private static void VerifyPvpShieldCommand(NpgsqlConnection db,NpgsqlTransaction tx,NativeItemContinuationCommand command)
    {
        var terms=command.Terms.Deserialize<LocalPvpShieldTerms>()??throw new InvalidDataException("Shield terms absent");
        if(NativeItemContinuationStore.Canonical(JsonSerializer.SerializeToElement(terms))!=NativeItemContinuationStore.Canonical(command.Terms) ||
           command.Changes.Length!=1 || command.Changes[0].Id!=terms.ItemId || command.Changes[0].After!=command.Changes[0].Before-1 || terms.Seconds<=0)
            throw new InvalidDataException("Shield item change differs");
        if(Scalar(db,tx,"SELECT EXISTS(SELECT 1 FROM local_pvp_shield_uses WHERE character_id=$1 AND account_id=$2 AND operation_key=$3 AND item_id=$4 AND seconds=$5 AND created_ms=$6 AND rule_revision=$7)",
               command.CharacterId,command.AccountId,command.OperationKey,terms.ItemId,terms.Seconds,command.CommittedMs,terms.RuleRevision) is not true)
            throw new InvalidDataException("Shield receipt absent or different");
    }
}
