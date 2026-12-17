using System.Text.Json;

// Documented OWN mail rules (docs/local-rules/mail.md, "local-mail-v1"). Read from
// the optional "mail" section of ROK_LOCAL_GAME_RULES. Without that section the
// server keeps its previous behaviour: no mail API is answered by this feature.
public sealed record LocalMailRules(
    string Revision,
    int PageSize,
    string LastLoginUdid,
    int CheckClearValue,
    int[] FirstLoginSystemMails,
    bool CityHallLevelMails,
    bool PlayerMails,
    int MaxTitleChars,
    int MaxBodyBytes,
    int CooldownSeconds,
    string ContactsAtLogin,
    bool ItemAttachments,
    int CompressBodiesAboveBytes)
{
    public const string ExpectedRevision="local-mail-v1";

    public static LocalMailRules? Current { get; } = Load(Environment.GetEnvironmentVariable("ROK_LOCAL_GAME_RULES"));

    public static LocalMailRules? Load(string? path)
    {
        if(string.IsNullOrWhiteSpace(path))return null;
        using var doc=JsonDocument.Parse(File.ReadAllBytes(path));
        return FromRoot(doc.RootElement);
    }

    public static LocalMailRules? FromRoot(JsonElement root)
    {
        if(root.GetProperty("clientBuild").GetString()!="1.1.12.20")throw new InvalidDataException("Local mail rules require client 1.1.12.20");
        if(!root.TryGetProperty("mail",out var mail) || !mail.GetProperty("enabled").GetBoolean())return null;
        var revision=mail.GetProperty("revision").GetString();
        if(revision!=ExpectedRevision)throw new InvalidDataException("Unknown local mail rule revision");
        var login=mail.GetProperty("loginServerInfo");
        var system=mail.GetProperty("systemMails");
        var player=mail.GetProperty("player");
        var rules=new LocalMailRules(revision,
            mail.GetProperty("pageSize").GetInt32(),
            login.GetProperty("lastLoginUdid").GetString()??"",
            login.GetProperty("checkClearValue").GetInt32(),
            system.GetProperty("onFirstLogin").EnumerateArray().Select(v=>v.GetInt32()).ToArray(),
            system.GetProperty("cityHallLevel").GetBoolean(),
            player.GetProperty("enabled").GetBoolean(),
            player.GetProperty("maxTitleChars").GetInt32(),
            player.GetProperty("maxBodyBytes").GetInt32(),
            player.GetProperty("cooldownSeconds").GetInt32(),
            player.GetProperty("contactsAtLogin").GetString()??"",
            mail.GetProperty("attachments").GetProperty("items").GetBoolean(),
            mail.GetProperty("compressBodiesAboveBytes").GetInt32());
        if(rules.PageSize is <1 or >500 || rules.MaxTitleChars is <1 or >1000 || rules.MaxBodyBytes is <16 or >1_000_000 ||
           rules.CooldownSeconds is <0 or >86400 || rules.CompressBodiesAboveBytes<0 ||
           rules.ContactsAtLogin is not ("senders" or "all-characters" or "none") ||
           rules.FirstLoginSystemMails.Distinct().Count()!=rules.FirstLoginSystemMails.Length || rules.FirstLoginSystemMails.Any(id=>id<=0))
            throw new InvalidDataException("Local mail rule values out of range");
        return rules;
    }
}
