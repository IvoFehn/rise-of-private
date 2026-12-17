using System.Globalization;

// Native Windows AccountServerRoleHandlerUrl success callback restarts the
// original game. The SDK account token stays valid across character selection.
public sealed class NativeHttpRoleLogin(LocalSdkCredentialIssuer issuer,NativeRoleServer server,
    NativePostgresProfiles? profiles,ILogger<NativeHttpRoleLogin>? logger=null)
{
    public async Task<IResult> Select(HttpContext context)
    {
        context.Response.Headers.CacheControl="no-store";
        if(!NativeSdkHttpAuthentication.TryValidate(context,issuer,out var credential))return Failure(401);
        var q=context.Request.Query;
        if(!long.TryParse(NativeSdkHttpAuthentication.One(q["player_id"]),NumberStyles.None,CultureInfo.InvariantCulture,out var player) || player<=1_000_000 ||
           !int.TryParse(NativeSdkHttpAuthentication.One(q["server_id"]),NumberStyles.None,CultureInfo.InvariantCulture,out var kingdom) || kingdom!=server.ServerId && NativeRoleServer.Realms?.Known(kingdom)!=true || // local-realms-v1

           !int.TryParse(NativeSdkHttpAuthentication.One(q["region_id"]),NumberStyles.None,CultureInfo.InvariantCulture,out var region) || region!=server.Region)
            return Failure(400);
        if(profiles is null)return Failure(503);
        if(!issuer.IsCurrent(credential!))return Failure(401);
        using var cancel=CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted,credential!.Revoked);
        try
        {
            var selected=await profiles.SelectPlayable(credential,player-1_000_000,cancel.Token);
            if(!issuer.IsCurrent(credential) || credential.Revoked.IsCancellationRequested)return Failure(401);
            if(Environment.GetEnvironmentVariable("ROK_NATIVE_AUTH_OBSERVE")=="1")
                logger?.LogInformation("Native HTTP role selection: validated=true owned=true changed={Changed} revision={Revision}",selected.Changed,selected.Revision);
            return Results.Json(new{success=true});
        }
        catch(UnauthorizedAccessException){return Failure(403);}
        catch(InvalidOperationException){return Failure(503);}
        catch(OperationCanceledException) when(credential.Revoked.IsCancellationRequested && !context.RequestAborted.IsCancellationRequested)
        {return Failure(401);}
    }
    private static IResult Failure(int status)=>Results.Json(new{success=false},statusCode:status);
}
