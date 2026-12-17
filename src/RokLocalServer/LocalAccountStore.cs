using System.Security.Cryptography;
using System.Text;
using Npgsql;

// Name+password accounts for the local SDK page (own rule local-accounts-v1).
// Additive migration (local_schema_migrations 'local-accounts-v1', revision 2001):
// existing accounts/characters stay untouched; accounts
// without a credential row (legacy test profiles) cannot use the password form.
public sealed class LocalAccountStore : IDisposable
{
    public const int MigrationRevision=2001;
    public const string MigrationName="local-accounts-v1";
    public const string MigrationSql="""
        CREATE TABLE account_credentials(
         account_id bigint PRIMARY KEY REFERENCES accounts(id),
         algorithm text NOT NULL CHECK(algorithm='pbkdf2-sha256'),
         iterations integer NOT NULL CHECK(iterations>=100000),
         salt bytea NOT NULL CHECK(length(salt)>=16),
         hash bytea NOT NULL CHECK(length(hash)=32),
         rules_revision text NOT NULL,
         created_at timestamptz NOT NULL DEFAULT now(),
         updated_at timestamptz NOT NULL DEFAULT now());
        CREATE TABLE account_sessions(
         token_sha256 bytea PRIMARY KEY CHECK(length(token_sha256)=32),
         account_id bigint NOT NULL REFERENCES accounts(id),
         expires_at timestamptz NOT NULL,
         revoked boolean NOT NULL DEFAULT false,
         created_at timestamptz NOT NULL DEFAULT now());
        CREATE INDEX account_sessions_account ON account_sessions(account_id) WHERE NOT revoked;
        CREATE TABLE character_renames(
         id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
         character_id bigint NOT NULL REFERENCES characters(id),
         old_name text NOT NULL,new_name text NOT NULL,
         rules_revision text NOT NULL,
         created_at timestamptz NOT NULL DEFAULT now());
        """;
    public static string MigrationChecksum=>Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(MigrationSql))).ToLowerInvariant();
    private readonly NpgsqlDataSource _data;
    private readonly LocalAccountRules _rules;

    public LocalAccountStore(string connection,LocalAccountRules rules)
    {
        var config=new NpgsqlConnectionStringBuilder(connection);
        if(config.Host!="127.0.0.1" || string.IsNullOrWhiteSpace(config.Password))throw new ArgumentException("Authenticated loopback PostgreSQL required");
        _data=NpgsqlDataSource.Create(config.ToString());_rules=rules;
    }
    public LocalAccountRules Rules=>_rules;
    // Own rule local-item-use-v1: a store used ONLY for rename/name check while account logins are off.
    public static LocalAccountStore? RenameOnly {get;set;}
    public void Dispose()=>_data.Dispose();

    public void Initialize()
    {
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();
        Exec(db,tx,"SELECT pg_advisory_xact_lock(726512001)");
        if(Scalar(db,tx,"SELECT to_regclass('accounts') IS NOT NULL AND to_regclass('characters') IS NOT NULL AND to_regclass('schema_revisions') IS NOT NULL") is not true)
            throw new InvalidOperationException("Foundation schema required before account credentials");
        // Recorded outside schema_revisions: retained-history verifiers compare
        // that table with the immutable export and must not see this migration.
        Exec(db,tx,"CREATE TABLE IF NOT EXISTS local_schema_migrations(name text PRIMARY KEY,revision integer NOT NULL,checksum text NOT NULL,installed_at timestamptz NOT NULL DEFAULT now())");
        var prior=Scalar(db,tx,"SELECT checksum FROM local_schema_migrations WHERE name=$1",MigrationName);
        if(prior is null){Exec(db,tx,MigrationSql);Exec(db,tx,"INSERT INTO local_schema_migrations(name,revision,checksum) VALUES($1,$2,$3)",MigrationName,MigrationRevision,MigrationChecksum);}
        else if(prior as string!=MigrationChecksum)throw new InvalidOperationException("Installed account credential migration differs; explicit migration required");
        tx.Commit();
    }

    public LocalAccountResult Register(string? name,string? password)
    {
        if(_rules.AccountNameError(name) is { } nameError)return LocalAccountResult.Fail(nameError);
        if(_rules.PasswordError(password) is { } passwordError)return LocalAccountResult.Fail(passwordError);
        var salt=RandomNumberGenerator.GetBytes(16);var hash=Derive(password!,salt,_rules.Pbkdf2Iterations);
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();
        Exec(db,tx,"SELECT pg_advisory_xact_lock(726512002)");
        if(Scalar(db,tx,"SELECT id FROM accounts WHERE lower(login_name)=lower($1)",name!) is not null)return LocalAccountResult.Fail("name-taken");
        var account=(long)Scalar(db,tx,"INSERT INTO accounts(login_name) VALUES($1) RETURNING id",name!)!;
        Exec(db,tx,"INSERT INTO account_credentials(account_id,algorithm,iterations,salt,hash,rules_revision) VALUES($1,'pbkdf2-sha256',$2,$3,$4,$5)",
            account,_rules.Pbkdf2Iterations,salt,hash,_rules.Revision);
        tx.Commit();
        return LocalAccountResult.Ok(account,name!);
    }

    public LocalAccountResult Login(string? name,string? password)
    {
        if(name is null || password is null || name.Length>256 || password.Length>_rules.PasswordMax)return LocalAccountResult.Fail("invalid-credentials");
        using var db=_data.OpenConnection();
        using var cmd=new NpgsqlCommand("""
            SELECT a.id,a.login_name,c.iterations,c.salt,c.hash FROM accounts a
            LEFT JOIN account_credentials c ON c.account_id=a.id WHERE lower(a.login_name)=lower($1)
            """,db);
        cmd.Parameters.AddWithValue(name);
        using var r=cmd.ExecuteReader();
        if(!r.Read())
        {
            // Same work for unknown names, so the response time does not reveal them.
            Derive(password,new byte[16],_rules.Pbkdf2Iterations);return LocalAccountResult.Fail("invalid-credentials");
        }
        var account=r.GetInt64(0);var login=r.GetString(1);
        if(r.IsDBNull(2))return LocalAccountResult.Fail("no-password");
        var actual=Derive(password,r.GetFieldValue<byte[]>(3),r.GetInt32(2));
        return CryptographicOperations.FixedTimeEquals(actual,r.GetFieldValue<byte[]>(4))?LocalAccountResult.Ok(account,login):LocalAccountResult.Fail("invalid-credentials");
    }

    public static byte[] TokenHash(string token)=>SHA256.HashData(Encoding.UTF8.GetBytes(token));
    public void SaveSession(long account,string token,DateTimeOffset expires,bool revokeOthers)
    {
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();
        if(revokeOthers)Exec(db,tx,"UPDATE account_sessions SET revoked=true WHERE account_id=$1 AND NOT revoked",account);
        Exec(db,tx,"DELETE FROM account_sessions WHERE expires_at<now()-interval '7 days'");
        Exec(db,tx,"INSERT INTO account_sessions(token_sha256,account_id,expires_at) VALUES($1,$2,$3)",TokenHash(token),account,expires.ToUniversalTime());
        tx.Commit();
    }
    public DateTimeOffset? FindSession(long account,string token)
    {
        using var db=_data.OpenConnection();
        return Scalar(db,null,"SELECT expires_at FROM account_sessions WHERE token_sha256=$1 AND account_id=$2 AND NOT revoked AND expires_at>now()",TokenHash(token),account) is DateTime value
            ?new DateTimeOffset(DateTime.SpecifyKind(value,DateTimeKind.Utc)):null;
    }
    public bool AccountExists(long account)
    {
        using var db=_data.OpenConnection();
        return Scalar(db,null,"SELECT EXISTS(SELECT 1 FROM accounts WHERE id=$1)",account) is true;
    }

    // WP4: own default character name: the account name when it is a valid, free
    // character name in this kingdom, else <prefix><account>[-n].
    public string DefaultCharacterName(long account,int kingdom)
    {
        using var db=_data.OpenConnection();
        var login=Scalar(db,null,"SELECT login_name FROM accounts WHERE id=$1",account) as string;
        if(login is not null && _rules.CharacterNameCode(login)==1 && !NameTaken(db,null,kingdom,login,null))return login;
        for(var attempt=0;attempt<100;attempt++)
        {
            var candidate=_rules.GeneratedName(account,attempt);
            if(!NameTaken(db,null,kingdom,candidate,null))return candidate;
        }
        throw new InvalidOperationException("No free generated character name");
    }
    public bool CharacterNameTaken(int kingdom,string name,long? exceptCharacter)
    {
        using var db=_data.OpenConnection();return NameTaken(db,null,kingdom,name,exceptCharacter);
    }
    // ApiRenameReq: returns an original ErrorCode value (1=OK, 1013=PlayerNameExist, ...).
    public int Rename(long account,long character,string? name)
    {
        var code=_rules.CharacterNameCode(name);if(code!=1)return code;
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();
        code=RenameInTransaction(db,tx,account,character,name);
        if(code==1)tx.Commit();
        return code;
    }
    // Same rename inside a caller's transaction (own rule local-item-use-v1 books the rename item or
    // gems in the same transaction). Returns 1 also for an unchanged name; nothing is written then.
    public int RenameInTransaction(NpgsqlConnection db,NpgsqlTransaction tx,long account,long character,string? name)
    {
        var code=_rules.CharacterNameCode(name);if(code!=1)return code;
        Exec(db,tx,"SELECT pg_advisory_xact_lock(726512003)");
        string old;int kingdom;
        using(var cmd=new NpgsqlCommand("SELECT name,kingdom_id FROM characters WHERE id=$1 AND account_id=$2 FOR UPDATE",db,tx))
        {
            cmd.Parameters.AddWithValue(character);cmd.Parameters.AddWithValue(account);
            using var r=cmd.ExecuteReader();if(!r.Read())throw new UnauthorizedAccessException("Foreign character rename");
            old=r.GetString(0);kingdom=r.GetInt32(1);
        }
        if(old==name)return 1;
        if(NameTaken(db,tx,kingdom,name!,character))return 1013;
        Exec(db,tx,"UPDATE characters SET name=$1 WHERE id=$2 AND account_id=$3",name!,character,account);
        Exec(db,tx,"INSERT INTO character_renames(character_id,old_name,new_name,rules_revision) VALUES($1,$2,$3,$4)",character,old,name!,_rules.Revision);
        return 1;
    }
    public string? CharacterName(long character)
    {
        using var db=_data.OpenConnection();return Scalar(db,null,"SELECT name FROM characters WHERE id=$1",character) as string;
    }
    private static bool NameTaken(NpgsqlConnection db,NpgsqlTransaction? tx,int kingdom,string name,long? except)=>
        Scalar(db,tx,"SELECT EXISTS(SELECT 1 FROM characters WHERE kingdom_id=$1 AND lower(name)=lower($2) AND id<>$3)",kingdom,name,except??0L) is true;

    private static byte[] Derive(string password,byte[] salt,int iterations)=>
        Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password),salt,iterations,HashAlgorithmName.SHA256,32);
    private static object? Scalar(NpgsqlConnection db,NpgsqlTransaction? tx,string sql,params object[] values)
    {
        using var cmd=new NpgsqlCommand(sql,db,tx);foreach(var v in values)cmd.Parameters.AddWithValue(v);
        var value=cmd.ExecuteScalar();return value is DBNull?null:value;
    }
    private static void Exec(NpgsqlConnection db,NpgsqlTransaction tx,string sql,params object[] values)
    {
        using var cmd=new NpgsqlCommand(sql,db,tx);foreach(var v in values)cmd.Parameters.AddWithValue(v);cmd.ExecuteNonQuery();
    }
}

public sealed record LocalAccountResult(bool Success,long AccountId,string Name,string? Code)
{
    public static LocalAccountResult Ok(long account,string name)=>new(true,account,name,null);
    public static LocalAccountResult Fail(string code)=>new(false,0,"",code);
}

// Optional persistent SDK tokens: only SHA-256 token hashes are stored.
public sealed class LocalAccountSessionPersistence(LocalAccountStore store) : ILocalSdkSessionPersistence
{
    public void Save(LocalSdkCredentials credential)
    {
        if(long.TryParse(credential.AppUid,System.Globalization.NumberStyles.None,System.Globalization.CultureInfo.InvariantCulture,out var account))
            store.SaveSession(account,credential.Token,credential.ExpiresAt,revokeOthers:true);
    }
    public (DateTimeOffset Expires,long PlayerId)? Find(string uid,string token)=>
        long.TryParse(uid,System.Globalization.NumberStyles.None,System.Globalization.CultureInfo.InvariantCulture,out var account) &&
        store.FindSession(account,token) is { } expires ? (expires,0L) : null;
}
