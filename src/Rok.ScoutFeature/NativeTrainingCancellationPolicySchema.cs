using Npgsql;
namespace Rok.TrainingV105;

// Exact catalog allowlist, independently reviewed before/after transactional DDL.
internal static class NativeTrainingCancellationPolicySchema
{
    private static string Norm(string s)
    {
        var result=new System.Text.StringBuilder();char quote='\0';
        for(var i=0;i<s.Length;i++)
        {
            var c=s[i];
            if(quote!='\0')
            {
                result.Append(c);
                if(c==quote)
                {
                    if(i+1<s.Length && s[i+1]==quote)result.Append(s[++i]);
                    else quote='\0';
                }
            }
            else if(c is '\'' or '"'){quote=c;result.Append(c);}
            else if(!char.IsWhiteSpace(c))result.Append(c);
        }
        if(quote!='\0')throw new InvalidDataException("Unterminated catalog literal.");
        return result.ToString();
    }
    private static readonly Dictionary<string,string[]> BaseColumns=new()
    {
        ["native_training_v87_jobs"]=new[]{"1|id|20|-1|true|a||","2|account_id|20|-1|true|||","3|character_id|20|-1|true|||","4|building_id|25|-1|true|||","5|unit_id|23|-1|true|||","6|unit_count|20|-1|true|||","7|start_ms|20|-1|true|||","8|due_ms|20|-1|true|||","9|total_ms|20|-1|true|||","10|state|25|-1|true|||","11|rule_revision|25|-1|true|||","12|rule_json|3802|-1|true|||","13|claimed_ms|20|-1|false|||"},
        ["native_training_v87_outbox"]=new[]{"1|id|20|-1|true|a||","2|job_id|20|-1|true|||","3|account_id|20|-1|true|||","4|character_id|20|-1|true|||","5|kind|25|-1|true|||","6|created_ms|20|-1|true|||","7|payload|3802|-1|true|||"},
    };
    private static readonly Dictionary<string,string[]> BaseConstraints=new()
    {
        ["native_training_v87_jobs"]=new[]{"native_training_v87_jobs_account_id_fkey|f|true|FOREIGN KEY (account_id) REFERENCES accounts(id)","native_training_v87_jobs_account_id_not_null|n|true|NOT NULL account_id","native_training_v87_jobs_building_id_not_null|n|true|NOT NULL building_id","native_training_v87_jobs_character_id_fkey|f|true|FOREIGN KEY (character_id) REFERENCES characters(id)","native_training_v87_jobs_character_id_not_null|n|true|NOT NULL character_id","native_training_v87_jobs_check|c|true|CHECK ((due_ms = (start_ms + total_ms)))","native_training_v87_jobs_check1|c|true|CHECK (((state = 'claimed'::text) = (claimed_ms IS NOT NULL)))","native_training_v87_jobs_due_ms_not_null|n|true|NOT NULL due_ms","native_training_v87_jobs_id_not_null|n|true|NOT NULL id","native_training_v87_jobs_pkey|p|true|PRIMARY KEY (id)","native_training_v87_jobs_rule_json_not_null|n|true|NOT NULL rule_json","native_training_v87_jobs_rule_revision_not_null|n|true|NOT NULL rule_revision","native_training_v87_jobs_start_ms_not_null|n|true|NOT NULL start_ms","native_training_v87_jobs_state_not_null|n|true|NOT NULL state","native_training_v87_jobs_total_ms_check|c|true|CHECK ((total_ms > 0))","native_training_v87_jobs_total_ms_not_null|n|true|NOT NULL total_ms","native_training_v87_jobs_unit_count_not_null|n|true|NOT NULL unit_count","native_training_v87_jobs_unit_id_not_null|n|true|NOT NULL unit_id"},
        ["native_training_v87_outbox"]=new[]{"native_training_v87_outbox_account_id_not_null|n|true|NOT NULL account_id","native_training_v87_outbox_character_id_not_null|n|true|NOT NULL character_id","native_training_v87_outbox_created_ms_not_null|n|true|NOT NULL created_ms","native_training_v87_outbox_id_not_null|n|true|NOT NULL id","native_training_v87_outbox_job_id_fkey|f|true|FOREIGN KEY (job_id) REFERENCES native_training_v87_jobs(id)","native_training_v87_outbox_job_id_kind_key|u|true|UNIQUE (job_id, kind)","native_training_v87_outbox_job_id_not_null|n|true|NOT NULL job_id","native_training_v87_outbox_kind_not_null|n|true|NOT NULL kind","native_training_v87_outbox_payload_not_null|n|true|NOT NULL payload","native_training_v87_outbox_pkey|p|true|PRIMARY KEY (id)"},
    };
    private static readonly Dictionary<string,string[]> Indexes=new()
    {
        ["native_training_v87_jobs"]=new[]{"CREATE UNIQUE INDEX native_training_v87_active_building ON public.native_training_v87_jobs USING btree (character_id, building_id) WHERE (state = ANY (ARRAY['queued'::text, 'ready'::text]))","CREATE UNIQUE INDEX native_training_v87_jobs_pkey ON public.native_training_v87_jobs USING btree (id)"},
        ["native_training_v87_outbox"]=new[]{"CREATE UNIQUE INDEX native_training_v87_outbox_job_id_kind_key ON public.native_training_v87_outbox USING btree (job_id, kind)","CREATE UNIQUE INDEX native_training_v87_outbox_pkey ON public.native_training_v87_outbox USING btree (id)"},
    };
    internal static void Verify(NpgsqlConnection db,NpgsqlTransaction tx,bool installed,NativeTrainingCountMigrationAdmission? admission)
    {
        foreach(var table in BaseColumns.Keys)
        {
            using(var relation=new NpgsqlCommand("SELECT relkind::text,relpersistence::text,relispartition,(SELECT count(*) FROM pg_catalog.pg_inherits WHERE inhrelid=c.oid OR inhparent=c.oid),relrowsecurity,relforcerowsecurity,(SELECT count(*) FROM pg_catalog.pg_trigger WHERE tgrelid=c.oid AND NOT tgisinternal),(SELECT count(*) FROM pg_catalog.pg_rewrite WHERE ev_class=c.oid) FROM pg_catalog.pg_class c JOIN pg_catalog.pg_namespace n ON n.oid=c.relnamespace WHERE n.nspname='public' AND c.relname=$1",db,tx))
            {
                relation.Parameters.AddWithValue(table);using var r=relation.ExecuteReader();
                if(!r.Read() || r.GetString(0)!="r" || r.GetString(1)!="p" || r.GetBoolean(2) || r.GetInt64(3)!=0 || r.GetBoolean(4) || r.GetBoolean(5) || r.GetInt64(6)!=0 || r.GetInt64(7)!=0 || r.Read())throw new InvalidDataException("Exact unpartitioned training table without custom triggers, rules or RLS required.");
            }
            var columns=new List<string>();
            using(var cmd=new NpgsqlCommand("SELECT a.attnum,a.attname,a.atttypid::text,a.atttypmod,a.attnotnull,a.attidentity::text,a.attgenerated::text,pg_catalog.pg_get_expr(d.adbin,d.adrelid),a.attisdropped FROM pg_catalog.pg_attribute a LEFT JOIN pg_catalog.pg_attrdef d ON d.adrelid=a.attrelid AND d.adnum=a.attnum WHERE a.attrelid=('public.' || $1)::regclass AND a.attnum>0 ORDER BY a.attnum",db,tx))
            {
                cmd.Parameters.AddWithValue(table);using var r=cmd.ExecuteReader();while(r.Read())
                {
                    if(r.GetBoolean(8))throw new InvalidDataException("Dropped training column rejected.");
                    columns.Add($"{r.GetInt16(0)}|{r.GetString(1)}|{r.GetString(2)}|{r.GetInt32(3)}|{r.GetBoolean(4).ToString().ToLowerInvariant()}|{r.GetString(5)}|{r.GetString(6)}|{(r.IsDBNull(7)?"":r.GetString(7))}");
                }
            }
            var expectedColumns=BaseColumns[table].Concat(installed && table=="native_training_v87_jobs"?new[]{"14|cancelled_ms|20|-1|false|||"}:Array.Empty<string>()).ToArray();
            if(!columns.SequenceEqual(expectedColumns))throw new InvalidDataException("Exact old/new training columns required.");
            var constraints=new List<string>();string? countName=null;
            using(var cmd=new NpgsqlCommand("SELECT conname,contype::text,convalidated,pg_catalog.pg_get_constraintdef(oid),conkey FROM pg_catalog.pg_constraint WHERE conrelid=('public.' || $1)::regclass ORDER BY conname",db,tx))
            {
                cmd.Parameters.AddWithValue(table);using var r=cmd.ExecuteReader();while(r.Read())
                {
                    var name=r.GetString(0);var kind=r.GetString(1);var definition=r.GetString(3);
                    if(table=="native_training_v87_jobs" && kind=="c" && !r.IsDBNull(4) && r.GetFieldValue<short[]>(4).Contains((short)6))
                    {
                        if(countName is not null || !r.GetBoolean(2))throw new InvalidDataException("Single validated training count constraint required.");
                        countName=name;
                        if(name=="native_training_v87_jobs_unit_count_check" && Norm(definition)==Norm("CHECK (((unit_count >= 1) AND (unit_count <= 20)))"))continue;
                        if(name==NativeTrainingBuildingLimits.CountConstraint)continue;
                        throw new InvalidDataException("Unapproved training count shape.");
                    }
                    constraints.Add($"{name}|{kind}|{r.GetBoolean(2).ToString().ToLowerInvariant()}|{definition}");
                }
            }
            var expected=BaseConstraints[table].ToList();
            if(table=="native_training_v87_jobs")
            {
                expected.Add("native_training_v87_jobs_state_check|c|true|CHECK ((state = ANY (ARRAY['queued'::text, 'ready'::text, 'claimed'::text"+(installed?", 'cancelled'::text":"")+"])))");
                // Both existing admitted schema-zero T1 host layouts; no new unit.
                var three="native_training_v87_jobs_unit_id_check|c|true|CHECK ((unit_id = ANY (ARRAY[1, 2, 3])))";
                var four="native_training_v87_jobs_unit_id_check|c|true|CHECK ((unit_id = ANY (ARRAY[1, 2, 3, 4])))";
                var actual=constraints.SingleOrDefault(c=>c.StartsWith("native_training_v87_jobs_unit_id_check|",StringComparison.Ordinal));
                if(actual is null || Norm(actual)!=Norm(three) && Norm(actual)!=Norm(four))throw new InvalidDataException("Known original unit check required.");expected.Add(actual);
                if(installed)expected.Add("native_training_cancellation_v1|c|true|CHECK (((state = 'cancelled'::text) = (cancelled_ms IS NOT NULL)))");
                if(countName is null || countName==NativeTrainingBuildingLimits.CountConstraint && (admission is null || !admission.IsAdmitted(db,tx)))throw new InvalidDataException("Authenticated existing count migration required.");
            }
            else expected.Add("native_training_v87_outbox_kind_check|c|true|CHECK ((kind = ANY (ARRAY['begin'::text, 'ready'::text, 'claim'::text"+(installed?", 'cancel'::text":"")+"])))");
            if(!constraints.Select(Norm).Order().SequenceEqual(expected.Select(Norm).Order()))throw new InvalidDataException("Exact old/new training constraints required.");
            var indexes=new List<string>();
            using(var cmd=new NpgsqlCommand("SELECT pg_catalog.pg_get_indexdef(i.indexrelid),i.indisvalid,i.indisready FROM pg_catalog.pg_index i WHERE i.indrelid=('public.' || $1)::regclass",db,tx))
            {cmd.Parameters.AddWithValue(table);using var r=cmd.ExecuteReader();while(r.Read()){if(!r.GetBoolean(1)||!r.GetBoolean(2))throw new InvalidDataException("Valid training index required.");indexes.Add(r.GetString(0));}}
            if(!indexes.Select(Norm).Order().SequenceEqual(Indexes[table].Select(Norm).Order()))throw new InvalidDataException("Exact training indexes required.");
        }
    }
}
