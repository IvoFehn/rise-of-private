using System.Text.Json;

// Opt-in shape evidence only. Never record credentials, device IDs, their
// hashes, account names or raw packets. Comparisons use the local SDK fixture.
public static class NativeAuthObservation
{
    public static string? Describe(VersionedProtocolAdapter.GatewayFrame request, string clientVersion,LocalSdkCredentialIssuer? issuer=null)
    {
        if (request.ApiName is not ("ApiLoginReq" or "ApiAccGetPlayerListReq" or
            "ApiAccLoginPlayerReq" or "ApiAccCreatePlayerReq" or "ApiAccCheckPlayerReq")) return null;
        var fields=request.Fields;
        if(fields is null)return null;
        var acc=fields.GetValueOrDefault("Acc") as Dictionary<string,object?>;
        var issued=(issuer??LocalSdkPage.Issuer).TryValidate(acc,out _);
        return JsonSerializer.Serialize(new {
            apiId=request.ApiId,apiName=request.ApiName,
            fields=fields.Keys.Order().ToArray(),
            fieldTypes=fields.ToDictionary(x=>x.Key,x=>x.Value?.GetType().Name??"null"),
            accFields=acc?.Keys.Order().ToArray(),
            accTypes=acc?.ToDictionary(x=>x.Key,x=>x.Value?.GetType().Name??"null"),
            appUidMatchesLocalFixture=issued,
            appTokenMatchesLocalFixture=issued,
            appId=acc?.GetValueOrDefault("AppId") as int?,
            udidPresent=fields.GetValueOrDefault("Udid") is string {Length:>0},
            playerIdPresent=fields.ContainsKey("PlayerId"),
            playerIdIsOne=fields.GetValueOrDefault("PlayerId") is long id && id==1,
            playerIdIsZero=fields.GetValueOrDefault("PlayerId") is long zero && zero==0,
            serverIdIsOne=fields.GetValueOrDefault("ServerId") is int server && server==1,
            gameVersionPresent=fields.ContainsKey("GameVersion"),
            gameVersionMatchesBuild=fields.GetValueOrDefault("GameVersion") as string==clientVersion,
            reconnect=fields.GetValueOrDefault("ReConnect") is true
        });
    }
}
