// Reconstructed from the retained own Hall4 server DLL; fresh native acceptance required.
#nullable enable annotations
#nullable disable warnings
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

public sealed class NativeCoordinateRouteWireV860
{
	private readonly VersionedProtocolAdapter _protocol;

	public NativeCoordinateRouteWireV860(VersionedProtocolAdapter protocol)
	{
		_protocol = protocol;
		using JsonDocument source = JsonDocument.Parse(File.ReadAllText(protocol.SchemaPath));
		JsonElement codes = source.RootElement.GetProperty("enums").GetProperty(".ErrorCode");
		if (protocol.Version != "1.1.12.20" || protocol.ApiId("ApiMovePathReq") != 1010 || protocol.ApiId("ApiMovePathAck") != 1011 || protocol.ApiId("ApiCharMovePathReq") != 1050 || protocol.ApiId("ApiCharMovePathAck") != 1051 || codes.GetProperty("ApiForbid").GetInt32() != 8)
		{
			throw new InvalidDataException("Exact native coordinate-route contract required");
		}
	}

	public byte[]? Reply(VersionedProtocolAdapter.GatewayFrame request, LocalGatewayDispatcher dispatcher, long? authenticatedPlayerId)
	{
		return Reply(request, authenticatedPlayerId, dispatcher.Reply);
	}

	public byte[]? Reply(VersionedProtocolAdapter.GatewayFrame request, long? authenticatedPlayerId, Func<VersionedProtocolAdapter.GatewayFrame, byte[]?> routeProvider)
	{
		if (request.ApiId != 1010)
		{
			return null;
		}
		if (!(request.ApiName != "ApiMovePathReq") && authenticatedPlayerId.HasValue && authenticatedPlayerId.GetValueOrDefault() > 0 && request.PayloadFullyKnown && !request.PayloadHasDuplicateScalars)
		{
			IReadOnlyDictionary<string, object> fields = request.Fields;
			if (fields != null && !fields.Keys.Any(delegate(string k)
			{
				bool flag;
				switch (k)
				{
				case "Src":
				case "Dst":
				case "IsScout":
					flag = true;
					break;
				default:
					flag = false;
					break;
				}
				return !flag;
			}) && (!fields.TryGetValue("IsScout", out var scout) || (scout is bool && !(bool)scout)) && Position(fields.GetValueOrDefault("Src")) && Position(fields.GetValueOrDefault("Dst")))
			{
				VersionedProtocolAdapter.GatewayFrame backendRequest = new VersionedProtocolAdapter.GatewayFrame(1050, "ApiCharMovePathReq", new Dictionary<string, object>
				{
					["SrcCharId"] = authenticatedPlayerId.Value,
					["DstCharId"] = 2L,
					["Src"] = fields["Src"],
					["Dst"] = fields["Dst"],
					["IsScout"] = false
				});
				byte[] bytes = routeProvider(backendRequest);
				if (bytes == null)
				{
					return Denied();
				}
				if (_protocol.TryDecodeFrame(bytes, out VersionedProtocolAdapter.GatewayFrame response, out int used) && used == bytes.Length && (object)response != null && response.ApiId == 1051 && !(response.ApiName != "ApiCharMovePathAck"))
				{
					IReadOnlyDictionary<string, object> body = response.Fields;
					if (body != null && _protocol.Frame("ApiCharMovePathAck", body).AsSpan().SequenceEqual(bytes))
					{
						if (!(body.GetValueOrDefault("Path") is List<object> { Count: not 0 } path))
						{
							return Denied();
						}
						return _protocol.Frame("ApiMovePathAck", new Dictionary<string, object> { ["Path"] = path });
					}
				}
				throw new InvalidDataException("One complete canonical owned route response required");
			}
		}
		return Denied();
		byte[] Denied()
		{
			return _protocol.Frame("ApiCommAck", new Dictionary<string, object>
			{
				["Api"] = 1010,
				["Code"] = 8
			});
		}
	}

	private static bool Position(object? value)
	{
		return value is Dictionary<string, object> { Count: 2 } p && p.GetValueOrDefault("X") is float x && float.IsFinite(x) && p.GetValueOrDefault("Y") is float y && float.IsFinite(y);
	}
}
