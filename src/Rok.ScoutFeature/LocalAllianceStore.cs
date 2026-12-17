using System.Collections.Concurrent;
using System.Text.Json;
using Npgsql;
using Rok.Persistence;
using Rok.CityUpgradeV286;
using Rok.ConstructionV231;

public sealed record LocalAllianceView(long Id,int Kingdom,string Name,string Abbr,string Logo,int Lang,string Desc,bool Open,int Color,
    long PowerLimit,string Welcome,long Owner,long Created);
public sealed record LocalAllianceMember(long Character,long Alliance,int Grade,int Title,long Joined);
public sealed record LocalAlliancePlayer(long Character,long Account,string Name,int Civilization,int Kingdom,int HallLevel,long Power,
    long Alliance,string AllianceName,string AllianceAbbr);
public sealed record LocalAllianceEvent(long Id,long Character,string Kind,long Alliance,long Subject,string Data);
public sealed record LocalHelpRequest(long Id,string Key,long Alliance,long Character,int Type,string Target,string JobKind,long JobId,
    int Level,int SubType,int Max,int Count,long Created);
public sealed record LocalChatMessage(long Id,string Channel,long ChannelId,long Character,string Name,long Alliance,string Abbr,string Content,long Created);
public sealed record LocalAllianceResult(int Code,long AllianceId=0,bool GemsChanged=false);
public sealed record LocalHelpOutcome(int Code,int Helped);

// Sessions of this host by character (multiplayer online state and chat fan-out).
public static class LocalAllianceOnline
{
    private static readonly ConcurrentDictionary<long,int> Sessions=new();
    public static void Enter(long character)=>Sessions.AddOrUpdate(character,1,(_,n)=>n+1);
    public static void Leave(long character){if(Sessions.AddOrUpdate(character,0,(_,n)=>Math.Max(0,n-1))==0)Sessions.TryRemove(new KeyValuePair<long,int>(character,0));}
    public static bool IsOnline(long character)=>Sessions.TryGetValue(character,out var n) && n>0;
    public static long[] Characters=>Sessions.Where(p=>p.Value>0).Select(p=>p.Key).ToArray();
}

// Own rule local-alliance-v1 (docs/local-rules/alliance.md). Alliances, members,
// applications, invites, help and chat in PostgreSQL. Every mutation runs under
// one advisory transaction lock, so the event outbox ids follow commit order and
// a per-session cursor (like the mail/production outboxes) never skips an event.
public sealed partial class LocalAllianceStore:IDisposable
{
    public const long PlayerIdBase=1_000_000;
    private const long MutationLock=726510777;
    private readonly NpgsqlDataSource _data;
    private readonly TimeProvider _clock;
    private readonly Func<long,long,long?>? _power;
    public LocalAllianceRules Rules { get; }

    public LocalAllianceStore(string connection,LocalAllianceRules rules,TimeProvider? clock=null,Func<long,long,long?>? power=null)
    {
        var c=new NpgsqlConnectionStringBuilder(connection);
        if(c.Host!="127.0.0.1" || c.Port!=15432 || string.IsNullOrEmpty(c.Password) ||
           !System.Text.RegularExpressions.Regex.IsMatch(c.Database??"","^rok_dgwt_[a-f0-9]{32}$"))
            throw new ArgumentException("Owned authenticated loopback database required");
        Rules=rules;_clock=clock??TimeProvider.System;_power=power;_data=NpgsqlDataSource.Create(c.ToString());
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();
        Scalar(db,tx,"SELECT pg_advisory_xact_lock($1)",MutationLock);
        Exec(db,tx,"""
            CREATE TABLE IF NOT EXISTS local_alliances(
             id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,kingdom_id integer NOT NULL,
             name text NOT NULL,abbr text NOT NULL,logo text NOT NULL,lang integer NOT NULL,description text NOT NULL,
             open boolean NOT NULL,color integer NOT NULL,power_limit bigint NOT NULL DEFAULT 0 CHECK(power_limit>=0),
             welcome text NOT NULL DEFAULT '',owner_id bigint NOT NULL REFERENCES characters(id),
             created_ms bigint NOT NULL,disbanded_ms bigint,rule_revision text NOT NULL);
            CREATE UNIQUE INDEX IF NOT EXISTS local_alliances_name ON local_alliances(lower(name)) WHERE disbanded_ms IS NULL;
            CREATE UNIQUE INDEX IF NOT EXISTS local_alliances_abbr ON local_alliances(lower(abbr)) WHERE disbanded_ms IS NULL;
            CREATE TABLE IF NOT EXISTS local_alliance_members(
             character_id bigint PRIMARY KEY REFERENCES characters(id),alliance_id bigint NOT NULL REFERENCES local_alliances(id),
             grade integer NOT NULL CHECK(grade IN (1,2,3,4,6)),title integer NOT NULL DEFAULT 0 CHECK(title BETWEEN 0 AND 12),
             joined_ms bigint NOT NULL);
            CREATE UNIQUE INDEX IF NOT EXISTS local_alliance_members_owner ON local_alliance_members(alliance_id) WHERE grade=6;
            CREATE INDEX IF NOT EXISTS local_alliance_members_alliance ON local_alliance_members(alliance_id);
            CREATE TABLE IF NOT EXISTS local_alliance_applications(
             alliance_id bigint NOT NULL REFERENCES local_alliances(id),character_id bigint NOT NULL REFERENCES characters(id),
             applied_ms bigint NOT NULL,PRIMARY KEY(alliance_id,character_id));
            CREATE TABLE IF NOT EXISTS local_alliance_invites(
             alliance_id bigint NOT NULL REFERENCES local_alliances(id),character_id bigint NOT NULL REFERENCES characters(id),
             inviter_id bigint NOT NULL REFERENCES characters(id),invited_ms bigint NOT NULL,PRIMARY KEY(alliance_id,character_id));
            CREATE TABLE IF NOT EXISTS local_alliance_events(
             id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,character_id bigint NOT NULL REFERENCES characters(id),
             kind text NOT NULL,alliance_id bigint NOT NULL,subject bigint NOT NULL DEFAULT 0,data jsonb NOT NULL DEFAULT '{}',
             created_ms bigint NOT NULL);
            CREATE INDEX IF NOT EXISTS local_alliance_events_character ON local_alliance_events(character_id,id);
            CREATE TABLE IF NOT EXISTS local_alliance_help_requests(
             id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,help_key text NOT NULL UNIQUE CHECK(help_key ~ '^[a-f0-9]{32}$'),
             alliance_id bigint NOT NULL REFERENCES local_alliances(id),character_id bigint NOT NULL REFERENCES characters(id),
             type integer NOT NULL CHECK(type IN (1,3,4)),target text NOT NULL,job_kind text NOT NULL CHECK(job_kind IN ('city','construction','research','resource','healing')),
             job_id bigint NOT NULL,level integer NOT NULL,sub_type integer NOT NULL,max_count integer NOT NULL CHECK(max_count>0),
             help_count integer NOT NULL DEFAULT 0 CHECK(help_count BETWEEN 0 AND max_count),created_ms bigint NOT NULL,closed_ms bigint,
             rule_revision text NOT NULL);
            CREATE UNIQUE INDEX IF NOT EXISTS local_alliance_help_requests_open ON local_alliance_help_requests(job_kind,job_id) WHERE closed_ms IS NULL;
            CREATE TABLE IF NOT EXISTS local_alliance_helps(
             request_id bigint NOT NULL REFERENCES local_alliance_help_requests(id),helper_id bigint NOT NULL REFERENCES characters(id),
             reduction_ms bigint NOT NULL CHECK(reduction_ms>0),helped_ms bigint NOT NULL,PRIMARY KEY(request_id,helper_id));
            CREATE TABLE IF NOT EXISTS local_chat_messages(
             id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,channel text NOT NULL CHECK(channel IN ('world','alliance')),
             channel_id bigint NOT NULL,character_id bigint NOT NULL REFERENCES characters(id),name text NOT NULL,
             alliance_id bigint NOT NULL,abbr text NOT NULL,content text NOT NULL,created_ms bigint NOT NULL);
            CREATE INDEX IF NOT EXISTS local_chat_messages_channel ON local_chat_messages(channel,channel_id,id);
            """);
        if(rules.Settings.HelpEnabled)
        {
            LocalHelpEffects.Install(db,tx);
            // Widen the job outboxes by the help notification kind (existing kinds stay valid).
            Exec(db,tx,"""
                DO $$ BEGIN
                 ALTER TABLE local_alliance_help_requests DROP CONSTRAINT IF EXISTS local_alliance_help_requests_type_check;
                 ALTER TABLE local_alliance_help_requests ADD CONSTRAINT local_alliance_help_requests_type_check CHECK(type IN (1,3,4));
                 ALTER TABLE local_alliance_help_requests DROP CONSTRAINT IF EXISTS local_alliance_help_requests_job_kind_check;
                 ALTER TABLE local_alliance_help_requests ADD CONSTRAINT local_alliance_help_requests_job_kind_check
                  CHECK(job_kind IN ('city','construction','research','resource','healing'));
                 IF to_regclass('public.native_resource_build_v319_outbox') IS NOT NULL THEN
                  ALTER TABLE native_resource_build_v319_outbox DROP CONSTRAINT IF EXISTS native_resource_build_v319_outbox_kind_check;
                  ALTER TABLE native_resource_build_v319_outbox ADD CONSTRAINT native_resource_build_v319_outbox_kind_check
                   CHECK(kind IN ('begin','complete') OR kind ~ '^help:[a-f0-9]{32}$');
                 END IF;
                 IF to_regclass('public.native_construction_v231_outbox') IS NOT NULL THEN
                  ALTER TABLE native_construction_v231_outbox DROP CONSTRAINT IF EXISTS native_construction_v231_outbox_kind_check;
                  ALTER TABLE native_construction_v231_outbox ADD CONSTRAINT native_construction_v231_outbox_kind_check
                   CHECK(kind IN ('begin','complete') OR kind ~ '^help:[a-f0-9]{32}$');
                 END IF;
                 IF to_regclass('public.native_city_upgrade_v286_outbox') IS NOT NULL THEN
                  ALTER TABLE native_city_upgrade_v286_outbox DROP CONSTRAINT IF EXISTS native_city_upgrade_v286_outbox_kind_check;
                  ALTER TABLE native_city_upgrade_v286_outbox ADD CONSTRAINT native_city_upgrade_v286_outbox_kind_check
                   CHECK(kind IN ('begin','complete') OR kind ~ '^speedup:[a-f0-9]{32}$' OR kind ~ '^help:[a-f0-9]{32}$');
                 END IF;
                END $$;
                """);
        }
        if(rules.Ext is not null)InstallExtension(db,tx); // local-alliance-ext-v1
        if(rules.Territory is not null)InstallTerritory(db,tx); // local-alliance-territory-v1
        if(rules.Social is not null)InstallSocial(db,tx); // local-alliance-v3
        tx.Commit();
    }

    public void Dispose()=>_data.Dispose();
    public long Now=>_clock.GetUtcNow().ToUnixTimeMilliseconds();
    internal static NpgsqlCommand Cmd(NpgsqlConnection db,NpgsqlTransaction? tx,string sql,params object?[] values)
    {var c=new NpgsqlCommand(sql,db,tx);foreach(var v in values)c.Parameters.AddWithValue(v??DBNull.Value);return c;}
    internal static int Exec(NpgsqlConnection db,NpgsqlTransaction? tx,string sql,params object?[] values){using var c=Cmd(db,tx,sql,values);return c.ExecuteNonQuery();}
    internal static object? Scalar(NpgsqlConnection db,NpgsqlTransaction? tx,string sql,params object?[] values){using var c=Cmd(db,tx,sql,values);return c.ExecuteScalar();}

    // Central query: alliance of a character (0 = none).
    public static long AllianceOf(NpgsqlConnection db,NpgsqlTransaction? tx,long character)
        =>Scalar(db,tx,"SELECT alliance_id FROM local_alliance_members WHERE character_id=$1",character) as long? ?? 0L;
    public long AllianceOf(long character){using var db=_data.OpenConnection();return AllianceOf(db,null,character);}

    // One serialized mutation: advisory lock, ownership check of the acting character.
    private T Mutate<T>(long account,long character,Func<NpgsqlConnection,NpgsqlTransaction,long,T> action,bool commit=true)
    {
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();
        Scalar(db,tx,"SELECT pg_advisory_xact_lock($1)",MutationLock);
        if(Scalar(db,tx,"SELECT id FROM characters WHERE id=$1 AND account_id=$2 FOR UPDATE",character,account) is not long)
            throw new UnauthorizedAccessException("Foreign alliance character");
        var result=action(db,tx,Now);
        if(commit)tx.Commit();else tx.Rollback(); // checks (local-alliance-territory-v1 1125) never persist
        return result;
    }

    // ---- reads ----
    private const string AllianceColumns="id,kingdom_id,name,abbr,logo,lang,description,open,color,power_limit,welcome,owner_id,created_ms";
    private static LocalAllianceView ReadAlliance(NpgsqlDataReader r)=>new(r.GetInt64(0),r.GetInt32(1),r.GetString(2),r.GetString(3),r.GetString(4),
        r.GetInt32(5),r.GetString(6),r.GetBoolean(7),r.GetInt32(8),r.GetInt64(9),r.GetString(10),r.GetInt64(11),r.GetInt64(12));
    internal static LocalAllianceView? Alliance(NpgsqlConnection db,NpgsqlTransaction? tx,long id,bool forUpdate=false)
    {
        using var c=Cmd(db,tx,$"SELECT {AllianceColumns} FROM local_alliances WHERE id=$1 AND disbanded_ms IS NULL"+(forUpdate?" FOR UPDATE":""),id);
        using var r=c.ExecuteReader();return r.Read()?ReadAlliance(r):null;
    }
    public LocalAllianceView? Alliance(long id){using var db=_data.OpenConnection();return Alliance(db,null,id);}
    public LocalAllianceView[] Alliances(int kingdom,string? namePrefix=null,string? abbr=null,int limit=50)
    {
        using var db=_data.OpenConnection();
        var sql=$"SELECT {AllianceColumns} FROM local_alliances WHERE disbanded_ms IS NULL AND kingdom_id=$1";
        var args=new List<object?>{kingdom};
        if(namePrefix is not null){args.Add(namePrefix.ToLowerInvariant().Replace("\\","\\\\").Replace("%","\\%").Replace("_","\\_")+"%");sql+=" AND lower(name) LIKE $2";}
        if(abbr is not null){args.Add(abbr.ToLowerInvariant());sql+=$" AND lower(abbr)=${args.Count}";}
        args.Add(limit);sql+=$" ORDER BY id LIMIT ${args.Count}";
        using var c=Cmd(db,null,sql,args.ToArray());using var r=c.ExecuteReader();var list=new List<LocalAllianceView>();
        while(r.Read())list.Add(ReadAlliance(r));return list.ToArray();
    }
    internal static LocalAllianceMember? Member(NpgsqlConnection db,NpgsqlTransaction? tx,long character)
    {
        using var c=Cmd(db,tx,"SELECT character_id,alliance_id,grade,title,joined_ms FROM local_alliance_members WHERE character_id=$1",character);
        using var r=c.ExecuteReader();return r.Read()?new(r.GetInt64(0),r.GetInt64(1),r.GetInt32(2),r.GetInt32(3),r.GetInt64(4)):null;
    }
    public LocalAllianceMember? Member(long character){using var db=_data.OpenConnection();return Member(db,null,character);}
    internal static LocalAllianceMember[] Members(NpgsqlConnection db,NpgsqlTransaction? tx,long alliance)
    {
        using var c=Cmd(db,tx,"SELECT character_id,alliance_id,grade,title,joined_ms FROM local_alliance_members WHERE alliance_id=$1 ORDER BY grade DESC,joined_ms,character_id",alliance);
        using var r=c.ExecuteReader();var list=new List<LocalAllianceMember>();
        while(r.Read())list.Add(new(r.GetInt64(0),r.GetInt64(1),r.GetInt32(2),r.GetInt32(3),r.GetInt64(4)));return list.ToArray();
    }
    public LocalAllianceMember[] Members(long alliance){using var db=_data.OpenConnection();return Members(db,null,alliance);}
    public int MemberCount(long alliance){using var db=_data.OpenConnection();return checked((int)(long)Scalar(db,null,"SELECT count(*) FROM local_alliance_members WHERE alliance_id=$1",alliance)!);}

    public LocalAlliancePlayer? Player(long character){using var db=_data.OpenConnection();return Player(db,null,character);}
    internal LocalAlliancePlayer? Player(NpgsqlConnection db,NpgsqlTransaction? tx,long character)
    {
        long account;string name;int civilization,kingdom;
        using(var c=Cmd(db,tx,"SELECT account_id,name,civilization,kingdom_id FROM characters WHERE id=$1",character))
        using(var r=c.ExecuteReader()){if(!r.Read())return null;account=r.GetInt64(0);name=r.GetString(1);civilization=r.GetInt32(2);kingdom=r.GetInt32(3);}
        var hall=Scalar(db,tx,"SELECT level FROM buildings WHERE character_id=$1 AND id='1'",character) as int? ?? 1;
        long alliance=0;string allianceName="",abbr="";
        using(var c=Cmd(db,tx,"SELECT a.id,a.name,a.abbr FROM local_alliance_members m JOIN local_alliances a ON a.id=m.alliance_id WHERE m.character_id=$1",character))
        using(var r=c.ExecuteReader())if(r.Read()){alliance=r.GetInt64(0);allianceName=r.GetString(1);abbr=r.GetString(2);}
        return new(character,account,name,civilization,kingdom,hall,Power(db,tx,account,character),alliance,allianceName,abbr);
    }
    // Current power from the power store when wired; else the recorded peak (0 without a record).
    private long Power(NpgsqlConnection db,NpgsqlTransaction? tx,long account,long character)
    {
        try{if(_power?.Invoke(account,character) is long value)return value;}catch(Exception error) when(error is InvalidDataException or InvalidOperationException or UnauthorizedAccessException or KeyNotFoundException){}
        if(Scalar(db,tx,"SELECT to_regclass('public.native_power_v105_state') IS NOT NULL") is not true)return 0;
        return Scalar(db,tx,"SELECT peak FROM native_power_v105_state WHERE character_id=$1",character) as long? ?? 0L;
    }
    // Same ApiResourceNtf shape as PostgresNativeGameStore.BuildingResources.
    public Dictionary<string,object?> Wallet(long character)
    {
        using var db=_data.OpenConnection();using var c=Cmd(db,null,"SELECT kind,amount FROM resources WHERE character_id=$1",character);
        using var r=c.ExecuteReader();var values=new Dictionary<string,long>();while(r.Read())values[r.GetString(0)]=r.GetInt64(1);
        return new(){["Res"]=new[]{("food",1),("wood",2),("stone",3),("gold",4),("gems",5)}.Select(v=>(object)new Dictionary<string,object?>{["Type"]=v.Item2,["Value"]=values.GetValueOrDefault(v.Item1)}).ToArray()};
    }
    public long AlliancePower(long alliance)=>Members(alliance).Sum(m=>Player(m.Character)?.Power??0);
    public (long Character,long Applied)[] Applications(long alliance)
    {
        using var db=_data.OpenConnection();using var c=Cmd(db,null,"SELECT character_id,applied_ms FROM local_alliance_applications WHERE alliance_id=$1 ORDER BY applied_ms,character_id",alliance);
        using var r=c.ExecuteReader();var list=new List<(long,long)>();while(r.Read())list.Add((r.GetInt64(0),r.GetInt64(1)));return list.ToArray();
    }
    public bool HasApplied(long alliance,long character)
    {using var db=_data.OpenConnection();return Scalar(db,null,"SELECT EXISTS(SELECT 1 FROM local_alliance_applications WHERE alliance_id=$1 AND character_id=$2)",alliance,character) is true;}
    public (long Character,long Invited)[] InvitesOf(long alliance)
    {
        using var db=_data.OpenConnection();using var c=Cmd(db,null,"SELECT character_id,invited_ms FROM local_alliance_invites WHERE alliance_id=$1 ORDER BY invited_ms,character_id",alliance);
        using var r=c.ExecuteReader();var list=new List<(long,long)>();while(r.Read())list.Add((r.GetInt64(0),r.GetInt64(1)));return list.ToArray();
    }
    public (long Alliance,long Invited)[] InvitesFor(long character)
    {
        using var db=_data.OpenConnection();using var c=Cmd(db,null,"SELECT i.alliance_id,i.invited_ms FROM local_alliance_invites i JOIN local_alliances a ON a.id=i.alliance_id AND a.disbanded_ms IS NULL WHERE i.character_id=$1 ORDER BY i.invited_ms",character);
        using var r=c.ExecuteReader();var list=new List<(long,long)>();while(r.Read())list.Add((r.GetInt64(0),r.GetInt64(1)));return list.ToArray();
    }
    public LocalAlliancePlayer[] SearchPlayers(int kingdom,string? prefix,bool exact,bool withoutAlliance,long exclude,int limit=50)
    {
        using var db=_data.OpenConnection();
        var sql="SELECT c.id FROM characters c WHERE c.kingdom_id=$1 AND c.id<>$2 AND c.civilization>0";var args=new List<object?>{kingdom,exclude};
        if(prefix is not null){args.Add(exact?prefix.ToLowerInvariant():prefix.ToLowerInvariant().Replace("\\","\\\\").Replace("%","\\%").Replace("_","\\_")+"%");sql+=exact?$" AND lower(c.name)=${args.Count}":$" AND lower(c.name) LIKE ${args.Count}";}
        if(withoutAlliance)sql+=" AND NOT EXISTS(SELECT 1 FROM local_alliance_members m WHERE m.character_id=c.id)";
        args.Add(limit);sql+=$" ORDER BY c.id LIMIT ${args.Count}";
        var ids=new List<long>();using(var c=Cmd(db,null,sql,args.ToArray()))using(var r=c.ExecuteReader())while(r.Read())ids.Add(r.GetInt64(0));
        return ids.Select(id=>Player(db,null,id)).OfType<LocalAlliancePlayer>().ToArray();
    }
    public int HelpsGivenTotal(long character)
    {using var db=_data.OpenConnection();return checked((int)(long)Scalar(db,null,"SELECT count(*) FROM local_alliance_helps WHERE helper_id=$1",character)!);}

    // ---- events ----
    private static void Emit(NpgsqlConnection db,NpgsqlTransaction tx,IEnumerable<long> recipients,string kind,long alliance,long subject,long now,object? data=null)
    {
        var json=data is null?"{}":JsonSerializer.Serialize(data);
        foreach(var to in recipients.Distinct())
            Exec(db,tx,"INSERT INTO local_alliance_events(character_id,kind,alliance_id,subject,data,created_ms) VALUES($1,$2,$3,$4,$5::jsonb,$6)",to,kind,alliance,subject,json,now);
    }
    private static long[] MemberIds(NpgsqlConnection db,NpgsqlTransaction tx,long alliance)=>Members(db,tx,alliance).Select(m=>m.Character).ToArray();
    private long[] Permitted(NpgsqlConnection db,NpgsqlTransaction tx,long alliance,int function)
        =>Masks(db,tx,alliance) is var masks?Members(db,tx,alliance).Where(m=>Rules.Allowed(function,m.Grade,m.Title,masks)).Select(m=>m.Character).ToArray():[];
    public long EventWatermark(long character)
    {using var db=_data.OpenConnection();return (long)Scalar(db,null,"SELECT coalesce(max(id),0) FROM local_alliance_events WHERE character_id=$1",character)!;}
    public LocalAllianceEvent[] Events(long character,long after,int limit=64)
    {
        using var db=_data.OpenConnection();
        using var c=Cmd(db,null,"SELECT id,character_id,kind,alliance_id,subject,data::text FROM local_alliance_events WHERE character_id=$1 AND id>$2 ORDER BY id LIMIT $3",character,after,limit);
        using var r=c.ExecuteReader();var list=new List<LocalAllianceEvent>();
        while(r.Read())list.Add(new(r.GetInt64(0),r.GetInt64(1),r.GetString(2),r.GetInt64(3),r.GetInt64(4),r.GetString(5)));return list.ToArray();
    }
    private static void Audit(NpgsqlConnection db,NpgsqlTransaction tx,long character,string kind,object detail,long now)
        =>Exec(db,tx,"INSERT INTO actions(character_id,kind,detail,created_at) VALUES($1,$2,$3,$4)",character,kind,JsonSerializer.Serialize(detail),DateTimeOffset.FromUnixTimeMilliseconds(now));
    private static bool PayGems(NpgsqlConnection db,NpgsqlTransaction tx,long character,long gems)
        =>gems<=0 || Exec(db,tx,"UPDATE resources SET amount=amount-$2 WHERE character_id=$1 AND kind='gems' AND amount>=$2",character,gems)==1;
    private static int Kingdom(NpgsqlConnection db,NpgsqlTransaction tx,long character)=>(int)Scalar(db,tx,"SELECT kingdom_id FROM characters WHERE id=$1",character)!;

    // ---- membership ----
    public int CheckName(string? name)=>CheckUnique(LocalAllianceRules.NameError(name),"name",name,LocalAllianceCodes.NameExist);
    public int CheckAbbr(string? abbr)=>CheckUnique(LocalAllianceRules.AbbrError(abbr),"abbr",abbr,LocalAllianceCodes.AbbrExist);
    private int CheckUnique(int format,string column,string? value,int exists)
    {
        if(format!=LocalAllianceCodes.Ok)return format;
        using var db=_data.OpenConnection();
        return Scalar(db,null,$"SELECT EXISTS(SELECT 1 FROM local_alliances WHERE disbanded_ms IS NULL AND lower({column})=lower($1))",value) is true?exists:LocalAllianceCodes.Ok;
    }

    public LocalAllianceResult Create(long account,long character,string? name,string? abbr,string? logo,int lang,string? desc,bool open,int color,long powerLimit)
        =>Mutate(account,character,(db,tx,now)=>
        {
            if(Member(db,tx,character) is not null)return new LocalAllianceResult(LocalAllianceCodes.HaveAlliance);
            if(LocalAllianceRules.NameError(name) is var n && n!=LocalAllianceCodes.Ok)return new(n);
            if(LocalAllianceRules.AbbrError(abbr) is var a && a!=LocalAllianceCodes.Ok)return new(a);
            if(Scalar(db,tx,"SELECT EXISTS(SELECT 1 FROM local_alliances WHERE disbanded_ms IS NULL AND lower(name)=lower($1))",name) is true)return new(LocalAllianceCodes.NameExist);
            if(Scalar(db,tx,"SELECT EXISTS(SELECT 1 FROM local_alliances WHERE disbanded_ms IS NULL AND lower(abbr)=lower($1))",abbr) is true)return new(LocalAllianceCodes.AbbrExist);
            if((logo??"").Length>64 || (desc??"").Length>1000 || powerLimit<0)return new(LocalAllianceCodes.BadParam);
            if(!PayGems(db,tx,character,Rules.CreateGems))return new(LocalAllianceCodes.GemsLacking);
            var id=(long)Scalar(db,tx,"INSERT INTO local_alliances(kingdom_id,name,abbr,logo,lang,description,open,color,power_limit,owner_id,created_ms,rule_revision) VALUES($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11,$12) RETURNING id",
                Kingdom(db,tx,character),name,abbr,logo??"",lang,desc??"",open,color,powerLimit,character,now,Rules.Settings.Revision)!;
            Exec(db,tx,"INSERT INTO local_alliance_members(character_id,alliance_id,grade,title,joined_ms) VALUES($1,$2,6,0,$3)",character,id,now);
            TouchCastles(db,tx,[character]);
            LeavePending(db,tx,character,now);
            Emit(db,tx,[character],"chat_groups",id,character,now);
            Emit(db,tx,[character],"lgim_conv_add",id,character,now); // local-lgim-v1: alliance group conversation
            Audit(db,tx,character,"local_alliance_create",new{allianceId=id,name,abbr,gems=Rules.CreateGems,revision=Rules.Settings.Revision},now);
            return new(LocalAllianceCodes.Ok,id,Rules.CreateGems>0);
        });

    // fix/player-info-alliance: a castle shows its owner's alliance (CastleDecorator: Char.AllianceId/Alliance;
    // UIObjectMapCastlePopUp InitShow shows LC_COMMON_NONE while the map char's allianceId is 0). A new castle
    // revision makes the world pump send ApiCastleUpdateNtf to every session that knows the castle, always to
    // its owner (WorldMapSession.Own). Without it a city founded/joined in the running session kept AllianceId 0.
    private static void TouchCastles(NpgsqlConnection db,NpgsqlTransaction tx,IEnumerable<long> characters)
    {
        if(Scalar(db,tx,"SELECT to_regclass('public.world_objects') IS NOT NULL") is not true)return;
        foreach(var character in characters.Distinct())
        {
            var castle=Rok.Persistence.WorldCharIds.Castle(character);
            if(Rok.Persistence.WorldObjectRegistry.Get(db,tx,castle) is not null)Rok.Persistence.WorldObjectRegistry.Touch(db,tx,castle);
        }
    }

    // Removes the character's pending applications and invites (after joining elsewhere).
    private void LeavePending(NpgsqlConnection db,NpgsqlTransaction tx,long character,long now)
    {
        var applied=new List<long>();
        using(var c=Cmd(db,tx,"DELETE FROM local_alliance_applications WHERE character_id=$1 RETURNING alliance_id",character))
        using(var r=c.ExecuteReader())while(r.Read())applied.Add(r.GetInt64(0));
        foreach(var alliance in applied)Emit(db,tx,Permitted(db,tx,alliance,LocalAllianceRules.Approve),"apply_delete",alliance,character,now,new{players=new[]{character}});
        var invited=new List<long>();
        using(var c=Cmd(db,tx,"DELETE FROM local_alliance_invites WHERE character_id=$1 RETURNING alliance_id",character))
        using(var r=c.ExecuteReader())while(r.Read())invited.Add(r.GetInt64(0));
        foreach(var alliance in invited)Emit(db,tx,Permitted(db,tx,alliance,LocalAllianceRules.Invite),"invite_delete",alliance,character,now);
        if(invited.Count>0)Emit(db,tx,[character],"invites",0,character,now);
    }

    // local-alliance-member-cap-v1 (docs/local-rules/alliance-member-cap.md): base Alliance_Player_Limit + 5 per finished fortress
    // or sub fortress + 1 per 10 finished flags + completed alliance technique levels with buff 14001 (R22/R36). Off = fixed base.
    internal LocalAllianceMemberCap MemberCap(NpgsqlConnection db,NpgsqlTransaction? tx,long alliance)
    {
        if(!Rules.MemberCapGrows)return Rules.MemberCapOf(0,0,0);
        int fortresses=0,flags=0;
        foreach(var b in Buildings(db,tx,"alliance_id=$1 AND state='done'",alliance))
            if(b.Type is LocalAllianceTerritoryRules.Fortress or LocalAllianceTerritoryRules.SubFortress)fortresses++;
            else if(b.Type==LocalAllianceTerritoryRules.Flag)flags++;
        var technique=0d;
        if(Rules.Ext is {} ext && Scalar(db,tx,"SELECT to_regclass('public.local_alliance_techniques') IS NOT NULL") is true)
            foreach(var n in Nodes(db,tx,alliance))
                if(n.Level>0 && ext.Row(n.Type,n.Level) is {BuffType:LocalAllianceRules.MemberCapBuff} row)technique+=row.BuffValue;
        return Rules.MemberCapOf(fortresses,flags,technique);
    }
    public LocalAllianceMemberCap MemberCap(long alliance){using var db=_data.OpenConnection();return MemberCap(db,null,alliance);}

    private int JoinLocked(NpgsqlConnection db,NpgsqlTransaction tx,long alliance,long character,long now)
    {
        if(Member(db,tx,character) is not null)return LocalAllianceCodes.HaveAlliance;
        if((long)Scalar(db,tx,"SELECT count(*) FROM local_alliance_members WHERE alliance_id=$1",alliance)!>=MemberCap(db,tx,alliance).Total)return LocalAllianceCodes.MemberFull;
        Exec(db,tx,"INSERT INTO local_alliance_members(character_id,alliance_id,grade,title,joined_ms) VALUES($1,$2,1,0,$3)",character,alliance,now);
        TouchCastles(db,tx,[character]);
        LeavePending(db,tx,character,now);
        Emit(db,tx,MemberIds(db,tx,alliance),"join",alliance,character,now);
        Emit(db,tx,[character],"chat_groups",alliance,character,now);
        Emit(db,tx,[character],"help_can",alliance,character,now);
        Emit(db,tx,[character],"tech_buff",alliance,character,now); // local-alliance-ext-v1
        Emit(db,tx,[character],"lgim_join",alliance,character,now); // local-lgim-v1 member notice
        Audit(db,tx,character,"local_alliance_join",new{allianceId=alliance,revision=Rules.Settings.Revision},now);
        return LocalAllianceCodes.Ok;
    }

    // ApplyJoin: an open alliance or an existing invite joins directly; otherwise an application.
    public LocalAllianceResult Apply(long account,long character,long alliance,bool invited)
        =>Mutate(account,character,(db,tx,now)=>
        {
            if(Member(db,tx,character) is not null)return new LocalAllianceResult(LocalAllianceCodes.HaveAlliance);
            var view=Alliance(db,tx,alliance,true);
            if(view is null || view.Kingdom!=Kingdom(db,tx,character))return new(LocalAllianceCodes.NotFound);
            var hasInvite=Scalar(db,tx,"SELECT EXISTS(SELECT 1 FROM local_alliance_invites WHERE alliance_id=$1 AND character_id=$2)",alliance,character) is true;
            if(view.Open || invited && hasInvite)return new(JoinLocked(db,tx,alliance,character,now),alliance);
            if(Exec(db,tx,"INSERT INTO local_alliance_applications(alliance_id,character_id,applied_ms) VALUES($1,$2,$3) ON CONFLICT DO NOTHING",alliance,character,now)==1)
                Emit(db,tx,Permitted(db,tx,alliance,LocalAllianceRules.Approve),"apply",alliance,character,now);
            return new(LocalAllianceCodes.Applied,alliance);
        });

    // JoinOneStep: the first open alliance of the kingdom with a free place.
    public LocalAllianceResult JoinAny(long account,long character)
        =>Mutate(account,character,(db,tx,now)=>
        {
            if(Member(db,tx,character) is not null)return new LocalAllianceResult(LocalAllianceCodes.HaveAlliance);
            var open=new List<(long Id,long Count)>();
            using(var c=Cmd(db,tx,"SELECT a.id,(SELECT count(*) FROM local_alliance_members m WHERE m.alliance_id=a.id) FROM local_alliances a WHERE a.disbanded_ms IS NULL AND a.open AND a.kingdom_id=$1 ORDER BY a.id",Kingdom(db,tx,character)))
            using(var r=c.ExecuteReader())while(r.Read())open.Add((r.GetInt64(0),r.GetInt64(1)));
            long? id=null;
            foreach(var (candidate,count) in open)if(count<MemberCap(db,tx,candidate).Total){id=candidate;break;}
            if(id is null)return new(LocalAllianceCodes.NoOpenAlliance);
            Alliance(db,tx,id.Value,true);
            return new(JoinLocked(db,tx,id.Value,character,now),id.Value);
        });

    public LocalAllianceResult CancelApply(long account,long character,long alliance)
        =>Mutate(account,character,(db,tx,now)=>
        {
            if(Exec(db,tx,"DELETE FROM local_alliance_applications WHERE alliance_id=$1 AND character_id=$2",alliance,character)==1)
                Emit(db,tx,Permitted(db,tx,alliance,LocalAllianceRules.Approve),"apply_delete",alliance,character,now,new{players=new[]{character}});
            return new LocalAllianceResult(LocalAllianceCodes.Ok,alliance);
        });

    // Acting member with a permission (no alliance / foreign alliance / missing right are refused).
    private (LocalAllianceMember? Actor,int Code) Officer(NpgsqlConnection db,NpgsqlTransaction tx,long character,long requested,int function)
    {
        var actor=Member(db,tx,character);
        if(actor is null)return(null,LocalAllianceCodes.NoAlliance);
        if(requested!=0 && requested!=actor.Alliance)return(null,LocalAllianceCodes.NoPermission);
        if(function!=0 && !Rules.Allowed(function,actor.Grade,actor.Title,Masks(db,tx,actor.Alliance)))return(null,LocalAllianceCodes.NoPermission);
        Alliance(db,tx,actor.Alliance,true);
        return(actor,LocalAllianceCodes.Ok);
    }

    public LocalAllianceResult Approve(long account,long character,long requested,IEnumerable<long> players,bool agree)
        =>Mutate(account,character,(db,tx,now)=>
        {
            var (actor,code)=Officer(db,tx,character,requested,LocalAllianceRules.Approve);
            if(actor is null)return new LocalAllianceResult(code);
            var result=LocalAllianceCodes.Ok;var refused=new List<long>();
            foreach(var player in players.Distinct())
            {
                if(Scalar(db,tx,"SELECT EXISTS(SELECT 1 FROM local_alliance_applications WHERE alliance_id=$1 AND character_id=$2)",actor.Alliance,player) is not true)continue;
                if(agree)
                {
                    if(Scalar(db,tx,"SELECT id FROM characters WHERE id=$1 FOR UPDATE",player) is not long)continue;
                    var joined=JoinLocked(db,tx,actor.Alliance,player,now);
                    if(joined==LocalAllianceCodes.MemberFull)result=joined;
                    if(joined!=LocalAllianceCodes.HaveAlliance)continue;
                }
                Exec(db,tx,"DELETE FROM local_alliance_applications WHERE alliance_id=$1 AND character_id=$2",actor.Alliance,player);refused.Add(player);
            }
            if(refused.Count>0)Emit(db,tx,Permitted(db,tx,actor.Alliance,LocalAllianceRules.Approve),"apply_delete",actor.Alliance,character,now,new{players=refused});
            return new(result,actor.Alliance);
        });

    public LocalAllianceResult Invite(long account,long character,long requested,long target)
        =>Mutate(account,character,(db,tx,now)=>
        {
            var (actor,code)=Officer(db,tx,character,requested,LocalAllianceRules.Invite);
            if(actor is null)return new LocalAllianceResult(code);
            if(target==character || Scalar(db,tx,"SELECT kingdom_id FROM characters WHERE id=$1",target) is not int kingdom || kingdom!=Kingdom(db,tx,character))return new(LocalAllianceCodes.BadParam);
            if(Member(db,tx,target) is not null)return new(LocalAllianceCodes.HaveAlliance);
            var day=now-now%86_400_000;
            if((long)Scalar(db,tx,"SELECT count(*) FROM local_alliance_invites WHERE alliance_id=$1 AND invited_ms>=$2",actor.Alliance,day)!>=Rules.InviteDailyLimit)return new(LocalAllianceCodes.InviteLimit);
            if(Exec(db,tx,"INSERT INTO local_alliance_invites(alliance_id,character_id,inviter_id,invited_ms) VALUES($1,$2,$3,$4) ON CONFLICT DO NOTHING",actor.Alliance,target,character,now)==1)
            {
                Emit(db,tx,[target],"invited",actor.Alliance,character,now);
                Emit(db,tx,Permitted(db,tx,actor.Alliance,LocalAllianceRules.Invite),"invite",actor.Alliance,target,now);
            }
            return new(LocalAllianceCodes.Ok,actor.Alliance);
        });

    public LocalAllianceResult CancelInvite(long account,long character,long requested,long target)
        =>Mutate(account,character,(db,tx,now)=>
        {
            var (actor,code)=Officer(db,tx,character,requested,LocalAllianceRules.Invite);
            if(actor is null)return new LocalAllianceResult(code);
            if(Exec(db,tx,"DELETE FROM local_alliance_invites WHERE alliance_id=$1 AND character_id=$2",actor.Alliance,target)==1)
            {
                Emit(db,tx,Permitted(db,tx,actor.Alliance,LocalAllianceRules.Invite),"invite_delete",actor.Alliance,target,now);
                Emit(db,tx,[target],"invites",actor.Alliance,target,now);
            }
            return new(LocalAllianceCodes.Ok,actor.Alliance);
        });

    public LocalAllianceResult RefuseInvite(long account,long character,long alliance)
        =>Mutate(account,character,(db,tx,now)=>
        {
            if(Exec(db,tx,"DELETE FROM local_alliance_invites WHERE alliance_id=$1 AND character_id=$2",alliance,character)==1)
                Emit(db,tx,Permitted(db,tx,alliance,LocalAllianceRules.Invite),"invite_delete",alliance,character,now);
            return new LocalAllianceResult(LocalAllianceCodes.Ok,alliance);
        });

    // Leaving closes the leaver's open help requests (own rule).
    private void RemoveMember(NpgsqlConnection db,NpgsqlTransaction tx,long alliance,long character,long now)
    {
        Exec(db,tx,"DELETE FROM local_alliance_members WHERE character_id=$1 AND alliance_id=$2",character,alliance);
        TouchCastles(db,tx,[character]);
        Exec(db,tx,"UPDATE local_alliance_help_requests SET closed_ms=$2 WHERE character_id=$1 AND closed_ms IS NULL",character,now);
        Emit(db,tx,[character],"chat_groups",0,character,now);
        Emit(db,tx,[character],"tech_buff",0,character,now); // local-alliance-ext-v1: buffs end
    }

    public LocalAllianceResult Quit(long account,long character,long requested)
        =>Mutate(account,character,(db,tx,now)=>
        {
            var actor=Member(db,tx,character);
            if(actor is null)return new LocalAllianceResult(LocalAllianceCodes.NoAlliance);
            if(requested!=0 && requested!=actor.Alliance)return new(LocalAllianceCodes.NoPermission);
            Alliance(db,tx,actor.Alliance,true);
            if(actor.Grade==LocalAllianceRules.Owner)
            {
                // Own rule: a sole owner leaving disbands; otherwise transfer or disband first.
                if(MemberIds(db,tx,actor.Alliance).Length>1)return new(LocalAllianceCodes.OwnerCantQuit);
                DisbandLocked(db,tx,actor.Alliance,character,now);return new(LocalAllianceCodes.Ok,actor.Alliance);
            }
            RemoveMember(db,tx,actor.Alliance,character,now);
            Emit(db,tx,[character],"lgim_leave",actor.Alliance,character,now); // local-lgim-v1 member notice
            Emit(db,tx,MemberIds(db,tx,actor.Alliance),"quit",actor.Alliance,character,now);
            Emit(db,tx,MemberIds(db,tx,actor.Alliance),"help_can",actor.Alliance,character,now);
            Audit(db,tx,character,"local_alliance_quit",new{allianceId=actor.Alliance},now);
            return new(LocalAllianceCodes.Ok,actor.Alliance);
        });

    public LocalAllianceResult Kick(long account,long character,long requested,long target)
        =>Mutate(account,character,(db,tx,now)=>
        {
            var (actor,code)=Officer(db,tx,character,requested,LocalAllianceRules.Kick);
            if(actor is null)return new LocalAllianceResult(code);
            var member=Member(db,tx,target);
            if(member is null || member.Alliance!=actor.Alliance || target==character)return new(LocalAllianceCodes.MemberNotFound);
            if(LocalAllianceRules.Rank(member.Grade,member.Title)>=LocalAllianceRules.Rank(actor.Grade,actor.Title))return new(LocalAllianceCodes.GradeTooLow);
            RemoveMember(db,tx,actor.Alliance,target,now);
            Emit(db,tx,[target],"lgim_leave",actor.Alliance,target,now); // local-lgim-v1 member notice
            Emit(db,tx,[target],"kicked",actor.Alliance,character,now);
            Emit(db,tx,MemberIds(db,tx,actor.Alliance),"quit",actor.Alliance,target,now);
            Emit(db,tx,MemberIds(db,tx,actor.Alliance),"help_can",actor.Alliance,target,now);
            Audit(db,tx,character,"local_alliance_kick",new{allianceId=actor.Alliance,target},now);
            return new(LocalAllianceCodes.Ok,actor.Alliance);
        });

    private void DisbandLocked(NpgsqlConnection db,NpgsqlTransaction tx,long alliance,long character,long now)
    {
        var members=MemberIds(db,tx,alliance);
        Emit(db,tx,members,"disband",alliance,character,now);
        foreach(var m in members){RemoveMember(db,tx,alliance,m,now);Emit(db,tx,[m],"lgim_conv_remove",alliance,m,now);} // local-lgim-v1
        Exec(db,tx,"DELETE FROM local_alliance_applications WHERE alliance_id=$1",alliance);
        var invited=new List<long>();
        using(var c=Cmd(db,tx,"DELETE FROM local_alliance_invites WHERE alliance_id=$1 RETURNING character_id",alliance))
        using(var r=c.ExecuteReader())while(r.Read())invited.Add(r.GetInt64(0));
        Emit(db,tx,invited,"invites",alliance,character,now);
        Exec(db,tx,"UPDATE local_alliance_help_requests SET closed_ms=$2 WHERE alliance_id=$1 AND closed_ms IS NULL",alliance,now);
        if(Rules.Territory is not null)RemoveAllianceBuildings(db,tx,alliance,now); // local-alliance-territory-v1
        Exec(db,tx,"UPDATE local_alliances SET disbanded_ms=$2 WHERE id=$1",alliance,now);
        Audit(db,tx,character,"local_alliance_disband",new{allianceId=alliance,members=members.Length},now);
    }

    public LocalAllianceResult Disband(long account,long character,long requested)
        =>Mutate(account,character,(db,tx,now)=>
        {
            var (actor,code)=Officer(db,tx,character,requested,LocalAllianceRules.Disband);
            if(actor is null)return new LocalAllianceResult(code);
            DisbandLocked(db,tx,actor.Alliance,character,now);
            return new(LocalAllianceCodes.Ok,actor.Alliance);
        });

    public LocalAllianceResult ChangeGrade(long account,long character,long requested,long target,int grade)
        =>Mutate(account,character,(db,tx,now)=>
        {
            var (actor,code)=Officer(db,tx,character,requested,LocalAllianceRules.ChangeGrade);
            if(actor is null)return new LocalAllianceResult(code);
            if(grade is <1 or >4)return new(LocalAllianceCodes.BadParam);
            var member=Member(db,tx,target);
            if(member is null || member.Alliance!=actor.Alliance || target==character)return new(LocalAllianceCodes.MemberNotFound);
            var rank=LocalAllianceRules.Rank(actor.Grade,actor.Title);
            if(LocalAllianceRules.Rank(member.Grade,member.Title)>=rank || grade>=rank)return new(LocalAllianceCodes.GradeTooLow);
            // Own rule (fix/r4-limit): at most R4Limit members of grade 4 (client AllianceHandler.GetR4Num, LC_ALLIANCE_MEMBER_MAXR4).
            if(grade==4 && member.Grade!=4 && (long)Scalar(db,tx,"SELECT count(*) FROM local_alliance_members WHERE alliance_id=$1 AND grade=4",actor.Alliance)!>=LocalAllianceRules.R4Limit)
                return new(LocalAllianceCodes.BadParam);
            Exec(db,tx,"UPDATE local_alliance_members SET grade=$2,title=CASE WHEN $2=4 THEN title ELSE 0 END WHERE character_id=$1",target,grade);
            Emit(db,tx,MemberIds(db,tx,actor.Alliance),"member_update",actor.Alliance,target,now);
            return new(LocalAllianceCodes.Ok,actor.Alliance);
        });

    // Own rule: a title needs grade Lv4 (alliance_official_privilege_role); it is unique per alliance.
    public LocalAllianceResult ChangeTitle(long account,long character,long requested,long target,int title)
        =>Mutate(account,character,(db,tx,now)=>
        {
            var (actor,code)=Officer(db,tx,character,requested,LocalAllianceRules.ChangeTitle);
            if(actor is null)return new LocalAllianceResult(code);
            if(title is <0 or >12)return new(LocalAllianceCodes.TitleNotFound);
            // Client UIObjectAllianceOfficialAppoint: only the president hands out Interior (ChangeInteriorTitle, R6 only);
            // a Senior officer cannot change their own title.
            if(title==1 && !Rules.Allowed(LocalAllianceRules.ChangeInteriorTitle,actor.Grade,actor.Title))return new(LocalAllianceCodes.NoPermission);
            if(target==character && actor.Grade!=LocalAllianceRules.Owner)return new(LocalAllianceCodes.NoPermission);
            var member=Member(db,tx,target);
            if(member is null || member.Alliance!=actor.Alliance)return new(LocalAllianceCodes.MemberNotFound);
            if(title!=0 && member.Grade!=4)return new(LocalAllianceCodes.GradeTooLow);
            var others=new List<long>();
            if(title!=0)
                using(var c=Cmd(db,tx,"UPDATE local_alliance_members SET title=0 WHERE alliance_id=$1 AND title=$2 AND character_id<>$3 RETURNING character_id",actor.Alliance,title,target))
                using(var r=c.ExecuteReader())while(r.Read())others.Add(r.GetInt64(0));
            Exec(db,tx,"UPDATE local_alliance_members SET title=$2 WHERE character_id=$1",target,title);
            foreach(var changed in others.Append(target))Emit(db,tx,MemberIds(db,tx,actor.Alliance),"member_update",actor.Alliance,changed,now);
            return new(LocalAllianceCodes.Ok,actor.Alliance);
        });

    public LocalAllianceResult TransferLeader(long account,long character,long requested,long target)
        =>Mutate(account,character,(db,tx,now)=>
        {
            var actor=Member(db,tx,character);
            if(actor is null)return new LocalAllianceResult(LocalAllianceCodes.NoAlliance);
            if(actor.Grade!=LocalAllianceRules.Owner || requested!=0 && requested!=actor.Alliance)return new(LocalAllianceCodes.NoPermission);
            Alliance(db,tx,actor.Alliance,true);
            var member=Member(db,tx,target);
            if(member is null || member.Alliance!=actor.Alliance || target==character)return new(LocalAllianceCodes.MemberNotFound);
            Exec(db,tx,"UPDATE local_alliance_members SET grade=4,title=0 WHERE character_id=$1",character);
            Exec(db,tx,"UPDATE local_alliance_members SET grade=6,title=0 WHERE character_id=$1",target);
            Exec(db,tx,"UPDATE local_alliances SET owner_id=$2 WHERE id=$1",actor.Alliance,target);
            var members=MemberIds(db,tx,actor.Alliance);
            Emit(db,tx,members,"leader",actor.Alliance,target,now,new{from=character,to=target});
            Emit(db,tx,members,"member_update",actor.Alliance,character,now);
            Emit(db,tx,members,"member_update",actor.Alliance,target,now);
            Audit(db,tx,character,"local_alliance_leader",new{allianceId=actor.Alliance,to=target},now);
            return new(LocalAllianceCodes.Ok,actor.Alliance);
        });

    // Settings. Original costs: name/abbr/flag 500 gems (gdconst); the rest is free (own).
    public enum Setting{Name,Abbr,Logo,Lang,Desc,Open,Color,Welcome,PowerLimit}
    public LocalAllianceResult Change(long account,long character,long requested,Setting setting,string? text,long number,int color=0)
        =>Mutate(account,character,(db,tx,now)=>
        {
            var function=setting switch{Setting.Name or Setting.Abbr=>LocalAllianceRules.EditName,Setting.Logo or Setting.Color=>LocalAllianceRules.EditFlag,_=>LocalAllianceRules.ChangeSetting};
            var (actor,code)=Officer(db,tx,character,requested,function);
            if(actor is null)return new LocalAllianceResult(code);
            var gems=0L;string column;object value;
            switch(setting)
            {
                case Setting.Name:
                    if(LocalAllianceRules.NameError(text) is var n && n!=LocalAllianceCodes.Ok)return new(n);
                    if(Scalar(db,tx,"SELECT EXISTS(SELECT 1 FROM local_alliances WHERE disbanded_ms IS NULL AND lower(name)=lower($1) AND id<>$2)",text,actor.Alliance) is true)return new(LocalAllianceCodes.NameExist);
                    column="name";value=text!;gems=Rules.ChangeNameGems;break;
                case Setting.Abbr:
                    if(LocalAllianceRules.AbbrError(text) is var a && a!=LocalAllianceCodes.Ok)return new(a);
                    if(Scalar(db,tx,"SELECT EXISTS(SELECT 1 FROM local_alliances WHERE disbanded_ms IS NULL AND lower(abbr)=lower($1) AND id<>$2)",text,actor.Alliance) is true)return new(LocalAllianceCodes.AbbrExist);
                    column="abbr";value=text!;gems=Rules.ChangeAbbrGems;break;
                case Setting.Logo:
                    if(text is null || text.Length is 0 or >64)return new(LocalAllianceCodes.BadParam);
                    column="logo";value=text;gems=Rules.ChangeFlagGems;break;
                case Setting.Lang:column="lang";value=checked((int)number);break;
                case Setting.Desc:if((text??"").Length>1000)return new(LocalAllianceCodes.BadParam);column="description";value=text??"";break;
                case Setting.Open:column="open";value=number!=0;break;
                case Setting.Color:column="color";value=checked((int)number);break;
                case Setting.Welcome:if((text??"").Length>2000)return new(LocalAllianceCodes.BadParam);column="welcome";value=text??"";break;
                default:if(number<0)return new(LocalAllianceCodes.BadParam);column="power_limit";value=number;break;
            }
            if(!PayGems(db,tx,character,gems))return new(LocalAllianceCodes.GemsLacking);
            Exec(db,tx,$"UPDATE local_alliances SET {column}=$2 WHERE id=$1",actor.Alliance,value);
            if(setting==Setting.Logo)Exec(db,tx,"UPDATE local_alliances SET color=$2 WHERE id=$1",actor.Alliance,color);
            Emit(db,tx,MemberIds(db,tx,actor.Alliance),"profile",actor.Alliance,character,now);
            if(setting is Setting.Name or Setting.Abbr)Emit(db,tx,MemberIds(db,tx,actor.Alliance),"chat_groups",actor.Alliance,character,now);
            if(setting is Setting.Name or Setting.Abbr or Setting.Logo)TouchCastles(db,tx,MemberIds(db,tx,actor.Alliance));
            Audit(db,tx,character,"local_alliance_setting",new{allianceId=actor.Alliance,setting=setting.ToString(),gems},now);
            return new(LocalAllianceCodes.Ok,actor.Alliance,gems>0);
        });
}
