using Npgsql;
using Rok.CityUpgradeV286;
using Rok.PowerV131;
using Rok.ConstructionV231;
using Rok.HospitalUpgradeV264;
using Rok.CityUpgradeV294;
using System.Text.Json;
using Rok.Persistence;

public static class CityUpgradeComponentChecks
{
 // Pure checks use authenticated catalogue rows; no connection, fixture DB or native client.
 public static int RunOrdinaryMilitaryRules(CityUpgradeRules prior,byte[] admission)
 {
  var count=0;void Check(bool value,string why){Need(value,why);count++;}
  void Reject(Action action,string why)
  {try{action();}catch(InvalidDataException){count++;return;}throw new InvalidDataException("Expected rejection: "+why);}
  string Snapshot()=>JsonSerializer.Serialize(new{prior.AdmittedRows,prior.Original.Revision,prior.Original.GlobalHash,prior.Original.ExtensionHash,prior.Original.ExtensionRevision,
   rows=prior.Original.Buildings.OrderBy(p=>p.Key.Item1).ThenBy(p=>p.Key.Item2).Select(p=>p.Value),prior.Original.Limits,prior.Original.CitySizes,prior.Original.AdmittedTypes});
  var before=Snapshot();var added=NativeOrdinaryMilitaryUpgradeAdmission.Apply(prior,admission);
  Check(Snapshot()==before,"Opt-in must not mutate previous rules");
  Check(added.AdmittedRows.SequenceEqual(prior.AdmittedRows.Concat(new[]{1002,1102}).Distinct()),"Only exact rows appended, existing order retained");
  Check(added.Admits(10,2) && added.Admits(11,2) && !added.Admits(10,3) && !added.Admits(11,3) && !added.Admits(12,2),"Bounded level2 admission");
  foreach(var id in prior.AdmittedRows)Check(added.AdmittedRows.Contains(id),"Existing row retained: "+id);
  foreach(var type in new[]{10,11})
  {
   var row=added.Row(type,2);
   Check(row["Food"].GetInt64()==500 && row["Wood"].GetInt64()==800 && row["Stone"].GetInt64()==0 && row["Coin"].GetInt64()==0,"Exact resource terms");
   Check(row["BuildingTime"].GetInt64()==(type==10?40:30) && row["Width"].GetInt32()==7 && row["Length"].GetInt32()==7,"Exact time/footprint");
   Check(row["PreType1"].GetInt32()==1 && row["PreLevel1"].GetInt32()==(type==10?4:2),"Original Hall prerequisite");
   Check(row["Power"].GetInt64()==10 && row["Power"].GetInt64()-added.Row(type,1)["Power"].GetInt64()==5,"Total power10, delta5 (not delta10)");
  }
  using var pd=JsonDocument.Parse(admission);
  void BadPolicy(string field,object value,bool root=false)
  {
   var node=System.Text.Json.Nodes.JsonNode.Parse(admission)!.AsObject();
   (root?node:node["nativeOrdinaryMilitaryUpgrades"]!.AsObject())[field]=JsonSerializer.SerializeToNode(value);
   Reject(()=>NativeOrdinaryMilitaryUpgradeAdmission.Apply(prior,System.Text.Encoding.UTF8.GetBytes(node.ToJsonString())),"policy "+field);
  }
  BadPolicy("clientBuild","wrong",true);BadPolicy("unexpected",true,true);BadPolicy("revision","wrong");BadPolicy("schema",1);
  BadPolicy("admittedUpgradeRows",new[]{1002});BadPolicy("admittedUpgradeRows",new[]{1102,1002});
  BadPolicy("admittedUpgradeRows",new[]{1002,1102,1003});BadPolicy("admittedUpgradeRows",new[]{1002,1102,1102});
  BadPolicy("catalogueSha256",new string('0',64));BadPolicy("maxActive",2);BadPolicy("originalQueueRulesAccepted",true);
  BadPolicy("overrides",new[]{1});BadPolicy("unexpected",true);
  foreach(var field in pd.RootElement.GetProperty("nativeOrdinaryMilitaryUpgrades").EnumerateObject().Select(p=>p.Name))
  {
   var node=System.Text.Json.Nodes.JsonNode.Parse(admission)!;node["nativeOrdinaryMilitaryUpgrades"]!.AsObject().Remove(field);
   Reject(()=>NativeOrdinaryMilitaryUpgradeAdmission.Apply(prior,System.Text.Encoding.UTF8.GetBytes(node.ToJsonString())),"missing field "+field);
  }
  Reject(()=>NativeOrdinaryMilitaryUpgradeAdmission.Apply(prior with{Original=prior.Original with{CatalogHash=new string('0',64)}},admission),"wrong source hash");
  Reject(()=>NativeOrdinaryMilitaryUpgradeAdmission.Apply(prior with{Original=prior.Original with{MaxActive=2}},admission),"queue changed");
  // Every field of all four complete building rows and both count-limit rows
  // participates: locale/model/zone/special fields must not be silently ignored.
  foreach(var key in new[]{(10,1),(10,2),(11,1),(11,2)})
  {
   var original=prior.Row(key.Item1,key.Item2);
   foreach(var field in original.Keys.Append("Unexpected"))
   {
    var changed=new Dictionary<string,JsonElement>(original);
    changed[field]=original.TryGetValue(field,out var value) && value.ValueKind==JsonValueKind.Number
      ?JsonSerializer.SerializeToElement(value.GetInt64()+1):JsonSerializer.SerializeToElement("altered");
    var rows=new Dictionary<(int,int),Dictionary<string,JsonElement>>(prior.Original.Buildings){[key]=changed};
    Reject(()=>NativeOrdinaryMilitaryUpgradeAdmission.Apply(prior with{Original=prior.Original with{Buildings=rows}},admission),"row "+key+"/"+field);
   }
  }
  foreach(var type in new[]{10,11})foreach(var field in prior.Original.Limits[type].Keys.Append("Unexpected"))
  {
   var changed=new Dictionary<string,JsonElement>(prior.Original.Limits[type]);
   changed[field]=changed.TryGetValue(field,out var value) && value.ValueKind==JsonValueKind.Number
     ?JsonSerializer.SerializeToElement(value.GetInt64()+1):JsonSerializer.SerializeToElement("altered");
   var limits=new Dictionary<int,Dictionary<string,JsonElement>>(prior.Original.Limits){[type]=changed};
   Reject(()=>NativeOrdinaryMilitaryUpgradeAdmission.Apply(prior with{Original=prior.Original with{Limits=limits}},admission),"limit "+type+"/"+field);
  }
  // Exercise the actual unchanged captured-term validator, not a mock queue.
  CityUpgradeJob Captured(CityUpgradeRules rules,int type,int from,int to)
  {
   var row=rules.Row(type,to);var duration=checked(row["BuildingTime"].GetInt64()*1000);
   var terms=JsonSerializer.Serialize(new{originalRow=row,sourceRowId=row["ID"].GetInt64(),schema=0,type,buildingId="pure-fixture",fromLevel=from,toLevel=to,x=-7,y=2,
    width=row["Width"].GetInt64(),length=row["Length"].GetInt64(),costs=new{food=row["Food"].GetInt64(),wood=row["Wood"].GetInt64(),stone=row["Stone"].GetInt64(),gold=row["Coin"].GetInt64()},
    durationMs=duration,ruleRevision=rules.Original.Revision,globalHash=rules.Original.GlobalHash,extensionRevision=rules.Original.ExtensionRevision,extensionHash=rules.Original.ExtensionHash,
    catalogHash=rules.Original.CatalogHash,localQueueMax=1,originalQueueRulesAccepted=false});
   using var d=JsonDocument.Parse(terms);
   return new(1,2,2,"pure-fixture",type,-7,2,from,to,1000,1000+duration,duration,"upgrading",rules.Original.Revision,terms,ConstructionRules.TermsHash(d.RootElement));
  }
  foreach(var id in prior.AdmittedRows)
  {var job=Captured(prior,id/100,id%100-1,id%100);CityUpgradeStore.ValidateCapturedTerms(added,job);Check(true,"Old frozen job retains captured terms: "+id);}
  foreach(var type in new[]{10,11})
  {
   var job=Captured(added,type,1,2);CityUpgradeStore.ValidateCapturedTerms(prior,job);Check(true,"Revoking admission does not invalidate a frozen level2 job");
   Reject(()=>CityUpgradeStore.ValidateCapturedTerms(added,job with{Due=job.Due-1}),"changed deadline");
   Reject(()=>CityUpgradeStore.ValidateCapturedTerms(added,job with{TermsSha256=new string('0',64)}),"terms tamper");
  }
  Console.WriteLine(JsonSerializer.Serialize(new{verified=true,checks=count,scope="pure original military level2 admission/captured terms",dbExecuted=false,nativeClientAccepted=false,originalQueueRulesAccepted=false}));
  return count;
 }
 // Prepared DB checks only: caller must supply a provenance-checked disposable
 // clone. This worker never invokes this method or reads a connection secret.
 public static void RunOrdinaryMilitaryRecovered(string cloneReceipt,string feature,RecoveredNativeRules recovered)
 {
  TrainingComponentChecks.ValidateRecoveryTarget(cloneReceipt,"city-component");
  Need(recovered.OrdinaryMilitaryUpgradeRows.SequenceEqual(new[]{1002,1102}),"Explicit military opt-in required");
  var connection=Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION")!;
  using var db=new NpgsqlConnection(connection);db.Open();
  var count=0;void Check(bool value,string why){Need(value,why);count++;}
  object? Sql(string text,params object[] values){using var c=new NpgsqlCommand(text,db);foreach(var v in values)c.Parameters.AddWithValue(v);return c.ExecuteScalar();}
  var tables=new List<string>();
  using(var c=new NpgsqlCommand("SELECT tablename FROM pg_tables WHERE schemaname='public' ORDER BY tablename",db))
  using(var reader=c.ExecuteReader())while(reader.Read())tables.Add(reader.GetString(0));
  Check(tables.All(t=>System.Text.RegularExpressions.Regex.IsMatch(t,"^[a-z_][a-z_0-9]*$")),"Safe snapshot table identifiers");
  string Snapshot()=>(string)Sql("SELECT jsonb_object_agg(name,body)::text FROM ("+string.Join(" UNION ALL ",tables.Select(t=>
   "SELECT '"+t+"' AS name,(SELECT coalesce(jsonb_agg(to_jsonb(v) ORDER BY to_jsonb(v)::text),'[]'::jsonb) FROM "+t+" v) AS body"))+") s")!;
  long Amount(string kind)=>(long)Sql("SELECT amount FROM resources WHERE character_id=2 AND kind=$1",kind)!;
  void Set(string kind,long value)=>Sql("UPDATE resources SET amount=$2 WHERE character_id=2 AND kind=$1",kind,value);
  var hall=(int)Sql("SELECT level FROM buildings WHERE character_id=2 AND kind='city_hall'")!;
  Check(hall>=4 && (long)Sql("SELECT count(*) FROM buildings WHERE character_id=2 AND kind='city_hall' AND state=1 AND build_end_ms IS NULL AND native_schema=0")! ==1 && new[]{"10","11"}.All(kind=>(long)Sql("SELECT count(*) FROM buildings WHERE character_id=2 AND kind=$1 AND level=1 AND state=1 AND native_schema=0",kind)! ==1) &&
   (long)Sql("SELECT count(*) FROM buildings WHERE character_id=2 AND (native_schema<>0 OR state IN (2,3))")! ==0,"Owned completed original military1 fixture and sufficient Hall, no busy city");
  Check((long)Sql("SELECT count(*) FROM native_city_upgrade_v286_jobs WHERE state='upgrading'")! ==0,"No unrelated active city jobs in the disposable clone");
  Check((long)Sql("SELECT count(*) FROM native_city_upgrade_v286_jobs WHERE character_id=2 AND type IN (10,11)")! ==0,"Fresh disposable military jobs only; never erase history");
  var clock=new Clock();var rules=recovered.CityUpgrades;
  using var power=NativePowerStore.FromRecoveredOriginalInputs(connection,Path.Combine(Environment.GetEnvironmentVariable("ROK_LANDING_ROOT")!,"data/native-power-catalog-20260927/tables.json"),feature,recovered);
  power.Initialize(new[]{(1L,1L),(2L,2L)});
  using var construction=new ConstructionStore(connection,recovered.Construction,power.ObserveConstruction,clock);
  using var cities=new CityUpgradeStore(connection,rules,power.ObserveCityUpgrade,clock);
  var origin=Snapshot();var initialPower=power.Read(2,2).Total;
  Check(Amount("food")>=1000 && Amount("wood")>=1600,"Funded disposable fixture, no resource grants here");
  foreach(var type in new[]{10,11})
  {
   var id=(string)Sql("SELECT id FROM buildings WHERE character_id=2 AND kind=$1",type.ToString())!;
   var position=(string)Sql("SELECT jsonb_build_array(x,y)::text FROM buildings WHERE character_id=2 AND id=$1",id)!;
   void Unchanged(Action action,string why){var before=Snapshot();action();Check(Snapshot()==before,why);}
   Unchanged(()=>{try{cities.Begin(1,2,id,false,false);throw new InvalidDataException("Foreign owner accepted");}catch(UnauthorizedAccessException){}},"Foreign owner has no effects");
   Unchanged(()=>Check(!cities.Begin(2,2,"absent-building",false,false).Success,"Missing instance denied"),"Absent instance no mutation");
   Unchanged(()=>Check(!cities.Begin(2,2,id,true,false).Success && !cities.Begin(2,2,id,false,true).Success,"Unknown instant/discount denied"),"Variants no mutation");
   foreach(var cost in new[]{("food",500L),("wood",800L)})
   {var funds=Amount(cost.Item1);try{Set(cost.Item1,cost.Item2-1);Unchanged(()=>Check(cities.Begin(2,2,id,false,false).Reason=="insufficient-upgrade-resources","Shortfall denied"),"No partial resource charge");}finally{Set(cost.Item1,funds);}}
   try
   {
    Sql("UPDATE buildings SET level=$1 WHERE character_id=2 AND kind='city_hall'",type==10?3:1);
    Unchanged(()=>Check(cities.Begin(2,2,id,false,false).Reason=="original-prerequisite-unmet","Exact original Hall prerequisite denied"),"Prerequisite denial no mutation");
   }finally{Sql("UPDATE buildings SET level=$1 WHERE character_id=2 AND kind='city_hall'",hall);}
   try
   {
    Sql("UPDATE buildings SET native_schema=1 WHERE character_id=2 AND id=$1",id);
    Unchanged(()=>Check(!cities.Begin(2,2,id,false,false).Success,"Wrong schema denied"),"Schema denial no mutation");
   }finally{Sql("UPDATE buildings SET native_schema=0 WHERE character_id=2 AND id=$1",id);}
   try
   {
    Sql("UPDATE buildings SET state=2 WHERE character_id=2 AND id=$1",id);
    Unchanged(()=>Check(!cities.Begin(2,2,id,false,false).Success,"Busy building denied"),"Busy denial no mutation");
   }finally{Sql("UPDATE buildings SET state=1 WHERE character_id=2 AND id=$1",id);}
   // Parent-only disposable-clone negatives; never infer completion from NULL.
   foreach(var bad in new[]{"state=NULL","state=2","state=3","state=1,build_end_ms=12345","native_schema=1"})
   {
    try
    {
     Sql("UPDATE buildings SET "+bad+" WHERE character_id=2 AND kind='city_hall'");
     Unchanged(()=>Check(!cities.Begin(2,2,id,false,false).Success,"Explicit completed Hall required: "+bad),"Malformed prerequisite no mutation/debit");
    }finally{Sql("UPDATE buildings SET state=1,build_end_ms=NULL,native_schema=0 WHERE character_id=2 AND kind='city_hall'");}
   }
   foreach(var bad in new[]{"state=NULL","state=1,build_end_ms=12345"})
   {
    try
    {
     Sql("UPDATE buildings SET "+bad+" WHERE character_id=2 AND id=$1",id);
     Unchanged(()=>Check(cities.Begin(2,2,id,false,false).Reason=="unverified-building-upgrade","Unknown target completion denies normally"),"Unknown target no mutation/debit");
    }finally{Sql("UPDATE buildings SET state=1,build_end_ms=NULL WHERE character_id=2 AND id=$1",id);}
   }
   var food=Amount("food");var wood=Amount("wood");var total=power.Read(2,2).Total;
   // Archer target may begin at exactly Hall2; restore the fixture before power projection.
   if(type==11)Sql("UPDATE buildings SET level=2 WHERE character_id=2 AND kind='city_hall'");
   CityUpgradeJob job;
   try
   {
    var starts=Enumerable.Range(0,8).Select(_=>Task.Run(()=>cities.Begin(2,2,id,false,false))).ToArray();Task.WaitAll(starts);
    Check(starts.All(t=>t.Result.Success) && starts.Count(t=>!t.Result.Replayed)==1 && starts.Select(t=>t.Result.Job!.Id).Distinct().Count()==1,"Concurrent intent reserves exactly once");
    job=starts[0].Result.Job!;
   }finally{Sql("UPDATE buildings SET level=$1 WHERE character_id=2 AND kind='city_hall'",hall);}
   Check(job.Type==type && job.FromLevel==1 && job.ToLevel==2 && job.Duration==(type==10?40000:30000) && job.Due-job.Start==job.Duration,"Captured original identity/time");
   CityUpgradeStore.ValidateCapturedTerms(rules,job);Check(true,"Captured entire original row, costs and provenance");
   Check(Amount("food")==food-500 && Amount("wood")==wood-800 && power.Read(2,2).Total==total,"One original cost, no early power");
   if(type==10)
   {var other=(string)Sql("SELECT id FROM buildings WHERE character_id=2 AND kind='11'")!;Unchanged(()=>Check(cities.Begin(2,2,other,false,false).Reason=="local-single-construction-queue-full","Existing local queue retained"),"Queue-full no mutation");}
   clock.Current=DateTimeOffset.FromUnixTimeMilliseconds(job.Due-1);Check(cities.AdvanceDue()==0,"Never finish before original deadline");
   clock.Current=DateTimeOffset.FromUnixTimeMilliseconds(job.Due);
   var pending=Snapshot();using(var failing=new CityUpgradeStore(connection,rules,(_,_,_,_,_)=>throw new InvalidOperationException("military-rollback"),clock))
   {try{failing.AdvanceDue();throw new InvalidDataException("Completion fault committed");}catch(InvalidOperationException e) when(e.Message=="military-rollback"){}Check(Snapshot()==pending,"Observer failure rolls back all tables");}
   var revoked=rules with{AdmittedRows=rules.AdmittedRows.Where(x=>x!=1002 && x!=1102).ToArray(),Original=rules.Original with{Revision="later-policy",GlobalHash=new string('b',64)}};
   var optOutRecovery=new RecoveredNativeRules(recovered.Input,null);
   using var optOutPower=NativePowerStore.FromRecoveredOriginalInputs(connection,Path.Combine(Environment.GetEnvironmentVariable("ROK_LANDING_ROOT")!,"data/native-power-catalog-20260927/tables.json"),feature,optOutRecovery);
   Check(!optOutRecovery.CityUpgrades.Admits(type,2) && optOutPower.Read(2,2).Total==total,"Fresh opt-out power retains only captured owned pending job");
   using(var reopened=new CityUpgradeStore(connection,revoked,optOutPower.ObserveCityUpgrade,clock))
   {
    Check(reopened.Begin(2,2,id,false,false).Replayed && Snapshot()==pending,"Frozen pending intent replays under revoked opt-in without cost");
    Check(reopened.AdvanceDue()==1 && reopened.AdvanceDue()==0,"Reopen completes frozen terms exactly once");
   }
   Check(power.Read(2,2).Total==total+5 && optOutPower.Read(2,2).Total==total+5 && Amount("food")==food-500 && Amount("wood")==wood-800,"Total10 from prior5 books delta5 once, fresh revoked power retains completed history");
   Check((int)Sql("SELECT level FROM buildings WHERE character_id=2 AND id=$1",id)! ==2 && (string)Sql("SELECT jsonb_build_array(x,y)::text FROM buildings WHERE character_id=2 AND id=$1",id)! ==position,"Same instance/position, physical level2");
   Check((long)Sql("SELECT count(*) FROM native_city_upgrade_v286_outbox WHERE job_id=$1",job.Id)! ==2 && (long)Sql("SELECT count(*) FROM native_city_upgrade_v286_power_events WHERE job_id=$1",job.Id)! ==1,"One begin/completion and one power event");
   Unchanged(()=>Check(!cities.Begin(2,2,id,false,false).Success,"Next level unadmitted"),"No level3 effects");
   if((long)Sql("SELECT count(*) FROM native_construction_v231_jobs WHERE character_id=2 AND building_id=$1",id)! ==1)
   {
    using var pos=JsonDocument.Parse(position);
    Unchanged(()=>Check(construction.Begin(2,2,type,pos.RootElement[0].GetInt32(),pos.RootElement[1].GetInt32(),false,false).Reason=="construction-intent-no-longer-current","Old level1 construction cannot regress physical level2"),"Stale construction intent unchanged");
   }
  }
  Check(power.Read(2,2).Total==initialPower+10,"Two exact +5 completions");
  using var old=JsonDocument.Parse(origin);using var final=JsonDocument.Parse(Snapshot());
  foreach(var table in tables)
  {
   string Other(JsonElement d)=>JsonSerializer.Serialize(d.GetProperty(table).EnumerateArray().Where(r=>r.TryGetProperty("character_id",out var owner)&&owner.GetInt64()==1));
   Check(Other(old.RootElement)==Other(final.RootElement),"Other character remains unchanged: "+table);
  }
  foreach(var table in new[]{"native_training_v87_jobs","native_training_unit_stock","armies"}.Where(tables.Contains))
   Check(old.RootElement.GetProperty(table).GetRawText()==final.RootElement.GetProperty(table).GetRawText(),"Training/troops unchanged: "+table);
  Console.WriteLine(JsonSerializer.Serialize(new{verified=true,checks=count,dbExecuted=true,nativeClientAccepted=false,originalQueueRulesAccepted=false,scope="ordinary original military1 to2 disposable DB component"}));
 }
 public static void RunRecovered(string baseline,string feature,Rok.ProtocolInputs.VerifiedNativeProtocolInput input,RecoveredNativeRules recovered)
 {
  if(recovered.ShopConstructionRows.Length!=0){RunShopRecovered(baseline,feature,input,recovered);return;}
  var checks=0;void Check(bool condition,string message){Need(condition,message);checks++;}
  Check(recovered.ProgressionRows.SequenceEqual(new[]{105,604,1402,1403,1404}),"Exact Hall5 dependency admission");
  var connection=Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION")!;
  using var db=new NpgsqlConnection(connection);db.Open();
  object? Sql(string text,params object[] values){using var cmd=new NpgsqlCommand(text,db);foreach(var v in values)cmd.Parameters.AddWithValue(v);return cmd.ExecuteScalar();}
  long Amount(string kind)=>(long)Sql("SELECT amount FROM resources WHERE character_id=2 AND kind=$1",kind)!;
  void Set(string kind,long value)=>Sql("UPDATE resources SET amount=$2 WHERE character_id=2 AND kind=$1",kind,value);
  var otherBefore=(string)Sql("SELECT jsonb_agg(to_jsonb(r) ORDER BY kind)::text FROM resources r WHERE character_id=1")!;
  Check((int)Sql("SELECT level FROM buildings WHERE character_id=2 AND kind='city_hall'")! ==4 &&
   (int)Sql("SELECT level FROM buildings WHERE character_id=2 AND kind='6'")! ==3 &&
   (long)Sql("SELECT count(*) FROM buildings WHERE character_id=2 AND kind='14'")! ==0,"Exact clone starting levels, no Hospital fixture");
  Set("food",50000);Set("wood",50000); // Disposable component fixture only, guarded before this method.
  var clock=new Clock();var rules=recovered.CityUpgrades;
  using var power=NativePowerStore.FromRecoveredOriginalInputs(connection,Path.Combine(Environment.GetEnvironmentVariable("ROK_LANDING_ROOT")!,"data/native-power-catalog-20260927/tables.json"),feature,recovered);
  power.Initialize(new[]{(1L,1L),(2L,2L)});var initial=power.Read(2,2);
  using var construction=new ConstructionStore(connection,recovered.Construction,power.ObserveConstruction,clock);
  using var hospitals=new HospitalUpgradeStore(connection,recovered.BaseConstruction with{AdmittedTypes=[14]},power.ObserveHospitalUpgrade,clock);
  using var cities=new CityUpgradeStore(connection,rules,power.ObserveCityUpgrade,clock);
  using var actor=new PostgresNativeGameStore(connection,2,2,rules:NativeBasisRules.Load(baseline));
  var protocol=new VersionedProtocolAdapter(input);var wire=new CityUpgradeWire(protocol,construction,hospitals,cities);
  VersionedProtocolAdapter.GatewayFrame Request(string api,Dictionary<string,object?> fields)
  {var bytes=protocol.Frame(api,fields);Check(protocol.TryDecodeFrame(bytes,out var frame,out var used) && used==bytes.Length,"Complete original request roundtrip");return frame!;}
  byte[] Upgrade(string id)=>wire.Reply(Request("ApiUpgradeBuildingReq",new(){["Id"]=id,["Seckill"]=false}),actor,out _);
  void Denied(string id,int code)
  {var bytes=Upgrade(id);Check(protocol.TryDecodeFrame(bytes,out var frame,out var used) && used==bytes.Length && frame!.ApiName=="ApiCommAck" && Convert.ToInt32(frame.Fields!["Code"])==code,"Original descriptor denial frame");}
  Denied("local-town-center",122);Check(Amount("food")==50000 && Amount("wood")==50000,"Hall5 missing original Wall4/Hospital4 denies without cost");
  try{cities.Begin(1,2,"1",false,false);throw new InvalidDataException("Foreign owner accepted");}catch(UnauthorizedAccessException){checks++;}
  Check(!cities.Begin(2,2,"local-city-wall",true,false).Success && !cities.Begin(2,2,"local-city-wall",false,true).Success,"Unknown instant/discount refused");
  var hospital=construction.Begin(2,2,14,-12,-10,false,false);Check(hospital.Success && hospital.Job!.Duration==2000,"Original Hospital1 construction");
  Check(cities.Begin(2,2,"local-city-wall",false,false).Reason=="local-single-construction-queue-full","Shared construction blocks upgrade queue");
  clock.Current=DateTimeOffset.FromUnixTimeMilliseconds(hospital.Job!.Due);Check(construction.AdvanceDue()==1 && power.Read(2,2).Total==initial.Total+5,"Hospital1 completes once with sourced power");
  var hospitalId=hospital.Job.Building;var expectedPower=initial.Total+5;
  foreach(var target in new[]{(14,2,hospitalId),(14,3,hospitalId),(14,4,hospitalId),(6,4,"local-city-wall"),(1,5,"1")})
  {
   var row=rules.Row(target.Item1,target.Item2);var food=Amount("food");var wood=Amount("wood");var costFood=row["Food"].GetInt64();var costWood=row["Wood"].GetInt64();
   var id=target.Item3;var wireId=id=="1"?"local-town-center":id;
   Set("food",costFood-1);Denied(wireId,110);Check(Amount("food")==costFood-1 && Amount("wood")==wood,"Shortfall has no partial charge");Set("food",food);
   var starts=Enumerable.Range(0,8).Select(_=>Task.Run(()=>cities.Begin(2,2,id,false,false))).ToArray();Task.WaitAll(starts);
   Check(starts.All(t=>t.Result.Success) && starts.Count(t=>!t.Result.Replayed)==1 && starts.Select(t=>t.Result.Job!.Id).Distinct().Count()==1,"Concurrent intent reserves once");
   var job=starts[0].Result.Job!;Check(job.ToLevel==target.Item2 && job.Type==target.Item1 && job.Duration==row["BuildingTime"].GetInt64()*1000 && job.Due-job.Start==job.Duration,"Original captured duration and identity");
   Check(Amount("food")==food-costFood && Amount("wood")==wood-costWood && power.Read(2,2).Total==expectedPower,"One cost, pending power unchanged");
   var ack=Upgrade(wireId);Check(protocol.TryDecodeFrame(ack,out var frame,out _) && frame!.ApiName=="ApiUpgradeBuildingAck" && Convert.ToInt32(frame.Fields!["Level"])==target.Item2-1,"Generic native upgrade route returns pending original node");
   Check(Amount("food")==food-costFood,"Wire replay does not charge again");
   clock.Current=DateTimeOffset.FromUnixTimeMilliseconds(job.Due-1);Check(cities.AdvanceDue()==0,"Never complete before original deadline");
   clock.Current=DateTimeOffset.FromUnixTimeMilliseconds(job.Due);
   using(var failing=new CityUpgradeStore(connection,rules,(_,_,_,_,_)=>throw new InvalidOperationException("hall5-rollback"),clock))
   {try{failing.AdvanceDue();throw new InvalidDataException("Observer failure committed");}catch(InvalidOperationException e) when(e.Message=="hall5-rollback"){checks++;}}
   Check((int)Sql("SELECT level FROM buildings WHERE character_id=2 AND id=$1",id)! ==target.Item2-1,"Rollback preserves pending level");
   using(var reopened=new CityUpgradeStore(connection,rules with{Original=rules.Original with{GlobalHash=new string('b',64)}},power.ObserveCityUpgrade,clock))
   {Check(reopened.AdvanceDue()==1 && reopened.AdvanceDue()==0,"Reopen/config revision retains captured job and completes once");}
   expectedPower+=row["Power"].GetInt64()-rules.Row(target.Item1,target.Item2-1)["Power"].GetInt64();
   Check(power.Read(2,2).Total==expectedPower && (long)Sql("SELECT count(*) FROM native_city_upgrade_v286_outbox WHERE job_id=$1",job.Id)! ==2 && (long)Sql("SELECT count(*) FROM native_city_upgrade_v286_power_events WHERE job_id=$1",job.Id)! ==1,"Exactly one completion notification and power booking");
   if(target.Item1==14 && target.Item2==4)Denied("local-town-center",122);
  }
  Check(expectedPower==initial.Total+351 && Amount("food")==7300 && Amount("wood")==6100,"Full original Hospital1..4 Wall4 Hall5 costs and power");
  Check(!cities.Begin(2,2,"1",false,false).Success,"Hall6 remains outside current admission");
  var duplicate=wire.Reply(Request("ApiNewBuildingReq",new(){["Type"]=14,["Pos"]=new Dictionary<string,object?>{["X"]=-12,["Y"]=-10},["Seckill"]=false}),actor,out _);
  Check(protocol.TryDecodeFrame(duplicate,out var denial,out _) && denial!.ApiName=="ApiCommAck" && Convert.ToInt32(denial.Fields!["Code"])==8,"Old construction replay cannot regress upgraded Hospital model");
  Check((string)Sql("SELECT jsonb_agg(to_jsonb(r) ORDER BY kind)::text FROM resources r WHERE character_id=1")! ==otherBefore,"Other player resources unchanged");
  Console.WriteLine(JsonSerializer.Serialize(new{verified=true,checks,nativeClientAccepted=false,scope="Original Hospital1..4 Wall3..4 Hall4..5",originalQueueRulesAccepted=false}));
 }
 public static void RunShopRecovered(string baseline,string feature,Rok.ProtocolInputs.VerifiedNativeProtocolInput input,RecoveredNativeRules recovered)
 {
  var checks=0;void Check(bool condition,string message){Need(condition,message);checks++;}
  Check(recovered.ShopConstructionRows.SequenceEqual(new[]{401,1501,1801,2001}) &&
   recovered.Construction.CitySizes[6]==45 && recovered.Construction.CitySizes[7]==45,"Exact sourced shop construction and Hall6/7 geometry");
  var connection=Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION")!;
  var root=Environment.GetEnvironmentVariable("ROK_LANDING_ROOT")!;
  var test=Environment.GetEnvironmentVariable("ROK_RETAINED_TEST_ROOT")!;
  using var db=new NpgsqlConnection(connection);db.Open();
  object? Sql(string text,params object[] values){using var c=new NpgsqlCommand(text,db);foreach(var value in values)c.Parameters.AddWithValue(value);return c.ExecuteScalar();}
  var tables=new List<string>();
  using(var c=new NpgsqlCommand("SELECT tablename FROM pg_tables WHERE schemaname='public' ORDER BY tablename",db))
  using(var reader=c.ExecuteReader())while(reader.Read())tables.Add(reader.GetString(0));
  Check(tables.Count==76 && tables.All(t=>System.Text.RegularExpressions.Regex.IsMatch(t,"^[a-z_][a-z_0-9]*$")),"Exact isolated table set");
  string Snapshot()=>(string)Sql("SELECT jsonb_object_agg(name,body)::text FROM ("+string.Join(" UNION ALL ",tables.Select(t=>
   "SELECT '"+t+"' AS name,(SELECT coalesce(jsonb_agg(to_jsonb(v) ORDER BY to_jsonb(v)::text),'[]'::jsonb) FROM "+t+" v) AS body"))+") s")!;
  long Amount(string kind)=>(long)Sql("SELECT amount FROM resources WHERE character_id=2 AND kind=$1",kind)!;
  void Set(string kind,long amount)=>Sql("UPDATE resources SET amount=$2 WHERE character_id=2 AND kind=$1",kind,amount);
  Check((int)Sql("SELECT level FROM buildings WHERE character_id=2 AND kind='city_hall'")! ==4 &&
   (int)Sql("SELECT level FROM buildings WHERE character_id=2 AND kind='6'")! ==4 &&
   (int)Sql("SELECT level FROM buildings WHERE character_id=2 AND kind='14'")! ==4 &&
   (long)Sql("SELECT count(*) FROM buildings WHERE character_id=2 AND kind IN ('4','15','18','20')")! ==0,"Exact accepted native origin; no Shop-chain fixture");
  var initialSnapshot=Snapshot();
  foreach(var kind in new[]{"food","wood","stone"})Set(kind,250000); // Explicit disposable component funds only.
  var clock=new Clock();var rules=recovered.CityUpgrades;
  var catalog=Path.Combine(root,"data/native-hero-experience-catalog-20260927/tables.json");
  var retained=Rok.ProtocolInputs.VerifiedRestoredDocuments.Load(Path.Combine(test,"features/scout-exploration/20261002T094651681779Z-source/after-sql.json"));
  var codec=Rok.Inventory.NativeItemDocumentCodec.FromRecoveredSchema(input,catalog,retained);
  var speedups=NativeBuildingSpeedups.FromConfiguration(Environment.GetEnvironmentVariable("ROK_RECOVERY_RULE_EXTENSIONS"),codec,retained,catalog,rules,recovered.Input)!;
  using var power=NativePowerStore.FromRecoveredOriginalInputs(connection,Path.Combine(root,"data/native-power-catalog-20260927/tables.json"),feature,recovered);
  power.Initialize(new[]{(1L,1L),(2L,2L)});var initialPower=power.Read(2,2).Total;var expectedPower=initialPower;
  using var construction=new ConstructionStore(connection,recovered.Construction,power.ObserveConstruction,clock);
  using var cities=new CityUpgradeStore(connection,rules,power.ObserveCityUpgrade,clock,speedups);
  using var actor=new PostgresNativeGameStore(connection,2,2,rules:NativeBasisRules.Load(baseline));
  var protocol=new VersionedProtocolAdapter(input);
  var dispatcher=new LocalGatewayDispatcher(protocol,actor,new NativeWorldClock(),NativeRoleServer.Load(baseline));
  var tavernRequest=protocol.Frame("ApiTavernInfoReq",new Dictionary<string,object?>());
  Check(protocol.TryDecodeFrame(tavernRequest,out var tavernFrame,out var requestBytes) && requestBytes==tavernRequest.Length,"Original TavernInfo request roundtrip");
  var beforeTavern=Snapshot();
  var tavernReply=dispatcher.Reply(tavernFrame!)!;
  Check(protocol.TryDecodeFrame(tavernReply,out var tavernAck,out var replyBytes) && replyBytes==tavernReply.Length &&
   tavernAck!.ApiName=="ApiCommAck","Unimplemented Tavern never publishes an empty success or fake pool state");
  using(var json=JsonDocument.Parse(JsonSerializer.Serialize(tavernAck!.Fields)))
   Check(json.RootElement.GetProperty("Api").GetInt32()==362 && json.RootElement.GetProperty("Code").GetInt32()==8 &&
    Snapshot()==beforeTavern,"Original Tavern error callback is correlated and mutation-free");
  var denied=Snapshot();
  Check(!construction.Begin(2,2,20,-3,-22,false,false).Success && !construction.Begin(2,2,4,-16,-22,false,false).Success &&
   Snapshot()==denied,"Original Hall thresholds block Shop and Quarry without mutation");
  try{construction.Begin(1,2,18,-22,-22,false,false);throw new Exception("Foreign construction accepted");}catch(UnauthorizedAccessException){checks++;}
  var ids=new Dictionary<int,string>{{1,"1"},{6,"local-city-wall"}};
  ids[28]=(string)Sql("SELECT id FROM buildings WHERE character_id=2 AND kind='28'")!;
  var positions=new Dictionary<int,(int X,int Y)>{{18,(-22,-22)},{4,(-16,-22)},{15,(-10,-22)},{20,(-3,-22)}};
  var order=new[]{105,1801,1802,1803,1804,1805,605,2802,2803,2804,2805,106,401,402,403,404,405,406,1806,606,1501,1502,1503,1504,1505,1506,107,2001};
  long food=0,wood=0,stone=0,duration=0;
  foreach(var rowId in order)
  {
   var type=rowId/100;var level=rowId%100;var row=rules.Row(type,level);
   var beforePower=expectedPower;var beforeMoney=new[]{"food","wood","stone","gold"}.ToDictionary(k=>k,Amount);
   var costs=new[]{("food","Food"),("wood","Wood"),("stone","Stone"),("gold","Coin")}.ToDictionary(p=>p.Item1,p=>row[p.Item2].GetInt64());
   foreach(var cost in costs.Where(v=>v.Value>0))
   {
    Set(cost.Key,cost.Value-1);var low=Snapshot();
    var rejected=level==1?!construction.Begin(2,2,type,positions[type].X,positions[type].Y,false,false).Success:
     !cities.Begin(2,2,ids[type],false,false).Success;
    Check(rejected && Snapshot()==low,"Every original resource shortage is mutation-free: "+rowId+"/"+cost.Key);
    Set(cost.Key,beforeMoney[cost.Key]);
   }
   if(level==1)
   {
    var position=positions[type];var starts=Enumerable.Range(0,8).Select(_=>Task.Run(()=>construction.Begin(2,2,type,position.X,position.Y,false,false))).ToArray();Task.WaitAll(starts);
    Check(starts.All(t=>t.Result.Success) && starts.Count(t=>!t.Result.Replayed)==1 &&
     starts.Select(t=>t.Result.Job!.Id).Distinct().Count()==1,"New sourced building reserves once: "+rowId);
    var job=starts[0].Result.Job!;ids[type]=job.Building;
    Check(job.Duration==row["BuildingTime"].GetInt64()*1000 && job.Due-job.Start==job.Duration &&
     power.Read(2,2).Total==beforePower,"Pending construction original duration/power: "+rowId);
    Check(!cities.Begin(2,2,"1",false,false).Success,"Shared queue denies parallel city upgrade");
    clock.Current=DateTimeOffset.FromUnixTimeMilliseconds(job.Due-1);Check(construction.AdvanceDue()==0,"Construction never early");
    clock.Current=DateTimeOffset.FromUnixTimeMilliseconds(job.Due);var pending=Snapshot();
    using(var failing=new ConstructionStore(connection,recovered.Construction,(_,_,_,_,_)=>throw new InvalidOperationException("shop-chain-rollback"),clock))
    {try{failing.AdvanceDue();throw new Exception("Construction fault committed");}catch(InvalidOperationException e) when(e.Message=="shop-chain-rollback"){checks++;}}
    Check(Snapshot()==pending,"Construction failure rolls back complete state");
    using(var reopened=new ConstructionStore(connection,recovered.Construction with{GlobalHash=new string('b',64)},power.ObserveConstruction,clock))
     Check(reopened.AdvanceDue()==1 && reopened.AdvanceDue()==0,"Reopened construction uses captured terms once");
    expectedPower+=row["Power"].GetInt64();
    Check((long)Sql("SELECT count(*) FROM native_construction_v231_power_events WHERE job_id=$1",job.Id)! ==1 &&
     (long)Sql("SELECT count(*) FROM native_construction_v231_outbox WHERE job_id=$1",job.Id)! ==2,"One construction power/event pair");
    var complete=Snapshot();
    Check(construction.Begin(2,2,type,position.X,position.Y,false,false).Replayed && Snapshot()==complete,"Unchanged completed construction can replay safely");
   }
   else
   {
    var starts=Enumerable.Range(0,8).Select(_=>Task.Run(()=>cities.Begin(2,2,ids[type],false,false))).ToArray();Task.WaitAll(starts);
    Check(starts.All(t=>t.Result.Success) && starts.Count(t=>!t.Result.Replayed)==1 &&
     starts.Select(t=>t.Result.Job!.Id).Distinct().Count()==1,"Sourced upgrade reserves once: "+rowId);
    var job=starts[0].Result.Job!;
    Check(job.Type==type && job.ToLevel==level && job.Duration==row["BuildingTime"].GetInt64()*1000 &&
     job.Due-job.Start==job.Duration && power.Read(2,2).Total==beforePower,"Pending upgrade original duration/identity/power: "+rowId);
    clock.Current=DateTimeOffset.FromUnixTimeMilliseconds(job.Due-1);Check(cities.AdvanceDue()==0,"Upgrade never early");
    clock.Current=DateTimeOffset.FromUnixTimeMilliseconds(job.Due);var pending=Snapshot();
    using(var failing=new CityUpgradeStore(connection,rules,(_,_,_,_,_)=>throw new InvalidOperationException("shop-chain-rollback"),clock,speedups))
    {try{failing.AdvanceDue();throw new Exception("Upgrade fault committed");}catch(InvalidOperationException e) when(e.Message=="shop-chain-rollback"){checks++;}}
    Check(Snapshot()==pending,"Upgrade failure rolls back complete state");
    using(var reopened=new CityUpgradeStore(connection,rules with{Original=rules.Original with{GlobalHash=new string('b',64)}},power.ObserveCityUpgrade,clock,speedups))
     Check(reopened.AdvanceDue()==1 && reopened.AdvanceDue()==0,"Reopened upgrade uses captured terms once");
    expectedPower+=row["Power"].GetInt64()-rules.Row(type,level-1)["Power"].GetInt64();
    Check((long)Sql("SELECT count(*) FROM native_city_upgrade_v286_power_events WHERE job_id=$1",job.Id)! ==1 &&
     (long)Sql("SELECT count(*) FROM native_city_upgrade_v286_outbox WHERE job_id=$1",job.Id)! ==2,"One upgrade power/event pair");
    if(positions.TryGetValue(type,out var position))
    {var completed=Snapshot();Check(construction.Begin(2,2,type,position.X,position.Y,false,false).Reason=="construction-intent-no-longer-current" &&
      Snapshot()==completed,"Old construction intent cannot regress upgraded building: "+rowId);}
   }
   Check(costs.All(v=>Amount(v.Key)==beforeMoney[v.Key]-v.Value) && power.Read(2,2).Total==expectedPower,"Exact costs and sourced power: "+rowId);
   food+=costs["food"];wood+=costs["wood"];stone+=costs["stone"];duration+=row["BuildingTime"].GetInt64();
  }
  Check(food==179900 && wood==185200 && stone==67000 && duration==45578 && expectedPower-initialPower==2781,"Independent full Hall7/Shop totals");
  var terminal=Snapshot();
  Check(!cities.Begin(2,2,"1",false,false).Success && !construction.Begin(2,2,20,10,-20,false,false).Success &&
   Snapshot()==terminal,"Hall8 is unadmitted; second Shop is blocked without charge");
  using var original=JsonDocument.Parse(initialSnapshot);using var current=JsonDocument.Parse(terminal);
  foreach(var table in tables)
  {
   string Other(JsonElement e)=>JsonSerializer.Serialize(e.GetProperty(table).EnumerateArray().Where(v=>v.TryGetProperty("character_id",out var owner)&&owner.GetInt64()==1));
   Check(Other(original.RootElement)==Other(current.RootElement),"Other character unchanged: "+table);
  }
  Console.WriteLine(JsonSerializer.Serialize(new{verified=true,checks,nativeClientAccepted=false,scope="Source-bound 28-action Hall4 to Hall7 and Shop1 construction chain",food,wood,stone,seconds=duration,powerDelta=expectedPower-initialPower,
   originalQueueRulesAccepted=false,quarryProductionAccepted=false,tavernRecruitmentAccepted=false,storageProtectionAccepted=false}));
 }
 public static void RunNext(string legacy,string feature,string catalog)
 {
  var count=0;void Check(bool value,string why){Need(value,why);count++;}
  var oldBuilding=Environment.GetEnvironmentVariable("ROK_BUILDING_RULES_PATH");
  var oldCity=Environment.GetEnvironmentVariable("ROK_CITY_UPGRADE_RULES_PATH");
  Environment.SetEnvironmentVariable("ROK_BUILDING_RULES_PATH",feature);
  using var config=JsonDocument.Parse(File.ReadAllBytes(feature));
  Environment.SetEnvironmentVariable("ROK_CITY_UPGRADE_RULES_PATH",config.RootElement.GetProperty("nativeStableConstruction").GetProperty("baseConfiguration").GetProperty("path").GetString());
  try
  {
   var connection=Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION")!;
   using var db=new NpgsqlConnection(connection);db.Open();
   object? Sql(string text,params object[] values)
   {using var cmd=new NpgsqlCommand(text,db);foreach(var value in values)cmd.Parameters.Add(new NpgsqlParameter{Value=value});return cmd.ExecuteScalar();}
   long Amount(long character,string kind)=>(long)Sql("SELECT amount FROM resources WHERE character_id=$1 AND kind=$2",character,kind)!;
   void Set(string kind,long amount)=>Sql("UPDATE resources SET amount=$2 WHERE character_id=2 AND kind=$1",kind,amount);
   var construction=FeatureConstructionRules.Load(legacy,catalog);var rules=CityUpgradeRules.Load(legacy,catalog);
   var hall4=rules.Admits(1,4);var type=hall4?1:6;var fromLevel=hall4?3:2;
   var buildingId=hall4?"1":"local-city-wall";var kind=hall4?"city_hall":"6";
   var wireId=hall4?"local-town-center":buildingId;
   var row=rules.Row(type,fromLevel+1);var costFood=row["Food"].GetInt64();var costWood=row["Wood"].GetInt64();
   var duration=checked(row["BuildingTime"].GetInt64()*1000);var delta=row["Power"].GetInt64()-rules.Row(type,fromLevel)["Power"].GetInt64();
   Check(rules.Admits(6,3) && rules.Admits(6,2) && rules.Admits(1,3) && !rules.Admits(6,4) && !rules.Admits(1,5),"Exactly admitted original upgrade dependencies");
   using var power=new NativePowerStore(connection,"./data/native-power-catalog-20260927/tables.json",feature,
    "./evidence/native-power-v97-inputs-verified-20260930.json",
    "./evidence/native-talent-prerequisite-static-20260928.json",construction);
   power.Initialize(new[]{(1L,1L),(2L,2L)});
   var clock=new Clock();var initial=power.Read(2,2);var initialStock=(long)Sql("SELECT unit_count FROM native_training_unit_stock WHERE character_id=2 AND unit_id=3")!;
   Check(initialStock==1 && Amount(2,"food")==20000 && Amount(2,"wood")==20000,"Explicit component funds and native accepted archer stock");
   using var store=new CityUpgradeStore(connection,rules,power.ObserveCityUpgrade,clock);
   if(!hall4)
   {
    var first=store.Begin(2,2,"local-city-wall",false,false);
    Check(first.Success && first.Job!.ToLevel==2 && first.Job.Duration==2000,"Prepare Wall2 using existing original action engine");
    clock.Current=DateTimeOffset.FromUnixTimeMilliseconds(first.Job!.Due);Check(store.AdvanceDue()==1,"Complete actual component Wall2 task");
   }
   var food=Amount(2,"food");var wood=Amount(2,"wood");var before=power.Read(2,2);
   Check(food==(hall4?20000:17700) && wood==(hall4?20000:17200) && before.Total==initial.Total+(hall4?0:10),"Original dependency costs and power retained");
   using var actor=new PostgresNativeGameStore(connection,2,2,rules:NativeBasisRules.Load(legacy));
   using var otherActor=new PostgresNativeGameStore(connection,1,1,rules:NativeBasisRules.Load(legacy));
   using var buildingStore=new ConstructionStore(connection,construction,power.ObserveConstruction);
   using var hospitalStore=new HospitalUpgradeStore(connection,ConstructionRules.Load(legacy,catalog) with{AdmittedTypes=new[]{14}},power.ObserveHospitalUpgrade);
   var protocol=new VersionedProtocolAdapter("./data/native-inventory/1.1.12.20/protocol-schema.json");
   var wire=new CityUpgradeWire(protocol,buildingStore,hospitalStore,store);
   VersionedProtocolAdapter.GatewayFrame Request(string id)
   {
    var bytes=protocol.Frame("ApiUpgradeBuildingReq",new Dictionary<string,object?>{["Id"]=id,["Seckill"]=false,["Discount"]=false});
    Check(protocol.TryDecodeFrame(bytes,out var frame,out var consumed) && consumed==bytes.Length,"Complete original205 request");return frame!;
   }
   void Denial(INativeGameStore who,string id,int code)
   {
    var bytes=wire.Reply(Request(id),who,out _);
    Check(protocol.TryDecodeFrame(bytes,out var frame,out var consumed) && consumed==bytes.Length && frame!.ApiName=="ApiCommAck" &&
     Convert.ToInt32(frame.Fields!["Api"])==205 && Convert.ToInt32(frame.Fields["Code"])==code,"Original upgrade descriptor denial");
   }
   var otherFood=Amount(1,"food");var otherPower=power.Read(1,1);
   if(hall4)
   {
    Check((int)Sql("SELECT level FROM buildings WHERE character_id=2 AND kind='6'")! ==3,"Accepted native Wall3 dependency input");
    // Explicit component-only negative prerequisite fixture; no native grant.
    Sql("UPDATE buildings SET level=2 WHERE character_id=2 AND kind='6'");
    Denial(actor,wireId,122);Check(Amount(2,"food")==food && Amount(2,"wood")==wood,"Missing original Wall3 prerequisite charges nothing");
    Sql("UPDATE buildings SET level=3 WHERE character_id=2 AND kind='6'");
   }
   else Denial(otherActor,"local-city-wall",122);
   Check(Amount(1,"food")==otherFood && power.Read(1,1)==otherPower,"Other native player's state retained");
   Denial(actor,"absent-building",111);
   try{store.Begin(1,2,buildingId,false,false);throw new InvalidDataException("Foreign owner accepted");}catch(UnauthorizedAccessException){count++;}
   Check(!store.Begin(2,2,buildingId,true,false).Success && !store.Begin(2,2,buildingId,false,true).Success,"Unknown instant and discount variants denied");
   Set("food",costFood-1);Denial(actor,wireId,110);Check(Amount(2,"food")==costFood-1 && Amount(2,"wood")==wood,"Food denial charges nothing");Set("food",food);
   Set("wood",costWood-1);Denial(actor,wireId,110);Check(Amount(2,"food")==food && Amount(2,"wood")==costWood-1,"Wood denial charges nothing");Set("wood",wood);
   var results=Enumerable.Range(0,8).Select(_=>Task.Run(()=>store.Begin(2,2,buildingId,false,false))).ToArray();Task.WaitAll(results);
   Check(results.All(t=>t.Result.Success) && results.Count(t=>!t.Result.Replayed)==1 && results.Select(t=>t.Result.Job!.Id).Distinct().Count()==1,"Concurrent identical requests reserve once");
   var job=results[0].Result.Job!;
   Check(job.Type==type && job.FromLevel==fromLevel && job.ToLevel==fromLevel+1 && job.Duration==duration && job.Due==job.Start+duration && job.Revision==rules.Original.Revision,"Captured original task and duration");
   Check(Amount(2,"food")==food-costFood && Amount(2,"wood")==wood-costWood && power.Read(2,2).Total==before.Total,"Original cost once, no early power");
   Check(store.AdvanceDue()==0,"Completion cannot occur before original due time");
   clock.Current=DateTimeOffset.FromUnixTimeMilliseconds(job.Due);
   using(var failing=new CityUpgradeStore(connection,rules,(_,_,_,_,_)=>throw new InvalidOperationException("upgrade-rollback"),clock))
   {
    try{failing.AdvanceDue();throw new InvalidDataException("Failed observer committed");}catch(InvalidOperationException e) when(e.Message=="upgrade-rollback"){count++;}
    Check((int)Sql("SELECT level FROM buildings WHERE character_id=2 AND kind=$1",kind)! ==fromLevel &&
     failing.Delivery(2,2,0,true).Jobs.Single(j=>j.Id==job.Id).State=="upgrading","Building and task rollback together");
   }
   using(var reopened=new CityUpgradeStore(connection,rules,power.ObserveCityUpgrade,clock))
   {
    Check(reopened.AdvanceDue()==1 && reopened.AdvanceDue()==0,"Offline store reopen completes once");
    Check(power.Read(2,2).Total==before.Total+delta && Amount(2,"food")==food-costFood && Amount(2,"wood")==wood-costWood,"Original power delta and retained costs");
    Check(!reopened.Begin(2,2,buildingId,false,false).Success,"Unverified next level stays unavailable");
   }
   Check((long)Sql("SELECT count(*) FROM native_city_upgrade_v286_outbox WHERE job_id=$1",job.Id)! ==2 &&
    (long)Sql("SELECT count(*) FROM native_city_upgrade_v286_power_events WHERE job_id=$1",job.Id)! ==1,"One durable begin/completion and power event");
   Check((long)Sql("SELECT unit_count FROM native_training_unit_stock WHERE character_id=2 AND unit_id=3")! ==initialStock && power.Read(1,1)==otherPower,"Existing troops and other player retained");
   Console.WriteLine(JsonSerializer.Serialize(new{verified=true,checks=count,nativeClientAccepted=false,scope=hall4?"Schema0/Hall3-to-4/original-row104":"Schema0/Wall2-to-3/original-row603",durationMs=duration,powerDelta=delta}));
  }
  finally{Environment.SetEnvironmentVariable("ROK_BUILDING_RULES_PATH",oldBuilding);Environment.SetEnvironmentVariable("ROK_CITY_UPGRADE_RULES_PATH",oldCity);}
 }
 private sealed class Clock:TimeProvider
 {
  public DateTimeOffset Current=DateTimeOffset.UtcNow;
  public override DateTimeOffset GetUtcNow()=>Current;
 }
 private static void Need(bool condition,string message){if(!condition)throw new InvalidDataException(message);}
 public static void Run(string legacy,string feature,string catalog)
 {
  var prior=Environment.GetEnvironmentVariable("ROK_CITY_UPGRADE_RULES_PATH");
  Environment.SetEnvironmentVariable("ROK_CITY_UPGRADE_RULES_PATH",feature);
  try
  {
   var rules=CityUpgradeRules.Load(legacy,catalog);Need(rules.Admits(1,3) && rules.Admits(6,2) && !rules.Admits(1,4),"Bounded row admission");
   var connection=Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION")!;
   using var data=NpgsqlDataSource.Create(connection);
   long Amount(string kind)
   {using var c=data.CreateCommand("SELECT amount FROM resources WHERE character_id=2 AND kind=$1");c.Parameters.AddWithValue(kind);return (long)c.ExecuteScalar()!;}
   void SetFood(long amount)
   {using var c=data.CreateCommand("UPDATE resources SET amount=$1 WHERE character_id=2 AND kind='food'");c.Parameters.AddWithValue(amount);Need(c.ExecuteNonQuery()==1,"Owned component resource fixture");}
   using var power=new NativePowerStore(connection,"./data/native-power-catalog-20260927/tables.json",legacy,
    "./evidence/native-power-v97-inputs-verified-20260930.json",
    "./evidence/native-talent-prerequisite-static-20260928.json");
   power.Initialize(new[]{(1L,1L),(2L,2L)});
   var initial=power.Read(2,2);var clock=new Clock();var food=Amount("food");var wood=Amount("wood");
   Need(food>=6500 && wood>=6500,"Accepted funded Hall2 input");
   using(var store=new CityUpgradeStore(connection,rules,power.ObserveCityUpgrade,clock))
   {
    Need(!store.Begin(2,2,"1",true,false).Success && !store.Begin(2,2,"1",false,true).Success,"Unknown instant/discount variants denied");
    Need(!store.Begin(2,2,"foreign-building",false,false).Success,"Absent owner-scoped building denied");
    try{store.Begin(1,2,"1",false,false);throw new InvalidDataException("Foreign character accepted");}catch(UnauthorizedAccessException){}
    SetFood(6499);Need(store.Begin(2,2,"1",false,false).Reason=="insufficient-upgrade-resources","Insufficient original resources denied");SetFood(food);
    var results=Enumerable.Range(0,8).Select(_=>Task.Run(()=>store.Begin(2,2,"1",false,false))).ToArray();Task.WaitAll(results);
    Need(results.All(r=>r.Result.Success) && results.Count(r=>!r.Result.Replayed)==1 && results.Select(r=>r.Result.Job!.Id).Distinct().Count()==1,"Concurrent requests spend once");
    var job=results[0].Result.Job!;
    Need(job.Type==1 && job.FromLevel==2 && job.ToLevel==3 && job.Duration==300000 && job.Due-job.Start==300000 && job.Revision==rules.Original.Revision,"Captured original task identity and duration");
    Need(Amount("food")==food-6500 && Amount("wood")==wood-6500 && power.Read(2,2).Total==initial.Total,"Original cost once; incomplete Hall retains power");
    using var wall=data.CreateCommand("SELECT id FROM buildings WHERE character_id=2 AND kind='6'");var wallId=(string)wall.ExecuteScalar()!;
    Need(store.Begin(2,2,wallId,false,false).Reason=="local-single-construction-queue-full","Existing queue cannot be bypassed");
    Need(store.AdvanceDue()==0,"Not finished before original deadline");
    clock.Current=DateTimeOffset.FromUnixTimeMilliseconds(job.Due);
   }
   // Reopen on the same database. A completion observer failure must roll back
   // the building, completion outbox and job together.
   using(var failing=new CityUpgradeStore(connection,rules,(_,_,_,_,_)=>throw new InvalidOperationException("component-observer-rollback"),clock))
   {
    try{failing.AdvanceDue();throw new InvalidDataException("Observer failure accepted");}catch(InvalidOperationException e) when(e.Message=="component-observer-rollback"){}
    Need(failing.Delivery(2,2,0,true).Jobs.Last(j=>j.Type==1).State=="upgrading","Observer failure preserves pending task");
   }
   using(var reopened=new CityUpgradeStore(connection,rules,power.ObserveCityUpgrade,clock))
   {
    Need(reopened.AdvanceDue()==1 && reopened.AdvanceDue()==0,"Durable completion once after reopen");
    Need(power.Read(2,2).Total==initial.Total+38 && Amount("food")==food-6500 && Amount("wood")==wood-6500,"Persisted original Hall3 power/cost");
    Need(!reopened.Begin(2,2,"1",false,false).Success,"Unverified Hall4 denied");
   }
   using var audit=data.CreateCommand("SELECT count(*) FROM native_city_upgrade_v286_outbox o JOIN native_city_upgrade_v286_jobs j ON j.id=o.job_id WHERE j.character_id=2 AND j.type=1");
   Need((long)audit.ExecuteScalar()! ==2,"Exactly one begin and completion notification");
   Console.WriteLine("CITY_UPGRADE_COMPONENT_OK original-row103 cost6500/6500 duration300000 concurrent8/spend1 ownership insufficient queue replay reopen completion1 power38 observer-rollback Hall4-denied");
  }
  finally{Environment.SetEnvironmentVariable("ROK_CITY_UPGRADE_RULES_PATH",prior);}
 }
}
