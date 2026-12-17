using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

// Own event rules local-events-v1 (docs/local-rules/events.md). The original
// client has no event tables: the server sends every event as EventX. The
// catalogue (config/local-events.json) defines schedules, tasks, rewards,
// exchanges, wheel and stage rankings. It is enabled only by the "events"
// section of ROK_LOCAL_GAME_RULES; without it nothing changes.
public sealed record LocalEventSettings(string Revision,string CatalogPath,bool ProgressBus,bool ItemRewards)
{
    public const string ExpectedRevision="local-events-v1";
    public static LocalEventSettings? Current {get;} = Load(Environment.GetEnvironmentVariable("ROK_LOCAL_GAME_RULES"));
    public static LocalEventSettings? Load(string? rulesPath)
    {
        if(string.IsNullOrWhiteSpace(rulesPath))return null;
        using var doc=JsonDocument.Parse(File.ReadAllBytes(rulesPath));
        var root=doc.RootElement;
        if(root.GetProperty("clientBuild").GetString()!="1.1.12.20")throw new InvalidDataException("Local event rules require client 1.1.12.20");
        if(!root.TryGetProperty("events",out var e) || !e.GetProperty("enabled").GetBoolean())return null;
        if(e.GetProperty("revision").GetString()!=ExpectedRevision)throw new InvalidDataException("Unknown local event rule revision");
        var catalog=e.GetProperty("catalog").GetString()??throw new InvalidDataException("Event catalogue path required");
        if(!Path.IsPathRooted(catalog))catalog=Path.Combine(Path.GetDirectoryName(Path.GetFullPath(rulesPath))!,catalog);
        return new(ExpectedRevision,catalog,e.GetProperty("progressBus").GetBoolean(),e.GetProperty("itemRewards").GetBoolean());
    }
}

// Gacha: event gacha pages of local-event-gacha-v1 (LocalEventGacha.cs, docs/local-rules/event-gacha.md).
// Display (local-ceroli-v1): an event page without tasks/rewards of its own, e.g. UIType "TeamDungeon" (Ceroli Crisis entry).
public enum LocalEventTemplate{LoginMonth,Wheel,Mightiest,Exchange,Tasks,Display,Gacha}

public sealed record LocalEventSchedule(string Mode,double StartOffsetHours,double DurationHours,double CloseAfterHours,double PreShowHours,
    double? RepeatEveryHours,string? Weekday,double StartHourUtc,string? OpenUtc);
// Level: exact level/tier; with LevelMax a range Level..LevelMax (e.g. barbarian levels 1-5).
public sealed record LocalScoreRule(string Id,int RuleId,string Kind,int? SubType,int? Level,long Points,long Per,string Title,string TitleParams,bool ScaleByLevel=false,int? LevelMax=null);
public sealed record LocalPointTask(int TaskId,long Points,LocalLoot[] Loots,string Title,string TitleParams);
public sealed record LocalRankReward(long From,long To,LocalLoot[] Loots);
public sealed record LocalStageDef(int Index,double DurationHours,string Title,LocalScoreRule[] Rules,LocalPointTask[] Tasks,LocalRankReward[] RankRewards);
public sealed record LocalWheelSlot(LocalLoot Loot,int Weight);
public sealed record LocalWheelPhase(int Index,long Spins,LocalLoot[] Loots);
public sealed record LocalWheelDef(long GemCost,long Times5Cost,int TotalTimes,int DailyFree,int DailyHalf,LocalWheelSlot[] Slots,LocalWheelPhase[] Phases);
public sealed record LocalExchangeDef(int Id,int Limit,string Period,LocalLoot[] Need,LocalLoot[] To,int Vip,int CityLevel);
public sealed record LocalLoginDef(long[] ResignGems,LocalLoot[][] Days);
// local-events-v2 task events (UIType NORMAL): progress from real game facts in the event window
// (or the current reset day with dailyReset). SubTypes empty = any; Level = exact tier for "train",
// minimum level otherwise (build/research/barbarian/gather resource level).
public sealed record LocalTaskDef(int TaskId,string Kind,long Target,int[] SubTypes,int? Level,LocalLoot[] Loots,string Title,string TitleParams,bool AutoGrant=false);
public sealed record LocalEventDef(string Id,LocalEventTemplate Template,string EventName,string UiType,int ConstId,int TimeSpanMinutes,
    LocalEventSchedule Schedule,IReadOnlyDictionary<string,JsonElement> Const,LocalLoginDef? Login,LocalWheelDef? Wheel,
    LocalStageDef[] Stages,LocalRankReward[] TotalRankRewards,LocalExchangeDef[] Exchanges,string RankKeyPrefix)
{
    public LocalTaskDef[] Tasks {get;init;}=[];
    public bool DailyReset {get;init;}
    // Leaderboard of a task event: score rules like a Mightiest stage over the event window minus RankClaimHours
    // (the last hours of the still Active event are the claim time of the rank rows).
    public LocalScoreRule[] RankRules {get;init;}=[];
    public double RankClaimHours {get;init;}
    // local-event-gacha-v1: page-specific definition of a gacha template (null for the base templates).
    public LocalGachaDef? Gacha {get;init;}
    public string Source=>"event:"+Id;
    public string StageId(int stage)=>Id+"-s"+stage.ToString(CultureInfo.InvariantCulture);
    public string RankKey(int stage)=>RankKeyPrefix+"st"+stage.ToString(CultureInfo.InvariantCulture);
    public string TotalRankKey=>RankKeyPrefix+"all";
    public bool Ranked=>Template==LocalEventTemplate.Mightiest || RankRules.Length>0;
}
public sealed record LocalStageInstance(LocalStageDef Def,string Id,long OpenMs,long EndMs);
public sealed record LocalEventInstance(LocalEventDef Def,int Cycle,long PreShowMs,long OpenMs,long EndMs,long CloseMs,LocalStageInstance[] Stages)
{
    public int Episode=>Cycle+1;
    public string CycleKey=>"c"+Cycle.ToString(CultureInfo.InvariantCulture);
    // Client TaskState/EventStatus (EventData.ls): Wait 1, PreShow 2, Active 3, Finish 4, Close 5.
    public int Status(long now)=>now<PreShowMs?1:now<OpenMs?2:now<EndMs?3:now<CloseMs?4:5;
    // Day index as the client's MonthlySignin.GetDayIndex: ceil((now-open)/(TimeSpan*60)),
    // with open floored to the day start when TimeSpan is 1440 minutes.
    public int DayIndex(long now,LocalResetClock clock)
    {
        var open=Def.TimeSpanMinutes==1440?clock.DayStartMs(clock.DayIndex(OpenMs)):OpenMs;
        var span=Def.TimeSpanMinutes*60_000L;
        return (int)Math.Max(1,(now-open+span-1)/span);
    }
}

public sealed class LocalEventCatalog
{
    public const string ExpectedRevision="local-events-v1";
    // v2 adds task events, battle/power/login facts, reward groups and rank reward tasks.
    public const string RevisionV2="local-events-v2";
    // Fact kinds of the event engine: the progress bus kinds plus facts the event store derives itself.
    //   barbarian  level=barbarian level, amount=1 per won barbarian battle (local_combat_battles)
    //   kill_units level=enemy unit tier, amount=enemy units killed or severely wounded in PvP (local_pvp_battles)
    //   power      power increase from the store's own power samples (local_event_power)
    //   login      amount=1 per reset day with a login (local_event_logins)
    public static readonly string[] Kinds=[..LocalProgressBus.Kinds,"barbarian","kill_units","power","login"];
    // Task IDs of rank reward brackets (claimable tasks once a ranking has ended): stage k -> 100+k, overall -> 200+k.
    public const int StageRankTaskBase=100,TotalRankTaskBase=200;
    private static readonly HashSet<string> ConstFields=new(StringComparer.Ordinal){"Sort","PreviewText","CloseText","TopBackground","SideBarIcon","MainName",
        "MainNameColor","SubName","SubNameColor","LeaderboardRewardDesc","Info","RankMailTitle","RankMailSubtitle","RankMailDESC","RankMailEventName",
        "Hero","ShowItem","RankShowItem","TaskCntLoot","DailyRefresh","SideBarName","CalenderDesc","AllGroupLimit","StreamingEnable","HQLevel",
        "PkgRule","Tag","RankTimeOrder","LootPlaceholder","MainEventId","EventDeco","EventIapKey","SelectConds"};
    private static readonly string[] Forbidden=["as","ks","gs","side","legion","server:","resocial2"];
    public string Revision {get;}
    public string Sha256 {get;}
    public LocalResetClock Reset {get;}
    public LocalLoot[]? DailyGift {get;}
    public string AnchorMode {get;}
    public string? AnchorUtc {get;}
    public bool AlignAnchorToDay {get;}
    public LocalEventDef[] Events {get;}

    private LocalEventCatalog(string revision,string sha,LocalResetClock reset,LocalLoot[]? gift,string anchorMode,string? anchorUtc,bool align,LocalEventDef[] events)
    {Revision=revision;Sha256=sha;Reset=reset;DailyGift=gift;AnchorMode=anchorMode;AnchorUtc=anchorUtc;AlignAnchorToDay=align;Events=events;}

    [ThreadStatic] private static IReadOnlyDictionary<int,LocalLoot[]>? _groups;
    // rewardGroups: the client's rewards_Rewards (ID -> loots); loot entries {"reward":ID} expand to that group.
    public static LocalEventCatalog Load(string path,Func<LocalLoot,bool> admitted,IReadOnlyDictionary<int,LocalLoot[]>? rewardGroups=null)
    {
        _groups=rewardGroups;
        try{return LoadCore(path,admitted);}finally{_groups=null;}
    }
    private static LocalEventCatalog LoadCore(string path,Func<LocalLoot,bool> admitted)
    {
        var bytes=File.ReadAllBytes(path);
        using var doc=JsonDocument.Parse(bytes,new JsonDocumentOptions{CommentHandling=JsonCommentHandling.Skip,AllowTrailingCommas=true});
        var root=doc.RootElement;
        if(root.GetProperty("clientBuild").GetString()!="1.1.12.20")throw new InvalidDataException("Event catalogue requires client 1.1.12.20");
        var revision=root.GetProperty("revision").GetString();
        if(revision is not (ExpectedRevision or RevisionV2))throw new InvalidDataException("Unknown event catalogue revision");
        var reset=root.GetProperty("reset");
        var offset=reset.GetProperty("dayOffsetSeconds").GetInt32();
        if(offset is <0 or >=86400)throw new InvalidDataException("Day offset must be within one day");
        var week=Enum.Parse<DayOfWeek>(reset.GetProperty("weekStartsOn").GetString()??"Monday",true);
        var anchor=root.GetProperty("anchor");
        var anchorMode=anchor.GetProperty("mode").GetString()??"";
        if(anchorMode is not ("first-start" or "fixed"))throw new InvalidDataException("Anchor mode must be first-start or fixed");
        var anchorUtc=anchorMode=="fixed"?anchor.GetProperty("utc").GetString():null;
        if(anchorUtc is not null)_=DateTimeOffset.Parse(anchorUtc,CultureInfo.InvariantCulture);
        LocalLoot[]? gift=null;
        if(root.TryGetProperty("dailyGift",out var g) && g.GetProperty("enabled").GetBoolean())gift=Loots(g.GetProperty("loots"),admitted,"daily gift");
        var events=root.GetProperty("events").EnumerateArray().Select(e=>Event(e,admitted,revision!)).ToArray();
        if(events.Select(e=>e.Id).Distinct().Count()!=events.Length || events.Select(e=>e.ConstId).Distinct().Count()!=events.Length ||
           events.Select(e=>e.RankKeyPrefix).Distinct().Count()!=events.Length)
            throw new InvalidDataException("Event IDs, const IDs and rank key prefixes must be unique");
        return new(revision,Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)).ToLowerInvariant(),new(offset,week),gift,
            anchorMode,anchorUtc,anchor.GetProperty("alignToDay").GetBoolean(),events);
    }

    private static LocalEventDef Event(JsonElement e,Func<LocalLoot,bool> admitted,string revision)
    {
        var id=e.GetProperty("id").GetString()??"";
        if(!Regex.IsMatch(id,"^[a-z0-9-]{3,48}$"))throw new InvalidDataException("Event id must be lowercase [a-z0-9-]");
        var templateName=e.GetProperty("template").GetString()??"";
        var template=templateName switch
        {
            "login-month"=>LocalEventTemplate.LoginMonth,"wheel"=>LocalEventTemplate.Wheel,
            "mightiest-governor"=>LocalEventTemplate.Mightiest,"exchange"=>LocalEventTemplate.Exchange,"tasks"=>LocalEventTemplate.Tasks,"display"=>LocalEventTemplate.Display,
            _ when LocalEventGacha.IsTemplate(templateName)=>LocalEventTemplate.Gacha,
            _=>throw new InvalidDataException("Unknown event template for "+id)
        };
        var s=e.GetProperty("schedule");
        double D(string name,double fallback=0)=>s.TryGetProperty(name,out var v)?v.GetDouble():fallback;
        var schedule=new LocalEventSchedule(s.GetProperty("mode").GetString()??"",D("startOffsetHours"),D("durationHours"),D("closeAfterHours"),D("preShowHours"),
            s.TryGetProperty("repeatEveryHours",out var rep)?rep.GetDouble():null,s.TryGetProperty("weekday",out var wd)?wd.GetString():null,D("startHourUtc"),
            s.TryGetProperty("openUtc",out var ou)?ou.GetString():null);
        if(schedule.Mode is not ("anchor" or "weekly" or "absolute") || schedule.CloseAfterHours<0 || schedule.PreShowHours<0 ||
           schedule.RepeatEveryHours is <=0 || (schedule.Mode=="weekly" && schedule.Weekday is null) || (schedule.Mode=="absolute" && schedule.OpenUtc is null))
            throw new InvalidDataException("Invalid schedule for "+id);
        var consts=new Dictionary<string,JsonElement>(StringComparer.Ordinal);
        if(e.TryGetProperty("const",out var c))
            foreach(var p in c.EnumerateObject())
            {
                if(!ConstFields.Contains(p.Name))throw new InvalidDataException("Unknown EventConst field "+p.Name+" in "+id);
                consts[p.Name]=p.Value.Clone();
            }
        var prefix=e.TryGetProperty("rankKeyPrefix",out var rk)?rk.GetString()??"":"lev"+e.GetProperty("constId").GetInt32().ToString(CultureInfo.InvariantCulture);
        // The client rewrites rank names containing these markers (EventHandler.FetchLeaderboard).
        if(!Regex.IsMatch(prefix,"^[a-z0-9]{2,24}$") || Forbidden.Any(f=>prefix.Contains(f,StringComparison.Ordinal)))
            throw new InvalidDataException("Rank key prefix must avoid client markers as/ks/gs/side/legion: "+id);
        LocalLoginDef? login=null;LocalWheelDef? wheel=null;var stages=Array.Empty<LocalStageDef>();var total=Array.Empty<LocalRankReward>();
        if(template==LocalEventTemplate.LoginMonth)
        {
            var l=e.GetProperty("login");
            var days=l.GetProperty("days").EnumerateArray().Select((d,i)=>Loots(d,admitted,id+" day "+(i+1))).ToArray();
            if(days.Length is <1 or >62)throw new InvalidDataException("Login days 1..62");
            login=new(l.GetProperty("resignGems").EnumerateArray().Select(v=>v.GetInt64()).ToArray(),days);
            if(login.ResignGems.Length==0 || login.ResignGems.Any(v=>v<0))throw new InvalidDataException("Resign gem costs required");
            if(schedule.DurationHours<days.Length*24)throw new InvalidDataException("Login event shorter than its days");
        }
        if(template==LocalEventTemplate.Wheel)
        {
            var w=e.GetProperty("wheel");
            var slots=w.GetProperty("slots").EnumerateArray().Select(v=>new LocalWheelSlot(Loot(v.GetProperty("loot"),admitted,id),v.GetProperty("weight").GetInt32())).ToArray();
            // FortuneWheel.ls lays out twelve slots of 30 degrees.
            if(slots.Length!=12 || slots.Any(v=>v.Weight<0) || slots.Sum(v=>(long)v.Weight)<=0)throw new InvalidDataException("Wheel needs 12 slots with weights");
            var phases=w.TryGetProperty("phases",out var ph)?ph.EnumerateArray().Select((v,i)=>new LocalWheelPhase(i+1,v.GetProperty("spins").GetInt64(),Loots(v.GetProperty("loots"),admitted,id))).ToArray():[];
            wheel=new(w.GetProperty("gemCost").GetInt64(),w.GetProperty("times5Cost").GetInt64(),w.GetProperty("totalTimes").GetInt32(),
                w.GetProperty("dailyFree").GetInt32(),w.GetProperty("dailyHalf").GetInt32(),slots,phases);
            if(wheel.GemCost<=0 || wheel.Times5Cost<=0 || wheel.TotalTimes<0 || wheel.DailyFree is <0 or >10 || wheel.DailyHalf is <0 or >10 ||
               phases.Any(p=>p.Spins<=0) || !phases.Select(p=>p.Spins).SequenceEqual(phases.Select(p=>p.Spins).Order()))
                throw new InvalidDataException("Invalid wheel values for "+id);
        }
        if(template==LocalEventTemplate.Mightiest)
        {
            var m=e.GetProperty("mightiest");
            var ruleId=0;
            stages=m.GetProperty("stages").EnumerateArray().Select((st,i)=>new LocalStageDef(i+1,st.GetProperty("durationHours").GetDouble(),
                st.GetProperty("title").GetString()??"",
                st.GetProperty("rules").EnumerateArray().Select(r=>Rule(r,++ruleId)).ToArray(),
                st.GetProperty("tasks").EnumerateArray().Select((t,k)=>new LocalPointTask(k+1,t.GetProperty("points").GetInt64(),Loots(t.GetProperty("loots"),admitted,id),
                    t.TryGetProperty("title",out var tt)?tt.GetString()??"LC_EVENT_STRONG_GOVERNOR_POINTS_TIER":"LC_EVENT_STRONG_GOVERNOR_POINTS_TIER",
                    "["+t.GetProperty("points").GetInt64().ToString(CultureInfo.InvariantCulture)+"]")).ToArray(),
                RankRewards(st,admitted,id))).ToArray();
            // UIObjectAllUIEventMainPage_Stage picks its prefab by exactly 5 or 6 sub events.
            if(stages.Length is not (5 or 6) || stages.Any(st=>st.DurationHours<=0 || st.Rules.Length==0 || !ValidRules(st.Rules) ||
               !st.Tasks.Select(t=>t.Points).SequenceEqual(st.Tasks.Select(t=>t.Points).Order()) || st.Tasks.Any(t=>t.Points<=0) ||
               st.Tasks.Length>=StageRankTaskBase || st.RankRewards.Length>=TotalRankTaskBase-StageRankTaskBase || !ValidBrackets(st.RankRewards)))
                throw new InvalidDataException("Mightiest Governor needs 5 or 6 valid stages: "+id);
            total=RankRewards(m,admitted,id);
            if(!ValidBrackets(total))throw new InvalidDataException("Invalid overall rank brackets: "+id);
            // v2 claimHours: the event stays Active after its last stage, so the Stage page keeps its task view (proto 15
            // switches to the Finish view without task rows at EndTime) and the last/overall rank rows can be claimed.
            var claim=m.TryGetProperty("claimHours",out var ch)?ch.GetDouble():0;
            if(claim<0 || (total.Length>0 || stages[^1].RankRewards.Length>0) && claim<=0 && revision==RevisionV2)
                throw new InvalidDataException("Mightiest rank rewards need claimHours>0 (Finish view has no task rows): "+id);
            schedule=schedule with{DurationHours=stages.Sum(st=>st.DurationHours)+claim};
        }
        var taskDefs=Array.Empty<LocalTaskDef>();var rankRules=Array.Empty<LocalScoreRule>();var dailyReset=false;var rankClaim=0.0;
        if(template==LocalEventTemplate.Tasks)
        {
            taskDefs=e.GetProperty("tasks").EnumerateArray().Select(t=>new LocalTaskDef(t.GetProperty("id").GetInt32(),t.GetProperty("kind").GetString()??"",
                t.GetProperty("target").GetInt64(),
                t.TryGetProperty("subTypes",out var st)?st.EnumerateArray().Select(v=>v.GetInt32()).ToArray():t.TryGetProperty("subType",out var s1)?[s1.GetInt32()]:[],
                t.TryGetProperty("level",out var lv)?lv.GetInt32():null,Loots(t.GetProperty("loots"),admitted,id),t.GetProperty("title").GetString()??"",
                t.TryGetProperty("titleParams",out var tp)?tp.GetString()??"[]":"["+t.GetProperty("target").GetInt64().ToString(CultureInfo.InvariantCulture)+"]",
                // local-pc-share-reward-v1: the server grants the loots itself (pages without a claim button, e.g. PC_Share).
                t.TryGetProperty("autoGrant",out var ag) && ag.GetBoolean())).ToArray();
            dailyReset=e.TryGetProperty("dailyReset",out var dr) && dr.GetBoolean();
            if(taskDefs.Length is <1 or >=StageRankTaskBase || taskDefs.Select(t=>t.TaskId).Distinct().Count()!=taskDefs.Length ||
               taskDefs.Any(t=>t.TaskId is <1 or >=StageRankTaskBase || !Kinds.Contains(t.Kind) || t.Target<=0 || t.Loots.Length==0 || t.Title.Length==0 || t.AutoGrant && (t.Kind!="login" || t.Loots.Any(l=>l.Type!=1))))
                throw new InvalidDataException("Invalid tasks for "+id);
            if(e.TryGetProperty("rank",out var rank))
            {
                var ruleId=0;
                rankRules=rank.GetProperty("rules").EnumerateArray().Select(r=>Rule(r,++ruleId)).ToArray();
                total=RankRewards(rank,admitted,id);
                rankClaim=rank.TryGetProperty("claimHours",out var rc)?rc.GetDouble():0;
                if(rankRules.Length==0 || !ValidRules(rankRules) || !ValidBrackets(total) || dailyReset ||
                   total.Length>0 && rankClaim<=0 || rankClaim<0 || rankClaim>=schedule.DurationHours)
                    throw new InvalidDataException("Invalid leaderboard (rules, brackets, 0<claimHours<duration, no daily reset): "+id);
            }
        }
        var exchanges=e.TryGetProperty("exchanges",out var ex)?ex.EnumerateArray().Select(x=>new LocalExchangeDef(x.GetProperty("id").GetInt32(),
            x.GetProperty("limit").GetInt32(),x.GetProperty("period").GetString()??"",Loots(x.GetProperty("need"),admitted,id),Loots(x.GetProperty("to"),admitted,id),
            x.TryGetProperty("vip",out var vp)?vp.GetInt32():0,x.TryGetProperty("cityLevel",out var cl)?cl.GetInt32():0)).ToArray():[];
        if(exchanges.Any(x=>x.Limit<=0 || x.Period is not ("event" or "day" or "week") || x.To.Length==0) || exchanges.Select(x=>x.Id).Distinct().Count()!=exchanges.Length)
            throw new InvalidDataException("Invalid exchanges for "+id);
        if(template==LocalEventTemplate.Exchange && exchanges.Length==0)throw new InvalidDataException("Exchange event without exchanges: "+id);
        if(schedule.DurationHours<=0)throw new InvalidDataException("Event duration required: "+id);
        var span=e.TryGetProperty("timeSpanMinutes",out var ts)?ts.GetInt32():1440;
        if(span<=0)throw new InvalidDataException("TimeSpan must be positive (client divides by it)");
        var uiType=e.GetProperty("uiType").GetString()??"";
        // local-event-gacha-v1: the page definition is parsed and validated by LocalEventGacha (loots as everywhere: admitted, {reward:ID}).
        var gacha=template==LocalEventTemplate.Gacha?LocalEventGacha.Parse(templateName,uiType,e.GetProperty("gacha"),(v,where)=>Loots(v,admitted,id+" "+where),id):null;
        return new(id,template,e.GetProperty("eventName").GetString()??"",uiType,e.GetProperty("constId").GetInt32(),span,
            schedule,consts,login,wheel,stages,total,exchanges,prefix){Tasks=taskDefs,RankRules=gacha?.RankRules is { Length:>0 } gr?gr:rankRules,DailyReset=dailyReset,
            RankClaimHours=rankClaim,Gacha=gacha};
    }
    // local-event-gacha-v1: score rules and task kinds of gacha pages are parsed and validated like those of the base templates.
    internal static LocalScoreRule ParseRule(JsonElement r,int ruleId)=>Rule(r,ruleId);
    internal static bool ValidScoreRules(LocalScoreRule[] rules)=>ValidRules(rules);
    private static LocalScoreRule Rule(JsonElement r,int ruleId)=>new(r.GetProperty("id").GetString()??"",ruleId,r.GetProperty("kind").GetString()??"",
        r.TryGetProperty("subType",out var sv)?sv.GetInt32():null,r.TryGetProperty("level",out var lv)?lv.GetInt32():null,
        r.GetProperty("points").GetInt64(),r.TryGetProperty("per",out var pr)?pr.GetInt64():1,r.GetProperty("title").GetString()??"",
        r.TryGetProperty("titleParams",out var tp)?tp.GetString()??"[]":"[]",r.TryGetProperty("scaleByLevel",out var sb) && sb.GetBoolean(),
        r.TryGetProperty("levelMax",out var lm)?lm.GetInt32():null);
    private static bool ValidRules(LocalScoreRule[] rules)=>rules.All(r=>Kinds.Contains(r.Kind) && r.Kind!="login" && r.Points>0 && r.Per>0 &&
        (r.LevelMax is null || r.Level is int lo && lo<=r.LevelMax));
    // Brackets ascending, non-overlapping, ranks from 1.
    private static bool ValidBrackets(LocalRankReward[] b)=>b.All(r=>r.From>=1 && r.To>=r.From && r.Loots.Length>0) &&
        b.Zip(b.Skip(1)).All(p=>p.Second.From>p.First.To);
    private static LocalRankReward[] RankRewards(JsonElement e,Func<LocalLoot,bool> admitted,string id)=>
        e.TryGetProperty("rankRewards",out var r)?r.EnumerateArray().Select(v=>new LocalRankReward(v.GetProperty("from").GetInt64(),v.GetProperty("to").GetInt64(),
            Loots(v.GetProperty("loots"),admitted,id))).ToArray():[];
    private static LocalLoot Loot(JsonElement v,Func<LocalLoot,bool> admitted,string where)
    {
        var a=v.EnumerateArray().Select(x=>x.GetInt64()).ToArray();
        if(a.Length!=3)throw new InvalidDataException("Loot must be [type,subType,value] in "+where);
        var loot=new LocalLoot((int)a[0],(int)a[1],a[2]);
        if(!admitted(loot))throw new InvalidDataException("Loot outside resources/items_items in "+where);
        return loot;
    }
    // A loot list entry is [type,subType,value] or {"reward":ID} (an original rewards_Rewards group, resources/items only).
    private static LocalLoot[] Loots(JsonElement v,Func<LocalLoot,bool> admitted,string where)=>v.EnumerateArray().SelectMany(x=>
    {
        if(x.ValueKind!=JsonValueKind.Object)return new[]{Loot(x,admitted,where)};
        var group=x.GetProperty("reward").GetInt32();
        if(_groups is null || !_groups.TryGetValue(group,out var loots) || loots.Length==0)throw new InvalidDataException("Unknown rewards_Rewards group "+group+" in "+where);
        if(loots.Any(l=>!admitted(l)))throw new InvalidDataException("rewards_Rewards group "+group+" holds loot outside resources/items_items in "+where);
        return loots;
    }).ToArray();

    // ---- Schedule -------------------------------------------------------------------------
    // The instance visible at `now` (pre-show up to close), or null.
    public LocalEventInstance? Instance(LocalEventDef def,long anchorMs,long now)
    {
        var s=def.Schedule;
        long H(double hours)=>checked((long)Math.Round(hours*3_600_000));
        long first;long? repeat=s.RepeatEveryHours is double r?H(r):null;
        switch(s.Mode)
        {
            case "anchor":first=checked(anchorMs+H(s.StartOffsetHours));break;
            case "absolute":first=DateTimeOffset.Parse(s.OpenUtc!,CultureInfo.InvariantCulture).ToUnixTimeMilliseconds()+H(s.StartOffsetHours);break;
            default:
            {
                // Weekly: first week start at/after the anchor's week, on the configured weekday.
                var day=Reset.WeekStartDay(anchorMs);
                var target=(int)Enum.Parse<DayOfWeek>(s.Weekday!,true);
                var offset=(target-(int)Reset.WeekStart+7)%7;
                first=checked(Reset.DayStartMs(day+offset)-Reset.DayOffsetSeconds*1000L+H(s.StartHourUtc)+H(s.StartOffsetHours));
                repeat??=7L*86_400_000;
                break;
            }
        }
        var duration=H(s.DurationHours);var close=H(s.CloseAfterHours);var pre=H(s.PreShowHours);
        if(duration<=0)return null;
        long cycle=0;
        if(repeat is long every)
        {
            if(every<duration+close)throw new InvalidDataException("Repeating event overlaps its next cycle: "+def.Id);
            cycle=now<first?0:(now-first)/every;
            // The next cycle may already be in pre-show.
            var current=Build(def,(int)cycle,first+cycle*every,duration,close,pre);
            if(now<current.CloseMs && now>=current.PreShowMs)return current;
            var next=Build(def,(int)cycle+1,first+(cycle+1)*every,duration,close,pre);
            return now>=next.PreShowMs && now<next.CloseMs?next:null;
        }
        var once=Build(def,0,first,duration,close,pre);
        return now>=once.PreShowMs && now<once.CloseMs?once:null;
    }
    private static LocalEventInstance Build(LocalEventDef def,int cycle,long open,long duration,long close,long pre)
    {
        var stages=new List<LocalStageInstance>();var at=open;
        foreach(var st in def.Stages)
        {
            var len=checked((long)Math.Round(st.DurationHours*3_600_000));
            stages.Add(new(st,def.StageId(st.Index),at,at+len));at+=len;
        }
        return new(def,cycle,open-pre,open,open+duration,open+duration+close,stages.ToArray());
    }
    public LocalEventInstance[] Visible(long anchorMs,long now)=>Events.Select(e=>Instance(e,anchorMs,now)).OfType<LocalEventInstance>().ToArray();

    // Points of one fact under a stage's rules; promotions earn the difference (own rule).
    public static long Points(IReadOnlyList<LocalScoreRule> rules,LocalProgressFact f)
    {
        long Value(int level)
        {
            long sum=0;
            foreach(var r in rules)
                if(r.Kind==f.Kind && (r.SubType is null || r.SubType==f.SubType) &&
                   (r.Level is null || (r.LevelMax is int max?level>=r.Level && level<=max:r.Level==level)))
                    sum=checked(sum+r.Points*(r.ScaleByLevel?checked(f.Amount*level):f.Amount)/r.Per);
            return sum;
        }
        var points=Value(f.Level);
        if(f.Kind=="train" && f.FromLevel>0)points-=Value(f.FromLevel);
        return Math.Max(0,points);
    }
    // Progress of one fact for a task: amount when it matches kind, sub types and level
    // (train: exact tier; other kinds: minimum level). Promotions count as trained units.
    public static long Progress(LocalTaskDef t,LocalProgressFact f)
    {
        if(f.Kind!=t.Kind || t.SubTypes.Length>0 && !t.SubTypes.Contains(f.SubType))return 0;
        if(t.Level is int level && (t.Kind=="train"?f.Level!=level:f.Level<level))return 0;
        return f.Amount;
    }
    // Original items_items IDs (admitted item loot), training_Training tiers (progress bus) and
    // rewards_Rewards groups (ID -> loots of Type/SubType/Value; types other than 1/2 stay in and are refused on use).
    public static (HashSet<int> Items,Dictionary<int,int> Tiers,Dictionary<int,LocalLoot[]> Rewards) OriginalTables(string cataloguePath)
    {
        using var stream=File.OpenRead(cataloguePath);
        using var doc=JsonDocument.Parse(stream,new JsonDocumentOptions{MaxDepth=64});
        Dictionary<string,JsonElement>[] Table(string name)
        {
            var table=doc.RootElement.GetProperty("tables").EnumerateArray().Single(t=>t.GetProperty("name").GetString()==name);
            var columns=table.GetProperty("columns").EnumerateArray().Select(c=>c.GetProperty("name").GetString()!).ToArray();
            return table.GetProperty("rows").EnumerateArray().Select(r=>columns.Select((c,i)=>(c,v:r[i].Clone())).ToDictionary(x=>x.c,x=>x.v)).ToArray();
        }
        var rewards=Table("rewards_Rewards").GroupBy(r=>r["ID"].GetInt32()).ToDictionary(g=>g.Key,
            g=>g.OrderBy(r=>r["DefaultSortIndex"].GetInt64()).Select(r=>new LocalLoot(r["Type"].GetInt32(),r["SubType"].GetInt32(),r["Value"].GetInt64())).ToArray());
        return (Table("items_items").Select(r=>r["ID"].GetInt32()).ToHashSet(),LocalProgressBus.UnitTiers(Table("training_Training")),rewards);
    }
}