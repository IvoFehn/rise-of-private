public sealed partial class LocalGatewayDispatcher
{
    private PostgresNativeGameStore? DurableBuildingActor=>store is PostgresNativeGameStore {DurableBuildingsEnabled:true} actor?actor:null;
    public bool DurableBuildingsEnabled=>DurableBuildingActor is not null;
    public long BuildingEventWatermark()=>DurableBuildingActor?.BuildingEventWatermark()??0;
    private Dictionary<string,object?> BuilderState(CityState city)
    {
        var busy=DurableBuildingActor?.BuildingSnapshot(city.AccountId).FirstOrDefault(b=>b["State"] is int state && state is 2 or 3);
        return new(){["List"]=new[]{new Dictionary<string,object?>{["Id"]="1",["BuildingId"]=busy?.GetValueOrDefault("Id")??"",["From"]="",["EndTime"]=-1L}}};
    }
    private byte[] DurableBuildingReply(VersionedProtocolAdapter.GatewayFrame request,PostgresNativeGameStore actor)
    {
        var city=store.LoginNative(NativeNickname);var id=request.Fields?.GetValueOrDefault("Id") as string;
        if(string.IsNullOrWhiteSpace(id))return CommonReply(request,2);
        if(request.ApiName=="ApiUpgradeBuildingReq")
        {
            if(!actor.BuildingSnapshot(city.AccountId).Any(b=>b["Id"] as string==id))return CommonReply(request,2);
            var started=actor.StartBuildingUpgrade(city.AccountId,id,request.Fields?.GetValueOrDefault("Seckill") is true,request.Fields?.GetValueOrDefault("Discount") is true);
            if(!started.Success)return CommonReply(request,2);
            var info=actor.BuildingSnapshot(city.AccountId).Single(b=>b["Id"] as string==id);
            return protocol.Frame("ApiUpgradeBuildingAck",info)
                .Concat(protocol.Frame("ApiBuildingListNtf",BuildingList(city)))
                .Concat(protocol.Frame("ApiResourceNtf",actor.BuildingResources(city.AccountId)))
                .Concat(protocol.Frame("ApiBuilderNtf",BuilderState(city))).ToArray();
        }
        var completed=actor.BuildingSnapshot(city.AccountId).FirstOrDefault(b=>b["Id"] as string==id);
        if(completed is null || completed["State"] is not 1)return CommonReply(request,2);
        // A completion request never accelerates the independent durable worker.
        return CommonReply(request,SuccessCode).Concat(protocol.Frame("ApiCompleteBuildingProgNtf",completed))
            .Concat(protocol.Frame("ApiBuildingListNtf",BuildingList(city))).Concat(protocol.Frame("ApiBuilderNtf",BuilderState(city))).ToArray();
    }
    public (long Cursor,byte[]? Bytes) BuildingProgress(long after)
    {
        var actor=DurableBuildingActor;if(actor is null)return(after,null);
        var events=actor.BuildingCompletions(after);if(events.Buildings.Length==0)return(after,null);
        var bytes=new List<byte>();foreach(var building in events.Buildings)bytes.AddRange(protocol.Frame("ApiCompleteBuildingProgNtf",building));
        var city=store.LoginNative(NativeNickname);
        bytes.AddRange(protocol.Frame("ApiBuildingListNtf",BuildingList(city)));bytes.AddRange(protocol.Frame("ApiBuilderNtf",BuilderState(city)));
        return(events.Cursor,bytes.ToArray());
    }
}
