using Rok.Inventory;

public interface INativeItemInventory
{
    bool PersistedItemsEnabled { get; }
    NativeItemInventorySnapshot ItemInventory();
    NativeItemOutboxEvent[] ItemEventsAfter(long cursor);
    Dictionary<string,object?> ItemProtocolList(IEnumerable<NativeItemDocument> items);
}
