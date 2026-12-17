// Reconstructed from the retained own Hall4 progression DLL; fresh native acceptance required.
#nullable enable annotations
#nullable disable warnings
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using Rok.Inventory;

namespace Rok.Progression;

public sealed record NativeQuestRewardRules(string Revision, string Terms, string Hash)
{
	public static NativeQuestRewardRules Load(string configuration, string catalogue)
	{
		string text = NativeSkillConfigurationAdmission.PreservedQuestConfiguration(File.ReadAllText(configuration));
		byte[] array = File.ReadAllBytes(catalogue);
		string text2 = NativeItemDocumentCodec.Hash(array);
		if (text2 != "786e1ccd4e07cdadf5443b1b37d995556ae6fe65448b857867686d28bbd3972b")
		{
			throw new InvalidDataException("Original complete catalogue required");
		}
		JsonDocument cat = JsonDocument.Parse(array.AsSpan().StartsWith("\ufeff"u8) ? array[3..] : array);
		try
		{
			using JsonDocument jsonDocument = JsonDocument.Parse(text);
			JsonElement rootElement = jsonDocument.RootElement;
			JsonElement property = rootElement.GetProperty("nativeQuestItemsV393");
			string text3 = rootElement.GetProperty("revision").GetString();
			bool flag = ((text3 == "staged-native-quest-items-v393" || text3 == "staged-native-scout-construction-v898") ? true : false);
			if (!flag || property.GetProperty("catalogSha256").GetString() != text2 || property.GetProperty("schema").GetInt32() != 0 || !(from x in property.GetProperty("admittedIds").EnumerateArray()
				select x.GetInt32()).SequenceEqual(new int[1] { 6852 }) || property.GetProperty("originalServerEntitlementRulesAccepted").GetBoolean() || property.GetProperty("originalReplayPolicyAccepted").GetBoolean() || property.GetProperty("overrides").GetArrayLength() != 0)
			{
				throw new InvalidDataException("Bounded local entitlement policy required");
			}
			JsonElement property2 = property.GetProperty("verification");
			if (NativeItemDocumentCodec.Hash(File.ReadAllBytes(property2.GetProperty("path").GetString())) != property2.GetProperty("sha256").GetString())
			{
				throw new InvalidDataException("Accepted native predecessor changed");
			}
			return Materialize(text,text2,Table("quests_Quest"),Table("rewards_Rewards"),Table("items_items"));
		}
		finally
		{
			if (cat != null)
			{
				((IDisposable)cat).Dispose();
			}
		}
		Dictionary<string, JsonElement>[] Table(string name)
		{
			JsonElement jsonElement = cat.RootElement.GetProperty("tables").EnumerateArray().Single((JsonElement t) => t.GetProperty("name").GetString() == name);
			string[] f = (from x in jsonElement.GetProperty("columns").EnumerateArray()
				select x.GetProperty("name").GetString()).ToArray();
			return (from r in jsonElement.GetProperty("rows").EnumerateArray()
				select f.Select((string n, int i) => (n: n, value: r[i].Clone())).ToDictionary(((string n, JsonElement value) x) => x.n, ((string n, JsonElement value) x) => x.value)).ToArray();
		}
	}
    // Original data recovery only; the lost native predecessor remains unproven.
    public static NativeQuestRewardRules FromRecoveredInputs(Rok.ProtocolInputs.VerifiedNativeRuleInput input)
    {
        var text = NativeSkillConfigurationAdmission.PreservedQuestConfiguration(input.BaseConfiguration.GetRawText());
        return Materialize(text,input.CatalogSha256,input.Table("quests_Quest"),input.Table("rewards_Rewards"),input.Table("items_items"));
    }
    private static NativeQuestRewardRules Materialize(string text,string text2,Dictionary<string,JsonElement>[] questRows,
        Dictionary<string,JsonElement>[] rewardRows,Dictionary<string,JsonElement>[] itemRows)
    {
        using var global=JsonDocument.Parse(text);
        var rootElement=global.RootElement;
			JsonElement property = rootElement.GetProperty("nativeQuestItemsV393");
			string text3 = rootElement.GetProperty("revision").GetString();
			bool flag = ((text3 == "staged-native-quest-items-v393" || text3 == "staged-native-scout-construction-v898") ? true : false);
			if (!flag || property.GetProperty("catalogSha256").GetString() != text2 || property.GetProperty("schema").GetInt32() != 0 || !(from x in property.GetProperty("admittedIds").EnumerateArray()
				select x.GetInt32()).SequenceEqual(new int[1] { 6852 }) || property.GetProperty("originalServerEntitlementRulesAccepted").GetBoolean() || property.GetProperty("originalReplayPolicyAccepted").GetBoolean() || property.GetProperty("overrides").GetArrayLength() != 0)
			{
				throw new InvalidDataException("Bounded local entitlement policy required");
			}
			Dictionary<string, JsonElement>[] array2 = questRows;
			if (array2.Length != 21989 || array2.Select((Dictionary<string, JsonElement> x) => (x["Schema"].GetInt32(), x["ID"].GetInt32())).Distinct().Count() != array2.Length)
			{
				throw new InvalidDataException("Unambiguous entire quest catalogue required");
			}
			Dictionary<string, JsonElement> dictionary = array2.Single((Dictionary<string, JsonElement> x) => x["Schema"].GetInt32() == 0 && x["ID"].GetInt32() == 6852);
			Dictionary<string, JsonElement>[] rewards = (from x in rewardRows
				where x["ID"].GetInt32() == 6852
				select x).ToArray();
			Dictionary<string, JsonElement> dictionary2 = itemRows.Single((Dictionary<string, JsonElement> x) => x["ID"].GetInt32() == 128);
			if (dictionary["ConditionType"].GetInt32() != 17 || dictionary["Param1"].GetInt32() != 0 || dictionary["Param2"].GetInt32() != 0 || dictionary["Require"].GetInt32() != 3 || dictionary["RewardID"].GetInt32() != 6852 || dictionary["Pull"].GetInt32() != 0 || rewards.Length != 3 || rewards.Single((Dictionary<string, JsonElement> x) => x["Type"].GetInt32() == 2 && x["SubType"].GetInt32() == 128)["Value"].GetInt64() != 3 || new int[2] { 1, 2 }.Any((int i) => rewards.Single((Dictionary<string, JsonElement> x) => x["Type"].GetInt32() == 1 && x["SubType"].GetInt32() == i)["Value"].GetInt64() != 3000) || dictionary2["OpType"].GetInt32() != 16 || dictionary2["OpValue"].GetInt32() != 100)
			{
				throw new InvalidDataException("Whole original6852 resource/item terms required");
			}
			string text4 = NativeHeroXpRules.Canonical(JsonSerializer.Serialize(new
			{
				originalQuest = dictionary,
				originalRewards = rewards,
				originalItem = dictionary2,
				globalHash = NativeItemDocumentCodec.Hash(Encoding.UTF8.GetBytes(text)),
				catalogHash = text2,
				localPolicy = property.Clone(),
				ruleRevision = rootElement.GetProperty("revision").GetString()
			}));
			return new NativeQuestRewardRules(rootElement.GetProperty("revision").GetString(), text4, NativeItemDocumentCodec.Hash(text4));
    }
}
