// One state machine per TCP connection. It must not be shared by sockets.
// The SDK authenticates the account. A durable role is resolved once for this
// connection; later account selections cannot retarget an existing actor.
public sealed class NativeGatewaySession(LocalSdkCredentialIssuer issuer,
    Func<LocalSdkCredentials,INativeGameStore>? resolveActor=null)
{
    private LocalSdkCredentials? _credential;
    public INativeGameStore? Actor {get;private set;}
    public bool Playing {get;private set;}
    public bool LoggedIn {get;private set;}
    public bool AwaitingCivilization=>Actor is PostgresNativeGameStore postgres && postgres.Profile.AwaitingCivilization;
    public string? AccountUid=>_credential?.AppUid;
    public long? PlayerId=>Playing?(Actor?.PlayerId??_credential?.PlayerId):null;
    public LocalSdkCredentials? Credential=>_credential;
    public DateTimeOffset? ExpiresAt=>_credential?.ExpiresAt;
    public CancellationToken Revoked=>_credential?.Revoked??CancellationToken.None;
    // Playing/LoggedIn are set only after a login with a current credential (CommitLogin); afterwards natural expiry no longer
    // ends the connection (local-sdk-live-session-v1), revocation does.
    public bool HasLiveGame=>Playing && _credential is not null && issuer.LiveAfterLogin(_credential);
    public bool HasLiveSession=>LoggedIn && _credential is not null && issuer.LiveAfterLogin(_credential);
    public bool Accept(VersionedProtocolAdapter.GatewayFrame request,string version)
    {
        var fields=request.Fields;
        if(request.ApiName is "ApiLoginReq" or "ApiAccGetPlayerListReq" or
            "ApiAccLoginPlayerReq" or "ApiAccCreatePlayerReq" or "ApiAccCheckPlayerReq")
        {
            if(fields is null)return false;
            var acc=fields.GetValueOrDefault("Acc") as Dictionary<string,object?>;
            // local-sdk-live-session-v1: a reconnect (ApiLoginReq ReConnect=true) may carry an expired, not revoked token.
            var resume=request.ApiName=="ApiLoginReq" && fields.GetValueOrDefault("ReConnect") is true;
            if(!(resume?issuer.TryValidateReconnect(acc,out var credential):issuer.TryValidate(acc,out credential)))return false;
            if(_credential is not null && _credential.AppUid!=credential!.AppUid)return false;
            if(request.ApiName!="ApiAccCheckPlayerReq" && fields.GetValueOrDefault("Udid") is not string {Length:>0 and <=1024})return false;
            if(fields.TryGetValue("ServerId",out var server) && (server is not int sid || sid is not (0 or 1)))return false;
            if(fields.TryGetValue("GameVersion",out var build) && build as string!=version)return false;
            INativeGameStore? actor;
            try {actor=Actor??resolveActor?.Invoke(credential!);}
            catch(UnauthorizedAccessException){return false;}
            if(actor is not null && actor.AppUid!=credential!.AppUid)return false;
            var playerId=actor?.PlayerId??credential!.PlayerId;
            if(fields.TryGetValue("PlayerId",out var player) && (player is not long id || id!=0 && id!=playerId))return false;
            if(request.ApiName=="ApiAccLoginPlayerReq" &&
                (fields.GetValueOrDefault("PlayerId") is not long selected || selected!=playerId ||
                 fields.GetValueOrDefault("ServerId") is not int selectedServer || selectedServer!=1))return false;
            if(!ReferenceEquals(_credential,credential)){Playing=false;LoggedIn=false;}
            _credential=credential;Actor=actor;return true;
        }
        // Client keep-alive/telemetry without reply (9, 4, 5) arrives on the culture screen too
        // (client test 2026-10-07: API 9 while choosing the civilization closed the session).
        return HasLiveGame || HasLiveSession && (request.ApiName is "ApiHeartBeatReq" or "ApiClientLogReq" or "ApiNetworkHeartBeatReq" or "ApiNetStatReportReq" or "ApiCrcReportReq" || AwaitingCivilization &&
            request.ApiName is "ApiCivilizationInitReq" or "ApiFteStepReq" or "ApiCivilizationNewTagReq");
    }
    // Call only after a real LoginAck was successfully written to this socket.
    public void CommitLogin()
    {
        if(_credential is null || !(issuer.IsCurrent(_credential) || issuer.LiveAfterLogin(_credential)))throw new InvalidOperationException("Native login credential expired");
        LoggedIn=true;Playing=!AwaitingCivilization;
    }
}
