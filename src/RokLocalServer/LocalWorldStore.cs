using Microsoft.Data.Sqlite;

public sealed partial class LocalStore
{
    // Small local prototype rule. Native schema0 Unit1 carries7 per soldier.
    // Food50, speed5, gather10/second are server rules, not official economy.
    public const int NativeWorldReward = 50;
    public NativeWorldMarchResult DispatchWorldMarch(string accountId, int count, float x, float y)
    {
        if (count < 8 || !float.IsFinite(x) || !float.IsFinite(y))
            return new(false, "invalid_march", null);
        using var db = Open();
        using var tx = db.BeginTransaction();
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.Parameters.AddWithValue("$id", accountId);
        var now = _clock.GetUtcNow().ToUnixTimeMilliseconds();
        var prior = ReadWorldMarch(cmd, now);
        if (prior is { Completed: false }) return new(false, "march_already_active", prior);
        cmd.CommandText = "UPDATE native_armies SET unit_count=unit_count-$count WHERE account_id=$id AND unit_count >= $count;";
        cmd.Parameters.AddWithValue("$count", count);
        if (cmd.ExecuteNonQuery() != 1) return new(false, "not_enough_units", null);
        var march = new NativeWorldMarch(prior is null ? 10000 : prior.Id + 1, count,
            x, y, x + 20, y, now, now + 4000, now + 9000, now + 13000, false, 1);
        cmd.CommandText = """
            INSERT INTO native_world_marches(account_id,march_id,unit_count,start_x,start_y,dst_x,dst_y,
                started_ms,arrived_ms,collected_ms,returned_ms,completed)
            VALUES($id,$march,$count,$x,$y,$dx,$y,$start,$arrive,$collect,$return,0)
            ON CONFLICT(account_id) DO UPDATE SET march_id=excluded.march_id,unit_count=excluded.unit_count,
                start_x=excluded.start_x,start_y=excluded.start_y,dst_x=excluded.dst_x,dst_y=excluded.dst_y,
                started_ms=excluded.started_ms,arrived_ms=excluded.arrived_ms,
                collected_ms=excluded.collected_ms,returned_ms=excluded.returned_ms,completed=0;
            """;
        cmd.Parameters.AddWithValue("$march", march.Id);
        cmd.Parameters.AddWithValue("$x", x); cmd.Parameters.AddWithValue("$y", y);
        cmd.Parameters.AddWithValue("$dx", x + 20);
        cmd.Parameters.AddWithValue("$start", march.StartedMs);
        cmd.Parameters.AddWithValue("$arrive", march.ArrivedMs);
        cmd.Parameters.AddWithValue("$collect", march.CollectedMs);
        cmd.Parameters.AddWithValue("$return", march.ReturnedMs);
        cmd.ExecuteNonQuery();
        RecordAction(cmd, "native_world_dispatch", $"march:{march.Id},unit1:-{count},target:2");
        tx.Commit();
        return new(true, "march_started", march);
    }

    public NativeWorldMarch? WorldMarch(string accountId)
    {
        using var db = Open();
        using var tx = db.BeginTransaction();
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.Parameters.AddWithValue("$id", accountId);
        var march = ReadWorldMarch(cmd, _clock.GetUtcNow().ToUnixTimeMilliseconds());
        tx.Commit();
        return march;
    }

    private static NativeWorldMarch? ReadWorldMarch(SqliteCommand cmd, long now)
    {
        cmd.CommandText = "SELECT march_id,unit_count,start_x,start_y,dst_x,dst_y,started_ms,arrived_ms,collected_ms,returned_ms,completed FROM native_world_marches WHERE account_id=$id;";
        NativeWorldMarch march;
        using (var r = cmd.ExecuteReader())
        {
            if (!r.Read()) return null;
            march = new(r.GetInt64(0), r.GetInt32(1), r.GetFloat(2), r.GetFloat(3),
                r.GetFloat(4), r.GetFloat(5), r.GetInt64(6), r.GetInt64(7), r.GetInt64(8),
                r.GetInt64(9), r.GetInt32(10) == 1, 1);
        }
        if (!march.Completed && now >= march.ReturnedMs)
        {
            cmd.CommandText = "UPDATE native_world_marches SET completed=1 WHERE account_id=$id AND completed=0;";
            if (cmd.ExecuteNonQuery() == 1)
            {
                cmd.CommandText = "UPDATE native_armies SET unit_count=unit_count+$count WHERE account_id=$id;";
                cmd.Parameters.AddWithValue("$count", march.Count);
                cmd.ExecuteNonQuery(); cmd.Parameters.RemoveAt("$count");
                cmd.CommandText = "UPDATE accounts SET food=food+50,gathered=gathered+1 WHERE id=$id;";
                cmd.ExecuteNonQuery();
                RecordAction(cmd, "native_world_gather", $"march:{march.Id},food:+50,unit1:+{march.Count}");
            }
            march = march with { Completed = true };
        }
        return march with { Phase = march.Completed ? 4 : now >= march.CollectedMs ? 3 : now >= march.ArrivedMs ? 2 : 1 };
    }
}

public sealed record NativeWorldMarch(long Id, int Count, float StartX, float StartY,
    float DstX, float DstY, long StartedMs, long ArrivedMs, long CollectedMs, long ReturnedMs,
    bool Completed, int Phase, float OutboundSpeed=5f, float ReturnSpeed=5f, string? RuleRevision=null);
public sealed record NativeWorldMarchResult(bool Success, string Reason, NativeWorldMarch? March);
