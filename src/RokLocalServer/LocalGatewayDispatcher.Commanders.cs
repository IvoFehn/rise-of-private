using Rok.Progression;

public sealed partial class LocalGatewayDispatcher
{
    // Retained hero documents for an optional overlay owner (own rule
    // local-commanders-v1). The caller merges and frames them with HeroListFrame.
    public (Dictionary<string,object?>[] Heroes,NativeProgressionCursor Cursor) ProgressionHeroFields()
    {
        var owned=ProgressionOwner();var snapshot=owned.ProgressionBootstrap();
        _=store.Army(store.LoginNative(NativeNickname).AccountId);
        return(snapshot.Heroes.Select(h=>owned.HeroProgressionFields(h.Document)).ToArray(),snapshot.Cursor);
    }
    public byte[] HeroListFrame(Dictionary<string,object?>[] heroes)=>HeroListReply(heroes);
}
