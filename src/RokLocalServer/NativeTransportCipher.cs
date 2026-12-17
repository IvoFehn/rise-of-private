using System.Buffers.Binary;

// EngineDll 1.1.12.20 transport modes 0/1, reconstructed from RVAs
// 24a0 (initialization), 2660 (refill), 2940 (stream XOR).
// Each TCP direction owns its own state; outer length bytes remain plaintext.
public sealed class NativeTransportCipher
{
    private sealed class Generator(int lagA, int lagB)
    {
        public readonly uint[] Words = new uint[64];
        public int Index = 63;
        public int Carry;
        public void Advance()
        {
            Index = (Index + 1) & 63;
            var a = Words[(Index - lagA) & 63];
            var b = Words[(Index - lagB) & 63];
            var sum = unchecked(a + b);
            Words[Index] = sum;
            Carry = sum < a || sum < b ? 1 : 0;
        }
    }
    private readonly Generator[] _generators = [new(55, 24), new(57, 7), new(58, 19)];
    private readonly byte[] _stream = new byte[4096];
    private int _cursor = 4096;

    public NativeTransportCipher(uint seed)
    {
        var x = seed ^ 0x05027919U;
        var y = (((x << 1) ^ (x >> 1)) & 0x55555555U) ^ (x << 1);
        var z = (((x >> 4) ^ (x << 4)) & 0x0f0f0f0fU) ^ (x << 4);
        uint[] seeds = [Step(x), Step(y), Step(~z)];
        for (var g = 0; g < 3; g++)
        {
            var value = seeds[g];
            for (var i = 0; i < 64; i++)
            {
                for (var bit = 0; bit < 32; bit++) value = Step(value);
                _generators[g].Words[i] = value;
            }
        }
    }
    private static uint Step(uint x)
    {
        var t = (x << 1) ^ x;
        t = (t << 1) ^ x;
        t = (t << 2) ^ x;
        t = (t << 2) ^ x;
        t = (t << 25) ^ x;
        return (x >> 1) | (t & 0x80000000U);
    }
    private void Refill()
    {
        for (var i = 0; i < 1024; i++)
        {
            var a = _generators[0].Carry;
            var b = _generators[1].Carry;
            var c = _generators[2].Carry;
            var count = a + b + c;
            var majority = count == 2 ? 1 : 0;
            if (count is 0 or 3 || a == majority) _generators[0].Advance();
            if (count is 0 or 3 || b == majority) _generators[1].Advance();
            if (count is 0 or 3 || c == majority) _generators[2].Advance();
            var value = _generators[0].Words[_generators[0].Index]
                ^ _generators[1].Words[_generators[1].Index]
                ^ _generators[2].Words[_generators[2].Index];
            BinaryPrimitives.WriteUInt32LittleEndian(_stream.AsSpan(i * 4), value);
        }
        _cursor = 0;
    }
    public void Apply(Span<byte> body)
    {
        for (var i = 0; i < body.Length; i++)
        {
            if (_cursor == _stream.Length) Refill();
            body[i] ^= _stream[_cursor++];
        }
    }
    public void ApplyFrames(Span<byte> frames)
    {
        var offset = 0;
        while (offset < frames.Length)
        {
            if (!NativeGatewayFraming.TryReadHeader(frames[offset..], out var header, out var size))
                throw new InvalidDataException("Incomplete transport header");
            if (size > frames.Length - offset - header) throw new InvalidDataException("Incomplete transport body");
            Apply(frames.Slice(offset + header, size));
            offset += size + header;
        }
    }
}
