using System.Globalization;
using System.Text;
using Npgsql;
using Rok.CityUpgradeV286;
using Rok.ConstructionV231;
using Rok.HospitalUpgradeV264;
using Rok.Inventory;
using Rok.Persistence;
using Rok.PowerV131;
using Rok.ProtocolInputs;
using Rok.ResourceBuildingsV346;
using Rok.ResourceBuildingsV347;

// Component checks for local-game-v1 new-building admission on a disposable
// native-feature clone: every admitted new-building type at City Hall 2 and 10
// on a free position, plus the exact client wire (API 201). Resource balances
// are explicit test fixtures. Not a native client acceptance.
public static class LocalBuildingAdmissionChecks
{
    private sealed class Clock:TimeProvider
    {public DateTimeOffset Current=DateTimeOffset.UtcNow;public override DateTimeOffset GetUtcNow()=>Current;}

    public static void Run(string baseline,VerifiedNativeProtocolInput input,RecoveredNativeRules recovered)
    {
        if(LocalGameRules.Current is not {AllOrdinaryBuildings:true})throw new InvalidDataException("ROK_LOCAL_GAME_RULES with admitAllOrdinaryRows required");
        var checks=0;var failures=new List<string>();
        void Check(bool value,string why){checks++;if(value)Console.WriteLine("PASS "+why);else{failures.Add(why);Console.WriteLine("FAIL "+why);}}
        var rejected=new List<string>();
        Rok.Persistence.LocalRejectionLog.Configure((api,detail,reason)=>rejected.Add(api+" "+detail+" "+reason));
        var connection=Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION")!;
        LocalBuildQueue.Current?.Migrate(connection); // same index/guard state as the host
        using var data=NpgsqlDataSource.Create(connection);
        object? Sql(string sql,params object[] values)
        {using var db=data.OpenConnection();using var c=new NpgsqlCommand(sql,db);foreach(var v in values)c.Parameters.AddWithValue(v);return c.ExecuteScalar();}
        const long character=1;
        var account=(long)Sql("SELECT account_id FROM characters WHERE id=$1",character)!;
        foreach(var kind in new[]{"food","wood","stone","gold"})
            Sql("UPDATE resources SET amount=1000000000 WHERE character_id=$1 AND kind=$2",character,kind); // explicit fixture
        var clock=new Clock();
        void None(NpgsqlConnection a,NpgsqlTransaction b,long c,long d,long e){}
        var rules=recovered.Construction;
        using var constructions=new ConstructionStore(connection,rules,None,clock);
        using var resources=new ResourceBuildingStore(connection,recovered.ResourceBuildings,None,clock);
        using var hospitals=new HospitalUpgradeStore(connection,recovered.BaseConstruction with{AdmittedTypes=[14]},None,clock);
        using var cities=new CityUpgradeStore(connection,recovered.CityUpgrades,None,clock);
        // Undo one started construction so every probe sees the same city.
        void Undo(string table,string outbox,long job,string building)
        {
            using var db=data.OpenConnection();using var tx=db.BeginTransaction();
            foreach(var sql in new[]{$"DELETE FROM {outbox} WHERE job_id=$1",$"DELETE FROM {table} WHERE id=$1"})
            {using var c=new NpgsqlCommand(sql,db,tx);c.Parameters.AddWithValue(job);c.ExecuteNonQuery();}
            using(var c=new NpgsqlCommand("DELETE FROM buildings WHERE character_id=$1 AND id=$2",db,tx)){c.Parameters.AddWithValue(character);c.Parameters.AddWithValue(building);c.ExecuteNonQuery();}
            tx.Commit();
        }
        (bool Success,string Reason) Probe(int type,int x,int y)
        {
            if(type is 2 or 3)
            {
                var r=resources.Begin(account,character,type,x,y,false,false);
                if(r.Success && r.Job is {} j && !r.Replayed)Undo("native_resource_build_v319_jobs","native_resource_build_v319_outbox",j.Id,j.Building);
                return(r.Success,r.Reason);
            }
            var c=constructions.Begin(account,character,type,x,y,false,false);
            if(c.Success && c.Job is {} job && !c.Replayed)Undo("native_construction_v231_jobs","native_construction_v231_outbox",job.Id,job.Building);
            return(c.Success,c.Reason);
        }
        List<(int Type,int Level,int X,int Y,int W,int L)> City()
        {
            var list=new List<(int,int,int,int,int,int)>();using var db=data.OpenConnection();
            using var c=new NpgsqlCommand("SELECT kind,level,coalesce(x,0),coalesce(y,0) FROM buildings WHERE character_id=$1 AND coalesce(state,1)<>4",db);c.Parameters.AddWithValue(character);
            using var r=c.ExecuteReader();
            while(r.Read())
            {
                var type=r.GetString(0)=="city_hall"?1:int.Parse(r.GetString(0),CultureInfo.InvariantCulture);var level=Math.Max(r.GetInt32(1),1);
                var row=rules.Row(type,level);var w=row["Width"].GetInt32();var l=row["Length"].GetInt32();
                var anchor=type==1?NativeCityGeometry.TownCenterPosition():(r.GetInt32(2),r.GetInt32(3));
                list.Add((type,level,anchor.Item1,anchor.Item2,w,l));
            }
            return list;
        }
        int Hall()=>(int)Sql("SELECT level FROM buildings WHERE character_id=$1 AND id='1'",character)!;
        Console.WriteLine("City (type level x y w l): "+string.Join("; ",City().Select(b=>$"{b.Type} L{b.Level} ({b.X},{b.Y}) {b.W}x{b.L}")));

        // ---- A: Storage (type 15, 6x6) placement map around Farm and Sawmill ----
        var hallLevel=Hall();var size=rules.CitySizes[hallLevel];var min=-(size/2);
        var map=new StringBuilder();var reasons=new Dictionary<string,int>();
        for(var y=size/2;y>=min;y--)
        {
            map.Append(y.ToString("+00;-00",CultureInfo.InvariantCulture)).Append(' ');
            for(var x=min;x<=size/2;x++)
            {
                var r=Probe(15,x,y);reasons[r.Reason]=reasons.GetValueOrDefault(r.Reason)+1;
                map.Append(r.Success?'.':r.Reason switch{"occupied-building-position"=>'o',"invalid-building-position"=>'x',_=>'?'});
            }
            map.AppendLine();
        }
        Console.WriteLine($"Storage 6x6 admission map at Hall {hallLevel} (rows y, columns x from {min}; '.'=accepted, o=occupied, x=outside):");
        Console.Write(map);
        Console.WriteLine("Storage reasons: "+string.Join(", ",reasons.Select(p=>p.Key+"="+p.Value)));
        Check(reasons.ContainsKey("construction-started"),"Storage can start somewhere at Hall "+hallLevel);
        Check(reasons.Keys.All(k=>k is "construction-started" or "occupied-building-position" or "invalid-building-position"),
            "Storage refusals are only geometric ("+string.Join(",",reasons.Keys)+")");

        // ---- B: exact client wire (ApiNewBuildingReq 201 -> ApiNewBuildingAck 202) ----
        var protocol=new VersionedProtocolAdapter(input);
        var wire=new ResourceBuildingWire(protocol,constructions,hospitals,cities,resources);
        using(var actor=new PostgresNativeGameStore(connection,account,character,rules:NativeBasisRules.Load(baseline)))
        {
            // Client test 07.10.2026: the card "Shop" is original BuildingType 20 (Shop,
            // row 2001, 5x5, PreType1 City Hall 7, Level_2 limit 0); 15 is Storage.
            // Positions left of the Farm and right of the Sawmill, as in the client test.
            foreach(var (type,x,y) in new[]{(15,-10,-7),(15,6,-6),(15,-10,-5),(15,1,-11),(20,-10,-7),(20,6,-6)})
            {
                var bytes=protocol.Frame("ApiNewBuildingReq",new Dictionary<string,object?>{["Type"]=type,["Pos"]=new Dictionary<string,object?>{["X"]=x,["Y"]=y},["Seckill"]=false});
                Check(protocol.TryDecodeFrame(bytes,out var frame,out var used) && used==bytes.Length,"Client 201 frame roundtrip");
                var logged=rejected.Count;
                var reply=wire.Reply(frame!,actor,out _);
                Check(protocol.TryDecodeFrame(reply,out var ack,out _),"Reply decodes");
                var fields=string.Join(",",ack?.Fields?.Select(p=>p.Key+"="+p.Value)??[]);
                if(type==15)
                    Check(ack!.ApiName=="ApiNewBuildingAck",$"Storage wire 201 at ({x},{y}) answers ApiNewBuildingAck ({ack.ApiName} {fields})");
                else
                    Check(ack!.ApiName=="ApiCommAck" && ack.Fields!["Code"] is 8 && rejected.Skip(logged).SequenceEqual([$"ApiNewBuildingReq type=20 pos=({x},{y}) building-count-limit"]),
                        $"Shop (20) at Hall {hallLevel} wire 201 at ({x},{y}) refused by original count limit and logged ({ack.ApiName} {fields}; {string.Join(" | ",rejected.Skip(logged))})");
                var job=constructions.Delivery(account,character,0,true).Jobs.LastOrDefault(j=>j.Type==type && j.X==x && j.Y==y && j.State=="building");
                if(job is not null)Undo("native_construction_v231_jobs","native_construction_v231_outbox",job.Id,job.Building);
            }
        }
        // Building list schema sent to the client (own rule local-build-rejections-v1).
        Check(LocalGameRules.Current!.ClientBuildingSchema==0,"Config sends BuildingSchema 0 (original schema-0 rows)");
        {
            var list=protocol.Frame("ApiGetBuildingListAck",new Dictionary<string,object?>{["PlayerId"]=1000001L,["BuildingSchema"]=0,["MaxProgress"]=1,["List"]=Array.Empty<object>()});
            Check(protocol.TryDecodeFrame(list,out var decoded,out var used) && used==list.Length && decoded!.Fields!.GetValueOrDefault("BuildingSchema") is 0 or null,
                "ApiGetBuildingListAck with BuildingSchema 0 roundtrips");
        }

        // ---- C: every admitted new-building type at Hall 2 and Hall 10 ----
        var hallBefore=hallLevel;
        var types=rules.AdmittedTypes.Union(recovered.ResourceBuildings.AdmittedTypes).Order().ToArray();
        Console.WriteLine("Admitted new-building types: "+string.Join(",",types));
        foreach(var hall in new[]{2,10})
        {
            Sql("UPDATE buildings SET level=$2 WHERE character_id=$1 AND id='1'",character,hall);
            var city=City();var citySize=rules.CitySizes[hall];var lo=-(citySize/2);var hi=citySize/2;
            foreach(var type in types)
            {
                var row=rules.Row(type,1);
                var limit=rules.Limits.TryGetValue(type,out var l) && l.TryGetValue("Level_"+hall,out var v)?v.GetInt32():-1;
                var have=city.Count(b=>b.Type==type);
                var preUnmet=Enumerable.Range(1,3).Select(i=>(T:row["PreType"+i].GetInt32(),L:row["PreLevel"+i].GetInt32()))
                    .Any(p=>p.T>0 && !city.Any(b=>b.Type==p.T && b.Level>=p.L));
                string? expected=limit<0?"original-count-limit-absent":have>=limit?"building-count-limit":preUnmet?"building-prerequisite-unmet":null;
                (bool Success,string Reason)? first=null;(int X,int Y)? at=null;
                for(var y=lo;y<=hi && first is null;y++)for(var x=lo;x<=hi && first is null;x++)
                {
                    var r=Probe(type,x,y);
                    if(r.Success || r.Reason is not ("occupied-building-position" or "invalid-building-position")){first=r;at=(x,y);}
                }
                var outcome=first is {Success:true}?"construction-started":first?.Reason??"no-free-position";
                Check(expected is null?outcome=="construction-started":outcome==expected,
                    $"Hall {hall}: type {type} (row {row["ID"].GetInt32()}, {row["Width"].GetInt32()}x{row["Length"].GetInt32()}, limit {limit}, have {have}) -> {outcome}{(at is {} p?$" at ({p.X},{p.Y})":"")}, expected {expected??"construction-started"}");
            }
        }
        Sql("UPDATE buildings SET level=$2 WHERE character_id=$1 AND id='1'",character,hallBefore);
        Rok.Persistence.LocalRejectionLog.Configure(null);
        Check(rejected.Count>0 && rejected.All(r=>r.StartsWith("Api",StringComparison.Ordinal)),"Store refusals reach the rejection log ("+rejected.Count+")");
        Console.WriteLine("Sample rejection log lines: "+string.Join(" | ",rejected.Where(r=>!r.EndsWith("position",StringComparison.Ordinal)).Take(5)));
        Console.WriteLine($"LOCAL_BUILDING_ADMISSION_CHECKS checks={checks} failures={failures.Count}");
        if(failures.Count>0)throw new InvalidDataException("FAILED: "+string.Join(" | ",failures));
    }
}
