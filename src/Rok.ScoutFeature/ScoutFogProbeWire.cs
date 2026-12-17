using Rok.NativeFogV981;
using System.Text.Json;

// Protocol diagnostic only. These cells are deliberately chosen test data,
// not an original player's starting fog or an exploration/reward rule.
public sealed class ScoutFogProbeWire : IDisposable
{
    private readonly VersionedProtocolAdapter _protocol;
    private readonly string _trigger;
    private NativeFogRaster _raster = NativeFogRaster.AllOpen(400)
        .WithCell(7, 13, false).WithCell(13, 7, false);
    private bool _sent;
    private readonly object _gate = new();
    private readonly NativeFogStore? _store;
    private long? _player;
    private long _cursor;
    private long _pendingCursor;
    private const string Geometry = "native-1.1.12.20:world7200:territory18:side400";

    public ScoutFogProbeWire(VersionedProtocolAdapter protocol, string fixturePath)
    {
        _protocol = protocol;
        using var document = JsonDocument.Parse(File.ReadAllBytes(fixturePath));
        var f = document.RootElement;
        if (protocol.Version != "1.1.12.20" ||
            protocol.ApiId("ApiUpdateFogInfoNtf") != 1039 ||
            !f.GetProperty("diagnosticOnly").GetBoolean() ||
            f.GetProperty("side").GetInt32() != 400 ||
            f.GetProperty("width").GetInt32() != 7200 ||
            f.GetProperty("territoryUnit").GetInt32() != 18 ||
            f.GetProperty("fogTileSize").GetInt32() != 18)
            throw new InvalidDataException("Explicit consistent geometry diagnostic required.");
        _trigger = Path.GetFullPath(f.GetProperty("triggerPath").GetString()!);
        var root = Path.GetFullPath("../ROK_Local_Test/features/scout-exploration/");
        if (!_trigger.StartsWith(root, StringComparison.OrdinalIgnoreCase) || File.Exists(_trigger))
            throw new InvalidDataException("Fresh private diagnostic trigger required.");
        if (f.TryGetProperty("durable", out var durable) && durable.GetBoolean())
            _store = new NativeFogStore(Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION")
                ?? throw new InvalidDataException("Explicit PostgreSQL required for durable fog."),
                f.GetProperty("database").GetString()!);
    }

    public byte[]? Reply(VersionedProtocolAdapter.GatewayFrame request, long? playerId, INativeGameStore? actor = null)
    {
        if (request.ApiId != 1041) return null;
        if (playerId is not > 0 || request.ApiName != "ApiFogReq" ||
            !request.PayloadFullyKnown || request.PayloadHasDuplicateScalars ||
            request.Fields is { Count: > 0 })
            return _protocol.Frame("ApiCommAck", new Dictionary<string, object?>
                { ["Api"] = 1041, ["Code"] = 8 });
        lock (_gate)
        {
            var bytes = _raster.Export();
            if (_store is not null)
            {
                var state = _store.ReadOwned(actor, playerId.Value, 1);
                if (state is null || state.Side != 400 || state.Geometry != Geometry)
                    return _protocol.Frame("ApiCommAck", new Dictionary<string, object?>
                        { ["Api"] = 1041, ["Code"] = 8 });
                if (_player is not null && _player != state.PlayerId)
                    throw new InvalidDataException("Fog connection identity changed.");
                _player = state.PlayerId; _cursor = state.Cursor; bytes = state.Raster.Export();
            }
            return [.. _protocol.Frame("ApiCommAck", new Dictionary<string, object?>
                        { ["Api"] = 1041, ["Code"] = 1 }),
                    .. _protocol.Frame("ApiFogInfoNewNtf", new Dictionary<string, object?>
                        { ["Width"] = 7200, ["Height"] = 7200, ["FogTileSize"] = 18,
                          ["ServerId"] = 1, ["Unlocked"] = bytes })];
        }
    }

    public byte[]? PollDiagnosticUpdate()
    {
        lock (_gate)
        {
            if (_store is not null)
            {
                if (_player is not > 0) return null;
                if (!_sent && File.Exists(_trigger))
                {
                    if (File.ReadAllText(_trigger) != "open:7:13\n")
                        throw new InvalidDataException("Invalid diagnostic command.");
                    _store.Reveal(_player.Value, 1, "diagnostic:" + Path.GetFileName(Path.GetDirectoryName(_trigger)),
                        Geometry, new[] { new NativeFogStore.Cell(7, 13) });
                    _sent = true;
                }
                var events = _store.Changes(_player.Value, 1, _cursor);
                if (events.Length == 0) return null;
                _pendingCursor = events[0].Cursor;
                return _protocol.Frame("ApiUpdateFogInfoNtf", new Dictionary<string, object?>
                {
                    ["Unlocked"] = events[0].Cells.Select(c => (object)new Dictionary<string, object?>
                        { ["X"] = c.X, ["Y"] = c.Y }).ToArray()
                });
            }
            if (_sent || !File.Exists(_trigger)) return null;
            if (File.ReadAllText(_trigger) != "open:7:13\n")
                throw new InvalidDataException("Invalid diagnostic command.");
            var bytes = _protocol.Frame("ApiUpdateFogInfoNtf", new Dictionary<string, object?>
            {
                ["Unlocked"] = new object[] { new Dictionary<string, object?>
                    { ["X"] = 7, ["Y"] = 13 } }
            });
            _raster = _raster.WithCell(7, 13, true);
            _sent = true;
            return bytes;
        }
    }

    public void ConfirmDelivery()
    {
        lock (_gate)
        {
            if (_pendingCursor > _cursor) _cursor = _pendingCursor;
            _pendingCursor = 0;
        }
    }

    public void Dispose() => _store?.Dispose();

    public static void InstallDiagnosticFixture(string fixturePath)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(fixturePath));
        var f = document.RootElement;
        if (!f.GetProperty("diagnosticOnly").GetBoolean() || !f.GetProperty("durable").GetBoolean() ||
            f.GetProperty("originalInitialFogPolicyKnown").GetBoolean())
            throw new InvalidDataException("Only an explicitly unknown-policy diagnostic fixture may be installed.");
        using var store = new NativeFogStore(Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION")!,
            f.GetProperty("database").GetString()!);
        var raster = NativeFogRaster.AllOpen(400).WithCell(7, 13, false).WithCell(13, 7, false);
        foreach (var player in new long[] { 1, 2 })
            store.InstallKnownState(player, 1, raster, Geometry, "diagnostic-asymmetric-snapshot-not-original-initial-fog");
        Console.WriteLine("SCOUT_FOG_DIAGNOSTIC_FIXTURE_INSTALLED players=2 initialPolicyKnown=false");
    }

    public static void DurableComponentTest(string fixturePath)
    {
        InstallDiagnosticFixture(fixturePath);
        using var document = JsonDocument.Parse(File.ReadAllText(fixturePath));
        var db = document.RootElement.GetProperty("database").GetString()!;
        using var store = new NativeFogStore(Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION")!, db);
        void Need(bool ok, string message) { if (!ok) throw new InvalidDataException(message); }
        void Denied(Action action)
        {
            try { action(); } catch (InvalidDataException) { return; }
            throw new InvalidDataException("Invalid fog mutation was accepted.");
        }
        Need(store.Read(3, 1) is null, "Unknown character acquired fabricated fog.");
        Denied(() => store.Reveal(3, 1, "missing", Geometry, new[] { new NativeFogStore.Cell(7, 13) }));
        Denied(() => store.Reveal(2, 1, "bad-geometry", "wrong", new[] { new NativeFogStore.Cell(7, 13) }));
        Denied(() => store.Reveal(2, 1, "bad-cell", Geometry, new[] { new NativeFogStore.Cell(400, 13) }));
        try { store.Reveal(2, 1, "rollback", Geometry, new[] { new NativeFogStore.Cell(7, 13) }, true); }
        catch (InvalidOperationException) { }
        Need(store.Read(2, 1)!.Revision == 0 && store.Changes(2, 1, 0).Length == 0,
            "Failed transaction left fog or notification committed.");
        var changes = Enumerable.Range(0, 8).Select(_ => Task.Run(() =>
            store.Reveal(2, 1, "same-command", Geometry, new[] { new NativeFogStore.Cell(7, 13) }))).ToArray();
        Task.WaitAll(changes);
        Need(changes.Count(c => !c.Result.Replayed) == 1 && store.Changes(2, 1, 0).Length == 1,
            "Concurrent command produced multiple events.");
        Denied(() => store.Reveal(2, 1, "same-command", Geometry, new[] { new NativeFogStore.Cell(13, 7) }));
        var noop = store.Reveal(2, 1, "different-command-already-open", Geometry, new[] { new NativeFogStore.Cell(7, 13) });
        Need(noop.Cursor == 0 && noop.Cells.Length == 0 && store.Changes(2, 1, 0).Length == 1,
            "Already open cell produced another event.");
        using var reopened = new NativeFogStore(Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION")!, db);
        var beta = reopened.Read(2, 1)!;
        var alpha = reopened.Read(1, 1)!;
        Need(beta.Raster.IsOpen(7, 13) && !beta.Raster.IsOpen(13, 7) && beta.Revision == 1 &&
            !alpha.Raster.IsOpen(7, 13) && alpha.Revision == 0, "Reopened store lost ownership or progress.");
        InstallDiagnosticFixture(fixturePath);
        Need(store.Read(2, 1)!.Revision == 1, "Repeated fixture installation reset progress.");
        Console.WriteLine("SCOUT_FOG_DURABLE_COMPONENT_OK rollback=true concurrentCommands=8 events=1 replay=true conflict=denied bounds=denied ownership=true reopen=true");
    }

    public byte[] CompleteWorldGeometry(byte[] reply)
    {
        using var result = new MemoryStream();
        var offset = 0;
        while (offset < reply.Length)
        {
            if (!_protocol.TryDecodeFrame(reply.AsSpan(offset), out var frame, out var used) || used <= 0)
                throw new InvalidDataException("Complete gateway frames required.");
            var original = reply.AsSpan(offset, used);
            if (frame is { ApiId: 1002, ApiName: "ApiEnterWorldMapAck", Fields: { } fields })
            {
                if (!frame.PayloadFullyKnown || frame.PayloadHasDuplicateScalars ||
                    !_protocol.Frame(frame.ApiName, fields).AsSpan().SequenceEqual(original) ||
                    Convert.ToInt32(fields["Width"]) != 7200 || Convert.ToInt32(fields["Height"]) != 7200)
                    throw new InvalidDataException("Lossless exact geometry frame required.");
                var completed = new Dictionary<string, object?>(fields)
                    { ["TerritoryGridWidth"] = 18, ["TerritoryGridHeight"] = 18 };
                // Grid units and radius have different roles. Preserve them.
                result.Write(_protocol.Frame(frame.ApiName, completed));
            }
            else result.Write(original);
            offset += used;
        }
        return result.ToArray();
    }

    public static void ComponentTest(string schemaPath, string fixturePath)
    {
        var p = new VersionedProtocolAdapter(schemaPath);
        var wire = new ScoutFogProbeWire(p, fixturePath);
        var bytes = p.Frame("ApiFogReq", new Dictionary<string, object?>());
        if (!p.TryDecodeFrame(bytes, out var request, out var used) || request is null || used != bytes.Length)
            throw new InvalidDataException("Request decode failed.");
        var snapshot = wire.Reply(request, 2)!;
        p.TryDecodeFrame(snapshot, out _, out var first);
        if (!p.TryDecodeFrame(snapshot.AsSpan(first), out var fog, out _) || fog is null || fog.ApiId != 1042)
            throw new InvalidDataException("Snapshot notification missing.");
        var raster = new NativeFogRaster(400, (byte[])fog.Fields!["Unlocked"]!);
        if (raster.ByteCount != 20000 || raster.ClosedCells() != 2 ||
            raster.IsOpen(7, 13) || raster.IsOpen(13, 7) || !raster.IsOpen(7, 14) ||
            wire.PollDiagnosticUpdate() != null)
            throw new InvalidDataException("Asymmetric snapshot or inactive command failed.");
        var denial = wire.Reply(request, null)!;
        if (!p.TryDecodeFrame(denial, out var denied, out var denialLength) || denied is null ||
            denialLength != denial.Length || Convert.ToInt32(denied.Fields!["Code"]) != 8)
            throw new InvalidDataException("Unauthenticated request not denied.");
        // Exercise the actual notification and ensure the transposed control
        // remains closed. This uses an isolated component trigger, never live.
        File.WriteAllText(wire._trigger, "open:7:13\n");
        try
        {
            var update = wire.PollDiagnosticUpdate()!;
            if (!p.TryDecodeFrame(update, out var notification, out var updateLength) || notification is null ||
                notification.ApiId != 1039 || updateLength != update.Length ||
                !wire._raster.IsOpen(7, 13) || wire._raster.IsOpen(13, 7) ||
                wire._raster.ClosedCells() != 1 || wire.PollDiagnosticUpdate() != null)
                throw new InvalidDataException("Exactly once asymmetric notification failed.");
        }
        finally { File.Delete(wire._trigger); }
        var passthrough = p.Frame("ApiCommAck", new Dictionary<string, object?> { ["Api"] = 1041, ["Code"] = 8 });
        if (!wire.CompleteWorldGeometry(passthrough).AsSpan().SequenceEqual(passthrough))
            throw new InvalidDataException("Unrelated frame altered.");
        Console.WriteLine("SCOUT_FOG_COMPONENT_OK snapshot=20000 closed=2 update=1039 remaining=1 unauthenticated=denied duplicate=none");
    }
}
