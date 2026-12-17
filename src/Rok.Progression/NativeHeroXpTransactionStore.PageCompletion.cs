using System.Globalization;
using System.Text.RegularExpressions;
using Npgsql;
using Rok.Persistence;

namespace Rok.Progression;

public sealed partial class NativeHeroXpTransactionStore
{
    private const string PageAudit="native_hero_talent_pages_completion";
    private readonly string _pageMigrationHash=ResourceHash(typeof(NativeHeroXpTransactionStore),"Rok.Progression.Migrations.010_native_hero_talent_pages.sql");
    public void InitializeTalentPageCompletion()
    {
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();Installed(db,tx);
        if(Scalar(db,tx,"SELECT checksum FROM schema_revisions WHERE revision=7") as string!=_heroMigrationHash)throw new InvalidDataException("Exact hero schema7 prerequisite");
        Scalar(db,tx,"SELECT pg_advisory_xact_lock(726510010)");
        var installed=Scalar(db,tx,"SELECT checksum FROM schema_revisions WHERE revision=10") as string;
        if(installed is null)
        {
            using var stream=typeof(NativeHeroXpTransactionStore).Assembly.GetManifestResourceStream("Rok.Progression.Migrations.010_native_hero_talent_pages.sql")!;
            using var reader=new StreamReader(stream);Execute(db,tx,reader.ReadToEnd());
            Execute(db,tx,"INSERT INTO schema_revisions(revision,checksum) VALUES(10,$1)",_pageMigrationHash);
        }
        else if(installed!=_pageMigrationHash)throw new InvalidDataException("Talent-page schema10 checksum differs");
        tx.Commit();
    }
    public NativeHeroSnapshotWrite CompleteTalentPages(long account,long character,int heroId,string operationKey,long expectedRevision,Action<string>? checkpoint=null)
    {
        if(heroId<1 || expectedRevision<1 || !Regex.IsMatch(operationKey,"^[A-Za-z0-9_.:-]{1,128}$",RegexOptions.CultureInvariant))throw new ArgumentException("Explicit owned page completion command/revision required");
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();Installed(db,tx);PageCompletionInstalled(db,tx);Own(db,tx,account,character,true);
        var prior=Rows(db,tx,"SELECT hero_id,revision,source FROM native_hero_operations WHERE character_id=$1 AND operation_key=$2",character,operationKey);
        if(prior.Count!=0)
        {
            var r=Complete(prior);
            if(I(r,0)!=heroId || L(r,1)!=checked(expectedRevision+1) || S(r,2)!=NativeHeroTalentPageCompletion.Policy)throw new NativeHeroOperationConflictException();
            var replay=HeroEvent(db,tx,character,operationKey);tx.Commit();
            return new("replayed",new(character,replay.Document,replay.Revision,replay.Source,replay.CreatedMs));
        }
        if(Scalar(db,tx,"SELECT EXISTS(SELECT 1 FROM native_item_operations WHERE character_id=$1 AND operation_key=$2) OR EXISTS(SELECT 1 FROM native_hero_xp_transactions WHERE character_id=$1 AND operation_key=$2)",character,operationKey) is true)throw new NativeHeroOperationConflictException();
        var current=Rows(db,tx,"SELECT revision,realm_schema,message::text,message_sha256,schema_sha256,catalog_sha256,source,updated_ms FROM native_hero_state WHERE character_id=$1 AND hero_id=$2",character,heroId);
        if(current.Count==0)throw new UnauthorizedAccessException("Requested migration hero is not owned");
        var c=Complete(current);var stored=_heroes.ValidatePersisted(S(c,2),L(c,1),character,L(c,0),S(c,3),S(c,4),S(c,5),S(c,6),L(c,7));var before=_heroes.Validate(stored.Json,stored.RealmSchema);
        if(before.HeroId!=heroId || before.Sha256!=S(c,3) || stored.SchemaSha256!=S(c,4) || before.CatalogSha256!=S(c,5))throw new InvalidDataException("Migration input metadata differs");
        if(L(c,0)!=expectedRevision)throw new NativeHeroRevisionConflictException();
        var previous=Rows(db,tx,"SELECT operation_key FROM native_hero_operations WHERE character_id=$1 AND hero_id=$2 AND revision=$3",character,heroId,expectedRevision);
        if(previous.Count!=1)throw new InvalidDataException("Exactly one existing hero operation required");
        if(Retained(character))
        {
            RequireRetainedHistory(db,tx,account,character);
            if(NativeHeroTalentPageCompletion.Plan(_heroes,before).Changed)throw new NativeRetainedHistoryUnavailableException("Retained page completion cannot authorize a new migration");
            tx.Commit();return new("unchanged",new(character,stored,expectedRevision,S(c,6),L(c,7)));
        }
        var witness=HeroEvent(db,tx,character,S(previous[0],0));
        if(witness.Document!=before || witness.Revision!=expectedRevision || witness.Source!=S(c,6) || witness.CreatedMs!=L(c,7))throw new InvalidDataException("Migration input and its validated event differ");
        var plan=NativeHeroTalentPageCompletion.Plan(_heroes,before);
        if(!plan.Changed){tx.Commit();return new("unchanged",new(character,stored,expectedRevision,S(c,6),L(c,7)));}
        var revision=checked(expectedRevision+1);var now=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();var after=plan.After;
        Execute(db,tx,"UPDATE native_hero_state SET revision=$3,message=$4::jsonb,message_sha256=$5,source=$6,updated_ms=$7,schema_sha256=$8 WHERE character_id=$1 AND hero_id=$2",character,heroId,revision,after.Json,after.Sha256,NativeHeroTalentPageCompletion.Policy,now,_heroes.SchemaSha256);
        checkpoint?.Invoke("after-state");
        Execute(db,tx,"INSERT INTO native_hero_operations VALUES($1,$2,$3,$4,$5,$6,$7::jsonb,$8,$9,$10)",character,operationKey,NativeHeroTalentPageCompletion.Fingerprint(before,expectedRevision),heroId,revision,before.RealmSchema,after.Json,after.Sha256,NativeHeroTalentPageCompletion.Policy,now);
        checkpoint?.Invoke("after-operation");
        Execute(db,tx,"INSERT INTO native_hero_outbox(character_id,operation_key,hero_id,revision,message,message_sha256,created_ms) VALUES($1,$2,$3,$4,$5::jsonb,$6,$7)",character,operationKey,heroId,revision,after.Json,after.Sha256,now);
        checkpoint?.Invoke("after-outbox");
        Execute(db,tx,"INSERT INTO actions(character_id,kind,detail) VALUES($1,$2,$3)",character,PageAudit,operationKey+":"+revision.ToString(CultureInfo.InvariantCulture));
        checkpoint?.Invoke("before-commit");tx.Commit();return new("applied",new(character,after,revision,NativeHeroTalentPageCompletion.Policy,now));
    }
    private void PageCompletionInstalled(NpgsqlConnection db,NpgsqlTransaction tx)
    {if(Scalar(db,tx,"SELECT checksum FROM schema_revisions WHERE revision=10") as string!=_pageMigrationHash)throw new InvalidDataException("Verified page-completion schema10 required");}
    private void VerifyPageCompletionEvent(NpgsqlConnection db,NpgsqlTransaction tx,long character,string key,long revision,NativeHeroDocument after,string fingerprint)
    {
        PageCompletionInstalled(db,tx);
        var previous=Rows(db,tx,"SELECT operation_key FROM native_hero_operations WHERE character_id=$1 AND hero_id=$2 AND revision=$3",character,after.HeroId,revision-1);
        if(previous.Count!=1 || S(previous[0],0)==key)throw new InvalidDataException("Exactly one prior immutable migration input required");
        var before=HeroEvent(db,tx,character,S(previous[0],0));
        var plan=NativeHeroTalentPageCompletion.Plan(_heroes,before.Document);
        if(before.Revision!=revision-1 || !plan.Changed || plan.After!=after || fingerprint!=NativeHeroTalentPageCompletion.Fingerprint(before.Document,revision-1))throw new InvalidDataException("Only exact missing empty pages may change");
        if(Scalar(db,tx,"SELECT EXISTS(SELECT 1 FROM native_item_operations WHERE character_id=$1 AND operation_key=$2) OR EXISTS(SELECT 1 FROM native_hero_xp_transactions WHERE character_id=$1 AND operation_key=$2)",character,key) is true)throw new InvalidDataException("Page completion cannot contain XP or item costs");
        FixtureAudit(db,tx,character,key,revision,PageAudit);
    }
}
