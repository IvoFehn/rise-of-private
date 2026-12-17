using System.Collections.ObjectModel;
using System.Data;
using System.Globalization;
using Npgsql;
using Rok.Inventory;
using Rok.Persistence;

namespace Rok.Progression;

// Read-only delivery preparation. No socket, acknowledgement, or cursor is
// changed here. The caller may advance a returned cursor only after sending
// the complete returned batch successfully. Native wire admission is separate.
public sealed partial class NativeHeroXpTransactionStore
{
    private readonly string _heroMigrationHash=ResourceHash(typeof(NativeHeroStateStore),"Rok.Persistence.Migrations.007_native_hero_state.sql");
    private readonly string _itemMigrationHash=ResourceHash(typeof(NativeItemInventoryStore),"Rok.Inventory.Migrations.008_native_item_inventory.sql");

    public NativeProgressionBootstrap ReadBootstrap(long account,long character)
    {
        if(Retained(character))return ReadRetainedBootstrap(account,character);
        if(_skillHistory is not null)return AdmittedSkillHistory().ReadSkillCombinedBootstrap(account,character);
        using var db=_data.OpenConnection();using var tx=ReadTransaction(db,account,character);
        var heroRows=Rows(db,tx,"""
            SELECT hero_id,revision,realm_schema,message::text,message_sha256,schema_sha256,catalog_sha256,source,updated_ms
            FROM native_hero_state WHERE character_id=$1 ORDER BY hero_id
            """,character);
        var heroes=new List<NativeHeroSnapshot>();
        foreach(var r in heroRows)
        {
            var persisted=_heroes.ValidatePersisted(S(r,3),L(r,2),character,L(r,1),S(r,4),S(r,5),S(r,6),S(r,7),L(r,8));var doc=_heroes.Validate(persisted.Json,persisted.RealmSchema);var source=S(r,7);
            if(doc.HeroId!=I(r,0) || L(r,1)<1 || doc.Sha256!=S(r,4) || persisted.SchemaSha256!=S(r,5) || doc.CatalogSha256!=S(r,6) || L(r,8)<0)
                throw new InvalidDataException("Bootstrap hero metadata differs");
            var witnesses=Rows(db,tx,"SELECT operation_key FROM native_hero_operations WHERE character_id=$1 AND hero_id=$2 AND revision=$3",character,doc.HeroId,L(r,1));
            if(witnesses.Count!=1)throw new InvalidDataException("Exactly one current hero operation required");
            var witness=HeroEvent(db,tx,character,S(witnesses[0],0));
            if(witness.Document!=doc || witness.Revision!=L(r,1) || witness.Source!=source || witness.CreatedMs!=L(r,8))
                throw new InvalidDataException("Current hero state and its validated event differ");
            heroes.Add(new(character,persisted,L(r,1),source,L(r,8)));
        }
        var inventories=Rows(db,tx,"SELECT revision,updated_ms FROM native_item_inventory WHERE character_id=$1",character);
        var revision=inventories.Count==0?0:L(inventories.Single(),0);var updated=inventories.Count==0?0:L(inventories.Single(),1);
        var itemRows=Rows(db,tx,"""
            SELECT item_id,revision,item_count,expire_raw,message::text,message_sha256,schema_sha256,catalog_sha256,source,updated_ms
            FROM native_item_state WHERE character_id=$1 ORDER BY item_id
            """,character);
        var items=new List<NativeItemDocument>();
        var operations=new Dictionary<long,DeliveryItem>();
        foreach(var r in itemRows)
        {
            var doc=_items.ValidatePersistedInfo(S(r,4),character,L(r,1),S(r,5),S(r,6),S(r,7),S(r,8),L(r,9));var expiry=r[3] is DBNull?null:(long?)L(r,3);var itemRevision=L(r,1);
            if(itemRevision<1 || itemRevision>revision || doc.Id!=I(r,0) || doc.Count!=L(r,2) || doc.Expire!=expiry || doc.Sha256!=S(r,5) || _items.CatalogSha256!=S(r,7) || L(r,9)>updated)
                throw new InvalidDataException("Bootstrap item metadata differs");
            if(!operations.TryGetValue(itemRevision,out var witness))
            {
                var keys=Rows(db,tx,"SELECT operation_key FROM native_item_operations WHERE character_id=$1 AND revision=$2",character,itemRevision);
                if(keys.Count!=1)throw new InvalidDataException("Exactly one current item operation required");
                operations.Add(itemRevision,witness=ItemEvent(db,tx,character,S(keys[0],0)));
            }
            if(witness.Items.SingleOrDefault(x=>x.Id==doc.Id)!=doc || witness.Source!=S(r,8) || witness.CreatedMs!=L(r,9))
                throw new InvalidDataException("Current item state and its validated event differ");
            items.Add(doc);
        }
        if(revision>0)
        {
            var keys=Rows(db,tx,"SELECT operation_key FROM native_item_operations WHERE character_id=$1 AND revision=$2",character,revision);
            if(keys.Count!=1 || ItemEvent(db,tx,character,S(keys[0],0)).CreatedMs!=updated)
                throw new InvalidDataException("Inventory revision and latest validated operation differ");
        }
        else if(items.Count!=0 || updated!=0)throw new InvalidDataException("Absent inventory has stored item state");
        var cursor=new NativeProgressionCursor(Watermark(db,tx,"native_item_outbox",character),Watermark(db,tx,"native_hero_outbox",character));
        tx.Commit();return new(character,heroes.AsReadOnly(),new(character,revision,items.AsReadOnly(),updated,cursor.Item),cursor);
    }

    public NativeProgressionDeliveryBatch ReadDeliveryAfter(long account,long character,NativeProgressionCursor cursor,int limit=64)
    {
        if(Retained(character))return ReadRetainedDeliveryAfter(account,character,cursor,limit);
        if(_skillHistory is not null)return AdmittedSkillHistory().ReadSkillCombinedDelivery(account,character,cursor,limit);
        if(cursor.Item<0 || cursor.Hero<0 || limit is <1 or >128)throw new ArgumentOutOfRangeException(nameof(cursor));
        using var db=_data.OpenConnection();using var tx=ReadTransaction(db,account,character);
        if(cursor.Item>Watermark(db,tx,"native_item_outbox",character) || cursor.Hero>Watermark(db,tx,"native_hero_outbox",character))
            throw new ArgumentOutOfRangeException(nameof(cursor),"Delivery cursor exceeds owned committed history");
        var itemKeys=Rows(db,tx,"SELECT operation_key FROM native_item_outbox WHERE character_id=$1 AND id>$2 ORDER BY id LIMIT $3",character,cursor.Item,limit);
        var heroKeys=Rows(db,tx,"SELECT operation_key FROM native_hero_outbox WHERE character_id=$1 AND id>$2 ORDER BY id LIMIT $3",character,cursor.Hero,limit);
        // Validate every selected row, including coupled witnesses, before
        // trimming a page or exposing any messages. LEFT JOIN in the readers
        // rejects a missing operation instead of silently skipping its event.
        var items=itemKeys.Select(k=>ItemEvent(db,tx,character,S(k,0))).ToList();
        var heroes=heroKeys.Select(k=>HeroEvent(db,tx,character,S(k,0))).ToList();
        // A bounded page must not jump past an undelivered predecessor in the
        // other stream. Trim to prefixes until every pending XP counterpart
        // is either included or already covered by the caller's snapshot.
        bool changed;
        do
        {
            changed=false;
            for(var n=0;n<items.Count;n++)
                if(items[n].Xp is { } x && x.HeroEventId>cursor.Hero && !heroes.Any(h=>h.Id==x.HeroEventId))
                {items.RemoveRange(n,items.Count-n);changed=true;break;}
            for(var n=0;n<items.Count;n++)
                if(items[n].Page is { } p && p.HeroEventId>cursor.Hero && !heroes.Any(h=>h.Id==p.HeroEventId))
                {items.RemoveRange(n,items.Count-n);changed=true;break;}
            for(var n=0;n<heroes.Count;n++)
                if(heroes[n].Xp is { } x && x.ItemEventId>cursor.Item && !items.Any(i=>i.Id==x.ItemEventId))
                {heroes.RemoveRange(n,heroes.Count-n);changed=true;break;}
            for(var n=0;n<heroes.Count;n++)
                if(heroes[n].Page is { } p && p.ItemEventId>cursor.Item && !items.Any(i=>i.Id==p.ItemEventId))
                {heroes.RemoveRange(n,heroes.Count-n);changed=true;break;}
        }while(changed);
        var nodes=new Dictionary<string,NativeProgressionDeliveryEvent>(StringComparer.Ordinal);
        string ItemKey(DeliveryItem i)=>i.Xp is { } x?"xp:"+x.Id:i.Page is { } p?"page:"+p.Id:"item:"+i.Id;
        string HeroKey(DeliveryHero h)=>h.Xp is { } x?"xp:"+x.Id:h.Page is { } p?"page:"+p.Id:"hero:"+h.Id;
        foreach(var i in items)nodes.Add(ItemKey(i),new(i.OperationKey,i.CreatedMs,i.Event,null,i.Xp,i.Page));
        foreach(var h in heroes)
        {
            var key=HeroKey(h);
            if(nodes.TryGetValue(key,out var existing))nodes[key]=existing with{Hero=h.Event};
            else nodes.Add(key,new(h.OperationKey,h.CreatedMs,null,h.Event,h.Xp,h.Page));
        }
        // Merge each XP pair into one delivery unit. Preserve both independent
        // outbox orders even across wall-clock adjustments; timestamps alone
        // are not a safe ordering key.
        var prerequisites=nodes.Keys.ToDictionary(k=>k,_=>new HashSet<string>(StringComparer.Ordinal),StringComparer.Ordinal);
        AddOrder(items.Select(ItemKey));AddOrder(heroes.Select(HeroKey));
        var sorted=new List<NativeProgressionDeliveryEvent>();
        while(nodes.Count>0)
        {
            var ready=nodes.Where(p=>prerequisites[p.Key].Count==0).OrderBy(p=>p.Value.CreatedMs).ThenBy(p=>p.Key,StringComparer.Ordinal).FirstOrDefault();
            if(ready.Key is null)throw new InvalidDataException("Coupled outbox ordering is cyclic");
            sorted.Add(ready.Value);nodes.Remove(ready.Key);
            foreach(var set in prerequisites.Values)set.Remove(ready.Key);
        }
        var next=new NativeProgressionCursor(items.Count==0?cursor.Item:items[^1].Id,heroes.Count==0?cursor.Hero:heroes[^1].Id);
        tx.Commit();return new(cursor,next,sorted.AsReadOnly());
        void AddOrder(IEnumerable<string> keys)
        {
            string? previous=null;
            foreach(var key in keys){if(previous is not null && previous!=key)prerequisites[key].Add(previous);previous=key;}
        }
    }

    private DeliveryItem ItemEvent(NpgsqlConnection db,NpgsqlTransaction tx,long character,string key)
        =>CachedSkillHistoryEvent(db,tx,character,key,c=>c.Items,c=>c.ActiveItems,()=>ItemEventUncached(db,tx,character,key));
    private DeliveryItem ItemEventUncached(NpgsqlConnection db,NpgsqlTransaction tx,long character,string key)
    {
        var rows=Rows(db,tx,"""
            SELECT e.id,e.revision,e.items::text,e.message_sha256,e.created_ms,
                   o.fingerprint,o.revision,o.result_items::text,o.result_sha256,o.source,o.committed_ms
            FROM native_item_outbox e LEFT JOIN native_item_operations o USING(character_id,operation_key)
            WHERE e.character_id=$1 AND e.operation_key=$2
            """,character,key);
        var r=Complete(rows);var items=_items.ValidateList(S(r,2),false);var canonical=_items.CanonicalList(items);var hash=NativeItemDocumentCodec.Hash(canonical);var source=S(r,9);
        if(L(r,0)<1 || L(r,1)<1 || hash!=S(r,3) || L(r,1)!=L(r,6) || canonical!=_items.CanonicalList(_items.ValidateList(S(r,7),false)) || hash!=S(r,8) || L(r,4)!=L(r,10))
            throw new InvalidDataException("Item event and operation metadata differ");
        NativeHeroXpTransactionResult? xp=null;NativeTalentPageTransactionResult? page=null;
        if(source==Source)
        {
            xp=Load(db,tx,character,key,"stored").Result;
            if(xp.ItemEventId!=L(r,0) || xp.ItemRevision!=L(r,1) || _items.CanonicalList(xp.Items)!=canonical)
                throw new InvalidDataException("Item event and XP pair differ");
        }
        else if(source==NativeTalentPageRules.Source)
        {
            page=PageEvent(db,tx,character,key,"stored").Result;
            if(page.ItemEventId!=L(r,0) || page.ItemRevision!=L(r,1) || page.Payment.ItemAfter is not { } item || _items.CanonicalList(new[]{item})!=canonical)
                throw new InvalidDataException("Item event and page payment differ");
        }
        else if(source==AdmittedSkillSource)
        {
            var skill=SkillPair(db,tx,character,key).Items;
            if(skill.Id!=L(r,0) || skill.Revision!=L(r,1) || _items.CanonicalList(skill.Items)!=canonical || skill.CreatedMs!=L(r,4))throw new InvalidDataException("Item event and admitted skill pair differ");
        }
        else if(source==NativeQuestRewardStore.Source)
        {
            if(_questRewards is null)throw new InvalidDataException("Quest reward history was not bound");
            var reward=_questRewards.Verify(db,tx,character,key);
            if(reward.Id!=L(r,0) || reward.Revision!=L(r,1) || reward.CreatedMs!=L(r,4) || _items.CanonicalList(reward.Items)!=canonical)
                throw new InvalidDataException("Item event and atomic quest reward differ");
        }
        else if(source=="fixture-only")
        {
            _items.RequireFixtureEventOrigin(character,key,L(r,0),L(r,1),hash,S(r,5),L(r,4));
            if(Scalar(db,tx,"SELECT EXISTS(SELECT 1 FROM native_hero_xp_transactions WHERE character_id=$1 AND operation_key=$2)",character,key) is true)
                throw new InvalidDataException("Fixture item provenance differs");
            FixtureAudit(db,tx,character,key,L(r,1),"native_item_fixture_batch");
        }
        else if(source==NativeItemContinuationStore.Source && !Retained(character))
        {
            // local-new-role-inventory-v1: items of roles without retained baseline come only from the continuation journal;
            // exactly one journal row must carry this operation, revision and outbox event (the journal itself is replayed
            // against the original rules by NativeItemContinuationStore.Verify in every writing transaction).
            if(Scalar(db,tx,"SELECT count(*) FROM native_item_continuations WHERE character_id=$1 AND operation_key=$2 AND revision=$3 AND item_event_id=$4",
                character,key,L(r,1),L(r,0)) is not long one || one!=1)
                throw new InvalidDataException("Item event and continuation journal differ");
        }
        else throw new InvalidDataException("Unadmitted item operation source");
        return new(L(r,0),key,source,L(r,4),items,new(L(r,0),L(r,1),items,key,L(r,4)),xp,page);
    }

    private DeliveryHero HeroEvent(NpgsqlConnection db,NpgsqlTransaction tx,long character,string key)
        =>CachedSkillHistoryEvent(db,tx,character,key,c=>c.Heroes,c=>c.ActiveHeroes,()=>HeroEventUncached(db,tx,character,key));
    private DeliveryHero HeroEventUncached(NpgsqlConnection db,NpgsqlTransaction tx,long character,string key)
    {
        var rows=Rows(db,tx,"""
            SELECT e.id,e.hero_id,e.revision,e.message::text,e.message_sha256,e.created_ms,
                   o.fingerprint,o.hero_id,o.revision,o.realm_schema,o.result_message::text,o.result_sha256,o.source,o.committed_ms
            FROM native_hero_outbox e LEFT JOIN native_hero_operations o USING(character_id,operation_key)
            WHERE e.character_id=$1 AND e.operation_key=$2
            """,character,key);
        var r=Complete(rows);var hero=_heroes.Validate(S(r,3),L(r,9));var operation=_heroes.Validate(S(r,10),L(r,9));var source=S(r,12);
        if(L(r,0)<1 || L(r,2)<1 || hero.HeroId!=I(r,1) || I(r,1)!=I(r,7) || L(r,2)!=L(r,8) || hero!=operation || hero.Sha256!=S(r,4) || hero.Sha256!=S(r,11) || L(r,5)!=L(r,13))
            throw new InvalidDataException("Hero event and operation metadata differ");
        NativeHeroXpTransactionResult? xp=null;NativeTalentPageTransactionResult? page=null;
        if(source==Source)
        {
            xp=Load(db,tx,character,key,"stored").Result;
            if(xp.HeroEventId!=L(r,0) || xp.HeroRevision!=L(r,2) || xp.Hero!=hero)
                throw new InvalidDataException("Hero event and XP pair differ");
        }
        else if(source==NativeTalentPageRules.Source)
        {
            page=PageEvent(db,tx,character,key,"stored").Result;
            if(page.HeroEventId!=L(r,0) || page.HeroRevision!=L(r,2) || page.Hero!=hero)
                throw new InvalidDataException("Hero event and page transaction differ");
        }
        else if(source==NativeHeroTalentPageCompletion.Policy)
        {
            VerifyPageCompletionEvent(db,tx,character,key,L(r,2),hero,S(r,6));
        }
        else if(source==NativeTalentRootRules.Source)
        {
            VerifyTalentRootEvent(db,tx,character,key,L(r,2),hero,S(r,6));
        }
        else if(source==NativeNormalTalentRules.Source)
        {
            VerifyNormalTalentEvent(db,tx,character,key,L(r,2),hero,S(r,6));
        }
        else if(source==AdmittedSkillSource)
        {
            var skill=SkillPair(db,tx,character,key).Hero;
            if(skill.Id!=L(r,0) || skill.Revision!=L(r,2) || skill.Hero!=hero || skill.CreatedMs!=L(r,5))throw new InvalidDataException("Hero event and admitted skill pair differ");
        }
        else if(source is "fixture-only" or "legacy-native-fixture-import")
        {
            var fingerprint=NativeItemDocumentCodec.Hash(string.Join(':',hero.HeroId.ToString(CultureInfo.InvariantCulture),hero.RealmSchema.ToString(CultureInfo.InvariantCulture),(L(r,2)-1).ToString(CultureInfo.InvariantCulture),hero.Sha256,source));
            if(fingerprint!=S(r,6) || Scalar(db,tx,"SELECT EXISTS(SELECT 1 FROM native_hero_xp_transactions WHERE character_id=$1 AND operation_key=$2)",character,key) is true)
                throw new InvalidDataException("Fixture hero provenance differs");
            FixtureAudit(db,tx,character,key,L(r,2),"native_hero_fixture_snapshot");
        }
        else throw new InvalidDataException("Unadmitted hero operation source");
        return new(L(r,0),key,source,L(r,5),hero,L(r,2),new(L(r,0),L(r,2),hero,key,source,L(r,5)),xp,page);
    }

    private NpgsqlTransaction ReadTransaction(NpgsqlConnection db,long account,long character)
    {
        var tx=db.BeginTransaction(IsolationLevel.RepeatableRead);
        try
        {
            Execute(db,tx,"SET TRANSACTION READ ONLY");Installed(db,tx);Own(db,tx,account,character,false);
            if(Scalar(db,tx,"SELECT checksum FROM schema_revisions WHERE revision=7") as string!=_heroMigrationHash || Scalar(db,tx,"SELECT checksum FROM schema_revisions WHERE revision=8") as string!=_itemMigrationHash)
                throw new InvalidDataException("Original hero/item migration checksums differ");
            return tx;
        }
        catch{tx.Dispose();throw;}
    }
    private static void FixtureAudit(NpgsqlConnection db,NpgsqlTransaction tx,long character,string key,long revision,string kind)
    {
        if((long)Scalar(db,tx,"SELECT count(*) FROM actions WHERE character_id=$1 AND kind=$2 AND detail=$3",character,kind,key+":"+revision.ToString(CultureInfo.InvariantCulture))! !=1)
            throw new InvalidDataException("Exactly one fixture audit required");
    }
    private static long Watermark(NpgsqlConnection db,NpgsqlTransaction tx,string table,long character)=>(long)Scalar(db,tx,$"SELECT coalesce(max(id),0) FROM {table} WHERE character_id=$1",character)!;
    private static List<object[]> Rows(NpgsqlConnection db,NpgsqlTransaction tx,string sql,params object[] args)
    {
        using var cmd=Command(db,tx,sql,args);using var r=cmd.ExecuteReader();var rows=new List<object[]>();
        while(r.Read()){var v=new object[r.FieldCount];r.GetValues(v);rows.Add(v);}return rows;
    }
    private static object[] Complete(List<object[]> rows)
    {
        if(rows.Count!=1 || rows[0].Any(x=>x is DBNull))throw new InvalidDataException("Exactly one complete owned event/operation required");return rows[0];
    }
    private static string ResourceHash(Type type,string name)
    {
        using var s=type.Assembly.GetManifestResourceStream(name)!;using var r=new StreamReader(s);return NativeItemDocumentCodec.Hash(r.ReadToEnd());
    }
    private static string S(object[] r,int n)=>(string)r[n];
    private static long L(object[] r,int n)=>(long)r[n];
    private static int I(object[] r,int n)=>(int)r[n];
    private sealed record DeliveryItem(long Id,string OperationKey,string Source,long CreatedMs,ReadOnlyCollection<NativeItemDocument> Items,NativeItemOutboxEvent Event,NativeHeroXpTransactionResult? Xp,NativeTalentPageTransactionResult? Page=null);
    private sealed record DeliveryHero(long Id,string OperationKey,string Source,long CreatedMs,NativeHeroDocument Document,long Revision,NativeHeroDeliveryEvent Event,NativeHeroXpTransactionResult? Xp,NativeTalentPageTransactionResult? Page=null);
}

public sealed record NativeProgressionCursor(long Item,long Hero);
public sealed record NativeProgressionBootstrap(long CharacterId,ReadOnlyCollection<NativeHeroSnapshot> Heroes,NativeItemInventorySnapshot Inventory,NativeProgressionCursor Cursor);
public sealed record NativeHeroDeliveryEvent(long Id,long Revision,NativeHeroDocument Hero,string OperationKey,string Source,long CreatedMs);
public sealed record NativeProgressionDeliveryEvent(string OperationKey,long CreatedMs,NativeItemOutboxEvent? Items,NativeHeroDeliveryEvent? Hero,NativeHeroXpTransactionResult? Xp,NativeTalentPageTransactionResult? Page=null);
public sealed record NativeProgressionDeliveryBatch(NativeProgressionCursor Before,NativeProgressionCursor After,ReadOnlyCollection<NativeProgressionDeliveryEvent> Events);
