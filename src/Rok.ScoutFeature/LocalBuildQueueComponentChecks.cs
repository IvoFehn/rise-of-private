using System.Collections;
using Npgsql;
using Rok.CityUpgradeV286;
using Rok.ConstructionV231;
using Rok.HospitalUpgradeV264;
using Rok.PowerV131;
using Rok.ResourceBuildingsV346;

// Component checks for local-build-queue-v1 on a disposable clone (New-TestDatabase).
// Uses the real stores, migration, power observers and protocol with a manual clock.
// Writes only the clone named by the receipt; no network, no client.
public static class LocalBuildQueueComponentChecks
{
    private sealed class ManualClock(DateTimeOffset start):TimeProvider
    {
        public DateTimeOffset Now=start;
        public override DateTimeOffset GetUtcNow()=>Now;
    }

    public static void Run(string receipt,VersionedProtocolAdapter protocol,ConstructionRules construction,ConstructionRules hospital,
        CityUpgradeRules cityRules,ResourceBuildingRules resourceRules,NativePowerStore power,NativeBuildingSpeedups? speedups)
    {
        TrainingComponentChecks.ValidateRecoveryTarget(receipt,"native-feature");
        var queue=LocalBuildQueue.Current??throw new InvalidDataException("ROK_LOCAL_GAME_RULES with enabled buildQueue required");
        var connection=Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION")!;
        var checks=0;
        void Need(bool value,string why){if(!value)throw new InvalidDataException("FAILED: "+why);checks++;Console.WriteLine("PASS "+why);}
        using var data=NpgsqlDataSource.Create(connection);
        object? Sql(string sql,params object[] values)
        {using var db=data.OpenConnection();using var c=new NpgsqlCommand(sql,db);foreach(var v in values)c.Parameters.AddWithValue(v);return c.ExecuteScalar();}
        const long character=1;
        var account=(long)Sql("SELECT account_id FROM characters WHERE id=$1",character)!;
        IReadOnlyList<string> Busy(){using var db=data.OpenConnection();return LocalBuildQueue.Busy(db,null,character);}
        int Capacity(){using var db=data.OpenConnection();return queue.Capacity(db,null,character);}
        List<Dictionary<string,object?>> Nodes()
        {
            var bytes=protocol.Frame("ApiBuilderNtf",Notification());
            if(!protocol.TryDecodeFrame(bytes,out var frame,out var consumed) || frame is null || consumed!=bytes.Length || frame.ApiName!="ApiBuilderNtf")
                throw new InvalidDataException("ApiBuilderNtf does not roundtrip through the original schema");
            return ((IEnumerable)frame.Fields!["List"]!).Cast<Dictionary<string,object?>>().ToList();
        }
        Dictionary<string,object?> Notification(){using var db=data.OpenConnection();return queue.Notification(db,null,character);}
        static string S(Dictionary<string,object?> n,string k)=>n.GetValueOrDefault(k) as string??"";
        static long L(Dictionary<string,object?> n,string k)=>Convert.ToInt64(n.GetValueOrDefault(k));

        // Migration replaced the historical single indexes; the cross-store guard exists.
        foreach(var index in new[]{"native_construction_v231_one_active","native_hospital_upgrade_v264_one_active","native_city_upgrade_v286_one_active","native_resource_build_v319_one_active"})
            Need((Sql("SELECT indexdef FROM pg_indexes WHERE indexname=$1",index) as string)?.Contains("(character_id, building_id)")==true,"Per-building index replaces "+index);
        Need((long)Sql("SELECT count(*) FROM pg_trigger WHERE tgname='local_build_queue_v1_guard' AND NOT tgisinternal")! ==4,"Guard trigger on all four job tables");
        queue.Migrate(connection);
        Need((long)Sql("SELECT count(*) FROM pg_trigger WHERE tgname='local_build_queue_v1_guard' AND NOT tgisinternal")! ==4,"Migration is idempotent");

        var clock=new ManualClock(DateTimeOffset.UtcNow);
        using var constructions=new ConstructionStore(connection,construction,power.ObserveConstruction,clock);
        using var hospitals=new HospitalUpgradeStore(connection,hospital,power.ObserveHospitalUpgrade,clock);
        using var cities=new CityUpgradeStore(connection,cityRules,power.ObserveCityUpgrade,clock,speedups);
        using var resources=new ResourceBuildingStore(connection,resourceRules,power.ObserveResourceBuilding,clock);

        Need(Busy().Count==0,"Clone starts without running construction");
        Need((long)Sql("SELECT count(*) FROM buildings WHERE character_id=$1 AND kind='7'",character)! ==0,"Clone starts without Builder's Hut");
        Need(Capacity()==1,"Without hut only queue 1 exists");
        var nodes=Nodes();
        Need(nodes.Count==1 && S(nodes[0],"Id")=="1" && S(nodes[0],"BuildingId")=="" && L(nodes[0],"EndTime")==-1,"Notification: one free permanent queue");

        // Builder's Hut (type 7) occupies the only queue.
        ConstructionResult? hut=null;
        for(var x=-24;x<=24 && hut is null;x++)for(var y=-24;y<=24 && hut is null;y++)
        {
            var r=constructions.Begin(account,character,7,x,y,false,false);
            if(r.Success)hut=r;else if(r.Reason is not ("occupied-building-position" or "invalid-building-position"))throw new InvalidDataException("Hut admission failed: "+r.Reason);
        }
        Need(hut?.Job is not null && hut.Job.Duration==60_000,"Builder's Hut started with original 60 s");
        var hutId=hut!.Job!.Building;
        Need(Busy().SequenceEqual(new[]{hutId}),"Hut occupies queue 1");
        nodes=Nodes();
        Need(nodes.Count==1 && S(nodes[0],"BuildingId")==hutId,"Notification shows hut in queue 1");
        var hallBefore=(int)Sql("SELECT level FROM buildings WHERE character_id=$1 AND id='1'",character)!;
        Need(cities.Begin(account,character,"1",false,false).Reason=="local-single-construction-queue-full","Second job rejected while only queue 1 exists");

        clock.Now=clock.Now.AddSeconds(61);
        Need(constructions.AdvanceDue()>=1,"Hut completes after its deadline");
        Need((int)Sql("SELECT level FROM buildings WHERE character_id=$1 AND id=$2",character,hutId)! ==1,"Hut is level 1");
        Need((long)Sql("SELECT count(*) FROM native_construction_v231_power_events WHERE job_id=$1",hut.Job.Id)! ==1,"Hut power booked");
        Need(Capacity()==2 && Busy().Count==0,"Completed hut unlocks permanent queue 2");
        nodes=Nodes();
        Need(nodes.Count==2 && nodes.Select(n=>S(n,"Id")).SequenceEqual(new[]{"1","2"}) && nodes.All(n=>S(n,"BuildingId")=="" && L(n,"EndTime")==-1),"Notification: two free permanent queues");

        // Two parallel upgrades in the SAME store (previously blocked by the single index).
        var powerBefore=power.Read(account,character);
        var farm=(string)Sql("SELECT id FROM buildings WHERE character_id=$1 AND kind='2' AND level=1 AND state=1 ORDER BY id LIMIT 1",character)!;
        var mill=(string)Sql("SELECT id FROM buildings WHERE character_id=$1 AND kind='3' AND level=1 AND state=1 ORDER BY id LIMIT 1",character)!;
        var a=cities.Begin(account,character,"1",false,false);
        Need(a.Success && a.Job!.FromLevel==hallBefore,"Queue 1: City Hall upgrade started ("+a.Reason+")");
        clock.Now=clock.Now.AddSeconds(1);
        var b=cities.Begin(account,character,farm,false,false);
        Need(b.Success && b.Job is not null,"Queue 2: Farm upgrade started in parallel ("+b.Reason+")");
        Need(Busy().SequenceEqual(new[]{"1",farm}),"Both jobs occupy the queues in start order");
        nodes=Nodes();
        Need(nodes.Count==2 && S(nodes[0],"BuildingId")=="local-town-center" && S(nodes[1],"BuildingId")==farm && nodes.All(n=>L(n,"EndTime")==-1),"Notification shows both busy queues with wire identities");

        // A third job is rejected by every store.
        Need(cities.Begin(account,character,mill,false,false).Reason=="local-single-construction-queue-full","Third upgrade rejected");
        var third=construction.AdmittedTypes.Where(t=>t!=7).Select(t=>constructions.Begin(account,character,t,0,0,false,false).Reason).ToArray();
        Need(third.Contains("local-construction-queue-full") && !third.Contains("construction-started"),"Third new building rejected ("+string.Join(",",third.Distinct())+")");
        var thirdResource=new[]{2,3}.Select(t=>resources.Begin(account,character,t,0,0,false,false).Reason).ToArray();
        Need(!thirdResource.Contains("construction-started"),"No third resource building starts ("+string.Join(",",thirdResource.Distinct())+")");

        // Database guard: a bypass that would create a third active job fails.
        try
        {
            using var db=data.OpenConnection();using var tx=db.BeginTransaction();
            using var c=new NpgsqlCommand("UPDATE native_construction_v231_jobs SET state='building',completed_ms=NULL WHERE id=$1",db,tx);c.Parameters.AddWithValue(hut.Job.Id);
            c.ExecuteNonQuery();tx.Rollback();Need(false,"Guard trigger rejects a third active job");
        }
        catch(PostgresException error) when(error.MessageText.StartsWith("local-build-queue-v1",StringComparison.Ordinal)){Need(true,"Guard trigger rejects a third active job");}

        // Outgoing-stream hook replaces stale builder state and leaves other replies untouched.
        using(var wire=new LocalBuildQueueWire(protocol,queue,connection))
        {
            var ack=protocol.Frame("ApiCommAck",new Dictionary<string,object?>{["Api"]=200,["Code"]=8});
            Need(ReferenceEquals(wire.Prepare(ack,character),ack),"Unrelated reply unchanged");
            var stale=protocol.Frame("ApiBuilderNtf",new Dictionary<string,object?>{["List"]=new[]{new Dictionary<string,object?>{["Id"]="1",["BuildingId"]="",["From"]="",["EndTime"]=-1L}}});
            var output=wire.Prepare(ack.Concat(stale).ToArray(),character);
            Need(protocol.TryDecodeFrame(output,out var first,out var size) && first!.ApiName=="ApiCommAck" &&
                 protocol.TryDecodeFrame(output.AsSpan(size),out var second,out var rest) && size+rest==output.Length && second!.ApiName=="ApiBuilderNtf" &&
                 ((IEnumerable)second.Fields!["List"]!).Cast<Dictionary<string,object?>>().Count(n=>S(n,"BuildingId")!="")==2,"Stale ApiBuilderNtf replaced by authoritative state");
        }

        // Both complete; power booking and levels stay intact.
        var due=Math.Max(a.Job!.Due,b.Job!.Due);
        clock.Now=DateTimeOffset.FromUnixTimeMilliseconds(due).AddSeconds(1);
        Need(cities.AdvanceDue()==2,"Both parallel upgrades complete");
        Need((int)Sql("SELECT level FROM buildings WHERE character_id=$1 AND id='1'",character)! ==hallBefore+1,"City Hall reached next level");
        Need((int)Sql("SELECT level FROM buildings WHERE character_id=$1 AND id=$2",character,farm)! ==2,"Farm reached level 2");
        Need((long)Sql("SELECT count(*) FROM native_city_upgrade_v286_power_events WHERE job_id IN ($1,$2)",a.Job.Id,b.Job.Id)! ==2,"Power booked for both completions");
        var powerAfter=power.Read(account,character);
        Need(powerAfter.BuildingPower>powerBefore.BuildingPower,"Building power increased ("+powerBefore.BuildingPower+"->"+powerAfter.BuildingPower+")");
        Need(Busy().Count==0 && Nodes().All(n=>S(n,"BuildingId")==""),"Queues free after completion");

        // The previously rejected job can now start and complete.
        var c3=cities.Begin(account,character,mill,false,false);
        Need(c3.Success,"Former third job starts once a queue is free ("+c3.Reason+")");
        clock.Now=DateTimeOffset.FromUnixTimeMilliseconds(c3.Job!.Due).AddSeconds(1);
        Need(cities.AdvanceDue()==1 && Busy().Count==0,"Former third job completes");

        // local-build-queue-v3: the bought third queue (row as the package delivery writes it; the delivery itself is
        // checked by the shop component checks).
        if(queue.ThirdQueue)
        {
            Sql("DELETE FROM local_build_queue_third WHERE character_id=$1",character);
            Need(Capacity()==2 && Nodes().Count==2,"Third queue absent before the purchase");
            Sql("INSERT INTO local_build_queue_third(character_id,package_id,operation_key,granted_ms) VALUES($1,25021801,'component-check',$2)",character,clock.Now.ToUnixTimeMilliseconds());
            Need(Capacity()==3,"Purchase adds a permanent queue 3");
            nodes=Nodes();
            Need(nodes.Select(n=>S(n,"Id")).SequenceEqual(new[]{"1","2","3"}) && nodes.All(n=>S(n,"BuildingId")=="" && L(n,"EndTime")==-1),"Notification: three free permanent queues");
            var started=new List<CityUpgradeResult>();var reasons=new List<string>();
            var candidates=new List<string>();
            using(var db=data.OpenConnection())using(var c=new NpgsqlCommand("SELECT id FROM buildings WHERE character_id=$1 AND id<>'1' AND state=1 AND level>=1 ORDER BY level,id",db))
            {c.Parameters.AddWithValue(character);using var r=c.ExecuteReader();while(r.Read())candidates.Add(r.GetString(0));}
            foreach(var id in candidates)
            {
                if(started.Count==3)break;
                var r=cities.Begin(account,character,id,false,false);reasons.Add(r.Reason);
                if(r.Success)started.Add(r);
                clock.Now=clock.Now.AddSeconds(1);
            }
            Need(started.Count==3,"Three parallel upgrades start ("+string.Join(",",reasons.Distinct())+")");
            Need(Busy().Count==3 && Nodes().Count(n=>S(n,"BuildingId")!="")==3,"All three queues busy");
            var fourth=candidates.Except(started.Select(j=>j.Job!.Building)).Select(id=>cities.Begin(account,character,id,false,false).Reason).ToArray();
            Need(fourth.Contains("local-single-construction-queue-full") && !fourth.Contains("original-upgrade-started"),"Fourth upgrade rejected ("+string.Join(",",fourth.Distinct())+")");
            try
            {
                using var db=data.OpenConnection();using var tx=db.BeginTransaction();
                using var c=new NpgsqlCommand("UPDATE native_construction_v231_jobs SET state='building',completed_ms=NULL WHERE id=$1",db,tx);c.Parameters.AddWithValue(hut.Job.Id);
                c.ExecuteNonQuery();tx.Rollback();Need(false,"Guard trigger rejects a fourth active job");
            }
            catch(PostgresException error) when(error.MessageText.StartsWith("local-build-queue-v1",StringComparison.Ordinal)){Need(true,"Guard trigger rejects a fourth active job");}
            clock.Now=DateTimeOffset.FromUnixTimeMilliseconds(started.Max(j=>j.Job!.Due)).AddSeconds(1);
            Need(cities.AdvanceDue()==3 && Busy().Count==0,"All three parallel upgrades complete");
            Sql("DELETE FROM local_build_queue_third WHERE character_id=$1",character);
        }
        Console.WriteLine("LOCAL_BUILD_QUEUE_COMPONENT_CHECKS_PASSED="+checks);
    }
}
