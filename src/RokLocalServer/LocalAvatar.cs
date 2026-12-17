using System.Globalization;
using System.Text.RegularExpressions;

// Own rule local-avatar-v1 (docs/local-rules/mail.md, "Absender-Avatar").
// The client renders an avatar string with UIHelper.SetAvatarInstance -> Utils.ReplaceAvatar
// (UIHelper protos 183/185, Utils proto 179): a URL whose file name is a built-in avatar
// (AvatarData.InnerAvatarList from avatar_player, IsDefault 1) is drawn locally; anything
// else - such as the former local value "1" - is no URL, falls back to img_player_headEmpty
// (the white circle) and is never downloaded. The original default per civilization is
// avatar_default.Avatar (CivID 1..15 -> img_player_head_civilization_NN, all IsDefault 1).
// local-avatars-v1 (docs/local-rules/items.md, "Avatar und Avatarrahmen"): the avatar string may also be the
// saved JSON {"avatar":"<url>","avatarFrame":"<url>|null"} (AvatarHandler protos 22-24); Resolver then returns the
// chosen avatar of a character for every place that shows other players.
public static partial class LocalAvatar
{
    public const string LegacyValue="1";
    public static string ForCivilization(int civilization)=>
        "http://imimg.lilithcdn.com/roc/img_player_head_civilization_"+
        (civilization is >=1 and <=15?civilization:1).ToString("00",CultureInfo.InvariantCulture)+".png";
    // Values written before local-avatar-v1 (or empty) are replaced on delivery.
    public static bool NeedsRepair(string? avatar)=>string.IsNullOrEmpty(avatar) || avatar==LegacyValue;

    // local-avatars-v1: character id -> current avatar string (saved JSON or URL); null = feature off / unknown.
    public static Func<long,string?>? Resolver {get;set;}
    // The avatar of a character where the server shows another (or the own) player; without local-avatars-v1 (or on
    // a lookup failure) the call site's previous value stays unchanged.
    public static string Of(long character,string fallback)
    {
        if(character<=0 || Resolver is not { } resolve)return fallback;
        try{return resolve(character)??fallback;}
        catch(Exception error) when(error is InvalidOperationException or InvalidDataException or System.Data.Common.DbException){return fallback;}
    }

    // AvatarHandler proto 24 AvatarStringIsJson: exactly these two key orders, no spaces, no escapes.
    [GeneratedRegex("^\\{\"avatar\":\"(?<a>[^\"]+)\",\"avatarFrame\":\"(?<f>[^\"]+)\"\\}$")]
    private static partial Regex AvatarFirst();
    [GeneratedRegex("^\\{\"avatarFrame\":\"(?<f>[^\"]+)\",\"avatar\":\"(?<a>[^\"]+)\"\\}$")]
    private static partial Regex FrameFirst();
    // (avatar URL, frame URL or "null"); a plain URL has no frame (null); anything else -> (null, null).
    public static (string? Avatar,string? Frame) Split(string? avatar)
    {
        if(string.IsNullOrEmpty(avatar))return(null,null);
        var m=AvatarFirst().Match(avatar);
        if(!m.Success)m=FrameFirst().Match(avatar);
        if(m.Success)return(m.Groups["a"].Value,m.Groups["f"].Value);
        return IsUrl(avatar)?(avatar,null):(null,null);
    }
    // AvatarHandler proto 25 AvatarStringIsUrl.
    public static bool IsUrl(string? value)=>value is not null && (value.StartsWith("http:",StringComparison.Ordinal) || value.StartsWith("https:",StringComparison.Ordinal));
    // AvatarHandler proto 22 GenAvatarSavedJson (avatar first; the client accepts both key orders).
    public static string Json(string avatar,string frame)
    {
        if(avatar.Contains('"') || avatar.Contains('\\') || frame.Contains('"') || frame.Contains('\\'))throw new InvalidDataException("Avatar URL must not need JSON escaping");
        return "{\"avatar\":\""+avatar+"\",\"avatarFrame\":\""+frame+"\"}";
    }
}
