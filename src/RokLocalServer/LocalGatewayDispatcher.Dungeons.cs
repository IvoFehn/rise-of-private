public sealed partial class LocalGatewayDispatcher
{
    private byte[] DungeonReply(VersionedProtocolAdapter.GatewayFrame request)
    {
        var transport=_dungeonTransport??throw new InvalidDataException("Complete Dungeon descriptors required");
        var message=transport.DecodeRequest(request);
        var actor=store as INativeDungeonRouting;
        // Never pass a nested dungeon command to the city dispatcher. The
        // authenticated actor supplies ownership; payload IDs cannot retarget it.
        var enabled=actor?.DungeonRoutingEnabled==true;
        var owned=enabled && actor!.AuthorizeDungeonSession(message.Session) is not null;
        // Map/skill/combat state is not implemented yet. Original ApiForbid8
        // is returned until an authoritative handler can produce its result.
        // No successful map response, cost, reward or outbox mutation is forged.
        var code=enabled && !owned?2:8;
        return transport.WrapNotification(message.Session,CommonReply(message.Inner,code));
    }
}
