using System.Collections.ObjectModel;
using System.Data;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Npgsql;
using Rok.Inventory;
using Rok.Persistence;
using Rok.Progression;

namespace Rok.Skills;

// Internal server command identity is not an invented native wire nonce.
// Each booking atomically records payment, hero, original371 result and outboxes.
public sealed partial class NativeHeroSkillTransactionStore:IDisposable,INativeSkillProgressionHistory
{
    public const string SchemaWitnessSha256="0863d9fd5fcd41a90162f7dbf91a9521a0d281719757f208d5fb6c913078c9fd";
    private readonly Action<NpgsqlConnection,NpgsqlTransaction,long,long,string,string,string,string>? _powerObserver;
    private readonly NpgsqlDataSource _data;
    private readonly NativeHeroDocumentCodec _heroes;
    private readonly NativeItemDocumentCodec _items;
    private readonly NativeHeroXpTransactionStore _legacy;
    private readonly string _catalog,_contract,_schemaWitness,_sql,_migrationHash;
    private readonly Dictionary<int,string> _schemas;
    public NativeHeroSkillTransactionStore(string connection,NativeHeroDocumentCodec heroes,NativeItemDocumentCodec items,NativeHeroXpTransactionStore legacy,string catalog,string contract,string schemaWitness)
    {
        var c=new NpgsqlConnectionStringBuilder(connection);
        if(c.Host!="127.0.0.1" || c.Port!=15432 || string.IsNullOrEmpty(c.Password))throw new ArgumentException("Authenticated loopback skill storage required");
        _powerObserver=NativeSkillPowerObservers.Resolve(c.ToString());
        _data=NpgsqlDataSource.Create(c.ToString());_heroes=heroes;_items=items;_legacy=legacy;_catalog=catalog;_contract=contract;_schemaWitness=schemaWitness;
        CheckWitness();using var original=JsonDocument.Parse(File.ReadAllBytes(schemaWitness));
        _schemas=original.RootElement.GetProperty("state").GetProperty("schema_revisions").EnumerateArray().ToDictionary(r=>r.GetProperty("revision").GetInt32(),r=>r.GetProperty("checksum").GetString()!);
        if(_schemas.Count!=13 || !_schemas.Keys.Order().SequenceEqual(Enumerable.Range(1,13)))throw new InvalidDataException("Complete accepted schemas1..13 required");
        using var stream=typeof(NativeHeroSkillTransactionStore).Assembly.GetManifestResourceStream("Rok.Skills.Migrations.014_native_hero_skills.sql")!;
        using var reader=new StreamReader(stream);_sql=reader.ReadToEnd();_migrationHash=NativeItemDocumentCodec.Hash(_sql);
    }
    public void Dispose()=>_data.Dispose();
    private void CheckWitness()
    {if(NativeItemDocumentCodec.Hash(File.ReadAllBytes(_schemaWitness))!=SchemaWitnessSha256)throw new InvalidDataException("Accepted original schema witness changed");}
    private void Schemas(NpgsqlConnection db,NpgsqlTransaction tx,bool installed)
    {
        CheckWitness();var rows=Rows(db,tx,"SELECT revision,checksum FROM schema_revisions ORDER BY revision");
        // Admit exact embedded Rift and Dungeon migrations alongside original schemas.
        // Arbitrary later revisions and altered existing checksums remain rejected.
        var rift=rows.Where(r=>I(r,0)==15).ToArray();
        var dungeon=rows.Where(r=>I(r,0)==16).ToArray();
        if(rift.Length>1 || rift.Any(r=>S(r,1)!=NativeRiftStateStore.MigrationChecksum) ||
           dungeon.Length>1 || dungeon.Any(r=>S(r,1)!=NativeDungeonSessionStore.MigrationChecksum) || dungeon.Length>0 && rift.Length!=1 ||
           rows.Count!=13+(installed?1:0)+rift.Length+dungeon.Length ||
           rows.Where(r=>I(r,0) is not (15 or 16)).Any(r=>I(r,0)==14? !installed || S(r,1)!=_migrationHash: !_schemas.TryGetValue(I(r,0),out var h) || h!=S(r,1)))
            throw new InvalidDataException("Every original schema and skill migration checksum must match");
    }
    public void Initialize()
    {
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();Scalar(db,tx,"SELECT pg_advisory_xact_lock(726510014)");
        var prior=Scalar(db,tx,"SELECT checksum FROM schema_revisions WHERE revision=14") as string;Schemas(db,tx,prior is not null);
        if(prior is null){Execute(db,tx,_sql);Execute(db,tx,"INSERT INTO schema_revisions(revision,checksum) VALUES(14,$1)",_migrationHash);}
        tx.Commit();
    }
    public NativeHeroSkillTransactionResult Apply(long account,long character,string key,NativeHeroSkillRequest request,NativeHeroSkillRules rules,long expectedHeroRevision,long expectedItemRevision,Action<string>? checkpoint=null)
    {
        if(expectedHeroRevision<1 || expectedItemRevision<1 || !Regex.IsMatch(key,"^[A-Za-z0-9_.:-]{1,128}$",RegexOptions.CultureInvariant))throw new ArgumentException("Positive revisions and explicit internal skill identity required");
        var fingerprint=Fingerprint(request.Sha256,rules.Sha256,expectedHeroRevision,expectedItemRevision);
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();Schemas(db,tx,true);Own(db,tx,account,character,true);
        _legacy.AdmitSkillHistoryWriteContext(db,tx,account,character);
        if(Scalar(db,tx,"SELECT id FROM native_hero_skill_transactions WHERE character_id=$1 AND operation_key=$2",character,key) is long)
        {
            var replay=Load(db,tx,account,character,key,"replayed");if(replay.Fingerprint!=fingerprint)throw new NativeHeroSkillOperationConflictException();tx.Commit();return replay.Result;
        }
        if(Scalar(db,tx,"SELECT EXISTS(SELECT 1 FROM native_item_operations WHERE character_id=$1 AND operation_key=$2) OR EXISTS(SELECT 1 FROM native_hero_operations WHERE character_id=$1 AND operation_key=$2)",character,key) is true)
            throw new NativeHeroSkillOperationConflictException();
        var heroRow=One(Rows(db,tx,"SELECT revision,realm_schema,message::text,message_sha256,schema_sha256,catalog_sha256,source,updated_ms FROM native_hero_state WHERE character_id=$1 AND hero_id=$2",character,request.HeroId));
        var before=_heroes.Validate(S(heroRow,2),L(heroRow,1));var inventory=One(Rows(db,tx,"SELECT revision,updated_ms FROM native_item_inventory WHERE character_id=$1",character));
        if(before.HeroId!=request.HeroId || before.Sha256!=S(heroRow,3) || before.SchemaSha256!=S(heroRow,4) || before.CatalogSha256!=S(heroRow,5))throw new InvalidDataException("Owned hero metadata differs");
        if(L(heroRow,0)!=expectedHeroRevision || L(inventory,0)!=expectedItemRevision)throw new NativeHeroSkillRevisionConflictException();
        var projected=rules.Project(before,request,_heroes);
        var itemRows=Rows(db,tx,"SELECT revision,item_count,expire_raw,message::text,message_sha256,schema_sha256,catalog_sha256,source,updated_ms FROM native_item_state WHERE character_id=$1 AND item_id=$2",character,request.PieceId);
        if(itemRows.Count==0)throw new NativeHeroSkillInsufficientItemsException();var itemRow=itemRows.Single();
        var item=_items.ValidateInfo(S(itemRow,3));var expiry=itemRow[2] is DBNull?(long?)null:L(itemRow,2);
        if(item.Count!=L(itemRow,1) || item.Expire!=expiry || item.Sha256!=S(itemRow,4) || _items.SchemaSha256!=S(itemRow,5) || _items.CatalogSha256!=S(itemRow,6) || L(itemRow,0)>expectedItemRevision)
            throw new InvalidDataException("Owned sculpture metadata differs");
        if(item.Expire.HasValue)throw new NativeHeroSkillUnavailableException("Raw sculpture expiry policy is unverified");
        if(item.Count<projected.SculptureCost)throw new NativeHeroSkillInsufficientItemsException();
        var heroKey=Key(db,tx,"native_hero_operations",character,expectedHeroRevision,request.HeroId);
        var itemKey=Key(db,tx,"native_item_operations",character,L(itemRow,0));var inventoryKey=Key(db,tx,"native_item_operations",character,expectedItemRevision);
        var h=HistoricalHero(db,tx,account,character,heroKey);var i=HistoricalItems(db,tx,account,character,itemKey);var latest=HistoricalItems(db,tx,account,character,inventoryKey);
        if(h.Hero!=before || h.Revision!=expectedHeroRevision || h.Source!=S(heroRow,6) || h.CreatedMs!=L(heroRow,7) || i.Items.SingleOrDefault(x=>x.Id==item.Id)!=item || i.CreatedMs!=L(itemRow,8) ||
           Scalar(db,tx,"SELECT source FROM native_item_operations WHERE character_id=$1 AND operation_key=$2",character,itemKey) as string!=S(itemRow,7) ||
           latest.Revision!=expectedItemRevision || latest.CreatedMs!=L(inventory,1))throw new InvalidDataException("Owned inputs differ from validated immutable history");
        var afterItem=_items.ValidateInfo($"{{\"Id\":{item.Id},\"Cnt\":{checked(item.Count-projected.SculptureCost)}}}");var itemsJson=_items.CanonicalList(new[]{afterItem});var itemsHash=NativeItemDocumentCodec.Hash(itemsJson);
        var heroRevision=checked(expectedHeroRevision+1);var itemRevision=checked(expectedItemRevision+1);var now=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        Execute(db,tx,"INSERT INTO native_hero_xp_rule_snapshots VALUES($1,$2::jsonb,$3) ON CONFLICT(revision) DO NOTHING",rules.Revision,rules.Json,rules.Sha256);
        var snapshot=One(Rows(db,tx,"SELECT snapshot::text,checksum FROM native_hero_xp_rule_snapshots WHERE revision=$1",rules.Revision));
        if(NativeHeroXpRules.Canonical(S(snapshot,0))!=rules.Json || S(snapshot,1)!=rules.Sha256)throw new InvalidDataException("Immutable global skill configuration was redefined");checkpoint?.Invoke("after-rules");
        Execute(db,tx,"UPDATE native_item_inventory SET revision=$2,updated_ms=$3 WHERE character_id=$1",character,itemRevision,now);
        Execute(db,tx,"UPDATE native_item_state SET revision=$3,item_count=$4,message=$5::jsonb,message_sha256=$6,source=$7,updated_ms=$8 WHERE character_id=$1 AND item_id=$2",character,item.Id,itemRevision,afterItem.Count,afterItem.Json,afterItem.Sha256,NativeHeroSkillRules.Source,now);checkpoint?.Invoke("after-items");
        Execute(db,tx,"UPDATE native_hero_state SET revision=$3,message=$4::jsonb,message_sha256=$5,source=$6,updated_ms=$7 WHERE character_id=$1 AND hero_id=$2",character,request.HeroId,heroRevision,projected.After.Json,projected.After.Sha256,NativeHeroSkillRules.Source,now);checkpoint?.Invoke("after-hero");
        Execute(db,tx,"INSERT INTO native_item_operations VALUES($1,$2,$3,$4,$5::jsonb,$6,$7,$8)",character,key,fingerprint,itemRevision,itemsJson,itemsHash,NativeHeroSkillRules.Source,now);
        Execute(db,tx,"INSERT INTO native_hero_operations VALUES($1,$2,$3,$4,$5,$6,$7::jsonb,$8,$9,$10)",character,key,fingerprint,request.HeroId,heroRevision,before.RealmSchema,projected.After.Json,projected.After.Sha256,NativeHeroSkillRules.Source,now);checkpoint?.Invoke("after-operations");
        var itemEvent=(long)Scalar(db,tx,"INSERT INTO native_item_outbox(character_id,operation_key,revision,items,message_sha256,created_ms) VALUES($1,$2,$3,$4::jsonb,$5,$6) RETURNING id",character,key,itemRevision,itemsJson,itemsHash,now)!;
        var heroEvent=(long)Scalar(db,tx,"INSERT INTO native_hero_outbox(character_id,operation_key,hero_id,revision,message,message_sha256,created_ms) VALUES($1,$2,$3,$4,$5::jsonb,$6,$7) RETURNING id",character,key,request.HeroId,heroRevision,projected.After.Json,projected.After.Sha256,now)!;
        var id=(long)Scalar(db,tx,"""
            INSERT INTO native_hero_skill_transactions(character_id,operation_key,fingerprint,hero_id,request,request_sha256,rule_revision,rule_checksum,input_hero,input_hero_sha256,input_item,input_item_sha256,expected_hero_revision,expected_item_revision,input_item_revision,input_hero_operation_key,input_item_operation_key,input_inventory_operation_key,sculpture_cost,ack,ack_sha256,committed_ms)
            VALUES($1,$2,$3,$4,$5::jsonb,$6,$7,$8,$9::jsonb,$10,$11::jsonb,$12,$13,$14,$15,$16,$17,$18,$19,$20::jsonb,$21,$22) RETURNING id
            """,character,key,fingerprint,request.HeroId,request.Json,request.Sha256,rules.Revision,rules.Sha256,before.Json,before.Sha256,item.Json,item.Sha256,expectedHeroRevision,expectedItemRevision,L(itemRow,0),heroKey,itemKey,inventoryKey,projected.SculptureCost,projected.DedicatedAckJson,NativeItemDocumentCodec.Hash(projected.DedicatedAckJson),now)!;
        Execute(db,tx,"INSERT INTO actions(character_id,kind,detail) VALUES($1,'native_hero_skill_upgrade',$2)",character,key+":"+id.ToString(CultureInfo.InvariantCulture));checkpoint?.Invoke("after-outboxes");
        var committed=Load(db,tx,account,character,key,"applied").Result;
        if(committed.Id!=id || committed.ItemEventId!=itemEvent || committed.HeroEventId!=heroEvent)throw new InvalidDataException("Coupled skill commit IDs differ");
        _powerObserver?.Invoke(db,tx,account,character,key,NativeHeroSkillRules.Source,rules.Revision,rules.Sha256);
        checkpoint?.Invoke("before-commit");tx.Commit();checkpoint?.Invoke("after-commit");return committed;
    }
    public NativeHeroSkillTransactionResult Read(long account,long character,string key)
    {
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction(IsolationLevel.RepeatableRead);Execute(db,tx,"SET TRANSACTION READ ONLY");Schemas(db,tx,true);Own(db,tx,account,character,false);
        var r=Load(db,tx,account,character,key,"stored").Result;tx.Commit();return r;
    }
    public NativeHeroSkillTransactionResult[] ReadEventsAfter(long account,long character,long cursor,int limit=64)
    {
        if(cursor<0 || limit is <1 or >128)throw new ArgumentOutOfRangeException(nameof(cursor));
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction(IsolationLevel.RepeatableRead);Execute(db,tx,"SET TRANSACTION READ ONLY");Schemas(db,tx,true);Own(db,tx,account,character,false);
        var watermark=(long)Scalar(db,tx,"SELECT coalesce(max(id),0) FROM native_hero_skill_transactions WHERE character_id=$1",character)!;
        if(cursor>watermark)throw new ArgumentOutOfRangeException(nameof(cursor));
        var keys=Rows(db,tx,"SELECT operation_key FROM native_hero_skill_transactions WHERE character_id=$1 AND id>$2 ORDER BY id LIMIT $3",character,cursor,limit);
        var results=keys.Select(r=>Load(db,tx,account,character,S(r,0),"stored").Result).ToArray();tx.Commit();return results;
    }
    private NativeHeroDeliveryEvent HistoricalHero(NpgsqlConnection db,NpgsqlTransaction tx,long account,long character,string key)
    {
        var source=Scalar(db,tx,"SELECT source FROM native_hero_operations WHERE character_id=$1 AND operation_key=$2",character,key) as string;
        if(source!=NativeHeroSkillRules.Source)return _legacy.VerifyHistoricalHero(db,tx,account,character,key);
        var r=Load(db,tx,account,character,key,"stored").Result;return new(r.HeroEventId,r.HeroRevision,r.Hero,key,source,r.CommittedMs);
    }
    private NativeItemOutboxEvent HistoricalItems(NpgsqlConnection db,NpgsqlTransaction tx,long account,long character,string key)
    {
        var source=Scalar(db,tx,"SELECT source FROM native_item_operations WHERE character_id=$1 AND operation_key=$2",character,key) as string;
        if(source!=NativeHeroSkillRules.Source)return _legacy.VerifyHistoricalItems(db,tx,account,character,key);
        var r=Load(db,tx,account,character,key,"stored").Result;return new(r.ItemEventId,r.ItemRevision,Array.AsReadOnly(new[]{r.Item}),key,r.CommittedMs);
    }
    private (string Fingerprint,NativeHeroSkillTransactionResult Result) Load(NpgsqlConnection db,NpgsqlTransaction tx,long account,long character,string key,string status)
    {
        // Iterative traversal validates each earlier skill booking once and all
        // three input edges; older source validators remain unchanged.
        var pending=new Stack<string>();pending.Push(key);var validated=new Dictionary<string,(string Fingerprint,NativeHeroSkillTransactionResult Result)>();var visited=new HashSet<string>();
        while(pending.Count>0)
        {
            var current=pending.Peek();
            if(validated.ContainsKey(current)){pending.Pop();continue;}
            var entry=Row(db,tx,character,current,current==key?status:"stored");
            if(!visited.Add(current))
            {
                ValidateEdges(entry);validated[current]=(entry.Fingerprint,entry.Result);pending.Pop();continue;
            }
            foreach(var (edge,table) in new[]{(entry.HeroKey,"native_hero_operations"),(entry.ItemKey,"native_item_operations"),(entry.InventoryKey,"native_item_operations")})
            {
                if(Scalar(db,tx,$"SELECT source FROM {table} WHERE character_id=$1 AND operation_key=$2",character,edge) as string!=NativeHeroSkillRules.Source)continue;
                if(edge==current || visited.Contains(edge) && !validated.ContainsKey(edge) && pending.Contains(edge))throw new InvalidDataException("Cyclic skill history");
                if(!validated.ContainsKey(edge))pending.Push(edge);
            }
        }
        return validated[key];
        void ValidateEdges(SkillRow x)
        {
            var hs=Scalar(db,tx,"SELECT source FROM native_hero_operations WHERE character_id=$1 AND operation_key=$2",character,x.HeroKey) as string;
            var h=hs==NativeHeroSkillRules.Source?Hero(validated[x.HeroKey].Result):_legacy.VerifyHistoricalHero(db,tx,account,character,x.HeroKey);
            if(h.Hero!=x.Before || h.Revision!=x.ExpectedHero)throw new InvalidDataException("Immediately preceding hero witness differs");
            foreach(var (k,revision,item) in new[]{(x.ItemKey,x.InputItemRevision,true),(x.InventoryKey,x.ExpectedItem,false)})
            {
                var source=Scalar(db,tx,"SELECT source FROM native_item_operations WHERE character_id=$1 AND operation_key=$2",character,k) as string;
                var i=source==NativeHeroSkillRules.Source?Items(validated[k].Result):_legacy.VerifyHistoricalItems(db,tx,account,character,k);
                if(i.Revision!=revision || item && i.Items.SingleOrDefault(v=>v.Id==x.BeforeItem.Id)!=x.BeforeItem)throw new InvalidDataException("Immediately preceding sculpture/inventory witness differs");
            }
        }
        static NativeHeroDeliveryEvent Hero(NativeHeroSkillTransactionResult r)=>new(r.HeroEventId,r.HeroRevision,r.Hero,r.OperationKey,NativeHeroSkillRules.Source,r.CommittedMs);
        static NativeItemOutboxEvent Items(NativeHeroSkillTransactionResult r)=>new(r.ItemEventId,r.ItemRevision,Array.AsReadOnly(new[]{r.Item}),r.OperationKey,r.CommittedMs);
    }
    private SkillRow Row(NpgsqlConnection db,NpgsqlTransaction tx,long character,string key,string status)
    {
        var r=One(Rows(db,tx,"""
            SELECT x.id,x.fingerprint,x.hero_id,x.request::text,x.request_sha256,x.rule_revision,x.rule_checksum,s.snapshot::text,s.checksum,
                x.input_hero::text,x.input_hero_sha256,x.input_item::text,x.input_item_sha256,x.expected_hero_revision,x.expected_item_revision,x.input_item_revision,
                x.input_hero_operation_key,x.input_item_operation_key,x.input_inventory_operation_key,x.sculpture_cost,x.ack::text,x.ack_sha256,x.committed_ms,
                h.fingerprint,h.hero_id,h.revision,h.realm_schema,h.result_message::text,h.result_sha256,h.source,h.committed_ms,
                i.fingerprint,i.revision,i.result_items::text,i.result_sha256,i.source,i.committed_ms,
                he.id,he.hero_id,he.revision,he.message::text,he.message_sha256,he.created_ms,
                ie.id,ie.revision,ie.items::text,ie.message_sha256,ie.created_ms
            FROM native_hero_skill_transactions x
            LEFT JOIN native_hero_xp_rule_snapshots s ON s.revision=x.rule_revision
            LEFT JOIN native_hero_operations h USING(character_id,operation_key)
            LEFT JOIN native_item_operations i USING(character_id,operation_key)
            LEFT JOIN native_hero_outbox he USING(character_id,operation_key)
            LEFT JOIN native_item_outbox ie USING(character_id,operation_key)
            WHERE x.character_id=$1 AND x.operation_key=$2
            """,character,key));
        var rules=NativeHeroSkillRules.Restore(S(r,7),_catalog,_contract);var request=NativeHeroSkillRequest.Restore(S(r,3));var before=_heroes.Validate(S(r,9),L(r,26));var oldItem=_items.ValidateInfo(S(r,11));
        var projection=rules.Project(before,request,_heroes);var hero=_heroes.Validate(S(r,27),L(r,26));var items=_items.ValidateList(S(r,33),false);
        if(oldItem.Expire.HasValue || oldItem.Count<projection.SculptureCost)throw new InvalidDataException("Invalid original sculpture input");
        var afterItem=_items.ValidateInfo($"{{\"Id\":{request.PieceId},\"Cnt\":{checked(oldItem.Count-projection.SculptureCost)}}}");var canonical=_items.CanonicalList(new[]{afterItem});var hash=NativeItemDocumentCodec.Hash(canonical);
        var fingerprint=Fingerprint(request.Sha256,rules.Sha256,L(r,13),L(r,14));
        if(L(r,0)<1 || fingerprint!=S(r,1) || fingerprint!=S(r,23) || fingerprint!=S(r,31) || I(r,2)!=request.HeroId || I(r,24)!=request.HeroId || I(r,38)!=request.HeroId || request.Sha256!=S(r,4) ||
           rules.Revision!=S(r,5) || rules.Sha256!=S(r,6) || rules.Sha256!=S(r,8) || before.Sha256!=S(r,10) || oldItem.Sha256!=S(r,12) || oldItem.Id!=request.PieceId || L(r,15)>L(r,14) ||
           I(r,19)!=projection.SculptureCost || NativeHeroXpRules.Canonical(S(r,20))!=projection.DedicatedAckJson || NativeItemDocumentCodec.Hash(projection.DedicatedAckJson)!=S(r,21) ||
           hero!=projection.After || hero.Sha256!=S(r,28) || L(r,25)!=checked(L(r,13)+1) || L(r,39)!=L(r,25) || _heroes.Validate(S(r,40),L(r,26))!=hero || hero.Sha256!=S(r,41) ||
           _items.CanonicalList(items)!=canonical || hash!=S(r,34) || L(r,32)!=checked(L(r,14)+1) || L(r,44)!=L(r,32) || _items.CanonicalList(_items.ValidateList(S(r,45),false))!=canonical || hash!=S(r,46) ||
           S(r,29)!=NativeHeroSkillRules.Source || S(r,35)!=NativeHeroSkillRules.Source || new[]{30,36,42,47}.Any(n=>L(r,n)!=L(r,22)))throw new InvalidDataException("Skill request/rules/cost/hero/ack/operations/outboxes differ");
        if((long)Scalar(db,tx,"SELECT count(*) FROM actions WHERE character_id=$1 AND kind='native_hero_skill_upgrade' AND detail=$2",character,key+":"+L(r,0).ToString(CultureInfo.InvariantCulture))! !=1)
            throw new InvalidDataException("Exactly one skill audit required");
        return new(fingerprint,new(status,L(r,0),character,key,rules.Revision,rules.Sha256,projection.SculptureCost,hero,L(r,25),afterItem,L(r,32),L(r,43),L(r,37),projection.DedicatedAckJson,L(r,22)),
            before,oldItem,L(r,13),L(r,14),L(r,15),S(r,16),S(r,17),S(r,18));
    }
    private sealed record SkillRow(string Fingerprint,NativeHeroSkillTransactionResult Result,NativeHeroDocument Before,NativeItemDocument BeforeItem,long ExpectedHero,long ExpectedItem,long InputItemRevision,string HeroKey,string ItemKey,string InventoryKey);
    private static string Key(NpgsqlConnection db,NpgsqlTransaction tx,string table,long character,long revision,int? hero=null)=>S(One(Rows(db,tx,$"SELECT operation_key FROM {table} WHERE character_id=$1 AND revision=$2"+(hero.HasValue?" AND hero_id=$3":""),hero.HasValue?new object[]{character,revision,hero.Value}:new object[]{character,revision})),0);
    private static string Fingerprint(string request,string rules,long hero,long item)=>NativeItemDocumentCodec.Hash(string.Join(':',NativeHeroSkillRules.Source,request,rules,hero.ToString(CultureInfo.InvariantCulture),item.ToString(CultureInfo.InvariantCulture)));
    private static void Own(NpgsqlConnection db,NpgsqlTransaction tx,long account,long character,bool locked)
    {if(account<1 || character<1 || Scalar(db,tx,"SELECT id FROM characters WHERE id=$1 AND account_id=$2"+(locked?" FOR UPDATE":""),character,account) is not long)throw new UnauthorizedAccessException("Foreign skill actor requested");}
    private static NpgsqlCommand Command(NpgsqlConnection db,NpgsqlTransaction tx,string sql,params object[] args){var c=new NpgsqlCommand(sql,db,tx);foreach(var a in args)c.Parameters.AddWithValue(a);return c;}
    private static object? Scalar(NpgsqlConnection db,NpgsqlTransaction tx,string sql,params object[] args){using var c=Command(db,tx,sql,args);return c.ExecuteScalar();}
    private static int Execute(NpgsqlConnection db,NpgsqlTransaction tx,string sql,params object[] args){using var c=Command(db,tx,sql,args);return c.ExecuteNonQuery();}
    private static List<object[]> Rows(NpgsqlConnection db,NpgsqlTransaction tx,string sql,params object[] args){using var c=Command(db,tx,sql,args);using var r=c.ExecuteReader();var rows=new List<object[]>();while(r.Read()){var x=new object[r.FieldCount];r.GetValues(x);rows.Add(x);}return rows;}
    private static object[] One(List<object[]> rows){if(rows.Count!=1 || rows[0].Any(v=>v is DBNull))throw new InvalidDataException("Exactly one complete owned skill witness required");return rows[0];}
    private static string S(object[] r,int i)=>(string)r[i];private static long L(object[] r,int i)=>(long)r[i];private static int I(object[] r,int i)=>(int)r[i];
}
public sealed record NativeHeroSkillTransactionResult(string Status,long Id,long CharacterId,string OperationKey,string RuleRevision,string RuleSha256,int SculptureCost,NativeHeroDocument Hero,long HeroRevision,NativeItemDocument Item,long ItemRevision,long ItemEventId,long HeroEventId,string DedicatedAckJson,long CommittedMs);
public sealed class NativeHeroSkillInsufficientItemsException():Exception("Owned original sculptures are insufficient");
public sealed class NativeHeroSkillRevisionConflictException():Exception("Owned hero/inventory revisions differ");
public sealed class NativeHeroSkillOperationConflictException():Exception("Internal skill operation identity has different parameters");
