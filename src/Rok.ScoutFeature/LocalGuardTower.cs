using System.Globalization;
using Npgsql;
using Rok.PowerV131;

// Own rule local-guard-tower-v1 (docs/local-rules/building-items.md, "Wachturm"): every playable
// character owns the Watchtower (building_Building type 8, GuardTower) from the start, like the City Wall.
// Original client 1.1.12.20 (static Lua): the Watchtower has no build path - CityBuildHandler proto 147
// (new-building list) skips CityWall, GuardTower and TownCenter; CityBuildObject protos 4/11/14 and CityObj
// proto 83 place GuardTower exactly like CityWall (fixed wall geometry, logic position 0/0, no footprint);
// CityManager.ActBuildingFunction opens CityUIGuardTower for "lv > 0" and starts the trigger tutorial
// first_select_watchtower. Row 801 (Level 1) has footprint 0, 2 s, no prerequisite. The server therefore
// provisions a missing Watchtower at level 1 (fixed id local-guard-tower, 0/0) at login, in one transaction
// with the observed-power peak. Switch: buildings.provisionGuardTower in ROK_LOCAL_GAME_RULES.
public sealed class LocalGuardTower(NativePowerStore power,string connection) : IDisposable
{
    public const string Revision="local-guard-tower-v1";
    public const int Type=8;
    public const string Id="local-guard-tower";
    public static LocalGuardTower? Current { get; set; }
    private readonly NpgsqlDataSource _data=NpgsqlDataSource.Create(connection);

    // Idempotent: true only when this call created the Watchtower. Characters without a City Hall row
    // (role awaiting its civilization) or with any type-8 building are left unchanged.
    public bool Ensure(long account,long character)
    {
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();
        var created=Insert(db,tx,account,character);
        if(created && HasPeak(db,tx,character))power.ObserveLocalTroops(db,tx,account,character); // peak covers the tower power (row 801)
        tx.Commit();
        return created;
    }

    // Inserts the level-1 Watchtower inside the caller's transaction (locks the owned character row first).
    internal static bool Insert(NpgsqlConnection db,NpgsqlTransaction tx,long account,long character)
    {
        using(var own=new NpgsqlCommand("SELECT id FROM characters WHERE id=$1 AND account_id=$2 FOR UPDATE",db,tx))
        {
            own.Parameters.AddWithValue(character);own.Parameters.AddWithValue(account);
            if(own.ExecuteScalar() is not long)throw new UnauthorizedAccessException("Foreign Watchtower character");
        }
        using(var state=new NpgsqlCommand("""
            SELECT EXISTS(SELECT 1 FROM buildings WHERE character_id=$1 AND kind='city_hall'),
                   EXISTS(SELECT 1 FROM buildings WHERE character_id=$1 AND (kind=$2 OR id=$3))
            """,db,tx))
        {
            state.Parameters.AddWithValue(character);state.Parameters.AddWithValue(Type.ToString(CultureInfo.InvariantCulture));state.Parameters.AddWithValue(Id);
            using var r=state.ExecuteReader();r.Read();
            if(!r.GetBoolean(0) || r.GetBoolean(1))return false;
        }
        using var insert=new NpgsqlCommand("INSERT INTO buildings(character_id,id,kind,level,x,y,state,build_end_ms,native_schema) VALUES($1,$2,$3,1,0,0,1,NULL,0)",db,tx);
        insert.Parameters.AddWithValue(character);insert.Parameters.AddWithValue(Id);insert.Parameters.AddWithValue(Type.ToString(CultureInfo.InvariantCulture));
        if(insert.ExecuteNonQuery()!=1)throw new InvalidDataException("Watchtower insert failed");
        return true;
    }

    // A character without a power baseline gets it later (EnsureBaseline/ObserveNewCharacter), which then includes the tower.
    private static bool HasPeak(NpgsqlConnection db,NpgsqlTransaction tx,long character)
    {
        using var q=new NpgsqlCommand("SELECT EXISTS(SELECT 1 FROM native_power_v105_state WHERE character_id=$1)",db,tx);
        q.Parameters.AddWithValue(character);
        return q.ExecuteScalar() is true;
    }

    public void Dispose()=>_data.Dispose();
}
