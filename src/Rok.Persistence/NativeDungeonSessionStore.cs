using System.Data;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Npgsql;

namespace Rok.Persistence;

public sealed record NativeDungeonSession(string Session,long AccountId,long CharacterId,int CfgId,int DungeonType,
    string RuleSha256,long Revision,string Status,long CreatedMs,long ExpiresMs,string Source);
public sealed record NativeDungeonSessionWrite(string Status,NativeDungeonSession Session);
public sealed class NativeDungeonConflictException():Exception("Dungeon operation or revision conflicts");

// Transport session lifecycle only. Original eligibility/duration/state/map
// rules have not been admitted. Writes are explicitly development fixtures.
public sealed class NativeDungeonSessionStore:IDisposable
{
    private readonly NpgsqlDataSource _data;
    private readonly TimeProvider _clock;
    public static string MigrationChecksum {get;}=Hash(MigrationSql(16));
    private static readonly string PriorChecksum=Hash(MigrationSql(15));
    private static readonly JsonSerializerOptions JsonOptions=new(){PropertyNameCaseInsensitive=false,UnmappedMemberHandling=System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow};
    public NativeDungeonSessionStore(string connection,TimeProvider? clock=null)
    {
        var cfg=new NpgsqlConnectionStringBuilder(connection);
        if(cfg.Host!="127.0.0.1" || string.IsNullOrWhiteSpace(cfg.Password))throw new ArgumentException("Authenticated loopback Dungeon storage required");
        _data=NpgsqlDataSource.Create(cfg.ToString());_clock=clock??TimeProvider.System;
    }
    public void Initialize()
    {
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();Scalar(db,tx,"SELECT pg_advisory_xact_lock(726510016)");
        if((long)Scalar(db,tx,"SELECT count(*) FROM schema_revisions WHERE revision BETWEEN 1 AND 15")! !=15 ||
            Scalar(db,tx,"SELECT checksum FROM schema_revisions WHERE revision=15") as string!=PriorChecksum ||
            (long)Scalar(db,tx,"SELECT count(*) FROM schema_revisions WHERE revision>16")! !=0)
            throw new InvalidOperationException("Dungeon requires admitted schemas1..15 and no future revisions");
        var installed=Scalar(db,tx,"SELECT checksum FROM schema_revisions WHERE revision=16") as string;
        if(installed is null){Execute(db,tx,MigrationSql(16));Execute(db,tx,"INSERT INTO schema_revisions(revision,checksum) VALUES(16,$1)",MigrationChecksum);}
        else if(installed!=MigrationChecksum)throw new InvalidOperationException("Dungeon schema16 differs");
        tx.Commit();
    }
    public NativeDungeonSession? Authorize(long account,long character,string session)
    {
        if(!ValidSession(session))return null;
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction(IsolationLevel.RepeatableRead);Execute(db,tx,"SET TRANSACTION READ ONLY");Installed(db,tx);Own(db,tx,account,character,false);
        var result=Read(db,tx,account,character,session);tx.Commit();
        return result is {Status:"active"} && result.ExpiresMs>Now()?result:null;
    }
    public NativeDungeonSessionWrite CreateFixture(long account,long character,string key,int cfgId,int dungeonType,string ruleSha256,long expiresMs,Action? beforeCommit=null)
    {
        Key(key);var now=Now();
        if(cfgId<=0 || dungeonType<0 || ruleSha256 is null || !Regex.IsMatch(ruleSha256,"^[a-f0-9]{64}$",RegexOptions.CultureInvariant) || expiresMs<=0)
            throw new ArgumentException("Explicit valid Dungeon fixture parameters required");
        var fingerprint=Hash(JsonSerializer.Serialize(new{kind="create",cfgId,dungeonType,ruleSha256,expiresMs}));
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();Installed(db,tx);Own(db,tx,account,character,true);
        var replay=Replay(db,tx,character,key,fingerprint);
        if(replay is not null){Check(replay,account,character);tx.Commit();return new("replayed",replay);}
        if(expiresMs<=now)throw new ArgumentException("New Dungeon fixture already expired");
        var result=new NativeDungeonSession("rok-dungeon-"+Guid.NewGuid().ToString("N"),account,character,cfgId,dungeonType,ruleSha256,1,"active",now,expiresMs,"fixture-only");
        Execute(db,tx,"INSERT INTO native_dungeon_sessions VALUES($1,$2,$3,$4,$5,$6,1,'active',$7,$8,'fixture-only')",result.Session,account,character,cfgId,dungeonType,ruleSha256,now,expiresMs);
        Commit(db,tx,character,key,fingerprint,result,"created",now);beforeCommit?.Invoke();tx.Commit();return new("applied",result);
    }
    public NativeDungeonSessionWrite CloseFixture(long account,long character,string key,string session,long expectedRevision,Action? beforeCommit=null)
    {
        Key(key);if(!ValidSession(session) || expectedRevision<=0)throw new ArgumentException("Valid owned Dungeon revision required");
        var fingerprint=Hash(JsonSerializer.Serialize(new{kind="close",session,expectedRevision}));
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();Installed(db,tx);Own(db,tx,account,character,true);
        var replay=Replay(db,tx,character,key,fingerprint);
        if(replay is not null){Check(replay,account,character);tx.Commit();return new("replayed",replay);}
        var old=Read(db,tx,account,character,session)??throw new UnauthorizedAccessException("Unavailable owned Dungeon");
        if(old.Revision!=expectedRevision || old.Status!="active")throw new NativeDungeonConflictException();
        var result=old with{Revision=checked(old.Revision+1),Status="closed"};var now=Now();
        Execute(db,tx,"UPDATE native_dungeon_sessions SET revision=$2,status='closed' WHERE session=$1",session,result.Revision);
        Commit(db,tx,character,key,fingerprint,result,"closed",now);beforeCommit?.Invoke();tx.Commit();return new("applied",result);
    }
    public IReadOnlyList<NativeDungeonSession> Outbox(long account,long character,long afterId,out long lastId)
    {
        if(afterId<0)throw new ArgumentException("Invalid Dungeon cursor");lastId=afterId;
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction(IsolationLevel.RepeatableRead);Execute(db,tx,"SET TRANSACTION READ ONLY");Installed(db,tx);Own(db,tx,account,character,false);var result=new List<NativeDungeonSession>();
        using(var c=Command(db,tx,"SELECT id,result::text,result_sha256 FROM native_dungeon_outbox WHERE character_id=$1 AND id>$2 ORDER BY id LIMIT 128",character,afterId))
        using(var r=c.ExecuteReader())while(r.Read()){lastId=r.GetInt64(0);var s=Document(r.GetString(1),r.GetString(2));Check(s,account,character);result.Add(s);}
        tx.Commit();return result;
    }
    private NativeDungeonSession? Replay(NpgsqlConnection db,NpgsqlTransaction tx,long character,string key,string fingerprint)
    {
        using var c=Command(db,tx,"SELECT fingerprint,result::text,result_sha256 FROM native_dungeon_operations WHERE character_id=$1 AND operation_key=$2",character,key);using var r=c.ExecuteReader();
        if(!r.Read())return null;if(r.GetString(0)!=fingerprint)throw new NativeDungeonConflictException();
        return Document(r.GetString(1),r.GetString(2));
    }
    private static NativeDungeonSession? Read(NpgsqlConnection db,NpgsqlTransaction tx,long account,long character,string session)
    {
        using var c=Command(db,tx,"SELECT session,account_id,character_id,cfg_id,dungeon_type,rule_sha256,revision,status,created_ms,expires_ms,source FROM native_dungeon_sessions WHERE session=$1 AND account_id=$2 AND character_id=$3",session,account,character);using var r=c.ExecuteReader();
        if(!r.Read())return null;var s=new NativeDungeonSession(r.GetString(0),r.GetInt64(1),r.GetInt64(2),r.GetInt32(3),r.GetInt32(4),r.GetString(5),r.GetInt64(6),r.GetString(7),r.GetInt64(8),r.GetInt64(9),r.GetString(10));Check(s,account,character);return s;
    }
    private static void Check(NativeDungeonSession s,long account,long character)
    {if(s.AccountId!=account || s.CharacterId!=character || s.Source!="fixture-only" || !ValidSession(s.Session) || s.Revision<=0 || s.ExpiresMs<=s.CreatedMs || s.CreatedMs<0 || s.CfgId<=0 || s.DungeonType<0 || s.Status is not ("active" or "closed") || s.RuleSha256 is null || !Regex.IsMatch(s.RuleSha256,"^[a-f0-9]{64}$",RegexOptions.CultureInvariant))throw new InvalidDataException("Dungeon stored ownership/provenance invalid");}
    private static NativeDungeonSession Document(string json,string checksum)
    {
        var result=JsonSerializer.Deserialize<NativeDungeonSession>(json,JsonOptions)??throw new InvalidDataException("Invalid Dungeon document");
        if(Hash(JsonSerializer.Serialize(result,JsonOptions))!=checksum)throw new InvalidDataException("Dungeon document checksum differs");return result;
    }
    private static void Commit(NpgsqlConnection db,NpgsqlTransaction tx,long character,string key,string fingerprint,NativeDungeonSession result,string kind,long now)
    {
        var json=JsonSerializer.Serialize(result,JsonOptions);
        var checksum=Hash(json);
        Execute(db,tx,"INSERT INTO native_dungeon_operations VALUES($1,$2,$3,$4::jsonb,$5,$6)",character,key,fingerprint,json,checksum,now);
        Execute(db,tx,"INSERT INTO native_dungeon_outbox(character_id,operation_key,session,revision,kind,result,result_sha256,created_ms) VALUES($1,$2,$3,$4,$5,$6::jsonb,$7,$8)",character,key,result.Session,result.Revision,kind,json,checksum,now);
    }
    private static bool ValidSession(string session)=>session is not null && Regex.IsMatch(session,"^rok-dungeon-[a-f0-9]{32}$",RegexOptions.CultureInvariant);
    private static void Key(string key){if(key is null || !Regex.IsMatch(key,"^[A-Za-z0-9_.:-]{1,128}$",RegexOptions.CultureInvariant))throw new ArgumentException("Explicit Dungeon operation key required");}
    private long Now(){var now=_clock.GetUtcNow().ToUnixTimeMilliseconds();if(now<0)throw new InvalidOperationException("Invalid Dungeon clock");return now;}
    private static void Installed(NpgsqlConnection db,NpgsqlTransaction tx)
    {if(Scalar(db,tx,"SELECT checksum FROM schema_revisions WHERE revision=16") as string!=MigrationChecksum)throw new InvalidOperationException("Admitted Dungeon schema16 required");}
    private static void Own(NpgsqlConnection db,NpgsqlTransaction tx,long account,long character,bool locked)
    {if(account<=0 || character<=0 || Scalar(db,tx,"SELECT id FROM characters WHERE id=$1 AND account_id=$2"+(locked?" FOR UPDATE":""),character,account) is not long)throw new UnauthorizedAccessException("Foreign Dungeon character");}
    private static NpgsqlCommand Command(NpgsqlConnection db,NpgsqlTransaction? tx,string sql,params object[] args)
    {var c=new NpgsqlCommand(sql,db,tx);foreach(var v in args)c.Parameters.AddWithValue(v);return c;}
    private static object? Scalar(NpgsqlConnection db,NpgsqlTransaction tx,string sql,params object[] args){using var c=Command(db,tx,sql,args);return c.ExecuteScalar();}
    private static void Execute(NpgsqlConnection db,NpgsqlTransaction tx,string sql,params object[] args){using var c=Command(db,tx,sql,args);c.ExecuteNonQuery();}
    private static string Hash(string text)=>Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
    private static string MigrationSql(int revision)
    {
        var name=revision==16?"016_native_dungeon_sessions.sql":"015_native_rift_info.sql";
        using var stream=typeof(NativeDungeonSessionStore).Assembly.GetManifestResourceStream("Rok.Persistence.Migrations."+name)??throw new InvalidOperationException("Missing Dungeon migration");using var reader=new StreamReader(stream);return reader.ReadToEnd();
    }
    public void Dispose()=>_data.Dispose();
}
