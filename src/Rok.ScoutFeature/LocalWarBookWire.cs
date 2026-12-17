using System.Text.Json;
using System.Text.Json.Nodes;

// Protocol values of local-warbooks-v1 / local-hero-travel-v1 documents: stored JSON (SingleWarBook, Loot,
// TravelHistory) -> CLR values of the original encoder (integers as long, fractions as double, nested messages as
// dictionaries, repeated fields as arrays).
public static class LocalWarBookWire
{
    public static Dictionary<string,object?> Fields(JsonObject node)=>node.ToDictionary(p=>p.Key,p=>Value(p.Value));
    public static object? Value(JsonNode? node)=>node switch
    {
        null=>null,
        JsonObject o=>Fields(o),
        JsonArray a=>a.Select(Value).ToArray(),
        JsonValue v when v.GetValueKind()==JsonValueKind.True=>true,
        JsonValue v when v.GetValueKind()==JsonValueKind.False=>false,
        JsonValue v when v.GetValueKind()==JsonValueKind.String=>v.GetValue<string>(),
        JsonValue v when v.TryGetValue<long>(out var l)=>l,
        JsonValue v when v.TryGetValue<int>(out var i)=>(long)i,
        JsonValue v=>v.GetValue<double>(),
        _=>throw new InvalidDataException("Unsupported war-book document node")
    };
    // WarBookBuff.Val is a double on the wire even when the stored value is integral.
    public static Dictionary<string,object?> Book(JsonObject book)
    {
        var fields=Fields(book);
        if(fields.GetValueOrDefault("Buffs") is object?[] buffs)
            foreach(var b in buffs.OfType<Dictionary<string,object?>>())b["Val"]=Convert.ToDouble(b["Val"],System.Globalization.CultureInfo.InvariantCulture);
        return fields;
    }
    public static object[] Books(IEnumerable<JsonNode?> books)=>books.Select(b=>(object)Book(b!.AsObject())).ToArray();
}
