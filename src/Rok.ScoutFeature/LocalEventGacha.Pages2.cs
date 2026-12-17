using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

// local-event-gacha-v1, second page set:
//  fireworks  Fireworks / FireworksNew (UIType FIREWORK / FIREWORK_NEW) and Kongming lanterns (KONGMING_LANTERN): open an item with
//             ApiOpenFireworksReq 93 (UseItemReq {Id,Cnt}) -> typed ApiOpenFireworksAck 94 (OpenItemBoxNtf {SrcItem,Loots}, item loot
//             first); fireworks bought with 1352 (CustomData.Buy, counter task at list position RecordTaskId); lanterns made with the
//             base exchange 1205 (EventX.Exchanges from the catalogue).
//  bingo      Bingo 4x4 (UIType Bingo): cells = tasks 1..16 ("icon:nameKey:descKey"), lines 1-4 rows, 5-8 columns, 9/10 diagonals;
//             line rewards = tasks 10000+line (8 and 10 have none); PlayerEvent.Bingo.LinesUnlocked (0-based) always sent; claims 1204.
//  blind-box  BlindBox "guess the box" (UIType BlindBox): 8 boxes = Exchanges (To shown, Need empty), 9991 -> typed 9992 permutation,
//             opening = 1205 (routed here), free opens Tasks[TaskId].Value, used = TaskStatus of CountTaskId, extra opens from claimed
//             daily tasks (1204); daily reset of opens and permutation.
//  day-tasks  ORDER_BY_DAY (five-day event, page Day): 5 days x 3 TaskGroups, tasks with GroupId (a row shows only when the task is in
//             PlayerEvent.Tasks), final chest Const.TaskCntLoot x claimed tasks, claimed after EndTime before CloseTime with 1204 LootType 2
//             (no TaskId), afterwards PlayerEvent.TaskLootStatus 1.
public sealed partial class LocalEventGacha
{
    // ---- fireworks / lanterns ---------------------------------------------------------------------------------
    public sealed record FireBox(int Item,LocalLoot[] Loots);
    public sealed record FireworkDef(string UiType,int Item,FireBox[] Boxes,int MaxBuy,int PriceGem):LocalGachaDef("fireworks",UiType)
    {
        public bool Shop=>UiType is "FIREWORK" or "FIREWORK_NEW";
        public static LocalGachaDef Parse(string uiType,JsonElement e,Func<JsonElement,string,LocalLoot[]> loots,string id)
        {
            var boxes=e.GetProperty("boxes").EnumerateArray().Select(b=>new FireBox(b.GetProperty("item").GetInt32(),loots(b.GetProperty("loots"),"box"))).ToArray();
            var d=new FireworkDef(uiType,Int(e,"item",boxes.Length>0?boxes[0].Item:0),boxes,Int(e,"maxBuy",10),Int(e,"priceGem",200));
            Require(uiType is "FIREWORK" or "FIREWORK_NEW" or "KONGMING_LANTERN",id,"uiType FIREWORK, FIREWORK_NEW or KONGMING_LANTERN");
            Require(boxes.Length>0 && boxes.All(b=>b.Loots.Length>0) && boxes.Select(b=>b.Item).Distinct().Count()==boxes.Length,id,"boxes with contents");
            foreach(var b in boxes)One(loots,JsonDocument.Parse("[2,"+b.Item.ToString(CultureInfo.InvariantCulture)+",1]").RootElement,"box item");
            Require(!d.Shop || d.Boxes.Any(b=>b.Item==d.Item) && d.MaxBuy>0 && d.PriceGem>0,id,"firework shop item and price");
            return d;
        }
    }
    // Item loots first: the opening animation shows Loots[1].SubType.
    private static LocalLoot[] FireOrder(IEnumerable<LocalLoot> l)=>l.OrderBy(v=>v.Type==2?0:1).ToArray();
    private static LocalGachaState FireState(LocalEventStore store,FireworkDef d,Row row)
    {
        if(!d.Shop)return new([],null,null);
        var s=Clone(row.State);
        return new([new LocalTaskState(1,Daily(s,DayKey(store),"buy",0))],null,null);
    }
    private void FireEventX(Dictionary<string,object?> x,FireworkDef d)
    {
        if(!d.Shop){x["CustomData"]=System.Text.Encoding.UTF8.GetBytes("{}");return;}
        x["CustomData"]=Json(new{fireWorkItemId=d.Item,Buy=new{RecordTaskId=1,MaxBuy=d.MaxBuy,PriceGem=d.PriceGem}});
        x["Tasks"]=new object[]{Task(1,d.MaxBuy,"LC_EVENT_HAMMER_SHOP_BUY_DESC1","[]",[new LocalLoot(2,d.Item,1)],1)};
    }
    private LocalEventReply FireOpen(IReadOnlyDictionary<string,object?> f,long account,long character)
    {
        var item=(int)Long(f,"Id");var cnt=(int)Long(f,"Cnt");
        LocalEventInstance? inst=null;FireBox? box=null;var now=store.NowMs;
        foreach(var v in store.Visible())
            if(v.Def.Gacha is FireworkDef fd && v.Status(now)==3 && fd.Boxes.FirstOrDefault(b=>b.Item==item) is { } b){inst=v;box=b;break;}
        if(inst is null || box is null)return new(Ack(93,306),0,[]);
        if(cnt is <1 or >999)return new(Ack(93,BadParam),0,[]);
        var have=ItemCount(character,item);
        if(have<cnt)return new(Ack(93,121),0,[]);
        var gains=FireOrder(box.Loots.Select(l=>l with{Value=checked(l.Value*cnt)}));
        var row=Load(store,character,inst);
        var a=Commit(account,character,inst,row,Clone(row.State),gains,[new LocalLoot(2,item,cnt)],"open-"+item);
        if(a.Code!=Ok)return new(Ack(93,Code(a,ResNotEnough,121)),0,[]);
        return Reply(a,character,inst.Def.Id,protocol.Frame("ApiOpenFireworksAck",new Dictionary<string,object?>{["SrcItem"]=item,["Loots"]=Loots(gains)}));
    }
    private LocalEventReply FireBuy(IReadOnlyDictionary<string,object?> f,long account,long character)
    {
        if(Active<FireworkDef>(Str(f,"EventId")) is not ({ } i,{ } d) || !d.Shop)return new(Ack(1352,306),0,[]);
        var row=Load(store,character,i);var s=Clone(row.State);var n=(int)Long(f,"BuyCount");
        var done=Daily(s,DayKey(),"buy",0);
        if(n<1 || done+n>d.MaxBuy)return new(Ack(1352,Forbidden),0,[]);
        s["buy"]=done+n;
        var a=Commit(account,character,i,row,s,[new LocalLoot(2,d.Item,n)],[new LocalLoot(1,5,(long)d.PriceGem*n)],"firework-buy");
        return a.Code==Ok?Reply(a,character,i.Def.Id,Ack(1352,Ok)):new(Ack(1352,Code(a,ResNotEnough,ResNotEnough)),0,[]);
    }

    // ---- bingo ------------------------------------------------------------------------------------------------
    public sealed record BingoCell(LocalTaskDef Task,string Icon,string Name,string Desc);
    public sealed record BingoDef(string UiType,BingoCell[] Cells,IReadOnlyDictionary<int,LocalLoot[]> Lines):LocalGachaDef("bingo",UiType)
    {
        public static readonly int[][] LineCells=[[1,2,3,4],[5,6,7,8],[9,10,11,12],[13,14,15,16],[1,5,9,13],[2,6,10,14],[3,7,11,15],[4,8,12,16],[1,6,11,16],[4,7,10,13]];
        public static LocalGachaDef Parse(string uiType,JsonElement e,Func<JsonElement,string,LocalLoot[]> loots,string id)
        {
            var n=0;
            var cells=e.GetProperty("cells").EnumerateArray().Select(t=>{n++;return new BingoCell(new LocalTaskDef(n,t.GetProperty("kind").GetString()??"",t.GetProperty("target").GetInt64(),
                t.TryGetProperty("subTypes",out var st)?st.EnumerateArray().Select(v=>v.GetInt32()).ToArray():[],t.TryGetProperty("level",out var lv)?lv.GetInt32():null,
                loots(t.GetProperty("loots"),"cell"),"",""),Text(t,"icon","img_iconEventSubject79"),t.GetProperty("name").GetString()??"",t.GetProperty("desc").GetString()??"");}).ToArray();
            var lines=e.GetProperty("lines").EnumerateObject().ToDictionary(p=>int.Parse(p.Name,CultureInfo.InvariantCulture),p=>loots(p.Value,"line"));
            Require(uiType=="Bingo",id,"uiType Bingo");
            Require(cells.Length==16 && cells.All(c=>LocalEventCatalog.Kinds.Contains(c.Task.Kind) && c.Task.Target>0 && c.Task.Loots.Length>0 && !c.Icon.Contains(':') && !c.Name.Contains(':')),id,"16 cells");
            Require(lines.Keys.All(k=>k is >=1 and <=10 and not 8 and not 10) && lines.Values.All(l=>l.Length>0 && l[0].Type==2),id,"line rewards 1-7/9 with an item first");
            return new BingoDef(uiType,cells,lines);
        }
    }
    private static HashSet<int> BingoClaimed(LocalEventStore store,long character,LocalEventInstance i)=>
        store.Rewards.Rows(character,i.Def.Source,i.CycleKey+":t").Select(r=>int.Parse(r.Key[(i.CycleKey.Length+2)..],CultureInfo.InvariantCulture)).ToHashSet();
    private static int[] BingoLines(HashSet<int> claimed)=>Enumerable.Range(1,10).Where(l=>BingoDef.LineCells[l-1].All(claimed.Contains)).ToArray();
    private static LocalGachaState BingoState(LocalEventStore store,long character,LocalEventInstance i,BingoDef d)
    {
        var claimed=BingoClaimed(store,character,i);
        var progress=store.Measure(d.Cells.Select(c=>c.Task).ToArray(),character,i.OpenMs,Math.Min(i.EndMs,store.NowMs+1));
        var tasks=new List<LocalTaskState>();
        for(var n=0;n<16;n++)tasks.Add(new(n+1,claimed.Contains(n+1)?-2:progress[n]>=d.Cells[n].Task.Target?-1:progress[n]));
        var lines=BingoLines(claimed);
        foreach(var l in d.Lines.Keys.Order())tasks.Add(new(10000+l,claimed.Contains(10000+l)?-2:lines.Contains(l)?-1:0));
        return new(tasks.ToArray(),null,new Dictionary<string,object?>{["Bingo"]=new Dictionary<string,object?>{["LinesUnlocked"]=lines.Select(l=>(object)(l-1)).ToArray()}});
    }
    private void BingoEventX(Dictionary<string,object?> x,LocalEventInstance i,BingoDef d)
    {
        var tasks=d.Cells.Select((c,n)=>(object)Task(n+1,c.Task.Target,c.Icon+":"+c.Name+":"+c.Desc,"["+c.Task.Target.ToString(CultureInfo.InvariantCulture)+"]",c.Task.Loots)).ToList();
        tasks.AddRange(d.Lines.OrderBy(p=>p.Key).Select(p=>(object)Task(10000+p.Key,1,"LC_EVENT_LEADERBOARD_SINGLE","["+p.Key.ToString(CultureInfo.InvariantCulture)+"]",p.Value)));
        x["Tasks"]=tasks.ToArray();
        x["OnlineTime"]=i.OpenMs/1000;
        x["CustomData"]=System.Text.Encoding.UTF8.GetBytes("{}");
    }
    private static LocalEventAction BingoClaim(LocalEventStore store,long account,long character,LocalEventInstance i,BingoDef d,int taskId)
    {
        LocalLoot[] loots;
        if(taskId is >=1 and <=16)
        {
            var c=d.Cells[taskId-1];
            if(store.Measure(c.Task,character,i.OpenMs,Math.Min(i.EndMs,store.NowMs+1))<c.Task.Target)return new(Forbidden,"cell-not-finished",null,[],i);
            loots=c.Task.Loots;
        }
        else if(taskId>10000 && d.Lines.TryGetValue(taskId-10000,out var l))
        {
            if(!BingoLines(BingoClaimed(store,character,i)).Contains(taskId-10000))return new(Forbidden,"line-not-complete",null,[],i);
            loots=l;
        }
        else return new(BadParam,"unknown-task",null,[],i);
        return LocalEventStore.Finish(store.Rewards.Grant(account,character,i.Def.Source,i.CycleKey+":t"+taskId.ToString(CultureInfo.InvariantCulture),loots,null,null,new{taskId}),loots,i,i.Def.Id,taskId);
    }

    // ---- blind box --------------------------------------------------------------------------------------------------
    public sealed record BlindBoxEntry(int Id,LocalLoot[] To,int Rare);
    public sealed record BlindDef(string UiType,BlindBoxEntry[] Boxes,int FreePerDay,LocalTaskDef[] Extra):LocalGachaDef("blind-box",UiType)
    {
        public const int FreeTask=1,CountTask=2;
        public static LocalGachaDef Parse(string uiType,JsonElement e,Func<JsonElement,string,LocalLoot[]> loots,string id)
        {
            var boxes=e.GetProperty("boxes").EnumerateArray().Select((b,k)=>new BlindBoxEntry(k+1,loots(b.GetProperty("to"),"box"),Int(b,"rare",1))).ToArray();
            var extra=e.GetProperty("tasks").EnumerateArray().Select((t,k)=>new LocalTaskDef(k+3,t.GetProperty("kind").GetString()??"",t.GetProperty("target").GetInt64(),
                t.TryGetProperty("subTypes",out var st)?st.EnumerateArray().Select(v=>v.GetInt32()).ToArray():[],t.TryGetProperty("level",out var lv)?lv.GetInt32():null,
                loots(t.GetProperty("loots"),"task"),t.GetProperty("title").GetString()??"",
                t.TryGetProperty("titleParams",out var tp)?tp.GetString()??"[]":"["+t.GetProperty("target").GetInt64().ToString(CultureInfo.InvariantCulture)+"]")).ToArray();
            Require(uiType=="BlindBox",id,"uiType BlindBox");
            Require(boxes.Length is >=2 and <=8 && boxes.All(b=>b.To.Length is >=1 and <=2 && b.Rare is >=0 and <=2),id,"2..8 boxes with 1-2 loots, rare 0..2");
            Require(extra.All(t=>LocalEventCatalog.Kinds.Contains(t.Kind) && t.Target>0 && t.Loots.Length>0),id,"extra tasks");
            return new BlindDef(uiType,boxes,Int(e,"freePerDay",1),extra);
        }
    }
    // state: {day, perm:[ids], opened:[ids]}
    private static JsonObject BlindNormalize(BlindDef d,JsonObject s,string day,string seed)
    {
        if(S(s,"day")!=day)
        {
            var rng=Seeded(seed+"|"+day);var perm=d.Boxes.Select(b=>b.Id).OrderBy(_=>rng.Next()).ToArray();
            s["day"]=day;s["perm"]=new JsonArray(perm.Select(p=>(JsonNode?)p).ToArray());s["opened"]=new JsonArray();
        }
        return s;
    }
    private static (int Capacity,int Used) BlindCounts(LocalEventStore store,long character,LocalEventInstance i,BlindDef d,JsonObject s)
    {
        var day=DayKey(store);
        var extra=store.Rewards.Rows(character,i.Def.Source,i.CycleKey+":"+day+":t").Length;
        return (d.FreePerDay+extra,A(s,"opened").Count);
    }
    private static LocalGachaState BlindState(LocalEventStore store,long character,LocalEventInstance i,BlindDef d,Row row)
    {
        var s=BlindNormalize(d,Clone(row.State),DayKey(store),i.Def.Id+"|"+i.Cycle+"|"+character);
        var (_,used)=BlindCounts(store,character,i,d,s);
        var opened=A(s,"opened").Select(v=>(int)v!).ToHashSet();
        var tasks=new List<LocalTaskState>{new(BlindDef.FreeTask,0),new(BlindDef.CountTask,used)};
        if(d.Extra.Length>0)
        {
            var (from,to,key)=BoardWindow(store,i,false);
            var progress=from<to?store.Measure(d.Extra,character,from,to):new long[d.Extra.Length];
            var claimed=store.Rewards.Rows(character,i.Def.Source,i.CycleKey+":"+key+":t").Select(r=>r.Key).ToHashSet(StringComparer.Ordinal);
            for(var n=0;n<d.Extra.Length;n++)
                tasks.Add(new(d.Extra[n].TaskId,claimed.Contains(i.CycleKey+":"+key+":t"+d.Extra[n].TaskId)?-2:progress[n]>=d.Extra[n].Target?-1:progress[n]));
        }
        return new(tasks.ToArray(),null,new Dictionary<string,object?>{["Exchanges"]=d.Boxes.Select(b=>(object)new Dictionary<string,object?>{["ExchangeId"]=b.Id,["Cnt"]=opened.Contains(b.Id)?1:0}).ToArray()});
    }
    private void BlindEventX(Dictionary<string,object?> x,BlindDef d)
    {
        x["Exchanges"]=d.Boxes.Select(b=>(object)new Dictionary<string,object?>{["ExchangeId"]=b.Id,["Limit"]=1,["Need"]=Array.Empty<object>(),["To"]=Loots(b.To),["Vip"]=0,["OrderId"]=b.Id}).ToArray();
        var tasks=new List<object>{Task(BlindDef.FreeTask,d.FreePerDay,"LC_EVENT_EASTER_TREE7DAYS_TASKINFO_1","[1]",[new LocalLoot(1,1,1)],1),
            Task(BlindDef.CountTask,999,"LC_EVENT_EASTER_TREE7DAYS_TASKINFO_1","[1]",[new LocalLoot(1,1,1)],1)};
        tasks.AddRange(d.Extra.Select(t=>(object)Task(t.TaskId,t.Target,t.Title,t.TitleParams,t.Loots,1)));
        x["Tasks"]=tasks.ToArray();
        x["CustomData"]=Json(new{TaskId=BlindDef.FreeTask,CountTaskId=BlindDef.CountTask,SoundList=d.Boxes.Select(b=>new{ExchangeId=b.Id,Rare=b.Rare}).ToArray()});
    }
    // Extra tasks (daily): each claim pays its loots and adds one opening for the day.
    private static LocalEventAction BlindClaim(LocalEventStore store,long account,long character,LocalEventInstance i,BlindDef d,int taskId)
    {
        if(d.Extra.FirstOrDefault(t=>t.TaskId==taskId) is not { } t)return new(BadParam,"unknown-task",null,[],i);
        var (from,to,key)=BoardWindow(store,i,false);
        if((from<to?store.Measure(t,character,from,to):0)<t.Target)return new(Forbidden,"task-not-finished",null,[],i);
        return LocalEventStore.Finish(store.Rewards.Grant(account,character,i.Def.Source,i.CycleKey+":"+key+":t"+taskId.ToString(CultureInfo.InvariantCulture),t.Loots,null,null,new{taskId}),t.Loots,i,i.Def.Id,taskId);
    }
    private LocalEventReply BlindShuffle(IReadOnlyDictionary<string,object?> f,long character)
    {
        if(First<BlindDef>() is not ({ } i,{ } d))return new(protocol.Frame("ApiBlindBoxShuffleAck",new Dictionary<string,object?>{["Items"]=Array.Empty<object>()}),0,[]);
        var s=BlindNormalize(d,Clone(Load(store,character,i).State),DayKey(),i.Def.Id+"|"+i.Cycle+"|"+character);
        return new(protocol.Frame("ApiBlindBoxShuffleAck",new Dictionary<string,object?>{["Items"]=A(s,"perm").Select(v=>(object)(int)v!).ToArray()}),0,[]);
    }
    private LocalEventReply BlindOpen(IReadOnlyDictionary<string,object?> f,long account,long character)
    {
        if(Active<BlindDef>(Str(f,"EventId")) is not ({ } i,{ } d))return new(Ack(1205,306),0,[]);
        var id=(int)Long(f,"ExchangeId");
        if(d.Boxes.FirstOrDefault(b=>b.Id==id) is not { } box)return new(Ack(1205,BadParam),0,[]);
        var row=Load(store,character,i);var s=BlindNormalize(d,Clone(row.State),DayKey(),i.Def.Id+"|"+i.Cycle+"|"+character);
        var opened=A(s,"opened");
        if(opened.Any(v=>(int)(v!)==id))return new(Ack(1205,Forbidden),0,[]);
        var (cap,used)=BlindCounts(store,character,i,d,s);
        if(used>=cap)return new(Ack(1205,Forbidden),0,[]);
        s["opened"]=new JsonArray(opened.Select(v=>(JsonNode?)(int)v!).Append(id).ToArray());
        var a=Commit(account,character,i,row,s,box.To,[],"blind-open-"+id,id);
        return a.Code==Ok?Reply(a,character,i.Def.Id,Ack(1205,Ok)):new(Ack(1205,a.Code),0,[]);
    }

    // ---- day tasks (ORDER_BY_DAY) --------------------------------------------------------------------------------------
    public sealed record DayGroup(int Id,int Day,string Title,LocalTaskDef[] Tasks);
    public sealed record DayDef(string UiType,DayGroup[] Groups,LocalLoot[] ChestPerTask):LocalGachaDef("day-tasks",UiType)
    {
        public IEnumerable<LocalTaskDef> AllTasks=>Groups.SelectMany(g=>g.Tasks);
        public static LocalGachaDef Parse(string uiType,JsonElement e,Func<JsonElement,string,LocalLoot[]> loots,string id)
        {
            var groups=new List<DayGroup>();var taskId=0;
            foreach(var (day,dn) in e.GetProperty("days").EnumerateArray().Select((v,k)=>(v,k+1)))
                foreach(var (g,gn) in day.EnumerateArray().Select((v,k)=>(v,k+1)))
                    groups.Add(new(dn*10+gn,dn,Text(g,"title","LC_EVENT_EVENT1_D"+dn+"_"+gn+"_TITLE"),g.GetProperty("tasks").EnumerateArray().Select(t=>new LocalTaskDef(++taskId,
                        t.GetProperty("kind").GetString()??"",t.GetProperty("target").GetInt64(),t.TryGetProperty("subTypes",out var st)?st.EnumerateArray().Select(v=>v.GetInt32()).ToArray():[],
                        t.TryGetProperty("level",out var lv)?lv.GetInt32():null,loots(t.GetProperty("loots"),"task"),t.GetProperty("title").GetString()??"",
                        t.TryGetProperty("titleParams",out var tp)?tp.GetString()??"[]":"["+t.GetProperty("target").GetInt64().ToString(CultureInfo.InvariantCulture)+"]")).ToArray()));
            var chest=loots(e.GetProperty("chestPerTask"),"chest");
            Require(uiType=="ORDER_BY_DAY",id,"uiType ORDER_BY_DAY");
            Require(groups.Count==15 && Enumerable.Range(1,5).All(dd=>groups.Count(g=>g.Day==dd)==3),id,"5 days x 3 groups (the page indexes three groups per day)");
            Require(groups.All(g=>g.Tasks.Length>0) && groups.SelectMany(g=>g.Tasks).All(t=>LocalEventCatalog.Kinds.Contains(t.Kind) && t.Target>0 && t.Loots.Length>0),id,"tasks");
            Require(chest.Length>0 && chest.All(l=>l.Type is 1 or 2),id,"chest loot");
            return new DayDef(uiType,groups.ToArray(),chest);
        }
    }
    private static string ChestKey(LocalEventInstance i)=>i.CycleKey+":chest";
    private static LocalGachaState DayState(LocalEventStore store,long character,LocalEventInstance i,DayDef d)
    {
        var all=d.AllTasks.ToArray();
        var claimed=store.Rewards.Rows(character,i.Def.Source,i.CycleKey+":").Select(r=>r.Key).ToHashSet(StringComparer.Ordinal);
        var progress=store.Measure(all,character,i.OpenMs,Math.Min(i.EndMs,store.NowMs+1));
        var tasks=all.Select((t,n)=>new LocalTaskState(t.TaskId,claimed.Contains(i.CycleKey+":t"+t.TaskId)?-2:progress[n]>=t.Target?-1:progress[n])).ToArray();
        return new(tasks,null,new Dictionary<string,object?>{["TaskLootStatus"]=claimed.Contains(ChestKey(i))?1:0});
    }
    private void DayEventX(Dictionary<string,object?> x,LocalEventInstance i,DayDef d)
    {
        x["TaskGroups"]=d.Groups.Select(g=>(object)new Dictionary<string,object?>{["TaskGroupID"]=g.Id,["LC_Title"]=g.Title,["Day"]=g.Day,
            ["StartTime"]=(i.OpenMs+(g.Day-1)*86_400_000L)/1000,["EndTime"]=i.EndMs/1000}).ToArray();
        x["Tasks"]=d.Groups.SelectMany(g=>g.Tasks.Select(t=>{var v=Task(t.TaskId,t.Target,t.Title,t.TitleParams,t.Loots);v["GroupId"]=g.Id;return (object)v;})).ToArray();
        ((Dictionary<string,object?>)x["Const"]!)["TaskCntLoot"]="["+string.Join(",",d.ChestPerTask.Select(l=>"{"+(l.Type==1?"res":"item")+","+l.SubType.ToString(CultureInfo.InvariantCulture)+","+l.Value.ToString(CultureInfo.InvariantCulture)+"}"))+"]";
        x["CustomData"]=System.Text.Encoding.UTF8.GetBytes("{}");
    }
    // taskId 0 = the final chest (1204 LootType 2 without TaskId): only after EndTime, before CloseTime; Const.TaskCntLoot x claimed tasks.
    private static LocalEventAction DayClaim(LocalEventStore store,long account,long character,LocalEventInstance i,DayDef d,int taskId)
    {
        var now=store.NowMs;
        if(taskId==0)
        {
            if(now<i.EndMs || now>=i.CloseMs)return new(Forbidden,"chest-not-in-time",null,[],i);
            var claimedTasks=store.Rewards.Rows(character,i.Def.Source,i.CycleKey+":t").Length;
            if(claimedTasks==0)return new(Forbidden,"chest-no-reward",null,[],i);
            var loots=d.ChestPerTask.Select(l=>l with{Value=checked(l.Value*claimedTasks)}).ToArray();
            return LocalEventStore.Finish(store.Rewards.Grant(account,character,i.Def.Source,ChestKey(i),loots,null,null,new{chest=claimedTasks}),loots,i,i.Def.Id,0);
        }
        if(d.AllTasks.FirstOrDefault(t=>t.TaskId==taskId) is not { } task)return new(BadParam,"unknown-task",null,[],i);
        if(store.Measure(task,character,i.OpenMs,Math.Min(i.EndMs,now+1))<task.Target)return new(Forbidden,"task-not-finished",null,[],i);
        return LocalEventStore.Finish(store.Rewards.Grant(account,character,i.Def.Source,i.CycleKey+":t"+taskId.ToString(CultureInfo.InvariantCulture),task.Loots,null,null,new{taskId}),task.Loots,i,i.Def.Id,taskId);
    }
}
