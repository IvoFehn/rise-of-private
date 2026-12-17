using Rok.Persistence;

namespace Rok.Progression;

public sealed partial class NativeHeroXpTransactionStore
{
    // Project the already validated document in its own delivery snapshot.
    // No later database read may replace it while retaining the old cursor.
    public Dictionary<string,object?> HeroProtocolFields(NativeHeroDocument document)=>_heroes.ProtocolFields(document);
}
