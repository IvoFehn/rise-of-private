using System.Text.Json;

// Own rules local-client-values-v1 and local-foreign-city-v1
// (docs/local-rules/client-values.md), read from ROK_LOCAL_GAME_RULES.
// Absent or disabled sections keep the historical behavior unchanged.
public sealed record LocalClientValueSettings(string Revision,int MaxKeyChars,int MaxValueBytes,bool Values2,bool BytesKv);
public sealed record LocalForeignCitySettings(string Revision);
// Own rule local-idle-requests-v1 (docs/local-rules/idle-requests.md).
public sealed record LocalIdleRequestSettings(string Revision,int BookmarkLimit,int MaxTextChars);

public static class LocalClientRules
{
    public static LocalClientValueSettings? Values {get;set;}
    public static LocalForeignCitySettings? ForeignCity {get;set;}
    public static LocalIdleRequestSettings? Idle {get;set;}
    // Own rule local-emoji-v1 (docs/local-rules/emoji.md, LocalEmojiCatalog).
    public static LocalEmojiSettings? Emoji {get;set;}

    static LocalClientRules()
    {
        var path=Environment.GetEnvironmentVariable("ROK_LOCAL_GAME_RULES");
        if(string.IsNullOrWhiteSpace(path))return;
        using var doc=JsonDocument.Parse(File.ReadAllBytes(path));
        (Values,ForeignCity)=Parse(doc.RootElement);
        Idle=ParseIdle(doc.RootElement);
        Emoji=LocalEmojiCatalog.Parse(doc.RootElement);
    }

    public static LocalIdleRequestSettings? ParseIdle(JsonElement root)
    {
        if(!root.TryGetProperty("idleRequests",out var i) || !i.GetProperty("enabled").GetBoolean())return null;
        var revision=i.GetProperty("revision").GetString()??"";
        if(!revision.StartsWith("local-idle-requests-",StringComparison.Ordinal))throw new InvalidDataException("idleRequests.revision must start with local-idle-requests-");
        var limit=i.GetProperty("bookmarkLimit").GetInt32();var chars=i.GetProperty("maxTextChars").GetInt32();
        if(limit is <1 or >10_000 || chars is <1 or >4096)throw new InvalidDataException("idleRequests limits out of range");
        return new(revision,limit,chars);
    }

    public static (LocalClientValueSettings? Values,LocalForeignCitySettings? ForeignCity) Parse(JsonElement root)
    {
        LocalClientValueSettings? values=null;LocalForeignCitySettings? foreign=null;
        if(root.TryGetProperty("clientValues",out var v) && v.GetProperty("enabled").GetBoolean())
        {
            var revision=v.GetProperty("revision").GetString()??"";
            if(!revision.StartsWith("local-client-values-",StringComparison.Ordinal))throw new InvalidDataException("clientValues.revision must start with local-client-values-");
            var keyChars=v.GetProperty("maxKeyChars").GetInt32();var valueBytes=v.GetProperty("maxValueBytes").GetInt32();
            if(keyChars is <1 or >1024 || valueBytes is <1 or >1_048_576)throw new InvalidDataException("clientValues limits out of range");
            values=new(revision,keyChars,valueBytes,v.GetProperty("values2").GetBoolean(),v.GetProperty("bytesKv").GetBoolean());
        }
        if(root.TryGetProperty("foreignCityView",out var f) && f.GetProperty("enabled").GetBoolean())
        {
            var revision=f.GetProperty("revision").GetString()??"";
            if(!revision.StartsWith("local-foreign-city-",StringComparison.Ordinal))throw new InvalidDataException("foreignCityView.revision must start with local-foreign-city-");
            foreign=new(revision);
        }
        return (values,foreign);
    }
}
