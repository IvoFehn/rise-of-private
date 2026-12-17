using Npgsql;
using Rok.Inventory;

// Inventory continuation rule for the central reward granter (WP-X, local-reward-v1).
public sealed partial class NativeBuildingSpeedups
{
    private static void VerifyRewardGrant(NpgsqlConnection db,NpgsqlTransaction tx,NativeItemContinuationCommand command)=>
        LocalRewardGranter.VerifyItemCommand(command,(sql,args)=>Scalar(db,tx,sql,args));
    // Reverse direction: every ledger row with items has its continuation.
    private static void VerifyRewardSnapshot(NpgsqlConnection db,NpgsqlTransaction tx,long character)
    {
        if(LocalRewardGranter.InventoryGrantCount(character,(sql,args)=>Scalar(db,tx,sql,args))!=
           (long)Scalar(db,tx,"SELECT count(*) FROM native_item_continuations WHERE character_id=$1 AND command->>'Kind'=$2",character,LocalRewardGranter.Kind)!)
            throw new InvalidDataException("Unlinked reward item grants present");
    }
}
