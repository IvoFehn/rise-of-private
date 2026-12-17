using System.Data;
using System.Globalization;
using System.Text.Json;
using Npgsql;
using Rok.Persistence;

namespace Rok.PowerV131;

// Current ordinary schema0 components only. The total uses the original profile
// UI's four-component fallback. This does not recover the authoritative original
// server formula, historical peak, advanced commanders or technology rules.
public sealed record PowerSnapshot(long TroopPower,long TechniquePower,long BuildingPower,long HeroPower,long Peak=0)
{
    public long Total=>checked(TroopPower+TechniquePower+BuildingPower+HeroPower);
}

public sealed partial class NativePowerStore:IDisposable
{
    private readonly NpgsqlDataSource _data;
    private readonly NativeScalarPowerCatalog _scalars;
    private readonly NativeTalentPowerCatalog _talents;
    private readonly NativeBuildingEffectCatalog _buildings;
    private readonly bool _archeryAdmitted;
    private readonly bool _siegeAdmitted;
    private readonly string? _constructionExtensionHash;
    private readonly bool _wall3Admitted;
    private readonly bool _hall4Admitted;
    private readonly HashSet<int> _progressionRows;
    private readonly NativeMilitaryPowerPolicy? _militaryPower;
    private readonly int[] _shopConstructionTypes;
    private readonly IReadOnlyDictionary<int,Dictionary<string,JsonElement>> _shopCountLimits;
    private readonly string _revision;
    private readonly string _rulesHash;
    private readonly string _catalogHash;
    private readonly string _constructionCatalogHash;
    private readonly NativeBasisRules? _techniqueRules;
    private readonly NativeTechniqueEffectCatalog? _techniques;
    public static NativePowerStore FromRecoveredOriginalInputs(string connection,string catalog,string rulesPath,RecoveredNativeRules rules,NativeBasisRules? techniqueRules=null)
        => new(connection,catalog,rulesPath,null,null,rules.Construction,rules,techniqueRules);
    public NativePowerStore(string connection,string catalog,string rulesPath,string witnessPath,string talentPath,Rok.ConstructionV231.ConstructionRules? admittedConstruction=null)
        : this(connection,catalog,rulesPath,witnessPath,talentPath,admittedConstruction,null) { }
    private NativePowerStore(string connection,string catalog,string rulesPath,string? witnessPath,string? talentPath,
        Rok.ConstructionV231.ConstructionRules? admittedConstruction,RecoveredNativeRules? recovered,NativeBasisRules? techniqueRules=null)
    {

        var config=new NpgsqlConnectionStringBuilder(connection);
        if(config.Host!="127.0.0.1" || config.Port!=15432 || !System.Text.RegularExpressions.Regex.IsMatch(config.Database??"","^rok_dgwt_[a-f0-9]{32}$") || string.IsNullOrWhiteSpace(config.Password))throw new ArgumentException("Owned loopback power storage required");
        if(recovered is null)
        using(var witness=JsonDocument.Parse(File.ReadAllBytes(witnessPath!)))
        {
            var w=witness.RootElement;
            if(!w.GetProperty("verified").GetBoolean() || w.GetProperty("wholeOriginalFunctionsCompared").GetInt32()!=23 ||
               !w.GetProperty("all39CandidateTablesUnchanged").GetBoolean() || w.GetProperty("actualNonzeroTechnologyCount").GetInt32()!=0)
                throw new InvalidDataException("Actual original current component witness required");
            foreach(var pin in w.GetProperty("sources").EnumerateArray())
                if(Hash(File.ReadAllBytes(pin.GetProperty("path").GetString()!))!=pin.GetProperty("sha256").GetString())
                    throw new InvalidDataException("Original current power witness drift");
        }
        _siegeAdmitted=recovered?.SiegeAdmitted is true;
        _constructionExtensionHash=admittedConstruction?.ExtensionHash;
        if(_siegeAdmitted && (admittedConstruction is null || !admittedConstruction.AdmittedTypes.Contains(12) || string.IsNullOrEmpty(_constructionExtensionHash)))
            throw new InvalidDataException("Verified Siege construction admission required for power");
        _catalogHash=Hash(File.ReadAllBytes(catalog));
        _scalars=new(catalog);
        _talents=recovered is null?new(talentPath!):NativeTalentPowerCatalog.FromRecoveredOriginalData(recovered.Input);
        using(var global=JsonDocument.Parse(File.ReadAllBytes(rulesPath)))
        {
            _revision=global.RootElement.GetProperty("revision").GetString()!;
            _archeryAdmitted=_revision=="candidate-native-stable-and-archery-construction" &&
                global.RootElement.TryGetProperty("nativeStableConstruction",out var construction) &&
                construction.TryGetProperty("archeryPreview",out _);
        }
        _rulesHash=Hash(File.ReadAllBytes(rulesPath));
        if(recovered is not null && _rulesHash!=recovered.Input.FeatureSha256)throw new InvalidDataException("Exact admitted recovery power configuration required");
        var upgrades=recovered?.CityUpgrades.AdmittedRows??FeatureUpgradeRules.Load(rulesPath,"./data/native-inventory/1.1.12.20/catalogue.json");
        _wall3Admitted=upgrades.Contains(603);_hall4Admitted=upgrades.Contains(104);
        _progressionRows=recovered?.ProgressionRows.ToHashSet()??[];
        _militaryPower=recovered is null?null:new(recovered.CityUpgrades);
        _shopConstructionTypes=recovered?.ShopConstructionRows.Select(id=>id/100).ToArray()??[];
        _shopCountLimits=recovered?.Construction.Limits??new Dictionary<int,Dictionary<string,JsonElement>>();
        if(_archeryAdmitted && (admittedConstruction is null || !admittedConstruction.AdmittedTypes.Contains(11) ||
            admittedConstruction.Revision!=_revision || admittedConstruction.GlobalHash!=_rulesHash))
            throw new InvalidDataException("Validated original Archery construction admission required for power");
        _constructionCatalogHash=admittedConstruction?.CatalogHash??_catalogHash;
        _techniqueRules=techniqueRules;
        if(techniqueRules is not null)
        {
            techniqueRules.RequireAcceptedClientDisplay();
            _techniques=new(techniqueRules.Techniques??throw new InvalidDataException("Technique power requires admitted research rules"));
        }
        var rules=NativeBasisRules.Load(rulesPath);
        if(rules.Buildings is not null && rules.Buildings.Overrides.Any(o=>o.Column=="Power"))throw new InvalidDataException("Unverified power override");
        // The regular-world config predates typed building execution. Select the
        // exact physical rows from the already pinned original catalog.
        using var catalogDoc=JsonDocument.Parse(File.ReadAllBytes(catalog));
        var table=catalogDoc.RootElement.GetProperty("tables").EnumerateArray().Single(t=>t.GetProperty("name").GetString()=="building_Building");
        var columns=table.GetProperty("columns").EnumerateArray().ToArray();var index=0;
        var rows=table.GetProperty("rows").EnumerateArray().Select(row=>
        {
            var numbers=new Dictionary<string,long>(StringComparer.Ordinal);var strings=new Dictionary<string,string>(StringComparer.Ordinal);
            for(var i=0;i<columns.Length;i++)
            {
                var name=columns[i].GetProperty("name").GetString()!;
                if(columns[i].GetProperty("type").GetString()=="int64")numbers[name]=row[i].GetInt64();
                else strings[name]=row[i].GetString()??throw new InvalidDataException("Missing original building text");
            }
            return new NativeBuildingRuleRow(index++,numbers,strings);
        }).ToArray();
        _buildings=new(new NativeBuildingRuleSet("original-table-data","building_Building",NativeBuildingRuleSet.OriginalTableSha256,
            NativeBuildingRuleSet.OriginalRowsHash,NativeBuildingRuleSet.OriginalScope,rows,Array.Empty<NativeBuildingOverride>()));
        _data=NpgsqlDataSource.Create(config.ToString());
    }
    private static bool LocalBuildings=>LocalGameRules.Current is {AllOrdinaryBuildings:true};
    private static bool LocalTroops=>LocalGameRules.Current?.Troops is not null;
    private static string Hash(byte[] b)=>Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(b)).ToLowerInvariant();
    public PowerSnapshot Read(long account,long character)
    {
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction(IsolationLevel.RepeatableRead);
        using(var readOnly=new NpgsqlCommand("SET TRANSACTION READ ONLY",db,tx))readOnly.ExecuteNonQuery();
        using(var owner=new NpgsqlCommand("SELECT EXISTS(SELECT 1 FROM characters WHERE id=$1 AND account_id=$2)",db,tx))
        {
            owner.Parameters.AddWithValue(character);owner.Parameters.AddWithValue(account);
            if(owner.ExecuteScalar() is not true)throw new UnauthorizedAccessException("Foreign power requested");
        }
        var snapshot=Project(db,tx,character);
        using var peak=new NpgsqlCommand("SELECT peak FROM native_power_v105_state WHERE character_id=$1 AND account_id=$2",db,tx);
        peak.Parameters.AddWithValue(character);peak.Parameters.AddWithValue(account);
        if(peak.ExecuteScalar() is not long maximum || maximum<snapshot.Total)throw new InvalidDataException("Power mutation missing atomic peak integration");
        tx.Commit();return snapshot with{Peak=maximum};
    }
    private PowerSnapshot Project(NpgsqlConnection db,NpgsqlTransaction tx,long character)
    {
        var buildings=new List<NativeBuildingEffectInput>();
        var militaryPositions=new Dictionary<string,(int X,int Y,long? Deadline)>();
        using(var cmd=new NpgsqlCommand("SELECT id,kind,native_schema,level,CASE WHEN kind IN ('10','11') THEN coalesce(state,0) ELSE coalesce(state,1) END,coalesce(x,0),coalesce(y,0),build_end_ms FROM buildings WHERE character_id=$1 ORDER BY id",db,tx))
        {
            cmd.Parameters.AddWithValue(character);using var reader=cmd.ExecuteReader();
            while(reader.Read())
            {
                var kind=reader.GetString(1);var type=kind=="city_hall"?1:int.Parse(kind,NumberStyles.None,CultureInfo.InvariantCulture);
                var schema=reader.GetInt64(2);var state=reader.GetInt32(4);
                // Gate after closing the reader so revoked opt-ins can consult
                // their captured owned jobs in the same transaction.
                buildings.Add(new(reader.GetString(0),type,schema,reader.GetInt32(3),state));
                if(type is 10 or 11)militaryPositions.Add(reader.GetString(0),(reader.GetInt32(5),reader.GetInt32(6),reader.IsDBNull(7)?null:reader.GetInt64(7)));
            }
        }
        foreach(var building in buildings)
        {
            var military=_militaryPower?.AdmitsCurrent(building.Type) is true;
            if(!military && _militaryPower is not null && NativeMilitaryPowerPolicy.IsTransition(building))
            {
                using var exists=new NpgsqlCommand("SELECT to_regclass('public.native_city_upgrade_v286_jobs') IS NOT NULL",db,tx);
                if(exists.ExecuteScalar() is true)
                {
                    using var jobQuery=new NpgsqlCommand("SELECT "+Rok.CityUpgradeV286.CityUpgradeStore.JobColumns+" FROM native_city_upgrade_v286_jobs WHERE character_id=$1 AND building_id=$2 AND type=$3 AND from_level=1 AND to_level=2 AND account_id=(SELECT account_id FROM characters WHERE id=$1)",db,tx);
                    jobQuery.Parameters.AddWithValue(character);jobQuery.Parameters.AddWithValue(building.Id);jobQuery.Parameters.AddWithValue(building.Type);
                    Rok.CityUpgradeV286.CityUpgradeJob? job;
                    using(var r=jobQuery.ExecuteReader())
                    {
                        job=r.Read()?Rok.CityUpgradeV286.CityUpgradeStore.ReadJob(r):null;
                        if(r.Read())throw new InvalidDataException("Ambiguous frozen military power jobs");
                    }
                    var position=militaryPositions[building.Id];
                    military=job is not null && _militaryPower.Allows(building,job,job.Account,character,position.X,position.Y,position.Deadline);
                }
            }
            if(!LocalBuildings)NativeBuildingPowerGate.Require(building.Type,building.Schema,building.Level,building.State,military,
                _shopConstructionTypes,_progressionRows.ToArray(),_siegeAdmitted,_archeryAdmitted,_wall3Admitted,_hall4Admitted);
        }
        long troopPower=0;
        using(var cmd=new NpgsqlCommand("SELECT unit_id,unit_count FROM armies WHERE character_id=$1 ORDER BY unit_id",db,tx))
        {
            cmd.Parameters.AddWithValue(character);using var reader=cmd.ExecuteReader();
            while(reader.Read())
            {
                var unit=reader.GetInt32(0);var count=reader.GetInt64(1);
                if(unit!=1)throw new NotSupportedException("Other native unit variants need their own gate");
                troopPower=checked(troopPower+_scalars.ProjectUnit(0,unit,count).Power);
            }
        }
        bool genericStock;
        using(var exists=new NpgsqlCommand("SELECT to_regclass('public.native_training_unit_stock') IS NOT NULL",db,tx))
            genericStock=exists.ExecuteScalar() is true;
        if(genericStock)
        {
            using var stock=new NpgsqlCommand("SELECT unit_id,unit_count FROM native_training_unit_stock WHERE character_id=$1 ORDER BY unit_id",db,tx);
            stock.Parameters.AddWithValue(character);using var reader=stock.ExecuteReader();
            while(reader.Read())
            {
                var unit=reader.GetInt32(0);var count=reader.GetInt64(1);
                if(unit is not (2 or 3 or 4) || (unit==4 && !_siegeAdmitted && !LocalTroops) || count<0)throw new NotSupportedException("Unadmitted native T1 stock");
                var projected=_scalars.ProjectUnit(0,unit,count);
                if(projected.Source is null || projected.PowerPerUnit!=1)
                    throw new NotSupportedException("Original T1 stock power row is unavailable");
                troopPower=checked(troopPower+projected.Power);
            }
        }
        else
        using(var exists=new NpgsqlCommand("SELECT to_regclass('public.native_training_cavalry_stock') IS NOT NULL",db,tx))
        if(exists.ExecuteScalar() is true)
        {
            using var stock=new NpgsqlCommand("SELECT unit_count FROM native_training_cavalry_stock WHERE character_id=$1",db,tx);
            stock.Parameters.AddWithValue(character);
            if(stock.ExecuteScalar() is long count && count>0)
            {
                var cavalry=_scalars.ProjectUnit(0,2,count);
                if(cavalry.Source is null || cavalry.PowerPerUnit!=1)
                    throw new NotSupportedException("Original T1 cavalry power row is unavailable");
                troopPower=checked(troopPower+cavalry.Power);
            }
        }
        if(LocalTroops)
        using(var exists=new NpgsqlCommand("SELECT to_regclass('public.local_troop_stock') IS NOT NULL",db,tx))
        if(exists.ExecuteScalar() is true)
        {
            // Own rule local-troops-*: original Power per unit of every stored unit.
            using var stock=new NpgsqlCommand("SELECT unit_id,unit_count FROM local_troop_stock WHERE character_id=$1 ORDER BY unit_id",db,tx);
            stock.Parameters.AddWithValue(character);using var reader=stock.ExecuteReader();
            while(reader.Read())
            {
                var projected=_scalars.ProjectUnit(0,reader.GetInt32(0),reader.GetInt64(1));
                if(projected.Source is null || projected.PowerPerUnit<1)throw new NotSupportedException("Original unit power row is unavailable");
                troopPower=checked(troopPower+projected.Power);
            }
        }
        // Own rule local-marches-v1: troops outside on the map keep their original Power.
        using(var exists=new NpgsqlCommand("SELECT to_regclass('public.local_march_units') IS NOT NULL",db,tx))
        if(exists.ExecuteScalar() is true)
        {
            using var marching=new NpgsqlCommand("SELECT u.unit_id,sum(u.unit_count)::bigint FROM local_march_units u JOIN local_marches m ON m.id=u.march_id WHERE m.character_id=$1 AND m.state<>'done' GROUP BY u.unit_id ORDER BY u.unit_id",db,tx);
            marching.Parameters.AddWithValue(character);using var reader=marching.ExecuteReader();
            while(reader.Read())
            {
                var projected=_scalars.ProjectUnit(0,reader.GetInt32(0),reader.GetInt64(1));
                if(projected.Source is null || projected.PowerPerUnit<1)throw new NotSupportedException("Original unit power row is unavailable");
                troopPower=checked(troopPower+projected.Power);
            }
        }
        long heroPower=0;var heroes=0;
        // Own rule local-commanders-v1 (LocalCommanderPower.cs) replaces the Hero14-only gate.
        if(Commanders is { } commanders)(heroPower,heroes)=ProjectCommanders(db,tx,character,commanders);
        else
        using(var cmd=new NpgsqlCommand("SELECT hero_id,realm_schema,message::text FROM native_hero_state WHERE character_id=$1 ORDER BY hero_id",db,tx))
        {
            cmd.Parameters.AddWithValue(character);using var reader=cmd.ExecuteReader();
            while(reader.Read())
            {
                heroes++;using var doc=JsonDocument.Parse(reader.GetString(2));var h=doc.RootElement;var id=reader.GetInt32(0);
                // Own rule new-character-v1: a civilization start commander is admitted
                // only in its plain star-1 form without talents (zero talent power).
                var startHero=id!=14 && NewCharacterRules.Active?.IsStartHero(id)==true;
                if(id!=14 && !startHero || reader.GetInt64(1)!=0 || h.GetProperty("HeroId").GetInt64()!=id || h.GetProperty("Star").GetInt32()!=1 || h.GetProperty("Awaked").GetBoolean())
                    throw new NotSupportedException("Advanced commander power is not admitted");
                var level=h.GetProperty("Level").GetInt64();
                var pages=h.GetProperty("Pages").EnumerateArray().ToArray();
                if(startHero && pages.Any(p=>p.GetProperty("Talents").GetArrayLength()!=0))
                    throw new NotSupportedException("Start commander talent power is not admitted");
                var talentPower=startHero?0:_talents.Project(h);
                foreach(var key in new[]{"Equipments","Equipment","Formation","WarBook","MiniSkills"})
                    if(h.TryGetProperty(key,out _))throw new NotSupportedException("Additional commander power fields are unadmitted");
                var skills=h.GetProperty("Skills").EnumerateArray().Select(s=>new NativeLegacySkillPowerInput(s.GetProperty("Id").GetInt32(),s.GetProperty("SkillId").GetInt64(),s.GetProperty("Level").GetInt64())).ToArray();
                heroPower=checked(heroPower+_scalars.ProjectPlainLegacyHero(id,level,skills).BaselinePower+talentPower);
            }
        }
        if(LocalBuildings)
        {
            // Own rule local-game-v1: original per-Hall count limits replace the per-row allowlist.
            if(heroes!=1 && Commanders is null)throw new NotSupportedException("Advanced commander power is not admitted");
            var hall=buildings.Single(b=>b.Type==1).Level;
            foreach(var group in buildings.Where(b=>b.Type is not (1 or 6)).GroupBy(b=>b.Type))
                if(_shopCountLimits.TryGetValue(group.Key,out var limit) && limit.TryGetValue("Level_"+hall,out var allowed) && group.Count()>Math.Max(1,allowed.GetInt32()))
                    throw new NotSupportedException("Original building count limit exceeded");
        }
        else if((heroes!=1 && Commanders is null) || buildings.Count(b=>b.Type is not (14 or 2 or 3 or 28 or 10 or 11 or 12) && !_shopConstructionTypes.Contains(b.Type))!=3 || buildings.Count(b=>b.Type==14)>1 || buildings.Count(b=>b.Type==2)>1 || buildings.Count(b=>b.Type==3)>1 || buildings.Count(b=>b.Type==28)>1 || buildings.Count(b=>b.Type==10)>1 || buildings.Count(b=>b.Type==11)>1 || buildings.Count(b=>b.Type==12)>1)throw new NotSupportedException("Only individually admitted ordinary construction buildings are supported");
        var hallLevel=buildings.Single(b=>b.Type==1).Level;
        if(!LocalBuildings)
        foreach(var type in _shopConstructionTypes)
            if(!_shopCountLimits[type].TryGetValue("Level_"+hallLevel,out var max) || buildings.Count(b=>b.Type==type)>max.GetInt32())
                throw new NotSupportedException("Original shop-chain building count exceeded");
        var snapshot=new PowerSnapshot(troopPower,ProjectTechniques(db,tx,character),_buildings.Project(buildings).BuildingPower,heroPower);
        _=snapshot.Total;return snapshot;
    }
    // Maximum observed since this local cutover; historical original peak is unknown.
    public void Initialize(IEnumerable<(long Account,long Character)> actors)
    {
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();
        using(var schema=new NpgsqlCommand("""
            CREATE TABLE IF NOT EXISTS native_power_v105_state(
              character_id bigint PRIMARY KEY REFERENCES characters(id),
              account_id bigint NOT NULL REFERENCES accounts(id),
              peak bigint NOT NULL CHECK(peak>=0),
              origin text NOT NULL CHECK(origin='observed-since-local-cutover'),
              revision text NOT NULL,rules_sha256 text NOT NULL CHECK(length(rules_sha256)=64),
              initialized_ms bigint NOT NULL);
            CREATE TABLE IF NOT EXISTS native_power_v105_events(
              id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
              character_id bigint NOT NULL REFERENCES native_power_v105_state(character_id),
              account_id bigint NOT NULL REFERENCES accounts(id),
              job_id bigint UNIQUE REFERENCES native_training_v87_jobs(id),
              kind text NOT NULL CHECK(kind IN ('baseline','training-claim')),
              observed_power bigint NOT NULL CHECK(observed_power>=0),
              old_peak bigint NOT NULL,new_peak bigint NOT NULL CHECK(new_peak>=old_peak AND new_peak>=observed_power),
              revision text NOT NULL,rules_sha256 text NOT NULL,created_ms bigint NOT NULL);
            CREATE TABLE IF NOT EXISTS native_power_v110_hero_events(
              id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
              character_id bigint NOT NULL REFERENCES native_power_v105_state(character_id),
              account_id bigint NOT NULL REFERENCES accounts(id),
              operation_key text NOT NULL,source text NOT NULL CHECK(source='native-xp-consumption'),
              xp_transaction_id bigint NOT NULL REFERENCES native_hero_xp_transactions(id),
              hero_revision bigint NOT NULL,hero_sha256 text NOT NULL,
              observed_power bigint NOT NULL,old_peak bigint NOT NULL,new_peak bigint NOT NULL,
              components jsonb NOT NULL,rule_revision text NOT NULL,rule_sha256 text NOT NULL,
              global_file_sha256 text NOT NULL,catalog_sha256 text NOT NULL,created_ms bigint NOT NULL,
              UNIQUE(character_id,operation_key),UNIQUE(xp_transaction_id),
              CHECK(new_peak>=old_peak AND new_peak>=observed_power));
            CREATE TABLE IF NOT EXISTS native_power_v119_skill_events(
              id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
              character_id bigint NOT NULL REFERENCES native_power_v105_state(character_id),
              account_id bigint NOT NULL REFERENCES accounts(id),
              operation_key text NOT NULL,source text NOT NULL CHECK(source='native-skill-single-candidate-v1'),
              skill_transaction_id bigint NOT NULL REFERENCES native_hero_skill_transactions(id),
              hero_revision bigint NOT NULL,hero_sha256 text NOT NULL,
              observed_power bigint NOT NULL,old_peak bigint NOT NULL,new_peak bigint NOT NULL,
              components jsonb NOT NULL,rule_revision text NOT NULL,rule_sha256 text NOT NULL,
              global_file_sha256 text NOT NULL,catalog_sha256 text NOT NULL,created_ms bigint NOT NULL,
              UNIQUE(character_id,operation_key),UNIQUE(skill_transaction_id),
              CHECK(new_peak>=old_peak AND new_peak>=observed_power));
            CREATE TABLE IF NOT EXISTS native_power_v131_talent_events(
              id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
              character_id bigint NOT NULL REFERENCES native_power_v105_state(character_id),
              account_id bigint NOT NULL REFERENCES accounts(id),operation_key text NOT NULL,
              source text NOT NULL CHECK(source IN ('native-normal-talent-single-v1','native-talent-page-action-v1')),
              allocation_id bigint UNIQUE REFERENCES native_hero_talent_allocations(id),
              page_transaction_id bigint UNIQUE REFERENCES native_talent_page_transactions(id),
              hero_revision bigint NOT NULL,hero_sha256 text NOT NULL,
              observed_power bigint NOT NULL,old_peak bigint NOT NULL,new_peak bigint NOT NULL,
              components jsonb NOT NULL,rule_revision text NOT NULL,rule_sha256 text NOT NULL,
              global_file_sha256 text NOT NULL,catalog_sha256 text NOT NULL,talent_source_sha256 text NOT NULL,
              created_ms bigint NOT NULL,UNIQUE(character_id,operation_key),
              CHECK(new_peak>=old_peak AND new_peak>=observed_power),
              CHECK((source='native-normal-talent-single-v1' AND allocation_id IS NOT NULL AND page_transaction_id IS NULL)
                OR (source='native-talent-page-action-v1' AND allocation_id IS NULL AND page_transaction_id IS NOT NULL)));
            CREATE UNIQUE INDEX IF NOT EXISTS native_power_v105_baseline_once
              ON native_power_v105_events(character_id) WHERE kind='baseline';
            """,db,tx))schema.ExecuteNonQuery();
        if(_techniqueRules is not null)InitializeTechniquePower(db,tx);
        foreach(var actor in actors.OrderBy(a=>a.Character))
        {
            Own(db,tx,actor.Account,actor.Character);var current=Project(db,tx,actor.Character);
            using var insert=new NpgsqlCommand("INSERT INTO native_power_v105_state(character_id,account_id,peak,origin,revision,rules_sha256,initialized_ms) VALUES($1,$2,$3,'observed-since-local-cutover',$4,$5,$6) ON CONFLICT(character_id) DO NOTHING",db,tx);
            var now=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            foreach(var v in new object[]{actor.Character,actor.Account,current.Total,_revision,_rulesHash,now})insert.Parameters.AddWithValue(v);
            if(insert.ExecuteNonQuery()==1)Event(db,tx,actor.Account,actor.Character,null,"baseline",current.Total,0,current.Total,now);
            else if(GetPeak(db,tx,actor.Account,actor.Character)<current.Total)throw new InvalidDataException("Existing peak stale; do not repair silently at restart");
        }
        tx.Commit();
    }
    // Baseline of a character created by own rule new-character-v1, inside its
    // initialization transaction (same projection and origin as Initialize).
    public void ObserveNewCharacter(NpgsqlConnection db,NpgsqlTransaction tx,long account,long character)
    {
        Own(db,tx,account,character);var current=Project(db,tx,character);var now=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        using var insert=new NpgsqlCommand("INSERT INTO native_power_v105_state(character_id,account_id,peak,origin,revision,rules_sha256,initialized_ms) VALUES($1,$2,$3,'observed-since-local-cutover',$4,$5,$6)",db,tx);
        foreach(var v in new object[]{character,account,current.Total,_revision,_rulesHash,now})insert.Parameters.AddWithValue(v);
        if(insert.ExecuteNonQuery()!=1)throw new InvalidDataException("New character power baseline insert failed");
        Event(db,tx,account,character,null,"baseline",current.Total,0,current.Total,now);
    }
    // local-accounts-v1: a playable character that was not configured at startup
    // gets its observed-peak baseline at login. Existing peaks are never changed.
    public bool EnsureBaseline(long account,long character)
    {
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();
        Own(db,tx,account,character);
        using(var exists=new NpgsqlCommand("SELECT EXISTS(SELECT 1 FROM native_power_v105_state WHERE character_id=$1)",db,tx))
        {
            exists.Parameters.AddWithValue(character);
            if(exists.ExecuteScalar() is true){tx.Commit();return false;}
        }
        var current=Project(db,tx,character);var now=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        using var insert=new NpgsqlCommand("INSERT INTO native_power_v105_state(character_id,account_id,peak,origin,revision,rules_sha256,initialized_ms) VALUES($1,$2,$3,'observed-since-local-cutover',$4,$5,$6) ON CONFLICT(character_id) DO NOTHING",db,tx);
        foreach(var v in new object[]{character,account,current.Total,_revision,_rulesHash,now})insert.Parameters.AddWithValue(v);
        var created=insert.ExecuteNonQuery()==1;
        if(created)Event(db,tx,account,character,null,"baseline",current.Total,0,current.Total,now);
        tx.Commit();return created;
    }
    private static void Own(NpgsqlConnection db,NpgsqlTransaction tx,long account,long character)
    {
        using var owner=new NpgsqlCommand("SELECT id FROM characters WHERE id=$1 AND account_id=$2 FOR UPDATE",db,tx);
        owner.Parameters.AddWithValue(character);owner.Parameters.AddWithValue(account);
        if(owner.ExecuteScalar() is not long)throw new UnauthorizedAccessException("Foreign peak requested");
    }
    private static long GetPeak(NpgsqlConnection db,NpgsqlTransaction tx,long account,long character)
    {
        using var q=new NpgsqlCommand("SELECT peak FROM native_power_v105_state WHERE character_id=$1 AND account_id=$2 FOR UPDATE",db,tx);
        q.Parameters.AddWithValue(character);q.Parameters.AddWithValue(account);
        return q.ExecuteScalar() is long value?value:throw new InvalidDataException("Power baseline missing");
    }
    private void Event(NpgsqlConnection db,NpgsqlTransaction tx,long account,long character,long? job,string kind,long power,long oldPeak,long peak,long now)
    {
        using var cmd=new NpgsqlCommand("INSERT INTO native_power_v105_events(character_id,account_id,job_id,kind,observed_power,old_peak,new_peak,revision,rules_sha256,created_ms) VALUES($1,$2,$3,$4,$5,$6,$7,$8,$9,$10)",db,tx);
        cmd.Parameters.AddWithValue(character);cmd.Parameters.AddWithValue(account);
        cmd.Parameters.Add(new NpgsqlParameter{NpgsqlDbType=NpgsqlTypes.NpgsqlDbType.Bigint,Value=job.HasValue?job.Value:DBNull.Value});
        foreach(var v in new object[]{kind,power,oldPeak,peak,_revision,_rulesHash,now})cmd.Parameters.AddWithValue(v);
        if(cmd.ExecuteNonQuery()!=1)throw new InvalidDataException("Peak event insert failed");
    }
    public void ObserveTrainingClaim(NpgsqlConnection db,NpgsqlTransaction tx,long account,long character,long job)
    {
        // Called before the training transaction commits. Roll back the whole
        // stock/job/outbox/peak change if projection or persistence fails.
        Own(db,tx,account,character);var current=Project(db,tx,character);var old=GetPeak(db,tx,account,character);var peak=Math.Max(old,current.Total);
        using var update=new NpgsqlCommand("UPDATE native_power_v105_state SET peak=$3 WHERE character_id=$1 AND account_id=$2",db,tx);
        update.Parameters.AddWithValue(character);update.Parameters.AddWithValue(account);update.Parameters.AddWithValue(peak);
        if(update.ExecuteNonQuery()!=1)throw new InvalidDataException("Owned peak update missing");
        Event(db,tx,account,character,job,"training-claim",current.Total,old,peak,DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    }
    // Local troop jobs live outside native_training_v87_jobs, so no v105 event
    // row (its job_id references that table); only the peak is kept current.
    public void ObserveLocalTroops(NpgsqlConnection db,NpgsqlTransaction tx,long account,long character)
    {
        Own(db,tx,account,character);var current=Project(db,tx,character);var old=GetPeak(db,tx,account,character);
        using var update=new NpgsqlCommand("UPDATE native_power_v105_state SET peak=$3 WHERE character_id=$1 AND account_id=$2",db,tx);
        update.Parameters.AddWithValue(character);update.Parameters.AddWithValue(account);update.Parameters.AddWithValue(Math.Max(old,current.Total));
        if(update.ExecuteNonQuery()!=1)throw new InvalidDataException("Owned peak update missing");
    }
    public void ObserveHeroXp(NpgsqlConnection db,NpgsqlTransaction tx,long account,long character,string key,string source,string revision,string ruleHash)
    {
        if(source!="native-xp-consumption" || revision!=_revision)throw new NotSupportedException("Only admitted original XP mutation is covered by this peak gate");
        Own(db,tx,account,character);
        long xpId,heroRevision;string heroHash;
        using(var cmd=new NpgsqlCommand("SELECT x.id,h.revision,h.result_sha256 FROM native_hero_xp_transactions x JOIN native_hero_operations h USING(character_id,operation_key) WHERE x.character_id=$1 AND x.operation_key=$2 AND x.rule_revision=$3 AND x.rule_checksum=$4 AND h.source=$5",db,tx))
        {
            foreach(var v in new object[]{character,key,revision,ruleHash,source})cmd.Parameters.AddWithValue(v);
            using var r=cmd.ExecuteReader();if(!r.Read())throw new InvalidDataException("Complete owned XP journal required before peak update");
            xpId=r.GetInt64(0);heroRevision=r.GetInt64(1);heroHash=r.GetString(2);
        }
        var current=Project(db,tx,character);var old=GetPeak(db,tx,account,character);var peak=Math.Max(old,current.Total);
        using(var update=new NpgsqlCommand("UPDATE native_power_v105_state SET peak=$3 WHERE character_id=$1 AND account_id=$2",db,tx))
        {
            update.Parameters.AddWithValue(character);update.Parameters.AddWithValue(account);update.Parameters.AddWithValue(peak);
            if(update.ExecuteNonQuery()!=1)throw new InvalidDataException("Owned peak update absent");
        }
        using var insert=new NpgsqlCommand("INSERT INTO native_power_v110_hero_events(character_id,account_id,operation_key,source,xp_transaction_id,hero_revision,hero_sha256,observed_power,old_peak,new_peak,components,rule_revision,rule_sha256,global_file_sha256,catalog_sha256,created_ms) VALUES($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11::jsonb,$12,$13,$14,$15,$16)",db,tx);
        foreach(var v in new object[]{character,account,key,source,xpId,heroRevision,heroHash,current.Total,old,peak,JsonSerializer.Serialize(current),revision,ruleHash,_rulesHash,_catalogHash,DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()})insert.Parameters.AddWithValue(v);
        if(insert.ExecuteNonQuery()!=1)throw new InvalidDataException("Owned XP peak event insert failed");
    }
    public void ObserveHeroSkill(NpgsqlConnection db,NpgsqlTransaction tx,long account,long character,string key,string source,string revision,string ruleHash)
    {
        if(source!="native-skill-single-candidate-v1" || revision!=_revision)throw new NotSupportedException("Only admitted original single-candidate skill mutation is covered by this peak gate");
        Own(db,tx,account,character);
        long xpId,heroRevision;string heroHash;
        using(var cmd=new NpgsqlCommand("SELECT x.id,h.revision,h.result_sha256 FROM native_hero_skill_transactions x JOIN native_hero_operations h USING(character_id,operation_key) WHERE x.character_id=$1 AND x.operation_key=$2 AND x.rule_revision=$3 AND x.rule_checksum=$4 AND h.source=$5",db,tx))
        {
            foreach(var v in new object[]{character,key,revision,ruleHash,source})cmd.Parameters.AddWithValue(v);
            using var r=cmd.ExecuteReader();if(!r.Read())throw new InvalidDataException("Complete owned skill journal required before peak update");
            xpId=r.GetInt64(0);heroRevision=r.GetInt64(1);heroHash=r.GetString(2);
        }
        using(var exact=new NpgsqlCommand("SELECT EXISTS(SELECT 1 FROM native_hero_state WHERE character_id=$1 AND revision=$2 AND message_sha256=$3 AND source=$4)",db,tx))
        {
            foreach(var v in new object[]{character,heroRevision,heroHash,source})exact.Parameters.AddWithValue(v);
            if(exact.ExecuteScalar() is not true)throw new InvalidDataException("Committed skill journal and current hero differ");
        }
        var current=Project(db,tx,character);var old=GetPeak(db,tx,account,character);var peak=Math.Max(old,current.Total);
        using(var update=new NpgsqlCommand("UPDATE native_power_v105_state SET peak=$3 WHERE character_id=$1 AND account_id=$2",db,tx))
        {
            update.Parameters.AddWithValue(character);update.Parameters.AddWithValue(account);update.Parameters.AddWithValue(peak);
            if(update.ExecuteNonQuery()!=1)throw new InvalidDataException("Owned peak update absent");
        }
        using var insert=new NpgsqlCommand("INSERT INTO native_power_v119_skill_events(character_id,account_id,operation_key,source,skill_transaction_id,hero_revision,hero_sha256,observed_power,old_peak,new_peak,components,rule_revision,rule_sha256,global_file_sha256,catalog_sha256,created_ms) VALUES($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11::jsonb,$12,$13,$14,$15,$16)",db,tx);
        foreach(var v in new object[]{character,account,key,source,xpId,heroRevision,heroHash,current.Total,old,peak,JsonSerializer.Serialize(current),revision,ruleHash,_rulesHash,_catalogHash,DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()})insert.Parameters.AddWithValue(v);
        if(insert.ExecuteNonQuery()!=1)throw new InvalidDataException("Owned skill peak event insert failed");
    }
    public void ObserveHeroTalent(NpgsqlConnection db,NpgsqlTransaction tx,long account,long character,string key,string source,string revision,string ruleHash)
    {
        if(source is not ("native-normal-talent-single-v1" or "native-talent-page-action-v1") || revision!=_revision)throw new NotSupportedException("Only admitted normal talent/page mutation is covered by this peak gate");
        Own(db,tx,account,character);
        long xpId,heroRevision;string heroHash;
        var allocation=source=="native-normal-talent-single-v1";
        var table=allocation?"native_hero_talent_allocations":"native_talent_page_transactions";
        using(var cmd=new NpgsqlCommand("SELECT x.id,h.revision,h.result_sha256 FROM "+table+" x JOIN native_hero_operations h USING(character_id,operation_key) WHERE x.character_id=$1 AND x.operation_key=$2 AND x.rule_revision=$3 AND x.rule_checksum=$4 AND h.source=$5",db,tx))
        {
            foreach(var v in new object[]{character,key,revision,ruleHash,source})cmd.Parameters.AddWithValue(v);
            using var r=cmd.ExecuteReader();if(!r.Read())throw new InvalidDataException("Complete owned talent journal required before peak update");
            xpId=r.GetInt64(0);heroRevision=r.GetInt64(1);heroHash=r.GetString(2);
        }
        using(var exact=new NpgsqlCommand("SELECT EXISTS(SELECT 1 FROM native_hero_state WHERE character_id=$1 AND revision=$2 AND message_sha256=$3 AND source=$4)",db,tx))
        {
            foreach(var v in new object[]{character,heroRevision,heroHash,source})exact.Parameters.AddWithValue(v);
            if(exact.ExecuteScalar() is not true)throw new InvalidDataException("Committed talent journal and current hero differ");
        }
        var current=Project(db,tx,character);var old=GetPeak(db,tx,account,character);var peak=Math.Max(old,current.Total);
        using(var update=new NpgsqlCommand("UPDATE native_power_v105_state SET peak=$3 WHERE character_id=$1 AND account_id=$2",db,tx))
        {
            update.Parameters.AddWithValue(character);update.Parameters.AddWithValue(account);update.Parameters.AddWithValue(peak);
            if(update.ExecuteNonQuery()!=1)throw new InvalidDataException("Owned peak update absent");
        }
        using var insert=new NpgsqlCommand("INSERT INTO native_power_v131_talent_events(character_id,account_id,operation_key,source,allocation_id,page_transaction_id,hero_revision,hero_sha256,observed_power,old_peak,new_peak,components,rule_revision,rule_sha256,global_file_sha256,catalog_sha256,talent_source_sha256,created_ms) VALUES($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11,$12::jsonb,$13,$14,$15,$16,$17,$18)",db,tx);
        foreach(var v in new object[]{character,account,key,source})insert.Parameters.AddWithValue(v);
        insert.Parameters.Add(new NpgsqlParameter{NpgsqlDbType=NpgsqlTypes.NpgsqlDbType.Bigint,Value=allocation?xpId:DBNull.Value});
        insert.Parameters.Add(new NpgsqlParameter{NpgsqlDbType=NpgsqlTypes.NpgsqlDbType.Bigint,Value=allocation?DBNull.Value:xpId});
        foreach(var v in new object[]{heroRevision,heroHash,current.Total,old,peak,JsonSerializer.Serialize(current),revision,ruleHash,_rulesHash,_catalogHash,_talents.SourceSha256,DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()})insert.Parameters.AddWithValue(v);
        if(insert.ExecuteNonQuery()!=1)throw new InvalidDataException("Owned talent peak event insert failed");
    }
    public void Dispose()=>_data.Dispose();
}

public sealed record PreparedPowerReply(byte[] Bytes,PowerSnapshot? Snapshot);
public sealed class NativePowerWire(VersionedProtocolAdapter protocol,NativePowerStore store)
{
    public PreparedPowerReply Prepare(byte[] bytes,INativeGameStore? actor,PowerSnapshot? previous,bool playing)
    {
        if(actor is not PostgresNativeGameStore || !long.TryParse(actor.AppUid,out var account) || actor.PlayerId<=1_000_000)
            return new(bytes,null);
        // A role awaiting its civilization has no city or power baseline yet;
        // its LoginAck keeps the dispatcher's explicit zero power.
        if(actor is PostgresNativeGameStore {Profile.AwaitingCivilization:true})return new(bytes,null);
        if(!playing)
        {
            var cursor=0;var login=false;
            while(cursor<bytes.Length)
            {
                if(!protocol.TryDecodeFrame(bytes.AsSpan(cursor),out var f,out var size) || size<=0)throw new InvalidDataException("Incomplete pre-game response");
                login|=f?.ApiName=="ApiLoginAck";cursor+=size;
            }
            if(!login)return new(bytes,null);
        }
        var value=store.Read(account,actor.PlayerId-1_000_000);
        using var output=new MemoryStream();var offset=0;var mapEntry=false;
        while(offset<bytes.Length)
        {
            if(!protocol.TryDecodeFrame(bytes.AsSpan(offset),out var frame,out var consumed) || frame is null || consumed<=0)
                throw new InvalidDataException("Incomplete power response stream");
            var original=bytes.AsSpan(offset,consumed);var replacement=original.ToArray();
            if(frame.ApiName is "ApiLoginAck" or "ApiPlayerInfoAck")
            {
                var fields=frame.Fields?.ToDictionary(p=>p.Key,p=>p.Value)??throw new InvalidDataException("Missing native power reply fields");
                // No unknown fields can be lost when replacing this exact reply.
                if(!protocol.Frame(frame.ApiName,fields).AsSpan().SequenceEqual(original))throw new InvalidDataException("Native power response did not roundtrip exactly");
                if(frame.ApiName=="ApiLoginAck")fields["Power"]=value.Total;
                else if(fields.GetValueOrDefault("Player") is Dictionary<string,object?> player && Convert.ToInt64(player.GetValueOrDefault("PlayerId"))==actor.PlayerId)
                {
                    player=new(player);player["Power"]=value.Total;fields["Player"]=player;
                    fields["Power"]=new Dictionary<string,object?>{["TroopPower"]=value.TroopPower,["TechniquePower"]=value.TechniquePower,["BuildingPower"]=value.BuildingPower,["HeroPower"]=value.HeroPower};
                    if(fields.GetValueOrDefault("Fight") is not Dictionary<string,object?> fight)throw new InvalidDataException("Native fight reply missing");
                    fight=new(fight);fight["PowerPeak"]=value.Peak;fields["Fight"]=fight;
                }
                replacement=protocol.Frame(frame.ApiName,fields);
            }
            if(frame.ApiName=="ApiEnterWorldMapAck")mapEntry=true;
            output.Write(replacement);offset+=consumed;
        }
        if(previous!=value)
        {
            var fields=new Dictionary<string,object?>{["Power"]=value.Total};
            if(previous is not null && previous.BuildingPower==value.BuildingPower && previous.HeroPower==value.HeroPower && previous.TechniquePower==value.TechniquePower)
            {
                fields["PowerChangeSource"]=4;fields["PowerChangeValue"]=checked(value.TroopPower-previous.TroopPower);
            }
            else if(previous is not null && previous.BuildingPower==value.BuildingPower && previous.TroopPower==value.TroopPower && previous.TechniquePower==value.TechniquePower)
            {
                fields["PowerChangeSource"]=3;fields["PowerChangeValue"]=checked(value.HeroPower-previous.HeroPower);
            }
            else if(previous is not null && previous.TroopPower==value.TroopPower && previous.HeroPower==value.HeroPower && previous.TechniquePower==value.TechniquePower)
            {
                fields["PowerChangeSource"]=1;fields["PowerChangeValue"]=checked(value.BuildingPower-previous.BuildingPower);
            }
            else if(previous is not null && previous.TroopPower==value.TroopPower && previous.HeroPower==value.HeroPower && previous.BuildingPower==value.BuildingPower)
            {
                // Original PlayerPowerChangeTechnique=2.
                fields["PowerChangeSource"]=2;fields["PowerChangeValue"]=checked(value.TechniquePower-previous.TechniquePower);
            }
            output.Write(protocol.Frame("ApiPlayerPowerNtf",fields));
        }
        if(previous!=value || mapEntry)
            output.Write(protocol.Frame("ApiCastlePowerStatNtf",new Dictionary<string,object?>{["CharId"]=actor.PlayerId,["Power"]=value.Total}));
        return new(output.ToArray(),value);
    }
}
