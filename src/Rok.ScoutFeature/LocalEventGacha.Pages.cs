using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

// local-event-gacha-v1, smaller pages:
//  fortune-cat  FortuneCat (UIType FORTUNECAT, 1213 -> 1214 ApiPlayerEventGachaCatNtf + CommAck; EventX.GachaCats by list position,
//               PlayerEvent.GachaCat{CurrentCycle (next, 1-based)}).
//  task-board   GuessingCoinTask / FestivalTurnntableTaskNew (Tasks with DailyRefresh 1 = daily tab, 2 = weekly tab; claim 1204).
//  score-chests FengRao / FengRaoValentine (ChocolateGame) / FengRaoCommon (MotherDayGame): TaskScore from score rules, 4 chests =
//               Tasks Value thresholds (1204), RankPlayer leaderboard (220; displayed score / 1e10, FengraoLeaderBoardShift).
//  display      pages without player data (EquipmentJar: title, info, countdown, button to the courier station).
public sealed partial class LocalEventGacha
{
    // ---- fortune cat -----------------------------------------------------------------------------------
    public sealed record CatCycle(long GemCost,long MinWin,long MaxWin);
    public sealed record CatDef(string UiType,CatCycle[] Cycles):LocalGachaDef("fortune-cat",UiType)
    {
        public static LocalGachaDef Parse(string uiType,JsonElement e,Func<JsonElement,string,LocalLoot[]> loots,string id)
        {
            var d=new CatDef(uiType,e.GetProperty("cycles").EnumerateArray().Select(v=>new CatCycle(v.GetProperty("gemCost").GetInt64(),
                v.GetProperty("minWin").GetInt64(),v.GetProperty("maxWin").GetInt64())).ToArray());
            Require(uiType=="FORTUNECAT",id,"uiType must be FORTUNECAT");
            Require(d.Cycles.Length is >=1 and <=20 && d.Cycles.All(c=>c.GemCost>=0 && c.MinWin>0 && c.MaxWin>=c.MinWin && c.MaxWin<=int.MaxValue),id,"cycles");
            return d;
        }
    }
    private static LocalGachaState CatState(LocalEventStore store,CatDef d,Row row)
    {
        var s=Clone(row.State);var used=Daily(s,DayKey(store),"cat",0);
        return new([],null,new Dictionary<string,object?>{["GachaCat"]=new Dictionary<string,object?>{["CurrentCycle"]=used+1,["CurrentFree"]=0}});
    }
    private void CatEventX(Dictionary<string,object?> x,CatDef d)=>
        x["GachaCats"]=d.Cycles.Select((c,k)=>(object)new Dictionary<string,object?>{["Cycle"]=k+1,["GemCost"]=c.GemCost,
            ["PremiumLoots"]=new object[]{Loot(new LocalLoot(1,5,c.MaxWin))}}).ToArray();
    private LocalEventReply Cat(IReadOnlyDictionary<string,object?> f,long account,long character)
    {
        if(Active<CatDef>(Str(f,"EventId")) is not ({ } i,{ } d))return new(Ack(1213,306),0,[]);
        var row=Load(store,character,i);var s=Clone(row.State);var used=Daily(s,DayKey(),"cat",0);
        if(used>=d.Cycles.Length)return new(Ack(1213,Forbidden),0,[]);
        var c=d.Cycles[used];
        var win=c.MinWin+Random((int)(c.MaxWin-c.MinWin+1));
        s["cat"]=used+1;
        var gain=new LocalLoot(1,5,win);
        var a=Commit(account,character,i,row,s,[gain],c.GemCost>0?[new LocalLoot(1,5,c.GemCost)]:[],"cat");
        if(a.Code!=Ok)return new(Ack(1213,Code(a,ResNotEnough,ResNotEnough)),0,[]);
        return Reply(a,character,i.Def.Id,protocol.Frame("ApiPlayerEventGachaCatNtf",new Dictionary<string,object?>{["Loots"]=new object[]{Loot(gain)},
            ["Times"]=used+1,["CostGem"]=c.GemCost}),Ack(1213,Ok));
    }

    // ---- task board (daily / weekly tasks) ------------------------------------------------------------------
    public sealed record BoardTask(LocalTaskDef Task,bool Weekly);
    public sealed record BoardDef(string UiType,BoardTask[] Tasks,int ShowItem):LocalGachaDef("task-board",UiType)
    {
        public static LocalGachaDef Parse(string uiType,JsonElement e,Func<JsonElement,string,LocalLoot[]> loots,string id)
        {
            var tasks=e.GetProperty("tasks").EnumerateArray().Select(t=>new BoardTask(new LocalTaskDef(t.GetProperty("id").GetInt32(),t.GetProperty("kind").GetString()??"",
                t.GetProperty("target").GetInt64(),t.TryGetProperty("subTypes",out var st)?st.EnumerateArray().Select(v=>v.GetInt32()).ToArray():[],
                t.TryGetProperty("level",out var lv)?lv.GetInt32():null,loots(t.GetProperty("loots"),"task"),t.GetProperty("title").GetString()??"",
                t.TryGetProperty("titleParams",out var tp)?tp.GetString()??"[]":"["+t.GetProperty("target").GetInt64().ToString(CultureInfo.InvariantCulture)+"]"),
                Text(t,"refresh","day")=="week")).ToArray();
            Require(uiType is "GuessingCoinTask" or "FestivalTurnntableTaskNew",id,"uiType GuessingCoinTask or FestivalTurnntableTaskNew");
            Require(tasks.Length>0 && tasks.Select(t=>t.Task.TaskId).Distinct().Count()==tasks.Length && tasks.All(t=>t.Task.TaskId>0 &&
                LocalEventCatalog.Kinds.Contains(t.Task.Kind) && t.Task.Target>0 && t.Task.Loots.Length>0 && t.Task.Title.Length>0),id,"tasks (kinds of the event engine)");
            return new BoardDef(uiType,tasks,Int(e,"showItem",0));
        }
    }
    private static (long From,long To,string Key) BoardWindow(LocalEventStore store,LocalEventInstance i,bool weekly)
    {
        var r=store.Catalog.Reset;var now=store.NowMs;
        var start=weekly?r.DayStartMs(r.WeekStartDay(now)):r.DayStartMs(r.DayIndex(now));
        var end=weekly?r.NextWeekResetMs(now):r.NextDayResetMs(now);
        return (Math.Max(i.OpenMs,start),Math.Min(i.EndMs,end),weekly?r.WeekKey(now):r.DayKey(now));
    }
    private static LocalGachaState BoardState(LocalEventStore store,long character,LocalEventInstance i,BoardDef d)
    {
        var claimed=store.Rewards.Rows(character,i.Def.Source,i.CycleKey+":").Select(r=>r.Key).ToHashSet(StringComparer.Ordinal);
        var tasks=new List<LocalTaskState>();
        foreach(var weekly in new[]{false,true})
        {
            var group=d.Tasks.Where(t=>t.Weekly==weekly).ToArray();
            if(group.Length==0)continue;
            var (from,to,key)=BoardWindow(store,i,weekly);
            var progress=store.Measure(group.Select(t=>t.Task).ToArray(),character,from,to);
            for(var n=0;n<group.Length;n++)
            {
                var t=group[n].Task;
                tasks.Add(new(t.TaskId,claimed.Contains(i.CycleKey+":"+key+":t"+t.TaskId)?-2:progress[n]>=t.Target?-1:progress[n]));
            }
        }
        return new(tasks.ToArray(),null,null);
    }
    private void BoardEventX(Dictionary<string,object?> x,BoardDef d)
    {
        x["Tasks"]=d.Tasks.Select(t=>(object)Task(t.Task.TaskId,t.Task.Target,t.Task.Title,t.Task.TitleParams,t.Task.Loots,t.Weekly?2:1)).ToArray();
        x["CustomData"]=d.ShowItem>0?Json(new{ShowItem=d.ShowItem}):System.Text.Encoding.UTF8.GetBytes("{}");
    }
    private static LocalEventAction BoardClaim(LocalEventStore store,long account,long character,LocalEventInstance i,BoardDef d,int taskId)
    {
        if(d.Tasks.FirstOrDefault(t=>t.Task.TaskId==taskId) is not { } bt)return new(BadParam,"unknown-task",null,[],i);
        var (from,to,key)=BoardWindow(store,i,bt.Weekly);
        var progress=from<to?store.Measure(bt.Task,character,from,to):0;
        if(progress<bt.Task.Target)return new(Forbidden,"task-not-finished",null,[],i);
        return LocalEventStore.Finish(store.Rewards.Grant(account,character,i.Def.Source,i.CycleKey+":"+key+":t"+taskId,bt.Task.Loots,null,null,new{taskId,progress}),
            bt.Task.Loots,i,i.Def.Id,taskId);
    }

    // ---- score chests (FengRao family) ----------------------------------------------------------------------
    public sealed record ScoreChest(int TaskId,long Value,LocalLoot[] Loots);
    public sealed record ScoreDef(string UiType,LocalScoreRule[] Rules,ScoreChest[] Chests,long Scale):LocalGachaDef("score-chests",UiType)
    {
        public override LocalScoreRule[] RankRules=>Rules;
        public override long RankScoreScale=>Scale;
        public static LocalGachaDef Parse(string uiType,JsonElement e,Func<JsonElement,string,LocalLoot[]> loots,string id)
        {
            var ruleId=0;
            var rules=e.GetProperty("rules").EnumerateArray().Select(r=>LocalEventCatalog.ParseRule(r,++ruleId)).ToArray();
            var chests=e.GetProperty("chests").EnumerateArray().Select((c,k)=>new ScoreChest(k+1,c.GetProperty("value").GetInt64(),loots(c.GetProperty("loots"),"chest"))).ToArray();
            Require(uiType is "Fengrao" or "ChocolateGame" or "MotherDayGame",id,"uiType Fengrao, ChocolateGame or MotherDayGame");
            Require(rules.Length>0 && LocalEventCatalog.ValidScoreRules(rules),id,"score rules");
            Require(chests.Length==4 && chests.All(c=>c.Value>0 && c.Loots.Length is >0 and <=5) && chests.Select(c=>c.Value).SequenceEqual(chests.Select(c=>c.Value).Order()),id,"4 ascending chests");
            return new ScoreDef(uiType,rules,chests,Lng(e,"rankScoreScale",10_000_000_000));
        }
    }
    private static long ScoreOf(LocalEventStore store,long character,LocalEventInstance i,ScoreDef d)=>
        store.Score(d.Rules,i.OpenMs,i.EndMs,character).GetValueOrDefault(character);
    private static LocalGachaState ScoreState(LocalEventStore store,long character,LocalEventInstance i,ScoreDef d)
    {
        var score=ScoreOf(store,character,i,d);
        var claimed=store.Rewards.Rows(character,i.Def.Source,i.CycleKey+":").Select(r=>r.Key).ToHashSet(StringComparer.Ordinal);
        return new(d.Chests.Select(c=>new LocalTaskState(c.TaskId,claimed.Contains(i.CycleKey+":t"+c.TaskId)?-2:score>=c.Value?-1:score)).ToArray(),score,null);
    }
    private void ScoreEventX(Dictionary<string,object?> x,LocalEventInstance i,ScoreDef d)
    {
        x["Tasks"]=d.Chests.Select(c=>(object)Task(c.TaskId,c.Value,"","",c.Loots)).ToArray();
        x["RankPlayer"]=new Dictionary<string,object?>{["SubjectType"]=1,["RankKey"]=i.Def.TotalRankKey,["Rewards"]=Array.Empty<object>()};
        x["CustomData"]=System.Text.Encoding.UTF8.GetBytes("{}");
    }
    private static LocalEventAction ScoreClaim(LocalEventStore store,long account,long character,LocalEventInstance i,ScoreDef d,int taskId)
    {
        if(d.Chests.FirstOrDefault(c=>c.TaskId==taskId) is not { } chest)return new(BadParam,"unknown-task",null,[],i);
        var score=ScoreOf(store,character,i,d);
        if(score<chest.Value)return new(Forbidden,"score-not-reached",null,[],i);
        return LocalEventStore.Finish(store.Rewards.Grant(account,character,i.Def.Source,i.CycleKey+":t"+taskId,chest.Loots,null,null,new{taskId,score}),chest.Loots,i,i.Def.Id,taskId);
    }

    // ---- display-only pages -----------------------------------------------------------------------------------
    public sealed record DisplayDef(string UiType):LocalGachaDef("display",UiType)
    {
        public static LocalGachaDef Parse(string uiType,JsonElement e,Func<JsonElement,string,LocalLoot[]> loots,string id)
        {
            Require(uiType is "EquipmentJar",id,"display pages: EquipmentJar");
            return new DisplayDef(uiType);
        }
    }
}
