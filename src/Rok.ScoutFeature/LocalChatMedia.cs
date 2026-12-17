using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

// local-chat-media-v1: the original FAU/OSS contract, shared by native and web clients.
public sealed record ChatMediaName(string File,int Kind,string Md5,int Width,int Height,int Seconds);
public sealed record ChatMediaAsset(string Token,long Character,string File,int Kind,string ContentType,byte[] Bytes,long Created);
public interface IChatMediaStorage
{
    void SaveMedia(ChatMediaAsset asset);
    ChatMediaAsset? FindMedia(string token);
}

public sealed class LocalChatMedia(IChatMediaStorage storage,Func<IReadOnlyDictionary<string,string>,long?> authenticate)
{
    public const string Revision="local-chat-media-v1",Root="/local-chat-media";
    public const int MaxBytes=1024*1024,MaxPixels=16*1024*1024,MaxSeconds=60;
    public const long PendingMs=10*60*1000;
    private readonly object _gate=new();
    private readonly Dictionary<string,(long Character,ChatMediaName Name,long At)> _pending=new(StringComparer.Ordinal);
    public static bool LooksLikeChatFile(string file)=>Regex.IsMatch(file,"^[0-9a-f]{32}_.*\\.(amr|jpe?g|png|gif)$",RegexOptions.CultureInvariant);
    public static ChatMediaName? ParseName(string file)
    {
        var voice=Regex.Match(file,"^([0-9a-f]{32})_([1-9][0-9]{0,2})\\.amr$",RegexOptions.CultureInvariant);
        if(voice.Success && int.TryParse(voice.Groups[2].Value,out var seconds) && seconds<=MaxSeconds)
            return new(file,2,voice.Groups[1].Value,0,0,seconds);
        var image=Regex.Match(file,"^([0-9a-f]{32})_([1-9][0-9]{0,4})x([1-9][0-9]{0,4})\\.(jpe?g|png|gif)$",RegexOptions.CultureInvariant);
        if(!image.Success)return null;
        var w=int.Parse(image.Groups[2].Value,CultureInfo.InvariantCulture);var h=int.Parse(image.Groups[3].Value,CultureInfo.InvariantCulture);
        if((long)w*h>MaxPixels || image.Groups[4].Value=="gif" && w>2048 && h>2048)return null;
        return new(file,3,image.Groups[1].Value,w,h,0);
    }
    public static long? Authenticate(IReadOnlyDictionary<string,string> query,LocalSdkCredentialIssuer issuer,Func<LocalSdkCredentials,long> selectedPlayer)
    {
        if(!int.TryParse(query.GetValueOrDefault("app_id"),NumberStyles.None,CultureInfo.InvariantCulture,out var appId) ||
           !long.TryParse(query.GetValueOrDefault("uid"),NumberStyles.None,CultureInfo.InvariantCulture,out var uid) || uid<=1_000_000)return null;
        var account=new Dictionary<string,object?>{{"AppId",appId},{"AppUid",query.GetValueOrDefault("app_uid")},{"AppToken",query.GetValueOrDefault("app_token")}};
        if(!issuer.TryValidate(account,out var credential) || credential is null || !issuer.IsCurrent(credential) || credential.Revoked.IsCancellationRequested)return null;
        try{return selectedPlayer(credential)==uid?uid-1_000_000:null;}
        catch(UnauthorizedAccessException){return null;}
    }
    public (int Status,string Body) Issue(IReadOnlyDictionary<string,string> query,string uploadOrigin,long now)
    {
        if(authenticate(query) is not { } character)return(403,"");
        if(ParseName(query.GetValueOrDefault("file")??"") is not { } name)return(400,"");
        if(!Uri.TryCreate(uploadOrigin,UriKind.Absolute,out var origin) || origin.Scheme!="https" || origin.Host!="127.0.0.1" ||
           origin.AbsolutePath!="/" || origin.UserInfo.Length!=0 || origin.Query.Length!=0 || origin.Fragment.Length!=0)return(400,"");
        var token=Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        lock(_gate)
        {
            foreach(var old in _pending.Where(p=>now-p.Value.At>PendingMs).Select(p=>p.Key).ToArray())_pending.Remove(old);
            if(_pending.Count>=256)return(429,"");
            _pending.Add(token,(character,name,now));
        }
        var fields=new Dictionary<string,string>{{"OSSAccessKeyId","local"},{"policy","local"},{"Signature","local"},{"key",token+"/"+name.File},{"success_action_status","204"}};
        return(200,JsonSerializer.Serialize(new{code=0,msg="ok",data=new{url=origin.GetLeftPart(UriPartial.Authority)+Root+"/oss/"+token,cdn=DownloadUrl(token,name.File),fields}}));
    }
    public static string DownloadUrl(string token,string file)=>"https://127.0.0.1"+Root+"/file/"+token+"/"+file;
    public int Upload(string token,string? file,byte[]? bytes,IReadOnlyDictionary<string,string> fields,long now)
    {
        lock(_gate)
        {
            if(!_pending.TryGetValue(token,out var pending) || now<pending.At || now-pending.At>PendingMs)return 404;
            if(file!=pending.Name.File || fields.GetValueOrDefault("key")!=token+"/"+file || fields.GetValueOrDefault("OSSAccessKeyId")!="local" ||
               fields.GetValueOrDefault("policy")!="local" || fields.GetValueOrDefault("Signature")!="local" || fields.GetValueOrDefault("success_action_status")!="204")return 400;
            if(bytes is null || bytes.Length==0 || bytes.Length>MaxBytes)return 400;
            var type=ValidateBytes(pending.Name,bytes);if(type is null)return 400;
            storage.SaveMedia(new(token,pending.Character,pending.Name.File,pending.Name.Kind,type,bytes,now));
            _pending.Remove(token);return 204;
        }
    }
    public ChatMediaAsset? Download(string token,string file)
    {
        // Original chat preview requests append !medium. Our local CDN returns
        // the retained original image; it does not invent an OSS resize rule.
        var medium=file.EndsWith("!medium",StringComparison.Ordinal);
        if(medium)file=file[..^7];
        if(!Regex.IsMatch(token,"^[0-9a-f]{32}$",RegexOptions.CultureInvariant) || ParseName(file) is null)return null;
        var asset=storage.FindMedia(token);return asset?.File==file && (!medium || asset.Kind==3)?asset:null;
    }
    public bool CanSend(long character,int convType,int kind,string content)
    {
        if(kind is not (2 or 3) || kind==3 && convType==Lgim.ConvRoom || !Uri.TryCreate(content,UriKind.Absolute,out var uri) ||
           uri.Scheme!="https" || uri.Host!="127.0.0.1" || !uri.IsDefaultPort || uri.UserInfo.Length!=0 || uri.Query.Length!=0 || uri.Fragment.Length!=0)return false;
        var match=Regex.Match(uri.AbsolutePath,"^"+Root+"/file/([0-9a-f]{32})/([^/]+)$",RegexOptions.CultureInvariant);
        if(!match.Success || Download(match.Groups[1].Value,match.Groups[2].Value) is not { } asset)return false;
        return asset.Character==character && asset.Kind==kind && uri.AbsoluteUri==DownloadUrl(asset.Token,asset.File);
    }
    public static string? ValidateBytes(ChatMediaName name,byte[] bytes)
    {
        if(bytes.Length==0 || bytes.Length>MaxBytes || Convert.ToHexString(MD5.HashData(bytes)).ToLowerInvariant()!=name.Md5)return null;
        if(name.Kind==2)
        {
            if(!bytes.AsSpan().StartsWith("#!AMR\n"u8))return null;
            int[] lengths=[12,13,15,17,19,20,26,31,5,-1,-1,-1,-1,-1,-1,0];var at=6;var frames=0;
            while(at<bytes.Length){var header=bytes[at++];var size=lengths[(header>>3)&15];if((header&0x83)!=0 || size<0 || at+size>bytes.Length)return null;at+=size;frames++;}
            return frames is >0 and <=MaxSeconds*50?"audio/amr":null;
        }
        var extension=Path.GetExtension(name.File);
        if(extension==".png" && bytes.Length>=33 && bytes.AsSpan().StartsWith(new byte[]{137,80,78,71,13,10,26,10}) &&
           bytes.AsSpan(12,4).SequenceEqual("IHDR"u8) && BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(16,4))==name.Width &&
           BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(20,4))==name.Height && ValidPng(bytes))return "image/png";
        if(extension==".gif" && bytes.Length>=14 && (bytes.AsSpan(0,6).SequenceEqual("GIF87a"u8)||bytes.AsSpan(0,6).SequenceEqual("GIF89a"u8)) &&
           BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(6,2))==name.Width && BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(8,2))==name.Height && ValidGif(bytes,name.Width,name.Height))return "image/gif";
        if(extension is ".jpg" or ".jpeg" && bytes.Length>=4 && bytes[0]==255 && bytes[1]==216 && bytes[^2]==255 && bytes[^1]==217)
        {
            var at=2;
            while(at+4<=bytes.Length)
            {
                if(bytes[at++]!=255)return null;while(at<bytes.Length && bytes[at]==255)at++;if(at>=bytes.Length)return null;
                var marker=bytes[at++];if(marker is 0xd9 or 0xda)break;if(marker is >=0xd0 and <=0xd7 || marker==1)continue;
                if(at+2>bytes.Length)return null;var length=BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(at,2));if(length<2 || at+length>bytes.Length)return null;
                if(marker is 0xc0 or 0xc1 or 0xc2 or 0xc3 or 0xc5 or 0xc6 or 0xc7 or 0xc9 or 0xca or 0xcb or 0xcd or 0xce or 0xcf)
                    return length>=8 && BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(at+3,2))==name.Height && BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(at+5,2))==name.Width?"image/jpeg":null;
                at+=length;
            }
        }
        return null;
    }
    private static bool ValidPng(byte[] bytes)
    {
        var at=8;var data=false;
        while(at+12<=bytes.Length)
        {
            var n=BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(at,4));if(n>MaxBytes || at+12L+n>bytes.Length)return false;
            var length=(int)n;var chunk=bytes.AsSpan(at+4,length+4);uint crc=0xffffffff;
            foreach(var b in chunk){crc^=b;for(var i=0;i<8;i++)crc=(crc&1)!=0?0xedb88320^(crc>>1):crc>>1;}
            if((crc^0xffffffff)!=BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(at+8+length,4)))return false;
            if(chunk[..4].SequenceEqual("IDAT"u8))data|=length>0;
            at+=12+length;if(chunk[..4].SequenceEqual("IEND"u8))return length==0 && data && at==bytes.Length;
        }
        return false;
    }
    private static bool ValidGif(byte[] bytes,int width,int height)
    {
        var at=13+((bytes[10]&128)!=0?3*(1<<((bytes[10]&7)+1)):0);var image=false;
        bool Blocks()
        {
            while(at<bytes.Length){var length=bytes[at++];if(length==0)return true;if(at+length>bytes.Length)return false;at+=length;}return false;
        }
        while(at<bytes.Length)
        {
            var marker=bytes[at++];if(marker==0x3b)return image && at==bytes.Length;
            if(marker==0x21){if(at>=bytes.Length)return false;at++;if(!Blocks())return false;continue;}
            if(marker!=0x2c || at+9>bytes.Length)return false;
            var left=BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(at,2));var top=BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(at+2,2));
            var w=BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(at+4,2));var h=BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(at+6,2));
            if(w==0 || h==0 || left+w>width || top+h>height)return false;
            var packed=bytes[at+8];at+=9;if((packed&128)!=0)at+=3*(1<<((packed&7)+1));
            if(at>=bytes.Length || bytes[at] is <2 or >8)return false;at++;
            if(!Blocks())return false;image=true;
        }
        return false;
    }
    public void Map(WebApplication app)
    {
        app.MapPost(Root+"/oss/{token}",async (HttpContext c,string token)=>
        {
            if(!LocalSdkSideServices.IsLocalPeer(c.Connection.RemoteIpAddress))return Results.NotFound();
            if(c.Request.ContentLength is >MaxBytes+65536)return Results.StatusCode(413);
            try{var part=await LocalForumSdk.ReadMultipart(c.Request.ContentType,c.Request.Body,MaxBytes);return Results.StatusCode(Upload(token,part.FileName,part.File,part.Fields,DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));}
            catch(Exception error) when(error is IOException or InvalidDataException or InvalidOperationException){return Results.StatusCode(400);}
        });
        app.MapGet(Root+"/file/{token}/{file}",(HttpContext c,string token,string file)=>
        {
            if(!LocalSdkSideServices.IsLocalPeer(c.Connection.RemoteIpAddress) || Download(token,file) is not { } asset)return Results.NotFound();
            c.Response.Headers.CacheControl="private, no-store";return Results.Bytes(asset.Bytes,asset.ContentType);
        });
    }
}
