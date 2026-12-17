using System.Globalization;
using System.Text.Json;
using Npgsql;
using Rok.Persistence;

// Own rules local-scout-v1 (docs/local-rules/scouts.md): persistent per-character fog,
// scout slots of the scout camp, training (8029), fog exploration with travel (1140),
// station, recall (1141), scout path preview (1050 IsScout) and the scout speed buff.
// Section "scouts" of ROK_LOCAL_GAME_RULES; needs the shared world map. Absent or
// enabled=false: fog, intro scout and all scout APIs stay exactly as before.
// Client contracts (1.1.12.20 bytecode, read only):
// - ScoutHandler.HandleMapScout (proto 12): Idx > 3 ignored; Idle/Dead/Training remove the map
//   object; Training uses Tick2Time(TrainTick = remaining ticks, TrainTickTotal); Station end =
//   ServerTime + StationTick * serverTickInterval (StationTick = remaining ticks); Explore reads
//   FogDstGrid {X,Y} (world position, FogMgr.GetFadeGroupId groups it to the explore block).
// - WorldMapHandler.HandleScoutUpdateNtf (proto 147): Scout.Char.Type must be 8.
// - UIObjectMapUISelectScouts.SetPathLine/GetPathTime (protos 22/23): preview time =
//   path length / (3 * (1 + BuffHandler.GetBuffValueById(6005))); BuffHandler sums Vf.
// - ScoutHandler.GetScoutSpeedBuff (proto 17): camp display "+x %" = buildingfunction_scoutcamp.SpeedBuff.
// - FogMgr.HandleUpdateFogInfoNtf/OpenFogs (protos 66/67): Unlocked = tile list {X,Y}.
public sealed record LocalScoutSettings(string Revision,bool ClosedFog,int OpenRadiusCells,bool OpenOnRelocate,double BaseSpeed,int SpeedBuffId,
    bool CampSpeedBuff,int TrainSeconds,bool FirstScoutReady,int StationSeconds,int MaxScouts,bool BlockRelocateWhileOut)
{
    public const string Prefix="local-scout-";
    // Own rule local-scout-target-v1 (docs/local-rules/scouts.md): scouting foreign cities; absent = off.
    public LocalScoutTargetSettings? Targets {get;init;}
    // Own rule local-world-discovery-v1 ("scouts.discovery", docs/local-rules/scouts.md): villages, caves, auto exploration,
    // fog items, scouting of forts/alliance buildings, scout loss; absent or enabled=false = off.
    public LocalDiscoverySettings? Discovery {get;init;}
    public static LocalScoutSettings? Current {get;}=Load(Environment.GetEnvironmentVariable("ROK_LOCAL_GAME_RULES"));
    public static LocalScoutSettings? Load(string? path)
    {
        if(string.IsNullOrWhiteSpace(path))return null;
        using var doc=JsonDocument.Parse(File.ReadAllBytes(path));
        var parsed=Parse(doc.RootElement);
        // A relative discovery pointsFile is resolved against the rules file folder.
        if(parsed?.Discovery is { } d && !Path.IsPathRooted(d.PointsFile))
            parsed=parsed with{Discovery=d with{PointsFile=Path.GetFullPath(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path))??".",d.PointsFile))}};
        return parsed;
    }
    public static LocalScoutSettings? Parse(JsonElement root)
    {
        if(!root.TryGetProperty("scouts",out var s) || !s.TryGetProperty("enabled",out var on) || !on.GetBoolean())return null;
        var revision=s.GetProperty("revision").GetString()??"";
        if(!revision.StartsWith(Prefix,StringComparison.Ordinal))throw new InvalidDataException("Scout rule revision must start with "+Prefix);
        static T Get<T>(JsonElement e,string name,T fallback,Func<JsonElement,T> read)=>e.ValueKind==JsonValueKind.Object && e.TryGetProperty(name,out var v)?read(v):fallback;
        var fog=s.TryGetProperty("fog",out var f)?f:default;
        var r=new LocalScoutSettings(revision,
            Get(fog,"closed",true,v=>v.GetBoolean()),Get(fog,"openRadiusCells",3,v=>v.GetInt32()),Get(fog,"openOnRelocate",true,v=>v.GetBoolean()),
            Get(s,"baseSpeed",3d,v=>v.GetDouble()),Get(s,"speedBuffId",6005,v=>v.GetInt32()),Get(s,"campSpeedBuff",true,v=>v.GetBoolean()),
            Get(s,"trainSeconds",10,v=>v.GetInt32()),Get(s,"firstScoutReady",true,v=>v.GetBoolean()),Get(s,"stationSeconds",300,v=>v.GetInt32()),
            Get(s,"maxScouts",3,v=>v.GetInt32()),Get(s,"blockRelocateWhileOut",true,v=>v.GetBoolean()))
            {Targets=s.TryGetProperty("targets",out var t)?LocalScoutTargetSettings.Parse(t):null,
             Discovery=s.TryGetProperty("discovery",out var disc)?LocalDiscoverySettings.Parse(disc):null};
        if(r.OpenRadiusCells is <0 or >50 || !double.IsFinite(r.BaseSpeed) || r.BaseSpeed is <=0 or >1000 || r.SpeedBuffId<=0 ||
           r.TrainSeconds is <0 or >86400 || r.StationSeconds is <0 or >86400 || r.MaxScouts is <1 or >3)
            throw new InvalidDataException("Invalid local scout rules");
        return r;
    }
}

// buildingfunction_scoutcamp row (original): scout count, explore block size, scout speed bonus.
public sealed record LocalScoutCamp(int Level,int Scouts,int GroupSize,double SpeedBuff);

// Own rule local-scout-target-v1 ("scouts.targets"): a scout chases a foreign city (ScoutHandler.ScoutTarget:
// ApiExploreReq{Idx, Dst 0/0, TargetId}), on arrival the scouting player gets a ScoutReport (or ScoutFailReport)
// mail and the target a ScoutAlertReport mail, then the scout returns. costGoldPerHallLevel: gold per City Hall
// level of the target (ApiScoutCostReq 8039 shows it). techLevel: ScoutReportInfo.TechLevel/Tech2Level (client
// ScoutReport: <2 troop total unknown, 2-4 "about" x Random, >=5 exact; troop list from 3, watchtower from 4).
public sealed record LocalScoutTargetSettings(string Revision,long CostGoldPerHallLevel,int TechLevel,bool AlertTarget,int AntiScoutBuffId)
{
    public const string Prefix="local-scout-target-";
    public static LocalScoutTargetSettings? Parse(JsonElement t)
    {
        if(t.ValueKind!=JsonValueKind.Object || !t.TryGetProperty("enabled",out var on) || !on.GetBoolean())return null;
        var revision=t.GetProperty("revision").GetString()??"";
        if(!revision.StartsWith(Prefix,StringComparison.Ordinal))throw new InvalidDataException("Scout target revision must start with "+Prefix);
        var r=new LocalScoutTargetSettings(revision,
            t.TryGetProperty("costGoldPerHallLevel",out var c)?c.GetInt64():0,t.TryGetProperty("techLevel",out var l)?l.GetInt32():5,
            !t.TryGetProperty("alertTarget",out var a) || a.GetBoolean(),t.TryGetProperty("antiScoutBuffId",out var b)?b.GetInt32():LocalBuffTypes.AntiScout);
        if(r.CostGoldPerHallLevel is <0 or >10_000_000 || r.TechLevel is <0 or >10 || r.AntiScoutBuffId<=0)throw new InvalidDataException("Invalid local scout target rules");
        return r;
    }
}
// Target side of local-scout-target-v1, implemented by the PvP march service (shield, alliance, troops, wall).
public sealed record LocalScoutTargetInfo(int Code,long TargetCharacter,string Name,double X,double Y,int HallLevel);
public sealed record LocalScoutTargetReport(int Code,long TargetCharacter,string ScoutMailType,byte[] ScoutBody,string? TargetMailType,byte[]? TargetBody,string Summary);
public interface ILocalScoutTargets
{
    // Validation at dispatch (no writes): foreign castle, not own/allied (222), no peace shield (217).
    LocalScoutTargetInfo Check(NpgsqlConnection db,NpgsqlTransaction tx,long scout,long targetId,long now);
    // After the cost is paid: the scouting player's own peace shield breaks (client asks LC_OTHER_HINT_SHIELDCANCEL3).
    void Dispatched(NpgsqlConnection db,NpgsqlTransaction tx,long scout,long now);
    // Arrival: report bodies (ScoutReportInfo / ScoutFailReportInfo, ScoutAlertInfo) built from the state at 'at'.
    LocalScoutTargetReport Report(NpgsqlConnection db,NpgsqlTransaction tx,long scout,long targetId,double dispatchX,double dispatchY,
        LocalScoutTargetSettings settings,double random,long at);
}

// Own rule local-fog-v1: one durable fog raster per character in the client geometry
// (LocalFogGeometry: 450 x 450, tile 18, cells outside the 7200 world open). A new raster is
// closed inside the world; the square of radius openRadiusCells around the current city tile
// is always open. Opening is monotonic (cells never close again).
public sealed class LocalFogStore
{
    public const string Schema="local-fog-v1";
    private const string Sql="""
        CREATE TABLE IF NOT EXISTS local_fog_rasters(
         character_id bigint PRIMARY KEY REFERENCES characters(id),
         side integer NOT NULL CHECK(side BETWEEN 1 AND 8192),
         raster bytea NOT NULL,
         revision bigint NOT NULL CHECK(revision>=0),
         rule_revision text NOT NULL,
         created_ms bigint NOT NULL,
         updated_ms bigint NOT NULL);
        """;
    private readonly NpgsqlDataSource _data;
    private readonly int _openRadius;
    private readonly string _rule;
    public int Side=>LocalFogGeometry.ClientSide;
    public LocalFogStore(string connection,int openRadiusCells,string ruleRevision)
    {
        var c=new NpgsqlConnectionStringBuilder(connection);
        if(c.Host!="127.0.0.1" || string.IsNullOrWhiteSpace(c.Password))throw new ArgumentException("Authenticated loopback fog storage required");
        _data=NpgsqlDataSource.Create(c.ToString());_openRadius=openRadiusCells;_rule=ruleRevision;
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();
        LocalSchemaLedger.Apply(db,tx,Schema,Sql);tx.Commit();
    }
    // ApiFogInfoNewNtf.Unlocked for the character (created on first use).
    public byte[] Raster(long character,double cityX,double cityY)
    {
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();
        var raster=Load(db,tx,character,cityX,cityY,out _);tx.Commit();return raster;
    }
    public (int X,int Y)[] OpenCity(long character,double cityX,double cityY)
    {
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();
        Load(db,tx,character,cityX,cityY,out var opened);tx.Commit();return opened;
    }
    // Read-only raster (null = none yet: the client has not received a closed fog, everything counts as open).
    public byte[]? Peek(NpgsqlConnection db,NpgsqlTransaction? tx,long character)=>
        WorldObjectRegistry.Scalar(db,tx,"SELECT raster FROM local_fog_rasters WHERE character_id=$1 AND side=$2",character,Side) as byte[];
    public static bool OpenAt(byte[]? raster,double x,double y)
    {
        if(raster is null)return true;
        var tx=LocalFogGeometry.Tile(x);var ty=LocalFogGeometry.Tile(y);var side=LocalFogGeometry.ClientSide;
        return (uint)tx>=(uint)side || (uint)ty>=(uint)side || LocalFogGeometry.IsOpen(raster,side,tx,ty);
    }
    public bool IsOpen(long character,double x,double y)
    {
        using var cmd=_data.CreateCommand("SELECT raster,side FROM local_fog_rasters WHERE character_id=$1");
        cmd.Parameters.AddWithValue(character);
        using var r=cmd.ExecuteReader();
        if(!r.Read())return true; // no raster yet: the client has not received a closed fog
        var raster=(byte[])r.GetValue(0);var side=r.GetInt32(1);
        var tx=LocalFogGeometry.Tile(x);var ty=LocalFogGeometry.Tile(y);
        return (uint)tx>=(uint)side || (uint)ty>=(uint)side || LocalFogGeometry.IsOpen(raster,side,tx,ty);
    }
    // Locked read/create; the city square is opened (returned as newly opened cells).
    public byte[] Load(NpgsqlConnection db,NpgsqlTransaction tx,long character,double cityX,double cityY,out (int X,int Y)[] opened)
    {
        var side=Side;var now=WorldObjectRegistry.NowMs();
        byte[] raster;long revision;
        using(var read=WorldObjectRegistry.Cmd(db,tx,"SELECT raster,side,revision FROM local_fog_rasters WHERE character_id=$1 FOR UPDATE",character))
        using(var r=read.ExecuteReader())
        {
            if(r.Read() && r.GetInt32(1)==side){raster=(byte[])r.GetValue(0);revision=r.GetInt64(2);}
            else{raster=LocalFogGeometry.ClosedWorld(side);revision=-1;}
        }
        if(revision<0)
        {
            // A raster of another geometry (none exists before local-fog-v1) is replaced by a new closed one.
            WorldObjectRegistry.Exec(db,tx,"""
                INSERT INTO local_fog_rasters(character_id,side,raster,revision,rule_revision,created_ms,updated_ms) VALUES($1,$2,$3,0,$4,$5,$5)
                ON CONFLICT(character_id) DO UPDATE SET side=EXCLUDED.side,raster=EXCLUDED.raster,revision=local_fog_rasters.revision+1,updated_ms=EXCLUDED.updated_ms
                """,character,side,raster,_rule,now);
            revision=0;
        }
        var cx=LocalFogGeometry.Tile(cityX);var cy=LocalFogGeometry.Tile(cityY);
        opened=OpenCells(raster,side,Square(cx,cy,_openRadius*2+1));
        if(opened.Length>0)Save(db,tx,character,raster);
        return raster;
    }
    // Opens cells (inside the raster) and returns those that were closed before.
    public (int X,int Y)[] Open(NpgsqlConnection db,NpgsqlTransaction tx,long character,double cityX,double cityY,IEnumerable<(int X,int Y)> cells)
    {
        var raster=Load(db,tx,character,cityX,cityY,out var city);
        var opened=OpenCells(raster,Side,cells);
        if(opened.Length>0)Save(db,tx,character,raster);
        return city.Concat(opened).ToArray();
    }
    private void Save(NpgsqlConnection db,NpgsqlTransaction tx,long character,byte[] raster)=>
        WorldObjectRegistry.Exec(db,tx,"UPDATE local_fog_rasters SET raster=$2,revision=revision+1,updated_ms=$3 WHERE character_id=$1",character,raster,WorldObjectRegistry.NowMs());
    public static (int X,int Y)[] OpenCells(byte[] raster,int side,IEnumerable<(int X,int Y)> cells)
    {
        var opened=new List<(int,int)>();
        foreach(var (x,y) in cells)
        {
            if((uint)x>=(uint)side || (uint)y>=(uint)side || LocalFogGeometry.IsOpen(raster,side,x,y))continue;
            LocalFogGeometry.Set(raster,side,x,y,true);opened.Add((x,y));
        }
        return opened.ToArray();
    }
    // Centered square of edge `size` around (cx,cy): -floor(size/2) .. size-1-floor(size/2).
    public static IEnumerable<(int X,int Y)> Square(int cx,int cy,int size)
    {
        var low=-(size/2);
        for(var dx=low;dx<low+size;dx++)for(var dy=low;dy<low+size;dy++)yield return(cx+dx,cy+dy);
    }
    // The explore block the client highlights (FogMgr.GetFadeGroupId): aligned groupSize x groupSize tiles.
    public static IEnumerable<(int X,int Y)> Block(double worldX,double worldY,int groupSize)
    {
        var gx=LocalFogGeometry.GroupStart(LocalFogGeometry.Tile(worldX),groupSize);
        var gy=LocalFogGeometry.GroupStart(LocalFogGeometry.Tile(worldY),groupSize);
        for(var x=gx;x<gx+groupSize;x++)for(var y=gy;y<gy+groupSize;y++)yield return(x,y);
    }
}

public sealed record LocalScout(long Character,int Idx,string Phase,double X,double Y,double FromX,double FromY,double ToX,double ToY,
    long LegStartMs,long LegEndMs,long Leg,long StationEndMs,long TrainStartMs,long TrainEndMs,double Speed,int GroupSize,bool Station,long Revision,long TargetId=0,
    int TargetKind=0,long WorkStartMs=0,long WorkEndMs=0,bool Auto=false)
{
    // "chase" (local-scout-target-v1): on the way to a foreign city (MapScout.ScoutState Chase 3).
    // local-world-discovery-v1: TargetKind 0 = foreign castle, 10 = cave, 1/4/5/7 = fort/holy site/pass/alliance building;
    // "investigate" = at a cave until WorkEndMs (MapScout.ScoutState Investigate 5).
    public bool Out=>Phase is "explore" or "station" or "return" or "chase" or "investigate";
    public bool Moving=>Phase is "explore" or "return" or "chase";
    public (double X,double Y) At(long now)
    {
        if(!Moving)return(X,Y);
        var span=Math.Max(1,LegEndMs-LegStartMs);var t=Math.Clamp((now-LegStartMs)/(double)span,0,1);
        return(FromX+(ToX-FromX)*t,FromY+(ToY-FromY)*t);
    }
}
public sealed record LocalScoutResult(int Code,LocalScout? Scout=null,(int X,int Y)[]? Opened=null,IReadOnlyDictionary<string,long>? Wallet=null);

public sealed partial class LocalScoutService:IDisposable
{
    public const string Schema="local-scout-v1";
    public const int Ok=1,Forbidden=8,BadParam=4,ScoutStateError=220,FogTileInvalid=293,RelocateHaveScout=294;
    // Original .ErrorCode (1.1.12.20) of target scouting.
    public const int ResNotEnough=110,ScoutProgErr=215,ScoutFailTargetNil=216,ScoutFailShield=217,ScoutFailAntiScout=218,ScoutTargetInvalid=222;
    public const int StateIdle=1,StateExplore=2,StateChase=3,StateReturn=4,StateInvestigate=5,StateDead=6,StateTraining=7,StateStation=8;
    public const string TargetSchema="local-scout-target-v1";
    // Additive: phase 'chase', the chased target and the durable report queue (mails after the commit).
    private const string TargetSql="""
        ALTER TABLE local_scouts DROP CONSTRAINT IF EXISTS local_scouts_phase_check;
        ALTER TABLE local_scouts ADD CONSTRAINT local_scouts_phase_check CHECK(phase IN ('dead','training','idle','explore','station','return','chase'));
        ALTER TABLE local_scouts ADD COLUMN IF NOT EXISTS target_id bigint NOT NULL DEFAULT 0;
        CREATE TABLE IF NOT EXISTS local_scout_reports(
         id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
         character_id bigint NOT NULL REFERENCES characters(id),idx integer NOT NULL,leg bigint NOT NULL,
         target_id bigint NOT NULL,target_character bigint NOT NULL,code integer NOT NULL,
         scout_type text NOT NULL,scout_body bytea NOT NULL,target_type text,target_body bytea,summary text NOT NULL,
         state text NOT NULL CHECK(state IN ('pending','sent','skipped')),scout_mail bigint,target_mail bigint,
         rule_revision text NOT NULL,arrived_ms bigint NOT NULL,created_ms bigint NOT NULL,updated_ms bigint NOT NULL,
         UNIQUE(character_id,idx,leg));
        CREATE INDEX IF NOT EXISTS local_scout_reports_pending ON local_scout_reports(id) WHERE state='pending';
        """;
    // Set by the host when local-scout-target-v1 and local-pvp-v1 are on; null keeps target scouting refused (8).
    public ILocalScoutTargets? Targets {get;set;}
    public LocalMailStore? Mail {get;set;}
    public bool TargetsEnabled=>Settings.Targets is not null && Targets is not null;
    private const long CharacterLock=726533001;
    private const string Sql="""
        CREATE TABLE IF NOT EXISTS local_scouts(
         character_id bigint NOT NULL REFERENCES characters(id),
         idx integer NOT NULL CHECK(idx BETWEEN 1 AND 3),
         phase text NOT NULL CHECK(phase IN ('dead','training','idle','explore','station','return')),
         x double precision NOT NULL,y double precision NOT NULL,
         from_x double precision NOT NULL DEFAULT 0,from_y double precision NOT NULL DEFAULT 0,
         to_x double precision NOT NULL DEFAULT 0,to_y double precision NOT NULL DEFAULT 0,
         leg_start_ms bigint NOT NULL DEFAULT 0,leg_end_ms bigint NOT NULL DEFAULT 0,leg bigint NOT NULL DEFAULT 0,
         station boolean NOT NULL DEFAULT false,station_end_ms bigint NOT NULL DEFAULT 0,
         train_start_ms bigint NOT NULL DEFAULT 0,train_end_ms bigint NOT NULL DEFAULT 0,
         speed double precision NOT NULL DEFAULT 0,group_size integer NOT NULL DEFAULT 5 CHECK(group_size BETWEEN 1 AND 50),
         revision bigint NOT NULL DEFAULT 0,rule_revision text NOT NULL,rule_json jsonb NOT NULL DEFAULT '{}',
         created_ms bigint NOT NULL,updated_ms bigint NOT NULL,
         PRIMARY KEY(character_id,idx));
        CREATE INDEX IF NOT EXISTS local_scouts_due ON local_scouts(character_id) WHERE phase IN ('training','explore','station','return');
        CREATE TABLE IF NOT EXISTS local_scout_events(
         id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
         character_id bigint NOT NULL REFERENCES characters(id),
         idx integer NOT NULL,kind text NOT NULL CHECK(kind IN ('scout','fog','buff')),
         cells jsonb NOT NULL DEFAULT '[]',created_ms bigint NOT NULL);
        CREATE INDEX IF NOT EXISTS local_scout_events_character ON local_scout_events(character_id,id);
        CREATE TABLE IF NOT EXISTS local_scout_explores(
         id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
         character_id bigint NOT NULL REFERENCES characters(id),
         idx integer NOT NULL,dst_x double precision NOT NULL,dst_y double precision NOT NULL,
         group_size integer NOT NULL,opened integer NOT NULL CHECK(opened>=0),created_ms bigint NOT NULL);
        """;
    private const string BaseColumns="character_id,idx,phase,x,y,from_x,from_y,to_x,to_y,leg_start_ms,leg_end_ms,leg,station_end_ms,train_start_ms,train_end_ms,speed,group_size,station,revision,target_id";
    // local-world-discovery-v1 columns exist only when the switch is on (schema additive, applied with the switch).
    private string Columns=>BaseColumns+(DiscoveryOn?",target_kind,work_start_ms,work_end_ms,auto":",0,0::bigint,0::bigint,false");
    private readonly NpgsqlDataSource _data;
    private readonly IReadOnlyDictionary<int,LocalScoutCamp> _camps;
    private readonly int _campType;
    private readonly WorldMapService _world;
    private readonly TimeProvider _clock;
    public LocalScoutSettings Settings {get;}
    public LocalFogStore Fog {get;}
    public static LocalScoutService? Current {get;set;}
    public long NowMs=>_clock.GetUtcNow().ToUnixTimeMilliseconds();
    public WorldMapService World=>_world;

    public LocalScoutService(string connection,LocalScoutSettings settings,IReadOnlyDictionary<int,LocalScoutCamp> camps,LocalFogStore fog,WorldMapService world,int campType=28,TimeProvider? clock=null)
    {
        var c=new NpgsqlConnectionStringBuilder(connection);
        if(c.Host!="127.0.0.1" || string.IsNullOrWhiteSpace(c.Password))throw new ArgumentException("Authenticated loopback scout storage required");
        if(camps.Count==0 || camps.Values.Any(v=>v.Scouts<0 || v.GroupSize is <1 or >50 || !double.IsFinite(v.SpeedBuff) || v.SpeedBuff<0))
            throw new InvalidDataException("Original buildingfunction_scoutcamp rows required");
        _data=NpgsqlDataSource.Create(c.ToString());Settings=settings;_camps=camps;Fog=fog;_world=world;_campType=campType;_clock=clock??TimeProvider.System;
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();
        LocalSchemaLedger.Apply(db,tx,Schema,Sql);LocalSchemaLedger.Apply(db,tx,TargetSchema,TargetSql);
        if(settings.Discovery is not null)LocalSchemaLedger.Apply(db,tx,DiscoverySchema,DiscoverySql);
        tx.Commit();
    }
    public void Dispose()=>_data.Dispose();

    // ---------------------------------------------------------------- rules
    public int CampLevel(long character)=>Run(db=>CampLevel(db,null,character));
    public int CampLevel(NpgsqlConnection db,NpgsqlTransaction? tx,long character)=>
        WorldObjectRegistry.Scalar(db,tx,"SELECT max(level) FROM buildings WHERE character_id=$1 AND kind=$2 AND level>=1 AND coalesce(state,1) IN (1,2)",
            character,_campType.ToString(CultureInfo.InvariantCulture)) is int l?l:0;
    public LocalScoutCamp? Camp(int level)=>level<=0?null:_camps.TryGetValue(level,out var c)?c:_camps.Where(p=>p.Key<=level).OrderByDescending(p=>p.Key).Select(p=>p.Value).FirstOrDefault();
    // Buff 6005 value: camp SpeedBuff (own rule: delivered as the "building" buff) plus other own 6005 sources.
    public double SpeedBuff(NpgsqlConnection db,NpgsqlTransaction? tx,long character)
    {
        var camp=Settings.CampSpeedBuff?Camp(CampLevel(db,tx,character))?.SpeedBuff??0:0;
        var extra=LocalBuffs.Current?.GetBuff(db,tx,character,Settings.SpeedBuffId)??0;
        return camp+Math.Max(0,extra);
    }
    public double Speed(double buff)=>Settings.BaseSpeed*(1+buff);
    public static long TravelMs(double distance,double speed)=>Math.Max(1,(long)Math.Ceiling(distance/speed*1000));
    private (double X,double Y) City(NpgsqlConnection db,NpgsqlTransaction tx,long character)
    {
        var castle=WorldObjectRegistry.Get(db,tx,WorldCharIds.Castle(character));
        if(castle is null){_world.EnsureCastle(character);castle=WorldObjectRegistry.Get(db,tx,WorldCharIds.Castle(character));}
        return castle is null?throw new InvalidDataException("Castle required for scouts"):(castle.X,castle.Y);
    }
    public (double X,double Y) CityPosition(long character)=>Run(db=>{using var tx=db.BeginTransaction();var p=City(db,tx,character);tx.Commit();return p;});

    // ---------------------------------------------------------------- reads
    public IReadOnlyList<LocalScout> Scouts(long character)=>Tx(character,(db,tx,now)=>Sync(db,tx,character,now));
    public bool AnyOut(long character)=>Scouts(character).Any(s=>s.Out);
    public long Watermark(long character)=>Run(db=>(long)WorldObjectRegistry.Scalar(db,null,"SELECT coalesce(max(id),0)::bigint FROM local_scout_events WHERE character_id=$1",character)!);
    // local-world-discovery-v1: Discovered = villages/caves under newly opened tiles, Done = (kind, id) newly visited or
    // investigated (ApiUpdateInvestigateInfoNtf), Auto = auto exploration state changed (ApiAutoScoutInfoNtf).
    public sealed record Change(long Cursor,(int X,int Y)[] Opened,LocalScout[] Scouts,bool Buff)
    {
        public (int Kind,int Id)[] Discovered {get;init;}=[];
        public (int Kind,int Id)[] Done {get;init;}=[];
        public bool Auto {get;init;}
    }
    public Change Changes(long character,long after)
    {
        Tx(character,(db,tx,now)=>Sync(db,tx,character,now)); // creates slots / applies due transitions for this character
        return Run(db=>
        {
            using var c=WorldObjectRegistry.Cmd(db,null,"SELECT id,idx,kind,cells::text FROM local_scout_events WHERE character_id=$1 AND id>$2 ORDER BY id LIMIT 256",character,after);
            using var r=c.ExecuteReader();
            var cursor=after;var opened=new List<(int,int)>();var idx=new SortedSet<int>();var buff=false;var auto=false;
            var discovered=new List<(int,int)>();var done=new List<(int,int)>();
            while(r.Read())
            {
                cursor=r.GetInt64(0);
                switch(r.GetString(2))
                {
                    case "scout":idx.Add(r.GetInt32(1));break;
                    case "buff":buff=true;break;
                    case "auto":auto=true;break;
                    case "fog":
                        foreach(var cell in JsonSerializer.Deserialize<int[][]>(r.GetString(3))??[])if(cell.Length==2)opened.Add((cell[0],cell[1]));
                        break;
                    case "discover" or "cavi":
                        foreach(var cell in JsonSerializer.Deserialize<int[][]>(r.GetString(3))??[])
                            if(cell.Length==2)(r.GetString(2)=="discover"?discovered:done).Add((cell[0],cell[1]));
                        break;
                }
            }
            r.Close();
            var scouts=idx.Count==0?[]:Rows(db,null,"character_id=$1 AND idx=ANY($2)",character,idx.ToArray()).ToArray();
            return new Change(cursor,opened.ToArray(),scouts,buff){Discovered=discovered.ToArray(),Done=done.ToArray(),Auto=auto};
        });
    }

    // ---------------------------------------------------------------- commands
    public LocalScoutResult Train(long character,int idx)=>Tx(character,(db,tx,now)=>
    {
        var s=Sync(db,tx,character,now).FirstOrDefault(x=>x.Idx==idx);
        if(s is null)return new LocalScoutResult(BadParam);
        if(s.Phase!="dead")return new LocalScoutResult(ScoutStateError,s);
        var end=checked(now+Settings.TrainSeconds*1000L);
        if(Settings.TrainSeconds==0)return new LocalScoutResult(Ok,Put(db,tx,s with{Phase="idle"},now));
        return new LocalScoutResult(Ok,Put(db,tx,s with{Phase="training",TrainStartMs=now,TrainEndMs=end},now));
    });
    public LocalScoutResult Explore(long character,int idx,double dstX,double dstY,bool station)=>Tx(character,(db,tx,now)=>
    {
        if(!WorldGrid.Inside(dstX,dstY))return new LocalScoutResult(FogTileInvalid);
        var s=Sync(db,tx,character,now).FirstOrDefault(x=>x.Idx==idx);
        if(s is null)return new LocalScoutResult(BadParam);
        if(s.Phase is not ("idle" or "station" or "return"))return new LocalScoutResult(ScoutStateError,s);
        return new LocalScoutResult(Ok,ExploreLeg(db,tx,character,s,dstX,dstY,station,now,false));
    });
    private LocalScout ExploreLeg(NpgsqlConnection db,NpgsqlTransaction tx,long character,LocalScout s,double dstX,double dstY,bool station,long now,bool auto)
    {
        var (fx,fy)=s.Phase=="idle"?City(db,tx,character):s.At(now);
        var level=CampLevel(db,tx,character);
        var speed=Speed(SpeedBuff(db,tx,character));
        var travel=TravelMs(WorldCastlePlacement.Distance(fx,fy,dstX,dstY),speed);
        var group=Camp(level)?.GroupSize??s.GroupSize;
        return Put(db,tx,s with{Phase="explore",X=fx,Y=fy,FromX=fx,FromY=fy,ToX=dstX,ToY=dstY,LegStartMs=now,LegEndMs=checked(now+travel),
            Leg=s.Leg+1,Station=station,StationEndMs=0,Speed=speed,GroupSize=group,TargetId=0,TargetKind=0,WorkStartMs=0,WorkEndMs=0,Auto=auto},now,
            new{speed,travel,group,level,auto,rule=Settings.Revision});
    }
    // local-scout-target-v1 (ApiExploreReq with TargetId, ScoutHandler.ScoutTarget): chase a foreign city.
    // Order: slot state (220) -> target (8 not a castle / 222 own or allied / 217 shield) -> gold cost (110)
    // -> own shield breaks -> straight leg to the city as at dispatch, frozen speed (same rule as exploring).
    public LocalScoutResult ExploreTarget(long character,int idx,long targetId)=>Tx(character,(db,tx,now)=>
    {
        if(Settings.Targets is not { } rules || Targets is not { } targets || WorldCharIds.KindOf(targetId)!=WorldObjectKind.Castle)return new LocalScoutResult(Forbidden);
        var s=Sync(db,tx,character,now).FirstOrDefault(x=>x.Idx==idx);
        if(s is null)return new LocalScoutResult(BadParam);
        if(s.Phase is not ("idle" or "station" or "return"))return new LocalScoutResult(ScoutStateError,s);
        var info=targets.Check(db,tx,character,targetId,now);
        if(info.Code!=Ok)return new LocalScoutResult(info.Code,s);
        var cost=checked(rules.CostGoldPerHallLevel*Math.Max(1,info.HallLevel));
        if(cost>0 && WorldObjectRegistry.Exec(db,tx,"UPDATE resources SET amount=amount-$2 WHERE character_id=$1 AND kind='gold' AND amount>=$2",character,cost)!=1)
            return new LocalScoutResult(ResNotEnough,s);
        targets.Dispatched(db,tx,character,now);
        var (fx,fy)=s.Phase=="idle"?City(db,tx,character):s.At(now);
        var speed=Speed(SpeedBuff(db,tx,character));
        var travel=TravelMs(WorldCastlePlacement.Distance(fx,fy,info.X,info.Y),speed);
        var moved=Put(db,tx,s with{Phase="chase",X=fx,Y=fy,FromX=fx,FromY=fy,ToX=info.X,ToY=info.Y,LegStartMs=now,LegEndMs=checked(now+travel),
            Leg=s.Leg+1,Station=false,StationEndMs=0,Speed=speed,TargetId=targetId},now,new{speed,travel,target=targetId,targetCharacter=info.TargetCharacter,cost,rule=rules.Revision});
        return new LocalScoutResult(Ok,moved,Wallet:Wallet(db,tx,character));
    });
    // ApiScoutCostReq 8039 {TargetId} -> gold of a scout dispatch to that target (0 when free or unknown).
    public long TargetCost(long character,long targetId)=>Tx(character,(db,tx,now)=>
    {
        if(Settings.Targets is not { } rules || Targets is not { } targets || WorldCharIds.KindOf(targetId)!=WorldObjectKind.Castle)return 0L;
        var info=targets.Check(db,tx,character,targetId,now);
        return checked(rules.CostGoldPerHallLevel*Math.Max(1,info.HallLevel));
    });
    // Absolute balances in the original order (ApiResourceNtf.Res).
    public IReadOnlyList<(int Type,long Value)> WalletOf(long character)=>Run(db=>
    {
        using var tx=db.BeginTransaction();var w=Wallet(db,tx,character);tx.Commit();
        return (IReadOnlyList<(int,long)>)LocalResourceProductionRules.Wallet.Select(x=>(x.Type,w.GetValueOrDefault(x.Kind))).ToList();
    });
    private static Dictionary<string,long> Wallet(NpgsqlConnection db,NpgsqlTransaction tx,long character)
    {
        var wallet=new Dictionary<string,long>{["food"]=0,["wood"]=0,["stone"]=0,["gold"]=0,["gems"]=0};
        using var c=WorldObjectRegistry.Cmd(db,tx,"SELECT kind,amount FROM resources WHERE character_id=$1",character);
        using var r=c.ExecuteReader();while(r.Read())wallet[r.GetString(0)]=r.GetInt64(1);
        return wallet;
    }
    public LocalScoutResult Recall(long character,int idx)=>Tx(character,(db,tx,now)=>
    {
        var s=Sync(db,tx,character,now).FirstOrDefault(x=>x.Idx==idx);
        if(s is null)return new LocalScoutResult(BadParam);
        if(s.Phase is not ("explore" or "station" or "chase" or "investigate"))return new LocalScoutResult(s.Phase=="return"?Ok:ScoutStateError,s);
        var (x,y)=s.At(now);
        // local-world-discovery-v1: a recalled cave investigation ends without result (cave stays uninvestigated).
        return new LocalScoutResult(Ok,ReturnLeg(db,tx,character,s with{X=x,Y=y,TargetId=0,TargetKind=0,WorkStartMs=0,WorkEndMs=0},x,y,now,now));
    });

    // After the commit: queued reports become mails exactly once (dedupe key per report and receiver).
    public int DeliverReports()
    {
        if(Mail is not { } mail)return 0;
        var pending=Run(db=>
        {
            using var c=WorldObjectRegistry.Cmd(db,null,"SELECT id,character_id,target_character,scout_type,scout_body,target_type,target_body FROM local_scout_reports WHERE state='pending' ORDER BY id LIMIT 50");
            using var r=c.ExecuteReader();var list=new List<(long Id,long Scout,long Target,string Type,byte[] Body,string? TargetType,byte[]? TargetBody)>();
            while(r.Read())list.Add((r.GetInt64(0),r.GetInt64(1),r.GetInt64(2),r.GetString(3),(byte[])r.GetValue(4),r.IsDBNull(5)?null:r.GetString(5),r.IsDBNull(6)?null:(byte[])r.GetValue(6)));
            return list;
        });
        foreach(var p in pending)
        {
            var key="local-scout-report:"+p.Id.ToString(CultureInfo.InvariantCulture);
            var scoutMail=mail.SendReport(p.Scout,p.Type,p.Body,"",null,key+":scout");
            long? targetMail=p.TargetType is not null && p.TargetBody is not null && p.Target>0?mail.SendReport(p.Target,p.TargetType,p.TargetBody,"",null,key+":target"):null;
            Run(db=>WorldObjectRegistry.Exec(db,null,"UPDATE local_scout_reports SET state='sent',scout_mail=$2,target_mail=$3,updated_ms=$4 WHERE id=$1 AND state='pending'",
                p.Id,scoutMail,(object?)targetMail??DBNull.Value,NowMs));
        }
        return pending.Count;
    }
    // Background service: every character with a due transition.
    public int AdvanceAll()
    {
        var now=NowMs;
        var due=Run(db=>
        {
            using var c=WorldObjectRegistry.Cmd(db,null,"""
                SELECT DISTINCT character_id FROM local_scouts WHERE (phase='training' AND train_end_ms<=$1) OR (phase IN ('explore','return','chase') AND leg_end_ms<=$1)
                  OR (phase='station' AND station_end_ms<=$1)
                """+(DiscoveryOn?" OR (phase='investigate' AND work_end_ms<=$1)":"")+" LIMIT 200",now);
            using var r=c.ExecuteReader();var list=new List<long>();while(r.Read())list.Add(r.GetInt64(0));return list;
        });
        foreach(var character in due)Tx(character,(db,tx,t)=>Sync(db,tx,character,t));
        if(DiscoveryOn)AutoExploreAll(now); // local-world-discovery-v1 auto exploration
        DeliverReports();
        if(DiscoveryOn)DeliverDiscoveryMails();
        return due.Count;
    }

    // ---------------------------------------------------------------- state machine
    // Creates missing slots of the completed camp and applies every due transition (scheduled times).
    private IReadOnlyList<LocalScout> Sync(NpgsqlConnection db,NpgsqlTransaction tx,long character,long now)
    {
        var level=CampLevel(db,tx,character);
        var camp=Camp(level);
        var rows=Rows(db,tx,"character_id=$1 ORDER BY idx FOR UPDATE",character);
        if(camp is not null)
        {
            var want=Math.Min(Settings.MaxScouts,Math.Min(3,camp.Scouts));
            for(var idx=1;idx<=want;idx++)
            {
                if(rows.Any(r=>r.Idx==idx))continue;
                var (cx,cy)=City(db,tx,character);
                var phase=idx==1 && Settings.FirstScoutReady?"idle":"dead";
                WorldObjectRegistry.Exec(db,tx,"INSERT INTO local_scouts(character_id,idx,phase,x,y,group_size,rule_revision,created_ms,updated_ms) VALUES($1,$2,$3,$4,$5,$6,$7,$8,$8)",
                    character,idx,phase,cx,cy,camp.GroupSize,Settings.Revision,now);
                Event(db,tx,character,idx,"scout",null,now);
                if(idx==1)Event(db,tx,character,0,"buff",null,now);
            }
            rows=Rows(db,tx,"character_id=$1 ORDER BY idx FOR UPDATE",character);
        }
        var result=new List<LocalScout>();
        foreach(var row in rows)
        {
            var s=row;
            for(var guard=0;guard<8;guard++)
            {
                LocalScout? next=null;
                if(s.Phase=="training" && s.TrainEndMs<=now)
                {
                    var (cx,cy)=City(db,tx,character);
                    next=Put(db,tx,s with{Phase="idle",X=cx,Y=cy},s.TrainEndMs);
                }
                else if(s.Phase=="explore" && s.LegEndMs<=now)
                {
                    var at=s.LegEndMs;
                    var (cx,cy)=City(db,tx,character);
                    var opened=Fog.Open(db,tx,character,cx,cy,LocalFogStore.Block(s.ToX,s.ToY,s.GroupSize));
                    WorldObjectRegistry.Exec(db,tx,"INSERT INTO local_scout_explores(character_id,idx,dst_x,dst_y,group_size,opened,created_ms) VALUES($1,$2,$3,$4,$5,$6,$7)",
                        character,s.Idx,s.ToX,s.ToY,s.GroupSize,opened.Length,at);
                    if(opened.Length>0)Event(db,tx,character,s.Idx,"fog",opened,at);
                    if(DiscoveryOn && opened.Length>0)Discover(db,tx,character,opened,true,at); // villages/caves under the opened tiles
                    next=s.Station
                        ?Put(db,tx,s with{Phase="station",X=s.ToX,Y=s.ToY,StationEndMs=checked(at+Settings.StationSeconds*1000L)},at)
                        :ReturnLeg(db,tx,character,s with{X=s.ToX,Y=s.ToY},s.ToX,s.ToY,at,now);
                }
                else if(s.Phase=="chase" && s.LegEndMs<=now && s.TargetKind==LocalDiscovery.KindCave && DiscoveryOn)
                    next=CaveArrival(db,tx,character,s,now); // local-world-discovery-v1: start the investigation
                else if(s.Phase=="chase" && s.LegEndMs<=now && s.TargetKind!=0 && DiscoveryOn)
                {
                    // local-world-discovery-v1: scouting a fort, holy site, pass or alliance building (report mail after the commit).
                    TargetObjectReport(db,tx,character,s,s.LegEndMs,now);
                    next=ReturnLeg(db,tx,character,s with{X=s.ToX,Y=s.ToY,TargetId=0,TargetKind=0},s.ToX,s.ToY,s.LegEndMs,now);
                }
                else if(s.Phase=="investigate" && s.WorkEndMs<=now && DiscoveryOn)
                    next=InvestigationEnd(db,tx,character,s,now);
                else if(s.Phase=="chase" && s.LegEndMs<=now)
                {
                    // local-scout-target-v1 arrival: report (state at arrival) queued in this transaction, mails after the commit.
                    var at=s.LegEndMs;
                    if(Settings.Targets is { } rules && Targets is { } targets)
                    {
                        var report=targets.Report(db,tx,character,s.TargetId,s.ToX,s.ToY,rules,Random.Shared.NextDouble(),at);
                        WorldObjectRegistry.Exec(db,tx,"""
                            INSERT INTO local_scout_reports(character_id,idx,leg,target_id,target_character,code,scout_type,scout_body,target_type,target_body,summary,state,
                              rule_revision,arrived_ms,created_ms,updated_ms) VALUES($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11,$12,$13,$14,$15,$15) ON CONFLICT DO NOTHING
                            """,character,s.Idx,s.Leg,s.TargetId,report.TargetCharacter,report.Code,report.ScoutMailType,report.ScoutBody,
                            (object?)report.TargetMailType??DBNull.Value,(object?)report.TargetBody??DBNull.Value,report.Summary,Mail is null?"skipped":"pending",
                            rules.Revision,at,now);
                    }
                    next=ReturnLeg(db,tx,character,s with{X=s.ToX,Y=s.ToY,TargetId=0},s.ToX,s.ToY,at,now);
                }
                else if(s.Phase=="station" && s.StationEndMs<=now)
                    next=ReturnLeg(db,tx,character,s,s.X,s.Y,s.StationEndMs,now);
                else if(s.Phase=="return" && s.LegEndMs<=now)
                {
                    var (cx,cy)=City(db,tx,character);
                    next=Put(db,tx,s with{Phase="idle",X=cx,Y=cy,Station=false,Auto=false,TargetKind=0,TargetId=0},s.LegEndMs);
                }
                if(next is null)break;
                s=next;
            }
            result.Add(s);
        }
        return result;
    }
    private LocalScout ReturnLeg(NpgsqlConnection db,NpgsqlTransaction tx,long character,LocalScout s,double fx,double fy,long at,long now)
    {
        var (cx,cy)=City(db,tx,character);
        var speed=s.Speed>0?s.Speed:Speed(SpeedBuff(db,tx,character));
        var travel=TravelMs(WorldCastlePlacement.Distance(fx,fy,cx,cy),speed);
        return Put(db,tx,s with{Phase="return",X=fx,Y=fy,FromX=fx,FromY=fy,ToX=cx,ToY=cy,LegStartMs=at,LegEndMs=checked(at+travel),Leg=s.Leg+1,StationEndMs=0,Speed=speed},at);
    }
    // Writes the row, the map object (moving/stationed scouts only) and one 'scout' event.
    private LocalScout Put(NpgsqlConnection db,NpgsqlTransaction tx,LocalScout s,long at,object? rule=null)
    {
        var n=s with{Revision=s.Revision+1};
        WorldObjectRegistry.Exec(db,tx,"""
            UPDATE local_scouts SET phase=$3,x=$4,y=$5,from_x=$6,from_y=$7,to_x=$8,to_y=$9,leg_start_ms=$10,leg_end_ms=$11,leg=$12,station=$13,station_end_ms=$14,
              train_start_ms=$15,train_end_ms=$16,speed=$17,group_size=$18,revision=$19,rule_json=CASE WHEN $20::text IS NULL THEN rule_json ELSE $20::jsonb END,updated_ms=$21,
              target_id=$22
            WHERE character_id=$1 AND idx=$2
            """,n.Character,n.Idx,n.Phase,n.X,n.Y,n.FromX,n.FromY,n.ToX,n.ToY,n.LegStartMs,n.LegEndMs,n.Leg,n.Station,n.StationEndMs,
            n.TrainStartMs,n.TrainEndMs,n.Speed,n.GroupSize,n.Revision,rule is null?null:JsonSerializer.Serialize(rule),WorldObjectRegistry.NowMs(),n.TargetId);
        if(DiscoveryOn)
            WorldObjectRegistry.Exec(db,tx,"UPDATE local_scouts SET target_kind=$3,work_start_ms=$4,work_end_ms=$5,auto=$6 WHERE character_id=$1 AND idx=$2",
                n.Character,n.Idx,n.TargetKind,n.WorkStartMs,n.WorkEndMs,n.Auto);
        var id=WorldCharIds.Scout(n.Character,n.Idx);
        if(n.Out)
        {
            var (px,py)=n.Moving?(n.FromX,n.FromY):(n.X,n.Y);
            px=Math.Clamp(px,0,WorldGrid.Extent-0.001);py=Math.Clamp(py,0,WorldGrid.Extent-0.001);
            var payload=JsonSerializer.Serialize(new Dictionary<string,object?>{["wire"]="Scouts",["fields"]=MapScout(n,at,0)});
            if(WorldObjectRegistry.Get(db,tx,id) is null)WorldObjectRegistry.Create(db,tx,WorldObjectKind.Scout,n.Character,px,py,1f,payload,id);
            else{WorldObjectRegistry.Move(db,tx,id,px,py);WorldObjectRegistry.UpdatePayload(db,tx,id,payload);}
        }
        else if(WorldObjectRegistry.Get(db,tx,id) is not null)WorldObjectRegistry.Remove(db,tx,id);
        Event(db,tx,n.Character,n.Idx,"scout",null,at);
        return n;
    }
    private static void Event(NpgsqlConnection db,NpgsqlTransaction tx,long character,int idx,string kind,(int X,int Y)[]? cells,long at)=>
        WorldObjectRegistry.Exec(db,tx,"INSERT INTO local_scout_events(character_id,idx,kind,cells,created_ms) VALUES($1,$2,$3,$4::jsonb,$5)",
            character,idx,kind,JsonSerializer.Serialize((cells??[]).Select(c=>new[]{c.X,c.Y})),at);
    // Relocation opens the new city square (own rule fog.openOnRelocate) and is pushed as a fog event.
    public (int X,int Y)[] RelocationOpened(long character,double x,double y)=>Tx(character,(db,tx,now)=>
    {
        if(!Settings.OpenOnRelocate)return Array.Empty<(int,int)>();
        Fog.Load(db,tx,character,x,y,out var opened);
        if(opened.Length>0)Event(db,tx,character,0,"fog",opened,now);
        return opened;
    });

    // ---------------------------------------------------------------- wire values
    // Original MapScout. Times: Train/Station ticks are remaining ticks (HandleMapScout), moves use
    // epoch milliseconds and units per second like the client-verified marches (local-marches-v1).
    public Dictionary<string,object?> MapScout(LocalScout s,long now,long allianceId)
    {
        static Dictionary<string,object?> P(double x,double y)=>new(){["X"]=(float)x,["Y"]=(float)y};
        var state=s.Phase switch{"dead"=>StateDead,"training"=>StateTraining,"explore"=>StateExplore,"station"=>StateStation,"return"=>StateReturn,"chase"=>StateChase,
            "investigate"=>StateInvestigate,_=>StateIdle};
        var (dx,dy)=(s.ToX-s.FromX,s.ToY-s.FromY);var len=Math.Sqrt(dx*dx+dy*dy);
        var moving=s.Moving;
        var pos=moving?P(s.FromX,s.FromY):P(s.X,s.Y);
        var scout=new Dictionary<string,object?>
        {
            ["Char"]=new Dictionary<string,object?>{["Id"]=WorldCharIds.Scout(s.Character,s.Idx),["Type"]=8,["Pos"]=pos,["Radius"]=1f,
                ["Dir"]=moving && len>0.001?P(dx/len,dy/len):P(0,1),["AllianceId"]=allianceId},
            ["Idx"]=s.Idx,["PlayerId"]=WorldCharIds.Castle(s.Character),["State"]=state,["FogExploreSize"]=s.GroupSize,
            ["Movestate"]=moving?2:s.Phase=="station"?3:1
        };
        if(s.Phase=="training")
        {
            scout["TrainTick"]=(int)Math.Max(0,Math.Ceiling((s.TrainEndMs-now)/(double)NativeWorldClock.IntervalMs));
            scout["TrainTickTotal"]=(int)Math.Max(1,Math.Ceiling((s.TrainEndMs-s.TrainStartMs)/(double)NativeWorldClock.IntervalMs));
        }
        if(s.Phase=="station")scout["StationTick"]=(int)Math.Max(0,Math.Ceiling((s.StationEndMs-now)/(double)NativeWorldClock.IntervalMs));
        if(s.Phase=="explore")scout["FogDstGrid"]=P(s.ToX,s.ToY);
        // Chase (ScoutHandler.HandleMapScout reads TargetId/TargetCharType/Name for the queue text LC_SCOUT_SCOUTING).
        if(s.Phase=="chase" && s.TargetKind==0){scout["TargetId"]=s.TargetId;scout["TargetCharType"]=3;}
        // local-world-discovery-v1: chase to a cave (ScoutHandler.IsGoToCave: Chase + TargetSubType NormalCav + TargetSubId) or
        // another map object; investigation (HandleMapScout: Tick2Time(InvestigateTick, InvestigateTickTotal), TargetId = cave id).
        if(s.Phase=="chase" && s.TargetKind!=0)
        {
            scout["TargetId"]=s.TargetId;scout["TargetCharType"]=s.TargetKind;
            if(s.TargetKind==LocalDiscovery.KindCave){scout["TargetSubType"]=0;scout["TargetSubId"]=checked((int)s.TargetId);}
        }
        if(s.Phase=="investigate")
        {
            scout["TargetId"]=s.TargetId;scout["InvestigateCavType"]=0;scout["TargetCharType"]=LocalDiscovery.KindCave;
            scout["InvestigateTick"]=(int)Math.Max(0,Math.Ceiling((s.WorkEndMs-now)/(double)NativeWorldClock.IntervalMs));
            scout["InvestigateTickTotal"]=(int)Math.Max(1,Math.Ceiling((s.WorkEndMs-s.WorkStartMs)/(double)NativeWorldClock.IntervalMs));
        }
        if(moving)
        {
            var start=P(s.FromX,s.FromY);var end=P(s.ToX,s.ToY);
            scout["Move"]=new Dictionary<string,object?>
            {
                ["MoveId"]=checked((s.Character*WorldCharIds.ScoutSlots+s.Idx)*100_000+s.Leg%100_000),["Pos"]=start,["Path"]=new object[]{start,end},
                ["Speed"]=(float)s.Speed,["PosTs"]=s.LegStartMs,["PathIdx"]=0,["StartTs"]=s.LegStartMs,
                ["Target"]=s.Phase=="chase"
                    ?new Dictionary<string,object?>{["CharId"]=s.TargetId,["PlayerId"]=s.TargetKind==0?s.TargetId:0L,["AllianceId"]=0L}
                    :new Dictionary<string,object?>{["CharId"]=s.Phase=="return"?WorldCharIds.Castle(s.Character):0L,["PlayerId"]=s.Phase=="return"?WorldCharIds.Castle(s.Character):0L,["AllianceId"]=0L}
            };
        }
        return scout;
    }
    // ApiBuffNtf "building" group: buff 6005 = camp SpeedBuff (UIObjectMapUISelectScouts preview uses it).
    public Dictionary<string,object?>[] BuffNodes(long character)=>Run(db=>
    {
        var level=CampLevel(db,null,character);
        var camp=Settings.CampSpeedBuff?Camp(level):null;
        return camp is null || camp.SpeedBuff<=0?Array.Empty<Dictionary<string,object?>>():new[]{new Dictionary<string,object?>
        {
            ["Key"]="building."+_campType.ToString(CultureInfo.InvariantCulture),["Op"]=2,["Type"]=Settings.SpeedBuffId,["Vf"]=camp.SpeedBuff,["Expire"]=0L
        }};
    });

    // ---------------------------------------------------------------- storage helpers
    private List<LocalScout> Rows(NpgsqlConnection db,NpgsqlTransaction? tx,string where,params object[] args)
    {
        using var c=WorldObjectRegistry.Cmd(db,tx,"SELECT "+Columns+" FROM local_scouts WHERE "+where,args);
        using var r=c.ExecuteReader();var list=new List<LocalScout>();
        while(r.Read())list.Add(new(r.GetInt64(0),r.GetInt32(1),r.GetString(2),r.GetDouble(3),r.GetDouble(4),r.GetDouble(5),r.GetDouble(6),r.GetDouble(7),r.GetDouble(8),
            r.GetInt64(9),r.GetInt64(10),r.GetInt64(11),r.GetInt64(12),r.GetInt64(13),r.GetInt64(14),r.GetDouble(15),r.GetInt32(16),r.GetBoolean(17),r.GetInt64(18),r.GetInt64(19),
            r.GetInt32(20),r.GetInt64(21),r.GetInt64(22),r.GetBoolean(23)));
        return list;
    }
    private T Run<T>(Func<NpgsqlConnection,T> action){using var db=_data.OpenConnection();return action(db);}
    private T Tx<T>(long character,Func<NpgsqlConnection,NpgsqlTransaction,long,T> action)
    {
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();
        WorldObjectRegistry.Exec(db,tx,"SELECT pg_advisory_xact_lock($1,$2)",(int)(CharacterLock%int.MaxValue),checked((int)character));
        var result=action(db,tx,NowMs);tx.Commit();return result;
    }
}

public sealed class LocalScoutSimulation(LocalScoutService service,ILogger<LocalScoutSimulation> logger):BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer=new PeriodicTimer(TimeSpan.FromMilliseconds(250));
        while(await timer.WaitForNextTickAsync(stoppingToken))
        {
            try{service.AdvanceAll();}
            catch(Exception error) when(error is NpgsqlException or InvalidDataException or InvalidOperationException)
            {logger.LogWarning("Scout advance retried: {Error} {Reason}",error.GetType().Name,error.Message);}
        }
    }
}

// Request side (8029 train, 1140 explore, 1141 recall, 1050 scout path) and owner pushes.
public sealed partial class LocalScoutWire(VersionedProtocolAdapter protocol,LocalScoutService service,NativeWorldClock clock)
{
    public LocalScoutService Service=>service;
    public static bool Handles(VersionedProtocolAdapter.GatewayFrame frame)=>frame.ApiId switch
    {
        8029 or 1140 or 1141=>true,
        1050=>frame.Fields?.GetValueOrDefault("IsScout") is true,
        8039=>LocalScoutService.Current?.TargetsEnabled==true, // local-scout-target-v1 ApiScoutCostReq
        // local-world-discovery-v1: investigate info, scout fog records, auto exploration (item APIs 8026/8057/1059: IsItemApi).
        1045 or 1143 or 1145=>LocalScoutService.Current?.DiscoveryOn==true,
        1620 or 1621=>LocalScoutService.Current?.Settings.Discovery?.AutoExplore==true,
        _=>false
    };
    private byte[] Ack(int api,int code)=>protocol.Frame("ApiCommAck",new Dictionary<string,object?>{["Api"]=api,["Code"]=code});
    public byte[] ScoutFrame(LocalScout s)=>protocol.Frame("ApiScoutUpdateNtf",new Dictionary<string,object?>{["Scout"]=service.MapScout(s,service.NowMs,0),["Tick"]=clock.Tick});
    public byte[] FogFrame((int X,int Y)[] cells)=>cells.Length==0?[]:protocol.Frame("ApiUpdateFogInfoNtf",new Dictionary<string,object?>
    {
        ["Unlocked"]=cells.Select(c=>(object)new Dictionary<string,object?>{["X"]=c.X,["Y"]=c.Y}).ToArray(),["Locked"]=Array.Empty<object>()
    });
    private int _buffLevel=-1; // camp level of the last buff frame on this connection
    public byte[] BuffFrame(long character)
    {
        _buffLevel=service.CampLevel(character);
        return protocol.Frame("ApiBuffNtf",new Dictionary<string,object?>
        {
            ["Key"]="building",["Buff"]=new Dictionary<string,object?>{["Nodes"]=service.BuffNodes(character).Cast<object>().ToArray()}
        });
    }
    public object[] EnterScouts(long character)=>service.Scouts(character).Select(s=>(object)service.MapScout(s,service.NowMs,0)).ToArray();
    public byte[] Handle(VersionedProtocolAdapter.GatewayFrame frame,long character)
    {
        var f=frame.Fields??new Dictionary<string,object?>();
        int Idx()=>f.GetValueOrDefault("Idx") is int i?i:0;
        switch(frame.ApiId)
        {
            case 8029:
            {
                var r=service.Train(character,Idx());
                return r.Scout is { } s && r.Code==LocalScoutService.Ok?ScoutFrame(s).Concat(Ack(8029,r.Code)).ToArray():Ack(8029,r.Code);
            }
            case 8039:
            {
                // ApiScoutCostAck = Loot{Type 1 resource, SubType 4 gold, Value} (UIObjectMapUISelectScouts proto 3/0: cost text and icon).
                var cost=f.GetValueOrDefault("TargetId") is long t?service.TargetCost(character,t):0L;
                return protocol.Frame("ApiScoutCostAck",new Dictionary<string,object?>{["Type"]=1,["SubType"]=4,["Value"]=cost});
            }
            case 1140:
            {
                // Target scouting (TargetId): cities with local-scout-target-v1; caves, forts, holy sites, passes and alliance
                // buildings with local-world-discovery-v1; everything else stays 8.
                if(f.GetValueOrDefault("TargetId") is long target && target!=0)
                {
                    var t=WorldCharIds.KindOf(target)!=WorldObjectKind.Castle && service.DiscoveryOn?service.ExploreObject(character,Idx(),target):
                        service.ExploreTarget(character,Idx(),target);
                    if(t.Scout is not { } chased || t.Code!=LocalScoutService.Ok)return Ack(1140,t.Code);
                    var reply=ScoutFrame(chased).AsEnumerable();
                    if(t.Wallet is { } wallet)reply=reply.Concat(protocol.Frame("ApiResourceNtf",new Dictionary<string,object?>
                        {["Res"]=LocalResourceProductionRules.Wallet.Select(w=>(object)new Dictionary<string,object?>{["Type"]=w.Type,["Value"]=wallet.GetValueOrDefault(w.Kind)}).ToArray()}));
                    return reply.Concat(Ack(1140,t.Code)).ToArray();
                }
                if(f.GetValueOrDefault("Dst") is not Dictionary<string,object?> dst || dst.GetValueOrDefault("X") is not float x || dst.GetValueOrDefault("Y") is not float y ||
                   !float.IsFinite(x) || !float.IsFinite(y))return Ack(1140,LocalScoutService.BadParam);
                var r=service.Explore(character,Idx(),x,y,f.GetValueOrDefault("Station") is true);
                return r.Scout is { } s && r.Code==LocalScoutService.Ok?ScoutFrame(s).Concat(Ack(1140,r.Code)).ToArray():Ack(1140,r.Code);
            }
            case 1141:
            {
                var r=service.Recall(character,Idx());
                return r.Scout is { } s && r.Code==LocalScoutService.Ok?ScoutFrame(s).Concat(Ack(1141,r.Code)).ToArray():Ack(1141,r.Code);
            }
            case 1045 or 1143 or 1145 or 1620 or 1621:return DiscoveryReply(frame,character); // local-world-discovery-v1
            default: // 1050 IsScout: straight path inside the map (same own rule as the march preview).
            {
                static (float X,float Y)? Point(object? v)=>v is Dictionary<string,object?> p && p.GetValueOrDefault("X") is float x && p.GetValueOrDefault("Y") is float y &&
                    WorldGrid.Inside(x,y)?(x,y):null;
                var src=Point(f.GetValueOrDefault("Src"));var dst=Point(f.GetValueOrDefault("Dst"));
                // fix/garrison-2: the trading post (CarriageHandler 4) also names SrcCharId/DstCharId; clienttest ct-garrison-011 showed
                // travel time 00:00:00 with member positions it does not know, so the map objects' own positions win.
                (float X,float Y)? At(object? id)=>LocalMarchWire.ObjectPosition(service.World.Registry,id) is { } o?((float)o.X,(float)o.Y):null;
                src=At(f.GetValueOrDefault("SrcCharId"))??src;dst=At(f.GetValueOrDefault("DstCharId"))??dst;
                var path=src is { } a && dst is { } b
                    ?new object[]{new Dictionary<string,object?>{["X"]=a.X,["Y"]=a.Y},new Dictionary<string,object?>{["X"]=b.X,["Y"]=b.Y}}:Array.Empty<object>();
                return protocol.Frame("ApiCharMovePathAck",new Dictionary<string,object?>{["Path"]=path});
            }
        }
    }
    // Pushes since the cursor: fog cells first, then the current state of every changed scout.
    public (long Cursor,byte[] Bytes) Changes(long character,long cursor)
    {
        var c=service.Changes(character,cursor);
        // A camp upgrade changes SpeedBuff: the path preview needs the new buff 6005 at once.
        var levelChanged=_buffLevel>=0 && service.CampLevel(character)!=_buffLevel;
        if(c.Cursor==cursor)return(cursor,levelChanged?BuffFrame(character):[]);
        var bytes=FogFrame(c.Opened).Concat(DiscoveryFrames(c,character)).Concat(c.Scouts.SelectMany(ScoutFrame));
        if(c.Buff || levelChanged)bytes=bytes.Concat(BuffFrame(character));
        return(c.Cursor,bytes.ToArray());
    }
}
