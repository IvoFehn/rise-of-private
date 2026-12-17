using System.Globalization;
using System.Text.RegularExpressions;
using Rok.Persistence;

// Unbound diagnostic component. This does not create a scenario, charge costs,
// implement eligibility, or supply original server rules. A diagnostic host must
// explicitly provide one existing, owned, unexpired fixture. Production routing
// does not instantiate this class.
public sealed class DiagnosticNativeScenarioStart
{
    private readonly VersionedProtocolAdapter _protocol;
    private readonly NativeDungeonSession _fixture;
    private readonly TimeProvider _clock;

    public DiagnosticNativeScenarioStart(VersionedProtocolAdapter protocol,
        NativeDungeonSession fixture, TimeProvider? clock = null)
    {
        if (protocol.Version != "1.1.12.20" || !protocol.CompleteRegistry ||
            protocol.ApiId("ApiStartScenarioReq") != 3020 ||
            protocol.ApiId("ApiStartScenarioAck") != 3021)
            throw new InvalidDataException("Original Scenario registration required");
        if (fixture.Source != "fixture-only" || fixture.DungeonType != 1 ||
            fixture.CfgId != 8001 || fixture.AccountId <= 0 || fixture.CharacterId <= 0 ||
            fixture.CharacterId > long.MaxValue - 1_000_000 || fixture.Revision <= 0 ||
            fixture.Status != "active" || fixture.CreatedMs <= 0 ||
            fixture.ExpiresMs <= fixture.CreatedMs ||
            !Regex.IsMatch(fixture.Session, "^rok-dungeon-[a-f0-9]{32}$", RegexOptions.CultureInvariant) ||
            !Regex.IsMatch(fixture.RuleSha256, "^[a-f0-9]{64}$", RegexOptions.CultureInvariant))
            throw new InvalidDataException("Explicit Scenario8001 diagnostic fixture required");
        _protocol = protocol;
        _fixture = fixture;
        _clock = clock ?? TimeProvider.System;
    }

    // Null means no diagnostic reply. Caller must retain its normal error path.
    // Authorization is re-read from the connection's actor for every request;
    // payload account IDs and session IDs cannot select another actor.
    public byte[]? TryReply(NativeGatewaySession gateway,
        VersionedProtocolAdapter.GatewayFrame request)
    {
        if (!gateway.HasLiveGame || gateway.Actor is not INativeDungeonRouting actor ||
            !actor.DungeonRoutingEnabled || request.ApiId != 3020 ||
            request.ApiName != "ApiStartScenarioReq" || !request.PayloadFullyKnown ||
            request.PayloadHasDuplicateScalars || request.Fields is not { } fields ||
            fields.Keys.Any(k => k is not ("CfgID" or "EventId")) ||
            fields.GetValueOrDefault("CfgID") is not int cfg || cfg != _fixture.CfgId ||
            fields.TryGetValue("EventId", out var eventId) && eventId is not "")
            return null;
        var now = _clock.GetUtcNow().ToUnixTimeMilliseconds();
        if (now < _fixture.CreatedMs || now >= _fixture.ExpiresMs ||
            gateway.AccountUid != _fixture.AccountId.ToString(CultureInfo.InvariantCulture) ||
            gateway.PlayerId != checked(1_000_000 + _fixture.CharacterId))
            return null;
        var authorized = actor.AuthorizeDungeonSession(_fixture.Session);
        if (authorized != _fixture || !gateway.HasLiveGame ||
            _clock.GetUtcNow().ToUnixTimeMilliseconds() >= _fixture.ExpiresMs)
            return null;
        // State2/type1 and IsExistDungeon=false admit the original new Scenario
        // path in the isolated original-function gate. They are diagnostic
        // controls, not a reconstruction of server readiness or replay rules.
        return _protocol.Frame("ApiStartScenarioAck", new Dictionary<string, object?>
        {
            ["Info"] = new Dictionary<string, object?>
            {
                ["CfgID"] = cfg, ["Session"] = authorized.Session,
                ["State"] = 2, ["Type"] = 1
            },
            ["IsExistDungeon"] = false
        });
    }
}
