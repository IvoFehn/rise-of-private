using System.Diagnostics;

// One monotonic world clock per server process. TickTS is epoch milliseconds;
// tick IDs and the EnterWorldMapAck.TickIntv1000 share the same second grid.
// Without a base the clock starts at tick 0 (historical behaviour). Own rule
// local-world-clock-v1 (docs/local-rules/world-core.md) passes a persisted base
// tick so ticks continue across server restarts and never run backwards.
public sealed class NativeWorldClock
{
    public const int IntervalMs = 1000;
    private readonly long _originMs;
    private readonly int _baseTick;
    private readonly Stopwatch _elapsed = Stopwatch.StartNew();
    public NativeWorldClock() : this(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), 0) { }
    // originMs: epoch milliseconds of baseTick (the moment this process starts counting).
    public NativeWorldClock(long originMs, int baseTick)
    {
        if (originMs <= 0 || baseTick < 0) throw new ArgumentOutOfRangeException(nameof(baseTick));
        _originMs = originMs; _baseTick = baseTick;
    }
    public int BaseTick => _baseTick;
    public int Tick => checked(_baseTick + (int)(_elapsed.ElapsedMilliseconds / IntervalMs));
    public long TickTimestamp(int tick) => _originMs + (long)(tick - _baseTick) * IntervalMs;
    public byte[] Notification(VersionedProtocolAdapter protocol) => Notification(protocol, Tick);
    public byte[] Notification(VersionedProtocolAdapter protocol, int tick)
    {
        return protocol.Frame("ApiTickNtf", new Dictionary<string, object?>
        { ["Tick"] = tick, ["TickTS"] = TickTimestamp(tick),
          ["GsSendTS"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), ["Lag"] = false });
    }
}
