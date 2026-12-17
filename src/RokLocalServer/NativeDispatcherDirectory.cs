// Shared directory, immutable character views. A dispatcher is created for each
// connection after credential validation, and is never switched while playing.
public sealed class NativeDispatcherDirectory(VersionedProtocolAdapter protocol,NativeWorldClock clock,
    IEnumerable<INativeGameStore> actors,NativeRoleServer? server=null,
    Func<LocalSdkCredentials,INativeGameStore>? selectedActor=null,NativeDungeonTransport? dungeonTransport=null)
{
    private readonly NativeDungeonTransport? _dungeonTransport=dungeonTransport ?? (protocol.CompleteRegistry?new(protocol,protocol.SchemaPath):null);
    private readonly IReadOnlyDictionary<string,INativeGameStore> _actors=actors.ToDictionary(a=>a.AppUid);
    private readonly NativeRoleServer _server=server??NativeRoleServer.Load();
    public INativeGameStore Resolve(LocalSdkCredentials credential)
    {
        var store=selectedActor is not null ? selectedActor(credential) :
            _actors.TryGetValue(credential.AppUid,out var actor) && actor.PlayerId==credential.PlayerId ? actor : null;
        if(store is null || store.AppUid!=credential.AppUid)
            throw new UnauthorizedAccessException("SDK credential has no owned character view");
        return store;
    }
    public LocalGatewayDispatcher Create(LocalSdkCredentials credential,INativeGameStore? boundActor=null)
    {
        var store=boundActor??Resolve(credential);
        if(store.AppUid!=credential.AppUid)throw new UnauthorizedAccessException("Foreign bound actor");
        return new(protocol,store,clock,_server,_dungeonTransport);
    }
}
