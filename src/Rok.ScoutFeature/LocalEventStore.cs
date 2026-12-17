using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Npgsql;

// Player side of local-events-v1 (E1/E4). Claim state is the WP-X reward ledger
// itself (source "event:<id>", key "c<cycle>:..."), so every claim, spin,
// exchange and resign is booked exactly once. Login days are marks in
// local_event_marks. Mightiest Governor points are derived from the progress bus.
public sealed record LocalTaskState(int TaskId,long Status);
public sealed record LocalWheelState(int CurrentTime,int CurrentFree,int CurrentHalf,string PhaseLootCnt,int AllTime);
public sealed record LocalPlayerEventState(string EventId,LocalTaskState[] Tasks,(int Id,int Count)[] Exchanges,LocalWheelState? Wheel,long? Score,int ResignTimes)
{
    // local-event-gacha-v1: additional PlayerEvent fields of a gacha page (e.g. DiceGacha, ClockGacha), already wire-shaped.
    public IReadOnlyDictionary<string,object?>? Extra {get;init;}
}
public sealed record LocalEventAction(int Code,string Reason,LocalRewardResult? Reward,LocalLoot[] Loots,LocalEventInstance? Instance,string? EventId=null,int TaskId=0);
public sealed record LocalRankRow(long Character,string Name,int CityLevel,long Score,long Rank);
public sealed record LocalDailyGift(LocalLoot[] Loots,bool Opened,long NextUpdateMs);

public sealed class LocalEventService
{
    public static LocalEventStore? Current {get;set;}
}

public sealed class LocalEventStore : IDisposable
{
    public const int Ok=1,BadParam=4,Forbidden=8,ResNotEnough=110;
    private readonly NpgsqlDataSource _data;
    private readonly TimeProvider _clock;
    public LocalEventCatalog Catalog {get;}
    public LocalRewardGranter Rewards {get;}
    public LocalProgressBus? Bus {get;}
    public long AnchorMs {get;}

    public LocalEventStore(string connection,LocalEventCatalog catalog,LocalRewardGranter rewards,LocalProgressBus? bus,TimeProvider? clock=null)
    {
        var c=new NpgsqlConnectionStringBuilder(connection);
        if(c.Host!="127.0.0.1" || c.Port!=15432 || string.IsNullOrWhiteSpace(c.Password) || !Regex.IsMatch(c.Database??"","^rok_dgwt_[a-f0-9]{32}$"))
            throw new ArgumentException("Owned authenticated loopback event database required");
        _data=NpgsqlDataSource.Create(c.ToString());Catalog=catalog;Rewards=rewards;Bus=bus;_clock=clock??TimeProvider.System;
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();
        LocalRewardGranter.Exec(db,tx,"SELECT pg_advisory_xact_lock(726519300)");
        LocalRewardGranter.Exec(db,tx,"""
            CREATE TABLE IF NOT EXISTS local_event_meta(key text PRIMARY KEY,value bigint NOT NULL);
            CREATE TABLE IF NOT EXISTS local_event_marks(
             character_id bigint NOT NULL,event_id text NOT NULL,cycle integer NOT NULL CHECK(cycle>=0),
             mark text NOT NULL,source text NOT NULL CHECK(source IN ('login','resign')),created_ms bigint NOT NULL,
             PRIMARY KEY(character_id,event_id,cycle,mark));
            CREATE TABLE IF NOT EXISTS local_event_power(
             character_id bigint NOT NULL,taken_ms bigint NOT NULL,power bigint NOT NULL,PRIMARY KEY(character_id,taken_ms));
            CREATE TABLE IF NOT EXISTS local_event_logins(
             character_id bigint NOT NULL,day bigint NOT NULL,first_ms bigint NOT NULL,PRIMARY KEY(character_id,day));
            CREATE TABLE IF NOT EXISTS local_event_rank_sealed(
             event_id text NOT NULL,cycle integer NOT NULL,rank_key text NOT NULL,created_ms bigint NOT NULL,PRIMARY KEY(event_id,cycle,rank_key));
            CREATE TABLE IF NOT EXISTS local_event_rank_final(
             event_id text NOT NULL,cycle integer NOT NULL,rank_key text NOT NULL,character_id bigint NOT NULL,
             rank bigint NOT NULL CHECK(rank>=1),score bigint NOT NULL,PRIMARY KEY(event_id,cycle,rank_key,character_id));
            """);
        if(catalog.Events.Any(e=>e.Template==LocalEventTemplate.Gacha))LocalEventGacha.Install(db,tx); // local-event-gacha-v1 state table
        // Own rule: "first-start" anchors all relative schedules at the first
        // start with this feature (stored, so restarts never shift events).
        var now=NowMs;
        var anchor=catalog.AnchorMode=="fixed"?DateTimeOffset.Parse(catalog.AnchorUtc!,CultureInfo.InvariantCulture).ToUnixTimeMilliseconds():
            catalog.AlignAnchorToDay?catalog.Reset.DayStartMs(catalog.Reset.DayIndex(now)):now;
        LocalRewardGranter.Exec(db,tx,"INSERT INTO local_event_meta(key,value) VALUES('anchor_ms',$1) ON CONFLICT(key) DO NOTHING",anchor);
        AnchorMs=catalog.AnchorMode=="fixed"?anchor:(long)LocalRewardGranter.Scalar(db,tx,"SELECT value FROM local_event_meta WHERE key='anchor_ms'")!;
        tx.Commit();
    }
    public void Dispose()=>_data.Dispose();
    // local-event-gacha-v1 reads its own state rows through the event store's data source.
    internal NpgsqlConnection Open()=>_data.OpenConnection();
    public long NowMs=>_clock.GetUtcNow().ToUnixTimeMilliseconds();
    public LocalEventInstance[] Visible()=>Catalog.Visible(AnchorMs,NowMs);
    public static long PlayerId(long character)=>checked(1_000_000+character);

    // local-events-v2 inputs set at registration: current total power (account, character) and the
    // original training_Training tiers (unit id -> tier) for kill facts. Without Power no power facts exist.
    public Func<long,long,long>? Power {get;set;}
    public IReadOnlyDictionary<int,int> UnitTiers {get;set;}=new Dictionary<int,int>();
    // Own rule: power is sampled at login and at most every PowerSampleMs while a session asks for its state.
    public const long PowerSampleMs=30_000;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<long,long> _powerSampled=new();
    private long _collectedAllMs;

    // Visible instance by event or stage (sub event) ID.
    public (LocalEventInstance Instance,LocalStageInstance? Stage)? Find(string id)
    {
        foreach(var i in Visible())
        {
            if(i.Def.Id==id)return (i,null);
            if(i.Stages.FirstOrDefault(s=>s.Id==id) is { } st)return (i,st);
        }
        return null;
    }

    // ---- Login (E4a) -----------------------------------------------------------------------
    // Marks today's calendar day of every active login event (idempotent).
    public int RecordLogin(long character)
    {
        var now=NowMs;var created=0;
        using var db=_data.OpenConnection();
        // v2: one login fact per reset day (task kind "login") and a fresh power sample.
        LocalRewardGranter.Exec(db,null,"INSERT INTO local_event_logins(character_id,day,first_ms) VALUES($1,$2,$3) ON CONFLICT DO NOTHING",
            character,Catalog.Reset.DayIndex(now),now);
        ObservePower(character,true);
        foreach(var i in Visible().Where(i=>i.Def.Template==LocalEventTemplate.LoginMonth && i.Status(now)==3))
        {
            var day=i.DayIndex(now,Catalog.Reset);
            if(day>i.Def.Login!.Days.Length)continue;
            created+=LocalRewardGranter.Exec(db,null,"INSERT INTO local_event_marks(character_id,event_id,cycle,mark,source,created_ms) VALUES($1,$2,$3,$4,'login',$5) ON CONFLICT DO NOTHING",
                character,i.Def.Id,i.Cycle,"login:d"+day.ToString(CultureInfo.InvariantCulture),now);
        }
        return created;
    }
    // local-pc-share-reward-v1 (own rule): an autoGrant task (kind login, resource loots only) is granted by the
    // server once per task window as soon as it is reached; it stays Finished (-1), never Claimed, because its page
    // (PC_Share) has no claim button and shows the task loots after "share" only while the task is not Claimed.
    public LocalRewardResult[] GrantAutomatic(long account,long character)
    {
        var now=NowMs;var granted=new List<LocalRewardResult>();
        // Only players who can open the event page (client event entrance from City Hall 4) get it; new characters keep
        // their exact start resources.
        using(var db=_data.OpenConnection())
            if(LocalRewardGranter.Scalar(db,null,"SELECT coalesce(max(level),1) FROM buildings WHERE character_id=$1 AND kind='city_hall'",character) is not int level ||
               level<LocalEventWire.ClientEventUnlockCityLevel)return [];
        foreach(var i in Visible().Where(i=>i.Def.Template==LocalEventTemplate.Tasks && i.Status(now)==3))
        {
            var (from,to,prefix)=TaskWindow(i,now);
            if(from>=to)continue;
            foreach(var t in i.Def.Tasks.Where(t=>t.AutoGrant))
            {
                if(Measure(t,character,from,to)<t.Target)continue;
                var r=Rewards.Grant(account,character,i.Def.Source,i.CycleKey+":"+prefix+"a"+t.TaskId.ToString(CultureInfo.InvariantCulture),t.Loots,null,null,
                    new{eventId=i.Def.Id,taskId=t.TaskId,auto=true});
                if(r.Success && !r.Replayed)granted.Add(r);
            }
        }
        return granted.ToArray();
    }
    // ---- v2 facts: power samples, battles, logins ------------------------------------------------
    // Stores a power sample when it differs from the last one (rate limited per character unless forced).
    public bool ObservePower(long character,bool force=false)
    {
        if(Power is null)return false;
        var now=NowMs;
        if(!force && _powerSampled.TryGetValue(character,out var last) && now-last<PowerSampleMs && now>=last)return false;
        _powerSampled[character]=now;
        using var db=_data.OpenConnection();
        if(LocalRewardGranter.Scalar(db,null,"SELECT account_id FROM characters WHERE id=$1",character) is not long account)return false;
        long power;
        try{power=Power(account,character);}
        catch(Exception e) when(e is InvalidDataException or InvalidOperationException or KeyNotFoundException or UnauthorizedAccessException or ArgumentException){return false;}
        if(LocalRewardGranter.Scalar(db,null,"SELECT power FROM local_event_power WHERE character_id=$1 ORDER BY taken_ms DESC LIMIT 1",character) is long previous && previous==power)return false;
        return LocalRewardGranter.Exec(db,null,"INSERT INTO local_event_power(character_id,taken_ms,power) VALUES($1,$2,$3) ON CONFLICT DO NOTHING",character,now,power)==1;
    }
    // Own rule: power gain in [from,to) = last sample before `to` minus the last sample at or before `from`
    // (or the first sample inside the window when none is older); never negative.
    public Dictionary<long,long> PowerGains(long fromMs,long toMs,long? character=null)
    {
        using var db=_data.OpenConnection();
        using var c=LocalRewardGranter.Cmd(db,null,"""
            SELECT p.character_id,
             (SELECT power FROM local_event_power a WHERE a.character_id=p.character_id AND a.taken_ms<$2 ORDER BY taken_ms DESC LIMIT 1),
             coalesce((SELECT power FROM local_event_power b WHERE b.character_id=p.character_id AND b.taken_ms<=$1 ORDER BY taken_ms DESC LIMIT 1),
                      (SELECT power FROM local_event_power b WHERE b.character_id=p.character_id AND b.taken_ms>=$1 AND b.taken_ms<$2 ORDER BY taken_ms LIMIT 1))
            FROM (SELECT DISTINCT character_id FROM local_event_power WHERE taken_ms<$2 AND ($3::bigint IS NULL OR character_id=$3)) p
            """,fromMs,toMs,(object?)character??DBNull.Value);
        c.Parameters[2].NpgsqlDbType=NpgsqlTypes.NpgsqlDbType.Bigint;
        using var r=c.ExecuteReader();var gains=new Dictionary<long,long>();
        while(r.Read())
            if(!r.IsDBNull(1) && !r.IsDBNull(2) && r.GetInt64(1)>r.GetInt64(2))gains[r.GetInt64(0)]=r.GetInt64(1)-r.GetInt64(2);
        return gains;
    }
    private static bool Exists(NpgsqlConnection db,string table)=>LocalRewardGranter.Scalar(db,null,"SELECT to_regclass($1) IS NOT NULL","public."+table) is true;
    // All facts of [from,to): progress bus facts plus barbarian victories, PvP kills by enemy tier and login days.
    public LocalProgressFact[] Facts(long fromMs,long toMs,long? character=null)
    {
        var list=new List<LocalProgressFact>();
        if(Bus is not null)list.AddRange(Bus.Facts(fromMs,toMs,character));
        using var db=_data.OpenConnection();
        object who=(object?)character??DBNull.Value;
        if(Exists(db,"local_combat_battles"))
        {
            using var c=LocalRewardGranter.Cmd(db,null,"SELECT character_id,level,end_ms FROM local_combat_battles WHERE state='won' AND end_ms>=$1 AND end_ms<$2 AND ($3::bigint IS NULL OR character_id=$3)",fromMs,toMs,who);
            c.Parameters[2].NpgsqlDbType=NpgsqlTypes.NpgsqlDbType.Bigint;
            using var r=c.ExecuteReader();
            while(r.Read())list.Add(new(0,r.GetInt64(0),"barbarian",0,r.GetInt32(1),0,1,r.GetInt64(2)));
        }
        if(Exists(db,"local_pvp_battles"))
        {
            using var c=LocalRewardGranter.Cmd(db,null,"SELECT end_ms,atk::text,def::text FROM local_pvp_battles WHERE state IN ('won','lost','retreated') AND end_ms>=$1 AND end_ms<$2",fromMs,toMs);
            using var r=c.ExecuteReader();
            while(r.Read())
                foreach(var f in PvpKillFacts(r.GetString(1),r.GetString(2),r.GetInt64(0),UnitTiers))
                    if(character is null || f.Character==character)list.Add(f);
        }
        if(TestFacts is not null)list.AddRange(TestFacts(fromMs,toMs,character));
        using(var c=LocalRewardGranter.Cmd(db,null,"SELECT character_id,day,first_ms FROM local_event_logins WHERE first_ms>=$1 AND first_ms<$2 AND ($3::bigint IS NULL OR character_id=$3)",fromMs,toMs,who))
        {
            c.Parameters[2].NpgsqlDbType=NpgsqlTypes.NpgsqlDbType.Bigint;
            using var r=c.ExecuteReader();
            while(r.Read())list.Add(new(0,r.GetInt64(0),"login",0,0,0,1,r.GetInt64(2)));
        }
        return list.ToArray();
    }
    private sealed record Side(long Character,Dictionary<int,long> Lost);
    // Battle side entries of local_pvp_battles (atk/def JSON): players only (Npc 0, Character>0).
    private static Side[] Sides(string json)
    {
        using var doc=JsonDocument.Parse(json);
        if(doc.RootElement.ValueKind!=JsonValueKind.Array)return [];
        var sides=new List<Side>();
        foreach(var e in doc.RootElement.EnumerateArray())
        {
            long L(string n)=>e.TryGetProperty(n,out var v) && v.ValueKind==JsonValueKind.Number?v.GetInt64():0;
            if(L("Npc")!=0 || L("Character")<=0)continue;
            var lost=new Dictionary<int,long>();
            foreach(var part in new[]{"Dead","Wounded"})
                if(e.TryGetProperty(part,out var d) && d.ValueKind==JsonValueKind.Object)
                    foreach(var p in d.EnumerateObject())
                        if(int.TryParse(p.Name,NumberStyles.None,CultureInfo.InvariantCulture,out var unit) && p.Value.ValueKind==JsonValueKind.Number)
                            lost[unit]=lost.GetValueOrDefault(unit)+p.Value.GetInt64();
            sides.Add(new(L("Character"),lost));
        }
        return sides.ToArray();
    }
    // Own rule: the enemy players' dead + severely wounded units (by tier), split evenly over the own side's players
    // (integer division); both sides of a finished PvP battle earn kills. NPC entries (forts) neither earn nor give kills.
    public static LocalProgressFact[] PvpKillFacts(string atkJson,string defJson,long at,IReadOnlyDictionary<int,int> tiers)
    {
        var atk=Sides(atkJson);var def=Sides(defJson);
        return KillFacts(atk,def,at,tiers).Concat(KillFacts(def,atk,at,tiers)).ToArray();
    }
    private static IEnumerable<LocalProgressFact> KillFacts(Side[] own,Side[] enemy,long at,IReadOnlyDictionary<int,int> tiers)
    {
        var players=own.Select(s=>s.Character).Distinct().ToArray();
        if(players.Length==0)yield break;
        var byTier=new SortedDictionary<int,long>();
        foreach(var s in enemy)foreach(var (unit,n) in s.Lost)
        {var tier=tiers.GetValueOrDefault(unit,1);byTier[tier]=byTier.GetValueOrDefault(tier)+n;}
        foreach(var player in players)
            foreach(var (tier,n) in byTier)
                if(n/players.Length>0)yield return new(0,player,"kill_units",0,tier,0,n/players.Length,at);
    }
    // Component checks only: extra facts (e.g. battles in a clone without battle tables).
    public Func<long,long,long?,IEnumerable<LocalProgressFact>>? TestFacts {get;set;}
    // Points per character of [from,to) under score rules; "power" rules score the power gain.
    public Dictionary<long,long> Score(IReadOnlyList<LocalScoreRule> rules,long fromMs,long toMs,long? character=null)
    {
        var scores=new Dictionary<long,long>();
        foreach(var f in Facts(fromMs,toMs,character))
        {
            var p=LocalEventCatalog.Points(rules,f);
            if(p>0)scores[f.Character]=checked(scores.GetValueOrDefault(f.Character)+p);
        }
        var powerRules=rules.Where(r=>r.Kind=="power").ToArray();
        if(powerRules.Length>0)
            foreach(var (who,gain) in PowerGains(fromMs,toMs,character))
                foreach(var r in powerRules)
                    if(checked(gain*r.Points/r.Per) is var p and >0)scores[who]=checked(scores.GetValueOrDefault(who)+p);
        return scores;
    }
    // Progress of tasks in [from,to) for one character (facts and power gain read once for all tasks).
    public long[] Measure(IReadOnlyList<LocalTaskDef> tasks,long character,long fromMs,long toMs)
    {
        if(fromMs>=toMs)return new long[tasks.Count];
        var facts=tasks.Any(t=>t.Kind!="power")?Facts(fromMs,toMs,character):[];
        var gain=tasks.Any(t=>t.Kind=="power")?PowerGains(fromMs,toMs,character).GetValueOrDefault(character):0;
        return tasks.Select(t=>t.Kind=="power"?gain:facts.Aggregate(0L,(sum,f)=>checked(sum+LocalEventCatalog.Progress(t,f)))).ToArray();
    }
    public long Measure(LocalTaskDef t,long character,long fromMs,long toMs)=>Measure([t],character,fromMs,toMs)[0];
    // Facts of offline characters reach the bus only through a collection; rankings collect everyone (rate limited).
    private void CollectAll()
    {
        var now=NowMs;
        if(Bus is null || now-_collectedAllMs is >=0 and <60_000)return;
        _collectedAllMs=now;Bus.Collect();
    }

    private HashSet<string> Marks(long character,LocalEventInstance i)
    {
        using var db=_data.OpenConnection();
        using var c=LocalRewardGranter.Cmd(db,null,"SELECT mark FROM local_event_marks WHERE character_id=$1 AND event_id=$2 AND cycle=$3",character,i.Def.Id,i.Cycle);
        using var r=c.ExecuteReader();var set=new HashSet<string>(StringComparer.Ordinal);while(r.Read())set.Add(r.GetString(0));return set;
    }

    // ---- Player state (E1, 1202/1203/1206) ------------------------------------------------------
    public LocalPlayerEventState[] States(long character,IReadOnlyCollection<string>? ids=null)
    {
        ObservePower(character);
        var list=new List<LocalPlayerEventState>();
        foreach(var i in Visible())
        {
            if(ids is null || ids.Count==0 || ids.Contains(i.Def.Id))list.Add(State(character,i,null));
            foreach(var st in i.Stages)if(ids is null || ids.Count==0 || ids.Contains(st.Id))list.Add(State(character,i,st));
        }
        return list.ToArray();
    }
    public LocalPlayerEventState State(long character,LocalEventInstance i,LocalStageInstance? stage)
    {
        var now=NowMs;var d=i.Def;
        var claimed=Rewards.Rows(character,d.Source,i.CycleKey+":").Select(r=>r.Key).ToHashSet(StringComparer.Ordinal);
        bool Claimed(string k)=>claimed.Contains(i.CycleKey+":"+k);
        var tasks=new List<LocalTaskState>();LocalWheelState? wheel=null;long? score=null;var resign=0;
        IReadOnlyDictionary<string,object?>? extra=null;
        switch(d.Template)
        {
            case LocalEventTemplate.Gacha:
            {
                var g=LocalEventGacha.State(this,character,i);
                extra=g.Extra;tasks.AddRange(g.Tasks);score=g.Score;
                break;
            }
            case LocalEventTemplate.LoginMonth:
            {
                var marks=Marks(character,i);
                for(var day=1;day<=d.Login!.Days.Length;day++)
                {
                    var k="t"+day.ToString(CultureInfo.InvariantCulture);
                    tasks.Add(new(day,Claimed(k)?-2:marks.Contains("login:d"+day.ToString(CultureInfo.InvariantCulture))?-1:0));
                }
                resign=claimed.Count(k=>k.StartsWith(i.CycleKey+":resign:",StringComparison.Ordinal));
                break;
            }
            case LocalEventTemplate.Wheel:wheel=Wheel(character,i);break;
            case LocalEventTemplate.Mightiest:
            {
                if(stage is null){score=TotalScore(character,i);break;}
                score=StageScores(i,stage).GetValueOrDefault(character);
                var sk="s"+stage.Def.Index.ToString(CultureInfo.InvariantCulture);
                foreach(var t in stage.Def.Tasks)
                    tasks.Add(new(t.TaskId,Claimed(sk+":t"+t.TaskId.ToString(CultureInfo.InvariantCulture))?-2:score>=t.Points?-1:score.Value));
                foreach(var (taskId,bracket,key,rank) in RankTasks(i,stage,character))
                    tasks.Add(new(taskId,Claimed(key)?-2:rank>=bracket.From && rank<=bracket.To?-1:0));
                break;
            }
            case LocalEventTemplate.Tasks:
            {
                var (from,to,prefix)=TaskWindow(i,now);
                var progress=Measure(d.Tasks,character,from,to);
                for(var n=0;n<d.Tasks.Length;n++)
                {
                    var t=d.Tasks[n];
                    tasks.Add(new(t.TaskId,!t.AutoGrant && Claimed(prefix+"t"+t.TaskId.ToString(CultureInfo.InvariantCulture))?-2:progress[n]>=t.Target?-1:progress[n]));
                }
                if(d.RankRules.Length>0)
                {
                    score=Score(d.RankRules,i.OpenMs,RankingEndMs(i),character).GetValueOrDefault(character);
                    foreach(var (taskId,bracket,key,rank) in RankTasks(i,null,character))
                        tasks.Add(new(taskId,Claimed(key)?-2:rank>=bracket.From && rank<=bracket.To?-1:0));
                }
                break;
            }
        }
        var exchanges=d.Exchanges.Select(x=>(x.Id,ExchangeCount(character,i,x,now))).ToArray();
        return new(stage?.Id??d.Id,tasks.ToArray(),exchanges,wheel,score,resign){Extra=extra};
    }

    // ---- Task claims (1204, 1398) ------------------------------------------------------------
    public LocalEventAction Claim(long account,long character,string eventId,int taskId)
    {
        var now=NowMs;
        if(Find(eventId) is not { } found)return new(BadParam,"event-not-visible",null,[],null);
        var (i,stage)=found;
        if(i.Status(now) is not (3 or 4))return new(Forbidden,"event-not-open",null,[],i);
        if(i.Def.Template==LocalEventTemplate.LoginMonth && stage is null)
        {
            if(taskId<1 || taskId>i.Def.Login!.Days.Length)return new(BadParam,"unknown-day",null,[],i);
            var mark="login:d"+taskId.ToString(CultureInfo.InvariantCulture);
            var loots=i.Def.Login.Days[taskId-1];
            var result=Rewards.Grant(account,character,i.Def.Source,i.CycleKey+":t"+taskId.ToString(CultureInfo.InvariantCulture),loots,null,(db,tx)=>
            {
                if(LocalRewardGranter.Scalar(db,tx,"SELECT 1 FROM local_event_marks WHERE character_id=$1 AND event_id=$2 AND cycle=$3 AND mark=$4",character,i.Def.Id,i.Cycle,mark) is null)
                    throw new LocalRewardDenied("day-not-signed");
            },new{eventId,taskId});
            return Finish(result,loots,i,eventId,taskId);
        }
        if(taskId>LocalEventCatalog.StageRankTaskBase && (i.Def.Template==LocalEventTemplate.Mightiest && stage is not null || i.Def.Template==LocalEventTemplate.Tasks && stage is null))
        {
            var rankTask=RankTasks(i,stage,character).FirstOrDefault(r=>r.TaskId==taskId);
            if(rankTask.Key is null)return new(BadParam,"unknown-rank-task",null,[],i);
            if(rankTask.Rank<rankTask.Bracket.From || rankTask.Rank>rankTask.Bracket.To)return new(Forbidden,"rank-not-reached",null,[],i);
            var result=Rewards.Grant(account,character,i.Def.Source,i.CycleKey+":"+rankTask.Key,rankTask.Bracket.Loots,null,null,new{eventId,taskId,rank=rankTask.Rank});
            return Finish(result,rankTask.Bracket.Loots,i,eventId,taskId);
        }
        if(i.Def.Template==LocalEventTemplate.Tasks && stage is null)
        {
            var task=i.Def.Tasks.FirstOrDefault(t=>t.TaskId==taskId);
            if(task is null)return new(BadParam,"unknown-task",null,[],i);
            if(task.AutoGrant)return new(Forbidden,"auto-granted",null,[],i);
            var (from,to,prefix)=TaskWindow(i,now);
            var progress=from<to?Measure(task,character,from,to):0;
            if(progress<task.Target)return new(Forbidden,"task-not-finished",null,[],i);
            var result=Rewards.Grant(account,character,i.Def.Source,i.CycleKey+":"+prefix+"t"+taskId.ToString(CultureInfo.InvariantCulture),task.Loots,null,null,new{eventId,taskId,progress});
            return Finish(result,task.Loots,i,eventId,taskId);
        }
        if(i.Def.Template==LocalEventTemplate.Mightiest && stage is not null)
        {
            var task=stage.Def.Tasks.FirstOrDefault(t=>t.TaskId==taskId);
            if(task is null)return new(BadParam,"unknown-task",null,[],i);
            var score=StageScores(i,stage).GetValueOrDefault(character);
            if(score<task.Points)return new(Forbidden,"points-not-reached",null,[],i);
            var result=Rewards.Grant(account,character,i.Def.Source,i.CycleKey+":s"+stage.Def.Index.ToString(CultureInfo.InvariantCulture)+":t"+taskId.ToString(CultureInfo.InvariantCulture),
                task.Loots,null,null,new{eventId,taskId,score});
            return Finish(result,task.Loots,i,eventId,taskId);
        }
        // local-event-gacha-v1: milestone rows of gacha pages (e.g. treasure box points) are claimed through 1204 as well.
        if(i.Def.Template==LocalEventTemplate.Gacha && stage is null)return LocalEventGacha.Claim(this,account,character,i,taskId);
        return new(BadParam,"no-claimable-tasks",null,[],i);
    }
    internal static LocalEventAction Finish(LocalRewardResult r,LocalLoot[] loots,LocalEventInstance i,string eventId,int taskId)=>
        r.Success?new(Ok,r.Replayed?"replayed":"granted",r,r.Replayed?[]:loots,i,eventId,taskId):
        new(r.Reason is "gems-not-enough" or "resources-not-enough" or "items-not-enough"?ResNotEnough:Forbidden,r.Reason,r,[],i,eventId,taskId);

    // Make-up sign-in (7780 / 9985): missed past day, gem price by resign count.
    public LocalEventAction Resign(long account,long character,string eventId,int taskId)
    {
        var now=NowMs;
        if(Find(eventId) is not ({ } i,null) || i.Def.Template!=LocalEventTemplate.LoginMonth)return new(BadParam,"not-a-login-event",null,[],null);
        if(i.Status(now)!=3)return new(Forbidden,"event-not-active",null,[],i);
        var today=i.DayIndex(now,Catalog.Reset);
        if(taskId<1 || taskId>=today || taskId>i.Def.Login!.Days.Length)return new(Forbidden,"only-missed-past-days",null,[],i);
        var count=Rewards.Rows(character,i.Def.Source,i.CycleKey+":resign:").Length;
        var price=i.Def.Login.ResignGems[Math.Min(count,i.Def.Login.ResignGems.Length-1)];
        var mark="login:d"+taskId.ToString(CultureInfo.InvariantCulture);
        var result=Rewards.Grant(account,character,i.Def.Source,i.CycleKey+":resign:d"+taskId.ToString(CultureInfo.InvariantCulture),[],
            price>0?[new LocalLoot(1,5,price)]:[],(db,tx)=>
            {
                if(LocalRewardGranter.Exec(db,tx,"INSERT INTO local_event_marks(character_id,event_id,cycle,mark,source,created_ms) VALUES($1,$2,$3,$4,'resign',$5) ON CONFLICT DO NOTHING",
                    character,i.Def.Id,i.Cycle,mark,now)!=1)throw new LocalRewardDenied("day-already-signed");
            },new{eventId,taskId,price});
        return Finish(result,[],i,eventId,taskId);
    }

    // ---- Exchange (1205) -------------------------------------------------------------------
    private string PeriodKey(LocalExchangeDef x,long now)=>x.Period switch{"day"=>Catalog.Reset.DayKey(now),"week"=>Catalog.Reset.WeekKey(now),_=>"e"};
    private int ExchangeCount(long character,LocalEventInstance i,LocalExchangeDef x,long now)=>
        Rewards.Rows(character,i.Def.Source,i.CycleKey+":x"+x.Id.ToString(CultureInfo.InvariantCulture)+":"+PeriodKey(x,now)+":")
            .Sum(r=>r.Meta is { } m && m.TryGetProperty("cnt",out var c)?c.GetInt32():1);
    public LocalEventAction Exchange(long account,long character,string eventId,int exchangeId,int cnt)
    {
        var now=NowMs;
        if(Find(eventId) is not ({ } i,null))return new(BadParam,"event-not-visible",null,[],null);
        if(i.Status(now)!=3)return new(Forbidden,"event-not-active",null,[],i);
        var x=i.Def.Exchanges.FirstOrDefault(v=>v.Id==exchangeId);
        if(x is null || cnt is <1 or >100)return new(BadParam,"unknown-exchange",null,[],i);
        var done=ExchangeCount(character,i,x,now);
        if(done+cnt>x.Limit)return new(Forbidden,"exchange-limit",null,[],i);
        var gains=x.To.Select(l=>l with{Value=checked(l.Value*cnt)}).ToArray();var costs=x.Need.Select(l=>l with{Value=checked(l.Value*cnt)}).ToArray();
        // The running count is part of the key: a repeated request books nothing more.
        var key=i.CycleKey+":x"+x.Id.ToString(CultureInfo.InvariantCulture)+":"+PeriodKey(x,now)+":"+(done+1).ToString(CultureInfo.InvariantCulture);
        var result=Rewards.Grant(account,character,i.Def.Source,key,gains,costs,(db,tx)=>
        {
            if(x.CityLevel>0 && (LocalRewardGranter.Scalar(db,tx,"SELECT coalesce(max(level),1) FROM buildings WHERE character_id=$1 AND kind='city_hall'",character) is int lvl?lvl:1)<x.CityLevel)
                throw new LocalRewardDenied("city-level");
        },new{eventId,exchangeId,cnt});
        return Finish(result,gains,i,eventId,exchangeId);
    }

    // ---- Wheel (E4b, 1216/1217/1218) ------------------------------------------------------------
    public LocalWheelState Wheel(long character,LocalEventInstance i)
    {
        var w=i.Def.Wheel!;var today=Catalog.Reset.DayKey(NowMs);
        var spins=Rewards.Rows(character,i.Def.Source,i.CycleKey+":spin:");
        int Meta(LocalRewardLedgerRow r,string k)=>r.Meta is { } m && m.TryGetProperty(k,out var v)?v.GetInt32():0;
        string MetaS(LocalRewardLedgerRow r,string k)=>r.Meta is { } m && m.TryGetProperty(k,out var v)?v.GetString()??"":"";
        var all=spins.Sum(r=>Meta(r,"count"));
        var freeUsed=spins.Count(r=>MetaS(r,"day")==today && MetaS(r,"kind")=="free");
        var halfUsed=spins.Count(r=>MetaS(r,"day")==today && MetaS(r,"kind")=="half");
        var phases=Rewards.Rows(character,i.Def.Source,i.CycleKey+":phase:").Select(r=>r.Key).ToHashSet(StringComparer.Ordinal);
        var cnt=string.Join("|",w.Phases.Select(p=>phases.Contains(i.CycleKey+":phase:"+p.Index.ToString(CultureInfo.InvariantCulture))?"1":"0"));
        return new(all,Math.Max(0,w.DailyFree-freeUsed),Math.Max(0,w.DailyHalf-halfUsed),cnt,all);
    }
    public LocalEventAction Spin(long account,long character,string eventId,bool five,Func<int,int>? random=null)
    {
        var now=NowMs;
        if(Find(eventId) is not ({ } i,null) || i.Def.Template!=LocalEventTemplate.Wheel)return new(BadParam,"not-a-wheel",null,[],null);
        if(i.Status(now)!=3)return new(Forbidden,"event-not-active",null,[],i);
        var w=i.Def.Wheel!;var state=Wheel(character,i);
        var count=five?5:1;
        if(w.TotalTimes>0 && state.AllTime+count>w.TotalTimes)return new(Forbidden,"wheel-limit",null,[],i);
        var kind=five?"gem5":state.CurrentFree>0?"free":state.CurrentHalf>0?"half":"gem";
        var price=kind switch{"gem5"=>w.Times5Cost,"free"=>0,"half"=>w.GemCost/2,_=>w.GemCost};
        random??=RandomNumberGenerator.GetInt32;
        var total=w.Slots.Sum(s=>s.Weight);var picks=new List<int>();
        for(var n=0;n<count;n++)
        {
            var roll=random(total);var slot=0;
            while(roll>=w.Slots[slot].Weight){roll-=w.Slots[slot].Weight;slot++;}
            picks.Add(slot);
        }
        var gains=picks.Select(p=>w.Slots[p].Loot).ToArray();
        var key=i.CycleKey+":spin:"+(state.AllTime+1).ToString(CultureInfo.InvariantCulture);
        var result=Rewards.Grant(account,character,i.Def.Source,key,gains,price>0?[new LocalLoot(1,5,price)]:[],null,
            new{day=Catalog.Reset.DayKey(now),kind,count,price,slots=picks});
        var action=Finish(result,gains,i,eventId,0);
        return action with{Reason=action.Code==Ok?"spin:"+kind+":"+price.ToString(CultureInfo.InvariantCulture):action.Reason};
    }
    public LocalEventAction PhaseLoot(long account,long character,string eventId,int phase)
    {
        if(Find(eventId) is not ({ } i,null) || i.Def.Template!=LocalEventTemplate.Wheel)return new(BadParam,"not-a-wheel",null,[],null);
        var p=i.Def.Wheel!.Phases.FirstOrDefault(v=>v.Index==phase);
        if(p is null)return new(BadParam,"unknown-phase",null,[],i);
        if(Wheel(character,i).AllTime<p.Spins)return new(Forbidden,"phase-not-reached",null,[],i);
        return Finish(Rewards.Grant(account,character,i.Def.Source,i.CycleKey+":phase:"+phase.ToString(CultureInfo.InvariantCulture),p.Loots,null,null,new{eventId,phase}),p.Loots,i,eventId,phase);
    }

    // ---- Mightiest Governor scores and rankings (E4c) ---------------------------------------------
    public Dictionary<long,long> StageScores(LocalEventInstance i,LocalStageInstance stage)=>Score(stage.Def.Rules,stage.OpenMs,stage.EndMs);
    public long TotalScore(long character,LocalEventInstance i)=>i.Stages.Sum(s=>Score(s.Def.Rules,s.OpenMs,s.EndMs,character).GetValueOrDefault(character));
    private Dictionary<long,long> TotalScores(LocalEventInstance i)
    {
        var scores=new Dictionary<long,long>();
        foreach(var st in i.Stages)foreach(var (k,v) in StageScores(i,st))scores[k]=checked(scores.GetValueOrDefault(k)+v);
        return scores;
    }
    // Task window: the event window, or with dailyReset the current reset day inside it (claims keyed per day).
    public (long From,long To,string Prefix) TaskWindow(LocalEventInstance i,long now)
    {
        if(!i.Def.DailyReset)return (i.OpenMs,i.EndMs,"");
        var day=Catalog.Reset.DayIndex(now);
        return (Math.Max(i.OpenMs,Catalog.Reset.DayStartMs(day)),Math.Min(i.EndMs,Catalog.Reset.DayStartMs(day+1)),"d"+day.ToString(CultureInfo.InvariantCulture)+":");
    }
    // Rank reward brackets that became claimable tasks: a stage's brackets after the stage ended, the overall
    // brackets (Mightiest: on the last stage; task event: on the event) after the event ended. Rank = sealed final rank (0 = unranked).
    public IEnumerable<(int TaskId,LocalRankReward Bracket,string Key,long Rank)> RankTasks(LocalEventInstance i,LocalStageInstance? stage,long character)
    {
        var now=NowMs;var d=i.Def;
        var list=new List<(int,LocalRankReward,string,long)>();
        if(stage is not null && now>=stage.EndMs && stage.Def.RankRewards.Length>0)
        {
            var rank=FinalRank(i,d.RankKey(stage.Def.Index),()=>StageScores(i,stage)).GetValueOrDefault(character);
            var sk="s"+stage.Def.Index.ToString(CultureInfo.InvariantCulture)+":rank";
            list.AddRange(stage.Def.RankRewards.Select((b,k)=>(LocalEventCatalog.StageRankTaskBase+k+1,b,sk+(k+1).ToString(CultureInfo.InvariantCulture),rank)));
        }
        var totalHere=d.Template==LocalEventTemplate.Tasks?stage is null:stage is not null && stage==i.Stages[^1];
        if(totalHere && now>=RankingEndMs(i) && d.TotalRankRewards.Length>0)
        {
            var rank=FinalRank(i,d.TotalRankKey,()=>d.Template==LocalEventTemplate.Tasks?Score(d.RankRules,i.OpenMs,RankingEndMs(i)):TotalScores(i)).GetValueOrDefault(character);
            list.AddRange(d.TotalRankRewards.Select((b,k)=>(LocalEventCatalog.TotalRankTaskBase+k+1,b,"rank"+(k+1).ToString(CultureInfo.InvariantCulture),rank)));
        }
        return list;
    }
    // End of the overall ranking: Mightiest = end of its last stage (claimHours follow), task event = event end.
    public static long RankingEndMs(LocalEventInstance i)=>i.Stages.Length>0?i.Stages[^1].EndMs:i.EndMs-checked((long)Math.Round(i.Def.RankClaimHours*3_600_000));
    // Own rule: an ended ranking is sealed once (all characters' facts collected first) and never changes afterwards.
    public Dictionary<long,long> FinalRank(LocalEventInstance i,string rankKey,Func<Dictionary<long,long>> scores)
    {
        using var db=_data.OpenConnection();
        bool Sealed()=>LocalRewardGranter.Scalar(db,null,"SELECT 1 FROM local_event_rank_sealed WHERE event_id=$1 AND cycle=$2 AND rank_key=$3",i.Def.Id,i.Cycle,rankKey) is not null;
        if(!Sealed())
        {
            _collectedAllMs=0;CollectAll();
            var ordered=Order(scores());
            using var tx=db.BeginTransaction();
            LocalRewardGranter.Exec(db,tx,"SELECT pg_advisory_xact_lock(726519301)");
            if(LocalRewardGranter.Exec(db,tx,"INSERT INTO local_event_rank_sealed(event_id,cycle,rank_key,created_ms) VALUES($1,$2,$3,$4) ON CONFLICT DO NOTHING",i.Def.Id,i.Cycle,rankKey,NowMs)==1)
                foreach(var (who,score,rank) in ordered)
                    LocalRewardGranter.Exec(db,tx,"INSERT INTO local_event_rank_final(event_id,cycle,rank_key,character_id,rank,score) VALUES($1,$2,$3,$4,$5,$6)",i.Def.Id,i.Cycle,rankKey,who,rank,score);
            tx.Commit();
        }
        var final=new Dictionary<long,long>();
        using var c=LocalRewardGranter.Cmd(db,null,"SELECT character_id,rank FROM local_event_rank_final WHERE event_id=$1 AND cycle=$2 AND rank_key=$3",i.Def.Id,i.Cycle,rankKey);
        using var r=c.ExecuteReader();while(r.Read())final[r.GetInt64(0)]=r.GetInt64(1);
        return final;
    }
    private (long Character,long Score)[] FinalScores(LocalEventInstance i,string rankKey)
    {
        using var db=_data.OpenConnection();
        using var c=LocalRewardGranter.Cmd(db,null,"SELECT character_id,score FROM local_event_rank_final WHERE event_id=$1 AND cycle=$2 AND rank_key=$3",i.Def.Id,i.Cycle,rankKey);
        using var r=c.ExecuteReader();var list=new List<(long,long)>();while(r.Read())list.Add((r.GetInt64(0),r.GetInt64(1)));return list.ToArray();
    }
    // Own rule (as local-rankings-v1): score descending, ties by lower character id; zero scores are not ranked.
    private static (long Character,long Score,long Rank)[] Order(Dictionary<long,long> scores)=>
        scores.Where(p=>p.Value>0).OrderByDescending(p=>p.Value).ThenBy(p=>p.Key).Select((p,n)=>(p.Key,p.Value,(long)n+1)).ToArray();
    // Rank rows for a client RankName that contains one of our rank keys (live while running, sealed after the end).
    public (LocalRankRow[] Rows,LocalRankRow? Self)? Ranking(string rankName,long character)
    {
        var now=NowMs;
        foreach(var i in Visible().Where(i=>i.Def.Ranked))
        {
            string? key=null;long end=0;Func<Dictionary<long,long>>? source=null;
            if(rankName.Contains(i.Def.TotalRankKey,StringComparison.Ordinal))
            {
                key=i.Def.TotalRankKey;end=RankingEndMs(i);
                source=i.Def.Template is LocalEventTemplate.Tasks or LocalEventTemplate.Gacha?()=>Score(i.Def.RankRules,i.OpenMs,RankingEndMs(i)):()=>TotalScores(i);
            }
            else foreach(var st in i.Stages.OrderByDescending(s=>s.Def.Index))
                if(rankName.EndsWith(i.Def.RankKey(st.Def.Index),StringComparison.Ordinal) || rankName.Contains(i.Def.RankKey(st.Def.Index)+":",StringComparison.Ordinal))
                {key=i.Def.RankKey(st.Def.Index);end=st.EndMs;source=()=>StageScores(i,st);break;}
            if(key is null || source is null)continue;
            Dictionary<long,long> scores;
            if(now>=end){FinalRank(i,key,source);scores=FinalScores(i,key).ToDictionary(p=>p.Character,p=>p.Score);}
            else{CollectAll();scores=source();}
            var names=Characters(scores.Keys.Append(character).Distinct().ToArray());
            var rows=Order(scores).Select(p=>new LocalRankRow(p.Character,names.GetValueOrDefault(p.Character).Name??"",names.GetValueOrDefault(p.Character).Level,p.Score,p.Rank)).ToArray();
            var self=rows.FirstOrDefault(r=>r.Character==character)??new LocalRankRow(character,names.GetValueOrDefault(character).Name??"",
                names.GetValueOrDefault(character).Level,scores.GetValueOrDefault(character),0);
            // local-event-gacha-v1: some pages divide displayed rank scores (FengRao: FengraoLeaderBoardShift 1e10).
            if(i.Def.Gacha?.RankScoreScale is long scale and not 1)
            {
                rows=rows.Select(r=>r with{Score=checked(r.Score*scale)}).ToArray();
                self=self with{Score=checked(self.Score*scale)};
            }
            return (rows,self);
        }
        return null;
    }
    private Dictionary<long,(string Name,int Level)> Characters(long[] ids)
    {
        using var db=_data.OpenConnection();
        using var c=LocalRewardGranter.Cmd(db,null,"SELECT c.id,c.name,coalesce((SELECT max(level) FROM buildings WHERE character_id=c.id AND kind='city_hall'),1) FROM characters c WHERE c.id=ANY($1)",ids);
        using var r=c.ExecuteReader();var d=new Dictionary<long,(string,int)>();
        while(r.Read())d[r.GetInt64(0)]=(r.GetString(1),Convert.ToInt32(r.GetValue(2),CultureInfo.InvariantCulture));
        return d;
    }

    // ---- Daily gift (E4d, 2106-2108) ---------------------------------------------------------------
    public LocalDailyGift? DailyGift(long character)
    {
        if(Catalog.DailyGift is not { } loots)return null;
        var now=NowMs;
        return new(loots,Rewards.Exists(character,"dailygift",Catalog.Reset.DayKey(now)),Catalog.Reset.NextDayResetMs(now));
    }
    public (LocalEventAction Action,LocalDailyGift? Gift) ClaimDailyGift(long account,long character)
    {
        if(Catalog.DailyGift is not { } loots)return (new(Forbidden,"daily-gift-off",null,[],null),null);
        var result=Rewards.Grant(account,character,"dailygift",Catalog.Reset.DayKey(NowMs),loots);
        return (Finish(result,loots,null!,"",0),DailyGift(character));
    }

    // Stamp of the visible instance set and reset day: changes trigger 1207/1208 pushes.
    // v2: ended stages add rank reward tasks to their EventX, so they are part of the stamp (1207 update).
    public string Stamp()
    {
        var now=NowMs;
        return Catalog.Reset.DayKey(now)+"|"+string.Join(",",Visible().Select(i=>i.Def.Id+"#"+i.Cycle.ToString(CultureInfo.InvariantCulture)+"#"+
            i.Status(now).ToString(CultureInfo.InvariantCulture)+"#"+i.Stages.Count(s=>now>=s.EndMs).ToString(CultureInfo.InvariantCulture)+(i.Def.Ranked && now>=RankingEndMs(i)?"r":"")));
    }
}
