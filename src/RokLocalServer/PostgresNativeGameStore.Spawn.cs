// Assigned world position of this character (own rule new-character-v1).
// Null for historical characters, which keep the default diagnostic spawn.
public sealed partial class PostgresNativeGameStore
{
    private NativeSpawn? _spawn;
    public NativeSpawn? Spawn()
    {
        // Assignments are immutable once written, so only a found row is cached.
        if(_spawn is not null)return _spawn;
        using var db=_data.OpenConnection();
        return _spawn=NativeCharacterSpawns.Read(db,null,_character);
    }
    // Castle of the shared world registry (local-world-v1), if placed. Not cached:
    // relocation moves it.
    public (float X,float Y)? WorldCastlePosition()
    {
        using var db=_data.OpenConnection();
        using(var exists=new Npgsql.NpgsqlCommand("SELECT to_regclass('public.world_objects') IS NOT NULL",db))
            if(exists.ExecuteScalar() is not true)return null;
        using var cmd=new Npgsql.NpgsqlCommand("SELECT x,y FROM world_objects WHERE kind='castle' AND owner_character_id=$1",db);
        cmd.Parameters.AddWithValue(_character);using var r=cmd.ExecuteReader();
        return r.Read()?((float)r.GetDouble(0),(float)r.GetDouble(1)):null;
    }
    // Stored civilization (1..15) of an initialized character; 0 while pending.
    public int Civilization=>Profile.Civilization;
}
