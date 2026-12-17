using System.Collections;
using System.Text.Json;
using Rok.Persistence;

// local-kvk-v1: Lost Kingdom list/info, enter/return (910 LostLand/Home), stronghold detail/list,
// season preview event (UIType Preview_8plus1) and the requests the client sends once a season runs.
public sealed partial class LocalEndgameWire
{
    // 3303 list, 1197 stronghold detail, 1159 stronghold list, 3350/3352 season-pre, 585 enter check,
    // season side requests (LegionHandler.RequestLegion, AchieveGacha detail, KVKTaskListReq 280).
    private static readonly HashSet<string> KvkApis=["ApiLostLandListReq","ApiStrongholdDetailReq","ApiWorldStrongholdListReq","ApiKVKPreInfoReq",
        "ApiKVKPreTimeReq","ApiCheckKvkEnterReq","ApiLegionReq","ApiGetAchieveGachaDetailReq","ApiKVKTaskListReq",
        // KvK1 4v4 (mode LL1 + LostLand_Map_1_2_v2, LostLandHandler p8 L276-281): kingdom technology on every 3304 push;
        // KvkResearchHandler p17/0 runs ipairs(msg.Infos) -> typed ack required. 188 = "View" on the KvK map bar (guest view).
        "ApiKingdomTechReq","ApiKingdomTechDonatePointReq","ApiGuestCanLoginReq",
        // local-kvk-combat-v1: alliance territory list of held strongholds (1130), KvK main page rank info (8990, typed ack).
        "ApiStrongholdListReq","ApiKvkRankInfoReq"];
    private HashSet<int>? _kvkIds;
    private bool HandlesKvk(int api)
    {
        if(!store.Settings.Kvk.Enabled)return false;
        _kvkIds??=KvkApis.Select(n=>{try{return protocol.ApiId(n);}catch(Exception e) when(e is KeyNotFoundException or InvalidDataException or ArgumentException){return -1;}}).Where(i=>i>0).ToHashSet();
        return api==910 || _kvkIds.Contains(api) || HandlesTitles(api) || HandlesSeason(api);
    }

    private Reply HandleKvk(VersionedProtocolAdapter.GatewayFrame frame,long account,long character)
    {
        var f=frame.Fields;
        if(HandlesTitles(frame.ApiId))return HandleTitles(frame,account,character);   // local-kingdom-titles-v1
        if(HandlesSeason(frame.ApiId))return HandleSeason(frame,account,character);   // local-kvk-season-v1
        switch(frame.ApiName)
        {
            case "ApiKRelocateReq":
            {
                // LostLandHandler proto 82/83: Type LostLand(1) with ServerId=MyLostLandId, Home(2) with ServerId=OriServerId.
                // OK -> ViewOtherMapMgr.OnUserWillChangeServer closes the socket and the client logs in again.
                var type=(int)L(f,"Type");
                var code=type==1?store.EnterKvk(account,character,(int)L(f,"ServerId")):store.ReturnHome(account,character);
                return new(Ack(910,code));
            }
            // 3304 push + CommAck: the 3303 request callback (LostLandHandler) waits for Code (client test: msg timeout 3303).
            case "ApiLostLandListReq": return new(LostLandList(character).Concat(Ack(frame.ApiId,1)).ToArray());
            case "ApiStrongholdDetailReq":
            {
                // 1198 is matched by CharId (UIObjectMapUIAltarGarrison); no player garrison locally (own rule), limits from the table.
                var id=L(f,"CharId");var (troopLimit,marchLimit)=store.Settings.Kvk.Combat?store.StrongholdLimits(id):(0,0);
                // UIObjectAllianceFlagConstructMainPage proto 13/0 (L542): WorldMapHandler._BuildMapCaptain(ack.Captain) ->
                // _BuildSkillSystem indexes Captain.SkillSystem (L2362 crash when absent). Same Captain as the map object.
                var captain=StrongholdCaptain(id)??D(("PlayerId",0L),("PlayerName",""),("TroopId",0L),("Heros",Array.Empty<object>()),
                    ("Rage",D(("Cur",0L),("Max",1000L))),("SkillSystem",new Dictionary<string,object?>()));
                // local-kvk-season-v1: player garrison (UIObjectAlliReinforceMainPage: Troops, moving Marchs, Captain.TroopId = first troop).
                var (troops,marchs,garrisonCaptain)=GarrisonDetail(id);
                return new(protocol.Frame("ApiStrongholdDetailAck",new Dictionary<string,object?>
                {
                    ["Troops"]=troops,["Marchs"]=marchs,["RemUnitTypeList"]=Array.Empty<int>(),
                    ["Captain"]=garrisonCaptain??captain,["TroopLimit"]=troopLimit,["MarchLimit"]=marchLimit,["CharId"]=id
                }));
            }
            case "ApiStrongholdListReq":
                return new(protocol.Frame("ApiStrongholdListAck",D(("List",store.Settings.Kvk.Combat?store.AllianceStrongholds(character).Cast<object>().ToArray():Array.Empty<object>()),
                    ("HistoryList",Array.Empty<object>()))));
            case "ApiKvkRankInfoReq": // local-kvk-season-v1: own level/score (zeros without the season core, as before)
                return new(protocol.Frame("ApiKvkRankInfoAck",KvkRankInfo(character)));
            case "ApiWorldStrongholdListReq":
            {
                var realm=store.RealmOf(character).Realm;
                var list=store.Strongholds().Where(o=>o.Realm==realm).Select(o=>
                {
                    using var doc=JsonDocument.Parse(o.PayloadJson);var fields=doc.RootElement.GetProperty("fields");
                    var pass=doc.RootElement.GetProperty("wire").GetString()=="Passes";
                    // SimpleStronghold: AllianceId, Status, StatusEndTime are required (owner and protection, local-kvk-combat-v1).
                    var owner=fields.TryGetProperty("Char",out var ch) && ch.TryGetProperty("AllianceId",out var a)?a.GetInt64():0L;
                    var entry=new Dictionary<string,object?>
                    {
                        ["CharType"]=pass?5:4,["StrongholdType"]=fields.GetProperty("Type").GetInt32(),["CharId"]=o.CharId,
                        ["Pos"]=D(("X",(float)o.X),("Y",(float)o.Y)),["AllianceId"]=owner,["Dir"]=D(("X",0f),("Y",1f)),
                        ["Status"]=fields.TryGetProperty("Status",out var st)?st.GetInt32():2,["StatusEndTime"]=fields.TryGetProperty("StatusEndTime",out var se)?se.GetInt64():0L
                    };
                    if(fields.TryGetProperty("OccupyTime",out var occ) && occ.ValueKind==JsonValueKind.Number)entry["OccupyTime"]=occ.GetInt64();
                    return (object)entry;
                }).ToArray();
                return new(protocol.Frame("ApiWorldStrongholdListAck",D(("List",list),("ABList",Array.Empty<object>()))));
            }
            case "ApiKingdomTechReq":
                return new(protocol.Frame("ApiKingdomTechAck",D(("Infos",Array.Empty<object>()),("DonatePoint",0L),("RecommendTechId",0),("TodayDonatePoint",0))));
            // UIObjectPopupSearchPos proto 5 (coordinate search) and ViewOtherMapMgr proto 2: when the typed kingdom differs from
            // GetCurViewServerId the client asks 188 first and jumps only on OK. Own map instance (current realm) -> OK;
            // guest view of another map instance is not implemented (8).
            case "ApiGuestCanLoginReq":
                return new(Ack(frame.ApiId,(int)L(f,"ServerId")==store.RealmOf(character).Realm?1:8));
            case "ApiKVKPreTimeReq":
            {
                var s=store.Season();
                return new(protocol.Frame("ApiKVKPreTimeAck",D(("MatchStartTm",(s?.PreviewMs??0)/1000),("MatchEndTm",(s?.OpenMs??0)/1000))));
            }
        }
        // ApiKVKPreInfoReq, ApiCheckKvkEnterReq and the season side requests: answered, nothing implemented (CommAck OK).
        return new(Ack(frame.ApiId,1));
    }

    private Dictionary<string,object?>? StrongholdCaptain(long charId)
    {
        if(store.Strongholds().FirstOrDefault(o=>o.CharId==charId) is not { } o)return null;
        using var doc=JsonDocument.Parse(o.PayloadJson);
        if(!doc.RootElement.GetProperty("fields").TryGetProperty("Captain",out var c) || c.ValueKind!=JsonValueKind.Object)return null;
        var captain=(Dictionary<string,object?>)WorldMapService.ProtocolValue(c)!;
        captain.TryAdd("SkillSystem",new Dictionary<string,object?>());captain.TryAdd("Rage",D(("Cur",0L),("Max",1000L)));
        return captain;
    }
    // LostLandList 3304 (HandleLostLandListNtf proto 8): one entry, times in ms.
    public byte[] LostLandList(long character)
    {
        var my=store.MyLostLandId(character);var s=store.Season();
        // Every lost-kingdom id the client can see (MyLostLandId, LoginAck.ServerId) must be in List (CheckIsKvkDuring p153 has no nil check).
        var list=(my!=0 || store.InKvk(character)) && s is not null?new object[]{LostLandInfo(s)}:[];
        return protocol.Frame("ApiLostLandListNtf",new Dictionary<string,object?>
            {["Id"]=list.Length>0?s!.Id:0,["List"]=list,["Ids"]=list.Length>0?new[]{s!.Id}:Array.Empty<int>(),["KvkPreDiff"]=0L,["KvkPreOpenList"]=Array.Empty<object>()});
    }
    private Dictionary<string,object?> LostLandInfo(LocalEndgameStore.KvkSeason s)=>new()
    {
        ["Id"]=s.Id,["State"]=s.State,["OpenTime"]=s.OpenMs,["CloseTime"]=s.CloseMs,["EndTime"]=s.EndMs,["Season"]=s.Season,["Mode"]=s.Mode,
        ["Schema"]=s.Schema,["MapName"]=s.MapName,
        // Order = display number of the lost land (Utils.RealServerId2DisplayServerId: order>0 else 11001); the coordinate
        // search maps the typed number back via LostLandHandler.GetLostLandIdByOrder (info.order == number) -> without it
        // "S11001" did not resolve to 11601 and the search did not jump (local-kvk-3).
        ["Order"]=LostLandOrder,
        ["Members"]=store.Settings.Kvk.Participants.Select((p,i)=>(object)D(("ServerId",p),("CountryId",i+1),("OpenTime",s.OpenMs))).ToArray(),
        // local-amber-v1: LostLandHandler.IsModOpen(ArenaPve) offers the Heliamber mines and shows ResType 18 in the HUD.
        ["Mods"]=store.Settings.Amber.Enabled?new object[]{D(("K",ArenaPveMod),("V",1L))}:Array.Empty<object>()
    };
    public const string ArenaPveMod="arena_pve"; // LostLandData.ModType.ArenaPve
    public const int LostLandOrder=11001;
    // LostLandInfoNtf 3300: one country per participating kingdom (territory colours).
    public byte[] LostLandInfoNtf()
    {
        if(store.Season() is not { } s)return [];
        return protocol.Frame("ApiLostLandInfoNtf",new Dictionary<string,object?>
        {
            ["Id"]=s.Id,["State"]=s.State,["Mode"]=s.Mode,
            ["Countries"]=store.Settings.Kvk.Participants.Select((p,i)=>(object)D(("Id",i+1),("Color",i+1),("Servers",new[]{p}),("GloryofThePast",0),("FactionId",0))).ToArray()
        });
    }
    private void PatchLoginKvk(Dictionary<string,object?> fields,long me)
    {
        if(!store.Settings.Kvk.Enabled)return;
        var my=store.MyLostLandId(me);
        fields["MyLostLandId"]=my;
        fields["EnteredKvk"]=store.InKvk(me);
        // CountryId = LLMember.CountryId / LostLandCountry.Id of the home kingdom (FindMyCountryId, KvK1 research requests).
        if(store.CountryOf(me) is int country and >0)fields["CountryId"]=country;
        if(my!=0 && store.Season() is { } s)fields["MyLostLandIdActiveTm"]=s.OpenMs/1000;
    }

    // Season preview (UIObjectAllUIEventMainPage_PreviewLostLandEve, EventUIType Preview8plus1): agenda points are
    // EndTime - KVKAgenda[k].StartTime (seconds); EndTime = opening of the Lost Kingdom.
    public Dictionary<string,object?>? PreviewEvent(int home)
    {
        if(!store.Settings.Kvk.PreviewEvent || store.Season() is not { } s || s.State!=1 || !store.Participant(home))return null;
        var open=s.OpenMs/1000;var prepare=Math.Max(3,(s.OpenMs-s.PreviewMs)/1000);
        var custom=new Dictionary<string,object?>{["SeasonOrder"]=s.Season,["VideoButton"]=false,
            ["KVKAgenda"]=new Dictionary<string,object?>{["2"]=D(("StartTime",prepare)),["1"]=D(("StartTime",prepare*2/3)),["0"]=D(("StartTime",prepare/3))}};
        return new()
        {
            ["ID"]="local-kvk-preview-"+s.Season,["Episode"]=s.Season,["EventName"]="LocalKvkPreview",["UIType"]="Preview_8plus1",["TimeSpan"]=1440L,
            ["PreShowTime"]=s.PreviewMs/1000,["OpenTime"]=s.PreviewMs/1000,["EndTime"]=open,["CloseTime"]=open,["TaskHidden"]=true,["Subject"]="player",
            ["TargetServerId"]=home,
            ["Const"]=new Dictionary<string,object?>{["ID"]=990901,["Sort"]=0,["HQLevel"]=1,["TopBackground"]="img_EventBannerMax1",["SideBarIcon"]="img_iconEventSubject79",
                ["MainName"]="LC_EVENT_KVK_NOTICE_LOSTLAND",["SideBarName"]="LC_EVENT_KVK_NOTICE_LOSTLAND",["CalenderDesc"]="LC_EVENT_KVK_NOTICE_LOSTLAND",
                ["SubName"]="x",["PreviewText"]="LC_EVENT_KVK_NOTICE_LOSTLAND_INFO",["Info"]="LC_EVENT_KVK_NOTICE_LOSTLAND_INFO",["MainNameColor"]="FFFFFF",["SubNameColor"]="000000",
                ["TaskCntLoot"]="[]",["DailyRefresh"]=0,["CloseText"]="",["ShowItem"]="",["RankShowItem"]="",["LeaderboardRewardDesc"]=""},
            ["CustomData"]=JsonSerializer.SerializeToUtf8Bytes(custom)
        };
    }
    // ---- honour roll (local-kvk-combat-v1) ----------------------------------------------------------------
    // KVKEventMainpage "Ehrenrolle" lists 1201 events whose TargetServerId is the lost land (not the home kingdom) and whose
    // UIType is PersonalAchievement; the board asks 220 RankRangeReq{RankName=EventX.RankPlayer.RankKey}. The key must not
    // contain "as", "ks", "legion", "side" or "server:" (the client picks SelfId from those substrings).
    public const string HonorKeyPrefix="KvkHonor:";
    private bool HonorOn=>store.Settings.Kvk is {Enabled:true,Combat:true};
    public Dictionary<string,object?>? HonorEvent(long me)
    {
        if(!HonorOn || store.Season() is not { } s || !s.Running || store.MyLostLandId(me)==0)return null;
        var open=s.OpenMs/1000;var close=Math.Max(open+1,s.CloseMs/1000);
        return new()
        {
            ["ID"]="local-kvk-honor-"+s.Season,["Episode"]=s.Season,["EventName"]="LocalKvkHonor",["UIType"]="PersonalAchievement",["TimeSpan"]=1440L,
            ["PreShowTime"]=open,["OpenTime"]=open,["EndTime"]=close,["CloseTime"]=close,["TaskHidden"]=false,["Subject"]="player",
            ["TargetServerId"]=s.Id,
            ["RankPlayer"]=new Dictionary<string,object?>{["SubjectType"]=1,["RankKey"]=HonorKeyPrefix+s.Id,["Rewards"]=Core is { } core?RewardRows(core.PersonalRewards):Array.Empty<object>()},
            // Kreuzritter-Erfolge (UIObjectKVKEventMainpage_Achievement proto 8/13): GetRewardConds "c:glory,<goal>" -> condition type
            // glory (title LC_KINGDOMWAR_EVENT_ACHIEVEMENT_A_12, proto 6) against PlayerEvent.GetRewardCondsValue (= honour).
            ["Tasks"]=LocalEndgameStore.HonorTaskGoals.Select((goal,i)=>(object)new Dictionary<string,object?>
            {
                ["TaskID"]=i+1,["Value"]=goal,["LC_Title"]="LC_KINGDOMWAR_EVENT_ACHIEVEMENT_A_12",["LC_Title_Params"]=goal.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["Loots"]=Core is {AchievementRewards.Length:>0} ar && ar.AchievementRewards.Length>i?LootList(ar.AchievementRewards[i].Coins>0
                    ?ar.AchievementRewards[i].Loots.Append(new LocalMailLoot(2,LocalEndgameStore.KvkCoinItem,ar.AchievementRewards[i].Coins)):ar.AchievementRewards[i].Loots):Array.Empty<object>(),["TaskBtnType"]=3,["GotoType"]="",["GetRewardConds"]="c:glory,"+goal.ToString(System.Globalization.CultureInfo.InvariantCulture)
            }).ToArray(),
            ["Const"]=new Dictionary<string,object?>{["ID"]=990902,["Sort"]=0,["HQLevel"]=1,["TopBackground"]="img_EventBannerMax1",["SideBarIcon"]="img_iconEventSubject79",
                ["MainName"]="LC_EVENT_KVK_NOTICE_LOSTLAND",["SideBarName"]="LC_EVENT_KVK_NOTICE_LOSTLAND",["CalenderDesc"]="LC_EVENT_KVK_NOTICE_LOSTLAND",
                ["SubName"]="x",["PreviewText"]="LC_EVENT_KVK_NOTICE_LOSTLAND_INFO",["Info"]="LC_EVENT_KVK_NOTICE_LOSTLAND_INFO",["MainNameColor"]="FFFFFF",["SubNameColor"]="000000",
                ["TaskCntLoot"]="[]",["DailyRefresh"]=0,["CloseText"]="",["ShowItem"]="",["RankShowItem"]="",["LeaderboardRewardDesc"]=""}
        };
    }
    private const string HonorEventPrefix="local-kvk-honor-";
    private static bool IsHonorEvent(Dictionary<string,object?> e)=>(e.GetValueOrDefault("ID") ?? e.GetValueOrDefault("EventId")) is string id &&
        id.StartsWith(HonorEventPrefix,StringComparison.Ordinal);
    // PlayerEvent of the honour event: TaskStatus = honour, -1 Finished (goal reached), -2 Claimed (EventData TaskState).
    public Dictionary<string,object?>? HonorPlayer(long me)
    {
        if(HonorEvent(me) is not { } e)return null;
        var honor=store.Honor(me);var claimed=store.HonorClaims(me);
        return new()
        {
            ["EventId"]=e["ID"],["TaskLootStatus"]=0,["TargetServerId"]=e["TargetServerId"],["GetRewardCondsValue"]=honor,["TaskScore"]=honor,["RankScore"]=honor,
            ["Tasks"]=LocalEndgameStore.HonorTaskGoals.Select((goal,i)=>(object)new Dictionary<string,object?>
                {["TaskId"]=i+1,["TaskStatus"]=claimed.Contains(i+1)?-2L:honor>=goal?-1L:honor}).ToArray()
        };
    }
    // Login push after the event list: 1207 EventListUpdateNtf adds the honour event, PlayerEventNtf its progress.
    // local-kvk-season-v1: every KvK event (honour roll, alliance/kingdom boards, season tasks, shop) plus title buffs and rank info.
    public byte[] HonorLogin(long me)=>KvkLogin(me);
    public bool HandlesHonorRank(VersionedProtocolAdapter.GatewayFrame frame)=>HonorOn &&
        (frame.ApiName=="ApiRankRangeReq" && frame.Fields?.GetValueOrDefault("RankName") is string n &&
            (n.StartsWith(HonorKeyPrefix,StringComparison.Ordinal) || Core is not null && (n.StartsWith(AllianceKeyPrefix,StringComparison.Ordinal) || n.StartsWith(KingdomKeyPrefix,StringComparison.Ordinal))) ||
         frame.ApiName is "ApiPlayerEventLootGetReq" or "ApiPlayerEventLootKvkPersonWinGetReq" or "ApiPlayerEventExchangeReq" && frame.Fields?.GetValueOrDefault("EventId") is string id &&
            (id.StartsWith(HonorEventPrefix,StringComparison.Ordinal) || Core is not null && id.StartsWith(KvkEventPrefix,StringComparison.Ordinal)));
    private Reply HonorRank(VersionedProtocolAdapter.GatewayFrame frame,long character)=>HonorRank(frame,store.AccountOf(character),character);
    private Reply HonorRank(VersionedProtocolAdapter.GatewayFrame frame,long account,long character)
    {
        if(frame.ApiName is "ApiPlayerEventLootGetReq" or "ApiPlayerEventLootKvkPersonWinGetReq" or "ApiPlayerEventExchangeReq")
        {
            if(Core is not null)return SeasonEventRequest(frame,account,character); // local-kvk-season-v1: rewards, season tasks, shop
            // Claim of a crusader achievement (no loot without the season core: the original rewards are server data, own rule).
            var code=store.ClaimHonorTask(character,(int)L(frame.Fields,"TaskId"));
            var tail=HonorPlayer(character) is { } p?protocol.Frame("ApiPlayerEventNtf",new Dictionary<string,object?>{["Events"]=new object[]{p}}):[];
            return new(tail.Concat(Ack(frame.ApiId,code)).ToArray());
        }
        if(frame.Fields?.GetValueOrDefault("RankName") is string board && board.StartsWith(AllianceKeyPrefix,StringComparison.Ordinal))return GroupBoard(frame,character,true);
        if(frame.Fields?.GetValueOrDefault("RankName") is string kboard && kboard.StartsWith(KingdomKeyPrefix,StringComparison.Ordinal))return GroupBoard(frame,character,false);
        var f=frame.Fields;var from=Math.Max(1,L(f,"From"));var to=Math.Max(from,L(f,"To"));
        var ranking=store.HonorRanking(Math.Clamp((int)to,1,1000));
        var allowed=(f?.GetValueOrDefault("IdList") as IEnumerable)?.Cast<object?>().OfType<long>().ToHashSet();
        var rows=ranking.Where(r=>allowed is not {Count:>0} || allowed.Contains(LocalRankingStore.PlayerId(r.Character))).Select((r,i)=>(r,Rank:(long)i+1)).ToArray();
        Dictionary<string,object?> Item(LocalEndgameStore.HonorEntry r,long rank)=>new()
        {
            ["Id"]=LocalRankingStore.PlayerId(r.Character),["Rank"]=rank,["Score"]=r.Points,["PreRank"]=0L,
            ["Value"]=protocol.Encode("RankDataPlayer",new Dictionary<string,object?>{["Name"]=r.Name,["Avatar"]=LocalAvatar.Of(r.Character,""),["OriServerId"]=store.RealmOf(r.Character).Home})
        };
        var ack=new Dictionary<string,object?>{["List"]=rows.Where(x=>x.Rank>=from && x.Rank<=to).Select(x=>(object)Item(x.r,x.Rank)).ToArray()};
        var self=rows.FirstOrDefault(x=>x.r.Character==character);
        ack["SelfItem"]=self.r is not null?Item(self.r,self.Rank):Item(new(character,"",store.Honor(character)),0);
        return new(protocol.Frame("ApiRankListAck",ack));
    }

    private static IEnumerable<Dictionary<string,object?>> Events(object? list)=>list is IEnumerable e?e.Cast<object?>().OfType<Dictionary<string,object?>>():[];
    // 1201/1207/1203/1206: TargetServerId of every own event = the home kingdom (else GetEventTabType files it as cross-server).
    private void PatchEvents(Dictionary<string,object?> fields,string api,long me,int home)
    {
        void Fix(Dictionary<string,object?> e)
        {
            if(IsHonorEvent(e) || IsLostLandEvent(e) || IsKvkEvent(e))return; // KvK events keep their TargetServerId (lost land; the shop: home)
            if(e.ContainsKey("TargetServerId") || api is "ApiEventListNtf" or "ApiEventListUpdateNtf")e["TargetServerId"]=home;
            foreach(var sub in Events(e.GetValueOrDefault("SubEvents")))Fix(sub);
        }
        foreach(var key in new[]{"List","Logs","Events"})foreach(var e in Events(fields.GetValueOrDefault(key)))Fix(e);
        if(api=="ApiEventListNtf" && PreviewEvent(home) is { } preview)
            fields["List"]=Events(fields.GetValueOrDefault("List")).Cast<object>().Append(preview).ToArray();
        // local-kvk-combat-v1 honour roll and local-kvk-season-v1 KvK events, each once.
        if(api=="ApiEventListNtf")
            foreach(var kvk in KvkEvents(me))
                if(!Events(fields.GetValueOrDefault("List")).Any(x=>Equals(x.GetValueOrDefault("ID"),kvk["ID"])))
                    fields["List"]=Events(fields.GetValueOrDefault("List")).Cast<object>().Append(kvk).ToArray();
        // 1203 PlayerEventAck (full player state): the KvK events' progress too.
        if(api=="ApiPlayerEventAck")
            foreach(var state in KvkPlayers(me))
                if(!Events(fields.GetValueOrDefault("Events")).Any(x=>Equals(x.GetValueOrDefault("EventId"),state["EventId"])))
                    fields["Events"]=Events(fields.GetValueOrDefault("Events")).Cast<object>().Append(state).ToArray();
    }
}
