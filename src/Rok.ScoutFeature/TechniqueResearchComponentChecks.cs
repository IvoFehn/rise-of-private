using System.Globalization;
using System.Text.Json;
using Npgsql;
using Rok.Persistence;
using Rok.PowerV131;
using Rok.ProtocolInputs;
using Rok.Inventory;

public static class TechniqueResearchComponentChecks
{
    private sealed class Clock:TimeProvider
    {public DateTimeOffset Now=DateTimeOffset.UtcNow;public override DateTimeOffset GetUtcNow()=>Now;}
    public static void Run(VerifiedNativeProtocolInput input,RecoveredNativeRules recovered)
    {
        var connection=Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION")!;
        var rules=NativeTechniqueResearch.FromConfiguration(Environment.GetEnvironmentVariable("ROK_RECOVERY_RULE_EXTENSIONS"),recovered.Input)
            ??throw new InvalidDataException("Explicit technique candidate required");
        var checks=0;void Need(bool ok,string label){if(!ok)throw new InvalidDataException(label);checks++;}
        void Reject(Action action,string label)
        {try{action();}catch(Exception e) when(e is InvalidDataException or UnauthorizedAccessException or InvalidOperationException){checks++;return;}throw new InvalidDataException(label);}
        using var db=new NpgsqlConnection(connection);db.Open();
        object? Sql(string sql,params object[] values)
        {using var c=new NpgsqlCommand(sql,db);foreach(var v in values)c.Parameters.AddWithValue(v);return c.ExecuteScalar();}
        string Snapshot()
        {
            string[] tables;
            using(var c=new NpgsqlCommand("SELECT tablename FROM pg_tables WHERE schemaname='public' ORDER BY tablename",db))
            using(var r=c.ExecuteReader()){var names=new List<string>();while(r.Read())names.Add(r.GetString(0));tables=names.ToArray();}
            if(tables.Any(t=>!System.Text.RegularExpressions.Regex.IsMatch(t,"^[a-z_][a-z_0-9]*$")))throw new InvalidDataException("Invalid test schema");
            return (string)Sql("SELECT jsonb_object_agg(name,body)::text FROM ("+string.Join(" UNION ALL ",tables.Select(t=>
                "SELECT '"+t+"' AS name,(SELECT coalesce(jsonb_agg(to_jsonb(x) ORDER BY to_jsonb(x)::text),'[]'::jsonb) FROM public.\""+t+"\" x) AS body"))+ ") q")!;
        }
        Need((long)Sql("SELECT count(*) FROM pg_stat_activity WHERE datname=current_database() AND pid<>pg_backend_pid()")! ==0,"Unused isolated clone required");
        Need(Sql("SELECT EXISTS(SELECT 1 FROM buildings WHERE character_id=2 AND kind='13' AND level>=1 AND state=1 AND native_schema=0)") is true,"Native-earned Academy1 required");
        Need(Sql("SELECT to_regclass('technique_states') IS NULL") is true,"Fresh clone without prepared research required");
        var realMutation=rules.Techniques!.CanonicalCopy();realMutation.Rows[0].Values["BuffValue"]=1;
        Reject(realMutation.Validate,"Changed original buff rejected");
        var changedTerms=rules.Techniques.CanonicalCopy();changedTerms.Rows[0].Numbers["Food"]++;
        Reject(changedTerms.Validate,"Changed original cost rejected");
        Need(rules.Techniques.Rows.Length==410,"All410 original rows admitted");
        Need(rules.Techniques.TryTypeLevel(0,101,1) is {Id:10101,Power:5,DurationMilliseconds:60000},"Original Steinabbau row bound");
        var clock=new Clock();
        using(var setup=new DurableTaskStore(connection))setup.Initialize(rules);
        using var research=new ResearchTaskStore(connection,rules,clock);
        using var power=NativePowerStore.FromRecoveredOriginalInputs(connection,Environment.GetEnvironmentVariable("ROK_NATIVE_HERO_CATALOG_PATH")!,
            Environment.GetEnvironmentVariable("ROK_BUILDING_RULES_PATH")!,recovered,rules);
        power.Initialize([(1L,1L),(2L,2L)]);
        var root=Environment.GetEnvironmentVariable("ROK_LANDING_ROOT")!;
        var retained=VerifiedRestoredDocuments.Load(Path.Combine(Environment.GetEnvironmentVariable("ROK_RETAINED_TEST_ROOT")!,"features/scout-exploration/20261002T094651681779Z-source/after-sql.json"));
        var itemCatalog=Path.Combine(root,"data/native-hero-experience-catalog-20260927/tables.json");
        var itemCodec=NativeItemDocumentCodec.FromRecoveredSchema(input,itemCatalog,retained);
        var continuation=NativeBuildingSpeedups.FromConfiguration(Environment.GetEnvironmentVariable("ROK_RECOVERY_RULE_EXTENSIONS"),itemCodec,retained,
            itemCatalog,recovered.CityUpgrades,recovered.Input)!.Inventory;
        using(var tx=db.BeginTransaction())
        {
            continuation.Initialize(db,tx);continuation.Verify(db,tx,2,2);Need(true,"Inventory retains strict imported history with exact additive research migration");
            using var corrupt=new NpgsqlCommand("UPDATE schema_revisions SET checksum=repeat('0',64) WHERE revision=1001",db,tx);corrupt.ExecuteNonQuery();
            Reject(()=>continuation.Verify(db,tx,2,2),"Changed independent migration cannot bypass imported history");
            tx.Rollback();
        }
        using var tasks=new DurableTaskStore(connection,power.ObserveTechniqueCompletion);
        var before=power.Read(2,2);var food=(long)Sql("SELECT amount FROM resources WHERE character_id=2 AND kind='food'")!;
        var wood=(long)Sql("SELECT amount FROM resources WHERE character_id=2 AND kind='wood'")!;
        var fresh=Snapshot();
        Need(research.Start(2,2,"0101").Code=="technique_id_unrecognized","Noncanonical type rejected");
        Need(research.Start(2,2,"9999").Code=="technique_not_found","Missing original type rejected");
        Need(research.Start(2,2,"101",seckill:true).Code=="unverified_technique_instant_completion","Unverified instant rejected");
        Need(research.Start(2,2,"101",discount:true).Code=="unverified_technique_discount","Unverified discount rejected");
        Reject(()=>research.Start(1,2,"101"),"Foreign start rejected");
        Reject(()=>research.Read(1,2),"Foreign research state rejected");
        Need(research.Start(1,1,"101").Code=="technique_academy_requirement_unmet","Absent Academy rejected");
        Need(Snapshot()==fresh,"Denied research changes no public rows");
        var starts=Enumerable.Range(0,8).Select(_=>Task.Run(()=>research.Start(2,2,"101"))).ToArray();
        Task.WaitAll(starts);var results=starts.Select(t=>t.Result).ToArray();
        Need(results.Count(r=>r.Success)==1,"Eight concurrent starts charge once");
        Need(results.Where(r=>!r.Success).All(r=>r.Code=="technique_already_researching"),"Other concurrent starts refused");
        var job=results.Single(r=>r.Success).Research!;
        Need((long)Sql("SELECT amount FROM resources WHERE character_id=2 AND kind='food'")! ==food-100,"One100food cost");
        Need((long)Sql("SELECT amount FROM resources WHERE character_id=2 AND kind='wood'")! ==wood-100,"One100wood cost");
        Need(research.Start(2,2,"102").Code=="research_queue_full","Independent research queue occupied");
        Need(power.Read(2,2)==before,"Pending research contributes no new power");
        var node=research.Read(2,2).Single();Need(node.Level==0 && node.Researching && node.TotalTime==60000,"Pending original node terms");
        var pending=Snapshot();Need(tasks.AdvanceDue(job.DueMs-1)==0,"No early completion");
        using(var pendingActor=new PostgresNativeGameStore(connection,2,2,rules:NativeBasisRules.Load(Environment.GetEnvironmentVariable("ROK_GAME_RULES_PATH")!),techniqueRules:rules))
        {
            Need(pendingActor.CompletedTechniqueNode("2","101") is null,"Pending EndReq cannot complete research");
            Need(pendingActor.CompletedTechniqueNode("2","0101") is null,"EndReq retains exact type identity");
            Reject(()=>pendingActor.CompletedTechniqueNode("1","101"),"Foreign EndReq cannot read owned research");
        }
        Need(Snapshot()==pending,"Pending and foreign EndReq change no public rows");
        Reject(()=>tasks.AdvanceDue(job.DueMs,beforeCommit:()=>throw new InvalidOperationException("intentional rollback")),"Completion rollback injected");
        Need(Snapshot()==pending,"Research/outbox/power rollback is atomic");
        using(var laterPower=NativePowerStore.FromRecoveredOriginalInputs(connection,Environment.GetEnvironmentVariable("ROK_NATIVE_HERO_CATALOG_PATH")!,
            Environment.GetEnvironmentVariable("ROK_BUILDING_RULES_PATH")!,recovered,rules with{Revision=rules.Revision+"-next"}))
        using(var laterWorker=new DurableTaskStore(connection,laterPower.ObserveTechniqueCompletion))
            Need(laterWorker.AdvanceDue(job.DueMs)==1,"Captured research survives a later unrelated rule revision");
        var after=power.Read(2,2);Need(after.TechniquePower==5 && after.Total==before.Total+5 && after.Peak==Math.Max(before.Peak,after.Total),"Dynamic technique power and peak exact");
        Need((long)Sql("SELECT count(*) FROM native_technique_power_events WHERE character_id=2")! ==1,"One atomic power journal");
        Need((string)Sql("SELECT rule_sha256 FROM native_technique_power_events WHERE character_id=2")! ==rules.Sha256,"Completion retains its captured checksum");
        Need((long)Sql("SELECT count(*) FROM native_outbox WHERE character_id=2 AND kind='technique_upgrade'")! ==1,"One durable original completion notification");
        Need(research.Read(2,2).Single() is {Level:1,Researching:false},"Stored completed node");
        Need(research.Start(2,2,"101").Code=="technique_next_level_absent","Maximal level cannot charge again");
        using(var actor=new PostgresNativeGameStore(connection,2,2,rules:NativeBasisRules.Load(Environment.GetEnvironmentVariable("ROK_GAME_RULES_PATH")!),techniqueRules:rules))
        {
            var protocol=new VersionedProtocolAdapter(input);var wire=new NativePowerWire(protocol,power);
            var dispatcher=new LocalGatewayDispatcher(protocol,actor,new NativeWorldClock());
            var completion=dispatcher.ResearchProgress(0);
            Need(completion.Bytes is not null,"Current actor completion path enabled");
            var prepared=wire.Prepare(completion.Bytes!,actor,before,true);var offset=0;bool source=false,level=false;
            while(offset<prepared.Bytes.Length)
            {
                Need(protocol.TryDecodeFrame(prepared.Bytes.AsSpan(offset),out var frame,out var size) && frame is not null && size>0,"Original frame decode");
                if(frame!.ApiId==258)level=Convert.ToInt32(frame.Fields!["Level"])==1;
                if(frame.ApiId==903)source=Convert.ToInt32(frame.Fields!["PowerChangeSource"])==2 && Convert.ToInt64(frame.Fields["PowerChangeValue"])==5;
                offset+=size;
            }
            Need(level && source,"Original258 then technique903 source2/+5");
            Need(actor.TechniqueQueueMax==1 && actor.TechniquePower("2")==5,"Separate composition preserves owned actor state");
            var beforeEndAck=Snapshot();
            var endRequest=protocol.Frame("ApiTechniqueEndReq",new Dictionary<string,object?>{["Id"]="101"});
            Need(protocol.TryDecodeFrame(endRequest,out var endFrame,out var requestSize) && endFrame is not null && requestSize==endRequest.Length,"Original259 request contract");
            for(var repeat=0;repeat<3;repeat++)
            {
                var ack=dispatcher.Reply(endFrame!)!;
                Need(protocol.TryDecodeFrame(ack,out var ackFrame,out var ackSize) && ackFrame is not null && ackSize==ack.Length && ackFrame.ApiId==260 &&
                    ackFrame.Fields!["Id"] as string=="101" && Convert.ToInt32(ackFrame.Fields["Level"])==1 && Convert.ToInt64(ackFrame.Fields["LeftTime"])==0,
                    "Original260 acknowledges already completed node");
            }
            Need(Snapshot()==beforeEndAck,"Repeated completion acknowledgement charges and grants nothing");
        }
        var completed=Snapshot();
        using(var restartedTasks=new DurableTaskStore(connection,power.ObserveTechniqueCompletion))
            Need(restartedTasks.AdvanceDue(job.DueMs+10000)==0,"Restarted worker does not repeat completion");
        using(var restarted=new ResearchTaskStore(connection,rules,clock))Need(restarted.Read(2,2).Single().Level==1,"Store restart retains completed level");
        Need(Snapshot()==completed,"Restart read changes no public rows");
        Console.WriteLine(JsonSerializer.Serialize(new{verified=true,checks,scope="Declared original research admission and atomic completion/power/wire components",nativeClientAccepted=false,
            rows=410,beforePower=before.Total,afterPower=after.Total,researchId=job.Id,costMs=job.CostMs}));
    }
}
