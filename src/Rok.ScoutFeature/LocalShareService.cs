using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Npgsql;

// Own rule local-share-v1 (docs/local-rules/share-service.md). Shared chat cards (LGIM content type 10) open on this server.
// Client paths (1.1.12.20 Lua, read only):
//  - Commander: hero screen → Share → ShareHeroHandler.ReqShareHero → 8341 ApiGenerateHeroSnapshotReq{Id} → ack Key →
//    ShareHeroHandler.ShareKey → ShareHelper.ShareHero (card JSON extContent.Key). Tap: LimUIHelper.OnShareMsgClick →
//    EVENT_TRIGGER_CHAT_SHARE → UIObjectMapHudPanel_MiniChat.HandleChatHerf (ShareType HERO, tag.key) →
//    ShareHeroHandler.ShareHeroListReq → 8343 ApiGetHeroSnapshotReq{Key} → ApiGetHeroSnapshotAck{Data{Hero,Equipments,
//    WarBooks,HeroSkins},KvkState} → BuildHeroInfo/BuildShareEquips/RefreshAllWarBook → EnterShareMode (hero screen of the
//    sharer; leaving it re-requests the viewer's equipment and war books).
//  - City (castle popup → Share, 2154 ShareCastleReq{GsId,PlayerId}) and layout (city editor → Share, 2156
//    SharePlayerDefinedCastleReq{GsId,PlayerId,Data,Index,Overwrite}, Data = client JSON {Buildings,Civilization,Level,Name,
//    SkinId,Trainings}): both acks are ShareCastleAck{Url}; ShareCityMgr passes Url to ShareHelper.ShareCity (card
//    TargetKey = Url). Tap: HandleChatHerf (ShareType CITY) → EVENT_CLICK_SHARED_CITY → ShareCityMgr.StartShareCity →
//    eng.HttpRequest GET Url (6 s timeout; StatusCode 200, no Error, body) → DecodeBuildingData(body) → ViewSharedCity.
// Own rules: every share stores a snapshot under a new random key (32 hex); the commander snapshot is the sharer's hero list
// entry at share time; the city snapshot is the subject's buildings table at share time; the layout snapshot is the client's
// Data JSON (PlayerId/ServerId added). Snapshots never expire. The city URL is <baseUrl>/local-share/city/<key>, baseUrl
// "" = scheme+host of the CHF address of /get/urls (the client already loads CHF/arena replays there).
public sealed record LocalShareSettings(string Revision,string BaseUrl,int MaxLayoutBytes)
{
    public static LocalShareSettings? Current {get;}=Load(Environment.GetEnvironmentVariable("ROK_LOCAL_GAME_RULES"));
    public static LocalShareSettings? Load(string? path)
    {
        if(string.IsNullOrWhiteSpace(path))return null;
        using var doc=JsonDocument.Parse(File.ReadAllBytes(path));
        return Parse(doc.RootElement);
    }
    public static LocalShareSettings? Parse(JsonElement root)
    {
        if(!root.TryGetProperty("shareService",out var e))return null;
        if(e.ValueKind!=JsonValueKind.Object || e.EnumerateObject().Any(p=>p.Name is not ("enabled" or "revision" or "documentation" or "baseUrl" or "maxLayoutBytes")))
            throw new InvalidDataException("Exact shareService settings required");
        if(e.GetProperty("revision").GetString()!=LocalShareService.Revision)throw new InvalidDataException("shareService revision must be "+LocalShareService.Revision);
        if(!e.GetProperty("enabled").GetBoolean())return null;
        var baseUrl=e.GetProperty("baseUrl").GetString()??"";
        if(baseUrl.Length>0 && (!Uri.TryCreate(baseUrl,UriKind.Absolute,out var uri) || uri.Scheme is not ("https" or "http") ||
           !(uri.IsLoopback || IPAddress.TryParse(uri.Host,out var ip) && IPAddress.IsLoopback(ip)) || uri.AbsolutePath!="/" || uri.Query.Length>0))
            throw new InvalidDataException("shareService.baseUrl must be empty or a loopback http(s) origin");
        var max=e.GetProperty("maxLayoutBytes").GetInt32();
        if(max is < 1024 or > 1_048_576)throw new InvalidDataException("shareService.maxLayoutBytes must be 1024..1048576");
        return new(LocalShareService.Revision,baseUrl.TrimEnd('/'),max);
    }
}

public sealed record LocalShareRecord(string Key,string Kind,long Sharer,long Subject,int HeroId,byte[] Payload,long CreatedMs);

public sealed class LocalShareStore
{
    public const string SchemaSql="""
        CREATE TABLE IF NOT EXISTS local_share_snapshots(
          share_key text PRIMARY KEY CHECK(share_key ~ '^[0-9a-f]{32}$'),
          kind text NOT NULL CHECK(kind IN ('hero','city','layout')),
          sharer_id bigint NOT NULL REFERENCES characters(id),subject_id bigint NOT NULL REFERENCES characters(id),
          hero_id integer NOT NULL DEFAULT 0,layout_index integer NOT NULL DEFAULT 0,payload bytea NOT NULL,
          revision text NOT NULL,created_ms bigint NOT NULL);
        """;
    public string Connection {get;}
    private readonly Func<long> _now;
    public LocalShareStore(string connection,Func<long>? now=null)
    {
        Connection=connection;_now=now??(()=>DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        using var db=Open();
        using(var lk=new NpgsqlCommand("SELECT pg_advisory_lock(726519077)",db))lk.ExecuteScalar();
        try{using var c=new NpgsqlCommand(SchemaSql,db);c.ExecuteNonQuery();}
        finally{using var un=new NpgsqlCommand("SELECT pg_advisory_unlock(726519077)",db);un.ExecuteScalar();}
    }
    private NpgsqlConnection Open(){var db=new NpgsqlConnection(Connection);db.Open();return db;}
    private static NpgsqlCommand Cmd(NpgsqlConnection db,string sql,params object[] args)
    {var c=new NpgsqlCommand(sql,db);foreach(var a in args)c.Parameters.Add(new NpgsqlParameter{Value=a});return c;}
    public static string NewKey()=>Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
    public static bool ValidKey(string? key)=>key is not null && Regex.IsMatch(key,"^[0-9a-f]{32}$");

    public string Save(string kind,long sharer,long subject,int heroId,int layoutIndex,byte[] payload)
    {
        var key=NewKey();
        using var db=Open();
        using var c=Cmd(db,"INSERT INTO local_share_snapshots(share_key,kind,sharer_id,subject_id,hero_id,layout_index,payload,revision,created_ms) VALUES($1,$2,$3,$4,$5,$6,$7,$8,$9)",
            key,kind,sharer,subject,heroId,layoutIndex,payload,LocalShareService.Revision,_now());
        c.ExecuteNonQuery();
        return key;
    }
    public LocalShareRecord? Find(string? key)
    {
        if(!ValidKey(key))return null;
        using var db=Open();
        using var c=Cmd(db,"SELECT share_key,kind,sharer_id,subject_id,hero_id,payload,created_ms FROM local_share_snapshots WHERE share_key=$1",key!);
        using var r=c.ExecuteReader();
        return r.Read()?new(r.GetString(0),r.GetString(1),r.GetInt64(2),r.GetInt64(3),r.GetInt32(4),(byte[])r.GetValue(5),r.GetInt64(6)):null;
    }

    // ShareCityMgr.DecodeBuildingData fields of the subject's current city (buildings table, as local-foreign-city-v1).
    public JsonObject? CityDocument(long subject)
    {
        using var db=Open();
        string name;int civilization;long kingdom;
        using(var c=Cmd(db,"SELECT name,civilization,kingdom_id FROM characters WHERE id=$1",subject))
        using(var r=c.ExecuteReader())
        {
            if(!r.Read() || r.GetInt32(1)==0)return null;
            name=r.IsDBNull(0)?"":r.GetString(0);civilization=r.GetInt32(1);kingdom=Convert.ToInt64(r.GetValue(2),CultureInfo.InvariantCulture);
        }
        var buildings=new JsonArray();var hallLevel=1;var hall=NativeCityGeometry.TownCenterPosition();
        using(var c=Cmd(db,"SELECT id,kind,level,coalesce(x,0),coalesce(y,0),coalesce(state,1) FROM buildings WHERE character_id=$1 ORDER BY id",subject))
        using(var r=c.ExecuteReader())
            while(r.Read())
            {
                var id=r.GetString(0);var kind=r.GetString(1);var level=r.GetInt32(2);
                int type;if(kind=="city_hall")type=1;else if(!int.TryParse(kind,NumberStyles.None,CultureInfo.InvariantCulture,out type))continue;
                if(level<1 || r.GetInt32(5)==4)continue;
                var isHall=id=="1";if(isHall)hallLevel=level;
                buildings.Add(new JsonObject{["Id"]=isHall?"local-town-center":id,["Type"]=type,
                    ["Pos"]=new JsonObject{["X"]=isHall?hall.X:r.GetInt32(3),["Y"]=isHall?hall.Y:r.GetInt32(4)}});
            }
        var doc=new JsonObject{["Civilization"]=civilization,["Level"]=hallLevel,["PlayerId"]=subject+1_000_000,["ServerId"]=kingdom,["Name"]=name,
            ["SkinId"]=LocalCitySkinStore.Current?.EquippedSkinId(subject)??0,["Buildings"]=buildings,["Trainings"]=new JsonArray()};
        if(Abbreviation(db,subject) is { Length:>0 } abbr)doc["PlayerAbbr"]=abbr;
        return doc;
    }
    private static string? Abbreviation(NpgsqlConnection db,long character)
    {
        using(var t=Cmd(db,"SELECT to_regclass('local_alliance_members') IS NOT NULL AND to_regclass('local_alliances') IS NOT NULL"))
            if(t.ExecuteScalar() is not true)return null;
        using var c=Cmd(db,"SELECT a.abbr FROM local_alliance_members m JOIN local_alliances a ON a.id=m.alliance_id WHERE m.character_id=$1 AND a.disbanded_ms IS NULL",character);
        return c.ExecuteScalar() as string;
    }
}

public static class LocalShareService
{
    public const string Revision="local-share-v1";
    public const string CityPath="/local-share/city/";
    public const int Ok=1,BadParam=4,Forbidden=8;
    public static LocalShareStore? Current {get;set;}
    public static LocalShareSettings? Settings {get;set;}=LocalShareSettings.Current;
    public static string? BaseUrl {get;set;} // set at host start (settings.baseUrl or the CHF origin of /get/urls)
    public static readonly string[] Apis=["ApiGenerateHeroSnapshotReq","ApiGetHeroSnapshotReq","ApiShareCastleReq","ApiSharePlayerDefinedCastleReq"];
    public static bool Handles(string? api)=>Current is not null && api is not null && Apis.Contains(api);
    public static string CityUrl(string baseUrl,string key)=>baseUrl.TrimEnd('/')+CityPath+key;

    public static string? BaseFromFixture(string fixture)
    {
        if(Settings is { BaseUrl.Length:>0 } s)return s.BaseUrl;
        try
        {
            var others=JsonNode.Parse(JsonNode.Parse(fixture)!["Others"]!.GetValue<string>())!.AsObject();
            var first=others["CHF"]?["Addr"]?.GetValue<string>()?.Split(',',StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries).FirstOrDefault();
            return first is not null && Uri.TryCreate(first,UriKind.Absolute,out var uri)?uri.GetLeftPart(UriPartial.Authority):null;
        }
        catch(Exception error) when(error is JsonException or InvalidOperationException or NullReferenceException){return null;}
    }

    // Commander snapshot: HeroSnapshotShare{Hero = the sharer's hero list entry, Equipments = its worn equipment as bag entries,
    // WarBooks = its war books (local-warbooks-v1), HeroSkins none}. Encoded once with the original descriptor.
    public static Dictionary<string,object?> HeroSnapshot(IReadOnlyDictionary<string,object?> hero,IEnumerable<object>? warBooks)
    {
        var heroId=Convert.ToInt32(hero["HeroId"],CultureInfo.InvariantCulture);
        var equipments=new List<object>();
        if(hero.GetValueOrDefault("Equipments") is System.Collections.IEnumerable worn)
            foreach(var e in worn.OfType<IReadOnlyDictionary<string,object?>>())
                if(e.GetValueOrDefault("Equipment") is IReadOnlyDictionary<string,object?> single)
                    equipments.Add(new Dictionary<string,object?>{["Equip"]=single,["HeroId"]=heroId});
        return new()
        {
            ["Hero"]=hero,["Equipments"]=equipments.ToArray(),["WarBooks"]=(warBooks??[]).ToArray(),["HeroSkins"]=Array.Empty<object>()
        };
    }

    // heroLookup: the actor's merged hero list entry (retained + overlay) or null; warBooks: the actor's war books of that hero.
    public static byte[] Reply(VersionedProtocolAdapter protocol,VersionedProtocolAdapter.GatewayFrame frame,long character,
        Func<int,IReadOnlyDictionary<string,object?>?> heroLookup,Func<int,IEnumerable<object>?> warBooks,Action<string> log)
    {
        var store=Current??throw new InvalidOperationException("local-share-v1 not enabled");
        var f=frame.Fields??new Dictionary<string,object?>();
        byte[] Comm(int code)=>protocol.Frame("ApiCommAck",new Dictionary<string,object?>{["Api"]=frame.ApiId,["Code"]=code});
        if(!frame.PayloadFullyKnown || frame.PayloadHasDuplicateScalars)return Comm(BadParam);
        switch(frame.ApiName)
        {
            case "ApiGenerateHeroSnapshotReq":
            {
                if(f.GetValueOrDefault("Id") is not int heroId || heroId<=0)return Comm(BadParam);
                var hero=heroLookup(heroId);
                if(hero is null){log("Share refused: hero "+heroId+" not owned by character "+character);return Comm(BadParam);}
                var payload=protocol.Encode("HeroSnapshotShare",HeroSnapshot(hero,warBooks(heroId)));
                var key=store.Save("hero",character,character,heroId,0,payload);
                log("Share stored: hero "+heroId+" of character "+character+" key "+key+" ("+payload.Length+" bytes)");
                return protocol.Frame("ApiGenerateHeroSnapshotAck",new Dictionary<string,object?>{["Key"]=key});
            }
            case "ApiGetHeroSnapshotReq":
            {
                var key=f.GetValueOrDefault("Key") as string;
                var record=store.Find(key);
                if(record is null || record.Kind!="hero"){log("Share lookup failed: hero key "+(LocalShareStore.ValidKey(key)?key:"(invalid)")+" for character "+character);return Comm(BadParam);}
                var data=protocol.DecodePayload("HeroSnapshotShare",record.Payload);
                log("Share opened: hero "+record.HeroId+" of character "+record.Sharer+" key "+record.Key+" by character "+character);
                return protocol.Frame("ApiGetHeroSnapshotAck",new Dictionary<string,object?>{["Data"]=data,["KvkState"]=0});
            }
            case "ApiShareCastleReq":
            {
                if(f.GetValueOrDefault("PlayerId") is not long player || player<=1_000_000 || BaseUrl is not { Length:>0 } baseUrl)return Comm(BadParam);
                var subject=player-1_000_000;
                var doc=store.CityDocument(subject);
                if(doc is null){log("Share refused: city of character "+subject+" unknown");return Comm(BadParam);}
                var key=store.Save("city",character,subject,0,0,System.Text.Encoding.UTF8.GetBytes(doc.ToJsonString()));
                log("Share stored: city of character "+subject+" by character "+character+" key "+key+" ("+((JsonArray)doc["Buildings"]!).Count+" buildings)");
                return protocol.Frame("ApiShareCastleAck",new Dictionary<string,object?>{["Url"]=CityUrl(baseUrl,key)});
            }
            case "ApiSharePlayerDefinedCastleReq":
            {
                if(f.GetValueOrDefault("Data") is not byte[] data || data.Length==0 || BaseUrl is not { Length:>0 } baseUrl)return Comm(BadParam);
                if(data.Length>(Settings?.MaxLayoutBytes??65536)){log("Share refused: layout of "+data.Length+" bytes");return Comm(BadParam);}
                JsonObject doc;
                try{doc=JsonNode.Parse(data)?.AsObject()??throw new InvalidDataException("empty");}
                catch(Exception error) when(error is JsonException or InvalidOperationException or InvalidDataException){log("Share refused: layout is no JSON object");return Comm(BadParam);}
                if(doc["Buildings"] is not JsonArray buildings){log("Share refused: layout without Buildings");return Comm(BadParam);}
                doc["PlayerId"]=character+1_000_000;
                if(f.GetValueOrDefault("GsId") is int gs && gs>0)doc["ServerId"]=gs;
                var index=f.GetValueOrDefault("Index") is int i?i:0;
                var key=store.Save("layout",character,character,0,index,System.Text.Encoding.UTF8.GetBytes(doc.ToJsonString()));
                log("Share stored: layout "+index+" of character "+character+" key "+key+" ("+buildings.Count+" buildings)");
                LocalCityDesignService.PublishShared(character,index,doc,log); // local-city-design-v1 publishLayoutShares
                return protocol.Frame("ApiSharePlayerDefinedCastleAck",new Dictionary<string,object?>{["Url"]=CityUrl(baseUrl,key)});
            }
        }
        return Comm(BadParam);
    }

    // GET <base>/local-share/city/<key>: body for ShareCityMgr.DecodeBuildingData (city and layout cards). Loopback only.
    public static IResult City(HttpContext context,string key,Action<string> log)
    {
        if(Current is not { } store || !LocalSdkSideServices.IsLocalPeer(context.Connection.RemoteIpAddress))return Results.NotFound();
        var record=store.Find(key);
        if(record is null || record.Kind is not ("city" or "layout")){log("Share HTTP lookup failed: "+(LocalShareStore.ValidKey(key)?key:"(invalid key)"));return Results.NotFound();}
        context.Response.Headers.CacheControl="no-store";
        log("Share HTTP served: "+record.Kind+" of character "+record.Subject+" key "+record.Key+" ("+record.Payload.Length+" bytes)");
        return Results.Bytes(record.Payload,"application/json");
    }
    public static void Map(WebApplication app,string fixture)
    {
        if(Current is null)return;
        BaseUrl=BaseFromFixture(fixture);
        app.MapGet(CityPath+"{key}",(HttpContext context,string key)=>City(context,key,m=>app.Logger.LogInformation("{Message}",m)));
        app.Logger.LogInformation("Share service {Revision} active: city base {Base}",Revision,BaseUrl??"(none: city/layout shares refused)");
    }
}
