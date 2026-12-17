using Rok.Progression;

public interface INativeHeroProgression
{
    bool HeroProgressionEnabled {get;}
    NativeProgressionBootstrap ProgressionBootstrap();
    NativeProgressionDeliveryBatch ProgressionEventsAfter(NativeProgressionCursor cursor);
    NativeOwnedHeroXpCommand PrepareHeroXp(string key,NativeHeroXpRequest request);
    NativeHeroXpTransactionResult ApplyHeroXp(NativeOwnedHeroXpCommand command);
    Dictionary<string,object?> HeroProgressionFields(Rok.Persistence.NativeHeroDocument document);
    bool IsOriginalHeroXpItem(int id);
    bool TalentRootEnabled {get;}
    NativeTalentAllocationResult AllocateTalentRoot(string key,int heroId,int talentId,int pageIdx);
    bool NormalTalentEnabled {get;}
    NativeTalentAllocationResult UpgradeNormalTalent(string key,NativeNormalTalentRequest request);
    bool TalentPageActionsEnabled {get;}
    NativeTalentPageTransactionResult ApplyTalentPage(string key,NativeTalentPageCommand request);
    Dictionary<string,object?> PageGemResourceFields(NativeTalentPageTransactionResult result);
}
// Internal authenticated server command, never a field added to native391.
public sealed record NativeOwnedHeroXpCommand(long Account,long Character,string Key,NativeHeroXpRequest Request,
    string RuleRevision,string RuleSha256,long HeroRevision,long ItemRevision);
public sealed class NativeOwnedHeroNotFoundException():Exception("Requested owned hero absent");
