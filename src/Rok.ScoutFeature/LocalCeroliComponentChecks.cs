using System.Collections;
using System.Text.Json;
using System.Text.RegularExpressions;
using Npgsql;

// Real-database component checks for local-ceroli-v1/-v2 (docs/local-rules/ceroli.md) with characters 1 and 2 on an owned disposable
// rok_dgwt_* clone (scripts/Test-LocalCeroli.ps1). The exact client sequence: 3837, 3818, 3849, 1076 "tdteam", 3820, 3828,
// 3831 (-> 3832 Ready + plain 3804 Running), plain 3010, wrapped 3008/3801/1159/1004, pushed wrapped 3803 (Ready, Fight,
// Success with MemberRewards), plain 3014 (-> lobby). v2: two-member teams (invite/join 3835/3822, random match 3828 Random),
// in-run combat (1010/1007/3845), skills (3855/3856), drop rolls (3842/3843), legendary stage 31. Every answer carries all
// schema-required fields. No client, no socket.
public static class LocalCeroliComponentChecks
{
    private const string ProtectedParent="rok_dgwt_7ef75904134f4c14a5c74f689ded7ef3";
    private static int _passed;
    private static void Check(bool ok,string name)
    {
        if(!ok)throw new InvalidOperationException("CEROLI_CHECK_FAILED "+name);
        _passed++;Console.WriteLine("CEROLI_CHECK_OK "+name);
    }
    private sealed record Decoded(string Name,IReadOnlyDictionary<string,object?> Fields,string? Session=null);
    private static IReadOnlyDictionary<string,object?> D(IReadOnlyDictionary<string,object?> f,string k)=>(IReadOnlyDictionary<string,object?>)f[k]!;
    private static List<IReadOnlyDictionary<string,object?>> L(IReadOnlyDictionary<string,object?> f,string k)=>
        f.GetValueOrDefault(k) is IEnumerable e?e.Cast<object?>().OfType<IReadOnlyDictionary<string,object?>>().ToList():[];
    private static List<long> Ns(IReadOnlyDictionary<string,object?> f,string k)=>f.GetValueOrDefault(k) is IEnumerable e and not string?e.Cast<object?>().Select(N).ToList():[];
    private static long N(object? v)=>v switch{int i=>i,long l=>l,float x=>(long)x,_=>0};

    // Client mirror (1.1.12.20 Lua): TeamDungeonHandler.BuildTeamInfo/BuildMemberChoices/GetMemberState and
    // UIObjectTeamDungeonTeamManage.SetBtnShow/SetSelfMemberInfo, applied to the decoded reply exactly as the client indexes it.
    private const int MsNormal=1,MsMatch=2,MsWait=3,MsWaitReady=4,MsReady=5,MsReadyed=6,MsLeave=7;
    private static IReadOnlyDictionary<string,object?>? Mi(IReadOnlyDictionary<string,object?> team)=>team.GetValueOrDefault("MatchInfo") as IReadOnlyDictionary<string,object?>;
    private static Dictionary<long,bool> Choices(IReadOnlyDictionary<string,object?> mi)=>L(mi,"Choices").ToDictionary(c=>N(c["PlayerId"]),c=>c["Confirm"] is true);
    // GetMemberState: nil (no own row at all) for a present matchInfo whose state matches no branch (TdStop).
    private static int? ClientMemberState(IReadOnlyDictionary<string,object?> team,IReadOnlyDictionary<string,object?> member)
    {
        if(Mi(team) is not { } mi)return N(team.GetValueOrDefault("InviteTime"))>0?MsWait:MsNormal;
        var choices=Choices(mi);
        return N(mi["State"]) switch
        {
            LocalCeroliWire.MatchMatching=>MsMatch,
            LocalCeroliWire.MatchWaitReady or 4=>choices.TryGetValue(N(member["ID"]),out var ok)?(ok?MsReady:MsLeave):MsWaitReady,
            LocalCeroliWire.MatchReady=>MsReadyed,
            _=>null
        };
    }
    // SetBtnShow: visible buttons ("-gray" when grayed); Match/Invite only without matchInfo, ungrayed only for leader == me.
    private static string ClientButtons(IReadOnlyDictionary<string,object?> team,long me)
    {
        if(Mi(team) is not { } mi)return N(team["Leader"])!=0 && N(team["Leader"])==me?"Invite,Match":"Invite-gray,Match-gray";
        return N(mi["State"]) switch
        {
            LocalCeroliWire.MatchMatching=>"Leave,Waiting",
            LocalCeroliWire.MatchWaitReady=>Choices(mi).ContainsKey(me)?"NoBtnInfo":"Leave,Ready",
            4=>"Leave,Retry",
            _=>""
        };
    }
    // SetSelfMemberInfo -> SetSelfPlayerInfo: the own row (sorted first) with name "[abbr]name", power and avatar.
    private static bool ClientOwnRowFilled(IReadOnlyDictionary<string,object?> team,long me)
    {
        var own=L(team,"Members").FirstOrDefault(m=>N(m["ID"])==me);
        return own is not null && ClientMemberState(team,own) is >=MsNormal and <=MsLeave &&
               own["Name"] is string { Length:>0 } && own.GetValueOrDefault("AllianceAbbr") is string && N(own["Power"])>0 &&
               own.GetValueOrDefault("Avatar") is string { Length:>0 } && N(own.GetValueOrDefault("Index"))>0;
    }
    // 3832 handler: TdStop drops the team; else matchInfo is replaced, and an own Confirm=false choice under WaitReady drops it too.
    private static IReadOnlyDictionary<string,object?>? ClientApply3832(IReadOnlyDictionary<string,object?>? team,IReadOnlyDictionary<string,object?> info,long me)
    {
        if(team is null)return null; // HandleMatchInfoUpdate ignores 3832 without CurTeamInfo
        if(N(info["State"])==LocalCeroliWire.MatchStop)return null;
        if(Choices(info).TryGetValue(me,out var ok) && !ok)return null;
        return new Dictionary<string,object?>(team){["MatchInfo"]=info};
    }
    // 3827 handler (HandleTdTeamInfoUpdateNtf): Disband clears; Kick/Leave/TimeOut clear when the own id is in KickIds; else BuildTeamInfo(Info).
    private static IReadOnlyDictionary<string,object?>? ClientApply3827(IReadOnlyDictionary<string,object?> ntf,long me)
    {
        var type=N(ntf["Type"]);
        if(type==LocalCeroliWire.TeamDisband)return null;
        if(type is LocalCeroliWire.TeamKick or LocalCeroliWire.TeamLeave or LocalCeroliWire.TeamTimeOut && Ns(ntf,"KickIds").Contains(me))return null;
        return D(ntf,"Info");
    }

    public static void Run(string cloneReceipt,string schemaPath,string cataloguePath)
    {
        var connection=Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION")??throw new InvalidDataException("Explicit clone connection required");
        var cfg=new NpgsqlConnectionStringBuilder(connection);
        using(var receipt=JsonDocument.Parse(File.ReadAllBytes(cloneReceipt)))
        {
            var r=receipt.RootElement;
            if(r.GetProperty("purpose").GetString()!="native-feature" || cfg.Database!=r.GetProperty("database").GetString() ||
               cfg.Database==ProtectedParent || cfg.Host!="127.0.0.1" || !Regex.IsMatch(cfg.Database??"","^rok_dgwt_[a-f0-9]{32}$"))
                throw new InvalidDataException("Matching owned disposable clone required");
        }
        // A. Switches, rules, event entry.
        using(var none=JsonDocument.Parse("{\"clientBuild\":\"1.1.12.20\"}"))Check(LocalCeroliSettings.Parse(none.RootElement) is null,"without-section-nothing-enabled");
        using(var off=JsonDocument.Parse("{\"ceroli\":{\"enabled\":false}}"))Check(LocalCeroliSettings.Parse(off.RootElement) is null,"disabled-section-nothing-enabled");
        var shipped=LocalCeroliSettings.Load(Environment.GetEnvironmentVariable("ROK_LOCAL_GAME_RULES"))??throw new InvalidDataException("ceroli must be enabled in the checked config");
        Check(shipped.Revision=="local-ceroli-v2" && shipped.Stages.SequenceEqual([1,2,3,4,5,31]) && shipped.Bosses.Length==3 && shipped.Combat is {DpsSkills.Length:3} &&
              shipped.Legend is {Stage:31,HeroModeSkills.Length:>0} && shipped.Team.RandomWaitSeconds>0 && shipped.Team.ReadySeconds>0,"shipped-settings-v2");
        using(var v1=JsonDocument.Parse("""{"ceroli":{"enabled":true,"revision":"local-ceroli-v1","stages":[1],"resultDelaySeconds":20,"destroySeconds":15,"geometry":{"widthTiles":40,"heightTiles":40,"bornX":1800,"bornY":1800,"bosses":[[3000,3000],[4200,4200],[5400,5400]]}}}"""))
            Check(LocalCeroliSettings.Parse(v1.RootElement) is {Combat:null,Legend:null,Team.RandomWaitSeconds:0,Team.ReadySeconds:0},"v1-config-keeps-v1-behaviour");
        var reader=NewCharacterRules.CatalogueReader(cataloguePath);
        // Fast clocks for the checks only: v1-like run (result after 3 s, solo match at once), combat run, legend run.
        var settings=shipped with{ResultDelaySeconds=3,DestroySeconds=5,Team=new(0,0)};
        var rules=LocalCeroliRules.FromTables(reader,settings);
        var s1=rules.Stages[1];
        Check(s1.Map=="Dungeon_1" && s1.Difficulty==1 && s1.LevelLimit==16 && s1.PowerLimit==1_000_000 && s1.MemberCnt==5 && s1.RefreshCount==2 &&
              s1.Bosses.Select(b=>b.HeroId).SequenceEqual([12441,12451,12461]) && s1.Bosses[0].BarbarianId==70046 && !s1.HeroMode,"stage-1-original-row");
        var s31=rules.Stages[31];
        Check(s31.Difficulty==6 && s31.HeroMode && s31.LevelLimit==25 && s31.PowerLimit==40_000_000 && s31.Bosses.Select(b=>b.HeroId).SequenceEqual([12446,12456,12466]),
              "stage-31-legend-row-hero-mode");
        Check(rules.Stages.Values.All(s=>s.Bosses.Length==3 && s.Bosses.All(b=>b.Reward.Length>0)),"boss-rewards-from-dungeon-bar");
        Check(rules.Skills.Count>=20 && rules.Skills[8] is {Type:21,PlayerTarget:2,TargetType:2,NeedEnergy:4,Cd:20} && rules.RollLoot.Length>0 && rules.EnergyUnit==20 && rules.EnergyMax==200,
              "dungeon-skills-and-roll-loot-from-tables");
        var eventsPath=Path.Combine(Path.GetDirectoryName(Environment.GetEnvironmentVariable("ROK_LOCAL_GAME_RULES")!)!,"local-events.json");
        if(File.Exists(eventsPath))
        {
            using var ev=JsonDocument.Parse(File.ReadAllBytes(eventsPath));
            var entry=ev.RootElement.GetProperty("events").EnumerateArray().FirstOrDefault(e=>e.GetProperty("uiType").GetString()=="TeamDungeon");
            Check(entry.ValueKind==JsonValueKind.Object && entry.GetProperty("template").GetString()=="display" &&
                  entry.GetProperty("const").GetProperty("HQLevel").GetInt32()<=LocalEventWire.ClientEventUnlockCityLevel,"event-entry-uitype-teamdungeon");
        }
        var heroMode=LocalCeroliWire.HeroModeSkills(shipped.Legend!);
        Check(heroMode.Length==shipped.Legend!.HeroModeSkills.Length && heroMode.Cast<IReadOnlyDictionary<string,object?>>().All(h=>N(h["SkillId"])>0 && N(h["Level"])>0),
              "event-hero-mode-skill-list-for-legend");

        // B. Store and wire on the clone.
        using var data=NpgsqlDataSource.Create(connection);
        object? Sql(string sql,params object?[] values){using var db=data.OpenConnection();using var c=new NpgsqlCommand(sql,db);foreach(var v in values)c.Parameters.AddWithValue(v??DBNull.Value);return c.ExecuteScalar();}
        using var store=new LocalCeroliStore(connection,rules);
        store.Initialize();store.Initialize();
        Check(Convert.ToInt64(Sql("SELECT count(*) FROM pg_tables WHERE tablename='local_ceroli_v1_progress'"))==1,"schema-idempotent");
        Sql("DELETE FROM local_ceroli_v1_progress WHERE character_id IN (1,2)");
        var protocol=new VersionedProtocolAdapter(schemaPath);
        using var mail=new LocalMailStore(connection,LocalMailRules.Current??throw new InvalidDataException("mail section required"),
            LocalMailCatalogue.Load(cataloguePath),protocol.Encode,null);
        (string,string,long) Player(long c)=>c==2?("Partner","PRT",12_000_000L):("Tester","TST",44_000_000L);
        store.Mail=mail;store.Player=Player;
        var dungeon=new NativeDungeonTransport(protocol,schemaPath);
        var transport=new LocalInstanceTransport(protocol,dungeon);
        var registry=new LocalInstanceRegistry();
        var teams=new LocalCeroliTeams();
        var logs=new List<string>();
        void Log(string s){lock(logs)logs.Add(s);}
        var wire=new LocalCeroliWire(protocol,store,transport,registry,teams){Heroes=()=>[new Dictionary<string,object?>{["HeroId"]=10,["Level"]=20}]};
        var required=new LocalAllianceComponentChecks.RequiredFields(schemaPath);
        var pushed=new List<(long Player,byte[] Bytes)>();
        LocalInstanceMaps.Push=(player,bytes)=>{lock(pushed)pushed.Add((player,bytes));return Task.FromResult(player is 1_000_001 or 1_000_002?1:0);};
        VersionedProtocolAdapter.GatewayFrame Req(string api,Dictionary<string,object?> fields)
        {
            if(!protocol.TryDecodeFrame(protocol.Frame(api,fields),out var frame,out _) || frame is null)throw new InvalidDataException("Request did not round-trip");
            return frame with{Fields=frame.Fields??new Dictionary<string,object?>()};
        }
        List<Decoded> Decode(byte[] bytes,string context)
        {
            var list=new List<Decoded>();
            for(var offset=0;offset<bytes.Length;)
            {
                if(!protocol.TryDecodeFrame(bytes.AsSpan(offset),out var frame,out var used) || frame is null || used<=0)throw new InvalidDataException("Undecodable frame "+context);
                if(frame.ApiId==3006)
                {
                    var n=dungeon.DecodeNotification(frame);
                    required.Verify(protocol,n.Inner);
                    list.Add(new(n.Inner.ApiName??"",n.Inner.Fields??new Dictionary<string,object?>(),n.Session));
                }
                else{required.Verify(protocol,frame);list.Add(new(frame.ApiName??"",frame.Fields??new Dictionary<string,object?>()));}
                offset+=used;
            }
            return list;
        }
        List<Decoded> CallOn(LocalCeroliWire w,long character,string api,Dictionary<string,object?> fields)
        {
            var f=Req(api,fields);
            Check(w.Claims(f),"claims-"+api);
            return Decode(w.Handle(f,character,character,Log),api);
        }
        List<Decoded> NestedOn(LocalCeroliWire w,long character,string session,string api,Dictionary<string,object?> fields)
        {
            var framed=protocol.Frame(api,fields);
            if(!NativeGatewayFraming.TryReadHeader(framed,out var header,out var body))throw new InvalidDataException("Frame header");
            var outer=Req("ApiDungeonMapReq",new(){["Session"]=session,["Data"]=framed.AsSpan(header,body).ToArray()});
            Check(w.Claims(outer),"claims-wrapped-"+api);
            var reply=Decode(w.Handle(outer,character,character,Log),api);
            Check(reply.All(d=>d.Session==session),"wrapped-reply-"+api);
            return reply;
        }
        List<Decoded> Call(string api,Dictionary<string,object?> fields)=>CallOn(wire,1,api,fields);
        // Optional evidence: ROK_CEROLI_DUMP=<dir> writes the decoded entry replies (3009 batch) per scenario as JSON.
        void Dump(string name,List<Decoded> frames)
        {
            if(Environment.GetEnvironmentVariable("ROK_CEROLI_DUMP") is not { Length:>0 } dir)return;
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir,name+".json"),JsonSerializer.Serialize(frames.Select(d=>new{d.Name,d.Session,d.Fields}),new JsonSerializerOptions{WriteIndented=true}));
        }
        List<Decoded> Nested(string session,string api,Dictionary<string,object?> fields)=>NestedOn(wire,1,session,api,fields);
        // Pushes to one player since the given mark (the wire pushes asynchronously).
        int Mark(){lock(pushed)return pushed.Count;}
        List<Decoded> PushesTo(long player,int mark,Func<List<Decoded>,bool>? until=null)
        {
            for(var i=0;;i++)
            {
                List<Decoded> got;
                lock(pushed)got=pushed.Skip(mark).Where(p=>p.Player==1_000_000+player).SelectMany(p=>Decode(p.Bytes,"push")).ToList();
                if(until is null && i>=3 || until is not null && until(got) || i>=100)return got;
                Thread.Sleep(100);
            }
        }
        Dictionary<string,object?> Pos(double x,double y)=>new(){["X"]=(float)x,["Y"]=(float)y};

        // C. Lobby (TeamDungeonMainPage).
        var info=Call("ApiTdGetInfoReq",new()).Single();
        var stages=L(info.Fields,"Stages");
        var nowS=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        Check(info.Name=="ApiTdGetInfoAck" && N(info.Fields["Code"])==1 && info.Fields["Open"] is true && info.Fields["UseEvent"] is true && stages.Count==6 &&
              stages.Any(s=>N(s["CfgId"])==31) &&
              stages.All(s=>N(s["State"])==2 && s["Open"] is true && Ns(s,"BossRewardCnt").Count==3 && N(s["RefreshTime"])>nowS && N(s["RefreshTime"])<nowS+200_000),
              "3844-stages-unlocked-open-3-bosses-refresh-seconds-incl-31");
        // Client test inst200-012: tapping a boss runs TeamDungeonHandler.GetBuffListTheme, which reads stageInfos[cfg].skills[1..3]
        // (from 3844 Stages[].Skills) without a nil check -> exactly 3 theme skills per stage, each a skill_Skill row (checked in FromTables).
        Check(stages.All(s=>L(s,"Skills") is var ts && ts.Count==3 && ts.Select(k=>(N(k["SkillId"]),N(k["Level"])))
                  .SequenceEqual(settings.ThemeSkills.Select(x=>((long)x.SkillId,(long)x.Level))) && ts.All(k=>N(k["SkillId"]) is 55701 or 55801 or 55901)),
              "3844-stage-theme-skills-3-for-boss-buff-popup");
        var team0=Call("ApiTdTeamGetInfoReq",new()).Single();
        Check(team0.Name=="ApiTdTeamGetInfoAck" && N(team0.Fields["Code"])==1 && !team0.Fields.ContainsKey("Info"),"3819-no-team");
        var skills=Call("ApiTdSkillsReq",new());
        Check(skills.Count==2 && skills[0].Name=="ApiCommAck" && N(skills[0].Fields["Code"])==1 && skills[1].Name=="ApiTdSkillsNtf","3849-commack-and-3850");
        var avail=L(skills[1].Fields,"AvailableSkills");
        Check(avail.Count==1 && N(avail[0]["ChapterId"])==1 && L(avail[0],"Skills").Count==rules.Skills.Count &&
              L(skills[1].Fields,"EquipSkills").Single() is var eq && L(eq,"JobSkills").Single(j=>N(j["Job"])==2) is var dpsJs && Ns(dpsJs,"SkillIds").SequenceEqual([8L,13L,22L]) &&
              L(skills[1].Fields,"Jobs").Single() is var job && N(job["Job"])==LocalCeroliWire.JobDps,"3850-available-equipped-dps-skills-and-job");
        var setSkills=Call("ApiTdUpdateSkillReq",new(){["ChapterId"]=1,["Job"]=2,["JobSkills"]=new List<object?>{new Dictionary<string,object?>{["Job"]=2,["SkillIds"]=new List<object?>{8,11,22}}}}).Single();
        Check(setSkills.Name=="ApiTdUpdateSkillAck" && N(D(setSkills.Fields,"Job")["Job"])==2 &&
              Ns(L(D(setSkills.Fields,"Skills"),"JobSkills").Single(j=>N(j["Job"])==2),"SkillIds").SequenceEqual([8L,11L,22L]),"3853-equip-dps-skills");
        var badSkills=Call("ApiTdUpdateSkillReq",new(){["ChapterId"]=1,["Job"]=2,["JobSkills"]=new List<object?>{new Dictionary<string,object?>{["Job"]=2,["SkillIds"]=new List<object?>{8,9}}}}).Single();
        Check(badSkills.Name=="ApiCommAck" && N(badSkills.Fields["Code"])==LocalInstanceMaps.BadParam,"3853-two-main-skills-refused");
        Call("ApiTdUpdateSkillReq",new(){["ChapterId"]=1,["Job"]=2,["JobSkills"]=new List<object?>{new Dictionary<string,object?>{["Job"]=2,["SkillIds"]=new List<object?>{8,13,22}}}});
        var fluid=Call("ApiFluidReq",new(){["Key"]="tdteam"}).Single();
        Check(fluid.Name=="ApiFluidAck" && N(fluid.Fields["Max"])>0,"1076-tdteam-fluid");
        Check(!wire.Claims(Req("ApiFluidReq",new(){["Key"]="5v5"})),"other-fluid-keys-not-claimed");
        var created=Call("ApiTdTeamCreateReq",new(){["TargetId"]=1,["MemberCnt"]=5}).Single();
        var team=D(created.Fields,"Info");
        Check(created.Name=="ApiTdTeamCreateAck" && N(team["TargetId"])==1 && Ns(team,"OriTargetIds").SequenceEqual([1L]) && N(team["Leader"])==1_000_001 &&
              N(team["MaxMemberCnt"])==5 && L(team,"Members").Single() is var m && N(m["ID"])==1_000_001 && Ns(m,"SkillIds").SequenceEqual([8L,13L,22L]),"3821-solo-team");
        const long me=1_000_001,partner=1_000_002;
        Check(Mi(team) is null && ClientButtons(team,me)=="Invite,Match" && ClientOwnRowFilled(team,me) &&
              ClientMemberState(team,L(team,"Members")[0])==MsNormal,"client-3821-no-matchinfo-match-button-own-row");
        var team1=D(Call("ApiTdTeamGetInfoReq",new()).Single().Fields,"Info");
        Check(Mi(team1) is null && ClientButtons(team1,me)=="Invite,Match" && ClientOwnRowFilled(team1,me),"client-3819-reopen-same-page");
        var match=Call("ApiTdMatchStartReq",new(){["TargetId"]=1,["Random"]=false,["MemberCnt"]=5});
        Check(match.Count==2 && match[0].Name=="ApiTdMatchStartAck" && match[1].Name=="ApiTdMatchInfoUpdateNtf" &&
              N(D(match[1].Fields,"Info")["State"])==LocalCeroliWire.MatchWaitReady,"3829-and-3832-wait-ready");
        var waiting=ClientApply3832(D(match[0].Fields,"Team"),D(match[1].Fields,"Info"),me);
        Check(waiting is not null && ClientButtons(waiting,me)=="Leave,Ready" && ClientOwnRowFilled(waiting,me) &&
              ClientMemberState(waiting,L(waiting,"Members")[0])==MsWaitReady && ClientButtons(D(match[0].Fields,"Team"),me)=="Leave,Ready",
              "client-3829-3832-ready-button-team-kept");
        var ready=Call("ApiTdMatchChoiceReq",new(){["Confirm"]=true});
        Check(ready.Count==3 && ready[0].Name=="ApiCommAck" && N(ready[0].Fields["Code"])==1 && ready[1].Name=="ApiTdMatchInfoUpdateNtf" &&
              N(D(ready[1].Fields,"Info")["State"])==LocalCeroliWire.MatchReady && ready[2].Name=="ApiTdUpdateNtf" && ready[2].Session is null,
              "3831-ready-before-plain-3804");
        var readied=ClientApply3832(waiting!,D(ready[1].Fields,"Info"),me);
        Check(readied is not null && ClientMemberState(readied,L(readied,"Members")[0])==MsReadyed && ClientButtons(readied,me)=="",
              "client-3832-ready-team-kept-for-3804");
        var dun=D(ready[2].Fields,"Dungeon");
        var session=(string)dun["Session"]!;
        Check(N(ready[2].Fields["Code"])==1 && N(dun["State"])==LocalInstanceMaps.StateRunning && N(dun["Type"])==LocalInstanceMaps.TypeTeamDungeon &&
              N(dun["EndTime"])>DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),"3804-dungeon-running-teamdungeon");

        // D. Enter (TeamDungeonMgr.EnterDungeonMap).
        var mark=Mark();
        var land=Call("ApiLandDungeonMapReq",new(){["Session"]=session}).Single();
        Check(land.Name=="ApiLandDungeonMapAck" && land.Session is null && N(land.Fields["EndTime"])>N(land.Fields["StartTime"]),"3010-plain-land-ack");
        var enter=Nested(session,"ApiEnterDungeonMapReq",new());Dump("stage1-solo-enter",enter);
        var map=D(enter[0].Fields,"WorldMap");
        var bossSquares=L(map,"Squares").Where(sq=>N(sq["PlayerId"])==-2).ToList();
        var ownSquare=L(map,"Squares").SingleOrDefault(sq=>N(sq["PlayerId"])==me);
        Check(enter[0].Name=="ApiEnterDungeonMapAck" && map.ContainsKey("Castle") && N(D(D(map,"Castle"),"Char")["Id"])>0 && !enter[0].Fields.ContainsKey("HeroMode") &&
              bossSquares.Count==3 && bossSquares.All(sq=>N(D(sq,"NpcInfo")["NpcType"])>=70000),"3009-castle-and-3-boss-squares");
        // Client test cer-004: MapUIDungeonHUD.RefreshRightBarsVisible shows LC_RAID_BATTLE_NOTICE2 ("troops defeated ... resend
        // from an activated camp") while TeamDungeonHandler.GetMyTroops (session AllTroops from 1005) is empty.
        long OwnTroop(Decoded d)=>d.Name=="ApiPlayerTroopIndexNtf" && L(d.Fields,"List").FirstOrDefault() is { } i && N(i["Action"])==1 &&
            L(D(i,"Troop"),"Units").Any(u=>N(u["Count"])>0)?N(i["TroopId"]):0;
        Check(ownSquare is not null && N(D(ownSquare,"Char")["Type"])==1 && L(L(ownSquare,"Troops").Single(),"Heros").Single() is var oh && N(oh["HeroId"])==10 &&
              enter.Count==4 && OwnTroop(enter[1])==N(D(ownSquare,"Char")["Id"]),"3009-own-troop-square-and-1005-index-with-commander");
        var ownTroopId=OwnTroop(enter[1]);
        Check(enter[2].Name=="ApiTdBattleUpdateNtf" && N(enter[2].Fields["State"])==LocalCeroliWire.BattleReady &&
              L(enter[2].Fields,"Members").Single() is var bm && N(bm["ID"])==me && N(bm["CharId"])==ownTroopId && N(bm["TroopId"])==ownTroopId,
              "3803-ready-with-member-troop-char-for-skills");
        Check(enter[3].Name=="ApiTdBattleSkillsNtf" && L(enter[3].Fields,"Skills").Select(k=>N(k["SkillId"])).SequenceEqual([8L,13L,22L]) &&
              L(enter[3].Fields,"Skills").Select(k=>N(k["Slot"])).SequenceEqual([1L,2L,3L]) && N(enter[3].Fields["Energy"])==160 && N(enter[3].Fields["Job"])==2,
              "3855-battle-skills-slots-energy-job");
        // Map positions on the wire stay in the dungeon's own 0..7200 range (rowOffsetY 0): the client adds kingdom row 3 itself
        // (client tests inst200-008/-009: with +21600 the camera clamped at the range top).
        static double Y(IReadOnlyDictionary<string,object?> pos)=>pos["Y"] is float y?y:double.NaN;
        Check(settings.RowOffsetY==0 && bossSquares.All(sq=>Y(D(D(sq,"Char"),"Pos")) is >0 and <7200) &&
              Y(D(D(ownSquare!,"Char"),"Pos"))==settings.BornY+LocalCeroliWire.TroopOffset && Y(D(D(D(map,"Castle"),"Char"),"Pos"))==settings.BornY &&
              Y(D(enter[0].Fields,"InitPos"))==settings.BornY && Y(D(L(enter[1].Fields,"List")[0],"Pos"))==settings.BornY+LocalCeroliWire.TroopOffset &&
              bossSquares.All(sq=>Math.Abs(Y(D(D(sq,"Char"),"Pos"))-settings.BornY)<=60),
              "map-positions-in-dungeon-range");
        // Client test inst200-011: the boss commander must be a HeroID with its Star (pve_troops_EnemyTroops Hero1ID -> hero_Hero),
        // not the hero_Hero row id (null hero in GuardianFormationMap.SetHeroUnit, client exit).
        Check(bossSquares.All(sq=>L(D(sq,"Captain"),"Heros").Single() is var bh && N(bh["HeroId"]) is >0 and <10_000 && N(bh["Star"])>=1 &&
              L(L(sq,"Troops").Single(),"Heros").Single() is var th && N(th["HeroId"])==N(bh["HeroId"]) && L(L(sq,"Troops").Single(),"Units").Count>0),
              "boss-square-commander-is-hero-id-with-star");
        var midRun=Call("ApiTdGetInfoReq",new()).Single();
        Check(midRun.Fields.ContainsKey("Dungeon") && (string)D(midRun.Fields,"Dungeon")["Session"]! ==session,"3844-mid-run-reports-running-dungeon");
        var prepAll=Nested(session,"ApiTdGetPrepareInfoReq",new());
        Check(prepAll.Count==2 && prepAll[0].Name=="ApiTdGetPrepareInfoAck" && N(prepAll[0].Fields["Width"])>0 && N(prepAll[0].Fields["Height"])>0 && OwnTroop(prepAll[1])>0,
              "3802-width-height-and-troop-index");
        var list1159=Nested(session,"ApiWorldStrongholdListReq",new());
        Check(list1159.Count==2 && list1159[0].Name=="ApiWorldStrongholdListAck" && OwnTroop(list1159[1])>0,"1159-empty-list-and-troop-index");
        var view=Nested(session,"ApiUpdateViewReq",new(){["Pos"]=new Dictionary<string,object?>{["X"]=1800f,["Y"]=1800f},["Level"]=1});
        Check(view.Count==2 && view[0].Name=="ApiWorldMapNtf" && L(view[0].Fields,"Castles").Count==1 && L(view[0].Fields,"Squares").Count==4 &&
              L(view[0].Fields,"Squares").Count(sq=>N(sq["PlayerId"])==-2)==3 && view[1].Name=="ApiCommAck" && N(view[1].Fields["Code"])==1,
              "1004-world-map-ntf-with-castle-bosses-troop-then-commack");
        var again=Nested(session,"ApiEnterDungeonMapReq",new());
        Check(again.Count==3 && again.All(d=>d.Name!="ApiTdBattleUpdateNtf"),"repeated-enter-no-second-battle-start");
        var brief=Nested(session,"ApiDungeonMapBriefReq",new(){["Session"]=session}).Single();
        Check(brief.Name=="ApiCommAck" && N(brief.Fields["Code"])==1 && logs.Any(l=>l.StartsWith("Ceroli unhandled: API 3204",StringComparison.Ordinal)),"unhandled-inner-api-acked-and-logged");

        // E. Result push (time limit, timeoutResult success).
        for(var i=0;i<80 && registry.Get(session)!.State==LocalInstanceMaps.StateRunning;i++)Thread.Sleep(100);
        var pushes=PushesTo(1,mark,p=>p.Any(x=>x.Name=="ApiTdBattleUpdateNtf" && N(x.Fields["State"])==LocalCeroliWire.BattleSuccess));
        var battle=pushes.Where(p=>p.Name=="ApiTdBattleUpdateNtf").ToList();
        Check(battle.All(p=>p.Session==session) && battle.Any(p=>N(p.Fields["State"])==LocalCeroliWire.BattleFight),"pushes-wrapped-with-fight");
        var win=battle.Last();
        Check(N(win.Fields["State"])==LocalCeroliWire.BattleSuccess && L(win.Fields,"Bosses").Count==3 &&
              L(win.Fields,"Bosses").All(b=>N(b["State"])==LocalCeroliWire.BossKilled) && L(win.Fields,"MemberRewards").Single() is var mr &&
              N(mr["PlayerId"])==me && L(mr,"Loots").Count>0 && N(win.Fields["DestroyTime"])>=nowS &&
              win.Fields.GetValueOrDefault("OpenPlayer") is "Tester","3803-success-with-member-rewards-and-open-player");
        var winIndex=pushes.FindLastIndex(p=>p.Name=="ApiTdBattleUpdateNtf");
        Check(winIndex>0 && OwnTroop(pushes[winIndex-1])>0 && pushes[winIndex-1].Session==session,"success-push-keeps-own-troop-no-defeat-tip");
        Check(Convert.ToInt64(Sql("SELECT count(*) FROM local_mails WHERE character_id=1 AND dedupe_key=$1 AND mail_type='TdKillNpc'","ceroli:"+session))==1 &&
              Convert.ToInt64(Sql("SELECT count(*) FROM local_mail_attachments a JOIN local_mails m ON m.id=a.mail_id WHERE m.dedupe_key=$1","ceroli:"+session))==1,
              "reward-mail-with-attachment");

        // F. Exit and lobby state.
        var exit=Call("ApiExitDungeonMapReq",new(){["Session"]=session});
        Check(exit.Count==3 && exit[0].Name=="ApiCommAck" && N(exit[0].Fields["Code"])==1 && N(D(exit[1].Fields,"Info")["State"])==LocalCeroliWire.MatchStop &&
              exit[2].Name=="ApiTdUpdateNtf" && !exit[2].Fields.ContainsKey("Dungeon") &&
              L(exit[2].Fields,"Stages").Single(s=>N(s["CfgId"])==1) is var st && N(st["State"])==3 && Ns(st,"BossRewardCnt").All(c=>c==1),"3014-back-to-lobby-stage-finished");
        Check(registry.Get(session) is null && !wire.Claims(Req("ApiLandDungeonMapReq",new(){["Session"]=session})) && teams.Of(1) is null,"instance-and-team-removed");

        // G. Reward limit per period (RefreshCount 2): the third won run of stage 1 books nothing.
        Check(store.RecordWin(1,1) && !store.RecordWin(1,1),"rewards-limited-to-refresh-count");
        Check(store.States(1).Single(s=>s.CfgId==1).Rewarded==2,"rewarded-count-in-period");
        var unknown=Call("ApiTdTeamCreateReq",new(){["TargetId"]=9,["MemberCnt"]=5}).Single();
        Check(unknown.Name=="ApiCommAck" && N(unknown.Fields["Code"])==LocalInstanceMaps.BadParam,"unknown-stage-refused");

        // H. Two members: invite (3835), join by team id (3822, chat card), match, both ready, one shared map, results for both.
        var wire2=new LocalCeroliWire(protocol,store,transport,registry,teams){Heroes=()=>[new Dictionary<string,object?>{["HeroId"]=21,["Level"]=10}]};
        var tA=D(CallOn(wire,1,"ApiTdTeamCreateReq",new(){["TargetId"]=2,["MemberCnt"]=5}).Single().Fields,"Info");
        var invite=CallOn(wire,1,"ApiTdTeamInviteReq",new()).Single();
        Check(invite.Name=="ApiTdTeamInviteAck" && N(D(invite.Fields,"Info")["InviteTime"])>0 && N(D(invite.Fields,"Info")["ID"])==N(tA["ID"]),"3836-invite-time-set");
        mark=Mark();
        var join=CallOn(wire2,2,"ApiTdTeamJoinReq",new(){["TeamId"]=N(tA["ID"])});
        Check(join.Count==2 && join[0].Name=="ApiTdTeamInfoUpdateNtf" && N(join[0].Fields["Type"])==LocalCeroliWire.TeamJoin && join[1].Name=="ApiCommAck" &&
              N(join[1].Fields["Code"])==1 && L(D(join[0].Fields,"Info"),"Members").Select(x=>N(x["ID"])).SequenceEqual([me,partner]),"3822-join-team-info-before-commack");
        var bTeam=ClientApply3827(join[0].Fields,partner)!;
        Check(ClientButtons(bTeam,partner)=="Invite-gray,Match-gray" && ClientOwnRowFilled(bTeam,partner),"client-joiner-own-row-no-match-button");
        var aJoin=PushesTo(1,mark,p=>p.Any(x=>x.Name=="ApiTdTeamInfoUpdateNtf")).Single(x=>x.Name=="ApiTdTeamInfoUpdateNtf");
        var aTeam=ClientApply3827(aJoin.Fields,me)!;
        Check(L(aTeam,"Members").Count==2 && ClientButtons(aTeam,me)=="Invite,Match","3827-pushed-to-leader-two-members");
        Check(CallOn(wire2,2,"ApiTdMatchStartReq",new(){["TargetId"]=2,["Random"]=false,["MemberCnt"]=5}).Single() is {Name:"ApiCommAck"} nl && N(nl.Fields["Code"])==LocalInstanceMaps.Forbid,
              "3828-only-the-leader-matches");
        var full=CallOn(wire2,2,"ApiTdTeamJoinReq",new(){["TeamId"]=999L}).Single();
        Check(full.Name=="ApiCommAck" && N(full.Fields["Code"])==LocalInstanceMaps.BadParam,"3822-unknown-team-refused");
        mark=Mark();
        var match2=CallOn(wire,1,"ApiTdMatchStartReq",new(){["TargetId"]=2,["Random"]=false,["MemberCnt"]=5});
        Check(match2.Count==2 && N(D(match2[1].Fields,"Info")["State"])==LocalCeroliWire.MatchWaitReady,"two-member-team-wait-ready-at-once");
        var bWait=PushesTo(2,mark,p=>p.Any(x=>x.Name=="ApiTdMatchInfoUpdateNtf")).Single(x=>x.Name=="ApiTdMatchInfoUpdateNtf");
        bTeam=ClientApply3832(bTeam,D(bWait.Fields,"Info"),partner)!;
        Check(bTeam is not null && ClientButtons(bTeam,partner)=="Leave,Ready","client-partner-ready-button");
        var aReady=CallOn(wire,1,"ApiTdMatchChoiceReq",new(){["Confirm"]=true});
        Check(aReady.Count==2 && aReady[1].Name=="ApiTdMatchInfoUpdateNtf" && N(D(aReady[1].Fields,"Info")["State"])==LocalCeroliWire.MatchWaitReady &&
              Choices(D(aReady[1].Fields,"Info")).Keys.SequenceEqual([me]),"first-ready-keeps-wait-ready-with-own-choice");
        mark=Mark();
        var bReady=CallOn(wire2,2,"ApiTdMatchChoiceReq",new(){["Confirm"]=true});
        Check(bReady.Count==3 && N(D(bReady[1].Fields,"Info")["State"])==LocalCeroliWire.MatchReady && bReady[2].Name=="ApiTdUpdateNtf","last-ready-starts-run");
        var session2=(string)D(bReady[2].Fields,"Dungeon")["Session"]!;
        var aStart=PushesTo(1,mark,p=>p.Any(x=>x.Name=="ApiTdUpdateNtf"));
        Check(aStart.Select(x=>x.Name).SequenceEqual(["ApiTdMatchInfoUpdateNtf","ApiTdUpdateNtf"]) && (string)D(aStart[1].Fields,"Dungeon")["Session"]! ==session2 &&
              N(D(aStart[0].Fields,"Info")["State"])==LocalCeroliWire.MatchReady,"leader-gets-ready-then-3804-same-session");
        Check(registry.Get(session2)!.Members.SetEquals([1L,2L]),"one-instance-two-members");
        CallOn(wire,1,"ApiLandDungeonMapReq",new(){["Session"]=session2});
        CallOn(wire2,2,"ApiLandDungeonMapReq",new(){["Session"]=session2});
        var preEnter=Mark();
        var e1=NestedOn(wire,1,session2,"ApiEnterDungeonMapReq",new());
        Check(PushesTo(2,preEnter).All(x=>x.Session is null),"no-map-push-to-a-member-before-its-own-3009");Dump("stage2-duo-enter-A",e1);
        mark=Mark();
        var e2=NestedOn(wire2,2,session2,"ApiEnterDungeonMapReq",new());
        var map2=D(e2[0].Fields,"WorldMap");Dump("stage2-duo-enter-B",e2);
        Check(N(D(D(map2,"Castle"),"Char")["Id"])!=N(D(D(D(e1[0].Fields,"WorldMap"),"Castle"),"Char")["Id"]) &&
              L(map2,"Squares").Any(sq=>N(sq["PlayerId"])==me && N(D(sq,"Char")["Type"])==1) &&
              L(L(L(map2,"Squares").Single(sq=>N(sq["PlayerId"])==partner),"Troops").Single(),"Heros").Single() is var ph && N(ph["HeroId"])==21,
              "partner-map-own-castle-leader-troop-own-commander");
        // Client test inst200-001: B crashed in WorldMapHandler.lua:5662 (proto 200 indexes content.HP of a city's guard tower) on a
        // MapSquare of char type 3 for A's city. Cities of other members come as ApiCastleUpdateNtf (MapCastle with GuardTower).
        static bool CityIn(Decoded d,long player)=>d.Name=="ApiCastleUpdateNtf" && N(D(d.Fields,"Castle")["PlayerId"])==player && D(d.Fields,"Castle").GetValueOrDefault("GuardTower") is IReadOnlyDictionary<string,object?> gt &&
            gt.ContainsKey("HP") && N(D(D(d.Fields,"Castle"),"Char")["Type"])==3;
        Check(new[]{e1,e2}.All(e=>L(D(e[0].Fields,"WorldMap"),"Squares").All(sq=>N(D(sq,"Char")["Type"])!=3 && L(sq,"Troops").Count>0)),"3009-no-city-squares-every-square-with-troops");
        Check(e1.Select(x=>x.Name).SequenceEqual(["ApiEnterDungeonMapAck","ApiPlayerTroopIndexNtf","ApiTdBattleUpdateNtf","ApiTdBattleSkillsNtf"]) &&
              e2.Select(x=>x.Name).SequenceEqual(["ApiEnterDungeonMapAck","ApiPlayerTroopIndexNtf","ApiTdBattleUpdateNtf","ApiTdBattleSkillsNtf","ApiCastleUpdateNtf"]) &&
              CityIn(e2[4],me) && D(e1[0].Fields,"WorldMap").ContainsKey("Castle") && D(map2,"Castle").ContainsKey("GuardTower") &&
              L(e1[1].Fields,"List").Single() is var i1 && L(e2[1].Fields,"List").Single() is var i2 && N(i1["TroopId"])!=N(i2["TroopId"]) &&
              N(D(i2,"Troop")["PlayerId"])==partner && L(e2[3].Fields,"Skills").Count==L(e1[3].Fields,"Skills").Count,
              "second-member-entry-like-first-plus-leader-city-1024");
        Check(logs.Count(l=>l.StartsWith("Ceroli troop on the map: character ",StringComparison.Ordinal) && l.Contains("/2)"))==2,"troop-on-the-map-log-per-member");
        var e2Battle=e2.Single(x=>x.Name=="ApiTdBattleUpdateNtf");
        Check(L(e2Battle.Fields,"Members").Select(x=>N(x["ID"])).SequenceEqual([me,partner]) && L(e2Battle.Fields,"Members").All(x=>x["Entered"] is true),"3803-two-members-entered");
        var aSees=PushesTo(1,mark,p=>p.Any(x=>x.Name=="ApiCastleUpdateNtf") && p.Any(x=>x.Name=="ApiSquareUpdateNtf"));
        Check(aSees.Any(x=>x.Name=="ApiSquareUpdateNtf" && N(D(x.Fields,"Square")["PlayerId"])==partner) && aSees.Any(x=>CityIn(x,partner)) &&
              aSees.All(x=>x.Name!="ApiSquareUpdateNtf" || N(D(D(x.Fields,"Square"),"Char")["Type"])!=3) && aSees.All(x=>x.Session==session2),"leader-sees-partner-troop-and-city-push");
        for(var i=0;i<80 && registry.Get(session2)!.State==LocalInstanceMaps.StateRunning;i++)Thread.Sleep(100);
        Thread.Sleep(300);
        foreach(var c in new long[]{1,2})
        {
            var wonPush=PushesTo(c,mark,p=>p.Any(x=>x.Name=="ApiTdBattleUpdateNtf" && N(x.Fields["State"])==LocalCeroliWire.BattleSuccess))
                .Last(x=>x.Name=="ApiTdBattleUpdateNtf");
            Check(N(wonPush.Fields["State"])==LocalCeroliWire.BattleSuccess && L(wonPush.Fields,"MemberRewards").Count==2 &&
                  L(wonPush.Fields,"MemberRewards").All(x=>L(x,"Loots").Count>0),$"success-page-both-members-rewards-for-{c}");
            Check(Convert.ToInt64(Sql("SELECT count(*) FROM local_mails WHERE character_id=$1 AND dedupe_key=$2 AND mail_type='TdKillNpc'",c,$"ceroli:{session2}:{c}"))==1,
                  $"reward-mail-member-{c}");
        }
        CallOn(wire,1,"ApiExitDungeonMapReq",new(){["Session"]=session2});
        Check(registry.Get(session2) is {Members.Count:1},"first-exit-keeps-map-for-partner");
        CallOn(wire2,2,"ApiExitDungeonMapReq",new(){["Session"]=session2});
        Check(registry.Get(session2) is null && teams.Of(1) is null && teams.Of(2) is null,"last-exit-removes-map-and-team");

        // I. Random match (3828 Random=true without a team): A waits, B is matched into A's team; refuse, kick, leave.
        var rules2=LocalCeroliRules.FromTables(reader,settings with{Team=new(30,30)});
        using var store2=new LocalCeroliStore(connection,rules2){Mail=mail,Player=Player};
        var rA=new LocalCeroliWire(protocol,store2,transport,registry,teams);var rB=new LocalCeroliWire(protocol,store2,transport,registry,teams);
        var r1=CallOn(rA,1,"ApiTdMatchStartReq",new(){["TargetId"]=1,["Random"]=true,["MemberCnt"]=5});
        Check(r1.Count==2 && D(r1[0].Fields,"Team")["Random"] is true && N(D(r1[1].Fields,"Info")["State"])==LocalCeroliWire.MatchMatching &&
              ClientButtons(ClientApply3832(D(r1[0].Fields,"Team"),D(r1[1].Fields,"Info"),me)!,me)=="Leave,Waiting","random-alone-waits-matching");
        mark=Mark();
        var r2=CallOn(rB,2,"ApiTdMatchStartReq",new(){["TargetId"]=1,["Random"]=true,["MemberCnt"]=5});
        Check(r2.Select(x=>x.Name).SequenceEqual(["ApiTdMatchStartAck","ApiTdTeamInfoUpdateNtf","ApiTdMatchInfoUpdateNtf"]) &&
              L(D(r2[0].Fields,"Team"),"Members").Count==2 && N(r2[1].Fields["Type"])==LocalCeroliWire.TeamMatched &&
              N(D(r2[2].Fields,"Info")["State"])==LocalCeroliWire.MatchWaitReady,"random-second-player-matched-wait-ready");
        var aMatched=PushesTo(1,mark,p=>p.Any(x=>x.Name=="ApiTdMatchInfoUpdateNtf"));
        Check(aMatched.Any(x=>x.Name=="ApiTdTeamInfoUpdateNtf" && N(x.Fields["Type"])==LocalCeroliWire.TeamMatched) &&
              aMatched.Any(x=>x.Name=="ApiTdMatchInfoUpdateNtf" && N(D(x.Fields,"Info")["State"])==LocalCeroliWire.MatchWaitReady),"random-waiting-player-gets-matched-push");
        mark=Mark();
        var refuse=CallOn(rB,2,"ApiTdMatchChoiceReq",new(){["Confirm"]=false});
        Check(refuse.Count==2 && N(D(refuse[1].Fields,"Info")["State"])==LocalCeroliWire.MatchStop && teams.Of(2) is null && teams.Of(1) is {Match:LocalCeroliWire.MatchStop},
              "refusal-leaves-team-rest-back-to-stop");
        var aLeft=PushesTo(1,mark,p=>p.Any(x=>x.Name=="ApiTdTeamInfoUpdateNtf")).Single(x=>x.Name=="ApiTdTeamInfoUpdateNtf");
        Check(N(aLeft.Fields["Type"])==LocalCeroliWire.TeamLeave && ClientApply3827(aLeft.Fields,me) is { } stay && Mi(stay) is null && L(stay,"Members").Count==1,
              "leader-keeps-team-without-match");
        CallOn(rB,2,"ApiTdTeamJoinReq",new(){["TeamId"]=N(D(r1[0].Fields,"Team")["ID"])});
        mark=Mark();
        var kick=CallOn(rA,1,"ApiTdTeamKickReq",new(){["PlayerId"]=partner});
        Check(kick[0].Name=="ApiTdTeamInfoUpdateNtf" && N(kick[0].Fields["Type"])==LocalCeroliWire.TeamKick && Ns(kick[0].Fields,"KickIds").SequenceEqual([partner]) &&
              teams.Of(2) is null,"3825-kick-member");
        var bKicked=PushesTo(2,mark,p=>p.Any(x=>x.Name=="ApiTdTeamInfoUpdateNtf")).Single(x=>x.Name=="ApiTdTeamInfoUpdateNtf");
        Check(ClientApply3827(bKicked.Fields,partner) is null,"client-kicked-member-loses-team");
        CallOn(rA,1,"ApiTdTeamLeaveReq",new());
        Check(teams.Of(1) is null && !teams.All.Any(),"3824-leave-drops-empty-team");

        // J. Combat: march to a boss, skills (cooldown, energy), boss falls, drop roll, station; legendary stage 31.
        var combat=settings.Combat! with{BossHp=60_000,TroopDps=30_000,SkillDamage=40_000,MarchSpeed=4000,RollSeconds=30};
        var rules3=LocalCeroliRules.FromTables(reader,settings with{ResultDelaySeconds=12,Combat=combat});
        Sql("DELETE FROM local_ceroli_v1_progress WHERE character_id IN (1,2)");
        using var store3=new LocalCeroliStore(connection,rules3){Mail=mail,Player=Player};
        var cw=new LocalCeroliWire(protocol,store3,transport,registry,teams){Heroes=()=>[new Dictionary<string,object?>{["HeroId"]=10,["Level"]=20}]};
        string Run(LocalCeroliWire w,int stage)
        {
            CallOn(w,1,"ApiTdTeamCreateReq",new(){["TargetId"]=stage,["MemberCnt"]=5});
            CallOn(w,1,"ApiTdMatchStartReq",new(){["TargetId"]=stage,["Random"]=false,["MemberCnt"]=5});
            var s=(string)D(CallOn(w,1,"ApiTdMatchChoiceReq",new(){["Confirm"]=true}).Last().Fields,"Dungeon")["Session"]!;
            CallOn(w,1,"ApiLandDungeonMapReq",new(){["Session"]=s});
            return s;
        }
        var cs=Run(cw,3);
        mark=Mark();
        var ce=NestedOn(cw,1,cs,"ApiEnterDungeonMapReq",new());
        var boss1=L(D(ce[0].Fields,"WorldMap"),"Squares").Where(sq=>N(sq["PlayerId"])==-2).Select(sq=>N(D(sq,"Char")["Id"])).Min();
        var troop=OwnTroop(ce[1]);
        var path=NestedOn(cw,1,cs,"ApiMovePathReq",new(){["Src"]=Pos(1860,1860),["Dst"]=Pos(3000,3000)}).Single();
        Check(path.Name=="ApiMovePathAck" && L(path.Fields,"Path").Count==2,"1010-straight-path");
        var cpath=NestedOn(cw,1,cs,"ApiCharMovePathReq",new(){["SrcCharId"]=troop,["DstCharId"]=boss1}).Single();
        Check(cpath.Name=="ApiCharMovePathAck" && L(cpath.Fields,"Path").Count==2,"1050-char-path-troop-to-boss");
        var skill=NestedOn(cw,1,cs,"ApiTdUseSkillReq",new(){["SkillId"]=8,["Target"]=boss1});
        Check(skill[0].Name=="ApiCommAck" && N(skill[0].Fields["Code"])==1 && skill[1].Name=="ApiTdBattleSkillsNtf" && N(skill[1].Fields["Energy"]) is >=80 and <=82 &&
              L(skill[1].Fields,"Skills").Single(k=>N(k["SkillId"])==8) is var k8 && N(k8["Cd"])>=DateTimeOffset.UtcNow.ToUnixTimeSeconds()+19 &&
              skill.Any(x=>x.Name=="ApiSquareUpdateNtf" && N(D(D(x.Fields,"Square"),"Char")["Id"])==boss1 &&
                  L(L(D(x.Fields,"Square"),"Troops").Single(),"Units").All(u=>N(u["Count"])==Math.Max(1,N(u["MaxCount"])*20_000/60_000))) &&
              skill.Any(x=>x.Name=="ApiTdBattleUpdateNtf" && L(x.Fields,"Members").Single() is var cm && N(cm["Damage"])==40_000),"3856-skill-hits-boss-energy-cooldown-damage");
        var cd=NestedOn(cw,1,cs,"ApiTdUseSkillReq",new(){["SkillId"]=8,["Target"]=boss1}).Single();
        Check(cd.Name=="ApiCommAck" && N(cd.Fields["Code"])==LocalCeroliWire.CodeSkillCd,"3856-cooldown-refused");
        Thread.Sleep(1100); // public cooldown (DungeonSkill_DungeonSkill.PublicCd 1 s)
        var s22=NestedOn(cw,1,cs,"ApiTdUseSkillReq",new(){["SkillId"]=22,["Target"]=boss1+1});
        Check(N(s22[0].Fields["Code"])==1 && N(s22[1].Fields["Energy"]) is >=20 and <=27,"3856-second-skill-other-boss");
        Thread.Sleep(1100);
        var noEnergy=NestedOn(cw,1,cs,"ApiTdUseSkillReq",new(){["SkillId"]=13,["Pos"]=Pos(3000,3000)}).Single();
        Check(N(noEnergy.Fields["Code"])==LocalCeroliWire.CodeNoEnergy,"3856-energy-refused");
        var notEquipped=NestedOn(cw,1,cs,"ApiTdUseSkillReq",new(){["SkillId"]=1,["Target"]=boss1}).Single();
        Check(N(notEquipped.Fields["Code"])==LocalInstanceMaps.BadParam,"3856-unequipped-skill-refused");
        var move=NestedOn(cw,1,cs,"ApiMoveReq",new(){["TroopId"]=troop,["Src"]=Pos(1860,1860),["Dst"]=Pos(3000,3000),["TargetId"]=boss1});
        Check(move[0].Name=="ApiMoveAck" && L(move[0].Fields,"Troops").Single() is var mt && N(mt["TroopId"])==troop &&
              move.Any(x=>x.Name=="ApiSquareUpdateNtf" && D(x.Fields,"Square").ContainsKey("Move")) && logs.Any(l=>l.StartsWith("Ceroli march "+troop+": to boss 1",StringComparison.Ordinal)),
              "1007-troop-marches-to-boss");
        // Client test inst200-013: the moving troop index (1005) must carry Carrier (WorldMapHandler.lua:6265 carrier.charId). Same
        // field set as the Ark battlefield's march index (LocalArkBattlefield.Index), Carrier {CharId, Pos, CharType 1}.
        string[] arkIndexFields=["Action","Carrier","CharId","CharType","CollectSpeed","CollectStartTime","Collected","EndTime","Load","Pos","StartTime","State","Troop","TroopId"];
        Check(move.Where(x=>x.Name=="ApiPlayerTroopIndexNtf").SelectMany(x=>L(x.Fields,"List")).Where(i=>N(i["TroopId"])==troop).ToList() is { Count: >0 } mi &&
              mi.All(i=>N(i["State"])==2 && i.Keys.Order(StringComparer.Ordinal).SequenceEqual(arkIndexFields) &&
                        D(i,"Carrier") is var ci && N(ci["CharId"])==troop && N(ci["CharType"])==1 && ci.ContainsKey("Pos")),
              "1005-moving-troop-index-has-carrier-like-ark");
        var killed=PushesTo(1,mark,p=>p.Any(x=>x.Name=="ApiDropRollUpdateNtf"));
        Check(killed.Any(x=>x.Name=="ApiCharDisappearNtf" && N(x.Fields["CharId"])==boss1) &&
              killed.Any(x=>x.Name=="ApiTdBattleUpdateNtf" && L(x.Fields,"Bosses")[0] is var b0 && N(b0["State"])==LocalCeroliWire.BossKilled),"troop-fight-kills-boss-hud-killed");
        var roll=killed.Last(x=>x.Name=="ApiDropRollUpdateNtf");
        var element=L(roll.Fields,"Elements").Single();
        Check(element["Finish"] is false && L(element,"Choices").Single() is var ch && N(ch["PlayerId"])==me && N(ch["State"])==LocalCeroliWire.RollNotChosen &&
              N(element["ExpireTime"])>N(element["StartTime"]) && N(element["ExpireTime"])<DateTimeOffset.UtcNow.ToUnixTimeSeconds()+60,"3842-roll-opened-for-member-seconds");
        var choose=NestedOn(cw,1,cs,"ApiDropRollChoiceReq",new(){["DropId"]=(int)N(element["Id"]),["Confirm"]=true});
        var done=L(choose.Last(x=>x.Name=="ApiDropRollUpdateNtf").Fields,"Elements").Single();
        Check(choose[0].Name=="ApiCommAck" && N(choose[0].Fields["Code"])==1 && done["Finish"] is true && N(done["ResultPlayer"])==me &&
              L(done,"Choices").Single() is var dc && N(dc["State"])==LocalCeroliWire.RollGot && N(dc["Point"]) is >=1 and <=100,"3843-roll-confirmed-won");
        Check(Convert.ToInt64(Sql("SELECT count(*) FROM local_mails WHERE character_id=1 AND dedupe_key=$1",$"ceroli-roll:{cs}:{N(element["Id"])}"))==1,"roll-item-mail");
        var station=NestedOn(cw,1,cs,"ApiTroopStationReq",new(){["TroopId"]=troop});
        Check(station.Last().Name=="ApiCommAck" && N(station.Last().Fields["Code"])==1 && station.Any(x=>x.Name=="ApiSquareUpdateNtf"),"3845-station-troop-returns");
        var fog=NestedOn(cw,1,cs,"ApiFogReq",new());
        Check(settings.FogOpen && fog.Count==2 && fog[0].Name=="ApiCommAck" && N(fog[0].Fields["Code"])==1 && fog[1].Name=="ApiFogInfoNewNtf" &&
              fog[1].Fields["Unlocked"] is byte[] raster && raster.Length==LocalFogGeometry.Bytes(20) && raster.All(x=>x==0xff) && N(fog[1].Fields["ServerId"])==1,
              "1041-fog-open-raster-20x20-dungeon-map-size");
        var widget=NestedOn(cw,1,cs,"ApiTdVisitWidgetReq",new(){["CharId"]=77L});
        Check(widget.Count==2 && widget[1].Name=="ApiTdVisitInfoNtf" && Ns(widget[1].Fields,"Widgets").SequenceEqual([77L]),"3846-visit-widget");
        for(var i=0;i<150 && registry.Get(cs)!.State==LocalInstanceMaps.StateRunning;i++)Thread.Sleep(100);
        Check(registry.Get(cs)!.State==LocalInstanceMaps.StateSuccess && logs.Any(l=>l.StartsWith("Ceroli time limit reached",StringComparison.Ordinal)),"time-limit-success-with-bosses-left");
        CallOn(cw,1,"ApiExitDungeonMapReq",new(){["Session"]=cs});
        // Legendary stage 31: hero-mode skills in 3009, boss health x bossHpFactor.
        var ls=Run(cw,31);
        var le=NestedOn(cw,1,ls,"ApiEnterDungeonMapReq",new());Dump("stage31-solo-enter",le);
        var lb=L(D(le[0].Fields,"WorldMap"),"Squares").Where(sq=>N(sq["PlayerId"])==-2).ToList();
        Check(L(le[0].Fields,"HeroMode").Count==shipped.Legend!.HeroModeSkills.Length && lb.Count==3 &&
              lb.All(sq=>N(D(sq,"NpcInfo")["NpcType"]) is >=70113 and <=70115),"3009-stage-31-hero-mode-skills-legend-bosses");
        var lskill=NestedOn(cw,1,ls,"ApiTdUseSkillReq",new(){["SkillId"]=8,["Target"]=lb.Select(sq=>N(D(sq,"Char")["Id"])).Min()});
        Check(lskill.Any(x=>x.Name=="ApiSquareUpdateNtf" && L(L(D(x.Fields,"Square"),"Troops").Single(),"Units").All(u=>N(u["Count"])==Math.Max(1,N(u["MaxCount"])*80_000/120_000))),"stage-31-boss-health-doubled");
        for(var i=0;i<150 && registry.Get(ls)!.State==LocalInstanceMaps.StateRunning;i++)Thread.Sleep(100);
        Check(registry.Get(ls)!.State==LocalInstanceMaps.StateSuccess && store3.States(1).Single(s=>s.CfgId==31).Finished,"stage-31-finished");
        CallOn(cw,1,"ApiExitDungeonMapReq",new(){["Session"]=ls});
        // K. Two members fighting on stage 31 (client test inst200-014: after a kill with both troops on one boss the combat tick threw
        // IndexOutOfRangeException - the second troop was already released, run.Bosses[-1] - and the run froze, no roll bar).
        // Boss health 15 000 x bossHpFactor 2 = 30 000: the first troop kills in one tick, the second fighting troop comes after it.
        var combat4=combat with{BossHp=15_000,TroopDps=30_000,MarchSpeed=4000,RollSeconds=30};
        var rules4=LocalCeroliRules.FromTables(reader,settings with{ResultDelaySeconds=25,Combat=combat4});
        Sql("DELETE FROM local_ceroli_v1_progress WHERE character_id IN (1,2)");
        using var store4=new LocalCeroliStore(connection,rules4){Mail=mail,Player=Player};
        var kA=new LocalCeroliWire(protocol,store4,transport,registry,teams){Heroes=()=>[new Dictionary<string,object?>{["HeroId"]=10,["Level"]=20}]};
        var kB=new LocalCeroliWire(protocol,store4,transport,registry,teams){Heroes=()=>[new Dictionary<string,object?>{["HeroId"]=21,["Level"]=10}]};
        var kTeam=D(CallOn(kA,1,"ApiTdTeamCreateReq",new(){["TargetId"]=31,["MemberCnt"]=5}).Single().Fields,"Info");
        CallOn(kB,2,"ApiTdTeamJoinReq",new(){["TeamId"]=N(kTeam["ID"])});
        CallOn(kA,1,"ApiTdMatchStartReq",new(){["TargetId"]=31,["Random"]=false,["MemberCnt"]=5});
        CallOn(kA,1,"ApiTdMatchChoiceReq",new(){["Confirm"]=true});
        var ks=(string)D(CallOn(kB,2,"ApiTdMatchChoiceReq",new(){["Confirm"]=true}).Last().Fields,"Dungeon")["Session"]!;
        CallOn(kA,1,"ApiLandDungeonMapReq",new(){["Session"]=ks});CallOn(kB,2,"ApiLandDungeonMapReq",new(){["Session"]=ks});
        var kea=NestedOn(kA,1,ks,"ApiEnterDungeonMapReq",new());var keb=NestedOn(kB,2,ks,"ApiEnterDungeonMapReq",new());
        var kBosses=L(D(kea[0].Fields,"WorldMap"),"Squares").Where(sq=>N(sq["PlayerId"])==-2).Select(sq=>N(D(sq,"Char")["Id"])).Order().ToArray();
        var kTroopA=OwnTroop(kea[1]);var kTroopB=OwnTroop(keb[1]);
        Check(kBosses.Length==3 && kTroopA>0 && kTroopB>0 && kTroopA!=kTroopB,"two-members-stage-31-on-map-with-own-troops");
        var failedBefore=logs.Count(l=>l.StartsWith("Ceroli combat tick failed",StringComparison.Ordinal));
        mark=Mark();
        NestedOn(kA,1,ks,"ApiMoveReq",new(){["TroopId"]=kTroopA,["Src"]=Pos(1808,1808),["Dst"]=Pos(1835,1805),["TargetId"]=kBosses[0]});
        NestedOn(kB,2,ks,"ApiMoveReq",new(){["TroopId"]=kTroopB,["Src"]=Pos(1832,1808),["Dst"]=Pos(1835,1805),["TargetId"]=kBosses[0]});
        static IReadOnlyDictionary<string,object?>? RollOf(List<Decoded> p,long id)=>p.Where(x=>x.Name=="ApiDropRollUpdateNtf").SelectMany(x=>L(x.Fields,"Elements")).LastOrDefault(e=>N(e["Id"])==id);
        var kRollA=PushesTo(1,mark,p=>RollOf(p,1) is not null);var kRollB=PushesTo(2,mark,p=>RollOf(p,1) is not null);
        Check(kRollA.Any(x=>x.Name=="ApiCharDisappearNtf" && N(x.Fields["CharId"])==kBosses[0]) && RollOf(kRollA,1) is { } ra && RollOf(kRollB,1) is { } rb &&
              ra["Finish"] is false && L(ra,"Choices").Select(c=>N(c["PlayerId"])).Order().SequenceEqual([me,partner]) && L(rb,"Choices").Count==2,
              "two-troops-one-boss-kill-opens-roll-for-both");
        var kRoll1=RollOf(kRollA,1)!;
        var c1=NestedOn(kA,1,ks,"ApiDropRollChoiceReq",new(){["DropId"]=1,["Confirm"]=true});
        var c2=NestedOn(kB,2,ks,"ApiDropRollChoiceReq",new(){["DropId"]=1,["Confirm"]=true});
        var kDone=RollOf(c2,1);
        Check(N(c1[0].Fields["Code"])==1 && N(c2[0].Fields["Code"])==1 && kDone is not null && kDone["Finish"] is true && N(kDone["ResultPlayer"]) is me or partner &&
              L(kDone,"Choices").Count(c=>N(c["State"])==LocalCeroliWire.RollGot)==1 && L(kDone,"Choices").Count(c=>N(c["State"])==LocalCeroliWire.RollNoResult)==1,
              "both-roll-one-winner");
        var kWinner=N(kDone!["ResultPlayer"])-1_000_000;
        Check(Convert.ToInt64(Sql("SELECT count(*) FROM local_mails WHERE character_id=$1 AND dedupe_key=$2",kWinner,$"ceroli-roll:{ks}:1"))==1 &&
              Convert.ToInt64(Sql("SELECT count(*) FROM local_mails WHERE character_id=$1 AND dedupe_key=$2",3-kWinner,$"ceroli-roll:{ks}:1"))==0,"roll-mail-only-to-winner");
        // Different bosses: A on boss 2, B on boss 3 - both fall, the run is won, both see the result with both members.
        mark=Mark();
        NestedOn(kA,1,ks,"ApiMoveReq",new(){["TroopId"]=kTroopA,["Src"]=Pos(1830,1808),["Dst"]=Pos(1805,1838),["TargetId"]=kBosses[1]});
        NestedOn(kB,2,ks,"ApiMoveReq",new(){["TroopId"]=kTroopB,["Src"]=Pos(1830,1808),["Dst"]=Pos(1842,1842),["TargetId"]=kBosses[2]});
        for(var i=0;i<150 && registry.Get(ks)!.State==LocalInstanceMaps.StateRunning;i++)Thread.Sleep(100);
        Thread.Sleep(300);
        foreach(var c in new long[]{1,2})
        {
            var kp=PushesTo(c,mark,p=>p.Any(x=>x.Name=="ApiTdBattleUpdateNtf" && N(x.Fields["State"])==LocalCeroliWire.BattleSuccess));
            Check(kp.Count(x=>x.Name=="ApiCharDisappearNtf" && (N(x.Fields["CharId"])==kBosses[1] || N(x.Fields["CharId"])==kBosses[2]))==2 &&
                  RollOf(kp,2) is not null && RollOf(kp,3) is not null &&
                  kp.Last(x=>x.Name=="ApiTdBattleUpdateNtf") is var kw && N(kw.Fields["State"])==LocalCeroliWire.BattleSuccess &&
                  L(kw.Fields,"MemberRewards").Select(x=>N(x["PlayerId"])).Order().SequenceEqual([me,partner]),$"two-troops-two-bosses-success-both-members-for-{c}");
            Check(Convert.ToInt64(Sql("SELECT count(*) FROM local_mails WHERE character_id=$1 AND dedupe_key=$2 AND mail_type='TdKillNpc'",c,$"ceroli:{ks}:{c}"))==1,
                  $"stage-31-two-members-reward-mail-{c}");
        }
        Check(registry.Get(ks)!.State==LocalInstanceMaps.StateSuccess && logs.Count(l=>l.StartsWith("Ceroli combat tick failed",StringComparison.Ordinal))==failedBefore &&
              logs.Count(l=>l.StartsWith("Ceroli boss ",StringComparison.Ordinal) && l.Contains("(stage 31,"))>=3,"two-member-combat-no-tick-failure");
        CallOn(kA,1,"ApiExitDungeonMapReq",new(){["Session"]=ks});CallOn(kB,2,"ApiExitDungeonMapReq",new(){["Session"]=ks});
        Check(registry.All().Count==0,"no-instances-left");
        Console.WriteLine("CEROLI_COMPONENT_CHECKS_PASSED="+_passed);
    }
}
