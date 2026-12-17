using System.Buffers.Binary;

// EngineDll 1.1.12.20: send RVA 166d0, receive RVA 16d70.
// Lengths below 65535 use BE16; FF FF is followed by BE32 otherwise.
public static class NativeGatewayFraming
{
    // Local allocation budget, not a claim about the original server's limit.
    public const int MaximumBodyBytes = 4 * 1024 * 1024;

    // False means an incomplete header. Validate size before allocating a body.
    public static bool TryReadHeader(ReadOnlySpan<byte> data, out int headerBytes, out int bodyBytes)
    {
        headerBytes = bodyBytes = 0;
        if (data.Length < 2) return false;
        var shortLength = BinaryPrimitives.ReadUInt16BigEndian(data);
        uint length = shortLength;
        var header = 2;
        if (shortLength == ushort.MaxValue)
        {
            if (data.Length < 6) return false;
            length = BinaryPrimitives.ReadUInt32BigEndian(data[2..]);
            header = 6;
        }
        if (length == 0 || length > MaximumBodyBytes)
            throw new InvalidDataException("Native gateway body length exceeds local limits");
        headerBytes = header;
        bodyBytes = (int)length;
        return true;
    }

    public static byte[] FrameBody(ReadOnlySpan<byte> body)
    {
        if (body.Length == 0 || body.Length > MaximumBodyBytes)
            throw new InvalidDataException("Native gateway body length exceeds local limits");
        var header = body.Length < ushort.MaxValue ? 2 : 6;
        var frame = new byte[header + body.Length];
        if (header == 2) BinaryPrimitives.WriteUInt16BigEndian(frame, (ushort)body.Length);
        else
        {
            BinaryPrimitives.WriteUInt16BigEndian(frame, ushort.MaxValue);
            BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(2), (uint)body.Length);
        }
        body.CopyTo(frame.AsSpan(header));
        return frame;
    }
}
