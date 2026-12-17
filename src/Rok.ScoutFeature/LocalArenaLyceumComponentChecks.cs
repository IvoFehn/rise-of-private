using System.Text.Json;
using Npgsql;
using Rok.Persistence;
using Rok.ProtocolInputs;
using Rok.CityUpgradeV286;

// Real-database component checks for feature/arena-lyceum (scripts/Test-LocalArenaLyceum.ps1) on an owned disposable
// rok_dgwt_* clone, characters 1 and 2: local-arena-v1 (battle menu, kingdom milestones, rank list, defence, challenge
// list with bots, fights incl. tickets and gem attempts, history, defence view, replay frames, daily/season settlement,
// rank history, restart) and local-lyceum-v1 (detail, start, answers, help, threshold rewards, stats, history, ranking,
// rank gems) plus local-lyceum-v2 (weekday schedule, contest CTSupper and final CTFinal through the test override: test
// round, papers, skips/timeouts, AccLoots and pass lines 60/80, ranking 974 after 968, option numbers). Every reply is encoded and decoded with the original protocol schema. No client, no socket.
// Test setup on the clone only (never a game result): City Hall 11 for characters 1 and 2 and explicit test items
// (Challenge Tickets) through the reward booking with the ledger source arena-check.
public static class LocalArenaLyceumComponentChecks
{
    private const string ProtectedParent="rok_dgwt_7ef75904134f4c14a5c74f689ded7ef3";
    private static int _passed;
    private static void Check(bool ok,string name)
    {
        if(!ok)throw new InvalidOperationException("ARENA_CHECK_FAILED "+name);
        _passed++;Console.WriteLine("ARENA_CHECK_OK "+name);
    }
    private sealed class ManualTime:TimeProvider
    {
        private TimeSpan _offset=TimeSpan.Zero;
        public DateTimeOffset Now=>DateTimeOffset.UtcNow+_offset;
        public override DateTimeOffset GetUtcNow()=>Now;
        public long Ms=>Now.ToUnixTimeMilliseconds();
        public void Set(long ms){var now=Ms;if(ms>now)_offset+=TimeSpan.FromMilliseconds(ms-now);}
    }
    private sealed record Decoded(string Name,IReadOnlyDictionary<string,object?> Fields);

    public static void Run(string cloneReceipt,long seedDefenseCharacter=0)
    {
        var connection=Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION")??throw new InvalidDataException("Explicit clone connection required");
        var cfg=new NpgsqlConnectionStringBuilder(connection);
        using(var receipt=JsonDocument.Parse(File.ReadAllBytes(cloneReceipt)))
        {
            var r=receipt.RootElement;
            if(r.GetProperty("purpose").GetString()!="native-feature" || !r.GetProperty("cloneVerified").GetBoolean() ||
               cfg.Database!=r.GetProperty("database").GetString() || cfg.Database==ProtectedParent || cfg.Host!="127.0.0.1")
                throw new InvalidDataException("Matching owned disposable clone required");
        }
        var configPath=Environment.GetEnvironmentVariable("ROK_LOCAL_GAME_RULES")??throw new InvalidDataException("ROK_LOCAL_GAME_RULES required");
        var arenaSettings=LocalArenaSettings.Load(configPath)??throw new InvalidDataException("arena must be enabled");
        var lyceumSettings=LocalLyceumSettings.Load(configPath)??throw new InvalidDataException("lyceum must be enabled");
        var combatSettings=LocalCombatSettings.Load(configPath)??throw new InvalidDataException("combat must be enabled");
        using(var none=JsonDocument.Parse("{\"clientBuild\":\"1.1.12.20\"}"))
            Check(LocalArenaSettings.Parse(none.RootElement) is null && LocalLyceumSettings.Parse(none.RootElement) is null,"without-sections-nothing-enabled");
        Check(arenaSettings.Revision=="local-arena-v1" && lyceumSettings.Revision==LocalLyceumSettings.V2,"revisions-local-arena-v1-local-lyceum-v2");
        // The shipped rules use local-lyceum-v2 (Sa contest, Su final). The daily-paper and override checks below run on the same
        // settings with an all-daily week (behaviour of local-lyceum-v1), so they do not depend on the weekday of the run.
        var dailySettings=lyceumSettings with{WeekDays=LocalLyceumSettings.AllDaily};

        // ---- original inputs and stores as the host composes them
        var input=VerifiedNativeProtocolInput.Load(Environment.GetEnvironmentVariable("ROK_PROTOCOL_SCHEMA_PATH")!,
            Environment.GetEnvironmentVariable("ROK_PROTOCOL_RECOVERY_OBSERVATION")!,Environment.GetEnvironmentVariable("ROK_RETAINED_CLIENT_ROOT")!);
        var recovered=new RecoveredNativeRules(VerifiedNativeRuleInput.Load(input,Environment.GetEnvironmentVariable("ROK_RETAINED_CLIENT_ROOT")!,
            Environment.GetEnvironmentVariable("ROK_CONSTRUCTION_CATALOG")!,Environment.GetEnvironmentVariable("ROK_GAME_RULES_PATH")!,
            Environment.GetEnvironmentVariable("ROK_BUILDING_RULES_PATH")!),
            Environment.GetEnvironmentVariable("ROK_ORDINARY_MILITARY_UPGRADE_RULES") is { } military?File.ReadAllBytes(military):null);
        Dictionary<string,JsonElement>[] Table(string name)=>recovered.Input.Table(name);
        var root=Environment.GetEnvironmentVariable("ROK_LANDING_ROOT")!;var test=Environment.GetEnvironmentVariable("ROK_RETAINED_TEST_ROOT")!;
        var itemCatalog=Path.Combine(root,"data/native-hero-experience-catalog-20260927/tables.json");
        var heroCatalog=Path.Combine(root,"data/native-power-catalog-20260927/tables.json");
        var retained=VerifiedRestoredDocuments.Load(Path.Combine(test,"features/scout-exploration/20261002T094651681779Z-source/after-sql.json"));
        var itemCodec=Rok.Inventory.NativeItemDocumentCodec.FromRecoveredSchema(input,itemCatalog,retained);
        var ddl=Environment.GetEnvironmentVariable("ROK_TRAINING_COUNT_DDL");var expression=Environment.GetEnvironmentVariable("ROK_TRAINING_COUNT_EXPRESSION");
        var countHistory=ddl is null || expression is null?null:VerifiedNativeTrainingCountHistoryAdmission.FromCoordinatorPins(ddl,expression);
        var speedups=NativeBuildingSpeedups.FromConfiguration(Environment.GetEnvironmentVariable("ROK_RECOVERY_RULE_EXTENSIONS"),itemCodec,retained,itemCatalog,
            recovered.CityUpgrades,recovered.Input,countHistory)??throw new InvalidDataException("Configured inventory continuation required");
        var heroCodec=NativeHeroDocumentCodec.FromRecoveredSchema(input,heroCatalog,retained);
        using(var progression=new Rok.Progression.NativeHeroXpTransactionStore(connection,heroCodec,itemCodec,itemCatalog))
        {progression.AdmitRetainedReadOnlyHistory(retained);progression.Initialize();progression.AdmitRetainedItemContinuation(speedups.Inventory);}
        var protocol=new VersionedProtocolAdapter(input);
        var time=new ManualTime();
        var items=Table("items_items").Select(r=>r["ID"].GetInt32()).ToHashSet();
        var combat=LocalCombatRules.FromTables(Table,combatSettings);
        var arenaRules=new LocalArenaRules(arenaSettings,combat,Table);
        LocalArenaStore OpenArena()=>new(connection,arenaRules,new LocalRewardGranter(connection,items.Contains,speedups.Inventory,time));
        var arena=OpenArena();
        var arenaWire=new LocalArenaWire(protocol,arena);
        arena.RewardBody=arenaWire.RewardMailBody;

        using var db=new NpgsqlConnection(connection);db.Open();
        object? Sql(string sql,params object[] args){using var c=new NpgsqlCommand(sql,db);foreach(var a in args)c.Parameters.AddWithValue(a);var v=c.ExecuteScalar();return v is DBNull?null:v;}
        long Item(long ch,int id)=>Sql("SELECT item_count FROM native_item_state WHERE character_id=$1 AND item_id=$2",ch,id) as long? ?? 0;
        long Res(long ch,string kind)=>(long)Sql("SELECT amount FROM resources WHERE character_id=$1 AND kind=$2",ch,kind)!;
        VersionedProtocolAdapter.GatewayFrame Req(string api,Dictionary<string,object?> fields)
        {
            var bytes=protocol.Frame(api,fields);
            if(!protocol.TryDecodeFrame(bytes,out var frame,out _) || frame is null)throw new InvalidDataException("Request did not round-trip");
            return frame with{Fields=frame.Fields??new Dictionary<string,object?>()};
        }
        List<Decoded> Decode(byte[]? bytes)
        {
            var list=new List<Decoded>();
            for(var offset=0;bytes is not null && offset<bytes.Length;)
            {
                if(!protocol.TryDecodeFrame(bytes.AsSpan(offset),out var frame,out var used) || frame is null || used<=0)throw new InvalidDataException("Undecodable frame");
                list.Add(new(frame.ApiName??"",frame.Fields??new Dictionary<string,object?>()));offset+=used;
            }
            return list;
        }
        List<Decoded> All(LocalEventReply r)=>Decode(r.Head.Concat(r.Tail).ToArray());
        static long N(object? v)=>Convert.ToInt64(v,System.Globalization.CultureInfo.InvariantCulture);
        static List<IReadOnlyDictionary<string,object?>> L(IReadOnlyDictionary<string,object?> f,string k)=>
            f.GetValueOrDefault(k) is System.Collections.IEnumerable e && f[k] is not string?e.Cast<IReadOnlyDictionary<string,object?>>().ToList():[];
        static IReadOnlyDictionary<string,object?> D(IReadOnlyDictionary<string,object?> f,string k)=>(IReadOnlyDictionary<string,object?>)f[k]!;
        static int CommCode(List<Decoded> frames,int api)=>(int)N(frames.Last(d=>d.Name=="ApiCommAck" && N(d.Fields["Api"])==api).Fields["Code"]);
        void Proof(long ch,string label)
        {
            using var tx=db.BeginTransaction();speedups.Inventory.Verify(db,tx,ch,ch);tx.Rollback();
            Check(true,label+": inventory journal verifies");
        }
        long Pid(long ch)=>LocalMailStore.PlayerId(ch);

        if(seedDefenseCharacter>0)
        {
            // scripts/Test-LocalArenaLyceum.ps1 -SeedDefense: one regular defence (owned commander, 5000 T1 infantry) for the client
            // test, through the regular store (the character needs City Hall >= arena.unlockCityHall already; nothing else is changed).
            var hero=(int)(Sql("SELECT min(hero_id) FROM native_hero_state WHERE character_id=$1",seedDefenseCharacter) as int? ?? 0);
            var account=(long)Sql("SELECT account_id FROM characters WHERE id=$1",seedDefenseCharacter)!;
            var code=arena.SetDefense(account,seedDefenseCharacter,[new(1,hero,0,new Dictionary<int,long>{[1]=5000})]);
            Check(code==LocalArenaStore.Ok,"seed-defence-character-"+seedDefenseCharacter+"-hero-"+hero);
            Console.WriteLine("ARENA_SEED_DEFENSE_DONE");
            return;
        }
        // ---- 0. test setup on the clone: City Hall 11 for both characters (canyon unlock 10, Library 11)
        foreach(var ch in new[]{1L,2L})
            Sql("UPDATE buildings SET level=greatest(level,11) WHERE character_id=$1 AND kind='city_hall'",ch);
        Check(arena.Hall(1)>=11 && arena.Hall(2)>=11,"setup-city-hall-11");

        // ---- 1. original tables
        Check(arenaRules.Positions.Count==16 && arenaRules.Position(1).X==442.5f && arenaRules.Position(9).DirX==-1f,"positions-16-slots-pvp_asynchronous_Postion");
        Check(arenaRules.BaseScore==1500 && arenaRules.KFactor==32 && arenaRules.MaxTicks==120,"const-basic-score-k-battle-time");
        Check(arenaRules.DailyRewards.Count==10 && arenaRules.SeasonRewards.Count==10 && arenaRules.DailyRewards[0].RankFrom==1 && arenaRules.DailyRewards[0].RankTo==1 &&
              arenaRules.DailyRewards[1].RankFrom==2 && arenaRules.DailyRewards[1].RankTo==3 && arenaRules.DailyRewards.All(b=>b.Loots.Length>0),"rank-reward-brackets-daily-and-season");
        Check(arenaRules.WinLoots.Length>0 && arenaRules.LoseLoots.Length>0 && arenaRules.GemPrices.Length>0,"fight-rewards-and-gem-prices");
        var (d1,_)=arenaRules.ScoreDelta(1500,1500,true);var (d2,dd2)=arenaRules.ScoreDelta(1500,1500,false);
        Check(d1==16 && d2==-16 && dd2==16,"elo-k32-even-scores");

        // ---- 2. battle menu and kingdom milestones
        var menu=All(arenaWire.Handle(Req("ApiBattleMenuReq",new()),1,1));
        var battle0=L(menu[0].Fields,"Battle")[0];
        Check(menu[0].Name=="ApiBattleMenuNtf" && N(battle0["Id"])==2 && N(battle0["Unlock"])==3 && N(menu[0].Fields["ArenaMaxTimes"])==5 && CommCode(menu,7603)==1,
            "battle-menu-sunset-canyon-unlocked");
        var evo=All(arenaWire.Handle(Req("ApiKingdomEvolutionReq",new()),1,1));
        var milestones=L(evo[0].Fields,"Milestones");
        var current=milestones.FindIndex(m=>m["Actived"] is true)+1;var index105=milestones.FindIndex(m=>N(m["Id"])==105)+1;
        Check(evo[0].Name=="ApiKingdomEvolutionNtf" && milestones.Count==6 && index105>0 && index105<current && CommCode(evo,3033)==1,"kingdom-milestone-105-finished-for-client");

        // ---- 3. rank list before any defence
        var rank=All(arenaWire.Handle(Req("ApiArenaRankListReq",new(){["IsLostLandArena"]=false}),1,1)).Single();
        var self=D(rank.Fields,"Self");var tickets=D(rank.Fields,"TicketInfo");
        Check(rank.Name=="ApiArenaRankListAck" && L(rank.Fields,"IdPosList").Count==16 && N(self["Rank"])==0 && N(self["Score"])==1500 && N(tickets["DailyTicket"])==5 &&
              N(tickets["DailyTicketMax"])==5 && N(tickets["SeasonTs"])>time.Ms,"rank-list-16-positions-unranked-1500-five-free");
        var ticketNtf=Decode(arenaWire.TicketNtf(1)).Single();
        Check(ticketNtf.Name=="ApiArenaTicketNtf" && N(ticketNtf.Fields["DailyTicket"])==5 && ticketNtf.Fields["Forbid"] is false,"ticket-ntf-login-state");
        // Client test arena-001: AutoSave false switched the lineup to DIY heroes (4337) and a CurStage in the 424 answer fired
        // EVENT_ASSIST_STAGE_CHANGED before UIObjectSendTroopsMain set CurShowHeroNum (Lua error, client exit).
        var backup=All(arenaWire.Handle(Req("ApiArenaBackUpInfoReq",new()),1,1)).Single();
        Check(backup.Name=="ApiArenaBackUpInfoAck" && backup.Fields["AutoSave"] is true,"backup-info-autosave-live-commanders");
        var assistFrame=Req("ApiHeroAssistQueryReq",new(){["Type"]=2});
        var assist=All(arenaWire.Handle(assistFrame,1,1)).Single();
        Check(arenaWire.Handles(assistFrame) && assist.Name=="ApiHeroAssistQueryAck" && !assist.Fields.ContainsKey("CurStage"),"hero-assist-query-without-curstage");
        var lost=All(arenaWire.Handle(Req("ApiArenaRankListReq",new(){["IsLostLandArena"]=true}),1,1));
        Check(CommCode(lost,9606)==5058,"lost-land-canyon-not-available");

        // ---- 4. defence (9612)
        Dictionary<string,object?> Troop(int pos,int hero,int unit,long count,int hero2=0)
        {
            var heroes=new List<object>{new Dictionary<string,object?>{["HeroId"]=hero,["Label"]=1,["Level"]=1,["Awaked"]=false,["FormationId"]=0}};
            if(hero2>0)heroes.Add(new Dictionary<string,object?>{["HeroId"]=hero2,["Label"]=2,["Level"]=1,["Awaked"]=false,["FormationId"]=0});
            return new(){["Troop"]=new Dictionary<string,object?>{["Heros"]=heroes.ToArray(),["Units"]=new object[]{new Dictionary<string,object?>{["UnitId"]=unit,["Count"]=count}},["Id"]=-1},["PosIdx"]=pos};
        }
        int Defence(long ch,params Dictionary<string,object?>[] troops)=>CommCode(All(arenaWire.Handle(Req("ApiArenaSetDefenceReq",new(){["Troops"]=troops,["IsLostLandArena"]=false}),ch,ch)),9612);
        Check(Defence(2,Troop(1,3,1,1000))==LocalArenaStore.TroopErr,"defence-foreign-commander-5042");
        Check(Defence(2,Troop(1,14,1,0))==LocalArenaStore.TroopNumErr || Defence(2,Troop(1,14,1,0))==LocalArenaStore.TroopUnitErr,"defence-empty-units-refused");
        Check(Defence(2,Troop(1,14,1,arenaSettings.MaxUnitsPerTroop+1))==LocalArenaStore.TroopUnitErr,"defence-too-many-units-5070");
        Check(Defence(2,Troop(1,14,99999,10))==LocalArenaStore.TroopUnitErr,"defence-unknown-unit-5070");
        Check(Defence(2,Troop(17,14,1,10))==LocalArenaStore.PosIdxErr,"defence-bad-position-5043");
        Check(Defence(2)==LocalArenaStore.TroopNumErr,"defence-without-troops-5069");
        Check(Defence(2,Troop(9,14,1,6000))==LocalArenaStore.Ok,"defence-saved");
        var stored=arena.Defense(1,Pid(2))!;
        Check(stored.Troops.Length==1 && stored.Troops[0].PosIdx==1 && stored.Troops[0].Units[1]==6000 && stored.Troops[0].HeroLevel==(int)N(Sql("SELECT (message->>'Level')::int FROM native_hero_state WHERE character_id=2 AND hero_id=14")),
            "defence-normalized-own-side-and-server-commander-level");
        var rank2=All(arenaWire.Handle(Req("ApiArenaRankListReq",new(){["IsLostLandArena"]=false}),2,2)).Single();
        Check(N(D(rank2.Fields,"Self")["Rank"])==1 && L(D(rank2.Fields,"Self"),"troops").Count==1 && L(rank2.Fields,"Lists").Count==1,"defender-ranked-with-troops");

        // ---- 5. challenge list (9608)
        var challenge=All(arenaWire.Handle(Req("ApiArenaChallengeListReq",new(){["IsLostLandArena"]=false}),1,1)).Single();
        var opponents=L(challenge.Fields,"ChallengeList");
        var bots=opponents.Where(o=>N(D(o,"Player")["PlayerId"])>=LocalArenaStore.BotPlayerBase).ToList();
        Check(challenge.Name=="ApiArenaChallengeListAck" && opponents.Count==3 && opponents.Any(o=>N(D(o,"Player")["PlayerId"])==Pid(2)) && bots.Count==2 &&
              challenge.Fields["Robot"] is true && bots.All(b=>((string)D(b,"Player")["Name"]!).StartsWith("LC_BATTLEFIELD_JJC_ROBOT",StringComparison.Ordinal) && L(b,"troops").Count>0),
            "challenge-list-real-defence-plus-two-bots");
        var view=All(arenaWire.Handle(Req("ApiArenaGetDefenceReq",new(){["TargetId"]=Pid(2),["IsLostLandArena"]=false}),1,1)).Single();
        Check(view.Name=="ApiArenaGetDefenceAck" && L(D(view.Fields,"Info"),"troops").Count==1,"defence-view-9615");

        // ---- 6. fights (9610)
        LocalEventReply FightReply(long ch,long target,params Dictionary<string,object?>[] troops)=>
            arenaWire.Handle(Req("ApiArenaFightReq",new(){["TargetPlayerId"]=target,["Troops"]=troops,["Robot"]=true,["IsLostLandArena"]=false}),ch,ch);
        var atkScore0=1500;var defScore0=1500;
        var fight=All(FightReply(1,Pid(2),Troop(1,14,1,20000)));
        var info=fight.Single(f=>f.Name=="ApiArenaFightAck").Fields;
        var atkWin=info["AtkWin"] is true;
        Check(N(info["AtkScoreDelta"])==-N(info["DefScoreDelta"]) && N(info["AtkScore"])==atkScore0+N(info["AtkScoreDelta"]) && N(info["DefScore"])==defScore0+N(info["DefScoreDelta"]) &&
              D(info,"FightId")["FightId"] is string { Length:>0 } && L(info,"AtkTroopsResult").Count==1 && L(info,"DefTroopsResult").Count==1 &&
              N(L(info,"DefTroopsResult")[0]["Total"])==6000,"fight-real-defence-scores-results");
        Check(atkWin,"fight-20000-against-6000-attacker-wins");
        Check(fight.Any(f=>f.Name=="ApiArenaTicketNtf" && N(f.Fields["DailyTicket"])==4),"fight-uses-free-attempt");
        Check(arenaSettings.Replay || (string)D(info,"FightId")["FightId"]! =="DUMMY","fight-id-dummy-without-replay");
        var hist1=All(arenaWire.Handle(Req("ApiArenaHistoryReq",new(){["IsLostLandArena"]=false}),1,1)).Single();
        var hist2=All(arenaWire.Handle(Req("ApiArenaHistoryReq",new(){["IsLostLandArena"]=false}),2,2)).Single();
        Check(L(hist1.Fields,"List").Count==1 && L(hist2.Fields,"List").Count==1 && N(D(L(hist2.Fields,"List")[0],"Attacker")["PlayerId"])==Pid(1),"history-for-attacker-and-defender");
        var infoAck=All(arenaWire.Handle(Req("ApiArenaInfoReq",new()),2,2)).Single();
        Check(N(infoAck.Fields["LastBeChallangeTime"])>0 && N(infoAck.Fields["LastLostBeChallangeTime"])>0,"defender-attack-stamps-9625");
        var wrongTarget=All(FightReply(1,Pid(2),Troop(1,14,1,100)));
        Check(CommCode(wrongTarget,9610)==LocalArenaStore.TargetErr,"fight-needs-a-fresh-challenge-list-5040");
        // Against a bot: the bot score never changes.
        void NewList()=>All(arenaWire.Handle(Req("ApiArenaChallengeListReq",new(){["IsLostLandArena"]=false}),1,1));
        NewList();
        var bot=arena.Challenge(1,1).First(e=>e.Bot);
        var botFight=All(FightReply(1,bot.Brief.PlayerId,Troop(1,14,1,30000))).Single(f=>f.Name=="ApiArenaFightAck").Fields;
        Check(N(botFight["DefScoreDelta"])==0 && D(botFight,"DefPlayer")["Name"] is string botName && botName.StartsWith("LC_BATTLEFIELD_JJC_ROBOT",StringComparison.Ordinal),"fight-bot-virtual-defender");
        // Determinism of the battle formula.
        LocalArenaFighter F(int slot,bool atk,long units)=>new(){Slot=slot,Attacker=atk,Troop=new(1,14,10,1,false,0,0,0,false,0,new Dictionary<int,long>{[1]=units}),
            Units=new(){[1]=units},Start=new(){[1]=units}};
        var b1=arenaRules.Fight([F(0,true,10000),F(1,true,5000)],[F(0,false,9000)]);var b2=arenaRules.Fight([F(0,true,10000),F(1,true,5000)],[F(0,false,9000)]);
        Check(b1.AttackerWins==b2.AttackerWins && b1.Ticks==b2.Ticks && b1.Fighters.Select(f=>f.Total).SequenceEqual(b2.Fighters.Select(f=>f.Total)) && b1.Log.Length==b1.Ticks,
            "battle-deterministic-with-tick-log");
        var even=arenaRules.Fight([F(0,true,5000)],[F(0,false,5000)]);
        Check(!even.AttackerWins,"equal-troops-defence-holds");
        // Replay frames (arena.replay): decodable FTEFightInfo, both sides registered in the first 30 messages.
        var record=arena.History(1)[0].Record;
        var replay=new LocalArenaReplay(protocol,arenaRules).Build(record,b1);
        var msgs=L(protocol.DecodePayload("FTEFightInfo",replay),"Msgs");
        var squares=msgs.Take(30).Where(m=>N(m["Api"])==protocol.ApiId("ApiSquareUpdateNtf"))
            .Select(m=>D(D(protocol.DecodePayload("SquareUpdateNtf",(byte[])m["EncodedPayload"]!),"Square"),"Char")).ToList();
        Check(msgs.Count>10 && squares.Any(c=>N(c["AllianceId"])==1) && squares.Any(c=>N(c["AllianceId"])==2) &&
              msgs.Any(m=>N(m["Api"])==protocol.ApiId("ApiAttackNtf")) && msgs.Any(m=>N(m["Api"])==protocol.ApiId("ApiTickNtf")) && LocalArenaReplay.Crc32(replay)!=0,
            "replay-ftefightinfo-squares-attacks-ticks");

        // ---- 7. attempts: free -> Challenge Ticket item -> gems -> refused
        while(arena.TicketsOf(1).DailyFree>0){NewList();var t=arena.Challenge(1,1).First(e=>e.Bot);All(FightReply(1,t.Brief.PlayerId,Troop(1,14,1,30000)));}
        Check(arena.TicketsOf(1).DailyFree==0,"five-free-attempts-used");
        var grantTickets=arena.Rewards.Grant(1,1,"arena-check","tickets",[new LocalLoot(2,arenaSettings.TicketItem,1)]);
        Check(grantTickets.Success && Item(1,arenaSettings.TicketItem)>=1,"test-allocation-challenge-ticket");
        var ticketsBefore=Item(1,arenaSettings.TicketItem);var gemsBefore=Res(1,"gems");
        NewList();var tgt=arena.Challenge(1,1).First(e=>e.Bot);
        var ticketFight=FightReply(1,tgt.Brief.PlayerId,Troop(1,14,1,30000));
        Check(Item(1,arenaSettings.TicketItem)==ticketsBefore-1 && Res(1,"gems")==gemsBefore && ticketFight.ItemEventId>0,"ticket-item-used-after-free-attempts");
        Proof(1,"ticket-item");
        if(arenaSettings.Gems.Enabled)
        {
            Sql("UPDATE resources SET amount=greatest(amount,$2) WHERE character_id=$1 AND kind='gems'",1L,arenaRules.GemPrices.Take(arenaSettings.Gems.MaxPerDay).Sum());
            var gems0=Res(1,"gems");var t0=arena.TicketsOf(1);
            Check(t0.GemAttempts==arenaSettings.Gems.MaxPerDay && t0.Tickets==t0.GemAttempts+t0.TicketItems && t0.NextGemPrice==arenaRules.GemPrice(1),"gem-attempts-shown-as-tickets");
            NewList();var g=arena.Challenge(1,1).First(e=>e.Bot);
            var gemFight=All(FightReply(1,g.Brief.PlayerId,Troop(1,14,1,30000)));
            Check(Res(1,"gems")==gems0-arenaRules.GemPrice(1) && gemFight[0].Name=="ApiResourceNtf","gem-attempt-charges-first-price");
            Sql("UPDATE resources SET amount=0 WHERE character_id=$1 AND kind='gems'",1L);
            NewList();var h=arena.Challenge(1,1).First(e=>e.Bot);
            Check(CommCode(All(FightReply(1,h.Brief.PlayerId,Troop(1,14,1,30000))),9610)==LocalArenaStore.TicketErr,"no-attempt-left-5044");
        }

        // ---- 8. restart: a new store instance reads the same state
        var reopened=OpenArena();
        Check(reopened.Defense(1,Pid(2))!.Troops[0].Units[1]==6000 && reopened.History(1).Length==arena.History(1).Length,"restart-defence-and-history-persist");

        // ---- 9. settlement: next day (daily rewards, rank history), next season (season rewards, score reset)
        var scoreBefore=(int)Sql("SELECT score FROM local_arena_v1_players WHERE character_id=1")!;
        Check(scoreBefore!=1500,"score-changed-before-settlement");
        time.Set(LocalArenaStore.Clock.NextDayResetMs(time.Ms)+60_000);
        arena.Settle();
        var daily=arena.Rewards.Rows(1,LocalArenaStore.DailySource);
        Check(daily.Length==1 && daily[0].Gains.Length>0,"daily-rank-reward-booked-without-mail");
        var hist=All(arenaWire.Handle(Req("ApiArenaRankHistoryReq",new(){["Daily"]=true}),1,1)).Single();
        Check(L(hist.Fields,"Data").Count==1 && L(hist.Fields,"SelfRank").Count==1 && N(L(hist.Fields,"SelfRank")[0]["Score"])==scoreBefore,"rank-history-daily-snapshot");
        // AsyncPVPHandler proto 13: day = floor(Id/10), tab date os.date("!*t",(day-1)*DAY_SEC) = the settled day; SelfRank.Index = day
        // (client test inst100-001: Id in seconds -> os.date nil -> Lua error AsyncPVPHandler.lua:315).
        var histDay=N(L(hist.Fields,"Data")[0]["Id"])/10;
        Check(histDay>0 && (histDay-1)*86_400_000L==LocalArenaStore.Clock.NextDayResetMs(time.Ms)-2*86_400_000L &&
              N(L(hist.Fields,"SelfRank")[0]["Index"])==histDay,"rank-history-daily-id-is-day-number-of-settled-day");
        arena.Settle();
        Check(arena.Rewards.Rows(1,LocalArenaStore.DailySource).Length==1,"daily-settlement-once");
        Check(arena.TicketsOf(1).DailyFree==5,"daily-attempts-reset");
        time.Set(arena.SeasonEndMs(arena.Season(time.Ms))+60_000);
        arena.Settle();
        // Run on a Sunday (UTC), the daily step above already crosses the Monday season change and books that season too: then two rows.
        var seasonRows=arena.Rewards.Rows(1,LocalArenaStore.SeasonSource).Length;
        Check(seasonRows==(DateTimeOffset.UtcNow.DayOfWeek==DayOfWeek.Sunday?2:1) && (int)Sql("SELECT score FROM local_arena_v1_players WHERE character_id=1")! ==1500 &&
              (int)Sql("SELECT score FROM local_arena_v1_players WHERE character_id=2")! ==1500,"season-rewards-and-score-reset");
        var mailBody=arenaWire.RewardMailBody(arena.Snapshots("season",1)[0],1,false);
        var decodedMail=protocol.DecodePayload("ArenaRewardMailReport",mailBody);
        Check(decodedMail["DailyReward"] is false && N(decodedMail["Rank"])==1 && L(decodedMail,"Ranks").Count>0,"reward-mail-body-arenarewardmailreport");
        Proof(1,"arena-end");

        // ================================================================ Lyceum of Wisdom
        var lyceumRules=new LocalLyceumRules(dailySettings,Table);
        Check(lyceumRules.Pool.Count==50 && lyceumRules.Texts.Count==50 && lyceumRules.Questions==10 && lyceumRules.HelpCredit==3 && lyceumRules.OpenSeconds==1 && lyceumRules.CloseSeconds==82800 &&
              lyceumRules.Thresholds.Select(t=>t.Points).SequenceEqual(new[]{30,60,70,80,90,100}) && lyceumRules.Thresholds.All(t=>t.Loots.Length>0),
            "lyceum-tables-pool-window-thresholds");
        // Client test arena-001: Data "" left question and answers empty (no QUIZ_* texts in this client). Data must be the JSON
        // {"Q":text,"C":[4 options]} that ExaminationV2Handler proto 23 shows literally.
        bool QuestionText(IReadOnlyDictionary<string,object?> q)
        {
            if(q["Data"] is not string { Length:>0 } data)return false;
            using var json=JsonDocument.Parse(data);
            var c=json.RootElement.GetProperty("C");
            return json.RootElement.GetProperty("Q").GetString() is { Length:>5 } && c.GetArrayLength()==4 &&
                c.EnumerateArray().Select(x=>x.GetString()).Where(x=>!string.IsNullOrWhiteSpace(x)).Distinct().Count()==4;
        }
        Check(lyceumRules.Texts.Values.All(t=>t.Solution is >=1 and <=4 && t.Options.Distinct().Count()==4) &&
              lyceumRules.Texts.Values.Select(t=>t.Solution).Distinct().Count()==4 && lyceumRules.Pool.All(q=>lyceumRules.Texts[q.Id].Solution==q.Solution),
            "lyceum-own-catalogue-50-questions-solutions-spread");
        using(var clientSource=JsonDocument.Parse("""{"lyceum":{"enabled":true,"revision":"local-lyceum-v1","questionSource":"client"}}"""))
        {
            var clientRules=new LocalLyceumRules(LocalLyceumSettings.Parse(clientSource.RootElement)!,Table);
            Check(clientRules.Pool.Count>=400 && clientRules.Data(clientRules.Pool[0].Id)=="","lyceum-client-table-source-still-available");
        }
        var lyceum=new LocalLyceumStore(connection,lyceumRules,new LocalRewardGranter(connection,items.Contains,speedups.Inventory,time));
        var lyceumWire=new LocalLyceumWire(protocol,lyceum);
        // Inside the daily window: next day 01:00 UTC.
        time.Set(LocalLyceumStore.Clock.NextDayResetMs(time.Ms)+3_600_000);
        var day=lyceum.Today;
        List<Decoded> Ly(long ch,string api,Dictionary<string,object?> fields)=>All(lyceumWire.Handle(Req(api,fields),ch,ch));
        var detail=Ly(1,"ApiContestDetailReq",new()).Single();
        Check(detail.Name=="ApiContestDetailAck" && detail.Fields["Closed"] is false && N(detail.Fields["DayTS"])==lyceum.DayStartMs(day) &&
              L2(detail.Fields,"WDays").Count==7 && L2(detail.Fields,"MDays").Count==42 && !detail.Fields.ContainsKey("Daily"),"lyceum-detail-open-without-paper");
        var his=Ly(1,"ApiContestHisResultReq",new()).Single();
        Check(L(his.Fields,"RS").Count==1 && N(L(his.Fields,"RS")[0]["DayTS"])==lyceum.DayStartMs(day),"lyceum-history-always-today");
        Check(CommCode(Ly(1,"ApiContestStartReq",new(){["Type"]=2}),952)==LocalLyceumStore.InvalidType,"lyceum-only-daily-paper-9101");
        var started=Ly(1,"ApiContestStartReq",new(){["Type"]=1}).Single();
        var paper=D(started.Fields,"Daily");var questions=L(paper,"Questions");
        Check(started.Name=="ApiContestStartAck" && questions.Count==10 && N(paper["Status"])==1 && N(paper["CurIdx"])==0 && N(paper["HelpCredit"])==3 &&
              questions.All(q=>N(q["Solution"])==0 && N(q["Answer"])==0 && QuestionText(q)) && N(paper["EndTS"])==lyceum.CloseMs(day),"lyceum-start-ten-questions-with-own-texts");
        Check(CommCode(Ly(1,"ApiContestStartReq",new(){["Type"]=1}),952)==LocalLyceumStore.AlreadyStarted,"lyceum-second-start-9110");
        Check(CommCode(Ly(1,"ApiContestAnswerReq",new(){["Type"]=1,["QID"]=(int)N(questions[1]["Id"]),["Answer"]=1}),954)==LocalLyceumStore.QuestionMismatch,"lyceum-wrong-question-9107");
        var stored1=lyceum.Paper(1,day)!;
        var items9506=Item(1,36);
        List<Decoded> last=[];
        for(var i=0;i<10;i++)last=Ly(1,"ApiContestAnswerReq",new(){["Type"]=1,["QID"]=stored1.Questions[i].Id,["Answer"]=stored1.Questions[i].Solution});
        var finalAck=last.Single(f=>f.Name=="ApiContestAnswerAck").Fields;
        Check(N(finalAck["PaperStatus"])==2 && N(finalAck["CurIdx"])==10 && N(finalAck["RightNum"])==10 && N(D(finalAck,"Question")["Solution"])==stored1.Questions[9].Solution &&
              L(D(finalAck,"AccLoots"),"Loots").Count>0 && QuestionText(D(finalAck,"Question")),"lyceum-ten-right-answers-accloots");
        Check(lyceum.Rewards.Rows(1,LocalLyceumStore.Source,"d"+day+":p").Length==6 && Item(1,36)>items9506,"lyceum-six-threshold-rewards-booked");
        Proof(1,"lyceum-rewards");
        var after=Ly(1,"ApiContestDetailReq",new());
        // The 950 callback sends 968 at once; 974 must come after the 968 ack (ReqHistoryInfos is a no-op while 968 is pending;
        // client test inst100-002: with 974 on the 950 reply the ranking window never opened).
        Check(N(D(after[0].Fields,"Daily")["Status"])==2 && N(D(after[0].Fields,"Daily")["Point"])==100 && after.All(f=>f.Name!="ApiContestRankV2Ntf"),
              "lyceum-finished-paper-no-rank-ntf-on-950");
        var hisRank=Ly(1,"ApiContestHisResultReq",new());
        Check(hisRank.Count==2 && hisRank[0].Name=="ApiContestHisResultAck" && hisRank[1].Name=="ApiContestRankV2Ntf" && L(hisRank[1].Fields,"RankList").Count>=1,
              "lyceum-rank-screen-after-968-ack");
        Check(Ly(1,"ApiContestHisResultReq",new()).All(f=>f.Name!="ApiContestRankV2Ntf") && Ly(1,"ApiContestDetailReq",new()).All(f=>f.Name!="ApiContestRankV2Ntf"),
              "lyceum-rank-screen-once");
        // Character 2: help, then wrong answers -> below the first threshold, no AccLoots.
        Ly(2,"ApiContestStartReq",new(){["Type"]=1});
        var p2=lyceum.Paper(2,day)!;
        var help=Ly(2,"ApiContestHelpReq",new(){["Type"]=1,["QID"]=p2.Questions[0].Id}).Single();
        Check(help.Name=="ApiContestHelpAck" && N(help.Fields["HelpCredit"])==2 && N(D(help.Fields,"Question")["Tag"])==2 && N(D(help.Fields,"Question")["Solution"])==0,"lyceum-help-credit-tag2");
        Check(CommCode(Ly(2,"ApiContestHelpReq",new(){["Type"]=1,["QID"]=p2.Questions[0].Id}),956)==LocalLyceumStore.NoHelpCredit,"lyceum-help-once-per-question-9108");
        for(var i=0;i<10;i++)last=Ly(2,"ApiContestAnswerReq",new(){["Type"]=1,["QID"]=p2.Questions[i].Id,["Answer"]=i<2?p2.Questions[i].Solution:p2.Questions[i].Solution%4+1});
        var final2=last.Single(f=>f.Name=="ApiContestAnswerAck").Fields;
        Check(N(final2["PaperStatus"])==2 && N(final2["RightNum"])==2 && !final2.ContainsKey("AccLoots"),"lyceum-below-threshold-no-accloots");
        var stat=Ly(2,"ApiContestStatReq",new(){["Type"]=1,["Index"]=-1}).Single();
        Check(N(stat.Fields["Total"])==2 && N(stat.Fields["Pass"])==1,"lyceum-stats-total-pass");
        var ranking=lyceum.Ranking(day,10);
        Check(ranking.Length==2 && ranking[0].Character==1 && ranking[0].Points==100 && ranking[0].Gem==lyceumSettings.RankGems[0],"lyceum-ranking-points-desc");
        Check(CommCode(Ly(2,"ApiContestQuitReq",new(){["Type"]=1}),961)==1,"lyceum-quit-commack-ok");
        // Next day: rank gems of the previous day (own rule).
        var gems1=Res(1,"gems");
        time.Set(LocalLyceumStore.Clock.NextDayResetMs(time.Ms)+3_600_000);
        lyceum.Settle();
        Check(Res(1,"gems")==gems1+lyceumSettings.RankGems[0] && lyceum.RankGem(1,day)==lyceumSettings.RankGems[0],"lyceum-rank-gems-next-day");
        var his2=Ly(1,"ApiContestHisResultReq",new()).Single();
        Check(L(his2.Fields,"RS").Any(r=>N(r["DayTS"])==lyceum.DayStartMs(day) && N(r["QRight"])==10 && N(r["Point"])==100),"lyceum-history-keeps-yesterday");
        // Client test arena-002: a paper started with table questions (empty texts) is resumed after the switch to own texts.
        using(var clientSource=JsonDocument.Parse("""{"lyceum":{"enabled":true,"revision":"local-lyceum-v1","questionSource":"client"}}"""))
        {
            var oldStore=new LocalLyceumStore(connection,new LocalLyceumRules(LocalLyceumSettings.Parse(clientSource.RootElement)!,Table),
                new LocalRewardGranter(connection,items.Contains,speedups.Inventory,time));
            var today=oldStore.Today;
            var (startCode,old)=oldStore.Start(1,1,1);
            Check(startCode==LocalLyceumStore.Ok && old!.Questions.All(q=>q.Id<LocalLyceumCatalog.FirstId),"lyceum-old-source-paper-started");
            var firstAnswer=oldStore.Answer(1,1,1,old.Questions[0].Id,old.Questions[0].Solution);
            Check(firstAnswer.Code==LocalLyceumStore.Ok,"lyceum-old-source-first-answer");
            var resumed=Ly(1,"ApiContestDetailReq",new()).First(f=>f.Name=="ApiContestDetailAck");
            var rq=L(D(resumed.Fields,"Daily"),"Questions");
            Check(N(rq[0]["Id"])==old.Questions[0].Id && N(rq[0]["Answer"])==old.Questions[0].Solution && N(D(resumed.Fields,"Daily")["CurIdx"])==1 &&
                  rq.Skip(1).All(q=>N(q["Id"])>=LocalLyceumCatalog.FirstId && QuestionText(q)) && rq.Select(q=>N(q["Id"])).Distinct().Count()==10,
                "lyceum-resume-replaces-open-old-questions");
            var next=lyceum.Paper(1,today)!;
            var nextAck=Ly(1,"ApiContestAnswerReq",new(){["Type"]=1,["QID"]=next.Questions[1].Id,["Answer"]=next.Questions[1].Solution}).Single(f=>f.Name=="ApiContestAnswerAck");
            Check(N(nextAck.Fields["CurIdx"])==2 && N(nextAck.Fields["RightNum"])==2,"lyceum-resumed-paper-answers-continue");
        }
        // ================================================================ Lyceum weekend papers (local-lyceum-v2)
        // Schedule and override parsing; without new fields local-lyceum-v1 keeps every day daily (behaviour before v2).
        Check(lyceumSettings.TodayOverride=="off" && lyceumSettings.FinalQualification=="none" && lyceumSettings.Week.SequenceEqual(LocalLyceumSettings.WeekendSchedule) &&
              dailySettings.Week.All(d=>d=="daily") && lyceum.TypeOf(lyceum.Today)==LocalLyceumRules.Normal,
            "lyceum-shipped-v2-sat-contest-sun-final-override-off");
        using(var v1=JsonDocument.Parse("""{"lyceum":{"enabled":true,"revision":"local-lyceum-v1"}}"""))
            Check(LocalLyceumSettings.Parse(v1.RootElement)!.Week.All(d=>d=="daily"),"lyceum-v1-config-every-day-daily");
        using(var v2=JsonDocument.Parse("""{"lyceum":{"enabled":true,"revision":"local-lyceum-v2"}}"""))
        using(var bad=JsonDocument.Parse("""{"lyceum":{"enabled":true,"revision":"local-lyceum-v2","todayOverride":"sunday"}}"""))
        {
            var v2Settings=LocalLyceumSettings.Parse(v2.RootElement)!;
            var refused=false;
            try{LocalLyceumSettings.Parse(bad.RootElement);}catch(InvalidDataException){refused=true;}
            Check(v2Settings.Week.SequenceEqual(new[]{"daily","daily","daily","daily","daily","contest","final"}) && v2Settings.TodayOverride=="off" &&
                  v2Settings.FinalQualification=="none" && refused,"lyceum-v2-default-schedule-mon-fri-daily-sat-contest-sun-final");
            var v2Store=new LocalLyceumStore(connection,new LocalLyceumRules(v2Settings,Table),new LocalRewardGranter(connection,items.Contains,speedups.Inventory,time));
            var mon=LocalLyceumStore.Monday(v2Store.Today)+7; // next week, no override involved
            Check(Enumerable.Range(0,7).Select(k=>v2Store.TypeOf(mon+k)).SequenceEqual(new[]{1,1,1,1,1,2,3}) &&
                  DateTimeOffset.FromUnixTimeMilliseconds(v2Store.DayStartMs(mon)).UtcDateTime.DayOfWeek==DayOfWeek.Monday,"lyceum-v2-weekday-types");
        }
        Environment.SetEnvironmentVariable(LocalLyceumSettings.OverrideVariable,"final");
        try{Check(LocalLyceumSettings.Load(configPath)!.TodayOverride=="final","lyceum-override-environment-variable");}
        finally{Environment.SetEnvironmentVariable(LocalLyceumSettings.OverrideVariable,null);}
        Check(lyceumRules.SupperPaper is {Questions:10,PointsPerQuestion:10,PassPoints:60,Start1:9180,Start2:45180,TimeLimit:360,PreWait:480,HelpCredit:0} &&
              lyceumRules.SupperPaper.Thresholds.Select(t=>t.Points).SequenceEqual(new[]{20,40,60}) && lyceumRules.SupperPaper.TimelineSeconds==205 &&
              lyceumRules.FinalPaper is {Questions:20,PointsPerQuestion:5,PassPoints:80,TimeLimit:380,HelpCredit:0} &&
              lyceumRules.FinalPaper.Thresholds.Select(t=>t.Points).SequenceEqual(new[]{30,50,70,80}) && lyceumRules.FinalPaper.TimelineSeconds==375,
            "lyceum-weekend-const-and-reward-tables");
        // Override off (shipped rules): detail as before, no weekend fields.
        var plain=Ly(1,"ApiContestDetailReq",new()).Single().Fields;
        Check(L2(plain,"WDays").All(t=>N(t)==1) && L2(plain,"MDays").All(t=>N(t)==1) && plain["EnableFinal"] is false && plain["EnableSupper"] is false &&
              N(plain["TestStartTS"])==0 && !plain.ContainsKey("Supper") && !plain.ContainsKey("Final"),"lyceum-override-off-detail-unchanged");
        foreach(var (kind,type,key,dayType,questionCount,pass,perQuestion) in new[]{("contest",2,"Supper",2,10,60,10),("final",3,"Final",4,20,80,5)})
        {
            var wSettings=dailySettings with{TodayOverride=kind};
            var w=new LocalLyceumStore(connection,new LocalLyceumRules(wSettings,Table),new LocalRewardGranter(connection,items.Contains,speedups.Inventory,time));
            var wWire=new LocalLyceumWire(protocol,w);
            List<Decoded> W(long ch,string api,Dictionary<string,object?> fields)=>All(wWire.Handle(Req(api,fields),ch,ch));
            // Character 2 books no items here: its City Hall 11 comes from the raw test setup (step 0), which the item continuation
            // check of a reward grant rejects ("Completed building state differs"); papers, points, windows and ranking are the same store.
            var w2Wire=new LocalLyceumWire(protocol,new LocalLyceumStore(connection,new LocalLyceumRules(wSettings,Table),new LocalRewardGranter(connection,_=>false,speedups.Inventory,time)));
            List<Decoded> W2(string api,Dictionary<string,object?> fields)=>All(w2Wire.Handle(Req(api,fields),2,2));
            var wDay=w.Today;var name=kind+"-"+LocalLyceumRules.Name(type);
            var d0=W(1,"ApiContestDetailReq",new()).Single().Fields;
            var testStart=N(d0["TestStartTS"]);
            Check(N(L2(d0,"WDays")[(int)(wDay-LocalLyceumStore.Monday(wDay))])==dayType && L2(d0,"MDays").Count(t=>N(t)==dayType)==1 &&
                  testStart>=time.Ms+wSettings.TestLeadSeconds*1000L && testStart%60_000==0 && N(d0["TestEndTS"])==testStart+w.Rules.Contest(type)!.TimeLimit*1000 &&
                  (type==3?d0["EnableFinal"] is true:d0["EnableSupper"] is true) && !d0.ContainsKey(key),name+"-detail-day-type-and-test-round");
            Check(CommCode(W(1,"ApiContestStartReq",new(){["Type"]=1}),952)==LocalLyceumStore.InvalidType,name+"-daily-start-refused-9101");
            var wStart=W(1,"ApiContestStartReq",new(){["Type"]=type}).Single();
            var wPaper=D(wStart.Fields,key);var start=N(wPaper["StartTS"]);
            Check(wStart.Name=="ApiContestStartAck" && N(wPaper["PaperType"])==type && L(wPaper,"Questions").Count==questionCount && N(wPaper["Status"])==1 &&
                  N(wPaper["HelpCredit"])==0 && N(wPaper["EndTS"])==start+w.Rules.Contest(type)!.TimeLimit*1000 && N(wStart.Fields["TestStartTS"])==start &&
                  L(wPaper,"Questions").All(q=>QuestionText(q)),name+"-start-paper-"+questionCount+"-questions");
            var wStored=w.Paper(1,wDay,type)!;
            Check(CommCode(W(1,"ApiContestAnswerReq",new(){["Type"]=type,["QID"]=wStored.Questions[0].Id,["Answer"]=wStored.Questions[0].Solution}),954)==LocalLyceumStore.NotStartTimeGap,
                name+"-answer-before-round-9105");
            time.Set(start+1_000);
            List<Decoded> wLast=[];
            for(var i=0;i<questionCount;i++)wLast=W(1,"ApiContestAnswerReq",new(){["Type"]=type,["QID"]=wStored.Questions[i].Id,["Answer"]=wStored.Questions[i].Solution});
            var wAck=wLast.Single(f=>f.Name=="ApiContestAnswerAck").Fields;
            // Client: victory window when AccLoots present and RightNum * PointPerQ >= 60 (CTSupper) / 80 (CTFinal).
            Check(N(wAck["Type"])==type && N(wAck["PaperStatus"])==2 && N(wAck["RightNum"])==questionCount && N(wAck["RightNum"])*perQuestion==100 &&
                  N(wAck["RightNum"])*perQuestion>=pass && L(D(wAck,"AccLoots"),"Loots").Count>0,name+"-all-right-100-points-accloots-victory");
            Check(w.Rewards.Rows(1,LocalLyceumStore.Source,"d"+wDay+":t"+type+":p").Length==w.Rules.Contest(type)!.Thresholds.Count(t=>t.Loots.Any(w.Rewards.Admitted)),name+"-threshold-rewards-booked");
            Proof(1,name+"-rewards");
            var wAfter=W(1,"ApiContestDetailReq",new());
            Check(N(D(wAfter[0].Fields,key)["Status"])==2 && N(D(wAfter[0].Fields,key)["Point"])==100 && N(wAfter[0].Fields["TestStartTS"])==start &&
                  wAfter.All(f=>f.Name!="ApiContestRankV2Ntf"),name+"-finished-paper-keeps-round-no-974-on-950");
            // Weekend ranking (client test inst200-005: victory window waited forever): the 968 ack carries no 974; the 974 is pushed
            // alone RankPushDelayMs later, and the client's own 968 (ReqHistoryInfos) within RankConfirmSeconds confirms it.
            var rankPushes=new List<byte[]>();
            LocalInstanceMaps.Push=(player,bytes)=>{lock(rankPushes)if(player==1_000_001)rankPushes.Add(bytes);return Task.FromResult(1);};
            time.Set(start+w.Rules.Contest(type)!.TimelineSeconds*1000L+1_000); // the victory window opens after the last answer is shown
            var wHis=W(1,"ApiContestHisResultReq",new());
            var today=L(wHis[0].Fields,"RS").Single(r=>N(r["DayTS"])==w.DayStartMs(wDay));
            Check(wHis.Count==1 && N(today["Type"])==type && N(today["Point"])==100,name+"-968-ack-without-974");
            for(var i=0;i<40;i++){lock(rankPushes)if(rankPushes.Count>0)break;Thread.Sleep(100);}
            List<Decoded> pushedRank;lock(rankPushes)pushedRank=rankPushes.SelectMany(Decode).ToList();
            Check(pushedRank.Count==1 && pushedRank[0].Name=="ApiContestRankV2Ntf" &&
                  L(pushedRank[0].Fields,"RankList").Any(r=>N(r["Point"])==100 && r["Name"] is string { Length:>0 }),name+"-974-pushed-alone-after-delay");
            Check(W(1,"ApiContestHisResultReq",new()).All(f=>f.Name!="ApiContestRankV2Ntf") && w.Paper(1,wDay,type)!.RankShown,name+"-client-968-confirms-rank");
            Thread.Sleep(LocalLyceumWire.RankPushDelayMs+300);
            Check(W(1,"ApiContestHisResultReq",new()).All(f=>f.Name!="ApiContestRankV2Ntf"),name+"-rank-once");
            lock(rankPushes)Check(rankPushes.Count==1,name+"-no-second-push");
            var options=W(1,"ApiContestGetOptionNumsV2Req",new(){["Type"]=type,["Index"]=1}).Single();
            Check(options.Name=="ApiContestGetOptionNumsV2Ack" && L(options.Fields,"OptionNumList").Count==4 &&
                  N(L(options.Fields,"OptionNumList")[wStored.Questions[0].Solution-1]["Num"])==1,name+"-option-numbers-971");
            // Character 2: own test round; enters at question 3 (1-2 skipped = -1), one timeout (-1), exactly at or below the pass line.
            var s2=W2("ApiContestStartReq",new(){["Type"]=type}).Single();
            time.Set(N(D(s2.Fields,key)["StartTS"])+1_000);
            var p2w=w.Paper(2,wDay,type)!;
            var rightWanted=type==2?4:16; // 40 points (fail window) / 80 points (victory window at the pass line)
            List<Decoded> l2=[];var given=0;
            for(var i=2;i<questionCount;i++)
            {
                var answer=i==2?-1:given<rightWanted?p2w.Questions[i].Solution:p2w.Questions[i].Solution%4+1;
                if(answer==p2w.Questions[i].Solution)given++;
                l2=W2("ApiContestAnswerReq",new(){["Type"]=type,["QID"]=p2w.Questions[i].Id,["Answer"]=answer});
            }
            var ack2=l2.Single(f=>f.Name=="ApiContestAnswerAck").Fields;var after2=w.Paper(2,wDay,type)!;
            Check(after2.Answers[0]==-1 && after2.Answers[1]==-1 && after2.Answers[2]==-1 && N(ack2["PaperStatus"])==2 && N(ack2["RightNum"])==rightWanted &&
                  ack2.ContainsKey("AccLoots") && (N(ack2["RightNum"])*perQuestion>=pass)==(type==3),name+"-skips-timeout-and-pass-line");
            var (total,passed)=w.Stats(wDay,type);
            Check(total==2 && passed==(type==3?2:1) && w.Ranking(wDay,10,type).Select(r=>r.Character).SequenceEqual(new long[]{1,2}),name+"-stats-and-ranking");
            Check(CommCode(W2("ApiContestAnswerReq",new(){["Type"]=type,["QID"]=p2w.Questions[0].Id,["Answer"]=1}),954)==LocalLyceumStore.PaperClosed,name+"-closed-paper-9100");
            if(type==3)
            {
                var q=new LocalLyceumStore(connection,new LocalLyceumRules(wSettings with{FinalQualification="contest"},Table),
                    new LocalRewardGranter(connection,items.Contains,speedups.Inventory,time));
                Check(q.FinalAllowed(1,wDay) && !q.FinalAllowed(2,wDay),"final-qualification-contest-pass-line-60");
            }
        }
        // local-new-role-inventory-v1 (docs/local-rules/new-character.md): a role created nrAfter the export receives item
        // rewards through the regular reward path (client test 2026-10-12: PC frame 2132 refused with "Exact canonical item
        // continuation command required"); its inventory starts empty and grows only through the verified journal.
        {
            var nrPersistence=new PostgresStore(connection);
            var nrNewAccount=nrPersistence.CreateAccount("new-role-items-"+Guid.NewGuid().ToString("N")[..8]).GetAwaiter().GetResult();
            var nrNewRole=nrPersistence.CreateCharacter(nrNewAccount,1,"NewInv"+Guid.NewGuid().ToString("N")[..6],1).GetAwaiter().GetResult();
            nrPersistence.DisposeAsync().AsTask().GetAwaiter().GetResult();
            using var nrProgression=new Rok.Progression.NativeHeroXpTransactionStore(connection,heroCodec,itemCodec,itemCatalog);
            nrProgression.AdmitRetainedReadOnlyHistory(retained);nrProgression.Initialize();nrProgression.AdmitRetainedItemContinuation(speedups.Inventory);
            var nrBefore=nrProgression.ReadBootstrap(nrNewAccount,nrNewRole);
            Check(nrBefore.Inventory.Revision==0 && nrBefore.Inventory.Items.Count==0,"new-role-starts-with-empty-inventory");
            var nrGranter=new LocalRewardGranter(connection,items.Contains,speedups.Inventory,time);
            var nrFrame=nrGranter.Grant(nrNewAccount,nrNewRole,"arena-check","new-role-nrFrame",[new LocalLoot(2,2132,1)]);
            Check(nrFrame.Success && nrFrame.ItemEventId>0,"new-role-item-reward-granted (PC frame 2132)");
            var nrReplay=nrGranter.Grant(nrNewAccount,nrNewRole,"arena-check","new-role-nrFrame",[new LocalLoot(2,2132,1)]);
            Check(nrReplay.Success && nrReplay.Replayed,"new-role-reward-replay-is-idempotent");
            var nrMixed=nrGranter.Grant(nrNewAccount,nrNewRole,"arena-check","new-role-nrMixed",[new LocalLoot(2,arenaSettings.TicketItem,2),new LocalLoot(2,2132,1)]);
            Check(nrMixed.Success,"new-role-second-reward-with-two-items");
            var nrAfter=nrProgression.ReadBootstrap(nrNewAccount,nrNewRole);
            Check(nrAfter.Inventory.Revision==2 && nrAfter.Inventory.Items.Single(i=>i.Id==2132).Count==2 && nrAfter.Inventory.Items.Single(i=>i.Id==arenaSettings.TicketItem).Count==2,
                "new-role-bootstrap-shows-items (revision 2, frame x2, tickets x2)");
            var nrDelivered=nrProgression.ReadDeliveryAfter(nrNewAccount,nrNewRole,new Rok.Progression.NativeProgressionCursor(0,nrAfter.Cursor.Hero));
            Check(nrDelivered.Events.Count==2 && nrDelivered.Events.Select(e=>e.Items!.Revision).SequenceEqual(new long[]{1,2}) && nrDelivered.After.Item==nrMixed.ItemEventId,
                "new-role-item-events-delivered-in-order");
            var nrSpend=nrGranter.Grant(nrNewAccount,nrNewRole,"arena-check","new-role-nrSpend",[],[new LocalLoot(2,2132,1)]);
            var nrOverspend=nrGranter.Grant(nrNewAccount,nrNewRole,"arena-check","new-role-nrOverspend",[],[new LocalLoot(2,2132,5)]);
            Check(nrSpend.Success && !nrOverspend.Success && nrOverspend.Reason=="items-not-enough" && nrProgression.ReadBootstrap(nrNewAccount,nrNewRole).Inventory.Items.Single(i=>i.Id==2132).Count==1,
                "new-role-items-can-be-spent-not-overspent");
            using(var nrDb=new NpgsqlConnection(connection))
            {
                nrDb.Open();using var nrTx=nrDb.BeginTransaction();
                using(var c=new NpgsqlCommand("DELETE FROM native_item_state WHERE character_id=$1 AND item_id=2132",nrDb,nrTx)){c.Parameters.AddWithValue(nrNewRole);c.ExecuteNonQuery();}
                var nrRefused=false;try{speedups.Inventory.Verify(nrDb,nrTx,nrNewAccount,nrNewRole);}catch(InvalidDataException){nrRefused=true;}
                nrTx.Rollback();Check(nrRefused,"new-role-tampered-item-state-refused");
            }
            using(var nrDb=new NpgsqlConnection(connection))
            {
                nrDb.Open();using var nrTx=nrDb.BeginTransaction();
                var nrRole3=speedups.Inventory.Verify(nrDb,nrTx,nrNewAccount,nrNewRole);nrTx.Commit();
                Check(nrRole3.Revision==3,"new-role-journal-verifies-at-revision-3");
            }
        }
        // local-build-queue-v2 rental (docs/local-rules/build-queue.md): ApiBuilderBuyReq 200 rents builder 2 for 150 gems / 48 h.
        {
            var bq=new LocalBuildQueue(LocalBuildQueue.RuleRevision,7,2,true);
            using var bqWire=new LocalBuildQueueWire(protocol,bq,connection);
            const long rc=2;long ra;using(var adb=new NpgsqlConnection(connection)){adb.Open();using var ac=new NpgsqlCommand("SELECT account_id FROM characters WHERE id=2",adb);ra=(long)ac.ExecuteScalar()!;}
            var rg=new LocalRewardGranter(connection,_=>false,null,time);
            List<VersionedProtocolAdapter.GatewayFrame> Frames(byte[] bytes){var l=new List<VersionedProtocolAdapter.GatewayFrame>();var at=0;
                while(at<bytes.Length){if(!protocol.TryDecodeFrame(bytes.AsSpan(at),out var fr,out var used)||fr is null)throw new InvalidDataException("frame");l.Add(fr);at+=used;}return l;}
            VersionedProtocolAdapter.GatewayFrame Buy(long cnt,bool withItem=false){var f=new Dictionary<string,object?>{["BuilderId"]="2",["BuilderCnt"]=cnt};if(withItem)f["Item"]=new Dictionary<string,object?>{["Id"]=1,["Cnt"]=1L};
                var raw=protocol.Frame("ApiBuilderBuyReq",f);protocol.TryDecodeFrame(raw,out var fr,out _);return fr!;}
            int Code(List<VersionedProtocolAdapter.GatewayFrame> fs)=>Convert.ToInt32(fs.Single(x=>x.ApiName=="ApiCommAck").Fields!["Code"]);
            long End(List<VersionedProtocolAdapter.GatewayFrame> fs)=>((System.Collections.IEnumerable)fs.Single(x=>x.ApiName=="ApiBuilderNtf").Fields!["List"]!).Cast<Dictionary<string,object?>>().Where(n=>(string?)n["Id"]=="2").Select(n=>Convert.ToInt64(n["EndTime"])).DefaultIfEmpty(0).Single();
            int Cap(long? at=null){using var cdb=new NpgsqlConnection(connection);cdb.Open();return bq.Capacity(cdb,null,rc,at);}
            bool hut;using(var hdb=new NpgsqlConnection(connection)){hdb.Open();hut=bq.HasHut(hdb,null,rc);}
            Check(!hut && Cap()==1,"rental-setup-character-2-one-queue-without-hut");
            Check(rg.Grant(ra,rc,"arena-check","rental-test-gems",[new LocalLoot(1,5,1000)]).Success,"rental-test-allocation-gems");
            Check(Code(Frames(bqWire.Rent(Buy(0),ra,rc,rg)))==LocalRewardGranter.BadParam && Code(Frames(bqWire.Rent(Buy(1,true),ra,rc,rg)))==LocalRewardGranter.BadParam,"rental-count-0-and-item-payment-refused");
            var now=rg.NowMs;var first=Frames(bqWire.Rent(Buy(1),ra,rc,rg));
            var gemsRes=first.Single(x=>x.ApiName=="ApiResourceNtf");
            Check(Code(first)==LocalRewardGranter.Ok && Math.Abs(End(first)-(now+LocalBuildQueue.RentalMs))<5000 && Cap()==2,"rental-1-builder-2-for-48h (EndTime ms, capacity 2)");
            var second=Frames(bqWire.Rent(Buy(1),ra,rc,rg));
            Check(Code(second)==LocalRewardGranter.Ok && End(second)==End(first)+LocalBuildQueue.RentalMs,"rental-extends-by-48h");
            Check(Cap(End(second)-1)==2 && Cap(End(second)+1)==1,"rental-expires-at-end");
            Check(gemsRes.Fields!.ContainsKey("Res"),"rental-sends-gem-resource-update");
        }
        Console.WriteLine("ARENA_LYCEUM_COMPONENT_CHECKS_PASSED="+_passed);
        static List<object?> L2(IReadOnlyDictionary<string,object?> f,string k)=>f.GetValueOrDefault(k) is System.Collections.IEnumerable e && f[k] is not string?e.Cast<object?>().ToList():[];
    }
}
