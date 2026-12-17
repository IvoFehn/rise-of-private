using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Npgsql;

// Component checks for local-share-v1 (docs/local-rules/share-service.md) on an owned disposable rok_dgwt_* clone, characters
// 1 (sharer A) and 2 (viewer B), scripts/Test-LocalShare.ps1. Every request/reply goes through the original protocol schema; the
// city/layout URL is fetched over real HTTP from an ephemeral loopback Kestrel and decoded like ShareCityMgr.DecodeBuildingData.
// No client, no game socket. Writes only local_share_snapshots of the clone.
public static class LocalShareComponentChecks
{
    private const string ProtectedParent="rok_dgwt_7ef75904134f4c14a5c74f689ded7ef3";
    private static int _passed;
    private static void Check(bool ok,string name)
    {
        if(!ok)throw new InvalidOperationException("SHARE_CHECK_FAILED "+name);
        _passed++;Console.WriteLine("SHARE_CHECK_OK "+name);
    }
    private sealed record Decoded(string Name,IReadOnlyDictionary<string,object?> Fields);
    private static JsonElement Parse(string json)=>JsonDocument.Parse(json).RootElement.Clone();
    private static bool Throws(Action action){try{action();return false;}catch(InvalidDataException){return true;}}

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
        const string Good="{\"shareService\":{\"enabled\":true,\"revision\":\"local-share-v1\",\"documentation\":\"d\",\"baseUrl\":\"\",\"maxLayoutBytes\":65536}}";
        Check(LocalShareSettings.Parse(Parse(Good)) is {Revision:"local-share-v1",BaseUrl:"",MaxLayoutBytes:65536},"config-loads-enabled");
        Check(LocalShareSettings.Parse(Parse("{}")) is null,"config-absent-off");
        Check(LocalShareSettings.Parse(Parse(Good.Replace("\"enabled\":true","\"enabled\":false"))) is null,"config-disabled-off");
        Check(Throws(()=>LocalShareSettings.Parse(Parse(Good.Replace("local-share-v1","local-share-v9")))),"config-bad-revision-refused");
        Check(Throws(()=>LocalShareSettings.Parse(Parse(Good.Replace("\"maxLayoutBytes\"","\"other\":1,\"maxLayoutBytes\"")))),"config-unknown-key-refused");
        Check(Throws(()=>LocalShareSettings.Parse(Parse(Good.Replace("\"baseUrl\":\"\"","\"baseUrl\":\"https://share.example.com\"")))),"config-external-base-url-refused");
        Check(Throws(()=>LocalShareSettings.Parse(Parse(Good.Replace("\"baseUrl\":\"\"","\"baseUrl\":\"https://127.0.0.1/x/\"")))),"config-base-url-with-path-refused");
        Check(LocalShareSettings.Parse(Parse(Good.Replace("\"baseUrl\":\"\"","\"baseUrl\":\"https://127.0.0.1:14443/\""))) is {BaseUrl:"https://127.0.0.1:14443"},"config-loopback-base-url-accepted");
        Check(Throws(()=>LocalShareSettings.Parse(Parse(Good.Replace("65536","100")))),"config-tiny-layout-limit-refused");
        const string Fixture="{\"Others\":\"{\\\"CHF\\\":{\\\"Addr\\\":\\\"https://127.0.0.1/\\\",\\\"version\\\":636900}}\"}";
        // The checked rules file (ROK_LOCAL_GAME_RULES: shipped config or a derived test-env rules file) must load the section.
        Check(LocalShareSettings.Current is {Revision:"local-share-v1",MaxLayoutBytes:>=1024},"rules-file-section-loads");
        LocalShareService.Settings=LocalShareSettings.Parse(Parse(Good));
        Check(LocalShareService.BaseFromFixture(Fixture)=="https://127.0.0.1","base-url-from-chf-address");
        Check(LocalShareService.BaseFromFixture("{}") is null,"base-url-absent-without-chf");
        Check(LocalShareService.CityUrl("https://127.0.0.1","0123456789abcdef0123456789abcdef")=="https://127.0.0.1/local-share/city/0123456789abcdef0123456789abcdef","city-url-shape");

        // B: store on the clone (schema, keys, persistence).
        var protocol=new VersionedProtocolAdapter(schemaPath);
        var store=new LocalShareStore(connection);
        LocalShareService.Current=store;LocalShareService.BaseUrl="https://127.0.0.1";
        using var db=new NpgsqlConnection(connection);db.Open();
        object? Sql(string sql,params object[] args){using var c=new NpgsqlCommand(sql,db);foreach(var a in args)c.Parameters.Add(new NpgsqlParameter{Value=a});var v=c.ExecuteScalar();return v is DBNull?null:v;}
        Check(Sql("SELECT to_regclass('local_share_snapshots') IS NOT NULL") is true,"schema-table-created");
        _=new LocalShareStore(connection);
        Check(true,"schema-idempotent-second-store");
        var keys=Enumerable.Range(0,64).Select(_=>LocalShareStore.NewKey()).ToArray();
        Check(keys.All(LocalShareStore.ValidKey) && keys.Distinct().Count()==64,"keys-random-32-hex");
        Check(!LocalShareStore.ValidKey("") && !LocalShareStore.ValidKey(null) && !LocalShareStore.ValidKey("../etc") && !LocalShareStore.ValidKey(keys[0].ToUpperInvariant()),"invalid-keys-refused");
        Check(store.Find(keys[0]) is null && store.Find("x") is null,"unknown-key-absent");

        VersionedProtocolAdapter.GatewayFrame Req(string api,Dictionary<string,object?> fields)
        {
            var bytes=protocol.Frame(api,fields);
            if(!protocol.TryDecodeFrame(bytes,out var frame,out _) || frame is null)throw new InvalidDataException("Request did not round-trip");
            return frame with{Fields=frame.Fields??new Dictionary<string,object?>()};
        }
        Decoded One(byte[] bytes)
        {
            if(!protocol.TryDecodeFrame(bytes,out var frame,out var used) || frame is null || used!=bytes.Length)throw new InvalidDataException("Expected exactly one frame");
            return new(frame.ApiName??"",frame.Fields??new Dictionary<string,object?>());
        }
        bool CommCode(Decoded d,int api,int code)=>d.Name=="ApiCommAck" && Convert.ToInt32(d.Fields["Api"])==api && Convert.ToInt32(d.Fields["Code"])==code;
        var log=new List<string>();

        // C: commander snapshot 8341 -> Key, 8343 -> HeroSnapshotShare (sharer's hero list entry, worn equipment, war books).
        var hero=new Dictionary<string,object?>
        {
            ["HeroId"]=14,["Level"]=40,["Exp"]=1234L,["Star"]=4,["StarExp"]=0L,["Locked"]=false,
            ["Skills"]=new object[]{new Dictionary<string,object?>{["Id"]=1,["SkillId"]=140101,["Level"]=5},new Dictionary<string,object?>{["Id"]=2,["SkillId"]=140102,["Level"]=3}},
            ["Awaked"]=false,["CurrentPage"]=1,["TalentPoints"]=10,["CreateTime"]=1_700_000_000L,["Kill"]=0L,["PveKill"]=7L,
            ["Pages"]=new object[]{new Dictionary<string,object?>{["PageIdx"]=1,["PageName"]="",["Talents"]=Array.Empty<object>()}},
            ["Equipments"]=new object[]{new Dictionary<string,object?>{["Equipment"]=new Dictionary<string,object?>{["Id"]="2010101_7",["TalentTree"]=0,["RefineTimes"]=0,["AwakeLevel"]=0,["HeroId"]=14,["RefineCount"]=0},["Slot"]=1}},
            ["SkillPoint"]=0,["CurEquipmentPage"]=1,["FavLevel"]=1,["Fav"]=0L
        };
        var warBook=new Dictionary<string,object?>{["Id"]="wb1",["HeroId"]=14,["Buffs"]=new object[]{new Dictionary<string,object?>{["Type"]=1,["Val"]=0.05}},["Lock"]=false};
        IReadOnlyDictionary<string,object?>? Lookup(int id)=>id==14?hero:null;
        IEnumerable<object>? Books(int id)=>id==14?new object[]{warBook}:Array.Empty<object>();
        byte[] Reply(VersionedProtocolAdapter.GatewayFrame f,long character)=>LocalShareService.Reply(protocol,f,character,Lookup,Books,log.Add);

        var gen=One(Reply(Req("ApiGenerateHeroSnapshotReq",new(){["Id"]=14}),1));
        Check(gen.Name=="ApiGenerateHeroSnapshotAck" && gen.Fields.GetValueOrDefault("Key") is string heroKey && LocalShareStore.ValidKey(heroKey),"8341-ack-carries-random-key");
        var hk=(string)gen.Fields["Key"]!;
        Check(Sql("SELECT kind||':'||sharer_id||':'||hero_id||':'||revision FROM local_share_snapshots WHERE share_key=$1",hk) as string=="hero:1:14:local-share-v1","8341-snapshot-row-stored");
        Check(CommCode(One(Reply(Req("ApiGenerateHeroSnapshotReq",new(){["Id"]=99}),1)),8341,LocalShareService.BadParam),"8341-foreign-hero-refused");
        Check(CommCode(One(Reply(Req("ApiGenerateHeroSnapshotReq",new(){["Id"]=0}),1)),8341,LocalShareService.BadParam),"8341-zero-id-refused");
        var view=One(Reply(Req("ApiGetHeroSnapshotReq",new(){["Key"]=hk}),2));
        Check(view.Name=="ApiGetHeroSnapshotAck" && Convert.ToInt32(view.Fields.GetValueOrDefault("KvkState")??0)==0 && view.Fields.GetValueOrDefault("Data") is IReadOnlyDictionary<string,object?>,"8343-viewer-b-gets-typed-ack");
        var data=(IReadOnlyDictionary<string,object?>)view.Fields["Data"]!;
        var vh=(IReadOnlyDictionary<string,object?>)data["Hero"]!;
        Check(Convert.ToInt32(vh["HeroId"])==14 && Convert.ToInt32(vh["Level"])==40 && Convert.ToInt32(vh["Star"])==4 && ((System.Collections.IList)vh["Skills"]!).Count==2,"8343-hero-fields-of-sharer");
        var eq=((System.Collections.IList)data["Equipments"]!).Cast<IReadOnlyDictionary<string,object?>>().Single();
        Check(Convert.ToInt32(eq["HeroId"])==14 && ((IReadOnlyDictionary<string,object?>)eq["Equip"]!)["Id"] as string=="2010101_7","8343-worn-equipment-as-bag-entry");
        var wb=((System.Collections.IList)data["WarBooks"]!).Cast<IReadOnlyDictionary<string,object?>>().Single();
        Check(wb["Id"] as string=="wb1" && Convert.ToInt32(wb["HeroId"])==14,"8343-war-book-of-hero");
        Check(!data.ContainsKey("HeroSkins") || ((System.Collections.IList)data["HeroSkins"]!).Count==0,"8343-no-hero-skins");
        // ShareHeroHandler proto 8/0 reads Data.Hero, Data.HeroSkins, Data.Equipments (EquipData: Equip.Id "cfg_uid"), Data.WarBooks, KvkState.
        Check(((string)((IReadOnlyDictionary<string,object?>)eq["Equip"]!)["Id"]!).Split('_').Length==2,"8343-equipment-id-splits-like-client");
        Check(CommCode(One(Reply(Req("ApiGetHeroSnapshotReq",new(){["Key"]=keys[1]}),2)),8343,LocalShareService.BadParam),"8343-unknown-key-refused");
        Check(CommCode(One(Reply(Req("ApiGetHeroSnapshotReq",new(){["Key"]=""}),2)),8343,LocalShareService.BadParam),"8343-empty-key-refused");
        var again=One(Reply(Req("ApiGenerateHeroSnapshotReq",new(){["Id"]=14}),1));
        Check((string)again.Fields["Key"]! !=hk && store.Find(hk) is not null,"8341-each-share-new-key-old-key-stays");

        // D: city 2154 (subject = PlayerId, also a foreign city) and layout 2156 -> Url on the CHF origin, served over HTTP.
        long Count(string sql,params object[] a)=>Convert.ToInt64(Sql(sql,a));
        var cityOwn=One(Reply(Req("ApiShareCastleReq",new(){["GsId"]=1,["PlayerId"]=1_000_001L}),1));
        Check(cityOwn.Name=="ApiShareCastleAck" && cityOwn.Fields["Url"] is string u1 && u1.StartsWith("https://127.0.0.1/local-share/city/",StringComparison.Ordinal),"2154-own-city-url-on-chf-origin");
        var cityForeign=One(Reply(Req("ApiShareCastleReq",new(){["GsId"]=1,["PlayerId"]=1_000_002L}),1));
        Check(cityForeign.Name=="ApiShareCastleAck" && (string)cityForeign.Fields["Url"]! !=(string)cityOwn.Fields["Url"]!,"2154-foreign-city-own-key");
        Check(Sql("SELECT kind||':'||sharer_id||':'||subject_id FROM local_share_snapshots WHERE share_key=$1",((string)cityForeign.Fields["Url"]!)[^32..]) as string=="city:1:2","2154-foreign-city-subject-stored");
        Check(CommCode(One(Reply(Req("ApiShareCastleReq",new(){["GsId"]=1,["PlayerId"]=1_999_999L}),1)),2154,LocalShareService.BadParam),"2154-unknown-player-refused");
        Check(CommCode(One(Reply(Req("ApiShareCastleReq",new(){["GsId"]=1,["PlayerId"]=5L}),1)),2154,LocalShareService.BadParam),"2154-bad-player-id-refused");
        var layoutJson="{\"Buildings\":[{\"Id\":\"local-town-center\",\"Type\":1,\"Pos\":{\"X\":-4,\"Y\":-4}},{\"Id\":\"35\",\"Type\":7,\"Pos\":{\"X\":6,\"Y\":-3},\"Level\":5}],\"Civilization\":1,\"Level\":10,\"Name\":\"A\",\"SkinId\":0,\"Trainings\":[{\"Type\":1,\"Tier\":1,\"TypeId\":101}]}";
        var layout=One(Reply(Req("ApiSharePlayerDefinedCastleReq",new(){["GsId"]=1,["PlayerId"]=1_000_001L,["Data"]=System.Text.Encoding.UTF8.GetBytes(layoutJson),["Index"]=2,["Overwrite"]=false}),1));
        Check(layout.Name=="ShareCastleAck" || layout.Name=="ApiSharePlayerDefinedCastleAck","2156-typed-ack");
        Check(layout.Fields["Url"] is string u3 && u3.StartsWith("https://127.0.0.1/local-share/city/",StringComparison.Ordinal),"2156-layout-url-on-chf-origin");
        Check(Sql("SELECT kind||':'||layout_index FROM local_share_snapshots WHERE share_key=$1",((string)layout.Fields["Url"]!)[^32..]) as string=="layout:2","2156-layout-index-stored");
        Check(CommCode(One(Reply(Req("ApiSharePlayerDefinedCastleReq",new(){["GsId"]=1,["PlayerId"]=1_000_001L,["Data"]=System.Text.Encoding.UTF8.GetBytes("not json"),["Index"]=1,["Overwrite"]=false}),1)),2156,LocalShareService.BadParam),"2156-non-json-refused");
        Check(CommCode(One(Reply(Req("ApiSharePlayerDefinedCastleReq",new(){["GsId"]=1,["PlayerId"]=1_000_001L,["Data"]=System.Text.Encoding.UTF8.GetBytes("{\"Level\":1}"),["Index"]=1,["Overwrite"]=false}),1)),2156,LocalShareService.BadParam),"2156-without-buildings-refused");
        Check(CommCode(One(Reply(Req("ApiSharePlayerDefinedCastleReq",new(){["GsId"]=1,["PlayerId"]=1_000_001L,["Data"]=new byte[70_000],["Index"]=1,["Overwrite"]=false}),1)),2156,LocalShareService.BadParam),"2156-oversized-refused");
        var savedBase=LocalShareService.BaseUrl;LocalShareService.BaseUrl=null;
        Check(CommCode(One(Reply(Req("ApiShareCastleReq",new(){["GsId"]=1,["PlayerId"]=1_000_001L}),1)),2154,LocalShareService.BadParam),"2154-without-base-url-refused");
        LocalShareService.BaseUrl=savedBase;

        RunHttp(async client=>
        {
            async Task<(int Status,string? Type,string Body)> Get(string url)
            {
                using var response=await client.GetAsync(new Uri(url).PathAndQuery);
                return((int)response.StatusCode,response.Content.Headers.ContentType?.MediaType,await response.Content.ReadAsStringAsync());
            }
            // ShareCityMgr proto 4/1: StatusCode 200, no Error, body -> proto 3 DecodeBuildingData.
            var own=await Get((string)cityOwn.Fields["Url"]!);
            Check(own.Status==200 && own.Type=="application/json","http-city-200-json");
            var c=JsonNode.Parse(own.Body)!.AsObject();
            var expectedBuildings=Count("SELECT count(*) FROM buildings WHERE character_id=1 AND level>=1 AND coalesce(state,1)<>4 AND (kind='city_hall' OR kind ~ '^[0-9]+$')");
            Check(c["Buildings"] is JsonArray b1 && b1.Count==expectedBuildings && expectedBuildings>0,"http-city-buildings-of-subject ("+expectedBuildings+")");
            Check(((JsonArray)c["Buildings"]!).All(b=>b!["Id"] is JsonValue && b["Type"]!.GetValue<int>()>0 && b["Pos"]!["X"] is JsonValue && b["Pos"]!["Y"] is JsonValue),"http-city-decode-building-data-fields");
            var hall=NativeCityGeometry.TownCenterPosition();
            Check(((JsonArray)c["Buildings"]!).Any(b=>b!["Type"]!.GetValue<int>()==1 && b["Pos"]!["X"]!.GetValue<int>()==hall.X && b["Pos"]!["Y"]!.GetValue<int>()==hall.Y),"http-city-hall-at-town-center");
            Check(c["Level"]!.GetValue<int>()==Convert.ToInt32(Sql("SELECT level FROM buildings WHERE character_id=1 AND id='1'")) &&
                  c["Civilization"]!.GetValue<int>()==Convert.ToInt32(Sql("SELECT civilization FROM characters WHERE id=1")) &&
                  c["PlayerId"]!.GetValue<long>()==1_000_001L && c["Name"]!.GetValue<string>()==(Sql("SELECT name FROM characters WHERE id=1") as string??"") &&
                  c["Trainings"] is JsonArray {Count:0} && c["SkinId"] is JsonValue,"http-city-header-fields");
            var foreign=JsonNode.Parse((await Get((string)cityForeign.Fields["Url"]!)).Body)!.AsObject();
            Check(foreign["PlayerId"]!.GetValue<long>()==1_000_002L && ((JsonArray)foreign["Buildings"]!).Count==Count("SELECT count(*) FROM buildings WHERE character_id=2 AND level>=1 AND coalesce(state,1)<>4 AND (kind='city_hall' OR kind ~ '^[0-9]+$')"),"http-foreign-city-of-player-2");
            var lay=await Get((string)layout.Fields["Url"]!);
            var l=JsonNode.Parse(lay.Body)!.AsObject();
            Check(lay.Status==200 && ((JsonArray)l["Buildings"]!).Count==2 && l["PlayerId"]!.GetValue<long>()==1_000_001L && l["ServerId"]!.GetValue<int>()==1 &&
                  l["Trainings"]![0]!["TypeId"]!.GetValue<int>()==101 && l["Buildings"]![1]!["Pos"]!["X"]!.GetValue<int>()==6,"http-layout-client-data-with-player");
            Check((await Get("https://127.0.0.1/local-share/city/"+keys[2])).Status==404,"http-unknown-key-404");
            Check((await Get("https://127.0.0.1/local-share/city/"+hk)).Status==404,"http-hero-key-not-served-as-city");
            Check((await Get("https://127.0.0.1/local-share/city/ABC")).Status==404,"http-invalid-key-404");
        });
        Check(One(Reply(Req("ApiGetHeroSnapshotReq",new(){["Key"]=((string)cityOwn.Fields["Url"]!)[^32..]}),2)) is var cityAsHero && CommCode(cityAsHero,8343,LocalShareService.BadParam),"8343-city-key-not-a-hero");
        Check(!LocalSdkSideServices.IsLocalPeer(IPAddress.Parse("10.0.0.5")),"http-remote-peer-refused-rule");

        // E: restart persistence and switches.
        var restarted=new LocalShareStore(connection);
        Check(restarted.Find(hk) is {Kind:"hero",HeroId:14} && restarted.Find(((string)layout.Fields["Url"]!)[^32..]) is {Kind:"layout"},"restart-keys-persist");
        Check(LocalShareService.Handles("ApiGenerateHeroSnapshotReq") && LocalShareService.Handles("ApiGetHeroSnapshotReq") &&
              LocalShareService.Handles("ApiShareCastleReq") && LocalShareService.Handles("ApiSharePlayerDefinedCastleReq") && !LocalShareService.Handles("ApiVersionReq"),"switch-on-handles-four-apis");
        Check(!LocalProfileRest.Handles("ApiShareCastleReq") && !LocalProfileRest.Handles("ApiGenerateHeroSnapshotReq"),"profile-rest-yields-share-apis");
        LocalShareService.Current=null;
        Check(!LocalShareService.Handles("ApiShareCastleReq"),"switch-off-unchanged");
        Check(log.Any(m=>m.StartsWith("Share stored: hero 14",StringComparison.Ordinal)) && log.Any(m=>m.StartsWith("Share opened: hero 14",StringComparison.Ordinal)) &&
              log.Any(m=>m.StartsWith("Share stored: city of character 2",StringComparison.Ordinal)) && log.Any(m=>m.StartsWith("Share stored: layout 2",StringComparison.Ordinal)),"log-lines");
        Console.WriteLine("SHARE_CHECKS_PASSED "+_passed);
    }

    private static void RunHttp(Func<HttpClient,Task> body)
    {
        var builder=WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(o=>o.Listen(IPAddress.Loopback,0));
        var app=builder.Build();
        app.MapGet(LocalShareService.CityPath+"{key}",(HttpContext context,string key)=>LocalShareService.City(context,key,_=>{}));
        app.StartAsync().GetAwaiter().GetResult();
        try
        {
            var address=app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            using var client=new HttpClient{BaseAddress=new Uri(address)};
            body(client).GetAwaiter().GetResult();
        }
        finally{app.StopAsync().GetAwaiter().GetResult();((IDisposable)app).Dispose();}
    }
}
