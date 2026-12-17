// Reconstructed from the retained own Hall4 progression DLL; fresh native acceptance required.
#nullable enable annotations
#nullable disable warnings
using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using Npgsql;
using Rok.Inventory;
using Rok.Persistence;
using Rok.QuestLedger;
using Rok.Quests;
using Rok.ProtocolInputs;

namespace Rok.Progression;

public sealed class NativeQuestRewardStore : IDisposable
{
	private static readonly Dictionary<int, string> PriorSchemas = new Dictionary<int, string>
	{
		{ 1, "bfb0ba001d5f8ad33e7ac4ef02d01ea1eef5e309d3af6985d256c3f3cafb1611" },
		{ 2, "1e53a7cc63a6df40bcd6b581fb7ff1b3db89182fe615ae3219aedfed00ed49a9" },
		{ 3, "471e700a384f101fc09e8ff6f1d44cac7a958768dd58c7102815e0aaaa60e5b9" },
		{ 4, "4c0f11cc768934fedb789a15e0512aea3919ef10d704b7d9785920f3b2da95f7" },
		{ 5, "ccbf2beec74b1eddfc83fb729dec45d248a66321cdab919b3dfa87ade49d50ad" },
		{ 6, "1b8d61747f1b4066b108fe2c39fc7dc3490969a493dfa186c4a4f9138c836847" },
		{ 7, "ce437b24965aec615e3b1b6f1e6143644daeff0ddfda9cba164aa658d28be5ed" },
		{ 8, "be26dc28fd051a79de9960e020583b68a64aba11b56ff7704ea458507d06ef44" },
		{ 9, "535fef64a33416bc52cdba86fe46a39a6828f3ce80ccf101608041667490f232" },
		{ 10, "3be323b7a2b0dd14a418c4c8172d794fad104dde9683d837e9d788521e83cd7b" },
		{ 11, "886855aad667472fc5c0723473622f51c5072e9c3f50a045d3a37be1f505b0d6" },
		{ 12, "500dc1276eec555851611656f59137fe751b1ea63f1588c4522133ead606e374" },
		{ 13, "c07f17995aa993886ce1ffbc476169c171acf37cacab204960c6a88fb2d827f0" },
		{ 14, "f3511e35033603966cad18e64b36f8edbd1849ac0948312d1e8dc1c155b2007f" },
		{ 15, "49d5239db02c89c0f1df84ca9e53828a0e90965ddf87687ec469894ec45f748f" },
		{ 16, "cd97577547534558d798a476ef5efae7952a0c1b569177883b11c3d88c3d2a0b" }
	};

	public const string Source = "native-normal-quest-items-v393";

	private readonly NpgsqlDataSource _data;

	private readonly NativeHeroXpTransactionStore _legacy;

	private readonly NativeHeroDocumentCodec _heroes;

	private readonly NativeItemDocumentCodec _items;

	private readonly NativeQuestRewardRules _rules;

	private readonly VerifiedNativeTrainingCountHistoryAdmission? _trainingCountHistory;

	private readonly QuestDefinition _coreQuest;

	private readonly QuestConditionRegistry _coreConditions;

	private readonly QuestRewardPlanner _corePlanner;

	private readonly QuestClaimLedger _ledger;

	private bool _ledgerInstalled;

	private bool _ledgerInitializing;

	private string? _ledgerTerms;

	private static readonly string Sql = ReadMigration();

	[ThreadStatic]
	private static HashSet<(NpgsqlTransaction Tx, long Character, string Key)>? _active;

	public static string MigrationChecksum => NativeItemDocumentCodec.Hash(Sql);

	private static string ReadMigration()
	{
		using Stream stream = typeof(NativeQuestRewardStore).Assembly.GetManifestResourceStream("Rok.Progression.Migrations.017_native_quest_item_rewards.sql");
		using StreamReader streamReader = new StreamReader(stream);
		return streamReader.ReadToEnd();
	}

	public NativeQuestRewardStore(string connection, NativeHeroXpTransactionStore legacy, NativeHeroDocumentCodec heroes, NativeItemDocumentCodec items, NativeQuestRewardRules rules, QuestCatalogue catalogue)
		:this(connection,legacy,heroes,items,rules,catalogue,null) { }

	public NativeQuestRewardStore(string connection, NativeHeroXpTransactionStore legacy, NativeHeroDocumentCodec heroes, NativeItemDocumentCodec items, NativeQuestRewardRules rules, QuestCatalogue catalogue, VerifiedNativeTrainingCountHistoryAdmission? trainingCountHistory)
	{
		_trainingCountHistory=trainingCountHistory;
		NpgsqlConnectionStringBuilder npgsqlConnectionStringBuilder = new NpgsqlConnectionStringBuilder(connection);
		if (npgsqlConnectionStringBuilder.Host != "127.0.0.1" || npgsqlConnectionStringBuilder.Port != 15432 || string.IsNullOrEmpty(npgsqlConnectionStringBuilder.Password) || !Regex.IsMatch(npgsqlConnectionStringBuilder.Database ?? "", "^rok_dgwt_[a-f0-9]{32}$"))
		{
			throw new ArgumentException("Owned authenticated local reward database required");
		}
		_data = NpgsqlDataSource.Create(npgsqlConnectionStringBuilder.ToString());
		_legacy = legacy;
		_heroes = heroes;
		_items = items;
		_rules = rules;
		_coreQuest = catalogue.Get(0, 6852);
		_coreConditions = new QuestConditionRegistry(new IQuestCondition[2]
		{
			new BuildingLevelQuestCondition(),
			new HeroLevelQuestCondition()
		});
		_corePlanner = new QuestRewardPlanner(items, _coreConditions);
		_ledger = new QuestClaimLedger(catalogue, _coreConditions, heroes, items, new(int, int)[1] { (0, 6852) }, "items");
		using JsonDocument jsonDocument = JsonDocument.Parse(rules.Terms);
		if (Canon(jsonDocument.RootElement.GetProperty("originalQuest").GetRawText()) != Canon(_coreQuest.OriginalRow.GetRawText()) || Canon(jsonDocument.RootElement.GetProperty("originalRewards").GetRawText()) != Canon(JsonSerializer.Serialize(_coreQuest.Rewards.Select((QuestReward r) => r.OriginalRow))) || Canon(jsonDocument.RootElement.GetProperty("originalItem").GetRawText()) != Canon(_coreQuest.Rewards.Single((QuestReward r) => r.Type == 2).OriginalItem.Value.GetRawText()))
		{
			throw new InvalidDataException("Shared catalogue and immutable legacy rule terms differ");
		}
	}

	public bool IsBoundTo(NativeHeroXpTransactionStore legacy)
	{
		return legacy == _legacy;
	}

	public void Dispose()
	{
		_data.Dispose();
	}

	private static NpgsqlCommand Cmd(NpgsqlConnection d, NpgsqlTransaction t, string sql, params object[] values)
	{
		NpgsqlCommand npgsqlCommand = new NpgsqlCommand(sql, d, t);
		foreach (object value in values)
		{
			npgsqlCommand.Parameters.AddWithValue(value);
		}
		return npgsqlCommand;
	}

	private static object? Scalar(NpgsqlConnection d, NpgsqlTransaction t, string sql, params object[] v)
	{
		using NpgsqlCommand npgsqlCommand = Cmd(d, t, sql, v);
		return npgsqlCommand.ExecuteScalar();
	}

	private static int Exec(NpgsqlConnection d, NpgsqlTransaction t, string sql, params object[] v)
	{
		using NpgsqlCommand npgsqlCommand = Cmd(d, t, sql, v);
		return npgsqlCommand.ExecuteNonQuery();
	}

	private static List<object[]> Rows(NpgsqlConnection d, NpgsqlTransaction t, string sql, params object[] v)
	{
		using NpgsqlCommand npgsqlCommand = Cmd(d, t, sql, v);
		using NpgsqlDataReader npgsqlDataReader = npgsqlCommand.ExecuteReader();
		List<object[]> list = new List<object[]>();
		while (npgsqlDataReader.Read())
		{
			object[] array = new object[npgsqlDataReader.FieldCount];
			npgsqlDataReader.GetValues(array);
			list.Add(array);
		}
		return list;
	}

	private static object[] One(List<object[]> r)
	{
		if (r.Count != 1)
		{
			throw new InvalidDataException("One complete immutable row required");
		}
		return r[0];
	}

	private static long L(object[] r, int i)
	{
		return Convert.ToInt64(r[i], CultureInfo.InvariantCulture);
	}

	private static string S(object[] r, int i)
	{
		return (string)r[i];
	}

	private static string Canon(string s)
	{
		return NativeHeroXpRules.Canonical(s);
	}

	private static string Hash(string s)
	{
		return NativeItemDocumentCodec.Hash(Canon(s));
	}

	private static string Key(long character)
	{
		return "normal-quest-6852:" + character.ToString(CultureInfo.InvariantCulture);
	}

	private void Schemas(NpgsqlConnection db, NpgsqlTransaction tx, bool installed)
	{
		List<object[]> list = Rows(db, tx, "SELECT revision,checksum FROM schema_revisions ORDER BY revision");
        list=list.Where(r=>!_legacy.AdmitsRetainedItemMigration(L(r,0),S(r,1)) &&
            !Rok.ProtocolInputs.VerifiedNativeAdditiveMigrations.IsTechnique(L(r,0),S(r,1)) &&
            !(_trainingCountHistory?.IsTrainingCount(L(r,0),S(r,1)) ?? false)).ToList();
		if (list.Count != 16 + (installed ? 1 : 0) || list.Any((object[] r) => (L(r, 0) != 17) ? (!PriorSchemas.TryGetValue((int)L(r, 0), out string value) || value != S(r, 1)) : (!installed || S(r, 1) != MigrationChecksum)))
		{
			throw new InvalidDataException("Exact complete prior16 and explicit reward17 schemas required");
		}
	}

	public void Initialize()
	{
		_ledgerInitializing = true;
		try
		{
			using NpgsqlConnection npgsqlConnection = _data.OpenConnection();
			using NpgsqlTransaction npgsqlTransaction = npgsqlConnection.BeginTransaction();
			Scalar(npgsqlConnection, npgsqlTransaction, "SELECT pg_advisory_xact_lock(726510017)");
			bool flag = Scalar(npgsqlConnection, npgsqlTransaction, "SELECT checksum FROM schema_revisions WHERE revision=17") is string;
			Schemas(npgsqlConnection, npgsqlTransaction, flag);
			if (!flag)
			{
				Exec(npgsqlConnection, npgsqlTransaction, Sql);
				Exec(npgsqlConnection, npgsqlTransaction, "INSERT INTO schema_revisions VALUES(17,$1,now())", MigrationChecksum);
			}
			Exec(npgsqlConnection, npgsqlTransaction, "INSERT INTO native_quest_items_v393_rules VALUES($1,$2::jsonb,$3) ON CONFLICT(revision) DO NOTHING", _rules.Revision, _rules.Terms, _rules.Hash);
			object[] r = One(Rows(npgsqlConnection, npgsqlTransaction, "SELECT terms::text,checksum FROM native_quest_items_v393_rules WHERE revision=$1", _rules.Revision));
			if (Canon(S(r, 0)) != _rules.Terms || S(r, 1) != _rules.Hash)
			{
				throw new InvalidDataException("Immutable reward revision redefined");
			}
			List<object[]> list = Rows(npgsqlConnection, npgsqlTransaction, "SELECT id,account_id FROM characters ORDER BY id FOR UPDATE");
			Dictionary<string, JsonElement> dictionary = new Dictionary<string, JsonElement>();
			foreach (object[] item in list)
			{
				if (Scalar(npgsqlConnection, npgsqlTransaction, "SELECT EXISTS(SELECT 1 FROM native_quest_items_v393_claims WHERE character_id=$1)", L(item, 0)) is bool num && num)
				{
					Verify(npgsqlConnection, npgsqlTransaction, L(item, 0), Key(L(item, 0)));
					dictionary.Add(QuestClaimLedger.LegacyKey(L(item, 0), 0, 6852), LedgerReceipt(npgsqlConnection, npgsqlTransaction, L(item, 0)));
				}
			}
			_ledger.Initialize(npgsqlConnection, npgsqlTransaction, dictionary);
			_ledgerInstalled = true;
			using JsonDocument jsonDocument = JsonDocument.Parse(_rules.Terms);
			_ledgerTerms = _ledger.BindTerms(npgsqlConnection, npgsqlTransaction, _coreQuest, _rules.Revision, jsonDocument.RootElement);
			foreach (object[] item2 in list)
			{
				if (Scalar(npgsqlConnection, npgsqlTransaction, "SELECT EXISTS(SELECT 1 FROM native_quest_items_v393_claims WHERE character_id=$1)", L(item2, 0)) is bool num2 && num2)
				{
					Verify(npgsqlConnection, npgsqlTransaction, L(item2, 0), Key(L(item2, 0)));
				}
				else
				{
					_ledger.VerifyAbsence(npgsqlConnection, npgsqlTransaction, L(item2, 1), L(item2, 0), _coreQuest);
				}
			}
			npgsqlTransaction.Commit();
		}
		finally
		{
			_ledgerInitializing = false;
		}
	}

	private long Owner(NpgsqlConnection db, NpgsqlTransaction tx, long character, long? account, bool locked)
	{
		object[] r = One(Rows(db, tx, "SELECT account_id FROM characters WHERE id=$1" + (locked ? " FOR UPDATE" : ""), character));
		long num = L(r, 0);
		if (character < 1 || num < 1 || (account.HasValue && num != account.Value))
		{
			throw new UnauthorizedAccessException("Foreign quest reward actor");
		}
		return num;
	}

	private static Dictionary<int, long> Balances(NpgsqlConnection db, NpgsqlTransaction tx, long character)
	{
		string[] names = new string[5] { "food", "wood", "stone", "gold", "gems" };
		List<object[]> list = Rows(db, tx, "SELECT kind,amount FROM resources WHERE character_id=$1", character);
		if (list.Count != 5 || list.Any((object[] r) => !names.Contains(S(r, 0)) || L(r, 1) < 0))
		{
			throw new InvalidDataException("Complete nonnegative resource inventory required");
		}
		return list.ToDictionary((object[] r) => Array.IndexOf(names, S(r, 0)) + 1, (object[] r) => L(r, 1));
	}

	private (NativeHeroDocument Hero, string Key, long Revision) Hero(NpgsqlConnection db, NpgsqlTransaction tx, long account, long character)
	{
		List<object[]> r = Rows(db, tx, "SELECT hero_id,revision,realm_schema,message::text,message_sha256,source,updated_ms,schema_sha256,catalog_sha256 FROM native_hero_state WHERE character_id=$1 ORDER BY (message->>'Level')::integer DESC,hero_id LIMIT 1", character);
		object[] r2 = One(r);
		NativeHeroDocument nativeHeroDocument = _heroes.Validate(S(r2, 3), L(r2, 2));
		string text = (string)Scalar(db, tx, "SELECT operation_key FROM native_hero_operations WHERE character_id=$1 AND hero_id=$2 AND revision=$3", character, nativeHeroDocument.HeroId, L(r2, 1));
		NativeHeroDeliveryEvent nativeHeroDeliveryEvent = _legacy.VerifyHistoricalHero(db, tx, account, character, text);
		if (nativeHeroDocument.RealmSchema != 0L || nativeHeroDocument.HeroId != L(r2, 0) || nativeHeroDocument.Sha256 != S(r2, 4) || nativeHeroDocument.SchemaSha256 != S(r2, 7) || nativeHeroDocument.CatalogSha256 != S(r2, 8) || nativeHeroDeliveryEvent.Hero != nativeHeroDocument || nativeHeroDeliveryEvent.Revision != L(r2, 1) || nativeHeroDeliveryEvent.Source != S(r2, 5) || nativeHeroDeliveryEvent.CreatedMs != L(r2, 6))
		{
			throw new InvalidDataException("Owned canonical commander and history differ");
		}
		return (Hero: nativeHeroDocument, Key: text, Revision: nativeHeroDeliveryEvent.Revision);
	}

	private OwnedQuestState CoreState(long account, long character, NativeHeroDocument hero, string key, long revision, Dictionary<int, long> resources, NativeItemDocument? item)
	{
		return new OwnedQuestState(account, character, new OwnedQuestHero[1]
		{
			new OwnedQuestHero(character, revision, key, hero)
		}, Array.Empty<OwnedQuestBuilding>(), resources, ((object)item == null) ? ((IEnumerable<NativeItemDocument>)Array.Empty<NativeItemDocument>()) : ((IEnumerable<NativeItemDocument>)new NativeItemDocument[1] { item }), _heroes, _items);
	}

	public NativeQuestRewardResult Read(long account, long character)
	{
		if (!_ledgerInstalled || _ledgerTerms == null)
		{
			throw new InvalidOperationException("Initialize shared claim ledger before reads");
		}
		using NpgsqlConnection npgsqlConnection = _data.OpenConnection();
		using NpgsqlTransaction npgsqlTransaction = npgsqlConnection.BeginTransaction(IsolationLevel.RepeatableRead);
		Exec(npgsqlConnection, npgsqlTransaction, "SET TRANSACTION READ ONLY");
		Schemas(npgsqlConnection, npgsqlTransaction, installed: true);
		Owner(npgsqlConnection, npgsqlTransaction, character, account, locked: false);
		// Roles created after the retained export (new-character-v1) use the regular path.
		if(_legacy.RetainedReadOnly && _legacy.RetainedCharacter(character))
		{
			_legacy.VerifyRetainedReadSnapshot(npgsqlConnection,npgsqlTransaction,account,character);
			var row=One(Rows(npgsqlConnection,npgsqlTransaction,"SELECT revision,realm_schema,message::text,message_sha256,schema_sha256,catalog_sha256,source,updated_ms FROM native_hero_state WHERE character_id=$1 ORDER BY (message->>'Level')::integer DESC,hero_id LIMIT 1",character));
			var hero=_heroes.ValidatePersisted(S(row,2),L(row,1),character,L(row,0),S(row,3),S(row,4),S(row,5),S(row,6),L(row,7));
			var claims=Rows(npgsqlConnection,npgsqlTransaction,"SELECT o.id,o.item_event_id,e.revision,e.items::text,e.created_ms,p.operation_key FROM native_quest_items_v393_claims p JOIN native_quest_items_v393_outbox o USING(character_id,quest_id) JOIN native_item_outbox e ON e.character_id=p.character_id AND e.id=o.item_event_id AND e.operation_key=p.operation_key WHERE p.character_id=$1",character);
			NativeItemOutboxEvent retainedItems=null;long retainedQuestEvent=0;
			if(claims.Count>0)
			{
				var claim=One(claims);retainedQuestEvent=L(claim,0);
				retainedItems=new(L(claim,1),L(claim,2),_items.ValidateList(S(claim,3)),S(claim,5),L(claim,4));
			}
			var retainedResources=Balances(npgsqlConnection,npgsqlTransaction,character);
			npgsqlTransaction.Commit();return new NativeQuestRewardResult(Applied:false,Replayed:claims.Count>0,retainedQuestEvent,retainedItems,hero.Level,retainedResources);
		}
		bool flag = Scalar(npgsqlConnection, npgsqlTransaction, "SELECT quest_id FROM native_quest_items_v393_claims WHERE character_id=$1", character) is int;
		if (!flag && _ledgerInstalled)
		{
			_ledger.VerifyAbsence(npgsqlConnection, npgsqlTransaction, account, character, _coreQuest);
		}
		Dictionary<int, long> resources = Balances(npgsqlConnection, npgsqlTransaction, character);
		(NativeHeroDocument, string, long) tuple = Hero(npgsqlConnection, npgsqlTransaction, account, character);
		NativeItemOutboxEvent items = (flag ? Verify(npgsqlConnection, npgsqlTransaction, character, Key(character)) : null);
		long questEventId = (flag ? ((long)Scalar(npgsqlConnection, npgsqlTransaction, "SELECT id FROM native_quest_items_v393_outbox WHERE character_id=$1", character)) : 0);
		npgsqlTransaction.Commit();
		return new NativeQuestRewardResult(Applied: false, flag, questEventId, items, tuple.Item1.Level, resources);
	}

	public NativeQuestRewardResult Claim(long account, long character, int questId, Action<string>? checkpoint = null)
	{
		_legacy.RequireWritableProgression();
		if (!_ledgerInstalled || _ledgerTerms == null)
		{
			throw new InvalidOperationException("Initialize shared claim ledger before writes");
		}
		using NpgsqlConnection npgsqlConnection = _data.OpenConnection();
		using NpgsqlTransaction npgsqlTransaction = npgsqlConnection.BeginTransaction();
		Schemas(npgsqlConnection, npgsqlTransaction, installed: true);
		Owner(npgsqlConnection, npgsqlTransaction, character, account, locked: true);
		_legacy.AdmitSkillHistoryWriteContext(npgsqlConnection, npgsqlTransaction, account, character);
		Dictionary<int, long> before = Balances(npgsqlConnection, npgsqlTransaction, character);
		if (questId != 6852)
		{
			npgsqlTransaction.Commit();
			return new NativeQuestRewardResult(Applied: false, Replayed: false, 0L, null, 0, before);
		}
		if (Scalar(npgsqlConnection, npgsqlTransaction, "SELECT quest_id FROM native_quest_items_v393_claims WHERE character_id=$1", character) is int)
		{
			NativeItemOutboxEvent items = Verify(npgsqlConnection, npgsqlTransaction, character, Key(character));
			long questEventId = (long)Scalar(npgsqlConnection, npgsqlTransaction, "SELECT id FROM native_quest_items_v393_outbox WHERE character_id=$1", character);
			npgsqlTransaction.Commit();
			return new NativeQuestRewardResult(Applied: false, Replayed: true, questEventId, items, 3, before);
		}
		(NativeHeroDocument, string, long) tuple = Hero(npgsqlConnection, npgsqlTransaction, account, character);
		if (!_coreConditions.Evaluate(_coreQuest, CoreState(account, character, tuple.Item1, tuple.Item2, tuple.Item3, before, null)).Achieved)
		{
			npgsqlTransaction.Commit();
			return new NativeQuestRewardResult(Applied: false, Replayed: false, 0L, null, tuple.Item1.Level, before);
		}
		object[] r = One(Rows(npgsqlConnection, npgsqlTransaction, "SELECT revision,updated_ms FROM native_item_inventory WHERE character_id=$1", character));
		long num = L(r, 0);
		string text = (string)Scalar(npgsqlConnection, npgsqlTransaction, "SELECT operation_key FROM native_item_operations WHERE character_id=$1 AND revision=$2", character, num);
		NativeItemOutboxEvent nativeItemOutboxEvent = _legacy.VerifyHistoricalItems(npgsqlConnection, npgsqlTransaction, account, character, text);
		if (nativeItemOutboxEvent.Revision != num || nativeItemOutboxEvent.CreatedMs != L(r, 1))
		{
			throw new InvalidDataException("Current inventory and immutable predecessor differ");
		}
		List<object[]> list = Rows(npgsqlConnection, npgsqlTransaction, "SELECT revision,message::text,source,updated_ms,schema_sha256,catalog_sha256,message_sha256 FROM native_item_state WHERE character_id=$1 AND item_id=128", character);
		NativeItemDocument nativeItemDocument = null;
		string text2 = null;
		if (list.Count > 0)
		{
			object[] r2 = One(list);
			nativeItemDocument = _items.ValidateInfo(S(r2, 1));
			text2 = (string)Scalar(npgsqlConnection, npgsqlTransaction, "SELECT operation_key FROM native_item_operations WHERE character_id=$1 AND revision=$2", character, L(r2, 0));
			NativeItemOutboxEvent nativeItemOutboxEvent2 = _legacy.VerifyHistoricalItems(npgsqlConnection, npgsqlTransaction, account, character, text2);
			if (nativeItemDocument.Id != 128 || nativeItemDocument.Expire.HasValue || L(r2, 0) > num || nativeItemDocument.Sha256 != S(r2, 6) || _items.SchemaSha256 != S(r2, 4) || _items.CatalogSha256 != S(r2, 5) || nativeItemOutboxEvent2.Items.SingleOrDefault((NativeItemDocument x) => x.Id == 128) != nativeItemDocument || nativeItemOutboxEvent2.CreatedMs != L(r2, 3) || Scalar(npgsqlConnection, npgsqlTransaction, "SELECT source FROM native_item_operations WHERE character_id=$1 AND operation_key=$2", character, text2) as string != S(r2, 2))
			{
				throw new InvalidDataException("Owned reward item differs from historical predecessor");
			}
		}
		else if (Scalar(npgsqlConnection, npgsqlTransaction, "SELECT EXISTS(SELECT 1 FROM native_item_operations WHERE character_id=$1 AND revision<=$2 AND result_items @> '[{\"Id\":128}]'::jsonb)", character, num) is bool num2 && num2)
		{
			throw new InvalidDataException("Absent reward item has an immutable predecessor");
		}
		QuestRewardPlan questRewardPlan = _corePlanner.Plan(_coreQuest, CoreState(account, character, tuple.Item1, tuple.Item2, tuple.Item3, before, nativeItemDocument));
		NativeItemDocument nativeItemDocument2 = questRewardPlan.ItemsAfter.Single();
		Dictionary<int, long> dictionary = questRewardPlan.ResourcesAfter.ToDictionary((KeyValuePair<int, long> x) => x.Key, (KeyValuePair<int, long> x) => x.Value);
		long num3 = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
		string text3 = Key(character);
		long num4 = checked(num + 1);
		string text4 = Canon(JsonSerializer.Serialize(new
		{
			character = character,
			account = account,
			questId = 6852,
			schema = 0,
			termsHash = _rules.Hash,
			hero = JsonSerializer.Deserialize<JsonElement>(tuple.Item1.Json),
			heroKey = tuple.Item2,
			heroSchema = tuple.Item1.RealmSchema,
			currentParam = tuple.Item1.Level,
			inventoryRevision = num,
			inventoryUpdated = L(r, 1),
			inventoryKey = text,
			itemKey = text2,
			itemBefore = (((object)nativeItemDocument == null) ? ((JsonElement?)null) : new JsonElement?(JsonSerializer.Deserialize<JsonElement>(nativeItemDocument.Json))),
			itemAfter = JsonSerializer.Deserialize<JsonElement>(nativeItemDocument2.Json),
			resourcesBefore = before,
			resourcesAfter = dictionary,
			itemRevision = num4,
			committedMs = num3
		}));
		string text5 = Hash(text4);
		string text6 = _items.CanonicalList(new NativeItemDocument[1] { nativeItemDocument2 });
		string text7 = NativeItemDocumentCodec.Hash(text6);
		string[] array = new string[5] { "food", "wood", "stone", "gold", "gems" };
		foreach (var (num7, num8) in dictionary.Where((KeyValuePair<int, long> keyValuePair2) => keyValuePair2.Value != before[keyValuePair2.Key]))
		{
			if (Exec(npgsqlConnection, npgsqlTransaction, "UPDATE resources SET amount=$2 WHERE character_id=$1 AND kind=$3", character, num8, array[num7 - 1]) != 1)
			{
				throw new InvalidDataException("Reward resources missing");
			}
		}
		checkpoint?.Invoke("after-resources");
		Exec(npgsqlConnection, npgsqlTransaction, "UPDATE native_item_inventory SET revision=$2,updated_ms=$3 WHERE character_id=$1", character, num4, num3);
		Exec(npgsqlConnection, npgsqlTransaction, "INSERT INTO native_item_state VALUES($1,128,$2,$3,NULL,$4::jsonb,$5,$6,$7,$8,$9) ON CONFLICT(character_id,item_id) DO UPDATE SET revision=excluded.revision,item_count=excluded.item_count,expire_raw=NULL,message=excluded.message,message_sha256=excluded.message_sha256,schema_sha256=excluded.schema_sha256,catalog_sha256=excluded.catalog_sha256,source=excluded.source,updated_ms=excluded.updated_ms", character, num4, nativeItemDocument2.Count, nativeItemDocument2.Json, nativeItemDocument2.Sha256, _items.SchemaSha256, _items.CatalogSha256, "native-normal-quest-items-v393", num3);
		checkpoint?.Invoke("after-items");
		Exec(npgsqlConnection, npgsqlTransaction, "INSERT INTO native_item_operations VALUES($1,$2,$3,$4,$5::jsonb,$6,$7,$8)", character, text3, text5, num4, text6, text7, "native-normal-quest-items-v393", num3);
		long num9 = (long)Scalar(npgsqlConnection, npgsqlTransaction, "INSERT INTO native_item_outbox(character_id,operation_key,revision,items,message_sha256,created_ms) VALUES($1,$2,$3,$4::jsonb,$5,$6) RETURNING id", character, text3, num4, text6, text7, num3);
		Exec(npgsqlConnection, npgsqlTransaction, "INSERT INTO native_quest_items_v393_claims VALUES($1,6852,$2,$3,$4,$5::jsonb,$6,$7)", character, account, text3, _rules.Revision, text4, text5, num3);
		checkpoint?.Invoke("after-claim");
		string text8 = Canon(JsonSerializer.Serialize(new
		{
			questId = 6852,
			currentParam = tuple.Item1.Level,
			resources = dictionary,
			itemEventId = num9
		}));
		long questEventId2 = (long)Scalar(npgsqlConnection, npgsqlTransaction, "INSERT INTO native_quest_items_v393_outbox(character_id,quest_id,item_event_id,payload,checksum,created_ms) VALUES($1,6852,$2,$3::jsonb,$4,$5) RETURNING id", character, num9, text8, Hash(text8), num3);
		checkpoint?.Invoke("after-outboxes");
		if (_ledgerTerms == null)
		{
			throw new InvalidOperationException("Common ledger initialized before claim");
		}
		VerifyInner(npgsqlConnection, npgsqlTransaction, character, text3);
		_ledger.Append(npgsqlConnection, npgsqlTransaction, _coreQuest, CoreState(account, character, tuple.Item1, tuple.Item2, tuple.Item3, before, nativeItemDocument), questRewardPlan, _ledgerTerms, LedgerReceipt(npgsqlConnection, npgsqlTransaction, character), num3);
		checkpoint?.Invoke("after-shared-ledger");
		NativeItemOutboxEvent items2 = Verify(npgsqlConnection, npgsqlTransaction, character, text3);
		checkpoint?.Invoke("before-commit");
		npgsqlTransaction.Commit();
		return new NativeQuestRewardResult(Applied: true, Replayed: false, questEventId2, items2, tuple.Item1.Level, dictionary);
	}

	public NativeItemOutboxEvent Verify(NpgsqlConnection db, NpgsqlTransaction tx, long character, string key)
	{
		if (!_ledgerInstalled && !_ledgerInitializing)
		{
			throw new InvalidOperationException("Initialize shared claim ledger before history verification");
		}
		NpgsqlConnectionStringBuilder npgsqlConnectionStringBuilder = new NpgsqlConnectionStringBuilder(db.ConnectionString);
		NpgsqlConnectionStringBuilder npgsqlConnectionStringBuilder2 = new NpgsqlConnectionStringBuilder(_data.ConnectionString);
		if (tx.Connection != db || npgsqlConnectionStringBuilder.Host != npgsqlConnectionStringBuilder2.Host || npgsqlConnectionStringBuilder.Port != npgsqlConnectionStringBuilder2.Port || npgsqlConnectionStringBuilder.Database != npgsqlConnectionStringBuilder2.Database || npgsqlConnectionStringBuilder.Username != npgsqlConnectionStringBuilder2.Username || key != Key(character))
		{
			throw new UnauthorizedAccessException("Reward history must use its owned database and immutable identity");
		}
		(NpgsqlTransaction, long, string) item = (tx, character, key);
		HashSet<(NpgsqlTransaction, long, string)> hashSet = _active ?? (_active = new HashSet<(NpgsqlTransaction, long, string)>());
		if (!hashSet.Add(item))
		{
			throw new InvalidDataException("Cyclic quest reward predecessor");
		}
		try
		{
			NativeItemOutboxEvent result = VerifyInner(db, tx, character, key);
			if (_ledgerInstalled)
			{
				long account = Owner(db, tx, character, null, locked: false);
				_ledger.VerifyOrLegacy(db, tx, account, character, _coreQuest, LedgerReceipt(db, tx, character), LedgerState(db, tx, character));
			}
			return result;
		}
		finally
		{
			hashSet.Remove(item);
			if (hashSet.Count == 0)
			{
				_active = null;
			}
		}
	}

	private JsonElement LedgerReceipt(NpgsqlConnection db, NpgsqlTransaction tx, long character)
	{
		string json = (string)Scalar(db, tx, "SELECT jsonb_build_object('claim',to_jsonb(c.*),'terms',to_jsonb(s.*),'questOutbox',to_jsonb(q.*),'itemOperation',to_jsonb(op.*),'itemOutbox',to_jsonb(io.*))::text FROM native_quest_items_v393_claims c JOIN native_quest_items_v393_rules s ON s.revision=c.rule_revision JOIN native_quest_items_v393_outbox q USING(character_id,quest_id) JOIN native_item_operations op ON op.character_id=c.character_id AND op.operation_key=c.operation_key JOIN native_item_outbox io ON io.character_id=c.character_id AND io.operation_key=c.operation_key WHERE c.character_id=$1 AND c.quest_id=6852", character);
		using JsonDocument jsonDocument = JsonDocument.Parse(json);
		return jsonDocument.RootElement.Clone();
	}

	private OwnedQuestState LedgerState(NpgsqlConnection db, NpgsqlTransaction tx, long character)
	{
		using JsonDocument jsonDocument = JsonDocument.Parse((string)Scalar(db, tx, "SELECT journal::text FROM native_quest_items_v393_claims WHERE character_id=$1 AND quest_id=6852", character));
		JsonElement rootElement = jsonDocument.RootElement;
		NativeHeroDocument hero = _heroes.Validate(rootElement.GetProperty("hero").GetRawText(), rootElement.GetProperty("heroSchema").GetInt64());
		string text = rootElement.GetProperty("heroKey").GetString();
		long revision = (long)Scalar(db, tx, "SELECT revision FROM native_hero_operations WHERE character_id=$1 AND operation_key=$2", character, text);
		JsonElement property = rootElement.GetProperty("itemBefore");
		NativeItemDocument item = ((property.ValueKind == JsonValueKind.Null) ? null : _items.ValidateInfo(property.GetRawText()));
		return CoreState(rootElement.GetProperty("account").GetInt64(), character, hero, text, revision, JsonSerializer.Deserialize<Dictionary<int, long>>(rootElement.GetProperty("resourcesBefore").GetRawText()), item);
	}

	private NativeItemOutboxEvent VerifyInner(NpgsqlConnection db, NpgsqlTransaction tx, long character, string key)
	{
		Schemas(db, tx, installed: true);
		long num = Owner(db, tx, character, null, locked: false);
		object[] r = One(Rows(db, tx, "SELECT account_id,rule_revision,journal::text,checksum,committed_ms FROM native_quest_items_v393_claims WHERE character_id=$1 AND operation_key=$2 AND quest_id=6852", character, key));
		object[] r2 = One(Rows(db, tx, "SELECT terms::text,checksum FROM native_quest_items_v393_rules WHERE revision=$1", S(r, 1)));
		if (S(r, 1) != _rules.Revision || Canon(S(r2, 0)) != _rules.Terms || S(r2, 1) != _rules.Hash || L(r, 0) != num || Hash(S(r, 2)) != S(r, 3))
		{
			throw new InvalidDataException("Immutable quest entitlement terms/journal differ");
		}
		using JsonDocument jsonDocument = JsonDocument.Parse(S(r, 2));
		JsonElement rootElement = jsonDocument.RootElement;
		string[] source = "character account questId schema termsHash hero heroKey heroSchema currentParam inventoryRevision inventoryUpdated inventoryKey itemKey itemBefore itemAfter resourcesBefore resourcesAfter itemRevision committedMs".Split(' ');
		if (!(from p in rootElement.EnumerateObject()
			select p.Name).Order().SequenceEqual(source.Order()) || rootElement.GetProperty("character").GetInt64() != character || rootElement.GetProperty("account").GetInt64() != num || rootElement.GetProperty("questId").GetInt32() != 6852 || rootElement.GetProperty("schema").GetInt32() != 0 || rootElement.GetProperty("termsHash").GetString() != _rules.Hash || rootElement.GetProperty("committedMs").GetInt64() != L(r, 4))
		{
			throw new InvalidDataException("Quest journal identity differs");
		}
		NativeHeroDocument nativeHeroDocument = _heroes.Validate(rootElement.GetProperty("hero").GetRawText(), rootElement.GetProperty("heroSchema").GetInt64());
		string text = rootElement.GetProperty("heroKey").GetString();
		NativeHeroDeliveryEvent nativeHeroDeliveryEvent = _legacy.VerifyHistoricalHero(db, tx, num, character, text);
		if (nativeHeroDocument.RealmSchema != 0L || nativeHeroDeliveryEvent.Hero != nativeHeroDocument || nativeHeroDocument.Level != rootElement.GetProperty("currentParam").GetInt32() || nativeHeroDeliveryEvent.CreatedMs > L(r, 4))
		{
			throw new InvalidDataException("Original commander condition lacks its immutable predecessor");
		}
		long @int = rootElement.GetProperty("inventoryRevision").GetInt64();
		long int2 = rootElement.GetProperty("itemRevision").GetInt64();
		string text2 = rootElement.GetProperty("inventoryKey").GetString();
		if (@int < 1 || int2 != checked(@int + 1) || text2 == key)
		{
			throw new InvalidDataException("Strictly previous inventory revision required");
		}
		NativeItemOutboxEvent nativeItemOutboxEvent = _legacy.VerifyHistoricalItems(db, tx, num, character, text2);
		if (nativeItemOutboxEvent.Revision != @int || nativeItemOutboxEvent.CreatedMs != rootElement.GetProperty("inventoryUpdated").GetInt64() || nativeItemOutboxEvent.CreatedMs > L(r, 4))
		{
			throw new InvalidDataException("Quest inventory predecessor differs");
		}
		JsonElement property = rootElement.GetProperty("itemBefore");
		JsonElement property2 = rootElement.GetProperty("itemKey");
		long num2 = 0L;
		if (property.ValueKind == JsonValueKind.Null)
		{
			if (property2.ValueKind != JsonValueKind.Null || (Scalar(db, tx, "SELECT EXISTS(SELECT 1 FROM native_item_operations WHERE character_id=$1 AND revision<=$2 AND result_items @> '[{\"Id\":128}]'::jsonb)", character, @int) is bool num3 && num3))
			{
				throw new InvalidDataException("Captured absent item has an earlier immutable state");
			}
		}
		else
		{
			NativeItemDocument nativeItemDocument = _items.ValidateInfo(property.GetRawText());
			if (nativeItemDocument.Id != 128 || nativeItemDocument.Expire.HasValue || property2.ValueKind != JsonValueKind.String || property2.GetString() == key)
			{
				throw new InvalidDataException("Captured original reward item is invalid");
			}
			string text3 = (string)Scalar(db, tx, "SELECT operation_key FROM native_item_operations WHERE character_id=$1 AND revision<=$2 AND result_items @> '[{\"Id\":128}]'::jsonb ORDER BY revision DESC LIMIT 1", character, @int);
			NativeItemOutboxEvent nativeItemOutboxEvent2 = _legacy.VerifyHistoricalItems(db, tx, num, character, property2.GetString());
			if (text3 != property2.GetString() || nativeItemOutboxEvent2.Revision > @int || nativeItemOutboxEvent2.Items.SingleOrDefault((NativeItemDocument x) => x.Id == 128) != nativeItemDocument || nativeItemOutboxEvent2.CreatedMs > L(r, 4))
			{
				throw new InvalidDataException("Quest input item differs from its latest immutable predecessor");
			}
			num2 = nativeItemDocument.Count;
		}
		NativeItemDocument nativeItemDocument2 = _items.ValidateInfo(rootElement.GetProperty("itemAfter").GetRawText());
		if (nativeItemDocument2.Id != 128 || nativeItemDocument2.Expire.HasValue)
		{
			throw new InvalidDataException("Original item identity differs");
		}
		JsonElement property3 = rootElement.GetProperty("resourcesBefore");
		JsonElement property4 = rootElement.GetProperty("resourcesAfter");
		if (property3.EnumerateObject().Count() != 5 || property4.EnumerateObject().Count() != 5)
		{
			throw new InvalidDataException("Whole resource journal required");
		}
		Dictionary<int, long> resources = JsonSerializer.Deserialize<Dictionary<int, long>>(property3.GetRawText());
		NativeItemDocument item = ((property.ValueKind == JsonValueKind.Null) ? null : _items.ValidateInfo(property.GetRawText()));
		QuestRewardPlan questRewardPlan = _corePlanner.Plan(_coreQuest, CoreState(num, character, nativeHeroDocument, text, nativeHeroDeliveryEvent.Revision, resources, item));
		if (questRewardPlan.ItemsAfter.Single() != nativeItemDocument2)
		{
			throw new InvalidDataException("Shared original reward plan and immutable item journal differ");
		}
		for (int num4 = 1; num4 <= 5; num4++)
		{
			string propertyName = num4.ToString(CultureInfo.InvariantCulture);
			long int3 = property3.GetProperty(propertyName).GetInt64();
			if (int3 < 0 || property4.GetProperty(propertyName).GetInt64() != questRewardPlan.ResourcesAfter[num4])
			{
				throw new InvalidDataException("Original full resource reward differs");
			}
		}
		string text4 = _items.CanonicalList(new NativeItemDocument[1] { nativeItemDocument2 });
		string text5 = NativeItemDocumentCodec.Hash(text4);
		object[] r3 = One(Rows(db, tx, "SELECT fingerprint,revision,result_items::text,result_sha256,source,committed_ms FROM native_item_operations WHERE character_id=$1 AND operation_key=$2", character, key));
		object[] r4 = One(Rows(db, tx, "SELECT id,revision,items::text,message_sha256,created_ms FROM native_item_outbox WHERE character_id=$1 AND operation_key=$2", character, key));
		if (S(r3, 0) != S(r, 3) || L(r3, 1) != int2 || _items.CanonicalList(_items.ValidateList(S(r3, 2), allowEmpty: false)) != text4 || S(r3, 3) != text5 || S(r3, 4) != "native-normal-quest-items-v393" || L(r3, 5) != L(r, 4) || L(r4, 0) < 1 || L(r4, 1) != int2 || _items.CanonicalList(_items.ValidateList(S(r4, 2), allowEmpty: false)) != text4 || S(r4, 3) != text5 || L(r4, 4) != L(r, 4))
		{
			throw new InvalidDataException("Quest item operation/outbox/journal differ");
		}
		object[] r5 = One(Rows(db, tx, "SELECT id,item_event_id,payload::text,checksum,created_ms FROM native_quest_items_v393_outbox WHERE character_id=$1 AND quest_id=6852", character));
		string text6 = Canon(JsonSerializer.Serialize(new
		{
			questId = 6852,
			currentParam = nativeHeroDocument.Level,
			resources = JsonSerializer.Deserialize<Dictionary<int, long>>(property4.GetRawText()),
			itemEventId = L(r4, 0)
		}));
		if (L(r5, 0) < 1 || L(r5, 1) != L(r4, 0) || Canon(S(r5, 2)) != text6 || S(r5, 3) != Hash(text6) || L(r5, 4) != L(r, 4))
		{
			throw new InvalidDataException("Quest resources/items delivery coupling differs");
		}
		return new NativeItemOutboxEvent(L(r4, 0), int2, Array.AsReadOnly(new NativeItemDocument[1] { nativeItemDocument2 }), key, L(r, 4));
	}
}
