// Reconstructed from the retained own Hall4 server DLL; fresh native acceptance required.
#nullable enable annotations
#nullable disable warnings
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;

public sealed class NativeWorldMapAckDefaultV642
{
	private readonly string _nativeDefault;

	private readonly string[] _required;

    // Static recovery candidate only. The pinned original descriptor has no
    // explicit default for required string MapID18. Empty is its protobuf
    // default, not proof of an original authoritative world/map identifier.
    public static NativeWorldMapAckDefaultV642 FromRecoveredDescriptor(Rok.ProtocolInputs.VerifiedNativeProtocolInput input)
        => new(input);
    private NativeWorldMapAckDefaultV642(Rok.ProtocolInputs.VerifiedNativeProtocolInput input)
    {
        using var schema = input.OpenSchema();
        var root = schema.RootElement;
        var fields = root.GetProperty("messages").GetProperty("EnterWorldMapAck").EnumerateArray().ToArray();
        var id = fields.Single(f => f.GetProperty("name").GetString() == "MapID");
        if (root.GetProperty("apiIds").GetProperty("ApiEnterWorldMapAck").GetInt32() != 1002 ||
            root.GetProperty("apiMessages").GetProperty("ApiEnterWorldMapAck").GetString() != "EnterWorldMapAck" ||
            id.GetProperty("number").GetInt32() != 18 || id.GetProperty("type").GetString() != "string" ||
            id.GetProperty("label").GetString() != "required")
            throw new InvalidDataException("Original world descriptor differs");
        _nativeDefault = "";
        _required = fields.Where(f => f.GetProperty("label").GetString() == "required")
            .Select(f => f.GetProperty("name").GetString()!).ToArray();
    }

	public NativeWorldMapAckDefaultV642(string witnessPath, string schemaPath)
	{
		using JsonDocument witness = JsonDocument.Parse(File.ReadAllText(witnessPath));
		JsonElement w = witness.RootElement;
		if (!w.GetProperty("verified").GetBoolean() || !w.GetProperty("nativeOriginalStructMapIdDefaultAccepted").GetBoolean() || w.GetProperty("originalServerMapIdValueAccepted").GetBoolean() || w.GetProperty("fullGameAccepted").GetBoolean() || w.GetProperty("nativeDefaultMapId").GetString() != "" || w.GetProperty("wholeOriginalFunctionsCompared").GetInt32() != 34)
		{
			throw new InvalidDataException("Exact original native constructor default witness required");
		}
		foreach (JsonElement pin in w.GetProperty("sources").EnumerateArray())
		{
			using FileStream file = File.OpenRead(pin.GetProperty("path").GetString());
			if (Convert.ToHexString(SHA256.HashData(file)).ToLowerInvariant() != pin.GetProperty("sha256").GetString())
			{
				throw new InvalidDataException("Native default witness input changed");
			}
		}
		using JsonDocument schema = JsonDocument.Parse(File.ReadAllText(schemaPath));
		JsonElement s = schema.RootElement;
		if (s.GetProperty("clientVersion").GetString() != "1.1.12.20" || s.GetProperty("apiIds").GetProperty("ApiEnterWorldMapAck").GetInt32() != 1002 || s.GetProperty("apiMessages").GetProperty("ApiEnterWorldMapAck").GetString() != "EnterWorldMapAck")
		{
			throw new InvalidDataException("Exact original world response descriptor required");
		}
		JsonElement[] fields = s.GetProperty("messages").GetProperty("EnterWorldMapAck").EnumerateArray()
			.ToArray();
		JsonElement id = fields.Single((JsonElement f) => f.GetProperty("name").GetString() == "MapID");
		if (id.GetProperty("number").GetInt32() != 18 || id.GetProperty("type").GetString() != "string" || id.GetProperty("label").GetString() != "required")
		{
			throw new InvalidDataException("Original required MapID18 string contract changed");
		}
		_nativeDefault = w.GetProperty("nativeDefaultMapId").GetString();
		_required = (from f in fields
			where f.GetProperty("label").GetString() == "required"
			select f.GetProperty("name").GetString()).ToArray();
	}

	public byte[] Complete(VersionedProtocolAdapter protocol, byte[] reply)
	{
		using MemoryStream result = new MemoryStream();
		int used;
		for (int offset = 0; offset < reply.Length; offset += used)
		{
			if (!protocol.TryDecodeFrame(reply.AsSpan(offset), out VersionedProtocolAdapter.GatewayFrame frame, out used) || used <= 0)
			{
				throw new InvalidDataException("Complete native response frames required");
			}
			Span<byte> original = reply.AsSpan(offset, used);
			if ((object)frame != null && frame.ApiId == 1002 && frame.ApiName == "ApiEnterWorldMapAck")
			{
				IReadOnlyDictionary<string, object> fields = frame.Fields;
				if (fields != null)
				{
					string[] required = _required;
					foreach (string name in required)
					{
						if (name != "MapID" && !fields.ContainsKey(name))
						{
							throw new InvalidDataException("Missing required original world field: " + name);
						}
					}
					if (fields.TryGetValue("MapID", out var value))
					{
						if (!(value is string))
						{
							throw new InvalidDataException("Original MapID must be a string");
						}
						result.Write(original);
						continue;
					}
					byte[] canonical = protocol.Frame("ApiEnterWorldMapAck", fields);
					if (!canonical.AsSpan().SequenceEqual(original))
					{
						throw new InvalidDataException("World response must roundtrip without loss before adding its required default");
					}
					Dictionary<string, object> completed = new Dictionary<string, object>(fields) { ["MapID"] = _nativeDefault };
					result.Write(protocol.Frame("ApiEnterWorldMapAck", completed));
					continue;
				}
			}
			result.Write(original);
		}
		return result.ToArray();
	}
}
