using System.Text.Json;
using Npgsql;
using Rok.CityUpgradeV286;
using Rok.ConstructionV231;
using Rok.Inventory;
using Rok.Persistence;
using Rok.PowerV131;
using Rok.ProtocolInputs;
using Rok.TrainingV105;

// Component checks for local-speedup-v1 on a disposable native-feature clone
// (real PostgreSQL, real stores). Item and gem balances are explicit fixtures
// (free local-fake-payment-v1 packages and set gem amounts), never gameplay
// rewards. Not a native client acceptance.
public static class LocalSpeedupComponentChecks
{
    private sealed class Clock:TimeProvider
    {public DateTimeOffset Current=DateTimeOffset.UtcNow;public override DateTimeOffset GetUtcNow()=>Current;}
    // Health check of an existing clone (e.g. a copy of a client-test database):
    // every character's inventory proof chain and full city delivery, i.e. what
    // login and the delivery pumps run. Changes nothing in the game state.
    public static void VerifyAll(VerifiedNativeProtocolInput input,RecoveredNativeRules recovered)
    {
        var connection=Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION")!;
        var root=Environment.GetEnvironmentVariable("ROK_LANDING_ROOT")!;
        var test=Environment.GetEnvironmentVariable("ROK_RETAINED_TEST_ROOT")!;
        var itemCatalog=Path.Combine(root,"data/native-hero-experience-catalog-20260927/tables.json");
        var retained=VerifiedRestoredDocuments.Load(Path.Combine(test,"features/scout-exploration/20261002T094651681779Z-source/after-sql.json"));
        var ddl=Environment.GetEnvironmentVariable("ROK_TRAINING_COUNT_DDL");var expression=Environment.GetEnvironmentVariable("ROK_TRAINING_COUNT_EXPRESSION");
        var countHistory=ddl is not null && expression is not null?VerifiedNativeTrainingCountHistoryAdmission.FromCoordinatorPins(ddl,expression):null;
        var speedups=NativeBuildingSpeedups.FromConfiguration(Environment.GetEnvironmentVariable("ROK_RECOVERY_RULE_EXTENSIONS"),
            NativeItemDocumentCodec.FromRecoveredSchema(input,itemCatalog,retained),retained,itemCatalog,recovered.CityUpgrades,recovered.Input,countHistory)
            ??throw new InvalidDataException("ROK_RECOVERY_RULE_EXTENSIONS with nativeBuildingSpeedups required");
        using var cities=new CityUpgradeStore(connection,recovered.CityUpgrades,(_,_,_,_,_)=>throw new InvalidOperationException("Health check completes nothing"),null,speedups);
        using var db=new NpgsqlConnection(connection);db.Open();
        var owners=new List<(long Account,long Character)>();
        using(var c=new NpgsqlCommand("SELECT account_id,id FROM characters ORDER BY id",db))
        using(var r=c.ExecuteReader())while(r.Read())owners.Add((r.GetInt64(0),r.GetInt64(1)));
        var results=new List<object>();var failed=0;
        foreach(var (account,character) in owners)
        {
            string? error=null;var jobs=0;
            try
            {
                using(var tx=db.BeginTransaction()){speedups.Inventory.Verify(db,tx,account,character);tx.Rollback();}
                jobs=cities.Delivery(account,character,0,true).Jobs.Length;
            }
            catch(Exception e) when(e is InvalidDataException or UnauthorizedAccessException){error=e.GetType().Name+": "+e.Message;failed++;}
            results.Add(new{character,cityJobs=jobs,verified=error is null,error});
        }
        Console.WriteLine(JsonSerializer.Serialize(new{passed=failed==0,characters=results,nativeClientAccepted=false}));
        if(failed>0)throw new InvalidDataException("FAILED: inventory/city delivery proof of "+failed+" character(s)");
    }
    public static void Run(string baseline,string feature,string catalogue,VerifiedNativeProtocolInput input,RecoveredNativeRules recovered)
    {
        var checks=0;var passed=new List<string>();
        void Check(bool value,string why){if(!value)throw new InvalidDataException("FAILED: "+why);checks++;passed.Add(why);}
        var connection=Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION")!;
        var policy=LocalSpeedupPolicy.Load(Environment.GetEnvironmentVariable("ROK_LOCAL_GAME_RULES"))
            ??throw new InvalidDataException("ROK_LOCAL_GAME_RULES with an enabled speedups section required");
        Check(policy is {ItemOverflowForfeit:true,CancelRefundPercent:50,BuildingItems:true,TrainingItems:true,ResearchItems:true,SeckillRunning:true,SeckillNewBuilding:true,SeckillTraining:true,SeckillResearch:true,CancelBuilding:true},
            "Config enables every local-speedup-v1 rule, refund 50 %");
        var shop=LocalShopRules.Load(Environment.GetEnvironmentVariable("ROK_LOCAL_GAME_RULES"))??throw new InvalidDataException("Shop rules required for item fixtures");

        // 1. Original item effects and price.
        var items=new LocalSpeedupItems(recovered.Input.Table("items_items"));
        var pricing=new LocalSeckillPricing(recovered.Input.Table("autobuy_Building"));
        Check(items.Items.Count==54 && items.Items[36]==(1,3600) && items.Items[61]==(2,60) && items.Items[71]==(3,60) && items.Items[81]==(4,60) && items.Items[100]==(5,86400),
            "54 original speedup items with Target and OpValue seconds");
        Check(items.ReductionMs(LocalSpeedupItems.Training,[(36,2),(71,3)])==(2*3600+3*60)*1000L,"General + training items speed up training");
        foreach(var (target,id) in new[]{(LocalSpeedupItems.Training,61),(LocalSpeedupItems.Training,81),(LocalSpeedupItems.Technique,71),(LocalSpeedupItems.Building,91),(LocalSpeedupItems.Technique,1)})
        {
            try{items.ReductionMs(target,[(id,1)]);throw new Exception("Foreign speedup item admitted: "+id);}
            catch(InvalidDataException){checks++;}
        }
        LocalSpeedupRuntime.InstallForTest(items,pricing);LocalSpeedupPolicy.InstallForTest(policy);
        Check(CityUpgradeStore.RemainingGems(1)==3 && CityUpgradeStore.RemainingGems(60_000)==3 && CityUpgradeStore.RemainingGems(60_001)==6 &&
              CityUpgradeStore.RemainingGems(3_600_000)==120 && CityUpgradeStore.RemainingGems(0)==0,"Remaining time rounded up to seconds, CalcAutoBuyPrice(2,1,s)");

        // 2. Stores on the clone.
        using var db=new NpgsqlConnection(connection);db.Open();
        object? Sql(string sql,params object[] values){using var c=new NpgsqlCommand(sql,db);foreach(var v in values)c.Parameters.AddWithValue(v);return c.ExecuteScalar();}
        var character=(long)Sql("SELECT id FROM characters ORDER BY id LIMIT 1")!;
        var account=(long)Sql("SELECT account_id FROM characters WHERE id=$1",character)!;
        long Res(string kind)=>(long)Sql("SELECT amount FROM resources WHERE character_id=$1 AND kind=$2",character,kind)!;
        void SetRes(string kind,long value)=>Sql("UPDATE resources SET amount=$3 WHERE character_id=$1 AND kind=$2",character,kind,value);
        long Item(int id)=>Sql("SELECT item_count FROM native_item_state WHERE character_id=$1 AND item_id=$2",character,id) as long? ?? 0;
        var root=Environment.GetEnvironmentVariable("ROK_LANDING_ROOT")!;
        var test=Environment.GetEnvironmentVariable("ROK_RETAINED_TEST_ROOT")!;
        var itemCatalog=Path.Combine(root,"data/native-hero-experience-catalog-20260927/tables.json");
        var heroCatalog=Path.Combine(root,"data/native-power-catalog-20260927/tables.json");
        var retained=VerifiedRestoredDocuments.Load(Path.Combine(test,"features/scout-exploration/20261002T094651681779Z-source/after-sql.json"));
        var ddl=Environment.GetEnvironmentVariable("ROK_TRAINING_COUNT_DDL");var expression=Environment.GetEnvironmentVariable("ROK_TRAINING_COUNT_EXPRESSION");
        var countHistory=ddl is not null && expression is not null?VerifiedNativeTrainingCountHistoryAdmission.FromCoordinatorPins(ddl,expression):null;
        var speedups=NativeBuildingSpeedups.FromConfiguration(Environment.GetEnvironmentVariable("ROK_RECOVERY_RULE_EXTENSIONS"),
            NativeItemDocumentCodec.FromRecoveredSchema(input,itemCatalog,retained),retained,itemCatalog,recovered.CityUpgrades,recovered.Input,countHistory)
            ??throw new InvalidDataException("ROK_RECOVERY_RULE_EXTENSIONS with nativeBuildingSpeedups required");
        var techniques=NativeTechniqueResearch.FromConfiguration(Environment.GetEnvironmentVariable("ROK_RECOVERY_RULE_EXTENSIONS"),recovered.Input);
        if(techniques is not null)using(var setup=new DurableTaskStore(connection))setup.Initialize(techniques);
        using var power=NativePowerStore.FromRecoveredOriginalInputs(connection,heroCatalog,feature,recovered,techniques);
        power.Initialize(new[]{(1L,1L),(2L,2L)});
        var clock=new Clock();
        using var cities=new CityUpgradeStore(connection,recovered.CityUpgrades,power.ObserveCityUpgrade,clock,speedups);
        using var construction=new ConstructionStore(connection,recovered.Construction,power.ObserveConstruction,clock);
        using(var tx=db.BeginTransaction()){speedups.Inventory.Initialize(db,tx);tx.Commit();}
        void VerifyInventory(string why){using var tx=db.BeginTransaction();speedups.Inventory.Verify(db,tx,account,character);tx.Commit();Check(true,why);}
        string Key()=>Guid.NewGuid().ToString("N");
        foreach(var kind in new[]{"food","wood","stone","gold"})SetRes(kind,50_000_000);
        SetRes("gems",10_000_000); // Explicit fixture.

        // Item fixtures: free value packs (8x 1 h general, 20x 5 min + 100x 1 min building; 10x 1 h, 2x 3 h).
        LocalShopRules.InstallForTest(new LocalFakePaymentCatalog(shop.FakePayment!,recovered.Input),pricing);
        var before36=Item(36);
        Check(cities.GrantIapPackage(account,character,2137,1000011,Key()).Success && cities.GrantIapPackage(account,character,2137,1000012,Key()).Success &&
              Item(36)==before36+18 && Item(61)>=100,"Speedup item fixtures delivered through the inventory continuation");

        // 3. City upgrade: item overflow forfeited, gem completion, cancel.
        // Barracks/Academy stay untouched for the training/research sections.
        var candidates=new List<string>();
        using(var c=new NpgsqlCommand("SELECT id FROM buildings WHERE character_id=$1 AND coalesce(state,1)=1 AND native_schema=0 AND kind NOT IN ('9','13') ORDER BY id",db))
        {c.Parameters.AddWithValue(character);using var r=c.ExecuteReader();while(r.Read())candidates.Add(r.GetString(0));}
        CityUpgradeJob BeginCity(string why)
        {
            foreach(var id in candidates)
            {
                var result=cities.Begin(account,character,id,false,false);
                if(result.Success && result.Job is {State:"upgrading"} job && !result.Replayed)return job;
            }
            throw new InvalidDataException("FAILED: no city upgrade could start: "+why);
        }
        int Level(string id)=>(int)Sql("SELECT level FROM buildings WHERE character_id=$1 AND id=$2",character,id)!;
        var cityA=BeginCity("overflow");
        Check(cityA.Duration<3_600_000,"Fixture upgrade shorter than one 1 h item");
        var used36=Item(36);
        var overflow=cities.Speedup(account,character,cityA.Building,Key(),[(36,1)]);
        Check(overflow.Success && overflow.Job!.State=="completed" && Item(36)==used36-1 && Level(cityA.Building)==cityA.ToLevel,
            "1 h item on a shorter upgrade completes it; excess forfeited (was: excess-time-compensation-unverified)");
        VerifyInventory("Inventory proof accepts the overflow completion");

        // 3a. Instant upgrade with gems (205 Seckill=true) of a building whose previous
        // level was just finished by items, then the background delivery loop of
        // ScoutFeatureSocket (client test 2026-10-07, Taverne 9->10: "Complete building
        // notification/power proof absent or changed" broke every later delivery).
        var instantProtocol=new VersionedProtocolAdapter(input);
        using(var hospitals=new Rok.HospitalUpgradeV264.HospitalUpgradeStore(connection,recovered.BaseConstruction with{AdmittedTypes=[14]},power.ObserveHospitalUpgrade,clock))
        using(var instantActor=new PostgresNativeGameStore(connection,account,character,rules:NativeBasisRules.Load(baseline)))
        {
            var cityWire=new Rok.CityUpgradeV294.CityUpgradeWire(instantProtocol,construction,hospitals,cities);
            List<VersionedProtocolAdapter.GatewayFrame> Frames(byte[] bytes)
            {
                var list=new List<VersionedProtocolAdapter.GatewayFrame>();
                for(var at=0;at<bytes.Length;)
                {
                    Check(instantProtocol.TryDecodeFrame(bytes.AsSpan(at),out var f,out var used) && f is not null && used>0,"Instant upgrade frame decodes");
                    list.Add(f!);at+=used;
                }
                return list;
            }
            CityUpgradeJob? instantJob=null;string? instantBuilding=null;var preceding=0;
            foreach(var id in candidates.Where(c=>c!="1"))
            {
                var normal=cities.Begin(account,character,id,false,false);
                if(!normal.Success || normal.Job is not {State:"upgrading"} pending || normal.Replayed)continue;
                var count=(int)Math.Max(1,(pending.Duration+3_599_999)/3_600_000);
                Check(cities.Speedup(account,character,id,Key(),[(36,count)]) is {Success:true,Job.State:"completed"},"Items finish the preceding level of the instant target");
                preceding++;
                var cursor0=cityWire.CitySnapshot(instantActor,0,true).Cursor;var gems0=Res("gems");
                var request=Frames(instantProtocol.Frame("ApiUpgradeBuildingReq",new Dictionary<string,object?>{["Id"]=id,["Seckill"]=true,["Discount"]=false})).Single();
                var reply=Frames(cityWire.Reply(request,instantActor,out _));
                if(reply[0].ApiName=="ApiCommAck")continue; // e.g. original prerequisite of the next level unmet; try the next building
                Check(reply.Select(f=>f.ApiName).SequenceEqual(new string?[]{"ApiUpgradeBuildingAck","ApiResourceNtf"}) &&
                      reply[0].Fields!["State"] is 1 && reply[0].Fields!["Level"] is int lvl && lvl==pending.ToLevel+1 && Level(id)==pending.ToLevel+1 && Res("gems")<gems0,
                    "Instant upgrade right after an item completion: ack State=Normal at the next level, gems paid");
                instantJob=cities.Delivery(account,character,0,true).Jobs.Last(j=>j.Building==id);instantBuilding=id;
                Check(instantJob.State=="completed" && CityUpgradeStore.IsInstant(instantJob) && CityUpgradeStore.BegunAt(instantJob)==instantJob.Due && instantJob.Start<instantJob.Due,
                    "Instant job: captured start lies one duration back, begun at its completion");
                VerifyInventory("Inventory proof accepts the instant job in the item completion chain");
                // Delivery loop exactly as SendConstructionTicks (snapshot after cursor, sync, advance).
                var delivery=cityWire.CitySnapshot(instantActor,cursor0);
                var sync=Frames(cityWire.CitySync(delivery));
                Check(delivery.Cursor>cursor0 && sync.Count==delivery.Jobs.Length && sync.Any(f=>f.ApiName=="ApiCompleteBuildingProgNtf" && f.Fields!["Id"] as string==id &&
                      f.Fields["Level"] is int l2 && l2==instantJob.ToLevel && f.Fields["State"] is 1),"Delivery loop sends ApiCompleteBuildingProgNtf for the instant completion");
                var after=delivery.Cursor;
                for(var tick=0;tick<3;tick++)
                {
                    var quiet=cityWire.CitySnapshot(instantActor,after);
                    Check(quiet.Cursor==after && quiet.Jobs.Length==0,"Later delivery ticks stay quiet and verify");
                }
                break;
            }
            Check(instantJob is not null && preceding>=1,"An instant upgrade after an item completion was exercised");
            using(var reopened=new CityUpgradeStore(connection,recovered.CityUpgrades,power.ObserveCityUpgrade,clock,speedups))
                Check(reopened.Delivery(account,character,0,true).Jobs.Any(j=>j.Id==instantJob!.Id && j.State=="completed"),"Reopened store (restart) delivers the instant job");
            // An immediate second instant level on the same building (both begun now).
            var second=cityWire.Reply(Frames(instantProtocol.Frame("ApiUpgradeBuildingReq",new Dictionary<string,object?>{["Id"]=instantBuilding!,["Seckill"]=true,["Discount"]=false})).Single(),instantActor,out _);
            if(Frames(second)[0].ApiName=="ApiUpgradeBuildingAck")VerifyInventory("Two consecutive instant levels keep the chain valid");
        }

        var cityB=BeginCity("gems");
        var gemsBefore=Res("gems");var now=clock.Current.ToUnixTimeMilliseconds();
        var expected=CityUpgradeStore.RemainingGems(cityB.Due-now);
        var gem=cities.LocalGemComplete(account,character,"city",cityB.Building,Key());
        Check(gem.Success && gem.Gems==expected && gemsBefore-Res("gems")==expected && Level(cityB.Building)==cityB.ToLevel &&
              (string)Sql("SELECT state FROM native_city_upgrade_v286_jobs WHERE id=$1",cityB.Id)! =="completed",
            "Gem completion of a running upgrade: price of the remaining time, level raised now");
        Check(cities.AdvanceDue()==0,"Gem-completed upgrade is not completed twice");
        Check((long)Sql("SELECT count(*) FROM native_city_upgrade_v286_power_events WHERE job_id=$1",cityB.Id)! ==1,"Power booked once for the gem completion");
        VerifyInventory("Inventory proof chain includes the gem reduction");

        var cityC=BeginCity("partial item then cancel");
        var used61=Item(61);
        var partial=cities.Speedup(account,character,cityC.Building,Key(),[(61,1)]);
        var cancelAfterItems=partial.Success && partial.Job!.State=="upgrading"
            ?cities.LocalCancelBuilding(account,character,cityC.Building,Key()):null;
        if(cancelAfterItems is not null)
            Check(!cancelAfterItems.Success && cancelAfterItems.Reason=="speedup-items-already-applied" && Item(61)==used61-1,"Cancel refused after item seconds were applied");
        if(cities.Delivery(account,character,0,true).Jobs.Any(j=>j.Id==cityC.Id && j.State=="upgrading"))
            Check(cities.LocalGemComplete(account,character,"city",cityC.Building,Key()).Success,"Gem completion after a partial item speedup");
        VerifyInventory("Inventory proof with item + gem on one job");

        var cityD=BeginCity("cancel");
        var costs=JsonDocument.Parse(cityD.Terms).RootElement.GetProperty("costs");
        var resBefore=new[]{"food","wood","stone","gold"}.ToDictionary(k=>k,Res);
        var cancelled=cities.LocalCancelBuilding(account,character,cityD.Building,Key());
        Check(cancelled.Success && cancelled.Target=="city" && Level(cityD.Building)==cityD.FromLevel &&
              (int)Sql("SELECT state FROM buildings WHERE character_id=$1 AND id=$2",character,cityD.Building)! ==1 &&
              Sql("SELECT build_end_ms FROM buildings WHERE character_id=$1 AND id=$2",character,cityD.Building) is DBNull &&
              (long)Sql("SELECT count(*) FROM native_city_upgrade_v286_jobs WHERE id=$1",cityD.Id)! ==0,"Cancelled upgrade: building back to normal, job removed");
        Check(new[]{"food","wood","stone","gold"}.All(k=>Res(k)-resBefore[k]==costs.GetProperty(k).GetInt64()*50/100),"Cancel refunds 50 % of the captured costs");
        Check((long)Sql("SELECT count(*) FROM local_speedup_v1_events WHERE character_id=$1 AND action='cancel' AND job_id=$2",character,cityD.Id)! ==1,"Cancelled job kept in the local event row");
        var again=cities.Begin(account,character,cityD.Building,false,false);
        Check(again.Success && again.Job!.ToLevel==cityD.ToLevel,"Same level can be upgraded again after cancel");
        Check(cities.LocalGemComplete(account,character,"city",cityD.Building,Key()).Success,"Re-upgrade completes");
        VerifyInventory("Inventory still valid after cancel");

        // 4. New construction: instant, items, gems, cancel.
        var types=recovered.Construction.AdmittedTypes.Where(t=>t is not (1 or 6 or 2 or 3)).ToArray();
        ConstructionResult? Place(bool instant)
        {
            foreach(var type in types)
                for(var x=-20;x<=20;x+=1)
                    for(var y=-20;y<=20;y+=1)
                    {
                        var result=construction.Begin(account,character,type,x,y,instant,false);
                        if(result.Success && !result.Replayed)return result;
                        if(result.Reason is not ("occupied-building-position" or "invalid-building-position"))break;
                    }
            return null;
        }
        var gemsInstant=Res("gems");
        var instant=Place(true);
        Check(instant is {Job:{State:"building"}} && instant.Job.Due==clock.Current.ToUnixTimeMilliseconds() &&
              instant.Job.Start+instant.Job.Duration==instant.Job.Due,"Instant new building captured with due = now");
        var row=recovered.Construction.Row(instant!.Job!.Type,1);
        Check(gemsInstant-Res("gems")==pricing.Price(2,1,row["BuildingTime"].GetInt64()),"Instant new building costs the original time price in gems");
        Check(construction.AdvanceDue()>=1 && (int)Sql("SELECT level FROM buildings WHERE character_id=$1 AND id=$2",character,instant.Job.Building)! ==1,
            "Construction simulation completes the instant building");
        var running=Place(false);
        Check(running is {Job:{State:"building"}},"Normal new construction starts");
        var job=running!.Job!;var used=Item(36);
        Check(Place(false) is null,"Single local queue still blocks a second normal construction");
        var items1=cities.LocalItemSpeedup(account,character,"construction",job.Building,Key(),[(36,1)]);
        Check(items1.Success && items1.Due && Item(36)==used-1 &&
              (long)Sql("SELECT due_ms FROM native_construction_v231_jobs WHERE id=$1",job.Id)! ==clock.Current.ToUnixTimeMilliseconds() &&
              (long)Sql("SELECT due_ms-start_ms FROM native_construction_v231_jobs WHERE id=$1",job.Id)! ==job.Duration,
            "Item speedup on a new construction: due moved, captured duration unchanged");
        Check(construction.AdvanceDue()>=1 && (int)Sql("SELECT level FROM buildings WHERE character_id=$1 AND id=$2",character,job.Building)! ==1,"Sped-up construction completes");
        VerifyInventory("Inventory proof accepts the construction item use");
        var buildingItem=Place(false)!.Job!;
        var wrong=cities.LocalItemSpeedup(account,character,"construction",buildingItem.Building,Key(),[(71,1)]);
        Check(!wrong.Success && wrong.Reason=="unadmitted-speedup-items","Training item refused for a construction");
        var gemC=cities.LocalGemComplete(account,character,"construction",buildingItem.Building,Key());
        Check(gemC.Success && construction.AdvanceDue()>=1,"Gem completion of a running construction");
        var toCancel=Place(false)!.Job!;
        var resCancel=new[]{"food","wood","stone","gold"}.ToDictionary(k=>k,Res);
        var cancelC=cities.LocalCancelBuilding(account,character,toCancel.Building,Key());
        var ccosts=JsonDocument.Parse(toCancel.Terms).RootElement.GetProperty("costs");
        Check(cancelC.Success && cancelC.Target=="construction" &&
              (long)Sql("SELECT count(*) FROM buildings WHERE character_id=$1 AND id=$2",character,toCancel.Building)! ==0 &&
              (long)Sql("SELECT count(*) FROM native_construction_v231_jobs WHERE id=$1",toCancel.Id)! ==0 &&
              new[]{"food","wood","stone","gold"}.All(k=>Res(k)-resCancel[k]==ccosts.GetProperty(k).GetInt64()*50/100),
            "Cancelled new construction removed, 50 % refunded");

        // 5. Training: items, gems (API 304) and instant start composition.
        var trainingResult="not-run: no owned completed barracks";
        var barracks=Sql("SELECT id FROM buildings WHERE character_id=$1 AND kind='9' AND state=1 AND native_schema=0 ORDER BY id LIMIT 1",character) as string;
        if(barracks is not null)
        {
            using var training=new TrainingStore(connection,recovered.Training[0],recovered.Training.Skip(1).ToArray(),NativeTrainingBuildingLimits.Load(catalogue),power.ObserveTrainingClaim,clock);
            var t1=training.Begin(account,character,barracks,1,10,false,false);
            Check(t1.Success,"Training starts: "+t1.Reason);
            var army=(long)Sql("SELECT unit_count FROM armies WHERE character_id=$1 AND unit_id=1",character)!;
            var wrongT=cities.LocalItemSpeedup(account,character,"training",barracks,Key(),[(61,1)]);
            Check(!wrongT.Success && wrongT.Reason=="unadmitted-speedup-items","Building item refused for training");
            var tItems=cities.LocalItemSpeedup(account,character,"training",barracks,Key(),[(36,1)]);
            Check(tItems.Success && tItems.Due,"1 h item finishes a 150 s training");
            Check(training.AdvanceDue()==1 && training.Claim(account,character,barracks).Success &&
                  (long)Sql("SELECT unit_count FROM armies WHERE character_id=$1 AND unit_id=1",character)! ==army+10,"Sped-up training becomes ready and is claimed");
            var t2=training.Begin(account,character,barracks,1,10,false,false);
            var g0=Res("gems");var left=t2.Job!.Due-clock.Current.ToUnixTimeMilliseconds();
            var tGems=cities.LocalGemComplete(account,character,"training",barracks,Key());
            Check(tGems.Success && g0-Res("gems")==CityUpgradeStore.RemainingGems(left) && training.AdvanceDue()==1 && training.Claim(account,character,barracks).Success,
                "Gem completion of training (API 304)");
            VerifyInventory("Inventory proof accepts the training item use");
            trainingResult="passed";
            // Integration wave2: the same items/gems on local-troops-v1 jobs (local_troop_training_jobs).
            if(LocalGameRules.Current?.Troops is {} troopSettings)
            {
                using var localTraining=new TrainingStore(connection,recovered.Training[0],recovered.Training.Skip(1).ToArray(),NativeTrainingBuildingLimits.Load(catalogue),power.ObserveTrainingClaim,clock);
                localTraining.EnableLocalTroops(LocalTroopRules.FromOriginal(recovered.Input,troopSettings),power.ObserveLocalTroops);
                var army2=(long)Sql("SELECT unit_count FROM armies WHERE character_id=$1 AND unit_id=1",character)!;
                var l1=localTraining.Begin(account,character,barracks,1,10,false,false);
                Check(l1.Success && (long)Sql("SELECT count(*) FROM local_troop_training_jobs WHERE id=$1 AND state='queued'",l1.Job!.Id)! ==1,"Local troop job starts: "+l1.Reason);
                var lItems=cities.LocalItemSpeedup(account,character,"training",barracks,Key(),[(36,1)]);
                Check(lItems.Success && lItems.Due && lItems.JobId==l1.Job!.Id &&
                      (long)Sql("SELECT count(*) FROM local_troop_training_jobs WHERE id=$1 AND due_ms=start_ms+total_ms AND due_ms<=$2",l1.Job!.Id,clock.Current.ToUnixTimeMilliseconds())! ==1,
                      "1 h item finishes a local troop job (start/due shifted, duration kept)");
                Check(localTraining.AdvanceDue()==1 && localTraining.Claim(account,character,barracks).Success &&
                      (long)Sql("SELECT unit_count FROM armies WHERE character_id=$1 AND unit_id=1",character)! ==army2+10,"Sped-up local troop job becomes ready and is claimed");
                var l2=localTraining.Begin(account,character,barracks,1,10,false,false);
                var lg0=Res("gems");var lLeft=l2.Job!.Due-clock.Current.ToUnixTimeMilliseconds();
                var lGems=cities.LocalGemComplete(account,character,"training",barracks,Key());
                Check(l2.Success && lGems.Success && lGems.JobId==l2.Job!.Id && lg0-Res("gems")==CityUpgradeStore.RemainingGems(lLeft) &&
                      localTraining.AdvanceDue()==1 && localTraining.Claim(account,character,barracks).Success,"Gem completion of a local troop job (API 304)");
                VerifyInventory("Inventory proof accepts the local troop item use");
                // core-100: promotion T1 -> T2 infantry, finished with a 1 h item, collected over the client wire (303 ApiTrainingEndReq).
                Sql("""
                    CREATE TABLE IF NOT EXISTS technique_states(character_id bigint NOT NULL REFERENCES characters(id),technique_id text NOT NULL,
                      type integer NOT NULL CHECK(type>0),native_schema bigint NOT NULL CHECK(native_schema>=0),level integer NOT NULL CHECK(level>=0),
                      state integer NOT NULL CHECK(state IN (1,2)),updated_ms bigint NOT NULL CHECK(updated_ms>=0),PRIMARY KEY(character_id,technique_id))
                    """);
                Sql("INSERT INTO technique_states VALUES($1,'206',206,0,1,1,0) ON CONFLICT DO NOTHING",character); // test clone: T2 infantry technique
                long T2()=>(long)(Sql("SELECT coalesce(sum(unit_count),0)::bigint FROM local_troop_stock WHERE character_id=$1 AND unit_id=5",character)??0L);
                var t2Before=T2();var t1Before=(long)Sql("SELECT unit_count FROM armies WHERE character_id=$1 AND unit_id=1",character)!;
                var promo=localTraining.Promote(account,character,barracks,1,5,10,false,false);
                Check(promo.Success && LocalTroopRules.FromUnit(promo.Job!)==1 &&
                      (long)Sql("SELECT unit_count FROM armies WHERE character_id=$1 AND unit_id=1",character)! ==t1Before-10,"Promotion 10 x T1 -> T2 infantry starts: "+promo.Reason);
                var pItems=cities.LocalItemSpeedup(account,character,"training",barracks,Key(),[(36,1)]);
                Check(pItems.Success && pItems.Due && pItems.JobId==promo.Job!.Id,"1 h item finishes the promotion job");
                Check(localTraining.AdvanceDue()==1,"Sped-up promotion becomes ready");
                var claimAdapter=new VersionedProtocolAdapter(input);
                var claimWire=new Rok.TrainingWireV105.NativeTrainingWire(claimAdapter,localTraining);string? claimLog=null;claimWire.Log=t=>claimLog=t;
                var endBytes=claimAdapter.Frame("ApiTrainingEndReq",new Dictionary<string,object?>{["buildingId"]=barracks});
                Check(claimAdapter.TryDecodeFrame(endBytes,out var endFrame,out _) && endFrame!.ApiId==303,"ApiTrainingEndReq is API 303");
                var claimReply=claimWire.Reply(endFrame!,(account,character),out _);
                var claimNames=new List<string?>();for(var at=0;at<claimReply.Length && claimAdapter.TryDecodeFrame(claimReply.AsSpan(at),out var cf,out var cn) && cn>0;at+=cn)claimNames.Add(cf!.ApiName);
                Check(string.Join(",",claimNames)=="ApiResourceNtf,ApiCastleDetailTroopNtf,ApiCommAck,ApiTrainingStatusNtf" && T2()==t2Before+10,
                      "303 collects the promoted units: troop list before the CommAck, T2 infantry +10 ("+string.Join(",",claimNames)+")");
                claimAdapter.TryDecodeFrame(claimReply,out _,out var firstLen);
                Check(claimAdapter.TryDecodeFrame(claimReply.AsSpan(firstLen),out var troopFrame,out _) && troopFrame!.Fields!["Units"] is System.Collections.IEnumerable troopUnits &&
                      troopUnits.Cast<IReadOnlyDictionary<string,object?>>().Any(u=>Convert.ToInt64(u["UnitId"])==5 && Convert.ToInt64(u["Count"])==T2()),
                      "Troop list of the claim reply carries the new T2 count (live update in the barracks window)");
                Check(claimLog==$"Promotion claimed: character {character}, building {barracks}, 10 x unit 1 -> unit 5","Promotion claim log line: "+claimLog);
                trainingResult="passed (v87 + local-troops-v1 + promotion claim)";
            }
        }

        // 6. Research: items and gems.
        var researchResult="not-run: nativeTechniqueResearch not configured";
        if(techniques is not null)
        {
            if(Sql("SELECT EXISTS(SELECT 1 FROM buildings WHERE character_id=$1 AND kind='13' AND state=1 AND level>=1)",character) is not true)
            {
                // Explicit fixture: one completed Academy at a free cell.
                Sql("INSERT INTO buildings(character_id,id,kind,level,x,y,state,build_end_ms,native_schema) VALUES($1,'local-speedup-test-academy','13',1,-19,-19,1,NULL,0)",character);
                researchResult="academy-fixture";
            }
            using var research=new ResearchTaskStore(connection,techniques,clock);
            using var tasks=new DurableTaskStore(connection,power.ObserveTechniqueCompletion);
            string? StartAny(){foreach(var type in techniques.Techniques!.Rows.Select(r=>r.Numbers["Type"]).Distinct().Order())
                {var id=type.ToString(System.Globalization.CultureInfo.InvariantCulture);if(research.Start(account,character,id).Success)return id;}return null;}
            var r1=StartAny();Check(r1 is not null,"A research starts");
            var rItems=cities.LocalItemSpeedup(account,character,"research",r1!,Key(),[(36,1)]);
            var node=research.Read(account,character).Single(n=>n.Id==r1);
            Check(rItems.Success && (rItems.Due || node.LeftTime<node.TotalTime) && node.TotalTime==(long)Sql("SELECT cost_ms FROM technique_researches WHERE character_id=$1 AND technique_id=$2 AND completed_ms IS NULL",character,r1)!,
                "Item speedup on research: deadline moved, captured duration unchanged");
            if(!rItems.Due)Check(cities.LocalGemComplete(account,character,"research",r1,Key()).Success,"Gem completion of the remaining research");
            Check(tasks.AdvanceDue(clock.Current.ToUnixTimeMilliseconds())>=1 && research.Read(account,character).Single(n=>n.Id==r1).Level>=1,"Durable research completes with the original finish path");
            var r2=StartAny();
            if(r2 is not null)
            {
                var g1=Res("gems");
                var rGems=cities.LocalGemComplete(account,character,"research",r2,Key());
                Check(rGems.Success && g1-Res("gems")==rGems.Gems && tasks.AdvanceDue(clock.Current.ToUnixTimeMilliseconds())>=1,"Gem completion of research (API 256)");
            }
            VerifyInventory("Inventory proof accepts the research item use");
            researchResult="passed"+(researchResult=="academy-fixture"?" (academy fixture)":"");
        }

        // 7. Tamper detection, wire frames, switch off.
        using(var tx=db.BeginTransaction())
        {
            using(var c=new NpgsqlCommand("UPDATE local_speedup_v1_events SET terms=jsonb_set(terms,'{ReductionMs}','1') WHERE character_id=$1 AND action='items'",db,tx))
            {c.Parameters.AddWithValue(character);c.ExecuteNonQuery();}
            try{speedups.Inventory.Verify(db,tx,account,character);throw new Exception("Tampered local speedup accepted");}catch(InvalidDataException){checks++;passed.Add("Tampered item event rejected");}
            tx.Rollback();
        }
        using(var tx=db.BeginTransaction())
        {
            using(var c=new NpgsqlCommand("DELETE FROM local_speedup_v1_events WHERE character_id=$1 AND action='items'",db,tx))
            {c.Parameters.AddWithValue(character);c.ExecuteNonQuery();}
            try{speedups.Inventory.Verify(db,tx,account,character);throw new Exception("Orphan local speedup accepted");}catch(InvalidDataException){checks++;passed.Add("Orphan item use rejected");}
            tx.Rollback();
        }
        var protocol=new VersionedProtocolAdapter(input);
        VersionedProtocolAdapter.GatewayFrame Request(string api,Dictionary<string,object?> fields)
        {
            var bytes=protocol.Frame(api,fields);
            Check(protocol.TryDecodeFrame(bytes,out var frame,out var used) && used==bytes.Length,"Original "+api+" request roundtrip");
            return frame!;
        }
        var parsed=LocalSpeedupWire.ParseSpeedup(Request("ApiSpeedupReq",new(){["Type"]=2,["Target"]="b",["ItemId"]=0,["ItemCnt"]=0L,
            ["Items"]=new object[]{new Dictionary<string,object?>{["ItemId"]=36,["ItemCnt"]=2L},new Dictionary<string,object?>{["ItemId"]=71,["ItemCnt"]=1L}}}));
        Check(parsed is {Type:2,Target:"b"} && parsed.Items.SequenceEqual(new[]{(36,2L),(71,1L)}),"ApiSpeedupReq one-click list parsed");
        Check(LocalSpeedupWire.GemTarget(Request("ApiSeckillBuildingReq",new(){["Id"]="x"}),out var g)=="building" && g=="x" &&
              LocalSpeedupWire.GemTarget(Request("ApiTrainingSeckillReq",new(){["buildingId"]="y"}),out _)=="training" &&
              LocalSpeedupWire.GemTarget(Request("ApiTechniqueSeckillReq",new(){["Id"]="101"}),out _)=="research","Gem request targets");
        using var actor=new PostgresNativeGameStore(connection,account,character,rules:NativeBasisRules.Load(baseline));
        var wire=new LocalSpeedupWire(protocol,cities);
        var cancelTarget=Place(false)!.Job!;
        var ack=wire.Cancel(Request("ApiCancelBuildingProgReq",new(){["Id"]=cancelTarget.Building}),actor,Key())!;
        Check(protocol.TryDecodeFrame(ack,out var ackFrame,out _) && ackFrame!.ApiName=="ApiCancelBuildingProgAck" && ackFrame.Fields!["State"] is 4,
            "Cancelled construction answers ApiCancelBuildingProgAck State=NoExist");
        var cityE=BeginCity("wire cancel");
        ack=wire.Cancel(Request("ApiCancelBuildingProgReq",new(){["Id"]=cityE.Type==1?"local-town-center":cityE.Building}),actor,Key())!;
        Check(protocol.TryDecodeFrame(ack,out ackFrame,out _) && ackFrame!.ApiName=="ApiCancelBuildingProgAck" && ackFrame.Fields!["State"] is 1 && ackFrame.Fields["Level"] is int l && l==cityE.FromLevel,
            "Cancelled upgrade answers ApiCancelBuildingProgAck State=Normal at the old level");
        LocalSpeedupPolicy.InstallForTest(null);
        var cityF=BeginCity("switch off");
        Check(cities.Speedup(account,character,cityF.Building,Key(),[(36,1)]).Reason=="excess-time-compensation-unverified","Switched off: overflow refused as before");
        Check(cities.LocalGemComplete(account,character,"city",cityF.Building,Key()).Reason=="local-seckill-not-admitted" &&
              cities.LocalCancelBuilding(account,character,cityF.Building,Key()).Reason=="local-cancel-not-admitted" &&
              construction.Begin(account,character,types[0],0,0,true,false).Reason=="unverified-construction-variant","Switched off: gems, cancel, instant build refused");
        VerifyInventory("Old local speedup history stays valid with the rule switched off");
        Console.WriteLine(JsonSerializer.Serialize(new{passed=true,checks,character,account,training=trainingResult,research=researchResult,
            nativeClientAccepted=false,cases=passed}));
    }
}
