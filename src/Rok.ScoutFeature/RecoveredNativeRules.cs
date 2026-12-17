using System.Text.Json;
using Rok.ProtocolInputs;
using Rok.ConstructionV231;
using Rok.CityUpgradeV286;
using Rok.ResourceBuildingsV346;
using Rok.TrainingV105;

// Reconstructs the retained candidate's bounded policies from verified original
// rows. Existing historical-witness loaders remain strict and unchanged.
// This is an explicit recovery candidate, requiring a new native feature gate.
public sealed class RecoveredNativeRules
{
    private readonly VerifiedNativeRuleInput _input;
    internal VerifiedNativeRuleInput Input => _input;
    public ConstructionRules BaseConstruction { get; }
    public ConstructionRules Construction { get; private set; }
    public CityUpgradeRules CityUpgrades { get; private set; }
    public ResourceBuildingRules ResourceBuildings { get; private set; }
    public TrainingRule[] Training { get; }
    public bool SiegeAdmitted { get; private set; }
    public int[] ProgressionRows { get; private set; } = [];
    public int[] ShopConstructionRows { get; private set; } = [];
    public int[] OrdinaryMilitaryUpgradeRows { get; private set; } = [];
    public bool NativeGameplayAccepted => false;
    public bool OriginalQueueRulesKnown => false;

    // Existing callers remain opt-out; the integrator explicitly supplies the
    // new bounded policy bytes without modifying retained configurations.
    public RecoveredNativeRules(VerifiedNativeRuleInput input) : this(input, null) { }

    public RecoveredNativeRules(VerifiedNativeRuleInput input, byte[]? ordinaryMilitaryAdmission)
    {
        _input = input;
        var baseline = input.BaseConfiguration;
        var feature = input.FeatureConfiguration;
        var buildings = input.Table("building_Building", schemaZero: true)
            .ToDictionary(r => (r["Type"].GetInt32(), r["Level"].GetInt32()));
        var limits = input.Table("building_CountLimitNew", schemaZero: true).ToDictionary(r => r["ID"].GetInt32());
        // Hash-pinned snapshots define a local single queue, not an original
        // entitlement. Keep both origins and revisions in all durable jobs.
        BaseConstruction = new(baseline.GetProperty("revision").GetString()!, input.BaseSha256,
            input.CatalogSha256, 1, buildings, limits, [14, 28]);
        Construction = BaseConstruction with
        { Revision = feature.GetProperty("revision").GetString()!, GlobalHash = input.FeatureSha256, AdmittedTypes = [14, 28, 10, 11] };
        CityUpgrades = new(BaseConstruction with
        { Revision = feature.GetProperty("nativeBuildingUpgrades").GetProperty("revision").GetString()!, GlobalHash = input.FeatureSha256 }, [103, 602, 603, 104]);
        ResourceBuildings = new(BaseConstruction.Revision, input.BaseSha256, input.CatalogSha256, 1, buildings, limits, [2, 3]);
        Training = [TrainingRow(1), TrainingRow(2), TrainingRow(3)];
        var configuredTraining = baseline.GetProperty("nativeTrainingV87");
        if (Training[0].Food != configuredTraining.GetProperty("foodPerUnit").GetInt64() ||
            Training[0].Wood != configuredTraining.GetProperty("woodPerUnit").GetInt64() ||
            Training[0].Seconds != configuredTraining.GetProperty("secondsPerUnit").GetInt64() ||
            Training[0].Capacity != configuredTraining.GetProperty("capacity").GetInt32())
            throw new InvalidDataException("Retained Infantry configuration differs from original data");
        var extensionPath=Environment.GetEnvironmentVariable("ROK_RECOVERY_RULE_EXTENSIONS");
        if(extensionPath is not null)
        {
            var bytes=File.ReadAllBytes(extensionPath);using var document=JsonDocument.Parse(bytes);
            var root=document.RootElement;var policy=root.GetProperty("nativeRecoveryExtensions");
            if(root.GetProperty("clientBuild").GetString()!=VerifiedNativeProtocolInput.ClientVersion ||
               policy.GetProperty("revision").GetString()!="native-siege-workshop-t1-r1" ||
               policy.GetProperty("catalogueSha256").GetString()!=input.CatalogSha256 ||
               !policy.GetProperty("buildingRows").EnumerateArray().Select(x=>x.GetInt32()).SequenceEqual(new[]{1201}) ||
               !policy.GetProperty("trainingUnits").EnumerateArray().Select(x=>x.GetInt32()).SequenceEqual(new[]{4}) ||
               !policy.GetProperty("cityHallLevels").EnumerateArray().Select(x=>x.GetInt32()).SequenceEqual(new[]{4}) ||
               policy.GetProperty("overrides").GetArrayLength()!=0 || policy.GetProperty("originalQueueRulesAccepted").GetBoolean())
                throw new InvalidDataException("Explicit bounded original Siege/ordinary Hall4 admission required");
            var row=buildings[(12,1)];var city=input.Row("citysize_CitySize",("Age",2));
            if(row["ID"].GetInt32()!=1201 || row["PreType1"].GetInt32()!=1 || row["PreLevel1"].GetInt32()!=4 ||
               row["Food"].GetInt64()!=400 || row["Wood"].GetInt64()!=500 || row["BuildingTime"].GetInt64()!=2 ||
               row["Width"].GetInt32()!=7 || row["Length"].GetInt32()!=7 || row["Power"].GetInt64()!=5 ||
               limits[12]["Level_3"].GetInt32()!=0 || limits[12]["Level_4"].GetInt32()!=1 ||
               city["Level"].GetInt32()!=4 || city["Size"].GetInt32()!=45)
                throw new InvalidDataException("Original Siege/CitySize source row differs");
            var extensionHash=ConstructionRules.Hash(bytes);
            Construction=Construction with { AdmittedTypes=[..Construction.AdmittedTypes,12],
                CitySizes=new Dictionary<int,int>{{1,41},{2,41},{3,41},{4,45}},
                ExtensionRevision=policy.GetProperty("revision").GetString(),ExtensionHash=extensionHash };
            var ram=TrainingRow(4);
            if(ram.Food!=60 || ram.Wood!=60 || ram.Seconds!=15 || ram.Capacity!=20)
                throw new InvalidDataException("Original Ram terms differ");
            Training=[..Training,ram with {Revision=Construction.ExtensionRevision+":"+extensionHash+":unit4"}];
            SiegeAdmitted=true;
            if(root.TryGetProperty("nativeCityProgression",out var progression))
            {
                var admitted=progression.GetProperty("admittedUpgradeRows").EnumerateArray().Select(x=>x.GetInt32()).ToArray();
                if(progression.GetProperty("revision").GetString()!="native-hall5-prerequisites-r1" ||
                   progression.GetProperty("catalogueSha256").GetString()!=input.CatalogSha256 ||
                   !admitted.SequenceEqual(new[]{105,604,1402,1403,1404}) || progression.GetProperty("overrides").GetArrayLength()!=0 ||
                   progression.GetProperty("originalQueueRulesAccepted").GetBoolean())
                    throw new InvalidDataException("Explicit original Hall5 dependency admission required");
                foreach(var id in admitted)
                {
                    var target=buildings.Values.Single(r=>r["ID"].GetInt32()==id);
                    if(target["Schema"].GetInt32()!=0 || target["Enable"].GetInt32()!=1 || target["BuildingTime"].GetInt64()<1 ||
                       new[]{"LostLand","TimeLimit","Crystal","Amber","Gem","ItemType1","ItemCnt1","NeedBagItem"}.Any(k=>target[k].GetInt64()!=0))
                        throw new InvalidDataException("Unverified special city progression row");
                }
                var nextAge=input.Row("citysize_CitySize",("Age",3));
                if(nextAge["Level"].GetInt32()!=10)throw new InvalidDataException("Original Hall5 city age boundary differs");
                Construction=Construction with {CitySizes=new Dictionary<int,int>(Construction.CitySizes){{5,city["Size"].GetInt32()}}};
                CityUpgrades=CityUpgrades with {AdmittedRows=[..CityUpgrades.AdmittedRows,..admitted],Original=CityUpgrades.Original with {
                    Revision=progression.GetProperty("revision").GetString()!,GlobalHash=extensionHash,
                    ExtensionRevision=progression.GetProperty("revision").GetString(),ExtensionHash=extensionHash}};
                ProgressionRows=admitted;
                if(root.TryGetProperty("nativeShopCityProgression",out var shopCity))
                {
                    var upgrades=shopCity.GetProperty("admittedUpgradeRows").EnumerateArray().Select(x=>x.GetInt32()).ToArray();
                    var newBuildings=shopCity.GetProperty("constructionRows").EnumerateArray().Select(x=>x.GetInt32()).ToArray();
                    if(shopCity.GetProperty("revision").GetString()!="native-shop-city-chain-r1" ||
                       shopCity.GetProperty("catalogueSha256").GetString()!=input.CatalogSha256 ||
                       !upgrades.SequenceEqual(new[]{106,107,402,403,404,405,406,605,606,1502,1503,1504,1505,1506,1802,1803,1804,1805,1806,2802,2803,2804,2805}) ||
                       !newBuildings.SequenceEqual(new[]{401,1501,1801,2001}) ||
                       shopCity.GetProperty("overrides").GetArrayLength()!=0 || shopCity.GetProperty("originalQueueRulesAccepted").GetBoolean())
                        throw new InvalidDataException("Explicit original Hall7/Shop dependency admission required");
                    foreach(var id in upgrades.Concat(newBuildings))
                    {
                        var target=buildings.Values.Single(r=>r["ID"].GetInt32()==id);
                        if(target["Schema"].GetInt32()!=0 || target["Enable"].GetInt32()!=1 || target["BuildingTime"].GetInt64()<1 ||
                           new[]{"LostLand","TimeLimit","Crystal","Amber","Gem","ItemType1","ItemCnt1","NeedBagItem"}.Any(k=>target[k].GetInt64()!=0))
                            throw new InvalidDataException("Unverified special shop progression row");
                        if(newBuildings.Contains(id) && (target["Level"].GetInt32()!=1 || target["BuildingTime"].GetInt64()!=2 ||
                            !limits.ContainsKey(target["Type"].GetInt32()) || target["Width"].GetInt32()<1 || target["Length"].GetInt32()<1))
                            throw new InvalidDataException("Original ordinary shop dependency construction differs");
                    }
                    // Original Age2 spans Hall4 through9; no city-size transition at Hall6/7.
                    Construction=Construction with {
                        AdmittedTypes=[..Construction.AdmittedTypes,..newBuildings.Select(id=>id/100)],
                        CitySizes=new Dictionary<int,int>(Construction.CitySizes){{6,city["Size"].GetInt32()},{7,city["Size"].GetInt32()}}
                    };
                    CityUpgrades=CityUpgrades with {AdmittedRows=[..CityUpgrades.AdmittedRows,..upgrades],
                        Original=CityUpgrades.Original with {Revision=shopCity.GetProperty("revision").GetString()!,
                            ExtensionRevision=shopCity.GetProperty("revision").GetString()}};
                    ProgressionRows=[..ProgressionRows,..upgrades,..newBuildings];
                    ShopConstructionRows=newBuildings;
                    if(root.TryGetProperty("nativeResourceCityProgression",out var resourceCity))
                    {
                        var resourceUpgrades=resourceCity.GetProperty("admittedUpgradeRows").EnumerateArray().Select(v=>v.GetInt32()).ToArray();
                        var resourceConstructions=resourceCity.GetProperty("constructionRows").EnumerateArray().Select(v=>v.GetInt32()).ToArray();
                        if(resourceCity.GetProperty("revision").GetString()!="native-resource-hall10-chain-r1" ||
                           resourceCity.GetProperty("catalogueSha256").GetString()!=input.CatalogSha256 ||
                           !resourceUpgrades.SequenceEqual(new[]{108,109,110,202,203,204,205,206,207,407,408,409,607,608,609,902,903,904,905,906,907,1302,1303,1304,1305,1306,1307,1308,1309,1602,1603,1604,1605,1606,1607,1608,1807,1808,1809}) ||
                           !resourceConstructions.SequenceEqual(new[]{201,1301,1601}) ||
                           resourceCity.GetProperty("overrides").GetArrayLength()!=0 ||
                           resourceCity.GetProperty("originalQueueRulesAccepted").GetBoolean() ||
                           nextAge["Level"].GetInt32()!=10 || nextAge["Size"].GetInt32()!=49)
                            throw new InvalidDataException("Explicit original Hall10 resource dependency policy required");
                        foreach(var id in resourceUpgrades.Concat(resourceConstructions))
                        {
                            var target=buildings.Values.Single(r=>r["ID"].GetInt32()==id);
                            if(target["Schema"].GetInt32()!=0 || target["Enable"].GetInt32()!=1 || target["BuildingTime"].GetInt64()<1 ||
                               new[]{"LostLand","TimeLimit","Crystal","Amber","Gem","ItemType1","ItemCnt1","NeedBagItem"}.Any(k=>target[k].GetInt64()!=0))
                                throw new InvalidDataException("Unverified special resource dependency row");
                            if(resourceConstructions.Contains(id) && (target["Level"].GetInt32()!=1 || target["BuildingTime"].GetInt64()!=2 ||
                               !limits.ContainsKey(target["Type"].GetInt32()) || target["Width"].GetInt32()<1 || target["Length"].GetInt32()<1 ||
                               target["ZoneX"].GetString()!="all"))
                                throw new InvalidDataException("Original resource dependency construction differs");
                        }
                        Construction=Construction with {
                            AdmittedTypes=[..Construction.AdmittedTypes,13,16],
                            CitySizes=new Dictionary<int,int>(Construction.CitySizes){{8,45},{9,45},{10,nextAge["Size"].GetInt32()}}
                        };
                        ResourceBuildings=ResourceBuildings with {CitySizes=Construction.CitySizes,
                            Revision=resourceCity.GetProperty("revision").GetString()!,GlobalHash=extensionHash};
                        CityUpgrades=CityUpgrades with {AdmittedRows=[..CityUpgrades.AdmittedRows,..resourceUpgrades],
                            Original=CityUpgrades.Original with {Revision=resourceCity.GetProperty("revision").GetString()!,
                                ExtensionRevision=resourceCity.GetProperty("revision").GetString()}};
                        ProgressionRows=[..ProgressionRows,..resourceUpgrades,..resourceConstructions];
                        ShopConstructionRows=[..ShopConstructionRows,..resourceConstructions];
                    }
                }
            }
        }
        if (ordinaryMilitaryAdmission is not null)
        {
            CityUpgrades = NativeOrdinaryMilitaryUpgradeAdmission.Apply(CityUpgrades, ordinaryMilitaryAdmission);
            OrdinaryMilitaryUpgradeRows = [1002, 1102];
        }
        if (LocalGameRules.Current is { AllOrdinaryBuildings: true } local)
            ApplyLocalBuildings(local, buildings, limits);
    }

    // Own rule local-game-v1: every ordinary original row is admitted. Values,
    // prerequisites, footprints and count limits remain the original rows.
    private void ApplyLocalBuildings(LocalGameRules local,
        Dictionary<(int Type,int Level),Dictionary<string,JsonElement>> buildings,
        Dictionary<int,Dictionary<string,JsonElement>> limits)
    {
        var sizes = LocalGameRules.CitySizes(_input.Table("citysize_CitySize"));
        var ordinary = buildings.Values.Where(LocalGameRules.IsOrdinary).ToArray();
        // Hall/Wall exist from the start; Farm/Mill keep their own construction store.
        var newTypes = ordinary.Where(r => r["Level"].GetInt32() == 1 && r["ZoneX"].GetString() == "all" &&
                r["Width"].GetInt64() >= 1 && r["Length"].GetInt64() >= 1 && limits.ContainsKey(r["Type"].GetInt32()) &&
                r["Type"].GetInt32() is not (1 or 6 or 2 or 3))
            .Select(r => r["Type"].GetInt32()).ToArray();
        var upgradeRows = ordinary.Where(r => r["Level"].GetInt32() >= 2).Select(r => r["ID"].GetInt32()).ToArray();
        // Own rule local-building-items-v1: upgrade rows with an original item cost (City Hall 25 and
        // every Level 25 row: Book 110; Castle 17: item 109; Watchtower 8: item 145; Formation 46: 60019).
        if (local.AdmitItemCostRows)
            upgradeRows = upgradeRows.Union(buildings.Values.Where(LocalGameRules.IsItemCostUpgrade).Select(r => r["ID"].GetInt32())).ToArray();
        Construction = Construction with
        {
            AdmittedTypes = Construction.AdmittedTypes.Union(newTypes).ToArray(),
            CitySizes = sizes, LocalRevision = local.Revision
        };
        ResourceBuildings = ResourceBuildings with { CitySizes = sizes };
        CityUpgrades = CityUpgrades with { AdmittedRows = CityUpgrades.AdmittedRows.Union(upgradeRows).ToArray() };
    }

    private TrainingRule TrainingRow(int unit)
    {
        var row = _input.Row("training_Training", ("Schema", 0), ("Id", unit));
        var limit = _input.Row("trainingbuilding_Training", ("Schema", 0), ("Type", unit + 8), ("Level", 1));
        var seconds = row["Time"].GetDouble();
        if (!double.IsFinite(seconds) || seconds != Math.Truncate(seconds) || seconds < 0 || seconds > long.MaxValue ||
            row["Tier"].GetInt32() != 1 || row["Type"].GetInt32() != unit ||
            row["BuildingType"].GetInt32() != unit + 8 || row["BuildingLevel"].GetInt32() != 1 ||
            row["TechLevel"].GetInt32() != 0 || row["Stone"].GetInt64() != 0 || row["Coin"].GetInt64() != 0 ||
            row["Power"].GetInt64() != 1 || limit["TrainType"].GetInt32() != unit)
            throw new InvalidDataException("Original ordinary T1 training row differs");
        var revision = unit == 1 ? BaseConstruction.Revision : "native-t1-training-catalogue-r1:unit" + unit;
        return new(revision, row["Food"].GetInt64(), row["Wood"].GetInt64(), checked((long)seconds),
            limit["TrainLimit"].GetInt32(), unit, row["BuildingType"].GetInt32(), row["BuildingLevel"].GetInt32());
    }
}
