using System.Globalization;
using Microsoft.Extensions.Primitives;

// Original role HTTP requests carry the SDK identity in both query and headers.
public static class NativeSdkHttpAuthentication
{
    public static string? One(StringValues value) => value.Count == 1 ? value[0] : null;
    public static bool TryValidate(HttpContext context,LocalSdkCredentialIssuer issuer,out LocalSdkCredentials? credential)
    {
        credential=null;
        var q=context.Request.Query;var h=context.Request.Headers;
        var uid=One(q["app_uid"]);var token=One(q["app_token"]);
        return uid is not null && token is not null && uid==One(h["AppUid"]) && token==One(h["SdkAppToken"]) &&
            int.TryParse(One(q["app_id"]),NumberStyles.None,CultureInfo.InvariantCulture,out var appId) &&
            issuer.TryValidate(new Dictionary<string,object?>{["AppUid"]=uid,["AppToken"]=token,["AppId"]=appId},out credential);
    }
}
