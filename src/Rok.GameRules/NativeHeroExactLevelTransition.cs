namespace Rok.GameRules;

// Staged arithmetic for one exact XP threshold below the original star cap.
// This is not wired to inventory, storage or the gateway. Native action and
// notification gates must pass before this becomes an enabled gameplay rule.
public sealed class NativeHeroExactLevelTransition(NativeHeroExperienceRules original)
{
    public NativeHeroExactLevelResult Project(NativeHeroExactLevelInput input)
    {
        if(input.Schema!=0 || input.OriginalTownLevelLockEnabled)
            throw new NotSupportedException("Only the verified normal schema without dynamic town lock is admitted");
        if(input.Level<1 || input.Level>=60 || input.Experience<0 || input.TotalTalentPoints<0 || input.GrantedExperience<=0)
            throw new ArgumentOutOfRangeException(nameof(input),"Positive grant and valid stored level, XP and talent total required");
        var nextLevel=checked(input.Level+1);
        if(nextLevel>=original.Star(input.Star).LevelLimit)
            throw new NotSupportedException("Transitions reaching or exceeding the cap need a separate original rule gate");
        var threshold=original.RequiredExperience(input.HeroId,nextLevel,input.Schema);
        if(input.Experience>=threshold)
            throw new InvalidDataException("Stored XP already crosses the original next-level threshold");
        if(checked(input.Experience+input.GrantedExperience)!=threshold)
            throw new NotSupportedException("Only one exact threshold is staged; residual XP and multiple levels require separate gates");
        var talentGrant=original.Level(nextLevel,input.Schema).Talent;
        return new(nextLevel,0,checked(input.TotalTalentPoints+talentGrant),talentGrant,input.GrantedExperience);
    }
}

public sealed record NativeHeroExactLevelInput(long HeroId,int Level,long Experience,int Star,int TotalTalentPoints,
    long GrantedExperience,long Schema=0,bool OriginalTownLevelLockEnabled=false);
public sealed record NativeHeroExactLevelResult(int Level,long Experience,int TotalTalentPoints,int TalentPointsGranted,long ExperienceGranted);
