public sealed partial class LocalGatewayDispatcher
{
    private PostgresNativeGameStore? DurableResearchActor=>store is PostgresNativeGameStore {DurableResearchEnabled:true} actor?actor:null;
    public bool DurableResearchEnabled=>DurableResearchActor is not null;
    public long ResearchEventWatermark()=>DurableResearchActor?.TechniqueEventWatermark()??0;
    // ApiTechniqueAck carries the honest state of this character only. Every
    // rejected start answers with the common failure frame instead of an
    // invented success; the reason stays on the server side in the action log.
    private byte[] DurableTechniqueReply(VersionedProtocolAdapter.GatewayFrame request,PostgresNativeGameStore actor)
    {
        var city=store.LoginNative(NativeNickname);
        if(request.ApiName=="ApiTechniqueReq")
            return protocol.Frame("ApiTechniqueAck",new Dictionary<string,object?>
            { ["List"]=actor.TechniqueNodes(city.AccountId), ["Max"]=actor.TechniqueQueueMax });
        var id=request.Fields?.GetValueOrDefault("Id") as string;
        if(string.IsNullOrWhiteSpace(id))return CommonReply(request,2);
        if(request.ApiName=="ApiTechniqueEndReq")
        {
            var completed=actor.CompletedTechniqueNode(city.AccountId,id);
            return completed is null?CommonReply(request,2):protocol.Frame("ApiTechniqueEndAck",completed);
        }
        var started=actor.StartTechniqueResearch(city.AccountId,id,
            request.Fields?.GetValueOrDefault("Seckill") is true,request.Fields?.GetValueOrDefault("Discount") is true);
        if(!started.Success)return CommonReply(request,2);
        var node=actor.TechniqueNodes(city.AccountId).FirstOrDefault(n=>n["Id"] as string==id);
        if(node is null)return CommonReply(request,2);
        return protocol.Frame("ApiTechniqueUpgradeAck",node)
            .Concat(protocol.Frame("ApiResourceNtf",actor.BuildingResources(city.AccountId))).ToArray();
    }
    public (long Cursor,byte[]? Bytes) ResearchProgress(long after)
    {
        var actor=DurableResearchActor;if(actor is null)return(after,null);
        var events=actor.TechniqueCompletions(after);if(events.Nodes.Length==0)return(after,null);
        var bytes=new List<byte>();
        foreach(var node in events.Nodes)bytes.AddRange(protocol.Frame("ApiTechniqueNodeNtf",node));
        // The completed level may change a bonus: replace the whole group.
        bytes.AddRange(TechniqueBuffFrame());
        return(events.Cursor,bytes.ToArray());
    }
    // Original HandleBuffNtf removes every cached entry of BuffNtf.Key and
    // inserts the new nodes, so one frame carries the complete technique group.
    public byte[] TechniqueBuffFrame()
    {
        if(DurableResearchActor is not { } actor)return [];
        var nodes=actor.TechniqueBuffNodes(store.LoginNative(NativeNickname).AccountId);
        return nodes is null?[]:protocol.Frame("ApiBuffNtf",new Dictionary<string,object?>
        { ["Key"]=Rok.Persistence.LocalBuffs.TechniqueSource, ["Buff"]=new Dictionary<string,object?>{ ["Nodes"]=nodes } });
    }
}
