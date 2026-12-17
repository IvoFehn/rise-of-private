// Own rule local-fte-v1 (docs/local-rules/fte.md): per-connection intro scouting frames.
// Original ScoutHandler sends ApiExploreReq(1140) only towards closed fog; the v1 step 105
// (FOG_OPEN) completes when ApiQuestUpdateNtf reports quest 18 (condition 14) finished.
public sealed class LocalFteWire(VersionedProtocolAdapter protocol,LocalFteStore store,NativeWorldClock clock)
{
    private static readonly HashSet<string> Triggers=["ApiCompleteBuildingProgNtf","ApiBuildingListNtf","ApiNewBuildingAck"];
    private bool _scoutAnnounced;
    public static bool Handles(string? api)=>api=="ApiExploreReq";
    private static long? Character(INativeGameStore? actor)=>actor is PostgresNativeGameStore p && p.PlayerId>1_000_000?p.PlayerId-1_000_000:null;

    // Null: not an intro explore; the request continues on the previous path.
    public byte[]? Explore(VersionedProtocolAdapter.GatewayFrame request,INativeGameStore? actor,(float X,float Y) city)
    {
        if(Character(actor) is not { } character || request.Fields?.GetValueOrDefault("Dst") is not Dictionary<string,object?> dst ||
           dst.GetValueOrDefault("X") is not float x || dst.GetValueOrDefault("Y") is not float y)return null;
        var before=store.Rules.ClosedFog?store.Fog(character,city.X,city.Y):null;
        if(!store.Explore(character,x,y))return null;
        _scoutAnnounced=true;
        var reply=protocol.Frame("ApiCommAck",new Dictionary<string,object?>{["Api"]=request.ApiId,["Code"]=1})
            .Concat(protocol.Frame("ApiScoutUpdateNtf",new Dictionary<string,object?>{["Scout"]=store.Scout(character,city.X,city.Y),["Tick"]=clock.Tick}));
        // Without the closed intro fog (closedFog=false) the client keeps its all-open raster.
        if(before is null)return reply.ToArray();
        // FogMgr.HandleUpdateFogInfoNtf -> OpenFogs: tile list {X,Y}; also calls TutorialMgr.OnFogOpen.
        var after=store.Fog(character,city.X,city.Y);var side=LocalFteStore.FogSide;var opened=new List<object>();
        for(var cx=0;cx<side;cx++)for(var cy=0;cy<side;cy++)
            if(LocalFogGeometry.IsOpen(after,side,cx,cy) && !LocalFogGeometry.IsOpen(before,side,cx,cy))opened.Add(new Dictionary<string,object?>{["X"]=cx,["Y"]=cy});
        return opened.Count==0?reply.ToArray():reply.Concat(protocol.Frame("ApiUpdateFogInfoNtf",new Dictionary<string,object?>
                {["Unlocked"]=opened.ToArray(),["Locked"]=Array.Empty<object>()})).ToArray();
    }

    // The idle intro scout appears with the first building frame after the scout camp completed.
    public byte[] Prepare(byte[] bytes,INativeGameStore? actor,Func<(float X,float Y)> city)
    {
        if(_scoutAnnounced || Character(actor) is not { } character)return bytes;
        var at=0;var trigger=false;
        while(at<bytes.Length)
        {
            if(!protocol.TryDecodeFrame(bytes.AsSpan(at),out var frame,out var consumed) || frame is null || consumed<=0)return bytes;
            trigger|=frame.ApiName is not null && Triggers.Contains(frame.ApiName);at+=consumed;
        }
        if(!trigger || !store.ScoutAvailable(character))return bytes;
        _scoutAnnounced=true;var pos=city();
        return bytes.Concat(protocol.Frame("ApiScoutUpdateNtf",new Dictionary<string,object?>{["Scout"]=store.Scout(character,pos.X,pos.Y),["Tick"]=clock.Tick})).ToArray();
    }
}
