using Rok.Progression;

public sealed partial class PostgresNativeGameStore
{
    public bool HeroProgressionEnabled=>_progression is not null && _progressionRules is not null;
    public NativeProgressionBootstrap ProgressionBootstrap()=>Progression().ReadBootstrap(_account,_character);
    public NativeProgressionDeliveryBatch ProgressionEventsAfter(NativeProgressionCursor cursor)=>Progression().ReadDeliveryAfter(_account,_character,cursor);
    public NativeOwnedHeroXpCommand PrepareHeroXp(string key,NativeHeroXpRequest request)
    {
        var snapshot=ProgressionBootstrap();
        var hero=snapshot.Heroes.SingleOrDefault(h=>h.Document.HeroId==request.HeroId)??throw new NativeOwnedHeroNotFoundException();
        return new(_account,_character,key,request,_progressionRules!.Revision,_progressionRules.GlobalSha256,hero.Revision,snapshot.Inventory.Revision);
    }
    public NativeHeroXpTransactionResult ApplyHeroXp(NativeOwnedHeroXpCommand command)
    {
        if(command.Account!=_account || command.Character!=_character)throw new UnauthorizedAccessException("Foreign XP command context");
        if(command.RuleRevision!=_progressionRules?.Revision || command.RuleSha256!=_progressionRules.GlobalSha256)
            throw new InvalidDataException("XP command global configuration differs");
        return Progression().Apply(_account,_character,command.Key,command.Request,_progressionRules.Experience,command.HeroRevision,command.ItemRevision);
    }
    public Dictionary<string,object?> HeroProgressionFields(Rok.Persistence.NativeHeroDocument document)=>Progression().HeroProtocolFields(document);
    public bool IsOriginalHeroXpItem(int id)=>HeroProgressionEnabled && _progressionRules!.Experience.IsOriginalExperienceItem(id);
    public bool TalentRootEnabled=>HeroProgressionEnabled && _talentRootRules is not null;
    public NativeTalentAllocationResult AllocateTalentRoot(string key,int heroId,int talentId,int pageIdx)
    {
        if(!TalentRootEnabled)throw new NativeTalentUnavailableException("Talent root profile is disabled");
        if(heroId!=14 || talentId!=501 || pageIdx!=1)throw new NativeTalentUnavailableException("Original root request is not established");
        var current=ProgressionBootstrap().Heroes.SingleOrDefault(x=>x.Document.HeroId==heroId)??throw new NativeOwnedHeroNotFoundException();
        return Progression().AllocateRoot(_account,_character,key,current.Revision,_talentRootRules!);
    }
    private NativeHeroXpTransactionStore Progression()=>HeroProgressionEnabled?_progression!:throw new InvalidOperationException("Owned progression is not enabled");
    public bool NormalTalentEnabled=>HeroProgressionEnabled && _normalTalentRules is not null;
    public NativeTalentAllocationResult UpgradeNormalTalent(string key,NativeNormalTalentRequest request)
    {
        if(!NormalTalentEnabled)throw new NativeTalentUnavailableException("Normal talent profile is disabled");
        var hero=ProgressionBootstrap().Heroes.SingleOrDefault(h=>h.Document.HeroId==request.HeroId)??throw new NativeOwnedHeroNotFoundException();
        return Progression().UpgradeNormalTalent(_account,_character,key,request,hero.Revision,_normalTalentRules!);
    }
    public bool TalentPageActionsEnabled=>NormalTalentEnabled && _talentPageRules is not null && _gemResource is not null;
    public NativeTalentPageTransactionResult ApplyTalentPage(string key,NativeTalentPageCommand request)
    {
        if(!TalentPageActionsEnabled)throw new NativeTalentPageUnavailableException("Page action test profile is disabled");
        var current=ProgressionBootstrap();
        var hero=current.Heroes.SingleOrDefault(h=>h.Document.HeroId==request.HeroId)??throw new NativeOwnedHeroNotFoundException();
        using var db=_data.OpenConnection();
        var gems=Scalar(db,null,"SELECT amount FROM resources WHERE character_id=$1 AND kind='gems'",_character) as long? ??throw new InvalidDataException("Owned gems absent");
        // The transaction rechecks all three observed values under the owned
        // character lock. A competing session causes a conflict, never a debit
        // against the stale snapshot read above.
        return Progression().ApplyTalentPage(_account,_character,key,request,_talentPageRules!,hero.Revision,current.Inventory.Revision,gems);
    }
    public Dictionary<string,object?> PageGemResourceFields(NativeTalentPageTransactionResult result)
    {
        if(!TalentPageActionsEnabled || result.CharacterId!=_character || result.Payment.Kind!="gems" || result.Payment.GemCost!=1000)
            throw new InvalidDataException("Owned committed page gem payment required");
        return _gemResource!.Project(result.Payment.GemsAfter);
    }
}
