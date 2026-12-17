using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

/// <summary>Read-only, pinned native files; opened handles are verified before delivery.</summary>
public sealed class NativeContentFiles
{
    public sealed record Entry(string Name, long Size, string Crc32, string Sha256, string? SourceName=null);
    public sealed record Catalog(string ClientBuild, int ManifestVersion, string AssetRoot, Entry[] Files);
    private readonly string root;
    private readonly Dictionary<string,Entry> files;
    private readonly ILogger logger;
    public int ManifestVersion { get; }
    private static readonly uint[] CrcTable = BuildCrcTable();
    public NativeContentFiles(string path, ILogger logger)
    {
        var catalog = JsonSerializer.Deserialize<Catalog>(File.ReadAllText(path), new JsonSerializerOptions { PropertyNameCaseInsensitive=true })
            ?? throw new InvalidDataException("Missing native content catalog");
        if(catalog.ClientBuild!="1.1.12.20" || catalog.ManifestVersion<1 || catalog.Files is null || catalog.Files.Length is <1 or >5000)
            throw new InvalidDataException("Invalid native content build/catalog");
        root=Path.GetFullPath(catalog.AssetRoot);
        if(!Directory.Exists(root))throw new InvalidDataException("Native content root missing");
        ManifestVersion=catalog.ManifestVersion;this.logger=logger;
        files=new(StringComparer.Ordinal);
        foreach(var entry in catalog.Files)
        {
            if(!SafeName(entry.Name) || entry.Size is <0 or >536870912 || !Regex.IsMatch(entry.Sha256??"","^[a-f0-9]{64}$") ||
               !uint.TryParse(entry.Crc32,NumberStyles.None,CultureInfo.InvariantCulture,out _) || !files.TryAdd(entry.Name,entry))
                throw new InvalidDataException("Invalid or duplicated native content descriptor");
            if(entry.SourceName is not null && !SafeName(entry.SourceName))throw new InvalidDataException("Invalid content source alias");
            CheckedPath(entry.SourceName??entry.Name);
        }
    }
    public static bool SafeName(string? name) => !string.IsNullOrEmpty(name) && name.Length<=180 &&
        name.Split('/').All(p=>p is not ("." or "..") && Regex.IsMatch(p,"^[A-Za-z0-9_.-]+$"));
    private string CheckedPath(string name)
    {
        var path=Path.GetFullPath(Path.Combine(root,name.Replace('/',Path.DirectorySeparatorChar)));
        if(!path.StartsWith(root+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))throw new InvalidDataException("Content path escapes root");
        // Catalogs cannot turn a local file endpoint into a junction/symlink reader.
        for(var at=path; !string.IsNullOrEmpty(at); at=Path.GetDirectoryName(at))
            if((File.Exists(at)||Directory.Exists(at)) && (File.GetAttributes(at)&FileAttributes.ReparsePoint)!=0)
                throw new InvalidDataException("Native content link rejected");
        return path;
    }
    public async Task<IResult> Get(HttpContext context, string? name, bool enableRangeProcessing=false)
    {
        if(!SafeName(name))return Results.NotFound();
        var key=name!;
        var prefix=ManifestVersion.ToString(CultureInfo.InvariantCulture)+"/";
        if(key.StartsWith(prefix,StringComparison.Ordinal))key=key[prefix.Length..];
        if(!files.TryGetValue(key,out var entry))return Results.NotFound();
        FileStream? stream=null;
        try
        {
            var path=CheckedPath(entry.SourceName??key);
            stream=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read,1024*1024,FileOptions.Asynchronous|FileOptions.SequentialScan);
            if(stream.Length!=entry.Size)throw new InvalidDataException("Native content size changed");
            using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer=new byte[1024*1024];uint crc=0;
            int count;
            while((count=await stream.ReadAsync(buffer,context.RequestAborted))!=0)
            {
                hash.AppendData(buffer,0,count);
                for(var i=0;i<count;i++)crc=(crc>>8)^CrcTable[(crc^buffer[i])&255];
            }
            if(Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant()!=entry.Sha256 || (~crc).ToString(CultureInfo.InvariantCulture)!=entry.Crc32)
                throw new InvalidDataException("Native content checksum changed");
            stream.Position=0;
            context.Response.Headers.CacheControl="no-store";
            logger.LogInformation("Native content verified {File} version={Version} size={Size} sha256={Hash}",entry.Name,ManifestVersion,entry.Size,entry.Sha256);
            // The same read handle is sent. Concurrent replacement/writes are excluded.
            return Results.Stream(stream,"application/octet-stream",enableRangeProcessing:enableRangeProcessing);
        }
        catch(Exception error) when(error is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            if(stream is not null)await stream.DisposeAsync();
            logger.LogWarning("Native content unavailable {File} reason={Reason}",entry.Name,error.GetType().Name);
            return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        }
        catch
        {
            if(stream is not null)await stream.DisposeAsync();
            throw;
        }
    }
    private static uint[] BuildCrcTable()
    {
        var result=new uint[256];
        for(uint i=0;i<256;i++)
        {
            var crc=i;
            for(var bit=0;bit<8;bit++)crc=(crc&1)!=0?(crc>>1)^0xedb88320:crc>>1;
            result[i]=crc;
        }
        return result;
    }
}
