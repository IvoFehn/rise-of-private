// Reconstructed from the retained own Hall4 server DLL; fresh native acceptance required.
#nullable enable annotations
#nullable disable warnings
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using Npgsql;
using Rok.ConstructionV231;
using Rok.Inventory;
using Rok.Persistence;
using Rok.Quests;

namespace Rok.QuestLedger;

public sealed class ResourceClaimLedger
{
	private const string Contract = "resource-claim-ledger-v494;owned-actor-lock;snapshot-plan;atomic-claim-outbox;legacy-snapshot-no-grants;resource-only;local-admission-not-original-entitlement";

	private readonly QuestCatalogue _catalogue;

	private readonly QuestRewardPlanner _planner;

	private readonly NativeHeroDocumentCodec _heroes;

	private readonly NativeItemDocumentCodec _items;

	private readonly HashSet<(int Schema, int Id)> _admitted;

	public ResourceClaimLedger(QuestCatalogue catalogue, QuestConditionRegistry conditions, NativeHeroDocumentCodec heroes, NativeItemDocumentCodec items, IEnumerable<(int Schema, int Id)> admitted)
	{
		_catalogue = catalogue;
		_planner = new QuestRewardPlanner(items, conditions);
		_heroes = heroes;
		_items = items;
		_admitted = admitted.ToHashSet();
		if (_admitted.Count == 0 || _admitted.Any(((int Schema, int Id) k) => _catalogue.Get(k.Schema, k.Id).Rewards.Any((QuestReward r) => r.Type != 1)))
		{
			throw new NotSupportedException("Resource ledger requires explicit original resource-only admissions");
		}
	}

	private static NpgsqlCommand Cmd(NpgsqlConnection db, NpgsqlTransaction tx, string sql, params object[] args)
	{
		if (tx.Connection != db)
		{
			throw new InvalidOperationException("Same live owning transaction required");
		}
		NpgsqlCommand c = new NpgsqlCommand(sql, db, tx);
		foreach (object a in args)
		{
			c.Parameters.AddWithValue(a);
		}
		return c;
	}

	private static object? Scalar(NpgsqlConnection db, NpgsqlTransaction tx, string sql, params object[] args)
	{
		using NpgsqlCommand c = Cmd(db, tx, sql, args);
		return c.ExecuteScalar();
	}

	private static int Exec(NpgsqlConnection db, NpgsqlTransaction tx, string sql, params object[] args)
	{
		using NpgsqlCommand c = Cmd(db, tx, sql, args);
		return c.ExecuteNonQuery();
	}

	private static string Hash(JsonElement e)
	{
		return ConstructionRules.TermsHash(e);
	}

	private static JsonElement Json(object o)
	{
		return JsonSerializer.SerializeToElement(o);
	}

	public static string LegacyKey(long character, int schema, int id)
	{
		return character.ToString(CultureInfo.InvariantCulture) + ":" + schema.ToString(CultureInfo.InvariantCulture) + ":" + id.ToString(CultureInfo.InvariantCulture);
	}

	private static void Own(NpgsqlConnection db, NpgsqlTransaction tx, long account, long character)
	{
		if (account < 1 || character < 1 || !(Scalar(db, tx, "SELECT id FROM characters WHERE id=$1 AND account_id=$2 FOR UPDATE", character, account) is long))
		{
			throw new UnauthorizedAccessException("Foreign claim ledger actor");
		}
	}

	public void Initialize(NpgsqlConnection db, NpgsqlTransaction tx, IReadOnlyDictionary<string, JsonElement> verifiedLegacy)
	{
		Scalar(db, tx, "SELECT pg_advisory_xact_lock(726510494)");
		if (!(Scalar(db, tx, "SELECT to_regclass('public.native_quest_ledger_v494_installation') IS NOT NULL") is bool num) || !num)
		{
			if (Scalar(db, tx, "SELECT EXISTS(SELECT 1 FROM pg_tables WHERE schemaname='public' AND tablename LIKE 'native_quest_ledger_v494_%')") is bool num2 && num2)
			{
				throw new InvalidDataException("Partial ledger installation refused");
			}
			Exec(db, tx, "CREATE TABLE native_quest_ledger_v494_installation(\n id integer PRIMARY KEY CHECK(id=1),contract text NOT NULL,legacy_snapshot jsonb NOT NULL,checksum text NOT NULL CHECK(length(checksum)=64));\nCREATE TABLE native_quest_ledger_v494_terms(\n checksum text PRIMARY KEY CHECK(length(checksum)=64),revision text NOT NULL,quest_schema integer NOT NULL,quest_id integer NOT NULL,terms jsonb NOT NULL);\nCREATE TABLE native_quest_ledger_v494_claims(\n character_id bigint NOT NULL REFERENCES characters(id),quest_schema integer NOT NULL CHECK(quest_schema>=0),quest_id integer NOT NULL CHECK(quest_id>0),\n account_id bigint NOT NULL REFERENCES accounts(id),terms_sha256 text NOT NULL REFERENCES native_quest_ledger_v494_terms(checksum),\n journal jsonb NOT NULL,journal_sha256 text NOT NULL CHECK(length(journal_sha256)=64),committed_ms bigint NOT NULL CHECK(committed_ms>0),\n PRIMARY KEY(character_id,quest_schema,quest_id));\nCREATE TABLE native_quest_ledger_v494_outbox(\n id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,character_id bigint NOT NULL,quest_schema integer NOT NULL,quest_id integer NOT NULL,\n payload jsonb NOT NULL,payload_sha256 text NOT NULL CHECK(length(payload_sha256)=64),created_ms bigint NOT NULL,\n UNIQUE(character_id,quest_schema,quest_id),FOREIGN KEY(character_id,quest_schema,quest_id) REFERENCES native_quest_ledger_v494_claims(character_id,quest_schema,quest_id));");
			JsonElement snapshot = Json(verifiedLegacy);
			Exec(db, tx, "INSERT INTO native_quest_ledger_v494_installation VALUES(1,$1,$2::jsonb,$3)", "resource-claim-ledger-v494;owned-actor-lock;snapshot-plan;atomic-claim-outbox;legacy-snapshot-no-grants;resource-only;local-admission-not-original-entitlement", snapshot.GetRawText(), Hash(Json(new
			{
				contract = "resource-claim-ledger-v494;owned-actor-lock;snapshot-plan;atomic-claim-outbox;legacy-snapshot-no-grants;resource-only;local-admission-not-original-entitlement",
				legacy = snapshot
			})));
		}
		foreach (JsonProperty old in Installation(db, tx).EnumerateObject())
		{
			if (!verifiedLegacy.TryGetValue(old.Name, out var receipt) || Hash(receipt) != Hash(old.Value))
			{
				throw new InvalidDataException("Verified legacy predecessor removed or changed");
			}
		}
	}

	private static JsonElement Installation(NpgsqlConnection db, NpgsqlTransaction tx)
	{
		using NpgsqlCommand c = Cmd(db, tx, "SELECT contract,legacy_snapshot::text,checksum FROM native_quest_ledger_v494_installation ORDER BY id");
		using NpgsqlDataReader r = c.ExecuteReader();
		if (!r.Read())
		{
			throw new InvalidDataException("Ledger installation absent");
		}
		string contract = r.GetString(0);
		using JsonDocument d = JsonDocument.Parse(r.GetString(1));
		JsonElement result = d.RootElement.Clone();
		if (contract != "resource-claim-ledger-v494;owned-actor-lock;snapshot-plan;atomic-claim-outbox;legacy-snapshot-no-grants;resource-only;local-admission-not-original-entitlement" || result.ValueKind != JsonValueKind.Object || Hash(Json(new
		{
			contract = contract,
			legacy = result
		})) != r.GetString(2) || r.Read())
		{
			throw new InvalidDataException("Immutable ledger installation differs");
		}
		return result;
	}

	public string BindTerms(NpgsqlConnection db, NpgsqlTransaction tx, QuestDefinition q, string revision, JsonElement originalLocalTerms)
	{
		Admit(q);
		if (string.IsNullOrWhiteSpace(revision))
		{
			throw new InvalidDataException("Captured revision required");
		}
		JsonElement terms = Json(new
		{
			contract = "resource-claim-ledger-v494;owned-actor-lock;snapshot-plan;atomic-claim-outbox;legacy-snapshot-no-grants;resource-only;local-admission-not-original-entitlement",
			catalogueSha256 = _catalogue.Sha256,
			schema = q.Schema,
			id = q.Id,
			revision = revision,
			originalQuest = q.OriginalRow,
			originalRewards = q.Rewards.Select((QuestReward r) => r.OriginalRow),
			localTerms = originalLocalTerms
		});
		string hash = Hash(terms);
		Exec(db, tx, "INSERT INTO native_quest_ledger_v494_terms VALUES($1,$2,$3,$4,$5::jsonb) ON CONFLICT(checksum) DO NOTHING", hash, revision, q.Schema, q.Id, terms.GetRawText());
		JsonElement actual = Terms(db, tx, hash, q);
		if (Hash(actual) != hash)
		{
			throw new InvalidDataException("Captured ledger terms changed");
		}
		return hash;
	}

	private void Admit(QuestDefinition q)
	{
		if (!_admitted.Contains((q.Schema, q.Id)) || Hash(q.OriginalRow) != Hash(_catalogue.Get(q.Schema, q.Id).OriginalRow) || q.Rewards.Any((QuestReward r) => r.Type != 1))
		{
			throw new NotSupportedException("Unadmitted original resource claim");
		}
	}

	private JsonElement Terms(NpgsqlConnection db, NpgsqlTransaction tx, string hash, QuestDefinition q)
	{
		using NpgsqlCommand c = Cmd(db, tx, "SELECT revision,quest_schema,quest_id,terms::text FROM native_quest_ledger_v494_terms WHERE checksum=$1", hash);
		using NpgsqlDataReader r = c.ExecuteReader();
		if (!r.Read())
		{
			throw new InvalidDataException("Claim terms absent");
		}
		using JsonDocument d = JsonDocument.Parse(r.GetString(3));
		JsonElement t = d.RootElement;
		if (Hash(t) != hash || t.GetProperty("contract").GetString() != "resource-claim-ledger-v494;owned-actor-lock;snapshot-plan;atomic-claim-outbox;legacy-snapshot-no-grants;resource-only;local-admission-not-original-entitlement" || t.GetProperty("catalogueSha256").GetString() != _catalogue.Sha256 || r.GetInt32(1) != q.Schema || r.GetInt32(2) != q.Id || t.GetProperty("schema").GetInt32() != q.Schema || t.GetProperty("id").GetInt32() != q.Id || r.GetString(0) != t.GetProperty("revision").GetString() || Hash(t.GetProperty("originalQuest")) != Hash(q.OriginalRow) || Hash(t.GetProperty("originalRewards")) != Hash(Json(q.Rewards.Select((QuestReward x) => x.OriginalRow))))
		{
			throw new InvalidDataException("Whole original immutable ledger terms differ");
		}
		return t.Clone();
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
			resources = p.ResourcesAfter
		});
	}

	public long Append(NpgsqlConnection db, NpgsqlTransaction tx, QuestDefinition q, OwnedQuestState state, QuestRewardPlan plan, string termsHash, JsonElement legacyReceipt, long now)
	{
		Admit(q);
		Own(db, tx, state.Account, state.Character);
		Installation(db, tx);
		Terms(db, tx, termsHash, q);
		if (now < 1 || plan.ItemsBefore.Count != 0 || plan.ItemsAfter.Count != 0 || Hash(Json(plan.ResourcesBefore)) != Hash(Json(state.Resources)) || Hash(Result(_planner.Plan(q, state))) != Hash(Result(plan)))
		{
			throw new InvalidDataException("Exact resource plan for owned snapshot required");
		}
		if (Scalar(db, tx, "SELECT EXISTS(SELECT 1 FROM native_quest_ledger_v494_claims WHERE character_id=$1 AND quest_schema=$2 AND quest_id=$3)", state.Character, q.Schema, q.Id) is bool num && num)
		{
			throw new InvalidOperationException("Duplicate durable resource claim");
		}
		string[] names = new string[5] { "food", "wood", "stone", "gold", "gems" };
		Dictionary<int, long> actual = new Dictionary<int, long>();
		using (NpgsqlCommand c = Cmd(db, tx, "SELECT kind,amount FROM resources WHERE character_id=$1 ORDER BY kind", state.Character))
		{
			using NpgsqlDataReader r = c.ExecuteReader();
			while (r.Read())
			{
				int i = Array.IndexOf(names, r.GetString(0)) + 1;
				if (i == 0)
				{
					throw new InvalidDataException("Unknown resource state");
				}
				actual.Add(i, r.GetInt64(1));
			}
		}
		if (Hash(Json(actual)) != Hash(Json(plan.ResourcesAfter)))
		{
			throw new InvalidDataException("Actual SQL grant and plan differ");
		}
		JsonElement journal = Json(new
		{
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
		Exec(db, tx, "INSERT INTO native_quest_ledger_v494_claims VALUES($1,$2,$3,$4,$5,$6::jsonb,$7,$8)", state.Character, q.Schema, q.Id, state.Account, termsHash, journal.GetRawText(), Hash(journal), now);
		JsonElement payload = Json(new
		{
			schema = q.Schema,
			id = q.Id,
			currentParam = plan.Condition.CurrentParam,
			resources = plan.ResourcesAfter,
			journalSha256 = Hash(journal)
		});
		return (long)Scalar(db, tx, "INSERT INTO native_quest_ledger_v494_outbox(character_id,quest_schema,quest_id,payload,payload_sha256,created_ms) VALUES($1,$2,$3,$4::jsonb,$5,$6) RETURNING id", state.Character, q.Schema, q.Id, payload.GetRawText(), Hash(payload), now);
	}

	public bool VerifyOrLegacy(NpgsqlConnection db, NpgsqlTransaction tx, long account, long character, QuestDefinition q, JsonElement actualLegacyReceipt)
	{
		Admit(q);
		Own(db, tx, account, character);
		JsonElement installation = Installation(db, tx);
		object[] row = null;
		using (NpgsqlCommand c = Cmd(db, tx, "SELECT c.account_id,c.terms_sha256,c.journal::text,c.journal_sha256,c.committed_ms,o.payload::text,o.payload_sha256,o.created_ms FROM native_quest_ledger_v494_claims c LEFT JOIN native_quest_ledger_v494_outbox o USING(character_id,quest_schema,quest_id) WHERE c.character_id=$1 AND c.quest_schema=$2 AND c.quest_id=$3", character, q.Schema, q.Id))
		{
			using NpgsqlDataReader r = c.ExecuteReader();
			if (r.Read())
			{
				row = new object[8];
				r.GetValues(row);
			}
		}
		string key = LegacyKey(character, q.Schema, q.Id);
		if (row == null)
		{
			if (!installation.TryGetProperty(key, out var old) || Hash(old) != Hash(actualLegacyReceipt))
			{
				throw new InvalidDataException("Claim missing from new ledger and verified legacy admission");
			}
			return false;
		}
		if (installation.TryGetProperty(key, out var _))
		{
			throw new InvalidDataException("Legacy admission received a second ledger claim");
		}
		if (row[5] is DBNull)
		{
			throw new InvalidDataException("Durable claim delivery missing");
		}
		using JsonDocument jd = JsonDocument.Parse((string)row[2]);
		using JsonDocument pd = JsonDocument.Parse((string)row[5]);
		JsonElement j = jd.RootElement;
		JsonElement p = pd.RootElement;
		if ((long)row[0] != account || Hash(j) != (string)row[3] || j.GetProperty("account").GetInt64() != account || j.GetProperty("character").GetInt64() != character || j.GetProperty("schema").GetInt32() != q.Schema || j.GetProperty("id").GetInt32() != q.Id || j.GetProperty("termsHash").GetString() != (string)row[1] || j.GetProperty("committedMs").GetInt64() != (long)row[4] || (long)row[4] != (long)row[7] || Hash(j.GetProperty("legacyReceipt")) != Hash(actualLegacyReceipt))
		{
			throw new InvalidDataException("Whole owned journal and legacy transaction receipt differ");
		}
		Terms(db, tx, (string)row[1], q);
		OwnedQuestState restored = Restore(j.GetProperty("input"));
		if (restored.Account != account || restored.Character != character)
		{
			throw new InvalidDataException("Foreign journal input");
		}
		QuestRewardPlan plan = _planner.Plan(q, restored);
		if (plan.ItemsAfter.Count != 0 || Hash(Result(plan)) != Hash(j.GetProperty("result")))
		{
			throw new InvalidDataException("Stored condition and resource grant differ from original plan");
		}
		JsonElement expected = Json(new
		{
			schema = q.Schema,
			id = q.Id,
			currentParam = plan.Condition.CurrentParam,
			resources = plan.ResourcesAfter,
			journalSha256 = Hash(j)
		});
		if (Hash(p) != (string)row[6] || Hash(p) != Hash(expected))
		{
			throw new InvalidDataException("Claim and coupled durable notification differ");
		}
		return true;
	}

	public void VerifyAbsence(NpgsqlConnection db, NpgsqlTransaction tx, long account, long character, QuestDefinition q)
	{
		Admit(q);
		Own(db, tx, account, character);
		if (Installation(db, tx).TryGetProperty(LegacyKey(character, q.Schema, q.Id), out var _) || (Scalar(db, tx, "SELECT EXISTS(SELECT 1 FROM native_quest_ledger_v494_claims WHERE character_id=$1 AND quest_schema=$2 AND quest_id=$3)", character, q.Schema, q.Id) is bool num && num))
		{
			throw new InvalidDataException("Previously committed native claim removed");
		}
	}
}
