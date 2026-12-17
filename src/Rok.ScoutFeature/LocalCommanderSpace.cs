using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Npgsql;
using Rok.Persistence;

// Own rule local-commander-space-v1 (docs/local-rules/commanders.md, "Kommandantenraum"). Profile → Commanders
// (UIObjectPlayerInfoCommanderPage, HeroHandler P266-268, 1.1.12.20, read only):
//  - 9402 ApiUserSpaceQueryAppointmentReq{GsId, PlayerId} -> ApiUserSpaceQueryAppointmentAck{Name, Avatar, AllianceName, AuthLevel,
//    HeroCount, Slots[{Slot, SlotState (>0 = open), Hero{HeroId, Level, Stars, Awake, TalentInfo(TalentPage), Skills, Skins}}]};
//    the page indexes slotMap[1..7] (commanderSpace_data Type 1..7) and shows UnlockPower / LC_N / Buff per slot.
//  - 9400 ApiUserSpaceAppointmentHeroReq{Slot, HeroId} -> any reply, then EVENT_COMMANDER_SPACE_DATA_GET (the page re-queries 9402).
//  - 9401 ApiUserSpaceAppointmentAuthReq{AuthLevel} -> CommAck OK (notice LC_COMMON_COMMANDER_ACCESS_SWITCH).
//  - buffcount_BuffSource 18 "hero_space" (统帅任命BUFF): the slot bonuses as ApiBuffNtf group "hero_space".
// Own rules: a slot is open when the character's power reaches commanderSpace_data.UnlockPower; an owned commander can be
// appointed to an open slot (HeroId 0 clears it; a commander appointed elsewhere moves); each appointed slot grants its Buff
// ("type:value;...", fractions) as LocalBuffs source "hero_space" while the slot is open. AuthLevel is stored; other players see
// the appointed commanders only with AuthLevel 0, the own page always.
public sealed record LocalCommanderSpaceSettings(bool Enabled,string Revision)
{
    public static LocalCommanderSpaceSettings? Current {get;}=Load(Environment.GetEnvironmentVariable("ROK_LOCAL_GAME_RULES"));
    public static LocalCommanderSpaceSettings? Load(string? path)
    {
        if(string.IsNullOrWhiteSpace(path))return null;
        using var doc=JsonDocument.Parse(File.ReadAllBytes(path));
        return Parse(doc.RootElement);
    }
    public static LocalCommanderSpaceSettings? Parse(JsonElement root)
    {
        if(!root.TryGetProperty("commanderSpace",out var e))return null;
        if(e.ValueKind!=JsonValueKind.Object || e.EnumerateObject().Any(p=>p.Name is not ("enabled" or "revision" or "documentation")))
            throw new InvalidDataException("Exact commanderSpace settings required");
        if(e.GetProperty("revision").GetString()!=LocalCommanderSpace.Revision)throw new InvalidDataException("commanderSpace revision must be "+LocalCommanderSpace.Revision);
        return e.GetProperty("enabled").GetBoolean()?new(true,LocalCommanderSpace.Revision):null;
    }
}

public sealed class LocalCommanderSpace
{
    public const string Revision="local-commander-space-v1";
    public const string Source="hero_space";
    public const int Ok=1,BadParam=4,Forbidden=8,HeroNotOwned=155;
    public static LocalCommanderSpace? Current {get;set;}
    public static readonly string[] Apis=["ApiUserSpaceAppointmentHeroReq","ApiUserSpaceAppointmentAuthReq","ApiUserSpaceQueryAppointmentReq"];
    public static bool Handles(string? api)=>Current is not null && api is not null && Apis.Contains(api);
    public sealed record Slot(int Id,long UnlockPower,(int Type,double Value,int Op)[] Buffs);
    public IReadOnlyDictionary<int,Slot> Slots {get;}
    public string Connection {get;}
    public Func<long,long,long>? Power {get;set;}
    public const string SchemaSql="""
        CREATE TABLE IF NOT EXISTS local_commander_space(
          character_id bigint NOT NULL REFERENCES characters(id),slot integer NOT NULL CHECK(slot>=1),hero_id integer NOT NULL CHECK(hero_id>0),
          revision text NOT NULL,updated_ms bigint NOT NULL,PRIMARY KEY(character_id,slot),UNIQUE(character_id,hero_id));
        CREATE TABLE IF NOT EXISTS local_commander_space_auth(
          character_id bigint PRIMARY KEY REFERENCES characters(id),auth_level integer NOT NULL CHECK(auth_level>=0),updated_ms bigint NOT NULL);
        """;

    public LocalCommanderSpace(string connection,Func<string,Dictionary<string,JsonElement>[]> table)
    {
        Connection=connection;
        static int I(Dictionary<string,JsonElement> r,string k)=>r.TryGetValue(k,out var v) && v.ValueKind==JsonValueKind.Number?(int)v.GetDouble():0;
        static long L(Dictionary<string,JsonElement> r,string k)=>r.TryGetValue(k,out var v) && v.ValueKind==JsonValueKind.Number?(long)v.GetDouble():0;
        static string S(Dictionary<string,JsonElement> r,string k)=>r.TryGetValue(k,out var v) && v.ValueKind==JsonValueKind.String?v.GetString()??"":"";
        var ops=table("buffcount_BuffCount").Where(r=>I(r,"BuffId")>0).GroupBy(r=>I(r,"BuffId")).ToDictionary(g=>g.Key,g=>I(g.First(),"Op"));
        var slots=new Dictionary<int,Slot>();
        foreach(var r in table("commanderSpace_data"))
        {
            var buffs=S(r,"Buff").Split(';',StringSplitOptions.RemoveEmptyEntries).Select(p=>p.Split(':'))
                .Select(p=>(Type:int.Parse(p[0],CultureInfo.InvariantCulture),Value:double.Parse(p[1],CultureInfo.InvariantCulture)))
                .Where(b=>ops.ContainsKey(b.Type)).Select(b=>(b.Type,b.Value,ops[b.Type])).ToArray();
            slots.Add(I(r,"Type"),new(I(r,"Type"),L(r,"UnlockPower"),buffs));
        }
        if(slots.Count!=7 || !Enumerable.Range(1,7).All(slots.ContainsKey) || slots.Values.Any(s=>s.UnlockPower<=0))
            throw new InvalidDataException("Original commanderSpace_data slots 1..7 required");
        Slots=slots;
        using var db=Open();
        using(var c=new NpgsqlCommand(SchemaSql,db))c.ExecuteNonQuery();
    }
    private NpgsqlConnection Open(){var db=new NpgsqlConnection(Connection);db.Open();return db;}
    private static object? Scalar(NpgsqlConnection db,NpgsqlTransaction? tx,string sql,params object[] args)
    {
        using var c=new NpgsqlCommand(sql,db,tx);foreach(var a in args)c.Parameters.AddWithValue(a);
        var v=c.ExecuteScalar();return v is DBNull?null:v;
    }
    private static int Exec(NpgsqlConnection db,NpgsqlTransaction? tx,string sql,params object[] args)
    {
        using var c=new NpgsqlCommand(sql,db,tx);foreach(var a in args)c.Parameters.AddWithValue(a);
        return c.ExecuteNonQuery();
    }
    private long PowerOf(NpgsqlConnection db,long character)
    {
        if(Power is null || Scalar(db,null,"SELECT account_id FROM characters WHERE id=$1",character) is not long account)return 0;
        try{return Power(account,character);}
        catch(Exception e) when(e is InvalidDataException or InvalidOperationException or KeyNotFoundException or UnauthorizedAccessException or ArgumentException){return 0;}
    }
    public bool Open(long power,int slot)=>Slots.TryGetValue(slot,out var s) && power>=s.UnlockPower;
    // Owned commanders (retained native_hero_state overridden by local_commander_heroes), original HeroInfo documents.
    public static Dictionary<int,JsonObject> Heroes(NpgsqlConnection db,NpgsqlTransaction? tx,long character)
    {
        var heroes=new Dictionary<int,JsonObject>();
        if(Scalar(db,tx,"SELECT to_regclass('public.native_hero_state') IS NOT NULL") is true)
            using(var c=new NpgsqlCommand("SELECT hero_id,message::text FROM native_hero_state WHERE character_id=$1",db,tx))
            {
                c.Parameters.AddWithValue(character);
                using var r=c.ExecuteReader();while(r.Read())heroes[r.GetInt32(0)]=JsonNode.Parse(r.GetString(1))!.AsObject();
            }
        if(Scalar(db,tx,"SELECT to_regclass('public.local_commander_heroes') IS NOT NULL") is true)
            using(var c=new NpgsqlCommand("SELECT hero_id,message::text FROM local_commander_heroes WHERE character_id=$1",db,tx))
            {
                c.Parameters.AddWithValue(character);
                using var r=c.ExecuteReader();while(r.Read())heroes[r.GetInt32(0)]=JsonNode.Parse(r.GetString(1))!.AsObject();
            }
        return heroes;
    }
    public IReadOnlyDictionary<int,int> Appointed(NpgsqlConnection db,NpgsqlTransaction? tx,long character)
    {
        var map=new Dictionary<int,int>();
        using var c=new NpgsqlCommand("SELECT slot,hero_id FROM local_commander_space WHERE character_id=$1",db,tx);c.Parameters.AddWithValue(character);
        using var r=c.ExecuteReader();while(r.Read())map[r.GetInt32(0)]=r.GetInt32(1);
        return map;
    }
    public int AuthLevel(NpgsqlConnection db,long character)=>Scalar(db,null,"SELECT auth_level FROM local_commander_space_auth WHERE character_id=$1",character) is int a?a:0;

    // 9400: appoint (HeroId > 0) or clear (0) an open slot.
    public int Appoint(long character,int slot,int heroId)
    {
        if(!Slots.ContainsKey(slot) || heroId<0)return BadParam;
        using var db=Open();
        if(!Open(PowerOf(db,character),slot))return Forbidden;
        using var tx=db.BeginTransaction();
        Exec(db,tx,"SELECT id FROM characters WHERE id=$1 FOR UPDATE",character);
        if(heroId>0 && !Heroes(db,tx,character).ContainsKey(heroId)){tx.Rollback();return HeroNotOwned;}
        var now=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        LocalBuffs.NotifyChanging(db,tx,character,now);
        Exec(db,tx,"DELETE FROM local_commander_space WHERE character_id=$1 AND (slot=$2 OR hero_id=$3)",character,slot,heroId);
        if(heroId>0)Exec(db,tx,"INSERT INTO local_commander_space(character_id,slot,hero_id,revision,updated_ms) VALUES($1,$2,$3,$4,$5)",character,slot,heroId,Revision,now);
        tx.Commit();return Ok;
    }
    // 9401: visibility of the appointed commanders for other players.
    public int SetAuth(long character,int level)
    {
        if(level is <0 or >10)return BadParam;
        using var db=Open();
        Exec(db,null,"INSERT INTO local_commander_space_auth(character_id,auth_level,updated_ms) VALUES($1,$2,$3) ON CONFLICT(character_id) DO UPDATE SET auth_level=excluded.auth_level,updated_ms=excluded.updated_ms",
            character,level,DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        return Ok;
    }
    // 9402 for the viewer about the target (PlayerId − 1 000 000).
    public Dictionary<string,object?> Query(long viewer,long target)
    {
        using var db=Open();
        var name=Scalar(db,null,"SELECT name FROM characters WHERE id=$1",target) as string??"";
        var auth=AuthLevel(db,target);var power=PowerOf(db,target);
        var heroes=Heroes(db,null,target);var appointed=Appointed(db,null,target);
        var showHeroes=viewer==target || auth==0;
        var slots=Slots.Values.OrderBy(s=>s.Id).Select(s=>
        {
            var slot=new Dictionary<string,object?>{["Slot"]=s.Id,["SlotState"]=power>=s.UnlockPower?1:0};
            if(showHeroes && appointed.TryGetValue(s.Id,out var hero) && heroes.TryGetValue(hero,out var doc))slot["Hero"]=HeroInfo(doc);
            return (object)slot;
        }).ToArray();
        return new(){["Name"]=name,["Avatar"]=LocalAvatar.Of(target,"1"),["AllianceName"]="",["AuthLevel"]=auth,["HeroCount"]=heroes.Count,["Slots"]=slots};
    }
    private static int Int(JsonNode? n,int d=0)=>n is JsonValue v && v.TryGetValue<int>(out var i)?i:n is JsonValue w && w.TryGetValue<long>(out var l)?(int)l:d;
    public static Dictionary<string,object?> HeroInfo(JsonObject hero)
    {
        var current=Int(hero["CurrentPage"],1);
        var page=(hero["Pages"] as JsonArray??[]).OfType<JsonObject>().FirstOrDefault(p=>Int(p["PageIdx"])==current);
        var talents=(page?["Talents"] as JsonArray??[]).OfType<JsonObject>().Select(t=>(object)t.ToDictionary(p=>p.Key,p=>(object?)Plain(p.Value))).ToArray();
        return new()
        {
            ["HeroId"]=Int(hero["HeroId"]),["Level"]=Int(hero["Level"],1),["Stars"]=Int(hero["Star"],1),["Awake"]=hero["Awaked"] is JsonValue a && a.TryGetValue<bool>(out var aw) && aw?1:0,
            ["TalentInfo"]=new Dictionary<string,object?>{["PageIdx"]=page is null?current:Int(page["PageIdx"]),["PageName"]=page?["PageName"] is JsonValue n && n.TryGetValue<string>(out var s)?s:"",["Talents"]=talents},
            ["Skills"]=(hero["Skills"] as JsonArray??[]).OfType<JsonObject>().Select(k=>(object)new Dictionary<string,object?>{["Id"]=Int(k["Id"]),["SkillId"]=Int(k["SkillId"]),["Level"]=Int(k["Level"],1)}).ToArray(),
            ["Skins"]=Array.Empty<object>()
        };
    }
    private static object? Plain(JsonNode? n)=>n switch
    {
        null=>null,JsonValue v when v.TryGetValue<long>(out var l)=>l,JsonValue v when v.TryGetValue<int>(out var i)=>i,JsonValue v when v.TryGetValue<bool>(out var b)=>b,
        JsonValue v when v.TryGetValue<double>(out var d)=>d,JsonValue v when v.TryGetValue<string>(out var s)=>s,
        JsonArray a=>a.Select(Plain).ToArray(),JsonObject o=>o.ToDictionary(p=>p.Key,p=>Plain(p.Value)),_=>n.ToJsonString()
    };

    // LocalBuffs source "hero_space" (registered with LocalBuffs.ConfigureHeroSpace) and the ApiBuffNtf group of the same name.
    public IEnumerable<LocalBuffEntry> BuffEntries(NpgsqlConnection db,NpgsqlTransaction? tx,long character)
    {
        if(Scalar(db,tx,"SELECT to_regclass('public.local_commander_space') IS NOT NULL") is not true)return [];
        var appointed=Appointed(db,tx,character);
        if(appointed.Count==0)return [];
        var power=PowerOf(db,character);
        return appointed.Keys.Where(s=>Open(power,s)).SelectMany(s=>Slots[s].Buffs.Select(b=>new LocalBuffEntry(b.Type,b.Value,b.Op,0,0,s){Source=Source})).ToArray();
    }
    public Dictionary<string,object?> BuffNodes(long character)
    {
        using var db=Open();
        return new(){["Nodes"]=BuffEntries(db,null,character).Select(e=>(object)new Dictionary<string,object?>{
            ["Key"]=Source+"."+e.SourceRowId.ToString(CultureInfo.InvariantCulture)+"."+e.BuffType.ToString(CultureInfo.InvariantCulture),
            ["Op"]=e.Op,["Type"]=e.BuffType,["Vf"]=e.Value,["Expire"]=0L}).ToArray()};
    }
    public byte[] BuffFrame(VersionedProtocolAdapter protocol,long character)=>protocol.Frame("ApiBuffNtf",new Dictionary<string,object?>{["Key"]=Source,["Buff"]=BuffNodes(character)});

    public byte[] Reply(VersionedProtocolAdapter protocol,VersionedProtocolAdapter.GatewayFrame frame,long character)
    {
        var f=frame.Fields??new Dictionary<string,object?>();
        long Long(string k)=>f.TryGetValue(k,out var v) && v is not null and not string?Convert.ToInt64(v,CultureInfo.InvariantCulture):0;
        byte[] Ack(int code)=>protocol.Frame("ApiCommAck",new Dictionary<string,object?>{["Api"]=frame.ApiId,["Code"]=code});
        switch(frame.ApiName)
        {
            case "ApiUserSpaceQueryAppointmentReq":
            {
                var target=Long("PlayerId")-1_000_000;
                return protocol.Frame("ApiUserSpaceQueryAppointmentAck",Query(character,target>0?target:character));
            }
            case "ApiUserSpaceAppointmentHeroReq":
            {
                var code=Appoint(character,(int)Long("Slot"),(int)Long("HeroId"));
                return code==Ok?[..BuffFrame(protocol,character),..Ack(Ok)]:Ack(code);
            }
            case "ApiUserSpaceAppointmentAuthReq":return Ack(SetAuth(character,(int)Long("AuthLevel")));
            default:return Ack(BadParam);
        }
    }
}
