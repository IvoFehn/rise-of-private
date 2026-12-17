using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;

// Component test for local-sdk-services-v1: real HTTP requests against the mapped
// endpoints on an ephemeral loopback port (never the reserved game/SDK ports).
public static class LocalSdkSideServicesComponentChecks
{
    public static void Run(string rulesPath,string? cataloguePath=null)
    {
        var checks=0;
        void Check(bool ok,string name){if(!ok)throw new InvalidOperationException("SDK services check failed: "+name);checks++;}

        LocalSdkServiceRules configured;
        using(var doc=JsonDocument.Parse(File.ReadAllBytes(rulesPath)))
        {
            var rules=LocalSdkServiceRules.Load(doc.RootElement);
            Check(rules is {Revision:"local-sdk-services-v1",PspBadge:true,Telemetry:true},"config section loads enabled");
            Check(rules?.PriceLadder is {Revision:"local-price-ladder-v1",Currency:"$",IsoCode:"USD",Exponent:100},"config price ladder loads enabled");
            configured=rules!;
        }
        Check(LocalSdkServiceRules.Load(Parse("{\"sdkServices\":{\"enabled\":true,\"revision\":\"local-sdk-services-v1\",\"pspBadge\":true,\"telemetry\":true}}"))!.PriceLadder is null,"absent price ladder is off");
        Check(Throws(()=>LocalSdkServiceRules.Load(Parse("{\"sdkServices\":{\"enabled\":true,\"revision\":\"local-sdk-services-v1\",\"pspBadge\":true,\"telemetry\":true,\"priceLadder\":{\"enabled\":true,\"revision\":\"local-price-ladder-v1\",\"currency\":\"$\",\"isoCode\":\"USD\",\"region\":\"US\",\"regionName\":\"US\",\"exponent\":2}}}"))),"exponent other than 100 refused");
        if(cataloguePath is not null)RunPriceLadder(configured,cataloguePath,Check);
        Check(LocalSdkServiceRules.Load(Parse("{}")) is null,"absent section is off");
        Check(LocalSdkServiceRules.Load(Parse("{\"sdkServices\":{\"enabled\":false}}")) is null,"disabled section is off");
        Check(Throws(()=>LocalSdkServiceRules.Load(Parse("{\"sdkServices\":{\"enabled\":true,\"revision\":\"x\",\"pspBadge\":true,\"telemetry\":true}}"))),"bad revision refused");
        Check(LocalSdkSideServices.IsLocalPeer(IPAddress.Loopback) && LocalSdkSideServices.IsLocalPeer(IPAddress.IPv6Loopback),"loopback peers admitted");
        Check(!LocalSdkSideServices.IsLocalPeer(IPAddress.Parse("192.168.1.20")) && !LocalSdkSideServices.IsLocalPeer(null),"remote peers refused");

        var on=new LocalSdkServiceRules("local-sdk-services-v1",true,true);
        RunHttp(on,async client=>
        {
            var (status,type,body)=await Send(client,HttpMethod.Get,LocalSdkSideServices.PspHost,"/http/user-service/userstatus?app_id=2104267&app_uid=2&psp_appid=619787226c573061baa7bf31");
            Check(status==200 && type=="application/json","PSPBadgeGet userstatus 200 json");
            // limpc.dll wraps the body as data; PSPLua reads data.unack_num.
            using(var wrapped=JsonDocument.Parse("{\"code\":0,\"data\":"+body+",\"func\":\"/psp/v1/PSPBadgeGet\",\"msg\":\"ok\",\"params\":{}}"))
                Check(wrapped.RootElement.GetProperty("code").GetInt32()==0 && wrapped.RootElement.GetProperty("data").GetProperty("unack_num").GetInt32()==0,"badge result code 0 and unack_num 0");
            Check((await Send(client,HttpMethod.Get,"other.lilithgame.com","/http/user-service/userstatus")).Status==404,"badge path on other host stays 404");
            Check((await Send(client,HttpMethod.Post,LocalSdkSideServices.PspHost,"/http/user-service/userstatus")).Status!=200,"badge POST not answered");
            foreach(var path in new[]{"/track","/track/pclog","/track/lgroleclientmisc","/track/lgroleuiclick","/track/client_abc123?token=t"})
            {
                var r=await Send(client,HttpMethod.Post,LocalSdkSideServices.TrackHost,path,"{\"log_type\":\"x\"}");
                Check(r.Status==200 && JsonDocument.Parse(r.Body).RootElement.GetProperty("code").GetInt32()==0,"track 200 "+path);
            }
            Check((await Send(client,HttpMethod.Post,LocalSdkSideServices.PspHost,"/track/pclog")).Status==404,"track path on other host stays 404");
            Check((await Send(client,HttpMethod.Post,LocalSdkSideServices.ReportHost,"/api/sdk/common/report_point","a=b")).Status==200,"report_point 200");
            Check((await Send(client,HttpMethod.Post,LocalSdkSideServices.SentryHost,"/sentry/api/12/envelope","{}")).Status==200,"sentry envelope 200");
            // Deliberately unanswered (contract unknown or login/DNS relevant).
            Check((await Send(client,HttpMethod.Post,"ir-sdk.guardease.com","/abc/c")).Status==404,"guardease stays 404");
            Check((await Send(client,HttpMethod.Post,"app-pc.lilithgame.com","/api/sdk/sls/token")).Status==404,"park sls token stays 404");
            Check((await Send(client,HttpMethod.Post,"chrome.cloudflare-dns.com","/dns-query")).Status==404,"DoH stays 404");
        });
        RunHttp(new LocalSdkServiceRules("local-sdk-services-v1",true,false),async client=>
        {
            Check((await Send(client,HttpMethod.Get,LocalSdkSideServices.PspHost,"/http/user-service/userstatus")).Status==200,"badge only: badge 200");
            Check((await Send(client,HttpMethod.Post,LocalSdkSideServices.TrackHost,"/track/pclog")).Status==404,"badge only: track 404");
        });
        RunHttp(null,async client=>
            Check((await Send(client,HttpMethod.Get,LocalSdkSideServices.PspHost,"/http/user-service/userstatus")).Status==404,"switch off: badge 404"));
        Console.WriteLine($"SDK_SERVICES_COMPONENT_OK checks={checks}");
    }

    // Replays the SDK/Lua consumption of the price ladder over real HTTP and checks
    // that every store id of IAPConfig_IAPPrice resolves to the original Point price.
    private static void RunPriceLadder(LocalSdkServiceRules rules,string cataloguePath,Action<bool,string> check)
    {
        var iapPrice=LocalSdkSideServices.CatalogueTable(cataloguePath,"IAPConfig_IAPPrice").ToArray();
        RunHttp(rules,async client=>
        {
            var (status,type,body)=await Send(client,HttpMethod.Post,LocalSdkSideServices.PayHost,"/pcpay/pcsdk/price_ladder","app_id=2104267&app_uid=2&source=1");
            check(status==200 && type=="application/json","price_ladder 200 json");
            using var doc=JsonDocument.Parse(body);var root=doc.RootElement;
            // HttpManager::ParsePostResponseData success path.
            check(!root.TryGetProperty("error",out _) && root.GetProperty("result").GetBoolean() && root.GetProperty("code").GetInt32()==0,"no error, result true, code 0");
            var info=root.GetProperty("data").GetProperty("product_info");
            var exponent=info.GetProperty("exponent").GetDouble();
            check(info.GetProperty("currency").GetString()=="$" && info.GetProperty("iso_code").GetString()=="USD" && exponent==100,"currency/iso/exponent");
            // LimPCHelperMiscLua: price_ladder[tostring(level)] = entry; price_display = price/exponent.
            var ladder=info.GetProperty("prices").EnumerateArray().ToDictionary(p=>p.GetProperty("level").GetInt32().ToString(System.Globalization.CultureInfo.InvariantCulture),p=>p.GetProperty("price").GetInt64());
            check(ladder.Count==26,"26 original store tiers");
            int resolved=0,skipped=0;
            foreach(var row in iapPrice)
            {
                // SDKInterface.getItemPriceLevel: last '.' segment without its first char.
                var last=row["gplay_id"].GetString()!.Split('.')[^1];
                if(!int.TryParse(last.AsSpan(1),System.Globalization.NumberStyles.None,System.Globalization.CultureInfo.InvariantCulture,out var level)){skipped++;continue;}
                check(ladder.TryGetValue(level.ToString(System.Globalization.CultureInfo.InvariantCulture),out var price) && price==row["Point"].GetInt64(),"tier price matches Point for "+row["gplay_id"].GetString());
                resolved++;
            }
            check(resolved==354 && skipped==1,"354 store ids resolve, packcode t5_t1 stays unresolved");
            check(ladder["1"]/exponent==0.99 && ladder["5"]/exponent==4.99 && ladder["60"]/exponent==99.99,"display prices 0.99/4.99/99.99");
            check((await Send(client,HttpMethod.Post,"app-pc.lilithgame.com","/pcpay/pcsdk/price_ladder")).Status==404,"price ladder on other host stays 404");
            check((await Send(client,HttpMethod.Get,LocalSdkSideServices.PayHost,"/pcpay/pcsdk/price_ladder")).Status!=200,"price ladder GET not answered");
        },cataloguePath);
        check(Throws(()=>LocalSdkSideServices.PriceLadderBody([],rules.PriceLadder!)),"empty price table refused");
    }

    private static JsonElement Parse(string json)=>JsonDocument.Parse(json).RootElement.Clone();
    private static bool Throws(Action action){try{action();return false;}catch(InvalidDataException){return true;}}

    private static void RunHttp(LocalSdkServiceRules? rules,Func<HttpClient,Task> body,string? cataloguePath=null)
    {
        var builder=WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(o=>o.Listen(IPAddress.Loopback,0));
        var app=builder.Build();
        LocalSdkSideServices.Map(app,rules,cataloguePath);
        app.StartAsync().GetAwaiter().GetResult();
        try
        {
            var address=app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            using var client=new HttpClient{BaseAddress=new Uri(address)};
            body(client).GetAwaiter().GetResult();
        }
        finally{app.StopAsync().GetAwaiter().GetResult();((IDisposable)app).Dispose();}
    }

    private static async Task<(int Status,string? Type,string Body)> Send(HttpClient client,HttpMethod method,string host,string path,string? content=null)
    {
        using var request=new HttpRequestMessage(method,path);
        request.Headers.Host=host;
        if(content is not null)request.Content=new StringContent(content);
        using var response=await client.SendAsync(request);
        return ((int)response.StatusCode,response.Content.Headers.ContentType?.MediaType,await response.Content.ReadAsStringAsync());
    }
}
