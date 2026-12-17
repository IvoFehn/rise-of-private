// Reconstructed from the retained own Hall4 server DLL; fresh native acceptance required.
#nullable enable annotations
#nullable disable warnings
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Rok.CharacterCreation;
using Rok.Inventory;
using Rok.Persistence;
using Rok.Progression;
using Rok.Quests;
using Rok.Skills;
using Rok.ProtocolInputs;

public sealed class NativeQuestProfilesV520 : IDisposable
{
	private readonly NativeBasisRules _rules;
    private readonly NativeBasisRules? _techniqueRules;

	private readonly string _connection;

	private readonly HashSet<long> _accounts = new HashSet<long>();

	private readonly Dictionary<(long Account, long Character), PostgresNativeGameStore> _actors = new Dictionary<(long, long), PostgresNativeGameStore>();

	private readonly object _gate = new object();

	private readonly Dictionary<int, LocalSdkCredentialIssuer> _ports = new Dictionary<int, LocalSdkCredentialIssuer>();

	private readonly Dictionary<long, string> _pendingNames = new Dictionary<long, string>();

	private readonly List<int> _openPorts = new List<int>();

	// True when SDK ports were opened without fixed test roles ("0:0:<port>").
	public bool HasOpenPorts => _openPorts.Count > 0;

	public bool IsOpenPort(int port) => _openPorts.Contains(port);

	// local-accounts-v1: accounts registered through the SDK form (token identity).
	private LocalAccountStore? _accountStore;

	private readonly System.Collections.Concurrent.ConcurrentDictionary<long, bool> _dynamicAccounts = new System.Collections.Concurrent.ConcurrentDictionary<long, bool>();

	public Action<long, long>? PlayableObserved { get; set; }

	private PendingCharacterStore? _registration;

	private PendingRegistrationRules? _registrationRules;

	private NativeHeroStateStore? _heroes;

	private NativeRiftStateStore? _rift;

	private NativeDungeonSessionStore? _dungeons;

	private NativeItemInventoryStore? _items;

	private NativeHeroXpTransactionStore? _progression;

	private readonly NativeProgressionRules? _progressionRules;

	private readonly NativeTalentRootRules? _talentRootRules;

	private readonly NativeNormalTalentRules? _normalTalentRules;

	private readonly NativeTalentPageRules? _talentPageRules;

	private readonly NativeGemResourceNotification? _gemResource;

	private NativeHeroSkillTransactionStore? _skills;

	private readonly NativeHeroSkillRules? _skillRules;

	public IReadOnlyList<PostgresNativeGameStore> Actors { get; }

	public LocalSdkCredentialIssuer Issuer { get; } = null;

	public DurableTaskStore Tasks { get; }

	public OwnedRoleSelectionStore Selections { get; }

	public NativeRoleServer Server { get; }

	public bool DungeonRoutingEnabled => _dungeons != null;

	public NativeQuestRewardStore QuestRewards { get; private set; } = null;

	public bool RegistrationEnabled => _registration != null;

	// Shared pinned hero store for the civilization start commander (new-character-v1).
	public NativeHeroStateStore? HeroState => _heroes;

	public IEnumerable<int> Ports => _ports.Keys;

	public NativeQuestProfilesV520(string connection, string configuration, NativeRoleServer? server = null, string? pendingNames = null)
        : this(connection,configuration,server,pendingNames,null,null) { }
    public NativeQuestProfilesV520(string connection, string configuration, NativeRoleServer? server, string? pendingNames, VerifiedNativeProtocolInput? recoveryProtocol, VerifiedRestoredDocuments? restoredDocuments, VerifiedNativeRuleInput? recoveryRules = null,NativeItemContinuationStore? itemContinuation=null,NativeBasisRules? techniqueRules=null,NativeTechniqueCompletionObserver? techniqueCompletion=null)
        :this(connection,configuration,server,pendingNames,recoveryProtocol,restoredDocuments,recoveryRules,itemContinuation,techniqueRules,techniqueCompletion,null) { }
    public NativeQuestProfilesV520(string connection, string configuration, NativeRoleServer? server, string? pendingNames, VerifiedNativeProtocolInput? recoveryProtocol, VerifiedRestoredDocuments? restoredDocuments, VerifiedNativeRuleInput? recoveryRules,NativeItemContinuationStore? itemContinuation,NativeBasisRules? techniqueRules,NativeTechniqueCompletionObserver? techniqueCompletion,VerifiedNativeTrainingCountHistoryAdmission? trainingCountHistory)
	{
        NativeHeroDocumentCodec HeroCodec(string path,string catalog)
        {
            if(recoveryProtocol is null)return new(path,catalog);
            if(restoredDocuments is null || Path.GetFullPath(path)!=recoveryProtocol.SchemaPath)throw new InvalidDataException("Explicit shared recovery hero input required");
            return NativeHeroDocumentCodec.FromRecoveredSchema(recoveryProtocol,catalog,restoredDocuments);
        }
        NativeItemDocumentCodec ItemCodec(string path,string catalog)
        {
            if(recoveryProtocol is null)return new(path,catalog);
            if(restoredDocuments is null || Path.GetFullPath(path)!=recoveryProtocol.SchemaPath)throw new InvalidDataException("Explicit shared recovery item input required");
            return NativeItemDocumentCodec.FromRecoveredSchema(recoveryProtocol,catalog,restoredDocuments);
        }
		string dungeonProof = Environment.GetEnvironmentVariable("ROK_NATIVE_DUNGEON_FOUNDATION_PATH");
		bool dungeonEnabled = dungeonProof != null;
		if (dungeonEnabled)
		{
			byte[] raw = File.ReadAllBytes(dungeonProof);
			if (Convert.ToHexString(SHA256.HashData(raw)).ToLowerInvariant() != "03c104802cb523d4f87b35038e4b047274173be38ae6c373dc2bdd07b70230b0")
			{
				throw new InvalidDataException("Exact accepted Dungeon foundation checkpoint required");
			}
			using JsonDocument proof = JsonDocument.Parse(raw);
			if (!proof.RootElement.GetProperty("verified").GetBoolean() || !proof.RootElement.GetProperty("coldDungeonSessionPersistenceAccepted").GetBoolean() || proof.RootElement.GetProperty("liveGatewayBound").GetBoolean())
			{
				throw new InvalidDataException("Dungeon checkpoint must establish the bounded independent foundation");
			}
		}
		string riftSchema = Environment.GetEnvironmentVariable("ROK_NATIVE_RIFT_SCHEMA_PATH");
		string riftWitness = Environment.GetEnvironmentVariable("ROK_NATIVE_RIFT_CODEC_PATH");
		NativeRiftDocumentCodec riftCodec = null;
		if (riftSchema != null || riftWitness != null)
		{
			if (string.IsNullOrWhiteSpace(riftSchema) || string.IsNullOrWhiteSpace(riftWitness))
			{
				throw new InvalidOperationException("Rift profile requires both pinned descriptor and actual native codec witnesses");
			}
			riftCodec = new NativeRiftDocumentCodec(riftSchema, riftWitness);
		}
		string rulePath = Environment.GetEnvironmentVariable("ROK_GAME_RULES_PATH") ?? Path.Combine(AppContext.BaseDirectory, "game-rules.json");
		string xpCatalog = Environment.GetEnvironmentVariable("ROK_NATIVE_HERO_XP_CATALOG_PATH");
		string normalData = Environment.GetEnvironmentVariable("ROK_NATIVE_NORMAL_TALENT_DATA_PATH");
		string normalRead = Environment.GetEnvironmentVariable("ROK_NATIVE_NORMAL_TALENT_READ_PATH");
		bool normalMode = normalData != null || normalRead != null;
		if (normalMode && (string.IsNullOrWhiteSpace(normalData) || string.IsNullOrWhiteSpace(normalRead) || string.IsNullOrWhiteSpace(xpCatalog)))
		{
			throw new InvalidOperationException("Normal talent profile needs both original witnesses and the XP catalog");
		}
		string pageStatic = Environment.GetEnvironmentVariable("ROK_NATIVE_PAGE_STATIC_PATH");
		string pageConfirm = Environment.GetEnvironmentVariable("ROK_NATIVE_PAGE_CONFIRMATION_PATH");
		string pagePrice = Environment.GetEnvironmentVariable("ROK_NATIVE_PAGE_PRICE_PATH");
		string pageProjection = Environment.GetEnvironmentVariable("ROK_NATIVE_PAGE_PROJECTION_PATH");
		string resourceReceiver = Environment.GetEnvironmentVariable("ROK_NATIVE_PAGE_RESOURCE_RECEIVER_PATH");
		string[] pagePaths = new string[5] { pageStatic, pageConfirm, pagePrice, pageProjection, resourceReceiver };
		if (pagePaths.Any((string text) => text != null))
		{
			string resourceSchema = Environment.GetEnvironmentVariable("ROK_NATIVE_HERO_SCHEMA_PATH");
			if (pagePaths.Any(string.IsNullOrWhiteSpace) || !normalMode || string.IsNullOrWhiteSpace(resourceSchema) || string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("ROK_NATIVE_TALENT_ROOT_RULE_PATH")))
			{
				throw new InvalidOperationException("Page test profile requires the complete original witness bundle and normal progression");
			}
			_talentPageRules = new NativeTalentPageRules(rulePath, normalData, normalRead, pageStatic, pageConfirm, pagePrice, pageProjection);
			_gemResource = new NativeGemResourceNotification(resourceSchema, resourceReceiver);
		}
		_progressionRules = ((xpCatalog == null) ? null : new NativeProgressionRules(rulePath, xpCatalog));
		string skillCatalog = Environment.GetEnvironmentVariable("ROK_NATIVE_SKILL_CATALOG_PATH");
		string skillContract = Environment.GetEnvironmentVariable("ROK_NATIVE_SKILL_CONTRACT_PATH");
		string skillSchemaWitness = Environment.GetEnvironmentVariable("ROK_NATIVE_SKILL_SCHEMA_WITNESS_PATH");
		string skillReadProof = Environment.GetEnvironmentVariable("ROK_NATIVE_SKILL_READ_PROOF_PATH");
		string skillJointProof = Environment.GetEnvironmentVariable("ROK_NATIVE_SKILL_JOINT_PROOF_PATH");
		string[] skillPaths = new string[5] { skillCatalog, skillContract, skillSchemaWitness, skillReadProof, skillJointProof };
		if (skillPaths.Any((string text) => text != null))
		{
			if (skillPaths.Any(string.IsNullOrWhiteSpace) || _talentPageRules == null || _progressionRules == null)
			{
				throw new InvalidOperationException("Skill profile requires all five pinned witnesses and the complete page/progression profile");
			}
			byte[] raw2 = File.ReadAllBytes(skillJointProof);
			if (Convert.ToHexString(SHA256.HashData(raw2)).ToLowerInvariant() != "050955b9b2e29bcc6b73d8aa05900126b10efe42cd66399c3b93b052ab105266")
			{
				throw new InvalidDataException("Exact accepted joint progression proof required");
			}
			using JsonDocument proof2 = JsonDocument.Parse(raw2);
			if (!proof2.RootElement.GetProperty("verified").GetBoolean() || !proof2.RootElement.GetProperty("jointProgressionOnly").GetBoolean() || proof2.RootElement.GetProperty("nativeSkillUpgradeAccepted").GetBoolean())
			{
				throw new InvalidDataException("Joint proof must establish the bounded storage gate");
			}
			_skillRules = new NativeHeroSkillRules(rulePath, skillCatalog, skillContract);
			if (_skillRules.Sha256 != _progressionRules.GlobalSha256)
			{
				throw new InvalidDataException("Skill and progression global configuration differ");
			}
			if (NativeItemDocumentCodec.Hash(File.ReadAllBytes(skillReadProof)) != "1daf8107e36b9ed8841cbbde09ece29886d62d04ebf5238d965a2f60e56c9c6a" || NativeItemDocumentCodec.Hash(File.ReadAllBytes(skillSchemaWitness)) != "0863d9fd5fcd41a90162f7dbf91a9521a0d281719757f208d5fb6c913078c9fd")
			{
				throw new InvalidDataException("Exact accepted skill read and schema witnesses required");
			}
		}
		if (_talentPageRules != null && _talentPageRules.Sha256 != _progressionRules?.GlobalSha256)
		{
			throw new InvalidDataException("Page and progression configuration differ");
		}
		NativeBasisRules rules = _progressionRules?.Basis ?? NativeBasisRules.Load(rulePath);
		rules.RequireAcceptedClientDisplay();
		_rules = rules;_techniqueRules=techniqueRules;
		_connection = connection;
		Server = server ?? NativeRoleServer.Load();
		Tasks = new DurableTaskStore(connection,techniqueCompletion);
		Selections = new OwnedRoleSelectionStore(connection);
		List<PostgresNativeGameStore> actors = new List<PostgresNativeGameStore>();
		try
		{
			Tasks.Initialize(rules);
			Selections.Initialize().GetAwaiter().GetResult();
			if (riftCodec != null)
			{
				_rift = new NativeRiftStateStore(connection, riftCodec);
				_rift.Initialize();
			}
			if (dungeonEnabled)
			{
				_dungeons = new NativeDungeonSessionStore(connection);
				_dungeons.Initialize();
			}
			string heroSchema = Environment.GetEnvironmentVariable("ROK_NATIVE_HERO_SCHEMA_PATH");
			string heroCatalog = Environment.GetEnvironmentVariable("ROK_NATIVE_HERO_CATALOG_PATH");
			if (heroSchema != null || heroCatalog != null)
			{
				if (string.IsNullOrWhiteSpace(heroSchema) || string.IsNullOrWhiteSpace(heroCatalog))
				{
					throw new InvalidOperationException("Both pinned hero schema/catalog paths required");
				}
				_heroes = new NativeHeroStateStore(connection, HeroCodec(heroSchema, heroCatalog));
				_heroes.Initialize();
			}
			string itemSchema = Environment.GetEnvironmentVariable("ROK_NATIVE_ITEM_SCHEMA_PATH");
			string itemCatalog = Environment.GetEnvironmentVariable("ROK_NATIVE_ITEM_CATALOG_PATH");
			if (itemSchema != null || itemCatalog != null)
			{
				if (string.IsNullOrWhiteSpace(itemSchema) || string.IsNullOrWhiteSpace(itemCatalog))
				{
					throw new InvalidOperationException("Both pinned item schema/catalog paths required");
				}
				_items = new NativeItemInventoryStore(connection, ItemCodec(itemSchema, itemCatalog));
				_items.Initialize();
			}
			if (_progressionRules != null)
			{
				if (_heroes == null || _items == null)
				{
					throw new InvalidOperationException("Explicit XP opt-in requires pinned original hero and item stores");
				}
				_progression = new NativeHeroXpTransactionStore(connection, HeroCodec(heroSchema, heroCatalog), ItemCodec(itemSchema, itemCatalog), xpCatalog);
				if(recoveryProtocol is not null)_progression.AdmitRetainedReadOnlyHistory(restoredDocuments ?? throw new InvalidDataException("Retained progression read input required"));
				_progression.Initialize();
				_progression.InitializeTalentPageCompletion();
				string talentRoot = Environment.GetEnvironmentVariable("ROK_NATIVE_TALENT_ROOT_RULE_PATH");
				if (!string.IsNullOrWhiteSpace(talentRoot))
				{
					if (!normalMode)
					{
						_talentRootRules = new NativeTalentRootRules(rulePath, talentRoot);
					}
					_progression.PinTalentRootEvidence(talentRoot);
					_progression.InitializeTalentRoot();
				}
				if (normalMode)
				{
					if (string.IsNullOrWhiteSpace(talentRoot))
					{
						throw new InvalidOperationException("Normal talent profile must retain the original historical root witness");
					}
					_normalTalentRules = new NativeNormalTalentRules(rulePath, normalData, normalRead);
					_progression.PinNormalTalentEvidence(normalData, normalRead);
					_progression.InitializeNormalTalent();
					if (_talentPageRules != null)
					{
						_progression.PinTalentPageEvidence(normalData, normalRead, pageStatic, pageConfirm, pagePrice, pageProjection);
						_progression.InitializeTalentPageActions();
					}
				}
			}
			if (_skillRules != null)
			{
				_skills = new NativeHeroSkillTransactionStore(connection, HeroCodec(heroSchema, heroCatalog), ItemCodec(itemSchema, itemCatalog), _progression, skillCatalog, skillContract, skillSchemaWitness);
				_skills.Initialize();
				_progression.AdmitSkillHistory(_skills, skillReadProof);
			}
			if (_progression == null)
			{
				throw new InvalidOperationException("Reward profile requires canonical progression");
			}
            if(itemContinuation is not null)_progression.AdmitRetainedItemContinuation(itemContinuation);
			QuestRewards = new NativeQuestRewardStore(connection, _progression, HeroCodec(heroSchema, heroCatalog), ItemCodec(itemSchema, itemCatalog), recoveryRules is not null ? NativeQuestRewardRules.FromRecoveredInputs(recoveryRules) : NativeQuestRewardRules.Load(rulePath, Environment.GetEnvironmentVariable("ROK_CONSTRUCTION_CATALOG")), new QuestCatalogue(Environment.GetEnvironmentVariable("ROK_CONSTRUCTION_CATALOG")), trainingCountHistory);
			_progression.BindQuestRewards(QuestRewards);
			QuestRewards.Initialize();
			if (!string.IsNullOrWhiteSpace(pendingNames))
			{
				string[] array = pendingNames.Split(';', StringSplitOptions.RemoveEmptyEntries);
				foreach (string definition in array)
				{
					string[] p = definition.Split(':', 2);
					if (p.Length != 2 || !long.TryParse(p[0], NumberStyles.None, CultureInfo.InvariantCulture, out var account) || account <= 0 || string.IsNullOrWhiteSpace(p[1]) || p[1].Length > 80 || p[1].Any(char.IsControl) || !_pendingNames.TryAdd(account, p[1]))
					{
						throw new ArgumentException("Explicit account:local-test-name registration profiles required");
					}
				}
				_registrationRules = PendingRegistrationRules.Load(Environment.GetEnvironmentVariable("ROK_GAME_RULES_PATH") ?? Path.Combine(AppContext.BaseDirectory, "game-rules.json"));
				_registration = new PendingCharacterStore(connection);
				_registration.Initialize().GetAwaiter().GetResult();
			}
			string[] array2 = configuration.Split(';', StringSplitOptions.RemoveEmptyEntries);
			long account2 = default(long);
			long character = default(long);
			int port = default(int);
			foreach (string definition2 in array2)
			{
				string[] p2 = definition2.Split(':');
				// Fresh start (feature/fresh-start): "0:0:<port>" opens an SDK port without a
				// fixed test role; identities then come only from local-accounts-v1 tokens.
				if (p2.Length == 3 && p2[0] == "0" && p2[1] == "0" && int.TryParse(p2[2], NumberStyles.None, CultureInfo.InvariantCulture, out int openPort) && openPort is >= 1 and <= 65535)
				{
					if (_ports.ContainsKey(openPort))
					{
						throw new ArgumentException("Duplicate SDK port profile");
					}
					_openPorts.Add(openPort);
					continue;
				}
				bool flag = p2.Length != 3 || !long.TryParse(p2[0], out account2) || account2 <= 0 || !long.TryParse(p2[1], out character) || character <= 0 || !int.TryParse(p2[2], out port);
				bool flag2 = flag;
				if (!flag2)
				{
					bool flag3 = ((port < 1 || port > 65535) ? true : false);
					flag2 = flag3;
				}
				if (flag2)
				{
					throw new ArgumentException("Invalid explicit PostgreSQL SDK profile");
				}
				if (!_accounts.Add(account2))
				{
					throw new ArgumentException("One SDK test profile per account required");
				}
				OwnedRoleSelection selected = Selections.EnsureDefault(account2, character, Server.ServerId).GetAwaiter().GetResult();
				PostgresNativeGameStore actor = GetActor(account2, selected.CharacterId);
				actors.Add(actor);
				if (actors.Count == 1)
				{
					string appUid = actor.AppUid;
					long playerId = actor.PlayerId;
					Issuer = new LocalSdkCredentialIssuer(null, null, appUid, playerId);
				}
				_ports.Add(port, (actors.Count == 1) ? Issuer : Issuer.AddProfile(actor.AppUid, actor.PlayerId));
			}
			if (actors.Count == 0 && _openPorts.Count == 0)
			{
				throw new ArgumentException("PostgreSQL native mode needs an explicit profile");
			}
			if (_openPorts.Count > 0)
			{
				// Account 0 never exists: the open ports issue no usable legacy token.
				Issuer ??= new LocalSdkCredentialIssuer(null, null, "0", 0L);
				foreach (int openPort in _openPorts)
				{
					if (!_ports.TryAdd(openPort, Issuer))
					{
						throw new ArgumentException("Duplicate SDK port profile");
					}
				}
			}
			if (_pendingNames.Keys.Any((long item) => !_accounts.Contains(item)))
			{
				throw new ArgumentException("Registration name needs a configured SDK account");
			}
			Actors = actors;
			Tasks.Initialize(rules);
			Tasks.Backfill(rules);
		}
		catch
		{
			Dispose();
			throw;
		}
	}

	public void EnableAccounts(LocalAccountStore store)
	{
		if (_accountStore != null || !store.Rules.Enabled)
		{
			throw new InvalidOperationException("Accounts can only be enabled once with enabled rules");
		}
		_accountStore = store;
		if (_registration == null && store.Rules.RegisterWithoutPendingNames)
		{
			_registrationRules = PendingRegistrationRules.Load(Environment.GetEnvironmentVariable("ROK_GAME_RULES_PATH") ?? Path.Combine(AppContext.BaseDirectory, "game-rules.json"));
			_registration = new PendingCharacterStore(_connection);
			_registration.Initialize().GetAwaiter().GetResult();
		}
	}

	private long Account(LocalSdkCredentials credential)
	{
		if (!long.TryParse(credential.AppUid, NumberStyles.None, CultureInfo.InvariantCulture, out var account) || account <= 0)
		{
			throw new UnauthorizedAccessException("Unconfigured local SDK account");
		}
		if (_accounts.Contains(account) || _dynamicAccounts.ContainsKey(account))
		{
			return account;
		}
		// Dynamic identity: the token was issued for this existing account.
		if (_accountStore == null || !_accountStore.AccountExists(account))
		{
			throw new UnauthorizedAccessException("Unconfigured local SDK account");
		}
		_dynamicAccounts.TryAdd(account, true);
		return account;
	}

	private PostgresNativeGameStore GetActor(long account, long character)
	{
		lock (_gate)
		{
			if (!_actors.TryGetValue((account, character), out PostgresNativeGameStore actor))
			{
				if (_progression != null && _heroes != null)
				{
					NativeHeroSnapshot[] array = _heroes.Read(account, character);
					foreach (NativeHeroSnapshot snapshot in array)
					{
						_progression.CompleteTalentPages(account, character, snapshot.Document.HeroId, "original-pages:" + snapshot.Document.HeroId.ToString(CultureInfo.InvariantCulture) + ":" + snapshot.Revision.ToString(CultureInfo.InvariantCulture), snapshot.Revision);
					}
				}
				actor = new PostgresNativeGameStore(_connection, account, character, null, _rules, _heroes, _items, _progression, _progressionRules, _talentRootRules, _normalTalentRules, _talentPageRules, _gemResource, _skills, _skillRules, _rift, _dungeons,_techniqueRules);
				_actors.Add((account, character), actor);
			}
			return actor;
		}
	}

	public INativeGameStore SelectedActor(LocalSdkCredentials credential)
	{
		long account = Account(credential);
		OwnedRoleSelection selected = Selections.Read(account).GetAwaiter().GetResult();
		if ((object)selected == null && _dynamicAccounts.ContainsKey(account))
		{
			selected = EnsureAccountRole(credential, account);
		}
		if ((object)selected == null || selected.KingdomId != Server.ServerId)
		{
			throw new UnauthorizedAccessException("No owned selected local role");
		}
		PostgresNativeGameStore actor = GetActor(account, selected.CharacterId);
		ObservePlayable(account, selected.CharacterId, actor);
		return actor;
	}

	// local-accounts-v1 (own rule, docs/local-rules/accounts.md): the original PC client goes
	// from the SDK login straight to the gateway ApiLoginReq without /get/roles,
	// /register/role or /login/role. A form account without any role in this kingdom gets
	// its default pending role (same path as /register/role), which is then selected; an
	// account with exactly one role and no selection selects that role. Otherwise refused.
	private OwnedRoleSelection EnsureAccountRole(LocalSdkCredentials credential, long account)
	{
		if (_accountStore == null || !_accountStore.Rules.RegisterWithoutPendingNames || _registration == null)
		{
			return null;
		}
		var roles = new List<long>();
		using (var db = new Npgsql.NpgsqlConnection(_connection))
		{
			db.Open();
			using var cmd = new Npgsql.NpgsqlCommand("SELECT id FROM characters WHERE account_id=$1 AND kingdom_id=$2 ORDER BY id", db);
			cmd.Parameters.AddWithValue(account);
			cmd.Parameters.AddWithValue((long)Server.ServerId);
			using var r = cmd.ExecuteReader();
			while (r.Read()) roles.Add(r.GetInt64(0));
		}
		long character;
		if (roles.Count == 0)
		{
			character = RegisterPending(credential, CancellationToken.None).GetAwaiter().GetResult().CharacterId;
		}
		else if (roles.Count == 1)
		{
			character = roles[0];
		}
		else
		{
			return null;
		}
		return Selections.Select(account, character, Server.ServerId, null, CancellationToken.None).GetAwaiter().GetResult();
	}

	private void ObservePlayable(long account, long character, PostgresNativeGameStore actor)
	{
		if (PlayableObserved != null && _accountStore != null && !actor.Profile.AwaitingCivilization)
		{
			PlayableObserved(account, character);
		}
	}

	public async Task<OwnedRoleSelection> SelectPlayable(LocalSdkCredentials credential, long character, CancellationToken ct)
	{
		long account = Account(credential);
		PostgresNativeGameStore actor = GetActor(account, character);
		if (!actor.Profile.AwaitingCivilization)
		{
			CityState cityState = actor.City(character.ToString(CultureInfo.InvariantCulture));
			if ((object)cityState == null || cityState.CityHallLevel <= 0)
			{
				throw new InvalidOperationException("Selected role has no supported native city");
			}
			actor.Army(character.ToString(CultureInfo.InvariantCulture));
		}
		return await Selections.Select(account, character, Server.ServerId, null, ct);
	}

	public Task<PendingRegistration> RegisterPending(LocalSdkCredentials credential, CancellationToken ct)
	{
		long account = Account(credential);
		if (_registration == null)
		{
			throw new InvalidOperationException("Pending registration is not configured for this local account");
		}
		if (!_pendingNames.TryGetValue(account, out string name))
		{
			// WP4: own default name instead of an explicit ROK_NATIVE_PENDING_NAMES entry.
			if (_accountStore == null || !_accountStore.Rules.RegisterWithoutPendingNames)
			{
				throw new InvalidOperationException("Pending registration is not configured for this local account");
			}
			name = _accountStore.DefaultCharacterName(account, Server.ServerId);
		}
		return _registration.Register(account, Server.ServerId, name, _registrationRules, ct);
	}

	public LocalSdkCredentials Credential(int port)
	{
		if (!_ports.TryGetValue(port, out LocalSdkCredentialIssuer issuer))
		{
			throw new UnauthorizedAccessException("No SDK profile for this HTTPS port");
		}
		return issuer.Current;
	}

	public void Dispose()
	{
		foreach (PostgresNativeGameStore actor in _actors.Values)
		{
			actor.Dispose();
		}
		Tasks.Dispose();
		Selections.DisposeAsync().AsTask().GetAwaiter()
			.GetResult();
		_registration?.DisposeAsync().AsTask().GetAwaiter()
			.GetResult();
		_heroes?.Dispose();
		_rift?.Dispose();
		_dungeons?.Dispose();
		_items?.Dispose();
		_skills?.Dispose();
		QuestRewards?.Dispose();
		_progression?.Dispose();
	}
}
