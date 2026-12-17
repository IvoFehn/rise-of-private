using System.Text.Json;
using Npgsql;

namespace Rok.Persistence;

// Own placement rule local-world-placement-v1 (docs/local-rules/world-core.md).
// The official spawn/relocation algorithm is unknown. Values are configurable
// through config/local-game-rules.json -> worldMap.placement.
public sealed record WorldPlacementRules(double CenterX,double CenterY,double Margin,double MinCastleDistance,
    double MinObjectDistance,double RingStep,int MaxRings,string Revision)
{
    // Default center = existing local spawn (3465,5265) so that character 1
    // keeps the verified single-player city position.
    public static WorldPlacementRules Default {get;}=new(3465,5265,60,48,24,48,70,"local-world-placement-v1");
    public static WorldPlacementRules FromJson(JsonElement placement,double? centerX=null,double? centerY=null)
    {
        double D(string name,double fallback)=>placement.ValueKind==JsonValueKind.Object && placement.TryGetProperty(name,out var v)?v.GetDouble():fallback;
        var d=Default;
        var center=placement.ValueKind==JsonValueKind.Object && placement.TryGetProperty("center",out var c) && c.ValueKind==JsonValueKind.Array
            ?(c[0].GetDouble(),c[1].GetDouble()):(centerX??d.CenterX,centerY??d.CenterY);
        var rules=new WorldPlacementRules(center.Item1,center.Item2,D("margin",d.Margin),D("minCastleDistance",d.MinCastleDistance),
            D("minObjectDistance",d.MinObjectDistance),D("ringStep",d.RingStep),(int)D("maxRings",d.MaxRings),d.Revision);
        // Own rule local-world-terrain-v1: optional land sample points (scripts/extract-map-land-points.py, local file).
        if(placement.ValueKind==JsonValueKind.Object && placement.TryGetProperty("landPointsFile",out var file) && file.GetString() is { Length:>0 } path)
            rules=rules with{LandPoints=LoadLandPoints(path)};
        // Own rule local-world-terrain-v2: blocked terrain (mountains, lakes, rivers, canyons) from the client map assets.
        if(placement.ValueKind==JsonValueKind.Object && placement.TryGetProperty("terrain",out var terrain) && WorldTerrainSettings.FromJson(terrain) is { } settings)
            rules=rules with{Terrain=settings.Load(),TerrainClearance=settings.Clearance,ObjectTerrainClearance=settings.ObjectClearance};
        rules.Validate();return rules;
    }
    // Village/cave/resource points of the client map (world units): designer-placed on walkable land.
    public IReadOnlyList<(double X,double Y)>? LandPoints {get;init;}
    // local-world-terrain-v2: castles keep 'TerrainClearance' units to every blocked terrain cell (null = no terrain check).
    public WorldTerrainMask? Terrain {get;init;}
    public double TerrainClearance {get;init;}
    // Nearest-free search around a preferred position: radius and step (one client map tile).
    public double NearestSearchRadius {get;init;}=480;
    public double NearestSearchStep {get;init;}=WorldTerrainMask.Cell;
    public bool TerrainClear(double x,double y)=>Terrain is not { } t || t.Clear(x,y,TerrainClearance);
    // local-world-terrain-npc-v1: barbarians, forts, resource fields and alliance buildings keep their (smaller) clearance.
    public WorldObjectTerrainClearance ObjectTerrainClearance {get;init;}=WorldObjectTerrainClearance.Default;
    public bool ObjectTerrainClear(double x,double y,WorldTerrainObject kind)=>Terrain is not { } t || t.Clear(x,y,ObjectTerrainClearance.For(kind));
    public static IReadOnlyList<(double X,double Y)> LoadLandPoints(string path)
    {
        using var doc=JsonDocument.Parse(File.ReadAllBytes(path));
        var list=doc.RootElement.GetProperty("points").EnumerateArray().Select(p=>(p[0].GetDouble(),p[1].GetDouble()))
            .Where(p=>WorldGrid.Inside(p.Item1,p.Item2)).ToArray();
        if(list.Length<100)throw new InvalidDataException("Land point file needs at least 100 points: "+path);
        return list;
    }
    public void Validate()
    {
        if(!WorldGrid.Inside(CenterX,CenterY) || Margin<0 || Margin*2>=WorldGrid.Extent || MinCastleDistance<=0 || MinObjectDistance<0 ||
           RingStep<MinCastleDistance || MaxRings is <1 or >1000)
            throw new InvalidDataException("Invalid world placement rules");
    }
    public bool InsideMargin(double x,double y)=>WorldGrid.Inside(x,y) && x>=Margin && y>=Margin && x<=WorldGrid.Extent-Margin && y<=WorldGrid.Extent-Margin;
}

public enum WorldPlacementCheck { Free, OutsideMap, Occupied, Terrain }

// Central placement API. Other features (new characters, relocation) must call
// these functions inside their own transaction; a transaction advisory lock
// serializes concurrent placements so two castles never take the same spot.
public static class WorldCastlePlacement
{
    public const long PlacementLock=726522002;

    // Idempotent: returns the existing castle or places a new one at the first
    // free deterministic ring position around the center.
    // A free preferred position (e.g. the spawn tile of new-character-v1) wins
    // over the ring search, so login and world map show the same city.
    public static WorldObject EnsureCastle(NpgsqlConnection db,NpgsqlTransaction tx,long characterId,WorldPlacementRules rules,string payloadJson="{}",(double X,double Y)? preferred=null)
    {
        var id=WorldCharIds.Castle(characterId);
        if(WorldObjectRegistry.Get(db,tx,id) is { } existing)return existing;
        Lock(db,tx);
        if(WorldObjectRegistry.Get(db,tx,id) is { } raced)return raced;
        // local-world-terrain-v2: a blocked or occupied preferred position moves to the nearest free spot around it.
        var spot=(preferred is { } p?FindNearestFree(db,tx,rules,p.X,p.Y,id):null)??
            FindFree(db,tx,rules,id)??throw new InvalidOperationException("No free castle position");
        return WorldObjectRegistry.Create(db,tx,WorldObjectKind.Castle,characterId,spot.X,spot.Y,1f,payloadJson);
    }
    public static WorldObject EnsureCastle(string connection,long characterId,WorldPlacementRules rules,string payloadJson="{}")
    {
        using var registry=new WorldObjectRegistry(connection);using var db=registry.Open();using var tx=db.BeginTransaction();
        WorldObjectRegistry.InitializeSchema(db,tx);
        var castle=EnsureCastle(db,tx,characterId,rules,payloadJson);tx.Commit();return castle;
    }
    public static void Lock(NpgsqlConnection db,NpgsqlTransaction tx)=>WorldObjectRegistry.Scalar(db,tx,"SELECT pg_advisory_xact_lock($1)",PlacementLock);

    public static WorldPlacementCheck Check(NpgsqlConnection db,NpgsqlTransaction? tx,WorldPlacementRules rules,double x,double y,long? ignoreCharId=null)
    {
        if(!rules.InsideMargin(x,y))return WorldPlacementCheck.OutsideMap;
        // local-world-terrain-v2: home-map terrain for castle placements (callers pass the castle id); a castle currently in
        // a KvK realm (other client map) is not checked. Spawned objects use CheckObject (local-world-terrain-npc-v1).
        if(ignoreCharId is { } castleId && WorldCharIds.KindOf(castleId)==WorldObjectKind.Castle && !rules.TerrainClear(x,y) &&
           !(WorldRealms.Enabled && WorldRealms.KvkRealm(db,tx,WorldCharIds.CharacterOfCastle(castleId)) is not null))return WorldPlacementCheck.Terrain;
        var reach=Math.Max(rules.MinCastleDistance,rules.MinObjectDistance);
        // local-realms-v1: a castle only collides with objects of its own realm and shared objects.
        int? realm=WorldRealms.Enabled && ignoreCharId is { } self && WorldCharIds.KindOf(self)==WorldObjectKind.Castle
            ?WorldRealms.Of(db,tx,WorldCharIds.CharacterOfCastle(self)):null;
        foreach(var o in WorldObjectRegistry.Query(db,tx,WorldRect.Around(x,y,reach)))
        {
            if(o.CharId==ignoreCharId)continue;
            if(realm is { } own && !WorldRealms.Visible(o.Realm,own))continue;
            var need=o.Kind==WorldObjectKind.Castle?rules.MinCastleDistance:rules.MinObjectDistance;
            if(Distance(o.X,o.Y,x,y)<need)return WorldPlacementCheck.Occupied;
        }
        return WorldPlacementCheck.Free;
    }
    // local-world-terrain-npc-v1: placement of a server-spawned object (barbarian, fort, resource field) on the home map:
    // margin, then blocked terrain with the object's clearance, then the distances of Check without a castle id.
    // homeMap=false (object around a castle in a KvK realm, other client map) skips the terrain mask.
    public static WorldPlacementCheck CheckObject(NpgsqlConnection db,NpgsqlTransaction? tx,WorldPlacementRules rules,double x,double y,WorldTerrainObject kind,bool homeMap=true)
    {
        if(!rules.InsideMargin(x,y))return WorldPlacementCheck.OutsideMap;
        if(homeMap && !rules.ObjectTerrainClear(x,y,kind))return WorldPlacementCheck.Terrain;
        return Check(db,tx,rules,x,y);
    }
    // False for a castle in a KvK realm (Lost Kingdom map, not described by the home-map terrain mask).
    public static bool OnHomeMap(NpgsqlConnection db,NpgsqlTransaction? tx,WorldObject castle)
        =>!(WorldRealms.Enabled && castle.OwnerCharacterId is long owner && WorldRealms.KvkRealm(db,tx,owner) is not null);
    public static (double X,double Y)? FindFree(NpgsqlConnection db,NpgsqlTransaction? tx,WorldPlacementRules rules,long? ignoreCharId=null)
    {
        foreach(var (x,y) in Candidates(rules))
            if(Check(db,tx,rules,x,y,ignoreCharId)==WorldPlacementCheck.Free)return(x,y);
        return null;
    }
    // Free spot closest to (x,y): candidates on a grid of NearestSearchStep around the point, nearest first (ties: north,
    // then east), within NearestSearchRadius. Cheap margin/terrain filters first, then the registry check.
    public static (double X,double Y)? FindNearestFree(NpgsqlConnection db,NpgsqlTransaction? tx,WorldPlacementRules rules,double x,double y,long? ignoreCharId=null)
    {
        foreach(var (cx,cy) in NearestCandidates(rules,x,y))
            if(Check(db,tx,rules,cx,cy,ignoreCharId)==WorldPlacementCheck.Free)return(cx,cy);
        return null;
    }
    public static IEnumerable<(double X,double Y)> NearestCandidates(WorldPlacementRules rules,double x,double y)
    {
        var step=rules.NearestSearchStep;var n=(int)Math.Floor(rules.NearestSearchRadius/step);
        var list=new List<(double D,int I,int J)>();
        for(var j=-n;j<=n;j++)
            for(var i=-n;i<=n;i++)
            {
                var d=Math.Sqrt((double)i*i+(double)j*j)*step;
                if(d<=rules.NearestSearchRadius)list.Add((d,i,j));
            }
        foreach(var (_,i,j) in list.OrderBy(c=>c.D).ThenByDescending(c=>c.J).ThenByDescending(c=>c.I))
        {
            var cx=x+i*step;var cy=y+j*step;
            if(rules.InsideMargin(cx,cy) && rules.TerrainClear(cx,cy))yield return(cx,cy);
        }
    }
    // local-world-terrain-v2 repair: every home-map castle on blocked terrain moves to the nearest free spot
    // (server start and fixture). KvK castles (other map) are left alone. Audit rows in local_world_terrain_repairs.
    public static IReadOnlyList<(long CharId,double FromX,double FromY,double ToX,double ToY)> RepairBlockedCastles(NpgsqlConnection db,NpgsqlTransaction tx,WorldPlacementRules rules)
    {
        var moved=new List<(long,double,double,double,double)>();
        if(rules.Terrain is null)return moved;
        Lock(db,tx);
        var realms=WorldObjectRegistry.Scalar(db,tx,"SELECT to_regclass('local_realm_state') IS NOT NULL") is true;
        foreach(var castle in WorldObjectRegistry.All(db,tx,WorldObjectKind.Castle))
        {
            if(rules.TerrainClear(castle.X,castle.Y) || castle.OwnerCharacterId is not { } owner)continue;
            if(realms && WorldObjectRegistry.Scalar(db,tx,"SELECT kvk_realm FROM local_realm_state WHERE character_id=$1",owner) is int)continue;
            if((FindNearestFree(db,tx,rules,castle.X,castle.Y,castle.CharId)??FindFree(db,tx,rules,castle.CharId)) is not { } to)continue;
            var after=WorldObjectRegistry.Move(db,tx,castle.CharId,to.X,to.Y,castle.Revision);
            WorldObjectRegistry.Exec(db,tx,"""
                CREATE TABLE IF NOT EXISTS local_world_terrain_repairs(
                 id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
                 character_id bigint NOT NULL,
                 char_id bigint NOT NULL,
                 from_x double precision NOT NULL, from_y double precision NOT NULL,
                 to_x double precision NOT NULL, to_y double precision NOT NULL,
                 castle_revision bigint NOT NULL,
                 rule_revision text NOT NULL,
                 created_ms bigint NOT NULL)
                """);
            WorldObjectRegistry.Exec(db,tx,"INSERT INTO local_world_terrain_repairs(character_id,char_id,from_x,from_y,to_x,to_y,castle_revision,rule_revision,created_ms) VALUES($1,$2,$3,$4,$5,$6,$7,$8,$9)",
                owner,castle.CharId,castle.X,castle.Y,to.X,to.Y,after.Revision,WorldTerrainMask.Revision,WorldObjectRegistry.NowMs());
            moved.Add((castle.CharId,castle.X,castle.Y,to.X,to.Y));
        }
        return moved;
    }
    public static (double X,double Y)? FindRandomFree(NpgsqlConnection db,NpgsqlTransaction? tx,WorldPlacementRules rules,Random random,int attempts,long? ignoreCharId=null)
    {
        // local-world-terrain-v1: with land points only spots between two near land points (or right beside one) are tried,
        // so a random city never lands on mountains/water the server cannot see. Without points: uniform over the map.
        if(rules.LandPoints is { Count:>0 } land)
        {
            for(var i=0;i<attempts;i++)
            {
                var a=land[random.Next(land.Count)];
                var b=land[random.Next(land.Count)];
                (double X,double Y) spot;
                var near=land.Where(p=>p!=a && Distance(p.X,p.Y,a.X,a.Y)<=60).ToArray();
                if(near.Length>0){b=near[random.Next(near.Length)];spot=((a.X+b.X)/2,(a.Y+b.Y)/2);}
                else{var angle=random.NextDouble()*Math.PI*2;spot=(a.X+Math.Cos(angle)*10,a.Y+Math.Sin(angle)*10);}
                spot=(Math.Round(spot.X),Math.Round(spot.Y));
                if(Check(db,tx,rules,spot.X,spot.Y,ignoreCharId)==WorldPlacementCheck.Free)return spot;
            }
            return null;
        }
        var span=WorldGrid.Extent-2*rules.Margin;
        for(var i=0;i<attempts;i++)
        {
            var x=Math.Round(rules.Margin+random.NextDouble()*span);var y=Math.Round(rules.Margin+random.NextDouble()*span);
            if(Check(db,tx,rules,x,y,ignoreCharId)==WorldPlacementCheck.Free)return(x,y);
        }
        return null;
    }
    // Ring k holds the grid points with Chebyshev distance k from the center,
    // walked clockwise from north-west; ring 0 is the center itself.
    public static IEnumerable<(double X,double Y)> Candidates(WorldPlacementRules rules)
    {
        for(var k=0;k<=rules.MaxRings;k++)
        {
            IEnumerable<(int I,int J)> ring=k==0?new[]{(0,0)}:Ring(k);
            foreach(var (i,j) in ring)
            {
                var x=rules.CenterX+i*rules.RingStep;var y=rules.CenterY+j*rules.RingStep;
                if(rules.InsideMargin(x,y))yield return(x,y);
            }
        }
    }
    private static IEnumerable<(int I,int J)> Ring(int k)
    {
        for(var i=-k;i<k;i++)yield return(i,k);
        for(var j=k;j>-k;j--)yield return(k,j);
        for(var i=k;i>-k;i--)yield return(i,-k);
        for(var j=-k;j<k;j++)yield return(-k,j);
    }
    public static double Distance(double ax,double ay,double bx,double by)=>Math.Sqrt((ax-bx)*(ax-bx)+(ay-by)*(ay-by));
}
