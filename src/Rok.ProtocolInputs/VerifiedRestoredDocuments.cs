using System.Security.Cryptography;
using System.Text.Json;

namespace Rok.ProtocolInputs;

/// <summary>Read admission for exact retained rows. The export is immutable;
/// changed or newly created rows must carry the currently admitted schema hash.</summary>
public sealed class VerifiedRestoredDocuments
{
    public const string ExportSha256 = "d8b01eb08dfd62df44f93de098a6fc77ee8a54c308dcf3f792c87d19b33e3190";
    private sealed record Origin(long Character,int Id,long Revision,long Realm,string MessageSha256,string SchemaSha256,string CatalogSha256,string Source,long UpdatedMs);
    private sealed record FixtureOrigin(long Character,string Key,long Event,long Revision,string ItemsSha256,string Fingerprint,long CommittedMs);
    private readonly HashSet<FixtureOrigin> _itemFixtures=[];
    // These snapshots authenticate imported records only. They are not rule
    // witnesses and may never authorize a new command or a recalculated replay.
    private readonly Dictionary<string,JsonElement> _historyTables=[];
    private readonly Dictionary<long,long> _characterOwners=[];
    private readonly Dictionary<long,int> _retainedCityHallLevels=[];
    public int RetainedCityHallLevel(long character)=>_retainedCityHallLevels.TryGetValue(character,out var level)
        ?level:throw new InvalidDataException("Retained city hall origin absent");
    private static readonly string[] HistoryTables=[
        "schema_revisions","native_hero_xp_rule_snapshots",
        "native_hero_state","native_item_state","native_item_inventory",
        "native_hero_operations","native_hero_outbox","native_item_operations","native_item_outbox",
        "native_hero_xp_transactions","native_hero_talent_allocations","native_talent_page_transactions","native_hero_skill_transactions",
        "native_quest_items_v393_rules","native_quest_items_v393_claims","native_quest_items_v393_outbox",
        "native_quest_claim_ledger_v512_terms","native_quest_claim_ledger_v512_claims","native_quest_claim_ledger_v512_outbox","native_quest_claim_ledger_v512_installation",
        "actions"];
    private static readonly string[] AuditKinds=["native_gem_v178_explicit_fixture","native_hero_fixture_snapshot","native_hero_normal_talent_upgrade","native_hero_skill_upgrade","native_hero_talent_pages_completion","native_hero_talent_root_allocation","native_hero_xp_consumption","native_item_fixture_batch","native_page_cost_fixture","native_talent_page_action"];
    public IReadOnlyList<string> RetainedProgressionAuditKinds { get; }=Array.AsReadOnly(AuditKinds);
    public IReadOnlyList<string> RetainedHistoryTables { get; }=Array.AsReadOnly(HistoryTables);
    private readonly HashSet<Origin> _heroes=[];
    private readonly HashSet<Origin> _items=[];
    private VerifiedRestoredDocuments() { }
    public static VerifiedRestoredDocuments Load(string exportPath)
    {
        var bytes=File.ReadAllBytes(exportPath);
        if (Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant()!=ExportSha256) throw new InvalidDataException("Retained original state export differs");
        using var document=JsonDocument.Parse(bytes);
        var rows=document.RootElement.GetProperty("rows");var result=new VerifiedRestoredDocuments();
        foreach(var table in HistoryTables)result._historyTables.Add(table,rows.GetProperty(table).Clone());
        foreach(var row in rows.GetProperty("characters").EnumerateArray())result._characterOwners.Add(row.GetProperty("id").GetInt64(),row.GetProperty("account_id").GetInt64());
        foreach(var row in rows.GetProperty("buildings").EnumerateArray().Where(r=>r.GetProperty("kind").GetString()=="city_hall"))
        {
            if(row.GetProperty("id").GetString()!="1" || row.GetProperty("native_schema").GetInt64()!=0 ||
               row.GetProperty("state").GetInt32()!=1 || row.GetProperty("level").GetInt32()<1)
                throw new InvalidDataException("Retained city hall identity differs");
            result._retainedCityHallLevels.Add(row.GetProperty("character_id").GetInt64(),row.GetProperty("level").GetInt32());
        }
        foreach(var row in rows.GetProperty("native_hero_state").EnumerateArray())result._heroes.Add(Read(row,"hero_id",row.GetProperty("realm_schema").GetInt64()));
        foreach(var row in rows.GetProperty("native_item_state").EnumerateArray())result._items.Add(Read(row,"item_id",0));
        foreach(var operation in rows.GetProperty("native_item_operations").EnumerateArray().Where(r=>r.GetProperty("source").GetString()=="fixture-only"))
        {
            var character=operation.GetProperty("character_id").GetInt64();var key=operation.GetProperty("operation_key").GetString()!;
            var entry=rows.GetProperty("native_item_outbox").EnumerateArray().Single(e=>e.GetProperty("character_id").GetInt64()==character && e.GetProperty("operation_key").GetString()==key);
            var revision=operation.GetProperty("revision").GetInt64();var sha=operation.GetProperty("result_sha256").GetString()!;
            var committed=operation.GetProperty("committed_ms").GetInt64();var fingerprint=operation.GetProperty("fingerprint").GetString()!;
            if(entry.GetProperty("revision").GetInt64()!=revision || entry.GetProperty("message_sha256").GetString()!=sha || entry.GetProperty("created_ms").GetInt64()!=committed ||
                rows.GetProperty("actions").EnumerateArray().Count(a=>a.GetProperty("character_id").GetInt64()==character && a.GetProperty("kind").GetString()=="native_item_fixture_batch" && a.GetProperty("detail").GetString()==key+":"+revision.ToString(System.Globalization.CultureInfo.InvariantCulture))!=1)
                throw new InvalidDataException("Retained fixture operation/outbox/audit differ");
            result._itemFixtures.Add(new(character,key,entry.GetProperty("id").GetInt64(),revision,sha,fingerprint,committed));
        }
        if(result._itemFixtures.Count!=9)throw new InvalidDataException("Complete exact retained fixture origin set required");
        if(result._heroes.Count!=2 || result._items.Count!=20)throw new InvalidDataException("Complete retained document origin set required");
        return result;
    }
    // Characters created after the export (new-character-v1) have no retained
    // history; their documents follow the regular validated store path.
    public bool IsRetainedCharacter(long character)=>_characterOwners.ContainsKey(character);
    public void RequireRetainedOwner(long account,long character)
    {
        if(!_characterOwners.TryGetValue(character,out var owner) || owner!=account)throw new InvalidDataException("Retained history owner differs");
    }
    public bool IsCharacterHistoryTable(string table)
    {
        if(!_historyTables.ContainsKey(table))throw new InvalidDataException("Unknown retained history table");
        return table is not ("schema_revisions" or "native_hero_xp_rule_snapshots" or "native_quest_items_v393_rules" or "native_quest_claim_ledger_v512_terms" or "native_quest_claim_ledger_v512_installation");
    }
    // Detached exact baseline rows for validated transaction replay. No write
    // admission is implied by obtaining these immutable source documents.
    public IReadOnlyList<JsonElement> RetainedHistoryRows(string table,long character)
    {
        if(!_characterOwners.ContainsKey(character))throw new InvalidDataException("Retained character absent");
        var owned=IsCharacterHistoryTable(table);
        return Array.AsReadOnly(_historyTables[table].EnumerateArray().Where(r=>(!owned || r.GetProperty("character_id").GetInt64()==character) &&
            (table!="actions" || AuditKinds.Contains(r.GetProperty("kind").GetString(),StringComparer.Ordinal))).Select(r=>r.Clone()).ToArray());
    }
    public void RequireRetainedHistoryTable(string table,long character,string actualRowsJson)
    {
        if(!_characterOwners.ContainsKey(character))throw new InvalidDataException("Retained character absent");
        var owned=IsCharacterHistoryTable(table);
        using var actual=JsonDocument.Parse(actualRowsJson);
        if(actual.RootElement.ValueKind!=JsonValueKind.Array)throw new InvalidDataException("Complete retained row array required");
        var expected=_historyTables[table].EnumerateArray().Where(r=>(!owned || r.GetProperty("character_id").GetInt64()==character) && (table!="actions" || AuditKinds.Contains(r.GetProperty("kind").GetString(),StringComparer.Ordinal))).Select(Canonical).Order(StringComparer.Ordinal).ToArray();
        var observed=actual.RootElement.EnumerateArray().Select(Canonical).Order(StringComparer.Ordinal).ToArray();
        if(!expected.SequenceEqual(observed,StringComparer.Ordinal))throw new InvalidDataException("Retained history table differs: "+table);
    }
    private static string Canonical(JsonElement value)
    {
        using var stream=new MemoryStream();
        using(var writer=new Utf8JsonWriter(stream))Write(writer,value);
        return System.Text.Encoding.UTF8.GetString(stream.ToArray());
        static void Write(Utf8JsonWriter writer,JsonElement value)
        {
            if(value.ValueKind==JsonValueKind.Object)
            {
                var fields=value.EnumerateObject().OrderBy(p=>p.Name,StringComparer.Ordinal).ToArray();
                if(fields.Select(p=>p.Name).Distinct(StringComparer.Ordinal).Count()!=fields.Length)throw new InvalidDataException("Duplicate retained row field");
                writer.WriteStartObject();foreach(var field in fields){writer.WritePropertyName(field.Name);Write(writer,field.Value);}writer.WriteEndObject();
            }
            else if(value.ValueKind==JsonValueKind.Array){writer.WriteStartArray();foreach(var item in value.EnumerateArray())Write(writer,item);writer.WriteEndArray();}
            else value.WriteTo(writer);
        }
    }
    private static Origin Read(JsonElement row,string id,long realm)=>new(row.GetProperty("character_id").GetInt64(),row.GetProperty(id).GetInt32(),row.GetProperty("revision").GetInt64(),realm,row.GetProperty("message_sha256").GetString()!,row.GetProperty("schema_sha256").GetString()!,row.GetProperty("catalog_sha256").GetString()!,row.GetProperty("source").GetString()!,row.GetProperty("updated_ms").GetInt64());
    public void RequireHero(long character,int hero,long revision,long realm,string messageSha256,string schemaSha256,string catalogSha256,string source,long updatedMs)
    { if(!_heroes.Contains(new(character,hero,revision,realm,messageSha256,schemaSha256,catalogSha256,source,updatedMs)))throw new InvalidDataException("Hero origin is not an exact retained row"); }
    public void RequireItem(long character,int item,long revision,string messageSha256,string schemaSha256,string catalogSha256,string source,long updatedMs)
    { if(!_items.Contains(new(character,item,revision,0,messageSha256,schemaSha256,catalogSha256,source,updatedMs)))throw new InvalidDataException("Item origin is not an exact retained row"); }
    public void RequireItemFixtureEvent(long character,string key,long eventId,long revision,string itemsSha256,string fingerprint,long committedMs)
    {
        if(!_itemFixtures.Contains(new(character,key,eventId,revision,itemsSha256,fingerprint,committedMs)))
            throw new InvalidDataException("Historical item fixture is not an exact retained operation and event");
    }
    public void RequireHeroDocument(int hero,long realm,string messageSha256,string schemaSha256,string catalogSha256)
    { if(!_heroes.Any(r=>r.Id==hero && r.Realm==realm && r.MessageSha256==messageSha256 && r.SchemaSha256==schemaSha256 && r.CatalogSha256==catalogSha256))throw new InvalidDataException("Hero document origin is absent from retained export"); }
}
