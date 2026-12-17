using System.Collections.ObjectModel;
using System.Data;
using System.Globalization;
using System.Text.RegularExpressions;
using Npgsql;
using Rok.Inventory;
using Rok.Persistence;

namespace Rok.Progression;

// Internal server command keys are supplied by the authenticated dispatch
// context, never invented client fields or hashes of legitimate repeat payloads.
// Gateway integration is deliberately a later independently verified step.
public sealed partial class NativeHeroXpTransactionStore:IDisposable
{
    private const string Source="native-xp-consumption";
    private readonly NpgsqlDataSource _data;
    private readonly NativeHeroDocumentCodec _heroes;
    private readonly NativeItemDocumentCodec _items;
    private readonly string _catalogPath,_sql,_migrationHash;
    public NativeHeroXpTransactionStore(string connection,NativeHeroDocumentCodec heroes,NativeItemDocumentCodec items,string experienceCatalogPath)
    {
        var c=new NpgsqlConnectionStringBuilder(connection);
        if(c.Host!="127.0.0.1" || c.Port!=15432 || string.IsNullOrWhiteSpace(c.Password))throw new ArgumentException("Explicit authenticated local XP database required");
        _powerObserver=NativeHeroPowerObservers.Resolve(c.ToString());
        _talentPowerObserver=NativeHeroTalentPowerObservers.Resolve(c.ToString());
        _data=NpgsqlDataSource.Create(c.ToString());_heroes=heroes;_items=items;_catalogPath=experienceCatalogPath;
        using var stream=typeof(NativeHeroXpTransactionStore).Assembly.GetManifestResourceStream("Rok.Progression.Migrations.009_native_hero_xp_transactions.sql")!;
        using var reader=new StreamReader(stream);_sql=reader.ReadToEnd();_migrationHash=NativeItemDocumentCodec.Hash(_sql);
    }
    public void Dispose()=>_data.Dispose();
    public void Initialize()
    {
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();Scalar(db,tx,"SELECT pg_advisory_xact_lock(726510009)");
        if((long)Scalar(db,tx,"SELECT count(*) FROM schema_revisions WHERE revision BETWEEN 1 AND 8")! !=8)throw new InvalidOperationException("Original schemas1..8 must already be installed");
        var installed=Scalar(db,tx,"SELECT checksum FROM schema_revisions WHERE revision=9") as string;
        if(installed is null){Execute(db,tx,_sql);Execute(db,tx,"INSERT INTO schema_revisions(revision,checksum) VALUES(9,$1)",_migrationHash);}
        else if(installed!=_migrationHash)throw new InvalidOperationException("XP schema9 differs; explicit migration required");
        tx.Commit();
    }
    public NativeHeroXpTransactionResult Apply(long account,long character,string operationKey,NativeHeroXpRequest request,NativeHeroXpRules rules,long expectedHeroRevision,long expectedItemRevision,Action<string>? checkpoint=null)
    {
        RequireWritableProgression();
        if(expectedHeroRevision<1 || expectedItemRevision<1 || !Regex.IsMatch(operationKey,"^[A-Za-z0-9_.:-]{1,128}$",RegexOptions.CultureInvariant))throw new ArgumentException("Explicit internal XP command and positive revisions required");
        var fingerprint=Fingerprint(request.Sha256,rules.Sha256,expectedHeroRevision,expectedItemRevision);
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();Installed(db,tx);Own(db,tx,account,character,true);
        if(Scalar(db,tx,"SELECT id FROM native_hero_xp_transactions WHERE character_id=$1 AND operation_key=$2",character,operationKey) is long)
        {
            var replay=Load(db,tx,character,operationKey,"replayed");
            if(replay.Fingerprint!=fingerprint)throw new NativeHeroXpOperationConflictException();tx.Commit();return replay.Result;
        }
        if(Scalar(db,tx,"SELECT EXISTS(SELECT 1 FROM native_item_operations WHERE character_id=$1 AND operation_key=$2) OR EXISTS(SELECT 1 FROM native_hero_operations WHERE character_id=$1 AND operation_key=$2)",character,operationKey) is true)throw new NativeHeroXpOperationConflictException();
        var inventoryRevision=Scalar(db,tx,"SELECT revision FROM native_item_inventory WHERE character_id=$1",character) as long? ??0;
        NativeHeroDocument before;long heroRevision;
        using(var cmd=Command(db,tx,"SELECT revision,realm_schema,message::text,message_sha256,schema_sha256,catalog_sha256 FROM native_hero_state WHERE character_id=$1 AND hero_id=$2",character,request.HeroId))
        using(var r=cmd.ExecuteReader())
        {
            if(!r.Read())throw new UnauthorizedAccessException("Requested hero is not owned");heroRevision=r.GetInt64(0);before=_heroes.Validate(r.GetString(2),r.GetInt64(1));
            if(before.Sha256!=r.GetString(3) || before.SchemaSha256!=r.GetString(4) || before.CatalogSha256!=r.GetString(5))throw new InvalidDataException("Owned hero metadata differs");
        }
        if(heroRevision!=expectedHeroRevision || inventoryRevision!=expectedItemRevision)throw new NativeHeroXpRevisionConflictException();
        var after=_heroes.ProtocolFields(before); // Revalidate all original37 fields before rules/mutation.
        var resultHero=rules.Advance(before,request,_heroes,out var granted);
        var inputItems=new List<NativeItemDocument>();var resultItems=new List<NativeItemDocument>();
        foreach(var cost in request.Items)
        {
            NativeItemDocument item;
            using(var cmd=Command(db,tx,"SELECT revision,item_count,expire_raw,message::text,message_sha256,schema_sha256,catalog_sha256 FROM native_item_state WHERE character_id=$1 AND item_id=$2",character,cost.Id))
            using(var r=cmd.ExecuteReader())
            {
                if(!r.Read())throw new NativeHeroXpInsufficientItemsException();item=_items.ValidateInfo(r.GetString(3));
                if(r.GetInt64(0)>inventoryRevision || item.Count!=r.GetInt64(1) || item.Expire!=(r.IsDBNull(2)?null:(long?)r.GetInt64(2)) || item.Sha256!=r.GetString(4) || _items.SchemaSha256!=r.GetString(5) || _items.CatalogSha256!=r.GetString(6))throw new InvalidDataException("Owned original item metadata differs");
            }
            if(item.Expire.HasValue)throw new NativeHeroXpUnavailableException("Raw optional expiry policy lacks an original consumption gate");
            if(item.Count<cost.Count)throw new NativeHeroXpInsufficientItemsException();inputItems.Add(item);
            resultItems.Add(_items.ValidateInfo($"{{\"Id\":{item.Id},\"Cnt\":{checked(item.Count-cost.Count)}}}"));
        }
        var inputJson=_items.CanonicalList(inputItems);var itemsJson=_items.CanonicalList(resultItems);var itemsHash=NativeItemDocumentCodec.Hash(itemsJson);
        var newHeroRevision=checked(heroRevision+1);var newItemRevision=checked(inventoryRevision+1);var now=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        Execute(db,tx,"INSERT INTO native_hero_xp_rule_snapshots VALUES($1,$2::jsonb,$3) ON CONFLICT(revision) DO NOTHING",rules.Revision,rules.Json,rules.Sha256);
        using(var cmd=Command(db,tx,"SELECT snapshot::text,checksum FROM native_hero_xp_rule_snapshots WHERE revision=$1",rules.Revision))using(var r=cmd.ExecuteReader())
        {if(!r.Read() || NativeHeroXpRules.Canonical(r.GetString(0))!=rules.Json || r.GetString(1)!=rules.Sha256)throw new InvalidDataException("Immutable global XP revision was redefined");}
        checkpoint?.Invoke("after-rules");
        Execute(db,tx,"UPDATE native_item_inventory SET revision=$2,updated_ms=$3 WHERE character_id=$1",character,newItemRevision,now);
        foreach(var item in resultItems)
            Execute(db,tx,"UPDATE native_item_state SET revision=$3,item_count=$4,message=$5::jsonb,message_sha256=$6,source=$7,updated_ms=$8 WHERE character_id=$1 AND item_id=$2",character,item.Id,newItemRevision,item.Count,item.Json,item.Sha256,Source,now);
        Execute(db,tx,"INSERT INTO native_item_operations VALUES($1,$2,$3,$4,$5::jsonb,$6,$7,$8)",character,operationKey,fingerprint,newItemRevision,itemsJson,itemsHash,Source,now);
        checkpoint?.Invoke("after-items");
        Execute(db,tx,"UPDATE native_hero_state SET revision=$3,message=$4::jsonb,message_sha256=$5,source=$6,updated_ms=$7 WHERE character_id=$1 AND hero_id=$2",character,request.HeroId,newHeroRevision,resultHero.Json,resultHero.Sha256,Source,now);
        Execute(db,tx,"INSERT INTO native_hero_operations VALUES($1,$2,$3,$4,$5,$6,$7::jsonb,$8,$9,$10)",character,operationKey,fingerprint,request.HeroId,newHeroRevision,before.RealmSchema,resultHero.Json,resultHero.Sha256,Source,now);
        checkpoint?.Invoke("after-hero");
        var itemEvent=(long)Scalar(db,tx,"INSERT INTO native_item_outbox(character_id,operation_key,revision,items,message_sha256,created_ms) VALUES($1,$2,$3,$4::jsonb,$5,$6) RETURNING id",character,operationKey,newItemRevision,itemsJson,itemsHash,now)!;
        var heroEvent=(long)Scalar(db,tx,"INSERT INTO native_hero_outbox(character_id,operation_key,hero_id,revision,message,message_sha256,created_ms) VALUES($1,$2,$3,$4,$5::jsonb,$6,$7) RETURNING id",character,operationKey,request.HeroId,newHeroRevision,resultHero.Json,resultHero.Sha256,now)!;
        var id=(long)Scalar(db,tx,"""
            INSERT INTO native_hero_xp_transactions(character_id,operation_key,fingerprint,request,request_sha256,rule_revision,rule_checksum,input_hero,input_hero_sha256,input_items,input_items_sha256,expected_hero_revision,expected_item_revision,experience_granted,committed_ms)
            VALUES($1,$2,$3,$4::jsonb,$5,$6,$7,$8::jsonb,$9,$10::jsonb,$11,$12,$13,$14,$15) RETURNING id
            """,character,operationKey,fingerprint,request.Json,request.Sha256,rules.Revision,rules.Sha256,before.Json,before.Sha256,inputJson,NativeItemDocumentCodec.Hash(inputJson),heroRevision,inventoryRevision,granted,now)!;
        Execute(db,tx,"INSERT INTO actions(character_id,kind,detail) VALUES($1,'native_hero_xp_consumption',$2)",character,operationKey+":"+id.ToString(CultureInfo.InvariantCulture));
        checkpoint?.Invoke("after-outboxes");
        var committed=Load(db,tx,character,operationKey,"applied").Result;
        if(committed.Id!=id || committed.ItemEventId!=itemEvent || committed.HeroEventId!=heroEvent)throw new InvalidDataException("Coupled XP operation IDs differ");
        _powerObserver?.Invoke(db,tx,account,character,operationKey,Source,rules.Revision,rules.Sha256);
        checkpoint?.Invoke("before-commit");tx.Commit();checkpoint?.Invoke("after-commit");return committed;
    }
    public NativeHeroXpTransactionResult Read(long account,long character,string operationKey)
    {
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction(IsolationLevel.RepeatableRead);Execute(db,tx,"SET TRANSACTION READ ONLY");Installed(db,tx);Own(db,tx,account,character,false);
        var result=Load(db,tx,character,operationKey,"stored").Result;tx.Commit();return result;
    }
    public NativeHeroXpTransactionResult[] ReadEventsAfter(long account,long character,long cursor,int limit=64)
    {
        if(cursor<0 || limit is <1 or >128)throw new ArgumentOutOfRangeException(nameof(cursor));
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction(IsolationLevel.RepeatableRead);Execute(db,tx,"SET TRANSACTION READ ONLY");Installed(db,tx);Own(db,tx,account,character,false);
        var keys=new List<string>();using(var cmd=Command(db,tx,"SELECT operation_key FROM native_hero_xp_transactions WHERE character_id=$1 AND id>$2 ORDER BY id LIMIT $3",character,cursor,limit))using(var r=cmd.ExecuteReader())while(r.Read())keys.Add(r.GetString(0));
        // Validate the complete selected batch before exposing any event.
        var result=keys.Select(key=>Load(db,tx,character,key,"stored").Result).ToArray();tx.Commit();return result;
    }
    private (string Fingerprint,NativeHeroXpTransactionResult Result) Load(NpgsqlConnection db,NpgsqlTransaction tx,long character,string operationKey,string status)
    {
        if(_skillHistory is null)return LoadUncached(db,tx,character,operationKey,status);
        var context=SkillValidation(db,tx);
        if(tx.IsolationLevel is not (IsolationLevel.RepeatableRead or IsolationLevel.Serializable) && !context.LockedActors.Contains(character))
            return LoadUncached(db,tx,character,operationKey,status);
        var token=(character,operationKey);
        if(context.Xp.TryGetValue(token,out var old))return(old.Fingerprint,old.Result with{Status=status});
        if(!context.ActiveXp.Add(token))throw new InvalidDataException("Cyclic validated XP history");
        try
        {
            var result=LoadUncached(db,tx,character,operationKey,status);context.Xp.Add(token,result);return result;
        }
        finally{context.ActiveXp.Remove(token);}
    }
    private (string Fingerprint,NativeHeroXpTransactionResult Result) LoadUncached(NpgsqlConnection db,NpgsqlTransaction tx,long character,string operationKey,string status)
    {
        object[] v;
        using(var cmd=Command(db,tx,"""
            SELECT x.id,x.operation_key,x.fingerprint,x.request::text,x.request_sha256,x.rule_revision,x.rule_checksum,s.snapshot::text,s.checksum,
              x.input_hero::text,x.input_hero_sha256,x.input_items::text,x.input_items_sha256,x.expected_hero_revision,x.expected_item_revision,x.experience_granted,x.committed_ms,
              i.fingerprint,i.revision,i.result_items::text,i.result_sha256,i.source,i.committed_ms,
              h.fingerprint,h.hero_id,h.revision,h.realm_schema,h.result_message::text,h.result_sha256,h.source,h.committed_ms,
              ie.id,ie.revision,ie.items::text,ie.message_sha256,ie.created_ms,
              he.id,he.hero_id,he.revision,he.message::text,he.message_sha256,he.created_ms
            FROM native_hero_xp_transactions x
            LEFT JOIN native_hero_xp_rule_snapshots s ON s.revision=x.rule_revision
            LEFT JOIN native_item_operations i USING(character_id,operation_key)
            LEFT JOIN native_hero_operations h USING(character_id,operation_key)
            LEFT JOIN native_item_outbox ie USING(character_id,operation_key)
            LEFT JOIN native_hero_outbox he USING(character_id,operation_key)
            WHERE x.character_id=$1 AND x.operation_key=$2
            """,character,operationKey))using(var r=cmd.ExecuteReader())
        {if(!r.Read())throw new InvalidDataException("Owned coupled XP command absent");v=new object[r.FieldCount];r.GetValues(v);if(v.Any(x=>x is DBNull))throw new InvalidDataException("Coupled XP operation/rules/event is incomplete");}
        string S(int n)=>(string)v[n];long L(int n)=>(long)v[n];int I(int n)=>(int)v[n];
        var request=NativeHeroXpRequest.Restore(S(3));var rules=NativeHeroXpRules.Restore(S(7),_catalogPath);
        var before=_heroes.Validate(S(9),L(26));var expectedHero=rules.Advance(before,request,_heroes,out var xp);var hero=_heroes.Validate(S(27),L(26));
        var oldItems=_items.ValidateList(S(11),false);var items=_items.ValidateList(S(19),false);
        var expectedItems=new List<NativeItemDocument>();
        foreach(var cost in request.Items)
        {
            var old=oldItems.SingleOrDefault(x=>x.Id==cost.Id)??throw new InvalidDataException("Original XP cost witness absent");
            if(old.Expire.HasValue || old.Count<cost.Count)throw new InvalidDataException("Stored XP cost witness has expiry/insufficient quantity");
            expectedItems.Add(_items.ValidateInfo($"{{\"Id\":{old.Id},\"Cnt\":{checked(old.Count-cost.Count)}}}"));
        }
        var canonical=_items.CanonicalList(items);var hash=NativeItemDocumentCodec.Hash(canonical);
        var fingerprint=Fingerprint(request.Sha256,rules.Sha256,L(13),L(14));
        if(L(0)<=0 || request.Sha256!=S(4) || rules.Revision!=S(5) || rules.Sha256!=S(6) || rules.Sha256!=S(8) || before.Sha256!=S(10) || NativeItemDocumentCodec.Hash(_items.CanonicalList(oldItems))!=S(12) || oldItems.Count!=request.Items.Count || _items.CanonicalList(expectedItems)!=canonical || hero!=expectedHero || xp!=L(15) || hero.HeroId!=I(24) || hero.HeroId!=I(37) || fingerprint!=S(2) || fingerprint!=S(17) || fingerprint!=S(23) || L(18)!=checked(L(14)+1) || L(25)!=checked(L(13)+1) || hash!=S(20) || hero.Sha256!=S(28) || S(21)!=Source || S(29)!=Source || L(16)!=L(22) || L(16)!=L(30) || L(16)!=L(35) || L(16)!=L(41) || L(18)!=L(32) || L(25)!=L(38) || _items.CanonicalList(_items.ValidateList(S(33),false))!=canonical || hash!=S(34) || _heroes.Validate(S(39),L(26))!=hero || hero.Sha256!=S(40))
            throw new InvalidDataException("Coupled XP request, rules, costs, original document, operation or event witness differs");
        var audits=(long)Scalar(db,tx,"SELECT count(*) FROM actions WHERE character_id=$1 AND kind='native_hero_xp_consumption' AND detail=$2",character,operationKey+":"+L(0).ToString(CultureInfo.InvariantCulture))!;
        if(audits!=1)throw new InvalidDataException("Exactly one coupled XP audit required");
        if(_skillHistory is not null || _questRewards is not null)VerifySkillEraXpInputs(db,tx,character,operationKey,before,oldItems,L(13),L(14));
        return(fingerprint,new(status,L(0),character,operationKey,rules.Revision,rules.Sha256,xp,hero,L(25),items,L(18),L(31),L(36),L(16)));
    }
    private void Installed(NpgsqlConnection db,NpgsqlTransaction tx)
    {if(Scalar(db,tx,"SELECT checksum FROM schema_revisions WHERE revision=9") as string!=_migrationHash)throw new InvalidOperationException("Verified XP schema9 required");}
    private static string Fingerprint(string requestHash,string rulesHash,long heroRevision,long itemRevision)=>NativeItemDocumentCodec.Hash(string.Join(':',requestHash,rulesHash,heroRevision.ToString(CultureInfo.InvariantCulture),itemRevision.ToString(CultureInfo.InvariantCulture),Source));
    private void Own(NpgsqlConnection db,NpgsqlTransaction tx,long account,long character,bool locked)
    {
        if(account<1 || character<1 || Scalar(db,tx,"SELECT id FROM characters WHERE id=$1 AND account_id=$2"+(locked?" FOR UPDATE":""),character,account) is not long)throw new UnauthorizedAccessException("Foreign XP actor requested");
        if(locked && _skillHistory is not null)SkillValidation(db,tx).LockedActors.Add(character);
    }
    private static NpgsqlCommand Command(NpgsqlConnection db,NpgsqlTransaction? tx,string sql,params object[] args)
    {var c=new NpgsqlCommand(sql,db,tx);foreach(var arg in args)c.Parameters.AddWithValue(arg);return c;}
    private static object? Scalar(NpgsqlConnection db,NpgsqlTransaction? tx,string sql,params object[] args){using var c=Command(db,tx,sql,args);return c.ExecuteScalar();}
    private static int Execute(NpgsqlConnection db,NpgsqlTransaction? tx,string sql,params object[] args){using var c=Command(db,tx,sql,args);return c.ExecuteNonQuery();}
}
public sealed record NativeHeroXpTransactionResult(string Status,long Id,long CharacterId,string OperationKey,string RuleRevision,string RuleSha256,long ExperienceGranted,NativeHeroDocument Hero,long HeroRevision,ReadOnlyCollection<NativeItemDocument> Items,long ItemRevision,long ItemEventId,long HeroEventId,long CommittedMs);
