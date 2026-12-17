using System.Net;
using System.Text.Json;

// Own rule local-sdk-services-v1 (docs/local-rules/sdk-services.md): minimal local
// answers for HTTPS side services the unmodified client/SDK calls besides the game.
// Only enabled via ROK_LOCAL_GAME_RULES section "sdkServices"; never contacts the
// real services. Unauthenticated, so every answer is restricted to loopback peers.
public sealed record LocalSdkServiceRules(string Revision,bool PspBadge,bool Telemetry)
{
    // Optional sub-rule local-price-ladder-v1; absent or disabled = HTTP404 as before.
    public LocalPriceLadderSettings? PriceLadder { get; init; }

    public static LocalSdkServiceRules? Load(JsonElement root)
    {
        if(!root.TryGetProperty("sdkServices",out var s) || !s.GetProperty("enabled").GetBoolean())return null;
        var revision=s.GetProperty("revision").GetString()??"";
        if(!System.Text.RegularExpressions.Regex.IsMatch(revision,"^local-sdk-services-v[0-9]{1,4}$"))
            throw new InvalidDataException("Local SDK service revision must be local-sdk-services-v<n>");
        return new(revision,s.GetProperty("pspBadge").GetBoolean(),s.GetProperty("telemetry").GetBoolean())
            {PriceLadder=LocalPriceLadderSettings.Load(s)};
    }
}

// Display currency of the local price ladder. Prices are the original
// IAPConfig_IAPPrice.Point (US cents) per store tier; the client shows
// currency + " " + price/exponent.
public sealed record LocalPriceLadderSettings(string Revision,string Currency,string IsoCode,string Region,string RegionName,int Exponent)
{
    public static LocalPriceLadderSettings? Load(JsonElement sdkServices)
    {
        if(!sdkServices.TryGetProperty("priceLadder",out var p) || !p.GetProperty("enabled").GetBoolean())return null;
        var revision=p.GetProperty("revision").GetString()??"";
        if(!System.Text.RegularExpressions.Regex.IsMatch(revision,"^local-price-ladder-v[0-9]{1,4}$"))
            throw new InvalidDataException("Local price ladder revision must be local-price-ladder-v<n>");
        var exponent=p.GetProperty("exponent").GetInt32();
        if(exponent!=100)throw new InvalidDataException("Price ladder exponent must be 100 (original Point values are cents)");
        string Text(string name)=>p.GetProperty(name).GetString() is {Length:>0 and <=32} v?v:throw new InvalidDataException("Price ladder "+name+" required");
        return new(revision,Text("currency"),Text("isoCode"),Text("region"),Text("regionName"),exponent);
    }
}

public static class LocalSdkSideServices
{
    public const string PspHost="psp-api.lilithgame.com";
    public const string TrackHost="track.lilithgame.com";
    public const string ReportHost="pc-report-k8s.lilithgame.com";
    public const string SentryHost="samo-global-trackapi-02.farlightgames.com";

    // limpc.dll PSPBadgeGet: GET <psp svr>/http/user-service/userstatus. On HTTP 200 the
    // SDK returns {"code":0,"msg":"ok","data":<body>} and PSPLua reads data.unack_num.
    public const string PspBadgeBody="{\"unack_num\":0}";
    // Fire-and-forget telemetry: the client Lua/SDK callbacks ignore the body.
    public const string TrackBody="{\"code\":0,\"msg\":\"ok\"}";
    public const string ReportBody="{\"code\":0,\"msg\":\"ok\",\"data\":{}}";
    public const string SentryBody="{}";

    public const string PayHost="global-api.plutomall.com";

    // limpc.dll ParkPayPriceLadderGetV2: POST <pluto>/pcpay/pcsdk/price_ladder (form body,
    // no product ids). HttpManager::ParsePostResponseData requires no "error" key and
    // "result":true, then returns code/msg and "data". LimPCHelperMiscLua reads
    // data.product_info{region_name,currency,exponent,region,iso_code,prices[{level,price}]};
    // SDKInterface.getItemPriceLevel maps a store id "...t<N>" to level N.
    public static string PriceLadderBody(IEnumerable<Dictionary<string,JsonElement>> iapPrice,LocalPriceLadderSettings settings)
    {
        var tiers=new SortedDictionary<int,long>();
        foreach(var row in iapPrice)
        {
            var id=row["gplay_id"].GetString()??"";
            var last=id.Split('.')[^1];
            if(last.Length<2 || last[0]!='t' || !int.TryParse(last.AsSpan(1),System.Globalization.NumberStyles.None,System.Globalization.CultureInfo.InvariantCulture,out var level) || level<1)continue;
            var point=row["Point"].GetInt64();
            if(point<1)throw new InvalidDataException("Original price point must be positive: "+id);
            if(tiers.TryGetValue(level,out var known) && known!=point)throw new InvalidDataException("Ambiguous original price tier "+level);
            tiers[level]=point;
        }
        if(tiers.Count==0)throw new InvalidDataException("Original IAPConfig_IAPPrice has no store tiers");
        return JsonSerializer.Serialize(new Dictionary<string,object>
        {
            ["result"]=true,["code"]=0,["msg"]="ok",["reason"]="",
            ["data"]=new Dictionary<string,object>{["product_info"]=new Dictionary<string,object>
            {
                ["region_name"]=settings.RegionName,["currency"]=settings.Currency,["exponent"]=settings.Exponent,
                ["region"]=settings.Region,["iso_code"]=settings.IsoCode,
                ["prices"]=tiers.Select(t=>new Dictionary<string,object>{["level"]=t.Key,["price"]=t.Value}).ToArray()
            }}
        });
    }

    public static IEnumerable<Dictionary<string,JsonElement>> CatalogueTable(string cataloguePath,string name)
    {
        using var doc=JsonDocument.Parse(File.ReadAllBytes(cataloguePath));
        var table=doc.RootElement.GetProperty("tables").EnumerateArray().Single(t=>t.GetProperty("name").GetString()==name);
        var columns=table.GetProperty("columns").EnumerateArray().Select(c=>c.GetProperty("name").GetString()!).ToArray();
        return table.GetProperty("rows").EnumerateArray().Select(r=>columns.Select((c,i)=>(c,v:r[i].Clone())).ToDictionary(x=>x.c,x=>x.v)).ToArray();
    }

    public static void Map(WebApplication app,LocalSdkServiceRules? rules,string? cataloguePath=null)
    {
        if(rules is null)return;
        if(rules.PriceLadder is {} ladder)
        {
            var body=PriceLadderBody(CatalogueTable(cataloguePath??throw new InvalidDataException("Original catalogue required for the local price ladder"),"IAPConfig_IAPPrice"),ladder);
            app.MapPost("/pcpay/pcsdk/price_ladder",(HttpContext c)=>Answer(c,body)).RequireHost(PayHost);
        }
        if(rules.PspBadge)
            app.MapGet("/http/user-service/userstatus",(HttpContext c)=>Answer(c,PspBadgeBody)).RequireHost(PspHost);
        if(!rules.Telemetry)return;
        app.MapPost("/track",(HttpContext c)=>Answer(c,TrackBody)).RequireHost(TrackHost);
        app.MapPost("/track/{**name}",(HttpContext c)=>Answer(c,TrackBody)).RequireHost(TrackHost);
        app.MapPost("/api/sdk/common/report_point",(HttpContext c)=>Answer(c,ReportBody)).RequireHost(ReportHost);
        app.MapPost("/sentry/api/{project}/envelope",(HttpContext c)=>Answer(c,SentryBody)).RequireHost(SentryHost);
    }

    public static bool IsLocalPeer(IPAddress? remote)=>remote is not null && IPAddress.IsLoopback(remote);

    private static IResult Answer(HttpContext context,string body)
    {
        if(!IsLocalPeer(context.Connection.RemoteIpAddress))return Results.NotFound();
        context.Response.Headers.CacheControl="no-store";
        return Results.Text(body,"application/json");
    }
}
