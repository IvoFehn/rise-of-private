using Npgsql;
using System.Collections;
using System.Text.Json;

// Own rule local-resource-production-v1 (docs/local-rules/resource-production.md).
// Rates, capacities, resource kinds and GatherMin are the original building_Produce
// rows (cross-checked against buildingfunction_*). Timing, pausing and harvest
// policy are our own documented decisions, enabled via ROK_LOCAL_GAME_RULES.
public sealed record LocalResourceProductionTerms(int Type,int Level,int ResourceType,string Kind,long PerHour,long Capacity,long GatherMin);

public sealed class LocalResourceProductionRules
{
    public const long HourMs=3_600_000;
    // BuildingType Farm/Sawmill/Quarry/SilverMine -> ResType Food/Wood/Stone/Coin; local-amber-v1: Heliamber mines
    // 47-50 (IronWorks1-4, building_Produce ProduceRes 18) -> ResType.IronOre 18, credited to the season wallet.
    public static readonly IReadOnlyDictionary<int,(int Resource,string Kind,string Table,string Store,string Product)> Types=
        new Dictionary<int,(int,string,string,string,string)>
        {
            [2]=(1,"food","buildingfunction_farm","FoodStore","FoodProduct"),
            [3]=(2,"wood","buildingfunction_lumbermill","WoodStore","WoodProduct"),
            [4]=(3,"stone","buildingfunction_quarry","StoneStore","StoneProduct"),
            [5]=(4,"gold","buildingfunction_silvermine","CoinStore","CoinProduct"),
            [47]=(18,AmberKind,"buildingfunction_AmberFactory","AmberStore","AmberProduct"),
            [48]=(18,AmberKind,"buildingfunction_AmberFactory","AmberStore","AmberProduct"),
            [49]=(18,AmberKind,"buildingfunction_AmberFactory","AmberStore","AmberProduct"),
            [50]=(18,AmberKind,"buildingfunction_AmberFactory","AmberStore","AmberProduct")
        };
    public const string AmberKind="amber";
    public static readonly (int Type,string Kind)[] Wallet=[(1,"food"),(2,"wood"),(3,"stone"),(4,"gold"),(5,"gems")];
    private readonly Dictionary<(int Type,int Level),LocalResourceProductionTerms> _terms;
    public string Revision { get; }
    public bool ProduceWhileUpgrading { get; }
    // local-resource-production-v2: production bonuses (buffcount 1001-1004 per resource plus
    // 1000 Resource_Production, which the client splits into 1001-1004, BuffData.BuffSplitMap).
    public bool ApplyBuffs { get; }
    public int MaxLevel { get; }
    public const int AllProductionBuff=1000;
    private LocalResourceProductionRules(string revision,bool produceWhileUpgrading,Dictionary<(int,int),LocalResourceProductionTerms> terms,bool applyBuffs)
    {Revision=revision;ProduceWhileUpgrading=produceWhileUpgrading;_terms=terms;MaxLevel=terms.Keys.Max(k=>k.Item2);ApplyBuffs=applyBuffs;}

    public LocalResourceProductionTerms? Terms(int type,int level)=>_terms.GetValueOrDefault((type,level));
    // Production buff of a resource (ResType 1-4 -> 1001-1004).
    public static int BuffId(int resourceType)=>1000+resourceType;
    // Original client (UIObjectBuildingInfo InitMenu, "FoodProduct"/"FoodStore"): shown value =
    // base + floor(base * GetBuffValueById(100x)); CityBuildObjectRss.UpdateProduceParams: gatherLimit =
    // GatherLimit * (1 + buff). The server keeps whole units: base + floor(base * buff).
    public static long Boosted(long value,double buff)=>buff<=0 || !double.IsFinite(buff)?value:checked(value+(long)Math.Floor(value*buff));

    public static LocalResourceProductionRules FromTables(Func<string,IEnumerable<Dictionary<string,JsonElement>>> table,
        string revision,bool produceWhileUpgrading,bool applyBuffs=false)
    {
        if(!revision.StartsWith("local-resource-production-",StringComparison.Ordinal))
            throw new InvalidDataException("Own production revision must start with local-resource-production-");
        var terms=new Dictionary<(int,int),LocalResourceProductionTerms>();
        foreach(var row in table("building_Produce").Where(r=>r["Schema"].GetInt64()==0))
        {
            var type=row["Type"].GetInt32();
            if(!Types.TryGetValue(type,out var map))continue;
            var level=row["Level"].GetInt32();var speed=row["ProduceSpeed"].GetInt64();
            var limit=row["GatherLimit"].GetInt64();var min=row["GatherMin"].GetInt64();
            if(row["ProduceRes"].GetInt32()!=map.Resource || level<1 || speed<=0 || limit<=0 || min<0 || min>limit ||
               !terms.TryAdd((type,level),new(type,level,map.Resource,map.Kind,speed,limit,min)))
                throw new InvalidDataException("Unexpected original building_Produce row");
        }
        // The building function tables must agree with building_Produce.
        foreach(var (type,map) in Types)
        {
            // buildingfunction_AmberFactory has no Schema column (one row per level).
            var rows=table(map.Table).Where(r=>!r.TryGetValue("Schema",out var schema) || schema.GetInt64()==0).ToArray();
            var levels=terms.Keys.Where(k=>k.Item1==type).Select(k=>k.Item2).Order().ToArray();
            if(levels.Length==0 || !levels.SequenceEqual(Enumerable.Range(1,levels.Length)) || rows.Length!=levels.Length)
                throw new InvalidDataException("Incomplete original production levels for type "+type);
            foreach(var r in rows)
            {
                var t=terms[(type,r["Level"].GetInt32())];
                if(r[map.Store].GetInt64()!=t.Capacity || r[map.Product].GetInt64()!=t.PerHour)
                    throw new InvalidDataException("building_Produce differs from "+map.Table);
            }
        }
        return new(revision,produceWhileUpgrading,terms,applyBuffs);
    }

    // Reads a catalogue in the native-inventory format {tables:[{name,columns,rows}]}.
    public static LocalResourceProductionRules LoadCatalogue(string path,string revision,bool produceWhileUpgrading,bool applyBuffs=false)
    {
        using var doc=JsonDocument.Parse(File.ReadAllBytes(path));
        var tables=doc.RootElement.GetProperty("tables").EnumerateArray()
            .ToDictionary(t=>t.GetProperty("name").GetString()!,t=>t,StringComparer.Ordinal);
        IEnumerable<Dictionary<string,JsonElement>> Table(string name)
        {
            var t=tables[name];var columns=t.GetProperty("columns").EnumerateArray().Select(c=>c.GetProperty("name").GetString()!).ToArray();
            return t.GetProperty("rows").EnumerateArray().Select(row=>columns.Select((c,i)=>(c,v:row[i].Clone())).ToDictionary(x=>x.c,x=>x.v)).ToArray();
        }
        return FromTables(Table,revision,produceWhileUpgrading,applyBuffs);
    }
}

public sealed record LocalResourceProductionView(string Building,int Type,int Level,int State,LocalResourceProductionTerms Terms,long Numerator,bool Producing)
{
    public long Amount=>Numerator/LocalResourceProductionRules.HourMs;
    // Current production bonus (v2) and the boosted rate/capacity at the settlement time.
    public double Buff {get;init;}
    public long Rate=>LocalResourceProductionRules.Boosted(Terms.PerHour,Buff);
    public long Capacity=>LocalResourceProductionRules.Boosted(Terms.Capacity,Buff);
    // Paused buildings are announced with speed 0 so the client stops its own accrual.
    public long WireSpeed=>Producing?Rate:0;
}
// Bonus of one resource over time: the constant part (research, VIP, skin, alliance, KvK ... as
// read at settlement) plus the time windows of buff items (local_item_buffs start/end).
public sealed record LocalProductionBuffTimeline(double Constant,IReadOnlyList<(long From,long To,double Value)> Windows)
{
    public static readonly LocalProductionBuffTimeline None=new(0,[]);
    public double At(long t){var v=Constant;foreach(var w in Windows)if(w.From<=t && t<w.To)v+=w.Value;return v;}
    public IEnumerable<long> Boundaries=>Windows.SelectMany(w=>new[]{w.From,w.To});
}
public sealed record LocalResourceProductionHarvest(LocalResourceProductionView After,long Harvested);
public sealed record LocalResourceProductionReap(LocalResourceProductionHarvest[] Items,IReadOnlyDictionary<string,long> Wallet);

public sealed class LocalResourceProductionStore:IDisposable
{
    public const string LegacyFarmId="local-farm-1";
    private readonly NpgsqlDataSource _data;
    private readonly TimeProvider _clock;
    private readonly string _events;
    public LocalResourceProductionRules Rules { get; }

    public sealed record BuildingRow(string Id,int Type,int Level,int State,long? BuildEnd,long? LegacyNumerator,long? LegacyUpdated);
    public sealed record JobEvent(string Building,bool Construction,int FromLevel,int ToLevel,long Start,long? Completed);
    public readonly record struct Interval(long From,long To,int Level);

    public LocalResourceProductionStore(string connection,LocalResourceProductionRules rules,TimeProvider? clock=null)
    {
        var c=new NpgsqlConnectionStringBuilder(connection);
        if(c.Host!="127.0.0.1" || c.Port!=15432 || string.IsNullOrEmpty(c.Password) ||
           !System.Text.RegularExpressions.Regex.IsMatch(c.Database??"","^rok_dgwt_[a-f0-9]{32}$"))
            throw new ArgumentException("Owned authenticated loopback database required");
        Rules=rules;_clock=clock??TimeProvider.System;_data=NpgsqlDataSource.Create(c.ToString());
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();
        Exec(db,tx,"""
            CREATE TABLE IF NOT EXISTS local_resource_production_v1(
             character_id bigint NOT NULL REFERENCES characters(id),building_id text NOT NULL,
             numerator bigint NOT NULL CHECK(numerator>=0),settled_ms bigint NOT NULL,
             rule_revision text NOT NULL,created_ms bigint NOT NULL,PRIMARY KEY(character_id,building_id));
            CREATE TABLE IF NOT EXISTS local_resource_production_v1_reaps(
             id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,character_id bigint NOT NULL REFERENCES characters(id),
             building_id text NOT NULL,kind text NOT NULL,amount bigint NOT NULL CHECK(amount>0),
             numerator_before bigint NOT NULL,numerator_after bigint NOT NULL,reaped_ms bigint NOT NULL,rule_revision text NOT NULL,
             CHECK(numerator_before-numerator_after=amount*3600000));
            """);
        // Completion/upgrade history comes from every known construction job table.
        var sources=new List<string>();
        bool Exists(string table)=>Scalar(db,tx,"SELECT to_regclass($1) IS NOT NULL","public."+table) is true;
        foreach(var t in new[]{"native_resource_build_v319_jobs","native_construction_v231_jobs"})
            if(Exists(t))sources.Add($"SELECT building_id,true,0,1,start_ms,completed_ms FROM {t} WHERE character_id=$1");
        if(Exists("native_city_upgrade_v286_jobs"))
            // local-seckill-v1: an instant upgrade begins and ends at its completion (no pause).
            sources.Add("SELECT building_id,false,from_level,to_level,CASE WHEN terms->'instant' IS NULL THEN start_ms ELSE due_ms END,completed_ms FROM native_city_upgrade_v286_jobs WHERE character_id=$1");
        if(Exists("building_constructions"))
            sources.Add("SELECT building_id,from_level=0,from_level,to_level,started_ms,completed_ms FROM building_constructions WHERE character_id=$1");
        _events=string.Join(" UNION ALL ",sources);
        tx.Commit();
    }

    public void Dispose()=>_data.Dispose();
    private long Now=>_clock.GetUtcNow().ToUnixTimeMilliseconds();
    private static NpgsqlCommand Cmd(NpgsqlConnection db,NpgsqlTransaction tx,string sql,params object?[] values)
    {var c=new NpgsqlCommand(sql,db,tx);foreach(var v in values)c.Parameters.AddWithValue(v??DBNull.Value);return c;}
    private static int Exec(NpgsqlConnection db,NpgsqlTransaction tx,string sql,params object?[] values){using var c=Cmd(db,tx,sql,values);return c.ExecuteNonQuery();}
    private static object? Scalar(NpgsqlConnection db,NpgsqlTransaction tx,string sql,params object?[] values){using var c=Cmd(db,tx,sql,values);return c.ExecuteScalar();}

    public LocalResourceProductionView[] Snapshot(long account,long character)=>Run(account,character,(db,tx,views,now)=>views.Where(v=>v.State!=3).ToArray());

    // v2 (LocalBuffs.ConfigureChangeObserver): settles every building of the character with the bonus
    // that applied so far, inside the caller's transaction, right before a bonus source changes
    // (buff item, city skin, research completion, VIP points). Production before the change keeps
    // the old bonus; the new one counts only from now on.
    public void SettleInTransaction(NpgsqlConnection db,NpgsqlTransaction tx,long character,long now)
    {
        if(Scalar(db,tx,"SELECT id FROM characters WHERE id=$1 FOR UPDATE",character) is not long)return;
        Settle(db,tx,character,now);
    }

    public LocalResourceProductionView[] Peek(long account,long character,IEnumerable<string> ids)
    {
        var wanted=ids.Distinct(StringComparer.Ordinal).ToArray();
        return Run(account,character,(db,tx,views,now)=>wanted.Select(id=>views.FirstOrDefault(v=>v.Building==id)).OfType<LocalResourceProductionView>().ToArray());
    }

    // Harvest whole units exactly once per building in one character-locked
    // transaction; fractions stay in the building. Zero is a successful no-op.
    public LocalResourceProductionReap Reap(long account,long character,IEnumerable<string> ids)
    {
        var wanted=ids.Distinct(StringComparer.Ordinal).ToArray();
        return Run(account,character,(db,tx,views,now)=>
        {
            var items=new List<LocalResourceProductionHarvest>();
            foreach(var id in wanted)
            {
                if(views.FirstOrDefault(v=>v.Building==id) is not { } view)continue;
                var amount=view.Amount;
                // local-amber-v1: Heliamber is reaped only while the season admits the mines (rule on, season running).
                if(amount<=0 || view.Terms.Kind==LocalResourceProductionRules.AmberKind && !LocalLostLandResources.Admitted(character,view.Type)){items.Add(new(view,0));continue;}
                var left=view.Numerator-amount*LocalResourceProductionRules.HourMs;
                if(view.Terms.Kind==LocalResourceProductionRules.AmberKind)
                    LocalLostLandResources.Wallet!.Add(db,tx,character,LocalLostLandResources.Amber,amount,now,"reap",new{Building=id});
                else Exec(db,tx,"INSERT INTO resources(character_id,kind,amount) VALUES($1,$2,$3) ON CONFLICT(character_id,kind) DO UPDATE SET amount=resources.amount+excluded.amount",
                    character,view.Terms.Kind,amount);
                if(Exec(db,tx,"UPDATE local_resource_production_v1 SET numerator=$3 WHERE character_id=$1 AND building_id=$2 AND numerator=$4",
                    character,id,left,view.Numerator)!=1)throw new InvalidDataException("Settled production ledger changed during harvest");
                Exec(db,tx,"INSERT INTO local_resource_production_v1_reaps(character_id,building_id,kind,amount,numerator_before,numerator_after,reaped_ms,rule_revision) VALUES($1,$2,$3,$4,$5,$6,$7,$8)",
                    character,id,view.Terms.Kind,amount,view.Numerator,left,now,Rules.Revision);
                if(id==LegacyFarmId)MirrorLegacy(db,tx,character,left,now);
                items.Add(new(view with{Numerator=left},amount));
            }
            if(items.Count==0)throw new ArgumentException("No owned resource building requested");
            var wallet=LocalResourceProductionRules.Wallet.ToDictionary(w=>w.Kind,_=>0L);
            using(var c=Cmd(db,tx,"SELECT kind,amount FROM resources WHERE character_id=$1",character))
            using(var r=c.ExecuteReader())while(r.Read())wallet[r.GetString(0)]=r.GetInt64(1);
            if(items.Any(i=>i.After.Terms.Kind==LocalResourceProductionRules.AmberKind) && LocalLostLandResources.Wallet is not null)
                wallet[LocalResourceProductionRules.AmberKind]=LocalLostLandResources.Wallet!.Balance(db,tx,character,LocalLostLandResources.Amber);
            return new LocalResourceProductionReap(items.ToArray(),wallet);
        });
    }

    private T Run<T>(long account,long character,Func<NpgsqlConnection,NpgsqlTransaction,LocalResourceProductionView[],long,T> action)
    {
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();
        if(Scalar(db,tx,"SELECT id FROM characters WHERE id=$1 AND account_id=$2 FOR UPDATE",character,account) is not long)
            throw new UnauthorizedAccessException("Foreign production character");
        var now=Now;
        var views=Settle(db,tx,character,now);
        var result=action(db,tx,views,now);
        tx.Commit();return result;
    }

    private LocalResourceProductionView[] Settle(NpgsqlConnection db,NpgsqlTransaction tx,long character,long now)
    {
        var buildings=new List<BuildingRow>();
        using(var c=Cmd(db,tx,"SELECT id,kind,level,coalesce(state,1),build_end_ms,production_numerator,updated_ms FROM buildings WHERE character_id=$1 AND native_schema=0 AND kind IN ('2','3','4','5','47','48','49','50') ORDER BY id",character))
        using(var r=c.ExecuteReader())
            while(r.Read())buildings.Add(new(r.GetString(0),int.Parse(r.GetString(1)),r.GetInt32(2),r.GetInt32(3),
                r.IsDBNull(4)?null:r.GetInt64(4),r.IsDBNull(5)?null:r.GetInt64(5),r.IsDBNull(6)?null:r.GetInt64(6)));
        var events=new List<JobEvent>();
        if(_events.Length>0)
            using(var c=Cmd(db,tx,_events,character))
            using(var r=c.ExecuteReader())
                while(r.Read())events.Add(new(r.GetString(0),r.GetBoolean(1),r.GetInt32(2),r.GetInt32(3),r.GetInt64(4),r.IsDBNull(5)?null:r.GetInt64(5)));
        var ledger=new Dictionary<string,(long Numerator,long Settled)>(StringComparer.Ordinal);
        using(var c=Cmd(db,tx,"SELECT building_id,numerator,settled_ms FROM local_resource_production_v1 WHERE character_id=$1 FOR UPDATE",character))
        using(var r=c.ExecuteReader())while(r.Read())ledger[r.GetString(0)]=(r.GetInt64(1),r.GetInt64(2));
        var views=new List<LocalResourceProductionView>();
        var timelines=new Dictionary<int,LocalProductionBuffTimeline>();
        IReadOnlyList<Rok.Persistence.LocalBuffEntry>? entries=null; // LocalBuffs sources, read once per settlement
        foreach(var b in buildings)
        {
            var resource=LocalResourceProductionRules.Types[b.Type].Resource;
            if(!timelines.TryGetValue(resource,out var timeline))
                timelines[resource]=timeline=Rules.ApplyBuffs && resource<=4?BuffTimeline(db,tx,character,resource,now,entries??=Rok.Persistence.LocalBuffs.Current?.Entries(db,tx,character)??[]):LocalProductionBuffTimeline.None;
            var intervals=Intervals(b,events.Where(e=>e.Building==b.Id),Rules.ProduceWhileUpgrading);
            var known=ledger.TryGetValue(b.Id,out var entry);
            if(!known)
            {
                entry=Initial(b,intervals,now);
                // Own rule local-fte-v1: v1 step 10 (COLLECT) needs a gatherable farm right after
                // its 2 s construction; the first farm of a character in the intro starts with
                // max(introFarmStock, GatherMin) units (recorded in the ledger like produced units).
                if(b.Type==2 && LocalFteStore.Current is {Rules.IntroFarmStock:>0} fte && !ledger.Keys.Any(k=>buildings.Any(x=>x.Id==k && x.Type==2)) &&
                   fte.InTutorial(character) && Rules.Terms(2,1) is { } farmTerms)
                    entry=(checked(Math.Max(fte.Rules.IntroFarmStock,farmTerms.GatherMin)*LocalResourceProductionRules.HourMs),entry.Settled);
            }
            var numerator=Accrue(b.Type,entry.Numerator,entry.Settled,now,intervals,timeline);
            var settled=Math.Max(entry.Settled,now);
            if(!known)
                Exec(db,tx,"INSERT INTO local_resource_production_v1(character_id,building_id,numerator,settled_ms,rule_revision,created_ms) VALUES($1,$2,$3,$4,$5,$6)",
                    character,b.Id,numerator,settled,Rules.Revision,now);
            else if(numerator!=entry.Numerator || settled!=entry.Settled)
                Exec(db,tx,"UPDATE local_resource_production_v1 SET numerator=$3,settled_ms=$4 WHERE character_id=$1 AND building_id=$2",character,b.Id,numerator,settled);
            if(b.Id==LegacyFarmId)MirrorLegacy(db,tx,character,numerator,settled);
            var terms=Rules.Terms(b.Type,Math.Clamp(b.Level,1,Rules.MaxLevel))!;
            var producing=intervals.Any(i=>i.From<=now && now<i.To);
            views.Add(new(b.Id,b.Type,b.Level,b.State,terms,numerator,producing){Buff=timeline.At(now)});
        }
        return views.ToArray();
    }

    // v2 bonus of one resource: LocalBuffs entries of every source except "item" (constant, read now)
    // plus the stored item buff windows (local-item-buffs-v1, also already expired ones; one row per
    // BuffId and character). BuffIds: 100x of the resource and 1000 (all resources).
    private static LocalProductionBuffTimeline BuffTimeline(NpgsqlConnection db,NpgsqlTransaction tx,long character,int resource,long now,
        IReadOnlyList<Rok.Persistence.LocalBuffEntry> entries)
    {
        var own=LocalResourceProductionRules.BuffId(resource);const int all=LocalResourceProductionRules.AllProductionBuff;
        var constant=0.0;
        foreach(var e in entries)
            if(e.Source!=LocalItemBuffStore.Source && (e.BuffType==own || e.BuffType==all))constant+=e.Value;
        var windows=new List<(long,long,double)>();
        if(LocalItemBuffStore.Current is not null && Scalar(db,tx,"SELECT to_regclass('local_item_buffs') IS NOT NULL") is true)
        {
            using var c=Cmd(db,tx,"SELECT start_ms,end_ms,buff_value FROM local_item_buffs WHERE character_id=$1 AND buff_type IN ($2,$3) AND start_ms<=$4 ORDER BY buff_type",
                character,own,all,now);
            using var r=c.ExecuteReader();
            while(r.Read())if(r.GetDouble(2)!=0)windows.Add((r.GetInt64(0),r.GetInt64(1),r.GetDouble(2)));
        }
        return new(constant,windows);
    }

    // The old local Farm path reads these columns; keep them equal so switching
    // the rule off again cannot pay already harvested food a second time.
    private static void MirrorLegacy(NpgsqlConnection db,NpgsqlTransaction tx,long character,long numerator,long settled)=>
        Exec(db,tx,"UPDATE buildings SET production_numerator=$2,updated_ms=$3 WHERE character_id=$1 AND id=$4",character,numerator,settled,LegacyFarmId);

    // First observation: a legacy farm keeps its stored progress; a building with
    // a known completion produces from that completion; older buildings without
    // any completion record start at activation of this rule.
    public static (long Numerator,long Settled) Initial(BuildingRow b,IReadOnlyList<Interval> intervals,long now)
    {
        if(b.LegacyNumerator is long n && b.LegacyUpdated is long u)return (Math.Max(0,n),u);
        if(intervals.Count>0 && intervals[0].From!=long.MinValue)return (0,Math.Min(intervals[0].From,now));
        return (0,now);
    }

    // Producing intervals from job history. Construction time never produces;
    // upgrade time produces only if ProduceWhileUpgrading. The open interval uses
    // the persisted building level as final authority.
    public static List<Interval> Intervals(BuildingRow b,IEnumerable<JobEvent> history,bool whileUpgrading)
    {
        var result=new List<Interval>();
        if(b.State==3)return result;
        var events=history.OrderBy(e=>e.Start).ThenBy(e=>e.ToLevel).ToList();
        var upgrades=events.Where(e=>!e.Construction).ToList();
        long cursor;int level;
        if(events.LastOrDefault(e=>e.Construction) is { } built)
        {
            if(built.Completed is not long done)return result;
            cursor=done;level=1;upgrades=upgrades.Where(u=>u.Start>=built.Start).ToList();
        }
        else
        {
            cursor=b.BuildEnd is long end && b.State==1 ? end : long.MinValue;
            level=upgrades.Count>0?upgrades[0].FromLevel:b.Level;
        }
        foreach(var u in upgrades)
        {
            var pauseStart=whileUpgrading?(u.Completed??long.MaxValue):u.Start;
            if(pauseStart>cursor)result.Add(new(cursor,pauseStart,level));
            if(u.Completed is not long completed)return result;
            cursor=Math.Max(cursor,completed);level=u.ToLevel;
        }
        // Upgrading without a known job: no production until it completes.
        if(b.State==2)return result;
        result.Add(new(cursor,long.MaxValue,b.Level>=1?b.Level:level));
        return result;
    }

    public long Accrue(int type,long numerator,long settled,long now,IEnumerable<Interval> intervals)=>
        Accrue(type,numerator,settled,now,intervals,LocalProductionBuffTimeline.None);

    // Every producing interval is split at the buff window boundaries; each piece uses the
    // boosted rate and capacity of its bonus (stock above a lower capacity is kept, not cut).
    public long Accrue(int type,long numerator,long settled,long now,IEnumerable<Interval> intervals,LocalProductionBuffTimeline buffs)
    {
        var cuts=buffs.Boundaries.Where(t=>t>settled && t<now).Distinct().Order().ToArray();
        foreach(var i in intervals)
        {
            var from=Math.Max(i.From,settled);var to=Math.Min(i.To,now);
            if(to<=from || Rules.Terms(type,Math.Clamp(i.Level,1,Rules.MaxLevel)) is not { } t)continue;
            var start=from;
            foreach(var end in cuts.Where(c=>c>from && c<to).Append(to))
            {
                var buff=buffs.At(start);
                var rate=LocalResourceProductionRules.Boosted(t.PerHour,buff);
                var cap=checked(LocalResourceProductionRules.Boosted(t.Capacity,buff)*LocalResourceProductionRules.HourMs);
                var elapsed=end-start;start=end;
                if(numerator>=cap)continue;
                var room=cap-numerator;
                numerator=elapsed>=(room+rate-1)/rate?cap:numerator+elapsed*rate;
            }
        }
        return numerator;
    }
}

public sealed class LocalResourceProductionWire(VersionedProtocolAdapter protocol,LocalResourceProductionStore store)
{
    public bool Handles(string? api)=>api is "ApiProduceReq" or "ApiProducePeekReq" or "ApiProduceReapReq";

    private static (long Account,long Character) Owner(INativeGameStore? actor)
    {
        if(actor is not PostgresNativeGameStore pg || !long.TryParse(pg.AppUid,out var account) || account<=0 || pg.PlayerId<=1_000_000)
            throw new UnauthorizedAccessException("Authenticated production actor required");
        return (account,checked(pg.PlayerId-1_000_000));
    }
    private byte[] Error(VersionedProtocolAdapter.GatewayFrame request,int code)=>
        protocol.Frame("ApiCommAck",new Dictionary<string,object?>{["Api"]=request.ApiId,["Code"]=code});
    private static Dictionary<string,object?> Item(string id,int resource,long value)=>new()
    {["Id"]=id,["Res"]=new Dictionary<string,object?>{["Type"]=resource,["Value"]=value}};

    public byte[] Speed(IEnumerable<LocalResourceProductionView> views)
    {
        var list=views.ToArray();
        return protocol.Frame("ApiProduceSpeedNtf",new Dictionary<string,object?>
        {
            ["SpeedList"]=list.Select(v=>(object)Item(v.Building,v.Terms.ResourceType,v.WireSpeed)).ToArray(),
            ["GenList"]=list.Select(v=>(object)Item(v.Building,v.Terms.ResourceType,v.Amount)).ToArray()
        });
    }

    public byte[] Reply(VersionedProtocolAdapter.GatewayFrame request,INativeGameStore? actor)=>Reply(request,Owner(actor),out _);
    public byte[] Reply(VersionedProtocolAdapter.GatewayFrame request,INativeGameStore? actor,out string? reapLog)=>Reply(request,Owner(actor),out reapLog);
    public byte[] Reply(VersionedProtocolAdapter.GatewayFrame request,(long Account,long Character) owner)=>Reply(request,owner,out _);
    // core-100: one log text per reap (kind, building, harvested, rest, wallet) for the client test protocol.
    public static string Describe(LocalResourceProductionReap reap)=>string.Join("; ",reap.Items.Select(h=>
        $"{h.After.Terms.Kind} (building type {h.After.Type} level {h.After.Level}) +{h.Harvested}, rest {h.After.Amount}, {h.After.Terms.Kind} now {reap.Wallet.GetValueOrDefault(h.After.Terms.Kind)}"));

    public byte[] Reply(VersionedProtocolAdapter.GatewayFrame request,(long Account,long Character) owner,out string? reapLog)
    {
        reapLog=null;
        if(request.ApiName=="ApiProduceReq")return Speed(store.Snapshot(owner.Account,owner.Character));
        if(request.Fields?.GetValueOrDefault("Ids") is not IEnumerable raw || raw is string)return Error(request,4);
        var ids=raw.Cast<object?>().ToArray();
        if(ids.Length is <1 or >256 || ids.Any(v=>v is not string s || s.Length is 0 or >128))return Error(request,4);
        var wanted=ids.Cast<string>();
        if(request.ApiName=="ApiProducePeekReq")
            return protocol.Frame("ApiProducePeekAck",new Dictionary<string,object?>
            {["List"]=store.Peek(owner.Account,owner.Character,wanted).Select(v=>(object)Item(v.Building,v.Terms.ResourceType,v.Amount)).ToArray()});
        LocalResourceProductionReap reap;
        try{reap=store.Reap(owner.Account,owner.Character,wanted);}
        catch(ArgumentException){return Error(request,4);}
        reapLog=Describe(reap);
        // Original SetProduceRss consumes the remaining building stock, followed by the wallet.
        return protocol.Frame("ApiProduceReapAck",new Dictionary<string,object?>
            {["List"]=reap.Items.Select(h=>(object)Item(h.After.Building,h.After.Terms.ResourceType,h.After.Amount)).ToArray()})
            .Concat(protocol.Frame("ApiResourceNtf",new Dictionary<string,object?>
            {["Res"]=LocalResourceProductionRules.Wallet.Select(w=>(object)new Dictionary<string,object?>{["Type"]=w.Type,["Value"]=reap.Wallet[w.Kind]})
                .Concat(reap.Wallet.TryGetValue(LocalResourceProductionRules.AmberKind,out var amber)?[new Dictionary<string,object?>{["Type"]=LocalLostLandResources.Amber,["Value"]=amber}]:[]).ToArray()}))
            .ToArray();
    }

    // Outgoing building lists and Farm/Sawmill/Quarry/SilverMine BuildingInfo
    // frames get one current ApiProduceSpeedNtf: before the first such Info (the
    // client reads the speed while refreshing the level) or after the last list.
    // Any older production frame in the same stream is replaced.
    public byte[] Prepare(byte[] bytes,INativeGameStore? actor)
    {
        if(actor is not PostgresNativeGameStore || bytes.Length==0)return bytes;
        (long Account,long Character) owner;
        try{owner=Owner(actor);}catch(UnauthorizedAccessException){return bytes;}
        return Prepare(bytes,owner);
    }

    public byte[] Prepare(byte[] bytes,(long Account,long Character) owner)
    {
        var frames=new List<(string? Name,int Offset,int Length,bool Info,bool List)>();
        try
        {
            var at=0;
            while(at<bytes.Length)
            {
                if(!protocol.TryDecodeFrame(bytes.AsSpan(at),out var frame,out var consumed) || frame is null || consumed<=0)return bytes;
                var name=frame.ApiName;
                var info=name is "ApiNewBuildingAck" or "ApiUpgradeBuildingAck" or "ApiCompleteBuildingProgNtf" &&
                    frame.Fields?.GetValueOrDefault("Type") is int type && LocalResourceProductionRules.Types.ContainsKey(type);
                frames.Add((name,at,consumed,info,name is "ApiBuildingListNtf" or "ApiGetBuildingListAck"));
                at+=consumed;
            }
        }
        catch(Exception error) when(error is InvalidDataException or KeyNotFoundException or FormatException){return bytes;}
        var firstInfo=frames.FindIndex(f=>f.Info);var lastList=frames.FindLastIndex(f=>f.List);
        var hasSpeed=frames.Any(f=>f.Name=="ApiProduceSpeedNtf");
        // v2: a changed bonus (ApiBuffNtf of items, skins, research, VIP ...) is followed by the boosted speeds.
        var lastBuff=store.Rules.ApplyBuffs?frames.FindLastIndex(f=>f.Name=="ApiBuffNtf"):-1;
        if(firstInfo<0 && lastList<0 && lastBuff<0 && !hasSpeed)return bytes;
        var speed=Speed(store.Snapshot(owner.Account,owner.Character));
        var insertBefore=firstInfo>=0?firstInfo:lastList>=0?lastList+1:lastBuff>=0?lastBuff+1:frames.FindIndex(f=>f.Name=="ApiProduceSpeedNtf");
        using var output=new MemoryStream();
        for(var i=0;i<=frames.Count;i++)
        {
            if(i==insertBefore)output.Write(speed);
            if(i==frames.Count)break;
            if(frames[i].Name=="ApiProduceSpeedNtf")continue;
            output.Write(bytes,frames[i].Offset,frames[i].Length);
        }
        return output.ToArray();
    }
}
