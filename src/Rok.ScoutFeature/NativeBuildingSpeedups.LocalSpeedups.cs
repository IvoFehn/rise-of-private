using System.Text.Json;
using Npgsql;
using Rok.CityUpgradeV286;
using Rok.Inventory;

// Inventory proofs and deadline effects for local-speedup-v1. Like the shop
// proofs they depend only on stored rows (local_speedup_v1_events), never on
// the current configuration, so old history stays valid after a rule change.
public sealed partial class NativeBuildingSpeedups
{
    private static bool LocalSpeedupTable(NpgsqlConnection db,NpgsqlTransaction tx)
        =>Scalar(db,tx,"SELECT to_regclass('public.local_speedup_v1_events') IS NOT NULL") is true;
    // Gem completion of a running city upgrade is stored as a reduction of the
    // effective deadline, exactly like item seconds (CityUpgradeStore.LocalSpeedups).
    internal static long LocalCityReduction(NpgsqlConnection db,NpgsqlTransaction tx,long character,long job)
        =>LocalSpeedupTable(db,tx)
            ?(long)Scalar(db,tx,"SELECT coalesce(sum((terms->>'AppliedMs')::bigint),0)::bigint FROM local_speedup_v1_events WHERE character_id=$1 AND target='city' AND action='gems' AND job_id=$2",character,job)!
            :0;
    private void VerifyLocalSpeedup(NpgsqlConnection db,NpgsqlTransaction tx,NativeItemContinuationCommand command)
    {
        var terms=command.Terms.Deserialize<LocalSpeedupTerms>()??throw new InvalidDataException("Local speedup terms absent");
        long reduction=0;
        foreach(var item in terms.Items)
        {
            if(item.Count<=0 || item.Seconds<=0)throw new InvalidDataException("Local speedup item use differs");
            reduction=checked(reduction+checked(checked(item.Seconds*item.Count)*1000));
        }
        if(NativeItemContinuationStore.Canonical(JsonSerializer.SerializeToElement(terms))!=NativeItemContinuationStore.Canonical(command.Terms) ||
           terms.Revision!=LocalSpeedupPolicy.Revision || terms.Action!="items" || terms.CommittedMs!=command.CommittedMs || terms.Gems!=0 ||
           terms.Target is not ("construction" or "training" or "research") || terms.Items.Length==0 ||
           !command.Changes.Select(c=>(c.Id,c.Before-c.After)).SequenceEqual(terms.Items.Select(i=>(i.Id,i.Count))) ||
           terms.ReductionMs!=reduction || terms.BeforeDue<=terms.CommittedMs ||
           terms.AfterDue!=Math.Max(checked(terms.BeforeDue-reduction),terms.CommittedMs) || terms.AppliedMs!=terms.BeforeDue-terms.AfterDue)
            throw new InvalidDataException("Exact local speedup item terms required");
        var stored=Scalar(db,tx,"SELECT terms::text FROM local_speedup_v1_events WHERE character_id=$1 AND item_operation_key=$2 AND action='items' AND target=$3 AND job_id=$4 AND created_ms=$5",
            command.CharacterId,command.OperationKey,terms.Target,terms.JobId,command.CommittedMs) as string
            ??throw new InvalidDataException("Local speedup item event absent");
        if(NativeItemContinuationStore.Canonical(JsonSerializer.Deserialize<JsonElement>(stored))!=NativeItemContinuationStore.Canonical(command.Terms))
            throw new InvalidDataException("Local speedup item event differs");
    }
    private static void VerifyLocalSpeedupSnapshot(NpgsqlConnection db,NpgsqlTransaction tx,long character)
    {
        var events=LocalSpeedupTable(db,tx)
            ?(long)Scalar(db,tx,"SELECT count(*) FROM local_speedup_v1_events WHERE character_id=$1 AND item_operation_key IS NOT NULL",character)!:0;
        if((long)Scalar(db,tx,"SELECT count(*) FROM native_item_continuations WHERE character_id=$1 AND command->>'Kind'=$2",character,CityUpgradeStore.LocalSpeedupItemKind)! !=events)
            throw new InvalidDataException("Unlinked local speedup item uses present");
    }
}
public sealed record LocalSpeedupItemUse(int Id,long Count,long Seconds);
// Items: original item seconds; AppliedMs = BeforeDue - AfterDue (excess forfeited).
// Gems: ReductionMs = AppliedMs = remaining time, Items empty.
public sealed record LocalSpeedupTerms(string Revision,string Target,string Action,long JobId,LocalSpeedupItemUse[] Items,
    long ReductionMs,long AppliedMs,long Gems,long BeforeDue,long AfterDue,long CommittedMs,string? PricingSha256);
