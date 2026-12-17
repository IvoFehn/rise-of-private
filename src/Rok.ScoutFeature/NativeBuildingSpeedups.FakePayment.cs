using System.Text.Json;
using Npgsql;
using Rok.CityUpgradeV286;
using Rok.Inventory;

// Inventory proofs for local-fake-payment-v1 deliveries and local-vip-v1 point
// item use. They depend only on the stored rows, never on the current
// configuration, so disabling or changing the rules keeps old history valid.
public sealed partial class NativeBuildingSpeedups
{
    private static bool IsLocalShopKind(string kind)=>kind is CityUpgradeStore.FakePaymentKind or CityUpgradeStore.VipItemKind;
    private void VerifyLocalShop(NpgsqlConnection db,NpgsqlTransaction tx,NativeItemContinuationCommand command)
    {
        if(command.Kind==CityUpgradeStore.FakePaymentKind)VerifyFakePayment(db,tx,command);
        else VerifyVipItem(db,tx,command);
    }
    private void VerifyFakePayment(NpgsqlConnection db,NpgsqlTransaction tx,NativeItemContinuationCommand command)
    {
        var terms=command.Terms.Deserialize<LocalIapGrantTerms>()??throw new InvalidDataException("Fake payment terms absent");
        if(NativeItemContinuationStore.Canonical(JsonSerializer.SerializeToElement(terms))!=NativeItemContinuationStore.Canonical(command.Terms) ||
           terms.Revision!=LocalFakePaymentPolicy.Revision || terms.CommittedMs!=command.CommittedMs || terms.Items.Length==0 ||
           !command.Changes.Select(c=>(c.Id,c.After-c.Before)).SequenceEqual(terms.Items.Select(i=>(i.Id,i.Count))) ||
           command.Changes.Any(c=>c.After<=c.Before))
            throw new InvalidDataException("Exact fake payment item delivery terms required");
        var stored=Scalar(db,tx,"SELECT terms::text FROM local_fake_payment_v1_purchases WHERE character_id=$1 AND item_operation_key=$2 AND package_id=$3 AND created_ms=$4",
            command.CharacterId,command.OperationKey,terms.PackageId,command.CommittedMs) as string
            ??throw new InvalidDataException("Fake payment delivery row absent");
        if(NativeItemContinuationStore.Canonical(JsonSerializer.Deserialize<JsonElement>(stored))!=NativeItemContinuationStore.Canonical(command.Terms))
            throw new InvalidDataException("Fake payment delivery row differs");
    }
    private void VerifyVipItem(NpgsqlConnection db,NpgsqlTransaction tx,NativeItemContinuationCommand command)
    {
        var terms=command.Terms.Deserialize<LocalVipItemTerms>()??throw new InvalidDataException("VIP item terms absent");
        if(NativeItemContinuationStore.Canonical(JsonSerializer.SerializeToElement(terms))!=NativeItemContinuationStore.Canonical(command.Terms) ||
           terms.Revision!=LocalVipRules.Revision || terms.CommittedMs!=command.CommittedMs || command.Changes.Length!=1 ||
           command.Changes[0].Id!=terms.ItemId || command.Changes[0].Before-command.Changes[0].After!=terms.Count || terms.Count<=0 ||
           terms.UnitPoints<=0 || terms.PointsAfter!=checked(terms.PointsBefore+terms.Count*terms.UnitPoints))
            throw new InvalidDataException("Exact VIP point item terms required");
        var stored=Scalar(db,tx,"SELECT terms::text FROM local_vip_v1_events WHERE character_id=$1 AND item_operation_key=$2 AND kind='item-points' AND created_ms=$3",
            command.CharacterId,command.OperationKey,command.CommittedMs) as string
            ??throw new InvalidDataException("VIP point item event absent");
        if(NativeItemContinuationStore.Canonical(JsonSerializer.Deserialize<JsonElement>(stored))!=NativeItemContinuationStore.Canonical(command.Terms))
            throw new InvalidDataException("VIP point item event differs");
    }
    private static void VerifyLocalShopSnapshot(NpgsqlConnection db,NpgsqlTransaction tx,long character)
    {
        long Count(string sql)=>(long)Scalar(db,tx,sql,character)!;
        long Commands(string kind)=>(long)Scalar(db,tx,"SELECT count(*) FROM native_item_continuations WHERE character_id=$1 AND command->>'Kind'=$2",character,kind)!;
        bool Exists(string table)=>Scalar(db,tx,"SELECT to_regclass($1) IS NOT NULL",table) is true;
        var deliveries=Exists("local_fake_payment_v1_purchases")?Count("SELECT count(*) FROM local_fake_payment_v1_purchases WHERE character_id=$1 AND item_operation_key IS NOT NULL"):0;
        if(Commands(CityUpgradeStore.FakePaymentKind)!=deliveries)throw new InvalidDataException("Unlinked fake payment item deliveries present");
        var vipItems=Exists("local_vip_v1_events")?Count("SELECT count(*) FROM local_vip_v1_events WHERE character_id=$1 AND item_operation_key IS NOT NULL"):0;
        if(Commands(CityUpgradeStore.VipItemKind)!=vipItems)throw new InvalidDataException("Unlinked VIP point item uses present");
    }
}
