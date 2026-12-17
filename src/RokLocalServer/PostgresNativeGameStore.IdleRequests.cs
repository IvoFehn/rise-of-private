using Npgsql;

// Own rule local-idle-requests-v1 (docs/local-rules/idle-requests.md): per-character storage of
// the original GameSettingHandler bool settings (8048 BoolSettingReq / 8055 GetBoolSettingReq) and
// the BookmarkHandler map bookmarks (501 add, 502 list, 504 delete, 505 edit). Own additive tables,
// created idempotently on first use; nothing else is changed.
public sealed partial class PostgresNativeGameStore
{
    public const int BookmarkOk=1,BookmarkBadParam=4,BookmarkOverLimit=199,BookmarkAlreadyExist=200; // .ErrorCode
    private static readonly HashSet<string> IdleRequestSchemas=new();
    private static readonly object IdleRequestSchemaGate=new();

    private void EnsureIdleRequestSchema()
    {
        var id=_data.ConnectionString;
        lock(IdleRequestSchemaGate)
        {
            if(IdleRequestSchemas.Contains(id))return;
            using var db=_data.OpenConnection();using var tx=db.BeginTransaction();
            // Serializes concurrent installers in other processes on the same database.
            Execute(db,tx,"SELECT pg_advisory_xact_lock(hashtext('local_idle_requests'))");
            Execute(db,tx,"""
                CREATE TABLE IF NOT EXISTS local_bool_settings(
                  character_id bigint NOT NULL REFERENCES characters(id),
                  setting_type integer NOT NULL,
                  value integer NOT NULL,
                  updated_ms bigint NOT NULL,
                  PRIMARY KEY(character_id,setting_type))
                """);
            Execute(db,tx,"""
                CREATE TABLE IF NOT EXISTS local_map_bookmarks(
                  character_id bigint NOT NULL REFERENCES characters(id),
                  gs_id integer NOT NULL,
                  x double precision NOT NULL,
                  y double precision NOT NULL,
                  comment text NOT NULL,
                  tag text NOT NULL,
                  created_ms bigint NOT NULL,
                  updated_ms bigint NOT NULL,
                  PRIMARY KEY(character_id,gs_id,x,y))
                """);
            tx.Commit();IdleRequestSchemas.Add(id);
        }
    }

    // Upsert of every sent setting; an unchanged value is not rewritten. Last writer wins.
    public void SaveBoolSettings(IReadOnlyCollection<(int Type,int Value)> settings)
    {
        if(settings.Count==0)return;
        EnsureIdleRequestSchema();
        WithLock((db,tx)=>
        {
            foreach(var (type,value) in settings)
                Execute(db,tx,"""
                    INSERT INTO local_bool_settings VALUES($1,$2,$3,$4)
                    ON CONFLICT(character_id,setting_type) DO UPDATE SET value=excluded.value,updated_ms=excluded.updated_ms
                    WHERE local_bool_settings.value IS DISTINCT FROM excluded.value
                    """,_character,type,value,Now);
            return 0;
        });
    }

    public SortedDictionary<int,int> BoolSettings()
    {
        EnsureIdleRequestSchema();
        using var db=_data.OpenConnection();
        using var cmd=Cmd(db,null,"SELECT setting_type,value FROM local_bool_settings WHERE character_id=$1",_character);
        using var r=cmd.ExecuteReader();var result=new SortedDictionary<int,int>();
        while(r.Read())result[r.GetInt32(0)]=r.GetInt32(1);
        return result;
    }

    public (int GsId,double X,double Y,string Comment,string Tag)[] Bookmarks()
    {
        EnsureIdleRequestSchema();
        using var db=_data.OpenConnection();
        using var cmd=Cmd(db,null,"SELECT gs_id,x,y,comment,tag FROM local_map_bookmarks WHERE character_id=$1 ORDER BY created_ms,gs_id,x,y",_character);
        using var r=cmd.ExecuteReader();var result=new List<(int,double,double,string,string)>();
        while(r.Read())result.Add((r.GetInt32(0),r.GetDouble(1),r.GetDouble(2),r.GetString(3),r.GetString(4)));
        return result.ToArray();
    }

    // Original codes: GsMarkAlreadyExist for an existing position, GsMarkOverLimit at the limit.
    public int AddBookmark(int gsId,double x,double y,string comment,string tag,int limit)
    {
        EnsureIdleRequestSchema();
        return WithLock((db,tx)=>
        {
            if(Scalar(db,tx,"SELECT EXISTS(SELECT 1 FROM local_map_bookmarks WHERE character_id=$1 AND gs_id=$2 AND x=$3 AND y=$4)",_character,gsId,x,y) is true)return BookmarkAlreadyExist;
            if((long)Scalar(db,tx,"SELECT count(*) FROM local_map_bookmarks WHERE character_id=$1",_character)!>=limit)return BookmarkOverLimit;
            Execute(db,tx,"INSERT INTO local_map_bookmarks VALUES($1,$2,$3,$4,$5,$6,$7,$7)",_character,gsId,x,y,comment,tag,Now);
            return BookmarkOk;
        });
    }

    public int EditBookmark(int gsId,double x,double y,string comment,string tag)
    {
        EnsureIdleRequestSchema();
        return WithLock((db,tx)=>Execute(db,tx,"""
            UPDATE local_map_bookmarks SET comment=$5,tag=$6,updated_ms=$7
            WHERE character_id=$1 AND gs_id=$2 AND x=$3 AND y=$4
            """,_character,gsId,x,y,comment,tag,Now)==1?BookmarkOk:BookmarkBadParam);
    }

    // Idempotent: absent positions are ignored. Returns the number of removed bookmarks.
    public int DeleteBookmarks(IReadOnlyCollection<(int GsId,double X,double Y)> positions)
    {
        if(positions.Count==0)return 0;
        EnsureIdleRequestSchema();
        return WithLock((db,tx)=>positions.Sum(p=>Execute(db,tx,
            "DELETE FROM local_map_bookmarks WHERE character_id=$1 AND gs_id=$2 AND x=$3 AND y=$4",_character,p.GsId,p.X,p.Y)));
    }

    // Name of any registered character (PlayerId = 1_000_000 + character); null when unknown.
    public string? CharacterName(long playerId)
    {
        var character=playerId-1_000_000;if(character<=0)return null;
        using var db=_data.OpenConnection();
        return Scalar(db,null,"SELECT name FROM characters WHERE id=$1",character) as string;
    }
}
