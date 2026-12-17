using System.Collections;
using System.Text.Json;
using System.Text.RegularExpressions;
using Npgsql;

// Real-database component checks for local-idle-requests-v1 (docs/local-rules/idle-requests.md) with
// characters 1 and 2 on an owned disposable rok_dgwt_* clone (scripts/Test-LocalIdleRequests.ps1).
// Every request the original client logged as "msg timeout" (and the bookmark/setting commands around
// them) goes through LocalGatewayDispatcher.Reply; each answer must be the frame the client waits for
// and carry every schema-required field (recursive; a missing one makes the client force exit).
// Bool settings and bookmarks must survive a new session (server restart). No client, no socket.
public static class LocalIdleRequestComponentChecks
{
    private const string ProtectedParent="rok_dgwt_7ef75904134f4c14a5c74f689ded7ef3";
    private static int _passed;
    private static void Check(bool ok,string name)
    {
        if(!ok)throw new InvalidOperationException("IDLE_REQUESTS_CHECK_FAILED "+name);
        _passed++;Console.WriteLine("IDLE_REQUESTS_CHECK_OK "+name);
    }
    private sealed record Decoded(string Name,IReadOnlyDictionary<string,object?> Fields);

    // Request -> answer frames the client waits for (expectedApi of the Lua send site, or CommAck).
    private static readonly (string Req,string[] Answer)[] Covered=
    [
        ("ApiGetHallOfFameDetailReq",["ApiGetHallOfFameDetailAck"]),("ApiContestDetailReq",["ApiContestDetailAck"]),
        ("ApiGetGrandPrixMatchReq",["ApiGetGrandPrixMatchAck"]),("ApiSecondPasswordMailReq",["ApiCommAck"]),
        ("ApiCBTPeakRewardReq",["ApiCBTPeakRewardAck"]),("ApiSilverEgyptInfoReq",["ApiSilverEgyptInfoAck"]),
        ("ApiSilverEgyptMemberInfoListReq",["ApiSilverEgyptMemberInfoListAck"]),
        ("ApiInviteAgendaReq",["ApiInviteAgendaAck"]),("ApiDiyEgyptInfoReq",["ApiDiyEgyptInfoAck"]),("ApiLeagueAgendaReq",["ApiLeagueAgendaAck"]),
        ("ApiKingdomEvolutionReq",["ApiCommAck"]),("ApiGetScenarioShopReq",["ApiGetScenarioShopAck"]),
        ("ApiCreditScoreGetInfoReq",["ApiCreditScoreGetInfoAck"]),("ApiUserSpaceQueryAppointmentReq",["ApiUserSpaceQueryAppointmentAck"]),
        ("ApiBoolSettingReq",["ApiCommAck"]),("ApiGetBoolSettingReq",["ApiGetBoolSettingAck"]),("ApiTravelGetInfoReq",["ApiTravelGetInfoAck"]),
        ("ApiStrategyCanyonAltarReq",["ApiStrategyCanyonAltarAck"]),("ApiMarkListReq",["ApiMarkListAck"]),
        ("ApiAllianceBuildingListReq",["ApiAllianceBuildingListAck"]),("ApiFfGetSeaBattleInfoReq",["ApiFfGetSeaBattleInfoAck"]),
        ("ApiSkinMallShopReq",["ApiSkinMallShopAck"]),("ApiFBBaseInfoReq",["ApiFBBaseInfoAck"]),("ApiAsScheduleReq",["ApiAsScheduleAck"]),
        ("ApiTruckEscortAsSelfInfoReq",["ApiTruckEscortAsSelfInfoAck"]),("ApiAsArmoryInfoReq",["ApiAsArmoryInfoAck"]),
        ("ApiAsMineListReq",["ApiAsMineListAck"]),("ApiStrongholdListReq",["ApiStrongholdListAck"]),("ApiTerritoryFlagListReq",["ApiTerritoryFlagListAck"]),
        ("ApiAsHonorReq",["ApiAsHonorAck"]),("ApiGetSelfGiftCreditOrdersReq",["ApiGetSelfGiftCreditOrdersAck"]),
        ("ApiHeroAssistQueryReq",["ApiHeroAssistQueryAck"]),("ApiCampaignListReq",["ApiCampaignListNtf","ApiCommAck"]),
        ("ApiUserSpaceQueryPhotoReq",["ApiUserSpaceQueryPhotoAck"]),("ApiResetHeroDetailReq",["ApiResetHeroDetailAck"]),
        ("ApiBattleMenuReq",["ApiBattleMenuNtf","ApiCommAck"]),("ApiRankTopReq",["ApiRankTopAck"]),("ApiBytesKvSet",["ApiCommAck"]),
        // feature/rankings: league/invitation base info (CommAck 3054), endgame side requests while endgame is off.
        ("ApiLeagueBaseInfoReq",["ApiCommAck"]),("ApiInviteBaseInfoReq",["ApiCommAck"]),("ApiWorldStrongholdListReq",["ApiWorldStrongholdListAck"]),
        ("ApiBulletInfoReq",["ApiBulletInfoAck"]),("ApiTradeImmigrationDiscountReq",["ApiCommAck"]),("ApiHotBattleReq",["ApiHotBattleAck"]),
        ("ApiWorldAsBuildingListReq",["ApiWorldAsBuildingListAck"]),("ApiKVKTaskVillageInfoReq",["ApiKVKTaskVillageInfoAck"]),
    ];
    // CommAck codes other than OK of covered requests (the client callback treats them as "not open", no error tip).
    private static readonly Dictionary<string,int> CommCodes=new(){["ApiLeagueBaseInfoReq"]=3054,["ApiInviteBaseInfoReq"]=3054};
    // Requests of other branches/rules: never answered here (feature/endgame, fix/rally-reach).
    private static readonly string[] NotCovered=["ApiLostLandListReq","ApiAllianceAlertReq","ApiCheckReachReq"];

    public static void Run(string cloneReceipt,string schemaPath)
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
        var idle=LocalClientRules.Idle??throw new InvalidDataException("idleRequests must be enabled in the checked config");
        Check(LocalClientRules.Values is {BytesKv:true},"client-values-bytes-kv-enabled-in-config");
        using(var none=JsonDocument.Parse("{\"clientBuild\":\"1.1.12.20\"}"))Check(LocalClientRules.ParseIdle(none.RootElement) is null,"without-section-nothing-enabled");
        using(var off=JsonDocument.Parse("{\"idleRequests\":{\"enabled\":false}}"))Check(LocalClientRules.ParseIdle(off.RootElement) is null,"disabled-section-nothing-enabled");
        using(var bad=JsonDocument.Parse("{\"idleRequests\":{\"enabled\":true,\"revision\":\"x\",\"bookmarkLimit\":1,\"maxTextChars\":1}}"))
        {var refused=false;try{LocalClientRules.ParseIdle(bad.RootElement);}catch(InvalidDataException){refused=true;}Check(refused,"foreign-revision-refused");}

        var protocol=new VersionedProtocolAdapter(schemaPath);var clock=new NativeWorldClock();
        var required=Required.Load(schemaPath,out var apiMessages);
        LocalGatewayDispatcher Session(long character,out PostgresNativeGameStore store)
        {store=new PostgresNativeGameStore(connection,character,character);return new(protocol,store,clock);}
        VersionedProtocolAdapter.GatewayFrame Req(string api,Dictionary<string,object?>? fields=null)
        {
            fields??=new();
            // Message-less requests (apiMessages null) carry no payload; the client gateway decodes them to an empty field set.
            if(apiMessages[api] is null)return new(protocol.ApiId(api),api,new Dictionary<string,object?>());
            if(!protocol.TryDecodeFrame(protocol.Frame(api,fields),out var frame,out _) || frame is null)throw new InvalidDataException("Request did not round-trip");
            return frame with{Fields=frame.Fields??new Dictionary<string,object?>()};
        }
        List<Decoded> Decode(byte[]? bytes,string context)
        {
            var list=new List<Decoded>();if(bytes is null)return list;
            for(var offset=0;offset<bytes.Length;)
            {
                if(!protocol.TryDecodeFrame(bytes.AsSpan(offset),out var frame,out var used) || frame is null || used<=0)throw new InvalidDataException("Undecodable frame");
                var d=new Decoded(frame.ApiName??"",frame.Fields??new Dictionary<string,object?>());
                var message=apiMessages.GetValueOrDefault(d.Name)??throw new InvalidDataException("Answer without payload schema: "+d.Name);
                var missing=required.Missing(message,d.Fields);
                if(missing.Count>0)throw new InvalidOperationException($"IDLE_REQUESTS_CHECK_FAILED required-fields {context} {d.Name}: {string.Join(",",missing)}");
                list.Add(d);offset+=used;
            }
            return list;
        }
        long Rows(string sql,params object[] values)
        {
            using var db=new NpgsqlConnection(connection);db.Open();using var cmd=new NpgsqlCommand(sql,db);
            foreach(var v in values)cmd.Parameters.AddWithValue(v);return Convert.ToInt64(cmd.ExecuteScalar());
        }
        static IReadOnlyDictionary<string,object?> M(IReadOnlyDictionary<string,object?> f,string k)=>(IReadOnlyDictionary<string,object?>)f[k]!;
        static List<IReadOnlyDictionary<string,object?>> L(IReadOnlyDictionary<string,object?> f,string k)=>
            f.GetValueOrDefault(k) is IEnumerable e and not string?e.Cast<IReadOnlyDictionary<string,object?>>().ToList():[];

        // R: no earlier gateway wire of ScoutFeatureSocket claims a covered request.
        foreach(var (req,_) in Covered)
        {
            var id=protocol.ApiId(req);
            Check(!LocalMailWire.Handles(id) && !LocalEventWire.Handles(id) && !LocalHospitalWire.Handles(id) && !LocalCombatWire.Handles(id) &&
                  !LocalPvpWire.Handles(id) && !LocalMarchWire.Handles(id) && !WorldMapSession.Handles(id) && !LocalQuestWire.Handles(req) &&
                  !LocalFteWire.Handles(req),"routing-not-claimed-by-earlier-wire "+req);
        }

        // A: every covered request answers with the awaited frames and all required fields.
        var s1=Session(1,out var a1);
        var requestFields=new Dictionary<string,Dictionary<string,object?>>
        {
            ["ApiGetHallOfFameDetailReq"]=new(){["ServerId"]=1},["ApiSilverEgyptInfoReq"]=new(){["PlayerId"]=1_000_001L},
            ["ApiUserSpaceQueryAppointmentReq"]=new(){["GsId"]=1,["PlayerId"]=1_000_002L},["ApiUserSpaceQueryPhotoReq"]=new(){["GsId"]=1,["PlayerId"]=1_000_001L},
            ["ApiBoolSettingReq"]=new(){["Settings"]=Array.Empty<object>(),["DailyLogin"]=false},["ApiGetBoolSettingReq"]=new(){["Settings"]=Array.Empty<object>()},
            ["ApiStrategyCanyonAltarReq"]=new(){["opt"]="all"},["ApiAsScheduleReq"]=new(){["StartTime"]=0L,["EndTime"]=0L},["ApiAsHonorReq"]=new(){["AsId"]=0L},
            ["ApiHeroAssistQueryReq"]=new(){["Type"]=0},["ApiResetHeroDetailReq"]=new(){["Typ"]=2},
            ["ApiRankTopReq"]=new(){["RankNames"]=new[]{"PERSONAL_POWER","ALLIANCE_POWER"}},["ApiBytesKvSet"]=new(){["Key"]="idle-check",["value"]=new byte[]{1,2,3}},
        };
        var answers=new Dictionary<string,List<Decoded>>();
        foreach(var (req,expected) in Covered)
        {
            var frames=Decode(s1.Reply(Req(req,requestFields.GetValueOrDefault(req))),req);
            Check(frames.Select(f=>f.Name).SequenceEqual(expected),"answer-frames "+req+" -> "+string.Join("+",expected));
            if(expected[^1]=="ApiCommAck")Check(Comm(frames[^1],protocol.ApiId(req),CommCodes.GetValueOrDefault(req,1)),"commack-code "+req);
            answers[req]=frames;
        }
        foreach(var req in NotCovered)Check(s1.Reply(Req(req,req=="ApiCheckReachReq"?new(){["Src"]=new Dictionary<string,object?>{["X"]=1f,["Y"]=1f},["Dst"]=new Dictionary<string,object?>{["X"]=2f,["Y"]=2f}}:
            req=="ApiAllianceAlertReq"?new():req=="ApiHotBattleReq"?new(){["PlayerId"]=1_000_001L,["ServerId"]=1}:null)) is null || req=="ApiLostLandListReq","other-branch-request-not-answered-here "+req);

        // B: contents are empty / not active (no event state, no red dot, no reward button).
        var cbt=answers["ApiCBTPeakRewardReq"][0].Fields;Check(cbt["Code"] is int cc && cc==9262 && !cbt.ContainsKey("Loots"),"cbt-peak-reward-already-got-no-loots");
        var silver=M(answers["ApiSilverEgyptInfoReq"][0].Fields,"Info");Check(silver["Code"] is int sc && sc==3054,"silver-egypt-info-not-open");
        Check(answers["ApiLeagueAgendaReq"][0].Fields["Code"] is int lc && lc==3054 && answers["ApiInviteAgendaReq"][0].Fields["Code"] is int ic && ic==3054,"league-and-invite-agenda-not-open");
        var contest=answers["ApiContestDetailReq"][0].Fields;Check(contest["Closed"] is true && L(M(contest,"Daily"),"Questions").Count==0,"contest-closed-no-questions");
        Check(answers["ApiTravelGetInfoReq"][0].Fields["TravelUnlocked"] is false,"hero-travel-locked");
        var credit=answers["ApiCreditScoreGetInfoReq"][0].Fields;Check(credit["Score"] is int score && score==100 && credit["Level"] is int lv && lv==1 && credit["MonthlyCanClaim"] is false,"credit-score-full-no-claim");
        Check(answers["ApiAsArmoryInfoReq"][0].Fields["IsOpen"] is false,"alliance-armory-closed");
        Check(L(answers["ApiBattleMenuReq"][0].Fields,"Battle").Count==0 && L(answers["ApiCampaignListReq"][0].Fields,"List").Count==0,"state-notifications-empty");
        // Client paths (disassembled 1.1.12.20 Lua): no answer may reach a handler that indexes an absent nested message.
        Check(answers["ApiDiyEgyptInfoReq"][0].Fields["Code"] is int dc && dc==3054 && !answers["ApiDiyEgyptInfoReq"][0].Fields.ContainsKey("Info"),"diy-egypt-not-ok-skips-handle-egypt-info");
        Check(L(answers["ApiRankTopReq"][0].Fields,"Lists").Count==0,"rank-top-no-brief-without-self-item");
        Check(answers["ApiAsArmoryInfoReq"][0].Fields["Armory"] is IReadOnlyDictionary<string,object?>,"armory-message-present-for-build-info");
        Check(answers["ApiResetHeroDetailReq"][0].Fields["Typ"] is int typ && typ==2 && answers["ApiResetHeroDetailReq"][0].Fields["EndS"] is long ends && ends==0,"reset-hero-no-period-echo-type");
        string name2;
        using(var db=new NpgsqlConnection(connection)){db.Open();using var cmd=new NpgsqlCommand("SELECT name FROM characters WHERE id=2",db);name2=cmd.ExecuteScalar() as string??"";}
        Check(answers["ApiUserSpaceQueryAppointmentReq"][0].Fields["Name"] as string==name2 && answers["ApiUserSpaceQueryAppointmentReq"][0].Fields["HeroCount"] is int hc && hc==0,"commander-space-of-other-player-named-empty");
        // UIObjectPlayerInfoCommanderPage.FillItem (lua:148) indexes slotMap[i] for each of the 7 commanderSpace_data rows;
        // slotMap is built only from Slots (HeroHandler proto 268/0) -> every slot 1..7 must be present with its SlotState.
        var spaceSlots=(answers["ApiUserSpaceQueryAppointmentReq"][0].Fields.GetValueOrDefault("Slots") as System.Collections.IEnumerable)?
            .Cast<IReadOnlyDictionary<string,object?>>().ToArray()??[];
        Check(spaceSlots.Select(s=>Convert.ToInt32(s["Slot"])).Order().SequenceEqual(Enumerable.Range(1,LocalGatewayDispatcher.CommanderSpaceSlots)) &&
              spaceSlots.All(s=>s.TryGetValue("SlotState",out var st) && st is not null),"commander-space-slots-1-to-7-present-with-state (FillItem slotMap[i])");

        // C: bool settings, realistic client sequence (GameSettingHandler 1.1.12.20, disassembled). Crash witness:
        // client 8055 -> 404-byte Ack with stored types the client cannot map -> SetValue(nil) at GameSettingHandler.lua:456.
        RunBoolSettingSequence(s1,Session,Req,Decode,Rows,connection);
        var s2=Session(2,out _);

        // D: map bookmarks (BookmarkHandler add/edit/delete/list) are stored per character.
        var run=Random.Shared.Next(1,1_000_000);double bx=1000+run%5000,by=2000.5+run%3000;
        Dictionary<string,object?> Idt(double x,double y)=>new(){["GsId"]=1,["X"]=x,["Y"]=y};
        List<IReadOnlyDictionary<string,object?>> Marks(LocalGatewayDispatcher s,string context)
        {
            var ack=Decode(s.Reply(Req("ApiMarkListReq")),context).Single();
            Check(ack.Name=="ApiMarkListAck" && ack.Fields["Limit"] is int lim && lim==idle.BookmarkLimit,"mark-list-limit "+context);
            return L(ack.Fields,"List");
        }
        bool Has(List<IReadOnlyDictionary<string,object?>> list,double x,double y,string comment,string tag)=>list.Any(m=>
            M(m,"Idt")["X"] is double mx && mx==x && M(m,"Idt")["Y"] is double my && my==y && m["Comment"] as string==comment && m["Tag"] as string==tag);
        var count0=Marks(s1,"initial").Count;
        Check(Comm(Decode(s1.Reply(Req("ApiMarkAddReq",new(){["Idt"]=Idt(bx,by),["Comment"]="Farm "+run,["Tag"]="Mark"})),"501").Single(),501,1),"mark-add-ok");
        Check(Comm(Decode(s1.Reply(Req("ApiMarkAddReq",new(){["Idt"]=Idt(bx,by),["Comment"]="dup",["Tag"]="Mark"})),"501-dup").Single(),501,200),"mark-add-duplicate-already-exist");
        Check(Comm(Decode(s1.Reply(Req("ApiMarkAddReq",new(){["Idt"]=Idt(bx+1,by),["Comment"]=new string('x',idle.MaxTextChars+1),["Tag"]="Mark"})),"501-long").Single(),501,4),"mark-add-too-long-bad-param");
        Check(Comm(Decode(s1.Reply(Req("ApiMarkEditReq",new(){["Idt"]=Idt(bx,by),["Comment"]="Enemy "+run,["Tag"]="Enemy"})),"505").Single(),505,1),"mark-edit-ok");
        Check(Comm(Decode(s1.Reply(Req("ApiMarkEditReq",new(){["Idt"]=Idt(bx+0.25,by),["Comment"]="none",["Tag"]="Mark"})),"505-missing").Single(),505,4),"mark-edit-missing-bad-param");
        var afterRestart=Marks(Session(1,out _),"restart");
        Check(afterRestart.Count==count0+1 && Has(afterRestart,bx,by,"Enemy "+run,"Enemy"),"mark-persisted-after-restart-with-edit");
        Check(!Has(Marks(s2,"character-2"),bx,by,"Enemy "+run,"Enemy"),"marks-per-character");
        Check(a1.AddBookmark(1,bx+2,by,"limit","Mark",a1.Bookmarks().Length)==199,"mark-over-limit");
        Check(Comm(Decode(s1.Reply(Req("ApiMarkDelReq",new(){["Ids"]=new object[]{Idt(bx,by),Idt(bx+3,by)}})),"504").Single(),504,1),"mark-delete-ok-absent-ignored");
        Check(!Has(Marks(Session(1,out _),"after-delete"),bx,by,"Enemy "+run,"Enemy") && Rows("SELECT count(*) FROM local_map_bookmarks WHERE character_id=1 AND x=$1 AND y=$2",bx,by)==0,"mark-deleted-after-restart");

        // F: local-idle-requests-v2 safety net catalog (LocalIdleCatalog.Data.cs, scripts/Build-IdleRequestCatalog.py).
        RunCatalog(protocol,s1,Req,Decode,apiMessages);

        // E: rule off keeps the historical behavior (no answer, BytesKvSet without reply).
        LocalClientRules.Idle=null;
        try
        {
            Check(s1.Reply(Req("ApiGetHallOfFameDetailReq",new(){["ServerId"]=1})) is null && s1.Reply(Req("ApiBoolSettingReq",new(){["Settings"]=Array.Empty<object>(),["DailyLogin"]=false})) is null,"rule-off-no-answer");
            Check(s1.Reply(Req("ApiBytesKvSet",new(){["Key"]="idle-check",["value"]=new byte[]{1}})) is {Length:0},"rule-off-bytes-kv-set-without-reply");
        }
        finally{LocalClientRules.Idle=idle;}
        Console.WriteLine("IDLE_REQUESTS_COMPONENT_CHECKS_PASSED="+_passed);
    }

    // message_pb.BoolSetting.SettingType of 1.1.12.20 (protocol-schema), and the client's reverse table type -> setting key
    // (GameSettingHandler main chunk, Lua lines 744-808). 40/45/46/58 exist in the enum but have no key.
    private static readonly int[] BoolSettingEnum=[..Enumerable.Range(1,43),..Enumerable.Range(45,23)];
    private static readonly HashSet<int> ClientKeyedTypes=[..Enumerable.Range(1,39),41,42,43,..Enumerable.Range(47,11),..Enumerable.Range(59,9)];
    // Proto 70 request: pairs over the six server-side settings (SETTING_AllianceRss 43, SETTING_ShowInNewsPaper 38,
    // SETTING_Equip_Autoupdate 65, SETTING_StrangerBlock 55, SETTING_CombatMarch_Radius 66, SETTING_CombatMarch_Backhome_HP 67).
    private static readonly int[] ServerSideTypes=[43,38,65,55,66,67];

    private static void RunBoolSettingSequence(LocalGatewayDispatcher s1,SessionFactory session,RequestFactory req,FrameDecoder decode,
        RowCounter rows,string connection)
    {
        using(var db=new NpgsqlConnection(connection)){db.Open();using var cmd=new NpgsqlCommand("DELETE FROM local_bool_settings WHERE character_id IN (1,2)",db);cmd.ExecuteNonQuery();}
        static Dictionary<string,object?> Setting(int type,int val)=>new(){["Type"]=type,["Val"]=val};
        static List<(int Type,int Val)> Entries(IReadOnlyDictionary<string,object?> f)=>f.GetValueOrDefault("Settings") is IEnumerable e and not string?
            e.Cast<IReadOnlyDictionary<string,object?>>().Select(s=>(Convert.ToInt32(s["Type"]),Convert.ToInt32(s["Val"]))).ToList():[];
        // Local client values (GetValue of the six keys): AllianceRss on (1), radius 2, back-home HP 30, others 0/1.
        var local=new Dictionary<int,int>{[43]=1,[38]=0,[65]=1,[55]=0,[66]=2,[67]=30};
        object[] GetReq()=>ServerSideTypes.Select(t=>(object)Setting(t,local[t])).ToArray();
        // Client callback 70/0 replayed: unmapped Type = SetValue(nil) crash; 43 inverted (Val==1 and 0 or 1);
        // 66 SetValue(Val), then Val/10000 when Val >= 10000.
        bool Same(Dictionary<int,int> d)=>d.Count==local.Count && d.All(kv=>local[kv.Key]==kv.Value);
        Dictionary<int,int> Apply(List<(int Type,int Val)> ack,string context)
        {
            var applied=new Dictionary<int,int>(local);
            foreach(var (type,val) in ack)
            {
                Check(ClientKeyedTypes.Contains(type),"bool-setting-ack-type-has-client-key "+context+" "+type);
                applied[type]=type==43?(val==1?0:1):type==66 && val>=10000?val/10000:val;
            }
            return applied;
        }

        // 1) Login, nothing stored: empty Ack (no echo of raw local values), the client keeps its settings.
        var first=Entries(decode(s1.Reply(req("ApiGetBoolSettingReq",new(){["Settings"]=GetReq()})),"8055-login").Single().Fields);
        Check(first.Count==0,"bool-setting-8055-nothing-stored-empty-ack");
        Check(Same(Apply(first,"login")),"bool-setting-8055-nothing-stored-local-values-kept");
        // 2) Daily sync (proto 26, DailyLogin=true): every enum type except the six, raw GetServerValue, 0 for unmapped types.
        var daily=BoolSettingEnum.Where(t=>!ServerSideTypes.Contains(t)).Select(t=>(object)Setting(t,t==14?2:t==23?1:0)).ToArray();
        Check(Comm(decode(s1.Reply(req("ApiBoolSettingReq",new(){["Settings"]=daily,["DailyLogin"]=true})),"8048-daily").Single(),8048,1),"bool-setting-daily-sync-commack-ok");
        Check(rows("SELECT count(*) FROM local_bool_settings WHERE character_id=1 AND setting_type IN (40,45,46,58)")==4,"bool-setting-daily-sync-stores-unmapped-types");
        // 3) SetValue of server-side keys -> SendSettingsToServer (proto 20, DailyLogin=false): AllianceRss off (43 sent inverted: 1),
        // radius 3 (66 sent x10000).
        Check(Comm(decode(s1.Reply(req("ApiBoolSettingReq",new(){["Settings"]=new object[]{Setting(43,1)},["DailyLogin"]=false})),"8048-rss").Single(),8048,1),"bool-setting-set-value-commack-ok");
        decode(s1.Reply(req("ApiBoolSettingReq",new(){["Settings"]=new object[]{Setting(66,30000)},["DailyLogin"]=false})),"8048-radius");
        var stamp=rows("SELECT updated_ms FROM local_bool_settings WHERE character_id=1 AND setting_type=66");Thread.Sleep(5);
        decode(s1.Reply(req("ApiBoolSettingReq",new(){["Settings"]=new object[]{Setting(66,30000)},["DailyLogin"]=false})),"8048-repeat");
        Check(rows("SELECT updated_ms FROM local_bool_settings WHERE character_id=1 AND setting_type=66")==stamp,"bool-setting-unchanged-not-rewritten");
        // Legacy junk of older builds (type outside the enum) must not be delivered either.
        using(var db=new NpgsqlConnection(connection)){db.Open();using var cmd=new NpgsqlCommand("INSERT INTO local_bool_settings VALUES(1,999,1,0),(1,44,1,0)",db);cmd.ExecuteNonQuery();}
        // 4) After a server restart the client asks again (the crashing call): only requested, mapped, stored types.
        var again=Entries(decode(session(1,out _).Reply(req("ApiGetBoolSettingReq",new(){["Settings"]=GetReq()})),"8055-restart").Single().Fields);
        Check(again.SequenceEqual([(43,1),(66,30000)]),"bool-setting-8055-only-requested-stored-in-request-order");
        Check(again.All(e=>ServerSideTypes.Contains(e.Type)) && !again.Any(e=>e.Type is 40 or 45 or 46 or 58 or 44 or 999 or 14 or 23),"bool-setting-8055-no-unrequested-or-unmapped-types");
        var applied=Apply(again,"restart");
        Check(applied[43]==0 && applied[66]==3 && applied[38]==0 && applied[67]==30,"bool-setting-8055-client-applies-stored-values");
        // 5) Round trip with the client's own conversion: the same call again does not flip AllianceRss.
        foreach(var (k,v) in applied)local[k]=v;
        var stable=Entries(decode(s1.Reply(req("ApiGetBoolSettingReq",new(){["Settings"]=GetReq()})),"8055-repeat").Single().Fields);
        Check(Same(Apply(stable,"repeat")),"bool-setting-8055-repeated-call-stable");
        // 6) Toggle back and a foreign request: duplicates once, unmapped requested types never.
        decode(s1.Reply(req("ApiBoolSettingReq",new(){["Settings"]=new object[]{Setting(43,0)},["DailyLogin"]=false})),"8048-toggle");
        var odd=Entries(decode(session(1,out _).Reply(req("ApiGetBoolSettingReq",new(){["Settings"]=new object[]{Setting(43,1),Setting(43,1),Setting(40,0),Setting(14,0)}})),"8055-odd").Single().Fields);
        Check(odd.SequenceEqual([(43,0),(14,2)]),"bool-setting-8055-toggle-persisted-dedup-unmapped-filtered");
        Check(LocalGatewayDispatcher.ClientBoolSettingTypes.SetEquals(ClientKeyedTypes),"bool-setting-server-client-key-table-matches");
        // 7) Per character.
        var other=Entries(decode(session(2,out _).Reply(req("ApiGetBoolSettingReq",new(){["Settings"]=GetReq()})),"8055-c2").Single().Fields);
        Check(other.Count==0 && rows("SELECT count(*) FROM local_bool_settings WHERE character_id=2")==0,"bool-settings-per-character");
    }
    // local-idle-requests-v2: every catalogued request yields exactly the frame the catalog names, encodable by the protocol
    // encoder and carrying every schema-required field; implemented requests are never in the catalog and no earlier wire
    // or the dispatcher claims a catalogued one; "not open" CommAcks fall back to OK while the client may still be loading.
    private static void RunCatalog(VersionedProtocolAdapter protocol,LocalGatewayDispatcher dispatcher,RequestFactory req,FrameDecoder decode,
        Dictionary<string,string?> apiMessages)
    {
        var entries=LocalIdleCatalog.Entries;
        // The catalog shrinks whenever a feature answers a request itself (feature/rest-b12-b15: 1398 entries).
        Check(LocalIdleCatalog.Revision=="local-idle-requests-v2" && entries.Count>=1300,"catalog-v2-loaded "+entries.Count);
        Check(LocalIdleCatalog.Enabled,"catalog-enabled-in-checked-config");
        using(var on=JsonDocument.Parse("{\"idleRequests\":{\"enabled\":true,\"catalog\":true}}"))Check(LocalIdleCatalog.ParseSwitch(on.RootElement),"catalog-switch-on");
        using(var off=JsonDocument.Parse("{\"idleRequests\":{\"enabled\":true}}"))Check(!LocalIdleCatalog.ParseSwitch(off.RootElement),"catalog-switch-default-off");
        using(var dis=JsonDocument.Parse("{\"idleRequests\":{\"enabled\":false,\"catalog\":true}}"))Check(!LocalIdleCatalog.ParseSwitch(dis.RootElement),"catalog-switch-needs-idle-requests");
        var modes=entries.Values.GroupBy(e=>e.Mode).ToDictionary(g=>g.Key,g=>g.Count());
        Console.WriteLine("IDLE_CATALOG_ENTRIES "+string.Join(" ",modes.OrderBy(m=>m.Key).Select(m=>m.Key+"="+m.Value)));

        // Implemented wins: v1 answers and other features' requests are not catalogued; nothing earlier claims a catalogued request.
        Check(Covered.All(c=>!entries.ContainsKey(c.Req)) && NotCovered.All(r=>!entries.ContainsKey(r)),"catalog-excludes-v1-and-other-branch-requests");
        string[] implemented=["ApiLoginReq","ApiHeroListReq","ApiDispatchTroopReq","ApiQuestListReq","ApiAllianceAlertReq","ApiCheckReachReq",
            "ApiRankTopReq","ApiLoginPhaseEndReq","ApiMarkListReq","ApiBoolSettingReq","ApiEnterWorldMapReq","ApiPlayerInfoReq"];
        Check(implemented.All(r=>apiMessages.ContainsKey(r) && !entries.ContainsKey(r)),"catalog-excludes-implemented-requests");
        var claimed=new List<string>();var failures=new List<string>();
        var session=LocalIdleCatalog.Open(protocol)??throw new InvalidOperationException("catalog session");
        var loadingSession=LocalIdleCatalog.Open(protocol)!;
        var t0=DateTimeOffset.UtcNow;
        session.Reply(new VersionedProtocolAdapter.GatewayFrame(protocol.ApiId("ApiLoginPhaseEndReq"),"ApiLoginPhaseEndReq",new Dictionary<string,object?>()),t0);
        var later=t0+LocalIdleCatalog.LoadingGrace+TimeSpan.FromSeconds(1);
        int acks=0,comms=0,nones=0,okDuringLoading=0,maxBytes=0;
        foreach(var e in entries.Values.OrderBy(e=>e.Request,StringComparer.Ordinal))
        {
            if(!apiMessages.ContainsKey(e.Request)){failures.Add(e.Request+": not in schema");continue;}
            var id=protocol.ApiId(e.Request);
            if(LocalMailWire.Handles(id) || LocalEventWire.Handles(id) || LocalHospitalWire.Handles(id) || LocalCombatWire.Handles(id) || LocalPvpWire.Handles(id) ||
               LocalMarchWire.Handles(id) || WorldMapSession.Handles(id) || LocalQuestWire.Handles(e.Request) || LocalFteWire.Handles(e.Request))claimed.Add(e.Request+" (wire)");
            var frame=req(e.Request);
            byte[]? fromDispatcher;
            try{fromDispatcher=dispatcher.Reply(frame);}catch(Exception error){fromDispatcher=[];failures.Add(e.Request+": dispatcher threw "+error.GetType().Name);}
            if(fromDispatcher is not null)claimed.Add(e.Request+" (dispatcher)");
            var bytes=session.Reply(frame,later);
            if(e.Mode=="none"){if(bytes is not null)failures.Add(e.Request+": none answered");nones++;continue;}
            if(bytes is null){failures.Add(e.Request+": no answer");continue;}
            maxBytes=Math.Max(maxBytes,bytes.Length);
            List<Decoded> frames;
            try{frames=decode(bytes,"catalog "+e.Request);}catch(Exception error){failures.Add(e.Request+": "+error.Message);continue;}
            if(frames.Count!=1){failures.Add(e.Request+": "+frames.Count+" frames");continue;}
            var d=frames[0];
            if(e.Mode=="ack")
            {
                acks++;
                if(d.Name!=e.Reply)failures.Add(e.Request+": answered "+d.Name+" instead of "+e.Reply);
                var code=d.Fields.GetValueOrDefault("Code")??d.Fields.GetValueOrDefault("code");
                if(e.Code is { } want && !(code is int got && got==want))failures.Add(e.Request+": Code "+code+" instead of "+want);
            }
            else
            {
                comms++;
                if(!Comm(d,id,e.Code??1))failures.Add(e.Request+": CommAck "+d.Fields.GetValueOrDefault("Api")+"/"+d.Fields.GetValueOrDefault("Code"));
                // Before ApiLoginPhaseEndReq (+grace) a "not open" code would open PopupDisconnect: okSafe entries answer OK.
                var early=decode(loadingSession.Reply(frame,t0),"catalog-loading "+e.Request).Single();
                var expectEarly=e.Code is { } c && c!=1 && e.OkSafe?1:e.Code??1;
                if(!Comm(early,id,expectEarly))failures.Add(e.Request+": loading CommAck code "+early.Fields.GetValueOrDefault("Code"));
                if(expectEarly==1 && e.Code!=1)okDuringLoading++;
            }
        }
        foreach(var f in failures.Take(40))Console.WriteLine("IDLE_CATALOG_FAILURE "+f);
        Check(claimed.Count==0,"catalog-requests-not-claimed-by-wires-or-dispatcher "+string.Join(",",claimed.Take(10)));
        Check(failures.Count==0,"catalog-every-request-answers-its-encodable-frame-with-required-fields acks="+acks+" comm="+comms+" none="+nones+" maxBytes="+maxBytes);
        Check(acks+comms+nones==entries.Count && okDuringLoading>0,"catalog-loading-window-ok-codes "+okDuringLoading);
        Check(session.Answered==acks+comms,"catalog-session-counts-answers");
        // Rule off: no session, the socket keeps the historical behavior (no answer).
        var enabled=LocalIdleCatalog.Enabled;
        try{LocalIdleCatalog.Enabled=false;Check(LocalIdleCatalog.Open(protocol) is null,"catalog-off-no-session");}
        finally{LocalIdleCatalog.Enabled=enabled;}
    }

    private delegate LocalGatewayDispatcher SessionFactory(long character,out PostgresNativeGameStore store);
    private delegate VersionedProtocolAdapter.GatewayFrame RequestFactory(string api,Dictionary<string,object?>? fields=null);
    private delegate List<Decoded> FrameDecoder(byte[]? bytes,string context);
    private delegate long RowCounter(string sql,params object[] values);
    private static bool Comm(Decoded d,int api,int code)=>d.Name=="ApiCommAck" && d.Fields["Api"] is int a && a==api && d.Fields["Code"] is int c && c==code;

    // Schema-required fields (recursive), as in RallyReachComponentChecks.
    private sealed class Required
    {
        private readonly Dictionary<string,List<(string Name,string Type,string Label)>> _messages=new(StringComparer.Ordinal);
        public static Required Load(string path,out Dictionary<string,string?> apiMessages)
        {
            var r=new Required();
            using var doc=JsonDocument.Parse(File.ReadAllBytes(path));
            foreach(var m in doc.RootElement.GetProperty("messages").EnumerateObject())
                r._messages[m.Name]=m.Value.EnumerateArray().Select(f=>(f.GetProperty("name").GetString()!,f.GetProperty("type").GetString()!,f.GetProperty("label").GetString()!)).ToList();
            apiMessages=doc.RootElement.GetProperty("apiMessages").EnumerateObject().ToDictionary(p=>p.Name,p=>p.Value.ValueKind==JsonValueKind.String?p.Value.GetString():null);
            return r;
        }
        public List<string> Missing(string message,IReadOnlyDictionary<string,object?> values,string prefix="")
        {
            var missing=new List<string>();
            if(!_messages.TryGetValue(message,out var fields))return missing;
            foreach(var (name,type,label) in fields)
            {
                var present=values.TryGetValue(name,out var v) && v is not null;
                if(label=="required" && !present){missing.Add(prefix+name);continue;}
                if(!present || !type.StartsWith('.') || !_messages.ContainsKey(type[1..]))continue;
                if(v is IReadOnlyDictionary<string,object?> one)missing.AddRange(Missing(type[1..],one,prefix+name+"."));
                else if(v is IEnumerable many and not string)
                    foreach(var item in many.OfType<IReadOnlyDictionary<string,object?>>())missing.AddRange(Missing(type[1..],item,prefix+name+"[]."));
            }
            return missing;
        }
    }
}
