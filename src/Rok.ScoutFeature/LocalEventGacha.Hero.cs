using System.Text.Json;
using System.Text.Json.Nodes;

// local-event-gacha-v1, page HeroGacha (UIType HeroGacha; ApiEventHeroGachaDetailReq 8681 -> typed 8682 {CanSelect, HeroIds,
// SelectedHeroId}; ApiEventHeroGachaSelectReq 8685 -> CommAck OK; ApiEventHeroGachaReq 8683 {IsMany} -> typed 8684 {Code, Loots};
// buy 1352 -> CommAck). Client contract (UIObjectAllUIEventMainPage_HeroGacha): draw item fixed 4478 (1x / 10x), Turntable
// Cycle 1 entries with Loots[1] Type 2, SubType -1 = sculptures of the selected commander (Value < 10 shown in the strip),
// every hero needs a hero_Piece row, PlayerEvent.Turntable must exist, Const.Info required, buy rows from CustomData
// FreeBuy/Buy with RecordTaskId tasks (DailyRefresh 1). Own rule: results are items (commander sculptures), pity every N.
public sealed partial class LocalEventGacha
{
    public sealed record HeroPoolEntry(LocalLoot? Loot,int SelectedPieces,int Weight);
    public sealed record HeroDef(string UiType,int CostItem,int[] Heroes,IReadOnlyDictionary<int,int> Pieces,HeroPoolEntry[] Pool,int Pity,int PityPieces,
        int FreeBuyMax,int BuyMax,int BuyPriceGem):LocalGachaDef("hero-gacha",UiType)
    {
        public static LocalGachaDef Parse(string uiType,JsonElement e,Func<JsonElement,string,LocalLoot[]> loots,string id)
        {
            var heroes=e.GetProperty("heroes").EnumerateArray().Select(v=>v.GetProperty("hero").GetInt32()).ToArray();
            var pieces=e.GetProperty("heroes").EnumerateArray().ToDictionary(v=>v.GetProperty("hero").GetInt32(),v=>v.GetProperty("piece").GetInt32());
            var pool=e.GetProperty("pool").EnumerateArray().Select(v=>v.TryGetProperty("selectedPieces",out var sp)?new HeroPoolEntry(null,sp.GetInt32(),v.GetProperty("weight").GetInt32()):
                new HeroPoolEntry(One(loots,v.GetProperty("loot"),"pool"),0,v.GetProperty("weight").GetInt32())).ToArray();
            var d=new HeroDef(uiType,Int(e,"costItem",4478),heroes,pieces,pool,Int(e,"pity",10),Int(e,"pityPieces",5),Int(e,"freeBuyPerDay",1),Int(e,"buyPerDay",10),Int(e,"buyPriceGem",100));
            Require(uiType=="HeroGacha",id,"uiType must be HeroGacha");
            Require(heroes.Length>0 && heroes.Distinct().Count()==heroes.Length,id,"heroes");
            // Sculptures are granted as items: every piece must be an admitted item (checked through the loot parser).
            foreach(var p in pieces.Values)loots(JsonDocument.Parse("[["+"2,"+p+",1]]").RootElement,"hero piece");
            Require(pool.Length>0 && pool.All(p=>p.Weight>0 && (p.Loot is null?p.SelectedPieces is >0 and <10:p.Loot.Type==2)) && pool.Any(p=>p.Loot is null),id,"pool of items and selected sculptures (1..9)");
            Require(d.Pity>=1 && d.PityPieces>0 && d.BuyPriceGem>0,id,"pity/buy values");
            return d;
        }
    }
    private static LocalLoot HeroLoot(HeroDef d,HeroPoolEntry e,int hero)=>e.Loot??new LocalLoot(2,d.Pieces[hero],e.SelectedPieces);

    // ---- state: {hero, draws, freeDay, free, buyDay, buy} ------------------------------------------------------------
    private static LocalGachaState HeroState(LocalEventStore store,LocalEventInstance i,HeroDef d,Row row)
    {
        var s=Clone(row.State);var day=DayKey(store);
        var tasks=new[]{new LocalTaskState(1,Daily(s,day,"free",0)),new LocalTaskState(2,Daily(s,day,"buy",0))};
        return new(tasks,null,new Dictionary<string,object?>{["Turntable"]=new Dictionary<string,object?>{["CurrentTime"]=0,["CurrentFree"]=0,["CurrentHalf"]=0,
            ["PhaseLootCnt"]="",["AllTime"]=I(s,"draws")}});
    }
    private void HeroEventX(Dictionary<string,object?> x,HeroDef d)
    {
        x["CustomData"]=Json(new{FreeBuy=new{RecordTaskId=1,MaxBuy=d.FreeBuyMax},Buy=new{RecordTaskId=2,MaxBuy=d.BuyMax,PriceGem=d.BuyPriceGem}});
        x["Tasks"]=new object[]{Task(1,d.FreeBuyMax,"LC_EVENT_HAMMER_SHOP_BUY_DESC1","[]",[new LocalLoot(2,d.CostItem,1)],1),
            Task(2,d.BuyMax,"LC_EVENT_HAMMER_SHOP_BUY_DESC1","[]",[new LocalLoot(2,d.CostItem,1)],1)};
        x["Turntable"]=d.Pool.Select(p=>(object)new Dictionary<string,object?>{["Cycle"]=1,["GemCost"]=0L,["Times5Cost"]=0L,["TotalTime"]=0,["Odd"]=p.Weight,
            ["Loots"]=new object[]{p.Loot is { } l?Loot(l):new Dictionary<string,object?>{["Type"]=2,["SubType"]=-1,["Value"]=(long)p.SelectedPieces}}}).ToArray();
    }

    private LocalEventReply HeroDetail(long character)
    {
        if(First<HeroDef>() is not ({ } i,{ } d))
            return new(protocol.Frame("ApiEventHeroGachaDetailAck",new Dictionary<string,object?>{["CanSelect"]=false,["HeroIds"]=Array.Empty<object>(),["SelectedHeroId"]=0}),0,[]);
        var hero=I(Load(store,character,i).State,"hero");
        return new(protocol.Frame("ApiEventHeroGachaDetailAck",new Dictionary<string,object?>{["CanSelect"]=true,["HeroIds"]=d.Heroes.Select(h=>(object)h).ToArray(),
            ["SelectedHeroId"]=d.Heroes.Contains(hero)?hero:0}),0,[]);
    }
    private LocalEventReply HeroSelect(IReadOnlyDictionary<string,object?> f,long account,long character)
    {
        if(First<HeroDef>() is not ({ } i,{ } d))return new(Ack(8685,306),0,[]);
        var hero=(int)Long(f,"HeroId");
        if(!d.Heroes.Contains(hero))return new(Ack(8685,BadParam),0,[]);
        var row=Load(store,character,i);var s=Clone(row.State);s["hero"]=hero;
        var a=Commit(account,character,i,row,s,[],[],"hero-select");
        return a.Code==Ok?Reply(a,character,i.Def.Id,Ack(8685,Ok)):new(Ack(8685,a.Code),0,[]);
    }
    private LocalEventReply HeroDraw(IReadOnlyDictionary<string,object?> f,long account,long character)
    {
        if(First<HeroDef>() is not ({ } i,{ } d))return new(Ack(8683,306),0,[]);
        var row=Load(store,character,i);var s=Clone(row.State);var hero=I(s,"hero");
        if(!d.Heroes.Contains(hero))return new(Ack(8683,Forbidden),0,[]);
        var count=Bool(f,"IsMany")?10:1;
        if(ItemCount(character,d.CostItem)<count)return new(Ack(8683,ResNotEnough),0,[]);
        var gains=new List<LocalLoot>();var draws=I(s,"draws");var since=I(s,"pity");
        for(var n=0;n<count;n++)
        {
            draws++;since++;
            // Own rule (pity): every Pity-th draw without the selected commander's sculptures yields PityPieces of them.
            var e=since>=d.Pity?null:d.Pool[Pick(d.Pool.Select(p=>(long)p.Weight).ToArray())];
            var loot=e is null?new LocalLoot(2,d.Pieces[hero],d.PityPieces):HeroLoot(d,e,hero);
            if(e is null || e.Loot is null)since=0;
            gains.Add(loot);
        }
        s["draws"]=draws;s["pity"]=since;
        var a=Commit(account,character,i,row,s,gains,[new LocalLoot(2,d.CostItem,count)],"hero-draw");
        if(a.Code!=Ok)return new(Ack(8683,Code(a,ResNotEnough,ResNotEnough)),0,[]);
        return Reply(a,character,i.Def.Id,protocol.Frame("ApiEventHeroGachaAck",new Dictionary<string,object?>{["Code"]=Ok,["Loots"]=Loots(gains)}));
    }
    private LocalEventReply HeroBuy(IReadOnlyDictionary<string,object?> f,long account,long character)
    {
        if(Active<HeroDef>(Str(f,"EventId")) is not ({ } i,{ } d))return new(Ack(1352,306),0,[]);
        var row=Load(store,character,i);var s=Clone(row.State);var day=DayKey();
        var free=Bool(f,"FreeBuy");var n=free?1:(int)Long(f,"BuyCount");
        var key=free?"free":"buy";var done=Daily(s,day,key,0);var max=free?d.FreeBuyMax:d.BuyMax;
        if(n<1 || done+n>max)return new(Ack(1352,Forbidden),0,[]);
        s[key]=done+n;
        var a=Commit(account,character,i,row,s,[new LocalLoot(2,d.CostItem,n)],free?[]:[new LocalLoot(1,5,(long)d.BuyPriceGem*n)],free?"hero-free-item":"hero-buy");
        return a.Code==Ok?Reply(a,character,i.Def.Id,Ack(1352,Ok)):new(Ack(1352,Code(a,ResNotEnough,ResNotEnough)),0,[]);
    }
}
