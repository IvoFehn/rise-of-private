using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Net.Http.Headers;

// Own rule local-forum-sdk-v1 (docs/local-rules/city-design-community.md, section "Forum-SDK lokal"): test switch
// cityDesignCommunity.enableForumUpload. Makes the original "Upload" button of the city layout slots usable without Lilith services.
// Client path (Lua 1.1.12.20 + limpc.dll, read only):
//  - LoginAck.CommunityEnv non-empty -> LilithChatSDKHandler proto 59 -> LilithForumSDKHandler.InitEnv (proto 6): IsOpen; with
//    GameRoot_Channel "" (client log) IsOpenFunction is true; Win10 -> ForumLua.ForumConfig -> limpc ForumConfig:
//    GET <cfgcenter>/api/forum/env {env_id, role_id}; HTTP 200 -> code 0 and the body is parsed for access_type (int), game_server
//    (string) and url (string, the forum base). Then every 60 s ForumBadgeGet: POST <url>/api/v1/public/notifications
//    ({"result":true,...,"data":{"count"}} -> ForumLua proto 15 reads data.count); ForumBadgeClear -> <url>/api/v1/public/quick_login,
//    ForumClose -> <url>/api/v1/public/exit (both answered with success).
//  - Upload button (UIObjectCityEditorFormation proto 38) -> 8311 (LocalCityDesignService) -> 8335 + LimHelper.EncodeAndHandleImage
//    -> LIMGetEncodedImageResult -> LGIMHelper.GetUploadUrl(file,"camerarender"): GET https://app.lilithgame.com/fau/v1/upload_url
//    ?app_id&app_uid&app_token&region&env&game_id&uid&production&sdk_type&file (C# HTTP, LGIMHelperMisc proto 2). HTTP 200 + data.fields
//    with OSSAccessKeyId -> isLilith -> UploadCameraRender: the last path segment of data.cdn must equal the file name; multipart POST
//    (fields + part "file") to data.url, HTTP 204 = success (LimHelperMiscLua protos 19/21/23/24) -> EVENT_PLAYER_CITYSPACE_UPLOADED_SUCCESS
//    -> LilithForumSDKHandler.ShareCitySpace -> limpc ForumUrlGetV2 (no HTTP: <url> + "/new-post-user?..." + signed query) ->
//    ForumLua.WebView -> Utils.WebView -> on WIN10 UnityEngine.Application.OpenURL (OS default browser, outside the client process).
// Own rules: CommunityEnv "local-forum"; forum base https://127.0.0.1:<port of the asking client>/local-forum; badge count 0; an
// upload URL is only issued for a pending 8311 upload of the same player (uid = PlayerId) within 10 minutes (without uid: the most
// recent pending upload); the uploaded JPEG/PNG (<= 4 MB) becomes the design's cover (table local_city_design_covers) and is shown on
// the tiles as CoverUrl <share base>/local-forum/cover/<key>-<version>.jpg; any GET below /local-forum is a minimal local page.
public static class LocalForumSdk
{
    // v2: optional plain-HTTP forum base (cityDesignCommunity.forumHttpPort) and local community pages (new post, /origin, /notification).
    public const string Revision="local-forum-sdk-v2";
    public const string CommunityEnv="local-forum";
    public const string Root="/local-forum";
    public const string ConfigPath="/api/forum/env";
    public const string UploadUrlPath="/fau/v1/upload_url";
    public const string NotificationsPath=Root+"/api/v1/public/notifications";
    public const string QuickLoginPath=Root+"/api/v1/public/quick_login";
    public const string ExitPath=Root+"/api/v1/public/exit";
    public const int MaxImageBytes=4*1024*1024;
    public const long PendingWindowMs=10*60*1000L;
    public const string BadgeBody="{\"result\":true,\"code\":0,\"msg\":\"ok\",\"reason\":\"\",\"count\":0,\"data\":{\"count\":0}}";
    public const string SuccessBody="{\"result\":true,\"code\":0,\"msg\":\"ok\",\"reason\":\"\",\"success\":true,\"data\":{\"success\":true}}";
    public static bool Enabled=>LocalCityDesignService.Current is not null && LocalCityDesignService.Settings is {EnableForumUpload:true};
    public static string? CoverBase {get;set;} // share base (CHF origin, https://127.0.0.1): the client relocates 443 to its own port

    private static readonly object Gate=new();
    private static readonly Dictionary<long,(string Key,long AtMs)> Pending=[];
    private static readonly Dictionary<string,LocalForumUpload> Tokens=new(StringComparer.Ordinal);
    private static readonly HashSet<int> BadgePorts=[];

    public static void Reset(){lock(Gate){Pending.Clear();Tokens.Clear();BadgePorts.Clear();}}

    public static string Base(int port)=>"https://127.0.0.1"+(port is 443 or <= 0?"":":"+port.ToString(CultureInfo.InvariantCulture))+Root;
    // Plain-HTTP loopback port actually bound (0 = none). The forum base of the config answer: every forum page the PC client opens
    // (ForumUrlGet/ForumUrlGetV2 -> Utils.WebView -> Application.OpenURL) is <base><path>?|&<signed query>, so with this port the OS
    // browser gets http://127.0.0.1:<port>/local-forum/... (no certificate warning); limpc.dll's badge calls use the same base.
    public static int HttpPort {get;set;}
    public static string ForumUrl(int requestPort)=>HttpPort>0?"http://127.0.0.1:"+HttpPort.ToString(CultureInfo.InvariantCulture)+Root:Base(requestPort);
    public static int? TryReserveHttpPort(LocalCityDesignSettings? settings,Action<string> log)
    {
        HttpPort=0;
        if(settings is not {EnableForumUpload:true,ForumHttpPort:>0 and var port})return null;
        try{var probe=new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback,port);probe.Start();probe.Stop();}
        catch(System.Net.Sockets.SocketException)
        {log("Forum HTTP port "+port+" is in use: forum pages stay on the HTTPS base (certificate warning in an OS browser)");return null;}
        HttpPort=port;
        return port;
    }
    public static string ConfigBody(string forumUrl)=>JsonSerializer.Serialize(new Dictionary<string,object>
        {["code"]=0,["msg"]="ok",["access_type"]=0,["game_server"]="",["url"]=forumUrl});
    public static string? CoverUrl(LocalCityDesign design)=>
        Enabled && design.CoverMs is { } version && CoverBase is {Length:>0} b?b.TrimEnd('/')+Root+"/cover/"+design.Key+"-"+version.ToString(CultureInfo.InvariantCulture)+".jpg":null;

    // 8311 accepted: the client uploads the cover right after (CityBuildEditor proto 85/0).
    public static void NoteUpload(long character,string key,long nowMs,Action<string> log)
    {
        if(!Enabled)return;
        lock(Gate)Pending[character]=(key,nowMs);
        log("Forum upload pending: key "+key+" of character "+character+" (cover upload expected within 10 min)");
    }

    // GET /fau/v1/upload_url (LGIMHelperMisc proto 2). Status 200 with the Lilith OSS answer, otherwise 400/404 (old behaviour).
    public static (int Status,string Body,string Log) IssueUploadUrl(IReadOnlyDictionary<string,string> query,string uploadBase,long nowMs)
    {
        var file=query.GetValueOrDefault("file")??"";
        if(!Regex.IsMatch(file,"^[A-Za-z0-9._-]{1,128}$") || !Regex.IsMatch(file,"\\.(jpe?g|png)$",RegexOptions.IgnoreCase))
            return(400,"","Forum upload URL refused: file name \""+(file.Length<=64?file:file[..64])+"\"");
        long? asked=long.TryParse(query.GetValueOrDefault("uid"),NumberStyles.None,CultureInfo.InvariantCulture,out var uid) && uid>1_000_000?uid-1_000_000:null;
        LocalForumUpload upload;
        lock(Gate)
        {
            foreach(var old in Pending.Where(p=>nowMs-p.Value.AtMs>PendingWindowMs).Select(p=>p.Key).ToArray())Pending.Remove(old);
            long character;
            if(asked is { } c)
            {
                if(!Pending.ContainsKey(c))return(404,"","Forum upload URL refused: no pending city layout upload of character "+c+" (file "+file+")");
                character=c;
            }
            else if(Pending.Count>0)character=Pending.MaxBy(p=>p.Value.AtMs).Key;
            else return(404,"","Forum upload URL refused: no pending city layout upload (file "+file+", no uid)");
            var key=Pending[character].Key;Pending.Remove(character);
            upload=new(Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant(),character,key,file,nowMs);
            Tokens[upload.Token]=upload;
            while(Tokens.Count>256)Tokens.Remove(Tokens.Values.MinBy(t=>t.IssuedMs)!.Token);
        }
        var body=JsonSerializer.Serialize(new Dictionary<string,object>
        {
            ["code"]=0,["msg"]="ok",
            ["data"]=new Dictionary<string,object>
            {
                ["url"]=uploadBase+"/oss/"+upload.Token,["cdn"]=uploadBase+"/cover/"+upload.Token+"/"+file,
                ["fields"]=new Dictionary<string,object>{["OSSAccessKeyId"]="local",["policy"]="local",["Signature"]="local",
                    ["key"]=upload.Token+"/"+file,["success_action_status"]="204"}
            }
        });
        return(200,body,"Forum upload URL issued: token "+upload.Token+" for key "+upload.Key+" of character "+upload.Character+" (file "+file+
            (asked is null?", no uid: most recent pending upload":"")+")");
    }

    // POST <base>/oss/<token> (LimHelperMiscLua protos 23/24): the multipart part "file" becomes the cover; 204 = success.
    public static (int Status,string Log) StoreUpload(string token,string? fileName,byte[]? image,long nowMs)
    {
        LocalForumUpload? upload;
        lock(Gate)upload=Tokens.GetValueOrDefault(token);
        if(upload is null || nowMs-upload.IssuedMs>PendingWindowMs)return(404,"Forum image refused: unknown or expired token");
        if(image is null || image.Length==0 || image.Length>MaxImageBytes)return(400,"Forum image refused: "+(image?.Length??0)+" bytes for key "+upload.Key);
        var type=image.Length>=3 && image[0]==0xFF && image[1]==0xD8 && image[2]==0xFF?"image/jpeg":
                 image.Length>=4 && image[0]==0x89 && image[1]==0x50 && image[2]==0x4E && image[3]==0x47?"image/png":null;
        if(type is null)return(400,"Forum image refused: no JPEG/PNG data for key "+upload.Key);
        if(LocalCityDesignService.Current is not { } store || store.Find(upload.Key) is not { } design || design.Uploader!=upload.Character)
            return(404,"Forum image refused: design "+upload.Key+" of character "+upload.Character+" not found");
        var version=store.SetCover(upload.Key,upload.Character,fileName is {Length:>0 and <=128}?fileName:upload.FileName,type,image);
        var url=CoverUrl(store.Find(upload.Key)!)??"(no cover base)";
        return(204,"Forum image stored: key "+upload.Key+" of character "+upload.Character+" ("+image.Length+" bytes, "+type+", version "+version+") -> cover "+url);
    }

    public static LocalCityDesignCover? Cover(string? path)
    {
        if(LocalCityDesignService.Current is not { } store || path is null)return null;
        var tile=Regex.Match(path,"^([0-9a-f]{12})-[0-9]{1,19}\\.(jpg|png)$");
        if(tile.Success)return store.Cover(tile.Groups[1].Value);
        var own=Regex.Match(path,"^([0-9a-f]{32})/[A-Za-z0-9._-]{1,128}$");
        if(!own.Success)return null;
        string? key;
        lock(Gate)key=Tokens.GetValueOrDefault(own.Groups[1].Value)?.Key;
        return key is null?null:store.Cover(key);
    }

    // Multipart body of LimHelperLua.UploadToOss (boundary "------------------------limmultipartboundry"): fields + part "file".
    public static async Task<(string? FileName,byte[]? File,Dictionary<string,string> Fields)> ReadMultipart(string? contentType,Stream body,int maxBytes=MaxImageBytes)
    {
        var fields=new Dictionary<string,string>(StringComparer.Ordinal);
        if(!MediaTypeHeaderValue.TryParse(contentType,out var media) || !media.MediaType.Equals("multipart/form-data",StringComparison.OrdinalIgnoreCase))return(null,null,fields);
        var boundary=HeaderUtilities.RemoveQuotes(media.Boundary).Value;
        if(string.IsNullOrEmpty(boundary) || boundary.Length>70)return(null,null,fields);
        if(maxBytes is <1 or >MaxImageBytes)throw new ArgumentOutOfRangeException(nameof(maxBytes));
        var reader=new MultipartReader(boundary,body){BodyLengthLimit=maxBytes};
        string? name=null;byte[]? file=null;var total=0;var fieldBytes=0;
        while(await reader.ReadNextSectionAsync() is { } section)
        {
            if(!ContentDispositionHeaderValue.TryParse(section.ContentDisposition,out var disposition))continue;
            using var buffer=new MemoryStream();
            var chunk=new byte[8192];int read;
            while((read=await section.Body.ReadAsync(chunk))>0)
            {
                total+=read;if(total>maxBytes+65536 || buffer.Length+read>maxBytes)throw new InvalidDataException("Multipart byte limit");
                await buffer.WriteAsync(chunk.AsMemory(0,read));
            }
            var part=HeaderUtilities.RemoveQuotes(disposition.Name).Value??"";
            if(part=="file")
            {
                if(file is not null)throw new InvalidDataException("Duplicate multipart file");
                file=buffer.ToArray();name=HeaderUtilities.RemoveQuotes(disposition.FileName).Value;
            }
            else
            {
                fieldBytes+=checked((int)buffer.Length);
                if(fields.Count>=32 || fieldBytes>65536 || !fields.TryAdd(part,Encoding.UTF8.GetString(buffer.ToArray())))throw new InvalidDataException("Multipart fields limit or duplicate");
            }
        }
        return(name,file,fields);
    }

    // product_id of the ext_info the client puts on the "new post" page (LilithForumSDKHandler proto 27: base64 JSON
    // {share_content, share_images, share_tags, share_type 2, share_title, product_id, gameInfo}).
    public static string? ProductOf(string? extInfo)
    {
        if(string.IsNullOrEmpty(extInfo) || extInfo.Length>16384)return null;
        try
        {
            var json=Encoding.UTF8.GetString(Convert.FromBase64String(extInfo.Replace(' ','+').Replace('-','+').Replace('_','/')));
            using var doc=JsonDocument.Parse(json);
            return doc.RootElement.TryGetProperty("product_id",out var p)?p.ToString():null;
        }
        catch(Exception error) when(error is FormatException or JsonException){return null;}
    }

    private static string H(string? s)=>System.Net.WebUtility.HtmlEncode(s??"");
    private static string Tile(LocalCityDesign d)=>
        "<div style=\"display:inline-block;vertical-align:top;width:300px;margin:0 1em 1em 0\">"+
        (d.CoverMs is { } v?"<img alt=\"\" style=\"width:300px;border-radius:6px\" src=\""+Root+"/cover/"+d.Key+"-"+v.ToString(CultureInfo.InvariantCulture)+".jpg\">":
            "<div style=\"width:300px;height:170px;background:#ddd;border-radius:6px\"></div>")+
        "<div><b>"+H(d.Title)+"</b><br>von "+H(d.Name)+" &middot; Hitze "+d.Heat.ToString(CultureInfo.InvariantCulture)+"<br>ID <code>"+H(d.Key)+"</code></div></div>";

    // Local stand-ins for the forum pages the PC client opens in the OS browser: "new post" after an upload shows the uploaded layout,
    // every other page (community home "/origin", notification centre "/notification", ...) lists the local community layouts.
    public static string Page(string path,IReadOnlyDictionary<string,string>? query=null)
    {
        var body=new StringBuilder();
        var store=LocalCityDesignService.Current;
        var steps="<p>Im Spiel: Bau-Men&uuml; &rarr; Stadtgestaltung &rarr; Suchfeld: Name oder ID eingeben &rarr; Kachel antippen &rarr; &bdquo;Layout &uuml;bernehmen&ldquo;.</p>";
        if(path.StartsWith("/new-post-user",StringComparison.Ordinal))
        {
            var key=ProductOf(query?.GetValueOrDefault("ext_info"));
            var design=store?.Find(key);
            body.Append("<h1>Stadtentwurf hochgeladen</h1>");
            if(design is not null)body.Append("<p>Dein Entwurf ist jetzt in der Stadtgestaltung f&uuml;r alle Statthalter dieses Servers sichtbar.</p>").Append(Tile(design));
            else body.Append("<p>Der Entwurf wurde in der Stadtgestaltung ver&ouml;ffentlicht.</p>");
            body.Append(steps).Append("<p>Ein Forum gibt es auf diesem Server nicht &ndash; dieses Fenster kann geschlossen werden.</p>");
        }
        else
        {
            var list=store?.Search("",LocalCityDesignService.Settings?.MaxResults??50)??[];
            body.Append("<h1>Stadtentw&uuml;rfe der Community</h1><p>").Append(list.Count.ToString(CultureInfo.InvariantCulture))
                .Append(" Entw&uuml;rfe auf diesem Server (nach Hitze).</p>").Append(steps);
            foreach(var d in list)body.Append(Tile(d));
            if(list.Count==0)body.Append("<p>Noch keine Entw&uuml;rfe hochgeladen.</p>");
        }
        return "<!doctype html><html lang=\"de\"><head><meta charset=\"utf-8\"><title>Rise of Kingdoms &ndash; lokale Community</title></head>"+
            "<body style=\"font-family:sans-serif;margin:2em\">"+body+"<p><small>Lokaler Server, "+Revision+", "+H(path.Length<=60?path:path[..60])+
            "</small></p></body></html>";
    }

    public static void Map(WebApplication app,string fixture,LocalChatMedia? media=null)
    {
        if(!Enabled && media is null)return;
        media?.Map(app);
        app.MapGet(UploadUrlPath,(HttpContext c)=>
        {
            if(!LocalSdkSideServices.IsLocalPeer(c.Connection.RemoteIpAddress))return Results.NotFound();
            var query=c.Request.Query.ToDictionary(p=>p.Key,p=>p.Value.ToString(),StringComparer.Ordinal);
            if(media is not null && LocalChatMedia.LooksLikeChatFile(query.GetValueOrDefault("file")??""))
            {
                var answer=media.Issue(query,"https://127.0.0.1:"+c.Connection.LocalPort.ToString(CultureInfo.InvariantCulture),DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                c.Response.Headers.CacheControl="no-store";
                return answer.Status==200?Results.Text(answer.Body,"application/json"):Results.StatusCode(answer.Status);
            }
            if(!Enabled)return Results.NotFound();
            var (status,body,line)=IssueUploadUrl(query,Base(c.Connection.LocalPort),DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            app.Logger.LogInformation("{Message}",line);
            c.Response.Headers.CacheControl="no-store";return status==200?Results.Text(body,"application/json"):Results.StatusCode(status);
        });
        if(!Enabled)return;
        CoverBase=LocalShareService.BaseFromFixture(fixture);
        void Log(string message)=>app.Logger.LogInformation("{Message}",message);
        static bool Local(HttpContext c)=>LocalSdkSideServices.IsLocalPeer(c.Connection.RemoteIpAddress);
        static IResult Json(HttpContext c,string body){c.Response.Headers.CacheControl="no-store";return Results.Text(body,"application/json");}
        static string HostOf(HttpContext c)=>Regex.IsMatch(c.Request.Host.Host,"^[A-Za-z0-9.-]{1,80}$")?c.Request.Host.Host:"other";
        static long Now()=>DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        string[] methods=["GET","POST"];
        app.MapMethods(ConfigPath,methods,(HttpContext c)=>
        {
            if(!Local(c))return Results.NotFound();
            var url=ForumUrl(c.Connection.LocalPort);
            Log("Forum SDK config served ("+c.Request.Method+" "+HostOf(c)+"): access_type 0, url "+url);
            return Json(c,ConfigBody(url));
        });
        app.MapMethods(NotificationsPath,methods,(HttpContext c)=>
        {
            if(!Local(c))return Results.NotFound();
            bool first;lock(Gate)first=BadgePorts.Add(c.Connection.LocalPort);
            if(first)Log("Forum badge answered for port "+c.Connection.LocalPort+": count 0 (repeats every 60 s, logged once)");
            return Json(c,BadgeBody);
        });
        foreach(var (path,what) in new[]{(QuickLoginPath,"badge clear"),(ExitPath,"forum close")})
            app.MapMethods(path,methods,(HttpContext c)=>{if(!Local(c))return Results.NotFound();Log("Forum "+what+" answered: success");return Json(c,SuccessBody);});
        app.MapPost(Root+"/oss/{token}",async (HttpContext c,string token)=>
        {
            if(!Local(c) || !Regex.IsMatch(token,"^[0-9a-f]{32}$"))return Results.NotFound();
            if(c.Request.ContentLength is > (long)MaxImageBytes+65536){Log("Forum image refused: body of "+c.Request.ContentLength+" bytes");return Results.StatusCode(413);}
            (string? FileName,byte[]? File,Dictionary<string,string> Fields) part;
            try{part=await ReadMultipart(c.Request.ContentType,c.Request.Body);}
            catch(Exception error) when(error is IOException or InvalidDataException or InvalidOperationException)
            {Log("Forum image refused: multipart "+error.GetType().Name+" "+error.Message);return Results.StatusCode(400);}
            var (status,line)=StoreUpload(token,part.FileName,part.File,Now());
            Log(line);
            return Results.StatusCode(status);
        });
        app.MapGet(Root+"/cover/{**path}",(HttpContext c,string? path)=>
        {
            if(!Local(c) || Cover(path) is not { } cover){Log("Forum cover not found: "+(path is {Length:<=80}?path:"(invalid)"));return Results.NotFound();}
            c.Response.Headers.CacheControl="no-store";
            Log("Forum cover served: key "+cover.Key+" ("+cover.Image.Length+" bytes)");
            return Results.Bytes(cover.Image,cover.ContentType);
        });
        app.MapGet(Root+"/{**rest}",(HttpContext c,string? rest)=>
        {
            if(!Local(c))return Results.NotFound();
            var query=c.Request.Query.ToDictionary(p=>p.Key,p=>p.Value.ToString(),StringComparer.Ordinal);
            var page="/"+(rest??"");
            var product=page.StartsWith("/new-post-user",StringComparison.Ordinal)?ProductOf(query.GetValueOrDefault("ext_info")):null;
            Log("Forum page served ("+(c.Request.IsHttps?"https":"http")+" port "+c.Connection.LocalPort+"): "+(page.Length<=40?page:page[..40])+
                (product is null?"":" for key "+(LocalCityDesignStore.ValidKey(product)?product:"(invalid)")));
            c.Response.Headers.CacheControl="no-store";
            return Results.Text(Page(page,query),"text/html; charset=utf-8");
        });
        // The plain-HTTP listener serves only the forum routes.
        app.Use(async (c,next)=>
        {
            if(HttpPort>0 && c.Connection.LocalPort==HttpPort && !c.Request.Path.StartsWithSegments(Root)){c.Response.StatusCode=404;return;}
            await next();
        });
        Log("Forum SDK emulation "+Revision+" active: CommunityEnv \""+CommunityEnv+"\", forum base "+
            (HttpPort>0?"http://127.0.0.1:"+HttpPort+Root:"https://127.0.0.1:<client port>"+Root)+", cover base "+(CoverBase??"(none: no cover URLs)"));
    }
}

public sealed record LocalForumUpload(string Token,long Character,string Key,string FileName,long IssuedMs);

// ApiLoginAck.CommunityEnv "" -> "local-forum" while local-forum-sdk-v1 is on (LilithForumSDKHandler.InitEnv makes IsOpen true).
public sealed class LocalForumSdkWire(VersionedProtocolAdapter protocol,Action<string>? log=null)
{
    public byte[] Prepare(byte[] bytes)
    {
        if(!LocalForumSdk.Enabled || bytes.Length==0)return bytes;
        var frames=new List<(VersionedProtocolAdapter.GatewayFrame Frame,int Offset,int Length)>();
        try
        {
            var at=0;
            while(at<bytes.Length)
            {
                if(!protocol.TryDecodeFrame(bytes.AsSpan(at),out var frame,out var consumed) || frame is null || consumed<=0)return bytes;
                frames.Add((frame,at,consumed));at+=consumed;
            }
        }
        catch(Exception error) when(error is InvalidDataException or KeyNotFoundException or FormatException){return bytes;}
        if(!frames.Any(x=>x.Frame.ApiName=="ApiLoginAck"))return bytes;
        using var output=new MemoryStream();
        foreach(var (frame,offset,length) in frames)
        {
            var original=bytes.AsSpan(offset,length);
            output.Write(frame.ApiName=="ApiLoginAck"?Patch(frame,original)??original.ToArray():original.ToArray());
        }
        return output.ToArray();
    }
    private byte[]? Patch(VersionedProtocolAdapter.GatewayFrame frame,ReadOnlySpan<byte> original)
    {
        if(frame.Fields is null || frame.ApiName is null)return null;
        var fields=frame.Fields.ToDictionary(p=>p.Key,p=>p.Value);
        if(fields.GetValueOrDefault("CommunityEnv") is string {Length:>0})return null;
        // Only an exactly reproducible reply is rewritten; no unknown field can be lost.
        if(!protocol.Frame(frame.ApiName,fields).AsSpan().SequenceEqual(original))return null;
        fields["CommunityEnv"]=LocalForumSdk.CommunityEnv;
        log?.Invoke("Forum SDK: LoginAck.CommunityEnv set to \""+LocalForumSdk.CommunityEnv+"\" (local-forum-sdk-v1, upload button visible)");
        return protocol.Frame(frame.ApiName,fields);
    }
}
