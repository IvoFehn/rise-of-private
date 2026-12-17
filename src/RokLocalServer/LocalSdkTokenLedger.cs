using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Npgsql;

// Own rule local-sdk-restart-v1 (docs/LOCAL_SERVER_RULES.md): the SDK token of a
// fixed port profile survives a regular server restart, like an official token that
// the account service checks independently of the game server process.
// The token is HMAC-SHA256(secret, revision|AppUid|PlayerId|issuedMs) as 64 lowercase
// hex characters. Only the per-database random secret and the generation
// (issued/expiry/revoked) are stored, never the token itself. A token is accepted only
// if this database's secret produced it for the live, unrevoked generation of exactly
// this profile; foreign, expired, revoked or replaced generations are rejected.
public interface ILocalSdkTokenLedger
{
    // Live generation of this profile, or a new one (replaces an expired/revoked/foreign one).
    LocalSdkTokenGeneration Current(string appUid,long playerId,DateTimeOffset now,TimeSpan lifetime);
    void Revoke(string appUid,DateTimeOffset issuedAt);
}

public sealed record LocalSdkTokenGeneration(string Token,DateTimeOffset IssuedAt,DateTimeOffset ExpiresAt)
{
    public override string ToString()=>$"LocalSdkTokenGeneration(IssuedAt={IssuedAt:O}, ExpiresAt={ExpiresAt:O})";
}

public sealed class LocalSdkTokenLedger : ILocalSdkTokenLedger, IDisposable
{
    public const string Revision="local-sdk-restart-v1";
    private const long SchemaLock=726512101;
    private readonly NpgsqlDataSource _data;
    private readonly byte[] _secret;

    public LocalSdkTokenLedger(string connection)
    {
        var config=new NpgsqlConnectionStringBuilder(connection);
        if(config.Host!="127.0.0.1" || string.IsNullOrWhiteSpace(config.Password))throw new ArgumentException("Authenticated loopback PostgreSQL required");
        _data=NpgsqlDataSource.Create(config.ToString());
        try
        {
            using var db=_data.OpenConnection();using var tx=db.BeginTransaction();
            Exec(db,tx,"SELECT pg_advisory_xact_lock($1)",SchemaLock);
            Exec(db,tx,"""
                CREATE TABLE IF NOT EXISTS local_sdk_state(key text PRIMARY KEY,value bytea NOT NULL);
                CREATE TABLE IF NOT EXISTS local_sdk_tokens(
                 app_uid text PRIMARY KEY,player_id bigint NOT NULL,issued_ms bigint NOT NULL,
                 expires_ms bigint NOT NULL CHECK(expires_ms>issued_ms),revoked boolean NOT NULL DEFAULT false,
                 rule_revision text NOT NULL);
                """);
            if(Scalar(db,tx,"SELECT value FROM local_sdk_state WHERE key='token-secret'") is not byte[] secret)
            {
                secret=RandomNumberGenerator.GetBytes(32);
                Exec(db,tx,"INSERT INTO local_sdk_state(key,value) VALUES('token-secret',$1)",secret);
            }
            if(secret.Length!=32)throw new InvalidDataException("SDK token secret must have 32 bytes");
            _secret=secret;tx.Commit();
        }
        catch{_data.Dispose();throw;}
    }
    public void Dispose()=>_data.Dispose();

    public LocalSdkTokenGeneration Current(string appUid,long playerId,DateTimeOffset now,TimeSpan lifetime)
    {
        if(string.IsNullOrWhiteSpace(appUid) || playerId<0 || lifetime<=TimeSpan.Zero)throw new ArgumentException("Invalid SDK token profile");
        var nowMs=now.ToUnixTimeMilliseconds();
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();
        Exec(db,tx,"SELECT pg_advisory_xact_lock($1)",SchemaLock);
        using(var cmd=Cmd(db,tx,"SELECT player_id,issued_ms,expires_ms,revoked FROM local_sdk_tokens WHERE app_uid=$1",appUid))
        using(var r=cmd.ExecuteReader())
        {
            // Reused only while live, unrevoked, for the same role, and not issued in the future.
            if(r.Read() && r.GetInt64(0)==playerId && !r.GetBoolean(3) && r.GetInt64(1)<=nowMs+60_000 && nowMs<r.GetInt64(2))
            {
                var live=Generation(appUid,playerId,r.GetInt64(1),r.GetInt64(2));
                r.Close();tx.Commit();return live;
            }
        }
        var expiresMs=now.Add(lifetime).ToUnixTimeMilliseconds();
        Exec(db,tx,"""
            INSERT INTO local_sdk_tokens(app_uid,player_id,issued_ms,expires_ms,revoked,rule_revision) VALUES($1,$2,$3,$4,false,$5)
            ON CONFLICT(app_uid) DO UPDATE SET player_id=EXCLUDED.player_id,issued_ms=EXCLUDED.issued_ms,
             expires_ms=EXCLUDED.expires_ms,revoked=false,rule_revision=EXCLUDED.rule_revision
            """,appUid,playerId,nowMs,expiresMs,Revision);
        tx.Commit();
        return Generation(appUid,playerId,nowMs,expiresMs);
    }

    public void Revoke(string appUid,DateTimeOffset issuedAt)
    {
        using var db=_data.OpenConnection();
        Exec(db,null,"UPDATE local_sdk_tokens SET revoked=true WHERE app_uid=$1 AND issued_ms=$2",appUid,issuedAt.ToUnixTimeMilliseconds());
    }

    private LocalSdkTokenGeneration Generation(string appUid,long playerId,long issuedMs,long expiresMs)=>new(
        Convert.ToHexString(HMACSHA256.HashData(_secret,Encoding.UTF8.GetBytes(Revision+"|"+appUid+"|"+playerId+"|"+issuedMs))).ToLowerInvariant(),
        DateTimeOffset.FromUnixTimeMilliseconds(issuedMs),DateTimeOffset.FromUnixTimeMilliseconds(expiresMs));

    // Optional "sdkRestart" section of ROK_LOCAL_GAME_RULES. Absent: enabled (PostgreSQL mode).
    public static bool Enabled(string? rulesPath)
    {
        if(string.IsNullOrWhiteSpace(rulesPath))return true;
        using var doc=JsonDocument.Parse(File.ReadAllBytes(rulesPath));
        if(!doc.RootElement.TryGetProperty("sdkRestart",out var section))return true;
        var revision=section.GetProperty("revision").GetString();
        if(revision!=Revision)throw new InvalidDataException("sdkRestart revision must be "+Revision);
        return section.GetProperty("enabled").GetBoolean();
    }

    private static NpgsqlCommand Cmd(NpgsqlConnection db,NpgsqlTransaction? tx,string sql,params object[] values)
    {var c=new NpgsqlCommand(sql,db,tx);foreach(var v in values)c.Parameters.AddWithValue(v);return c;}
    private static void Exec(NpgsqlConnection db,NpgsqlTransaction? tx,string sql,params object[] values){using var c=Cmd(db,tx,sql,values);c.ExecuteNonQuery();}
    private static object? Scalar(NpgsqlConnection db,NpgsqlTransaction? tx,string sql,params object[] values){using var c=Cmd(db,tx,sql,values);var v=c.ExecuteScalar();return v is DBNull?null:v;}
}
