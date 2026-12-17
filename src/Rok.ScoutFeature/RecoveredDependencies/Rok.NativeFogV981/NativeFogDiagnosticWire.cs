// Reconstructed from the retained own Hall4 server DLL; fresh native acceptance required.
#nullable enable annotations
#nullable disable warnings
using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace Rok.NativeFogV981;

public sealed class NativeFogDiagnosticWire
{
	private readonly VersionedProtocolAdapter _protocol;

	private readonly NativeFogRaster _raster;

	public NativeFogDiagnosticWire(VersionedProtocolAdapter protocol, string fixturePath)
	{
		_protocol = protocol;
		using JsonDocument document = JsonDocument.Parse(File.ReadAllBytes(fixturePath));
		JsonElement fixture = document.RootElement;
		if (protocol.Version != "1.1.12.20" || protocol.ApiId("ApiFogReq") != 1041 || protocol.ApiId("ApiFogInfoNewNtf") != 1042 || !fixture.GetProperty("diagnosticOnly").GetBoolean() || fixture.GetProperty("side").GetInt32() != 450 || fixture.GetProperty("width").GetInt32() != 7200 || fixture.GetProperty("territoryUnit").GetInt32() != 16 || fixture.GetProperty("fogTileSize").GetInt32() != 18 || fixture.GetProperty("closedX").GetInt32() != 0 || fixture.GetProperty("closedY").GetInt32() != 0)
		{
			throw new InvalidDataException("Exact independently bound single-cell native fog fixture required.");
		}
		_raster = NativeFogRaster.AllOpen(450).WithCell(0, 0, open: false);
	}

	public byte[]? Reply(VersionedProtocolAdapter.GatewayFrame request, long? authenticatedPlayerId)
	{
		if (request.ApiId != 1041)
		{
			return null;
		}
		if (authenticatedPlayerId.HasValue && authenticatedPlayerId.GetValueOrDefault() > 0 && !(request.ApiName != "ApiFogReq") && request.PayloadFullyKnown && !request.PayloadHasDuplicateScalars)
		{
			IReadOnlyDictionary<string, object> fields = request.Fields;
			if (fields == null || fields.Count <= 0)
			{
				byte[] accepted = _protocol.Frame("ApiCommAck", new Dictionary<string, object>
				{
					["Api"] = 1041,
					["Code"] = 1
				});
				byte[] notification = _protocol.Frame("ApiFogInfoNewNtf", new Dictionary<string, object>
				{
					["Width"] = 7200,
					["Height"] = 7200,
					["FogTileSize"] = 18,
					["ServerId"] = 1,
					["Unlocked"] = _raster.Export()
				});
				byte[] array = accepted;
				byte[] array2 = notification;
				int num = 0;
				byte[] array3 = new byte[array.Length + array2.Length];
				ReadOnlySpan<byte> readOnlySpan = new ReadOnlySpan<byte>(array);
				readOnlySpan.CopyTo(new Span<byte>(array3).Slice(num, readOnlySpan.Length));
				num += readOnlySpan.Length;
				ReadOnlySpan<byte> readOnlySpan2 = new ReadOnlySpan<byte>(array2);
				readOnlySpan2.CopyTo(new Span<byte>(array3).Slice(num, readOnlySpan2.Length));
				num += readOnlySpan2.Length;
				return array3;
			}
		}
		return _protocol.Frame("ApiCommAck", new Dictionary<string, object>
		{
			["Api"] = 1041,
			["Code"] = 8
		});
	}
}
