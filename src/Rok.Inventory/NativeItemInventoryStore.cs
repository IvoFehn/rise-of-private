using System.Collections.ObjectModel;
using System.Data;
using System.Globalization;
using System.Text.RegularExpressions;
using Npgsql;
using NpgsqlTypes;

namespace Rok.Inventory;

/// <summary>Owned durable original item documents. Only explicit fixture writes
/// are exposed until gameplay consumption/reward and native notification gates.</summary>
public sealed class NativeItemInventoryStore:IDisposable
{
    private readonly NpgsqlDataSource _data;private readonly NativeItemDocumentCodec _codec;private readonly string _sql,_checksum;
    public NativeItemInventoryStore(string connection,NativeItemDocumentCodec codec)
    {
        var config=new NpgsqlConnectionStringBuilder(connection);
        if(config.Host!="127.0.0.1" || string.IsNullOrWhiteSpace(config.Password))throw new ArgumentException("Authenticated loopback item storage required");
        _data=NpgsqlDataSource.Create(config.ToString());_codec=codec;
        using var stream=typeof(NativeItemInventoryStore).Assembly.GetManifestResourceStream("Rok.Inventory.Migrations.008_native_item_inventory.sql")!;using var reader=new StreamReader(stream);_sql=reader.ReadToEnd();_checksum=NativeItemDocumentCodec.Hash(_sql);
    }
    public void Dispose()=>_data.Dispose();
    public void Initialize()
    {
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();Scalar(db,tx,"SELECT pg_advisory_xact_lock(726510008)");
        var installed=Scalar(db,tx,"SELECT checksum FROM schema_revisions WHERE revision=8") as string;
        if(installed is null){Execute(db,tx,_sql);Execute(db,tx,"INSERT INTO schema_revisions(revision,checksum) VALUES(8,$1)",_checksum);}
        else if(installed!=_checksum)throw new InvalidOperationException("Item schema revision8 differs; explicit migration required");
        tx.Commit();
    }
    public NativeItemInventorySnapshot Read(long account,long character)
    {
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction(IsolationLevel.RepeatableRead);Execute(db,tx,"SET TRANSACTION READ ONLY");Installed(db,tx);Own(db,tx,account,character,false);
        long revision=0,updated=0;
        using(var cmd=Command(db,tx,"SELECT revision,updated_ms FROM native_item_inventory WHERE character_id=$1",character))using(var r=cmd.ExecuteReader())if(r.Read()){revision=r.GetInt64(0);updated=r.GetInt64(1);}
        var items=new List<NativeItemDocument>();
        using(var cmd=Command(db,tx,"SELECT item_id,revision,item_count,expire_raw,message::text,message_sha256,schema_sha256,catalog_sha256,source,updated_ms FROM native_item_state WHERE character_id=$1 ORDER BY item_id",character))
        using(var r=cmd.ExecuteReader())while(r.Read())
        {
            var item=_codec.ValidatePersistedInfo(r.GetString(4),character,r.GetInt64(1),r.GetString(5),r.GetString(6),r.GetString(7),r.GetString(8),r.GetInt64(9));var expiry=r.IsDBNull(3)?(long?)null:r.GetInt64(3);
            if(item.Id!=r.GetInt32(0) || r.GetInt64(1)>revision || item.Count!=r.GetInt64(2) || item.Expire!=expiry || item.Sha256!=r.GetString(5) || _codec.CatalogSha256!=r.GetString(7))throw new InvalidDataException("Persisted original item aggregate/metadata differs");
            items.Add(item);
        }
        // Same repeatable-read snapshot as the item rows. A reconnect must not
        // replay historical absolute events over a newer complete inventory.
        var cursor=Scalar(db,tx,"SELECT coalesce(max(id),0) FROM native_item_outbox WHERE character_id=$1",character) as long? ??0;
        tx.Commit();return new(character,revision,items.AsReadOnly(),updated,cursor);
    }
    public NativeItemOutboxEvent[] ReadEventsAfter(long account,long character,long cursor,int limit=64)
    {
        if(cursor<0 || limit is <1 or >128)throw new ArgumentOutOfRangeException(nameof(cursor));
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction(IsolationLevel.RepeatableRead);Execute(db,tx,"SET TRANSACTION READ ONLY");Installed(db,tx);Own(db,tx,account,character,false);
        var result=new List<NativeItemOutboxEvent>();
        using(var cmd=Command(db,tx,"""
            SELECT e.id,e.revision,e.items::text,e.message_sha256,e.operation_key,e.created_ms,
                   o.fingerprint,o.revision,o.result_items::text,o.result_sha256,o.source,o.committed_ms
            FROM native_item_outbox e JOIN native_item_operations o USING(character_id,operation_key)
            WHERE e.character_id=$1 AND e.id>$2 ORDER BY e.id LIMIT $3
            """,character,cursor,limit))
        using(var r=cmd.ExecuteReader())while(r.Read())
        {
            var items=_codec.ValidateList(r.GetString(2),false);var canonical=_codec.CanonicalList(items);var hash=NativeItemDocumentCodec.Hash(canonical);var revision=r.GetInt64(1);
            var operationItems=_codec.ValidateList(r.GetString(8),false);
            _codec.RequireFixtureEventOrigin(character,r.GetString(4),r.GetInt64(0),revision,hash,r.GetString(6),r.GetInt64(5));
            if(r.GetInt64(0)<=cursor || revision<=0 || hash!=r.GetString(3) || revision!=r.GetInt64(7) || canonical!=_codec.CanonicalList(operationItems) || hash!=r.GetString(9) || r.GetString(10)!="fixture-only" || r.GetInt64(5)!=r.GetInt64(11))
                throw new InvalidDataException("Persisted item event/operation checksum or ordering differs");
            result.Add(new(r.GetInt64(0),revision,items,r.GetString(4),r.GetInt64(5)));cursor=r.GetInt64(0);
        }
        tx.Commit();return result.ToArray();
    }
    public Dictionary<string,object?> ProtocolList(NativeItemInventorySnapshot snapshot)=>new(){["List"]=snapshot.Items.Select(_codec.ProtocolFields).ToArray()};
    public NativeItemFixtureResult WriteFixtureBatch(long account,long character,string operationKey,string itemsJson,long expectedRevision,Action? beforeCommit=null)
    {
        if(expectedRevision<0 || !Regex.IsMatch(operationKey,"^[A-Za-z0-9_.:-]{1,128}$",RegexOptions.CultureInvariant))throw new ArgumentException("Explicit valid item fixture operation required");
        var items=_codec.ValidateList(itemsJson,false);var canonical=_codec.CanonicalList(items);var hash=NativeItemDocumentCodec.Hash(canonical);
        var fingerprint=NativeItemDocumentCodec.Hash(string.Join(':',expectedRevision.ToString(CultureInfo.InvariantCulture),hash,_codec.SchemaSha256,_codec.CatalogSha256,"fixture-only"));
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();Installed(db,tx);Own(db,tx,account,character,true);
        using(var cmd=Command(db,tx,"SELECT fingerprint,revision,result_items::text,result_sha256 FROM native_item_operations WHERE character_id=$1 AND operation_key=$2",character,operationKey))
        using(var r=cmd.ExecuteReader())if(r.Read())
        {
            if(r.GetString(0)!=fingerprint)throw new NativeItemOperationConflictException();
            var replay=_codec.ValidateList(r.GetString(2),false);
            if(NativeItemDocumentCodec.Hash(_codec.CanonicalList(replay))!=r.GetString(3))throw new InvalidDataException("Persisted item replay checksum differs");
            var result=new NativeItemFixtureResult("replayed",r.GetInt64(1),replay);r.Close();tx.Commit();return result;
        }
        var current=Scalar(db,tx,"SELECT revision FROM native_item_inventory WHERE character_id=$1",character) as long? ??0;
        if(current!=expectedRevision)throw new NativeItemRevisionConflictException();
        var revision=checked(current+1);var now=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        Execute(db,tx,"INSERT INTO native_item_inventory VALUES($1,$2,$3) ON CONFLICT(character_id) DO UPDATE SET revision=excluded.revision,updated_ms=excluded.updated_ms",character,revision,now);
        foreach(var item in items)
            Execute(db,tx,"""
                INSERT INTO native_item_state(character_id,item_id,revision,item_count,expire_raw,message,message_sha256,schema_sha256,catalog_sha256,source,updated_ms)
                VALUES($1,$2,$3,$4,$5,$6::jsonb,$7,$8,$9,'fixture-only',$10)
                ON CONFLICT(character_id,item_id) DO UPDATE SET revision=excluded.revision,item_count=excluded.item_count,expire_raw=excluded.expire_raw,
                message=excluded.message,message_sha256=excluded.message_sha256,schema_sha256=excluded.schema_sha256,catalog_sha256=excluded.catalog_sha256,source=excluded.source,updated_ms=excluded.updated_ms
                """,character,item.Id,revision,item.Count,item.Expire.HasValue?item.Expire.Value:new NpgsqlParameter(){NpgsqlDbType=NpgsqlDbType.Bigint,Value=DBNull.Value},item.Json,item.Sha256,_codec.SchemaSha256,_codec.CatalogSha256,now);
        Execute(db,tx,"INSERT INTO native_item_operations VALUES($1,$2,$3,$4,$5::jsonb,$6,'fixture-only',$7)",character,operationKey,fingerprint,revision,canonical,hash,now);
        Execute(db,tx,"INSERT INTO native_item_outbox(character_id,operation_key,revision,items,message_sha256,created_ms) VALUES($1,$2,$3,$4::jsonb,$5,$6)",character,operationKey,revision,canonical,hash,now);
        Execute(db,tx,"INSERT INTO actions(character_id,kind,detail) VALUES($1,'native_item_fixture_batch',$2)",character,operationKey+":"+revision.ToString(CultureInfo.InvariantCulture));
        beforeCommit?.Invoke();tx.Commit();return new("applied",revision,items);
    }
    private void Installed(NpgsqlConnection db,NpgsqlTransaction tx)
    {if(Scalar(db,tx,"SELECT checksum FROM schema_revisions WHERE revision=8") as string!=_checksum)throw new InvalidOperationException("Verified original item schema8 required");}
    private static void Own(NpgsqlConnection db,NpgsqlTransaction tx,long account,long character,bool locked)
    {if(account<1 || character<1 || Scalar(db,tx,"SELECT id FROM characters WHERE id=$1 AND account_id=$2"+(locked?" FOR UPDATE":""),character,account) is not long)throw new UnauthorizedAccessException("Foreign item inventory requested");}
    private static NpgsqlCommand Command(NpgsqlConnection db,NpgsqlTransaction? tx,string sql,params object[] args)
    {
        var c=new NpgsqlCommand(sql,db,tx);foreach(var arg in args)if(arg is NpgsqlParameter parameter)c.Parameters.Add(parameter);else c.Parameters.AddWithValue(arg);return c;
    }
    private static object? Scalar(NpgsqlConnection db,NpgsqlTransaction? tx,string sql,params object[] args){using var c=Command(db,tx,sql,args);return c.ExecuteScalar();}
    private static int Execute(NpgsqlConnection db,NpgsqlTransaction? tx,string sql,params object[] args){using var c=Command(db,tx,sql,args);return c.ExecuteNonQuery();}
}
public sealed record NativeItemInventorySnapshot(long CharacterId,long Revision,ReadOnlyCollection<NativeItemDocument> Items,long UpdatedMs,long OutboxCursor=0);
public sealed record NativeItemOutboxEvent(long Id,long Revision,ReadOnlyCollection<NativeItemDocument> Items,string OperationKey,long CreatedMs);
public sealed record NativeItemFixtureResult(string Status,long Revision,ReadOnlyCollection<NativeItemDocument> Items);
public sealed class NativeItemRevisionConflictException():Exception("Stored item inventory revision changed");
public sealed class NativeItemOperationConflictException():Exception("Item operation key already has different parameters");
