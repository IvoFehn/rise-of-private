// Reconstructed from the retained own Hall4 server DLL; fresh native acceptance required.
#nullable enable annotations
#nullable disable warnings
using System.Collections.Generic;
using System.IO;

public static class NativeTimebaseSnapshotV590
{
	public static byte[] Notification(VersionedProtocolAdapter protocol, NativeWorldClock clock)
	{
		byte[] tickBytes = clock.Notification(protocol);
		if (protocol.TryDecodeFrame(tickBytes, out VersionedProtocolAdapter.GatewayFrame tick, out int used) && used == tickBytes.Length && (object)tick != null && tick.ApiName == "ApiTickNtf" && tick.PayloadFullyKnown && !tick.PayloadHasDuplicateScalars)
		{
			IReadOnlyDictionary<string, object> f = tick.Fields;
			if (f != null && f.GetValueOrDefault("Tick") is int id && id >= 0 && f.GetValueOrDefault("TickTS") is long at && at > 0)
			{
				return protocol.Frame("ApiTSNtf", new Dictionary<string, object>
				{
					["TS"] = at,
					["Tick"] = id,
					["NextTickTS"] = checked(at + 1000),
					["TickIntv"] = 1000
				});
			}
		}
		throw new InvalidDataException("Exact native world clock snapshot required");
	}
}
