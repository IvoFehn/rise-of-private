using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Npgsql;

// Own rule local-lgim-v1 (docs/local-rules/lgim-chat.md), switched by the "lgim"
// section of config/local-game-rules.json (ROK_LOCAL_GAME_RULES); needs local-alliance-v1.
public sealed record LocalLgimSettings(string Revision,string BindHost,int Port,string AdvertiseHost,string NameSpace,
    int MaxLength,int PullLimit,int RoomHistory,int TokenHours)
{
    // Optional member notices in the alliance group ("memberNotices"); null = none (previous behaviour).
    public LgimMemberNotices? Notices { get; init; }
    // local-alliance-v3 (docs/local-rules/lgim-chat.md, "Eigene Nachricht zurueck"): CHAT_MESSAGE_PUSH also to the sending session;
    // the client matches it by nonce (UpdatePreMsgListByNonce) and only then lists a new private conversation. false = previous behaviour.
    public bool EchoToSender { get; init; }
    public bool MediaEnabled { get; init; }
    // local-lgim-v2 "languageChannels": fixed language channels (PBIMConvType Language 169), conv id 169000+n, index 1.
    public LgimLanguageChannel[] LanguageChannels { get; init; }=[];
    public static LocalLgimSettings? Load(JsonElement root)
    {
        if(!root.TryGetProperty("lgim",out var s) || !s.GetProperty("enabled").GetBoolean())return null;
        var revision=s.GetProperty("revision").GetString()??"";
        if(!Regex.IsMatch(revision,"^local-lgim-v[0-9]{1,4}$"))throw new InvalidDataException("Local LGIM revision must be local-lgim-v<n>");
        var bind=s.GetProperty("bindHost").GetString()??"";var advertise=s.GetProperty("advertiseHost").GetString()??"";
        if(!System.Net.IPAddress.TryParse(bind,out _))throw new InvalidDataException("LGIM bindHost must be an IP address");
        if(!Regex.IsMatch(advertise,"^[A-Za-z0-9.-]{1,80}$"))throw new InvalidDataException("LGIM advertiseHost invalid");
        var port=s.GetProperty("port").GetInt32();var length=s.GetProperty("maxLength").GetInt32();var pull=s.GetProperty("pullLimit").GetInt32();
        var history=s.GetProperty("roomHistory").GetInt32();var hours=s.GetProperty("tokenHours").GetInt32();
        var ns=s.GetProperty("nameSpace").GetString()??"";
        if(port is <1024 or >65535 || length is <1 or >2000 || pull is <1 or >200 || history is <0 or >100000 || hours is <1 or >8760 || ns.Length>64)
            throw new InvalidDataException("LGIM limits out of range");
        LgimMemberNotices? notices=null;
        if(s.TryGetProperty("memberNotices",out var n) && n.GetProperty("enabled").GetBoolean())
        {
            notices=new(n.GetProperty("join").GetString()??"",n.GetProperty("leave").GetString()??"");
            if(notices.Join.Length is 0 or >150 || notices.Leave.Length is 0 or >150)throw new InvalidDataException("LGIM member notice texts must have 1..150 characters");
        }
        LgimLanguageChannel[] channels=[];
        if(s.TryGetProperty("languageChannels",out var lc) && lc.GetProperty("enabled").GetBoolean())
        {
            var langs=lc.GetProperty("languages").EnumerateArray().Select(x=>x.GetString()??"").ToArray();
            if(langs.Length is 0 or >40 || langs.Any(l=>!Regex.IsMatch(l,"^[a-z]{2}(-[A-Za-z]{2,4})?$")) || langs.Distinct().Count()!=langs.Length)
                throw new InvalidDataException("lgim.languageChannels.languages invalid");
            channels=langs.Select((l,i)=>new LgimLanguageChannel(169_000+i+1,l,1)).ToArray();
        }
        return new(revision,bind,port,advertise,ns,length,pull,history,hours){Notices=notices,EchoToSender=s.TryGetProperty("echoToSender",out var echo) && echo.GetBoolean(),
            LanguageChannels=channels,MediaEnabled=s.TryGetProperty("media",out var media) && media.TryGetProperty("enabled",out var enabled) && enabled.GetBoolean()};
    }
}
public sealed record LgimMemberNotices(string Join,string Leave);
public sealed record LgimNotice(long EventId,string Kind,long Alliance,long Character);

public sealed record LgimUser(long Character,string Name,int Kingdom,long Alliance,string AllianceName,string AllianceAbbr,int Civilization=1)
{
    public long Wire=>LocalAllianceStore.PlayerIdBase+Character;
    // local-avatars-v1: the chosen avatar string (saved JSON with frame) split for PBIMUserSnapInfo.avatar_url and
    // PBIMUserDetailInfo.avatar_frame_url; without a choice the civilization default (local-avatar-v1), no frame field.
    public string AvatarString=>LocalAvatar.Of(Character,LocalAvatar.ForCivilization(Civilization));
    public string Avatar=>LocalAvatar.Split(AvatarString).Avatar??LocalAvatar.ForCivilization(Civilization);
    public string? AvatarFrame=>LocalAvatar.Split(AvatarString).Frame;
}
public sealed record LgimMessage(long Id,int ConvType,long ConvId,long PeerLow,long PeerHigh,long Seq,long Sender,long Target,
    int ContentType,string Content,string Ext,long Nonce,long Created)
{
    // Conversation id as the client sees it (Peer: the other player's id).
    public long ViewConv(long viewer)=>ConvType==Lgim.ConvPeer?LocalAllianceStore.PlayerIdBase+(Sender==viewer?Target:Sender):ConvId;
    public long WireTarget=>ConvType==Lgim.ConvPeer?LocalAllianceStore.PlayerIdBase+Target:ConvId;
    public long WireSender=>LocalAllianceStore.PlayerIdBase+Sender;
}
public sealed record LgimConvFlags(bool Muted,bool Pinned,bool AutoTranslate,long HiddenAt)
{
    public static readonly LgimConvFlags None=new(false,false,false,0);
}
public sealed record LgimLanguageChannel(long ConvId,string Lang,int Index)
{
    // LimHelperConvLua proto 35 parses "<lang>#<season>#<index>" into LC_LIMSDK_LANGUAGE_TITLE.
    public string Name=>Lang+"#0#"+Index;
}
public sealed record LgimConv(int ConvType,long ConvId,long Last,long LastRead,long Base,string Name,LgimMessage? LastMessage);

// Messages per conversation with a gapless sequence (client unread = last - read).
public sealed class LocalLgimStore:IDisposable,IChatMediaStorage
{
    private const long SendLock=726510778;
    private readonly NpgsqlDataSource _data;
    private readonly TimeProvider _clock;
    private readonly byte[] _secret;
    public LocalLgimSettings Settings { get; }
    public LocalChatMedia? Media { get; set; }

    public LocalLgimStore(string connection,LocalLgimSettings settings,TimeProvider? clock=null)
    {
        var c=new NpgsqlConnectionStringBuilder(connection);
        if(c.Host!="127.0.0.1" || c.Port!=15432 || string.IsNullOrEmpty(c.Password) || !Regex.IsMatch(c.Database??"","^rok_dgwt_[a-f0-9]{32}$"))
            throw new ArgumentException("Owned authenticated loopback database required");
        Settings=settings;_clock=clock??TimeProvider.System;_data=NpgsqlDataSource.Create(c.ToString());
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();
        Scalar(db,tx,"SELECT pg_advisory_xact_lock($1)",SendLock);
        Exec(db,tx,"""
            CREATE TABLE IF NOT EXISTS local_lgim_state(key text PRIMARY KEY,value bytea NOT NULL);
            CREATE TABLE IF NOT EXISTS local_lgim_messages(
             id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,conv_type integer NOT NULL CHECK(conv_type IN (1,2,4)),
             conv_id bigint NOT NULL,peer_low bigint NOT NULL DEFAULT 0,peer_high bigint NOT NULL DEFAULT 0,seq bigint NOT NULL CHECK(seq>0),
             sender_id bigint NOT NULL REFERENCES characters(id),target_id bigint NOT NULL DEFAULT 0,content_type integer NOT NULL,
             content text NOT NULL,ext_content text NOT NULL DEFAULT '',nonce bigint NOT NULL DEFAULT 0,created_ms bigint NOT NULL,
             rule_revision text NOT NULL,UNIQUE(conv_type,conv_id,peer_low,peer_high,seq));
            CREATE INDEX IF NOT EXISTS local_lgim_messages_peer ON local_lgim_messages(peer_low,peer_high) WHERE conv_type=2;
            CREATE TABLE IF NOT EXISTS local_lgim_reads(
             character_id bigint NOT NULL REFERENCES characters(id),conv_type integer NOT NULL,conv_id bigint NOT NULL,
             last_read bigint NOT NULL CHECK(last_read>=0),PRIMARY KEY(character_id,conv_type,conv_id));
            CREATE TABLE IF NOT EXISTS local_lgim_blocks(
             character_id bigint NOT NULL REFERENCES characters(id),blocked_id bigint NOT NULL REFERENCES characters(id),
             created_ms bigint NOT NULL,rule_revision text NOT NULL,PRIMARY KEY(character_id,blocked_id),CHECK(character_id<>blocked_id));
            CREATE TABLE IF NOT EXISTS local_lgim_conv_flags(
             character_id bigint NOT NULL REFERENCES characters(id),conv_type integer NOT NULL,conv_id bigint NOT NULL,
             muted boolean NOT NULL DEFAULT false,pinned boolean NOT NULL DEFAULT false,auto_translate boolean NOT NULL DEFAULT false,
             hidden_at bigint NOT NULL DEFAULT 0,updated_ms bigint NOT NULL,PRIMARY KEY(character_id,conv_type,conv_id));
            CREATE TABLE IF NOT EXISTS local_lgim_lang_members(
             character_id bigint PRIMARY KEY REFERENCES characters(id),conv_id bigint NOT NULL,joined_ms bigint NOT NULL);
            DO $$
            BEGIN
              IF EXISTS(SELECT 1 FROM pg_constraint WHERE conrelid='local_lgim_messages'::regclass AND conname='local_lgim_messages_conv_type_check'
                        AND pg_get_constraintdef(oid) NOT LIKE '%169%') THEN
                ALTER TABLE local_lgim_messages DROP CONSTRAINT local_lgim_messages_conv_type_check;
                ALTER TABLE local_lgim_messages ADD CONSTRAINT local_lgim_messages_conv_type_check CHECK(conv_type IN (1,2,4,169));
              END IF;
            END $$;
            """);
        if(settings.MediaEnabled)Exec(db,tx,"""
            CREATE TABLE IF NOT EXISTS local_lgim_media(
              token text PRIMARY KEY CHECK(token ~ '^[0-9a-f]{32}$'),
              character_id bigint NOT NULL REFERENCES characters(id),file_name text NOT NULL,
              kind integer NOT NULL CHECK(kind IN (2,3)),content_type text NOT NULL,
              body bytea NOT NULL CHECK(octet_length(body) BETWEEN 1 AND 1048576),created_ms bigint NOT NULL);
            """);
        if(Scalar(db,tx,"SELECT value FROM local_lgim_state WHERE key='token-secret'") is not byte[] secret)
        {
            secret=RandomNumberGenerator.GetBytes(32);
            Exec(db,tx,"INSERT INTO local_lgim_state(key,value) VALUES('token-secret',$1)",secret);
        }
        _secret=secret;tx.Commit();
    }
    public void Dispose()=>_data.Dispose();
    public void SaveMedia(ChatMediaAsset asset)
    {
        if(!Settings.MediaEnabled)throw new InvalidOperationException("Chat media disabled");
        using var db=_data.OpenConnection();
        Exec(db,null,"INSERT INTO local_lgim_media(token,character_id,file_name,kind,content_type,body,created_ms) VALUES($1,$2,$3,$4,$5,$6,$7)",
            asset.Token,asset.Character,asset.File,asset.Kind,asset.ContentType,asset.Bytes,asset.Created);
    }
    public ChatMediaAsset? FindMedia(string token)
    {
        if(!Settings.MediaEnabled)return null;
        using var db=_data.OpenConnection();using var command=Cmd(db,null,"SELECT character_id,file_name,kind,content_type,body,created_ms FROM local_lgim_media WHERE token=$1",token);
        using var rows=command.ExecuteReader();return rows.Read()?new(token,rows.GetInt64(0),rows.GetString(1),rows.GetInt32(2),rows.GetString(3),rows.GetFieldValue<byte[]>(4),rows.GetInt64(5)):null;
    }
    public long Now=>_clock.GetUtcNow().ToUnixTimeMilliseconds();
    private static NpgsqlCommand Cmd(NpgsqlConnection db,NpgsqlTransaction? tx,string sql,params object?[] values)
    {var c=new NpgsqlCommand(sql,db,tx);foreach(var v in values)c.Parameters.AddWithValue(v??DBNull.Value);return c;}
    private static int Exec(NpgsqlConnection db,NpgsqlTransaction? tx,string sql,params object?[] values){using var c=Cmd(db,tx,sql,values);return c.ExecuteNonQuery();}
    private static object? Scalar(NpgsqlConnection db,NpgsqlTransaction? tx,string sql,params object?[] values){using var c=Cmd(db,tx,sql,values);return c.ExecuteScalar();}

    // ---- personal chat token (LoginAck.LgPersonalChatToken -> PBIMLogin.im_token) ----
    public string IssueToken(long character)
    {
        var issued=Now;var body=character+"."+issued;
        return body+"."+Convert.ToHexString(HMACSHA256.HashData(_secret,Encoding.UTF8.GetBytes(body)))[..32].ToLowerInvariant();
    }
    public long? VerifyToken(string? token,long wireUid)
    {
        var parts=(token??"").Split('.');
        if(parts.Length!=3 || !long.TryParse(parts[0],out var character) || !long.TryParse(parts[1],out var issued) || character<=0)return null;
        var expected=Convert.ToHexString(HMACSHA256.HashData(_secret,Encoding.UTF8.GetBytes(parts[0]+"."+parts[1])))[..32].ToLowerInvariant();
        if(!CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(expected),Encoding.ASCII.GetBytes(parts[2])))return null;
        if(wireUid!=LocalAllianceStore.PlayerIdBase+character || issued>Now+60_000 || Now-issued>Settings.TokenHours*3_600_000L)return null;
        return character;
    }

    // ---- players ----
    public LgimUser? User(long character){using var db=_data.OpenConnection();return User(db,null,character);}
    private static LgimUser? User(NpgsqlConnection db,NpgsqlTransaction? tx,long character)
    {
        string name;int kingdom,civilization;
        using(var c=Cmd(db,tx,"SELECT name,kingdom_id,civilization FROM characters WHERE id=$1",character))
        using(var r=c.ExecuteReader()){if(!r.Read())return null;name=r.GetString(0);kingdom=r.GetInt32(1);civilization=r.GetInt32(2);}
        long alliance=0;string allianceName="",abbr="";
        using(var c=Cmd(db,tx,"SELECT a.id,a.name,a.abbr FROM local_alliance_members m JOIN local_alliances a ON a.id=m.alliance_id WHERE m.character_id=$1 AND a.disbanded_ms IS NULL",character))
        using(var r=c.ExecuteReader())if(r.Read()){alliance=r.GetInt64(0);allianceName=r.GetString(1);abbr=r.GetString(2);}
        return new(character,name,kingdom,alliance,allianceName,abbr,civilization);
    }
    public long[] AllianceMembers(long alliance)
    {
        using var db=_data.OpenConnection();using var c=Cmd(db,null,"SELECT character_id FROM local_alliance_members WHERE alliance_id=$1",alliance);
        using var r=c.ExecuteReader();var list=new List<long>();while(r.Read())list.Add(r.GetInt64(0));return list.ToArray();
    }
    // Join/leave markers of local-alliance-v1 (kinds lgim_join/lgim_leave, one row per change).
    public long NoticeWatermark()
    {
        using var db=_data.OpenConnection();
        return (long)Scalar(db,null,"SELECT coalesce(max(id),0) FROM local_alliance_events WHERE kind IN ('lgim_join','lgim_leave')")!;
    }
    public LgimNotice[] Notices(long after,int limit=100)
    {
        using var db=_data.OpenConnection();
        using var c=Cmd(db,null,"SELECT id,kind,alliance_id,subject FROM local_alliance_events WHERE kind IN ('lgim_join','lgim_leave') AND id>$1 ORDER BY id LIMIT $2",after,limit);
        using var r=c.ExecuteReader();var list=new List<LgimNotice>();
        while(r.Read())list.Add(new(r.GetInt64(0),r.GetString(1),r.GetInt64(2),r.GetInt64(3)));
        return list.ToArray();
    }
    // Membership changes for the alliance group conversation (join/leave/kick of local-alliance-v1,
    // founding = lgim_conv_add, disband = lgim_conv_remove; one row per affected character).
    private const string ConvKinds="('lgim_join','lgim_leave','lgim_conv_add','lgim_conv_remove')";
    public long ConvWatermark()
    {
        using var db=_data.OpenConnection();
        return (long)Scalar(db,null,$"SELECT coalesce(max(id),0) FROM local_alliance_events WHERE kind IN {ConvKinds}")!;
    }
    public LgimNotice[] ConvChanges(long after,int limit=100)
    {
        using var db=_data.OpenConnection();
        using var c=Cmd(db,null,$"SELECT id,kind,alliance_id,subject FROM local_alliance_events WHERE kind IN {ConvKinds} AND id>$1 ORDER BY id LIMIT $2",after,limit);
        using var r=c.ExecuteReader();var list=new List<LgimNotice>();
        while(r.Read())list.Add(new(r.GetInt64(0),r.GetString(1),r.GetInt64(2),r.GetInt64(3)));
        return list.ToArray();
    }
    public string AllianceName(long alliance)
    {
        using var db=_data.OpenConnection();
        return Scalar(db,null,"SELECT name FROM local_alliances WHERE id=$1 AND disbanded_ms IS NULL",alliance) as string??"";
    }

    // ---- messages ----
    private const string Columns="id,conv_type,conv_id,peer_low,peer_high,seq,sender_id,target_id,content_type,content,ext_content,nonce,created_ms";
    private static LgimMessage Read(NpgsqlDataReader r)=>new(r.GetInt64(0),r.GetInt32(1),r.GetInt64(2),r.GetInt64(3),r.GetInt64(4),r.GetInt64(5),
        r.GetInt64(6),r.GetInt64(7),r.GetInt32(8),r.GetString(9),r.GetString(10),r.GetInt64(11),r.GetInt64(12));
    // Storage key: Room/Group (conv id, 0, 0), Peer (0, low, high) by character ids.
    private static (long Conv,long Low,long High) Key(int convType,long convId,long viewer)
    {
        if(convType!=Lgim.ConvPeer)return(convId,0,0);
        var other=convId-LocalAllianceStore.PlayerIdBase;
        return(0,Math.Min(viewer,other),Math.Max(viewer,other));
    }

    // Stores a message (idempotent per sender/conversation/nonce); returns it and whether it is new.
    public (LgimMessage Message,bool Created) Send(long sender,int convType,long convId,int contentType,string content,string ext,long nonce)
    {
        var (conv,low,high)=Key(convType,convId,sender);
        var target=convType==Lgim.ConvPeer?convId-LocalAllianceStore.PlayerIdBase:0;
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();
        Scalar(db,tx,"SELECT pg_advisory_xact_lock($1)",SendLock);
        if(nonce!=0)
        {
            using var c=Cmd(db,tx,$"SELECT {Columns} FROM local_lgim_messages WHERE conv_type=$1 AND conv_id=$2 AND peer_low=$3 AND peer_high=$4 AND sender_id=$5 AND nonce=$6",
                convType,conv,low,high,sender,nonce);
            using var r=c.ExecuteReader();if(r.Read()){var existing=Read(r);r.Close();tx.Commit();return(existing,false);}
        }
        var now=Now;var seq=(long)Scalar(db,tx,"SELECT COALESCE(MAX(seq),0)+1 FROM local_lgim_messages WHERE conv_type=$1 AND conv_id=$2 AND peer_low=$3 AND peer_high=$4",convType,conv,low,high)!;
        var id=(long)Scalar(db,tx,"""
            INSERT INTO local_lgim_messages(conv_type,conv_id,peer_low,peer_high,seq,sender_id,target_id,content_type,content,ext_content,nonce,created_ms,rule_revision)
            VALUES($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11,$12,$13) RETURNING id
            """,convType,conv,low,high,seq,sender,target,contentType,content,ext,nonce,now,Settings.Revision)!;
        // The sender has read everything up to the own message.
        Exec(db,tx,"""
            INSERT INTO local_lgim_reads(character_id,conv_type,conv_id,last_read) VALUES($1,$2,$3,$4)
            ON CONFLICT(character_id,conv_type,conv_id) DO UPDATE SET last_read=GREATEST(local_lgim_reads.last_read,EXCLUDED.last_read)
            """,sender,convType,convId,seq);
        tx.Commit();
        return(new(id,convType,conv,low,high,seq,sender,target,contentType,content,ext,nonce,now),true);
    }

    public long Last(int convType,long convId,long viewer)
    {
        var (conv,low,high)=Key(convType,convId,viewer);using var db=_data.OpenConnection();
        return (long)Scalar(db,null,"SELECT COALESCE(MAX(seq),0) FROM local_lgim_messages WHERE conv_type=$1 AND conv_id=$2 AND peer_low=$3 AND peer_high=$4",convType,conv,low,high)!;
    }
    // Oldest visible sequence - 1 (Room: only the last RoomHistory messages).
    public long Base(int convType,long last)=>convType is Lgim.ConvRoom or Lgim.ConvLanguage?Math.Max(0,last-Settings.RoomHistory):0;
    // Oldest visible sequence - 1 for one viewer (core-100): a discarded ("deleted") private conversation shows only messages
    // after the discard (hidden_at), also when a newer message brings it back.
    public long ViewBase(long viewer,int convType,long convId,long last)
    {
        var bas=Base(convType,last);
        return convType==Lgim.ConvPeer?Math.Max(bas,Flags(viewer,convType,convId).HiddenAt):bas;
    }

    // Messages from..to (inclusive, at most PullLimit, newest of the range); to<=0 = latest.
    public (LgimMessage[] Messages,bool HasMore) Messages(int convType,long convId,long viewer,long from,long to)
    {
        var last=Last(convType,convId,viewer);var floor=ViewBase(viewer,convType,convId,last)+1;
        if(to<=0 || to>last)to=last;
        if(from<floor)from=floor;
        if(from<1)from=1;
        if(to<from)return([],false);
        var (conv,low,high)=Key(convType,convId,viewer);
        using var db=_data.OpenConnection();
        using var c=Cmd(db,null,$"SELECT {Columns} FROM local_lgim_messages WHERE conv_type=$1 AND conv_id=$2 AND peer_low=$3 AND peer_high=$4 AND seq BETWEEN $5 AND $6 ORDER BY seq DESC LIMIT $7",
            convType,conv,low,high,from,to,Settings.PullLimit);
        using var r=c.ExecuteReader();var list=new List<LgimMessage>();while(r.Read())list.Add(Read(r));
        list.Reverse();
        return(list.ToArray(),list.Count>0 && list[0].Seq>floor);
    }

    public LgimMessage? Message(int convType,long convId,long viewer,long seq)
    {
        var (conv,low,high)=Key(convType,convId,viewer);using var db=_data.OpenConnection();
        using var c=Cmd(db,null,$"SELECT {Columns} FROM local_lgim_messages WHERE conv_type=$1 AND conv_id=$2 AND peer_low=$3 AND peer_high=$4 AND seq=$5",convType,conv,low,high,seq);
        using var r=c.ExecuteReader();return r.Read()?Read(r):null;
    }

    public long LastRead(long character,int convType,long convId)
    {
        using var db=_data.OpenConnection();
        return Scalar(db,null,"SELECT last_read FROM local_lgim_reads WHERE character_id=$1 AND conv_type=$2 AND conv_id=$3",character,convType,convId) as long? ?? 0L;
    }
    public void MarkRead(long character,int convType,long convId,long lastRead)
    {
        if(lastRead<0)return;
        var last=Last(convType,convId,character);lastRead=Math.Min(lastRead,last);
        using var db=_data.OpenConnection();
        Exec(db,null,"""
            INSERT INTO local_lgim_reads(character_id,conv_type,conv_id,last_read) VALUES($1,$2,$3,$4)
            ON CONFLICT(character_id,conv_type,conv_id) DO UPDATE SET last_read=GREATEST(local_lgim_reads.last_read,EXCLUDED.last_read)
            """,character,convType,convId,lastRead);
    }

    // Peer conversations of a character: the other characters with at least one message.
    public long[] Peers(long character)
    {
        using var db=_data.OpenConnection();
        using var c=Cmd(db,null,"SELECT DISTINCT CASE WHEN peer_low=$1 THEN peer_high ELSE peer_low END FROM local_lgim_messages WHERE conv_type=2 AND (peer_low=$1 OR peer_high=$1)",character);
        using var r=c.ExecuteReader();var list=new List<long>();while(r.Read())list.Add(r.GetInt64(0));return list.ToArray();
    }

    // ---- block list (local-lgim-v2, docs/local-rules/lgim-chat.md "Blockliste") ----
    // Character ids (not wire PlayerIds). Adding is idempotent; at most BlockLimit entries per character.
    public const int BlockLimit=200;
    public long[] Blocks(long character)
    {
        using var db=_data.OpenConnection();
        using var c=Cmd(db,null,"SELECT blocked_id FROM local_lgim_blocks WHERE character_id=$1 ORDER BY created_ms,blocked_id",character);
        using var r=c.ExecuteReader();var list=new List<long>();while(r.Read())list.Add(r.GetInt64(0));return list.ToArray();
    }
    // Characters that have this character on their block list.
    public HashSet<long> BlockedBy(long character)
    {
        using var db=_data.OpenConnection();
        using var c=Cmd(db,null,"SELECT character_id FROM local_lgim_blocks WHERE blocked_id=$1",character);
        using var r=c.ExecuteReader();var set=new HashSet<long>();while(r.Read())set.Add(r.GetInt64(0));return set;
    }
    public bool IsBlocked(long character,long other)
    {
        using var db=_data.OpenConnection();
        return Scalar(db,null,"SELECT EXISTS(SELECT 1 FROM local_lgim_blocks WHERE character_id=$1 AND blocked_id=$2)",character,other) is true;
    }
    // true = newly added; false = already present. Throws InvalidOperationException at the limit.
    public bool Block(long character,long other)
    {
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();
        Scalar(db,tx,"SELECT pg_advisory_xact_lock($1)",SendLock);
        if(Scalar(db,tx,"SELECT EXISTS(SELECT 1 FROM local_lgim_blocks WHERE character_id=$1 AND blocked_id=$2)",character,other) is true){tx.Commit();return false;}
        if((long)Scalar(db,tx,"SELECT count(*) FROM local_lgim_blocks WHERE character_id=$1",character)!>=BlockLimit)throw new InvalidOperationException("Block list full");
        Exec(db,tx,"INSERT INTO local_lgim_blocks(character_id,blocked_id,created_ms,rule_revision) VALUES($1,$2,$3,$4)",character,other,Now,Settings.Revision);
        tx.Commit();return true;
    }
    public bool Unblock(long character,long other)
    {
        using var db=_data.OpenConnection();
        return Exec(db,null,"DELETE FROM local_lgim_blocks WHERE character_id=$1 AND blocked_id=$2",character,other)==1;
    }

    // ---- conversation settings (local-lgim-v2): mute / pin / auto-translate / discard ("delete conversation") ----
    public LgimConvFlags Flags(long character,int convType,long convId)
    {
        using var db=_data.OpenConnection();
        using var c=Cmd(db,null,"SELECT muted,pinned,auto_translate,hidden_at FROM local_lgim_conv_flags WHERE character_id=$1 AND conv_type=$2 AND conv_id=$3",character,convType,convId);
        using var r=c.ExecuteReader();return r.Read()?new(r.GetBoolean(0),r.GetBoolean(1),r.GetBoolean(2),r.GetInt64(3)):LgimConvFlags.None;
    }
    // field: muted | pinned | auto_translate | hidden (hidden = discard up to the current last message id).
    public void SetFlag(long character,int convType,long convId,string field,bool value)
    {
        var column=field switch{"muted"=>"muted","pinned"=>"pinned","auto_translate"=>"auto_translate","hidden"=>"hidden_at",_=>throw new ArgumentOutOfRangeException(nameof(field))};
        object v=column=="hidden_at"?(value?Last(convType,convId,character):0L):value;
        using var db=_data.OpenConnection();
        Exec(db,null,$"""
            INSERT INTO local_lgim_conv_flags(character_id,conv_type,conv_id,{column},updated_ms) VALUES($1,$2,$3,$4,$5)
            ON CONFLICT(character_id,conv_type,conv_id) DO UPDATE SET {column}=EXCLUDED.{column},updated_ms=EXCLUDED.updated_ms
            """,character,convType,convId,v,Now);
    }

    // Discard ("delete conversation", CONV_DISCARD 62): hidden up to the current last message and no longer pinned (core-100:
    // a conversation that comes back with a newer message must not come back pinned).
    public void Discard(long character,int convType,long convId)
    {
        var last=Last(convType,convId,character);
        using var db=_data.OpenConnection();
        Exec(db,null,"""
            INSERT INTO local_lgim_conv_flags(character_id,conv_type,conv_id,hidden_at,pinned,updated_ms) VALUES($1,$2,$3,$4,false,$5)
            ON CONFLICT(character_id,conv_type,conv_id) DO UPDATE SET hidden_at=EXCLUDED.hidden_at,pinned=false,updated_ms=EXCLUDED.updated_ms
            """,character,convType,convId,last,Now);
    }

    // ---- language channels (local-lgim-v2, lgim.languageChannels): one membership per character ----
    public long? LanguageChannel(long character)
    {
        using var db=_data.OpenConnection();
        return Scalar(db,null,"SELECT conv_id FROM local_lgim_lang_members WHERE character_id=$1",character) as long?;
    }
    public void JoinLanguage(long character,long conv)
    {
        using var db=_data.OpenConnection();
        Exec(db,null,"INSERT INTO local_lgim_lang_members(character_id,conv_id,joined_ms) VALUES($1,$2,$3) ON CONFLICT(character_id) DO UPDATE SET conv_id=EXCLUDED.conv_id,joined_ms=EXCLUDED.joined_ms",character,conv,Now);
    }
    public void QuitLanguage(long character)
    {
        using var db=_data.OpenConnection();Exec(db,null,"DELETE FROM local_lgim_lang_members WHERE character_id=$1",character);
    }
    public HashSet<long> LanguageMembers(long conv)
    {
        using var db=_data.OpenConnection();using var c=Cmd(db,null,"SELECT character_id FROM local_lgim_lang_members WHERE conv_id=$1",conv);
        using var r=c.ExecuteReader();var set=new HashSet<long>();while(r.Read())set.Add(r.GetInt64(0));return set;
    }

    public LgimConv Conv(long viewer,int convType,long convId,string name)
    {
        var last=Last(convType,convId,viewer);var bas=Math.Min(ViewBase(viewer,convType,convId,last),last);
        var read=Math.Max(LastRead(viewer,convType,convId),bas);
        return new(convType,convId,last,Math.Min(read,last),bas,name,last>0?Message(convType,convId,viewer,last):null);
    }
}
