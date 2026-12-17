using System.Collections.ObjectModel;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Npgsql;
using Rok.Inventory;
using Rok.Persistence;

namespace Rok.Progression;

public sealed partial class NativeHeroXpTransactionStore
{
    private readonly string _pageActionMigrationHash=ResourceHash(typeof(NativeHeroXpTransactionStore),"Rok.Progression.Migrations.013_native_talent_page_actions.sql");
    private string[]? _pageEvidence;
    public void PinTalentPageEvidence(string original,string native,string staticContract,string confirmation,string price,string projection)
    {
        var paths=new[]{original,native,staticContract,confirmation,price,projection}.Select(Path.GetFullPath).ToArray();
        var hashes=new[]{NativeNormalTalentRules.OriginalDataSha,NativeNormalTalentRules.NativeReadSha,NativeTalentPageProjection.StaticContractSha,NativeTalentPageProjection.ConfirmationContractSha,NativeTalentPageRules.PriceProofSha,NativeTalentPageRules.ProjectionProofSha};
        for(var i=0;i<paths.Length;i++)if(NativeItemDocumentCodec.Hash(File.ReadAllBytes(paths[i]))!=hashes[i])throw new InvalidDataException("Pinned page action witness differs");
        _pageEvidence=paths;
    }
    public void InitializeTalentPageActions()
    {
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();Installed(db,tx);NormalTalentInstalled(db,tx);Scalar(db,tx,"SELECT pg_advisory_xact_lock(726510013)");
        var prior=Scalar(db,tx,"SELECT checksum FROM schema_revisions WHERE revision=13") as string;
        if(prior is null)
        {
            using var s=typeof(NativeHeroXpTransactionStore).Assembly.GetManifestResourceStream("Rok.Progression.Migrations.013_native_talent_page_actions.sql")!;using var r=new StreamReader(s);Execute(db,tx,r.ReadToEnd());
            Execute(db,tx,"INSERT INTO schema_revisions(revision,checksum) VALUES(13,$1)",_pageActionMigrationHash);
        }
        else if(prior!=_pageActionMigrationHash)throw new InvalidDataException("Page schema13 checksum differs");
        tx.Commit();
    }
    public NativeTalentPageTransactionResult ApplyTalentPage(long account,long character,string key,NativeTalentPageCommand request,NativeTalentPageRules rules,long expectedHeroRevision,long expectedItemRevision,long expectedGems,Action<string>? checkpoint=null)
    {
        RequireWritableProgression();
        if(expectedHeroRevision<1 || expectedItemRevision<1 || expectedGems<0 || !Regex.IsMatch(key,"^[A-Za-z0-9_.:-]{1,128}$",RegexOptions.CultureInvariant))throw new ArgumentException("Owned page command/revisions/balance required");
        var fingerprint=PageFingerprint(request,rules.Sha256,expectedHeroRevision,expectedItemRevision,expectedGems);
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();Installed(db,tx);PageActionsInstalled(db,tx);Own(db,tx,account,character,true);
        if(Scalar(db,tx,"SELECT id FROM native_talent_page_transactions WHERE character_id=$1 AND operation_key=$2",character,key) is long)
        {
            var replay=PageEvent(db,tx,character,key,"replayed");if(replay.Fingerprint!=fingerprint)throw new NativeTalentPageOperationConflictException();tx.Commit();return replay.Result;
        }
        if(Scalar(db,tx,"SELECT EXISTS(SELECT 1 FROM native_item_operations WHERE character_id=$1 AND operation_key=$2) OR EXISTS(SELECT 1 FROM native_hero_operations WHERE character_id=$1 AND operation_key=$2)",character,key) is true)throw new NativeTalentPageOperationConflictException();
        var current=Complete(Rows(db,tx,"SELECT revision,realm_schema,message::text,message_sha256,schema_sha256,catalog_sha256,source,updated_ms FROM native_hero_state WHERE character_id=$1 AND hero_id=$2",character,request.HeroId));
        var before=_heroes.Validate(S(current,2),L(current,1));var heroRevision=L(current,0);
        if(before.HeroId!=request.HeroId || before.Sha256!=S(current,3) || before.SchemaSha256!=S(current,4) || before.CatalogSha256!=S(current,5))throw new InvalidDataException("Owned page hero metadata differs");
        var inventory=Complete(Rows(db,tx,"SELECT revision,updated_ms FROM native_item_inventory WHERE character_id=$1",character));var itemRevision=L(inventory,0);
        var gems=Scalar(db,tx,"SELECT amount FROM resources WHERE character_id=$1 AND kind='gems'",character) as long? ??throw new InvalidDataException("Owned gems absent");
        if(heroRevision!=expectedHeroRevision || itemRevision!=expectedItemRevision || gems!=expectedGems)throw new NativeTalentPageRevisionConflictException();
        var heroKey=S(Complete(Rows(db,tx,"SELECT operation_key FROM native_hero_operations WHERE character_id=$1 AND hero_id=$2 AND revision=$3",character,request.HeroId,heroRevision)),0);
        var witness=HeroEvent(db,tx,character,heroKey);
        if(witness.Document!=before || witness.Source!=S(current,6) || witness.CreatedMs!=L(current,7))throw new InvalidDataException("Page input hero lacks immutable provenance");
        var inventoryKey=S(Complete(Rows(db,tx,"SELECT operation_key FROM native_item_operations WHERE character_id=$1 AND revision=$2",character,itemRevision)),0);
        if(ItemEvent(db,tx,character,inventoryKey).CreatedMs!=L(inventory,1))throw new InvalidDataException("Current inventory provenance differs");
        NativeItemDocument? item=null;long inputItemRevision=0;
        if(request.Api!=394)
        {
            var rows=Rows(db,tx,"SELECT revision,message::text,item_count,message_sha256,schema_sha256,catalog_sha256,source,updated_ms FROM native_item_state WHERE character_id=$1 AND item_id=131",character);
            if(rows.Count>0)
            {
                var r=Complete(rows);inputItemRevision=L(r,0);item=_items.ValidateInfo(S(r,1));
                if(inputItemRevision>itemRevision || item.Id!=131 || item.Count!=L(r,2) || item.Sha256!=S(r,3) || _items.SchemaSha256!=S(r,4) || _items.CatalogSha256!=S(r,5))throw new InvalidDataException("Owned reset item metadata differs");
                var itemKey=S(Complete(Rows(db,tx,"SELECT operation_key FROM native_item_operations WHERE character_id=$1 AND revision=$2",character,inputItemRevision)),0);var iw=ItemEvent(db,tx,character,itemKey);
                if(iw.Items.SingleOrDefault(x=>x.Id==131)!=item || iw.Source!=S(r,6) || iw.CreatedMs!=L(r,7))throw new InvalidDataException("Owned reset item lacks immutable provenance");
            }
        }
        var plan=rules.Plan(before,request,item,gems,_heroes,_items);var now=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();var nextHero=checked(heroRevision+1);var nextItem=checked(itemRevision+(plan.Payment.Kind=="item"?1:0));
        Execute(db,tx,"INSERT INTO native_hero_xp_rule_snapshots VALUES($1,$2::jsonb,$3) ON CONFLICT(revision) DO NOTHING",rules.Revision,rules.Json,rules.Sha256);
        var snapshot=Complete(Rows(db,tx,"SELECT snapshot::text,checksum FROM native_hero_xp_rule_snapshots WHERE revision=$1",rules.Revision));
        if(NativeHeroXpRules.Canonical(S(snapshot,0))!=rules.Json || S(snapshot,1)!=rules.Sha256)throw new InvalidDataException("Immutable page configuration was redefined");
        checkpoint?.Invoke("after-rules");
        if(plan.Payment.Kind=="item")
        {
            var updated=plan.Payment.ItemAfter!;var list=_items.CanonicalList(new[]{updated});var hash=NativeItemDocumentCodec.Hash(list);
            Execute(db,tx,"UPDATE native_item_inventory SET revision=$2,updated_ms=$3 WHERE character_id=$1",character,nextItem,now);
            if(Execute(db,tx,"UPDATE native_item_state SET revision=$2,item_count=$3,message=$4::jsonb,message_sha256=$5,source=$6,updated_ms=$7 WHERE character_id=$1 AND item_id=131",character,nextItem,updated.Count,updated.Json,updated.Sha256,NativeTalentPageRules.Source,now)!=1)throw new InvalidDataException("Owned item disappeared");
            Execute(db,tx,"INSERT INTO native_item_operations VALUES($1,$2,$3,$4,$5::jsonb,$6,$7,$8)",character,key,fingerprint,nextItem,list,hash,NativeTalentPageRules.Source,now);
            Execute(db,tx,"INSERT INTO native_item_outbox(character_id,operation_key,revision,items,message_sha256,created_ms) VALUES($1,$2,$3,$4::jsonb,$5,$6)",character,key,nextItem,list,hash,now);
        }
        else if(plan.Payment.Kind=="gems" && Execute(db,tx,"UPDATE resources SET amount=$3 WHERE character_id=$1 AND kind='gems' AND amount=$2",character,gems,plan.Payment.GemsAfter)!=1)throw new NativeTalentPageRevisionConflictException();
        checkpoint?.Invoke("after-payment");
        Execute(db,tx,"UPDATE native_hero_state SET revision=$3,message=$4::jsonb,message_sha256=$5,source=$6,updated_ms=$7 WHERE character_id=$1 AND hero_id=$2",character,request.HeroId,nextHero,plan.Hero.Json,plan.Hero.Sha256,NativeTalentPageRules.Source,now);
        Execute(db,tx,"INSERT INTO native_hero_operations VALUES($1,$2,$3,$4,$5,$6,$7::jsonb,$8,$9,$10)",character,key,fingerprint,request.HeroId,nextHero,before.RealmSchema,plan.Hero.Json,plan.Hero.Sha256,NativeTalentPageRules.Source,now);
        checkpoint?.Invoke("after-hero");
        var heroEvent=(long)Scalar(db,tx,"INSERT INTO native_hero_outbox(character_id,operation_key,hero_id,revision,message,message_sha256,created_ms) VALUES($1,$2,$3,$4,$5::jsonb,$6,$7) RETURNING id",character,key,request.HeroId,nextHero,plan.Hero.Json,plan.Hero.Sha256,now)!;
        var payment=plan.Payment.Json;
        var id=(long)Scalar(db,tx,"""
            INSERT INTO native_talent_page_transactions(character_id,operation_key,fingerprint,api,request,request_sha256,rule_revision,rule_checksum,input_hero,input_hero_sha256,expected_hero_revision,expected_item_revision,input_item_revision,expected_gems,payment,payment_sha256,committed_ms)
            VALUES($1,$2,$3,$4,$5::jsonb,$6,$7,$8,$9::jsonb,$10,$11,$12,$13,$14,$15::jsonb,$16,$17) RETURNING id
            """,character,key,fingerprint,request.Api,request.Json,request.Sha256,rules.Revision,rules.Sha256,before.Json,before.Sha256,heroRevision,itemRevision,inputItemRevision,gems,payment,NativeItemDocumentCodec.Hash(payment),now)!;
        Execute(db,tx,"INSERT INTO actions(character_id,kind,detail) VALUES($1,'native_talent_page_action',$2)",character,key+":"+id.ToString(CultureInfo.InvariantCulture));
        checkpoint?.Invoke("after-outboxes");
        var result=PageEvent(db,tx,character,key,"applied").Result;
        if(result.Id!=id || result.HeroEventId!=heroEvent)throw new InvalidDataException("Page booking witness IDs differ");
        _talentPowerObserver?.Invoke(db,tx,account,character,key,NativeTalentPageRules.Source,rules.Revision,rules.Sha256);
        checkpoint?.Invoke("before-commit");tx.Commit();return result;
    }
    public NativeTalentPageTransactionResult ReadTalentPage(long account,long character,string key)
    {
        using var db=_data.OpenConnection();using var tx=ReadTransaction(db,account,character);PageActionsInstalled(db,tx);var r=PageEvent(db,tx,character,key,"stored").Result;tx.Commit();return r;
    }
    private PageWitness PageEvent(NpgsqlConnection db,NpgsqlTransaction tx,long character,string key,string status)
    {
        PageActionsInstalled(db,tx);var row=PageRow(db,tx,character,key,status);
        // Traverse mixed normal/page hero history and item dependencies without
        // recursive stack growth or trusting an unvalidated predecessor cache.
        var pending=new Queue<(NativeHeroDocument? Hero,NativeItemDocument? Item,long Revision)>();var seen=new Dictionary<(char Kind,int Id,long Revision),string>();Enqueue(row);
        while(pending.TryDequeue(out var p))
        {
            var marker=(p.Hero is null?'i':'h',p.Hero?.HeroId??p.Item!.Id,p.Revision);var hash=p.Hero?.Sha256??p.Item!.Sha256;
            if(seen.TryGetValue(marker,out var prior)){if(prior!=hash)throw new InvalidDataException("History revision has conflicting content");continue;}seen.Add(marker,hash);
            var keys=p.Hero is not null?Rows(db,tx,"SELECT operation_key,source FROM native_hero_operations WHERE character_id=$1 AND hero_id=$2 AND revision=$3",character,p.Hero.HeroId,p.Revision):Rows(db,tx,"SELECT operation_key,source FROM native_item_operations WHERE character_id=$1 AND revision=$2",character,p.Revision);var k=Complete(keys);
            if(S(k,1)==NativeTalentPageRules.Source)
            {
                var previous=PageRow(db,tx,character,S(k,0),"stored");
                if(p.Hero is not null?previous.Result.Hero!=p.Hero || previous.Result.HeroRevision!=p.Revision:previous.Result.Payment.ItemAfter!=p.Item || previous.Result.ItemRevision!=p.Revision)throw new InvalidDataException("Page history predecessor differs");Enqueue(previous);
            }
            else if(p.Hero is not null && S(k,1)==NativeNormalTalentRules.Source)
            {
                var previous=NormalTalentRow(db,tx,character,S(k,0),"stored");if(previous.Result.Hero!=p.Hero || previous.Result.HeroRevision!=p.Revision)throw new InvalidDataException("Normal history predecessor differs");
                var input=Complete(Rows(db,tx,"SELECT input_hero::text,input_hero_sha256,expected_hero_revision FROM native_hero_talent_allocations WHERE character_id=$1 AND operation_key=$2",character,S(k,0)));var doc=_heroes.Validate(S(input,0),p.Hero.RealmSchema);
                if(doc.Sha256!=S(input,1) || L(input,2)!=p.Revision-1)throw new InvalidDataException("Normal input ancestry differs");pending.Enqueue((doc,null,L(input,2)));
            }
            else if(p.Hero is not null)
            {
                var previous=HeroEvent(db,tx,character,S(k,0));if(previous.Document!=p.Hero || previous.Revision!=p.Revision)throw new InvalidDataException("Original hero history endpoint differs");
            }
            else if(ItemEvent(db,tx,character,S(k,0)).Items.SingleOrDefault(i=>i.Id==p.Item!.Id)!=p.Item)throw new InvalidDataException("Original item history endpoint differs");
        }
        return row;
        void Enqueue(PageWitness x){pending.Enqueue((x.Before,null,x.ExpectedHeroRevision));if(x.Result.Payment.ItemBefore is { } item)pending.Enqueue((null,item,x.InputItemRevision));}
    }
    private PageWitness PageRow(NpgsqlConnection db,NpgsqlTransaction tx,long character,string key,string status)
    {
        var r=Complete(Rows(db,tx,"""
            SELECT p.id,p.fingerprint,p.api,p.request::text,p.request_sha256,p.rule_revision,p.rule_checksum,s.snapshot::text,s.checksum,
                   p.input_hero::text,p.input_hero_sha256,p.expected_hero_revision,p.expected_item_revision,p.input_item_revision,p.expected_gems,p.payment::text,p.payment_sha256,p.committed_ms,
                   o.fingerprint,o.hero_id,o.revision,o.realm_schema,o.result_message::text,o.result_sha256,o.source,o.committed_ms,
                   e.id,e.hero_id,e.revision,e.message::text,e.message_sha256,e.created_ms
            FROM native_talent_page_transactions p LEFT JOIN native_hero_xp_rule_snapshots s ON s.revision=p.rule_revision
            LEFT JOIN native_hero_operations o USING(character_id,operation_key) LEFT JOIN native_hero_outbox e USING(character_id,operation_key)
            WHERE p.character_id=$1 AND p.operation_key=$2
            """,character,key));
        var evidence=_pageEvidence??throw new InvalidOperationException("Pinned page action witnesses required");
        var rules=NativeTalentPageRules.Restore(S(r,7),evidence[0],evidence[1],evidence[2],evidence[3],evidence[4],evidence[5]);var request=NativeTalentPageCommand.Restore(I(r,2),S(r,3));var before=_heroes.Validate(S(r,9),L(r,21));
        using var payment=JsonDocument.Parse(S(r,15));var items=_items.ValidateList(payment.RootElement.GetProperty("ItemBefore").GetRawText());if(items.Count>1)throw new InvalidDataException("One original reset item expected");var item=items.SingleOrDefault();
        if(item is null?L(r,13)!=0:L(r,13)<1 || L(r,13)>L(r,12))throw new InvalidDataException("Input reset item revision differs");
        var projected=rules.Plan(before,request,item,L(r,14),_heroes,_items);var after=_heroes.Validate(S(r,22),L(r,21));var fingerprint=PageFingerprint(request,rules.Sha256,L(r,11),L(r,12),L(r,14));var pay=projected.Payment.Json;
        if(L(r,0)<1 || NativeHeroXpRules.Canonical(S(r,3))!=request.Json || request.Sha256!=S(r,4) || rules.Revision!=S(r,5) || rules.Sha256!=S(r,6) || rules.Sha256!=S(r,8) || before.Sha256!=S(r,10) ||
            fingerprint!=S(r,1) || fingerprint!=S(r,18) || request.HeroId!=I(r,19) || request.HeroId!=I(r,27) || L(r,20)!=checked(L(r,11)+1) || L(r,28)!=L(r,20) ||
            after!=projected.Hero || after.Sha256!=S(r,23) || after.Sha256!=S(r,30) || _heroes.Validate(S(r,29),L(r,21))!=after || S(r,24)!=NativeTalentPageRules.Source ||
            NativeHeroXpRules.Canonical(S(r,15))!=pay || NativeItemDocumentCodec.Hash(pay)!=S(r,16) || L(r,17)!=L(r,25) || L(r,17)!=L(r,31))throw new InvalidDataException("Page rule/input/payment/operation/notification differs");
        long itemEvent=0;var itemRevision=L(r,12);
        if(projected.Payment.ItemAfter is { } changed)
        {
            var i=Complete(Rows(db,tx,"SELECT o.fingerprint,o.revision,o.result_items::text,o.result_sha256,o.source,o.committed_ms,e.id,e.revision,e.items::text,e.message_sha256,e.created_ms FROM native_item_operations o LEFT JOIN native_item_outbox e USING(character_id,operation_key) WHERE o.character_id=$1 AND o.operation_key=$2",character,key));
            var json=_items.CanonicalList(new[]{changed});var hash=NativeItemDocumentCodec.Hash(json);itemRevision=checked(itemRevision+1);
            if(S(i,0)!=fingerprint || L(i,1)!=itemRevision || _items.CanonicalList(_items.ValidateList(S(i,2)))!=json || S(i,3)!=hash || S(i,4)!=NativeTalentPageRules.Source || L(i,5)!=L(r,17) || L(i,7)!=itemRevision || _items.CanonicalList(_items.ValidateList(S(i,8)))!=json || S(i,9)!=hash || L(i,10)!=L(r,17))throw new InvalidDataException("Coupled reset-item operation/notification differs");itemEvent=L(i,6);
        }
        else if(Scalar(db,tx,"SELECT EXISTS(SELECT 1 FROM native_item_operations WHERE character_id=$1 AND operation_key=$2) OR EXISTS(SELECT 1 FROM native_item_outbox WHERE character_id=$1 AND operation_key=$2)",character,key) is true)throw new InvalidDataException("No-cost/gems booking has unexpected item operation");
        if((long)Scalar(db,tx,"SELECT count(*) FROM actions WHERE character_id=$1 AND kind='native_talent_page_action' AND detail=$2",character,key+":"+L(r,0).ToString(CultureInfo.InvariantCulture))! !=1)throw new InvalidDataException("Exactly one page audit required");
        return new(fingerprint,before,L(r,11),L(r,13),new(status,L(r,0),character,key,request.Api,after,L(r,20),projected.Payment,itemRevision,itemEvent,L(r,26),rules.Revision,rules.Sha256,L(r,17)));
    }
    private void PageActionsInstalled(NpgsqlConnection db,NpgsqlTransaction tx)
    {if(Scalar(db,tx,"SELECT checksum FROM schema_revisions WHERE revision=13") as string!=_pageActionMigrationHash)throw new InvalidDataException("Verified page schema13 required");}
    private static string PageFingerprint(NativeTalentPageCommand request,string rules,long hero,long inventory,long gems)=>NativeItemDocumentCodec.Hash(string.Join(':',NativeTalentPageRules.Source,request.Api.ToString(CultureInfo.InvariantCulture),request.Sha256,rules,hero.ToString(CultureInfo.InvariantCulture),inventory.ToString(CultureInfo.InvariantCulture),gems.ToString(CultureInfo.InvariantCulture)));
    private sealed record PageWitness(string Fingerprint,NativeHeroDocument Before,long ExpectedHeroRevision,long InputItemRevision,NativeTalentPageTransactionResult Result);
}
public sealed record NativeTalentPageTransactionResult(string Status,long Id,long CharacterId,string OperationKey,int Api,NativeHeroDocument Hero,long HeroRevision,NativeTalentPagePayment Payment,long ItemRevision,long ItemEventId,long HeroEventId,string RuleRevision,string RuleSha256,long CommittedMs);
