using System.Text;
using System.Text.Json;

// Original 1.1.12.20 contracts:3005 {Session#1,Data#2};3006 {Session#1,Data#3}.
// Data is one bare Msg, never a TCP frame. This component validates transport;
// it does NOT authorize a dungeon or dispatch a game command.
public sealed class NativeDungeonTransport
{
    public sealed record Message(string Session, VersionedProtocolAdapter.GatewayFrame Inner);
    private sealed record Field(string Name, string Type, string Label);
    private readonly VersionedProtocolAdapter _protocol;
    private readonly Dictionary<string, Field[]> _messages;
    private readonly Dictionary<int, string> _payloads;
    private readonly HashSet<int> _containers;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    public const int MaximumSessionBytes = 1024; // Local resource bound.

    public NativeDungeonTransport(VersionedProtocolAdapter protocol, string schemaPath)
    {
        if (protocol.Version != "1.1.12.20" || !protocol.CompleteRegistry)
            throw new InvalidDataException("Dungeon transport needs the complete versioned registry");
        _protocol = protocol;
        using var doc = JsonDocument.Parse(File.ReadAllBytes(schemaPath));
        var root = doc.RootElement;
        if (root.GetProperty("clientVersion").GetString() != protocol.Version)
            throw new InvalidDataException("Dungeon descriptor version mismatch");
        _messages = root.GetProperty("messages").EnumerateObject().ToDictionary(p => p.Name,
            p => p.Value.EnumerateArray().Select(f => new Field(f.GetProperty("name").GetString()!,
                f.GetProperty("type").GetString()!, f.GetProperty("label").GetString()!)).ToArray());
        _payloads = root.GetProperty("apiMessages").EnumerateObject().ToDictionary(
            p => protocol.ApiId(p.Name), p => p.Value.GetString()!);
        _containers = new[] {"ApiDungeonMapReq", "ApiDungeonMapNtf", "ApiGuestReq", "ApiGuestNtf",
            "ApiCompoundMsg", "ApiCompressedMsg", "ApiZMsg"}.Select(protocol.ApiId).ToHashSet();
        foreach (var (name, id, dataNumber) in new[] {("ApiDungeonMapReq",3005,2), ("ApiDungeonMapNtf",3006,3)})
        {
            if (protocol.ApiId(name) != id) throw new InvalidDataException("Dungeon API registration mismatch");
            var fields = root.GetProperty("messages").GetProperty(_payloads[id]).EnumerateArray().ToArray();
            if (fields.Length != 2 || !fields.Any(f => Match(f,"Session",1,"string")) ||
                !fields.Any(f => Match(f,"Data",dataNumber,"bytes")))
                throw new InvalidDataException("Dungeon descriptor contract mismatch");
        }
    }
    private static bool Match(JsonElement f,string name,int number,string type) =>
        f.GetProperty("name").GetString()==name && f.GetProperty("number").GetInt32()==number &&
        f.GetProperty("type").GetString()==type && f.GetProperty("label").GetString()=="required";

    public Message DecodeRequest(VersionedProtocolAdapter.GatewayFrame outer) => Decode(outer,3005);
    public Message DecodeNotification(VersionedProtocolAdapter.GatewayFrame outer) => Decode(outer,3006);
    private Message Decode(VersionedProtocolAdapter.GatewayFrame outer,int expected)
    {
        if (outer.ApiId != expected || outer.ApiName != (expected==3005 ? "ApiDungeonMapReq" : "ApiDungeonMapNtf") ||
            !outer.PayloadFullyKnown || outer.PayloadHasDuplicateScalars || outer.Fields is not {Count:2} fields ||
            fields.GetValueOrDefault("Session") is not string session || fields.GetValueOrDefault("Data") is not byte[] data)
            throw new InvalidDataException("Incomplete or ambiguous Dungeon envelope");
        CheckSession(session);
        return new(session,DecodeInner(data));
    }
    private static void CheckSession(string session)
    {
        if (Utf8.GetByteCount(session)>MaximumSessionBytes)
            throw new InvalidDataException("Dungeon session exceeds local resource bound");
    }
    private VersionedProtocolAdapter.GatewayFrame DecodeInner(ReadOnlySpan<byte> data)
    {
        if (data.Length==0 || data.Length>NativeGatewayFraming.MaximumBodyBytes)
            throw new InvalidDataException("Invalid nested Msg size");
        var offset=0;int? api=null;bool hasPayload=false;
        while (offset<data.Length)
        {
            var tag=Varint(data,ref offset);
            if (tag==8 && api is null)
            {
                var value=Varint(data,ref offset);
                if (value>ushort.MaxValue)throw new InvalidDataException("Nested API outside registry range");
                api=(int)value;
            }
            else if (tag==18 && !hasPayload)
            {
                var size=Varint(data,ref offset);
                if (size>(ulong)(data.Length-offset))throw new InvalidDataException("Truncated nested Msg payload");
                offset+=(int)size;hasPayload=true;
            }
            else throw new InvalidDataException("Unknown or repeated nested Msg field");
        }
        if (api is null || !hasPayload || _containers.Contains(api.Value) || !_payloads.TryGetValue(api.Value,out var payload))
            throw new InvalidDataException("Missing or recursively routed nested Msg");
        var framed=NativeGatewayFraming.FrameBody(data);
        if (!_protocol.TryDecodeClientFrame(framed,out var inner,out var consumed) || consumed!=framed.Length ||
            inner is null || !inner.PayloadFullyKnown || inner.PayloadHasDuplicateScalars || inner.Fields is null)
            throw new InvalidDataException("Incomplete or ambiguous nested Dungeon command");
        Required(payload,inner.Fields,0);
        return inner;
    }
    private void Required(string message,IReadOnlyDictionary<string,object?> values,int depth)
    {
        if (depth>=16 || !_messages.TryGetValue(message,out var fields))
            throw new InvalidDataException("Missing nested Dungeon payload descriptor");
        foreach (var field in fields)
        {
            if (!values.TryGetValue(field.Name,out var value) || value is null)
            {
                if (field.Label=="required")throw new InvalidDataException("Missing required Dungeon payload field");
                continue;
            }
            var nestedType=field.Type.StartsWith('.') ? field.Type[1..] : field.Type;
            if (!_messages.ContainsKey(nestedType))continue;
            if (field.Label=="repeated")
            {
                if (value is not IEnumerable<object?> items)throw new InvalidDataException("Invalid nested repeated payload");
                foreach (var item in items)
                {
                    if (item is not IReadOnlyDictionary<string,object?> nested)throw new InvalidDataException("Invalid repeated message");
                    Required(nestedType,nested,depth+1);
                }
            }
            else
            {
                if (value is not IReadOnlyDictionary<string,object?> nested)throw new InvalidDataException("Invalid nested message");
                Required(nestedType,nested,depth+1);
            }
        }
    }
    // Exactly one framed server response; return a framed3006 containing its
    // bare original Msg. Batch notifications are wrapped independently by caller.
    public byte[] WrapNotification(string session,ReadOnlySpan<byte> response)
    {
        CheckSession(session);
        if (!NativeGatewayFraming.TryReadHeader(response,out var header,out var size) || response.Length!=header+size)
            throw new InvalidDataException("Dungeon reply must contain exactly one complete frame");
        var body=response.Slice(header,size);
        DecodeInner(body);
        return _protocol.Frame("ApiDungeonMapNtf",new Dictionary<string,object?> { ["Session"]=session,["Data"]=body.ToArray() });
    }
    private static ulong Varint(ReadOnlySpan<byte> data,ref int offset)
    {
        ulong value=0;
        for (var i=0;i<10;i++)
        {
            if (offset>=data.Length)throw new InvalidDataException("Truncated nested Msg varint");
            var b=data[offset++];
            if (i==9 && b>1)throw new InvalidDataException("Nested varint overflow");
            value|=(ulong)(b&127)<<(i*7);
            if ((b&128)==0)return value;
        }
        throw new InvalidDataException("Nested Msg varint too long");
    }
}
