// Reconstructed from the retained own Hall4 server DLL; fresh native acceptance required.
#nullable enable annotations
#nullable disable warnings
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using Rok.ConstructionV231;
using Rok.Progression;

namespace Rok.NormalQuestsV378;

public sealed record NormalQuestRules(string Revision, string GlobalHash, string CatalogHash, Dictionary<string, JsonElement> Quest, Dictionary<string, JsonElement>[] Rewards, string Terms, string TermsHash)
{
	public static NormalQuestRules Load(string globalPath, string catalogPath)
	{
		string scopedGlobal = NativeSkillConfigurationAdmission.PreservedQuestConfiguration(File.ReadAllText(globalPath));
		byte[] bytes = File.ReadAllBytes(catalogPath);
		string hash = ConstructionRules.Hash(bytes);
		JsonDocument doc = JsonDocument.Parse(bytes.AsSpan().StartsWith("\ufeff"u8) ? bytes[3..] : bytes);
		try
		{
			using JsonDocument global = JsonDocument.Parse(scopedGlobal);
			JsonElement g = global.RootElement;
			JsonElement p = g.GetProperty("nativeNormalQuestsV378");
			if (p.GetProperty("catalogSha256").GetString() != hash || hash != "786e1ccd4e07cdadf5443b1b37d995556ae6fe65448b857867686d28bbd3972b" || p.GetProperty("schema").GetInt32() != 0 || !(from x in p.GetProperty("admittedIds").EnumerateArray()
				select x.GetInt32()).SequenceEqual(new int[1] { 202 }) || p.GetProperty("originalServerEntitlementRulesAccepted").GetBoolean() || p.GetProperty("originalReplayPolicyAccepted").GetBoolean() || p.GetProperty("legacyHistoryPolicy").GetString() != "fresh-local-claim-history" || p.GetProperty("overrides").GetArrayLength() != 0)
			{
				throw new InvalidDataException("Exact bounded original Wall2 reward candidate required");
			}
			JsonElement proof = p.GetProperty("verification");
			string proofPath = proof.GetProperty("path").GetString();
			if (ConstructionRules.Hash(File.ReadAllBytes(proofPath)) != proof.GetProperty("sha256").GetString())
			{
				throw new InvalidDataException("Native quest menu witness changed");
			}
			using JsonDocument gate = JsonDocument.Parse(File.ReadAllBytes(proofPath));
			if (!gate.RootElement.GetProperty("nativeOriginalQuestMenuAndListAccepted").GetBoolean() || gate.RootElement.GetProperty("activeNormalSchema").GetInt32() != 0)
			{
				throw new InvalidDataException("Actual original schema0 menu required");
			}
			return Materialize(scopedGlobal,hash,Table("quests_Quest"),Table("rewards_Rewards"));
		}
		finally
		{
			if (doc != null)
			{
				((IDisposable)doc).Dispose();
			}
		}
		Dictionary<string, JsonElement>[] Table(string name)
		{
			JsonElement t = doc.RootElement.GetProperty("tables").EnumerateArray().Single((JsonElement jsonElement) => jsonElement.GetProperty("name").GetString() == name);
			string[] fields = (from x in t.GetProperty("columns").EnumerateArray()
				select x.GetProperty("name").GetString()).ToArray();
			return (from row in t.GetProperty("rows").EnumerateArray()
				select fields.Select((string f, int i) => (f: f, value: row[i].Clone())).ToDictionary(((string f, JsonElement value) x) => x.f, ((string f, JsonElement value) x) => x.value)).ToArray();
		}
	}
    // Explicit original data recovery; a new native quest acceptance is pending.
    public static NormalQuestRules FromRecoveredInputs(Rok.ProtocolInputs.VerifiedNativeRuleInput input)
    {
        var scoped=NativeSkillConfigurationAdmission.PreservedQuestConfiguration(input.BaseConfiguration.GetRawText());
        return Materialize(scoped,input.CatalogSha256,input.Table("quests_Quest"),input.Table("rewards_Rewards"));
    }
    private static NormalQuestRules Materialize(string scopedGlobal,string hash,Dictionary<string,JsonElement>[] questRows,
        Dictionary<string,JsonElement>[] rewardRows)
    {
        using var global=JsonDocument.Parse(scopedGlobal);
        var g=global.RootElement;
			JsonElement p = g.GetProperty("nativeNormalQuestsV378");
			if (p.GetProperty("catalogSha256").GetString() != hash || hash != "786e1ccd4e07cdadf5443b1b37d995556ae6fe65448b857867686d28bbd3972b" || p.GetProperty("schema").GetInt32() != 0 || !(from x in p.GetProperty("admittedIds").EnumerateArray()
				select x.GetInt32()).SequenceEqual(new int[1] { 202 }) || p.GetProperty("originalServerEntitlementRulesAccepted").GetBoolean() || p.GetProperty("originalReplayPolicyAccepted").GetBoolean() || p.GetProperty("legacyHistoryPolicy").GetString() != "fresh-local-claim-history" || p.GetProperty("overrides").GetArrayLength() != 0)
			{
				throw new InvalidDataException("Exact bounded original Wall2 reward candidate required");
			}
			Dictionary<string, JsonElement>[] quests = questRows;
			if (quests.Length != 21989 || quests.Select((Dictionary<string, JsonElement> x) => (x["Schema"].GetInt32(), x["ID"].GetInt32())).Distinct().Count() != quests.Length)
			{
				throw new InvalidDataException("Complete unambiguous original quest catalogue required");
			}
			Dictionary<string, JsonElement> q = quests.Single((Dictionary<string, JsonElement> x) => x["Schema"].GetInt32() == 0 && x["ID"].GetInt32() == 202);
			Dictionary<string, JsonElement>[] rewards = (from x in rewardRows
				where x["ID"].GetInt32() == q["RewardID"].GetInt32()
				select x).ToArray();
			if (q["ConditionType"].GetInt32() != 8 || q["Param1"].GetInt32() != 6 || q["Param2"].GetInt32() != 2 || q["Require"].GetInt32() != 1 || q["ShowLevel"].GetInt32() != 1 || q["Pull"].GetInt32() != 0 || rewards.Length != 2 || rewards.Any((Dictionary<string, JsonElement> x) => x["Type"].GetInt32() != 1) || rewards.Single((Dictionary<string, JsonElement> x) => x["SubType"].GetInt32() == 1)["Value"].GetInt64() != 2500 || rewards.Single((Dictionary<string, JsonElement> x) => x["SubType"].GetInt32() == 2)["Value"].GetInt64() != 1750)
			{
				throw new InvalidDataException("Original full Quest202 and both Reward602 rows required");
			}
			string terms = JsonSerializer.Serialize(new
			{
				originalQuest = q,
				originalRewards = rewards,
				schema = 0,
				ruleRevision = g.GetProperty("revision").GetString(),
				globalHash = ConstructionRules.Hash(Encoding.UTF8.GetBytes(scopedGlobal)),
				catalogHash = hash,
				localPolicy = p.Clone()
			});
			using JsonDocument td = JsonDocument.Parse(terms);
			return new NormalQuestRules(g.GetProperty("revision").GetString(), ConstructionRules.Hash(Encoding.UTF8.GetBytes(scopedGlobal)), hash, q, rewards, terms, ConstructionRules.TermsHash(td.RootElement));
    }
}
