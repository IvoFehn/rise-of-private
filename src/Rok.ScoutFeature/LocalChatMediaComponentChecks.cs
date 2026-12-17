using System.Buffers.Binary;
using System.IO.Compression;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

// Pure components: no WebApplication, listener, database or original client is started.
public static class LocalChatMediaComponentChecks
{
    private sealed class MemoryStorage:IChatMediaStorage
    {
        public readonly Dictionary<string,ChatMediaAsset> Rows=[];
        public void SaveMedia(ChatMediaAsset asset)=>Rows.Add(asset.Token,asset with{Bytes=(byte[])asset.Bytes.Clone()});
        public ChatMediaAsset? FindMedia(string token)=>Rows.GetValueOrDefault(token);
    }
    private sealed record Issued(string Token,string Url,string Cdn,Dictionary<string,string> Fields);
    private static string Md5(byte[] bytes)=>Convert.ToHexString(MD5.HashData(bytes)).ToLowerInvariant();
    public static async Task Run()
    {
        var count=0;
        void Check(bool value,string why){if(!value)throw new InvalidDataException("Chat media check failed: "+why);Console.WriteLine("ok "+(++count)+" "+why);}
        var issuer=new LocalSdkCredentialIssuer(accountUid:"910001",playerId:1_000_001);
        Dictionary<string,string> Query(string file)=>new(){{"file",file},{"uid","1000001"},{"app_id",LocalSdkCredentialIssuer.AppId.ToString()},{"app_uid",issuer.Current.AppUid},{"app_token",issuer.Current.Token}};
        var storage=new MemoryStorage();var media=new LocalChatMedia(storage,q=>LocalChatMedia.Authenticate(q,issuer,c=>c.PlayerId));
        const long now=1000000;
        Issued Issue(string file)
        {
            var answer=media.Issue(Query(file),"https://127.0.0.1:14443",now);Check(answer.Status==200,"original GET upload_url succeeds without asset_type");
            using var json=JsonDocument.Parse(answer.Body);var data=json.RootElement.GetProperty("data");
            var url=data.GetProperty("url").GetString()!;var cdn=data.GetProperty("cdn").GetString()!;
            var fields=data.GetProperty("fields").EnumerateObject().ToDictionary(p=>p.Name,p=>p.Value.GetString()!);
            Check(json.RootElement.GetProperty("code").GetInt32()==0 && fields["OSSAccessKeyId"]=="local" && fields["success_action_status"]=="204","original Lilith OSS response fields");
            return new(url.Split('/')[^1],url,cdn,fields);
        }
        var amr="#!AMR\n"u8.ToArray().Concat(new byte[]{0x3c}).Concat(new byte[31]).ToArray();
        var voice=Md5(amr)+"_1.amr";
        var png=Png(1,1);var image=Md5(png)+"_1x1.png";
        var wide=Png(5000,1);var wideName=Md5(wide)+"_5000x1.png";
        var gif=Convert.FromBase64String("R0lGODlhAQABAIAAAAAAAP///ywAAAAAAQABAAACAUwAOw==");
        var gifName=Md5(gif)+"_1x1.gif";
        // Generated once from a real 1x1 RGB JPEG, not a header-only imitation.
        var jpeg=Convert.FromBase64String("/9j/4AAQSkZJRgABAQAAAQABAAD/2wBDAAgGBgcGBQgHBwcJCQgKDBQNDAsLDBkSEw8UHRofHh0aHBwgJC4nICIsIxwcKDcpLDAxNDQ0Hyc5PTgyPC4zNDL/2wBDAQkJCQwLDBgNDRgyIRwhMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjL/wAARCAABAAEDASIAAhEBAxEB/8QAHwAAAQUBAQEBAQEAAAAAAAAAAAECAwQFBgcICQoL/8QAtRAAAgEDAwIEAwUFBAQAAAF9AQIDAAQRBRIhMUEGE1FhByJxFDKBkaEII0KxwRVS0fAkM2JyggkKFhcYGRolJicoKSo0NTY3ODk6Q0RFRkdISUpTVFVWV1hZWmNkZWZnaGlqc3R1dnd4eXqDhIWGh4iJipKTlJWWl5iZmqKjpKWmp6ipqrKztLW2t7i5usLDxMXGx8jJytLT1NXW19jZ2uHi4+Tl5ufo6erx8vP09fb3+Pn6/8QAHwEAAwEBAQEBAQEBAQAAAAAAAAECAwQFBgcICQoL/8QAtREAAgECBAQDBAcFBAQAAQJ3AAECAxEEBSExBhJBUQdhcRMiMoEIFEKRobHBCSMzUvAVYnLRChYkNOEl8RcYGRomJygpKjU2Nzg5OkNERUZHSElKU1RVVldYWVpjZGVmZ2hpanN0dXZ3eHl6goOEhYaHiImKkpOUlZaXmJmaoqOkpaanqKmqsrO0tba3uLm6wsPExcbHyMnK0tPU1dbX2Nna4uPk5ebn6Onq8vP09fb3+Pn6/9oADAMBAAIRAxEAPwDx2iiiu04z/9k=");
        foreach(var (file,bytes,type) in new[]{(voice,amr,"audio/amr"),(image,png,"image/png"),(wideName,wide,"image/png"),(gifName,gif,"image/gif"),(Md5(jpeg)+"_1x1.jpg",jpeg,"image/jpeg")})
            Check(LocalChatMedia.ParseName(file) is {} parsed && LocalChatMedia.ValidateBytes(parsed,bytes)==type,"real format / MD5 / actual dimensions: "+type+" "+parsedSize(file));
        foreach(var file in new[]{"../"+voice,voice.ToUpperInvariant(),Md5(amr)+"_0.amr",Md5(amr)+"_61.amr",Md5(png)+"_0x1.png",Md5(png)+"_99999x99999.png",Md5(gif)+"_2049x2049.gif",Md5(png)+"_1x1.webp"})
            Check(LocalChatMedia.ParseName(file) is null,"invalid filename/budget rejected");
        Check(LocalChatMedia.ParseName(Md5(gif)+"_5000x1.gif") is not null,"GIF native gate rejects only when both dimensions exceed 2048");
        var wideGif=(byte[])gif.Clone();BinaryPrimitives.WriteUInt16LittleEndian(wideGif.AsSpan(6,2),5000);
        Check(LocalChatMedia.ValidateBytes(LocalChatMedia.ParseName(Md5(wideGif)+"_5000x1.gif")!,wideGif)=="image/gif","real GIF canvas may exceed 4096 on one axis");
        var brokenGif=(byte[])gif.Clone();brokenGif[27]=255;
        Check(LocalChatMedia.ValidateBytes(LocalChatMedia.ParseName(Md5(brokenGif)+"_1x1.gif")!,brokenGif) is null,"GIF frame cannot exceed its declared canvas");
        Check(!LocalChatMedia.LooksLikeChatFile(Md5(png)+".jpg") && LocalChatMedia.LooksLikeChatFile(image),"forum camerarender filename stays on existing route");
        Check(LocalChatMedia.ValidateBytes(LocalChatMedia.ParseName(Md5(png)+"_2x1.png")!,png) is null,"declared dimensions cannot replace actual dimensions");
        Check(LocalChatMedia.ValidateBytes(LocalChatMedia.ParseName(new string('0',32)+"_1x1.png")!,png) is null,"wrong MD5 rejected");
        Check(LocalChatMedia.ValidateBytes(LocalChatMedia.ParseName(Md5(png)+"_1x1.jpg")!,png) is null,"extension cannot replace magic");
        var broken=(byte[])png.Clone();broken[29]^=1;
        Check(LocalChatMedia.ValidateBytes(LocalChatMedia.ParseName(Md5(broken)+"_1x1.png")!,broken) is null,"PNG chunk CRC checked");
        var huge=new byte[LocalChatMedia.MaxBytes+1];
        Check(LocalChatMedia.ValidateBytes(LocalChatMedia.ParseName(Md5(huge)+"_1.amr")!,huge) is null,"original one MiB upload byte limit");
        var truncated=amr[..^1];Check(LocalChatMedia.ValidateBytes(LocalChatMedia.ParseName(Md5(truncated)+"_1.amr")!,truncated) is null,"truncated AMR frame rejected");
        foreach(var (key,value) in new[]{("app_token",new string('0',64)),("app_uid","other"),("app_id","1"),("uid","1000002")})
        {var q=Query(voice);q[key]=value;Check(media.Issue(q,"https://127.0.0.1:14443",now).Status==403,"forged credential or role rejected: "+key);}
        var selected=Query(voice);selected["uid"]="1000002";
        Check(LocalChatMedia.Authenticate(selected,issuer,_=>1_000_002)==2 && LocalChatMedia.Authenticate(Query(voice),issuer,_=>1_000_002) is null,"auth binds current selected role, not fixed credential role");
        Check(media.Issue(Query(voice),"https://outside.invalid",now).Status==400,"external upload origin rejected");
        var issued=Issue(voice);Check(issued.Url.StartsWith("https://127.0.0.1:14443/local-chat-media/oss/") && issued.Cdn==LocalChatMedia.DownloadUrl(issued.Token,voice),"local OSS upload and canonical loopback CDN");
        Check(media.Upload(issued.Token,voice,amr,new Dictionary<string,string>(),now)==400,"OSS fields bind issued file/token");
        Check(media.Upload(issued.Token,voice,truncated,issued.Fields,now)==400 && storage.Rows.Count==0,"invalid real upload writes no stored media");
        Check(media.Upload(issued.Token,voice,amr,issued.Fields,now)==204,"real bytes accepted with original OSS multipart contract");
        Check(media.Upload(issued.Token,voice,amr,issued.Fields,now)==404,"upload capability is one-shot");
        Check(media.Download(issued.Token,voice)?.Bytes.SequenceEqual(amr)==true,"download returns exact uploaded bytes");
        var restarted=new LocalChatMedia(storage,q=>1);
        Check(restarted.Download(issued.Token,voice)?.Bytes.SequenceEqual(amr)==true,"completed downloads use storage after service recreation (DB restart acceptance remains separate)");
        Check(LocalLgimServer.ContentAllowed(media,1,Lgim.ConvRoom,2,issued.Cdn),"uploaded owned voice allowed in room");
        Check(!LocalLgimServer.ContentAllowed(media,2,Lgim.ConvPeer,2,issued.Cdn),"another sender cannot inject owned upload");
        Check(!LocalLgimServer.ContentAllowed(null,1,Lgim.ConvPeer,2,issued.Cdn),"media feature absent preserves old rejection");
        foreach(var url in new[]{issued.Cdn.Replace("127.0.0.1","outside.invalid"),issued.Cdn.Replace("127.0.0.1","127.0.0.1:14480"),issued.Cdn+"?x=1",issued.Cdn+"#x",issued.Cdn.Replace("https://","http://"),"data:audio/amr;base64,AAAA"})
            Check(!media.CanSend(1,Lgim.ConvPeer,2,url),"foreign or altered content URL rejected");
        var uploadedImage=Issue(image);Check(media.Upload(uploadedImage.Token,image,png,uploadedImage.Fields,now)==204,"image persisted");
        Check(media.Download(uploadedImage.Token,image+"!medium")?.Bytes.SequenceEqual(png)==true,"original image preview suffix returns exact stored bytes");
        Check(media.Download(issued.Token,voice+"!medium") is null,"image preview suffix refused for voice");
        Check(media.Download(uploadedImage.Token,image+"!medium!medium") is null && media.Download(uploadedImage.Token,image+"!large") is null,"only one exact original preview suffix accepted");
        Check(!media.CanSend(1,Lgim.ConvPeer,3,uploadedImage.Cdn+"!medium"),"preview alias is download-only; LGIM send remains canonical");
        Check(LocalLgimServer.ContentAllowed(media,1,Lgim.ConvPeer,3,uploadedImage.Cdn) && LocalLgimServer.ContentAllowed(media,1,Lgim.ConvGroup,3,uploadedImage.Cdn),"owned uploaded image allowed peer/group");
        Check(!LocalLgimServer.ContentAllowed(media,1,Lgim.ConvRoom,3,uploadedImage.Cdn),"original image Room gate remains");
        Check(!media.CanSend(1,Lgim.ConvPeer,2,uploadedImage.Cdn),"message kind must match stored bytes");
        Check(LocalLgimServer.ContentAllowed(null,1,Lgim.ConvRoom,1,"hello") && LocalLgimServer.ContentAllowed(null,1,Lgim.ConvGroup,10,"{}") && !LocalLgimServer.ContentAllowed(media,1,Lgim.ConvPeer,99,"x"),"existing Text/Custom and unknown-type behavior unchanged");
        var expired=Issue(voice);Check(media.Upload(expired.Token,voice,amr,expired.Fields,now+LocalChatMedia.PendingMs+1)==404,"expired upload refused");
        await MultipartCheck(png,image,uploadedImage.Fields,LocalChatMedia.MaxBytes);
        Check(true,"existing multipart reader returns exact fields/name/bytes without listener");
        await MultipartCheck(new byte[2*1024*1024],"camera.jpg",uploadedImage.Fields,LocalForumSdk.MaxImageBytes);
        Check(true,"existing forum four MiB multipart allowance retained");
        try{await MultipartCheck(new byte[LocalChatMedia.MaxBytes+1],image,uploadedImage.Fields,LocalChatMedia.MaxBytes);Check(false,"over-limit multipart");}
        catch(InvalidDataException){Check(true,"chat multipart enforces one MiB even without Content-Length");}
        Console.WriteLine(JsonSerializer.Serialize(new{status="PASS",checks=count,revision=LocalChatMedia.Revision,database="not started; storage adapter only",listener="not started",nativeAcceptance=false}));
    }
    private static string parsedSize(string name)=>name[(name.IndexOf('_')+1)..];
    private static async Task MultipartCheck(byte[] bytes,string file,Dictionary<string,string> fields,int limit)
    {
        using var content=new MultipartFormDataContent("chat-media-component");foreach(var field in fields)content.Add(new StringContent(field.Value),field.Key);
        content.Add(new ByteArrayContent(bytes),"file",file);using var body=new MemoryStream();await content.CopyToAsync(body);body.Position=0;
        var read=await LocalForumSdk.ReadMultipart(content.Headers.ContentType!.ToString(),body,limit);
        if(read.FileName!=file || read.File is null || !read.File.SequenceEqual(bytes) || !fields.All(field=>read.Fields.GetValueOrDefault(field.Key)==field.Value))throw new InvalidDataException("multipart roundtrip");
    }
    private static byte[] Png(int width,int height)
    {
        using var result=new MemoryStream();result.Write(new byte[]{137,80,78,71,13,10,26,10});
        void Chunk(string type,byte[] bytes)
        {
            var data=Encoding.ASCII.GetBytes(type).Concat(bytes).ToArray();var n=new byte[4];BinaryPrimitives.WriteInt32BigEndian(n,bytes.Length);result.Write(n);result.Write(data);
            uint crc=0xffffffff;foreach(var b in data){crc^=b;for(var i=0;i<8;i++)crc=(crc&1)!=0?0xedb88320^(crc>>1):crc>>1;}BinaryPrimitives.WriteUInt32BigEndian(n,crc^0xffffffff);result.Write(n);
        }
        var header=new byte[13];BinaryPrimitives.WriteInt32BigEndian(header,width);BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4),height);header[8]=8;header[9]=6;Chunk("IHDR",header);
        using var compressed=new MemoryStream();using(var zip=new ZLibStream(compressed,CompressionLevel.SmallestSize,true))zip.Write(new byte[checked(height*(width*4+1))]);Chunk("IDAT",compressed.ToArray());Chunk("IEND",[]);return result.ToArray();
    }
}
