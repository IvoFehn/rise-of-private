public sealed partial class LocalGatewayDispatcher
{
    public bool PersistedItemsEnabled=>PendingProfile is null && store is INativeItemInventory {PersistedItemsEnabled:true};
    public (byte[] Bytes,long Cursor) ItemBootstrap()
    {
        if(!PersistedItemsEnabled)throw new InvalidOperationException("Owned playable inventory required");
        var owned=(INativeItemInventory)store;var snapshot=owned.ItemInventory();
        return (protocol.Frame("ApiItemListAck",owned.ItemProtocolList(snapshot.Items)),snapshot.OutboxCursor);
    }
    public (byte[]? Bytes,long Cursor) ItemProgress(long cursor)
    {
        if(!PersistedItemsEnabled)throw new InvalidOperationException("Owned playable inventory required");
        var owned=(INativeItemInventory)store;var events=owned.ItemEventsAfter(cursor);
        if(events.Length==0)return(null,cursor);
        using var bytes=new MemoryStream();
        foreach(var e in events)bytes.Write(protocol.Frame("ApiItemUpdateNtf",owned.ItemProtocolList(e.Items)));
        return(bytes.ToArray(),events[^1].Id);
    }
}
