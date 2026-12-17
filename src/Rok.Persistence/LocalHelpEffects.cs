using System.Collections.Concurrent;
using Npgsql;

namespace Rok.Persistence;

// Own rule local-alliance-v1 (docs/local-rules/alliance.md): durable record of
// every time reduction granted by an alliance help. Job stores add the sum to
// their captured deadline; the captured original terms stay unchanged. The
// table only exists after the alliance help switch was enabled once; without
// it every reduction is 0, so stores without the switch behave as before.
public static class LocalHelpEffects
{
    public const string City="city",Construction="construction",Research="research",Resource="resource",Healing="healing";
    private static readonly ConcurrentDictionary<string,bool> Installed=new(StringComparer.Ordinal);

    public static void Install(NpgsqlConnection db,NpgsqlTransaction tx)
    {
        Exec(db,tx,"""
            CREATE TABLE IF NOT EXISTS local_alliance_help_effects(
             id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
             job_kind text NOT NULL CHECK(job_kind IN ('city','construction','research','resource','healing')),
             job_id bigint NOT NULL,character_id bigint NOT NULL REFERENCES characters(id),
             request_id bigint NOT NULL,helper_id bigint NOT NULL REFERENCES characters(id),
             reduction_ms bigint NOT NULL CHECK(reduction_ms>0),
             before_due bigint NOT NULL,after_due bigint NOT NULL CHECK(after_due=before_due-reduction_ms),
             item_revision bigint NOT NULL CHECK(item_revision>=0),committed_ms bigint NOT NULL,
             rule_revision text NOT NULL,UNIQUE(request_id,helper_id));
            CREATE INDEX IF NOT EXISTS local_alliance_help_effects_job ON local_alliance_help_effects(job_kind,job_id);
            ALTER TABLE local_alliance_help_effects DROP CONSTRAINT IF EXISTS local_alliance_help_effects_job_kind_check;
            ALTER TABLE local_alliance_help_effects ADD CONSTRAINT local_alliance_help_effects_job_kind_check
             CHECK(job_kind IN ('city','construction','research','resource','healing'));
            """);
        Installed[db.Database]=true;
    }

    private static bool Present(NpgsqlConnection db,NpgsqlTransaction? tx)
    {
        if(Installed.TryGetValue(db.Database,out var known) && known)return true;
        using var c=new NpgsqlCommand("SELECT to_regclass('public.local_alliance_help_effects') IS NOT NULL",db,tx);
        var present=c.ExecuteScalar() is true;
        if(present)Installed[db.Database]=true;
        return present;
    }

    // Sum of all help reductions of one job (0 when the table is absent).
    public static long Reduction(NpgsqlConnection db,NpgsqlTransaction? tx,string kind,long job)
    {
        if(!Present(db,tx))return 0;
        using var c=new NpgsqlCommand("SELECT coalesce(sum(reduction_ms),0)::bigint FROM local_alliance_help_effects WHERE job_kind=$1 AND job_id=$2",db,tx);
        c.Parameters.AddWithValue(kind);c.Parameters.AddWithValue(job);
        return (long)c.ExecuteScalar()!;
    }

    public static bool Possible(NpgsqlConnection db)=>Present(db,null);

    // Active jobs of a fixed job table whose helped deadline is due although
    // the captured due_ms is not. Table names are internal constants only.
    public static List<(long Account,long Character,long Id)> HelpedDue(NpgsqlConnection db,string kind,long now)
    {
        var result=new List<(long,long,long)>();
        if(!Present(db,null))return result;
        var (table,state)=kind switch
        {
            City=>("native_city_upgrade_v286_jobs","upgrading"),
            Construction=>("native_construction_v231_jobs","building"),
            Resource=>("native_resource_build_v319_jobs","building"),
            _=>throw new ArgumentException("Unknown helped job kind")
        };
        using var c=new NpgsqlCommand($"""
            SELECT j.account_id,j.character_id,j.id FROM {table} j
            JOIN (SELECT job_id,sum(reduction_ms) AS r FROM local_alliance_help_effects WHERE job_kind=$1 GROUP BY job_id) h ON h.job_id=j.id
            WHERE j.state=$2 AND j.due_ms-h.r<=$3 ORDER BY j.id
            """,db);
        c.Parameters.AddWithValue(kind);c.Parameters.AddWithValue(state);c.Parameters.AddWithValue(now);
        using var r=c.ExecuteReader();while(r.Read())result.Add((r.GetInt64(0),r.GetInt64(1),r.GetInt64(2)));
        return result;
    }

    // Helps recorded while the character's item continuation revision was in
    // [fromRevision,toRevision]; used to replay speedup deadline chains.
    public static long ReductionBetweenRevisions(NpgsqlConnection db,NpgsqlTransaction? tx,string kind,long job,long fromRevision,long toRevision)
    {
        if(!Present(db,tx))return 0;
        using var c=new NpgsqlCommand("SELECT coalesce(sum(reduction_ms),0)::bigint FROM local_alliance_help_effects WHERE job_kind=$1 AND job_id=$2 AND item_revision>=$3 AND item_revision<=$4",db,tx);
        c.Parameters.AddWithValue(kind);c.Parameters.AddWithValue(job);c.Parameters.AddWithValue(fromRevision);c.Parameters.AddWithValue(toRevision);
        return (long)c.ExecuteScalar()!;
    }

    private static void Exec(NpgsqlConnection db,NpgsqlTransaction tx,string sql)
    {using var c=new NpgsqlCommand(sql,db,tx);c.ExecuteNonQuery();}
}
