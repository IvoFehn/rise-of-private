using Microsoft.Data.Sqlite;

public sealed partial class LocalStore
{
    public const string NativeFarmId = "local-farm-1";
    private const long FarmHourMs = 3_600_000;
    private const long FarmHourlyFood = 400;
    private const long FarmCapacity = 4000;
    private const long FarmMinimumHarvest = 66;

    public NativeFarm? Farm(string accountId)
    {
        using var db = Open();
        using var transaction = db.BeginTransaction();
        using var command = db.CreateCommand();
        command.Transaction = transaction;
        command.Parameters.AddWithValue("$id", accountId);
        var farm = ReadFarm(command, _clock.GetUtcNow().ToUnixTimeMilliseconds());
        transaction.Commit();
        return farm;
    }

    public NativeFarmResult CreateFarm(string accountId, int x, int y, bool instant)
    {
        // Original CityBuildObject.GetGrids treats Pos as the minimum grid
        // corner, covering Pos through Pos+Size-1 (not a centered footprint).
        // Early citysize_CitySize is41: every occupied grid must be [-20,20].
        // A 5x5 farm therefore has minimum-corner coordinates [-20,16].
        var hall = NativeCityGeometry.TownCenterPosition();
        if (x < -20 || x > 16 || y < -20 || y > 16 ||
            x < hall.X + 9 && x + 5 > hall.X && y < hall.Y + 9 && y + 5 > hall.Y)
            return new(false, "invalid_farm_position", null);
        using var db = Open();
        using var transaction = db.BeginTransaction();
        using var command = db.CreateCommand();
        command.Transaction = transaction;
        command.Parameters.AddWithValue("$id", accountId);
        var now = _clock.GetUtcNow().ToUnixTimeMilliseconds();
        var existing = ReadFarm(command, now);
        if (existing is not null) return new(false, "farm_already_exists", existing);
        command.Parameters.AddWithValue("$x", x);
        command.Parameters.AddWithValue("$y", y);
        // Shipped Barracks7x7 and Farm5x5 footprints cannot overlap.
        // CityWall is a perimeter with zero catalogue footprint and is excluded.
        command.CommandText = "SELECT COUNT(*) FROM native_starter_buildings WHERE account_id=$id AND type=9 AND pos_x<$x+5 AND pos_x+7>$x AND pos_y<$y+5 AND pos_y+7>$y;";
        if (Convert.ToInt32(command.ExecuteScalar()) != 0)
            return new(false, "occupied_farm_position", null);
        command.CommandText = "UPDATE native_resources SET wood = wood - 100 WHERE account_id = $id AND wood >= 100;";
        if (command.ExecuteNonQuery() != 1) return new(false, "not_enough_resources", null);
        var end = now + (instant ? 0 : 2000);
        command.CommandText = """
            INSERT INTO native_farms(account_id,pos_x,pos_y,build_end_ms,production_numerator,updated_ms)
            VALUES ($id,$x,$y,$end,0,$now);
            """;
        command.Parameters.AddWithValue("$end", end);
        command.Parameters.AddWithValue("$now", now);
        command.ExecuteNonQuery();
        RecordAction(command, "native_farm_build", $"{NativeFarmId}:1,wood:-100,x:{x},y:{y}");
        transaction.Commit();
        return new(true, "farm_created", new(NativeFarmId, x, y, end, 0, now, now >= end));
    }

    public NativeFarmResult ReapFarm(string accountId)
    {
        using var db = Open();
        using var transaction = db.BeginTransaction();
        using var command = db.CreateCommand();
        command.Transaction = transaction;
        command.Parameters.AddWithValue("$id", accountId);
        var farm = ReadFarm(command, _clock.GetUtcNow().ToUnixTimeMilliseconds());
        if (farm is null) return new(false, "farm_not_found", null);
        if (!farm.Completed || farm.Food < FarmMinimumHarvest)
        {
            transaction.Commit();
            return new(false, "farm_not_ready", farm);
        }
        command.CommandText = "UPDATE accounts SET food = food + $food WHERE id = $id;";
        command.Parameters.AddWithValue("$food", farm.Food);
        command.ExecuteNonQuery();
        var remainder = farm.Numerator % FarmHourMs;
        command.CommandText = "UPDATE native_farms SET production_numerator = $left WHERE account_id = $id;";
        command.Parameters.AddWithValue("$left", remainder);
        command.ExecuteNonQuery();
        RecordAction(command, "native_farm_reap", $"{farm.Id}:food:+{farm.Food}");
        transaction.Commit();
        return new(true, "farm_reaped", farm with { Numerator = remainder });
    }

    public NativeFarm? CompleteFarm(string accountId)
    {
        using var db = Open();
        using var transaction = db.BeginTransaction();
        using var command = db.CreateCommand();
        command.Transaction = transaction;
        command.Parameters.AddWithValue("$id", accountId);
        var now = _clock.GetUtcNow().ToUnixTimeMilliseconds();
        var farm = ReadFarm(command, now);
        if (farm is not null && !farm.Completed)
        {
            // The only supported construction is the native2s starter farm;
            // completing this short progress consumes no additional resources.
            command.CommandText = "UPDATE native_farms SET build_end_ms=$end,updated_ms=$end WHERE account_id=$id;";
            command.Parameters.AddWithValue("$end", now);
            command.ExecuteNonQuery();
            RecordAction(command, "native_farm_complete", farm.Id);
            farm = farm with { BuildEndMs = now, UpdatedMs = now, Completed = true };
        }
        transaction.Commit();
        return farm;
    }

    private static NativeFarm? ReadFarm(SqliteCommand command, long now)
    {
        command.CommandText = "SELECT pos_x,pos_y,build_end_ms,production_numerator,updated_ms FROM native_farms WHERE account_id = $id;";
        int x, y;
        long end, numerator, updated;
        using (var reader = command.ExecuteReader())
        {
            if (!reader.Read()) return null;
            x = reader.GetInt32(0); y = reader.GetInt32(1);
            end = reader.GetInt64(2); numerator = reader.GetInt64(3); updated = reader.GetInt64(4);
        }
        // Preserve fractional output between frequent peeks and process restarts.
        // A clock rollback cannot produce food or move the persisted clock back.
        var next = Math.Max(updated, now);
        var elapsed = Math.Max(0, next - Math.Max(updated, end));
        numerator = Math.Min(FarmCapacity * FarmHourMs,
            numerator + Math.Min(elapsed, FarmCapacity * FarmHourMs / FarmHourlyFood) * FarmHourlyFood);
        command.CommandText = "UPDATE native_farms SET production_numerator = $numerator, updated_ms = $updated WHERE account_id = $id;";
        command.Parameters.AddWithValue("$numerator", numerator);
        command.Parameters.AddWithValue("$updated", next);
        command.ExecuteNonQuery();
        command.Parameters.RemoveAt("$numerator");
        command.Parameters.RemoveAt("$updated");
        return new(NativeFarmId, x, y, end, numerator, next, next >= end);
    }
}

public sealed record NativeFarm(string Id, int X, int Y, long BuildEndMs,
    long Numerator, long UpdatedMs, bool Completed)
{
    public long Food => Numerator / 3_600_000;
}
public sealed record NativeFarmResult(bool Success, string Code, NativeFarm? Farm);
