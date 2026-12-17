using Npgsql;
using Rok.Inventory;

// Inventory continuation rule for achievement and battle pass item rewards
// (local-achievements-v1, local-battle-pass-v1).
public sealed partial class NativeBuildingSpeedups
{
    private static void VerifyProgressReward(NpgsqlConnection db,NpgsqlTransaction tx,NativeItemContinuationCommand command)=>
        LocalProgressStore.VerifyItemClaim(command,(sql,args)=>Scalar(db,tx,sql,args));
    // Reverse direction: every item-paying progress claim has its continuation.
    private static void VerifyProgressSnapshot(NpgsqlConnection db,NpgsqlTransaction tx,long character)
    {
        if(LocalProgressStore.InventoryClaimCount(character,(sql,args)=>Scalar(db,tx,sql,args))!=
           (long)Scalar(db,tx,"SELECT count(*) FROM native_item_continuations WHERE character_id=$1 AND command->>'Kind'=$2",character,LocalProgressStore.RewardKind)!)
            throw new InvalidDataException("Unlinked progress reward claims present");
    }
}
