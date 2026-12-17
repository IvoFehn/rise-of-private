using Npgsql;
using NpgsqlTypes;
using System.Security.Cryptography;
using System.Text;

namespace Rok.CharacterCreation;

// Registration creates an owned identity awaiting civilization. No city,
// army, resources, completed tutorial, rewards or native success are invented.
// Integration with the original HTTP/gateway flow is a separate client gate.
public sealed class PendingCharacterStore : IAsyncDisposable
{
 private readonly NpgsqlDataSource _data;
 public PendingCharacterStore(string connection)
 {
  var config=new NpgsqlConnectionStringBuilder(connection);
  if(config.Host!="127.0.0.1" || string.IsNullOrWhiteSpace(config.Password))throw new ArgumentException("Authenticated loopback PostgreSQL required");
  _data=NpgsqlDataSource.Create(config.ToString());
 }
 public ValueTask DisposeAsync()=>_data.DisposeAsync();
 public async Task Initialize(CancellationToken ct=default)
 {
  await using var db=await _data.OpenConnectionAsync(ct);await using var tx=await db.BeginTransactionAsync(ct);
  await Execute(db,tx,"SELECT pg_advisory_xact_lock(726510006)",ct);
  // Existing migrations are prerequisites, not silently edited or replaced.
  foreach(var prerequisite in new[]{(1,"001_foundation.sql"),(4,"004_owned_role_selection.sql")})
  {
   using var original=typeof(Rok.Persistence.PostgresStore).Assembly.GetManifestResourceStream("Rok.Persistence.Migrations."+prerequisite.Item2)!;
   using var originalReader=new StreamReader(original);var originalSql=await originalReader.ReadToEndAsync(ct);
   var expected=Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(originalSql))).ToLowerInvariant();
   if(await Scalar(db,tx,"SELECT checksum FROM schema_revisions WHERE revision=$1",ct,prerequisite.Item1) as string!=expected)
    throw new InvalidOperationException("Verified foundation and owned-selection migrations are required");
  }
  using var stream=typeof(PendingCharacterStore).Assembly.GetManifestResourceStream("Rok.CharacterCreation.Migrations.005_pending_character_registration.sql")!;
  using var reader=new StreamReader(stream);var sql=await reader.ReadToEndAsync(ct);
  var hash=Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sql))).ToLowerInvariant();
  var prior=await Scalar(db,tx,"SELECT checksum FROM schema_revisions WHERE revision=5",ct);
  if(prior is null)
  {
   await Execute(db,tx,sql,ct);await Execute(db,tx,"INSERT INTO schema_revisions(revision,checksum) VALUES(5,$1)",ct,hash);
  }
  else if(prior as string!=hash)throw new InvalidOperationException("Installed registration migration differs; explicit migration required");
  await tx.CommitAsync(ct);
 }
 public async Task<PendingRegistration> Register(long account,int kingdom,string explicitLocalTestName,PendingRegistrationRules rules,CancellationToken ct=default)
 {
  rules.Validate();
  if(account<=0 || kingdom<=0 || string.IsNullOrWhiteSpace(explicitLocalTestName) || explicitLocalTestName.Length>80 || explicitLocalTestName.Any(char.IsControl))
   throw new ArgumentException("Invalid pending registration identity");
  await using var db=await _data.OpenConnectionAsync(ct);await using var tx=await db.BeginTransactionAsync(ct);
  // Shared with owned role selection: no concurrent creation/switch can lose
  // a pointer revision, bypass the count limit, or split creation from choice.
  if(await Scalar(db,tx,"SELECT id FROM accounts WHERE id=$1 FOR UPDATE",ct,account) is null)
   throw new UnauthorizedAccessException("Unknown local account");
  if(await Scalar(db,tx,"SELECT id FROM kingdoms WHERE id=$1",ct,kingdom) is null)
   throw new InvalidOperationException("Unknown local kingdom");
  var existing=await ReadPending(db,tx,account,kingdom,ct);var created=existing is null;
  if(existing is null)
  {
   var count=(long)(await Scalar(db,tx,"SELECT count(*) FROM characters WHERE account_id=$1 AND kingdom_id=$2",ct,account,kingdom))!;
   if(count>=rules.MaxPerKingdom)throw new CharacterLimitException();
   var character=(long)(await Scalar(db,tx,"INSERT INTO characters(account_id,kingdom_id,name,civilization) VALUES($1,$2,$3,0) RETURNING id",ct,account,kingdom,explicitLocalTestName))!;
   await Execute(db,tx,"INSERT INTO native_character_registrations(character_id,account_id,kingdom_id,rules_revision,max_per_kingdom) VALUES($1,$2,$3,$4,$5)",ct,
    character,account,kingdom,rules.Revision,rules.MaxPerKingdom);
   existing=(await ReadPending(db,tx,account,kingdom,ct))!;
  }
  // An uninitialized role is reused across retries and process restarts. Its
  // original name/policy/time are retained. A later intentional new role can
  // only be created after the real civilization/city initialization completes.
  if(existing.Civilization!=0)throw new InvalidOperationException("Pending character already has a civilization; lifecycle mismatch");
  long? previous=null;long revision=0;
  await using(var cmd=new NpgsqlCommand("SELECT character_id,revision FROM account_role_selections WHERE account_id=$1",db,tx))
  {
   cmd.Parameters.AddWithValue(account);await using var r=await cmd.ExecuteReaderAsync(ct);
   if(await r.ReadAsync(ct)){previous=r.GetInt64(0);revision=r.GetInt64(1);}
  }
  var changed=previous!=existing.CharacterId;
  if(changed)
  {
   revision=checked(revision+1);
   await Execute(db,tx,"""
    INSERT INTO account_role_selections(account_id,character_id,revision) VALUES($1,$2,$3)
    ON CONFLICT(account_id) DO UPDATE SET character_id=EXCLUDED.character_id,revision=EXCLUDED.revision,updated_at=now()
    """,ct,account,existing.CharacterId,revision);
   await using var history=new NpgsqlCommand("INSERT INTO account_role_selection_history(account_id,revision,character_id,previous_character_id) VALUES($1,$2,$3,$4)",db,tx);
   history.Parameters.AddWithValue(account);history.Parameters.AddWithValue(revision);history.Parameters.AddWithValue(existing.CharacterId);
   history.Parameters.Add(new NpgsqlParameter{NpgsqlDbType=NpgsqlDbType.Bigint,Value=(object?)previous??DBNull.Value});
   await history.ExecuteNonQueryAsync(ct);
  }
  await tx.CommitAsync(ct);
  return existing with{Created=created,SelectionChanged=changed,SelectionRevision=revision};
 }
 private static async Task<PendingRegistration?> ReadPending(NpgsqlConnection db,NpgsqlTransaction tx,long account,int kingdom,CancellationToken ct)
 {
  await using var cmd=new NpgsqlCommand("""
   SELECT n.character_id,c.name,c.civilization,n.rules_revision,n.max_per_kingdom,n.created_at
   FROM native_character_registrations n JOIN characters c
   ON c.id=n.character_id AND c.account_id=n.account_id AND c.kingdom_id=n.kingdom_id
   WHERE n.account_id=$1 AND n.kingdom_id=$2 AND n.phase='awaiting-civilization'
   """,db,tx);
  cmd.Parameters.AddWithValue(account);cmd.Parameters.AddWithValue(kingdom);await using var r=await cmd.ExecuteReaderAsync(ct);
  return await r.ReadAsync(ct)?new(account,kingdom,r.GetInt64(0),r.GetString(1),r.GetInt32(2),r.GetString(3),r.GetInt32(4),r.GetFieldValue<DateTimeOffset>(5),false,false,0):null;
 }
 private static async Task<object?> Scalar(NpgsqlConnection db,NpgsqlTransaction tx,string sql,CancellationToken ct,params object[] values)
 {
  await using var cmd=new NpgsqlCommand(sql,db,tx);foreach(var v in values)cmd.Parameters.AddWithValue(v);
  var value=await cmd.ExecuteScalarAsync(ct);return value is DBNull?null:value;
 }
 private static async Task Execute(NpgsqlConnection db,NpgsqlTransaction tx,string sql,CancellationToken ct,params object[] values)
 {
  await using var cmd=new NpgsqlCommand(sql,db,tx);foreach(var v in values)cmd.Parameters.AddWithValue(v);await cmd.ExecuteNonQueryAsync(ct);
 }
}
public sealed record PendingRegistration(long AccountId,int KingdomId,long CharacterId,string Name,int Civilization,
 string RulesRevision,int MaxPerKingdom,DateTimeOffset CreatedAt,bool Created,bool SelectionChanged,long SelectionRevision);
public sealed class CharacterLimitException():Exception("Native client character limit reached");
