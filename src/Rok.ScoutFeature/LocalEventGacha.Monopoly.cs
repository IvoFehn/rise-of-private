using System.Text.Json;
using System.Text.Json.Nodes;

// local-event-gacha-v1, page Monopoly (UIType and EventName "Monopoly", UIObjectAllUIEventMainPage_Monopoly). Client contract:
// EventX.Turntable = the 28 board slots first (Cycle 1, board order; slot 1 = start, RMSlotType 3 without loots; Turntable[1].GemCost =
// price of a silver roll, TotalTime = silver roll limit > 0), then the chests Cycle 2..6 (GemCost = roll threshold against AllTime-1).
// PlayerEvent.Turntable: CurrentTime = silver rolls + 1, AllTime = rolls + 1, CurrentFree/CurrentHalf, PhaseLootCnt = claimed chest
// cycles "2|4", RichManSlotIdx (0-based), RichManGoldDice, RichManBase (1/2/4), RichManBackwards. Roll 1216 {RichManGold} -> resources/
// items, 1206, 1217 {EventName Monopoly, CostGem, RichMan{..., RichManStartSlotIdx, Walk[]{Type 1 silver / 2 gold / 3 forward / 4 free,
// Steps signed, RwdRatio >= 1}}}, ApiCommAck{1216,1} (every OK needs the 1217, the page unlocks its buttons on it). Chest 1218
// {PhaseLoot = cycle} -> 1206 + ApiCommAck{1218,1}. The walk rules below replay what the client animates (proto 17/19/20).
public sealed partial class LocalEventGacha
{
    public const int MonopolySlots=28,MonopolyMaxWalk=8,MonopolyMaxRatio=4;
    public sealed record MonopolySlot(int Type,int Param,LocalLoot? Loot);
    public sealed record MonopolyChest(int Cycle,long Rolls,LocalLoot[] Loots);
    public sealed record MonopolyDef(string UiType,long GemCost,int DailyFree,int DailyHalf,int Limit,MonopolySlot[] Slots,MonopolyChest[] Chests):LocalGachaDef("monopoly",UiType)
    {
        public static LocalGachaDef Parse(string uiType,JsonElement e,Func<JsonElement,string,LocalLoot[]> loots,string id)
        {
            var slots=e.GetProperty("slots").EnumerateArray().Select(v=>new MonopolySlot(v.GetProperty("type").GetInt32(),Int(v,"param",0),
                v.TryGetProperty("loot",out var l)?One(loots,l,"slot"):null)).ToArray();
            var chests=e.GetProperty("chests").EnumerateArray().Select((v,k)=>new MonopolyChest(k+2,v.GetProperty("rolls").GetInt64(),loots(v.GetProperty("loots"),"chest"))).ToArray();
            var d=new MonopolyDef(uiType,Lng(e,"gemCost",100),Int(e,"dailyFree",1),Int(e,"dailyHalf",0),Int(e,"limit",9999),slots,chests);
            Require(uiType=="Monopoly",id,"uiType must be Monopoly");
            Require(slots.Length==MonopolySlots && slots[0].Type==3 && slots[0].Loot is null && slots.Skip(1).All(s=>s.Type is >=1 and <=9 && s.Type!=3),id,"28 slots, slot 1 = start (type 3)");
            Require(slots.All(s=>s.Type<5?(s.Type==3 || s.Loot is not null):s.Loot is null),id,"item slots (types 1/2/4) with one loot, special slots without");
            Require(slots.All(s=>s.Type!=7 || s.Param is >=1 and <=6),id,"forward slots: param 1..6 steps");
            Require(chests.Length==5 && chests.All(c=>c.Rolls>0 && c.Loots.Length>0) && chests.Select(c=>c.Rolls).SequenceEqual(chests.Select(c=>c.Rolls).Order()),id,"5 ascending chests (cycles 2..6)");
            Require(d.GemCost>=2 && d.Limit>0 && d.DailyFree>=0 && d.DailyHalf>=0,id,"price/limit");
            return d;
        }
    }
    // ---- state: {pos (0-based), back, base, gold, used (silver rolls), rolls (all rolls), freeDay, free, halfDay, half, chests:[cycle]} ----
    private static string MonopolyPhases(JsonObject s)
    {
        var c=A(s,"chests").Select(v=>(int)v!).Order().ToArray();
        // "0" = nothing claimed: the client maps every value v to the chest index v-1 (index -1 is no chest).
        return c.Length==0?"0":string.Join("|",c);
    }
    private static Dictionary<string,object?> MonopolyTurntable(MonopolyDef d,JsonObject s,string day)=>new()
    {
        ["CurrentTime"]=I(s,"used")+1,["CurrentFree"]=Math.Max(0,d.DailyFree-Daily(s,day,"free",0)),["CurrentHalf"]=Math.Max(0,d.DailyHalf-Daily(s,day,"half",0)),
        ["PhaseLootCnt"]=MonopolyPhases(s),["AllTime"]=I(s,"rolls")+1,["RichManGoldDice"]=I(s,"gold"),["RichManSlotIdx"]=I(s,"pos"),
        ["RichManBackwards"]=B(s,"back"),["RichManBase"]=Math.Max(1,I(s,"base",1)),
    };
    private static LocalGachaState MonopolyState(LocalEventStore store,MonopolyDef d,Row row)=>
        new([],null,new Dictionary<string,object?>{["Turntable"]=MonopolyTurntable(d,Clone(row.State),DayKey(store))});
    private static void MonopolyEventX(Dictionary<string,object?> x,MonopolyDef d)
    {
        x["EventName"]="Monopoly";
        var list=d.Slots.Select(s=>(object)new Dictionary<string,object?>{["Cycle"]=1,["Loots"]=s.Loot is { } l?new object[]{Loot(l)}:Array.Empty<object>(),
            ["GemCost"]=d.GemCost,["Times5Cost"]=0,["TotalTime"]=d.Limit,["RMSlotType"]=s.Type,["RichManSlotParam"]=s.Param}).ToList();
        list.AddRange(d.Chests.Select(c=>(object)new Dictionary<string,object?>{["Cycle"]=c.Cycle,["Loots"]=Loots(c.Loots),["GemCost"]=c.Rolls,
            ["Times5Cost"]=0,["TotalTime"]=d.Limit}));
        x["Turntable"]=list.ToArray();
        x["CustomData"]=System.Text.Encoding.UTF8.GetBytes("{}");
    }
    private static int Wrap(int p)=>((p%MonopolySlots)+MonopolySlots)%MonopolySlots;
    public sealed record MonopolyStep(int Type,int Steps,int Ratio);
    // One roll (own rules local-event-gacha-v1, docs/local-rules/event-gacha.md "Monopoly"): the walk the client animates and the loots
    // it shows. Passing a slot: types 3/4 +1 gold die, types 2/4 their loot x1. Landing: base multiplier (Double slot before, x2 again for
    // a gold die, at most x4), then the slot effect (6 gold dice +1/+2, 5 Double x2/x4 for the next landing, 7 forward param (x2 gold),
    // 8 direction flip (blocked by a gold die), 9 free roll(s): one more silver-free roll, two for a gold die), then the loot x ratio and the
    // pass reward again. At most 8 walk entries per roll.
    public (MonopolyStep[] Walk,List<LocalLoot> Gains,int Start) MonopolyRoll(MonopolyDef d,JsonObject s,bool golden)
    {
        var pos=I(s,"pos");var back=B(s,"back");var bas=Math.Max(1,I(s,"base",1));var gold=I(s,"gold");var start=pos;
        var gains=new List<LocalLoot>();var walk=new List<MonopolyStep>();
        var queue=new Queue<(int Type,int N)>();queue.Enqueue((golden?2:1,Random(6)+1));
        void Pass(int p)
        {
            var slot=d.Slots[p];
            if(slot.Type is 3 or 4)gold++;
            if(slot.Type is 2 or 4 && slot.Loot is { } l)gains.Add(l);
        }
        while(queue.Count>0 && walk.Count<MonopolyMaxWalk)
        {
            var (type,n)=queue.Dequeue();var dir=back?-1:1;
            var steps=type==3?n:dir*n;var g=type==2;var sign=Math.Sign(steps);
            var ratio=Math.Min(MonopolyMaxRatio,bas*(g?2:1));
            for(var k=1;k<Math.Abs(steps);k++)Pass(Wrap(pos+sign*k));
            pos=Wrap(pos+steps);var slot=d.Slots[pos];bas=1;
            switch(slot.Type)
            {
                case 6:gold+=g?2:1;break;
                case 5:bas=g?4:2;break;
                case 7:queue.Enqueue((3,dir*slot.Param*(g?2:1)));break;
                case 8:if(!g)back=!back;break;
                case 9:for(var k=0;k<(g?2:1);k++)queue.Enqueue((4,Random(6)+1));break;
            }
            if(slot.Loot is { } l)gains.Add(l with{Value=checked(l.Value*ratio)});
            Pass(pos);
            walk.Add(new(type,steps,ratio));
        }
        s["pos"]=pos;s["back"]=back;s["base"]=bas;s["gold"]=gold;
        return (walk.ToArray(),gains,start);
    }
    private LocalEventReply MonopolySpin(IReadOnlyDictionary<string,object?> f,long account,long character)
    {
        if(Active<MonopolyDef>(Str(f,"EventId")) is not ({ } i,{ } d))return new(Ack(1216,306),0,[]);
        var row=Load(store,character,i);var s=Clone(row.State);var day=DayKey();
        var golden=Bool(f,"RichManGold");
        long price=0;
        if(golden)
        {
            if(I(s,"gold")<1)return new(Ack(1216,Forbidden),0,[]);
            s["gold"]=I(s,"gold")-1;
        }
        else
        {
            if(I(s,"used")>=d.Limit)return new(Ack(1216,Forbidden),0,[]);
            var freeUsed=Daily(s,day,"free",0);var halfUsed=Daily(s,day,"half",0);
            if(freeUsed<d.DailyFree)s["free"]=freeUsed+1;
            else if(halfUsed<d.DailyHalf){price=d.GemCost/2;s["half"]=halfUsed+1;}
            else price=d.GemCost;
            s["used"]=I(s,"used")+1;
        }
        s["rolls"]=I(s,"rolls")+1;
        var (walk,gains,start)=MonopolyRoll(d,s,golden);
        var merged=gains.GroupBy(l=>(l.Type,l.SubType)).Select(g=>new LocalLoot(g.Key.Type,g.Key.SubType,g.Sum(v=>v.Value))).ToArray();
        var a=Commit(account,character,i,row,s,merged,price>0?[new LocalLoot(1,5,price)]:[],golden?"monopoly-gold":"monopoly-roll");
        if(a.Code!=Ok)return new(Ack(1216,Code(a,ResNotEnough,ResNotEnough)),0,[]);
        var richMan=new Dictionary<string,object?>{["RichManGoldDice"]=I(s,"gold"),["RichManSlotIdx"]=I(s,"pos"),["RichManBackwards"]=B(s,"back"),
            ["RichManBase"]=Math.Max(1,I(s,"base",1)),["RichManStartSlotIdx"]=start,
            ["Walk"]=walk.Select(w=>(object)new Dictionary<string,object?>{["Type"]=w.Type,["Steps"]=w.Steps,["RwdRatio"]=w.Ratio}).ToArray()};
        return Reply(a,character,i.Def.Id,protocol.Frame("ApiPlayerEventGachaTurntableNtf",new Dictionary<string,object?>{
            ["LootsArray"]=Array.Empty<object>(),["CostGem"]=price,["EventName"]="Monopoly",["RichMan"]=richMan,["CostType"]=0}),Ack(1216,Ok));
    }
    // Chest 1218 {PhaseLoot = cycle}: any reached chest (rolls >= threshold), each once.
    private LocalEventReply MonopolyChestClaim(IReadOnlyDictionary<string,object?> f,long account,long character)
    {
        if(Active<MonopolyDef>(Str(f,"EventId")) is not ({ } i,{ } d))return new(Ack(1218,306),0,[]);
        var cycle=(int)Long(f,"PhaseLoot");
        if(d.Chests.FirstOrDefault(c=>c.Cycle==cycle) is not { } chest)return new(Ack(1218,BadParam),0,[]);
        var row=Load(store,character,i);var s=Clone(row.State);var done=A(s,"chests");
        if(I(s,"rolls")<chest.Rolls || done.Any(v=>(int)(v!)==cycle))return new(Ack(1218,Forbidden),0,[]);
        s["chests"]=new JsonArray(done.Select(v=>(JsonNode?)(int)v!).Append(cycle).ToArray());
        var a=Commit(account,character,i,row,s,chest.Loots,[],"monopoly-chest",cycle);
        return a.Code==Ok?Reply(a,character,i.Def.Id,Ack(1218,Ok)):new(Ack(1218,a.Code),0,[]);
    }
}
