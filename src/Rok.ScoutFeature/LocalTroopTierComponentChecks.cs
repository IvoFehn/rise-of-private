using System.Text.Json;
using Npgsql;
using Rok.PowerV131;
using Rok.ProtocolInputs;
using Rok.TrainingV105;

// DB component checks of local-troops-v1 for T1-T5 of all four types (siege included), promotion claim
// and promotion cancel, on a DISPOSABLE copy of a "-FixtureResearch t5" fixture clone (character 1 with
// every military technique up to T5 and Barracks/Stable/Archery Range/Siege Workshop). Real PostgreSQL,
// real stores and the original training wire. Not a native client acceptance.
public static class LocalTroopTierComponentChecks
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
        long Stock(int unit)=>unit==1?(long)Sql("SELECT coalesce(sum(unit_count),0)::bigint FROM armies WHERE character_id=1 AND unit_id=1")!:
            unit<=4?(long)Sql("SELECT coalesce(sum(unit_count),0)::bigint FROM native_training_unit_stock WHERE character_id=1 AND unit_id=$1",unit)!:
            (long)Sql("SELECT coalesce(sum(unit_count),0)::bigint FROM local_troop_stock WHERE character_id=1 AND unit_id=$1",unit)!;
        long Technique(int type)=>Sql("SELECT coalesce(max(level),0)::bigint FROM technique_states WHERE character_id=1 AND type=$1 AND native_schema=0 AND state IN (1,2)",type) is long l?l:0;

        // Original binding: Rome T1-T5 per type, siege included; T4/T5 infantry replaced by 101/102.
        var units=rules.Units.Values.OrderBy(u=>u.Type).ThenBy(u=>u.Tier).ToArray();
        Need(units.Length==20 && units.Select(u=>(u.Type,u.Tier)).Distinct().Count()==20 && rules.Units.ContainsKey(101) && rules.Units.ContainsKey(102),"20 Rome units (T4/T5 infantry 101/102)");
        Need(rules.Units[12] is {Type:4,Tier:3,Food:100,Wood:100,Stone:75,Gold:10,Seconds:60,Power:3,TechType:219} &&
             rules.Units[16] is {Type:4,Tier:4,Food:200,Wood:200,Stone:150,Gold:20,Seconds:80,Power:4,TechType:228} &&
             rules.Units[20] is {Type:4,Tier:5,Food:500,Wood:500,Stone:400,Gold:400,Seconds:120,Power:10,TechType:243},"Siege T3/T4/T5 original rows");
        Need(rules.Units[102] is {Food:800,Wood:800,Stone:0,Gold:400,Seconds:120,Power:10,TechType:240} &&
             rules.Units[18] is {Food:800,Wood:0,Stone:600,Gold:400,Seconds:120,Power:10,TechType:242} &&
             rules.Units[19] is {Food:0,Wood:800,Stone:600,Gold:400,Seconds:120,Power:10,TechType:241},"T5 infantry/cavalry/archer original rows");
        // Client TrainingHandler.GetPromoteCost: per resource max(0,to-from)*n, time max(0,to.Time-from.Time)*n.
        Need(rules.PromotionTerms(101,102,1,20) is {FoodPerUnit:500,WoodPerUnit:500,StonePerUnit:0,GoldPerUnit:380,SecondsPerUnit:40},"Promotion 101->102 = client GetPromoteCost difference");
        Need(rules.PromotionTerms(4,20,1,20) is {FoodPerUnit:440,WoodPerUnit:440,StonePerUnit:400,GoldPerUnit:400,SecondsPerUnit:105},"Promotion siege T1->T5 = difference");
        Need(units.Where(u=>u.TechType>0).All(u=>Technique(u.TechType)>=u.TechLevel),"Fixture: every T2-T5 technique completed (t5 fixture)");

        var buildings=new Dictionary<int,(string Id,int Level)>();
        for(var type=9;type<=12;type++)
        {
            using var c=new NpgsqlCommand("SELECT id,level FROM buildings WHERE character_id=1 AND kind=$1 AND state=1 AND native_schema=0 ORDER BY level DESC,id LIMIT 1",db);
            c.Parameters.AddWithValue(type.ToString(System.Globalization.CultureInfo.InvariantCulture));
            using var r=c.ExecuteReader();if(r.Read())buildings[type]=(r.GetString(0),r.GetInt32(1));
        }
        Need(buildings.Count==4,"Barracks, Stable, Archery Range and Siege Workshop present");
        Sql("UPDATE resources SET amount=100000000 WHERE character_id=1 AND kind IN ('food','wood','stone','gold')"); // explicit test balances

        var clock=new Clock();
        using var power=NativePowerStore.FromRecoveredOriginalInputs(connection,Environment.GetEnvironmentVariable("ROK_NATIVE_HERO_CATALOG_PATH")!,
            Environment.GetEnvironmentVariable("ROK_BUILDING_RULES_PATH")!,recovered,techniques);
        power.Initialize([(1L,1L),(2L,2L)]);
        var t1=recovered.Training.Skip(1).ToArray();
        var barracks2=Environment.GetEnvironmentVariable("ROK_ENABLE_BARRACKS2_T1")=="1"?NativeTrainingBuildingLimits.Load(Environment.GetEnvironmentVariable("ROK_CONSTRUCTION_CATALOG")!):null;
        var countAdmission=Environment.GetEnvironmentVariable("ROK_TRAINING_COUNT_DDL") is { } ddl?
            NativeTrainingCountMigrationAdmission.FromCoordinatorPins(ddl,Environment.GetEnvironmentVariable("ROK_TRAINING_COUNT_EXPRESSION")!):null;
        using var store=new TrainingStore(connection,recovered.Training[0],t1,barracks2,power.ObserveTrainingClaim,clock,countAdmission:countAdmission);
        store.EnableLocalTroops(rules,power.ObserveLocalTroops);
        var adapter=new VersionedProtocolAdapter(protocol);var wire=new Rok.TrainingWireV105.NativeTrainingWire(adapter,store);
        List<VersionedProtocolAdapter.GatewayFrame> Frames(byte[] bytes)
        {
            var list=new List<VersionedProtocolAdapter.GatewayFrame>();var offset=0;
            while(offset<bytes.Length){if(!adapter.TryDecodeFrame(bytes.AsSpan(offset),out var frame,out var used))throw new InvalidDataException("Incomplete frame");list.Add(frame!);offset+=used;}
            return list;
        }
        VersionedProtocolAdapter.GatewayFrame Request(string api,Dictionary<string,object?> fields)=>Frames(adapter.Frame(api,fields)).Single();
        string Names(byte[] reply)=>string.Join(",",Frames(reply).Select(f=>f.ApiName));
        static long N(object? value)=>Convert.ToInt64(value,System.Globalization.CultureInfo.InvariantCulture);
        var owner=(1L,1L);
        // Duration as the server freezes it: original seconds x count, Training_Speed of the researched techniques (ceil).
        void Duration(TrainingJob job,long baseMs,string label)
        {
            using var terms=JsonDocument.Parse(job.RuleJson);
            var buffed=terms.RootElement.TryGetProperty("localBuff",out var buff);
            Need(buffed?buff.GetProperty("baseDurationMs").GetInt64()==baseMs && buff.GetProperty("durationMs").GetInt64()==job.Total && job.Total<baseMs:job.Total==baseMs,
                label+$" duration {job.Total} ms from original {baseMs} ms"+(buffed?" with Training_Speed":""));
        }

        // 1. Training of every unit T1-T5 per building through the original wire (300 / 303), costs and power from the table.
        foreach(var unit in units)
        {
            var (building,level)=buildings[unit.BuildingType];
            var count=Math.Min(5L,rules.Capacity(unit.BuildingType,level)!.Value);
            var before=new[]{"food","wood","stone","gold"}.ToDictionary(k=>k,Res);var stock=Stock(unit.UnitId);var troopPower=power.Read(1,1).TroopPower;
            var begin=wire.Reply(Request("ApiTrainingBeginReq",new(){["BuildingId"]=building,["UnitId"]=unit.UnitId,["UnitCount"]=count,["Seckill"]=false,["Discount"]=false}),owner,out _);
            var job=store.Snapshot(1,1).Jobs.SingleOrDefault(j=>j.Building==building);
            Need(Names(begin)=="ApiTrainingBeginAck,ApiTrainingStatusNtf,ApiResourceNtf,ApiCastleDetailTroopNtf" && job is {Unit:var u} && u==unit.UnitId &&
                 Res("food")==before["food"]-unit.Food*count && Res("wood")==before["wood"]-unit.Wood*count &&
                 Res("stone")==before["stone"]-unit.Stone*count && Res("gold")==before["gold"]-unit.Gold*count,
                $"T{unit.Tier} type {unit.Type} unit {unit.UnitId}: 300 started, original cost x{count}");
            Duration(job!,unit.Seconds*count*1000,$"T{unit.Tier} unit {unit.UnitId}");
            clock.Now=clock.Now.AddMilliseconds(job!.Total+1000);store.AdvanceDue();
            var claim=wire.Reply(Request("ApiTrainingEndReq",new(){["buildingId"]=building}),owner,out _);
            Need(Names(claim)=="ApiCommAck,ApiTrainingStatusNtf,ApiResourceNtf,ApiCastleDetailTroopNtf" && Frames(claim)[0].Fields!["Code"] is 1 &&
                 Stock(unit.UnitId)==stock+count && power.Read(1,1).TroopPower==troopPower+unit.Power*count,
                $"T{unit.Tier} unit {unit.UnitId}: 303 claim adds {count} units and {unit.Power*count} power");
        }

        // 2. Promotion T1 -> T5 of every type (source units taken at start, target units at claim through 303).
        foreach(var type in new[]{1,2,3,4})
        {
            var from=units.Single(u=>u.Type==type && u.Tier==1);var to=units.Single(u=>u.Type==type && u.Tier==5);
            var (building,level)=buildings[from.BuildingType];var count=Math.Min(3L,Stock(from.UnitId));
            var terms=rules.PromotionTerms(from.UnitId,to.UnitId,level,rules.Capacity(from.BuildingType,level)!.Value)!;
            var food=Res("food");var gold=Res("gold");var sourceStock=Stock(from.UnitId);var targetStock=Stock(to.UnitId);var troopPower=power.Read(1,1).TroopPower;
            var reply=wire.Reply(Request("ApiPromoteBeginReq",new(){["BuildingId"]=building,["FromUnitId"]=from.UnitId,["ToUnitId"]=to.UnitId,
                ["UnitCount"]=count,["Seckill"]=false,["Discount"]=false}),owner,out _);
            var frames=Frames(reply);
            Need(Names(reply)=="ApiResourceNtf,ApiCastleDetailTroopNtf,ApiPromoteBeginAck,ApiTrainingStatusNtf" &&
                 frames[2].Fields!["item"] is IReadOnlyDictionary<string,object?> item && N(item["FromUnitId"])==from.UnitId && N(item["UnitId"])==to.UnitId && N(item["UnitCount"])==count,
                $"Type {type}: 310 reply troop list before ApiPromoteBeginAck (FromUnitId {from.UnitId} -> UnitId {to.UnitId}), status list after");
            var job=store.Snapshot(1,1).Jobs.Single(j=>j.Building==building);
            Need(Stock(from.UnitId)==sourceStock-count && Res("food")==food-terms.FoodPerUnit*count && Res("gold")==gold-terms.GoldPerUnit*count &&
                 power.Read(1,1).TroopPower==troopPower-from.Power*count,$"Type {type}: promotion debits the difference and removes {count} source units");
            Duration(job,(to.Seconds-from.Seconds)*count*1000,$"Type {type} promotion");
            clock.Now=clock.Now.AddMilliseconds(job.Total+1000);store.AdvanceDue();
            var claim=wire.Reply(Request("ApiTrainingEndReq",new(){["buildingId"]=building}),owner,out _);
            // core-100: troop list (1234) and resources before the CommAck (client test core100-002), one entry per unit.
            var listed=Names(claim)=="ApiResourceNtf,ApiCastleDetailTroopNtf,ApiCommAck,ApiTrainingStatusNtf" &&
                Frames(claim)[1].Fields!["Units"] is System.Collections.IEnumerable list &&
                list.Cast<IReadOnlyDictionary<string,object?>>().Any(x=>N(x["UnitId"])==to.UnitId && N(x["Count"])==targetStock+count) &&
                list.Cast<IReadOnlyDictionary<string,object?>>().GroupBy(x=>N(x["UnitId"])).All(g=>g.Count()==1);
            Need(Frames(claim)[2].Fields!["Code"] is 1 && Stock(to.UnitId)==targetStock+count && listed &&
                 power.Read(1,1).TroopPower==troopPower-from.Power*count+to.Power*count,
                $"Type {type}: promotion collected with 303 (T5 +{count}, power +{(to.Power-from.Power)*count}, troop list 1234 before the CommAck)");
            Need(wire.Reply(Request("ApiTrainingEndReq",new(){["buildingId"]=building}),owner,out _) is var again && Frames(again).Single(f=>f.ApiName=="ApiCommAck").Fields!["Code"] is 1 && Stock(to.UnitId)==targetStock+count,
                $"Type {type}: repeated collect replays without a second delivery");
        }

        // 3. Promotion cancel (306): half of every paid resource back (rounded down), all source units back, queue removed.
        {
            var from=units.Single(u=>u.Type==2 && u.Tier==2);var to=units.Single(u=>u.Type==2 && u.Tier==4);
            var (building,level)=buildings[from.BuildingType];var count=Math.Min(4L,Stock(from.UnitId));
            var terms=rules.PromotionTerms(from.UnitId,to.UnitId,level,rules.Capacity(from.BuildingType,level)!.Value)!;
            var before=new[]{"food","wood","stone","gold"}.ToDictionary(k=>k,Res);var sourceStock=Stock(from.UnitId);var troopPower=power.Read(1,1).TroopPower;
            wire.Reply(Request("ApiPromoteBeginReq",new(){["BuildingId"]=building,["FromUnitId"]=from.UnitId,["ToUnitId"]=to.UnitId,
                ["UnitCount"]=count,["Seckill"]=false,["Discount"]=false}),owner,out _);
            clock.Now=clock.Now.AddSeconds(1);
            var cancel=wire.Reply(Request("ApiTrainingCancelReq",new(){["buildingId"]=building}),owner,out _);
            var frames=Frames(cancel);
            long Paid(long perUnit)=>perUnit*count;
            Need(Names(cancel)=="ApiCommAck,ApiTrainingStatusNtf,ApiResourceNtf,ApiCastleDetailTroopNtf" && frames[0].Fields!["Code"] is 1 &&
                 // An empty repeated List decodes as an absent field (proto default): no queue left at all.
                 (frames[1].Fields!.GetValueOrDefault("List") is not System.Collections.IEnumerable statuses || !statuses.Cast<IReadOnlyDictionary<string,object?>>().Any(s=>s["BuildingId"] as string==building)),
                "306 cancel: CommAck 1, status list without the building, balances and troop list");
            Need(Res("food")==before["food"]-Paid(terms.FoodPerUnit)+Paid(terms.FoodPerUnit)/2 && Res("stone")==before["stone"]-Paid(terms.StonePerUnit)+Paid(terms.StonePerUnit)/2 &&
                 Res("gold")==before["gold"]-Paid(terms.GoldPerUnit)+Paid(terms.GoldPerUnit)/2 && Stock(from.UnitId)==sourceStock && power.Read(1,1).TroopPower==troopPower,
                $"Promotion cancel T2->T4 cavalry: 50 % of {Paid(terms.FoodPerUnit)} food/{Paid(terms.StonePerUnit)} stone/{Paid(terms.GoldPerUnit)} gold back, {count} source units back, power unchanged");
            var after=wire.Reply(Request("ApiTrainingCancelReq",new(){["buildingId"]=building}),owner,out _);
            Need(Frames(after)[0].Fields!["Code"] is not 1 && Stock(from.UnitId)==sourceStock,"Second cancel refused without a second refund");
        }

        // 4. Refusals: wrong building, downgrade, cross type, too many source units.
        {
            var (barracks,_)=buildings[9];var (siege,siegeLevel)=buildings[12];
            Need(Frames(wire.Reply(Request("ApiTrainingBeginReq",new(){["BuildingId"]=barracks,["UnitId"]=20,["UnitCount"]=1L,["Seckill"]=false,["Discount"]=false}),owner,out _))[0].Fields!["Code"] is 8,
                "Siege unit at the barracks refused (8)");
            Need(Frames(wire.Reply(Request("ApiPromoteBeginReq",new(){["BuildingId"]=siege,["FromUnitId"]=20,["ToUnitId"]=4,["UnitCount"]=1L,["Seckill"]=false,["Discount"]=false}),owner,out _))[0].Fields!["Code"] is 8,
                "Downgrade T5 -> T1 refused (8)");
            Need(Frames(wire.Reply(Request("ApiPromoteBeginReq",new(){["BuildingId"]=siege,["FromUnitId"]=4,["ToUnitId"]=19,["UnitCount"]=1L,["Seckill"]=false,["Discount"]=false}),owner,out _))[0].Fields!["Code"] is 8,
                "Cross-type promotion refused (8)");
            var many=Math.Min(rules.Capacity(12,siegeLevel)!.Value,Stock(4)+1);
            var refused=Frames(wire.Reply(Request("ApiPromoteBeginReq",new(){["BuildingId"]=siege,["FromUnitId"]=4,["ToUnitId"]=8,["UnitCount"]=many,["Seckill"]=false,["Discount"]=false}),owner,out _));
            Need(refused[0].Fields!["Code"] is 169 or 145 && store.Snapshot(1,1).Jobs.All(j=>j.Building!=siege),"Promotion above the source stock refused (169) without a job");
        }
        Console.WriteLine($"LOCAL_TROOP_TIER_CHECKS={checks}");
    }
}
