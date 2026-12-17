using System.Collections.Concurrent;
using System.Globalization;
using System.Net;

// POST /local/account/login and /local/account/register (local-accounts-v1).
// Loopback only. Success issues a dynamic SDK token for the account; the game
// then authenticates with that token alone (never with the HTTPS port).
public sealed class LocalAccountEndpoints(LocalAccountStore store,LocalSdkCredentialIssuer issuer,ILogger? logger=null,TimeProvider? clock=null)
{
    private readonly ConcurrentDictionary<string,(int Failures,DateTimeOffset Since)> _failures=new(StringComparer.OrdinalIgnoreCase);
    private readonly TimeProvider _clock=clock??TimeProvider.System;
    private const int MaxFailures=5;
    private static readonly TimeSpan FailureWindow=TimeSpan.FromMinutes(5);

    public IResult Login(HttpContext context,LocalAccountRequest request)=>Handle(context,request,"login");
    public IResult Register(HttpContext context,LocalAccountRequest request)=>Handle(context,request,"register");

    private IResult Handle(HttpContext context,LocalAccountRequest request,string kind)
    {
        context.Response.Headers.CacheControl="no-store";
        if(context.Connection.RemoteIpAddress is not { } remote || !IPAddress.IsLoopback(remote))return Results.StatusCode(403);
        var key=(request.Name??"").Trim();
        if(kind=="login" && _failures.TryGetValue(key,out var state) && state.Failures>=MaxFailures && _clock.GetUtcNow()-state.Since<FailureWindow)
            return Failure("too-many-attempts",429);
        var result=kind=="register"?store.Register(request.Name,request.Password):store.Login(request.Name,request.Password);
        if(!result.Success)
        {
            if(kind=="login")_failures.AddOrUpdate(key,_=>(1,_clock.GetUtcNow()),(_,old)=>_clock.GetUtcNow()-old.Since>=FailureWindow?(1,_clock.GetUtcNow()):(old.Failures+1,old.Since));
            logger?.LogInformation("Local account {Kind} rejected: {Code}",kind,result.Code);
            return Failure(result.Code!,result.Code switch{"name-taken"=>409,"invalid-credentials" or "no-password"=>401,_=>400});
        }
        _failures.TryRemove(key,out _);
        var credential=issuer.Issue(result.AccountId.ToString(CultureInfo.InvariantCulture),0,store.Rules.TokenLifetime);
        logger?.LogInformation("Local account {Kind} accepted: account={Account}",kind,result.AccountId);
        return Results.Json(new
        {
            appUid=credential.AppUid,appToken=credential.Token,
            expiresAt=credential.ExpiresAt.ToUnixTimeSeconds(),run=credential.RunId,name=result.Name
        });
    }

    private IResult Failure(string code,int status)=>Results.Json(new{code,message=Message(code)},statusCode:status);
    private string Message(string code)
    {
        var r=store.Rules;
        return code switch
        {
            "name-taken"=>"Dieser Name ist bereits vergeben.",
            "invalid-credentials"=>"Name oder Passwort ist falsch.",
            "no-password"=>"Dieses Konto hat kein Passwort (lokales Testprofil).",
            "too-many-attempts"=>"Zu viele Fehlversuche. Bitte einige Minuten warten.",
            "invalid-name-length"=>$"Der Name muss {r.AccountNameMin}–{r.AccountNameMax} Zeichen lang sein.",
            "invalid-name-format"=>"Der Name darf nur Buchstaben, Ziffern sowie _ - . enthalten.",
            "invalid-password"=>$"Das Passwort muss {r.PasswordMin}–{r.PasswordMax} Zeichen lang sein.",
            _=>"Anmeldung fehlgeschlagen."
        };
    }
}

public sealed record LocalAccountRequest(string? Name,string? Password);
