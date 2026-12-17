using Rok.Persistence;
using System.Globalization;
using Rok.CharacterCreation;
using Rok.Progression;
using Rok.Skills;
using System.Text.Json;
using System.Security.Cryptography;

// Explicit CLI test profiles: account:character:httpsPort. No nickname lookup,
// auto-created game roles or silently substituted ownership.
public sealed class NativePostgresProfiles : IDisposable
{
    public IReadOnlyList<PostgresNativeGameStore> Actors {get;}
    public LocalSdkCredentialIssuer Issuer {get;}=null!;
    public DurableTaskStore Tasks {get;}
    public OwnedRoleSelectionStore Selections {get;}
    public NativeRoleServer Server {get;}
    private readonly NativeBasisRules _rules;
    private readonly string _connection;
    private readonly HashSet<long> _accounts=new();
    private readonly Dictionary<(long Account,long Character),PostgresNativeGameStore> _actors=new();
    private readonly object _gate=new();
    private readonly Dictionary<int,LocalSdkCredentialIssuer> _ports=new();
    private readonly Dictionary<long,string> _pendingNames=new();
    private PendingCharacterStore? _registration;
    private PendingRegistrationRules? _registrationRules;
    private NativeHeroStateStore? _heroes;
    private NativeRiftStateStore? _rift;
    private NativeDungeonSessionStore? _dungeons;
    public bool DungeonRoutingEnabled=>_dungeons is not null;
    private Rok.Inventory.NativeItemInventoryStore? _items;
    private NativeHeroXpTransactionStore? _progression;
    private readonly NativeProgressionRules? _progressionRules;
    private readonly NativeTalentRootRules? _talentRootRules;
    private readonly NativeNormalTalentRules? _normalTalentRules;
    private readonly NativeTalentPageRules? _talentPageRules;
    private readonly NativeGemResourceNotification? _gemResource;
    private NativeHeroSkillTransactionStore? _skills;
    private readonly NativeHeroSkillRules? _skillRules;
    public bool RegistrationEnabled=>_registration is not null;
    public IEnumerable<int> Ports=>_ports.Keys;
    public NativePostgresProfiles(string connection,string configuration,NativeRoleServer? server=null,string? pendingNames=null)
    {
        var dungeonProof=Environment.GetEnvironmentVariable("ROK_NATIVE_DUNGEON_FOUNDATION_PATH");
        var dungeonEnabled=dungeonProof is not null;
        if(dungeonEnabled)
        {
            var raw=File.ReadAllBytes(dungeonProof!);
            if(Convert.ToHexString(SHA256.HashData(raw)).ToLowerInvariant()!="03c104802cb523d4f87b35038e4b047274173be38ae6c373dc2bdd07b70230b0")
                throw new InvalidDataException("Exact accepted Dungeon foundation checkpoint required");
            using var proof=JsonDocument.Parse(raw);
            if(!proof.RootElement.GetProperty("verified").GetBoolean() || !proof.RootElement.GetProperty("coldDungeonSessionPersistenceAccepted").GetBoolean() || proof.RootElement.GetProperty("liveGatewayBound").GetBoolean())
                throw new InvalidDataException("Dungeon checkpoint must establish the bounded independent foundation");
        }
        var riftSchema=Environment.GetEnvironmentVariable("ROK_NATIVE_RIFT_SCHEMA_PATH");
        var riftWitness=Environment.GetEnvironmentVariable("ROK_NATIVE_RIFT_CODEC_PATH");
        NativeRiftDocumentCodec? riftCodec=null;
        if(riftSchema is not null || riftWitness is not null)
        {
            if(string.IsNullOrWhiteSpace(riftSchema) || string.IsNullOrWhiteSpace(riftWitness))throw new InvalidOperationException("Rift profile requires both pinned descriptor and actual native codec witnesses");
            riftCodec=new(riftSchema,riftWitness);
        }
        var rulePath=Environment.GetEnvironmentVariable("ROK_GAME_RULES_PATH")??Path.Combine(AppContext.BaseDirectory,"game-rules.json");
        var xpCatalog=Environment.GetEnvironmentVariable("ROK_NATIVE_HERO_XP_CATALOG_PATH");
        var normalData=Environment.GetEnvironmentVariable("ROK_NATIVE_NORMAL_TALENT_DATA_PATH");
        var normalRead=Environment.GetEnvironmentVariable("ROK_NATIVE_NORMAL_TALENT_READ_PATH");
        var normalMode=normalData is not null || normalRead is not null;
        if(normalMode && (string.IsNullOrWhiteSpace(normalData) || string.IsNullOrWhiteSpace(normalRead) || string.IsNullOrWhiteSpace(xpCatalog)))
            throw new InvalidOperationException("Normal talent profile needs both original witnesses and the XP catalog");
        var pageStatic=Environment.GetEnvironmentVariable("ROK_NATIVE_PAGE_STATIC_PATH");
        var pageConfirm=Environment.GetEnvironmentVariable("ROK_NATIVE_PAGE_CONFIRMATION_PATH");
        var pagePrice=Environment.GetEnvironmentVariable("ROK_NATIVE_PAGE_PRICE_PATH");
        var pageProjection=Environment.GetEnvironmentVariable("ROK_NATIVE_PAGE_PROJECTION_PATH");
        var resourceReceiver=Environment.GetEnvironmentVariable("ROK_NATIVE_PAGE_RESOURCE_RECEIVER_PATH");
        var pagePaths=new[]{pageStatic,pageConfirm,pagePrice,pageProjection,resourceReceiver};
        if(pagePaths.Any(p=>p is not null))
        {
            var resourceSchema=Environment.GetEnvironmentVariable("ROK_NATIVE_HERO_SCHEMA_PATH");
            if(pagePaths.Any(string.IsNullOrWhiteSpace) || !normalMode || string.IsNullOrWhiteSpace(resourceSchema) ||
                string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("ROK_NATIVE_TALENT_ROOT_RULE_PATH")))
                throw new InvalidOperationException("Page test profile requires the complete original witness bundle and normal progression");
            // Validate the complete opt-in before any database initialization.
            _talentPageRules=new(rulePath,normalData!,normalRead!,pageStatic!,pageConfirm!,pagePrice!,pageProjection!);
            _gemResource=new(resourceSchema,resourceReceiver!);
        }
        _progressionRules=xpCatalog is null?null:new NativeProgressionRules(rulePath,xpCatalog);
        var skillCatalog=Environment.GetEnvironmentVariable("ROK_NATIVE_SKILL_CATALOG_PATH");
        var skillContract=Environment.GetEnvironmentVariable("ROK_NATIVE_SKILL_CONTRACT_PATH");
        var skillSchemaWitness=Environment.GetEnvironmentVariable("ROK_NATIVE_SKILL_SCHEMA_WITNESS_PATH");
        var skillReadProof=Environment.GetEnvironmentVariable("ROK_NATIVE_SKILL_READ_PROOF_PATH");
        var skillJointProof=Environment.GetEnvironmentVariable("ROK_NATIVE_SKILL_JOINT_PROOF_PATH");
        var skillPaths=new[]{skillCatalog,skillContract,skillSchemaWitness,skillReadProof,skillJointProof};
        if(skillPaths.Any(p=>p is not null))
        {
            if(skillPaths.Any(string.IsNullOrWhiteSpace) || _talentPageRules is null || _progressionRules is null)
                throw new InvalidOperationException("Skill profile requires all five pinned witnesses and the complete page/progression profile");
            var raw=File.ReadAllBytes(skillJointProof!);
            if(Convert.ToHexString(SHA256.HashData(raw)).ToLowerInvariant()!="050955b9b2e29bcc6b73d8aa05900126b10efe42cd66399c3b93b052ab105266")
                throw new InvalidDataException("Exact accepted joint progression proof required");
            using var proof=JsonDocument.Parse(raw);
            if(!proof.RootElement.GetProperty("verified").GetBoolean() || !proof.RootElement.GetProperty("jointProgressionOnly").GetBoolean() || proof.RootElement.GetProperty("nativeSkillUpgradeAccepted").GetBoolean())
                throw new InvalidDataException("Joint proof must establish the bounded storage gate");
            _skillRules=new(rulePath,skillCatalog!,skillContract!);
            if(_skillRules.Sha256!=_progressionRules.GlobalSha256)throw new InvalidDataException("Skill and progression global configuration differ");
            if(Rok.Inventory.NativeItemDocumentCodec.Hash(File.ReadAllBytes(skillReadProof!))!=NativeHeroXpTransactionStore.SkillReadProofSha256 ||
                Rok.Inventory.NativeItemDocumentCodec.Hash(File.ReadAllBytes(skillSchemaWitness!))!=NativeHeroSkillTransactionStore.SchemaWitnessSha256)
                throw new InvalidDataException("Exact accepted skill read and schema witnesses required");
        }
        if(_talentPageRules is not null && _talentPageRules.Sha256!=_progressionRules?.GlobalSha256)
            throw new InvalidDataException("Page and progression configuration differ");
        var rules=_progressionRules?.Basis??NativeBasisRules.Load(rulePath);
        rules.RequireAcceptedClientDisplay();_rules=rules;_connection=connection;
        Server=server??NativeRoleServer.Load();Tasks=new(connection);Selections=new(connection);
        var actors=new List<PostgresNativeGameStore>();
        try
        {
            // Upgrade an exact old isolated building marker before role4 is
            // validated. New databases install construction as revision6.
            Tasks.Initialize(rules);
            Selections.Initialize().GetAwaiter().GetResult();
            if(riftCodec is not null){_rift=new(connection,riftCodec);_rift.Initialize();}
            if(dungeonEnabled){_dungeons=new(connection);_dungeons.Initialize();}
            var heroSchema=Environment.GetEnvironmentVariable("ROK_NATIVE_HERO_SCHEMA_PATH");
            var heroCatalog=Environment.GetEnvironmentVariable("ROK_NATIVE_HERO_CATALOG_PATH");
            if(heroSchema is not null || heroCatalog is not null)
            {
                if(string.IsNullOrWhiteSpace(heroSchema) || string.IsNullOrWhiteSpace(heroCatalog))
                    throw new InvalidOperationException("Both pinned hero schema/catalog paths required");
                _heroes=new(connection,new NativeHeroDocumentCodec(heroSchema,heroCatalog));
                _heroes.Initialize();
            }
            var itemSchema=Environment.GetEnvironmentVariable("ROK_NATIVE_ITEM_SCHEMA_PATH");
            var itemCatalog=Environment.GetEnvironmentVariable("ROK_NATIVE_ITEM_CATALOG_PATH");
            if(itemSchema is not null || itemCatalog is not null)
            {
                if(string.IsNullOrWhiteSpace(itemSchema) || string.IsNullOrWhiteSpace(itemCatalog))throw new InvalidOperationException("Both pinned item schema/catalog paths required");
                _items=new(connection,new Rok.Inventory.NativeItemDocumentCodec(itemSchema,itemCatalog));_items.Initialize();
            }
            if(_progressionRules is not null)
            {
                if(_heroes is null || _items is null)throw new InvalidOperationException("Explicit XP opt-in requires pinned original hero and item stores");
                _progression=new(connection,new NativeHeroDocumentCodec(heroSchema!,heroCatalog!),new Rok.Inventory.NativeItemDocumentCodec(itemSchema!,itemCatalog!),xpCatalog!);
                _progression.Initialize();
                _progression.InitializeTalentPageCompletion();
                var talentRoot=Environment.GetEnvironmentVariable("ROK_NATIVE_TALENT_ROOT_RULE_PATH");
                if(!string.IsNullOrWhiteSpace(talentRoot))
                {
                    if(!normalMode)_talentRootRules=new NativeTalentRootRules(rulePath,talentRoot);
                    _progression.PinTalentRootEvidence(talentRoot);
                    _progression.InitializeTalentRoot();
                }
                if(normalMode)
                {
                    if(string.IsNullOrWhiteSpace(talentRoot))throw new InvalidOperationException("Normal talent profile must retain the original historical root witness");
                    _normalTalentRules=new NativeNormalTalentRules(rulePath,normalData!,normalRead!);
                    _progression.PinNormalTalentEvidence(normalData!,normalRead!);
                    _progression.InitializeNormalTalent();
                    if(_talentPageRules is not null)
                    {
                        _progression.PinTalentPageEvidence(normalData!,normalRead!,pageStatic!,pageConfirm!,pagePrice!,pageProjection!);
                        _progression.InitializeTalentPageActions();
                    }
                }
            }
            // Skills are installed and bound before any actor bootstrap.
            if(_skillRules is not null)
            {
                _skills=new(connection,new NativeHeroDocumentCodec(heroSchema!,heroCatalog!),new Rok.Inventory.NativeItemDocumentCodec(itemSchema!,itemCatalog!),_progression!,skillCatalog!,skillContract!,skillSchemaWitness!);
                _skills.Initialize();
                _progression!.AdmitSkillHistory(_skills,skillReadProof!);
            }
            if(!string.IsNullOrWhiteSpace(pendingNames))
            {
                foreach(var definition in pendingNames.Split(';',StringSplitOptions.RemoveEmptyEntries))
                {
                    var p=definition.Split(':',2);
                    if(p.Length!=2 || !long.TryParse(p[0],NumberStyles.None,CultureInfo.InvariantCulture,out var account) || account<=0 ||
                        string.IsNullOrWhiteSpace(p[1]) || p[1].Length>80 || p[1].Any(char.IsControl) || !_pendingNames.TryAdd(account,p[1]))
                        throw new ArgumentException("Explicit account:local-test-name registration profiles required");
                }
                _registrationRules=PendingRegistrationRules.Load(Environment.GetEnvironmentVariable("ROK_GAME_RULES_PATH")??Path.Combine(AppContext.BaseDirectory,"game-rules.json"));
                _registration=new(connection);_registration.Initialize().GetAwaiter().GetResult();
            }
            foreach(var definition in configuration.Split(';',StringSplitOptions.RemoveEmptyEntries))
            {
                var p=definition.Split(':');
                if(p.Length!=3 || !long.TryParse(p[0],out var account) || account<=0 || !long.TryParse(p[1],out var character) || character<=0 || !int.TryParse(p[2],out var port) || port is <1 or >65535)
                    throw new ArgumentException("Invalid explicit PostgreSQL SDK profile");
                if(!_accounts.Add(account))throw new ArgumentException("One SDK test profile per account required");
                var selected=Selections.EnsureDefault(account,character,Server.ServerId).GetAwaiter().GetResult();
                var actor=GetActor(account,selected.CharacterId);actors.Add(actor);
                if(actors.Count==1)Issuer=new(accountUid:actor.AppUid,playerId:actor.PlayerId);
                _ports.Add(port,actors.Count==1?Issuer!:Issuer!.AddProfile(actor.AppUid,actor.PlayerId));
            }
            if(actors.Count==0)throw new ArgumentException("PostgreSQL native mode needs an explicit profile");
            if(_pendingNames.Keys.Any(account=>!_accounts.Contains(account)))throw new ArgumentException("Registration name needs a configured SDK account");
            Actors=actors;
            Tasks.Initialize(rules);Tasks.Backfill(rules);
        }
        catch{Dispose();throw;}
    }
    private long Account(LocalSdkCredentials credential)
    {
        if(!long.TryParse(credential.AppUid,NumberStyles.None,CultureInfo.InvariantCulture,out var account) || !_accounts.Contains(account))
            throw new UnauthorizedAccessException("Unconfigured local SDK account");
        return account;
    }
    private PostgresNativeGameStore GetActor(long account,long character)
    {
        lock(_gate)
        {
            if(!_actors.TryGetValue((account,character),out var actor))
            {
                if(_progression is not null && _heroes is not null)
                    foreach(var snapshot in _heroes.Read(account,character))
                        _progression.CompleteTalentPages(account,character,snapshot.Document.HeroId,
                            "original-pages:"+snapshot.Document.HeroId.ToString(CultureInfo.InvariantCulture)+":"+snapshot.Revision.ToString(CultureInfo.InvariantCulture),snapshot.Revision);
                actor=new(_connection,account,character,rules:_rules,heroState:_heroes,itemState:_items,progression:_progression,progressionRules:_progressionRules,talentRootRules:_talentRootRules,normalTalentRules:_normalTalentRules,talentPageRules:_talentPageRules,gemResource:_gemResource,skills:_skills,skillRules:_skillRules,riftState:_rift,dungeonSessions:_dungeons);
                _actors.Add((account,character),actor);
            }
            return actor;
        }
    }
    public INativeGameStore SelectedActor(LocalSdkCredentials credential)
    {
        var account=Account(credential);
        var selected=Selections.Read(account).GetAwaiter().GetResult();
        if(selected is null || selected.KingdomId!=Server.ServerId)
            throw new UnauthorizedAccessException("No owned selected local role");
        return GetActor(account,selected.CharacterId);
    }
    public async Task<OwnedRoleSelection> SelectPlayable(LocalSdkCredentials credential,long character,CancellationToken ct)
    {
        var account=Account(credential);
        var actor=GetActor(account,character);
        if(!actor.Profile.AwaitingCivilization)
        {
            if(actor.City(character.ToString(CultureInfo.InvariantCulture)) is not {CityHallLevel:>0})
                throw new InvalidOperationException("Selected role has no supported native city");
            _=actor.Army(character.ToString(CultureInfo.InvariantCulture));
        }
        return await Selections.Select(account,character,Server.ServerId,ct:ct);
    }
    public Task<PendingRegistration> RegisterPending(LocalSdkCredentials credential,CancellationToken ct)
    {
        var account=Account(credential);
        if(_registration is null || !_pendingNames.TryGetValue(account,out var name))
            throw new InvalidOperationException("Pending registration is not configured for this local account");
        return _registration.Register(account,Server.ServerId,name,_registrationRules!,ct);
    }
    public LocalSdkCredentials Credential(int port)=>_ports.TryGetValue(port,out var issuer)?issuer.Current:throw new UnauthorizedAccessException("No SDK profile for this HTTPS port");
    public void Dispose()
    {
        foreach(var actor in _actors.Values)actor.Dispose();
        Tasks.Dispose();Selections.DisposeAsync().AsTask().GetAwaiter().GetResult();
        _registration?.DisposeAsync().AsTask().GetAwaiter().GetResult();
        _heroes?.Dispose();
        _rift?.Dispose();
        _dungeons?.Dispose();
        _items?.Dispose();
        _skills?.Dispose();
        _progression?.Dispose();
    }
}
