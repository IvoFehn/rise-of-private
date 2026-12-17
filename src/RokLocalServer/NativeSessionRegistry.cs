using System.Collections.Concurrent;

// Live gateway sessions by connection. Lets one session deliver a notification
// to other connected players (e.g. ApiRenameNtf) through their own serialized
// writer; each connection still owns its socket, cipher and cursors.
public sealed class NativeSessionRegistry
{
    public sealed record Entry(long ConnectionId,string AccountUid,long PlayerId,Func<byte[],Task> Send,Action? Close=null);
    // Original KickNtf.Reason RepeatLogin (.KickType 2): client text LC_ERROR_LOGGED_OTHER_DEVICE.
    public const int RepeatLogin=2;
    // A new login of the same character ends its older sessions (e.g. a half-open connection
    // left behind by a network loss before ApiLoginReq{ReConnect=true}): the old session gets
    // the notification, is removed and closed. Returns the number of ended sessions.
    public async Task<int> KickCharacter(long playerId,long exceptConnection,byte[] notification)
    {
        var kicked=0;
        foreach(var entry in Snapshot())
        {
            if(entry.ConnectionId==exceptConnection || entry.PlayerId!=playerId)continue;
            if(!_sessions.TryRemove(entry.ConnectionId,out _))continue;
            try{await entry.Send(notification).WaitAsync(TimeSpan.FromSeconds(2));}
            catch(Exception error) when(error is IOException or ObjectDisposedException or OperationCanceledException or TimeoutException){}
            try{entry.Close?.Invoke();}catch(ObjectDisposedException){}
            kicked++;
        }
        return kicked;
    }
    private readonly ConcurrentDictionary<long,Entry> _sessions=new();
    public int Count=>_sessions.Count;
    public IReadOnlyCollection<Entry> Snapshot()=>_sessions.Values.ToArray();
    public void Register(Entry entry){if(!_sessions.TryAdd(entry.ConnectionId,entry))throw new InvalidOperationException("Duplicate native session");}
    public void Unregister(long connection)=>_sessions.TryRemove(connection,out _);
    public async Task<int> Broadcast(byte[] bytes,long? exceptConnection=null,Func<Entry,bool>? filter=null)
    {
        var delivered=0;
        foreach(var entry in Snapshot())
        {
            if(entry.ConnectionId==exceptConnection || filter is not null && !filter(entry))continue;
            // A failing peer is closed by its own handler; it never stops delivery to others.
            try{await entry.Send(bytes);delivered++;}catch(Exception error) when(error is IOException or ObjectDisposedException or OperationCanceledException){}
        }
        return delivered;
    }
}
