using System.Data;
using System.Text;
using System.Text.RegularExpressions;
using Npgsql;

namespace Rok.Persistence;

// Reads are owned and repeatable. Only explicit development fixtures can write
// until original mode/stage/reward rules receive their own native gates.
public sealed class NativeRiftStateStore:IDisposable
{
    public static string MigrationChecksum {get;}=Hash(MigrationSql());
    private readonly NpgsqlDataSource _data;
    private readonly NativeRiftDocumentCodec _codec;
    private readonly string _sql,_checksum;
    public NativeRiftStateStore(string connection,NativeRiftDocumentCodec codec)
    {
        var cfg=new NpgsqlConnectionStringBuilder(connection);
        if(cfg.Host!="127.0.0.1" || string.IsNullOrWhiteSpace(cfg.Password))throw new ArgumentException("Authenticated loopback Rift storage required");
        _data=NpgsqlDataSource.Create(cfg.ToString());_codec=codec;
        _sql=MigrationSql();_checksum=MigrationChecksum;
    }
    public void Initialize()
    {
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();Scalar(db,tx,"SELECT pg_advisory_xact_lock(726510015)");
        var old=Scalar(db,tx,"SELECT checksum FROM schema_revisions WHERE revision=15") as string;
        if(old is null){Execute(db,tx,_sql);Execute(db,tx,"INSERT INTO schema_revisions(revision,checksum) VALUES(15,$1)",_checksum);}
        else if(old!=_checksum)throw new InvalidOperationException("Rift schema changed; explicit migration required");
        tx.Commit();
    }
    public NativeRiftSnapshot? Read(long account,long character)
    {
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction(IsolationLevel.RepeatableRead);Execute(db,tx,"SET TRANSACTION READ ONLY");Installed(db,tx);Own(db,tx,account,character,false);
        NativeRiftSnapshot? result=null;
        using(var c=Command(db,tx,"SELECT revision,message::text,message_sha256,schema_sha256,codec_witness_sha256,source,updated_ms FROM native_rift_state WHERE character_id=$1",character))
        using(var r=c.ExecuteReader())if(r.Read())
        {
            var doc=_codec.Validate(r.GetString(1));
            if(doc.Sha256!=r.GetString(2) || r.GetString(3)!=NativeRiftDocumentCodec.SchemaHash || r.GetString(4)!=NativeRiftDocumentCodec.WitnessHash || r.GetString(5)!="fixture-only")throw new InvalidDataException("Stored Rift document provenance/checksum differs");
            result=new(character,r.GetInt64(0),doc,r.GetString(5),r.GetInt64(6));
        }
        tx.Commit();return result;
    }
    public NativeRiftSnapshotWrite WriteFixture(long account,long character,string key,string json,long expectedRevision,Action? beforeCommit=null)
    {
        if(expectedRevision<0 || !Regex.IsMatch(key,"^[A-Za-z0-9_.:-]{1,128}$",RegexOptions.CultureInvariant))throw new ArgumentException("Explicit Rift fixture operation/revision required");
        var doc=_codec.Validate(json);var fingerprint=Hash(expectedRevision.ToString(System.Globalization.CultureInfo.InvariantCulture)+":"+doc.Sha256);
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();Installed(db,tx);Own(db,tx,account,character,true);
        using(var c=Command(db,tx,"SELECT fingerprint,revision,result_message::text,result_sha256,committed_ms FROM native_rift_operations WHERE character_id=$1 AND operation_key=$2",character,key))
        using(var r=c.ExecuteReader())if(r.Read())
        {
            if(r.GetString(0)!=fingerprint)throw new NativeRiftOperationConflictException();
            var saved=_codec.Validate(r.GetString(2));if(saved.Sha256!=r.GetString(3))throw new InvalidDataException("Rift replay checksum differs");
            var replay=new NativeRiftSnapshot(character,r.GetInt64(1),saved,"fixture-only",r.GetInt64(4));r.Close();tx.Commit();return new("replayed",replay);
        }
        var current=Scalar(db,tx,"SELECT revision FROM native_rift_state WHERE character_id=$1",character) as long?;
        if((current??0)!=expectedRevision)throw new NativeRiftRevisionConflictException();
        var revision=checked(expectedRevision+1);var now=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        Execute(db,tx,"INSERT INTO native_rift_state VALUES($1,$2,$3::jsonb,$4,$5,$6,'fixture-only',$7) ON CONFLICT(character_id) DO UPDATE SET revision=excluded.revision,message=excluded.message,message_sha256=excluded.message_sha256,schema_sha256=excluded.schema_sha256,codec_witness_sha256=excluded.codec_witness_sha256,source=excluded.source,updated_ms=excluded.updated_ms",character,revision,doc.Json,doc.Sha256,NativeRiftDocumentCodec.SchemaHash,NativeRiftDocumentCodec.WitnessHash,now);
        Execute(db,tx,"INSERT INTO native_rift_operations VALUES($1,$2,$3,$4,$5::jsonb,$6,$7)",character,key,fingerprint,revision,doc.Json,doc.Sha256,now);
        Execute(db,tx,"INSERT INTO native_rift_outbox(character_id,operation_key,revision,message,message_sha256,created_ms) VALUES($1,$2,$3,$4::jsonb,$5,$6)",character,key,revision,doc.Json,doc.Sha256,now);
        beforeCommit?.Invoke();tx.Commit();return new("applied",new(character,revision,doc,"fixture-only",now));
    }
    private void Installed(NpgsqlConnection db,NpgsqlTransaction tx)
    {if(Scalar(db,tx,"SELECT checksum FROM schema_revisions WHERE revision=15") as string!=_checksum)throw new InvalidOperationException("Verified Rift schema15 required");}
    private static void Own(NpgsqlConnection db,NpgsqlTransaction tx,long account,long character,bool locked)
    {if(account<=0 || character<=0 || Scalar(db,tx,"SELECT id FROM characters WHERE id=$1 AND account_id=$2"+(locked?" FOR UPDATE":""),character,account) is not long)throw new UnauthorizedAccessException("Foreign Rift character state");}
    private static NpgsqlCommand Command(NpgsqlConnection db,NpgsqlTransaction? tx,string sql,params object[] args)
    {var c=new NpgsqlCommand(sql,db,tx);foreach(var v in args)c.Parameters.AddWithValue(v);return c;}
    private static object? Scalar(NpgsqlConnection db,NpgsqlTransaction? tx,string sql,params object[] args){using var c=Command(db,tx,sql,args);return c.ExecuteScalar();}
    private static int Execute(NpgsqlConnection db,NpgsqlTransaction? tx,string sql,params object[] args){using var c=Command(db,tx,sql,args);return c.ExecuteNonQuery();}
    private static string Hash(string text)=>NativeRiftDocumentCodec.Hash(Encoding.UTF8.GetBytes(text));
    private static string MigrationSql()
    {
        using var stream=typeof(NativeRiftStateStore).Assembly.GetManifestResourceStream("Rok.Persistence.Migrations.015_native_rift_info.sql")!;
        using var reader=new StreamReader(stream);return reader.ReadToEnd();
    }
    public void Dispose()=>_data.Dispose();
}
public sealed class NativeRiftRevisionConflictException():Exception("Rift revision changed");
public sealed class NativeRiftOperationConflictException():Exception("Rift operation key has different parameters");
