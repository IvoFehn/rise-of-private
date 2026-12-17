using System.Text.Json;

// Own rule local-profile-rest-v1 (docs/local-rules/commanders.md, "Profil-/Stadt-Rest"). Requests whose client sender waits for a
// typed ack that the idle safety net (local-idle-requests-v2) only answered with ApiCommAck (1.1.12.20, read only):
//  - 2201 ApiVersionReq (Profile → Settings, automatic; UIObjectCityUIPlayerInfoSettingCMD P8) -> ApiVersionAck{List[{K,V}]}:
//    the callback fires EVENT_SERVER_VERSIONNTF; own rule: one entry "server" = this rule's revision.
//  - 8319 ApiCityDesignSearchReq{Keyword} (city editor layout choice, automatic on open) -> ApiCityDesignSearchAck{Results}:
//    own rule: no shared/recommended layouts (the community needs the Lilith forum SDK) -> empty list.
//  - 8341 ApiGenerateHeroSnapshotReq{Id} (hero screen → Share) -> ApiGenerateHeroSnapshotAck{} (no fields).
//  - 2156 ApiSharePlayerDefinedCastleReq (city editor → share layout) -> ApiSharePlayerDefinedCastleAck (message ShareCastleAck{Url ""}).
//  - 2154 ApiShareCastleReq (castle popup → share) -> ApiShareCastleAck{Url ""} (no share link service).
// Section "profileRest" {enabled, revision, documentation} of ROK_LOCAL_GAME_RULES; absent/disabled: idle safety net as before.
public sealed record LocalProfileRestSettings(bool Enabled)
{
    public static LocalProfileRestSettings? Current {get;}=Load(Environment.GetEnvironmentVariable("ROK_LOCAL_GAME_RULES"));
    public static LocalProfileRestSettings? Load(string? path)
    {
        if(string.IsNullOrWhiteSpace(path))return null;
        using var doc=JsonDocument.Parse(File.ReadAllBytes(path));
        if(!doc.RootElement.TryGetProperty("profileRest",out var e))return null;
        if(e.ValueKind!=JsonValueKind.Object || e.EnumerateObject().Any(p=>p.Name is not ("enabled" or "revision" or "documentation")))
            throw new InvalidDataException("Exact profileRest settings required");
        if(e.GetProperty("revision").GetString()!=LocalProfileRest.Revision)throw new InvalidDataException("profileRest revision must be "+LocalProfileRest.Revision);
        return e.GetProperty("enabled").GetBoolean()?new(true):null;
    }
}

public static class LocalProfileRest
{
    public const string Revision="local-profile-rest-v1";
    public static readonly string[] Apis=["ApiVersionReq","ApiCityDesignSearchReq","ApiGenerateHeroSnapshotReq","ApiSharePlayerDefinedCastleReq","ApiShareCastleReq"];
    // local-share-v1 (LocalShareService) answers 8341/2154/2156 with real keys/URLs when it is on.
    // local-city-design-v1 (LocalCityDesignService) answers 8319 from the local community store when it is on.
    public static bool Handles(string? api)=>LocalProfileRestSettings.Current is not null && api is not null && Apis.Contains(api) && !LocalShareService.Handles(api) &&
        !LocalCityDesignService.Handles(api);
    public static byte[] Reply(VersionedProtocolAdapter protocol,VersionedProtocolAdapter.GatewayFrame frame)=>frame.ApiName switch
    {
        "ApiVersionReq"=>protocol.Frame("ApiVersionAck",new Dictionary<string,object?>{["List"]=new object[]{new Dictionary<string,object?>{["K"]="server",["V"]=Revision}}}),
        "ApiCityDesignSearchReq"=>protocol.Frame("ApiCityDesignSearchAck",new Dictionary<string,object?>{["Results"]=Array.Empty<object>()}),
        "ApiGenerateHeroSnapshotReq"=>protocol.Frame("ApiGenerateHeroSnapshotAck",new Dictionary<string,object?>()),
        "ApiSharePlayerDefinedCastleReq"=>protocol.Frame("ApiSharePlayerDefinedCastleAck",new Dictionary<string,object?>{["Url"]=""}), // ShareCastleAck{Url required}
        "ApiShareCastleReq"=>protocol.Frame("ApiShareCastleAck",new Dictionary<string,object?>{["Url"]=""}),
        _=>protocol.Frame("ApiCommAck",new Dictionary<string,object?>{["Api"]=frame.ApiId,["Code"]=4})
    };
}
