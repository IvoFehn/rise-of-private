using System.Text.Json;
using System.Text.Json.Nodes;

// local-event-gacha-v1, page EsmeraldaTurntable (clock gacha, UIType/EventName ClockGacha; ApiClockGachaSetPerRollReq 1348 ->
// CommAck, ApiClockGachaDoRollReq 1349 -> ApiClockGachaDoRollAck 1350 always typed, buy 1352 -> CommAck, convert 1205, chests
// 1398/1204). Client contract (UIObjectEsmeraldaTurntablePage): PlayerEvent.ClockGacha with RemainNum on every slot, SlotType 1
// small (inner ring, <= 8) / 2 big (outer ring, <= 4), round finished at BigGot >= BigTotal; chest tasks TaskID >= 10 with
// Value = TotalGot threshold; one exchange (Need ticket -> To item); CustomData TicketItem/MaxPerRoll/Buy/DiscountBuy;
// buy limits = PlayerEvent task RecordTaskId TaskStatus (bought so far).
public sealed partial class LocalEventGacha
{
    public sealed record ClockSlot(int Type,int Weight,int Count,LocalLoot Loot);
    public sealed record ClockBuyOffer(int Task,int MaxBuy,int PriceGem,int Discount);
    public sealed record ClockChest(int TaskId,long Value,LocalLoot[] Loots);
    public sealed record ClockDef(string UiType,int Ticket,int MaxPerRoll,ClockSlot[] Slots,ClockChest[] Chests,ClockBuyOffer Buy,ClockBuyOffer? Discount):LocalGachaDef("clock-gacha",UiType)
    {
        public int BigTotal=>Slots.Where(s=>s.Type==2).Sum(s=>s.Count);
        public static LocalGachaDef Parse(string uiType,JsonElement e,Func<JsonElement,string,LocalLoot[]> loots,string id)
        {
            ClockBuyOffer Buy(JsonElement b,int task)=>new(Int(b,"recordTaskId",task),Int(b,"maxBuy",50),Int(b,"priceGem",100),Int(b,"discount",0));
            var d=new ClockDef(uiType,Int(e,"ticket",4230),Int(e,"maxPerRoll",5),
                e.GetProperty("slots").EnumerateArray().Select(s=>new ClockSlot(s.GetProperty("type").GetInt32(),s.GetProperty("weight").GetInt32(),
                    s.GetProperty("count").GetInt32(),One(loots,s.GetProperty("loot"),"slot"))).ToArray(),
                e.GetProperty("chests").EnumerateArray().Select((c,k)=>new ClockChest(10+k,c.GetProperty("value").GetInt64(),loots(c.GetProperty("loots"),"chest"))).ToArray(),
                Buy(e.GetProperty("buy"),1),e.TryGetProperty("discountBuy",out var db)?Buy(db,2):null);
            Require(uiType=="ClockGacha",id,"uiType must be ClockGacha (the page finds the event by EventName ClockGacha too)");
            Require(d.Slots.Count(s=>s.Type==1) is >=1 and <=8 && d.Slots.Count(s=>s.Type==2) is >=1 and <=4 && d.Slots.All(s=>s.Type is 1 or 2 && s.Weight>0 && s.Count>0 && s.Loot.Type==2),
                id,"1..8 small and 1..4 big item slots");
            Require(d.Slots.Where(s=>s.Type==2).Select(s=>s.Loot.SubType).Intersect(d.Slots.Where(s=>s.Type==1).Select(s=>s.Loot.SubType)).Count()==0,id,"big and small slots use different items");
            Require(d.Chests.Length is >=1 and <=5 && d.Chests.All(c=>c.Value>0 && c.Loots.Length>0 && c.Loots[0].Type==2),id,"1..5 chests with item loot");
            Require(d.MaxPerRoll is >=1 and <=5 && d.Buy.PriceGem>0 && d.Buy.Task is 1 or 2 && (d.Discount is null || d.Discount.Task!=d.Buy.Task),id,"roll/buy values");
            return d;
        }
    }

    // ---- state: {remain:[n...], hits:[[..]...], per, rolls, got, bigGot, bought:{task:n}} -------------------------------
    private static JsonObject ClockNormalize(ClockDef d,JsonObject s)
    {
        if(s["remain"] is not JsonArray){s["remain"]=new JsonArray(d.Slots.Select(v=>(JsonNode?)v.Count).ToArray());s["hits"]=new JsonArray(d.Slots.Select(_=>(JsonNode?)new JsonArray()).ToArray());}
        if(s["bought"] is not JsonObject)s["bought"]=new JsonObject();
        return s;
    }
    private static Dictionary<string,object?> ClockData(ClockDef d,JsonObject s)
    {
        var remain=A(s,"remain");var hits=A(s,"hits");
        return new()
        {
            ["Slots"]=d.Slots.Select((v,k)=>(object)new Dictionary<string,object?>{["SlotId"]=k+1,["SlotType"]=v.Type,["SWeight"]=v.Weight,["Loot"]=Loot(v.Loot),
                ["RemainNum"]=(int)remain[k]!,["LastHitsPos"]=hits[k]!.AsArray().Select(h=>(object)(int)h!).ToArray()}).ToArray(),
            ["TimesPerRoll"]=Math.Clamp(I(s,"per",1),1,d.MaxPerRoll),["BigTotal"]=d.BigTotal,["BigGot"]=I(s,"bigGot"),["RollTimes"]=I(s,"rolls"),["TotalGot"]=I(s,"got"),
        };
    }
    private static LocalGachaState ClockState(LocalEventStore store,long character,LocalEventInstance i,ClockDef d,Row row)
    {
        var s=ClockNormalize(d,Clone(row.State));var got=I(s,"got");var bought=s["bought"]!.AsObject();
        var tasks=new List<LocalTaskState>();
        foreach(var b in new[]{d.Buy,d.Discount}.OfType<ClockBuyOffer>())tasks.Add(new(b.Task,bought[b.Task.ToString()] is JsonValue v?(int)v:0));
        foreach(var c in d.Chests)
            tasks.Add(new(c.TaskId,store.Rewards.Exists(character,i.Def.Source,i.CycleKey+":chest"+c.TaskId)?-2:got>=c.Value?-1:got));
        return new(tasks.ToArray(),null,new Dictionary<string,object?>{["ClockGacha"]=ClockData(d,s)});
    }
    private void ClockEventX(Dictionary<string,object?> x,ClockDef d)
    {
        // RecordTaskId must be a NUMBER: EventHandler.GetPlayerTask compares TaskId == id strictly (a string "1" never matches -> "sold out").
        object Buy(ClockBuyOffer b)=>new{MaxBuy=b.MaxBuy,EventItemId=d.Ticket,PriceGem=b.PriceGem,RecordTaskId=b.Task,Discount=b.Discount};
        x["CustomData"]=d.Discount is { } disc?Json(new{TicketItem=d.Ticket,MaxPerRoll=d.MaxPerRoll,EnableSkipAni=1,Buy=Buy(d.Buy),DiscountBuy=Buy(disc)}):
            Json(new{TicketItem=d.Ticket,MaxPerRoll=d.MaxPerRoll,EnableSkipAni=1,Buy=Buy(d.Buy)});
        x["Tasks"]=d.Chests.Select(c=>(object)Task(c.TaskId,c.Value,"LC_EVENT_CLOCKGACHA_REMAINREWARD_COUNT","[]",c.Loots)).ToArray();
        // Rules popup: RMSlotType 1 = big list; weight = Odd x RichManSlotParam.
        x["Turntable"]=d.Slots.Select(v=>(object)new Dictionary<string,object?>{["Cycle"]=1,["Loots"]=new object[]{Loot(v.Loot)},["GemCost"]=0L,["Times5Cost"]=0L,
            ["TotalTime"]=0,["RMSlotType"]=v.Type==2?1:2,["RichManSlotParam"]=v.Count,["Odd"]=v.Weight}).ToArray();
    }
    // Chests (TaskID >= 10): claim once when TotalGot reached the threshold.
    private static LocalEventAction ClockClaim(LocalEventStore store,long account,long character,LocalEventInstance i,ClockDef d,int taskId)
    {
        if(d.Chests.FirstOrDefault(c=>c.TaskId==taskId) is not { } chest)return new(BadParam,"unknown-task",null,[],i);
        if(I(Load(store,character,i).State,"got")<chest.Value)return new(Forbidden,"chest-not-reached",null,[],i);
        return LocalEventStore.Finish(store.Rewards.Grant(account,character,i.Def.Source,i.CycleKey+":chest"+taskId,chest.Loots,null,null,new{chest=taskId}),chest.Loots,i,i.Def.Id,taskId);
    }

    private LocalEventReply ClockPerRoll(IReadOnlyDictionary<string,object?> f,long account,long character)
    {
        if(Active<ClockDef>(Str(f,"EventId")) is not ({ } i,{ } d))return new(Ack(1348,306),0,[]);
        var row=Load(store,character,i);var s=ClockNormalize(d,Clone(row.State));
        s["per"]=Math.Clamp((int)Long(f,"PerRoll"),1,d.MaxPerRoll);
        var a=Commit(account,character,i,row,s,[],[],"clock-per-roll");
        return a.Code==Ok?Reply(a,character,i.Def.Id,Ack(1348,Ok)):new(Ack(1348,a.Code),0,[]);
    }
    private LocalEventReply ClockRoll(IReadOnlyDictionary<string,object?> f,long account,long character)
    {
        var active=Active<ClockDef>(Str(f,"EventId"));
        var per=Math.Max(1,(int)Long(f,"PerRoll"));
        if(active is not ({ } i,{ } d))
            return new(protocol.Frame("ApiClockGachaDoRollAck",new Dictionary<string,object?>{["Code"]=306,["RealRoll"]=0,["FakeRoll"]=per}),0,[]);
        var row=Load(store,character,i);var s=ClockNormalize(d,Clone(row.State));
        var remain=A(s,"remain");var hits=A(s,"hits");
        foreach(var h in hits)h!.AsArray().Clear();
        per=Math.Min(per,d.MaxPerRoll);
        // Error answer: the pointers spin and hit nothing, the page recovers (never a bare CommAck).
        LocalEventReply Refuse(int code)=>new(protocol.Frame("ApiClockGachaDoRollAck",new Dictionary<string,object?>{["Code"]=code,["RealRoll"]=0,["FakeRoll"]=per,
            ["Clock"]=ClockData(d,s)}),0,[]);
        if(I(s,"bigGot")>=d.BigTotal)return Refuse(Forbidden);
        if(ItemCount(character,d.Ticket)<per)return Refuse(ResNotEnough);
        var gains=new List<LocalLoot>();var real=0;
        while(real<per && I(s,"bigGot")<d.BigTotal)
        {
            var weights=d.Slots.Select((v,k)=>(long)v.Weight*(int)remain[k]!).ToArray();
            var k=Pick(weights);var before=(int)remain[k]!;
            hits[k]!.AsArray().Add(Random(Math.Max(1,d.Slots[k].Weight*before)));
            remain[k]=before-1;gains.Add(d.Slots[k].Loot);real++;
            if(d.Slots[k].Type==2)s["bigGot"]=I(s,"bigGot")+1;
        }
        s["rolls"]=I(s,"rolls")+1;s["got"]=I(s,"got")+real;
        var a=Commit(account,character,i,row,s,gains,[new LocalLoot(2,d.Ticket,real)],"clock-roll");
        if(a.Code!=Ok)return Refuse(Code(a,ResNotEnough,ResNotEnough));
        return Reply(a,character,i.Def.Id,protocol.Frame("ApiClockGachaDoRollAck",new Dictionary<string,object?>
        {
            ["Code"]=Ok,["RealRoll"]=real,["FakeRoll"]=per-real,["Loots"]=new Dictionary<string,object?>{["Loots"]=Loots(gains)},["Clock"]=ClockData(d,s),
        }));
    }
    private LocalEventReply ClockBuy(IReadOnlyDictionary<string,object?> f,long account,long character)
    {
        if(Active<ClockDef>(Str(f,"EventId")) is not ({ } i,{ } d))return new(Ack(1352,306),0,[]);
        var buy=Bool(f,"Discount") && d.Discount is { } disc?disc:d.Buy;
        var n=(int)Long(f,"BuyCount");
        var row=Load(store,character,i);var s=ClockNormalize(d,Clone(row.State));var bought=s["bought"]!.AsObject();
        var done=bought[buy.Task.ToString()] is JsonValue v?(int)v:0;
        if(n<1 || done+n>buy.MaxBuy)return new(Ack(1352,Forbidden),0,[]);
        bought[buy.Task.ToString()]=done+n;
        var a=Commit(account,character,i,row,s,[new LocalLoot(2,d.Ticket,n)],[new LocalLoot(1,5,(long)buy.PriceGem*n)],"clock-buy");
        return a.Code==Ok?Reply(a,character,i.Def.Id,Ack(1352,Ok)):new(Ack(1352,Code(a,ResNotEnough,ResNotEnough)),0,[]);
    }
}
