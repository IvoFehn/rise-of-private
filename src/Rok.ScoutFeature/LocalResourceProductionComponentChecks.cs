using Npgsql;

// Real-database component checks for local-resource-production-v1. Writes only to
// the owned test clone named by ROK_NATIVE_POSTGRES_CONNECTION (character 1),
// never to the protected parent. No native client is involved.
public static class LocalResourceProductionComponentChecks
{
    private const string Parent="rok_dgwt_7ef75904134f4c14a5c74f689ded7ef3";
    private const long H=LocalResourceProductionRules.HourMs;
    private sealed class ManualClock(DateTimeOffset start):TimeProvider
    {
        public DateTimeOffset Now=start;
        public override DateTimeOffset GetUtcNow()=>Now;
        public void Set(long ms)=>Now=DateTimeOffset.FromUnixTimeMilliseconds(ms);
    }

    public static void Run(string cataloguePath,string schemaPath)
    {
        var connection=Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION")??throw new InvalidDataException("Test clone connection required");
        if(new NpgsqlConnectionStringBuilder(connection).Database==Parent)throw new InvalidDataException("Refusing to write the protected parent database");
        var count=0;
        void Check(bool value,string why){if(!value)throw new InvalidDataException("Production check failed: "+why);count++;Console.WriteLine("ok "+count+" "+why);}
        using var data=NpgsqlDataSource.Create(connection);
        object? Sql(string sql,params object?[] values)
        {
            using var db=data.OpenConnection();using var c=new NpgsqlCommand(sql,db);
            foreach(var v in values)c.Parameters.AddWithValue(v??DBNull.Value);return c.ExecuteScalar();
        }
        long Long(string sql,params object?[] values)=>Convert.ToInt64(Sql(sql,values));
        long Wallet(string kind)=>Long("SELECT coalesce((SELECT amount FROM resources WHERE character_id=1 AND kind=$1),0)",kind);

        // Own switch from ROK_LOCAL_GAME_RULES (config/local-game-rules.json).
        Check(LocalGameRules.Current?.ResourceProduction is {Revision:"local-resource-production-v2",ProduceWhileUpgrading:false,ApplyBuffs:true},"Config enables local-resource-production-v2 (bonuses) without upgrade production");
        Check(LocalGameRules.Load(null) is null,"Without ROK_LOCAL_GAME_RULES nothing changes");
        // Original rows.
        var rules=LocalResourceProductionRules.LoadCatalogue(cataloguePath,"local-resource-production-v1",false);
        Check(rules.Terms(2,1) is {PerHour:400,Capacity:4000,GatherMin:66,ResourceType:1,Kind:"food"},"Farm1 400/h, 4000, min66, food");
        Check(rules.Terms(3,1) is {PerHour:400,Capacity:4000,ResourceType:2,Kind:"wood"},"Sawmill1 400/h, 4000, wood");
        Check(rules.Terms(4,1) is {PerHour:300,Capacity:3000,GatherMin:50,ResourceType:3,Kind:"stone"},"Quarry1 300/h, 3000, stone");
        Check(rules.Terms(5,1) is {PerHour:200,Capacity:2000,GatherMin:33,ResourceType:4,Kind:"gold"},"Goldmine1 200/h, 2000, gold");
        Check(rules.Terms(2,2) is {PerHour:430,Capacity:4300} && rules.Terms(2,3) is {PerHour:470,Capacity:4700},"Farm2/3 430/470");
        Check(rules.Terms(2,25) is {PerHour:20800,Capacity:208000} && rules.Terms(5,25) is {PerHour:10400,Capacity:104000} && rules.MaxLevel==25,"Level25 rows");
        Check(rules.Terms(1,1) is null && rules.Terms(13,1) is null && rules.Terms(16,1) is null,"Only types 2/3/4/5 produce");

        // Pure interval rules.
        var b=new LocalResourceProductionStore.BuildingRow("x",2,2,1,null,null,null);
        var history=new[]{new LocalResourceProductionStore.JobEvent("x",true,0,1,1000,2000),new LocalResourceProductionStore.JobEvent("x",false,1,2,5000,8000)};
        var paused=LocalResourceProductionStore.Intervals(b,history,false);
        Check(paused.Count==2 && paused[0]==new LocalResourceProductionStore.Interval(2000,5000,1) && paused[1]==new LocalResourceProductionStore.Interval(8000,long.MaxValue,2),"Construction and upgrade time do not produce");
        var running=LocalResourceProductionStore.Intervals(b,history,true);
        Check(running.Count==2 && running[0]==new LocalResourceProductionStore.Interval(2000,8000,1) && running[1].From==8000,"Switch produceWhileUpgrading keeps old level until completion");
        Check(LocalResourceProductionStore.Intervals(b with{State=3,Level=0},[new("x",true,0,1,1000,null)],false).Count==0,"Pending construction never produces");
        Check(LocalResourceProductionStore.Intervals(b with{State=2},[new("x",false,1,2,5000,null)],false) is [{From:long.MinValue,To:5000,Level:1}],"Active upgrade pauses from its start");

        var t0=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var clock=new ManualClock(DateTimeOffset.FromUnixTimeMilliseconds(t0));
        const string farm="local-building-a04080a29b944cb3a33ed867dcb88803";
        const string mill="local-building-a8f49f049adb48f681cc1c271a4aebf2";
        new LocalResourceProductionStore(connection,rules,clock).Dispose();
        // Idempotent fixture reset (owned clone only): remove rows of earlier runs.
        Sql("DELETE FROM native_city_upgrade_v286_jobs WHERE character_id=1 AND rule_revision='component-test'");
        Sql("DELETE FROM native_construction_v231_jobs WHERE character_id=1 AND rule_revision='component-test'");
        Sql("DELETE FROM buildings WHERE character_id=1 AND (id LIKE 'component-%' OR id='local-farm-1')");
        Sql("UPDATE buildings SET level=1,state=1,build_end_ms=NULL WHERE character_id=1 AND id=$1",farm);
        Sql("DELETE FROM local_resource_production_v1_reaps WHERE character_id=1");
        Sql("DELETE FROM local_resource_production_v1 WHERE character_id=1");
        var store=new LocalResourceProductionStore(connection,rules,clock);
        var first=store.Snapshot(1,1);
        Check(first.Length==2 && first.Single(v=>v.Building==farm) is {Amount:4000,Producing:true,WireSpeed:400,Type:2} &&
              first.Single(v=>v.Building==mill) is {Amount:4000,Producing:true,WireSpeed:400,Type:3},"Farm/Sawmill completed days ago are full at capacity");
        Check(Long("SELECT count(*) FROM local_resource_production_v1 WHERE character_id=1")==2,"One ledger row per building");
        try{store.Snapshot(2,1);Check(false,"foreign account");}catch(UnauthorizedAccessException){Check(true,"Foreign account rejected");}

        // Exactly-once harvest.
        var food=Wallet("food");var wood=Wallet("wood");
        var reap=store.Reap(1,1,[farm,farm]);
        Check(reap.Items.Length==1 && reap.Items[0].Harvested==4000 && reap.Items[0].After.Amount==0,"Duplicate IDs harvest a building once");
        Check(Wallet("food")==food+4000 && reap.Wallet["food"]==food+4000 && Wallet("wood")==wood,"Wallet +4000 food only");
        var again=store.Reap(1,1,[farm]);
        Check(again.Items[0].Harvested==0 && Wallet("food")==food+4000,"Immediate repeat is a no-op");
        clock.Set(t0+600_000);
        Check(store.Peek(1,1,[farm,farm,"unknown"]) is [{Amount:66}],"10 min Farm1 = 66 (GatherMin)");
        Check(store.Reap(1,1,[farm]).Items[0].Harvested==66 && Wallet("food")==food+4066,"Harvest 66");
        Check(Long("SELECT numerator FROM local_resource_production_v1 WHERE character_id=1 AND building_id=$1",farm)==400*600_000-66*H,"Fraction stays in the building");

        // Concurrent harvests credit exactly once.
        clock.Set(t0+600_000+H);
        var stores=Enumerable.Range(0,8).Select(_=>new LocalResourceProductionStore(connection,rules,clock)).ToArray();
        var parallel=stores.Select(s=>Task.Run(()=>s.Reap(1,1,[farm]).Items[0].Harvested)).ToArray();
        Task.WaitAll(parallel);foreach(var s in stores)s.Dispose();
        Check(parallel.Sum(t=>t.Result)==400 && parallel.Count(t=>t.Result>0)==1 && Wallet("food")==food+4466,"Eight parallel harvests pay 400 once");
        Check(Long("SELECT coalesce(sum(amount),0) FROM local_resource_production_v1_reaps WHERE character_id=1 AND kind='food'")==4466,"Reap ledger equals wallet delta");

        // Restart and clock rollback.
        var before=Long("SELECT numerator FROM local_resource_production_v1 WHERE character_id=1 AND building_id=$1",farm);
        store=new LocalResourceProductionStore(connection,rules,clock);
        Check(store.Snapshot(1,1).Single(v=>v.Building==farm).Numerator==before,"Restart keeps stored progress");
        clock.Set(t0-H);
        Check(store.Snapshot(1,1).Single(v=>v.Building==farm).Numerator==before &&
              Long("SELECT settled_ms FROM local_resource_production_v1 WHERE character_id=1 AND building_id=$1",farm)==t0+600_000+H,"Clock rollback neither produces nor rewinds");
        clock.Set(t0+600_000+H+30*H);
        Check(store.Snapshot(1,1).Single(v=>v.Building==farm).Amount==4000,"Capacity caps after 30 h");

        // Upgrade Farm 1->2: no production while upgrading, Level2 rate afterwards.
        var u=t0+40*H;clock.Set(u);store.Reap(1,1,[farm]);
        Sql("INSERT INTO native_city_upgrade_v286_jobs(account_id,character_id,building_id,type,x,y,from_level,to_level,start_ms,due_ms,duration_ms,state,rule_revision,terms,terms_sha256) VALUES(1,1,$1,2,-4,-5,1,2,$2,$3,15000,'upgrading','component-test','{}',repeat('0',64))",farm,u,u+15000);
        Sql("UPDATE buildings SET state=2,build_end_ms=$2 WHERE character_id=1 AND id=$1",farm,u+15000);
        clock.Set(u+H/2);
        Check(store.Snapshot(1,1).Single(v=>v.Building==farm) is {Amount:0,Producing:false,WireSpeed:0,State:2},"Upgrading Farm pauses (speed 0)");
        Sql("UPDATE native_city_upgrade_v286_jobs SET state='completed',completed_ms=$2 WHERE character_id=1 AND building_id=$1 AND to_level=2",farm,u+H/2);
        Sql("UPDATE buildings SET level=2,state=1,build_end_ms=NULL WHERE character_id=1 AND id=$1",farm);
        clock.Set(u+H/2+H);
        Check(store.Snapshot(1,1).Single(v=>v.Building==farm) is {Amount:430,Producing:true,WireSpeed:430,Level:2},"Farm2 produces 430 in the hour after completion");

        // Quarry, gold mine and a second farm (pre-existing rows start at activation).
        var c=u+2*H;clock.Set(c);
        Sql("INSERT INTO buildings(character_id,id,kind,level,x,y,state,native_schema) VALUES(1,'component-quarry-1','4',1,-16,-10,1,0),(1,'component-goldmine-1','5',1,-16,-4,1,0),(1,'component-farm-2','2',3,1,-10,1,0)");
        Check(store.Snapshot(1,1).Where(v=>v.Building.StartsWith("component-")).All(v=>v.Amount==0),"New rows start empty at activation");
        clock.Set(c+H);
        var stone=Wallet("stone");var gold=Wallet("gold");food=Wallet("food");
        var multi=store.Reap(1,1,["component-quarry-1","component-goldmine-1","component-farm-2"]);
        Check(multi.Items.Select(i=>i.Harvested).SequenceEqual(new long[]{300,200,470}),"1 h: Quarry1 300 stone, Goldmine1 200 gold, Farm3 470 food");
        Check(Wallet("stone")==stone+300 && Wallet("gold")==gold+200 && Wallet("food")==food+470 && multi.Wallet["gold"]==gold+200,"Wallet stone/gold/food credited");

        // New Quarry construction: nothing before completion, then Level1 rate.
        Sql("INSERT INTO buildings(character_id,id,kind,level,x,y,state,build_end_ms,native_schema) VALUES(1,'component-quarry-2','4',0,-10,-16,3,$1,0)",c+2*H);
        Sql("INSERT INTO native_construction_v231_jobs(account_id,character_id,building_id,type,x,y,start_ms,due_ms,duration_ms,state,rule_revision,terms,terms_sha256) VALUES(1,1,'component-quarry-2',4,-10,-16,$1,$2,$3,'building','component-test','{}',repeat('0',64))",c+H,c+2*H,H);
        clock.Set(c+H+H/2);
        Check(store.Snapshot(1,1).All(v=>v.Building!="component-quarry-2") && store.Peek(1,1,["component-quarry-2"]) is [{Amount:0}],"Quarry under construction is not announced and has 0");
        Sql("UPDATE native_construction_v231_jobs SET state='completed',completed_ms=$1 WHERE character_id=1 AND building_id='component-quarry-2'",c+2*H);
        Sql("UPDATE buildings SET level=1,state=1,build_end_ms=NULL WHERE character_id=1 AND id='component-quarry-2'");
        clock.Set(c+3*H);
        Check(store.Peek(1,1,["component-quarry-2"]) is [{Amount:300,Producing:true}],"Quarry produces from its completion");

        // Legacy local-farm-1 keeps its stored progress and stays mirrored.
        var l=c+4*H;clock.Set(l);
        Sql("INSERT INTO buildings(character_id,id,kind,level,x,y,build_end_ms,production_numerator,updated_ms) VALUES(1,'local-farm-1','2',1,10,-16,$1,$2,$3)",l-H,100*H,l);
        Check(store.Peek(1,1,["local-farm-1"]) is [{Amount:100}],"Legacy farm keeps 100 food");
        clock.Set(l+H);food=Wallet("food");
        Check(store.Reap(1,1,["local-farm-1"]).Items[0].Harvested==500 && Wallet("food")==food+500,"Legacy farm +400/h harvested once");
        Check(Long("SELECT production_numerator FROM buildings WHERE character_id=1 AND id='local-farm-1'")==0 &&
              Long("SELECT updated_ms FROM buildings WHERE character_id=1 AND id='local-farm-1'")==l+H,"Legacy columns mirror the ledger");

        // Wire shapes against the original descriptor.
        var protocol=new VersionedProtocolAdapter(schemaPath);
        var wire=new LocalResourceProductionWire(protocol,store);
        clock.Set(l+2*H);
        List<VersionedProtocolAdapter.GatewayFrame> Decode(byte[] bytes)
        {
            var frames=new List<VersionedProtocolAdapter.GatewayFrame>();var at=0;
            while(at<bytes.Length){if(!protocol.TryDecodeFrame(bytes.AsSpan(at),out var f,out var n))throw new InvalidDataException("frame");frames.Add(f!);at+=n;}
            return frames;
        }
        VersionedProtocolAdapter.GatewayFrame Request(string api,object? ids)=>new(protocol.ApiId(api),api,
            ids is null?new Dictionary<string,object?>():new Dictionary<string,object?>{["Ids"]=ids});
        static long Value(object? item)=>(long)((Dictionary<string,object?>)((Dictionary<string,object?>)item!)["Res"]!)["Value"]!;
        static string Id(object? item)=>(string)((Dictionary<string,object?>)item!)["Id"]!;
        var speed=Decode(wire.Reply(Request("ApiProduceReq",null),(1,1)));
        var speedList=((IEnumerable<object?>)speed[0].Fields!["SpeedList"]!).ToArray();
        Check(speed is [{ApiName:"ApiProduceSpeedNtf"}] && speedList.Length==7 && Value(speedList.Single(i=>Id(i)==farm))==430,"126 -> 125 with all 7 producing buildings and Farm2 speed 430");
        var peek=Decode(wire.Reply(Request("ApiProducePeekReq",new List<object?>{mill,mill,farm}),(1,1)));
        Check(peek is [{ApiName:"ApiProducePeekAck"}] && ((IEnumerable<object?>)peek[0].Fields!["List"]!).Count()==2,"123 duplicate IDs -> one entry each");
        wood=Wallet("wood");var millAmount=store.Peek(1,1,[mill])[0].Amount;
        var reapFrames=Decode(wire.Reply(Request("ApiProduceReapReq",new List<object?>{mill}),(1,1)));
        Check(reapFrames is [{ApiName:"ApiProduceReapAck"},{ApiName:"ApiResourceNtf"}] && Value(((IEnumerable<object?>)reapFrames[0].Fields!["List"]!).Single())==0 &&
              Wallet("wood")==wood+millAmount && millAmount==4000,"120 -> 122 remaining 0, then 121 wallet (+4000 wood)");
        var wallet=((IEnumerable<object?>)reapFrames[1].Fields!["Res"]!).ToArray();
        Check(wallet.Length==5 && Convert.ToInt64(((Dictionary<string,object?>)wallet[1]!)["Value"])==wood+4000,"121 carries all five wallet values");
        Check(Decode(wire.Reply(Request("ApiProduceReapReq",new List<object?>{"not-mine"}),(1,1))) is [{ApiName:"ApiCommAck"}],"Unknown-only harvest -> ApiCommAck");
        // core-100: quarry and gold mine through the same wire path as the client (120 -> 122 + 121) and the reap log text.
        stone=Wallet("stone");gold=Wallet("gold");
        var quarryAmount=store.Peek(1,1,["component-quarry-1"])[0].Amount;var mineAmount=store.Peek(1,1,["component-goldmine-1"])[0].Amount;
        var rockFrames=Decode(wire.Reply(Request("ApiProduceReapReq",new List<object?>{"component-quarry-1","component-goldmine-1"}),(1,1),out var rockLog));
        var rockList=rockFrames.Count==2?((IEnumerable<object?>)rockFrames[0].Fields!["List"]!).ToArray():[];
        Check(quarryAmount==1500 && mineAmount==1000 && rockFrames is [{ApiName:"ApiProduceReapAck"},{ApiName:"ApiResourceNtf"}] &&
              rockList.Length==2 && rockList.All(i=>Value(i)==0),"120 quarry + gold mine (5 h: 1 500 stone, 1 000 gold) -> 122 remaining 0 each");
        var rockWallet=((IEnumerable<object?>)rockFrames[1].Fields!["Res"]!).Select(v=>(Dictionary<string,object?>)v!).ToDictionary(v=>Convert.ToInt32(v["Type"]),v=>Convert.ToInt64(v["Value"]));
        Check(Wallet("stone")==stone+1500 && Wallet("gold")==gold+1000 && rockWallet[3]==stone+1500 && rockWallet[4]==gold+1000,"121 wallet: stone (3) +1 500, gold (4) +1 000, stored once");
        Check(rockLog is not null && rockLog.Contains("stone (building type 4 level 1) +1500, rest 0") && rockLog.Contains("gold (building type 5 level 1) +1000, rest 0"),
            "Reap log text names kind, building type/level, amount and rest: "+rockLog);
        Check(Decode(wire.Reply(Request("ApiProduceReapReq",new List<object?>{"component-quarry-1","component-goldmine-1"}),(1,1),out _)) is [{ApiName:"ApiProduceReapAck"},_] &&
              Wallet("stone")==stone+1500 && Wallet("gold")==gold+1000,"Immediate second reap pays nothing (no double booking)");
        var info=new Dictionary<string,object?>{["Id"]=farm,["Type"]=2,["Level"]=2,["State"]=1,["Pos"]=new Dictionary<string,object?>{["X"]=-4,["Y"]=-5},["EndTime"]=0L,["CostTime"]=15000L};
        Check(Decode(wire.Prepare(protocol.Frame("ApiCompleteBuildingProgNtf",info),(1,1))) is [{ApiName:"ApiProduceSpeedNtf"},{ApiName:"ApiCompleteBuildingProgNtf"}],"125 precedes a Farm 211");
        var list=protocol.Frame("ApiBuildingListNtf",new Dictionary<string,object?>{["List"]=new object[]{info}});
        var legacy=protocol.Frame("ApiProduceSpeedNtf",new Dictionary<string,object?>{["SpeedList"]=Array.Empty<object>(),["GenList"]=Array.Empty<object>()});
        Check(Decode(wire.Prepare(list.Concat(legacy).ToArray(),(1,1))) is [{ApiName:"ApiBuildingListNtf"},{ApiName:"ApiProduceSpeedNtf"} last] &&
              ((IEnumerable<object?>)last.Fields!["SpeedList"]!).Count()==7,"List gets one current 125, legacy 125 replaced");
        var hall=new Dictionary<string,object?>(info){["Id"]="1",["Type"]=1};
        var other=protocol.Frame("ApiCompleteBuildingProgNtf",hall);
        Check(wire.Prepare(other,(1,1)).AsSpan().SequenceEqual(other),"Unrelated frames stay byte-identical");
        Console.WriteLine($"RESOURCE_PRODUCTION_COMPONENT_CHECKS_PASSED={count}");
    }
}
