using System.Net;
using System.Text.RegularExpressions;

var builder = WebApplication.CreateBuilder(args);
var rulesPath=Environment.GetEnvironmentVariable("ROK_GAME_RULES_PATH")??Path.Combine(AppContext.BaseDirectory,"game-rules.json");
var roleServer=NativeRoleServer.Load(rulesPath);
using var postgresProfiles=Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION") is string postgresConnection
    ?new NativePostgresProfiles(postgresConnection,Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_PROFILES")??throw new InvalidOperationException("Missing explicit PostgreSQL profiles"),roleServer,Environment.GetEnvironmentVariable("ROK_NATIVE_PENDING_NAMES")):null;
var sdkIssuer=postgresProfiles?.Issuer??LocalSdkPage.Issuer;
var portText = Environment.GetEnvironmentVariable("ROK_HTTPS_PORT") ?? "443";
if (!int.TryParse(portText, out var httpsPort) || httpsPort is < 1 or > 65535)
{
    throw new InvalidOperationException("ROK_HTTPS_PORT must be a valid TCP port.");
}
if(postgresProfiles is not null && !postgresProfiles.Ports.Contains(httpsPort))throw new InvalidOperationException("Primary HTTPS port needs an explicit PostgreSQL SDK profile");

builder.WebHost.ConfigureKestrel(options =>
{
    options.Listen(IPAddress.Loopback, httpsPort, listen => listen.UseHttps());
    if(postgresProfiles is not null)
        foreach(var profilePort in postgresProfiles.Ports.Where(p=>p!=httpsPort))options.Listen(IPAddress.Loopback,profilePort,listen=>listen.UseHttps());
});

var fixturePath = Environment.GetEnvironmentVariable("ROK_URLS_FIXTURE")
    ?? Path.Combine(AppContext.BaseDirectory, "local-urls.json");
var fixture = await File.ReadAllTextAsync(fixturePath);
var launcherFixturePath = Environment.GetEnvironmentVariable("ROK_LAUNCHER_URLS_FIXTURE");
var launcherFixture = launcherFixturePath is null ? null : await File.ReadAllTextAsync(launcherFixturePath);
var dbPath = Environment.GetEnvironmentVariable("ROK_DB_PATH")
    ?? Path.Combine(Directory.GetCurrentDirectory(), "data", "rok-local.sqlite");
var legacyStore=postgresProfiles is null?new LocalStore(dbPath):null;
INativeGameStore store=legacyStore is not null?legacyStore:postgresProfiles!.Actors[0];
var nativeProfile = Environment.GetEnvironmentVariable("ROK_NATIVE_PROFILE") ?? "tutorial";
if (nativeProfile is not ("tutorial" or "world-sandbox")) throw new InvalidOperationException("Unsupported local native profile");
if (nativeProfile == "world-sandbox" && legacyStore is not null) legacyStore.SeedWorldSandbox();
if(legacyStore is not null)builder.Services.AddSingleton(legacyStore);
builder.Services.AddSingleton<INativeGameStore>(store);
builder.Services.AddSingleton(sdkIssuer);
builder.Services.AddSingleton(new VersionedProtocolAdapter(
    Environment.GetEnvironmentVariable("ROK_PROTOCOL_SCHEMA_PATH") ??
    Path.Combine(AppContext.BaseDirectory,
        Environment.GetEnvironmentVariable("ROK_LEGACY_DIAGNOSTIC_FRAMES") == "1"
            ? "protocol-schema-1.1.12.20.json" : "protocol-schema-full-1.1.12.20.json")));
builder.Services.AddSingleton<LocalGatewayDispatcher>();
builder.Services.AddSingleton<NativeWorldClock>();
builder.Services.AddSingleton(roleServer);
if(postgresProfiles is not null)builder.Services.AddSingleton(provider=>new NativeDispatcherDirectory(provider.GetRequiredService<VersionedProtocolAdapter>(),provider.GetRequiredService<NativeWorldClock>(),postgresProfiles.Actors,roleServer,postgresProfiles.SelectedActor));
if(postgresProfiles is not null)
{
    builder.Services.AddSingleton(postgresProfiles.Tasks);
    builder.Services.AddHostedService<PostgresSimulationService>();
}
if (Environment.GetEnvironmentVariable("ROK_ENABLE_SOCKET_PROBES") != "0")
{
    builder.Services.AddHostedService<SocketProbeService>();
    builder.Services.AddHostedService<LocalDnsService>();
}
var app = builder.Build();
NativeSdkInitialization.MapFromEnvironment(app);
using var httpRoles = new NativeHttpRoles(sdkIssuer,
    rulesPath,
    Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION"), legacyStore,
    nativeProfile == "world-sandbox" ? "LocalWorldTester" : "LocalTester",
    app.Services.GetRequiredService<ILogger<NativeHttpRoles>>(),roleServer);
var roleLogin=new NativeHttpRoleLogin(sdkIssuer,roleServer,postgresProfiles,app.Services.GetRequiredService<ILogger<NativeHttpRoleLogin>>());
var registration=new NativeHttpRegistration(sdkIssuer,roleServer,postgresProfiles,app.Services.GetRequiredService<ILogger<NativeHttpRegistration>>());

app.Use(async (context, next) =>
{
    // Never log query strings or dynamic path segments: they may contain device IDs.
    var segments = (context.Request.Path.Value ?? "").Split('/', StringSplitOptions.RemoveEmptyEntries)
        .Take(4).Select(segment => Regex.IsMatch(segment, "^[A-Za-z_-]{1,16}$") ? segment : "{value}");
    var route = "/" + string.Join('/', segments);
    var host = context.Request.Host.Host;
    if (!Regex.IsMatch(host, "^[A-Za-z0-9.-]{1,80}$")) host = "other";
    await next();
    var extension = Path.GetExtension(context.Request.Path.Value ?? "").ToLowerInvariant();
    if (!Regex.IsMatch(extension, "^\\.[a-z]{1,8}$")) extension = "none";
    var safeFile = Path.GetFileName(context.Request.Path.Value ?? "");
    if (!Regex.IsMatch(safeFile, "^[A-Za-z_]{1,20}\\.txt$")) safeFile = "other";
    app.Logger.LogInformation("HTTPS request {Method} {Host} {Route} status={Status} extension={Extension} file={SafeFile} pathLength={Length}",
        context.Request.Method, host, route, context.Response.StatusCode, extension,
        safeFile, context.Request.Path.Value?.Length ?? 0);
});

app.MapMethods("/get/urls", ["GET", "POST"], (HttpContext context) =>
{
    var launcherGet = HttpMethods.IsGet(context.Request.Method) && launcherFixture is not null;
    app.Logger.LogInformation("Served local /get/urls bootstrap mode={Mode}", launcherGet ? "launcher-manifest" : "game");
    return Results.Text(launcherGet ? launcherFixture! : fixture, "application/json");
});
app.MapGet("/get/roles", (Func<HttpContext, Task<IResult>>)httpRoles.Get);
app.MapGet("/login/role",(Func<HttpContext,Task<IResult>>)roleLogin.Select);
app.MapGet("/register/role",(Func<HttpContext,Task<IResult>>)registration.Register);
app.MapGet("/version_map.txt", () =>
{
    var path = Environment.GetEnvironmentVariable("ROK_VERSION_MAP_PATH")
        ?? @"..\ROK_Local_Test\Rise of Kingdoms Game\version_map.txt";
    return File.Exists(path)
        ? Results.File(path, "text/plain")
        : Results.NotFound();
});
if(Environment.GetEnvironmentVariable("ROK_NATIVE_CONTENT_CATALOG") is string contentCatalog)
{
    var contentFiles=new NativeContentFiles(contentCatalog,app.Logger);
    app.MapGet("/native-content/{**name}",(HttpContext context,string? name)=>contentFiles.Get(context,name));
    // The original PC launcher requests its own manifest at the directory root.
    // It uses the same pinned catalog/handle contract; an absent entry stays 404.
    app.MapGet("/launcher_version_map.txt",(Func<HttpContext,Task<IResult>>)((HttpContext context)=>contentFiles.Get(context,"launcher_version_map.txt")));
    // Native patch fallback requests the full launcher at the directory root.
    // Resume ranges use the same fully verified, immutable read handle.
    app.MapGet("/launcher.exe",(Func<HttpContext,Task<IResult>>)((HttpContext context)=>contentFiles.Get(context,"launcher.exe",enableRangeProcessing:true)));
    app.MapGet("/patchs/{**name}",(HttpContext context,string? name)=>contentFiles.Get(context,"patchs/"+name));
}
app.MapGet("/health", () => Results.Json(new { status = "local", version = "1.1.12.20" }));
app.MapGet("/", (HttpContext context) =>
{
    context.Response.Headers.CacheControl = "no-store";
    return context.Request.Host.Host is "lim-pc.lilithgame.com" or "127.0.0.1"
        ? Results.Text(LocalSdkPage.Html.Replace("__SERVER_SESSION__",(postgresProfiles?.Credential(context.Connection.LocalPort)??sdkIssuer.Current).RunId), "text/html; charset=utf-8") : Results.NotFound();
});
app.MapGet("/local-sdk.js", (HttpContext context) =>
{
    context.Response.Headers.CacheControl = "no-store";
    var credential=postgresProfiles?.Credential(context.Connection.LocalPort)??sdkIssuer.Current;
    return Results.Text(LocalSdkPage.JavaScript.Replace("__SERVER_SESSION__", credential.RunId)
        .Replace("app_uid:1", "app_uid:"+credential.AppUid)
        .Replace("__SERVER_APP_TOKEN__",credential.Token)
        .Replace("__SERVER_APP_TOKEN_EXPIRES__",credential.ExpiresAt.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture)), "application/javascript");
});
app.MapPost("/local/sdk-observation", (SdkObservation observation) =>
{
    if (!Regex.IsMatch(observation.Stage ?? "", "^[a-z-]{1,32}$") ||
        !Regex.IsMatch(observation.Code ?? "", "^[a-zA-Z0-9_-]{0,40}$")) return Results.BadRequest();
    app.Logger.LogInformation("Original SDK page: {Stage}, code={Code}", observation.Stage, observation.Code);
    return Results.Ok();
});
if(legacyStore is not null){
app.MapPost("/local/login", (LoginRequest request, LocalStore store) =>
{
    var nickname = request.Nickname?.Trim() ?? "";
    return nickname.Length is < 1 or > 24 || nickname.Any(c => !char.IsLetterOrDigit(c) && c != '_' && c != '-')
        ? Results.BadRequest(new { code = "invalid_nickname" })
        : Results.Ok(store.Login(nickname));
});
app.MapGet("/local/city/{accountId}", (string accountId, LocalStore store) =>
    store.City(accountId) is { } city ? Results.Ok(city) : Results.NotFound());
app.MapPost("/local/city/{accountId}/upgrade", (string accountId, LocalStore store) =>
{
    var result = store.UpgradeCityHall(accountId);
    return result.Success ? Results.Ok(result) : Results.BadRequest(result);
});
app.MapGet("/local/world", () => Results.Ok(new
{
    width = 5,
    height = 5,
    nodes = new[] { new { id = "field-1", kind = "food", x = 2, y = 3, reward = 50 } }
}));
app.MapPost("/local/world/{accountId}/gather/{nodeId}", (string accountId, string nodeId, LocalStore store) =>
{
    var result = store.Gather(accountId, nodeId);
    return result.Success ? Results.Ok(result) : Results.BadRequest(result);
});
}
app.Run();

record SdkObservation(string Stage, string Code);
