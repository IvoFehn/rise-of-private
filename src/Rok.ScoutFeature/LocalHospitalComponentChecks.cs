using System.Text.Json;
using Npgsql;
using Rok.PowerV131;
using Rok.ProtocolInputs;
using Rok.TrainingV105;

// DB component checks and the explicit test fixture of the own rule
// local-hospital-v1 on a disposable clone (scripts/New-TestDatabase.ps1).
// Not a native client acceptance; no socket, no client.
//   --local-hospital-check   <clone.json>
//   --local-hospital-fixture <clone.json> <character> <unitId> <count> <stock|grant> [speedupItemCount]
public static class LocalHospitalComponentChecks
{
    private sealed class Clock:TimeProvider
    {public DateTimeOffset Now=DateTimeOffset.UtcNow;public override DateTimeOffset GetUtcNow()=>Now;}
    private sealed record Setup(string Connection,VerifiedNativeProtocolInput Protocol,RecoveredNativeRules Recovered,LocalHospitalRules Rules,
        NativePowerStore Power,NativeBuildingSpeedups? Items,LocalTroopRules Troops);

    public static void Run(string[] args)
    {
        var connection=Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION")??throw new InvalidDataException("Connection required");
        using(var receipt=JsonDocument.Parse(File.ReadAllBytes(args[1])))
        {
            var r=receipt.RootElement;var builder=new NpgsqlConnectionStringBuilder(connection);
            if(r.GetProperty("purpose").GetString()!="native-feature" || !r.GetProperty("cloneVerified").GetBoolean() ||
               builder.Database!=r.GetProperty("database").GetString() || r.GetProperty("parentDatabase").GetString()==builder.Database)
                throw new InvalidDataException("Matching disposable test clone required");
        }
        var setup=Create(connection,args[0]=="--local-hospital-check");
        if(args[0]=="--local-hospital-fixture")Fixture(setup,args);else Checks(setup);
    }

    private static Setup Create(string connection,bool checks)
    {
        var settings=LocalGameRules.Current?.Hospital??throw new InvalidDataException("ROK_LOCAL_GAME_RULES with an enabled hospital section required");
        if(checks)settings=settings with{TestFixture=true,Seckill=true,SpeedupItems=true}; // the checks exercise every path
        var troops=LocalGameRules.Current.Troops??throw new InvalidDataException("local-hospital-v1 requires the troops section");
        var protocol=VerifiedNativeProtocolInput.Load(Environment.GetEnvironmentVariable("ROK_PROTOCOL_SCHEMA_PATH")!,
            Environment.GetEnvironmentVariable("ROK_PROTOCOL_RECOVERY_OBSERVATION")!,Environment.GetEnvironmentVariable("ROK_RETAINED_CLIENT_ROOT")!);
        var recovered=new RecoveredNativeRules(VerifiedNativeRuleInput.Load(protocol,Environment.GetEnvironmentVariable("ROK_RETAINED_CLIENT_ROOT")!,
            Environment.GetEnvironmentVariable("ROK_CONSTRUCTION_CATALOG")!,Environment.GetEnvironmentVariable("ROK_GAME_RULES_PATH")!,
            Environment.GetEnvironmentVariable("ROK_BUILDING_RULES_PATH")!),
            Environment.GetEnvironmentVariable("ROK_ORDINARY_MILITARY_UPGRADE_RULES") is { } military?File.ReadAllBytes(military):null);
        var techniques=NativeTechniqueResearch.FromConfiguration(Environment.GetEnvironmentVariable("ROK_RECOVERY_RULE_EXTENSIONS"),recovered.Input);
        var power=NativePowerStore.FromRecoveredOriginalInputs(connection,Environment.GetEnvironmentVariable("ROK_NATIVE_HERO_CATALOG_PATH")!,
            Environment.GetEnvironmentVariable("ROK_BUILDING_RULES_PATH")!,recovered,techniques);
        power.Initialize([(1L,1L),(2L,2L)]);
        // Shared original inventory continuation, exactly as the host builds it.
        NativeBuildingSpeedups? items=null;
        if(Environment.GetEnvironmentVariable("ROK_LANDING_ROOT") is { } root && Environment.GetEnvironmentVariable("ROK_RETAINED_TEST_ROOT") is { } test)
        {
            var itemCatalog=Path.Combine(root,"data/native-hero-experience-catalog-20260927/tables.json");
            var heroCatalog=Path.Combine(root,"data/native-power-catalog-20260927/tables.json");
            var retained=VerifiedRestoredDocuments.Load(Path.Combine(test,"features/scout-exploration/20261002T094651681779Z-source/after-sql.json"));
            var codec=Rok.Inventory.NativeItemDocumentCodec.FromRecoveredSchema(protocol,itemCatalog,retained);
            var ddl=Environment.GetEnvironmentVariable("ROK_TRAINING_COUNT_DDL");var expression=Environment.GetEnvironmentVariable("ROK_TRAINING_COUNT_EXPRESSION");
            var countHistory=ddl is null || expression is null?null:VerifiedNativeTrainingCountHistoryAdmission.FromCoordinatorPins(ddl,expression);
            items=NativeBuildingSpeedups.FromConfiguration(Environment.GetEnvironmentVariable("ROK_RECOVERY_RULE_EXTENSIONS"),codec,retained,itemCatalog,recovered.CityUpgrades,recovered.Input,countHistory)
                ??throw new InvalidDataException("Configured inventory continuation required");
            var hero=Rok.Persistence.NativeHeroDocumentCodec.FromRecoveredSchema(protocol,heroCatalog,retained);
            using var progression=new Rok.Progression.NativeHeroXpTransactionStore(connection,hero,codec,itemCatalog);
            progression.AdmitRetainedReadOnlyHistory(retained);progression.Initialize();progression.AdmitRetainedItemContinuation(items.Inventory);
        }
        return new(connection,protocol,recovered,new LocalHospitalRules(recovered.Input,settings),power,items,LocalTroopRules.FromOriginal(recovered.Input,troops));
    }

    // Explicit test fixture for the coordinator's client test. Never a game result.
    private static void Fixture(Setup s,string[] args)
    {
        if(args.Length is not (6 or 7))throw new ArgumentException("--local-hospital-fixture <clone.json> <character> <unitId> <count> <stock|grant> [speedupItemCount]");
        var character=long.Parse(args[2]);var unit=int.Parse(args[3]);var count=long.Parse(args[4]);
        if(args[5] is not ("stock" or "grant"))throw new ArgumentException("source must be stock or grant");
        long account;
        using(var db=new NpgsqlConnection(s.Connection)){db.Open();using var c=new NpgsqlCommand("SELECT account_id FROM characters WHERE id=$1",db);c.Parameters.AddWithValue(character);account=(long)c.ExecuteScalar()!;}
        // The fixture writes troop tables; they must exist like on the host.
        using(var training=new TrainingStore(s.Connection,s.Recovered.Training[0],s.Recovered.Training.Skip(1).ToArray(),s.Power.ObserveTrainingClaim))
            training.EnableLocalTroops(s.Troops,s.Power.ObserveLocalTroops);
        using var store=new LocalHospitalStore(s.Connection,s.Rules,s.Items,s.Power.ObserveLocalTroops);
        var wound=store.Fixture(account,character,unit,count,args[5]=="stock");
        object? items=null;
        if(args.Length==7)items=store.GrantTestItems(account,character,long.Parse(args[6]),Guid.NewGuid().ToString("N"));
        Console.WriteLine(JsonSerializer.Serialize(new{fixturePrepared=true,purpose="explicit-local-hospital-test",earnedReward=false,nativeClientAccepted=false,
            character,wound,capacity=store.Snapshot(account,character).Capacity,testItems=items}));
    }

    private static void Checks(Setup s)
    {
        var checks=0;void Need(bool ok,string label){if(!ok)throw new InvalidDataException("FAILED: "+label);checks++;Console.WriteLine("ok "+checks+" "+label);}
        var rules=s.Rules;
        using var db=new NpgsqlConnection(s.Connection);db.Open();
        object? Sql(string sql,params object[] values){using var c=new NpgsqlCommand(sql,db);foreach(var v in values)c.Parameters.AddWithValue(v);return c.ExecuteScalar();}
        long Res(string kind)=>(long)(Sql("SELECT amount FROM resources WHERE character_id=1 AND kind=$1",kind)??0L);
        long Infantry()=>(long)Sql("SELECT coalesce(sum(unit_count),0)::bigint FROM armies WHERE character_id=1 AND unit_id=1")!;
        long Local(int unit)=>(long)(Sql("SELECT coalesce(sum(unit_count),0)::bigint FROM local_troop_stock WHERE character_id=1 AND unit_id=$1",unit)??0L);
        long Wounded(int unit)=>(long)(Sql("SELECT coalesce(sum(wounded_count),0)::bigint FROM local_wounded_units WHERE character_id=1 AND unit_id=$1",unit)??0L);
        long Events(string kind)=>(long)Sql("SELECT count(*) FROM local_hospital_events WHERE character_id=1 AND kind=$1",kind)!;
        long Item(int id)=>(long)(Sql("SELECT item_count FROM native_item_state WHERE character_id=1 AND item_id=$1",id)??0L);

        // Original data binding and client formulas.
        Need(rules.CostPerUnit(1)==new LocalHealCost(20,20,0,0) && rules.CostPerUnit(5)==new LocalHealCost(40,40,0,0) && rules.CostPerUnit(10).Stone==45,
            "Cost = ceil(0.4 x training cost) per unit (T1 20/20, T2 40/40, stone 112 -> 45)");
        Need(rules.Duration([(5,100),(1,50)],0)==(100_000L,100_000L) && rules.Duration([(1,50)],0)==(1000L,1000L) && rules.Duration([(17,10)],0.25).Ms==32_000,
            "Time = ceil(sum HealTime x n / (1+Heal_Speed)), minimum 1 s (T1 HealTime 0)");
        Need(rules.Capacity[1]==7500 && rules.Capacity[2]==8250 && rules.TotalCapacity([2,1],0)==15750 && rules.TotalCapacity([2],0.1)==9075,
            "Capacity from hospital_Training, summed over hospitals, buff floor(x(1+b)+0.5)");
        Need(rules.SpeedupItems[91]==60 && rules.SpeedupItems[100]==86400 && rules.SpeedupItems[34]==60 && !rules.SpeedupItems.ContainsKey(61) && !rules.SpeedupItems.ContainsKey(81),
            "Healing items 91-100 and universal items admitted; building/research items not");
        Need(rules.InstantGems(60,new Dictionary<string,long>())==3 && rules.InstantGems(3600,new Dictionary<string,long>())==120 &&
             rules.InstantGems(60,new Dictionary<string,long>{["food"]=1000})==28,"Instant price via autobuy_Building (60 s = 3, 1 h = 120, +1000 food = 25)");

        var clock=new Clock();
        var t1=s.Recovered.Training.Skip(1).ToArray();
        TrainingStore OpenTraining(){var t=new TrainingStore(s.Connection,s.Recovered.Training[0],t1,s.Power.ObserveTrainingClaim,clock);t.EnableLocalTroops(s.Troops,s.Power.ObserveLocalTroops);return t;}
        var training=OpenTraining();
        Need(training.Snapshot(1,1).Wounded is null,"Without the hospital view the troop snapshot is unchanged");
        LocalHospitalStore Open()=>new(s.Connection,rules,s.Items,s.Power.ObserveLocalTroops,clock);
        var store=Open();store.Dispose();store=Open(); // Install twice: additive and idempotent.
        training.HospitalView=LocalHospitalStore.View;
        var hospital=(string)Sql("SELECT id FROM buildings WHERE character_id=1 AND kind='14' AND state=1 ORDER BY id LIMIT 1")!;
        var hospitalLevel=(int)Sql("SELECT level FROM buildings WHERE character_id=1 AND id=$1",hospital)!;
        var barracks=(string)Sql("SELECT id FROM buildings WHERE character_id=1 AND kind='9' ORDER BY id LIMIT 1")!;
        var capacity=store.Snapshot(1,1).Capacity;
        Need(capacity==rules.Capacity[hospitalLevel] && capacity>0,$"Clone hospital L{hospitalLevel} capacity {capacity}");
        Sql("UPDATE resources SET amount=1000000 WHERE character_id=1 AND kind IN ('food','wood','stone','gold')");
        Need(Sql("SELECT count(*) FROM resources WHERE character_id=1 AND kind='gems'") is long g && g==1,"Gem balance row present");
        Sql("UPDATE resources SET amount=100000 WHERE character_id=1 AND kind='gems'");

        // H1: fixture, overflow, BadHurt.
        var power0=s.Power.Read(1,1).TroopPower;var inf0=Infantry();
        var f1=store.Fixture(1,1,1,50,true);
        Need(f1.Admitted==50 && Infantry()==inf0-50 && Wounded(1)==50 && s.Power.Read(1,1).TroopPower==power0-50,"Fixture 'stock' moves 50 T1 into the hospital; power drops by 50");
        try{store.Fixture(1,1,1,inf0,true);Need(false,"Fixture beyond stock must fail");}
        catch(InvalidDataException){Need(Infantry()==inf0-50 && Wounded(1)==50,"Fixture beyond the healthy stock fails without change");}
        var f2=store.Fixture(1,1,5,1000,false);
        Need(f2.Admitted==1000 && Wounded(5)==1000 && Events("fixture")==2,"Fixture 'grant' creates 1000 wounded T2 infantry and is logged");
        var wound=store.AddWounded(1,5,capacity,"component-check");
        Need(wound.Admitted==capacity-1050 && wound.Died==1050 && Wounded(5)==capacity-50 && Events("died")==1,"Overflow beyond capacity dies (logged)");
        var none=store.AddWounded(1,9,10,"component-check");
        Need(none.Admitted==0 && none.Died==10 && Wounded(9)==0,"Full hospital: all new wounded die");
        Sql("UPDATE local_wounded_units SET wounded_count=1000 WHERE character_id=1 AND unit_id=5"); // test fixture: back to 1000

        var adapter=new VersionedProtocolAdapter(s.Protocol);var trainingWire=new Rok.TrainingWireV105.NativeTrainingWire(adapter,training);
        List<VersionedProtocolAdapter.GatewayFrame> Frames(byte[] bytes)
        {
            var list=new List<VersionedProtocolAdapter.GatewayFrame>();var offset=0;
            while(offset<bytes.Length){if(!adapter.TryDecodeFrame(bytes.AsSpan(offset),out var frame,out var used))throw new InvalidDataException("Incomplete frame");list.Add(frame!);offset+=used;}
            return list;
        }
        static long N(object? value)=>Convert.ToInt64(value,System.Globalization.CultureInfo.InvariantCulture);
        static IEnumerable<IReadOnlyDictionary<string,object?>> Rows(object? list)=>list is System.Collections.IEnumerable e?e.Cast<IReadOnlyDictionary<string,object?>>():[];
        var sync=Frames(trainingWire.Sync(training.Snapshot(1,1)));
        Need(sync.Select(f=>f.ApiName).SequenceEqual(new[]{"ApiTrainingStatusNtf","ApiResourceNtf","ApiCastleDetailTroopNtf"}),"Troop sync keeps its original three frames");
        var troopUnits=Rows(sync[2].Fields!["Units"]).ToArray();
        Need(troopUnits.Any(u=>N(u["UnitId"])==1 && N(u["BadHurt"])==50 && N(u["Count"])==inf0-50) && troopUnits.Any(u=>N(u["UnitId"])==5 && N(u["Count"])==0 && N(u["BadHurt"])==1000),
            "CastleDetailTroopNtf: Unit.BadHurt = wounded; wounded-only unit listed with Count 0");

        // Request parsing on the original codec.
        var beginFrame=Frames(adapter.Frame("ApiHealingBeginReq",new Dictionary<string,object?>{["BuildingId"]=hospital,["Seckill"]=false,
            ["List"]=new object[]{new Dictionary<string,object?>{["UnitId"]=5,["Count"]=100L},new Dictionary<string,object?>{["UnitId"]=1,["Count"]=50L}}})).Single();
        Need(LocalHospitalWire.TryBegin(beginFrame.Fields!,out var parsedBuilding,out var parsedUnits,out var parsedInstant) && parsedBuilding==hospital && !parsedInstant &&
             parsedUnits.SequenceEqual(new LocalHealUnitCount[]{new(5,100),new(1,50)}),"ApiHealingBeginReq 330 parsed from the original encoding");
        var piety=Frames(adapter.Frame("ApiHealingBeginReq",new Dictionary<string,object?>{["BuildingId"]=hospital,["Seckill"]=false,["UsePiety"]=true,
            ["List"]=new object[]{new Dictionary<string,object?>{["UnitId"]=5,["Count"]=1L}}})).Single();
        Need(!LocalHospitalWire.TryBegin(piety.Fields!,out _,out _,out _),"Piety healing not admitted");
        var speedFrame=Frames(adapter.Frame("ApiSpeedupReq",new Dictionary<string,object?>{["Type"]=4,["Target"]=hospital,["ItemId"]=0,["ItemCnt"]=0L,
            ["Items"]=new object[]{new Dictionary<string,object?>{["ItemId"]=91,["ItemCnt"]=2L}}})).Single();
        Need(LocalHospitalWire.IsHealingSpeedup(speedFrame) && LocalHospitalWire.TryParseSpeedup(speedFrame.Fields!,out var speedTarget,out var speedItems) &&
             speedTarget==hospital && speedItems.SequenceEqual(new[]{(91,2L)}),"ApiSpeedupReq Type 4 parsed");

        // H2: begin, errors, replay, restart, claim.
        var food0=Res("food");
        Need(store.Begin(1,1,barracks,[new(5,1)],false) is {Success:false,Code:LocalHospitalStore.NotHealing},"Healing at a non-hospital building: GsBuildingNotHealing 427");
        Need(store.Begin(1,1,hospital,[new(5,1001)],false) is {Success:false,Code:LocalHospitalStore.ProgNoFound} && Res("food")==food0,"More than wounded: 116, no debit");
        Sql("UPDATE resources SET amount=10 WHERE character_id=1 AND kind='wood'");
        Need(store.Begin(1,1,hospital,[new(5,100)],false) is {Success:false,Code:LocalHospitalStore.ResNotEnough} && Res("food")==food0 && Wounded(5)==1000,"Insufficient resources: 110, nothing changed");
        Sql("UPDATE resources SET amount=1000000 WHERE character_id=1 AND kind='wood'");
        var begin=store.Begin(1,1,hospital,[new(5,100),new(1,50)],false);
        Need(begin is {Success:true,Job:{State:"queued",Total:100_000}} && Res("food")==food0-5000 && Res("wood")==1000000-5000 && Wounded(5)==900 && Wounded(1)==0,
            "Begin: cost 40/40 x100 + 20/20 x50, time 100 s, wounded reserved");
        var item=new Rok.TrainingWireV105.NativeTrainingWire(adapter,training);
        var ack=Frames(adapter.Frame("ApiHealingBeginAck",new Dictionary<string,object?>{["item"]=new LocalHospitalWire(adapter,store,item).Status(begin.Job!,clock.Now.ToUnixTimeMilliseconds())})).Single();
        Need(ack.Fields!["item"] is IReadOnlyDictionary<string,object?> status && status["BuildingId"] as string==hospital && N(status["TotalTime"])==100_000 && N(status["LeftTime"])==100_000 &&
             Rows(status["List"]).Count()==2,"ApiHealingBeginAck 331 encodes HealingStatus");
        Need(store.Begin(1,1,hospital,[new(1,50),new(5,100)],false) is {Success:true,Replayed:true} && Res("food")==food0-5000,"Same request replays without debit");
        Need(store.Begin(1,1,hospital,[new(5,10)],false) is {Success:false,Code:LocalHospitalStore.ProgLimit},"Second job while healing: GsProgLimit 112");
        Need(store.Claim(1,1,hospital) is {Success:false,Code:LocalHospitalStore.ProgNotOver},"Collect before due: GsProgNotOver 118");
        Need(s.Power.Read(1,1).TroopPower==power0-50,"Units in healing do not count in power");
        // Restart: new instances read the same durable job and wounded.
        store.Dispose();training.Dispose();store=Open();training=OpenTraining();training.HospitalView=LocalHospitalStore.View;
        var after=store.Snapshot(1,1);
        Need(after.Job is {State:"queued"} && after.Wounded[5]==900,"Job and wounded survive a restart");
        var wire=new LocalHospitalWire(adapter,store,new Rok.TrainingWireV105.NativeTrainingWire(adapter,training));
        Need(Frames(wire.Sync(after)).Select(f=>f.ApiName).SequenceEqual(new[]{"ApiHealingStatusNtf"}),"Running job: status list only");
        clock.Now=clock.Now.AddSeconds(100);
        Need(store.AdvanceDue()==1 && Events("ready")==1,"Due job becomes ready (durable event)");
        var ready=store.Snapshot(1,1,after.Cursor);
        var readyFrames=Frames(wire.Sync(ready));
        Need(readyFrames.Select(f=>f.ApiName).SequenceEqual(new[]{"ApiHealingStatusNtf","ApiHealingNodeNtf"}) && N(readyFrames[1].Fields!["LeftTime"])==0,"Completion pushes ApiHealingNodeNtf 337 (LeftTime 0)");
        var inf1=Infantry();
        Need(store.Claim(1,1,hospital) is {Success:true,Job:{State:"claimed"}} && Infantry()==inf1+50 && Local(5)>=100 && s.Power.Read(1,1).TroopPower==power0+200,
            "Collect 336: 50 T1 + 100 T2 back in stock, power +50 +200");
        Need(store.Claim(1,1,hospital) is {Success:false,Code:LocalHospitalStore.ProgNoFound},"Nothing left to collect");

        // Cancel with full refund.
        var food1=Res("food");var wood1=Res("wood");
        Need(store.Begin(1,1,hospital,[new(5,100)],false) is {Success:true} && Res("food")==food1-4000,"Second job started");
        Need(store.Cancel(1,1,hospital) is {Success:true} && Res("food")==food1 && Res("wood")==wood1 && Wounded(5)==900,"Cancel 335: full refund, units back to the wounded");

        // H3: instant healing with gems.
        var gems0=Res("gems");
        var instant=store.Begin(1,1,hospital,[new(5,60)],true);
        Need(instant is {Success:true,Job:{State:"claimed"},Gems:3} && Res("gems")==gems0-3 && Res("food")==food1-2400 && Wounded(5)==840,"Instant begin (Seckill=true): 60 s = 3 gems, resources paid, troops back");
        Sql("UPDATE resources SET amount=1000 WHERE character_id=1 AND kind='food'");
        var expected=rules.InstantGems(100,new Dictionary<string,long>{["food"]=3000});
        var shortfall=store.Begin(1,1,hospital,[new(5,100)],true);
        Need(shortfall is {Success:true} && shortfall.Gems==expected && Res("food")==0 && Res("gems")==gems0-3-expected,$"Instant with food shortfall: available food spent, rest + time in gems ({expected})");
        Sql("UPDATE resources SET amount=1000000 WHERE character_id=1 AND kind='food'");
        var running=store.Begin(1,1,hospital,[new(5,600)],false);
        Need(running is {Success:true,Job:{Total:600_000}},"600 s job");
        clock.Now=clock.Now.AddSeconds(240);
        var gems1=Res("gems");var price=rules.InstantGems(360,new Dictionary<string,long>());
        Sql("UPDATE resources SET amount=1 WHERE character_id=1 AND kind='gems'");
        Need(store.Seckill(1,1,hospital) is {Success:false,Code:LocalHospitalStore.ResNotEnough},"Seckill 333 without gems: 110");
        Sql("UPDATE resources SET amount=$1 WHERE character_id=1 AND kind='gems'",gems1);
        var local5=Local(5);
        Need(store.Seckill(1,1,hospital) is {Success:true,Gems:var paid} && paid==price && Res("gems")==gems1-price && Local(5)==local5+600,$"Seckill 333: remaining 360 s = {price} gems, troops back directly");

        // H3: speedup items through the shared inventory continuation.
        if(s.Items is not null)
        {
            var grant=store.GrantTestItems(1,1,5,Guid.NewGuid().ToString("N"));
            Need(grant is not null && Item(91)>=5 && Item(93)>=5,"Explicit once-only healing test items (91/92/93/96 x5)");
            Need(store.GrantTestItems(1,1,5,Guid.NewGuid().ToString("N")) is null,"Test items only once");
            Sql("UPDATE local_wounded_units SET wounded_count=1000 WHERE character_id=1 AND unit_id=5"); // test fixture
            var job=store.Begin(1,1,hospital,[new(5,200)],false).Job!;var i91=Item(91);var i93=Item(93);
            Need(store.Speedup(1,1,hospital,Guid.NewGuid().ToString("N"),[(61,1)]) is {Success:false},"Building speedup item 61 rejected for healing");
            var sp=store.Speedup(1,1,hospital,Guid.NewGuid().ToString("N"),[(91,2)]);
            Need(sp is {Success:true,Job:{State:"queued"}} && sp.Job!.Due==job.Due-120_000 && Item(91)==i91-2 && sp.ItemEventId>0,"Item 91 x2: -120 s");
            var sp2=store.Speedup(1,1,hospital,Guid.NewGuid().ToString("N"),[(93,1)]);
            Need(sp2 is {Success:true,Job:{State:"ready"}} && Item(93)==i93-1 && Events("ready")==2,"Item 93 (600 s) over remaining 80 s: ready, excess forfeited");
            Need(store.Speedup(1,1,hospital,Guid.NewGuid().ToString("N"),[(91,1)]) is {Success:false},"No speedup on a ready job");
            using(var tx=db.BeginTransaction()){s.Items.Inventory.Verify(db,tx,1,1);tx.Commit();}
            Need(true,"Inventory continuation verifies all hospital item commands");
            using(var tx=db.BeginTransaction())
            {
                using(var c=new NpgsqlCommand("INSERT INTO local_hospital_events(character_id,kind,operation_key,item_command_sha256,created_ms,payload) VALUES(1,'speedup','orphan','x',0,'{}')",db,tx))c.ExecuteNonQuery();
                try{s.Items.Inventory.Verify(db,tx,1,1);throw new InvalidOperationException("Orphan hospital ledger admitted");}
                catch(InvalidDataException e) when(e.Message=="Unlinked hospital item ledger events"){Need(true,"Orphan hospital ledger event rejected");}
                tx.Rollback();
            }
            Need(store.Claim(1,1,hospital) is {Success:true},"Collect after item completion");
        }
        else Console.WriteLine("SKIPPED speedup item checks: ROK_LANDING_ROOT/ROK_RETAINED_TEST_ROOT not set");
        var final=s.Power.Read(1,1);
        Need(final.Peak>=final.Total,"Power peak kept current");
        store.Dispose();training.Dispose();
        Console.WriteLine($"LOCAL_HOSPITAL_CHECKS={checks}");
    }
}
