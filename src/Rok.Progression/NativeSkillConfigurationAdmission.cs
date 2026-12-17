// Reconstructed from the retained own Hall4 progression DLL; fresh native acceptance required.
#nullable enable annotations
#nullable disable warnings
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using Rok.Inventory;

namespace Rok.Progression;

public static class NativeSkillConfigurationAdmission
{
	public const string Revision = "staged-native-skill-single-candidate-v1";

	public const string GlobalSha256 = "6316ceec29bbc33dc06a4987ee80ecc01c97e1631487ffd5d8eaee7b1369532e";

	public const string TrainingRevision = "staged-native-skill-and-training-v88";

	public const string ConstructionRevision = "staged-native-construction-v231";

	public const string ConstructionSha256 = "0d2cf437a72f5f165b68c2742b36ca7e94d71dd69d545049e6fe1e10c1a069f7";

	public const string CityUpgradeRevision = "staged-native-city-upgrades-v286";

	public const string CityUpgradeSha256 = "257707680efc9ab172bd2f3458abadf541e6f98d28e300dc740009a6d577bcda";

	public const string ResourceBuildingRevision = "staged-native-resource-buildings-v319";

	public const string ResourceBuildingSha256 = "80dec827fe4d5f0d12f2496013db5b638cd2871223acf0048a84dc60fdcf7eaf";

	public const string MillRevision = "staged-native-farm-and-mill-v346";

	public const string MillSha256 = "e98ee3beca92a51112ed7a6682a192813252d83e4e4b48aa0b556bd15193035d";

	public const string QuestRevision = "staged-native-wall-quest-v378";

	public const string QuestSha256 = "88f8986f9f828d0442319a4c9ec6ff61e64b50f257ebf9f75e3fa65e3dddc65f";

	public const string QuestItemsRevision = "staged-native-quest-items-v393";

	public const string QuestItemsSha256 = "bdf1c0a41def57f9496e836952514c6ff2f03f0f3dcb5bb6f2e9d79d8fe49663";

	public const string ScoutRevision = "staged-native-scout-construction-v898";

	public const string ScoutSha256 = "faf24bf685964403947c791c499b798b6b717f63f386ce38d1261ae3063d03cc";

	public static string PreservedQuestConfiguration(string current)
	{
		Require(current);
		JsonObject jsonObject = JsonNode.Parse(current).AsObject();
		if (jsonObject["revision"]?.GetValue<string>() != "staged-native-scout-construction-v898")
		{
			return current;
		}
		jsonObject.Remove("nativeScoutCampV898");
		jsonObject["revision"] = "staged-native-quest-items-v393";
		string text = File.ReadAllText(Path.Combine(Environment.GetEnvironmentVariable("ROK_RETAINED_TEST_ROOT") ?? "../ROK_Local_Test", "candidates-v393", "game-rules.json"));
		Require(text);
		if (NativeItemDocumentCodec.Hash(Encoding.UTF8.GetBytes(text)) != "14f3fe86eb58cf6f01831b759d4436144523b7a6ee0dc6cd464cdc0607ca9470" || NativeHeroXpRules.Canonical(jsonObject.ToJsonString()) != NativeHeroXpRules.Canonical(text))
		{
			throw new InvalidDataException("Unchanged quest rules must retain their exact accepted history snapshot");
		}
		return text;
	}

	public static bool IsSkillRevision(string revision)
	{
		switch (revision)
		{
		case "staged-native-skill-single-candidate-v1":
		case "staged-native-skill-and-training-v88":
		case "staged-native-construction-v231":
		case "staged-native-city-upgrades-v286":
		case "staged-native-resource-buildings-v319":
		case "staged-native-farm-and-mill-v346":
		case "staged-native-wall-quest-v378":
		case "staged-native-quest-items-v393":
		case "staged-native-scout-construction-v898":
			return true;
		default:
			return false;
		}
	}

	public static void Require(string json)
	{
		string text = NativeHeroXpRules.Canonical(json);
		if (NativeItemDocumentCodec.Hash(text) == "6316ceec29bbc33dc06a4987ee80ecc01c97e1631487ffd5d8eaee7b1369532e")
		{
			return;
		}
		JsonObject jsonObject = JsonNode.Parse(text).AsObject();
		if (jsonObject["revision"]?.GetValue<string>() == "staged-native-scout-construction-v898")
		{
			if (NativeItemDocumentCodec.Hash(text) != "faf24bf685964403947c791c499b798b6b717f63f386ce38d1261ae3063d03cc")
			{
				throw new InvalidDataException("Exact whole native Scout snapshot required");
			}
			jsonObject.Remove("nativeScoutCampV898");
			jsonObject["revision"] = "staged-native-quest-items-v393";
			Require(jsonObject.ToJsonString());
			return;
		}
		if (jsonObject["revision"]?.GetValue<string>() == "staged-native-quest-items-v393")
		{
			if (NativeItemDocumentCodec.Hash(text) != "bdf1c0a41def57f9496e836952514c6ff2f03f0f3dcb5bb6f2e9d79d8fe49663")
			{
				throw new InvalidDataException("Exact whole quest item configuration required");
			}
			jsonObject.Remove("nativeQuestItemsV393");
			jsonObject["revision"] = "staged-native-wall-quest-v378";
			Require(jsonObject.ToJsonString());
			return;
		}
		if (jsonObject["revision"]?.GetValue<string>() == "staged-native-wall-quest-v378")
		{
			if (NativeItemDocumentCodec.Hash(text) != "88f8986f9f828d0442319a4c9ec6ff61e64b50f257ebf9f75e3fa65e3dddc65f")
			{
				throw new InvalidDataException("Exact whole Wall quest configuration required");
			}
			jsonObject.Remove("nativeNormalQuestsV378");
			jsonObject["revision"] = "staged-native-farm-and-mill-v346";
			Require(jsonObject.ToJsonString());
			return;
		}
		if (jsonObject["revision"]?.GetValue<string>() == "staged-native-farm-and-mill-v346")
		{
			if (NativeItemDocumentCodec.Hash(text) != "e98ee3beca92a51112ed7a6682a192813252d83e4e4b48aa0b556bd15193035d")
			{
				throw new InvalidDataException("Exact complete Farm and Mill configuration required");
			}
			jsonObject.Remove("nativeResourceBuildingsV346");
			jsonObject["revision"] = "staged-native-resource-buildings-v319";
			Require(jsonObject.ToJsonString());
			return;
		}
		if (jsonObject["revision"]?.GetValue<string>() == "staged-native-resource-buildings-v319")
		{
			if (NativeItemDocumentCodec.Hash(text) != "80dec827fe4d5f0d12f2496013db5b638cd2871223acf0048a84dc60fdcf7eaf")
			{
				throw new InvalidDataException("Exact complete resource building configuration required");
			}
			jsonObject.Remove("nativeResourceBuildingsV319");
			jsonObject["revision"] = "staged-native-city-upgrades-v286";
			Require(jsonObject.ToJsonString());
			return;
		}
		if (jsonObject["revision"]?.GetValue<string>() == "staged-native-city-upgrades-v286")
		{
			if (NativeItemDocumentCodec.Hash(text) != "257707680efc9ab172bd2f3458abadf541e6f98d28e300dc740009a6d577bcda")
			{
				throw new InvalidDataException("Exact complete city upgrade configuration required");
			}
			jsonObject.Remove("nativeCityUpgradeV286");
			jsonObject["revision"] = "staged-native-construction-v231";
			Require(jsonObject.ToJsonString());
			return;
		}
		if (jsonObject["revision"]?.GetValue<string>() == "staged-native-construction-v231")
		{
			if (NativeItemDocumentCodec.Hash(text) != "0d2cf437a72f5f165b68c2742b36ca7e94d71dd69d545049e6fe1e10c1a069f7")
			{
				throw new InvalidDataException("Exact complete construction configuration required");
			}
			jsonObject.Remove("nativeConstructionV231");
			jsonObject["revision"] = "staged-native-skill-and-training-v88";
			Require(jsonObject.ToJsonString());
			return;
		}
		if (jsonObject["revision"]?.GetValue<string>() != "staged-native-skill-and-training-v88" || !(jsonObject["nativeTrainingV87"] is JsonObject jsonObject2))
		{
			throw new InvalidDataException("Unadmitted complete global rule snapshot");
		}
		string[] source = new string[9] { "foodPerUnit", "woodPerUnit", "secondsPerUnit", "capacity", "provenance", "verification", "serverExecutionAccepted", "cancelRefundAccepted", "allVariantsAccepted" };
		if (!jsonObject2.Select<KeyValuePair<string, JsonNode>, string>((KeyValuePair<string, JsonNode> p) => p.Key).Order().SequenceEqual(source.Order()) || jsonObject2["foodPerUnit"].GetValue<long>() != 50 || jsonObject2["woodPerUnit"].GetValue<long>() != 50 || jsonObject2["secondsPerUnit"].GetValue<long>() != 15 || jsonObject2["capacity"].GetValue<int>() != 20 || jsonObject2["provenance"].GetValue<string>() != "Original Windows1.1.12.20 native unbuffed schema0 barracks level1 unit1" || jsonObject2["verification"].GetValue<string>() != "native-training-read-v86-verified-20260930.json" || jsonObject2["serverExecutionAccepted"].GetValue<bool>() || jsonObject2["cancelRefundAccepted"].GetValue<bool>() || jsonObject2["allVariantsAccepted"].GetValue<bool>())
		{
			throw new InvalidDataException("Unverified training rule or display override");
		}
		jsonObject.Remove("nativeTrainingV87");
		jsonObject["revision"] = "staged-native-skill-single-candidate-v1";
		if (!(NativeItemDocumentCodec.Hash(NativeHeroXpRules.Canonical(jsonObject.ToJsonString())) != "6316ceec29bbc33dc06a4987ee80ecc01c97e1631487ffd5d8eaee7b1369532e"))
		{
			return;
		}
		throw new InvalidDataException("Every preexisting global rule must remain exactly the accepted snapshot");
	}
}
