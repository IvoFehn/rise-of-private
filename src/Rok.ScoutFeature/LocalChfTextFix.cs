using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

// Own rule local-chf-text-v1 (docs/local-rules/scouts.md, "Korrektur über den Hotfix-Kanal"). Section "chfTextFix" of
// ROK_LOCAL_GAME_RULES:
//   {"enabled":true,"revision":"local-chf-text-v1","version":639065,"directory":"<dir>",
//    "files":[{"name":"chf.dat","source":"<client save/chf.dat>","crc32":"2236407714","size":"2836823"},{"name":"CHF_lc_scout.dat"}]}
// Delivers corrected client text through the client's own hotfix channel CHF, as the original server does:
// /get/urls Others.CHF.version = version (Addr, level, skipLocal, SingleFileTimeout unchanged). The client
// (DownLoadContent.ls protos 92-97/103, CHFDownLoadManager.ls protos 12-21, 1.1.12.20) downloads
// <CHF.Addr>chffileinfo.txt = {"version":"..","filelist":{name:{"crc32":"..","size":".."}}} when version is above
// SFListVersion (636900) and its stored CHF version, fetches every listed file whose local crc32 differs from
// <CHF.Addr><name> into save/CHF/, copies it to save/<name> and writes save/CHFInfo.txt itself. DoCHFFile (proto 96)
// replaces lc_<x>.dat by CHF_lc_<x>.dat. chf.dat (Lilith's hotfix package incl. CHF_CHFHead.ls) must stay listed.
// Absent or disabled: /get/urls is byte-identical to before and no CHF route exists.
public sealed record LocalChfFile(string Name,string Crc32,string Size,byte[]? Content,string? SourcePath);

public sealed class LocalChfTextFix
{
    public const string Revision="local-chf-text-v1";
    public const string FileInfoName="chffileinfo.txt";
    // GR_GameStates.SFListVersion of the installed 1.1.12.20 client: the client ignores CHF versions <= this.
    public const long ClientSfListVersion=636900;
    private static readonly Regex SafeName=new("^[A-Za-z0-9_][A-Za-z0-9_.-]{0,63}$",RegexOptions.CultureInvariant);

    // Static initialisers run in textual order: everything Load needs is declared before Current.
    private static readonly uint[] Table=Enumerable.Range(0,256).Select(i=>
    {
        var c=(uint)i;for(var bit=0;bit<8;bit++)c=(c&1)!=0?(c>>1)^0xedb88320u:c>>1;return c;
    }).ToArray();
    private static readonly JsonSerializerOptions Compact=new(){Encoder=JavaScriptEncoder.UnsafeRelaxedJsonEscaping};
    private static readonly JsonSerializerOptions Indented=new(){Encoder=JavaScriptEncoder.UnsafeRelaxedJsonEscaping,WriteIndented=true};

    public long Version {get;}
    public IReadOnlyList<LocalChfFile> Files {get;}
    public IReadOnlyList<string> Warnings {get;}
    private LocalChfTextFix(long version,IReadOnlyList<LocalChfFile> files,IReadOnlyList<string> warnings)
    {Version=version;Files=files;Warnings=warnings;}

    public static LocalChfTextFix? Current {get;}=Load(Environment.GetEnvironmentVariable("ROK_LOCAL_GAME_RULES"));

    public static LocalChfTextFix? Load(string? path)
    {
        if(string.IsNullOrWhiteSpace(path))return null;
        using var doc=JsonDocument.Parse(File.ReadAllBytes(path));
        return Parse(doc.RootElement,Path.GetDirectoryName(Path.GetFullPath(path))!);
    }

    // Relative "directory"/"source" paths resolve against baseDirectory (the rules file's folder).
    public static LocalChfTextFix? Parse(JsonElement root,string baseDirectory)
    {
        if(!root.TryGetProperty("chfTextFix",out var s) || !s.GetProperty("enabled").GetBoolean())return null;
        if(s.GetProperty("revision").GetString()!=Revision)throw new InvalidDataException("chfTextFix revision must be "+Revision);
        var version=s.GetProperty("version").GetInt64();
        if(version<=ClientSfListVersion || version>99_999_999)throw new InvalidDataException("chfTextFix.version must be above the client SFListVersion "+ClientSfListVersion);
        var directory=Path.GetFullPath(s.GetProperty("directory").GetString()??throw new InvalidDataException("chfTextFix.directory required"),baseDirectory);
        var files=new List<LocalChfFile>();
        var warnings=new List<string>();
        foreach(var f in s.GetProperty("files").EnumerateArray())
        {
            var name=f.GetProperty("name").GetString()??"";
            if(!SafeName.IsMatch(name) || name.Equals(FileInfoName,StringComparison.OrdinalIgnoreCase))throw new InvalidDataException("chfTextFix file name not allowed: "+name);
            if(files.Any(x=>x.Name.Equals(name,StringComparison.OrdinalIgnoreCase)))throw new InvalidDataException("chfTextFix file listed twice: "+name);
            var source=f.TryGetProperty("source",out var src) && src.GetString() is {Length:>0} sourceText
                ?Path.GetFullPath(sourceText,baseDirectory):Path.Combine(directory,name);
            string? crc=f.TryGetProperty("crc32",out var c)?c.GetString():null;
            string? size=f.TryGetProperty("size",out var z)?z.GetString():null;
            if(crc is not null && !uint.TryParse(crc,NumberStyles.None,CultureInfo.InvariantCulture,out _))throw new InvalidDataException("chfTextFix crc32 must be a decimal uint32: "+name);
            if(size is not null && !long.TryParse(size,NumberStyles.None,CultureInfo.InvariantCulture,out _))throw new InvalidDataException("chfTextFix size must be decimal: "+name);
            if(File.Exists(source))
            {
                // One immutable snapshot: the listed crc/size always describe exactly the served bytes.
                var content=File.ReadAllBytes(source);
                var actualCrc=Crc32(content).ToString(CultureInfo.InvariantCulture);
                var actualSize=content.LongLength.ToString(CultureInfo.InvariantCulture);
                if((crc is not null && crc!=actualCrc) || (size is not null && size!=actualSize))
                {
                    // local-lyceum-help-label-v1: the client overwrites its own save/chf.dat through this channel, so a
                    // source pointing there (older rules files) can change under a pinned crc/size. With both pinned, list
                    // exactly the configured values and serve nothing (a client that lacks that file already has a newer
                    // CHF version and never asks); with only one pinned, the configuration stays ambiguous: refuse.
                    if(crc is null || size is null)throw new InvalidDataException("chfTextFix file differs from its configured crc32/size: "+name);
                    files.Add(new(name,crc,size,null,null));
                    warnings.Add($"{name}: source {source} has crc32={actualCrc} size={actualSize}, configured {crc}/{size}: listed only (404)");
                    continue;
                }
                files.Add(new(name,actualCrc,actualSize,content,source));
            }
            else if(crc is not null && size is not null)files.Add(new(name,crc,size,null,null)); // listed only, served 404
            else throw new InvalidDataException("chfTextFix file missing and no crc32/size configured: "+name);
        }
        if(!files.Any(f=>f.Name=="chf.dat"))throw new InvalidDataException("chfTextFix must list chf.dat (the client's base hotfix package)");
        if(!files.Any(f=>f.Name.StartsWith("CHF_",StringComparison.Ordinal)))throw new InvalidDataException("chfTextFix lists no CHF_ text file");
        return new(version,files,warnings);
    }

    // Client crc (eng.crc32.crc32): reflected CRC-32 with register 0 and final complement = zlib.crc32(data, 0xffffffff).
    public static uint Crc32(ReadOnlySpan<byte> data)
    {
        uint crc=0;
        foreach(var b in data)crc=(crc>>8)^Table[(crc^b)&255];
        return ~crc;
    }

    // Returns the /get/urls fixture with Others.CHF.version replaced; everything else keeps its value.
    public string ApplyToUrls(string fixture)
    {
        var root=JsonNode.Parse(fixture)?.AsObject()??throw new InvalidDataException("/get/urls fixture is not an object");
        var others=JsonNode.Parse(root["Others"]?.GetValue<string>()??throw new InvalidDataException("/get/urls Others missing"))?.AsObject()
            ??throw new InvalidDataException("/get/urls Others is not an object");
        var chf=others["CHF"]?.AsObject()??throw new InvalidDataException("/get/urls Others.CHF missing");
        chf["version"]=Version;
        root["Others"]=others.ToJsonString(Compact);
        return root.ToJsonString(Indented);
    }

    // Path prefixes of CHF.Addr (comma separated, StartHelper.Split in CHFDownLoadManager proto 14).
    public static IReadOnlyList<string> AddrPrefixes(string fixture)
    {
        var root=JsonNode.Parse(fixture)!.AsObject();
        var others=JsonNode.Parse(root["Others"]!.GetValue<string>())!.AsObject();
        var addr=others["CHF"]?["Addr"]?.GetValue<string>()??throw new InvalidDataException("/get/urls Others.CHF.Addr missing");
        var prefixes=new List<string>();
        foreach(var part in addr.Split(',',StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries))
        {
            var path=new Uri(part,UriKind.Absolute).AbsolutePath;
            if(!path.EndsWith('/'))throw new InvalidDataException("CHF.Addr must end with '/'");
            if(!prefixes.Contains(path))prefixes.Add(path);
        }
        if(prefixes.Count==0)throw new InvalidDataException("CHF.Addr has no address");
        return prefixes;
    }

    public string FileInfoJson()
    {
        var list=new JsonObject();
        foreach(var f in Files)list[f.Name]=new JsonObject{["crc32"]=f.Crc32,["size"]=f.Size};
        return new JsonObject{["version"]=Version.ToString(CultureInfo.InvariantCulture),["filelist"]=list}.ToJsonString(Compact);
    }

    public string Describe()=>string.Join(',',Files.Select(f=>f.Name+":"+f.Crc32+":"+f.Size+":"+(f.Content is null?"listed-only":"served")));

    // Maps GET <prefix>chffileinfo.txt and GET <prefix><name> for every listed file with content. Nothing when fix is null.
    public static void Map(WebApplication app,LocalChfTextFix? fix,string fixture,ILogger logger)
    {
        if(fix is null)return;
        var info=Encoding.UTF8.GetBytes(fix.FileInfoJson());
        foreach(var prefix in AddrPrefixes(fixture))
        {
            app.MapGet(prefix+FileInfoName,(HttpContext context)=>
            {
                context.Response.Headers.CacheControl="no-store";
                logger.LogInformation("Served CHF file info {Revision} version={Version} files={Files}",Revision,fix.Version,fix.Files.Count);
                return Results.Bytes(info,"text/plain; charset=utf-8");
            });
            foreach(var file in fix.Files)
            {
                var entry=file;
                app.MapGet(prefix+entry.Name,(HttpContext context)=>
                {
                    context.Response.Headers.CacheControl="no-store";
                    if(entry.Content is null)
                    {
                        logger.LogWarning("CHF file {File} is listed but not available on this server",entry.Name);
                        return Results.NotFound();
                    }
                    logger.LogInformation("Served CHF file {File} crc32={Crc32} size={Size}",entry.Name,entry.Crc32,entry.Size);
                    return Results.Bytes(entry.Content,"application/octet-stream");
                });
            }
        }
    }
}
