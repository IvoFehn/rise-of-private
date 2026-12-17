// Reconstructed with ilspycmd 9.1 from the retained own Rok.Quests.dll (sha256 e0934034a9b9bc30e6d3e9acd0d0c61ac61542e088f48cea081803ceb4bdda6d).
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Text.Json;
using Rok.Inventory;

namespace Rok.Quests;

public sealed class QuestCatalogue
{
	public const string OriginalSha256 = "786e1ccd4e07cdadf5443b1b37d995556ae6fe65448b857867686d28bbd3972b";

	private readonly ReadOnlyDictionary<(int Schema, int Id), QuestDefinition> _quests;

	public IReadOnlyDictionary<(int Schema, int Id), QuestDefinition> All => _quests;

	public string Sha256 => "786e1ccd4e07cdadf5443b1b37d995556ae6fe65448b857867686d28bbd3972b";

	public QuestCatalogue(string path)
	{
		byte[] array = File.ReadAllBytes(path);
		if (NativeItemDocumentCodec.Hash(array) != "786e1ccd4e07cdadf5443b1b37d995556ae6fe65448b857867686d28bbd3972b")
		{
			throw new InvalidDataException("Exact original complete catalogue required");
		}
		using JsonDocument jsonDocument = JsonDocument.Parse(array.AsSpan().StartsWith("\ufeff"u8) ? array[3..] : array);
		Dictionary<string, JsonElement> tables = jsonDocument.RootElement.GetProperty("tables").EnumerateArray().ToDictionary<JsonElement, string>((JsonElement x) => x.GetProperty("name").GetString(), StringComparer.Ordinal);
		Dictionary<int, JsonElement[]> dictionary = (from x in Rows("rewards_Rewards")
			group x by x.GetProperty("ID").GetInt32()).ToDictionary((IGrouping<int, JsonElement> x) => x.Key, (IGrouping<int, JsonElement> x) => x.ToArray());
		Dictionary<int, JsonElement> dictionary2 = Rows("items_items").ToDictionary((JsonElement x) => x.GetProperty("ID").GetInt32());
		Dictionary<(int, int), QuestDefinition> dictionary3 = new Dictionary<(int, int), QuestDefinition>();
		JsonElement[] array2 = Rows("quests_Quest");
		for (int num = 0; num < array2.Length; num++)
		{
			JsonElement q = array2[num];
			int num2 = N("ID");
			int num3 = N("Schema");
			int num4 = N("RewardID");
			if (num2 <= 0 || num3 < 0 || num4 < 0)
			{
				throw new InvalidDataException("Unambiguous original quest/reward identity required");
			}
			if (!dictionary.TryGetValue(num4, out var value))
			{
				if (num4 != 0)
				{
					throw new InvalidDataException("Nonzero original reward absent");
				}
				value = Array.Empty<JsonElement>();
			}
			List<QuestReward> list = new List<QuestReward>();
			JsonElement[] array3 = value;
			for (int num5 = 0; num5 < array3.Length; num5++)
			{
				JsonElement jsonElement = array3[num5];
				int @int = jsonElement.GetProperty("Type").GetInt32();
				int int2 = jsonElement.GetProperty("SubType").GetInt32();
				long int3 = jsonElement.GetProperty("Value").GetInt64();
				JsonElement? originalItem = null;
				if (int3 <= 0 || int2 <= 0)
				{
					throw new InvalidDataException("Positive original reward required");
				}
				if (@int == 2)
				{
					if (!dictionary2.TryGetValue(int2, out var value2))
					{
						throw new InvalidDataException("Original reward item absent");
					}
					originalItem = value2;
				}
				list.Add(new QuestReward(@int, int2, int3, jsonElement.Clone(), originalItem));
			}
			QuestDefinition value3 = new QuestDefinition(num3, num2, N("ConditionType"), N("Param1"), N("Param2"), q.GetProperty("Require").GetInt64(), N("ShowLevel"), N("Pull"), q.Clone(), list.AsReadOnly());
			if (!dictionary3.TryAdd((num3, num2), value3))
			{
				throw new InvalidDataException("Duplicate original compound quest identity");
			}
			int N(string k)
			{
				return q.GetProperty(k).GetInt32();
			}
		}
		if (dictionary3.Count != 21989)
		{
			throw new InvalidDataException("Entire original21989 catalogue required");
		}
		_quests = new ReadOnlyDictionary<(int, int), QuestDefinition>(dictionary3);
		JsonElement[] Rows(string name)
		{
			JsonElement jsonElement2 = tables[name];
			string[] cols = (from x in jsonElement2.GetProperty("columns").EnumerateArray()
				select x.GetProperty("name").GetString()).ToArray();
			if (cols.Distinct<string>(StringComparer.Ordinal).Count() != cols.Length)
			{
				throw new InvalidDataException("Duplicate original columns");
			}
			return jsonElement2.GetProperty("rows").EnumerateArray().Select(delegate(JsonElement r)
			{
				JsonElement[] cells = r.EnumerateArray().ToArray();
				if (cells.Length != cols.Length)
				{
					throw new InvalidDataException("Complete original row required");
				}
				return JsonSerializer.SerializeToElement(cols.Select((string c, int i) => (c: c, cells[i])).ToDictionary(((string c, JsonElement) x) => x.c, ((string c, JsonElement) x) => x.Item2));
			})
				.ToArray();
		}
	}

	public QuestDefinition Get(int schema, int id)
	{
		if (!_quests.TryGetValue((schema, id), out QuestDefinition value))
		{
			throw new KeyNotFoundException("Unknown original quest");
		}
		return value;
	}
}
