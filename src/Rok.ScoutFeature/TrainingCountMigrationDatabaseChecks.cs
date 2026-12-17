using Npgsql;
using Rok.TrainingV105;
using System.Text.Json;

// Parent-only disposable-clone cases. Compiled by worker; NEVER executed by it.
// Fixture DDL is explicit, restored in finally, and is not a runtime installer.
public static class TrainingCountMigrationDatabaseChecks
{
    private static object? Sql(NpgsqlConnection db,NpgsqlTransaction? tx,string sql,params object[] args)
    {using var cmd=new NpgsqlCommand(sql,db,tx);foreach(var arg in args)cmd.Parameters.Add(new NpgsqlParameter{Value=arg});return cmd.ExecuteScalar();}
    private static string State(NpgsqlConnection db)
    {
        // Exact all-row comparison, not just counts/cursor. Ledger is intentional
        // schema-fixture state and excluded here; parent captures full79-table proof.
        var tables=new[]{"resources","armies","native_training_unit_stock","native_training_cavalry_stock","native_training_v87_jobs","native_training_v87_outbox"};
        return string.Join("\n",tables.Select(t=>Sql(db,null,$"SELECT coalesce(jsonb_agg(payload ORDER BY payload::text),'[]'::jsonb)::text FROM (SELECT to_jsonb(t) payload FROM public.{t} t) s") as string));
    }
    public static int Run(string receipt,string catalogue,string ddlPath,string expressionPath,TrainingRule basis,IReadOnlyList<TrainingRule> additional,string mode)
    {
        TrainingComponentChecks.ValidateRecoveryTarget(receipt,"training-barracks2-component");
        var ddlBytes=File.ReadAllBytes(ddlPath);
        if(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(ddlBytes)).ToLowerInvariant()!=NativeTrainingCountMigrationAdmission.DdlSha256)
            throw new InvalidDataException("Exact authenticated coordinator DDL required for test fixture restoration");
        var ddl=System.Text.Encoding.UTF8.GetString(ddlBytes);
        const string addMarker="ALTER TABLE public.native_training_v87_jobs ADD CONSTRAINT native_training_barracks2_count_v1";
        var addStart=ddl.IndexOf(addMarker,StringComparison.Ordinal);
        if(addStart<0 || ddl.LastIndexOf(addMarker,StringComparison.Ordinal)!=addStart)
            throw new InvalidDataException("Unambiguous exact ADD fixture statement required");
        var addEnd=ddl.IndexOf(';',addStart);
        if(addEnd<0)throw new InvalidDataException("Terminated exact ADD fixture statement required");
        var exactUnvalidatedAdd=ddl[addStart..(addEnd+1)];
        if(!exactUnvalidatedAdd.EndsWith(") NOT VALID;",StringComparison.Ordinal))
            throw new InvalidDataException("Exact NOT VALID fixture statement required");
        var authority=NativeTrainingCountMigrationAdmission.FromCoordinatorPins(ddlPath,expressionPath);
        var connection=Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION")!;
        using var db=new NpgsqlConnection(connection);db.Open();
        var checks=0;void Need(bool ok,string why){if(!ok)throw new InvalidDataException(why);checks++;}
        void NoClaim(NpgsqlConnection _,NpgsqlTransaction __,long ___,long ____,long _____)=>throw new InvalidOperationException("No claims in reader admission cases");
        var limits=NativeTrainingBuildingLimits.Load(catalogue);
        using var training=new TrainingStore(connection,basis,additional,limits,NoClaim,countAdmission:authority);
        using var defaultStore=new TrainingStore(connection,basis,additional,limits,NoClaim);
        var building=Sql(db,null,"SELECT id FROM public.buildings WHERE character_id=1 AND kind='9' AND level=2 AND state=1 AND native_schema=0 ORDER BY id LIMIT 1") as string??throw new InvalidDataException("Fresh completed L2 barracks fixture required");
        Need(training.Snapshot(1,1).Jobs.Length==0,"No existing active job: NEVER reset history");
        using(var tx=db.BeginTransaction())
        {Need(authority.IsAdmitted(db,tx),"Parent must atomically install exact reviewed DDL+ledger1002 on this dedicated clone first");tx.Rollback();}
        var baseline=State(db);
        Need(defaultStore.Begin(1,1,building,1,50,false,false) is {Success:false,Reason:"training-count-migration-required"},"Migrated DB without typed opt-in still denies >20");
        Need(State(db)==baseline,"Default authority denial changes no resource/job/outbox/stock rows");
        Need(training.Begin(1,1,building,1,51,false,false) is {Success:false,Reason:"training-count-limit"},"Count51 denied");
        Need(State(db)==baseline,"Count51 no mutation");
        var expression=File.ReadAllText(expressionPath);
        void Restore()
        {
            using var tx=db.BeginTransaction();
            Sql(db,tx,"ALTER TABLE public.native_training_v87_jobs DROP CONSTRAINT IF EXISTS training_count_residual_fixture");
            Sql(db,tx,"ALTER TABLE public.native_training_v87_jobs DROP CONSTRAINT IF EXISTS native_training_barracks2_count_v1");
            // Reparse the exact authenticated DDL, preserving PostgreSQL expression structure.
            Sql(db,tx,exactUnvalidatedAdd);
            Sql(db,tx,"ALTER TABLE public.native_training_v87_jobs VALIDATE CONSTRAINT native_training_barracks2_count_v1");
            Sql(db,tx,"DROP TABLE IF EXISTS public.training_count_wrong_relation_fixture");
            Sql(db,tx,"INSERT INTO public.schema_revisions(revision,checksum) VALUES($1,$2) ON CONFLICT(revision) DO UPDATE SET checksum=EXCLUDED.checksum",1002,NativeTrainingCountMigrationAdmission.DdlSha256);
            tx.Commit();
        }
        void Replace(string definition)
        {
            using var tx=db.BeginTransaction();
            Sql(db,tx,"ALTER TABLE public.native_training_v87_jobs DROP CONSTRAINT native_training_barracks2_count_v1");
            Sql(db,tx,"ALTER TABLE public.native_training_v87_jobs ADD CONSTRAINT native_training_barracks2_count_v1 "+definition);tx.Commit();
        }
        if(mode is "positive20" or "positive50" or "pending-policy")
        {
            // Force a REAL Begin transaction failure after debit/insert/outbox.
            using(var failing=new TrainingStore(connection,basis,additional,limits,NoClaim,beforeBeginCommit:(_,_,_)=>throw new InvalidOperationException("count-admission-rollback"),countAdmission:authority))
            {
                try{failing.Begin(1,1,building,1,50,false,false);throw new InvalidDataException("Rollback hook not reached");}
                catch(InvalidOperationException e) when(e.Message=="count-admission-rollback"){checks++;}
            }
            Need(State(db)==baseline,"Failed expanded Begin rolls back all resource/job/outbox/stock rows (identity sequence gaps are expected)");
            var historicalJobs=Sql(db,null,"SELECT coalesce(jsonb_agg(to_jsonb(j) ORDER BY id),'[]'::jsonb)::text FROM public.native_training_v87_jobs j") as string;
            var historicalEvents=Sql(db,null,"SELECT coalesce(jsonb_agg(to_jsonb(e) ORDER BY id),'[]'::jsonb)::text FROM public.native_training_v87_outbox e") as string;
            var maxJob=Convert.ToInt64(Sql(db,null,"SELECT coalesce(max(id),0) FROM public.native_training_v87_jobs"));
            var maxEvent=Convert.ToInt64(Sql(db,null,"SELECT coalesce(max(id),0) FROM public.native_training_v87_outbox"));
            var before=training.Snapshot(1,1);var count=mode=="positive20"?20L:50L;
            var start=training.Begin(1,1,building,1,count,false,false);
            Need(start is {Success:true,Replayed:false,Job:not null} && start.Job.Count==count && start.Job.Total==count*15000,"Actual typed Begin admits exact20/50 terms");
            var after=training.Snapshot(1,1);var job=start.Job!;
            Need(after.Food==before.Food-count*50 && after.Wood==before.Wood-count*50 && after.Stock==before.Stock && after.Jobs.Single()==job,"One original debit, one frozen job, no stock/claim");
            Need(Convert.ToInt64(Sql(db,null,"SELECT count(*) FROM public.native_training_v87_outbox WHERE id>$1",maxEvent))==1,"One new begin event only");
            Need(Sql(db,null,"SELECT coalesce(jsonb_agg(to_jsonb(j) ORDER BY id),'[]'::jsonb)::text FROM public.native_training_v87_jobs j WHERE id<=$1",maxJob) as string==historicalJobs &&
                 Sql(db,null,"SELECT coalesce(jsonb_agg(to_jsonb(e) ORDER BY id),'[]'::jsonb)::text FROM public.native_training_v87_outbox e WHERE id<=$1",maxEvent) as string==historicalEvents,"All old job/outbox rows remain exactly unchanged");
            var committed=State(db);
            if(mode=="pending-policy")
            {
                try
                {
                    Replace("CHECK (true)");Sql(db,null,"DELETE FROM public.schema_revisions WHERE revision=$1",1002);
                    Need(defaultStore.Begin(1,1,building,1,count,false,false) is {Success:true,Replayed:true} replay && replay.Job==job,"Frozen pending replay precedes policy/DDL/ledger reader");
                    Need(State(db)==committed,"Replay after absent ledger and CHECK(true) makes no extra debit/job/outbox");
                }
                finally{Restore();}
            }
            else
            {
                Need(defaultStore.Begin(1,1,building,1,count,false,false) is {Success:true,Replayed:true} replay && replay.Job==job,"Default constructor replays exact frozen job after opt-out");
                Need(State(db)==committed,"Opt-out replay no extra mutation");
            }
        }
        else if(mode=="different-actors")
        {
            var secondBuilding=Sql(db,null,"SELECT id FROM public.buildings WHERE character_id=2 AND kind='9' AND level=2 AND state=1 AND native_schema=0 ORDER BY id LIMIT 1") as string??throw new InvalidDataException("Parent must provide second owned completed L2 barracks fixture");
            var first=training.Snapshot(1,1);var second=training.Snapshot(2,2);
            Need(second.Jobs.Length==0 && first.Food>=2500 && first.Wood>=2500 && second.Food>=2500 && second.Wood>=2500,"Two fresh actors have authentic stocks/resources; never manufacture resources here");
            var maxEvent=Convert.ToInt64(Sql(db,null,"SELECT coalesce(max(id),0) FROM public.native_training_v87_outbox"));
            using var start=new Barrier(2);
            var requests=new[]{Task.Run(()=>{start.SignalAndWait(TimeSpan.FromSeconds(5));return training.Begin(1,1,building,1,50,false,false);}),Task.Run(()=>{start.SignalAndWait(TimeSpan.FromSeconds(5));return training.Begin(2,2,secondBuilding,1,50,false,false);})};
            Need(Task.WaitAll(requests,TimeSpan.FromSeconds(40)),"Distinct actor admissions must finish without SHARE-to-INSERT upgrade deadlock");
            Need(requests.All(t=>t.Result is {Success:true,Replayed:false,Job:not null}),"Both actors admit once with same frozen coordinator authority");
            var a=training.Snapshot(1,1);var b=training.Snapshot(2,2);
            Need(a.Food==first.Food-2500 && a.Wood==first.Wood-2500 && b.Food==second.Food-2500 && b.Wood==second.Wood-2500 && a.Stock==first.Stock && b.Stock==second.Stock,"Exactly one original debit for each independent actor; no claims/stock");
            Need(Convert.ToInt64(Sql(db,null,"SELECT count(*) FROM public.native_training_v87_outbox WHERE id>$1",maxEvent))==2 && a.Jobs.Single()==requests[0].Result.Job && b.Jobs.Single()==requests[1].Result.Job,"Exactly two owned jobs and two begin events");
        }
        else if(mode=="concurrent-locks")
        {
            using(var holder=db.BeginTransaction())
            {
                Need(authority.IsAdmitted(db,holder),"Hold authenticated catalog and ledger locks in admission transaction");
                foreach(var statement in new[]{"ALTER TABLE public.native_training_v87_jobs DROP CONSTRAINT native_training_barracks2_count_v1","ALTER TABLE public.schema_revisions ADD COLUMN training_count_lock_fixture integer","UPDATE public.schema_revisions SET checksum='blocked' WHERE revision=1002"})
                {
                    using var rival=new NpgsqlConnection(connection);rival.Open();using var tx=rival.BeginTransaction();
                    Sql(rival,tx,"SET LOCAL lock_timeout='250ms'");
                    try{Sql(rival,tx,statement);throw new InvalidDataException("Concurrent DDL/ledger mutation escaped admission locks");}
                    catch(PostgresException e) when(e.SqlState=="55P03"){checks++;}
                    finally{tx.Rollback();}
                }
                holder.Rollback();
            }
            // After rollback releases locks, the same rival operations may acquire
            // them. Roll back each operation: no schema/ledger change survives.
            foreach(var statement in new[]{"ALTER TABLE public.native_training_v87_jobs DROP CONSTRAINT native_training_barracks2_count_v1","UPDATE public.schema_revisions SET checksum='released' WHERE revision=1002"})
            {
                using var rival=new NpgsqlConnection(connection);rival.Open();using var tx=rival.BeginTransaction();Sql(rival,tx,"SET LOCAL lock_timeout='2s'");Sql(rival,tx,statement);tx.Rollback();checks++;
            }
            Need(State(db)==baseline,"Admission lock probe and rival rollbacks preserve all training data");
        }
        else if(mode=="missing-attnum")
        {
            try
            {
                Sql(db,null,"ALTER TABLE public.native_training_v87_jobs RENAME COLUMN unit_count TO training_count_missing_fixture");
                using var tx=db.BeginTransaction();Need(!authority.IsAdmitted(db,tx),"Missing real unit_count attnum cannot authenticate reader");tx.Rollback();
            }
            finally{Sql(db,null,"ALTER TABLE public.native_training_v87_jobs RENAME COLUMN training_count_missing_fixture TO unit_count");}
            Need(State(db)==baseline,"Missing-attnum probe makes no data mutation after exact schema restoration");
        }
        else
        {
            try
            {
                switch(mode)
                {
                    case "same-name-true": Replace("CHECK (true)");break;
                    case "not-valid":
                        using(var tx=db.BeginTransaction())
                        {
                            Sql(db,tx,"ALTER TABLE public.native_training_v87_jobs DROP CONSTRAINT native_training_barracks2_count_v1");
                            Sql(db,tx,exactUnvalidatedAdd);tx.Commit();
                        }
                        break;
                    case "missing-ledger": Sql(db,null,"DELETE FROM public.schema_revisions WHERE revision=$1",1002);break;
                    case "wrong-checksum": Sql(db,null,"UPDATE public.schema_revisions SET checksum=$2 WHERE revision=$1",1002,new string('a',64));break;
                    case "residual-bound": Sql(db,null,"ALTER TABLE public.native_training_v87_jobs ADD CONSTRAINT training_count_residual_fixture CHECK(unit_count<=20) NOT VALID");break;
                    case "wrong-relation":
                        using(var tx=db.BeginTransaction())
                        {
                            Sql(db,tx,"CREATE TABLE public.training_count_wrong_relation_fixture (LIKE public.native_training_v87_jobs)");
                            Sql(db,tx,"ALTER TABLE public.training_count_wrong_relation_fixture ADD CONSTRAINT native_training_barracks2_count_v1 CHECK ("+expression+")");
                            Sql(db,tx,"ALTER TABLE public.native_training_v87_jobs DROP CONSTRAINT native_training_barracks2_count_v1");tx.Commit();
                        }
                        break;
                    default:throw new ArgumentException("Unknown count admission case");
                }
                var rejected=training.Begin(1,1,building,1,50,false,false);
                Need(rejected is {Success:false,Job:null,Reason:"training-count-migration-required"},"Catalog/ledger-negative NEW50 denies before debit: "+mode);
                Need(State(db)==baseline,"Negative leaves exact resources/jobs/outbox/stock unchanged: "+mode);
            }
            finally{Restore();}
            Need(State(db)==baseline,"Negative fixture restoration preserves all old data");
        }
        using(var tx=db.BeginTransaction())
        {Need(authority.IsAdmitted(db,tx),"Exact schema/ledger restored and readable after case");tx.Rollback();}
        Console.WriteLine(JsonSerializer.Serialize(new{verified=true,checks,mode,databaseExecuted=true,nativeClientAccepted=false,scope="parent-only-disposable-authenticated-count-admission"}));return checks;
    }
}
