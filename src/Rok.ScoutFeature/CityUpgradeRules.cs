using System.Text.Json;
using System.Text.Json.Nodes;
using Rok.ConstructionV231;

namespace Rok.CityUpgradeV286;

// Preserve accepted dependencies on their immutable snapshot. The feature's
// complete configuration may add only its independently witnessed admission;
// original prices, duration and prerequisites still come from physical rows.
public sealed record CityUpgradeRules(ConstructionRules Original,int[] AdmittedRows)
{
 public static CityUpgradeRules Load(string globalPath,string catalogPath)
 {
  var original=ConstructionRules.Load(globalPath,catalogPath);
  using var d=JsonDocument.Parse(File.ReadAllBytes(globalPath));var p=d.RootElement.GetProperty("nativeCityUpgradeV286");
  if(!p.EnumerateObject().Select(x=>x.Name).Order().SequenceEqual(new[]{"admittedRows","catalogSha256","maxActive","originalQueueRulesAccepted","overrides","provenance","verification"}.Order()) || p.GetProperty("catalogSha256").GetString()!=original.CatalogHash || p.GetProperty("maxActive").GetInt32()!=1 || p.GetProperty("originalQueueRulesAccepted").GetBoolean() || p.GetProperty("overrides").GetArrayLength()!=0 || p.GetProperty("provenance").GetString()!="Original Windows1.1.12.20 building_Building Schema0")throw new InvalidDataException("Explicit original city upgrade policy required");
  var admitted=p.GetProperty("admittedRows").EnumerateArray().Select(x=>x.GetInt32()).ToArray();
  if(!admitted.SequenceEqual(new[]{602}))throw new InvalidDataException("Preserved wall admission changed");
  using var gate=Pinned(p.GetProperty("verification"));var g=gate.RootElement;
  if(!g.GetProperty("verified").GetBoolean() || !g.GetProperty("nativeWallUpgradeDialogAccepted").GetBoolean() || g.GetProperty("actualOriginalFoodCost").GetInt64()!=2300 || g.GetProperty("actualOriginalWoodCost").GetInt64()!=2800 || g.GetProperty("actualOriginalDurationMs").GetInt64()!=2000 || g.GetProperty("actualOriginalDisplayedPowerGain").GetInt64()!=10)throw new InvalidDataException("Actual original wall dialog required");
  foreach(var witness in g.GetProperty("sources").EnumerateArray())Check(witness);
  var featurePath=Environment.GetEnvironmentVariable("ROK_CITY_UPGRADE_RULES_PATH");
  if(featurePath is null)return new(original,admitted);
  var bytes=File.ReadAllBytes(featurePath);using var feature=JsonDocument.Parse(bytes);
  var root=feature.RootElement;var policy=root.GetProperty("nativeCityHallUpgrade");
  if(root.GetProperty("revision").GetString()!="candidate-native-city-hall-2-to-3" ||
   !policy.EnumerateObject().Select(x=>x.Name).Order().SequenceEqual(new[]{"admittedRows","schema","maxActive","originalQueueRulesAccepted","overrides","provenance","baseConfiguration","dialog"}.Order()) ||
   policy.GetProperty("schema").GetInt32()!=0 || !policy.GetProperty("admittedRows").EnumerateArray().Select(x=>x.GetInt32()).SequenceEqual(new[]{103}) ||
   policy.GetProperty("maxActive").GetInt32()!=1 || policy.GetProperty("originalQueueRulesAccepted").GetBoolean() || policy.GetProperty("overrides").GetArrayLength()!=0 ||
   policy.GetProperty("provenance").GetString()!="Original Windows1.1.12.20 building_Building Schema0 ID103 and native upgrade dialog")throw new InvalidDataException("Bounded original Hall3 admission required");
  var basePin=policy.GetProperty("baseConfiguration");Check(basePin);
  if(Path.GetFullPath(basePin.GetProperty("path").GetString()!)!=Path.GetFullPath(globalPath))throw new InvalidDataException("Exact preserved dependency configuration required");
  var normalized=JsonNode.Parse(bytes)!.AsObject();normalized.Remove("nativeCityHallUpgrade");normalized["revision"]=original.Revision;
  using var nd=JsonDocument.Parse(normalized.ToJsonString());
  if(ConstructionRules.TermsHash(nd.RootElement)!=ConstructionRules.TermsHash(d.RootElement))throw new InvalidDataException("Unrelated global rule changed");
  using var proof=Pinned(policy.GetProperty("dialog"));var pr=proof.RootElement;
  if(!pr.GetProperty("recorded").GetBoolean() || !pr.GetProperty("nativeCityHallUpgradeDialogInspected").GetBoolean() || pr.GetProperty("nativeFeatureAccepted").GetBoolean())throw new InvalidDataException("Original read-only dialog investigation required");
  using var native=Pinned(pr.GetProperty("native"));var n=native.RootElement;
  if(!n.GetProperty("sqlBeforeAfterIdentical").GetBoolean() || !n.GetProperty("sourcePinsUnchanged").GetBoolean() || !n.GetProperty("noUpgradeRequestedByProbe").GetBoolean() || n.GetProperty("wholeOriginalFunctionsCompared").GetInt32()!=37)throw new InvalidDataException("Whole unchanged native dialog source required");
  foreach(var pin in n.GetProperty("sourcePins").EnumerateArray())Check(pin);
  var shown=n.GetProperty("stages").GetProperty("open").GetProperty("after").GetProperty("upgrade");var row=original.Row(1,3);
  if(!shown.GetProperty("open").GetBoolean() || !shown.GetProperty("fields").GetProperty("canUpgrade").GetBoolean())throw new InvalidDataException("Actually permitted original Hall3 dialog required");
  foreach(var key in new[]{"ID","Schema","Type","Level","Food","Wood","Stone","Coin","BuildingTime","Power","Width","Length","PreType1","PreLevel1","Enable"})
   if(shown.GetProperty("nextConfig").GetProperty(key).GetInt64()!=row[key].GetInt64())throw new InvalidDataException("Actual original Hall3 row/display mismatch");
  if(row["ID"].GetInt32()!=103 || row["BuildingTime"].GetInt64()!=300 || row["Food"].GetInt64()!=6500 || row["Wood"].GetInt64()!=6500 || row["Power"].GetInt64()!=59)throw new InvalidDataException("Original Hall3 terms changed");
  var result=new CityUpgradeRules(original with { Revision=root.GetProperty("revision").GetString()!,GlobalHash=ConstructionRules.Hash(bytes)},new[]{103,602});
  var allPath=Environment.GetEnvironmentVariable("ROK_BUILDING_RULES_PATH");
  var extra=FeatureUpgradeRules.Load(allPath,catalogPath);
  if(extra.Length!=0)
  {
   using var extension=JsonDocument.Parse(File.ReadAllBytes(allPath!));
   result=new(result.Original with {Revision=extension.RootElement.GetProperty("nativeBuildingUpgrades").GetProperty("revision").GetString()!,GlobalHash=ConstructionRules.Hash(File.ReadAllBytes(allPath!))},result.AdmittedRows.Concat(extra).ToArray());
  }
  return result;
 }
 private static void Check(JsonElement pin)
 {if(ConstructionRules.Hash(File.ReadAllBytes(pin.GetProperty("path").GetString()!))!=pin.GetProperty("sha256").GetString())throw new InvalidDataException("Pinned city upgrade input drift");}
 private static JsonDocument Pinned(JsonElement pin){Check(pin);return JsonDocument.Parse(File.ReadAllBytes(pin.GetProperty("path").GetString()!));}
 public Dictionary<string,JsonElement> Row(int type,int level)=>Original.Row(type,level);
 public bool Admits(int type,int level)=>Original.Buildings.TryGetValue((type,level),out var row) && AdmittedRows.Contains(row["ID"].GetInt32());
}
