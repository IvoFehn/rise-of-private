// Reconstructed from the retained own Hall4 server DLL; fresh native acceptance required.
#nullable enable annotations
#nullable disable warnings
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using Rok.ConstructionV231;

namespace Rok.ResourceBuildingsV346;

public sealed record ResourceBuildingRules(string Revision, string GlobalHash, string CatalogHash, int MaxActive, Dictionary<(int Type, int Level), Dictionary<string, JsonElement>> Buildings, Dictionary<int, Dictionary<string, JsonElement>> Limits, int[] AdmittedTypes)
{
    public IReadOnlyDictionary<int,int> CitySizes {get;init;}=new Dictionary<int,int>{{1,41},{2,41},{3,41}};

	public static string Hash(byte[] bytes)
	{
		return Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
	}

	public static string TermsHash(JsonElement value)
	{
		using (MemoryStream stream = new MemoryStream())
		{
			using (Utf8JsonWriter writer = new Utf8JsonWriter(stream))
			{
				Write(value, writer);
			}
			return Hash(stream.ToArray());
		}
		static void Write(JsonElement e, Utf8JsonWriter w)
		{
			if (e.ValueKind == JsonValueKind.Object)
			{
				w.WriteStartObject();
				foreach (JsonProperty p in e.EnumerateObject().OrderBy<JsonProperty, string>((JsonProperty jsonProperty) => jsonProperty.Name, StringComparer.Ordinal))
				{
					w.WritePropertyName(p.Name);
					Write(p.Value, w);
				}
				w.WriteEndObject();
			}
			else if (e.ValueKind == JsonValueKind.Array)
			{
				w.WriteStartArray();
				foreach (JsonElement x in e.EnumerateArray())
				{
					Write(x, w);
				}
				w.WriteEndArray();
			}
			else
			{
				e.WriteTo(w);
			}
		}
	}

	public static ResourceBuildingRules Load(string globalPath, string catalogPath)
	{
		ConstructionRules original = ConstructionRules.Load(globalPath, catalogPath);
		using JsonDocument gd = JsonDocument.Parse(File.ReadAllBytes(globalPath));
		JsonElement policy = gd.RootElement.GetProperty("nativeResourceBuildingsV346");
		string[] expected = new string[7] { "admittedTypes", "maxActive", "originalQueueRulesAccepted", "overrides", "catalogSha256", "verification", "provenance" };
		if (!(from jsonProperty in policy.EnumerateObject()
			select jsonProperty.Name).Order().SequenceEqual(expected.Order()) || !(from v in policy.GetProperty("admittedTypes").EnumerateArray()
			select v.GetInt32()).SequenceEqual(new int[2] { 2, 3 }) || policy.GetProperty("maxActive").GetInt32() != 1 || policy.GetProperty("originalQueueRulesAccepted").GetBoolean() || policy.GetProperty("overrides").GetArrayLength() != 0 || policy.GetProperty("catalogSha256").GetString() != original.CatalogHash || policy.GetProperty("provenance").GetString() != "Original Windows1.1.12.20 building_Building Schema0 rows201,301")
		{
			throw new InvalidDataException("Exact original Farm/Mill candidate policy required");
		}
		JsonElement verification = policy.GetProperty("verification");
		string path = verification.GetProperty("path").GetString();
		if (Hash(File.ReadAllBytes(path)) != verification.GetProperty("sha256").GetString())
		{
			throw new InvalidDataException("Original native Farm/Mill view proof changed");
		}
		using JsonDocument proof = JsonDocument.Parse(File.ReadAllBytes(path));
		JsonElement p = proof.RootElement;
		if (!p.GetProperty("verified").GetBoolean() || !p.GetProperty("originalMillCardPreviewCancelAccepted").GetBoolean() || p.GetProperty("originalMillNewFreePosition").GetProperty("x").GetInt32() != 1 || p.GetProperty("originalMillNewFreePosition").GetProperty("y").GetInt32() != -5)
		{
			throw new InvalidDataException("Original physical Farm/Mill view required");
		}
		return new ResourceBuildingRules(original.Revision, original.GlobalHash, original.CatalogHash, 1, original.Buildings, original.Limits, new int[2] { 2, 3 });
	}

	public Dictionary<string, JsonElement> Row(int type, int level)
	{
		if (!Buildings.TryGetValue((type, level), out Dictionary<string, JsonElement> r))
		{
			throw new InvalidDataException("Missing exact original building row");
		}
		return r;
	}
}
