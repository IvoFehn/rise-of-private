using Rok.Persistence;

// Capability is bound to the already authenticated actor, never a payload UID.
public interface INativeDungeonRouting
{
    bool DungeonRoutingEnabled {get;}
    NativeDungeonSession? AuthorizeDungeonSession(string session);
}
