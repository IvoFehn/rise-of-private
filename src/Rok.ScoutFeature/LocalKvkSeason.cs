using System.Globalization;
using System.Text.Json;
using Npgsql;
using Rok.Persistence;

// Own rules local-kvk-season-v1 (docs/local-rules/endgame.md, section "KvK-Saison"): the season core on top of
// local-kvk-v1/local-kvk-combat-v1 — fixed matchmaking of the local kingdoms (bot-free), stronghold opening schedule by
// level, gates (zone locks), honour rankings (personal, alliance, kingdom), season tasks with rewards, KvK coins and the
// KvK shop, end-of-season settlement with reward mails, player garrisons in held strongholds.
// Section "endgame.kvk.seasonCore" of ROK_LOCAL_GAME_RULES; absent or enabled=false: local-kvk(-combat)-v1 unchanged.
// Host hooks of the season core (set in Program.cs; null = off).
public static class LocalKvkSeasonService
{
    // WorldMapNtf.AsTerritorys of a viewer in the Lost Kingdom (null elsewhere: the alliance territory stays).
    public static Func<long,WorldRect,object[]?>? StrongholdTerritory {get;set;}
}
public sealed record LocalKvkReward(int RankFrom,int RankTo,LocalMailLoot[] Loots,long Coins);
public sealed record LocalKvkTask(int Id,string Kind,long Goal,LocalMailLoot[] Loots,long Coins);
public sealed record LocalKvkShopGood(int Id,int ItemId,long Count,long Price,int Limit);
public sealed record LocalKvkZone(double Radius,int PassLevel);
public sealed record LocalKvkLootSet(LocalMailLoot[] Loots,long Coins);
public sealed record LocalKvkSeasonSettings(bool Enabled,string Revision)
{
    public const string Prefix="local-kvk-season-";
    public static LocalKvkSeasonSettings? Current {get;}=Load(Environment.GetEnvironmentVariable("ROK_LOCAL_GAME_RULES"));
    // Hours after the season opening at which a stronghold of stronghold_Stronghold.Level n becomes attackable
    // (index n; missing = last value; [] = all open at once).
    public int[] StrongholdOpenHours {get;init;}=[];
    // Passes (Type 10) of level n open after PassOpenHours[n] (gates); a march, rally or teleport into a zone behind a
    // closed or foreign-held gate is refused (own zone rule, see Zone()).
    public int[] PassOpenHours {get;init;}=[];
    public bool Gates {get;init;}=true;
    // Explicit test aid (scripts/new-endgame-rules.py --season-minutes): season length in minutes instead of kvk.openHours.
    public int TestOpenMinutes {get;init;}
    public bool Settlement {get;init;}=true;
    public bool ResetStrongholdsAtEnd {get;init;}=true;
    public LocalKvkReward[] PersonalRewards {get;init;}=[];
    public LocalKvkReward[] AllianceRewards {get;init;}=[];
    public LocalKvkReward[] KingdomRewards {get;init;}=[];
    // systemmail_systemmail templates of the reward mails (LC_MAIL_KINGDOMWAR_RANK_*: Type 44 Param 1..3).
    public int PersonalMail {get;init;}=103;
    public int AllianceMail {get;init;}=104;
    public int KingdomMail {get;init;}=105;
    public double CoinsPerHonor {get;init;}=0.1;
    public LocalKvkTask[] Tasks {get;init;}=[];
    // Rewards of the five crusader achievements (honour goals of the honour roll event, index = goal).
    public LocalKvkLootSet[] AchievementRewards {get;init;}=[];
    public LocalKvkShopGood[] Shop {get;init;}=[];
    public bool PlayerGarrison {get;init;}=true;
    // Zones of the Lost Kingdom (own rule, no client province data): rings around the map centre; entering ring i needs a held
    // pass of at least PassLevel (and that gate's opening time). Order: outer ring first.
    public LocalKvkZone[] Zones {get;init;}=[new(1200,1),new(600,2)];
    public double CenterX {get;init;}=3600;
    public double CenterY {get;init;}=3600;
    // Territory of a held Lost Kingdom stronghold: square of (2r+1) territory cells (16 map units) around it.
    public int TerritoryRadiusCells {get;init;}=6;

    public static LocalKvkSeasonSettings? Load(string? path)
    {
        if(string.IsNullOrWhiteSpace(path) || !File.Exists(path))return null;
        using var doc=JsonDocument.Parse(File.ReadAllBytes(path));
        return Parse(doc.RootElement);
    }
    private static T Get<T>(JsonElement s,string name,T fallback,Func<JsonElement,T> read)=>s.ValueKind==JsonValueKind.Object && s.TryGetProperty(name,out var v)?read(v):fallback;
    private static int[] Ints(JsonElement v)=>v.EnumerateArray().Select(x=>x.GetInt32()).ToArray();
    public static LocalMailLoot[] Loots(JsonElement v)=>v.EnumerateArray().Select(l=>new LocalMailLoot(l.GetProperty("type").GetInt32(),l.GetProperty("subType").GetInt32(),l.GetProperty("value").GetInt64())).ToArray();
    private static LocalKvkReward[] Rewards(JsonElement v)=>v.EnumerateArray().Select(r=>new LocalKvkReward(r.GetProperty("rankFrom").GetInt32(),r.GetProperty("rankTo").GetInt32(),
        Get(r,"loots",Array.Empty<LocalMailLoot>(),Loots),Get(r,"coins",0L,x=>x.GetInt64()))).ToArray();
    public static LocalKvkSeasonSettings? Parse(JsonElement root)
    {
        if(!root.TryGetProperty("endgame",out var e) || !e.TryGetProperty("kvk",out var k) || !k.TryGetProperty("seasonCore",out var s) ||
           !Get(s,"enabled",false,x=>x.GetBoolean()))return null;
        var revision=Get(s,"revision","",x=>x.GetString()??"");
        if(!revision.StartsWith(Prefix,StringComparison.Ordinal))throw new InvalidDataException("endgame.kvk.seasonCore.revision must start with "+Prefix);
        var r=new LocalKvkSeasonSettings(true,revision)
        {
            StrongholdOpenHours=Get(s,"strongholdOpenHours",Array.Empty<int>(),Ints),PassOpenHours=Get(s,"passOpenHours",Array.Empty<int>(),Ints),
            Gates=Get(s,"gates",true,x=>x.GetBoolean()),TestOpenMinutes=Get(s,"testOpenMinutes",0,x=>x.GetInt32()),
            Settlement=Get(s,"settlement",true,x=>x.GetBoolean()),ResetStrongholdsAtEnd=Get(s,"resetStrongholdsAtEnd",true,x=>x.GetBoolean()),
            PersonalRewards=Get(s,"personalRewards",Array.Empty<LocalKvkReward>(),Rewards),AllianceRewards=Get(s,"allianceRewards",Array.Empty<LocalKvkReward>(),Rewards),
            KingdomRewards=Get(s,"kingdomRewards",Array.Empty<LocalKvkReward>(),Rewards),
            PersonalMail=Get(s,"personalMail",103,x=>x.GetInt32()),AllianceMail=Get(s,"allianceMail",104,x=>x.GetInt32()),KingdomMail=Get(s,"kingdomMail",105,x=>x.GetInt32()),
            CoinsPerHonor=Get(s,"coinsPerHonor",0.1,x=>x.GetDouble()),PlayerGarrison=Get(s,"playerGarrison",true,x=>x.GetBoolean()),
            Zones=Get(s,"zones",new[]{new LocalKvkZone(1200,1),new LocalKvkZone(600,2)},v=>v.EnumerateArray().Select(z=>new LocalKvkZone(z.GetProperty("radius").GetDouble(),z.GetProperty("passLevel").GetInt32())).ToArray()),
            CenterX=Get(s,"centerX",3600.0,x=>x.GetDouble()),CenterY=Get(s,"centerY",3600.0,x=>x.GetDouble()),
            TerritoryRadiusCells=Get(s,"territoryRadiusCells",6,x=>x.GetInt32()),
            Tasks=Get(s,"tasks",Array.Empty<LocalKvkTask>(),v=>v.EnumerateArray().Select(t=>new LocalKvkTask(t.GetProperty("id").GetInt32(),t.GetProperty("kind").GetString()??"",
                t.GetProperty("goal").GetInt64(),Get(t,"loots",Array.Empty<LocalMailLoot>(),Loots),Get(t,"coins",0L,x=>x.GetInt64()))).ToArray()),
            AchievementRewards=Get(s,"achievementRewards",Array.Empty<LocalKvkLootSet>(),v=>v.EnumerateArray().Select(a=>new LocalKvkLootSet(Get(a,"loots",Array.Empty<LocalMailLoot>(),Loots),Get(a,"coins",0L,x=>x.GetInt64()))).ToArray()),
            Shop=Get(s,"shop",Array.Empty<LocalKvkShopGood>(),v=>v.EnumerateArray().Select(g=>new LocalKvkShopGood(g.GetProperty("id").GetInt32(),g.GetProperty("itemId").GetInt32(),
                Get(g,"count",1L,x=>x.GetInt64()),g.GetProperty("price").GetInt64(),Get(g,"limit",0,x=>x.GetInt32()))).ToArray())
        };
        if(r.Zones.Any(z=>!double.IsFinite(z.Radius) || z.Radius<=0 || z.PassLevel<1) || r.Zones.Zip(r.Zones.Skip(1)).Any(p=>p.Second.Radius>=p.First.Radius) ||
           r.TerritoryRadiusCells is <0 or >40 ||
           r.StrongholdOpenHours.Concat(r.PassOpenHours).Any(h=>h is <0 or >10000) || r.TestOpenMinutes is <0 or >100000 || !double.IsFinite(r.CoinsPerHonor) || r.CoinsPerHonor is <0 or >1000 ||
           r.Tasks.Select(t=>t.Id).Distinct().Count()!=r.Tasks.Length || r.Tasks.Any(t=>t.Id<=0 || t.Goal<=0 || !TaskKinds.Contains(t.Kind)) ||
           r.Shop.Select(g=>g.Id).Distinct().Count()!=r.Shop.Length || r.Shop.Any(g=>g.Id<=0 || g.ItemId<=0 || g.Count<=0 || g.Price<=0 || g.Limit<0) ||
           r.PersonalRewards.Concat(r.AllianceRewards).Concat(r.KingdomRewards).Any(x=>x.RankFrom<1 || x.RankTo<x.RankFrom || x.Coins<0 || x.Loots.Any(l=>l.Type is not (1 or 2) || l.Value<=0)))
            throw new InvalidDataException("endgame.kvk.seasonCore values out of range (hours 0..10000, unique positive task/shop ids, task kinds "+string.Join("/",TaskKinds)+", ranks from>=1)");
        return r;
    }
    // Season task kinds (own rule): honour total, strongholds captured by the player's battles, barbarians killed in the Lost Kingdom.
    public static string[] TaskKinds=>["honor","capture","barbarian"]; // property: Current (above) is initialized first
}

public sealed partial class LocalEndgameStore
{
    public const string SeasonRevision="local-kvk-season-v1";
    // Season core settings (null = off); the host takes the rule file, component checks set their own.
    public LocalKvkSeasonSettings? SeasonCore {get;set;}=LocalKvkSeasonSettings.Current;
    public bool SeasonOn=>Settings.Kvk.Enabled && SeasonCore is {Enabled:true};
    // Reward mails of the settlement (local-mail-v1); set by the host session (null: rewards are recorded, mails skipped).
    public LocalMailStore? Mail {get;set;}

    private void InitializeSeasonSchema(NpgsqlConnection db,NpgsqlTransaction tx)
    {
        Exec(db,tx,"""
            CREATE TABLE IF NOT EXISTS local_kvk_settlements(season integer PRIMARY KEY,lost_land integer NOT NULL,open_ms bigint NOT NULL,close_ms bigint NOT NULL,
             settled_ms bigint NOT NULL,summary jsonb NOT NULL,rule_revision text NOT NULL)
            """);
        Exec(db,tx,"""
            CREATE TABLE IF NOT EXISTS local_kvk_rewards(season integer NOT NULL,character_id bigint NOT NULL REFERENCES characters(id),kind text NOT NULL CHECK(kind IN ('personal','alliance','kingdom')),
             rank integer NOT NULL,score bigint NOT NULL,coins bigint NOT NULL,mail_id bigint,created_ms bigint NOT NULL,PRIMARY KEY(season,character_id,kind))
            """);
        // KvK coins are the original item 234 (ItemData.S_ID_KVK_SEASON_COIN, UIObjectKVKSeasonShop): earned coins are recorded here
        // inside the earning transaction and delivered to the inventory afterwards (LocalRewardGranter, source kvk-coin).
        Exec(db,tx,"""
            CREATE TABLE IF NOT EXISTS local_kvk_coin_log(id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,character_id bigint NOT NULL,delta bigint NOT NULL CHECK(delta>0),
             reason text NOT NULL,source_key text NOT NULL UNIQUE,created_ms bigint NOT NULL,delivered_ms bigint)
            """);
        Exec(db,tx,"""
            CREATE TABLE IF NOT EXISTS local_kvk_task_progress(character_id bigint NOT NULL REFERENCES characters(id),season integer NOT NULL,kind text NOT NULL,value bigint NOT NULL,
             updated_ms bigint NOT NULL,PRIMARY KEY(character_id,season,kind))
            """);
        Exec(db,tx,"""
            CREATE TABLE IF NOT EXISTS local_kvk_shop_buys(id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,character_id bigint NOT NULL REFERENCES characters(id),season integer NOT NULL,
             good_id integer NOT NULL,count integer NOT NULL CHECK(count>0),price bigint NOT NULL,operation_key text NOT NULL UNIQUE,created_ms bigint NOT NULL)
            """);
        // Cross-session pushes of the endgame (title changes, settlement): delivered by the endgame tick of every session.
        Exec(db,tx,"""
            CREATE TABLE IF NOT EXISTS local_endgame_outbox(id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,character_id bigint NOT NULL,kind text NOT NULL,
             payload jsonb NOT NULL,created_ms bigint NOT NULL)
            """);
        Exec(db,tx,"CREATE INDEX IF NOT EXISTS local_endgame_outbox_character ON local_endgame_outbox(character_id,id)");
    }

    // ---- schedule -------------------------------------------------------------------------------------
    // Opening time (ms) of a stronghold of the Lost Kingdom: season open + StrongholdOpenHours[level] (passes: PassOpenHours).
    public long StrongholdOpenMs(KvkSeason s,Dictionary<string,JsonElement> row)
    {
        if(!SeasonOn)return 0;
        var level=Math.Max(0,row["Level"].GetInt32());
        var hours=row["Type"].GetInt32()==10?SeasonCore!.PassOpenHours:SeasonCore!.StrongholdOpenHours;
        if(hours.Length==0)return s.OpenMs;
        return s.OpenMs+hours[Math.Min(level,hours.Length-1)]*3_600_000L;
    }
    public long SeasonLengthMs=>SeasonCore is {Enabled:true,TestOpenMinutes:>0} t?t.TestOpenMinutes*60_000L:Settings.Kvk.OpenHours*3_600_000L;

    // ---- rankings ----------------------------------------------------------------------------------------
    // Own rule: alliance honour = sum of the season honour of its current members; kingdom honour = sum of the season
    // honour of the characters whose home kingdom it is (local_realm_state.home, else characters.kingdom_id).
    public sealed record SeasonRank(long Id,string Name,string Abbr,long Score,int Rank,long Leader);
    public IReadOnlyList<SeasonRank> AllianceHonorRanking(int? season=null,int limit=100)
    {
        using var db=_data.OpenConnection();return AllianceHonorRanking(db,null,season??SeasonNumber(),limit);
    }
    private static IReadOnlyList<SeasonRank> AllianceHonorRanking(NpgsqlConnection db,NpgsqlTransaction? tx,int season,int limit)
    {
        var list=new List<SeasonRank>();
        if(Scalar(db,tx,"SELECT to_regclass('local_kvk_honor') IS NOT NULL AND to_regclass('local_alliance_members') IS NOT NULL") is not true)return list;
        using var c=WorldObjectRegistry.Cmd(db,tx,"""
            SELECT a.id,a.name,a.abbr,sum(h.points)::bigint,a.owner_id FROM local_kvk_honor h JOIN local_alliance_members m ON m.character_id=h.character_id
            JOIN local_alliances a ON a.id=m.alliance_id AND a.disbanded_ms IS NULL WHERE h.season=$1 GROUP BY a.id,a.name,a.abbr,a.owner_id
            HAVING sum(h.points)>0 ORDER BY 4 DESC,a.id LIMIT $2
            """,season,limit);
        using var r=c.ExecuteReader();
        while(r.Read())list.Add(new(r.GetInt64(0),r.GetString(1),r.GetString(2),r.GetInt64(3),list.Count+1,r.GetInt64(4)));
        return list;
    }
    public IReadOnlyList<SeasonRank> KingdomHonorRanking(int? season=null)
    {
        using var db=_data.OpenConnection();return KingdomHonorRanking(db,null,season??SeasonNumber());
    }
    private IReadOnlyList<SeasonRank> KingdomHonorRanking(NpgsqlConnection db,NpgsqlTransaction? tx,int season)
    {
        var scores=Settings.Kvk.Participants.ToDictionary(p=>p,_=>0L);
        if(Scalar(db,tx,"SELECT to_regclass('local_kvk_honor') IS NOT NULL") is true)
        {
            using var c=WorldObjectRegistry.Cmd(db,tx,$"""
                SELECT {WorldRealms.HomeSql},sum(h.points)::bigint FROM local_kvk_honor h JOIN characters c ON c.id=h.character_id
                LEFT JOIN local_realm_state s ON s.character_id=c.id WHERE h.season=$1 GROUP BY 1
                """,season);
            using var r=c.ExecuteReader();
            while(r.Read())if(scores.ContainsKey(r.GetInt32(0)))scores[r.GetInt32(0)]=r.GetInt64(1);
        }
        return scores.OrderByDescending(p=>p.Value).ThenBy(p=>Array.IndexOf(Settings.Kvk.Participants,p.Key))
            .Select((p,i)=>new SeasonRank(p.Key,Settings.Server(p.Key)?.Name??("#"+p.Key.ToString(CultureInfo.InvariantCulture)),"",p.Value,i+1,0)).ToList();
    }
    public int PersonalRank(long character)
    {
        var list=HonorRanking(1000);var i=list.ToList().FindIndex(e=>e.Character==character);return i<0?0:i+1;
    }

    // ---- KvK coins (item 234) --------------------------------------------------------------------------------
    public const int KvkCoinItem=234;
    // Item grants (coins, task rewards, shop): set by the host with the inventory continuation (null = coins stay pending).
    public LocalRewardGranter? Rewards {get;set;}
    // Inventory balance of the coin item plus coins not yet delivered.
    public long Coins(long character){using var db=_data.OpenConnection();return Coins(db,null,character);}
    public static long Coins(NpgsqlConnection db,NpgsqlTransaction? tx,long character)
    {
        var owned=Scalar(db,tx,"SELECT to_regclass('native_item_state') IS NOT NULL") is true
            ?Scalar(db,tx,"SELECT item_count FROM native_item_state WHERE character_id=$1 AND item_id=$2 AND expire_raw IS NULL",character,KvkCoinItem) as long? ?? 0:0;
        return owned+PendingCoins(db,tx,character);
    }
    public static long PendingCoins(NpgsqlConnection db,NpgsqlTransaction? tx,long character)=>
        Scalar(db,tx,"SELECT to_regclass('local_kvk_coin_log') IS NOT NULL") is true
            ?(long)Scalar(db,tx,"SELECT coalesce(sum(delta),0)::bigint FROM local_kvk_coin_log WHERE character_id=$1 AND delivered_ms IS NULL",character)!:0;
    // Booked once per source key inside the caller's transaction; delivered later by DeliverCoins.
    public bool AddCoins(NpgsqlConnection db,NpgsqlTransaction tx,long character,long delta,string reason,string key,long now)
    {
        if(delta<=0 || !SeasonOn)return false;
        return Exec(db,tx,"INSERT INTO local_kvk_coin_log(character_id,delta,reason,source_key,created_ms) VALUES($1,$2,$3,$4,$5) ON CONFLICT(source_key) DO NOTHING",character,delta,reason,key,now)==1;
    }
    // Pending coins become item 234 in the inventory (one reward booking per coin row; replays are no-ops).
    public long DeliverCoins(long character)
    {
        if(Rewards is not {ItemsEnabled:true} rewards || !SeasonOn)return 0;
        var rows=new List<(long Id,long Delta)>();long account;
        using(var db=_data.OpenConnection())
        {
            if(Scalar(db,null,"SELECT to_regclass('local_kvk_coin_log') IS NOT NULL") is not true || Scalar(db,null,"SELECT account_id FROM characters WHERE id=$1",character) is not long a)return 0;
            account=a;
            using var c=WorldObjectRegistry.Cmd(db,null,"SELECT id,delta FROM local_kvk_coin_log WHERE character_id=$1 AND delivered_ms IS NULL ORDER BY id LIMIT 50",character);
            using var r=c.ExecuteReader();while(r.Read())rows.Add((r.GetInt64(0),r.GetInt64(1)));
        }
        long itemEvent=0;
        foreach(var (id,delta) in rows)
        {
            var g=rewards.Grant(account,character,"kvk-coin","coin:"+id.ToString(CultureInfo.InvariantCulture),[new LocalLoot(2,KvkCoinItem,delta)]);
            if(!g.Success)break;
            itemEvent=Math.Max(itemEvent,g.ItemEventId);
            using var db=_data.OpenConnection();
            Exec(db,null,"UPDATE local_kvk_coin_log SET delivered_ms=$2 WHERE id=$1 AND delivered_ms IS NULL",id,NowMs);
        }
        return itemEvent;
    }

    // ---- season task progress ------------------------------------------------------------------------------
    public void AddTaskProgress(NpgsqlConnection db,NpgsqlTransaction tx,long character,string kind,long amount,long now)
    {
        if(!SeasonOn || amount<=0)return;
        Exec(db,tx,"""
            INSERT INTO local_kvk_task_progress(character_id,season,kind,value,updated_ms) VALUES($1,$2,$3,$4,$5)
            ON CONFLICT(character_id,season,kind) DO UPDATE SET value=local_kvk_task_progress.value+EXCLUDED.value,updated_ms=EXCLUDED.updated_ms
            """,character,SeasonNumber(now),kind,amount,now);
    }
    public long TaskValue(long character,string kind)
    {
        if(kind=="honor")return Honor(character);
        using var db=_data.OpenConnection();
        if(Scalar(db,null,"SELECT to_regclass('local_kvk_task_progress') IS NOT NULL") is not true)return 0;
        return Scalar(db,null,"SELECT value FROM local_kvk_task_progress WHERE character_id=$1 AND season=$2 AND kind=$3",character,SeasonNumber(),kind) as long? ?? 0;
    }

    // ---- settlement ------------------------------------------------------------------------------------------
    // Own rule: when a season of the anchor schedule closes (State 4), the first server pass afterwards ranks honour
    // (personal, alliance, kingdom), books the KvK coins of each reward row, records the rewards once and sends one
    // reward mail per character and ranking (systemmail PersonalMail/AllianceMail/KingdomMail with the configured items).
    // The Lost Kingdom strongholds lose their owner (resetStrongholdsAtEnd) and every player garrison in them goes home.
    // The schedule "always" never closes, so it never settles.
    public sealed record Settlement(int Season,int Rewards,int Mails,long Coins);
    // Player garrisons in a stronghold go home (set by the host from the march service; null in pure store checks).
    public Func<long,int>? SendGarrisonsHome {get;set;}
    public IReadOnlyList<Settlement> SettleDue(long? nowMs=null)
    {
        var done=new List<Settlement>();
        if(!SeasonOn || !SeasonCore!.Settlement)return done;
        var now=nowMs??NowMs;
        if(Season(now) is not { } current)return done;
        var candidates=new List<KvkSeason>();
        if(current.State==4)candidates.Add(current);
        if(current.Season>Settings.Kvk.Season && Season(current.PreviewMs-1) is {State:4} previous)candidates.Add(previous);
        foreach(var s in candidates)if(Settle(s,now) is { } r)done.Add(r);
        return done;
    }
    public bool Settled(int season)
    {
        using var db=_data.OpenConnection();
        return Scalar(db,null,"SELECT to_regclass('local_kvk_settlements') IS NOT NULL") is true &&
               Scalar(db,null,"SELECT EXISTS(SELECT 1 FROM local_kvk_settlements WHERE season=$1)",season) is true;
    }
    private static LocalKvkReward? RewardFor(LocalKvkReward[] table,int rank)=>table.FirstOrDefault(r=>rank>=r.RankFrom && rank<=r.RankTo);
    private Settlement? Settle(KvkSeason s,long now)
    {
        var c=SeasonCore!;
        var mails=new List<(long Character,int Template,string Kind,int Rank,LocalMailLoot[] Loots,long Score)>();
        long coins=0;var rewards=0;long[] strongholds=[];
        using(var db=_data.OpenConnection())
        using(var tx=db.BeginTransaction())
        {
            Exec(db,tx,"SELECT pg_advisory_xact_lock(726522110)");
            if(Scalar(db,tx,"SELECT EXISTS(SELECT 1 FROM local_kvk_settlements WHERE season=$1)",s.Season) is true){tx.Rollback();return null;}
            void Book(long character,string kind,int rank,long score,LocalKvkReward? reward,int template)
            {
                if(reward is null)return;
                if(Exec(db,tx,"INSERT INTO local_kvk_rewards(season,character_id,kind,rank,score,coins,created_ms) VALUES($1,$2,$3,$4,$5,$6,$7) ON CONFLICT DO NOTHING",
                       s.Season,character,kind,rank,score,reward.Coins,now)!=1)return;
                rewards++;
                if(reward.Coins>0 && AddCoins(db,tx,character,reward.Coins,"season-"+kind,$"season:{s.Season}:{kind}:{character}",now))coins+=reward.Coins;
                if(reward.Loots.Length>0)mails.Add((character,template,kind,rank,reward.Loots,score));
            }
            // Personal: every character with honour in this season.
            var personal=new List<(long Character,long Points)>();
            using(var q=WorldObjectRegistry.Cmd(db,tx,"SELECT character_id,points FROM local_kvk_honor WHERE season=$1 AND points>0 ORDER BY points DESC,character_id",s.Season))
            using(var r=q.ExecuteReader())while(r.Read())personal.Add((r.GetInt64(0),r.GetInt64(1)));
            for(var i=0;i<personal.Count;i++)Book(personal[i].Character,"personal",i+1,personal[i].Points,RewardFor(c.PersonalRewards,i+1),c.PersonalMail);
            // Alliance: every current member of a ranked alliance.
            foreach(var a in AllianceHonorRanking(db,tx,s.Season,1000))
            {
                var reward=RewardFor(c.AllianceRewards,a.Rank);if(reward is null)continue;
                var members=new List<long>();
                using(var q=WorldObjectRegistry.Cmd(db,tx,"SELECT character_id FROM local_alliance_members WHERE alliance_id=$1 ORDER BY character_id",a.Id))
                using(var r=q.ExecuteReader())while(r.Read())members.Add(r.GetInt64(0));
                foreach(var m in members)Book(m,"alliance",a.Rank,a.Score,reward,c.AllianceMail);
            }
            // Kingdom: every character of the kingdom with honour in this season.
            foreach(var k in KingdomHonorRanking(db,tx,s.Season))
            {
                var reward=RewardFor(c.KingdomRewards,k.Rank);if(reward is null || k.Score<=0)continue;
                foreach(var (character,_) in personal.Where(p=>WorldRealms.Home(db,tx,p.Character)==k.Id))Book(character,"kingdom",k.Rank,k.Score,reward,c.KingdomMail);
            }
            if(c.ResetStrongholdsAtEnd && Scalar(db,tx,"SELECT to_regclass('local_kvk_strongholds') IS NOT NULL") is true)
            {
                var held=new List<long>();
                using(var q=WorldObjectRegistry.Cmd(db,tx,"SELECT char_id FROM local_kvk_strongholds WHERE realm=$1 ORDER BY slot",Settings.Kvk.LostKingdomId))
                using(var r=q.ExecuteReader())while(r.Read())held.Add(r.GetInt64(0));
                strongholds=held.ToArray();
                Exec(db,tx,"UPDATE local_kvk_strongholds SET owner_alliance=0,occupied_ms=0,protect_until_ms=0 WHERE realm=$1",Settings.Kvk.LostKingdomId);
                PushTerritory(db,tx,now);
            }
            var summary=new
            {
                personal=personal.Take(10).Select((p,i)=>new{rank=i+1,character=p.Character,honor=p.Points}),
                alliances=AllianceHonorRanking(db,tx,s.Season,10).Select(a=>new{rank=a.Rank,alliance=a.Id,a.Abbr,honor=a.Score}),
                kingdoms=KingdomHonorRanking(db,tx,s.Season).Select(k=>new{rank=k.Rank,kingdom=k.Id,honor=k.Score}),rewards,coins
            };
            Exec(db,tx,"INSERT INTO local_kvk_settlements(season,lost_land,open_ms,close_ms,settled_ms,summary,rule_revision) VALUES($1,$2,$3,$4,$5,$6::jsonb,$7)",
                s.Season,s.Id,s.OpenMs,s.CloseMs,now,JsonSerializer.Serialize(summary),SeasonRevision);
            foreach(var character in personal.Select(p=>p.Character))Outbox(db,tx,character,"season-settled",new{season=s.Season},now);
            tx.Commit();
        }
        foreach(var id in strongholds)try{SendGarrisonsHome?.Invoke(id);}catch(Exception e) when(e is NpgsqlException or InvalidOperationException or InvalidDataException){}
        var sent=0;
        if(Mail is { } mail)
            foreach(var m in mails)
            {
                try
                {
                    var id=mail.SendReport(m.Character,"Event",SettlementMailBody(m.Kind,m.Rank,m.Score,s.Season),"",m.Loots,$"kvk-season:{s.Season}:{m.Kind}","SystemBox");
                    using var db=_data.OpenConnection();
                    Exec(db,null,"UPDATE local_kvk_rewards SET mail_id=$4 WHERE season=$1 AND character_id=$2 AND kind=$3",s.Season,m.Character,m.Kind,id);
                    sent++;
                }
                catch(Exception e) when(e is InvalidDataException or KeyNotFoundException or NpgsqlException or ArgumentException){}
            }
        return new(s.Season,rewards,sent,coins);
    }

    // Season-end mails (clienttest kvk-rest: systemmail 103-105 are Type 44, which MailHandler.GetSystemMailContent and
    // GetSystemMailContentByKvsParams have no parameter list for, so "{p1}" stayed raw). Sent as mail type "Event"
    // (MailHandler proto 52 -> netMailAdjustEventMail, proto 59): body JSON {Title,SubTitle,Body:{Key,List}} rendered with
    // Utils.GetText(Key, unpack(List)). Texts of 103-105: title LC_MAIL_KINGDOMWAR_RANK_TITLE "(Staffel {p1})" = season,
    // subtitle LC_MAIL_KINGDOMWAR_RANK_SUBTITLE<n> "{p1}" = rank, content LC_MAIL_KINGDOMWAR_RANK_D<n> "Staffel {p4} … Rang {p1}".
    public static byte[] SettlementMailBody(string kind,long rank,long score,int season)
    {
        var n=kind switch{"alliance"=>2,"kingdom"=>3,_=>1};
        string S(long v)=>v.ToString(CultureInfo.InvariantCulture);
        var body=new Dictionary<string,object?>
        {
            ["Title"]=new Dictionary<string,object?>{["Key"]="LC_MAIL_KINGDOMWAR_RANK_TITLE",["List"]=new[]{S(season)}},
            ["SubTitle"]=new Dictionary<string,object?>{["Key"]="LC_MAIL_KINGDOMWAR_RANK_SUBTITLE"+n,["List"]=new[]{S(rank)}},
            ["Body"]=new Dictionary<string,object?>{["Key"]="LC_MAIL_KINGDOMWAR_RANK_D"+n,["List"]=new[]{S(rank),S(score),"",S(season)}},
            ["Kvs"]=JsonSerializer.Serialize(new Dictionary<string,string>{["rank"]=S(rank),["score"]=S(score),["season"]=S(season)}),
            ["EventName"]="",["NoAutoDelete"]=true
        };
        return System.Text.Encoding.UTF8.GetBytes(JsonSerializer.Serialize(body));
    }

    // ---- event claims and the season shop (items through LocalRewardGranter) -----------------------------------
    public const int SeasonTaskClaimBase=1000; // claims of the season-task event share local_kvk_honor_claims (task id + 1000)
    private (int Code,LocalMailLoot[] Loots) ClaimLoots(long account,long character,int claimId,LocalMailLoot[] loots,long coins,string source)
    {
        var season=SeasonNumber();var now=NowMs;
        if(Rewards is not { } rewards)
        {
            using var db=_data.OpenConnection();
            Exec(db,null,"INSERT INTO local_kvk_honor_claims(character_id,season,task_id,created_ms) VALUES($1,$2,$3,$4) ON CONFLICT DO NOTHING",character,season,claimId,now);
            return(1,[]);
        }
        var gains=loots.Select(l=>new LocalLoot(l.Type,l.SubType,l.Value)).ToList();
        if(coins>0)gains.Add(new LocalLoot(2,KvkCoinItem,coins));
        var r=rewards.Grant(account,character,source,$"{season}:{claimId}",gains,null,(db,tx)=>
        {
            if(Exec(db,tx,"INSERT INTO local_kvk_honor_claims(character_id,season,task_id,created_ms) VALUES($1,$2,$3,$4) ON CONFLICT DO NOTHING",character,season,claimId,now)!=1)
                throw new LocalRewardDenied("already-claimed");
        });
        if(!r.Success && r.Reason!="already-claimed")return(8,[]);
        return(1,r.Replayed || !r.Success?[]:loots.Concat(coins>0?[new LocalMailLoot(2,KvkCoinItem,coins)]:[]).ToArray());
    }
    // Crusader achievements (honour goals) with the configured rewards (achievementRewards[i]); 8 = goal not reached.
    public (int Code,LocalMailLoot[] Loots) ClaimHonorTaskReward(long account,long character,int taskId)
    {
        if(taskId<1 || taskId>HonorTaskGoals.Length || Honor(character)<HonorTaskGoals[taskId-1])return(8,[]);
        if(HonorClaims(character).Contains(taskId))return(1,[]);
        var reward=SeasonOn && SeasonCore!.AchievementRewards.Length>=taskId?SeasonCore.AchievementRewards[taskId-1]:null;
        return ClaimLoots(account,character,taskId,reward?.Loots??[],reward?.Coins??0,"kvk-achievement");
    }
    public (int Code,LocalMailLoot[] Loots) ClaimSeasonTask(long account,long character,int taskId)
    {
        if(!SeasonOn || SeasonCore!.Tasks.FirstOrDefault(t=>t.Id==taskId) is not { } task)return(4,[]);
        if(TaskValue(character,task.Kind)<task.Goal)return(8,[]);
        if(HonorClaims(character).Contains(SeasonTaskClaimBase+taskId))return(1,[]);
        return ClaimLoots(account,character,SeasonTaskClaimBase+taskId,task.Loots,task.Coins,"kvk-task");
    }
    public Dictionary<int,long> ShopBought(long character)
    {
        using var db=_data.OpenConnection();var map=new Dictionary<int,long>();
        if(Scalar(db,null,"SELECT to_regclass('local_kvk_shop_buys') IS NOT NULL") is not true)return map;
        using var c=WorldObjectRegistry.Cmd(db,null,"SELECT good_id,sum(count)::bigint FROM local_kvk_shop_buys WHERE character_id=$1 AND season=$2 GROUP BY good_id",character,SeasonNumber());
        using var r=c.ExecuteReader();while(r.Read())map[r.GetInt32(0)]=r.GetInt64(1);
        return map;
    }
    // 1205: Need = Season Coins (item 234) x price x cnt, To = item x count x cnt; limit per season (0 = none).
    // Codes: 1 OK, 4 unknown good, 110 GsResNotEnough (coins), 8 refused (limit, no item continuation).
    public (int Code,LocalMailLoot[] Loots) ShopBuy(long account,long character,int goodId,int cnt)
    {
        if(!SeasonOn || SeasonCore!.Shop.FirstOrDefault(g=>g.Id==goodId) is not { } good || cnt is <1 or >1000)return(4,[]);
        if(Rewards is not {ItemsEnabled:true} rewards)return(8,[]);
        DeliverCoins(character);
        var season=SeasonNumber();var now=NowMs;var key=Guid.NewGuid().ToString("N");
        var gain=new LocalLoot(2,good.ItemId,checked(good.Count*cnt));var cost=new LocalLoot(2,KvkCoinItem,checked(good.Price*cnt));
        var r=rewards.Grant(account,character,"kvk-shop",key,[gain],[cost],(db,tx)=>
        {
            if(good.Limit>0 && (long)Scalar(db,tx,"SELECT coalesce(sum(count),0)::bigint FROM local_kvk_shop_buys WHERE character_id=$1 AND season=$2 AND good_id=$3",character,season,goodId)!+cnt>good.Limit)
                throw new LocalRewardDenied("limit");
            Exec(db,tx,"INSERT INTO local_kvk_shop_buys(character_id,season,good_id,count,price,operation_key,created_ms) VALUES($1,$2,$3,$4,$5,$6,$7)",character,season,goodId,cnt,good.Price*cnt,key,now);
        });
        if(!r.Success)return(r.Reason=="items-not-enough"?110:8,[]);
        return(1,[new LocalMailLoot(2,good.ItemId,good.Count*cnt)]);
    }

    // ---- season review (3370-3373) ------------------------------------------------------------------------------
    public sealed record SettledSeason(int Season,long OpenMs,long CloseMs);
    public IReadOnlyList<SettledSeason> SettledSeasons()
    {
        using var db=_data.OpenConnection();var list=new List<SettledSeason>();
        if(Scalar(db,null,"SELECT to_regclass('local_kvk_settlements') IS NOT NULL") is not true)return list;
        using var c=WorldObjectRegistry.Cmd(db,null,"SELECT season,open_ms,close_ms FROM local_kvk_settlements ORDER BY season");
        using var r=c.ExecuteReader();while(r.Read())list.Add(new(r.GetInt32(0),r.GetInt64(1),r.GetInt64(2)));
        return list;
    }
    public sealed record ReviewData(int Season,long OpenMs,long CloseMs,long Honor,int Rank,long Total,long Barbarians,long Captures,long Alliance,string AllianceName,
        string AllianceAbbr,int AllianceRank,int Home,int KingdomRank);
    // Own rule: the review shows the honour rank as kill/heal/dead rank (no per-season kill statistics locally), barbarian kills
    // and captures of the season, the current alliance and the kingdom rank of the settlement.
    public ReviewData? Review(long character,long openMs)
    {
        var s=SettledSeasons().FirstOrDefault(x=>x.OpenMs==openMs)??SettledSeasons().LastOrDefault();
        if(s is null)return null;
        using var db=_data.OpenConnection();
        var personal=new List<(long C,long P)>();
        using(var c=WorldObjectRegistry.Cmd(db,null,"SELECT character_id,points FROM local_kvk_honor WHERE season=$1 AND points>0 ORDER BY points DESC,character_id",s.Season))
        using(var r=c.ExecuteReader())while(r.Read())personal.Add((r.GetInt64(0),r.GetInt64(1)));
        var index=personal.FindIndex(p=>p.C==character);
        long Count(string like)=>(long)Scalar(db,null,"SELECT count(*) FROM local_kvk_honor_log WHERE character_id=$1 AND season=$2 AND reason LIKE $3",character,s.Season,like)!;
        var alliance=AllianceOfCharacter(character);var info=alliance>0?AllianceInfo(alliance):null;
        var allianceRank=alliance>0?AllianceHonorRanking(db,null,s.Season,1000).FirstOrDefault(a=>a.Id==alliance)?.Rank??0:0;
        var home=WorldRealms.Home(db,null,character);
        var kingdomRank=KingdomHonorRanking(db,null,s.Season).FirstOrDefault(k=>k.Id==home)?.Rank??0;
        return new(s.Season,s.OpenMs,s.CloseMs,index<0?0:personal[index].P,index<0?Math.Max(1,personal.Count):index+1,Math.Max(1,personal.Count),
            Count("barbarian:%"),Count("capture:%"),alliance,info?.Name??"",info?.Abbr??"",allianceRank,home,kingdomRank);
    }
    private HashSet<int>? _itemIds;
    // Original item ids (items_items) for LocalRewardGranter admission.
    public bool IsItem(int id)=>(_itemIds??=_table("items_items").Select(r=>r["ID"].GetInt32()).ToHashSet()).Contains(id);
    // Every character standing in the Lost Kingdom gets a territory refresh (1136) through the endgame tick.
    private void PushTerritory(NpgsqlConnection db,NpgsqlTransaction tx,long now)
    {
        if(!SeasonOn)return;
        var list=new List<long>();
        using(var c=WorldObjectRegistry.Cmd(db,tx,"SELECT character_id FROM local_realm_state WHERE kvk_realm=$1",Settings.Kvk.LostKingdomId))
        using(var r=c.ExecuteReader())while(r.Read())list.Add(r.GetInt64(0));
        foreach(var character in list)Outbox(db,tx,character,"territory",new{},now);
    }
    public long AccountOf(long character){using var db=_data.OpenConnection();return Scalar(db,null,"SELECT account_id FROM characters WHERE id=$1",character) as long? ?? 0;}
    // LLMember.CountryId of a participating home kingdom (position in kvk.participants, 1-based).
    public int CountryOfKingdom(int kingdom)=>Array.IndexOf(Settings.Kvk.Participants,kingdom)+1;

    // ---- territory of held strongholds ----------------------------------------------------------------------------
    public sealed record TerritoryArea(long Alliance,int Color,string Abbr,int Country,(int X,int Y)[] Cells);
    // Own rule: a held Lost Kingdom stronghold colours the square of (2r+1) territory cells around it (16 map units each),
    // CountryId = country of the owner alliance's leader (UIHelper.GetTerritoryColor: kingdom colour in the Lost Kingdom).
    public IReadOnlyList<TerritoryArea> TerritoryCells(int radius,bool includeFree=false)
    {
        var list=new List<TerritoryArea>();
        if(!SeasonOn)return list;
        using var db=_data.OpenConnection();
        foreach(var s in StrongholdStates(db,null,"realm=$1",Settings.Kvk.LostKingdomId))
        {
            if(s.Owner<=0 && !includeFree)continue;
            if(WorldObjectRegistry.Get(db,null,s.CharId) is not { } o)continue;
            var (cx,cy)=((int)Math.Floor(o.X/16),(int)Math.Floor(o.Y/16));
            var cells=new List<(int,int)>();
            for(var dx=-radius;dx<=radius;dx++)for(var dy=-radius;dy<=radius;dy++)cells.Add((cx+dx,cy+dy));
            if(s.Owner<=0){list.Add(new(0,0,"",0,cells.ToArray()));continue;}
            var info=AllianceInfo(s.Owner);
            var color=Scalar(db,null,"SELECT color FROM local_alliances WHERE id=$1",s.Owner) as int? ?? 1;
            list.Add(new(s.Owner,color,info?.Abbr??"",info is null?0:CountryOfKingdom(WorldRealms.Home(db,null,info.Owner)),cells.ToArray()));
        }
        return list;
    }
    public object[]? TerritoryFrames(long viewer,WorldRect view)
    {
        if(!SeasonOn || SeasonCore is not { } c || RealmOf(viewer).Realm!=Settings.Kvk.LostKingdomId)return null;
        return TerritoryCells(c.TerritoryRadiusCells).Select(t=>(object)new Dictionary<string,object?>
        {
            ["AllianceId"]=t.Alliance,["Color"]=t.Color,["Abbr"]=t.Abbr,["CountryId"]=t.Country,
            ["List"]=t.Cells.Where(x=>x.X*16>=view.MinX-128 && x.X*16<=view.MaxX+128 && x.Y*16>=view.MinY-128 && x.Y*16<=view.MaxY+128)
                .Select(x=>(object)new Dictionary<string,object?>{["GridPos"]=new Dictionary<string,object?>{["X"]=x.X,["Y"]=x.Y},["Active"]=true}).ToArray()
        }).ToArray();
    }
    // TroopIndexCharInfo of a stronghold carrying a garrison (UIObjectAllUITroopsManage GetTargetName/FillCarrierPic).
    public Dictionary<string,object?>? StrongholdCarrierInfo(long charId)
    {
        using var db=_data.OpenConnection();
        if(StrongholdStates(db,null,"char_id=$1",charId).SingleOrDefault() is not { } s || StrongholdRow(s.StrongholdId) is not { } row || WorldObjectRegistry.Get(db,null,charId) is not { } o)return null;
        return new(){["CharId"]=charId,["Pos"]=new Dictionary<string,object?>{["X"]=(float)o.X,["Y"]=(float)o.Y},["CharType"]=row["Type"].GetInt32()==10?5:4,
            ["StrongholdType"]=row["ID"].GetInt32(),["AsAbbr"]=s.Owner>0?AllianceInfo(s.Owner)?.Abbr??"":""};
    }

    // ---- zones and gates (own rule, docs) -------------------------------------------------------------------------
    // Ring index of a Lost Kingdom point: 0 outside every zone, i = inside zone i (zones ordered outer to inner).
    public int ZoneOf(double x,double y)
    {
        if(SeasonCore is not { } c)return 0;
        var d=WorldCastlePlacement.Distance(x,y,c.CenterX,c.CenterY);var zone=0;
        for(var i=0;i<c.Zones.Length;i++)if(d<=c.Zones[i].Radius)zone=i+1;
        return zone;
    }
    // Highest zone the alliance may enter: zone i needs the gate time of passes of level PassLevel and a held pass of at least
    // that level (zones open one after another).
    public int UnlockedZone(NpgsqlConnection db,NpgsqlTransaction? tx,long alliance,long now)
    {
        if(SeasonCore is not { } c || Season(now) is not {Running:true} s)return 0;
        var held=alliance<=0?[]:StrongholdStates(db,tx,"owner_alliance=$1 AND realm=$2",alliance,Settings.Kvk.LostKingdomId)
            .Select(x=>StrongholdRow(x.StrongholdId)).Where(r=>r is not null && r["Type"].GetInt32()==10).Select(r=>r!["Level"].GetInt32()).ToArray();
        var unlocked=0;
        for(var i=0;i<c.Zones.Length;i++)
        {
            var level=c.Zones[i].PassLevel;
            var gateTime=c.PassOpenHours.Length==0?s.OpenMs:s.OpenMs+c.PassOpenHours[Math.Min(level,c.PassOpenHours.Length-1)]*3_600_000L;
            if(now<gateTime || !held.Any(l=>l>=level))break;
            unlocked=i+1;
        }
        return unlocked;
    }
    // Diagnostic line for every 5026 refusal (stdout, host log): target, its zone and the pass level that zone needs, the zone of
    // the own city, the alliance's unlocked zone and the pass levels it holds.
    private void LogGate(string kind,long character,long alliance,long targetId,double x,double y,int zone,int cityZone,int unlocked)
    {
        var need=SeasonCore is { } c && zone>=1 && zone<=c.Zones.Length?c.Zones[zone-1].PassLevel:0;
        long[] held=[];
        try
        {
            using var db=_data.OpenConnection();
            held=alliance<=0?[]:StrongholdStates(db,null,"owner_alliance=$1 AND realm=$2",alliance,Settings.Kvk.LostKingdomId)
                .Select(s=>StrongholdRow(s.StrongholdId)).Where(r=>r is not null && r["Type"].GetInt32()==10).Select(r=>(long)r!["Level"].GetInt32()).ToArray();
        }
        catch(Npgsql.NpgsqlException){}
        Console.WriteLine($"KvK gate 5026 ({kind}): character {character} alliance {alliance} target {targetId} at client X:{Math.Floor(x/6+0.5)} Y:{Math.Floor(y/6+0.5)} "+
            $"zone {zone} needs a held pass of level >= {need}; own city zone {cityZone}, alliance unlocked zone {unlocked}, held pass levels [{string.Join(",",held)}]");
    }
    public const int ZoneLocked=5026; // LostLandPassHalfOpen (own mapping: target behind a gate the alliance does not hold)
    // Marches: refused when the target lies in a zone above both the zone of the own city and the alliance's unlocked zone.
    // Passes themselves are always reachable (they are the gates).
    public int? ZoneDenial(long character,long targetId,double x,double y)
    {
        if(!SeasonOn || !SeasonCore!.Gates)return null;
        using var db=_data.OpenConnection();
        if(WorldRealms.KvkRealm(db,null,character)!=Settings.Kvk.LostKingdomId)return null;
        if(targetId>0 && StrongholdStates(db,null,"char_id=$1",targetId).SingleOrDefault() is { } t && StrongholdRow(t.StrongholdId) is { } tr && tr["Type"].GetInt32()==10)return null;
        var zone=ZoneOf(x,y);if(zone==0)return null;
        var city=WorldObjectRegistry.Get(db,null,WorldCharIds.Castle(character));
        if(city is not null && ZoneOf(city.X,city.Y)>=zone)return null;
        var alliance=AllianceOfCharacter(character);var unlocked=UnlockedZone(db,null,alliance,NowMs);
        if(zone<=unlocked)return null;
        LogGate("march",character,alliance,targetId,x,y,zone,city is null?-1:ZoneOf(city.X,city.Y),unlocked);
        return ZoneLocked;
    }
    // Rallies on strongholds: the stronghold's zone must be unlocked for the alliance (passes excepted).
    private int GateDenial(NpgsqlConnection db,NpgsqlTransaction tx,StrongholdState s,long alliance,long now)
    {
        if(!SeasonOn || !SeasonCore!.Gates || IsTempleSlot(s.Slot) || StrongholdRow(s.StrongholdId) is not { } row || row["Type"].GetInt32()==10)return 1;
        if(WorldObjectRegistry.Get(db,tx,s.CharId) is not { } o)return 1;
        var zone=ZoneOf(o.X,o.Y);
        if(zone==0)return 1;
        var unlocked=UnlockedZone(db,tx,alliance,now);
        if(zone<=unlocked)return 1;
        LogGate("rally",0,alliance,s.CharId,o.X,o.Y,zone,-1,unlocked);
        return ZoneLocked;
    }

    // ---- cross-session pushes ------------------------------------------------------------------------------
    public void Outbox(NpgsqlConnection db,NpgsqlTransaction? tx,long character,string kind,object payload,long now)=>
        Exec(db,tx,"INSERT INTO local_endgame_outbox(character_id,kind,payload,created_ms) VALUES($1,$2,$3::jsonb,$4)",character,kind,JsonSerializer.Serialize(payload),now);
    public sealed record OutboxRow(long Id,string Kind,JsonElement Payload);
    public IReadOnlyList<OutboxRow> OutboxAfter(long character,long cursor)
    {
        using var db=_data.OpenConnection();var list=new List<OutboxRow>();
        if(Scalar(db,null,"SELECT to_regclass('local_endgame_outbox') IS NOT NULL") is not true)return list;
        using var c=WorldObjectRegistry.Cmd(db,null,"SELECT id,kind,payload::text FROM local_endgame_outbox WHERE character_id=$1 AND id>$2 ORDER BY id LIMIT 50",character,cursor);
        using var r=c.ExecuteReader();
        while(r.Read()){using var d=JsonDocument.Parse(r.GetString(2));list.Add(new(r.GetInt64(0),r.GetString(1),d.RootElement.Clone()));}
        return list;
    }
    public long OutboxWatermark(long character)
    {
        using var db=_data.OpenConnection();
        return Scalar(db,null,"SELECT to_regclass('local_endgame_outbox') IS NOT NULL") is true
            ?(long)Scalar(db,null,"SELECT coalesce(max(id),0)::bigint FROM local_endgame_outbox WHERE character_id=$1",character)!:0;
    }
}
