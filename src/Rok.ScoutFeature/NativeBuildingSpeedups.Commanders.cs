using Npgsql;
using Rok.Inventory;

public sealed partial class NativeBuildingSpeedups
{
    // Own rule local-commanders-v1: every commander item change has exactly one
    // ledger row written in the same transaction with the canonical command hash.
    // Verification needs only that ledger, so history stays readable when the
    // commander switch is later turned off.
    private void VerifyCommanderCommand(NpgsqlConnection db,NpgsqlTransaction tx,NativeItemContinuationCommand command)
    {
        if(Scalar(db,tx,"SELECT to_regclass('public.local_commander_ops') IS NOT NULL") is not true ||
           Scalar(db,tx,"SELECT item_command_sha256 FROM local_commander_ops WHERE character_id=$1 AND operation_key=$2",command.CharacterId,command.OperationKey) as string
           !=LocalCommanderStore.CommandSha256(command))
            throw new InvalidDataException("Local commander item change has no exact ledger entry");
    }
    private void VerifyCommanderSnapshot(NpgsqlConnection db,NpgsqlTransaction tx,long character)
    {
        if(Scalar(db,tx,"SELECT to_regclass('public.local_commander_ops') IS NOT NULL") is not true)return;
        if((long)Scalar(db,tx,"SELECT count(*) FROM local_commander_ops WHERE character_id=$1 AND item_command_sha256 IS NOT NULL",character)! !=
           (long)Scalar(db,tx,"SELECT count(*) FROM native_item_continuations WHERE character_id=$1 AND command->>'Kind'=$2",character,LocalCommanderStore.ItemKind)!)
            throw new InvalidDataException("Unlinked local commander item ledger entries");
    }
}
