using System.Text.Json;
using Npgsql;
using Rok.PowerV131;
using Rok.ProtocolInputs;
using Rok.TrainingV105;

// DB component checks of the own rule local-troops-v1 on a disposable clone
// (scripts/New-TestDatabase.ps1). Not a native client acceptance.
public static class LocalTroopComponentChecks
{
    private sealed class Clock:TimeProvider
    {public DateTimeOffset Now=DateTimeOffset.UtcNow;public override DateTimeOffset GetUtcNow()=>Now;}

    public static void Run(string receiptPath)
    {
        var connection=Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION")??throw new InvalidDataException("Connection required");
        using(var receipt=JsonDocument.Parse(File.ReadAllBytes(receiptPath)))
        {
            var r=receipt.RootElement;var builder=new NpgsqlConnectionStringBuilder(connection);
            if(r.GetProperty("purpose").GetString()!="native-feature" || !r.GetProperty("cloneVerified").GetBoolean() ||
               builder.Database!=r.GetProperty("database").GetString() || r.GetProperty("parentDatabase").GetString()==builder.Database)
                throw new InvalidDataException("Matching disposable test clone required");
        }
        var settings=LocalGameRules.Current?.Troops??throw new InvalidDataException("ROK_LOCAL_GAME_RULES with troops required");
        var protocol=VerifiedNativeProtocolInput.Load(Environment.GetEnvironmentVariable("ROK_PROTOCOL_SCHEMA_PATH")!,
            Environment.GetEnvironmentVariable("ROK_PROTOCOL_RECOVERY_OBSERVATION")!,Environment.GetEnvironmentVariable("ROK_RETAINED_CLIENT_ROOT")!);
        var recovered=new RecoveredNativeRules(VerifiedNativeRuleInput.Load(protocol,Environment.GetEnvironmentVariable("ROK_RETAINED_CLIENT_ROOT")!,
            Environment.GetEnvironmentVariable("ROK_CONSTRUCTION_CATALOG")!,Environment.GetEnvironmentVariable("ROK_GAME_RULES_PATH")!,
            Environment.GetEnvironmentVariable("ROK_BUILDING_RULES_PATH")!),
            Environment.GetEnvironmentVariable("ROK_ORDINARY_MILITARY_UPGRADE_RULES") is { } military?File.ReadAllBytes(military):null);
        var techniques=NativeTechniqueResearch.FromConfiguration(Environment.GetEnvironmentVariable("ROK_RECOVERY_RULE_EXTENSIONS"),recovered.Input);
        var rules=LocalTroopRules.FromOriginal(recovered.Input,settings);

        var checks=0;void Need(bool ok,string label){if(!ok)throw new InvalidDataException("FAILED: "+label);checks++;Console.WriteLine("ok "+label);}
        using var db=new NpgsqlConnection(connection);db.Open();
        object? Sql(string sql,params object[] values)
        {using var c=new NpgsqlCommand(sql,db);foreach(var v in values)c.Parameters.AddWithValue(v);return c.ExecuteScalar();}
        long Res(string kind)=>(long)Sql("SELECT amount FROM resources WHERE character_id=1 AND kind=$1",kind)!;
        long Infantry()=>(long)Sql("SELECT coalesce(sum(unit_count),0)::bigint FROM armies WHERE character_id=1 AND unit_id=1")!;
        long Local(int unit)=>(long)(Sql("SELECT coalesce(sum(unit_count),0)::bigint FROM local_troop_stock WHERE character_id=1 AND unit_id=$1",unit)??0L);

        // Original data binding.
        Need(rules.Units.Count==20 && rules.Units.ContainsKey(101) && rules.Units.ContainsKey(102) && !rules.Units.ContainsKey(13) && !rules.Units.ContainsKey(17),
            "Rome: 20 units, T4/T5 infantry replaced by 101/102");
        Need(rules.Units[5] is {Food:100,Wood:100,Stone:0,Gold:0,Seconds:30,Power:2,TechType:206,TechLevel:1},"T2 infantry original row");
        Need(rules.Units[7] is {Food:0,Wood:100,Stone:75,Gold:0,Seconds:30,Power:2,TechType:207},"T2 archer original row");
        Need(rules.Units[20] is {Food:500,Wood:500,Stone:400,Gold:400,Seconds:120,Power:10,TechType:243},"T5 siege original row");
        Need(rules.Capacity(9,2)==50 && rules.Capacity(11,25)==2000 && rules.Capacity(12,1)==20 && rules.Capacity(9,26) is null,"trainingbuilding capacities");
        Need(rules.PromotionTerms(1,5,2,50) is {FoodPerUnit:50,WoodPerUnit:50,StonePerUnit:0,GoldPerUnit:0,SecondsPerUnit:15},"Promotion T1->T2 infantry = difference");
        Need(rules.PromotionTerms(5,1,2,50) is null && rules.PromotionTerms(1,7,2,50) is null,"No downgrade or cross-type promotion");

        var barracks=(string)Sql("SELECT id FROM buildings WHERE character_id=1 AND kind='9' AND state=1 ORDER BY id LIMIT 1")!;
        var archery=(string)Sql("SELECT id FROM buildings WHERE character_id=1 AND kind='11' AND state=1 ORDER BY id LIMIT 1")!;
        var barracksLevel=(int)Sql("SELECT level FROM buildings WHERE character_id=1 AND id=$1",barracks)!;var archeryLevel=(int)Sql("SELECT level FROM buildings WHERE character_id=1 AND id=$1",archery)!;
        Console.WriteLine($"barracks {barracks} L{barracksLevel}, archery {archery} L{archeryLevel}, infantry {Infantry()}");
        // Explicit disposable test balances (gold is not set by New-TestDatabase).
        Sql("UPDATE resources SET amount=1000000 WHERE character_id=1 AND kind IN ('food','wood','stone','gold')");

        var clock=new Clock();
        using var power=NativePowerStore.FromRecoveredOriginalInputs(connection,Environment.GetEnvironmentVariable("ROK_NATIVE_HERO_CATALOG_PATH")!,
            Environment.GetEnvironmentVariable("ROK_BUILDING_RULES_PATH")!,recovered,techniques);
        power.Initialize([(1L,1L),(2L,2L)]);
        var t1=recovered.Training.Skip(1).ToArray();
        // Same optional switches as the server (test-envs/local-game.json).
        var barracks2=Environment.GetEnvironmentVariable("ROK_ENABLE_BARRACKS2_T1")=="1"?NativeTrainingBuildingLimits.Load(Environment.GetEnvironmentVariable("ROK_CONSTRUCTION_CATALOG")!):null;
        var countAdmission=Environment.GetEnvironmentVariable("ROK_TRAINING_COUNT_DDL") is { } ddl?
            NativeTrainingCountMigrationAdmission.FromCoordinatorPins(ddl,Environment.GetEnvironmentVariable("ROK_TRAINING_COUNT_EXPRESSION")!):null;
        TrainingStore Open(){var s=new TrainingStore(connection,recovered.Training[0],t1,barracks2,power.ObserveTrainingClaim,clock,countAdmission:countAdmission);s.EnableLocalTroops(rules,power.ObserveLocalTroops);return s;}

        // Backward compatibility: an older v87 job written before the switch.
        var oldStart=clock.Now.ToUnixTimeMilliseconds();
        using(var plain=new TrainingStore(connection,recovered.Training[0],t1,power.ObserveTrainingClaim,clock)){}
        var oldRule=recovered.Training[0];
        var oldJob=(long)Sql("INSERT INTO native_training_v87_jobs(account_id,character_id,building_id,unit_id,unit_count,start_ms,due_ms,total_ms,state,rule_revision,rule_json) VALUES(1,1,$1,1,20,$2,$3,300000,'queued',$4,$5::jsonb) RETURNING id",
            barracks,oldStart,oldStart+300000,oldRule.Revision,JsonSerializer.Serialize(oldRule))!;
        Sql("INSERT INTO native_training_v87_outbox(job_id,account_id,character_id,kind,created_ms,payload) VALUES($1,1,1,'begin',$2,'{}'::jsonb)",oldJob,oldStart);

        var store=Open();
        if(Environment.GetEnvironmentVariable("ROK_ENABLE_T1_TRAINING_CANCEL")=="1")
        {
            // The original v87 cancellation still authenticates its unchanged schema.
            var policy=NativeTrainingCancellationPolicy.LoadOriginal(Environment.GetEnvironmentVariable("ROK_TRAINING_CANCEL_LUA_ARCHIVE")!,
                Environment.GetEnvironmentVariable("ROK_TRAINING_CANCEL_COMMON_ARCHIVE")!,Environment.GetEnvironmentVariable("ROK_PROTOCOL_SCHEMA_PATH")!);
            using var original=new NativeTrainingCancellationStore(connection,policy,clock,countAdmission:countAdmission);
            Need(true,"Original v87 cancellation schema verification passes after local install");
        }
        var basePower=power.Read(1,1).TroopPower;
        var snap=store.Snapshot(1,1);
        Need(snap.Jobs.Any(j=>j.Id==oldJob) && snap.Stone==1000000 && snap.Gold==1000000,"Snapshot keeps old v87 job and reports stone/gold");
        Need(store.Begin(1,1,barracks,5,10,false,false) is {Success:false,Reason:"building-busy"},"Old job blocks barracks with frozen replay path");
        var foodBefore=Res("food");
        Need(store.Begin(1,1,archery,7,10,false,false) is {Success:false,Reason:"technique-required"} && Res("food")==foodBefore,"T2 archer needs technique 207 and debits nothing");
        // Test fixture: research table + completed T2 techniques (normally via feature/research).
        Sql("""
            CREATE TABLE IF NOT EXISTS technique_states(character_id bigint NOT NULL REFERENCES characters(id),technique_id text NOT NULL,
              type integer NOT NULL CHECK(type>0),native_schema bigint NOT NULL CHECK(native_schema>=0),level integer NOT NULL CHECK(level>=0),
              state integer NOT NULL CHECK(state IN (1,2)),updated_ms bigint NOT NULL CHECK(updated_ms>=0),PRIMARY KEY(character_id,technique_id))
            """);
        foreach(var type in new[]{206,207})
            Sql("INSERT INTO technique_states VALUES(1,$1,$2,0,1,1,0) ON CONFLICT DO NOTHING",type.ToString(),type);
        var archeryCap=rules.Capacity(11,archeryLevel)!.Value;
        Need(store.Begin(1,1,archery,7,archeryCap+1,false,false) is {Success:false,Reason:"training-count-limit"},"Count above trainingbuilding limit rejected");
        Need(store.Begin(1,1,archery,3,10,false,false) is {Success:true},"T1 archer at archery");
        Need(store.CancelLocal(1,1,archery) is {Success:true,Reason:"cancelled"} && Res("wood")==1000000-600+300,"Cancel T1 archer refunds half wood");
        var w0=Res("wood");var s0=Res("stone");var f0=Res("food");
        var t2=store.Begin(1,1,archery,7,archeryCap,false,false);
        Need(t2 is {Success:true,Job:{Unit:7}} && t2.Job.Total==30_000L*archeryCap && Res("wood")==w0-100*archeryCap && Res("stone")==s0-75*archeryCap && Res("food")==f0,
            "T2 archer: original cost wood 100/stone 75, 30 s per unit");
        Need(store.Begin(1,1,archery,7,archeryCap,false,false) is {Success:true,Replayed:true} && Res("wood")==w0-100*archeryCap,"Same request replays without debit");
        Need(store.Begin(1,1,archery,7,1,false,false) is {Success:false,Reason:"building-busy"},"Different request on busy archery rejected");
        Need(store.Claim(1,1,archery) is {Success:false,Reason:"training-not-ready"},"Claim before due rejected");

        // Restart: a new store instance reads the same durable jobs.
        store.Dispose();store=Open();
        Need(store.Snapshot(1,1).Jobs.Count(j=>j.Building==archery && j.Unit==7)==1,"Local job survives restart");

        clock.Now=clock.Now.AddSeconds(30*archeryCap+1);
        Need(store.AdvanceDue()==2,"Old and local jobs become ready");
        var inf0=Infantry();
        Need(store.Claim(1,1,barracks) is {Success:true,Reason:"claimed"} && Infantry()==inf0+20,"Old v87 job claims through the original path");
        Need(store.Claim(1,1,archery) is {Success:true} && Local(7)==archeryCap,"T2 archers stored in local_troop_stock");
        Need(store.Claim(1,1,archery) is {Success:true,Replayed:true},"Claim replay");
        var afterTrain=power.Read(1,1);
        Need(afterTrain.TroopPower==basePower+20+2L*archeryCap,"Troop power = original Power per unit (T1 1, T2 2)");
        Need(afterTrain.Peak>=afterTrain.Total,"Peak kept current");

        // Promotion T1 -> T2 infantry at the barracks.
        var barracksCap=rules.Capacity(9,barracksLevel)!.Value;var promote=Math.Min(20,barracksCap);
        var f1=Res("food");var inf1=Infantry();
        var p=store.Promote(1,1,barracks,1,5,promote,false,false);
        Need(p is {Success:true,Job:{Unit:5}} && LocalTroopRules.FromUnit(p.Job!)==1 && p.Job!.Total==15_000L*promote && Res("food")==f1-50*promote && Infantry()==inf1-promote,
            "Promotion debits difference and removes source units");
        Need(power.Read(1,1).TroopPower==afterTrain.TroopPower-promote,"Promoted units leave power until claimed");
        // Original protocol encoding of the replies the client receives.
        var adapter=new VersionedProtocolAdapter(protocol);var wire=new Rok.TrainingWireV105.NativeTrainingWire(adapter,store);
        List<VersionedProtocolAdapter.GatewayFrame> Frames(byte[] bytes)
        {
            var list=new List<VersionedProtocolAdapter.GatewayFrame>();var offset=0;
            while(offset<bytes.Length){if(!adapter.TryDecodeFrame(bytes.AsSpan(offset),out var frame,out var used))throw new InvalidDataException("Incomplete frame");list.Add(frame!);offset+=used;}
            return list;
        }
        static long N(object? value)=>Convert.ToInt64(value,System.Globalization.CultureInfo.InvariantCulture);
        var ack=Frames(adapter.Frame("ApiPromoteBeginAck",new Dictionary<string,object?>{["item"]=wire.Status(p.Job!)})).Single();
        Need(ack.ApiName=="ApiPromoteBeginAck" && ack.Fields!["item"] is IReadOnlyDictionary<string,object?> item &&
             N(item["FromUnitId"])==1 && N(item["UnitId"])==5 && N(item["UnitCount"])==promote,"ApiPromoteBeginAck carries FromUnitId 1 -> UnitId 5");
        // Client TrainingHandler.PromoteBeginReq fields (BuildingId, FromUnitId, ToUnitId, UnitCount, Seckill, Discount).
        var promoteRequest=Frames(adapter.Frame("ApiPromoteBeginReq",new Dictionary<string,object?>{["BuildingId"]=barracks,["FromUnitId"]=1,["ToUnitId"]=5,
            ["UnitCount"]=10L,["Seckill"]=false,["Discount"]=false})).Single();
        Need(wire.Handles(310) && promoteRequest.ApiId==310 && promoteRequest.PayloadFullyKnown && promoteRequest.Fields is { } pf && pf["BuildingId"] is string &&
             pf["FromUnitId"] is int && pf["ToUnitId"] is int && pf["UnitCount"] is long && pf["Seckill"] is bool && pf["Discount"] is bool,
            "Original PromoteBeginReq (310) decodes to the field types the training wire admits");
        var sync=Frames(wire.Sync(store.Snapshot(1,1)));
        Need(sync.Select(f=>f.ApiName).SequenceEqual(new[]{"ApiTrainingStatusNtf","ApiResourceNtf","ApiCastleDetailTroopNtf"}),"Sync frames in original order");
        Need(sync[1].Fields!["Res"] is System.Collections.IEnumerable res && res.Cast<IReadOnlyDictionary<string,object?>>().Select(r=>N(r["Type"])).SequenceEqual(new[]{1L,2L,3L,4L}),
            "ResourceNtf reports food, wood, stone and gold");
        Need(sync[2].Fields!["Units"] is System.Collections.IEnumerable troops && troops.Cast<IReadOnlyDictionary<string,object?>>().Any(u=>N(u["UnitId"])==7 && N(u["Count"])==archeryCap),
            "CastleDetailTroopNtf lists T2 archers");
        Need(store.Promote(1,1,archery,3,7,100000,false,false) is {Success:false},"Promotion above capacity rejected");
        clock.Now=clock.Now.AddSeconds(15*promote+1);store.AdvanceDue();
        Need(store.Claim(1,1,barracks) is {Success:true} && Local(5)==promote,"Promoted T2 infantry claimed");
        Need(power.Read(1,1).TroopPower==afterTrain.TroopPower+promote,"Promotion adds the power difference");

        // Promotion cancel returns source units; insufficient source units roll back.
        var inf2=Infantry();var f2=Res("food");
        Need(store.Promote(1,1,barracks,1,5,10,false,false) is {Success:true} && store.CancelLocal(1,1,barracks) is {Success:true} &&
             Infantry()==inf2 && Res("food")==f2-500+250,"Promotion cancel: units back, half cost back");
        Sql("UPDATE native_training_unit_stock SET unit_count=2 WHERE character_id=1 AND unit_id=3"); // test fixture: few T1 archers
        var w3=Res("wood");
        Need(store.Promote(1,1,archery,3,7,3,false,false) is {Success:false,Reason:"insufficient-units"} && Res("wood")==w3,
            "Promotion without enough source units rolls back");
        Need(store.Begin(1,1,archery,11,1,false,false) is {Success:false,Reason:"technique-required"},"T3 archer still needs technique 217");
        Need(store.Begin(1,1,archery,13,1,false,false) is {Success:false} && store.Begin(1,1,archery,103,1,false,false) is {Success:false},"Other-civilization and replaced units rejected");
        Need(store.Begin(1,1,barracks,7,1,false,false) is {Success:false,Reason:"owned-training-building-required"},"Archer not trainable at barracks");
        Need(store.CancelLocal(1,1,barracks) is null,"No local job: cancellation falls back to original path");
        var final=store.Snapshot(1,1);
        Need(final.UnitStocks.Any(u=>u.Unit==5 && u.Count==promote) && final.UnitStocks.Any(u=>u.Unit==7 && u.Count==archeryCap),"Troop list contains T2 units");
        store.Dispose();
        Console.WriteLine($"LOCAL_TROOPS_CHECKS={checks}");
    }
}
