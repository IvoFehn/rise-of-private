using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Npgsql;

// Own rules local-event-gacha-v1 (docs/local-rules/event-gacha.md): event gacha pages and further event pages of the
// original client 1.1.12.20 served by the local event engine (LocalEventCatalog/Store/Wire). Every page keeps a small
// per-player state row (local_event_gacha_state: JSON + version counter) that changes only inside the same transaction
// as the reward/cost booking of the WP-X granter (ledger key "c<cycle>:g<version>"), so every draw is booked exactly
// once and survives restarts. Page modules: LocalEventGacha.*.cs (one file per page family).
public abstract record LocalGachaDef(string Template,string UiType)
{
    // Leaderboard rules of score pages (FengRao): set as LocalEventDef.RankRules by the catalogue.
    public virtual LocalScoreRule[] RankRules=>[];
    public virtual long RankScoreScale=>1;
}

public sealed record LocalGachaState(LocalTaskState[] Tasks,long? Score,IReadOnlyDictionary<string,object?>? Extra);

public sealed partial class LocalEventGacha(VersionedProtocolAdapter protocol,LocalEventStore store)
{
    public const string Revision="local-event-gacha-v1";
    private const int Ok=LocalEventStore.Ok,BadParam=LocalEventStore.BadParam,Forbidden=LocalEventStore.Forbidden,ResNotEnough=LocalEventStore.ResNotEnough;
    // Server randomness (component checks replace it): uniform integer in [0, n).
    public Func<int,int> Random {get;set;}=RandomNumberGenerator.GetInt32;
    public LocalEventStore Store=>store;

    private delegate LocalGachaDef Parser(string uiType,JsonElement e,Func<JsonElement,string,LocalLoot[]> loots,string id);
    private static readonly Dictionary<string,Parser> Parsers=new(StringComparer.Ordinal)
    {
        ["equip-lottery"]=LotteryDef.Parse,["material-gacha"]=MaterialDef.Parse,["dice"]=DiceDef.Parse,["clock-gacha"]=ClockDef.Parse,
        ["hero-gacha"]=HeroDef.Parse,["equipment-jar"]=JarDef.Parse,["fortune-cat"]=CatDef.Parse,["task-board"]=BoardDef.Parse,
        ["score-chests"]=ScoreDef.Parse,["fireworks"]=FireworkDef.Parse,["bingo"]=BingoDef.Parse,
        ["blind-box"]=BlindDef.Parse,["day-tasks"]=DayDef.Parse,["feed-tree"]=TreeDef.Parse,
        ["monopoly"]=MonopolyDef.Parse,["puzzle"]=PuzzleDef.Parse,["treasure-box"]=TreasureDef.Parse,["civ-days"]=CivDef.Parse,["day-new"]=DayNewDef.Parse,
        ["war-book-gacha"]=WarBookDef.Parse,["talent-conversion"]=TalentDef.Parse,
    };
    public static bool IsTemplate(string name)=>Parsers.ContainsKey(name);
    public static LocalGachaDef Parse(string template,string uiType,JsonElement e,Func<JsonElement,string,LocalLoot[]> loots,string id)=>
        Parsers[template](uiType,e,loots,id);

    // Requests answered by this part of the event wire (1216/1218 of jar and Monopoly pages are routed here by LocalEventWire).
    public static readonly HashSet<int> Apis=[1330,5000,1300,1301,1302,1303,1304,1306,1348,1349,1352,8681,8683,8685,1298,1213,93,9991,1219,1238,1239,7781,5170,1996,1997];
    // The same requests by name (inventory/idle-catalog generators look for "Api...Req" literals).
    public static readonly string[] ApiNames=["ApiEquipGachaReq","ApiEquipMaterialGachaReq","ApiPlayerEventGachaDiceRefreshReq","ApiPlayerEventGachaDiceNextReq",
        "ApiPlayerEventGachaDiceRollReq","ApiPlayerEventGachaDiceLootReq","ApiPlayerEventGachaDiceRedoReq","ApiPlayerEventGachaDiceLeaveReq","ApiClockGachaSetPerRollReq",
        "ApiClockGachaDoRollReq","ApiEventSpecialItemBuyReq","ApiEventHeroGachaDetailReq","ApiEventHeroGachaReq","ApiEventHeroGachaSelectReq","ApiEquipmentJarSelectReq",
        "ApiPlayerEventGachaCatReq","ApiOpenFireworksReq","ApiBlindBoxShuffleReq","ApiPlayerEventAddtionLootUnlockReq","ApiPlayerEventPintuReq","ApiPlayerEventPintuActiveReq",
        "ApiClaimEventTreasureBoxReq","ApiWarBookGachaReq","ApiTransferTalentReq","ApiTransferTalentCalcGemCostReq"];
    // ApiUseItemReq 100 is answered here only for the feed item of an active feed page or a chest of an active TreasureBox page (Feeds, routed by the socket).

    public static void Install(NpgsqlConnection db,NpgsqlTransaction tx)=>LocalRewardGranter.Exec(db,tx,"""
        CREATE TABLE IF NOT EXISTS local_event_gacha_state(
         character_id bigint NOT NULL,event_id text NOT NULL,cycle integer NOT NULL CHECK(cycle>=0),
         version bigint NOT NULL CHECK(version>=0),state jsonb NOT NULL,updated_ms bigint NOT NULL,
         PRIMARY KEY(character_id,event_id,cycle));
        """);

    // ---- per-player state ------------------------------------------------------------------------
    public sealed record Row(long Version,JsonObject State);
    public static Row Load(LocalEventStore store,long character,LocalEventInstance i)
    {
        using var db=store.Open();
        using var c=LocalRewardGranter.Cmd(db,null,"SELECT version,state::text FROM local_event_gacha_state WHERE character_id=$1 AND event_id=$2 AND cycle=$3",character,i.Def.Id,i.Cycle);
        using var r=c.ExecuteReader();
        return r.Read()?new(r.GetInt64(0),JsonNode.Parse(r.GetString(1))!.AsObject()):new(0,new JsonObject());
    }
    // Books gains/costs and the new state in one transaction; refused when the state changed since `from` was read.
    private LocalEventAction Commit(long account,long character,LocalEventInstance i,Row from,JsonObject next,IReadOnlyList<LocalLoot> gains,
        IReadOnlyList<LocalLoot> costs,string action,int taskId=0)
    {
        var version=from.Version+1;var now=store.NowMs;var json=next.ToJsonString();
        var result=store.Rewards.Grant(account,character,i.Def.Source,i.CycleKey+":g"+version.ToString(CultureInfo.InvariantCulture),gains,costs,(db,tx)=>
        {
            var stored=LocalRewardGranter.Scalar(db,tx,"SELECT version FROM local_event_gacha_state WHERE character_id=$1 AND event_id=$2 AND cycle=$3 FOR UPDATE",character,i.Def.Id,i.Cycle) as long? ?? 0;
            if(stored!=from.Version)throw new LocalRewardDenied("state-changed");
            LocalRewardGranter.Exec(db,tx,"""
                INSERT INTO local_event_gacha_state(character_id,event_id,cycle,version,state,updated_ms) VALUES($1,$2,$3,$4,$5::jsonb,$6)
                ON CONFLICT(character_id,event_id,cycle) DO UPDATE SET version=excluded.version,state=excluded.state,updated_ms=excluded.updated_ms
                """,character,i.Def.Id,i.Cycle,version,json,now);
        },new{action,gains=gains.Count,costs=costs.Count});
        if(result.Replayed)return new(Forbidden,"state-changed",result,[],i,i.Def.Id,taskId);
        var a=LocalEventStore.Finish(result,gains.ToArray(),i,i.Def.Id,taskId);
        return a with{Reason=result.Success?action:result.Reason};
    }
    // Visible, active instance of a gacha page by event id.
    private (LocalEventInstance I,T Def)? Active<T>(string eventId) where T:LocalGachaDef
    {
        if(store.Find(eventId) is not ({ } i,null) || i.Def.Gacha is not T def || i.Status(store.NowMs)!=3)return null;
        return (i,def);
    }
    private (LocalEventInstance I,T Def)? First<T>() where T:LocalGachaDef
    {
        var now=store.NowMs;
        foreach(var i in store.Visible())if(i.Def.Gacha is T def && i.Status(now)==3)return (i,def);
        return null;
    }
    private long ItemCount(long character,int item)
    {
        using var db=store.Open();
        if(LocalRewardGranter.Scalar(db,null,"SELECT to_regclass('public.native_item_state') IS NOT NULL") is not true)return 0;
        return LocalRewardGranter.Scalar(db,null,"SELECT item_count FROM native_item_state WHERE character_id=$1 AND item_id=$2",character,item) as long? ?? 0;
    }
    private string DayKey()=>store.Catalog.Reset.DayKey(store.NowMs);
    private static string DayKey(LocalEventStore s)=>s.Catalog.Reset.DayKey(s.NowMs);

    // ---- engine hooks (LocalEventWire.EventX / LocalEventStore.State / Claim) ---------------------------
    public void EventX(Dictionary<string,object?> x,LocalEventInstance i,LocalGachaDef def)
    {
        switch(def)
        {
            case LotteryDef d:LotteryEventX(x,d);break;
            case MaterialDef d:MaterialEventX(x,d);break;
            case DiceDef d:DiceEventX(x,d);break;
            case ClockDef d:ClockEventX(x,d);break;
            case HeroDef d:HeroEventX(x,d);break;
            case JarDef d:JarEventX(x,d);break;
            case CatDef d:CatEventX(x,d);break;
            case BoardDef d:BoardEventX(x,d);break;
            case ScoreDef d:ScoreEventX(x,i,d);break;
            case DisplayDef:x["CustomData"]=System.Text.Encoding.UTF8.GetBytes("{}");break;
            case FireworkDef d:FireEventX(x,d);break;
            case BingoDef d:BingoEventX(x,i,d);break;
            case BlindDef d:BlindEventX(x,d);break;
            case DayDef d:DayEventX(x,i,d);break;
            case TreeDef d:TreeEventX(x,d);break;
            case MonopolyDef d:MonopolyEventX(x,d);break;
            case PuzzleDef d:PuzzleEventX(x,d);break;
            case TreasureDef d:TreasureEventX(x,d);break;
            case CivDef d:CivEventX(x,d);break;
            case DayNewDef d:DayNewEventX(x,d);break;
            case WarBookDef d:WarBookEventX(x,d);break;
            case TalentDef d:TalentEventX(x,d);break;
        }
    }
    public static LocalGachaState State(LocalEventStore store,long character,LocalEventInstance i)
    {
        // Read path of the 5-s event tick: a fault must never end the session's event pushes (empty page state instead).
        try{return StateCore(store,character,i);}
        catch(Exception e) when(e is InvalidOperationException or KeyNotFoundException or NullReferenceException or IndexOutOfRangeException or
            Npgsql.NpgsqlException or JsonException or FormatException or OverflowException or InvalidCastException or InvalidDataException or ArgumentException)
        {
            Console.Error.WriteLine("local-event-gacha: state of "+i.Def.Id+" unavailable after "+e.GetType().Name+": "+e.Message);
            return new([],null,null);
        }
    }
    private static LocalGachaState StateCore(LocalEventStore store,long character,LocalEventInstance i)
    {
        var row=Load(store,character,i);
        return i.Def.Gacha switch
        {
            LotteryDef d=>LotteryState(store,character,i,d,row),
            MaterialDef d=>MaterialState(store,i,d,row),
            DiceDef d=>DiceState(store,i,d,row),
            ClockDef d=>ClockState(store,character,i,d,row),
            HeroDef d=>HeroState(store,i,d,row),
            JarDef d=>JarState(store,i,d,row),
            CatDef d=>CatState(store,d,row),
            BoardDef d=>BoardState(store,character,i,d),
            ScoreDef d=>ScoreState(store,character,i,d),
            FireworkDef d=>FireState(store,d,row),
            BingoDef d=>BingoState(store,character,i,d),
            BlindDef d=>BlindState(store,character,i,d,row),
            DayDef d=>DayState(store,character,i,d),
            TreeDef d=>TreeState(store,character,i,d,row),
            MonopolyDef d=>MonopolyState(store,d,row),
            PuzzleDef d=>PuzzleState(store,character,i,d,row),
            TreasureDef d=>TreasureState(store,character,i,d,row),
            CivDef d=>CivState(store,character,i,d),
            DayNewDef d=>DayNewState(store,character,i,d),
            WarBookDef d=>WarBookState(store,character,i,d),
            TalentDef d=>TalentState(d,row),
            _=>new([],null,null),
        };
    }
    public static LocalEventAction Claim(LocalEventStore store,long account,long character,LocalEventInstance i,int taskId)=>i.Def.Gacha switch
    {
        LotteryDef d=>LotteryClaim(store,account,character,i,d,taskId),
        ClockDef d=>ClockClaim(store,account,character,i,d,taskId),
        BoardDef d=>BoardClaim(store,account,character,i,d,taskId),
        ScoreDef d=>ScoreClaim(store,account,character,i,d,taskId),
        BingoDef d=>BingoClaim(store,account,character,i,d,taskId),
        BlindDef d=>BlindClaim(store,account,character,i,d,taskId),
        DayDef d=>DayClaim(store,account,character,i,d,taskId),
        TreeDef d=>TreeClaim(store,account,character,i,d,taskId),
        PuzzleDef d=>PuzzleClaim(store,account,character,i,d,taskId),
        TreasureDef d=>TreasureClaim(store,account,character,i,d,taskId),
        CivDef d=>CivClaim(store,account,character,i,d,taskId),
        DayNewDef d=>DayNewClaim(store,account,character,i,d,taskId),
        _=>new(BadParam,"no-claimable-tasks",null,[],i),
    };
    // Every gacha request gets an answer: unexpected faults become ApiCommAck{api,4} (1349: typed refusal, the clock page
    // waits for 1350 and would stay locked otherwise) instead of escaping into the socket (which only maps a few exception types).
    public LocalEventReply Handle(VersionedProtocolAdapter.GatewayFrame frame,long account,long character)
    {
        try{return HandleCore(frame,account,character);}
        catch(Exception e) when(e is InvalidOperationException or KeyNotFoundException or NullReferenceException or IndexOutOfRangeException or
            Npgsql.NpgsqlException or JsonException or FormatException or OverflowException or InvalidCastException or InvalidDataException or ArgumentException)
        {
            Console.Error.WriteLine("local-event-gacha: API "+frame.ApiId+" refused after "+e.GetType().Name+": "+e.Message);
            return Faulted(frame.ApiId);
        }
    }
    private LocalEventReply Faulted(int api)=>api==1349
        ?new(protocol.Frame("ApiClockGachaDoRollAck",new Dictionary<string,object?>{["Code"]=BadParam,["RealRoll"]=0,["FakeRoll"]=1}),0,[])
        :new(Ack(api,BadParam),0,[]);
    private LocalEventReply HandleCore(VersionedProtocolAdapter.GatewayFrame frame,long account,long character)
    {
        var f=frame.Fields??new Dictionary<string,object?>();
        switch(frame.ApiId)
        {
            case 1330:return Lottery(f,account,character);
            case 5000:return Material(f,account,character);
            case 1300:case 1301:case 1302:case 1303:case 1304:case 1306:return Dice(frame.ApiId,f,account,character);
            case 1348:return ClockPerRoll(f,account,character);
            case 1349:return ClockRoll(f,account,character);
            case 8681:return HeroDetail(character);
            case 8683:return HeroDraw(f,account,character);
            case 8685:return HeroSelect(f,account,character);
            case 1298:return JarSelect(f,account,character);
            case 1213:return Cat(f,account,character);
            case 93:return FireOpen(f,account,character);
            case 9991:return BlindShuffle(f,character);
            case 100:return TreasurePage((int)Long(f,"Id")) is not null?TreasureOpen(f,account,character):TreeFeed(f,account,character);
            case 1219:return TreeUnlock(f,account,character);
            case 1238:return PuzzlePlay(f,account,character);
            case 1239:return PuzzleActivate(f,account,character);
            case 7781:return TreasureBoxReward(account,character);
            case 5170:return WarBookGacha(f,account,character);
            case 1996:return TalentTransfer(f,account,character);
            case 1997:return TalentCost(f,character);
            case 1352:
            {
                var id=Str(f,"EventId");
                return store.Find(id)?.Instance.Def.Gacha switch
                {
                    ClockDef=>ClockBuy(f,account,character),
                    HeroDef=>HeroBuy(f,account,character),
                    FireworkDef=>FireBuy(f,account,character),
                    _=>new(Ack(1352,BadParam),0,[]),
                };
            }
            default:throw new InvalidDataException("Unhandled gacha API");
        }
    }
    // Turntable requests of jar and Monopoly pages (1216/1218) and box openings of BlindBox pages (1205); null = base engine answers.
    public LocalEventReply? Turntable(VersionedProtocolAdapter.GatewayFrame frame,long account,long character)
    {
        var f=frame.Fields??new Dictionary<string,object?>();
        if(store.Find(Str(f,"EventId")) is not ({ } i,null) || !(i.Def.Gacha is JarDef or MonopolyDef && frame.ApiId is 1216 or 1218 || i.Def.Gacha is BlindDef && frame.ApiId==1205))return null;
        var monopoly=i.Def.Gacha is MonopolyDef;
        try{return frame.ApiId switch{1216=>monopoly?MonopolySpin(f,account,character):JarSpin(f,account,character),1218=>monopoly?MonopolyChestClaim(f,account,character):JarPhase(f,account,character),
            _=>BlindOpen(f,account,character)};}
        catch(Exception e) when(e is InvalidOperationException or KeyNotFoundException or NullReferenceException or IndexOutOfRangeException or
            Npgsql.NpgsqlException or JsonException or FormatException or OverflowException or InvalidCastException or InvalidDataException or ArgumentException)
        {
            Console.Error.WriteLine("local-event-gacha: API "+frame.ApiId+" refused after "+e.GetType().Name+": "+e.Message);
            return Faulted(frame.ApiId);
        }
    }

    // ---- wire helpers --------------------------------------------------------------------------------
    internal static Dictionary<string,object?> Loot(LocalLoot l)=>new(){["Type"]=l.Type,["SubType"]=l.SubType,["Value"]=l.Value};
    internal static object[] Loots(IEnumerable<LocalLoot> l)=>l.Select(v=>(object)Loot(v)).ToArray();
    private static Dictionary<string,object?> Task(int id,long value,string title,string pars,IEnumerable<LocalLoot> loots,int dailyRefresh=0)=>new()
        {["TaskID"]=id,["Value"]=value,["LC_Title"]=title,["LC_Title_Params"]=pars,["Loots"]=Loots(loots),["TaskBtnType"]=3,["GotoType"]="",["DailyRefresh"]=dailyRefresh};
    private static byte[] Json(object o)=>JsonSerializer.SerializeToUtf8Bytes(o);
    private byte[] Ack(int api,int code)=>protocol.Frame("ApiCommAck",new Dictionary<string,object?>{["Api"]=api,["Code"]=code});
    private byte[] Resources(LocalRewardResult? r)=>r is null || r.Resources.Length==0?[]:
        protocol.Frame("ApiResourceNtf",new Dictionary<string,object?>{["Res"]=r.Resources.OrderBy(v=>v.Type)
            .Select(v=>(object)new Dictionary<string,object?>{["Type"]=v.Type,["Value"]=v.After}).ToArray()});
    private byte[] PlayerNtf(long character,string eventId)
    {
        var states=store.States(character,[eventId]);
        return states.Length==0?[]:protocol.Frame("ApiPlayerEventNtf",new Dictionary<string,object?>{["Events"]=states.Select(s=>(object)PlayerOf(s)).ToArray()});
    }
    private static Dictionary<string,object?> PlayerOf(LocalPlayerEventState s)
    {
        var p=new Dictionary<string,object?>{["EventId"]=s.EventId,["TaskLootStatus"]=0,
            ["Tasks"]=s.Tasks.Select(t=>(object)new Dictionary<string,object?>{["TaskId"]=t.TaskId,["TaskStatus"]=t.Status}).ToArray(),
            ["Exchanges"]=s.Exchanges.Select(e=>(object)new Dictionary<string,object?>{["ExchangeId"]=e.Id,["Cnt"]=e.Count}).ToArray(),
            ["ResignTimes"]=s.ResignTimes,["TargetServerId"]=LocalEventWire.OriServerId};
        if(s.Score is long score){p["TaskScore"]=score;p["RankScore"]=score;}
        if(s.Extra is { } extra)foreach(var (k,v) in extra)p[k]=v;
        return p;
    }
    // Standard reply of a successful action: resources (Head), item delivery, then 1206 and the page's answer (Tail).
    private LocalEventReply Reply(LocalEventAction a,long character,string eventId,params byte[][] tail)
    {
        var t=new MemoryStream();
        t.Write(PlayerNtf(character,eventId));
        foreach(var b in tail)t.Write(b);
        return new(Resources(a.Reward),a.Reward?.ItemEventId??0,t.ToArray());
    }
    private static int Code(LocalEventAction a,int resCode,int itemCode)=>a.Reason switch
    {
        "gems-not-enough" or "resources-not-enough"=>resCode,"items-not-enough"=>itemCode,_=>a.Code
    };
    private static string Str(IReadOnlyDictionary<string,object?> f,string n)=>f.GetValueOrDefault(n) as string??"";
    private static long Long(IReadOnlyDictionary<string,object?> f,string n)=>f.GetValueOrDefault(n) is { } v and not string and not IEnumerable<object?>?Convert.ToInt64(v,CultureInfo.InvariantCulture):0;
    private static bool Bool(IReadOnlyDictionary<string,object?> f,string n)=>f.GetValueOrDefault(n) is true;
    // Weighted pick over non-negative weights (at least one positive).
    private int Pick(IReadOnlyList<long> weights)
    {
        var total=weights.Sum();
        if(total<=0)throw new InvalidDataException("No positive weight");
        var roll=(long)Random((int)Math.Min(total,int.MaxValue));
        for(var n=0;n<weights.Count;n++){if(roll<weights[n])return n;roll-=weights[n];}
        return weights.Count-1;
    }

    // Deterministic generator for page content that the client may see before the first request (stable across processes).
    private static System.Random Seeded(string seed)=>new(BitConverter.ToInt32(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(seed)),0));

    // ---- JSON state helpers --------------------------------------------------------------------------
    // Values set in memory keep their CLR type (JsonValue<int>), values read from the database are JSON elements: accept both.
    private static long? Num(JsonNode? n)=>n is JsonValue v?(v.TryGetValue<long>(out var l)?l:v.TryGetValue<int>(out var i)?i:null):null;
    private static int I(JsonObject o,string k,int d=0)=>Num(o[k]) is long x?checked((int)x):d;
    private static long L(JsonObject o,string k,long d=0)=>Num(o[k]) ?? d;
    private static bool B(JsonObject o,string k)=>o[k] is JsonValue v && v.TryGetValue<bool>(out var x) && x;
    private static string S(JsonObject o,string k)=>o[k] is JsonValue v && v.TryGetValue<string>(out var x)?x:"";
    private static JsonArray A(JsonObject o,string k)=>o[k] as JsonArray??[];
    private static JsonArray LootNode(LocalLoot l)=>[l.Type,l.SubType,l.Value];
    private static LocalLoot LootOf(JsonNode? n){var a=n!.AsArray();return new((int)a[0]!,(int)a[1]!,(long)a[2]!);}
    private static JsonObject Clone(JsonObject o)=>JsonNode.Parse(o.ToJsonString())!.AsObject();

    // ---- shared config parsing -----------------------------------------------------------------------
    private static int Int(JsonElement e,string n,int d)=>e.TryGetProperty(n,out var v)?v.GetInt32():d;
    private static long Lng(JsonElement e,string n,long d)=>e.TryGetProperty(n,out var v)?v.GetInt64():d;
    private static string Text(JsonElement e,string n,string d)=>e.TryGetProperty(n,out var v)?v.GetString()??d:d;
    // One loot [type,subType,value] through the catalogue's loot parser (admission, {reward:ID} not allowed here).
    private static LocalLoot One(Func<JsonElement,string,LocalLoot[]> loots,JsonElement v,string where)
    {
        using var doc=JsonDocument.Parse("["+v.GetRawText()+"]");
        var l=loots(doc.RootElement,where);
        return l.Length==1?l[0]:throw new InvalidDataException("Exactly one loot required: "+where);
    }
    private static void Require(bool ok,string id,string why){if(!ok)throw new InvalidDataException("Invalid gacha page "+id+": "+why);}
    // Daily counter in a state row: reset when the stored reset day differs from today.
    private static int Daily(JsonObject s,string day,string key,int fresh)
    {
        if(S(s,key+"Day")!=day){s[key+"Day"]=day;s[key]=fresh;}
        return I(s,key);
    }
}
