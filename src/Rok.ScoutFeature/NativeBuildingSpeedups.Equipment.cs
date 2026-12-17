using Npgsql;
using Rok.Inventory;

public sealed partial class NativeBuildingSpeedups
{
    // Own rule local-equipment-v1: every equipment/material item change has exactly
    // one ledger row written in the same transaction with the canonical command
    // hash. Verification needs only that ledger, so history stays readable when
    // the equipment switch is later turned off.
    private void VerifyEquipmentCommand(NpgsqlConnection db,NpgsqlTransaction tx,NativeItemContinuationCommand command)
    {
        if(Scalar(db,tx,"SELECT to_regclass('public.local_equipment_ops') IS NOT NULL") is not true ||
           Scalar(db,tx,"SELECT item_command_sha256 FROM local_equipment_ops WHERE character_id=$1 AND operation_key=$2",command.CharacterId,command.OperationKey) as string
           !=LocalEquipmentStore.CommandSha256(command))
            throw new InvalidDataException("Local equipment item change has no exact ledger entry");
    }
    private void VerifyEquipmentSnapshot(NpgsqlConnection db,NpgsqlTransaction tx,long character)
    {
        if(Scalar(db,tx,"SELECT to_regclass('public.local_equipment_ops') IS NOT NULL") is not true)return;
        if((long)Scalar(db,tx,"SELECT count(*) FROM local_equipment_ops WHERE character_id=$1 AND item_command_sha256 IS NOT NULL",character)! !=
           (long)Scalar(db,tx,"SELECT count(*) FROM native_item_continuations WHERE character_id=$1 AND command->>'Kind'=$2",character,LocalEquipmentStore.ItemKind)!)
            throw new InvalidDataException("Unlinked local equipment item ledger entries");
    }
}
