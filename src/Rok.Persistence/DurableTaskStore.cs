using Npgsql;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Rok.Persistence;

public delegate void NativeTechniqueCompletionObserver(NpgsqlConnection db,NpgsqlTransaction tx,
    long character,long job,NativeBasisRules rules,long now);

// Character rows are always locked before job rows, matching gameplay writes.
// Deadlines, immutable rule revisions and outbox events survive process exits.
public sealed class DurableTaskStore : IDisposable
{
    private readonly NpgsqlDataSource _data;
    private readonly NativeTechniqueCompletionObserver? _techniqueCompletion;
    public DurableTaskStore(string connection,NativeTechniqueCompletionObserver? techniqueCompletion=null)
    {
        var config=new NpgsqlConnectionStringBuilder(connection);
        if(config.Host!="127.0.0.1" || string.IsNullOrWhiteSpace(config.Password))throw new ArgumentException("Authenticated local PostgreSQL required");
        _data=NpgsqlDataSource.Create(config.ToString());_techniqueCompletion=techniqueCompletion;
    }
    public void Dispose()=>_data.Dispose();
    public void Initialize(NativeBasisRules rules)
    {
        rules.Validate();using var db=_data.OpenConnection();using var tx=db.BeginTransaction();
        Scalar(db,tx,"SELECT pg_advisory_xact_lock(726510003)");
        // Revision4 belongs to owned role selection, revision5 to registration.
        // Earlier isolated building prototypes occupied4 before composition was
        // tested. Relocate only that exact marker, without rerunning its DDL or
        // changing any construction, deadline, resource or captured rule.
        using(var oldStream=typeof(DurableTaskStore).Assembly.GetManifestResourceStream("Rok.Persistence.Migrations.004_building_construction.sql")!)
        using(var oldReader=new StreamReader(oldStream))
        {
            var oldHash=Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(oldReader.ReadToEnd()))).ToLowerInvariant();
            if(Scalar(db,tx,"SELECT checksum FROM schema_revisions WHERE revision=4") as string==oldHash)
            {
                if(Scalar(db,tx,"SELECT EXISTS(SELECT 1 FROM schema_revisions WHERE revision=6) OR to_regclass('account_role_selections') IS NOT NULL OR to_regclass('native_character_registrations') IS NOT NULL") is true ||
                    Scalar(db,tx,"SELECT to_regclass('building_constructions') IS NOT NULL AND EXISTS(SELECT 1 FROM information_schema.columns WHERE table_schema='public' AND table_name='buildings' AND column_name='native_schema')") is not true)
                    throw new InvalidOperationException("Legacy building revision relocation conflicts with installed schema");
                Execute(db,tx,"UPDATE schema_revisions SET revision=6 WHERE revision=4 AND checksum=$1",oldHash);
            }
        }
        foreach(var (revision,name) in new[]{(2,"002_durable_tasks.sql"),(3,"003_march_motion.sql"),(6,"006_building_construction.sql")})
        {
            using var stream=typeof(DurableTaskStore).Assembly.GetManifestResourceStream("Rok.Persistence.Migrations."+name)!;
            using var reader=new StreamReader(stream);var sql=reader.ReadToEnd();
            var hash=Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sql))).ToLowerInvariant();
            var existing=Scalar(db,tx,"SELECT checksum FROM schema_revisions WHERE revision=$1",revision) as string;
            if(existing is null){Execute(db,tx,sql);Execute(db,tx,"INSERT INTO schema_revisions(revision,checksum) VALUES($1,$2)",revision,hash);}
            else if(existing!=hash)throw new InvalidOperationException("Installed durable schema changed; explicit new migration required");
        }
        EnsureRule(db,tx,rules);tx.Commit();
    }
    public static void EnsureRule(NpgsqlConnection db,NpgsqlTransaction tx,NativeBasisRules rules)
    {
        rules.Validate();Execute(db,tx,"INSERT INTO game_rule_snapshots VALUES($1,$2,$3::jsonb) ON CONFLICT(revision) DO NOTHING",rules.Revision,rules.Sha256,rules.Json);
        if(Scalar(db,tx,"SELECT checksum=$2 AND rules=$3::jsonb FROM game_rule_snapshots WHERE revision=$1",rules.Revision,rules.Sha256,rules.Json) is not true)
            throw new InvalidOperationException("A rule revision cannot be rewritten");
    }
    public static void Enqueue(NpgsqlConnection db,NpgsqlTransaction tx,long character,string key,string kind,long due,NativeBasisRules rules,object payload)
    {
        EnsureRule(db,tx,rules);
        Execute(db,tx,"INSERT INTO durable_jobs(character_id,job_key,kind,due_ms,rule_revision,payload) VALUES($1,$2,$3,$4,$5,$6::jsonb)",
            character,key,kind,due,rules.Revision,JsonSerializer.Serialize(payload,NativeBasisRules.JsonOptions));
    }
    // Import the accepted legacy prototype's open tasks, retaining their exact
    // deadlines. Completed history is not scheduled or credited a second time.
    public void Backfill(NativeBasisRules rules)
    {
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();
        Scalar(db,tx,"SELECT pg_advisory_xact_lock(726510004)");EnsureRule(db,tx,rules);
        Execute(db,tx,"""
            INSERT INTO durable_jobs(character_id,job_key,kind,due_ms,rule_revision,payload)
            SELECT m.character_id,'march:'||m.id,'march_return',m.returned_ms,$1,
              jsonb_build_object('marchId',m.id,'armyId',(SELECT min(id) FROM armies WHERE character_id=m.character_id),'count',m.unit_count)
            FROM marches m WHERE NOT m.completed
            ON CONFLICT(character_id,job_key) DO NOTHING
            """,rules.Revision);
        Execute(db,tx,"""
            INSERT INTO durable_jobs(character_id,job_key,kind,due_ms,rule_revision,payload)
            SELECT b.character_id,'farm:local-farm-1','farm_complete',b.build_end_ms,$1,jsonb_build_object('buildingId',b.id)
            FROM buildings b WHERE b.id='local-farm-1' AND b.build_end_ms IS NOT NULL AND coalesce(b.state,0)<>1
            ON CONFLICT(character_id,job_key) DO NOTHING
            """,rules.Revision);tx.Commit();
    }
    public int AdvanceDue(long now,int maxJobs=128,CancellationToken cancellation=default,Action? beforeCommit=null)
    {
        if(now<0 || maxJobs is <1 or >4096)throw new ArgumentOutOfRangeException();var done=0;
        while(done<maxJobs)
        {
            cancellation.ThrowIfCancellationRequested();using var db=_data.OpenConnection();using var tx=db.BeginTransaction();
            var selected=Scalar(db,tx,"""
                SELECT c.id FROM characters c WHERE EXISTS(SELECT 1 FROM durable_jobs j
                 WHERE j.character_id=c.id AND j.completed_ms IS NULL AND j.due_ms<=$1)
                ORDER BY c.id FOR UPDATE SKIP LOCKED LIMIT 1
                """,now);
            if(selected is not long character){tx.Commit();break;}
            long id;string kind,payload,ruleJson,ruleChecksum;
            using(var cmd=Cmd(db,tx,"""
                SELECT j.id,j.kind,j.payload::text,r.rules::text,r.checksum FROM durable_jobs j
                 JOIN game_rule_snapshots r ON r.revision=j.rule_revision
                 WHERE j.character_id=$1 AND j.completed_ms IS NULL AND j.due_ms<=$2
                 ORDER BY j.due_ms,j.id LIMIT 1 FOR UPDATE OF j
                """,character,now))
            using(var row=cmd.ExecuteReader())
            {if(!row.Read())throw new InvalidOperationException("Lost due job after owned lock");id=row.GetInt64(0);kind=row.GetString(1);payload=row.GetString(2);ruleJson=row.GetString(3);ruleChecksum=row.GetString(4);}
            var rules=JsonSerializer.Deserialize<NativeBasisRules>(ruleJson,NativeBasisRules.JsonOptions)??throw new InvalidDataException("Missing immutable job rules");rules.Validate();
            if(rules.Sha256!=ruleChecksum)throw new InvalidDataException("Stored immutable job rule checksum differs");
            using var job=JsonDocument.Parse(payload);object notification;
            if(kind=="march_return")notification=FinishMarch(db,tx,character,job.RootElement,rules,now);
            else if(kind=="farm_complete")notification=FinishFarm(db,tx,character,job.RootElement,rules,now);
            else if(kind=="building_upgrade")notification=BuildingTaskStore.Finish(db,tx,character,job.RootElement,rules,now);
            else if(kind=="technique_upgrade")
            {
                notification=ResearchTaskStore.Finish(db,tx,character,job.RootElement,rules,now);
                // Projection, peak and journal belong to the same completion
                // transaction. A failed observer rolls back the entire job.
                _techniqueCompletion?.Invoke(db,tx,character,id,rules,now);
            }
            else throw new InvalidDataException("Unsupported durable task kind");
            Execute(db,tx,"INSERT INTO native_outbox(character_id,job_id,kind,payload,created_ms) VALUES($1,$2,$3,$4::jsonb,$5)",character,id,kind,JsonSerializer.Serialize(notification,NativeBasisRules.JsonOptions),now);
            Execute(db,tx,"UPDATE durable_jobs SET completed_ms=$1 WHERE id=$2 AND completed_ms IS NULL",now,id);
            beforeCommit?.Invoke();cancellation.ThrowIfCancellationRequested();tx.Commit();done++;
        }
        return done;
    }
    private static object FinishMarch(NpgsqlConnection db,NpgsqlTransaction tx,long character,JsonElement job,NativeBasisRules rules,long now)
    {
        var march=job.GetProperty("marchId").GetInt64();var army=job.GetProperty("armyId").GetInt64();var count=job.GetProperty("count").GetInt64();
        if(count<1 || Execute(db,tx,"UPDATE marches SET completed=true WHERE character_id=$1 AND id=$2 AND NOT completed AND unit_count=$3 AND returned_ms<=$4",character,march,count,now)!=1)
            throw new InvalidOperationException("Durable march does not match its reserved state");
        if(Execute(db,tx,"UPDATE armies SET unit_count=unit_count+$1 WHERE character_id=$2 AND id=$3",count,character,army)!=1 ||
            Execute(db,tx,"UPDATE resources SET amount=amount+$1 WHERE character_id=$2 AND kind='food'",rules.March.FoodReward,character)!=1)
            throw new InvalidOperationException("Missing return army or reward account");
        Execute(db,tx,"UPDATE characters SET gathered=gathered+1 WHERE id=$1",character);
        Execute(db,tx,"INSERT INTO actions(character_id,kind,detail,created_at) VALUES($1,'native_world_gather',$2,$3)",character,$"march:{march},food:+{rules.March.FoodReward},unit1:+{count}",DateTimeOffset.FromUnixTimeMilliseconds(now));
        return new {marchId=march,foodTotal=(long)Scalar(db,tx,"SELECT amount FROM resources WHERE character_id=$1 AND kind='food'",character)!,
            unitCountTotal=(long)Scalar(db,tx,"SELECT unit_count FROM armies WHERE character_id=$1 AND id=$2",character,army)!,
            gatheredTotal=(long)Scalar(db,tx,"SELECT gathered FROM characters WHERE id=$1",character)!,ruleRevision=rules.Revision};
    }
    private static object FinishFarm(NpgsqlConnection db,NpgsqlTransaction tx,long character,JsonElement job,NativeBasisRules rules,long now)
    {
        var building=job.GetProperty("buildingId").GetString()!;
        if(Execute(db,tx,"UPDATE buildings SET state=1 WHERE character_id=$1 AND id=$2 AND kind='2' AND build_end_ms<=$3",character,building,now)!=1)
            throw new InvalidOperationException("Durable farm does not match its construction");
        Execute(db,tx,"INSERT INTO actions(character_id,kind,detail,created_at) VALUES($1,'native_farm_deadline',$2,$3)",character,building,DateTimeOffset.FromUnixTimeMilliseconds(now));
        return new{buildingId=building,completed=true,ruleRevision=rules.Revision};
    }
    public IReadOnlyList<StoredNotification> Pending(long account,long character,int limit=128)
    {
        if(limit is <1 or >1024)throw new ArgumentOutOfRangeException(nameof(limit));using var db=_data.OpenConnection();using var tx=db.BeginTransaction();Own(db,tx,account,character);
        using var cmd=Cmd(db,tx,"SELECT id,kind,payload::text FROM native_outbox WHERE character_id=$1 AND id>coalesce((SELECT last_acked_id FROM native_notification_cursors WHERE character_id=$1),0) ORDER BY id LIMIT $2",character,limit);
        var values=new List<StoredNotification>();using(var r=cmd.ExecuteReader()){while(r.Read())values.Add(new(r.GetInt64(0),r.GetString(1),r.GetString(2)));}tx.Commit();return values;
    }
    // Internal consumer acknowledgement. A successful TCP write is not proof
    // that the original client applied a notification; no native ack is assumed.
    public void Acknowledge(long account,long character,long notification)
    {
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();Own(db,tx,account,character);
        if(Scalar(db,tx,"SELECT EXISTS(SELECT 1 FROM native_outbox WHERE character_id=$1 AND id=$2)",character,notification) is not true)
            throw new UnauthorizedAccessException("Notification does not belong to this character");
        Execute(db,tx,"INSERT INTO native_notification_cursors VALUES($1,$2) ON CONFLICT(character_id) DO UPDATE SET last_acked_id=greatest(native_notification_cursors.last_acked_id,excluded.last_acked_id)",character,notification);tx.Commit();
    }
    private static void Own(NpgsqlConnection db,NpgsqlTransaction tx,long account,long character)
    {if(Scalar(db,tx,"SELECT id FROM characters WHERE id=$1 AND account_id=$2 FOR UPDATE",character,account) is not long)throw new UnauthorizedAccessException("Foreign durable character");}
    private static NpgsqlCommand Cmd(NpgsqlConnection db,NpgsqlTransaction tx,string sql,params object[] values)
    {var c=new NpgsqlCommand(sql,db,tx);foreach(var value in values)c.Parameters.AddWithValue(value);return c;}
    private static object? Scalar(NpgsqlConnection db,NpgsqlTransaction tx,string sql,params object[] values){using var c=Cmd(db,tx,sql,values);return c.ExecuteScalar();}
    private static int Execute(NpgsqlConnection db,NpgsqlTransaction tx,string sql,params object[] values){using var c=Cmd(db,tx,sql,values);return c.ExecuteNonQuery();}
}
public sealed record StoredNotification(long Id,string Kind,string Payload);
