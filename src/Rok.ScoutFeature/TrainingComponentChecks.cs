using Npgsql;
using Rok.TrainingV105;
using Rok.PowerV131;
using Rok.Persistence;
using Rok.TrainingWireV105;
using System.Text.Json;

public static class TrainingComponentChecks
{
    public static void ValidateRecoveryTarget(string receiptPath,string purpose="training-component")
    {
        using var document=JsonDocument.Parse(File.ReadAllBytes(receiptPath));
        var receipt=document.RootElement;
        var connection=new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION")??throw new InvalidDataException("Explicit component connection required"));
        var database=receipt.GetProperty("database").GetString();
        var parent=receipt.GetProperty("parentDatabase").GetString();
        if(connection.Host!="127.0.0.1" || connection.Port!=15432 || connection.Username!="rok_admin" ||
           connection.Database!=database || database==parent || database is null ||
           !System.Text.RegularExpressions.Regex.IsMatch(database,"^rok_dgwt_[0-9a-f]{32}$") ||
           receipt.GetProperty("purpose").GetString()!=purpose ||
           !receipt.GetProperty("cloneVerified").GetBoolean())
            throw new InvalidDataException("A matching disposable training-component clone receipt is required before fixture writes");
        var parentPath=receipt.GetProperty("parentReceipt").GetString()!;
        var hash=Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(parentPath))).ToLowerInvariant();
        using var parentDocument=JsonDocument.Parse(File.ReadAllBytes(parentPath));
        if(hash!=receipt.GetProperty("parentReceiptSha256").GetString() || parentDocument.RootElement.GetProperty("database").GetString()!=parent)
            throw new InvalidDataException("Disposable component clone provenance differs");
    }
    // No connection, fixture mutation, native process or network required.
    public static int RunBarracks2Pure(string catalogue)
    {
        var checks=0;
        void Need(bool value,string why){if(!value)throw new InvalidDataException(why);checks++;}
        var limits=NativeTrainingBuildingLimits.Load(catalogue);
        var basis=new TrainingRule("pure-original-infantry",50,50,15,20);
        Need(JsonSerializer.Serialize(basis)=="{\"Revision\":\"pure-original-infantry\",\"Food\":50,\"Wood\":50,\"Seconds\":15,\"Capacity\":20,\"UnitId\":1,\"BuildingType\":9,\"BuildingLevel\":1}","Legacy no-reader serialized terms remain byte-identical");
        var l1=NativeTrainingBuildingLimits.Admit(basis,limits,"9",1,1,0)!;
        var l2=NativeTrainingBuildingLimits.Admit(basis,limits,"9",2,1,0)!;
        Need(l1.Capacity==20 && l2.Capacity==50,"Exact original capacities");
        foreach(var item in new[]{(l1,20L,true),(l1,21L,false),(l2,50L,true),(l2,51L,false),(l2,0L,false),(l2,-1L,false),(l2,long.MaxValue,false)})
            Need((item.Item2>=1 && item.Item2<=item.Item1.Capacity)==item.Item3,"Count boundary");
        Need(l2.Food==50 && l2.Wood==50 && l2.Seconds==15 && checked(l2.Food*50)==2500 && checked(l2.Wood*50)==2500 && checked(l2.Seconds*50*1000)==750000,"No bonus original terms");
        Need(l2.BuildingLevel==2 && l2.BuildingLimit is {RowId:2,UnitId:1,BuildingType:9,Schema:0,Capacity:50} && l2.BuildingLimit.SourceSha256==NativeTrainingBuildingLimits.CatalogueSha256,"Actual source row frozen");
        Need(l2.BaseRevision==basis.Revision && l2.Revision==basis.Revision+"|"+NativeTrainingBuildingLimits.Revision+":row2","Composite terms revision");
        foreach(var item in new[]{("9",0,1,0),("9",3,1,0),("9",2,0,0),("9",2,2,0),("9",2,1,1),("10",2,1,0),("09",2,1,0)})
            Need(NativeTrainingBuildingLimits.Admit(basis,limits,item.Item1,item.Item2,item.Item3,item.Item4) is null,"Unadmitted building state/schema/type/level");
        Need(ReferenceEquals(NativeTrainingBuildingLimits.Admit(basis,null,"9",1,1,0),basis) && NativeTrainingBuildingLimits.Admit(basis,null,"9",2,1,0) is null,"No reader retains exact level1 behavior");
        var cavalry=new TrainingRule("pure-cavalry",60,40,15,20,2,10,1);
        Need(ReferenceEquals(NativeTrainingBuildingLimits.Admit(cavalry,limits,"10",1,1,0),cavalry) && NativeTrainingBuildingLimits.Admit(cavalry,limits,"10",2,1,0) is null,"Other units not broadened");
        var json=JsonSerializer.Serialize(l2);
        var frozen=JsonSerializer.Deserialize<TrainingRule>(json)!;
        _=NativeTrainingBuildingLimits.Admit(basis with {Revision="later-revision"},limits,"9",1,1,0);
        Need(frozen==l2 && frozen.Capacity==50 && frozen.Revision==l2.Revision,"Frozen JSON roundtrip independent of later level/configuration");
        try{NativeTrainingBuildingLimits.Admit(basis with {Food=49},limits,"9",2,1,0);throw new Exception("Altered basis accepted");}
        catch(InvalidDataException){checks++;}
        Console.WriteLine(JsonSerializer.Serialize(new{verified=true,checks,nativeClientAccepted=false,databaseExecuted=false,scope="pure-original-barracks-level1-level2-reader-contract"}));
        return checks;
    }
    // Pure contracts only: no DB ownership, transaction or ledger-read claim.
    public static int RunReplayAdmissionPure(string catalogue)
    {
        var checks=0;
        void Need(bool value,string why){if(!value)throw new InvalidDataException(why);checks++;}
        var basis=new TrainingRule("pure-original-frozen",50,50,15,20);
        var limits=NativeTrainingBuildingLimits.Load(catalogue);
        var terms=NativeTrainingBuildingLimits.Admit(basis,limits,"9",2,1,0)!;
        var job=new TrainingJob(7,1,1,"pure-barracks2",1,1,1000,16000,15000,"queued",terms.Revision,JsonSerializer.Serialize(terms));
        TrainingResult Replay(TrainingJob pending,int unit=1,long count=1)=>NativeTrainingBuildingLimits.ReplayPending(pending,1,1,"pure-barracks2",unit,count);
        Need(Replay(job) is {Success:true,Replayed:true} && ReferenceEquals(Replay(job).Job,job),"Matching authenticated frozen intent returns exact original job");
        Need(Replay(job with {State="ready"}).Replayed,"Ready intent replays without regenerating terms");
        Need(Replay(job,1,2) is {Success:false,Replayed:false,Reason:"building-busy"} && Replay(job,1,2).Job==job,"Count mismatch busy");
        Need(Replay(job,2,1) is {Success:false,Replayed:false,Reason:"building-busy"},"Unit mismatch busy");
        foreach(var foreign in new[]{job with {Account=2},job with {Character=2},job with {Building="foreign"},job with {State="claimed"},job with {State="unknown"}})
            Need(Replay(foreign) is {Success:false,Replayed:false,Job:null},"Foreign/inactive row cannot confer replay or leak terms");
        foreach(var level in new[]{0,1,3})
        {
            Need(NativeTrainingBuildingLimits.Admit(basis,limits,"9",level,2,0) is null && Replay(job).Replayed,"Unadmitted current building state/level does not change frozen replay contract");
        }
        Need(NativeTrainingBuildingLimits.Admit(basis,null,"9",2,1,0) is null && Replay(job).Replayed,"Reader opt-out denies NEW L2 admission, not frozen replay");
        var fifty=job with {Count=50,Total=750000,Due=751000};
        Need(Replay(fifty,1,50).Replayed && Replay(fifty,1,50).Job!.RuleJson==job.RuleJson,"Count50 replay preserves frozen source terms without new admission");
        foreach(var legacyRule in new[]{basis,new TrainingRule("legacy-cavalry",60,40,15,20,2,10,1),new TrainingRule("legacy-archery",40,60,15,20,3,11,1),new TrainingRule("legacy-siege",60,60,15,20,4,12,1)})
        {
            var legacy=job with {Unit=legacyRule.UnitId,RuleRevision=legacyRule.Revision,RuleJson=JsonSerializer.Serialize(legacyRule)};
            Need(Replay(legacy,legacy.Unit,1).Replayed,"Historical no-provenance original T1 job replay remains readable");
        }
        foreach(var malformed in new[]{job with {RuleJson="{}"},job with {RuleJson="null"},job with {RuleJson="[]"},job with {RuleJson="{"},job with {RuleJson=JsonSerializer.Serialize(terms with {Food=49})},job with {RuleJson=JsonSerializer.Serialize(terms with {Wood=49})},job with {RuleJson=JsonSerializer.Serialize(terms with {Seconds=14})},job with {RuleRevision="drift"},job with {Total=14999},job with {Due=16001},job with {Count=0},job with {Count=51},job with {Count=long.MaxValue},job with {Start=long.MaxValue},job with {Unit=2},job with {RuleJson=JsonSerializer.Serialize(terms with {BaseRevision=null})},job with {RuleJson=JsonSerializer.Serialize(terms with {BuildingLimit=null})},job with {RuleJson=JsonSerializer.Serialize(terms with {BuildingLimit=terms.BuildingLimit! with {SourceSha256="drift"}})}})
            Need(Replay(malformed) is {Success:false,Replayed:false,Job:null},"Malformed/drifted/overflow frozen original terms cannot authenticate");
        var unknownTerms=job.RuleJson[..^1]+",\"UnacceptedBonus\":1}";
        Need(Replay(job with {RuleJson=unknownTerms}) is {Success:false,Job:null},"Unknown frozen terms must not silently deserialize away");
        // Deserialization defaults must never fill missing frozen terms.
        var legacyJson=JsonSerializer.Serialize(basis);
        foreach(var missing in new[]{"UnitId","BuildingType","BuildingLevel","Food","Wood","Seconds","Capacity","Revision"})
        {
            using var document=JsonDocument.Parse(legacyJson);
            var remaining=document.RootElement.EnumerateObject().Where(p=>p.Name!=missing).ToDictionary(p=>p.Name,p=>p.Value.Clone());
            Need(Replay(job with {RuleRevision=basis.Revision,RuleJson=JsonSerializer.Serialize(remaining)}) is {Success:false,Job:null},"Missing legacy required term rejected: "+missing);
        }
        bool Authenticate(object[] a)=>NativeTrainingBuildingLimits.AuthenticateCountMigration((string)a[0],(string)a[1],(bool)a[2],(bool)a[3],(string)a[4],(string)a[5],(string)a[6],(string)a[7],(bool)a[8],(string)a[9],(string)a[10],(string)a[11],(string)a[12]);
        // Deliberately synthetic values, NOT migration identifiers or DB evidence.
        var evidence=new object[]{"fixture-rendered-expression","fixture-rendered-expression",true,false,"fixture-coordinator-id","fixture-coordinator-id",new string('a',64),new string('a',64),true,"public","native_training_v87_jobs",NativeTrainingBuildingLimits.CountConstraint,"c"};
        Need(Authenticate(evidence),"Pure exact approved migration-evidence contract");
        foreach(var invalid in new (int Index,object Value)[]{(3,true),(0,""),(1,"true"),(2,false),(4,""),(5,"other-id"),(6,""),(6,new string('A',64)),(7,new string('b',64)),(8,false),(9,"other-schema"),(10,"other-table"),(11,"other-constraint"),(12,"u")})
        {var mutated=(object[])evidence.Clone();mutated[invalid.Index]=invalid.Value;Need(!Authenticate(mutated),"Unverified expression/residual/ledger/schema evidence rejected: "+invalid.Index);}
        Console.WriteLine(JsonSerializer.Serialize(new{verified=true,checks,databaseExecuted=false,nativeClientAccepted=false,migrationReaderWired=false,scope="pure-frozen-pending-replay-and-migration-authentication-contract"}));
        return checks;
    }

    // These catalog snapshots are pure fixtures; OIDs are not DB evidence.
    public static int RunAuthenticatedCountPure(string ddlPath,string expressionPath)
    {
        var checks=0;void Need(bool ok,string why){if(!ok)throw new InvalidDataException(why);checks++;}
        var authority=NativeTrainingCountMigrationAdmission.FromCoordinatorPins(ddlPath,expressionPath);
        var expression=File.ReadAllText(expressionPath);
        var target=new NativeTrainingCountMigrationAdmission.CatalogConstraint(41,40,"public",NativeTrainingBuildingLimits.CountConstraint,"c",true,new short[]{6},expression);
        var other=new NativeTrainingCountMigrationAdmission.CatalogConstraint(42,40,"public","fixture_non_count","c",true,new short[]{9},"(total_ms > 0)");
        var ledger=new[]{new NativeTrainingCountMigrationAdmission.LedgerEntry(1002,NativeTrainingCountMigrationAdmission.DdlSha256)};
        bool Admit(NativeTrainingCountMigrationAdmission.CatalogConstraint[] rows,uint oid=40,string schema="public",string table="native_training_v87_jobs",short column=6,uint type=20,
            NativeTrainingCountMigrationAdmission.LedgerEntry[]? revisions=null)=>authority.AuthenticateCatalog(oid,schema,table,column,type,rows,revisions??ledger);
        Need(Admit(new[]{target,other}),"Exact parent rendered expression/catalog/ledger is admitted by actual reader helper");
        Need(!Admit(new[]{target,other,target with {Oid=43,Name="residual",Expression="(unit_count <= 20)"}}),"Residual catalog member CHECK must deny actual reader");
        foreach(var changed in new[]{target with {Validated=false},target with {Expression="true"},target with {Expression=expression+" "},target with {Name="wrong"},target with {Type="u"},target with {RelationOid=99},target with {Namespace="private"},target with {Columns=null},target with {Columns=Array.Empty<short>()},target with {Columns=new short[]{9}},target with {Oid=0}})
            Need(!Admit(new[]{changed,other}),"Drifted target catalog identity/expression/type/validation/membership denied");
        Need(!Admit(new[]{target,target with {Oid=43}}),"Duplicate named target denied");
        Need(!Admit(new[]{target,other with {Oid=target.Oid}}),"Duplicate inventory OID denied");
        Need(!Admit(Array.Empty<NativeTrainingCountMigrationAdmission.CatalogConstraint>()),"Missing catalog target denied");
        foreach(var r in new[]{Array.Empty<NativeTrainingCountMigrationAdmission.LedgerEntry>(),new[]{ledger[0] with {Revision=1001}},new[]{ledger[0] with {Checksum=new string('a',64)}},new[]{ledger[0] with {Checksum=ledger[0].Checksum.ToUpperInvariant()}},new[]{ledger[0],ledger[0]}})
            Need(!Admit(new[]{target,other},revisions:r),"Missing/wrong/duplicate locked1002 ledger denied");
        Need(!Admit(new[]{target,other},oid:0) && !Admit(new[]{target,other},oid:99),"Missing/wrong exact relation OID denied");
        Need(!Admit(new[]{target,other},schema:"private") && !Admit(new[]{target,other},table:"other"),"Wrong namespace/relation denied");
        Need(!Admit(new[]{target,other},column:0) && !Admit(new[]{target,other},column:-1) && !Admit(new[]{target,other},column:5),"Missing/dropped/wrong actual attnum denied");
        Need(!Admit(new[]{target,other},type:23),"Count must be original bigint attribute");
        var scratch=Path.Combine(AppContext.BaseDirectory,"pin-negative.txt");File.WriteAllText(scratch,"true");
        try{NativeTrainingCountMigrationAdmission.FromCoordinatorPins(ddlPath,scratch);throw new Exception("Arbitrary expression pin accepted");}catch(InvalidDataException){checks++;}
        try{NativeTrainingCountMigrationAdmission.FromCoordinatorPins(scratch,expressionPath);throw new Exception("Arbitrary DDL pin accepted");}catch(InvalidDataException){checks++;}
        Need(typeof(NativeTrainingCountMigrationAdmission).IsSealed && typeof(NativeTrainingCountMigrationAdmission).GetConstructors().Length==0,"Authority cannot be constructed from request booleans or arbitrary hashes");
        Need(typeof(TrainingStore).GetConstructors().Any(c=>c.GetParameters().Length==7 && c.GetParameters()[3].ParameterType==typeof(NativeTrainingBuildingLimits)),"Original seven-parameter CLR constructor must survive typed opt-in addition");
        Console.WriteLine(JsonSerializer.Serialize(new{verified=true,checks,databaseExecuted=false,nativeClientAccepted=false,scope="actual-reader-control-helper-with-parent-pinned-expression"}));return checks;
    }

    public static int RunBarracks2WirePure(string schemaPath)
    {
        var old=Environment.GetEnvironmentVariable("ROK_PROTOCOL_SCHEMA_PATH");
        Environment.SetEnvironmentVariable("ROK_PROTOCOL_SCHEMA_PATH",schemaPath);
        try
        {
            var checks=0;void Need(bool value,string why){if(!value)throw new InvalidDataException(why);checks++;}
            var protocol=new VersionedProtocolAdapter(schemaPath);
            // Pure projection fixture only; never invoke Reply/Snapshot on null store.
            var wire=new NativeTrainingWire(protocol,null!);
            var begin=protocol.Frame("ApiTrainingBeginReq",new Dictionary<string,object?>{["BuildingId"]="pure-barracks2",["UnitId"]=1,["UnitCount"]=50L,["Seckill"]=false,["Discount"]=false});
            Need(protocol.TryDecodeFrame(begin,out var request,out var consumed) && consumed==begin.Length && request!.ApiId==300 && request.Fields!["UnitCount"] is long n && n==50,"Original int64 count50 begin descriptor");
            var end=protocol.Frame("ApiTrainingEndReq",new Dictionary<string,object?>{["buildingId"]="pure-barracks2"});
            Need(protocol.TryDecodeFrame(end,out request,out consumed) && consumed==end.Length && request!.ApiId==303 && (string)request.Fields!["buildingId"]! =="pure-barracks2","Original lowercase claim field");
            var job=new TrainingJob(1,1,1,"pure-barracks2",1,50,0,750000,750000,"queued","pure-fixture","{}");
            var status=wire.Status(job);
            Need(status["UnitCount"] is long count && count==50 && status["TotalTime"] is long total && total==750000,"Unchanged wire projects frozen count/total");
            var bytes=wire.Sync(new TrainingSnapshot(1,new[]{job},7500,7500,50,new[]{new TrainingUnitStock(1,50)}));var offset=0;
            foreach(var name in new[]{"ApiTrainingStatusNtf","ApiResourceNtf","ApiCastleDetailTroopNtf"})
            {Need(protocol.TryDecodeFrame(bytes[offset..],out var frame,out consumed) && consumed>0 && frame!.ApiName==name,"Original sync ordering/descriptor");offset+=consumed;}
            Need(offset==bytes.Length,"Complete sync consumed");
            Need(wire.Handles(304) && wire.Handles(306) && wire.Handles(308) && !wire.Handles(999),"Existing forbidden dispatch coverage unchanged");
            Console.WriteLine(JsonSerializer.Serialize(new{verified=true,checks,nativeClientAccepted=false,databaseExecuted=false,scope="pure-original-training-wire-descriptors"}));return checks;
        }
        finally{Environment.SetEnvironmentVariable("ROK_PROTOCOL_SCHEMA_PATH",old);}
    }
    // IMPLEMENTED / COMPILED, NOT EXECUTED by training-fix worker.
    // Fresh purpose-verified clone only. Leaves its one real pending job intact.
    // This count1 regression needs NO >20 migration authentication.
    public static int RunPendingReplayDatabase(string receipt,string catalogue,TrainingRule basis,IReadOnlyList<TrainingRule> additionalRules)
    {
        ValidateRecoveryTarget(receipt,"training-barracks2-component");
        var connection=Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION")!;
        var checks=0;void Need(bool value,string why){if(!value)throw new InvalidDataException(why);checks++;}
        using var db=new NpgsqlConnection(connection);db.Open();
        object? Sql(string text,params object[] values)
        {using var cmd=new NpgsqlCommand(text,db);foreach(var value in values)cmd.Parameters.Add(new NpgsqlParameter{Value=value});return cmd.ExecuteScalar();}
        var building=Sql("SELECT id FROM buildings WHERE character_id=1 AND kind='9' AND level=2 AND state=1 AND native_schema=0 ORDER BY id LIMIT 1") as string??throw new InvalidDataException("Owned completed L2 barracks fixture required");
        void NoClaim(NpgsqlConnection _,NpgsqlTransaction __,long ___,long ____,long _____)=>throw new InvalidOperationException("Unexpected claim in pending replay regression");
        using var enabled=new TrainingStore(connection,basis,additionalRules,NativeTrainingBuildingLimits.Load(catalogue),NoClaim);
        var before=enabled.Snapshot(1,1);Need(before.Jobs.Length==0,"Fresh clone must have no active training: do not reset existing jobs");
        long Events()=>(long)Sql("SELECT count(*) FROM native_training_v87_outbox WHERE character_id=1")!;
        var beforeEvents=Events();
        var started=enabled.Begin(1,1,building,1,1,false,false);
        Need(started is {Success:true,Replayed:false,Job:not null},"Start actual count1 pending job");var job=started.Job!;
        var afterStart=enabled.Snapshot(1,1);
        Need(afterStart.Food==before.Food-50 && afterStart.Wood==before.Wood-50 && Events()==beforeEvents+1,"Original debit and begin event once");
        using var optedOut=new TrainingStore(connection,basis with {Revision=basis.Revision+":later"},additionalRules,NoClaim);
        void Replay()
        {
            var result=optedOut.Begin(1,1,building,1,1,false,false);
            Need(result is {Success:true,Replayed:true} && result.Job==job,"Authenticated pending replay after building/config/reader changes retains exact frozen job");
            var after=enabled.Snapshot(1,1);
            Need(after.Food==afterStart.Food && after.Wood==afterStart.Wood && after.Stock==afterStart.Stock && after.Cursor==afterStart.Cursor && after.Jobs.Single()==job && Events()==beforeEvents+1,"Replay changes no resource/stock/job/outbox state");
        }
        Replay();
        foreach(var changed in new[]{(1,1,0,"9"),(3,1,0,"9"),(2,2,0,"9"),(2,1,1,"9"),(2,1,0,"10")})
        {
            try{Sql("UPDATE buildings SET level=$2,state=$3,native_schema=$4,kind=$5 WHERE character_id=1 AND id=$1",building,changed.Item1,changed.Item2,changed.Item3,changed.Item4);Replay();}
            finally{Sql("UPDATE buildings SET level=2,state=1,native_schema=0,kind='9' WHERE character_id=1 AND id=$1",building);}
        }
        try{Sql("UPDATE buildings SET state=NULL WHERE character_id=1 AND id=$1",building);Replay();}
        finally{Sql("UPDATE buildings SET state=1 WHERE character_id=1 AND id=$1",building);}
        Need(optedOut.Begin(1,1,building,1,2,false,false) is {Success:false,Reason:"building-busy"},"Changed count intent busy after opt-out");
        Need(optedOut.Begin(1,1,building,2,1,false,false) is {Success:false,Reason:"building-busy"},"Changed unit intent busy even if new unit not configured");
        Need(!optedOut.Begin(1,1,building,1,1,true,false).Success && !optedOut.Begin(1,1,building,1,1,false,true).Success,"Unsupported flags never replay");
        try{optedOut.Begin(2,1,building,1,1,false,false);throw new InvalidDataException("Foreign character accepted");}catch(UnauthorizedAccessException){checks++;}
        Need(!optedOut.Begin(2,2,building,1,1,false,false).Success,"Foreign building not found in owned other character");
        foreach(var malformed in new[]{"{}","null",JsonSerializer.Serialize(JsonSerializer.Deserialize<TrainingRule>(job.RuleJson)! with {Food=49})})
        {
            try
            {
                Sql("UPDATE native_training_v87_jobs SET rule_json=$2::jsonb WHERE id=$1",job.Id,malformed);
                Need(optedOut.Begin(1,1,building,1,1,false,false) is {Success:false,Replayed:false,Job:null,Reason:"invalid-pending-training"},"Malformed frozen terms fail before debit/events");
                var rejected=enabled.Snapshot(1,1);
                Need(rejected.Food==afterStart.Food && rejected.Wood==afterStart.Wood && rejected.Stock==afterStart.Stock && rejected.Cursor==afterStart.Cursor && Events()==beforeEvents+1,"Malformed replay leaves resources/events unchanged");
            }
            finally{Sql("UPDATE native_training_v87_jobs SET rule_json=$2::jsonb WHERE id=$1",job.Id,job.RuleJson);}
        }
        Replay();
        Console.WriteLine(JsonSerializer.Serialize(new{verified=true,checks,databaseExecuted=true,nativeClientAccepted=false,scope="disposable-count1-pending-replay-regression"}));return checks;
    }

    // UNEXECUTED here: coordinator supplies a verified disposable clone and
    // applies the reviewed opt-in count migration before invoking this method.
    public static int RunBarracks2Database(string receipt,string catalogue,TrainingRule basis,IReadOnlyList<TrainingRule> additionalRules,Action<NpgsqlConnection,NpgsqlTransaction,long,long,long> claimObserver,Func<long,long,long> readPower,bool expectMissingCountMigration=false,NativeTrainingCountMigrationAdmission? countAdmission=null)
    {
        ValidateRecoveryTarget(receipt,"training-barracks2-component");
        var connection=Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION")!;
        var limits=NativeTrainingBuildingLimits.Load(catalogue);var checks=0;
        void Need(bool value,string why){if(!value)throw new InvalidDataException(why);checks++;}
        using var db=new NpgsqlConnection(connection);db.Open();
        object? Sql(string text,params object[] values)
        {using var cmd=new NpgsqlCommand(text,db);foreach(var value in values)cmd.Parameters.Add(new NpgsqlParameter{Value=value});return cmd.ExecuteScalar();}
        // Fixed owned fixture identity is the same as existing component checks.
        const long account=1,character=1;
        var building=Sql("SELECT id FROM buildings WHERE character_id=1 AND kind='9' AND state=1 AND native_schema=0 AND level IN (1,2) ORDER BY id LIMIT 1") as string??throw new InvalidDataException("Owned completed barracks fixture required");
        var clock=new Clock();
        using var training=new TrainingStore(connection,basis,additionalRules,limits,claimObserver,clock,countAdmission:countAdmission);
        Need(training.Snapshot(account,character).Jobs.Length==0,"Fixture must have no existing training; do not reset jobs");
        var countMigrationPresent=Sql("SELECT EXISTS(SELECT 1 FROM pg_constraint WHERE conrelid='public.native_training_v87_jobs'::regclass AND conname=$1 AND contype='c' AND convalidated)",NativeTrainingBuildingLimits.CountConstraint) is true;
        if(expectMissingCountMigration)
        {
            Need(!countMigrationPresent,"Missing-migration fixture must retain original count constraint");
            Sql("UPDATE buildings SET level=2 WHERE character_id=1 AND id=$1",building);
            var missingBefore=training.Snapshot(account,character);var missingEvents=(long)Sql("SELECT count(*) FROM native_training_v87_outbox WHERE character_id=1")!;
            var rejected=training.Begin(account,character,building,1,50,false,false);var missingAfter=training.Snapshot(account,character);
            Need(!rejected.Success && rejected.Reason=="training-count-migration-required","Missing migration rejected before debit");
            Need(missingBefore.Food==missingAfter.Food && missingBefore.Wood==missingAfter.Wood && missingAfter.Jobs.Length==0 && (long)Sql("SELECT count(*) FROM native_training_v87_outbox WHERE character_id=1")! ==missingEvents,"Missing migration leaves resources/jobs/outbox unchanged");
            Console.WriteLine(JsonSerializer.Serialize(new{verified=true,checks,databaseExecuted=true,nativeClientAccepted=false,scope="disposable-barracks2-missing-count-migration"}));return checks;
        }
        Need(countMigrationPresent && countAdmission is not null,"Explicit typed parent authority and reviewed count migration required");
        void Building(int level,int state=1,int schema=0,string kind="9")=>Sql("UPDATE buildings SET level=$2,state=$3,native_schema=$4,kind=$5 WHERE character_id=1 AND id=$1",building,level,state,schema,kind);
        void Resources(long food,long wood){Sql("UPDATE resources SET amount=$2 WHERE character_id=$1 AND kind='food'",character,food);Sql("UPDATE resources SET amount=$2 WHERE character_id=$1 AND kind='wood'",character,wood);}
        long Events()=>(long)Sql("SELECT count(*) FROM native_training_v87_outbox WHERE character_id=1")!;
        Building(1);Resources(10000,10000);
        Need(!training.Begin(account,character,building,1,21,false,false).Success,"L1 rejects21");
        var l1=training.Begin(account,character,building,1,20,false,false);Need(l1.Success && l1.Job!.Total==300000,"L1 admits20 with original duration");
        Building(2);Need(JsonSerializer.Deserialize<TrainingRule>(training.Snapshot(account,character).Jobs.Single().RuleJson)!.Capacity==20,"Upgrade during L1 job does not replace frozen capacity");
        clock.Current=DateTimeOffset.FromUnixTimeMilliseconds(l1.Job!.Due);Need(training.Claim(account,character,building).Success,"L1 original claim retained after level upgrade");
        using(var legacy=new TrainingStore(connection,basis,additionalRules,claimObserver,clock))
            Need(!legacy.Begin(account,character,building,1,1,false,false).Success,"No-reader L2 remains failclosed");
        foreach(var invalid in new[]{(0,1,0,"9"),(3,1,0,"9"),(2,0,0,"9"),(2,2,0,"9"),(2,1,1,"9"),(2,1,0,"10")})
        {Building(invalid.Item1,invalid.Item2,invalid.Item3,invalid.Item4);var invalidBefore=training.Snapshot(account,character);Need(!training.Begin(account,character,building,1,1,false,false).Success && training.Snapshot(account,character).Food==invalidBefore.Food,"Invalid building cannot debit");}
        Building(2);Sql("UPDATE buildings SET state=NULL WHERE character_id=1 AND id=$1",building);
        Need(!training.Begin(account,character,building,1,1,false,false).Success,"Unknown nullable state fails closed");Building(2);
        try{training.Begin(2,character,building,1,1,false,false);throw new InvalidDataException("Foreign owner accepted");}catch(UnauthorizedAccessException){checks++;}
        Need(!training.Begin(2,2,building,1,1,false,false).Success,"Foreign building rejected for owned other character");
        Need(!training.Begin(account,character,building,2,1,false,false).Success,"Wrong unit/building pair");
        Need(!training.Begin(account,character,building,1,51,false,false).Success,"L2 rejects51");
        Need(!training.Begin(account,character,building,1,1,true,false).Success && !training.Begin(account,character,building,1,1,false,true).Success,"Instant/discount rejected");
        Resources(49,10000);Need(!training.Begin(account,character,building,1,1,false,false).Success && training.Snapshot(account,character).Food==49,"Food shortage no debit");
        Resources(10000,49);Need(!training.Begin(account,character,building,1,1,false,false).Success && training.Snapshot(account,character).Wood==49,"Wood shortage no debit");
        Resources(10000,10000);var beforeRollback=training.Snapshot(account,character);var beforeEvents=Events();
        using(var failing=new TrainingStore(connection,basis,additionalRules,limits,claimObserver,clock,(_,_,_)=>throw new InvalidOperationException("begin-rollback"),countAdmission))
        {try{failing.Begin(account,character,building,1,50,false,false);throw new InvalidDataException("Begin rollback missing");}catch(InvalidOperationException e) when(e.Message=="begin-rollback"){checks++;}}
        var rolledBack=training.Snapshot(account,character);
        Need(rolledBack.Food==beforeRollback.Food && rolledBack.Wood==beforeRollback.Wood && rolledBack.Stock==beforeRollback.Stock && rolledBack.Jobs.Length==0 && Events()==beforeEvents,"Begin rollback resources/job/outbox");
        Resources(50,50);
        var race=new[]{Task.Run(()=>training.Begin(account,character,building,1,1,false,false)),Task.Run(()=>training.Begin(account,character,building,1,2,false,false))};Task.WaitAll(race);
        Need(race.Count(r=>r.Result.Success && !r.Result.Replayed)==1 && training.Snapshot(account,character).Food==0 && training.Snapshot(account,character).Wood==0,"Last resources consumed once under concurrent requests");
        clock.Current=DateTimeOffset.FromUnixTimeMilliseconds(training.Snapshot(account,character).Jobs.Single().Due);Need(training.Claim(account,character,building).Success,"Race task cleanup via real claim");
        Resources(10000,10000);var before=training.Snapshot(account,character);var oldPower=readPower(account,character);var eventsBeforeFifty=Events();
        var begin=training.Begin(account,character,building,1,50,false,false);Need(begin.Success,"L2 admits50 after explicit migration");var job=begin.Job!;
        var terms=JsonSerializer.Deserialize<TrainingRule>(job.RuleJson)!;
        Need(terms.BuildingLimit is {Level:2,Capacity:50} && terms.Food==50 && terms.Wood==50 && terms.Seconds==15 && job.Total==750000 && job.RuleRevision==terms.Revision,"Actual durable terms/source/revision");
        Need(training.Begin(account,character,building,1,50,false,false).Replayed && !training.Begin(account,character,building,1,49,false,false).Success && training.Snapshot(account,character).Food==before.Food-2500 && training.Snapshot(account,character).Wood==before.Wood-2500,"Repeat begin costs once, changed intent busy");
        Need(readPower(account,character)==oldPower,"No power at begin");
        Need(!training.Claim(account,character,building).Success,"Premature claim rejected");
        // Fixture represents later building/config change, not a native upgrade.
        Building(1);var powerBeforeClaim=readPower(account,character);clock.Current=DateTimeOffset.FromUnixTimeMilliseconds(job.Due);
        using(var failing=new TrainingStore(connection,basis,additionalRules,limits,(_,_,_,_,_)=>throw new InvalidOperationException("claim-rollback"),clock))
        {try{failing.Claim(account,character,building);throw new InvalidDataException("Claim rollback missing");}catch(InvalidOperationException e) when(e.Message=="claim-rollback"){checks++;}}
        Need(training.Snapshot(account,character).Stock==before.Stock && training.Snapshot(account,character).Jobs.Single().State=="queued" && readPower(account,character)==powerBeforeClaim,"Ready/stock/claim observer rollback");
        Need(training.AdvanceDue()==1 && training.AdvanceDue()==0,"Durable ready transition once");
        using(var reopened=new TrainingStore(connection,basis with {Revision=basis.Revision+":later"},additionalRules,claimObserver,clock))
        {
            Need(reopened.Begin(account,character,building,1,50,false,false) is {Success:true,Replayed:true} && reopened.Begin(account,character,building,1,50,false,false).Job==training.Snapshot(account,character).Jobs.Single(),"Count50 ready pending Begin replays after building downgrade and reader opt-out");
            Need(reopened.Snapshot(account,character).Jobs.Single().RuleRevision==job.RuleRevision && reopened.Snapshot(account,character).Jobs.Single().Total==job.Total,"Reopen freezes terms without reader");
            var claims=Enumerable.Range(0,8).Select(_=>Task.Run(()=>reopened.Claim(account,character,building))).ToArray();Task.WaitAll(claims);
            Need(claims.All(c=>c.Result.Success) && claims.Count(c=>!c.Result.Replayed)==1,"Concurrent claims deliver once after level/config change");
            Need(reopened.Snapshot(account,character).Stock==before.Stock+50 && reopened.Claim(account,character,building).Replayed && readPower(account,character)==powerBeforeClaim+50,"Repeat claim has no second stock delivery or power event");
        }
        Need(Events()==eventsBeforeFifty+3 && (long)Sql("SELECT count(*) FROM native_power_v105_events WHERE character_id=1 AND job_id=$1 AND kind='training-claim'",job.Id)! ==1,"Exactly begin/ready/claim outbox and one power event");
        Building(2);Console.WriteLine(JsonSerializer.Serialize(new{verified=true,checks,databaseExecuted=true,nativeClientAccepted=false,scope="disposable-barracks2-component"}));return checks;
    }
    private sealed class Clock:TimeProvider
    {public DateTimeOffset Current=DateTimeOffset.UtcNow;public override DateTimeOffset GetUtcNow()=>Current;}
    public static void Run(string legacy,string feature,string catalogue,Rok.ProtocolInputs.VerifiedNativeProtocolInput? recoveredProtocol=null,RecoveredNativeRules? recoveredRules=null)
    {
        var count=0;
        void Need(bool value,string why){if(!value)throw new InvalidDataException(why);count++;}
        var connection=Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION")!;
        using var db=new NpgsqlConnection(connection);db.Open();
        object? Sql(string text,params object[] values)
        {using var cmd=new NpgsqlCommand(text,db);foreach(var value in values)cmd.Parameters.Add(new NpgsqlParameter{Value=value});return cmd.ExecuteScalar();}
        long Balance(long character,string kind)=>(long)Sql("SELECT amount FROM resources WHERE character_id=$1 AND kind=$2",character,kind)!;
        void Set(long character,string kind,long value)=>Sql("UPDATE resources SET amount=$3 WHERE character_id=$1 AND kind=$2",character,kind,value);
        var old=Environment.GetEnvironmentVariable("ROK_BUILDING_RULES_PATH");var oldCity=Environment.GetEnvironmentVariable("ROK_CITY_UPGRADE_RULES_PATH");
        Environment.SetEnvironmentVariable("ROK_BUILDING_RULES_PATH",feature);
        using var config=JsonDocument.Parse(File.ReadAllBytes(feature));
        Environment.SetEnvironmentVariable("ROK_CITY_UPGRADE_RULES_PATH",config.RootElement.GetProperty("nativeStableConstruction").GetProperty("baseConfiguration").GetProperty("path").GetString());
        try
        {
            var rules=recoveredRules?.Training.Skip(1).ToArray()??FeatureTrainingRules.Load(feature,catalogue,"./data/native-inventory/1.1.12.20/manifest.json");
            var baseRule=recoveredRules?.Training[0]??TrainingRule.Load(legacy,"./evidence/native-training-read-v86-verified-20260930.json");
            var construction=recoveredRules?.Construction??FeatureConstructionRules.Load(legacy,catalogue);
            // An explicit migration fixture proves existing cavalry survives;
            // the accepted parent and actual native test databases are untouched.
            using var power=recoveredRules is not null?NativePowerStore.FromRecoveredOriginalInputs(connection,Environment.GetEnvironmentVariable("ROK_NATIVE_HERO_CATALOG_PATH")!,feature,recoveredRules):new NativePowerStore(connection,"./data/native-power-catalog-20260927/tables.json",feature,
                "./evidence/native-power-v97-inputs-verified-20260930.json",
                "./evidence/native-talent-prerequisite-static-20260928.json",construction);
            power.Initialize(new[]{(1L,1L),(2L,2L)});
            // Seed stock and its matching peak together in this disposable
            // component fixture, never by silently repairing a running server.
            if(recoveredRules is null)Sql("WITH fixture AS (INSERT INTO native_training_cavalry_stock(character_id,unit_count) VALUES(2,2) RETURNING unit_count) UPDATE native_power_v105_state SET peak=peak+(SELECT unit_count FROM fixture) WHERE character_id=2");
            var clock=new Clock();
            using var training=new TrainingStore(connection,baseRule,rules,power.ObserveTrainingClaim,clock);
            if(recoveredRules is null)Need(training.Snapshot(2,2).UnitStocks.Single(s=>s.Unit==2).Count==2,"Existing cavalry imported exactly");
            foreach(var character in new[]{1L,2L})
            {
                var building=(string)Sql("SELECT id FROM buildings WHERE character_id=$1 AND kind='11' AND level=1 AND state=1 AND native_schema=0",character)!;
                var before=training.Snapshot(character,character);var oldPower=power.Read(character,character).Total;
                var beforeArchers=before.UnitStocks.SingleOrDefault(s=>s.Unit==3)?.Count??0;
                using var actor=new PostgresNativeGameStore(connection,character,character,rules:NativeBasisRules.Load(legacy));
                var protocol=recoveredProtocol is null?new VersionedProtocolAdapter("./data/native-inventory/1.1.12.20/protocol-schema.json"):new VersionedProtocolAdapter(recoveredProtocol);
                var wire=new NativeTrainingWire(protocol,training);
                VersionedProtocolAdapter.GatewayFrame Request(string name,Dictionary<string,object?> fields)
                {
                    var bytes=protocol.Frame(name,fields);
                    Need(protocol.TryDecodeFrame(bytes,out var frame,out var consumed) && consumed==bytes.Length,"Original complete training request");return frame!;
                }
                Dictionary<string,object?> BeginFields(long amount)=>new(){["BuildingId"]=building,["UnitId"]=3,["UnitCount"]=amount,["Seckill"]=false,["Discount"]=false};
                void Denial(VersionedProtocolAdapter.GatewayFrame request,int code)
                {
                    var bytes=wire.Reply(request,actor,out _);
                    Need(protocol.TryDecodeFrame(bytes,out var frame,out var consumed) && consumed==bytes.Length && frame!.ApiName=="ApiCommAck" &&
                         frame.Fields!["Api"] is int api && api==request.ApiId && frame.Fields["Code"] is int actual && actual==code,"Exact original descriptor training error code");
                }
                Need(!training.Begin(character,character,building,3,21,false,false).Success,"Original capacity20 enforced");
                Denial(Request("ApiTrainingBeginReq",BeginFields(21)),145);
                Need(!training.Begin(character,character,building,4,1,false,false).Success,"Unknown siege rule denied");
                Need(!training.Begin(character,character,building,1,1,false,false).Success,"Unit/building pairing enforced");
                Need(!training.Begin(character,character,building,3,1,true,false).Success && !training.Begin(character,character,building,3,1,false,true).Success,"Unproved instant and discount denied");
                try{training.Begin(character,3-character,building,3,1,false,false);throw new InvalidDataException("Foreign training accepted");}catch(UnauthorizedAccessException){count++;}
                Set(character,"food",39);Need(!training.Begin(character,character,building,3,1,false,false).Success && Balance(character,"food")==39,"Food shortage has no charge");
                Denial(Request("ApiTrainingBeginReq",BeginFields(1)),110);Set(character,"food",before.Food);
                Set(character,"wood",59);Need(!training.Begin(character,character,building,3,1,false,false).Success && Balance(character,"wood")==59,"Wood shortage has no charge");Set(character,"wood",before.Wood);
                var pending=Enumerable.Range(0,8).Select(_=>Task.Run(()=>training.Begin(character,character,building,3,1,false,false))).ToArray();Task.WaitAll(pending);
                Need(pending.All(p=>p.Result.Success) && pending.Count(p=>!p.Result.Replayed)==1 && pending.Select(p=>p.Result.Job!.Id).Distinct().Count()==1,"Concurrent identical intent costs exactly once");
                var job=pending[0].Result.Job!;
                Need(job.Unit==3 && job.Count==1 && job.Total==15000 && job.Due==job.Start+15000 && job.RuleRevision=="native-t1-training-catalogue-r1:unit3","Original durable time and captured revision");
                Need(Balance(character,"food")==before.Food-40 && Balance(character,"wood")==before.Wood-60 && power.Read(character,character).Total==oldPower,"Original costs once and no power before claim");
                Need(!training.Begin(character,character,building,3,2,false,false).Success,"Changed intent denied while building busy");
                Need(!training.Claim(character,character,building).Success && training.AdvanceDue()==0,"Early claim grants nothing");
                Denial(Request("ApiTrainingEndReq",new(){["buildingId"]=building}),147);
                clock.Current=DateTimeOffset.FromUnixTimeMilliseconds(job.Due);
                Need(training.AdvanceDue()==1 && training.AdvanceDue()==0,"Offline ready transition once");
                using(var failing=new TrainingStore(connection,baseRule,rules,(_,_,_,_,_)=>throw new InvalidOperationException("claim-rollback"),clock))
                {
                    try{failing.Claim(character,character,building);throw new InvalidDataException("Observer failure committed");}catch(InvalidOperationException e) when(e.Message=="claim-rollback"){count++;}
                    Need((training.Snapshot(character,character).UnitStocks.SingleOrDefault(s=>s.Unit==3)?.Count??0)==beforeArchers && training.Snapshot(character,character).Jobs.Single().State=="ready","Claim failure rolls back stock and durable task");
                }
                var claims=Enumerable.Range(0,8).Select(_=>Task.Run(()=>training.Claim(character,character,building))).ToArray();Task.WaitAll(claims);
                Need(claims.All(p=>p.Result.Success) && claims.Count(p=>!p.Result.Replayed)==1,"Concurrent claim rewards exactly once");
                var after=training.Snapshot(character,character);
                Need(after.UnitStocks.Single(s=>s.Unit==3).Count==beforeArchers+1 && after.Jobs.Length==0 && after.Food==before.Food-40 && after.Wood==before.Wood-60,"Actual stock and resources retained");
                Need(power.Read(character,character).Total==oldPower+1,"Original unit3 power one exactly once");
                using var restart=new TrainingStore(connection,baseRule,rules,power.ObserveTrainingClaim,clock);
                Need(restart.Snapshot(character,character).UnitStocks.Single(s=>s.Unit==3).Count==beforeArchers+1 && restart.Claim(character,character,building).Replayed,"Store restart and repeated claim retain one unit");
            }
            if(recoveredRules is null)Need(training.Snapshot(2,2).UnitStocks.Single(s=>s.Unit==2).Count==2 && (long)Sql("SELECT unit_count FROM native_training_cavalry_stock WHERE character_id=2")! ==2,"Legacy cavalry source retained and never reimported twice");
            Console.WriteLine(JsonSerializer.Serialize(new{verified=true,checks=count,nativeClientAccepted=false,originalRuleScope="Schema0/Tier1/Unit3/Building11Level1",stockMigrationVerified=recoveredRules is null,recoveredOriginalRules=recoveredRules is not null}));
        }
        finally{Environment.SetEnvironmentVariable("ROK_BUILDING_RULES_PATH",old);Environment.SetEnvironmentVariable("ROK_CITY_UPGRADE_RULES_PATH",oldCity);}
    }
}
