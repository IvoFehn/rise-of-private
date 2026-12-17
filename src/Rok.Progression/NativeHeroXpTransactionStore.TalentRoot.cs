using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Npgsql;
using Rok.Inventory;
using Rok.Persistence;

namespace Rok.Progression;

public sealed partial class NativeHeroXpTransactionStore
{
    private const string TalentRequestJson="{\"Id\":14,\"PageIdx\":1,\"TalentId\":501}";
    private readonly string _talentMigrationHash=ResourceHash(typeof(NativeHeroXpTransactionStore),"Rok.Progression.Migrations.011_native_hero_talent_root.sql");

    public void InitializeTalentRoot()
    {
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();Installed(db,tx);PageCompletionInstalled(db,tx);
        Scalar(db,tx,"SELECT pg_advisory_xact_lock(726510011)");
        var prior=Scalar(db,tx,"SELECT checksum FROM schema_revisions WHERE revision=11") as string;
        if(prior is null)
        {
            using var stream=typeof(NativeHeroXpTransactionStore).Assembly.GetManifestResourceStream("Rok.Progression.Migrations.011_native_hero_talent_root.sql")!;
            using var reader=new StreamReader(stream);Execute(db,tx,reader.ReadToEnd());
            Execute(db,tx,"INSERT INTO schema_revisions(revision,checksum) VALUES(11,$1)",_talentMigrationHash);
        }
        else if(prior!=_talentMigrationHash)throw new InvalidDataException("Talent root schema11 checksum differs");
        tx.Commit();
    }
    public NativeTalentAllocationResult AllocateRoot(long account,long character,string operationKey,long expectedRevision,NativeTalentRootRules rules,Action<string>? checkpoint=null)
    {
        RequireWritableProgression();
        if(expectedRevision<1 || !Regex.IsMatch(operationKey,"^[A-Za-z0-9_.:-]{1,128}$",RegexOptions.CultureInvariant))
            throw new ArgumentException("Explicit owned talent command/revision required");
        var requestHash=NativeItemDocumentCodec.Hash(TalentRequestJson);
        var fingerprint=TalentFingerprint(requestHash,rules.Sha256,expectedRevision);
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();Installed(db,tx);PageCompletionInstalled(db,tx);TalentInstalled(db,tx);Own(db,tx,account,character,true);
        if(Scalar(db,tx,"SELECT id FROM native_hero_talent_allocations WHERE character_id=$1 AND operation_key=$2",character,operationKey) is long)
        {
            var replay=TalentEvent(db,tx,character,operationKey,"replayed",rules.RootEvidenceSha256);
            if(replay.Fingerprint!=fingerprint)throw new NativeTalentOperationConflictException();
            tx.Commit();return replay.Result;
        }
        if(Scalar(db,tx,"SELECT EXISTS(SELECT 1 FROM native_item_operations WHERE character_id=$1 AND operation_key=$2) OR EXISTS(SELECT 1 FROM native_hero_operations WHERE character_id=$1 AND operation_key=$2)",character,operationKey) is true)
            throw new NativeTalentOperationConflictException();
        var current=Complete(Rows(db,tx,"SELECT revision,realm_schema,message::text,message_sha256,schema_sha256,catalog_sha256 FROM native_hero_state WHERE character_id=$1 AND hero_id=14",character));
        var revision=L(current,0);var before=_heroes.Validate(S(current,2),L(current,1));
        if(before.HeroId!=14 || before.Sha256!=S(current,3) || before.SchemaSha256!=S(current,4) || before.CatalogSha256!=S(current,5))
            throw new InvalidDataException("Owned talent hero metadata differs");
        if(revision!=expectedRevision)throw new NativeTalentRevisionConflictException();
        var after=rules.Allocate(before,_heroes);var now=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();var next=checked(revision+1);
        Execute(db,tx,"INSERT INTO native_hero_xp_rule_snapshots VALUES($1,$2::jsonb,$3) ON CONFLICT(revision) DO NOTHING",rules.Revision,rules.Json,rules.Sha256);
        var snapshot=Complete(Rows(db,tx,"SELECT snapshot::text,checksum FROM native_hero_xp_rule_snapshots WHERE revision=$1",rules.Revision));
        if(NativeHeroXpRules.Canonical(S(snapshot,0))!=rules.Json || S(snapshot,1)!=rules.Sha256)
            throw new InvalidDataException("Immutable global talent configuration was redefined");
        checkpoint?.Invoke("after-rules");
        Execute(db,tx,"UPDATE native_hero_state SET revision=$3,message=$4::jsonb,message_sha256=$5,source=$6,updated_ms=$7 WHERE character_id=$1 AND hero_id=$2",character,14,next,after.Json,after.Sha256,NativeTalentRootRules.Source,now);
        checkpoint?.Invoke("after-state");
        Execute(db,tx,"INSERT INTO native_hero_operations VALUES($1,$2,$3,$4,$5,$6,$7::jsonb,$8,$9,$10)",character,operationKey,fingerprint,14,next,before.RealmSchema,after.Json,after.Sha256,NativeTalentRootRules.Source,now);
        checkpoint?.Invoke("after-operation");
        var eventId=(long)Scalar(db,tx,"INSERT INTO native_hero_outbox(character_id,operation_key,hero_id,revision,message,message_sha256,created_ms) VALUES($1,$2,14,$3,$4::jsonb,$5,$6) RETURNING id",character,operationKey,next,after.Json,after.Sha256,now)!;
        var id=(long)Scalar(db,tx,"""
            INSERT INTO native_hero_talent_allocations(character_id,operation_key,fingerprint,request,request_sha256,rule_revision,rule_checksum,input_hero,input_hero_sha256,expected_hero_revision,committed_ms)
            VALUES($1,$2,$3,$4::jsonb,$5,$6,$7,$8::jsonb,$9,$10,$11) RETURNING id
            """,character,operationKey,fingerprint,TalentRequestJson,requestHash,rules.Revision,rules.Sha256,before.Json,before.Sha256,revision,now)!;
        Execute(db,tx,"INSERT INTO actions(character_id,kind,detail) VALUES($1,'native_hero_talent_root_allocation',$2)",character,operationKey+":"+id.ToString(CultureInfo.InvariantCulture));
        checkpoint?.Invoke("before-commit");
        var committed=TalentEvent(db,tx,character,operationKey,"applied",rules.RootEvidenceSha256);
        if(committed.Result.Id!=id || committed.Result.HeroEventId!=eventId)throw new InvalidDataException("Talent allocation witness differs");
        tx.Commit();return committed.Result;
    }
    public NativeTalentAllocationResult ReadTalentRoot(long account,long character,string operationKey,string rootEvidencePath)
    {
        using var db=_data.OpenConnection();using var tx=ReadTransaction(db,account,character);TalentInstalled(db,tx);
        var result=TalentEvent(db,tx,character,operationKey,"stored",NativeItemDocumentCodec.Hash(File.ReadAllBytes(rootEvidencePath))).Result;
        tx.Commit();return result;
    }
    private (string Fingerprint,NativeTalentAllocationResult Result) TalentEvent(NpgsqlConnection db,NpgsqlTransaction tx,long character,string key,string status,string rootEvidenceSha)
    {
        var r=Complete(Rows(db,tx,"""
            SELECT a.id,a.fingerprint,a.request::text,a.request_sha256,a.rule_revision,a.rule_checksum,s.snapshot::text,s.checksum,
                   a.input_hero::text,a.input_hero_sha256,a.expected_hero_revision,a.committed_ms,
                   o.fingerprint,o.hero_id,o.revision,o.realm_schema,o.result_message::text,o.result_sha256,o.source,o.committed_ms,
                   e.id,e.hero_id,e.revision,e.message::text,e.message_sha256,e.created_ms
            FROM native_hero_talent_allocations a
            LEFT JOIN native_hero_xp_rule_snapshots s ON s.revision=a.rule_revision
            LEFT JOIN native_hero_operations o USING(character_id,operation_key)
            LEFT JOIN native_hero_outbox e USING(character_id,operation_key)
            WHERE a.character_id=$1 AND a.operation_key=$2
            """,character,key));
        var rules=NativeTalentRootRules.Restore(S(r,6),_talentRootEvidencePath ?? throw new InvalidOperationException("Pinned original root witness unavailable"));
        if(rules.RootEvidenceSha256!=rootEvidenceSha)throw new InvalidDataException("Original root witness changed");
        var before=_heroes.Validate(S(r,8),L(r,15));var after=_heroes.Validate(S(r,16),L(r,15));
        var projected=rules.Allocate(before,_heroes);
        var expectedHash=NativeItemDocumentCodec.Hash(TalentRequestJson);
        var fingerprint=TalentFingerprint(expectedHash,rules.Sha256,L(r,10));
        if(L(r,0)<1 || NativeHeroXpRules.Canonical(S(r,2))!=TalentRequestJson || S(r,3)!=expectedHash ||
            S(r,4)!=rules.Revision || S(r,5)!=rules.Sha256 || S(r,7)!=rules.Sha256 || before.Sha256!=S(r,9) ||
            fingerprint!=S(r,1) || fingerprint!=S(r,12) || I(r,13)!=14 || I(r,21)!=14 || L(r,14)!=checked(L(r,10)+1) ||
            after!=projected || after.Sha256!=S(r,17) || after.Sha256!=S(r,24) || S(r,18)!=NativeTalentRootRules.Source ||
            L(r,11)!=L(r,19) || L(r,11)!=L(r,25) || L(r,22)!=L(r,14) ||
            _heroes.Validate(S(r,23),L(r,15))!=after)
            throw new InvalidDataException("Talent transaction, original input, rule, operation or outbox differs");
        if((long)Scalar(db,tx,"SELECT count(*) FROM actions WHERE character_id=$1 AND kind='native_hero_talent_root_allocation' AND detail=$2",character,key+":"+L(r,0).ToString(CultureInfo.InvariantCulture))! !=1)
            throw new InvalidDataException("Exactly one talent allocation audit required");
        return(fingerprint,new(status,L(r,0),character,key,after,L(r,14),L(r,20),rules.Revision,rules.Sha256,L(r,11)));
    }
    private string? _talentRootEvidencePath;
    public void PinTalentRootEvidence(string path)
    {
        var full=Path.GetFullPath(path);
        _=File.ReadAllBytes(full);
        _talentRootEvidencePath=full;
    }
    private void TalentInstalled(NpgsqlConnection db,NpgsqlTransaction tx)
    {if(Scalar(db,tx,"SELECT checksum FROM schema_revisions WHERE revision=11") as string!=_talentMigrationHash)throw new InvalidDataException("Verified talent schema11 required");}
    private static string TalentFingerprint(string requestHash,string ruleHash,long heroRevision)=>NativeItemDocumentCodec.Hash(string.Join(':',NativeTalentRootRules.Source,requestHash,ruleHash,heroRevision.ToString(CultureInfo.InvariantCulture)));
    private void VerifyTalentRootEvent(NpgsqlConnection db,NpgsqlTransaction tx,long character,string key,long revision,NativeHeroDocument after,string fingerprint)
    {
        TalentInstalled(db,tx);
        var loaded=TalentEvent(db,tx,character,key,"stored",NativeItemDocumentCodec.Hash(File.ReadAllBytes(_talentRootEvidencePath ?? throw new InvalidOperationException("Original root witness unavailable"))));
        if(loaded.Result.Hero!=after || loaded.Result.HeroRevision!=revision || loaded.Fingerprint!=fingerprint)
            throw new InvalidDataException("Talent outbox provenance differs");
    }
}
public sealed record NativeTalentAllocationResult(string Status,long Id,long CharacterId,string OperationKey,NativeHeroDocument Hero,long HeroRevision,long HeroEventId,string RuleRevision,string RuleSha256,long CommittedMs);
