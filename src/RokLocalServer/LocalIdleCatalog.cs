using System.Collections.Concurrent;
using System.Text.Json;

// Own rule local-idle-requests-v2 (docs/local-rules/idle-requests.md, "Sicherheitsnetz v2"): every request the original
// 1.1.12.20 client sends with a waiting callback and that no feature of this server answers gets the reply chosen by
// scripts/Build-IdleRequestCatalog.py from the client's own callback code (LocalIdleCatalog.Data.cs, generated):
//   ack   the expected typed Ack, every field present as the schema default (lists empty, numbers 0, strings "", bools false),
//         required sub-messages always, optional ones only for fill "full"; a top-level Code/code set to the catalog code;
//   comm  CommAck(api, code) - NetMessageMgr.DispatchAck completes any pending request with that Api by a CommAck;
//   none  nothing (no send site registers a callback, the client never waits).
// The catalog is consulted last: after every gateway wire and LocalGatewayDispatcher returned nothing, so an implemented
// feature always wins. A CommAck with a "not open" code shows the client's error tip; before the loading screen has ended
// (ApiLoginPhaseEndReq + LoadingGrace) the client would open PopupDisconnect instead (NetMessageMgr.ShowErrorCodeMsg), so
// entries marked okSafe answer OK during that window.
public sealed class LocalIdleCatalog
{
    public const string Revision="local-idle-requests-v2";
    public const int OkCode=1;
    public static readonly TimeSpan LoadingGrace=TimeSpan.FromSeconds(30);

    public sealed record Entry(string Request,string Mode,string Reply,int? Code,bool Full,bool OkSafe);
    private sealed record SchemaField(string Name,string Type,string Label);

    public static IReadOnlyDictionary<string,Entry> Entries {get;}=Parse(LocalIdleCatalogData.Entries);
    // Switch: idleRequests.enabled and idleRequests.catalog in ROK_LOCAL_GAME_RULES (null = off, historical behavior).
    public static bool Enabled {get;set;}=ReadSwitch();

    private static readonly ConcurrentDictionary<string,LocalIdleCatalog> BySchema=new(StringComparer.OrdinalIgnoreCase);
    private readonly VersionedProtocolAdapter _protocol;
    private readonly Dictionary<string,List<SchemaField>> _messages=new(StringComparer.Ordinal);
    private readonly Dictionary<string,List<int>> _enums=new(StringComparer.Ordinal);
    private readonly Dictionary<string,string> _apiMessages=new(StringComparer.Ordinal);

    private LocalIdleCatalog(VersionedProtocolAdapter protocol)
    {
        _protocol=protocol;
        using var doc=JsonDocument.Parse(File.ReadAllBytes(protocol.SchemaPath));
        var root=doc.RootElement;
        foreach(var m in root.GetProperty("messages").EnumerateObject())
            _messages[m.Name]=m.Value.EnumerateArray().Select(f=>new SchemaField(f.GetProperty("name").GetString()!,f.GetProperty("type").GetString()!,
                f.GetProperty("label").GetString()!)).ToList();
        foreach(var e in root.GetProperty("enums").EnumerateObject())
            _enums[e.Name]=e.Value.EnumerateObject().Select(v=>v.Value.GetInt32()).ToList();
        foreach(var a in root.GetProperty("apiMessages").EnumerateObject())
            if(a.Value.ValueKind==JsonValueKind.String)_apiMessages[a.Name]=a.Value.GetString()!;
    }

    public static LocalIdleCatalog For(VersionedProtocolAdapter protocol)=>BySchema.GetOrAdd(protocol.SchemaPath,_=>new LocalIdleCatalog(protocol));

    /// <summary>Per-connection state; null while the rule is off.</summary>
    public static Session? Open(VersionedProtocolAdapter protocol)=>Enabled?new Session(For(protocol)):null;

    public sealed class Session(LocalIdleCatalog catalog)
    {
        private DateTimeOffset? _loginPhaseEnd;
        public LocalIdleCatalog Catalog=>catalog;
        public int Answered {get;private set;}

        // Null: not in the catalog, or catalog mode "none".
        public byte[]? Reply(VersionedProtocolAdapter.GatewayFrame frame,DateTimeOffset? now=null)
        {
            var at=now??DateTimeOffset.UtcNow;
            if(frame.ApiName=="ApiLoginPhaseEndReq"){_loginPhaseEnd??=at;return null;}
            var loading=_loginPhaseEnd is not { } end || at<end+LoadingGrace;
            var reply=catalog.Answer(frame,loading);
            if(reply is not null)Answered++;
            return reply;
        }
    }

    public byte[]? Answer(VersionedProtocolAdapter.GatewayFrame frame,bool loading)
    {
        if(frame.ApiName is not { } api || !Entries.TryGetValue(api,out var e))return null;
        switch(e.Mode)
        {
            case "ack":
                return _protocol.Frame(e.Reply,Payload(_apiMessages[e.Reply],e.Code,e.Full));
            case "comm":
                var code=e.Code??OkCode;
                if(code!=OkCode && e.OkSafe && loading)code=OkCode;
                return _protocol.Frame("ApiCommAck",new Dictionary<string,object?>{["Api"]=frame.ApiId,["Code"]=code,["Int1"]=0L,["Str2"]=""});
            default:
                return null;
        }
    }

    // Mirrors Answer.payload() of scripts/Build-IdleRequestCatalog.py exactly (the answer the callback check ran with).
    public Dictionary<string,object?> Payload(string message,int? code,bool full)=>Fill(message,0,[message],true,code,full);

    private Dictionary<string,object?> Fill(string message,int depth,List<string> stack,bool top,int? code,bool full)
    {
        var values=new Dictionary<string,object?>(StringComparer.Ordinal);
        if(depth>32)return values;
        foreach(var f in _messages[message])
        {
            if(f.Label=="repeated"){values[f.Name]=Array.Empty<object>();continue;}
            if(f.Type.StartsWith('.') && _messages.ContainsKey(f.Type[1..]))
            {
                var sub=f.Type[1..];
                if(f.Label=="required" || (full && depth<4 && !stack.Contains(sub)))values[f.Name]=Fill(sub,depth+1,[..stack,sub],false,code,full);
                continue;
            }
            values[f.Name]=top && f.Name is "Code" or "code" && code is { } c?c:Default(f.Type);
        }
        return values;
    }

    private object Default(string type)=>type switch
    {
        "bool"=>false,
        "string" or "bytes"=>"",
        "float"=>0f,
        "double"=>0d,
        _ when type.StartsWith('.') && _enums.TryGetValue(type,out var members)=>members.Contains(0)?0:members[0],
        _=>0L,
    };

    public static Dictionary<string,Entry> Parse(IEnumerable<string> lines)
    {
        var entries=new Dictionary<string,Entry>(StringComparer.Ordinal);
        foreach(var line in lines)
        {
            // request|mode|reply|code|fill|okSafe
            var p=line.Split('|');
            if(p.Length!=6 || !p[0].StartsWith("Api",StringComparison.Ordinal) || p[1] is not ("ack" or "comm" or "none"))
                throw new InvalidDataException("Malformed idle catalog line: "+line);
            int? code=p[3].Length==0?null:int.Parse(p[3],System.Globalization.CultureInfo.InvariantCulture);
            if(!entries.TryAdd(p[0],new Entry(p[0],p[1],p[2],code,p[4]=="full",p[5]=="1")))throw new InvalidDataException("Duplicate idle catalog entry: "+p[0]);
        }
        return entries;
    }

    public static bool ParseSwitch(JsonElement root)=>
        root.TryGetProperty("idleRequests",out var i) && i.TryGetProperty("enabled",out var on) && on.GetBoolean() &&
        i.TryGetProperty("catalog",out var c) && c.ValueKind==JsonValueKind.True;

    private static bool ReadSwitch()
    {
        var path=Environment.GetEnvironmentVariable("ROK_LOCAL_GAME_RULES");
        if(string.IsNullOrWhiteSpace(path))return false;
        using var doc=JsonDocument.Parse(File.ReadAllBytes(path));
        return ParseSwitch(doc.RootElement);
    }
}
