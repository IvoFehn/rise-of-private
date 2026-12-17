// Dedicated original APIs, separate from ApiGetScenarioInfoReq3024.
// This is an authoritative document read, with no stage/reward claims or writes.
public sealed partial class LocalGatewayDispatcher
{
    private byte[] RiftInfoBootstrap()
    {
        if(store is not PostgresNativeGameStore {RiftInfoEnabled:true} actor || actor.RiftInfo() is not { } snapshot)return [];
        return protocol.Frame("ApiScenarioRiftInfoSimpleNtf",(Dictionary<string,object?>)snapshot.Document.Fields["Simple"]!);
    }
    private byte[] RiftInfoReply(VersionedProtocolAdapter.GatewayFrame request)
    {
        if(!request.PayloadFullyKnown || request.PayloadHasDuplicateScalars || request.Fields is null ||
           request.Fields.Any(p=>p.Key is not ("Detail" or "CheckClose") || p.Value is not bool))return CommonReply(request,2);
        if(store is not PostgresNativeGameStore {RiftInfoEnabled:true} actor || actor.RiftInfo() is not { } snapshot)return CommonReply(request,8);
        // Explicit stored snapshot. Detail/CheckClose do not invent any close,
        // eligibility or reward calculation while those original rules are open.
        return protocol.Frame("ApiScenarioRiftInfoAck",snapshot.Document.Fields);
    }
}
