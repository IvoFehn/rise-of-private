using System.Globalization;
using System.Text.Json;
using Npgsql;
using Rok.Persistence;

// Own rules local-kingdom-titles-v1 (docs/local-rules/endgame.md, section "König, Titel, Tempel"): every home kingdom of the
// endgame section has a Lost Temple (stronghold_Stronghold row temple.id of schema temple.schema, MapFortress) in its own
// realm. It is captured like a KvK holy site (rally or single attack through local-kvk-combat-v1); the leader of the
// alliance holding it is the kingdom's king (king election, own simple rule). The king appoints titles (temple_Title,
// buffs to the holder, source temple_title), opens kingdom buffs (temple_TempleBuff for gems, source temple), uses king
// skills (temple_TempleSkill) and hands out gifts (temple_Chest: Num chests per level, reward mails 67-70).
// Section "endgame.titles" of ROK_LOCAL_GAME_RULES; absent or enabled=false: nothing of it exists.
public sealed record LocalKingdomTitleSettings(bool Enabled,string Revision)
{
    public const string Prefix="local-kingdom-titles-";
    public static LocalKingdomTitleSettings? Current {get;}=Load(Environment.GetEnvironmentVariable("ROK_LOCAL_GAME_RULES"));
    public int TempleSchema {get;init;}
    public int TempleId {get;init;}=1;
    public double TempleX {get;init;}=3600;
    public double TempleY {get;init;}=3600;
    // Seconds before the same player's title can be changed again (TempleTitleUseCD); 0 = none.
    public int TitleCooldownSeconds {get;init;}=60;
    public bool KingdomBuffs {get;init;}=true;
    public bool KingSkills {get;init;}=true;
    public bool Gifts {get;init;}=true;
    // Explicit test balance (only scripts/new-endgame-rules.py): temple garrison barbarianId x count instead of the table.
    public (int BarbarianId,int Count)? TestTempleGarrison {get;init;}

    public static LocalKingdomTitleSettings? Load(string? path)
    {
        if(string.IsNullOrWhiteSpace(path) || !File.Exists(path))return null;
        using var doc=JsonDocument.Parse(File.ReadAllBytes(path));
        return Parse(doc.RootElement);
    }
    private static T Get<T>(JsonElement s,string name,T fallback,Func<JsonElement,T> read)=>s.ValueKind==JsonValueKind.Object && s.TryGetProperty(name,out var v)?read(v):fallback;
    public static LocalKingdomTitleSettings? Parse(JsonElement root)
    {
        if(!root.TryGetProperty("endgame",out var e) || !Get(e,"enabled",false,x=>x.GetBoolean()) || !e.TryGetProperty("titles",out var t) || !Get(t,"enabled",false,x=>x.GetBoolean()))return null;
        var revision=Get(t,"revision","",x=>x.GetString()??"");
        if(!revision.StartsWith(Prefix,StringComparison.Ordinal))throw new InvalidDataException("endgame.titles.revision must start with "+Prefix);
        var temple=Get(t,"temple",default(JsonElement),x=>x);
        var r=new LocalKingdomTitleSettings(true,revision)
        {
            TempleSchema=Get(temple,"schema",0,x=>x.GetInt32()),TempleId=Get(temple,"id",1,x=>x.GetInt32()),
            TempleX=Get(temple,"x",3600.0,x=>x.GetDouble()),TempleY=Get(temple,"y",3600.0,x=>x.GetDouble()),
            TitleCooldownSeconds=Get(t,"titleCooldownSeconds",60,x=>x.GetInt32()),KingdomBuffs=Get(t,"kingdomBuffs",true,x=>x.GetBoolean()),
            KingSkills=Get(t,"kingSkills",true,x=>x.GetBoolean()),Gifts=Get(t,"gifts",true,x=>x.GetBoolean()),
            TestTempleGarrison=Get<(int,int)?>(t,"testTempleGarrison",null,x=>(x.GetProperty("barbarianId").GetInt32(),x.GetProperty("count").GetInt32()))
        };
        if(r.TempleId<=0 || r.TempleX is <60 or >7140 || r.TempleY is <60 or >7140 || r.TitleCooldownSeconds is <0 or >604800)
            throw new InvalidDataException("endgame.titles: temple id > 0, position inside the map, titleCooldownSeconds 0..604800");
        return r;
    }
}

public sealed partial class LocalEndgameStore
{
    public const string TitlesRevision="local-kingdom-titles-v1";
    public LocalKingdomTitleSettings? Titles {get;set;}=LocalKingdomTitleSettings.Current;
    // Temples need the stronghold machinery of local-kvk-combat-v1 (fort rows, rallies, captures).
    public bool TitlesOn=>Titles is {Enabled:true} && Settings.Kvk is {Enabled:true,Combat:true};
    // Synthetic stronghold id of the temple slots (stronghold_Stronghold ids of the season schema stay below it).
    public const int TempleStrongholdKey=900_000;
    public const int TempleSlotBase=1000;
    public static bool IsTempleSlot(int slot)=>slot>=TempleSlotBase;
    private Dictionary<string,JsonElement>? _templeRow;
    private Dictionary<string,JsonElement> TempleRow=>_templeRow??=_table("stronghold_Stronghold")
        .FirstOrDefault(r=>r["Schema"].GetInt32()==Titles!.TempleSchema && r["ID"].GetInt32()==Titles.TempleId)
        ??throw new InvalidDataException($"endgame.titles.temple: stronghold_Stronghold has no ID {Titles!.TempleId} in schema {Titles.TempleSchema}");
    // Row of a stronghold slot: the season schema rows, or the temple row for the temple key.
    private Dictionary<string,JsonElement>? StrongholdRow(int strongholdId)=>
        strongholdId==TempleStrongholdKey?(TitlesOn?TempleRow:null):_strongholds.TryGetValue(strongholdId,out var row)?row:null;
    // Home kingdoms with a temple: every configured server except the Lost Kingdom instance.
    public int[] TempleKingdoms=>Settings.Servers.Where(s=>!s.LostKingdom).Select(s=>s.Id).ToArray();

    private void InitializeTitleSchema(NpgsqlConnection db,NpgsqlTransaction tx)
    {
        Exec(db,tx,"""
            CREATE TABLE IF NOT EXISTS local_kingdom_kings(kingdom integer PRIMARY KEY,character_id bigint NOT NULL REFERENCES characters(id),alliance_id bigint NOT NULL,
             since_ms bigint NOT NULL,source text NOT NULL)
            """);
        Exec(db,tx,"""
            CREATE TABLE IF NOT EXISTS local_kingdom_king_history(id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,kingdom integer NOT NULL,character_id bigint NOT NULL,
             alliance_id bigint NOT NULL,since_ms bigint NOT NULL,until_ms bigint,source text NOT NULL)
            """);
        Exec(db,tx,"""
            CREATE TABLE IF NOT EXISTS local_kingdom_titles(kingdom integer NOT NULL,character_id bigint NOT NULL REFERENCES characters(id),title integer NOT NULL CHECK(title>0),
             assigned_by bigint NOT NULL,assigned_ms bigint NOT NULL,PRIMARY KEY(kingdom,character_id))
            """);
        Exec(db,tx,"CREATE UNIQUE INDEX IF NOT EXISTS local_kingdom_titles_one_holder ON local_kingdom_titles(kingdom,title)");
        Exec(db,tx,"""
            CREATE TABLE IF NOT EXISTS local_kingdom_title_log(id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,kingdom integer NOT NULL,character_id bigint NOT NULL,
             title integer NOT NULL,action text NOT NULL,by_character bigint NOT NULL,created_ms bigint NOT NULL)
            """);
        Exec(db,tx,"""
            CREATE TABLE IF NOT EXISTS local_kingdom_buffs(id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,kingdom integer NOT NULL,buff_id integer NOT NULL,
             opened_by bigint NOT NULL,opened_ms bigint NOT NULL,until_ms bigint NOT NULL,gems bigint NOT NULL)
            """);
        Exec(db,tx,"""
            CREATE TABLE IF NOT EXISTS local_kingdom_skills(id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,kingdom integer NOT NULL,skill_id integer NOT NULL,
             used_by bigint NOT NULL,target_character bigint,used_ms bigint NOT NULL,until_ms bigint NOT NULL,gems bigint NOT NULL)
            """);
        Exec(db,tx,"""
            CREATE TABLE IF NOT EXISTS local_kingdom_gifts(kingdom integer NOT NULL,reign_ms bigint NOT NULL,chest_id integer NOT NULL,character_id bigint NOT NULL REFERENCES characters(id),
             given_by bigint NOT NULL,mail_id bigint,created_ms bigint NOT NULL,PRIMARY KEY(kingdom,reign_ms,character_id))
            """);
    }

    // ---- king election (own rule) ----------------------------------------------------------------------------
    public const int TitleKing=1;   // const_pb TempleTitle.King
    public const int TempleNoPermission=4001,TempleGiftNoFound=4002,TemplePlayerAssignedGift=4003,TempleOpenBuffCD=4004,TempleTitleNoFound=4006,
        TempleTitleUseCD=4007,TempleMustKing=4106,ResNotEnough=110;
    public sealed record KingInfo(int Kingdom,long Character,long Alliance,long SinceMs,string Name);
    public KingInfo? King(int kingdom){using var db=_data.OpenConnection();return King(db,null,kingdom);}
    private static KingInfo? King(NpgsqlConnection db,NpgsqlTransaction? tx,int kingdom)
    {
        if(Scalar(db,tx,"SELECT to_regclass('local_kingdom_kings') IS NOT NULL") is not true)return null;
        using var c=WorldObjectRegistry.Cmd(db,tx,"SELECT k.character_id,k.alliance_id,k.since_ms,c.name FROM local_kingdom_kings k JOIN characters c ON c.id=k.character_id WHERE k.kingdom=$1",kingdom);
        using var r=c.ExecuteReader();
        return r.Read()?new(kingdom,r.GetInt64(0),r.GetInt64(1),r.GetInt64(2),r.GetString(3)):null;
    }
    // Temple slot of a kingdom (slot 1000 + position in TempleKingdoms).
    public int? TempleKingdomOfSlot(int slot)=>IsTempleSlot(slot) && slot-TempleSlotBase<TempleKingdoms.Length?TempleKingdoms[slot-TempleSlotBase]:null;
    // Capture of a kingdom's temple: the leader of the capturing alliance becomes king; every title of the kingdom ends.
    private void TempleCaptured(NpgsqlConnection db,NpgsqlTransaction tx,int kingdom,long alliance,long now)
    {
        if(Scalar(db,tx,"SELECT owner_id FROM local_alliances WHERE id=$1",alliance) is not long leader)return;
        var old=King(db,tx,kingdom);
        if(old is not null && old.Character==leader && old.Alliance==alliance)return;
        Exec(db,tx,"UPDATE local_kingdom_king_history SET until_ms=$2 WHERE kingdom=$1 AND until_ms IS NULL",kingdom,now);
        Exec(db,tx,"""
            INSERT INTO local_kingdom_kings(kingdom,character_id,alliance_id,since_ms,source) VALUES($1,$2,$3,$4,'temple')
            ON CONFLICT(kingdom) DO UPDATE SET character_id=EXCLUDED.character_id,alliance_id=EXCLUDED.alliance_id,since_ms=EXCLUDED.since_ms,source=EXCLUDED.source
            """,kingdom,leader,alliance,now);
        Exec(db,tx,"INSERT INTO local_kingdom_king_history(kingdom,character_id,alliance_id,since_ms,source) VALUES($1,$2,$3,$4,'temple')",kingdom,leader,alliance,now);
        var holders=new List<(long Character,int Title)>();
        using(var c=WorldObjectRegistry.Cmd(db,tx,"SELECT character_id,title FROM local_kingdom_titles WHERE kingdom=$1",kingdom))
        using(var r=c.ExecuteReader())while(r.Read())holders.Add((r.GetInt64(0),r.GetInt32(1)));
        Exec(db,tx,"DELETE FROM local_kingdom_titles WHERE kingdom=$1",kingdom);
        foreach(var (c,t) in holders)Exec(db,tx,"INSERT INTO local_kingdom_title_log(kingdom,character_id,title,action,by_character,created_ms) VALUES($1,$2,$3,'reign-end',$4,$5)",kingdom,c,t,leader,now);
        // Pushes: removal of the old king and of every title, the new king; castles of everyone involved are refreshed.
        var touched=holders.Select(h=>h.Character).Append(leader).Concat(old is null?[]:new[]{old.Character}).Distinct().ToArray();
        foreach(var c in touched)TouchCastle(db,tx,c);
        var nodes=holders.Select(h=>(h.Character,0)).Concat(old is null || old.Character==leader?[]:new[]{(old.Character,0)}).Append((leader,TitleKing)).ToArray();
        foreach(var viewer in KingdomCharacters(db,tx,kingdom))foreach(var (c,t) in nodes)Outbox(db,tx,viewer,"title",new{character=c,title=t,kingdom},now);
    }
    private static void TouchCastle(NpgsqlConnection db,NpgsqlTransaction tx,long character)
    {
        if(WorldObjectRegistry.Get(db,tx,WorldCharIds.Castle(character)) is not null)WorldObjectRegistry.Touch(db,tx,WorldCharIds.Castle(character));
    }
    private static long[] KingdomCharacters(NpgsqlConnection db,NpgsqlTransaction? tx,int kingdom)
    {
        var list=new List<long>();
        using var c=WorldObjectRegistry.Cmd(db,tx,$"SELECT c.id FROM characters c LEFT JOIN local_realm_state s ON s.character_id=c.id WHERE {WorldRealms.HomeSql}=$1 ORDER BY c.id",kingdom);
        using var r=c.ExecuteReader();while(r.Read())list.Add(r.GetInt64(0));
        return list.ToArray();
    }

    // ---- titles -------------------------------------------------------------------------------------------------
    public sealed record TitleHolder(long Character,int Title,string Name);
    // Every title of a kingdom, the king first (title 1).
    public IReadOnlyList<TitleHolder> KingdomTitles(int kingdom)
    {
        using var db=_data.OpenConnection();var list=new List<TitleHolder>();
        if(!TitlesOn || Scalar(db,null,"SELECT to_regclass('local_kingdom_titles') IS NOT NULL") is not true)return list;
        if(King(db,null,kingdom) is { } k)list.Add(new(k.Character,TitleKing,k.Name));
        using var c=WorldObjectRegistry.Cmd(db,null,"SELECT t.character_id,t.title,c.name FROM local_kingdom_titles t JOIN characters c ON c.id=t.character_id WHERE t.kingdom=$1 ORDER BY t.title",kingdom);
        using var r=c.ExecuteReader();while(r.Read())list.Add(new(r.GetInt64(0),r.GetInt32(1),r.GetString(2)));
        return list;
    }
    // Title of a character in its home kingdom (1 king, 2..14 temple_Title, 0 none).
    public int TitleOf(long character){using var db=_data.OpenConnection();return TitleOf(db,null,character);}
    private int TitleOf(NpgsqlConnection db,NpgsqlTransaction? tx,long character)
    {
        if(!TitlesOn || Scalar(db,tx,"SELECT to_regclass('local_kingdom_titles') IS NOT NULL") is not true)return 0;
        var home=WorldRealms.Home(db,tx,character);
        if(King(db,tx,home) is { } k && k.Character==character)return TitleKing;
        return Scalar(db,tx,"SELECT title FROM local_kingdom_titles WHERE kingdom=$1 AND character_id=$2",home,character) as int? ?? 0;
    }
    private Dictionary<int,Dictionary<string,JsonElement>>? _titleRows;
    private Dictionary<int,Dictionary<string,JsonElement>> TitleRows=>_titleRows??=_table("temple_Title").ToDictionary(r=>r["ID"].GetInt32());
    // 550: the king (or a holder of a Rank-2 title for lower titles, client UIObjectTempleTitleAppoint) gives `title` to a
    // player of the same home kingdom; one holder per title, one title per player; the same player again only after
    // titleCooldownSeconds (TempleTitleUseCD, Int1 = seconds left).
    public (int Code,long CooldownSeconds) SetTitle(long by,long target,int title,long nowMs=0)
    {
        if(!TitlesOn)return(8,0);
        var now=nowMs>0?nowMs:NowMs;
        if(title<=TitleKing || !TitleRows.TryGetValue(title,out var row))return(TempleTitleNoFound,0);
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();
        Exec(db,tx,"SELECT pg_advisory_xact_lock(726522111)");
        var kingdom=WorldRealms.Home(db,tx,by);
        var mine=TitleOf(db,tx,by);
        var myRank=mine>0 && TitleRows.TryGetValue(mine,out var mr)?mr["Rank"].GetInt32():0;
        if(myRank<=1 || row["Rank"].GetInt32()>=myRank)return(TempleNoPermission,0);
        if(target==by || Scalar(db,tx,"SELECT id FROM characters WHERE id=$1",target) is not long || WorldRealms.Home(db,tx,target)!=kingdom)return(TempleNoPermission,0);
        if(King(db,tx,kingdom)?.Character==target)return(TempleNoPermission,0);
        var cd=CooldownLeft(db,tx,kingdom,target,now);
        if(cd>0)return(TempleTitleUseCD,cd);
        var before=Scalar(db,tx,"SELECT title FROM local_kingdom_titles WHERE kingdom=$1 AND character_id=$2",kingdom,target) as int? ?? 0;
        if(before==title){tx.Rollback();return(1,0);}
        var previous=Scalar(db,tx,"SELECT character_id FROM local_kingdom_titles WHERE kingdom=$1 AND title=$2",kingdom,title) as long?;
        Exec(db,tx,"DELETE FROM local_kingdom_titles WHERE kingdom=$1 AND (title=$2 OR character_id=$3)",kingdom,title,target);
        Exec(db,tx,"INSERT INTO local_kingdom_titles(kingdom,character_id,title,assigned_by,assigned_ms) VALUES($1,$2,$3,$4,$5)",kingdom,target,title,by,now);
        Exec(db,tx,"INSERT INTO local_kingdom_title_log(kingdom,character_id,title,action,by_character,created_ms) VALUES($1,$2,$3,'set',$4,$5)",kingdom,target,title,by,now);
        var nodes=new List<(long,int)>();
        if(previous is long p && p!=target){nodes.Add((p,0));TouchCastle(db,tx,p);}
        nodes.Add((target,title));TouchCastle(db,tx,target);
        foreach(var viewer in KingdomCharacters(db,tx,kingdom))foreach(var (c,t) in nodes)Outbox(db,tx,viewer,"title",new{character=c,title=t,kingdom},now);
        Outbox(db,tx,target,"buffs",new{},now);if(previous is long p2 && p2!=target)Outbox(db,tx,p2,"buffs",new{},now);
        tx.Commit();return(1,0);
    }
    // 551: the king or a superior title removes a title; holders of titles 5..8 may drop their own (client HUD buff page).
    public int CancelTitle(long by,long target,long nowMs=0)
    {
        if(!TitlesOn)return 8;
        var now=nowMs>0?nowMs:NowMs;
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();
        Exec(db,tx,"SELECT pg_advisory_xact_lock(726522111)");
        var kingdom=WorldRealms.Home(db,tx,by);
        if(Scalar(db,tx,"SELECT title FROM local_kingdom_titles WHERE kingdom=$1 AND character_id=$2",kingdom,target) is not int title)return TempleTitleNoFound;
        var mine=TitleOf(db,tx,by);
        var myRank=mine>0 && TitleRows.TryGetValue(mine,out var mr)?mr["Rank"].GetInt32():0;
        var self=by==target && title is >=5 and <=8;
        if(!self && (myRank<=1 || TitleRows[title]["Rank"].GetInt32()>=myRank))return TempleNoPermission;
        Exec(db,tx,"DELETE FROM local_kingdom_titles WHERE kingdom=$1 AND character_id=$2",kingdom,target);
        Exec(db,tx,"INSERT INTO local_kingdom_title_log(kingdom,character_id,title,action,by_character,created_ms) VALUES($1,$2,$3,'cancel',$4,$5)",kingdom,target,title,by,now);
        TouchCastle(db,tx,target);
        foreach(var viewer in KingdomCharacters(db,tx,kingdom))Outbox(db,tx,viewer,"title",new{character=target,title=0,kingdom},now);
        Outbox(db,tx,target,"buffs",new{},now);
        tx.Commit();return 1;
    }
    private long CooldownLeft(NpgsqlConnection db,NpgsqlTransaction tx,int kingdom,long target,long now)
    {
        var cd=(Titles?.TitleCooldownSeconds??0)*1000L;if(cd<=0)return 0;
        var last=Scalar(db,tx,"SELECT max(created_ms) FROM local_kingdom_title_log WHERE kingdom=$1 AND character_id=$2 AND action IN ('set','cancel')",kingdom,target) as long?;
        return last is long l && l+cd>now?(l+cd-now+999)/1000:0;
    }

    // ---- kingdom buff (541), king skills (576), gifts (543/548) --------------------------------------------------
    public sealed record KingdomBuffState(int LastBuff,long OpenedMs,long UntilMs,long NextMs);
    public KingdomBuffState KingdomBuff(int kingdom)
    {
        using var db=_data.OpenConnection();
        if(!TitlesOn || Scalar(db,null,"SELECT to_regclass('local_kingdom_buffs') IS NOT NULL") is not true)return new(0,0,0,0);
        using var c=WorldObjectRegistry.Cmd(db,null,"SELECT buff_id,opened_ms,until_ms FROM local_kingdom_buffs WHERE kingdom=$1 ORDER BY id DESC LIMIT 1",kingdom);
        using var r=c.ExecuteReader();
        if(!r.Read())return new(0,0,0,0);
        var id=r.GetInt32(0);var opened=r.GetInt64(1);
        var cd=_table("temple_TempleBuff").FirstOrDefault(x=>x["ID"].GetInt32()==id)?["CDTime"].GetInt64()??0;
        return new(id,opened,r.GetInt64(2),opened+cd*1000);
    }
    // Gems of the king; the buff applies to every character of the kingdom (LocalBuffs source temple) until LastTime is over.
    public int OpenKingdomBuff(long king,int buffId,long nowMs=0)
    {
        if(!TitlesOn || Titles?.KingdomBuffs!=true)return 8;
        var now=nowMs>0?nowMs:NowMs;
        var row=_table("temple_TempleBuff").FirstOrDefault(x=>x["ID"].GetInt32()==buffId);if(row is null)return 4;
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();
        Exec(db,tx,"SELECT pg_advisory_xact_lock(726522111)");
        var kingdom=WorldRealms.Home(db,tx,king);
        if(King(db,tx,kingdom)?.Character!=king)return TempleMustKing;
        var state=KingdomBuff(kingdom);
        if(state.NextMs>now)return TempleOpenBuffCD;
        var gems=row["CostGem"].GetInt64();
        if(gems>0 && Exec(db,tx,"UPDATE resources SET amount=amount-$2 WHERE character_id=$1 AND kind='gems' AND amount>=$2",king,gems)!=1)return ResNotEnough;
        Exec(db,tx,"INSERT INTO local_kingdom_buffs(kingdom,buff_id,opened_by,opened_ms,until_ms,gems) VALUES($1,$2,$3,$4,$5,$6)",kingdom,buffId,king,now,now+row["LastTime"].GetInt64()*1000,gems);
        foreach(var c in KingdomCharacters(db,tx,kingdom))Outbox(db,tx,c,"buffs",new{},now);
        Outbox(db,tx,king,"resources",new{},now);
        tx.Commit();return 1;
    }
    public sealed record SkillUse(int SkillId,long UsedMs);
    public IReadOnlyList<SkillUse> SkillUses(int kingdom)
    {
        using var db=_data.OpenConnection();var list=new List<SkillUse>();
        if(!TitlesOn || Scalar(db,null,"SELECT to_regclass('local_kingdom_skills') IS NOT NULL") is not true)return list;
        using var c=WorldObjectRegistry.Cmd(db,null,"SELECT skill_id,max(used_ms) FROM local_kingdom_skills WHERE kingdom=$1 GROUP BY skill_id ORDER BY skill_id",kingdom);
        using var r=c.ExecuteReader();while(r.Read())list.Add(new(r.GetInt32(0),r.GetInt64(1)));
        return list;
    }
    // 576: titles 1-4 may use the king skills (client IsCanUseKingSkillTitle); gems CostGem, cooldown CDTime. Own rule for the
    // effect: SkillType 1 (Taxes) = kingdom-wide buffs BuffType1..4 for LastTime; SkillType 2/3 = the buffs on the target
    // player (Cage/Exile/Banish: the target's city; Reign/Charge: the owner of the target object) for LastTime; Banish moves
    // nothing (no forced relocation locally).
    public (int Code,long Target) UseKingSkill(long by,int skillId,long targetId,long nowMs=0)
    {
        if(!TitlesOn || Titles?.KingSkills!=true)return(8,0);
        var now=nowMs>0?nowMs:NowMs;
        var row=_table("temple_TempleSkill").FirstOrDefault(x=>x["ID"].GetInt32()==skillId%100);if(row is null || row["SkillType"].GetInt32()==4)return(4,0);
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();
        Exec(db,tx,"SELECT pg_advisory_xact_lock(726522111)");
        var kingdom=WorldRealms.Home(db,tx,by);
        var title=TitleOf(db,tx,by);
        if(title is <1 or >4)return(TempleMustKing,0);
        var last=Scalar(db,tx,"SELECT max(used_ms) FROM local_kingdom_skills WHERE kingdom=$1 AND skill_id=$2",kingdom,skillId%100) as long?;
        if(last is long l && l+row["CDTime"].GetInt64()*1000>now)return(TempleOpenBuffCD,0);
        long target=0;
        if(row["SkillType"].GetInt32()!=1)
        {
            target=targetId>1_000_000 && WorldCharIds.KindOf(targetId)==WorldObjectKind.Castle?WorldCharIds.CharacterOfCastle(targetId)
                :targetId>1_000_000 && WorldObjectRegistry.Get(db,tx,targetId)?.OwnerCharacterId is long owner?owner:targetId;
            if(Scalar(db,tx,"SELECT id FROM characters WHERE id=$1",target) is not long)return(4,0);
        }
        var gems=row["CostGem"].GetInt64();
        if(gems>0 && Exec(db,tx,"UPDATE resources SET amount=amount-$2 WHERE character_id=$1 AND kind='gems' AND amount>=$2",by,gems)!=1)return(ResNotEnough,0);
        Exec(db,tx,"INSERT INTO local_kingdom_skills(kingdom,skill_id,used_by,target_character,used_ms,until_ms,gems) VALUES($1,$2,$3,$4,$5,$6,$7)",
            kingdom,skillId%100,by,target>0?target:DBNull.Value,now,now+row["LastTime"].GetInt64()*1000,gems);
        var affected=target>0?new[]{target}:KingdomCharacters(db,tx,kingdom);
        foreach(var c in affected)Outbox(db,tx,c,"buffs",new{},now);
        foreach(var c in KingdomCharacters(db,tx,kingdom))Outbox(db,tx,c,"skills",new{},now);
        if(target>0)Outbox(db,tx,target,"skill-target",new{skill=skillId%100,by},now);
        Outbox(db,tx,by,"resources",new{},now);
        tx.Commit();return(1,target);
    }
    public sealed record GiftGiven(long Character,string Name,int GiftId);
    public IReadOnlyList<GiftGiven> Gifts(int kingdom)
    {
        using var db=_data.OpenConnection();var list=new List<GiftGiven>();
        if(!TitlesOn || King(db,null,kingdom) is not { } k)return list;
        using var c=WorldObjectRegistry.Cmd(db,null,"SELECT g.character_id,c.name,g.chest_id FROM local_kingdom_gifts g JOIN characters c ON c.id=g.character_id WHERE g.kingdom=$1 AND g.reign_ms=$2 ORDER BY g.created_ms",kingdom,k.SinceMs);
        using var r=c.ExecuteReader();while(r.Read())list.Add(new(r.GetInt64(0),r.GetString(1),r.GetInt32(2)));
        return list;
    }
    public IReadOnlyList<(int Id,int Count)> GiftCounts()=>_table("temple_Chest").OrderBy(r=>r["ID"].GetInt32()).Select(r=>(r["ID"].GetInt32(),r["Num"].GetInt32())).ToArray();
    // 543: the king hands chest `giftId` (temple_Chest, Num per reign) to a player of the kingdom, once per player and reign;
    // the player receives the original king's gift mail (systemmail 66+giftId: LC_MAIL_KINGSGIFT, Reward 9231..9234).
    public int AssignGift(long king,long target,int giftId,long nowMs=0)
    {
        if(!TitlesOn || Titles?.Gifts!=true)return 8;
        var now=nowMs>0?nowMs:NowMs;
        var counts=GiftCounts().ToDictionary(x=>x.Id,x=>x.Count);
        if(!counts.TryGetValue(giftId,out var max))return TempleGiftNoFound;
        long reign;
        using(var db=_data.OpenConnection())
        using(var tx=db.BeginTransaction())
        {
            Exec(db,tx,"SELECT pg_advisory_xact_lock(726522111)");
            var kingdom=WorldRealms.Home(db,tx,king);
            if(King(db,tx,kingdom) is not { } k || k.Character!=king)return TempleMustKing;
            if(Scalar(db,tx,"SELECT id FROM characters WHERE id=$1",target) is not long || WorldRealms.Home(db,tx,target)!=kingdom)return TempleNoPermission;
            reign=k.SinceMs;
            if(Scalar(db,tx,"SELECT EXISTS(SELECT 1 FROM local_kingdom_gifts WHERE kingdom=$1 AND reign_ms=$2 AND character_id=$3)",kingdom,reign,target) is true)return TemplePlayerAssignedGift;
            if((long)Scalar(db,tx,"SELECT count(*) FROM local_kingdom_gifts WHERE kingdom=$1 AND reign_ms=$2 AND chest_id=$3",kingdom,reign,giftId)!>=max)return TempleGiftNoFound;
            Exec(db,tx,"INSERT INTO local_kingdom_gifts(kingdom,reign_ms,chest_id,character_id,given_by,created_ms) VALUES($1,$2,$3,$4,$5,$6)",kingdom,reign,giftId,target,king,now);
            tx.Commit();
        }
        if(Mail is { } mail)
            try
            {
                var id=mail.SendSystemMail(target,66+giftId,dedupeKey:$"kingdom-gift:{reign}:{target}");
                using var db=_data.OpenConnection();
                Exec(db,null,"UPDATE local_kingdom_gifts SET mail_id=$3 WHERE reign_ms=$1 AND character_id=$2",reign,target,id);
            }
            catch(Exception e) when(e is InvalidDataException or KeyNotFoundException or NpgsqlException or ArgumentException){}
        return 1;
    }
    public sealed record KingHistory(int Id,long Character,string Name,long Alliance,long SinceMs);
    public IReadOnlyList<KingHistory> KingHistories(int kingdom)
    {
        using var db=_data.OpenConnection();var list=new List<KingHistory>();
        if(!TitlesOn || Scalar(db,null,"SELECT to_regclass('local_kingdom_king_history') IS NOT NULL") is not true)return list;
        using var c=WorldObjectRegistry.Cmd(db,null,"SELECT h.id,h.character_id,c.name,h.alliance_id,h.since_ms FROM local_kingdom_king_history h JOIN characters c ON c.id=h.character_id WHERE h.kingdom=$1 ORDER BY h.id",kingdom);
        using var r=c.ExecuteReader();var n=0;while(r.Read())list.Add(new(++n,r.GetInt64(1),r.GetString(2),r.GetInt64(3),r.GetInt64(4)));
        return list;
    }

    // ---- buffs (LocalBuffs sources temple_title, temple, temple_skill) ----------------------------------------
    private Dictionary<int,int>? _ops;
    private Dictionary<int,int> BuffOps=>_ops??=_table("buffcount_BuffCount").Where(r=>r["BuffId"].GetInt32()>0).GroupBy(r=>r["BuffId"].GetInt32()).ToDictionary(g=>g.Key,g=>g.First()["Op"].GetInt32());
    public int BuffOp(int type)=>BuffOps.TryGetValue(type,out var op)?op:0;
    public sealed record TimedBuff(LocalBuffEntry Entry,long ExpireMs);
    public IReadOnlyList<TimedBuff> TitleBuffs(NpgsqlConnection db,NpgsqlTransaction? tx,long character,long now)
    {
        var list=new List<TimedBuff>();
        if(!TitlesOn || Scalar(db,tx,"SELECT to_regclass('local_kingdom_titles') IS NOT NULL") is not true)return list;
        var title=TitleOf(db,tx,character);
        if(title>0 && TitleRows.TryGetValue(title,out var row))
            for(var i=1;i<=3;i++)
                if(row[$"BuffType{i}"].GetInt32() is var t and >0 && row[$"BuffEffect{i}"].GetDouble() is var v && v!=0 && BuffOps.ContainsKey(t))
                    list.Add(new(new LocalBuffEntry(t,v,BuffOp(t),0,0,title){Source="temple_title"},0));
        var kingdom=WorldRealms.Home(db,tx,character);
        using(var c=WorldObjectRegistry.Cmd(db,tx,"SELECT buff_id,until_ms FROM local_kingdom_buffs WHERE kingdom=$1 AND until_ms>$2",kingdom,now))
        using(var r=c.ExecuteReader())
            while(r.Read())
                if(_table("temple_TempleBuff").FirstOrDefault(x=>x["ID"].GetInt32()==r.GetInt32(0)) is { } b && b["BuffType"].GetInt32() is var bt and >0 && BuffOps.ContainsKey(bt))
                    list.Add(new(new LocalBuffEntry(bt,b["BuffValue"].GetDouble(),BuffOp(bt),0,0,r.GetInt32(0)){Source="temple"},r.GetInt64(1)));
        using(var c=WorldObjectRegistry.Cmd(db,tx,"SELECT skill_id,until_ms FROM local_kingdom_skills WHERE kingdom=$1 AND until_ms>$2 AND (target_character IS NULL OR target_character=$3)",kingdom,now,character))
        using(var r=c.ExecuteReader())
        {
            var rows=new List<(int,long)>();while(r.Read())rows.Add((r.GetInt32(0),r.GetInt64(1)));
            r.Close();
            foreach(var (id,until) in rows)
                if(_table("temple_TempleSkill").FirstOrDefault(x=>x["ID"].GetInt32()==id) is { } s)
                    for(var i=1;i<=4;i++)
                        if(s[$"BuffType{i}"].GetInt32() is var st and >0 && s[$"BuffValue{i}"].GetDouble() is var sv && sv!=0 && BuffOps.ContainsKey(st))
                            list.Add(new(new LocalBuffEntry(st,sv,BuffOp(st),0,0,id){Source="temple_skill"},until));
        }
        return list;
    }

    // MapCastle.Titles: [title] for a title holder, absent otherwise (a 0 entry would index temple_Title[0] in the client).
    public Dictionary<string,object?> DecorateCastleTitle(long character,Dictionary<string,object?> castle)
    {
        // Read on every castle frame (no cache: a title change touches the castle and the next frame must see it).
        try{var title=TitleOf(character);if(title>0)castle["Titles"]=new[]{title};else castle.Remove("Titles");}
        catch(NpgsqlException){}
        return castle;
    }

    // ---- player briefs for the temple pages -------------------------------------------------------------------
    public sealed record PlayerBrief(long Character,string Name,string Avatar,int Hall,long Power,int Civilization,int Home,string Abbr,long Alliance);
    public PlayerBrief Brief(long character){using var db=_data.OpenConnection();return Brief(db,null,character);}
    public static PlayerBrief Brief(NpgsqlConnection db,NpgsqlTransaction? tx,long character)
    {
        var name=Scalar(db,tx,"SELECT name FROM characters WHERE id=$1",character) as string ?? "";
        var civ=Scalar(db,tx,"SELECT civilization FROM characters WHERE id=$1",character) is int cv?cv:1;
        var power=Scalar(db,tx,"SELECT to_regclass('native_power_v105_state') IS NOT NULL") is true
            ?Scalar(db,tx,"SELECT peak FROM native_power_v105_state WHERE character_id=$1",character) as long? ?? 0:0;
        long alliance=0;var abbr="";
        if(Scalar(db,tx,"SELECT to_regclass('local_alliance_members') IS NOT NULL") is true &&
           Scalar(db,tx,"SELECT alliance_id FROM local_alliance_members WHERE character_id=$1",character) is long a)
        {alliance=a;abbr=Scalar(db,tx,"SELECT abbr FROM local_alliances WHERE id=$1",a) as string ?? "";}
        return new(character,name,LocalAvatar.Of(character,LocalAvatar.ForCivilization(civ)),Hall(db,tx,character),power,civ,WorldRealms.Home(db,tx,character),abbr,alliance);
    }
    public sealed record AllianceRow(long Id,string Name,string Abbr,string Logo,int Lang,long Owner,string OwnerName);
    public AllianceRow? AllianceInfo(long alliance)
    {
        using var db=_data.OpenConnection();
        if(alliance<=0 || Scalar(db,null,"SELECT to_regclass('local_alliances') IS NOT NULL") is not true)return null;
        using var c=WorldObjectRegistry.Cmd(db,null,"SELECT a.name,a.abbr,a.logo,a.lang,a.owner_id,c.name FROM local_alliances a JOIN characters c ON c.id=a.owner_id WHERE a.id=$1",alliance);
        using var r=c.ExecuteReader();
        return r.Read()?new(alliance,r.GetString(0),r.GetString(1),r.IsDBNull(2)?"":r.GetString(2),r.GetInt32(3),r.GetInt64(4),r.GetString(5)):null;
    }
}

// local-kingdom-titles-v1 wire (TempleHandler, TitleAppointHandler, KingSkillHandler, UIObjectLostTempleLootControl1/2).
public sealed partial class LocalEndgameWire
{
    private static readonly string[] TitleApis=["ApiTempleTitleReq","ApiLineTempleTitleReq","ApiTempleDetailInfoReq","ApiTempleOpenBuffReq","ApiTempleSetTitleReq",
        "ApiTempleCancelTitleReq","ApiTempleHistoryReq","ApiTempleHistoryMergeReq","ApiTempleGetGiftReq","ApiTempleAssignGiftReq","ApiTempleUseSkillReq",
        "ApiLostLandGroupTempleInfoReq","ApiKingdomTitleAppointmentInfoReq","ApiKingdomTitleAppointmentTodoReq","ApiKingdomTitleAppointmentSetReq",
        "ApiKingdomTitleAppointmentApplyReq","ApiKingdomTitleAppointmentManageReq","ApiTempleSimpleInfoReq"];
    private HashSet<int>? _titleIds;
    private bool HandlesTitles(int api)
    {
        if(!store.TitlesOn)return false;
        _titleIds??=TitleApis.Select(n=>{try{return protocol.ApiId(n);}catch(Exception e) when(e is KeyNotFoundException or InvalidDataException or ArgumentException){return -1;}}).Where(i=>i>0).ToHashSet();
        return _titleIds.Contains(api);
    }
    private static long Pid(long character)=>1_000_000+character;
    private static long CharacterOf(long playerId)=>playerId>1_000_000?playerId-1_000_000:playerId;
    // PlayerBasic (AllianceHandler._BuildPlayer: PlayerId, Name, Avatar, ServerId, Power, Kill, TownCenterLevel, Civilization ...).
    private Dictionary<string,object?> PlayerBasic(LocalEndgameStore.PlayerBrief p)=>new()
    {
        ["PlayerId"]=Pid(p.Character),["Name"]=p.Name,["Avatar"]=p.Avatar,["ServerId"]=p.Home,["Power"]=p.Power,["Kill"]=0L,["TownCenterLevel"]=p.Hall,
        ["Civilization"]=p.Civilization,["VipLevel"]=0,["OriServerId"]=p.Home,["KillScore"]=0L,["AllianceName"]="",["AllianceAbbr"]=p.Abbr
    };
    private Dictionary<string,object?> TitleNode(long character,int title)
    {
        var p=store.Brief(character);
        return new(){["Player"]=PlayerBasic(p),["Abbr"]=p.Abbr,["Title"]=title};
    }
    private Dictionary<string,object?>? AllianceBasic(long alliance)=>store.AllianceInfo(alliance) is { } a
        ?new(){["Id"]=a.Id,["Name"]=a.Name,["Abbr"]=a.Abbr,["Logo"]=a.Logo,["Lang"]=a.Lang,["Owner"]=a.Owner,["OwnerName"]=a.OwnerName}:null;
    private int KingdomOf(long character)=>store.RealmOf(character).Home;

    public byte[] TitleList(long character)=>protocol.Frame("ApiTempleTitleAck",new Dictionary<string,object?>
        {["Titles"]=store.KingdomTitles(KingdomOf(character)).Select(t=>(object)TitleNode(t.Character,t.Title)).ToArray()});
    // TempleDetailInfoAck: times in ms (TempleHandler proto 2/0 divides by 1000), SkillInfo LastOpenTime in seconds.
    public byte[] TempleDetail(long character)
    {
        var kingdom=KingdomOf(character);var king=store.King(kingdom);var buff=store.KingdomBuff(kingdom);
        var fields=new Dictionary<string,object?>
        {
            ["Notice"]="",["NextMailAllTime"]=0L,["NextOpenBuffTime"]=buff.NextMs,["LastOpenBuff"]=buff.LastBuff,["LastBuffOpenTime"]=buff.OpenedMs,
            ["SkillInfo"]=SkillNodes(kingdom),["ImmiSubscribeList"]=Array.Empty<object>()
        };
        if(king is not null && AllianceBasic(king.Alliance) is { } a)fields["Alliance"]=a;
        return protocol.Frame("ApiTempleDetailInfoAck",fields);
    }
    private object[] SkillNodes(int kingdom)=>store.SkillUses(kingdom).Select(s=>(object)new Dictionary<string,object?>{["Id"]=(long)s.SkillId,["LastOpenTime"]=s.UsedMs/1000}).ToArray();
    // Buff groups temple_title, temple, temple_skill (buffcount_BuffSource 12/11/24): BuffHandler replaces each group as a whole.
    public byte[] TitleBuffFrames(long character)
    {
        if(!store.TitlesOn)return [];
        using var db=store.Open();var now=store.NowMs;
        var buffs=store.TitleBuffs(db,null,character,now);
        var output=new MemoryStream();
        foreach(var key in new[]{"temple_title","temple","temple_skill"})
        {
            var nodes=buffs.Where(b=>b.Entry.Source==key).Select(b=>(object)new Dictionary<string,object?>
            {
                ["Key"]=key+"."+b.Entry.SourceRowId.ToString(System.Globalization.CultureInfo.InvariantCulture)+"."+b.Entry.BuffType.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["Op"]=b.Entry.Op,["Type"]=b.Entry.BuffType,["Vf"]=b.Entry.Value,["Expire"]=b.ExpireMs>0?(b.ExpireMs+999)/1000:0L
            }).ToArray();
            output.Write(protocol.Frame("ApiBuffNtf",new Dictionary<string,object?>{["Key"]=key,["Buff"]=new Dictionary<string,object?>{["Nodes"]=nodes}}));
        }
        return output.ToArray();
    }
    private Reply HandleTitles(VersionedProtocolAdapter.GatewayFrame frame,long account,long character)
    {
        var f=frame.Fields;var kingdom=KingdomOf(character);
        switch(frame.ApiName)
        {
            case "ApiTempleTitleReq":return new(TitleList(character));
            case "ApiLineTempleTitleReq":return new(protocol.Frame("ApiLineTempleTitleAck",new Dictionary<string,object?>
                {["Titles"]=store.KingdomTitles(kingdom).Select(t=>(object)TitleNode(t.Character,t.Title)).ToArray(),["LineId"]=(int)L(f,"LineId")}));
            case "ApiTempleDetailInfoReq":return new(TempleDetail(character));
            case "ApiTempleSetTitleReq":
            {
                var (code,cd)=store.SetTitle(character,CharacterOf(L(f,"PlayerId")),(int)L(f,"Title"));
                return new(code==LocalEndgameStore.TempleTitleUseCD
                    ?protocol.Frame("ApiCommAck",new Dictionary<string,object?>{["Api"]=frame.ApiId,["Code"]=code,["Int1"]=cd}):Ack(frame.ApiId,code));
            }
            case "ApiTempleCancelTitleReq":return new(Ack(frame.ApiId,store.CancelTitle(character,CharacterOf(L(f,"PlayerId")))));
            case "ApiTempleOpenBuffReq":
            {
                var code=store.OpenKingdomBuff(character,(int)L(f,"Id"));
                return new((code==1?Resources(character).Concat(TitleBuffFrames(character)):[]).Concat(Ack(frame.ApiId,code)).ToArray(),code==1);
            }
            case "ApiTempleUseSkillReq":
            {
                var (code,_)=store.UseKingSkill(character,(int)L(f,"Id"),L(f,"TargetId"));
                var tail=code==1?Resources(character).Concat(protocol.Frame("ApiTempleSkillInfoNtf",new Dictionary<string,object?>{["SkillInfo"]=SkillNodes(kingdom)})):[];
                return new(tail.Concat(Ack(frame.ApiId,code)).ToArray(),code==1);
            }
            case "ApiTempleHistoryReq":
            case "ApiTempleHistoryMergeReq":
            {
                var list=store.KingHistories(kingdom).Select(h=>
                {
                    var p=store.Brief(h.Character);
                    return (object)new Dictionary<string,object?>{["Id"]=h.Id,["King"]=Pid(h.Character),["Name"]=h.Name,["Avatar"]=p.Avatar,["ServerId"]=kingdom,
                        ["AllianceAbbr"]=store.AllianceInfo(h.Alliance)?.Abbr??"",["UpdateTime"]=h.SinceMs};
                }).ToArray();
                return new(protocol.Frame(frame.ApiName=="ApiTempleHistoryReq"?"ApiTempleHistoryAck":"ApiTempleHistoryMergeAck",
                    new Dictionary<string,object?>{["List"]=list,["LostLandList"]=Array.Empty<object>()}));
            }
            case "ApiTempleGetGiftReq":
            {
                // UIObjectLostTempleLootControl1/2: Gifts 1..4 always present (Count[i] - #Historys[i]).
                var given=store.Gifts(kingdom);
                return new(protocol.Frame("ApiTempleGetGiftAck",new Dictionary<string,object?>
                {
                    ["Gifts"]=store.GiftCounts().Select(g=>(object)new Dictionary<string,object?>{["GiftId"]=g.Id,["Count"]=g.Count}).ToArray(),
                    ["Historys"]=given.Select(g=>{var p=store.Brief(g.Character);return (object)new Dictionary<string,object?>{["Player"]=PlayerBasic(p),["Abbr"]=p.Abbr,["GiftId"]=g.GiftId};}).ToArray()
                }));
            }
            case "ApiTempleAssignGiftReq":return new(Ack(frame.ApiId,store.AssignGift(character,CharacterOf(L(f,"PlayerId")),(int)L(f,"GiftId"))));
            case "ApiLostLandGroupTempleInfoReq":
            {
                // EventHandler proto 299 (CountryAward): every local kingdom with its king (all fields nil-defaulted by the client).
                var infos=store.TempleKingdoms.Select(k=>
                {
                    var king=store.King(k);
                    var info=new Dictionary<string,object?>{["ServerId"]=k,["PlayerName"]=king?.Name??"",["King"]=king is null?0L:Pid(king.Character),["Occupied"]=king is not null,["Province"]=0};
                    if(king is not null && AllianceBasic(king.Alliance) is { } a)info["Alliance"]=a;
                    return (object)info;
                }).ToArray();
                return new(protocol.Frame("ApiLostLandGroupTempleInfoNtf",new Dictionary<string,object?>{["Infos"]=infos,["Reward"]=false,["SameDistrictCountry"]=Array.Empty<object>()})
                    .Concat(Ack(frame.ApiId,1)).ToArray());
            }
            // Appointment calendar (TitleAppointHandler): not offered locally — empty pushes, settings echoed, applications refused.
            case "ApiKingdomTitleAppointmentInfoReq":
                return new(protocol.Frame("ApiKingdomTitleAppointmentInfoNtf",new Dictionary<string,object?>{["Infos"]=Array.Empty<object>(),
                    ["Settings"]=new Dictionary<string,object?>{["Settings"]=Array.Empty<object>()},["Blocklist"]=Array.Empty<object>(),["PlayerIds"]=Array.Empty<long>()}).Concat(Ack(frame.ApiId,1)).ToArray());
            case "ApiKingdomTitleAppointmentTodoReq":
                return new(protocol.Frame("ApiKingdomTitleAppointmentTodoNtf",new Dictionary<string,object?>{["LatestRequests"]=Array.Empty<object>()}).Concat(Ack(frame.ApiId,1)).ToArray());
            case "ApiKingdomTitleAppointmentSetReq":
                return new(protocol.Frame("ApiKingdomTitleAppointmentSetAck",new Dictionary<string,object?>{["Settings"]=f?.GetValueOrDefault("Settings") is System.Collections.IEnumerable s?s.Cast<object?>().ToArray():Array.Empty<object>()}));
            case "ApiTempleSimpleInfoReq":
            {
                // AccountServerRoleHandler 16/0: the king of the asked kingdom (Alliance.Lang must be a language key).
                var server=(int)L(f,"ServerId");var king=store.King(server==0?kingdom:server);
                var fields=new Dictionary<string,object?>{["PlayerName"]=king?.Name??"",["LostLandOpen"]=false,["IsKVKMatching"]=false,["NewBieRelocateLeft"]=0,
                    ["ServerOpenTime"]=store.RoleServer.OpenTime,["KvkStatus"]=0,["KVKSpeedUpImmiOpen"]=false,["FirstEnterConquer"]=false};
                if(king is not null && AllianceBasic(king.Alliance) is { } a)fields["Alliance"]=a;
                return new(protocol.Frame("ApiTempleSimpleInfoAck",fields));
            }
        }
        return new(Ack(frame.ApiId,8));
    }
}