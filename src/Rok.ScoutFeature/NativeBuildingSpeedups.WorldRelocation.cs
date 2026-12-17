using System.Text.Json;
using Npgsql;
using Rok.CityUpgradeV286;
using Rok.Inventory;

// Inventory continuation rules for the shared world map (local-world-v1).
// Each relocation command must match exactly one durable relocation receipt.
public sealed partial class NativeBuildingSpeedups
{
    public const string WorldRelocationKind="local-world-relocation-v1";
    public const string WorldTeleportTestKind="explicit-world-teleport-test-allocation";
    private static bool IsWorldKind(string kind)=>kind is WorldRelocationKind or WorldTeleportTestKind;
    private static void VerifyWorldCommand(NpgsqlConnection db,NpgsqlTransaction tx,NativeItemContinuationCommand command)
    {
        if(command.Kind==WorldTeleportTestKind)
        {
            var grant=command.Terms.Deserialize<WorldTeleportTestTerms>()??throw new InvalidDataException("Teleport test terms absent");
            if(NativeItemContinuationStore.Canonical(JsonSerializer.SerializeToElement(grant))!=NativeItemContinuationStore.Canonical(command.Terms) ||
               grant.Purpose!="explicit-local-world-teleport-test" || grant.EarnedReward || grant.Count is <1 or >100 ||
               !command.Changes.Select(c=>c.Id).SequenceEqual(grant.ItemIds) || command.Changes.Any(c=>c.After!=c.Before+grant.Count) ||
               (long)Scalar(db,tx,"SELECT count(*) FROM native_item_continuations WHERE character_id=$1 AND command->>'Kind'=$2",command.CharacterId,WorldTeleportTestKind)! !=1)
                throw new InvalidDataException("Exact once-only explicit teleport test allocation required");
            return;
        }
        var terms=command.Terms.Deserialize<WorldRelocationTerms>()??throw new InvalidDataException("Relocation terms absent");
        if(NativeItemContinuationStore.Canonical(JsonSerializer.SerializeToElement(terms))!=NativeItemContinuationStore.Canonical(command.Terms) ||
           command.Changes.Length!=1 || command.Changes[0].Id!=terms.ItemId || command.Changes[0].After!=command.Changes[0].Before-1)
            throw new InvalidDataException("Relocation item change differs");
        if(Scalar(db,tx,"SELECT EXISTS(SELECT 1 FROM world_relocations WHERE character_id=$1 AND account_id=$2 AND operation_key=$3 AND item_id=$4 AND relocate_type=$5 AND from_x=$6 AND from_y=$7 AND to_x=$8 AND to_y=$9 AND rule_revision=$10 AND created_ms=$11)",
               command.CharacterId,command.AccountId,command.OperationKey,terms.ItemId,terms.RelocateType,terms.FromX,terms.FromY,terms.ToX,terms.ToY,terms.RuleRevision,command.CommittedMs) is not true)
            throw new InvalidDataException("Relocation receipt absent or different");
    }
    // Reverse direction: no item-paid relocation receipt without its command.
    private static void VerifyWorldSnapshot(NpgsqlConnection db,NpgsqlTransaction tx,long character)
    {
        if(Scalar(db,tx,"SELECT to_regclass('world_relocations') IS NOT NULL") is not true)return;
        if((long)Scalar(db,tx,"SELECT count(*) FROM world_relocations WHERE character_id=$1 AND item_id IS NOT NULL",character)! !=
           (long)Scalar(db,tx,"SELECT count(*) FROM native_item_continuations WHERE character_id=$1 AND command->>'Kind'=$2",character,WorldRelocationKind)!)
            throw new InvalidDataException("Unlinked item relocation receipts present");
    }
}
