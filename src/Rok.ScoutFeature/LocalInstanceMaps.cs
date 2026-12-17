using System.Collections.Concurrent;
using System.Security.Cryptography;

// WP-15 / backlog G0: shared instance-map infrastructure (docs/local-rules/instances.md, own rule local-instances-v1).
// Original client contract 1.1.12.20 (Lua bytecode, ls.dat):
//  - NetMessageMgr.SendRequest(api,msg,cb,expectedApi,session): a request with a session that is not a server id is sent as
//    ApiDungeonMapReq 3005 {Session, Data = bare Msg{Api,Payload}}; NetMessageMgr proto 38 unpacks ApiDungeonMapNtf 3006
//    {Session, Data} and dispatches the inner message with that session (acks complete the waiting callback, ntfs reach
//    their NetCallbacks handler with the session argument).
//  - DungeonHandler.BuildDungeonInfo(Info{CfgID,Session,State,Type,EndTime,IsSight}) + OnDungeonInfoChanged ->
//    EVENT_DUNGEON_INFO_CHANGED; HandleDungeonUpdateNtf (3007 {CfgID,State,Reason,Session,Type,IsSight}) updates the state.
//    DungeonState: Init 1, InitComplete 2, Running 3, Success 4, Fail 5, NoExist 6, Error 7, Expired 8.
//    DungeonType: Scenario 1, AllianceBattle 2, RaidBoss 3, TeamDungeon 4, Battle5V5 5, ...
//  - DungeonHandler.GuestEnterDungeonMapReq / EnterDungeonMapReq send 3015 / 3008 with the session; the ack carries
//    WorldMap (EnterWorldMapAck: Tick, Width, Height, Grid*, MapID, Squares ...), TS, InitPos, DungeonId; InitDungeonMapObjs
//    turns WorldMap.Squares into map objects (WorldMapHandler.HandleSquareUpdateNtf{Square,Tick}).
//  - DungeonMgr.UpdateViewReq(x,y,level,force,session,cb) sends ApiUpdateViewReq 1004 with the session and expects a
//    CommAck(1004, OK) before its callback continues.
//  - DungeonHandler.ExitDungeonMapReq sends ApiExitDungeonMapReq 3014 {Session} (no session argument) -> CommAck.
// The scene itself (map data, camera, scene switch back to the city) is loaded by the client from these states; the
// server only owns the instance session, its state machine and the objects it reports.
public static class LocalInstanceMaps
{
    public const string Revision="local-instances-v1";
    public const int TypeScenario=1,TypeAllianceBattle=2,TypeTeamDungeon=4;
    public const int StateInit=1,StateInitComplete=2,StateRunning=3,StateSuccess=4,StateFail=5,StateNoExist=6,StateError=7;
    public const int FailNone=0,FailKilled=1,FailTimeout=2,FailHome=3;
    public const int DungeonMapReq=3005,UpdateViewReq=1004,EnterDungeonMapReq=3008,LandDungeonMapReq=3010,
        ExitDungeonMapReq=3014,GuestEnterDungeonMapReq=3015;
    // Error codes (error_pb ErrorCode); not API ids.
    public static readonly int CodeOk=1,BadParam=4,Forbid=8,PlayerInDungeon=3002,DungeonNotFound=3004,NoRunningDungeon=3005,
        NotInThisDungeon=3006,StateForbidApi=3007;
    // Local push channel (set by the host from NativeSessionRegistry): playerId -> deliveries.
    public static Func<long,byte[],Task<int>>? Push {get;set;}
    public static long PlayerId(long character)=>1_000_000+character;
    public static long NowMs=>DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
}

// One running instance. Mode-specific state lives in Data (owned by the mode wire).
public sealed class LocalInstance(string session,int type,int cfgId,long owner,long createdMs)
{
    public string Session {get;}=session;
    public int Type {get;}=type;
    public int CfgId {get;}=cfgId;
    public long Owner {get;}=owner;
    public long CreatedMs {get;}=createdMs;
    public int State {get;set;}=LocalInstanceMaps.StateInitComplete;
    public int FailReason {get;set;}
    public long StartMs {get;set;}
    public long EndMs {get;set;}
    public HashSet<long> Members {get;}=[owner];
    public object? Data {get;set;}
    public object Gate {get;}=new();
    public CancellationTokenSource Timers {get;}=new();
    public bool Finished=>State is LocalInstanceMaps.StateSuccess or LocalInstanceMaps.StateFail or LocalInstanceMaps.StateNoExist or LocalInstanceMaps.StateError;
}

// In-memory registry of running instances. Own rule (instances.md): instances are not persisted; a server restart or a new
// login of a member ends its instance without result (the client then has no RunningDungeon and stays in the city).
public sealed class LocalInstanceRegistry
{
    public static LocalInstanceRegistry Shared {get;}=new();
    private readonly ConcurrentDictionary<string,LocalInstance> _bySession=new(StringComparer.Ordinal);
    public static string NewSession(int type)=>"rok-inst-"+type+"-"+Convert.ToHexString(RandomNumberGenerator.GetBytes(12)).ToLowerInvariant();
    public LocalInstance Create(int type,int cfgId,long owner)
    {
        var instance=new LocalInstance(NewSession(type),type,cfgId,owner,LocalInstanceMaps.NowMs);
        if(!_bySession.TryAdd(instance.Session,instance))throw new InvalidOperationException("Duplicate instance session");
        return instance;
    }
    public LocalInstance? Get(string session)=>_bySession.GetValueOrDefault(session);
    public LocalInstance? OfMember(long character,int? type=null)=>_bySession.Values.Where(i=>i.Members.Contains(character) && (type is null || i.Type==type))
        .OrderByDescending(i=>i.CreatedMs).FirstOrDefault();
    public IReadOnlyList<LocalInstance> All()=>_bySession.Values.ToArray();
    public bool Remove(LocalInstance instance)
    {
        if(!_bySession.TryRemove(instance.Session,out _))return false;
        try{instance.Timers.Cancel();}catch(ObjectDisposedException){}
        return true;
    }
    // A member's earlier instances end when the member logs in again (no reconnect into an instance, own rule).
    public int EndForMember(long character,int? type=null)
    {
        var n=0;
        foreach(var i in _bySession.Values.Where(i=>i.Members.Contains(character) && (type is null || i.Type==type)).ToArray())
            if(Remove(i))n++;
        return n;
    }
}

// Transport and shared payloads of instance maps.
public sealed class LocalInstanceTransport(VersionedProtocolAdapter protocol,NativeDungeonTransport transport)
{
    public VersionedProtocolAdapter Protocol=>protocol;
    public NativeDungeonTransport.Message Unwrap(VersionedProtocolAdapter.GatewayFrame outer)=>transport.DecodeRequest(outer);
    // Every framed reply becomes its own ApiDungeonMapNtf with the session (one bare Msg per Data, as the client expects).
    public byte[] Wrap(string session,byte[] frames)
    {
        using var output=new MemoryStream();
        var offset=0;
        while(offset<frames.Length)
        {
            if(!NativeGatewayFraming.TryReadHeader(frames.AsSpan(offset),out var header,out var body) || offset+header+body>frames.Length)
                throw new InvalidDataException("Instance reply must consist of complete frames");
            output.Write(transport.WrapNotification(session,frames.AsSpan(offset,header+body)));
            offset+=header+body;
        }
        return output.ToArray();
    }
    public byte[] CommAck(int api,int code)=>protocol.Frame("ApiCommAck",new Dictionary<string,object?>{["Api"]=api,["Code"]=code});
    public Dictionary<string,object?> DungeonInfo(LocalInstance i,long? endTime=null)
    {
        var info=new Dictionary<string,object?>{["CfgID"]=i.CfgId,["Session"]=i.Session,["State"]=i.State,["Type"]=i.Type};
        if(endTime is { } end && end>0)info["EndTime"]=end;
        return info;
    }
    // 3007, sent without wrapper (the message names its session; DungeonHandler.HandleDungeonUpdateNtf).
    public byte[] DungeonUpdate(LocalInstance i)
    {
        var f=new Dictionary<string,object?>{["CfgID"]=i.CfgId,["State"]=i.State,["Session"]=i.Session,["Type"]=i.Type};
        if(i.State==LocalInstanceMaps.StateFail)f["Reason"]=i.FailReason;
        return protocol.Frame("ApiDungeonUpdateNtf",f);
    }
    public static Dictionary<string,object?> Pos(double x,double y)=>new(){["X"]=(float)x,["Y"]=(float)y};
    // EnterWorldMapAck of an instance map: no castle, only the squares the instance reports; world dimensions as the
    // normal map (local-world-v1) so client-side coordinate checks behave as on the kingdom map.
    public Dictionary<string,object?> WorldMap(string mapId,int tick,IEnumerable<object> squares)=>new()
    {
        ["Squares"]=squares.ToArray(),["Scouts"]=Array.Empty<object>(),["Carriages"]=Array.Empty<object>(),
        ["Tick"]=tick,["Width"]=7200,["Height"]=7200,["GridWidth"]=16,["GridHeight"]=16,["GridV3Width"]=16,["GridV3Height"]=16,
        ["TerritoryGridWidth"]=16,["TerritoryGridHeight"]=16,["TerritoryGridRadius"]=8,["MapID"]=mapId,["TickIntv"]=1000
    };
    // Instance tick: whole seconds since the instance was created (own clock, TickIntv 1000 ms).
    public static int Tick(LocalInstance i)=>(int)Math.Clamp((LocalInstanceMaps.NowMs-i.CreatedMs)/1000,0,int.MaxValue/2);
}

// Delayed pushes of an instance (result, disappearing objects). Cancelled with the instance.
public static class LocalInstanceTimers
{
    public static void After(LocalInstance instance,TimeSpan delay,Func<Task> action,Action<Exception>? log=null)
    {
        var token=instance.Timers.Token;
        _=Task.Run(async()=>
        {
            try{await Task.Delay(delay,token);if(!token.IsCancellationRequested)await action();}
            catch(OperationCanceledException){}
            catch(Exception error){log?.Invoke(error);}
        });
    }
    public static async Task<int> Send(long character,byte[] bytes)=>LocalInstanceMaps.Push is { } push && bytes.Length>0?await push(LocalInstanceMaps.PlayerId(character),bytes):0;
}
