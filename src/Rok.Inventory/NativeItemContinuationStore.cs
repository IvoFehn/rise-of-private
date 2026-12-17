using System.Collections.ObjectModel;
using System.Data;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Npgsql;
using Rok.ProtocolInputs;

namespace Rok.Inventory;

// Transaction-bound continuation of the exact restored inventory. There is one
// authoritative inventory and one outbox. A caller must admit the gameplay rule
// and change its target within the SAME transaction before Commit returns.
// This class deliberately has no connection-owning Apply/Commit method.
public sealed class NativeItemContinuationStore
{
    public const string Source="native-item-continuation-v1";
    private static readonly string[] ItemTables=["native_item_state","native_item_inventory","native_item_operations","native_item_outbox"];
    private readonly NativeItemDocumentCodec _codec;
    private readonly VerifiedRestoredDocuments _baseline;
    private readonly NativeItemContinuationRule _rule;
    private readonly NativeItemContinuationSnapshotRule _snapshotRule;
    private readonly NativeItemContinuationRuleScope? _ruleScope;
    private readonly string _sql;
    private readonly VerifiedNativeTrainingCountHistoryAdmission? _trainingCountHistory;
    public string MigrationChecksum {get;}
    public bool IsBoundTo(VerifiedRestoredDocuments baseline)=>ReferenceEquals(_baseline,baseline);
    public NativeItemContinuationStore(NativeItemDocumentCodec codec,VerifiedRestoredDocuments baseline,NativeItemContinuationRule rule,NativeItemContinuationSnapshotRule snapshotRule)
        :this(codec,baseline,rule,snapshotRule,null) { }
    public NativeItemContinuationStore(NativeItemDocumentCodec codec,VerifiedRestoredDocuments baseline,NativeItemContinuationRule rule,NativeItemContinuationSnapshotRule snapshotRule,NativeItemContinuationRuleScope? ruleScope)
        :this(codec,baseline,rule,snapshotRule,ruleScope,null) { }
    public NativeItemContinuationStore(NativeItemDocumentCodec codec,VerifiedRestoredDocuments baseline,NativeItemContinuationRule rule,NativeItemContinuationSnapshotRule snapshotRule,NativeItemContinuationRuleScope? ruleScope,VerifiedNativeTrainingCountHistoryAdmission? trainingCountHistory)
    {
        _trainingCountHistory=trainingCountHistory;
        _ruleScope=ruleScope;
        _codec=codec;_baseline=baseline;_rule=rule??throw new ArgumentNullException(nameof(rule));
        _snapshotRule=snapshotRule??throw new ArgumentNullException(nameof(snapshotRule));
        using var stream=typeof(NativeItemContinuationStore).Assembly.GetManifestResourceStream("Rok.Inventory.Migrations.018_native_item_continuation.sql")!;
        using var reader=new StreamReader(stream);_sql=reader.ReadToEnd();MigrationChecksum=NativeItemDocumentCodec.Hash(_sql);
    }
    public void Initialize(NpgsqlConnection db,NpgsqlTransaction tx)
    {
        CheckTransaction(db,tx);Exec(db,tx,"SET LOCAL timezone='Europe/Berlin'");Scalar(db,tx,"SELECT pg_advisory_xact_lock(726510018)");
        // All preceding migration records must still match the immutable export.
        var old=Rows(db,tx,"SELECT to_jsonb(t)::text FROM schema_revisions t WHERE revision<>18");
        old=old.Where(r=>!VerifiedNativeAdditiveMigrations.IsTechnique(r.GetProperty("revision").GetInt64(),r.GetProperty("checksum").GetString()!) &&
            !(_trainingCountHistory?.IsTrainingCount(r.GetProperty("revision").GetInt64(),r.GetProperty("checksum").GetString()!) ?? false)).ToList();
        _baseline.RequireRetainedHistoryTable("schema_revisions",1,JsonSerializer.Serialize(old));
        var checksum=Scalar(db,tx,"SELECT checksum FROM schema_revisions WHERE revision=18") as string;
        if(checksum is null)
        {
            Exec(db,tx,_sql);Exec(db,tx,"INSERT INTO schema_revisions(revision,checksum) VALUES(18,$1)",MigrationChecksum);
        }
        else if(checksum!=MigrationChecksum)throw new InvalidDataException("Inventory continuation migration differs");
    }
    public bool ReplacesRetainedComparison(string table)=>ItemTables.Contains(table,StringComparer.Ordinal) || table=="schema_revisions";

    public NativeItemContinuationSnapshot Verify(NpgsqlConnection db,NpgsqlTransaction tx,long account,long character)
    {
        // Opt-in measurements for the observed native item-use latency. This
        // retains every history/rule/state check and emits no player payload.
        var timing=Environment.GetEnvironmentVariable("ROK_NATIVE_INVENTORY_TIMING")=="1";
        var started=timing?System.Diagnostics.Stopwatch.GetTimestamp():0;
        long ruleTicks=0;
        CheckTransaction(db,tx);
        // local-new-role-inventory-v1 (docs/local-rules/new-character.md): roles created after the export (own rule
        // new-character-v1) have no retained baseline. Their inventory starts EMPTY at revision 0 and grows only through the
        // same verified continuation journal (first command PreviousRevision 0 -> revision 1); every record is replayed
        // against the original rules exactly like for retained roles, and the replayed state must equal all item tables.
        var retained=_baseline.IsRetainedCharacter(character);
        if(retained)_baseline.RequireRetainedOwner(account,character);
        Own(db,tx,account,character,false);
        Exec(db,tx,"SET LOCAL timezone='Europe/Berlin'");
        if(Scalar(db,tx,"SELECT checksum FROM schema_revisions WHERE revision=18") as string!=MigrationChecksum)
            throw new InvalidDataException("Verified inventory continuation migration required");
        Dictionary<string,List<JsonObject>> expected;JsonObject inventory;
        if(retained)
        {
            var old=Rows(db,tx,"SELECT to_jsonb(t)::text FROM schema_revisions t WHERE revision<>18");
            old=old.Where(r=>!VerifiedNativeAdditiveMigrations.IsTechnique(r.GetProperty("revision").GetInt64(),r.GetProperty("checksum").GetString()!) &&
                !(_trainingCountHistory?.IsTrainingCount(r.GetProperty("revision").GetInt64(),r.GetProperty("checksum").GetString()!) ?? false)).ToList();
            _baseline.RequireRetainedHistoryTable("schema_revisions",character,JsonSerializer.Serialize(old));
            expected=ItemTables.ToDictionary(t=>t,t=>_baseline.RetainedHistoryRows(t,character).Select(r=>JsonNode.Parse(r.GetRawText())!.AsObject()).ToList(),StringComparer.Ordinal);
            inventory=expected["native_item_inventory"].Single();
        }
        else
        {
            expected=ItemTables.ToDictionary(t=>t,_=>new List<JsonObject>(),StringComparer.Ordinal);
            inventory=new JsonObject{["character_id"]=character,["revision"]=0L,["updated_ms"]=0L};
        }
        var states=expected["native_item_state"].ToDictionary(r=>Int(r,"item_id"));
        var events=new List<NativeItemOutboxEvent>();
        var oldCursor=expected["native_item_outbox"].Select(r=>Long(r,"id")).DefaultIfEmpty(0).Max();
        var cursor=oldCursor;
        var records=Rows(db,tx,"SELECT to_jsonb(t)::text FROM native_item_continuations t WHERE character_id=$1 ORDER BY revision",character);
        // A fresh scope covers only the read-only rule pass, never Write,
        // snapshot verification, another call, or another transaction.
        using(var ruleScope=_ruleScope?.Invoke(db,tx,account,character))
        foreach(var record in records)
        {
            var raw=record.GetProperty("command");
            var command=raw.Deserialize<NativeItemContinuationCommand>()??throw new InvalidDataException("Missing continuation command");
            var canonical=Canonical(JsonSerializer.SerializeToElement(command));
            if(canonical!=Canonical(raw) || Hash(canonical)!=record.GetProperty("command_sha256").GetString())
                throw new InvalidDataException("Continuation command shape/hash differs");
            var revision=checked(Long(inventory,"revision")+1);
            if(command.AccountId!=account || command.CharacterId!=character || command.PreviousRevision!=revision-1 ||
                record.GetProperty("character_id").GetInt64()!=character || record.GetProperty("revision").GetInt64()!=revision ||
                record.GetProperty("operation_key").GetString()!=command.OperationKey || command.CommittedMs<Long(inventory,"updated_ms"))
                throw new InvalidDataException("Continuation identity/revision/time differs");
            RequireCommand(command);
            var ruleStarted=timing?System.Diagnostics.Stopwatch.GetTimestamp():0;
            _rule(db,tx,command); // Original rule AND target proof, not just a hash.
            if(timing)ruleTicks+=System.Diagnostics.Stopwatch.GetTimestamp()-ruleStarted;
            var changed=Compute(states,command,revision);
            foreach(var row in changed.Rows)states[Int(row,"item_id")]=row;
            var itemsJson=_codec.CanonicalList(changed.Documents);
            var itemsHash=Hash(itemsJson);
            var eventId=record.GetProperty("item_event_id").GetInt64();
            if(eventId<=cursor)throw new InvalidDataException("Continuation event ordering differs");
            var op=new JsonObject
            {
                ["character_id"]=character,["operation_key"]=command.OperationKey,["fingerprint"]=Hash(canonical),
                ["revision"]=revision,["result_items"]=JsonNode.Parse(itemsJson),["result_sha256"]=itemsHash,
                ["source"]=Source,["committed_ms"]=command.CommittedMs
            };
            var evt=new JsonObject
            {
                ["id"]=eventId,["character_id"]=character,["operation_key"]=command.OperationKey,
                ["revision"]=revision,["items"]=JsonNode.Parse(itemsJson),["message_sha256"]=itemsHash,["created_ms"]=command.CommittedMs
            };
            expected["native_item_operations"].Add(op);expected["native_item_outbox"].Add(evt);
            inventory["revision"]=revision;inventory["updated_ms"]=command.CommittedMs;
            events.Add(new(eventId,revision,changed.Documents,command.OperationKey,command.CommittedMs));cursor=eventId;
        }
        // Completeness is a snapshot property, including an empty journal.
        _snapshotRule(db,tx,account,character);
        expected["native_item_state"]=states.Values.ToList();
        if(!retained)expected["native_item_inventory"]=Long(inventory,"revision")>0?[inventory]:[];
        foreach(var table in ItemTables)
        {
            var actual=Rows(db,tx,"SELECT to_jsonb(t)::text FROM "+table+" t WHERE character_id=$1",character).Select(Canonical).Order(StringComparer.Ordinal);
            var wanted=expected[table].Select(r=>Canonical(JsonSerializer.SerializeToElement(r))).Order(StringComparer.Ordinal);
            if(!wanted.SequenceEqual(actual,StringComparer.Ordinal))throw new InvalidDataException("Inventory continuation state/history differs: "+table);
        }
        if(timing)
            Console.WriteLine("NATIVE_ITEM_VERIFY_TIMING="+JsonSerializer.Serialize(new {
                passed=true,records=records.Count,
                elapsedMs=System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds,
                ruleMs=ruleTicks*1000.0/System.Diagnostics.Stopwatch.Frequency
            }));
        return new(Long(inventory,"revision"),oldCursor,cursor,events.AsReadOnly());
    }

    // The caller holds the character lock before locking its gameplay target.
    // Re-acquiring the same row lock is harmless and prevents accidental unlocked
    // use by another shared mechanism. No socket I/O occurs in this transaction.
    public NativeItemContinuationResult Write(NpgsqlConnection db,NpgsqlTransaction tx,NativeItemContinuationCommand command,Action updateTarget)
    {
        ArgumentNullException.ThrowIfNull(updateTarget);
        CheckTransaction(db,tx);RequireCommand(command);
        Own(db,tx,command.AccountId,command.CharacterId,true);
        var before=Verify(db,tx,command.AccountId,command.CharacterId);
        var canonical=Canonical(JsonSerializer.SerializeToElement(command));
        var hash=Hash(canonical);
        var previous=Rows(db,tx,"SELECT to_jsonb(t)::text FROM native_item_continuations t WHERE character_id=$1 AND operation_key=$2",command.CharacterId,command.OperationKey);
        if(previous.Count>0)
        {
            var row=previous.Single();
            if(row.GetProperty("command_sha256").GetString()!=hash)throw new NativeItemOperationConflictException();
            return new(row.GetProperty("revision").GetInt64(),row.GetProperty("item_event_id").GetInt64(),true);
        }
        if(before.Revision!=command.PreviousRevision)throw new NativeItemRevisionConflictException();
        if(Scalar(db,tx,"SELECT EXISTS(SELECT 1 FROM native_item_operations WHERE character_id=$1 AND operation_key=$2)",command.CharacterId,command.OperationKey) is true)
            throw new NativeItemOperationConflictException();
        var states=Rows(db,tx,"SELECT to_jsonb(t)::text FROM native_item_state t WHERE character_id=$1",command.CharacterId)
            .Select(r=>JsonNode.Parse(r.GetRawText())!.AsObject()).ToDictionary(r=>Int(r,"item_id"));
        var revision=checked(before.Revision+1);
        var changed=Compute(states,command,revision); // Validate every item before writing any.
        var itemsJson=_codec.CanonicalList(changed.Documents);var itemsHash=Hash(itemsJson);
        // A new role's first continuation creates its inventory row (revision 0 -> 1); retained roles always have one.
        if(before.Revision==0)Exec(db,tx,"INSERT INTO native_item_inventory(character_id,revision,updated_ms) VALUES($1,$2,$3)",command.CharacterId,revision,command.CommittedMs);
        else Exec(db,tx,"UPDATE native_item_inventory SET revision=$2,updated_ms=$3 WHERE character_id=$1",command.CharacterId,revision,command.CommittedMs);
        foreach(var item in changed.Documents)
            Exec(db,tx,"""
                INSERT INTO native_item_state(character_id,item_id,revision,item_count,expire_raw,message,message_sha256,schema_sha256,catalog_sha256,source,updated_ms)
                VALUES($1,$2,$3,$4,NULL,$5::jsonb,$6,$7,$8,$9,$10)
                ON CONFLICT(character_id,item_id) DO UPDATE SET revision=excluded.revision,item_count=excluded.item_count,
                expire_raw=NULL,message=excluded.message,message_sha256=excluded.message_sha256,schema_sha256=excluded.schema_sha256,
                catalog_sha256=excluded.catalog_sha256,source=excluded.source,updated_ms=excluded.updated_ms
                """,command.CharacterId,item.Id,revision,item.Count,item.Json,item.Sha256,_codec.SchemaSha256,_codec.CatalogSha256,Source,command.CommittedMs);
        Exec(db,tx,"INSERT INTO native_item_operations VALUES($1,$2,$3,$4,$5::jsonb,$6,$7,$8)",
            command.CharacterId,command.OperationKey,hash,revision,itemsJson,itemsHash,Source,command.CommittedMs);
        var eventId=(long)Scalar(db,tx,"INSERT INTO native_item_outbox(character_id,operation_key,revision,items,message_sha256,created_ms) VALUES($1,$2,$3,$4::jsonb,$5,$6) RETURNING id",
            command.CharacterId,command.OperationKey,revision,itemsJson,itemsHash,command.CommittedMs)!;
        Exec(db,tx,"INSERT INTO native_item_continuations VALUES($1,$2,$3,$4::jsonb,$5,$6)",command.CharacterId,command.OperationKey,revision,canonical,hash,eventId);
        updateTarget();
        Verify(db,tx,command.AccountId,command.CharacterId);
        return new(revision,eventId,false);
    }
    private (List<JsonObject> Rows,ReadOnlyCollection<NativeItemDocument> Documents) Compute(Dictionary<int,JsonObject> states,NativeItemContinuationCommand command,long revision)
    {
        var rows=new List<JsonObject>();var documents=new List<NativeItemDocument>();
        foreach(var delta in command.Changes)
        {
            var exists=states.TryGetValue(delta.Id,out var old);
            var count=exists?Long(old!,"item_count"):0;
            if(count!=delta.Before || exists && old!["expire_raw"] is not null)
                throw new InvalidDataException("Continuation prior count differs or expiry policy is unknown");
            var document=_codec.ValidateInfo(JsonSerializer.Serialize(new{Id=delta.Id,Cnt=delta.After}));
            documents.Add(document);
            rows.Add(new()
            {
                ["character_id"]=command.CharacterId,["item_id"]=delta.Id,["revision"]=revision,["item_count"]=document.Count,
                ["expire_raw"]=null,["message"]=JsonNode.Parse(document.Json),["message_sha256"]=document.Sha256,
                ["schema_sha256"]=_codec.SchemaSha256,["catalog_sha256"]=_codec.CatalogSha256,["source"]=Source,["updated_ms"]=command.CommittedMs
            });
        }
        return(rows,documents.AsReadOnly());
    }
    private void RequireCommand(NativeItemContinuationCommand command)
    {
        if(command.AccountId<=0 || command.CharacterId<=0 || command.PreviousRevision<0 || command.CommittedMs<0 ||
            !Regex.IsMatch(command.OperationKey??"","^[A-Za-z0-9_.:-]{1,128}$") ||
            string.IsNullOrWhiteSpace(command.Kind) || command.Terms.ValueKind!=JsonValueKind.Object ||
            command.SchemaSha256!=_codec.SchemaSha256 || command.CatalogSha256!=_codec.CatalogSha256 ||
            command.Changes is null || command.Changes.Length is <1 or >8857 ||
            !command.Changes.Select(c=>c.Id).SequenceEqual(command.Changes.Select(c=>c.Id).Distinct().Order()) ||
            command.Changes.Any(c=>c.Id<=0 || c.Before<0 || c.After<0 || c.Before==c.After))
            throw new InvalidDataException("Exact canonical item continuation command required");
    }
    public NativeItemContinuationCommand Command(long account,long character,string key,long revision,long now,string kind,NativeItemCountChange[] changes,JsonElement terms)
        =>new(account,character,key,revision,now,kind,changes,terms,_codec.SchemaSha256,_codec.CatalogSha256);
    public static string Canonical(JsonElement value)
    {
        using var stream=new MemoryStream();
        using(var writer=new Utf8JsonWriter(stream))Write(writer,value);
        return System.Text.Encoding.UTF8.GetString(stream.ToArray());
        static void Write(Utf8JsonWriter writer,JsonElement value)
        {
            if(value.ValueKind==JsonValueKind.Object)
            {
                var fields=value.EnumerateObject().OrderBy(p=>p.Name,StringComparer.Ordinal).ToArray();
                if(fields.Select(p=>p.Name).Distinct(StringComparer.Ordinal).Count()!=fields.Length)throw new InvalidDataException("Duplicate JSON field");
                writer.WriteStartObject();foreach(var f in fields){writer.WritePropertyName(f.Name);Write(writer,f.Value);}writer.WriteEndObject();
            }
            else if(value.ValueKind==JsonValueKind.Array){writer.WriteStartArray();foreach(var item in value.EnumerateArray())Write(writer,item);writer.WriteEndArray();}
            else value.WriteTo(writer);
        }
    }
    private static long Long(JsonObject row,string key)=>row[key]!.GetValue<long>();
    private static int Int(JsonObject row,string key)=>row[key]!.GetValue<int>();
    private static string Hash(string text)=>NativeItemDocumentCodec.Hash(text);
    private static void CheckTransaction(NpgsqlConnection db,NpgsqlTransaction tx)
    {
        if(db.State!=ConnectionState.Open || tx.Connection!=db)throw new InvalidOperationException("Same live item/target transaction required");
        var c=new NpgsqlConnectionStringBuilder(db.ConnectionString);
        if(c.Host!="127.0.0.1" || c.Port!=15432 || !Regex.IsMatch(c.Database??"","^rok_dgwt_[a-f0-9]{32}$"))
            throw new InvalidOperationException("Owned loopback database required");
    }
    private static void Own(NpgsqlConnection db,NpgsqlTransaction tx,long account,long character,bool locked)
    {
        if(Scalar(db,tx,"SELECT id FROM characters WHERE id=$1 AND account_id=$2"+(locked?" FOR UPDATE":""),character,account) is not long)
            throw new UnauthorizedAccessException("Foreign continuation character");
    }
    private static NpgsqlCommand Cmd(NpgsqlConnection db,NpgsqlTransaction tx,string sql,params object[] args)
    {var c=new NpgsqlCommand(sql,db,tx);foreach(var v in args)c.Parameters.AddWithValue(v);return c;}
    private static object? Scalar(NpgsqlConnection db,NpgsqlTransaction tx,string sql,params object[] args)
    {using var c=Cmd(db,tx,sql,args);return c.ExecuteScalar();}
    private static int Exec(NpgsqlConnection db,NpgsqlTransaction tx,string sql,params object[] args)
    {using var c=Cmd(db,tx,sql,args);return c.ExecuteNonQuery();}
    private static List<JsonElement> Rows(NpgsqlConnection db,NpgsqlTransaction tx,string sql,params object[] args)
    {
        using var c=Cmd(db,tx,sql,args);using var reader=c.ExecuteReader();var rows=new List<JsonElement>();
        while(reader.Read()){using var d=JsonDocument.Parse(reader.GetString(0));rows.Add(d.RootElement.Clone());}return rows;
    }
}
public delegate void NativeItemContinuationSnapshotRule(NpgsqlConnection db,NpgsqlTransaction tx,long account,long character);
public delegate void NativeItemContinuationRule(NpgsqlConnection db,NpgsqlTransaction tx,NativeItemContinuationCommand command);
public sealed record NativeItemCountChange(int Id,long Before,long After);
public sealed record NativeItemContinuationCommand(long AccountId,long CharacterId,string OperationKey,long PreviousRevision,long CommittedMs,
    string Kind,NativeItemCountChange[] Changes,JsonElement Terms,string SchemaSha256,string CatalogSha256);
public sealed record NativeItemContinuationResult(long Revision,long ItemEventId,bool Replayed);
public sealed record NativeItemContinuationSnapshot(long Revision,long HistoricalCursor,long Cursor,ReadOnlyCollection<NativeItemOutboxEvent> Events);

public delegate IDisposable NativeItemContinuationRuleScope(NpgsqlConnection db,NpgsqlTransaction tx,long account,long character);
