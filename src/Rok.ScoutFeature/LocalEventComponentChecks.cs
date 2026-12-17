using System.Text.Json;
using Npgsql;

// Real-database component checks for WP-X, E0/E1/E2/E4 (local-events-v1). They
// write only the disposable clone named by the receipt; no client or network.
public static class LocalEventComponentChecks
{
    private sealed class Clock:TimeProvider
    {public DateTimeOffset Current=DateTimeOffset.UtcNow;public override DateTimeOffset GetUtcNow()=>Current;}
    private static int _checks;
    private static void Check(bool value,string why){if(!value)throw new InvalidDataException("Event check failed: "+why);_checks++;Console.WriteLine("ok "+why);}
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
    private static long Res(string connection,long character,string kind)=>(long)Sql(connection,"SELECT amount FROM resources WHERE character_id=$1 AND kind=$2",character,kind)!;
    private static IReadOnlyDictionary<string,object?> D(object? v)=>(IReadOnlyDictionary<string,object?>)v!;
    // Decoded frames carry List<object?>, EventX built in memory object[].
    private static List<IReadOnlyDictionary<string,object?>> L(object? v)=>v is System.Collections.IEnumerable e and not string?e.Cast<IReadOnlyDictionary<string,object?>>().ToList():[];
    private static long N(object? v)=>Convert.ToInt64(v,System.Globalization.CultureInfo.InvariantCulture);
    private static byte[] All(LocalEventReply r)=>r.Head.Concat(r.Tail).ToArray();

    public static void Run(string receipt,string schema,string catalogue,string rulesPath)
    {
        TrainingComponentChecks.ValidateRecoveryTarget(receipt,"native-feature");
        var connection=Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION")!;
        var protocol=new VersionedProtocolAdapter(schema);
        var settings=LocalEventSettings.Load(rulesPath)??throw new InvalidDataException("events section required");
        Check(settings.Revision=="local-events-v1" && settings.ProgressBus && File.Exists(settings.CatalogPath),"events switch and catalogue path from local-game-rules.json");
        var off=Path.Combine(Path.GetTempPath(),"rok-events-off-"+Guid.NewGuid().ToString("N")+".json");
        File.WriteAllText(off,"{\"clientBuild\":\"1.1.12.20\",\"revision\":\"local-game-v1\",\"buildings\":{\"admitAllOrdinaryRows\":true}}");
        try{Check(LocalEventSettings.Load(off) is null,"no events section keeps the feature off");}finally{File.Delete(off);}

        // ---- WP-X granter and reset scheduler ----------------------------------------------------
        var (items,tiers,groups)=LocalEventCatalog.OriginalTables(catalogue);
        Check(items.Contains(34) && items.Contains(165) && tiers[1]==1 && tiers[17]==5 && tiers[25]==5,"original items_items and training_Training tiers loaded");
        Check(groups[3201].Length==5 && groups[3201][0]==new LocalLoot(2,72,3) && groups[3201].Count(l=>l.Type==1)==4,"original rewards_Rewards group 3201 (3x 72, four resources)");
        var clock=new Clock();
        var rewards=new LocalRewardGranter(connection,items.Contains,null,clock);
        using(new LocalRewardGranter(connection,items.Contains,null,clock)){}
        Check(true,"ledger table creation is idempotent");
        Check(Sql(connection,"SELECT count(*) FROM schema_revisions WHERE revision NOT BETWEEN 1 AND 18 AND revision NOT IN (1001,1002)") is 0L,"no schema_revisions row added");
        var bus=new LocalProgressBus(connection,tiers,clock);
        Check(LocalProgressBus.Enabled,"progress bus installed");
        var food1=Res(connection,1,"food");var gems1=Res(connection,1,"gems");
        var g=rewards.Grant(1,1,"component","k1",[new(1,1,1234),new(1,5,7)]);
        Check(g.Success && !g.Replayed && Res(connection,1,"food")==food1+1234 && Res(connection,1,"gems")==gems1+7,"grant books resources exactly");
        var again=rewards.Grant(1,1,"component","k1",[new(1,1,1234)]);
        Check(again.Success && again.Replayed && Res(connection,1,"food")==food1+1234,"same source/key pays nothing twice");
        var poor=rewards.Grant(1,1,"component","k2",[new(1,2,1)],[new LocalLoot(1,5,checked(gems1+100_000_000))]);
        Check(!poor.Success && poor.Reason=="gems-not-enough" && !rewards.Exists(1,"component","k2"),"insufficient cost rolls back");
        var itemNoInv=rewards.Grant(1,1,"component","k3",[new(2,34,1)]);
        Check(!itemNoInv.Success && itemNoInv.Reason=="item-rewards-not-admitted","items need the shared inventory continuation");
        Check(!rewards.Admitted(new(2,999999,1)) && !rewards.Admitted(new(3,1,1)) && !rewards.Admitted(new(1,5,0)),"non-original loot refused");
        var denied=rewards.Grant(1,1,"component","k4",[new(1,1,5)],null,(_,_)=>throw new LocalRewardDenied("nope"));
        Check(!denied.Success && denied.Reason=="nope" && !rewards.Exists(1,"component","k4"),"in-transaction denial books nothing");
        try{rewards.Grant(2,1,"component","k5",[new(1,1,1)]);Check(false,"foreign booking");}catch(UnauthorizedAccessException){Check(true,"foreign account cannot book for a character");}
        var spend=rewards.Grant(1,1,"component","k6",[],[new LocalLoot(1,5,3)]);
        Check(spend.Success && (long)Sql(connection,"SELECT coalesce(sum(amount),0)::bigint FROM local_progress_events WHERE character_id=1 AND kind='gems_spent' AND source='local_reward_ledger' AND source_key=$1",spend.LedgerId.ToString())! ==3,"gem cost is recorded on the progress bus");
        var reset=new LocalResetClock(3600,DayOfWeek.Monday);
        var t0=DateTimeOffset.Parse("2026-10-07T00:30:00Z").ToUnixTimeMilliseconds(); // Wednesday
        Check(reset.DayKey(t0)!=reset.DayKey(t0+3_600_000) && reset.NextDayResetMs(t0)==DateTimeOffset.Parse("2026-10-07T01:00:00Z").ToUnixTimeMilliseconds(),"daily reset at configured offset");
        Check(reset.NextWeekResetMs(t0)==DateTimeOffset.Parse("2026-10-12T01:00:00Z").ToUnixTimeMilliseconds(),"weekly reset on Monday at the offset");

        // ---- E2 bus ---------------------------------------------------------------------------
        bus.Record(1,"gather",500,"component","g1",subType:1);bus.Record(1,"gather",500,"component","g1",subType:1);
        Check((long)Sql(connection,"SELECT count(*) FROM local_progress_events WHERE source='component' AND source_key='g1'")! ==1,"bus records a fact once per source key");
        var collected=bus.Collect();bus.Collect();
        Check((long)Sql(connection,"SELECT count(*) FROM local_progress_events WHERE source<>'component' AND source<>'local_reward_ledger' AND occurred_ms<$1",bus.InstalledMs)! ==0,"collector ignores history before installation");
        Console.WriteLine("collected facts: "+collected);
        var nowMs=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();long trainExtra=0;
        using(var db=new NpgsqlConnection(connection)){db.Open();using var tx=db.BeginTransaction();Rok.TrainingV105.LocalTroopTraining.Install(db,tx);tx.Commit();} // the troops store's own DDL
        if(Sql(connection,"SELECT to_regclass('public.local_troop_training_jobs') IS NOT NULL") is true)
        {
            var job=(long)Sql(connection,"INSERT INTO local_troop_training_jobs(account_id,character_id,building_id,unit_id,from_unit_id,unit_count,food,wood,stone,gold,start_ms,due_ms,total_ms,state,rule_revision,rule_json,finished_ms) VALUES(1,1,'component-barracks',17,13,3,0,0,0,0,$1,$2,1000,'claimed','component','{}'::jsonb,$2) RETURNING id",nowMs-1000,nowMs)!;
            bus.Collect(1);bus.Collect(1);
            trainExtra=(20-8)*3; // stage 1 points of this job
            Check(Sql(connection,"SELECT amount*100+level*10+from_level FROM local_progress_events WHERE source='local_troop_training_jobs' AND source_key=$1 AND kind='train' AND sub_type=17",job.ToString()) is 354L,"collector imports a claimed training job once (3 x T5 from T4)");
        }
        else Console.WriteLine("skip: local_troop_training_jobs absent in this clone");
        if(Sql(connection,"SELECT to_regclass('public.local_resource_production_v1_reaps') IS NOT NULL") is true)
        {
            var reap=(long)Sql(connection,"INSERT INTO local_resource_production_v1_reaps(character_id,building_id,kind,amount,numerator_before,numerator_after,reaped_ms,rule_revision) VALUES(1,'component-farm','wood',7,25200000,0,$1,'component') RETURNING id",nowMs)!;
            bus.Collect();
            Check(Sql(connection,"SELECT amount FROM local_progress_events WHERE source='local_resource_production_v1_reaps' AND source_key=$1 AND kind='collect' AND sub_type=2",reap.ToString()) is 7L,"collector imports a city harvest");
        }
        else Console.WriteLine("skip: local_resource_production_v1_reaps absent in this clone");
        LocalProgressBus.Disable();
        using(var db=new NpgsqlConnection(connection)){db.Open();using var tx=db.BeginTransaction();LocalProgressBus.Record(db,tx,1,"gems_spent",9,"component","off");tx.Commit();}
        Check(Sql(connection,"SELECT count(*) FROM local_progress_events WHERE source_key='off'") is 0L,"disabled bus records nothing (other features unchanged)");
        bus=new LocalProgressBus(connection,tiers,clock);

        // ---- E0 catalogue and list -----------------------------------------------------------------
        try{LocalEventCatalog.Load(settings.CatalogPath,rewards.Admitted);Check(false,"reward groups need the original table");}
        catch(InvalidDataException e) when(e.Message.Contains("rewards_Rewards")){Check(true,"catalogue with {reward} entries refused without rewards_Rewards");}
        var catalog=LocalEventCatalog.Load(settings.CatalogPath,rewards.Admitted,groups);
        // local-event-gacha-v1 pages ("g-" ids) are checked by LocalEventGachaComponentChecks; these checks cover the base calendar.
        Check(catalog.Revision=="local-events-v2" && catalog.Events.Count(e=>!e.Id.StartsWith("g-",StringComparison.Ordinal))==12 && catalog.DailyGift is { Length:3 } &&
              catalog.Events.Count(e=>e.Template==LocalEventTemplate.Display && e.UiType=="TeamDungeon")==1,"catalogue v2: 12 events (incl. the local-ceroli-v1 TeamDungeon entry, local-pc-share and local-pc-avatar) and daily gift");
        Check(catalog.Events.Count(e=>e.Template==LocalEventTemplate.Tasks)==7 && catalog.Events.Single(e=>e.Id=="local-daily").DailyReset &&
              catalog.Events.Single(e=>e.Id=="local-power").RankRules.Length==1,"seven task events (daily reset, Game of Power leaderboard, PC share auto reward, PC login frame)");
        Check(catalog.Events.Single(e=>e.Id=="local-pc-avatar") is { UiType:"PCLimitAvatar" } pa && pa.Tasks.Single() is { Kind:"login",AutoGrant:false } pt &&
              pt.Loots.SequenceEqual([new LocalLoot(2,2132,1)]),"PC login frame event: login task, item 2132 (Avatar Frame: Paths of the Stars), claimed through the popup");
        Check(catalog.Events.Single(e=>e.Id=="local-daily").Tasks[0].Loots.SequenceEqual(groups[3201].Append(new LocalLoot(2,165,5))),"task loot {reward:3201} expands to the original group");
        // Own calendar rule: weeks alternate (battle/build in week 1, gather/power in week 2), the rest runs every week.
        long Day(int d)=>catalog.Reset.DayStartMs(catalog.Reset.DayIndex(DateTimeOffset.Parse("2026-10-05T00:00:00Z").ToUnixTimeMilliseconds())+d)+3_600_000;
        var anchor0=Day(0)-3_600_000;
        string Ids(long at)=>string.Join(",",catalog.Visible(anchor0,at).Select(v=>v.Def.Id).Where(id=>!id.StartsWith("g-",StringComparison.Ordinal)).Order());
        Check(Ids(Day(0))=="local-battle,local-build,local-ceroli-crisis,local-daily,local-login-month,local-mightiest,local-pc-avatar,local-pc-share,local-rome-exchange,local-wheel","calendar week 1: battle+build");
        Check(Ids(Day(7))=="local-ceroli-crisis,local-daily,local-gather,local-login-month,local-mightiest,local-pc-avatar,local-pc-share,local-power,local-rome-exchange,local-wheel","calendar week 2: gather+power");
        Check(Ids(Day(14))==Ids(Day(0)) && Ids(Day(5)).Contains("local-mightiest") && !Ids(Day(6)).Contains("local-mightiest") && Ids(Day(13)).Contains("local-power"),
              "calendar repeats after 14 days; Mightiest 5+1 days; Game of Power result day 13");
        var store=new LocalEventStore(connection,catalog,rewards,bus,clock);
        var anchor=store.AnchorMs;
        Check(anchor==catalog.Reset.DayStartMs(catalog.Reset.DayIndex(clock.Current.ToUnixTimeMilliseconds())) || anchor<=clock.Current.ToUnixTimeMilliseconds(),"anchor stored at first start (day aligned)");
        var wire=new LocalEventWire(protocol,store);
        var login=Frames(protocol,wire.Login(1));
        Check(login[0].ApiName=="ApiEventListNtf" && login[1].ApiName=="ApiDailyFreeGiftNtf","login pushes 1201 then 2106");
        var list=L(login[0].Fields!["List"]);
        Check(list.Count>=3,"visible events in 1201: "+list.Count);
        var month=list.Single(e=>(string)e["ID"]! =="local-login-month");
        Check((string)month["UIType"]! =="LoginMonth" && N(month["TimeSpan"])==1440 && N(month["OpenTime"])==anchor/1000 && L(month["Tasks"]).Count==28 &&
              N(D(month["Const"])["ID"])==990101 && (string)month["Subject"]! =="player","login event EventX (seconds, TimeSpan minutes, 28 tasks)");
        var mge=list.Single(e=>(string)e["ID"]! =="local-mightiest");
        var subs=L(mge["SubEvents"]);
        Check((string)mge["UIType"]! =="ORDER_BY_STAGE" && subs.Count==5 && (string)D(subs[0]["RankPlayer"])["RankKey"]! =="lmgest1" && L(subs[0]["ScoreRules"]).Count==5,"Mightiest Governor with 5 stage sub events and rank keys");
        var wheelX=list.Single(e=>(string)e["ID"]! =="local-wheel");
        Check(L(wheelX["Turntable"]).Count(t=>N(t["Cycle"])==1)==12 && L(wheelX["Turntable"]).Count(t=>N(t["Cycle"])>=2)==3,"wheel: 12 slots (Cycle 1) and 3 phases");
        // Fields the client's side list and HUD entrance read (EventHandler BuildSideData/GetEventStage,
        // pages' HQLevel gate): every pushed event must be Active now in SECONDS and fully titled.
        var nowSec=clock.Current.ToUnixTimeSeconds();
        foreach(var e in list)
        {
            var c=D(e["Const"]);var id=(string)e["ID"]!;
            Check(N(e["PreShowTime"])<=nowSec && N(e["OpenTime"])<=nowSec && nowSec<N(e["EndTime"]) && N(e["EndTime"])<=N(e["CloseTime"]) &&
                  N(e["OpenTime"])<4_000_000_000 && N(e["TimeSpan"])>0,id+": Active now, times in seconds, TimeSpan>0");
            Check(!string.IsNullOrEmpty(c["SideBarIcon"] as string) && !string.IsNullOrEmpty(c["MainName"] as string) && !string.IsNullOrEmpty(c["SideBarName"] as string) &&
                  !string.IsNullOrEmpty(c["TopBackground"] as string) && c.ContainsKey("Sort") && N(c["ID"])>0 && (string)e["Subject"]! =="player" &&
                  !string.IsNullOrEmpty(e["EventName"] as string) && !string.IsNullOrEmpty(e["UIType"] as string),id+": side bar fields (icon, names, background, sort, const ID, subject)");
            Check(N(c["HQLevel"])<=LocalEventWire.ClientEventUnlockCityLevel,id+": page HQLevel not above the client's event unlock level 4");
            Check(e.ContainsKey("TargetServerId") && N(e["TargetServerId"])==LocalEventWire.OriServerId && L(e.GetValueOrDefault("SubEvents")).All(s=>N(s["TargetServerId"])==LocalEventWire.OriServerId),
                id+": TargetServerId equals the LoginAck OriServerId (else GetEventTabType files it under LostLand)");
        }

        var history=Frames(protocol,All(wire.Handle(Request(protocol,"ApiEventHistroyReq",new(){["EventId"]="local-mightiest-s1",["EventName"]="LocalMightiestGovernor",["PlayerId"]=1000001L}),1,1))).Single();
        Check(history.ApiName=="ApiEventHistroyAck","1209 answered with ApiEventHistroyAck 1210 (no client timeout)");
        var merge=Frames(protocol,All(wire.Handle(Request(protocol,"ApiEventHistoryMergeReq",new(){["EventId"]="local-mightiest"}),1,1))).Single();
        Check(merge.ApiName=="ApiEventHistoryMergeAck","3947 answered with ApiEventHistoryMergeAck 3948");
        var pe=L(Frames(protocol,All(wire.Handle(Request(protocol,"ApiPlayerEventReq",new(){["EventIds"]=new List<object?>()}),1,1))).Single().Fields!["Events"]);
        Check(pe.Count>=4 && pe.All(p=>N(p["TargetServerId"])==LocalEventWire.OriServerId),"1203 PlayerEvent carries TargetServerId");
        // ---- E4a login month -----------------------------------------------------------------------
        store.RecordLogin(1);store.RecordLogin(1);
        var state=Frames(protocol,All(wire.Handle(Request(protocol,"ApiPlayerEventReq",new(){["EventIds"]=new List<object?>{"local-login-month"}}),1,1)));
        var tasks=L(L(state.Single().Fields!["Events"]).Single()["Tasks"]);
        Check(state[0].ApiName=="ApiPlayerEventAck" && N(tasks[0]["TaskStatus"])==-1 && N(tasks[1]["TaskStatus"])==0,"1203: day 1 claimable, day 2 open");
        var foodBefore=Res(connection,1,"food");
        var claim=Frames(protocol,All(wire.Handle(Request(protocol,"ApiPlayerEventLootGetReq",new(){["EventId"]="local-login-month",["TaskId"]=1,["LootType"]=1}),1,1)));
        Check(claim.Select(f=>f.ApiName).SequenceEqual(["ApiResourceNtf","ApiPlayerEventNtf","ApiGsPlayerEventLootNtf","ApiCommAck"]) && N(claim[^1].Fields!["Code"])==1,"1204 answers ResourceNtf, 1206, 1327, CommAck OK");
        Check(Res(connection,1,"food")==foodBefore+20000 && N(L(L(claim[1].Fields!["Events"]).Single()["Tasks"])[0]["TaskStatus"])==-2,"day 1 reward paid and marked claimed");
        var replay=Frames(protocol,All(wire.Handle(Request(protocol,"ApiPlayerEventLootGetReq",new(){["EventId"]="local-login-month",["TaskId"]=1,["LootType"]=1}),1,1)));
        Check(Res(connection,1,"food")==foodBefore+20000 && replay.All(f=>f.ApiName!="ApiResourceNtf"),"second claim of day 1 pays nothing");
        var early=Frames(protocol,All(wire.Handle(Request(protocol,"ApiPlayerEventLootGetReq",new(){["EventId"]="local-login-month",["TaskId"]=3,["LootType"]=1}),1,1)));
        Check(early.Single().ApiName=="ApiCommAck" && N(early[0].Fields!["Code"])==8,"unsigned day refused");
        clock.Current=clock.Current.AddDays(4);store.RecordLogin(1); // day 5 signed, 2-4 missed
        var gemsBefore=Res(connection,1,"gems");
        Sql(connection,"UPDATE resources SET amount=amount+1000 WHERE character_id=1 AND kind='gems'");
        var resign=Frames(protocol,All(wire.Handle(Request(protocol,"ApiLoginMonthResignReq",new(){["EventId"]="local-login-month",["TaskId"]=3,["LootType"]=1}),1,1)));
        Check(N(resign[^1].Fields!["Code"])==1 && Res(connection,1,"gems")==gemsBefore+1000-50,"make-up sign-in of day 3 costs the first gem price 50");
        var resign2=store.Resign(1,1,"local-login-month",4);
        Check(resign2.Code==1 && Res(connection,1,"gems")==gemsBefore+1000-50-80,"second make-up costs 80");
        var gr=Res(connection,1,"gems");var again3=store.Resign(1,1,"local-login-month",3);
        Check(store.Resign(1,1,"local-login-month",5).Code==8 && again3.Reason=="replayed" && Res(connection,1,"gems")==gr,"no make-up for today; a repeated make-up pays nothing");
        var month1=store.States(1,["local-login-month"]).Single();
        Check(month1.ResignTimes==2 && month1.Tasks[2].Status==-1 && month1.Tasks[4].Status==-1 && month1.Tasks[1].Status==0,"state: resigned/signed days claimable, day 2 still missed");
        Check(store.Claim(1,1,"local-login-month",3).Code==1,"resigned day 3 claimable");

        // ---- E4b wheel -----------------------------------------------------------------------------
        int Slot(int s){var w=catalog.Events.Single(e=>e.Id=="local-wheel").Wheel!;return w.Slots.Take(s).Sum(v=>v.Weight);}
        var wheelState=store.States(1,["local-wheel"]).Single().Wheel!;
        Check(wheelState.CurrentFree==1 && wheelState.CurrentHalf==1 && wheelState.AllTime==0,"wheel: one free and one half-price spin per day");
        Sql(connection,"UPDATE resources SET amount=amount+5000 WHERE character_id=1 AND kind='gems'");
        var gw=Res(connection,1,"gems");var wf=Res(connection,1,"food");
        var s1=store.Spin(1,1,"local-wheel",false,_=>Slot(1)); // slot 2: 50000 food
        Check(s1.Code==1 && s1.Reason=="spin:free:0" && Res(connection,1,"food")==wf+50000 && Res(connection,1,"gems")==gw,"free spin pays the drawn slot");
        var s2=store.Spin(1,1,"local-wheel",false,_=>Slot(2));
        Check(s2.Code==1 && s2.Reason=="spin:half:150" && Res(connection,1,"gems")==gw-150,"second spin of the day at half price");
        var s3=store.Spin(1,1,"local-wheel",false,_=>Slot(4));
        Check(s3.Code==1 && s3.Reason=="spin:gem:300" && Res(connection,1,"gems")==gw-450,"third spin full gem price");
        var s5=store.Spin(1,1,"local-wheel",true,_=>Slot(5));
        Check(s5.Code==1 && s5.Loots.Length==5 && Res(connection,1,"gems")==gw-1800 && store.Wheel(1,store.Find("local-wheel")!.Value.Instance).AllTime==8,"five spins for Times5Cost, AllTime 8");
        var itemSpin=store.Spin(1,1,"local-wheel",false,_=>0);
        Check(itemSpin.Code==8 && Res(connection,1,"gems")==gw-1800,"item slot without inventory refused, no gems taken");
        Check(store.PhaseLoot(1,1,"local-wheel",2).Reason=="phase-not-reached","phase chest needs its spin count");
        var wheelFrames=Frames(protocol,wire.Handle(Request(protocol,"ApiPlayerEventReq",new(){["EventIds"]=new List<object?>{"local-wheel"}}),1,1).Head);
        var tt=D(L(wheelFrames[0].Fields!["Events"]).Single()["Turntable"]);
        Check(N(tt["AllTime"])==8 && N(tt["CurrentFree"])==0 && (string)tt["PhaseLootCnt"]! =="0|0|0","1203 Turntable state");
        clock.Current=clock.Current.AddDays(1);
        Check(store.States(1,["local-wheel"]).Single().Wheel!.CurrentFree==1,"daily reset restores the free spin");

        // ---- Exchange 1205 (shipped: Solidus 165 -> items; EXCHANGE page counts Need via ItemHandler.GetMyItemNum) ----------
        var rome=list.Single(e=>(string)e["ID"]! =="local-rome-exchange");
        Check((string)rome["UIType"]! =="EXCHANGE" && L(rome["Exchanges"]).Count==6 && L(rome["Exchanges"]).All(x=>L(x["Need"]).All(n=>N(n["Type"])==2 && N(n["SubType"])==165)),
              "Rome exchange: six offers, Need is the Solidus item (165)");
        var fx=Res(connection,1,"food");
        Check(store.Exchange(1,1,"local-rome-exchange",2,1).Code==8 && Res(connection,1,"food")==fx,"item exchange without inventory changes nothing");

        // ---- E4c Mightiest Governor ------------------------------------------------------------------
        var mgeInst=store.Find("local-mightiest")!.Value.Instance;var st1=mgeInst.Stages[0];
        void Fact(long character,string key,int unit,int tier,int from,long amount)
        {
            using var db=new NpgsqlConnection(connection);db.Open();using var tx=db.BeginTransaction();
            LocalProgressBus.Record(db,tx,character,"train",amount,"component-train",key,unit,tier,from,st1.OpenMs+60_000);tx.Commit();
        }
        Fact(1,"a",1,1,0,100);Fact(1,"b",17,5,0,10);Fact(1,"c",17,5,4,10);Fact(2,"d",5,2,0,400);
        var scores=store.StageScores(mgeInst,st1);
        Check(scores[1]==100+200+120+trainExtra && scores[2]==800,"points: tiers 1/2/4/8/20, promotion earns the difference");
        var mgeState=store.States(1,[st1.Id]).Single();
        Check(mgeState.Score==420+trainExtra && mgeState.Tasks[0].Status==-1 && mgeState.Tasks[1].Status==-1 && mgeState.Tasks[2].Status==420+trainExtra,"stage tasks: 100 and 300 reached, 600 open");
        var fm=Res(connection,1,"food");
        var mc=Frames(protocol,All(wire.Handle(Request(protocol,"ApiPlayerEventLootGetReq",new(){["EventId"]=st1.Id,["TaskId"]=1,["LootType"]=1}),1,1)));
        Check(N(mc[^1].Fields!["Code"])==1 && Res(connection,1,"food")==fm+50000,"stage task 1 claimed");
        Check(store.Claim(1,1,st1.Id,3).Code==8,"stage task above the score refused");
        var rank=Frames(protocol,wire.Handle(Request(protocol,"ApiRankRangeReq",new(){["RankName"]="lmgest1",["From"]=1L,["To"]=50L}),1,1).Head).Single();
        var rows=L(rank.Fields!["List"]);
        Check(rank.ApiName=="ApiRankListAck" && rows.Count==2 && N(rows[0]["Id"])==1000002 && N(rows[0]["Score"])==800 && N(D(rank.Fields!["SelfItem"])["Rank"])==2,"221 ranking: character 2 first, self rank 2");
        var pdata=protocol.DecodePayload("RankDataPlayer",(byte[])rows[1]["Value"]!);
        Check(!string.IsNullOrEmpty((string)pdata["Name"]!),"rank value is RankDataPlayer with the name");
        var total=Frames(protocol,wire.Handle(Request(protocol,"ApiRankRangeReq",new(){["RankName"]="lmgeall",["From"]=1L,["To"]=50L}),1,1).Head).Single();
        Check(L(total.Fields!["List"]).Count==2,"overall ranking");
        var multi=Frames(protocol,All(wire.Handle(Request(protocol,"ApiPlayerEventMultiLootGetReq",new(){["EventId"]=st1.Id,["TaskList"]=new List<object?>{1,2},["LootType"]=1}),1,1)));
        Check(multi[^1].ApiName=="ApiPlayerEventMultiLootGetAck","1398 answers 1399");
        // v2: stage 1 has ended (clock +5 days) -> its rank brackets are claimable rows 101/102, overall brackets 201/202 on stage 5.
        Check(clock.Current.ToUnixTimeMilliseconds()>=mgeInst.Stages[^1].EndMs && clock.Current.ToUnixTimeMilliseconds()<mgeInst.EndMs && mgeInst.Status(clock.Current.ToUnixTimeMilliseconds())==3,"clock is in the claim day after the last stage (event still Active: Stage page keeps its task view)");
        var mgeX=new LocalEventWire(protocol,store).EventX(store.Find("local-mightiest")!.Value.Instance);
        var s1Tasks=L(L(mgeX["SubEvents"])[0]["Tasks"]);var s5Tasks=L(L(mgeX["SubEvents"])[4]["Tasks"]);
        Check(s1Tasks.Count==6 && N(s1Tasks[4]["TaskID"])==101 && (string)s1Tasks[4]["LC_Title"]! =="LC_EVENT_LEADERBOARD_SINGLE" && (string)s1Tasks[4]["LC_Title_Params"]! =="[1]" &&
              (string)s1Tasks[5]["LC_Title"]! =="LC_EVENT_LEADERBOARD_MULTI" && (string)s1Tasks[5]["LC_Title_Params"]! =="[2,10]" && N(s1Tasks[5]["Value"])==1,
              "ended stage 1 lists rank rows 'Rank 1' and 'Rank 2 - Rank 10'");
        Check(s5Tasks.Count(t=>N(t["TaskID"])>200)==2 && (string)s5Tasks[^1]["LC_Title_Params"]! =="[2-3]","overall rank rows 201/202 on the last stage after the event");
        var rankState=store.States(1,[st1.Id]).Single().Tasks;
        Check(rankState.Single(t=>t.TaskId==101).Status==0 && rankState.Single(t=>t.TaskId==102).Status==-1,"character 1 (stage rank 2): bracket 2-10 claimable, rank 1 not");
        var gRank=Res(connection,1,"gems");
        Check(store.Claim(1,1,st1.Id,102).Code==1 && Res(connection,1,"gems")==gRank+200 && store.Claim(1,1,st1.Id,101).Code==8,"stage rank reward 2-10 paid (200 gems); rank 1 refused");
        Check(store.Claim(1,1,st1.Id,102).Reason=="replayed" && Res(connection,1,"gems")==gRank+200,"stage rank reward once");
        var lastStage=store.Find("local-mightiest")!.Value.Instance.Stages[^1];
        var overall=store.States(2,[lastStage.Id]).Single().Tasks;
        Check(overall.Single(t=>t.TaskId==201).Status==-1 && store.States(1,[lastStage.Id]).Single().Tasks.Single(t=>t.TaskId==202).Status==-1,"overall: character 2 rank 1, character 1 rank 2-3 claimable");
        Fact(1,"late",17,5,0,100); // facts arriving after the end never change a sealed ranking
        var sealedRows=L(Frames(protocol,wire.Handle(Request(protocol,"ApiRankRangeReq",new(){["RankName"]="lmgest1",["From"]=1L,["To"]=50L}),1,1).Head).Single().Fields!["List"]);
        Check(N(sealedRows[0]["Id"])==1000002 && N(sealedRows[1]["Score"])==420+trainExtra && store.States(2,[lastStage.Id]).Single().Tasks.Single(t=>t.TaskId==201).Status==-1,
              "ended rankings are sealed (late facts ignored)");

        // ---- E4d daily gift --------------------------------------------------------------------------
        var gf=Res(connection,1,"food");var gg=Res(connection,1,"gems");
        var gift=Frames(protocol,All(wire.Handle(Request(protocol,"ApiGetDailyFreeGiftReq",new()),1,1)));
        Check(gift[^1].ApiName=="ApiGetDailyFreeGiftAck" && gift[^1].Fields!["Opened"] is true && Res(connection,1,"food")==gf+10000 && Res(connection,1,"gems")==gg+20,"2107 grants the daily gift, 2108 Opened");
        Frames(protocol,All(wire.Handle(Request(protocol,"ApiGetDailyFreeGiftReq",new()),1,1)));
        Check(Res(connection,1,"food")==gf+10000,"daily gift once per day");
        clock.Current=clock.Current.AddDays(1);
        Check(store.DailyGift(1)!.Opened==false,"next day the gift is available again");

        // ---- Restart persistence ------------------------------------------------------------------------
        var restarted=new LocalEventStore(connection,catalog,new LocalRewardGranter(connection,items.Contains,null,clock),bus,clock);
        Check(restarted.AnchorMs==anchor && restarted.States(1,["local-login-month"]).Single().Tasks[0].Status==-2 &&
              restarted.Rewards.Exists(1,"event:local-mightiest","c0:s1:t1") && restarted.Find("local-mightiest") is null,"after restart: same anchor and claims");
        Check(store.Stamp().Length>0,"change stamp for 1207/1208 pushes");
        RunV2(protocol,connection,rewards,bus,clock,anchor,tiers,groups);
        Console.WriteLine($"EVENT_COMPONENT_CHECKS_PASSED {_checks}");
    }

    // ---- local-events-v2: task events, battle/power/login facts, leaderboard with rank reward tasks ----------
    // A test catalogue (resource rewards only: the checks run without the item continuation) in the same clone.
    private static void RunV2(VersionedProtocolAdapter protocol,string connection,LocalRewardGranter rewards,LocalProgressBus bus,Clock clock,long anchor,
        IReadOnlyDictionary<int,int> tiers,IReadOnlyDictionary<int,LocalLoot[]> groups)
    {
        var path=Path.Combine(Path.GetTempPath(),"rok-events-v2-"+Guid.NewGuid().ToString("N")+".json");
        File.WriteAllText(path,"""
        {"clientBuild":"1.1.12.20","revision":"local-events-v2","anchor":{"mode":"first-start","alignToDay":true},
         "reset":{"dayOffsetSeconds":0,"weekStartsOn":"Monday"},
         "events":[
          {"id":"t-tasks","template":"tasks","eventName":"T","uiType":"NORMAL","constId":991001,
           "schedule":{"mode":"anchor","startOffsetHours":0,"durationHours":192,"closeAfterHours":0},
           "const":{"MainName":"LC_EVENT_EVENT1_D2_2_TITLE","SideBarName":"LC_EVENT_EVENT1_D2_2_TITLE"},
           "tasks":[
            {"id":1,"kind":"train","target":10,"title":"LC_EVENT_EVENT1_QUEST_DESC_17","loots":[[1,1,111]]},
            {"id":2,"kind":"barbarian","target":2,"title":"LC_EVENT_EVENT1_QUEST_DESC_3","loots":[[1,1,222]]},
            {"id":3,"kind":"kill_units","level":2,"target":5,"title":"LC_EVENT_UNIVERSAL_QUEST_1","loots":[[1,1,333]]},
            {"id":4,"kind":"power","target":100,"title":"LC_EVENT_POWERINCREASE_QUEST_1","loots":[[1,1,444]]},
            {"id":5,"kind":"login","target":1,"title":"LC_EVENT_EASTER_TREE7DAYS_TASKINFO_1","loots":[[1,1,555]]},
            {"id":6,"kind":"gather","subTypes":[1],"target":100,"title":"LC_EVENT_EVENT1_QUEST_DESC_46","loots":[[1,1,666]]},
            {"id":7,"kind":"build","subTypes":[14],"level":2,"target":1,"title":"LC_EVENT_BUILDUP_W_QUEST4","titleParams":"[1]","loots":[[1,1,777]]},
            {"id":8,"kind":"research","target":3,"title":"LC_EVENT_EVENT1_QUEST_DESC_28","loots":[{"reward":1}]}
           ],
           "rank":{"rules":[{"id":"p","kind":"power","points":1,"title":"LC_EVENT_SG_COND_4_1"}],"claimHours":24,
                   "rankRewards":[{"from":1,"to":1,"loots":[[1,5,7]]},{"from":2,"to":3,"loots":[[1,5,3]]}]}},
          {"id":"t-daily","template":"tasks","eventName":"D","uiType":"NORMAL","constId":991002,"dailyReset":true,
           "schedule":{"mode":"anchor","startOffsetHours":0,"durationHours":168},
           "const":{"MainName":"LC_EVENT_UNIVERSAL_SUBTITLE_1","SideBarName":"LC_EVENT_UNIVERSAL_SUBTITLE_1"},
           "tasks":[{"id":1,"kind":"login","target":1,"title":"LC_EVENT_EASTER_TREE7DAYS_TASKINFO_1","loots":[[1,2,100]]}]},
          {"id":"t-xchg","template":"exchange","eventName":"X","uiType":"EXCHANGE","constId":991003,
           "schedule":{"mode":"anchor","startOffsetHours":0,"durationHours":168},
           "const":{"MainName":"LC_EVENT_UNIVERSAL_EVENT1_TITLE","SideBarName":"LC_EVENT_UNIVERSAL_EVENT1_TITLE"},
           "exchanges":[{"id":1,"limit":2,"period":"day","need":[[1,1,1000]],"to":[[1,2,500]]},{"id":2,"limit":1,"period":"event","need":[[1,5,10]],"to":[[1,1,99]]}]},
          {"id":"t-pcshare","template":"tasks","eventName":"P","uiType":"PC_Share","constId":991004,
           "schedule":{"mode":"anchor","startOffsetHours":0,"durationHours":168},
           "const":{"MainName":"LC_COMMON_MOBILE_PROMOTE_PC_SHARE_TITLE","SideBarName":"LC_COMMON_MOBILE_PROMOTE_PC_SHARE_TITLE"},
           "tasks":[{"id":1,"kind":"login","target":1,"autoGrant":true,"title":"LC_COMMON_PC_LOGIN_REWARD","loots":[[1,5,50]]}]}
         ]}
        """);
        LocalEventCatalog catalog;
        try{catalog=LocalEventCatalog.Load(path,rewards.Admitted,groups);}finally{File.Delete(path);}
        Check(catalog.Events.Single(e=>e.Id=="t-tasks").Tasks[7].Loots.SequenceEqual(groups[1]),"test catalogue loads; {reward:1} is resources only");
        var store=new LocalEventStore(connection,catalog,rewards,bus,clock){UnitTiers=tiers};
        Check(store.AnchorMs==anchor,"same stored anchor");
        var wire=new LocalEventWire(protocol,store);
        long At(double hours)=>anchor+(long)(hours*3_600_000);
        // Power stub (NativePowerStore in the server): changed values are sampled.
        var power=new Dictionary<long,long>{[1]=1000,[2]=500};
        store.Power=(_,c)=>power.GetValueOrDefault(c);
        clock.Current=DateTimeOffset.FromUnixTimeMilliseconds(At(1));
        store.RecordLogin(1);store.RecordLogin(2);
        // local-pc-share-reward-v1: autoGrant login task granted by the server once, stays Finished, not claimable.
        var pcGems=Res(connection,1,"gems");
        long Hall(long c)=>Convert.ToInt64(Sql(connection,"SELECT coalesce(max(level),1) FROM buildings WHERE character_id=$1 AND kind='city_hall'",c));
        Sql(connection,"UPDATE buildings SET level=3 WHERE character_id IN (1,2) AND kind='city_hall'");
        Check(Hall(1)<=3 && store.GrantAutomatic(1,1).Length==0 && Res(connection,1,"gems")==pcGems,"below City Hall 4 (no event entrance) nothing is auto-granted");
        Sql(connection,"UPDATE buildings SET level=4 WHERE character_id IN (1,2) AND kind='city_hall'");
        Check(Hall(1)==4 && Hall(2)==4,"test characters raised to City Hall 4");
        Check(store.GrantAutomatic(1,1).Length==1 && Res(connection,1,"gems")==pcGems+50 && store.GrantAutomatic(1,1).Length==0 && Res(connection,1,"gems")==pcGems+50,
              "autoGrant login task granted once at login");
        Check(store.States(1,["t-pcshare"]).Single().Tasks.Single().Status==-1 && store.Claim(1,1,"t-pcshare",1).Code!=1 && Res(connection,1,"gems")==pcGems+50,
              "autoGrant task stays Finished (-1, share page shows its loots) and cannot be claimed again");
        Check(store.States(2,["t-pcshare"]).Single().Tasks.Single().Status==-1 && store.GrantAutomatic(2,2).Length==1,"second player gets the PC login reward separately");
        var badPc=Path.Combine(Path.GetTempPath(),"rok-events-bad-"+Guid.NewGuid().ToString("N")+".json");
        File.WriteAllText(badPc,"""{"clientBuild":"1.1.12.20","revision":"local-events-v2","anchor":{"mode":"first-start","alignToDay":true},"reset":{"dayOffsetSeconds":0,"weekStartsOn":"Monday"},"events":[{"id":"b","template":"tasks","eventName":"B","uiType":"PC_Share","constId":991005,"schedule":{"mode":"anchor","startOffsetHours":0,"durationHours":24},"const":{"MainName":"X"},"tasks":[{"id":1,"kind":"train","target":1,"autoGrant":true,"title":"X","loots":[[1,5,1]]}]}]}""");
        try{LocalEventCatalog.Load(badPc,rewards.Admitted,groups);Check(false,"autoGrant on a non-login task");}
        catch(InvalidDataException){Check(true,"autoGrant only for login tasks with resource loots");}
        finally{File.Delete(badPc);}
        Check((long)Sql(connection,"SELECT count(*) FROM local_event_power WHERE character_id IN (1,2) AND taken_ms=$1",At(1))! ==2,"login samples power");
        power[1]=1250;power[2]=600;
        clock.Current=DateTimeOffset.FromUnixTimeMilliseconds(At(1)+10_000);
        Check(!store.ObservePower(1),"power sampling is rate limited");
        clock.Current=DateTimeOffset.FromUnixTimeMilliseconds(At(3));
        Check(store.ObservePower(1) && store.ObservePower(2) && !store.ObservePower(2,true),"changed power sampled; unchanged value not stored again");
        Check(store.PowerGains(At(0),At(4))[1]==250 && store.PowerGains(At(0),At(4))[2]==100 && store.PowerGains(At(2),At(4))[1]==250 && store.PowerGains(At(4),At(5)).Count==0,
              "power gain = last sample before the end minus the baseline at the start");
        // Battle facts (no battle tables needed): PvP JSON -> kills by enemy tier split over the own side's players.
        var kills=LocalEventStore.PvpKillFacts(
            """[{"Character":1,"Npc":0,"Dead":{"1":10},"Wounded":{"2":4}}]""",
            """[{"Character":2,"Npc":0,"Dead":{"5":7},"Wounded":{"2":3}},{"Character":3,"Npc":0,"Dead":{},"Wounded":{"1":5}},{"Character":0,"Npc":9,"Dead":{"17":50}}]""",
            At(2),tiers);
        long K(long c)=>kills.Where(f=>f.Character==c).Sum(f=>f.Amount);
        Check(K(1)==15 && K(2)==7 && K(3)==7 && kills.Any(f=>f.Character==1 && f.Level==tiers.GetValueOrDefault(5,1)) && kills.All(f=>f.Kind=="kill_units" && f.OccurredMs==At(2) && f.Character is 1 or 2 or 3),
              "PvP kills: enemy dead+wounded by tier, split over the side's players, NPCs ignored");
        store.TestFacts=(from,to,who)=>new LocalProgressFact[]{
            new(0,1,"barbarian",0,3,0,1,At(2)),new(0,1,"barbarian",0,7,0,1,At(2.5)),new(0,1,"kill_units",0,2,0,6,At(2)),new(0,2,"barbarian",0,1,0,1,At(200))}
            .Where(f=>f.OccurredMs>=from && f.OccurredMs<to && (who is null || f.Character==who));
        using(var db=new NpgsqlConnection(connection))
        {
            db.Open();using var tx=db.BeginTransaction();
            LocalProgressBus.Record(db,tx,1,"train",10,"component-v2","tr",1,1,0,At(2));
            LocalProgressBus.Record(db,tx,1,"gather",150,"component-v2","ga",1,3,0,At(2));
            LocalProgressBus.Record(db,tx,1,"gather",900,"component-v2","gw",2,3,0,At(2));
            LocalProgressBus.Record(db,tx,1,"build",1,"component-v2","bu",14,3,2,At(2));
            LocalProgressBus.Record(db,tx,1,"research",1,"component-v2","r1",101,1,0,At(2));
            tx.Commit();
        }
        // EventX of a task event (UIObjectAllUIEventMainPage_NORMAL).
        var x=wire.EventX(store.Find("t-tasks")!.Value.Instance);
        var xt=L(x["Tasks"]);
        Check((string)x["UIType"]! =="NORMAL" && xt.Count==8 && N(xt[0]["Value"])==10 && (string)xt[0]["LC_Title_Params"]! =="[10]" && N(xt[0]["TaskBtnType"])==3 &&
              (string)xt[6]["LC_Title_Params"]! =="[1]" && L(xt[7]["Loots"]).Count==groups[1].Length,"NORMAL EventX: tasks with target Value, title params, claim button, loots");
        Check((string)D(x["RankPlayer"])["RankKey"]! =="lev991001all" && N(D(x["Const"])["DailyRefresh"])==0 && x["CustomData"] is byte[],"leaderboard key, DailyRefresh 0, CustomData set");
        var frames=Frames(protocol,wire.List([store.Find("t-tasks")!.Value.Instance,store.Find("t-daily")!.Value.Instance]));
        Check(frames.Single().ApiName=="ApiEventListNtf" && N(D(L(frames[0].Fields!["List"])[1]["Const"])["DailyRefresh"])==1,"task events encode in 1201; daily event DailyRefresh 1");
        // Progress from the facts.
        var st=store.States(1,["t-tasks"]).Single();
        Check(st.Tasks.Take(7).All(t=>t.Status==-1) && st.Tasks[7].Status==1 && st.Score==250,
              "progress: train 10, barbarians 2, kills T2+ 6, power +250, login, food 150, hospital to 3 finished; research 1/3; score 250");
        var st2=store.States(2,["t-tasks"]).Single();
        Check(st2.Tasks[1].Status==0 && st2.Tasks[2].Status==0 && st2.Tasks[3].Status==-1 && st2.Score==100,"character 2: barbarian after the end not counted, no kills, power +100 reaches 100");
        var f0=Res(connection,1,"food");
        var claim=Frames(protocol,All(wire.Handle(Request(protocol,"ApiPlayerEventLootGetReq",new(){["EventId"]="t-tasks",["TaskId"]=2,["LootType"]=1}),1,1)));
        Check(claim.Select(f=>f.ApiName).SequenceEqual(["ApiResourceNtf","ApiPlayerEventNtf","ApiGsPlayerEventLootNtf","ApiCommAck"]) && N(claim[^1].Fields!["Code"])==1 && Res(connection,1,"food")==f0+222,
              "1204 claims a finished task (ResourceNtf, 1206, 1327, CommAck OK)");
        Check(store.Claim(1,1,"t-tasks",2).Reason=="replayed" && Res(connection,1,"food")==f0+222,"task reward once");
        Check(store.Claim(1,1,"t-tasks",8).Code==8 && store.Claim(2,2,"t-tasks",2).Code==8,"unfinished task refused (research 1/3; character 2 without barbarians)");
        foreach(var t in new[]{1,3,4,5,6,7})Check(store.Claim(1,1,"t-tasks",t).Code==1,"task "+t+" claimed");
        Check(Res(connection,1,"food")==f0+111+222+333+444+555+666+777,"all task rewards paid exactly");
        Check(store.States(1,["t-tasks"]).Single().Tasks.Take(7).All(t=>t.Status==-2),"claimed tasks show -2");
        // Live leaderboard.
        var live=Frames(protocol,wire.Handle(Request(protocol,"ApiRankRangeReq",new(){["RankName"]="lev991001all",["From"]=1L,["To"]=50L}),2,2).Head).Single();
        var lrows=L(live.Fields!["List"]);
        Check(lrows.Count==2 && N(lrows[0]["Id"])==1000001 && N(lrows[0]["Score"])==250 && N(D(live.Fields!["SelfItem"])["Rank"])==2,"live leaderboard by power gain; self rank 2");
        // Daily reset task event.
        var daily=store.States(1,["t-daily"]).Single();
        var w0=Res(connection,1,"wood");
        Check(daily.Tasks[0].Status==-1 && store.Claim(1,1,"t-daily",1).Code==1 && Res(connection,1,"wood")==w0+100,"daily login task claimed on day 1");
        clock.Current=DateTimeOffset.FromUnixTimeMilliseconds(At(25));
        Check(store.States(1,["t-daily"]).Single().Tasks[0].Status==0,"next reset day: task open again (no login yet)");
        store.RecordLogin(1);
        Check(store.States(1,["t-daily"]).Single().Tasks[0].Status==-1 && store.Claim(1,1,"t-daily",1).Code==1 && Res(connection,1,"wood")==w0+200,"day 2 login claimable again (own key per day)");
        Check(store.States(1,["t-tasks"]).Single().Tasks[4].Status==-2,"non-daily login task stays claimed");
        // Exchange limits (resources).
        var wx=Res(connection,1,"wood");var fx=Res(connection,1,"food");
        Check(store.Exchange(1,1,"t-xchg",1,2).Code==1 && Res(connection,1,"wood")==wx+1000 && Res(connection,1,"food")==fx-2000,"exchange 2x: need and gain multiplied");
        Check(store.Exchange(1,1,"t-xchg",1,1).Code==8,"daily exchange limit 2 holds");
        clock.Current=DateTimeOffset.FromUnixTimeMilliseconds(At(49));
        Check(store.Exchange(1,1,"t-xchg",1,1).Code==1 && store.States(1,["t-xchg"]).Single().Exchanges.Single(e=>e.Id==1).Count==1,"next day: limit renewed");
        Sql(connection,"UPDATE resources SET amount=0 WHERE character_id=2 AND kind='gems'");
        Check(store.Exchange(2,2,"t-xchg",2,1).Code==110,"exchange without the needed gems answers 110 (resources not enough)");
        // End of the event: ranking sealed, rank rewards claimable in the close window.
        clock.Current=DateTimeOffset.FromUnixTimeMilliseconds(At(169));
        var ended=store.Find("t-tasks")!.Value.Instance;
        Check(ended.Status(clock.Current.ToUnixTimeMilliseconds())==3 && clock.Current.ToUnixTimeMilliseconds()>=LocalEventStore.RankingEndMs(ended),"t-tasks still Active in its claim hours after the ranking window");
        var xe=L(wire.EventX(ended)["Tasks"]);
        Check(xe.Count==10 && N(xe[8]["TaskID"])==201 && (string)xe[8]["LC_Title"]! =="LC_EVENT_PERSONALRANK_GENERAL" && (string)xe[9]["LC_Title_Params"]! =="[2-3]",
              "after the end: rank rows 201 (Rank 1) and 202 (2-3)");
        power[2]=99_999;store.ObservePower(2,true);
        var g1=Res(connection,1,"gems");var g2=Res(connection,2,"gems");
        Check(store.Claim(1,1,"t-tasks",201).Code==1 && Res(connection,1,"gems")==g1+7 && store.Claim(1,1,"t-tasks",202).Code==8,"rank 1 claims bracket 1 only");
        Check(store.Claim(2,2,"t-tasks",202).Code==1 && Res(connection,2,"gems")==g2+3 && store.Claim(2,2,"t-tasks",201).Code==8,"rank 2 claims bracket 2-3 (power after the end ignored)");
        Check(store.States(1,["t-tasks"]).Single().Tasks.Single(t=>t.TaskId==201).Status==-2,"rank reward marked claimed");
        var sealedTop=L(Frames(protocol,wire.Handle(Request(protocol,"ApiRankRangeReq",new(){["RankName"]="lev991001all",["From"]=1L,["To"]=50L}),1,1).Head).Single().Fields!["List"]);
        Check(sealedTop.Count==2 && N(sealedTop[0]["Id"])==1000001,"sealed leaderboard shown after the end");
        Check(store.Stamp().Contains("t-tasks#0#3#0r",StringComparison.Ordinal),"stamp marks the ended ranking (1207 update with the rank rows)");
        // Real battle tables of this clone (present after combat/PvP checks ran on it): facts match the rows.
        using(var db=new NpgsqlConnection(connection))
        {
            db.Open();
            bool Has(string t)=>new NpgsqlCommand("SELECT to_regclass('public."+t+"') IS NOT NULL",db).ExecuteScalar() is true;
            store.TestFacts=null;
            var all=store.Facts(0,long.MaxValue/2);
            if(Has("local_combat_battles"))
                Check(all.LongCount(f=>f.Kind=="barbarian")==(long)new NpgsqlCommand("SELECT count(*) FROM local_combat_battles WHERE state='won' AND end_ms>0",db).ExecuteScalar()!,
                      "barbarian facts = won barbarian battles of the clone");
            else Console.WriteLine("skip: local_combat_battles absent in this clone");
            if(Has("local_pvp_battles"))
            {
                var expected=0L;
                using(var c=new NpgsqlCommand("SELECT atk::text,def::text,end_ms FROM local_pvp_battles WHERE state IN ('won','lost','retreated') AND end_ms>0",db))
                using(var r=c.ExecuteReader())while(r.Read())expected+=LocalEventStore.PvpKillFacts(r.GetString(0),r.GetString(1),r.GetInt64(2),tiers).Sum(f=>f.Amount);
                var sqlLosses=Convert.ToInt64(new NpgsqlCommand("""
                    SELECT coalesce(sum(v::bigint),0) FROM local_pvp_battles b,
                     LATERAL jsonb_array_elements(b.atk||b.def) e, LATERAL (SELECT value FROM jsonb_each_text(coalesce(e->'Dead','{}'::jsonb)||'{}'::jsonb)
                       UNION ALL SELECT value FROM jsonb_each_text(coalesce(e->'Wounded','{}'::jsonb))) x(v)
                    WHERE b.state IN ('won','lost','retreated') AND b.end_ms>0 AND coalesce((e->>'Npc')::int,0)=0 AND coalesce((e->>'Character')::bigint,0)>0
                    """,db).ExecuteScalar());
                Check(all.Where(f=>f.Kind=="kill_units").Sum(f=>f.Amount)==expected && expected<=sqlLosses,
                      "PvP kill facts of the clone ("+expected+" of "+sqlLosses+" player losses credited)");
            }
            else Console.WriteLine("skip: local_pvp_battles absent in this clone");
        }
    }
}
