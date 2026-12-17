using Npgsql;

// Small progress event journal (local-progress-journal-v1) for counters that are
// not a current database state (collected, trained, speedups used, login days).
// One row per source fact; the source key makes every Record idempotent.
// Producers call Record (ILocalProgressSink) or are imported from durable
// tables of other features (Import). Consumers only use Sum/Count. The shared
// progress bus of feature/events can later implement ILocalProgressSink or feed
// Record without changing achievements or battle pass.
public sealed record LocalProgressEvent(long Character,string Kind,int Sub,long Amount,string Source,long AtMs);
public interface ILocalProgressSink{bool Record(LocalProgressEvent e);}

public static class LocalProgressKinds
{
    public const string LoginDay="login-day";          // Sub 0, Amount 1, Source login:<yyyy-MM-dd>
    public const string CollectResource="collect-res";  // Sub resource 1 food,2 wood,3 stone,4 gold
    public const string GatherResource="gather-res";    // Sub resource 1..4 (world map, not yet produced)
    public const string TrainUnits="train-units";       // Sub training_Training.Type 1 inf,2 cav,3 archer,4 siege
    public const string SpeedupSeconds="speedup-sec";   // Sub 1 building
    public const string BarbarianKill="barbarian-kill"; // Sub 1 troops, 2 forts, 6 holy site guardians
    public const string KillUnits="kill-units";
    public const string HealUnits="heal-units";
    public const string TavernChest="tavern-chest";     // Sub 1 silver, 2 gold
    public const string CommanderRecruit="commander-recruit"; // Sub rarity
    public const string DailyActivity="daily-activity";
    public const string Scout="scout";
    public const string Teleport="teleport";
    public const string VisitVillage="village-visit";       // local-world-discovery-v1 (achievement CT 48)
    public const string InvestigateCave="cave-investigate";  // local-world-discovery-v1 (achievement CT 49)
}

public sealed class LocalProgressJournal(NpgsqlDataSource data,IReadOnlyDictionary<int,int> unitTypes,TimeProvider clock):ILocalProgressSink
{
    public const string Revision="local-progress-journal-v1";
    internal const string Schema="""
        CREATE TABLE IF NOT EXISTS local_progress_v1_events(
         id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
         character_id bigint NOT NULL REFERENCES characters(id),
         kind text NOT NULL CHECK(kind ~ '^[a-z][a-z0-9-]{1,39}$'),
         sub integer NOT NULL DEFAULT 0,amount bigint NOT NULL CHECK(amount>0),
         source text NOT NULL CHECK(length(source) BETWEEN 1 AND 200),
         at_ms bigint NOT NULL,created_ms bigint NOT NULL,UNIQUE(character_id,source));
        CREATE INDEX IF NOT EXISTS local_progress_v1_events_kind ON local_progress_v1_events(character_id,kind,at_ms);
        """;

    public bool Record(LocalProgressEvent e)
    {
        using var db=data.OpenConnection();
        return Record(db,null,e);
    }
    public bool Record(NpgsqlConnection db,NpgsqlTransaction? tx,LocalProgressEvent e)
    {
        if(e.Amount<=0)return false;
        using var c=new NpgsqlCommand("INSERT INTO local_progress_v1_events(character_id,kind,sub,amount,source,at_ms,created_ms) VALUES($1,$2,$3,$4,$5,$6,$7) ON CONFLICT(character_id,source) DO NOTHING",db,tx);
        foreach(var v in new object[]{e.Character,e.Kind,e.Sub,e.Amount,e.Source,e.AtMs,clock.GetUtcNow().ToUnixTimeMilliseconds()})c.Parameters.AddWithValue(v);
        return c.ExecuteNonQuery()==1;
    }
    public void RecordLogin(long character)
    {
        var now=clock.GetUtcNow();
        Record(new(character,LocalProgressKinds.LoginDay,0,1,"login:"+now.ToString("yyyy-MM-dd",System.Globalization.CultureInfo.InvariantCulture),now.ToUnixTimeMilliseconds()));
    }

    // Imports committed facts of other features exactly once (source keys).
    // Missing tables (feature never enabled) are skipped.
    public void Import(long character)
    {
        using var db=data.OpenConnection();using var tx=db.BeginTransaction();
        var now=clock.GetUtcNow().ToUnixTimeMilliseconds();
        bool Exists(string table){using var c=new NpgsqlCommand("SELECT to_regclass($1) IS NOT NULL",db,tx);c.Parameters.AddWithValue("public."+table);return c.ExecuteScalar() is true;}
        void Run(string sql,params object[] args)
        {
            using var c=new NpgsqlCommand(sql,db,tx);c.Parameters.AddWithValue(character);c.Parameters.AddWithValue(now);
            foreach(var a in args)c.Parameters.AddWithValue(a);c.ExecuteNonQuery();
        }
        const string Insert="INSERT INTO local_progress_v1_events(character_id,kind,sub,amount,source,at_ms,created_ms) ";
        if(Exists("local_resource_production_v1_reaps"))
            Run(Insert+"""
                SELECT character_id,'collect-res',CASE kind WHEN 'food' THEN 1 WHEN 'wood' THEN 2 WHEN 'stone' THEN 3 WHEN 'gold' THEN 4 ELSE 0 END,
                amount,'reap:'||id,reaped_ms,$2 FROM local_resource_production_v1_reaps WHERE character_id=$1
                ON CONFLICT(character_id,source) DO NOTHING
                """);
        var ids=unitTypes.Keys.Order().ToArray();var types=ids.Select(i=>unitTypes[i]).ToArray();
        // New units only; promotions (from_unit_id) are upgrades, not training.
        if(Exists("local_troop_training_jobs"))
            Run(Insert+"""
                SELECT j.character_id,'train-units',coalesce(u.t,0),j.unit_count,'local-train:'||j.id,coalesce(j.finished_ms,j.due_ms),$2
                FROM local_troop_training_jobs j LEFT JOIN unnest($3::int[],$4::int[]) u(id,t) ON u.id=j.unit_id
                WHERE j.character_id=$1 AND j.state='claimed' AND j.from_unit_id IS NULL
                ON CONFLICT(character_id,source) DO NOTHING
                """,ids,types);
        if(Exists("native_training_v87_jobs"))
            Run(Insert+"""
                SELECT j.character_id,'train-units',coalesce(u.t,0),j.unit_count,'native-train:'||j.id,j.claimed_ms,$2
                FROM native_training_v87_jobs j LEFT JOIN unnest($3::int[],$4::int[]) u(id,t) ON u.id=j.unit_id
                WHERE j.character_id=$1 AND j.state='claimed'
                ON CONFLICT(character_id,source) DO NOTHING
                """,ids,types);
        // feature/battlepass-materials: world-map facts of local-marches-v1/local-combat-v1/local-pvp-v1 and local-quests-v1.
        // Barbarians defeated (sub 1 troops; sub 2 forts = won fort battles of the attacker).
        if(Exists("local_combat_battles"))
            Run(Insert+"""
                SELECT character_id,'barbarian-kill',1,1,'barbarian:'||id,end_ms,$2 FROM local_combat_battles
                WHERE character_id=$1 AND state='won' ON CONFLICT(character_id,source) DO NOTHING
                """);
        if(Exists("local_pvp_battles"))
            Run(Insert+"""
                SELECT attacker_character,'barbarian-kill',2,1,'fort:'||id,end_ms,$2 FROM local_pvp_battles
                WHERE attacker_character=$1 AND kind='fort' AND state='won' ON CONFLICT(character_id,source) DO NOTHING
                """);
        // local-world-discovery-v1: visited villages, investigated caves, successful scout reports (CT 48/49/43).
        if(Exists("local_discovery_done"))
            Run(Insert+"""
                SELECT character_id,CASE kind WHEN 11 THEN 'village-visit' ELSE 'cave-investigate' END,0,1,'discovery:'||kind||':'||point_id,done_ms,$2
                FROM local_discovery_done WHERE character_id=$1 ON CONFLICT(character_id,source) DO NOTHING
                """);
        if(Exists("local_scout_reports"))
            Run(Insert+"""
                SELECT character_id,'scout',0,1,'scout-report:'||id,arrived_ms,$2 FROM local_scout_reports
                WHERE character_id=$1 AND code=1 ON CONFLICT(character_id,source) DO NOTHING
                """);
        // Resources gathered on the map: carried home and credited (sub = resource 1..4).
        if(Exists("local_marches"))
            Run(Insert+"""
                SELECT character_id,'gather-res',res_type,carried,'gather:'||id,credited_ms,$2 FROM local_marches
                WHERE character_id=$1 AND purpose='gather' AND credited_ms IS NOT NULL AND carried>0 ON CONFLICT(character_id,source) DO NOTHING
                """);
        // Daily activity: activity points of claimed daily objectives (quests_DailyQuest.Score).
        if(Exists("local_quest_claims"))
            Run(Insert+"""
                SELECT character_id,'daily-activity',0,score,'daily-quest:'||quest_id||':'||period,claimed_ms,$2 FROM local_quest_claims
                WHERE character_id=$1 AND quest_kind=3 AND score>0 ON CONFLICT(character_id,source) DO NOTHING
                """);
        // Building speedup items: the captured reduction of each committed use.
        Run(Insert+"""
            SELECT character_id,'speedup-sec',1,((command->'Terms'->>'ReductionMs')::bigint)/1000,'speedup:'||operation_key,(command->>'CommittedMs')::bigint,$2
            FROM native_item_continuations WHERE character_id=$1 AND command->>'Kind' IN ($3,$4)
            AND ((command->'Terms'->>'ReductionMs')::bigint)>=1000
            ON CONFLICT(character_id,source) DO NOTHING
            """,NativeBuildingSpeedups.UseKind,NativeBuildingSpeedups.CompletionKind);
        tx.Commit();
    }

    // Sum of a counter in [from,to); sub null = every sub value.
    public long Sum(NpgsqlConnection db,NpgsqlTransaction? tx,long character,string kind,int? sub,long fromMs=long.MinValue,long toMs=long.MaxValue)
    {
        using var c=new NpgsqlCommand("SELECT coalesce(sum(amount),0)::bigint FROM local_progress_v1_events WHERE character_id=$1 AND kind=$2 AND ($3::int IS NULL OR sub=$3) AND at_ms>=$4 AND at_ms<$5",db,tx);
        c.Parameters.AddWithValue(character);c.Parameters.AddWithValue(kind);
        c.Parameters.Add(new NpgsqlParameter{Value=(object?)sub??DBNull.Value,NpgsqlDbType=NpgsqlTypes.NpgsqlDbType.Integer});
        c.Parameters.AddWithValue(fromMs);c.Parameters.AddWithValue(toMs);
        return (long)c.ExecuteScalar()!;
    }
}
