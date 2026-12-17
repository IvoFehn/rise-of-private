using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using Npgsql;
using Rok.Inventory;

public sealed record LocalQuestView(LocalQuestKind Kind,int Id,int Stat,long CurrentParam);
public sealed record LocalQuestSnapshot(long Day,long NextRefreshMs,int Hall,LocalQuestView? Strategic,LocalQuestView[] StrategicAchieved,
    LocalQuestView[] Normal,LocalQuestView[] Daily,int[] Completed,(int Id,bool Claimed)[] Chests,int Score);
public sealed record LocalQuestClaim(bool Applied,bool Replayed,string Reason,LocalQuestKind Kind,int Id,long CurrentParam,
    IReadOnlyDictionary<int,long> Wallet,bool ResourcesChanged,long ItemEventId,bool TroopsChanged,int ScoreChange,int ScoreAfter,
    LocalQuestView? NextStrategic=null);

// Own rule local-quests-v1 (docs/local-rules/quests.md). One claim row per
// (character, kind, quest, period) makes every reward payable exactly once; the
// period is 0 for main/side quests and the UTC day index for daily objectives/chests.
// Counter conditions read the append-only local_quest_events journal, which is
// filled idempotently from the existing durable game tables (no hooks in other stores).
public sealed class LocalQuestStore:IDisposable
{
    public const string ItemKind=NativeBuildingSpeedups.LocalQuestRewardKind;
    private const long DayMs=86_400_000;
    private static readonly (int Type,string Kind)[] Wallet=LocalResourceProductionRules.Wallet;
    private readonly NpgsqlDataSource _data;
    private readonly TimeProvider _clock;
    private readonly NativeBuildingSpeedups? _items;
    private readonly ConcurrentDictionary<string,bool> _tables=new(StringComparer.Ordinal);
    public LocalQuestRules Rules { get; }
    public bool ItemRewardsAvailable=>_items is not null;

    // Journal sources: (table, SELECT producing character_id,source,source_key,kind,sub,amount,occurred_ms,recorded_ms).
    private static readonly (string Table,string Select)[] Sources=
    [
        ("native_training_v87_jobs","SELECT $1,'native_training_v87_jobs',id::text,'train-start',unit_id,unit_count,start_ms,$2 FROM native_training_v87_jobs WHERE character_id=$1"),
        // A cancelled training is compensated in the same counter (net units started).
        ("native_training_v87_jobs","SELECT $1,'native_training_v87_jobs',id::text||':cancel','train-start',unit_id,-unit_count,cancelled_ms,$2 FROM native_training_v87_jobs WHERE character_id=$1 AND state='cancelled' AND cancelled_ms IS NOT NULL"),
        ("native_training_v87_jobs","SELECT $1,'native_training_v87_jobs',id::text,'train-done',unit_id,unit_count,claimed_ms,$2 FROM native_training_v87_jobs WHERE character_id=$1 AND claimed_ms IS NOT NULL"),
        ("technique_researches","SELECT $1,'technique_researches',id::text,'research-start',type,1,started_ms,$2 FROM technique_researches WHERE character_id=$1"),
        ("technique_researches","SELECT $1,'technique_researches',id::text,'research-done',type,1,completed_ms,$2 FROM technique_researches WHERE character_id=$1 AND completed_ms IS NOT NULL"),
        ("native_city_upgrade_v286_jobs","SELECT $1,'native_city_upgrade_v286_jobs',id::text,'upgrade-done',type,1,completed_ms,$2 FROM native_city_upgrade_v286_jobs WHERE character_id=$1 AND completed_ms IS NOT NULL"),
        ("native_hospital_upgrade_v264_jobs","SELECT $1,'native_hospital_upgrade_v264_jobs',id::text,'upgrade-done',14,1,completed_ms,$2 FROM native_hospital_upgrade_v264_jobs WHERE character_id=$1 AND completed_ms IS NOT NULL"),
        ("building_constructions","SELECT $1,'building_constructions',id::text,'upgrade-done',type,1,completed_ms,$2 FROM building_constructions WHERE character_id=$1 AND from_level>0 AND completed_ms IS NOT NULL"),
        ("local_resource_production_v1_reaps","SELECT $1,'local_resource_production_v1_reaps',id::text,'harvest',CASE kind WHEN 'food' THEN 1 WHEN 'wood' THEN 2 WHEN 'stone' THEN 3 WHEN 'gold' THEN 4 ELSE 0 END,amount,reaped_ms,$2 FROM local_resource_production_v1_reaps WHERE character_id=$1"),
        ("native_fog_outbox","SELECT $1,'native_fog_outbox',id::text,'fog',0,CASE jsonb_typeof(cells) WHEN 'array' THEN jsonb_array_length(cells) ELSE 0 END,$2,$2 FROM native_fog_outbox WHERE player_id=$1"),
        // local-fte-v1: one exploration of the intro scout (quest 18, condition 14 counts explorations).
        ("local_fte_explores","SELECT $1,'local_fte_explores',id::text,'fog',0,1,created_ms,$2 FROM local_fte_explores WHERE character_id=$1"),
        // local-scout-v1: one finished scout exploration (arrival at the explore block).
        ("local_scout_explores","SELECT $1,'local_scout_explores',id::text,'fog',0,1,created_ms,$2 FROM local_scout_explores WHERE character_id=$1"),
        // local-world-discovery-v1: visited villages (24 VisitVillage), investigated caves (25 InvestigateCave),
        // successful scout reports of local-scout-target-v1 / discovery object scouting (22 Scout).
        ("local_discovery_done","SELECT $1,'local_discovery_done',kind::text||':'||point_id::text,CASE kind WHEN 11 THEN 'village' ELSE 'cave' END,0,1,done_ms,$2 FROM local_discovery_done WHERE character_id=$1"),
        ("local_scout_reports","SELECT $1,'local_scout_reports',id::text,'scout',0,1,arrived_ms,$2 FROM local_scout_reports WHERE character_id=$1 AND code=1"),
        ("native_hero_skill_transactions","SELECT $1,'native_hero_skill_transactions',id::text,'hero-skill',hero_id,1,committed_ms,$2 FROM native_hero_skill_transactions WHERE character_id=$1"),
        ("native_hero_talent_allocations","SELECT $1,'native_hero_talent_allocations',id::text,'hero-talent',0,1,committed_ms,$2 FROM native_hero_talent_allocations WHERE character_id=$1"),
        // Integration wave2: local-troops-v1 jobs (T1-T5 training; promotions have from_unit_id and are not new units).
        ("local_troop_training_jobs","SELECT $1,'local_troop_training_jobs',id::text,'train-start',unit_id,unit_count,start_ms,$2 FROM local_troop_training_jobs WHERE character_id=$1 AND from_unit_id IS NULL"),
        ("local_troop_training_jobs","SELECT $1,'local_troop_training_jobs',id::text||':cancel','train-start',unit_id,-unit_count,finished_ms,$2 FROM local_troop_training_jobs WHERE character_id=$1 AND from_unit_id IS NULL AND state='cancelled'"),
        ("local_troop_training_jobs","SELECT $1,'local_troop_training_jobs',id::text,'train-done',unit_id,unit_count,finished_ms,$2 FROM local_troop_training_jobs WHERE character_id=$1 AND from_unit_id IS NULL AND state='claimed'"),
        // Integration wave2: local-commanders-v1 ledger (tavern draws per pool, skill and talent upgrades).
        ("local_commander_ops","SELECT $1,'local_commander_ops',operation_key,'gacha',(request->>'Mode')::bigint,(request->>'Times')::bigint,created_ms,$2 FROM local_commander_ops WHERE character_id=$1 AND operation='tavern-draw'"),
        ("local_commander_ops","SELECT $1,'local_commander_ops',operation_key,'hero-skill',(request->>'Id')::bigint,1,created_ms,$2 FROM local_commander_ops WHERE character_id=$1 AND operation='hero-skill'"),
        ("local_commander_ops","SELECT $1,'local_commander_ops',operation_key,'hero-talent',0,1,created_ms,$2 FROM local_commander_ops WHERE character_id=$1 AND operation='hero-talent'"),
        // Integration wave2: local-hospital-v1 healed units (claimed healing jobs).
        ("local_healing_jobs","SELECT $1,'local_healing_jobs',id::text,'cure',0,unit_total,finished_ms,$2 FROM local_healing_jobs WHERE character_id=$1 AND state='claimed'"),
        // Integration wave2: local-equipment-v1 crafted equipment (ForgeEquipment).
        ("local_equipment_ops","SELECT $1,'local_equipment_ops',operation_key,'forge',0,1,created_ms,$2 FROM local_equipment_ops WHERE character_id=$1 AND operation='equipment-compose'"),
        // Integration wave2: local marches (feature/marches): sent marches and credited gathering loads.
        ("local_marches","SELECT $1,'local_marches',id::text,'march',0,1,created_ms,$2 FROM local_marches WHERE character_id=$1 AND purpose<>'home'"),
        ("local_marches","SELECT $1,'local_marches',id::text,'gather',res_type,carried,credited_ms,$2 FROM local_marches WHERE character_id=$1 AND purpose='gather' AND credited_ms IS NOT NULL AND carried>0"),
        // local-combat-v1: barbarians defeated (sub = barbarian level).
        ("local_combat_battles","SELECT $1,'local_combat_battles',id::text,'barbarian-kill',level,1,end_ms,$2 FROM local_combat_battles WHERE character_id=$1 AND state='won'")
    ];
    // Claims of the historical single-quest paths (202 Wall2, 6852 Hero3) stay completed.
    private static readonly (string Table,string Select)[] LegacyClaims=
    [
        ("native_normal_quest_v378_claims","SELECT quest_id FROM native_normal_quest_v378_claims WHERE character_id=$1 AND quest_schema=0"),
        ("native_quest_items_v393_claims","SELECT quest_id FROM native_quest_items_v393_claims WHERE character_id=$1"),
        ("native_quest_ledger_v494_claims","SELECT quest_id FROM native_quest_ledger_v494_claims WHERE character_id=$1 AND quest_schema=0"),
        ("native_quest_claim_ledger_v512_claims","SELECT quest_id FROM native_quest_claim_ledger_v512_claims WHERE character_id=$1 AND quest_schema=0")
    ];

    public LocalQuestStore(string connection,LocalQuestRules rules,NativeBuildingSpeedups? items,TimeProvider? clock=null)
    {
        var c=new NpgsqlConnectionStringBuilder(connection);
        if(c.Host!="127.0.0.1" || c.Port!=15432 || string.IsNullOrEmpty(c.Password) ||
           !System.Text.RegularExpressions.Regex.IsMatch(c.Database??"","^rok_dgwt_[a-f0-9]{32}$"))
            throw new ArgumentException("Owned authenticated loopback database required");
        Rules=rules;_items=items;_clock=clock??TimeProvider.System;_data=NpgsqlDataSource.Create(c.ToString());
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();
        Exec(db,tx,"""
            CREATE TABLE IF NOT EXISTS local_quest_claims(
             character_id bigint NOT NULL REFERENCES characters(id),
             quest_kind smallint NOT NULL CHECK(quest_kind BETWEEN 1 AND 4),
             quest_id integer NOT NULL CHECK(quest_id>0),
             period bigint NOT NULL CHECK(period>=0),
             account_id bigint NOT NULL REFERENCES accounts(id),
             rule_revision text NOT NULL,
             current_param bigint NOT NULL,
             reward_id integer NOT NULL,
             rewards jsonb NOT NULL CHECK(jsonb_typeof(rewards)='array'),
             score integer NOT NULL CHECK(score>=0),
             resources_before jsonb NOT NULL,
             resources_after jsonb NOT NULL,
             troops jsonb NOT NULL CHECK(jsonb_typeof(troops)='array'),
             item_operation_key text UNIQUE,
             item_event_id bigint,
             claimed_ms bigint NOT NULL,
             PRIMARY KEY(character_id,quest_kind,quest_id,period));
            CREATE TABLE IF NOT EXISTS local_quest_events(
             character_id bigint NOT NULL REFERENCES characters(id),
             source text NOT NULL,source_key text NOT NULL,kind text NOT NULL,
             sub bigint NOT NULL,amount bigint NOT NULL,occurred_ms bigint NOT NULL,recorded_ms bigint NOT NULL,
             PRIMARY KEY(character_id,source,source_key,kind));
            """);
        tx.Commit();
        LocalQuestRules.Active=rules;
    }

    public void Dispose()=>_data.Dispose();
    private long Now=>_clock.GetUtcNow().ToUnixTimeMilliseconds();
    private static NpgsqlCommand Cmd(NpgsqlConnection db,NpgsqlTransaction tx,string sql,params object?[] values)
    {var c=new NpgsqlCommand(sql,db,tx);foreach(var v in values)c.Parameters.AddWithValue(v??DBNull.Value);return c;}
    private static int Exec(NpgsqlConnection db,NpgsqlTransaction tx,string sql,params object?[] values){using var c=Cmd(db,tx,sql,values);return c.ExecuteNonQuery();}
    private static object? Scalar(NpgsqlConnection db,NpgsqlTransaction tx,string sql,params object?[] values){using var c=Cmd(db,tx,sql,values);return c.ExecuteScalar();}
    private bool Exists(NpgsqlConnection db,NpgsqlTransaction tx,string table)
    {
        if(_tables.ContainsKey(table))return true;
        var exists=Scalar(db,tx,"SELECT to_regclass($1) IS NOT NULL","public."+table) is true;
        if(exists)_tables[table]=true;
        return exists;
    }
    private static void Own(NpgsqlConnection db,NpgsqlTransaction tx,long account,long character)
    {
        if(account<=0 || character<=0 || Scalar(db,tx,"SELECT id FROM characters WHERE id=$1 AND account_id=$2 FOR UPDATE",character,account) is not long)
            throw new UnauthorizedAccessException("Foreign quest character");
    }
    public (long Day,long Start,long Next) Period(long nowMs)
    {
        var offset=Rules.Settings.DailyResetUtcHour*3_600_000L;
        var day=Math.DivRem(nowMs-offset,DayMs,out var rest);if(rest<0)day--;
        var start=day*DayMs+offset;return(day,start,start+DayMs);
    }

    private sealed class Context
    {
        public required LocalQuestState State;
        public required HashSet<(LocalQuestKind Kind,int Id,long Period)> Claimed;
        public required HashSet<int> Legacy;
        public required int Score;
        public required long Day,Start,Next;
    }

    // Append journal events from the durable game tables, then read the state.
    private Context Load(NpgsqlConnection db,NpgsqlTransaction tx,long character,long now)
    {
        foreach(var (table,select) in Sources)
            if(Exists(db,tx,table))
                Exec(db,tx,"INSERT INTO local_quest_events(character_id,source,source_key,kind,sub,amount,occurred_ms,recorded_ms) "+select+" ON CONFLICT DO NOTHING",character,now);
        var state=new LocalQuestState();
        using(var c=Cmd(db,tx,"SELECT kind,level,coalesce(state,1) FROM buildings WHERE character_id=$1 AND native_schema=0",character))
        using(var r=c.ExecuteReader())
            while(r.Read())
            {
                var kind=r.GetString(0);
                int type=kind is "city_hall" or "cityhall"?1:int.TryParse(kind,NumberStyles.None,CultureInfo.InvariantCulture,out var t)?t:0;
                if(type>0)state.Buildings.Add(new(type,r.GetInt32(1),r.GetInt32(2)));
            }
        if(Exists(db,tx,"technique_states"))
            using(var c=Cmd(db,tx,"SELECT type,max(level) FROM technique_states WHERE character_id=$1 AND native_schema=0 GROUP BY type",character))
            using(var r=c.ExecuteReader())while(r.Read())state.Techniques[r.GetInt32(0)]=r.GetInt32(1);
        // local-commanders-v1 overlay rows replace the retained document of the same hero (tavern heroes included).
        var overlay=Exists(db,tx,"local_commander_heroes");
        var heroSql=(Exists(db,tx,"native_hero_state")?"SELECT message FROM native_hero_state h WHERE character_id=$1"+
            (overlay?" AND NOT EXISTS(SELECT 1 FROM local_commander_heroes l WHERE l.character_id=$1 AND l.hero_id=h.hero_id)":""):null);
        if(overlay)heroSql=(heroSql is null?"":heroSql+" UNION ALL ")+"SELECT message FROM local_commander_heroes WHERE character_id=$1";
        if(heroSql is not null)
            using(var c=Cmd(db,tx,"SELECT coalesce((message->>'Level')::int,0),coalesce((message->>'Star')::int,0) FROM ("+heroSql+") heroes",character))
            using(var r=c.ExecuteReader())while(r.Read())state.Heroes.Add((r.GetInt32(0),r.GetInt32(1)));
        if(Exists(db,tx,"native_power_v105_state"))state.Power=Scalar(db,tx,"SELECT peak FROM native_power_v105_state WHERE character_id=$1",character) as long? ??0;
        using(var c=Cmd(db,tx,"SELECT unit_id,sum(unit_count)::bigint FROM armies WHERE character_id=$1 GROUP BY unit_id",character))
        using(var r=c.ExecuteReader())while(r.Read())state.TroopsByUnit[r.GetInt32(0)]=r.GetInt64(1);
        if(Exists(db,tx,"native_training_unit_stock"))
            using(var c=Cmd(db,tx,"SELECT unit_id,unit_count FROM native_training_unit_stock WHERE character_id=$1",character))
            using(var r=c.ExecuteReader())while(r.Read())state.TroopsByUnit[r.GetInt32(0)]=state.TroopsByUnit.GetValueOrDefault(r.GetInt32(0))+r.GetInt64(1);
        // local-troops-v1 stock of units above T1 (T2-T5 of every civilization).
        if(Exists(db,tx,"local_troop_stock"))
            using(var c=Cmd(db,tx,"SELECT unit_id,unit_count FROM local_troop_stock WHERE character_id=$1",character))
            using(var r=c.ExecuteReader())while(r.Read())state.TroopsByUnit[r.GetInt32(0)]=state.TroopsByUnit.GetValueOrDefault(r.GetInt32(0))+r.GetInt64(1);
        using(var c=Cmd(db,tx,"SELECT kind,sub,amount,occurred_ms FROM local_quest_events WHERE character_id=$1",character))
        using(var r=c.ExecuteReader())while(r.Read())state.Events.Add(new(r.GetString(0),r.GetInt64(1),r.GetInt64(2),r.GetInt64(3)));
        var (day,start,next)=Period(now);
        var claimed=new HashSet<(LocalQuestKind,int,long)>();var score=0;
        using(var c=Cmd(db,tx,"SELECT quest_kind,quest_id,period,score FROM local_quest_claims WHERE character_id=$1",character))
        using(var r=c.ExecuteReader())
            while(r.Read())
            {
                var kind=(LocalQuestKind)r.GetInt16(0);claimed.Add((kind,r.GetInt32(1),r.GetInt64(2)));
                if(kind==LocalQuestKind.Daily && r.GetInt64(2)==day)score+=r.GetInt32(3);
            }
        var legacy=new HashSet<int>();
        foreach(var (table,select) in LegacyClaims)
            if(Exists(db,tx,table))
                using(var c=Cmd(db,tx,select,character))using(var r=c.ExecuteReader())while(r.Read())legacy.Add(r.GetInt32(0));
        return new(){State=state,Claimed=claimed,Legacy=legacy,Score=score,Day=day,Start=start,Next=next};
    }

    private (int Stat,long Param,bool Achieved,bool Supported) Evaluate(LocalQuestDefinition q,Context ctx)
    {
        var raw=ctx.State.Progress(q,Rules.UnitTypes,q.Kind==LocalQuestKind.Daily?ctx.Start:long.MinValue);
        if(raw is null)return Rules.Settings.AchieveUnsupported?(2,q.Require,true,false):(1,0,false,false);
        var param=q.Require>0?Math.Min(raw.Value,q.Require):raw.Value;
        var achieved=raw.Value>=q.Require;
        return(achieved?2:1,param,achieved,true);
    }
    private bool IsClaimed(Context ctx,LocalQuestDefinition q)=>
        ctx.Claimed.Contains((q.Kind,q.Id,q.Kind==LocalQuestKind.Daily?ctx.Day:0)) || q.Kind==LocalQuestKind.Normal && ctx.Legacy.Contains(q.Id);
    private LocalQuestDefinition? CurrentStrategic(Context ctx,int skip=0)
    {
        foreach(var id in Rules.StrategicChain)
            if(!ctx.Claimed.Contains((LocalQuestKind.Strategic,id,0)) && skip--==0)return Rules.Strategic[id];
        return null;
    }
    private IEnumerable<LocalQuestDefinition> Offered(Context ctx)=>
        Rules.DailyTier(ctx.State.Hall).Where(q=>LocalQuestRules.Supported.Contains(q.Condition));

    private LocalQuestSnapshot Build(Context ctx)
    {
        LocalQuestView View(LocalQuestDefinition q){var e=Evaluate(q,ctx);return new(q.Kind,q.Id,e.Stat,e.Param);}
        var strategic=CurrentStrategic(ctx);var following=CurrentStrategic(ctx,1);
        var achieved=following is not null && Evaluate(following,ctx).Achieved?new[]{View(following)}:Array.Empty<LocalQuestView>();
        var normal=new List<LocalQuestView>();
        foreach(var group in Rules.NormalGroups)
        {
            var open=false;
            foreach(var q in group)
            {
                if(IsClaimed(ctx,q))continue;
                var e=Evaluate(q,ctx);
                if(!e.Supported && !Rules.Settings.AchieveUnsupported)break;
                if(e.Achieved)normal.Add(new(q.Kind,q.Id,e.Stat,e.Param));
                else if(!open){normal.Add(new(q.Kind,q.Id,e.Stat,e.Param));open=true;}
            }
        }
        var daily=Offered(ctx).Where(q=>!IsClaimed(ctx,q)).Select(View).ToArray();
        var completed=ctx.Claimed.Where(c=>c.Kind is LocalQuestKind.Normal or LocalQuestKind.Strategic).Select(c=>c.Id)
            .Concat(ctx.Legacy.Where(Rules.Normal.ContainsKey)).Distinct().Order().ToArray();
        var chests=Rules.ChestsFor(ctx.State.Hall).Select(c=>(c.Id,ctx.Claimed.Contains((LocalQuestKind.Chest,c.Id,ctx.Day)))).ToArray();
        return new(ctx.Day,ctx.Next,ctx.State.Hall,strategic is null?null:View(strategic),achieved,normal.ToArray(),daily,completed,chests,ctx.Score);
    }

    public LocalQuestSnapshot Read(long account,long character)
    {
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();
        Own(db,tx,account,character);
        var snapshot=Build(Load(db,tx,character,Now));
        tx.Commit();return snapshot;
    }

    private static Dictionary<int,long> Balances(NpgsqlConnection db,NpgsqlTransaction tx,long character)
    {
        var result=Wallet.ToDictionary(w=>w.Type,_=>0L);
        using var c=Cmd(db,tx,"SELECT kind,amount FROM resources WHERE character_id=$1",character);
        using var r=c.ExecuteReader();
        while(r.Read())if(Wallet.FirstOrDefault(w=>w.Kind==r.GetString(0)) is {Type:>0} w)result[w.Type]=r.GetInt64(1);
        return result;
    }
    private LocalQuestClaim Deny(string reason,LocalQuestKind kind,int id,Dictionary<int,long> wallet,int score,bool replayed=false)=>
        new(false,replayed,reason,kind,id,0,wallet,false,0,false,0,score);

    public LocalQuestClaim Claim(long account,long character,int id,Action<string>? checkpoint=null)
    {
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();
        Own(db,tx,account,character);
        var now=Now;var ctx=Load(db,tx,character,now);var wallet=Balances(db,tx,character);
        if(Rules.Find(id) is not { } q)return Deny("unknown-quest",LocalQuestKind.Normal,id,wallet,ctx.Score);
        if(IsClaimed(ctx,q))return Deny("already-claimed",q.Kind,id,wallet,ctx.Score,true);
        if(q.Kind==LocalQuestKind.Strategic && CurrentStrategic(ctx)?.Id!=id)return Deny("not-current-main-quest",q.Kind,id,wallet,ctx.Score);
        if(q.Kind==LocalQuestKind.Daily && !Offered(ctx).Any(d=>d.Id==id))return Deny("not-offered-today",q.Kind,id,wallet,ctx.Score);
        var e=Evaluate(q,ctx);
        if(!e.Supported && !Rules.Settings.AchieveUnsupported)return Deny("unsupported-condition",q.Kind,id,wallet,ctx.Score);
        if(!e.Achieved)return Deny("not-achieved",q.Kind,id,wallet,ctx.Score);
        var period=q.Kind==LocalQuestKind.Daily?ctx.Day:0;
        var result=Pay(db,tx,account,character,q.Kind,q.Id,period,q.RewardId,q.Rewards,e.Param,q.Kind==LocalQuestKind.Daily?q.Score:0,ctx.Score,now,checkpoint);
        if(!result.Applied)return result;
        LocalQuestView? next=null;
        if(q.Kind==LocalQuestKind.Strategic)
        {
            ctx.Claimed.Add((q.Kind,q.Id,0));
            if(CurrentStrategic(ctx) is { } following){var f=Evaluate(following,ctx);next=new(following.Kind,following.Id,f.Stat,f.Param);}
        }
        checkpoint?.Invoke("before-commit");
        tx.Commit();return result with{NextStrategic=next};
    }

    public LocalQuestClaim ClaimChest(long account,long character,int chestId,Action<string>? checkpoint=null)
    {
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();
        Own(db,tx,account,character);
        var now=Now;var ctx=Load(db,tx,character,now);var wallet=Balances(db,tx,character);
        var chest=Rules.ChestsFor(ctx.State.Hall).FirstOrDefault(c=>c.Id==chestId);
        if(chest is null)return Deny("chest-not-offered",LocalQuestKind.Chest,chestId,wallet,ctx.Score);
        if(ctx.Claimed.Contains((LocalQuestKind.Chest,chestId,ctx.Day)))return Deny("already-claimed",LocalQuestKind.Chest,chestId,wallet,ctx.Score,true);
        if(ctx.Score<chest.Score)return Deny("score-too-low",LocalQuestKind.Chest,chestId,wallet,ctx.Score);
        var result=Pay(db,tx,account,character,LocalQuestKind.Chest,chestId,ctx.Day,chest.RewardId,chest.Rewards,ctx.Score,0,ctx.Score,now,checkpoint);
        if(!result.Applied)return result;
        checkpoint?.Invoke("before-commit");
        tx.Commit();return result;
    }

    public static string OperationKey(LocalQuestKind kind,int id,long period,long character)=>
        string.Create(CultureInfo.InvariantCulture,$"local-quest:{(int)kind}:{id}:{period}:{character}");

    private LocalQuestClaim Pay(NpgsqlConnection db,NpgsqlTransaction tx,long account,long character,LocalQuestKind kind,int id,long period,
        int rewardId,IReadOnlyList<LocalQuestReward> rewards,long param,int score,int scoreBefore,long now,Action<string>? checkpoint)
    {
        var before=Balances(db,tx,character);
        var after=new Dictionary<int,long>(before);
        foreach(var r in rewards.Where(r=>r.Type==1))after[r.SubType]=checked(after[r.SubType]+r.Value);
        var items=rewards.Where(r=>r.Type==2).GroupBy(r=>r.SubType).Select(g=>(Id:g.Key,Count:g.Sum(x=>x.Value))).OrderBy(x=>x.Id).ToArray();
        if(items.Length>0 && _items is null)return Deny("item-rewards-unavailable",kind,id,before,scoreBefore);
        var changes=new List<NativeItemCountChange>();
        foreach(var (itemId,count) in items)
        {
            long have=0;
            using(var c=Cmd(db,tx,"SELECT item_count,expire_raw FROM native_item_state WHERE character_id=$1 AND item_id=$2",character,itemId))
            using(var r=c.ExecuteReader())
                if(r.Read())
                {
                    if(!r.IsDBNull(1))return Deny("unknown-item-expiry",kind,id,before,scoreBefore);
                    have=r.GetInt64(0);
                }
            changes.Add(new(itemId,have,checked(have+count)));
        }
        var key=items.Length>0?OperationKey(kind,id,period,character):null;
        var troops=new List<object>();var troopsChanged=false;
        void Apply()
        {
            foreach(var (type,name) in Wallet.Where(w=>after[w.Type]!=before[w.Type]))
                if(Exec(db,tx,"UPDATE resources SET amount=$3 WHERE character_id=$1 AND kind=$2 AND amount=$4",character,name,after[type],before[type])!=1 &&
                   Exec(db,tx,"INSERT INTO resources(character_id,kind,amount) SELECT $1,$2,$3 WHERE NOT EXISTS(SELECT 1 FROM resources WHERE character_id=$1 AND kind=$2)",character,name,after[type])!=1)
                    throw new InvalidDataException("Owned resource balance changed during quest reward");
            checkpoint?.Invoke("after-resources");
            // Troop rewards: T1 units in the existing training roster tables; others are recorded as not paid.
            foreach(var r in rewards.Where(r=>r.Type==3))
            {
                var paid=r.SubType==1
                    ?Exec(db,tx,"UPDATE armies SET unit_count=unit_count+$2 WHERE character_id=$1 AND unit_id=1",character,r.Value)==1
                    :r.SubType is 2 or 3 or 4 && Exists(db,tx,"native_training_unit_stock") &&
                     Exec(db,tx,"INSERT INTO native_training_unit_stock(character_id,unit_id,unit_count) VALUES($1,$2,$3) ON CONFLICT(character_id,unit_id) DO UPDATE SET unit_count=native_training_unit_stock.unit_count+EXCLUDED.unit_count",character,r.SubType,r.Value)==1
                    // Integration wave2: units above T1 go to the local-troops-v1 stock when that rule is installed.
                    || r.SubType>4 && Exists(db,tx,"local_troop_stock") &&
                     Exec(db,tx,"INSERT INTO local_troop_stock(character_id,unit_id,unit_count) VALUES($1,$2,$3) ON CONFLICT(character_id,unit_id) DO UPDATE SET unit_count=local_troop_stock.unit_count+EXCLUDED.unit_count",character,r.SubType,r.Value)==1;
                troopsChanged|=paid;troops.Add(new{Unit=r.SubType,Count=r.Value,Paid=paid});
            }
            Exec(db,tx,"""
                INSERT INTO local_quest_claims(character_id,quest_kind,quest_id,period,account_id,rule_revision,current_param,reward_id,rewards,score,
                 resources_before,resources_after,troops,item_operation_key,claimed_ms)
                VALUES($1,$2,$3,$4,$5,$6,$7,$8,$9::jsonb,$10,$11::jsonb,$12::jsonb,$13::jsonb,$14,$15)
                """,character,(short)kind,id,period,account,Rules.Revision,param,rewardId,JsonSerializer.Serialize(rewards),score,
                JsonSerializer.Serialize(before),JsonSerializer.Serialize(after),JsonSerializer.Serialize(troops),key,now);
            checkpoint?.Invoke("after-claim");
        }
        long eventId=0;
        if(key is not null)
        {
            var inventory=_items!.Inventory.Verify(db,tx,account,character);
            var terms=JsonSerializer.SerializeToElement(new LocalQuestRewardTerms(Rules.Revision,(int)kind,id,period,rewardId));
            var command=_items.Inventory.Command(account,character,key,inventory.Revision,now,ItemKind,changes.ToArray(),terms);
            eventId=_items.Inventory.Write(db,tx,command,Apply).ItemEventId;
            Exec(db,tx,"UPDATE local_quest_claims SET item_event_id=$2 WHERE character_id=$1 AND item_operation_key=$3",character,eventId,key);
        }
        else Apply();
        return new(true,false,"claimed",kind,id,param,after,!after.SequenceEqual(before),eventId,troopsChanged,score,scoreBefore+score);
    }
}
