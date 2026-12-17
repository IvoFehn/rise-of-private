using Npgsql;
using Rok.NativeFogV981;
using System.Security.Cryptography;
using System.Text.Json;

// Persistence mechanics, not Scout costs, movement rules or initial fog policy.
// Unknown player/world state is never fabricated by a read.
public sealed class NativeFogStore : IDisposable
{
    public sealed record Snapshot(long PlayerId, int WorldId, int Side, string Geometry,
        long Revision, long Cursor, NativeFogRaster Raster);
    public sealed record Cell(int X, int Y);
    public sealed record Change(long Cursor, long Revision, Cell[] Cells, bool Replayed);
    private readonly NpgsqlDataSource _data;

    public NativeFogStore(string connection, string expectedDatabase)
    {
        var c = new NpgsqlConnectionStringBuilder(connection);
        if (c.Host != "127.0.0.1" || c.Port != 15432 || string.IsNullOrEmpty(c.Password) ||
            c.Database != expectedDatabase || !System.Text.RegularExpressions.Regex.IsMatch(
                expectedDatabase, "^rok_dgwt_[a-f0-9]{32}$"))
            throw new InvalidDataException("Exact owned loopback fog database required.");
        _data = NpgsqlDataSource.Create(c.ConnectionString);
        using var conn = _data.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS native_fog_state (
                player_id bigint NOT NULL REFERENCES characters(id),
                world_id integer NOT NULL REFERENCES kingdoms(id),
                side integer NOT NULL CHECK (side BETWEEN 1 AND 8192),
                geometry text NOT NULL CHECK (length(geometry) BETWEEN 1 AND 128),
                revision bigint NOT NULL CHECK (revision >= 0),
                event_cursor bigint NOT NULL CHECK (event_cursor >= 0),
                raster bytea NOT NULL,
                provenance text NOT NULL,
                PRIMARY KEY(player_id, world_id),
                CHECK (octet_length(raster) = (side * side + 7) / 8)
            );
            CREATE TABLE IF NOT EXISTS native_fog_outbox (
                id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
                player_id bigint NOT NULL,
                world_id integer NOT NULL,
                revision bigint NOT NULL CHECK (revision > 0),
                cells jsonb NOT NULL,
                FOREIGN KEY(player_id,world_id) REFERENCES native_fog_state(player_id,world_id),
                UNIQUE(player_id,world_id,revision)
            );
            CREATE INDEX IF NOT EXISTS native_fog_outbox_player_cursor ON
                native_fog_outbox(player_id,world_id,id);
            CREATE TABLE IF NOT EXISTS native_fog_commands (
                player_id bigint NOT NULL,
                world_id integer NOT NULL,
                command_id text NOT NULL CHECK (length(command_id) BETWEEN 1 AND 128),
                input_hash text NOT NULL,
                event_id bigint REFERENCES native_fog_outbox(id),
                revision bigint NOT NULL,
                PRIMARY KEY(player_id,world_id,command_id),
                FOREIGN KEY(player_id,world_id) REFERENCES native_fog_state(player_id,world_id)
            );
            """;
        cmd.ExecuteNonQuery();
    }

    public void InstallKnownState(long player, int world, NativeFogRaster raster,
        string geometry, string provenance)
    {
        if (string.IsNullOrWhiteSpace(provenance) || string.IsNullOrWhiteSpace(geometry))
            throw new InvalidDataException("Explicit state provenance and geometry required.");
        using var conn = _data.OpenConnection();
        using var tx = conn.BeginTransaction();
        using (var owner = new NpgsqlCommand("SELECT 1 FROM characters WHERE id=@p AND kingdom_id=@w", conn, tx))
        {
            owner.Parameters.AddWithValue("p", player); owner.Parameters.AddWithValue("w", world);
            if (owner.ExecuteScalar() is null) throw new InvalidDataException("Character/world mismatch.");
        }
        using var cmd = new NpgsqlCommand("""
            INSERT INTO native_fog_state(player_id,world_id,side,geometry,revision,event_cursor,raster,provenance)
            VALUES(@p,@w,@s,@g,0,0,@b,@v) ON CONFLICT(player_id,world_id) DO NOTHING
            """, conn, tx);
        cmd.Parameters.AddWithValue("p", player); cmd.Parameters.AddWithValue("w", world);
        cmd.Parameters.AddWithValue("s", raster.Side); cmd.Parameters.AddWithValue("g", geometry);
        cmd.Parameters.AddWithValue("b", raster.Export()); cmd.Parameters.AddWithValue("v", provenance);
        cmd.ExecuteNonQuery();
        // Repeated installation preserves progress. It must not silently adopt
        // another geometry or provenance for an existing state.
        using var verify = new NpgsqlCommand("SELECT side,geometry,provenance FROM native_fog_state WHERE player_id=@p AND world_id=@w", conn, tx);
        verify.Parameters.AddWithValue("p", player); verify.Parameters.AddWithValue("w", world);
        using (var r = verify.ExecuteReader())
            if (!r.Read() || r.GetInt32(0) != raster.Side || r.GetString(1) != geometry || r.GetString(2) != provenance)
                throw new InvalidDataException("Existing fog identity cannot be replaced.");
        tx.Commit();
    }

    public Snapshot? Read(long player, int world)
    {
        using var conn = _data.OpenConnection();
        using var cmd = new NpgsqlCommand("SELECT side,geometry,revision,event_cursor,raster FROM native_fog_state WHERE player_id=@p AND world_id=@w", conn);
        cmd.Parameters.AddWithValue("p", player); cmd.Parameters.AddWithValue("w", world);
        using var r = cmd.ExecuteReader();
        return r.Read() ? new(player, world, r.GetInt32(0), r.GetString(1), r.GetInt64(2),
            r.GetInt64(3), new NativeFogRaster(r.GetInt32(0), r.GetFieldValue<byte[]>(4))) : null;
    }

    public Snapshot? ReadOwned(INativeGameStore? actor, long wirePlayerId, int world)
    {
        // Existing PostgresNativeGameStore/NativeTrainingWire identity contract:
        // the wire identity is 1_000_000 + the durable character key. Never
        // subtract an ID supplied by an unauthenticated request.
        if (actor is not PostgresNativeGameStore || actor.PlayerId != wirePlayerId ||
            actor.PlayerId <= 1_000_000 || !long.TryParse(actor.AppUid, out var account) || account <= 0)
            throw new UnauthorizedAccessException("Bound authenticated PostgreSQL actor required.");
        var character = checked(actor.PlayerId - 1_000_000);
        using var conn = _data.OpenConnection();
        using var owned = new NpgsqlCommand("SELECT 1 FROM characters WHERE id=@c AND account_id=@a AND kingdom_id=@w", conn);
        owned.Parameters.AddWithValue("c", character); owned.Parameters.AddWithValue("a", account);
        owned.Parameters.AddWithValue("w", world);
        if (owned.ExecuteScalar() is null) throw new UnauthorizedAccessException("Character/world is not owned by the session account.");
        return Read(character, world);
    }

    public Change Reveal(long player, int world, string commandId, string geometry,
        IReadOnlyCollection<Cell> cells, bool abortBeforeCommit = false)
    {
        if (string.IsNullOrWhiteSpace(commandId) || commandId.Length > 128 || cells.Count == 0 || cells.Count > 65536)
            throw new InvalidDataException("Bounded identified fog change required.");
        var normalized = cells.Distinct().OrderBy(c => c.X).ThenBy(c => c.Y).ToArray();
        var payload = JsonSerializer.SerializeToUtf8Bytes(new { geometry, cells = normalized });
        var inputHash = Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();
        using var conn = _data.OpenConnection();
        using var tx = conn.BeginTransaction();
        Snapshot state;
        using (var query = new NpgsqlCommand("SELECT side,geometry,revision,event_cursor,raster FROM native_fog_state WHERE player_id=@p AND world_id=@w FOR UPDATE", conn, tx))
        {
            query.Parameters.AddWithValue("p", player); query.Parameters.AddWithValue("w", world);
            using var r = query.ExecuteReader();
            if (!r.Read()) throw new InvalidDataException("Unknown player/world fog state.");
            state = new(player, world, r.GetInt32(0), r.GetString(1), r.GetInt64(2), r.GetInt64(3),
                new NativeFogRaster(r.GetInt32(0), r.GetFieldValue<byte[]>(4)));
        }
        if (state.Geometry != geometry) throw new InvalidDataException("Fog geometry revision mismatch.");
        foreach (var cell in normalized)
            if ((uint)cell.X >= state.Side || (uint)cell.Y >= state.Side)
                throw new InvalidDataException("Fog cell outside the admitted raster.");
        using (var old = new NpgsqlCommand("""
            SELECT c.input_hash,coalesce(c.event_id,0),c.revision,coalesce(o.cells,'[]'::jsonb)::text
            FROM native_fog_commands c LEFT JOIN native_fog_outbox o ON o.id=c.event_id
            WHERE c.player_id=@p AND c.world_id=@w AND c.command_id=@k
            """, conn, tx))
        {
            old.Parameters.AddWithValue("p", player); old.Parameters.AddWithValue("w", world);
            old.Parameters.AddWithValue("k", commandId);
            using var r = old.ExecuteReader();
            if (r.Read())
            {
                if (r.GetString(0) != inputHash) throw new InvalidDataException("Command identity reused for different fog input.");
                return new(r.GetInt64(1), r.GetInt64(2), JsonSerializer.Deserialize<Cell[]>(r.GetString(3))!, true);
            }
        }
        var newlyOpen = normalized.Where(c => !state.Raster.IsOpen(c.X, c.Y)).ToArray();
        var raster = state.Raster;
        foreach (var cell in newlyOpen) raster = raster.WithCell(cell.X, cell.Y, true);
        var revision = state.Revision;
        long eventId = 0;
        if (newlyOpen.Length != 0)
        {
            revision = checked(revision + 1);
            using var add = new NpgsqlCommand("""
                INSERT INTO native_fog_outbox(player_id,world_id,revision,cells)
                VALUES(@p,@w,@r,@c::jsonb) RETURNING id
                """, conn, tx);
            add.Parameters.AddWithValue("p", player); add.Parameters.AddWithValue("w", world);
            add.Parameters.AddWithValue("r", revision); add.Parameters.AddWithValue("c", JsonSerializer.Serialize(newlyOpen));
            eventId = (long)add.ExecuteScalar()!;
            using var update = new NpgsqlCommand("""
                UPDATE native_fog_state SET raster=@b,revision=@r,event_cursor=@e
                WHERE player_id=@p AND world_id=@w
                """, conn, tx);
            update.Parameters.AddWithValue("p", player); update.Parameters.AddWithValue("w", world);
            update.Parameters.AddWithValue("r", revision); update.Parameters.AddWithValue("e", eventId);
            update.Parameters.AddWithValue("b", raster.Export()); update.ExecuteNonQuery();
        }
        using (var command = new NpgsqlCommand("""
            INSERT INTO native_fog_commands(player_id,world_id,command_id,input_hash,event_id,revision)
            VALUES(@p,@w,@k,@h,@e,@r)
            """, conn, tx))
        {
            command.Parameters.AddWithValue("p", player); command.Parameters.AddWithValue("w", world);
            command.Parameters.AddWithValue("k", commandId); command.Parameters.AddWithValue("h", inputHash);
            command.Parameters.AddWithValue("e", eventId == 0 ? DBNull.Value : (object)eventId);
            command.Parameters.AddWithValue("r", revision); command.ExecuteNonQuery();
        }
        if (abortBeforeCommit) throw new InvalidOperationException("Requested transaction failure before commit.");
        tx.Commit();
        return new(eventId, revision, newlyOpen, false);
    }

    public Change[] Changes(long player, int world, long after)
    {
        using var conn = _data.OpenConnection();
        using var cmd = new NpgsqlCommand("SELECT id,revision,cells::text FROM native_fog_outbox WHERE player_id=@p AND world_id=@w AND id>@a ORDER BY id LIMIT 256", conn);
        cmd.Parameters.AddWithValue("p", player); cmd.Parameters.AddWithValue("w", world);
        cmd.Parameters.AddWithValue("a", after);
        using var r = cmd.ExecuteReader(); var result = new List<Change>();
        while (r.Read()) result.Add(new(r.GetInt64(0), r.GetInt64(1), JsonSerializer.Deserialize<Cell[]>(r.GetString(2))!, false));
        return result.ToArray();
    }

    public void Dispose() => _data.Dispose();
}
