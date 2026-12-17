using System.Globalization;
using System.Text.Json;

// Protocol side of local-events-v1 (client 1.1.12.20; EventHandler.ls, EventData.ls,
// UIObjectAllUIEventMainPage_MonthlySignin/FortuneWheel/Stage.ls, NetCallbacks.ls):
// - The client never sends ApiEventListReq 1200; the server pushes ApiEventListNtf
//   1201 after the LoginAck (HandleEventListNtf requires hasGotFullDataFromServer).
// - EventX times are SECONDS (pages compare with GameTimer:ServerTime()*0.001);
//   TimeSpan is MINUTES (MonthlySignin.GetDayIndex divides by TimeSpan*60; 1440 = day).
// - PlayerEventTask.TaskStatus: >=0 progress, -1 finished (claimable), -2 claimed.
// - 1204/1218/7780 callbacks expect ApiCommAck{Api,Code=OK}; 1398 has its own Ack.
// - FortuneWheel: Turntable entries with Cycle 1 are the 12 slots, Cycle n>=2 phase
//   chests (GemCost = spin threshold); the spin result arrives as 1217 whose
//   EventName must not be Monopoly/MagicCabin/gift boxes.
public sealed record LocalEventReply(byte[] Head,long ItemEventId,byte[] Tail);

public sealed class LocalEventWire(VersionedProtocolAdapter protocol,LocalEventStore store)
{
    public static readonly HashSet<int> Apis=[1200,1202,1204,1205,1209,1216,1218,1398,2107,3947,7780,9985,220,225,..LocalEventGacha.Apis];
    // local-event-gacha-v1 requests (LocalEventGacha.Apis) are answered by the gacha part of this wire.
    private readonly LocalEventGacha _gacha=new(protocol,store);
    public LocalEventGacha Gacha=>_gacha;
    // ApiUseItemReq 100 of an active feed page's item (PurchasePlantTree, Christmas, Turkey, ...): asked by the socket before item use.
    public bool FeedsItem(VersionedProtocolAdapter.GatewayFrame frame)=>_gacha.Feeds(frame);
    private const int Ok=LocalEventStore.Ok;
    // CommonDefine.ls: Event_Unlock_Level=4. UIObjectMapHudPanel_TemplateEvent proto 2 shows the HUD event
    // entrance (MapHudPanel_Event_Entrance_<EventTabType>) only when GetMyCityLevel()>=4 (6 in SLG2) and
    // GetSideListData(tab) is not empty; proto 98/204 re-inits it when the City Hall reaches that level.
    public const int ClientEventUnlockCityLevel=4;
    // EventHandler.GetEventTabType (proto 39): an event whose TargetServerId differs from the
    // player's OriServerId (LoginAck sends 1) is treated as cross-server and falls to the LostLand
    // tab, so it never appears in the Normal side list. Absent int32 decodes as 0 in the client.
    public const int OriServerId=1;
    public LocalEventStore Store=>store;
    public static bool Handles(int api)=>Apis.Contains(api);
    public byte[] Ack(int api,int code)=>protocol.Frame("ApiCommAck",new Dictionary<string,object?>{["Api"]=api,["Code"]=code});
    private static long Sec(long ms)=>ms/1000;
    private static Dictionary<string,object?> Loot(LocalLoot l)=>new(){["Type"]=l.Type,["SubType"]=l.SubType,["Value"]=l.Value};
    private static object[] Loots(IEnumerable<LocalLoot> l)=>l.Select(v=>(object)Loot(v)).ToArray();

    // ---- EventX ----------------------------------------------------------------------------
    private static readonly HashSet<string> IntConst=["Sort","DailyRefresh","AllGroupLimit","StreamingEnable","HQLevel","Tag","LootPlaceholder","MainEventId","EventDeco"];
    private static Dictionary<string,object?> Const(LocalEventDef d)
    {
        var c=new Dictionary<string,object?>{["ID"]=d.ConstId,["Sort"]=0,["MainNameColor"]="FFFFFF",["SubNameColor"]="000000",["TaskCntLoot"]="[]",
            ["HQLevel"]=1,["DailyRefresh"]=0,["SideBarIcon"]="img_iconEventSubject79",["TopBackground"]="img_EventBanner12",["SideBarName"]="",["MainName"]=d.EventName,
            ["SubName"]="",["Info"]="",["CalenderDesc"]="",["PreviewText"]="",["CloseText"]="",["ShowItem"]="",["RankShowItem"]="",["LeaderboardRewardDesc"]=""};
        foreach(var (k,v) in d.Const)
            c[k]=k=="RankTimeOrder"?v.GetBoolean():IntConst.Contains(k)?v.GetInt32():v.ValueKind==JsonValueKind.String?v.GetString():v.GetRawText();
        return c;
    }
    private static Dictionary<string,object?> Task(int id,long value,string title,string pars,IEnumerable<LocalLoot> loots)=>new()
        {["TaskID"]=id,["Value"]=value,["LC_Title"]=title,["LC_Title_Params"]=pars,["Loots"]=Loots(loots),["TaskBtnType"]=3,["GotoType"]=""};
    // Bracket rows: "Rank {p1}" (LC_EVENT_LEADERBOARD_SINGLE) for one rank, "Rank {p1} - Rank {p2}" (LC_EVENT_LEADERBOARD_MULTI)
    // for a range; overall brackets "Individual Rank: {p1}" (LC_EVENT_PERSONALRANK_GENERAL, range as "a-b"). Value 1.
    private static IEnumerable<object> RankRewardTasks(LocalRankReward[] brackets,int baseId,string single)=>brackets.Select((b,k)=>
    {
        string F(long v)=>v.ToString(CultureInfo.InvariantCulture);
        var (title,pars)=b.From==b.To?(single,"["+F(b.From)+"]"):single=="LC_EVENT_LEADERBOARD_SINGLE"?("LC_EVENT_LEADERBOARD_MULTI","["+F(b.From)+","+F(b.To)+"]"):(single,"["+F(b.From)+"-"+F(b.To)+"]");
        return (object)Task(baseId+k+1,1,title,pars,b.Loots);
    });
    private static Dictionary<string,object?> Rank(string key,IEnumerable<LocalRankReward> rewards)=>new()
    {
        ["SubjectType"]=1,["RankKey"]=key,
        ["Rewards"]=rewards.Select(r=>(object)new Dictionary<string,object?>{["From"]=r.From,["To"]=r.To,["LC_Title"]="",["LC_Title_Params"]="",["Loots"]=Loots(r.Loots)}).ToArray()
    };
    private Dictionary<string,object?> Base(LocalEventInstance i,string id,long open,long end)=>new()
    {
        ["ID"]=id,["Episode"]=i.Episode,["EventName"]=i.Def.EventName,["UIType"]=i.Def.UiType,["TimeSpan"]=(long)i.Def.TimeSpanMinutes,
        ["PreShowTime"]=Sec(i.PreShowMs),["OpenTime"]=Sec(open),["EndTime"]=Sec(end),["CloseTime"]=Sec(i.CloseMs),["TaskHidden"]=false,
        ["Subject"]="player",["Const"]=Const(i.Def),["TargetServerId"]=OriServerId,
        // Event calendar (EventHandler.IsEventOnSchedule, proto 73): an event gets a calendar bar only with PreWeekShowX and a
        // PreWeekShow.ShowTime <= now; without them the weekly calendar stays empty (client test 2026-10-08-event-gacha).
        ["PreWeekShowX"]=true,["PreWeekShow"]=new Dictionary<string,object?>{["ShowTime"]=Math.Max(1,Sec(i.PreShowMs))}
    };
    public Dictionary<string,object?> EventX(LocalEventInstance i)
    {
        var d=i.Def;var x=Base(i,d.Id,i.OpenMs,i.EndMs);
        if(d.Login is { } login)
        {
            x["Tasks"]=login.Days.Select((l,n)=>(object)Task(n+1,1,"LC_EVENT_MONTHLYSIGNIN_SIGNINDAY_SINGLE","["+(n+1).ToString(CultureInfo.InvariantCulture)+"]",l)).ToArray();
            x["CustomData"]=JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string,object>{["resign_gem"]=login.ResignGems});
        }
        if(d.Wheel is { } w)
        {
            var total=w.Slots.Sum(s=>(long)s.Weight);var limit=w.TotalTimes>0?w.TotalTimes:9999;
            var entries=w.Slots.Select((s,n)=>(object)new Dictionary<string,object?>{["Cycle"]=1,["Loots"]=new object[]{Loot(s.Loot)},["GemCost"]=w.GemCost,
                ["Times5Cost"]=w.Times5Cost,["TotalTime"]=limit,["Odd"]=(int)(s.Weight*10000/total),["GachaId"]=n+1}).ToList();
            entries.AddRange(w.Phases.Select(p=>(object)new Dictionary<string,object?>{["Cycle"]=p.Index+1,["Loots"]=Loots(p.Loots),["GemCost"]=p.Spins,
                ["Times5Cost"]=w.Times5Cost,["TotalTime"]=limit}));
            x["Turntable"]=entries.ToArray();
        }
        if(d.Template==LocalEventTemplate.Mightiest)
        {
            x["RankPlayer"]=Rank(d.TotalRankKey,d.TotalRankRewards);
            x["SubEvents"]=i.Stages.Select(s=>(object)Stage(i,s)).ToArray();
        }
        if(d.Template==LocalEventTemplate.Tasks)
        {
            // UIObjectAllUIEventMainPage_NORMAL: one ListBarType1 row per task (LC_Title/LC_Title_Params, Value =
            // target, Loots, claim via 1204); DailyRefresh 1 shows the daily reset line; RankPlayer adds the leaderboard button.
            var tasks=d.Tasks.Select(t=>(object)Task(t.TaskId,t.Target,t.Title,t.TitleParams,t.Loots)).ToList();
            if(d.RankRules.Length>0)
            {
                x["RankPlayer"]=Rank(d.TotalRankKey,d.TotalRankRewards);
                if(store.NowMs>=LocalEventStore.RankingEndMs(i))tasks.AddRange(RankRewardTasks(d.TotalRankRewards,LocalEventCatalog.TotalRankTaskBase,"LC_EVENT_PERSONALRANK_GENERAL"));
            }
            x["Tasks"]=tasks.ToArray();
            ((Dictionary<string,object?>)x["Const"]!)["DailyRefresh"]=d.DailyReset?1:0;
            x["CustomData"]=System.Text.Encoding.UTF8.GetBytes("{}");
        }
        if(d.Exchanges.Length>0)
            x["Exchanges"]=d.Exchanges.Select(e=>(object)new Dictionary<string,object?>{["ExchangeId"]=e.Id,["Limit"]=e.Limit,["Need"]=Loots(e.Need),
                ["To"]=Loots(e.To),["Vip"]=e.Vip,["CityLevel"]=e.CityLevel,["OrderId"]=e.Id}).ToArray();
        if(d.Gacha is { } gacha)_gacha.EventX(x,i,gacha);
        // local-ceroli-v2: the legendary Ceroli stage shows only with a non-empty HeroModeSkill on the TeamDungeon event
        // (TeamDungeonHandler.IsOpenLegendDifficulty, proto 119; plus HeroKvkState >= 2).
        if(d.UiType=="TeamDungeon" && LocalCeroliService.Current?.Rules.Settings.Legend is { } legend)x["HeroModeSkill"]=LocalCeroliWire.HeroModeSkills(legend);
        return x;
    }
    private Dictionary<string,object?> Stage(LocalEventInstance i,LocalStageInstance s)
    {
        var x=Base(i,s.Id,s.OpenMs,s.EndMs);
        ((Dictionary<string,object?>)x["Const"]!)["MainName"]=s.Def.Title;
        var tasks=s.Def.Tasks.Select(t=>(object)Task(t.TaskId,t.Points,t.Title,t.TitleParams,t.Loots)).ToList();
        // v2: rank reward brackets become claimable rows after the stage (overall: last stage after the event) ended.
        var now=store.NowMs;
        if(now>=s.EndMs)tasks.AddRange(RankRewardTasks(s.Def.RankRewards,LocalEventCatalog.StageRankTaskBase,"LC_EVENT_LEADERBOARD_SINGLE"));
        if(now>=LocalEventStore.RankingEndMs(i) && s==i.Stages[^1])tasks.AddRange(RankRewardTasks(i.Def.TotalRankRewards,LocalEventCatalog.TotalRankTaskBase,"LC_EVENT_PERSONALRANK_GENERAL"));
        x["Tasks"]=tasks.ToArray();
        x["ScoreRules"]=s.Def.Rules.Select(r=>(object)new Dictionary<string,object?>{["ID"]=r.Id,["ScoreRuleID"]=r.RuleId,["LC_Title"]=r.Title,
            ["LC_Title_Params"]=r.TitleParams,["PointType"]=1,["Value"]=r.Points}).ToArray();
        x["RankPlayer"]=Rank(i.Def.RankKey(s.Def.Index),s.Def.RankRewards);
        return x;
    }
    public byte[] List(LocalEventInstance[] events)=>protocol.Frame("ApiEventListNtf",new Dictionary<string,object?>{
        ["List"]=events.Select(e=>(object)EventX(e)).ToArray(),["Logs"]=Array.Empty<object>()});
    public byte[] Update(LocalEventInstance[] events)=>protocol.Frame("ApiEventListUpdateNtf",new Dictionary<string,object?>{
        ["List"]=events.Select(e=>(object)EventX(e)).ToArray(),["Logs"]=Array.Empty<object>()});
    public byte[] Delete(string[] ids)=>protocol.Frame("ApiEventListDelNtf",new Dictionary<string,object?>{["Ids"]=ids,["Manual"]=false});

    // ---- PlayerEvent ----------------------------------------------------------------------------
    public Dictionary<string,object?> Player(LocalPlayerEventState s)
    {
        var p=new Dictionary<string,object?>{["EventId"]=s.EventId,["TaskLootStatus"]=0,
            ["Tasks"]=s.Tasks.Select(t=>(object)new Dictionary<string,object?>{["TaskId"]=t.TaskId,["TaskStatus"]=t.Status}).ToArray(),
            ["Exchanges"]=s.Exchanges.Select(e=>(object)new Dictionary<string,object?>{["ExchangeId"]=e.Id,["Cnt"]=e.Count}).ToArray(),
            ["ResignTimes"]=s.ResignTimes,["TargetServerId"]=OriServerId};
        if(s.Score is long score){p["TaskScore"]=score;p["RankScore"]=score;}
        if(s.Wheel is { } w)p["Turntable"]=new Dictionary<string,object?>{["CurrentTime"]=w.CurrentTime,["CurrentFree"]=w.CurrentFree,
            ["CurrentHalf"]=w.CurrentHalf,["PhaseLootCnt"]=w.PhaseLootCnt,["AllTime"]=w.AllTime};
        if(s.Extra is { } extra)foreach(var (k,v) in extra)p[k]=v;
        return p;
    }
    public byte[] PlayerAck(LocalPlayerEventState[] states)=>protocol.Frame("ApiPlayerEventAck",new Dictionary<string,object?>{
        ["Events"]=states.Select(s=>(object)Player(s)).ToArray(),["DataTime"]=Sec(store.NowMs)});
    public byte[] PlayerNtf(LocalPlayerEventState[] states)=>states.Length==0?[]:protocol.Frame("ApiPlayerEventNtf",new Dictionary<string,object?>{
        ["Events"]=states.Select(s=>(object)Player(s)).ToArray()});
    public byte[] Resources(LocalRewardResult? r)=>r is null || r.Resources.Length==0?[]:
        protocol.Frame("ApiResourceNtf",new Dictionary<string,object?>{["Res"]=r.Resources.OrderBy(v=>v.Type)
            .Select(v=>(object)new Dictionary<string,object?>{["Type"]=v.Type,["Value"]=v.After}).ToArray()});
    public byte[] DailyGift(string api,LocalDailyGift g)=>protocol.Frame(api,new Dictionary<string,object?>{
        ["Loots"]=new Dictionary<string,object?>{["Loots"]=Loots(g.Loots)},["Opened"]=g.Opened,["NextUpdateTime"]=g.NextUpdateMs});

    // Login push: event list, the player's states, daily gift.
    public byte[] Login(long character)
    {
        var visible=store.Visible();
        var bytes=new MemoryStream();
        bytes.Write(List(visible));
        if(store.DailyGift(character) is { } gift)bytes.Write(DailyGift("ApiDailyFreeGiftNtf",gift));
        return bytes.ToArray();
    }

    private static string Str(IReadOnlyDictionary<string,object?> f,string n)=>f.GetValueOrDefault(n) as string??"";
    private static long Long(IReadOnlyDictionary<string,object?> f,string n)=>f.GetValueOrDefault(n) is { } v and not string?Convert.ToInt64(v,CultureInfo.InvariantCulture):0;
    private static bool Bool(IReadOnlyDictionary<string,object?> f,string n)=>f.GetValueOrDefault(n) is true;

    // One request; Head precedes the item delivery of ItemEventId, Tail follows it.
    public LocalEventReply Handle(VersionedProtocolAdapter.GatewayFrame frame,long account,long character)
    {
        var f=frame.Fields??new Dictionary<string,object?>();
        // local-event-gacha-v1: turntable requests of jar pages (EquipmentJar2) and box openings of BlindBox pages (1205) use their own rules.
        if(frame.ApiId is 1216 or 1218 or 1205 && _gacha.Turntable(frame,account,character) is { } jar)return jar;
        switch(frame.ApiId)
        {
            case 1200:return new(List(store.Visible()),0,[]);
            // Leaderboard history (EventHandler.FetchLeaderboardHistory, expects ApiEventHistroyAck /
            // ApiEventHistoryMergeAck); no finished local rankings are kept yet (E3).
            case 1209:return new(protocol.Frame("ApiEventHistroyAck",new Dictionary<string,object?>{["History"]=Array.Empty<object>()}),0,[]);
            case 3947:return new(protocol.Frame("ApiEventHistoryMergeAck",new Dictionary<string,object?>{["History"]=Array.Empty<object>()}),0,[]);
            case 1202:
            {
                var ids=(f.GetValueOrDefault("EventIds") as List<object?>)?.OfType<string>().ToArray()??[];
                return new(PlayerAck(store.States(character,ids)),0,[]);
            }
            case 1204:return Reward(frame.ApiId,store.Claim(account,character,Str(f,"EventId"),(int)Long(f,"TaskId")),character);
            case 7780:
            case 9985:return Reward(frame.ApiId,store.Resign(account,character,Str(f,"EventId"),(int)Long(f,"TaskId")),character);
            case 1205:return Reward(frame.ApiId,store.Exchange(account,character,Str(f,"EventId"),(int)Long(f,"ExchangeId"),Math.Max(1,(int)Long(f,"Cnt"))),character);
            case 1218:return Reward(frame.ApiId,store.PhaseLoot(account,character,Str(f,"EventId"),(int)Long(f,"PhaseLoot")),character);
            case 1398:
            {
                var id=Str(f,"EventId");var list=(f.GetValueOrDefault("TaskList") as List<object?>)?.Select(v=>Convert.ToInt32(v,CultureInfo.InvariantCulture)).Distinct().ToArray()??[];
                var actions=list.Select(t=>store.Claim(account,character,id,t)).ToArray();
                var head=new MemoryStream();long item=0;var loots=new List<LocalLoot>();
                foreach(var a in actions.Where(a=>a.Code==Ok)){head.Write(Resources(a.Reward));item=Math.Max(item,a.Reward?.ItemEventId??0);loots.AddRange(a.Loots);}
                var tail=new MemoryStream();
                tail.Write(PlayerNtf(store.States(character,[id])));
                tail.Write(protocol.Frame("ApiPlayerEventMultiLootGetAck",new Dictionary<string,object?>{["Code"]=actions.Any(a=>a.Code==Ok)?Ok:LocalEventStore.Forbidden,
                    ["TaskList"]=list,["TaskStatus"]=actions.Select(a=>a.Code==Ok?-2:-1).ToArray()}));
                return new(head.ToArray(),item,tail.ToArray());
            }
            case 1216:
            {
                var id=Str(f,"EventId");var a=store.Spin(account,character,id,Bool(f,"Time5s"));
                if(a.Code!=Ok)return new(Ack(1216,a.Code),0,[]);
                var tail=new MemoryStream();
                tail.Write(PlayerNtf(store.States(character,[id])));
                var cost=a.Reward?.Resources.Where(r=>r.Type==5).Sum(r=>r.Before-r.After)??0;
                tail.Write(protocol.Frame("ApiPlayerEventGachaTurntableNtf",new Dictionary<string,object?>{
                    ["LootsArray"]=a.Loots.Select(l=>(object)new Dictionary<string,object?>{["Loots"]=new object[]{Loot(l)}}).ToArray(),
                    ["CostGem"]=Math.Max(0,cost),["EventName"]=a.Instance!.Def.EventName,["CostType"]=0}));
                tail.Write(Ack(1216,Ok));
                return new(Resources(a.Reward),a.Reward?.ItemEventId??0,tail.ToArray());
            }
            case 2107:
            {
                var (a,gift)=store.ClaimDailyGift(account,character);
                if(gift is null)return new(Ack(2107,a.Code),0,[]);
                return new(Resources(a.Code==Ok?a.Reward:null),a.Code==Ok?a.Reward?.ItemEventId??0:0,DailyGift("ApiGetDailyFreeGiftAck",gift));
            }
            case 220:
            {
                var rank=store.Ranking(Str(f,"RankName"),character);
                var from=Math.Max(1,Long(f,"From"));var to=Math.Max(from,Long(f,"To"));
                return new(protocol.Frame("ApiRankListAck",RankList(rank,from,to)),0,[]);
            }
            case 225:
            {
                var names=(f.GetValueOrDefault("RankNames") as List<object?>)?.OfType<string>().ToArray()??[];
                var from=Math.Max(1,Long(f,"From"));var to=Math.Max(from,Long(f,"To"));
                return new(protocol.Frame("ApiRankBriefAck",new Dictionary<string,object?>{["Lists"]=names.Select(n=>
                {
                    var rank=store.Ranking(n,character);var list=RankList(rank,from,to);
                    list["RankName"]=n;list["Total"]=(long)(rank?.Rows.Length??0);return (object)list;
                }).ToArray()}),0,[]);
            }
            default:
                if(LocalEventGacha.Apis.Contains(frame.ApiId) || frame.ApiId==100 && _gacha.Feeds(frame))return _gacha.Handle(frame,account,character);
                throw new InvalidDataException("Unhandled event API");
        }
    }
    private LocalEventReply Reward(int api,LocalEventAction a,long character)
    {
        if(a.Code!=Ok)return new(Ack(api,a.Code),0,[]);
        var tail=new MemoryStream();
        if(a.EventId is { Length:>0 } id)
        {
            tail.Write(PlayerNtf(store.States(character,[id])));
            if(a.Loots.Length>0)tail.Write(protocol.Frame("ApiGsPlayerEventLootNtf",new Dictionary<string,object?>{["Loots"]=Loots(a.Loots),
                ["EventId"]=id,["TaskId"]=a.TaskId,["EventName"]=a.Instance?.Def.EventName??""}));
        }
        tail.Write(Ack(api,Ok));
        return new(Resources(a.Reward),a.Reward?.ItemEventId??0,tail.ToArray());
    }
    private Dictionary<string,object?> RankList((LocalRankRow[] Rows,LocalRankRow? Self)? rank,long from,long to)
    {
        Dictionary<string,object?> Item(LocalRankRow r)=>new(){["Id"]=LocalEventStore.PlayerId(r.Character),["Rank"]=r.Rank,["Score"]=r.Score,["PreRank"]=0L,
            ["Value"]=protocol.Encode("RankDataPlayer",new Dictionary<string,object?>{["Name"]=r.Name,["Avatar"]=LocalAvatar.Of(r.Character,""),["TownCenterLevel"]=r.CityLevel,["OriServerId"]=1})};
        var d=new Dictionary<string,object?>{["List"]=(rank?.Rows??[]).Where(r=>r.Rank>=from && r.Rank<=to).Select(r=>(object)Item(r)).ToArray()};
        if(rank?.Self is { } self)d["SelfItem"]=Item(self);
        return d;
    }
}
