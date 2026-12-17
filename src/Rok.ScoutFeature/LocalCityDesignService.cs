using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Npgsql;

// Own rule local-city-design-v1 (docs/local-rules/city-design-community.md): a local community store for city layouts ("forum
// layouts", CityDesign APIs) without the Lilith forum. Client paths (1.1.12.20 Lua, read only):
//  - List/search: build menu -> city editor choice (UIObjectBuildNewBuilding proto 29 -> CityEditorChoice.Launch). On open
//    CityBuildEditor.RequestRecommendLayouts sends 8319 CityDesignSearchReq{Keyword ""} (searchType 1: RecommendLayouts fill the
//    slots left after the local cityscape_preset entries, at most 5 tiles); the search field sends 8319{Keyword} (searchType 2:
//    every result is shown). Tile = CityDesignSearchResult{Key,Uploader,CoverUrl,PostId,IsPreset,Heat,Title,Name,Avatar}.
//  - Detail: tapping a tile -> EVENT_VIEW_PLAYER_CITYSPACE{product_id=Key} -> ShareCityMgr.ViewCitySpace (only cityzone_switch,
//    on while the server never sends it) -> 8313 CityDesignGetDetailReq{Key} -> CityDesignDetail{Key,Uploader,Data,Era,...,Title,
//    IsPreset,PostId} -> DecodeBuildingData(Data JSON) -> city view + CityEditorView (copy id, share to chat, apply).
//  - Apply: CityEditorView "layout" button (city hall >= 10, own age >= Era) -> 8315 CityDesignActionReq{Key,Action Copy} (no
//    callback) -> CityEditorFormation in copy mode -> slot chosen -> ApplyOtherBuildingToLayout + 8335 SetSlotInfoReq{Slot,Key}
//    (CommAck OK expected) and 240 SetLayoutSlotReq{Slot} when the slot becomes the active one.
//  - Upload: CityEditorFormation "upload" (visible only with CityBuildEditor.CanUseCitySpace = LilithForumSDKHandler.IsOpenFunction
//    (forum env from the LIM SDK + channel) and CanShare and cityzone_switch) -> 8311 CityDesignCommunityShareReq{Index,Data} ->
//    Ack{Key} -> 8335 + LIM image upload + forum post. By default the button stays hidden (CommunityEnv ""), so the same layout JSON
//    of the editor's chat share (2156, local-share-v1) also publishes the slot (publishLayoutShares). With the test switch
//    enableForumUpload (local-forum-sdk-v1, LocalForumSdk.cs) CommunityEnv is set and the forum SDK/LIM endpoints are emulated locally;
//    the uploaded picture becomes the tile's CoverUrl.
//  - Interactions: 8316 CityDesignInteractionNtf{Count} -> HUD build button bubble (MapHudPanel proto 249); 8317 claims.
// Own rules: one entry per (uploader, slot), re-upload replaces data and keeps the key; key = 12 lowercase hex; heat = copy/share
// actions of other players; Era 0 (no age restriction); CoverUrl "" (with local-forum-sdk-v1: the uploaded cover) and PostId 0 (no
// forum post); presets (keys that
// are cityscape_preset ids) are not served (CityDesignNotFound).
public sealed record LocalCityDesignSettings(string Revision,bool PublishLayoutShares,int MaxLayoutBytes,int MaxResults,int RecommendCount)
{
    // Test switch local-forum-sdk-v1 (LocalForumSdk.cs): LoginAck.CommunityEnv non-empty (original "Upload" button visible) plus the
    // local emulation of the forum SDK endpoints, the LIM image upload and the cover pictures of the tiles. Optional, default off.
    public bool EnableForumUpload {get;init;}
    // local-forum-sdk-v2: plain-HTTP loopback port for the forum base (pages the PC client opens in the OS browser); 0 = HTTPS base.
    public int ForumHttpPort {get;init;}
    public static LocalCityDesignSettings? Current {get;}=Load(Environment.GetEnvironmentVariable("ROK_LOCAL_GAME_RULES"));
    public static LocalCityDesignSettings? Load(string? path)
    {
        if(string.IsNullOrWhiteSpace(path))return null;
        using var doc=JsonDocument.Parse(File.ReadAllBytes(path));
        return Parse(doc.RootElement);
    }
    public static LocalCityDesignSettings? Parse(JsonElement root)
    {
        if(!root.TryGetProperty("cityDesignCommunity",out var e))return null;
        if(e.ValueKind!=JsonValueKind.Object || e.EnumerateObject().Any(p=>p.Name is not ("enabled" or "revision" or "documentation" or
            "publishLayoutShares" or "maxLayoutBytes" or "maxResults" or "recommendCount" or "enableForumUpload" or "forumHttpPort")))
            throw new InvalidDataException("Exact cityDesignCommunity settings required");
        if(e.GetProperty("revision").GetString()!=LocalCityDesignService.Revision)
            throw new InvalidDataException("cityDesignCommunity revision must be "+LocalCityDesignService.Revision);
        if(!e.GetProperty("enabled").GetBoolean())return null;
        var max=e.GetProperty("maxLayoutBytes").GetInt32();
        if(max is < 1024 or > 1_048_576)throw new InvalidDataException("cityDesignCommunity.maxLayoutBytes must be 1024..1048576");
        var results=e.GetProperty("maxResults").GetInt32();
        if(results is < 1 or > 200)throw new InvalidDataException("cityDesignCommunity.maxResults must be 1..200");
        var recommend=e.GetProperty("recommendCount").GetInt32();
        if(recommend is < 0 or > 5)throw new InvalidDataException("cityDesignCommunity.recommendCount must be 0..5");
        return new(LocalCityDesignService.Revision,e.GetProperty("publishLayoutShares").GetBoolean(),max,results,recommend)
            {EnableForumUpload=e.TryGetProperty("enableForumUpload",out var forum) && forum.GetBoolean(),ForumHttpPort=HttpPort(e)};
    }
    private static int HttpPort(JsonElement e)
    {
        if(!e.TryGetProperty("forumHttpPort",out var p))return 0;
        var port=p.GetInt32();
        if(port is < 0 or > 65535 or 443 or 3101 or 17088)throw new InvalidDataException("cityDesignCommunity.forumHttpPort must be 0 or a free loopback port");
        return port;
    }
}

public sealed record LocalCityDesign(string Key,long Uploader,int Slot,string Source,string Title,string Name,byte[] Payload,int Buildings,
    long Heat,long DailyHeat,long WeeklyHeat,long CreatedMs,long UpdatedMs,long? CoverMs=null);
// Cover picture of a design (local-forum-sdk-v1): the image the client uploads after 8311 through the LIM/OSS path.
public sealed record LocalCityDesignCover(string Key,long Uploader,string FileName,string ContentType,byte[] Image,long UploadedMs);
public sealed record LocalCityDesignUpsert(LocalCityDesign Design,bool Created);

public sealed class LocalCityDesignStore
{
    public const string SchemaSql="""
        CREATE TABLE IF NOT EXISTS local_city_designs(
          design_key text PRIMARY KEY CHECK(design_key ~ '^[0-9a-f]{12}$'),
          uploader_id bigint NOT NULL REFERENCES characters(id),slot integer NOT NULL CHECK(slot BETWEEN 1 AND 16),
          source text NOT NULL CHECK(source IN ('community','chat-share')),title text NOT NULL,uploader_name text NOT NULL,
          payload bytea NOT NULL,building_count integer NOT NULL,revision text NOT NULL,created_ms bigint NOT NULL,updated_ms bigint NOT NULL,
          UNIQUE(uploader_id,slot));
        CREATE TABLE IF NOT EXISTS local_city_design_actions(
          id bigserial PRIMARY KEY,design_key text NOT NULL REFERENCES local_city_designs(design_key),
          actor_id bigint NOT NULL REFERENCES characters(id),action integer NOT NULL CHECK(action IN (1,2)),created_ms bigint NOT NULL);
        CREATE TABLE IF NOT EXISTS local_city_design_slots(
          character_id bigint NOT NULL REFERENCES characters(id),slot integer NOT NULL CHECK(slot BETWEEN 0 AND 16),
          design_key text NOT NULL,updated_ms bigint NOT NULL,PRIMARY KEY(character_id,slot));
        CREATE TABLE IF NOT EXISTS local_city_design_players(
          character_id bigint PRIMARY KEY REFERENCES characters(id),enabled_slot integer,interactions bigint NOT NULL DEFAULT 0,
          updated_ms bigint NOT NULL);
        CREATE TABLE IF NOT EXISTS local_city_design_covers(
          design_key text PRIMARY KEY REFERENCES local_city_designs(design_key),uploader_id bigint NOT NULL REFERENCES characters(id),
          file_name text NOT NULL,content_type text NOT NULL CHECK(content_type IN ('image/jpeg','image/png')),image bytea NOT NULL,
          revision text NOT NULL,uploaded_ms bigint NOT NULL);
        """;
    public const int MaxSlot=16;
    public string Connection {get;}
    private readonly Func<long> _now;
    public LocalCityDesignStore(string connection,Func<long>? now=null)
    {
        Connection=connection;_now=now??(()=>DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        using var db=Open();
        using(var lk=new NpgsqlCommand("SELECT pg_advisory_lock(726519091)",db))lk.ExecuteScalar();
        try{using var c=new NpgsqlCommand(SchemaSql,db);c.ExecuteNonQuery();}
        finally{using var un=new NpgsqlCommand("SELECT pg_advisory_unlock(726519091)",db);un.ExecuteScalar();}
    }
    public long NowMs=>_now();
    private NpgsqlConnection Open(){var db=new NpgsqlConnection(Connection);db.Open();return db;}
    private static NpgsqlCommand Cmd(NpgsqlConnection db,string sql,params object[] args)
    {var c=new NpgsqlCommand(sql,db);foreach(var a in args)c.Parameters.Add(new NpgsqlParameter{Value=a});return c;}
    public static string NewKey()=>Convert.ToHexString(RandomNumberGenerator.GetBytes(6)).ToLowerInvariant();
    public static bool ValidKey(string? key)=>key is not null && Regex.IsMatch(key,"^[0-9a-f]{12}$");

    public string? CharacterName(long character)
    {
        using var db=Open();
        using var c=Cmd(db,"SELECT name FROM characters WHERE id=$1",character);
        return c.ExecuteScalar() is string name?name:null;
    }

    // One entry per (uploader, slot): a new upload of the same slot replaces data, title and source and keeps the key.
    public LocalCityDesignUpsert Upsert(long uploader,int slot,string source,string title,string name,byte[] payload,int buildings)
    {
        if(slot is < 1 or > MaxSlot)throw new ArgumentException("Layout slot out of range");
        var now=_now();
        using var db=Open();
        using var tx=db.BeginTransaction();
        string? existing;
        using(var c=Cmd(db,"SELECT design_key FROM local_city_designs WHERE uploader_id=$1 AND slot=$2 FOR UPDATE",uploader,slot))
        {c.Transaction=tx;existing=c.ExecuteScalar() as string;}
        var key=existing;
        if(key is null)
        {
            for(var attempt=0;attempt<8 && key is null;attempt++)
            {
                var candidate=NewKey();
                using var probe=Cmd(db,"SELECT 1 FROM local_city_designs WHERE design_key=$1",candidate);probe.Transaction=tx;
                if(probe.ExecuteScalar() is null)key=candidate;
            }
            if(key is null)throw new InvalidOperationException("No free city design key");
            using var ins=Cmd(db,"INSERT INTO local_city_designs(design_key,uploader_id,slot,source,title,uploader_name,payload,building_count,revision,created_ms,updated_ms) VALUES($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$10)",
                key,uploader,slot,source,title,name,payload,buildings,LocalCityDesignService.Revision,now);
            ins.Transaction=tx;ins.ExecuteNonQuery();
        }
        else
        {
            using var upd=Cmd(db,"UPDATE local_city_designs SET source=$2,title=$3,uploader_name=$4,payload=$5,building_count=$6,revision=$7,updated_ms=$8 WHERE design_key=$1",
                key,source,title,name,payload,buildings,LocalCityDesignService.Revision,now);
            upd.Transaction=tx;upd.ExecuteNonQuery();
        }
        tx.Commit();
        return new(Find(key)!,existing is null);
    }

    private const string Select="""
        SELECT d.design_key,d.uploader_id,d.slot,d.source,d.title,d.uploader_name,d.payload,d.building_count,
          (SELECT count(*) FROM local_city_design_actions a WHERE a.design_key=d.design_key AND a.actor_id<>d.uploader_id),
          (SELECT count(*) FROM local_city_design_actions a WHERE a.design_key=d.design_key AND a.actor_id<>d.uploader_id AND a.created_ms>=$1),
          (SELECT count(*) FROM local_city_design_actions a WHERE a.design_key=d.design_key AND a.actor_id<>d.uploader_id AND a.created_ms>=$2),
          d.created_ms,d.updated_ms,
          (SELECT c.uploaded_ms FROM local_city_design_covers c WHERE c.design_key=d.design_key)
        FROM local_city_designs d
        """;
    private static LocalCityDesign Read(NpgsqlDataReader r)=>new(r.GetString(0),r.GetInt64(1),r.GetInt32(2),r.GetString(3),r.GetString(4),r.GetString(5),
        (byte[])r.GetValue(6),r.GetInt32(7),r.GetInt64(8),r.GetInt64(9),r.GetInt64(10),r.GetInt64(11),r.GetInt64(12),r.IsDBNull(13)?null:r.GetInt64(13));

    // local-forum-sdk-v1: one cover per design; a new upload replaces it (the version in the cover URL changes with uploaded_ms).
    public long SetCover(string key,long uploader,string fileName,string contentType,byte[] image)
    {
        var now=_now();
        using var db=Open();
        using var c=Cmd(db,"""
            INSERT INTO local_city_design_covers(design_key,uploader_id,file_name,content_type,image,revision,uploaded_ms) VALUES($1,$2,$3,$4,$5,$6,$7)
            ON CONFLICT(design_key) DO UPDATE SET uploader_id=$2,file_name=$3,content_type=$4,image=$5,revision=$6,
              uploaded_ms=GREATEST($7,local_city_design_covers.uploaded_ms+1)
            RETURNING uploaded_ms
            """,key,uploader,fileName,contentType,image,LocalForumSdk.Revision,now);
        return Convert.ToInt64(c.ExecuteScalar(),CultureInfo.InvariantCulture);
    }
    public LocalCityDesignCover? Cover(string? key)
    {
        if(!ValidKey(key))return null;
        using var db=Open();
        using var c=Cmd(db,"SELECT design_key,uploader_id,file_name,content_type,image,uploaded_ms FROM local_city_design_covers WHERE design_key=$1",key!);
        using var r=c.ExecuteReader();
        return r.Read()?new(r.GetString(0),r.GetInt64(1),r.GetString(2),r.GetString(3),(byte[])r.GetValue(4),r.GetInt64(5)):null;
    }
    private object[] Windows(){var now=_now();return[now-86_400_000L,now-7*86_400_000L];}

    public LocalCityDesign? Find(string? key)
    {
        if(!ValidKey(key))return null;
        using var db=Open();
        var w=Windows();
        using var c=Cmd(db,Select+" WHERE d.design_key=$3",w[0],w[1],key!);
        using var r=c.ExecuteReader();
        return r.Read()?Read(r):null;
    }

    // Keyword "" = the most popular entries (recommendation tiles); otherwise a case-insensitive match on title, uploader name, key
    // or the uploader's PlayerId. Order: heat, then newest.
    public IReadOnlyList<LocalCityDesign> Search(string keyword,int limit)
    {
        keyword=(keyword??"").Trim();
        using var db=Open();
        var w=Windows();
        var sql=Select+(keyword.Length==0?"":" WHERE strpos(lower(d.title),lower($3))>0 OR strpos(lower(d.uploader_name),lower($3))>0 OR d.design_key=lower($3) OR (1000000+d.uploader_id)::text=$3")+
            " ORDER BY 9 DESC,d.updated_ms DESC,d.design_key LIMIT "+Math.Clamp(limit,0,200).ToString(CultureInfo.InvariantCulture);
        using var c=keyword.Length==0?Cmd(db,sql,w[0],w[1]):Cmd(db,sql,w[0],w[1],keyword);
        using var r=c.ExecuteReader();
        var list=new List<LocalCityDesign>();
        while(r.Read())list.Add(Read(r));
        return list;
    }

    // Copy (1) / share (2) of a design. Returns the design and the uploader's new interaction count when another player copied it.
    public (LocalCityDesign? Design,long? Interactions) Act(string? key,long actor,int action)
    {
        if(action is not (1 or 2) || Find(key) is not { } design)return(null,null);
        var now=_now();
        using var db=Open();
        using var tx=db.BeginTransaction();
        using(var c=Cmd(db,"INSERT INTO local_city_design_actions(design_key,actor_id,action,created_ms) VALUES($1,$2,$3,$4)",design.Key,actor,action,now))
        {c.Transaction=tx;c.ExecuteNonQuery();}
        long? interactions=null;
        if(action==1 && actor!=design.Uploader)
        {
            using var c=Cmd(db,"""
                INSERT INTO local_city_design_players(character_id,interactions,updated_ms) VALUES($1,1,$2)
                ON CONFLICT(character_id) DO UPDATE SET interactions=local_city_design_players.interactions+1,updated_ms=$2
                RETURNING interactions
                """,design.Uploader,now);
            c.Transaction=tx;interactions=Convert.ToInt64(c.ExecuteScalar(),CultureInfo.InvariantCulture);
        }
        tx.Commit();
        return(Find(design.Key),interactions);
    }

    public long Interactions(long character)
    {
        using var db=Open();
        using var c=Cmd(db,"SELECT interactions FROM local_city_design_players WHERE character_id=$1",character);
        return c.ExecuteScalar() is long n?n:0;
    }
    public long ClaimInteractions(long character)
    {
        using var db=Open();
        using var c=Cmd(db,"UPDATE local_city_design_players SET interactions=0,updated_ms=$2 WHERE character_id=$1 RETURNING 1",character,_now());
        c.ExecuteScalar();
        return 0;
    }

    public void SetSlot(long character,int slot,string key)
    {
        if(slot is < 0 or > MaxSlot)throw new ArgumentException("Layout slot out of range");
        using var db=Open();
        using var c=Cmd(db,"""
            INSERT INTO local_city_design_slots(character_id,slot,design_key,updated_ms) VALUES($1,$2,$3,$4)
            ON CONFLICT(character_id,slot) DO UPDATE SET design_key=$3,updated_ms=$4
            """,character,slot,key,_now());
        c.ExecuteNonQuery();
    }
    public IReadOnlyDictionary<int,string> Slots(long character)
    {
        using var db=Open();
        using var c=Cmd(db,"SELECT slot,design_key FROM local_city_design_slots WHERE character_id=$1 AND design_key<>'' ORDER BY slot",character);
        using var r=c.ExecuteReader();
        var map=new Dictionary<int,string>();
        while(r.Read())map[r.GetInt32(0)]=r.GetString(1);
        return map;
    }
    public void SetEnabledSlot(long character,int slot)
    {
        if(slot is < 0 or > MaxSlot)throw new ArgumentException("Layout slot out of range");
        using var db=Open();
        using var c=Cmd(db,"""
            INSERT INTO local_city_design_players(character_id,enabled_slot,updated_ms) VALUES($1,$2,$3)
            ON CONFLICT(character_id) DO UPDATE SET enabled_slot=$2,updated_ms=$3
            """,character,slot,_now());
        c.ExecuteNonQuery();
    }
    public int? EnabledSlot(long character)
    {
        using var db=Open();
        using var c=Cmd(db,"SELECT enabled_slot FROM local_city_design_players WHERE character_id=$1",character);
        return c.ExecuteScalar() is int n?n:null;
    }
}

public static class LocalCityDesignService
{
    public const string Revision="local-city-design-v1";
    public const int Ok=1,BadParam=4,NotFound=10724; // .ErrorCode CityDesignNotFound
    public const int ActionCopy=1,ActionShare=2;     // .CityDesignAction
    public static LocalCityDesignStore? Current {get;set;}
    public static LocalCityDesignSettings? Settings {get;set;}=LocalCityDesignSettings.Current;
    public static readonly string[] Apis=["ApiCityDesignSearchReq","ApiCityDesignGetDetailReq","ApiCityDesignCommunityShareReq",
        "ApiCityDesignActionReq","ApiCityDesignInteractionClaimReq","ApiCityDesignGetSlotInfoReq","ApiCityDesignSetSlotInfoReq","ApiSetLayoutSlotReq"];
    public static bool Handles(string? api)=>Current is not null && Settings is not null && api is not null && Apis.Contains(api);

    public static string Title(string name,int slot)=>(name.Length>0?name:"?")+" #"+slot.ToString(CultureInfo.InvariantCulture);

    // Layout JSON of the client (CityBuildEditor protos 70/72): object with a Buildings list; PlayerId is set to the uploader.
    public static (JsonObject? Doc,string? Error) ParseLayout(byte[]? data,int maxBytes,long character)
    {
        if(data is null || data.Length==0)return(null,"layout data missing");
        if(data.Length>maxBytes)return(null,"layout of "+data.Length+" bytes");
        JsonObject doc;
        try{doc=JsonNode.Parse(data)?.AsObject()??throw new InvalidDataException("empty");}
        catch(Exception error) when(error is JsonException or InvalidOperationException or InvalidDataException){return(null,"layout is no JSON object");}
        if(doc["Buildings"] is not JsonArray)return(null,"layout without Buildings");
        doc["PlayerId"]=character+1_000_000;
        return(doc,null);
    }

    public static LocalCityDesignUpsert Publish(LocalCityDesignStore store,long character,int slot,JsonObject doc,string source)
    {
        var name=store.CharacterName(character)??(doc["Name"] is JsonValue v && v.TryGetValue<string>(out var n)?n:"");
        var payload=Encoding.UTF8.GetBytes(doc.ToJsonString());
        return store.Upsert(character,slot,source,Title(name,slot),name,payload,((JsonArray)doc["Buildings"]!).Count);
    }

    // local-share-v1 2156 (editor -> share layout): with publishLayoutShares the same slot is published (or updated) as well.
    public static void PublishShared(long character,int index,JsonObject doc,Action<string> log)
    {
        if(Current is not { } store || Settings is not { PublishLayoutShares:true })return;
        if(index is < 1 or > LocalCityDesignStore.MaxSlot){log("City design not published: layout slot "+index+" out of range");return;}
        try
        {
            var result=Publish(store,character,index,(JsonObject)doc.DeepClone(),"chat-share");
            log("City design "+(result.Created?"published":"updated")+": key "+result.Design.Key+" slot "+index+" of character "+character+
                " from a layout share ("+result.Design.Buildings+" buildings, title \""+result.Design.Title+"\")");
        }
        catch(Exception error) when(error is InvalidDataException or InvalidOperationException or ArgumentException or NpgsqlException)
        {log("City design publish failed: "+error.GetType().Name+" "+error.Message);}
    }

    private static Dictionary<string,object?> Result(LocalCityDesign d)=>new()
    {
        ["Key"]=d.Key,["Uploader"]=d.Uploader+1_000_000,["CoverUrl"]=LocalForumSdk.CoverUrl(d)??"",["PostId"]=0L,["IsPreset"]=false,["Heat"]=d.Heat,
        ["Title"]=d.Title,["Name"]=d.Name,["Avatar"]=LocalAvatarStore.Current?.Effective(d.Uploader)??""
    };
    public static Dictionary<string,object?> Detail(LocalCityDesign d,long serverId)=>new()
    {
        ["Key"]=d.Key,["Uploader"]=d.Uploader+1_000_000,["Data"]=d.Payload,["Era"]=0,["ServerId"]=(int)serverId,
        ["Popularity"]=d.Heat,["DailyPop"]=d.DailyHeat,["WeeklyPop"]=d.WeeklyHeat,["Title"]=d.Title,["IsPreset"]=false,["PostId"]=0L
    };
    public static byte[] InteractionNtf(VersionedProtocolAdapter protocol,long count)=>
        protocol.Frame("ApiCityDesignInteractionNtf",new Dictionary<string,object?>{["Count"]=count});
    public static byte[]? LoginNtf(VersionedProtocolAdapter protocol,long character)=>
        Current is { } store && store.Interactions(character) is > 0 and var n?InteractionNtf(protocol,n):null;

    public sealed record Outcome(byte[]? Reply,long? NotifyCharacter=null,byte[]? Notification=null);

    // Reply null: the client sends the request without a callback (8315/8317); nothing is answered.
    public static Outcome Reply(VersionedProtocolAdapter protocol,VersionedProtocolAdapter.GatewayFrame frame,long character,Action<string> log)
    {
        var store=Current??throw new InvalidOperationException(Revision+" not enabled");
        var settings=Settings??throw new InvalidOperationException(Revision+" not configured");
        var f=frame.Fields??new Dictionary<string,object?>();
        byte[] Comm(int code)=>protocol.Frame("ApiCommAck",new Dictionary<string,object?>{["Api"]=frame.ApiId,["Code"]=code});
        if(!frame.PayloadFullyKnown || frame.PayloadHasDuplicateScalars)return new(Comm(BadParam));
        switch(frame.ApiName)
        {
            case "ApiCityDesignSearchReq":
            {
                var keyword=f.GetValueOrDefault("Keyword") as string??"";
                var found=store.Search(keyword,keyword.Trim().Length==0?settings.RecommendCount:settings.MaxResults);
                log("City design search by character "+character+": keyword \""+keyword.Trim()+"\" -> "+found.Count+" result(s)"+
                    (found.Count>0?" ["+string.Join(", ",found.Select(d=>d.Key+" \""+d.Title+"\" heat "+d.Heat))+"]":""));
                return new(protocol.Frame("ApiCityDesignSearchAck",new Dictionary<string,object?>{["Results"]=found.Select(d=>(object)Result(d)).ToArray()}));
            }
            case "ApiCityDesignGetDetailReq":
            {
                var key=f.GetValueOrDefault("Key") as string;
                if(store.Find(key) is not { } design)
                {
                    log("City design detail not found: key "+(LocalCityDesignStore.ValidKey(key)?key:"\""+(key??"")+"\" (no local design; presets are not served)")+" for character "+character);
                    return new(Comm(NotFound));
                }
                var serverId=JsonNode.Parse(design.Payload)?["ServerId"] is JsonValue sv && sv.TryGetValue<long>(out var s)?s:1;
                log("City design detail: key "+design.Key+" of character "+design.Uploader+" opened by character "+character+" ("+design.Buildings+" buildings, heat "+design.Heat+")");
                return new(protocol.Frame("ApiCityDesignGetDetailAck",Detail(design,serverId)));
            }
            case "ApiCityDesignCommunityShareReq":
            {
                var index=f.GetValueOrDefault("Index") is int i?i:0;
                if(index is < 1 or > LocalCityDesignStore.MaxSlot){log("City design upload refused: slot "+index);return new(Comm(BadParam));}
                var (doc,error)=ParseLayout(f.GetValueOrDefault("Data") as byte[],settings.MaxLayoutBytes,character);
                if(doc is null){log("City design upload refused: "+error);return new(Comm(BadParam));}
                var result=Publish(store,character,index,doc,"community");
                log("City design "+(result.Created?"published":"updated")+": key "+result.Design.Key+" slot "+index+" of character "+character+
                    " from an upload ("+result.Design.Buildings+" buildings, title \""+result.Design.Title+"\")");
                LocalForumSdk.NoteUpload(character,result.Design.Key,store.NowMs,log); // local-forum-sdk-v1: the cover upload follows
                return new(protocol.Frame("ApiCityDesignCommunityShareAck",new Dictionary<string,object?>{["Key"]=result.Design.Key}));
            }
            case "ApiCityDesignActionReq":
            {
                var key=f.GetValueOrDefault("Key") as string;
                var action=f.GetValueOrDefault("Action") is int a?a:0;
                var (design,interactions)=store.Act(key,character,action);
                if(design is null){log("City design action ignored: key "+(LocalCityDesignStore.ValidKey(key)?key:"(invalid)")+" action "+action+" by character "+character);return new(null);}
                log("City design "+(action==ActionCopy?"copy":"share")+": key "+design.Key+" of character "+design.Uploader+" by character "+character+
                    ", heat "+design.Heat+(interactions is { } n?", interactions of character "+design.Uploader+" now "+n:""));
                return interactions is { } count?new(null,design.Uploader,InteractionNtf(protocol,count)):new(null);
            }
            case "ApiCityDesignInteractionClaimReq":
                store.ClaimInteractions(character);
                log("City design interactions claimed by character "+character);
                return new(null);
            case "ApiCityDesignGetSlotInfoReq":
            {
                var slots=store.Slots(character);
                var asked=(f.GetValueOrDefault("Slots") as IEnumerable<object?>)?.OfType<int>().ToHashSet()??[];
                var list=slots.Where(p=>asked.Count==0 || asked.Contains(p.Key))
                    .Select(p=>(object)new Dictionary<string,object?>{["Slot"]=p.Key,["Key"]=p.Value,["PostId"]=0L}).ToArray();
                log("City design slot info for character "+character+": "+list.Length+" slot(s) with a design key");
                return new(protocol.Frame("ApiCityDesignGetSlotInfoAck",new Dictionary<string,object?>{["Slots"]=list}));
            }
            case "ApiCityDesignSetSlotInfoReq":
            {
                var slot=f.GetValueOrDefault("Slot") is int s?s:-1;
                var key=f.GetValueOrDefault("Key") as string??"";
                if(slot is < 0 or > LocalCityDesignStore.MaxSlot || key.Length>0 && !LocalCityDesignStore.ValidKey(key))
                {log("City design slot refused: slot "+slot+" key \""+key+"\" of character "+character);return new(Comm(BadParam));}
                store.SetSlot(character,slot,key);
                log("City design slot "+slot+" of character "+character+" -> "+(key.Length>0?"key "+key:"no design"));
                return new(Comm(Ok));
            }
            case "ApiSetLayoutSlotReq":
            {
                var slot=f.GetValueOrDefault("Slot") is int s?s:-1;
                if(slot is < 0 or > LocalCityDesignStore.MaxSlot){log("Active layout slot refused: "+slot);return new(Comm(BadParam));}
                store.SetEnabledSlot(character,slot);
                log("Active layout slot of character "+character+" -> "+slot);
                return new(Comm(Ok));
            }
        }
        return new(Comm(BadParam));
    }
}
