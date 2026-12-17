// Reconstructed from the retained own Hall4 server DLL; fresh native acceptance required.
#nullable enable annotations
#nullable disable warnings
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Npgsql;
using Rok.ConstructionV231;
using Rok.Inventory;
using Rok.Persistence;
using Rok.QuestLedger;
using Rok.Quests;

namespace Rok.NormalQuestsV378;

public sealed class NormalQuestStore : IDisposable
{
	private readonly NpgsqlDataSource _data;

	private readonly NormalQuestRules _rules;

	private readonly QuestDefinition _coreQuest;

	private readonly QuestConditionRegistry _conditions;

	private readonly QuestRewardPlanner _planner;

	private readonly QuestClaimLedger _ledger;

	private bool _ledgerInstalled;

	private readonly ResourceClaimLedger? _oldLedger;

	private readonly string _ledgerTerms;

	private readonly NativeHeroDocumentCodec _heroes;

	private readonly NativeItemDocumentCodec _items;

	public NormalQuestStore(string connection, NormalQuestRules rules, QuestCatalogue catalogue, NativeHeroDocumentCodec heroes, NativeItemDocumentCodec items)
	{
		NpgsqlConnectionStringBuilder c = new NpgsqlConnectionStringBuilder(connection);
		if (c.Host != "127.0.0.1" || c.Port != 15432 || string.IsNullOrEmpty(c.Password) || !Regex.IsMatch(c.Database ?? "", "^rok_dgwt_[a-f0-9]{32}$"))
		{
			throw new ArgumentException("Owned authenticated local candidate required");
		}
		_coreQuest = catalogue.Get(0, 202);
		_heroes = heroes;
		_items = items;
		_conditions = new QuestConditionRegistry(new IQuestCondition[1]
		{
			new BuildingLevelQuestCondition()
		});
		_planner = new QuestRewardPlanner(items, _conditions);
		_ledger = new QuestClaimLedger(catalogue, _conditions, heroes, items, new(int, int)[1] { (0, 202) }, "resource");
		using JsonDocument exact = JsonDocument.Parse(rules.Terms);
		if (ConstructionRules.TermsHash(exact.RootElement.GetProperty("originalQuest")) != ConstructionRules.TermsHash(_coreQuest.OriginalRow) || ConstructionRules.TermsHash(exact.RootElement.GetProperty("originalRewards")) != ConstructionRules.TermsHash(JsonSerializer.SerializeToElement(_coreQuest.Rewards.Select((QuestReward questReward) => questReward.OriginalRow))))
		{
			throw new InvalidDataException("Shared catalogue differs from immutable original Wall202 terms");
		}
		_data = NpgsqlDataSource.Create(c.ToString());
		_rules = rules;
		using NpgsqlConnection db = _data.OpenConnection();
		using NpgsqlTransaction tx = db.BeginTransaction();
		Scalar(db, tx, "SELECT pg_advisory_xact_lock(726510378)");
		Exec(db, tx, "CREATE TABLE IF NOT EXISTS native_normal_quest_v378_rules(\r\n revision text PRIMARY KEY,terms jsonb NOT NULL,terms_sha256 text NOT NULL CHECK(length(terms_sha256)=64));\r\nCREATE TABLE IF NOT EXISTS native_normal_quest_v378_claims(\r\n character_id bigint NOT NULL REFERENCES characters(id),quest_schema integer NOT NULL CHECK(quest_schema=0),\r\n quest_id integer NOT NULL CHECK(quest_id=202),account_id bigint NOT NULL REFERENCES accounts(id),\r\n rule_revision text NOT NULL REFERENCES native_normal_quest_v378_rules(revision),terms_sha256 text NOT NULL,\r\n current_param bigint NOT NULL CHECK(current_param>=1),input_state jsonb NOT NULL,resources_before jsonb NOT NULL,\r\n resources_after jsonb NOT NULL,committed_ms bigint NOT NULL,\r\n PRIMARY KEY(character_id,quest_schema,quest_id));\r\nCREATE TABLE IF NOT EXISTS native_normal_quest_v378_outbox(\r\n id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,character_id bigint NOT NULL,quest_schema integer NOT NULL,\r\n quest_id integer NOT NULL,payload jsonb NOT NULL,payload_sha256 text NOT NULL CHECK(length(payload_sha256)=64),created_ms bigint NOT NULL,\r\n UNIQUE(character_id,quest_schema,quest_id),\r\n FOREIGN KEY(character_id,quest_schema,quest_id) REFERENCES native_normal_quest_v378_claims(character_id,quest_schema,quest_id));");
		Exec(db, tx, "INSERT INTO native_normal_quest_v378_rules VALUES($1,$2::jsonb,$3) ON CONFLICT(revision) DO NOTHING", rules.Revision, rules.Terms, rules.TermsHash);
		using (NpgsqlCommand cmd = Cmd(db, tx, "SELECT terms::text,terms_sha256 FROM native_normal_quest_v378_rules WHERE revision=$1", rules.Revision))
		{
			using NpgsqlDataReader r = cmd.ExecuteReader();
			if (!r.Read())
			{
				throw new InvalidDataException("Quest immutable rules absent");
			}
			using JsonDocument d = JsonDocument.Parse(r.GetString(0));
			if (ConstructionRules.TermsHash(d.RootElement) != rules.TermsHash || r.GetString(1) != rules.TermsHash)
			{
				throw new InvalidDataException("Quest revision redefined");
			}
		}
		List<(long, long)> actors = new List<(long, long)>();
		using (NpgsqlCommand cmd2 = Cmd(db, tx, "SELECT id,account_id FROM characters ORDER BY id FOR UPDATE"))
		{
			using NpgsqlDataReader r2 = cmd2.ExecuteReader();
			while (r2.Read())
			{
				actors.Add((r2.GetInt64(0), r2.GetInt64(1)));
			}
		}
		if (Scalar(db, tx, "SELECT to_regclass('public.native_quest_ledger_v494_installation') IS NOT NULL") is bool num && num)
		{
			_oldLedger = new ResourceClaimLedger(catalogue, _conditions, heroes, items, new(int, int)[1] { (0, 202) });
		}
		Dictionary<string, JsonElement> legacy = new Dictionary<string, JsonElement>();
		foreach (var actor in actors)
		{
			if (History(db, tx, actor.Item2, actor.Item1).HasValue)
			{
				legacy.Add(QuestClaimLedger.LegacyKey(actor.Item1, 0, 202), Receipt(db, tx, actor.Item1));
			}
		}
		_ledger.Initialize(db, tx, legacy);
		_ledgerInstalled = true;
		_ledgerTerms = _ledger.BindTerms(db, tx, _coreQuest, _rules.Revision, exact.RootElement);
		foreach (var actor2 in actors)
		{
			History(db, tx, actor2.Item2, actor2.Item1);
		}
		tx.Commit();
	}

	public void Dispose()
	{
		_data.Dispose();
	}

	private static NpgsqlCommand Cmd(NpgsqlConnection db, NpgsqlTransaction tx, string sql, params object[] values)
	{
		NpgsqlCommand c = new NpgsqlCommand(sql, db, tx);
		foreach (object v in values)
		{
			c.Parameters.AddWithValue(v);
		}
		return c;
	}

	private static int Exec(NpgsqlConnection db, NpgsqlTransaction tx, string sql, params object[] values)
	{
		using NpgsqlCommand c = Cmd(db, tx, sql, values);
		return c.ExecuteNonQuery();
	}

	private static object? Scalar(NpgsqlConnection db, NpgsqlTransaction tx, string sql, params object[] values)
	{
		using NpgsqlCommand c = Cmd(db, tx, sql, values);
		return c.ExecuteScalar();
	}

	private static void Own(NpgsqlConnection db, NpgsqlTransaction tx, long account, long character)
	{
		if (account <= 0 || character <= 0 || !(Scalar(db, tx, "SELECT id FROM characters WHERE id=$1 AND account_id=$2 FOR UPDATE", character, account) is long))
		{
			throw new UnauthorizedAccessException("Foreign quest character");
		}
	}

	private OwnedQuestState CoreState(long account, long character, JsonElement input, IReadOnlyDictionary<int, long> resources)
	{
		OwnedQuestBuilding[] buildings = (from row in input.EnumerateArray()
			select new OwnedQuestBuilding(row.GetProperty("character_id").GetInt64(), row.GetProperty("native_schema").GetInt32(), row.GetProperty("id").GetString(), int.Parse(row.GetProperty("kind").GetString(), CultureInfo.InvariantCulture), row.GetProperty("level").GetInt32(), row.GetProperty("state").GetInt32(), row)).ToArray();
		if (buildings.Any((OwnedQuestBuilding b) => b.Type != _coreQuest.Param1))
		{
			throw new InvalidDataException("Captured Wall condition includes a different building type");
		}
		return new OwnedQuestState(account, character, Array.Empty<OwnedQuestHero>(), buildings, resources, Array.Empty<NativeItemDocument>(), _heroes, _items);
	}

	private (long Param, string Input) Progress(NpgsqlConnection db, NpgsqlTransaction tx, long account, long character)
	{
		if (Scalar(db, tx, "SELECT EXISTS(SELECT 1 FROM buildings WHERE character_id=$1 AND native_schema<>0)", character) is bool num && num)
		{
			throw new InvalidDataException("Unadmitted city schema for normal quest");
		}
		string rows = (string)Scalar(db, tx, "SELECT coalesce(jsonb_agg(to_jsonb(b.*) ORDER BY b.id),'[]'::jsonb)::text FROM buildings b WHERE character_id=$1 AND kind=$2", character, _coreQuest.Param1.ToString(CultureInfo.InvariantCulture));
		using JsonDocument input = JsonDocument.Parse(rows);
		QuestConditionResult result = _conditions.Evaluate(_coreQuest, CoreState(account, character, input.RootElement, Balances(db, tx, character)));
		return (Param: result.CurrentParam, Input: rows);
	}

	private static Dictionary<int, long> Balances(NpgsqlConnection db, NpgsqlTransaction tx, long character)
	{
		Dictionary<string, int> map = new Dictionary<string, int>
		{
			{ "food", 1 },
			{ "wood", 2 },
			{ "stone", 3 },
			{ "gold", 4 },
			{ "gems", 5 }
		};
		Dictionary<int, long> result = new Dictionary<int, long>();
		using NpgsqlCommand cmd = Cmd(db, tx, "SELECT kind,amount FROM resources WHERE character_id=$1 ORDER BY kind", character);
		using NpgsqlDataReader r = cmd.ExecuteReader();
		while (r.Read())
		{
			if (map.TryGetValue(r.GetString(0), out var type))
			{
				result.Add(type, r.GetInt64(1));
			}
		}
		if (result.Count != 5 || result.Values.Any((long v) => v < 0))
		{
			throw new InvalidDataException("Complete exact resources required");
		}
		return result;
	}

	private static JsonElement Receipt(NpgsqlConnection db, NpgsqlTransaction tx, long character)
	{
		string json = (string)Scalar(db, tx, "SELECT jsonb_build_object('claim',to_jsonb(c.*),'outbox',to_jsonb(o.*),'terms',to_jsonb(s.*))::text FROM native_normal_quest_v378_claims c JOIN native_normal_quest_v378_rules s ON s.revision=c.rule_revision JOIN native_normal_quest_v378_outbox o USING(character_id,quest_schema,quest_id) WHERE c.character_id=$1 AND c.quest_schema=0 AND c.quest_id=202", character);
		JsonObject node = JsonNode.Parse(json).AsObject();
		if (Scalar(db, tx, "SELECT to_regclass('public.native_quest_ledger_v494_installation') IS NOT NULL") is bool num && num)
		{
			node["priorResourceJournal"] = JsonNode.Parse((string)Scalar(db, tx, "SELECT jsonb_build_object('installation',(SELECT to_jsonb(i.*) FROM native_quest_ledger_v494_installation i WHERE id=1),'claims',(SELECT coalesce(jsonb_agg(to_jsonb(c.*) ORDER BY quest_id),'[]') FROM native_quest_ledger_v494_claims c WHERE character_id=$1),'outbox',(SELECT coalesce(jsonb_agg(to_jsonb(o.*) ORDER BY quest_id),'[]') FROM native_quest_ledger_v494_outbox o WHERE character_id=$1),'terms',(SELECT coalesce(jsonb_agg(to_jsonb(s.*) ORDER BY checksum),'[]') FROM native_quest_ledger_v494_terms s))::text", character));
		}
		return JsonSerializer.SerializeToElement(node);
	}

	private static JsonElement OriginalReceipt(JsonElement receipt)
	{
		JsonObject node = JsonNode.Parse(receipt.GetRawText()).AsObject();
		node.Remove("priorResourceJournal");
		return JsonSerializer.SerializeToElement(node);
	}

	private (long Id, long Param)? History(NpgsqlConnection db, NpgsqlTransaction tx, long account, long character)
	{
		checked
		{
			using NpgsqlCommand cmd = Cmd(db, tx, " SELECT c.current_param,c.account_id,c.terms_sha256,s.terms::text,s.terms_sha256,c.resources_after::text,\r\n  o.id,o.payload::text,o.payload_sha256,c.committed_ms,o.created_ms,c.resources_before::text,c.input_state::text\r\n FROM native_normal_quest_v378_claims c JOIN native_normal_quest_v378_rules s ON s.revision=c.rule_revision\r\n LEFT JOIN native_normal_quest_v378_outbox o USING(character_id,quest_schema,quest_id)\r\n WHERE c.character_id=$1 AND c.quest_schema=0 AND c.quest_id=202", character);
			using NpgsqlDataReader r = cmd.ExecuteReader();
			if (!r.Read())
			{
				r.Close();
				if (_ledgerInstalled)
				{
					_ledger.VerifyAbsence(db, tx, account, character, _coreQuest);
				}
				return null;
			}
			if (r.IsDBNull(6))
			{
				throw new InvalidDataException("Committed quest delivery missing");
			}
			using JsonDocument td = JsonDocument.Parse(r.GetString(3));
			using JsonDocument pd = JsonDocument.Parse(r.GetString(7));
			using JsonDocument bd = JsonDocument.Parse(r.GetString(5));
			using JsonDocument input = JsonDocument.Parse(r.GetString(12));
			using JsonDocument prior = JsonDocument.Parse(r.GetString(11));
			JsonElement originalQuest = JsonSerializer.SerializeToElement(_rules.Quest);
			JsonElement originalRewards = JsonSerializer.SerializeToElement(_rules.Rewards);
			if (r.GetInt64(1) != account || td.RootElement.GetProperty("catalogHash").GetString() != _rules.CatalogHash || ConstructionRules.TermsHash(td.RootElement.GetProperty("originalQuest")) != ConstructionRules.TermsHash(originalQuest) || ConstructionRules.TermsHash(td.RootElement.GetProperty("originalRewards")) != ConstructionRules.TermsHash(originalRewards) || _conditions.Evaluate(_coreQuest, CoreState(account, character, input.RootElement, prior.RootElement.EnumerateObject().ToDictionary((JsonProperty x) => int.Parse(x.Name, CultureInfo.InvariantCulture), (JsonProperty x) => x.Value.GetInt64()))).CurrentParam != r.GetInt64(0))
			{
				throw new InvalidDataException("Stored original quest condition and complete reward terms differ");
			}
			if (prior.RootElement.EnumerateObject().Count() != 5 || bd.RootElement.EnumerateObject().Count() != 5)
			{
				throw new InvalidDataException("Stored complete resource balances required");
			}
			QuestRewardPlan plan = _planner.Plan(_coreQuest, CoreState(account, character, input.RootElement, prior.RootElement.EnumerateObject().ToDictionary((JsonProperty x) => int.Parse(x.Name, CultureInfo.InvariantCulture), (JsonProperty x) => x.Value.GetInt64())));
			foreach (int type in Enumerable.Range(1, 5))
			{
				string key = type.ToString(CultureInfo.InvariantCulture);
				long delta = plan.ResourcesAfter[type] - plan.ResourcesBefore[type];
				if (prior.RootElement.GetProperty(key).GetInt64() < 0 || prior.RootElement.GetProperty(key).GetInt64() + delta != bd.RootElement.GetProperty(key).GetInt64())
				{
					throw new InvalidDataException("Stored quest resource delta differs from original reward");
				}
			}
			if (ConstructionRules.TermsHash(td.RootElement) != r.GetString(2) || r.GetString(2) != r.GetString(4) || ConstructionRules.TermsHash(pd.RootElement) != r.GetString(8) || pd.RootElement.GetProperty("questId").GetInt32() != 202 || pd.RootElement.GetProperty("currentParam").GetInt64() != r.GetInt64(0) || ConstructionRules.TermsHash(pd.RootElement.GetProperty("resources")) != ConstructionRules.TermsHash(bd.RootElement) || r.GetInt64(9) != r.GetInt64(10))
			{
				throw new InvalidDataException("Stored quest terms/result/delivery differ");
			}
			(long, long) result = (r.GetInt64(6), r.GetInt64(0));
			r.Close();
			if (_oldLedger != null && Scalar(db, tx, "SELECT EXISTS(SELECT 1 FROM native_quest_ledger_v494_claims WHERE character_id=$1 AND quest_schema=0 AND quest_id=202)", character) is bool num && num)
			{
				_oldLedger.VerifyOrLegacy(db, tx, account, character, _coreQuest, OriginalReceipt(Receipt(db, tx, character)));
			}
			if (_ledgerInstalled)
			{
				_ledger.VerifyOrLegacy(db, tx, account, character, _coreQuest, Receipt(db, tx, character), CoreState(account, character, input.RootElement, prior.RootElement.EnumerateObject().ToDictionary((JsonProperty x) => int.Parse(x.Name, CultureInfo.InvariantCulture), (JsonProperty x) => x.Value.GetInt64())));
			}
			return result;
		}
	}

	public NormalQuestSnapshot Read(long account, long character)
	{
		using NpgsqlConnection db = _data.OpenConnection();
		using NpgsqlTransaction tx = db.BeginTransaction();
		Own(db, tx, account, character);
		(long, long)? old = History(db, tx, account, character);
		(long, string) p = Progress(db, tx, account, character);
		tx.Commit();
		return (!old.HasValue) ? new NormalQuestSnapshot(new NormalQuestView[1]
		{
			new NormalQuestView(202, (p.Item1 < 1) ? 1 : 2, p.Item1)
		}, Array.Empty<int>()) : new NormalQuestSnapshot(Array.Empty<NormalQuestView>(), new int[1] { 202 });
	}

	public NormalQuestClaim Claim(long account, long character, int questId, Action? beforeCommit = null)
	{
		using NpgsqlConnection db = _data.OpenConnection();
		using NpgsqlTransaction tx = db.BeginTransaction();
		Own(db, tx, account, character);
		Dictionary<int, long> before = Balances(db, tx, character);
		if (questId != 202)
		{
			return new NormalQuestClaim(Applied: false, Replayed: false, "unadmitted-quest", 0L, new NormalQuestView(questId, 1, 0L), before);
		}
		(long, long)? old = History(db, tx, account, character);
		if (old.HasValue)
		{
			tx.Commit();
			return new NormalQuestClaim(Applied: false, Replayed: true, "already-claimed", old.Value.Item1, new NormalQuestView(202, 3, old.Value.Item2), before);
		}
		(long, string) p = Progress(db, tx, account, character);
		if (p.Item1 < 1)
		{
			return new NormalQuestClaim(Applied: false, Replayed: false, "quest-not-achieved", 0L, new NormalQuestView(202, 1, p.Item1), before);
		}
		using JsonDocument captured = JsonDocument.Parse(p.Item2);
		QuestRewardPlan plan = _planner.Plan(_coreQuest, CoreState(account, character, captured.RootElement, before));
		string[] names = new string[5] { "food", "wood", "stone", "gold", "gems" };
		foreach (KeyValuePair<int, long> pair in plan.ResourcesAfter.Where((KeyValuePair<int, long> keyValuePair) => keyValuePair.Value != before[keyValuePair.Key]))
		{
			if (Exec(db, tx, "UPDATE resources SET amount=$3 WHERE character_id=$1 AND kind=$2", character, names[pair.Key - 1], pair.Value) != 1)
			{
				throw new InvalidDataException("Quest reward resource absent");
			}
		}
		Dictionary<int, long> after = Balances(db, tx, character);
		long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
		Exec(db, tx, "INSERT INTO native_normal_quest_v378_claims VALUES($1,0,202,$2,$3,$4,$5,$6::jsonb,$7::jsonb,$8::jsonb,$9)", character, account, _rules.Revision, _rules.TermsHash, p.Item1, p.Item2, JsonSerializer.Serialize(before), JsonSerializer.Serialize(after), now);
		string payload = JsonSerializer.Serialize(new
		{
			questId = 202,
			currentParam = p.Item1,
			resources = after
		});
		using JsonDocument pd = JsonDocument.Parse(payload);
		long id = (long)Scalar(db, tx, "INSERT INTO native_normal_quest_v378_outbox(character_id,quest_schema,quest_id,payload,payload_sha256,created_ms) VALUES($1,0,202,$2::jsonb,$3,$4) RETURNING id", character, payload, ConstructionRules.TermsHash(pd.RootElement), now);
		_ledger.Append(db, tx, _coreQuest, CoreState(account, character, captured.RootElement, before), plan, _ledgerTerms, Receipt(db, tx, character), now);
		_ledger.VerifyOrLegacy(db, tx, account, character, _coreQuest, Receipt(db, tx, character));
		beforeCommit?.Invoke();
		tx.Commit();
		return new NormalQuestClaim(Applied: true, Replayed: false, "claimed", id, new NormalQuestView(202, 3, p.Item1), after);
	}
}
