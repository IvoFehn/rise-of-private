using Npgsql;

// Own rule new-character-v1 (docs/local-rules/new-character.md): every newly
// initialized character owns one distinct world tile per kingdom. Characters
// without a row keep the historical default spawn (ROK_NATIVE_MAP_SPAWN or
// 3465,5265); that default tile is therefore never assigned to a new character.
public sealed record NativeSpawnGrid(int TileSize,int DefaultX,int DefaultY,int Border,string Revision)
{
    public const int WorldExtent=7200;
    public int Tiles=>WorldExtent/TileSize;
}
public sealed record NativeSpawn(long CharacterId,int TileX,int TileY,float X,float Y,bool Created);

public static class NativeCharacterSpawns
{
    public const string SchemaName="native-character-spawns-v1";
    private const string Sql="""
        CREATE TABLE native_character_spawns(
         character_id bigint PRIMARY KEY REFERENCES characters(id),
         kingdom_id integer NOT NULL,
         tile_x integer NOT NULL CHECK(tile_x>=0),
         tile_y integer NOT NULL CHECK(tile_y>=0),
         x real NOT NULL CHECK(x>0 AND x<7200),
         y real NOT NULL CHECK(y>0 AND y<7200),
         rule_revision text NOT NULL,
         created_ms bigint NOT NULL CHECK(created_ms>=0),
         UNIQUE(kingdom_id,tile_x,tile_y)
        );
        """;
    // Recorded in the own-schema ledger: schema_revisions must stay equal to
    // the retained recovery export.
    public static void Initialize(NpgsqlConnection db,NpgsqlTransaction tx)=>Rok.Persistence.LocalSchemaLedger.Apply(db,tx,SchemaName,Sql);

    // Idempotent: an existing assignment is returned unchanged.
    public static NativeSpawn Assign(NpgsqlConnection db,NpgsqlTransaction tx,long character,int kingdom,NativeSpawnGrid grid)
    {
        Initialize(db,tx);
        if(Read(db,tx,character) is { } existing)return existing;
        var size=grid.TileSize;var tiles=grid.Tiles;
        var home=(X:grid.DefaultX/size,Y:grid.DefaultY/size);var offset=(X:grid.DefaultX-home.X*size,Y:grid.DefaultY-home.Y*size);
        var taken=new HashSet<(int,int)>{home};
        using(var cmd=new NpgsqlCommand("SELECT tile_x,tile_y FROM native_character_spawns WHERE kingdom_id=$1",db,tx))
        {
            cmd.Parameters.AddWithValue(kingdom);using var r=cmd.ExecuteReader();
            while(r.Read())taken.Add((r.GetInt32(0),r.GetInt32(1)));
        }
        for(var ring=1;ring<tiles;ring++)
            for(var dy=-ring;dy<=ring;dy++)
                for(var dx=-ring;dx<=ring;dx++)
                {
                    if(Math.Max(Math.Abs(dx),Math.Abs(dy))!=ring)continue;
                    var tile=(X:home.X+dx,Y:home.Y+dy);
                    if(tile.X<grid.Border || tile.Y<grid.Border || tile.X>=tiles-grid.Border || tile.Y>=tiles-grid.Border || taken.Contains(tile))continue;
                    float x=tile.X*size+offset.X,y=tile.Y*size+offset.Y;
                    Execute(db,tx,"INSERT INTO native_character_spawns VALUES($1,$2,$3,$4,$5,$6,$7,$8)",character,kingdom,tile.X,tile.Y,x,y,grid.Revision,DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                    return new(character,tile.X,tile.Y,x,y,true);
                }
        throw new InvalidOperationException("No free spawn tile left in this kingdom");
    }

    public static NativeSpawn? Read(NpgsqlConnection db,NpgsqlTransaction? tx,long character)
    {
        if(Scalar(db,tx,"SELECT to_regclass('public.native_character_spawns') IS NOT NULL") is not true)return null;
        using var cmd=new NpgsqlCommand("SELECT tile_x,tile_y,x,y FROM native_character_spawns WHERE character_id=$1",db,tx);
        cmd.Parameters.AddWithValue(character);using var r=cmd.ExecuteReader();
        return r.Read()?new(character,r.GetInt32(0),r.GetInt32(1),r.GetFloat(2),r.GetFloat(3),false):null;
    }

    private static object? Scalar(NpgsqlConnection db,NpgsqlTransaction? tx,string sql,params object[] values)
    {using var cmd=new NpgsqlCommand(sql,db,tx);foreach(var v in values)cmd.Parameters.AddWithValue(v);return cmd.ExecuteScalar();}
    private static void Execute(NpgsqlConnection db,NpgsqlTransaction tx,string sql,params object[] values)
    {using var cmd=new NpgsqlCommand(sql,db,tx);foreach(var v in values)cmd.Parameters.AddWithValue(v);cmd.ExecuteNonQuery();}
}
