using System.Globalization;
using Npgsql;
using Rok.Persistence;

// Own rule local-world-terrain-npc-v1 (docs/local-rules/world-core.md "Geländemaske für Kartenobjekte"): server-spawned
// barbarians, barbarian forts and resource fields stay off blocked home-map terrain (local-world-terrain-v2 mask).
public sealed partial class LocalMarchService
{
    // One-off repair at the first refresh after a start: live, untouched spawns of the regular origins ('global', around
    // a castle) that stand on blocked terrain are removed like an expiry; the top-up of the same refresh (same transaction)
    // places replacements on free terrain. Kept: engaged objects ('idle' condition: no fight/rally/gatherer, and no march
    // on its way to it), explicit and test placements (origin 'explicit', 'near-castle:', 'stronghold:'), spawns around a
    // castle in a KvK realm (other client map). Audit: local_world_terrain_despawns.
    private int DespawnBlocked(NpgsqlConnection db,NpgsqlTransaction tx,string table,WorldTerrainObject kind,string idle,long now)
    {
        var rules=World.Config.Placement;
        if(rules.Terrain is null)return 0;
        if(table is not ("local_rss_nodes" or "local_barbarians" or "local_pvp_forts"))throw new ArgumentException("Unknown spawn table",nameof(table));
        var candidates=new List<(long Id,double X,double Y,string Origin)>();
        using(var c=Cmd(db,tx,$"""
            SELECT t.id,t.x,t.y,t.origin FROM {table} t
            WHERE t.removed_ms IS NULL AND {idle} AND (t.origin='global' OR t.origin LIKE 'castle:%' OR t.origin LIKE 'fort-castle:%')
              AND NOT EXISTS(SELECT 1 FROM local_marches m WHERE m.target_id=t.id AND m.state<>'done')
            ORDER BY t.id
            """))
        using(var r=c.ExecuteReader())
            while(r.Read())candidates.Add((r.GetInt64(0),r.GetDouble(1),r.GetDouble(2),r.GetString(3)));
        var removed=0;
        foreach(var (id,x,y,origin) in candidates)
        {
            if(rules.ObjectTerrainClear(x,y,kind))continue;
            var castleId=origin.StartsWith("castle:",StringComparison.Ordinal)?origin[7..]:origin.StartsWith("fort-castle:",StringComparison.Ordinal)?origin[12..]:null;
            if(castleId is not null && long.TryParse(castleId,NumberStyles.None,CultureInfo.InvariantCulture,out var cid) &&
               WorldObjectRegistry.Get(db,tx,cid) is { } castle && !WorldCastlePlacement.OnHomeMap(db,tx,castle))continue;
            Exec(db,tx,table=="local_rss_nodes"
                ?"UPDATE local_rss_nodes SET removed_ms=$2,updated_ms=$2 WHERE id=$1 AND removed_ms IS NULL"
                :$"UPDATE {table} SET state='expired',removed_ms=$2,updated_ms=$2 WHERE id=$1 AND removed_ms IS NULL",id,now);
            if(WorldObjectRegistry.Get(db,tx,id) is not null)WorldObjectRegistry.Remove(db,tx,id);
            Exec(db,tx,"""
                CREATE TABLE IF NOT EXISTS local_world_terrain_despawns(
                 id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
                 object_id bigint NOT NULL,
                 object_kind text NOT NULL,
                 origin text NOT NULL,
                 x double precision NOT NULL, y double precision NOT NULL,
                 rule_revision text NOT NULL,
                 created_ms bigint NOT NULL)
                """);
            Exec(db,tx,"INSERT INTO local_world_terrain_despawns(object_id,object_kind,origin,x,y,rule_revision,created_ms) VALUES($1,$2,$3,$4,$5,$6,$7)",
                id,kind.ToString(),origin,x,y,TerrainNpcRevision,now);
            _logger?.LogWarning("World {Kind} {Id} on blocked terrain at {X},{Y} despawned for a replacement ({Rule})",kind,id,x,y,TerrainNpcRevision);
            removed++;
        }
        return removed;
    }
    public const string TerrainNpcRevision="local-world-terrain-npc-v1";
}
