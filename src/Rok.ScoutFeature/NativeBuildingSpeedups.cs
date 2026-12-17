using System.Text.Json;
using Npgsql;
using Rok.CityUpgradeV286;
using Rok.ConstructionV231;
using Rok.GameRules;
using Rok.Inventory;
using Rok.ProtocolInputs;

// Shared original inventory plus an explicit continuation rule. Unknown expiry,
// excess-time compensation and original denial mappings remain unverified.
public sealed partial class NativeBuildingSpeedups
{
    private readonly NativeBuildingSpeedupRules _effects;
    private readonly CityUpgradeRules _buildings;
    private readonly VerifiedRestoredDocuments _retained;
    public NativeItemContinuationStore Inventory {get;}
    public const string FixtureKind="explicit-speedup-test-allocation";
    public const string UseKind="original-building-speedup";
    // Separate versioned contract preserves old partial-use history verbatim.
    // Old whole-item receipts remain readable. New requests may complete
    // only at exact remaining time; excess compensation is still unknown.
    public const string CompletionKind="client-requested-building-speedup-completion-r1";
    public static bool IsUse(string kind)=>kind is UseKind or CompletionKind;
    public NativeBuildingSpeedups(NativeItemDocumentCodec codec,VerifiedRestoredDocuments baseline,string catalog,CityUpgradeRules buildings,NativeShopPurchaseRules? purchases=null,NativeResourceItemRules? resourceItems=null)
        :this(codec,baseline,catalog,buildings,purchases,resourceItems,null) { }
    public NativeBuildingSpeedups(NativeItemDocumentCodec codec,VerifiedRestoredDocuments baseline,string catalog,CityUpgradeRules buildings,NativeShopPurchaseRules? purchases,NativeResourceItemRules? resourceItems,VerifiedNativeTrainingCountHistoryAdmission? trainingCountHistory)
    {
        _effects=new(catalog);_buildings=buildings;_purchases=purchases;_resourceItems=resourceItems;_retained=baseline;
        Inventory=new(codec,baseline,VerifyCommand,VerifySnapshot,BeginRuleReads,trainingCountHistory);
    }
    public static NativeBuildingSpeedups? FromConfiguration(string? path,NativeItemDocumentCodec codec,VerifiedRestoredDocuments baseline,string catalog,CityUpgradeRules buildings,VerifiedNativeRuleInput? input=null)
        =>FromConfiguration(path,codec,baseline,catalog,buildings,input,null);
    public static NativeBuildingSpeedups? FromConfiguration(string? path,NativeItemDocumentCodec codec,VerifiedRestoredDocuments baseline,string catalog,CityUpgradeRules buildings,VerifiedNativeRuleInput? input,VerifiedNativeTrainingCountHistoryAdmission? trainingCountHistory)
    {
        if(path is null)return null;
        using var doc=JsonDocument.Parse(File.ReadAllBytes(path));
        if(!doc.RootElement.TryGetProperty("nativeBuildingSpeedups",out var p) || !p.GetProperty("enabled").GetBoolean())return null;
        if(p.GetProperty("revision").GetString()!="client-building-speedups-r3" ||
           p.GetProperty("catalogSha256").GetString()!=NativeBuildingSpeedupRules.CatalogSha256 ||
           p.GetProperty("overflowCompletion").GetString()!="deny-unverified-compensation" ||
           p.GetProperty("originalExcessCompensationAccepted").GetBoolean() ||
           p.GetProperty("originalDenialMappingsAccepted").GetBoolean() || p.GetProperty("overrides").GetArrayLength()!=0)
            throw new InvalidDataException("Explicit sourced speedup candidate policy required");
        var purchases=doc.RootElement.TryGetProperty("nativeItemPurchases",out var shop)
            ?new NativeShopPurchaseRules(shop,input??throw new InvalidDataException("Verified original shop input required")):null;
        var resourceItems=doc.RootElement.TryGetProperty("nativeResourceItems",out var resource)
            ?new NativeResourceItemRules(resource,input??throw new InvalidDataException("Verified original resource input required")):null;
        return new(codec,baseline,catalog,buildings,purchases,resourceItems,trainingCountHistory);
    }
    public long Reduction(IEnumerable<(int Id,long Count)> items)=>_effects.ReductionMilliseconds(items);
    // Fixed, plainly labelled test allocation. Not a reward or a gameplay route.
    // No resetting old items: these three rows must be absent in the baseline.
    public NativeItemContinuationResult GrantTestItems(NpgsqlConnection db,NpgsqlTransaction tx,long account,long character,string key,long now)
    {
        Own(db,tx,account,character);
        var before=Inventory.Verify(db,tx,account,character);
        var command=Inventory.Command(account,character,key,before.Revision,now,FixtureKind,
            [new(34,0,2),new(61,0,3),new(62,0,2)],JsonSerializer.SerializeToElement(new{Purpose="explicit-local-native-test",EarnedReward=false}));
        return Inventory.Write(db,tx,command,()=>{});
    }
    public void InitializeCity(NpgsqlConnection db,NpgsqlTransaction tx)
    {
        // Existing begin/complete keys and payloads are untouched. Each new
        // adjustment has its own operation key in the same durable outbox.
        Exec(db,tx,"""
            ALTER TABLE native_city_upgrade_v286_outbox DROP CONSTRAINT native_city_upgrade_v286_outbox_kind_check;
            ALTER TABLE native_city_upgrade_v286_outbox ADD CONSTRAINT native_city_upgrade_v286_outbox_kind_check
            CHECK(kind IN ('begin','complete') OR kind ~ '^speedup:[a-f0-9]{32}$' OR kind ~ '^help:[a-f0-9]{32}$');
            """);
    }
    public long EffectiveDue(NpgsqlConnection db,NpgsqlTransaction tx,CityUpgradeJob job)
    {
        var reduction=(long)Scalar(db,tx,"""
            SELECT coalesce(sum((command->'Terms'->>'ReductionMs')::bigint),0)::bigint
            FROM native_item_continuations WHERE character_id=$1 AND command->>'Kind' IN ($2,$4) AND command->'Terms'->>'JobId'=$3
            """,job.Character,UseKind,job.Id.ToString(System.Globalization.CultureInfo.InvariantCulture),CompletionKind)!;
        // local-speedup-v1 gems and own rule local-alliance-v1 help reductions (0 without the switches).
        return checked(job.Due-reduction-LocalCityReduction(db,tx,job.Character,job.Id)-Rok.Persistence.LocalHelpEffects.Reduction(db,tx,Rok.Persistence.LocalHelpEffects.City,job.Id));
    }
    private void VerifySnapshot(NpgsqlConnection db,NpgsqlTransaction tx,long account,long character)
    {
        VerifyCommanderSnapshot(db,tx,character);
        VerifyEquipmentSnapshot(db,tx,character);
        if((long)Scalar(db,tx,"SELECT count(*) FROM actions WHERE character_id=$1 AND kind=$2",character,PurchaseAuditKind)! !=
           (long)Scalar(db,tx,"SELECT count(*) FROM native_item_continuations WHERE character_id=$1 AND command->>\'Kind\'=$2",character,PurchaseKind)!)
            throw new InvalidDataException("Unlinked shop payment audits present");
        if((long)Scalar(db,tx,"SELECT count(*) FROM actions WHERE character_id=$1 AND kind=$2",character,ResourceUseAuditKind)! !=
           (long)Scalar(db,tx,"SELECT count(*) FROM native_item_continuations WHERE character_id=$1 AND command->>'Kind'=$2",character,ResourceUseKind)!)
            throw new InvalidDataException("Unlinked resource credit audits present");
        VerifyLocalShopSnapshot(db,tx,character);
        VerifyVipShopSnapshot(db,tx,character);
        VerifyMailSnapshot(db,tx,character);
        VerifyLocalSpeedupSnapshot(db,tx,character);
        VerifyRewardSnapshot(db,tx,character);
        VerifyProgressSnapshot(db,tx,character);
        // Per-command validation proves each recorded use has its exact event.
        // The count closes the reverse direction even before the first use.
        if((long)Scalar(db,tx,"SELECT count(*) FROM native_city_upgrade_v286_outbox WHERE character_id=$1 AND kind LIKE 'speedup:%'",character)! !=
           (long)Scalar(db,tx,"SELECT count(*) FROM native_item_continuations WHERE character_id=$1 AND command->>'Kind' IN ($2,$3)",character,UseKind,CompletionKind)!)
            throw new InvalidDataException("Unlinked speedup notifications present");
        VerifyWorldSnapshot(db,tx,character);
        VerifyLocalQuestSnapshot(db,tx,character);
        VerifyHospitalSnapshot(db,tx,character);
        VerifyBuildingItemSnapshot(db,tx,character);
    }
    private void VerifyCommand(NpgsqlConnection db,NpgsqlTransaction tx,NativeItemContinuationCommand command)
    {
        if(command.Kind==LocalCommanderStore.ItemKind){VerifyCommanderCommand(db,tx,command);return;}
        if(command.Kind==LocalEquipmentStore.ItemKind){VerifyEquipmentCommand(db,tx,command);return;}
        if(command.Kind==FixtureKind)
        {
            if(!command.Changes.SequenceEqual(new NativeItemCountChange[]{new(34,0,2),new(61,0,3),new(62,0,2)}) ||
               NativeItemContinuationStore.Canonical(command.Terms)!=NativeItemContinuationStore.Canonical(JsonSerializer.SerializeToElement(new{Purpose="explicit-local-native-test",EarnedReward=false})) ||
               (long)Scalar(db,tx,"SELECT count(*) FROM native_item_continuations WHERE character_id=$1 AND command->>'Kind'=$2",command.CharacterId,FixtureKind)! !=1)
                throw new InvalidDataException("Exact once-only explicit speedup test allocation required");
            return;
        }
        if(command.Kind==PurchaseKind){VerifyPurchase(db,tx,command);return;}
        if(command.Kind==ResourceUseKind){VerifyResourceUse(db,tx,command);return;}
        if(IsLocalShopKind(command.Kind)){VerifyLocalShop(db,tx,command);return;}
        if(command.Kind==CityUpgradeStore.VipShopItemKind){VerifyVipShopItem(db,tx,command);return;}
        if(command.Kind==LocalMailStore.ClaimKind){VerifyMailClaim(db,tx,command);return;}
        if(command.Kind==LocalRewardGranter.Kind){VerifyRewardGrant(db,tx,command);return;}
        if(command.Kind==LocalProgressStore.RewardKind){VerifyProgressReward(db,tx,command);return;}
        if(IsWorldKind(command.Kind)){VerifyWorldCommand(db,tx,command);return;}
        if(command.Kind==PvpShieldKind){VerifyPvpShieldCommand(db,tx,command);return;} // local-pvp-v1
        if(IsEndgameKind(command.Kind)){VerifyEndgameCommand(db,tx,command);return;} // local-endgame-v1
        if(command.Kind==LocalQuestRewardKind){VerifyLocalQuestReward(db,tx,command);return;}
        if(command.Kind==CityUpgradeStore.LocalSpeedupItemKind){VerifyLocalSpeedup(db,tx,command);return;}
        if(LocalHospitalStore.IsItemKind(command.Kind)){VerifyHospitalCommand(db,tx,command);return;}
        if(command.Kind==CityUpgradeStore.BuildingItemKind){VerifyBuildingItemCommand(db,tx,command);return;} // local-building-items-v1
        if(!IsUse(command.Kind) || command.Changes.Any(c=>c.After>=c.Before))throw new InvalidDataException("Unadmitted inventory continuation rule");
        var terms=command.Terms.Deserialize<NativeBuildingSpeedupTerms>()??throw new InvalidDataException("Speedup terms absent");
        if(NativeItemContinuationStore.Canonical(JsonSerializer.SerializeToElement(terms))!=NativeItemContinuationStore.Canonical(command.Terms))
            throw new InvalidDataException("Speedup term shape differs");
        CityUpgradeJob job;
        using(var c=Cmd(db,tx,"SELECT "+CityUpgradeStore.JobColumns+" FROM native_city_upgrade_v286_jobs WHERE id=$1 AND character_id=$2 AND account_id=$3",terms.JobId,command.CharacterId,command.AccountId))
        using(var r=c.ExecuteReader()){if(!r.Read())throw new InvalidDataException("Speedup original owned job absent");job=CityUpgradeStore.ReadJob(r);}
        CityUpgradeStore.ValidateCapturedTerms(_buildings,job);
        var expectedBefore=job.Due;
        var previous=Scalar(db,tx,"""
            SELECT (command->'Terms'->>'AfterDue')::bigint FROM native_item_continuations
            WHERE character_id=$1 AND revision<$2 AND command->>'Kind' IN ($3,$5) AND command->'Terms'->>'JobId'=$4 ORDER BY revision DESC LIMIT 1
            """,command.CharacterId,command.PreviousRevision+1,UseKind,job.Id.ToString(System.Globalization.CultureInfo.InvariantCulture),CompletionKind);
        if(previous is long prior)expectedBefore=prior;
        // Own rule local-alliance-v1: helps committed after the previous speedup
        // (item revision window) also moved the deadline this speedup started from.
        var priorRevision=Scalar(db,tx,"""
            SELECT revision FROM native_item_continuations
            WHERE character_id=$1 AND revision<$2 AND command->>'Kind' IN ($3,$5) AND command->'Terms'->>'JobId'=$4 ORDER BY revision DESC LIMIT 1
            """,command.CharacterId,command.PreviousRevision+1,UseKind,job.Id.ToString(System.Globalization.CultureInfo.InvariantCulture),CompletionKind) as long? ?? 0L;
        expectedBefore=checked(expectedBefore-Rok.Persistence.LocalHelpEffects.ReductionBetweenRevisions(db,tx,Rok.Persistence.LocalHelpEffects.City,job.Id,priorRevision,command.PreviousRevision));
        var reduction=Reduction(command.Changes.Select(c=>(c.Id,checked(c.Before-c.After))));
        if(terms.OriginalTermsSha256!=job.TermsSha256 || terms.BeforeDue!=expectedBefore ||
           terms.ReductionMs!=reduction || terms.AfterDue!=checked(expectedBefore-reduction) ||
           command.CommittedMs<job.Start || command.CommittedMs>=terms.BeforeDue ||
           (command.Kind==CompletionKind)!=(terms.AfterDue<=command.CommittedMs))
            throw new InvalidDataException("Captured speedup effect/deadline/contract differs");
        if(command.Kind==CompletionKind && (job.State!="completed" ||
           Scalar(db,tx,"SELECT completed_ms FROM native_city_upgrade_v286_jobs WHERE id=$1",job.Id) is not long completed || completed!=command.CommittedMs))
            throw new InvalidDataException("Finishing item and building completion must commit together");
        var kind="speedup:"+command.OperationKey;
        var expectedEvent=job with{State="upgrading",EffectiveDue=terms.AfterDue};
        var payload=Scalar(db,tx,"SELECT payload::text FROM native_city_upgrade_v286_outbox WHERE job_id=$1 AND character_id=$2 AND kind=$3",job.Id,job.Character,kind) as string;
        if(payload is null || NativeItemContinuationStore.Canonical(JsonSerializer.Deserialize<JsonElement>(payload))!=NativeItemContinuationStore.Canonical(JsonSerializer.SerializeToElement(expectedEvent)))
            throw new InvalidDataException("Exact speedup building notification payload differs");
        if((long)Scalar(db,tx,"SELECT count(*) FROM native_city_upgrade_v286_outbox WHERE job_id=$1 AND character_id=$2 AND kind=$3 AND created_ms=$4",job.Id,job.Character,kind,command.CommittedMs)! !=1)
            throw new InvalidDataException("Atomic speedup building notification absent");
        var latest=EffectiveDue(db,tx,job);
        if(job.State=="upgrading" && Scalar(db,tx,"SELECT EXISTS(SELECT 1 FROM buildings WHERE character_id=$1 AND id=$2 AND state=2 AND level=$3 AND build_end_ms=$4 AND kind=$5 AND native_schema=0 AND coalesce(x,0)=$6 AND coalesce(y,0)=$7)",job.Character,job.Building,job.FromLevel,latest,Kind(job.Type),job.X,job.Y) is not true)
            throw new InvalidDataException("Effective pending building identity/deadline differs");
        if(job.State=="completed")VerifyCompletionChain(db,tx,job);
    }
    private static string Kind(int type)=>type==1?"city_hall":type.ToString(System.Globalization.CultureInfo.InvariantCulture);
    private void VerifyCompletionChain(NpgsqlConnection db,NpgsqlTransaction tx,CityUpgradeJob first)
    {
        var chain=new List<CityUpgradeJob>{first};
        using(var c=Cmd(db,tx,"SELECT "+CityUpgradeStore.JobColumns+" FROM native_city_upgrade_v286_jobs WHERE character_id=$1 AND building_id=$2 AND to_level>$3 ORDER BY to_level",first.Character,first.Building,first.ToLevel))
        using(var r=c.ExecuteReader())while(r.Read())chain.Add(CityUpgradeStore.ReadJob(r));
        long? priorCompletion=null;var level=first.FromLevel;
        foreach(var entry in chain)
        {
            CityUpgradeStore.ValidateCapturedTerms(_buildings,entry);
            if(entry.FromLevel!=level || entry.Account!=first.Account || entry.Type!=first.Type || entry.X!=first.X || entry.Y!=first.Y ||
               priorCompletion.HasValue && CityUpgradeStore.BegunAt(entry)<priorCompletion.Value)
                throw new InvalidDataException("Subsequent building upgrade chain differs");
            var due=EffectiveDue(db,tx,entry);
            if(entry.State=="upgrading")
            {
                if(entry!=chain.Last() || Scalar(db,tx,"SELECT EXISTS(SELECT 1 FROM buildings WHERE character_id=$1 AND id=$2 AND state=2 AND level=$3 AND build_end_ms=$4 AND kind=$5 AND native_schema=0 AND coalesce(x,0)=$6 AND coalesce(y,0)=$7)",entry.Character,entry.Building,level,due,Kind(entry.Type),entry.X,entry.Y) is not true)
                    throw new InvalidDataException("Subsequent pending building differs");
                return;
            }
            var completed=Scalar(db,tx,"SELECT completed_ms FROM native_city_upgrade_v286_jobs WHERE id=$1",entry.Id) as long?;
            if(completed is null || completed<due)throw new InvalidDataException("Completion time absent/early");
            var payload=Scalar(db,tx,"SELECT payload::text FROM native_city_upgrade_v286_outbox WHERE job_id=$1 AND character_id=$2 AND kind='complete' AND created_ms=$3",entry.Id,entry.Character,completed.Value) as string;
            var expected=entry with{EffectiveDue=due};
            // local-seckill-v1: CompleteInstantly records the completed job as read
            // (no EffectiveDue); it completes exactly at its captured due.
            var instant=CityUpgradeStore.IsInstant(entry);
            if(instant && completed.Value!=entry.Due)throw new InvalidDataException("Instant building completion time differs");
            var stored=payload is null?null:NativeItemContinuationStore.Canonical(JsonSerializer.Deserialize<JsonElement>(payload));
            if(stored is null || stored!=NativeItemContinuationStore.Canonical(JsonSerializer.SerializeToElement(expected)) &&
               !(instant && stored==NativeItemContinuationStore.Canonical(JsonSerializer.SerializeToElement(entry))) ||
               (long)Scalar(db,tx,"SELECT count(*) FROM native_city_upgrade_v286_power_events WHERE job_id=$1 AND character_id=$2 AND account_id=$3",entry.Id,entry.Character,entry.Account)! !=1)
                throw new InvalidDataException("Complete building notification/power proof absent or changed");
            level=entry.ToLevel;priorCompletion=completed;
        }
        if(Scalar(db,tx,"SELECT EXISTS(SELECT 1 FROM buildings WHERE character_id=$1 AND id=$2 AND state=1 AND level=$3 AND build_end_ms IS NULL AND kind=$4 AND native_schema=0 AND coalesce(x,0)=$5 AND coalesce(y,0)=$6)",first.Character,first.Building,level,Kind(first.Type),first.X,first.Y) is not true)
            throw new InvalidDataException("Completed building state differs");
    }
    public static void Own(NpgsqlConnection db,NpgsqlTransaction tx,long account,long character)
    {if(Scalar(db,tx,"SELECT id FROM characters WHERE id=$1 AND account_id=$2 FOR UPDATE",character,account) is not long)throw new UnauthorizedAccessException("Foreign speedup character");}
    private static NpgsqlCommand Cmd(NpgsqlConnection db,NpgsqlTransaction tx,string sql,params object[] args)
    {var c=new NpgsqlCommand(sql,db,tx);foreach(var v in args)c.Parameters.AddWithValue(v);return c;}
    private static object? Scalar(NpgsqlConnection db,NpgsqlTransaction tx,string sql,params object[] args)
    {
        object? Read(){using var c=Cmd(db,tx,sql,args);return c.ExecuteScalar();}
        return _ruleReads is { } pass && pass.Owns(db,tx) && pass.CanReuse(sql)
            ?pass.Read(sql,args,Read):Read();
    }
    private static int Exec(NpgsqlConnection db,NpgsqlTransaction tx,string sql,params object[] args)
    {
        if(_ruleReads is { } pass && pass.Owns(db,tx))
            throw new InvalidOperationException("Inventory rule pass must remain read-only");
        using var c=Cmd(db,tx,sql,args);return c.ExecuteNonQuery();
    }
}
public sealed record NativeBuildingSpeedupTerms(long JobId,string OriginalTermsSha256,long BeforeDue,long AfterDue,long ReductionMs);
public sealed record NativeBuildingSpeedupResult(bool Success,string Reason,CityUpgradeJob? Job=null,long ItemEventId=0,bool Replayed=false);
