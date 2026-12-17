using System.Globalization;
using System.Text.Json;
using Npgsql;
using Rok.ProtocolInputs;

// Own rule local-avatars-v1 (docs/local-rules/items.md, "Avatar und Avatarrahmen"). Section "avatars" of ROK_LOCAL_GAME_RULES:
//   {"enabled":true,"revision":"local-avatars-v1"}
// Requires "itemUse" and "citySkins" (unlocks are skins of the categories avatar/avatarframe, LocalSkinCategories.Collections).
// Client (1.1.12.20): profile portrait -> UIObjectSkinManageMainPage (fn 4 opens, RequestAllUrl = ApiGetSkinInstructionUrlReq;
// fn 81 avatar / fn 82 frame -> AvatarHandler.ChangeAvatarReq = ApiReAvatarReq{Avatar}, fn 84 OnChangeAvatarAck: CommAck Code 1 ->
// PlayerInfoHandler.SetNewAvatar). The avatar string is the saved JSON {"avatar":"<avatar_player.Url>","avatarFrame":"<frame Url|null>"}
// (AvatarHandler protos 22-24); an avatar_player row with WithFrame > 0 carries its own frame ("null"). Rows with NeedUnlock 1
// need the owned skin (SkinID) of category avatar (skin_Skin) or avatarframe (skin_Avatarframe): AvatarHandler proto 2/0 fills
// UnLockedAvatar/UnLockedAvatarFrame from SkinHandler's own skins, fn 81/82 refuse locked entries locally.
// Other players see the string wherever the server sends an Avatar (mail SenderInfo, PlayerInfoAck, rankings, alliance
// members, scout reports); the LGIM user detail splits it into snapInfo.avatar_url and PBIMUserDetailInfo.avatar_frame_url
// (field 2, LGIMHelperUser proto 5 -> UIHelper.SetChatAvatars GenAvatarSavedJson).
public sealed record LocalAvatarSettings(string Revision)
{
    public const string Prefix="local-avatars-";
    public static LocalAvatarSettings? Current {get;}=Load(Environment.GetEnvironmentVariable("ROK_LOCAL_GAME_RULES"));
    public static LocalAvatarSettings? Load(string? path)
    {
        if(string.IsNullOrWhiteSpace(path))return null;
        using var doc=JsonDocument.Parse(File.ReadAllBytes(path));
        return Parse(doc.RootElement);
    }
    public static LocalAvatarSettings? Parse(JsonElement root)
    {
        if(!root.TryGetProperty("avatars",out var s) || !s.GetProperty("enabled").GetBoolean())return null;
        var revision=s.GetProperty("revision").GetString()??"";
        if(!revision.StartsWith(Prefix,StringComparison.Ordinal))throw new InvalidDataException("Avatar revision must start with "+Prefix);
        return new(revision);
    }
}

// One avatar_player row (Avatar = file name) or avatar_avatarFrame row (AvatarFrame = file name).
public sealed record LocalAvatarEntry(string Name,string Url,int SkinId,bool NeedUnlock,bool WithFrame);

public sealed class LocalAvatarRules
{
    public IReadOnlyDictionary<string,LocalAvatarEntry> Avatars {get;}
    public IReadOnlyDictionary<string,LocalAvatarEntry> Frames {get;}
    public IReadOnlyDictionary<int,string> CivilizationDefaults {get;}
    public string DefaultFrame {get;}
    public LocalAvatarRules(VerifiedNativeRuleInput input):this(name=>input.Table(name)){}
    public LocalAvatarRules(Func<string,Dictionary<string,JsonElement>[]> table)
    {
        static int I(Dictionary<string,JsonElement> r,string k)=>r.TryGetValue(k,out var v) && v.ValueKind==JsonValueKind.Number?(int)v.GetDouble():0;
        static string S(Dictionary<string,JsonElement> r,string k)=>r.TryGetValue(k,out var v) && v.ValueKind==JsonValueKind.String?v.GetString()??"":"";
        var avatars=new Dictionary<string,LocalAvatarEntry>(StringComparer.Ordinal);
        foreach(var r in table("avatar_player"))
            avatars[Stem(S(r,"Url"))]=new(S(r,"Avatar"),S(r,"Url"),I(r,"SkinID"),I(r,"NeedUnlock")>0,I(r,"WithFrame")>0);
        // AvatarHandler proto 1: only rows with Enable == 1 enter InnerAvatarFrameList (the selectable frames).
        var frames=new Dictionary<string,LocalAvatarEntry>(StringComparer.Ordinal);
        foreach(var r in table("avatar_avatarFrame").Where(r=>I(r,"Enable")==1))
            frames[Stem(S(r,"Url"))]=new(S(r,"AvatarFrame"),S(r,"Url"),I(r,"SkinID"),I(r,"NeedUnlock")>0,false);
        Avatars=avatars;Frames=frames;
        CivilizationDefaults=table("avatar_default").ToDictionary(r=>I(r,"CivID"),r=>S(r,"Avatar"));
        // AvatarHandler proto 18 GetDefaultAvatarFrameUrl: avatar_defaultAvatarFrame[1].AvatarFrame.
        DefaultFrame=table("avatar_defaultAvatarFrame").Select(r=>S(r,"AvatarFrame")).Single();
        if(DefaultFrame!="http://imimg.lilithcdn.com/roc/img_ProfileBg220x220_a.png" || !Frames.TryGetValue(Stem(DefaultFrame),out var df) || df.NeedUnlock ||
           Avatars.GetValueOrDefault("img_player_head_Ryu_1") is not {SkinId:1009,NeedUnlock:true,WithFrame:true} ||
           Avatars.GetValueOrDefault("img_player_head01") is not {SkinId:0,NeedUnlock:false,WithFrame:false} ||
           Frames.GetValueOrDefault("img_AvatarFrame_1") is not {SkinId:2001,NeedUnlock:true} ||
           CivilizationDefaults.GetValueOrDefault(1)!=LocalAvatar.ForCivilization(1) || Avatars.Values.Any(a=>a.Url.Contains('"') || a.Url.Contains('\\')))
            throw new InvalidDataException("Original avatar tables differ (avatar_player/avatar_avatarFrame/avatar_default)");
    }
    // AvatarHandler proto 26 GetFileNameFromUrl: last path segment without ".png".
    public static string Stem(string? url)
    {
        if(string.IsNullOrEmpty(url))return "";
        var name=url[(url.LastIndexOf('/')+1)..];
        return name.EndsWith(".png",StringComparison.Ordinal)?name[..^4]:name;
    }
    public string CivilizationAvatar(int civilization)=>CivilizationDefaults.TryGetValue(civilization,out var url) && civilization>0?url:LocalAvatar.ForCivilization(civilization);
}

public sealed record LocalAvatarChange(int Code,string? Avatar);

public sealed class LocalAvatarStore
{
    public const int Ok=1,BadParam=4,Forbidden=8,SkinNotOwned=13840;
    public static LocalAvatarStore? Current {get;set;}
    public LocalAvatarSettings Settings {get;}
    public LocalAvatarRules Rules {get;}
    public LocalCitySkinStore Skins {get;}
    private readonly string _connection;
    private readonly TimeProvider _clock;
    private readonly Dictionary<long,(string Avatar,long Ms)> _cache=new();
    private const long CacheMs=5000;
    public LocalAvatarStore(string connection,LocalAvatarSettings settings,LocalAvatarRules rules,LocalCitySkinStore skins,TimeProvider? clock=null)
    {
        if(!skins.Rules.Avatars)throw new InvalidDataException("local-avatars-v1 requires city skin rules with the avatar categories");
        Settings=settings;Rules=rules;Skins=skins;_clock=clock??TimeProvider.System;
        var c=new NpgsqlConnectionStringBuilder(connection);
        if(c.Host!="127.0.0.1" || string.IsNullOrWhiteSpace(c.Password))throw new ArgumentException("Authenticated loopback avatar storage required");
        _connection=c.ToString();
        using var db=Open();using var tx=db.BeginTransaction();
        Exec(db,tx,"SELECT pg_advisory_xact_lock(726519431)");
        Exec(db,tx,"""
            CREATE TABLE IF NOT EXISTS local_avatars(
              character_id bigint PRIMARY KEY REFERENCES characters(id),avatar text NOT NULL,revision text NOT NULL,updated_ms bigint NOT NULL);
            CREATE TABLE IF NOT EXISTS local_avatar_favorites(
              character_id bigint NOT NULL REFERENCES characters(id),url text NOT NULL,fav_s bigint NOT NULL,PRIMARY KEY(character_id,url));
            """);
        tx.Commit();
    }
    public long NowMs=>_clock.GetUtcNow().ToUnixTimeMilliseconds();
    public NpgsqlConnection Open(){var db=new NpgsqlConnection(_connection);db.Open();return db;}

    private bool Owns(IReadOnlyList<LocalOwnedSkin> owned,int skinId,long now)=>owned.Any(s=>s.SkinId==skinId && s.Valid(now));

    // ApiReAvatarReq{Avatar,ByGM,ProhibitedTime}: only built-in avatars/frames of the original tables; locked ones need the
    // owned skin. The stored string uses the table URLs (avatar first, as GenAvatarSavedJson).
    public LocalAvatarChange Change(long character,string? avatar,bool byGm)
    {
        if(byGm)return new(Forbidden,null);
        var (a,f)=LocalAvatar.Split(avatar);
        if(a is null || !Rules.Avatars.TryGetValue(LocalAvatarRules.Stem(a),out var face))return new(BadParam,null);
        var now=NowMs;
        var owned=Skins.Owned(character);
        if(face.NeedUnlock && !Owns(owned,face.SkinId,now))return new(SkinNotOwned,null);
        string frameUrl;
        if(face.WithFrame)
        {
            // UIObjectSkinManageMainPage fn 81: an avatar with its own frame is always sent with "null".
            if(f is not (null or "null"))return new(BadParam,null);
            frameUrl="null";
        }
        else if(f is null)frameUrl=Rules.DefaultFrame;
        else
        {
            if(f=="null" || !Rules.Frames.TryGetValue(LocalAvatarRules.Stem(f),out var frame))return new(BadParam,null);
            if(frame.NeedUnlock && !Owns(owned,frame.SkinId,now))return new(SkinNotOwned,null);
            frameUrl=frame.Url;
        }
        var json=LocalAvatar.Json(face.Url,frameUrl);
        using var db=Open();using var tx=db.BeginTransaction();
        if(Scalar(db,tx,"SELECT id FROM characters WHERE id=$1 FOR UPDATE",character) is not long){tx.Rollback();return new(Forbidden,null);}
        Exec(db,tx,"""
            INSERT INTO local_avatars(character_id,avatar,revision,updated_ms) VALUES($1,$2,$3,$4)
            ON CONFLICT(character_id) DO UPDATE SET avatar=excluded.avatar,revision=excluded.revision,updated_ms=excluded.updated_ms
            """,character,json,Settings.Revision,now);
        tx.Commit();
        lock(_cache)_cache.Remove(character);
        return new(Ok,json);
    }

    // Current avatar string of a character as every viewer gets it: the stored choice, with an expired/lost unlock falling back
    // to the civilization default avatar (avatar_default) and/or the default frame (lazy, nothing is rewritten). Without a
    // stored choice: the civilization default URL (local-avatar-v1).
    public string? Effective(long character)
    {
        var now=NowMs;
        lock(_cache)if(_cache.TryGetValue(character,out var hit) && now-hit.Ms<CacheMs)return hit.Avatar;
        string? stored;int civilization;
        using(var db=Open())
        {
            using var c=Cmd(db,null,"SELECT c.civilization,a.avatar FROM characters c LEFT JOIN local_avatars a ON a.character_id=c.id WHERE c.id=$1",character);
            using var r=c.ExecuteReader();
            if(!r.Read())return null;
            civilization=r.IsDBNull(0)?1:Convert.ToInt32(r.GetValue(0),CultureInfo.InvariantCulture);
            stored=r.IsDBNull(1)?null:r.GetString(1);
        }
        var result=stored is null?Rules.CivilizationAvatar(civilization):Resolve(character,stored,civilization,now);
        lock(_cache)_cache[character]=(result,now);
        return result;
    }
    private string Resolve(long character,string stored,int civilization,long now)
    {
        var (a,f)=LocalAvatar.Split(stored);
        if(a is null || !Rules.Avatars.TryGetValue(LocalAvatarRules.Stem(a),out var face))return Rules.CivilizationAvatar(civilization);
        LocalAvatarEntry? frame=f is null or "null"?null:Rules.Frames.GetValueOrDefault(LocalAvatarRules.Stem(f));
        if(!face.NeedUnlock && frame is not {NeedUnlock:true})return stored;
        var owned=Skins.Owned(character);
        var faceUrl=face.Url;var frameUrl=face.WithFrame?"null":frame?.Url??Rules.DefaultFrame;
        if(face.NeedUnlock && !Owns(owned,face.SkinId,now))
        {
            faceUrl=Rules.CivilizationAvatar(civilization);
            if(face.WithFrame)frameUrl=Rules.DefaultFrame;
        }
        if(frame is {NeedUnlock:true} && !Owns(owned,frame.SkinId,now))frameUrl=Rules.DefaultFrame;
        return LocalAvatar.Json(faceUrl,frameUrl);
    }
    public string? Stored(long character)
    {
        using var db=Open();
        return Scalar(db,null,"SELECT avatar FROM local_avatars WHERE character_id=$1",character) as string;
    }

    // ApiSystemAvatarFavoriteReq{Url,Cancel} (SkinHandler proto 192): favourite built-in avatars; SkinsListAck.SystemAvatarFavs
    // {Url,FavTime} (seconds, SkinHandler proto 190) at the next login.
    public int Favorite(long character,string? url,bool cancel)
    {
        if(url is null || !Rules.Avatars.TryGetValue(LocalAvatarRules.Stem(url),out var face) || face.Url!=url)return BadParam;
        using var db=Open();
        if(cancel)Exec(db,null,"DELETE FROM local_avatar_favorites WHERE character_id=$1 AND url=$2",character,url);
        else Exec(db,null,"""
            INSERT INTO local_avatar_favorites(character_id,url,fav_s) VALUES($1,$2,$3)
            ON CONFLICT(character_id,url) DO UPDATE SET fav_s=excluded.fav_s
            """,character,url,NowMs/1000);
        return Ok;
    }
    public object[] Favorites(long character)
    {
        using var db=Open();
        using var c=Cmd(db,null,"SELECT url,fav_s FROM local_avatar_favorites WHERE character_id=$1 ORDER BY fav_s,url",character);
        using var r=c.ExecuteReader();
        var list=new List<object>();
        while(r.Read())list.Add(new Dictionary<string,object?>{["Url"]=r.GetString(0),["FavTime"]=r.GetInt64(1)});
        return list.ToArray();
    }

    private static NpgsqlCommand Cmd(NpgsqlConnection db,NpgsqlTransaction? tx,string sql,params object[] values)
    {var c=new NpgsqlCommand(sql,db,tx);foreach(var v in values)c.Parameters.AddWithValue(v);return c;}
    private static void Exec(NpgsqlConnection db,NpgsqlTransaction? tx,string sql,params object[] values){using var c=Cmd(db,tx,sql,values);c.ExecuteNonQuery();}
    private static object? Scalar(NpgsqlConnection db,NpgsqlTransaction? tx,string sql,params object[] values)
    {using var c=Cmd(db,tx,sql,values);var v=c.ExecuteScalar();return v is DBNull?null:v;}
}

// Wire of local-avatars-v1: the three avatar requests and the own avatar in LoginAck / PlayerInfoAck.
public sealed class LocalAvatarWire(VersionedProtocolAdapter protocol,LocalAvatarStore store)
{
    public LocalAvatarStore Store=>store;
    public static bool Handles(VersionedProtocolAdapter.GatewayFrame frame)=>
        LocalAvatarStore.Current is not null && frame.ApiName is "ApiReAvatarReq" or "ApiGetSkinInstructionUrlReq" or "ApiSystemAvatarFavoriteReq";
    public byte[] Ack(int api,int code)=>protocol.Frame("ApiCommAck",new Dictionary<string,object?>{["Api"]=api,["Code"]=code});
    // Fallback when a request fails unexpectedly: still answered (no client timeout).
    public byte[] Fallback(VersionedProtocolAdapter.GatewayFrame frame)=>frame.ApiName=="ApiGetSkinInstructionUrlReq"
        ?protocol.Frame("ApiGetSkinInstructionUrlAck",new Dictionary<string,object?>{["Urls"]=Array.Empty<object>()}):Ack(frame.ApiId,LocalAvatarStore.Forbidden);
    public byte[] Reply(VersionedProtocolAdapter.GatewayFrame frame,long character)
    {
        var f=frame.Fields??new Dictionary<string,object?>();
        switch(frame.ApiName)
        {
            case "ApiGetSkinInstructionUrlReq":
                // AvatarHandler proto 61: instruction links of locked skins (opened with eng.OpenURL); none on this server.
                return protocol.Frame("ApiGetSkinInstructionUrlAck",new Dictionary<string,object?>{["Urls"]=Array.Empty<object>()});
            case "ApiSystemAvatarFavoriteReq":
                if(!frame.PayloadFullyKnown)return Ack(frame.ApiId,LocalAvatarStore.BadParam);
                return Ack(frame.ApiId,store.Favorite(character,f.GetValueOrDefault("Url") as string,f.GetValueOrDefault("Cancel") is true));
            default:
                if(!frame.PayloadFullyKnown)return Ack(frame.ApiId,LocalAvatarStore.BadParam);
                var change=store.Change(character,f.GetValueOrDefault("Avatar") as string,f.GetValueOrDefault("ByGM") is true);
                return Ack(frame.ApiId,change.Code);
        }
    }

    // ApiLoginAck.Avatar and ApiPlayerInfoAck.Player.Avatar (own profile -> UserHandler.GetPlayerAvatar*, foreign profiles):
    // the legacy dispatcher sends "1". Only exactly reproducible frames are rewritten (no unknown field can be lost).
    public byte[] Prepare(byte[] bytes,long me)
    {
        if(bytes.Length==0)return bytes;
        var frames=new List<(VersionedProtocolAdapter.GatewayFrame Frame,int Offset,int Length)>();
        try
        {
            for(var at=0;at<bytes.Length;)
            {
                if(!protocol.TryDecodeFrame(bytes.AsSpan(at),out var frame,out var consumed) || frame is null || consumed<=0)return bytes;
                frames.Add((frame,at,consumed));at+=consumed;
            }
        }
        catch(Exception error) when(error is InvalidDataException or KeyNotFoundException or FormatException){return bytes;}
        if(!frames.Any(x=>x.Frame.ApiName is "ApiLoginAck" or "ApiPlayerInfoAck"))return bytes;
        using var output=new MemoryStream();
        foreach(var (frame,offset,length) in frames)
        {
            var original=bytes.AsSpan(offset,length);
            output.Write(Patch(frame,original,me)??original.ToArray());
        }
        return output.ToArray();
    }
    private byte[]? Patch(VersionedProtocolAdapter.GatewayFrame frame,ReadOnlySpan<byte> original,long me)
    {
        if(frame.ApiName is not ("ApiLoginAck" or "ApiPlayerInfoAck") || frame.Fields is null)return null;
        var fields=frame.Fields.ToDictionary(p=>p.Key,p=>p.Value);
        if(!protocol.Frame(frame.ApiName,fields).AsSpan().SequenceEqual(original))return null;
        if(frame.ApiName=="ApiLoginAck")
        {
            fields["Avatar"]=LocalAvatar.Of(me,fields.GetValueOrDefault("Avatar") as string??LocalAvatar.LegacyValue);
            return protocol.Frame(frame.ApiName,fields);
        }
        if(fields.GetValueOrDefault("Player") is not Dictionary<string,object?> p || p.GetValueOrDefault("PlayerId") is not long id || id<=LocalAllianceStore.PlayerIdBase)return null;
        fields["Player"]=new Dictionary<string,object?>(p){["Avatar"]=LocalAvatar.Of(id-LocalAllianceStore.PlayerIdBase,p.GetValueOrDefault("Avatar") as string??LocalAvatar.LegacyValue)};
        return protocol.Frame(frame.ApiName,fields);
    }
}
