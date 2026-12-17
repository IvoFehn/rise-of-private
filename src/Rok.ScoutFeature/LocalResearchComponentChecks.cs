using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Npgsql;
using Rok.CityUpgradeV286;
using Rok.ConstructionV231;
using Rok.Persistence;
using Rok.PowerV131;
using Rok.ProtocolInputs;
using Rok.TrainingV105;

// Component checks for the own rule local-research-v1 on an isolated, verified
// native-feature test clone. Writes only to that clone; technique levels marked
// "fixture" are inserted directly to reach bonuses that would otherwise need
// a long research chain. Not a native client acceptance.
public static class LocalResearchComponentChecks
{
    private sealed class Clock:TimeProvider
    {public DateTimeOffset Now=DateTimeOffset.UtcNow;public override DateTimeOffset GetUtcNow()=>Now;}

    public static void Run(string[] args)
    {
        if(args.Length!=3)throw new ArgumentException("--local-research-check <clone-receipt.json> <new-work-directory>");
        using(var receipt=JsonDocument.Parse(File.ReadAllBytes(args[1])))
        {
            var state=receipt.RootElement;
            var connectionDb=new NpgsqlConnectionStringBuilder(Env("ROK_NATIVE_POSTGRES_CONNECTION")).Database;
            if(state.GetProperty("purpose").GetString()!="native-feature" || !state.GetProperty("cloneVerified").GetBoolean() ||
               state.GetProperty("parentDatabase").GetString()==state.GetProperty("database").GetString() ||
               state.GetProperty("database").GetString()!=connectionDb)
                throw new InvalidDataException("Verified isolated native-feature clone matching the connection required");
        }
        var work=Path.GetFullPath(args[2]);
        if(Directory.Exists(work))throw new InvalidDataException("New work directory required");
        Directory.CreateDirectory(work);
        var connection=Env("ROK_NATIVE_POSTGRES_CONNECTION");
        var clientRoot=Env("ROK_RETAINED_CLIENT_ROOT");
        var input=VerifiedNativeProtocolInput.Load(Env("ROK_PROTOCOL_SCHEMA_PATH"),Env("ROK_PROTOCOL_RECOVERY_OBSERVATION"),clientRoot);
        var ruleInput=VerifiedNativeRuleInput.Load(input,clientRoot,Env("ROK_CONSTRUCTION_CATALOG"),Env("ROK_GAME_RULES_PATH"),Env("ROK_BUILDING_RULES_PATH"));
        var recovered=new RecoveredNativeRules(ruleInput);
        var extension=Env("ROK_RECOVERY_RULE_EXTENSIONS");
        var checks=0;var log=new List<string>();
        void Need(bool ok,string label){if(!ok)throw new InvalidDataException("FAILED: "+label);checks++;log.Add(label);}
        void Reject(Action action,string label)
        {
            try{action();}
            catch(Exception e) when(e is InvalidDataException or UnauthorizedAccessException or InvalidOperationException or KeyNotFoundException or ArgumentException)
            {checks++;log.Add(label);return;}
            throw new InvalidDataException("FAILED (accepted): "+label);
        }

        // ---- Rules and configuration (no database) ----
        var local=LocalGameRules.Current??throw new InvalidDataException("ROK_LOCAL_GAME_RULES required");
        Need(local.Research is {Revision:"local-research-v1",MaxActive:1,ApplyBuffs:true},"Local research section loaded from config/local-game-rules.json");
        foreach(var bad in new[]{"""{"enabled":true,"revision":"local-research-v1","maxActive":2,"applyBuffs":true}""",
                                 """{"enabled":true,"revision":"research-v1","maxActive":1,"applyBuffs":true}"""})
        {
            using var doc=JsonDocument.Parse("{\"research\":"+bad+"}");var root=doc.RootElement;
            Reject(()=>LocalResearchRules.Load(root),"Invalid local research section rejected: "+bad);
        }
        using(var off=JsonDocument.Parse("""{"research":{"enabled":false}}"""))Need(LocalResearchRules.Load(off.RootElement) is null,"Disabled research section yields no local rule");
        var rules=NativeTechniqueResearch.FromConfiguration(extension,ruleInput)??throw new InvalidDataException("Local research rules absent");
        var techniques=rules.Techniques!;
        Need(rules.Revision.StartsWith("local-research-v1:",StringComparison.Ordinal) && rules.Revision.Length<=100,"Local revision "+rules.Revision);
        Need(techniques.Rows.Length==410 && techniques.Rows.Select(r=>r.Type).Distinct().Count()==71,"All 410 rows / 71 technique types");
        Need(techniques.Rows.Count(r=>r.Numbers["Class"]==1)==193 && techniques.Rows.Count(r=>r.Numbers["Class"]==2)==217,"193 economy + 217 military rows");
        Need(techniques.Execution is {MaxActive:1,AcademyType:13,AcademySchema:0},"Original single slot, Campus13");
        var pinned=NativeTechniqueResearch.FromConfiguration(extension,ruleInput,null);
        Need(pinned is not null && pinned.Revision.StartsWith("native-normal-technique-r1:",StringComparison.Ordinal),"Historical pinned admission unchanged without local switch");
        var strippedPath=Path.Combine(work,"extension-without-technique-section.json");
        var stripped=JsonNode.Parse(File.ReadAllText(extension))!.AsObject();stripped.Remove("nativeTechniqueResearch");
        File.WriteAllText(strippedPath,stripped.ToJsonString());
        Need(NativeTechniqueResearch.FromConfiguration(strippedPath,ruleInput,null) is null,"Without pins and without local switch: research disabled");
        Need(NativeTechniqueResearch.FromConfiguration(strippedPath,ruleInput,local)?.Techniques?.Rows.Length==410,"Local switch activates research without the historical pinned section");
        var r105=techniques.TryTypeLevel(0,105,1)!;
        Need(r105.RequiredAcademyLevel==5 && r105.Prerequisites.Select(p=>(p.Type,p.Level)).SequenceEqual(new[]{(102L,1L),(103L,1L)}),"Original prerequisites 105: Academy5, 102L1, 103L1");
        var r240=techniques.TryTypeLevel(0,240,1)!;
        Need(r240.RequiredAcademyLevel==25 && r240.Prerequisites.Select(p=>(p.Type,p.Level)).SequenceEqual(new[]{(237L,10L),(233L,10L)}),"Original prerequisites 240: Academy25, 237L10, 233L10");
        Need(LocalBuffs.ApplyRounded(600000,0.03)==583000 && LocalBuffs.ApplyRounded(600000,0)==600000 && LocalBuffs.ApplyRounded(600000,0.1)==545000,"Research/building formula floor(T/(1+b)+0.5)");
        Need(LocalBuffs.ApplyCeiling(300000,0.2)==250000 && LocalBuffs.ApplyCeiling(15000,0.2)==13000,"Training formula ceil(T/(1+b))");
        Need(LocalBuffs.IsSpeedResult(300000,300000) && LocalBuffs.IsSpeedResult(300000,250000) && !LocalBuffs.IsSpeedResult(300000,250500) && !LocalBuffs.IsSpeedResult(300000,301000),"Pure training plausibility");
        var ops=NativeTechniqueResearch.BuffOperations(ruleInput);
        Need(ops[LocalBuffTypes.ResearchSpeed]==2 && ops[LocalBuffTypes.BuildingSpeed]==2 && ops[LocalBuffTypes.TrainingSpeed]==2,"Original buffcount Op per BuffId");

        // ---- Database ----
        using var db=new NpgsqlConnection(connection);db.Open();
        object? Sql(string sql,params object[] values){using var c=new NpgsqlCommand(sql,db);foreach(var v in values)c.Parameters.AddWithValue(v);return c.ExecuteScalar();}
        long Amount(long character,string kind)=>(long)Sql("SELECT amount FROM resources WHERE character_id=$1 AND kind=$2",character,kind)!;
        void Fixture(long character,int type,int level)=>Sql("INSERT INTO technique_states(character_id,technique_id,type,native_schema,level,state,updated_ms) VALUES($1,$2,$3,0,$4,1,0) ON CONFLICT(character_id,technique_id) DO UPDATE SET level=excluded.level,state=1",
            character,type.ToString(CultureInfo.InvariantCulture),type,level);
        Need(Sql("SELECT EXISTS(SELECT 1 FROM buildings WHERE character_id=2 AND kind='13' AND level=9 AND state=1)") is true,"Character 2 owns Academy 9");
        var clock=new Clock();
        using(var setup=new DurableTaskStore(connection))setup.Initialize(rules);
        using var research=new ResearchTaskStore(connection,rules,clock);
        LocalBuffs.Install(db,null);
        var buffs=new LocalBuffs(techniques,ops,connection);LocalBuffs.Configure(buffs);
        using var tasks=new DurableTaskStore(connection);
        // Power baseline before this run mutates anything (re-level power check below);
        // composed like the server, including the ordinary military admission.
        var powerRecovered=new RecoveredNativeRules(ruleInput,File.ReadAllBytes(Env("ROK_ORDINARY_MILITARY_UPGRADE_RULES")));
        using var power=NativePowerStore.FromRecoveredOriginalInputs(connection,Env("ROK_NATIVE_HERO_CATALOG_PATH"),Env("ROK_BUILDING_RULES_PATH"),powerRecovered,rules);
        power.Initialize([(2L,2L)]);
        Need(buffs.GetAll(2).Count==0,"Steinabbau 101 grants no buff");

        var food=Amount(2,"food");var wood=Amount(2,"wood");
        var s102=research.Start(2,2,"102");
        Need(s102.Success && s102.Research!.CostMs==600000,"102 L1 starts with declared 600 s (no research speed yet)");
        Need(Amount(2,"food")==food-5000 && Amount(2,"wood")==wood-5000,"102 L1 declared cost 5000/5000");
        Need(research.Start(2,2,"103").Code=="research_queue_full","One research slot");
        Need(tasks.AdvanceDue(s102.Research.DueMs-1)==0,"No early completion");
        Need(tasks.AdvanceDue(s102.Research.DueMs)==1,"Durable completion at deadline");
        Need(Math.Abs(buffs.GetBuff(2,LocalBuffTypes.FoodProduction)-0.01)<1e-12,"Completed 102 L1: Food_Production 1001 = 0.01");
        Need(research.Start(2,2,"105").Code=="technique_prerequisite_unmet","105 refused while 103 is missing");
        Need(research.Start(1,1,"101").Code=="technique_academy_requirement_unmet","Without Academy refused");

        Fixture(2,109,5); // fixture: Research_Speed 0.10
        Need(Math.Abs(buffs.GetBuff(2,LocalBuffTypes.ResearchSpeed)-0.1)<1e-12,"Fixture 109 L5: Research_Speed 2100 = 0.10");
        var s103=research.Start(2,2,"103");
        Need(s103.Success && s103.Research!.CostMs==545000,"103 L1: 600 s * 1/1.10 -> 545 s");
        Need(Sql("SELECT applied_ms FROM local_buff_applications WHERE domain='research' AND job_ref=$1",s103.Research.Id.ToString(CultureInfo.InvariantCulture)) is 545000L,"Research bonus recorded durably");
        Need(research.Read(2,2).Single(n=>n.Type==103).TotalTime==545000,"Node TotalTime carries the reduced time");
        Sql("UPDATE local_buff_applications SET buff_value=0.2 WHERE domain='research' AND job_ref=$1",s103.Research.Id.ToString(CultureInfo.InvariantCulture));
        Reject(()=>tasks.AdvanceDue(s103.Research.DueMs),"Changed bonus record blocks completion");
        Sql("UPDATE local_buff_applications SET buff_value=0.1 WHERE domain='research' AND job_ref=$1",s103.Research.Id.ToString(CultureInfo.InvariantCulture));
        using(var restartedTasks=new DurableTaskStore(connection))Need(restartedTasks.AdvanceDue(s103.Research.DueMs)==1,"Reduced research completes after store restart");

        LocalBuffs.Configure(null);
        var s201=research.Start(2,2,"201");
        var declared201=techniques.TryTypeLevel(0,201,1)!.DurationMilliseconds;
        Need(s201.Success && s201.Research!.CostMs==declared201,"Without LocalBuffs the declared time stays unchanged ("+declared201+" ms)");
        LocalBuffs.Configure(buffs);
        Need(tasks.AdvanceDue(s201.Research.DueMs)==1,"201 completes");
        Need(Math.Abs(buffs.GetBuff(2,LocalBuffTypes.TrainingSpeed)-0.2)<1e-12,"Completed 201: Training_Speed 2200 = 0.20");

        // ---- Client buff notification ----
        var protocol=new VersionedProtocolAdapter(input);
        using(var actor=new PostgresNativeGameStore(connection,2,2,rules:NativeBasisRules.Load(Env("ROK_GAME_RULES_PATH")),techniqueRules:rules))
        {
            var nodes=actor.TechniqueBuffNodes("2")!;
            Need(nodes.Select(n=>(string)n["Key"]!).SequenceEqual(new[]{"technique.102","technique.103","technique.109","technique.201"}),"BuffData per completed technique with buff");
            var dispatcher=new LocalGatewayDispatcher(protocol,actor,new NativeWorldClock());
            var frame=dispatcher.TechniqueBuffFrame();
            Need(protocol.TryDecodeFrame(frame,out var decoded,out var size) && decoded is not null && size==frame.Length && decoded.ApiId==904,"Original ApiBuffNtf 904 encodes");
            var buff=(Dictionary<string,object?>)decoded!.Fields!["Buff"]!;var decodedNodes=((List<object?>)buff["Nodes"]!).Cast<Dictionary<string,object?>>().ToArray();
            Need(decoded.Fields["Key"] as string=="technique" && decodedNodes.Length==4,"BuffNtf group key technique with 4 nodes");
            var research109=decodedNodes.Single(n=>n["Key"] as string=="technique.109");
            Need(Convert.ToInt32(research109["Type"])==2100 && Math.Abs(Convert.ToDouble(research109["Vf"])-0.1)<1e-12 &&
                 Convert.ToInt64(research109["Expire"])==0 && Convert.ToInt32(research109["Op"])==2,"Node 109: Type2100 Vf0.1 Expire0 Op2");
            var progress=dispatcher.ResearchProgress(0);var offset=0;var ids=new List<int>();
            while(progress.Bytes is not null && offset<progress.Bytes.Length)
            {
                Need(protocol.TryDecodeFrame(progress.Bytes.AsSpan(offset),out var f,out var n) && f is not null,"Progress frame decodes");
                ids.Add(f!.ApiId);offset+=n;
            }
            Need(ids.Count(i=>i==258)==4 && ids.Last()==904,"Completion delivery: 258 per completed research (101 retained,102,103,201), then 904");
            using var effects=new NativeTechniqueEffectsStore(connection,techniques);
            var expectedPower=new[]{(101,1),(102,1),(103,1),(109,5),(201,1)}.Sum(t=>techniques.TryTypeLevel(0,t.Item1,t.Item2)!.Power);
            Need(effects.Read(2,2).TechniquePower==expectedPower,"Technique power = sum of declared Power ("+expectedPower+")");
        }

        // ---- Building speed: upgrade and new construction ----
        Fixture(2,105,5); // fixture: Building_Speed 0.15
        Need(Math.Abs(buffs.GetBuff(2,LocalBuffTypes.BuildingSpeed)-0.15)<1e-12,"Fixture 105 L5: Building_Speed 2101 = 0.15");
        using(var upgrades=new CityUpgradeStore(connection,recovered.CityUpgrades,(_,_,_,_,_)=>{},clock))
        {
            var farm=(string)Sql("SELECT id FROM buildings WHERE character_id=2 AND kind='2'")!;
            var row=recovered.CityUpgrades.Row(2,8);var baseMs=row["BuildingTime"].GetInt64()*1000;
            var started=upgrades.Begin(2,2,farm,false,false);
            Need(started.Success && started.Job!.Duration==LocalBuffs.ApplyRounded(baseMs,0.15) && started.Job.Duration<baseMs,"Farm 7->8: "+baseMs+" ms -> "+started.Job?.Duration+" ms");
            using(var terms=JsonDocument.Parse(started.Job!.Terms))
                Need(terms.RootElement.GetProperty("localBuff").GetProperty("value").GetDouble()==0.15,"Upgrade terms capture the bonus");
            clock.Now=DateTimeOffset.FromUnixTimeMilliseconds(started.Job.Due);
            Need(upgrades.AdvanceDue()==1,"Reduced upgrade completes");
            Need(Sql("SELECT level FROM buildings WHERE character_id=2 AND id=$1",farm) is 8,"Farm level 8 stored");
        }
        using(var construction=new ConstructionStore(connection,recovered.Construction,(_,_,_,_,_)=>{},clock))
        {
            ConstructionResult? built=null;
            foreach(var type in new[]{4,5,15,8,19,21})
            {
                for(var x=-22;x<=20 && built is null;x++)for(var y=-22;y<=20 && built is null;y++)
                {
                    var attempt=construction.Begin(2,2,type,x,y,false,false);
                    if(attempt.Success)built=attempt;
                    else if(attempt.Reason is not ("occupied-building-position" or "invalid-building-position"))break;
                }
                if(built is not null)break;
            }
            Need(built is {Success:true},"A new ordinary building starts");
            var baseMs=recovered.Construction.Row(built!.Job!.Type,1)["BuildingTime"].GetInt64()*1000;
            Need(built.Job.Duration==LocalBuffs.ApplyRounded(baseMs,0.15),"New building type "+built.Job.Type+": "+baseMs+" ms -> "+built.Job.Duration+" ms");
            clock.Now=DateTimeOffset.FromUnixTimeMilliseconds(built.Job.Due);
            Need(construction.AdvanceDue()==1,"New building completes with captured bonus");
        }

        // ---- Training speed (character 1, Barracks 2) ----
        Fixture(1,201,1); // fixture: Training_Speed 0.20 without an Academy
        using(var training=new TrainingStore(connection,recovered.Training[0],recovered.Training.Skip(1).ToArray(),
            NativeTrainingBuildingLimits.Load(Env("ROK_CONSTRUCTION_CATALOG")),(_,_,_,_,_)=>{},clock))
        {
            var t=training.Begin(1,1,"local-barracks-1",1,10,false,false);
            Need(t.Success && t.Job!.Total==125000,"10 T1 infantry: 150 s -> ceil(150/1.2) = 125 s");
            Need(Sql("SELECT applied_ms FROM local_buff_applications WHERE domain='training' AND job_ref=$1",t.Job.Id.ToString(CultureInfo.InvariantCulture)) is 125000L,"Training bonus recorded durably");
            Need(training.Begin(1,1,"local-barracks-1",1,10,false,false) is {Success:true,Replayed:true},"Pending reduced training replays");
            clock.Now=DateTimeOffset.FromUnixTimeMilliseconds(t.Job.Due);
            Need(training.AdvanceDue()==1 && training.Claim(1,1,"local-barracks-1").Success,"Reduced training becomes ready and is claimed");
        }

        // ---- Same technique twice in a row: 102 L1 -> L2 -> L3 ----
        // durable_jobs.job_key is unique per character. Fixture: the completed
        // 102 L1 job is rewritten to the historical key form "technique:102".
        var job102=s102.Research!.Id.ToString(CultureInfo.InvariantCulture);
        Need(Sql("SELECT job_key FROM durable_jobs WHERE character_id=2 AND kind='technique_upgrade' AND payload->>'researchId'=$1",job102) as string=="technique:102:1","New research job key technique:<id>:<toLevel>");
        Sql("UPDATE durable_jobs SET job_key='technique:102' WHERE character_id=2 AND kind='technique_upgrade' AND payload->>'researchId'=$1",job102);
        Need(ResearchTaskStore.IsJobKey("technique:102","102") && ResearchTaskStore.IsJobKey("technique:102:2","102") &&
             !ResearchTaskStore.IsJobKey("technique:1021:2","102") && !ResearchTaskStore.IsJobKey("technique:10:2","102"),"Key matcher accepts both forms of its own technique only");
        Need(Sql("SELECT count(*) FROM durable_jobs WHERE character_id=2 AND "+ResearchTaskStore.JobKeySql("job_key","$1"),"102") is 1L,"SQL key predicate finds the historical key");
        var speed=buffs.GetBuff(2,LocalBuffTypes.ResearchSpeed);
        var r1=techniques.TryTypeLevel(0,102,1)!;var r2=techniques.TryTypeLevel(0,102,2)!;var r3=techniques.TryTypeLevel(0,102,3)!;
        using(var effects=new NativeTechniqueEffectsStore(connection,techniques))
        using(var actor=new PostgresNativeGameStore(connection,2,2,rules:NativeBasisRules.Load(Env("ROK_GAME_RULES_PATH")),techniqueRules:rules))
        {
            var dispatcher=new LocalGatewayDispatcher(protocol,actor,new NativeWorldClock());var wire=new NativePowerWire(protocol,power);
            (int Api,string? Name,IReadOnlyDictionary<string,object?> Fields)[] Frames(byte[] bytes)
            {
                var frames=new List<(int,string?,IReadOnlyDictionary<string,object?>)>();var at=0;
                while(at<bytes.Length)
                {
                    Need(protocol.TryDecodeFrame(bytes.AsSpan(at),out var f,out var n) && f is not null && n>0,"Re-level frame decodes");
                    frames.Add((f!.ApiId,f.ApiName,f.Fields??new Dictionary<string,object?>()));at+=n;
                }
                return frames.ToArray();
            }
            // L1 -> L2 through the original gateway request (historical predecessor key).
            food=Amount(2,"food");wood=Amount(2,"wood");var powerBefore=effects.Read(2,2).TechniquePower;
            var request=protocol.Frame("ApiTechniqueUpgradeReq",new Dictionary<string,object?>{["Id"]="102"});
            Need(protocol.TryDecodeFrame(request,out var upgrade,out _) && upgrade is not null,"Original ApiTechniqueUpgradeReq encodes");
            var started=Frames(dispatcher.Reply(upgrade!)!);
            Need(started[0].Name=="ApiTechniqueUpgradeAck" && started[0].Fields["Id"] as string=="102" && Convert.ToInt32(started[0].Fields["Level"])==1 &&
                 Convert.ToInt64(started[0].Fields["TotalTime"])==LocalBuffs.ApplyRounded(r2.DurationMilliseconds,speed),"102 L1->L2 starts through the gateway (UpgradeAck Level1, reduced time)");
            Need(Amount(2,"food")==food-r2.Costs.Food && Amount(2,"wood")==wood-r2.Costs.Wood,"102 L2 declared cost "+r2.Costs.Food+"/"+r2.Costs.Wood);
            Need(Sql("SELECT job_key FROM durable_jobs WHERE character_id=2 AND kind='technique_upgrade' AND completed_ms IS NULL") as string=="technique:102:2","Second level job key technique:102:2 next to historical technique:102");
            var due2=(long)Sql("SELECT due_ms FROM durable_jobs WHERE character_id=2 AND job_key='technique:102:2'")!;
            var cursor=dispatcher.ResearchEventWatermark();
            using(var powered=new DurableTaskStore(connection,power.ObserveTechniqueCompletion))
            {
                Need(powered.AdvanceDue(due2-1)==0,"102 L2 no early completion");
                Need(powered.AdvanceDue(due2)==1,"102 L2 completes with the power observer");
            }
            Need(research.Read(2,2).Single(n=>n.Type==102) is {Level:2,Researching:false},"102 stored at level 2");
            Need(Math.Abs(buffs.GetBuff(2,LocalBuffTypes.FoodProduction)-0.03)<1e-12,"Completed 102 L2: Food_Production 1001 = 0.03");
            Need(effects.Read(2,2).TechniquePower-powerBefore==r2.Power-r1.Power,"Technique power +"+(r2.Power-r1.Power)+" (L2 row replaces L1 row)");
            Need(Sql("SELECT from_level::text||'-'||to_level::text FROM native_technique_power_events WHERE character_id=2 AND source_row_id=$1",r2.Id) as string=="1-2","Power journal books 102 1->2");
            var delivered=Frames(dispatcher.ResearchProgress(cursor).Bytes!);
            Need(delivered.Length==2 && delivered[0].Api==258 && delivered[0].Fields["Id"] as string=="102" && Convert.ToInt32(delivered[0].Fields["Level"])==2 && delivered[1].Api==904,
                 "Completion delivery L2: ApiTechniqueNodeNtf Level2, then ApiBuffNtf");
            // L2 -> L3 directly afterwards (new-form predecessor key), with power notification.
            var before=power.Read(2,2);
            var s3=research.Start(2,2,"102");
            Need(s3 is {Success:true,Research:{FromLevel:2,ToLevel:3}} && s3.Research.CostMs==LocalBuffs.ApplyRounded(r3.DurationMilliseconds,speed),"102 L2->L3 starts again");
            Need(Sql("SELECT job_key FROM durable_jobs WHERE character_id=2 AND kind='technique_upgrade' AND completed_ms IS NULL") as string=="technique:102:3","Third level job key technique:102:3");
            cursor=dispatcher.ResearchEventWatermark();
            using(var powered=new DurableTaskStore(connection,power.ObserveTechniqueCompletion))
                Need(powered.AdvanceDue(s3.Research!.DueMs)==1,"102 L3 completes with the power observer");
            var prepared=Frames(wire.Prepare(dispatcher.ResearchProgress(cursor).Bytes!,actor,before,true).Bytes);
            Need(prepared.Any(f=>f.Api==258 && f.Fields["Id"] as string=="102" && Convert.ToInt32(f.Fields["Level"])==3),"Completion delivery L3: ApiTechniqueNodeNtf Level3");
            Need(prepared.Any(f=>f.Api==903 && Convert.ToInt32(f.Fields["PowerChangeSource"])==2 && Convert.ToInt64(f.Fields["PowerChangeValue"])==r3.Power-r2.Power),
                 "Power notification 903 source2/+"+(r3.Power-r2.Power)+" for 102 2->3");
            var after=power.Read(2,2);
            Need(after.TechniquePower-before.TechniquePower==r3.Power-r2.Power && after.Peak>=after.Total,"Power and peak after 102 L3");
            Need(Sql("SELECT count(*) FROM native_technique_power_events WHERE character_id=2 AND source_row_id IN ($1,$2)",r2.Id,r3.Id) is 2L,"One power journal per completed level");
            Need(actor.CompletedTechniqueNode("2","102") is {} end && Convert.ToInt32(end["Level"])==3,"EndReq acknowledges 102 level 3");
            Need((long)Sql("SELECT count(*) FROM durable_jobs WHERE character_id=2 AND "+ResearchTaskStore.JobKeySql("job_key","$1"),"102")! ==3,"Three 102 jobs: technique:102, :2, :3");
        }

        // ---- Restart persistence ----
        var restarted=new LocalBuffs(techniques,ops,connection);
        Need(restarted.GetAll(2).Count==5 && restarted.TechniqueLevel(2,103)==1 && restarted.TechniqueLevel(2,104)==0,"Bonuses and levels survive restart");
        Need(restarted.TechniqueLevel(2,102)==3 && Math.Abs(restarted.GetBuff(2,LocalBuffTypes.FoodProduction)-0.06)<1e-12,"Re-levelled 102 L3 (Food_Production 0.06) survives restart");
        using(var again=new ResearchTaskStore(connection,rules,clock))
            Need(again.Read(2,2).Where(n=>n.Level>0).Select(n=>n.Type).SequenceEqual(new[]{101,102,103,105,109,201}),"Completed research survives store restart");
        LocalBuffs.Configure(null);
        var result=new{verified=true,checks,scope="local-research-v1 component checks on isolated clone",nativeClientAccepted=false,
            database=new NpgsqlConnectionStringBuilder(connection).Database,revision=rules.Revision,log};
        File.WriteAllText(Path.Combine(work,"result.json"),JsonSerializer.Serialize(result,new JsonSerializerOptions{WriteIndented=true}));
        Console.WriteLine(JsonSerializer.Serialize(new{result.verified,result.checks,result.revision,result.database}));
    }
    private static string Env(string name)=>Environment.GetEnvironmentVariable(name) is { Length: >0 } value?value:throw new InvalidDataException("Missing "+name);
}
