using System.Globalization;
using Rok.CharacterCreation;

// Original Windows callback restarts after successful registration. The
// committed identity awaits civilization; success does not grant a city.
public sealed class NativeHttpRegistration(LocalSdkCredentialIssuer issuer,NativeRoleServer server,
    NativePostgresProfiles? profiles,ILogger<NativeHttpRegistration>? logger=null)
{
    public async Task<IResult> Register(HttpContext context)
    {
        context.Response.Headers.CacheControl="no-store";
        if(!NativeSdkHttpAuthentication.TryValidate(context,issuer,out var credential))return Failure(401);
        var q=context.Request.Query;
        if(!int.TryParse(NativeSdkHttpAuthentication.One(q["server_id"]),NumberStyles.None,CultureInfo.InvariantCulture,out var kingdom) || kingdom!=server.ServerId ||
           !int.TryParse(NativeSdkHttpAuthentication.One(q["region_id"]),NumberStyles.None,CultureInfo.InvariantCulture,out var region) || region!=server.Region)
            return Failure(400);
        // Fun-battle/reflow creation has different rules and is not accepted.
        foreach(var key in new[]{"fun_battle_ori_server_id","does_reflow"})
            if(q.ContainsKey(key) && NativeSdkHttpAuthentication.One(q[key])!="0")return Failure(400);
        if(profiles is null || !profiles.RegistrationEnabled)return Failure(503);
        if(!issuer.IsCurrent(credential!))return Failure(401);
        using var cancel=CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted,credential!.Revoked);
        try
        {
            var pending=await profiles.RegisterPending(credential,cancel.Token);
            if(!issuer.IsCurrent(credential) || credential.Revoked.IsCancellationRequested)return Failure(401);
            if(Environment.GetEnvironmentVariable("ROK_NATIVE_AUTH_OBSERVE")=="1")
                logger?.LogInformation("Native HTTP pending registration: validated=true owned=true created={Created} selectedChanged={Changed} revision={Revision} cityInitialized=false",pending.Created,pending.SelectionChanged,pending.SelectionRevision);
            return Results.Json(new{success=true});
        }
        catch(UnauthorizedAccessException){return Failure(403);}
        catch(CharacterLimitException){return Failure(409);}
        catch(InvalidOperationException){return Failure(503);}
        catch(OperationCanceledException) when(credential.Revoked.IsCancellationRequested && !context.RequestAborted.IsCancellationRequested){return Failure(401);}
    }
    private static IResult Failure(int status)=>Results.Json(new{success=false},statusCode:status);
}
