using System.Net;
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Npgsql;

// Local browser mode. No native gateway, game SDK, or external services.
internal static class LocalWeb
{
    internal sealed record Credentials(string Name, string Password);
    internal static async Task Run(string root, string state, int port)
    {
        if (port is < 1024 or > 65535) throw new ArgumentOutOfRangeException(nameof(port));
        var page = await File.ReadAllTextAsync(Path.Combine(root, "local.html"));
        var pg = new NpgsqlConnectionStringBuilder(
            Environment.GetEnvironmentVariable("ROK_WEB_DATABASE") ?? throw new InvalidOperationException("Set ROK_WEB_DATABASE"));
        if (pg.Host != "127.0.0.1" || pg.Database != "rok_web_local" || string.IsNullOrEmpty(pg.Password))
            throw new InvalidOperationException("Use an isolated authenticated rok_web_local database on loopback.");
        using var db = new NpgsqlConnection(pg.ConnectionString);
        db.Open();
        using (var tx = db.BeginTransaction())
        {
            using var exists = new NpgsqlCommand("select to_regclass('public.accounts') is not null", db, tx);
            if (!(bool)exists.ExecuteScalar()!)
            {
                var sql = await File.ReadAllTextAsync("src/Rok.Persistence/Migrations/001_foundation.sql");
                using var create = new NpgsqlCommand(sql, db, tx);
                create.ExecuteNonQuery();
            }
            tx.Commit();
        }
        db.Close();
        using var accounts = new LocalAccountStore(pg.ConnectionString, LocalAccountRules.Disabled with { Enabled = true });
        accounts.Initialize();
        var cities = new LocalStore(Path.Combine(state, "cities.sqlite"));
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.ConfigureKestrel(k => {
            k.Listen(IPAddress.Loopback, port);
            k.Limits.MaxRequestBodySize = 4096;
        });
        builder.Services.AddDataProtection().UseEphemeralDataProtectionProvider();
        builder.Services.AddAuthentication("local").AddCookie("local", o => {
            o.Cookie.Name = $"rok-local-{port}";
            o.Cookie.HttpOnly = true;
            o.Cookie.SameSite = SameSiteMode.Strict;
            o.ExpireTimeSpan = TimeSpan.FromMinutes(30);
            o.Events.OnRedirectToLogin = ctx => { ctx.Response.StatusCode = 401; return Task.CompletedTask; };
        });
        builder.Services.AddAuthorization();
        var app = builder.Build();
        app.Use(async (ctx, next) => {
            var host = $"127.0.0.1:{port}";
            if (ctx.Request.Host.Value != host ||
                (ctx.Request.Method != "GET" && ctx.Request.Headers.Origin.ToString() != $"http://{host}"))
            { ctx.Response.StatusCode = 403; return; }
            ctx.Response.Headers.CacheControl = "no-store";
            ctx.Response.Headers.ContentSecurityPolicy = "default-src 'none'; script-src 'unsafe-inline'; style-src 'unsafe-inline'; connect-src 'self'; frame-ancestors 'none'; base-uri 'none'";
            await next();
        });
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapGet("/", () => Results.Content(page, "text/html; charset=utf-8"));
        app.MapPost("/register", (Credentials form) =>
            accounts.Register(form.Name, form.Password).Success ? Results.Ok() : Results.BadRequest());
        app.MapPost("/login", async (Credentials form, HttpContext ctx) => {
            var account = accounts.Login(form.Name, form.Password);
            if (!account.Success) return Results.Unauthorized();
            var city = cities.Login(account.Name);
            var identity = new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, city.AccountId) }, "local");
            await ctx.SignInAsync("local", new ClaimsPrincipal(identity));
            return Results.Ok(city);
        });
        app.MapPost("/logout", async (HttpContext ctx) => await ctx.SignOutAsync("local")).RequireAuthorization();
        static string Id(ClaimsPrincipal user) => user.FindFirstValue(ClaimTypes.NameIdentifier)!;
        app.MapGet("/city", (ClaimsPrincipal user) => cities.City(Id(user))).RequireAuthorization();
        app.MapPost("/gather", (ClaimsPrincipal user) => cities.Gather(Id(user), "field-1")).RequireAuthorization();
        app.MapPost("/upgrade", (ClaimsPrincipal user) => cities.UpgradeCityHall(Id(user))).RequireAuthorization();
        await app.RunAsync();
    }
}
