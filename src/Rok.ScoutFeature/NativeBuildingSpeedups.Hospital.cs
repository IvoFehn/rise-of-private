using Npgsql;
using Rok.Inventory;

// Inventory continuation rules for healing speedup items and the explicit
// hospital test items (own rule local-hospital-v1, docs/local-rules/hospital.md).
public sealed partial class NativeBuildingSpeedups
{
    private static void VerifyHospitalCommand(NpgsqlConnection db,NpgsqlTransaction tx,NativeItemContinuationCommand command)=>
        LocalHospitalStore.VerifyItemCommand(command,(sql,args)=>Scalar(db,tx,sql,args));
    // Reverse direction: every ledger event with an item hash has its command.
    private static void VerifyHospitalSnapshot(NpgsqlConnection db,NpgsqlTransaction tx,long character)=>
        LocalHospitalStore.VerifyItemSnapshot(character,(sql,args)=>Scalar(db,tx,sql,args));
}
