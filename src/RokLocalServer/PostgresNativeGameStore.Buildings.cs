using System.Globalization;
using System.Text.Json;
using Rok.Persistence;

public sealed partial class PostgresNativeGameStore
{
    public bool DurableBuildingsEnabled=>_buildingTasks is not null;
    private static string StoredBuildingId(string wire)=>wire=="local-town-center"?"1":wire;
    private static string WireBuildingId(string stored)=>stored=="1"?"local-town-center":stored;
    public BuildingStartResult StartBuildingUpgrade(string key,string wire,bool instant,bool discount)
    {
        Own(key);
        if(_buildingTasks is null)throw new InvalidOperationException("Durable building policy not enabled");
        return _buildingTasks.Start(_account,_character,StoredBuildingId(wire),instant,discount);
    }
    // Level remains the last completed level until the captured task commits.
    // The wire representation is a candidate requiring actual client acceptance.
    public Dictionary<string,object?>[] BuildingSnapshot(string key)
    {
        Own(key);using var db=_data.OpenConnection();using var cmd=Cmd(db,null,"""
            SELECT b.id,b.kind,b.level,coalesce(b.x,0),coalesce(b.y,0),
              CASE WHEN b.kind='2' AND c.cost_ms IS NULL AND b.build_end_ms>$2 THEN 3 ELSE coalesce(b.state,1) END,
              coalesce(b.build_end_ms,0),coalesce(c.cost_ms,CASE WHEN b.kind='2' THEN $3 ELSE 0 END)
            FROM buildings b LEFT JOIN LATERAL
              (SELECT cost_ms FROM building_constructions WHERE character_id=b.character_id AND building_id=b.id ORDER BY id DESC LIMIT 1) c ON true
            WHERE b.character_id=$1 ORDER BY b.id
            """,_character,Now,_rules.Farm.BuildMs);
        using var r=cmd.ExecuteReader();var result=new List<Dictionary<string,object?>>();
        while(r.Read())
        {
            var id=r.GetString(0);var kind=r.GetString(1);var type=kind=="city_hall"?1:int.Parse(kind,CultureInfo.InvariantCulture);
            var pos=NativeCityGeometry.TownCenterPosition();
            result.Add(new(){["Id"]=WireBuildingId(id),["Type"]=type,["Level"]=r.GetInt32(2),
                ["Pos"]=new Dictionary<string,object?>{["X"]=id=="1"?pos.X:r.GetInt32(3),["Y"]=id=="1"?pos.Y:r.GetInt32(4)},
                ["State"]=r.GetInt32(5),["EndTime"]=r.GetInt64(6),["CostTime"]=r.GetInt64(7)});
        }
        return result.ToArray();
    }
    public Dictionary<string,object?> BuildingResources(string key)
    {
        Own(key);using var db=_data.OpenConnection();using var cmd=Cmd(db,null,"SELECT kind,amount FROM resources WHERE character_id=$1",_character);
        using var r=cmd.ExecuteReader();var values=new Dictionary<string,long>();while(r.Read())values.Add(r.GetString(0),r.GetInt64(1));
        return new(){["Res"]=new[]{("food",1),("wood",2),("stone",3),("gold",4),("gems",5)}.Select(v=>(object)new Dictionary<string,object?>{["Type"]=v.Item2,["Value"]=values.GetValueOrDefault(v.Item1)}).ToArray()};
    }
    public long BuildingEventWatermark()
    {using var db=_data.OpenConnection();return (long)Scalar(db,null,"SELECT coalesce(max(id),0) FROM native_outbox WHERE character_id=$1 AND kind='building_upgrade'",_character)!;}
    public (long Cursor,Dictionary<string,object?>[] Buildings) BuildingCompletions(long after)
    {
        using var db=_data.OpenConnection();using var cmd=Cmd(db,null,"""
            SELECT o.id,o.payload::text,coalesce(b.x,0),coalesce(b.y,0)
            FROM native_outbox o JOIN buildings b ON b.character_id=o.character_id AND b.id=o.payload->>'buildingId'
            WHERE o.character_id=$1 AND o.kind='building_upgrade' AND o.id>$2 ORDER BY o.id LIMIT 128
            """,_character,after);
        using var r=cmd.ExecuteReader();var results=new List<Dictionary<string,object?>>();var cursor=after;
        while(r.Read())
        {
            cursor=r.GetInt64(0);using var json=JsonDocument.Parse(r.GetString(1));var p=json.RootElement;
            var storedId=p.GetProperty("buildingId").GetString()!;var hall=NativeCityGeometry.TownCenterPosition();
            results.Add(new(){["Id"]=WireBuildingId(p.GetProperty("buildingId").GetString()!),["Type"]=p.GetProperty("type").GetInt32(),
                ["Pos"]=new Dictionary<string,object?>{["X"]=storedId=="1"?hall.X:r.GetInt32(2),["Y"]=storedId=="1"?hall.Y:r.GetInt32(3)},
                ["Level"]=p.GetProperty("level").GetInt32(),["State"]=1,["EndTime"]=0L,["CostTime"]=p.GetProperty("costMs").GetInt64()});
        }
        // Per-connection delivery cursor only. No native application ACK inferred.
        return(cursor,results.ToArray());
    }
}
