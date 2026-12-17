using System.Text.Json;
using Npgsql;

namespace Rok.Persistence;

// Display state of a castle as stored in its world_objects payload. Changes are
// written through the registry so every viewer receives a CastleUpdate.
public sealed record WorldCastleSnapshot(string Name,int HallLevel,int WallLevel,long Power,int Civilization,long ShieldEndSeconds)
{
    public string Json()=>JsonSerializer.Serialize(this);
    public static WorldCastleSnapshot? FromJson(string json)
    {
        using var doc=JsonDocument.Parse(json);
        return doc.RootElement.TryGetProperty("Name",out _)?JsonSerializer.Deserialize<WorldCastleSnapshot>(json):null;
    }
    // Reads the durable city facts; power and shield come from their owners.
    public static WorldCastleSnapshot? Read(NpgsqlConnection db,NpgsqlTransaction? tx,long characterId,long power,long shieldEndSeconds)
    {
        string name;int civilization;
        using(var c=WorldObjectRegistry.Cmd(db,tx,"SELECT name,civilization FROM characters WHERE id=$1",characterId))
        using(var r=c.ExecuteReader())
        {
            if(!r.Read())return null;
            name=r.GetString(0);civilization=r.GetInt32(1);
        }
        if(civilization<=0)return null; // Pending native registration: no city yet.
        if(WorldObjectRegistry.Scalar(db,tx,"SELECT level FROM buildings WHERE character_id=$1 AND id='1' AND kind='city_hall'",characterId) is not int hall)return null;
        var wall=WorldObjectRegistry.Scalar(db,tx,"SELECT max(level) FROM buildings WHERE character_id=$1 AND kind='6'",characterId) as int? ?? 1;
        return new(name,hall,Math.Max(1,wall),Math.Max(0,power),civilization,Math.Max(0,shieldEndSeconds));
    }
    // Characters that own a city (city hall row) and finished civilization choice.
    public static long[] PlayableCharacters(NpgsqlConnection db,NpgsqlTransaction? tx)
    {
        using var c=WorldObjectRegistry.Cmd(db,tx,"SELECT c.id FROM characters c WHERE c.civilization>0 AND EXISTS(SELECT 1 FROM buildings b WHERE b.character_id=c.id AND b.id='1' AND b.kind='city_hall') ORDER BY c.id");
        using var r=c.ExecuteReader();var ids=new List<long>();while(r.Read())ids.Add(r.GetInt64(0));return ids.ToArray();
    }
}
