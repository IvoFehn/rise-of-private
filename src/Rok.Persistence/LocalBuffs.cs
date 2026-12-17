using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Npgsql;

namespace Rok.Persistence;

// Original buff identities (buffcount_BuffCount.BuffId / technique_technique.BuffType).
// Only the ids that normal research grants are listed.
public static class LocalBuffTypes
{
    public const int FoodProduction=1001,WoodProduction=1002,StoneProduction=1003,CoinProduction=1004;
    public const int GatherSpeed=2000,FoodGatherSpeed=2001,WoodGatherSpeed=2002,StoneGatherSpeed=2003,CoinGatherSpeed=2004,GemGatherSpeed=2005;
    public const int ResearchSpeed=2100,BuildingSpeed=2101,HealSpeed=2102,TrainingSpeed=2200;
    public const int TroopsAttack=3000,InfantryAttack=3001,CavalryAttack=3002,ArcherAttack=3003,SiegeAttack=3004;
    public const int TroopsDefense=4000,InfantryDefense=4001,CavalryDefense=4002,ArcherDefense=4003,SiegeDefense=4004;
    public const int TroopsHealth=5000,MarchSpeed=6000,StorehouseCapacity=7000,TroopsLoad=8000;
    // Buff items (items_items OpType 4 Target): march capacity, anti-scout / scout confusion.
    public const int MarchCapacity=12005,AntiScout=13003,DoubleScout=13004;
    public const int InfantryHealth=5001,CavalryHealth=5002,ArcherHealth=5003,SiegeHealth=5004;
}

public sealed record LocalBuffEntry(int BuffType,double Value,int Op,int TechniqueType,int Level,long SourceRowId)
{
    // Original buffcount_BuffSource key of the entry ("technique", "vip").
    public string Source {get;init;}=LocalBuffs.TechniqueSource;
}

// Own rule local-research-v1 (docs/local-rules/research.md). Central read-only
// view of the bonuses granted by a character's COMPLETED normal techniques:
// per technique type the declared BuffType/BuffValue of its completed level
// (the table values are cumulative per level), summed per buff type. Pending
// research contributes nothing. Further own sources join through
// ConfigureExtra (VIP boni, local-vip-shop-v1); civilization, items and
// alliance are not part of this view.
//
// Stable interface for other stores:
//   LocalBuffs.Current                      null when the local switch is off
//   GetBuff(db,tx,character,buffType)       inside the caller's transaction
//   GetBuff(character,buffType)             own read-only connection
//   TechniqueLevel(...)                     completed level, e.g. unit unlocks
//   ApplyRounded / ApplyCeiling             original client time formulas
public sealed class LocalBuffs
{
    public const string Revision="local-research-buffs-v1";
    public const string TechniqueSource="technique";
    private static LocalBuffs? _current;
    public static LocalBuffs? Current=>Volatile.Read(ref _current);
    public static void Configure(LocalBuffs? buffs)=>Volatile.Write(ref _current,buffs);
    // Further own bonus sources (local-vip-shop-v1: VIP boni), read in the
    // caller's transaction and summed with the techniques. Stored jobs keep the
    // value applied at their start, so switching a source changes only new jobs.
    public delegate IEnumerable<LocalBuffEntry> ExtraSource(NpgsqlConnection db,NpgsqlTransaction? tx,long character);
    private static ExtraSource? _extra;
    public static void ConfigureExtra(ExtraSource? source)=>Volatile.Write(ref _extra,source);
    // Own rule local-alliance-ext-v1: completed alliance techniques (source "alliance_technique").
    private static ExtraSource? _alliance;
    public static void ConfigureAlliance(ExtraSource? source)=>Volatile.Write(ref _alliance,source);
    // Own rule local-kvk-combat-v1: buffs of KvK strongholds owned by the character's alliance (source "kvk_stronghold").
    private static ExtraSource? _kvk;
    public static void ConfigureKvk(ExtraSource? source)=>Volatile.Write(ref _kvk,source);
    // Own rule local-item-buffs-v1: active (not expired) buff items (source "item", buffcount_BuffSource 2).
    private static ExtraSource? _items;
    public static void ConfigureItems(ExtraSource? source)=>Volatile.Write(ref _items,source);
    // Own rule local-city-skins-v1: buffs of the equipped city skin (source "skin", buffcount_BuffSource 13).
    private static ExtraSource? _skins;
    public static void ConfigureSkins(ExtraSource? source)=>Volatile.Write(ref _skins,source);
    // Own rule local-civilization-buffs-v1: civilization_CivBuff of the chosen civilization (source "civilization").
    private static ExtraSource? _civilization;
    public static void ConfigureCivilization(ExtraSource? source)=>Volatile.Write(ref _civilization,source);
    // local-commander-space-v1: appointed commander slots (buffcount_BuffSource 18 "hero_space").
    private static ExtraSource? _heroSpace;
    public static void ConfigureHeroSpace(ExtraSource? source)=>Volatile.Write(ref _heroSpace,source);
    // Own rule local-resource-production-v2: stores call NotifyChanging inside their transaction right
    // before a bonus source of a character changes (buff item, skin, research level, VIP points), so a
    // time-integrated consumer (city production) can settle everything up to now with the old bonus.
    public delegate void ChangeObserver(NpgsqlConnection db,NpgsqlTransaction tx,long character,long nowMs);
    private static ChangeObserver? _changing;
    public static void ConfigureChangeObserver(ChangeObserver? observer)=>Volatile.Write(ref _changing,observer);
    public static void NotifyChanging(NpgsqlConnection db,NpgsqlTransaction tx,long character,long nowMs)=>Volatile.Read(ref _changing)?.Invoke(db,tx,character,nowMs);

    private readonly Dictionary<(int Type,int Level),(int BuffType,double Value,long RowId)> _rows;
    private readonly IReadOnlyDictionary<int,int> _ops;
    private readonly string? _connection;
    public LocalBuffs(NativeTechniqueRuleSet rules,IReadOnlyDictionary<int,int> buffOps,string? connection=null)
    {
        rules.Validate();
        _rows=rules.Rows.ToDictionary(r=>(checked((int)r.Type),checked((int)r.Level)),
            r=>(checked((int)r.Numbers["BuffType"]),r.Values["BuffValue"],r.Id));
        // BuffType2/BuffValue2 are zero in every 1.1.12.20 row; a later table
        // using them needs its own rule revision instead of a silent omission.
        if(rules.Rows.Any(r=>r.Numbers["BuffType2"]!=0 || r.Values["BuffValue2"]!=0))
            throw new InvalidDataException("Second technique buff column requires a new local rule revision");
        foreach(var buff in _rows.Values.Where(v=>v.BuffType!=0).Select(v=>v.BuffType).Distinct())
            if(!buffOps.ContainsKey(buff))throw new InvalidDataException("Technique buff absent from original buffcount_BuffCount: "+buff);
        _ops=buffOps;
        if(connection is not null)
        {
            var config=new NpgsqlConnectionStringBuilder(connection);
            if(config.Host!="127.0.0.1" || string.IsNullOrWhiteSpace(config.Password))throw new ArgumentException("Authenticated loopback buff storage required");
            _connection=config.ToString();
        }
    }

    public IReadOnlyList<LocalBuffEntry> Entries(NpgsqlConnection db,NpgsqlTransaction? tx,long character)
    {
        var result=TechniqueEntries(db,tx,character);
        if(Volatile.Read(ref _extra) is { } extra)result.AddRange(extra(db,tx,character));
        if(Volatile.Read(ref _alliance) is { } alliance)result.AddRange(alliance(db,tx,character));
        if(Volatile.Read(ref _kvk) is { } kvk)result.AddRange(kvk(db,tx,character));
        if(Volatile.Read(ref _items) is { } items)result.AddRange(items(db,tx,character));
        if(Volatile.Read(ref _skins) is { } skins)result.AddRange(skins(db,tx,character));
        if(Volatile.Read(ref _civilization) is { } civilization)result.AddRange(civilization(db,tx,character));
        if(Volatile.Read(ref _heroSpace) is { } heroSpace)result.AddRange(heroSpace(db,tx,character));
        return result;
    }
    private List<LocalBuffEntry> TechniqueEntries(NpgsqlConnection db,NpgsqlTransaction? tx,long character)
    {
        if(Scalar(db,tx,"SELECT to_regclass('technique_states') IS NOT NULL") is not true)return [];
        var result=new List<LocalBuffEntry>();
        using(var c=Cmd(db,tx,"SELECT type,level FROM technique_states WHERE character_id=$1 AND native_schema=0 AND level>0 AND state IN (1,2) ORDER BY type",character))
        using(var r=c.ExecuteReader())
            while(r.Read())
            {
                if(!_rows.TryGetValue((r.GetInt32(0),r.GetInt32(1)),out var row))throw new InvalidDataException("Stored technique level has no original row");
                if(row.BuffType!=0)result.Add(new(row.BuffType,row.Value,_ops[row.BuffType],r.GetInt32(0),r.GetInt32(1),row.RowId));
            }
        return result;
    }
    // Summed in ascending technique type, the order of the BuffNtf nodes.
    public double GetBuff(NpgsqlConnection db,NpgsqlTransaction? tx,long character,int buffType)
    {
        var total=0.0;foreach(var e in Entries(db,tx,character))if(e.BuffType==buffType)total+=e.Value;return total;
    }
    public IReadOnlyDictionary<int,double> GetAll(NpgsqlConnection db,NpgsqlTransaction? tx,long character)
    {
        var result=new SortedDictionary<int,double>();
        foreach(var e in Entries(db,tx,character))result[e.BuffType]=result.GetValueOrDefault(e.BuffType)+e.Value;
        return result;
    }
    public int TechniqueLevel(NpgsqlConnection db,NpgsqlTransaction? tx,long character,int techniqueType)
    {
        if(Scalar(db,tx,"SELECT to_regclass('technique_states') IS NOT NULL") is not true)return 0;
        return Scalar(db,tx,"SELECT coalesce(max(level),0) FROM technique_states WHERE character_id=$1 AND type=$2 AND native_schema=0 AND state IN (1,2)",character,techniqueType) is int level?level:0;
    }
    // Own rule local-equipment-v1: commander-bound bonuses (worn equipment) never
    // enter the city-wide sums above; consumers ask per commander. Null source = none.
    public static Func<NpgsqlConnection,NpgsqlTransaction?,long,int,IReadOnlyDictionary<int,double>>? HeroSource {get;set;}
    public static IReadOnlyDictionary<int,double> GetHeroBuffs(NpgsqlConnection db,NpgsqlTransaction? tx,long character,int heroId)
        =>HeroSource?.Invoke(db,tx,character,heroId)??new Dictionary<int,double>();
    public double GetBuff(long character,int buffType)=>Read(db=>GetBuff(db,null,character,buffType));
    public IReadOnlyDictionary<int,double> GetAll(long character)=>Read(db=>GetAll(db,null,character));
    public int TechniqueLevel(long character,int techniqueType)=>Read(db=>TechniqueLevel(db,null,character,techniqueType));
    private T Read<T>(Func<NpgsqlConnection,T> read)
    {
        if(_connection is null)throw new InvalidOperationException("LocalBuffs has no own connection; use the transactional overload");
        using var db=new NpgsqlConnection(_connection);db.Open();return read(db);
    }

    // Original client research/building dialog: floor(T*(1/(1+b))+0.5) seconds.
    public static long ApplyRounded(long baseMilliseconds,double buff)
    {
        if(buff<=0 || baseMilliseconds<=0)return baseMilliseconds;
        if(baseMilliseconds%1000!=0 || !double.IsFinite(buff))throw new InvalidDataException("Whole-second base time and finite buff required");
        return checked((long)Math.Floor(baseMilliseconds/1000*(1.0/(1.0+buff))+0.5)*1000);
    }
    // Original client training dialog: ceil(T*(1/(1+b))) seconds.
    public static long ApplyCeiling(long baseMilliseconds,double buff)
    {
        if(buff<=0 || baseMilliseconds<=0)return baseMilliseconds;
        if(baseMilliseconds%1000!=0 || !double.IsFinite(buff))throw new InvalidDataException("Whole-second base time and finite buff required");
        return checked((long)Math.Ceiling(baseMilliseconds/1000*(1.0/(1.0+buff)))*1000);
    }
    // Pure plausibility for stores that cannot read the durable record: the
    // unchanged base, or a whole-second reduction of at least one second.
    public static bool IsSpeedResult(long baseMilliseconds,long actualMilliseconds)
        =>actualMilliseconds==baseMilliseconds ||
          actualMilliseconds>=1000 && actualMilliseconds<baseMilliseconds && actualMilliseconds%1000==0;

    // Captured building terms carry the applied bonus; absent means none.
    public static string AttachToTerms(string terms,int buffType,double value,long baseMilliseconds,long appliedMilliseconds)
    {
        if(appliedMilliseconds==baseMilliseconds)return terms;
        var node=JsonNode.Parse(terms)!.AsObject();
        node["localBuff"]=new JsonObject{["revision"]=Revision,["buffType"]=buffType,["value"]=value,
            ["baseDurationMs"]=baseMilliseconds,["durationMs"]=appliedMilliseconds,["rounding"]="round-second"};
        return node.ToJsonString();
    }
    public static bool MatchesTerms(JsonElement terms,int buffType,long baseMilliseconds,long actualMilliseconds)
    {
        if(!terms.TryGetProperty("localBuff",out var buff) || buff.ValueKind==JsonValueKind.Null)return actualMilliseconds==baseMilliseconds;
        return buff.GetProperty("revision").GetString()==Revision && buff.GetProperty("buffType").GetInt32()==buffType &&
            buff.GetProperty("baseDurationMs").GetInt64()==baseMilliseconds && buff.GetProperty("durationMs").GetInt64()==actualMilliseconds &&
            buff.GetProperty("rounding").GetString()=="round-second" &&
            ApplyRounded(baseMilliseconds,buff.GetProperty("value").GetDouble())==actualMilliseconds;
    }

    // Durable record for jobs whose pinned tables cannot hold the bonus.
    public static void Install(NpgsqlConnection db,NpgsqlTransaction? tx)
    {
        using var c=Cmd(db,tx,"""
            CREATE TABLE IF NOT EXISTS local_buff_applications(
              domain text NOT NULL CHECK(domain IN ('research','training')),job_ref text NOT NULL,
              character_id bigint NOT NULL REFERENCES characters(id),buff_type integer NOT NULL,
              buff_value double precision NOT NULL CHECK(buff_value>0),base_ms bigint NOT NULL CHECK(base_ms>0),
              applied_ms bigint NOT NULL CHECK(applied_ms>=0 AND applied_ms<=base_ms),rounding text NOT NULL,
              revision text NOT NULL,created_ms bigint NOT NULL,PRIMARY KEY(domain,job_ref));
            """);
        c.ExecuteNonQuery();
    }
    public static void Record(NpgsqlConnection db,NpgsqlTransaction tx,string domain,long job,long character,int buffType,double value,
        long baseMilliseconds,long appliedMilliseconds,string rounding,long now)
    {
        if(appliedMilliseconds==baseMilliseconds)return;
        if((rounding=="round-second"?ApplyRounded(baseMilliseconds,value):rounding=="ceil-second"?ApplyCeiling(baseMilliseconds,value):-1)!=appliedMilliseconds)
            throw new InvalidDataException("Applied bonus differs from its formula");
        using var c=Cmd(db,tx,"INSERT INTO local_buff_applications VALUES($1,$2,$3,$4,$5,$6,$7,$8,$9,$10)",domain,
            job.ToString(CultureInfo.InvariantCulture),character,buffType,value,baseMilliseconds,appliedMilliseconds,rounding,Revision,now);
        if(c.ExecuteNonQuery()!=1)throw new InvalidDataException("Bonus record missing");
    }
    public static bool VerifyRecorded(NpgsqlConnection db,NpgsqlTransaction tx,string domain,long job,long character,long baseMilliseconds,long actualMilliseconds)
    {
        if(Scalar(db,tx,"SELECT to_regclass('local_buff_applications') IS NOT NULL") is not true)return false;
        using var c=Cmd(db,tx,"SELECT buff_value,base_ms,applied_ms,rounding,revision FROM local_buff_applications WHERE domain=$1 AND job_ref=$2 AND character_id=$3",
            domain,job.ToString(CultureInfo.InvariantCulture),character);
        using var r=c.ExecuteReader();if(!r.Read())return false;
        var value=r.GetDouble(0);var rounding=r.GetString(3);
        var expected=rounding=="round-second"?ApplyRounded(baseMilliseconds,value):rounding=="ceil-second"?ApplyCeiling(baseMilliseconds,value):-1;
        return r.GetInt64(1)==baseMilliseconds && r.GetInt64(2)==actualMilliseconds && expected==actualMilliseconds && r.GetString(4)==Revision;
    }

    private static NpgsqlCommand Cmd(NpgsqlConnection db,NpgsqlTransaction? tx,string sql,params object[] values)
    {var c=new NpgsqlCommand(sql,db,tx);foreach(var v in values)c.Parameters.AddWithValue(v);return c;}
    private static object? Scalar(NpgsqlConnection db,NpgsqlTransaction? tx,string sql,params object[] values){using var c=Cmd(db,tx,sql,values);return c.ExecuteScalar();}
}
