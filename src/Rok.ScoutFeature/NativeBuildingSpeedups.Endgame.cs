using System.Text.Json;
using Npgsql;
using Rok.CityUpgradeV286;
using Rok.Inventory;

// Inventory proof for local-endgame-v1: every passport command matches exactly one durable
// migration receipt (local_endgame_migrations); the explicit passport test allocation exists
// at most once per character. Depends only on stored rows, never on the config.
public sealed partial class NativeBuildingSpeedups
{
    public const string MigrationKind="local-endgame-migration-v1";
    public const string MigrationTestKind="explicit-endgame-migration-pass-test-allocation";
    public const string KvkHomeKind="local-kvk-home-item-v1";
    private static bool IsEndgameKind(string kind)=>kind is MigrationKind or MigrationTestKind or KvkHomeKind;
    private static void VerifyEndgameCommand(NpgsqlConnection db,NpgsqlTransaction tx,NativeItemContinuationCommand command)
    {
        if(command.Kind==MigrationTestKind)
        {
            var grant=command.Terms.Deserialize<LocalMigrationTestTerms>()??throw new InvalidDataException("Passport test terms absent");
            if(NativeItemContinuationStore.Canonical(JsonSerializer.SerializeToElement(grant))!=NativeItemContinuationStore.Canonical(command.Terms) ||
               grant.Purpose!="explicit-local-endgame-migration-test" || grant.EarnedReward || grant.Count is <1 or >1000 ||
               command.Changes.Length!=1 || command.Changes[0].Id!=grant.ItemId || command.Changes[0].After!=command.Changes[0].Before+grant.Count ||
               (long)Scalar(db,tx,"SELECT count(*) FROM native_item_continuations WHERE character_id=$1 AND command->>'Kind'=$2",command.CharacterId,MigrationTestKind)! !=1)
                throw new InvalidDataException("Exact once-only explicit passport test allocation required");
            return;
        }
        if(command.Kind==KvkHomeKind)
        {
            var home=command.Terms.Deserialize<LocalKvkHomeTerms>()??throw new InvalidDataException("KvK home terms absent");
            if(NativeItemContinuationStore.Canonical(JsonSerializer.SerializeToElement(home))!=NativeItemContinuationStore.Canonical(command.Terms) ||
               command.Changes.Length!=1 || command.Changes[0].Id!=home.ItemId || command.Changes[0].After!=command.Changes[0].Before-1 ||
               Scalar(db,tx,"SELECT EXISTS(SELECT 1 FROM local_kvk_moves WHERE character_id=$1 AND operation_key=$2 AND item_id=$3 AND direction='home' AND created_ms=$4)",
                   command.CharacterId,command.OperationKey,home.ItemId,command.CommittedMs) is not true)
                throw new InvalidDataException("KvK home item receipt absent or different");
            return;
        }
        var terms=command.Terms.Deserialize<LocalMigrationTerms>()??throw new InvalidDataException("Migration terms absent");
        if(NativeItemContinuationStore.Canonical(JsonSerializer.SerializeToElement(terms))!=NativeItemContinuationStore.Canonical(command.Terms) ||
           command.Changes.Length!=1 || command.Changes[0].Id!=terms.ItemId || terms.ItemCount<1 || command.Changes[0].After!=command.Changes[0].Before-terms.ItemCount)
            throw new InvalidDataException("Migration passport change differs");
        if(Scalar(db,tx,"SELECT EXISTS(SELECT 1 FROM local_endgame_migrations WHERE character_id=$1 AND account_id=$2 AND operation_key=$3 AND item_id=$4 AND item_count=$5 AND from_home=$6 AND to_home=$7 AND created_ms=$8 AND rule_revision=$9)",
               command.CharacterId,command.AccountId,command.OperationKey,terms.ItemId,terms.ItemCount,terms.FromHome,terms.ToHome,command.CommittedMs,terms.RuleRevision) is not true)
            throw new InvalidDataException("Migration receipt absent or different");
    }
}
