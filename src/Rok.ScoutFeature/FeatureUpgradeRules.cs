using System.Text.Json;
using System.Text.Json.Nodes;
using Rok.ConstructionV231;

// Admit additional physical upgrade rows only after their unchanged native
// dialog is observed. Existing configuration and historical tasks stay pinned.
public static class FeatureUpgradeRules
{
    public static int[] Load(string? path,string catalogue)
    {
        if(path is null)return Array.Empty<int>();
        var bytes=File.ReadAllBytes(path);using var doc=JsonDocument.Parse(bytes);
        if(!doc.RootElement.TryGetProperty("nativeBuildingUpgrades",out var policy))return Array.Empty<int>();
        if(!policy.EnumerateObject().Select(p=>p.Name).Order().SequenceEqual(new[]{"revision","baseConfiguration","admittedRows","dialogs","overrides","originalQueueRulesAccepted"}.Order()) ||
           policy.GetProperty("overrides").GetArrayLength()!=0 || policy.GetProperty("originalQueueRulesAccepted").GetBoolean())
            throw new InvalidDataException("Explicit original upgrade extension required.");
        var rows=policy.GetProperty("admittedRows").EnumerateArray().Select(v=>v.GetInt32()).ToArray();
        var revision=policy.GetProperty("revision").GetString();
        if(!(revision=="native-building-upgrades-original-r1" && rows.SequenceEqual(new[]{603})) &&
           !(revision=="native-building-upgrades-original-r2" && rows.SequenceEqual(new[]{603,104})))
            throw new InvalidDataException("Only individually witnessed original Wall3 and Hall4 are admitted.");
        var prior=policy.GetProperty("baseConfiguration");Check(prior);
        if(prior.GetProperty("sha256").GetString()!="16dba4d70a7e2a996a98c1a124966f5f3b8806b259ca7449449889e02fd988ef")
            throw new InvalidDataException("Exact accepted city, construction and T1 training configuration required.");
        using var baseline=JsonDocument.Parse(File.ReadAllBytes(prior.GetProperty("path").GetString()!));
        var normalized=JsonNode.Parse(bytes)!.AsObject();normalized.Remove("nativeBuildingUpgrades");
        using var normalizedDoc=JsonDocument.Parse(normalized.ToJsonString());
        if(ConstructionRules.TermsHash(normalizedDoc.RootElement)!=ConstructionRules.TermsHash(baseline.RootElement))
            throw new InvalidDataException("An unrelated global rule changed with the upgrade extension.");
        if(ConstructionRules.Hash(File.ReadAllBytes(catalogue))!="786e1ccd4e07cdadf5443b1b37d995556ae6fe65448b857867686d28bbd3972b")
            throw new InvalidDataException("Exact original catalogue required.");
        using var data=JsonDocument.Parse(File.ReadAllBytes(catalogue));
        var table=data.RootElement.GetProperty("tables").EnumerateArray().Single(t=>t.GetProperty("name").GetString()=="building_Building");
        var columns=table.GetProperty("columns").EnumerateArray().Select(c=>c.GetProperty("name").GetString()!).ToArray();
        var physical=table.GetProperty("rows").EnumerateArray().Select(r=>columns.Select((c,i)=>(c,r[i])).ToDictionary(v=>v.c,v=>v.Item2)).ToArray();
        var dialogs=policy.GetProperty("dialogs").EnumerateArray().ToArray();
        if(dialogs.Length!=rows.Length)throw new InvalidDataException("One original dialog per admitted row required.");
        foreach(var id in rows)
        {
            var entry=dialogs.Single(d=>d.GetProperty("rowId").GetInt32()==id);var pin=entry.GetProperty("native");Check(pin);
            using var proof=JsonDocument.Parse(File.ReadAllBytes(pin.GetProperty("path").GetString()!));var w=proof.RootElement;
            var row=physical.Single(r=>r["Schema"].GetInt32()==0 && r["ID"].GetInt32()==id);
            var type=row["Type"].GetInt32();var level=row["Level"].GetInt32();
            if(!w.GetProperty("recorded").GetBoolean() || !w.GetProperty("runtimeAuditPassed").GetBoolean() ||
               !w.GetProperty("nativeCityHallUpgradeDialogInspected").GetBoolean() || !w.GetProperty("noUpgradeRequestedByProbe").GetBoolean() ||
               !w.GetProperty("sqlBeforeAfterIdentical").GetBoolean() || !w.GetProperty("sourcePinsUnchanged").GetBoolean() ||
               w.GetProperty("wholeOriginalFunctionsCompared").GetInt32()!=37 || w.GetProperty("upgradeType").GetInt32()!=type ||
               w.GetProperty("fromLevel").GetInt32()!=level-1 || w.GetProperty("toLevel").GetInt32()!=level ||
               w.GetProperty("clientBuild").GetString()!="1.1.12.20" || w.GetProperty("globalInputUsed").GetBoolean() || w.GetProperty("forcedForegroundUsed").GetBoolean())
                throw new InvalidDataException("Independent unchanged original upgrade dialog required.");
            foreach(var source in w.GetProperty("sourcePins").EnumerateArray())Check(source);
            var state=w.GetProperty("stages").GetProperty("open").GetProperty("after");var shown=state.GetProperty("upgrade");
            if(state.GetProperty("buildSpeed").GetDouble()!=0 || !shown.GetProperty("open").GetBoolean() || !shown.GetProperty("fields").GetProperty("canUpgrade").GetBoolean())
                throw new InvalidDataException("Actually permitted original unbuffed upgrade required.");
            foreach(var key in new[]{"ID","Type","Level","Schema","Food","Wood","Stone","Coin","BuildingTime","Power","Width","Length","PreType1","PreLevel1","Enable"})
                if(shown.GetProperty("nextConfig").GetProperty(key).GetInt64()!=row[key].GetInt64())throw new InvalidDataException("Original upgrade row/display mismatch.");
            var costs=shown.GetProperty("requireRss").EnumerateObject().Select(p=>p.Value).ToArray();
            foreach(var (resource,column) in new[]{(1,"Food"),(2,"Wood")})
            {
                var cost=costs.Single(c=>c.GetProperty("type").GetInt32()==resource);
                if(cost.GetProperty("num").GetInt64()!=row[column].GetInt64() || cost.GetProperty("finalNum").GetInt64()!=row[column].GetInt64())
                    throw new InvalidDataException("Original native resource cost required.");
            }
            if(id==603 && (row["BuildingTime"].GetInt64()!=90 || row["Food"].GetInt64()!=4300 || row["Wood"].GetInt64()!=5000 ||
               row["Power"].GetInt64()!=37 || row["PreType1"].GetInt32()!=1 || row["PreLevel1"].GetInt32()!=3))
                throw new InvalidDataException("Original Wall3 terms changed.");
            if(id==104 && (row["BuildingTime"].GetInt64()!=1200 || row["Food"].GetInt64()!=11800 || row["Wood"].GetInt64()!=11800 ||
               row["Power"].GetInt64()!=154 || row["PreType1"].GetInt32()!=6 || row["PreLevel1"].GetInt32()!=3))
                throw new InvalidDataException("Original Hall4 terms changed.");
        }
        return rows;
    }
    private static void Check(JsonElement pin)
    {if(ConstructionRules.Hash(File.ReadAllBytes(pin.GetProperty("path").GetString()!))!=pin.GetProperty("sha256").GetString())throw new InvalidDataException("Preserved original upgrade input drift.");}
}
