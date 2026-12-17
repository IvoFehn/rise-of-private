using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Npgsql;
using Rok.Inventory;
using Rok.Persistence;

namespace Rok.Progression;

public sealed partial class NativeHeroXpTransactionStore
{
    private readonly string _normalTalentMigrationHash=ResourceHash(typeof(NativeHeroXpTransactionStore),"Rok.Progression.Migrations.012_native_normal_talent.sql");

    public void InitializeNormalTalent()
    {
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();Installed(db,tx);PageCompletionInstalled(db,tx);TalentInstalled(db,tx);
        Scalar(db,tx,"SELECT pg_advisory_xact_lock(726510012)");
        var prior=Scalar(db,tx,"SELECT checksum FROM schema_revisions WHERE revision=12") as string;
        if(prior is null)
        {
            using var stream=typeof(NativeHeroXpTransactionStore).Assembly.GetManifestResourceStream("Rok.Progression.Migrations.012_native_normal_talent.sql")!;
            using var reader=new StreamReader(stream);Execute(db,tx,reader.ReadToEnd());
            Execute(db,tx,"INSERT INTO schema_revisions(revision,checksum) VALUES(12,$1)",_normalTalentMigrationHash);
        }
        else if(prior!=_normalTalentMigrationHash)throw new InvalidDataException("Normal talent schema12 checksum differs");
        tx.Commit();
    }
    public NativeTalentAllocationResult UpgradeNormalTalent(long account,long character,string operationKey,NativeNormalTalentRequest request,long expectedRevision,NativeNormalTalentRules rules,Action<string>? checkpoint=null)
    {
        RequireWritableProgression();
        if(expectedRevision<1 || !Regex.IsMatch(operationKey,"^[A-Za-z0-9_.:-]{1,128}$",RegexOptions.CultureInvariant))
            throw new ArgumentException("Explicit owned talent command/revision required");
        EnsureNormalPins();
        var requestHash=request.Sha256;
        var fingerprint=NormalTalentFingerprint(requestHash,rules.Sha256,expectedRevision);
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();Installed(db,tx);PageCompletionInstalled(db,tx);NormalTalentInstalled(db,tx);Own(db,tx,account,character,true);
        if(Scalar(db,tx,"SELECT id FROM native_hero_talent_allocations WHERE character_id=$1 AND operation_key=$2",character,operationKey) is long)
        {
            if(Scalar(db,tx,"SELECT source FROM native_hero_operations WHERE character_id=$1 AND operation_key=$2",character,operationKey) as string!=NativeNormalTalentRules.Source)
                throw new NativeTalentOperationConflictException();
            var replay=NormalTalentEvent(db,tx,character,operationKey,"replayed");
            if(replay.Fingerprint!=fingerprint)throw new NativeTalentOperationConflictException();
            tx.Commit();return replay.Result;
        }
        if(Scalar(db,tx,"SELECT EXISTS(SELECT 1 FROM native_item_operations WHERE character_id=$1 AND operation_key=$2) OR EXISTS(SELECT 1 FROM native_hero_operations WHERE character_id=$1 AND operation_key=$2)",character,operationKey) is true)
            throw new NativeTalentOperationConflictException();
        var owned=Rows(db,tx,"SELECT revision,realm_schema,message::text,message_sha256,schema_sha256,catalog_sha256,source,updated_ms FROM native_hero_state WHERE character_id=$1 AND hero_id=$2",character,request.HeroId);
        if(owned.Count==0)throw new NativeTalentUnavailableException("Owned hero is absent");
        var current=Complete(owned);
        var revision=L(current,0);var before=_heroes.Validate(S(current,2),L(current,1));
        if(before.HeroId!=request.HeroId || before.Sha256!=S(current,3) || before.SchemaSha256!=S(current,4) || before.CatalogSha256!=S(current,5))
            throw new InvalidDataException("Owned talent hero metadata differs");
        if(revision!=expectedRevision)throw new NativeTalentRevisionConflictException();
        var keys=Rows(db,tx,"SELECT operation_key FROM native_hero_operations WHERE character_id=$1 AND hero_id=$2 AND revision=$3",character,request.HeroId,revision);
        var witness=HeroEvent(db,tx,character,S(Complete(keys),0));
        if(witness.Document!=before || witness.Revision!=revision || witness.Source!=S(current,6) || witness.CreatedMs!=L(current,7))throw new InvalidDataException("Owned talent input has no matching immutable event");
        var after=rules.Upgrade(before,request,_heroes);var now=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();var next=checked(revision+1);
        Execute(db,tx,"INSERT INTO native_hero_xp_rule_snapshots VALUES($1,$2::jsonb,$3) ON CONFLICT(revision) DO NOTHING",rules.Revision,rules.Json,rules.Sha256);
        var snapshot=Complete(Rows(db,tx,"SELECT snapshot::text,checksum FROM native_hero_xp_rule_snapshots WHERE revision=$1",rules.Revision));
        if(NativeHeroXpRules.Canonical(S(snapshot,0))!=rules.Json || S(snapshot,1)!=rules.Sha256)
            throw new InvalidDataException("Immutable global talent configuration was redefined");
        checkpoint?.Invoke("after-rules");
        Execute(db,tx,"UPDATE native_hero_state SET revision=$3,message=$4::jsonb,message_sha256=$5,source=$6,updated_ms=$7 WHERE character_id=$1 AND hero_id=$2",character,request.HeroId,next,after.Json,after.Sha256,NativeNormalTalentRules.Source,now);
        checkpoint?.Invoke("after-state");
        Execute(db,tx,"INSERT INTO native_hero_operations VALUES($1,$2,$3,$4,$5,$6,$7::jsonb,$8,$9,$10)",character,operationKey,fingerprint,request.HeroId,next,before.RealmSchema,after.Json,after.Sha256,NativeNormalTalentRules.Source,now);
        checkpoint?.Invoke("after-operation");
        var eventId=(long)Scalar(db,tx,"INSERT INTO native_hero_outbox(character_id,operation_key,hero_id,revision,message,message_sha256,created_ms) VALUES($1,$2,$3,$4,$5::jsonb,$6,$7) RETURNING id",character,operationKey,request.HeroId,next,after.Json,after.Sha256,now)!;
        var id=(long)Scalar(db,tx,"""
            INSERT INTO native_hero_talent_allocations(character_id,operation_key,fingerprint,request,request_sha256,rule_revision,rule_checksum,input_hero,input_hero_sha256,expected_hero_revision,committed_ms)
            VALUES($1,$2,$3,$4::jsonb,$5,$6,$7,$8::jsonb,$9,$10,$11) RETURNING id
            """,character,operationKey,fingerprint,request.Json,requestHash,rules.Revision,rules.Sha256,before.Json,before.Sha256,revision,now)!;
        Execute(db,tx,"INSERT INTO actions(character_id,kind,detail) VALUES($1,'native_hero_normal_talent_upgrade',$2)",character,operationKey+":"+id.ToString(CultureInfo.InvariantCulture));
        checkpoint?.Invoke("before-commit");
        var committed=NormalTalentEvent(db,tx,character,operationKey,"applied");
        if(committed.Result.Id!=id || committed.Result.HeroEventId!=eventId)throw new InvalidDataException("Talent allocation witness differs");
        _talentPowerObserver?.Invoke(db,tx,account,character,operationKey,NativeNormalTalentRules.Source,rules.Revision,rules.Sha256);
        tx.Commit();return committed.Result;
    }
    public NativeTalentAllocationResult ReadNormalTalent(long account,long character,string operationKey)
    {
        using var db=_data.OpenConnection();using var tx=ReadTransaction(db,account,character);NormalTalentInstalled(db,tx);
        var result=NormalTalentEvent(db,tx,character,operationKey,"stored").Result;
        tx.Commit();return result;
    }
    // Iterative validation avoids recursive stack growth. Each normal booking
    // must be derived from the immediately preceding immutable hero event.
    private (string Fingerprint,NativeTalentAllocationResult Result) NormalTalentEvent(NpgsqlConnection db,NpgsqlTransaction tx,long character,string key,string status)
    {
        EnsureNormalPins();var result=NormalTalentRow(db,tx,character,key,status);
        var current=result;var currentKey=key;
        while(true)
        {
            var prior=Complete(Rows(db,tx,"""
                SELECT a.input_hero::text,a.input_hero_sha256,a.expected_hero_revision,
                       o.operation_key,o.realm_schema,o.result_message::text,o.result_sha256,o.source,
                       e.hero_id,e.revision,e.message::text,e.message_sha256,e.created_ms,o.committed_ms
                FROM native_hero_talent_allocations a
                LEFT JOIN native_hero_operations o ON o.character_id=a.character_id
                    AND o.hero_id=$3 AND o.revision=a.expected_hero_revision
                LEFT JOIN native_hero_outbox e ON e.character_id=o.character_id AND e.operation_key=o.operation_key
                WHERE a.character_id=$1 AND a.operation_key=$2
                """,character,currentKey,current.Result.Hero.HeroId));
            var input=_heroes.Validate(S(prior,0),L(prior,4));var previous=_heroes.Validate(S(prior,5),L(prior,4));
            if(input!=previous || input.Sha256!=S(prior,1) || input.Sha256!=S(prior,6) || input.HeroId!=I(prior,8) ||
                L(prior,2)!=L(prior,9) || _heroes.Validate(S(prior,10),L(prior,4))!=input || input.Sha256!=S(prior,11) || L(prior,12)!=L(prior,13))
                throw new InvalidDataException("Talent input and immediately preceding operation/outbox differ");
            var previousKey=S(prior,3);
            if(S(prior,7)!=NativeNormalTalentRules.Source)
            {
                var endpoint=HeroEvent(db,tx,character,previousKey);
                if(endpoint.Document!=input || endpoint.Revision!=L(prior,2))throw new InvalidDataException("Talent chain endpoint differs");
                break;
            }
            current=NormalTalentRow(db,tx,character,previousKey,"stored");
            if(current.Result.Hero!=input || current.Result.HeroRevision!=L(prior,2))throw new InvalidDataException("Previous normal booking differs");
            currentKey=previousKey;
        }
        return result;
    }
    private (string Fingerprint,NativeTalentAllocationResult Result) NormalTalentRow(NpgsqlConnection db,NpgsqlTransaction tx,long character,string key,string status)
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
        var rules=NativeNormalTalentRules.Restore(S(r,6),_normalTalentDataPath!,_normalTalentReadPath!);
        var request=NativeNormalTalentRequest.Restore(S(r,2));
        var before=_heroes.Validate(S(r,8),L(r,15));var after=_heroes.Validate(S(r,16),L(r,15));
        var projected=rules.Upgrade(before,request,_heroes);
        var expectedHash=request.Sha256;
        var fingerprint=NormalTalentFingerprint(expectedHash,rules.Sha256,L(r,10));
        if(L(r,0)<1 || NativeHeroXpRules.Canonical(S(r,2))!=request.Json || S(r,3)!=expectedHash ||
            S(r,4)!=rules.Revision || S(r,5)!=rules.Sha256 || S(r,7)!=rules.Sha256 || before.Sha256!=S(r,9) ||
            fingerprint!=S(r,1) || fingerprint!=S(r,12) || I(r,13)!=request.HeroId || I(r,21)!=request.HeroId || L(r,14)!=checked(L(r,10)+1) ||
            after!=projected || after.Sha256!=S(r,17) || after.Sha256!=S(r,24) || S(r,18)!=NativeNormalTalentRules.Source ||
            L(r,11)!=L(r,19) || L(r,11)!=L(r,25) || L(r,22)!=L(r,14) ||
            _heroes.Validate(S(r,23),L(r,15))!=after)
            throw new InvalidDataException("Talent transaction, original input, rule, operation or outbox differs");
        if((long)Scalar(db,tx,"SELECT count(*) FROM actions WHERE character_id=$1 AND kind='native_hero_normal_talent_upgrade' AND detail=$2",character,key+":"+L(r,0).ToString(CultureInfo.InvariantCulture))! !=1)
            throw new InvalidDataException("Exactly one talent allocation audit required");
        return(fingerprint,new(status,L(r,0),character,key,after,L(r,14),L(r,20),rules.Revision,rules.Sha256,L(r,11)));
    }
    private string? _normalTalentDataPath,_normalTalentReadPath;
    public void PinNormalTalentEvidence(string originalDataPath,string nativeReadPath)
    {
        if(NativeItemDocumentCodec.Hash(File.ReadAllBytes(originalDataPath))!=NativeNormalTalentRules.OriginalDataSha ||
            NativeItemDocumentCodec.Hash(File.ReadAllBytes(nativeReadPath))!=NativeNormalTalentRules.NativeReadSha)
            throw new InvalidDataException("Original normal talent witness changed");
        _normalTalentDataPath=Path.GetFullPath(originalDataPath);_normalTalentReadPath=Path.GetFullPath(nativeReadPath);
    }
    private void EnsureNormalPins()
    {if(_normalTalentDataPath is null || _normalTalentReadPath is null)throw new InvalidOperationException("Pinned normal talent witnesses required");}
    private void NormalTalentInstalled(NpgsqlConnection db,NpgsqlTransaction tx)
    {if(Scalar(db,tx,"SELECT checksum FROM schema_revisions WHERE revision=12") as string!=_normalTalentMigrationHash)throw new InvalidDataException("Verified talent schema12 required");}
    private static string NormalTalentFingerprint(string requestHash,string ruleHash,long heroRevision)=>NativeItemDocumentCodec.Hash(string.Join(':',NativeNormalTalentRules.Source,requestHash,ruleHash,heroRevision.ToString(CultureInfo.InvariantCulture)));
    private void VerifyNormalTalentEvent(NpgsqlConnection db,NpgsqlTransaction tx,long character,string key,long revision,NativeHeroDocument after,string fingerprint)
    {
        NormalTalentInstalled(db,tx);
        var loaded=NormalTalentEvent(db,tx,character,key,"stored");
        if(loaded.Result.Hero!=after || loaded.Result.HeroRevision!=revision || loaded.Fingerprint!=fingerprint)
            throw new InvalidDataException("Normal talent outbox provenance differs");
    }
}
