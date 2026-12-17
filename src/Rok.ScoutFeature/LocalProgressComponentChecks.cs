using System.Text.Json;
using Npgsql;
using Rok.Inventory;
using Rok.Persistence;
using Rok.PowerV131;
using Rok.Progression;
using Rok.ProtocolInputs;

// Real-database component checks for local-achievements-v1 and local-battle-pass-v1.
// They write only the disposable clone named by the receipt; no client or network.
public static class LocalProgressComponentChecks
{
    private sealed class Clock:TimeProvider
    {public DateTimeOffset Current=new(2026,10,7,12,0,0,TimeSpan.Zero);public override DateTimeOffset GetUtcNow()=>Current;}
    private static int _checks;
    private static void Check(bool value,string why){if(!value)throw new InvalidDataException("Progress check failed: "+why);_checks++;Console.WriteLine("ok "+_checks+" "+why);}
    private static List<VersionedProtocolAdapter.GatewayFrame> Frames(VersionedProtocolAdapter protocol,byte[] bytes)
    {
        var frames=new List<VersionedProtocolAdapter.GatewayFrame>();var at=0;
        while(at<bytes.Length)
        {
            if(!protocol.TryDecodeFrame(bytes.AsSpan(at),out var frame,out var used))throw new InvalidDataException("Incomplete server frame");
            frames.Add(frame!);at+=used;
        }
        return frames;
    }
    private static VersionedProtocolAdapter.GatewayFrame Request(VersionedProtocolAdapter protocol,string api,Dictionary<string,object?> fields)
    {
        var bytes=protocol.Frame(api,fields);
        if(!protocol.TryDecodeFrame(bytes,out var frame,out var used) || used!=bytes.Length)throw new InvalidDataException("Request roundtrip");
        return frame!;
    }
    private static object? Sql(string connection,string sql,params object[] args)
    {
        using var db=new NpgsqlConnection(connection);db.Open();using var c=new NpgsqlCommand(sql,db);
        foreach(var a in args)c.Parameters.AddWithValue(a);var v=c.ExecuteScalar();return v is DBNull?null:v;
    }
    private static long Resource(string connection,long character,string kind)=>(long)Sql(connection,"SELECT amount FROM resources WHERE character_id=$1 AND kind=$2",character,kind)!;
    private static int Code(VersionedProtocolAdapter.GatewayFrame f)=>Convert.ToInt32(f.Fields!["Code"]);
    private static IReadOnlyDictionary<string,object?>[] List(VersionedProtocolAdapter.GatewayFrame f,string name)=>
        ((List<object?>?)f.Fields!.GetValueOrDefault(name)??[]).Cast<IReadOnlyDictionary<string,object?>>().ToArray();

    // Achievements and battle pass without the item inventory: state queries, journal,
    // sticky completion, wall, task/daily/level/buy claims with resource loot, pay type
    // from fake payment rows, week unlock, season rollover, restart persistence.
    public static void Run(string receipt,string schema,string catalogue)
    {
        TrainingComponentChecks.ValidateRecoveryTarget(receipt,"native-feature");
        var connection=Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION")!;
        var rulesPath=Environment.GetEnvironmentVariable("ROK_LOCAL_GAME_RULES")??throw new InvalidDataException("ROK_LOCAL_GAME_RULES required");
        var rules=LocalProgressRules.Load(rulesPath)??throw new InvalidDataException("Progress sections required");
        Check(rules.Achievements is {Revision:"local-achievements-v1"} && rules.BattlePass is {Revision:"local-battle-pass-v1",Weeks:5},"configured own rule revisions");
        using(var off=JsonDocument.Parse("{\"clientBuild\":\"1.1.12.20\",\"revision\":\"local-game-v1\",\"buildings\":{\"admitAllOrdinaryRows\":true}}"))
            Check(!LocalProgressRules.FromRoot(off.RootElement,".").Enabled,"no sections keep both features off");
        var catalog=new LocalProgressCatalog(NewCharacterRules.CatalogueReader(catalogue));
        Check(catalog.Achievements.Count==734 && catalog.ScoreRewards.Count==76 && catalog.Greats.Count==15,"original achievement tables 734/76/15");
        Check(catalog.WeekQuests.Count==84 && catalog.SeasonQuests.Count==6 && catalog.Const("Lv_experience")==100 && catalog.Const("Top_level")==50,"original battle pass tables 84/6 and constants");
        Check(rules.BattlePass!.Ladder.Length==50 && rules.BattlePass.Ladder.SelectMany(l=>l.Pay.Append(l.Free)).OfType<LocalProgressLoot>().All(catalog.Admitted),"own 50-level ladder uses admitted resources/items only");
        var protocol=new VersionedProtocolAdapter(schema);
        var clock=new Clock();
        var power=new PowerSnapshot(1000,2000,3000,400);
        using var store=new LocalProgressStore(connection,rules,catalog,null,(_,_)=>power,clock);
        var wire=new LocalProgressWire(protocol,store);
        Check(Sql(connection,"SELECT count(*) FROM schema_revisions WHERE revision NOT BETWEEN 1 AND 18 AND revision NOT IN (1001,1002)") is 0L,"no schema_revisions row added");
        using(new LocalProgressStore(connection,rules,catalog,null,null,clock)){}
        Check(true,"table creation is idempotent");

        // ---- Achievements: state queries and sticky completion ----
        var hall=(int)Sql(connection,"SELECT level FROM buildings WHERE character_id=1 AND kind='city_hall'")!;
        var first=store.Achievements(1,1);
        Check(first.List.GetValueOrDefault(1)?.CurrentParam==hall && first.List[1].CompletedMs==0,"CT4 Bronze Age shows City Hall level "+hall);
        var troops=(long)Sql(connection,"SELECT ((SELECT coalesce(sum(unit_count),0) FROM armies WHERE character_id=1)+(SELECT coalesce(sum(unit_count),0) FROM native_training_unit_stock WHERE character_id=1))::bigint")!;
        Check(first.List.GetValueOrDefault(81)?.CurrentParam==troops,"CT3 total units from armies and stock = "+troops);
        Check(first.List.GetValueOrDefault(88)?.CurrentParam==6400 && first.List[46].CurrentParam==3000 && first.List[38].CurrentParam==2000,"CT8/9/10 power components");
        var lvl10=new LocalProgressCatalog.Achievement(9001,2,22,10,0,"",1,0,0);
        var facts=new LocalProgressFacts();facts.Heroes[14]=new(14,10,1,new Dictionary<int,int>{[33]=5});
        Check(store.AchievementParam(lvl10,facts,(_,_)=>0)==1 && store.AchievementParam(lvl10 with{Param1=11},facts,(_,_)=>0)==0,"CT22 commanders at level");
        Check(store.AchievementParam(new(9002,2,18,33,0,"14;",5,0,0),facts,(_,_)=>0)==5,"CT18 skill level of commander");
        Check(store.AchievementParam(new(9003,1,999,0,0,"",1,0,0),facts,(_,_)=>0) is null,"untracked condition type stays null");
        Sql(connection,"UPDATE buildings SET level=10 WHERE character_id=1 AND kind='city_hall'"); // fixture on the disposable clone
        clock.Current=clock.Current.AddMinutes(1);
        var second=store.Achievements(1,1);
        var completedAt=clock.Current.ToUnixTimeMilliseconds();
        Check(second.List[1].CompletedMs==completedAt && second.List[2].CompletedMs==completedAt && second.List.GetValueOrDefault(3)?.CompletedMs==0,"Hall 10 completes Bronze/Iron Age once at observation time (ms)");
        Check(second.Scores[1]>=15 && second.Scores[0]>=second.Scores[1],"type and total scores from completed rows");
        var update=wire.AchievementUpdate(second,first);
        Check(update is not null && List(Frames(protocol,update).Single(),"List").Any(e=>Convert.ToInt32(e["Id"])==2 && Convert.ToInt64(e["CompletedTime"])==completedAt),"ApiAchievementUpdateNtf carries the new completion");
        Check(wire.AchievementUpdate(second,second) is null,"no update without change");
        Sql(connection,"UPDATE buildings SET level=$1 WHERE character_id=1 AND kind='city_hall'",hall);
        clock.Current=clock.Current.AddMinutes(1);
        var third=store.Achievements(1,1);
        Check(third.List[2].CompletedMs==completedAt && third.List[2].CurrentParam==10,"completion is sticky after the level drops");
        var list=Frames(protocol,wire.Handle(Request(protocol,"ApiAchievementListReq",new()),1,1,false).Bytes).Single();
        Check(list.ApiName=="ApiAchievementListAck" && List(list,"List").Any(e=>Convert.ToInt32(e["Id"])==2 && Convert.ToInt64(e["CompletedTime"])==completedAt),"9101 answers ApiAchievementListAck 9102");
        var login=Frames(protocol,wire.AchievementLogin(third)).Single();
        Check(login.ApiName=="ApiAchievementLoginNtf" && Convert.ToInt32(login.Fields!["CanClaim"])==1,"9100 login reports claimable rewards");
        var king=Frames(protocol,wire.Handle(Request(protocol,"ApiKingAchievementListReq",new()),1,1,false).Bytes).Single();
        Check(king.ApiName=="ApiKingAchievementListAck" && king.Fields!["NoKingAchieve"] is true,"9107 no kingdom achievements");
        // Item rewards need the shared inventory; without it nothing is written.
        var claims=(long)Sql(connection,"SELECT count(*) FROM local_progress_v1_claims")!;
        var denied=wire.Handle(Request(protocol,"ApiClaimAchieveRewardReq",new(){["AchieveId"]=2}),1,1,true);
        Check(Code(Frames(protocol,denied.Bytes).Single())==8 && denied.Grant?.Reason=="item-rewards-not-deliverable" && (long)Sql(connection,"SELECT count(*) FROM local_progress_v1_claims")! ==claims,"item reward without inventory refused atomically");
        var notDone=wire.Handle(Request(protocol,"ApiClaimAchieveRewardReq",new(){["AchieveId"]=3}),1,1,true);
        Check(notDone.Grant?.Reason=="not-completed","incomplete achievement cannot be claimed");
        // Showcase wall.
        var wall=Frames(protocol,wire.Handle(Request(protocol,"ApiAddAchieveWallReq",new(){["AchieveId"]=2}),1,1,false).Bytes);
        Check(Code(wall[0])==1 && wall[1].ApiName=="ApiAchieveWallNtf" && List2(wall[1],"Achieves").SequenceEqual([2]),"9109 adds a completed achievement to the wall");
        Check(Code(Frames(protocol,wire.Handle(Request(protocol,"ApiAddAchieveWallReq",new(){["AchieveId"]=3}),1,1,false).Bytes)[0])==8,"incomplete achievement refused on the wall");
        var view=Frames(protocol,wire.Handle(Request(protocol,"ApiPlayerAchievementListReq",new(){["PlayerId"]=1000001L,["ViewerId"]=1000002L}),2,2,false).Bytes).Single();
        Check(view.ApiName=="ApiPlayerAchievementListAck" && List2(view,"AchieveWall").SequenceEqual([2]),"9105 shows another player's wall");
        Check(Code(Frames(protocol,wire.Handle(Request(protocol,"ApiDelAchieveWallReq",new(){["AchieveId"]=2}),1,1,false).Bytes)[0])==1 && store.Achievements(1,1).Wall.Length==0,"9110 removes it");
        // Journal: idempotent sources and counters.
        store.Journal.RecordLogin(1);store.Journal.RecordLogin(1);
        Check(store.Achievements(1,1).List.GetValueOrDefault(514)?.CurrentParam==1,"login days counted once per UTC day");
        Check(store.Journal.Record(new(1,LocalProgressKinds.CollectResource,1,700,"component:collect:1",clock.Current.ToUnixTimeMilliseconds())) &&
              !store.Journal.Record(new(1,LocalProgressKinds.CollectResource,1,700,"component:collect:1",clock.Current.ToUnixTimeMilliseconds())),"journal source keys are idempotent");
        Check(store.Achievements(1,1).List.GetValueOrDefault(53)?.CurrentParam>=700,"CT5 collected resources from the journal");
        var speedupView=store.Achievements(2,2);
        var speedups=(long)Sql(connection,"SELECT count(*) FROM native_item_continuations WHERE character_id=2 AND command->>'Kind' IN ($1,$2) AND (command->'Terms'->>'ReductionMs')::bigint>=1000",NativeBuildingSpeedups.UseKind,NativeBuildingSpeedups.CompletionKind)!;
        Check((long)Sql(connection,"SELECT count(*) FROM local_progress_v1_events WHERE character_id=2 AND kind='speedup-sec'")! ==speedups && speedups>0 && speedupView.List.GetValueOrDefault(24)?.CurrentParam==(long)Sql(connection,"SELECT coalesce(sum(amount),0)::bigint FROM local_progress_v1_events WHERE character_id=2 AND kind='speedup-sec'")!,"building speedup uses imported once each ("+speedups+")");

        // feature/battlepass-materials: barbarians, map gathering and daily activity are imported from their durable
        // source tables (where those exist on this clone) exactly once; repeating the import adds nothing.
        foreach(var who in new long[]{1,2})
        {
            store.Achievements(who,who);store.Achievements(who,who);
            long J(string kind,int? sub=null)=>(long)Sql(connection,"SELECT coalesce(sum(amount),0)::bigint FROM local_progress_v1_events WHERE character_id=$1 AND kind=$2 AND ($3::int IS NULL OR sub=$3)",who,kind,(object?)sub??DBNull.Value)!;
            bool Has(string table)=>Sql(connection,"SELECT to_regclass('public.'||$1) IS NOT NULL",table) is true;
            if(Has("local_combat_battles"))
                Check(J(LocalProgressKinds.BarbarianKill,1)==(long)Sql(connection,"SELECT count(*) FROM local_combat_battles WHERE character_id=$1 AND state='won'",who)!,
                    "character "+who+": barbarian-kill (sub 1) = won barbarian battles ("+J(LocalProgressKinds.BarbarianKill,1)+")");
            if(Has("local_marches"))
                Check(J(LocalProgressKinds.GatherResource)==(long)Sql(connection,"SELECT coalesce(sum(carried),0)::bigint FROM local_marches WHERE character_id=$1 AND purpose='gather' AND credited_ms IS NOT NULL AND carried>0",who)!,
                    "character "+who+": gather-res = credited gathering marches ("+J(LocalProgressKinds.GatherResource)+")");
            if(Has("local_quest_claims"))
                Check(J(LocalProgressKinds.DailyActivity)==(long)Sql(connection,"SELECT coalesce(sum(score),0)::bigint FROM local_quest_claims WHERE character_id=$1 AND quest_kind=3",who)!,
                    "character "+who+": daily-activity = claimed daily objective scores ("+J(LocalProgressKinds.DailyActivity)+")");
        }

        // ---- Battle pass ----
        var food=Resource(connection,1,"food");
        var pass=store.BattlePass(1,1)!;
        var perWeek=rules.BattlePass.Classifies.Length;
        Check(pass.SeasonId==1 && pass.Level==1 && pass.Exp==0 && pass.PayType==1 && pass.Week.Length==5*perWeek && pass.Season.Length==6,"season 1, level 1, free pass, 5 weeks and 6 season tasks");
        Check(pass.Week.Where(t=>t.GroupId==1).All(t=>t.Status!=LocalProgressStore.Locked) && pass.Week.Where(t=>t.GroupId>1).All(t=>t.Status==LocalProgressStore.Locked),"week 1 open, weeks 2-5 locked (-3)");
        var ntf=Frames(protocol,wire.Handle(Request(protocol,"ApiBattlePassReq",new()),1,1,false).Bytes);
        Check(ntf[0].ApiName=="ApiBattlePassNtf" && Code(ntf.Last())==1 && List(ntf[0],"RewardStatus").Length==50 && List(ntf[0],"Week").Length==5*perWeek,"9803 answers ApiBattlePassNtf 9801 with 50 levels");
        // local-mini-pass-v1: the Beginner pass Ntf rides on this loading step (client handlers are initialised by then).
        Check(!store.MiniPassEnabled || ntf.Count==3 && ntf[1].ApiName=="ApiMiniTaskNtf" && Convert.ToInt32(ntf[1].Fields!["Typ"])==11 &&
              Convert.ToInt64(((IReadOnlyDictionary<string,object?>)ntf[1].Fields!["Time"]!)["EndTime"])>clock.Current.ToUnixTimeMilliseconds(),
            "9803 also carries ApiMiniTaskNtf{Typ 11, EndTime in the future} before the CommAck");
        var wireGroups=List(ntf[0],"Week").GroupBy(t=>Convert.ToInt32(t["GroupID"])).ToDictionary(g=>g.Key,g=>g.ToArray());
        Check(wireGroups.Keys.Order().SequenceEqual(new[]{0,1,2,3,4}) && wireGroups[0].All(t=>Convert.ToInt64(t["TaskStatus"])!=LocalProgressStore.Locked) &&
              wireGroups.Where(g=>g.Key>0).SelectMany(g=>g.Value).All(t=>Convert.ToInt64(t["TaskStatus"])==LocalProgressStore.Locked),
              "week GroupID on the wire is 0-based (BattlePassHandler m_aaMissionWeek[GroupID+1]): week 1 = GroupID 0 open");
        var time=(IReadOnlyDictionary<string,object?>)ntf[0].Fields!["Time"]!;
        Check(Convert.ToInt64(time["StartTime"])==pass.StartMs && Convert.ToInt64(time["EndTime"])-pass.StartMs==35L*86_400_000,"season time in ms, 35 days");
        // Week 1 task "train infantry" (tier 1, classify 3) from the journal.
        var train=catalog.WeekQuests[1003];
        store.Journal.Record(new(1,LocalProgressKinds.TrainUnits,1,train.Require,"component:train:1",clock.Current.ToUnixTimeMilliseconds()));
        var before=store.BattlePass(1,1)!;
        Check(before.Week.Single(t=>t.TaskId==1003 && t.GroupId==1).Status==LocalProgressStore.Finished,"trained infantry finishes task 1003 (-1)");
        var push=wire.PassTaskUpdate(before,pass);
        Check(push is not null && List(Frames(protocol,push).Single(),"List").Any(t=>Convert.ToInt32(t["TaskID"])==1003 && Convert.ToInt64(t["TaskStatus"])==-1),"ApiBattlePassTaskListNtf pushes the finished task");
        var taskClaim=Frames(protocol,wire.Handle(Request(protocol,"ApiBattlePassGetTaskRewardReq",new(){["TaskType"]=1,["TaskID"]=1003,["GroupID"]=0}),1,1,true).Bytes);
        Check(taskClaim[0].ApiName=="ApiBattlePassTaskListNtf" && Convert.ToInt64(List(taskClaim[0],"List").Single()["TaskStatus"])==-2 && taskClaim[1].ApiName=="ApiBattlePassNtf" && Code(taskClaim[2])==1,"9804 claims: task -2, pass update, ack");
        var afterTask=store.BattlePass(1,1)!;
        Check(afterTask.Exp==train.Score && afterTask.LevelExp==train.Score,"task score "+train.Score+" added as experience");
        Check(Code(Frames(protocol,wire.Handle(Request(protocol,"ApiBattlePassGetTaskRewardReq",new(){["TaskType"]=1,["TaskID"]=1003,["GroupID"]=0}),1,1,true).Bytes).Single())==8,"second task claim refused");
        Check(Code(Frames(protocol,wire.Handle(Request(protocol,"ApiBattlePassGetTaskRewardReq",new(){["TaskType"]=1,["TaskID"]=1004,["GroupID"]=0}),1,1,true).Bytes).Single())==8,"unfinished task refused");
        // Daily experience once per UTC day.
        var daily=Frames(protocol,wire.Handle(Request(protocol,"ApiBattlePassDailyExpReq",new()),1,1,true).Bytes);
        Check(daily[0].ApiName=="ApiBattlePassNtf" && Code(daily[1])==1 && store.BattlePass(1,1)!.Exp==train.Score+50 && store.BattlePass(1,1)!.DailyStatus==2,"9807 daily +50 experience, status claimed");
        Check(Code(Frames(protocol,wire.Handle(Request(protocol,"ApiBattlePassDailyExpReq",new()),1,1,true).Bytes).Single())==8,"daily experience once per day");
        // Level 1 free reward (resources) exactly once.
        var level1=rules.BattlePass.Ladder[0].Free!;
        var reward=wire.Handle(Request(protocol,"ApiBattlePassGetLevelRewardReq",new(){["Level"]=1,["RewardType"]=1}),1,1,false);
        var rewardAck=Frames(protocol,reward.Bytes).Single();
        Check(reward.Grant is {Success:true} && rewardAck.ApiName=="ApiBattlePassGetLevelRewardAck" && List(rewardAck,"RewardStatusList").Single()["FreeGet"] is true,"9802 level 1 free reward -> ApiBattlePassGetLevelRewardAck 9808");
        Check(level1.Type==1 && Resource(connection,1,"food")==food+level1.Value,"level 1 free resources credited once");
        Check(Frames(protocol,wire.Resources(reward.Grant!)).Single().ApiName=="ApiResourceNtf","resource notification for the socket");
        Check(wire.Handle(Request(protocol,"ApiBattlePassGetLevelRewardReq",new(){["Level"]=1,["RewardType"]=1}),1,1,false).Grant?.Reason=="nothing-to-claim" && Resource(connection,1,"food")==food+level1.Value,"repeated level claim pays nothing");
        Check(wire.Handle(Request(protocol,"ApiBattlePassGetLevelRewardReq",new(){["Level"]=1,["RewardType"]=2}),1,1,false).Grant?.Reason=="nothing-to-claim","pay rewards need a paid pass");
        Check(wire.Handle(Request(protocol,"ApiBattlePassGetLevelRewardReq",new(){["Level"]=2,["RewardType"]=1}),1,1,false).Grant?.Reason=="level-not-reached","level 2 not reached");
        // Paid pass through a local-fake-payment-v1 purchase row (the shop path writes this row).
        using(var db=new NpgsqlConnection(connection))
        {
            db.Open();using var tx=db.BeginTransaction();
            Rok.CityUpgradeV286.CityUpgradeStore.EnsureFakePaymentTable(db,tx);
            using(var c=new NpgsqlCommand("INSERT INTO local_fake_payment_v1_purchases(account_id,character_id,operation_key,package_id,api,revision,terms,terms_sha256,created_ms) VALUES(1,1,$1,19091003,2137,'local-fake-payment-v1','{}'::jsonb,$2,$3)",db,tx))
            {c.Parameters.AddWithValue(Guid.NewGuid().ToString("N"));c.Parameters.AddWithValue(new string('0',64));c.Parameters.AddWithValue(clock.Current.ToUnixTimeMilliseconds());c.ExecuteNonQuery();}
            tx.Commit();
        }
        var paid=store.BattlePass(1,1)!;
        Check(paid.PayType==3 && paid.Exp==train.Score+50+1000 && paid.Level==11,"high pass package 19091003 -> PayType 3 and +10 levels");
        Check(Convert.ToInt32(Frames(protocol,wire.PassNtf(paid)).Single().Fields!["PayType"])==3,"ApiBattlePassNtf PayType 3");
        // Buying levels with gems (own rule) and its refusal without gems.
        var gems=Resource(connection,1,"gems");
        Sql(connection,"UPDATE resources SET amount=$1 WHERE character_id=1 AND kind='gems'",1500L);
        var buy=Frames(protocol,wire.Handle(Request(protocol,"ApiBattlePassUpgradeReq",new(){["level"]=2}),1,1,true).Bytes);
        Check(buy[0].ApiName=="ApiBattlePassNtf" && Code(buy[1])==1 && Resource(connection,1,"gems")==0 && store.BattlePass(1,1)!.Level==13,"9806 buys 2 levels for 2x750 gems");
        Check(Code(Frames(protocol,wire.Handle(Request(protocol,"ApiBattlePassUpgradeReq",new(){["level"]=1}),1,1,true).Bytes).Single())==110 && store.BattlePass(1,1)!.Level==13,"too few gems -> code 110, unchanged");
        Sql(connection,"UPDATE resources SET amount=$1 WHERE character_id=1 AND kind='gems'",gems);
        // Items without inventory: the whole claim is refused, nothing written.
        var claimRows=(long)Sql(connection,"SELECT count(*) FROM local_progress_v1_claims WHERE character_id=1")!;
        var all=wire.Handle(Request(protocol,"ApiBattlePassGetLevelRewardReq",new(){["Level"]=0,["RewardType"]=0}),1,1,true);
        Check(all.Grant?.Reason=="item-rewards-not-deliverable" && (long)Sql(connection,"SELECT count(*) FROM local_progress_v1_claims WHERE character_id=1")! ==claimRows,"claim-all with items refused atomically without inventory");
        // Power gain counts from the first observation of the week.
        power=power with{BuildingPower=power.BuildingPower+5000};
        var gained=store.BattlePass(1,1)!;
        Check(true,"power gain task tracked: "+string.Join(",",gained.Week.Where(t=>catalog.WeekQuests[t.TaskId].ConditionType==47 && t.GroupId==1).Select(t=>t.Progress)));
        Check(gained.Week.Where(t=>catalog.WeekQuests[t.TaskId].ConditionType==47 && t.GroupId==1).All(t=>t.Progress==5000),"CT47 power increase since week start = 5000");
        // Next day and next week.
        clock.Current=clock.Current.AddDays(1);
        Check(store.BattlePass(1,1)!.DailyStatus==1,"daily experience claimable again the next UTC day");
        clock.Current=clock.Current.AddDays(6);
        Check(store.BattlePass(1,1)!.Week.Where(t=>t.GroupId==2).All(t=>t.Status!=LocalProgressStore.Locked),"week 2 unlocks after 7 days");
        // Restart persistence.
        using(var restarted=new LocalProgressStore(connection,rules,catalog,null,(_,_)=>power,clock))
        {
            var again=restarted.BattlePass(1,1)!;
            Check(again.Level==13 && again.Levels[0].FreeGet && again.Week.Single(t=>t.TaskId==1003 && t.GroupId==1).Status==LocalProgressStore.Claimed,"restart keeps level, claimed rewards and tasks");
            Check(restarted.Achievements(1,1).List[2].CompletedMs==completedAt,"restart keeps achievement completion time");
        }
        // Season rollover: new season starts at level 1 with free pass.
        clock.Current=new DateTimeOffset(2026,11,10,12,0,0,TimeSpan.Zero);
        var next=store.BattlePass(1,1)!;
        Check(next.SeasonId==2 && next.Level==1 && next.Exp==0 && next.PayType==1 && !next.Levels[0].FreeGet,"season 2 after 35 days: fresh level, pass and rewards");
        Check(store.BattlePass(2,2) is {Level:1},"other player has an independent pass");
        try{store.BattlePass(1,2);Check(false,"foreign character refused");}catch(UnauthorizedAccessException){Check(true,"foreign character refused");}
        // ---- local-mini-pass-v1: Beginner pass (mini task type 11); character 2 (character 1 started its pass at the 9803 check) ----
        if(store.MiniPassEnabled)
        {
            var mini=store.MiniPass(2,2)!;
            Check(mini is {Typ:11,Level:>=1} && mini.Levels.Length==15 && mini.Levels.Select(l=>l.Level).SequenceEqual(Enumerable.Range(1,15)) && mini.Levels.All(l=>l.Free is not null && catalog.Admitted(l.Free)) &&
                  mini.EndMs-mini.StartMs==7*86_400_000L,"Beginner pass: levels 1..15 contiguous with admitted free loot, 7-day season");
            var miniFrames=Frames(protocol,wire.Handle(Request(protocol,"ApiMiniTaskReq",new(){["Typ"]=11}),2,2,true).Bytes);
            Check(miniFrames.Select(f=>f.ApiName).SequenceEqual(new[]{"ApiMiniTaskNtf","ApiCommAck"}) && Convert.ToInt32(miniFrames[0].Fields!["Typ"])==11 && Code(miniFrames[1])==1 &&
                  List(miniFrames[0],"RewardStatus").Length==15,"9853 -> ApiMiniTaskNtf{Typ 11, 15 levels} + CommAck(9853, OK)");
            var foodBefore=Resource(connection,2,"food");
            var miniClaim=wire.Handle(Request(protocol,"ApiMiniTaskGetLevelRewardReq",new(){["Typ"]=11,["Level"]=1,["RewardType"]=1}),2,2,true);
            var claimFrames=Frames(protocol,miniClaim.Bytes);
            Check(miniClaim.Grant is {Success:true} && claimFrames.Single().ApiName=="ApiMiniTaskGetLevelRewardAck" &&
                  List(claimFrames[0],"RewardStatusList").Single() is var st && Convert.ToInt32(st["Level"])==1 && st["FreeGet"] is true &&
                  Resource(connection,2,"food")==foodBefore+LocalProgressStore.MiniLadder[0].Value,"9852 level 1: free loot (food "+LocalProgressStore.MiniLadder[0].Value+") paid once, MiniTaskGetLevelRewardAck");
            Check(Code(Frames(protocol,wire.Handle(Request(protocol,"ApiMiniTaskGetLevelRewardReq",new(){["Typ"]=11,["Level"]=1,["RewardType"]=1}),2,2,true).Bytes).Single())==8,
                "9852 level 1 again -> 8");
            Check(mini.Level<15 && Code(Frames(protocol,wire.Handle(Request(protocol,"ApiMiniTaskGetLevelRewardReq",new(){["Typ"]=11,["Level"]=15,["RewardType"]=1}),2,2,true).Bytes).Single())==8,
                "9852 level 15 not reached -> 8");
            Check(Code(Frames(protocol,wire.Handle(Request(protocol,"ApiMiniTaskTriggerReq",new(){["CondTyp"]=1,["Times"]=1}),2,2,true).Bytes).Single())==1,"9864 -> CommAck OK");
            Check(wire.MiniNtf(store.MiniPass(2,2)!) is { Length:>0 } && store.MiniPass(2,2)!.Levels[0].FreeGet,"claimed level stays claimed in the pass view");
            clock.Current=clock.Current.AddDays(8);
            Check(store.MiniPass(2,2) is null && Frames(protocol,wire.Handle(Request(protocol,"ApiMiniTaskReq",new(){["Typ"]=11}),2,2,true).Bytes).Single() is var ended && Code(ended)==1,
                "after 7 days the Beginner pass ends (no Ntf, 9853 only CommAck)");
        }
        else Console.WriteLine("note: miniPass section off in the checked rules");
        Console.WriteLine($"LOCAL_PROGRESS_CHECKS={_checks}");
    }
    private static int[] List2(VersionedProtocolAdapter.GatewayFrame f,string name)=>((List<object?>?)f.Fields!.GetValueOrDefault(name)??[]).Select(v=>Convert.ToInt32(v)).ToArray();

    // Item rewards through the shared inventory continuation (retained roles 1/2).
    public static void RunInventory(VerifiedNativeProtocolInput input,RecoveredNativeRules recovered,string catalogue)
    {
        var connection=Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION")!;
        var root=Environment.GetEnvironmentVariable("ROK_LANDING_ROOT")!;
        var test=Environment.GetEnvironmentVariable("ROK_RETAINED_TEST_ROOT")!;
        var itemCatalog=Path.Combine(root,"data/native-hero-experience-catalog-20260927/tables.json");
        var heroCatalog=Path.Combine(root,"data/native-power-catalog-20260927/tables.json");
        var retained=VerifiedRestoredDocuments.Load(Path.Combine(test,"features/scout-exploration/20261002T094651681779Z-source/after-sql.json"));
        var codec=NativeItemDocumentCodec.FromRecoveredSchema(input,itemCatalog,retained);
        var trainingCountHistory=Environment.GetEnvironmentVariable("ROK_TRAINING_COUNT_DDL") is string ddl && Environment.GetEnvironmentVariable("ROK_TRAINING_COUNT_EXPRESSION") is string expression
            ?VerifiedNativeTrainingCountHistoryAdmission.FromCoordinatorPins(ddl,expression):null;
        var speedups=NativeBuildingSpeedups.FromConfiguration(Environment.GetEnvironmentVariable("ROK_RECOVERY_RULE_EXTENSIONS"),codec,retained,itemCatalog,recovered.CityUpgrades,recovered.Input,trainingCountHistory)
            ??throw new InvalidDataException("Configured inventory rules required");
        var hero=NativeHeroDocumentCodec.FromRecoveredSchema(input,heroCatalog,retained);
        using var progression=new NativeHeroXpTransactionStore(connection,hero,codec,itemCatalog);
        progression.AdmitRetainedReadOnlyHistory(retained);progression.Initialize();progression.AdmitRetainedItemContinuation(speedups.Inventory);
        var protocol=new VersionedProtocolAdapter(input);
        var rules=LocalProgressRules.Load(Environment.GetEnvironmentVariable("ROK_LOCAL_GAME_RULES"))??throw new InvalidDataException("Progress rules required");
        var catalog=new LocalProgressCatalog(NewCharacterRules.CatalogueReader(catalogue));
        // Inventory writes need a real clock: later continuations must not precede earlier ones.
        var clock=new Clock{Current=DateTimeOffset.UtcNow};
        using var store=new LocalProgressStore(connection,rules,catalog,speedups.Inventory,null,clock);
        var wire=new LocalProgressWire(protocol,store);
        Check(store.ItemRewardsEnabled,"item rewards use the shared inventory");
        void Verify(long character){using var db=new NpgsqlConnection(connection);db.Open();using var tx=db.BeginTransaction();speedups.Inventory.Verify(db,tx,character,character);tx.Rollback();}
        long Item(long character,int id)=>Sql(connection,"SELECT item_count FROM native_item_state WHERE character_id=$1 AND item_id=$2",character,id) is long count?count:0;
        foreach(var character in new long[]{1,2})
        {
            Verify(character);Check(true,"inventory baseline verifies for character "+character);
            var boot=progression.ReadBootstrap(character,character);
            // Fixture on the disposable clone: completions worth >=100 type-1 score.
            using(var db=new NpgsqlConnection(connection))
            {
                db.Open();
                var fixture=new List<int>();long points=0;
                foreach(var a in catalog.Achievements.Values.Where(a=>a.Type==1).OrderBy(a=>a.Id)){if(points>=100)break;fixture.Add(a.Id);points+=a.Score;}
                foreach(var id in fixture.Append(2).Distinct())
                    using(var c=new NpgsqlCommand("INSERT INTO local_achievement_v1_completed(character_id,achievement_id,completed_ms) VALUES($1,$2,$3) ON CONFLICT DO NOTHING",db))
                    {c.Parameters.AddWithValue(character);c.Parameters.AddWithValue(id);c.Parameters.AddWithValue(clock.Current.ToUnixTimeMilliseconds());c.ExecuteNonQuery();}
            }
            var newer=catalog.Reward(catalog.Achievements[2].NewerReward).Single();
            var beforeNewer=Item(character,newer.SubType);
            var claim=wire.Handle(Request(protocol,"ApiClaimAchieveRewardReq",new(){["AchieveId"]=2}),character,character,true);
            Check(claim.Grant is {Success:true,ItemEventId:>0} && Code(Frames(protocol,claim.Bytes).Single())==1 && Item(character,newer.SubType)==beforeNewer+newer.Value,"9113 achievement reward item "+newer.SubType+" granted once for character "+character);
            Verify(character);Check(true,"inventory replays the progress reward rule for character "+character);
            var delivery=progression.ReadDeliveryAfter(character,character,boot.Cursor);
            Check(delivery.Events.Any(e=>e.Items is not null && e.Items.Items.Any(i=>i.Id==newer.SubType && i.Count==beforeNewer+newer.Value)),"client item delivery carries the new count");
            var replay=wire.Handle(Request(protocol,"ApiClaimAchieveRewardReq",new(){["AchieveId"]=2}),character,character,true);
            Check(replay.Grant?.Reason=="already-claimed" && Item(character,newer.SubType)==beforeNewer+newer.Value,"replayed achievement claim pays nothing");
            Check(store.Achievements(character,character).List[2].RewardClaimed,"OpenedReward set after the claim");
            var chest=catalog.ScoreRewards[9];var chestLoot=catalog.Reward(chest.RewardId).Single();var beforeChest=Item(character,chestLoot.SubType);
            var score=wire.Handle(Request(protocol,"ApiClaimAchievementRewardReq",new(){["RewardId"]=9}),character,character,true);
            Check(score.Grant is {Success:true} && Item(character,chestLoot.SubType)==beforeChest+chestLoot.Value,"9103 score chest 9 (type 1, 100 points) once");
            Check(wire.Handle(Request(protocol,"ApiClaimAchievementRewardReq",new(){["RewardId"]=9}),character,character,true).Grant?.Reason=="already-claimed","score chest once only");
            Check(wire.Handle(Request(protocol,"ApiClaimAchievementRewardReq",new(){["RewardId"]=15}),character,character,true).Grant?.Reason=="score-too-low","score chest 15 needs 1000 points");
            Check(store.Achievements(character,character).OpenedRewards.Contains(9),"OpenedRewards lists chest 9");
            // Battle pass: claim all free rewards up to the level (resources and items, one continuation).
            store.Journal.Record(new(character,LocalProgressKinds.TrainUnits,1,catalog.WeekQuests[1003].Require,"component-inventory:train",clock.Current.ToUnixTimeMilliseconds()));
            Check(store.ClaimPassTask(character,character,1,1003,1).Success,"task experience for character "+character);
            store.Journal.Record(new(character,LocalProgressKinds.TrainUnits,2,catalog.WeekQuests[1005].Require,"component-inventory:train2",clock.Current.ToUnixTimeMilliseconds()));
            Check(store.ClaimPassTask(character,character,1,1005,1).Success,"second task experience");
            Check(store.ClaimPassDaily(character,character).Success,"daily experience");
            var bp=store.BattlePass(character,character)!;
            var expected=rules.BattlePass!.Ladder.Where(l=>l.Level<=bp.Level).Select(l=>l.Free).OfType<LocalProgressLoot>().Where(l=>l.Type==2).GroupBy(l=>l.SubType).ToDictionary(g=>g.Key,g=>g.Sum(l=>l.Value));
            var beforeItems=expected.Keys.ToDictionary(k=>k,k=>Item(character,k));
            var levels=wire.Handle(Request(protocol,"ApiBattlePassGetLevelRewardReq",new(){["Level"]=0,["RewardType"]=1}),character,character,true);
            Check(levels.Grant is {Success:true} && Frames(protocol,levels.Bytes).Single().ApiName=="ApiBattlePassGetLevelRewardAck" && expected.All(p=>Item(character,p.Key)==beforeItems[p.Key]+p.Value),"9802 claim-all free rewards up to level "+bp.Level+" incl. items");
            Verify(character);Check(true,"inventory verifies after the pass claim");
            Check(wire.Handle(Request(protocol,"ApiBattlePassGetLevelRewardReq",new(){["Level"]=0,["RewardType"]=1}),character,character,true).Grant?.Reason=="nothing-to-claim","claim-all twice pays nothing");
        }
        Console.WriteLine($"LOCAL_PROGRESS_INVENTORY_CHECKS={_checks}");
    }
}
