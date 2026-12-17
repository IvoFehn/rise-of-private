using System.Text.Json;
using Npgsql;
using Rok.NativeFogV981;

// Own rule local-fte-v1 (docs/local-rules/fte.md): server side of the played v1 intro.
// - durable record of ApiFteStepReq(20) telemetry (grants nothing; the client's own save
//   point stays FTE_STATE written with ApiSetValueReq),
// - "in tutorial" = FTE_STATE missing/empty or finishTutorial != true,
// - FTE-only scouting: one idle scout once a scout camp is complete, ApiExploreReq records a
//   'fog' quest event (quest 18, condition 14) and opens the explored square.
// Additive tables in the own schema ledger only.
public sealed class LocalFteStore(string connection,NewCharacterFte rules,IReadOnlyDictionary<int,int> scoutGroupSizes)
{
    public const string Schema="local-fte-v1";
    public const int FogCell=LocalFogGeometry.TileSize,ScoutIdx=1;
    // Client MAP_SIZE (450 with TerritoryGridWidth 16, see LocalFogGeometry); was 400 (fog crash fresh-3/4).
    public static int FogSide=>LocalFogGeometry.ClientSide;
    private const string Sql="""
        CREATE TABLE IF NOT EXISTS local_fte_steps(
         id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
         character_id bigint NOT NULL REFERENCES characters(id),
         step integer NOT NULL CHECK(step BETWEEN -1 AND 100000),
         step_key text NOT NULL CHECK(length(step_key)<=80),
         version text NOT NULL CHECK(length(version)<=40),
         received_ms bigint NOT NULL);
        CREATE INDEX IF NOT EXISTS local_fte_steps_character ON local_fte_steps(character_id,id);
        CREATE TABLE IF NOT EXISTS local_fte_explores(
         id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
         character_id bigint NOT NULL REFERENCES characters(id),
         x integer NOT NULL CHECK(x BETWEEN 0 AND 399),y integer NOT NULL CHECK(y BETWEEN 0 AND 399),
         size integer NOT NULL CHECK(size BETWEEN 1 AND 50),cells integer NOT NULL CHECK(cells>=0),
         created_ms bigint NOT NULL);
        """;
    private readonly NpgsqlDataSource _data=NpgsqlDataSource.Create(connection);
    public NewCharacterFte Rules=>rules;
    public static LocalFteStore? Current { get; set; }

    public void Initialize()
    {
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();
        Rok.Persistence.LocalSchemaLedger.Apply(db,tx,Schema,Sql);tx.Commit();
    }

    public void Record(long character,int step,string key,string version)
    {
        // Bounded client strings; an out-of-range report is dropped, never an error to the client.
        if(!rules.RecordSteps || character<1 || step is < -1 or > 100000)return;
        key=key.Length>80?key[..80]:key;version=version.Length>40?version[..40]:version;
        using var cmd=_data.CreateCommand("INSERT INTO local_fte_steps(character_id,step,step_key,version,received_ms) SELECT $1,$2,$3,$4,$5 WHERE EXISTS(SELECT 1 FROM characters WHERE id=$1)");
        foreach(var v in new object[]{character,step,key,version,DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()})cmd.Parameters.AddWithValue(v);
        cmd.ExecuteNonQuery();
    }

    // The client's own save point. Missing/empty/unparsable or not finished = still in the intro.
    public bool InTutorial(long character)
    {
        if(character<1)return false;
        using var cmd=_data.CreateCommand("SELECT (SELECT value FROM character_values WHERE character_id=$1 AND key='FTE_STATE'),EXISTS(SELECT 1 FROM characters WHERE id=$1 AND civilization BETWEEN 1 AND 15)");
        cmd.Parameters.AddWithValue(character);
        using var r=cmd.ExecuteReader();
        if(!r.Read() || !r.GetBoolean(1))return false;
        return !Finished(r.IsDBNull(0)?null:r.GetString(0));
    }
    public static bool Finished(string? state)
    {
        if(string.IsNullOrWhiteSpace(state))return false;
        try{using var doc=JsonDocument.Parse(state);return doc.RootElement.ValueKind==JsonValueKind.Object && doc.RootElement.TryGetProperty("finishTutorial",out var f) && f.ValueKind==JsonValueKind.True;}
        catch(JsonException){return false;}
    }

    // Highest completed scout camp level (0 = none).
    public int ScoutCampLevel(long character)
    {
        using var cmd=_data.CreateCommand("SELECT coalesce(max(level),0) FROM buildings WHERE character_id=$1 AND kind=$2 AND state=1 AND level>=1");
        cmd.Parameters.AddWithValue(character);cmd.Parameters.AddWithValue(rules.ScoutCampType.ToString(System.Globalization.CultureInfo.InvariantCulture));
        return Convert.ToInt32(cmd.ExecuteScalar());
    }
    public bool ScoutAvailable(long character)=>rules.Scouting && InTutorial(character) && ScoutCampLevel(character)>=1;
    private int GroupSize(long character)=>scoutGroupSizes.GetValueOrDefault(Math.Max(1,ScoutCampLevel(character)),5);

    public static long ScoutCharId(long character)=>Rok.Persistence.WorldCharIds.Scout(character,ScoutIdx);
    // Original MapScout, state Idle (1), at the city. FogExploreSize = buildingfunction_scoutcamp.GroupSize.
    public Dictionary<string,object?> Scout(long character,float x,float y)=>new()
    {
        ["Char"]=new Dictionary<string,object?>{["Id"]=ScoutCharId(character),["Type"]=8,["Pos"]=new Dictionary<string,object?>{["X"]=x,["Y"]=y},
            ["Radius"]=1f,["Dir"]=new Dictionary<string,object?>{["X"]=0f,["Y"]=1f},["AllianceId"]=0L},
        ["Idx"]=ScoutIdx,["PlayerId"]=1_000_000+character,["State"]=1,["FogExploreSize"]=GroupSize(character)
    };

    // ApiExploreReq during the intro: the explore block the client highlights at the destination
    // (FogMgr.GetFadeGroupId: aligned GroupSize x GroupSize tiles), stored by its centre cell.
    public bool Explore(long character,float x,float y)
    {
        if(!ScoutAvailable(character) || !float.IsFinite(x) || !float.IsFinite(y) || x<0 || y<0 || x>=LocalFogGeometry.WorldExtent || y>=LocalFogGeometry.WorldExtent)return false;
        var size=GroupSize(character);
        var cx=LocalFogGeometry.GroupStart(LocalFogGeometry.Tile(x),size)+size/2;var cy=LocalFogGeometry.GroupStart(LocalFogGeometry.Tile(y),size)+size/2;
        using var cmd=_data.CreateCommand("INSERT INTO local_fte_explores(character_id,x,y,size,cells,created_ms) VALUES($1,$2,$3,$4,$5,$6)");
        foreach(var v in new object[]{character,cx,cy,size,size*size,DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()})cmd.Parameters.AddWithValue(v);
        cmd.ExecuteNonQuery();return true;
    }

    // Intro fog. Client tests 2026-10-07 (fresh-3/4) crashed in FogSystem.HasFogAt/InitFogSystem
    // because the raster was 400 x 400 while the client's MAP_SIZE is 450 (TerritoryGridWidth 16):
    // closed cells beyond bit 160000 made the client read past the 20000-byte buffer. The raster now
    // has the client geometry (LocalFogGeometry). closedFogRadiusCells>0: open map with a closed square
    // of that radius around the city; 0: everything inside the world closed.
    public byte[] Fog(long character,float cityX,float cityY)
    {
        var side=FogSide;
        var bytes=rules.ClosedFogRadiusCells>0?LocalFogGeometry.AllOpen(side):LocalFogGeometry.ClosedWorld(side);
        var cityCx=LocalFogGeometry.Tile(cityX);var cityCy=LocalFogGeometry.Tile(cityY);
        void Set(int cx,int cy,int size,bool open)
        {
            foreach(var (x,y) in LocalFogStore.Square(cx,cy,size))
                if((uint)x<(uint)Math.Min(side,LocalFogGeometry.WorldCells) && (uint)y<(uint)Math.Min(side,LocalFogGeometry.WorldCells))LocalFogGeometry.Set(bytes,side,x,y,open);
        }
        void Open(int cx,int cy,int size)=>Set(cx,cy,size,true);
        if(rules.ClosedFogRadiusCells>0)Set(cityCx,cityCy,rules.ClosedFogRadiusCells*2+1,false);
        Open(cityCx,cityCy,rules.FogOpenRadiusCells*2+1);
        using(var cmd=_data.CreateCommand("SELECT x,y,size FROM local_fte_explores WHERE character_id=$1"))
        {
            cmd.Parameters.AddWithValue(character);
            using var r=cmd.ExecuteReader();while(r.Read())Open(r.GetInt32(0),r.GetInt32(1),r.GetInt32(2));
        }
        _=new NativeFogRaster(FogSide,bytes); // shape check (client side, complete buffer, open padding)
        return bytes;
    }
}
