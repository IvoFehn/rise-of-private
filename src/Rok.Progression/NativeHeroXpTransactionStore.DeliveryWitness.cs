using Npgsql;

namespace Rok.Progression;

// Export the unchanged source validators, including their coupled XP/page
// identities, within the caller's owned repeatable-read transaction.
public sealed partial class NativeHeroXpTransactionStore
{
    public NativeProgressionDeliveryEvent VerifyHistoricalDeliveryItems(NpgsqlConnection db,NpgsqlTransaction tx,long account,long character,string operationKey)
    {
        HistoricalContext(db,tx,account,character);var i=ItemEvent(db,tx,character,operationKey);
        return new(i.OperationKey,i.CreatedMs,i.Event,null,i.Xp,i.Page);
    }
    public NativeProgressionDeliveryEvent VerifyHistoricalDeliveryHero(NpgsqlConnection db,NpgsqlTransaction tx,long account,long character,string operationKey)
    {
        HistoricalContext(db,tx,account,character);var h=HeroEvent(db,tx,character,operationKey);
        return new(h.OperationKey,h.CreatedMs,null,h.Event,h.Xp,h.Page);
    }
}
