using System.Collections;

// Own rule local-idle-requests-v1 (docs/local-rules/idle-requests.md). Requests of the original
// 1.1.12.20 client for features this server does not run (or only stores). Without any answer the
// client logs "msg timeout", keeps the request pending (HasRequest blocks the next one) and drops the
// connection once nothing else arrives for 20 s (OnNetFailed NetErrorCode_MsgTimeOut).
// Every answer is the typed Ack the client's SendRequest waits for (expectedApi in the Lua send site)
// or, for send sites without expectedApi, the CommAck(api,OK) that NetMessageMgr.DispatchAck matches
// by CommAck.Api. Contents are empty / "not active"; only the bool settings and the map bookmarks are
// stored per character. Null: rule off or request not covered (historical behavior unchanged).
public sealed partial class LocalGatewayDispatcher
{
    private const int DMAllianceBattleNotOpen=3054,CBTRebateAlreadyGot=9262; // .ErrorCode
    private static readonly object[] None=[];

    private byte[]? IdleRequestReply(VersionedProtocolAdapter.GatewayFrame request)
    {
        if(LocalClientRules.Idle is not { } idle || request.ApiName is not { } api)return null;
        var f=request.Fields??new Dictionary<string,object?>();
        var actor=store as PostgresNativeGameStore;
        switch(api)
        {
            // --- Stored per character ---------------------------------------------------------
            case "ApiBoolSettingReq" when actor is not null: // GameSettingHandler protos 20/21/26/27, no expectedApi
                actor.SaveBoolSettings(BoolSettings(f));
                return CommonReply(request,SuccessCode);
            case "ApiGetBoolSettingReq" when actor is not null: // proto 70 (GetGameSettingFromServer): applies every Ack entry via SetValue
                return Idle("ApiGetBoolSettingAck",("Settings",BoolSettingAnswer(BoolSettings(f),actor.BoolSettings())
                    .Select(s=>(object)D(("Type",s.Type),("Val",s.Value))).ToArray()));
            case "ApiMarkListReq" when actor is not null: // BookmarkHandler proto 0/1: Limit is the client's MaxCount
                return Idle("ApiMarkListAck",("List",actor.Bookmarks().Select(b=>(object)D(
                    ("Idt",D(("GsId",b.GsId),("X",b.X),("Y",b.Y))),("Comment",b.Comment),("Tag",b.Tag))).ToArray()),("Limit",idle.BookmarkLimit));
            case "ApiMarkAddReq" when actor is not null: // proto 4/5: CommAck, OK adds the local entry
            {
                if(Mark(f.GetValueOrDefault("Idt")) is not { } at || !MarkText(f,idle,out var comment,out var tag))return CommonReply(request,4);
                return CommonReply(request,actor.AddBookmark(at.GsId,at.X,at.Y,comment,tag,idle.BookmarkLimit));
            }
            case "ApiMarkEditReq" when actor is not null: // proto 6/0
            {
                if(Mark(f.GetValueOrDefault("Idt")) is not { } at || !MarkText(f,idle,out var comment,out var tag))return CommonReply(request,4);
                return CommonReply(request,actor.EditBookmark(at.GsId,at.X,at.Y,comment,tag));
            }
            case "ApiMarkDelReq" when actor is not null: // proto 10: removes locally, CommAck only completes the request
            {
                var ids=Items(f.GetValueOrDefault("Ids")).Select(Mark).ToArray();
                if(ids.Any(i=>i is null))return CommonReply(request,4);
                actor.DeleteBookmarks(ids.Select(i=>i!.Value).ToArray());
                return CommonReply(request,SuccessCode);
            }

            // --- No expectedApi: CommAck(api,OK), with the empty state notification where one exists ---
            // Base info of the league / invitation league (AsBattleFieldLeagueHandler proto 9/0, GVGLeagueInvitationHandler 33/0),
            // sent after the agenda Ack: no expectedApi; for DMAllianceBattleNotOpen the callback returns "handled" (no error tip).
            case "ApiLeagueBaseInfoReq" or "ApiInviteBaseInfoReq": return CommonReply(request,DMAllianceBattleNotOpen);
            // feature/endgame answers these first when its switches are on (LocalEndgameWire before the dispatcher);
            // with endgame off: StrategicMapHandler 11/0 (empty lists), BulletScreenDataHandler 13/0 (no ban),
            // ImmigrateHandler 82/0 (CommAck OK, as LocalEndgameWire: no discount event).
            case "ApiWorldStrongholdListReq": return Idle("ApiWorldStrongholdListAck",("List",None),("ABList",None));
            case "ApiBulletInfoReq": return Idle("ApiBulletInfoAck",("BanEndTm",0L),("ForbidMemList",Array.Empty<long>()),("ForbidEndTm",0L));
            case "ApiTradeImmigrationDiscountReq": return CommonReply(request,SuccessCode);
            // Strategic view / server-map button, same empty shapes as LocalEndgameWire.SideApis (HotBattleAck opens the list).
            case "ApiHotBattleReq": return Idle("ApiHotBattleAck",("List",None));
            case "ApiWorldAsBuildingListReq": return Idle("ApiWorldAsBuildingListAck",("Buildings",None));
            case "ApiKVKTaskVillageInfoReq": return Idle("ApiKVKTaskVillageInfoAck",("VInfos",None));
            case "ApiSecondPasswordMailReq": // SecondPwdHandler proto 5 (MailHandler login): no second password set
                return CommonReply(request,SuccessCode);
            // EvolutionHandler proto 2/0 only completes on the CommAck. No KingdomEvolutionNtf: its handler (proto 7) would
            // replace the kingdom milestone state (Notify, SetEvolutionReady, ScoutHandler.CheckOpenAllScout).
            case "ApiKingdomEvolutionReq": return CommonReply(request,SuccessCode);
            case "ApiCampaignListReq": // SandBoxHudHandler proto 0: no campaigns
                return Then(Idle("ApiCampaignListNtf",("List",None),("JoinList",Array.Empty<long>())),request);
            case "ApiBattleMenuReq": // GVGEntranceHandler protos 0/1: no battle entrance offered
                return Then(Idle("ApiBattleMenuNtf",("Battle",None)),request);

            // --- Typed Acks, empty or "not open" ------------------------------------------------
            case "ApiGetHallOfFameDetailReq": return Idle("ApiGetHallOfFameDetailAck",("Histories",None));
            case "ApiContestDetailReq": // ExaminationV2Handler protos 1/9: Closed=true stops paper, history and timers
                return Idle("ApiContestDetailAck",("Closed",true),("DayTS",0L),("EnableSupper",false),("EnableFinal",false),("RecoverSupGet",0),
                    ("Daily",Paper(1)),("Supper",Paper(2)),("Final",Paper(3)),("MDays",None),("WDays",None),("TestStartTS",0L),("TestEndTS",0L));
            case "ApiGetGrandPrixMatchReq": return Idle("ApiGetGrandPrixMatchAck",("Matches",None),("Round",0),("RoundCfg",None),("Episode",0),("Groups",None),("ShowTeams",None));
            case "ApiCBTPeakRewardReq": // RewardHandler proto 38: only CBTRebateAlreadyGot sets kNoRewards (OK would show the CBT reward button)
                return Idle("ApiCBTPeakRewardAck",("Code",CBTRebateAlreadyGot));
            case "ApiSilverEgyptInfoReq": // AsBattleFieldSilverHandler proto 15: Info.Code DMAllianceBattleNotOpen = PROGRESS_DONTOPEN
                return Idle("ApiSilverEgyptInfoAck",("Code",SuccessCode),("Info",D(("StartTime",0L),("EndTime",0L),("EnrollInfo",None),("Room",None),
                    ("Code",DMAllianceBattleNotOpen),("Status",0),("BattleCfg",None),("EnrollStTm",0L),("EnrollEndTm",0L),("WarStTm",0L),("WarEndTm",0L))));
            case "ApiSilverEgyptMemberInfoListReq": return Idle("ApiSilverEgyptMemberInfoListAck",("code",SuccessCode),("Members",None),("DisablePlyIds",Array.Empty<long>()));
            case "ApiInviteAgendaReq": // GVGLeagueInvitationHandler proto 33/0 handles DMAllianceBattleNotOpen
                return Idle("ApiInviteAgendaAck",("Code",DMAllianceBattleNotOpen),("LeagueAgenda",None));
            case "ApiLeagueAgendaReq": // AsBattleFieldLeagueHandler proto 9/0 handles DMAllianceBattleNotOpen
                return Idle("ApiLeagueAgendaAck",("Code",DMAllianceBattleNotOpen),("LeagueAgenda",None));
            // AsBattleFieldCustomHandler proto 6/0: only Code==OK reaches HandleEgyptInfo(Info), which indexes Info.RoomInfo
            // (lua:477, force exit with an empty Info). Code != OK leaves the callback without touching any field.
            case "ApiDiyEgyptInfoReq": return Idle("ApiDiyEgyptInfoAck",("Code",DMAllianceBattleNotOpen));
            case "ApiGetScenarioShopReq": return Idle("ApiGetScenarioShopAck",("RefreshTimes",0),("RefreshTimeMax",0),("RefreshCost",0L),("Items",None));
            case "ApiCreditScoreGetInfoReq": // ReputationHandler proto 1; reputation_points_level: 81..100 = level 1, no penalty
                return Idle("ApiCreditScoreGetInfoAck",("Code",SuccessCode),("Score",100),("Level",1),("History",None),("MonthlyCanClaim",false));
            case "ApiUserSpaceQueryAppointmentReq": // HeroHandler proto 268: commander space without heroes
            {
                var player=Long(f,"PlayerId");
                // UIObjectPlayerInfoCommanderPage.FillItem (lua:148) indexes Datas.slotMap[i] for every commanderSpace_data row
                // (7 slots); HeroHandler proto 268/0 builds slotMap only from Slots, so an empty list crashed the client (also on
                // main 47b9424, coordinator test restb-002). Every slot is sent locked (SlotState 0: "unlocks at UnlockPower"),
                // because commander appointments are not implemented (feature/rest-b12-b15).
                return Idle("ApiUserSpaceQueryAppointmentAck",("Name",PlayerName(actor,player)),("Avatar",LocalAvatar.Of(player-1_000_000,"1")),("AllianceName",""),("AuthLevel",0),("HeroCount",0),
                    ("Slots",Enumerable.Range(1,CommanderSpaceSlots).Select(s=>(object)new Dictionary<string,object?>{["Slot"]=s,["SlotState"]=0}).ToArray()));
            }
            case "ApiUserSpaceQueryPhotoReq": // AvatarHandler proto 29: no photos
            {
                var player=Long(f,"PlayerId");
                return Idle("ApiUserSpaceQueryPhotoAck",("Name",PlayerName(actor,player)),("Avatar",LocalAvatar.Of(player-1_000_000,"1")),("AllianceName",""),("AuthLevel",0),("PhotoCount",0),("Photos",None));
            }
            case "ApiTravelGetInfoReq": // FormationVisitHeroHandler proto 2: TravelUnlocked=false (isFormationVisitOpen)
                return Idle("ApiTravelGetInfoAck",("HeroList",Array.Empty<int>()),("ParterHeroId",0),("TravelTimeCur",0),("HistoryList",None),("LuckyGroupId",0),
                    ("GemTravelTimeCur",0),("TravelTimeMax",0),("TravelUnlocked",false),("LuckyNum",0));
            case "ApiStrategyCanyonAltarReq": return Idle("ApiStrategyCanyonAltarAck",("Altars",None),("Mines",None));
            case "ApiAllianceBuildingListReq": // AllianceBuildHandler proto 50: no alliance buildings
                return Idle("ApiAllianceBuildingListAck",("FlagNum",0),("VeinNum",0),("VeinResSpeed",None),("BuildingList",None),("FortressNum",0),
                    ("SubFortressNum",0),("FlagTotalNum",0),("BuildingCnts",None));
            case "ApiAsMineListReq": return Idle("ApiAsMineListAck",("List",None));
            case "ApiTerritoryFlagListReq": return Idle("ApiTerritoryFlagListAck",("List",None));
            case "ApiStrongholdListReq": return Idle("ApiStrongholdListAck",("List",None),("HistoryList",None));
            case "ApiAsScheduleReq": return Idle("ApiAsScheduleAck",("Schedule",None));
            case "ApiAsHonorReq": return Idle("ApiAsHonorAck",("EgyptHonors",None),("KVKHonors",None),("Code",SuccessCode));
            case "ApiAsArmoryInfoReq": // AllianceArmoryHandler proto 5: IsOpen=false, empty armory
                return Idle("ApiAsArmoryInfoAck",("Code",SuccessCode),("Armory",D(("Res",None),("GiftCoin",0L),("Tasks",None))),("IsOpen",false),
                    ("ShopType",0),("CfgKeys",None),("TaskRewardAccum",None));
            case "ApiTruckEscortAsSelfInfoReq": // TruckEscortHandler proto 50: no alliance truck
                return Idle("ApiTruckEscortAsSelfInfoAck",("DailyFreeCnt",0),("DailyPayCnt",0),("DailyUsedCnt",0),("KvkStatus",0),("NeedMemberNum",0),("NeedAsRank",0),("MemberNum",0));
            case "ApiFfGetSeaBattleInfoReq": // Battle5V5Handler proto 118: no team, no room, no season
                return Idle("ApiFfGetSeaBattleInfoAck",("Rewards",Array.Empty<int>()),("WinCnt",0),("HistoryFight",0),("Maintenance",None),("Heros",Array.Empty<int>()),
                    ("BlockCnt",0),("WeekRewardCnt",0),("MaxWeekRewardCnt",0),("SeasonTaskPoints",0),("SeasonTaskRewards",Array.Empty<int>()));
            case "ApiSkinMallShopReq": return Idle("ApiSkinMallShopAck",("Items",None));
            case "ApiFBBaseInfoReq": // RushServerBaseInfoHandler proto 2/3: no season, no pending retry timer
                return Idle("ApiFBBaseInfoAck",("Code",SuccessCode),("Seasons",None));
            case "ApiGetSelfGiftCreditOrdersReq": return Idle("ApiGetSelfGiftCreditOrdersAck",("SelfSends",None),("SelfReceives",None));
            case "ApiHeroAssistQueryReq": return Idle("ApiHeroAssistQueryAck",("CurStage",0));
            case "ApiResetHeroDetailReq": // ResetHeroHandler/SeasonHeroResetHandler: no reset period (EndS 0)
                return Idle("ApiResetHeroDetailAck",("EndS",0L),("Loots",None),("HeroIds",Array.Empty<int>()),("StartS",0L),("Typ",(int)Long(f,"Typ")),
                    ("BeforeSkill",None),("AfterSkill",None));
            // LeaderboardHandler proto 2 parses Lists[i].SelfItem.Value for every brief; without a ranking there is no brief.
            case "ApiRankTopReq": return Idle("ApiRankTopAck",("Lists",None));
        }
        return null;
    }

    private byte[] Idle(string ack,params (string K,object? V)[] fields)=>protocol.Frame(ack,D(fields));
    private byte[] Then(byte[] state,VersionedProtocolAdapter.GatewayFrame request)=>state.Concat(CommonReply(request,SuccessCode)).ToArray();
    private static Dictionary<string,object?> D(params (string K,object? V)[] fields)=>fields.ToDictionary(x=>x.K,x=>x.V);
    private static Dictionary<string,object?> Paper(int type)=>D(("Questions",None),("PaperType",type),("StartTS",0L),("EndTS",0L),("HelpCredit",0),("RecoverCredit",0));
    private static IEnumerable<object?> Items(object? value)=>value is IEnumerable items and not string and not byte[]?items.Cast<object?>():[];
    private static long Long(IReadOnlyDictionary<string,object?> f,string key)=>f.GetValueOrDefault(key) is { } v and not string and not IEnumerable?Convert.ToInt64(v):0;

    // Original commanderSpace_data (1.1.12.20): 7 commander-space slots (Type 1..7, UnlockPower 80 000 .. 20 000 000).
    public const int CommanderSpaceSlots=7;
    private string PlayerName(PostgresNativeGameStore? actor,long player)=>
        actor?.CharacterName(player) ?? (player==NativePlayerId?NativeNickname:"");

    // message_pb.BoolSetting types that GameSettingHandler can map back to a setting key (reverse table of the main chunk,
    // Lua lines 744-808, upvalue of the proto 70/0 callback). Missing on purpose in the client: ResAccept 40,
    // IsAsApplyInformOn 45, ApplyPowerLimit 46, Im 58. The callback calls SetValue(map[Type],...) for every Ack entry;
    // an unmapped Type is SetValue(nil) -> "GameSettingHandler.lua:456: table index is nil" (tempSettings[nil]=nil).
    public static readonly IReadOnlySet<int> ClientBoolSettingTypes=new HashSet<int>(
        Enumerable.Range(1,39).Concat([41,42,43]).Concat(Enumerable.Range(47,11)).Concat(Enumerable.Range(59,9)));

    // Answer of 8055: only the types the client asked for (proto 70 sends exactly its six server-side settings 43/38/65/55/66/67)
    // and can map, each once, in request order, with the value stored from 8048. That value is in the 8048 representation
    // (proto 20: CarriageTransportDisable inverted, AggressiveMoveGuardRadius x10000) which the callback converts back.
    // A requested type without a stored value is left out (client keeps its own value): the request carries the raw local
    // value, an echo would invert CarriageTransportDisable on every call. Stored types the client did not request (the daily
    // 8048 of protos 26/27 sends every enum type, raw, 40/45/46/58 included) are never returned.
    public static List<(int Type,int Value)> BoolSettingAnswer(IEnumerable<(int Type,int Value)> requested,IReadOnlyDictionary<int,int> stored)
    {
        var answer=new List<(int Type,int Value)>();var seen=new HashSet<int>();
        foreach(var (type,_) in requested)
            if(ClientBoolSettingTypes.Contains(type) && seen.Add(type) && stored.TryGetValue(type,out var value))answer.Add((type,value));
        return answer;
    }

    private static List<(int Type,int Value)> BoolSettings(IReadOnlyDictionary<string,object?> f)=>
        Items(f.GetValueOrDefault("Settings")).OfType<IReadOnlyDictionary<string,object?>>()
            .Where(s=>s.ContainsKey("Type") && s.ContainsKey("Val")).Select(s=>((int)Long(s,"Type"),(int)Long(s,"Val"))).ToList();

    private static (int GsId,double X,double Y)? Mark(object? idt)
    {
        if(idt is not IReadOnlyDictionary<string,object?> m || m.GetValueOrDefault("X") is not { } x || m.GetValueOrDefault("Y") is not { } y)return null;
        var (px,py)=(Convert.ToDouble(x),Convert.ToDouble(y));
        return double.IsFinite(px) && double.IsFinite(py)?((int)Long(m,"GsId"),px,py):null;
    }

    private static bool MarkText(IReadOnlyDictionary<string,object?> f,LocalIdleRequestSettings idle,out string comment,out string tag)
    {
        comment=f.GetValueOrDefault("Comment") as string??"";tag=f.GetValueOrDefault("Tag") as string??"";
        return comment.Length<=idle.MaxTextChars && tag.Length<=idle.MaxTextChars;
    }
}
