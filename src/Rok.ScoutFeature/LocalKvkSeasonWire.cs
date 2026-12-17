using System.Collections;
using System.Globalization;
using System.Text.Json;
using Rok.Persistence;

// local-kvk-season-v1 wire (docs/local-rules/endgame.md "KvK-Saison"): KvK event pages (alliance/kingdom honour rankings,
// season tasks, season shop), season review, LLM info, KvK rank info, garrison details, cross-session pushes (endgame tick).
// Client contracts: KVKEventMainpage (LaunchLeaderboards p24: RankPlayer/RankAlliance/RankCountry by UIType),
// UIObjectKVKEventMainpage_killEnemy (UIType KVKKe_Event_Kill), UIObjectAllUIEventMainPage_EXCHANGE (1205),
// KvkSeasonReviewHandler (3370-3376), SeasonRegisterHandler (3328 -> 3329 Stage 0 = "End"), UIObjectAlliReinforceMainPage (1198).
public sealed partial class LocalEndgameWire
{
    public const string AllianceKeyPrefix="As:KvkHonor:";  // SelfId rule: "as" -> AllianceId
    public const string KingdomKeyPrefix="Ks:KvkHonor:";   // SelfId rule: "ks" -> CountryId
    private const string KvkEventPrefix="local-kvk-";
    private const string ShopEventPrefix="local-kvk-shop-";
    private const string TasksEventPrefix="local-kvk-tasks-";
    private LocalKvkSeasonSettings? Core=>store.SeasonOn?store.SeasonCore:null;
    private static string S(long v)=>v.ToString(CultureInfo.InvariantCulture);
    private static object[] LootList(IEnumerable<LocalMailLoot> loots)=>loots.Select(l=>(object)new Dictionary<string,object?>{["Type"]=l.Type,["SubType"]=l.SubType,["Value"]=l.Value}).ToArray();
    private static object[] RewardRows(LocalKvkReward[] rewards)=>rewards.Select(r=>(object)new Dictionary<string,object?>{["From"]=r.RankFrom,["To"]=r.RankTo,["LC_Title"]="",
        ["LC_Title_Params"]="",["Loots"]=LootList(r.Coins>0?r.Loots.Append(new LocalMailLoot(2,LocalEndgameStore.KvkCoinItem,r.Coins)):r.Loots)}).ToArray();
    private Dictionary<string,object?> KvkConst(int id,string main,string info)=>new()
    {
        ["ID"]=id,["Sort"]=0,["HQLevel"]=1,["TopBackground"]="img_EventBannerMax1",["SideBarIcon"]="img_iconEventSubject79",["MainName"]=main,["SideBarName"]=main,
        ["CalenderDesc"]=main,["SubName"]="x",["PreviewText"]=info,["Info"]=info,["MainNameColor"]="FFFFFF",["SubNameColor"]="000000",["TaskCntLoot"]="[]",["DailyRefresh"]=0,
        ["CloseText"]="",["ShowItem"]="",["RankShowItem"]="",["LeaderboardRewardDesc"]=""
    };
    private Dictionary<string,object?> LostLandEvent(LocalEndgameStore.KvkSeason s,string id,string name,string uiType,int constId,string main,string info,int targetServer)
    {
        var open=s.OpenMs/1000;var close=Math.Max(open+1,s.CloseMs/1000);
        return new()
        {
            ["ID"]=id,["Episode"]=s.Season,["EventName"]=name,["UIType"]=uiType,["TimeSpan"]=1440L,["PreShowTime"]=open,["OpenTime"]=open,["EndTime"]=close,["CloseTime"]=close,
            ["TaskHidden"]=false,["Subject"]="player",["TargetServerId"]=targetServer,["Const"]=KvkConst(constId,main,info)
        };
    }
    // ---- alliance / kingdom honour rankings (LostLandAchievement tab, leaderboard mode) ----------------------
    public Dictionary<string,object?>? AllianceEvent(long me)
    {
        if(Core is null || HonorEvent(me) is null || store.Season() is not { } s)return null;
        var e=LostLandEvent(s,KvkEventPrefix+"alliance-"+s.Season,"LocalKvkAllianceHonor","UnionAchievement",990903,"LC_KINGDOMWAR_EVENT_LEADERBOARD_GLORY2","LC_KINGDOMWAR_EVENT_LEADERBOARD_GLORY_TIPS_A",s.Id);
        e["RankAlliance"]=new Dictionary<string,object?>{["SubjectType"]=2,["RankKey"]=AllianceKeyPrefix+S(s.Id),["Rewards"]=RewardRows(Core.AllianceRewards)};
        e["Tasks"]=Array.Empty<object>();
        return e;
    }
    public Dictionary<string,object?>? KingdomEvent(long me)
    {
        if(Core is null || HonorEvent(me) is null || store.Season() is not { } s)return null;
        var e=LostLandEvent(s,KvkEventPrefix+"kingdom-"+s.Season,"LocalKvkKingdomHonor","KingdomAchievement",990904,"LC_KINGDOMWAR_EVENT_LEADERBOARD_GLORY1","LC_KINGDOMWAR_EVENT_LEADERBOARD_GLORY_TIPS_K",s.Id);
        e["RankCountry"]=new Dictionary<string,object?>{["SubjectType"]=3,["RankKey"]=KingdomKeyPrefix+S(s.Id),["Rewards"]=RewardRows(Core.KingdomRewards)};
        e["Tasks"]=Array.Empty<object>();
        return e;
    }
    // ---- season tasks (UIObjectKVKEventMainpage_killEnemy, LostLand tab "Events") -----------------------------
    // LC_Title_Params "[a,b,c]" -> {p1},{p2},{p3} (client: sub(2,-2), split by comma, tonumber).
    private static (string Title,string Params) TaskTitle(LocalKvkTask t)=>t.Kind switch
    {
        "honor"=>("LC_KINGDOMWAR_EVENT_ACHIEVEMENT_P_3","["+S(t.Goal)+"]"),
        "capture"=>("LC_KINGDOMWAR_EVENT_ACHIEVEMENT_A_8","["+S(t.Goal)+"]"),
        "barbarian"=>("LC_QUEST_DESC_1","[0,0,"+S(t.Goal)+"]"),
        _=>("LC_KINGDOMWAR_EVENT_ACHIEVEMENT_P_3","["+S(t.Goal)+"]")
    };
    public Dictionary<string,object?>? TasksEvent(long me)
    {
        if(Core is not {Tasks.Length:>0} c || HonorEvent(me) is null || store.Season() is not { } s)return null;
        var e=LostLandEvent(s,TasksEventPrefix+s.Season,"LocalKvkSeasonTasks","KVKKe_Event_Kill",990905,"LC_EVENT_KVKACTIVITY_KILLENEMY_TITLE","LC_KINGDOMWAR_EVENT_KILLENEMY_INFO",s.Id);
        ((Dictionary<string,object?>)e["Const"]!)["SubName"]="LC_EVENT_KVKACTIVITY_KILLENEMY_DESC_NEW"; // killEnemy page shows SubName as text
        e["Tasks"]=c.Tasks.Select(t=>
        {
            var (title,pars)=TaskTitle(t);
            return (object)new Dictionary<string,object?>{["TaskID"]=t.Id,["Value"]=t.Goal,["LC_Title"]=title,["LC_Title_Params"]=pars,
                ["Loots"]=LootList(t.Coins>0?t.Loots.Append(new LocalMailLoot(2,LocalEndgameStore.KvkCoinItem,t.Coins)):t.Loots),["TaskBtnType"]=3,["GotoType"]=""};
        }).ToArray();
        return e;
    }
    private Dictionary<string,object?>? TasksPlayer(long me)
    {
        if(TasksEvent(me) is not { } e)return null;
        var claimed=store.HonorClaims(me);
        return new()
        {
            ["EventId"]=e["ID"],["TaskLootStatus"]=0,["TargetServerId"]=e["TargetServerId"],
            ["Tasks"]=Core!.Tasks.Select(t=>
            {
                var value=store.TaskValue(me,t.Kind);
                return (object)new Dictionary<string,object?>{["TaskId"]=t.Id,["TaskStatus"]=claimed.Contains(LocalEndgameStore.SeasonTaskClaimBase+t.Id)?-2L:value>=t.Goal?-1L:value};
            }).ToArray()
        };
    }
    // ---- season shop (event centre, UIObjectAllUIEventMainPage_EXCHANGE: Need item 234 Season Coins) ---------------
    public Dictionary<string,object?>? ShopEvent(long me)
    {
        if(Core is not {Shop.Length:>0} c || HonorEvent(me) is null || store.Season() is not { } s)return null;
        var home=store.RealmOf(me).Home;
        var e=LostLandEvent(s,ShopEventPrefix+s.Season,"LocalKvkSeasonShop","EXCHANGE",990906,"LC_KINGDOMWAR_KVK_COIN_TITLE","LC_KINGDOMWAR_CONQUER1_STORE_INFO1",home);
        e["Exchanges"]=c.Shop.Select(g=>(object)new Dictionary<string,object?>{["ExchangeId"]=g.Id,["Limit"]=g.Limit>0?g.Limit:9999,
            ["Need"]=LootList([new LocalMailLoot(2,LocalEndgameStore.KvkCoinItem,g.Price)]),["To"]=LootList([new LocalMailLoot(2,g.ItemId,g.Count)]),["Vip"]=0,["CityLevel"]=0,["OrderId"]=g.Id}).ToArray();
        return e;
    }
    private Dictionary<string,object?>? ShopPlayer(long me)
    {
        if(ShopEvent(me) is not { } e)return null;
        var bought=store.ShopBought(me);
        return new()
        {
            ["EventId"]=e["ID"],["TaskLootStatus"]=0,["TargetServerId"]=e["TargetServerId"],["Tasks"]=Array.Empty<object>(),
            ["Exchanges"]=Core!.Shop.Select(g=>(object)new Dictionary<string,object?>{["ExchangeId"]=g.Id,["Cnt"]=bought.GetValueOrDefault(g.Id)}).ToArray()
        };
    }
    private Dictionary<string,object?>? EmptyPlayer(Dictionary<string,object?>? e)=>e is null?null:new()
        {["EventId"]=e["ID"],["TaskLootStatus"]=0,["TargetServerId"]=e["TargetServerId"],["Tasks"]=Array.Empty<object>()};
    // Every KvK event of a character (order: honour roll, alliance, kingdom, tasks, shop) and their PlayerEvent states.
    public IReadOnlyList<Dictionary<string,object?>> KvkEvents(long me)=>new[]{HonorEvent(me),AllianceEvent(me),KingdomEvent(me),TasksEvent(me),ShopEvent(me)}
        .Where(e=>e is not null).Select(e=>e!).ToArray();
    public IReadOnlyList<Dictionary<string,object?>> KvkPlayers(long me)=>new[]{HonorPlayer(me),EmptyPlayer(AllianceEvent(me)),EmptyPlayer(KingdomEvent(me)),TasksPlayer(me),ShopPlayer(me)}
        .Where(e=>e is not null).Select(e=>e!).ToArray();
    private static bool IsKvkEvent(Dictionary<string,object?> e)=>(e.GetValueOrDefault("ID") ?? e.GetValueOrDefault("EventId")) is string id && id.StartsWith(KvkEventPrefix,StringComparison.Ordinal);
    private static bool IsLostLandEvent(Dictionary<string,object?> e)=>IsKvkEvent(e) && !((e.GetValueOrDefault("ID") ?? e.GetValueOrDefault("EventId")) is string id && id.StartsWith(ShopEventPrefix,StringComparison.Ordinal));
    private byte[] PlayerNtf(long me,string eventId)=>KvkPlayers(me).FirstOrDefault(p=>(string?)p["EventId"]==eventId) is { } p
        ?protocol.Frame("ApiPlayerEventNtf",new Dictionary<string,object?>{["Events"]=new object[]{p}}):[];

    // ---- requests ------------------------------------------------------------------------------------------------
    private static readonly string[] SeasonApis=["ApiLLMInfoReq","ApiKvkLookBackSeasonListReq","ApiKvkLookBackSeasonDetailReq","ApiKvkLookBackRankNameGetReq",
        "ApiKvkPersonalTitleInfoReq","ApiKvkPersonalTitleClaimReq","ApiKvkLostUnitsReq","ApiKvkAllianceHonorAssignInfoGetReq","ApiKvkAllianceHonorAssignReq"];
    private HashSet<int>? _seasonIds;
    private bool HandlesSeason(int api)
    {
        if(Core is null)return false;
        _seasonIds??=SeasonApis.Select(n=>{try{return protocol.ApiId(n);}catch(Exception e) when(e is KeyNotFoundException or InvalidDataException or ArgumentException){return -1;}}).Where(i=>i>0).ToHashSet();
        return _seasonIds.Contains(api);
    }
    private Reply HandleSeason(VersionedProtocolAdapter.GatewayFrame frame,long account,long character)
    {
        var f=frame.Fields;
        switch(frame.ApiName)
        {
            // SeasonRegisterHandler 11/0: BuildBasicInfo without a Code check; Stage 0 = End (no registration in LL1, own rule: the
            // local kingdoms are matched automatically).
            case "ApiLLMInfoReq":
                return new(protocol.Frame("ApiLLMInfoAck",new Dictionary<string,object?>{["Code"]=1,["Stage"]=0,["EndTm"]=0L,["ChapterInfos"]=Array.Empty<object>(),
                    ["EnableMultiLine"]=false,["LostLandId"]=store.MyLostLandId(character),["Season"]=store.Season()?.Season??0}));
            case "ApiKvkLookBackSeasonListReq":
                return new(protocol.Frame("ApiKvkLookBackSeasonListAck",new Dictionary<string,object?>{["Code"]=1,
                    ["Infos"]=store.SettledSeasons().Select(x=>(object)new Dictionary<string,object?>{["Season"]=ReviewSeason(x.Season),["OpenTime"]=x.OpenMs,["CloseTime"]=x.CloseMs,
                        ["ChapterUniqId"]=0,["LostLandMode"]=store.Settings.Kvk.Mode}).ToArray()}));
            case "ApiKvkLookBackSeasonDetailReq":
            {
                var info=f?.GetValueOrDefault("Info") as IReadOnlyDictionary<string,object?>;
                var open=L(info,"OpenTime");
                var d=store.Review(character,open);
                if(d is null)return new(protocol.Frame("ApiKvkLookBackSeasonDetailAck",new Dictionary<string,object?>{["Code"]=8}));
                var data=new Dictionary<string,object?>
                {
                    ["Kill"]=0L,["Heal"]=0L,["Dead"]=0L,["KillBarbarianNpc"]=d.Barbarians,["KillBarbarianFort"]=d.Captures,["KillMax"]=0L,["KillMaxTs"]=0L,
                    ["AsId"]=d.Alliance,["AlKill"]=0L,["AlHeal"]=0L,["AlDead"]=0L,["AlBuildFlag"]=0L,["AlRemoveFlag"]=0L,["OriServerId"]=(long)d.Home,
                    ["CountryKill"]=0L,["CountryHeal"]=0L,["CountryDead"]=0L,["Season"]=ReviewSeason(d.Season),["OpenTime"]=d.OpenMs,["CloseTime"]=d.CloseMs,["ChapterUniqId"]=0,
                    ["KillRank"]=d.Rank,["HealRank"]=d.Rank,["DeadRank"]=d.Rank,["Total"]=d.Total,["AsKillRank"]=d.AllianceRank,["AsHealRank"]=d.AllianceRank,["AsDeadRank"]=d.AllianceRank,
                    ["OriServerKillRank"]=d.KingdomRank,["OriServerHealRank"]=d.KingdomRank,["OriServerDeadRank"]=d.KingdomRank,["AlName"]=d.AllianceName,["AlAbbr"]=d.AllianceAbbr,
                    ["Contribute"]=d.Honor,["EnableContribute"]=false,["LostLandMode"]=store.Settings.Kvk.Mode,["PlayerId"]=Pid(character)
                };
                return new(protocol.Frame("ApiKvkLookBackSeasonDetailAck",new Dictionary<string,object?>{["Code"]=1,["Data"]=data}));
            }
            case "ApiKvkLookBackRankNameGetReq": // no kill/heal/dead boards locally (chart button stays "not ready")
                return new(protocol.Frame("ApiKvkLookBackRankNameGetAck",new Dictionary<string,object?>{["Code"]=1,["Names"]=Array.Empty<string>()}));
            case "ApiKvkPersonalTitleInfoReq": // KVKS4MainPage only: not offered in LL1 (Enabled false)
                return new(protocol.Frame("ApiKvkPersonalTitleInfoAck",new Dictionary<string,object?>{["DeadScore"]=0L,["BadHurtScore"]=0L,["CurrentTierId"]=0,
                    ["HasClaimable"]=false,["Enabled"]=false,["Tiers"]=Array.Empty<object>()}));
            case "ApiKvkLostUnitsReq":
                return new(protocol.Frame("ApiKvkLostUnitsAck",new Dictionary<string,object?>{["RecoverTime"]=0L,["RecoverRate"]=0d,["TotalDeaths"]=0L,["KvkDeads"]=Array.Empty<object>()}));
            case "ApiKvkAllianceHonorAssignInfoGetReq":
                return new(protocol.Frame("ApiKvkAllianceHonorAssignNtf",new Dictionary<string,object?>{["LegionId"]=0L}).Concat(Ack(frame.ApiId,1)).ToArray());
        }
        return new(Ack(frame.ApiId,8));
    }
    // KvkSeasonReviewHandler: chapter id = Season (< 4 only, kvk_signup_season lookup otherwise); own seasons map onto 1..3.
    private static int ReviewSeason(int season)=>Math.Clamp(season,1,3);

    // 1204/1285 claims and 1205 exchanges of the KvK events, 220 boards (honour, alliance, kingdom).
    private Reply SeasonEventRequest(VersionedProtocolAdapter.GatewayFrame frame,long account,long character)
    {
        var f=frame.Fields;var id=f?.GetValueOrDefault("EventId") as string??"";
        if(frame.ApiName=="ApiPlayerEventExchangeReq")
        {
            var (code,loots)=store.ShopBuy(account,character,(int)L(f,"ExchangeId"),Math.Max(1,(int)L(f,"Cnt")));
            if(code!=1)return new(Ack(frame.ApiId,code));
            var tail=PlayerNtf(character,id).Concat(protocol.Frame("ApiGsPlayerEventLootNtf",new Dictionary<string,object?>{["Loots"]=LootList(loots),["EventId"]=id,["TaskId"]=0,["EventName"]="LocalKvkSeasonShop"}));
            return new(tail.Concat(Ack(frame.ApiId,1)).ToArray());
        }
        if(id.StartsWith(TasksEventPrefix,StringComparison.Ordinal) || id.StartsWith(HonorEventPrefix,StringComparison.Ordinal))
        {
            var task=(int)L(f,"TaskId");
            var (code,loots)=id.StartsWith(TasksEventPrefix,StringComparison.Ordinal)?store.ClaimSeasonTask(account,character,task):store.ClaimHonorTaskReward(account,character,task);
            if(code!=1)return new(PlayerNtf(character,id).Concat(Ack(frame.ApiId,code)).ToArray());
            var tail=PlayerNtf(character,id);
            if(loots.Length>0)tail=tail.Concat(protocol.Frame("ApiGsPlayerEventLootNtf",new Dictionary<string,object?>{["Loots"]=LootList(loots),["EventId"]=id,["TaskId"]=task,
                ["EventName"]=id.StartsWith(TasksEventPrefix,StringComparison.Ordinal)?"LocalKvkSeasonTasks":"LocalKvkHonor"})).ToArray();
            return new(tail.Concat(Ack(frame.ApiId,1)).ToArray());
        }
        return new(Ack(frame.ApiId,8));
    }
    private Reply GroupBoard(VersionedProtocolAdapter.GatewayFrame frame,long character,bool alliance)
    {
        var f=frame.Fields;var from=Math.Max(1,L(f,"From"));var to=Math.Max(from,L(f,"To"));
        Dictionary<string,object?> Item(LocalEndgameStore.SeasonRank r,long rank)=>new()
        {
            ["Id"]=alliance?r.Id:(long)store.CountryOfKingdom((int)r.Id),["Rank"]=rank,["Score"]=r.Score,["PreRank"]=0L,
            ["Value"]=alliance
                ?protocol.Encode("RankDataAlliance",new Dictionary<string,object?>{["Name"]=r.Name,["Abbr"]=r.Abbr,["Logo"]=store.AllianceInfo(r.Id)?.Logo??"",["OwnerId"]=Pid(r.Leader),
                    ["OwnerName"]=store.Brief(r.Leader).Name,["OriServerId"]=store.RealmOf(r.Leader).Home,["CountryId"]=store.CountryOfKingdom(store.RealmOf(r.Leader).Home)})
                :protocol.Encode("RankDataCountry",new Dictionary<string,object?>{["Id"]=store.CountryOfKingdom((int)r.Id),["ServerId"]=(int)r.Id,["ServerIds"]=new[]{(int)r.Id}})
        };
        var rows=alliance?store.AllianceHonorRanking(null,1000):store.KingdomHonorRanking();
        var ack=new Dictionary<string,object?>{["List"]=rows.Where(r=>r.Rank>=from && r.Rank<=to).Select(r=>(object)Item(r,r.Rank)).ToArray()};
        var mine=alliance?rows.FirstOrDefault(r=>r.Id==store.AllianceOfCharacter(character)):rows.FirstOrDefault(r=>r.Id==store.RealmOf(character).Home);
        if(mine is not null)ack["SelfItem"]=Item(mine,mine.Rank);
        return new(protocol.Frame("ApiRankListAck",ack));
    }

    // ---- endgame tick (cross-session pushes, coin delivery, settlement, season state) ------------------------------
    public sealed class TickState{public long Cursor=-1;public int SeasonState=-1;public long Character;}
    public byte[] Tick(long account,long character,TickState state)
    {
        if(!store.Settings.Kvk.Enabled)return [];
        var output=new MemoryStream();
        if(state.Cursor<0 || state.Character!=character){state.Cursor=store.OutboxWatermark(character);state.Character=character;}
        if(store.SeasonOn)
        {
            foreach(var settled in store.SettleDue())
                output.Write(protocol.Frame("ApiKvkSeasonLookBackSettleDoneNtf",new Dictionary<string,object?>()));
            store.DeliverCoins(character);
        }
        // HUD KvK entrance rebuilds on 3304 only: push it when the season state changes (preview -> running -> closing).
        var s=store.Season();var st=s?.State??0;
        if(state.SeasonState>=0 && st!=state.SeasonState && store.MyLostLandId(character) is var my && (my!=0 || st==4))
        {
            output.Write(LostLandList(character));
            if(my!=0)output.Write(LostLandInfoNtf());
            output.Write(HonorLogin(character));
        }
        state.SeasonState=st;
        var kinds=new HashSet<string>();
        foreach(var row in store.OutboxAfter(character,state.Cursor))
        {
            state.Cursor=row.Id;
            switch(row.Kind)
            {
                case "title":
                {
                    var c=row.Payload.GetProperty("character").GetInt64();var t=row.Payload.GetProperty("title").GetInt32();
                    output.Write(protocol.Frame("ApiTempleTitleUpdateNtf",TitleNode(c,t)));
                    break;
                }
                case "territory":
                    if(StrongholdTerritoryUpdate(character) is { Length:>0 } frame)output.Write(frame);
                    break;
                default:kinds.Add(row.Kind);break;
            }
        }
        if(kinds.Contains("buffs"))output.Write(TitleBuffFrames(character));
        if(kinds.Contains("skills"))output.Write(protocol.Frame("ApiTempleSkillInfoNtf",new Dictionary<string,object?>{["SkillInfo"]=SkillNodes(store.RealmOf(character).Home)}));
        if(kinds.Contains("resources"))output.Write(Resources(character));
        if(kinds.Contains("season-settled"))output.Write(HonorLogin(character));
        return output.ToArray();
    }
    // Login push (after the event list): KvK events and states, title buffs.
    public byte[] KvkLogin(long me)
    {
        var events=KvkEvents(me);var output=new MemoryStream();
        if(events.Count>0)
        {
            output.Write(protocol.Frame("ApiEventListUpdateNtf",new Dictionary<string,object?>{["List"]=events.Cast<object>().ToArray(),["Logs"]=Array.Empty<object>()}));
            output.Write(protocol.Frame("ApiPlayerEventNtf",new Dictionary<string,object?>{["Events"]=KvkPlayers(me).Cast<object>().ToArray()}));
        }
        output.Write(TitleBuffFrames(me));
        if(store.SeasonOn && store.MyLostLandId(me)!=0)
            output.Write(protocol.Frame("ApiKvkRankInfoNtf",KvkRankInfo(me)));
        return output.ToArray();
    }
    // KvkRankInfoAck (LostLandHandler p75, KVKRatingRulePage bars): own values, level 1, score = kingdom honour.
    private Dictionary<string,object?> KvkRankInfo(long me)
    {
        if(Core is null)return D(("LostLandLevel",0),("NextLevel",0),("LLScore",0L),("LLScoreMax",0L),("PlayerQualifiedNum",0L),("PlayerQualifiedNumMax",0L));
        var home=store.RealmOf(me).Home;
        var score=store.KingdomHonorRanking().FirstOrDefault(k=>k.Id==home)?.Score??0;
        return D(("LostLandLevel",1),("NextLevel",2),("LLScore",score),("LLScoreMax",Math.Max(1,score)*2),("PlayerQualifiedNum",(long)store.HonorRanking(1000).Count),("PlayerQualifiedNumMax",100L));
    }

    // ---- territory of held Lost Kingdom strongholds (WorldMapNtf.AsTerritorys / 1136, coloured by CountryId) -------
    private byte[] StrongholdTerritoryUpdate(long viewer)
    {
        if(Core is not { } c || store.RealmOf(viewer).Realm!=store.Settings.Kvk.LostKingdomId)return [];
        // Full state of every stronghold area: held cells with their alliance, freed cells as AllianceId 0 (client removes them).
        var held=store.TerritoryCells(c.TerritoryRadiusCells);
        var all=store.TerritoryCells(c.TerritoryRadiusCells,true).SelectMany(t=>t.Cells).Distinct().ToHashSet();
        foreach(var t in held)all.ExceptWith(t.Cells);
        var list=held.Select(t=>(object)new Dictionary<string,object?>{["AllianceId"]=t.Alliance,["Color"]=t.Color,["Abbr"]=t.Abbr,["CountryId"]=t.Country,
            ["List"]=t.Cells.Select(x=>(object)new Dictionary<string,object?>{["GridPos"]=new Dictionary<string,object?>{["X"]=x.X,["Y"]=x.Y},["Active"]=true}).ToArray()}).ToList();
        if(all.Count>0)list.Add(new Dictionary<string,object?>{["AllianceId"]=0L,["Color"]=0,["Abbr"]="",
            ["List"]=all.Select(x=>(object)new Dictionary<string,object?>{["GridPos"]=new Dictionary<string,object?>{["X"]=x.X,["Y"]=x.Y},["Active"]=false}).ToArray()});
        return protocol.Frame("ApiTerritoryUpdateNtf",new Dictionary<string,object?>{["AsTerritorys"]=list.ToArray()});
    }

    // ---- 1198 garrison detail (UIObjectAlliReinforceMainPage) ------------------------------------------------------
    private (object[] Troops,object[] Marchs,Dictionary<string,object?>? Captain) GarrisonDetail(long fortId)
    {
        if(LocalMarchService.Current is not { } marches)return([],[],null);
        var now=store.NowMs;
        var troops=new List<object>();var moving=new List<object>();Dictionary<string,object?>? captain=null;
        foreach(var m in marches.StrongholdGarrison(fortId))
        {
            var t=marches.Troop(m);t["PlayerAvatar"]=store.Brief(m.Character).Avatar;t["Abbr"]=store.Brief(m.Character).Abbr;
            troops.Add(t);
            captain??=new Dictionary<string,object?>{["PlayerId"]=WorldCharIds.Castle(m.Character),["PlayerName"]=m.PlayerName,["TroopId"]=m.Id,
                ["Heros"]=m.Heroes.Select(h=>(object)new Dictionary<string,object?>{["HeroId"]=h.HeroId,["Level"]=h.Level,["Star"]=h.Star,["Label"]=h.Label,["Awaked"]=h.Awaked}).ToArray(),
                ["Rage"]=D(("Cur",0L),("Max",1000L)),["SkillSystem"]=new Dictionary<string,object?>()};
        }
        foreach(var m in marches.StrongholdGarrisonMoving(fortId))moving.Add(marches.Square(m,now));
        return(troops.ToArray(),moving.ToArray(),captain);
    }
}
