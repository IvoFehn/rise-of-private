using System.Collections;
using System.Text.Json;
using Npgsql;
using Rok.Inventory;
using Rok.ProtocolInputs;

// Component checks for the own rule local-quests-v1 on an isolated, verified
// native-feature test clone. Writes only to that clone. Rows marked
// "quest-check-fixture" (one Tavern building, journal events) are explicit test
// fixtures to reach conditions quickly. Not a native client acceptance.
public static class LocalQuestComponentChecks
{
    private sealed class Clock:TimeProvider
    {public DateTimeOffset Now=DateTimeOffset.UtcNow;public override DateTimeOffset GetUtcNow()=>Now;}

    public static void Run(string[] args)
    {
        if(args.Length!=3)throw new ArgumentException("--local-quests-check <clone-receipt.json> <new-work-directory>");
        var connection=Env("ROK_NATIVE_POSTGRES_CONNECTION");
        using(var receipt=JsonDocument.Parse(File.ReadAllBytes(args[1])))
        {
            var state=receipt.RootElement;
            if(state.GetProperty("purpose").GetString()!="native-feature" || !state.GetProperty("cloneVerified").GetBoolean() ||
               state.GetProperty("parentDatabase").GetString()==state.GetProperty("database").GetString() ||
               state.GetProperty("database").GetString()!=new NpgsqlConnectionStringBuilder(connection).Database)
                throw new InvalidDataException("Verified isolated native-feature clone matching the connection required");
        }
        var work=Path.GetFullPath(args[2]);
        if(Directory.Exists(work))throw new InvalidDataException("New work directory required");
        Directory.CreateDirectory(work);
        var clientRoot=Env("ROK_RETAINED_CLIENT_ROOT");
        var input=VerifiedNativeProtocolInput.Load(Env("ROK_PROTOCOL_SCHEMA_PATH"),Env("ROK_PROTOCOL_RECOVERY_OBSERVATION"),clientRoot);
        var ruleInput=VerifiedNativeRuleInput.Load(input,clientRoot,Env("ROK_CONSTRUCTION_CATALOG"),Env("ROK_GAME_RULES_PATH"),Env("ROK_BUILDING_RULES_PATH"));
        var recovered=new RecoveredNativeRules(ruleInput);
        var checks=0;var log=new List<string>();
        void Need(bool ok,string label){if(!ok)throw new InvalidDataException("FAILED: "+label);checks++;log.Add(label);}
        void Reject(Action action,string label)
        {
            try{action();}
            catch(Exception e) when(e is InvalidDataException or UnauthorizedAccessException or InvalidOperationException or KeyNotFoundException or ArgumentException)
            {checks++;log.Add(label);return;}
            throw new InvalidDataException("FAILED (accepted): "+label);
        }

        // ---- Configuration ----
        var settings=LocalGameRules.Current?.Quests??throw new InvalidDataException("ROK_LOCAL_GAME_RULES with an enabled quests section required");
        Need(settings is {Revision:"local-quests-v1",DailyResetUtcHour:0,AchieveUnsupported:false,ProgressPushMs:2000} &&
             settings.DailyTierMinHall.SequenceEqual(new[]{1,6,11,16,21}),"Quest section loaded from config/local-game-rules.json");
        foreach(var bad in new[]{"""{"enabled":true,"revision":"quests-v1","dailyResetUtcHour":0,"dailyTierMinHall":[1,6,11,16,21],"unsupportedConditions":"block","progressPushMs":2000}""",
                                 """{"enabled":true,"revision":"local-quests-v1","dailyResetUtcHour":24,"dailyTierMinHall":[1,6,11,16,21],"unsupportedConditions":"block","progressPushMs":2000}""",
                                 """{"enabled":true,"revision":"local-quests-v1","dailyResetUtcHour":0,"dailyTierMinHall":[1,6,6,16,21],"unsupportedConditions":"block","progressPushMs":2000}""",
                                 """{"enabled":true,"revision":"local-quests-v1","dailyResetUtcHour":0,"dailyTierMinHall":[1,6,11,16,21],"unsupportedConditions":"maybe","progressPushMs":2000}"""})
        {
            using var doc=JsonDocument.Parse("{\"quests\":"+bad+"}");var root=doc.RootElement;
            Reject(()=>LocalQuestSettings.Load(root),"Invalid quest section rejected: "+bad);
        }
        using(var off=JsonDocument.Parse("""{"quests":{"enabled":false}}"""))Need(LocalQuestSettings.Load(off.RootElement) is null,"Disabled quest section yields no local rule");

        // ---- Original tables ----
        var rules=LocalQuestRules.FromTables(n=>ruleInput.Table(n),settings);
        Need(rules.Normal.Count==2353 && rules.NormalGroups.Sum(g=>g.Length)==2353,"2353 side quests (schema 0, without header rows)");
        Need(rules.StrategicChain.Count==205 && rules.StrategicChain.Take(3).SequenceEqual(new[]{20001,18,301}),"Main quest chain 205 from 20001 via NextID");
        Need(rules.Normal[202] is {Condition:8,Param1:6,Param2:2,Require:1,RewardId:602} &&
             rules.Normal[202].Rewards.SequenceEqual(new LocalQuestReward[]{new(1,1,2500),new(1,2,1750)}),"Quest 202 Wall2: 2500 food + 1750 wood");
        Need(rules.Normal[476] is {Condition:13,Param1:18,Require:1},"Quest 476: build a Tavern (type 18)");
        Need(rules.Normal[6852].Rewards.SequenceEqual(new LocalQuestReward[]{new(2,128,3),new(1,1,3000),new(1,2,3000)}),"Quest 6852 Hero3: item 128 x3 + resources");
        Need(rules.DailyTiers.Count==5 && rules.DailyTier(2).Any(q=>q.Id==10001) && rules.DailyTier(6).Any(q=>q.Id==10025) && rules.DailyTier(25).Any(q=>q.Id==10095),"Five daily blocks by Hall level");
        Need(rules.ChestsFor(2).Select(c=>c.Id).SequenceEqual(new[]{6,7,8,9,10}),"Hall2 daily chests 6..10 (scores 20..100)");
        var catalogueRules=LocalQuestRules.LoadCatalogue(Env("ROK_CONSTRUCTION_CATALOG"),settings);
        Need(catalogueRules.Normal.Count==rules.Normal.Count && catalogueRules.StrategicChain.SequenceEqual(rules.StrategicChain),"Catalogue file path yields identical rules");

        // ---- Shared inventory continuation ----
        var landing=Env("ROK_LANDING_ROOT");var test=Env("ROK_RETAINED_TEST_ROOT");
        var itemCatalog=Path.Combine(landing,"data/native-hero-experience-catalog-20260927/tables.json");
        var retained=VerifiedRestoredDocuments.Load(Path.Combine(test,"features/scout-exploration/20261002T094651681779Z-source/after-sql.json"));
        var codec=NativeItemDocumentCodec.FromRecoveredSchema(input,itemCatalog,retained);
        // A clone with the coordinator training-count ledger (revision 1002) needs the same pins as the runtime.
        var countHistory=Environment.GetEnvironmentVariable("ROK_TRAINING_COUNT_DDL") is { } ddl
            ?VerifiedNativeTrainingCountHistoryAdmission.FromCoordinatorPins(ddl,Env("ROK_TRAINING_COUNT_EXPRESSION")):null;
        var speedups=NativeBuildingSpeedups.FromConfiguration(Env("ROK_RECOVERY_RULE_EXTENSIONS"),codec,retained,itemCatalog,recovered.CityUpgrades,recovered.Input,countHistory)
            ??throw new InvalidDataException("Configured original inventory continuation required");
        using var db=new NpgsqlConnection(connection);db.Open();
        using(var tx=db.BeginTransaction()){speedups.Inventory.Initialize(db,tx);tx.Commit();}
        object? Sql(string sql,params object[] values){using var c=new NpgsqlCommand(sql,db);foreach(var v in values)c.Parameters.AddWithValue(v);return c.ExecuteScalar();}
        long Res(long character,string kind)=>(long)Sql("SELECT amount FROM resources WHERE character_id=$1 AND kind=$2",character,kind)!;
        long Item(long character,int id)=>Sql("SELECT item_count FROM native_item_state WHERE character_id=$1 AND item_id=$2",character,id) as long? ??0;
        void VerifyInventory(long account,long character){using var tx=db.BeginTransaction();speedups.Inventory.Verify(db,tx,account,character);tx.Commit();}
        VerifyInventory(1,1);VerifyInventory(2,2);

        var clock=new Clock();
        using var store=new LocalQuestStore(connection,rules,speedups,clock);
        Need(Sql("SELECT count(*) FROM schema_revisions WHERE revision>18 AND revision<1000") is 0L,"No schema revision row written (retained history unchanged)");

        // ---- Character 1: Hall 2, Wall 2, legacy claim of 202 ----
        var s=store.Read(1,1);
        Need(s.Hall==2 && s.Completed.Contains(202) && !s.Normal.Any(q=>q.Id==202),"Legacy Wall2 claim (202) stays completed and hidden");
        Need(s.Strategic is {Id:20001,Stat:2,CurrentParam:1},"Main quest 20001 (Hall 2) achieved");
        Need(s.Daily.Length>0 && s.Daily.All(q=>rules.DailyTier(2).Any(d=>d.Id==q.Id)),"Daily objectives from the Hall-2 block");
        Reject(()=>store.Claim(2,1,20001),"Foreign account cannot claim");
        Need(store.Claim(1,1,202) is {Applied:false,Replayed:true},"Legacy 202 is never paid again");
        Need(store.Claim(1,1,18) is {Applied:false,Reason:"not-current-main-quest"},"Main quests only in chain order");
        Need(store.Claim(1,1,476) is {Applied:false,Reason:"not-achieved"},"Tavern quest not achieved without a Tavern");
        Need(store.Claim(1,1,999_999) is {Applied:false,Reason:"unknown-quest"},"Unknown quest denied");

        var food=Res(1,"food");var wood=Res(1,"wood");var gems=Res(1,"gems");
        var main=store.Claim(1,1,20001);
        Need(main is {Applied:true,ResourcesChanged:true,ItemEventId:0,NextStrategic.Id:18} &&
             Res(1,"food")==food+2000 && Res(1,"wood")==wood+2000 && Res(1,"gems")==gems+50,"Main 20001 paid exactly: 2000 food, 2000 wood, 50 gems");
        Need(store.Claim(1,1,20001) is {Applied:false,Replayed:true} && Res(1,"food")==food+2000,"Main 20001 replay pays nothing");
        s=store.Read(1,1);
        Need(s.Strategic is {Id:18,Stat:1,CurrentParam:0} && s.Completed.Contains(20001),"Next main quest 18 (fog) open after claim");
        Need(store.Claim(1,1,18) is {Applied:false,Reason:"not-achieved"},"Fog quest needs fog journal events");

        // Side quest by state: one Tavern fixture.
        Sql("INSERT INTO buildings(character_id,id,kind,level,x,y,state,native_schema) VALUES(1,'quest-check-fixture-tavern','18',1,0,0,1,0)");
        s=store.Read(1,1);
        Need(s.Normal.Any(q=>q is {Id:476,Stat:2,CurrentParam:1}),"Tavern quest 476 achieved from buildings table");

        // Side quest with item reward (Hero level 3; character 1 has a level-10 commander).
        food=Res(1,"food");wood=Res(1,"wood");var tomes=Item(1,128);
        var hero=store.Claim(1,1,6852);
        Need(hero is {Applied:true} && hero.ItemEventId>0 && Item(1,128)==tomes+3 && Res(1,"food")==food+3000 && Res(1,"wood")==wood+3000,"6852 pays item 128 x3 and resources");
        Need((long)Sql("SELECT count(*) FROM native_item_continuations WHERE character_id=1 AND command->>'Kind'=$1",LocalQuestStore.ItemKind)! ==1 &&
             (long)Sql("SELECT item_event_id FROM local_quest_claims WHERE character_id=1 AND quest_id=6852")! ==hero.ItemEventId,"Item reward recorded in the shared continuation and outbox");
        VerifyInventory(1,1);Need(true,"Inventory continuation verifies with the quest reward");
        Need(store.Claim(1,1,6852) is {Applied:false,Replayed:true} && Item(1,128)==tomes+3,"6852 replay pays nothing");
        Need(store.Claim(2,2,6852) is {Applied:false,Replayed:true},"Legacy 6852 claim of character 2 stays claimed");
        // Tamper: reward rows of the claim no longer match the continuation.
        Sql("UPDATE local_quest_claims SET rewards='[{\"Type\":2,\"SubType\":128,\"Value\":4}]'::jsonb WHERE character_id=1 AND quest_id=6852");
        Reject(()=>VerifyInventory(1,1),"Tampered quest reward rejected by the inventory verifier");
        Sql("UPDATE local_quest_claims SET rewards=$1::jsonb WHERE character_id=1 AND quest_id=6852",JsonSerializer.Serialize(rules.Normal[6852].Rewards));
        LocalQuestRules.Active=null;VerifyInventory(1,1);LocalQuestRules.Active=rules;
        Need(true,"Recorded quest reward verifies without the quest switch");

        // Counter quest: 58 infantry trained historically (journal from native_training_v87_jobs).
        s=store.Read(1,1);
        Need(s.Normal.Any(q=>q is {Id:6167,Stat:2,CurrentParam:20}) && s.Normal.Any(q=>q is {Id:6168,Stat:1,CurrentParam:58}),"Train-infantry quests 20 achieved / 100 at 58 (claimed jobs)");
        Need(store.Claim(1,1,6167) is {Applied:true,ItemEventId:>0},"6167 claimed with item reward");

        // Exactly once under concurrency.
        food=Res(1,"food");
        var parallel=Enumerable.Range(0,4).Select(_=>Task.Run(()=>store.Claim(1,1,302))).ToArray();Task.WaitAll(parallel);
        Need(parallel.Count(t=>t.Result.Applied)==1 && Res(1,"food")==food+750,"Parallel claims of 302 pay exactly once");

        // ---- Daily objectives, scores and chests ----
        // Read-only look at the historical day of training job 10 (50 infantry claimed).
        clock.Now=DateTimeOffset.FromUnixTimeMilliseconds(1791236940997+1000);
        Need(store.Read(1,1).Daily.Any(q=>q is {Id:10001,Stat:2,CurrentParam:50}),"Daily window counts the 50 infantry of that UTC day");
        // Claims run on the real current day (inventory continuations are time ordered).
        var day=DateTimeOffset.UtcNow;clock.Now=day;var at=day.ToUnixTimeMilliseconds();
        s=store.Read(1,1);
        Need(s.Daily.Any(q=>q is {Id:10001,Stat:1,CurrentParam:0}) && s.Score==0,"Today: no infantry trained yet");
        Sql("INSERT INTO local_quest_events VALUES(1,'quest-check-fixture','t1','train-done',1,50,$1,$1)",at);
        s=store.Read(1,1);
        Need(s.Daily.Any(q=>q is {Id:10001,Stat:2,CurrentParam:50}) && s.Daily.Any(q=>q is {Id:10002,Stat:1}),"Daily 10001 achieved by today's 50 infantry");
        var d1=store.Claim(1,1,10001);
        Need(d1 is {Applied:true,ScoreChange:2,ScoreAfter:2},"Daily 10001 claimed (+2 score)");
        Need(store.Claim(1,1,10001) is {Applied:false,Replayed:true},"Daily replay the same day pays nothing");
        Need(store.ClaimChest(1,1,6) is {Applied:false,Reason:"score-too-low"},"Chest 6 needs 20 points");
        foreach(var (key,kind,sub,amount) in new[]{("a","train-done",3L,50L),("b","train-done",2L,50L),("c","train-done",4L,50L),("d","harvest",1L,2000L),("e","upgrade-done",6L,1L),("f","research-done",101L,1L)})
            Sql("INSERT INTO local_quest_events VALUES(1,'quest-check-fixture',$1,$2,$3,$4,$5,$5)",key,kind,sub,amount,at);
        foreach(var id in new[]{10002,10003,10004,10013,10016,10017})Need(store.Claim(1,1,id).Applied,"Daily "+id+" claimed from journal events");
        s=store.Read(1,1);
        Need(s.Score==33 && s.Daily.All(q=>q.Id is not (10001 or 10002 or 10016)),"Score 33 after seven dailies");
        var t72=Item(1,72);food=Res(1,"food");
        Need(store.ClaimChest(1,1,6) is {Applied:true,ItemEventId:>0} && Item(1,72)==t72+1 && Res(1,"food")==food+10000,"Chest 6 (20 points) pays item 72 and resources");
        Need(store.ClaimChest(1,1,6) is {Applied:false,Replayed:true},"Chest replay pays nothing");
        Need(store.ClaimChest(1,1,7) is {Applied:false,Reason:"score-too-low"} && store.ClaimChest(1,1,11) is {Applied:false,Reason:"chest-not-offered"},"Chest 7 needs 40, chest 11 belongs to Hall 3");
        VerifyInventory(1,1);Need(true,"Inventory verifies after chest reward");
        clock.Now=day.AddDays(1);
        s=store.Read(1,1);
        Need(s.Score==0 && s.Chests.All(c=>!c.Claimed) && s.Daily.Any(q=>q is {Id:10001,Stat:1,CurrentParam:0}) && s.NextRefreshMs==s.Day*86_400_000+86_400_000,"Next UTC day: score, chests and dailies reset");
        Need(store.Claim(1,1,10001) is {Applied:false,Reason:"not-achieved"},"Previous day's training does not count");
        clock.Now=DateTimeOffset.UtcNow;

        // ---- Main chain with troop reward and unsupported conditions (character 2) ----
        Sql("INSERT INTO local_quest_events VALUES(2,'quest-check-fixture','fog','fog',0,1,$1,$1)",DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        Need(store.Claim(2,2,20001).Applied && store.Claim(2,2,18) is {Applied:true},"Fog journal event completes main quest 18");
        var archers=(long)Sql("SELECT unit_count FROM native_training_unit_stock WHERE character_id=2 AND unit_id=3")!;
        Need(store.Claim(2,2,301) is {Applied:true,TroopsChanged:true} &&
             (long)Sql("SELECT unit_count FROM native_training_unit_stock WHERE character_id=2 AND unit_id=3")! ==archers+500,"Main 301 (Archery Range) pays 500 T1 archers");
        s=store.Read(2,2);
        // local-combat-v1 serves condition 1 (AttackBarbarian); the block policy then uses quest 6936 (Scout, condition 22).
        var blocked=LocalCombatSettings.Current is null?6001:6936;
        Need(s.Strategic?.Id==1353 && !s.Normal.Any(q=>q.Id==blocked),"Block policy: next main 1353; unsupported quest "+blocked+" hidden");
        if(blocked!=6001)Need(s.Normal.Any(q=>q is {Id:6001,Stat:1,CurrentParam:0}) && store.Claim(2,2,6001) is {Applied:false,Reason:"not-achieved"},
            "local-combat-v1: barbarian quest 6001 offered, not yet achieved");
        Need(store.Claim(2,2,blocked) is {Applied:false,Reason:"unsupported-condition"},"Block policy: unsupported condition not claimable");
        using(var permissive=new LocalQuestStore(connection,LocalQuestRules.FromTables(n=>ruleInput.Table(n),settings with{AchieveUnsupported=true}),speedups,clock))
        {
            Need(permissive.Read(2,2).Normal.Any(q=>q is {Stat:2} && q.Id==blocked) && permissive.Claim(2,2,blocked).Applied,"Policy achieved: unsupported quest "+blocked+" claimable");
        }
        LocalQuestRules.Active=rules;

        // ---- Integration wave2: local troops, tavern and commander overlay (character 2, fixtures) ----
        using(var tx=db.BeginTransaction())
        {
            Rok.TrainingV105.LocalTroopTraining.Install(db,tx);
            using(var c=new NpgsqlCommand(LocalCommanderStore.SchemaSql,db,tx))c.ExecuteNonQuery();
            tx.Commit();
        }
        int Sum(LocalQuestSnapshot snap,int condition,long param1)=>snap.Normal.Concat(snap.Daily)
            .Where(v=>rules.Find(v.Id) is {} q && q.Condition==condition && q.Param1==param1).Sum(v=>(int)v.CurrentParam);
        var now2=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        s=store.Read(2,2);
        var gachaBefore=Sum(s,16,1);
        Sql("""INSERT INTO local_commander_ops(character_id,operation_key,operation,revision,settings_sha256,request,result,created_ms) VALUES(2,'quest-check-fixture-draw','tavern-draw','local-commanders-v1','fixture','{"Mode":1,"Type":2,"Times":3}'::jsonb,'{}'::jsonb,$1)""",now2);
        s=store.Read(2,2);
        Need(Sum(s,16,1)>gachaBefore && s.Normal.Concat(s.Daily).Any(v=>rules.Find(v.Id) is {Condition:16,Param1:1}),"Gacha (16): silver tavern draws of local-commanders-v1 count");
        var t2=rules.UnitTypes.Where(u=>u.Key>4 && u.Value==1).Min(u=>u.Key);
        var trainBefore=Sum(s,10,1);
        Sql("""INSERT INTO local_troop_training_jobs(account_id,character_id,building_id,unit_id,unit_count,food,wood,stone,gold,start_ms,due_ms,total_ms,state,rule_revision,rule_json,finished_ms) VALUES(2,2,'quest-check-fixture-barracks',$1,7,0,0,0,0,$2,$2+1,1,'claimed','quest-check-fixture','{}'::jsonb,$2+1)""",t2,now2);
        s=store.Read(2,2);
        Need(Sum(s,10,1)>trainBefore,"TroopTotal (10): claimed local-troops-v1 job of unit "+t2+" counts");
        var heroesBefore=s.Normal.Count(v=>rules.Find(v.Id) is {Condition:17} && v.Stat==2);
        Sql("""INSERT INTO local_commander_heroes(character_id,hero_id,revision,message,message_sha256,operation_key,updated_ms) VALUES(2,999001,1,'{"HeroId":999001,"Level":60,"Star":6}'::jsonb,'fixture','quest-check-fixture-hero',$1)""",now2);
        s=store.Read(2,2);
        Need(s.Normal.Count(v=>rules.Find(v.Id) is {Condition:17} && v.Stat==2)>heroesBefore,"HeroLevel (17): local_commander_heroes overlay counts");
        Sql("DELETE FROM local_commander_heroes WHERE character_id=2 AND hero_id=999001");

        // ---- Wire frames ----
        var protocol=new VersionedProtocolAdapter(input);
        var wire=new LocalQuestWire(protocol,store);
        string[] Names(byte[] bytes,out List<VersionedProtocolAdapter.GatewayFrame> frames)
        {
            frames=[];var offset=0;
            while(offset<bytes.Length)
            {
                if(!protocol.TryDecodeFrame(bytes.AsSpan(offset),out var frame,out var consumed) || frame is null || consumed<=0)throw new InvalidDataException("Undecodable quest frame");
                frames.Add(frame);offset+=consumed;
            }
            return frames.Select(f=>f.ApiName??"?").ToArray();
        }
        Need(wire.Progress((1,1)) is null,"No push before the first list request");
        var reply=wire.Handle(new(140,"ApiQuestListReq",new Dictionary<string,object?>()),(1,1));
        Need(Names(reply.Wire.Bytes,out var frames).SequenceEqual(new[]{"ApiCommAck","ApiQuestListNtf"}),"140 -> CommAck(OK) + ApiQuestListNtf");
        var listed=frames[1].Fields!;
        Need(listed["NormalQuests"] is IEnumerable normal && normal.Cast<object>().Count()==store.Read(1,1).Normal.Length &&
             listed["StrategicQuests"] is IReadOnlyDictionary<string,object?> strategic && strategic["Id"] is 18,"List carries side quests and main quest 18");
        Need(wire.Progress((1,1)) is null,"No push without change");
        Sql("UPDATE buildings SET level=3 WHERE character_id=1 AND id='local-city-wall'");
        Need(wire.Progress((1,1)) is { } push && Names(push,out _).Single() is "ApiQuestUpdateNtf" or "ApiQuestListNtf","Wall level change pushes quest progress");
        reply=wire.Handle(new(143,"ApiQuestGetRewardReq",new Dictionary<string,object?>{["Id"]=476}),(1,1));
        Need(Names(reply.Wire.Bytes,out frames).SequenceEqual(new[]{"ApiResourceNtf","ApiQuestUpdateNtf","ApiQuestListNtf","ApiCommAck"}) &&
             frames[3].Fields!["Code"] is 1,"143 Tavern claim -> ResourceNtf, QuestUpdateNtf(Complete), list, CommAck OK");
        reply=wire.Handle(new(143,"ApiQuestGetRewardReq",new Dictionary<string,object?>{["Id"]=476}),(1,1));
        Need(Names(reply.Wire.Bytes,out frames)[0]=="ApiCommAck" && frames[0].Fields!["Code"] is 8,"143 replay -> CommAck ApiForbid(8)");
        reply=wire.Handle(new(144,"ApiQuestChestRewardReq",new Dictionary<string,object?>{["ChestId"]=7}),(1,1));
        Need(Names(reply.Wire.Bytes,out frames)[0]=="ApiCommAck" && frames[0].Fields!["Code"] is 8,"144 chest without score -> CommAck 8");
        reply=wire.Handle(new(143,"ApiQuestGetRewardReq",new Dictionary<string,object?>{["Id"]="x"}),(1,1));
        Need(Names(reply.Wire.Bytes,out frames).Single()=="ApiCommAck" && frames[0].Fields!["Code"] is 4,"Malformed 143 -> BadParam(4)");
        VerifyInventory(1,1);VerifyInventory(2,2);Need(true,"Final inventory verification for both characters");
        // The runtime item pump (retained progression + continuation) delivers the reward items as ApiItemUpdateNtf events.
        var heroCodec=Rok.Persistence.NativeHeroDocumentCodec.FromRecoveredSchema(input,Path.Combine(landing,"data/native-power-catalog-20260927/tables.json"),retained);
        using(var progression=new Rok.Progression.NativeHeroXpTransactionStore(connection,heroCodec,codec,itemCatalog))
        {
            progression.AdmitRetainedReadOnlyHistory(retained);progression.Initialize();progression.AdmitRetainedItemContinuation(speedups.Inventory);
            long historical;using(var tx=db.BeginTransaction()){historical=speedups.Inventory.Verify(db,tx,1,1).HistoricalCursor;tx.Commit();}
            var heroes=(long)Sql("SELECT coalesce(max(id),0) FROM native_hero_outbox WHERE character_id=1")!;
            var batch=progression.ReadDeliveryAfter(1,1,new(historical,heroes));
            var keys=batch.Events.Where(e=>e.Items is not null).Select(e=>e.OperationKey).ToArray();
            Need(keys.Contains(LocalQuestStore.OperationKey(LocalQuestKind.Normal,6852,0,1)) &&
                 batch.Events.Single(e=>e.OperationKey==LocalQuestStore.OperationKey(LocalQuestKind.Normal,6852,0,1)).Items!.Items.Any(i=>i.Id==128),
                 "Item pump delivers quest reward events ("+keys.Length+" continuation events)");
        }

        var result=new{feature="local-quests-v1",nativeClientAccepted=false,checks,log,
            claims=(long)Sql("SELECT count(*) FROM local_quest_claims")!,events=(long)Sql("SELECT count(*) FROM local_quest_events")!};
        File.WriteAllText(Path.Combine(work,"result.json"),JsonSerializer.Serialize(result,new JsonSerializerOptions{WriteIndented=true}));
        Console.WriteLine("LOCAL_QUEST_CHECKS="+checks);
    }
    private static string Env(string name)=>Environment.GetEnvironmentVariable(name)??throw new InvalidDataException(name+" required");
}
