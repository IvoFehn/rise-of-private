using System.Globalization;
using System.IO.Compression;

// Protocol side of local-mail-v1 (client 1.1.12.20, MailHandler/MailData/NetCallbacks):
// MailEntity.Timestamp is microseconds; Body is the raw pseudo-API payload
// (MailPlayer 9000, MailRss 9001, MailSys 9002) unless Tag=1, in which case the
// client calls zlib_uncompress(Body, OriLen). Requests sent without an expected
// Ack name are resolved through ApiCommAck.Api.
public sealed class LocalMailWire(VersionedProtocolAdapter protocol,LocalMailStore store)
{
    private static readonly HashSet<int> Apis=[7900,7902,7903,7904,7907,7913,7914,7917,7920,7924,7926,7933,7935,7938,8021];
    public sealed record Reply(byte[] Bytes,long? LiveWatermark=null);
    public static bool Handles(int apiId)=>Apis.Contains(apiId);
    public LocalMailStore Store=>store;

    public byte[] Ack(int api,int code)=>protocol.Frame("ApiCommAck",new Dictionary<string,object?>{["Api"]=api,["Code"]=code});

    // ApiMailLoginNtf drives MailHandler.SetServerInfo -> Load; without it the
    // original client never fetches mail. Contacts lift the client-side
    // Hall-7 send gate (MailHandler.SendMailCondition) for those players only.
    public byte[] Login(long character)
    {
        var bytes=protocol.Frame("ApiMailLoginNtf",new Dictionary<string,object?>{
            ["LastLoginUdid"]=store.Rules.LastLoginUdid,["CheckClearValue"]=store.Rules.CheckClearValue});
        var contacts=store.Contacts(character);
        return contacts.Length==0?bytes:bytes.Concat(protocol.Frame("ApiMailPlayerRecvNtf",new Dictionary<string,object?>{["PlayerIds"]=contacts})).ToArray();
    }

    public byte[] Push(LocalMailEvent e)
    {
        var bytes=protocol.Frame("ApiMailNtf",new Dictionary<string,object?>{["mail"]=Entity(e.Mail)});
        if(e.Mail.Box=="Inbox" && e.Mail.Type=="Player" && e.SenderCharacter is long sender)
            bytes=bytes.Concat(protocol.Frame("ApiMailPlayerRecvNtf",new Dictionary<string,object?>{["PlayerIds"]=new[]{LocalMailStore.PlayerId(sender)}})).ToArray();
        return bytes;
    }

    public Reply Handle(VersionedProtocolAdapter.GatewayFrame frame,long character)
    {
        var f=frame.Fields??new Dictionary<string,object?>();
        switch(frame.ApiId)
        {
            case 7900:
            case 7920:
            {
                var page=store.Page(character,Str(f,"Box"),Long(f,"FromTimeStamp"),(int)Long(f,"Cnt"));
                var mails=page.Mails.Select(m=>(object)Entity(m)).ToArray();
                var bytes=frame.ApiId==7900
                    ?protocol.Frame("ApiMailGetAck",new Dictionary<string,object?>{["Mails"]=mails,["LeftCount"]=page.LeftCount})
                    :protocol.Frame("ApiMailsNtf",new Dictionary<string,object?>{["mails"]=mails,["LeftCount"]=page.LeftCount}).Concat(Ack(7920,LocalMailStore.Ok)).ToArray();
                return new(bytes,page.LeftCount==0?page.OutboxWatermark:null);
            }
            case 7926:
            {
                var (add,deleted)=store.Check(character,Str(f,"Box"),Long(f,"FromTimeStamp"),Long(f,"EndTimeStamp"),Strings(f,"Ids"));
                return new(protocol.Frame("ApiMailCheckAck",new Dictionary<string,object?>{
                    ["AddMails"]=add.Select(m=>(object)Entity(m)).ToArray(),["DelIds"]=deleted}));
            }
            case 7902:return new(Ack(7902,store.Delete(character,Strings(f,"Ids"))));
            case 7903:return new(Ack(7903,store.ChangeStatus(character,Strings(f,"Ids"),(int)Long(f,"Status"))));
            case 7904:return new(Ack(7904,store.ChangeBox(character,Strings(f,"Ids"),Str(f,"Box")??"")));
            case 7913:return new(Ack(7913,store.RecoverBox(character,Strings(f,"Ids"))));
            case 7917:return new(Ack(7917,store.SetAddition(character,Strings(f,"Ids"),f.GetValueOrDefault("Data") as byte[]??[])));
            case 7907:
            case 7924:
            {
                if(f.GetValueOrDefault("Body") is not byte[] body)return new(Ack(frame.ApiId,LocalMailStore.BadParam));
                var players=(f.GetValueOrDefault("RcvPlayerList") as List<object?>)?.Select(v=>Convert.ToInt64(v,CultureInfo.InvariantCulture)).ToArray()??[];
                var sent=store.SendPlayerMail(character,Str(f,"Receiver")??"",players,Str(f,"Title")??"",body,
                    Str(f,"ReceiverInfo")??"",f.GetValueOrDefault("IsReply") is true);
                return new(Ack(frame.ApiId,sent.Code));
            }
            case 7933:
                // Block list is not part of local-mail-v1; explicit local denial.
                return new(protocol.Frame("ApiMailBanPlayerAck",new Dictionary<string,object?>{["Code"]=LocalMailStore.Forbidden,["PlayerBanInfo"]=Array.Empty<object>()}));
            case 7935:
                return new(protocol.Frame("ApiMailBanPlayerListAck",new Dictionary<string,object?>{["Code"]=LocalMailStore.Ok,["PlayerBanInfo"]=Array.Empty<object>()}));
            case 7938:
                // No auto-claim attachments exist in local-mail-v1.
                return new(protocol.Frame("ApiMailAutoGetAttatchmentIdsNtf",new Dictionary<string,object?>{["Ids"]=Array.Empty<string>()})
                    .Concat(Ack(7938,LocalMailStore.Ok)).ToArray());
            case 8021:
            {
                var found=store.FindCharacter(Str(f,"Name")??"");
                if(found is null)return new(Ack(8021,LocalMailStore.PlayerNotExist));
                return new(protocol.Frame("ApiFindPlayerByNameAck",new Dictionary<string,object?>{["Player"]=PlayerBasic(found)}));
            }
            default:throw new InvalidDataException("Mail API is handled by the claim path");
        }
    }

    // API7914: the socket composes resources, item deliveries and this Ack.
    public LocalMailClaim? Claim(VersionedProtocolAdapter.GatewayFrame frame,long account,long character,string key)
    {
        var ids=Strings(frame.Fields??new Dictionary<string,object?>(),"Ids");
        return ids.Count==0?null:store.ClaimAttachments(account,character,ids,key);
    }
    public byte[] Resources(LocalMailClaim claim)=>claim.Resources.Length==0?[]:
        protocol.Frame("ApiResourceNtf",new Dictionary<string,object?>{["Res"]=claim.Resources.OrderBy(r=>r.Type)
            .Select(r=>(object)new Dictionary<string,object?>{["Type"]=r.Type,["Value"]=r.After}).ToArray()});

    // Report bodies for other features (gathering reports use MailRss 9001).
    public byte[] RssReportBody(int resType,double value,int level,long time,float x,float y)=>protocol.Encode("MailRss",new Dictionary<string,object?>{
        ["ResType"]=resType,["ResValue"]=value,["Level"]=level,["Time"]=time,
        ["Pos"]=new Dictionary<string,object?>{["X"]=x,["Y"]=y}});
    public byte[] PlayerBody(string content)=>protocol.Encode("MailPlayer",new Dictionary<string,object?>{["Content"]=System.Text.Encoding.UTF8.GetBytes(content)});

    public Dictionary<string,object?> Entity(LocalMailEntity m)
    {
        var body=store.BodyRepair is { } repair?repair(m.Type,m.Body):m.Body;int? oriLen=null,tag=null;
        if(store.Rules.CompressBodiesAboveBytes>0 && body.Length>store.Rules.CompressBodiesAboveBytes)
        {
            using var output=new MemoryStream();
            using(var z=new ZLibStream(output,CompressionLevel.Optimal,true))z.Write(body);
            oriLen=body.Length;tag=1;body=output.ToArray();
        }
        var id=m.Id.ToString(CultureInfo.InvariantCulture);
        return new()
        {
            ["MailId"]=id,["Sender"]=m.Sender,["SenderInfo"]=store.RepairAvatar(m.SenderInfo,"SenderId"),["Receiver"]=m.Receiver,["Title"]=m.Title,
            ["Body"]=body,["Status"]=m.Status,["Box"]=m.Box,["Type"]=m.Type,["Timestamp"]=m.TimestampUs,
            ["ReceiverInfo"]=store.RepairAvatar(m.ReceiverInfo,"ReceiverId"),["Scene"]=0,["ServerId"]=1,
            ["Attachments"]=m.Attachments.Select(a=>(object)new Dictionary<string,object?>
            {
                ["Id"]=a.Id,["Status"]=a.Claimed?1:0,["GameAction"]="local-mail",["MailId"]=id,
                ["Data"]=a.Loot.Select(l=>(object)new Dictionary<string,object?>{["Type"]=l.Type,["SubType"]=l.SubType,["Value"]=l.Value}).ToArray()
            }).ToArray(),
            ["PrevBox"]=m.PrevBox,["Addtion"]=m.Addition,["OriLen"]=oriLen,["Tag"]=tag
        };
    }
    private static Dictionary<string,object?> PlayerBasic(LocalMailCharacter c)=>new()
    {
        ["PlayerId"]=LocalMailStore.PlayerId(c.Id),["Name"]=c.Name,["Avatar"]=c.Avatar,["ServerId"]=1,["Power"]=c.Power,
        ["TownCenterLevel"]=c.CityLevel,["AllianceName"]="",["AllianceAbbr"]=""
    };
    private static string? Str(IReadOnlyDictionary<string,object?> f,string name)=>f.GetValueOrDefault(name) as string;
    private static long Long(IReadOnlyDictionary<string,object?> f,string name)=>f.GetValueOrDefault(name) is { } v and not string?Convert.ToInt64(v,CultureInfo.InvariantCulture):0;
    private static List<string> Strings(IReadOnlyDictionary<string,object?> f,string name)=>
        (f.GetValueOrDefault(name) as List<object?>)?.OfType<string>().ToList()??[];
}
