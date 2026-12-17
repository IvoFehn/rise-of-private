using System.Collections.ObjectModel;
using System.Data;
using Npgsql;
using Rok.Inventory;
using Rok.Persistence;
using Rok.Progression;

namespace Rok.Skills;

// Read-only combined history. Sending, native responses and cursor persistence
// remain the gateway's responsibility and have a separate acceptance gate.
public sealed partial class NativeHeroSkillTransactionStore
{
    public NativeProgressionBootstrap ReadCombinedBootstrap(long account,long character,Action<string>? observationCheckpoint=null)
    {
        using var db=_data.OpenConnection();using var tx=CombinedRead(db,account,character);
        var heroes=new List<NativeHeroSnapshot>();
        foreach(var r in Rows(db,tx,"SELECT hero_id,revision,realm_schema,message::text,message_sha256,schema_sha256,catalog_sha256,source,updated_ms FROM native_hero_state WHERE character_id=$1 ORDER BY hero_id",character))
        {
            var doc=_heroes.Validate(S(r,3),L(r,2));
            if(doc.HeroId!=I(r,0) || L(r,1)<1 || doc.Sha256!=S(r,4) || doc.SchemaSha256!=S(r,5) || doc.CatalogSha256!=S(r,6) || L(r,8)<0)throw new InvalidDataException("Combined bootstrap hero metadata differs");
            var key=Key(db,tx,"native_hero_operations",character,L(r,1),doc.HeroId);var h=HistoricalHero(db,tx,account,character,key);
            if(h.Hero!=doc || h.Revision!=L(r,1) || h.Source!=S(r,7) || h.CreatedMs!=L(r,8))throw new InvalidDataException("Combined current hero and immutable history differ");
            heroes.Add(new(character,doc,L(r,1),S(r,7),L(r,8)));
        }
        observationCheckpoint?.Invoke("after-heroes");
        var inventories=Rows(db,tx,"SELECT revision,updated_ms FROM native_item_inventory WHERE character_id=$1",character);
        var revision=inventories.Count==0?0:L(inventories.Single(),0);var updated=inventories.Count==0?0:L(inventories.Single(),1);
        var items=new List<NativeItemDocument>();var operations=new Dictionary<long,NativeSkillProgressionDeliveryEvent>();
        foreach(var r in Rows(db,tx,"SELECT item_id,revision,item_count,expire_raw,message::text,message_sha256,schema_sha256,catalog_sha256,source,updated_ms FROM native_item_state WHERE character_id=$1 ORDER BY item_id",character))
        {
            var doc=_items.ValidateInfo(S(r,4));var expiry=r[3] is DBNull?(long?)null:L(r,3);var itemRevision=L(r,1);
            if(itemRevision<1 || itemRevision>revision || doc.Id!=I(r,0) || doc.Count!=L(r,2) || doc.Expire!=expiry || doc.Sha256!=S(r,5) || _items.SchemaSha256!=S(r,6) || _items.CatalogSha256!=S(r,7) || L(r,9)>updated)throw new InvalidDataException("Combined bootstrap item metadata differs");
            if(!operations.TryGetValue(itemRevision,out var witness))
            {
                witness=CombinedItem(db,tx,account,character,Key(db,tx,"native_item_operations",character,itemRevision));operations.Add(itemRevision,witness);
            }
            var source=witness.Skill is not null?NativeHeroSkillRules.Source:S(One(Rows(db,tx,"SELECT source FROM native_item_operations WHERE character_id=$1 AND operation_key=$2",character,witness.OperationKey)),0);
            if(witness.Items!.Items.SingleOrDefault(i=>i.Id==doc.Id)!=doc || source!=S(r,8) || witness.CreatedMs!=L(r,9))throw new InvalidDataException("Combined current item and immutable history differ");
            items.Add(doc);
        }
        if(revision>0)
        {
            var latest=CombinedItem(db,tx,account,character,Key(db,tx,"native_item_operations",character,revision));
            if(latest.Items!.Revision!=revision || latest.CreatedMs!=updated)throw new InvalidDataException("Combined inventory revision differs from latest history");
        }
        else if(items.Count!=0 || updated!=0)throw new InvalidDataException("Absent combined inventory has state");
        var cursor=CombinedWatermark(db,tx,character);tx.Commit();return new(character,heroes.AsReadOnly(),new(character,revision,items.AsReadOnly(),updated,cursor.Item),cursor);
    }

    public NativeSkillProgressionDeliveryBatch ReadCombinedDeliveryAfter(long account,long character,NativeProgressionCursor cursor,int limit=64)
    {
        if(cursor.Item<0 || cursor.Hero<0 || limit is <1 or >128)throw new ArgumentOutOfRangeException(nameof(cursor));
        using var db=_data.OpenConnection();using var tx=CombinedRead(db,account,character);var watermark=CombinedWatermark(db,tx,character);
        if(cursor.Item>watermark.Item || cursor.Hero>watermark.Hero)throw new ArgumentOutOfRangeException(nameof(cursor),"Cursor exceeds owned committed history");
        var items=Rows(db,tx,"SELECT operation_key FROM native_item_outbox WHERE character_id=$1 AND id>$2 ORDER BY id LIMIT $3",character,cursor.Item,limit).Select(r=>CombinedItem(db,tx,account,character,S(r,0))).ToList();
        var heroes=Rows(db,tx,"SELECT operation_key FROM native_hero_outbox WHERE character_id=$1 AND id>$2 ORDER BY id LIMIT $3",character,cursor.Hero,limit).Select(r=>CombinedHero(db,tx,account,character,S(r,0))).ToList();
        // Every selected event and its complete immutable pair has already been
        // validated. Expose only prefixes whose pending counterparts fit too.
        bool changed;
        do
        {
            changed=false;
            for(var n=0;n<items.Count;n++)
            {
                var counterpart=PairHero(items[n]);
                if(counterpart>cursor.Hero && !heroes.Any(h=>h.Hero!.Id==counterpart)){items.RemoveRange(n,items.Count-n);changed=true;break;}
            }
            for(var n=0;n<heroes.Count;n++)
            {
                var counterpart=PairItem(heroes[n]);
                if(counterpart>cursor.Item && !items.Any(i=>i.Items!.Id==counterpart)){heroes.RemoveRange(n,heroes.Count-n);changed=true;break;}
            }
        }while(changed);
        var nodes=new Dictionary<string,NativeSkillProgressionDeliveryEvent>(StringComparer.Ordinal);
        foreach(var i in items)nodes.Add(NodeKey(i),i);
        foreach(var h in heroes)
        {
            var key=NodeKey(h);
            if(nodes.TryGetValue(key,out var existing))
            {
                if(existing.OperationKey!=h.OperationKey || existing.CreatedMs!=h.CreatedMs || PairHero(existing)!=h.Hero!.Id || PairItem(h)!=existing.Items!.Id)throw new InvalidDataException("Combined coupled identities differ");
                nodes[key]=existing with{Hero=h.Hero};
            }
            else nodes.Add(key,h);
        }
        var prerequisites=nodes.Keys.ToDictionary(k=>k,_=>new HashSet<string>(StringComparer.Ordinal),StringComparer.Ordinal);AddOrder(items);AddOrder(heroes);
        var sorted=new List<NativeSkillProgressionDeliveryEvent>();
        while(nodes.Count>0)
        {
            var ready=nodes.Where(p=>prerequisites[p.Key].Count==0).OrderBy(p=>p.Value.CreatedMs).ThenBy(p=>p.Key,StringComparer.Ordinal).FirstOrDefault();
            if(ready.Key is null)throw new InvalidDataException("Combined coupled outbox ordering is cyclic");
            sorted.Add(ready.Value);nodes.Remove(ready.Key);foreach(var deps in prerequisites.Values)deps.Remove(ready.Key);
        }
        var next=new NativeProgressionCursor(items.Count==0?cursor.Item:items[^1].Items!.Id,heroes.Count==0?cursor.Hero:heroes[^1].Hero!.Id);
        tx.Commit();return new(cursor,next,sorted.AsReadOnly());
        void AddOrder(IEnumerable<NativeSkillProgressionDeliveryEvent> events)
        {
            string? previous=null;foreach(var e in events){var key=NodeKey(e);if(previous is not null && previous!=key)prerequisites[key].Add(previous);previous=key;}
        }
    }
    private NpgsqlTransaction CombinedRead(NpgsqlConnection db,long account,long character)
    {
        var tx=db.BeginTransaction(IsolationLevel.RepeatableRead);
        try{Execute(db,tx,"SET TRANSACTION READ ONLY");Schemas(db,tx,true);Own(db,tx,account,character,false);return tx;}
        catch{tx.Dispose();throw;}
    }
    private static NativeProgressionCursor CombinedWatermark(NpgsqlConnection db,NpgsqlTransaction tx,long character)=>new((long)Scalar(db,tx,"SELECT coalesce(max(id),0) FROM native_item_outbox WHERE character_id=$1",character)!,(long)Scalar(db,tx,"SELECT coalesce(max(id),0) FROM native_hero_outbox WHERE character_id=$1",character)!);
    private NativeSkillProgressionDeliveryEvent CombinedItem(NpgsqlConnection db,NpgsqlTransaction tx,long account,long character,string key)
    {
        var source=Scalar(db,tx,"SELECT source FROM native_item_operations WHERE character_id=$1 AND operation_key=$2",character,key) as string;
        if(source!=NativeHeroSkillRules.Source)return FromLegacy(_legacy.VerifyHistoricalDeliveryItems(db,tx,account,character,key));
        var r=Load(db,tx,account,character,key,"stored").Result;return new(key,r.CommittedMs,new(r.ItemEventId,r.ItemRevision,Array.AsReadOnly(new[]{r.Item}),key,r.CommittedMs),null,null,null,r);
    }
    private NativeSkillProgressionDeliveryEvent CombinedHero(NpgsqlConnection db,NpgsqlTransaction tx,long account,long character,string key)
    {
        var source=Scalar(db,tx,"SELECT source FROM native_hero_operations WHERE character_id=$1 AND operation_key=$2",character,key) as string;
        if(source!=NativeHeroSkillRules.Source)return FromLegacy(_legacy.VerifyHistoricalDeliveryHero(db,tx,account,character,key));
        var r=Load(db,tx,account,character,key,"stored").Result;return new(key,r.CommittedMs,null,new(r.HeroEventId,r.HeroRevision,r.Hero,key,source,r.CommittedMs),null,null,r);
    }
    private static NativeSkillProgressionDeliveryEvent FromLegacy(NativeProgressionDeliveryEvent e)=>new(e.OperationKey,e.CreatedMs,e.Items,e.Hero,e.Xp,e.Page,null);
    private static long PairHero(NativeSkillProgressionDeliveryEvent e)=>e.Skill?.HeroEventId??e.Xp?.HeroEventId??e.Page?.HeroEventId??0;
    private static long PairItem(NativeSkillProgressionDeliveryEvent e)=>e.Skill?.ItemEventId??e.Xp?.ItemEventId??e.Page?.ItemEventId??0;
    private static string NodeKey(NativeSkillProgressionDeliveryEvent e)=>e.Skill is { } s?"skill:"+s.Id:e.Xp is { } x?"xp:"+x.Id:e.Page is { } p?"page:"+p.Id:e.Items is { } i?"item:"+i.Id:"hero:"+e.Hero!.Id;
}
public sealed record NativeSkillProgressionDeliveryEvent(string OperationKey,long CreatedMs,NativeItemOutboxEvent? Items,NativeHeroDeliveryEvent? Hero,NativeHeroXpTransactionResult? Xp,NativeTalentPageTransactionResult? Page,NativeHeroSkillTransactionResult? Skill);
public sealed record NativeSkillProgressionDeliveryBatch(NativeProgressionCursor Before,NativeProgressionCursor After,ReadOnlyCollection<NativeSkillProgressionDeliveryEvent> Events);
