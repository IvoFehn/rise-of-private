using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Rok.Inventory;
using Rok.Persistence;

namespace Rok.Progression;

// Only the original successful callback's hero transformation is implemented
// here. Ownership, payment, atomic commit and transport admission belong to
// the transaction/gateway. Constructing a projection never accepts an action.
public sealed class NativeTalentPageProjection
{
    public const string Source = "native-talent-page-callback-projection-v1";
    public const string StaticContractSha = "5de6da334487b0464f7f6356108871b456858f043498704d8ef8512fe8fa4b16";
    public const string ConfirmationContractSha = "9c4af72e253fb7097ac5063cbc75798e13f60a19d12febb76479c8519fd162eb";
    private readonly string _staticPath, _confirmationPath;
    private readonly NativeNormalTalentRules _normal;
    private readonly Dictionary<int, NativeNormalTalentNode> _nodes;

    public NativeTalentPageProjection(string staticContractPath, string confirmationContractPath, NativeNormalTalentRules normal)
    {
        _staticPath = Path.GetFullPath(staticContractPath);
        _confirmationPath = Path.GetFullPath(confirmationContractPath);
        _normal = normal;
        _nodes = normal.Nodes.ToDictionary(n => n.Id);
        CheckPins();
        using var original = JsonDocument.Parse(File.ReadAllBytes(_staticPath));
        using var confirmation = JsonDocument.Parse(File.ReadAllBytes(_confirmationPath));
        var a = original.RootElement; var b = confirmation.RootElement;
        if (!a.GetProperty("verified").GetBoolean() || !a.GetProperty("staticOnly").GetBoolean() ||
            !a.GetProperty("exactOriginalPageActionCallbacksAccepted").GetBoolean() ||
            a.GetProperty("translatedOriginalHandlerCases").GetInt32() != 80 ||
            !b.GetProperty("verified").GetBoolean() || !b.GetProperty("staticOnly").GetBoolean() ||
            !b.GetProperty("originalConfirmationBranchesAccepted").GetBoolean() ||
            b.GetProperty("buyTrueOriginalHandlerCases").GetInt32() != 56 ||
            b.GetProperty("originalTalentRenameCases").GetInt32() != 72 ||
            a.GetProperty("nativePageActionsAccepted").GetBoolean() || b.GetProperty("nativePageActionsAccepted").GetBoolean())
            throw new InvalidDataException("Exact original callback and confirmation contracts required");
    }

    public NativeTalentPageProjectionResult Project(NativeHeroDocument before, NativeTalentPageCommand request, NativeHeroDocumentCodec codec)
    {
        CheckPins();
        if (codec.Validate(before.Json, before.RealmSchema) != before)
            throw new InvalidDataException("Talent page input metadata differs");
        if (before.HeroId != request.HeroId || before.RealmSchema != 0)
            throw new NativeTalentUnavailableException("Owned normal hero/page projection required");
        var state = JsonNode.Parse(before.Json)!.AsObject();
        if (state["Locked"]?.GetValue<bool>() != false || state["State"]?.GetValue<int>() != 1)
            throw new NativeTalentUnavailableException("Normal playable hero unavailable");
        var pages = state["Pages"]?.AsArray() ?? throw new InvalidDataException("Normal talent pages absent");
        if (pages.Count != 3 || !pages.Select(p => p!["PageIdx"]!.GetValue<int>()).Order().SequenceEqual(new[] { 0, 1, 2 }))
            throw new NativeTalentUnavailableException("Three original normal pages required");
        var earned = state["TalentPoints"]!.GetValue<int>();
        foreach (var page in pages)
        {
            var levels = page!["Talents"]!.AsArray().ToDictionary(t => t!["Id"]!.GetValue<int>(), t => t!["Level"]!.GetValue<int>());
            foreach (var pair in levels)
                if (!_normal.IsAllowed(before.HeroId, pair.Key) || pair.Value > _nodes[pair.Key].MaxLevel ||
                    _nodes[pair.Key].Prerequisites.Any(p => levels.GetValueOrDefault(p) < _nodes[p].MaxLevel))
                    throw new InvalidDataException("Stored page violates original talent tree/cap/prerequisites");
            if (levels.Values.Sum(n => (long)n) > earned)
                throw new InvalidDataException("Stored page exceeds earned point budget");
        }
        var target = request.PageIdx ?? state["CurrentPage"]!.GetValue<int>();
        var selected = pages.Single(p => p!["PageIdx"]!.GetValue<int>() == target)!.AsObject();
        switch (request.Api)
        {
            case 376: selected["Talents"] = new JsonArray(); break;
            case 377: state["CurrentPage"] = target; break;
            case 394: selected["PageName"] = request.Name; break;
            default: throw new InvalidDataException("Original page action API required");
        }
        var after = codec.Validate(state.ToJsonString(), before.RealmSchema);
        return new(before.Sha256, request, target, after, request.Api != 394);
    }

    private void CheckPins()
    {
        if (NativeItemDocumentCodec.Hash(File.ReadAllBytes(_staticPath)) != StaticContractSha ||
            NativeItemDocumentCodec.Hash(File.ReadAllBytes(_confirmationPath)) != ConfirmationContractSha)
            throw new InvalidDataException("Original page callback evidence changed");
    }
}

// Presence of optional fields is retained. No WarBook name length constraint,
// trimming, normalization or server name policy is invented by this codec.
public sealed class NativeTalentPageCommand
{
    public int Api { get; }
    public int HeroId { get; }
    public int? PageIdx { get; }
    public bool? Buy { get; }
    public string? Name { get; }
    public string Json { get; }
    public string Sha256 { get; }
    private NativeTalentPageCommand(int api, int heroId, int? pageIdx, bool? buy, string? name)
    {
        if (heroId < 1 || pageIdx is < 0 or > 2)
            throw new ArgumentOutOfRangeException(nameof(heroId), "Positive owned hero and normal page0..2 required");
        Api = api; HeroId = heroId; PageIdx = pageIdx; Buy = buy; Name = name;
        using var stream = new MemoryStream();
        using (var w = new Utf8JsonWriter(stream))
        {
            w.WriteStartObject(); if (buy.HasValue) w.WriteBoolean("Buy", buy.Value);
            w.WriteNumber("Id", heroId); if (name is not null) w.WriteString("Name", name);
            if (pageIdx.HasValue) w.WriteNumber("PageIdx", pageIdx.Value); w.WriteEndObject();
        }
        Json = Encoding.UTF8.GetString(stream.ToArray()); Sha256 = NativeItemDocumentCodec.Hash(Json);
    }

    public static NativeTalentPageCommand Restore(int api, string json)
    {
        var fields = api switch
        {
            376 => new[] { "Id", "Buy", "PageIdx" },
            377 => new[] { "Id", "PageIdx", "Buy" },
            394 => new[] { "Id", "PageIdx", "Name" },
            _ => throw new InvalidDataException("Only original page APIs376/377/394 admitted")
        };
        using var d = JsonDocument.Parse(json); var r = d.RootElement;
        if (r.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Original page request object required");
        var names = r.EnumerateObject().Select(p => p.Name).ToArray();
        if (names.Distinct(StringComparer.Ordinal).Count() != names.Length || names.Except(fields, StringComparer.Ordinal).Any() ||
            !names.Contains("Id") || api == 376 && !names.Contains("Buy") || api != 376 && !names.Contains("PageIdx") ||
            api == 394 && !names.Contains("Name"))
            throw new InvalidDataException("Missing/duplicate or out-of-scope original page fields; remote AsId/PlyId policy remains unadmitted");
        var hero = r.GetProperty("Id").GetInt32();
        int? page = r.TryGetProperty("PageIdx", out var p) ? p.GetInt32() : null;
        bool? buy = r.TryGetProperty("Buy", out var b) ? b.GetBoolean() : null;
        string? name = null;
        if (api == 394)
        {
            var n = r.GetProperty("Name");
            if (n.ValueKind != JsonValueKind.String) throw new InvalidDataException("Original page name must be a string");
            name = n.GetString()!;
            _ = new UTF8Encoding(false, true).GetBytes(name);
        }
        return new(api, hero, page, buy, name);
    }
}

public sealed record NativeTalentPageProjectionResult(string InputSha256, NativeTalentPageCommand Request, int ResolvedPageIdx, NativeHeroDocument Hero, bool PaymentDecisionRequired);
