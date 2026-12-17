using Npgsql;
using Rok.Persistence;

// Own rule local-realms-v1 (docs/local-rules/endgame.md): moving a city between map instances.
// Used by kingdom migration (home kingdom changes) and the KvK (Lost Kingdom presence).
public static class LocalEndgameRealms
{
    public const string Revision="local-realms-v1";
    public static void Install(string connection,LocalEndgameSettings settings)
    {
        using var db=new NpgsqlConnection(connection);db.Open();using var tx=db.BeginTransaction();
        WorldObjectRegistry.InitializeSchema(db,tx);
        WorldRealms.InitializeSchema(db,tx,settings.Servers.Select(s=>(s.Id,s.Name)));
        tx.Commit();
        WorldRealms.Enable();
        NativeRoleServer.Realms=new(settings.Servers.Skip(1).Where(s=>!s.LostKingdom).Select(s=>new NativeRealmServer(s.Id,s.Name,s.MapType)).ToArray(),
            settings.Migration.Enabled?settings.Servers.Where(s=>s.MigrationTarget).Select(s=>s.Id).ToArray():[]);
    }

    // True when the character has active marches/reinforcements/rallies outside the city.
    public static bool TroopsOutside(NpgsqlConnection db,NpgsqlTransaction? tx,long character)
    {
        if(WorldObjectRegistry.Scalar(db,tx,"SELECT to_regclass('local_marches') IS NOT NULL") is not true)return false;
        return WorldObjectRegistry.Scalar(db,tx,"SELECT EXISTS(SELECT 1 FROM local_marches WHERE character_id=$1 AND state<>'done')",character) is true;
    }

    // Places the castle at a free position of the target realm; the caller has already
    // changed the character's kingdom or presence inside the same transaction.
    public static WorldObject MoveCastle(NpgsqlConnection db,NpgsqlTransaction tx,long character,int realm,WorldPlacementRules rules,Random? random=null)
    {
        // local-migration-v1: a random free spot of the target realm (same search as the random teleport, item 45).
        if(random is not null && WorldObjectRegistry.Get(db,tx,WorldCharIds.Castle(character)) is { } current)
        {
            WorldCastlePlacement.Lock(db,tx);
            if(WorldRealms.Of(db,tx,character)!=realm)throw new InvalidOperationException("Realm of the character must be switched first");
            var randomSpot=WorldCastlePlacement.FindRandomFree(db,tx,rules,random,256,current.CharId)??WorldCastlePlacement.FindFree(db,tx,rules,current.CharId)
                ??throw new InvalidOperationException("No free castle position in the target realm");
            return WorldObjectRegistry.MoveToRealm(db,tx,current.CharId,realm,randomSpot.X,randomSpot.Y);
        }
        WorldCastlePlacement.Lock(db,tx);
        var id=WorldCharIds.Castle(character);
        if(WorldRealms.Of(db,tx,character)!=realm)throw new InvalidOperationException("Realm of the character must be switched first");
        var castle=WorldObjectRegistry.Get(db,tx,id);
        if(castle is null)
            return WorldCastlePlacement.EnsureCastle(db,tx,character,rules);
        // Keep the coordinates if they are free in the new realm, else the first free ring spot.
        var spot=WorldCastlePlacement.Check(db,tx,rules,castle.X,castle.Y,id)==WorldPlacementCheck.Free?(castle.X,castle.Y):
            WorldCastlePlacement.FindFree(db,tx,rules,id)??throw new InvalidOperationException("No free castle position in the target realm");
        return WorldObjectRegistry.MoveToRealm(db,tx,id,realm,spot.Item1,spot.Item2);
    }

    // Scouts are map objects only while they are out (local-scout-v1); an idle scout stays in the city.
    public static bool ScoutsOutside(NpgsqlConnection db,NpgsqlTransaction? tx,long character)=>
        WorldObjectRegistry.Scalar(db,tx,"SELECT EXISTS(SELECT 1 FROM world_objects WHERE kind='scout' AND owner_character_id=$1)",character) is true;
}
