using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

// local-event-gacha-v1, pages Puzzle and TreasureBox.
//  puzzle      Sharp Eyes & Quick Hands (UIType Pintu, PuzzleHandler / EventPuzzleUIPlayerInfo / PuzzleGame). Three puzzles g = 1..3
//              (TaskGroups, unlock OpenTime + StartTime*TimeSpan*60), each with ticket task g*10 (Value = tickets, item 289) and level
//              tasks g*10+1..3 (Value = 43200 - target seconds, Loots = level reward); CustomData.task maps level tasks to MissionId
//              (Event_PuzzleConfig_Mission 1..21) and image (img_puzzleNN). Task 1 = final chest (levels 1-1, 2-1, 3-1), tasks 2..9 =
//              daily "collect pieces" quests (1204). PlayerEvent: g*10 = -1 ticket paid, level -2 done, level+100 = 43200 - best seconds.
//              1239 ApiPlayerEventPintuActiveReq {Key g*10} pays the tickets; 1238 ApiPlayerEventPintuReq start (IsStart) / interrupt
//              (Star -1) / finish (Seconds): success when Seconds <= target, the level reward is booked at once; 1206 precedes the CommAck.
//  treasure    Elysian Treasures (UIType and EventName TreasureBox). Chests (eventChest_ChestConfig group) are opened with ApiUseItemReq
//              100 (routed here like the feed pages): each chest gives level points (TaskScore, item 4453 in the popup only), box
//              points (CurBoxPoint, 4454 in the popup only) and one random reward; level tasks = Value thresholds against TaskScore (1204/
//              1398); box reward 7781 ApiClaimEventTreasureBoxReq (empty body) gives chest NextBoxId for NextBoxPoint box points, the next
//              chest is drawn by rarity. Answers: items, 109 OpenItemBoxNtf, 1206, ApiCommAck{100|7781,1}.
public sealed partial class LocalEventGacha
{
    // One measured task of a gacha page config: {kind, target, title, loots, subTypes?, level?, titleParams?}.
    private static LocalTaskDef TaskOf(JsonElement t,int id,Func<JsonElement,string,LocalLoot[]> loots)=>new(id,t.GetProperty("kind").GetString()??"",
        t.GetProperty("target").GetInt64(),t.TryGetProperty("subTypes",out var st)?st.EnumerateArray().Select(v=>v.GetInt32()).ToArray():[],
        t.TryGetProperty("level",out var lv)?lv.GetInt32():null,loots(t.GetProperty("loots"),"task"),t.GetProperty("title").GetString()??"",
        t.TryGetProperty("titleParams",out var tp)?tp.GetString()??"[]":"["+t.GetProperty("target").GetInt64().ToString(CultureInfo.InvariantCulture)+"]");
    private static bool ValidTask(LocalTaskDef t)=>LocalEventCatalog.Kinds.Contains(t.Kind) && t.Target>0 && t.Loots.Length>0 && t.Title.Length>0;

    // ---- puzzle (Pintu) ----------------------------------------------------------------------------------------------------
    public const int PuzzleTicket=289;
    public const long PuzzleClock=43200;
    // Only these textures of StreamingAssets/gdodlc_puzzle.lb (client 1.1.12.20) are full-size (896x615, RGB24, readable); every other
    // img_puzzleNN there is a 32x22 placeholder of the not-downloaded DLC, and cutting it crashes the game page in Texture2D.GetPixels
    // (client test gacha-008, img_puzzle10).
    public static readonly HashSet<string> PuzzleImages=["img_puzzle53","img_puzzle54","img_puzzle55","img_puzzle59","img_puzzle60","img_puzzle61"];
    public sealed record PuzzleLevel(int TaskId,int Mission,long Seconds,LocalLoot[] Loots);
    public sealed record PuzzleGroup(int Id,int StartDay,long Tickets,string Title,string Image,PuzzleLevel[] Levels);
    public sealed record PuzzleDef(string UiType,PuzzleGroup[] Groups,LocalTaskDef[] Quests,LocalLoot[] Final,int EndDay):LocalGachaDef("puzzle",UiType)
    {
        public static LocalGachaDef Parse(string uiType,JsonElement e,Func<JsonElement,string,LocalLoot[]> loots,string id)
        {
            var groups=e.GetProperty("puzzles").EnumerateArray().Select((g,k)=>new PuzzleGroup(k+1,Int(g,"startDay",k),g.GetProperty("tickets").GetInt64(),
                Text(g,"title","LC_EVENT_JIGSAW_NEW_PIC_TITLE_"+(k+1).ToString(CultureInfo.InvariantCulture)),g.GetProperty("image").GetString()??"",
                g.GetProperty("levels").EnumerateArray().Select((l,n)=>new PuzzleLevel((k+1)*10+n+1,l.GetProperty("mission").GetInt32(),l.GetProperty("seconds").GetInt64(),
                    loots(l.GetProperty("loots"),"level"))).ToArray())).ToArray();
            var quests=e.GetProperty("quests").EnumerateArray().Select((t,k)=>TaskOf(t,k+2,loots)).ToArray();
            var d=new PuzzleDef(uiType,groups,quests,loots(e.GetProperty("final"),"final"),Int(e,"endDay",7));
            Require(uiType=="Pintu",id,"uiType must be Pintu");
            Require(groups.Length==3 && groups.All(g=>g.Levels.Length==3 && g.Tickets>0 && g.StartDay>=0 && g.StartDay<d.EndDay && PuzzleImages.Contains(g.Image)),id,
                "three puzzles with tickets, a full-size image (PuzzleImages) and three levels");
            Require(groups.SelectMany(g=>g.Levels).All(l=>l.Mission is >=1 and <=21 && l.Seconds is >0 and <PuzzleClock && l.Loots.Length>0),id,"levels: mission 1..21, seconds, loots");
            Require(quests.Length is >=1 and <=8 && quests.All(ValidTask),id,"1..8 quests (tasks 2..9)");
            Require(d.Final.Length>0,id,"final chest loots");
            return d;
        }
    }
    private static long PuzzleUnlockMs(LocalEventInstance i,PuzzleGroup g)=>checked(i.OpenMs+g.StartDay*(long)i.Def.TimeSpanMinutes*60_000L);
    private static HashSet<int> Ints(JsonObject s,string k)=>A(s,k).Select(v=>(int)v!).ToHashSet();
    private static bool PuzzleFinal(PuzzleDef d,HashSet<int> done)=>d.Groups.All(g=>done.Contains(g.Id*10+1));
    private static LocalGachaState PuzzleState(LocalEventStore store,long character,LocalEventInstance i,PuzzleDef d,Row row)
    {
        var s=row.State;var paid=Ints(s,"paid");var done=Ints(s,"done");var best=s["best"] as JsonObject??[];
        var claimed=store.Rewards.Rows(character,i.Def.Source,i.CycleKey+":").Select(r=>r.Key).ToHashSet(StringComparer.Ordinal);
        var tasks=new List<LocalTaskState>{new(1,claimed.Contains(i.CycleKey+":t1")?-2:PuzzleFinal(d,done)?-1:0)};
        var (from,to,key)=BoardWindow(store,i,false);
        var progress=from<to?store.Measure(d.Quests,character,from,to):new long[d.Quests.Length];
        for(var n=0;n<d.Quests.Length;n++)
            tasks.Add(new(d.Quests[n].TaskId,claimed.Contains(i.CycleKey+":"+key+":t"+d.Quests[n].TaskId)?-2:progress[n]>=d.Quests[n].Target?-1:progress[n]));
        foreach(var g in d.Groups)
        {
            tasks.Add(new(g.Id*10,paid.Contains(g.Id)?-1:0));
            foreach(var l in g.Levels)
            {
                tasks.Add(new(l.TaskId,done.Contains(l.TaskId)?-2:0));
                if(Num(best[l.TaskId.ToString(CultureInfo.InvariantCulture)]) is long b)tasks.Add(new(l.TaskId+100,PuzzleClock-b));
            }
        }
        return new(tasks.ToArray(),null,null);
    }
    private static void PuzzleEventX(Dictionary<string,object?> x,PuzzleDef d)
    {
        x["TaskGroups"]=d.Groups.Select(g=>(object)new Dictionary<string,object?>{["TaskGroupID"]=g.Id,["LC_Title"]=g.Title,["StartTime"]=(long)g.StartDay,["EndTime"]=(long)d.EndDay}).ToArray();
        var tasks=new List<object>{Task(1,1,"LC_EVENT_JIGSAW_NEW_CHEST_INFO","[]",d.Final)};
        tasks.AddRange(d.Quests.Select(t=>{var v=Task(t.TaskId,t.Target,t.Title,t.TitleParams,t.Loots,1);return (object)v;}));
        foreach(var g in d.Groups)
        {
            tasks.Add(Task(g.Id*10,g.Tickets,g.Title,"[]",[new LocalLoot(2,PuzzleTicket,g.Tickets)]));
            tasks.AddRange(g.Levels.Select(l=>(object)Task(l.TaskId,PuzzleClock-l.Seconds,"LC_EVENT_JIGSAW_NEW_MISSION_REQUEST","["+l.Seconds.ToString(CultureInfo.InvariantCulture)+"]",l.Loots)));
        }
        x["Tasks"]=tasks.ToArray();
        x["CustomData"]=Json(new{task=d.Groups.SelectMany(g=>g.Levels.Select(l=>new{TaskId=l.TaskId,MissionId=l.Mission,image=g.Image})).ToArray()});
    }
    private static LocalEventAction PuzzleClaim(LocalEventStore store,long account,long character,LocalEventInstance i,PuzzleDef d,int taskId)
    {
        if(taskId==1)
        {
            if(!PuzzleFinal(d,Ints(Load(store,character,i).State,"done")))return new(Forbidden,"puzzles-not-finished",null,[],i);
            return LocalEventStore.Finish(store.Rewards.Grant(account,character,i.Def.Source,i.CycleKey+":t1",d.Final,null,null,new{taskId}),d.Final,i,i.Def.Id,taskId);
        }
        if(d.Quests.FirstOrDefault(t=>t.TaskId==taskId) is not { } q)return new(BadParam,"unknown-task",null,[],i);
        var (from,to,key)=BoardWindow(store,i,false);
        if((from<to?store.Measure(q,character,from,to):0)<q.Target)return new(Forbidden,"task-not-finished",null,[],i);
        return LocalEventStore.Finish(store.Rewards.Grant(account,character,i.Def.Source,i.CycleKey+":"+key+":t"+taskId.ToString(CultureInfo.InvariantCulture),q.Loots,null,null,new{taskId}),q.Loots,i,i.Def.Id,taskId);
    }
    // 1239 {Key = g*10}: the group's tickets (server value, not the client's ItemCnt) are paid once; the puzzle must be unlocked.
    private LocalEventReply PuzzleActivate(IReadOnlyDictionary<string,object?> f,long account,long character)
    {
        if(Active<PuzzleDef>(Str(f,"EventId")) is not ({ } i,{ } d))return new(Ack(1239,306),0,[]);
        var key=(int)Long(f,"Key");
        if(key%10!=0 || d.Groups.FirstOrDefault(g=>g.Id*10==key) is not { } g)return new(Ack(1239,BadParam),0,[]);
        if(store.NowMs<PuzzleUnlockMs(i,g))return new(Ack(1239,Forbidden),0,[]);
        var row=Load(store,character,i);var s=Clone(row.State);var paid=A(s,"paid");
        if(paid.Any(v=>(int)(v!)==g.Id))return new(Ack(1239,Forbidden),0,[]);
        if(ItemCount(character,PuzzleTicket)<g.Tickets)return new(Ack(1239,121),0,[]);
        s["paid"]=new JsonArray(paid.Select(v=>(JsonNode?)(int)v!).Append(g.Id).ToArray());
        var a=Commit(account,character,i,row,s,[],[new LocalLoot(2,PuzzleTicket,g.Tickets)],"puzzle-ticket-"+g.Id,key);
        return a.Code==Ok?Reply(a,character,i.Def.Id,Ack(1239,Ok)):new(Ack(1239,Code(a,ResNotEnough,121)),0,[]);
    }
    // 1238 {Key = level task, IsStart | Star -1 | Seconds}: start, interrupt or finish of a level.
    private LocalEventReply PuzzlePlay(IReadOnlyDictionary<string,object?> f,long account,long character)
    {
        if(Active<PuzzleDef>(Str(f,"EventId")) is not ({ } i,{ } d))return new(Ack(1238,306),0,[]);
        var key=(int)Long(f,"Key");
        var g=d.Groups.FirstOrDefault(v=>v.Id==key/10);var level=g?.Levels.FirstOrDefault(l=>l.TaskId==key);
        if(g is null || level is null)return new(Ack(1238,BadParam),0,[]);
        var row=Load(store,character,i);var s=Clone(row.State);var done=Ints(s,"done");
        if(store.NowMs<PuzzleUnlockMs(i,g) || !Ints(s,"paid").Contains(g.Id) || key%10>1 && !done.Contains(key-1))return new(Ack(1238,Forbidden),0,[]);
        string action;IReadOnlyList<LocalLoot> gains=[];
        if(Bool(f,"IsStart")){s["start"]=key;action="puzzle-start";}
        else if(Long(f,"Star")<0){s.Remove("start");action="puzzle-quit";}
        else
        {
            var seconds=Long(f,"Seconds");
            if(I(s,"start")!=key || seconds<1)return new(Ack(1238,Forbidden),0,[]);
            s.Remove("start");
            var best=s["best"] as JsonObject??[];var k=key.ToString(CultureInfo.InvariantCulture);
            best[k]=Math.Min(Num(best[k])??long.MaxValue,Math.Min(seconds,PuzzleClock));
            s["best"]=JsonNode.Parse(best.ToJsonString());
            if(seconds<=level.Seconds && !done.Contains(key))
            {
                s["done"]=new JsonArray(done.Order().Append(key).Select(v=>(JsonNode?)v).ToArray());
                gains=level.Loots;
            }
            action=seconds<=level.Seconds?"puzzle-solved":"puzzle-too-slow";
        }
        var a=Commit(account,character,i,row,s,gains,[],action,key);
        return a.Code==Ok?Reply(a,character,i.Def.Id,Ack(1238,Ok)):new(Ack(1238,a.Code),0,[]);
    }

    // ---- TreasureBox --------------------------------------------------------------------------------------------------------
    public sealed record TreasureChest(int Item,int Weight,long Cost,long LevelPoints,long BoxPoints,WeightedLoot[] Pool);
    public sealed record TreasureLevel(int TaskId,long Value,LocalLoot[] Loots);
    public sealed record TreasureDef(string UiType,int GroupId,int LevelItem,int BoxItem,int Season,int PerOpen,TreasureChest[] Chests,TreasureLevel[] Levels):LocalGachaDef("treasure-box",UiType)
    {
        public static LocalGachaDef Parse(string uiType,JsonElement e,Func<JsonElement,string,LocalLoot[]> loots,string id)
        {
            var chests=e.GetProperty("chests").EnumerateArray().Select(c=>new TreasureChest(c.GetProperty("item").GetInt32(),c.GetProperty("weight").GetInt32(),
                c.GetProperty("cost").GetInt64(),c.GetProperty("levelPoints").GetInt64(),c.GetProperty("boxPoints").GetInt64(),
                c.GetProperty("pool").EnumerateArray().Select(p=>new WeightedLoot(One(loots,p.GetProperty("loot"),"pool"),p.GetProperty("weight").GetInt32())).ToArray())).ToArray();
            var levels=e.GetProperty("levels").EnumerateArray().Select((v,k)=>new TreasureLevel(k+1,v.GetProperty("value").GetInt64(),loots(v.GetProperty("loots"),"level"))).ToArray();
            var d=new TreasureDef(uiType,Int(e,"groupId",1),Int(e,"levelItem",4453),Int(e,"boxItem",4454),Int(e,"season",0),Int(e,"perOpen",10),chests,levels);
            Require(uiType=="TreasureBox",id,"uiType must be TreasureBox");
            foreach(var c in chests)One(loots,JsonDocument.Parse("[2,"+c.Item.ToString(CultureInfo.InvariantCulture)+",1]").RootElement,"chest item");
            Require(chests.Length>=1 && chests.Select(c=>c.Item).Distinct().Count()==chests.Length && chests.All(c=>c.Weight>0 && c.Cost>0 && c.LevelPoints>0 && c.BoxPoints>0 &&
                c.Pool.Length>0 && c.Pool.All(p=>p.Weight>0)),id,"chests (weight, cost, points, pool)");
            Require(levels.Length>=1 && levels.All(l=>l.Value>0 && l.Loots.Length>0) && levels.Select(l=>l.Value).SequenceEqual(levels.Select(l=>l.Value).Order()) &&
                levels.Select(l=>l.Value).Distinct().Count()==levels.Length,id,"ascending levels with loots");
            Require(d.GroupId is >=1 and <=3 && d.Season>=0 && d.PerOpen is >=1 and <=100,id,"group, season, perOpen");
            return d;
        }
    }
    // state: {score, box, next (chest index)}; a new player starts with the first chest's cost in box points (first box reward ready).
    private static (long Score,long Box,int Next) TreasureValues(TreasureDef d,JsonObject s)=>
        (L(s,"score"),s.ContainsKey("box")?L(s,"box"):d.Chests[0].Cost,Math.Clamp(I(s,"next"),0,d.Chests.Length-1));
    private static LocalGachaState TreasureState(LocalEventStore store,long character,LocalEventInstance i,TreasureDef d,Row row)
    {
        var (score,box,next)=TreasureValues(d,row.State);
        var claimed=store.Rewards.Rows(character,i.Def.Source,i.CycleKey+":t").Select(r=>r.Key).ToHashSet(StringComparer.Ordinal);
        var tasks=d.Levels.Select(l=>new LocalTaskState(l.TaskId,claimed.Contains(i.CycleKey+":t"+l.TaskId)?-2:score>=l.Value?-1:score)).ToArray();
        return new(tasks,score,new Dictionary<string,object?>{["TreasureBox"]=new Dictionary<string,object?>{["NextBoxId"]=d.Chests[next].Item,
            ["NextBoxPoint"]=d.Chests[next].Cost,["CurBoxPoint"]=box}});
    }
    private static void TreasureEventX(Dictionary<string,object?> x,TreasureDef d)
    {
        x["EventName"]="TreasureBox";
        x["KvkHeroSeason"]=d.Season;
        x["Tasks"]=d.Levels.Select(l=>(object)Task(l.TaskId,l.Value,"LC_EVENT_BOXGACHA_LEVELNUMBER","["+l.TaskId.ToString(CultureInfo.InvariantCulture)+"]",l.Loots)).ToArray();
        x["CustomData"]=Json(new{groupId=d.GroupId,levelScoreItemId=d.LevelItem,boxScoreItemId=d.BoxItem,singleTimeLimit=d.PerOpen});
    }
    private static LocalEventAction TreasureClaim(LocalEventStore store,long account,long character,LocalEventInstance i,TreasureDef d,int taskId)
    {
        if(d.Levels.FirstOrDefault(l=>l.TaskId==taskId) is not { } level)return new(BadParam,"unknown-task",null,[],i);
        if(TreasureValues(d,Load(store,character,i).State).Score<level.Value)return new(Forbidden,"level-not-reached",null,[],i);
        return LocalEventStore.Finish(store.Rewards.Grant(account,character,i.Def.Source,i.CycleKey+":t"+taskId.ToString(CultureInfo.InvariantCulture),level.Loots,null,null,new{taskId}),level.Loots,i,i.Def.Id,taskId);
    }
    private (LocalEventInstance I,TreasureDef D,TreasureChest C)? TreasurePage(int item)
    {
        var now=store.NowMs;
        foreach(var v in store.Visible())if(v.Def.Gacha is TreasureDef d && v.Status(now)==3 && d.Chests.FirstOrDefault(c=>c.Item==item) is { } c)return (v,d,c);
        return null;
    }
    private LocalEventReply TreasureOpen(IReadOnlyDictionary<string,object?> f,long account,long character)
    {
        if(TreasurePage((int)Long(f,"Id")) is not ({ } i,{ } d,{ } chest))return new(Ack(100,8),0,[]);
        var cnt=Long(f,"Cnt");
        if(cnt<1 || cnt>d.PerOpen)return new(Ack(100,BadParam),0,[]);
        if(ItemCount(character,chest.Item)<cnt)return new(Ack(100,121),0,[]);
        var row=Load(store,character,i);var s=Clone(row.State);var (score,box,next)=TreasureValues(d,s);
        var weights=chest.Pool.Select(p=>(long)p.Weight).ToArray();
        var gains=Enumerable.Range(0,(int)cnt).Select(_=>chest.Pool[Pick(weights)].Loot).GroupBy(l=>(l.Type,l.SubType))
            .Select(g=>new LocalLoot(g.Key.Type,g.Key.SubType,g.Sum(v=>v.Value))).ToArray();
        var level=checked(chest.LevelPoints*cnt);var points=checked(chest.BoxPoints*cnt);
        s["score"]=checked(score+level);s["box"]=checked(box+points);s["next"]=next;
        var a=Commit(account,character,i,row,s,gains,[new LocalLoot(2,chest.Item,cnt)],"treasure-open-"+chest.Item);
        if(a.Code!=Ok)return new(Ack(100,Code(a,ResNotEnough,121)),0,[]);
        // Popup: the random rewards plus the two point items (flown to the score bars; never booked into the bag).
        var popup=gains.Append(new LocalLoot(2,d.LevelItem,level)).Append(new LocalLoot(2,d.BoxItem,points));
        var tail=new MemoryStream();
        tail.Write(protocol.Frame("ApiOpenItemBoxNtf",new Dictionary<string,object?>{["SrcItem"]=chest.Item,["Loots"]=Loots(popup)}));
        tail.Write(PlayerNtf(character,i.Def.Id));
        tail.Write(Ack(100,Ok));
        return new(Resources(a.Reward),a.Reward?.ItemEventId??0,tail.ToArray());
    }
    // 7781 (empty body): the box reward of the active TreasureBox page.
    private LocalEventReply TreasureBoxReward(long account,long character)
    {
        if(First<TreasureDef>() is not ({ } i,{ } d))return new(Ack(7781,306),0,[]);
        var row=Load(store,character,i);var s=Clone(row.State);var (score,box,next)=TreasureValues(d,s);
        var chest=d.Chests[next];
        if(box<chest.Cost)return new(Ack(7781,Forbidden),0,[]);
        s["score"]=score;s["box"]=box-chest.Cost;s["next"]=Pick(d.Chests.Select(c=>(long)c.Weight).ToArray());
        var a=Commit(account,character,i,row,s,[new LocalLoot(2,chest.Item,1)],[],"treasure-box-"+chest.Item);
        return a.Code==Ok?Reply(a,character,i.Def.Id,Ack(7781,Ok)):new(Ack(7781,a.Code),0,[]);
    }
}
