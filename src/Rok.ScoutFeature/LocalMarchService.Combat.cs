using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Npgsql;
using Rok.Persistence;

// Own rules local-combat-v1 (docs/local-rules/combat.md): barbarians on the shared
// world register (WP-5), action points, the battle calculator (WP-6) and battle
// reports (WP-7) on top of the local-marches-v1 engine. Every state change of a
// battle writes the battle row, the march, the barbarian, the register objects
// and one local_march_events row in ONE transaction; rewards, commander
// experience and the report mail follow after the commit (idempotent keys).
public sealed record LocalBarbarian(long Id,int RowId,int Level,double X,double Y,Dictionary<int,long> Units,Dictionary<int,long> MaxUnits,
    string State,long? MarchId,string Origin,long CreatedMs,long ExpiresMs);
public sealed record LocalCombatBattle(long Id,long MarchId,long Account,long Character,long BarbarianId,int BarbarianRow,int Level,int ApCost,string ApState,
    string State,long StartMs,int StartTick,long NextTickMs,int Ticks,long EndMs,int EndTick,double PosX,double PosY,double BarX,double BarY,
    Dictionary<int,long> PlayerStart,Dictionary<int,long> PlayerUnits,Dictionary<int,long> PlayerWounded,Dictionary<int,long> PlayerDead,double PlayerPending,
    Dictionary<int,long> BarStart,Dictionary<int,long> BarUnits,double BarPending,string RewardState,LocalLoot[] RewardLoot,
    string ExpState,long ExpAmount,string ReportState,long? ReportMailId,JsonArray Heroes,long CreatedMs)
{
    // local-combat-skills-v1: rage, buffs, casts and skill damage/heal of both sides (column skill_state; null = none stored).
    public LocalSkillPair? Skills {get;init;}
}
public sealed record LocalPveInfo(double Ap,double MaxAp,double ApPerHour,int BarLevel,long SyncMs);

public sealed partial class LocalMarchService
{
    // Original .ErrorCode values (1.1.12.20): GsTargetCannotAttack, GsTargetNoFound, PVELevelLimit, PVEAPNotEnough.
    public const int TargetCannotAttack=134,TargetNoFound=186,PveLevelLimit=1021,PveApNotEnough=1022;
    public const long CombatSchemaLock=726523101,BarbarianLock=726523102;
    public const string RewardSource="local-combat";
    public LocalCombatRules? Combat {get;private set;}
    private LocalRewardGranter? _combatRewards;
    private LocalHospitalStore? _hospital;
    private LocalCommanderStore? _commanders;
    private LocalMailStore? _combatMail;
    private long _lastBarbarianRefreshMs; // 0: the first periodic call refreshes (no overflow as with MinValue)
    private bool _barbariansRebased;

    public const string CombatSchemaSql="""
        CREATE TABLE IF NOT EXISTS local_combat_players(
          character_id bigint PRIMARY KEY REFERENCES characters(id),
          ap double precision NOT NULL CHECK(ap>=0),ap_ms bigint NOT NULL,
          bar_level integer NOT NULL CHECK(bar_level>=1),kills bigint NOT NULL DEFAULT 0 CHECK(kills>=0),updated_ms bigint NOT NULL);
        CREATE TABLE IF NOT EXISTS local_barbarians(
          id bigint PRIMARY KEY CHECK(id BETWEEN 2000000000000 AND 2999999999999),
          row_id integer NOT NULL,level integer NOT NULL CHECK(level>0),
          x double precision NOT NULL,y double precision NOT NULL,
          units jsonb NOT NULL,max_units jsonb NOT NULL,
          state text NOT NULL CHECK(state IN ('alive','fighting','dead','expired')),
          march_id bigint,origin text NOT NULL,
          created_ms bigint NOT NULL,expires_ms bigint NOT NULL,updated_ms bigint NOT NULL,removed_ms bigint,
          rule_revision text NOT NULL,
          CHECK((state IN ('dead','expired'))=(removed_ms IS NOT NULL)));
        CREATE INDEX IF NOT EXISTS local_barbarians_live ON local_barbarians(level) WHERE removed_ms IS NULL;
        CREATE TABLE IF NOT EXISTS local_combat_battles(
          id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
          march_id bigint NOT NULL REFERENCES local_marches(id),
          account_id bigint NOT NULL,character_id bigint NOT NULL REFERENCES characters(id),
          barbarian_id bigint NOT NULL REFERENCES local_barbarians(id),barbarian_row integer NOT NULL,level integer NOT NULL,
          ap_cost integer NOT NULL CHECK(ap_cost>=0),ap_state text NOT NULL CHECK(ap_state IN ('paid','consumed','refunded')),
          state text NOT NULL CHECK(state IN ('marching','fighting','won','lost','retreated','cancelled')),
          start_ms bigint NOT NULL DEFAULT 0,start_tick integer NOT NULL DEFAULT 0,next_tick_ms bigint NOT NULL DEFAULT 0,ticks integer NOT NULL DEFAULT 0,
          end_ms bigint NOT NULL DEFAULT 0,end_tick integer NOT NULL DEFAULT 0,
          pos_x double precision NOT NULL DEFAULT 0,pos_y double precision NOT NULL DEFAULT 0,bar_x double precision NOT NULL,bar_y double precision NOT NULL,
          player_start jsonb NOT NULL DEFAULT '{}',player_units jsonb NOT NULL DEFAULT '{}',player_wounded jsonb NOT NULL DEFAULT '{}',
          player_dead jsonb NOT NULL DEFAULT '{}',player_pending double precision NOT NULL DEFAULT 0,
          bar_start jsonb NOT NULL DEFAULT '{}',bar_units jsonb NOT NULL DEFAULT '{}',bar_pending double precision NOT NULL DEFAULT 0,
          hospital_result jsonb,heroes jsonb NOT NULL,
          reward_state text NOT NULL DEFAULT 'none' CHECK(reward_state IN ('none','pending','granted','skipped','failed')),
          reward_loot jsonb NOT NULL DEFAULT '[]',reward_item_event bigint NOT NULL DEFAULT 0,
          exp_state text NOT NULL DEFAULT 'none' CHECK(exp_state IN ('none','pending','granted','skipped','failed')),exp_amount bigint NOT NULL DEFAULT 0,
          report_state text NOT NULL DEFAULT 'none' CHECK(report_state IN ('none','pending','sent','skipped','failed')),report_mail_id bigint,
          rule_revision text NOT NULL,rule_json jsonb NOT NULL,created_ms bigint NOT NULL,updated_ms bigint NOT NULL);
        CREATE UNIQUE INDEX IF NOT EXISTS local_combat_battles_one_active ON local_combat_battles(march_id) WHERE state IN ('marching','fighting');
        CREATE INDEX IF NOT EXISTS local_combat_battles_due ON local_combat_battles(next_tick_ms) WHERE state='fighting';
        CREATE INDEX IF NOT EXISTS local_combat_battles_followup ON local_combat_battles(id) WHERE reward_state='pending' OR exp_state='pending' OR report_state='pending';
        DO $$
        BEGIN
          IF NOT EXISTS(SELECT 1 FROM pg_constraint WHERE conrelid='local_marches'::regclass AND conname='local_marches_state_check' AND pg_get_constraintdef(oid) LIKE '%fighting%') THEN
            ALTER TABLE local_marches DROP CONSTRAINT IF EXISTS local_marches_state_check;
            ALTER TABLE local_marches ADD CONSTRAINT local_marches_state_check CHECK(state IN ('moving','gathering','returning','stationed','fighting','done'));
          END IF;
          IF NOT EXISTS(SELECT 1 FROM pg_constraint WHERE conrelid='local_marches'::regclass AND conname='local_marches_purpose_check' AND pg_get_constraintdef(oid) LIKE '%attack%') THEN
            ALTER TABLE local_marches DROP CONSTRAINT IF EXISTS local_marches_purpose_check;
            ALTER TABLE local_marches ADD CONSTRAINT local_marches_purpose_check CHECK(purpose IN ('gather','station','home','attack'));
          END IF;
        END $$;
        ALTER TABLE local_combat_battles ADD COLUMN IF NOT EXISTS skill_state jsonb;
        """;

    // Switches local-combat-v1 on for this march engine (additive, idempotent schema).
    public void EnableCombat(LocalCombatRules rules,LocalRewardGranter? rewards,LocalHospitalStore? hospital,LocalCommanderStore? commanders,LocalMailStore? mail)
    {
        Combat=rules;_combatRewards=rewards;_hospital=hospital;_commanders=commanders;_combatMail=rules.Settings.ReportMail?mail:null;
        if(mail is not null)mail.BodyRepair=LocalBattleReportRepair.From(rules).Repair; // stored reports with hero_Hero row IDs
        Run(db=>
        {
            using var tx=db.BeginTransaction();
            Exec(db,tx,"SELECT pg_advisory_xact_lock($1)",CombatSchemaLock);
            Exec(db,tx,CombatSchemaSql);tx.Commit();return 0;
        });
    }
    private LocalCombatRules C=>Combat??throw new InvalidOperationException("local-combat-v1 is disabled");

    // ---------------------------------------------------------------- action points / barbarian level (PVEInfo 8031)
    private (double Ap,long ApMs,int BarLevel) PlayerState(NpgsqlConnection db,NpgsqlTransaction tx,long character,long now)
    {
        Exec(db,tx,"INSERT INTO local_combat_players(character_id,ap,ap_ms,bar_level,kills,updated_ms) VALUES($1,$2,$3,1,0,$3) ON CONFLICT DO NOTHING",character,C.MaxAp,now);
        using var c=Cmd(db,tx,"SELECT ap,ap_ms,bar_level FROM local_combat_players WHERE character_id=$1 FOR UPDATE",character);
        using var r=c.ExecuteReader();r.Read();return(r.GetDouble(0),r.GetInt64(1),r.GetInt32(2));
    }
    public LocalPveInfo PveInfo(long character)=>Run(db=>
    {
        using var tx=db.BeginTransaction();var now=NowMs;
        var (ap,apMs,bar)=PlayerState(db,tx,character,now);tx.Commit();
        return new LocalPveInfo(C.ApAt(ap,apMs,now),C.MaxAp,C.ApPerHour,bar,now);
    });
    public Dictionary<string,object?> PveInfoFields(LocalPveInfo p)=>new()
        {["AP"]=(float)p.Ap,["MaxAP"]=(float)p.MaxAp,["APSpeed"]=(float)p.ApPerHour,["BarLevel"]=p.BarLevel,["LastSyncTimeStamp"]=p.SyncMs};
    // Own rule local-item-use-v1: action point items (items_items OpType 17, OpValue AP each) inside the caller's
    // item transaction. Regeneration up to now is settled first; the result may exceed MaxAP (the client confirms
    // the overflow with LC_OTHER_NOTICE_AP_FULL_01 and regeneration stops above MaxAP, as in ApAt).
    public (double Before,double After) AddActionPoints(NpgsqlConnection db,NpgsqlTransaction tx,long character,double add)
    {
        if(add<=0 || double.IsNaN(add) || double.IsInfinity(add))throw new ArgumentOutOfRangeException(nameof(add));
        var now=NowMs;var (ap,apMs,_)=PlayerState(db,tx,character,now);var before=C.ApAt(ap,apMs,now);
        SetAp(db,tx,character,before+add,now);return(before,before+add);
    }
    // Own rule local-hero-travel-v1: hero travel spends action points inside the caller's commander transaction
    // (regeneration up to now settled first). Not enough AP: null, nothing written.
    public (double Before,double After)? SpendActionPoints(NpgsqlConnection db,NpgsqlTransaction tx,long character,double cost)
    {
        if(cost<=0 || double.IsNaN(cost) || double.IsInfinity(cost))throw new ArgumentOutOfRangeException(nameof(cost));
        var now=NowMs;var (ap,apMs,_)=PlayerState(db,tx,character,now);var before=C.ApAt(ap,apMs,now);
        if(before<cost)return null;
        SetAp(db,tx,character,before-cost,now);return(before,before-cost);
    }
    private void SetAp(NpgsqlConnection db,NpgsqlTransaction tx,long character,double ap,long now)
        =>Exec(db,tx,"UPDATE local_combat_players SET ap=$2,ap_ms=$3,updated_ms=$3 WHERE character_id=$1",character,Math.Max(0,ap),now);

    // ---------------------------------------------------------------- targets (called from ResolveTarget/Dispatch/Redirect)
    private Target ResolveNpcTarget(NpgsqlConnection db,NpgsqlTransaction tx,long character,long targetId)
    {
        if(Combat is null)return new(CannotMoveToTarget);
        var b=Barbarian(db,tx,targetId,false);
        if(b is null || b.State is "dead" or "expired" || b.ExpiresMs<=NowMs)return new(TargetNoFound);
        if(b.State=="fighting" && !MultiAttack)return new(TargetCannotAttack); // own rule: one attacker at a time (local-world-pve-v1 multiAttack: several)
        if(C.ByRowId(b.RowId) is not { } row)return new(TargetNoFound);
        var now=NowMs;var (ap,apMs,bar)=PlayerState(db,tx,character,now);
        if(b.Level>bar)return new(PveLevelLimit);
        if(C.ApAt(ap,apMs,now)<row.CostAp)return new(PveApNotEnough);
        return new(Ok,"attack",b.Id,b.X,b.Y);
    }
    // The troop stops attackDistance short of the barbarian, on the line from its start.
    private Target Approach(Target t,double fromX,double fromY)
    {
        if(t.Purpose!="attack" || Combat is null)return t;
        var d=WorldCastlePlacement.Distance(fromX,fromY,t.X,t.Y);var gap=C.Settings.AttackDistance;
        if(d<=gap || gap<=0)return t;
        var (x,y)=Clamp((t.X+(fromX-t.X)/d*gap,t.Y+(fromY-t.Y)/d*gap));
        return t with{X=x,Y=y};
    }
    // AP is charged when the march leaves (own rule); battle row 'marching'.
    private void ChargeAttack(NpgsqlConnection db,NpgsqlTransaction tx,LocalMarch m,long barbarianId,long now)
    {
        var b=Barbarian(db,tx,barbarianId,true)??throw new LocalMarchDeniedException(TargetNoFound);
        var row=C.ByRowId(b.RowId)??throw new LocalMarchDeniedException(TargetNoFound);
        var (ap,apMs,_)=PlayerState(db,tx,m.Character,now);
        var current=C.ApAt(ap,apMs,now);
        if(current<row.CostAp)throw new LocalMarchDeniedException(PveApNotEnough);
        SetAp(db,tx,m.Character,current-row.CostAp,now);
        var rule=JsonSerializer.Serialize(new{revision=C.Revision,tickMs=C.Settings.TickMs,maxTicks=C.Settings.MaxTicks,perSqrt=C.Settings.DamagePerSqrtUnit,
            playerFactor=C.Settings.PlayerDamageFactor,npcFactor=C.Settings.NpcDamageFactor,heroBonus=C.Settings.HeroLevelAttackBonus,costAp=row.CostAp,killExp=row.KillExp});
        Exec(db,tx,"""
            INSERT INTO local_combat_battles(march_id,account_id,character_id,barbarian_id,barbarian_row,level,ap_cost,ap_state,state,bar_x,bar_y,heroes,rule_revision,rule_json,created_ms,updated_ms)
            VALUES($1,$2,$3,$4,$5,$6,$7,'paid','marching',$8,$9,$10::jsonb,$11,$12::jsonb,$13,$13)
            """,m.Id,m.Account,m.Character,b.Id,b.RowId,b.Level,row.CostAp,b.X,b.Y,HeroesJson(m.Heroes),C.Revision,rule,now);
        Event(db,tx,m,"pve",now);
    }
    // Recall/redirect/stop of an attack march: before the battle AP is refunded; during the battle the troop retreats.
    private LocalMarch AbortAttack(NpgsqlConnection db,NpgsqlTransaction tx,LocalMarch m,long now)
    {
        if(Combat is null || ActiveBattle(db,tx,m.Id) is not { } battle)return m;
        if(battle.State=="marching"){CancelBattle(db,tx,m,battle,now);return m with{Purpose="station"};}
        return EndBattle(db,tx,battle,m,"retreated",now,now,goHome:false) with{Purpose="station"};
    }
    private void CancelBattle(NpgsqlConnection db,NpgsqlTransaction tx,LocalMarch m,LocalCombatBattle battle,long now)
    {
        var refund=C.Settings.RefundApWithoutBattle && battle.ApState=="paid";
        if(refund)
        {
            var (ap,apMs,_)=PlayerState(db,tx,m.Character,now);
            SetAp(db,tx,m.Character,C.ApAt(ap,apMs,now)+battle.ApCost,now);
        }
        Exec(db,tx,"UPDATE local_combat_battles SET state='cancelled',ap_state=$2,end_ms=$3,updated_ms=$3 WHERE id=$1 AND state='marching'",battle.Id,refund?"refunded":battle.ApState=="paid"?"consumed":battle.ApState,now);
        Event(db,tx,m,"pve",now);
    }

    // ---------------------------------------------------------------- arrival -> battle start
    private LocalMarch ArriveAttack(NpgsqlConnection db,NpgsqlTransaction tx,LocalMarch m,long at,long now)
    {
        var battle=Combat is null?null:ActiveBattle(db,tx,m.Id);
        var b=battle is null?null:Barbarian(db,tx,battle.BarbarianId,true);
        if(battle is null || b is null || b.State!="alive" && !(MultiAttack && b.State=="fighting") || b.ExpiresMs<=at || C.ByRowId(b.RowId) is null)
        {
            if(battle is not null)CancelBattle(db,tx,m,battle,now);
            return AdvanceOne(db,tx,GoHome(db,tx,m with{Purpose="station"},m.ToX,m.ToY,at,"no-target"),now);
        }
        var fighting=m with{State="fighting",FromX=m.ToX,FromY=m.ToY,LegStartMs=at,LegEndMs=at};
        Save(db,tx,fighting,now);
        var units=m.Units.ToDictionary(u=>u.UnitId,u=>u.Count);
        var startTick=Math.Max(0,World.Tick-(int)Math.Min(int.MaxValue,(now-at)/NativeWorldClock.IntervalMs));
        Exec(db,tx,"""
            UPDATE local_combat_battles SET state='fighting',ap_state='consumed',start_ms=$2,start_tick=$3,next_tick_ms=$4,pos_x=$5,pos_y=$6,
              player_start=$7::jsonb,player_units=$7::jsonb,bar_start=$8::jsonb,bar_units=$8::jsonb,updated_ms=$9 WHERE id=$1 AND state='marching'
            """,battle.Id,at,startTick,checked(at+C.Settings.TickMs),m.ToX,m.ToY,Json(units),Json(b.Units),now);
        Exec(db,tx,"UPDATE local_barbarians SET state='fighting',march_id=$2,updated_ms=$3 WHERE id=$1 AND state='alive'",b.Id,m.Id,now);
        PutObject(db,tx,fighting,now);
        PutBarbarian(db,tx,b with{State="fighting",MarchId=m.Id},now);
        Event(db,tx,fighting,"battle-start",now);
        return fighting;
    }

    // ---------------------------------------------------------------- battle ticks (1 per TickMs)
    private sealed record CombatFrame(double X,double Y,long Owner,byte[] Bytes,long? Forget);
    public int AdvanceBattles(CancellationToken cancel=default)
    {
        if(Combat is null)return 0;
        var now=NowMs;
        var due=Read(db=>
        {
            using var c=Cmd(db,null,"SELECT id,character_id,march_id FROM local_combat_battles WHERE state='fighting' AND next_tick_ms<=$1 ORDER BY id LIMIT 100",now);
            using var r=c.ExecuteReader();var list=new List<(long Id,long Character,long March)>();
            while(r.Read())list.Add((r.GetInt64(0),r.GetInt64(1),r.GetInt64(2)));return list;
        });
        var ticks=0;
        foreach(var (id,character,marchId) in due)
        {
            if(cancel.IsCancellationRequested)break;
            var frames=new List<CombatFrame>();
            (long Character,int Level,long Battle)? kill=null; // local-alliance-ext-v1: barbarian gift hook after the commit
            var applied=Run(db=>
            {
                kill=null;
                using var tx=db.BeginTransaction();
                PvpGate(db,tx); // local-pvp-v1: same gate as every march transaction
                // Lock order as every march command: character -> march -> battle -> barbarian.
                if(Scalar(db,tx,"SELECT id FROM characters WHERE id=$1 FOR UPDATE",character) is not long){tx.Rollback();return 0;}
                var m=Marches(db,tx,"m.id=$1 FOR UPDATE OF m",marchId).SingleOrDefault();
                var battle=Battles(db,tx,"id=$1 AND state='fighting' FOR UPDATE",id).SingleOrDefault();
                if(m is null || battle is null || m.State!="fighting"){tx.Rollback();return 0;}
                var b=Barbarian(db,tx,battle.BarbarianId,true)!;
                var n=0;var t=NowMs;
                // local-world-pve-v1 multiAttack: every battle on this barbarian fights the shared remaining troops
                // (local_barbarians.units); a barbarian killed by another attacker ends this battle as won at once.
                if(MultiAttack)
                {
                    battle=battle with{BarUnits=battle.BarStart.Keys.ToDictionary(k=>k,k=>b.Units.GetValueOrDefault(k))};
                    if(b.State=="dead" || battle.BarUnits.Values.Sum()<=0)
                    {
                        SaveBattle(db,tx,battle,t);EndBattle(db,tx,battle,m,"won",Math.Min(t,battle.NextTickMs),t,goHome:true);
                        tx.Commit();kill=(m.Character,battle.Level,battle.Id);return 1;
                    }
                }
                var cityBuffs=C.CombatBuffs(db,tx,m.Character); // local-item-buffs-v1 (combat.battle.cityBuffs)
                // local-formation-combat-v1 (formation.combatBonus): formation and worn war books of the leading commander.
                var formation=LocalFormationCombat.Current?.Read(db,tx,m.Character,m.Heroes.Single(h=>h.Label==1).HeroId);
                // local-combat-skills-v1 (combat.skills): active/passive skills and talents of the march commanders.
                var loadout=C.Skills?.Read(db,tx,m.Character,m.Heroes.Single(h=>h.Label==1).HeroId,m.Heroes.FirstOrDefault(h=>h.Label==2)?.HeroId??0);
                while(battle.State=="fighting" && battle.NextTickMs<=t && n<120)
                {
                    (battle,var frame)=TickOnce(battle,m,cityBuffs,formation,loadout);n++;
                    frames.AddRange(frame);
                    var outcome=battle.BarUnits.Values.Sum()<=0?"won":battle.PlayerUnits.Values.Sum()<=0?"lost":battle.Ticks>=C.Settings.MaxTicks?"retreated":null;
                    if(outcome is null)continue;
                    var at=battle.NextTickMs-C.Settings.TickMs;
                    SaveBattle(db,tx,battle,t);
                    EndBattle(db,tx,battle,m,outcome,at,t,goHome:true);
                    if(outcome=="won")frames.Add(new(b.X,b.Y,m.Character,_protocol.Frame("ApiCharDisappearNtf",new Dictionary<string,object?>
                    {
                        ["CharId"]=b.Id,["Tick"]=World.Tick,["Dead"]=true,["Immediate"]=false,["PlayerId"]=(long)LocalCombatRules.NpcPlayer,
                        ["Pos"]=Pos(b.X,b.Y),["DeadAnima"]=true,["SquareBeKilled"]=true
                    }),b.Id));
                    // local-battle-report-skin-v1: banner of the winner's battle-report skin (1015) to the views of the battle.
                    if(outcome=="won" && BattleReportFrame(m.Character,m.Id,1,Math.Max(0,battle.BarStart.Values.Sum()-battle.BarUnits.Values.Sum())) is { } report)
                        frames.Add(new(battle.PosX,battle.PosY,m.Character,report,null));
                    battle=battle with{State=outcome};
                }
                if(battle.State=="fighting")
                {
                    SaveBattle(db,tx,battle,t);
                    if(MultiAttack)Exec(db,tx,"UPDATE local_barbarians SET units=$2::jsonb,updated_ms=$3 WHERE id=$1",b.Id,Json(battle.BarUnits),t);
                    PutObject(db,tx,m with{Units=Healthy(battle)},t);
                    PutBarbarian(db,tx,b with{Units=battle.BarUnits},t);
                }
                tx.Commit();
                if(battle.State=="won")kill=(m.Character,battle.Level,battle.Id);
                return n;
            });
            ticks+=applied;
            // local-alliance-ext-v1 (alliance.md, gifts): one call per won battle after the commit; the gift
            // key barbarian:<battle id> keeps the alliance gifts idempotent per member.
            if(kill is { } won && LocalAllianceHooks.BarbarianKilled is { } barbarianKilled)
            {
                try{barbarianKilled(won.Character,won.Level,won.Battle.ToString(CultureInfo.InvariantCulture));}
                catch(Exception e) when(e is NpgsqlException or InvalidDataException or ArgumentException or InvalidOperationException)
                {_logger?.LogWarning("Alliance barbarian gift not created: {Error} {Reason}",e.GetType().Name,e.Message);}
            }
            foreach(var f in frames)World.Broadcast(f.X,f.Y,f.Owner,f.Bytes,f.Forget);
        }
        return ticks;
    }
    private static LocalMarchUnitCount[] Healthy(LocalCombatBattle b)=>b.PlayerUnits.Where(p=>p.Value>0).OrderBy(p=>p.Key).Select(p=>new LocalMarchUnitCount(p.Key,p.Value)).ToArray();
    private (LocalCombatBattle Battle,List<CombatFrame> Frames) TickOnce(LocalCombatBattle battle,LocalMarch m,IReadOnlyDictionary<int,double>? cityBuffs=null,
        LocalFormationBonus? formation=null,LocalSkillLoadout? loadout=null)
    {
        var row=C.ByRowId(battle.BarbarianRow)!;
        var heroLevel=m.Heroes.Single(h=>h.Label==1).Level;
        // local-combat-skills-v1: skill state of both sides travels in the battle row (skill_state); null = skills off.
        var skills=C.Skills is null?null:battle.Skills??new LocalSkillPair();
        var step=C.Step(row,battle.PlayerUnits,battle.PlayerWounded,battle.BarUnits,battle.BarStart,battle.BarPending,battle.PlayerPending,battle.Ticks+1,heroLevel,
            cityBuffs,formation,skills,loadout,skills is null?null:C.Skills!.Npc(row.HeroId,row.HeroStar));
        var next=battle with{BarUnits=step.Bar,PlayerUnits=step.Healthy,PlayerWounded=step.Wounded,BarPending=step.BarPending,PlayerPending=step.PlayerPending,
            Ticks=battle.Ticks+1,NextTickMs=checked(battle.NextTickMs+C.Settings.TickMs),Skills=step.Skills};
        var tick=World.Tick;
        var frames=new List<CombatFrame>
        {
            new(battle.BarX,battle.BarY,m.Character,AttackFrame(m.Id,battle.BarbarianId,battle.BarX,battle.BarY,battle.PosX,battle.PosY,step.BarLoss,step.PlayerLoss,
                step.PlayerCast,step.EnemyCast,tick),null),
            new(battle.BarX,battle.BarY,m.Character,FightFrame(m.Id,battle.PosX,battle.PosY,battle.BarX,battle.BarY,1f,step.Healthy,battle.PlayerStart,tick,step.Skills?.P),null),
            new(battle.BarX,battle.BarY,m.Character,FightFrame(battle.BarbarianId,battle.BarX,battle.BarY,battle.PosX,battle.PosY,row.Radius,step.Bar,battle.BarStart,tick,step.Skills?.E),null)
        };
        return(next,frames);
    }
    // AttackNtf 1016 of one tick. local-combat-skills-v1: a cast of either side is announced in CastSkills (HeroId, skill_Skill Id,
    // target) and its skill damage/heal in SkillAttacks (Damages/Heals); AttackNtf.Damage/CounterDamage keep the normal-attack part.
    private byte[] AttackFrame(long attacker,long defender,double x,double y,double ax,double ay,long damage,long counter,LocalSkillCast? own,LocalSkillCast? foe,int tick)
        =>AttackFrame(attacker,defender,x,y,ax,ay,damage,counter,own is null?[]:[own],foe is null?[]:[foe],tick);
    private byte[] AttackFrame(long attacker,long defender,double x,double y,double ax,double ay,long damage,long counter,
        IReadOnlyList<LocalSkillCast> own,IReadOnlyList<LocalSkillCast> foe,int tick)
    {
        // Skill share of the whole losses of this tick (rounded skill damage, never more than the tick's losses).
        var ownPart=Math.Min(damage,own.Sum(c=>(long)Math.Round(c.Damage)));var foePart=Math.Min(counter,foe.Sum(c=>(long)Math.Round(c.Damage)));
        var casts=new List<object>();var attacks=new List<object>();
        long ownLeft=ownPart,foeLeft=foePart;
        void Add(LocalSkillCast c,long caster,long target,ref long left)
        {
            var part=Math.Min(left,(long)Math.Round(c.Damage));left-=part;
            casts.Add(new Dictionary<string,object?>{["HeroId"]=c.HeroId,["Skill"]=c.Skill.Class,["Defender"]=target});
            attacks.Add(new Dictionary<string,object?>
            {
                ["SkillId"]=c.Skill.Class,["HeroId"]=c.HeroId,
                ["Damages"]=c.DamageMultiplier>0?new object[]{new Dictionary<string,object?>{["Defender"]=target,["DamageCnt"]=part}}:Array.Empty<object>(),
                ["Heals"]=c.HealMultiplier>0?new object[]{new Dictionary<string,object?>{["Defender"]=caster,["HealCnt"]=c.Healed}}:Array.Empty<object>(),
                ["Effects"]=Array.Empty<object>()
            });
        }
        foreach(var c in own)Add(c,attacker,defender,ref ownLeft);
        foreach(var c in foe)Add(c,defender,attacker,ref foeLeft);
        return _protocol.Frame("ApiAttackNtf",new Dictionary<string,object?>
        {
            ["Attacker"]=attacker,["Defender"]=defender,["Pos"]=Pos(x,y),["Damage"]=(int)Math.Min(int.MaxValue,damage-ownPart),
            ["CounterDamage"]=(int)Math.Min(int.MaxValue,counter-foePart),["SkillAttacks"]=attacks.ToArray(),["CastSkills"]=casts.ToArray(),
            // local-attack-tick-v1: the client buffers AttackNtf by Tick and applies it on the TickNtf of that tick
            // (WorldMgr:OnAtkNtf/ApplyAttackNtfs); frames are pushed at once, so name the next tick, never one already announced.
            ["Tick"]=tick+1,["AtkPos"]=Pos(ax,ay)
        });
    }
    // SquareFightNtf 1082: current troop counts of one square in the fight.
    private byte[] FightFrame(long id,double x,double y,double tx,double ty,float radius,IReadOnlyDictionary<int,long> units,IReadOnlyDictionary<int,long> start,int tick,
        LocalSkillState? skill=null)
    {
        var (dx,dy)=(tx-x,ty-y);var len=Math.Sqrt(dx*dx+dy*dy);
        // local-combat-skills-v1: HeroRage of the side (rage cost of its active skill as Max); without skills 0/1000 as before.
        var rage=skill is {RageMax:>0}?new Dictionary<string,object?>{["Cur"]=(long)Math.Floor(skill.Rage),["Max"]=(long)Math.Round(skill.RageMax)}
            :new Dictionary<string,object?>{["Cur"]=0L,["Max"]=1000L};
        return _protocol.Frame("ApiSquareFightNtf",new Dictionary<string,object?>
        {
            ["CharId"]=id,["FightInfo"]=new Dictionary<string,object?>{["Rage"]=rage},
            ["Radius"]=radius,["Pos"]=Pos(x,y),["Dir"]=len>0.001?Pos(dx/len,dy/len):Pos(1,0),["CaptainTroopId"]=id,
            ["Troops"]=new object[]{new Dictionary<string,object?>{["Id"]=id,["Units"]=start.OrderBy(p=>p.Key).Select(p=>(object)new Dictionary<string,object?>
                {["UnitId"]=p.Key,["Count"]=(int)Math.Min(int.MaxValue,units.GetValueOrDefault(p.Key)),["MaxCount"]=(int)Math.Min(int.MaxValue,p.Value)}).ToArray()}},
            ["Tick"]=tick,["HateList"]=Array.Empty<object>(),["WatchList"]=Array.Empty<object>()
        });
    }
    private void SaveBattle(NpgsqlConnection db,NpgsqlTransaction tx,LocalCombatBattle b,long now)
    {
        if(Exec(db,tx,"""
            UPDATE local_combat_battles SET ticks=$2,next_tick_ms=$3,player_units=$4::jsonb,player_wounded=$5::jsonb,player_pending=$6,bar_units=$7::jsonb,bar_pending=$8,updated_ms=$9,
              skill_state=$10::jsonb
            WHERE id=$1 AND state='fighting'
            """,b.Id,b.Ticks,b.NextTickMs,Json(b.PlayerUnits),Json(b.PlayerWounded),b.PlayerPending,Json(b.BarUnits),b.BarPending,now,
            (object?)b.Skills?.Json()??DBNull.Value)!=1)
            throw new InvalidDataException("Battle row changed");
    }

    // Battle end in the tick transaction: survivors stay on the march, wounded go to
    // the hospital (overflow dies), the barbarian dies or recovers, follow-ups pending.
    private LocalMarch EndBattle(NpgsqlConnection db,NpgsqlTransaction tx,LocalCombatBattle battle,LocalMarch m,string outcome,long at,long now,bool goHome)
    {
        var row=C.ByRowId(battle.BarbarianRow)!;
        var b=Barbarian(db,tx,battle.BarbarianId,true)!;
        foreach(var u in m.Units)
        {
            var left=battle.PlayerUnits.GetValueOrDefault(u.UnitId);
            if(left<=0)Exec(db,tx,"DELETE FROM local_march_units WHERE march_id=$1 AND unit_id=$2",m.Id,u.UnitId);
            else if(left!=u.Count)Exec(db,tx,"UPDATE local_march_units SET unit_count=$3 WHERE march_id=$1 AND unit_id=$2",m.Id,u.UnitId,left);
        }
        var wounded=battle.PlayerWounded.Where(p=>p.Value>0).Select(p=>(Unit:p.Key,Count:p.Value)).ToArray();
        var dead=new Dictionary<int,long>();
        string? hospital=null;
        if(wounded.Length>0)
        {
            if(_hospital is not null)
            {
                var results=_hospital.AddWounded(db,tx,m.Character,wounded,"local-combat:"+battle.Id.ToString(CultureInfo.InvariantCulture));
                foreach(var r in results)if(r.Died>0)dead[r.UnitId]=r.Died;
                hospital=JsonSerializer.Serialize(results);
            }
            else foreach(var (u,c) in wounded)dead[u]=c; // without local-hospital-v1 the wounded are lost (own rule)
        }
        var admitted=battle.PlayerWounded.ToDictionary(p=>p.Key,p=>p.Value-dead.GetValueOrDefault(p.Key));
        var won=outcome=="won";
        var rewards=won && _combatRewards is not null?"pending":"skipped";
        var exp=won && C.Settings.KillExp && _commanders is not null && row.KillExp>0?"pending":"skipped";
        var report=_combatMail is not null?"pending":"skipped";
        Exec(db,tx,"""
            UPDATE local_combat_battles SET state=$2,end_ms=$3,end_tick=start_tick+ticks,player_wounded=$4::jsonb,player_dead=$5::jsonb,hospital_result=$6::jsonb,
              reward_state=$7,exp_state=$8,exp_amount=$9,report_state=$10,updated_ms=$11 WHERE id=$1 AND state='fighting'
            """,battle.Id,outcome,at,Json(admitted),Json(dead),(object?)hospital??DBNull.Value,rewards,exp,exp=="pending"?row.KillExp:0L,report,now);
        if(won)
        {
            Exec(db,tx,"UPDATE local_barbarians SET state='dead',units='{}'::jsonb,march_id=NULL,removed_ms=$2,updated_ms=$2 WHERE id=$1",b.Id,now);
            if(WorldObjectRegistry.Get(db,tx,b.Id) is not null)WorldObjectRegistry.Remove(db,tx,b.Id);
            var (_,_,bar)=PlayerState(db,tx,m.Character,now);
            Exec(db,tx,"UPDATE local_combat_players SET bar_level=$2,kills=kills+1,updated_ms=$3 WHERE character_id=$1",
                m.Character,Math.Max(bar,Math.Min(C.MaxLevel,battle.Level+1)),now);
            BarbarianWon?.Invoke(db,tx,m.Character,battle.Level,battle.Id,now); // local-kvk-3: honour for kills in the Lost Kingdom
        }
        else if(MultiAttack && Scalar(db,tx,"SELECT march_id FROM local_combat_battles WHERE barbarian_id=$1 AND state='fighting' AND id<>$2 ORDER BY id LIMIT 1",b.Id,battle.Id) is long still)
        {
            // local-world-pve-v1 multiAttack: other attackers are still fighting; the barbarian keeps its remaining troops.
            Exec(db,tx,"UPDATE local_barbarians SET state='fighting',units=$2::jsonb,march_id=$3,updated_ms=$4 WHERE id=$1",b.Id,Json(battle.BarUnits),still,now);
            PutBarbarian(db,tx,b with{State="fighting",MarchId=still,Units=battle.BarUnits},now);
        }
        else
        {
            // Own rule: a barbarian that survives recovers completely (barbarian_Barbarian.Recover=1).
            var units=C.Settings.BarbarianRecovers && row.Recover?b.MaxUnits:battle.BarUnits;
            Exec(db,tx,"UPDATE local_barbarians SET state='alive',units=$2::jsonb,march_id=NULL,updated_ms=$3 WHERE id=$1",b.Id,Json(units),now);
            PutBarbarian(db,tx,b with{State="alive",MarchId=null,Units=units},now);
        }
        var survivors=Healthy(battle);
        var updated=m with{Units=survivors};
        Event(db,tx,updated,"battle-end:"+battle.Id.ToString(CultureInfo.InvariantCulture),now);
        Audit(db,tx,m.Character,"local_combat_"+outcome,$"battle:{battle.Id},march:{m.Id},barbarian:{b.Id},level:{battle.Level},ticks:{battle.Ticks},wounded:{wounded.Sum(w=>w.Count)},dead:{dead.Values.Sum()}",now);
        if(survivors.Length==0)
        {
            // Every unit is wounded or dead: the troop leaves the map at once.
            if(Exec(db,tx,"UPDATE local_marches SET state='done',credited_ms=$2,updated_ms=$2,report_state='none' WHERE id=$1 AND state<>'done'",m.Id,now)!=1)
                throw new InvalidDataException("March settlement state changed");
            if(WorldObjectRegistry.Get(db,tx,m.Id) is not null)WorldObjectRegistry.Remove(db,tx,m.Id);
            Event(db,tx,updated,"home",now);
            return updated with{State="done"};
        }
        return goHome?GoHome(db,tx,updated with{Purpose="station"},m.ToX,m.ToY,at,"battle-"+outcome):updated;
    }

    // ---------------------------------------------------------------- follow-ups after the commit
    // Kill reward (LocalRewardGranter, key barbarian:<battle>), commander experience
    // (local_commander_ops key) and the report mail (dedupe key), each exactly once.
    public int SettleCombatFollowUps()
    {
        if(Combat is null)return 0;
        var pending=Read(db=>Battles(db,null,"(reward_state='pending' OR exp_state='pending' OR report_state='pending') ORDER BY id LIMIT 50"));
        var done=0;
        foreach(var battle in pending)
        {
            try
            {
                var b=battle;
                if(b.RewardState=="pending")b=GrantKillReward(b);
                if(b.ExpState=="pending")b=GrantKillExperience(b);
                if(b.ReportState=="pending" && b.RewardState!="pending" && b.ExpState!="pending")SendBattleReport(b);
                done++;
            }
            catch(Exception e) when(e is NpgsqlException or InvalidDataException or ArgumentException or InvalidOperationException or KeyNotFoundException or UnauthorizedAccessException)
            {_logger?.LogWarning("Combat follow-up retained for retry: {Error} {Reason}",e.GetType().Name,e.Message);}
        }
        return done;
    }
    private LocalCombatBattle GrantKillReward(LocalCombatBattle b)
    {
        var row=C.ByRowId(b.BarbarianRow)!;
        var loot=C.KillLoot(row,b.Id,l=>_combatRewards!.Admitted(l));
        var key="barbarian:"+b.Id.ToString(CultureInfo.InvariantCulture);
        var result=loot.Length==0?new LocalRewardResult(true,"empty",[],0,false):
            _combatRewards!.Grant(b.Account,b.Character,RewardSource,key,loot,meta:new{battle=b.Id,barbarian=b.BarbarianId,row=row.Id,rule=C.Revision});
        var granted=result.Success?loot:[];
        if(!result.Success)_logger?.LogWarning("Barbarian kill reward not granted: {Reason}",result.Reason);
        var state=result.Success?"granted":"failed";
        Run(db=>
        {
            using var tx=db.BeginTransaction();
            Exec(db,tx,"UPDATE local_combat_battles SET reward_state=$2,reward_loot=$3::jsonb,reward_item_event=$4,updated_ms=$5 WHERE id=$1 AND reward_state='pending'",
                b.Id,state,JsonSerializer.Serialize(granted),result.ItemEventId,NowMs);
            RawEvent(db,tx,b.Character,b.MarchId,"reward:"+b.Id.ToString(CultureInfo.InvariantCulture),NowMs);
            tx.Commit();return 0;
        });
        return b with{RewardState=state,RewardLoot=granted};
    }
    private LocalCombatBattle GrantKillExperience(LocalCombatBattle b)
    {
        var key="local-combat-exp-"+b.Id.ToString(CultureInfo.InvariantCulture);
        var ids=b.Heroes.Select(h=>h!["HeroId"]!.GetValue<int>()).ToArray();
        var known=Read(db=>Scalar(db,null,"SELECT to_regclass('local_commander_ops') IS NOT NULL") is true &&
            Scalar(db,null,"SELECT EXISTS(SELECT 1 FROM local_commander_ops WHERE character_id=$1 AND operation_key=$2)",b.Character,key) is true);
        var state="granted";
        if(!known)
        {
            try{_commanders!.GrantKillExperience(b.Account,b.Character,key,ids,b.ExpAmount);}
            catch(LocalCommanderDeniedException e){state="skipped";_logger?.LogInformation("Kill experience skipped: {Reason}",e.Message);}
        }
        Run(db=>
        {
            using var tx=db.BeginTransaction();
            Exec(db,tx,"UPDATE local_combat_battles SET exp_state=$2,updated_ms=$3 WHERE id=$1 AND exp_state='pending'",b.Id,state,NowMs);
            RawEvent(db,tx,b.Character,b.MarchId,"hero:"+b.Id.ToString(CultureInfo.InvariantCulture),NowMs);
            tx.Commit();return 0;
        });
        return b with{ExpState=state};
    }
    private void SendBattleReport(LocalCombatBattle b)
    {
        var body=Encoding.UTF8.GetBytes(BattleReportJson(b).ToJsonString());
        var mail=_combatMail!.SendReport(b.Character,"Battle",body,"",null,"local-combat:"+b.Id.ToString(CultureInfo.InvariantCulture));
        Run(db=>Exec(db,null,"UPDATE local_combat_battles SET report_state='sent',report_mail_id=$2,updated_ms=$3 WHERE id=$1 AND report_state='pending'",b.Id,mail,NowMs));
    }

    // Battle report body (mail Type "Battle", JSON) as read by the original client:
    // MailHandler.netMailAdjustBattle -> body.content = DecodeJson(Body); BattleReport.ls
    // InitBattleDatas/SetBattleDetailInfo/SetAwards; MailHelper.GetBattleReportType.
    public JsonObject BattleReportJson(LocalCombatBattle b)
    {
        var row=C.ByRowId(b.BarbarianRow)!;
        var m=Get(b.MarchId)??throw new KeyNotFoundException("Battle march absent");
        var main=m.Heroes.Single(h=>h.Label==1);var assist=m.Heroes.FirstOrDefault(h=>h.Label==2);
        long Sum(IReadOnlyDictionary<int,long> d)=>d.Values.Sum();
        var playerMax=Sum(b.PlayerStart);var playerLeft=Sum(b.PlayerUnits);
        var wounded=Sum(b.PlayerWounded);var dead=Sum(b.PlayerDead);
        var barMax=Sum(b.BarStart);var barLeft=Sum(b.BarUnits);var barKilled=Math.Max(0,barMax-barLeft);
        var lostPower=C.Power(b.PlayerWounded)+C.Power(b.PlayerDead);
        var killedPower=C.Power(b.BarStart.ToDictionary(p=>p.Key,p=>p.Value-b.BarUnits.GetValueOrDefault(p.Key)));
        var won=b.State=="won";
        var startSec=b.StartMs/1000;var endSec=Math.Max(startSec,b.EndMs/1000);var endTick=b.StartTick+b.Ticks;
        JsonObject Pt(double x,double y)=>new(){["X"]=Math.Round(x,2),["Y"]=Math.Round(y,2)};
        JsonArray Loot(IEnumerable<LocalLoot> loot)=>new(loot.Select(l=>(JsonNode)new JsonObject{["Type"]=l.Type,["SubType"]=l.SubType,["Value"]=l.Value}).ToArray());
        JsonObject Stat(long max,long left,long death,long badHurt,long power,long healing=0)=>new()
        {
            ["Max"]=max,["InitMax"]=max,["Cnt"]=left,["Death"]=death,["BadHurt"]=badHurt,["Hurt"]=0,["Healing"]=healing,["Power"]=power,
            ["KillScore"]=0,["Contribute"]=0,["Gt"]=0,["RetreatCnt"]=0,["WarExploits"]=0,["BadReduceCnt"]=0,["DeadReduceCnt"]=0,["UnitStifleBadHurtReduceCnt"]=0
        };
        var key="npc_"+b.BarbarianId.ToString(CultureInfo.InvariantCulture);
        // local-combat-skills-v1: commander skill icons of the report (HSS/HSS2 = [{SkillId = skill class / passive id, SkillLevel}],
        // BattleReport.ls InitBattleDatas -> HeroHandler.GetSkillConfig; nil-safe, only sent with combat.skills).
        JsonArray Hss(JsonArray? skills)=>new((skills??[]).OfType<JsonObject>().OrderBy(s=>s["Id"]?.GetValue<int>()??0)
            .Select(s=>(JsonNode)new JsonObject{["SkillId"]=s["SkillId"]?.GetValue<long>()??0,["SkillLevel"]=s["Level"]?.GetValue<long>()??1}).ToArray());
        var npcSkill=C.Skills?.Npc(row.HeroId,row.HeroStar).Active;
        var attack=new JsonObject
        {
            ["CIdt"]=new JsonObject
            {
                ["PId"]=LocalCombatRules.NpcPlayer,["CT"]=1,["CtId"]=b.BarbarianId,["NpcType"]=row.Id,["AId"]=0,["PName"]="",["Abbr"]="",["Avatar"]="",
                ["HId"]=row.HeroId,["HLv"]=row.HeroLevel,["HSt"]=row.HeroStar,["HAw"]=false,["HId2"]=0,["HLv2"]=0,["HSt2"]=1,["HAw2"]=false,
                ["IsRally"]=false,["CastlePos"]=Pt(b.BarX,b.BarY),["Idt"]=key
            },
            ["Bts"]=b.StartTick,["Ets"]=endTick,["Pos"]=Pt(b.BarX,b.BarY),
            // local-combat-skills-v1: Healing = units the own / enemy commander's skill healed in this battle.
            ["Damage"]=Stat(playerMax,playerLeft,dead,wounded,lostPower,b.Skills?.P.Healed??0),
            ["Kill"]=Stat(barMax,barLeft,barKilled,0,killedPower,b.Skills?.E.Healed??0),
            // Def: 2 victory, 1 defeat (UIObjectAllUIMailMainPage proto 36).
            ["Def"]=won?2:1,["ContrOn"]=false,

            ["NpcAtkExp"]=b.ExpState=="granted"?b.ExpAmount:0,
            // ReportShowType 1 hides the tick log (no L3 replay data); StatShowType 1 like pve_troops_EnemyTroops.
            ["ReportShowType"]=C.Settings.ShowReportLog?row.ReportShowType:1,["StatShowType"]=row.StatShowType,
            ["SelfEquipValue"]=0,["OpsEquipValue"]=0
        };
        // BattleReport.ls proto 28 shows a reward section for every present loot list (TEST on the
        // field): only a non-empty kill loot is sent; NpcDamageLoot/ExtraLoot stay absent.
        if(b.RewardLoot.Length>0)attack["NpcKillLoot"]=Loot(b.RewardLoot);
        if(npcSkill is not null)attack["CIdt"]!["HSS"]=new JsonArray(new JsonObject{["SkillId"]=npcSkill.Class,["SkillLevel"]=npcSkill.Level});
        JsonObject Overview(long max,long left,long death,long badHurt)=>new(){["Max"]=max,["Cnt"]=left,["Dead"]=death,["BadHurt"]=badHurt,["Hurt"]=0,["KillScore"]=0};
        var report=new JsonObject
        {
            ["Id"]=b.Id, // local-world-pve-v1: BattleReport.ls sends MailDatas.Id as 419 ApiReportL1StatReq.Id (statistics page)
            ["GsId"]=1,["Schema"]=0,["Role"]="",
            ["Bts"]=startSec,["Ets"]=endSec,["Btk"]=b.StartTick,
            ["SelfChar"]=new JsonObject
            {
                ["PId"]=WorldCharIds.Castle(m.Character),["PName"]=m.PlayerName,["Abbr"]="",["AId"]=0,["CT"]=1,["CtId"]=m.Id,["Avatar"]="",
                ["IsRally"]=false,["IsAuto"]=false,["Idt"]="self_"+m.Id.ToString(CultureInfo.InvariantCulture),
                ["HId"]=main.HeroId,["HLv"]=main.Level,["HSt"]=main.Star,["HAw"]=main.Awaked,
                ["HId2"]=assist?.HeroId??0,["HLv2"]=assist?.Level??0,["HSt2"]=assist?.Star??1,["HAw2"]=assist?.Awaked??false,
                ["CastlePos"]=Pt(m.HomeX,m.HomeY)
            },
            ["Samples"]=new JsonArray(new JsonObject{["T"]=b.StartTick,["Cnt"]=playerMax},new JsonObject{["T"]=endTick,["Cnt"]=playerLeft}),
            ["Events"]=new JsonArray(),
            ["Attacks"]=new JsonObject{[key]=attack},
            ["SOv"]=Overview(playerMax,playerLeft,dead,wounded),
            ["OOv"]=Overview(barMax,barLeft,barKilled,0)
        };
        if(C.Skills is not null)
        {
            var self=report["SelfChar"]!.AsObject();
            self["HSS"]=Hss(main.Skills);
            if(assist is not null)self["HSS2"]=Hss(assist.Skills);
        }
        return report;
    }

    // ---------------------------------------------------------------- owner pushes (march event cursor)
    public byte[] CombatOwnerFrames(long character,IReadOnlyList<LocalMarchEvent> events)
    {
        if(Combat is null)return [];
        using var output=new MemoryStream();
        if(events.Any(e=>e.Kind=="pve" || e.Kind.StartsWith("battle-end:",StringComparison.Ordinal)))
            output.Write(_protocol.Frame("ApiPVEInfoNtf",PveInfoFields(PveInfo(character))));
        foreach(var e in events)
        {
            if(e.Kind.StartsWith("reward:",StringComparison.Ordinal) && long.TryParse(e.Kind[7..],NumberStyles.None,CultureInfo.InvariantCulture,out var rid) &&
               Battle(rid) is {RewardState:"granted"} won)
                output.Write(_protocol.Frame("ApiBarKillRewardNtf",new Dictionary<string,object?>
                {
                    ["CharId"]=won.BarbarianId,["CfgId"]=won.BarbarianRow,["Pos"]=Pos(won.BarX,won.BarY),
                    ["Loots"]=won.RewardLoot.Select(l=>(object)new Dictionary<string,object?>{["Type"]=l.Type,["SubType"]=l.SubType,["Value"]=l.Value}).ToArray(),
                    ["ExtraLoots"]=Array.Empty<object>(),["WarShopRes"]=Array.Empty<object>()
                }));
            if(e.Kind.StartsWith("hero:",StringComparison.Ordinal) && long.TryParse(e.Kind[5..],NumberStyles.None,CultureInfo.InvariantCulture,out var hid) &&
               Battle(hid) is {ExpState:"granted"} exp && _commanders is { } commanders)
                foreach(var doc in OverlayHeroes(character,exp.Heroes.Select(h=>h!["HeroId"]!.GetValue<int>())))
                    output.Write(_protocol.Frame("ApiHeroUpdateNtf",commanders.HeroFields(doc)));
        }
        return output.ToArray();
    }
    private IReadOnlyList<JsonObject> OverlayHeroes(long character,IEnumerable<int> ids)=>Read(db=>
    {
        var list=new List<JsonObject>();
        if(Scalar(db,null,"SELECT to_regclass('local_commander_heroes') IS NOT NULL") is not true)return list;
        using var c=Cmd(db,null,"SELECT message::text FROM local_commander_heroes WHERE character_id=$1 AND hero_id=ANY($2) ORDER BY hero_id",character,ids.Distinct().ToArray());
        using var r=c.ExecuteReader();while(r.Read())list.Add(JsonNode.Parse(r.GetString(0))!.AsObject());
        return list;
    });

    // ---------------------------------------------------------------- barbarians (WP-5)
    public int RefreshBarbarians(bool force=false)
    {
        if(Combat is null)return 0;
        var now=NowMs;
        if(!force && now-_lastBarbarianRefreshMs<C.RefreshSeconds*1000L)return 0;
        _lastBarbarianRefreshMs=now;
        return Run(db=>
        {
            using var tx=db.BeginTransaction();
            Exec(db,tx,"SELECT pg_advisory_xact_lock($1)",BarbarianLock);
            var changes=0;
            foreach(var expired in Barbarians(db,tx,"removed_ms IS NULL AND state='alive' AND expires_ms<=$1",now))
            {
                Exec(db,tx,"UPDATE local_barbarians SET state='expired',removed_ms=$2,updated_ms=$2 WHERE id=$1",expired.Id,now);
                if(WorldObjectRegistry.Get(db,tx,expired.Id) is not null)WorldObjectRegistry.Remove(db,tx,expired.Id);
                changes++;
            }
            // World ticks restart with the process: live payloads get a fresh DisappearTick once.
            if(!_barbariansRebased)
            {
                // local-world-terrain-npc-v1: barbarians spawned on blocked terrain before this rule
                changes+=DespawnBlocked(db,tx,"local_barbarians",WorldTerrainObject.Barbarian,"state='alive' AND march_id IS NULL",now);
                foreach(var live in Barbarians(db,tx,"removed_ms IS NULL"))PutBarbarian(db,tx,live,now);
                _barbariansRebased=true;
            }
            var placement=World.Config.Placement;
            foreach(var castle in WorldObjectRegistry.All(db,tx,WorldObjectKind.Castle))
            {
                if(castle.OwnerCharacterId is not long owner)continue;
                var origin="castle:"+castle.CharId.ToString(CultureInfo.InvariantCulture);
                var have=(long)Scalar(db,tx,"SELECT count(*) FROM local_barbarians WHERE origin=$1 AND removed_ms IS NULL",origin)!;
                var unlocked=Scalar(db,tx,"SELECT bar_level FROM local_combat_players WHERE character_id=$1",owner) is int bl?bl:1;
                var top=Math.Max(1,Math.Min(C.MaxLevel,unlocked+C.Settings.LevelsAboveUnlocked));
                var home=WorldCastlePlacement.OnHomeMap(db,tx,castle);
                for(var i=have;i<C.Settings.PerCastle;i++)
                {
                    var spot=FreeSpot(db,tx,placement,WorldTerrainObject.Barbarian,home,()=>
                    {
                        var angle=_random.NextDouble()*Math.PI*2;var r=placement.MinCastleDistance+_random.NextDouble()*(C.Settings.CastleRadius-placement.MinCastleDistance);
                        return(Math.Round(castle.X+Math.Cos(angle)*r),Math.Round(castle.Y+Math.Sin(angle)*r));
                    });
                    if(spot is null)break;
                    // Own rule: near a castle levels 1..(unlocked+levelsAboveUnlocked), evenly; level 1 always at least once.
                    var level=i==0?1:1+_random.Next(top);
                    SpawnBarbarian(db,tx,origin,spot.Value.X,spot.Value.Y,level,now);changes++;
                }
            }
            var global=(long)Scalar(db,tx,"SELECT count(*) FROM local_barbarians WHERE origin='global' AND removed_ms IS NULL")!;
            var span=WorldGrid.Extent-2*placement.Margin;
            for(var i=global;i<C.Settings.GlobalCount;i++)
            {
                var spot=FreeSpot(db,tx,placement,WorldTerrainObject.Barbarian,true,()=>(Math.Round(placement.Margin+_random.NextDouble()*span),Math.Round(placement.Margin+_random.NextDouble()*span)));
                if(spot is null)break;
                SpawnBarbarian(db,tx,"global",spot.Value.X,spot.Value.Y,1+_random.Next(C.MaxLevel),now);changes++;
            }
            changes+=SpawnEventBarbarians(db,tx,now); // local-world-pve-v1 (worldPve.eventBarbarians)
            tx.Commit();return changes;
        });
    }
    private LocalBarbarian SpawnBarbarian(NpgsqlConnection db,NpgsqlTransaction tx,string origin,double x,double y,int level,long now)
    {
        var row=C.Barbarians[level];
        var id=WorldCharIds.Sequenced(WorldObjectKind.Npc,(long)Scalar(db,tx,"SELECT nextval('world_object_npc_seq')")!);
        var units=row.Units.GroupBy(u=>u.UnitId).ToDictionary(g=>g.Key,g=>g.Sum(u=>u.Count));
        var b=new LocalBarbarian(id,row.Id,level,x,y,units,units,"alive",null,origin,now,checked(now+C.LifetimeMs(row)));
        Exec(db,tx,"INSERT INTO local_barbarians(id,row_id,level,x,y,units,max_units,state,origin,created_ms,expires_ms,updated_ms,rule_revision) VALUES($1,$2,$3,$4,$5,$6::jsonb,$6::jsonb,'alive',$7,$8,$9,$8,$10)",
            id,row.Id,level,x,y,Json(units),origin,now,b.ExpiresMs,C.Revision);
        WorldObjectRegistry.Create(db,tx,WorldObjectKind.Npc,null,x,y,row.Radius,BarbarianPayload(b,now),id);
        return b;
    }
    // Explicit test/administration placement of one barbarian (component checks).
    public LocalBarbarian SpawnBarbarianAt(double x,double y,int level)=>Run(db=>
    {
        using var tx=db.BeginTransaction();Exec(db,tx,"SELECT pg_advisory_xact_lock($1)",BarbarianLock);
        var b=SpawnBarbarian(db,tx,"explicit",x,y,level,NowMs);tx.Commit();return b;
    });
    public LocalBarbarian? GetBarbarian(long id)=>Read(db=>Barbarian(db,null,id,false));
    public IReadOnlyList<LocalBarbarian> LiveBarbarians()=>Read(db=>Barbarians(db,null,"removed_ms IS NULL"));
    public LocalCombatBattle? Battle(long id)=>Read(db=>Battles(db,null,"id=$1",id).SingleOrDefault());
    public IReadOnlyList<LocalCombatBattle> BattlesOf(long marchId)=>Read(db=>Battles(db,null,"march_id=$1 ORDER BY id",marchId));
    // Search 1178: nearest free barbarians of exactly this level (type 1 only).
    public IReadOnlyList<LocalBarbarian> SearchBarbarians(long character,int level)
    {
        if(Combat is null)return [];
        var castle=World.EnsureCastle(character);var now=NowMs;
        return Read(db=>Barbarians(db,null,"removed_ms IS NULL AND state='alive' AND level=$1 AND expires_ms>$2",level,now)).Where(b=>C.BTypeOf(b.RowId)==LocalCombatRules.NpcBar)
            .OrderBy(b=>WorldCastlePlacement.Distance(b.X,b.Y,castle.X,castle.Y)).ThenBy(b=>b.Id).Take(C.Settings.SearchResults).ToArray();
    }

    private void PutBarbarian(NpgsqlConnection db,NpgsqlTransaction tx,LocalBarbarian b,long now)
    {
        if(WorldObjectRegistry.Get(db,tx,b.Id) is null)return;
        WorldObjectRegistry.UpdatePayload(db,tx,b.Id,BarbarianPayload(b,now));
    }
    private string BarbarianPayload(LocalBarbarian b,long now)=>JsonSerializer.Serialize(new Dictionary<string,object?>{["wire"]="Squares",["fields"]=BarbarianSquare(b,now)});
    // MapSquare of a barbarian: PlayerId = const_pb.NpcPlayer (-2), NpcInfo.NpcType = barbarian_Barbarian.ID,
    // DisappearTick absolute in world ticks (client popup: disappearTick - GetCurTick).
    public Dictionary<string,object?> BarbarianSquare(LocalBarbarian b,long now)
    {
        var row=C.ByRowId(b.RowId)!;
        var disappear=World.Tick+(int)Math.Clamp((b.ExpiresMs-now)/NativeWorldClock.IntervalMs,0,int.MaxValue/2);
        var hero=new Dictionary<string,object?>{["HeroId"]=row.HeroId,["Level"]=row.HeroLevel,["Star"]=row.HeroStar,["Label"]=1,["Awaked"]=false,["Skills"]=Array.Empty<object>()};
        var units=b.MaxUnits.OrderBy(p=>p.Key).Select(p=>(UnitId:p.Key,Count:b.Units.GetValueOrDefault(p.Key),Max:p.Value)).ToArray();
        return new()
        {
            ["Char"]=new Dictionary<string,object?>{["Id"]=b.Id,["Type"]=1,["Pos"]=Pos(b.X,b.Y),["Radius"]=row.Radius,["Dir"]=Pos(0,1),["AllianceId"]=0L},
            ["PlayerId"]=(long)LocalCombatRules.NpcPlayer,["Name"]="",["State"]=1,["IsFighting"]=b.State=="fighting",["TownCenterLevel"]=0,
            ["NpcInfo"]=new Dictionary<string,object?>{["NpcType"]=row.Id,["DisappearTick"]=disappear,["BType"]=C.BTypeOf(row.Id)}, // local-world-pve-v1: event rows
            ["Captain"]=new Dictionary<string,object?>{["PlayerId"]=(long)LocalCombatRules.NpcPlayer,["PlayerName"]="",["TroopId"]=b.Id,["Heros"]=new object[]{hero},
                ["Rage"]=new Dictionary<string,object?>{["Cur"]=0L,["Max"]=1000L},["SkillSystem"]=new Dictionary<string,object?>()},
            ["Troops"]=new object[]{new Dictionary<string,object?>
            {
                ["TroopId"]=b.Id,["PlayerId"]=(long)LocalCombatRules.NpcPlayer,["PlayerName"]="",
                ["Heros"]=new object[]{new Dictionary<string,object?>{["HeroId"]=row.HeroId,["Label"]=1,["Level"]=row.HeroLevel,["Star"]=row.HeroStar,["Awaked"]=false}},
                ["HeroLevel"]=row.HeroLevel,["TransferLimit"]=0,["TransferMax"]=0,["TransferUpdateTime"]=0L,
                ["Units"]=units.Select(u=>(object)new Dictionary<string,object?>{["UnitId"]=u.UnitId,["Count"]=u.Count,["MaxCount"]=u.Max}).ToArray(),
                ["SUnits"]=units.Select(u=>(object)new Dictionary<string,object?>{["UnitId"]=u.UnitId,["Count"]=(int)Math.Min(int.MaxValue,u.Count),["MaxCount"]=(int)Math.Min(int.MaxValue,u.Max)}).ToArray()
            }}
        };
    }

    // ---------------------------------------------------------------- storage helpers
    private static string Json(IReadOnlyDictionary<int,long> d)=>JsonSerializer.Serialize(d.Where(p=>p.Value!=0).OrderBy(p=>p.Key).ToDictionary(p=>p.Key.ToString(CultureInfo.InvariantCulture),p=>p.Value));
    private static Dictionary<int,long> Units(string json)=>JsonNode.Parse(json)!.AsObject().ToDictionary(p=>int.Parse(p.Key,CultureInfo.InvariantCulture),p=>p.Value!.GetValue<long>());
    private static void RawEvent(NpgsqlConnection db,NpgsqlTransaction tx,long character,long march,string kind,long now)
        =>Exec(db,tx,"INSERT INTO local_march_events(character_id,march_id,kind,created_ms) VALUES($1,$2,$3,$4)",character,march,kind,now);
    private static LocalBarbarian? Barbarian(NpgsqlConnection db,NpgsqlTransaction? tx,long id,bool forUpdate)
        =>Barbarians(db,tx,"id=$1"+(forUpdate?" FOR UPDATE":""),id).SingleOrDefault();
    private static List<LocalBarbarian> Barbarians(NpgsqlConnection db,NpgsqlTransaction? tx,string where,params object[] args)
    {
        using var c=Cmd(db,tx,"SELECT id,row_id,level,x,y,units::text,max_units::text,state,march_id,origin,created_ms,expires_ms FROM local_barbarians WHERE "+where,args);
        using var r=c.ExecuteReader();var list=new List<LocalBarbarian>();
        while(r.Read())list.Add(new(r.GetInt64(0),r.GetInt32(1),r.GetInt32(2),r.GetDouble(3),r.GetDouble(4),Units(r.GetString(5)),Units(r.GetString(6)),
            r.GetString(7),r.IsDBNull(8)?null:r.GetInt64(8),r.GetString(9),r.GetInt64(10),r.GetInt64(11)));
        return list;
    }
    private static LocalCombatBattle? ActiveBattle(NpgsqlConnection db,NpgsqlTransaction tx,long marchId)
        =>Battles(db,tx,"march_id=$1 AND state IN ('marching','fighting') FOR UPDATE",marchId).SingleOrDefault();
    private static List<LocalCombatBattle> Battles(NpgsqlConnection db,NpgsqlTransaction? tx,string where,params object[] args)
    {
        using var c=Cmd(db,tx,"""
            SELECT id,march_id,account_id,character_id,barbarian_id,barbarian_row,level,ap_cost,ap_state,state,start_ms,start_tick,next_tick_ms,ticks,end_ms,end_tick,
              pos_x,pos_y,bar_x,bar_y,player_start::text,player_units::text,player_wounded::text,player_dead::text,player_pending,bar_start::text,bar_units::text,bar_pending,
              reward_state,reward_loot::text,exp_state,exp_amount,report_state,report_mail_id,heroes::text,created_ms,skill_state::text FROM local_combat_battles
            """+" WHERE "+where,args);
        using var r=c.ExecuteReader();var list=new List<LocalCombatBattle>();
        while(r.Read())
            list.Add(new(r.GetInt64(0),r.GetInt64(1),r.GetInt64(2),r.GetInt64(3),r.GetInt64(4),r.GetInt32(5),r.GetInt32(6),r.GetInt32(7),r.GetString(8),r.GetString(9),
                r.GetInt64(10),r.GetInt32(11),r.GetInt64(12),r.GetInt32(13),r.GetInt64(14),r.GetInt32(15),r.GetDouble(16),r.GetDouble(17),r.GetDouble(18),r.GetDouble(19),
                Units(r.GetString(20)),Units(r.GetString(21)),Units(r.GetString(22)),Units(r.GetString(23)),r.GetDouble(24),Units(r.GetString(25)),Units(r.GetString(26)),r.GetDouble(27),
                r.GetString(28),JsonSerializer.Deserialize<LocalLoot[]>(r.GetString(29))??[],r.GetString(30),r.GetInt64(31),r.GetString(32),r.IsDBNull(33)?null:r.GetInt64(33),
                JsonNode.Parse(r.GetString(34))!.AsArray(),r.GetInt64(35)){Skills=r.IsDBNull(36)?null:LocalSkillPair.Parse(r.GetString(36))});
        return list;
    }
}
