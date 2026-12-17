using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Rok.Persistence;

// Exact original payload documents. This codec establishes transport/storage
// types, not entitlement, stage, reward or mode-assignment rules.
public sealed class NativeRiftDocumentCodec
{
    public const string SchemaHash="c428aaed6bd8723c42b2924ba35c4d788647ba1fad071a8bd42e800e27fc4627";
    public const string WitnessHash="9e02d047a1b1dc3e8d52aed7df3a206c230509ac67df0557ca33d3c33417b8e1";
    private sealed record Field(string Name,string Type,bool Repeated,bool Required);
    private readonly Dictionary<string,Field[]> _messages=new(StringComparer.Ordinal);
    public NativeRiftDocumentCodec(string schemaPath,string witnessPath)
    {
        var bytes=File.ReadAllBytes(schemaPath);if(Hash(bytes)!=SchemaHash)throw new InvalidDataException("Pinned original Rift descriptors required");
        var witness=File.ReadAllBytes(witnessPath);if(Hash(witness)!=WitnessHash)throw new InvalidDataException("Pinned original native valid-wire codec witness required");
        using var w=JsonDocument.Parse(witness);var wr=w.RootElement;
        if(!wr.GetProperty("originalNativeValidRiftPayloadCodecAccepted").GetBoolean() || !wr.GetProperty("validWireOnly").GetBoolean() || wr.GetProperty("productionServerBound").GetBoolean())throw new InvalidDataException("Original codec witness scope changed");
        using var schema=JsonDocument.Parse(bytes);var root=schema.RootElement;
        if(root.GetProperty("clientVersion").GetString()!="1.1.12.20")throw new InvalidDataException("Unverified Rift client build");
        foreach(var (api,id,payload) in new[]{("ApiScenarioRiftInfoReq",3070,"ScenarioRiftInfoReq"),("ApiScenarioRiftInfoAck",3071,"ScenarioRiftInfoAck"),("ApiScenarioRiftInfoSimpleNtf",3073,"ScenarioRiftInfoSimple")})
            if(root.GetProperty("apiIds").GetProperty(api).GetInt32()!=id || root.GetProperty("apiMessages").GetProperty(api).GetString()!=payload)throw new InvalidDataException("Original Rift API alias differs");
        void Add(string name)
        {
            if(_messages.ContainsKey(name))return;
            var fields=root.GetProperty("messages").GetProperty(name).EnumerateArray().Select(f=>new Field(f.GetProperty("name").GetString()!,f.GetProperty("type").GetString()!,f.GetProperty("label").GetString()=="repeated",f.GetProperty("label").GetString()=="required")).ToArray();
            _messages.Add(name,fields);
            foreach(var f in fields)if(f.Type.StartsWith('.'))Add(f.Type[1..]);
        }
        Add("ScenarioRiftInfoAck");Add("ScenarioRiftInfoReq");
    }
    public NativeRiftDocument Validate(string json)
    {
        if(Encoding.UTF8.GetByteCount(json)>65536)throw new InvalidDataException("Rift document exceeds bound");
        using var doc=JsonDocument.Parse(json,new JsonDocumentOptions{MaxDepth=12});var fields=Read("ScenarioRiftInfoAck",doc.RootElement,0);
        // The bootstrap Ntf and Ack must share a real stored simple snapshot.
        if(fields.GetValueOrDefault("Simple") is not Dictionary<string,object?>)throw new InvalidDataException("Stored Rift state requires a Simple snapshot");
        var canonical=Canonical(fields);return new(canonical,Hash(Encoding.UTF8.GetBytes(canonical)),fields);
    }
    private Dictionary<string,object?> Read(string message,JsonElement value,int depth)
    {
        if(depth>8 || value.ValueKind!=JsonValueKind.Object)throw new InvalidDataException("Invalid Rift message object");
        var known=_messages[message].ToDictionary(f=>f.Name,StringComparer.Ordinal);var result=new Dictionary<string,object?>(StringComparer.Ordinal);
        foreach(var p in value.EnumerateObject())
        {
            if(!known.TryGetValue(p.Name,out var f) || result.ContainsKey(p.Name))throw new InvalidDataException("Unknown or repeated Rift property");
            object? Scalar(JsonElement x)=>f.Type switch
            {
                "bool" when x.ValueKind is JsonValueKind.True or JsonValueKind.False=>x.GetBoolean(),
                "int32" when x.ValueKind==JsonValueKind.Number && x.TryGetInt32(out var n)=>n,
                "int64" when x.ValueKind==JsonValueKind.Number && x.TryGetInt64(out var n) && n is >=-9007199254740991 and <=9007199254740991=>n,
                _ when f.Type.StartsWith('.')=>Read(f.Type[1..],x,depth+1),
                _=>throw new InvalidDataException("Invalid original Rift field type or unproved Lua integer range")
            };
            if(f.Repeated)
            {
                if(p.Value.ValueKind!=JsonValueKind.Array || p.Value.GetArrayLength()>1024)throw new InvalidDataException("Invalid bounded Rift list");
                result.Add(p.Name,p.Value.EnumerateArray().Select(Scalar).ToList());
            }
            else result.Add(p.Name,Scalar(p.Value));
        }
        if(known.Values.Any(f=>f.Required && !result.ContainsKey(f.Name)))throw new InvalidDataException("Missing original required Rift field");
        // Original native decode creates an empty table for each absent repeated
        // field. Canonical storage preserves the same semantic empty-list state.
        foreach(var f in known.Values.Where(f=>f.Repeated))result.TryAdd(f.Name,new List<object?>());
        return result;
    }
    private static string Canonical(object? value)
    {
        object? Order(object? x)=>x switch
        {
            Dictionary<string,object?> d=>new SortedDictionary<string,object?>(d.ToDictionary(p=>p.Key,p=>Order(p.Value)),StringComparer.Ordinal),
            List<object?> l=>l.Select(Order).ToArray(),_=>x
        };
        return JsonSerializer.Serialize(Order(value));
    }
    public static string Hash(byte[] bytes)=>Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
}
public sealed record NativeRiftDocument(string Json,string Sha256,Dictionary<string,object?> Fields);
public sealed record NativeRiftSnapshot(long CharacterId,long Revision,NativeRiftDocument Document,string Source,long UpdatedMs);
public sealed record NativeRiftSnapshotWrite(string Status,NativeRiftSnapshot Snapshot);
