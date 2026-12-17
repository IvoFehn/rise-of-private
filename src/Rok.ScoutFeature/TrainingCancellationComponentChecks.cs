using Npgsql;
using Rok.ProtocolInputs;
using Rok.TrainingV105;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

// Executed only by the coordinator against a disposable authenticated component
// clone. Fixture edits and synthetic time here are never native-client evidence.
public static class TrainingCancellationComponentChecks
{
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Current = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Current;
    }
    private sealed class Rollback : Exception { }
    private sealed record State(Dictionary<string,string> Tables, Dictionary<string,string> Sequences, string Schema);
    private static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
    private static string Identifier(string value) => "\"" + value.Replace("\"", "\"\"") + "\"";

    public static int Run(VerifiedNativeProtocolInput input, RecoveredNativeRules original,
        string cloneReceipt, NativeTrainingCancellationPolicy policy)
    {
        // This checks matching loopback database, purpose, separate parent and
        // the exact parent receipt hash before the first SQL or fixture write.
        TrainingComponentChecks.ValidateRecoveryTarget(cloneReceipt);
        ArgumentNullException.ThrowIfNull(input); ArgumentNullException.ThrowIfNull(original); ArgumentNullException.ThrowIfNull(policy);
        var outputPath = Path.GetFullPath(Environment.GetEnvironmentVariable("ROK_TRAINING_CANCEL_COMPONENT_OUTPUT") ?? throw new InvalidDataException("Exclusive component output path required"));
        if (File.Exists(outputPath) || !Directory.Exists(Path.GetDirectoryName(outputPath))) throw new InvalidDataException("Fresh component output in an existing owned directory required");
        var checks = new List<string>(); var stages = new List<object>();
        var clock = new Clock();
        void Need(bool value, string why)
        { if (!value) throw new InvalidDataException(why); checks.Add(why); }
        Need(original.Training.Select(r => r.UnitId).Order().SequenceEqual(new[] { 1, 2, 3, 4 }), "All four verified original normal T1 rules supplied");
        var connection = Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION")!;
        var admission = NativeTrainingCountMigrationAdmission.FromCoordinatorPins(
            Environment.GetEnvironmentVariable("ROK_TRAINING_COUNT_DDL") ?? throw new InvalidDataException("Pinned count DDL required"),
            Environment.GetEnvironmentVariable("ROK_TRAINING_COUNT_EXPRESSION") ?? throw new InvalidDataException("Pinned count expression required"));
        using var db = new NpgsqlConnection(connection); db.Open();
        object? Sql(string text, params object[] values)
        {
            using var cmd = new NpgsqlCommand(text, db);
            foreach (var value in values) cmd.Parameters.Add(new NpgsqlParameter { Value = value });
            return cmd.ExecuteScalar();
        }
        string[] Names(string kind)
        {
            using var cmd = new NpgsqlCommand("SELECT c.relname FROM pg_catalog.pg_class c JOIN pg_catalog.pg_namespace n ON n.oid=c.relnamespace WHERE n.nspname='public' AND c.relkind::text=ANY($1) ORDER BY c.relname", db);
            cmd.Parameters.AddWithValue(kind == "tables" ? new[] { "r", "p" } : new[] { "S" });
            using var r = cmd.ExecuteReader(); var names = new List<string>(); while (r.Read()) names.Add(r.GetString(0)); return names.ToArray();
        }
        State Capture()
        {
            var tables = Names("tables").ToDictionary(n => n, n => Hash((string)Sql($"SELECT COALESCE(jsonb_agg(v ORDER BY v::text),'[]'::jsonb)::text FROM (SELECT to_jsonb(t) v FROM public.{Identifier(n)} t) x")!), StringComparer.Ordinal);
            var sequences = Names("sequences").ToDictionary(n => n, n => (string)Sql($"SELECT jsonb_build_object('last_value',last_value,'is_called',is_called)::text FROM public.{Identifier(n)}")!, StringComparer.Ordinal);
            var schema = (string)Sql("""
                SELECT jsonb_build_object(
                  'relations',(SELECT jsonb_agg(to_jsonb(x) ORDER BY x.relname) FROM
                    (SELECT c.oid,c.relname,c.relkind,c.relpersistence,c.relrowsecurity,c.relforcerowsecurity,c.relispartition
                     FROM pg_catalog.pg_class c JOIN pg_catalog.pg_namespace n ON n.oid=c.relnamespace
                     WHERE n.nspname='public' AND c.relname IN ('native_training_v87_jobs','native_training_v87_outbox')) x),
                  'columns',(SELECT jsonb_agg(to_jsonb(x) ORDER BY x.attrelid,x.attnum) FROM
                    (SELECT a.*,pg_catalog.pg_get_expr(d.adbin,d.adrelid) AS expression FROM pg_catalog.pg_attribute a
                     LEFT JOIN pg_catalog.pg_attrdef d ON d.adrelid=a.attrelid AND d.adnum=a.attnum
                     WHERE a.attrelid IN ('public.native_training_v87_jobs'::regclass,'public.native_training_v87_outbox'::regclass) AND a.attnum>0) x),
                  'constraints',(SELECT jsonb_agg(to_jsonb(x) ORDER BY x.oid) FROM
                    (SELECT c.*,pg_catalog.pg_get_constraintdef(c.oid) AS definition FROM pg_catalog.pg_constraint c
                     WHERE c.conrelid IN ('public.native_training_v87_jobs'::regclass,'public.native_training_v87_outbox'::regclass)) x),
                  'indexes',(SELECT jsonb_agg(to_jsonb(x) ORDER BY x.indexrelid) FROM
                    (SELECT i.*,pg_catalog.pg_get_indexdef(i.indexrelid) AS definition FROM pg_catalog.pg_index i
                     WHERE i.indrelid IN ('public.native_training_v87_jobs'::regclass,'public.native_training_v87_outbox'::regclass)) x),
                  'triggers',(SELECT jsonb_agg(to_jsonb(t) ORDER BY t.oid) FROM pg_catalog.pg_trigger t
                     WHERE t.tgrelid IN ('public.native_training_v87_jobs'::regclass,'public.native_training_v87_outbox'::regclass)),
                  'inheritance',(SELECT jsonb_agg(to_jsonb(i) ORDER BY i.inhrelid,i.inhparent) FROM pg_catalog.pg_inherits i
                     WHERE i.inhrelid IN ('public.native_training_v87_jobs'::regclass,'public.native_training_v87_outbox'::regclass)
                        OR i.inhparent IN ('public.native_training_v87_jobs'::regclass,'public.native_training_v87_outbox'::regclass)))::text
                """)!;
            return new(tables, sequences, Hash(schema));
        }
        bool Same(Dictionary<string,string> a, Dictionary<string,string> b) => a.Count == b.Count && a.All(k => b.TryGetValue(k.Key, out var v) && v == k.Value);
        void Unchanged(State before, string why, bool allowOutboxGap = false)
        {
            var after = Capture();
            Need(Same(before.Tables, after.Tables) && before.Schema == after.Schema, why + ": every public table and training schema unchanged");
            if (!allowOutboxGap) Need(Same(before.Sequences, after.Sequences), why + ": every public sequence unchanged");
            else
            {
                const string sequence = "native_training_v87_outbox_id_seq";
                Need(before.Sequences.Count == after.Sequences.Count && before.Sequences.Where(k => k.Key != sequence).All(k => after.Sequences.GetValueOrDefault(k.Key) == k.Value), why + ": other sequences unchanged");
                using var a = JsonDocument.Parse(before.Sequences[sequence]); using var b = JsonDocument.Parse(after.Sequences[sequence]);
                Need(b.RootElement.GetProperty("last_value").GetInt64() == a.RootElement.GetProperty("last_value").GetInt64() + 1 && b.RootElement.GetProperty("is_called").GetBoolean(), why + ": PostgreSQL identity reservation leaves exactly one rollback gap");
            }
            stages.Add(new { stage = why, before, after });
        }
        NativeTrainingCancellationStore Open(Action<NpgsqlConnection,NpgsqlTransaction,TrainingJob>? hook = null)
            => new(connection, policy, clock: clock, beforeCommit: hook, countAdmission: admission);
        void ConstructorReject(string name, string corrupt, string restore)
        {
            Sql(corrupt);
            try
            {
                var before = Capture(); bool rejected = false;
                try { using var unexpected = Open(); } catch (InvalidDataException) { rejected = true; }
                Need(rejected, name + ": constructor rejects unauthenticated schema"); Unchanged(before, name);
            }
            finally { Sql(restore); }
        }

        var initial = Capture();
        // Existing constructor is exercised, not replaced. A claimed delivery
        // would execute the observer and fail this suite; cancellation must not.
        using var training = new TrainingStore(connection, original.Training.Single(r => r.UnitId == 1),
            original.Training.Where(r => r.UnitId != 1).ToArray(), (_, _, _, _, _) => throw new InvalidDataException("Cancellation unexpectedly delivered training power"), clock);
        Need(Sql("SELECT EXISTS(SELECT 1 FROM pg_catalog.pg_attribute WHERE attrelid='public.native_training_v87_jobs'::regclass AND attname='cancelled_ms' AND NOT attisdropped)") is false, "Fresh component clone has authentic old cancellation schema");
        Need((long)Sql("SELECT count(*) FROM public.native_training_v87_jobs WHERE state IN ('queued','ready')")! == 0, "Component fixture starts without any pending training");
        ConstructorReject("old-unknown-check", "ALTER TABLE public.native_training_v87_jobs ADD CONSTRAINT cancel_component_unknown CHECK(total_ms>0)", "ALTER TABLE public.native_training_v87_jobs DROP CONSTRAINT cancel_component_unknown");
        ConstructorReject("old-quoted-state-space", "ALTER TABLE public.native_training_v87_jobs DROP CONSTRAINT native_training_v87_jobs_state_check; ALTER TABLE public.native_training_v87_jobs ADD CONSTRAINT native_training_v87_jobs_state_check CHECK(state IN ('queued ','ready','claimed'))", "ALTER TABLE public.native_training_v87_jobs DROP CONSTRAINT native_training_v87_jobs_state_check; ALTER TABLE public.native_training_v87_jobs ADD CONSTRAINT native_training_v87_jobs_state_check CHECK(state IN ('queued','ready','claimed'))");
        var beforeMigration = Capture(); using var cancel = Open(); var afterMigration = Capture();
        Need((long)Sql("SELECT count(*) FROM public.native_training_v87_jobs WHERE cancelled_ms IS NOT NULL")! == 0, "Old durable jobs acquire only null cancellation timestamp");
        Need(beforeMigration.Sequences.Count == afterMigration.Sequences.Count && Same(beforeMigration.Sequences, afterMigration.Sequences), "Cancellation migration consumes no sequence values");
        Need(beforeMigration.Tables.Where(k => k.Key != "native_training_v87_jobs").All(k => afterMigration.Tables.GetValueOrDefault(k.Key) == k.Value), "Migration preserves every other public table");
        stages.Add(new { stage = "old-to-new-migration", before = beforeMigration, after = afterMigration });
        using (var reopened = Open()) { } Unchanged(afterMigration, "idempotent-cancellation-migration");
        ConstructorReject("new-quoted-state-space", "ALTER TABLE public.native_training_v87_jobs DROP CONSTRAINT native_training_v87_jobs_state_check; ALTER TABLE public.native_training_v87_jobs ADD CONSTRAINT native_training_v87_jobs_state_check CHECK(state IN ('queued ','ready','claimed','cancelled'))", "ALTER TABLE public.native_training_v87_jobs DROP CONSTRAINT native_training_v87_jobs_state_check; ALTER TABLE public.native_training_v87_jobs ADD CONSTRAINT native_training_v87_jobs_state_check CHECK(state IN ('queued','ready','claimed','cancelled'))");
        ConstructorReject("new-inheritance-child", "CREATE TABLE public.cancel_component_child() INHERITS(public.native_training_v87_jobs)", "DROP TABLE public.cancel_component_child");
        ConstructorReject("new-row-security", "ALTER TABLE public.native_training_v87_jobs ENABLE ROW LEVEL SECURITY", "ALTER TABLE public.native_training_v87_jobs DISABLE ROW LEVEL SECURITY");
        ConstructorReject("new-user-trigger", "CREATE FUNCTION public.cancel_component_trigger() RETURNS trigger LANGUAGE plpgsql AS 'BEGIN RETURN NEW; END;'; CREATE TRIGGER cancel_component_trigger BEFORE UPDATE ON public.native_training_v87_jobs FOR EACH ROW EXECUTE FUNCTION public.cancel_component_trigger()", "DROP TRIGGER cancel_component_trigger ON public.native_training_v87_jobs; DROP FUNCTION public.cancel_component_trigger()");

        const long account = 1, character = 1;
        var building = (string)Sql("SELECT id FROM public.buildings WHERE character_id=1 AND kind='9' ORDER BY id LIMIT 1")!;
        Need(!string.IsNullOrEmpty(building), "Owned barracks fixture exists");
        var savedBuilding = (string)Sql("SELECT jsonb_build_object('kind',kind,'level',level,'state',state,'schema',native_schema)::text FROM public.buildings WHERE character_id=1 AND id=$1", building)!;
        var savedFood = (long)Sql("SELECT amount FROM public.resources WHERE character_id=1 AND kind='food'")!;
        var savedWood = (long)Sql("SELECT amount FROM public.resources WHERE character_id=1 AND kind='wood'")!;
        void Building(int unit) => Sql("UPDATE public.buildings SET kind=$2,level=1,state=1,native_schema=0 WHERE character_id=1 AND id=$1", building, (unit + 8).ToString(System.Globalization.CultureInfo.InvariantCulture));
        void Resources(long food, long wood) { Sql("UPDATE public.resources SET amount=$1 WHERE character_id=1 AND kind='food'", food); Sql("UPDATE public.resources SET amount=$1 WHERE character_id=1 AND kind='wood'", wood); }
        TrainingJob Begin(int unit = 1, long count = 20)
        {
            var result = training.Begin(account, character, building, unit, count, false, false);
            Need(result.Success && !result.Replayed && result.Job is not null, $"Begin new unit{unit}/count{count} component task"); return result.Job!;
        }
        long Count(string kind, long job) => (long)Sql("SELECT count(*) FROM public.native_training_v87_outbox WHERE job_id=$1 AND kind=$2", job, kind)!;
        void CancelExact(TrainingJob job, long food, long wood, string name)
        {
            var before = training.Snapshot(account, character); var result = cancel.Cancel(account, character, building); var after = training.Snapshot(account, character);
            Need(result is { Success: true, Replayed: false, Reason: "cancelled" } && result.Job!.Id == job.Id, name + ": actual cancellation transition");
            Need(after.Food == before.Food + food && after.Wood == before.Wood + wood && after.Stock == before.Stock && after.UnitStocks.SequenceEqual(before.UnitStocks) && after.Jobs.Length == 0, name + ": exact half refund, no unit delivery, no pending task");
            Need((string)Sql("SELECT state FROM public.native_training_v87_jobs WHERE id=$1", job.Id)! == "cancelled" && Sql("SELECT claimed_ms IS NULL AND cancelled_ms=$2 FROM public.native_training_v87_jobs WHERE id=$1", job.Id, clock.Current.ToUnixTimeMilliseconds()) is true, name + ": cancellation is persisted separately from claim");
            Need(Count("cancel", job.Id) == 1 && Count("claim", job.Id) == 0 && Count("ready", job.Id) == 0, name + ": exactly one cancellation outbox and no ready/claim event");
        }
        void DeleteReadyFixture(TrainingJob job)
        {
            // Only this freshly created synthetic-time test task is removed.
            // Original history and successful cancellation records are retained.
            using var tx=db.BeginTransaction();
            foreach(var command in new[]{"DELETE FROM public.native_training_v87_outbox WHERE job_id=$1","DELETE FROM public.native_training_v87_jobs WHERE id=$1"})
            {
                using var cleanup=new NpgsqlCommand(command,db,tx);
                cleanup.Parameters.AddWithValue(job.Id);cleanup.ExecuteNonQuery();
            }
            tx.Commit();
            stages.Add(new { stage = "explicit-ready-fixture-cleanup", jobId = job.Id, fixtureDeletion = true });
        }
        var stableBeforeFixtures = Capture(); var cancelledJobs = new List<long>();
        var originalJobIds = (long[])Sql("SELECT COALESCE(array_agg(id ORDER BY id),ARRAY[]::bigint[]) FROM public.native_training_v87_jobs")!;
        var originalOutboxIds = (long[])Sql("SELECT COALESCE(array_agg(id ORDER BY id),ARRAY[]::bigint[]) FROM public.native_training_v87_outbox")!;
        string OriginalRows(string table, long[] ids) => Hash((string)Sql($"SELECT COALESCE(jsonb_agg(v ORDER BY v::text),'[]'::jsonb)::text FROM (SELECT to_jsonb(t) v FROM public.{Identifier(table)} t WHERE id=ANY($1)) x", ids)!);
        var originalJobsHash = OriginalRows("native_training_v87_jobs", originalJobIds);
        var originalOutboxHash = OriginalRows("native_training_v87_outbox", originalOutboxIds);
        try
        {
            Building(1); Resources(10000, 10000);
            var job = Begin(); var afterBegin = training.Snapshot(account, character);
            Need(afterBegin.Food == 9000 && afterBegin.Wood == 9000 && job.Total == 300000, "Twenty infantry cost1000/1000 and last300000ms");
            CancelExact(job, 500, 500, "twenty-infantry"); cancelledJobs.Add(job.Id);
            var repeated = Capture(); Need(cancel.Cancel(account, character, building) is { Success: true, Replayed: true }, "Repeated cancel replays successful durable cancellation"); Unchanged(repeated, "repeat-cancel");
            clock.Current = DateTimeOffset.FromUnixTimeMilliseconds(job.Due + 1);
            var afterDue = Capture(); Need(training.AdvanceDue() == 0, "Cancelled task never becomes ready after deadline");
            var claim = training.Claim(account, character, building);
            Need(!claim.Success || claim.Replayed, "Postcancel claim may only replay earlier claimed history"); Unchanged(afterDue, "postcancel-advance-and-claim");

            job = Begin(); var beforeRace = training.Snapshot(account, character);
            var raced = Enumerable.Range(0, 8).Select(_ => Task.Run(() => cancel.Cancel(account, character, building))).ToArray(); Task.WaitAll(raced);
            var afterRace = training.Snapshot(account, character);
            Need(raced.All(r => r.Result.Success) && raced.Count(r => !r.Result.Replayed) == 1 && raced.All(r => r.Result.Job!.Id == job.Id), "Eight concurrent cancellations commit once and replay seven times");
            Need(afterRace.Food == beforeRace.Food + 500 && afterRace.Wood == beforeRace.Wood + 500 && afterRace.Stock == beforeRace.Stock && afterRace.UnitStocks.SequenceEqual(beforeRace.UnitStocks) && Count("cancel", job.Id) == 1, "Concurrent cancellation refunds exactly once without delivery"); cancelledJobs.Add(job.Id);

            job=Begin();var beforeMixedRace=training.Snapshot(account,character);
            var cancelRace=Task.Run(()=>cancel.Cancel(account,character,building));
            var claimRace=Task.Run(()=>training.Claim(account,character,building));
            var advanceRace=Task.Run(()=>training.AdvanceDue());
            Task.WaitAll(cancelRace,claimRace,advanceRace);
            var afterMixedRace=training.Snapshot(account,character);
            Need(cancelRace.Result is {Success:true,Replayed:false} && (!claimRace.Result.Success || claimRace.Result.Replayed) && advanceRace.Result==0,"Predeadline cancel racing Claim and AdvanceDue cancels once without delivery");
            Need(afterMixedRace.Food==beforeMixedRace.Food+500 && afterMixedRace.Wood==beforeMixedRace.Wood+500 && afterMixedRace.Stock==beforeMixedRace.Stock && afterMixedRace.UnitStocks.SequenceEqual(beforeMixedRace.UnitStocks) && afterMixedRace.Jobs.Length==0 && Count("cancel",job.Id)==1 && Count("claim",job.Id)==0 && Count("ready",job.Id)==0,"Mixed worker race refunds once and leaves no ready or claim event");
            cancelledJobs.Add(job.Id);

            job = Begin(); var beforeRollback = Capture(); var prior = training.Snapshot(account, character); var hookObservedWrites = false;
            using (var failing = Open((ownedDb, tx, cancelled) =>
            {
                using var cmd = new NpgsqlCommand("SELECT (SELECT amount FROM public.resources WHERE character_id=1 AND kind='food')=$2 AND (SELECT amount FROM public.resources WHERE character_id=1 AND kind='wood')=$3 AND (SELECT state FROM public.native_training_v87_jobs WHERE id=$1)='cancelled' AND (SELECT count(*) FROM public.native_training_v87_outbox WHERE job_id=$1 AND kind='cancel')=1", ownedDb, tx);
                cmd.Parameters.AddWithValue(cancelled.Id); cmd.Parameters.AddWithValue(prior.Food + 500); cmd.Parameters.AddWithValue(prior.Wood + 500);
                hookObservedWrites = cmd.ExecuteScalar() is true; throw new Rollback();
            }))
            {
                bool rolledBack = false; try { failing.Cancel(account, character, building); } catch (Rollback) { rolledBack = true; }
                Need(rolledBack && hookObservedWrites, "Injected failure occurs after both actual resource writes, state and outbox insert");
            }
            Unchanged(beforeRollback, "postwrite-cancellation-rollback", allowOutboxGap: true); CancelExact(job, 500, 500, "postrollback-retry"); cancelledJobs.Add(job.Id);

            var foreign = Capture(); bool ownerRejected = false;
            try { cancel.Cancel(2, character, building); } catch (UnauthorizedAccessException) { ownerRejected = true; }
            Need(ownerRejected, "Foreign account cannot cancel owned character"); Unchanged(foreign, "foreign-account-denial");
            var foreignBuilding = (string)Sql("SELECT id FROM public.buildings WHERE character_id=2 AND NOT EXISTS(SELECT 1 FROM public.buildings b WHERE b.character_id=1 AND b.id=buildings.id) ORDER BY id LIMIT 1")!;
            var unowned = Capture(); Need(!cancel.Cancel(account, character, foreignBuilding).Success && !cancel.Cancel(account, character, "missing-component-building").Success, "Foreign and missing building denied"); Unchanged(unowned, "foreign-building-denial");

            job = Begin(1, 1); clock.Current = DateTimeOffset.FromUnixTimeMilliseconds(job.Due);
            var overdue = Capture(); Need(!cancel.Cancel(account, character, building).Success, "Queued task cannot cancel at exact deadline"); Unchanged(overdue, "deadline-cancel-denial");
            Need(training.AdvanceDue() == 1 && training.AdvanceDue() == 0, "Due fixture advances to ready exactly once");
            var ready = Capture(); Need(!cancel.Cancel(account, character, building).Success, "Ready task cannot cancel"); Unchanged(ready, "ready-cancel-denial"); DeleteReadyFixture(job);

            job = Begin(); var terms = JsonSerializer.Deserialize<TrainingRule>(job.RuleJson)!;
            foreach (var malformed in new[] { "{}", "null", JsonSerializer.Serialize(terms with { Food = 49 }), JsonSerializer.Serialize(terms with { Seconds = 14 }), JsonSerializer.Serialize(terms with { Revision = terms.Revision + ":tamper" }), job.RuleJson.TrimEnd('}') + ",\"UntrustedDiscount\":true}" })
            {
                Sql("UPDATE public.native_training_v87_jobs SET rule_json=$2::jsonb WHERE id=$1", job.Id, malformed);
                try { var before = Capture(); Need(!cancel.Cancel(account, character, building).Success, "Malformed/tampered frozen debit rejected: " + Hash(malformed)); Unchanged(before, "frozen-debit-denial"); }
                finally { Sql("UPDATE public.native_training_v87_jobs SET rule_json=$2::jsonb WHERE id=$1", job.Id, job.RuleJson); }
            }
            CancelExact(job, 500, 500, "restored-frozen-job"); cancelledJobs.Add(job.Id);
            var originalPayload = (string)Sql("SELECT payload::text FROM public.native_training_v87_outbox WHERE job_id=$1 AND kind='cancel'", job.Id)!;
            Sql("UPDATE public.native_training_v87_outbox SET payload=jsonb_set(payload,'{FoodRefund}','501'::jsonb) WHERE job_id=$1 AND kind='cancel'", job.Id);
            try { var before = Capture(); Need(!cancel.Cancel(account, character, building).Success, "Altered cancellation receipt cannot replay refund"); Unchanged(before, "tampered-cancel-replay-denial"); }
            finally { Sql("UPDATE public.native_training_v87_outbox SET payload=$2::jsonb WHERE job_id=$1 AND kind='cancel'", job.Id, originalPayload); }

            foreach (var unit in new[] { 2, 3, 4 })
            {
                Building(unit); var rule = original.Training.Single(r => r.UnitId == unit); job = Begin(unit, 20);
                CancelExact(job, rule.Food * 10, rule.Wood * 10, "original-normal-unit" + unit); cancelledJobs.Add(job.Id);
            }
            // Real CHECK failures demonstrate state/timestamp invariant rollback;
            // no identity sequence is involved in these UPDATE attempts.
            foreach (var invalidSql in new[] { "UPDATE public.native_training_v87_jobs SET cancelled_ms=NULL WHERE id=$1", "UPDATE public.native_training_v87_jobs SET state='claimed' WHERE id=$1" })
            {
                var before = Capture(); bool rejected = false;
                try { Sql(invalidSql, job.Id); } catch (PostgresException e) when (e.SqlState == "23514") { rejected = true; }
                Need(rejected, "Database enforces cancellation/claim invariant"); Unchanged(before, "invalid-state-update-rollback");
            }
        }
        finally
        {
            using var saved = JsonDocument.Parse(savedBuilding); var s = saved.RootElement;
            Sql("UPDATE public.buildings SET kind=$2,level=$3,state=$4,native_schema=$5 WHERE character_id=1 AND id=$1", building, s.GetProperty("kind").GetString()!, s.GetProperty("level").GetInt32(), s.GetProperty("state").ValueKind == JsonValueKind.Null ? DBNull.Value : s.GetProperty("state").GetInt32(), s.GetProperty("schema").ValueKind == JsonValueKind.Null ? DBNull.Value : s.GetProperty("schema").GetInt64());
            Resources(savedFood, savedWood);
        }
        var final = Capture(); var mutable = new HashSet<string> { "native_training_v87_jobs", "native_training_v87_outbox" };
        Need(stableBeforeFixtures.Tables.Count == final.Tables.Count && stableBeforeFixtures.Tables.Where(k => !mutable.Contains(k.Key)).All(k => final.Tables.GetValueOrDefault(k.Key) == k.Value), "All public tables except explicit component training history restored or unchanged, including stock/power/foreign state");
        Need(stableBeforeFixtures.Schema == final.Schema, "Component fixture restores exact admitted training schema after corruption probes");
        Need(OriginalRows("native_training_v87_jobs", originalJobIds) == originalJobsHash && OriginalRows("native_training_v87_outbox", originalOutboxIds) == originalOutboxHash, "Every preexisting training job and outbox row preserved, including foreign history");
        Need((long)Sql("SELECT count(*) FROM public.native_training_v87_jobs WHERE id<>ALL($1) AND (account_id<>1 OR character_id<>1)", originalJobIds)! == 0 && (long)Sql("SELECT count(*) FROM public.native_training_v87_outbox WHERE id<>ALL($1) AND (account_id<>1 OR character_id<>1)", originalOutboxIds)! == 0, "No component job or event created for another actor");
        var sequenceChanges = stableBeforeFixtures.Sequences.Where(k => final.Sequences.GetValueOrDefault(k.Key) != k.Value).Select(k => k.Key).Order().ToArray();
        Need(sequenceChanges.All(n => n is "native_training_v87_jobs_id_seq" or "native_training_v87_outbox_id_seq"), "Only job/outbox identity sequences advance, including logged rollback gap");
        Need(training.Snapshot(account, character).Jobs.Length == 0, "Component ends with no pending fixture training");
        var proof = JsonSerializer.Serialize(new
        {
            verified = true, checks = checks.Count, checkNames = checks, databaseExecuted = true,
            nativeClientAccepted = false, nativeClientExecuted = false, syntheticClock = true, syntheticResourceFixture = true,
            cases = checks.Select((name, index) => new { index, name, verified = true }).ToArray(),
            originalScope = "normal-frozen-schema0-T1-units1-through4-predeadline-exact-half-foodwood",
            database = db.Database, cloneReceipt = Path.GetFullPath(cloneReceipt),
            cloneReceiptSha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(cloneReceipt))).ToLowerInvariant(),
            protocolSchemaSha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(input.SchemaPath))).ToLowerInvariant(),
            policyRevision = NativeTrainingCancellationPolicy.Revision, initial, beforeFixtures = stableBeforeFixtures,
            final, stages, cancelledJobs, allowedChangedTables = mutable.Order().ToArray(),
            originalJobIds, originalOutboxIds, originalJobsHash, originalOutboxHash,
            changedTables = stableBeforeFixtures.Tables.Where(k => final.Tables.GetValueOrDefault(k.Key) != k.Value).Select(k => k.Key).Order().ToArray(),
            changedSequences = sequenceChanges, fixtureResourcesRestored = true, fixtureBuildingRestored = true,
            knownLimitations = new[] { "No original-client acceptance", "No original late-cancel rule claimed", "No odd/instant/discount refund rule claimed", "Constructor corruption denial checks rollback before migration DDL; no post-DDL injected migration failure" }
        });
        using (var output = new FileStream(outputPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read))
        { var bytes = Encoding.UTF8.GetBytes(proof); output.Write(bytes); output.Flush(true); }
        Console.WriteLine(proof);
        return checks.Count;
    }
}
