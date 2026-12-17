using Npgsql;
using System.Security.Cryptography;
using System.Text;

namespace Rok.Persistence;

// Durable account choice, separate from an already authenticated playing actor.
// This store never transfers ownership, initializes a city or gives rewards.
public sealed class OwnedRoleSelectionStore : IAsyncDisposable
{
    private readonly NpgsqlDataSource _data;
    public OwnedRoleSelectionStore(string connection)
    {
        var config = new NpgsqlConnectionStringBuilder(connection);
        if (config.Host != "127.0.0.1" || string.IsNullOrWhiteSpace(config.Password))
            throw new ArgumentException("Authenticated loopback PostgreSQL required");
        _data = NpgsqlDataSource.Create(config.ToString());
    }
    public ValueTask DisposeAsync() => _data.DisposeAsync();

    public async Task Initialize(CancellationToken ct = default)
    {
        await using var db = await _data.OpenConnectionAsync(ct);
        await using var tx = await db.BeginTransactionAsync(ct);
        await Scalar(db,tx,"SELECT pg_advisory_xact_lock(726510005)",ct);
        using var stream = typeof(OwnedRoleSelectionStore).Assembly
            .GetManifestResourceStream("Rok.Persistence.Migrations.004_owned_role_selection.sql")!;
        using var reader = new StreamReader(stream);
        var sql = await reader.ReadToEndAsync(ct);
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sql))).ToLowerInvariant();
        var installed = await Scalar(db,tx,"SELECT checksum FROM schema_revisions WHERE revision=4",ct);
        if (installed is null)
        {
            await Execute(db,tx,sql,ct);
            await Execute(db,tx,"INSERT INTO schema_revisions(revision,checksum) VALUES(4,$1)",ct,hash);
        }
        else if (installed as string != hash)
            throw new InvalidOperationException("Installed role-selection schema changed; explicit migration required");
        await tx.CommitAsync(ct);
    }

    public async Task<OwnedRoleSelection?> Read(long account, CancellationToken ct = default)
    {
        if (account <= 0) throw new ArgumentOutOfRangeException(nameof(account));
        await using var db = await _data.OpenConnectionAsync(ct);
        return await Read(db,null,account,ct);
    }

    // A configured default seeds an empty account once. Subsequent startup
    // must retain a previously selected owned character.
    public Task<OwnedRoleSelection> EnsureDefault(long account,long character,int kingdom,CancellationToken ct = default)
        => Write(account,character,kingdom,true,null,ct);

    public Task<OwnedRoleSelection> Select(long account,long character,int kingdom,long? expectedRevision = null,CancellationToken ct = default)
        => Write(account,character,kingdom,false,expectedRevision,ct);

    private async Task<OwnedRoleSelection> Write(long account,long character,int kingdom,bool onlyIfEmpty,long? expectedRevision,CancellationToken ct)
    {
        if (account <= 0 || character <= 0 || kingdom <= 0 || expectedRevision < 0)
            throw new ArgumentException("Invalid owned role selection");
        await using var db = await _data.OpenConnectionAsync(ct);
        await using var tx = await db.BeginTransactionAsync(ct);
        // The account lock serializes default initialization and all switches,
        // including requests that arrive before a selection row exists.
        if (await Scalar(db,tx,"SELECT id FROM accounts WHERE id=$1 FOR UPDATE",ct,account) is null ||
            await Scalar(db,tx,"SELECT EXISTS(SELECT 1 FROM characters WHERE id=$1 AND account_id=$2 AND kingdom_id=$3)",ct,character,account,kingdom) is not true)
            throw new UnauthorizedAccessException("Role does not belong to this account and kingdom");
        var current = await Read(db,tx,account,ct);
        if (current is not null && (onlyIfEmpty || current.CharacterId == character))
        {
            await tx.CommitAsync(ct);
            return current;
        }
        if (expectedRevision.HasValue && expectedRevision.Value != (current?.Revision ?? 0))
            throw new RoleSelectionConflictException();
        var revision = checked((current?.Revision ?? 0)+1);
        await Execute(db,tx,"""
            INSERT INTO account_role_selections(account_id,character_id,revision) VALUES($1,$2,$3)
            ON CONFLICT(account_id) DO UPDATE SET character_id=EXCLUDED.character_id,
            revision=EXCLUDED.revision,updated_at=now()
            """,ct,account,character,revision);
        await using (var history = new NpgsqlCommand("""
            INSERT INTO account_role_selection_history(account_id,revision,character_id,previous_character_id)
            VALUES($1,$2,$3,$4)
            """,db,tx))
        {
            history.Parameters.AddWithValue(account);
            history.Parameters.AddWithValue(revision);
            history.Parameters.AddWithValue(character);
            history.Parameters.Add(new NpgsqlParameter { NpgsqlDbType=NpgsqlTypes.NpgsqlDbType.Bigint,
                Value=(object?)current?.CharacterId ?? DBNull.Value });
            await history.ExecuteNonQueryAsync(ct);
        }
        var saved = (await Read(db,tx,account,ct))!;
        await tx.CommitAsync(ct);
        return saved with { Changed=true };
    }

    private static async Task<OwnedRoleSelection?> Read(NpgsqlConnection db,NpgsqlTransaction? tx,long account,CancellationToken ct)
    {
        await using var command = new NpgsqlCommand("""
            SELECT s.character_id,c.kingdom_id,s.revision,s.updated_at
            FROM account_role_selections s JOIN characters c
            ON c.account_id=s.account_id AND c.id=s.character_id WHERE s.account_id=$1
            """,db,tx);
        command.Parameters.AddWithValue(account);
        await using var row = await command.ExecuteReaderAsync(ct);
        return await row.ReadAsync(ct)
            ? new(account,row.GetInt64(0),row.GetInt32(1),row.GetInt64(2),row.GetFieldValue<DateTimeOffset>(3),false)
            : null;
    }
    private static async Task<object?> Scalar(NpgsqlConnection db,NpgsqlTransaction tx,string sql,CancellationToken ct,params object[] values)
    {
        await using var command = new NpgsqlCommand(sql,db,tx);
        foreach (var value in values) command.Parameters.AddWithValue(value);
        var result = await command.ExecuteScalarAsync(ct);
        return result is DBNull ? null : result;
    }
    private static async Task Execute(NpgsqlConnection db,NpgsqlTransaction tx,string sql,CancellationToken ct,params object[] values)
    {
        await using var command = new NpgsqlCommand(sql,db,tx);
        foreach (var value in values) command.Parameters.AddWithValue(value);
        await command.ExecuteNonQueryAsync(ct);
    }
}

public sealed record OwnedRoleSelection(long AccountId,long CharacterId,int KingdomId,long Revision,DateTimeOffset UpdatedAt,bool Changed);
public sealed class RoleSelectionConflictException() : Exception("The owned role selection changed concurrently");
