using Npgsql;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Rok.Persistence;

public sealed class PostgresStore : IAsyncDisposable
{
    private readonly NpgsqlDataSource _data;
    public PostgresStore(string connectionString)
    {
        var config=new NpgsqlConnectionStringBuilder(connectionString);
        if(config.Host!="127.0.0.1" || string.IsNullOrWhiteSpace(config.Password))throw new ArgumentException("Local PostgreSQL requires127.0.0.1 and a password");
        _data=NpgsqlDataSource.Create(config.ToString());
    }
    public ValueTask DisposeAsync()=>_data.DisposeAsync();
    public async Task Initialize(CancellationToken ct=default)
    {
        await using var db=await _data.OpenConnectionAsync(ct);
        await using var tx=await db.BeginTransactionAsync(ct);
        await Exec(db,tx,"SELECT pg_advisory_xact_lock(726510001)",ct);
        var assembly=typeof(PostgresStore).Assembly;
        using var stream=assembly.GetManifestResourceStream("Rok.Persistence.Migrations.001_foundation.sql")!;
        using var reader=new StreamReader(stream);var sql=await reader.ReadToEndAsync(ct);
        var checksum=Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sql))).ToLowerInvariant();
        var exists=await Scalar(db,tx,"SELECT to_regclass('public.schema_revisions') IS NOT NULL",ct);
        if(exists is true)
        {
            var installed=await Scalar(db,tx,"SELECT checksum FROM schema_revisions WHERE revision=1",ct);
            if(installed as string!=checksum)throw new InvalidOperationException("Installed PostgreSQL schema differs; explicit new migration required");
        }
        else
        {
            await Exec(db,tx,sql,ct);
            await Exec(db,tx,"INSERT INTO schema_revisions(revision,checksum) VALUES(1,$1)",ct,checksum);
        }
        await tx.CommitAsync(ct);
    }
    public async Task<long> CreateAccount(string loginName,CancellationToken ct=default)
    {
        if(string.IsNullOrWhiteSpace(loginName) || loginName.Length>80)throw new ArgumentException("Invalid local account name");
        await using var cmd=_data.CreateCommand("INSERT INTO accounts(login_name) VALUES($1) RETURNING id");
        cmd.Parameters.AddWithValue(loginName);return (long)(await cmd.ExecuteScalarAsync(ct))!;
    }
    public async Task<long> CreateCharacter(long account,int kingdom,string name,int civilization,CancellationToken ct=default)
    {
        if(string.IsNullOrWhiteSpace(name) || name.Length>80)throw new ArgumentException("Invalid character name");
        await using var db=await _data.OpenConnectionAsync(ct);await using var tx=await db.BeginTransactionAsync(ct);
        var id=(long)(await Scalar(db,tx,"INSERT INTO characters(account_id,kingdom_id,name,civilization) VALUES($1,$2,$3,$4) RETURNING id",ct,account,kingdom,name,civilization))!;
        foreach(var kind in new[]{"food","wood","stone","gold","gems"})await Exec(db,tx,"INSERT INTO resources VALUES($1,$2,0)",ct,id,kind);
        await tx.CommitAsync(ct);return id;
    }
    public async Task<bool> OwnsCharacter(long account,long character,CancellationToken ct=default)
    {
        await using var cmd=_data.CreateCommand("SELECT EXISTS(SELECT 1 FROM characters WHERE id=$1 AND account_id=$2)");
        cmd.Parameters.AddWithValue(character);cmd.Parameters.AddWithValue(account);return (bool)(await cmd.ExecuteScalarAsync(ct))!;
    }
    public async Task<IReadOnlyDictionary<string,(long Account,long Character)>> ImportLegacy(string sourceKey,LegacySnapshot snapshot,CancellationToken ct=default)
    {
        if(string.IsNullOrWhiteSpace(sourceKey) || sourceKey.Length>100)throw new ArgumentException("Invalid migration source key");
        if(snapshot.Sha256!=LegacySnapshot.Checksum(snapshot.Tables))throw new InvalidDataException("Legacy snapshot changed after inspection");
        await using var db=await _data.OpenConnectionAsync(ct);await using var tx=await db.BeginTransactionAsync(ct);
        await Exec(db,tx,"SELECT pg_advisory_xact_lock(726510002)",ct);
        var prior=await Scalar(db,tx,"SELECT snapshot_sha256 FROM legacy_imports WHERE source_key=$1",ct,sourceKey);
        if(prior is not null)
        {
            if(prior as string!=snapshot.Sha256)throw new InvalidOperationException("Changed legacy source cannot overwrite an imported realm");
            var same=await ReadMap(db,tx,sourceKey,ct);await tx.CommitAsync(ct);return same;
        }
        await Exec(db,tx,"INSERT INTO legacy_imports(source_key,snapshot_sha256) VALUES($1,$2)",ct,sourceKey,snapshot.Sha256);
        var identities=new Dictionary<string,(long Account,long Character)>();
        foreach(var r in snapshot.Tables["accounts"])
        {
            var old=Text(r,"id");var name=Text(r,"nickname");
            var account=(long)(await Scalar(db,tx,"INSERT INTO accounts(login_name) VALUES($1) RETURNING id",ct,name))!;
            var character=(long)(await Scalar(db,tx,"INSERT INTO characters(account_id,kingdom_id,name,civilization,gathered) VALUES($1,1,$2,0,$3) RETURNING id",ct,account,name,Number(r,"gathered")))!;
            identities.Add(old,(account,character));
            await Exec(db,tx,"INSERT INTO legacy_identities VALUES($1,$2,$3,$4)",ct,sourceKey,old,account,character);
            foreach(var kind in new[]{"food","stone","wood","gold","gems"})
                await Exec(db,tx,"INSERT INTO resources VALUES($1,$2,$3)",ct,character,kind,kind is "food" or "stone"?Number(r,kind):0L);
        }
        foreach(var (table,rows) in snapshot.Tables)
        {
            for(int i=0;i<rows.Count;i++)
            {
                var r=rows[i];
                await Exec(db,tx,"INSERT INTO legacy_rows VALUES($1,$2,$3,$4::jsonb)",ct,sourceKey,table,i,JsonSerializer.Serialize(r));
                if(table=="accounts")continue;
                var character=identities[Text(r,"account_id")].Character;
                switch(table)
                {
                    case "buildings":
                        if(Text(r,"kind")!="city_hall")throw new InvalidDataException("Unsupported legacy building kind");
                        await Exec(db,tx,"INSERT INTO buildings(character_id,id,kind,level) VALUES($1,'1','city_hall',$2)",ct,character,Int(r,"level"));break;
                    case "native_resources":
                        await Exec(db,tx,"UPDATE resources SET amount=$1 WHERE character_id=$2 AND kind='wood'",ct,Number(r,"wood"),character);break;
                    case "native_values":
                        await Exec(db,tx,"INSERT INTO character_values VALUES($1,$2,$3)",ct,character,Text(r,"key"),Text(r,"value"));break;
                    case "native_armies":
                        await Exec(db,tx,"INSERT INTO armies(character_id,hero_id,hero_level,skill_id,unit_id,unit_count) VALUES($1,$2,$3,$4,$5,$6)",ct,character,Int(r,"hero_id"),Int(r,"hero_level"),Int(r,"skill_id"),Int(r,"unit_id"),Number(r,"unit_count"));break;
                    case "native_farms":
                        await Exec(db,tx,"INSERT INTO buildings(character_id,id,kind,level,x,y,build_end_ms,production_numerator,updated_ms) VALUES($1,'local-farm-1','2',1,$2,$3,$4,$5,$6)",ct,character,Int(r,"pos_x"),Int(r,"pos_y"),Number(r,"build_end_ms"),Number(r,"production_numerator"),Number(r,"updated_ms"));break;
                    case "native_starter_buildings":
                        await Exec(db,tx,"INSERT INTO buildings(character_id,id,kind,level,x,y,state) VALUES($1,$2,$3,$4,$5,$6,$7)",ct,character,Text(r,"id"),Number(r,"type").ToString(System.Globalization.CultureInfo.InvariantCulture),Int(r,"level"),Int(r,"pos_x"),Int(r,"pos_y"),Int(r,"state"));break;
                    case "native_world_marches":
                        await Exec(db,tx,"INSERT INTO marches VALUES($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11,$12)",ct,character,Number(r,"march_id"),Number(r,"unit_count"),Real(r,"start_x"),Real(r,"start_y"),Real(r,"dst_x"),Real(r,"dst_y"),Number(r,"started_ms"),Number(r,"arrived_ms"),Number(r,"collected_ms"),Number(r,"returned_ms"),Number(r,"completed")==1);break;
                    case "actions":
                        // PostgreSQL timestamps have microsecond precision; retain the
                        // exact original .NET100ns timestamp as well as the query value.
                        await Exec(db,tx,"INSERT INTO actions(character_id,kind,detail,created_at,legacy_created_utc) VALUES($1,$2,$3,$4,$5)",ct,character,Text(r,"kind"),Text(r,"detail"),DateTimeOffset.Parse(Text(r,"created_utc"),System.Globalization.CultureInfo.InvariantCulture).ToUniversalTime(),Text(r,"created_utc"));break;
                    default:throw new InvalidDataException("Unsupported legacy table");
                }
            }
        }
        await tx.CommitAsync(ct);return identities;
    }
    private static async Task<Dictionary<string,(long Account,long Character)>> ReadMap(NpgsqlConnection db,NpgsqlTransaction tx,string key,CancellationToken ct)
    {
        await using var cmd=new NpgsqlCommand("SELECT legacy_id,account_id,character_id FROM legacy_identities WHERE source_key=$1",db,tx);cmd.Parameters.AddWithValue(key);
        await using var r=await cmd.ExecuteReaderAsync(ct);var map=new Dictionary<string,(long Account,long Character)>();
        while(await r.ReadAsync(ct))map.Add(r.GetString(0),(r.GetInt64(1),r.GetInt64(2)));return map;
    }
    private static string Text(IReadOnlyDictionary<string,object?> r,string key)=>r[key] as string??throw new InvalidDataException("Invalid legacy text "+key);
    private static long Number(IReadOnlyDictionary<string,object?> r,string key)=>r[key] is long n?n:throw new InvalidDataException("Invalid legacy integer "+key);
    private static int Int(IReadOnlyDictionary<string,object?> r,string key)=>checked((int)Number(r,key));
    private static double Real(IReadOnlyDictionary<string,object?> r,string key)=>r[key] switch {double d when double.IsFinite(d)=>d,long l=>l,_=>throw new InvalidDataException("Invalid legacy real "+key)};
    private static NpgsqlCommand Command(NpgsqlConnection db,NpgsqlTransaction tx,string sql,params object[] values)
    {var cmd=new NpgsqlCommand(sql,db,tx);foreach(var value in values)cmd.Parameters.AddWithValue(value);return cmd;}
    private static async Task Exec(NpgsqlConnection db,NpgsqlTransaction tx,string sql,CancellationToken ct,params object[] values)
    {await using var cmd=Command(db,tx,sql,values);await cmd.ExecuteNonQueryAsync(ct);}
    private static async Task<object?> Scalar(NpgsqlConnection db,NpgsqlTransaction tx,string sql,CancellationToken ct,params object[] values)
    {await using var cmd=Command(db,tx,sql,values);return await cmd.ExecuteScalarAsync(ct);}
}
