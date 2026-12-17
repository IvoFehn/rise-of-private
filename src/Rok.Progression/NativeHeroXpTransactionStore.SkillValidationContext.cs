using System.Runtime.CompilerServices;
using Npgsql;

namespace Rok.Progression;

public sealed partial class NativeHeroXpTransactionStore
{
    // Completed evidence is reusable only inside this exact SQL transaction and
    // instance: a fixed read snapshot or the same authenticated actor lock.
    // Journals/outboxes are append-only for native writers. A subsequent read,
    // replay or corruption probe uses a new key and performs fresh validation.
    private readonly ConditionalWeakTable<NpgsqlTransaction,SkillValidationContext> _skillHistoryValidation=new();
    private sealed class SkillValidationContext
    {
        public string? PostgreSqlTransaction;
        public readonly HashSet<long> LockedActors=new();
        public readonly HashSet<(long Character,string Key)> ActiveXp=new();
        public readonly Dictionary<(long Character,string Key),(string Fingerprint,NativeHeroXpTransactionResult Result)> Xp=new();
        public readonly HashSet<(long Character,string Key)> ActiveHeroes=new(),ActiveItems=new();
        public readonly Dictionary<(long Character,string Key),DeliveryHero> Heroes=new();
        public readonly Dictionary<(long Character,string Key),DeliveryItem> Items=new();
    }
    private SkillValidationContext SkillValidation(NpgsqlConnection db,NpgsqlTransaction tx)
    {
        // Npgsql can recycle the wrapper object after commit/disposal. Its
        // reference is a storage slot, never the identity of a SQL snapshot.
        var xid=(string)Scalar(db,tx,"SELECT pg_current_xact_id()::text")!;
        var context=_skillHistoryValidation.GetOrCreateValue(tx);
        if(context.PostgreSqlTransaction!=xid)
        {
            context.Xp.Clear();context.ActiveXp.Clear();context.LockedActors.Clear();context.PostgreSqlTransaction=xid;
            context.Heroes.Clear();context.Items.Clear();context.ActiveHeroes.Clear();context.ActiveItems.Clear();
        }
        return context;
    }
    public void AdmitSkillHistoryWriteContext(NpgsqlConnection db,NpgsqlTransaction tx,long account,long character)
    {
        RequireWritableProgression();
        if(_skillHistory is null)return;
        AdmittedSkillHistory();HistoricalContext(db,tx,account,character);Own(db,tx,account,character,true);
    }
}
