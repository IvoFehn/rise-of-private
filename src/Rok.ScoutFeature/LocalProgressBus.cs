using System.Globalization;
using System.Text.RegularExpressions;
using Npgsql;

// E2 basis (docs/local-rules/events.md): a small durable progress bus. Events,
// achievements and battle pass read the same facts:
//   train      sub_type=unit id, level=tier, from_level=promotion source tier, amount=units
//   build      sub_type=building type, level=reached level, amount=1
//   research   sub_type=technique type, level=reached level, amount=1
//   collect    sub_type=resource type 1..4, amount=resources harvested in the city
//   gather     sub_type=resource type, amount=resources gathered on the map (API only; no producer yet)
//   gems_spent amount=gems
// Facts are unique per (source, source_key), so collecting or recording twice
// never counts twice. Training/building/research/harvest facts are collected
// read-only from the committed job tables of the existing stores (no change to
// their transactions); gem spending is recorded explicitly inside the spending
// transaction. Only facts at or after the bus installation time are counted.
public sealed record LocalProgressFact(long Id,long Character,string Kind,int SubType,int Level,int FromLevel,long Amount,long OccurredMs);

public sealed class LocalProgressBus : IDisposable
{
    public static readonly string[] Kinds=["train","build","research","collect","gather","gems_spent"];
    // Process-wide switch for in-transaction Record calls of other stores; off
    // unless the events feature (ROK_LOCAL_GAME_RULES) installed the bus.
    public static bool Enabled {get;private set;}
    public static LocalProgressBus? Current {get;set;}
    private readonly NpgsqlDataSource _data;
    private readonly IReadOnlyDictionary<int,int> _tiers;
    private readonly TimeProvider _clock;
    public long InstalledMs {get;private set;}

    public LocalProgressBus(string connection,IReadOnlyDictionary<int,int> unitTiers,TimeProvider? clock=null)
    {
        var c=new NpgsqlConnectionStringBuilder(connection);
        if(c.Host!="127.0.0.1" || c.Port!=15432 || string.IsNullOrWhiteSpace(c.Password) || !Regex.IsMatch(c.Database??"","^rok_dgwt_[a-f0-9]{32}$"))
            throw new ArgumentException("Owned authenticated loopback progress database required");
        _data=NpgsqlDataSource.Create(c.ToString());_tiers=unitTiers;_clock=clock??TimeProvider.System;
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();
        Install(db,tx,_clock.GetUtcNow().ToUnixTimeMilliseconds());
        InstalledMs=(long)LocalRewardGranter.Scalar(db,tx,"SELECT value FROM local_progress_meta WHERE key='installed_ms'")!;
        tx.Commit();
        Enabled=true;
    }
    public void Dispose()=>_data.Dispose();
    public static void Disable()=>Enabled=false;

    public static void Install(NpgsqlConnection db,NpgsqlTransaction tx,long nowMs)
    {
        LocalRewardGranter.Exec(db,tx,"SELECT pg_advisory_xact_lock(726519200)");
        LocalRewardGranter.Exec(db,tx,"""
            CREATE TABLE IF NOT EXISTS local_progress_meta(key text PRIMARY KEY,value bigint NOT NULL);
            CREATE TABLE IF NOT EXISTS local_progress_events(
             id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
             character_id bigint NOT NULL,
             kind text NOT NULL CHECK(kind IN ('train','build','research','collect','gather','gems_spent')),
             sub_type integer NOT NULL DEFAULT 0,level integer NOT NULL DEFAULT 0,from_level integer NOT NULL DEFAULT 0,
             amount bigint NOT NULL CHECK(amount>0),
             source text NOT NULL,source_key text NOT NULL,
             occurred_ms bigint NOT NULL,recorded_ms bigint NOT NULL,
             UNIQUE(source,source_key));
            CREATE INDEX IF NOT EXISTS local_progress_events_character ON local_progress_events(character_id,occurred_ms);
            """);
        LocalRewardGranter.Exec(db,tx,"INSERT INTO local_progress_meta(key,value) VALUES('installed_ms',$1) ON CONFLICT(key) DO NOTHING",nowMs);
    }

    // In-transaction record by another store (no-op while the bus is off).
    public static void Record(NpgsqlConnection db,NpgsqlTransaction tx,long character,string kind,long amount,string source,string key,
        int subType=0,int level=0,int fromLevel=0,long? occurredMs=null)
    {
        if(!Enabled || amount<=0)return;
        if(!Kinds.Contains(kind))throw new ArgumentException("Unknown progress kind");
        var now=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        LocalRewardGranter.Exec(db,tx,"""
            INSERT INTO local_progress_events(character_id,kind,sub_type,level,from_level,amount,source,source_key,occurred_ms,recorded_ms)
            VALUES($1,$2,$3,$4,$5,$6,$7,$8,$9,$10) ON CONFLICT(source,source_key) DO NOTHING
            """,character,kind,subType,level,fromLevel,amount,source,key,occurredMs??now,now);
    }
    // Same, for producers outside a transaction (e.g. a later gathering feature).
    public void Record(long character,string kind,long amount,string source,string key,int subType=0,int level=0)
    {
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();
        var was=Enabled;Enabled=true;
        try{Record(db,tx,character,kind,amount,source,key,subType,level);}finally{Enabled=was;}
        tx.Commit();
    }

    // Read-only import of committed facts from the existing job tables. Each
    // statement is idempotent (ON CONFLICT DO NOTHING); missing tables are skipped.
    public int Collect(long? character=null)
    {
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();
        bool Exists(string table)=>LocalRewardGranter.Scalar(db,tx,"SELECT to_regclass($1) IS NOT NULL","public."+table) is true;
        var now=_clock.GetUtcNow().ToUnixTimeMilliseconds();
        var units=_tiers.Keys.ToArray();var tiers=units.Select(u=>_tiers[u]).ToArray();
        object who=(object?)character??DBNull.Value;
        var inserted=0;
        int Run(string select)
        {
            using var c=new NpgsqlCommand("INSERT INTO local_progress_events(character_id,kind,sub_type,level,from_level,amount,source,source_key,occurred_ms,recorded_ms) "+
                select+" ON CONFLICT(source,source_key) DO NOTHING",db,tx);
            c.Parameters.Add(new NpgsqlParameter{Value=who,NpgsqlDbType=NpgsqlTypes.NpgsqlDbType.Bigint});
            c.Parameters.AddWithValue(InstalledMs);c.Parameters.AddWithValue(now);
            c.Parameters.AddWithValue(units);c.Parameters.AddWithValue(tiers);
            return c.ExecuteNonQuery();
        }
        const string Who="($1::bigint IS NULL OR j.character_id=$1)";
        const string Tier="coalesce((SELECT t FROM unnest($4::int[],$5::int[]) AS m(u,t) WHERE m.u={0}),1)";
        if(Exists("local_troop_training_jobs"))
            inserted+=Run($"SELECT j.character_id,'train',j.unit_id,{string.Format(CultureInfo.InvariantCulture,Tier,"j.unit_id")},CASE WHEN j.from_unit_id IS NULL THEN 0 ELSE {string.Format(CultureInfo.InvariantCulture,Tier,"j.from_unit_id")} END,j.unit_count,'local_troop_training_jobs',j.id::text,j.finished_ms,$3 FROM local_troop_training_jobs j WHERE {Who} AND j.state='claimed' AND j.finished_ms>=$2");
        if(Exists("native_training_v87_jobs"))
            inserted+=Run($"SELECT j.character_id,'train',j.unit_id,{string.Format(CultureInfo.InvariantCulture,Tier,"j.unit_id")},0,j.unit_count,'native_training_v87_jobs',j.id::text,j.claimed_ms,$3 FROM native_training_v87_jobs j WHERE {Who} AND j.state='claimed' AND j.claimed_ms>=$2 AND $4::int[] IS NOT NULL AND $5::int[] IS NOT NULL");
        foreach(var table in new[]{"native_construction_v231_jobs","native_resource_build_v319_jobs"})
            if(Exists(table))
                inserted+=Run($"SELECT j.character_id,'build',j.type,1,0,1,'{table}',j.id::text,j.completed_ms,$3 FROM {table} j WHERE {Who} AND j.state='completed' AND j.completed_ms>=$2 AND $4::int[] IS NOT NULL AND $5::int[] IS NOT NULL");
        if(Exists("native_city_upgrade_v286_jobs"))
            inserted+=Run($"SELECT j.character_id,'build',j.type,j.to_level,j.from_level,1,'native_city_upgrade_v286_jobs',j.id::text,j.completed_ms,$3 FROM native_city_upgrade_v286_jobs j WHERE {Who} AND j.state='completed' AND j.completed_ms>=$2 AND $4::int[] IS NOT NULL AND $5::int[] IS NOT NULL");
        if(Exists("native_hospital_upgrade_v264_jobs"))
            inserted+=Run($"SELECT j.character_id,'build',14,j.to_level,j.from_level,1,'native_hospital_upgrade_v264_jobs',j.id::text,j.completed_ms,$3 FROM native_hospital_upgrade_v264_jobs j WHERE {Who} AND j.state='completed' AND j.completed_ms>=$2 AND $4::int[] IS NOT NULL AND $5::int[] IS NOT NULL");
        if(Exists("technique_researches"))
            inserted+=Run($"SELECT j.character_id,'research',j.type,j.to_level,j.from_level,1,'technique_researches',j.id::text,j.completed_ms,$3 FROM technique_researches j WHERE {Who} AND j.completed_ms IS NOT NULL AND j.completed_ms>=$2 AND $4::int[] IS NOT NULL AND $5::int[] IS NOT NULL");
        if(Exists("local_resource_production_v1_reaps"))
            inserted+=Run($"SELECT j.character_id,'collect',CASE j.kind WHEN 'food' THEN 1 WHEN 'wood' THEN 2 WHEN 'stone' THEN 3 WHEN 'gold' THEN 4 ELSE 0 END,0,0,j.amount,'local_resource_production_v1_reaps',j.id::text,j.reaped_ms,$3 FROM local_resource_production_v1_reaps j WHERE {Who} AND j.reaped_ms>=$2 AND $4::int[] IS NOT NULL AND $5::int[] IS NOT NULL");
        // Integration wave2: map gathering of local marches (credited loads per resource type 1-5).
        if(Exists("local_marches"))
            inserted+=Run($"SELECT j.character_id,'gather',j.res_type,j.res_level,0,j.carried,'local_marches',j.id::text,j.credited_ms,$3 FROM local_marches j WHERE {Who} AND j.purpose='gather' AND j.credited_ms IS NOT NULL AND j.carried>0 AND j.credited_ms>=$2 AND $4::int[] IS NOT NULL AND $5::int[] IS NOT NULL");
        tx.Commit();
        return inserted;
    }

    // Facts of all (or one) characters in [fromMs, toMs).
    public LocalProgressFact[] Facts(long fromMs,long toMs,long? character=null,IReadOnlyCollection<string>? kinds=null)
    {
        using var db=_data.OpenConnection();
        using var c=LocalRewardGranter.Cmd(db,null,"""
            SELECT id,character_id,kind,sub_type,level,from_level,amount,occurred_ms FROM local_progress_events
            WHERE occurred_ms>=$1 AND occurred_ms<$2 AND ($3::bigint IS NULL OR character_id=$3) AND ($4::text[] IS NULL OR kind=ANY($4)) ORDER BY id
            """,fromMs,toMs,(object?)character??DBNull.Value,(object?)kinds?.ToArray()??DBNull.Value);
        c.Parameters[2].NpgsqlDbType=NpgsqlTypes.NpgsqlDbType.Bigint;
        c.Parameters[3].NpgsqlDbType=NpgsqlTypes.NpgsqlDbType.Array|NpgsqlTypes.NpgsqlDbType.Text;
        using var r=c.ExecuteReader();var list=new List<LocalProgressFact>();
        while(r.Read())list.Add(new(r.GetInt64(0),r.GetInt64(1),r.GetString(2),r.GetInt32(3),r.GetInt32(4),r.GetInt32(5),r.GetInt64(6),r.GetInt64(7)));
        return list.ToArray();
    }
    public long LastId()
    {
        using var db=_data.OpenConnection();
        return (long)LocalRewardGranter.Scalar(db,null,"SELECT coalesce(max(id),0)::bigint FROM local_progress_events")!;
    }

    // Original training_Training (schema 0): unit Id -> Tier.
    public static Dictionary<int,int> UnitTiers(IEnumerable<Dictionary<string,System.Text.Json.JsonElement>> trainingRows)=>
        trainingRows.Where(r=>r["Schema"].GetInt64()==0).GroupBy(r=>r["Id"].GetInt32()).ToDictionary(g=>g.Key,g=>g.First()["Tier"].GetInt32());
}
