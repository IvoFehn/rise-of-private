using Npgsql;
using Rok.ConstructionV231;
using Rok.PowerV131;
using Rok.Persistence;

public static class StableComponentChecks
{
 private sealed class Clock:TimeProvider{public DateTimeOffset Current=DateTimeOffset.UtcNow;public override DateTimeOffset GetUtcNow()=>Current;}
 private static void Need(bool value,string message){if(!value)throw new InvalidDataException(message);}
 public static void RunSiege(string baseline,string feature,Rok.ProtocolInputs.VerifiedNativeProtocolInput input,RecoveredNativeRules rules)
 {
  var checks=0;void Check(bool value,string message){Need(value,message);checks++;}
  Check(rules.SiegeAdmitted && rules.Construction.CitySizes[4]==45,"Explicit original Siege and Hall4 geometry admission");
  var connection=Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION")!;
  using var data=NpgsqlDataSource.Create(connection);
  object? Sql(string sql,params object[] values){using var c=data.CreateCommand(sql);foreach(var v in values)c.Parameters.AddWithValue(v);return c.ExecuteScalar();}
  long Balance(string kind)=>(long)Sql("SELECT amount FROM resources WHERE character_id=2 AND kind=$1",kind)!;
  void Set(string kind,long value)=>Sql("UPDATE resources SET amount=$2 WHERE character_id=2 AND kind=$1",kind,value);
  using var power=NativePowerStore.FromRecoveredOriginalInputs(connection,Environment.GetEnvironmentVariable("ROK_NATIVE_HERO_CATALOG_PATH")!,feature,rules);
  power.Initialize(new[]{(1L,1L),(2L,2L)});
  var initialPower=power.Read(2,2).Total;var food=Balance("food");var wood=Balance("wood");var clock=new Clock();
  using var store=new ConstructionStore(connection,rules.Construction,power.ObserveConstruction,clock);
  Check(store.Begin(1,1,12,10,-4,false,false).Reason=="building-count-limit","Hall below four cannot build Workshop");
  try{store.Begin(1,2,12,10,-4,false,false);throw new InvalidDataException("Foreign construction accepted");}catch(UnauthorizedAccessException){checks++;}
  Check(!store.Begin(2,2,12,10,-4,true,false).Success && !store.Begin(2,2,12,10,-4,false,true).Success,"Unproved construction variants denied");
  Check(store.Begin(2,2,12,0,0,false,false).Reason=="occupied-building-position","Original Hall footprint blocks construction");
  Check(store.Begin(2,2,12,-23,-22,false,false).Reason=="invalid-building-position" && store.Begin(2,2,12,17,16,false,false).Reason=="invalid-building-position","Hall4 outer cells reject out-of-bounds footprint");
  Set("food",399);Check(store.Begin(2,2,12,16,-22,false,false).Reason=="insufficient-construction-resources" && Balance("food")==399,"Workshop food shortage costs nothing");Set("food",food);
  Set("wood",499);Check(store.Begin(2,2,12,16,-22,false,false).Reason=="insufficient-construction-resources" && Balance("wood")==499,"Workshop wood shortage costs nothing");Set("wood",wood);
  var begins=Enumerable.Range(0,8).Select(_=>Task.Run(()=>store.Begin(2,2,12,16,-22,false,false))).ToArray();Task.WaitAll(begins);
  Check(begins.All(t=>t.Result.Success) && begins.Count(t=>!t.Result.Replayed)==1 && begins.Select(t=>t.Result.Job!.Id).Distinct().Count()==1,"Concurrent Workshop start spends once at inclusive border");
  var job=begins[0].Result.Job!;
  Check(job.Type==12 && job.Duration==2000 && job.Due-job.Start==2000,"Original two-second Workshop task");
  using(var captured=System.Text.Json.JsonDocument.Parse(job.Terms))Check(captured.RootElement.GetProperty("extensionHash").GetString()==rules.Construction.ExtensionHash && captured.RootElement.GetProperty("citySize").GetInt32()==45,"Captured extension revision and geometry");
  Check(Balance("food")==food-400 && Balance("wood")==wood-500 && power.Read(2,2).Total==initialPower,"Workshop costs once and no pending power");
  Check(store.Begin(2,2,12,10,-4,false,false).Reason=="building-count-limit","Only one Workshop including pending instance");
  var trainingRules=rules.Training;using var training=new Rok.TrainingV105.TrainingStore(connection,trainingRules[0],trainingRules.Skip(1).ToArray(),power.ObserveTrainingClaim,clock);
  Check(!training.Begin(2,2,job.Building,4,1,false,false).Success,"Unfinished Workshop cannot train");
  Check(store.AdvanceDue()==0,"No early construction completion");clock.Current=DateTimeOffset.FromUnixTimeMilliseconds(job.Due);
  using(var failing=new ConstructionStore(connection,rules.Construction,(_,_,_,_,_)=>throw new InvalidOperationException("rollback"),clock))
  {
   try{failing.AdvanceDue();throw new InvalidDataException("Observer failure committed");}catch(InvalidOperationException e) when(e.Message=="rollback"){checks++;}
   Check(store.Delivery(2,2,0,true).Jobs.Single(j=>j.Id==job.Id).State=="building" && power.Read(2,2).Total==initialPower,"Failed completion rolls back building and power");
  }
  var priorExtension=Environment.GetEnvironmentVariable("ROK_RECOVERY_RULE_EXTENSIONS")!;
  var variantPath=Path.Combine(Path.GetTempPath(),"rok-component-rules-"+Guid.NewGuid().ToString("N")+".json");
  try
  {
   var variant=System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllBytes(priorExtension))!;
   variant["revision"]="component-unrelated-configuration-change";File.WriteAllText(variantPath,variant.ToJsonString());
   Environment.SetEnvironmentVariable("ROK_RECOVERY_RULE_EXTENSIONS",variantPath);
   var changed=new RecoveredNativeRules(rules.Input);
   Check(changed.Construction.ExtensionHash!=rules.Construction.ExtensionHash,"Configuration revision changed after job start");
   using var changedPower=NativePowerStore.FromRecoveredOriginalInputs(connection,Environment.GetEnvironmentVariable("ROK_NATIVE_HERO_CATALOG_PATH")!,feature,changed);
   using var reopen=new ConstructionStore(connection,changed.Construction,changedPower.ObserveConstruction,clock);
   Check(reopen.AdvanceDue()==1 && reopen.AdvanceDue()==0 && power.Read(2,2).Total==initialPower+5,"Reopened Workshop completes captured task once despite unrelated config change");
   Check(reopen.Delivery(2,2,0,true).Jobs.Single(j=>j.Id==job.Id).Terms==job.Terms,"In-flight task retains original captured terms");
  }
  finally{Environment.SetEnvironmentVariable("ROK_RECOVERY_RULE_EXTENSIONS",priorExtension);File.Delete(variantPath);}
  using var actor=new PostgresNativeGameStore(connection,2,2,rules:NativeBasisRules.Load(baseline));
  var protocol=new VersionedProtocolAdapter(input);var wire=new Rok.TrainingWireV105.NativeTrainingWire(protocol,training);
  VersionedProtocolAdapter.GatewayFrame Request(string name,Dictionary<string,object?> fields){var bytes=protocol.Frame(name,fields);Check(protocol.TryDecodeFrame(bytes,out var frame,out var used) && used==bytes.Length,"Original request roundtrip");return frame!;}
  Dictionary<string,object?> Fields(long count)=>new(){["BuildingId"]=job.Building,["UnitId"]=4,["UnitCount"]=count,["Seckill"]=false,["Discount"]=false};
  void Denied(VersionedProtocolAdapter.GatewayFrame request,int code){var bytes=wire.Reply(request,actor,out _);Check(protocol.TryDecodeFrame(bytes,out var frame,out var used) && used==bytes.Length && frame!.ApiName=="ApiCommAck" && frame.Fields!["Code"] is int actual && actual==code,"Original denial code");}
  Denied(Request("ApiTrainingBeginReq",Fields(21)),145);
  Set("food",59);Denied(Request("ApiTrainingBeginReq",Fields(1)),110);Check(Balance("food")==59,"Ram shortage no debit");Set("food",food-400);
  var trains=Enumerable.Range(0,8).Select(_=>Task.Run(()=>training.Begin(2,2,job.Building,4,2,false,false))).ToArray();Task.WaitAll(trains);
  Check(trains.All(t=>t.Result.Success) && trains.Count(t=>!t.Result.Replayed)==1,"Concurrent Ram start spends once");var task=trains[0].Result.Job!;
  Check(task.Total==30000 && task.Due-task.Start==30000 && task.Unit==4 && task.Count==2,"Captured Ram duration and count");
  Check(Balance("food")==food-520 && Balance("wood")==wood-620 && power.Read(2,2).Total==initialPower+5,"Ram costs sixty of each per unit; no pending troop power");
  Check(!training.Begin(2,2,job.Building,4,3,false,false).Success,"Different active training intent denied");
  Denied(Request("ApiTrainingEndReq",new(){["buildingId"]=job.Building}),147);
  clock.Current=DateTimeOffset.FromUnixTimeMilliseconds(task.Due);Check(training.AdvanceDue()==1 && training.AdvanceDue()==0,"Offline Ram completion once");
  using(var failing=new Rok.TrainingV105.TrainingStore(connection,trainingRules[0],trainingRules.Skip(1).ToArray(),(_,_,_,_,_)=>throw new InvalidOperationException("rollback"),clock))
  {
   try{failing.Claim(2,2,job.Building);throw new InvalidDataException("Claim observer failure committed");}catch(InvalidOperationException e) when(e.Message=="rollback"){checks++;}
   Check(!training.Snapshot(2,2).UnitStocks.Any(s=>s.Unit==4),"Ram claim rollback has no stock");
  }
  var claims=Enumerable.Range(0,8).Select(_=>Task.Run(()=>training.Claim(2,2,job.Building))).ToArray();Task.WaitAll(claims);
  Check(claims.All(t=>t.Result.Success) && claims.Count(t=>!t.Result.Replayed)==1 && training.Snapshot(2,2).UnitStocks.Single(s=>s.Unit==4).Count==2 && power.Read(2,2).Total==initialPower+7,"Ram credit and power exactly once");
  using(var reopen=new Rok.TrainingV105.TrainingStore(connection,trainingRules[0],trainingRules.Skip(1).ToArray(),power.ObserveTrainingClaim,clock))Check(reopen.Claim(2,2,job.Building).Replayed && reopen.Snapshot(2,2).UnitStocks.Single(s=>s.Unit==4).Count==2,"Migration/reopen does not duplicate stock or reward");
  Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(new{verified=true,checks,nativeClientAccepted=false,scope="Schema0 Workshop1201 Hall4 and T1 Ram4",originalQueueRulesAccepted=false}));
 }
 public static void RunRecovered(string schema,string observation,string client,string catalogue,string baseline,string feature,string retainedTestRoot,string output)
 {
  var protocol=Rok.ProtocolInputs.VerifiedNativeProtocolInput.Load(schema,observation,client);
  var input=Rok.ProtocolInputs.VerifiedNativeRuleInput.Load(protocol,client,catalogue,baseline,feature);
  var rules=new RecoveredNativeRules(input);
  Need(!input.NativeGameplayAccepted && !input.MissingHistoricalWitnessesRecreated && !rules.OriginalQueueRulesKnown,"Recovery cannot claim lost witnesses or native acceptance");
  Need(rules.Construction.AdmittedTypes.SequenceEqual(new[]{14,28,10,11}) && rules.Construction.MaxActive==1,"Retained bounded construction policy");
  Need(rules.CityUpgrades.AdmittedRows.SequenceEqual(new[]{103,602,603,104}) && !rules.CityUpgrades.Admits(12,1),"Retained upgrade scope; unaccepted Workshop remains closed");
  Need(rules.ResourceBuildings.AdmittedTypes.SequenceEqual(new[]{2,3}),"Retained ordinary resource building scope");
  Need(rules.Construction.GlobalHash==input.FeatureSha256 && rules.BaseConstruction.GlobalHash==input.BaseSha256 &&
   rules.ResourceBuildings.GlobalHash==input.BaseSha256 && rules.CityUpgrades.Original.GlobalHash==input.FeatureSha256,"Separate immutable configuration origins");
  foreach(var entry in new[]{(1,50L,50L,9),(2,60L,40L,10),(3,40L,60L,11)})
  {
   var actual=rules.Training.Single(r=>r.UnitId==entry.Item1);
   Need(actual.Food==entry.Item2 && actual.Wood==entry.Item3 && actual.Seconds==15 && actual.Capacity==20 && actual.BuildingType==entry.Item4 && actual.BuildingLevel==1,"Original T1 cost, duration and capacity");
  }
  // The retained original UI captures independently corroborate data display.
  // Their transitive old F: pins are missing; do not turn them into a fresh gate.
  var captures=new[]{
   ("20261001T200324225351Z-source.json","566d2690188630aa61691fb37a834959bf0f3982ba8d9cdd6e4dedcd524ee5bc",10),
   ("20261002T002728782913Z-source.json","7c259f099994a431f040517d2b0e3ba2f8bdf65a8369df69670e840094a436c9",11)};
  foreach(var capture in captures)
  {
   var bytes=File.ReadAllBytes(Path.Combine(retainedTestRoot,"features","scout-exploration",capture.Item1));
   Need(ConstructionRules.Hash(bytes)==capture.Item2,"Preserved original UI capture unchanged");
   using var doc=System.Text.Json.JsonDocument.Parse(bytes);
   var shown=doc.RootElement.GetProperty("stages").GetProperty("preview").GetProperty("after").GetProperty("config");
   foreach(var field in new[]{"ID","Type","Schema","Level","Food","Wood","Stone","Coin","BuildingTime","Power","Width","Length","PreType1","PreLevel1","Enable"})
    Need(shown.GetProperty(field).GetInt64()==rules.Construction.Row(capture.Item3,1)[field].GetInt64(),"Retained native building display agrees: "+field);
  }
  Need(rules.Construction.Limits[10]["Level_2"].GetInt64()==0 && rules.Construction.Limits[10]["Level_3"].GetInt64()==1 &&
   rules.Construction.Limits[11]["Level_1"].GetInt64()==0 && rules.Construction.Limits[11]["Level_2"].GetInt64()==1,"Original prerequisites and construction limits retained");
  var mutable=input.Table("training_Training");mutable[0].Clear();
  Need(input.Table("training_Training")[0].Count>0,"Consumers cannot mutate the admitted original snapshot");
  Directory.CreateDirectory(output);
  void Reject(Action action,string reason)
  {try{action();}catch(InvalidDataException){return;}throw new InvalidDataException("Bad input admitted: "+reason);}
  var tampered=Path.Combine(output,"changed-rules.json");
  File.WriteAllText(tampered,File.ReadAllText(baseline).Replace("\"foodPerUnit\": 50","\"foodPerUnit\": 49"));
  Need(ConstructionRules.Hash(File.ReadAllBytes(tampered))!=input.BaseSha256,"Negative fixture actually changes input");
  Reject(()=>Rok.ProtocolInputs.VerifiedNativeRuleInput.Load(protocol,client,catalogue,tampered,feature),"changed original cost");
  Reject(()=>Rok.ProtocolInputs.VerifiedNativeRuleInput.Load(protocol,client,catalogue,feature,baseline),"mixed configuration origins");
  var quests=Rok.NormalQuestsV378.NormalQuestRules.FromRecoveredInputs(input);
  var itemQuest=Rok.Progression.NativeQuestRewardRules.FromRecoveredInputs(input);
  var stateBytes=File.ReadAllBytes(Path.Combine(retainedTestRoot,"features","scout-exploration","20261002T094651681779Z-source","after-sql.json"));
  Need(ConstructionRules.Hash(stateBytes)=="d8b01eb08dfd62df44f93de098a6fc77ee8a54c308dcf3f792c87d19b33e3190","Exact retained original state export");
  using(var state=System.Text.Json.JsonDocument.Parse(stateBytes))
  {
   var stateRows=state.RootElement.GetProperty("rows");
   var normal=stateRows.GetProperty("native_normal_quest_v378_rules").EnumerateArray().Single();
   var items=stateRows.GetProperty("native_quest_items_v393_rules").EnumerateArray().Single();
   Need(quests.TermsHash==normal.GetProperty("terms_sha256").GetString(),"Recovered original resource quest immutable terms match retained database");
   Need(itemQuest.Hash==items.GetProperty("checksum").GetString(),"Recovered item quest immutable terms match retained database");
   Need(Rok.Progression.NativeHeroXpRules.Canonical(quests.Terms)==Rok.Progression.NativeHeroXpRules.Canonical(normal.GetProperty("terms").GetRawText()),"Full resource quest terms preserved");
   Need(itemQuest.Terms==Rok.Progression.NativeHeroXpRules.Canonical(items.GetProperty("terms").GetRawText()),"Full item quest terms preserved");
  }
  var adapter=new VersionedProtocolAdapter(protocol);
  var world=NativeWorldMapAckDefaultV642.FromRecoveredDescriptor(protocol);
  var worldBytes=File.ReadAllBytes(Path.Combine(retainedTestRoot,"evidence-v644","component.json"));
  Need(ConstructionRules.Hash(worldBytes)=="549dd7986603ed968282c095ca7707d76e15c8b57a65d59a8c6a836b0fc24815","Retained world component unchanged");
  using(var originalWorld=System.Text.Json.JsonDocument.Parse(worldBytes))
  {
   var before=NativeGatewayFraming.FrameBody(Convert.FromHexString(originalWorld.RootElement.GetProperty("beforeBodyHex").GetString()!));
   var expected=NativeGatewayFraming.FrameBody(Convert.FromHexString(originalWorld.RootElement.GetProperty("afterBodyHex").GetString()!));
   Need(world.Complete(adapter,before).SequenceEqual(expected),"Recovered required MapID18 default matches retained native wire component");
   Need(world.Complete(adapter,expected).SequenceEqual(expected),"An explicit original world field is preserved");
   Reject(()=>world.Complete(adapter,before[..^1]),"incomplete world frame");
   Need(adapter.TryDecodeFrame(before,out var decoded,out _) && decoded?.Fields is not null,"Retained original world payload decodes");
   var partial=new Dictionary<string,object?>(decoded!.Fields!);partial.Remove("Objects");
   // Remove a concretely required original field, not an assumed name.
   using var descriptor=protocol.OpenSchema();
   var required=descriptor.RootElement.GetProperty("messages").GetProperty("EnterWorldMapAck").EnumerateArray()
    .First(f=>f.GetProperty("label").GetString()=="required" && f.GetProperty("name").GetString()!="MapID").GetProperty("name").GetString()!;
   partial.Remove(required);
   Reject(()=>world.Complete(adapter,adapter.Frame("ApiEnterWorldMapAck",partial)),"missing other required field");
  }
  var powerReads = new System.Collections.Generic.List<object>();
  var recoveryActionDenials=0;
  if (Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION") is string connection)
  {
   var powerCatalog=Environment.GetEnvironmentVariable("ROK_NATIVE_HERO_CATALOG_PATH")??throw new InvalidDataException("Explicit original power catalog required");
   using var power=NativePowerStore.FromRecoveredOriginalInputs(connection,powerCatalog,feature,rules);
   foreach(var actor in new[]{(1L,1L),(2L,2L)})
   {
    var actual=power.Read(actor.Item1,actor.Item2);
    Need(actual.Total<=actual.Peak,"Restored actual power cannot exceed recorded peak");
    powerReads.Add(new{account=actor.Item1,character=actor.Item2,power=actual});
   }
   try{power.Read(1,2);throw new InvalidDataException("Foreign restored power admitted");}catch(UnauthorizedAccessException){}
   recoveryActionDenials=CheckRetainedActionDenials(connection,protocol,input,catalogue,baseline,retainedTestRoot,powerCatalog);
  }
  var result=new{
   componentPassed=true,originalCatalogSha256=input.CatalogSha256,originalExcelSha256=Rok.ProtocolInputs.VerifiedNativeRuleInput.OriginalExcelSha256,
   schemaSha256=input.ProtocolSchemaSha256,baseConfigurationSha256=input.BaseSha256,featureConfigurationSha256=input.FeatureSha256,
   constructionTypes=rules.Construction.AdmittedTypes,upgradeRows=rules.CityUpgrades.AdmittedRows,
   resourceTypes=rules.ResourceBuildings.AdmittedTypes,training=rules.Training,
   restoredPowerReads=powerReads,recoveryActionDenials,retainedBuildingUiCapturesCompared=2,changedInputRejected=true,sharedSnapshotImmutable=true,
   originalWorldDefaultComponentPassed=true,retainedQuestTermsCompared=2,historicalTransitiveWitnessPinsAvailable=false,originalQueueRulesKnown=false,
   nativeClientRuns=0,nativeGameplayAccepted=false,fullGameAccepted=false};
  File.WriteAllText(Path.Combine(output,"result.json"),System.Text.Json.JsonSerializer.Serialize(result,new System.Text.Json.JsonSerializerOptions{WriteIndented=true}));
  Console.WriteLine("Recovered original construction/training rule component PASS; fresh native gate remains pending.");
 }
 private static int CheckRetainedActionDenials(string connection,Rok.ProtocolInputs.VerifiedNativeProtocolInput protocolInput,Rok.ProtocolInputs.VerifiedNativeRuleInput ruleInput,string catalogue,string baseline,string testRoot,string powerCatalog)
 {
  var repo=Path.GetFullPath(Path.Combine(Path.GetDirectoryName(catalogue)!,"../../.."));
  var xpCatalog=Path.Combine(repo,"data/native-hero-experience-catalog-20260927/tables.json");
  var retained=Rok.ProtocolInputs.VerifiedRestoredDocuments.Load(Path.Combine(testRoot,"features/scout-exploration/20261002T094651681779Z-source/after-sql.json"));
  var heroCodec=NativeHeroDocumentCodec.FromRecoveredSchema(protocolInput,powerCatalog,retained);
  var itemCodec=Rok.Inventory.NativeItemDocumentCodec.FromRecoveredSchema(protocolInput,xpCatalog,retained);
  using var heroes=new NativeHeroStateStore(connection,heroCodec);
  using var items=new Rok.Inventory.NativeItemInventoryStore(connection,itemCodec);
  using var progression=new Rok.Progression.NativeHeroXpTransactionStore(connection,heroCodec,itemCodec,xpCatalog);
  progression.AdmitRetainedReadOnlyHistory(retained);
  var progressionRules=new Rok.Progression.NativeProgressionRules(baseline,xpCatalog);
  var questCatalogue=new Rok.Quests.QuestCatalogue(catalogue);
  using var rewards=new Rok.Progression.NativeQuestRewardStore(connection,progression,heroCodec,itemCodec,Rok.Progression.NativeQuestRewardRules.FromRecoveredInputs(ruleInput),questCatalogue);
  progression.BindQuestRewards(rewards);rewards.Initialize();
  using var normalQuests=new Rok.NormalQuestsV378.NormalQuestStore(connection,Rok.NormalQuestsV378.NormalQuestRules.FromRecoveredInputs(ruleInput),questCatalogue,heroCodec,itemCodec);
  var protocol=new VersionedProtocolAdapter(protocolInput);var wire=new NativeQuestItemsWireV404(protocol,normalQuests,rewards);var cases=0;
  foreach(var identity in new[]{(1L,1L),(2L,2L)})
  {
   using var actor=new PostgresNativeGameStore(connection,identity.Item1,identity.Item2,rules:progressionRules.Basis,heroState:heroes,itemState:items,progression:progression,progressionRules:progressionRules);
   var dispatcher=new LocalGatewayDispatcher(protocol,actor,new(),NativeRoleServer.Load(baseline));
   var denied=dispatcher.ExecuteHeroXp(new(391,"ApiHeroAddExpReq",new Dictionary<string,object?>{["HeroId"]=14,["ItemId"]=128,["ItemCnt"]=1}),"recovery:denied:xp");
   Need(denied.Result is null && denied.Denial is not null,"Retained XP cannot disconnect or return success");Forbid(denied.Denial!,391);cases++;
   var quest=wire.Reply(new(143,"ApiQuestGetRewardReq",new Dictionary<string,object?>{["Id"]=6852}),actor);
   Need(quest.ItemEventId==0,"Denied reward cannot advance delivery");Forbid(quest.Bytes,143);cases++;
   var bootstrap=actor.ProgressionBootstrap();Need(actor.ProgressionEventsAfter(bootstrap.Cursor).Events.Count==0,"Read path survives both command denials");
  }
  return cases;
  void Forbid(byte[] bytes,int api)
  {
   Need(protocol.TryDecodeClientFrame(bytes,out var frame,out var used) && used==bytes.Length && frame!.ApiName=="ApiCommAck" && frame.Fields!["Api"] is int actual && actual==api && frame.Fields["Code"] is int and 8,"Existing ApiForbid denial wire required");
  }
 }
 public static void Run(string legacy,string feature,string catalog)
 {
  var prior=Environment.GetEnvironmentVariable("ROK_BUILDING_RULES_PATH");var priorCity=Environment.GetEnvironmentVariable("ROK_CITY_UPGRADE_RULES_PATH");
  Environment.SetEnvironmentVariable("ROK_BUILDING_RULES_PATH",feature);
  using var config=System.Text.Json.JsonDocument.Parse(File.ReadAllBytes(feature));
  Environment.SetEnvironmentVariable("ROK_CITY_UPGRADE_RULES_PATH",config.RootElement.GetProperty("nativeStableConstruction").GetProperty("baseConfiguration").GetProperty("path").GetString());
  try
  {
   var rules=FeatureConstructionRules.Load(legacy,catalog);var hasArchery=false;
   if(Environment.GetEnvironmentVariable("ROK_BUILDING_RULES_PATH") is { } rulePath)
   {using var ruleDoc=System.Text.Json.JsonDocument.Parse(File.ReadAllBytes(rulePath));hasArchery=ruleDoc.RootElement.GetProperty("nativeStableConstruction").TryGetProperty("archeryPreview",out _);}
   var admitted=hasArchery?new[]{14,28,10,11}:new[]{14,28,10};Need(rules.AdmittedTypes.SequenceEqual(admitted),"Only individually witnessed building admissions");
   var connection=Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION")!;using var data=NpgsqlDataSource.Create(connection);
   long Amount(string kind){using var c=data.CreateCommand("SELECT amount FROM resources WHERE character_id=2 AND kind=$1");c.Parameters.AddWithValue(kind);return (long)c.ExecuteScalar()!;}
   long AmountFor(long character,string kind){using var c=data.CreateCommand("SELECT amount FROM resources WHERE character_id=$1 AND kind=$2");c.Parameters.AddWithValue(character);c.Parameters.AddWithValue(kind);return (long)c.ExecuteScalar()!;}
   void Set(string kind,long value){using var c=data.CreateCommand("UPDATE resources SET amount=$2 WHERE character_id=2 AND kind=$1");c.Parameters.AddWithValue(kind);c.Parameters.AddWithValue(value);Need(c.ExecuteNonQuery()==1,"Owned negative component fixture");}
   using var power=new NativePowerStore(connection,"./data/native-power-catalog-20260927/tables.json",hasArchery?feature:legacy,
    "./evidence/native-power-v97-inputs-verified-20260930.json","./evidence/native-talent-prerequisite-static-20260928.json",rules);
   power.Initialize(new[]{(1L,1L),(2L,2L)});var initial=power.Read(2,2);Need(initial.Total==2875,"Actual accepted Hall3 parent");var clock=new Clock();var food=Amount("food");var wood=Amount("wood");
   using(var store=new ConstructionStore(connection,rules,power.ObserveConstruction,clock))
   {
    Need(!store.Begin(1,1,10,10,3,false,false).Success,"Original Hall2 Stable count zero");
    try{store.Begin(1,2,10,10,3,false,false);throw new InvalidDataException("Foreign owner accepted");}catch(UnauthorizedAccessException){}
    Need(!store.Begin(2,2,10,10,3,true,false).Success && !store.Begin(2,2,10,10,3,false,true).Success,"Unknown instant and discount denied");
    Need(store.Begin(2,2,10,0,0,false,false).Reason=="occupied-building-position","Original Hall footprint collision denied");
    Set("food",299);Need(store.Begin(2,2,10,10,3,false,false).Reason=="insufficient-construction-resources","Original food shortfall denied");Set("food",food);
    Set("wood",399);Need(store.Begin(2,2,10,10,3,false,false).Reason=="insufficient-construction-resources","Original wood shortfall denied");Set("wood",wood);
    var tasks=Enumerable.Range(0,8).Select(_=>Task.Run(()=>store.Begin(2,2,10,10,3,false,false))).ToArray();Task.WaitAll(tasks);
    Need(tasks.All(t=>t.Result.Success) && tasks.Count(t=>!t.Result.Replayed)==1 && tasks.Select(t=>t.Result.Job!.Id).Distinct().Count()==1,"Concurrent intent costs once");
    var job=tasks[0].Result.Job!;Need(job.Type==10 && job.Duration==2000 && job.Due-job.Start==2000 && job.Revision==rules.Revision,"Captured original two-second task");
    Need(Amount("food")==food-300 && Amount("wood")==wood-400 && power.Read(2,2).Total==initial.Total,"Original cost once; pending contributes zero power");
    Need(store.Begin(2,2,10,-20,-20,false,false).Reason=="building-count-limit","Original Stable count one enforced");Need(store.AdvanceDue()==0,"No early completion");clock.Current=DateTimeOffset.FromUnixTimeMilliseconds(job.Due);
   }
   using(var failing=new ConstructionStore(connection,rules,(_,_,_,_,_)=>throw new InvalidOperationException("component-rollback"),clock))
   {
    try{failing.AdvanceDue();throw new InvalidDataException("Observer failure accepted");}catch(InvalidOperationException e) when(e.Message=="component-rollback"){}
    Need(failing.Delivery(2,2,0,true).Jobs.Last(j=>j.Type==10).State=="building","Atomic completion failure retains durable task");
   }
   using(var reopened=new ConstructionStore(connection,rules,power.ObserveConstruction,clock))
   {
    Need(reopened.AdvanceDue()==1 && reopened.AdvanceDue()==0 && power.Read(2,2).Total==2880,"Reopened completion once and original power5");
    Need(Amount("food")==food-300 && Amount("wood")==wood-400,"Costs retained after completion");
    if(hasArchery)
    {
     var afterStableFood=Amount("food");var afterStableWood=Amount("wood");
     Need(reopened.Begin(2,2,11,0,0,false,false).Reason=="occupied-building-position","Archery cannot overlap the original Hall footprint");
     Need(reopened.Begin(2,2,11,-21,-21,false,false).Reason=="invalid-building-position","Archery cannot leave the original city boundary");
     var otherFood=AmountFor(1,"food");var otherWood=AmountFor(1,"wood");var otherPower=power.Read(1,1).Total;
     using var hospitalUpgrades=new Rok.HospitalUpgradeV264.HospitalUpgradeStore(connection,rules with{AdmittedTypes=new[]{14}},power.ObserveHospitalUpgrade,clock);
     using var actor=new PostgresNativeGameStore(connection,1,1,rules:NativeBasisRules.Load(legacy));
     var protocol=new VersionedProtocolAdapter("./data/native-inventory/1.1.12.20/protocol-schema.json");
     var hospitalWire=new Rok.HospitalUpgradeV271.HospitalUpgradeWire(protocol,reopened,hospitalUpgrades);
     VersionedProtocolAdapter.GatewayFrame Request(int type,int x,int y)
     {
      var bytes=protocol.Frame("ApiNewBuildingReq",new Dictionary<string,object?>{["Type"]=type,["Pos"]=new Dictionary<string,object?>{["X"]=x,["Y"]=y},["Seckill"]=false});
      Need(protocol.TryDecodeFrame(bytes,out var frame,out var consumed) && consumed==bytes.Length,"Original complete construction request");return frame!;
     }
     var denial=hospitalWire.Reply(Request(14,12,5),actor,out _);
     Need(protocol.TryDecodeFrame(denial,out var denied,out var denialBytes) && denialBytes==denial.Length && denied!.ApiName=="ApiCommAck" &&
          denied.Fields!["Api"] is int deniedApi && deniedApi==201 && denied.Fields["Code"] is int deniedCode && deniedCode==8 &&
          AmountFor(1,"food")==otherFood && AmountFor(1,"wood")==otherWood &&
          hospitalUpgrades.Delivery(1,1,0,true).Jobs.All(j=>j.State=="completed"),"Hospital1 replay remains denied after Hospital2 upgrade without cost");
     var reply=hospitalWire.Reply(Request(11,3,10),actor,out _);
     Need(protocol.TryDecodeFrame(reply,out var ack,out var ackBytes) && ack!.ApiName=="ApiNewBuildingAck" &&
          ack.Fields!["Type"] is int ackType && ackType==11 && protocol.TryDecodeFrame(reply.AsSpan(ackBytes),out var resourceAck,out var resourceBytes) &&
          resourceAck!.ApiName=="ApiResourceNtf" && ackBytes+resourceBytes==reply.Length,"Upgraded Hospital does not block original Archery202/121");
     var otherCharacter=new ConstructionResult(true,"wire-construction-started",reopened.Delivery(1,1,0,true).Jobs.Single(j=>j.Type==11));
     Need(otherCharacter.Success && !otherCharacter.Replayed && otherCharacter.Job is {Type:11,Duration:2000},"Hall2 satisfies original Archery prerequisite");
     Need(AmountFor(1,"food")==otherFood-300 && AmountFor(1,"wood")==otherWood-400 && power.Read(1,1).Total==otherPower,
          "Other character pays original Archery costs once while building has no power");
     var otherReplay=reopened.Begin(1,1,11,3,10,false,false);
     Need(otherReplay.Success && otherReplay.Replayed && AmountFor(1,"food")==otherFood-300 && AmountFor(1,"wood")==otherWood-400,
          "Repeated own Archery intent does not charge again");
     Need(reopened.Begin(1,1,11,-15,-15,false,false).Reason=="building-count-limit","One original Archery Range allowed at Hall2");
     Need(reopened.AdvanceDue()==0,"Other character Archery does not finish before deadline");clock.Current=DateTimeOffset.FromUnixTimeMilliseconds(otherCharacter.Job!.Due);
     Need(reopened.AdvanceDue()==1 && reopened.AdvanceDue()==0 && power.Read(1,1).Total==otherPower+5,
          "Other character Archery finishes once with original five power");
     Set("food",299);Need(reopened.Begin(2,2,11,13,-5,false,false).Reason=="insufficient-construction-resources","Original Archery food shortfall denied");Set("food",afterStableFood);
     Set("wood",399);Need(reopened.Begin(2,2,11,13,-5,false,false).Reason=="insufficient-construction-resources","Original Archery wood shortfall denied");Set("wood",afterStableWood);
     var archeryTasks=Enumerable.Range(0,8).Select(_=>Task.Run(()=>reopened.Begin(2,2,11,13,-5,false,false))).ToArray();Task.WaitAll(archeryTasks);
     Need(archeryTasks.All(t=>t.Result.Success) && archeryTasks.Count(t=>!t.Result.Replayed)==1 && archeryTasks.Select(t=>t.Result.Job!.Id).Distinct().Count()==1,"Concurrent Archery intent costs once");
     var archery=archeryTasks[0].Result.Job!;Need(archery.Type==11 && archery.Duration==2000 && archery.Revision==rules.Revision,"Captured original Archery task");
     Need(Amount("food")==afterStableFood-300 && Amount("wood")==afterStableWood-400 && power.Read(2,2).Total==2880,"Archery reserves original costs without pending power");
     Need(reopened.Begin(2,2,11,-20,-20,false,false).Reason=="building-count-limit","Original Archery count limit enforced");
     Need(reopened.AdvanceDue()==0,"Archery does not complete before its deadline");clock.Current=DateTimeOffset.FromUnixTimeMilliseconds(archery.Due);
     Need(reopened.AdvanceDue()==1 && reopened.AdvanceDue()==0 && power.Read(2,2).Total==2885,"Archery completes once with original five-power increase");
    }
   }
   Console.WriteLine("STABLE_COMPONENT_OK original1001 Hall3/count1 cost300/400 time2000 concurrent8/spend1 ownership collision shortfalls pendingPower0 reopen completion1 power5 rollback");
  }
  finally{Environment.SetEnvironmentVariable("ROK_BUILDING_RULES_PATH",prior);Environment.SetEnvironmentVariable("ROK_CITY_UPGRADE_RULES_PATH",priorCity);}
 }
}
