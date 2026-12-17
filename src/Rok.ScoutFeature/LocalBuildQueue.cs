using System.Globalization;
using System.Text.Json;
using Npgsql;

// OWN rule "local-build-queue-v1" (docs/local-rules/build-queue.md), switched by
// the optional "buildQueue" block of config/local-game-rules.json. Queue 1 always
// exists; queue 2 is permanent once a completed Builder's Hut (type 7) exists.
// Switch "thirdQueue" (local-build-queue-v3): the original IAP package of tab 148
// grants a permanent queue 3. At most Capacity construction/upgrade jobs run at once
// across ALL building stores. Callers own the character row lock (SELECT ... FOR UPDATE) of their
// transaction, which serializes concurrent admissions of one character.
public sealed record LocalBuildQueue(string Revision,int BuilderHutType,int MaxQueues,bool Rental=false,bool ThirdQueue=false)
{
    public const string RuleRevision="local-build-queue-v1";
    public static LocalBuildQueue? Current=>LocalGameRules.Current?.BuildQueue;

    // Active-job tables of all building stores and their running state value.
    private static readonly (string Table,string Active,string Index)[] JobTables=
    [
        ("native_construction_v231_jobs","building","native_construction_v231_one_active"),
        ("native_hospital_upgrade_v264_jobs","upgrading","native_hospital_upgrade_v264_one_active"),
        ("native_city_upgrade_v286_jobs","upgrading","native_city_upgrade_v286_one_active"),
        ("native_resource_build_v319_jobs","building","native_resource_build_v319_one_active"),
    ];

    public static LocalBuildQueue? Parse(JsonElement root)
    {
        if(!root.TryGetProperty("buildQueue",out var q) || !q.GetProperty("enabled").GetBoolean())return null;
        var hut=q.GetProperty("builderHutType").GetInt32();var max=q.GetProperty("maxQueues").GetInt32();
        // Only the documented revision is admitted; other values need a new rule revision.
        if(q.GetProperty("revision").GetString()!=RuleRevision || hut!=7 || max!=2)throw new InvalidDataException("local-build-queue-v1 admits only Builder's Hut type 7 and two queues");
        // local-build-queue-v2 switch "rental": the original paid second builder (ApiBuilderBuyReq) in addition to the hut.
        var rental=q.TryGetProperty("rental",out var r) && r.GetBoolean();
        var third=q.TryGetProperty("thirdQueue",out var t) && t.GetBoolean();
        return new(RuleRevision,hut,max,rental,third);
    }

    private static NpgsqlCommand Cmd(NpgsqlConnection db,NpgsqlTransaction? tx,string sql,params object[] values)
    {var c=new NpgsqlCommand(sql,db,tx);foreach(var v in values)c.Parameters.AddWithValue(v);return c;}

    private static HashSet<string> ExistingTables(NpgsqlConnection db,NpgsqlTransaction? tx)
    {
        var names=JobTables.Select(t=>t.Table).Append("durable_jobs").ToArray();var found=new HashSet<string>(StringComparer.Ordinal);
        using var c=Cmd(db,tx,"SELECT relname::text FROM pg_class WHERE relkind='r' AND relname=ANY($1) AND pg_table_is_visible(oid)",(object)names);
        using var r=c.ExecuteReader();while(r.Read())found.Add(r.GetString(0));return found;
    }

    // Busy building identities in start order. A building appears once even when
    // it is visible through several sources (building state and job row).
    private static string BusySql(HashSet<string> tables,string character)
    {
        var parts=new List<string>{$"SELECT id AS building_id,coalesce(build_end_ms,0) AS s FROM buildings WHERE character_id={character} AND state IN (2,3)"};
        foreach(var t in JobTables.Where(t=>tables.Contains(t.Table)))
            parts.Add($"SELECT building_id,start_ms FROM {t.Table} WHERE character_id={character} AND state='{t.Active}'");
        if(tables.Contains("durable_jobs"))
            parts.Add($"SELECT coalesce(payload->>'buildingId','durable-job-'||id::text),due_ms FROM durable_jobs WHERE character_id={character} AND completed_ms IS NULL AND kind IN ('building_upgrade','farm_complete')");
        return "SELECT building_id FROM ("+string.Join(" UNION ALL ",parts)+") b GROUP BY building_id ORDER BY min(s),building_id";
    }

    public static IReadOnlyList<string> Busy(NpgsqlConnection db,NpgsqlTransaction? tx,long character)
    {
        var sql=BusySql(ExistingTables(db,tx),"$1");var result=new List<string>();
        using var c=Cmd(db,tx,sql,character);using var r=c.ExecuteReader();while(r.Read())result.Add(r.GetString(0));return result;
    }

    public bool HasHut(NpgsqlConnection db,NpgsqlTransaction? tx,long character)
    {
        using var c=Cmd(db,tx,"SELECT EXISTS(SELECT 1 FROM buildings WHERE character_id=$1 AND kind=$2 AND level>=1)",character,BuilderHutType.ToString(CultureInfo.InvariantCulture));
        return c.ExecuteScalar() is true;
    }
    // Original rental of the second builder (gdconst Queue2_Building_Gem_Cost 150, Queue2_Building_Last_Time 172800 s):
    // end of the current rental in ms, 0 when none is stored. Table created by Migrate.
    public const long RentalGems=150,RentalMs=172_800_000L;
    public const string RentalTableSql="CREATE TABLE IF NOT EXISTS local_build_queue_rentals(character_id bigint PRIMARY KEY,end_ms bigint NOT NULL CHECK(end_ms>0),updated_ms bigint NOT NULL)";
    public static long RentalEnd(NpgsqlConnection db,NpgsqlTransaction? tx,long character)
    {
        using(var e=Cmd(db,tx,"SELECT to_regclass('local_build_queue_rentals') IS NOT NULL"))if(e.ExecuteScalar() is not true)return 0;
        using var c=Cmd(db,tx,"SELECT end_ms FROM local_build_queue_rentals WHERE character_id=$1",character);
        return c.ExecuteScalar() is long end?end:0;
    }
    // Third queue: items_items 8291 ITM_BUILD_SQUEUE (OpType 85 AutoBuildingQueue, Target 3, OpValue -1 = permanent) of
    // IAPConfig_Template 25021801 (tab 148 UnlockBuilder). "Auto" items apply on receipt, so the delivery grants the queue.
    public const int ThirdQueueItem=8291;
    public const string ThirdTableSql="CREATE TABLE IF NOT EXISTS local_build_queue_third(character_id bigint PRIMARY KEY REFERENCES characters(id),package_id integer NOT NULL,operation_key text NOT NULL,granted_ms bigint NOT NULL)";
    public bool HasThird(NpgsqlConnection db,NpgsqlTransaction? tx,long character)
    {
        if(!ThirdQueue)return false;
        using(var e=Cmd(db,tx,"SELECT to_regclass('local_build_queue_third') IS NOT NULL"))if(e.ExecuteScalar() is not true)return false;
        using var c=Cmd(db,tx,"SELECT EXISTS(SELECT 1 FROM local_build_queue_third WHERE character_id=$1)",character);
        return c.ExecuteScalar() is true;
    }
    private bool HasSecond(NpgsqlConnection db,NpgsqlTransaction? tx,long character,long? nowMs)
        =>HasHut(db,tx,character) || RentalEnd(db,tx,character)>(nowMs??DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    public int Capacity(NpgsqlConnection db,NpgsqlTransaction? tx,long character,long? nowMs=null)
        =>(HasSecond(db,tx,character,nowMs)?MaxQueues:1)+(HasThird(db,tx,character)?1:0);

    public bool Full(NpgsqlConnection db,NpgsqlTransaction? tx,long character)=>Busy(db,tx,character).Count>=Capacity(db,tx,character);

    // ApiBuilderNtf (API 219). EndTime -1 marks a permanent queue: the original
    // CityBuildHandler IsQueueFree/UnlockTwoQueuePermanently compare endTime with -1.
    public Dictionary<string,object?> Notification(NpgsqlConnection db,NpgsqlTransaction? tx,long character)
    {
        var busy=Busy(db,tx,character);var third=HasThird(db,tx,character);
        // Queue ids as the client keys them (GetBuildQueueByIndex): 1, 2 while owned or still busy, 3 once bought.
        var ids=new List<int>{1};
        if(HasSecond(db,tx,character,null) || busy.Count>(third?2:1))ids.Add(2);
        if(third)ids.Add(3);
        // Queue 2 without a Builder's Hut is the rented builder: EndTime = rental end (ms, like building EndTime).
        var rentedEnd=HasHut(db,tx,character)?-1L:RentalEnd(db,tx,character);
        var list=ids.Select((id,i)=>(object)new Dictionary<string,object?>
        {
            ["Id"]=id.ToString(CultureInfo.InvariantCulture),
            ["BuildingId"]=i<busy.Count?WireId(busy[i]):"",
            ["From"]="",["EndTime"]=id!=2 || rentedEnd<=0?-1L:rentedEnd
        }).ToArray();
        return new(){["List"]=list};
    }

    // Same bidirectional Hall identity as PostgresNativeGameStore.Buildings.
    private static string WireId(string stored)=>stored=="1"?"local-town-center":stored;

    // Replaces the historical single "*_one_active" indexes by per-building
    // uniqueness (same index names, so the store constructors' IF NOT EXISTS stays
    // a no-op) and installs a cross-store guard of at most MaxQueues active jobs.
    public void Migrate(string connection)
    {
        using var data=NpgsqlDataSource.Create(connection);using var db=data.OpenConnection();using var tx=db.BeginTransaction();
        using(var l=Cmd(db,tx,"SELECT pg_advisory_xact_lock(hashtext('local-build-queue-v1'))"))l.ExecuteScalar();
        var tables=ExistingTables(db,tx);
        if(JobTables.Any(t=>!tables.Contains(t.Table)))throw new InvalidDataException("All building job tables must exist before the build queue migration");
        foreach(var t in JobTables)
        {
            string? definition;
            using(var c=Cmd(db,tx,"SELECT indexdef FROM pg_indexes WHERE schemaname=current_schema() AND indexname=$1",t.Index))definition=c.ExecuteScalar() as string;
            if(definition is not null && definition.Contains("building_id",StringComparison.Ordinal))continue;
            using(var c=Cmd(db,tx,$"DROP INDEX IF EXISTS {t.Index}"))c.ExecuteNonQuery();
            using(var c=Cmd(db,tx,$"CREATE UNIQUE INDEX {t.Index} ON {t.Table}(character_id,building_id) WHERE state='{t.Active}'"))c.ExecuteNonQuery();
        }
        // A bought third queue raises the limit of that character only.
        var limit=ThirdQueue?$"{MaxQueues}+(SELECT count(*) FROM local_build_queue_third t WHERE t.character_id=NEW.character_id)":MaxQueues.ToString(CultureInfo.InvariantCulture);
        if(ThirdQueue)using(var c=Cmd(db,tx,ThirdTableSql))c.ExecuteNonQuery();
        var guard=$"""
            CREATE OR REPLACE FUNCTION local_build_queue_v1_guard() RETURNS trigger LANGUAGE plpgsql AS $guard$
            BEGIN
             IF (SELECT count(*) FROM ({BusySql(tables,"NEW.character_id")}) q)>{limit} THEN
              RAISE EXCEPTION 'local-build-queue-v1: more active construction jobs than queues for character %',NEW.character_id;
             END IF;
             RETURN NEW;
            END $guard$;
            """;
        using(var c=Cmd(db,tx,guard))c.ExecuteNonQuery();
        using(var c=Cmd(db,tx,RentalTableSql))c.ExecuteNonQuery();
        foreach(var t in JobTables)
        {
            using(var c=Cmd(db,tx,$"DROP TRIGGER IF EXISTS local_build_queue_v1_guard ON {t.Table}"))c.ExecuteNonQuery();
            using(var c=Cmd(db,tx,$"CREATE TRIGGER local_build_queue_v1_guard AFTER INSERT OR UPDATE OF state ON {t.Table} FOR EACH ROW WHEN (NEW.state='{t.Active}') EXECUTE FUNCTION local_build_queue_v1_guard()"))c.ExecuteNonQuery();
        }
        tx.Commit();
    }
}

// Outgoing-stream hook: every reply that changes or bootstraps the city build
// state carries one authoritative ApiBuilderNtf (replacing older ones).
public sealed class LocalBuildQueueWire(VersionedProtocolAdapter protocol,LocalBuildQueue queue,string connection):IDisposable
{
    private static readonly HashSet<string> Triggers=new(StringComparer.Ordinal)
    {"ApiBuilderNtf","ApiBuildingListNtf","ApiGetBuildingListAck","ApiUpgradeBuildingAck","ApiNewBuildingAck","ApiCompleteBuildingProgNtf","ApiIapArrivedNtf"};
    private readonly NpgsqlDataSource _data=NpgsqlDataSource.Create(connection);

    public static LocalBuildQueueWire? Create(VersionedProtocolAdapter protocol)=>
        LocalBuildQueue.Current is {} queue && Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION") is {} connection
            ?new(protocol,queue,connection):null;

    public static long? Character(INativeGameStore? actor)=>
        actor is PostgresNativeGameStore && long.TryParse(actor.AppUid,out var account) && account>0 && actor.PlayerId>1_000_000
            ?checked(actor.PlayerId-1_000_000):null;

    public byte[] Notification(long character)
    {
        using var db=_data.OpenConnection();
        return protocol.Frame("ApiBuilderNtf",queue.Notification(db,null,character));
    }

    public byte[] Prepare(byte[] bytes,INativeGameStore? actor)=>Character(actor) is {} character?Prepare(bytes,character):bytes;

    public byte[] Prepare(byte[] bytes,long character)
    {
        var frames=new List<(string? Api,int Offset,int Length)>();var at=0;
        while(at<bytes.Length)
        {
            if(!protocol.TryDecodeFrame(bytes.AsSpan(at),out var frame,out var consumed) || frame is null || consumed<=0)return bytes;
            frames.Add((frame.ApiName,at,consumed));at+=consumed;
        }
        if(!frames.Any(f=>f.Api is not null && Triggers.Contains(f.Api)))return bytes;
        using var output=new MemoryStream();
        foreach(var f in frames.Where(f=>f.Api!="ApiBuilderNtf"))output.Write(bytes,f.Offset,f.Length);
        output.Write(Notification(character));
        return output.ToArray();
    }

    // ApiBuilderBuyReq (200) {BuilderId, BuilderCnt, Item}: rent builder 2 for BuilderCnt x 48 h at 150 gems each (gems only;
    // builder items are not admitted). Refused with a Builder's Hut (queue 2 already permanent). Extends a running rental.
    public byte[] Rent(VersionedProtocolAdapter.GatewayFrame frame,long account,long character,LocalRewardGranter granter)
    {
        var f=frame.Fields;
        var count=f?.GetValueOrDefault("BuilderCnt") switch{long l=>l,int i=>i,_=>0L};
        var builder=f?.GetValueOrDefault("BuilderId") as string;
        byte[] Ack(int code)=>protocol.Frame("ApiCommAck",new Dictionary<string,object?>{["Api"]=frame.ApiId,["Code"]=code}).Concat(Notification(character)).ToArray();
        if(count is <1 or >10 || builder is not ("2" or "") || f?.ContainsKey("Item")==true)return Ack(LocalRewardGranter.BadParam);
        long newEnd=0;
        var result=granter.Grant(account,character,"build-queue-rental","rent:"+Guid.NewGuid().ToString("N"),[],[new LocalLoot(1,5,checked(RentalCost(count)))],(db,tx)=>
        {
            using(var t=new NpgsqlCommand(LocalBuildQueue.RentalTableSql,db,tx))t.ExecuteNonQuery();
            if(queue.HasHut(db,tx,character))throw new LocalRewardDenied("permanent-second-queue");
            var now=granter.NowMs;var start=Math.Max(now,LocalBuildQueue.RentalEnd(db,tx,character));newEnd=checked(start+count*LocalBuildQueue.RentalMs);
            using var c=new NpgsqlCommand("INSERT INTO local_build_queue_rentals VALUES($1,$2,$3) ON CONFLICT(character_id) DO UPDATE SET end_ms=EXCLUDED.end_ms,updated_ms=EXCLUDED.updated_ms",db,tx);
            c.Parameters.AddWithValue(character);c.Parameters.AddWithValue(newEnd);c.Parameters.AddWithValue(now);c.ExecuteNonQuery();
        },new{count});
        if(!result.Success)return Ack(result.Reason=="gems-not-enough"?LocalRewardGranter.ResNotEnough:LocalRewardGranter.Forbidden);
        var res=result.Resources.Length==0?[]:protocol.Frame("ApiResourceNtf",new Dictionary<string,object?>
            {["Res"]=result.Resources.Select(r=>(object)new Dictionary<string,object?>{["Type"]=r.Type,["Value"]=r.After}).ToArray()});
        return res.Concat(Ack(LocalRewardGranter.Ok)).ToArray();
    }
    public static long RentalCost(long count)=>count*LocalBuildQueue.RentalGems;

    public void Dispose()=>_data.Dispose();
}
