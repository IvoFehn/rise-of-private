using System.Text.Json;
using Npgsql;
using Rok.CityUpgradeV286;
using Rok.Inventory;

// Inventory proof for local-vip-shop-v1 item deliveries (free VIP chest, VIP
// shop, black market). Only the stored event row is consulted, never the
// current configuration, so disabling or changing the rule keeps history valid.
public sealed partial class NativeBuildingSpeedups
{
    private static void VerifyVipShopItem(NpgsqlConnection db,NpgsqlTransaction tx,NativeItemContinuationCommand command)
    {
        var terms=command.Terms.Deserialize<LocalVipShopTerms>()??throw new InvalidDataException("VIP shop terms absent");
        if(NativeItemContinuationStore.Canonical(JsonSerializer.SerializeToElement(terms))!=NativeItemContinuationStore.Canonical(command.Terms) ||
           terms.Revision!=LocalVipShopRules.Revision || terms.CommittedMs!=command.CommittedMs || terms.Items is null || terms.Items.Length==0 ||
           terms.Kind is not ("free-chest" or "vip-shop" or "black-market") ||
           !command.Changes.Select(c=>(c.Id,c.After-c.Before)).SequenceEqual(terms.Items.Select(i=>(i.Id,i.Count))) ||
           command.Changes.Any(c=>c.After<=c.Before))
            throw new InvalidDataException("Exact VIP shop item delivery terms required");
        var stored=Scalar(db,tx,"SELECT terms::text FROM local_vip_shop_v1_events WHERE character_id=$1 AND item_operation_key=$2 AND kind=$3 AND created_ms=$4",
            command.CharacterId,command.OperationKey,terms.Kind,command.CommittedMs) as string
            ??throw new InvalidDataException("VIP shop delivery event absent");
        if(NativeItemContinuationStore.Canonical(JsonSerializer.Deserialize<JsonElement>(stored))!=NativeItemContinuationStore.Canonical(command.Terms))
            throw new InvalidDataException("VIP shop delivery event differs");
    }
    // Reverse direction: every event with an item key has its continuation.
    private static void VerifyVipShopSnapshot(NpgsqlConnection db,NpgsqlTransaction tx,long character)
    {
        var events=Scalar(db,tx,"SELECT to_regclass('local_vip_shop_v1_events') IS NOT NULL") is true
            ?(long)Scalar(db,tx,"SELECT count(*) FROM local_vip_shop_v1_events WHERE character_id=$1 AND item_operation_key IS NOT NULL",character)!:0;
        if((long)Scalar(db,tx,"SELECT count(*) FROM native_item_continuations WHERE character_id=$1 AND command->>'Kind'=$2",character,CityUpgradeStore.VipShopItemKind)! !=events)
            throw new InvalidDataException("Unlinked VIP shop item deliveries present");
    }
}
