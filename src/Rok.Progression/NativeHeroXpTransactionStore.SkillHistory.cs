using System.Text.Json;
using Npgsql;
using Rok.Inventory;

namespace Rok.Progression;

// This is one named, explicitly admitted progression source, not a registry
// that treats unknown operation sources as fixtures or successful responses.
public interface INativeSkillProgressionHistory
{
    bool IsBoundTo(NativeHeroXpTransactionStore legacy);
    NativeSkillHistoryPair VerifySkillPair(NpgsqlConnection db,NpgsqlTransaction tx,long character,string key);
    NativeProgressionBootstrap ReadSkillCombinedBootstrap(long account,long character);
    NativeProgressionDeliveryBatch ReadSkillCombinedDelivery(long account,long character,NativeProgressionCursor cursor,int limit);
}
public sealed record NativeSkillHistoryPair(NativeItemOutboxEvent Items,NativeHeroDeliveryEvent Hero);

public sealed partial class NativeHeroXpTransactionStore
{
    public const string AdmittedSkillSource="native-skill-single-candidate-v1";
    public const string SkillReadProofSha256="1daf8107e36b9ed8841cbbde09ece29886d62d04ebf5238d965a2f60e56c9c6a";
    private INativeSkillProgressionHistory? _skillHistory;
    private string? _skillReadProof;
    [ThreadStatic] private static HashSet<(NpgsqlTransaction Tx,long Character,string Key)>? _activeSkillHistory;
    public void AdmitSkillHistory(INativeSkillProgressionHistory history,string readProof)
    {
        RequireWritableProgression();
        ArgumentNullException.ThrowIfNull(history);
        if(!history.IsBoundTo(this) || _skillHistory is not null && !ReferenceEquals(_skillHistory,history))throw new InvalidOperationException("Skill history must be the store bound to this progression instance");
        CheckSkillReadProof(readProof);_skillReadProof=Path.GetFullPath(readProof);_skillHistory=history;
    }
    private static void CheckSkillReadProof(string path)
    {
        var raw=File.ReadAllBytes(path);
        if(NativeItemDocumentCodec.Hash(raw)!=SkillReadProofSha256)throw new InvalidDataException("Previously accepted combined skill history witness changed");
        using var doc=JsonDocument.Parse(raw);var g=doc.RootElement;
        if(!g.GetProperty("verified").GetBoolean() || !g.GetProperty("readOnlyCombinedDelivery").GetBoolean() || !g.GetProperty("actualConcurrentSnapshotIsolationAccepted").GetBoolean() || !g.GetProperty("all34TablesUnchanged").GetBoolean() || g.GetProperty("nativeSkillUpgradeAccepted").GetBoolean())throw new InvalidDataException("Passed bounded read gate required");
    }
    private INativeSkillProgressionHistory AdmittedSkillHistory()
    {
        if(_skillHistory is null || _skillReadProof is null)throw new InvalidDataException("Skill history source is not explicitly admitted");
        CheckSkillReadProof(_skillReadProof);return _skillHistory;
    }
    private NativeSkillHistoryPair SkillPair(NpgsqlConnection db,NpgsqlTransaction tx,long character,string key)
    {
        var active=_activeSkillHistory??=new();var token=(tx,character,key);
        if(!active.Add(token))throw new InvalidDataException("Cyclic cross-module skill history");
        try
        {
            var pair=AdmittedSkillHistory().VerifySkillPair(db,tx,character,key);
            if(pair.Items.OperationKey!=key || pair.Hero.OperationKey!=key || pair.Hero.Source!=AdmittedSkillSource || pair.Items.CreatedMs!=pair.Hero.CreatedMs)throw new InvalidDataException("Admitted skill pair identities differ");
            return pair;
        }
        finally{active.Remove(token);if(active.Count==0)_activeSkillHistory=null;}
    }
}
