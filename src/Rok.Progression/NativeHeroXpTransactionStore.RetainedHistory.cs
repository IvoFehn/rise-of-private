using System.Collections.ObjectModel;
using System.Text.Json;
using Npgsql;
using Rok.Inventory;
using Rok.Persistence;
using Rok.ProtocolInputs;

namespace Rok.Progression;

// Import authenticity is separate from reconstructing the old rule execution.
// This bounded recovery mode serves only unchanged owned documents. Progression
// commands and historical delivery replay require the missing rule admission.
public sealed partial class NativeHeroXpTransactionStore
{
    private VerifiedRestoredDocuments? _retainedRead;
    private NativeItemContinuationStore? _retainedItems;
    public bool AdmitsRetainedItemMigration(long revision,string checksum)=>revision==18 && _retainedItems?.MigrationChecksum==checksum;
    public void AdmitRetainedItemContinuation(NativeItemContinuationStore continuation)
    {
        if(_retainedRead is null || _retainedItems is not null || !continuation.IsBoundTo(_retainedRead))
            throw new InvalidOperationException("One explicit continuation of the same retained export required");
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();
        continuation.Initialize(db,tx);tx.Commit();_retainedItems=continuation;
    }
    public bool RetainedReadOnly => _retainedRead is not null;
    // Only characters present in the retained export use the frozen read path.
    private bool Retained(long character)=>_retainedRead?.IsRetainedCharacter(character)==true;
    public bool RetainedCharacter(long character)=>Retained(character);
    public void AdmitRetainedReadOnlyHistory(VerifiedRestoredDocuments retained)
    {
        ArgumentNullException.ThrowIfNull(retained);
        if(_retainedRead is not null || _skillHistory is not null)throw new InvalidOperationException("A single explicit retained read admission required");
        _retainedRead=retained;
    }
    public void RequireWritableProgression()
    {
        if(RetainedReadOnly)throw new NativeRetainedHistoryUnavailableException("Recovered history has read admission only; new progression requires original rule and native admission");
    }
    private void RequireRetainedHistory(NpgsqlConnection db,NpgsqlTransaction tx,long account,long character)
    {
        var retained=_retainedRead??throw new InvalidOperationException("Explicit retained read admission required");
        retained.RequireRetainedOwner(account,character);
        // The export and state verifier use this zone for original SQL timestamp
        // serialization. It is transaction-local and does not alter stored data.
        Execute(db,tx,"SET LOCAL timezone='Europe/Berlin'");
        _retainedItems?.Verify(db,tx,account,character);
        foreach(var table in retained.RetainedHistoryTables)
        {
            if(_retainedItems?.ReplacesRetainedComparison(table)==true)continue;
            var predicate=retained.IsCharacterHistoryTable(table)?" WHERE t.character_id=$1":"";
            if(table=="actions")predicate+=" AND t.kind IN ("+string.Join(',',retained.RetainedProgressionAuditKinds.Select(k=>"'"+k+"'"))+")";
            var sql="SELECT coalesce(jsonb_agg(to_jsonb(t)),'[]'::jsonb)::text FROM public.\""+table+"\" t"+predicate;
            var json=(string)(predicate.Length==0?Scalar(db,tx,sql)!:Scalar(db,tx,sql,character)!);
            retained.RequireRetainedHistoryTable(table,character,json);
        }
    }
    public void VerifyRetainedReadSnapshot(NpgsqlConnection db,NpgsqlTransaction tx,long account,long character)
    {
        HistoricalContext(db,tx,account,character);RequireRetainedHistory(db,tx,account,character);
    }
    private NativeProgressionBootstrap ReadRetainedBootstrap(long account,long character)
    {
        using var db=_data.OpenConnection();using var tx=ReadTransaction(db,account,character);
        RequireRetainedHistory(db,tx,account,character);
        var heroes=new List<NativeHeroSnapshot>();
        foreach(var row in Rows(db,tx,"SELECT revision,realm_schema,message::text,message_sha256,schema_sha256,catalog_sha256,source,updated_ms FROM native_hero_state WHERE character_id=$1 ORDER BY hero_id",character))
        {
            var doc=_heroes.ValidatePersisted(S(row,2),L(row,1),character,L(row,0),S(row,3),S(row,4),S(row,5),S(row,6),L(row,7));
            heroes.Add(new(character,doc,L(row,0),S(row,6),L(row,7)));
        }
        var inventory=Complete(Rows(db,tx,"SELECT revision,updated_ms FROM native_item_inventory WHERE character_id=$1",character));
        var items=new List<NativeItemDocument>();
        foreach(var row in Rows(db,tx,"SELECT revision,message::text,message_sha256,schema_sha256,catalog_sha256,source,updated_ms FROM native_item_state WHERE character_id=$1 ORDER BY item_id",character))
            items.Add(_items.ValidatePersistedInfo(S(row,1),character,L(row,0),S(row,2),S(row,3),S(row,4),S(row,5),L(row,6)));
        var cursor=new NativeProgressionCursor(Watermark(db,tx,"native_item_outbox",character),Watermark(db,tx,"native_hero_outbox",character));
        tx.Commit();return new(character,heroes.AsReadOnly(),new(character,L(inventory,0),items.AsReadOnly(),L(inventory,1),cursor.Item),cursor);
    }
    private NativeProgressionDeliveryBatch ReadRetainedDeliveryAfter(long account,long character,NativeProgressionCursor cursor,int limit)
    {
        if(cursor.Item<0 || cursor.Hero<0 || limit is <1 or >128)throw new ArgumentOutOfRangeException(nameof(cursor));
        if(_retainedItems is not null)
        {
            using var db=_data.OpenConnection();using var tx=ReadTransaction(db,account,character);
            RequireRetainedHistory(db,tx,account,character);
            var snapshot=_retainedItems.Verify(db,tx,account,character);
            var hero=Watermark(db,tx,"native_hero_outbox",character);
            if(cursor.Hero!=hero || cursor.Item<snapshot.HistoricalCursor || cursor.Item>snapshot.Cursor ||
                cursor.Item!=snapshot.HistoricalCursor && !snapshot.Events.Any(e=>e.Id==cursor.Item))
                throw new NativeRetainedHistoryUnavailableException("Exact retained bootstrap or delivered continuation cursor required");
            var events=snapshot.Events.Where(e=>e.Id>cursor.Item).Take(limit).Select(e=>new NativeProgressionDeliveryEvent(e.OperationKey,e.CreatedMs,e,null,null)).ToList();
            var after=new NativeProgressionCursor(events.LastOrDefault()?.Items?.Id??cursor.Item,hero);
            tx.Commit();return new(cursor,after,events.AsReadOnly());
        }
        var frozen=ReadRetainedBootstrap(account,character);
        if(cursor!=frozen.Cursor)throw new NativeRetainedHistoryUnavailableException("Recovered historical notifications require fresh bootstrap; original rule replay remains unadmitted");
        return new(cursor,cursor,new List<NativeProgressionDeliveryEvent>().AsReadOnly());
    }
}
public sealed class NativeRetainedHistoryUnavailableException(string message):InvalidOperationException(message);
