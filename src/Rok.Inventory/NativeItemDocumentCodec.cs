using System.Collections.ObjectModel;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Rok.ProtocolInputs;

namespace Rok.Inventory;

/// <summary>Original ItemInfo document and item-ID admission. Expire is preserved raw:
/// expiry units, consumption policy and original rewards require separate gates.</summary>
public sealed class NativeItemDocumentCodec
{
    public const string OriginalSchemaHash="c428aaed6bd8723c42b2924ba35c4d788647ba1fad071a8bd42e800e27fc4627";
    public const string OriginalCatalogHash="0003eca054f495394c7da3df8716322fc05ce71150c622bfe8dc53ebd8fb588e";
    private readonly HashSet<int> _ids=[];
    private readonly VerifiedRestoredDocuments? _restored;
    public string SchemaSha256 { get; }
    public string CatalogSha256=>OriginalCatalogHash;
    public NativeItemDocumentCodec(string schemaPath,string catalogPath)
        : this(ReadOriginalSchema(schemaPath),catalogPath,OriginalSchemaHash) { }
    public static NativeItemDocumentCodec FromRecoveredSchema(VerifiedNativeProtocolInput input,string catalogPath,VerifiedRestoredDocuments? restored=null)
        => new(input.CopySchemaBytes(),catalogPath,input.FileSha256,restored);
    private static byte[] ReadOriginalSchema(string path)
    {
        var raw=File.ReadAllBytes(path);
        if(Hash(raw)!=OriginalSchemaHash)throw new InvalidDataException("Pinned original item schema required");
        return raw;
    }
    private NativeItemDocumentCodec(byte[] schemaBytes,string catalogPath,string schemaSha256,VerifiedRestoredDocuments? restored=null)
    {
        SchemaSha256=schemaSha256;_restored=restored;
        var catalogBytes=File.ReadAllBytes(catalogPath);
        if(Hash(catalogBytes)!=OriginalCatalogHash)throw new InvalidDataException("Pinned original item catalog required");
        using var schema=JsonDocument.Parse(schemaBytes);var root=schema.RootElement;
        foreach(var (name,id,alias) in new[]{("ApiItemUpdateNtf",103,"ItemUpdateNtf"),("ApiItemListReq",104,"None"),("ApiItemListAck",105,"ItemListAck")})
            if(root.GetProperty("apiIds").GetProperty(name).GetInt32()!=id || root.GetProperty("apiMessages").GetProperty(name).GetString()!=alias)throw new InvalidDataException("Original item API alias differs");
        var fields=root.GetProperty("messages").GetProperty("ItemInfo").EnumerateArray().ToArray();
        var expected=new[]{("Id",1,"int32","required"),("Cnt",2,"int64","required"),("Expire",3,"int64","optional")};
        if(fields.Length!=expected.Length)throw new InvalidDataException("Original ItemInfo field count differs");
        for(var i=0;i<fields.Length;i++)
            if((fields[i].GetProperty("name").GetString(),fields[i].GetProperty("number").GetInt32(),fields[i].GetProperty("type").GetString(),fields[i].GetProperty("label").GetString())!=expected[i])throw new InvalidDataException("Original ItemInfo field differs");
        foreach(var message in new[]{"ItemListAck","ItemUpdateNtf"})
        {
            var list=root.GetProperty("messages").GetProperty(message).EnumerateArray().ToArray();
            if(list.Length!=1 || list[0].GetProperty("name").GetString()!="List" || list[0].GetProperty("number").GetInt32()!=1 || list[0].GetProperty("type").GetString()!=".ItemInfo" || list[0].GetProperty("label").GetString()!="repeated")throw new InvalidDataException("Original inventory container differs");
        }
        using var catalog=JsonDocument.Parse(catalogBytes);
        var items=catalog.RootElement.GetProperty("tables").EnumerateArray().Single(t=>t.GetProperty("name").GetString()=="items_items");
        var columns=items.GetProperty("columns").EnumerateArray().Select(c=>c.GetProperty("name").GetString()).ToArray();var idColumn=Array.IndexOf(columns,"ID");
        foreach(var row in items.GetProperty("rows").EnumerateArray())
        {
            var id=row[idColumn].GetInt32();if(id<=0 || !_ids.Add(id))throw new InvalidDataException("Ambiguous original item ID");
        }
        if(_ids.Count!=8857)throw new InvalidDataException("Complete original item catalog required");
    }
    public NativeItemDocument ValidateInfo(string json)
    {
        using var document=JsonDocument.Parse(json);var value=document.RootElement;
        if(value.ValueKind!=JsonValueKind.Object)throw new InvalidDataException("Original ItemInfo object required");
        var seen=new HashSet<string>(StringComparer.Ordinal);
        foreach(var property in value.EnumerateObject())if(!seen.Add(property.Name) || property.Name is not ("Id" or "Cnt" or "Expire"))throw new InvalidDataException("Duplicate/unknown ItemInfo field");
        if(!value.TryGetProperty("Id",out var idField) || idField.ValueKind!=JsonValueKind.Number || !idField.TryGetInt32(out var id) || !_ids.Contains(id))throw new InvalidDataException("Known original int32 item ID required");
        if(!value.TryGetProperty("Cnt",out var countField) || countField.ValueKind!=JsonValueKind.Number || !countField.TryGetInt64(out var count) || count<0)throw new InvalidDataException("Nonnegative exact int64 item count required");
        long? expire=null;
        if(value.TryGetProperty("Expire",out var expiry))
        {
            if(expiry.ValueKind!=JsonValueKind.Number || !expiry.TryGetInt64(out var raw) || raw<0)throw new InvalidDataException("Optional nonnegative raw int64 expiry required");
            expire=raw;
        }
        using var buffer=new MemoryStream();using(var writer=new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();writer.WriteNumber("Id",id);writer.WriteNumber("Cnt",count);if(expire.HasValue)writer.WriteNumber("Expire",expire.Value);writer.WriteEndObject();
        }
        var bytes=buffer.ToArray();return new(id,count,expire,Encoding.UTF8.GetString(bytes),Hash(bytes));
    }
    public NativeItemDocument ValidatePersistedInfo(string json,long character,long revision,string messageSha256,string schemaSha256,string catalogSha256,string source,long updatedMs)
    {
        var document=ValidateInfo(json);
        if(document.Sha256!=messageSha256 || catalogSha256!=CatalogSha256)throw new InvalidDataException("Persisted item body/catalog differs");
        if(schemaSha256==SchemaSha256)return document;
        if(_restored is null)throw new InvalidDataException("Historical item origin requires the exact retained export");
        _restored.RequireItem(character,document.Id,revision,messageSha256,schemaSha256,catalogSha256,source,updatedMs);
        return document;
    }
    public void RequireFixtureEventOrigin(long character,string key,long eventId,long revision,string itemsSha256,string fingerprint,long committedMs)
    {
        string Expected(string schema)=>Hash(string.Join(':',(revision-1).ToString(System.Globalization.CultureInfo.InvariantCulture),itemsSha256,schema,CatalogSha256,"fixture-only"));
        if(fingerprint==Expected(SchemaSha256))return;
        if(_restored is null || fingerprint!=Expected(OriginalSchemaHash))throw new InvalidDataException("Fixture item provenance differs");
        // Only an exact retained operation/outbox/audit permits its historical
        // schema fingerprint. New or modified events must use current inputs.
        _restored.RequireItemFixtureEvent(character,key,eventId,revision,itemsSha256,fingerprint,committedMs);
    }
    public ReadOnlyCollection<NativeItemDocument> ValidateList(string json,bool allowEmpty=true)
    {
        using var document=JsonDocument.Parse(json);
        if(document.RootElement.ValueKind!=JsonValueKind.Array)throw new InvalidDataException("ItemInfo array required");
        var rows=document.RootElement.EnumerateArray().Select(v=>ValidateInfo(v.GetRawText())).OrderBy(v=>v.Id).ToArray();
        if(rows.Length>8857 || !allowEmpty && rows.Length==0 || rows.Select(v=>v.Id).Distinct().Count()!=rows.Length)throw new InvalidDataException("Unique bounded original item list required");
        return Array.AsReadOnly(rows);
    }
    public string CanonicalList(IEnumerable<NativeItemDocument> items)=>"["+string.Join(',',items.OrderBy(v=>v.Id).Select(v=>ValidateInfo(v.Json).Json))+"]";
    public Dictionary<string,object?> ProtocolFields(NativeItemDocument document)
    {
        var checkedDocument=ValidateInfo(document.Json);
        if(checkedDocument!=document)throw new InvalidDataException("Canonical original item document changed");
        var fields=new Dictionary<string,object?>{["Id"]=document.Id,["Cnt"]=document.Count};if(document.Expire.HasValue)fields["Expire"]=document.Expire.Value;return fields;
    }
    public static string Hash(byte[] bytes)=>Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    public static string Hash(string text)=>Hash(Encoding.UTF8.GetBytes(text));
}
public sealed record NativeItemDocument(int Id,long Count,long? Expire,string Json,string Sha256);
