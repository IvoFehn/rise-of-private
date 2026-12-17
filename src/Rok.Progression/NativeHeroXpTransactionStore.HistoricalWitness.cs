using Npgsql;
using Rok.Inventory;

namespace Rok.Progression;

// Explicit read-only access to the existing, fully checked historical readers.
// A new progression module can validate its input under the same actor lock
// and transaction without replacing any existing source validator.
public sealed partial class NativeHeroXpTransactionStore
{
    public NativeHeroDeliveryEvent VerifyHistoricalHero(NpgsqlConnection db,NpgsqlTransaction tx,long account,long character,string operationKey)
    {
        HistoricalContext(db,tx,account,character);
        return HeroEvent(db,tx,character,operationKey).Event;
    }
    public NativeItemOutboxEvent VerifyHistoricalItems(NpgsqlConnection db,NpgsqlTransaction tx,long account,long character,string operationKey)
    {
        HistoricalContext(db,tx,account,character);
        return ItemEvent(db,tx,character,operationKey).Event;
    }
    private void HistoricalContext(NpgsqlConnection db,NpgsqlTransaction tx,long account,long character)
    {
        var actual=new NpgsqlConnectionStringBuilder(db.ConnectionString);var configured=new NpgsqlConnectionStringBuilder(_data.ConnectionString);
        if(tx.Connection!=db || actual.Host!=configured.Host || actual.Port!=configured.Port || actual.Database!=configured.Database || actual.Username!=configured.Username)
            throw new UnauthorizedAccessException("Historical witness must use the configured owned database/transaction");
        Installed(db,tx);Own(db,tx,account,character,false);
        if(Scalar(db,tx,"SELECT checksum FROM schema_revisions WHERE revision=7") as string!=_heroMigrationHash || Scalar(db,tx,"SELECT checksum FROM schema_revisions WHERE revision=8") as string!=_itemMigrationHash)
            throw new InvalidDataException("Original hero/item witness migrations differ");
    }
}
