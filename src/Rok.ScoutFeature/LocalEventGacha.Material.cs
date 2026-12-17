using System.Text.Json;
using System.Text.Json.Nodes;

// local-event-gacha-v1, page PuzzleBox (equipment material gacha, UIType PuzzleBox, ApiEquipMaterialGachaReq 5000 ->
// ApiEquipMaterialGachaAck 5001). Client contract (UIObjectAllUIEventMainPage_PuzzleBox): 4x4 grid (positions 0..15), 15 normal
// boxes + one big prize box (ID >= 10000), every box carries its Loot, BigPrizeBoxes with Loot always present, CustomData
// LuckyValueBasic required, Turntable cycles 192060701 (normal pool) / 192060702 (bonus pool) / 192060703 (big prize) for
// the info views. Luck: += CriticalTimes x LuckyValueBasic per opened box exactly like the client; at 1000 the bonus draw
// (SpecialTriggered) must be taken before further draws (9700). Free draws are counted before the draw item 4244.
public sealed partial class LocalEventGacha
{
    public const int NormalCycle=192060701,BonusCycle=192060702,BigCycle=192060703,Grid=16,LuckFull=1000;
    public sealed record WeightedLoot(LocalLoot Loot,int Weight);
    public sealed record MaterialDef(string UiType,int PayItem,int FreeItem,int FreePerItem,int Lucky,int DrawLimit,int CheckLevel,int FreeDaily,
        int GemPerItem,int ExchangePerDay,LocalLoot[] Normal,LocalLoot Big,WeightedLoot[] Bonus,int[] Crit,int[] BigAt):LocalGachaDef("material-gacha",UiType)
    {
        public static LocalGachaDef Parse(string uiType,JsonElement e,Func<JsonElement,string,LocalLoot[]> loots,string id)
        {
            var d=new MaterialDef(uiType,Int(e,"payItem",4244),Int(e,"freeItem",4245),Int(e,"freePerItem",5),Int(e,"luckyValue",50),Int(e,"drawLimit",300),
                Int(e,"checkLevel",8),Int(e,"freeDaily",1),Int(e,"gemPerItem",200),Int(e,"exchangePerDay",20),
                e.GetProperty("normal").EnumerateArray().Select(v=>One(loots,v,"normal")).ToArray(),One(loots,e.GetProperty("big"),"big"),
                e.GetProperty("bonus").EnumerateArray().Select(v=>new WeightedLoot(One(loots,v.GetProperty("loot"),"bonus"),v.GetProperty("weight").GetInt32())).ToArray(),
                e.GetProperty("critWeights").EnumerateArray().Select(v=>v.GetInt32()).ToArray(),
                e.GetProperty("bigAtWeights").EnumerateArray().Select(v=>v.GetInt32()).ToArray());
            Require(uiType=="PuzzleBox",id,"uiType must be PuzzleBox");
            Require(d.Normal.Length==Grid-1 && d.Normal.All(l=>l.Type==2) && d.Big.Type==2,id,"15 normal item loots and an item big prize");
            Require(d.Bonus.Length>0 && d.Bonus.All(b=>b.Weight>0 && b.Loot.Type==2),id,"bonus pool of items");
            Require(d.Crit.Length>0 && d.Crit.All(w=>w>=0) && d.Crit.Sum()>0 && d.BigAt.Length==Grid && d.BigAt.All(w=>w>=0) && d.BigAt.Sum()>0,id,"critical and big prize weights (16)");
            Require(d.Lucky is >0 and <=LuckFull && d.DrawLimit>0 && d.GemPerItem>0,id,"luck/draw values");
            return d;
        }
    }

    // ---- state: {started, layer, boxes:[{id,pos,cfg,crit}], bigAt, drawn, finished, after:[ids], luck, special, free, freeDay, total, exDay, ex}
    private JsonObject MaterialLayer(MaterialDef d,JsonObject s,int layer)
    {
        var boxes=new JsonArray();
        for(var n=0;n<Grid-1;n++)boxes.Add(new JsonObject{["id"]=n+1,["pos"]=-1,["cfg"]=n+1,["crit"]=0});
        boxes.Add(new JsonObject{["id"]=TreasureId+layer,["pos"]=-1,["cfg"]=0,["crit"]=0});
        s["layer"]=layer;s["boxes"]=boxes;s["bigAt"]=Pick(d.BigAt.Select(w=>(long)w).ToArray())+1;s["drawn"]=0;s["finished"]=false;s["after"]=new JsonArray();
        return s;
    }
    private static LocalLoot MaterialLoot(MaterialDef d,int id)=>id>=TreasureId?d.Big:d.Normal[id-1];
    private static JsonObject MaterialNormalize(MaterialDef d,JsonObject s,string day)
    {
        if(S(s,"freeDay")!=day){s["freeDay"]=day;s["free"]=Math.Max(I(s,"free"),d.FreeDaily);}
        Daily(s,day,"ex",d.ExchangePerDay);
        return s;
    }
    private static Dictionary<string,object?> MaterialBox(MaterialDef d,JsonObject b)=>new()
        {["ID"]=I(b,"id"),["Loot"]=Loot(MaterialLoot(d,I(b,"id"))),["Pos"]=I(b,"pos",-1),["CfgId"]=I(b,"cfg"),["CriticalTimes"]=I(b,"crit"),["IsSpecial"]=I(b,"id")>=TreasureId};
    private static Dictionary<string,object?> MaterialData(MaterialDef d,JsonObject s)
    {
        var boxes=A(s,"boxes").Select(n=>n!.AsObject()).ToList();
        if(boxes.Count==0)
        {
            for(var n=0;n<Grid-1;n++)boxes.Add(new JsonObject{["id"]=n+1,["pos"]=-1,["cfg"]=n+1,["crit"]=0});
            boxes.Add(new JsonObject{["id"]=TreasureId+1,["pos"]=-1,["cfg"]=0,["crit"]=0});
        }
        var after=A(s,"after").Select(v=>(int)v!).ToHashSet();
        var big=boxes.Single(b=>I(b,"id")>=TreasureId);
        return new()
        {
            ["CurrentLayer"]=Math.Max(1,I(s,"layer")),["MaxLayer"]=999,
            ["Boxes"]=boxes.Where(b=>!after.Contains(I(b,"id"))).Select(b=>(object)MaterialBox(d,b)).ToArray(),
            ["BigPrizeBoxes"]=new Dictionary<string,object?>{["BigPrizeBoxID"]=I(big,"id"),["Loot"]=Loot(d.Big),["IsSpecial"]=true},
            ["CurrentLayerFinished"]=B(s,"finished"),["EventGemCostPerItem"]=d.GemPerItem,["ExchangeTimeLeftCurDay"]=I(s,"ex"),
            ["FreeTimeLeft"]=L(s,"free"),["Luck"]=I(s,"luck"),["TotalDrawCnt"]=I(s,"total"),["SpecialTriggered"]=B(s,"special"),
            ["BoxesAfterFinalPrize"]=boxes.Where(b=>after.Contains(I(b,"id"))).Select(b=>(object)MaterialBox(d,b)).ToArray(),
            ["EventStarted"]=B(s,"started"),
        };
    }
    private static LocalGachaState MaterialState(LocalEventStore store,LocalEventInstance i,MaterialDef d,Row row)=>
        new([],null,new Dictionary<string,object?>{["MaterialGacha"]=MaterialData(d,MaterialNormalize(d,Clone(row.State),DayKey(store)))});
    private void MaterialEventX(Dictionary<string,object?> x,MaterialDef d)
    {
        x["CustomData"]=Json(new{LuckyValueBasic=d.Lucky,DrawLimit=d.DrawLimit,CheckValidLv=d.CheckLevel,DrawItemID=d.PayItem,FreeTimeLimit=d.FreeDaily});
        Dictionary<string,object?> T(int cycle,LocalLoot l,int gacha,int odd)=>new(){["Cycle"]=cycle,["Loots"]=new object[]{Loot(l)},["GemCost"]=0L,["Times5Cost"]=0L,
            ["TotalTime"]=0,["GachaId"]=gacha,["Odd"]=odd};
        var list=new List<object>();
        list.AddRange(d.Normal.Select((l,k)=>(object)T(NormalCycle,l,k+1,1)));
        list.Add(T(BigCycle,d.Big,1,1));
        list.AddRange(d.Bonus.Select((b,k)=>(object)T(BonusCycle,b.Loot,k+1,b.Weight)));
        x["Turntable"]=list.ToArray();
    }

    // ---- 5000 --------------------------------------------------------------------------------------
    public const int MDrawOne=1,MDrawAll=2,MStart=3,MSpecial=4,MQuery=5,MNext=6,MExchange=7;
    private LocalEventReply Material(IReadOnlyDictionary<string,object?> f,long account,long character)
    {
        LocalEventReply Fail(int code)=>new(Ack(5000,code),0,[]);
        if(Active<MaterialDef>(Str(f,"EventId")) is not ({ } i,{ } d))return Fail(306);
        var row=Load(store,character,i);var day=DayKey();
        var s=MaterialNormalize(d,Clone(row.State),day);
        LocalEventReply Done(LocalEventAction a,Dictionary<string,object?> ack)
        {
            if(a.Code!=Ok)return Fail(Code(a,ResNotEnough,9703));
            ack["Code"]=Ok;ack["LayerData"]=MaterialData(d,s);
            return Reply(a,character,i.Def.Id,protocol.Frame("ApiEquipMaterialGachaAck",ack));
        }
        var action=(int)Long(f,"Action");
        switch(action)
        {
            case MQuery:return new([],0,protocol.Frame("ApiEquipMaterialGachaAck",new Dictionary<string,object?>{["Code"]=Ok,["LayerData"]=MaterialData(d,s)}));
            case MStart:
            {
                if(B(s,"started"))return Done(new(Ok,"started",null,[],i),[]);
                s["started"]=true;MaterialLayer(d,s,1);
                return Done(Commit(account,character,i,row,s,[],[],"material-start"),[]);
            }
            case MDrawOne:
            case MDrawAll:
            {
                if(!B(s,"started"))return Fail(9702);
                if(B(s,"finished"))return Fail(9048);
                if(B(s,"special"))return Fail(9700);
                var boxes=A(s,"boxes").Select(n=>n!.AsObject()).ToList();
                var taken=boxes.Select(b=>I(b,"pos",-1)).Where(p=>p>=0).ToHashSet();
                var free=I(s,"free");var items=ItemCount(character,d.PayItem);
                var budget=action==MDrawOne?1:Grid;
                if(free+items<1)return Fail(9703);
                if(I(s,"total")>=d.DrawLimit)return Fail(9701);
                var opened=new List<JsonObject>();var gains=new List<LocalLoot>();var freeUsed=0;var paid=0;
                var luck=I(s,"luck");var special=false;var finished=false;
                void Open(JsonObject box,int pos)
                {
                    box["pos"]=pos;taken.Add(pos);
                    var crit=Pick(d.Crit.Select(w=>(long)w).ToArray())+1;box["crit"]=crit;
                    luck+=crit*d.Lucky;
                    if(luck>=LuckFull){luck=LuckFull;special=true;}
                    gains.Add(MaterialLoot(d,I(box,"id")));
                }
                while(opened.Count<budget && !finished && !special && free-freeUsed+items-paid>0 && I(s,"total")+opened.Count<d.DrawLimit)
                {
                    int pos;
                    if(action==MDrawOne)
                    {
                        pos=(int)Long(f,"DrawBoxAtPos");
                        if(pos is <0 or >=Grid || taken.Contains(pos))return Fail(9702);
                    }
                    else{var open=Enumerable.Range(0,Grid).Where(p=>!taken.Contains(p)).ToList();pos=open[Random(open.Count)];}
                    var drawn=I(s,"drawn")+1;s["drawn"]=drawn;
                    var normals=boxes.Where(b=>I(b,"pos",-1)<0 && I(b,"id")<TreasureId).ToList();
                    var box=drawn>=I(s,"bigAt") || normals.Count==0?boxes.Single(b=>I(b,"id")>=TreasureId):normals[Random(normals.Count)];
                    Open(box,pos);opened.Add(box);
                    if(free-freeUsed>0)freeUsed++;else paid++;
                    if(I(box,"id")>=TreasureId)finished=true;
                }
                var after=new List<JsonObject>();
                if(finished)
                {
                    // Own rule: the remaining boxes open for free after the big prize (BoxesAfterFinalPrize).
                    foreach(var box in boxes.Where(b=>I(b,"pos",-1)<0).ToList())
                    {
                        var open=Enumerable.Range(0,Grid).Where(p=>!taken.Contains(p)).ToList();
                        Open(box,open[Random(open.Count)]);after.Add(box);
                    }
                    s["after"]=new JsonArray(after.Select(b=>(JsonNode?)I(b,"id")).ToArray());
                }
                s["luck"]=luck;s["special"]=special;s["finished"]=finished;s["free"]=free-freeUsed;s["total"]=I(s,"total")+paid;
                var a=Commit(account,character,i,row,s,gains,paid>0?[new LocalLoot(2,d.PayItem,paid)]:[],action==MDrawOne?"material-draw":"material-auto");
                return Done(a,new()
                {
                    ["BoxesOpen"]=opened.Select(b=>(object)MaterialBox(d,b)).ToArray(),["LayerFinished"]=finished,
                    ["BoxesAfterFinalPrize"]=after.Select(b=>(object)MaterialBox(d,b)).ToArray(),["SpecialTriggered"]=special,
                    ["CostFreeTime"]=(long)freeUsed,["AutoOpenCnt"]=action==MDrawAll?(long)opened.Count:0L,
                });
            }
            case MSpecial:
            {
                if(!B(s,"special"))return Fail(9702);
                var pick=d.Bonus[Pick(d.Bonus.Select(b=>(long)b.Weight).ToArray())].Loot;
                s["special"]=false;s["luck"]=Math.Max(0,I(s,"luck")-LuckFull);
                var gains=new List<LocalLoot>();
                // The free-draw item becomes free draws directly (the client has no use flow for item 4245).
                if(pick.Type==2 && pick.SubType==d.FreeItem)s["free"]=I(s,"free")+(int)pick.Value*d.FreePerItem;else gains.Add(pick);
                var a=Commit(account,character,i,row,s,gains,[],"material-bonus");
                return Done(a,new(){["BoxesOpen"]=new object[]{new Dictionary<string,object?>{["ID"]=(int)Long(f,"BigPrizeBoxID"),["Loot"]=Loot(pick),["Pos"]=0,["CfgId"]=0,["CriticalTimes"]=1}}});
            }
            case MNext:
            {
                if(!B(s,"finished"))return Fail(9043);
                MaterialLayer(d,s,I(s,"layer")+1);
                return Done(Commit(account,character,i,row,s,[],[],"material-next"),[]);
            }
            case MExchange:
            {
                var n=(int)Long(f,"ItemExchangeCnt");var left=I(s,"ex");
                if(n<1)return Fail(BadParam);
                if(n>left)return Fail(9704);
                s["ex"]=left-n;
                var a=Commit(account,character,i,row,s,[new LocalLoot(2,d.PayItem,n)],[new LocalLoot(1,5,(long)d.GemPerItem*n)],"material-exchange");
                return Done(a,new(){["ExchangeTimeLeftCurDay"]=left-n});
            }
            default:return Fail(BadParam);
        }
    }
}
