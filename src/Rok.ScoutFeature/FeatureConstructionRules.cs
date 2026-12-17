using System.Text.Json;
using System.Text.Json.Nodes;
using Rok.ConstructionV231;

// Adds a witnessed physical building row to the existing construction engine.
// Accepted dependency configurations stay immutable; unrelated rule edits fail.
public static class FeatureConstructionRules
{
 public static ConstructionRules Load(string legacy,string catalog)
 {
  var rules=ConstructionRules.Load(legacy,catalog);
  var path=Environment.GetEnvironmentVariable("ROK_BUILDING_RULES_PATH");
  if(path is null)return rules;
  var bytes=File.ReadAllBytes(path);using var doc=JsonDocument.Parse(bytes);var root=doc.RootElement;
  var policy=root.GetProperty("nativeStableConstruction");
  var admittedRows=policy.GetProperty("admittedRows").EnumerateArray().Select(x=>x.GetInt32()).ToArray();
  var hasArchery=policy.TryGetProperty("archeryPreview",out var archeryPreview);
  var expectedFields=hasArchery
   ?new[]{"schema","admittedRows","overrides","originalQueueRulesAccepted","baseConfiguration","preview","archeryPreview"}
   :new[]{"schema","admittedRows","overrides","originalQueueRulesAccepted","baseConfiguration","preview"};
  var expectedRevision=hasArchery?"candidate-native-stable-and-archery-construction":"candidate-native-stable-construction";
  if(root.GetProperty("revision").GetString()!=expectedRevision ||
   !policy.EnumerateObject().Select(p=>p.Name).Order().SequenceEqual(expectedFields.Order()) ||
   policy.GetProperty("schema").GetInt32()!=0 || !admittedRows.SequenceEqual(hasArchery?new[]{1001,1101}:new[]{1001}) ||
   policy.GetProperty("overrides").GetArrayLength()!=0 || policy.GetProperty("originalQueueRulesAccepted").GetBoolean())throw new InvalidDataException("Bounded original Stable/Archery construction policy required");
  var prior=policy.GetProperty("baseConfiguration");Check(prior);
  if(Path.GetFullPath(prior.GetProperty("path").GetString()!)!=Path.GetFullPath(Environment.GetEnvironmentVariable("ROK_CITY_UPGRADE_RULES_PATH")??""))throw new InvalidDataException("Exact accepted Hall configuration required");
  using var baseline=JsonDocument.Parse(File.ReadAllBytes(prior.GetProperty("path").GetString()!));
  var normalized=JsonNode.Parse(bytes)!.AsObject();normalized.Remove("nativeStableConstruction");
  if(normalized.ContainsKey("nativeBuildingUpgrades"))
  {
   FeatureUpgradeRules.Load(path,catalog);
   normalized.Remove("nativeBuildingUpgrades");
  }
  if(normalized.ContainsKey("nativeT1Training"))
  {
   FeatureTrainingRules.Load(path,catalog,"./data/native-inventory/1.1.12.20/manifest.json");
   normalized.Remove("nativeT1Training");
  }
  normalized["revision"]=baseline.RootElement.GetProperty("revision").GetString();
  using var normalizedDoc=JsonDocument.Parse(normalized.ToJsonString());
  if(ConstructionRules.TermsHash(normalizedDoc.RootElement)!=ConstructionRules.TermsHash(baseline.RootElement))throw new InvalidDataException("Unrelated original rule changed");
  var preview=policy.GetProperty("preview");Check(preview);using var witness=JsonDocument.Parse(File.ReadAllBytes(preview.GetProperty("path").GetString()!));var stableProof=witness.RootElement;
  if(!stableProof.GetProperty("recorded").GetBoolean() || !stableProof.GetProperty("nativeStablePreviewObserved").GetBoolean() || !stableProof.GetProperty("sqlBeforeAfterIdentical").GetBoolean() ||
   !stableProof.GetProperty("sourcePinsUnchanged").GetBoolean() || stableProof.GetProperty("wholeOriginalFunctionsCompared").GetInt32()!=22 || stableProof.GetProperty("globalInputUsed").GetBoolean() || stableProof.GetProperty("forcedForegroundUsed").GetBoolean())throw new InvalidDataException("Actual unpaid original Stable preview required");
  foreach(var pin in stableProof.GetProperty("sourcePins").EnumerateArray())Check(pin);
  var stableShown=stableProof.GetProperty("stages").GetProperty("preview").GetProperty("after").GetProperty("config");var row=rules.Row(10,1);
  foreach(var key in new[]{"ID","Type","Schema","Level","Food","Wood","Stone","Coin","BuildingTime","Power","Width","Length","PreType1","PreLevel1","Enable"})
   if(stableShown.GetProperty(key).GetInt64()!=row[key].GetInt64())throw new InvalidDataException("Original Stable row/display mismatch");
  if(row["ID"].GetInt32()!=1001 || row["Food"].GetInt64()!=300 || row["Wood"].GetInt64()!=400 || row["BuildingTime"].GetInt64()!=2 || row["Power"].GetInt64()!=5 || row["Width"].GetInt64()!=7 || row["Length"].GetInt64()!=7 || row["PreType1"].GetInt64()!=1 || row["PreLevel1"].GetInt64()!=3 || rules.Limits[10]["Level_2"].GetInt64()!=0 || rules.Limits[10]["Level_3"].GetInt64()!=1)throw new InvalidDataException("Original Stable terms or limits changed");
  var admitted=rules.AdmittedTypes.Concat(new[]{10}).ToArray();
  if(hasArchery)
  {
   Check(archeryPreview);using var archeryWitness=JsonDocument.Parse(File.ReadAllBytes(archeryPreview.GetProperty("path").GetString()!));var archeryProof=archeryWitness.RootElement;
   if(!archeryProof.GetProperty("recorded").GetBoolean() || !archeryProof.GetProperty("nativeArcheryPreviewObserved").GetBoolean() || !archeryProof.GetProperty("sqlBeforeAfterIdentical").GetBoolean() ||
      !archeryProof.GetProperty("sourcePinsUnchanged").GetBoolean() || archeryProof.GetProperty("wholeOriginalFunctionsCompared").GetInt32()!=22 || archeryProof.GetProperty("globalInputUsed").GetBoolean() || archeryProof.GetProperty("forcedForegroundUsed").GetBoolean())
    throw new InvalidDataException("Actual unpaid original Archery Range preview required");
   foreach(var pin in archeryProof.GetProperty("sourcePins").EnumerateArray())Check(pin);
   var archeryShown=archeryProof.GetProperty("stages").GetProperty("preview").GetProperty("after").GetProperty("config");var archer=rules.Row(11,1);
   foreach(var key in new[]{"ID","Type","Schema","Level","Food","Wood","Stone","Coin","BuildingTime","Power","Width","Length","PreType1","PreLevel1","Enable"})
    if(archeryShown.GetProperty(key).GetInt64()!=archer[key].GetInt64())throw new InvalidDataException("Original Archery row/display mismatch");
   if(archer["ID"].GetInt32()!=1101 || archer["Food"].GetInt64()!=300 || archer["Wood"].GetInt64()!=400 || archer["BuildingTime"].GetInt64()!=2 || archer["Power"].GetInt64()!=5 || archer["Width"].GetInt64()!=7 || archer["Length"].GetInt64()!=7 || archer["PreType1"].GetInt64()!=1 || archer["PreLevel1"].GetInt64()!=2 || rules.Limits[11]["Level_1"].GetInt64()!=0 || rules.Limits[11]["Level_2"].GetInt64()!=1)
    throw new InvalidDataException("Original Archery terms or limits changed");
   admitted=admitted.Append(11).ToArray();
  }
  return rules with{Revision=root.GetProperty("revision").GetString()!,GlobalHash=ConstructionRules.Hash(bytes),AdmittedTypes=admitted};
 }
 private static void Check(JsonElement pin)
 {if(ConstructionRules.Hash(File.ReadAllBytes(pin.GetProperty("path").GetString()!))!=pin.GetProperty("sha256").GetString())throw new InvalidDataException("Pinned original building input drift");}
}
