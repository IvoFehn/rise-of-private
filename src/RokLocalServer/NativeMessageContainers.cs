using System.Buffers.Binary;
using System.IO.Compression;

// Build 1.1.12.20: EngineDll+19a70 expands CompressedMsg and ZMsg before
// delivery. NetMessageMgr.ls set_apis maps ZMsg to +490 (one Msg),
// CompressedMsg to +494 (CompoundMsg payload).
public static class NativeMessageContainers
{
    public const int MaximumExpandedBytes = 4 * 1024 * 1024;
    public const int MaximumMessages = 1024;
    public const int MaximumDepth = 8;

    // Fully validate a batch before returning any command to the dispatcher.
    public static IReadOnlyList<VersionedProtocolAdapter.GatewayFrame> Expand(
        VersionedProtocolAdapter protocol, VersionedProtocolAdapter.GatewayFrame frame)
    {
        var output = new List<VersionedProtocolAdapter.GatewayFrame>();
        var budget = MaximumExpandedBytes;
        void DecodeInner(byte[] bytes, int depth)
        {
            budget -= bytes.Length;
            if (budget < 0)
                throw new InvalidDataException("Container message exceeds supported limits");
            var framed = NativeGatewayFraming.FrameBody(bytes);
            if (!protocol.TryDecodeClientFrame(framed, out var inner, out var consumed) || consumed != framed.Length)
                throw new InvalidDataException("Incomplete nested native message");
            Visit(inner!, depth);
        }
        void Compound(IReadOnlyDictionary<string, object?> fields, int depth)
        {
            if (!fields.TryGetValue("Messages", out var value)) return; // Native empty batch.
            if (value is not System.Collections.IEnumerable items)
                throw new InvalidDataException("Invalid compound message list");
            var count = 0;
            foreach (var item in items)
            {
                if (++count > MaximumMessages || item is not byte[] bytes)
                    throw new InvalidDataException("Invalid compound message member or count");
                DecodeInner(bytes, depth + 1);
            }
        }
        void Visit(VersionedProtocolAdapter.GatewayFrame current, int depth)
        {
            if (depth > MaximumDepth) throw new InvalidDataException("Container nesting exceeds limit");
            if (current.ApiName == "ApiCompoundMsg")
            {
                Compound(current.Fields ?? throw new InvalidDataException("Missing compound payload"), depth);
                return;
            }
            if (current.ApiName is "ApiCompressedMsg" or "ApiZMsg")
            {
                var fields = current.Fields ?? throw new InvalidDataException("Missing compressed payload");
                var dataField = current.ApiName == "ApiZMsg" ? "ZData" : "Data";
                if (fields.GetValueOrDefault("Len") is not int length || length < 0 || length > budget ||
                    fields.GetValueOrDefault(dataField) is not byte[] bytes)
                    throw new InvalidDataException("Invalid compressed container size or fields");
                var inflated = Inflate(bytes, length);
                budget -= inflated.Length;
                if (current.ApiName == "ApiZMsg") DecodeInner(inflated, depth + 1);
                else Compound(protocol.DecodePayload("CompoundMsg", inflated), depth + 1);
                return;
            }
            if (output.Count >= MaximumMessages) throw new InvalidDataException("Expanded message count exceeds limit");
            output.Add(current);
        }
        Visit(frame, 0);
        return output;
    }

    private static byte[] Inflate(byte[] bytes, int capacity)
    {
        if (bytes.Length < 6 || (bytes[0] & 15) != 8 || (bytes[0] >> 4) > 7 ||
            ((bytes[0] << 8) | bytes[1]) % 31 != 0 || (bytes[1] & 32) != 0)
            throw new InvalidDataException("Unsupported zlib header");
        using var input = new MemoryStream(bytes, writable: false);
        using var zlib = new ZLibStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream();
        var chunk = new byte[8192];
        uint a = 1, b = 0;
        while (true)
        {
            var count = zlib.Read(chunk);
            if (count == 0) break;
            if (output.Length + count > capacity)
                throw new InvalidDataException("Container expands beyond declared capacity");
            output.Write(chunk, 0, count);
            for (var i = 0; i < count; i++) { a = (a + chunk[i]) % 65521; b = (b + a) % 65521; }
        }
        // Explicit trailer check also rejects truncated streams that .NET may
        // finish without an exception. Native Len is allocation capacity.
        if (BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(bytes.Length - 4)) != ((b << 16) | a))
            throw new InvalidDataException("Invalid zlib trailer");
        return output.ToArray();
    }

    public static byte[] Wrap(VersionedProtocolAdapter protocol, byte[] frames, string mode)
    {
        var messages = new List<byte[]>();
        var offset = 0;
        while (offset < frames.Length)
        {
            if (!NativeGatewayFraming.TryReadHeader(frames.AsSpan(offset), out var header, out var size))
                throw new InvalidDataException("Truncated container input header");
            if (size > frames.Length - offset - header)
                throw new InvalidDataException("Truncated container input message");
            messages.Add(frames.AsSpan(offset + header, size).ToArray());
            offset += size + header;
        }
        if (mode == "compound")
            return protocol.Frame("ApiCompoundMsg", new Dictionary<string, object?> { ["Messages"] = messages });
        if (mode == "compressed")
        {
            var payload = protocol.Encode("CompoundMsg", new Dictionary<string, object?> { ["Messages"] = messages });
            return protocol.Frame("ApiCompressedMsg", new Dictionary<string, object?>
                { ["Len"] = payload.Length, ["Data"] = Compress(payload) });
        }
        if (mode == "zmsg")
        {
            using var output = new MemoryStream();
            foreach (var message in messages)
                output.Write(protocol.Frame("ApiZMsg", new Dictionary<string, object?>
                    { ["Len"] = message.Length, ["ZData"] = Compress(message) }));
            return output.ToArray();
        }
        throw new InvalidDataException("Unsupported native container mode");
    }

    private static byte[] Compress(byte[] bytes)
    {
        using var output = new MemoryStream();
        using (var zlib = new ZLibStream(output, CompressionLevel.Fastest, leaveOpen: true)) zlib.Write(bytes);
        return output.ToArray();
    }
}
