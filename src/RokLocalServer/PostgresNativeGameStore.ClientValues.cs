using System.Globalization;
using Npgsql;

// Own rule local-client-values-v1 (docs/local-rules/client-values.md): the original
// KVHandler/KVBytesHandler values (trigger tutorials, hero marks, filters, ...) are
// stored per character in their own additive table. FTE_STATE keeps character_values.
// Own rule local-foreign-city-v1: read-only building view of another character.
public sealed partial class PostgresNativeGameStore
{
    public const short ClientStringValue=1,ClientBytesValue=2,ClientBytesKvValue=3;
    private static readonly HashSet<string> ClientValueSchemas=new();
    private static readonly object ClientValueSchemaGate=new();

    private void EnsureClientValueSchema()
    {
        var id=_data.ConnectionString;
        lock(ClientValueSchemaGate)
        {
            if(ClientValueSchemas.Contains(id))return;
            using var db=_data.OpenConnection();using var tx=db.BeginTransaction();
            // Serializes concurrent installers in other processes on the same database.
            Execute(db,tx,"SELECT pg_advisory_xact_lock(hashtext('local_client_values'))");
            Execute(db,tx,"""
                CREATE TABLE IF NOT EXISTS local_client_values(
                  character_id bigint NOT NULL REFERENCES characters(id),
                  kind smallint NOT NULL CHECK(kind IN (1,2,3)),
                  key text NOT NULL,
                  value bytea NOT NULL,
                  updated_ms bigint NOT NULL,
                  PRIMARY KEY(character_id,kind,key))
                """);
            tx.Commit();ClientValueSchemas.Add(id);
        }
    }

    // Idempotent upsert; an unchanged value is not rewritten.
    public void SaveClientValue(short kind,string key,byte[] value)
    {
        if(kind is not (ClientStringValue or ClientBytesValue or ClientBytesKvValue))throw new ArgumentOutOfRangeException(nameof(kind));
        EnsureClientValueSchema();
        WithLock((db,tx)=>Execute(db,tx,"""
            INSERT INTO local_client_values VALUES($1,$2,$3,$4,$5)
            ON CONFLICT(character_id,kind,key) DO UPDATE SET value=excluded.value,updated_ms=excluded.updated_ms
            WHERE local_client_values.value IS DISTINCT FROM excluded.value
            """,_character,kind,key,value,Now));
    }

    public byte[]? ClientValue(short kind,string key)
    {
        EnsureClientValueSchema();
        using var db=_data.OpenConnection();
        return Scalar(db,null,"SELECT value FROM local_client_values WHERE character_id=$1 AND kind=$2 AND key=$3",_character,kind,key) as byte[];
    }

    // Completed buildings of another existing character (PlayerId = 1_000_000 + character).
    // Read-only: no ownership lock, no job projection. Null when the player does not exist.
    public Dictionary<string,object?>[]? ForeignBuildingSnapshot(long playerId)
    {
        var character=playerId-1_000_000;if(character<=0 || character==_character)return null;
        using var db=_data.OpenConnection();
        if(Scalar(db,null,"SELECT EXISTS(SELECT 1 FROM characters WHERE id=$1 AND civilization<>0)",character) is not true)return null;
        using var cmd=Cmd(db,null,"SELECT id,kind,level,coalesce(x,0),coalesce(y,0),coalesce(state,1) FROM buildings WHERE character_id=$1 ORDER BY id",character);
        using var r=cmd.ExecuteReader();var result=new List<Dictionary<string,object?>>();var hall=NativeCityGeometry.TownCenterPosition();
        while(r.Read())
        {
            var id=r.GetString(0);var kind=r.GetString(1);var level=r.GetInt32(2);
            int type;if(kind=="city_hall")type=1;else if(!int.TryParse(kind,NumberStyles.None,CultureInfo.InvariantCulture,out type))continue;
            if(level<1 || r.GetInt32(5)==4)continue;
            result.Add(new(){["Id"]=WireBuildingId(id),["Type"]=type,["Level"]=level,
                ["Pos"]=new Dictionary<string,object?>{["X"]=id=="1"?hall.X:r.GetInt32(3),["Y"]=id=="1"?hall.Y:r.GetInt32(4)},
                ["State"]=1});
        }
        return result.ToArray();
    }
}
