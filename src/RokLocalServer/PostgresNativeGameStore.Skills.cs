using Rok.Skills;

public sealed partial class PostgresNativeGameStore
{
    private readonly NativeHeroSkillTransactionStore? _skills;
    private readonly NativeHeroSkillRules? _skillRules;
    public bool HeroSkillsEnabled=>HeroProgressionEnabled && TalentPageActionsEnabled && _skills is not null && _skillRules is not null;
    public NativeOwnedHeroSkillCommand PrepareHeroSkill(string key,NativeHeroSkillRequest request)
    {
        if(!HeroSkillsEnabled)throw new NativeHeroSkillUnavailableException("Explicit skill profile is disabled");
        var current=ProgressionBootstrap();
        var hero=current.Heroes.SingleOrDefault(h=>h.Document.HeroId==request.HeroId)??throw new NativeOwnedHeroNotFoundException();
        return new(_account,_character,key,request,_skillRules!.Revision,_skillRules.Sha256,hero.Revision,current.Inventory.Revision);
    }
    public NativeHeroSkillTransactionResult ApplyHeroSkill(NativeOwnedHeroSkillCommand command)
    {
        if(!HeroSkillsEnabled)throw new NativeHeroSkillUnavailableException("Explicit skill profile is disabled");
        if(command.Account!=_account || command.Character!=_character)throw new UnauthorizedAccessException("Foreign skill command context");
        if(command.RuleRevision!=_skillRules!.Revision || command.RuleSha256!=_skillRules.Sha256)throw new InvalidDataException("Skill command global configuration differs");
        return _skills!.Apply(_account,_character,command.Key,command.Request,_skillRules,command.HeroRevision,command.ItemRevision);
    }
}
