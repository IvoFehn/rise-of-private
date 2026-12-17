using Npgsql;
using NpgsqlTypes;
using Rok.CharacterCreation;
using Rok.Persistence;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Rok.CharacterInitialization;

// Independent storage primitive. No SDK/gateway hook, native response, naming
// algorithm or original-rule certification is implemented by this module.
public sealed class CharacterInitializationStore : IAsyncDisposable
{
 private readonly NpgsqlDataSource _data;
 public const string SchemaName="character-initialization-v1";
 public CharacterInitializationStore(string connection)
 {
  var config=new NpgsqlConnectionStringBuilder(connection);
  if(config.Host!="127.0.0.1" || string.IsNullOrWhiteSpace(config.Password))throw new ArgumentException("Authenticated loopback PostgreSQL required");
  _data=NpgsqlDataSource.Create(config.ToString());
 }
 public ValueTask DisposeAsync()=>_data.DisposeAsync();
 public async Task InitializeSchema(CancellationToken ct=default)
 {
  await using var db=await _data.OpenConnectionAsync(ct);await using var tx=await db.BeginTransactionAsync(ct);
  await Scalar(db,tx,"SELECT pg_advisory_xact_lock(726510007)",ct);
  foreach(var (revision,assembly,name) in new[]{
   (1,typeof(PostgresStore).Assembly,"Rok.Persistence.Migrations.001_foundation.sql"),
   (4,typeof(OwnedRoleSelectionStore).Assembly,"Rok.Persistence.Migrations.004_owned_role_selection.sql"),
   (5,typeof(PendingCharacterStore).Assembly,"Rok.CharacterCreation.Migrations.005_pending_character_registration.sql")})
  {
   var prerequisite=await Migration(assembly,name,ct);
   if(await Scalar(db,tx,"SELECT checksum FROM schema_revisions WHERE revision=$1",ct,revision) as string!=Hash(prerequisite))
    throw new InvalidOperationException("Verified foundation, selection and registration migrations required");
  }
  // Revision 6 is already the persistence building-construction migration and
  // schema_revisions must equal the retained recovery export; this own schema
  // is therefore recorded in the separate own-schema ledger.
  var sql=await Migration(typeof(CharacterInitializationStore).Assembly,"Rok.CharacterInitialization.Migrations.character_initialization_v1.sql",ct);
  LocalSchemaLedger.Apply(db,tx,SchemaName,sql);
  await tx.CommitAsync(ct);
 }
 // withinTransaction runs once, only when the state is created, after all
 // start rows exist and before commit (e.g. start commander, spawn, power).
 public async Task<CharacterInitialization> Complete(long account,int kingdom,long character,long expectedSelectionRevision,
  BasicInitialState input,CancellationToken ct=default,Action<NpgsqlConnection,NpgsqlTransaction>? withinTransaction=null)
 {
  ct.ThrowIfCancellationRequested();
  ArgumentNullException.ThrowIfNull(input);
  if(account<1 || kingdom<1 || character<1 || expectedSelectionRevision<1)throw new ArgumentException("Invalid owned initialization identity");
  var frozen=input.Freeze();var state=frozen.State;
  await using var db=await _data.OpenConnectionAsync(ct);await using var tx=await db.BeginTransactionAsync(ct);
  if(await Scalar(db,tx,"SELECT id FROM accounts WHERE id=$1 FOR UPDATE",ct,account) is null)throw new UnauthorizedAccessException("Unknown account");
  await using(var select=new NpgsqlCommand("SELECT character_id,revision FROM account_role_selections WHERE account_id=$1",db,tx))
  {
   select.Parameters.AddWithValue(account);await using var r=await select.ExecuteReaderAsync(ct);
   if(!await r.ReadAsync(ct) || r.GetInt64(0)!=character || r.GetInt64(1)!=expectedSelectionRevision)
    throw new UnauthorizedAccessException("Stale or unselected initialization identity");
  }
  int civilization;string phase;
  await using(var own=new NpgsqlCommand("""
   SELECT c.civilization,n.phase FROM characters c JOIN native_character_registrations n
   ON n.character_id=c.id AND n.account_id=c.account_id AND n.kingdom_id=c.kingdom_id
   WHERE c.id=$1 AND c.account_id=$2 AND c.kingdom_id=$3 FOR UPDATE OF c,n
   """,db,tx))
  {
   own.Parameters.AddWithValue(character);own.Parameters.AddWithValue(account);own.Parameters.AddWithValue(kingdom);
   await using var r=await own.ExecuteReaderAsync(ct);
   if(!await r.ReadAsync(ct))throw new UnauthorizedAccessException("No owned pending registration");
   civilization=r.GetInt32(0);phase=r.GetString(1);
  }
  var prior=await Read(db,tx,account,character,ct);
  if(prior is not null)
  {
   if(phase!="initialized" || civilization!=prior.Civilization || civilization!=state.Civilization)
    throw new InvalidOperationException("Initialization lifecycle or civilization conflict");
   // Configuration changes cannot regrant or rewrite a committed start state.
   await tx.CommitAsync(ct);return prior with{Created=false};
  }
  if(phase!="awaiting-civilization" || civilization!=0)throw new InvalidOperationException("Registration is not awaiting initialization");
  foreach(var table in new[]{"resources","buildings","armies","character_values","marches","actions","durable_jobs","native_outbox","native_notification_cursors"})
  {
   // Optional simulation tables may not yet be installed in a minimal fixture.
   if(await Scalar(db,tx,"SELECT to_regclass($1) IS NOT NULL",ct,"public."+table) is not true)continue;
   if(await Scalar(db,tx,$"SELECT EXISTS(SELECT 1 FROM {table} WHERE character_id=$1)",ct,character) is true)
    throw new InvalidOperationException("Pending registration already has game state");
  }
  await Exec(db,tx,"INSERT INTO character_initialization_snapshots VALUES($1,$2,$3,$4) ON CONFLICT(revision,civilization) DO NOTHING",ct,
   state.Revision,state.Civilization,frozen.Checksum,frozen.Json);
  if(await Scalar(db,tx,"SELECT checksum FROM character_initialization_snapshots WHERE revision=$1 AND civilization=$2",ct,state.Revision,state.Civilization) as string!=frozen.Checksum)
   throw new InvalidOperationException("Initialization revision reused with different values");
  foreach(var (kind,amount) in state.Resources)await Exec(db,tx,"INSERT INTO resources VALUES($1,$2,$3)",ct,character,kind,amount);
  foreach(var b in state.Buildings)
  {
   await using var cmd=new NpgsqlCommand("INSERT INTO buildings VALUES($1,$2,$3,$4,$5,$6,$7,$8,$9,$10)",db,tx);
   cmd.Parameters.AddWithValue(character);cmd.Parameters.AddWithValue(b.Id);cmd.Parameters.AddWithValue(b.Kind);cmd.Parameters.AddWithValue(b.Level);
   AddNullable(cmd,NpgsqlDbType.Integer,b.X);AddNullable(cmd,NpgsqlDbType.Integer,b.Y);AddNullable(cmd,NpgsqlDbType.Integer,b.State);
   AddNullable(cmd,NpgsqlDbType.Bigint,b.BuildEndMs);AddNullable(cmd,NpgsqlDbType.Bigint,b.ProductionNumerator);AddNullable(cmd,NpgsqlDbType.Bigint,b.UpdatedMs);
   await cmd.ExecuteNonQueryAsync(ct);
  }
  foreach(var a in state.Armies)await Exec(db,tx,"INSERT INTO armies(character_id,hero_id,hero_level,skill_id,unit_id,unit_count) VALUES($1,$2,$3,$4,$5,$6)",ct,
   character,a.HeroId,a.HeroLevel,a.SkillId,a.UnitId,a.UnitCount);
  foreach(var (key,value) in state.Values)await Exec(db,tx,"INSERT INTO character_values VALUES($1,$2,$3)",ct,character,key,value);
  await Exec(db,tx,"UPDATE characters SET civilization=$2 WHERE id=$1",ct,character,state.Civilization);
  await Exec(db,tx,"UPDATE native_character_registrations SET phase='initialized' WHERE character_id=$1",ct,character);
  await Exec(db,tx,"INSERT INTO character_initializations(character_id,account_id,kingdom_id,civilization,rule_revision,snapshot_checksum,selection_revision) VALUES($1,$2,$3,$4,$5,$6,$7)",ct,
   character,account,kingdom,state.Civilization,state.Revision,frozen.Checksum,expectedSelectionRevision);
  var notice=JsonSerializer.Serialize(new{kind="character_initialized",characterId=character,civilization=state.Civilization,
   ruleRevision=state.Revision,snapshotChecksum=frozen.Checksum},BasicInitialState.Options);
  await Exec(db,tx,"INSERT INTO character_initialization_notices(character_id,payload_json) VALUES($1,$2)",ct,character,notice);
  withinTransaction?.Invoke(db,tx);
  await tx.CommitAsync(ct);
  return new(character,state.Civilization,state.Revision,frozen.Checksum,frozen.Json,expectedSelectionRevision,true);
 }
 public async Task<CharacterInitialization?> Read(long account,long character,CancellationToken ct=default)
 {await using var db=await _data.OpenConnectionAsync(ct);return await Read(db,null,account,character,ct);}
 public async Task<InitializationNotice?> Notice(long account,long character,CancellationToken ct=default)
 {
  await using var cmd=_data.CreateCommand("SELECT n.payload_json,n.acknowledged_at,i.civilization,i.rule_revision,i.snapshot_checksum FROM character_initialization_notices n JOIN character_initializations i ON i.character_id=n.character_id WHERE i.account_id=$1 AND n.character_id=$2");
  cmd.Parameters.AddWithValue(account);cmd.Parameters.AddWithValue(character);await using var r=await cmd.ExecuteReaderAsync(ct);
  if(!await r.ReadAsync(ct))return null;
  var json=r.GetString(0);using var document=JsonDocument.Parse(json);var payload=document.RootElement;
  if(!payload.TryGetProperty("kind",out var kind) || kind.ValueKind!=JsonValueKind.String || kind.GetString()!="character_initialized" ||
   !payload.TryGetProperty("characterId",out var id) || !id.TryGetInt64(out var recordedId) || recordedId!=character ||
   !payload.TryGetProperty("civilization",out var civ) || !civ.TryGetInt32(out var recordedCiv) || recordedCiv!=r.GetInt32(2) ||
   !payload.TryGetProperty("ruleRevision",out var revision) || revision.ValueKind!=JsonValueKind.String || revision.GetString()!=r.GetString(3) ||
   !payload.TryGetProperty("snapshotChecksum",out var checksum) || checksum.ValueKind!=JsonValueKind.String || checksum.GetString()!=r.GetString(4))
   throw new InvalidOperationException("Stored initialization notice differs from its committed identity");
  return new(character,json,r.IsDBNull(1)?null:r.GetFieldValue<DateTimeOffset>(1));
 }
 public async Task<bool> AcknowledgeNotice(long account,long character,string checksum,CancellationToken ct=default)
 {
  await using var cmd=_data.CreateCommand("""
   UPDATE character_initialization_notices n SET acknowledged_at=COALESCE(n.acknowledged_at,now())
   FROM character_initializations i WHERE i.character_id=n.character_id AND i.account_id=$1 AND n.character_id=$2 AND i.snapshot_checksum=$3
   AND n.payload_json::jsonb->>'kind'='character_initialized'
   AND n.payload_json::jsonb->>'characterId'=i.character_id::text
   AND n.payload_json::jsonb->>'civilization'=i.civilization::text
   AND n.payload_json::jsonb->>'ruleRevision'=i.rule_revision
   AND n.payload_json::jsonb->>'snapshotChecksum'=i.snapshot_checksum
   """);cmd.Parameters.AddWithValue(account);cmd.Parameters.AddWithValue(character);cmd.Parameters.AddWithValue(checksum);
  return await cmd.ExecuteNonQueryAsync(ct)==1;
 }
 private static async Task<CharacterInitialization?> Read(NpgsqlConnection db,NpgsqlTransaction? tx,long account,long character,CancellationToken ct)
 {
  await using var cmd=new NpgsqlCommand("""
   SELECT i.civilization,i.rule_revision,i.snapshot_checksum,s.snapshot_json,i.selection_revision
   FROM character_initializations i JOIN character_initialization_snapshots s ON s.revision=i.rule_revision AND s.civilization=i.civilization AND s.checksum=i.snapshot_checksum
   WHERE i.account_id=$1 AND i.character_id=$2
   """,db,tx);cmd.Parameters.AddWithValue(account);cmd.Parameters.AddWithValue(character);await using var r=await cmd.ExecuteReaderAsync(ct);
  if(!await r.ReadAsync(ct))return null;
  var json=r.GetString(3);var checksum=r.GetString(2);
  if(Hash(json)!=checksum)throw new InvalidOperationException("Stored initialization snapshot checksum differs");
  return new(character,r.GetInt32(0),r.GetString(1),checksum,json,r.GetInt64(4),false);
 }
 private static void AddNullable(NpgsqlCommand c,NpgsqlDbType type,object? value)=>c.Parameters.Add(new NpgsqlParameter{NpgsqlDbType=type,Value=value??DBNull.Value});
 private static async Task<object?> Scalar(NpgsqlConnection db,NpgsqlTransaction tx,string sql,CancellationToken ct,params object[] values)
 {await using var cmd=new NpgsqlCommand(sql,db,tx);foreach(var v in values)cmd.Parameters.AddWithValue(v);var result=await cmd.ExecuteScalarAsync(ct);return result is DBNull?null:result;}
 private static async Task Exec(NpgsqlConnection db,NpgsqlTransaction tx,string sql,CancellationToken ct,params object[] values)
 {await using var cmd=new NpgsqlCommand(sql,db,tx);foreach(var v in values)cmd.Parameters.AddWithValue(v);await cmd.ExecuteNonQueryAsync(ct);}
 private static async Task<string> Migration(Assembly assembly,string name,CancellationToken ct)
 {using var stream=assembly.GetManifestResourceStream(name)!;using var reader=new StreamReader(stream);return await reader.ReadToEndAsync(ct);}
 private static string Hash(string text)=>Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
}
