// Reconstructed with ilspycmd 9.1 from the retained own Rok.Quests.dll (sha256 e0934034a9b9bc30e6d3e9acd0d0c61ac61542e088f48cea081803ceb4bdda6d).
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using Rok.Inventory;
using Rok.Persistence;

namespace Rok.Quests;

public sealed class OwnedQuestState
{
	public long Account { get; }

	public long Character { get; }

	public IReadOnlyList<OwnedQuestHero> Heroes { get; }

	public IReadOnlyList<OwnedQuestBuilding> Buildings { get; }

	public IReadOnlyDictionary<int, long> Resources { get; }

	public IReadOnlyDictionary<int, NativeItemDocument> Items { get; }

	public OwnedQuestState(long account, long character, IEnumerable<OwnedQuestHero> heroes, IEnumerable<OwnedQuestBuilding> buildings, IReadOnlyDictionary<int, long> resources, IEnumerable<NativeItemDocument> items, NativeHeroDocumentCodec heroCodec, NativeItemDocumentCodec itemCodec)
	{
		if (account <= 0 || character <= 0)
		{
			throw new UnauthorizedAccessException("Positive authenticated actor required");
		}
		Account = account;
		Character = character;
		OwnedQuestHero[] array = heroes.ToArray();
		OwnedQuestBuilding[] array2 = buildings.ToArray();
		NativeItemDocument[] array3 = items.ToArray();
		if (array.Any((OwnedQuestHero h) => h.CharacterId != character) || array2.Any((OwnedQuestBuilding b) => b.CharacterId != character))
		{
			throw new UnauthorizedAccessException("Foreign condition input");
		}
		if (array.Select((OwnedQuestHero h) => h.Document.HeroId).Distinct().Count() != array.Length || array2.Select((OwnedQuestBuilding b) => b.Id).Distinct<string>(StringComparer.Ordinal).Count() != array2.Length || array3.Select((NativeItemDocument x) => x.Id).Distinct().Count() != array3.Length)
		{
			throw new InvalidDataException("Duplicate owned input identity");
		}
		if (array.Any(delegate(OwnedQuestHero h)
		{
			bool flag = h.Revision < 1 || string.IsNullOrWhiteSpace(h.OperationKey) || h.Document.RealmSchema != 0;
			bool flag2 = flag;
			if (!flag2)
			{
				int level = h.Document.Level;
				bool flag3 = ((level < 1 || level > 60) ? true : false);
				flag2 = flag3;
			}
			return flag2;
		}) || array2.Any(delegate(OwnedQuestBuilding b)
		{
			bool flag = b.Schema != 0 || string.IsNullOrWhiteSpace(b.Id) || b.Type < 1 || b.CompletedLevel < 0;
			bool flag2 = flag;
			if (!flag2)
			{
				int state = b.State;
				bool flag3 = ((state < 1 || state > 3) ? true : false);
				flag2 = flag3;
			}
			return flag2;
		}))
		{
			throw new InvalidDataException("Unadmitted condition schema/state");
		}
		if (array.Any((OwnedQuestHero h) => heroCodec.Validate(h.Document.Json, h.Document.RealmSchema) != h.Document) || array3.Any((NativeItemDocument i) => itemCodec.ValidateInfo(i.Json) != i))
		{
			throw new InvalidDataException("Condition/inventory document metadata differs from original codec");
		}
		OwnedQuestBuilding[] array4 = array2;
		foreach (OwnedQuestBuilding ownedQuestBuilding in array4)
		{
			JsonElement capturedRow = ownedQuestBuilding.CapturedRow;
			string text = capturedRow.GetProperty("kind").GetString();
			int num2 = ((text == "city_hall") ? 1 : int.Parse(text, CultureInfo.InvariantCulture));
			if (capturedRow.GetProperty("character_id").GetInt64() != ownedQuestBuilding.CharacterId || capturedRow.GetProperty("native_schema").GetInt32() != ownedQuestBuilding.Schema || capturedRow.GetProperty("id").GetString() != ownedQuestBuilding.Id || capturedRow.GetProperty("state").GetInt32() != ownedQuestBuilding.State || capturedRow.GetProperty("level").GetInt32() != ownedQuestBuilding.CompletedLevel || num2 != ownedQuestBuilding.Type)
			{
				throw new InvalidDataException("Whole captured building and evaluation fields differ");
			}
		}
		if (resources.Count != 5 || !resources.Keys.Order().SequenceEqual(Enumerable.Range(1, 5)) || resources.Values.Any((long v) => v < 0) || array3.Any((NativeItemDocument x) => x.Count < 0))
		{
			throw new InvalidDataException("Complete nonnegative owned inventories");
		}
		Heroes = Array.AsReadOnly(array);
		Buildings = Array.AsReadOnly(array2.Select((OwnedQuestBuilding b) => b with
		{
			CapturedRow = b.CapturedRow.Clone()
		}).ToArray());
		Resources = new ReadOnlyDictionary<int, long>(new Dictionary<int, long>(resources));
		Items = new ReadOnlyDictionary<int, NativeItemDocument>(array3.ToDictionary((NativeItemDocument x) => x.Id));
	}
}
