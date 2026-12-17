using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

// local-event-gacha-v1, feed pages ("feed-tree"): PurchasePlantTree, Christmas, Turkey, Valentine (ValentinesDay), RedPacket (Red_Packet),
// GreekPlantTree2Columns (CommanderBP_Greek), RangedHeroPlantTree2Columns (CommanderBP). Client contract (research E5/E6): feeding is
// ItemHandler.UseItemReq = ApiUseItemReq 100 {Id = feed item (Exchanges[1].Need[1].SubType), Cnt}; the socket routes it here only while
// an active feed page owns that item (LocalEventWire.FeedsItem). Levels = Tasks 1..N with cumulative Value against PlayerEvent.TaskScore,
// claimed with 1204 (client shows Loots + AddtionLoots/Addtion2Loots of unlocked columns); bonus column unlock 1219 (gems,
// CustomData.AddLootUnlock), premium column (IAP in the original) unlocked for free; at the maximum level the base exchange 1205
// converts further feed items. Answers to 100: item delivery, 1206, ApiCommAck{100,1}.
public sealed partial class LocalEventGacha
{
    public sealed record TreeLevel(int TaskId,long Value,LocalLoot[] Loots,LocalLoot[] Bonus,LocalLoot[] Premium);
    public sealed record TreeDef(string UiType,int FeedItem,int Points,TreeLevel[] Levels,long BonusGems,bool BonusFree,bool PremiumFree):LocalGachaDef("feed-tree",UiType)
    {
        public static readonly string[] UiTypes=["PurchasePlantTree","Christmas","Turkey","ValentinesDay","Red_Packet","CommanderBP_Greek","CommanderBP"];
        public static LocalGachaDef Parse(string uiType,JsonElement e,Func<JsonElement,string,LocalLoot[]> loots,string id)
        {
            LocalLoot[] L(JsonElement v,string n)=>v.TryGetProperty(n,out var x)?loots(x,n):[];
            var levels=e.GetProperty("levels").EnumerateArray().Select((v,k)=>new TreeLevel(k+1,v.GetProperty("value").GetInt64(),L(v,"loots"),L(v,"bonus"),L(v,"premium"))).ToArray();
            var d=new TreeDef(uiType,e.GetProperty("feedItem").GetInt32(),Int(e,"points",10),levels,Lng(e,"bonusGems",500),
                uiType is "Christmas" or "ValentinesDay",uiType is "CommanderBP_Greek" or "CommanderBP");
            Require(UiTypes.Contains(uiType),id,"uiType "+string.Join("/",UiTypes));
            One(loots,JsonDocument.Parse("[2,"+d.FeedItem.ToString(CultureInfo.InvariantCulture)+",1]").RootElement,"feed item");
            Require(levels.Length>=1 && levels.All(l=>l.Value>0 && l.Loots.Length>0) && levels.Select(l=>l.Value).SequenceEqual(levels.Select(l=>l.Value).Order()) &&
                levels.Select(l=>l.Value).Distinct().Count()==levels.Length,id,"ascending levels with loots");
            Require(uiType!="Turkey" || levels.Length==20 && levels.All(l=>l.Loots.Length>=3 && l.Loots.Take(3).All(x=>x.Type==2)),id,"Turkey: 20 levels with three item loots");
            Require(uiType!="Red_Packet" || levels.All(l=>l.Loots.Length>=3),id,"RedPacket: three loots per level");
            Require(d.Points>0 && d.BonusGems>0,id,"points/price");
            return d;
        }
    }
    // state: {score, bonus (bool)}
    private static bool TreeBonus(TreeDef d,JsonObject s)=>d.BonusFree || B(s,"bonus");
    private static LocalLoot[] TreeLoots(TreeDef d,TreeLevel l,JsonObject s)=>
        l.Loots.Concat(TreeBonus(d,s)?l.Bonus:[]).Concat(d.PremiumFree?l.Premium:[]).ToArray();
    private static LocalGachaState TreeState(LocalEventStore store,long character,LocalEventInstance i,TreeDef d,Row row)
    {
        var s=row.State;var score=L(s,"score");
        var claimed=store.Rewards.Rows(character,i.Def.Source,i.CycleKey+":t").Select(r=>r.Key).ToHashSet(StringComparer.Ordinal);
        var tasks=d.Levels.Select(l=>new LocalTaskState(l.TaskId,claimed.Contains(i.CycleKey+":t"+l.TaskId)?-2:score>=l.Value?-1:score)).ToArray();
        return new(tasks,score,new Dictionary<string,object?>{["CritialTimes"]=1,["AddtionLootUnlock"]=TreeBonus(d,s),["Addtion2LootUnlock"]=d.PremiumFree});
    }
    private void TreeEventX(Dictionary<string,object?> x,TreeDef d)
    {
        x["Tasks"]=d.Levels.Select(l=>{var t=Task(l.TaskId,l.Value,"","",l.Loots);t["AddtionLoots"]=Loots(l.Bonus);t["Addtion2Loots"]=Loots(l.Premium);return (object)t;}).ToArray();
        x["CustomData"]=d.UiType=="PurchasePlantTree"||d.UiType=="ValentinesDay"
            ?Json(new{AddLootUnlock=new{type=5,value=d.BonusGems},CoreRewards=new[]{d.Levels[^1].TaskId}})
            :System.Text.Encoding.UTF8.GetBytes("{}");
    }
    private static LocalEventAction TreeClaim(LocalEventStore store,long account,long character,LocalEventInstance i,TreeDef d,int taskId)
    {
        if(d.Levels.FirstOrDefault(l=>l.TaskId==taskId) is not { } level)return new(BadParam,"unknown-task",null,[],i);
        var s=Load(store,character,i).State;
        if(L(s,"score")<level.Value)return new(Forbidden,"level-not-reached",null,[],i);
        var loots=TreeLoots(d,level,s);
        return LocalEventStore.Finish(store.Rewards.Grant(account,character,i.Def.Source,i.CycleKey+":t"+taskId.ToString(CultureInfo.InvariantCulture),loots,null,null,new{taskId}),loots,i,i.Def.Id,taskId);
    }
    private (LocalEventInstance I,TreeDef D)? FeedPage(int item)
    {
        var now=store.NowMs;
        foreach(var v in store.Visible())if(v.Def.Gacha is TreeDef d && d.FeedItem==item && v.Status(now)==3)return (v,d);
        return null;
    }
    // Only ApiUseItemReq of an active feed page's item is taken from the item-use feature.
    // local-event-gacha-v1: also the chests of an active TreasureBox page (LocalEventGacha.Puzzle.cs).
    public bool Feeds(VersionedProtocolAdapter.GatewayFrame frame)=>frame.ApiId==100 && frame.Fields is { } f &&
        (FeedPage((int)Long(f,"Id")) is not null || TreasurePage((int)Long(f,"Id")) is not null);
    private LocalEventReply TreeFeed(IReadOnlyDictionary<string,object?> f,long account,long character)
    {
        if(FeedPage((int)Long(f,"Id")) is not ({ } i,{ } d))return new(Ack(100,8),0,[]);
        var cnt=Long(f,"Cnt");
        if(cnt is <1 or >9999)return new(Ack(100,BadParam),0,[]);
        if(ItemCount(character,d.FeedItem)<cnt)return new(Ack(100,121),0,[]);
        var row=Load(store,character,i);var s=Clone(row.State);
        s["score"]=checked(L(s,"score")+cnt*d.Points);
        var a=Commit(account,character,i,row,s,[],[new LocalLoot(2,d.FeedItem,cnt)],"feed");
        if(a.Code!=Ok)return new(Ack(100,Code(a,ResNotEnough,121)),0,[]);
        return Reply(a,character,i.Def.Id,Ack(100,Ok));
    }
    // 1219: bonus column for gems (CustomData.AddLootUnlock); already claimed levels pay their bonus loots now.
    private LocalEventReply TreeUnlock(IReadOnlyDictionary<string,object?> f,long account,long character)
    {
        if(Active<TreeDef>(Str(f,"EventId")) is not ({ } i,{ } d))return new(Ack(1219,306),0,[]);
        var row=Load(store,character,i);var s=Clone(row.State);
        if(TreeBonus(d,s))return new(Ack(1219,Ok),0,[]);
        s["bonus"]=true;
        var claimed=store.Rewards.Rows(character,i.Def.Source,i.CycleKey+":t").Select(r=>r.Key).ToHashSet(StringComparer.Ordinal);
        var retro=d.Levels.Where(l=>claimed.Contains(i.CycleKey+":t"+l.TaskId)).SelectMany(l=>l.Bonus).ToArray();
        var a=Commit(account,character,i,row,s,retro,[new LocalLoot(1,5,d.BonusGems)],"tree-bonus-unlock");
        return a.Code==Ok?Reply(a,character,i.Def.Id,Ack(1219,Ok)):new(Ack(1219,Code(a,ResNotEnough,ResNotEnough)),0,[]);
    }
}
