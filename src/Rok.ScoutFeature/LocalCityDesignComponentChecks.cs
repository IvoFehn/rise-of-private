using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Npgsql;

// Component checks for local-city-design-v1 (docs/local-rules/city-design-community.md) on an owned disposable rok_dgwt_* clone,
// characters 1 (uploader A) and 2 (viewer B), scripts/Test-LocalCityDesign.ps1. Every request/reply goes through the original
// protocol schema and is read like the client callbacks (CityBuildEditor protos 3/4/85/94/81/77, ShareCityMgr protos 5/3,
// CityBuildEditor proto 92). No client, no game socket. Writes only the local_city_design_* tables and (through the layout share
// 2156 of local-share-v1) local_share_snapshots of the clone; every write goes through the stores.
public static class LocalCityDesignComponentChecks
{
    private const string ProtectedParent="rok_dgwt_7ef75904134f4c14a5c74f689ded7ef3";
    private static int _passed;
    private static void Check(bool ok,string name)
    {
        if(!ok)throw new InvalidOperationException("CITY_DESIGN_CHECK_FAILED "+name);
        _passed++;Console.WriteLine("CITY_DESIGN_CHECK_OK "+name);
    }
    private sealed record Decoded(string Name,IReadOnlyDictionary<string,object?> Fields);
    private static JsonElement Parse(string json)=>JsonDocument.Parse(json).RootElement.Clone();
    private static bool Throws(Action action){try{action();return false;}catch(InvalidDataException){return true;}}

    // local-forum-sdk-v1 over real HTTP: the endpoints of LocalForumSdk.Map on a loopback Kestrel listener (plain HTTP, ephemeral port;
    // the game host serves the same routes over its HTTPS profile ports). Host headers as the client sends them.
    private static void ForumHttpChecks(string keyA,string layoutJson,byte[] jpeg,string boundary,
        Func<VersionedProtocolAdapter.GatewayFrame,long,LocalCityDesignService.Outcome> reply,
        Func<string,Dictionary<string,object?>,VersionedProtocolAdapter.GatewayFrame> req,Func<byte[]?,Decoded> one,
        Func<Decoded,IReadOnlyList<IReadOnlyDictionary<string,object?>>> results,Func<string,long,Decoded> search)
    {
        var builder=WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(o=>o.Listen(System.Net.IPAddress.Loopback,0));
        var web=builder.Build();
        LocalForumSdk.Map(web,"{}");
        LocalForumSdk.CoverBase="https://127.0.0.1";
        web.StartAsync().GetAwaiter().GetResult();
        try
        {
            var address=web.Services.GetRequiredService<Microsoft.AspNetCore.Hosting.Server.IServer>().Features
                .Get<Microsoft.AspNetCore.Hosting.Server.Features.IServerAddressesFeature>()!.Addresses.Single();
            var port=new Uri(address).Port;
            using var http=new HttpClient{BaseAddress=new Uri(address)};
            HttpResponseMessage Send(HttpMethod method,string path,string host,HttpContent? content=null)
            {
                var message=new HttpRequestMessage(method,path){Content=content};
                message.Headers.Host=host;
                return http.Send(message);
            }
            string Text(HttpResponseMessage r)=>r.Content.ReadAsStringAsync().GetAwaiter().GetResult();
            var config=Send(HttpMethod.Get,LocalForumSdk.ConfigPath+"?env_id=local-forum&role_id=1000001","confapiv2-global.lilithgame.com");
            Check(config.StatusCode==System.Net.HttpStatusCode.OK && JsonNode.Parse(Text(config))!["url"]!.GetValue<string>()=="https://127.0.0.1:"+port+"/local-forum","forum-http-config-any-host");
            var badge=Send(HttpMethod.Post,LocalForumSdk.NotificationsPath,"127.0.0.1",new StringContent("{\"access_type\":0}"));
            Check(badge.StatusCode==System.Net.HttpStatusCode.OK && Text(badge)==LocalForumSdk.BadgeBody,"forum-http-badge-post");
            Check(Text(Send(HttpMethod.Post,LocalForumSdk.QuickLoginPath,"127.0.0.1",new StringContent("{}")))==LocalForumSdk.SuccessBody,"forum-http-badge-clear");
            Check(Send(HttpMethod.Get,LocalForumSdk.UploadUrlPath+"?uid=1000001&file=http_1334x750.jpg","app.lilithgame.com").StatusCode==System.Net.HttpStatusCode.NotFound,"forum-http-upload-url-without-8311-404");
            _=one(reply(req("ApiCityDesignCommunityShareReq",new Dictionary<string,object?>{["Index"]=2,["Data"]=Encoding.UTF8.GetBytes(layoutJson)}),1).Reply);
            var urlAnswer=Send(HttpMethod.Get,LocalForumSdk.UploadUrlPath+"?app_id=2104267&app_uid=1&uid=1000001&production=IM&file=http_1334x750.jpg","app.lilithgame.com");
            var data=JsonNode.Parse(Text(urlAnswer))!["data"]!;
            var oss=data["url"]!.GetValue<string>();
            Check(urlAnswer.StatusCode==System.Net.HttpStatusCode.OK && oss.StartsWith("https://127.0.0.1:"+port+"/local-forum/oss/",StringComparison.Ordinal) &&
                  data["cdn"]!.GetValue<string>().EndsWith("/http_1334x750.jpg",StringComparison.Ordinal),"forum-http-upload-url");
            var multipart=new StringBuilder();var index=0;
            foreach(var field in data["fields"]!.AsObject())
                multipart.Append((++index==1?"":"\r\n")+"--"+boundary+"\r\nContent-Disposition: form-data; name=\""+field.Key+"\"\r\n\r\n"+field.Value!.GetValue<string>());
            multipart.Append("\r\n--"+boundary+"\r\nContent-Disposition: form-data; name=\"file\"; filename=\"http_1334x750.jpg\"\r\nContent-Type: image/jpeg\r\n\r\n");
            var body=new ByteArrayContent(Encoding.ASCII.GetBytes(multipart.ToString()).Concat(jpeg).Concat(Encoding.ASCII.GetBytes("\r\n--"+boundary+"--")).ToArray());
            body.Headers.TryAddWithoutValidation("Content-Type","multipart/form-data; boundary="+boundary);
            var posted=Send(HttpMethod.Post,new Uri(oss).PathAndQuery,"127.0.0.1",body);
            Check(posted.StatusCode==System.Net.HttpStatusCode.NoContent,"forum-http-oss-multipart-post-204");
            var cover=results(search(keyA,2))[0]["CoverUrl"] as string??"";
            var image=Send(HttpMethod.Get,new Uri(cover).PathAndQuery,"127.0.0.1");
            Check(image.StatusCode==System.Net.HttpStatusCode.OK && image.Content.Headers.ContentType?.MediaType=="image/jpeg" &&
                  image.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult().SequenceEqual(jpeg),"forum-http-tile-cover-image");
            Check(Send(HttpMethod.Get,"/local-forum/cover/000000000000-1.jpg","127.0.0.1").StatusCode==System.Net.HttpStatusCode.NotFound,"forum-http-unknown-cover-404");
            // local-forum-sdk-v2: the same listener as the plain-HTTP forum port (ForumUrlGetV2 page: <base>/new-post-user?origin=oneLink&
            // ext_info=<base64 JSON of LilithForumSDKHandler proto 27, not URL-encoded>&<signed query>&env_id=...; ForumUrlGet: <base>/origin?...).
            LocalForumSdk.HttpPort=port;
            try
            {
                var ext=Convert.ToBase64String(Encoding.UTF8.GetBytes("{\"share_content\":\"Sieh dir diesen neuen Entwurf an!\",\"share_images\":[\""+cover+"\"],"+
                    "\"share_tags\":\"Cityscape\",\"share_type\":2,\"share_title\":\"Entwurf von A\",\"product_id\":\""+keyA+"\",\"gameInfo\":\"{\\\"referrer\\\":\\\"CityBuilding\\\"}\"}"));
                Check(JsonNode.Parse(LocalForumSdk.ConfigBody(LocalForumSdk.ForumUrl(14443)))!["url"]!.GetValue<string>()=="http://127.0.0.1:"+port+"/local-forum","forum-v2-config-url-plain-http");
                var page=Send(HttpMethod.Get,"/local-forum/new-post-user?origin=oneLink&ext_info="+ext+"&app_id=2104267&sign=x&env_id=local-forum","127.0.0.1");
                var html=Text(page);
                Check(page.StatusCode==System.Net.HttpStatusCode.OK && page.Content.Headers.ContentType?.MediaType=="text/html" && html.Contains("Stadtentwurf hochgeladen",StringComparison.Ordinal) &&
                      html.Contains(keyA,StringComparison.Ordinal) && html.Contains("/local-forum/cover/"+keyA+"-",StringComparison.Ordinal),"forum-v2-new-post-page-shows-uploaded-layout");
                var home=Send(HttpMethod.Get,"/local-forum/origin?app_id=2104267&sign=x&env_id=local-forum","127.0.0.1");
                Check(home.StatusCode==System.Net.HttpStatusCode.OK && Text(home) is var homeHtml && homeHtml.Contains("Stadtentw&uuml;rfe der Community",StringComparison.Ordinal) &&
                      homeHtml.Contains(keyA,StringComparison.Ordinal),"forum-v2-community-home-lists-layouts");
                Check(Send(HttpMethod.Get,"/local-forum/notification?x=1","127.0.0.1").StatusCode==System.Net.HttpStatusCode.OK,"forum-v2-notification-page");
                Check(Send(HttpMethod.Get,LocalForumSdk.ConfigPath,"127.0.0.1").StatusCode==System.Net.HttpStatusCode.NotFound &&
                      Send(HttpMethod.Get,"/get/urls","127.0.0.1").StatusCode==System.Net.HttpStatusCode.NotFound,"forum-v2-plain-port-serves-only-local-forum");
            }
            finally{LocalForumSdk.HttpPort=0;}
        }
        finally{web.StopAsync().GetAwaiter().GetResult();((IDisposable)web).Dispose();}
    }

    public static void Run(string cloneReceipt,string schemaPath)
    {
        var connection=Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION")??throw new InvalidDataException("Explicit clone connection required");
        var cfg=new NpgsqlConnectionStringBuilder(connection);
        using(var receipt=JsonDocument.Parse(File.ReadAllBytes(cloneReceipt)))
        {
            var r=receipt.RootElement;
            if(r.GetProperty("purpose").GetString()!="native-feature" || cfg.Database!=r.GetProperty("database").GetString() ||
               cfg.Database==ProtectedParent || cfg.Host!="127.0.0.1" || !System.Text.RegularExpressions.Regex.IsMatch(cfg.Database??"","^rok_dgwt_[a-f0-9]{32}$"))
                throw new InvalidDataException("Matching owned disposable clone required");
        }

        // A: configuration.
        const string Good="{\"cityDesignCommunity\":{\"enabled\":true,\"revision\":\"local-city-design-v1\",\"documentation\":\"d\",\"publishLayoutShares\":true,\"maxLayoutBytes\":65536,\"maxResults\":50,\"recommendCount\":5}}";
        Check(LocalCityDesignSettings.Parse(Parse(Good)) is {Revision:"local-city-design-v1",PublishLayoutShares:true,MaxLayoutBytes:65536,MaxResults:50,RecommendCount:5},"config-loads-enabled");
        Check(LocalCityDesignSettings.Parse(Parse("{}")) is null,"config-absent-off");
        Check(LocalCityDesignSettings.Parse(Parse(Good.Replace("\"enabled\":true","\"enabled\":false"))) is null,"config-disabled-off");
        Check(Throws(()=>LocalCityDesignSettings.Parse(Parse(Good.Replace("local-city-design-v1","local-city-design-v9")))),"config-bad-revision-refused");
        Check(Throws(()=>LocalCityDesignSettings.Parse(Parse(Good.Replace("\"maxResults\"","\"forumUrl\":\"x\",\"maxResults\"")))),"config-unknown-key-refused");
        Check(Throws(()=>LocalCityDesignSettings.Parse(Parse(Good.Replace("\"recommendCount\":5","\"recommendCount\":9")))),"config-recommend-count-above-client-tiles-refused");
        Check(Throws(()=>LocalCityDesignSettings.Parse(Parse(Good.Replace("65536","100")))),"config-tiny-layout-limit-refused");
        // The checked rules file (ROK_LOCAL_GAME_RULES: shipped config or a derived test-env rules file) must load the section.
        Check(LocalCityDesignSettings.Current is {Revision:"local-city-design-v1",PublishLayoutShares:true},"rules-file-section-loads");
        LocalCityDesignService.Settings=LocalCityDesignSettings.Parse(Parse(Good));

        // B: store on the clone.
        var protocol=new VersionedProtocolAdapter(schemaPath);
        var clock=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var store=new LocalCityDesignStore(connection,()=>clock);
        LocalCityDesignService.Current=store;
        using var db=new NpgsqlConnection(connection);db.Open();
        object? Sql(string sql,params object[] args){using var c=new NpgsqlCommand(sql,db);foreach(var a in args)c.Parameters.Add(new NpgsqlParameter{Value=a});var v=c.ExecuteScalar();return v is DBNull?null:v;}
        Check(Sql("SELECT to_regclass('local_city_designs') IS NOT NULL AND to_regclass('local_city_design_actions') IS NOT NULL AND to_regclass('local_city_design_slots') IS NOT NULL AND to_regclass('local_city_design_players') IS NOT NULL") is true,"schema-tables-created");
        _=new LocalCityDesignStore(connection);
        Check(true,"schema-idempotent-second-store");
        var keys=Enumerable.Range(0,64).Select(_=>LocalCityDesignStore.NewKey()).ToArray();
        Check(keys.All(LocalCityDesignStore.ValidKey) && keys.Distinct().Count()==64,"keys-random-12-hex");
        Check(!LocalCityDesignStore.ValidKey("") && !LocalCityDesignStore.ValidKey(null) && !LocalCityDesignStore.ValidKey("1001") && !LocalCityDesignStore.ValidKey(keys[0].ToUpperInvariant()),"invalid-keys-refused");
        var nameA=Sql("SELECT name FROM characters WHERE id=1") as string??"";
        var nameB=Sql("SELECT name FROM characters WHERE id=2") as string??"";
        Check(nameA.Length>0 && nameB.Length>0 && nameA!=nameB,"fixture-two-named-characters ("+nameA+", "+nameB+")");

        VersionedProtocolAdapter.GatewayFrame Req(string api,Dictionary<string,object?> fields)
        {
            var bytes=protocol.Frame(api,fields);
            if(!protocol.TryDecodeFrame(bytes,out var frame,out _) || frame is null)throw new InvalidDataException("Request did not round-trip");
            return frame with{Fields=frame.Fields??new Dictionary<string,object?>()};
        }
        Decoded One(byte[]? bytes)
        {
            if(bytes is null)throw new InvalidDataException("Expected a reply");
            if(!protocol.TryDecodeFrame(bytes,out var frame,out var used) || frame is null || used!=bytes.Length)throw new InvalidDataException("Expected exactly one frame");
            return new(frame.ApiName??"",frame.Fields??new Dictionary<string,object?>());
        }
        bool CommCode(Decoded d,int api,int code)=>d.Name=="ApiCommAck" && Convert.ToInt32(d.Fields["Api"])==api && Convert.ToInt32(d.Fields["Code"])==code;
        var log=new List<string>();
        LocalCityDesignService.Outcome Reply(VersionedProtocolAdapter.GatewayFrame f,long character)=>LocalCityDesignService.Reply(protocol,f,character,log.Add);
        IReadOnlyList<IReadOnlyDictionary<string,object?>> Results(Decoded d)=>d.Fields.GetValueOrDefault("Results") is System.Collections.IList l?l.Cast<IReadOnlyDictionary<string,object?>>().ToArray():[];
        Decoded Search(string keyword,long character)=>One(Reply(Req("ApiCityDesignSearchReq",new(){["Keyword"]=keyword}),character).Reply);

        // C: empty store -> empty lists (unchanged from local-profile-rest-v1).
        Check(Search("",2) is {Name:"ApiCityDesignSearchAck"} s0 && Results(s0).Count==0,"8319-empty-store-empty-recommendations");

        // D: upload 8311 (CityBuildEditor proto 72 JSON) -> Key; 8335 stores the slot key (proto 85/0 -> SaveProductToLayout).
        var layoutJson="{\"Buildings\":[{\"Id\":\"local-town-center\",\"Type\":1,\"Pos\":{\"X\":-4,\"Y\":-4}},{\"Id\":\"35\",\"Type\":7,\"Pos\":{\"X\":6,\"Y\":-3}},{\"Id\":\"36\",\"Type\":9,\"Pos\":{\"X\":2,\"Y\":8}}],"+
            "\"Civilization\":1,\"Level\":10,\"PlayerId\":1000001,\"ServerId\":1,\"PlayerAbbr\":\"\",\"Name\":\""+nameA+"\",\"SkinId\":0,\"Trainings\":[{\"Type\":1,\"Tier\":1,\"TypeId\":101}]}";
        var up=One(Reply(Req("ApiCityDesignCommunityShareReq",new(){["Index"]=2,["Data"]=Encoding.UTF8.GetBytes(layoutJson)}),1).Reply);
        Check(up.Name=="ApiCityDesignCommunityShareAck" && up.Fields.GetValueOrDefault("Key") is string k1 && LocalCityDesignStore.ValidKey(k1),"8311-upload-ack-carries-key");
        var keyA=(string)up.Fields["Key"]!;
        Check(Sql("SELECT uploader_id||':'||slot||':'||source||':'||title||':'||building_count||':'||revision FROM local_city_designs WHERE design_key=$1",keyA) as string==
              "1:2:community:"+nameA+" #2:3:local-city-design-v1","8311-row-uploader-slot-title-buildings");
        Check(CommCode(One(Reply(Req("ApiCityDesignSetSlotInfoReq",new(){["Slot"]=2,["Key"]=keyA}),1).Reply),8335,LocalCityDesignService.Ok),"8335-slot-key-commack-ok");
        var slotInfo=One(Reply(Req("ApiCityDesignGetSlotInfoReq",new(){["Slots"]=new object[]{1,2,3,4,5,6}}),1).Reply);
        Check(slotInfo.Name=="ApiCityDesignGetSlotInfoAck" && slotInfo.Fields["Slots"] is System.Collections.IList sl && sl.Count==1 &&
              sl.Cast<IReadOnlyDictionary<string,object?>>().Single() is var si && Convert.ToInt32(si["Slot"])==2 && si["Key"] as string==keyA,"8333-slot-info-returns-key");
        Check(One(Reply(Req("ApiCityDesignGetSlotInfoReq",new(){["Slots"]=new object[]{1,2}}),2).Reply) is var sib && (sib.Fields.GetValueOrDefault("Slots") is not System.Collections.IList l2 || l2.Count==0),"8333-other-player-own-slots-only");
        Check(CommCode(One(Reply(Req("ApiCityDesignSetSlotInfoReq",new(){["Slot"]=2,["Key"]="../x"}),1).Reply),8335,LocalCityDesignService.BadParam),"8335-bad-key-refused");
        Check(CommCode(One(Reply(Req("ApiCityDesignSetSlotInfoReq",new(){["Slot"]=3,["Key"]=""}),1).Reply),8335,LocalCityDesignService.Ok) && store.Slots(1).Count==1,"8335-empty-key-clears-slot");
        Check(CommCode(One(Reply(Req("ApiCityDesignCommunityShareReq",new(){["Index"]=1,["Data"]=Encoding.UTF8.GetBytes("not json")}),1).Reply),8311,LocalCityDesignService.BadParam),"8311-non-json-refused");
        Check(CommCode(One(Reply(Req("ApiCityDesignCommunityShareReq",new(){["Index"]=1,["Data"]=Encoding.UTF8.GetBytes("{\"Level\":1}")}),1).Reply),8311,LocalCityDesignService.BadParam),"8311-without-buildings-refused");
        Check(CommCode(One(Reply(Req("ApiCityDesignCommunityShareReq",new(){["Index"]=1,["Data"]=new byte[70_000]}),1).Reply),8311,LocalCityDesignService.BadParam),"8311-oversized-refused");
        Check(CommCode(One(Reply(Req("ApiCityDesignCommunityShareReq",new(){["Index"]=0,["Data"]=Encoding.UTF8.GetBytes(layoutJson)}),1).Reply),8311,LocalCityDesignService.BadParam),"8311-slot-0-refused");
        var again=One(Reply(Req("ApiCityDesignCommunityShareReq",new(){["Index"]=2,["Data"]=Encoding.UTF8.GetBytes(layoutJson.Replace("\"X\":6","\"X\":7"))}),1).Reply);
        Check(again.Fields["Key"] as string==keyA && Convert.ToInt64(Sql("SELECT count(*) FROM local_city_designs WHERE uploader_id=1"))==1,"8311-same-slot-replaces-and-keeps-key");

        // E: search by B (CityBuildEditor protos 3/4 -> EVENT_CITYSPACE_SEARCH; tiles UIObjectCityEditorChoice proto 9).
        var rec=Search("",2);
        Check(Results(rec).Count==1 && Results(rec)[0]["Key"] as string==keyA,"8319-recommendations-show-a-upload");
        var tile=Results(rec)[0];
        Check(Convert.ToInt64(tile["Uploader"])==1_000_001L && tile["Title"] as string==nameA+" #2" && tile["Name"] as string==nameA &&
              (tile.GetValueOrDefault("IsPreset") is null or false) && Convert.ToInt64(tile.GetValueOrDefault("PostId")??0L)==0 && (tile.GetValueOrDefault("CoverUrl") as string??"")=="","8319-tile-fields");
        Check(Results(Search(nameA,2)).Select(t=>t["Key"] as string).SequenceEqual(new[]{keyA}),"8319-keyword-uploader-name-finds");
        Check(Results(Search(nameA.ToUpperInvariant().Substring(0,Math.Min(3,nameA.Length)),2)).Any(t=>t["Key"] as string==keyA),"8319-keyword-case-insensitive-substring");
        Check(Results(Search(keyA,2)).Select(t=>t["Key"] as string).SequenceEqual(new[]{keyA}),"8319-keyword-key-finds");
        Check(Results(Search("1000001",2)).Any(t=>t["Key"] as string==keyA),"8319-keyword-player-id-finds");
        Check(Results(Search("zz-no-such-layout-zz",2)).Count==0,"8319-keyword-no-match-empty");

        // F: detail 8313 (ShareCityMgr proto 5) decoded like DecodeBuildingData (proto 3).
        var detail=One(Reply(Req("ApiCityDesignGetDetailReq",new(){["Key"]=keyA}),2).Reply);
        Check(detail.Name=="ApiCityDesignGetDetailAck" && detail.Fields["Key"] as string==keyA && Convert.ToInt64(detail.Fields["Uploader"])==1_000_001L,"8313-typed-detail-ack");
        var data=JsonNode.Parse((byte[])detail.Fields["Data"]!)!.AsObject();
        Check(((JsonArray)data["Buildings"]!).Count==3 && data["Buildings"]![1]!["Pos"]!["X"]!.GetValue<int>()==7 && data["PlayerId"]!.GetValue<long>()==1_000_001L &&
              data["Civilization"]!.GetValue<int>()==1 && data["Level"]!.GetValue<int>()==10 && data["Trainings"]![0]!["TypeId"]!.GetValue<int>()==101,"8313-data-decodes-like-client");
        Check(Convert.ToInt32(detail.Fields.GetValueOrDefault("Era")??0)==0 && (detail.Fields.GetValueOrDefault("IsPreset") is null or false) && detail.Fields["Title"] as string==nameA+" #2","8313-era-0-not-preset-title");
        Check(CommCode(One(Reply(Req("ApiCityDesignGetDetailReq",new(){["Key"]=keys[5]}),2).Reply),8313,LocalCityDesignService.NotFound),"8313-unknown-key-not-found");
        Check(CommCode(One(Reply(Req("ApiCityDesignGetDetailReq",new(){["Key"]="1001"}),2).Reply),8313,LocalCityDesignService.NotFound),"8313-preset-id-not-found");

        // G: apply/copy 8315 (no reply) -> heat + uploader interactions + 8316 for A; claim 8317; login notice.
        var copy=Reply(Req("ApiCityDesignActionReq",new(){["Key"]=keyA,["Action"]=LocalCityDesignService.ActionCopy}),2);
        Check(copy.Reply is null && copy.NotifyCharacter==1 && copy.Notification is { } ntf && One(ntf) is {Name:"ApiCityDesignInteractionNtf"} n1 && Convert.ToInt64(n1.Fields["Count"])==1,"8315-copy-no-reply-ntf-to-uploader-count-1");
        Check(Convert.ToInt64(Results(Search(keyA,2))[0]["Heat"])==1,"8315-copy-raises-heat");
        var own=Reply(Req("ApiCityDesignActionReq",new(){["Key"]=keyA,["Action"]=LocalCityDesignService.ActionCopy}),1);
        Check(own.Reply is null && own.Notification is null && Convert.ToInt64(Results(Search(keyA,2))[0]["Heat"])==1,"8315-own-copy-no-heat-no-ntf");
        var share=Reply(Req("ApiCityDesignActionReq",new(){["Key"]=keyA,["Action"]=LocalCityDesignService.ActionShare}),2);
        Check(share.Reply is null && share.Notification is null && Convert.ToInt64(Results(Search(keyA,2))[0]["Heat"])==2 && store.Interactions(1)==1,"8315-share-raises-heat-only");
        Check(Reply(Req("ApiCityDesignActionReq",new(){["Key"]=keys[6],["Action"]=1}),2) is {Reply:null,Notification:null},"8315-unknown-key-ignored");
        var popular=One(Reply(Req("ApiCityDesignGetDetailReq",new(){["Key"]=keyA}),2).Reply);
        Check(Convert.ToInt64(popular.Fields["Popularity"])==2 && Convert.ToInt64(popular.Fields["DailyPop"])==2 && Convert.ToInt64(popular.Fields["WeeklyPop"])==2,"8313-popularity-counts");
        Check(LocalCityDesignService.LoginNtf(protocol,1) is { } ln && Convert.ToInt64(One(ln).Fields["Count"])==1 && LocalCityDesignService.LoginNtf(protocol,2) is null,"login-ntf-only-with-interactions");
        Check(Reply(Req("ApiCityDesignInteractionClaimReq",new(){["PlayerId"]=1_000_001L}),1).Reply is null && store.Interactions(1)==0 && LocalCityDesignService.LoginNtf(protocol,1) is null,"8317-claim-resets-no-reply");

        // H: 240 active layout slot.
        Check(CommCode(One(Reply(Req("ApiSetLayoutSlotReq",new(){["Slot"]=3}),2).Reply),240,LocalCityDesignService.Ok) && store.EnabledSlot(2)==3,"240-active-slot-stored-commack-ok");
        Check(CommCode(One(Reply(Req("ApiSetLayoutSlotReq",new(){["Slot"]=99}),2).Reply),240,LocalCityDesignService.BadParam),"240-bad-slot-refused");

        // I: publishLayoutShares: the editor's layout share 2156 (local-share-v1) publishes B's slot as well.
        var shareStore=new LocalShareStore(connection);
        LocalShareService.Current=shareStore;LocalShareService.BaseUrl="https://127.0.0.1";
        LocalShareService.Settings=LocalShareSettings.Parse(Parse("{\"shareService\":{\"enabled\":true,\"revision\":\"local-share-v1\",\"documentation\":\"d\",\"baseUrl\":\"\",\"maxLayoutBytes\":65536}}"));
        var shareJson=layoutJson.Replace("1000001","1000002").Replace("\"Name\":\""+nameA+"\"","\"Name\":\""+nameB+"\"");
        var shared=One(LocalShareService.Reply(protocol,Req("ApiSharePlayerDefinedCastleReq",new(){["GsId"]=1,["PlayerId"]=1_000_002L,["Data"]=Encoding.UTF8.GetBytes(shareJson),["Index"]=4,["Overwrite"]=false}),2,
            _=>null,_=>null,log.Add));
        Check(shared.Fields.GetValueOrDefault("Url") is string url && url.StartsWith("https://127.0.0.1/local-share/city/",StringComparison.Ordinal),"2156-share-still-answers-url");
        var keyB=Sql("SELECT design_key FROM local_city_designs WHERE uploader_id=2 AND slot=4 AND source='chat-share'") as string;
        Check(LocalCityDesignStore.ValidKey(keyB),"2156-layout-share-publishes-slot");
        Check(Results(Search(nameB,1)).Select(t=>t["Key"] as string).SequenceEqual(new[]{keyB}),"8319-a-finds-b-shared-layout");
        Check(Results(Search("",1)).Count==2 && Results(Search("",1))[0]["Key"] as string==keyA,"8319-recommendations-ordered-by-heat");
        LocalCityDesignService.Settings=LocalCityDesignSettings.Parse(Parse(Good.Replace("\"publishLayoutShares\":true","\"publishLayoutShares\":false")));
        _=LocalShareService.Reply(protocol,Req("ApiSharePlayerDefinedCastleReq",new(){["GsId"]=1,["PlayerId"]=1_000_002L,["Data"]=Encoding.UTF8.GetBytes(shareJson),["Index"]=5,["Overwrite"]=false}),2,_=>null,_=>null,log.Add);
        Check(Convert.ToInt64(Sql("SELECT count(*) FROM local_city_designs WHERE uploader_id=2 AND slot=5"))==0,"2156-without-publish-switch-not-published");
        LocalCityDesignService.Settings=LocalCityDesignSettings.Parse(Parse(Good.Replace("\"recommendCount\":5","\"recommendCount\":1")));
        Check(Results(Search("",1)).Count==1,"8319-recommend-count-limits-empty-keyword");
        LocalCityDesignService.Settings=LocalCityDesignSettings.Parse(Parse(Good));
        LocalShareService.Current=null;

        // K: local-forum-sdk-v1 (test switch enableForumUpload): LoginAck.CommunityEnv, forum config/badge bodies as limpc.dll reads
        // them, the LIM upload URL / OSS multipart POST exactly as LGIMHelperMisc proto 2/3 and LimHelperMiscLua protos 19/21/23/24 do
        // it, cover storage and the CoverUrl of the tiles for B (UIObjectCityEditorChoice proto 9: AvatarStringIsUrl -> SetUrlSprite).
        Check(Sql("SELECT to_regclass('local_city_design_covers') IS NOT NULL") is true,"forum-cover-table-created");
        Check(LocalCityDesignSettings.Parse(Parse(Good)) is {EnableForumUpload:false},"forum-switch-default-off");
        var forumGood=Good.Replace("\"recommendCount\":5","\"recommendCount\":5,\"enableForumUpload\":true");
        Check(LocalCityDesignSettings.Parse(Parse(forumGood)) is {EnableForumUpload:true,PublishLayoutShares:true},"forum-switch-loads");
        LocalForumSdk.Reset();LocalForumSdk.CoverBase="https://127.0.0.1";
        var loginAck=protocol.Frame("ApiLoginAck",new Dictionary<string,object?>{["PlayerId"]=1_000_001L,["ServerId"]=1,["AllianceId"]=0L,["Name"]="A",
            ["Avatar"]="1",["ChatEnv"]="{}",["CommunityEnv"]="",["ChatToken"]="",["ChatBiz"]="",["Civilization"]=1,["RegionId"]=1});
        var forumWire=new LocalForumSdkWire(protocol,log.Add);
        Check(forumWire.Prepare(loginAck).AsSpan().SequenceEqual(loginAck) && (Results(Search(keyA,2))[0]["CoverUrl"] as string??"")=="","forum-off-login-ack-and-tiles-unchanged");
        LocalCityDesignService.Settings=LocalCityDesignSettings.Parse(Parse(forumGood));
        Check(One(forumWire.Prepare(loginAck)) is {Name:"ApiLoginAck"} patched && patched.Fields["CommunityEnv"] as string==LocalForumSdk.CommunityEnv &&
              Convert.ToInt64(patched.Fields["PlayerId"])==1_000_001L && patched.Fields["ChatEnv"] as string=="{}","forum-on-login-ack-community-env-set");
        var cfgBody=JsonNode.Parse(LocalForumSdk.ConfigBody(LocalForumSdk.Base(14443)))!.AsObject();
        Check(cfgBody["url"]!.GetValue<string>()=="https://127.0.0.1:14443/local-forum" && cfgBody["access_type"]!.GetValue<int>()==0 &&
              cfgBody["game_server"]!.GetValue<string>()=="" && cfgBody["env_id"] is null && cfgBody["role_id"] is null,"forum-config-body-keys-and-types-for-limpc");
        Check(LocalForumSdk.Base(443)=="https://127.0.0.1/local-forum","forum-base-without-default-port");
        var badgeBody=JsonNode.Parse(LocalForumSdk.BadgeBody)!;
        Check(badgeBody["result"]!.GetValue<bool>() && badgeBody["code"]!.GetValue<int>()==0 && badgeBody["data"]!["count"]!.GetValue<int>()==0 &&
              JsonNode.Parse(LocalForumSdk.SuccessBody)!["data"]!["success"]!.GetValue<bool>(),"forum-badge-and-clear-bodies");
        const string file="cityspace_1334x750.jpg";
        var query=new Dictionary<string,string>{["app_id"]="2104267",["app_uid"]="1",["region"]="global-g",["env"]="p",["uid"]="1000001",["production"]="IM",["file"]=file};
        Check(LocalForumSdk.IssueUploadUrl(query,LocalForumSdk.Base(14443),clock).Status==404,"forum-upload-url-without-8311-refused");
        var forumUp=One(Reply(Req("ApiCityDesignCommunityShareReq",new(){["Index"]=2,["Data"]=Encoding.UTF8.GetBytes(layoutJson)}),1).Reply);
        Check(forumUp.Fields["Key"] as string==keyA && log.Any(m=>m.StartsWith("Forum upload pending: key "+keyA+" of character 1",StringComparison.Ordinal)),"forum-8311-notes-pending-upload");
        Check(LocalForumSdk.IssueUploadUrl(new Dictionary<string,string>(query){["uid"]="1000002"},LocalForumSdk.Base(14444),clock).Status==404,"forum-upload-url-other-player-refused");
        Check(LocalForumSdk.IssueUploadUrl(new Dictionary<string,string>(query){["file"]="../x.jpg"},LocalForumSdk.Base(14443),clock).Status==400,"forum-upload-url-bad-file-name-refused");
        var issued=LocalForumSdk.IssueUploadUrl(query,LocalForumSdk.Base(14443),clock);
        var issuedData=JsonNode.Parse(issued.Body)!["data"]!;
        var ossUrl=issuedData["url"]!.GetValue<string>();var cdn=issuedData["cdn"]!.GetValue<string>();
        // LGIMHelperMisc proto 3: data.fields with OSSAccessKeyId -> isLilith; LimHelperMiscLua proto 19: last '/' part of the cdn = file.
        Check(issued.Status==200 && issuedData["fields"]!["OSSAccessKeyId"] is not null && cdn.Split('/')[^1]==file &&
              ossUrl.StartsWith("https://127.0.0.1:14443/local-forum/oss/",StringComparison.Ordinal),"forum-upload-url-answer-like-lilith-oss");
        Check(LocalForumSdk.IssueUploadUrl(query,LocalForumSdk.Base(14443),clock).Status==404,"forum-upload-url-once-per-8311");
        const string boundary="------------------------limmultipartboundry"; // LimHelperLua.HttpMultipartBoundary
        var multipart=new StringBuilder();var partIndex=0;
        foreach(var field in issuedData["fields"]!.AsObject()) // LimHelperMiscLua proto 10 (first part without the leading CRLF)
            multipart.Append(++partIndex==1?"--"+boundary+"\r\nContent-Disposition: form-data; name=\""+field.Key+"\"\r\n\r\n"+field.Value!.GetValue<string>():
                "\r\n--"+boundary+"\r\nContent-Disposition: form-data; name=\""+field.Key+"\"\r\n\r\n"+field.Value!.GetValue<string>());
        multipart.Append("\r\n--"+boundary+"\r\nContent-Disposition: form-data; name=\"file\"; filename=\""+file+"\"\r\nContent-Type: image/jpeg\r\n\r\n"); // proto 11
        var jpeg=new byte[]{0xFF,0xD8,0xFF,0xE0,0x00,0x10,(byte)'J',(byte)'F',(byte)'I',(byte)'F',0x00,0x0D,0x0A,0x2D,0x2D,0x01,0x02,0xFF,0xD9};
        var postBody=Encoding.ASCII.GetBytes(multipart.ToString()).Concat(jpeg).Concat(Encoding.ASCII.GetBytes("\r\n--"+boundary+"--")).ToArray(); // proto 12
        var parsedPost=LocalForumSdk.ReadMultipart("multipart/form-data; boundary="+boundary,new MemoryStream(postBody)).GetAwaiter().GetResult();
        Check(parsedPost.File is { } postedFile && postedFile.SequenceEqual(jpeg) && parsedPost.FileName==file && parsedPost.Fields.GetValueOrDefault("OSSAccessKeyId")=="local","forum-multipart-like-lua-parsed");
        var token=ossUrl.Split('/')[^1];
        Check(LocalForumSdk.StoreUpload(token,file,Encoding.ASCII.GetBytes("not an image"),clock).Status==400,"forum-image-non-image-refused");
        Check(LocalForumSdk.StoreUpload(new string('0',32),file,jpeg,clock).Status==404,"forum-image-unknown-token-refused");
        var storedImage=LocalForumSdk.StoreUpload(token,parsedPost.FileName,parsedPost.File,clock);
        Check(storedImage.Status==204 && Sql("SELECT length(image)||':'||content_type||':'||uploader_id||':'||file_name FROM local_city_design_covers WHERE design_key=$1",keyA) as string==
              jpeg.Length+":image/jpeg:1:"+file,"forum-image-stored-as-cover-204");
        var coverUrl=Results(Search(keyA,2))[0]["CoverUrl"] as string??"";
        Check(System.Text.RegularExpressions.Regex.IsMatch(coverUrl,"^https://127\\.0\\.0\\.1/local-forum/cover/"+keyA+"-[0-9]+\\.jpg$"),"forum-tile-cover-url-for-b ("+coverUrl+")");
        Check(LocalForumSdk.Cover(coverUrl.Split("/local-forum/cover/")[1]) is {Image: var tileImage} && tileImage.SequenceEqual(jpeg) &&
              LocalForumSdk.Cover(token+"/"+file) is {Key: var cdnKey} && cdnKey==keyA && LocalForumSdk.Cover("../../etc") is null,"forum-cover-served-by-tile-and-cdn-path");
        Check(Results(Search(nameB,1)).All(t=>(t["CoverUrl"] as string??"")==""),"forum-no-cover-without-image-upload");
        _=One(Reply(Req("ApiCityDesignCommunityShareReq",new(){["Index"]=2,["Data"]=Encoding.UTF8.GetBytes(layoutJson)}),1).Reply);
        var noUid=LocalForumSdk.IssueUploadUrl(new Dictionary<string,string>(query.Where(p=>p.Key!="uid").ToDictionary(p=>p.Key,p=>p.Value)),LocalForumSdk.Base(14443),clock+1);
        var png=new byte[]{0x89,0x50,0x4E,0x47,0x0D,0x0A,0x1A,0x0A,0,0,0,0};
        Check(noUid.Status==200 && noUid.Log.Contains("no uid",StringComparison.Ordinal) &&
              LocalForumSdk.StoreUpload(JsonNode.Parse(noUid.Body)!["data"]!["url"]!.GetValue<string>().Split('/')[^1],"b.png",png,clock+1).Status==204 &&
              Results(Search(keyA,2))[0]["CoverUrl"] as string is { } coverUrl2 && coverUrl2!=coverUrl &&
              Sql("SELECT content_type FROM local_city_design_covers WHERE design_key=$1",keyA) as string=="image/png","forum-reupload-without-uid-replaces-cover-new-version");
        _=One(Reply(Req("ApiCityDesignCommunityShareReq",new(){["Index"]=2,["Data"]=Encoding.UTF8.GetBytes(layoutJson)}),1).Reply);
        Check(LocalForumSdk.IssueUploadUrl(query,LocalForumSdk.Base(14443),clock+LocalForumSdk.PendingWindowMs+1).Status==404,"forum-pending-upload-expires-after-10-min");
        Check(LocalForumSdk.Page("/new-post-user").Contains("Stadtentwurf hochgeladen",StringComparison.Ordinal) &&
              LocalForumSdk.ProductOf(Convert.ToBase64String(Encoding.UTF8.GetBytes("{\"product_id\":\""+keyA+"\"}")))==keyA && LocalForumSdk.ProductOf("%%")==null,"forum-local-page");
        Check(LocalCityDesignSettings.Parse(Parse(forumGood)) is {ForumHttpPort:0} &&
              LocalCityDesignSettings.Parse(Parse(forumGood.Replace("\"enableForumUpload\":true","\"enableForumUpload\":true,\"forumHttpPort\":14480"))) is {ForumHttpPort:14480} &&
              Throws(()=>LocalCityDesignSettings.Parse(Parse(forumGood.Replace("\"enableForumUpload\":true","\"enableForumUpload\":true,\"forumHttpPort\":443")))),"forum-v2-http-port-setting");
        var busy=new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback,0);busy.Start();
        var busyPort=((System.Net.IPEndPoint)busy.LocalEndpoint).Port;
        Check(LocalForumSdk.TryReserveHttpPort(LocalCityDesignSettings.Parse(Parse(forumGood.Replace("\"enableForumUpload\":true","\"enableForumUpload\":true,\"forumHttpPort\":"+busyPort))),log.Add) is null &&
              LocalForumSdk.HttpPort==0 && LocalForumSdk.ForumUrl(14443)=="https://127.0.0.1:14443/local-forum","forum-v2-busy-port-falls-back-to-https");
        busy.Stop();
        Check(LocalForumSdk.TryReserveHttpPort(LocalCityDesignSettings.Parse(Parse(forumGood.Replace("\"enableForumUpload\":true","\"enableForumUpload\":true,\"forumHttpPort\":"+busyPort))),log.Add)==busyPort &&
              LocalForumSdk.ForumUrl(14443)=="http://127.0.0.1:"+busyPort+"/local-forum","forum-v2-free-port-plain-http-base");
        LocalForumSdk.HttpPort=0;
        Check(Convert.ToInt64(Sql("SELECT count(*) FROM local_city_designs WHERE uploader_id=1"))==1,"forum-uploads-keep-one-design-per-slot");
        ForumHttpChecks(keyA,layoutJson,jpeg,boundary,Reply,Req,One,Results,Search);
        LocalCityDesignService.Settings=LocalCityDesignSettings.Parse(Parse(Good));
        Check((Results(Search(keyA,2))[0]["CoverUrl"] as string??"")=="" && forumWire.Prepare(loginAck).AsSpan().SequenceEqual(loginAck),"forum-switch-off-no-cover-url-no-env");
        LocalForumSdk.Reset();

        // J: restart persistence and switches.
        var restarted=new LocalCityDesignStore(connection);
        Check(restarted.Find(keyA) is {Uploader:1,Slot:2,Heat:2} && restarted.Find(keyB) is {Uploader:2,Slot:4} && restarted.Slots(1).GetValueOrDefault(2)==keyA && restarted.EnabledSlot(2)==3,"restart-designs-slots-persist");
        Check(restarted.Cover(keyA) is {Uploader:1,ContentType:"image/jpeg"} && restarted.Find(keyA)?.CoverMs is not null,"restart-cover-persists");
        Check(LocalCityDesignService.Apis.All(LocalCityDesignService.Handles) && !LocalCityDesignService.Handles("ApiShareCastleReq"),"switch-on-handles-eight-apis");
        Check(!LocalProfileRest.Handles("ApiCityDesignSearchReq"),"profile-rest-yields-8319");
        LocalCityDesignService.Current=null;
        Check(!LocalCityDesignService.Handles("ApiCityDesignSearchReq"),"switch-off-unchanged");
        Check(log.Any(m=>m.StartsWith("City design published: key "+keyA+" slot 2 of character 1 from an upload",StringComparison.Ordinal)) &&
              log.Any(m=>m.StartsWith("City design search by character 2: keyword \""+nameA+"\" -> 1 result(s)",StringComparison.Ordinal)) &&
              log.Any(m=>m.StartsWith("City design detail: key "+keyA+" of character 1 opened by character 2",StringComparison.Ordinal)) &&
              log.Any(m=>m.StartsWith("City design copy: key "+keyA+" of character 1 by character 2, heat 1, interactions of character 1 now 1",StringComparison.Ordinal)) &&
              log.Any(m=>m.StartsWith("City design published: key "+keyB+" slot 4 of character 2 from a layout share",StringComparison.Ordinal)),"log-lines");
        Console.WriteLine("CITY_DESIGN_CHECKS_PASSED "+_passed);
    }
}
