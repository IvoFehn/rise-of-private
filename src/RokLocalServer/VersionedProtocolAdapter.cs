using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using Rok.ProtocolInputs;

// Schema names and field numbers were read from the exact 1.1.12.20 test client.
public sealed class VersionedProtocolAdapter
{
    private readonly Dictionary<string, int> _apis;
    private readonly Dictionary<string, Dictionary<string, Field>> _messages;
    private readonly Dictionary<int, string> _apiNames;
    private readonly Dictionary<string, string> _apiMessages = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Dictionary<string, int>> _enums = new(StringComparer.Ordinal);
    private readonly bool _completeRegistry;
    private readonly Dictionary<string, Dictionary<int, (string Name, Field Field)>> _fieldsByNumber;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private readonly bool _legacyDiagnosticFrames =
        Environment.GetEnvironmentVariable("ROK_LEGACY_DIAGNOSTIC_FRAMES") == "1";
    private readonly int _loginPaddingBytes = ParseLoginPadding();

    private static int ParseLoginPadding()
    {
        var value = Environment.GetEnvironmentVariable("ROK_GATEWAY_LOGIN_PADDING_BYTES");
        if (string.IsNullOrEmpty(value)) return 0;
        if (!int.TryParse(value, out var size) || size < 0 || size > 1024 * 1024)
            throw new InvalidDataException("Invalid native framing acceptance padding size");
        return size;
    }

    private sealed record Field(int Number, string Type, bool Repeated);
    public sealed record GatewayFrame(int ApiId, string? ApiName,
        IReadOnlyDictionary<string, object?>? Fields,bool PayloadFullyKnown=true,bool PayloadHasDuplicateScalars=false);
    private sealed class DecodeAudit
    {
        public bool FullyKnown=true;
        public bool DuplicateScalars;
    }

    public VersionedProtocolAdapter(string schemaPath)
        : this(File.ReadAllBytes(schemaPath),Path.GetFullPath(schemaPath)) { }
    public VersionedProtocolAdapter(VerifiedNativeProtocolInput input)
        : this(input.CopySchemaBytes(),input.SchemaPath) { }
    private VersionedProtocolAdapter(byte[] schemaBytes,string schemaPath)
    {
        SchemaPath = schemaPath;
        using var document = JsonDocument.Parse(schemaBytes);
        var root = document.RootElement;
        Version = root.GetProperty("clientVersion").GetString()
            ?? throw new InvalidDataException("Protocol schema has no client version");
        if (Version != "1.1.12.20")
            throw new InvalidDataException($"Unsupported client protocol version: {Version}");
        _apis = root.GetProperty("apiIds").EnumerateObject()
            .ToDictionary(item => item.Name, item => item.Value.GetInt32(), StringComparer.Ordinal);
        _apiNames = _apis.ToDictionary(item => item.Value, item => item.Key);
        if (root.TryGetProperty("apiMessages", out var aliases))
        {
            _completeRegistry = true;
            foreach (var item in aliases.EnumerateObject()) _apiMessages.Add(item.Name, item.Value.GetString()!);
            // Original registry names; retained development aliases share IDs.
            foreach (var (oldName, nativeName) in new[] {
                ("ApiGetFogRecordsReq", "ApiGetMapAllScoutFogRecordsReq"),
                ("ApiGetFogRecordsAck", "ApiGetMapAllScoutFogRecordsAck") })
            {
                _apis[oldName] = _apis[nativeName];
                _apiMessages[oldName] = _apiMessages[nativeName];
            }
        }
        if (root.TryGetProperty("enums", out var enums))
            foreach (var item in enums.EnumerateObject())
                _enums[item.Name] = item.Value.EnumerateObject().ToDictionary(v => v.Name, v => v.Value.GetInt32());
        _messages = new(StringComparer.Ordinal);
        _fieldsByNumber = new(StringComparer.Ordinal);
        foreach (var message in root.GetProperty("messages").EnumerateObject())
        {
            var fields = new Dictionary<string, Field>(StringComparer.Ordinal);
            foreach (var entry in message.Value.EnumerateArray())
            {
                var name = entry.GetProperty("name").GetString()!;
                fields.Add(name, new Field(entry.GetProperty("number").GetInt32(),
                    entry.GetProperty("type").GetString()!,
                    entry.GetProperty("label").GetString() == "repeated"));
            }
            _messages.Add(message.Name, fields);
            _fieldsByNumber.Add(message.Name,
                fields.ToDictionary(item => item.Value.Number,
                    item => (item.Key, item.Value)));
        }
    }

    public string Version { get; }
    public string SchemaPath { get; }
    public bool CompleteRegistry => _completeRegistry;

    public IReadOnlyDictionary<string, object?> DecodePayload(string message, ReadOnlySpan<byte> payload)
    {
        if (!_messages.ContainsKey(message)) throw new InvalidDataException("Unknown payload schema");
        return DecodeMessage(message, payload, 0);
    }

    public int ApiId(string name) => _apis.TryGetValue(name, out var id)
        ? id : throw new KeyNotFoundException($"No API ID for {name} in client {Version}");

    public byte[] Encode(string message, IReadOnlyDictionary<string, object?> values)
    {
        if (!_messages.TryGetValue(message, out var fields))
            throw new KeyNotFoundException($"No schema for {message} in client {Version}");
        using var stream = new MemoryStream();
        foreach (var (name, value) in values.OrderBy(pair =>
                     fields.TryGetValue(pair.Key, out var field) ? field.Number : int.MaxValue))
        {
            if (!fields.TryGetValue(name, out var field))
                throw new InvalidDataException($"Unknown {message} field: {name}");
            if (value is null) continue;
            field = WireField(message, name, field);
            if (field.Repeated)
            {
                if (value is not System.Collections.IEnumerable items || value is string)
                    throw new InvalidDataException($"{message}.{name} must be a collection");
                foreach (var item in items) if (item is not null) WriteField(stream, field, item);
            }
            else WriteField(stream, field, value);
        }
        return stream.ToArray();
    }

    public byte[] Frame(string apiName, IReadOnlyDictionary<string, object?> values)
    {
        var message = MessageNameForApi(apiName);
        var payload = Encode(message, values);
        // Isolated acceptance profile: unknown protobuf field100 changes only
        // packet size. Default zero preserves the real payload byte-for-byte.
        if (apiName == "ApiLoginAck" && _loginPaddingBytes > 0)
        {
            using var padded = new MemoryStream();
            padded.Write(payload);
            WriteVarint(padded, (100U << 3) | 2U);
            WriteVarint(padded, (ulong)_loginPaddingBytes);
            padded.Write(new byte[_loginPaddingBytes]);
            payload = padded.ToArray();
        }
        var apiId = ApiId(apiName);
        if (apiId is < 0 or > ushort.MaxValue)
            throw new InvalidDataException("Gateway API ID exceeds 16 bits");
        using var body = new MemoryStream();
        // The original decode_directly reader expects a Msg envelope:
        // Api (field 1), Payload (field 2), length, then protobuf message bytes.
        // Legacy frames omit field 2 and only work with the diagnostic redecoder.
        body.WriteByte(_legacyDiagnosticFrames ? (byte)0 : (byte)8);
        WriteVarint(body, (ulong)apiId);
        if (!_legacyDiagnosticFrames)
        {
            body.WriteByte(18);
            WriteVarint(body, (ulong)payload.Length);
        }
        body.Write(payload);
        return NativeGatewayFraming.FrameBody(body.ToArray());
    }

    // Returns false for an incomplete TCP stream segment. Invalid complete frames throw.
    public bool TryDecodeFrame(ReadOnlySpan<byte> data, out GatewayFrame? frame, out int consumed)
    {
        frame = null;
        consumed = 0;
        if (!NativeGatewayFraming.TryReadHeader(data, out var header, out var length)) return false;
        if (length < 2) throw new InvalidDataException("Gateway frame has no API field");
        if (data.Length < length + header) return false;
        var body = data.Slice(header, length);
        if (body[0] is not (0 or 8)) throw new InvalidDataException("Unexpected server gateway marker");
        var offset = 1;
        var rawApiId = ReadVarint(body, ref offset);
        if (rawApiId > ushort.MaxValue)
            throw new InvalidDataException("Server gateway API ID exceeds 16 bits");
        var apiId = (int)rawApiId;
        ReadOnlySpan<byte> payload;
        if (body[0] == 8)
        {
            if (ReadVarint(body, ref offset) != 18)
                throw new InvalidDataException("Server Msg envelope lacks Payload field");
            var payloadLength = ReadLength(body, ref offset);
            payload = body.Slice(offset, payloadLength);
            if (offset + payloadLength != body.Length)
                throw new InvalidDataException("Unexpected bytes after server Msg payload");
        }
        else payload = body[offset..];
        _apiNames.TryGetValue(apiId, out var apiName);
        var messageName = apiName is null ? null : MessageNameForApi(apiName);
        EnsureRegisteredPayloadSchema(apiName, messageName);
        var fields = messageName is not null && _messages.ContainsKey(messageName)
            ? DecodeMessage(messageName, payload, 0)
            : null;
        frame = new GatewayFrame(apiId, apiName, fields);
        consumed = length + header;
        return true;
    }

    // The 1.1.12.20 client sends a length-prefixed API/payload envelope. The
    // observed first marker is 08 or 09; both are followed by a varint API ID
    // and protobuf field 2 containing the message. Server replies use Frame().
    public bool TryDecodeClientFrame(ReadOnlySpan<byte> data, out GatewayFrame? frame,
        out int consumed)
    {
        frame = null;
        consumed = 0;
        if (!NativeGatewayFraming.TryReadHeader(data, out var header, out var length)) return false;
        if (data.Length < length + header) return false;
        var envelope = data.Slice(header, length);
        var offset = 0;
        int? apiId = null;
        ReadOnlySpan<byte> payload = default;
        var hasPayload = false;
        // 09 was observed on real LoginReq frames. Treat it as an alternate
        // transport marker, not as protobuf fixed64 field 1.
        if (envelope.Length > 0 && envelope[0] == 9)
        {
            offset = 1;
            var value = ReadVarint(envelope, ref offset);
            if (value > ushort.MaxValue)
                throw new InvalidDataException("Invalid client API ID");
            apiId = (int)value;
        }
        while (offset < envelope.Length)
        {
            var tag = ReadVarint(envelope, ref offset);
            switch (tag)
            {
                case 8:
                {
                    var value = ReadVarint(envelope, ref offset);
                    if (value > ushort.MaxValue || apiId is not null)
                        throw new InvalidDataException("Invalid or repeated client API ID");
                    apiId = (int)value;
                    break;
                }
                case 18:
                {
                    if (hasPayload) throw new InvalidDataException("Repeated client payload");
                    var payloadLength = ReadLength(envelope, ref offset);
                    payload = envelope.Slice(offset, payloadLength);
                    offset += payloadLength;
                    hasPayload = true;
                    break;
                }
                default:
                    SkipUnknown(envelope, ref offset, (int)(tag & 7));
                    break;
            }
        }
        if (apiId is null || !hasPayload)
            throw new InvalidDataException("Client gateway envelope lacks API or payload");
        _apiNames.TryGetValue(apiId.Value, out var apiName);
        var messageName = apiName is null ? null : MessageNameForApi(apiName);
        EnsureRegisteredPayloadSchema(apiName, messageName);
        // Most post-login requests are notifications of intent: the local
        // dispatcher uses their API ID only. Their nested client schema is
        // still incomplete, so do not reject a frame for fields we do not use.
        var needsFields = apiName is "ApiLoginReq" or "ApiAccGetPlayerListReq" or
            "ApiAccCreatePlayerReq" or "ApiAccLoginPlayerReq" or
            "ApiGetValueReq" or "ApiGetValue2Req" or "ApiBytesKvGet" or
            "ApiSetValueReq" or "ApiDispatchTroopReq" or
            "ApiNewBuildingReq" or "ApiProducePeekReq" or "ApiProduceReapReq" or
            "ApiPlayerViewLevelReq" or "ApiInvasionMgrInfoReq" or
            "ApiFTEFightReq" or
            "ApiUpgradeBuildingReq" or "ApiCompleteBuildingProgReq" or
            "ApiMoveReq" or "ApiMovePathReq" or "ApiCharMovePathReq";
        var audit=new DecodeAudit();
        var fields = (_completeRegistry || needsFields) && messageName is not null && _messages.ContainsKey(messageName)
            ? DecodeMessage(messageName, payload, 0,audit)
            : new Dictionary<string, object?>();
        frame = new GatewayFrame(apiId.Value, apiName, fields,audit.FullyKnown,audit.DuplicateScalars);
        consumed = length + header;
        return true;
    }

    private Dictionary<string, object?> DecodeMessage(string message, ReadOnlySpan<byte> data, int depth,DecodeAudit? audit=null)
    {
        if (depth >= 16) throw new InvalidDataException("Protobuf nesting exceeds limit");
        var known = _fieldsByNumber[message];
        var result = new Dictionary<string, object?>(StringComparer.Ordinal);
        var offset = 0;
        while (offset < data.Length)
        {
            var tag = ReadVarint(data, ref offset);
            var number = (int)(tag >> 3);
            var wire = (int)(tag & 7);
            if (number <= 0 || number > 536870911)
                throw new InvalidDataException("Invalid protobuf field number");
            if (!known.TryGetValue(number, out var entry))
            {
                if(audit is not null)audit.FullyKnown=false;
                SkipUnknown(data, ref offset, wire);
                continue;
            }
            object value;
            // Original EngineDll serializes ClientLogReq.Data as a Lua byte
            // string despite its descriptor's string label. Native runs prove
            // that UTF-8 validation here disconnects a valid original client.
            // Preserve these bytes in memory; never write diagnostic bodies.
            var readField = WireField(message, entry.Name, entry.Field);
            try { value = ReadField(data, ref offset, readField, wire, depth,audit); }
            catch (DecoderFallbackException)
            { throw new InvalidDataException($"Invalid UTF-8 in {message}.{entry.Name}"); }
            if (entry.Field.Repeated)
            {
                if (!result.TryGetValue(entry.Name, out var existing))
                {
                    existing = new List<object?>();
                    result.Add(entry.Name, existing);
                }
                ((List<object?>)existing!).Add(value);
            }
            else
            {
                if(result.ContainsKey(entry.Name) && audit is not null)audit.DuplicateScalars=true;
                result[entry.Name]=value;
            }
        }
        return result;
    }

    private static Field WireField(string message, string name, Field field) =>
        message == "ClientLogReq" && name == "Data" ? field with { Type = "bytes" } : field;

    private void EnsureRegisteredPayloadSchema(string? apiName, string? message)
    {
        // These are native registrations, but the original codecs also reject
        // their missing types. Do not silently accept them as decoded commands.
        if (_completeRegistry && apiName is not null && message is not null && !_messages.ContainsKey(message))
            throw new InvalidDataException($"Native API {apiName} has no payload schema ({message})");
    }

    private string MessageNameForApi(string apiName) => _apiMessages.TryGetValue(apiName, out var alias) ? alias : apiName switch
    {
        "ApiDungeonStateEndTmAck" => "CommAck",
        "ApiFTEFightAck" => "FTEFightInfo",
        "ApiInvestigateInfoAck" => "InvestigateCaViInfo",
        "ApiGetPlayerScoutFogRecordsAck" => "GetFogRecordsAck",
        "ApiNewBuildingAck" or "ApiCompleteBuildingProgNtf" => "BuildingInfo",
        // api_module uses Ntf, while starwing_pb registers the payload as LostLandList.
        "ApiLostLandListNtf" => "LostLandList",
        // The 6640 payload is registered as TitanLandListInfo in this client.
        "ApiTitanLandListInfoAck" => "TitanLandListInfo",
        "ApiBytesKvAck" => "BytesKvData",
        "ApiGetBuildingListAck" or "ApiBuildingListNtf" => "BuildingListInfo",
        "ApiUpgradeBuildingAck" => "BuildingInfo",
        "ApiCastleDetailTroopNtf" => "CastleDetailTroop",
        _ when apiName.StartsWith("Api", StringComparison.Ordinal) => apiName[3..],
        _ => apiName
    };

    private object ReadField(ReadOnlySpan<byte> data, ref int offset, Field field, int wire, int depth,DecodeAudit? audit=null)
    {
        if (field.Type is "string" or "bytes" || field.Type.StartsWith('.') && wire == 2)
        {
            if (wire != 2) throw new InvalidDataException("Protobuf wire type does not match schema");
            var length = ReadLength(data, ref offset);
            var bytes = data.Slice(offset, length);
            offset += length;
            if (field.Type == "string") return StrictUtf8.GetString(bytes);
            if (field.Type == "bytes") return bytes.ToArray();
            return _messages.ContainsKey(field.Type[1..])
                ? DecodeMessage(field.Type[1..], bytes, depth + 1,audit)
                : bytes.ToArray();
        }
        if (field.Type == "double")
        {
            if (wire != 1 || data.Length - offset < 8)
                throw new InvalidDataException("Invalid double field");
            var bits = BinaryPrimitives.ReadInt64LittleEndian(data.Slice(offset, 8));
            offset += 8;
            return BitConverter.Int64BitsToDouble(bits);
        }
        if (field.Type == "float")
        {
            if (wire != 5 || data.Length - offset < 4)
                throw new InvalidDataException("Invalid float field");
            var bits = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(offset, 4));
            offset += 4;
            return BitConverter.Int32BitsToSingle(bits);
        }
        if (wire != 0) throw new InvalidDataException("Protobuf wire type does not match schema");
        var raw = ReadVarint(data, ref offset);
        return field.Type switch
        {
            "bool" => raw != 0,
            "int32" => unchecked((int)raw),
            "uint32" => unchecked((uint)raw),
            "int64" => unchecked((long)raw),
            "uint64" => raw,
            "sint32" => unchecked((int)((raw >> 1) ^ (ulong)-(long)(raw & 1))),
            "sint64" => unchecked((long)((raw >> 1) ^ (ulong)-(long)(raw & 1))),
            _ when field.Type.StartsWith('.') => unchecked((int)raw),
            _ => throw new InvalidDataException($"Unsupported protobuf field type {field.Type}")
        };
    }

    private static void SkipUnknown(ReadOnlySpan<byte> data, ref int offset, int wire)
    {
        switch (wire)
        {
            case 0: ReadVarint(data, ref offset); break;
            case 1:
                if (data.Length - offset < 8) throw new InvalidDataException("Truncated fixed64 field");
                offset += 8;
                break;
            case 2:
                // ReadLength advances past the length varint. A compound
                // assignment would reuse the old offset and lose that advance.
                var length = ReadLength(data, ref offset);
                offset += length;
                break;
            case 5:
                if (data.Length - offset < 4) throw new InvalidDataException("Truncated fixed32 field");
                offset += 4;
                break;
            default: throw new InvalidDataException("Unsupported protobuf wire type");
        }
    }

    private static int ReadLength(ReadOnlySpan<byte> data, ref int offset)
    {
        var value = ReadVarint(data, ref offset);
        if (value > (ulong)(data.Length - offset))
            throw new InvalidDataException("Truncated length-delimited field");
        return checked((int)value);
    }

    private static ulong ReadVarint(ReadOnlySpan<byte> data, ref int offset)
    {
        ulong value = 0;
        for (var index = 0; index < 10; index++)
        {
            if (offset >= data.Length) throw new InvalidDataException("Truncated varint");
            var next = data[offset++];
            if (index == 9 && next > 1) throw new InvalidDataException("Varint exceeds 64 bits");
            value |= (ulong)(next & 0x7f) << (index * 7);
            if ((next & 0x80) == 0) return value;
        }
        throw new InvalidDataException("Varint exceeds 10 bytes");
    }

    private void WriteField(Stream stream, Field field, object value)
    {
        switch (field.Type)
        {
            case "string":
            case "bytes":
            {
                var bytes = field.Type == "bytes" && value is byte[] raw
                    ? raw : Encoding.UTF8.GetBytes(Convert.ToString(value)!);
                WriteVarint(stream, (ulong)(field.Number << 3 | 2));
                WriteVarint(stream, (ulong)bytes.Length);
                stream.Write(bytes);
                break;
            }
            case "double":
            {
                WriteVarint(stream, (ulong)(field.Number << 3 | 1));
                Span<byte> bytes = stackalloc byte[8];
                BinaryPrimitives.WriteInt64LittleEndian(bytes,
                    BitConverter.DoubleToInt64Bits(Convert.ToDouble(value)));
                stream.Write(bytes);
                break;
            }
            case "float":
            {
                WriteVarint(stream, (ulong)(field.Number << 3 | 5));
                Span<byte> bytes = stackalloc byte[4];
                BinaryPrimitives.WriteInt32LittleEndian(bytes,
                    BitConverter.SingleToInt32Bits(Convert.ToSingle(value)));
                stream.Write(bytes);
                break;
            }
            default:
            {
                if (field.Type.StartsWith('.') && value is IReadOnlyDictionary<string, object?> nested)
                {
                    var bytes = Encode(field.Type[1..], nested);
                    WriteVarint(stream, (ulong)(field.Number << 3 | 2));
                    WriteVarint(stream, (ulong)bytes.Length);
                    stream.Write(bytes);
                }
                else
                {
                    WriteVarint(stream, (ulong)(field.Number << 3));
                    WriteVarint(stream, field.Type == "bool"
                        ? Convert.ToBoolean(value) ? 1UL : 0UL
                        : _enums.TryGetValue(field.Type, out var members) && value is string enumName
                            ? unchecked((ulong)members[enumName])
                            : unchecked((ulong)Convert.ToInt64(value)));
                }
                break;
            }
        }
    }

    private static void WriteVarint(Stream stream, ulong value)
    {
        while (value >= 0x80)
        {
            stream.WriteByte((byte)(value | 0x80));
            value >>= 7;
        }
        stream.WriteByte((byte)value);
    }
}
