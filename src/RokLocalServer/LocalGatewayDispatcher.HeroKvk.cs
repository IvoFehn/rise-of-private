// Own rule local-hero-kvk-v1 (docs/local-rules/formation.md). Requests the original 1.1.12.20 client only
// sends with HeroKvkState > 0 and that no other rule answers. Null: state 0 (historical behavior unchanged).
public sealed partial class LocalGatewayDispatcher
{
    private const int AsQuickOnlineCheckNotFound=13791,SkinProjectNotOpen=443; // .ErrorCode

    private byte[]? HeroKvkReply(VersionedProtocolAdapter.GatewayFrame request)
    {
        if(LocalHeroKvk.KvkState<=0)return null;
        return request.ApiName switch
        {
            // AllianceStandbyHandler proto 11/0 (alliance main page, IsEntryVisible = HeroKvkState > 0): the CommAck
            // AsQuickOnlineCheckNotFound is the client's "no running online check" state (handled, no error tip).
            "ApiQuickOnlineCheckInfoReq"=>CommonReply(request,AsQuickOnlineCheckNotFound),
            // SkinHandler proto 93 (city-skin "projection" button, IsProjectEnable = HeroKvkState >= 2): not implemented.
            "ApiSkinProjectReq"=>CommonReply(request,SkinProjectNotOpen),
            _=>null
        };
    }
}
