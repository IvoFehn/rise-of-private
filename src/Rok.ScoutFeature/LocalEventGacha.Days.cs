using System.Globalization;
using System.Text.Json;

// local-event-gacha-v1, five-day pages beside ORDER_BY_DAY (DayDef):
//  civ-days   CivilizationFiveDay (UIType ORDER_BY_DAY_3, EventTemplate_CivilizationFiveDay). Exactly 11 TaskGroups in array order:
//             [chest group 1, day 1 a/b, ..., day 5 a/b] (StartTime/EndTime in TimeSpan units; a difference of 1 would draw a
//             countdown row). Chest tasks 1..5 (group 1, Value = score threshold) are always in PlayerEvent.Tasks; a day's tasks
//             appear only from that day on (the page lists only tasks present there). CustomData {score, dayTextColorSelect,
//             dayTextColorUnSelect} is required. Own rule: TaskScore = sum of the score-item loots of the claimed day tasks.
//             No pre-show (day index 0 is a Lua error in the page). Claims 1204 (tasks and chests).
//  day-new    DayNew (UIType ORDER_BY_DAY_4, EventTemplate_DAY_NEW). TaskGroups {TaskGroupID, Day 1..5, LC_Title}, exactly 3 per day;
//             chest track tasks 101..110 (GroupId 36; odd = free chest, even = VIP chest with a sculpture, client VIP thresholds
//             2/3/4/5/5 per pair) measured against the bag count of CustomData.Score; the final chest (1204 LootType 2, after EndTime,
//             before CloseTime) pays Const.TaskCntLoot x the Score item count. A VIP chest is never sent as finished (-1) while the
//             player's VIP is below its threshold (it would block the final chest in the client): numeric progress instead.
public sealed partial class LocalEventGacha
{
    private static int DayIndex(LocalEventStore store,LocalEventInstance i)=>
        store.NowMs<i.OpenMs?0:(int)Math.Min(5,(store.NowMs-i.OpenMs)/((long)i.Def.TimeSpanMinutes*60_000L)+1);
    private static long ScoreOf(IEnumerable<LocalLoot> loots,int item)=>loots.Where(l=>l.Type==2 && l.SubType==item).Sum(l=>l.Value);

    // ---- CivilizationFiveDay ---------------------------------------------------------------------------------------------------
    public sealed record CivTask(int Day,int Group,LocalTaskDef Task);
    public sealed record CivChest(int TaskId,long Value,LocalLoot[] Loots);
    public sealed record CivDef(string UiType,int ScoreItem,CivTask[] Tasks,CivChest[] Chests,string ColorSelect,string ColorUnselect):LocalGachaDef("civ-days",UiType)
    {
        public const int ChestGroup=1,FirstTask=101;
        public static LocalGachaDef Parse(string uiType,JsonElement e,Func<JsonElement,string,LocalLoot[]> loots,string id)
        {
            var tasks=new List<CivTask>();var next=FirstTask;
            foreach(var (day,dn) in e.GetProperty("days").EnumerateArray().Select((v,k)=>(v,k+1)))
                foreach(var (g,gn) in day.EnumerateArray().Select((v,k)=>(v,k+1)))
                    foreach(var t in g.EnumerateArray())tasks.Add(new(dn,dn*10+gn,TaskOf(t,next++,loots)));
            var chests=e.GetProperty("chests").EnumerateArray().Select((c,k)=>new CivChest(k+1,c.GetProperty("value").GetInt64(),loots(c.GetProperty("loots"),"chest"))).ToArray();
            var d=new CivDef(uiType,e.GetProperty("scoreItem").GetInt32(),tasks.ToArray(),chests,Text(e,"colorSelect","<color=#5b2700>"),Text(e,"colorUnselect","<color=#ffffff>"));
            Require(uiType=="ORDER_BY_DAY_3",id,"uiType must be ORDER_BY_DAY_3");
            Require(e.GetProperty("days").GetArrayLength()==5 && e.GetProperty("days").EnumerateArray().All(v=>v.GetArrayLength()==2),id,"5 days x 2 task groups");
            Require(Enumerable.Range(1,5).All(dd=>tasks.Count(t=>t.Day==dd)>=1) && tasks.All(t=>ValidTask(t.Task) && ScoreOf(t.Task.Loots,d.ScoreItem)>0),id,
                "day tasks (kinds of the event engine) each with score-item loot");
            Require(chests.Length==5 && chests.All(c=>c.Value is >0 and <100 && c.Loots.Length>0) && chests.Select(c=>c.Value).SequenceEqual(chests.Select(c=>c.Value).Order()),id,"5 ascending chests, thresholds below 100 (the chest label shows at most two digits, client test gacha-009: 110 shown as 11)");
            One(loots,JsonDocument.Parse("[2,"+d.ScoreItem.ToString(CultureInfo.InvariantCulture)+",1]").RootElement,"score item");
            return d;
        }
    }
    private static (HashSet<string> Claimed,long Score) CivScore(LocalEventStore store,long character,LocalEventInstance i,CivDef d)
    {
        var claimed=store.Rewards.Rows(character,i.Def.Source,i.CycleKey+":").Select(r=>r.Key).ToHashSet(StringComparer.Ordinal);
        return (claimed,d.Tasks.Where(t=>claimed.Contains(i.CycleKey+":t"+t.Task.TaskId)).Sum(t=>ScoreOf(t.Task.Loots,d.ScoreItem)));
    }
    private static LocalGachaState CivState(LocalEventStore store,long character,LocalEventInstance i,CivDef d)
    {
        var (claimed,score)=CivScore(store,character,i,d);
        var tasks=d.Chests.Select(c=>new LocalTaskState(c.TaskId,claimed.Contains(i.CycleKey+":t"+c.TaskId)?-2:score>=c.Value?-1:score)).ToList();
        var day=DayIndex(store,i);var open=d.Tasks.Where(t=>t.Day<=day).ToArray();
        var progress=open.Length>0?store.Measure(open.Select(t=>t.Task).ToArray(),character,i.OpenMs,Math.Min(i.EndMs,store.NowMs+1)):[];
        tasks.AddRange(open.Select((t,n)=>new LocalTaskState(t.Task.TaskId,claimed.Contains(i.CycleKey+":t"+t.Task.TaskId)?-2:progress[n]>=t.Task.Target?-1:progress[n])));
        return new(tasks.ToArray(),score,null);
    }
    private static void CivEventX(Dictionary<string,object?> x,CivDef d)
    {
        var groups=new List<object>{new Dictionary<string,object?>{["TaskGroupID"]=CivDef.ChestGroup,["LC_Title"]="",["StartTime"]=0L,["EndTime"]=5L}};
        for(var day=1;day<=5;day++)
            for(var g=1;g<=2;g++)groups.Add(new Dictionary<string,object?>{["TaskGroupID"]=day*10+g,["LC_Title"]="",["StartTime"]=0L,["EndTime"]=5L,["Day"]=day});
        x["TaskGroups"]=groups.ToArray();
        var tasks=d.Chests.Select(c=>{var v=Task(c.TaskId,c.Value,"","[]",c.Loots);v["GroupId"]=CivDef.ChestGroup;return (object)v;}).ToList();
        tasks.AddRange(d.Tasks.Select(t=>{var v=Task(t.Task.TaskId,t.Task.Target,t.Task.Title,t.Task.TitleParams,t.Task.Loots);v["GroupId"]=t.Group;return (object)v;}));
        x["Tasks"]=tasks.ToArray();
        x["CustomData"]=Json(new{score=d.ScoreItem,dayTextColorSelect=d.ColorSelect,dayTextColorUnSelect=d.ColorUnselect});
    }
    private static LocalEventAction CivClaim(LocalEventStore store,long account,long character,LocalEventInstance i,CivDef d,int taskId)
    {
        var key=i.CycleKey+":t"+taskId.ToString(CultureInfo.InvariantCulture);
        if(d.Chests.FirstOrDefault(c=>c.TaskId==taskId) is { } chest)
        {
            if(CivScore(store,character,i,d).Score<chest.Value)return new(Forbidden,"score-not-reached",null,[],i);
            return LocalEventStore.Finish(store.Rewards.Grant(account,character,i.Def.Source,key,chest.Loots,null,null,new{taskId}),chest.Loots,i,i.Def.Id,taskId);
        }
        if(d.Tasks.FirstOrDefault(t=>t.Task.TaskId==taskId) is not { } task)return new(BadParam,"unknown-task",null,[],i);
        if(task.Day>DayIndex(store,i))return new(Forbidden,"day-not-open",null,[],i);
        if(store.Measure(task.Task,character,i.OpenMs,Math.Min(i.EndMs,store.NowMs+1))<task.Task.Target)return new(Forbidden,"task-not-finished",null,[],i);
        return LocalEventStore.Finish(store.Rewards.Grant(account,character,i.Def.Source,key,task.Task.Loots,null,null,new{taskId}),task.Task.Loots,i,i.Def.Id,taskId);
    }

    // ---- DayNew ----------------------------------------------------------------------------------------------------------------
    public static readonly int[] DayNewVip=[2,3,4,5,5];
    public const int DayNewTrackGroup=36,DayNewFirstChest=101;
    public sealed record DayNewGroup(int Id,int Day,string Title,LocalTaskDef[] Tasks);
    public sealed record DayNewChest(int TaskId,long Value,LocalLoot[] Loots,int Vip);
    public sealed record DayNewDef(string UiType,int ScoreItem,DayNewGroup[] Groups,DayNewChest[] Track,LocalLoot[] FinalPerItem):LocalGachaDef("day-new",UiType)
    {
        public IEnumerable<LocalTaskDef> AllTasks=>Groups.SelectMany(g=>g.Tasks);
        public static LocalGachaDef Parse(string uiType,JsonElement e,Func<JsonElement,string,LocalLoot[]> loots,string id)
        {
            var groups=new List<DayNewGroup>();var next=1;
            foreach(var (day,dn) in e.GetProperty("days").EnumerateArray().Select((v,k)=>(v,k+1)))
                foreach(var (g,gn) in day.EnumerateArray().Select((v,k)=>(v,k+1)))
                    groups.Add(new(dn*10+gn,dn,Text(g,"title","LC_EVENT_EVENT1_D"+dn+"_"+gn+"_TITLE"),g.GetProperty("tasks").EnumerateArray().Select(t=>TaskOf(t,next++,loots)).ToArray()));
            var track=new List<DayNewChest>();
            foreach(var (c,k) in e.GetProperty("track").EnumerateArray().Select((v,k)=>(v,k)))
            {
                var value=c.GetProperty("value").GetInt64();
                track.Add(new(DayNewFirstChest+2*k,value,loots(c.GetProperty("free"),"free chest"),0));
                track.Add(new(DayNewFirstChest+2*k+1,value,loots(c.GetProperty("vip"),"vip chest"),k<DayNewVip.Length?DayNewVip[k]:5));
            }
            var d=new DayNewDef(uiType,e.GetProperty("scoreItem").GetInt32(),groups.ToArray(),track.ToArray(),loots(e.GetProperty("finalPerItem"),"final chest"));
            Require(uiType=="ORDER_BY_DAY_4",id,"uiType must be ORDER_BY_DAY_4");
            Require(e.GetProperty("days").GetArrayLength()==5 && Enumerable.Range(1,5).All(dd=>groups.Count(g=>g.Day==dd)==3),id,"5 days with exactly 3 task groups (SetUI_DAY_RedPoint reads groups 1..3 of the selected day without a nil check; client test gacha-009)");
            Require(groups.All(g=>g.Tasks.Length>0) && d.AllTasks.All(ValidTask) && next<=DayNewFirstChest,id,"day tasks (kinds of the event engine, fewer than 100)");
            Require(track.Count==10 && track.All(c=>c.Value>0 && c.Loots.Length>0) && track.Select(c=>c.Value).SequenceEqual(track.Select(c=>c.Value).Order()),id,"5 ascending chest pairs (tasks 101..110)");
            Require(track.Where(c=>c.Vip>0).All(c=>c.Loots[0].Type==2),id,"VIP chests: item (sculpture) first");
            Require(d.FinalPerItem.Length>0 && d.FinalPerItem.All(l=>l.Type is 1 or 2),id,"final chest loot");
            One(loots,JsonDocument.Parse("[2,"+d.ScoreItem.ToString(CultureInfo.InvariantCulture)+",1]").RootElement,"score item");
            return d;
        }
    }
    // VIP level of a character (local-vip-v1 state; 0 without VIP rules). Component checks replace it.
    public static Func<LocalEventStore,long,int> VipOf {get;set;}=DefaultVip;
    private static int DefaultVip(LocalEventStore store,long character)
    {
        if(LocalShopRules.VipRules is not { } rules)return 0;
        using var db=store.Open();
        if(LocalRewardGranter.Scalar(db,null,"SELECT to_regclass('public.local_vip_v1_state') IS NOT NULL") is not true)return 0;
        return rules.LevelFor(LocalRewardGranter.Scalar(db,null,"SELECT vip_points FROM local_vip_v1_state WHERE character_id=$1",character) as long? ?? 0).Level;
    }
    private static long StaticItemCount(LocalEventStore store,long character,int item)
    {
        using var db=store.Open();
        if(LocalRewardGranter.Scalar(db,null,"SELECT to_regclass('public.native_item_state') IS NOT NULL") is not true)return 0;
        return LocalRewardGranter.Scalar(db,null,"SELECT item_count FROM native_item_state WHERE character_id=$1 AND item_id=$2",character,item) as long? ?? 0;
    }
    private static string DayNewChestKey(LocalEventInstance i)=>i.CycleKey+":final";
    private static LocalGachaState DayNewState(LocalEventStore store,long character,LocalEventInstance i,DayNewDef d)
    {
        var all=d.AllTasks.ToArray();
        var claimed=store.Rewards.Rows(character,i.Def.Source,i.CycleKey+":").Select(r=>r.Key).ToHashSet(StringComparer.Ordinal);
        var progress=store.Measure(all,character,i.OpenMs,Math.Min(i.EndMs,store.NowMs+1));
        var tasks=all.Select((t,n)=>new LocalTaskState(t.TaskId,claimed.Contains(i.CycleKey+":t"+t.TaskId)?-2:progress[n]>=t.Target?-1:progress[n])).ToList();
        var count=StaticItemCount(store,character,d.ScoreItem);var vip=d.Track.Any(c=>c.Vip>0 && count>=c.Value)?VipOf(store,character):0;
        tasks.AddRange(d.Track.Select(c=>new LocalTaskState(c.TaskId,claimed.Contains(i.CycleKey+":t"+c.TaskId)?-2:count<c.Value?count:vip>=c.Vip?-1:c.Value-1)));
        return new(tasks.ToArray(),null,new Dictionary<string,object?>{["TaskLootStatus"]=claimed.Contains(DayNewChestKey(i))?1:0});
    }
    private static void DayNewEventX(Dictionary<string,object?> x,DayNewDef d)
    {
        x["TaskGroups"]=d.Groups.Select(g=>(object)new Dictionary<string,object?>{["TaskGroupID"]=g.Id,["LC_Title"]=g.Title,["Day"]=g.Day}).ToArray();
        var tasks=d.Groups.SelectMany(g=>g.Tasks.Select(t=>{var v=Task(t.TaskId,t.Target,t.Title,t.TitleParams,t.Loots);v["GroupId"]=g.Id;return (object)v;})).ToList();
        tasks.AddRange(d.Track.Select(c=>{var v=Task(c.TaskId,c.Value,"","[]",c.Loots);v["GroupId"]=DayNewTrackGroup;return (object)v;}));
        x["Tasks"]=tasks.ToArray();
        ((Dictionary<string,object?>)x["Const"]!)["TaskCntLoot"]="["+string.Join(",",d.FinalPerItem.Select(l=>"{"+(l.Type==1?"res":"item")+","+l.SubType.ToString(CultureInfo.InvariantCulture)+","+l.Value.ToString(CultureInfo.InvariantCulture)+"}"))+"]";
        x["CustomData"]=Json(new{Score=d.ScoreItem});
    }
    // taskId 0 = final chest (1204 LootType 2): after EndTime, before CloseTime, at least one claimed task; TaskCntLoot x Score item count.
    private static LocalEventAction DayNewClaim(LocalEventStore store,long account,long character,LocalEventInstance i,DayNewDef d,int taskId)
    {
        var now=store.NowMs;var key=i.CycleKey+":t"+taskId.ToString(CultureInfo.InvariantCulture);
        if(taskId==0)
        {
            if(now<i.EndMs || now>=i.CloseMs)return new(Forbidden,"chest-not-in-time",null,[],i);
            var count=StaticItemCount(store,character,d.ScoreItem);
            if(count<=0 || store.Rewards.Rows(character,i.Def.Source,i.CycleKey+":t").Length==0)return new(Forbidden,"chest-no-reward",null,[],i);
            var loots=d.FinalPerItem.Select(l=>l with{Value=checked(l.Value*count)}).ToArray();
            return LocalEventStore.Finish(store.Rewards.Grant(account,character,i.Def.Source,DayNewChestKey(i),loots,null,null,new{chest=count}),loots,i,i.Def.Id,0);
        }
        if(d.Track.FirstOrDefault(c=>c.TaskId==taskId) is { } chest)
        {
            if(StaticItemCount(store,character,d.ScoreItem)<chest.Value)return new(Forbidden,"score-not-reached",null,[],i);
            if(chest.Vip>0 && VipOf(store,character)<chest.Vip)return new(Forbidden,"vip-level-too-low",null,[],i);
            return LocalEventStore.Finish(store.Rewards.Grant(account,character,i.Def.Source,key,chest.Loots,null,null,new{taskId}),chest.Loots,i,i.Def.Id,taskId);
        }
        if(d.AllTasks.FirstOrDefault(t=>t.TaskId==taskId) is not { } task)return new(BadParam,"unknown-task",null,[],i);
        if(store.Measure(task,character,i.OpenMs,Math.Min(i.EndMs,now+1))<task.Target)return new(Forbidden,"task-not-finished",null,[],i);
        return LocalEventStore.Finish(store.Rewards.Grant(account,character,i.Def.Source,key,task.Loots,null,null,new{taskId}),task.Loots,i,i.Def.Id,taskId);
    }
}
