using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Npgsql;

namespace Rok.Persistence;

// Storage foundation for full original documents. Writes are explicit fixtures
// and legacy-test imports; no network endpoint or paid progression uses this API.
public sealed class NativeHeroStateStore:IDisposable
{
    private readonly NpgsqlDataSource _data;
    private readonly NativeHeroDocumentCodec _codec;
    private readonly string _migrationSql,_migrationHash;
    public NativeHeroStateStore(string connection,NativeHeroDocumentCodec codec)
    {
        var config=new NpgsqlConnectionStringBuilder(connection);
        if(config.Host!="127.0.0.1" || string.IsNullOrWhiteSpace(config.Password))throw new ArgumentException("Authenticated loopback hero storage required");
        _data=NpgsqlDataSource.Create(config.ToString());_codec=codec;
        using var stream=typeof(NativeHeroStateStore).Assembly.GetManifestResourceStream("Rok.Persistence.Migrations.007_native_hero_state.sql")!;
        using var reader=new StreamReader(stream);_migrationSql=reader.ReadToEnd();_migrationHash=Hash(_migrationSql);
    }
    public void Dispose()=>_data.Dispose();
    public Dictionary<string,object?> ProtocolFields(NativeHeroSnapshot snapshot)=>_codec.ProtocolFields(snapshot.Document);
    public void Initialize()
    {
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();
        Scalar(db,tx,"SELECT pg_advisory_xact_lock(726510007)");
        var installed=Scalar(db,tx,"SELECT checksum FROM schema_revisions WHERE revision=7") as string;
        if(installed is null){Execute(db,tx,_migrationSql);Execute(db,tx,"INSERT INTO schema_revisions(revision,checksum) VALUES(7,$1)",_migrationHash);}
        else if(installed!=_migrationHash)throw new InvalidOperationException("Hero schema revision changed; explicit migration required");
        tx.Commit();
    }
    public NativeHeroSnapshot[] Read(long account,long character)
    {
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction(IsolationLevel.RepeatableRead);
        Execute(db,tx,"SET TRANSACTION READ ONLY");EnsureInstalled(db,tx);Own(db,tx,account,character,false);
        var result=new List<NativeHeroSnapshot>();
        using(var cmd=Command(db,tx,"SELECT hero_id,revision,realm_schema,message::text,message_sha256,schema_sha256,catalog_sha256,source,updated_ms FROM native_hero_state WHERE character_id=$1 ORDER BY hero_id",character))
        using(var r=cmd.ExecuteReader())while(r.Read())result.Add(Snapshot(character,r));
        tx.Commit();return result.ToArray();
    }
    public NativeHeroSnapshotWrite WriteFixtureSnapshot(long account,long character,string operationKey,string heroJson,long realmSchema,long expectedRevision,string source,Action? beforeCommit=null)
    {
        if(expectedRevision<0 || !Regex.IsMatch(operationKey,"^[A-Za-z0-9_.:-]{1,128}$",RegexOptions.CultureInvariant) || source is not ("legacy-native-fixture-import" or "fixture-only"))throw new ArgumentException("Explicit valid hero import/fixture operation required");
        var doc=_codec.Validate(heroJson,realmSchema);
        var fingerprint=Hash(string.Join(":",doc.HeroId.ToString(CultureInfo.InvariantCulture),realmSchema.ToString(CultureInfo.InvariantCulture),expectedRevision.ToString(CultureInfo.InvariantCulture),doc.Sha256,source));
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();EnsureInstalled(db,tx);Own(db,tx,account,character,true);
        using(var prior=Command(db,tx,"SELECT fingerprint,hero_id,revision,realm_schema,result_message::text,result_sha256,source,committed_ms FROM native_hero_operations WHERE character_id=$1 AND operation_key=$2",character,operationKey))
        using(var r=prior.ExecuteReader())
        {
            if(r.Read())
            {
                if(r.GetString(0)!=fingerprint)throw new NativeHeroOperationConflictException();
                var result=_codec.Validate(r.GetString(4),r.GetInt64(3));
                if(result.HeroId!=r.GetInt32(1) || result.Sha256!=r.GetString(5))throw new InvalidDataException("Persisted hero replay checksum differs");
                var replay=new NativeHeroSnapshot(character,result,r.GetInt64(2),r.GetString(6),r.GetInt64(7));
                r.Close();tx.Commit();return new("replayed",replay);
            }
        }
        var current=Scalar(db,tx,"SELECT revision FROM native_hero_state WHERE character_id=$1 AND hero_id=$2",character,doc.HeroId) as long?;
        if((current??0)!=expectedRevision)throw new NativeHeroRevisionConflictException();
        var revision=checked(expectedRevision+1);var now=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        Execute(db,tx,"""
            INSERT INTO native_hero_state(character_id,hero_id,revision,realm_schema,message,message_sha256,schema_sha256,catalog_sha256,source,updated_ms)
            VALUES($1,$2,$3,$4,$5::jsonb,$6,$7,$8,$9,$10)
            ON CONFLICT(character_id,hero_id) DO UPDATE SET revision=excluded.revision,realm_schema=excluded.realm_schema,message=excluded.message,
            message_sha256=excluded.message_sha256,schema_sha256=excluded.schema_sha256,catalog_sha256=excluded.catalog_sha256,source=excluded.source,updated_ms=excluded.updated_ms
            """,character,doc.HeroId,revision,realmSchema,doc.Json,doc.Sha256,doc.SchemaSha256,doc.CatalogSha256,source,now);
        Execute(db,tx,"INSERT INTO native_hero_operations VALUES($1,$2,$3,$4,$5,$6,$7::jsonb,$8,$9,$10)",character,operationKey,fingerprint,doc.HeroId,revision,realmSchema,doc.Json,doc.Sha256,source,now);
        Execute(db,tx,"INSERT INTO native_hero_outbox(character_id,operation_key,hero_id,revision,message,message_sha256,created_ms) VALUES($1,$2,$3,$4,$5::jsonb,$6,$7)",character,operationKey,doc.HeroId,revision,doc.Json,doc.Sha256,now);
        Execute(db,tx,"INSERT INTO actions(character_id,kind,detail) VALUES($1,'native_hero_fixture_snapshot',$2)",character,operationKey+":"+revision.ToString(CultureInfo.InvariantCulture));
        beforeCommit?.Invoke();tx.Commit();return new("applied",new(character,doc,revision,source,now));
    }
    // First commander of a freshly initialized character, written inside the
    // caller's initialization transaction (own rule new-character-v1). The
    // caller commits; any existing hero of that character is a conflict.
    public NativeHeroSnapshot WriteInitialSnapshot(NpgsqlConnection db,NpgsqlTransaction tx,long account,long character,string operationKey,string heroJson,long realmSchema)
    {
        const string source="fixture-only";
        if(!Regex.IsMatch(operationKey,"^[A-Za-z0-9_.:-]{1,128}$",RegexOptions.CultureInvariant))throw new ArgumentException("Explicit valid initial hero operation required");
        var doc=_codec.Validate(heroJson,realmSchema);
        var fingerprint=Hash(string.Join(":",doc.HeroId.ToString(CultureInfo.InvariantCulture),realmSchema.ToString(CultureInfo.InvariantCulture),"0",doc.Sha256,source));
        EnsureInstalled(db,tx);Own(db,tx,account,character,true);
        if(Scalar(db,tx,"SELECT EXISTS(SELECT 1 FROM native_hero_state WHERE character_id=$1)",character) is true)throw new NativeHeroRevisionConflictException();
        var now=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        Execute(db,tx,"INSERT INTO native_hero_state(character_id,hero_id,revision,realm_schema,message,message_sha256,schema_sha256,catalog_sha256,source,updated_ms) VALUES($1,$2,1,$3,$4::jsonb,$5,$6,$7,$8,$9)",
            character,doc.HeroId,realmSchema,doc.Json,doc.Sha256,doc.SchemaSha256,doc.CatalogSha256,source,now);
        Execute(db,tx,"INSERT INTO native_hero_operations VALUES($1,$2,$3,$4,1,$5,$6::jsonb,$7,$8,$9)",character,operationKey,fingerprint,doc.HeroId,realmSchema,doc.Json,doc.Sha256,source,now);
        Execute(db,tx,"INSERT INTO native_hero_outbox(character_id,operation_key,hero_id,revision,message,message_sha256,created_ms) VALUES($1,$2,$3,1,$4::jsonb,$5,$6)",character,operationKey,doc.HeroId,doc.Json,doc.Sha256,now);
        Execute(db,tx,"INSERT INTO actions(character_id,kind,detail) VALUES($1,'native_hero_fixture_snapshot',$2)",character,operationKey+":1");
        return new(character,doc,1,source,now);
    }
    private NativeHeroSnapshot Snapshot(long character,NpgsqlDataReader r)
    {
        var doc=_codec.ValidatePersisted(r.GetString(3),r.GetInt64(2),character,r.GetInt64(1),r.GetString(4),r.GetString(5),r.GetString(6),r.GetString(7),r.GetInt64(8));
        if(doc.HeroId!=r.GetInt32(0) || doc.Sha256!=r.GetString(4) || doc.SchemaSha256!=r.GetString(5) || doc.CatalogSha256!=r.GetString(6))throw new InvalidDataException("Persisted hero document/catalog checksum differs");
        return new(character,doc,r.GetInt64(1),r.GetString(7),r.GetInt64(8));
    }
    private void EnsureInstalled(NpgsqlConnection db,NpgsqlTransaction tx)
    {if(Scalar(db,tx,"SELECT checksum FROM schema_revisions WHERE revision=7") as string!=_migrationHash)throw new InvalidOperationException("Verified hero schema revision7 required");}
    private static void Own(NpgsqlConnection db,NpgsqlTransaction tx,long account,long character,bool locked)
    {
        if(account<1 || character<1 || Scalar(db,tx,"SELECT id FROM characters WHERE id=$1 AND account_id=$2"+(locked?" FOR UPDATE":""),character,account) is not long)throw new UnauthorizedAccessException("Foreign owned hero state requested");
    }
    private static NpgsqlCommand Command(NpgsqlConnection db,NpgsqlTransaction? tx,string sql,params object[] args)
    {var c=new NpgsqlCommand(sql,db,tx);foreach(var a in args)c.Parameters.AddWithValue(a);return c;}
    private static object? Scalar(NpgsqlConnection db,NpgsqlTransaction? tx,string sql,params object[] args)
    {using var c=Command(db,tx,sql,args);return c.ExecuteScalar();}
    private static int Execute(NpgsqlConnection db,NpgsqlTransaction? tx,string sql,params object[] args)
    {using var c=Command(db,tx,sql,args);return c.ExecuteNonQuery();}
    private static string Hash(string text)=>Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
}
public sealed record NativeHeroSnapshot(long CharacterId,NativeHeroDocument Document,long Revision,string Source,long UpdatedMs);
public sealed record NativeHeroSnapshotWrite(string Status,NativeHeroSnapshot Snapshot);
public sealed class NativeHeroRevisionConflictException():Exception("Stored hero revision changed");
public sealed class NativeHeroOperationConflictException():Exception("Hero operation key already has different parameters");
