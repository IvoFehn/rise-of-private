using System.Globalization;
using Npgsql;

// Original AccountServerRoleHandlerUrl consumes a JSON role directory in
// addition to the game-socket roster. This service only reads saved roles.
public sealed class NativeHttpRoles : IDisposable
{
    private readonly LocalSdkCredentialIssuer _issuer;
    private readonly LocalStore? _legacy;
    private readonly NpgsqlDataSource? _data;
    private readonly string _nickname;
    private readonly NativeRoleServer _server;
    private readonly ILogger<NativeHttpRoles>? _logger;

    public NativeHttpRoles(LocalSdkCredentialIssuer issuer, string rulesPath,
        string? postgresConnection = null, LocalStore? legacy = null, string nickname = "LocalTester",
        ILogger<NativeHttpRoles>? logger = null, NativeRoleServer? server = null)
    {
        _issuer = issuer; _legacy = legacy; _nickname = nickname; _logger = logger;
        _server = server ?? NativeRoleServer.Load(rulesPath);
        if (postgresConnection is not null)
        {
            var config = new NpgsqlConnectionStringBuilder(postgresConnection);
            if (config.Host != "127.0.0.1" || string.IsNullOrWhiteSpace(config.Password))
                throw new ArgumentException("Native role directory requires authenticated loopback PostgreSQL");
            _data = NpgsqlDataSource.Create(config.ToString());
        }
        else if (legacy is null) throw new ArgumentException("Native role directory needs a store");
    }

    public async Task<IResult> Get(HttpContext context)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (!NativeSdkHttpAuthentication.TryValidate(context,_issuer,out var credential))
            return Denied();
        var players = new List<Dictionary<string, object?>>();
        if (_data is not null)
        {
            if (!long.TryParse(credential!.AppUid, NumberStyles.None, CultureInfo.InvariantCulture, out var account))
                return Denied();
            // local-realms-v1: home kingdom of each role (after a migration); the login partition stays kingdom_id.
            // A KvK presence is not a role server: the role list keeps the home kingdom.
            var realms = NativeRoleServer.Realms is not null;
            await using var command = _data.CreateCommand($"""
                SELECT c.id,c.kingdom_id,c.name,COALESCE(b.level,0),
                       floor(extract(epoch FROM c.created_at))::bigint,
                       {(realms ? Rok.Persistence.WorldRealms.HomeSql : "c.kingdom_id")},{(realms ? Rok.Persistence.WorldRealms.HomeSql : "c.kingdom_id")}
                FROM characters c LEFT JOIN buildings b ON b.character_id=c.id AND b.id='1'
                {(realms ? "LEFT JOIN local_realm_state s ON s.character_id=c.id" : "")}
                WHERE c.account_id=$1 ORDER BY c.id
                """);
            command.Parameters.AddWithValue(account);
            await using var reader = await command.ExecuteReaderAsync(context.RequestAborted);
            while (await reader.ReadAsync(context.RequestAborted))
            {
                // Other kingdoms need their own proven map metadata. Do not
                // silently assign this local world's map to a foreign kingdom.
                if (reader.GetInt32(1) != _server.ServerId)
                    return Results.Json(new { success = false }, statusCode: 503);
                players.Add(Player(checked(1_000_000 + reader.GetInt64(0)), credential.AppUid,
                    reader.GetString(2), reader.GetInt32(3), reader.GetInt64(4), reader.GetInt32(5), reader.GetInt32(6)));
            }
        }
        else
        {
            if (credential!.AppUid != _legacy!.AppUid || credential.PlayerId != _legacy.PlayerId) return Denied();
            if (_legacy.FindNativeCity(_nickname) is { } city)
                players.Add(Player(_legacy.PlayerId, _legacy.AppUid, city.Nickname, city.CityHallLevel, 0));
        }
        if (!_issuer.IsCurrent(credential!) || credential!.Revoked.IsCancellationRequested) return Denied();
        if (Environment.GetEnvironmentVariable("ROK_NATIVE_AUTH_OBSERVE") == "1")
            _logger?.LogInformation("Native HTTP roles auth: validated=true queryHeaderIdentityMatches=true queryHeaderTokenMatches=true roleCount={Count} readOnly=true", players.Count);
        // Dictionary keys keep the original PascalCase consumer fields. The
        // envelope is success + numeric region keys (original callback:187).
        return Results.Json(new Dictionary<string, object?>
        {
            ["success"] = true,
            [_server.Region.ToString(CultureInfo.InvariantCulture)] = new Dictionary<string, object?>
            {
                ["Players"] = players,
                ["Servers"] = _server.DirectoryRecords().ToArray()
            }
        });
    }

    private Dictionary<string, object?> Player(long id, string uid, string name, int level, long created, int? realm = null, int? home = null) => new()
    {
        ["PlayerId"] = id, ["ServerId"] = realm ?? _server.ServerId, ["PlayerName"] = name,
        ["TownCenterLevel"] = level, ["AppUid"] = uid, ["BanUntil"] = 0L,
        ["Avatar"] = "1", ["Abbr"] = "", ["OriginServerId"] = home ?? _server.ServerId,
        ["OriServerId"] = home ?? _server.ServerId, ["Region"] = _server.Region,
        // Existing prototype profile power, not reconstructed power rules.
        ["Power"] = level==0?0L:100L, ["MarkTime"] = 0, ["TradeState"] = 0, ["TradeMode"] = 0,
        ["CreatedTime"] = created, ["Hidden"] = false
    };
    private static IResult Denied() => Results.Json(new { success = false }, statusCode: 401);
    public void Dispose() => _data?.Dispose();
}
