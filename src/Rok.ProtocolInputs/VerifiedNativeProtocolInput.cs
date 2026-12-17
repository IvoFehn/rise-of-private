using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Rok.ProtocolInputs;

/// <summary>A new schema derived from original build inputs. Admission proves the
/// complete wire contract, not historical JSON bytes or native gameplay acceptance.</summary>
public sealed class VerifiedNativeProtocolInput
{
    public const string ClientVersion = "1.1.12.20";
    public const string OriginalArchiveSha256 = "4a7d32169fdc513a3930a8afbf32e917c172504aedc1981087bdf9e045e0edff";
    public const string OriginalEngineSha256 = "70a569183b8f4cb971a9dea4925e3717d18780b992e4f953c69abc9468206009";
    public const string OriginalApiMemberSha256 = "818fa4275a3d23dcafd5ffeb6bb6542c2babc81bf83bcef66cebde0eb86f7901";
    public const string OriginalDescriptorMemberSha256 = "64edb2c1d17005f0b90b4b9843705c2a91b0a587b186c2fae1491ded7d47f50b";
    public const string OriginalDescriptorSha256 = "1684691d2ecb0b05a6e866d32b56ad968ad5ddf7350d853347e85b5d764d4356";
    // These projections were independently obtained from the pinned original
    // descriptor and original EngineDll API table; see workspace-recovery.md.
    public const string WireContractSha256 = "d350c29e3fab1c0a4df38e413f6d6d9bed82e53ad8cd4db601ce57e4909edb43";
    public const string ApiContractSha256 = "22f26b5db75d304ce36d9b0a24496e0daa074e717471044fede66249015afb57";
    public const string ApiObservationSha256 = "90ab5794d651735a5c747e63ae3c2b2dce2fc5b5a3afc5772004322b368b69b7";
    private static readonly string[] WireKeys = ["apiIds", "apiMessages", "messages", "enums", "typeKinds"];
    private readonly byte[] _schema;
    public string FileSha256 { get; }
    public string SchemaPath { get; }
    public bool HistoricalSchemaBytesRecovered => false;
    public bool NativeGameplayAccepted => false;
    private VerifiedNativeProtocolInput(string path, byte[] schema)
    { SchemaPath = Path.GetFullPath(path); _schema = schema; FileSha256 = Hash(schema); }

    public static VerifiedNativeProtocolInput Load(string schemaPath, string observationPath, string clientRoot)
    {
        // Read once. Consumers use the admitted bytes even if a path is replaced.
        var schema = File.ReadAllBytes(schemaPath);
        if (schema.Length is < 1 or > 16 * 1024 * 1024) throw new InvalidDataException("Recovery schema bounds exceeded");
        var observation = File.ReadAllBytes(observationPath);
        if (Hash(observation) != ApiObservationSha256) throw new InvalidDataException("Original EngineDll API observation differs");
        RequireFile(Path.Combine(clientRoot, "MASS_Data", "StreamingAssets", "ls.dat"), OriginalArchiveSha256);
        RequireFile(Path.Combine(clientRoot, "MASS_Data", "Plugins", "x86_64", "EngineDll.dll"), OriginalEngineSha256);
        using var apiDocument = JsonDocument.Parse(observation);
        var api = apiDocument.RootElement;
        RequireString(api, "clientVersion", ClientVersion);
        RequireString(api, "engineSha256", OriginalEngineSha256);
        RequireString(api, "archiveSha256", OriginalArchiveSha256);
        RequireString(api, "apiMemberSha256", OriginalApiMemberSha256);
        RequireBool(api, "originalEngineRegistryRead", true);
        RequireBool(api, "liveClientAccepted", false);
        RequireBool(api, "nativeGameplayAccepted", false);
        using var parsed = JsonDocument.Parse(schema, new JsonDocumentOptions { MaxDepth = 64 });
        var root = parsed.RootElement;
        // Canonicalization rejects duplicate keys in both metadata and contracts.
        CanonicalBytes(root);
        RequireString(root, "clientVersion", ClientVersion);
        RequireString(root, "sourceArchiveSha256", OriginalArchiveSha256);
        RequireString(root, "sourceMemberSha256", OriginalDescriptorMemberSha256);
        RequireString(root, "descriptorSha256", OriginalDescriptorSha256);
        RequireString(root, "recoveryObservationSha256", ApiObservationSha256);
        foreach (var name in new[] { "baselineComparisonAvailable", "historicalRuntimeRegistryComparisonAvailable", "nativeRuntimeAccepted", "historicalSchemaBytesRecovered", "historicalBaselineDifferencesKnown" })
            RequireBool(root, name, false);
        RequireBool(root, "originalEngineApiRegistryEquality", true);
        RequireBool(root, "originalEnginePayloadTableEquality", true);
        if (root.GetProperty("unresolvedOriginalApiIds").EnumerateObject().Any()) throw new InvalidDataException("Unresolved original API IDs");
        if (Hash(Projection(root, WireKeys)) != WireContractSha256) throw new InvalidDataException("Original protocol wire contract differs");
        var apiProjection = Projection(root, ["apiIds", "apiMessages"]);
        if (Hash(apiProjection) != ApiContractSha256) throw new InvalidDataException("Original API contract differs");
        using var observedBuffer = new MemoryStream();
        using (var writer = NewWriter(observedBuffer))
        {
            writer.WriteStartObject(); writer.WritePropertyName("apiIds"); WriteCanonical(writer, api.GetProperty("apis"));
            writer.WritePropertyName("apiMessages"); WriteCanonical(writer, api.GetProperty("payloads")); writer.WriteEndObject();
        }
        if (!observedBuffer.ToArray().AsSpan().SequenceEqual(apiProjection)) throw new InvalidDataException("Original EngineDll and schema API tables differ");
        return new(schemaPath, schema);
    }

    public JsonDocument OpenSchema() => JsonDocument.Parse(_schema);
    public byte[] CopySchemaBytes() => (byte[])_schema.Clone();
    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    private static void RequireFile(string path, string expected)
    { using var stream = File.OpenRead(path); if (Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant() != expected) throw new InvalidDataException("Original client input differs: " + Path.GetFileName(path)); }
    private static void RequireString(JsonElement root, string name, string expected)
    { if (root.GetProperty(name).GetString() != expected) throw new InvalidDataException("Original input metadata differs: " + name); }
    private static void RequireBool(JsonElement root, string name, bool expected)
    { if (root.GetProperty(name).GetBoolean() != expected) throw new InvalidDataException("Recovery acceptance metadata differs: " + name); }
    private static Utf8JsonWriter NewWriter(Stream stream) => new(stream, new JsonWriterOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
    private static byte[] Projection(JsonElement root, IEnumerable<string> names)
    {
        using var stream = new MemoryStream();
        using (var writer = NewWriter(stream))
        {
            writer.WriteStartObject();
            foreach (var name in names.Order(StringComparer.Ordinal)) { writer.WritePropertyName(name); WriteCanonical(writer, root.GetProperty(name)); }
            writer.WriteEndObject();
        }
        return stream.ToArray();
    }
    private static byte[] CanonicalBytes(JsonElement value)
    { using var stream = new MemoryStream(); using (var writer = NewWriter(stream)) WriteCanonical(writer, value); return stream.ToArray(); }
    private static void WriteCanonical(Utf8JsonWriter writer, JsonElement value)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                var properties = value.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal).ToArray();
                if (properties.Select(p => p.Name).Distinct(StringComparer.Ordinal).Count() != properties.Length) throw new InvalidDataException("Duplicate protocol input field");
                writer.WriteStartObject();
                foreach (var property in properties) { writer.WritePropertyName(property.Name); WriteCanonical(writer, property.Value); }
                writer.WriteEndObject(); break;
            case JsonValueKind.Array:
                writer.WriteStartArray(); foreach (var item in value.EnumerateArray()) WriteCanonical(writer, item); writer.WriteEndArray(); break;
            case JsonValueKind.String: writer.WriteStringValue(value.GetString()); break;
            case JsonValueKind.Number:
                if (!value.TryGetInt64(out var integer)) throw new InvalidDataException("Nonintegral protocol input value");
                writer.WriteNumberValue(integer); break;
            case JsonValueKind.True: writer.WriteBooleanValue(true); break;
            case JsonValueKind.False: writer.WriteBooleanValue(false); break;
            case JsonValueKind.Null: writer.WriteNullValue(); break;
            default: throw new InvalidDataException("Unsupported protocol input value");
        }
    }
}
