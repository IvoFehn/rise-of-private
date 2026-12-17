using System.Security.Cryptography;
using System.Text.Json;

namespace Rok.ProtocolInputs;

/// <summary>Immutable original data and retained configuration for a recovery
/// candidate. This establishes source values, never replacement UI witnesses,
/// original queue semantics, or a fresh native gameplay acceptance.</summary>
public sealed class VerifiedNativeRuleInput
{
    public const string OriginalExcelSha256 = "4a2976ebbb6e5329ba82bb9aeb019f7265185d516fcf04f35032125d7028ae59";
    public const string OriginalCatalogSha256 = "786e1ccd4e07cdadf5443b1b37d995556ae6fe65448b857867686d28bbd3972b";
    public const string RetainedBaseSha256 = "fe6aa8e8f1e72b3e92023202fa67c4a0a63e21d95c23be43e1e62671edd9877b";
    public const string RetainedFeatureSha256 = "5ead5e145bb3b8a3bcb5e861bb1938af579cc470ea53f7f329617e2dfc8fb99b";
    private readonly JsonElement _base;
    private readonly JsonElement _feature;
    private readonly Dictionary<string, JsonElement> _tables;
    public string ProtocolSchemaSha256 { get; }
    public string CatalogSha256 => OriginalCatalogSha256;
    public string BaseSha256 => RetainedBaseSha256;
    public string FeatureSha256 => RetainedFeatureSha256;
    public bool NativeGameplayAccepted => false;
    public bool MissingHistoricalWitnessesRecreated => false;
    public bool OriginalQueueRulesKnown => false;
    public JsonElement BaseConfiguration => _base;
    public JsonElement FeatureConfiguration => _feature;

    private VerifiedNativeRuleInput(VerifiedNativeProtocolInput protocol, JsonElement baseRules,
        JsonElement featureRules, Dictionary<string, JsonElement> tables)
    { ProtocolSchemaSha256 = protocol.FileSha256; _base = baseRules; _feature = featureRules; _tables = tables; }

    public static VerifiedNativeRuleInput Load(VerifiedNativeProtocolInput protocol, string clientRoot,
        string cataloguePath, string baseRulesPath, string featureRulesPath)
    {
        ArgumentNullException.ThrowIfNull(protocol);
        // Authenticate the source independently of a lost generated manifest.
        using (var stream = File.OpenRead(Path.Combine(clientRoot, "MASS_Data", "StreamingAssets", "exceldata.bin")))
            if (Hash(SHA256.HashData(stream)) != OriginalExcelSha256)
                throw new InvalidDataException("Original client Excel input differs");
        var catalog = ReadPinned(cataloguePath, OriginalCatalogSha256);
        var baseBytes = ReadPinned(baseRulesPath, RetainedBaseSha256);
        var featureBytes = ReadPinned(featureRulesPath, RetainedFeatureSha256);
        using var baseDoc = JsonDocument.Parse(baseBytes);
        using var featureDoc = JsonDocument.Parse(featureBytes);
        if (baseDoc.RootElement.GetProperty("clientBuild").GetString() != VerifiedNativeProtocolInput.ClientVersion ||
            featureDoc.RootElement.GetProperty("clientBuild").GetString() != VerifiedNativeProtocolInput.ClientVersion ||
            baseDoc.RootElement.GetProperty("revision").GetString() != "staged-native-scout-construction-v898" ||
            featureDoc.RootElement.GetProperty("revision").GetString() != "candidate-native-stable-and-archery-construction")
            throw new InvalidDataException("Retained recovery rule revision differs");
        using var catalogue = JsonDocument.Parse(catalog);
        var tables = catalogue.RootElement.GetProperty("tables").EnumerateArray()
            .ToDictionary(t => t.GetProperty("name").GetString()!, t => t.Clone(), StringComparer.Ordinal);
        if (tables.Count != 1347) throw new InvalidDataException("Complete original catalogue required");
        return new(protocol, baseDoc.RootElement.Clone(), featureDoc.RootElement.Clone(), tables);
    }

    public Dictionary<string, JsonElement>[] Table(string name, bool schemaZero = false)
    {
        if (!_tables.TryGetValue(name, out var table)) throw new InvalidDataException("Missing original table: " + name);
        var columns = table.GetProperty("columns").EnumerateArray().Select(c => c.GetProperty("name").GetString()!).ToArray();
        if (columns.Distinct(StringComparer.Ordinal).Count() != columns.Length) throw new InvalidDataException("Ambiguous original columns");
        var result = new List<Dictionary<string, JsonElement>>();
        foreach (var row in table.GetProperty("rows").EnumerateArray())
        {
            if (row.GetArrayLength() != columns.Length) throw new InvalidDataException("Incomplete original table row");
            var mapped = columns.Select((column, index) => (column, value: row[index]))
                .ToDictionary(x => x.column, x => x.value, StringComparer.Ordinal);
            if (!schemaZero || mapped["Schema"].GetInt64() == 0) result.Add(mapped);
        }
        return result.ToArray();
    }

    public Dictionary<string, JsonElement> Row(string table, params (string Field, long Value)[] keys)
        => Table(table).Single(row => keys.All(k => row[k.Field].GetInt64() == k.Value));
    private static byte[] ReadPinned(string path, string expected)
    {
        var bytes = File.ReadAllBytes(path);
        if (Hash(SHA256.HashData(bytes)) != expected) throw new InvalidDataException("Retained recovery input differs: " + Path.GetFileName(path));
        return bytes;
    }
    private static string Hash(byte[] hash) => Convert.ToHexString(hash).ToLowerInvariant();
}
