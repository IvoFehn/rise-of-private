using Rok.Skills;

public interface INativeHeroSkills
{
    bool HeroSkillsEnabled {get;}
    NativeOwnedHeroSkillCommand PrepareHeroSkill(string key,NativeHeroSkillRequest request);
    NativeHeroSkillTransactionResult ApplyHeroSkill(NativeOwnedHeroSkillCommand command);
}

// Authenticated internal command. Neither identity nor revisions extend API370.
public sealed record NativeOwnedHeroSkillCommand(long Account,long Character,string Key,NativeHeroSkillRequest Request,
    string RuleRevision,string RuleSha256,long HeroRevision,long ItemRevision);
