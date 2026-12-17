// Reconstructed from the retained own Hall4 progression DLL; fresh native acceptance required.
#nullable enable annotations
#nullable disable warnings
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using Npgsql;
using Rok.Inventory;
using Rok.Persistence;
using Rok.Progression;
using Rok.Quests;

namespace Rok.QuestLedger;

public sealed class QuestClaimLedger
{
	private const string Contract = "quest-claim-ledger-v512;owned-write-lock;readonly-history;snapshot-plan;atomic-claim-outbox;legacy-snapshot-no-grants;resources-and-nonexpiring-items;local-admission-not-original-entitlement";

	private readonly QuestCatalogue _catalogue;

	private readonly QuestRewardPlanner _planner;

	private readonly NativeHeroDocumentCodec _heroes;

	private readonly NativeItemDocumentCodec _items;

	private readonly HashSet<(int Schema, int Id)> _admitted;

	private readonly string _domain;

	public QuestClaimLedger(QuestCatalogue catalogue, QuestConditionRegistry conditions, NativeHeroDocumentCodec heroes, NativeItemDocumentCodec items, IEnumerable<(int Schema, int Id)> admitted, string domain)
	{
		_catalogue = catalogue;
		_planner = new QuestRewardPlanner(items, conditions);
		_heroes = heroes;
		_items = items;
		_admitted = admitted.ToHashSet();
		_domain = domain;
		if ((!(domain == "resource") && !(domain == "items")) || 1 == 0 || _admitted.Count == 0 || _admitted.Any(((int Schema, int Id) k) => _catalogue.Get(k.Schema, k.Id).Rewards.Any(delegate(QuestReward r)
		{
			int type = r.Type;
			bool flag = (uint)(type - 1) <= 1u;
			return !flag || (r.Type == 2 && r.OriginalItem.Value.GetProperty("LastTime").GetInt64() != 0);
		})))
		{
			throw new NotSupportedException("Common ledger requires explicit original nonexpiring reward admissions");
		}
	}

	private static NpgsqlCommand Cmd(NpgsqlConnection db, NpgsqlTransaction tx, string sql, params object[] args)
	{
		if (tx.Connection != db)
		{
			throw new InvalidOperationException("Same live owning transaction required");
		}
		NpgsqlCommand npgsqlCommand = new NpgsqlCommand(sql, db, tx);
		foreach (object value in args)
		{
			npgsqlCommand.Parameters.AddWithValue(value);
		}
		return npgsqlCommand;
	}

	private static object? Scalar(NpgsqlConnection db, NpgsqlTransaction tx, string sql, params object[] args)
	{
		using NpgsqlCommand npgsqlCommand = Cmd(db, tx, sql, args);
		return npgsqlCommand.ExecuteScalar();
	}

	private static int Exec(NpgsqlConnection db, NpgsqlTransaction tx, string sql, params object[] args)
	{
		using NpgsqlCommand npgsqlCommand = Cmd(db, tx, sql, args);
		return npgsqlCommand.ExecuteNonQuery();
	}

	private static string Hash(JsonElement e)
	{
		return NativeItemDocumentCodec.Hash(NativeHeroXpRules.Canonical(e.GetRawText()));
	}

	private static JsonElement Json(object o)
	{
		return JsonSerializer.SerializeToElement(o);
	}

	public static string LegacyKey(long character, int schema, int id)
	{
		return character.ToString(CultureInfo.InvariantCulture) + ":" + schema.ToString(CultureInfo.InvariantCulture) + ":" + id.ToString(CultureInfo.InvariantCulture);
	}

	private static void Own(NpgsqlConnection db, NpgsqlTransaction tx, long account, long character, bool locked)
	{
		if (account < 1 || character < 1 || !(Scalar(db, tx, "SELECT id FROM characters WHERE id=$1 AND account_id=$2" + (locked ? " FOR UPDATE" : ""), character, account) is long))
		{
			throw new UnauthorizedAccessException("Foreign claim ledger actor");
		}
	}

	public void Initialize(NpgsqlConnection db, NpgsqlTransaction tx, IReadOnlyDictionary<string, JsonElement> verifiedLegacy)
	{
		Scalar(db, tx, "SELECT pg_advisory_xact_lock(726510512)");
		if (!(Scalar(db, tx, "SELECT to_regclass('public.native_quest_claim_ledger_v512_installation') IS NOT NULL") is bool num) || !num)
		{
			if (Scalar(db, tx, "SELECT EXISTS(SELECT 1 FROM pg_tables WHERE schemaname='public' AND tablename LIKE 'native_quest_claim_ledger_v512_%')") is bool num2 && num2)
			{
				throw new InvalidDataException("Partial ledger installation refused");
			}
			Exec(db, tx, "CREATE TABLE native_quest_claim_ledger_v512_installation(\r\n domain text PRIMARY KEY CHECK(domain IN ('resource','items')),contract text NOT NULL,legacy_snapshot jsonb NOT NULL,checksum text NOT NULL CHECK(length(checksum)=64));\r\nCREATE TABLE native_quest_claim_ledger_v512_terms(\r\n checksum text PRIMARY KEY CHECK(length(checksum)=64),revision text NOT NULL,quest_schema integer NOT NULL,quest_id integer NOT NULL,terms jsonb NOT NULL);\r\nCREATE TABLE native_quest_claim_ledger_v512_claims(\r\n character_id bigint NOT NULL REFERENCES characters(id),quest_schema integer NOT NULL CHECK(quest_schema>=0),quest_id integer NOT NULL CHECK(quest_id>0),\r\n account_id bigint NOT NULL REFERENCES accounts(id),terms_sha256 text NOT NULL REFERENCES native_quest_claim_ledger_v512_terms(checksum),\r\n journal jsonb NOT NULL,journal_sha256 text NOT NULL CHECK(length(journal_sha256)=64),committed_ms bigint NOT NULL CHECK(committed_ms>0),\r\n PRIMARY KEY(character_id,quest_schema,quest_id));\r\nCREATE TABLE native_quest_claim_ledger_v512_outbox(\r\n id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,character_id bigint NOT NULL,quest_schema integer NOT NULL,quest_id integer NOT NULL,\r\n payload jsonb NOT NULL,payload_sha256 text NOT NULL CHECK(length(payload_sha256)=64),created_ms bigint NOT NULL,\r\n UNIQUE(character_id,quest_schema,quest_id),FOREIGN KEY(character_id,quest_schema,quest_id) REFERENCES native_quest_claim_ledger_v512_claims(character_id,quest_schema,quest_id));");
		}
		if (!(Scalar(db, tx, "SELECT EXISTS(SELECT 1 FROM native_quest_claim_ledger_v512_installation WHERE domain=$1)", _domain) is bool num3) || !num3)
		{
			JsonElement legacy = Json(verifiedLegacy);
			Exec(db, tx, "INSERT INTO native_quest_claim_ledger_v512_installation VALUES($1,$2,$3::jsonb,$4)", _domain, "quest-claim-ledger-v512;owned-write-lock;readonly-history;snapshot-plan;atomic-claim-outbox;legacy-snapshot-no-grants;resources-and-nonexpiring-items;local-admission-not-original-entitlement", legacy.GetRawText(), Hash(Json(new
			{
				contract = "quest-claim-ledger-v512;owned-write-lock;readonly-history;snapshot-plan;atomic-claim-outbox;legacy-snapshot-no-grants;resources-and-nonexpiring-items;local-admission-not-original-entitlement",
				domain = _domain,
				legacy = legacy
			})));
		}
		foreach (JsonProperty item in Installation(db, tx).EnumerateObject())
		{
			if (!verifiedLegacy.TryGetValue(item.Name, out var value) || Hash(value) != Hash(item.Value))
			{
				throw new InvalidDataException("Verified legacy predecessor removed or changed");
			}
		}
	}

	private JsonElement Installation(NpgsqlConnection db, NpgsqlTransaction tx)
	{
		using NpgsqlCommand npgsqlCommand = Cmd(db, tx, "SELECT contract,legacy_snapshot::text,checksum FROM native_quest_claim_ledger_v512_installation WHERE domain=$1", _domain);
		using NpgsqlDataReader npgsqlDataReader = npgsqlCommand.ExecuteReader();
		if (!npgsqlDataReader.Read())
		{
			throw new InvalidDataException("Ledger installation absent");
		}
		string text = npgsqlDataReader.GetString(0);
		using JsonDocument jsonDocument = JsonDocument.Parse(npgsqlDataReader.GetString(1));
		JsonElement jsonElement = jsonDocument.RootElement.Clone();
		if (text != "quest-claim-ledger-v512;owned-write-lock;readonly-history;snapshot-plan;atomic-claim-outbox;legacy-snapshot-no-grants;resources-and-nonexpiring-items;local-admission-not-original-entitlement" || jsonElement.ValueKind != JsonValueKind.Object || Hash(Json(new
		{
			contract = text,
			domain = _domain,
			legacy = jsonElement
		})) != npgsqlDataReader.GetString(2) || npgsqlDataReader.Read())
		{
			throw new InvalidDataException("Immutable ledger installation differs");
		}
		return jsonElement;
	}

	public string BindTerms(NpgsqlConnection db, NpgsqlTransaction tx, QuestDefinition q, string revision, JsonElement originalLocalTerms)
	{
		Admit(q);
		if (string.IsNullOrWhiteSpace(revision))
		{
			throw new InvalidDataException("Captured revision required");
		}
		JsonElement e = Json(new
		{
			contract = "quest-claim-ledger-v512;owned-write-lock;readonly-history;snapshot-plan;atomic-claim-outbox;legacy-snapshot-no-grants;resources-and-nonexpiring-items;local-admission-not-original-entitlement",
			domain = _domain,
			catalogueSha256 = _catalogue.Sha256,
			schema = q.Schema,
			id = q.Id,
			revision = revision,
			originalQuest = q.OriginalRow,
			originalRewards = q.Rewards.Select((QuestReward r) => r.OriginalRow),
			originalItems = from r in q.Rewards
				where r.Type == 2
				select r.OriginalItem.Value,
			localTerms = originalLocalTerms
		});
		string text = Hash(e);
		Exec(db, tx, "INSERT INTO native_quest_claim_ledger_v512_terms VALUES($1,$2,$3,$4,$5::jsonb) ON CONFLICT(checksum) DO NOTHING", text, revision, q.Schema, q.Id, e.GetRawText());
		JsonElement e2 = Terms(db, tx, text, q);
		if (Hash(e2) != text)
		{
			throw new InvalidDataException("Captured ledger terms changed");
		}
		return text;
	}

	private void Admit(QuestDefinition q)
	{
		if (!_admitted.Contains((q.Schema, q.Id)) || Hash(Json(q)) != Hash(Json(_catalogue.Get(q.Schema, q.Id))) || q.Rewards.Any(delegate(QuestReward r)
		{
			int type = r.Type;
			bool flag = (uint)(type - 1) <= 1u;
			return !flag || (r.Type == 2 && r.OriginalItem.Value.GetProperty("LastTime").GetInt64() != 0);
		}))
		{
			throw new NotSupportedException("Unadmitted original complete claim definition");
		}
	}

	private JsonElement Terms(NpgsqlConnection db, NpgsqlTransaction tx, string hash, QuestDefinition q)
	{
		using NpgsqlCommand npgsqlCommand = Cmd(db, tx, "SELECT revision,quest_schema,quest_id,terms::text FROM native_quest_claim_ledger_v512_terms WHERE checksum=$1", hash);
		using NpgsqlDataReader npgsqlDataReader = npgsqlCommand.ExecuteReader();
		if (!npgsqlDataReader.Read())
		{
			throw new InvalidDataException("Claim terms absent");
		}
		using JsonDocument jsonDocument = JsonDocument.Parse(npgsqlDataReader.GetString(3));
		JsonElement rootElement = jsonDocument.RootElement;
		if (Hash(rootElement) != hash || rootElement.GetProperty("contract").GetString() != "quest-claim-ledger-v512;owned-write-lock;readonly-history;snapshot-plan;atomic-claim-outbox;legacy-snapshot-no-grants;resources-and-nonexpiring-items;local-admission-not-original-entitlement" || rootElement.GetProperty("domain").GetString() != _domain || rootElement.GetProperty("catalogueSha256").GetString() != _catalogue.Sha256 || npgsqlDataReader.GetInt32(1) != q.Schema || npgsqlDataReader.GetInt32(2) != q.Id || rootElement.GetProperty("schema").GetInt32() != q.Schema || rootElement.GetProperty("id").GetInt32() != q.Id || npgsqlDataReader.GetString(0) != rootElement.GetProperty("revision").GetString() || Hash(rootElement.GetProperty("originalQuest")) != Hash(q.OriginalRow) || Hash(rootElement.GetProperty("originalRewards")) != Hash(Json(q.Rewards.Select((QuestReward x) => x.OriginalRow))) || Hash(rootElement.GetProperty("originalItems")) != Hash(Json(from r in q.Rewards
			where r.Type == 2
			select r.OriginalItem.Value)))
		{
			throw new InvalidDataException("Whole original immutable ledger terms differ");
		}
		return rootElement.Clone();
	}

	private static JsonElement Capture(OwnedQuestState s)
	{
		return Json(new
		{
			account = s.Account,
			character = s.Character,
			heroes = s.Heroes.Select((OwnedQuestHero h) => new
			{
				character = h.CharacterId,
				revision = h.Revision,
				key = h.OperationKey,
				schema = h.Document.RealmSchema,
				message = JsonSerializer.Deserialize<JsonElement>(h.Document.Json)
			}),
			buildings = s.Buildings.Select((OwnedQuestBuilding b) => b.CapturedRow),
			resources = s.Resources,
			items = from i in s.Items.Values
				orderby i.Id
				select JsonSerializer.Deserialize<JsonElement>(i.Json)
		});
	}

	private OwnedQuestState Restore(JsonElement s)
	{
		IEnumerable<OwnedQuestHero> heroes = from h in s.GetProperty("heroes").EnumerateArray()
			select new OwnedQuestHero(h.GetProperty("character").GetInt64(), h.GetProperty("revision").GetInt64(), h.GetProperty("key").GetString(), _heroes.Validate(h.GetProperty("message").GetRawText(), h.GetProperty("schema").GetInt32()));
		IEnumerable<OwnedQuestBuilding> buildings = from b in s.GetProperty("buildings").EnumerateArray()
			select new OwnedQuestBuilding(b.GetProperty("character_id").GetInt64(), b.GetProperty("native_schema").GetInt32(), b.GetProperty("id").GetString(), (b.GetProperty("kind").GetString() == "city_hall") ? 1 : int.Parse(b.GetProperty("kind").GetString(), CultureInfo.InvariantCulture), b.GetProperty("level").GetInt32(), b.GetProperty("state").GetInt32(), b);
		Dictionary<int, long> resources = s.GetProperty("resources").EnumerateObject().ToDictionary((JsonProperty p) => int.Parse(p.Name, CultureInfo.InvariantCulture), (JsonProperty p) => p.Value.GetInt64());
		IEnumerable<NativeItemDocument> items = from i in s.GetProperty("items").EnumerateArray()
			select _items.ValidateInfo(i.GetRawText());
		return new OwnedQuestState(s.GetProperty("account").GetInt64(), s.GetProperty("character").GetInt64(), heroes, buildings, resources, items, _heroes, _items);
	}

	private static JsonElement Result(QuestRewardPlan p)
	{
		return Json(new
		{
			currentParam = p.Condition.CurrentParam,
			resources = p.ResourcesAfter,
			itemsBefore = p.ItemsBefore.Select((NativeItemDocument i) => JsonSerializer.Deserialize<JsonElement>(i.Json)),
			itemsAfter = p.ItemsAfter.Select((NativeItemDocument i) => JsonSerializer.Deserialize<JsonElement>(i.Json))
		});
	}

	public long Append(NpgsqlConnection db, NpgsqlTransaction tx, QuestDefinition q, OwnedQuestState state, QuestRewardPlan plan, string termsHash, JsonElement legacyReceipt, long now)
	{
		Admit(q);
		Own(db, tx, state.Account, state.Character, locked: true);
		Installation(db, tx);
		Terms(db, tx, termsHash, q);
		if (now < 1 || Hash(Json(plan.ResourcesBefore)) != Hash(Json(state.Resources)) || Hash(Result(_planner.Plan(q, state))) != Hash(Result(plan)))
		{
			throw new InvalidDataException("Exact resource plan for owned snapshot required");
		}
		if (Scalar(db, tx, "SELECT EXISTS(SELECT 1 FROM native_quest_claim_ledger_v512_claims WHERE character_id=$1 AND quest_schema=$2 AND quest_id=$3)", state.Character, q.Schema, q.Id) is bool num && num)
		{
			throw new InvalidOperationException("Duplicate durable resource claim");
		}
		string[] array = new string[5] { "food", "wood", "stone", "gold", "gems" };
		Dictionary<int, long> dictionary = new Dictionary<int, long>();
		using (NpgsqlCommand npgsqlCommand = Cmd(db, tx, "SELECT kind,amount FROM resources WHERE character_id=$1 ORDER BY kind", state.Character))
		{
			using NpgsqlDataReader npgsqlDataReader = npgsqlCommand.ExecuteReader();
			while (npgsqlDataReader.Read())
			{
				int num2 = Array.IndexOf(array, npgsqlDataReader.GetString(0)) + 1;
				if (num2 == 0)
				{
					throw new InvalidDataException("Unknown resource state");
				}
				dictionary.Add(num2, npgsqlDataReader.GetInt64(1));
			}
		}
		if (Hash(Json(dictionary)) != Hash(Json(plan.ResourcesAfter)))
		{
			throw new InvalidDataException("Actual SQL grant and plan differ");
		}
		foreach (NativeItemDocument item in plan.ItemsAfter)
		{
			using NpgsqlCommand npgsqlCommand2 = Cmd(db, tx, "SELECT message::text,message_sha256,item_count,schema_sha256,catalog_sha256 FROM native_item_state WHERE character_id=$1 AND item_id=$2", state.Character, item.Id);
			using NpgsqlDataReader npgsqlDataReader2 = npgsqlCommand2.ExecuteReader();
			if (!npgsqlDataReader2.Read() || _items.ValidateInfo(npgsqlDataReader2.GetString(0)) != item || npgsqlDataReader2.GetString(1) != item.Sha256 || npgsqlDataReader2.GetInt64(2) != item.Count || npgsqlDataReader2.GetString(3) != _items.SchemaSha256 || npgsqlDataReader2.GetString(4) != _items.CatalogSha256)
			{
				throw new InvalidDataException("Actual SQL item reward and common plan differ");
			}
		}
		JsonElement e = Json(new
		{
			domain = _domain,
			account = state.Account,
			character = state.Character,
			schema = q.Schema,
			id = q.Id,
			termsHash = termsHash,
			input = Capture(state),
			result = Result(plan),
			legacyReceipt = legacyReceipt,
			committedMs = now
		});
		Exec(db, tx, "INSERT INTO native_quest_claim_ledger_v512_claims VALUES($1,$2,$3,$4,$5,$6::jsonb,$7,$8)", state.Character, q.Schema, q.Id, state.Account, termsHash, e.GetRawText(), Hash(e), now);
		JsonElement e2 = Json(new
		{
			schema = q.Schema,
			id = q.Id,
			currentParam = plan.Condition.CurrentParam,
			resources = plan.ResourcesAfter,
			items = plan.ItemsAfter.Select((NativeItemDocument i) => JsonSerializer.Deserialize<JsonElement>(i.Json)),
			journalSha256 = Hash(e)
		});
		return (long)Scalar(db, tx, "INSERT INTO native_quest_claim_ledger_v512_outbox(character_id,quest_schema,quest_id,payload,payload_sha256,created_ms) VALUES($1,$2,$3,$4::jsonb,$5,$6) RETURNING id", state.Character, q.Schema, q.Id, e2.GetRawText(), Hash(e2), now);
	}

	public bool VerifyOrLegacy(NpgsqlConnection db, NpgsqlTransaction tx, long account, long character, QuestDefinition q, JsonElement actualLegacyReceipt, OwnedQuestState? expectedState = null)
	{
		Admit(q);
		Own(db, tx, account, character, locked: false);
		JsonElement jsonElement = Installation(db, tx);
		object[] array = null;
		using (NpgsqlCommand npgsqlCommand = Cmd(db, tx, "SELECT c.account_id,c.terms_sha256,c.journal::text,c.journal_sha256,c.committed_ms,o.payload::text,o.payload_sha256,o.created_ms FROM native_quest_claim_ledger_v512_claims c LEFT JOIN native_quest_claim_ledger_v512_outbox o USING(character_id,quest_schema,quest_id) WHERE c.character_id=$1 AND c.quest_schema=$2 AND c.quest_id=$3", character, q.Schema, q.Id))
		{
			using NpgsqlDataReader npgsqlDataReader = npgsqlCommand.ExecuteReader();
			if (npgsqlDataReader.Read())
			{
				array = new object[8];
				npgsqlDataReader.GetValues(array);
			}
		}
		string propertyName = LegacyKey(character, q.Schema, q.Id);
		if (array == null)
		{
			if (!jsonElement.TryGetProperty(propertyName, out var value) || Hash(value) != Hash(actualLegacyReceipt))
			{
				throw new InvalidDataException("Claim missing from new ledger and verified legacy admission");
			}
			return false;
		}
		if (jsonElement.TryGetProperty(propertyName, out var _))
		{
			throw new InvalidDataException("Legacy admission received a second ledger claim");
		}
		if (array[5] is DBNull)
		{
			throw new InvalidDataException("Durable claim delivery missing");
		}
		using JsonDocument jsonDocument = JsonDocument.Parse((string)array[2]);
		using JsonDocument jsonDocument2 = JsonDocument.Parse((string)array[5]);
		JsonElement rootElement = jsonDocument.RootElement;
		JsonElement rootElement2 = jsonDocument2.RootElement;
		if (rootElement.GetProperty("domain").GetString() != _domain || (long)array[0] != account || Hash(rootElement) != (string)array[3] || rootElement.GetProperty("account").GetInt64() != account || rootElement.GetProperty("character").GetInt64() != character || rootElement.GetProperty("schema").GetInt32() != q.Schema || rootElement.GetProperty("id").GetInt32() != q.Id || rootElement.GetProperty("termsHash").GetString() != (string)array[1] || rootElement.GetProperty("committedMs").GetInt64() != (long)array[4] || (long)array[4] != (long)array[7] || Hash(rootElement.GetProperty("legacyReceipt")) != Hash(actualLegacyReceipt))
		{
			throw new InvalidDataException("Whole owned journal and legacy transaction receipt differ");
		}
		Terms(db, tx, (string)array[1], q);
		OwnedQuestState ownedQuestState = Restore(rootElement.GetProperty("input"));
		if (ownedQuestState.Account != account || ownedQuestState.Character != character)
		{
			throw new InvalidDataException("Foreign journal input");
		}
		if (expectedState != null && Hash(Capture(expectedState)) != Hash(rootElement.GetProperty("input")))
		{
			throw new InvalidDataException("Common snapshot differs from verified immutable predecessor");
		}
		QuestRewardPlan questRewardPlan = _planner.Plan(q, ownedQuestState);
		if (Hash(Result(questRewardPlan)) != Hash(rootElement.GetProperty("result")))
		{
			throw new InvalidDataException("Stored condition and resource grant differ from original plan");
		}
		JsonElement e = Json(new
		{
			schema = q.Schema,
			id = q.Id,
			currentParam = questRewardPlan.Condition.CurrentParam,
			resources = questRewardPlan.ResourcesAfter,
			items = questRewardPlan.ItemsAfter.Select((NativeItemDocument i) => JsonSerializer.Deserialize<JsonElement>(i.Json)),
			journalSha256 = Hash(rootElement)
		});
		if (Hash(rootElement2) != (string)array[6] || Hash(rootElement2) != Hash(e))
		{
			throw new InvalidDataException("Claim and coupled durable notification differ");
		}
		return true;
	}

	public void VerifyAbsence(NpgsqlConnection db, NpgsqlTransaction tx, long account, long character, QuestDefinition q)
	{
		Admit(q);
		Own(db, tx, account, character, locked: false);
		if (Installation(db, tx).TryGetProperty(LegacyKey(character, q.Schema, q.Id), out var _) || (Scalar(db, tx, "SELECT EXISTS(SELECT 1 FROM native_quest_claim_ledger_v512_claims WHERE character_id=$1 AND quest_schema=$2 AND quest_id=$3)", character, q.Schema, q.Id) is bool num && num))
		{
			throw new InvalidDataException("Previously committed native claim removed");
		}
	}
}
