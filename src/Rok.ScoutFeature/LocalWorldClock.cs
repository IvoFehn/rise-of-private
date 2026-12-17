using System.Text.Json;
using Npgsql;

// Own rule local-world-clock-v1 (docs/local-rules/world-core.md). Section "worldClock" of ROK_LOCAL_GAME_RULES:
//   {"enabled":true,"revision":"local-world-clock-v1","persistSeconds":30}
// The world tick (ApiTickNtf.Tick, Tick of every map notification, clientCalc.tick in the client's
// WorldMapHandler) continues across server restarts instead of starting at 0 again:
//   epoch     = first start of the clone (stored once in local_world_clock),
//   base tick = max(floor((now - epoch) / 1000), last stored tick + 1)  -> monotonic, also if the wall clock went back,
//   last tick = written at start and every persistSeconds while the process runs.
// Without the section the clock keeps the historical behaviour (tick 0 at every start).
public sealed record LocalWorldClockSettings(string Revision,int PersistSeconds)
{
    public const string Prefix="local-world-clock-";
    public static LocalWorldClockSettings? Current {get;}=Load(Environment.GetEnvironmentVariable("ROK_LOCAL_GAME_RULES"));
    public static LocalWorldClockSettings? Load(string? path)
    {
        if(string.IsNullOrWhiteSpace(path))return null;
        using var doc=JsonDocument.Parse(File.ReadAllBytes(path));
        return Parse(doc.RootElement);
    }
    public static LocalWorldClockSettings? Parse(JsonElement root)
    {
        if(!root.TryGetProperty("worldClock",out var s) || !s.GetProperty("enabled").GetBoolean())return null;
        var revision=s.GetProperty("revision").GetString()??"";
        if(!revision.StartsWith(Prefix,StringComparison.Ordinal))throw new InvalidDataException("World clock revision must start with "+Prefix);
        var persist=s.TryGetProperty("persistSeconds",out var p)?p.GetInt32():30;
        if(persist is <1 or >3600)throw new InvalidDataException("worldClock.persistSeconds must be 1..3600");
        return new(revision,persist);
    }
}

public sealed record LocalWorldClockState(long EpochMs,int LastTick,long UpdatedMs);

public sealed class LocalWorldClockStore : IDisposable
{
    private readonly string _connection;
    private readonly Timer? _timer;
    public NativeWorldClock Clock {get;}
    public LocalWorldClockState Started {get;}
    public int PreviousTick {get;}

    // Opens (or creates) the persisted clock and returns a clock that starts after the last stored tick.
    public LocalWorldClockStore(string connection,LocalWorldClockSettings settings,bool persistInBackground=true,Func<long>? now=null)
    {
        var c=new NpgsqlConnectionStringBuilder(connection);
        if(c.Host!="127.0.0.1" || string.IsNullOrWhiteSpace(c.Password))throw new ArgumentException("Authenticated loopback world clock storage required");
        _connection=c.ToString();
        var at=(now??(()=>DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()))();
        using var db=new NpgsqlConnection(_connection);db.Open();using var tx=db.BeginTransaction();
        Exec(db,tx,"SELECT pg_advisory_xact_lock(726519410)");
        Exec(db,tx,"""
            CREATE TABLE IF NOT EXISTS local_world_clock(
              id smallint PRIMARY KEY CHECK(id=1),epoch_ms bigint NOT NULL CHECK(epoch_ms>0),
              last_tick integer NOT NULL CHECK(last_tick>=0),revision text NOT NULL,updated_ms bigint NOT NULL);
            """);
        long epoch;int last;
        using(var r=new NpgsqlCommand("SELECT epoch_ms,last_tick FROM local_world_clock WHERE id=1 FOR UPDATE",db,tx).ExecuteReader())
        {
            if(r.Read()){epoch=r.GetInt64(0);last=r.GetInt32(1);}
            else{epoch=at;last=-1;}
        }
        PreviousTick=last;
        var computed=(long)Math.Max(0,Math.Floor((at-epoch)/(double)NativeWorldClock.IntervalMs));
        var start=(int)Math.Min(int.MaxValue/2,Math.Max(computed,(long)last+1));
        Exec(db,tx,"""
            INSERT INTO local_world_clock(id,epoch_ms,last_tick,revision,updated_ms) VALUES(1,$1,$2,$3,$4)
            ON CONFLICT(id) DO UPDATE SET last_tick=excluded.last_tick,revision=excluded.revision,updated_ms=excluded.updated_ms
            """,epoch,start,settings.Revision,at);
        tx.Commit();
        Clock=new NativeWorldClock(at,start);
        Started=new(epoch,start,at);
        if(persistInBackground)_timer=new Timer(_=>{try{Persist();}catch(Exception e) when(e is NpgsqlException or InvalidOperationException){}},null,
            TimeSpan.FromSeconds(settings.PersistSeconds),TimeSpan.FromSeconds(settings.PersistSeconds));
    }

    // Stores the current tick (never lowers the stored value).
    public int Persist()
    {
        var tick=Clock.Tick;
        using var db=new NpgsqlConnection(_connection);db.Open();
        using var c=new NpgsqlCommand("UPDATE local_world_clock SET last_tick=greatest(last_tick,$1),updated_ms=$2 WHERE id=1",db);
        c.Parameters.AddWithValue(tick);c.Parameters.AddWithValue(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());c.ExecuteNonQuery();
        return tick;
    }
    public static LocalWorldClockState? Read(string connection)
    {
        using var db=new NpgsqlConnection(connection);db.Open();
        if(new NpgsqlCommand("SELECT to_regclass('local_world_clock') IS NOT NULL",db).ExecuteScalar() is not true)return null;
        using var r=new NpgsqlCommand("SELECT epoch_ms,last_tick,updated_ms FROM local_world_clock WHERE id=1",db).ExecuteReader();
        return r.Read()?new(r.GetInt64(0),r.GetInt32(1),r.GetInt64(2)):null;
    }
    public void Dispose()
    {
        _timer?.Dispose();
        try{Persist();}catch(Exception e) when(e is NpgsqlException or InvalidOperationException){}
    }
    private static void Exec(NpgsqlConnection db,NpgsqlTransaction tx,string sql,params object[] values)
    {using var c=new NpgsqlCommand(sql,db,tx);foreach(var v in values)c.Parameters.AddWithValue(v);c.ExecuteNonQuery();}
}
