using System.Data;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Npgsql;
using Rok.Inventory;

public sealed record LocalMailLoot(int Type,int SubType,long Value);
public sealed record LocalMailAttachment(long Id,LocalMailLoot[] Loot,bool Claimed);
public sealed record LocalMailEntity(long Id,long Character,string Box,string? PrevBox,string Type,string Sender,string SenderInfo,
    string Receiver,string ReceiverInfo,string Title,byte[] Body,int Status,long TimestampUs,byte[]? Addition,LocalMailAttachment[] Attachments);
public sealed record LocalMailDraft(long Character,string Box,string Type,string Sender,string SenderInfo,string Receiver,
    string ReceiverInfo,string Title,byte[] Body,LocalMailLoot[] Attachments,string Source,string? DedupeKey=null,
    int? TemplateId=null,long? SenderCharacter=null);
public sealed record LocalMailPage(LocalMailEntity[] Mails,int LeftCount,long OutboxWatermark);
public sealed record LocalMailPlayerSend(int Code,long[] ReceiverMailIds,long SentMailId);
public sealed record LocalMailResource(int Type,long Before,long After);
public sealed record LocalMailClaimTerms(string Revision,long[] AttachmentIds,LocalMailLoot[] Loot,LocalMailResource[] Resources);
public sealed record LocalMailClaim(bool Success,string Reason,LocalMailResource[] Resources,long ItemEventId,long[] AttachmentIds);
public sealed record LocalMailCharacter(long Id,string Name,int CityLevel,long Power,int Civilization=1)
{
    // local-avatars-v1: the chosen avatar string (with frame) when enabled.
    public string Avatar=>LocalAvatar.Of(Id,LocalAvatar.ForCivilization(Civilization));
}
public sealed record LocalMailEvent(long Id,LocalMailEntity Mail,long? SenderCharacter);

// Durable mailboxes (local-mail-v1). One row per owner copy; a player mail has
// a receiver copy and a sender "Sent" copy. New copies are announced through a
// per-character outbox so every connected session (any port/process) can push
// ApiMailNtf. Attachments pay out exactly once in the claiming transaction.
public sealed class LocalMailStore : IDisposable
{
    public const string ClaimKind="local-mail-attachment-r1";
    public const string ClaimRevision="local-mail-v1";
    public const int Ok=1,BadParam=4,Forbidden=8,PlayerNotExist=100,MailSendInCd=5001,MailNotFound=5002;
    private static readonly string[] ResourceKinds=["food","wood","stone","gold","gems"];
    private static readonly HashSet<string> Boxes=new(StringComparer.Ordinal){"Inbox","Sent","Report","Archive","AllianceBox","SystemBox"};
    private readonly NpgsqlDataSource _data;
    private readonly Func<string,IReadOnlyDictionary<string,object?>,byte[]> _encode;
    private readonly NativeItemContinuationStore? _inventory;
    private readonly TimeProvider _clock;
    public LocalMailRules Rules {get;}
    public LocalMailCatalogue Catalogue {get;}
    public bool ItemAttachmentsEnabled=>Rules.ItemAttachments && _inventory is not null;
    // Delivery-time body repair (type, stored body) -> delivered body; set by LocalMarchService.EnableCombat
    // (LocalBattleReportRepair). Stored rows stay unchanged.
    public Func<string,byte[],byte[]>? BodyRepair {get;set;}

    public LocalMailStore(string connection,LocalMailRules rules,LocalMailCatalogue catalogue,
        Func<string,IReadOnlyDictionary<string,object?>,byte[]> encode,NativeItemContinuationStore? inventory=null,TimeProvider? clock=null)
    {
        var c=new NpgsqlConnectionStringBuilder(connection);
        if(c.Host!="127.0.0.1" || c.Port!=15432 || string.IsNullOrWhiteSpace(c.Password) || !Regex.IsMatch(c.Database??"","^rok_dgwt_[a-f0-9]{32}$"))
            throw new ArgumentException("Owned authenticated loopback mail database required");
        _data=NpgsqlDataSource.Create(c.ToString());
        Rules=rules;Catalogue=catalogue;_encode=encode;_inventory=inventory;_clock=clock??TimeProvider.System;
        Initialize();
    }
    public void Dispose()=>_data.Dispose();
    private long NowMs=>_clock.GetUtcNow().ToUnixTimeMilliseconds();

    // Additive tables only. No schema_revisions row: retained inventory checks
    // compare that table with the immutable export.
    private void Initialize()
    {
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();
        Exec(db,tx,"SELECT pg_advisory_xact_lock(726519000)");
        Exec(db,tx,"""
            CREATE TABLE IF NOT EXISTS local_mails(
             id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
             character_id bigint NOT NULL,
             box text NOT NULL,prev_box text,mail_type text NOT NULL,
             sender text NOT NULL,sender_info text NOT NULL,receiver text NOT NULL,receiver_info text NOT NULL,
             title text NOT NULL,body bytea NOT NULL,addition bytea,
             status integer NOT NULL DEFAULT 0 CHECK(status IN (0,1)),
             timestamp_us bigint NOT NULL CHECK(timestamp_us>0),
             template_id integer,source text NOT NULL,dedupe_key text,sender_character_id bigint,
             created_ms bigint NOT NULL,deleted_ms bigint,
             UNIQUE(character_id,timestamp_us));
            CREATE UNIQUE INDEX IF NOT EXISTS local_mails_dedupe ON local_mails(character_id,dedupe_key) WHERE dedupe_key IS NOT NULL;
            CREATE TABLE IF NOT EXISTS local_mail_attachments(
             id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
             mail_id bigint NOT NULL REFERENCES local_mails(id),
             loot jsonb NOT NULL CHECK(jsonb_typeof(loot)='array'),
             claimed_ms bigint,claim_key text,claim_kind text CHECK(claim_kind IN ('resources','inventory')),
             CHECK((claimed_ms IS NULL)=(claim_key IS NULL) AND (claim_key IS NULL)=(claim_kind IS NULL)));
            CREATE INDEX IF NOT EXISTS local_mail_attachments_mail ON local_mail_attachments(mail_id);
            CREATE INDEX IF NOT EXISTS local_mail_attachments_claim ON local_mail_attachments(claim_key) WHERE claim_key IS NOT NULL;
            CREATE TABLE IF NOT EXISTS local_mail_outbox(
             id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
             character_id bigint NOT NULL,mail_id bigint NOT NULL REFERENCES local_mails(id),
             kind text NOT NULL CHECK(kind='new'),created_ms bigint NOT NULL);
            CREATE INDEX IF NOT EXISTS local_mail_outbox_character ON local_mail_outbox(character_id,id);
            """);
        // Alliance mails stored before the fix used type "Alliance" (client shows "nil"); same body, retype.
        Exec(db,tx,"UPDATE local_mails SET mail_type='Player' WHERE source='alliance' AND mail_type='Alliance'");
        tx.Commit();
    }

    // ---- Internal API for other features -------------------------------------------------

    // Original systemmail_systemmail template; attachments default to its original
    // Reward group. Kvs become the MailSys JSON (client GetSystemMailContent).
    public long SendSystemMail(long character,int templateId,IReadOnlyDictionary<string,string>? kvs=null,
        IReadOnlyList<LocalMailLoot>? attachments=null,string? dedupeKey=null)
        =>SendSystemMailJson(character,templateId,JsonSerializer.Serialize(kvs??new Dictionary<string,string>()),attachments,dedupeKey);
    // Kvs as a JSON object with structured values, e.g. {"pos":{"X":..,"Y":..}} (MailHandler.GetSystemMailContent, Type 8 cave mails).
    public long SendSystemMailJson(long character,int templateId,string kvsJson,
        IReadOnlyList<LocalMailLoot>? attachments=null,string? dedupeKey=null)
        =>SendTemplate(character,Catalogue.Template(templateId),kvsJson,attachments,dedupeKey);
    // Same, addressed by the client's Type/Param key (for original rows whose ID occurs twice).
    public long SendSystemMailByTypeParam(long character,int type,int param,IReadOnlyList<LocalMailLoot>? attachments=null,string? dedupeKey=null)
        =>SendTemplate(character,Catalogue.TemplateByTypeParam(type,param),"{}",attachments,dedupeKey);
    private long SendTemplate(long character,LocalMailTemplate template,string kvsJson,IReadOnlyList<LocalMailLoot>? attachments,string? dedupeKey)
    {
        var templateId=template.Id;
        if(template.ZoneX!="all")throw new InvalidDataException("Zone-limited system mail template is not admitted");
        using(var check=JsonDocument.Parse(kvsJson))if(check.RootElement.ValueKind!=JsonValueKind.Object)throw new ArgumentException("Kvs must be a JSON object");
        var body=_encode("MailSys",new Dictionary<string,object?>{["Type"]=template.Type,["Param"]=template.Param,["Kvs"]=kvsJson});
        var loot=(attachments??Catalogue.Reward(template.RewardId)).ToArray();
        return Send(new(character,Boxes.Contains(template.Box)?template.Box:"SystemBox","System","system","{}",
            PlayerReceiver(character),"{}","",body,loot,"system",dedupeKey,templateId));
    }
    // Reports (gathering "Rss", battle "Battle", scout ...): body is the original
    // pseudo-API payload, e.g. MailRss (9001) from LocalMailWire.RssReportBody.
    public long SendReport(long character,string type,byte[] body,string title="",IReadOnlyList<LocalMailLoot>? attachments=null,
        string? dedupeKey=null,string box="Report")
    {
        if(!Regex.IsMatch(type,"^[A-Za-z0-9]{1,40}$"))throw new ArgumentException("Original mail type name required");
        return Send(new(character,box,type,"system","{}",PlayerReceiver(character),"{}",title,body,(attachments??[]).ToArray(),"report",dedupeKey));
    }
    public long Send(LocalMailDraft draft)
    {
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();
        var id=Insert(db,tx,draft);tx.Commit();return id;
    }
    public static string PlayerReceiver(long character)=>"player_"+PlayerId(character).ToString(CultureInfo.InvariantCulture);
    public static long PlayerId(long character)=>checked(1_000_000+character);

    // ---- Login --------------------------------------------------------------------------

    // Own rule: configured templates are sent once per character, the first time
    // the character logs in with this feature enabled (dedupe "systemmail:<id>").
    public long[] EnsureLoginMails(long character)
    {
        var created=new List<long>();
        var templates=Rules.FirstLoginSystemMails.Select(Catalogue.Template).ToList();
        if(Rules.CityHallLevelMails)
        {
            var level=CityLevel(character);
            templates.AddRange(Catalogue.Templates.Where(t=>t.Type==2 && t.Param>=2 && t.Param<=level && t.ZoneX=="all").OrderBy(t=>t.Param));
        }
        foreach(var template in templates.DistinctBy(t=>t.Id))
        {
            var key="systemmail:"+template.Id.ToString(CultureInfo.InvariantCulture);
            if(Exists(character,key))continue;
            created.Add(SendSystemMail(character,template.Id,dedupeKey:key));
        }
        return created.ToArray();
    }
    private bool Exists(long character,string key)
    {
        using var db=_data.OpenConnection();
        return Scalar(db,null,"SELECT EXISTS(SELECT 1 FROM local_mails WHERE character_id=$1 AND dedupe_key=$2)",character,key) is true;
    }
    public long[] Contacts(long character)
    {
        using var db=_data.OpenConnection();
        var sql=Rules.ContactsAtLogin switch
        {
            "senders"=>"SELECT DISTINCT sender_character_id FROM local_mails WHERE character_id=$1 AND source='player' AND sender_character_id IS NOT NULL AND sender_character_id<>$1 ORDER BY 1",
            "all-characters"=>"SELECT id FROM characters WHERE id<>$1 ORDER BY id",
            _=>null
        };
        return sql is null?[]:Rows(db,null,sql,character).Select(r=>PlayerId(Convert.ToInt64(r[0],CultureInfo.InvariantCulture))).ToArray();
    }

    // ---- Reads ---------------------------------------------------------------------------

    public LocalMailPage Page(long character,string? box,long fromTimestampUs,int count)
    {
        count=Math.Clamp(count<=0?Rules.PageSize:count,1,Rules.PageSize);
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction(IsolationLevel.RepeatableRead);
        var filter=BoxFilter(box);
        var watermark=(long)Scalar(db,tx,"SELECT coalesce(max(id),0)::bigint FROM local_mail_outbox WHERE character_id=$1",character)!;
        var mails=ReadMails(db,tx,"m.character_id=$1 AND m.deleted_ms IS NULL AND m.timestamp_us>$2 AND ($3='' OR m.box=$3) ORDER BY m.timestamp_us LIMIT $4",
            character,fromTimestampUs,filter,count);
        var total=(long)Scalar(db,tx,"SELECT count(*) FROM local_mails WHERE character_id=$1 AND deleted_ms IS NULL AND timestamp_us>$2 AND ($3='' OR box=$3)",character,fromTimestampUs,filter)!;
        tx.Commit();
        return new(mails,(int)Math.Max(0,total-mails.Length),watermark);
    }
    public (LocalMailEntity[] Add,string[] Deleted) Check(long character,string? box,long fromUs,long endUs,IReadOnlyCollection<string> knownIds)
    {
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction(IsolationLevel.RepeatableRead);
        var known=knownIds.Select(ParseId).Where(i=>i>0).ToArray();
        var add=ReadMails(db,tx,"m.character_id=$1 AND m.deleted_ms IS NULL AND m.timestamp_us>$2 AND m.timestamp_us<=$3 AND ($4='' OR m.box=$4) AND NOT (m.id=ANY($5)) ORDER BY m.timestamp_us LIMIT 500",
            character,fromUs,endUs,BoxFilter(box),known);
        var alive=Rows(db,tx,"SELECT id FROM local_mails WHERE character_id=$1 AND deleted_ms IS NULL AND id=ANY($2)",character,known)
            .Select(r=>Convert.ToInt64(r[0],CultureInfo.InvariantCulture)).ToHashSet();
        tx.Commit();
        return(add,knownIds.Where(i=>!alive.Contains(ParseId(i))).Distinct().ToArray());
    }
    public long OutboxWatermark(long character)
    {
        using var db=_data.OpenConnection();
        return (long)Scalar(db,null,"SELECT coalesce(max(id),0)::bigint FROM local_mail_outbox WHERE character_id=$1",character)!;
    }
    public LocalMailEvent[] EventsAfter(long character,long cursor,int limit=50)
    {
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction(IsolationLevel.RepeatableRead);
        var events=Rows(db,tx,"SELECT o.id,o.mail_id,m.sender_character_id FROM local_mail_outbox o JOIN local_mails m ON m.id=o.mail_id WHERE o.character_id=$1 AND o.id>$2 ORDER BY o.id LIMIT $3",character,cursor,limit);
        if(events.Count==0){tx.Commit();return [];}
        var ids=events.Select(e=>Convert.ToInt64(e[1],CultureInfo.InvariantCulture)).ToArray();
        // Deleted copies are still delivered once: the client keeps a local cache only.
        var mails=ReadMails(db,tx,"m.id=ANY($1) AND m.character_id=$2 ORDER BY m.id",ids,character).ToDictionary(m=>m.Id);
        tx.Commit();
        return events.Select(e=>new LocalMailEvent(Convert.ToInt64(e[0],CultureInfo.InvariantCulture),
            mails[Convert.ToInt64(e[1],CultureInfo.InvariantCulture)],e[2] is DBNull?null:Convert.ToInt64(e[2],CultureInfo.InvariantCulture))).ToArray();
    }
    public LocalMailEntity? Mail(long character,long id)
    {
        using var db=_data.OpenConnection();
        return ReadMails(db,null,"m.id=$1 AND m.character_id=$2",id,character).SingleOrDefault();
    }

    // ---- Mutations from the owner ---------------------------------------------------------

    public int ChangeStatus(long character,IReadOnlyCollection<string> ids,int status)
    {
        if(status is not (0 or 1))return BadParam;
        return Update(character,ids,"UPDATE local_mails SET status=$3 WHERE character_id=$1 AND id=ANY($2) AND deleted_ms IS NULL",status);
    }
    public int Delete(long character,IReadOnlyCollection<string> ids)=>
        Update(character,ids,"UPDATE local_mails SET deleted_ms=$3 WHERE character_id=$1 AND id=ANY($2) AND deleted_ms IS NULL",NowMs);
    public int ChangeBox(long character,IReadOnlyCollection<string> ids,string box)
    {
        if(!Boxes.Contains(box))return BadParam;
        return Update(character,ids,"UPDATE local_mails SET prev_box=CASE WHEN box=$3 THEN prev_box ELSE box END,box=$3 WHERE character_id=$1 AND id=ANY($2) AND deleted_ms IS NULL",box);
    }
    public int RecoverBox(long character,IReadOnlyCollection<string> ids)=>
        Update(character,ids,"UPDATE local_mails SET box=coalesce(prev_box,box),prev_box=NULL WHERE character_id=$1 AND id=ANY($2) AND deleted_ms IS NULL");
    public int SetAddition(long character,IReadOnlyCollection<string> ids,byte[] data)=>data.Length>4096?BadParam:
        Update(character,ids,"UPDATE local_mails SET addition=$3 WHERE character_id=$1 AND id=ANY($2) AND deleted_ms IS NULL",data);
    private int Update(long character,IReadOnlyCollection<string> ids,string sql,params object[] extra)
    {
        var parsed=ids.Select(ParseId).ToArray();
        if(parsed.Length is <1 or >1000 || parsed.Any(i=>i<=0))return BadParam;
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();
        var owned=(long)Scalar(db,tx,"SELECT count(*) FROM local_mails WHERE character_id=$1 AND id=ANY($2) AND deleted_ms IS NULL",character,parsed.Distinct().ToArray())!;
        if(owned!=parsed.Distinct().Count()){tx.Rollback();return MailNotFound;}
        Exec(db,tx,sql,[character,parsed,..extra]);
        tx.Commit();return Ok;
    }

    // ---- Player mail (M3) -------------------------------------------------------------------

    public LocalMailCharacter? FindCharacter(string name)
    {
        if(string.IsNullOrWhiteSpace(name) || name.Length>64)return null;
        using var db=_data.OpenConnection();
        var id=Scalar(db,null,"SELECT id FROM characters WHERE lower(name)=lower($1) ORDER BY id LIMIT 1",name.Trim());
        return id is long character?Character(character):null;
    }
    public LocalMailCharacter? Character(long character)
    {
        using var db=_data.OpenConnection();
        var row=Rows(db,null,"""
            SELECT c.id,c.name,coalesce((SELECT level FROM buildings WHERE character_id=c.id AND kind='city_hall' LIMIT 1),1),
                   coalesce((SELECT peak FROM native_power_v105_state WHERE character_id=c.id),0),c.civilization
            FROM characters c WHERE c.id=$1
            """,character).SingleOrDefault();
        return row is null?null:new(Convert.ToInt64(row[0],CultureInfo.InvariantCulture),(string)row[1],Convert.ToInt32(row[2],CultureInfo.InvariantCulture),
            Convert.ToInt64(row[3],CultureInfo.InvariantCulture),Convert.ToInt32(row[4],CultureInfo.InvariantCulture));
    }
    // Own rule local-avatar-v1 (docs/local-rules/mail.md): SenderInfo carries the fields of the client's own
    // MailHelper.SenderInfo (proto 16: Name, Abbr, Avatar, SenderId, Level, AllianceId); Avatar is the
    // sender's civilization default avatar URL. The list/head icon (UIObjectAllUIMailMainPage proto 27),
    // the reply page and its ReplyReceiverInfo (MailHelper proto 17) and RecordRecentContacts read it.
    public static string SenderInfoJson(LocalMailCharacter self,string abbr,long alliance)=>
        JsonSerializer.Serialize(new Dictionary<string,object?>{["Name"]=self.Name,["Abbr"]=abbr,["Avatar"]=self.Avatar,
            ["SenderId"]=PlayerId(self.Id),["Level"]=self.CityLevel,["AllianceId"]=alliance});
    // Repair on delivery: copies stored before local-avatar-v1 carry Avatar "1" (white circle). The avatar of
    // the player named by SenderId/ReceiverId is filled in; other JSON (system mails, alliance receivers) is kept.
    private readonly Dictionary<long,(string Avatar,long Ms)> _avatarCache=new();
    public string RepairAvatar(string info,string idKey)
    {
        if(string.IsNullOrEmpty(info) || !info.Contains(idKey,StringComparison.Ordinal))return info;
        Dictionary<string,JsonElement>? parsed;
        try{parsed=JsonSerializer.Deserialize<Dictionary<string,JsonElement>>(info);}catch(JsonException){return info;}
        if(parsed is null || !parsed.TryGetValue(idKey,out var idValue) || !idValue.TryGetInt64(out var playerId) || playerId<=1_000_000)return info;
        var current=parsed.TryGetValue("Avatar",out var a) && a.ValueKind==JsonValueKind.String?a.GetString():null;
        if(!LocalAvatar.NeedsRepair(current))return info;
        string avatar;
        lock(_avatarCache)
        {
            if(!_avatarCache.TryGetValue(playerId,out var cached) || NowMs-cached.Ms>60_000)
                _avatarCache[playerId]=cached=(Character(playerId-1_000_000)?.Avatar??LocalAvatar.ForCivilization(1),NowMs);
            avatar=cached.Avatar;
        }
        var result=parsed.ToDictionary(p=>p.Key,p=>(object?)p.Value);
        result["Avatar"]=avatar;
        return JsonSerializer.Serialize(result);
    }
    private int CityLevel(long character)=>Character(character)?.CityLevel??1;

    // Receivers: "player_<PlayerId>", RcvPlayerList, or (own rule) a plain character name.
    public LocalMailPlayerSend SendPlayerMail(long sender,string receiver,IReadOnlyCollection<long> playerList,string title,byte[] body,
        string receiverInfo,bool isReply)
    {
        if(Regex.Match(receiver??"","^alliance_([0-9]{1,18})$") is {Success:true} alliance && AllianceResolver is { } resolve)
            return SendAllianceMail(sender,long.Parse(alliance.Groups[1].Value,CultureInfo.InvariantCulture),title,body,receiverInfo,resolve);
        if(!Rules.PlayerMails)return new(Forbidden,[],0);
        if(title.Length>Rules.MaxTitleChars || body.Length is 0 || body.Length>Rules.MaxBodyBytes || receiverInfo.Length>8192)return new(BadParam,[],0);
        var targets=new SortedSet<long>();
        foreach(var playerId in playerList)if(playerId>1_000_000)targets.Add(playerId-1_000_000);else return new(PlayerNotExist,[],0);
        if(!string.IsNullOrEmpty(receiver))
        {
            var match=Regex.Match(receiver,"^player_([0-9]{1,18})$");
            if(match.Success && long.TryParse(match.Groups[1].Value,NumberStyles.None,CultureInfo.InvariantCulture,out var pid) && pid>1_000_000)targets.Add(pid-1_000_000);
            else if(!match.Success && FindCharacter(receiver) is { } named)targets.Add(named.Id);
            else return new(PlayerNotExist,[],0);
        }
        if(targets.Count==0)return new(PlayerNotExist,[],0);
        if(targets.Count>50 || targets.Contains(sender))return new(BadParam,[],0);
        var self=Character(sender)??throw new UnauthorizedAccessException("Unknown mail sender");
        var receivers=targets.Select(Character).ToArray();
        if(receivers.Any(r=>r is null))return new(PlayerNotExist,[],0);
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();
        foreach(var id in targets.Append(sender).Distinct().Order())Lock(db,tx,id);
        if(Rules.CooldownSeconds>0 && Scalar(db,tx,"SELECT max(created_ms) FROM local_mails WHERE sender_character_id=$1 AND source='player' AND character_id=$1",sender) is long last &&
           NowMs-last<Rules.CooldownSeconds*1000L){tx.Rollback();return new(MailSendInCd,[],0);}
        var senderInfo=SenderInfoJson(self,"",0);
        var sentInfo=SanitizeReceiverInfo(receiverInfo,receivers.Length==1?receivers[0]:null,isReply);
        var received=new List<long>();
        foreach(var target in receivers)
            received.Add(Insert(db,tx,new(target!.Id,"Inbox","Player",PlayerReceiver(sender),senderInfo,PlayerReceiver(target.Id),
                SanitizeReceiverInfo(receiverInfo,target,isReply),title,body,[],"player",SenderCharacter:sender)));
        var sent=Insert(db,tx,new(sender,"Sent","Player",PlayerReceiver(sender),senderInfo,
            receivers.Length==1?PlayerReceiver(receivers[0]!.Id):"",sentInfo,title,body,[],"player",SenderCharacter:sender));
        tx.Commit();
        return new(Ok,received.ToArray(),sent);
    }
    // Own rule local-alliance-ext-v1 (docs/local-rules/alliance.md): "alliance_<AllianceId>"
    // (MailHelper.AllianceReceiver, ApiMailSendGroupReq/ApiMailSendReq) reaches every current
    // member including the sender: copies in AllianceBox, plus a "Sent" copy for the sender.
    // Mail type is "Player" (body MailPlayer): the client renders type "Player" with
    // PlayerMail/netMailAdjustPlainText (Content, sender avatar/name from SenderInfo, group
    // icon from ReceiverInfo.ShowIcon). Type "Alliance" is the template system mail
    // (netMailAdjustAlliance parses ApiMailSys{Type,Param,Kvs}) and showed "nil".
    // The resolver (LocalAllianceStore.MailTarget) checks membership and the minimum rank.
    public const string AllianceMailType="Player";
    public static Func<long,long,LocalAllianceMailTarget>? AllianceResolver {get;set;}
    private LocalMailPlayerSend SendAllianceMail(long sender,long allianceId,string title,byte[] body,string receiverInfo,Func<long,long,LocalAllianceMailTarget> resolve)
    {
        var target=resolve(sender,allianceId);
        if(target.Code!=Ok || target.Members is not { Length:>0 } members)return new(target.Code==Ok?BadParam:target.Code,[],0);
        if(title.Length>target.MaxTitleChars || body.Length is 0 || body.Length>target.MaxBodyBytes || receiverInfo.Length>8192)return new(BadParam,[],0);
        var self=Character(sender)??throw new UnauthorizedAccessException("Unknown mail sender");
        var senderInfo=SenderInfoJson(self,target.Abbr,target.Alliance);
        Dictionary<string,JsonElement> info;
        try{info=string.IsNullOrWhiteSpace(receiverInfo)?[]:JsonSerializer.Deserialize<Dictionary<string,JsonElement>>(receiverInfo)??[];}
        catch(JsonException){info=[];}
        var kept=info.Where(p=>p.Key is "Title" or "PrefixKey" or "ShowIcon" or "GroupMail" or "IsReply").ToDictionary(p=>p.Key,p=>(object?)p.Value);
        kept["Name"]=target.Name;kept["Abbr"]=target.Abbr;kept["AllianceId"]=target.Alliance;
        var receiverJson=JsonSerializer.Serialize(kept);var receiverName="alliance_"+target.Alliance.ToString(CultureInfo.InvariantCulture);
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();
        foreach(var id in members.Append(sender).Distinct().Order())Lock(db,tx,id);
        var received=members.Distinct().Order().Select(member=>Insert(db,tx,new(member,"AllianceBox",AllianceMailType,PlayerReceiver(sender),senderInfo,receiverName,
            receiverJson,title,body,[],"alliance",SenderCharacter:sender))).ToArray();
        var sent=Insert(db,tx,new(sender,"Sent",AllianceMailType,PlayerReceiver(sender),senderInfo,receiverName,
            receiverJson,title,body,[],"alliance",SenderCharacter:sender));
        tx.Commit();
        return new(Ok,received,sent);
    }
    private static string SanitizeReceiverInfo(string raw,LocalMailCharacter? target,bool isReply)
    {
        Dictionary<string,JsonElement> info;
        try{info=string.IsNullOrWhiteSpace(raw)?[]:JsonSerializer.Deserialize<Dictionary<string,JsonElement>>(raw)??[];}
        catch(JsonException){info=[];}
        var result=info.Where(p=>p.Key is "Title" or "PrefixKey" or "IsMulti" or "PlayerInfos" or "Abbr" or "Avatar")
            .ToDictionary(p=>p.Key,p=>(object?)p.Value);
        result["IsReply"]=isReply;
        // The "Sent" list/head shows ReceiverInfo.Avatar (UIObjectAllUIMailMainPage proto 27): the receiver's own avatar,
        // never the client-supplied value (it came from local profile data, formerly "1").
        if(target is not null){result["Name"]=target.Name;result["ReceiverId"]=PlayerId(target.Id);result["Avatar"]=target.Avatar;}
        return JsonSerializer.Serialize(result);
    }

    // ---- Attachments ---------------------------------------------------------------------------

    public LocalMailClaim ClaimAttachments(long account,long character,IReadOnlyCollection<string> mailIds,string key,Action? beforeCommit=null)
    {
        if(!Regex.IsMatch(key,"^[A-Za-z0-9_.:-]{1,128}$"))throw new ArgumentException("Unique claim key required");
        var ids=mailIds.Select(ParseId).ToArray();
        if(ids.Length is <1 or >1000 || ids.Any(i=>i<=0))return new(false,"bad-mail-ids",[],0,[]);
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();
        if(Scalar(db,tx,"SELECT id FROM characters WHERE id=$1 AND account_id=$2",character,account) is not long)
            throw new UnauthorizedAccessException("Foreign mail attachment claim");
        Lock(db,tx,character);
        var rows=Rows(db,tx,"""
            SELECT a.id,a.loot::text FROM local_mail_attachments a JOIN local_mails m ON m.id=a.mail_id
            WHERE m.character_id=$1 AND m.id=ANY($2) AND m.deleted_ms IS NULL AND a.claimed_ms IS NULL ORDER BY a.id FOR UPDATE OF a
            """,character,ids.Distinct().ToArray());
        if(rows.Count==0){tx.Commit();return new(true,"nothing-to-claim",[],0,[]);}
        var attachmentIds=rows.Select(r=>Convert.ToInt64(r[0],CultureInfo.InvariantCulture)).ToArray();
        var loot=rows.SelectMany(r=>JsonSerializer.Deserialize<LocalMailLoot[]>((string)r[1])!).ToArray();
        if(loot.Any(l=>!Admitted(l)))return new(false,"unadmitted-loot",[],0,[]);
        var resources=new List<LocalMailResource>();
        foreach(var gain in loot.Where(l=>l.Type==1).GroupBy(l=>l.SubType).OrderBy(g=>g.Key))
        {
            var before=Scalar(db,tx,"SELECT amount FROM resources WHERE character_id=$1 AND kind=$2",character,ResourceKinds[gain.Key-1]) as long?
                ??throw new InvalidDataException("Owned resource row required");
            long after;try{after=checked(before+gain.Sum(l=>l.Value));}catch(OverflowException){return new(false,"resource-overflow",[],0,[]);}
            resources.Add(new(gain.Key,before,after));
        }
        var itemGains=loot.Where(l=>l.Type==2).GroupBy(l=>l.SubType).OrderBy(g=>g.Key).Select(g=>(Id:g.Key,Count:g.Sum(l=>l.Value))).ToArray();
        var now=NowMs;
        void Target(string kind)
        {
            foreach(var r in resources)
                if(Exec(db,tx,"UPDATE resources SET amount=$4 WHERE character_id=$1 AND kind=$2 AND amount=$3",character,ResourceKinds[r.Type-1],r.Before,r.After)!=1)
                    throw new InvalidDataException("Exact owned resource balance changed");
            if(Exec(db,tx,"UPDATE local_mail_attachments SET claimed_ms=$2,claim_key=$3,claim_kind=$4 WHERE id=ANY($1) AND claimed_ms IS NULL",attachmentIds,now,key,kind)!=attachmentIds.Length)
                throw new InvalidDataException("Attachment claimed concurrently");
            Exec(db,tx,"INSERT INTO actions(character_id,kind,detail,created_at) VALUES($1,$2,$3,$4)",character,"local_mail_attachment_claim",
                JsonSerializer.Serialize(new{key,attachmentIds,kind}),DateTimeOffset.FromUnixTimeMilliseconds(now));
        }
        long itemEvent=0;
        if(itemGains.Length>0)
        {
            if(!ItemAttachmentsEnabled){tx.Rollback();return new(false,"item-attachments-not-admitted",[],0,[]);}
            var inventory=_inventory!.Verify(db,tx,account,character);
            var changes=new List<NativeItemCountChange>();
            foreach(var (id,count) in itemGains)
            {
                long before=0;
                using(var c=Cmd(db,tx,"SELECT item_count,expire_raw FROM native_item_state WHERE character_id=$1 AND item_id=$2",character,id))
                using(var r=c.ExecuteReader())
                    if(r.Read()){if(!r.IsDBNull(1)){r.Close();tx.Rollback();return new(false,"unknown-item-expiry",[],0,[]);}before=r.GetInt64(0);}
                try{changes.Add(new(id,before,checked(before+count)));}catch(OverflowException){tx.Rollback();return new(false,"item-overflow",[],0,[]);}
            }
            var terms=new LocalMailClaimTerms(ClaimRevision,attachmentIds,loot,resources.ToArray());
            var command=_inventory.Command(account,character,key,inventory.Revision,now,ClaimKind,changes.ToArray(),JsonSerializer.SerializeToElement(terms));
            itemEvent=_inventory.Write(db,tx,command,()=>Target("inventory")).ItemEventId;
        }
        else Target("resources");
        beforeCommit?.Invoke();
        tx.Commit();
        return new(true,itemEvent>0?"claimed-with-items":"claimed",resources.ToArray(),itemEvent,attachmentIds);
    }
    private bool Admitted(LocalMailLoot l)=>l.Value>0 && (l.Type==1 && l.SubType is >=1 and <=5 || l.Type==2 && Catalogue.IsItem(l.SubType));

    // Inventory rule (called from NativeBuildingSpeedups for every replayed
    // continuation of this kind): the item delta must be exactly the claimed
    // attachments of this operation key, committed in the same transaction.
    public static void VerifyItemClaim(NativeItemContinuationCommand command,Func<string,object[],object?> scalar)
    {
        var terms=command.Terms.Deserialize<LocalMailClaimTerms>()??throw new InvalidDataException("Mail claim terms absent");
        if(NativeItemContinuationStore.Canonical(JsonSerializer.SerializeToElement(terms))!=NativeItemContinuationStore.Canonical(command.Terms) ||
           terms.Revision!=ClaimRevision || terms.AttachmentIds is null || terms.Loot is null || terms.Resources is null || terms.AttachmentIds.Length==0)
            throw new InvalidDataException("Exact mail claim terms required");
        var stored=scalar("SELECT coalesce(jsonb_agg(jsonb_build_object('id',a.id,'loot',a.loot) ORDER BY a.id),'[]'::jsonb)::text FROM local_mail_attachments a JOIN local_mails m ON m.id=a.mail_id WHERE m.character_id=$1 AND a.claim_key=$2 AND a.claim_kind='inventory' AND a.claimed_ms=$3",
            [command.CharacterId,command.OperationKey,command.CommittedMs]) as string??"[]";
        var rows=JsonSerializer.Deserialize<StoredAttachment[]>(stored)!;
        if(!rows.Select(r=>r.id).SequenceEqual(terms.AttachmentIds) ||
           NativeItemContinuationStore.Canonical(JsonSerializer.SerializeToElement(rows.SelectMany(r=>r.loot)))!=NativeItemContinuationStore.Canonical(JsonSerializer.SerializeToElement(terms.Loot)))
            throw new InvalidDataException("Mail claim attachments differ from the inventory journal");
        var items=terms.Loot.Where(l=>l.Type==2).GroupBy(l=>l.SubType).OrderBy(g=>g.Key).Select(g=>(Id:g.Key,Count:g.Sum(l=>l.Value))).ToArray();
        if(!command.Changes.Select(c=>(c.Id,checked(c.After-c.Before))).SequenceEqual(items))
            throw new InvalidDataException("Mail claim item delta differs");
        var gains=terms.Loot.Where(l=>l.Type==1).GroupBy(l=>l.SubType).OrderBy(g=>g.Key).Select(g=>(Type:g.Key,Value:g.Sum(l=>l.Value))).ToArray();
        if(!terms.Resources.Select(r=>(r.Type,checked(r.After-r.Before))).SequenceEqual(gains) || terms.Resources.Any(r=>r.Before<0))
            throw new InvalidDataException("Mail claim resource credit differs");
    }
    public static long InventoryClaimCount(long character,Func<string,object[],object?> scalar)
    {
        // Databases without the mail feature have no mail tables and no claims.
        if(scalar("SELECT to_regclass('public.local_mail_attachments') IS NOT NULL",[]) is not true)return 0;
        return scalar("SELECT count(DISTINCT a.claim_key) FROM local_mail_attachments a JOIN local_mails m ON m.id=a.mail_id WHERE m.character_id=$1 AND a.claim_kind='inventory'",[character]) is long n?n:0;
    }
    private sealed record StoredAttachment(long id,LocalMailLoot[] loot);

    // ---- Storage helpers -------------------------------------------------------------------------

    private long Insert(NpgsqlConnection db,NpgsqlTransaction tx,LocalMailDraft d)
    {
        if(!Boxes.Contains(d.Box) || d.Body.Length>1_000_000 || d.Attachments.Any(l=>!Admitted(l)))
            throw new InvalidDataException("Mail box or attachment is outside local-mail-v1");
        if(Scalar(db,tx,"SELECT id FROM characters WHERE id=$1",d.Character) is not long)throw new InvalidDataException("Unknown mail owner");
        Lock(db,tx,d.Character);
        if(d.DedupeKey is not null && Scalar(db,tx,"SELECT id FROM local_mails WHERE character_id=$1 AND dedupe_key=$2",d.Character,d.DedupeKey) is long existing)
            return existing;
        var now=NowMs;
        var last=Scalar(db,tx,"SELECT max(timestamp_us) FROM local_mails WHERE character_id=$1",d.Character) as long?;
        var ts=Math.Max(checked(now*1000),checked((last??0)+1)); // Client Timestamp is microseconds (MailHandler: time/1e6).
        var id=(long)Scalar(db,tx,"""
            INSERT INTO local_mails(character_id,box,mail_type,sender,sender_info,receiver,receiver_info,title,body,timestamp_us,template_id,source,dedupe_key,sender_character_id,created_ms)
            VALUES($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11,$12,$13,$14,$15) RETURNING id
            """,d.Character,d.Box,d.Type,d.Sender,d.SenderInfo,d.Receiver,d.ReceiverInfo,d.Title,d.Body,ts,
            (object?)d.TemplateId??DBNull.Value,d.Source,(object?)d.DedupeKey??DBNull.Value,(object?)d.SenderCharacter??DBNull.Value,now)!;
        // One attachment per mail keeps the client's per-mail claim flag exact.
        if(d.Attachments.Length>0)
            Exec(db,tx,"INSERT INTO local_mail_attachments(mail_id,loot) VALUES($1,$2::jsonb)",id,JsonSerializer.Serialize(d.Attachments));
        Exec(db,tx,"INSERT INTO local_mail_outbox(character_id,mail_id,kind,created_ms) VALUES($1,$2,'new',$3)",d.Character,id,now);
        return id;
    }
    private static void Lock(NpgsqlConnection db,NpgsqlTransaction tx,long character)=>
        Exec(db,tx,"SELECT pg_advisory_xact_lock(726519001,$1)",checked((int)character));
    private static string BoxFilter(string? box)=>box is null or "" or "All"?"":box;
    public static long ParseId(string id)=>long.TryParse(id,NumberStyles.None,CultureInfo.InvariantCulture,out var v) && v>0?v:-1;
    private static LocalMailEntity[] ReadMails(NpgsqlConnection db,NpgsqlTransaction? tx,string where,params object[] args)
    {
        var mails=Rows(db,tx,"SELECT m.id,m.character_id,m.box,m.prev_box,m.mail_type,m.sender,m.sender_info,m.receiver,m.receiver_info,m.title,m.body,m.status,m.timestamp_us,m.addition FROM local_mails m WHERE "+where,args);
        if(mails.Count==0)return [];
        var ids=mails.Select(r=>Convert.ToInt64(r[0],CultureInfo.InvariantCulture)).ToArray();
        var attachments=Rows(db,tx,"SELECT mail_id,id,loot::text,claimed_ms IS NOT NULL FROM local_mail_attachments WHERE mail_id=ANY($1) ORDER BY id",ids)
            .GroupBy(r=>Convert.ToInt64(r[0],CultureInfo.InvariantCulture))
            .ToDictionary(g=>g.Key,g=>g.Select(r=>new LocalMailAttachment(Convert.ToInt64(r[1],CultureInfo.InvariantCulture),
                JsonSerializer.Deserialize<LocalMailLoot[]>((string)r[2])!,(bool)r[3])).ToArray());
        return mails.Select(r=>
        {
            var id=Convert.ToInt64(r[0],CultureInfo.InvariantCulture);
            return new LocalMailEntity(id,Convert.ToInt64(r[1],CultureInfo.InvariantCulture),(string)r[2],r[3] as string,(string)r[4],(string)r[5],
                (string)r[6],(string)r[7],(string)r[8],(string)r[9],(byte[])r[10],Convert.ToInt32(r[11],CultureInfo.InvariantCulture),
                Convert.ToInt64(r[12],CultureInfo.InvariantCulture),r[13] as byte[],attachments.GetValueOrDefault(id)??[]);
        }).ToArray();
    }
    private static NpgsqlCommand Cmd(NpgsqlConnection db,NpgsqlTransaction? tx,string sql,params object[] args)
    {var c=new NpgsqlCommand(sql,db,tx);foreach(var v in args)c.Parameters.AddWithValue(v);return c;}
    private static object? Scalar(NpgsqlConnection db,NpgsqlTransaction? tx,string sql,params object[] args)
    {using var c=Cmd(db,tx,sql,args);var v=c.ExecuteScalar();return v is DBNull?null:v;}
    private static int Exec(NpgsqlConnection db,NpgsqlTransaction? tx,string sql,params object[] args)
    {using var c=Cmd(db,tx,sql,args);return c.ExecuteNonQuery();}
    private static List<object[]> Rows(NpgsqlConnection db,NpgsqlTransaction? tx,string sql,params object[] args)
    {
        using var c=Cmd(db,tx,sql,args);using var r=c.ExecuteReader();var rows=new List<object[]>();
        while(r.Read()){var v=new object[r.FieldCount];r.GetValues(v);rows.Add(v);}
        return rows;
    }
}
