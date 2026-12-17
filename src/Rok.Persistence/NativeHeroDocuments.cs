using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Rok.ProtocolInputs;

namespace Rok.Persistence;

// Canonical storage of the original HeroInfo contract, including every optional
// field and nested message. Type validation is not a gameplay-rules decision.
public sealed class NativeHeroDocumentCodec
{
    public const string OriginalSchemaSha256="c428aaed6bd8723c42b2924ba35c4d788647ba1fad071a8bd42e800e27fc4627";
    private readonly Dictionary<string,Field[]> _messages;
    private readonly Dictionary<string,HashSet<int>> _enums;
    private readonly NativeScalarPowerCatalog _power;
    private readonly VerifiedRestoredDocuments? _restored;
    private sealed record Field(string Name,string Type,string Label);
    public string SchemaSha256 { get; }
    public NativeHeroDocumentCodec(string schemaPath,string powerPath)
        : this(ReadOriginalSchema(schemaPath),powerPath,OriginalSchemaSha256) { }
    public static NativeHeroDocumentCodec FromRecoveredSchema(VerifiedNativeProtocolInput input,string powerPath,VerifiedRestoredDocuments? restored=null)
        => new(input.CopySchemaBytes(),powerPath,input.FileSha256,restored);
    private static byte[] ReadOriginalSchema(string path)
    {
        var raw=File.ReadAllBytes(path);
        if(Hash(raw)!=OriginalSchemaSha256)throw new InvalidDataException("Wrong original HeroInfo schema bytes");
        return raw;
    }
    private NativeHeroDocumentCodec(byte[] raw,string powerPath,string schemaSha256,VerifiedRestoredDocuments? restored=null)
    {
        SchemaSha256=schemaSha256;_restored=restored;
        using var doc=JsonDocument.Parse(raw);var r=doc.RootElement;
        _messages=r.GetProperty("messages").EnumerateObject().ToDictionary(m=>m.Name,m=>m.Value.EnumerateArray().Select(f=>new Field(f.GetProperty("name").GetString()!,f.GetProperty("type").GetString()!,f.GetProperty("label").GetString()!)).ToArray(),StringComparer.Ordinal);
        _enums=r.GetProperty("enums").EnumerateObject().ToDictionary(e=>e.Name,e=>e.Value.EnumerateObject().Select(v=>v.Value.GetInt32()).ToHashSet(),StringComparer.Ordinal);
        if(_messages.Count!=4577 || _enums.Count!=413 || _messages["HeroInfo"].Length!=37)throw new InvalidDataException("Incomplete original hero schema");
        var scalars=new HashSet<string>{"bool","bytes","double","float","int32","int64","string","uint32","uint64"};
        if(_messages.Values.SelectMany(v=>v).Any(f=>!scalars.Contains(f.Type) && !_enums.ContainsKey(f.Type) && !_messages.ContainsKey(f.Type.TrimStart('.'))))throw new InvalidDataException("Unresolved original nested message type");
        _power=new(powerPath);
    }
    public NativeHeroDocument Validate(string json,long realmSchema)
    {
        if(realmSchema<0 || Encoding.UTF8.GetByteCount(json)>2*1024*1024)throw new InvalidDataException("Hero document bounds exceeded");
        using var d=JsonDocument.Parse(json,new JsonDocumentOptions{MaxDepth=32});
        using var stream=new MemoryStream();using(var writer=new Utf8JsonWriter(stream)){var nodes=0;Message(writer,"HeroInfo",d.RootElement,0,ref nodes);}
        var canonical=Encoding.UTF8.GetString(stream.ToArray());using var parsed=JsonDocument.Parse(canonical);var r=parsed.RootElement;
        var id=r.GetProperty("HeroId").GetInt32();var level=r.GetProperty("Level").GetInt32();var star=r.GetProperty("Star").GetInt32();
        if(id<1 || level<1 || star<1 || r.GetProperty("Exp").GetInt64()<0 || r.GetProperty("StarExp").GetInt64()<0 || r.GetProperty("CurrentPage").GetInt32()<0 || r.GetProperty("TalentPoints").GetInt32()<0)
            throw new InvalidDataException("Invalid owned hero header");
        if(!_power.Cells.Any(c=>c.Table=="hero_Hero" && c.FirstKey==id && c.SecondKey==star))throw new InvalidDataException("Unknown exact original hero/star catalog row");
        _power.HeroLevelCell(realmSchema,level);
        var slots=new HashSet<int>();
        if(r.TryGetProperty("Skills",out var skills))foreach(var s in skills.EnumerateArray())
        {
            if(s.GetProperty("SkillId").GetInt32()<1 || s.GetProperty("Level").GetInt32()<1)throw new InvalidDataException("Invalid skill identity/level");
            if(s.TryGetProperty("Id",out var slot) && slot.GetInt32()>0 && !slots.Add(slot.GetInt32()))throw new InvalidDataException("Duplicate explicit hero skill slot");
        }
        var pages=new HashSet<int>();
        if(r.TryGetProperty("Pages",out var list))foreach(var p in list.EnumerateArray())
        {
            // Original InitPages reads hero.TalentPage[i-1], including page0.
            var index=p.GetProperty("PageIdx").GetInt32();if(index<0 || !pages.Add(index))throw new InvalidDataException("Duplicate or invalid talent page");
            var talents=new HashSet<int>();
            if(p.TryGetProperty("Talents",out var entries))foreach(var t in entries.EnumerateArray())
                if(t.GetProperty("Id").GetInt32()<1 || t.GetProperty("Level").GetInt32()<1 || !talents.Add(t.GetProperty("Id").GetInt32()))throw new InvalidDataException("Duplicate or invalid talent allocation");
        }
        if(!pages.Contains(r.GetProperty("CurrentPage").GetInt32()))throw new InvalidDataException("Current talent page is not stored");
        return new(id,level,star,realmSchema,canonical,Hash(Encoding.UTF8.GetBytes(canonical)),SchemaSha256,NativeScalarPowerCatalog.OriginalCatalogSha256);
    }
    public NativeHeroDocument ValidatePersisted(string json,long realm,long character,long revision,string messageSha256,string schemaSha256,string catalogSha256,string source,long updatedMs)
    {
        var document=Validate(json,realm);
        if(document.Sha256!=messageSha256 || document.CatalogSha256!=catalogSha256)throw new InvalidDataException("Persisted hero body/catalog differs");
        if(schemaSha256==SchemaSha256)return document;
        if(_restored is null)throw new InvalidDataException("Historical hero origin requires the exact retained export");
        _restored.RequireHero(character,document.HeroId,revision,realm,messageSha256,schemaSha256,catalogSha256,source,updatedMs);
        return document with { SchemaSha256=schemaSha256 };
    }
    private NativeHeroDocument ValidateForEncoding(NativeHeroDocument document)
    {
        var checkedDocument=Validate(document.Json,document.RealmSchema);
        if(checkedDocument.SchemaSha256!=document.SchemaSha256)
        {
            if(_restored is null)throw new InvalidDataException("Historical hero encoding requires retained origin");
            _restored.RequireHeroDocument(document.HeroId,document.RealmSchema,document.Sha256,document.SchemaSha256,document.CatalogSha256);
            checkedDocument=checkedDocument with { SchemaSha256=document.SchemaSha256 };
        }
        if(checkedDocument!=document)throw new InvalidDataException("Hero protocol document metadata differs");
        return checkedDocument;
    }
    // Descriptor-driven CLR values for the original protobuf encoder. JSON
    // numbers must retain signedness/width; JsonElement is never sent on wire.
    public Dictionary<string,object?> ProtocolFields(NativeHeroDocument document)
    {
        var validated=ValidateForEncoding(document);
        if(validated!=document)throw new InvalidDataException("Hero protocol document metadata differs");
        using var parsed=JsonDocument.Parse(validated.Json);
        return ProtocolMessage("HeroInfo",parsed.RootElement);
    }
    private Dictionary<string,object?> ProtocolMessage(string name,JsonElement value)
    {
        var result=new Dictionary<string,object?>(StringComparer.Ordinal);
        foreach(var field in _messages[name])
        {
            if(!value.TryGetProperty(field.Name,out var item))continue;
            result[field.Name]=field.Label=="repeated"
                ?item.EnumerateArray().Select(x=>ProtocolValue(field.Type,x)).ToArray()
                :ProtocolValue(field.Type,item);
        }
        return result;
    }
    private object? ProtocolValue(string type,JsonElement value)=>type switch
    {
        "bool"=>value.GetBoolean(),"string"=>value.GetString(),"bytes"=>value.GetBytesFromBase64(),
        "int32"=>value.GetInt32(),"int64"=>value.GetInt64(),"uint32"=>value.GetUInt32(),"uint64"=>value.GetUInt64(),
        "float"=>value.GetSingle(),"double"=>value.GetDouble(),
        _ when _enums.ContainsKey(type)=>value.GetInt32(),
        _=>ProtocolMessage(type.TrimStart('.'),value)
    };
    public NativeLegacyHeroBaseline ProjectLegacyBaseline(NativeHeroDocument document)
    {
        var d=ValidateForEncoding(document);
        if(d.Sha256!=document.Sha256)throw new InvalidDataException("Hero document checksum drift");
        using var parsed=JsonDocument.Parse(d.Json);var r=parsed.RootElement;
        // The original matrix proves this actual normal mode/hero. It does not
        // establish global mini-skill/remote-mode eligibility for other heroes.
        if(d.HeroId!=14 || d.RealmSchema!=0 || new[]{"MiniSkillIdx","MiniSkillLv"}.Any(k=>r.TryGetProperty(k,out var v) && v.GetInt32()!=0))throw new NotSupportedException("Original normal hero baseline mode is not established for this state");
        var skills=r.TryGetProperty("Skills",out var s)?s.EnumerateArray().Select(x=>new NativeLegacySkillPowerInput(x.TryGetProperty("Id",out var slot)?slot.GetInt32():0,x.GetProperty("SkillId").GetInt32(),x.GetProperty("Level").GetInt32())).ToArray():Array.Empty<NativeLegacySkillPowerInput>();
        return _power.ProjectPlainLegacyHero(d.HeroId,d.Level,skills);
    }
    private void Message(Utf8JsonWriter w,string name,JsonElement value,int depth,ref int nodes)
    {
        if(depth>24 || ++nodes>100000 || value.ValueKind!=JsonValueKind.Object)throw new InvalidDataException("Invalid original message object/bounds");
        var fields=_messages[name];var supplied=new Dictionary<string,JsonElement>(StringComparer.Ordinal);
        foreach(var p in value.EnumerateObject())if(!supplied.TryAdd(p.Name,p.Value))throw new InvalidDataException("Duplicate original message field");
        if(supplied.Keys.Except(fields.Select(f=>f.Name),StringComparer.Ordinal).Any() || fields.Any(f=>f.Label=="required" && !supplied.ContainsKey(f.Name)))throw new InvalidDataException("Unknown or missing required original field");
        w.WriteStartObject();
        foreach(var f in fields.OrderBy(f=>f.Name,StringComparer.Ordinal))
        {
            if(!supplied.TryGetValue(f.Name,out var v))continue;w.WritePropertyName(f.Name);
            if(f.Label=="repeated")
            {
                if(v.ValueKind!=JsonValueKind.Array)throw new InvalidDataException("Original repeated field must be an array");
                w.WriteStartArray();foreach(var item in v.EnumerateArray())Scalar(w,f.Type,item,depth+1,ref nodes);w.WriteEndArray();
            }
            else Scalar(w,f.Type,v,depth+1,ref nodes);
        }
        w.WriteEndObject();
    }
    private void Scalar(Utf8JsonWriter w,string type,JsonElement v,int depth,ref int nodes)
    {
        if(++nodes>100000 || depth>24)throw new InvalidDataException("Original hero value bounds exceeded");
        if(v.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)throw new InvalidDataException("Original hero field cannot be null");
        try
        {
            switch(type)
            {
                case "bool":w.WriteBooleanValue(v.GetBoolean());return;
                case "string":w.WriteStringValue(v.GetString());return;
                case "bytes":w.WriteBase64StringValue(v.GetBytesFromBase64());return;
                case "int32":w.WriteNumberValue(v.GetInt32());return;
                case "int64":w.WriteNumberValue(v.GetInt64());return;
                case "uint32":w.WriteNumberValue(v.GetUInt32());return;
                case "uint64":w.WriteNumberValue(v.GetUInt64());return;
                case "double":var d=v.GetDouble();if(!double.IsFinite(d))throw new InvalidDataException("Nonfinite original double");w.WriteNumberValue(d);return;
                case "float":var f=v.GetSingle();if(!float.IsFinite(f))throw new InvalidDataException("Nonfinite original float");w.WriteNumberValue(f);return;
            }
            if(_enums.TryGetValue(type,out var values))
            {
                var n=v.GetInt32();if(!values.Contains(n))throw new InvalidDataException("Unknown original enum value");w.WriteNumberValue(n);return;
            }
            Message(w,type.TrimStart('.'),v,depth,ref nodes);
        }
        catch(Exception e)when(e is InvalidOperationException or FormatException or OverflowException){throw new InvalidDataException("Original hero field type mismatch",e);}
    }
    private static string Hash(byte[] bytes)=>Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
}
public sealed record NativeHeroDocument(int HeroId,int Level,int Star,long RealmSchema,string Json,string Sha256,string SchemaSha256,string CatalogSha256);
