using System.Text.Json;
using System.Text.Json.Nodes;

// local-event-gacha-v1, page EquipmentLottery ("Equipment Card Flop", UIType EquipmentLottery, ApiEquipGachaReq 1330 ->
// ApiEquipGachaAck 1331). Client contract (UIObjectAllUIEventMainPage_EquipmentLottery): PlayerEvent.EquipGachaLayerData must
// exist (else InputBlock), 26 bricks per layer (positions 0..25), treasure box ID 10000 without loot until opened, unopened
// Pos -1, chosen prize -1 = none, big prize IDs 1..N, errors as ApiCommAck{1330,9040..9049}. Hammers are an item
// (CustomData.DrawItemID 4144) counted by the client from the bag, so every change goes out as item/resource pushes.
public sealed partial class LocalEventGacha
{
    public const int Bricks=26,TreasureId=10000;
    public sealed record LotteryBox(LocalLoot Loot,int Weight,int Cfg);
    public sealed record LotteryPrize(LocalLoot Loot,int Times,bool Special);
    public sealed record LotteryDef(string UiType,int DrawItem,int CheckLevel,int MaxLayer,int SpecialEvery,int GemPerItem,int ExchangePerDay,
        LocalLoot[] FreeDaily,LotteryBox[] Boxes,LotteryPrize[] Prizes):LocalGachaDef("equip-lottery",UiType)
    {
        public static LocalGachaDef Parse(string uiType,JsonElement e,Func<JsonElement,string,LocalLoot[]> loots,string id)
        {
            var boxes=e.GetProperty("boxes").EnumerateArray().Select(b=>new LotteryBox(One(loots,b.GetProperty("loot"),"box"),b.GetProperty("weight").GetInt32(),Int(b,"cfg",1))).ToArray();
            var prizes=e.GetProperty("prizes").EnumerateArray().Select(p=>new LotteryPrize(One(loots,p.GetProperty("loot"),"prize"),p.GetProperty("times").GetInt32(),
                p.TryGetProperty("special",out var sp) && sp.GetBoolean())).ToArray();
            var d=new LotteryDef(uiType,Int(e,"drawItem",4144),Int(e,"checkLevel",1),Int(e,"maxLayer",10),Int(e,"specialEvery",5),Int(e,"gemPerItem",200),
                Int(e,"exchangePerDay",20),e.TryGetProperty("freeDaily",out var fd)?loots(fd,"freeDaily"):[],boxes,prizes);
            Require(uiType=="EquipmentLottery",id,"uiType must be EquipmentLottery");
            Require(boxes.Length>0 && boxes.All(b=>b.Weight>0) && prizes.Length>0 && prizes.All(p=>p.Times>0 && p.Loot.Type==2) && prizes.Any(p=>!p.Special),id,"boxes, prizes (items, times>0, one normal)");
            Require(d.MaxLayer is >=1 and <=100 && d.SpecialEvery>=1 && d.GemPerItem>0 && d.ExchangePerDay>=0,id,"layer/exchange values");
            return d;
        }
    }

    // ---- state ------------------------------------------------------------------------------------
    // {layer, boxes:[{id,loot,pos,cfg}], prize, left:{prizeId:left}, finished, exDay, ex}
    // Box loots of a layer come from a seeded generator (event, cycle, character, layer): the layer a client sees in 1203
    // before its first request is exactly the one stored later.
    private static JsonObject LotteryLayer(LotteryDef d,JsonObject s,int layer,string seed)
    {
        var rng=Seeded(seed+"|"+layer.ToString(System.Globalization.CultureInfo.InvariantCulture));
        var boxes=new JsonArray();var total=d.Boxes.Sum(v=>v.Weight);
        for(var n=0;n<Bricks-1;n++)
        {
            var roll=rng.Next(total);var k=0;while(roll>=d.Boxes[k].Weight){roll-=d.Boxes[k].Weight;k++;}
            var b=d.Boxes[k];
            boxes.Add(new JsonObject{["id"]=n+1,["loot"]=LootNode(b.Loot),["pos"]=-1,["cfg"]=b.Cfg});
        }
        boxes.Add(new JsonObject{["id"]=TreasureId,["pos"]=-1,["cfg"]=0});
        s["layer"]=layer;s["boxes"]=boxes;s["prize"]=-1;s["finished"]=false;
        if(s["left"] is not JsonObject)s["left"]=new JsonObject(d.Prizes.Select((p,k)=>KeyValuePair.Create((k+1).ToString(),(JsonNode?)p.Times)));
        return s;
    }
    private static bool LotterySpecial(LotteryDef d,int layer)=>(layer+1)%d.SpecialEvery==0;
    private static Dictionary<string,object?> LayerData(LotteryDef d,JsonObject s,string day)
    {
        var left=s["left"] as JsonObject??[];var prize=I(s,"prize",-1);
        var boxes=A(s,"boxes").Select(n=>
        {
            var b=n!.AsObject();var id=I(b,"id");
            var x=new Dictionary<string,object?>{["ID"]=id,["Pos"]=I(b,"pos",-1),["CfgId"]=I(b,"cfg")};
            if(id!=TreasureId)x["Loot"]=Loot(LootOf(b["loot"]));
            else if(I(b,"pos",-1)>=0 && prize>=1)x["Loot"]=Loot(d.Prizes[prize-1].Loot);
            return (object)x;
        }).ToArray();
        return new()
        {
            ["CurrentLayer"]=I(s,"layer"),["MaxLayer"]=d.MaxLayer,["SpecialLayerParam"]=d.SpecialEvery,["Boxes"]=boxes,
            ["BigPrizeBoxes"]=d.Prizes.Select((p,k)=>(object)new Dictionary<string,object?>{["BigPrizeBoxID"]=k+1,["Loot"]=Loot(p.Loot),
                ["LeftOpenTimes"]=left[(k+1).ToString()] is JsonValue v?(int)v:p.Times,["MaxOpenTimes"]=p.Times,["IsSpecial"]=p.Special}).ToArray(),
            ["CurrentLayerFinished"]=B(s,"finished"),["CurrentBigPrizeBoxID"]=prize,["EventGemCostPerItem"]=d.GemPerItem,
            ["ExchangeTimeLeftCurDay"]=S(s,"exDay")==day?I(s,"ex"):d.ExchangePerDay,
        };
    }
    private static string Seed(LocalEventInstance i,long character)=>i.Def.Id+"|"+i.Cycle.ToString(System.Globalization.CultureInfo.InvariantCulture)+"|"+character.ToString(System.Globalization.CultureInfo.InvariantCulture);
    // A fresh player state shows the (seeded) layer 0 without a stored row.
    private static JsonObject LotteryView(LotteryDef d,JsonObject s,string seed)=>s["boxes"] is JsonArray?s:LotteryLayer(d,Clone(s),0,seed);
    private static LocalGachaState LotteryState(LocalEventStore store,long character,LocalEventInstance i,LotteryDef d,Row row)
    {
        var day=DayKey(store);
        var tasks=d.FreeDaily.Length>0?new[]{new LocalTaskState(1,store.Rewards.Exists(character,i.Def.Source,i.CycleKey+":free:"+day)?-2:-1)}:[];
        return new(tasks,null,new Dictionary<string,object?>{["EquipGachaLayerData"]=LayerData(d,LotteryView(d,row.State,Seed(i,character)),day)});
    }
    private void LotteryEventX(Dictionary<string,object?> x,LotteryDef d)
    {
        // "list" fills the item source window of the hammer "+" button (EventItemSource.ShowSource2 -> ShowSourceLuaData): one SOURCE row
        // (txt1 = short title "Purchase With Gems", txt2 = description line; without txt2 the client prints "nil"),
        // its Go button sends sourceType SkinHandler.SourceHammerShop (126) as EVENT_SOURCE_GOTO, which this page answers with its hammer shop.
        x["CustomData"]=Json(new{DrawItemID=d.DrawItem,CheckValidLv=d.CheckLevel,newBP=Array.Empty<int>(),
            list=new object[]{new{itype="SOURCE",txt1="LC_EVENT_HAMMER_SHOP_TITLE3",txt2="LC_EVENT_EQUIPMENTDRAWING_GACHA_SOURCE3",sourceType=126}}});
        x["Tasks"]=d.FreeDaily.Length>0?new object[]{Task(1,1,"LC_EVENT_HAMMER_SHOP_BUY_DESC1","[]",d.FreeDaily,1)}:Array.Empty<object>();
    }
    // Task 1 = daily free hammer (claimed in the hammer shop via 1204).
    private static LocalEventAction LotteryClaim(LocalEventStore store,long account,long character,LocalEventInstance i,LotteryDef d,int taskId)
    {
        if(taskId!=1 || d.FreeDaily.Length==0)return new(BadParam,"unknown-task",null,[],i);
        return LocalEventStore.Finish(store.Rewards.Grant(account,character,i.Def.Source,i.CycleKey+":free:"+DayKey(store),d.FreeDaily,null,null,new{free=1}),d.FreeDaily,i,i.Def.Id,1);
    }

    // ---- 1330 --------------------------------------------------------------------------------------
    public const int DrawOne=1,DrawAll=2,SetBigPrize=3,QueryLayerData=4,EnterNextLayer=5,ExchangeItem=6;
    private LocalEventReply Lottery(IReadOnlyDictionary<string,object?> f,long account,long character)
    {
        LocalEventReply Fail(int code)=>new(Ack(1330,code),0,[]);
        if(Active<LotteryDef>(Str(f,"EventId")) is not ({ } i,{ } d))return Fail(306);
        var row=Load(store,character,i);var day=DayKey();
        var s=LotteryView(d,Clone(row.State),Seed(i,character));
        var action=(int)Long(f,"Action");
        LocalEventReply Done(LocalEventAction a,Dictionary<string,object?> ack)
        {
            if(a.Code!=Ok)return Fail(Code(a,9044,9045));
            ack["Code"]=Ok;
            return Reply(a,character,i.Def.Id,protocol.Frame("ApiEquipGachaAck",ack));
        }
        switch(action)
        {
            case QueryLayerData:
            {
                // The first query stores layer 0 (the drawn bricks must stay fixed); later queries change nothing.
                if(row.State["boxes"] is not JsonArray)
                {
                    var a=Commit(account,character,i,row,s,[],[],"lottery-init");
                    if(a.Code!=Ok)return Fail(a.Code);
                }
                return new([],0,protocol.Frame("ApiEquipGachaAck",new Dictionary<string,object?>{["Code"]=Ok,["LayerData"]=LayerData(d,s,day)}));
            }
            case SetBigPrize:
            {
                var id=(int)Long(f,"BigPrizeBoxID");
                if(B(s,"finished"))return Fail(9048);
                if(id<1 || id>d.Prizes.Length)return Fail(BadParam);
                var left=s["left"]!.AsObject();
                if((int)left[id.ToString()]!<=0)return Fail(9041);
                if(d.Prizes[id-1].Special && !LotterySpecial(d,I(s,"layer")))return Fail(9042);
                s["prize"]=id;
                return Done(Commit(account,character,i,row,s,[],[],"lottery-prize"),new(){["LayerData"]=LayerData(d,s,day)});
            }
            case DrawOne:
            case DrawAll:
            {
                if(I(s,"prize",-1)<1)return Fail(9040);
                if(B(s,"finished"))return Fail(9048);
                var boxes=A(s,"boxes").Select(n=>n!.AsObject()).ToList();
                var taken=boxes.Select(b=>I(b,"pos",-1)).Where(p=>p>=0).ToHashSet();
                int hammers;
                if(action==DrawOne)
                {
                    var pos=(int)Long(f,"DrawBoxAtPos");
                    if(pos is <0 or >=Bricks || taken.Contains(pos))return Fail(9047);
                    hammers=1;
                }
                else hammers=(int)Math.Min(ItemCount(character,d.DrawItem),Bricks);
                if(hammers<=0 || ItemCount(character,d.DrawItem)<1)return Fail(9045);
                var opened=new List<JsonObject>();var gains=new List<LocalLoot>();var finished=false;
                for(var n=0;n<hammers && !finished;n++)
                {
                    var free=boxes.Where(b=>I(b,"pos",-1)<0).ToList();
                    var box=free[Random(free.Count)];
                    int pos;
                    if(action==DrawOne)pos=(int)Long(f,"DrawBoxAtPos");
                    else{var open=Enumerable.Range(0,Bricks).Where(p=>!taken.Contains(p)).ToList();pos=open[Random(open.Count)];}
                    taken.Add(pos);box["pos"]=pos;opened.Add(box);
                    if(I(box,"id")==TreasureId)
                    {
                        finished=true;var prize=I(s,"prize");
                        var left=s["left"]!.AsObject();left[prize.ToString()]=(int)left[prize.ToString()]!-1;
                        gains.Add(d.Prizes[prize-1].Loot);
                    }
                    else gains.Add(LootOf(box["loot"]));
                }
                s["finished"]=finished;
                var a=Commit(account,character,i,row,s,gains,[new LocalLoot(2,d.DrawItem,opened.Count)],action==DrawOne?"lottery-draw":"lottery-auto");
                var prizeLoot=d.Prizes[I(s,"prize")-1].Loot;
                return Done(a,new()
                {
                    ["LayerFinished"]=finished,["AutoOpenCnt"]=action==DrawAll?(long)opened.Count:0L,
                    ["BoxesOpen"]=opened.Select(b=>(object)new Dictionary<string,object?>{["ID"]=I(b,"id"),["Pos"]=I(b,"pos"),["CfgId"]=I(b,"cfg"),
                        ["Loot"]=Loot(I(b,"id")==TreasureId?prizeLoot:LootOf(b["loot"]))}).ToArray(),
                });
            }
            case EnterNextLayer:
            {
                if(!B(s,"finished"))return Fail(9043);
                if(I(s,"layer")+1>=d.MaxLayer)return Fail(9046);
                LotteryLayer(d,s,I(s,"layer")+1,Seed(i,character));
                return Done(Commit(account,character,i,row,s,[],[],"lottery-next"),new(){["LayerData"]=LayerData(d,s,day)});
            }
            case ExchangeItem:
            {
                var n=(int)Long(f,"ItemExchangeCnt");
                var left=Daily(s,day,"ex",d.ExchangePerDay);
                if(n<1)return Fail(BadParam);
                if(n>left)return Fail(9049);
                s["ex"]=left-n;
                var a=Commit(account,character,i,row,s,[new LocalLoot(2,d.DrawItem,n)],[new LocalLoot(1,5,(long)d.GemPerItem*n)],"lottery-exchange");
                if(a.Code!=Ok)return Fail(Code(a,ResNotEnough,9045));
                return Done(a,new(){["ExchangeTimeLeftCurDay"]=left-n});
            }
            default:return Fail(BadParam);
        }
    }
}
