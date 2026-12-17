using Npgsql;
using System.Text.Json;

namespace Rok.TrainingV105;

public sealed record NativeTrainingCancellationEvent(TrainingJob Job,long FoodRefund,long WoodRefund,string PolicyRevision,long CancelledMs);

// Separate adapter preserves TrainingStore/TrainingJob CLR and frozen intents.
public sealed class NativeTrainingCancellationStore : IDisposable
{
    private readonly NpgsqlDataSource _data;
    private readonly NativeTrainingCancellationPolicy _policy;
    private readonly TimeProvider _clock;
    private readonly Action<NpgsqlConnection,NpgsqlTransaction,TrainingJob>? _beforeCommit;
    private const string Columns="id,account_id,character_id,building_id,unit_id,unit_count,start_ms,due_ms,total_ms,state,rule_revision,rule_json::text,cancelled_ms";
    public NativeTrainingCancellationStore(string connection,NativeTrainingCancellationPolicy policy,TimeProvider? clock=null,
        Action<NpgsqlConnection,NpgsqlTransaction,TrainingJob>? beforeCommit=null,NativeTrainingCountMigrationAdmission? countAdmission=null)
    {
        var c=new NpgsqlConnectionStringBuilder(connection);
        if(c.Host!="127.0.0.1" || c.Port!=15432 || string.IsNullOrEmpty(c.Password) || !System.Text.RegularExpressions.Regex.IsMatch(c.Database??"","^rok_dgwt_[a-f0-9]{32}$"))
            throw new ArgumentException("Owned authenticated loopback PostgreSQL required.");
        _policy=policy??throw new ArgumentNullException(nameof(policy));_clock=clock??TimeProvider.System;_beforeCommit=beforeCommit;
        _data=NpgsqlDataSource.Create(connection);
        try
        {
            using var db=_data.OpenConnection();using var tx=db.BeginTransaction();
            Exec(db,tx,"SET LOCAL search_path=pg_catalog,public; LOCK TABLE public.native_training_v87_jobs,public.native_training_v87_outbox IN ACCESS EXCLUSIVE MODE");
            var installed=Scalar(db,tx,"SELECT EXISTS(SELECT 1 FROM pg_catalog.pg_attribute WHERE attrelid='public.native_training_v87_jobs'::regclass AND attname='cancelled_ms' AND NOT attisdropped)") is true;
            NativeTrainingCancellationPolicySchema.Verify(db,tx,installed,countAdmission);
            if(!installed)
            {
                // Names and complete old shapes above are authenticated BEFORE
                // removing these two checks; all changes roll back on any failure.
                Exec(db,tx,"""
                    ALTER TABLE public.native_training_v87_jobs ADD COLUMN cancelled_ms bigint NULL;
                    ALTER TABLE public.native_training_v87_jobs DROP CONSTRAINT native_training_v87_jobs_state_check;
                    ALTER TABLE public.native_training_v87_jobs ADD CONSTRAINT native_training_v87_jobs_state_check CHECK(state IN ('queued','ready','claimed','cancelled'));
                    ALTER TABLE public.native_training_v87_jobs ADD CONSTRAINT native_training_cancellation_v1 CHECK((state='cancelled')=(cancelled_ms IS NOT NULL));
                    ALTER TABLE public.native_training_v87_outbox DROP CONSTRAINT native_training_v87_outbox_kind_check;
                    ALTER TABLE public.native_training_v87_outbox ADD CONSTRAINT native_training_v87_outbox_kind_check CHECK(kind IN ('begin','ready','claim','cancel'));
                    """);
                NativeTrainingCancellationPolicySchema.Verify(db,tx,true,countAdmission);
            }
            tx.Commit();
        }
        catch{_data.Dispose();throw;}
    }
    private static NpgsqlCommand Cmd(NpgsqlConnection db,NpgsqlTransaction tx,string sql,params object[] values)
    {var cmd=new NpgsqlCommand(sql,db,tx);foreach(var value in values)cmd.Parameters.Add(new NpgsqlParameter{Value=value});return cmd;}
    private static int Exec(NpgsqlConnection db,NpgsqlTransaction tx,string sql,params object[] values)
    {using var c=Cmd(db,tx,sql,values);return c.ExecuteNonQuery();}
    private static object? Scalar(NpgsqlConnection db,NpgsqlTransaction tx,string sql,params object[] values)
    {using var c=Cmd(db,tx,sql,values);return c.ExecuteScalar();}
    private static (TrainingJob Job,long? Cancelled) Read(NpgsqlDataReader r)
    =>(new(r.GetInt64(0),r.GetInt64(1),r.GetInt64(2),r.GetString(3),r.GetInt32(4),r.GetInt64(5),r.GetInt64(6),r.GetInt64(7),r.GetInt64(8),r.GetString(9),r.GetString(10),r.GetString(11)),r.IsDBNull(12)?null:r.GetInt64(12));
    public TrainingResult Cancel(long account,long character,string building)
    {
        if(string.IsNullOrEmpty(building) || building.Length>128)return new(false,"invalid-building",null);
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();
        // Same character -> owned building -> job order as Begin. The shared
        // character lock also serializes Claim/AdvanceDue and resource writers.
        if(Scalar(db,tx,"SELECT id FROM public.characters WHERE id=$1 AND account_id=$2 FOR UPDATE",character,account) is not long)
            throw new UnauthorizedAccessException("Cancellation owner mismatch.");
        if(Scalar(db,tx,"SELECT id FROM public.buildings WHERE character_id=$1 AND id=$2 FOR UPDATE",character,building) is not string)
            return new(false,"owned-training-building-required",null);
        (TrainingJob Job,long? Cancelled)? row=null;
        using(var cmd=Cmd(db,tx,$"SELECT {Columns} FROM public.native_training_v87_jobs WHERE character_id=$1 AND building_id=$2 ORDER BY id DESC LIMIT 1 FOR UPDATE",character,building))
        using(var r=cmd.ExecuteReader())if(r.Read())row=Read(r);
        if(row is null)return new(false,"no-training",null);
        var job=row.Value.Job;var cancelled=row.Value.Cancelled;
        var pending=job.State=="cancelled"?job with{State="queued"}:job;
        if(!_policy.TryRefund(pending,account,character,building,out var food,out var wood))return new(false,"invalid-pending-training",null);
        if(job.State=="cancelled")
        {
            if(cancelled is not { } stamp || stamp<job.Start || stamp>=job.Due || !VerifyReplay(db,tx,job,stamp,food,wood))
                return new(false,"invalid-cancelled-training",null);
            tx.Commit();return new(true,"cancel-replayed",job,true);
        }
        var now=_clock.GetUtcNow().ToUnixTimeMilliseconds();
        if(job.State!="queued" || cancelled is not null || now<job.Start || now>=job.Due)return new(false,"training-not-cancellable",job);
        // Positive even frozen normal debit only; no bonus/discount/rounding rule.
        if(Exec(db,tx,"UPDATE public.resources SET amount=amount+$3 WHERE character_id=$1 AND kind=$2",character,"food",food)!=1 ||
           Exec(db,tx,"UPDATE public.resources SET amount=amount+$3 WHERE character_id=$1 AND kind=$2",character,"wood",wood)!=1)
            throw new InvalidDataException("Exact owned refund resources required.");
        if(Exec(db,tx,"UPDATE public.native_training_v87_jobs SET state='cancelled',cancelled_ms=$2 WHERE id=$1 AND state='queued' AND cancelled_ms IS NULL AND start_ms<=$2 AND due_ms>$2",job.Id,now)!=1)
            throw new InvalidDataException("Cancellation state conflict.");
        job=job with{State="cancelled"};
        var payload=JsonSerializer.Serialize(new NativeTrainingCancellationEvent(job,food,wood,NativeTrainingCancellationPolicy.Revision,now));
        Exec(db,tx,"INSERT INTO public.native_training_v87_outbox(job_id,account_id,character_id,kind,created_ms,payload) VALUES($1,$2,$3,'cancel',$4,$5::jsonb)",job.Id,account,character,now,payload);
        _beforeCommit?.Invoke(db,tx,job);tx.Commit();return new(true,"cancelled",job);
    }
    private static bool VerifyReplay(NpgsqlConnection db,NpgsqlTransaction tx,TrainingJob job,long stamp,long food,long wood)
    {
        using var cmd=Cmd(db,tx,"SELECT account_id,character_id,created_ms,payload::text FROM public.native_training_v87_outbox WHERE job_id=$1 AND kind='cancel'",job.Id);
        using var r=cmd.ExecuteReader();if(!r.Read() || r.GetInt64(0)!=job.Account || r.GetInt64(1)!=job.Character || r.GetInt64(2)!=stamp)return false;
        var raw=r.GetString(3);if(r.Read())return false;
        try
        {
            using var doc=JsonDocument.Parse(raw);var props=doc.RootElement.EnumerateObject().ToArray();
            if(props.Length!=5 || !props.Select(p=>p.Name).Order().SequenceEqual(new[]{"Job","FoodRefund","WoodRefund","PolicyRevision","CancelledMs"}.Order()))return false;
            var e=JsonSerializer.Deserialize<NativeTrainingCancellationEvent>(raw);
            return e is not null && e.Job==job && e.FoodRefund==food && e.WoodRefund==wood && e.PolicyRevision==NativeTrainingCancellationPolicy.Revision && e.CancelledMs==stamp;
        }
        catch(Exception e) when(e is JsonException or InvalidOperationException or NotSupportedException){return false;}
    }
    public void Dispose()=>_data.Dispose();
}
