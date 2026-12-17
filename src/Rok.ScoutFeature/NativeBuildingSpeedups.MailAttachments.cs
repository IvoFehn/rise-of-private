using Npgsql;
using Rok.Inventory;

// Inventory continuation rule for item mail attachments (local-mail-v1).
public sealed partial class NativeBuildingSpeedups
{
    private static void VerifyMailClaim(NpgsqlConnection db,NpgsqlTransaction tx,NativeItemContinuationCommand command)=>
        LocalMailStore.VerifyItemClaim(command,(sql,args)=>Scalar(db,tx,sql,args));
    // Reverse direction: every inventory-kind mail claim has its continuation.
    private static void VerifyMailSnapshot(NpgsqlConnection db,NpgsqlTransaction tx,long character)
    {
        if(LocalMailStore.InventoryClaimCount(character,(sql,args)=>Scalar(db,tx,sql,args))!=
           (long)Scalar(db,tx,"SELECT count(*) FROM native_item_continuations WHERE character_id=$1 AND command->>'Kind'=$2",character,LocalMailStore.ClaimKind)!)
            throw new InvalidDataException("Unlinked mail attachment claims present");
    }
}
