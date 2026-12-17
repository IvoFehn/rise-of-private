using System.Text.Json;
using Rok.CityUpgradeV286;
using Rok.ConstructionV231;
using Rok.ProtocolInputs;

// Opt-in candidate admission only. Does not assert native gameplay acceptance
// or change construction, training, queue policy, or captured historical jobs.
public static class NativeOrdinaryMilitaryUpgradeAdmission
{
    public const string Revision = "native-ordinary-stable-archery-level2-r1";

    public static CityUpgradeRules Apply(CityUpgradeRules previous, byte[] admission)
    {
        using var document = JsonDocument.Parse(admission);
        var root = document.RootElement;
        var policy = root.GetProperty("nativeOrdinaryMilitaryUpgrades");
        if (!Fields(root, "clientBuild", "nativeOrdinaryMilitaryUpgrades") ||
            root.GetProperty("clientBuild").GetString() != VerifiedNativeProtocolInput.ClientVersion ||
            !Fields(policy, "revision", "schema", "admittedUpgradeRows", "catalogueSha256", "maxActive", "overrides", "originalQueueRulesAccepted") ||
            policy.GetProperty("revision").GetString() != Revision || policy.GetProperty("schema").GetInt32() != 0 ||
            !policy.GetProperty("admittedUpgradeRows").EnumerateArray().Select(x => x.GetInt32()).SequenceEqual(new[] { 1002, 1102 }) ||
            policy.GetProperty("catalogueSha256").GetString() != VerifiedNativeRuleInput.OriginalCatalogSha256 ||
            previous.Original.CatalogHash != VerifiedNativeRuleInput.OriginalCatalogSha256 ||
            previous.Original.MaxActive != 1 || policy.GetProperty("maxActive").GetInt32() != 1 ||
            policy.GetProperty("overrides").GetArrayLength() != 0 || policy.GetProperty("originalQueueRulesAccepted").GetBoolean())
            throw new InvalidDataException("Exact opt-in ordinary Stable/Archery level2 admission required");

        // Canonical object hashes of complete physical Schema0 rows, read from
        // the pinned catalogue. Bind every column (including ZoneX/LC/model/
        // Enable/special fields), both prior levels, and whole CountLimit rows.
        foreach (var (type, level, expected) in new[]
        {
            (10, 1, "792ed9bc06d701a2ecb5eddb710ef6fcc6f034189f177c956b7217bf084c12a8"),
            (10, 2, "370a8dcdb423609fe042fdb8053f80bec4ef4cf593ba817f5ab67e6cb00f67a3"),
            (11, 1, "acc8140cc9bcc4e4cfc395b042f3c6e752ee0d2f17e6322899866efbfcded4f4"),
            (11, 2, "2744e186965382d888b9ac20ed817ff9f6bd4a967a8f0f25e360c17848924d63")
        })
            RequireRow(previous.Row(type, level), expected);
        foreach (var (type, expected) in new[]
        {
            (10, "10d20198dce2b6b78207e73b0030ec96985c9456e57ac1c9f910e2044120bb58"),
            (11, "77d0337dc92aa135c2a1c679a7745abba8dec7e54c739137deacc3116cbd964f")
        })
        {
            if (!previous.Original.Limits.TryGetValue(type, out var limit))
                throw new InvalidDataException("Original military count-limit row absent");
            RequireRow(limit, expected);
        }

        // Bind the prior rule lineage and exact opt-in bytes. No durable job is
        // rewritten: the unchanged store validates its captured revision/hash.
        var hash = ConstructionRules.Hash(admission);
        var lineage = ConstructionRules.TermsHash(JsonSerializer.SerializeToElement(new
        {
            previousRevision = previous.Original.Revision,
            previousGlobalHash = previous.Original.GlobalHash,
            previousExtensionRevision = previous.Original.ExtensionRevision,
            previousExtensionHash = previous.Original.ExtensionHash,
            admissionHash = hash
        }));
        return previous with
        {
            AdmittedRows = previous.AdmittedRows.Concat(new[] { 1002, 1102 }.Where(id => !previous.AdmittedRows.Contains(id))).ToArray(),
            Original = previous.Original with
            {
                Revision = previous.Original.Revision + ":" + Revision,
                GlobalHash = lineage, ExtensionRevision = Revision, ExtensionHash = hash
            }
        };
    }

    private static void RequireRow(Dictionary<string, JsonElement> row, string expected)
    {
        if (ConstructionRules.TermsHash(JsonSerializer.SerializeToElement(row)) != expected)
            throw new InvalidDataException("Complete original military row differs");
    }

    private static bool Fields(JsonElement value, params string[] names) =>
        value.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal)
            .SequenceEqual(names.Order(StringComparer.Ordinal));
}
