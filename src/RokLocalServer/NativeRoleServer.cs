using System.Text.Json;

// One metadata source for the original socket roster, LoginAck and HTTP
// directory. The native creation chooser retains the earlier socket entry.
public sealed record NativeRoleServer(int ServerId, int Region, int DistrictId, string Name, string MapType, long OpenTime)
{
    public static NativeRoleServer Load(string? path = null)
    {
        path ??= Environment.GetEnvironmentVariable("ROK_GAME_RULES_PATH") ?? Path.Combine(AppContext.BaseDirectory,"game-rules.json");
        using var rules = JsonDocument.Parse(File.ReadAllText(path));
        var server = rules.RootElement.GetProperty("nativeRoles").GetProperty("server")
            .Deserialize<NativeRoleServer>(new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
            ?? throw new InvalidDataException("Missing native role server");
        if (rules.RootElement.GetProperty("clientBuild").GetString() != "1.1.12.20" ||
            server.ServerId != 1 || server.Region != 1 || server.DistrictId != 1 ||
            server.MapType != "Sever_Map_G1_1_v2" || server.OpenTime < 0)
            throw new InvalidDataException("Unverified native role server configuration");
        return server;
    }

    public Dictionary<string,object?> DirectoryRecord() => new()
    {
        ["ServerId"]=ServerId,["ServerName"]=Name,["MapType"]=MapType,
        ["DistrictId"]=DistrictId,["ContinentId"]=Region,["IsVisible"]=true,
        // local-realms-v1: Status 3 (ServerStatusHalfOpen) + KvK status 0 = stage K1 (ImmigrateHandler.GetStage proto 25).
        // AllowLifeRelocate=true means stage "Building" (beginner immigration only), so it stays false.
        ["IsNew"]=1,["Status"]=Realms is null?1:3,["OpenTime"]=OpenTime,["AllowLifeRelocate"]=false
    };

    // Own rule local-realms-v1 (docs/local-rules/endgame.md), installed by the endgame
    // feature: further local servers (second kingdom, Lost Kingdom) with the same region/
    // district, and role server ids from the character's current realm. Null = one server.
    public static NativeRealmDirectory? Realms { get; set; }
    public IEnumerable<Dictionary<string,object?>> DirectoryRecords() =>
        Realms is null ? [DirectoryRecord()] :
        new[]{DirectoryRecord()}.Concat(Realms.Extra.Select(x => (this with { ServerId=x.Id, Name=x.Name, MapType=x.MapType }).DirectoryRecord()));
}

public sealed record NativeRealmServer(int Id,string Name,string MapType);
public sealed record NativeRealmDirectory(NativeRealmServer[] Extra,int[] MigrationTargets)
{
    public bool Known(int server) => server == 1 || Extra.Any(x => x.Id == server);
}
