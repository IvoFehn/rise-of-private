public sealed partial class LocalGatewayDispatcher
{
    private byte[] PersistedHeroReply(VersionedProtocolAdapter.GatewayFrame request,INativeHeroRoster roster)
    {
        var owner=store.LoginNative(NativeNickname);
        // Resolve the selected army through the same roster before advertising
        // a playable state. No fallback to a different account or synthetic hero.
        _=store.Army(owner.AccountId);
        var heroes=roster.HeroRoster();
        if(request.ApiName=="ApiHeroListReq")return HeroListReply(heroes);
        // Original HeroHandler.HeroInfoReq sends HeroID, not HeroId, and expects
        // ApiHeroInfoAck whose registered payload is the complete HeroInfo.
        var fields=request.Fields??throw new InvalidDataException("Missing original hero request fields");
        if(fields.GetValueOrDefault("HeroID") is not int id || id<=0 ||
            fields.TryGetValue("Typ",out var type) && type is not (int and 0))
            return protocol.Frame("ApiCommAck",new Dictionary<string,object?>{["Api"]=request.ApiId,["Code"]=4});
        var hero=heroes.SingleOrDefault(h=>(int)h["HeroId"]! == id);
        return hero is not null?protocol.Frame("ApiHeroInfoAck",hero)
            :protocol.Frame("ApiCommAck",new Dictionary<string,object?>{["Api"]=request.ApiId,["Code"]=155});
    }
    private byte[] HeroListReply(Dictionary<string,object?>[] heroes)=>protocol.Frame("ApiHeroListAck",new Dictionary<string,object?>
            {
                ["Heros"]=heroes,
                // Existing local fixture availability metadata; original season/
                // unlock rules are a separate unaccepted feature. KvkState: own rule
                // local-hero-kvk-v1 (heroKvk.season, 0 without the section).
                ["Shows"]=heroes.Select(h=>(object)new Dictionary<string,object?>
                {
                    ["HeroId"]=h["HeroId"],["Show"]=true,["LockDay"]=0L,["AvaliableTime"]=0L,
                    ["VideoSize"]=0,["Display"]=1,["KvkLimit"]=0,["ShowTime"]=0L
                }).ToArray(),
                ["KvkState"]=LocalHeroKvk.KvkState,["HeroSeason"]=0,["TimeLimitHero"]=Array.Empty<object>(),["LimitHero"]=Array.Empty<object>()
            });
}
