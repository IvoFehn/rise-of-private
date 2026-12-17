using System.Data;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Npgsql;
using Rok.Inventory;

// Optional single-session acceptance fault. Ordinary gameplay never enables it.
// Only a new isolated native-feature clone may lose one committed item's reply.
public sealed class NativeItemResponseFault
{
    private readonly string? _database;
    private readonly string? _receipt;
    private readonly long _character;
    private readonly int _api;
    private readonly (int Id,long Count)[] _items = [];
    private int _taken;

    public NativeItemResponseFault()
    {
        var config = Environment.GetEnvironmentVariable("ROK_NATIVE_ITEM_CUT_CONFIG");
        if (string.IsNullOrEmpty(config)) return;
        var root = Path.GetFullPath(Path.Combine(Environment.GetEnvironmentVariable("ROK_LANDING_ROOT")
            ?? throw new InvalidDataException("Owned workspace required"), "local/recovery"));
        string OwnedPath(string value)
        {
            var path = Path.GetFullPath(value);
            if (!path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Fault inputs must stay in the recovery workspace");
            return path;
        }
        config = OwnedPath(config);
        using var document = JsonDocument.Parse(File.ReadAllBytes(config));
        var settings = document.RootElement;
        var statePath = OwnedPath(settings.GetProperty("stateReceipt").GetString()!);
        using var stateDocument = JsonDocument.Parse(File.ReadAllBytes(statePath));
        var state = stateDocument.RootElement;
        _database = state.GetProperty("database").GetString();
        if (!System.Text.RegularExpressions.Regex.IsMatch(_database ?? "", "^rok_dgwt_[a-f0-9]{32}$") ||
            state.GetProperty("purpose").GetString() != "native-feature" ||
            !state.GetProperty("cloneVerified").GetBoolean() ||
            state.GetProperty("parentDatabase").GetString() == _database)
            throw new InvalidDataException("Verified isolated native-feature clone required");
        _receipt = OwnedPath(settings.GetProperty("receipt").GetString()!);
        if (File.Exists(_receipt) || !Directory.Exists(Path.GetDirectoryName(_receipt)))
            throw new InvalidDataException("Fresh fault receipt required");
        _character = settings.GetProperty("character").GetInt64();
        _api = settings.GetProperty("api").GetInt32();
        _items = _api == 7993
            ? settings.GetProperty("items").EnumerateArray().Select(i =>
                (i.GetProperty("item").GetInt32(), i.GetProperty("count").GetInt64())).OrderBy(i => i.Item1).ToArray()
            : [(settings.GetProperty("item").GetInt32(), settings.GetProperty("count").GetInt64())];
        if (_character < 1 || _api is not (100 or 101 or 7993) || _items.Length is <1 or >24 ||
            _items.Any(i => i.Id <1 || i.Count <1) || _items.Select(i => i.Id).Distinct().Count() != _items.Length)
            throw new InvalidDataException("Exact nonempty unique item fault target required");
    }

    private static bool Matches(VersionedProtocolAdapter.GatewayFrame frame,int api,(int Id,long Count)[] target)
    {
        if (frame.ApiId != api || !frame.PayloadFullyKnown || frame.PayloadHasDuplicateScalars || frame.Fields is null)
            return false;
        if (api is 100 or 101)
            return target.Length == 1 && frame.Fields.Count == 2 &&
                frame.Fields.GetValueOrDefault("Id") is int id && id == target[0].Id &&
                frame.Fields.GetValueOrDefault("Cnt") is long count && count == target[0].Count;
        if (api != 7993) return false;
        try
        {
            using var document = JsonDocument.Parse(JsonSerializer.Serialize(frame.Fields));
            var fields = document.RootElement;
            if (!fields.EnumerateObject().Select(p => p.Name).SequenceEqual(new[]{"Items"})) return false;
            var items = fields.GetProperty("Items").EnumerateArray().Select(item =>
            {
                if (!item.EnumerateObject().Select(p => p.Name).Order().SequenceEqual(new[]{"ItemCnt","ItemId"}))
                    throw new InvalidDataException("Exact ordinary resource item required");
                var text = item.GetProperty("ItemId").GetString();
                if (!int.TryParse(text,NumberStyles.None,CultureInfo.InvariantCulture,out var id) || id <1 ||
                    text != id.ToString(CultureInfo.InvariantCulture))
                    throw new InvalidDataException("Canonical original resource item ID required");
                var count = item.GetProperty("ItemCnt").GetInt64();
                if (count <1) throw new InvalidDataException("Positive exact resource item count required");
                return (Id:id,Count:count);
            }).OrderBy(i => i.Id).ToArray();
            return items.SequenceEqual(target.OrderBy(i => i.Id));
        }
        catch (Exception e) when(e is InvalidDataException or JsonException or InvalidOperationException or
            KeyNotFoundException or OverflowException or FormatException)
        { return false; }
    }

    public static int CheckTargets(VersionedProtocolAdapter protocol)
    {
        var checks = 0;
        void Check(bool condition,string why) { if(!condition) throw new InvalidDataException(why); checks++; }
        VersionedProtocolAdapter.GatewayFrame Decode(string api,Dictionary<string,object?> fields)
        {
            var bytes = protocol.Frame(api,fields);
            if(!protocol.TryDecodeFrame(bytes,out var frame,out var length) || length != bytes.Length)
                throw new InvalidDataException("Original fault-target frame roundtrip required");
            return frame!;
        }
        Dictionary<string,object?> Item(string id,object count) => new(){["ItemId"]=id,["ItemCnt"]=count};
        var batch = Decode("ApiBatchUseResourceItemsReq",new(){["Items"]=new[]{Item("19",2L)}});
        Check(Matches(batch,7993,[(19,2)]),"Exact original batch selected");
        Check(!Matches(batch,7993,[(19,1)]),"Different count cannot trigger cut");
        Check(!Matches(batch,7993,[(20,2)]),"Different item cannot trigger cut");
        Check(!Matches(batch,100,[(19,2)]),"Different API cannot trigger cut");
        Check(!Matches(batch with {PayloadFullyKnown=false},7993,[(19,2)]),"Unknown wire fields cannot trigger cut");
        Check(!Matches(batch with {PayloadHasDuplicateScalars=true},7993,[(19,2)]),"Duplicate wire scalars cannot trigger cut");
        Check(!Matches(batch with {Fields=null},7993,[(19,2)]),"Missing fields cannot trigger cut");
        var mixed = Decode("ApiBatchUseResourceItemsReq",new(){["Items"]=new[]{Item("19",2L),Item("1",1L)}});
        Check(Matches(mixed,7993,[(1,1),(19,2)]),"Exact mixed list matches independent of order");
        Check(!Matches(mixed,7993,[(19,2)]),"Partial list cannot trigger cut");
        Check(!Matches(batch,7993,[(19,2),(1,1)]),"Missing list member cannot trigger cut");
        foreach(var api in new[]{100,101})
        {
            var single = Decode(api==100?"ApiUseItemReq":"ApiItemBuyReq",new(){["Id"]=19,["Cnt"]=1L});
            Check(Matches(single,api,[(19,1)]),"Existing single-item fault preserved");
            Check(!Matches(single,api,[(19,2)]),"Single-item different count ignored");
            Check(!Matches(single with {PayloadHasDuplicateScalars=true},api,[(19,1)]),"Single duplicate scalar ignored");
        }
        foreach(var id in new[]{"019","+19","-19"," 19","19 ","x","2147483648"})
            Check(!Matches(new(7993,"ApiBatchUseResourceItemsReq",new Dictionary<string,object?>{["Items"]=new[]{Item(id,2L)}}),7993,[(19,2)]),"Noncanonical batch ID ignored");
        foreach(var count in new object[]{0L,-1L,1.5,"2"})
            Check(!Matches(new(7993,"ApiBatchUseResourceItemsReq",new Dictionary<string,object?>{["Items"]=new[]{Item("19",count)}}),7993,[(19,2)]),"Invalid batch count ignored");
        Check(!Matches(Decode("ApiBatchUseResourceItemsReq",new(){["Items"]=new[]{Item("19",1L),Item("19",1L)}}),7993,[(19,2)]),"Duplicate item entries not aggregated for fault");
        Check(!Matches(Decode("ApiBatchUseResourceItemsReq",new(){["Items"]=Array.Empty<object>()}),7993,[(19,2)]),"Empty batch ignored");
        Check(!Matches(new(7993,"ApiBatchUseResourceItemsReq",new Dictionary<string,object?>{["Items"]=new[]{new Dictionary<string,object?>{["ItemId"]="19",["ItemCnt"]=2L,["Type"]=4}}}),7993,[(19,2)]),"Choice-box fields cannot trigger ordinary resource cut");
        return checks;
    }

    public bool TryCut(TcpClient client, VersionedProtocolAdapter.GatewayFrame frame,
        INativeGameStore? actor, string operationKey, long itemEventId)
    {
        if (_receipt is null || Volatile.Read(ref _taken) != 0 || !Matches(frame,_api,_items))
            return false;
        if (actor is not PostgresNativeGameStore || actor.PlayerId != checked(1_000_000 + _character) ||
            !long.TryParse(actor.AppUid, out var account) || itemEventId <= 0 ||
            !System.Text.RegularExpressions.Regex.IsMatch(operationKey, "^[a-f0-9]{32}$"))
            throw new InvalidDataException("Committed authenticated item action required");
        if (client.Client.LocalEndPoint is not IPEndPoint local || !IPAddress.IsLoopback(local.Address) ||
            client.Client.RemoteEndPoint is not IPEndPoint remote || !IPAddress.IsLoopback(remote.Address))
            throw new InvalidDataException("Owned loopback socket required");
        var connection = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION")
            ?? throw new InvalidDataException("Owned database connection required"));
        if (connection.Database != _database || connection.Host != "127.0.0.1" || connection.Port != 15432)
            throw new InvalidDataException("Fault may only use its isolated clone");
        using var db = new NpgsqlConnection(connection.ConnectionString);
        db.Open();
        using var tx = db.BeginTransaction(IsolationLevel.RepeatableRead);
        using (var readOnly = new NpgsqlCommand("SET TRANSACTION READ ONLY", db, tx)) readOnly.ExecuteNonQuery();
        using var query = new NpgsqlCommand("""
            SELECT c.command::text,c.command_sha256,c.item_event_id
            FROM native_item_continuations c
            JOIN characters ch ON ch.id=c.character_id
            JOIN native_item_outbox o ON o.id=c.item_event_id AND o.character_id=c.character_id
            WHERE ch.account_id=$1 AND c.character_id=$2 AND c.operation_key=$3
            """, db, tx);
        query.Parameters.AddWithValue(account);
        query.Parameters.AddWithValue(_character);
        query.Parameters.AddWithValue(operationKey);
        using var row = query.ExecuteReader();
        if (!row.Read()) throw new InvalidDataException("No separately visible committed item continuation");
        var raw = row.GetString(0);
        var hash = row.GetString(1);
        var command = JsonSerializer.Deserialize<NativeItemContinuationCommand>(raw)
            ?? throw new InvalidDataException("Committed command missing");
        using var canonical = JsonDocument.Parse(raw);
        if (NativeItemDocumentCodec.Hash(NativeItemContinuationStore.Canonical(canonical.RootElement)) != hash ||
            command.AccountId != account || command.CharacterId != _character || command.OperationKey != operationKey ||
            row.GetInt64(2) != itemEventId || row.Read())
            throw new InvalidDataException("Exact committed command and event binding required");
        var committedItems = _api == 101
            ? new[]{(Id:command.Terms.GetProperty("Quote").GetProperty("ItemId").GetInt32(),Count:command.Terms.GetProperty("Count").GetInt64())}
            : command.Terms.GetProperty("Items").EnumerateArray().Select(i =>
                (Id:i.GetProperty("Quote").GetProperty("ItemId").GetInt32(),Count:i.GetProperty("Count").GetInt64())).OrderBy(i => i.Id).ToArray();
        if (command.Terms.GetProperty("Api").GetInt32() != _api || !committedItems.SequenceEqual(_items))
            throw new InvalidDataException("Committed API/items differ from the exact fault target");
        row.Close();
        tx.Commit();
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (now < command.CommittedMs) throw new InvalidDataException("Cut precedes commit");
        if (Interlocked.CompareExchange(ref _taken, 1, 0) != 0) return false;
        var receipt = JsonSerializer.SerializeToUtf8Bytes(new
        {
            testFaultOnly = true, database = _database, account, character = _character,
            api = _api, item = _items.Length == 1 ? _items[0].Id : (int?)null,
            count = _items.Length == 1 ? _items[0].Count : (long?)null,
            items = _items.Select(i => new{item=i.Id,count=i.Count}).ToArray(), operationKey, itemEventId,
            commandSha256 = hash, committedMs = command.CommittedMs, cutRequestedMs = now,
            afterCommitBeforeReply = true, commitVerifiedOnSeparateReadOnlyConnection = true,
            authenticatedLoopback = true, nativeRecoveryAccepted = false
        });
        using (var file = new FileStream(_receipt, FileMode.CreateNew, FileAccess.Write, FileShare.Read))
        {
            file.Write(receipt);
            file.Flush(flushToDisk: true);
        }
        client.Dispose();
        return true;
    }
}
