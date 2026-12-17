using Rok.NormalQuestsV378;
using Rok.HospitalUpgradeV264;
using Rok.CityUpgradeV286;
using Rok.CityUpgradeV294;
using Rok.ResourceBuildingsV346;
using Rok.ResourceBuildingsV347;
using Rok.HospitalUpgradeV271;
using Rok.ConstructionV231;
using Rok.ConstructionV240;
using Rok.PowerV131;
using Rok.TrainingV105;
using Rok.TrainingWireV105;
using Rok.RegularWorldV83;
using Rok.LocalControlV79;
using System.Net;
using Rok.ProtocolInputs;
using System.Text.RegularExpressions;

if (args is ["--local-web", var webRoot, var stateRoot, var webPort])
{
    await LocalWeb.Run(webRoot, stateRoot, int.Parse(webPort));
    return;
}

if(args.Length==1 && args[0]=="--local-chat-media-check")
{
    await LocalChatMediaComponentChecks.Run();return;
}

// Each store owns its own Npgsql pool; with the default 300 s idle lifetime one host with two clients kept ~50 idle
// PostgreSQL connections (server limit 100), so a parallel host or check hit 53300 "too many clients". Idle
// connections are now released after 10 s unless the connection string sets its own lifetime.
if(Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION") is { Length: >0 } pgConnection &&
   !pgConnection.Contains("Idle Lifetime",StringComparison.OrdinalIgnoreCase))
{
    var pool=new Npgsql.NpgsqlConnectionStringBuilder(pgConnection){ConnectionIdleLifetime=10,ConnectionPruningInterval=5};
    Environment.SetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION",pool.ConnectionString);
}

if(args.Length==8 && args[0]=="--recovery-training-cancel-check")
{
    TrainingComponentChecks.ValidateRecoveryTarget(args[7]);
    var input=VerifiedNativeProtocolInput.Load(args[1],args[2],args[3]);
    var original=new RecoveredNativeRules(VerifiedNativeRuleInput.Load(input,args[3],args[4],args[5],args[6]));
    var policy=NativeTrainingCancellationPolicy.LoadOriginal(
        Environment.GetEnvironmentVariable("ROK_TRAINING_CANCEL_LUA_ARCHIVE")??throw new InvalidDataException("Explicit original cancellation Lua archive required."),
        Environment.GetEnvironmentVariable("ROK_TRAINING_CANCEL_COMMON_ARCHIVE")??throw new InvalidDataException("Explicit original cancellation common archive required."),args[1]);
    Environment.SetEnvironmentVariable("ROK_PROTOCOL_SCHEMA_PATH",input.SchemaPath);
    TrainingCancellationComponentChecks.Run(input,original,args[7],policy);
    return;
}

if(args.Length>0 && args[0] is "--recovery-training-check" or "--recovery-siege-check" or "--recovery-city-check" or "--recovery-speedup-check" or "--recovery-speedup-fixture" or "--recovery-commander-check" or "--recovery-commander-fixture")
{
    if(args.Length!=8)throw new ArgumentException("Recovery training check requires schema, observation, client, catalogue, base rules, feature rules and disposable clone receipt");
    TrainingComponentChecks.ValidateRecoveryTarget(args[7],args[0]=="--recovery-siege-check"?"siege-component":args[0]=="--recovery-city-check"?"city-component":args[0]=="--recovery-speedup-check"?"speedup-component":args[0] is "--recovery-speedup-fixture" or "--recovery-commander-check" or "--recovery-commander-fixture"?"native-feature":"training-component");
    var input=VerifiedNativeProtocolInput.Load(args[1],args[2],args[3]);
    var original=new RecoveredNativeRules(VerifiedNativeRuleInput.Load(input,args[3],args[4],args[5],args[6]));
    var priorSchema=Environment.GetEnvironmentVariable("ROK_PROTOCOL_SCHEMA_PATH");
    try
    {
        Environment.SetEnvironmentVariable("ROK_PROTOCOL_SCHEMA_PATH",input.SchemaPath);
        if(args[0]=="--recovery-siege-check")StableComponentChecks.RunSiege(args[5],args[6],input,original);
        else if(args[0]=="--recovery-city-check")CityUpgradeComponentChecks.RunRecovered(args[5],args[6],input,original);
        else if(args[0]=="--recovery-speedup-fixture")BuildingSpeedupComponentChecks.PrepareNative(input,original);
        else if(args[0]=="--recovery-speedup-check")BuildingSpeedupComponentChecks.Run(args[5],args[6],input,original);
        else if(args[0]=="--recovery-commander-check")LocalCommanderComponentChecks.Run(input,original,args[6]);
        else if(args[0]=="--recovery-commander-fixture")LocalCommanderComponentChecks.PrepareNative(input,original,args[6]);
        else TrainingComponentChecks.Run(args[5],args[6],args[4],input,original);
    }
    finally{Environment.SetEnvironmentVariable("ROK_PROTOCOL_SCHEMA_PATH",priorSchema);}
    return;
}
if(args.Length==8 && args[0]=="--local-shop-check")
{
    // Fake payment + seckill component checks on a disposable native-feature clone.
    TrainingComponentChecks.ValidateRecoveryTarget(args[7],"native-feature");
    var input=VerifiedNativeProtocolInput.Load(args[1],args[2],args[3]);
    var original=new RecoveredNativeRules(VerifiedNativeRuleInput.Load(input,args[3],args[4],args[5],args[6]),
        Environment.GetEnvironmentVariable("ROK_ORDINARY_MILITARY_UPGRADE_RULES") is string military?File.ReadAllBytes(military):null);
    Environment.SetEnvironmentVariable("ROK_PROTOCOL_SCHEMA_PATH",input.SchemaPath);
    LocalShopComponentChecks.Run(args[5],args[6],input,original);
    return;
}
if(args.Length==8 && args[0]=="--local-speedup-check")
{
    // local-speedup-v1 component checks on a disposable native-feature clone.
    TrainingComponentChecks.ValidateRecoveryTarget(args[7],"native-feature");
    var input=VerifiedNativeProtocolInput.Load(args[1],args[2],args[3]);
    var original=new RecoveredNativeRules(VerifiedNativeRuleInput.Load(input,args[3],args[4],args[5],args[6]),
        Environment.GetEnvironmentVariable("ROK_ORDINARY_MILITARY_UPGRADE_RULES") is string military?File.ReadAllBytes(military):null);
    Environment.SetEnvironmentVariable("ROK_PROTOCOL_SCHEMA_PATH",input.SchemaPath);
    LocalSpeedupComponentChecks.Run(args[5],args[6],args[4],input,original);
    return;
}
if(args.Length==8 && args[0]=="--local-inventory-verify-check")
{
    // Health check of every character's inventory proof and city delivery on a disposable clone.
    TrainingComponentChecks.ValidateRecoveryTarget(args[7],"native-feature");
    var input=VerifiedNativeProtocolInput.Load(args[1],args[2],args[3]);
    var original=new RecoveredNativeRules(VerifiedNativeRuleInput.Load(input,args[3],args[4],args[5],args[6]),
        Environment.GetEnvironmentVariable("ROK_ORDINARY_MILITARY_UPGRADE_RULES") is string military?File.ReadAllBytes(military):null);
    Environment.SetEnvironmentVariable("ROK_PROTOCOL_SCHEMA_PATH",input.SchemaPath);
    LocalSpeedupComponentChecks.VerifyAll(input,original);
    return;
}
if(args.Length==8 && args[0]=="--local-vip-shop-check")
{
    // local-item-shop-v1 + local-vip-shop-v1 component checks on a disposable native-feature clone.
    TrainingComponentChecks.ValidateRecoveryTarget(args[7],"native-feature");
    var input=VerifiedNativeProtocolInput.Load(args[1],args[2],args[3]);
    var original=new RecoveredNativeRules(VerifiedNativeRuleInput.Load(input,args[3],args[4],args[5],args[6]),
        Environment.GetEnvironmentVariable("ROK_ORDINARY_MILITARY_UPGRADE_RULES") is string military?File.ReadAllBytes(military):null);
    Environment.SetEnvironmentVariable("ROK_PROTOCOL_SCHEMA_PATH",input.SchemaPath);
    LocalVipShopComponentChecks.Run(args[5],args[6],input,original);
    return;
}
if(args.Length==8 && args[0]=="--local-buildings-check")
{
    // local-game-v1 new-building admission (all types, Hall 2/10, wire 201) on a disposable native-feature clone.
    TrainingComponentChecks.ValidateRecoveryTarget(args[7],"native-feature");
    var input=VerifiedNativeProtocolInput.Load(args[1],args[2],args[3]);
    var original=new RecoveredNativeRules(VerifiedNativeRuleInput.Load(input,args[3],args[4],args[5],args[6]),
        Environment.GetEnvironmentVariable("ROK_ORDINARY_MILITARY_UPGRADE_RULES") is string military?File.ReadAllBytes(military):null);
    Environment.SetEnvironmentVariable("ROK_PROTOCOL_SCHEMA_PATH",input.SchemaPath);
    LocalBuildingAdmissionChecks.Run(args[5],input,original);
    return;
}
if(args.Length==8 && args[0]=="--local-building-items-check")
{
    // local-building-items-v1 item-cost upgrades (Castle, City Hall 25, Quarry 25) on a disposable copy of a hall25 fixture clone.
    TrainingComponentChecks.ValidateRecoveryTarget(args[7],"native-feature");
    var input=VerifiedNativeProtocolInput.Load(args[1],args[2],args[3]);
    var original=new RecoveredNativeRules(VerifiedNativeRuleInput.Load(input,args[3],args[4],args[5],args[6]),
        Environment.GetEnvironmentVariable("ROK_ORDINARY_MILITARY_UPGRADE_RULES") is string military?File.ReadAllBytes(military):null);
    Environment.SetEnvironmentVariable("ROK_PROTOCOL_SCHEMA_PATH",input.SchemaPath);
    LocalBuildingItemComponentChecks.Run(args[5],args[6],input,original);
    return;
}
if(args.Length==8 && args[0]=="--local-formation-check")
{
    // local-hero-kvk-v1 / local-formation-v1 on a disposable copy of a hall25 -FixtureUpgradeItems clone (Formation 46 level 2).
    TrainingComponentChecks.ValidateRecoveryTarget(args[7],"native-feature");
    var input=VerifiedNativeProtocolInput.Load(args[1],args[2],args[3]);
    var original=new RecoveredNativeRules(VerifiedNativeRuleInput.Load(input,args[3],args[4],args[5],args[6]),
        Environment.GetEnvironmentVariable("ROK_ORDINARY_MILITARY_UPGRADE_RULES") is string military?File.ReadAllBytes(military):null);
    Environment.SetEnvironmentVariable("ROK_PROTOCOL_SCHEMA_PATH",input.SchemaPath);
    LocalFormationComponentChecks.Run(input,original,args[6],input.SchemaPath);
    return;
}
if(args.Length==8 && args[0]=="--local-warbook-check")
{
    // local-warbooks-v1 / local-formation-combat-v1 / local-hero-travel-v1 on a disposable copy of a hall25
    // -FixtureUpgradeItems (-FixtureWarBooks) clone.
    TrainingComponentChecks.ValidateRecoveryTarget(args[7],"native-feature");
    var input=VerifiedNativeProtocolInput.Load(args[1],args[2],args[3]);
    var original=new RecoveredNativeRules(VerifiedNativeRuleInput.Load(input,args[3],args[4],args[5],args[6]),
        Environment.GetEnvironmentVariable("ROK_ORDINARY_MILITARY_UPGRADE_RULES") is string military?File.ReadAllBytes(military):null);
    Environment.SetEnvironmentVariable("ROK_PROTOCOL_SCHEMA_PATH",input.SchemaPath);
    LocalWarBookComponentChecks.Run(input,original,args[6],input.SchemaPath);
    return;
}
if(args.Length==8 && args[0]=="--local-dispatch-check")
{
    // local-formation-dispatch-v1 on a disposable copy of a hall25 -FixtureUpgradeItems -FixtureWarBooks -FixtureDispatch clone.
    TrainingComponentChecks.ValidateRecoveryTarget(args[7],"native-feature");
    var input=VerifiedNativeProtocolInput.Load(args[1],args[2],args[3]);
    var original=new RecoveredNativeRules(VerifiedNativeRuleInput.Load(input,args[3],args[4],args[5],args[6]),
        Environment.GetEnvironmentVariable("ROK_ORDINARY_MILITARY_UPGRADE_RULES") is string military?File.ReadAllBytes(military):null);
    Environment.SetEnvironmentVariable("ROK_PROTOCOL_SCHEMA_PATH",input.SchemaPath);
    LocalFormationDispatchComponentChecks.Run(input,original,args[6],input.SchemaPath);
    return;
}
if(args.Length==9 && args[0]=="--recovery-rules-check")
{
    StableComponentChecks.RunRecovered(args[1],args[2],args[3],args[4],args[5],args[6],args[7],args[8]);
    return;
}
if(args.Length==2 && args[0]=="--server-control-component-test")
{
    ServerControlComponentChecks.Run(args[1]);
    return;
}
if(args.Length==3 && args[0]=="--sdk-restart-component-test")
{
    // local-sdk-restart-v1: phase issue|verify in two processes on an owned clone (scripts/Test-SdkRestart.ps1).
    LocalSdkRestartComponentChecks.Run(args[1],args[2]);
    return;
}
if(args.Length==4 && args[0]=="--chf-text-fix-component-test")
{
    // local-chf-text-v1: test rules (chfTextFix enabled), /get/urls fixture, shipped rules (scripts/Test-ChfTextFix.ps1).
    LocalChfTextFixComponentChecks.Run(args[1],args[2],args[3]);
    return;
}
if(args.Length is 2 or 3 && args[0]=="--sdk-services-component-test")
{
    LocalSdkSideServicesComponentChecks.Run(args[1],args.Length==3?args[2]:null);
    return;
}
if(args.Length==3 && args[0]=="--resource-production-component-test")
{
    LocalResourceProductionComponentChecks.Run(args[1],args[2]);
    return;
}
if(args.Length==4 && args[0]=="--training-component-test")
{
    TrainingComponentChecks.Run(args[1],args[2],args[3]);
    return;
}
if(args.Length==4 && args[0]=="--upgrade-component-test")
{
    CityUpgradeComponentChecks.RunNext(args[1],args[2],args[3]);
    return;
}
if(args.Length==4 && args[0]=="--stable-component-test")
{
    StableComponentChecks.Run(args[1],args[2],args[3]);
    return;
}
if(args.Length==4 && args[0]=="--city-upgrade-component-test")
{
    CityUpgradeComponentChecks.Run(args[1],args[2],args[3]);
    return;
}
if (args.Length == 3 && args[0] == "--geometry-component-test")
{
    ScoutFogProbeWire.ComponentTest(args[1], args[2]);
    return;
}
if (args.Length == 2 && args[0] == "--fog-fixture-install")
{
    ScoutFogProbeWire.InstallDiagnosticFixture(args[1]);
    return;
}
if (args.Length == 2 && args[0] == "--fog-durable-component-test")
{
    ScoutFogProbeWire.DurableComponentTest(args[1]);
    return;
}
if(args.FirstOrDefault()=="--recovery-research-check")
{
    if(args.Length!=9)throw new ArgumentException("Research check requires explicit original inputs and isolated receipt");
    using var receipt=System.Text.Json.JsonDocument.Parse(File.ReadAllBytes(args[8]));
    var state=receipt.RootElement;
    if(state.GetProperty("purpose").GetString()!="city-component" || !state.GetProperty("cloneVerified").GetBoolean() ||
       state.GetProperty("parentDatabase").GetString()==state.GetProperty("database").GetString())
        throw new InvalidDataException("Verified isolated city-component clone required");
    var connection=new Npgsql.NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION"));
    if(connection.Database!=state.GetProperty("database").GetString())throw new InvalidDataException("Component receipt differs from database");
    Environment.SetEnvironmentVariable("ROK_LANDING_ROOT",Path.GetFullPath(args[1]));
    Environment.SetEnvironmentVariable("ROK_RETAINED_TEST_ROOT",Path.GetFullPath(args[2]));
    Environment.SetEnvironmentVariable("ROK_RECOVERY_RULE_EXTENSIONS",Path.GetFullPath(args[7]));
    Environment.SetEnvironmentVariable("ROK_BUILDING_RULES_PATH",Path.GetFullPath(args[6]));
    Environment.SetEnvironmentVariable("ROK_GAME_RULES_PATH",Path.GetFullPath(args[5]));
    Environment.SetEnvironmentVariable("ROK_NATIVE_HERO_CATALOG_PATH",Path.Combine(args[1],"data/native-power-catalog-20260927/tables.json"));
    var input=VerifiedNativeProtocolInput.Load(args[3],args[4],Path.Combine(args[2],"Rise of Kingdoms Game"));
    var rules=new RecoveredNativeRules(VerifiedNativeRuleInput.Load(input,Path.Combine(args[2],"Rise of Kingdoms Game"),
        Path.Combine(args[1],"data/native-inventory/1.1.12.20/catalogue.json"),args[5],args[6]));
    TechniqueResearchComponentChecks.Run(input,rules);return;
}
if(args.FirstOrDefault()=="--local-research-check")
{
    LocalResearchComponentChecks.Run(args);return;
}
if(args.Length==2 && args[0] is "--local-equipment-check" or "--local-equipment-fixture")
{
    // Own rule local-equipment-v1: DB component checks / explicit test allocation on a disposable clone.
    LocalEquipmentComponentChecks.Run(args[1],args[0]=="--local-equipment-fixture");
    return;
}
if(args.Length==2 && args[0]=="--local-troops-check")
{
    LocalTroopComponentChecks.Run(args[1]);
    return;
}
if(args.Length==2 && args[0]=="--local-troop-tiers-check")
{
    // T1-T5 of all four types, promotion collect/cancel on a disposable copy of a -FixtureResearch t5 clone.
    LocalTroopTierComponentChecks.Run(args[1]);
    return;
}
if(args.Length==5 && args[0]=="--mail-component-test")
{
    // receipt, schema, catalogue, local game rules; writes only the receipt's disposable clone.
    LocalMailComponentChecks.Run(args[1],args[2],args[3],args[4]);
    return;
}
if(args.Length==5 && args[0]=="--events-component-test")
{
    // receipt, schema, catalogue, local game rules; writes only the receipt's disposable clone.
    LocalEventComponentChecks.Run(args[1],args[2],args[3],args[4]);
    return;
}
if(args.Length==8 && args[0]=="--recovery-mail-check")
{
    TrainingComponentChecks.ValidateRecoveryTarget(args[7],"native-feature");
    var input=VerifiedNativeProtocolInput.Load(args[1],args[2],args[3]);
    var original=new RecoveredNativeRules(VerifiedNativeRuleInput.Load(input,args[3],args[4],args[5],args[6]));
    Environment.SetEnvironmentVariable("ROK_PROTOCOL_SCHEMA_PATH",input.SchemaPath);
    LocalMailComponentChecks.RunInventory(input,original,args[4]);
    return;
}
if(args.Length==4 && args[0]=="--progress-component-test")
{
    // receipt, schema, catalogue; writes only the receipt's disposable clone (ROK_LOCAL_GAME_RULES required).
    LocalProgressComponentChecks.Run(args[1],args[2],args[3]);
    return;
}
if(args.Length==8 && args[0]=="--recovery-progress-check")
{
    TrainingComponentChecks.ValidateRecoveryTarget(args[7],"native-feature");
    var input=VerifiedNativeProtocolInput.Load(args[1],args[2],args[3]);
    var original=new RecoveredNativeRules(VerifiedNativeRuleInput.Load(input,args[3],args[4],args[5],args[6]));
    Environment.SetEnvironmentVariable("ROK_PROTOCOL_SCHEMA_PATH",input.SchemaPath);
    LocalProgressComponentChecks.RunInventory(input,original,args[4]);
    return;
}
if(args.Length==8 && args[0]=="--recovery-world-relocation-check")
{
    TrainingComponentChecks.ValidateRecoveryTarget(args[7],"native-feature");
    var input=VerifiedNativeProtocolInput.Load(args[1],args[2],args[3]);
    var original=new RecoveredNativeRules(VerifiedNativeRuleInput.Load(input,args[3],args[4],args[5],args[6]));
    Environment.SetEnvironmentVariable("ROK_PROTOCOL_SCHEMA_PATH",input.SchemaPath);
    WorldMapComponentChecks.RunItemRelocation(input,original,Environment.GetEnvironmentVariable("ROK_LOCAL_GAME_RULES")??throw new InvalidDataException("ROK_LOCAL_GAME_RULES required"));
    return;
}
if(args.Length>=2 && args[0] is "--local-hospital-check" or "--local-hospital-fixture")
{
    // Own rule local-hospital-v1: DB component checks or the explicit test fixture (disposable clone only).
    LocalHospitalComponentChecks.Run(args);
    return;
}
if(args.Length==2 && args[0]=="--world-terrain-component-test")
{
    // local-world-terrain-v2: terrain mask, placement/teleport rejection, nearest free spot, repair (scripts/Test-WorldTerrain.ps1).
    WorldTerrainComponentChecks.Run(args[1]);
    return;
}
if(args.Length==3 && args[0]=="--world-map-component-test")
{
    WorldMapComponentChecks.Run(args[1],args[2]);
    return;
}
if(args.FirstOrDefault()=="--local-quests-check")
{
    LocalQuestComponentChecks.Run(args);return;
}
if(args.FirstOrDefault()=="--accounts-gateway-check")
{
    Environment.ExitCode=AccountGatewayChecks.Run(args);return;
}
if(args.Length==4 && args[0]=="--local-lgim-check")
{
    await LocalLgimComponentChecks.Run(args[1],args[2],args[3]);return;
}
if(args.Length==3 && args[0]=="--local-alliance-check")
{
    LocalAllianceComponentChecks.Run(args[1],args[2]);return;
}
if(args.Length==3 && args[0]=="--local-alliance-mp-check")
{
    // catalogue, schema; two online sessions (characters 1 and 2) on the owned multiplayer fixture clone.
    LocalAllianceMultiplayerChecks.Run(args[1],args[2]);return;
}
if(args.Length==3 && args[0]=="--local-alliance-ext-check")
{
    // catalogue, schema; local-alliance-ext-v1 + LGIM member notices on the owned clone (no inventory).
    LocalAllianceExtComponentChecks.Run(args[1],args[2]);return;
}
if(args.Length==3 && args[0]=="--local-alliance-social-check")
{
    // catalogue, schema; local-alliance-v3 (marks, shop, social panels) on the owned clone (no inventory).
    LocalAllianceSocialChecks.Run(args[1],args[2]);return;
}
if(args.Length==8 && args[0]=="--recovery-alliance-social-check")
{
    // local-alliance-v3 shop purchase/recycling through the inventory continuation.
    TrainingComponentChecks.ValidateRecoveryTarget(args[7],"native-feature");
    var input=VerifiedNativeProtocolInput.Load(args[1],args[2],args[3]);
    var original=new RecoveredNativeRules(VerifiedNativeRuleInput.Load(input,args[3],args[4],args[5],args[6]));
    Environment.SetEnvironmentVariable("ROK_PROTOCOL_SCHEMA_PATH",input.SchemaPath);
    LocalAllianceSocialChecks.RunInventory(input,original);
    return;
}
if(args.Length==8 && args[0]=="--recovery-alliance-ext-check")
{
    // Gift contents through the inventory continuation, real fake-payment purchase, LocalBuffs.
    TrainingComponentChecks.ValidateRecoveryTarget(args[7],"native-feature");
    var input=VerifiedNativeProtocolInput.Load(args[1],args[2],args[3]);
    var original=new RecoveredNativeRules(VerifiedNativeRuleInput.Load(input,args[3],args[4],args[5],args[6]));
    Environment.SetEnvironmentVariable("ROK_PROTOCOL_SCHEMA_PATH",input.SchemaPath);
    LocalAllianceExtComponentChecks.RunInventory(input,original,args[4]);
    return;
}
if(args.Length==4 && args[0]=="--march-component-test")
{
    // schema, local game rules, original catalogue; writes only an owned disposable clone.
    LocalMarchComponentChecks.Run(args[1],args[2],args[3]);
    return;
}
if(args.Length==2 && args[0]=="--item-use-component-test")
{
    // local-item-use-v1: clone receipt; writes only the receipt's disposable clone (scripts/Test-LocalItemUse.ps1).
    LocalItemUseComponentChecks.Run(args[1]);
    return;
}
if(args.Length is 2 or 3 && args[0]=="--arena-lyceum-component-test")
{
    // feature/arena-lyceum: local-arena-v1 (Sunset Canyon) and local-lyceum-v1 (Lyceum of Wisdom); writes only the receipt's
    // disposable clone (scripts/Test-LocalArenaLyceum.ps1; optional third argument: seed one defence for that character).
    LocalArenaLyceumComponentChecks.Run(args[1],args.Length==3?long.Parse(args[2],System.Globalization.CultureInfo.InvariantCulture):0);
    return;
}
if(args.Length==2 && args[0]=="--shop-items2-component-test")
{
    // feature/shop-items-2: local-shop-extras-v1, local-item-use-v2, local-wall-commander-v1; writes only the receipt's disposable clone
    // (scripts/Test-LocalShopItems2.ps1).
    LocalShopItems2ComponentChecks.Run(args[1]);
    return;
}
if(args.Length==2 && args[0]=="--buff-skin-component-test")
{
    // local-item-buffs-v1, local-city-skins-v1, local-world-clock-v1: clone receipt; writes only the receipt's disposable clone
    // (scripts/Test-LocalBuffSkins.ps1).
    LocalBuffSkinComponentChecks.Run(args[1]);
    return;
}
if(args.Length==2 && args[0]=="--avatar-component-test")
{
    // local-avatars-v1: clone receipt; writes only the receipt's disposable clone (scripts/Test-LocalAvatars.ps1).
    LocalAvatarComponentChecks.Run(args[1]);
    return;
}
if(args.Length==2 && args[0]=="--combat-component-test")
{
    // local-combat-v1: clone receipt; writes only the receipt's disposable clone (scripts/Test-LocalCombat.ps1).
    LocalCombatComponentChecks.Run(args[1]);
    return;
}
if(args.Length==2 && args[0]=="--combat-skills-component-test")
{
    // local-combat-skills-v1: clone receipt; writes only the receipt's disposable clone (scripts/Test-LocalCombatSkills.ps1).
    LocalCombatSkillsComponentChecks.Run(args[1]);
    return;
}
if(args.Length==7 && args[0]=="--combat-bonus-ab")
{
    // local-formation-combat-v1 A/B client-test preparation: clone receipt, unit id, count, barbarian level, commander, sweep max;
    // writes only the receipt's disposable clone (scripts/Test-LocalCombatBonusAb.ps1).
    LocalCombatBonusAbCheck.Run(args[1],int.Parse(args[2],System.Globalization.CultureInfo.InvariantCulture),long.Parse(args[3],System.Globalization.CultureInfo.InvariantCulture),
        int.Parse(args[4],System.Globalization.CultureInfo.InvariantCulture),int.Parse(args[5],System.Globalization.CultureInfo.InvariantCulture),
        int.Parse(args[6],System.Globalization.CultureInfo.InvariantCulture));
    return;
}
if(args.Length==3 && args[0]=="--client-values-component-test")
{
    // local-client-values-v1 / local-foreign-city-v1: clone receipt, schema (scripts/Test-LocalClientValues.ps1).
    LocalClientValueComponentChecks.Run(args[1],args[2]);
    return;
}
if(args.Length==4 && args[0]=="--ceroli-component-test")
{
    // local-ceroli-v1: clone receipt, schema, catalogue (scripts/Test-LocalCeroli.ps1).
    LocalCeroliComponentChecks.Run(args[1],args[2],args[3]);
    return;
}
if(args.Length==4 && args[0]=="--expedition-component-test")
{
    // local-instances-v1 / local-expedition-v1: clone receipt, schema, catalogue (scripts/Test-LocalExpedition.ps1).
    LocalExpeditionComponentChecks.Run(args[1],args[2],args[3]);
    return;
}
if(args.Length==4 && args[0]=="--ark-component-test")
{
    // local-ark-v1: clone receipt, schema, catalogue (scripts/Test-LocalArk.ps1).
    LocalArkComponentChecks.Run(args[1],args[2],args[3]);
    return;
}
if(args.Length==4 && args[0]=="--ark-fixture")
{
    // local-ark-v1 client-test fixture: clone receipt, catalogue, one|two (scripts/Test-LocalArk.ps1 -Fixture).
    LocalArkComponentChecks.Fixture(args[1],args[2],args[3]);
    return;
}
if(args.Length==4 && args[0]=="--rankings-component-test")
{
    // local-rankings-v1: clone receipt, catalogue, schema (scripts/Test-LocalRankings.ps1).
    LocalRankingComponentChecks.Run(args[1],args[2],args[3]);
    return;
}
if(args.Length==3 && args[0]=="--idle-requests-component-test")
{
    // local-idle-requests-v1: clone receipt, schema (scripts/Test-LocalIdleRequests.ps1).
    LocalIdleRequestComponentChecks.Run(args[1],args[2]);
    return;
}
if(args.Length==3 && args[0]=="--share-component-test")
{
    // local-share-v1: clone receipt, schema; writes only local_share_snapshots of the receipt's disposable clone (scripts/Test-LocalShare.ps1).
    LocalShareComponentChecks.Run(args[1],args[2]);
    return;
}
if(args.Length==3 && args[0]=="--city-design-component-test")
{
    // local-city-design-v1: clone receipt, schema; writes only the local_city_design_* and local_share_snapshots tables of the
    // receipt's disposable clone (scripts/Test-LocalCityDesign.ps1).
    LocalCityDesignComponentChecks.Run(args[1],args[2]);
    return;
}
if(args.Length==3 && args[0]=="--emoji-component-test")
{
    // local-emoji-v1: clone receipt, schema; rules from ROK_LOCAL_GAME_RULES (scripts/Test-LocalEmoji.ps1).
    LocalEmojiComponentChecks.Run(args[1],args[2],Environment.GetEnvironmentVariable("ROK_LOCAL_GAME_RULES")??throw new InvalidDataException("ROK_LOCAL_GAME_RULES required"));
    return;
}
if(args.Length==2 && args[0]=="--pvp-component-test")
{
    // local-pvp-v1: clone receipt; writes only the receipt's disposable clone (scripts/Test-LocalPvp.ps1).
    LocalPvpComponentChecks.Run(args[1]);
    return;
}
if(args.Length==2 && args[0]=="--pvp-details-component-test")
{
    // local-pvp-v2 (feature/pvp-details): clone receipt; writes only the receipt's disposable clone (scripts/Test-LocalPvpDetails.ps1).
    LocalPvpComponentChecks.RunDetails(args[1]);
    return;
}
if(args.Length==2 && args[0]=="--pvp-plunder-fixture-check")
{
    // -FixturePvp plunder: the exact two-client flow on a disposable copy of the fixture clone (scripts/Test-PvpPlunderFixture.ps1).
    LocalPvpComponentChecks.RunPlunderFixture(args[1]);
    return;
}
if(args.Length==2 && args[0]=="--endgame-component-test")
{
    // local-endgame-v1: realms, migration, Lost Kingdom, crystal technology (scripts/Test-LocalEndgame.ps1).
    LocalEndgameComponentChecks.Run(args[1]);
    return;
}
if(args.Length==2 && args[0]=="--prodscout-component-test")
{
    // feature/production-scouting: local-resource-production-v2 and local-scout-target-v1 (scripts/Test-ProductionScout.ps1).
    ProductionScoutComponentChecks.Run(args[1]);
    return;
}
if(args.Length==2 && args[0]=="--world2-component-test")
{
    // feature/world-2: fog geometry, local-scout-v1, local-fort-v1, beginner teleport (scripts/Test-World2.ps1).
    World2ComponentChecks.Run(args[1]);
    return;
}
if(args.Length==2 && args[0]=="--world-discovery-component-test")
{
    // feature/world-discovery: local-world-discovery-v1 villages, caves, fog items, auto exploration (scripts/Test-WorldDiscovery.ps1).
    WorldDiscoveryComponentChecks.Run(args[1]);
    return;
}
if(args.Length==2 && args[0]=="--event-gacha-component-test")
{
    // feature/event-gacha: local-event-gacha-v1 event pages (scripts/Test-LocalEventGacha.ps1).
    LocalEventGachaComponentChecks.Run(args[1]);
    return;
}
if(args.Length==2 && args[0]=="--rally-reach-component-test")
{
    // fix/rally-reach: 1175 reachability and the whole fort rally request chain (scripts/Test-RallyReach.ps1).
    RallyReachComponentChecks.Run(args[1]);
    return;
}
if(args.Length==2 && args[0]=="--garrison-component-test")
{
    // feature/garrison: reinforcement, garrison defence (test raid), trading post (scripts/Test-Garrison.ps1).
    GarrisonComponentChecks.Run(args[1]);
    return;
}
if(args.Length==2 && args[0]=="--local-alliance-territory-check")
{
    // local-alliance-territory-v1: fortress/flags, construction marches, territory, research completion, quit (scripts/Test-LocalAllianceTerritory.ps1).
    LocalAllianceTerritoryChecks.Run(args[1]);
    return;
}
RegularHostGuard.Validate();
if(args.Length==1 && args[0]=="--regular-preflight")return;
var recoveryObservation=Environment.GetEnvironmentVariable("ROK_PROTOCOL_RECOVERY_OBSERVATION");
var recoveryProtocol=recoveryObservation is null ? null : VerifiedNativeProtocolInput.Load(
    Environment.GetEnvironmentVariable("ROK_PROTOCOL_SCHEMA_PATH")??throw new InvalidDataException("Explicit recovery schema path required"),
    recoveryObservation,Environment.GetEnvironmentVariable("ROK_RETAINED_CLIENT_ROOT")??throw new InvalidDataException("Original recovery client root required"));
var restoredDocuments=recoveryProtocol is null ? null : VerifiedRestoredDocuments.Load(
    Environment.GetEnvironmentVariable("ROK_RESTORED_DOCUMENT_EXPORT")??throw new InvalidDataException("Exact retained document export required"));
Rok.Persistence.NativeHeroDocumentCodec HeroCodec(string path,string catalog)
{
    if(recoveryProtocol is null)return new(path,catalog);
    if(Path.GetFullPath(path)!=recoveryProtocol.SchemaPath)throw new InvalidDataException("Hero recovery schema differs from admitted protocol");
    return Rok.Persistence.NativeHeroDocumentCodec.FromRecoveredSchema(recoveryProtocol,catalog,restoredDocuments);
}
Rok.Inventory.NativeItemDocumentCodec ItemCodec(string path,string catalog)
{
    if(recoveryProtocol is null)return new(path,catalog);
    if(Path.GetFullPath(path)!=recoveryProtocol.SchemaPath)throw new InvalidDataException("Item recovery schema differs from admitted protocol");
    return Rok.Inventory.NativeItemDocumentCodec.FromRecoveredSchema(recoveryProtocol,catalog,restoredDocuments);
}
var builder = WebApplication.CreateBuilder(args);
builder.Logging.AddFilter("Microsoft.AspNetCore",LogLevel.Warning);
var rulesPath=Environment.GetEnvironmentVariable("ROK_GAME_RULES_PATH")??Path.Combine(AppContext.BaseDirectory,"game-rules.json");
var roleServer=NativeRoleServer.Load(rulesPath);
var militaryAdmissionPath=Environment.GetEnvironmentVariable("ROK_ORDINARY_MILITARY_UPGRADE_RULES");
if(militaryAdmissionPath is not null && recoveryProtocol is null)
    throw new InvalidDataException("Ordinary military opt-in requires admitted recovered original inputs");
var militaryAdmission=militaryAdmissionPath is null ? null : File.ReadAllBytes(militaryAdmissionPath);
var recoveryRules=recoveryProtocol is null ? null : new RecoveredNativeRules(VerifiedNativeRuleInput.Load(
    recoveryProtocol,Environment.GetEnvironmentVariable("ROK_RETAINED_CLIENT_ROOT")!,
    Environment.GetEnvironmentVariable("ROK_CONSTRUCTION_CATALOG")!,rulesPath,
    Environment.GetEnvironmentVariable("ROK_BUILDING_RULES_PATH")??throw new InvalidDataException("Exact retained feature configuration required for recovery")),militaryAdmission);
if(recoveryRules is not null)LocalShopRules.Install(LocalShopRules.Current,recoveryRules.Input); // local-fake-payment-v1, local-seckill-v1
if(recoveryRules is not null)LocalSpeedupRuntime.Install(LocalSpeedupPolicy.Current,recoveryRules.Input); // local-speedup-v1
var constructionRules=recoveryRules?.Construction??FeatureConstructionRules.Load(rulesPath,Environment.GetEnvironmentVariable("ROK_CONSTRUCTION_CATALOG")!);
var powerRulesPath=Environment.GetEnvironmentVariable("ROK_BUILDING_RULES_PATH")??rulesPath;
var techniqueRules=recoveryRules is null?null:NativeTechniqueResearch.FromConfiguration(
    Environment.GetEnvironmentVariable("ROK_RECOVERY_RULE_EXTENSIONS"),recoveryRules.Input);
// Both authorities authenticate the same exact reviewed files. History admission
// does not replace the live same-transaction constraint check for a NEW >20 job.
var trainingCountDdl=Environment.GetEnvironmentVariable("ROK_TRAINING_COUNT_DDL");
var trainingCountExpression=Environment.GetEnvironmentVariable("ROK_TRAINING_COUNT_EXPRESSION");
NativeTrainingCountMigrationAdmission? trainingCountAdmission=null;
VerifiedNativeTrainingCountHistoryAdmission? trainingCountHistory=null;
if(trainingCountDdl is not null || trainingCountExpression is not null)
{
    if(string.IsNullOrWhiteSpace(trainingCountDdl) || string.IsNullOrWhiteSpace(trainingCountExpression) ||
       recoveryRules is null || Environment.GetEnvironmentVariable("ROK_ENABLE_BARRACKS2_T1")!="1")
        throw new InvalidDataException("Training count opt-in requires both authenticated files and recovered barracks2 rules");
    trainingCountAdmission=NativeTrainingCountMigrationAdmission.FromCoordinatorPins(trainingCountDdl,trainingCountExpression);
    trainingCountHistory=VerifiedNativeTrainingCountHistoryAdmission.FromCoordinatorPins(trainingCountDdl,trainingCountExpression);
}
if(techniqueRules is not null)
{
    // Install the optional schema before the first power projection.
    var connection=Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION")!;
    using var tasks=new Rok.Persistence.DurableTaskStore(connection);tasks.Initialize(techniqueRules);
    using var research=new Rok.Persistence.ResearchTaskStore(connection,techniqueRules);
    // Own rule local-research-v1: central technique bonuses for all stores.
    if(LocalGameRules.Current?.Research is {ApplyBuffs:true})
    {
        using(var buffDb=new Npgsql.NpgsqlConnection(connection)){buffDb.Open();Rok.Persistence.LocalBuffs.Install(buffDb,null);}
        Rok.Persistence.LocalBuffs.Configure(new Rok.Persistence.LocalBuffs(techniqueRules.Techniques!,
            NativeTechniqueResearch.BuffOperations(recoveryRules!.Input),connection));
    }
}
// Own rule local-civilization-buffs-v1 (docs/local-rules/fte.md): civilization_CivBuff as LocalBuffs source "civilization".
if(LocalCivilizationBuffSettings.Current is not null && recoveryRules is not null)
{
    LocalCivilizationBuffs.Current=new LocalCivilizationBuffs(name=>recoveryRules.Input.Table(name)){Connection=Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION")};
    Rok.Persistence.LocalBuffs.ConfigureCivilization(LocalCivilizationBuffs.Current.BuffEntries);
}
// Own rules new-character-v1/fte-skip: optional sections of ROK_LOCAL_GAME_RULES.
var newCharacterCatalogue=new Lazy<Func<string,Dictionary<string,System.Text.Json.JsonElement>[]>>(()=>
    NewCharacterRules.CatalogueReader(Environment.GetEnvironmentVariable("ROK_CONSTRUCTION_CATALOG")??throw new InvalidDataException("Original catalogue required for new characters")));
var newCharacterRules=NewCharacterRules.Load(Environment.GetEnvironmentVariable("ROK_LOCAL_GAME_RULES"),
    name=>recoveryRules is not null?recoveryRules.Input.Table(name):newCharacterCatalogue.Value(name));
NewCharacterRules.Install(newCharacterRules);
using var powerStore=recoveryRules is not null?NativePowerStore.FromRecoveredOriginalInputs(
    Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION")!,Environment.GetEnvironmentVariable("ROK_NATIVE_HERO_CATALOG_PATH")!,powerRulesPath,recoveryRules,techniqueRules):
    new NativePowerStore(Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION")!,
    Environment.GetEnvironmentVariable("ROK_NATIVE_HERO_CATALOG_PATH")!,powerRulesPath,
    Environment.GetEnvironmentVariable("ROK_NATIVE_POWER_INPUT_WITNESS")??throw new InvalidOperationException("Original current power witness required"),
    Environment.GetEnvironmentVariable("ROK_NATIVE_NORMAL_TALENT_DATA_PATH")!,constructionRules);
// Own rule local-commanders-v1 (docs/local-rules/commanders.md); optional via ROK_LOCAL_GAME_RULES.
var commanderRules=LocalGameRules.Current?.Commanders is {Enabled:true} commanderSettings
    ?new LocalCommanderRules(recoveryRules?.Input??throw new InvalidDataException("Local commanders require recovered original inputs"),commanderSettings):null;
if(commanderRules is not null)
{
    LocalCommanderStore.InitializeSchema(Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION")!);
    powerStore.Commanders=commanderRules;
}
// Own rule local-equipment-v1 (docs/local-rules/equipment.md); requires local-commanders-v1.
if(LocalGameRules.Current?.Equipment is {Enabled:true} && commanderRules is null)throw new InvalidDataException("local-equipment-v1 requires local-commanders-v1");
var equipmentRules=commanderRules is not null && LocalGameRules.Current?.Equipment is {Enabled:true} equipmentSettings
    ?new LocalEquipmentRules(recoveryRules!.Input,equipmentSettings):null;
if(equipmentRules is not null)
{
    LocalEquipmentStore.InitializeSchema(Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION")!);
    powerStore.Equipment=equipmentRules;
    Rok.Persistence.LocalBuffs.HeroSource=LocalEquipmentStore.HeroBuffSource(equipmentRules);
}
using var powerObserverRegistration=Rok.Progression.NativeHeroPowerObservers.Register(Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION")!,powerStore.ObserveHeroXp);

using var skillPowerObserverRegistration=Rok.Skills.NativeSkillPowerObservers.Register(Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION")!,powerStore.ObserveHeroSkill);

using var talentPowerObserverRegistration=Rok.Progression.NativeHeroTalentPowerObservers.Register(Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION")!,powerStore.ObserveHeroTalent);

var buildingSpeedups=recoveryRules is null?null:NativeBuildingSpeedups.FromConfiguration(
    Environment.GetEnvironmentVariable("ROK_RECOVERY_RULE_EXTENSIONS"),
    ItemCodec(Environment.GetEnvironmentVariable("ROK_NATIVE_ITEM_SCHEMA_PATH")!,Environment.GetEnvironmentVariable("ROK_NATIVE_ITEM_CATALOG_PATH")!),
    restoredDocuments!,Environment.GetEnvironmentVariable("ROK_NATIVE_ITEM_CATALOG_PATH")!,recoveryRules.CityUpgrades,recoveryRules.Input,trainingCountHistory);
using var postgresProfiles=Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION") is string postgresConnection
    ?new NativeQuestProfilesV520(postgresConnection,Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_PROFILES")??throw new InvalidOperationException("Missing explicit PostgreSQL profiles"),roleServer,Environment.GetEnvironmentVariable("ROK_NATIVE_PENDING_NAMES"),recoveryProtocol,restoredDocuments,recoveryRules?.Input,buildingSpeedups?.Inventory,techniqueRules,techniqueRules is null?null:powerStore.ObserveTechniqueCompletion,trainingCountHistory):null;
builder.Services.AddSingleton(postgresProfiles!.QuestRewards);
using var commanderStore=commanderRules is null?null:new LocalCommanderStore(Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION")!,commanderRules,
    buildingSpeedups??throw new InvalidDataException("Local commanders require the item continuation (ROK_RECOVERY_RULE_EXTENSIONS)"),
    HeroCodec(Environment.GetEnvironmentVariable("ROK_NATIVE_HERO_SCHEMA_PATH")!,Environment.GetEnvironmentVariable("ROK_NATIVE_HERO_CATALOG_PATH")!),powerStore);
LocalCommanderService.Current=commanderStore;
using var equipmentStore=equipmentRules is null?null:new LocalEquipmentStore(Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION")!,equipmentRules,
    buildingSpeedups!,HeroCodec(Environment.GetEnvironmentVariable("ROK_NATIVE_HERO_SCHEMA_PATH")!,Environment.GetEnvironmentVariable("ROK_NATIVE_HERO_CATALOG_PATH")!),powerStore);
LocalEquipmentService.Current=equipmentStore;
// Own rule local-formation-v1 (docs/local-rules/formation.md); requires local-commanders-v1.
if(LocalGameRules.Current?.Formation is {Enabled:true} && commanderStore is null)throw new InvalidDataException("local-formation-v1 requires local-commanders-v1");
using var formationStore=commanderStore is not null && LocalGameRules.Current?.Formation is {Enabled:true} formationSettings
    ?new LocalFormationStore(Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION")!,new LocalFormationRules(recoveryRules!.Input,formationSettings)):null;
if(formationStore is not null)
{
    LocalFormationStore.InitializeSchema(Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION")!);
    LocalMarchService.ProjectFormation=formationStore.Rules.Settings.MarchFormation; // MapHeroBase.Formation / TroopHero.FormationId
    powerStore.Formation=formationStore.Rules; // formation_formation.Power in the commander power
}
LocalFormationService.Current=formationStore;
// Own rules local-warbooks-v1 / local-hero-travel-v1 / local-formation-combat-v1 (formation.warBooks/travel/combatBonus).
using var warBookStore=formationStore is {Rules.Settings.WarBooks:true}
    ?new LocalWarBookStore(Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION")!,new LocalWarBookRules(name=>recoveryRules!.Input.Table(name)),
        formationStore.Rules,commanderStore!):null;
if(warBookStore is not null)
{
    LocalWarBookStore.InitializeSchema(Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION")!);
    formationStore!.Rules.WarBookPower=warBookStore.Rules.Power; // formation_warbook.Power of worn books in the commander power
    if(formationStore.Rules.Settings.Travel)
    {
        LocalHeroTravelStore.InitializeSchema(Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION")!);
        LocalHeroTravelStore.Current=new LocalHeroTravelStore(new LocalHeroTravelRules(name=>recoveryRules!.Input.Table(name)),warBookStore){GemAndTicket=formationStore.Rules.Settings.WarBookRest};
    }
    // Own rule local-formation-dispatch-v1 (formation.dispatch): dispatch quests of the Formation building (level 10+).
    if(formationStore.Rules.Settings.Dispatch)
    {
        LocalFormationDispatchStore.InitializeSchema(Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION")!);
        LocalFormationDispatchStore.Current=new LocalFormationDispatchStore(Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION")!,
            new LocalFormationDispatchRules(name=>recoveryRules!.Input.Table(name),warBookStore.Rules),warBookStore,formationStore.Rules.Settings);
    }
}
LocalWarBookStore.Current=warBookStore;
// Own rule local-warbook-rest-v1 (formation.warBookRest): war-book pages, guarantee wish, type converter, gem/ticket travel.
if(warBookStore is not null && formationStore is {Rules.Settings.WarBookRest:true})
{
    LocalWarBookPages.InitializeSchema(Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION")!);
    LocalWarBookRest.InitializeSchema(Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION")!);
    LocalWarBookPages.Current=new LocalWarBookPages(Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION")!,warBookStore);
    LocalWarBookRest.Current=new LocalWarBookRest(warBookStore,Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION")!);
}
// local-equipment-combat-v1 (equipment.combatBonus): worn equipment of the leading commander joins the formation bonus.
if(formationStore is {Rules.Settings.CombatBonus:true} || equipmentRules is {Settings.CombatBonus:true})
    LocalFormationCombat.Current=new LocalFormationCombat(formationStore?.Rules,formationStore is {Rules.Settings.CombatBonus:true},equipmentRules is {Settings.CombatBonus:true});
// Fresh start: an empty database has no retained roles 1/2; only existing ones get a baseline. Runs after the formation and
// war-book rules are attached: worn war books count formation_warbook.Power (a restart with equipped books failed before).
powerStore.Initialize(FreshStart.ExistingActors(Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION")!,new[]{(1L,1L),(2L,2L)}));
// Own rules local-achievements-v1/local-battle-pass-v1 (docs/local-rules/achievements.md); optional sections.
using var progressStore=LocalProgressRules.Load(Environment.GetEnvironmentVariable("ROK_LOCAL_GAME_RULES")) is { } progressRules &&
    Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION") is string progressConnection
    ?new LocalProgressStore(progressConnection,progressRules,new LocalProgressCatalog(newCharacterCatalogue.Value),buildingSpeedups?.Inventory,powerStore.Read):null;
LocalProgressService.Current=progressStore;
if(newCharacterRules is not null)
{
    var startHeroes=postgresProfiles.HeroState??throw new InvalidOperationException("new-character-v1 requires the pinned PostgreSQL hero store");
    var startInitializer=new NativeCharacterInitializer(Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION")!,newCharacterRules,startHeroes,postgresProfiles.Selections,powerStore,roleServer.ServerId);
    startInitializer.InitializeSchema();
    builder.Services.AddSingleton(startInitializer);
}
// Own rule local-fte-v1 (docs/local-rules/fte.md): played v1 intro; only with fte-skip off.
if(newCharacterRules is {PlaysFte:true,Fte:{ } fteRules})
{
    var scoutGroups=(recoveryRules is not null?recoveryRules.Input.Table("buildingfunction_scoutcamp"):newCharacterCatalogue.Value("buildingfunction_scoutcamp"))
        .ToDictionary(r=>r["Level"].GetInt32(),r=>r["GroupSize"].GetInt32());
    var fte=new LocalFteStore(Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION")!,fteRules,scoutGroups);
    fte.Initialize();LocalFteStore.Current=fte;
    LocalFteHooks.RecordStep=(character,step,key,version)=>{try{fte.Record(character,step,key,version);}catch(Npgsql.NpgsqlException){}};
    LocalFteHooks.TutorialVersion=character=>fte.InTutorial(character)?fteRules.TutorialVersion:null;
    if(fteRules.Scouting && fteRules.ClosedFog)LocalFteHooks.Fog=(character,x,y)=>fte.InTutorial(character)?fte.Fog(character,x,y):null;
}
var sdkIssuer=postgresProfiles?.Issuer??LocalSdkPage.Issuer;
// Own rule local-sdk-restart-v1 (docs/LOCAL_SERVER_RULES.md): port-profile SDK tokens stay valid
// across a regular server restart (client reconnect with the cached token). "sdkRestart.enabled=false" disables it.
using var sdkTokenLedger=postgresProfiles is not null && LocalSdkTokenLedger.Enabled(Environment.GetEnvironmentVariable("ROK_LOCAL_GAME_RULES"))
    ?new LocalSdkTokenLedger(Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION")!):null;
if(sdkTokenLedger is not null)sdkIssuer.BindLedger(sdkTokenLedger);
// local-accounts-v1 (ROK_LOCAL_GAME_RULES "accounts"): name+password accounts with
// token identity. Disabled or absent: unchanged port-profile behaviour.
var accountRules=LocalAccountRules.Current;
Action<string>? accountLog=null;
using var accountStore=accountRules.Enabled && postgresProfiles is not null
    ?new LocalAccountStore(Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION")!,accountRules):null;
if(accountStore is not null)
{
    accountStore.Initialize();
    postgresProfiles!.EnableAccounts(accountStore);
    if(accountRules.PersistentTokens)sdkIssuer.BindPersistence(new LocalAccountSessionPersistence(accountStore));
    postgresProfiles.PlayableObserved=(account,character)=>
    {
        // A new playable character needs its observed power baseline once.
        try{if(powerStore.EnsureBaseline(account,character))accountLog?.Invoke("Power baseline created for account "+account+" character "+character);}
        catch(Exception error) when(error is NotSupportedException or InvalidDataException){accountLog?.Invoke("Power baseline unavailable for character "+character+": "+error.GetType().Name);}
    };
    builder.Services.AddSingleton(accountStore);
}
// local-item-use-v1 with renameCost: rename (901) and name check (923) also without account logins (accounts.enabled=false);
// only the additive local-accounts-v1 migration (character_renames) is installed, logins stay port profiles.
using var renameOnlyStore=accountStore is null && accountRules.RenameEnabled && postgresProfiles is not null && LocalItemUseSettings.Current is {RenameCost:true}
    ?new LocalAccountStore(Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION")!,accountRules):null;
if(renameOnlyStore is not null){renameOnlyStore.Initialize();LocalAccountStore.RenameOnly=renameOnlyStore;}
var accountPrefill=LocalAccountPrefill.Parse(accountStore is null?null:Environment.GetEnvironmentVariable("ROK_ACCOUNTS_SDK_PREFILL"));
var nativeSessionRegistry=new NativeSessionRegistry();
builder.Services.AddSingleton(nativeSessionRegistry);
// local-instances-v1: delayed instance pushes (results, map changes) reach the member's live sessions.
LocalInstanceMaps.Push=(playerId,bytes)=>nativeSessionRegistry.Broadcast(bytes,null,e=>e.PlayerId==playerId);
var portText = Environment.GetEnvironmentVariable("ROK_HTTPS_PORT") ?? "443";
if (!int.TryParse(portText, out var httpsPort) || httpsPort is < 1 or > 65535)
{
    throw new InvalidOperationException("ROK_HTTPS_PORT must be a valid TCP port.");
}
if(postgresProfiles is not null && !postgresProfiles.Ports.Contains(httpsPort))throw new InvalidOperationException("Primary HTTPS port needs an explicit PostgreSQL SDK profile");

builder.WebHost.ConfigureKestrel(options =>
{
    options.Listen(IPAddress.Loopback, httpsPort, listen => listen.UseHttps());
    if(postgresProfiles is not null)
        foreach(var profilePort in postgresProfiles.Ports.Where(p=>p!=httpsPort))options.Listen(IPAddress.Loopback,profilePort,listen=>listen.UseHttps());
    // local-forum-sdk-v2: plain-HTTP loopback listener for the forum pages the PC client opens in the OS browser (only /local-forum).
    if(LocalForumSdk.TryReserveHttpPort(LocalCityDesignSettings.Current,message=>Console.WriteLine(message)) is int forumHttpPort)options.Listen(IPAddress.Loopback,forumHttpPort);
});

var fixturePath = Environment.GetEnvironmentVariable("ROK_URLS_FIXTURE")
    ?? Path.Combine(AppContext.BaseDirectory, "local-urls.json");
var fixture = await File.ReadAllTextAsync(fixturePath);
// Own rule local-chf-text-v1 (docs/local-rules/scouts.md): client hotfix channel CHF. Absent or disabled:
// the fixture is served unchanged and no CHF route exists.
var chfTextFix=LocalChfTextFix.Current;
var chfAddrFixture=fixture;
if(chfTextFix is not null)fixture=chfTextFix.ApplyToUrls(fixture);
var launcherFixturePath = Environment.GetEnvironmentVariable("ROK_LAUNCHER_URLS_FIXTURE");
var launcherFixture = launcherFixturePath is null ? null : await File.ReadAllTextAsync(launcherFixturePath);
var dbPath = Environment.GetEnvironmentVariable("ROK_DB_PATH")
    ?? Path.Combine(Directory.GetCurrentDirectory(), "data", "rok-local.sqlite");
var legacyStore=postgresProfiles is null?new LocalStore(dbPath):null;
// Fresh start ("0:0:<port>" profiles only): no fixed role; every session resolves its
// own token-bound actor, the DI default store refuses all calls.
if(postgresProfiles is {Actors.Count:0} && accountStore is null)throw new InvalidOperationException("Open SDK ports without test roles require local-accounts-v1");
INativeGameStore store=legacyStore is not null?legacyStore:postgresProfiles!.Actors.Count>0?postgresProfiles.Actors[0]:new FreshStartNoActorStore();
var nativeProfile = Environment.GetEnvironmentVariable("ROK_NATIVE_PROFILE") ?? "tutorial";
if (nativeProfile is not ("tutorial" or "world-sandbox")) throw new InvalidOperationException("Unsupported local native profile");
if (nativeProfile == "world-sandbox" && legacyStore is not null) legacyStore.SeedWorldSandbox();
if(legacyStore is not null)builder.Services.AddSingleton(legacyStore);
builder.Services.AddSingleton<INativeGameStore>(store);
builder.Services.AddSingleton(sdkIssuer);
builder.Services.AddSingleton(recoveryProtocol is not null ? new VersionedProtocolAdapter(recoveryProtocol) : new VersionedProtocolAdapter(
    Environment.GetEnvironmentVariable("ROK_PROTOCOL_SCHEMA_PATH") ?? Path.Combine(AppContext.BaseDirectory,
        Environment.GetEnvironmentVariable("ROK_LEGACY_DIAGNOSTIC_FRAMES") == "1" ? "protocol-schema-1.1.12.20.json" : "protocol-schema-full-1.1.12.20.json")));
builder.Services.AddSingleton<LocalGatewayDispatcher>();
builder.Services.AddSingleton(recoveryProtocol is not null ? NativeWorldMapAckDefaultV642.FromRecoveredDescriptor(recoveryProtocol) :
    new NativeWorldMapAckDefaultV642(Environment.GetEnvironmentVariable("ROK_NATIVE_WORLD_DEFAULT_WITNESS")??throw new InvalidDataException("Native world default witness required"),Environment.GetEnvironmentVariable("ROK_PROTOCOL_SCHEMA_PATH")!));
// Own rule local-world-clock-v1 (docs/local-rules/world-core.md): persisted, monotonic world tick across restarts.
using var worldClockStore=LocalWorldClockSettings.Current is { } worldClockSettings && Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION") is string worldClockConnection
    ?new LocalWorldClockStore(worldClockConnection,worldClockSettings):null;
if(worldClockStore is not null)builder.Services.AddSingleton(worldClockStore.Clock);else builder.Services.AddSingleton<NativeWorldClock>();
var trainingRule=recoveryRules?.Training[0]??TrainingRule.Load(rulesPath,
    Environment.GetEnvironmentVariable("ROK_NATIVE_TRAINING_WITNESS")??throw new InvalidOperationException("Native original training witness required"));
var cavalryRule=recoveryRules is null && Environment.GetEnvironmentVariable("ROK_NATIVE_TRAINING_CAVALRY")=="1"
    ?TrainingRule.LoadCavalry(rulesPath,Environment.GetEnvironmentVariable("ROK_CONSTRUCTION_CATALOG")??throw new InvalidOperationException("Original catalogue required"),Environment.GetEnvironmentVariable("ROK_NATIVE_CATALOG_MANIFEST")??throw new InvalidOperationException("Original catalogue manifest required"))
    :null;
var t1Rules=recoveryRules?.Training.Skip(1).ToArray()??FeatureTrainingRules.Load(Environment.GetEnvironmentVariable("ROK_BUILDING_RULES_PATH"),
    Environment.GetEnvironmentVariable("ROK_CONSTRUCTION_CATALOG")!,
    Environment.GetEnvironmentVariable("ROK_NATIVE_CATALOG_MANIFEST")??"./data/native-inventory/1.1.12.20/manifest.json");
if(t1Rules.Length==0 && cavalryRule is not null)t1Rules=new[]{cavalryRule};
builder.Services.AddSingleton(powerStore);
using var constructionStore=new ConstructionStore(Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION")!,constructionRules,powerStore.ObserveConstruction);
builder.Services.AddSingleton(constructionStore);
using var questStore=new NormalQuestStore(Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION")!,recoveryRules is not null ? NormalQuestRules.FromRecoveredInputs(recoveryRules.Input) : NormalQuestRules.Load(rulesPath,Environment.GetEnvironmentVariable("ROK_CONSTRUCTION_CATALOG")!),
 new Rok.Quests.QuestCatalogue(Environment.GetEnvironmentVariable("ROK_CONSTRUCTION_CATALOG")!),
 HeroCodec(Environment.GetEnvironmentVariable("ROK_NATIVE_HERO_SCHEMA_PATH")!,Environment.GetEnvironmentVariable("ROK_NATIVE_HERO_CATALOG_PATH")!),
 ItemCodec(Environment.GetEnvironmentVariable("ROK_NATIVE_ITEM_SCHEMA_PATH")!,Environment.GetEnvironmentVariable("ROK_NATIVE_ITEM_CATALOG_PATH")!));
builder.Services.AddSingleton(questStore);
builder.Services.AddHostedService<ConstructionSimulation>();
var hospitalRules=(recoveryRules?.BaseConstruction??ConstructionRules.Load(rulesPath,Environment.GetEnvironmentVariable("ROK_CONSTRUCTION_CATALOG")!)) with { AdmittedTypes=new[]{14} };
using var hospitalUpgradeStore=new HospitalUpgradeStore(Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION")!,hospitalRules,powerStore.ObserveHospitalUpgrade);
builder.Services.AddSingleton(hospitalUpgradeStore);
builder.Services.AddHostedService<HospitalUpgradeSimulation>();
var cityRules=recoveryRules?.CityUpgrades??CityUpgradeRules.Load(rulesPath,Environment.GetEnvironmentVariable("ROK_CONSTRUCTION_CATALOG")!);
using var cityUpgradeStore=new CityUpgradeStore(Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION")!,cityRules,powerStore.ObserveCityUpgrade,speedups:buildingSpeedups);
builder.Services.AddSingleton(cityUpgradeStore);
// Shared multiplayer world map (own rules local-world-v1). Only with the local
// game rules switch and its worldMap.enabled; otherwise 1001/1004 stay unchanged.
var worldSpawn=LocalGatewayDispatcher.LegacyMapSpawn();
var worldConfig=Rok.Persistence.WorldMapConfig.Load(Environment.GetEnvironmentVariable("ROK_LOCAL_GAME_RULES"),worldSpawn.X,worldSpawn.Y);
LocalGatewayDispatcher.SharedWorldPositions=worldConfig is not null; // login/city position = registry castle
// Own rules local-endgame-v1/local-realms-v1 (docs/local-rules/endgame.md): realm column, realm state and the
// extra servers of the role directory before the first castle sync or HTTP role request.
if(LocalEndgameSettings.Current is { } endgameSettings)
{
    if(worldConfig is null || Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION") is not string endgameConnection)
        throw new InvalidDataException("local-endgame-v1 requires the shared world map (worldMap.enabled) and PostgreSQL");
    LocalEndgameRealms.Install(endgameConnection,endgameSettings);
}
using var endgameStore=LocalEndgameSettings.Current is { } endgameRules && worldConfig is not null
    ?new LocalEndgameStore(Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION")!,endgameRules,
        name=>recoveryRules is not null?recoveryRules.Input.Table(name):newCharacterCatalogue.Value(name),
        (account,character)=>powerStore.Read(account,character).Total,cityUpgradeStore,worldConfig.Placement):null;
if(endgameStore is not null)
{
    endgameStore.Initialize();
    LocalEndgameService.Current=endgameStore;
    // local-kvk-combat-v1: strongholds as rally targets (fort machinery) and their buffs for the owner alliance.
    if(endgameStore.Settings.Kvk is {Enabled:true,Combat:true})
    {
        LocalMarchService.Strongholds=endgameStore;
        LocalMarchService.BarbarianWon=endgameStore.OnBarbarianWon; // local-kvk-3: honour for barbarian kills in the Lost Kingdom
    }
    // LocalBuffs source "kvk": stronghold buffs (local-kvk-combat-v1) and completed crystal research (local-crystal-v1).
    if(endgameStore.Settings.Kvk is {Enabled:true,Combat:true} || endgameStore.Settings.Crystal.Enabled)
        Rok.Persistence.LocalBuffs.ConfigureKvk(endgameStore.AllBuffEntries);
    // local-kvk-season-v1 / local-kingdom-titles-v1 (docs/local-rules/endgame.md): item grants (Season Coins 234, task rewards,
    // shop), garrison carriers in the troop list, zones behind gates, Lost Kingdom territory, garrisons home at the season end.
    if(endgameStore.SeasonOn || endgameStore.TitlesOn)
    {
        endgameStore.Rewards=new LocalRewardGranter(Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION")!,endgameStore.IsItem,buildingSpeedups?.Inventory);
        LocalMarchService.StrongholdCarrier=endgameStore.StrongholdCarrierInfo;
        endgameStore.SendGarrisonsHome=id=>LocalMarchService.Current?.SendStrongholdGarrisonHome(id)??0;
    }
    if(endgameStore.SeasonOn)
    {
        LocalMarchService.ZoneDenial=endgameStore.ZoneDenial;
        LocalKvkSeasonService.StrongholdTerritory=endgameStore.TerritoryFrames;
    }
    // local-crystal-v1 / local-amber-v1: Crystal Mine (43), Crystal Research Center (44) and Heliamber mines (47-50) while the
    // character's Lost Kingdom season runs; the season wallet pays their crystal/Heliamber costs (construction and upgrades).
    ConstructionStore.SpecialAdmission=endgameStore.Admits;
    if(endgameStore.Settings.Crystal.Enabled || endgameStore.Settings.Amber.Enabled)LocalLostLandResources.Wallet=endgameStore;
    // local-amber-card-v1: the Heliamber Season Supply card is sold during the Heliamber season and unlocks mine 50 (IronWorks4).
    if(endgameStore.Settings.Amber.Enabled)
    {
        LocalShopExtras.AmberSeasonWindow=endgameStore.AmberSeasonWindow;
        endgameStore.ExtraMineUnlocked=character=>LocalShopExtras.Current?.AmberMineUnlocked(character)==true;
    }
}
LocalGatewayDispatcher.ClientBuildingSchema=LocalGameRules.Current?.ClientBuildingSchema??1; // local-build-rejections-v1
if(worldConfig is not null && Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION") is string worldConnection)
    builder.Services.AddSingleton(provider=>
    {
        var service=new WorldMapService(worldConfig,worldConnection,provider.GetRequiredService<VersionedProtocolAdapter>(),provider.GetRequiredService<NativeWorldClock>(),
            (account,character)=>powerStore.Read(account,character).Total,cityUpgradeStore,provider.GetRequiredService<ILogger<WorldMapService>>());
        if(LocalEndgameService.Current is {SeasonOn:true} seasonStore)service.RelocationZone=(c,x,y)=>seasonStore.ZoneDenial(c,0,x,y); // local-kvk-season-v1 gates
        var homeUnitData=Npgsql.NpgsqlDataSource.Create(worldConnection);
        service.HomeUnits=c=>Rok.TrainingV105.LocalTroopTraining.HomeUnits(homeUnitData,c); // core-100: own castle Troop.Units = full home stock
        service.HomeWounded=c=>
        {
            if(LocalHospitalService.Current is null)return new Dictionary<int,long>();
            using var db=homeUnitData.OpenConnection();using var tx=db.BeginTransaction(System.Data.IsolationLevel.RepeatableRead);
            var view=LocalHospitalStore.View(db,tx,c).Wounded;tx.Commit();return view;
        };
        service.Initialize();return service;
    });
builder.Services.AddHostedService<CityUpgradeSimulation>();
var resourceRules=recoveryRules?.ResourceBuildings??ResourceBuildingRules.Load(rulesPath,Environment.GetEnvironmentVariable("ROK_CONSTRUCTION_CATALOG")!);
using var resourceBuildingStore=new ResourceBuildingStore(Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION")!,resourceRules,powerStore.ObserveResourceBuilding);
builder.Services.AddSingleton(resourceBuildingStore);
builder.Services.AddHostedService<ResourceBuildingSimulation>();
// Own rule local-resource-production-v1, only via ROK_LOCAL_GAME_RULES (resourceProduction.enabled).
var productionSettings=LocalGameRules.Current?.ResourceProduction;
using var productionStore=productionSettings is null?null:new LocalResourceProductionStore(Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION")!,
    recoveryRules is not null?LocalResourceProductionRules.FromTables(name=>recoveryRules.Input.Table(name),productionSettings.Revision,productionSettings.ProduceWhileUpgrading,productionSettings.ApplyBuffs)
    :LocalResourceProductionRules.LoadCatalogue(Environment.GetEnvironmentVariable("ROK_CONSTRUCTION_CATALOG")??throw new InvalidDataException("Original catalogue required for production"),productionSettings.Revision,productionSettings.ProduceWhileUpgrading,productionSettings.ApplyBuffs));
if(productionStore is not null)builder.Services.AddSingleton(productionStore);
// local-resource-production-v2: settle production before any bonus source of a character changes.
if(productionStore is {Rules.ApplyBuffs:true})Rok.Persistence.LocalBuffs.ConfigureChangeObserver(productionStore.SettleInTransaction);
// Own rule local-quests-v1, only via ROK_LOCAL_GAME_RULES (quests.enabled). Item rewards use the
// shared inventory continuation when the original speedup/inventory section is configured.
var questSettings=LocalGameRules.Current?.Quests;
using var localQuestStore=questSettings is null?null:new LocalQuestStore(Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION")!,
    recoveryRules is not null?LocalQuestRules.FromTables(name=>recoveryRules.Input.Table(name),questSettings)
    :LocalQuestRules.LoadCatalogue(Environment.GetEnvironmentVariable("ROK_CONSTRUCTION_CATALOG")??throw new InvalidDataException("Original catalogue required for quests"),questSettings),
    buildingSpeedups);
if(localQuestStore is not null)builder.Services.AddSingleton(localQuestStore);
// Own rule local-alliance-v1, only via ROK_LOCAL_GAME_RULES (alliance.enabled); after all job tables exist.
var allianceSettings=LocalGameRules.Current?.Alliance;
using var allianceStore=allianceSettings is null?null:new LocalAllianceStore(Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION")!,
    recoveryRules is not null?LocalAllianceRules.FromTables(name=>recoveryRules.Input.Table(name),allianceSettings)
    :LocalAllianceRules.LoadCatalogue(Environment.GetEnvironmentVariable("ROK_CONSTRUCTION_CATALOG")??throw new InvalidDataException("Original catalogue required for alliances"),allianceSettings),
    power:(account,character)=>powerStore.Read(account,character).Total);
if(allianceStore is not null)builder.Services.AddSingleton(allianceStore);
// Own rule local-rankings-v1 (docs/local-rules/rankings.md): kingdom leaderboards from the database state.
using var rankingStore=LocalRankingSettings.Load(Environment.GetEnvironmentVariable("ROK_LOCAL_GAME_RULES")) is { } rankingSettings &&
    Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION") is string rankingConnection
    ?new LocalRankingStore(rankingConnection,rankingSettings,(account,character)=>powerStore.Read(account,character).Total,allianceStore,
        LocalRankingStore.AchievementScores(new LocalProgressCatalog(newCharacterCatalogue.Value).Achievements.Values.Select(a=>(a.Id,a.Score)))):null;
LocalRankingService.Current=rankingStore;
// Own rules local-instances-v1 / local-expedition-v1 (docs/local-rules/instances.md, expedition.md): Expedition on instance maps.
using var expeditionRewards=LocalExpeditionSettings.Load(Environment.GetEnvironmentVariable("ROK_LOCAL_GAME_RULES")) is not null &&
    Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION") is string expeditionConnection
    ?new LocalRewardGranter(expeditionConnection,(recoveryRules is not null?recoveryRules.Input.Table("items_items"):newCharacterCatalogue.Value("items_items"))
        .Select(r=>r["ID"].GetInt32()).ToHashSet().Contains,buildingSpeedups?.Inventory):null;
using var expeditionStore=expeditionRewards is not null && LocalExpeditionSettings.Load(Environment.GetEnvironmentVariable("ROK_LOCAL_GAME_RULES")) is { } expeditionSettings
    ?new LocalExpeditionStore(Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION")!,
        LocalExpeditionRules.FromTables(name=>recoveryRules is not null?recoveryRules.Input.Table(name):newCharacterCatalogue.Value(name),expeditionSettings),expeditionRewards):null;
if(expeditionStore is not null){expeditionStore.Initialize();LocalExpeditionService.Current=expeditionStore;LocalRankingStore.ScenarioScore=LocalExpeditionStore.TotalStars;}
// Own rule local-ark-v1 (docs/local-rules/ark-of-osiris.md): Ark of Osiris registration cycle; needs local-alliance-v1.
using var arkRewards=LocalArkSettings.Load(Environment.GetEnvironmentVariable("ROK_LOCAL_GAME_RULES")) is not null && allianceStore is not null
    ?new LocalRewardGranter(Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION")!,(recoveryRules is not null?recoveryRules.Input.Table("items_items"):newCharacterCatalogue.Value("items_items"))
        .Select(r=>r["ID"].GetInt32()).ToHashSet().Contains,buildingSpeedups?.Inventory):null;
using var arkStore=arkRewards is not null && LocalArkSettings.Load(Environment.GetEnvironmentVariable("ROK_LOCAL_GAME_RULES")) is { } arkSettings
    ?new LocalArkStore(Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION")!,arkSettings,allianceStore!,arkRewards,
        name=>recoveryRules is not null?recoveryRules.Input.Table(name):newCharacterCatalogue.Value(name)):null;
if(arkStore is not null){arkStore.Initialize();LocalArkService.Current=arkStore;LocalBattleMenu.Register(LocalArkWire.MenuEntry(arkStore.Settings));}
// Own rule local-ark-battlefield-v1 (docs/local-rules/ark-of-osiris.md): battlefield map of a running slot (instance map).
if(arkStore is not null && LocalArkBattlefieldSettings.Load(Environment.GetEnvironmentVariable("ROK_LOCAL_GAME_RULES")) is { } arkFieldSettings)
    LocalArkService.Battlefield=LocalArkBattlefieldRules.FromTables(name=>recoveryRules is not null?recoveryRules.Input.Table(name):newCharacterCatalogue.Value(name),arkFieldSettings,
        LocalCombatSettings.Current); // local-ark-battlefield-v4: fights with the shared combat formula (needs "combat")
// Own rule local-ceroli-v1 (docs/local-rules/ceroli.md): Ceroli Crisis (TeamDungeon) on instance maps; entry via the event list.
using var ceroliStore=LocalCeroliSettings.Load(Environment.GetEnvironmentVariable("ROK_LOCAL_GAME_RULES")) is { } ceroliSettings &&
    Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION") is string ceroliConnection
    ?new LocalCeroliStore(ceroliConnection,LocalCeroliRules.FromTables(name=>recoveryRules is not null?recoveryRules.Input.Table(name):newCharacterCatalogue.Value(name),ceroliSettings)):null;
if(ceroliStore is not null)
{
    ceroliStore.Initialize();LocalCeroliService.Current=ceroliStore;
    if(allianceStore is not null)ceroliStore.Player=c=>allianceStore.Player(c) is { } p?(p.Name,p.AllianceAbbr,p.Power):("","",0L);
}
// Own rule local-guard-tower-v1 (docs/local-rules/building-items.md, "Wachturm"): the Watchtower (type 8) exists from
// the start like the City Wall; a missing one is provisioned at level 1 at login (buildings.provisionGuardTower).
using var guardTower=LocalGameRules.Current is {AllOrdinaryBuildings:true,ProvisionGuardTower:true} &&
    Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION") is string guardTowerConnection
    ?new LocalGuardTower(powerStore,guardTowerConnection):null;
LocalGuardTower.Current=guardTower;
// Own rule local-alliance-ext-v1 (technique, warehouse, gifts, alliance mail): optional sub-sections of "alliance".
using var allianceRewards=allianceStore?.Rules.Ext is {Settings.Gifts:true} || allianceStore?.Rules.Social is {Settings.Shop:true} // + local-alliance-v3 shop
    ?new LocalRewardGranter(Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION")!,
        (recoveryRules is not null?recoveryRules.Input.Table("items_items"):newCharacterCatalogue.Value("items_items")).Select(r=>r["ID"].GetInt32()).ToHashSet().Contains,
        buildingSpeedups?.Inventory):null;
if(allianceStore?.Rules.Ext is {} allianceExt)
{
    allianceStore.Rewards=allianceRewards;
    if(allianceExt.Settings.TechniqueBuffs)Rok.Persistence.LocalBuffs.ConfigureAlliance(allianceStore.BuffEntries);
    if(allianceExt.Settings.Gifts && allianceExt.Settings.GiftsFromFakePayment)LocalAllianceHooks.Purchased=(character,package,key)=>allianceStore.OnPurchase(character,package,key);
    if(allianceExt.Settings.Gifts)LocalAllianceHooks.BarbarianKilled=allianceStore.OnBarbarianKilled;
    if(allianceExt.Settings.Mail)LocalMailStore.AllianceResolver=allianceStore.MailTarget;
}
if(allianceStore is not null)allianceStore.Rewards??=allianceRewards; // local-alliance-v3 shop (items, recycling)
// Own rule local-alliance-territory-v1: explicit test seed (docs/local-rules/alliance-territory.md), idempotent per seed key,
// only when ROK_ALLIANCE_TERRITORY_SEED is set (e.g. through the ExtraEnvironment of a client test session).
if(allianceStore?.Rules.Territory is not null && Environment.GetEnvironmentVariable("ROK_ALLIANCE_TERRITORY_SEED") is {Length:>0} territorySeed)
    Console.WriteLine("Alliance territory test seed: "+allianceStore.ApplySeed(LocalAllianceStore.ParseSeed(territorySeed)));
// Own rule local-lgim-v1 (LGIM chat server), only via ROK_LOCAL_GAME_RULES (lgim.enabled); needs local-alliance-v1.
var lgimSettings=LocalGameRules.Current?.Lgim;
if(lgimSettings is not null && allianceStore is null)throw new InvalidDataException("local-lgim-v1 requires local-alliance-v1");
using var lgimStore=lgimSettings is null?null:new LocalLgimStore(Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION")!,lgimSettings);
var chatMedia=lgimSettings?.MediaEnabled==true && lgimStore is not null
    ?new LocalChatMedia(lgimStore,query=>LocalChatMedia.Authenticate(query,sdkIssuer,MediaPlayer)):null;
if(lgimStore is not null)lgimStore.Media=chatMedia;
long MediaPlayer(LocalSdkCredentials credential)
{
    if(postgresProfiles is null)return credential.PlayerId;
    if(!long.TryParse(credential.AppUid,System.Globalization.NumberStyles.None,System.Globalization.CultureInfo.InvariantCulture,out var account))throw new UnauthorizedAccessException();
    // Read the already selected role; uploading never registers/selects a role or observes playable progress.
    var selected=postgresProfiles.Selections.Read(account).GetAwaiter().GetResult();
    return selected is not null && selected.KingdomId==postgresProfiles.Server.ServerId?checked(1_000_000+selected.CharacterId):throw new UnauthorizedAccessException();
}
if(lgimStore is not null)builder.Services.AddSingleton(lgimStore);
// Own rule local-build-queue-v1: migrate once all building job tables exist.
LocalBuildQueue.Current?.Migrate(Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION")!);
if(Environment.GetEnvironmentVariable("ROK_BUILD_QUEUE_COMPONENT_CHECK") is {} buildQueueCheck)
{
    LocalBuildQueueComponentChecks.Run(buildQueueCheck,new VersionedProtocolAdapter(recoveryProtocol??throw new InvalidDataException("Recovered protocol required")),
        constructionRules,hospitalRules,cityRules,resourceRules,powerStore,buildingSpeedups);
    return;
}
// Opt-in only after reviewed additive count migration and component gates.
var barracks2Limits=Environment.GetEnvironmentVariable("ROK_ENABLE_BARRACKS2_T1")=="1"
    ? NativeTrainingBuildingLimits.Load(Environment.GetEnvironmentVariable("ROK_CONSTRUCTION_CATALOG")??throw new InvalidDataException("Explicit pinned barracks2 catalogue required."))
    : null;
var trainingStore=new TrainingStore(Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION")!,trainingRule,t1Rules,barracks2Limits,powerStore.ObserveTrainingClaim,countAdmission:trainingCountAdmission);
// Own rule local-troops-* (docs/local-rules/troops.md) only via ROK_LOCAL_GAME_RULES.
if(LocalGameRules.Current?.Troops is { } localTroops)
    trainingStore.EnableLocalTroops(LocalTroopRules.FromOriginal((recoveryRules??throw new InvalidDataException("Local troop rules require recovered original inputs")).Input,localTroops),
        powerStore.ObserveLocalTroops);
builder.Services.AddSingleton(trainingStore);
// Own rule local-hospital-v1 (docs/local-rules/hospital.md) only via ROK_LOCAL_GAME_RULES.
var hospitalSettings=LocalGameRules.Current?.Hospital;
if(hospitalSettings is not null && !trainingStore.LocalTroops)throw new InvalidDataException("local-hospital-v1 requires the local troop rules (troops section)");
using var hospitalStore=hospitalSettings is null?null:new LocalHospitalStore(Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION")!,
    new LocalHospitalRules(recoveryRules!.Input,hospitalSettings),buildingSpeedups,powerStore.ObserveLocalTroops);
if(hospitalStore is not null)
{
    LocalHospitalService.Current=hospitalStore;trainingStore.HospitalView=LocalHospitalStore.View;
    builder.Services.AddHostedService<LocalHospitalSimulation>();
}
// Explicit test fixture "multiplayer" (docs/local-rules/multiplayer-fixture.md): disposable clone only,
// the composed stores with a manual clock; no listener, hosted service or client starts.
if(Environment.GetEnvironmentVariable("ROK_MULTIPLAYER_FIXTURE") is {} multiplayerFixture)
{
    var fixtureConnection=Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION")!;
    MultiplayerFixture.Run(multiplayerFixture,Environment.GetEnvironmentVariable("ROK_MULTIPLAYER_FIXTURE_OUTPUT")??throw new InvalidDataException("ROK_MULTIPLAYER_FIXTURE_OUTPUT required"),
        fixtureConnection,constructionRules,cityRules,powerStore,buildingSpeedups,clock=>
        {
            var fixtureTraining=new TrainingStore(fixtureConnection,trainingRule,t1Rules,barracks2Limits,powerStore.ObserveTrainingClaim,clock,countAdmission:trainingCountAdmission);
            if(LocalGameRules.Current?.Troops is { } fixtureTroops)
                fixtureTraining.EnableLocalTroops(LocalTroopRules.FromOriginal(recoveryRules!.Input,fixtureTroops),powerStore.ObserveLocalTroops);
            return fixtureTraining;
        },equipmentStore,techniqueRules,LocalGameRules.Current?.Troops is { } researchTroops?LocalTroopRules.FromOriginal(recoveryRules!.Input,researchTroops):null,commanderStore,
        name=>recoveryRules is not null?recoveryRules.Input.Table(name):newCharacterCatalogue.Value(name),worldConfig?.Placement,allianceStore);
    return;
}
if(Environment.GetEnvironmentVariable("ROK_ENABLE_T1_TRAINING_CANCEL")=="1")
{
    var cancelPolicy=NativeTrainingCancellationPolicy.LoadOriginal(
        Environment.GetEnvironmentVariable("ROK_TRAINING_CANCEL_LUA_ARCHIVE")??throw new InvalidDataException("Explicit original cancellation Lua archive required."),
        Environment.GetEnvironmentVariable("ROK_TRAINING_CANCEL_COMMON_ARCHIVE")??throw new InvalidDataException("Explicit original cancellation common archive required."),
        Environment.GetEnvironmentVariable("ROK_PROTOCOL_SCHEMA_PATH")??throw new InvalidDataException("Explicit original cancellation schema required."));
    builder.Services.AddSingleton(new NativeTrainingCancellationStore(Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION")!,cancelPolicy,countAdmission:trainingCountAdmission));
}
builder.Services.AddHostedService<NativeTrainingSimulation>();
builder.Services.AddSingleton(roleServer);
if(postgresProfiles is not null)builder.Services.AddSingleton(provider=>new NativeDispatcherDirectory(provider.GetRequiredService<VersionedProtocolAdapter>(),provider.GetRequiredService<NativeWorldClock>(),postgresProfiles.Actors,roleServer,postgresProfiles.SelectedActor));
if(postgresProfiles is not null)
{
    builder.Services.AddSingleton(postgresProfiles.Tasks);
    builder.Services.AddHostedService<PostgresSimulationService>();
}
// local-mail-v1 (docs/local-rules/mail.md): only with the "mail" section of ROK_LOCAL_GAME_RULES.
if(LocalMailRules.Current is { } mailRules && Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION") is string mailConnection)
    builder.Services.AddSingleton(provider=>new LocalMailStore(mailConnection,mailRules,
        LocalMailCatalogue.Load(Environment.GetEnvironmentVariable("ROK_CONSTRUCTION_CATALOG")??throw new InvalidDataException("Original catalogue required for mail templates")),
        provider.GetRequiredService<VersionedProtocolAdapter>().Encode,buildingSpeedups?.Inventory));
// local-marches-v1 (docs/local-rules/marches.md): needs the shared world map and the "marches" section.
if(LocalMarchSettings.Current is { } marchSettings && worldConfig is not null && Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION") is string marchConnection)
{
    var marchRules=LocalMarchRules.FromTables(name=>recoveryRules is not null?recoveryRules.Input.Table(name):newCharacterCatalogue.Value(name),marchSettings);
    builder.Services.AddSingleton(provider=>
    {
        var service=new LocalMarchService(marchConnection,marchRules,provider.GetRequiredService<WorldMapService>(),provider.GetRequiredService<VersionedProtocolAdapter>(),
            provider.GetService<LocalMailStore>(),logger:provider.GetRequiredService<ILogger<LocalMarchService>>());
        service.Initialize();
        // local-combat-v1 (docs/local-rules/combat.md): barbarians, battles and battle reports on the march engine.
        if(LocalCombatSettings.Current is { } combatSettings)
        {
            var combatRules=LocalCombatRules.FromTables(name=>recoveryRules is not null?recoveryRules.Input.Table(name):newCharacterCatalogue.Value(name),combatSettings);
            LocalWorldPve.ExtendCombat(combatRules,name=>recoveryRules is not null?recoveryRules.Input.Table(name):newCharacterCatalogue.Value(name)); // local-world-pve-v1 event barbarians
            var combatRewards=new LocalRewardGranter(marchConnection,combatRules.Items.Contains,buildingSpeedups?.Inventory);
            service.EnableCombat(combatRules,combatRewards,LocalHospitalService.Current,LocalCommanderService.Current,provider.GetService<LocalMailStore>());
            // local-pvp-v1 (docs/local-rules/pvp.md): attacks on cities/marches/gatherers, garrison, rallies, wall, shields.
            if(LocalPvpSettings.Current is { } pvpSettings)
                service.EnablePvp(LocalPvpRules.FromTables(name=>recoveryRules is not null?recoveryRules.Input.Table(name):newCharacterCatalogue.Value(name),pvpSettings,combatRules),
                    provider.GetService<LocalMailStore>());
        }
        // local-alliance-territory-v1: construction marches, territory layer of the world map (needs local-pvp-v1).
        if(provider.GetService<LocalAllianceStore>() is {Rules.Territory:not null} territoryStore)
        {
            if(service.Pvp is null)throw new InvalidDataException("local-alliance-territory-v1 requires the pvp section");
            service.EnableTerritory(territoryStore);
        }
        // local-alliance-troop-marks-v1: MapTroop.TroopMark from the alliance map markers (social.marks).
        if(provider.GetService<LocalAllianceStore>() is {Rules.Social.Settings.Marks:true} markStore)LocalMarchService.TroopMarkPayload=markStore.TroopMarkPayload;
        LocalMarchService.Current=service;return service;
    });
    builder.Services.AddHostedService<LocalMarchSimulation>();
}
// local-scout-v1 (docs/local-rules/scouts.md): persistent fog, scout camp slots, exploration; needs the shared world map.
if(LocalScoutSettings.Current is { } scoutSettings && worldConfig is not null && Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION") is string scoutConnection)
{
    var campRows=(recoveryRules is not null?recoveryRules.Input.Table("buildingfunction_scoutcamp"):newCharacterCatalogue.Value("buildingfunction_scoutcamp"))
        .ToDictionary(r=>r["Level"].GetInt32(),r=>new LocalScoutCamp(r["Level"].GetInt32(),r["Scout"].GetInt32(),r["GroupSize"].GetInt32(),r["SpeedBuff"].GetDouble()));
    var scoutFog=new LocalFogStore(scoutConnection,scoutSettings.OpenRadiusCells,scoutSettings.Revision);
    LocalQuestState.DiscoveryServed=scoutSettings.Discovery is not null; // local-world-discovery-v1 quest conditions 22/24/25
    builder.Services.AddSingleton(provider=>
    {
        var scoutWorld=provider.GetRequiredService<WorldMapService>();
        var service=new LocalScoutService(scoutConnection,scoutSettings,campRows,scoutFog,scoutWorld);
        if(scoutSettings.BlockRelocateWhileOut)scoutWorld.RelocationBlock=c=>service.AnyOut(c)?LocalScoutService.RelocateHaveScout:null;
        if(scoutSettings.ClosedFog)scoutWorld.FogOpenAt=(c,x,y)=>scoutFog.IsOpen(c,x,y);
        // local-scout-target-v1: scouting foreign cities needs local-pvp-v1 (shield, wall, troops) and the mail reports.
        // Without them target scouting stays refused (ApiCommAck 8) as in local-scout-v1.
        if(scoutSettings.Targets is not null && provider.GetService<LocalMarchService>() is {Pvp:not null} scoutMarches && provider.GetService<LocalMailStore>() is { } scoutMail)
        {
            scoutMarches.ScoutTowerHp=LocalMarchService.ReadTowerHp(name=>recoveryRules is not null?recoveryRules.Input.Table(name):newCharacterCatalogue.Value(name));
            service.Targets=scoutMarches;service.Mail=scoutMail;
        }
        // local-world-discovery-v1 (docs/local-rules/scouts.md): villages, caves, auto exploration, fog items, object scouting.
        if(scoutSettings.Discovery is { } discoverySettings)
        {
            Dictionary<string,System.Text.Json.JsonElement>[] DiscoveryTable(string name)=>recoveryRules is not null?recoveryRules.Input.Table(name):newCharacterCatalogue.Value(name);
            var discovery=new LocalDiscovery(discoverySettings,LocalDiscovery.LoadPoints(discoverySettings.PointsFile),DiscoveryTable,
                provider.GetRequiredService<VersionedProtocolAdapter>().Encode);
            var discoveryItems=DiscoveryTable("items_items").Select(r=>r["ID"].GetInt32()).ToHashSet();
            discovery.Granter=new LocalRewardGranter(scoutConnection,discoveryItems.Contains,buildingSpeedups?.Inventory);
            var discoveryGranter=discovery.Granter;var itemsBookable=buildingSpeedups?.Inventory is not null;
            discovery.Admitted=l=>discoveryGranter.Admitted(l) && (l.Type==1 || itemsBookable); // items only with the item continuation
            service.Discovery=discovery;
            service.Mail??=provider.GetService<LocalMailStore>();
            scoutWorld.DiscoveryProvider=service.View;
        }
        LocalScoutService.Current=service;return service;
    });
    builder.Services.AddHostedService<LocalScoutSimulation>();
    // ApiFogReq answers with the persistent raster (intro included); closed=false keeps the all-open raster.
    if(scoutSettings.ClosedFog)LocalFteHooks.Fog=(character,x,y)=>scoutFog.Raster(character,x,y);
}
// local-events-v1 (docs/local-rules/events.md): only with the "events" section of ROK_LOCAL_GAME_RULES.
if(LocalEventSettings.Current is { } eventSettings && Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION") is string eventConnection)
{
    var eventTables=LocalEventCatalog.OriginalTables(Environment.GetEnvironmentVariable("ROK_CONSTRUCTION_CATALOG")??throw new InvalidDataException("Original catalogue required for events"));
    var eventRewards=new LocalRewardGranter(eventConnection,eventTables.Items.Contains,eventSettings.ItemRewards?buildingSpeedups?.Inventory:null);
    var eventBus=eventSettings.ProgressBus?new LocalProgressBus(eventConnection,eventTables.Tiers):null;
    LocalProgressBus.Current=eventBus;
    LocalEventService.Current=new LocalEventStore(eventConnection,LocalEventCatalog.Load(eventSettings.CatalogPath,eventRewards.Admitted,eventTables.Rewards),eventRewards,eventBus)
        {Power=(account,character)=>powerStore.Read(account,character).Total,UnitTiers=eventTables.Tiers}; // local-events-v2 power/kill facts
}
// Own rule local-commander-space-v1 (docs/local-rules/commanders.md): profile commander slots, LocalBuffs source "hero_space".
if(LocalCommanderSpaceSettings.Current is not null && recoveryRules is not null)
{
    LocalCommanderSpace.Current=new LocalCommanderSpace(Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION")!,name=>recoveryRules.Input.Table(name))
        {Power=(account,character)=>powerStore.Read(account,character).Total};
    Rok.Persistence.LocalBuffs.ConfigureHeroSpace(LocalCommanderSpace.Current.BuffEntries);
}
// Own rule local-share-v1 (docs/local-rules/share-service.md): shared commander/city/layout chat cards open (snapshots by key).
if(LocalShareSettings.Current is not null && Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION") is string shareConnection)
    LocalShareService.Current=new LocalShareStore(shareConnection);
// Own rule local-city-design-v1 (docs/local-rules/city-design-community.md): local community store for city layouts.
if(LocalCityDesignSettings.Current is { } designSettings && Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION") is string designConnection)
{
    LocalCityDesignService.Current=new LocalCityDesignStore(designConnection);
    Console.WriteLine("City design community "+LocalCityDesignService.Revision+" active (publish layout shares: "+designSettings.PublishLayoutShares+
        ", max results "+designSettings.MaxResults+", recommendations "+designSettings.RecommendCount+
        (designSettings.EnableForumUpload?", forum upload "+LocalForumSdk.Revision+" on":"")+")");
}
// local-arena-v1 (docs/local-rules/sunset-canyon.md): Sunset Canyon on the shared battle formula (needs "combat").
if(LocalArenaSettings.Current is { } arenaSettings && LocalCombatSettings.Current is { } arenaCombatSettings &&
   Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION") is string arenaConnection)
{
    Dictionary<string,System.Text.Json.JsonElement>[] ArenaTable(string name)=>recoveryRules is not null?recoveryRules.Input.Table(name):newCharacterCatalogue.Value(name);
    var arenaRules=new LocalArenaRules(arenaSettings,LocalCombatRules.FromTables(ArenaTable,arenaCombatSettings),ArenaTable);
    var arenaItems=ArenaTable("items_items").Select(r=>r["ID"].GetInt32()).ToHashSet();
    LocalArenaStore.Install(new LocalArenaStore(arenaConnection,arenaRules,new LocalRewardGranter(arenaConnection,arenaItems.Contains,buildingSpeedups?.Inventory))
        {PowerOf=(account,character)=>powerStore.Read(account,character).Total,Alliances=allianceStore});
}
// local-amber-trials-v1: Daybreak Trials (arena_pve canyon PvE) on the Sunset Canyon formula; needs the arena store above.
if(endgameStore is {Settings.Amber:{Enabled:true,Trials:true}} && LocalArenaStore.Current is { } trialsArena)
    LocalAmberTrials.Install(new LocalAmberTrials(LocalAmberTrialsRules.FromTables(name=>recoveryRules is not null?recoveryRules.Input.Table(name):newCharacterCatalogue.Value(name),trialsArena.Rules.Combat),endgameStore,trialsArena));
// local-lyceum-v1 (docs/local-rules/lyceum.md): Lyceum of Wisdom daily quiz.
if(LocalLyceumSettings.Current is { } lyceumSettings && Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION") is string lyceumConnection)
{
    Dictionary<string,System.Text.Json.JsonElement>[] LyceumTable(string name)=>recoveryRules is not null?recoveryRules.Input.Table(name):newCharacterCatalogue.Value(name);
    var lyceumItems=LyceumTable("items_items").Select(r=>r["ID"].GetInt32()).ToHashSet();
    LocalLyceumStore.Install(new LocalLyceumStore(lyceumConnection,new LocalLyceumRules(lyceumSettings,LyceumTable),
        new LocalRewardGranter(lyceumConnection,lyceumItems.Contains,buildingSpeedups?.Inventory)){Alliances=allianceStore});
}
// local-item-use-v1 (docs/local-rules/items.md): chests, choice chests, action point items, rename cost; only with "itemUse".
if(LocalItemUseSettings.Current is { } itemUseSettings && Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION") is string itemUseConnection)
{
    var itemUseInput=recoveryRules?.Input??throw new InvalidDataException("local-item-use-v1 requires the original rule input");
    var itemUseInventory=buildingSpeedups?.Inventory??throw new InvalidDataException("local-item-use-v1 requires the item continuation (ROK_RECOVERY_RULE_EXTENSIONS)");
    var itemUseRules=new LocalItemUseRules(itemUseInput);
    if(LocalWarBookStore.Current is { } chestBooks)itemUseRules.AdmitWarBookChests(chestBooks.Rules.IsWarBook); // local-warbooks-v1 chests
    var renameGems=itemUseInput.Table("gdconst_const").Where(r=>r["Key"].GetString()=="ITM_Change_Name_Gem").Select(r=>r["Value"].GetInt64()).Single();
    LocalItemUseStore.Current=new LocalItemUseStore(itemUseSettings,itemUseRules,new LocalRewardGranter(itemUseConnection,itemUseRules.Items.ContainsKey,itemUseInventory),renameGems);
    // local-item-buffs-v1 (docs/local-rules/items.md): buff items (OpType 4) as LocalBuffs source "item".
    if(LocalItemBuffSettings.Current is { } itemBuffSettings)
    {
        LocalItemBuffStore.Current=new LocalItemBuffStore(itemUseConnection,itemBuffSettings,new LocalItemBuffRules(itemUseInput));
        Rok.Persistence.LocalBuffs.ConfigureItems(LocalItemBuffStore.Current.BuffEntries);
    }
    // local-city-skins-v2 (docs/local-rules/items.md): castle skins and the other city decoration categories plus chat
    // bubbles (OpType 28/35/101), MapCastle/MapSquare skin fields, LocalBuffs source "skin".
    if(LocalCitySkinSettings.Current is { } citySkinSettings)
    {
        LocalCitySkinStore.Current=new LocalCitySkinStore(itemUseConnection,citySkinSettings,new LocalCitySkinRules(itemUseInput,LocalAvatarSettings.Current is not null));
        Rok.Persistence.LocalBuffs.ConfigureSkins(LocalCitySkinStore.Current.BuffEntries);
        // local-avatars-v1 (docs/local-rules/items.md, "Avatar und Avatarrahmen"): avatar/frame unlocks (skins of the
        // collection categories), ApiReAvatarReq, the chosen avatar string for every viewer (LocalAvatar.Resolver).
        if(LocalAvatarSettings.Current is { } avatarSettings)
        {
            LocalAvatarStore.Current=new LocalAvatarStore(itemUseConnection,avatarSettings,new LocalAvatarRules(itemUseInput),LocalCitySkinStore.Current);
            LocalAvatar.Resolver=LocalAvatarStore.Current.Effective;
        }
    }
    else if(LocalAvatarSettings.Current is not null)throw new InvalidDataException("local-avatars-v1 requires citySkins");
}
if (Environment.GetEnvironmentVariable("ROK_ENABLE_SOCKET_PROBES") != "0")
{
    builder.Services.AddHostedService<ScoutFeatureSocket>();
    if(lgimStore is not null)builder.Services.AddHostedService<LocalLgimService>();
    builder.Services.AddHostedService<LocalDnsService>();
}
builder.Services.Configure<HostOptions>(options=>options.ShutdownTimeout=TimeSpan.FromSeconds(20));
builder.Services.AddHostedService<OwnedGracefulControl>();
var app = builder.Build();
// local-scout-v1: the socket reads LocalScoutService.Current; resolve it with the host (also for checks without hosted services).
if(LocalScoutSettings.Current is not null)_=app.Services.GetService<LocalScoutService>();
// local-ark-v1: result rewards as claimable system mails when local-mail-v1 is on (otherwise booked directly).
if(LocalArkService.Current is { } arkMailTarget)arkMailTarget.Mail=app.Services.GetService<LocalMailStore>();
if(LocalCeroliService.Current is { } ceroliMailTarget)ceroliMailTarget.Mail=app.Services.GetService<LocalMailStore>(); // local-ceroli-v1 reward mail
// Refused building/upgrade/training/research commands: API, type, position, reason (no identities).
var rejectionLogger=app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Rok.StoreRejections");
Rok.Persistence.LocalRejectionLog.Configure((api,detail,reason)=>rejectionLogger.LogInformation("Store refused {Api} {Detail}: {Reason}",api,detail,reason));
NativeSdkInitialization.MapFromEnvironment(app);
// Own rule local-sdk-services-v1, only via ROK_LOCAL_GAME_RULES (sdkServices.enabled).
LocalSdkSideServices.Map(app,LocalGameRules.Current?.SdkServices,Environment.GetEnvironmentVariable("ROK_CONSTRUCTION_CATALOG"));
using var httpRoles = new NativeHttpRoles(sdkIssuer,
    rulesPath,
    Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION"), legacyStore,
    nativeProfile == "world-sandbox" ? "LocalWorldTester" : "LocalTester",
    app.Services.GetRequiredService<ILogger<NativeHttpRoles>>(),roleServer);
var roleLogin=new NativeHttpRoleLoginV520(sdkIssuer,roleServer,postgresProfiles,app.Services.GetRequiredService<ILogger<NativeHttpRoleLoginV520>>());
var registration=new NativeHttpRegistrationV520(sdkIssuer,roleServer,postgresProfiles,app.Services.GetRequiredService<ILogger<NativeHttpRegistrationV520>>());
accountLog=message=>app.Logger.LogInformation("Local accounts: {Message}",message);
LocalSdkCredentials? LegacyCredential(int port)=>accountStore is not null && (!accountRules.LegacyPortProfiles || postgresProfiles?.IsOpenPort(port)==true)?null:
    postgresProfiles?.Credential(port)??sdkIssuer.Current;
string AccountsConfig(int port)=>accountStore is null?"__ACCOUNTS_CONFIG__":
    LocalSdkPage.AccountsConfig(accountRules,LegacyCredential(port) is not null,accountPrefill.For(port));
if(accountStore is not null)
{
    var accountEndpoints=new LocalAccountEndpoints(accountStore,sdkIssuer,app.Logger);
    app.MapPost("/local/account/login",(HttpContext context,LocalAccountRequest request)=>accountEndpoints.Login(context,request));
    app.MapPost("/local/account/register",(HttpContext context,LocalAccountRequest request)=>accountEndpoints.Register(context,request));
}

app.Use(async (context, next) =>
{
    // Never log query strings or dynamic path segments: they may contain device IDs.
    var segments = (context.Request.Path.Value ?? "").Split('/', StringSplitOptions.RemoveEmptyEntries)
        .Take(4).Select(segment => Regex.IsMatch(segment, "^[A-Za-z_-]{1,16}$") ? segment : "{value}");
    var route = "/" + string.Join('/', segments);
    var host = context.Request.Host.Host;
    if (!Regex.IsMatch(host, "^[A-Za-z0-9.-]{1,80}$")) host = "other";
    await next();
    var extension = Path.GetExtension(context.Request.Path.Value ?? "").ToLowerInvariant();
    if (!Regex.IsMatch(extension, "^\\.[a-z]{1,8}$")) extension = "none";
    var safeFile = Path.GetFileName(context.Request.Path.Value ?? "");
    if (!Regex.IsMatch(safeFile, "^[A-Za-z_]{1,20}\\.txt$")) safeFile = "other";
    app.Logger.LogInformation("HTTPS request {Method} {Host} {Route} status={Status} extension={Extension} file={SafeFile} pathLength={Length}",
        context.Request.Method, host, route, context.Response.StatusCode, extension,
        safeFile, context.Request.Path.Value?.Length ?? 0);
});

app.MapMethods("/get/urls", ["GET", "POST"], (HttpContext context) =>
{
    var launcherGet = HttpMethods.IsGet(context.Request.Method) && launcherFixture is not null;
    if(chfTextFix is null)app.Logger.LogInformation("Served local /get/urls bootstrap mode={Mode}", launcherGet ? "launcher-manifest" : "game");
    else app.Logger.LogInformation("Served local /get/urls bootstrap mode={Mode} chfVersion={ChfVersion}", launcherGet ? "launcher-manifest" : "game", launcherGet ? "unchanged" : chfTextFix.Version);
    return Results.Text(launcherGet ? launcherFixture! : fixture, "application/json");
});
LocalChfTextFix.Map(app,chfTextFix,chfAddrFixture,app.Logger);
LocalShareService.Map(app,chfAddrFixture); // local-share-v1: GET /local-share/city/<key> on the CHF origin
// local-forum-sdk-v1 (test switch cityDesignCommunity.enableForumUpload): forum config/badge, LIM/OSS cover upload, local forum page.
LocalForumSdk.Map(app,chfAddrFixture,chatMedia);
// local-arena-v1: reward mails (local-mail-v1) and the optional replay download on the CHF host (arena.replay).
if(LocalArenaStore.Current is { } arenaStore)
{
    var arenaWire=new LocalArenaWire(app.Services.GetRequiredService<VersionedProtocolAdapter>(),arenaStore);
    arenaStore.Mail=app.Services.GetService<LocalMailStore>();
    arenaStore.RewardBody=arenaWire.RewardMailBody;
    // The expedition answers 7603 when its battle menu is on; the Sunset Canyon row and ticket fields ride along.
    LocalBattleMenu.Register((character,_)=>arenaWire.MenuEntry(character));
    LocalBattleMenu.RegisterFields(arenaWire.MenuFields);
    LocalArenaWire.ReplayBase=arenaStore.Settings.Replay?LocalArenaWire.ReplayBaseFromFixture(chfAddrFixture,arenaStore.Settings):null;
    if(LocalArenaWire.ReplayBase is not null)
        app.MapGet(LocalArenaWire.ReplayPath+"{key}",(string key)=>System.Text.RegularExpressions.Regex.IsMatch(key,"^f[0-9a-f]{32}$") && arenaStore.Replay(key) is { } replay
            ?Results.Bytes(replay,"application/octet-stream"):Results.NotFound());
    // local-amber-trials-v1: Daybreak Trials replays on the same base (FightId URL of the manual fight).
    if(LocalArenaWire.ReplayBase is not null && LocalAmberTrials.Current is { } trialsReplays)
        app.MapGet(LocalAmberTrialsWire.ReplayPath+"{key}",(string key)=>System.Text.RegularExpressions.Regex.IsMatch(key,"^t[0-9a-f]{32}$") && trialsReplays.Replay(key) is { } replay
            ?Results.Bytes(replay,"application/octet-stream"):Results.NotFound());
}
if(chfTextFix is not null)app.Logger.LogInformation("CHF text fix {Revision} active: version={Version} files={Files}",LocalChfTextFix.Revision,chfTextFix.Version,chfTextFix.Describe());
foreach(var warning in chfTextFix?.Warnings??[])app.Logger.LogWarning("CHF text fix: {Warning}",warning);
app.MapGet("/get/roles", (Func<HttpContext, Task<IResult>>)httpRoles.Get);
app.MapGet("/login/role",(Func<HttpContext,Task<IResult>>)roleLogin.Select);
app.MapGet("/register/role",(Func<HttpContext,Task<IResult>>)registration.Register);
app.MapGet("/version_map.txt", () =>
{
    var path = Environment.GetEnvironmentVariable("ROK_VERSION_MAP_PATH")
        ?? @"..\ROK_Local_Test\Rise of Kingdoms Game\version_map.txt";
    return File.Exists(path)
        ? Results.File(path, "text/plain")
        : Results.NotFound();
});
if(Environment.GetEnvironmentVariable("ROK_NATIVE_CONTENT_CATALOG") is string contentCatalog)
{
    var contentFiles=new NativeContentFiles(contentCatalog,app.Logger);
    app.MapGet("/native-content/{**name}",(HttpContext context,string? name)=>contentFiles.Get(context,name));
    // The original PC launcher requests its own manifest at the directory root.
    // It uses the same pinned catalog/handle contract; an absent entry stays 404.
    app.MapGet("/launcher_version_map.txt",(Func<HttpContext,Task<IResult>>)((HttpContext context)=>contentFiles.Get(context,"launcher_version_map.txt")));
    // Native patch fallback requests the full launcher at the directory root.
    // Resume ranges use the same fully verified, immutable read handle.
    app.MapGet("/launcher.exe",(Func<HttpContext,Task<IResult>>)((HttpContext context)=>contentFiles.Get(context,"launcher.exe",enableRangeProcessing:true)));
    app.MapGet("/patchs/{**name}",(HttpContext context,string? name)=>contentFiles.Get(context,"patchs/"+name));
}
app.MapGet("/health", () => Results.Json(new { status = "local", version = "1.1.12.20", runtimeMode = "regular-world", diagnosticFixtureRequired = false, nativeTraining = true, nativeCurrentPower = true, nativeLocalPowerPeak = true, nativeHeroXpPeak = true, nativeHeroSkillPeak = true, nativeHeroTalentPeakCandidate = true, nativeHeroTalentPeakAccepted = false, nativeHospitalCandidate = true, nativeHospitalAccepted = false, nativeHospitalUpgradeCandidate = true, nativeCityUpgradeCandidate = true, nativeFarmConstructionCandidate = true, nativeMillConstructionCandidate = true, nativeNormalQuestCandidate = true,nativeQuestItemsCandidate = true,nativeQuestKernelCandidate = true, nativeBuildingQuestKernelCandidate = true, nativeResourceQuestLedgerCandidate = true, nativeCommonQuestClaimLedgerCandidate = true, nativeReconnectFaultCandidate = true, nativeClockInitializationCandidate = true, nativeRequiredWorldDefaultsCandidate = true, nativeCoordinateRouteAdapterCandidate = true, nativeScoutConstructionCandidate = true, nativeCoordinateGameplayAccepted = false, nativeQuestRewardAccepted = false, originalServerEntitlementRulesAccepted = false, nativeMillConstructionAccepted = false, nativeFarmConstructionAccepted = false, nativeProductionAccepted = false, localResourceProduction = productionStore is not null, nativeCityUpgradeAccepted = false, nativeHospitalUpgradeAccepted = false, historicalOriginalPowerPeakAccepted = false, originalServerPowerAggregationAccepted = false, globalRevision = trainingRule.Revision }));
app.MapGet("/", (HttpContext context) =>
{
    context.Response.Headers.CacheControl = "no-store";
    return context.Request.Host.Host is "lim-pc.lilithgame.com" or "127.0.0.1"
        ? Results.Text(LocalSdkPage.Html.Replace("__SERVER_SESSION__",LegacyCredential(context.Connection.LocalPort)?.RunId??Guid.NewGuid().ToString("N")), "text/html; charset=utf-8") : Results.NotFound();
});
app.MapGet("/local-sdk.js", (HttpContext context) =>
{
    context.Response.Headers.CacheControl = "no-store";
    var credential=LegacyCredential(context.Connection.LocalPort);
    return Results.Text(LocalSdkPage.JavaScript.Replace("__SERVER_SESSION__", credential?.RunId??Guid.NewGuid().ToString("N"))
        .Replace("app_uid:1", "app_uid:"+(credential?.AppUid??"0"))
        .Replace("__SERVER_APP_TOKEN__",credential?.Token??"")
        .Replace("__SERVER_APP_TOKEN_EXPIRES__",(credential?.ExpiresAt.ToUnixTimeSeconds()??0).ToString(System.Globalization.CultureInfo.InvariantCulture))
        .Replace("__ACCOUNTS_CONFIG__",AccountsConfig(context.Connection.LocalPort)), "application/javascript");
});
app.MapPost("/local/sdk-observation", (SdkObservation observation) =>
{
    if (!Regex.IsMatch(observation.Stage ?? "", "^[a-z-]{1,32}$") ||
        !Regex.IsMatch(observation.Code ?? "", "^[a-zA-Z0-9_-]{0,40}$")) return Results.BadRequest();
    app.Logger.LogInformation("Original SDK page: {Stage}, code={Code}", observation.Stage, observation.Code);
    return Results.Ok();
});
if(legacyStore is not null){
app.MapPost("/local/login", (LoginRequest request, LocalStore store) =>
{
    var nickname = request.Nickname?.Trim() ?? "";
    return nickname.Length is < 1 or > 24 || nickname.Any(c => !char.IsLetterOrDigit(c) && c != '_' && c != '-')
        ? Results.BadRequest(new { code = "invalid_nickname" })
        : Results.Ok(store.Login(nickname));
});
app.MapGet("/local/city/{accountId}", (string accountId, LocalStore store) =>
    store.City(accountId) is { } city ? Results.Ok(city) : Results.NotFound());
app.MapPost("/local/city/{accountId}/upgrade", (string accountId, LocalStore store) =>
{
    var result = store.UpgradeCityHall(accountId);
    return result.Success ? Results.Ok(result) : Results.BadRequest(result);
});
app.MapGet("/local/world", () => Results.Ok(new
{
    width = 5,
    height = 5,
    nodes = new[] { new { id = "field-1", kind = "food", x = 2, y = 3, reward = 50 } }
}));
app.MapPost("/local/world/{accountId}/gather/{nodeId}", (string accountId, string nodeId, LocalStore store) =>
{
    var result = store.Gather(accountId, nodeId);
    return result.Success ? Results.Ok(result) : Results.BadRequest(result);
});
}
if(args.Length==3 && args[0]=="--new-character-component-check")
{
    await NewCharacterComponentChecks.Run(app.Services,postgresProfiles!,args[1],args[2]);
    return;
}
if(args.Length==3 && args[0]=="--fresh-start-check")
{
    // feature/fresh-start: empty database -> account -> character -> FTE -> city; no listener.
    if(accountStore is null || postgresProfiles is null)throw new InvalidOperationException("Fresh-start check requires enabled local accounts");
    Environment.ExitCode=await FreshStartComponentChecks.Run(app.Services,postgresProfiles,accountStore,sdkIssuer,args[1],args[2],
        httpRoles.Get,registration.Register,roleLogin.Select)?0:1;
    return;
}
if(Environment.GetEnvironmentVariable("ROK_MULTIPLAYER_FIXTURE_VERIFY") is string fixtureVerifyOutput)
{
    // Disposable copy of a multiplayer fixture: real host start (hosted services, HTTPS listeners,
    // no gateway socket), gateway login of every SDK profile, then a regular stop. No client.
    if(postgresProfiles is null)throw new InvalidOperationException("Fixture verification requires PostgreSQL profiles");
    await app.StartAsync();
    var fixtureVerified=MultiplayerFixture.Verify(fixtureVerifyOutput,app.Services,postgresProfiles,sdkIssuer,
        app.Services.GetRequiredService<NativeDispatcherDirectory>(),powerStore,trainingStore);
    await Task.Delay(TimeSpan.FromSeconds(10)); // simulations tick once on the fixture state
    await app.StopAsync();
    Environment.ExitCode=fixtureVerified?0:1;return;
}
if(Environment.GetEnvironmentVariable("ROK_ACCOUNTS_SELF_CHECK") is string accountCheckOutput)
{
    // Component checks on the composed host; no listener or hosted service starts.
    if(accountStore is null || postgresProfiles is null)throw new InvalidOperationException("Account self-check requires enabled local accounts");
    var accountChecksPassed=await AccountComponentChecks.Run(accountCheckOutput,app.Services,postgresProfiles,sdkIssuer,accountStore,
        app.Services.GetRequiredService<NativeDispatcherDirectory>(),powerStore,Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION")!,
        httpRoles.Get,registration.Register,roleLogin.Select);
    Environment.ExitCode=accountChecksPassed?0:1;return;
}
app.Run();

record SdkObservation(string Stage, string Code);
