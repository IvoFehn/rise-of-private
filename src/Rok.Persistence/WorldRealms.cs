using Npgsql;

namespace Rok.Persistence;

// Own rule local-realms-v1 (docs/local-rules/endgame.md): several map instances
// ("realms") on the one world register. A realm id is the server id the client
// sees (LoginAck.ServerId): home kingdoms (1, 1002, ...) and the Lost Kingdom
// instance of the KvK. Player-owned objects (castle, marches, scouts) belong to
// the owner's current realm; unowned nature objects (barbarians, forts, fields)
// keep realm 0 and are shared by every realm. characters.kingdom_id stays the
// login/account partition (1); the home kingdom after a migration and the KvK
// presence live in local_realm_state. Off (Enabled=false) = the previous single
// world without any realm column access.
public static class WorldRealms
{
    public const int Shared=0;
    public const long SchemaLock=726522101;
    public static bool Enabled {get;private set;}
    public static void Enable()=>Enabled=true;

    // Additive and idempotent. Existing owned rows take their owner's realm.
    public static void InitializeSchema(NpgsqlConnection db,NpgsqlTransaction tx,IEnumerable<(int Id,string Name)> kingdoms)
    {
        WorldObjectRegistry.Scalar(db,tx,"SELECT pg_advisory_xact_lock($1)",SchemaLock);
        WorldObjectRegistry.Exec(db,tx,"ALTER TABLE world_objects ADD COLUMN IF NOT EXISTS realm integer NOT NULL DEFAULT 0");
        WorldObjectRegistry.Exec(db,tx,"""
            CREATE TABLE IF NOT EXISTS local_realm_state(
             character_id bigint PRIMARY KEY REFERENCES characters(id),
             home integer NOT NULL CHECK(home>0),
             kvk_realm integer CHECK(kvk_realm>0),
             kvk_since_ms bigint,
             updated_ms bigint NOT NULL,
             rule_revision text NOT NULL)
            """);
        foreach(var (id,name) in kingdoms)
            WorldObjectRegistry.Exec(db,tx,"INSERT INTO kingdoms(id,name) VALUES($1,$2) ON CONFLICT(id) DO NOTHING",id,name);
        WorldObjectRegistry.Exec(db,tx,$"""
            UPDATE world_objects o SET realm={RealmSql}
            FROM characters c LEFT JOIN local_realm_state s ON s.character_id=c.id
            WHERE o.owner_character_id=c.id AND o.realm<>{RealmSql}
            """);
    }
    // SQL expression over characters c LEFT JOIN local_realm_state s.
    public const string RealmSql="COALESCE(s.kvk_realm,s.home,c.kingdom_id)";
    public const string HomeSql="COALESCE(s.home,c.kingdom_id)";

    // Current realm of a character: a KvK presence wins over the home kingdom.
    public static int Of(NpgsqlConnection db,NpgsqlTransaction? tx,long character)=>
        WorldObjectRegistry.Scalar(db,tx,$"SELECT {RealmSql} FROM characters c LEFT JOIN local_realm_state s ON s.character_id=c.id WHERE c.id=$1",character) is int r?r:1;
    public static int Home(NpgsqlConnection db,NpgsqlTransaction? tx,long character)=>
        WorldObjectRegistry.Scalar(db,tx,$"SELECT {HomeSql} FROM characters c LEFT JOIN local_realm_state s ON s.character_id=c.id WHERE c.id=$1",character) is int k?k:1;
    public static int? KvkRealm(NpgsqlConnection db,NpgsqlTransaction? tx,long character)=>
        WorldObjectRegistry.Scalar(db,tx,"SELECT kvk_realm FROM local_realm_state WHERE character_id=$1",character) as int?;

    public static void SetHome(NpgsqlConnection db,NpgsqlTransaction tx,long character,int home,string revision)=>
        WorldObjectRegistry.Exec(db,tx,"""
            INSERT INTO local_realm_state(character_id,home,updated_ms,rule_revision) VALUES($1,$2,$3,$4)
            ON CONFLICT(character_id) DO UPDATE SET home=EXCLUDED.home,updated_ms=EXCLUDED.updated_ms,rule_revision=EXCLUDED.rule_revision
            """,character,home,WorldObjectRegistry.NowMs(),revision);
    public static void SetKvk(NpgsqlConnection db,NpgsqlTransaction tx,long character,int? realm,string revision)
    {
        var home=Home(db,tx,character);var now=WorldObjectRegistry.NowMs();
        WorldObjectRegistry.Exec(db,tx,"""
            INSERT INTO local_realm_state(character_id,home,kvk_realm,kvk_since_ms,updated_ms,rule_revision) VALUES($1,$2,$3,$4,$4,$5)
            ON CONFLICT(character_id) DO UPDATE SET kvk_realm=EXCLUDED.kvk_realm,kvk_since_ms=EXCLUDED.kvk_since_ms,updated_ms=EXCLUDED.updated_ms,rule_revision=EXCLUDED.rule_revision
            """,character,home,(object?)realm??DBNull.Value,now,revision);
    }

    public static bool Visible(int objectRealm,int viewerRealm)=>!Enabled || objectRealm==Shared || objectRealm==viewerRealm;
}
