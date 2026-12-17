using Npgsql;
using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;

namespace Rok.ConstructionV231;

// Original schema-zero rows; the admission set and one queue are explicit local
// candidate policies. No original queue, discount, instant or bonus rules claimed.
public sealed record ConstructionRules(string Revision,string GlobalHash,string CatalogHash,int MaxActive,
    Dictionary<(int Type,int Level),Dictionary<string,JsonElement>> Buildings,
    Dictionary<int,Dictionary<string,JsonElement>> Limits,int[] AdmittedTypes)
{
 public IReadOnlyDictionary<int,int> CitySizes { get; init; }=new Dictionary<int,int>{{1,41},{2,41},{3,41}};
 public string? ExtensionRevision { get; init; }
 public string? ExtensionHash { get; init; }
 // Own documented rule revision (local-game-*) when admitted by LocalGameRules.
 public string? LocalRevision { get; init; }
 public static string Hash(byte[] bytes)=>Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
 public static string TermsHash(JsonElement value)
 {
  using var stream=new MemoryStream();using(var writer=new Utf8JsonWriter(stream))Write(value,writer);return Hash(stream.ToArray());
  static void Write(JsonElement e,Utf8JsonWriter w)
  {
   if(e.ValueKind==JsonValueKind.Object){w.WriteStartObject();foreach(var p in e.EnumerateObject().OrderBy(p=>p.Name,StringComparer.Ordinal)){w.WritePropertyName(p.Name);Write(p.Value,w);}w.WriteEndObject();}
   else if(e.ValueKind==JsonValueKind.Array){w.WriteStartArray();foreach(var x in e.EnumerateArray())Write(x,w);w.WriteEndArray();}
   else e.WriteTo(w);
  }
 }
 public static ConstructionRules Load(string globalPath,string catalogPath)
 {
  var global=File.ReadAllBytes(globalPath);using var gd=JsonDocument.Parse(global);var g=gd.RootElement;
  if(g.GetProperty("clientBuild").GetString()!="1.1.12.20")throw new InvalidDataException("Exact client build required");
  var policy=g.GetProperty("nativeConstructionV231");var bytes=File.ReadAllBytes(catalogPath);var hash=Hash(bytes);
  if(hash!=policy.GetProperty("catalogSha256").GetString() || hash!="786e1ccd4e07cdadf5443b1b37d995556ae6fe65448b857867686d28bbd3972b")throw new InvalidDataException("Independent original catalog binding required");
  if(policy.GetProperty("maxActive").GetInt32()!=1 || policy.GetProperty("originalQueueRulesAccepted").GetBoolean() || policy.GetProperty("overrides").GetArrayLength()!=0)throw new InvalidDataException("Only original terms and explicit local single queue admitted");
  var admitted=policy.GetProperty("admittedTypes").EnumerateArray().Select(x=>x.GetInt32()).ToArray();
  if(!admitted.SequenceEqual(new[]{14}))throw new InvalidDataException("New building types require native candidate gates");
  if(g.TryGetProperty("nativeScoutCampV898",out var scout))
  {
   var expected=new[]{"schema","admittedTypes","overrides","catalogSha256","originalQueueRulesAccepted","verification"};
   if(!scout.EnumerateObject().Select(p=>p.Name).Order().SequenceEqual(expected.Order()) || scout.GetProperty("schema").GetInt32()!=0 || !scout.GetProperty("admittedTypes").EnumerateArray().Select(v=>v.GetInt32()).SequenceEqual(new[]{28}) || scout.GetProperty("overrides").GetArrayLength()!=0 || scout.GetProperty("catalogSha256").GetString()!=hash || scout.GetProperty("originalQueueRulesAccepted").GetBoolean())throw new InvalidDataException("Exact original Scout candidate policy required");
   Rok.Progression.NativeSkillConfigurationAdmission.Require(File.ReadAllText(globalPath));
   var verification=scout.GetProperty("verification");var proofPath=verification.GetProperty("path").GetString()!;
   if(Hash(File.ReadAllBytes(proofPath))!=verification.GetProperty("sha256").GetString())throw new InvalidDataException("Actual native Scout preview witness changed");
   using var proof=JsonDocument.Parse(File.ReadAllBytes(proofPath));var p=proof.RootElement;
   if(!p.GetProperty("verified").GetBoolean() || !p.GetProperty("originalScoutMenuAndGreenDefaultPreviewAccepted").GetBoolean() || !p.GetProperty("all71TablesUnchanged").GetBoolean() || !p.GetProperty("noOriginalConstructionRequestSent").GetBoolean())throw new InvalidDataException("Unpaid original Scout UI proof required");
   admitted=new[]{14,28};
  }
  using var doc=JsonDocument.Parse(bytes);
  Dictionary<string,JsonElement>[] Table(string name)
  {
   var t=doc.RootElement.GetProperty("tables").EnumerateArray().Single(x=>x.GetProperty("name").GetString()==name);
   var fields=t.GetProperty("columns").EnumerateArray().Select(x=>x.GetProperty("name").GetString()!).ToArray();
   return t.GetProperty("rows").EnumerateArray().Select(row=>
   {
    var values=row.EnumerateArray().ToArray();if(values.Length!=fields.Length)throw new InvalidDataException("Incomplete original row");
    return fields.Select((f,i)=>(f,values[i])).ToDictionary(x=>x.f,x=>x.Item2.Clone(),StringComparer.Ordinal);
   }).Where(row=>row["Schema"].GetInt64()==0).ToArray();
  }
  var rows=Table("building_Building").ToDictionary(x=>(x["Type"].GetInt32(),x["Level"].GetInt32()));
  var limits=Table("building_CountLimitNew").ToDictionary(x=>x["ID"].GetInt32());
  return new(g.GetProperty("revision").GetString()!,Hash(global),hash,1,rows,limits,admitted);
 }
 public Dictionary<string,JsonElement> Row(int type,int level)=>Buildings.TryGetValue((type,level),out var r)?r:throw new InvalidDataException("Missing exact original building row");
}

public sealed record ConstructionJob(long Id,long Account,long Character,string Building,int Type,int X,int Y,
 long Start,long Due,long Duration,string State,string Revision,string Terms,string TermsSha256);
public sealed record ConstructionResult(bool Success,string Reason,ConstructionJob? Job,bool Replayed=false);
public sealed record ConstructionDelivery(long Cursor,ConstructionJob[] Jobs);

public sealed class ConstructionStore:IDisposable
{
 private readonly NpgsqlDataSource _data;private readonly ConstructionRules _rules;private readonly TimeProvider _clock;
 private readonly Action<NpgsqlConnection,NpgsqlTransaction,long,long,long> _finish;
 public ConstructionStore(string connection,ConstructionRules rules,Action<NpgsqlConnection,NpgsqlTransaction,long,long,long> finish,TimeProvider? clock=null)
 {
  var c=new NpgsqlConnectionStringBuilder(connection);
  if(c.Host!="127.0.0.1" || c.Port!=15432 || string.IsNullOrEmpty(c.Password) || !System.Text.RegularExpressions.Regex.IsMatch(c.Database??"","^rok_dgwt_[a-f0-9]{32}$"))throw new ArgumentException("Owned authenticated loopback database required");
  _rules=rules;_clock=clock??TimeProvider.System;_finish=finish??throw new ArgumentNullException(nameof(finish));_data=NpgsqlDataSource.Create(c.ToString());
  using var db=_data.OpenConnection();using var tx=db.BeginTransaction();
  Exec(db,tx,"""
   CREATE TABLE IF NOT EXISTS native_construction_v231_jobs(
    id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    account_id bigint NOT NULL REFERENCES accounts(id),character_id bigint NOT NULL REFERENCES characters(id),
    building_id text NOT NULL,type integer NOT NULL CHECK(type>0),x integer NOT NULL,y integer NOT NULL,
    start_ms bigint NOT NULL,due_ms bigint NOT NULL,duration_ms bigint NOT NULL CHECK(duration_ms>=0),
    state text NOT NULL CHECK(state IN ('building','completed')),
    rule_revision text NOT NULL,terms jsonb NOT NULL,terms_sha256 text NOT NULL CHECK(length(terms_sha256)=64),completed_ms bigint,
    FOREIGN KEY(character_id,building_id) REFERENCES buildings(character_id,id),
    UNIQUE(character_id,building_id),CHECK(due_ms=start_ms+duration_ms),
    CHECK((state='completed')=(completed_ms IS NOT NULL)));
   CREATE UNIQUE INDEX IF NOT EXISTS native_construction_v231_one_active
    ON native_construction_v231_jobs(character_id) WHERE state='building';
   CREATE TABLE IF NOT EXISTS native_construction_v231_outbox(
    id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,job_id bigint NOT NULL REFERENCES native_construction_v231_jobs(id),
    character_id bigint NOT NULL REFERENCES characters(id),kind text NOT NULL CHECK(kind IN ('begin','complete')),
    payload jsonb NOT NULL,created_ms bigint NOT NULL,UNIQUE(job_id,kind));
   CREATE TABLE IF NOT EXISTS native_construction_v231_power_events(
    job_id bigint PRIMARY KEY REFERENCES native_construction_v231_jobs(id),
    account_id bigint NOT NULL,character_id bigint NOT NULL REFERENCES native_power_v105_state(character_id),
    observed_power bigint NOT NULL,old_peak bigint NOT NULL,new_peak bigint NOT NULL,components jsonb NOT NULL,
    CHECK(new_peak>=old_peak AND new_peak>=observed_power));
   CREATE TABLE IF NOT EXISTS native_construction_v231_quarantine(
    job_id bigint PRIMARY KEY REFERENCES native_construction_v231_jobs(id),character_id bigint NOT NULL REFERENCES characters(id),
    attempts integer NOT NULL CHECK(attempts>0),error_type text NOT NULL,message text NOT NULL,quarantined_ms bigint NOT NULL,revision text NOT NULL);
   """);tx.Commit();
 }
 private long Now=>_clock.GetUtcNow().ToUnixTimeMilliseconds();
 private static NpgsqlCommand Cmd(NpgsqlConnection db,NpgsqlTransaction tx,string sql,params object[] values)
 {var c=new NpgsqlCommand(sql,db,tx);foreach(var v in values)c.Parameters.AddWithValue(v);return c;}
 private static int Exec(NpgsqlConnection db,NpgsqlTransaction tx,string sql,params object[] values){using var c=Cmd(db,tx,sql,values);return c.ExecuteNonQuery();}
 private static object? Scalar(NpgsqlConnection db,NpgsqlTransaction tx,string sql,params object[] values){using var c=Cmd(db,tx,sql,values);return c.ExecuteScalar();}
 private static void Own(NpgsqlConnection db,NpgsqlTransaction tx,long account,long character)
 {if(Scalar(db,tx,"SELECT id FROM characters WHERE id=$1 AND account_id=$2 FOR UPDATE",character,account) is not long)throw new UnauthorizedAccessException("Foreign construction character");}
 private const string Columns="id,account_id,character_id,building_id,type,x,y,start_ms,due_ms,duration_ms,state,rule_revision,terms::text,terms_sha256";
 private static ConstructionJob Job(NpgsqlDataReader r)=>new(r.GetInt64(0),r.GetInt64(1),r.GetInt64(2),r.GetString(3),r.GetInt32(4),r.GetInt32(5),r.GetInt32(6),r.GetInt64(7),r.GetInt64(8),r.GetInt64(9),r.GetString(10),r.GetString(11),r.GetString(12),r.GetString(13));
 private static long N(Dictionary<string,JsonElement> row,string field)=>row[field].GetInt64();
 private static void Event(NpgsqlConnection db,NpgsqlTransaction tx,ConstructionJob j,string kind,long now)
 =>Exec(db,tx,"INSERT INTO native_construction_v231_outbox(job_id,character_id,kind,payload,created_ms) VALUES($1,$2,$3,$4::jsonb,$5)",j.Id,j.Character,kind,JsonSerializer.Serialize(j),now);
 // local-crystal-v1 / local-amber-v1 (LocalEndgameStore): (character,type) -> admitted Lost Kingdom season building; null = off.
 public static Func<long,int,bool>? SpecialAdmission {get;set;}
 // Captured in the terms of a specially admitted job (crystal buildings and Heliamber mines alike), so its completion
 // does not depend on the season still running.
 public const string SpecialAdmissionRevision="local-crystal-v1";
 // A job admitted at its start: ordinary admitted type, captured special admission, or (jobs from before the
 // captured flag) the special admission still holding for the character.
 private bool AdmittedAtCompletion(ConstructionJob job,JsonElement terms)=>_rules.AdmittedTypes.Contains(job.Type) ||
  terms.TryGetProperty("specialAdmission",out var s) && s.ValueKind==JsonValueKind.String && s.GetString()==SpecialAdmissionRevision ||
  SpecialAdmission?.Invoke(job.Character,job.Type)==true;
 private bool AdmittedType(ConstructionJob job,JsonElement terms)=>AdmittedAtCompletion(job,terms)?true:
  throw new InvalidDataException($"Construction type {job.Type} (job {job.Id}) is neither an admitted type nor a captured special admission");
 // ---- local-construction-retry-v1: bounded retries of a failing completion -------------------------------
 // A deterministic completion failure (inconsistent terms, missing rows, ...) is retried with back-off
 // (1, 2, 4, 8 s) and quarantined after MaxCompletionAttempts: the job stays 'building' in its own table
 // but is listed in native_construction_v231_quarantine and never selected again. Database connectivity
 // failures (NpgsqlException) are retried with back-off and never quarantined.
 public const int MaxCompletionAttempts=5;
 // (job id, exception, attempt, quarantined): the host logs it with the stack trace.
 public Action<long,Exception,int,bool>? CompletionFailed {get;set;}
 private readonly Dictionary<long,(int Attempts,long NextMs)> _failures=new();
 public ConstructionResult Begin(long account,long character,int type,int x,int y,bool instant,bool discount)
 {
  using var db=_data.OpenConnection();using var tx=db.BeginTransaction();Own(db,tx,account,character);
  ConstructionResult Fail(string reason){Rok.Persistence.LocalRejectionLog.Report("ApiNewBuildingReq",reason,type,x,y);return new(false,reason,null);}
  // local-speedup-v1 (own rule): instant new building paid with gems.
  // Own rules local-crystal-v1/local-amber-v1: Lost Kingdom season buildings (Crystal Factory/Tech, Heliamber mines) while the
  // season runs; their crystal/Heliamber costs are paid from the season wallet (LocalLostLandResources).
  var special=SpecialAdmission?.Invoke(character,type)==true && !instant && !discount;
  if(!special && (!_rules.AdmittedTypes.Contains(type) || instant && !LocalInstantConstruction.Allowed || discount))return Fail("unverified-construction-variant");
  var row=_rules.Row(type,1);
  if(N(row,"Enable")!=1 || new[]{"LostLand","TimeLimit","Crystal","Amber","Gem","ItemType1","ItemCnt1","NeedBagItem"}.Any(k=>N(row,k)!=0 && !(special && k is "LostLand" or "Crystal" or "Amber")))return Fail("unverified-special-construction");
  // Repeating the same hospital intent is a local candidate policy, not a claim
  // about original request nonce semantics. Ownership still precedes replay.
  ConstructionJob? previous;
  using(var c=Cmd(db,tx,$"SELECT {Columns} FROM native_construction_v231_jobs WHERE character_id=$1 AND type=$2 AND x=$3 AND y=$4",character,type,x,y))
  using(var r=c.ExecuteReader())previous=r.Read()?Job(r):null;
  if(previous is not null)
  {
   // An old level-one creation must never overwrite a later upgraded model.
   if(Scalar(db,tx,"SELECT EXISTS(SELECT 1 FROM buildings WHERE character_id=$1 AND id=$2 AND kind=$3 AND native_schema=0 AND x=$4 AND y=$5 AND ((level=0 AND state=3 AND build_end_ms=$6 AND $7='building') OR (level=1 AND state=1 AND build_end_ms IS NULL AND $7='completed')))",character,previous.Building,type.ToString(CultureInfo.InvariantCulture),x,y,Effective(db,tx,previous).Due,previous.State) is not true)
       return Fail("construction-intent-no-longer-current");
   tx.Commit();return new(true,"same-owned-intent",previous,true);
  }
  var buildings=new List<(string Id,int Type,int Level,int X,int Y,int State,long Schema)>();
  using(var c=Cmd(db,tx,"SELECT id,kind,level,coalesce(x,0),coalesce(y,0),coalesce(state,1),native_schema FROM buildings WHERE character_id=$1",character))
  using(var r=c.ExecuteReader())while(r.Read())buildings.Add((r.GetString(0),r.GetString(1)=="city_hall"?1:int.Parse(r.GetString(1),CultureInfo.InvariantCulture),r.GetInt32(2),r.GetInt32(3),r.GetInt32(4),r.GetInt32(5),r.GetInt64(6)));
  if(buildings.Any(b=>b.Schema!=0))return Fail("unverified-city-schema");
  var hall=buildings.SingleOrDefault(b=>b.Type==1 && b.State is 1 or 2);
  if(hall.Id is null || !_rules.Limits.TryGetValue(type,out var limit) || !limit.TryGetValue("Level_"+hall.Level,out var max))return Fail("original-count-limit-absent");
  if(!_rules.CitySizes.TryGetValue(hall.Level,out var citySize) || citySize<1 || citySize%2!=1)return Fail("unverified-expanded-city-layout");
  if(buildings.Count(b=>b.Type==type && b.State!=4)>=max.GetInt32())return Fail("building-count-limit");
  for(var i=1;i<=3;i++)
  {
   var pt=N(row,"PreType"+i);var pl=N(row,"PreLevel"+i);
   if((pt==0)!=(pl==0))return Fail("unverified-prerequisite-pair");
   if(pt>0 && !buildings.Any(b=>b.Type==pt && b.Level>=pl && b.State is 1 or 2))return Fail("building-prerequisite-unmet");
  }
  if(!instant && (LocalBuildQueue.Current is {} queue?queue.Full(db,tx,character):buildings.Any(b=>b.State is 2 or 3) || Scalar(db,tx,"SELECT EXISTS(SELECT 1 FROM durable_jobs WHERE character_id=$1 AND completed_ms IS NULL AND kind IN ('building_upgrade','farm_complete'))",character) is true || Scalar(db,tx,"SELECT EXISTS(SELECT 1 FROM native_construction_v231_jobs WHERE character_id=$1 AND state='building')",character) is true) ||
     instant && Scalar(db,tx,"SELECT EXISTS(SELECT 1 FROM native_construction_v231_jobs WHERE character_id=$1 AND state='building')",character) is true)return Fail("local-construction-queue-full");
  var width=checked((int)N(row,"Width"));var length=checked((int)N(row,"Length"));
  // Original ordinary city cells are centred, with minimum-corner footprints.
  // Only explicitly admitted citysize_CitySize rows supply the outer boundary.
  var min=-(citySize/2);var end=citySize/2+1;
  if(width<1 || length<1 || row["ZoneX"].GetString()!="all" || x<min || y<min || (long)x+width>end || (long)y+length>end)return Fail("invalid-building-position");
  foreach(var b in buildings.Where(b=>b.State!=4))
  {
   var other=_rules.Row(b.Type,Math.Max(b.Level,1));var ow=N(other,"Width");var ol=N(other,"Length");
   // City Wall (6) and Watchtower (8, original footprint 0) occupy no city cells.
   if(ow==0 || ol==0){if(b.Type is 6 or 8)continue;return Fail("unverified-zero-building-footprint");}
   var anchor=b.Type==1?NativeCityGeometry.TownCenterPosition():(b.X,b.Y);
   if(x<(long)anchor.Item1+ow && (long)x+width>anchor.Item1 && y<(long)anchor.Item2+ol && (long)y+length>anchor.Item2)return Fail("occupied-building-position");
  }
  var costs=new[]{("food","Food"),("wood","Wood"),("stone","Stone"),("gold","Coin")}.ToDictionary(p=>p.Item1,p=>N(row,p.Item2));
  var shortfall=new Dictionary<string,long>();
  foreach(var (kind,cost) in costs){if(cost<0 || Scalar(db,tx,"SELECT amount FROM resources WHERE character_id=$1 AND kind=$2",character,kind) is not long balance || balance<cost && !instant)return Fail("insufficient-construction-resources");if(balance<cost)shortfall[kind]=cost-balance;}
  if(special && !LocalLostLandResources.Affordable(db,tx,character,row))return Fail("insufficient-construction-resources");
  // Own rule local-research-v1: completed techniques' Building_Speed, if configured.
  var now=Now;var baseDuration=checked(N(row,"BuildingTime")*1000);
  var buildingSpeed=Rok.Persistence.LocalBuffs.Current?.GetBuff(db,tx,character,Rok.Persistence.LocalBuffTypes.BuildingSpeed)??0;
  var duration=Rok.Persistence.LocalBuffs.ApplyRounded(baseDuration,buildingSpeed);
  // Integration wave2: the instant price uses the shortened time like local-seckill-v1.
  var instantGems=instant?LocalInstantConstruction.Gems(row,shortfall,buildingSpeed):0;
  if(instant && !LocalInstantConstruction.CanPay(db,tx,character,instantGems))return Fail("insufficient-construction-resources");
  var start=instant?checked(now-duration):now;var due=checked(start+duration);var id="local-building-"+Guid.NewGuid().ToString("N");
  var terms=Rok.Persistence.LocalBuffs.AttachToTerms(JsonSerializer.Serialize(new{originalRow=row,sourceRowId=N(row,"ID"),schema=0,type,x,y,width,length,costs,durationMs=duration,ruleRevision=_rules.Revision,globalHash=_rules.GlobalHash,catalogHash=_rules.CatalogHash,extensionRevision=_rules.ExtensionRevision,extensionHash=_rules.ExtensionHash,localRevision=_rules.LocalRevision,citySize,localQueueMax=_rules.MaxActive,originalQueueRulesAccepted=false}),
   Rok.Persistence.LocalBuffTypes.BuildingSpeed,buildingSpeed,baseDuration,duration);
  if(instant)terms=LocalInstantConstruction.WithTerms(terms,instantGems,shortfall);
  if(special && !_rules.AdmittedTypes.Contains(type)){var node=System.Text.Json.Nodes.JsonNode.Parse(terms)!.AsObject();node["specialAdmission"]=SpecialAdmissionRevision;terms=LocalLostLandResources.WithTerms(node.ToJsonString(),row);}
  using var capturedTerms=JsonDocument.Parse(terms);var termsHash=ConstructionRules.TermsHash(capturedTerms.RootElement);
  foreach(var (kind,full) in costs)if(full-shortfall.GetValueOrDefault(kind) is var cost && cost>0 && Exec(db,tx,"UPDATE resources SET amount=amount-$3 WHERE character_id=$1 AND kind=$2 AND amount>=$3",character,kind,cost)!=1)throw new InvalidDataException("Construction cost reservation lost owner lock");
  LocalInstantConstruction.Pay(db,tx,character,instantGems,id);
  if(special)LocalLostLandResources.Debit(db,tx,character,row,now,"construction",new{Type=type,Building=id});
  Exec(db,tx,"INSERT INTO buildings(character_id,id,kind,level,x,y,state,build_end_ms,native_schema) VALUES($1,$2,$3,0,$4,$5,3,$6,0)",character,id,type.ToString(CultureInfo.InvariantCulture),x,y,due);
  ConstructionJob job;
  using(var c=Cmd(db,tx,$"INSERT INTO native_construction_v231_jobs(account_id,character_id,building_id,type,x,y,start_ms,due_ms,duration_ms,state,rule_revision,terms,terms_sha256) VALUES($1,$2,$3,$4,$5,$6,$7,$8,$9,'building',$10,$11::jsonb,$12) RETURNING {Columns}",account,character,id,type,x,y,start,due,duration,_rules.Revision,terms,termsHash))
  using(var r=c.ExecuteReader()){if(!r.Read())throw new InvalidDataException("Construction job absent");job=Job(r);}
  Event(db,tx,job,"begin",now);tx.Commit();return new(true,"construction-started",job);
 }
 public int AdvanceDue(CancellationToken cancellation=default)
 {
  var now=Now;var due=new List<(long Account,long Character,long Id)>();
  using(var db=_data.OpenConnection())
  {
   using(var c=Cmd(db,null!,"SELECT j.account_id,j.character_id,j.id FROM native_construction_v231_jobs j WHERE j.state='building' AND j.due_ms<=$1 AND NOT EXISTS(SELECT 1 FROM native_construction_v231_quarantine q WHERE q.job_id=j.id) ORDER BY j.id",now))using(var r=c.ExecuteReader())while(r.Read())due.Add((r.GetInt64(0),r.GetInt64(1),r.GetInt64(2)));
   // Own rule local-alliance-v1: deadlines shortened by alliance helps.
   var quarantined=new HashSet<long>();
   using(var c=Cmd(db,null!,"SELECT job_id FROM native_construction_v231_quarantine"))using(var r=c.ExecuteReader())while(r.Read())quarantined.Add(r.GetInt64(0));
   due.AddRange(Rok.Persistence.LocalHelpEffects.HelpedDue(db,Rok.Persistence.LocalHelpEffects.Construction,now).Where(x=>!due.Contains(x) && !quarantined.Contains(x.Id)));
  }
  var completed=0;System.Runtime.ExceptionServices.ExceptionDispatchInfo? first=null;
  foreach(var d in due)
  {
   cancellation.ThrowIfCancellationRequested();
   lock(_failures)if(_failures.TryGetValue(d.Id,out var f) && now<f.NextMs)continue; // back-off
   try{if(CompleteOne(d,now))completed++;lock(_failures)_failures.Remove(d.Id);}
   catch(OperationCanceledException) when(cancellation.IsCancellationRequested){throw;}
   // Every due job gets its own attempt; the first failure is rethrown after the pass (callers see it unchanged).
   catch(Exception e){RecordFailure(d.Character,d.Id,e,now);first??=System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(e);}
  }
  first?.Throw();
  return completed;
 }
 private void RecordFailure(long character,long jobId,Exception error,long now)
 {
  int attempts;bool quarantine;
  lock(_failures)
  {
   attempts=(_failures.TryGetValue(jobId,out var f)?f.Attempts:0)+1;
   quarantine=error is not (NpgsqlException or TimeoutException) && attempts>=MaxCompletionAttempts;
   _failures[jobId]=(attempts,checked(now+Math.Min(60_000L,1000L<<Math.Min(attempts-1,6))));
  }
  if(quarantine)
   try
   {
    using var db=_data.OpenConnection();using var tx=db.BeginTransaction();
    Exec(db,tx,"INSERT INTO native_construction_v231_quarantine(job_id,character_id,attempts,error_type,message,quarantined_ms,revision) VALUES($1,$2,$3,$4,$5,$6,'local-construction-retry-v1') ON CONFLICT(job_id) DO NOTHING",
     jobId,character,attempts,error.GetType().Name,error.Message,now);
    tx.Commit();lock(_failures)_failures.Remove(jobId);
   }
   catch(Exception){quarantine=false;} // retried later; the next failure tries the quarantine again
  try{CompletionFailed?.Invoke(jobId,error,attempts,quarantine);}catch(Exception){} // diagnostics never change the result
 }
 private bool CompleteOne((long Account,long Character,long Id) d,long now)
 {
  {
   using var db=_data.OpenConnection();using var tx=db.BeginTransaction();Own(db,tx,d.Account,d.Character);ConstructionJob? job;
   using(var c=Cmd(db,tx,$"SELECT {Columns} FROM native_construction_v231_jobs WHERE id=$1 AND character_id=$2 AND state='building' FOR UPDATE",d.Id,d.Character))using(var r=c.ExecuteReader())job=r.Read()?Job(r):null;
   if(job is null || now<Effective(db,tx,job).Due){tx.Commit();return false;}
   using var terms=JsonDocument.Parse(job.Terms);var t=terms.RootElement;
   if(ConstructionRules.TermsHash(t)!=job.TermsSha256)throw new InvalidDataException("Captured construction snapshot checksum changed");
   LocalLostLandResources.Validate(_rules.Row(job.Type,1),t);
   if(t.GetProperty("sourceRowId").GetInt64()!=checked(job.Type*100+1) || t.GetProperty("type").GetInt32()!=job.Type || !AdmittedType(job,t) || t.GetProperty("durationMs").GetInt64()!=job.Duration || !Rok.Persistence.LocalBuffs.MatchesTerms(t,Rok.Persistence.LocalBuffTypes.BuildingSpeed,checked(N(_rules.Row(job.Type,1),"BuildingTime")*1000),job.Duration) || checked(job.Start+job.Duration)!=job.Due || t.GetProperty("ruleRevision").GetString()!=job.Revision || t.GetProperty("catalogHash").GetString()!=_rules.CatalogHash)throw new InvalidDataException("Stored original construction terms inconsistent");
   var captured=t.GetProperty("originalRow");var original=_rules.Row(job.Type,1);
   if(captured.EnumerateObject().Count()!=original.Count || original.Any(p=>!captured.TryGetProperty(p.Key,out var v) || (p.Value.ValueKind==JsonValueKind.String?v.GetString()!=p.Value.GetString():v.GetInt64()!=p.Value.GetInt64())))throw new InvalidDataException("Captured original construction row changed");
   if(t.GetProperty("x").GetInt32()!=job.X || t.GetProperty("y").GetInt32()!=job.Y || t.GetProperty("schema").GetInt32()!=0 || t.GetProperty("globalHash").GetString()?.Length!=64 || t.GetProperty("localQueueMax").GetInt32()!=1 || t.GetProperty("originalQueueRulesAccepted").GetBoolean())throw new InvalidDataException("Captured construction identity/policy changed");
   if(Exec(db,tx,"UPDATE buildings SET level=1,state=1,build_end_ms=NULL WHERE character_id=$1 AND id=$2 AND kind=$6 AND native_schema=0 AND level=0 AND state=3 AND x=$3 AND y=$4 AND build_end_ms=$5",job.Character,job.Building,job.X,job.Y,Effective(db,tx,job).Due,job.Type.ToString(CultureInfo.InvariantCulture))!=1)throw new InvalidDataException("Exact pending construction state missing");
   if(Exec(db,tx,"UPDATE native_construction_v231_jobs SET state='completed',completed_ms=$2 WHERE id=$1 AND state='building'",job.Id,now)!=1)throw new InvalidDataException("Construction task changed");
   job=job with{State="completed"};Event(db,tx,job,"complete",now);_finish(db,tx,job.Account,job.Character,job.Id);tx.Commit();return true;
  }
 }
 public ConstructionDelivery Delivery(long account,long character,long after,bool all=false)
 {
  using var db=_data.OpenConnection();using var tx=db.BeginTransaction();Own(db,tx,account,character);var jobs=new List<ConstructionJob>();
  using(var c=Cmd(db,tx,$"SELECT {string.Join(',',Columns.Split(',').Select(c=>c=="terms::text"?"j.terms::text":"j."+c))} FROM native_construction_v231_jobs j WHERE j.character_id=$1 AND ($2 OR EXISTS(SELECT 1 FROM native_construction_v231_outbox o WHERE o.job_id=j.id AND (o.kind='complete' OR o.kind LIKE 'help:%') AND o.id>$3)) ORDER BY j.id",character,all,after))
  using(var r=c.ExecuteReader())while(r.Read())jobs.Add(Job(r));
  // Own rule local-alliance-v1: deliver the helped deadline of a running construction.
  jobs=jobs.Select(j=>j.State=="building"?Effective(db,tx,j):j).ToList();
  var cursor=(long)Scalar(db,tx,"SELECT coalesce(max(id),0) FROM native_construction_v231_outbox WHERE character_id=$1",character)!;tx.Commit();return new(cursor,jobs.ToArray());
 }
 // Own rule local-alliance-v1: the captured job keeps due_ms; helps shorten it.
 private static ConstructionJob Effective(NpgsqlConnection db,NpgsqlTransaction tx,ConstructionJob job)
  =>Rok.Persistence.LocalHelpEffects.Reduction(db,tx,Rok.Persistence.LocalHelpEffects.Construction,job.Id) is var help && help>0?job with{Due=checked(job.Due-help)}:job;
 public void Dispose()=>_data.Dispose();
}
