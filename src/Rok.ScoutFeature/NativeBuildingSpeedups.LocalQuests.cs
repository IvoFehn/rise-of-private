using System.Text.Json;
using Npgsql;
using Rok.Inventory;

public sealed record LocalQuestRewardTerms(string Revision,int QuestKind,int QuestId,long Period,int RewardId);

// Own rule local-quests-v1: item rewards extend the shared original inventory
// through the same continuation journal. A reward command is admitted only with
// its quest claim row (written in the same transaction), and the item deltas must
// equal the original reward rows stored with that claim. Verification does not
// depend on the quest switch, so recorded rewards stay readable when it is off.
public sealed partial class NativeBuildingSpeedups
{
    public const string LocalQuestRewardKind="local-quest-reward-v1";

    private static void VerifyLocalQuestReward(NpgsqlConnection db,NpgsqlTransaction tx,NativeItemContinuationCommand command)
    {
        var terms=command.Terms.Deserialize<LocalQuestRewardTerms>()??throw new InvalidDataException("Quest reward terms absent");
        if(NativeItemContinuationStore.Canonical(JsonSerializer.SerializeToElement(terms))!=NativeItemContinuationStore.Canonical(command.Terms))
            throw new InvalidDataException("Quest reward term shape differs");
        if(Scalar(db,tx,"SELECT to_regclass('public.local_quest_claims') IS NOT NULL") is not true)
            throw new InvalidDataException("Quest reward continuation without quest claims");
        var json=Scalar(db,tx,"""
            SELECT jsonb_build_object('account',account_id,'kind',quest_kind,'id',quest_id,'period',period,'revision',rule_revision,
             'rewardId',reward_id,'rewards',rewards,'claimed',claimed_ms)::text
            FROM local_quest_claims WHERE character_id=$1 AND item_operation_key=$2
            """,command.CharacterId,command.OperationKey) as string??throw new InvalidDataException("Quest reward item continuation lacks its claim");
        using var doc=JsonDocument.Parse(json);var claim=doc.RootElement;
        if(claim.GetProperty("account").GetInt64()!=command.AccountId || claim.GetProperty("kind").GetInt32()!=terms.QuestKind ||
           claim.GetProperty("id").GetInt32()!=terms.QuestId || claim.GetProperty("period").GetInt64()!=terms.Period ||
           claim.GetProperty("revision").GetString()!=terms.Revision || claim.GetProperty("rewardId").GetInt32()!=terms.RewardId ||
           claim.GetProperty("claimed").GetInt64()!=command.CommittedMs ||
           command.OperationKey!=LocalQuestStore.OperationKey((LocalQuestKind)terms.QuestKind,terms.QuestId,terms.Period,command.CharacterId))
            throw new InvalidDataException("Quest reward claim identity differs");
        var rewards=claim.GetProperty("rewards").Deserialize<LocalQuestReward[]>()??throw new InvalidDataException("Quest reward rows absent");
        var expected=rewards.Where(r=>r.Type==2).GroupBy(r=>r.SubType).Select(g=>(Id:g.Key,Count:g.Sum(x=>x.Value))).OrderBy(x=>x.Id).ToArray();
        if(expected.Length!=command.Changes.Length ||
           expected.Zip(command.Changes).Any(p=>p.First.Id!=p.Second.Id || p.Second.After-p.Second.Before!=p.First.Count))
            throw new InvalidDataException("Quest reward item delta differs from its claim");
        // While the same revision runs, the stored reward must still be the original table row.
        if(LocalQuestRules.Active is { } rules && rules.Revision==terms.Revision)
        {
            var rewardId=-1;IReadOnlyList<LocalQuestReward>? original=null;
            if((LocalQuestKind)terms.QuestKind==LocalQuestKind.Chest)
            {
                if(rules.Chests.TryGetValue(terms.QuestId,out var chest)){rewardId=chest.RewardId;original=chest.Rewards;}
            }
            else if(rules.Find(terms.QuestId) is { } quest && (int)quest.Kind==terms.QuestKind){rewardId=quest.RewardId;original=quest.Rewards;}
            if(original is null || rewardId!=terms.RewardId || !original.SequenceEqual(rewards))
                throw new InvalidDataException("Quest reward differs from the original reward table");
        }
    }

    // Reverse direction: every quest claim with an item reward has its continuation.
    private static void VerifyLocalQuestSnapshot(NpgsqlConnection db,NpgsqlTransaction tx,long character)
    {
        var continuations=(long)Scalar(db,tx,"SELECT count(*) FROM native_item_continuations WHERE character_id=$1 AND command->>'Kind'=$2",character,LocalQuestRewardKind)!;
        var claims=Scalar(db,tx,"SELECT to_regclass('public.local_quest_claims') IS NOT NULL") is true
            ?(long)Scalar(db,tx,"SELECT count(*) FROM local_quest_claims WHERE character_id=$1 AND item_operation_key IS NOT NULL",character)!:0L;
        if(continuations!=claims)throw new InvalidDataException("Unlinked quest item rewards present");
    }
}
