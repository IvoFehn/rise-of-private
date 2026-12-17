using System.Collections;
using System.Text.Json;
using System.Text.RegularExpressions;
using Npgsql;

// Real-database component checks for local-ark-v1 (docs/local-rules/ark-of-osiris.md) on an owned disposable rok_dgwt_* clone
// (scripts/Test-LocalArk.ps1), with a manual clock: schedule, team/enrolment rules, matching (alliance vs alliance and bot side),
// results, rewards once per member, history, the original 3100/3102/3103/3104/3120/3410 frames with all required fields.
// Fixture mode (--ark-fixture): explicit test characters (offline fillers) so that one or two alliances reach the original
// minimum team size of 15 (client check LeagueB_limit); used for the prepared client test only.
public static class LocalArkComponentChecks
{
    private const string ProtectedParent="rok_dgwt_7ef75904134f4c14a5c74f689ded7ef3";
    private static int _passed;
    private static void Check(bool ok,string name)
    {
        if(!ok)throw new InvalidOperationException("ARK_CHECK_FAILED "+name);
        _passed++;Console.WriteLine("ARK_CHECK_OK "+name);
    }
    private sealed class ManualClock(DateTimeOffset now):TimeProvider{public DateTimeOffset Now=now;public override DateTimeOffset GetUtcNow()=>Now;}
    private static List<IReadOnlyDictionary<string,object?>> L(IReadOnlyDictionary<string,object?> f,string k)=>
        f.GetValueOrDefault(k) is IEnumerable e?e.Cast<object?>().OfType<IReadOnlyDictionary<string,object?>>().ToList():[];
    private static long N(object? v)=>v switch{int i=>i,long l=>l,_=>0};

    private static string Connection(string cloneReceipt)
    {
        var connection=Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION")??throw new InvalidDataException("Explicit clone connection required");
        var cfg=new NpgsqlConnectionStringBuilder(connection);
        using var receipt=JsonDocument.Parse(File.ReadAllBytes(cloneReceipt));
        var r=receipt.RootElement;
        if(r.GetProperty("purpose").GetString()!="native-feature" || cfg.Database!=r.GetProperty("database").GetString() ||
           cfg.Database==ProtectedParent || cfg.Host!="127.0.0.1" || !Regex.IsMatch(cfg.Database??"","^rok_dgwt_[a-f0-9]{32}$"))
            throw new InvalidDataException("Matching owned disposable clone required");
        return connection;
    }
    private static object? Sql(string connection,string sql,params object?[] values)
    {using var db=new NpgsqlConnection(connection);db.Open();using var c=new NpgsqlCommand(sql,db);foreach(var v in values)c.Parameters.AddWithValue(v??DBNull.Value);var x=c.ExecuteScalar();return x is DBNull?null:x;}

    private static long AccountOf(string connection,long character)=>Convert.ToInt64(Sql(connection,"SELECT account_id FROM characters WHERE id=$1",character));
    // Alliance of owner with filler members up to size, only through regular code paths: the owner founds the alliance through
    // LocalAllianceStore.Create (pays the original founding gems from its own balance), fillers are new offline characters of
    // new accounts (Rok.Persistence.PostgresStore.CreateAccount/CreateCharacter) that join the open alliance through
    // LocalAllianceStore.Apply. No direct writes to game state.
    private static long Alliance(string connection,LocalAllianceStore alliances,long owner,string tag,int size,List<long> created)
    {
        if(alliances.Member(owner) is not {Alliance:>0} m)
        {
            var abbr=tag+(char)('A'+Random.Shared.Next(26))+(char)('A'+Random.Shared.Next(26));
            var r=alliances.Create(AccountOf(connection,owner),owner,"Ark "+abbr,abbr,"1",1,"",true,1,0);
            if(r.Code!=1)throw new InvalidDataException($"Fixture alliance not created for character {owner}: code {r.Code} (founding gems through the regular fixture, e.g. -FixtureGems)");
            m=alliances.Member(owner)!;
        }
        var run=Guid.NewGuid().ToString("N")[..6];
        var store=new Rok.Persistence.PostgresStore(connection);
        try
        {
            while(alliances.MemberCount(m.Alliance)<size)
            {
                var i=created.Count;
                var account=store.CreateAccount("ark-fixture-"+run+"-"+i).GetAwaiter().GetResult();
                var character=store.CreateCharacter(account,1,"ArkFill"+run[..3]+i,1).GetAwaiter().GetResult();
                var joined=alliances.Apply(account,character,m.Alliance,false);
                if(joined.Code!=1)throw new InvalidDataException("Filler did not join: code "+joined.Code);
                created.Add(character);
            }
        }
        finally{store.DisposeAsync().AsTask().GetAwaiter().GetResult();}
        return m.Alliance;
    }

    // --ark-fixture <clone.json> <catalogue> <one|two>: explicit client-test fixture. Characters 1 (and 2 for "two") must already
    // have City Hall >= minHall through the regular fixture (New-TestDatabase -Preset multiplayer / Invoke-FixtureServer).
    public const int TeamsFixtureSize=48;
    // team3: 75 fighters (30 + 30 + 15) + character 2 as reserve + 2 spare = 78 <= cap 80.
    public const int Team3FixtureSize=78;
    // alliancetechnique BuffType 14001 (member capacity): R22 = 202 (levels 1..5: +2..+10), R36 = 217 (level 8: +20).
    public static readonly (int Type,int Level)[] Team3Techniques=[(202,5),(217,8)];
    public static void Fixture(string cloneReceipt,string cataloguePath,string mode)
    {
        var connection=Connection(cloneReceipt);
        var allianceRules=LocalAllianceRules.LoadCatalogue(cataloguePath,LocalGameRules.Current?.Alliance??throw new InvalidDataException("alliance section required"));
        var minHall=LocalArkSettings.Load(Environment.GetEnvironmentVariable("ROK_LOCAL_GAME_RULES"))?.MinHall??16;
        using var alliances=new LocalAllianceStore(connection,allianceRules);
        foreach(var c in mode=="two"?new long[]{1,2}:[1L])
            if((alliances.Player(c)?.HallLevel??0)<minHall)
                throw new InvalidDataException($"Character {c} needs City Hall >= {minHall} through the regular fixture first (no direct edits)");
        var created=new List<long>();
        if(mode=="team3")
        {
            // local-alliance-member-cap-v1 client test of team III (30 + 30 + 15): alliance A of character 1 (from the teams fixture)
            // completes the member capacity techniques R22 (202) level 5 (+10) and R36 (217) level 8 (+20) with all their original
            // prerequisites through donations (character 2, then 1) and research by the owner -> cap 50 + 30 = 80; then offline fillers
            // join through LocalAllianceStore.Apply up to Team3FixtureSize members.
            if(alliances.Member(1) is not {Alliance:>0, Grade:6} lead)throw new InvalidDataException("team3 fixture: character 1 must own its alliance (teams fixture) first");
            if(!allianceRules.MemberCapGrows || allianceRules.Ext?.Settings is not {Technique:true,TechniquePointFactor:>=1000} aid)
                throw new InvalidDataException("team3 fixture needs alliance.memberCap and the explicit test aids alliance.technique.testPointFactor >= 1000 / testCostFactor / testDurationFactor");
            var before=alliances.MemberCap(lead.Alliance);
            var (levels,donations)=LocalAllianceTechniqueFixture.Complete(alliances,c=>AccountOf(connection,c),lead.Alliance,1,[2,1],Team3Techniques,
                end=>{while(alliances.Now<end)Thread.Sleep((int)Math.Clamp(end-alliances.Now+25,25,5000));},
                line=>Console.WriteLine("ARK_FIXTURE "+line));
            var cap=alliances.MemberCap(lead.Alliance);
            Console.WriteLine($"ARK_FIXTURE technique levels={levels} donations={donations} pointFactor={aid.TechniquePointFactor} costFactor={aid.TechniqueCostFactor} durationFactor={aid.TechniqueDurationFactor}");
            Console.WriteLine($"ARK_FIXTURE member cap {before.Total} -> {cap.Total} (base {cap.Base}, center {cap.Center}, flags {cap.Flags}, technique {cap.Technique})");
            if(cap.Total<Team3FixtureSize)throw new InvalidDataException($"team3 fixture: member cap {cap.Total} below {Team3FixtureSize}");
            var grown3=Alliance(connection,alliances,1,"AR",Team3FixtureSize,created);
            Console.WriteLine($"ARK_FIXTURE alliance A={grown3} (character 1) members={alliances.MemberCount(grown3)} cap={alliances.MemberCap(grown3).Total} new fillers={created.Count}");
            Console.WriteLine("ARK_FIXTURE_DONE");
            return;
        }
        if(mode=="teams")
        {
            // local-ark-teams-v1 client test: the alliance of character 1 (from an earlier one/two fixture) grows to TeamsFixtureSize members
            // = team I (Max_player 30) + team II (LeagueB_limit 15) + reserves; team III needs the grown member cap (mode team3, local-alliance-member-cap-v1).
            if(alliances.Member(1) is not {Alliance:>0} lead)throw new InvalidDataException("teams fixture: character 1 needs its alliance (fixture one/two) first");
            var grown=Alliance(connection,alliances,1,"AR",TeamsFixtureSize,created);
            Console.WriteLine($"ARK_FIXTURE alliance A={grown} (character 1) members={alliances.MemberCount(grown)} new fillers={created.Count}");
            Console.WriteLine("ARK_FIXTURE_DONE");
            return;
        }
        var a=Alliance(connection,alliances,1,"AR",mode=="two"?LocalArkStore.MinTeam:LocalArkStore.MinTeam+1,created);
        if(mode=="two")
        {
            var b=Alliance(connection,alliances,2,"AS",LocalArkStore.MinTeam,created);
            Console.WriteLine($"ARK_FIXTURE alliances A={a} (character 1) B={b} (character 2) fillers={created.Count}");
        }
        else
        {
            if(alliances.Member(2) is null && alliances.Apply(AccountOf(connection,2),2,a,false).Code!=1)throw new InvalidDataException("Character 2 did not join");
            Console.WriteLine($"ARK_FIXTURE alliance A={a} (characters 1 owner, 2 member) fillers={created.Count}");
        }
        Console.WriteLine("ARK_FIXTURE_DONE");
    }

    public static void Run(string cloneReceipt,string schemaPath,string cataloguePath)
    {
        var connection=Connection(cloneReceipt);
        using(var none=JsonDocument.Parse("{\"clientBuild\":\"1.1.12.20\"}"))Check(LocalArkSettings.Parse(none.RootElement) is null,"without-section-nothing-enabled");
        using(var off=JsonDocument.Parse("{\"arkOfOsiris\":{\"enabled\":false}}"))Check(LocalArkSettings.Parse(off.RootElement) is null,"disabled-section-nothing-enabled");
        var shipped=LocalArkSettings.Load(Environment.GetEnvironmentVariable("ROK_LOCAL_GAME_RULES"))??throw new InvalidDataException("arkOfOsiris must be enabled in the checked config");
        Check(shipped.EnrollMinutes==4320 && shipped.MatchMinutes==180 && shipped.SlotOffsetsMinutes.Length==9 && shipped.CycleMinutes==10080,"shipped-schedule-from-alliancebattle-const");
        using(var bad=JsonDocument.Parse("{\"arkOfOsiris\":{\"enabled\":true,\"revision\":\"local-ark-v1\",\"anchorUtc\":\"2026-10-05T00:00:00Z\",\"cycleMinutes\":60,\"enrollMinutes\":30,\"matchMinutes\":10,\"slotOffsetsMinutes\":[0,30],\"battleMinutes\":10,\"botOpponent\":true,\"botStrength\":0.9}}"))
        {
            try{LocalArkSettings.Parse(bad.RootElement);Check(false,"schedule-overflow-refused");}catch(InvalidDataException){Check(true,"schedule-overflow-refused");}
        }
        // Test schedule: cycle 120 min = enrol 30 + match 10 + slots at +0/+20 of 15 min.
        var anchor=new DateTimeOffset(2026,10,5,0,0,0,TimeSpan.Zero);
        var settings=shipped with{Anchor=anchor,CycleMinutes=120,EnrollMinutes=30,MatchMinutes=10,SlotOffsetsMinutes=[0,20],BattleMinutes=15};
        var clock=new ManualClock(anchor.AddDays(7).AddMinutes(5)); // cycle k=84, enrolment phase
        var reader=NewCharacterRules.CatalogueReader(cataloguePath);
        var items=reader("items_items").Select(r=>r["ID"].GetInt32()).ToHashSet();
        var allianceRules=LocalAllianceRules.LoadCatalogue(cataloguePath,LocalGameRules.Current?.Alliance??throw new InvalidDataException("alliance section required"));
        using var alliances=new LocalAllianceStore(connection,allianceRules);
        using var rewards=new LocalRewardGranter(connection,items.Contains,null,clock);
        using var store=new LocalArkStore(connection,settings,alliances,rewards,reader,clock);
        store.Initialize();store.Initialize();
        Sql(connection,"DELETE FROM local_ark_v1_teams; DELETE FROM local_ark_v1_matches; DELETE FROM local_ark_v1_cycles; DELETE FROM local_ark_v1_records; DELETE FROM local_reward_ledger WHERE source='local-ark'");
        Check(Convert.ToInt64(Sql(connection,"SELECT count(*) FROM pg_tables WHERE tablename LIKE 'local_ark_v1_%'"))==4,"schema-idempotent");
        Check(store.RewardGroup(LocalArkStore.WinReward).Length>0 && store.RewardGroup(LocalArkStore.LoseReward).Length>0,"reward-groups-9111-9112");
        var s=store.Schedule(clock.Now.ToUnixTimeMilliseconds());
        Check(s.CycleStart==anchor.AddDays(7).ToUnixTimeMilliseconds() && s.EnrollEnd==s.CycleStart+30*60_000 && s.WarStart==s.EnrollEnd+10*60_000 &&
              s.SlotStarts[1]==s.WarStart+20*60_000 && s.SlotEnd(2)==s.WarStart+35*60_000 && s.Status(clock.Now.ToUnixTimeMilliseconds())==0,"schedule-phases");

        // Fixture: alliance A (character 1) with 16 members incl. character 2; alliance B: 15 fillers with a filler owner.
        var created=new List<long>();
        // Explicit test gems on this disposable clone for the founding cost (component check only, never in the client fixture).
        Sql(connection,"UPDATE resources SET amount=greatest(amount,100000) WHERE character_id=1 AND kind='gems'");
        var a=Alliance(connection,alliances,1,"AC",LocalArkStore.MinTeam,created);
        if(alliances.Member(2) is null)Check(alliances.Apply(AccountOf(connection,2),2,a,false).Code==1,"character-2-joins-alliance-a");
        var membersA=alliances.Members(a).Select(m=>LocalInstanceMaps.PlayerId(m.Character)).Take(LocalArkStore.MinTeam).ToArray();
        var protocol=new VersionedProtocolAdapter(schemaPath);
        var wire=new LocalArkWire(protocol,store);
        // local-ark-battlefield-v1: rules from the original tables, battlefield on its own instance registry.
        var fieldSettings=LocalArkBattlefieldSettings.Load(Environment.GetEnvironmentVariable("ROK_LOCAL_GAME_RULES"))
            ??throw new InvalidDataException("arkOfOsiris.battlefield must be enabled in the checked config");
        Check(fieldSettings.BotArkRetakeMinutes==3,"v3-shipped-bot-ark-retake-3-minutes");
        fieldSettings=fieldSettings with{BotArkRetakeMinutes=1}; // this check: retake after 1 min to fit the 15-minute test slot
        var fieldRules=LocalArkBattlefieldRules.FromTables(reader,fieldSettings);
        Check(fieldRules.MapId==6 && fieldRules.Map=="GVG_66_3_mini" && fieldRules.MapSize==1080 && fieldRules.Blue==(271d,802d) && fieldRules.Red==(804d,271d),
              "battlefield-map-6-gvg-66-3-mini-from-alliancebattle-map");
        // Map 6 (schema 10003): buildings 110-115/123-125 of stronghold_Stronghold schema 10003 at the Silver guide positions,
        // point-symmetric around the Altar of Osiris (113 at 545:545).
        Check(fieldRules.Schema==10003 && fieldRules.Strongholds.Select(x=>x.Id).OrderBy(x=>x).SequenceEqual([110,111,112,113,114,115,123,124,125]) &&
              fieldRules.Strongholds.Single(x=>x.Id==113) is {X:545,Y:545} && fieldRules.Strongholds.Single(x=>x.Id==111) is {X:465,Y:507} &&
              fieldRules.Strongholds.All(x=>fieldRules.Strongholds.Any(o=>Math.Abs(o.X-(1090-x.X))<16 && Math.Abs(o.Y-(1090-x.Y))<16)),
              "battlefield-9-strongholds-of-schema-10003-from-silver-primer-point-symmetric");
        var dungeonTransport=new NativeDungeonTransport(protocol,schemaPath);
        var fieldRegistry=new LocalInstanceRegistry();
        var field=new LocalArkBattlefield(protocol,store,fieldRules,new LocalInstanceTransport(protocol,dungeonTransport),fieldRegistry);
        wire.Battlefield=field;
        field.HomeUnits=()=>[(4,120_000L),(1,4158L)]; // idle home units of the fighters in this check
        var pushedTo=new List<(long Player,byte[] Bytes)>();
        LocalInstanceMaps.Push=(player,bytes)=>{lock(pushedTo)pushedTo.Add((player,bytes));return Task.FromResult(1);};
        var required=new LocalAllianceComponentChecks.RequiredFields(schemaPath);
        VersionedProtocolAdapter.GatewayFrame Req(string api,Dictionary<string,object?> fields)
        {
            if(!protocol.TryDecodeFrame(protocol.Frame(api,fields),out var frame,out _) || frame is null)throw new InvalidDataException("Request did not round-trip");
            return frame with{Fields=frame.Fields??new Dictionary<string,object?>()};
        }
        VersionedProtocolAdapter.GatewayFrame Answer(byte[] bytes)
        {
            if(!protocol.TryDecodeFrame(bytes,out var frame,out var used) || frame is null || used!=bytes.Length)throw new InvalidDataException("Single frame expected");
            required.Verify(protocol,frame);return frame;
        }
        long Code(byte[] bytes)=>N(Answer(bytes).Fields!["Code"]);
        var info=Answer(wire.Handle(Req("ApiAsBattleInfoReq",new()),1));
        Check(info.ApiName=="ApiAsBattleInfoAck" && N(info.Fields!["Status"])==0 && L(info.Fields,"BattleCfg").Count==2 &&
              L(info.Fields,"EnrollInfo").Count==1 && N(L(info.Fields,"EnrollInfo")[0]["Slot"])==0 && (L(info.Fields,"EnrollInfo")[0].GetValueOrDefault("Members") is not IEnumerable em || !em.Cast<object>().Any()),
              "info-enrolment-phase-empty-team-I");
        Check(Code(wire.Handle(Req("ApiAsBattleEnrollReq",new(){["Slot"]=1,["Idx"]=0}),1))==3098,"enrol-without-team-refused-3098");
        Check(Code(wire.Handle(Req("ApiAsBattleUpdateMembersReq",new(){["AllMembers"]=new object[]{new Dictionary<string,object?>{["Idx"]=0,["Members"]=membersA.Cast<object>().ToArray()}}}),2))==3113,
            "member-without-office-refused-3113");
        Check(Code(wire.Handle(Req("ApiAsBattleUpdateMembersReq",new(){["AllMembers"]=new object[]{new Dictionary<string,object?>{["Idx"]=1,["Members"]=membersA.Cast<object>().ToArray()}}}),1))==3114,
            "second-team-refused-3114");
        Check(Code(wire.Handle(Req("ApiAsBattleUpdateMembersReq",new(){["AllMembers"]=new object[]{new Dictionary<string,object?>{["Idx"]=0,["Members"]=membersA.Take(5).Cast<object>().ToArray()}}}),1))==1,
            "small-team-saved");
        Check(Code(wire.Handle(Req("ApiAsBattleEnrollReq",new(){["Slot"]=1,["Idx"]=0}),1))==3096,"enrol-small-team-refused-3096");
        Check(Code(wire.Handle(Req("ApiAsBattleUpdateMembersReq",new(){["AllMembers"]=new object[]{new Dictionary<string,object?>{["Idx"]=0,["Members"]=membersA.Skip(1).Cast<object>().ToArray(),
            ["Commander"]=new object[]{membersA[0]},["Reserves"]=new object[]{membersA[1]}}}}),1))==3114,"fighter-as-reserve-refused-3114");
        // Client shape (AsBattleFieldHandler.AsBattleUpdateMembersReq): every commander is in Commander AND Members.
        Check(Code(wire.Handle(Req("ApiAsBattleUpdateMembersReq",new(){["AllMembers"]=new object[]{new Dictionary<string,object?>{["Idx"]=0,["Members"]=membersA.Cast<object>().ToArray(),
            ["Commander"]=new object[]{membersA[0]},["Reserves"]=Array.Empty<object>()}},["Enrolled"]=false}),1))==1,"full-team-saved-client-shape");
        // Wire team index is 0-based (UIObjectGVGMemberManage: teamIdx = position-1; TimeSelection/DeleteSub likewise):
        // Idx 0 = team I (client test inst-007: the saved team was refused as Idx!=1 and stayed empty).
        var saved=L(Answer(wire.Handle(Req("ApiAsBattleInfoReq",new()),1)).Fields!,"EnrollInfo").Single();
        Check(N(saved["Slot"])==0 && ((IEnumerable)saved["Members"]!).Cast<object>().Count()==LocalArkStore.MinTeam &&
              ((IEnumerable)saved["Officers"]!).Cast<object>().Single() is long savedOfficer && savedOfficer==membersA[0],"saved-team-reported-in-next-3101");
        Check(Code(wire.Handle(Req("ApiAsBattleEnrollReq",new(){["Slot"]=3,["Idx"]=0}),1))==3114,"enrol-unknown-slot-refused");
        Check(Code(wire.Handle(Req("ApiAsBattleEnrollReq",new(){["Slot"]=1,["Idx"]=0}),1))==1,"enrol-slot-1");
        info=Answer(wire.Handle(Req("ApiAsBattleInfoReq",new()),2));
        var enroll=L(info.Fields!,"EnrollInfo").Single();
        Check(N(enroll["Slot"])==1 && ((IEnumerable)enroll["Members"]!).Cast<object>().Count()==LocalArkStore.MinTeam && ((IEnumerable)enroll["Officers"]!).Cast<object>().Count()==1 &&
              L(info.Fields!,"Room").Count==0 && N(info.Fields!["TotalEnrollNum"])==1,"member-sees-enrolled-team");
        // GVGMemberManage can_select = AllianceHandler.CheckResocialCanJoinAsEvent(player.oriServerId): an absent OriServerId
        // reads as 0 and differs from the alliance server, so no member could be picked (client test inst-006).
        var allianceWire=new LocalAllianceWire(protocol,alliances);
        var server=alliances.Alliance(a)!.Kingdom;
        Check(alliances.Members(a).All(m=>((IReadOnlyDictionary<string,object?>)allianceWire.Member(m)["Player"]!)["OriServerId"] is int o && o==server),
              "alliance-member-list-carries-origin-kingdom");
        var list=Answer(wire.Handle(Req("ApiAsBattleAsMemberInfoListReq",new()),1));
        Check(list.ApiName=="ApiAsBattleAsMemberInfoListAck" && L(list.Fields!,"Members").Count>=LocalArkStore.MinTeam && N(list.Fields!["AllianceId"])==a,"member-list-of-alliance");

        // Second alliance (filler owner) enrols into slot 2 -> no partner -> bot side.
        var persistence=new Rok.Persistence.PostgresStore(connection);
        var accountB=persistence.CreateAccount("ark-check-owner-"+Guid.NewGuid().ToString("N")[..8]).GetAwaiter().GetResult();
        var ownerB=persistence.CreateCharacter(accountB,1,"ArkOwnB"+Guid.NewGuid().ToString("N")[..4],1).GetAwaiter().GetResult();
        persistence.DisposeAsync().AsTask().GetAwaiter().GetResult();
        Sql(connection,"UPDATE resources SET amount=100000 WHERE character_id=$1 AND kind='gems'",ownerB); // explicit test gems (check only)
        var b=Alliance(connection,alliances,ownerB,"BC",LocalArkStore.MinTeam,created);
        var membersB=alliances.Members(b).Select(m=>LocalInstanceMaps.PlayerId(m.Character)).ToArray();
        Check(store.SaveMembers(ownerB,1,membersB,[],[])==1 && store.Enroll(ownerB,1,2)==1,"alliance-b-enrols-slot-2");
        // Matching phase.
        clock.Now=anchor.AddDays(7).AddMinutes(35);
        info=Answer(wire.Handle(Req("ApiAsBattleInfoReq",new()),1));
        var room=L(info.Fields!,"Room").Single();var asInfos=L(room,"AsInfos");
        Check(N(info.Fields!["Status"])==1 && asInfos.Count==2 && asInfos[0]["IsBlue"] is true && N(asInfos[0]["AllianceId"])==a && N(asInfos[1]["AllianceId"])<0 &&
              N(room["State"])==1 && N(room["StartTime"])==s.SlotStarts[0],"matched-against-bot-side");
        // Team index on the wire is 0-based (AsBattleFieldHandler.GetTeamName(Idx)): team I = 0, else the result page says "Team II".
        Check(asInfos.All(x=>N(x.GetValueOrDefault("Idx"))==0),"room-team-index-0-based");
        Check(store.SaveMembers(1,1,membersA,[],[])==3064,"teams-locked-after-enrolment-3064");
        Check(Code(wire.Handle(Req("ApiAsBattleEnrollReq",new(){["Slot"]=2,["Idx"]=0}),1))==3064,"enrol-after-enrolment-refused-3064");
        // Slot 1 running, then over.
        clock.Now=anchor.AddDays(7).AddMinutes(45);
        room=L(Answer(wire.Handle(Req("ApiAsBattleInfoReq",new()),1)).Fields!,"Room").Single();
        Check(N(room["State"])==2 && !room.ContainsKey("Result"),"slot-1-running");
        // Battlefield while slot 1 runs, decoded as the client indexes it (AsBattleFieldHandler.CanJoinBattle / SetCurRunningRoom /
        // AsBattleFieldMgr.EnterBattleField): Room[team].Dungeon carries the running session of an AllianceBattle instance.
        var fighter=LocalArkStore.Character(membersA[1]);var fighter2=LocalArkStore.Character(membersA[2]);
        var fieldInfo=Answer(wire.Handle(Req("ApiAsBattleInfoReq",new()),fighter)).Fields!;
        var fieldRoom=L(fieldInfo,"Room").Single();
        var dungeonInfo=fieldRoom.GetValueOrDefault("Dungeon") as IReadOnlyDictionary<string,object?>;
        var session=dungeonInfo?.GetValueOrDefault("Session") as string??"";
        var enrolled=L(fieldInfo,"EnrollInfo").Single();
        Check(N(fieldInfo["Status"])==2 && session.Length>0 && N(dungeonInfo!["Type"])==LocalInstanceMaps.TypeAllianceBattle && N(dungeonInfo["CfgID"])==6 && N(fieldInfo["MapId"])==6 &&
              N(dungeonInfo["State"])==LocalInstanceMaps.StateRunning && ((IEnumerable)enrolled["Members"]!).Cast<object>().Any(x=>N(x)==membersA[1]),
              "client-3101-room-dungeon-session-and-can-join");
        var sameSession=(L(Answer(wire.Handle(Req("ApiAsBattleInfoReq",new()),fighter2)).Fields!,"Room").Single()["Dungeon"] as IReadOnlyDictionary<string,object?>)?["Session"] as string;
        Check(sameSession==session,"both-fighters-share-the-instance");
        var land=Req("ApiLandDungeonMapReq",new(){["Session"]=session});
        Check(field.Claims(land),"claims-plain-3010");
        var landAck=Answer(field.Handle(land,AccountOf(connection,fighter),fighter));
        Check(landAck.ApiName=="ApiLandDungeonMapAck" && N(landAck.Fields!["StartTime"])==s.SlotStarts[0] && N(landAck.Fields!["EndTime"])==s.SlotEnd(1),"3011-slot-times");
        var outsider=Answer(field.Handle(land,accountB,ownerB));
        Check(outsider.ApiName=="ApiCommAck" && N(outsider.Fields!["Code"])==LocalInstanceMaps.NotInThisDungeon,"3010-other-pairing-refused");
        var plain=new List<VersionedProtocolAdapter.GatewayFrame>();
        var curField=field;var curSession=session; // local-ark-battlefield-v4: the fight checks use a second battlefield (slot 2)
        List<VersionedProtocolAdapter.GatewayFrame> Wrapped(string api,Dictionary<string,object?> fields,long who)
        {
            plain.Clear();
            var framed=protocol.Frame(api,fields);
            if(!NativeGatewayFraming.TryReadHeader(framed,out var header,out var body))throw new InvalidDataException("Frame header");
            var outer=Req("ApiDungeonMapReq",new(){["Session"]=curSession,["Data"]=framed.AsSpan(header,body).ToArray()});
            Check(curField.Claims(outer),"claims-wrapped-"+api);
            var bytes=curField.Handle(outer,AccountOf(connection,who),who);var list=new List<VersionedProtocolAdapter.GatewayFrame>();
            for(var offset=0;offset<bytes.Length;)
            {
                if(!protocol.TryDecodeFrame(bytes.AsSpan(offset),out var frame,out var used) || frame is null || used<=0)throw new InvalidDataException("Undecodable "+api);
                // Plain (unwrapped) frames after the wrapped reply: only the troop pool 1234 (second channel).
                if(frame.ApiId!=3006){required.Verify(protocol,frame);plain.Add(frame);offset+=used;continue;}
                var n=dungeonTransport.DecodeNotification(frame);
                if(n.Session!=curSession)throw new InvalidDataException("Wrong session "+api);
                required.Verify(protocol,n.Inner);list.Add(n.Inner);offset+=used;
            }
            return list;
        }
        static IReadOnlyDictionary<string,object?> D(object? v)=>(IReadOnlyDictionary<string,object?>)v!;
        static float F(object? v)=>v is float f?f:-1;
        // AsBattleFieldMgr.BuildSizeData: camera window 720 x 720 around MapRow*180/2 = 540 -> 180..900.
        static bool InCamera(IReadOnlyDictionary<string,object?> p)=>F(p["X"]) is >=180 and <=900 && F(p["Y"]) is >=180 and <=900;
        var enter=Wrapped("ApiEnterDungeonMapReq",new(),fighter).First(x=>x.ApiName=="ApiEnterDungeonMapAck");
        var castle=D(D(enter.Fields!["WorldMap"])["Castle"]);var castleChar=D(castle["Char"]);var castlePos=D(castleChar["Pos"]);
        var initPos=D(enter.Fields!["InitPos"]);
        Check(enter.ApiName=="ApiEnterDungeonMapAck" && N(castleChar["Id"])>0 && N(castle["PlayerId"])==membersA[1] && N(castleChar["AllianceId"])==a &&
              InCamera(castlePos) && InCamera(initPos) && Math.Abs(F(castlePos["X"])-271)<=40 && Math.Abs(F(castlePos["Y"])-802)<=80,
              "client-3009-own-city-at-blue-start-inside-camera");
        var enter2=Wrapped("ApiEnterDungeonMapReq",new(),fighter2).First(x=>x.ApiName=="ApiEnterDungeonMapAck");
        var castle2=D(D(enter2.Fields!["WorldMap"])["Castle"]);var pos2=D(D(castle2["Char"])["Pos"]);
        Check(N(D(castle2["Char"])["Id"])!=N(castleChar["Id"]) && (F(pos2["X"])!=F(castlePos["X"]) || F(pos2["Y"])!=F(castlePos["Y"])),"second-fighter-own-seat");
        var view=Wrapped("ApiUpdateViewReq",new(){["Pos"]=new Dictionary<string,object?>{["X"]=540f,["Y"]=540f},["Level"]=1},fighter);
        Check(view.Count==3 && view[0].ApiName=="ApiWorldMapNtf" && L(view[0].Fields!,"Fortresses").Count==9 &&
              view[2].ApiName=="ApiCastleDetailTroopNtf" && L(view[2].Fields!,"Units").Any(u=>N(u["UnitId"])==1 && N(u["Count"])==4158) &&
              L(view[0].Fields!,"Fortresses").All(x=>N(x["Type"]) is >=110 and <=125) &&
              L(view[0].Fields!,"Castles").Any(c=>N(c["PlayerId"])==membersA[2]) && L(view[0].Fields!,"Castles").Any(c=>N(c["PlayerId"])==membersA[1]) &&
              view[1].ApiName=="ApiCommAck" && N(view[1].Fields!["Code"])==1,
              "1004-strongholds-own-and-other-cities-and-troop-pool");
        Check(plain.Count==1 && plain[0].ApiName=="ApiCastleDetailTroopNtf" && L(plain[0].Fields!,"Units").Any(u=>N(u["UnitId"])==1 && N(u["Count"])==4158),
              "1004-troop-pool-also-plain");
        var strongholds=Wrapped("ApiWorldStrongholdListReq",new(),fighter).First(x=>x.ApiName=="ApiWorldStrongholdListAck");
        Check(strongholds.ApiName=="ApiWorldStrongholdListAck" && L(strongholds.Fields!,"List").Count==9 &&
              L(strongholds.Fields!,"List").All(x=>N(x["CharType"])==4 && N(x["AllianceId"])<=0 && N(x["Status"])==1),"1159-stronghold-list-neutral-or-bot-and-open");
        var other=Wrapped("ApiRallyListReq",new(),fighter).Last();
        Check(other.ApiName=="ApiCommAck" && N(other.Fields!["Code"])==1,"other-wrapped-requests-acknowledged");
        // ---- local-ark-battlefield-v2: play (manual clock; slot 1 runs 40..55 min, now 45 min).
        long Id(IReadOnlyDictionary<string,object?> o)=>N(D(o["Char"])["Id"]);
        IReadOnlyDictionary<string,object?> Fort(List<VersionedProtocolAdapter.GatewayFrame> v,int type)=>L(v.First(x=>x.ApiName=="ApiWorldMapNtf").Fields!,"Fortresses").Single(x=>N(x["Type"])==type);
        var view0=Wrapped("ApiUpdateViewReq",new(){["Pos"]=new Dictionary<string,object?>{["X"]=540f,["Y"]=540f},["Level"]=1},fighter);
        var arkRune=L(view0[0].Fields!,"Runes").SingleOrDefault();
        // Ark appeared at 43 min (arkAppearMinutes 3); bot (red = bot side) took its first building at 42 min (botFirstMinutes 2).
        Check(arkRune is not null && N(arkRune["RuneCategory"])==3 && F(D(arkRune["Char"])["Pos"] is IReadOnlyDictionary<string,object?> rp?rp["X"]:null)==545f &&
              L(view0[0].Fields!,"Fortresses").Count(x=>N(D(x["Char"])["AllianceId"])<0)>=1,"v2-ark-on-altar-and-bot-holds-a-building");
        var fort111=Fort(view0,111);var fort124=Fort(view0,124);
        Check(N(D(fort111["Char"])["AllianceId"])==0 && N(D(fort124["Char"])["AllianceId"])==0,"v2-blue-half-buildings-neutral");
        // WorldMapHandler.IsFortressInShield: Status Rest (2) = shield -> MapUIAltarPopUp.OnAttack refuses (client test arkbf2-002).
        Check(L(view0[0].Fields!,"Fortresses").All(x=>N(x["Status"])==1 && N(x["StatusEndTime"])==s.SlotEnd(1)),"v2-buildings-open-for-attack-not-shielded");
        var hero=new object[]{new Dictionary<string,object?>{["HeroId"]=1001,["Label"]=1,["Level"]=30,["Star"]=3}};
        var units=new object[]{new Dictionary<string,object?>{["UnitId"]=4,["Count"]=50_000L}};
        List<VersionedProtocolAdapter.GatewayFrame> March(long target,long who)=>Wrapped("ApiDispatchTroopReq",new()
            {["Heros"]=hero,["Units"]=units,["Dst"]=new Dictionary<string,object?>{["X"]=0f,["Y"]=0f},["TargetId"]=target},who);
        var m1=March(Id(fort111),fighter);var m2=March(Id(fort124),fighter);
        var arkMarch=March(Id(arkRune!),fighter2);
        var ack1=m1.First(x=>x.ApiName=="ApiDispatchTroopAck");
        Check(N(ack1.Fields!["Code"])==1 && D(ack1.Fields!["Square"]).ContainsKey("Move") && F(D(ack1.Fields!["Dst"])["X"])==465f &&
              m1.Any(x=>x.ApiName=="ApiPlayerTroopIndexNtf" && N(L(x.Fields!,"List").Single()["State"])==2) &&
              m1.Any(x=>x.ApiName=="ApiSquareUpdateNtf" && D(x.Fields!["Square"]).ContainsKey("Move")) &&
              m1.Any(x=>x.ApiName=="ApiCastleDetailTroopNtf" && L(x.Fields!,"Units").Any(u=>N(u["UnitId"])==4 && N(u["Count"])==70_000)) &&
              N(arkMarch.First(x=>x.ApiName=="ApiDispatchTroopAck").Fields!["Code"])==1,"v2-1012-typed-ack-with-square-move-dst-and-index");
        var refused=Wrapped("ApiDispatchTroopReq",new(){["Heros"]=Array.Empty<object>(),["Units"]=units,["Dst"]=new Dictionary<string,object?>{["X"]=0f,["Y"]=0f}},fighter).Last();
        Check(refused.ApiName=="ApiDispatchTroopAck" && N(refused.Fields!["Code"])!=1 && refused.Fields!.ContainsKey("Dst"),"v2-1012-refusal-typed-with-dst");
        var path=Wrapped("ApiMovePathReq",new(){["Src"]=new Dictionary<string,object?>{["X"]=239f,["Y"]=802f},["Dst"]=new Dictionary<string,object?>{["X"]=465f,["Y"]=507f}},fighter).Last();
        var detail=Wrapped("ApiStrongholdDetailReq",new(){["CharId"]=Id(fort111)},fighter).Last();
        Check(path.ApiName=="ApiMovePathAck" && L(path.Fields!,"Path").Count==2 && detail.ApiName=="ApiStrongholdDetailAck" && N(detail.Fields!["CharId"])==Id(fort111) &&
              L(detail.Fields!,"Marchs").Count==1,"v2-path-preview-and-building-detail");
        var memberScore=Wrapped("ApiAsBattleMemberScoreReq",new(),fighter).Last();
        Check(memberScore.ApiName=="ApiAsBattleMemberScoreAck" && L(memberScore.Fields!,"List") is { Count:>=1 } scoreList &&
              scoreList.Any(x=>N(x["PlayerId"])==LocalInstanceMaps.PlayerId(fighter) && N(x["AllianceId"])==a) &&
              scoreList.All(x=>x.ContainsKey("BuildingScore") && x.ContainsKey("FlagScore") && x.ContainsKey("KillScore") && x.ContainsKey("GatherScore")),
              "v2-member-score-3113-lists-the-fighters-with-all-score-columns");
        // 2:30 later: all arrived (about 93-100 s at 4 units/s); 111/124 occupied after 60 s; the Ark carried.
        clock.Now=anchor.AddDays(7).AddMinutes(48);
        var view1=Wrapped("ApiUpdateViewReq",new(){["Pos"]=new Dictionary<string,object?>{["X"]=540f,["Y"]=540f},["Level"]=1},fighter);
        Check(N(D(Fort(view1,111)["Char"])["AllianceId"])==a && N(D(Fort(view1,124)["Char"])["AllianceId"])==a && L(Fort(view1,111),"Troops").Count==1 &&
              view1.Any(x=>x.ApiName=="ApiFortressUpdateNtf"),"v2-arrival-plus-occupation-time-makes-buildings-blue");
        Check(new[]{fort111,fort124}.All(f=>view1.Any(x=>x.ApiName=="ApiAsBattleStrongholdNtf" &&
              N(x.Fields!["CharId"])==Id(f) && N(x.Fields!["AllianceId"])==a)),"v2-occupation-push-updates-original-strategic-owner-list");
        Check(L(view1.First(x=>x.ApiName=="ApiWorldMapNtf").Fields!,"Runes").Count==0 &&
              view1.Any(x=>x.ApiName=="ApiAsBattleFlagUpdateNtf" && x.Fields!.ContainsKey("SimpleSquare") && N(D(x.Fields!["Char"])["Type"])==1),
              "v2-ark-picked-up-flag-names-carrier");
        var score=Wrapped("ApiWorldStrongholdListReq",new(),fighter);
        var enterAgain=Wrapped("ApiEnterDungeonMapReq",new(),fighter);
        var ws=enterAgain.First(x=>x.ApiName=="ApiAsBattleWorldScoreNtf");
        Check(N(ws.Fields!["V1AllianceId"])==a && N(ws.Fields!["V2AllianceId"])<0 && N(ws.Fields!["V1Score"])>=350+200 && N(ws.Fields!["V2Score"])>0 &&
              N(ws.Fields!["V1FlagCnt"])==1 && enterAgain.Any(x=>x.ApiName=="ApiAsBattleStateNtf") &&
              L(enterAgain.First(x=>x.ApiName=="ApiAsBattleMapInfoNtf").Fields!,"MemberList").Count>=1,"v2-points-per-alliance-flag-count-state-and-members");
        // local-ark-battlefield-v3: recall of the carrier before the delivery puts the Ark back on the altar (rune again, 3111 names
        // the rune), a new march picks it up again.
        var carrier0=N(D(D(arkMarch.First(x=>x.ApiName=="ApiDispatchTroopAck").Fields!["Square"])["Char"])["Id"]);
        var recallCarrier=Wrapped("ApiReceiveTroopReq",new(){["TroopId"]=carrier0},fighter2);
        Check(recallCarrier.Last().ApiName=="ApiCommAck" && N(recallCarrier.Last().Fields!["Code"])==1 &&
              recallCarrier.Any(x=>x.ApiName=="ApiRuneUpdateNtf" && N(D(x.Fields!["Rune"])["RuneCategory"])==3) &&
              recallCarrier.Any(x=>x.ApiName=="ApiAsBattleFlagUpdateNtf" && N(D(x.Fields!["Char"])["Type"])==13 && !x.Fields!.ContainsKey("SimpleSquare")),
              "v3-recalled-carrier-returns-the-ark-to-the-altar");
        var viewAltar=Wrapped("ApiUpdateViewReq",new(){["Pos"]=new Dictionary<string,object?>{["X"]=540f,["Y"]=540f},["Level"]=1},fighter);
        Check(L(viewAltar.First(x=>x.ApiName=="ApiWorldMapNtf").Fields!,"Runes").Count==1,"v3-ark-on-the-altar-again-in-the-view");
        var arkMarch2=March(Id(arkRune),fighter2);
        Check(N(arkMarch2.First(x=>x.ApiName=="ApiDispatchTroopAck").Fields!["Code"])==1,"v3-second-march-to-the-ark");
        // Recall: march 2 leaves 124 (stays blue), walks home and disappears.
        var m2Id=N(D(m2.First(x=>x.ApiName=="ApiDispatchTroopAck").Fields!["Square"])["Char"] is IReadOnlyDictionary<string,object?> c2?c2["Id"]:null);
        var recall=Wrapped("ApiReceiveTroopReq",new(){["TroopId"]=m2Id},fighter);
        Check(recall.Last().ApiName=="ApiCommAck" && N(recall.Last().Fields!["Code"])==1 &&
              L(recall.First(x=>x.ApiName=="ApiPlayerTroopIndexNtf").Fields!,"List").Single()["State"] is int st && st==2,"v2-1014-recall-walks-home");
        clock.Now=anchor.AddDays(7).AddMinutes(50);
        var view2=Wrapped("ApiUpdateViewReq",new(){["Pos"]=new Dictionary<string,object?>{["X"]=540f,["Y"]=540f},["Level"]=1},fighter);
        Check(view2.Any(x=>x.ApiName=="ApiPlayerTroopIndexNtf" && L(x.Fields!,"List").Any(i=>N(i["TroopId"])==m2Id && N(i["Action"])==2)) &&
              N(D(Fort(view2,124)["Char"])["AllianceId"])==a,"v2-recalled-march-removed-building-stays");
        // Delivery (own rule): the carrier walks into an own building (124, blue) -> the Ark stands there, +arkDeliveryPoints,
        // then arkPointsPerMinute for the owner. 3111 names the building (Char type Fortress 4, no SimpleSquare).
        var carrierId=N(D(D(arkMarch2.First(x=>x.ApiName=="ApiDispatchTroopAck").Fields!["Square"])["Char"])["Id"]);
        var escort=Wrapped("ApiMoveReq",new(){["TroopId"]=carrierId,["Src"]=new Dictionary<string,object?>{["X"]=545f,["Y"]=545f},
            ["Dst"]=new Dictionary<string,object?>{["X"]=568f,["Y"]=645f},["TargetId"]=Id(fort124)},fighter2);
        Check(escort.First(x=>x.ApiName=="ApiMoveAck").Fields!["Troops"] is IEnumerable tr && tr.Cast<object>().Count()==1,"v2-1007-escort-the-ark-to-own-building");
        clock.Now=anchor.AddDays(7).AddMinutes(51);
        var delivered=Wrapped("ApiUpdateViewReq",new(){["Pos"]=new Dictionary<string,object?>{["X"]=540f,["Y"]=540f},["Level"]=1},fighter2);
        var flag=delivered.LastOrDefault(x=>x.ApiName=="ApiAsBattleFlagUpdateNtf");
        Check(flag is not null && N(D(flag.Fields!["Char"])["Type"])==4 && N(D(flag.Fields!["Char"])["Id"])==Id(fort124) && !flag.Fields!.ContainsKey("SimpleSquare") &&
              delivered.Any(x=>x.ApiName=="ApiAsBattleWorldScoreNtf" && N(x.Fields!["V1FlagCnt"])==1),"v2-ark-delivered-into-own-building");
        // local-ark-battlefield-v3: the bot takes the building that holds the Ark botArkRetakeMinutes after the delivery (here 1 min):
        // the building and the Ark turn red, the blue garrison walks home, red holds the flag.
        clock.Now=anchor.AddDays(7).AddMinutes(52);
        var retaken=Wrapped("ApiUpdateViewReq",new(){["Pos"]=new Dictionary<string,object?>{["X"]=540f,["Y"]=540f},["Level"]=1},fighter2);
        var redFlag=retaken.LastOrDefault(x=>x.ApiName=="ApiAsBattleFlagUpdateNtf");
        Check(N(D(Fort(retaken,124)["Char"])["AllianceId"])<0 && redFlag is not null && N(D(redFlag.Fields!["Char"])["Id"])==Id(fort124) &&
              N(D(redFlag.Fields!["Char"])["AllianceId"])<0 && retaken.Any(x=>x.ApiName=="ApiAsBattleWorldScoreNtf" && N(x.Fields!["V2FlagCnt"])==1) &&
              retaken.Any(x=>x.ApiName=="ApiPlayerTroopIndexNtf" && L(x.Fields!,"List").Any(i=>N(i["TroopId"])==carrierId && N(i["State"])==2)),
              "v3-bot-takes-the-ark-building-and-the-ark");
        // Blue takes it back: a march occupies 124 (60 s after arrival) and the Ark changes side with the building.
        var back=March(Id(fort124),fighter2);
        Check(N(back.First(x=>x.ApiName=="ApiDispatchTroopAck").Fields!["Code"])==1,"v3-march-to-retake-the-ark-building");
        clock.Now=anchor.AddDays(7).AddMinutes(54).AddSeconds(50);
        var regained=Wrapped("ApiUpdateViewReq",new(){["Pos"]=new Dictionary<string,object?>{["X"]=540f,["Y"]=540f},["Level"]=1},fighter2);
        var blueFlag=regained.LastOrDefault(x=>x.ApiName=="ApiAsBattleFlagUpdateNtf");
        Check(N(D(Fort(regained,124)["Char"])["AllianceId"])==a && blueFlag is not null && N(D(blueFlag.Fields!["Char"])["AllianceId"])==a &&
              regained.Any(x=>x.ApiName=="ApiAsBattleWorldScoreNtf" && N(x.Fields!["V1FlagCnt"])==1),"v3-blue-retakes-the-building-and-the-ark");
        // The actual original-client exit is wrapped 3017, not plain 3014. An OK-only fallback
        // used to leave a ghost member on the map. Leaving must not recall or delete its garrison.
        var guestRun=(LocalArkRun)fieldRegistry.Get(session)!.Data!;
        var guestSeat=guestRun.Seats[fighter];
        var guestMarches=guestRun.Marches.Values.Where(m=>m.Character==fighter)
            .OrderBy(m=>m.Id).Select(m=>(m.Id,m.State,m.EndMs,m.TargetId)).ToArray();
        Check(guestRun.OnMap.Contains(fighter) && guestRun.OnMap.Contains(fighter2) && guestMarches.Length>0,
              "3017-exit-precondition-active-member-with-own-march");
        var guestExit=Wrapped("ApiGuestExitDungeonMapReq",new(),fighter);
        Check(guestExit.Any(x=>x.ApiName=="ApiCommAck" && N(x.Fields!["Api"])==3017 && N(x.Fields!["Code"])==1) &&
              !guestRun.OnMap.Contains(fighter) && guestRun.OnMap.Contains(fighter2) && guestRun.Seats[fighter]==guestSeat &&
              guestRun.Marches.Values.Where(m=>m.Character==fighter).OrderBy(m=>m.Id)
                  .Select(m=>(m.Id,m.State,m.EndMs,m.TargetId)).SequenceEqual(guestMarches),
              "3017-exit-removes-only-active-member-preserves-seat-and-marches");
        var guestReenter=Wrapped("ApiEnterDungeonMapReq",new(),fighter);
        Check(guestReenter.Any(x=>x.ApiName=="ApiEnterDungeonMapAck") && guestRun.OnMap.Contains(fighter) &&
              guestRun.Seats[fighter]==guestSeat && guestRun.Marches.Values.Where(m=>m.Character==fighter)
                  .OrderBy(m=>m.Id).Select(m=>(m.Id,m.State,m.EndMs,m.TargetId)).SequenceEqual(guestMarches),
              "3017-exit-reenter-restores-same-seat-and-marches");
        // MultiReceiveTroopReq 1019 ("recall all"): march 1 leaves 111.
        var m1Id=N(D(D(ack1.Fields!["Square"])["Char"])["Id"]);
        var multi=Wrapped("ApiMultiReceiveTroopReq",new(){["TroopIds"]=new object[]{m1Id}},fighter);
        Check(multi.Last().ApiName=="ApiCommAck" && N(multi.Last().Fields!["Api"])==1019 && N(multi.Last().Fields!["Code"])==1 &&
              multi.Any(x=>x.ApiName=="ApiPlayerTroopIndexNtf" && L(x.Fields!,"List").Any(i=>N(i["TroopId"])==m1Id && N(i["State"])==2)),"v3-1019-recall-all");
        var exit=Answer(field.Handle(Req("ApiExitDungeonMapReq",new(){["Session"]=session}),AccountOf(connection,fighter),fighter));
        Check(exit.ApiName=="ApiCommAck" && N(exit.Fields!["Code"])==1,"3014-exit-acknowledged");
        lock(pushedTo)pushedTo.Clear();
        clock.Now=anchor.AddDays(7).AddMinutes(56);
        room=L(Answer(wire.Handle(Req("ApiAsBattleInfoReq",new()),1)).Fields!,"Room").Single();
        var result=(IReadOnlyDictionary<string,object?>)room["Result"]!;
        Check(N(room["State"])==3 && N(result["V1Id"])==a && N(result["V2Id"])<0,"slot-1-result-alliance-vs-bot");
        // local-ark-battlefield-v2: the battlefield was entered, so the result is its points (not the power rule 10 000-scale).
        Check(field.FieldScore(store.MatchOf(a,s.CycleStart)!) is { } fs && fs.Blue==N(result["V1Score"]) && fs.Red==N(result["V2Score"]) && fs.Blue>2000 && fs.Red>0,
              "v2-result-from-battlefield-points");
        var aWins=N(result["V1Score"])>=N(result["V2Score"]);var aGroup=aWins?LocalArkStore.WinReward:LocalArkStore.LoseReward;
        Console.WriteLine($"ARK_CHECK_INFO slot 1 points blue {result["V1Score"]} : red {result["V2Score"]}");
        Check(!room.ContainsKey("Dungeon") && fieldRegistry.Get(session) is {Finished:true} &&
              N(Answer(field.Handle(land,AccountOf(connection,fighter),fighter)).Fields!["Code"])==LocalInstanceMaps.NotInThisDungeon,
              "battlefield-slot-end-no-dungeon-no-new-entry");
        var late=Wrapped("ApiUpdateViewReq",new(){["Pos"]=new Dictionary<string,object?>{["X"]=540f,["Y"]=540f},["Level"]=1},fighter);
        Check(late.Any(x=>x.ApiName=="ApiWorldMapNtf") &&
              N(Answer(field.Handle(Req("ApiExitDungeonMapReq",new(){["Session"]=session}),AccountOf(connection,fighter),fighter)).Fields!["Code"])==1,
              "member-still-on-the-map-is-answered-and-can-leave");
        // local-ark-battlefield-v3: battle end as in the original client flow (3118 FightRank, then 3119 report; GVGHUD -> GVGVictory/
        // GVGDefeat -> GVGMVPPopUp -> GVGDataPopUp -> GVGPersonalMedalPopUp -> ExitBattleField VIEW_NONE).
        var record=late.FirstOrDefault(x=>x.ApiName=="ApiAsBattleRecordNtf");var report=late.FirstOrDefault(x=>x.ApiName=="ApiAsBattleReportNtf");
        Check(record is not null && report is not null && late.IndexOf(record)<late.IndexOf(report),"v3-end-record-before-report");
        var ranks=L(record!.Fields!,"FightRank");
        Check(ranks.Count==4 && ranks.All(r=>r["Typ"] is "BuildingScore" or "FlagScore" or "GatherScore" or "KillScore" && N(r["Rank"])>=1) &&
              ranks.Any(r=>r["Typ"] is "BuildingScore" && N(r["Score"])>0),"v3-fight-rank-4-medal-entries-with-personal-points");
        var endInfos=L(report!.Fields!,"AsInfos");var asResult=D(report.Fields!["AsResult"]);var v1=D(asResult["V1"]);var v2=D(asResult["V2"]);
        int Total(IReadOnlyDictionary<string,object?> r)=>(int)(N(r["FlagScore"])+N(r["BuildingScore"])+N(r["GatherScore"]));
        Check(endInfos.Count==2 && endInfos.Any(x=>x["IsBlue"] is true && N(x["AllianceId"])==a) && endInfos.Any(x=>x["IsBlue"] is false && N(x["AllianceId"])<0) &&
              N(v1["AllianceId"])==a && Total(v1)==N(result["V1Score"]) && Total(v2)==N(result["V2Score"]) && N(v1["FlagScore"])>=500 &&
              v1["IsWin"] is bool w1 && w1==aWins,"v3-report-sides-and-totals-equal-the-result");
        var mvpId=N(asResult["MVPPlayerId"]);
        Check(L(v1,"Members").Any(x=>N(x["PlayerId"])==mvpId) && N(asResult["MVPHeroId"])==1001 && (asResult["MVPName"] as string)?.Length>0,
              "v3-mvp-is-a-member-with-commander");
        List<VersionedProtocolAdapter.GatewayFrame> pushedFrames;
        lock(pushedTo)pushedFrames=pushedTo.Where(x=>x.Player==membersA[2]).SelectMany(x=>
        {
            var list=new List<VersionedProtocolAdapter.GatewayFrame>();
            for(var offset=0;offset<x.Bytes.Length;)
            {
                if(!protocol.TryDecodeFrame(x.Bytes.AsSpan(offset),out var frame,out var used) || frame is null || used<=0)throw new InvalidDataException("Undecodable push");
                if(frame.ApiId==3006)list.Add(dungeonTransport.DecodeNotification(frame).Inner);
                offset+=used;
            }
            return list;
        }).ToList();
        Check(pushedFrames.Any(x=>x.ApiName=="ApiAsBattleRecordNtf") && pushedFrames.Any(x=>x.ApiName=="ApiAsBattleReportNtf"),"v3-end-pushed-to-the-fighter-on-the-map");
        Check(!Wrapped("ApiUpdateViewReq",new(){["Pos"]=new Dictionary<string,object?>{["X"]=540f,["Y"]=540f},["Level"]=1},fighter).Any(x=>x.ApiName=="ApiAsBattleReportNtf"),
              "v3-end-sent-once");
        field.Sweep(clock.Now.AddMinutes(LocalArkBattlefield.RetainMinutes).ToUnixTimeMilliseconds());
        Check(fieldRegistry.Get(session) is null,"finished-instance-removed-after-retention");
        Check(N(result.GetValueOrDefault("V1Idx"))==0 && N(result.GetValueOrDefault("V2Idx"))==0,"result-team-index-0-based");
        Check(Convert.ToInt64(Sql(connection,"SELECT count(*) FROM local_reward_ledger WHERE source=$1 AND grant_key LIKE $2",LocalArkStore.Source,"ark:%:"+aGroup))>=LocalArkStore.MinTeam,
              "result-reward-to-every-team-member");
        store.Advance(clock.Now.ToUnixTimeMilliseconds());
        Check(Convert.ToInt64(Sql(connection,"SELECT count(*) FROM local_reward_ledger WHERE source=$1 AND grant_key LIKE $2",LocalArkStore.Source,"ark:%:"+aGroup))==
              Convert.ToInt64(Sql(connection,"SELECT count(DISTINCT character_id) FROM local_reward_ledger WHERE source=$1 AND grant_key LIKE $2",LocalArkStore.Source,"ark:%:"+aGroup)),"rewards-once");
        var history=Answer(wire.Handle(Req("ApiAsBattleHistoryReq",new()),1));
        Check(L(history.Fields!,"List").Count>=1 && N(L(history.Fields!,"List")[0]["V1Id"])==a,"history-lists-result");
        // ---- local-ark-battlefield-v4: fights (slot 2 = alliance B against the bot side, 60..75 min) on a battlefield with the shared
        // combat formula. Reward and fight report mails from here on (local-mail-v1).
        using var mail=new LocalMailStore(connection,LocalMailRules.Current??throw new InvalidDataException("mail section required"),
            LocalMailCatalogue.Load(cataloguePath),protocol.Encode,null,clock);
        store.Mail=mail;
        var combatSettings=LocalCombatSettings.Load(Environment.GetEnvironmentVariable("ROK_LOCAL_GAME_RULES"))??throw new InvalidDataException("combat must be enabled in the checked config");
        var fightRules=LocalArkBattlefieldRules.FromTables(reader,fieldSettings,combatSettings);
        var fs4=fightRules.Settings;
        Check(fightRules.Combat is not null && fs4.Fights && fs4.BotGarrisonUnit==1 && fs4.BotGarrisonCount==1500 && fs4.FightDeadShare==0.2 && fs4.FightMinSeconds==10 &&
              fs4.BotAttackFirstMinutes==5 && fs4.BotAttackEveryMinutes==4 && fs4.BotAttackCount==1500,"v4-shipped-fight-values");
        var field2=new LocalArkBattlefield(protocol,store,fightRules,new LocalInstanceTransport(protocol,dungeonTransport),fieldRegistry);
        field2.HomeUnits=()=>[(4,120_000L),(1,4158L)];
        wire.Battlefield=field2;
        var view540=new Dictionary<string,object?>{["Pos"]=new Dictionary<string,object?>{["X"]=540f,["Y"]=540f},["Level"]=1};
        clock.Now=anchor.AddDays(7).AddMinutes(61);
        var fighterB=LocalArkStore.Character(membersB[1]);
        var roomB=L(Answer(wire.Handle(Req("ApiAsBattleInfoReq",new()),fighterB)).Fields!,"Room").Single();
        curSession=(roomB.GetValueOrDefault("Dungeon") as IReadOnlyDictionary<string,object?>)?["Session"] as string??"";curField=field2;
        Check(curSession.Length>0 && curSession!=session,"v4-slot-2-own-instance");
        var enterB=Wrapped("ApiEnterDungeonMapReq",new(),fighterB).First(x=>x.ApiName=="ApiEnterDungeonMapAck");
        var homeB=D(D(D(D(enterB.Fields!["WorldMap"])["Castle"])["Char"])["Pos"]);
        clock.Now=anchor.AddDays(7).AddMinutes(62).AddSeconds(30);
        var v4=Wrapped("ApiUpdateViewReq",view540,fighterB);
        var botFort=L(v4.First(x=>x.ApiName=="ApiWorldMapNtf").Fields!,"Fortresses").First(x=>N(D(x["Char"])["AllianceId"])<0);
        Check(L(botFort,"Troops").Count==1 && L(L(botFort,"Troops")[0],"Units").Any(u=>N(u["UnitId"])==1 && N(u["Count"])==1500),"v4-bot-building-holds-a-garrison");
        var botB=fightRules.Strongholds.Single(x=>x.Id==N(botFort["Type"]));
        long Travel(double x1,double y1,double x2,double y2)=>(long)Math.Ceiling(Math.Sqrt((x2-x1)*(x2-x1)+(y2-y1)*(y2-y1))/fs4.MarchSpeed*1000);
        var t0=clock.Now;
        var attack=Wrapped("ApiDispatchTroopReq",new(){["Heros"]=hero,["Units"]=new object[]{new Dictionary<string,object?>{["UnitId"]=4,["Count"]=50_000L}},
            ["Dst"]=new Dictionary<string,object?>{["X"]=0f,["Y"]=0f},["TargetId"]=Id(botFort)},fighterB);
        var attackAck=attack.First(x=>x.ApiName=="ApiDispatchTroopAck");
        var attackId=N(D(D(attackAck.Fields!["Square"])["Char"])["Id"]);
        Check(N(attackAck.Fields!["Code"])==1,"v4-march-against-a-bot-building");
        var arrive=t0.AddMilliseconds(Travel(F(homeB["X"]),F(homeB["Y"]),botB.X,botB.Y));
        clock.Now=arrive.AddSeconds(3);
        var fighting=Wrapped("ApiUpdateViewReq",view540,fighterB);
        Check(Fort(fighting,botB.Id)["IsFighting"] is true && N(D(Fort(fighting,botB.Id)["Char"])["AllianceId"])<0 &&
              L(fighting.First(x=>x.ApiName=="ApiWorldMapNtf").Fields!,"Squares").Any(s=>N(D(s["Char"])["Id"])==attackId && s["IsFighting"] is true),
              "v4-fight-starts-on-arrival-and-is-visible");
        clock.Now=arrive.AddSeconds(fs4.FightMinSeconds+5);
        var won=Wrapped("ApiUpdateViewReq",view540,fighterB);
        var wonFort=Fort(won,botB.Id);
        var left=L(wonFort,"Troops").Where(x=>N(x["TroopId"])==attackId).SelectMany(x=>L(x,"Units")).Sum(u=>N(u["Count"]));
        Check(N(D(wonFort["Char"])["AllianceId"])==b && wonFort.GetValueOrDefault("IsFighting") is not true && left is >0 and <50_000 &&
              L(wonFort,"Troops").All(x=>N(x["TroopId"])==attackId),"v4-attacker-wins-the-building-changes-owner");
        var lost=50_000-left;var dead=(long)Math.Floor(lost*fs4.FightDeadShare);
        var poolAfter=won.Last(x=>x.ApiName=="ApiCastleDetailTroopNtf");
        Check(L(poolAfter.Fields!,"Units").Any(u=>N(u["UnitId"])==4 && N(u["Count"])==120_000-left-dead) && dead>0,
              "v4-losses-dead-leave-the-pool-wounded-return-to-it");
        Console.WriteLine($"ARK_CHECK_INFO v4 fight 1: 50000 siege against 1500 infantry, lost {lost} ({dead} dead)");
        Check(Convert.ToInt64(Sql(connection,"SELECT count(*) FROM local_mails WHERE character_id=$1 AND dedupe_key LIKE 'ark-fight:%'",fighterB))==1,"v4-battle-report-mail-to-the-attacker");
        // Teleport (v4): 1031 check, plain 3018, the castle moves with wrapped 1036 RelocateNtf; 3106 counts down from 10.
        var near=new Dictionary<string,object?>{["X"]=(float)Math.Clamp(botB.X+botB.Radius+10,20,1060),["Y"]=(float)botB.Y};
        var far=new Dictionary<string,object?>{["X"]=540f,["Y"]=900f};
        var checkFar=Wrapped("ApiRelocateCheckReq",new(){["Pos"]=far,["ItemId"]=0},fighterB).Single(x=>x.ApiName=="ApiRelocateCheckAck");
        var checkNear=Wrapped("ApiRelocateCheckReq",new(){["Pos"]=near,["ItemId"]=0},fighterB).Single(x=>x.ApiName=="ApiRelocateCheckAck");
        Check(N(checkFar.Fields!["Code"])!=1 && N(checkNear.Fields!["Code"])==1 && N(checkNear.Fields!["ItemId"])==0,"v4-teleport-check-only-near-an-own-building");
        lock(pushedTo)pushedTo.Clear();
        var relocate=Req("ApiDungeonMapRelocateReq",new(){["Session"]=curSession,["Pos"]=near});
        Check(field2.Claims(relocate),"v4-claims-plain-3018");
        var relocated=Answer(field2.Handle(relocate,AccountOf(connection,fighterB),fighterB));
        List<VersionedProtocolAdapter.GatewayFrame> PushedTo(long player)
        {
            lock(pushedTo)return pushedTo.Where(x=>x.Player==player).SelectMany(x=>
            {
                var list=new List<VersionedProtocolAdapter.GatewayFrame>();
                for(var offset=0;offset<x.Bytes.Length;)
                {
                    if(!protocol.TryDecodeFrame(x.Bytes.AsSpan(offset),out var frame,out var used) || frame is null || used<=0)throw new InvalidDataException("Undecodable push");
                    if(frame.ApiId==3006)list.Add(dungeonTransport.DecodeNotification(frame).Inner);
                    offset+=used;
                }
                return list;
            }).ToList();
        }
        var moved=PushedTo(membersB[1]);
        var relocNtf=moved.FirstOrDefault(x=>x.ApiName=="ApiRelocateNtf");
        Check(relocated.ApiName=="ApiCommAck" && N(relocated.Fields!["Code"])==1 && relocNtf is not null &&
              F(D(D(D(relocNtf.Fields!["Castle"])["Char"])["Pos"])["X"])==(float)near["X"]! && N(D(D(relocNtf.Fields!["Castle"])["Char"])["Id"])==N(D(D(D(enterB.Fields!["WorldMap"])["Castle"])["Char"])["Id"]) &&
              moved.Any(x=>x.ApiName=="ApiAsBattleWorldScoreNtf" && N(x.Fields!["V1RelocateCnt"])==9),"v4-teleport-3018-moves-the-castle-1036-and-counts-down");
        var refusedTeleport=Answer(field2.Handle(Req("ApiDungeonMapRelocateReq",new(){["Session"]=curSession,["Pos"]=far}),AccountOf(connection,fighterB),fighterB));
        Check(N(refusedTeleport.Fields!["Code"])!=1,"v4-teleport-far-from-own-buildings-refused");
        // Next bot attack (65, 69, 73 min) after the takeover: from the red start to the blue building nearest to it (the one just
        // taken), visible as a red march.
        var takenAt=arrive.AddSeconds(fs4.FightMinSeconds);
        var attackAt=new[]{65,69,73}.Select(x=>anchor.AddDays(7).AddMinutes(x)).First(x=>x>=takenAt);
        clock.Now=attackAt.AddSeconds(5);
        var botMarching=Wrapped("ApiUpdateViewReq",view540,fighterB);
        Check(L(botMarching.First(x=>x.ApiName=="ApiWorldMapNtf").Fields!,"Squares").Any(s=>N(D(s["Char"])["AllianceId"])<0 && s.ContainsKey("Move") &&
              F(D(D(s["Move"])["Path"] is IEnumerable p?p.Cast<object>().Last():null)["X"])==(float)botB.X),"v4-bot-attack-march-on-a-blue-building");
        var botArrive=attackAt.AddMilliseconds(Travel(fightRules.Red.X,fightRules.Red.Y,botB.X,botB.Y));
        clock.Now=botArrive.AddSeconds(fs4.FightMinSeconds+5);
        var defended=Wrapped("ApiUpdateViewReq",view540,fighterB);
        var defFort=Fort(defended,botB.Id);
        Check(N(D(defFort["Char"])["AllianceId"])==b && N(L(defFort,"Troops").Single()["TroopId"])==attackId &&
              !L(defended.First(x=>x.ApiName=="ApiWorldMapNtf").Fields!,"Squares").Any(s=>N(D(s["Char"])["AllianceId"])<0 && s["IsFighting"] is true) &&
              Convert.ToInt64(Sql(connection,"SELECT count(*) FROM local_mails WHERE character_id=$1 AND dedupe_key LIKE 'ark-fight:%'",fighterB))==2,
              "v4-bot-attack-beaten-building-stays-defender-report");
        // Battle end: kills on the personal result page (KillScore) and the side result (Killed/BeKilled).
        clock.Now=anchor.AddDays(7).AddMinutes(76);
        var end4=Wrapped("ApiUpdateViewReq",view540,fighterB);
        var rank4=L(end4.First(x=>x.ApiName=="ApiAsBattleRecordNtf").Fields!,"FightRank");
        var side4=D(D(end4.First(x=>x.ApiName=="ApiAsBattleReportNtf").Fields!["AsResult"])["V1"]);
        Check(rank4.Any(r=>r["Typ"] is "KillScore" && N(r["Score"])>=1500) && N(side4["Killed"])>=1500 && N(side4["BeKilled"])>=lost,"v4-kills-on-the-result-pages");
        // local-ark-records-v1: personal data page (7523 -> 7524) from the stored record of the slot; league pages answered empty.
        var personal=Answer(wire.Handle(Req("ApiPlayerEgyptStatInfoReq",new(){["PlayerId"]=membersB[1]}),fighterB));
        Check(personal.ApiName=="ApiPlayerEgyptStatInfoAck" && N(personal.Fields!["MatchCnt"])==1 && N(personal.Fields!["MvpCnt"])==1 && N(personal.Fields!["AvgKillScore"])>=1500 &&
              N(personal.Fields!["PlayerId"])==membersB[1],"records-7524-personal-data-from-the-battle");
        var honor=Answer(wire.Handle(Req("ApiAsBattleHonorInfoReq",new(){["PlayerId"]=membersB[1]}),fighterB));
        var season=Req("ApiRankRangeReq",new(){["RankName"]="Player:EgyptRankSeason:KillScore:1:1",["From"]=0L,["To"]=32L});
        Check(honor.ApiName=="ApiAsBattleHonorInfoAck" && N(honor.Fields!["Code"])==1 && LocalArkWire.Handles(season) &&
              Answer(wire.Handle(season,fighterB)).ApiName=="ApiRankListAck","records-honor-3407-and-league-season-221-answered");
        // Slot 2: alliance B vs bot.
        clock.Now=anchor.AddDays(7).AddMinutes(80);
        var infoB=Answer(wire.Handle(Req("ApiAsBattleInfoReq",new()),ownerB));
        var resultB=(IReadOnlyDictionary<string,object?>)L(infoB.Fields!,"Room").Single()["Result"]!;
        Check(N(resultB["V1Id"])==b && N(infoB.Fields!["Status"])==2,"slot-2-result-for-alliance-b");
        // Next cycle: back to enrolment without team.
        clock.Now=anchor.AddDays(7).AddMinutes(125);
        info=Answer(wire.Handle(Req("ApiAsBattleInfoReq",new()),1));
        Check(N(info.Fields!["Status"])==0 && L(info.Fields!,"EnrollInfo").Count==1 && N(L(info.Fields!,"EnrollInfo")[0]["Slot"])==0 && L(info.Fields!,"Room").Count==0,"next-cycle-starts-with-empty-team-I");
        // ---- local-ark-teams-v1 (cycle 2): alliance C with 46 members = team I (30 fighters + 1 reserve) and team II (15), slot 2.
        List<VersionedProtocolAdapter.GatewayFrame> Frames(byte[] bytes)
        {
            var list=new List<VersionedProtocolAdapter.GatewayFrame>();
            for(var offset=0;offset<bytes.Length;)
            {
                if(!protocol.TryDecodeFrame(bytes.AsSpan(offset),out var frame,out var used) || frame is null || used<=0)throw new InvalidDataException("Undecodable frames");
                required.Verify(protocol,frame);list.Add(frame);offset+=used;
            }
            return list;
        }
        var persistenceC=new Rok.Persistence.PostgresStore(connection);
        var accountC=persistenceC.CreateAccount("ark-check-owner-"+Guid.NewGuid().ToString("N")[..8]).GetAwaiter().GetResult();
        var ownerC=persistenceC.CreateCharacter(accountC,1,"ArkOwnC"+Guid.NewGuid().ToString("N")[..4],1).GetAwaiter().GetResult();
        persistenceC.DisposeAsync().AsTask().GetAwaiter().GetResult();
        Sql(connection,"UPDATE resources SET amount=100000 WHERE character_id=$1 AND kind='gems'",ownerC); // explicit test gems (check only)
        var allianceC=Alliance(connection,alliances,ownerC,"TC",46,created);
        var membersC=alliances.Members(allianceC).Select(m=>LocalInstanceMaps.PlayerId(m.Character)).OrderBy(x=>x).ToArray();
        var teamC1=membersC.Take(30).ToArray();var reserveC=membersC[30];var teamC2=membersC.Skip(31).Take(15).ToArray();
        var early=Frames(wire.Handle(Req("ApiAsBattleCreateSubReq",new()),ownerC));
        Check(early.Last().ApiName=="ApiCommAck" && N(early.Last().Fields!["Code"])==3096,"teams-create-sub-needs-a-full-team-I-3096");
        Check(store.SaveMembers(ownerC,1,teamC1,[reserveC],[teamC1[0]])==1,"teams-team-I-30-fighters-and-a-reserve");
        var createdSub=Frames(wire.Handle(Req("ApiAsBattleCreateSubReq",new()),ownerC));
        Check(createdSub.Count==2 && createdSub[0].ApiName=="ApiAsBattleInfoNtf" && L(createdSub[0].Fields!,"EnrollInfo").Count==2 &&
              createdSub[1].ApiName=="ApiCommAck" && N(createdSub[1].Fields!["Code"])==1,"teams-3401-creates-team-II-3115-before-the-ok");
        var deleted=Frames(wire.Handle(Req("ApiAsBattleDeleteSubReq",new(){["AllianceId"]=allianceC,["Idx"]=1}),ownerC));
        Check(deleted.Count==2 && N(deleted[0].Fields!["Code"])==1 && deleted[1].ApiName=="ApiAsBattleInfoNtf" && L(deleted[1].Fields!,"EnrollInfo").Count==1,
              "teams-3410-deletes-team-II-with-3115");
        Check(N(Frames(wire.Handle(Req("ApiAsBattleCreateSubReq",new()),ownerC)).Last().Fields!["Code"])==1,"teams-team-II-created-again");
        Check(Code(wire.Handle(Req("ApiAsBattleUpdateMembersReq",new(){["AllMembers"]=new object[]{new Dictionary<string,object?>{["Idx"]=1,
            ["Members"]=teamC2.Take(14).Append(teamC1[5]).Cast<object>().ToArray()}}}),ownerC))==3114,"teams-player-of-team-I-not-in-team-II-3114");
        Check(Code(wire.Handle(Req("ApiAsBattleUpdateMembersReq",new(){["AllMembers"]=new object[]{new Dictionary<string,object?>{["Idx"]=1,
            ["Members"]=teamC2.Cast<object>().ToArray(),["Commander"]=new object[]{teamC2[0]}}}}),ownerC))==1,"teams-team-II-saved-wire-idx-1");
        Check(Code(wire.Handle(Req("ApiAsBattleEnrollReq",new(){["Slot"]=2,["Idx"]=1}),ownerC))==3098,"teams-team-II-registers-only-after-team-I-3098");
        Check(Code(wire.Handle(Req("ApiAsBattleEnrollReq",new(){["Slot"]=2,["Idx"]=0}),ownerC))==1 && Code(wire.Handle(Req("ApiAsBattleEnrollReq",new(){["Slot"]=2,["Idx"]=1}),ownerC))==1,
              "teams-team-I-and-II-enrol-slot-2");
        Check(N(Frames(wire.Handle(Req("ApiAsBattleCreateSubReq",new()),ownerC)).Last().Fields!["Code"])==3096,"teams-team-III-needs-a-full-team-II-3096");
        var enrolledC=L(Answer(wire.Handle(Req("ApiAsBattleInfoReq",new()),ownerC)).Fields!,"EnrollInfo");
        Check(enrolledC.Count==2 && enrolledC.All(e=>N(e["Slot"])==2) && ((IEnumerable)enrolledC[1]["Members"]!).Cast<object>().Count()==15,"teams-3101-lists-team-I-and-II");
        // Next cycle: both local alliances in slot 1 -> alliance vs alliance, rewards win/lose as claimable system mails.
        Check(store.SaveMembers(1,1,membersA.Skip(1).ToArray(),[],[membersA[0]])==1 && store.Enroll(1,1,1)==1 &&
              store.SaveMembers(ownerB,1,membersB,[],[])==1 && store.Enroll(ownerB,1,1)==1,"both-alliances-enrol-slot-1");
        clock.Now=anchor.AddDays(7).AddMinutes(120+45);
        var pvp=L(Answer(wire.Handle(Req("ApiAsBattleInfoReq",new()),ownerB)).Fields!,"Room").Single();
        var sides=L(pvp,"AsInfos");
        Check(sides.Select(x=>N(x["AllianceId"])).OrderBy(x=>x).SequenceEqual(new[]{a,b}.OrderBy(x=>x)) && N(pvp["State"])==2,"alliance-vs-alliance-matched");
        clock.Now=anchor.AddDays(7).AddMinutes(120+56);
        var pvpResult=(IReadOnlyDictionary<string,object?>)L(Answer(wire.Handle(Req("ApiAsBattleInfoReq",new()),1)).Fields!,"Room").Single()["Result"]!;
        var cycle2=anchor.AddDays(7).AddMinutes(120).ToUnixTimeMilliseconds();
        Check(N(pvpResult["V1Score"])>N(pvpResult["V2Score"]) &&
              Convert.ToInt64(Sql(connection,"SELECT count(*) FROM local_mails WHERE dedupe_key=$1 AND template_id=186",$"ark:{cycle2}:1:9111"))>=LocalArkStore.MinTeam &&
              Convert.ToInt64(Sql(connection,"SELECT count(*) FROM local_mails WHERE dedupe_key=$1 AND template_id=280",$"ark:{cycle2}:1:9112"))>=LocalArkStore.MinTeam &&
              Convert.ToInt64(Sql(connection,"SELECT count(*) FROM local_reward_ledger WHERE source=$1 AND grant_key LIKE $2",LocalArkStore.Source,$"ark:{cycle2}:%"))==0,
              "alliance-vs-alliance-rewards-as-system-mails");
        store.Advance(clock.Now.ToUnixTimeMilliseconds());wire.Handle(Req("ApiAsBattleInfoReq",new()),1);
        Check(Convert.ToInt64(Sql(connection,"SELECT count(*) FROM local_mails WHERE dedupe_key LIKE $1",$"ark:{cycle2}:%"))==
              Convert.ToInt64(Sql(connection,"SELECT count(DISTINCT (character_id,dedupe_key)) FROM local_mails WHERE dedupe_key LIKE $1",$"ark:{cycle2}:%")),
              "reward-mails-once-per-member");
        var oneMail=Convert.ToInt64(Sql(connection,"SELECT id FROM local_mails WHERE dedupe_key=$1 AND character_id=1",$"ark:{cycle2}:1:9111"));
        Check(Convert.ToInt64(Sql(connection,"SELECT count(*) FROM local_mail_attachments WHERE mail_id=$1 AND jsonb_array_length(loot)>0",oneMail))>=1,"reward-mail-has-attachment");
        // ---- local-ark-teams-v1: slot 2 of cycle 2 runs (180..195 min): team I and team II of alliance C each against the bot side.
        clock.Now=anchor.AddDays(7).AddMinutes(120+65);
        var roomsC=L(Answer(wire.Handle(Req("ApiAsBattleInfoReq",new()),ownerC)).Fields!,"Room");
        string? Session(IReadOnlyDictionary<string,object?> room)=>(room.GetValueOrDefault("Dungeon") as IReadOnlyDictionary<string,object?>)?.GetValueOrDefault("Session") as string;
        Check(roomsC.Count==2 && roomsC.All(r=>N(L(r,"AsInfos")[0]["AllianceId"])==allianceC && N(L(r,"AsInfos")[1]["AllianceId"])<0 && N(r["State"])==2) &&
              N(L(roomsC[0],"AsInfos")[0]["Idx"])==0 && N(L(roomsC[1],"AsInfos")[0]["Idx"])==1 && Session(roomsC[0]) is { } s0 && Session(roomsC[1]) is { } s1 && s0!=s1,
              "teams-room-I-and-II-each-against-the-bot-own-instances");
        // Substitute promotion: the reserve of team I gets Room[0].Dungeon and may land while fewer players of its side are on the map
        // than team I has fighters.
        var reserveCharacter=LocalArkStore.Character(reserveC);
        var reserveRoom=L(Answer(wire.Handle(Req("ApiAsBattleInfoReq",new()),reserveCharacter)).Fields!,"Room")[0];
        var reserveLand=Answer(field2.Handle(Req("ApiLandDungeonMapReq",new(){["Session"]=Session(reserveRoom)}),AccountOf(connection,reserveCharacter),reserveCharacter));
        Check(reserveLand.ApiName=="ApiLandDungeonMapAck","teams-reserve-promoted-may-enter-the-battlefield");
        var team2Character=LocalArkStore.Character(teamC2[3]);
        var team2Land=Answer(field2.Handle(Req("ApiLandDungeonMapReq",new(){["Session"]=Session(roomsC[0])}),AccountOf(connection,team2Character),team2Character));
        Check(team2Land.ApiName=="ApiCommAck" && N(team2Land.Fields!["Code"])==LocalInstanceMaps.NotInThisDungeon,"teams-team-II-fighter-not-in-the-team-I-instance");
        clock.Now=anchor.AddDays(7).AddMinutes(120+76);
        var cMembers=membersC.Select(LocalArkStore.Character).ToArray();
        var resultsC=L(Answer(wire.Handle(Req("ApiAsBattleInfoReq",new()),ownerC)).Fields!,"Room");
        Check(resultsC.Count==2 && resultsC.All(r=>r.ContainsKey("Result")) && N(D(resultsC[1]["Result"])["V1Idx"])==1 &&
              Convert.ToInt64(Sql(connection,"SELECT count(DISTINCT character_id) FROM local_mails WHERE dedupe_key LIKE $1 AND character_id=ANY($2)",$"ark:{cycle2}:2:t2:%",cMembers))==15 &&
              Convert.ToInt64(Sql(connection,"SELECT count(DISTINCT character_id) FROM local_mails WHERE dedupe_key ~ $1 AND character_id=ANY($2)",$"^ark:{cycle2}:2:911[123]$",cMembers))==31,
              "teams-results-and-reward-mails-per-team");
        Check(L(Answer(wire.Handle(Req("ApiAsBattleHistoryReq",new()),ownerC)).Fields!,"List").Count==2,"teams-history-lists-both-teams");
        // ---- local-alliance-member-cap-v1 + team III (cycle 3, 240..360 min): alliance C researches the member capacity techniques
        // through donations and research (test aids: points x100000, costs x0.001, own manual clock for the research times), its
        // cap grows 50 -> 80, it grows to 80 members (the 81st is refused), then teams I (30), II (30) and III (15) enrol in slot 1.
        Check(allianceRules.MemberCapGrows && alliances.MemberCap(allianceC) is {Total:50,Base:50,Technique:0},"cap-team3-alliance-c-starts-at-50");
        var capSettings=allianceRules.Settings with{Ext=allianceRules.Settings.Ext! with{TechniquePointFactor=100_000,TechniqueCostFactor=0.001}};
        var capClock=new ManualClock(DateTimeOffset.UtcNow);
        using(var capStore=new LocalAllianceStore(connection,LocalAllianceRules.LoadCatalogue(cataloguePath,capSettings),capClock))
        {
            var (capLevels,capDonations)=LocalAllianceTechniqueFixture.Complete(capStore,c=>AccountOf(connection,c),allianceC,ownerC,[ownerC],Team3Techniques,
                end=>{if(capClock.Now.ToUnixTimeMilliseconds()<end)capClock.Now=DateTimeOffset.FromUnixTimeMilliseconds(end);});
            Check(capLevels==72 && capDonations>=capLevels && capStore.TechNode(allianceC,202).Level==5 && capStore.TechNode(allianceC,217).Level==8,
                "cap-team3-r22-5-and-r36-8-with-72-prerequisite-levels-researched");
        }
        Check(alliances.MemberCap(allianceC) is {Total:80,Base:50,Center:0,Flags:0,Technique:30},"cap-team3-alliance-c-cap-80-from-technique-14001");
        Alliance(connection,alliances,ownerC,"TC",80,created);
        var persistence81=new Rok.Persistence.PostgresStore(connection);
        var account81=persistence81.CreateAccount("ark-check-cap-"+Guid.NewGuid().ToString("N")[..8]).GetAwaiter().GetResult();
        var character81=persistence81.CreateCharacter(account81,1,"ArkCap81"+Guid.NewGuid().ToString("N")[..4],1).GetAwaiter().GetResult();
        persistence81.DisposeAsync().AsTask().GetAwaiter().GetResult();
        Check(alliances.MemberCount(allianceC)==80 && alliances.Apply(account81,character81,allianceC,false).Code==LocalAllianceCodes.MemberFull,"cap-team3-81st-member-refused-1024");
        clock.Now=anchor.AddDays(7).AddMinutes(245); // cycle 3 enrolment
        var members3=alliances.Members(allianceC).Select(m=>LocalInstanceMaps.PlayerId(m.Character)).OrderBy(x=>x).ToArray();
        var t3a=members3.Take(30).ToArray();var t3b=members3.Skip(30).Take(30).ToArray();var t3c=members3.Skip(60).Take(15).ToArray();var t3r=members3[75];
        Check(store.SaveMembers(ownerC,1,t3a,[t3r],[t3a[0]])==1,"team3-team-I-30-and-a-reserve");
        Check(N(Frames(wire.Handle(Req("ApiAsBattleCreateSubReq",new()),ownerC)).Last().Fields!["Code"])==1 && store.SaveMembers(ownerC,2,t3b,[],[t3b[0]])==1,
            "team3-team-II-30-saved");
        var createdIII=Frames(wire.Handle(Req("ApiAsBattleCreateSubReq",new()),ownerC));
        Check(N(createdIII.Last().Fields!["Code"])==1 && createdIII[0].ApiName=="ApiAsBattleInfoNtf" && L(createdIII[0].Fields!,"EnrollInfo").Count==3,"team3-3401-creates-team-III-after-a-full-team-II");
        Check(Code(wire.Handle(Req("ApiAsBattleUpdateMembersReq",new(){["AllMembers"]=new object[]{new Dictionary<string,object?>{["Idx"]=2,
            ["Members"]=t3c.Cast<object>().ToArray(),["Commander"]=new object[]{t3c[0]}}}}),ownerC))==1,"team3-team-III-15-saved-wire-idx-2");
        Check(N(Frames(wire.Handle(Req("ApiAsBattleCreateSubReq",new()),ownerC)).Last().Fields!["Code"])==3114,"team3-no-fourth-team-3114");
        Check(new[]{0,1,2}.All(i=>Code(wire.Handle(Req("ApiAsBattleEnrollReq",new(){["Slot"]=1,["Idx"]=i}),ownerC))==1),"team3-teams-I-II-III-enrol-slot-1");
        var enrolled3=L(Answer(wire.Handle(Req("ApiAsBattleInfoReq",new()),ownerC)).Fields!,"EnrollInfo");
        Check(enrolled3.Count==3 && enrolled3.All(e=>N(e["Slot"])==1) && ((IEnumerable)enrolled3[2]["Members"]!).Cast<object>().Count()==15,"team3-3101-lists-three-registered-teams");
        clock.Now=anchor.AddDays(7).AddMinutes(240+45); // slot 1 of cycle 3 (280..295 min)
        var rooms3=L(Answer(wire.Handle(Req("ApiAsBattleInfoReq",new()),ownerC)).Fields!,"Room");
        Check(rooms3.Count==3 && rooms3.Select(r=>N(L(r,"AsInfos")[0]["Idx"])).SequenceEqual([0L,1L,2L]) && rooms3.All(r=>N(L(r,"AsInfos")[0]["AllianceId"])==allianceC &&
              N(L(r,"AsInfos")[1]["AllianceId"])<0 && N(r["State"])==2) && rooms3.Select(Session).Distinct().Count()==3 && rooms3.All(r=>Session(r) is not null),
              "team3-three-rooms-each-against-the-bot-own-instances");
        var team3Character=LocalArkStore.Character(t3c[4]);
        // The fighter's own 3101 (Room[2].Dungeon) makes it an instance member (LocalArkBattlefield.DungeonFor), as in the client.
        var room3Own=L(Answer(wire.Handle(Req("ApiAsBattleInfoReq",new()),team3Character)).Fields!,"Room")[2];
        var land3=Answer(field2.Handle(Req("ApiLandDungeonMapReq",new(){["Session"]=Session(room3Own)}),AccountOf(connection,team3Character),team3Character));
        Check(land3.ApiName=="ApiLandDungeonMapAck","team3-team-III-fighter-enters-its-battlefield"+(land3.ApiName=="ApiLandDungeonMapAck"?"":" ("+land3.ApiName+" "+land3.Fields?.GetValueOrDefault("Code")+")"));
        Check(LocalArkWire.MenuEntry(settings)(1,16)!["Unlock"] is 3 && LocalArkWire.MenuEntry(settings)(1,15)!["Unlock"] is 2,"menu-entry-6-from-hall-16");
        Console.WriteLine("ARK_COMPONENT_CHECKS_PASSED="+_passed);
    }
}
