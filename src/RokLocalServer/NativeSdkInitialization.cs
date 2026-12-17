using System.Security.Cryptography;

// Original public PC SDK configuration, admitted byte-for-byte. The SDK adds
// its environment/device fields itself; no synthetic init callback is used.
public sealed class NativeSdkInitialization
{
    public const string ConfigurationName = "prod95fa8d9f035da4e7f4ca8317b3e5.json";
    public const string SourceSha256 = "4e01b55bb4244d33e54875b25fce94680a2639adec8638b7ce3f05fe2a851132";
    private readonly byte[] _body;

    private NativeSdkInitialization(byte[] body) => _body = body;

    public static NativeSdkInitialization Load(string path)
    {
        using var source = File.OpenRead(path);
        if (source.Length is < 1 or > 65536)
            throw new InvalidDataException("Original PC SDK configuration size differs");
        var body = new byte[checked((int)source.Length)];
        source.ReadExactly(body);
        if (source.ReadByte() != -1 || Convert.ToHexString(SHA256.HashData(body)).ToLowerInvariant() != SourceSha256)
            throw new InvalidDataException("Original PC SDK configuration hash differs");
        return new NativeSdkInitialization(body);
    }

    public IResult Get(HttpContext context, string? name)
    {
        if (!context.Request.IsHttps || name != ConfigurationName ||
            context.Request.Host.Host is not ("plat-conf-gl.lilithgame.com" or "plat-conf-gl-bak.lilithgame.com"))
            return Results.NotFound();
        context.Response.Headers.CacheControl = "no-store";
        return Results.Bytes(_body, "application/json");
    }

    public static void MapFromEnvironment(WebApplication app)
    {
        if (Environment.GetEnvironmentVariable("ROK_NATIVE_SDK_INITIALIZATION_PATH") is not string path) return;
        var configuration = Load(path);
        app.MapGet("/park/parkway/{name}", (HttpContext context, string name) => configuration.Get(context, name));
    }
}
