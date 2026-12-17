using System.Text.Json;
using System.Text.Json.Nodes;

// local-event-gacha-v1, page EquipmentJar2 (equipment jar with a chosen target, UIType EquipmentJar2; select ApiEquipmentJarSelectReq
// 1298 -> CommAck + 1206; draw 1216 -> 1217 FortuneWheelNtf + CommAck; phase chest 1218 -> CommAck). Client contract
// (UIObjectAllUIEventMainPage_EquipmentJar2): Turntable Cycle 1 fixed slots (BeSelect false; the first carries GemCost/Times5Cost/
// TotalTime), one selectable slot (BeSelect true, RichManSlotParam = TargetGachaId), Cycle 99 choices (equipment blueprints,
// GachaId, OptionalParam ""), phase chests Cycle 2..6 (GemCost = draw threshold); CustomData showBP (blueprint ids, non-empty),
// newBP, frontItem; PlayerEvent.Turntable with Selects; drawing without a choice is refused with 8010.
public sealed partial class LocalEventGacha
{
    public const int JarChoiceCycle=99,JarUnselected=8010;
    public sealed record JarChoice(int GachaId,LocalLoot Loot);
    public sealed record JarPhaseDef(int Cycle,long Spins,LocalLoot[] Loots);
    public sealed record JarDef(string UiType,long GemCost,long Times5Cost,int DailyFree,int DailyHalf,WeightedLoot[] Fixed,int SelectGachaId,int SelectWeight,
        JarChoice[] Choices,JarPhaseDef[] Phases,int FrontItem):LocalGachaDef("equipment-jar",UiType)
    {
        public static LocalGachaDef Parse(string uiType,JsonElement e,Func<JsonElement,string,LocalLoot[]> loots,string id)
        {
            var fixedSlots=e.GetProperty("slots").EnumerateArray().Select(v=>new WeightedLoot(One(loots,v.GetProperty("loot"),"slot"),v.GetProperty("weight").GetInt32())).ToArray();
            var choices=e.GetProperty("choices").EnumerateArray().Select((v,k)=>new JarChoice(100+k,One(loots,v,"choice"))).ToArray();
            var phases=e.GetProperty("phases").EnumerateArray().Select((v,k)=>new JarPhaseDef(k+2,v.GetProperty("spins").GetInt64(),loots(v.GetProperty("loots"),"phase"))).ToArray();
            var d=new JarDef(uiType,Lng(e,"gemCost",300),Lng(e,"times5Cost",1350),Int(e,"dailyFree",1),Int(e,"dailyHalf",0),fixedSlots,fixedSlots.Length+1,
                Int(e,"selectWeight",5),choices,phases,Int(e,"frontItem",8009));
            Require(uiType=="EquipmentJar2",id,"uiType must be EquipmentJar2");
            Require(fixedSlots.Length is >=1 and <=7 && fixedSlots.All(s=>s.Weight>0 && s.Loot.Type==2),id,"1..7 fixed item slots");
            Require(choices.Length>=1 && choices.All(c=>c.Loot.Type==2),id,"choices (equipment blueprints)");
            Require(phases.Length is >=1 and <=5 && phases.All(p=>p.Spins>0 && p.Loots.Length>0) && phases.Select(p=>p.Spins).SequenceEqual(phases.Select(p=>p.Spins).Order()),id,"1..5 ascending phase chests");
            Require(d.GemCost>0 && d.Times5Cost>0 && d.SelectWeight>0,id,"costs");
            return d;
        }
    }
    // ---- state: {select (choice gacha id), all, freeDay, free, halfDay, half, phases:[cycle]} -----------------------------
    private static Dictionary<string,object?> JarTurntable(JarDef d,JsonObject s,string day)
    {
        var phases=A(s,"phases").Select(v=>(int)v!).ToHashSet();
        var t=new Dictionary<string,object?>{["CurrentTime"]=I(s,"all"),["CurrentFree"]=Math.Max(0,d.DailyFree-Daily(s,day,"free",0)),
            ["CurrentHalf"]=Math.Max(0,d.DailyHalf-Daily(s,day,"half",0)),["PhaseLootCnt"]=string.Join("|",d.Phases.Select(p=>phases.Contains(p.Cycle)?"1":"0")),["AllTime"]=I(s,"all")};
        t["Selects"]=I(s,"select")>0?new object[]{new Dictionary<string,object?>{["TargetGachaId"]=d.SelectGachaId,["SelectGachaId"]=I(s,"select")}}:Array.Empty<object>();
        return t;
    }
    private static LocalGachaState JarState(LocalEventStore store,LocalEventInstance i,JarDef d,Row row)=>
        new([],null,new Dictionary<string,object?>{["Turntable"]=JarTurntable(d,Clone(row.State),DayKey(store))});
    private void JarEventX(Dictionary<string,object?> x,JarDef d)
    {
        x["CustomData"]=Json(new{showBP=d.Choices.Select(c=>c.Loot.SubType).ToArray(),newBP=Array.Empty<int>(),frontItem=d.FrontItem});
        var total=d.Fixed.Sum(f=>(long)f.Weight)+d.SelectWeight;
        Dictionary<string,object?> Entry(int cycle,LocalLoot[] l,long gem)=>new(){["Cycle"]=cycle,["Loots"]=Loots(l),["GemCost"]=gem,["Times5Cost"]=d.Times5Cost,
            ["TotalTime"]=9999,["OptionalParam"]="",["RichManSlotParam"]=0,["BeSelect"]=false};
        var list=new List<object>();
        list.AddRange(d.Fixed.Select((f,k)=>{var e=Entry(1,[f.Loot],d.GemCost);e["GachaId"]=k+1;e["Odd"]=(int)(f.Weight*10000/total);return (object)e;}));
        var sel=Entry(1,[d.Choices[0].Loot],d.GemCost);sel["GachaId"]=d.SelectGachaId;sel["BeSelect"]=true;sel["RichManSlotParam"]=d.SelectGachaId;
        sel["Odd"]=(int)(d.SelectWeight*10000/total);list.Add(sel);
        list.AddRange(d.Choices.Select(c=>{var e=Entry(JarChoiceCycle,[c.Loot],0);e["GachaId"]=c.GachaId;return (object)e;}));
        list.AddRange(d.Phases.Select(p=>(object)Entry(p.Cycle,p.Loots,p.Spins)));
        x["Turntable"]=list.ToArray();
    }

    private LocalEventReply JarSelect(IReadOnlyDictionary<string,object?> f,long account,long character)
    {
        if(Active<JarDef>(Str(f,"EventId")) is not ({ } i,{ } d))return new(Ack(1298,306),0,[]);
        var sel=(f.GetValueOrDefault("Selects") as IEnumerable<object?>)?.OfType<IReadOnlyDictionary<string,object?>>().FirstOrDefault();
        var choice=sel is null?0:(int)Long(sel,"SelectGachaId");
        if(d.Choices.All(c=>c.GachaId!=choice))return new(Ack(1298,8011),0,[]);
        var row=Load(store,character,i);var s=Clone(row.State);s["select"]=choice;
        var a=Commit(account,character,i,row,s,[],[],"jar-select");
        return a.Code==Ok?Reply(a,character,i.Def.Id,Ack(1298,Ok)):new(Ack(1298,a.Code),0,[]);
    }
    private LocalEventReply JarSpin(IReadOnlyDictionary<string,object?> f,long account,long character)
    {
        if(Active<JarDef>(Str(f,"EventId")) is not ({ } i,{ } d))return new(Ack(1216,306),0,[]);
        var row=Load(store,character,i);var s=Clone(row.State);var day=DayKey();
        var choice=d.Choices.FirstOrDefault(c=>c.GachaId==I(s,"select"));
        if(choice is null)return new(Ack(1216,JarUnselected),0,[]);
        var five=Bool(f,"Time5s");var count=five?5:1;
        var freeUsed=Daily(s,day,"free",0);var halfUsed=Daily(s,day,"half",0);
        long price;
        if(five)price=d.Times5Cost;
        else if(freeUsed<d.DailyFree){price=0;s["free"]=freeUsed+1;}
        else if(halfUsed<d.DailyHalf){price=d.GemCost/2;s["half"]=halfUsed+1;}
        else price=d.GemCost;
        var weights=d.Fixed.Select(v=>(long)v.Weight).Append(d.SelectWeight).ToArray();
        var gains=Enumerable.Range(0,count).Select(_=>{var k=Pick(weights);return k<d.Fixed.Length?d.Fixed[k].Loot:choice.Loot;}).ToList();
        s["all"]=I(s,"all")+count;
        var a=Commit(account,character,i,row,s,gains,price>0?[new LocalLoot(1,5,price)]:[],"jar-spin");
        if(a.Code!=Ok)return new(Ack(1216,Code(a,ResNotEnough,ResNotEnough)),0,[]);
        return Reply(a,character,i.Def.Id,protocol.Frame("ApiPlayerEventGachaTurntableNtf",new Dictionary<string,object?>{
            ["LootsArray"]=gains.Select(l=>(object)new Dictionary<string,object?>{["Loots"]=new object[]{Loot(l)}}).ToArray(),
            ["CostGem"]=price,["EventName"]=i.Def.EventName,["CostType"]=0}),Ack(1216,Ok));
    }
    private LocalEventReply JarPhase(IReadOnlyDictionary<string,object?> f,long account,long character)
    {
        if(Active<JarDef>(Str(f,"EventId")) is not ({ } i,{ } d))return new(Ack(1218,306),0,[]);
        var cycle=(int)Long(f,"PhaseLoot");
        if(d.Phases.FirstOrDefault(p=>p.Cycle==cycle) is not { } phase)return new(Ack(1218,BadParam),0,[]);
        var row=Load(store,character,i);var s=Clone(row.State);
        var done=A(s,"phases");
        if(I(s,"all")<phase.Spins || done.Any(v=>(int)(v!)==cycle))return new(Ack(1218,Forbidden),0,[]);
        s["phases"]=new JsonArray(done.Select(v=>(JsonNode?)(int)v!).Append(cycle).ToArray());
        var a=Commit(account,character,i,row,s,phase.Loots,[],"jar-phase",cycle);
        return a.Code==Ok?Reply(a,character,i.Def.Id,Ack(1218,Ok)):new(Ack(1218,a.Code),0,[]);
    }
}
