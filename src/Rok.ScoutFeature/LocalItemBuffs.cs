using System.Globalization;
using System.Text.Json;
using Npgsql;
using Rok.Persistence;
using Rok.ProtocolInputs;

// Own rule local-item-buffs-v1 (docs/local-rules/items.md, "Buff-Items"). Section "itemBuffs" of ROK_LOCAL_GAME_RULES:
//   {"enabled":true,"revision":"local-item-buffs-v1"}
// Requires "itemUse" (the shared booking LocalItemUseStore/LocalRewardGranter).
// Original terms: items_items OpType 4 (Use 1, ZoneX all): Target = BuffId (buffcount_BuffCount), OpValue = value in
// 1/10000 (2500 = +25 %), LastTime = seconds. One active item buff per BuffId and character: a new item of the same
// BuffId replaces the running one (client confirmation LC_OTHER_CITYBUFF_REPLACE), start = now, end = now + LastTime.
// The active buffs are the LocalBuffs source "item" (buffcount_BuffSource 2) and reach the client as
// ApiBuffNtf{Key "item"} (whole group, BuffHandler.HandleBuffNtf).
public sealed record LocalItemBuffSettings(string Revision)
{
    public const string Prefix="local-item-buffs-";
    public static LocalItemBuffSettings? Current {get;}=Load(Environment.GetEnvironmentVariable("ROK_LOCAL_GAME_RULES"));
    public static LocalItemBuffSettings? Load(string? path)
    {
        if(string.IsNullOrWhiteSpace(path))return null;
        using var doc=JsonDocument.Parse(File.ReadAllBytes(path));
        return Parse(doc.RootElement);
    }
    public static LocalItemBuffSettings? Parse(JsonElement root)
    {
        if(!root.TryGetProperty("itemBuffs",out var s) || !s.GetProperty("enabled").GetBoolean())return null;
        var revision=s.GetProperty("revision").GetString()??"";
        if(!revision.StartsWith(Prefix,StringComparison.Ordinal))throw new InvalidDataException("Item buff revision must start with "+Prefix);
        return new(revision);
    }
}

public sealed record LocalBuffItem(int ItemId,int BuffId,double Value,long Seconds,int Op,string Name);
public sealed record LocalActiveItemBuff(int BuffId,int ItemId,double Value,int Op,long StartMs,long EndMs);

public sealed class LocalItemBuffRules
{
    // Client constant BuffData.StackableBuffTargets = {[2000]=true}: the gather buff adds its duration
    // (LC_COMMON_BUFF_CONTINUOUS_USE_TIPS), every other buff item replaces (LC_OTHER_CITYBUFF_REPLACE).
    public static readonly IReadOnlySet<int> StackableBuffs=new HashSet<int>{LocalBuffTypes.GatherSpeed};
    // Bag (UIObjectItemBag fn 28): Cnt is 1 for every buff item except the gather items, slider up to min(30, owned).
    public const int MaxStackCount=30;
    public IReadOnlyDictionary<int,LocalBuffItem> Items {get;}
    public IReadOnlyDictionary<int,int> BuffOps {get;}
    // quickitems_QuickItems.Group: BuffIds that exclude each other (Group 2 = attack 3000, defence 4000,
    // anti-scout 13003; LC_OTHER_CITYBUFF_REPLACE2). A BuffId outside every group only excludes itself.
    public IReadOnlyDictionary<int,IReadOnlySet<int>> Exclusive {get;}
    public int MaxCount(int item)=>Items.TryGetValue(item,out var b) && StackableBuffs.Contains(b.BuffId)?MaxStackCount:1;
    public LocalItemBuffRules(VerifiedNativeRuleInput input):this(name=>input.Table(name)){}
    public LocalItemBuffRules(Func<string,Dictionary<string,JsonElement>[]> table)
    {
        static int I(Dictionary<string,JsonElement> r,string k)=>r.TryGetValue(k,out var v) && v.ValueKind==JsonValueKind.Number?(int)v.GetDouble():0;
        BuffOps=table("buffcount_BuffCount").Where(r=>I(r,"BuffId")>0).GroupBy(r=>I(r,"BuffId")).ToDictionary(g=>g.Key,g=>I(g.First(),"Op"));
        var items=new Dictionary<int,LocalBuffItem>();
        foreach(var r in table("items_items"))
        {
            if(I(r,"OpType")!=4 || I(r,"Use")!=1 || r["ZoneX"].GetString()!="all")continue;
            var buff=I(r,"Target");var seconds=I(r,"LastTime");
            if(buff<=0 || seconds<=0 || !BuffOps.TryGetValue(buff,out var op))continue;
            items[I(r,"ID")]=new(I(r,"ID"),buff,I(r,"OpValue")/10000.0,seconds,op,r["ItemID"].GetString()??"");
        }
        if(!items.TryGetValue(112,out var gather) || gather.BuffId!=LocalBuffTypes.GatherSpeed || gather.Value!=0.5 || gather.Seconds!=86400)
            throw new InvalidDataException("Original buff item 112 (ITM_BUF_GATHER_1: 2000, +50 %, 24 h) differs");
        Items=items;
        var groups=table("quickitems_QuickItems").Where(r=>I(r,"Group")>0 && items.ContainsKey(I(r,"ItemID")))
            .GroupBy(r=>I(r,"Group")).Select(g=>g.Select(r=>items[I(r,"ItemID")].BuffId).ToHashSet()).ToArray();
        var exclusive=new Dictionary<int,IReadOnlySet<int>>();
        foreach(var buff in items.Values.Select(i=>i.BuffId).Distinct())
        {
            var set=new HashSet<int>{buff};
            foreach(var g in groups.Where(g=>g.Contains(buff)))set.UnionWith(g);
            exclusive[buff]=set;
        }
        if(!exclusive[LocalBuffTypes.TroopsAttack].SetEquals([LocalBuffTypes.TroopsAttack,LocalBuffTypes.TroopsDefense,LocalBuffTypes.AntiScout]))
            throw new InvalidDataException("Original quickitems group 2 (attack/defence/anti-scout) differs");
        Exclusive=exclusive;
    }
}

public sealed class LocalItemBuffStore
{
    public const string Source="item"; // buffcount_BuffSource 2
    public static LocalItemBuffStore? Current {get;set;}
    public LocalItemBuffSettings Settings {get;}
    public LocalItemBuffRules Rules {get;}
    private readonly TimeProvider _clock;
    public LocalItemBuffStore(string connection,LocalItemBuffSettings settings,LocalItemBuffRules rules,TimeProvider? clock=null)
    {
        Settings=settings;Rules=rules;_clock=clock??TimeProvider.System;
        using var db=new NpgsqlConnection(connection);db.Open();using var tx=db.BeginTransaction();Install(db,tx);tx.Commit();
    }
    public long NowMs=>_clock.GetUtcNow().ToUnixTimeMilliseconds();
    public bool IsBuffItem(int id)=>Rules.Items.ContainsKey(id);

    public static void Install(NpgsqlConnection db,NpgsqlTransaction? tx)
    {
        Exec(db,tx,"SELECT pg_advisory_xact_lock(726519420)");
        Exec(db,tx,"""
            CREATE TABLE IF NOT EXISTS local_item_buffs(
              character_id bigint NOT NULL REFERENCES characters(id),buff_type integer NOT NULL,item_id integer NOT NULL,
              buff_value double precision NOT NULL,buff_op integer NOT NULL,start_ms bigint NOT NULL,end_ms bigint NOT NULL CHECK(end_ms>start_ms),
              grant_key text NOT NULL,revision text NOT NULL,updated_ms bigint NOT NULL,PRIMARY KEY(character_id,buff_type));
            """);
    }

    // Inside the booking transaction of the item use. Stackable (2000): end = max(now, running end) + LastTime x count,
    // the running start stays. Otherwise the running buff of the same BuffId and every running buff of its exclusive
    // group are replaced (remaining time discarded): start = now, end = now + LastTime.
    public IReadOnlyList<LocalActiveItemBuff> Apply(NpgsqlConnection db,NpgsqlTransaction tx,long character,LocalBuffItem item,long count,string key,long now)
    {
        LocalBuffs.NotifyChanging(db,tx,character,now); // local-resource-production-v2: settle production with the old bonus
        var running=Active(db,tx,character,now);
        var same=running.FirstOrDefault(b=>b.BuffId==item.BuffId);
        var stack=LocalItemBuffRules.StackableBuffs.Contains(item.BuffId);
        var replaced=running.Where(b=>Rules.Exclusive.GetValueOrDefault(item.BuffId)?.Contains(b.BuffId)==true && (!stack || b.BuffId!=item.BuffId)).ToArray();
        foreach(var b in replaced.Where(b=>b.BuffId!=item.BuffId))
            Exec(db,tx,"DELETE FROM local_item_buffs WHERE character_id=$1 AND buff_type=$2",character,b.BuffId);
        var start=stack && same is not null?same.StartMs:now;
        var end=checked((stack && same is not null?same.EndMs:now)+item.Seconds*1000*count);
        Exec(db,tx,"""
            INSERT INTO local_item_buffs(character_id,buff_type,item_id,buff_value,buff_op,start_ms,end_ms,grant_key,revision,updated_ms)
            VALUES($1,$2,$3,$4,$5,$6,$7,$8,$9,$10)
            ON CONFLICT(character_id,buff_type) DO UPDATE SET item_id=excluded.item_id,buff_value=excluded.buff_value,buff_op=excluded.buff_op,
              start_ms=excluded.start_ms,end_ms=excluded.end_ms,grant_key=excluded.grant_key,revision=excluded.revision,updated_ms=excluded.updated_ms
            """,character,item.BuffId,item.ItemId,item.Value,item.Op,start,end,key,Settings.Revision,now);
        return replaced;
    }

    public IReadOnlyList<LocalActiveItemBuff> Active(NpgsqlConnection db,NpgsqlTransaction? tx,long character,long now)
    {
        if(Scalar(db,tx,"SELECT to_regclass('local_item_buffs') IS NOT NULL") is not true)return [];
        var list=new List<LocalActiveItemBuff>();
        using var c=Cmd(db,tx,"SELECT buff_type,item_id,buff_value,buff_op,start_ms,end_ms FROM local_item_buffs WHERE character_id=$1 AND end_ms>$2 ORDER BY buff_type",character,now);
        using var r=c.ExecuteReader();
        while(r.Read())list.Add(new(r.GetInt32(0),r.GetInt32(1),r.GetDouble(2),r.GetInt32(3),r.GetInt64(4),r.GetInt64(5)));
        return list;
    }
    public IReadOnlyList<LocalActiveItemBuff> Active(string connection,long character)
    {using var db=new NpgsqlConnection(connection);db.Open();return Active(db,null,character,NowMs);}
    // Next expiry after now (for the expiry push), null without running buffs.
    public long? NextExpiry(NpgsqlConnection db,long character,long now)
        =>Scalar(db,null,"SELECT min(end_ms) FROM local_item_buffs WHERE character_id=$1 AND end_ms>$2",character,now) as long?;

    // ApiBuffNtf group "item" (BuffHandler.HandleBuffNtf replaces the whole group): one node per running buff,
    // Key "item.<items_items ID>" (the city-buff page reads items[sourceId].LastTime as the bar total and the HUD
    // keeps only OpType 4 sources), Type = BuffId (the client splits 2000/3000/4000 itself), Vf = OpValue/10000,
    // Expire = end in Unix seconds (0 would mean permanent; the client drops expired nodes every second).
    public static Dictionary<string,object?> Nodes(IEnumerable<LocalActiveItemBuff> active)=>new()
    {
        ["Nodes"]=active.OrderBy(b=>b.BuffId).Select(b=>(object)new Dictionary<string,object?>
        {
            ["Key"]=Source+"."+Text(b.ItemId),["Op"]=b.Op,["Type"]=b.BuffId,["Vf"]=b.Value,["Expire"]=(b.EndMs+999)/1000
        }).ToArray()
    };
    // LocalBuffs source "item": active buffs, evaluated at the wall clock of the caller's transaction.
    public IEnumerable<LocalBuffEntry> BuffEntries(NpgsqlConnection db,NpgsqlTransaction? tx,long character)
        =>Active(db,tx,character,NowMs).Where(b=>b.Value!=0).Select(b=>new LocalBuffEntry(b.BuffId,b.Value,b.Op,0,0,b.ItemId){Source=Source}).ToArray();

    public static NpgsqlCommand Cmd(NpgsqlConnection db,NpgsqlTransaction? tx,string sql,params object[] values)
    {var c=new NpgsqlCommand(sql,db,tx);foreach(var v in values)c.Parameters.AddWithValue(v);return c;}
    private static void Exec(NpgsqlConnection db,NpgsqlTransaction? tx,string sql,params object[] values){using var c=Cmd(db,tx,sql,values);c.ExecuteNonQuery();}
    private static object? Scalar(NpgsqlConnection db,NpgsqlTransaction? tx,string sql,params object[] values)
    {using var c=Cmd(db,tx,sql,values);var v=c.ExecuteScalar();return v is DBNull?null:v;}
    public static string Text(long v)=>v.ToString(CultureInfo.InvariantCulture);
}
