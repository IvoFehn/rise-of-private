using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Npgsql;

// Persistence and game logic of local-arena-v1 (docs/local-rules/sunset-canyon.md). Own tables (additive, no
// schema_revisions row): local_arena_v1_players (score, saved defence, daily attempts, last challenge list),
// local_arena_v1_fights (fight records for history/result and the optional replay), local_arena_v1_settlements (daily and
// season rank snapshots = rank history), local_arena_v1_meta (last settled day/season). Every fight is ONE
// LocalRewardGranter booking (ledger source arena-fight): attempt costs (Challenge Ticket item / gems), fight rewards and
// all arena row changes commit together. Daily and season rewards are settled lazily (first arena access after the reset,
// before any further score change) and paid by mail (ArenaRankRewardReport) or, without local-mail-v1, booked directly.
public sealed record LocalArenaBrief(long Character,long PlayerId,string Name,string Avatar,long AllianceId,string AllianceName,string AllianceAbbr,long Power);
public sealed record LocalArenaTroopResult(int PosIdx,int HeroId,int Hero2,long Total,long Lost,long Healed,long Kill,long SkillKill);
public sealed record LocalArenaFightRecord(string Key,long TimeMs,LocalArenaBrief Attacker,LocalArenaBrief Defender,bool Bot,bool AttackerWins,
    int AtkRank,int DefRank,int AtkRankDelta,int DefRankDelta,int AtkScore,int DefScore,int AtkScoreDelta,int DefScoreDelta,
    LocalArenaTroop[] AtkTroops,LocalArenaTroop[] DefTroops,LocalArenaTroopResult[] AtkResults,LocalArenaTroopResult[] DefResults,
    long AtkPower,long DefPower,LocalLoot[] Loots,int Ticks);
public sealed record LocalArenaEntry(LocalArenaBrief Brief,int Score,int Rank,long Power,LocalArenaTroop[] Troops,bool Bot);
public sealed record LocalArenaTickets(int DailyFree,int DailyMax,int Tickets,int TicketItems,int GemAttempts,long NextGemPrice,long SeasonEndMs,long NextDailyMs);
public sealed record LocalArenaSelf(LocalArenaEntry Entry,LocalArenaTickets Tickets);
public sealed record LocalArenaFightOutcome(int Code,string Reason,LocalArenaFightRecord? Record=null,LocalArenaBattle? Battle=null,LocalRewardResult? Reward=null);
public sealed record LocalArenaRankSnapshot(string Kind,long Period,long EndMs,LocalArenaEntry[] Top,Dictionary<long,(int Rank,int Score)> Selves);

public sealed class LocalArenaStore : IDisposable
{
    public const string FightSource="arena-fight",DailySource="arena-daily",SeasonSource="arena-season";
    // Original ErrorCode values (message_pb_const): OK 1, BadParam 4, ApiForbid 8, ArenaTargetErr 5040, ArenaTroopErr 5042,
    // ArenaPosIdxErr 5043, ArenaTicketErr 5044, ArenaNotFound 5056, ArenaLocked 5061, ArenaTroopNumErr 5069, ArenaTroopUnitErr 5070.
    public const int Ok=1,BadParam=4,Forbidden=8,TargetErr=5040,TroopErr=5042,PosIdxErr=5043,TicketErr=5044,NotFound=5056,Locked=5061,TroopNumErr=5069,TroopUnitErr=5070;
    public const long BotPlayerBase=900_000_000_000L;
    public static LocalArenaStore? Current {get;private set;}
    public LocalArenaRules Rules {get;}
    public LocalArenaSettings Settings=>Rules.Settings;
    public LocalRewardGranter Rewards {get;}
    public LocalMailStore? Mail {get;set;}
    public Func<long,long,long>? PowerOf {get;set;}
    public LocalAllianceStore? Alliances {get;set;}
    public static readonly LocalResetClock Clock=LocalResetClock.Utc;
    private readonly NpgsqlDataSource _data;
    public long NowMs=>Rewards.NowMs;

    public LocalArenaStore(string connection,LocalArenaRules rules,LocalRewardGranter rewards)
    {
        Rules=rules;Rewards=rewards;
        _data=NpgsqlDataSource.Create(connection);
        Initialize();
    }
    public static void Install(LocalArenaStore? store)=>Current=store;
    public void Dispose()=>_data.Dispose();

    private void Initialize()
    {
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();
        Exec(db,tx,"SELECT pg_advisory_xact_lock(726519300)");
        Exec(db,tx,"""
            CREATE TABLE IF NOT EXISTS local_arena_v1_players(
              character_id bigint PRIMARY KEY REFERENCES characters(id),account_id bigint NOT NULL,
              score integer NOT NULL CHECK(score>=0),score_ms bigint NOT NULL,
              defense jsonb,defense_power bigint NOT NULL DEFAULT 0,defense_ms bigint NOT NULL DEFAULT 0,
              wins integer NOT NULL DEFAULT 0,losses integer NOT NULL DEFAULT 0,defense_wins integer NOT NULL DEFAULT 0,defense_losses integer NOT NULL DEFAULT 0,
              attacked_ms bigint NOT NULL DEFAULT 0,lost_defense_ms bigint NOT NULL DEFAULT 0,
              day bigint NOT NULL DEFAULT 0,used integer NOT NULL DEFAULT 0,gem_buys integer NOT NULL DEFAULT 0,
              season bigint NOT NULL DEFAULT 0,challenge jsonb,challenge_gen bigint NOT NULL DEFAULT 0,
              created_ms bigint NOT NULL,updated_ms bigint NOT NULL);
            CREATE TABLE IF NOT EXISTS local_arena_v1_fights(
              id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,fight_key text NOT NULL UNIQUE,
              attacker bigint NOT NULL,defender bigint NOT NULL,atk_win boolean NOT NULL,record jsonb NOT NULL,
              replay bytea,replay_crc bigint NOT NULL DEFAULT 0,created_ms bigint NOT NULL);
            CREATE INDEX IF NOT EXISTS local_arena_v1_fights_attacker ON local_arena_v1_fights(attacker,id);
            CREATE INDEX IF NOT EXISTS local_arena_v1_fights_defender ON local_arena_v1_fights(defender,id);
            CREATE TABLE IF NOT EXISTS local_arena_v1_settlements(
              kind text NOT NULL,period bigint NOT NULL,end_ms bigint NOT NULL,data jsonb NOT NULL,created_ms bigint NOT NULL,PRIMARY KEY(kind,period));
            CREATE TABLE IF NOT EXISTS local_arena_v1_meta(key text PRIMARY KEY,value bigint NOT NULL);
            """);
        var now=NowMs;
        // The first start counts the previous day/season as settled: no rewards for the time before the arena existed.
        Exec(db,tx,"INSERT INTO local_arena_v1_meta VALUES('daily',$1) ON CONFLICT DO NOTHING",Clock.DayIndex(now)-1);
        Exec(db,tx,"INSERT INTO local_arena_v1_meta VALUES('season',$1) ON CONFLICT DO NOTHING",Season(now)-1);
        tx.Commit();
    }

    // ---------------------------------------------------------------- calendar (own rule)
    // Seasons of arena.seasonDays days, anchored at Monday 1970-01-05 00:00 UTC (day index 4); a day starts at 00:00 UTC.
    private const long AnchorDay=4;
    public long Season(long ms)=>FloorDiv(Clock.DayIndex(ms)-AnchorDay,Settings.SeasonDays);
    public long SeasonEndMs(long season)=>Clock.DayStartMs(AnchorDay+(season+1)*Settings.SeasonDays);
    private static long FloorDiv(long a,long b)=>a>=0?a/b:-((-a+b-1)/b);

    // ---------------------------------------------------------------- characters
    public int HallLevel(NpgsqlConnection db,NpgsqlTransaction? tx,long character)=>
        Scalar(db,tx,"SELECT max(level) FROM buildings WHERE character_id=$1 AND kind='city_hall'",character) is int l?l:0;
    public LocalArenaBrief Brief(NpgsqlConnection db,NpgsqlTransaction? tx,long character)
    {
        string name="";int civilization=1;long account=0;
        using(var c=Cmd(db,tx,"SELECT name,civilization,account_id FROM characters WHERE id=$1",character))
        using(var r=c.ExecuteReader())
            if(r.Read()){name=r.IsDBNull(0)?"":r.GetString(0);civilization=r.IsDBNull(1)?1:Convert.ToInt32(r.GetValue(1),CultureInfo.InvariantCulture);account=r.GetInt64(2);}
        long allianceId=0;string allianceName="",abbr="";
        try{if(Alliances?.Player(character) is { } p){allianceId=p.Alliance;allianceName=p.AllianceName;abbr=p.AllianceAbbr;}}
        catch(Exception error) when(error is NpgsqlException or InvalidDataException){}
        long power=0;
        try{power=PowerOf?.Invoke(account,character)??0;}catch(Exception error) when(error is NpgsqlException or InvalidDataException or InvalidOperationException){}
        return new(character,LocalMailStore.PlayerId(character),name,LocalAvatar.Of(character,LocalAvatar.ForCivilization(Math.Max(1,civilization))),
            allianceId,allianceName,abbr,power);
    }
    // Commander documents of a character: overlay (local_commander_heroes) before the retained native_hero_state row.
    public static Dictionary<int,JsonObject> OwnedHeroes(NpgsqlConnection db,NpgsqlTransaction? tx,long character)
    {
        var heroes=new Dictionary<int,JsonObject>();
        foreach(var table in new[]{"native_hero_state","local_commander_heroes"})
        {
            if(Scalar(db,tx,"SELECT to_regclass($1) IS NOT NULL",table) is not true)continue;
            using var c=Cmd(db,tx,$"SELECT hero_id,message::text FROM {table} WHERE character_id=$1",character);
            using var r=c.ExecuteReader();
            while(r.Read())heroes[r.GetInt32(0)]=JsonNode.Parse(r.GetString(1))!.AsObject();
        }
        return heroes;
    }
    private static int I(JsonObject doc,string key,int fallback)=>doc[key] is JsonValue v && v.TryGetValue<int>(out var i)?i:doc[key] is JsonValue l && l.TryGetValue<long>(out var x)?(int)x:fallback;
    private static bool B(JsonObject doc,string key)=>doc[key] is JsonValue v && v.TryGetValue<bool>(out var b) && b;

    // ---------------------------------------------------------------- lineups
    public sealed record TroopRequest(int PosIdx,int HeroId,int Hero2,IReadOnlyDictionary<int,long> Units);
    // Validates a lineup against the owned commanders and the arena rules; commander level/star/awakening/formation come
    // from the server documents, never from the client. Positions are normalized to the own side 1..8.
    public (int Code,LocalArenaTroop[] Troops) Lineup(NpgsqlConnection db,NpgsqlTransaction? tx,long character,IReadOnlyList<TroopRequest> requests)
    {
        if(requests.Count==0)return(TroopNumErr,[]);
        if(requests.Count>Settings.MaxTroops)return(TroopNumErr,[]);
        var owned=OwnedHeroes(db,tx,character);
        var used=new HashSet<int>();var positions=new HashSet<int>();var troops=new List<LocalArenaTroop>();
        foreach(var t in requests)
        {
            if(t.PosIdx is <1 or >LocalArenaRules.PositionCount)return(PosIdxErr,[]);
            var pos=t.PosIdx>8?t.PosIdx-8:t.PosIdx;
            if(!positions.Add(pos))return(PosIdxErr,[]);
            if(t.HeroId<=0 || !owned.TryGetValue(t.HeroId,out var main) || !used.Add(t.HeroId))return(TroopErr,[]);
            JsonObject? assist=null;
            if(t.Hero2>0 && (!owned.TryGetValue(t.Hero2,out assist) || !used.Add(t.Hero2)))return(TroopErr,[]);
            if(t.Units.Count==0 || t.Units.Any(u=>u.Value<=0 || !Rules.UnitAllowed(u.Key)))return(TroopUnitErr,[]);
            var total=t.Units.Values.Sum();
            if(total>Settings.MaxUnitsPerTroop)return(TroopUnitErr,[]);
            troops.Add(new LocalArenaTroop(pos,t.HeroId,I(main,"Level",1),I(main,"Star",1),B(main,"Awaked"),
                t.Hero2>0?t.Hero2:0,assist is null?0:I(assist,"Level",1),assist is null?0:I(assist,"Star",1),assist is not null && B(assist,"Awaked"),
                LocalFormationRules.Active(main),t.Units.OrderBy(u=>u.Key).ToDictionary(u=>u.Key,u=>u.Value)));
        }
        return(Ok,troops.OrderBy(t=>t.PosIdx).ToArray());
    }
    private static readonly JsonSerializerOptions Json=new();
    public static string TroopsJson(IEnumerable<LocalArenaTroop> troops)=>JsonSerializer.Serialize(troops.ToArray(),Json);
    // Without local-commanders-v1 (no overlay table) the retained commander documents alone carry skills/talents.
    public static bool CommanderOverlay(NpgsqlConnection db,NpgsqlTransaction? tx)=>Scalar(db,tx,"SELECT to_regclass('local_commander_heroes') IS NOT NULL") is true;
    // One fighter of a lineup: owner 0 = NPC (bot or Daybreak Trials enemy) with the NPC skill loadout.
    public LocalArenaFighter Fighter(NpgsqlConnection db,NpgsqlTransaction? tx,LocalArenaTroop troop,int slot,bool attacker,long owner,bool overlay,double damage=1)
    {
        var skills=Rules.Combat.Skills;
        LocalSkillLoadout? loadout=null;
        if(skills is not null && owner<=0)loadout=skills.Npc(troop.HeroId,Math.Max(1,troop.HeroStar));
        else if(skills is not null && overlay)loadout=skills.Read(db,tx,owner,troop.HeroId,troop.Hero2);
        else if(skills is not null){var docs=OwnedHeroes(db,tx,owner);loadout=skills.For(docs.GetValueOrDefault(troop.HeroId),docs.GetValueOrDefault(troop.Hero2));}
        var formation=owner>0 && overlay?LocalFormationCombat.Current?.Read(db,tx,owner,troop.HeroId):null;
        var units=troop.Units.ToDictionary(p=>p.Key,p=>p.Value);
        return new LocalArenaFighter{Slot=slot,Attacker=attacker,Troop=troop,Units=units,Start=units.ToDictionary(p=>p.Key,p=>p.Value),Loadout=loadout,Formation=formation,DamageFactor=damage};
    }
    public static LocalArenaTroop[] Troops(string? json)=>string.IsNullOrWhiteSpace(json)?[]:JsonSerializer.Deserialize<LocalArenaTroop[]>(json,Json)??[];

    // ---------------------------------------------------------------- player rows
    public sealed record PlayerRow(long Character,long Account,int Score,long ScoreMs,LocalArenaTroop[] Defense,long DefensePower,long DefenseMs,
        int Wins,int Losses,long AttackedMs,long LostDefenseMs,long Day,int Used,int GemBuys,long Season,string? Challenge,long ChallengeGen);
    private PlayerRow? Row(NpgsqlConnection db,NpgsqlTransaction? tx,long character,bool forUpdate=false)
    {
        using var c=Cmd(db,tx,"""
            SELECT character_id,account_id,score,score_ms,defense::text,defense_power,defense_ms,wins,losses,attacked_ms,lost_defense_ms,day,used,gem_buys,season,challenge::text,challenge_gen
            FROM local_arena_v1_players WHERE character_id=$1
            """+(forUpdate?" FOR UPDATE":""),character);
        using var r=c.ExecuteReader();
        if(!r.Read())return null;
        return new(r.GetInt64(0),r.GetInt64(1),r.GetInt32(2),r.GetInt64(3),Troops(r.IsDBNull(4)?null:r.GetString(4)),r.GetInt64(5),r.GetInt64(6),
            r.GetInt32(7),r.GetInt32(8),r.GetInt64(9),r.GetInt64(10),r.GetInt64(11),r.GetInt32(12),r.GetInt32(13),r.GetInt64(14),r.IsDBNull(15)?null:r.GetString(15),r.GetInt64(16));
    }
    private PlayerRow Ensure(NpgsqlConnection db,NpgsqlTransaction tx,long account,long character,long now)
    {
        if(Row(db,tx,character,true) is { } row)return row;
        if(Scalar(db,tx,"SELECT id FROM characters WHERE id=$1 AND account_id=$2",character,account) is not long)throw new UnauthorizedAccessException("Foreign arena row");
        Exec(db,tx,"INSERT INTO local_arena_v1_players(character_id,account_id,score,score_ms,season,day,created_ms,updated_ms) VALUES($1,$2,$3,$4,$5,$6,$4,$4)",
            character,account,Rules.BaseScore,now,Season(now),Clock.DayIndex(now));
        return Row(db,tx,character,true)!;
    }
    private PlayerRow DayReset(NpgsqlConnection db,NpgsqlTransaction tx,PlayerRow row,long now)
    {
        var day=Clock.DayIndex(now);
        if(row.Day==day)return row;
        Exec(db,tx,"UPDATE local_arena_v1_players SET day=$2,used=0,gem_buys=0 WHERE character_id=$1",row.Character,day);
        return row with{Day=day,Used=0,GemBuys=0};
    }

    // Ranked = every row with a saved defence or at least one fight. Order: score desc, earlier score change, lower id.
    public List<(long Character,int Score,int Rank)> Ranking(NpgsqlConnection db,NpgsqlTransaction? tx)
    {
        var list=new List<(long,int,int)>();
        using var c=Cmd(db,tx,"SELECT character_id,score FROM local_arena_v1_players WHERE defense IS NOT NULL OR wins+losses>0 ORDER BY score DESC,score_ms ASC,character_id ASC");
        using var r=c.ExecuteReader();var rank=0;
        while(r.Read())list.Add((r.GetInt64(0),r.GetInt32(1),++rank));
        return list;
    }
    private static int RankOf(List<(long Character,int Score,int Rank)> ranking,long character)=>ranking.FirstOrDefault(x=>x.Character==character).Rank;

    // ---------------------------------------------------------------- tickets
    public long TicketItems(NpgsqlConnection db,NpgsqlTransaction? tx,long character)=>Settings.TicketItem<=0 || !Rewards.ItemsEnabled?0:
        Scalar(db,tx,"SELECT item_count FROM native_item_state WHERE character_id=$1 AND item_id=$2",character,Settings.TicketItem) as long? ?? 0;
    private long Gems(NpgsqlConnection db,NpgsqlTransaction? tx,long character)=>Scalar(db,tx,"SELECT amount FROM resources WHERE character_id=$1 AND kind='gems'",character) as long? ?? 0;
    // Own rule: after the free daily attempts every attack uses one Challenge Ticket (item arena.ticketItem) and, without a
    // ticket, a gem attempt (n-th purchase of the day at the n-th price, at most gemAttempts.maxPerDay). The client's
    // "tickets" counter (ArenaTicketInfo.Ticket) shows ticket items plus the gem attempts still affordable today.
    public LocalArenaTickets Tickets(NpgsqlConnection db,NpgsqlTransaction? tx,long character,PlayerRow? row,long now)
    {
        var day=Clock.DayIndex(now);
        var used=row is not null && row.Day==day?row.Used:0;var buys=row is not null && row.Day==day?row.GemBuys:0;
        var items=(int)Math.Min(int.MaxValue,TicketItems(db,tx,character));
        var gemAttempts=0;long nextPrice=0;
        if(Settings.Gems.Enabled)
        {
            var gems=Gems(db,tx,character);
            for(var n=buys+1;n<=Settings.Gems.MaxPerDay;n++)
            {
                var price=Rules.GemPrice(n);
                if(gemAttempts==0)nextPrice=price;
                if(gems<price)break;
                gems-=price;gemAttempts++;
            }
        }
        return new(Math.Max(0,Settings.DailyFree-used),Settings.DailyFree,items+gemAttempts,items,gemAttempts,nextPrice,SeasonEndMs(Season(now)),Clock.NextDayResetMs(now));
    }

    // ---------------------------------------------------------------- views
    public LocalArenaEntry Entry(NpgsqlConnection db,NpgsqlTransaction? tx,long character,List<(long Character,int Score,int Rank)> ranking,PlayerRow? row)
    {
        var brief=Brief(db,tx,character);
        var defense=row?.Defense??[];
        return new(brief,row?.Score??Rules.BaseScore,RankOf(ranking,character),Rules.Power(defense),defense,false);
    }
    public LocalArenaSelf Self(long account,long character)
    {
        Settle();
        using var db=_data.OpenConnection();
        var now=NowMs;var row=Row(db,null,character);
        var ranking=Ranking(db,null);
        return new(Entry(db,null,character,ranking,row),Tickets(db,null,character,row,now));
    }
    public LocalArenaTickets TicketsOf(long character)
    {
        using var db=_data.OpenConnection();
        return Tickets(db,null,character,Row(db,null,character),NowMs);
    }
    public (LocalArenaSelf Self,LocalArenaEntry[] Top) RankList(long account,long character)
    {
        Settle();
        using var db=_data.OpenConnection();
        var now=NowMs;var ranking=Ranking(db,null);var row=Row(db,null,character);
        var top=ranking.Take(Settings.RankListSize).Select(x=>Entry(db,null,x.Character,ranking,Row(db,null,x.Character))).ToArray();
        return(new(Entry(db,null,character,ranking,row),Tickets(db,null,character,row,now)),top);
    }
    public bool Unlocked(long character)
    {
        using var db=_data.OpenConnection();
        return HallLevel(db,null,character)>=Settings.UnlockCityHall;
    }
    public int Hall(long character){using var db=_data.OpenConnection();return HallLevel(db,null,character);}
    public (long LastAttacked,long LastLost) AttackStamps(long character)
    {
        using var db=_data.OpenConnection();
        var row=Row(db,null,character);
        return(row?.AttackedMs??0,row?.LostDefenseMs??0);
    }

    // ---------------------------------------------------------------- defence (9612)
    public int SetDefense(long account,long character,IReadOnlyList<TroopRequest> requests)
    {
        Settle();
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();
        Lock(db,tx,character);
        var now=NowMs;
        if(HallLevel(db,tx,character)<Settings.UnlockCityHall){tx.Rollback();return Locked;}
        var (code,troops)=Lineup(db,tx,character,requests);
        if(code!=Ok){tx.Rollback();return code;}
        Ensure(db,tx,account,character,now);
        Exec(db,tx,"UPDATE local_arena_v1_players SET defense=$2::jsonb,defense_power=$3,defense_ms=$4,updated_ms=$4 WHERE character_id=$1",
            character,TroopsJson(troops),Rules.Power(troops),now);
        tx.Commit();
        return Ok;
    }
    public LocalArenaEntry? Defense(long character,long target)
    {
        Settle();
        using var db=_data.OpenConnection();
        var ranking=Ranking(db,null);
        if(target>=BotPlayerBase)
        {
            var row=Row(db,null,character);
            return row is null?null:Challengers(db,null,character,row,ranking).FirstOrDefault(e=>e.Brief.PlayerId==target);
        }
        var targetCharacter=target-1_000_000;
        if(targetCharacter<=0)return null;
        var targetRow=Row(db,null,targetCharacter);
        return targetRow is null?null:Entry(db,null,targetCharacter,ranking,targetRow);
    }

    // ---------------------------------------------------------------- challenge list (9608)
    // Own rule: up to arena.opponents real players with a saved defence closest in score (rotating through the closest
    // 2 x opponents on every refresh); missing places are filled with bots (arena.bots). The list is stored per player and
    // a fight is only accepted against an entry of the last list.
    private sealed record ChallengeSlot(string Kind,long Id,int Slot,int Score);
    private sealed record ChallengeList(long Gen,ChallengeSlot[] Slots);
    public LocalArenaEntry[] Challenge(long account,long character)
    {
        Settle();
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();
        Lock(db,tx,character);
        var now=NowMs;
        if(HallLevel(db,tx,character)<Settings.UnlockCityHall){tx.Rollback();return [];}
        var row=Ensure(db,tx,account,character,now);
        var gen=row.ChallengeGen+1;
        var ranking=Ranking(db,tx);
        var candidates=new List<(long Character,int Score)>();
        using(var c=Cmd(db,tx,"SELECT character_id,score FROM local_arena_v1_players WHERE defense IS NOT NULL AND character_id<>$1",character))
        using(var r=c.ExecuteReader())while(r.Read())candidates.Add((r.GetInt64(0),r.GetInt32(1)));
        var rng=new LocalArenaRules.ArenaRandom(unchecked((ulong)character*0x9E3779B97F4A7C15UL+(ulong)gen));
        var pool=candidates.OrderBy(x=>Math.Abs(x.Score-row.Score)).ThenBy(x=>x.Character).Take(Settings.Opponents*2).ToList();
        var picked=new List<(long Character,int Score)>();
        while(picked.Count<Settings.Opponents && pool.Count>0){var i=rng.Below(pool.Count);picked.Add(pool[i]);pool.RemoveAt(i);}
        var slots=picked.Select((p,i)=>new ChallengeSlot("player",p.Character,i,p.Score)).ToList();
        if(Settings.Bots)
            for(var i=0;slots.Count<Settings.Opponents;i++)
                slots.Add(new ChallengeSlot("bot",BotPlayerBase+character*10+i,i,Math.Max(0,row.Score+(int)Math.Round((Settings.BotStrength[Math.Min(i,Settings.BotStrength.Length-1)]-1)*200))));
        Exec(db,tx,"UPDATE local_arena_v1_players SET challenge=$2::jsonb,challenge_gen=$3 WHERE character_id=$1",
            character,JsonSerializer.Serialize(new ChallengeList(gen,slots.ToArray()),Json),gen);
        tx.Commit();
        return Challengers(db,null,character,row with{Challenge=JsonSerializer.Serialize(new ChallengeList(gen,slots.ToArray()),Json),ChallengeGen=gen},ranking);
    }
    private LocalArenaEntry[] Challengers(NpgsqlConnection db,NpgsqlTransaction? tx,long character,PlayerRow row,List<(long Character,int Score,int Rank)> ranking)
    {
        if(row.Challenge is null)return [];
        var list=JsonSerializer.Deserialize<ChallengeList>(row.Challenge,Json)!;
        var result=new List<LocalArenaEntry>();
        foreach(var s in list.Slots)
        {
            if(s.Kind=="player")
            {
                var r=Row(db,tx,s.Id);
                if(r is null || r.Defense.Length==0)continue;
                result.Add(Entry(db,tx,s.Id,ranking,r));
            }
            else result.Add(Bot(db,tx,character,row,list.Gen,s,ranking));
        }
        return result.ToArray();
    }
    private LocalArenaEntry Bot(NpgsqlConnection db,NpgsqlTransaction? tx,long character,PlayerRow row,long gen,ChallengeSlot s,List<(long Character,int Score,int Rank)> ranking)
    {
        var owned=OwnedHeroes(db,tx,character);
        var bestLevel=owned.Count==0?1:owned.Values.Max(d=>I(d,"Level",1));
        var reference=row.Defense;
        var bestTier=reference.SelectMany(t=>t.Units.Keys).Select(u=>Rules.Combat.Units.TryGetValue(u,out var x)?x.Tier:1).DefaultIfEmpty(1).Max();
        var troops=Rules.BotLineup(character,gen,s.Slot,reference,bestLevel,bestTier);
        var name="LC_BATTLEFIELD_JJC_ROBOT"+((int)((s.Id+gen)%5)+1).ToString(CultureInfo.InvariantCulture);
        var brief=new LocalArenaBrief(0,s.Id,name,LocalAvatar.ForCivilization(1),0,"","",Rules.Power(troops));
        return new(brief,s.Score,ranking.Count+1+s.Slot,Rules.Power(troops),troops,true);
    }

    // ---------------------------------------------------------------- fight (9610)
    public LocalArenaFightOutcome Fight(long account,long character,long targetPlayerId,IReadOnlyList<TroopRequest> requests)
    {
        Settle();
        var key="f"+Guid.NewGuid().ToString("N");
        // Read phase (outside the booking): lineups and the defender, loadouts are read again inside.
        LocalArenaEntry? target;LocalArenaTroop[] attackTroops;PlayerRow row;LocalArenaTickets tickets;
        using(var db=_data.OpenConnection())
        {
            var now=NowMs;
            if(HallLevel(db,null,character)<Settings.UnlockCityHall)return new(Locked,"arena-locked");
            var r=Row(db,null,character);
            if(r is null || r.Challenge is null)return new(TargetErr,"no-challenge-list");
            row=r;
            var ranking=Ranking(db,null);
            target=Challengers(db,null,character,row,ranking).FirstOrDefault(e=>e.Brief.PlayerId==targetPlayerId);
            if(target is null)return new(TargetErr,"target-not-in-list");
            var (code,troops)=Lineup(db,null,character,requests);
            if(code!=Ok)return new(code,"invalid-lineup");
            attackTroops=troops;
            tickets=Tickets(db,null,character,row,now);
            if(tickets.DailyFree<=0 && tickets.Tickets<=0)return new(TicketErr,"no-attempt");
        }
        // Attempt cost: a free attempt, else one ticket item, else the next gem price.
        var costs=new List<LocalLoot>();string attempt;
        if(tickets.DailyFree>0)attempt="free";
        else if(tickets.TicketItems>0){attempt="ticket";costs.Add(new LocalLoot(2,Settings.TicketItem,1));}
        else{attempt="gems";costs.Add(new LocalLoot(1,5,tickets.NextGemPrice));}
        LocalArenaBattle? battle=null;LocalArenaFightRecord? record=null;
        var granted=Rewards.Grant(account,character,FightSource,key,[],costs,(db,tx)=>
        {
            var now=NowMs;
            Exec(db,tx,"SELECT pg_advisory_xact_lock(726519301)"); // one arena score change at a time (ranks stay consistent)
            var me=DayReset(db,tx,Ensure(db,tx,account,character,now),now);
            if(me.ChallengeGen!=row.ChallengeGen)throw new LocalRewardDenied("challenge-list-changed");
            var t=Tickets(db,tx,character,me,now);
            if(attempt=="free" && t.DailyFree<=0 || attempt!="free" && t.DailyFree>0)throw new LocalRewardDenied("attempts-changed");
            PlayerRow? defRow=null;LocalArenaTroop[] defTroops;
            if(!target.Bot)
            {
                defRow=Row(db,tx,target.Brief.Character,true);
                if(defRow is null || defRow.Defense.Length==0)throw new LocalRewardDenied("defence-gone");
                defTroops=defRow.Defense;
            }
            else defTroops=target.Troops;
            var rankingBefore=Ranking(db,tx);
            var atkRankBefore=RankOf(rankingBefore,character);var defRankBefore=target.Bot?target.Rank:RankOf(rankingBefore,target.Brief.Character);
            var defScoreBefore=target.Bot?target.Score:defRow!.Score;
            var fighters=new List<LocalArenaFighter>();
            var overlay=CommanderOverlay(db,tx);
            var atk=attackTroops.Select((x,i)=>Fighter(db,tx,x,i,true,character,overlay)).ToArray();
            var def=defTroops.Select((x,i)=>Fighter(db,tx,x,i,false,target.Bot?0:target.Brief.Character,overlay)).ToArray();
            battle=Rules.Fight(atk,def);
            var (atkDelta,defDelta)=Rules.ScoreDelta(me.Score,defScoreBefore,battle.AttackerWins);
            var win=battle.AttackerWins;
            Exec(db,tx,"""
                UPDATE local_arena_v1_players SET score=score+$2,score_ms=$3,wins=wins+$4,losses=losses+$5,
                  used=used+$6,gem_buys=gem_buys+$7,challenge=NULL,updated_ms=$3 WHERE character_id=$1
                """,character,atkDelta,now,win?1:0,win?0:1,attempt=="free"?1:0,attempt=="gems"?1:0);
            if(!target.Bot)
                Exec(db,tx,"""
                    UPDATE local_arena_v1_players SET score=score+$2,score_ms=CASE WHEN $2<>0 THEN $3 ELSE score_ms END,
                      defense_wins=defense_wins+$4,defense_losses=defense_losses+$5,attacked_ms=$3,lost_defense_ms=CASE WHEN $5=1 THEN $3 ELSE lost_defense_ms END,updated_ms=$3
                    WHERE character_id=$1
                    """,target.Brief.Character,defDelta,now,win?0:1,win?1:0);
            var rankingAfter=Ranking(db,tx);
            var atkRankAfter=RankOf(rankingAfter,character);var defRankAfter=target.Bot?target.Rank:RankOf(rankingAfter,target.Brief.Character);
            static int Delta(int before,int after)=>before==0||after==0?0:before-after; // positive = climbed
            var loots=Settings.FightRewards?(win?Rules.WinLoots:Rules.LoseLoots).Where(Rewards.Admitted).ToArray():[];
            LocalArenaTroopResult Result(LocalArenaFighter f)=>new(f.Troop.PosIdx,f.Troop.HeroId,f.Troop.Hero2,f.StartTotal,Math.Max(0,f.Lost),f.Healed,(long)Math.Round(f.Kill),(long)Math.Round(f.SkillKill));
            var attackerBrief=Brief(db,tx,character);
            record=new LocalArenaFightRecord(key,now,attackerBrief,target.Brief,target.Bot,win,
                atkRankAfter,defRankAfter,Delta(atkRankBefore,atkRankAfter),Delta(defRankBefore,defRankAfter),
                me.Score+atkDelta,defScoreBefore+(target.Bot?0:defDelta),atkDelta,target.Bot?0:defDelta,
                attackTroops,defTroops,atk.Select(Result).ToArray(),def.Select(Result).ToArray(),Rules.Power(attackTroops),Rules.Power(defTroops),loots,battle.Ticks);
            Exec(db,tx,"INSERT INTO local_arena_v1_fights(fight_key,attacker,defender,atk_win,record,created_ms) VALUES($1,$2,$3,$4,$5::jsonb,$6)",
                key,character,target.Bot?0L:target.Brief.Character,win,JsonSerializer.Serialize(record,Json),now);
        },new{rule=Settings.Revision,attempt,target=targetPlayerId});
        if(!granted.Success)
        {
            var code=granted.Reason switch{"gems-not-enough" or "items-not-enough"=>TicketErr,"challenge-list-changed" or "defence-gone"=>TargetErr,"attempts-changed"=>TicketErr,_=>Forbidden};
            return new(code,granted.Reason,Reward:granted);
        }
        // Fight loots: one further booking keyed by the fight (idempotent), so the attempt booking above stays exactly the cost.
        LocalRewardResult? reward=granted;
        if(record!.Loots.Length>0)
        {
            var loot=Rewards.Grant(account,character,FightSource,key+":loot",record.Loots,meta:new{rule=Settings.Revision,fight=key});
            if(loot.Success)reward=Merge(granted,loot);
        }
        return new(Ok,"fought",record,battle,reward);
    }
    private static LocalRewardResult Merge(LocalRewardResult a,LocalRewardResult b)
    {
        var res=a.Resources.Concat(b.Resources).GroupBy(r=>r.Type).Select(g=>new LocalRewardResource(g.Key,g.First().Before,g.Last().After)).ToArray();
        return new(true,b.Reason,res,Math.Max(a.ItemEventId,b.ItemEventId),false,b.LedgerId);
    }
    public void SaveReplay(string key,byte[] replay,uint crc)
    {
        using var db=_data.OpenConnection();
        Exec(db,null,"UPDATE local_arena_v1_fights SET replay=$2,replay_crc=$3 WHERE fight_key=$1",key,replay,(long)crc);
    }
    public byte[]? Replay(string key)
    {
        using var db=_data.OpenConnection();
        return Scalar(db,null,"SELECT replay FROM local_arena_v1_fights WHERE fight_key=$1",key) as byte[];
    }
    public (LocalArenaFightRecord Record,uint Crc)[] History(long character)
    {
        using var db=_data.OpenConnection();
        var list=new List<(LocalArenaFightRecord,uint)>();
        using var c=Cmd(db,null,"SELECT record::text,replay_crc FROM local_arena_v1_fights WHERE attacker=$1 OR defender=$1 ORDER BY id DESC LIMIT $2",character,Settings.HistoryLimit);
        using var r=c.ExecuteReader();
        while(r.Read())list.Add((JsonSerializer.Deserialize<LocalArenaFightRecord>(r.GetString(0),Json)!,(uint)r.GetInt64(1)));
        return list.ToArray();
    }

    // ---------------------------------------------------------------- settlement (daily / season)
    // Lazy: the first arena access after a reset settles the previous day (and season) with the ranking as it stood at
    // the reset (no score can change in between, every change settles first). Days without any arena access are not paid
    // separately: the last completed day is paid once (own rule). Season end: season rewards, then every score back to the
    // base score (PVP_basic_Score).
    public void Settle()
    {
        var now=NowMs;var today=Clock.DayIndex(now);var season=Season(now);
        using(var check=_data.OpenConnection())
        {
            var daily=Scalar(check,null,"SELECT value FROM local_arena_v1_meta WHERE key='daily'") as long? ?? today-1;
            var last=Scalar(check,null,"SELECT value FROM local_arena_v1_meta WHERE key='season'") as long? ?? season-1;
            if(daily>=today-1 && last>=season-1)return;
        }
        var payouts=new List<(string Kind,long Period,long Character,long Account,int Rank,LocalLoot[] Loots,LocalArenaRankSnapshot Snapshot)>();
        using(var db=_data.OpenConnection())
        using(var tx=db.BeginTransaction())
        {
            Exec(db,tx,"SELECT pg_advisory_xact_lock(726519301)");
            var daily=(long)Scalar(db,tx,"SELECT value FROM local_arena_v1_meta WHERE key='daily' FOR UPDATE")!;
            var last=(long)Scalar(db,tx,"SELECT value FROM local_arena_v1_meta WHERE key='season' FOR UPDATE")!;
            var ranking=Ranking(db,tx);
            LocalArenaRankSnapshot Snapshot(string kind,long period,long endMs)
            {
                var top=ranking.Take(Settings.RankListSize).Select(x=>Entry(db,tx,x.Character,ranking,Row(db,tx,x.Character))).ToArray();
                return new(kind,period,endMs,top,ranking.ToDictionary(x=>x.Character,x=>(x.Rank,x.Score)));
            }
            void Pay(string kind,long period,long endMs,IReadOnlyList<LocalArenaRankReward> brackets,bool enabled)
            {
                var snap=Snapshot(kind,period,endMs);
                Exec(db,tx,"INSERT INTO local_arena_v1_settlements(kind,period,end_ms,data,created_ms) VALUES($1,$2,$3,$4::jsonb,$5) ON CONFLICT DO NOTHING",
                    kind,period,endMs,SnapshotJson(snap),now);
                if(!enabled)return;
                foreach(var (c,_,rank) in ranking)
                    if(Rules.RewardFor(brackets,rank) is { } b && b.Loots.Length>0)
                        payouts.Add((kind,period,c,(long)Scalar(db,tx,"SELECT account_id FROM local_arena_v1_players WHERE character_id=$1",c)!,rank,b.Loots,snap));
            }
            if(daily<today-1)
            {
                Pay("daily",today-1,Clock.DayStartMs(today),Rules.DailyRewards,Settings.DailyRewards);
                Exec(db,tx,"UPDATE local_arena_v1_meta SET value=$1 WHERE key='daily'",today-1);
            }
            if(last<season-1)
            {
                Pay("season",season-1,SeasonEndMs(season-1),Rules.SeasonRewards,Settings.SeasonRewards);
                Exec(db,tx,"UPDATE local_arena_v1_players SET score=$1,score_ms=$2,season=$3,updated_ms=$2",Rules.BaseScore,now,season);
                Exec(db,tx,"UPDATE local_arena_v1_meta SET value=$1 WHERE key='season'",season-1);
            }
            tx.Commit();
        }
        foreach(var p in payouts)PayReward(p.Kind,p.Period,p.Character,p.Account,p.Rank,p.Loots,p.Snapshot);
    }
    // Reward mail ArenaRankRewardReport (MailHandler proto 67: ArenaRewardMailReport{Ranks, DailyReward, Rank}) with the
    // loot as claimable attachment; without local-mail-v1 the loot is booked directly (ledger arena-daily/arena-season).
    public Func<LocalArenaRankSnapshot,int,bool,byte[]>? RewardBody {get;set;}
    private void PayReward(string kind,long period,long character,long account,int rank,LocalLoot[] loots,LocalArenaRankSnapshot snap)
    {
        var key=kind+":"+period.ToString(CultureInfo.InvariantCulture);
        try
        {
            if(Mail is { } mail && RewardBody is { } body)
            {
                var attachments=loots.Where(l=>l.Type==1 || mail.ItemAttachmentsEnabled).Select(l=>new LocalMailLoot(l.Type,l.SubType,l.Value)).ToArray();
                mail.SendReport(character,"ArenaRankRewardReport",body(snap,rank,kind=="daily"),"",attachments,"local-arena:"+key+":"+character.ToString(CultureInfo.InvariantCulture),"SystemBox");
            }
            else Rewards.Grant(account,character,kind=="daily"?DailySource:SeasonSource,key,loots.Where(Rewards.Admitted).ToArray(),meta:new{rule=Settings.Revision,rank});
        }
        catch(Exception error) when(error is NpgsqlException or InvalidDataException or ArgumentException or UnauthorizedAccessException){}
    }
    private static string SnapshotJson(LocalArenaRankSnapshot s)=>JsonSerializer.Serialize(new
    {
        s.Kind,s.Period,s.EndMs,Top=s.Top,Selves=s.Selves.ToDictionary(p=>p.Key.ToString(CultureInfo.InvariantCulture),p=>new[]{p.Value.Rank,p.Value.Score})
    },Json);
    private sealed record StoredSnapshot(string Kind,long Period,long EndMs,LocalArenaEntry[] Top,Dictionary<string,int[]> Selves);
    public LocalArenaRankSnapshot[] Snapshots(string kind,int limit)
    {
        Settle();
        using var db=_data.OpenConnection();
        var list=new List<LocalArenaRankSnapshot>();
        using var c=Cmd(db,null,"SELECT data::text FROM local_arena_v1_settlements WHERE kind=$1 ORDER BY period DESC LIMIT $2",kind,limit);
        using var r=c.ExecuteReader();
        while(r.Read())
        {
            var s=JsonSerializer.Deserialize<StoredSnapshot>(r.GetString(0),Json)!;
            list.Add(new(s.Kind,s.Period,s.EndMs,s.Top,s.Selves.ToDictionary(p=>long.Parse(p.Key,CultureInfo.InvariantCulture),p=>(p.Value[0],p.Value[1]))));
        }
        return list.ToArray();
    }

    // ---------------------------------------------------------------- helpers
    private static void Lock(NpgsqlConnection db,NpgsqlTransaction tx,long character)=>Exec(db,tx,"SELECT pg_advisory_xact_lock(726519302,$1)",checked((int)character));
    internal static NpgsqlCommand Cmd(NpgsqlConnection db,NpgsqlTransaction? tx,string sql,params object[] args)=>LocalRewardGranter.Cmd(db,tx,sql,args);
    internal static object? Scalar(NpgsqlConnection db,NpgsqlTransaction? tx,string sql,params object[] args)=>LocalRewardGranter.Scalar(db,tx,sql,args);
    internal static int Exec(NpgsqlConnection db,NpgsqlTransaction? tx,string sql,params object[] args)=>LocalRewardGranter.Exec(db,tx,sql,args);
    public NpgsqlConnection Open()=>_data.OpenConnection();
}
