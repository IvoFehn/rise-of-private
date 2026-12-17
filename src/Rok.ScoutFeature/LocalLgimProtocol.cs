using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

// LGIM chat transport of client 1.1.12.20 (docs/specs/lgim-chat-findings.md).
// Frame = 16-byte header + payload, read from lgim.dll (LGIMSocketSend/-Update) and
// EngineDll eng.LgimSocket: bytes 0..3 "WHMP", byte 4 high nibble 3 (sent by the
// client) and low nibble 1 = zlib payload, bytes 12..15 payload length big endian
// (EngineDll limit 8 MiB). Payload = protobuf PBIMPack (ls.dat:lgim_message_binary.ls).
public static class LgimFrame
{
    public const int HeaderSize=16;
    public const int ClientLimit=1<<20;
    private static readonly byte[] Magic="WHMP"u8.ToArray();

    public static byte[] Encode(ReadOnlySpan<byte> payload)
    {
        var frame=new byte[HeaderSize+payload.Length];
        Magic.CopyTo(frame,0);frame[4]=0x30;
        BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(12),payload.Length);
        payload.CopyTo(frame.AsSpan(HeaderSize));
        return frame;
    }

    // Header -> (compressed, payload length); invalid magic or size throws.
    public static (bool Compressed,int Length) Header(ReadOnlySpan<byte> header,int limit=ClientLimit)
    {
        if(header.Length<HeaderSize || !header[..4].SequenceEqual(Magic))throw new InvalidDataException("LGIM frame lacks WHMP magic");
        var length=BinaryPrimitives.ReadInt32BigEndian(header[12..]);
        if(length<0 || length>limit)throw new InvalidDataException("LGIM frame length out of range");
        return((header[4]&0x0f)==1,length);
    }

    public static byte[] Payload(bool compressed,byte[] body)
    {
        if(!compressed)return body;
        using var input=new ZLibStream(new MemoryStream(body),CompressionMode.Decompress);using var output=new MemoryStream();
        var buffer=new byte[8192];int n;
        while((n=input.Read(buffer))>0){output.Write(buffer,0,n);if(output.Length>ClientLimit)throw new InvalidDataException("LGIM payload too large");}
        return output.ToArray();
    }

    public static async Task<byte[]?> ReadAsync(Stream stream,CancellationToken token)
    {
        var header=new byte[HeaderSize];
        if(!await Fill(stream,header,token))return null;
        var (compressed,length)=Header(header);
        var body=new byte[length];
        if(length>0 && !await Fill(stream,body,token))throw new EndOfStreamException("Truncated LGIM frame");
        return Payload(compressed,body);
    }
    private static async Task<bool> Fill(Stream stream,byte[] buffer,CancellationToken token)
    {
        var at=0;
        while(at<buffer.Length)
        {
            var n=await stream.ReadAsync(buffer.AsMemory(at),token);
            if(n==0){if(at==0)return false;throw new EndOfStreamException("Truncated LGIM frame");}
            at+=n;
        }
        return true;
    }
}

// Minimal protobuf reader/writer for the PBIMPack subset this server uses.
public sealed class Pb
{
    public readonly record struct Field(int Number,int Wire,ulong Varint,ReadOnlyMemory<byte> Bytes);
    private readonly List<Field> _fields;
    private Pb(List<Field> fields)=>_fields=fields;

    public static Pb Parse(ReadOnlyMemory<byte> data)
    {
        var fields=new List<Field>();var span=data.Span;var at=0;
        while(at<span.Length)
        {
            var key=ReadVarint(span,ref at);var number=(int)(key>>3);var wire=(int)(key&7);
            if(number<=0)throw new InvalidDataException("Invalid protobuf field");
            switch(wire)
            {
                case 0:fields.Add(new(number,0,ReadVarint(span,ref at),default));break;
                case 1:Need(span,at,8);fields.Add(new(number,1,BinaryPrimitives.ReadUInt64LittleEndian(span[at..]),default));at+=8;break;
                case 5:Need(span,at,4);fields.Add(new(number,5,BinaryPrimitives.ReadUInt32LittleEndian(span[at..]),default));at+=4;break;
                case 2:
                {
                    var length=ReadVarint(span,ref at);if(length>(ulong)(span.Length-at))throw new InvalidDataException("Truncated protobuf field");
                    fields.Add(new(number,2,0,data.Slice(at,(int)length)));at+=(int)length;break;
                }
                default:throw new InvalidDataException("Unsupported protobuf wire type");
            }
        }
        return new(fields);
    }
    private static void Need(ReadOnlySpan<byte> span,int at,int n){if(span.Length-at<n)throw new InvalidDataException("Truncated protobuf field");}
    private static ulong ReadVarint(ReadOnlySpan<byte> span,ref int at)
    {
        ulong value=0;
        for(var shift=0;shift<70;shift+=7)
        {
            if(at>=span.Length)throw new InvalidDataException("Truncated protobuf varint");
            var b=span[at++];value|=(ulong)(b&0x7f)<<shift;if((b&0x80)==0)return value;
        }
        throw new InvalidDataException("Protobuf varint too long");
    }

    public long Long(int number)=>_fields.LastOrDefault(f=>f.Number==number && f.Wire==0) is {Number:>0} f?(long)f.Varint:0;
    public int Int(int number)=>unchecked((int)Long(number));
    public bool Bool(int number)=>Long(number)!=0;
    public bool Has(int number)=>_fields.Any(f=>f.Number==number);
    public string String(int number)=>_fields.LastOrDefault(f=>f.Number==number && f.Wire==2) is {Number:>0} f?Encoding.UTF8.GetString(f.Bytes.Span):"";
    public Pb? Message(int number)=>_fields.LastOrDefault(f=>f.Number==number && f.Wire==2) is {Number:>0} f?Parse(f.Bytes):null;
    public string[] Strings(int number)=>_fields.Where(f=>f.Number==number && f.Wire==2).Select(f=>Encoding.UTF8.GetString(f.Bytes.Span)).ToArray();
    public IEnumerable<Pb> Messages(int number)=>_fields.Where(f=>f.Number==number && f.Wire==2).Select(f=>Parse(f.Bytes));
    // Repeated scalars: proto3 packed (starwing default) and unpacked are both accepted.
    public IEnumerable<long> Longs(int number)
    {
        foreach(var f in _fields.Where(f=>f.Number==number))
        {
            if(f.Wire==0){yield return (long)f.Varint;continue;}
            if(f.Wire!=2)continue;
            var at=0;var bytes=f.Bytes.ToArray();
            while(at<bytes.Length)yield return (long)ReadVarint(bytes,ref at);
        }
    }
}

public sealed class PbWriter
{
    private readonly MemoryStream _stream=new();
    public byte[] ToArray()=>_stream.ToArray();
    private void Varint(ulong value){while(value>=0x80){_stream.WriteByte((byte)(value|0x80));value>>=7;}_stream.WriteByte((byte)value);}
    private void Key(int number,int wire)=>Varint((ulong)number<<3|(uint)wire);
    // Proto3: default values are omitted, as the original encoder does.
    public PbWriter Long(int number,long value){if(value!=0){Key(number,0);Varint(unchecked((ulong)value));}return this;}
    public PbWriter Bool(int number,bool value){if(value){Key(number,0);Varint(1);}return this;}
    public PbWriter String(int number,string? value)
    {
        if(string.IsNullOrEmpty(value))return this;
        var bytes=Encoding.UTF8.GetBytes(value);Key(number,2);Varint((ulong)bytes.Length);_stream.Write(bytes);return this;
    }
    // Repeated string element: written even when empty (keeps the element count/order).
    public PbWriter Repeated(int number,string? value)=>Bytes(number,Encoding.UTF8.GetBytes(value??""));
    public PbWriter Bytes(int number,byte[] bytes){Key(number,2);Varint((ulong)bytes.Length);_stream.Write(bytes);return this;}
    // Embedded messages are always written (an empty message still marks presence).
    public PbWriter Message(int number,Action<PbWriter> body){var inner=new PbWriter();body(inner);return Bytes(number,inner.ToArray());}
    public PbWriter Packed(int number,IEnumerable<long> values)
    {
        var inner=new PbWriter();foreach(var v in values)inner.Varint(unchecked((ulong)v));
        var bytes=inner.ToArray();return bytes.Length==0?this:Bytes(number,bytes);
    }
}

// PBIMPack field numbers and IMPackType values of lgim_message_binary.ls
// (checked against the original descriptor by scripts/lgim_test_client.py).
public static class Lgim
{
    public const int ErrorResp=1,Login=2,LoginResp=3,PullConvs=4,PullConvsResp=5,Heartbeat=6,HeartbeatResp=7,Logoff=8,
        SendMessage=9,SendMessageResp=10,PullMessage=11,PullMessageResp=12,MarkRead=14,MarkReadResp=15,Echo=16,EchoResp=17,
        PullUsers=18,PullUsersResp=19,ChatMessagePush=101,ChatMessagePushAck=102,KickUserPush=105,ConvUpdatePush=106,
        // local-lgim-v2: block list, translation (off = original text), language channels
        BlacksGet=52,BlacksGetResp=53,BlackAdd=54,BlackAddResp=55,BlackRemove=56,BlackRemoveResp=57,BlackExists=58,BlackExistsResp=59,
        RelationUpdatePush=103,Translate=142,TranslateResp=143,BulkTranslate=185,BulkTranslateResp=186,
        LanguageChannelsGet=170,LanguageChannelsGetResp=171,LanguageChannelSwitch=172,LanguageChannelJoin=174,LanguageChannelQuit=176,
        ConvDiscard=62,ConvSetHide=64,ConvSetMute=66,ConvSetPinned=68,ConvSetAutoTranslate=80,
        ChannelCreate=20,ChannelQuit=22,ChannelDestroy=24,ChannelGet=26,ChannelSet=28,ChannelMembersAdd=34,ChannelMembersRemove=36,ChannelDismiss=164;
    // PBIMPack fields
    public const int FType=1,FClientInfo=2,FResult=3,FLogin=5,FLoginResp=6,FHeartbeat=7,FHeartbeatResp=8,FSendMsg=9,FSendMsgResp=10,
        FPull=11,FPullResp=12,FPush=13,FPushAck=14,FMarkRead=15,FMarkReadResp=16,FEcho=17,FEchoResp=18,FLogoff=19,FPullConvs=20,
        FPullConvsResp=21,FPullUsers=22,FPullUsersResp=23,FKickUserPush=62,FConvUpdatePush=71,
        FRelationUpdatePush=24,FBlacksGet=35,FBlacksGetResp=36,FBlackAdd=37,FBlackRemove=38,FBlackExists=39,FBlackExistsResp=40,
        FTranslate=91,FTranslateResp=92,FLanguageChannelsGet=111,FLanguageChannelsResp=112,FLanguageChannelSwitch=113,FLanguageChannelJoin=115,FLanguageChannelQuit=116,
        FConvDiscard=57,FConvSetHide=58,FConvSetMute=59,FConvSetPinned=60,FConvSetAutoTranslate=119,FBulkTranslate=117,FBulkTranslateResp=118;
    // PBIMConvType / client LGIMHelper.ConvType
    public const int ConvGroup=1,ConvPeer=2,ConvRoom=4,ConvLanguage=169;
    // LimHelperLua.MsgType: Text 1, Voice 2, Image 3, Notification 5, Custom 10 (share cards: LilithChatSDKHandler.ShareMessage ->
    // LimHelperLua.ShareMsgSend, JSON content), CustomEmotion 11, CustomHeroEmoji 12, Revoke 15
    public const int ContentText=1,ContentCustom=10,ContentCustomMax=4096;
    // PBErrCode
    public const int Success=0,ParamInvalid=1,BlackLimit=6,PlayerNotExists=8,UserBlackExists=10,TargetBlackExists=11,SendNotAllowed=15,LengthLimit=16,InternalError=500,TokenInvalid=552,ContentTooLarge=603,AsChannelInvalid=609,ChannelNotFound=608;

    // Response payload field of a response type (requests without one get an empty answer).
    public static int ResponseField(int type)=>type switch
    {
        LoginResp=>FLoginResp,PullConvsResp=>FPullConvsResp,HeartbeatResp=>FHeartbeatResp,SendMessageResp=>FSendMsgResp,
        PullMessageResp=>FPullResp,MarkReadResp=>FMarkReadResp,EchoResp=>FEchoResp,PullUsersResp=>FPullUsersResp,
        BlacksGetResp=>FBlacksGetResp,BlackExistsResp=>FBlackExistsResp,TranslateResp=>FTranslateResp,BulkTranslateResp=>FBulkTranslateResp,
        LanguageChannelsGetResp=>FLanguageChannelsResp,_=>0
    };
}
