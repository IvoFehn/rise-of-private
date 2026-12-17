// Reconstructed from the retained own Hall4 server DLL; fresh native acceptance required.
#nullable enable annotations
#nullable disable warnings
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;

namespace Rok.PowerV131;

public sealed class NativeTalentPowerCatalog
{
	private readonly Dictionary<int, (int Node, int Cap, int[] Parents)> _maps = new Dictionary<int, (int, int, int[])>();

	private readonly Dictionary<(int, int), long> _nodes = new Dictionary<(int, int), long>();

	public string SourceSha256 { get; }

	public NativeTalentPowerCatalog(string path)
	{
		byte[] bytes = File.ReadAllBytes(path);
		SourceSha256 = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
		if (SourceSha256 != "83cd6ea43676df628b07c764fc35af067f6720b8684b608b7edbfd911978e71c")
		{
			throw new InvalidDataException("Original typed talent source drift");
		}
		using JsonDocument document = JsonDocument.Parse(bytes);
		JsonElement source = document.RootElement;
		if (source.GetProperty("sourceExcelSha256").GetString() != "4a2976ebbb6e5329ba82bb9aeb019f7265185d516fcf04f35032125d7028ae59")
		{
			throw new InvalidDataException("Original excel source drift");
		}
		InitializeOriginalRows(source);
	}

    public static NativeTalentPowerCatalog FromRecoveredOriginalData(Rok.ProtocolInputs.VerifiedNativeRuleInput input)
        => new(input);
    private NativeTalentPowerCatalog(Rok.ProtocolInputs.VerifiedNativeRuleInput input)
    {
        SourceSha256 = input.CatalogSha256;
        var source = JsonSerializer.SerializeToElement(new
        { mapRows = input.Table("talent_map"), nodeRows = input.Table("talent_node") });
        InitializeOriginalRows(source);
    }
    private void InitializeOriginalRows(JsonElement source)
    {
		foreach (JsonElement row in source.GetProperty("mapRows").EnumerateArray().Where(delegate(JsonElement r)
		{
			int @int = r.GetProperty("ID").GetInt32();
			return (@int == 501 || @int == 503 || @int == 507) ? true : false;
		}))
		{
			int id = row.GetProperty("ID").GetInt32();
			if (row.GetProperty("TreeType").GetInt32() != 5)
			{
				throw new InvalidDataException("Original Hero14 talent tree differs");
			}
			_maps.Add(id, (row.GetProperty("Node").GetInt32(), row.GetProperty("MaxLv").GetInt32(), (from n in row.GetProperty("Condition").GetString().Split(';')
					.Select(int.Parse)
				where n != 0
				select n).ToArray()));
		}
		if (_maps.Count != 3)
		{
			throw new InvalidDataException("Complete admitted talent path required");
		}
		foreach (JsonElement row2 in source.GetProperty("nodeRows").EnumerateArray())
		{
			(int, int) key = (row2.GetProperty("ID").GetInt32(), row2.GetProperty("Lv").GetInt32());
			long power = row2.GetProperty("Power").GetInt64();
			if (power < 0 || !_nodes.TryAdd(key, power))
			{
				throw new InvalidDataException("Original talent power key invalid or duplicated");
			}
		}
		foreach (var map in _maps.Values)
		{
			for (int rank = 1; rank <= map.Cap; rank++)
			{
				if (!_nodes.ContainsKey((map.Node, rank)))
				{
					throw new InvalidDataException("Original talent power row absent");
				}
			}
		}
    }

	public long Project(JsonElement hero)
	{
		if (hero.GetProperty("HeroId").GetInt32() != 14)
		{
			throw new NotSupportedException("Talent power candidate covers Hero14");
		}
		int earned = hero.GetProperty("TalentPoints").GetInt32();
		int active = hero.GetProperty("CurrentPage").GetInt32();
		JsonElement[] pages = hero.GetProperty("Pages").EnumerateArray().ToArray();
		bool flag = earned < 0;
		bool flag2 = flag;
		if (!flag2)
		{
			bool flag3 = ((active < 0 || active > 2) ? true : false);
			flag2 = flag3;
		}
		if (flag2 || !pages.Select((JsonElement p) => p.GetProperty("PageIdx").GetInt32()).Order().SequenceEqual(new int[3] { 0, 1, 2 }))
		{
			throw new InvalidDataException("Three original talent pages required");
		}
		long total = 0L;
		JsonElement[] array = pages;
		for (int num = 0; num < array.Length; num++)
		{
			JsonElement page = array[num];
			Dictionary<int, int> levels = new Dictionary<int, int>();
			foreach (JsonElement talent in page.GetProperty("Talents").EnumerateArray())
			{
				int id = talent.GetProperty("Id").GetInt32();
				int rank = talent.GetProperty("Level").GetInt32();
				if (!_maps.TryGetValue(id, out (int, int, int[]) map))
				{
					throw new NotSupportedException("Other talent path needs its own original power gate");
				}
				if (rank < 1 || rank > map.Item2 || !levels.TryAdd(id, rank))
				{
					throw new InvalidDataException("Invalid original talent rank");
				}
			}
			if (levels.Values.Sum() > earned)
			{
				throw new InvalidDataException("Talent page overspends earned points");
			}
			foreach (KeyValuePair<int, int> pair in levels)
			{
				(int, int, int[]) map2 = _maps[pair.Key];
				if (map2.Item3.Any((int parent) => levels.GetValueOrDefault(parent) != _maps[parent].Cap))
				{
					throw new InvalidDataException("Original max-rank prerequisite absent");
				}
				if (page.GetProperty("PageIdx").GetInt32() == active)
				{
					total = checked(total + _nodes[(map2.Item1, pair.Value)]);
				}
			}
		}
		return total;
	}
}
