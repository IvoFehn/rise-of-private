using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Npgsql;
using Rok.Persistence;

// local-pvp-v1 battle engine: city, field (march/gatherer) and fort battles with any
// number of participants per side (rallies, garrisons). Same own formula as
// local-combat-v1 (docs/local-rules/combat.md), applied to the summed sides; losses
// are distributed over participants and units by largest remainder.
public sealed partial class LocalMarchService
{
    private const int SideKeyFactor=10000; // composite unit key = participant index * 10000 + unit id (unit ids <= 1130)

    private LocalPvpSide MarchSide(LocalMarch m)
    {
        var main=m.Heroes.Single(h=>h.Label==1);var assist=m.Heroes.FirstOrDefault(h=>h.Label==2);
        var units=m.Units.ToDictionary(u=>u.UnitId,u=>u.Count);
        return new()
        {
            Kind="march",Character=m.Character,Account=m.Account,March=m.Id,Name=m.PlayerName,HeroId=main.HeroId,HeroLevel=main.Level,HeroStar=main.Star,HeroAwaked=main.Awaked,
            HeroId2=assist?.HeroId??0,HeroLevel2=assist?.Level??0,HeroStar2=assist?.Star??1,HeroAwaked2=assist?.Awaked??false,HomeX=m.HomeX,HomeY=m.HomeY,
            Load=m.LoadCapacity,Start=new(units),Units=new(units)
        };
    }
    private void CancelPvp(NpgsqlConnection db,NpgsqlTransaction tx,long battleId,long now)
        =>Exec(db,tx,"UPDATE local_pvp_battles SET state='cancelled',end_ms=$2,updated_ms=$2 WHERE id=$1 AND state='marching'",battleId,now);
    private LocalMarch PvpGoHome(NpgsqlConnection db,NpgsqlTransaction tx,LocalMarch m,long at,long now,string kind)
        =>AdvanceOne(db,tx,GoHome(db,tx,m with{Purpose="station"},m.ToX,m.ToY,at,kind),now);

    // ---------------------------------------------------------------- arrival of an attack march
    private LocalMarch ArrivePvp(NpgsqlConnection db,NpgsqlTransaction tx,LocalMarch m,long at,long now)
    {
        var battle=Pvp is null?null:PvpBattles(db,tx,"attacker_march=$1 AND state='marching' FOR UPDATE",m.Id).SingleOrDefault();
        if(battle is null)return PvpGoHome(db,tx,m,at,now,"no-target");
        if(battle.Kind=="castle")
            return StartCastleBattle(db,tx,battle,m,[MarchSide(m)],at,now);
        return StartFieldBattle(db,tx,battle,m,at,now);
    }

    private LocalMarch StartFieldBattle(NpgsqlConnection db,NpgsqlTransaction tx,LocalPvpBattle battle,LocalMarch m,long at,long now)
    {
        LocalMarch? d=null;
        if(WorldCharIds.KindOf(battle.TargetId)==WorldObjectKind.March)d=Marches(db,tx,"m.id=$1 FOR UPDATE OF m",battle.TargetId).SingleOrDefault();
        else if(Node(db,tx,battle.TargetId,true) is {OccupiedBy:long occupant})d=Marches(db,tx,"m.id=$1 FOR UPDATE OF m",occupant).SingleOrDefault();
        if(d is not null && d.Active)d=AdvanceOne(db,tx,d,at); // the defender's own due transitions first
        if(d is null || !d.Active || d.Character==m.Character || d.State is not ("moving" or "returning" or "stationed" or "gathering") ||
           SameAlliance(db,tx,m.Character,d.Character) || PvpBattles(db,tx,"(attacker_march=$1 OR defender_march=$1) AND state='fighting'",d.Id).Count>0)
        {
            CancelPvp(db,tx,battle.Id,now);return PvpGoHome(db,tx,m,at,now,"target-gone");
        }
        var dp=Clamp(d.PositionAt(at));
        if(WorldCastlePlacement.Distance(dp.X,dp.Y,m.ToX,m.ToY)>P.Settings.EngageRadius)
        {
            if(battle.Chases>=P.Settings.MaxChase || d.State=="gathering"){CancelPvp(db,tx,battle.Id,now);return PvpGoHome(db,tx,m,at,now,"target-escaped");}
            // Own rule: chase the target's predicted position again.
            var (ix,iy)=Intercept(d,m.ToX,m.ToY,m.Speed,at);
            var t=ApproachPvp(new Target(Ok,"pvp",battle.TargetId,ix,iy),m.ToX,m.ToY,m.Speed) with{X=ix,Y=iy};
            var d2=WorldCastlePlacement.Distance(m.ToX,m.ToY,ix,iy);var gap=P.Settings.AttackDistance;
            var (tx2,ty2)=d2>gap && gap>0?Clamp((ix+(m.ToX-ix)/d2*gap,iy+(m.ToY-iy)/d2*gap)):(ix,iy);
            var chase=m with{FromX=m.ToX,FromY=m.ToY,ToX=tx2,ToY=ty2,LegStartMs=at,LegEndMs=checked(at+LocalMarchRules.TravelMs(WorldCastlePlacement.Distance(m.ToX,m.ToY,tx2,ty2),m.Speed)),Leg=m.Leg+1};
            Save(db,tx,chase,now);PutObject(db,tx,chase,now);Event(db,tx,chase,"chase",now);
            Exec(db,tx,"UPDATE local_pvp_battles SET chases=chases+1,target_x=$2,target_y=$3,updated_ms=$4 WHERE id=$1",battle.Id,t.X,t.Y,now);
            return AdvanceOne(db,tx,chase,now);
        }
        // Engage: the defender stops (a gatherer leaves the field with what it collected so far).
        if(d.State=="gathering")
        {
            var collected=(long)Math.Min(d.GatherAmount,Math.Floor(d.GatherRate*Math.Max(0,at-d.GatherStartMs)/1000d));
            d=FinishGather(db,tx,d,collected,now);
        }
        else if(d.Purpose=="attack")d=AbortAttack(db,tx,d,now);
        else if(d.Purpose=="pvp")
        {
            foreach(var own in PvpBattles(db,tx,"attacker_march=$1 AND state='marching'",d.Id))CancelPvp(db,tx,own.Id,now);
            d=d with{Purpose="station"};
        }
        var df=d with{State="fighting",FromX=dp.X,FromY=dp.Y,ToX=dp.X,ToY=dp.Y,LegStartMs=at,LegEndMs=at,TargetId=0,Purpose=d.Purpose is "home" or "gather"?"station":d.Purpose};
        Save(db,tx,df,now);PutObject(db,tx,df,now);Event(db,tx,df,"pvp-defend",now);
        var fighting=m with{State="fighting",FromX=m.ToX,FromY=m.ToY,LegStartMs=at,LegEndMs=at};
        Save(db,tx,fighting,now);PutObject(db,tx,fighting,now);
        var startTick=Math.Max(0,World.Tick-(int)Math.Min(int.MaxValue,(now-at)/NativeWorldClock.IntervalMs));
        List<LocalPvpSide> fa=[MarchSide(m)],fd=[MarchSide(df)];ApplyWarfever(db,tx,fa.Concat(fd),at);
        Exec(db,tx,"""
            UPDATE local_pvp_battles SET state='fighting',start_ms=$2,start_tick=$3,next_tick_ms=$4,pos_x=$5,pos_y=$6,target_x=$7,target_y=$8,
              defender_character=$9,defender_march=$10,atk=$11::jsonb,def=$12::jsonb,updated_ms=$13 WHERE id=$1 AND state='marching'
            """,battle.Id,at,startTick,checked(at+C.Settings.TickMs),m.ToX,m.ToY,dp.X,dp.Y,d.Character,d.Id,SidesJson(fa),SidesJson(fd),now);
        Event(db,tx,fighting,"pvp-start:"+Key(battle.Id),now);
        RawEvent(db,tx,d.Character,d.Id,"pvp-start:"+Key(battle.Id),now);
        return fighting;
    }

    // City battle: the attackers (one march or a whole rally) against every troop at
    // home plus the garrison (reinforcing marches). Home troops leave the stock for
    // the battle and their survivors return to it at the end.
    private LocalMarch StartCastleBattle(NpgsqlConnection db,NpgsqlTransaction tx,LocalPvpBattle battle,LocalMarch lead,List<LocalPvpSide> attackers,long at,long now)
    {
        var owner=WorldCharIds.CharacterOfCastle(battle.TargetId);
        var castle=WorldObjectRegistry.Get(db,tx,battle.TargetId);
        string? refusal=castle is null?"target-gone":ShieldEnd(db,tx,owner)>at?"shielded":SameAlliance(db,tx,lead.Character,owner)?"allied":
            CastleBattle(db,tx,owner) is not null?"busy":null;
        if(refusal is not null)
        {
            _logger?.LogInformation("PvP attack on castle of character {Owner} by character {Attacker} ends without battle: {Reason}",owner,lead.Character,refusal);
            CancelPvp(db,tx,battle.Id,now);
            if(battle.RallyId>0)return EndRallyWithoutBattle(db,tx,battle.RallyId,lead,at,now,refusal);
            return PvpGoHome(db,tx,lead,at,now,refusal);
        }
        Scalar(db,tx,"SELECT id FROM characters WHERE id=$1 FOR UPDATE",owner);
        var defenders=CastleDefenders(db,tx,owner,castle!);
        var fighting=lead with{State="fighting",FromX=lead.ToX,FromY=lead.ToY,LegStartMs=at,LegEndMs=at};
        Save(db,tx,fighting,now);
        if(battle.RallyId==0)PutObject(db,tx,fighting,now);
        else PutRallyObject(db,tx,fighting,now);
        var startTick=Math.Max(0,World.Tick-(int)Math.Min(int.MaxValue,(now-at)/NativeWorldClock.IntervalMs));
        ApplyWarfever(db,tx,attackers.Concat(defenders),at);
        Exec(db,tx,"""
            UPDATE local_pvp_battles SET state='fighting',start_ms=$2,start_tick=$3,next_tick_ms=$4,pos_x=$5,pos_y=$6,target_x=$7,target_y=$8,
              defender_character=$9,atk=$10::jsonb,def=$11::jsonb,updated_ms=$12 WHERE id=$1 AND state='marching'
            """,battle.Id,at,startTick,checked(at+C.Settings.TickMs),lead.ToX,lead.ToY,castle.X,castle.Y,owner,SidesJson(attackers),SidesJson(defenders),now);
        foreach(var c in attackers.Select(a=>a.Character).Append(owner).Concat(defenders.Select(d=>d.Character)).Distinct())
            RawEvent(db,tx,c,lead.Id,"pvp-start:"+Key(battle.Id),now);
        TouchCastle(db,tx,owner);
        var started=PvpBattles(db,tx,"id=$1",battle.Id).Single();
        if(defenders.Sum(d=>d.Total)<=0)
        {
            // Nobody defends: the attackers win at once (0 ticks).
            var frames=new List<CombatFrame>();
            return EndPvpBattle(db,tx,started,"won",at,now,frames).Lead??fighting;
        }
        return fighting;
    }
    // Own rule: the city fights with its highest-level commander that is not on a march (no wall garrison model).
    private (int Hero,int Level) CityCommander(NpgsqlConnection db,NpgsqlTransaction tx,long character)
    {
        if(WallMain(db,tx,character) is { } wall)return wall; // local-wall-commander-v1 (LocalWallCommander.cs)
        if(!P.Settings.CityCommanderBonus)return(0,0);
        var busy=BusyHeroes(db,tx,character);
        var best=OwnedHeroes(db,tx,character).Where(p=>!busy.Contains(p.Key)).Select(p=>Hero(p.Value,1)).OrderByDescending(h=>h.Level).ThenBy(h=>h.HeroId).FirstOrDefault();
        return best is null?(0,0):(best.HeroId,best.Level);
    }

    // ---------------------------------------------------------------- ticks
    public int AdvancePvpBattles(CancellationToken cancel=default)
    {
        if(Pvp is null || Combat is null)return 0;
        var now=NowMs;
        var due=Read(db=>
        {
            using var c=Cmd(db,null,"SELECT id FROM local_pvp_battles WHERE state='fighting' AND next_tick_ms<=$1 ORDER BY id LIMIT 100",now);
            using var r=c.ExecuteReader();var list=new List<long>();while(r.Read())list.Add(r.GetInt64(0));return list;
        });
        var ticks=0;
        foreach(var id in due)
        {
            if(cancel.IsCancellationRequested)break;
            var frames=new List<CombatFrame>();
            var applied=Run(db=>
            {
                using var tx=db.BeginTransaction();
                PvpGate(db,tx);
                var battle=PvpBattles(db,tx,"id=$1 AND state='fighting' FOR UPDATE",id).SingleOrDefault();
                if(battle is null){tx.Rollback();return 0;}
                foreach(var c in Characters(battle))Scalar(db,tx,"SELECT id FROM characters WHERE id=$1 FOR UPDATE",c);
                var n=0;var t=NowMs;
                // local-item-buffs-v1 (combat.battle.cityBuffs): city buffs of every participant, read once per tick batch.
                var cityBuffs=Characters(battle).ToDictionary(c=>c,c=>C.CombatBuffs(db,tx,c));
                // local-formation-combat-v1 (formation.combatBonus): formation/war books of each side's commander.
                var formations=LocalFormationCombat.Current is { } formationCombat
                    ?battle.Atk.Concat(battle.Def).Where(s=>s.Kind!="npc" && s.Character>0 && s.HeroId>0).Select(s=>(s.Character,s.HeroId)).Distinct()
                        .ToDictionary(k=>k,k=>formationCombat.Read(db,tx,k.Character,k.HeroId))
                    :null;
                // local-combat-skills-v1 (combat.skills): skills/talents of every participant's commanders, NPC leaders of forts.
                var loadouts=C.Skills is { } skillRules?battle.Atk.Concat(battle.Def).Select(SkillKey).Distinct()
                    .ToDictionary(k=>k,k=>k.Npc>0?P.FortByRowId(k.Npc) is { } fort?skillRules.Npc(fort.HeroId,fort.HeroStar):LocalSkillLoadout.None
                        :k.Character>0 && k.Hero>0?skillRules.Read(db,tx,k.Character,k.Hero,k.Hero2):LocalSkillLoadout.None):null;
                while(battle.State=="fighting" && battle.NextTickMs<=t && n<120)
                {
                    (battle,var f)=TickPvp(battle,cityBuffs,formations,loadouts);n++;frames.AddRange(f);
                    var outcome=battle.Def.Sum(s=>s.Total)<=0?"won":battle.Atk.Sum(s=>s.Total)<=0?"lost":battle.Ticks>=P.Settings.MaxTicks?"retreated":null;
                    if(outcome is null)continue;
                    SavePvpBattle(db,tx,battle,t);
                    EndPvpBattle(db,tx,battle,outcome,battle.NextTickMs-C.Settings.TickMs,t,frames);
                    battle=battle with{State=outcome};
                }
                if(battle.State=="fighting")
                {
                    SavePvpBattle(db,tx,battle,t);
                    if(battle.RallyId==0 && Marches(db,tx,"m.id=$1",battle.AttackerMarch).SingleOrDefault() is {State:"fighting"} lead)
                        PutObject(db,tx,lead with{Units=Survivors(battle.Atk[0])},t);
                    if(battle.Kind=="field" && Marches(db,tx,"m.id=$1",battle.DefenderMarch).SingleOrDefault() is {State:"fighting"} dm)
                        PutObject(db,tx,dm with{Units=Survivors(battle.Def[0])},t);
                    if(battle.Kind=="fort")PutFort(db,tx,battle.TargetId,t,battle.Def[0].Units,"fighting");
                }
                tx.Commit();return n;
            });
            ticks+=applied;
            foreach(var f in frames)World.Broadcast(f.X,f.Y,f.Owner,f.Bytes,f.Forget);
        }
        return ticks;
    }
    private static IEnumerable<long> Characters(LocalPvpBattle b)=>b.Atk.Concat(b.Def).Select(s=>s.Character).Append(b.AttackerCharacter).Append(b.DefenderCharacter)
        .Where(c=>c>0).Distinct().Order();
    private static LocalMarchUnitCount[] Survivors(LocalPvpSide s)=>s.Units.Where(p=>p.Value>0).OrderBy(p=>p.Key).Select(p=>new LocalMarchUnitCount(p.Key,p.Value)).ToArray();
    private void SavePvpBattle(NpgsqlConnection db,NpgsqlTransaction tx,LocalPvpBattle b,long now)
    {
        if(Exec(db,tx,"UPDATE local_pvp_battles SET ticks=$2,next_tick_ms=$3,atk=$4::jsonb,def=$5::jsonb,atk_pending=$6,def_pending=$7,updated_ms=$8 WHERE id=$1 AND state='fighting'",
            b.Id,b.Ticks,b.NextTickMs,SidesJson(b.Atk),SidesJson(b.Def),b.AtkPending,b.DefPending,now)!=1)throw new InvalidDataException("PvP battle row changed");
    }
    // local-combat-skills-v1: skill loadout key of a participant (NPC fort row, or character + both commanders).
    private readonly record struct PvpSkillKey(int Npc,long Character,int Hero,int Hero2);
    private static PvpSkillKey SkillKey(LocalPvpSide s)=>s.Kind=="npc"?new(Math.Max(1,s.Row),0,0,0):new(0,s.Character,s.HeroId,s.HeroId2);
    private (double Atk,double Def,double Hp) SideStats(LocalPvpSide s,int unit,IReadOnlyDictionary<long,IReadOnlyDictionary<int,double>>? cityBuffs=null,
        IReadOnlyDictionary<(long,int),LocalFormationBonus>? formations=null,IReadOnlyDictionary<PvpSkillKey,LocalSkillLoadout>? loadouts=null,int tick=0,bool enemyNpc=false)
    {
        var loadout=loadouts?.GetValueOrDefault(SkillKey(s));
        if(s.Kind=="npc")
        {
            var row=P.FortByRowId(s.Row)??throw new InvalidDataException("Fort row absent");
            var e=row.Units.First(u=>u.UnitId==unit);
            return loadouts is null?(e.Atk,e.Def,e.Hp):LocalCombatSkills.Apply((e.Atk,e.Def,e.Hp),s.Skill,tick);
        }
        var formation=formations?.GetValueOrDefault((s.Character,s.HeroId));
        var p=C.PlayerStats(unit,s.HeroLevel,cityBuffs?.GetValueOrDefault(s.Character),loadouts is null?formation:LocalCombatSkills.Merge(formation,loadout));
        if(loadouts is not null)p=LocalCombatSkills.Apply(p,s.Skill,tick,enemyNpc?loadout?.NpcDamage??0:0);
        return(p.Atk*(1+s.AtkBonus),p.Def,p.Hp);
    }
    private LocalCombatRules.Side Side(List<LocalPvpSide> sides,IReadOnlyDictionary<long,IReadOnlyDictionary<int,double>>? cityBuffs=null,
        IReadOnlyDictionary<(long,int),LocalFormationBonus>? formations=null,IReadOnlyDictionary<PvpSkillKey,LocalSkillLoadout>? loadouts=null,int tick=0,bool enemyNpc=false)
    {
        var units=new Dictionary<int,long>();
        for(var i=0;i<sides.Count;i++)foreach(var (u,c) in sides[i].Units)if(c>0)units[i*SideKeyFactor+u]=c;
        var npc=sides.Count>0 && sides.All(s=>s.Kind=="npc");
        return new(units,k=>SideStats(sides[k/SideKeyFactor],k%SideKeyFactor,cityBuffs,formations,loadouts,tick,enemyNpc),npc?C.Settings.NpcDamageFactor:P.Settings.DamageFactor);
    }
    private (LocalPvpBattle Battle,List<CombatFrame> Frames) TickPvp(LocalPvpBattle battle,IReadOnlyDictionary<long,IReadOnlyDictionary<int,double>>? cityBuffs=null,
        IReadOnlyDictionary<(long,int),LocalFormationBonus>? formations=null,IReadOnlyDictionary<PvpSkillKey,LocalSkillLoadout>? loadouts=null)
    {
        var on=C.Skills is not null && loadouts is not null;
        var tickNo=battle.Ticks+1;
        // Working copies: the skill states change during the tick (rage, buffs, casts).
        var atkSides=on?Sides(SidesJson(battle.Atk)):battle.Atk;var defSides=on?Sides(SidesJson(battle.Def)):battle.Def;
        if(on)foreach(var s in atkSides.Concat(defSides))s.Skill??=new LocalSkillState();
        bool AllNpc(List<LocalPvpSide> l)=>l.Count>0 && l.All(s=>s.Kind=="npc");
        var atk=Side(atkSides,cityBuffs,formations,on?loadouts:null,tickNo,AllNpc(defSides));var def=Side(defSides,cityBuffs,formations,on?loadouts:null,tickNo,AllNpc(atkSides));
        var defBase=C.TickLosses(atk,def);var atkBase=C.TickLosses(def,atk);
        double defPending=battle.DefPending+defBase,atkPending=battle.AtkPending+atkBase;
        var atkCasts=new List<(int Index,LocalSkillCast Cast,double HealRate)>();var defCasts=new List<(int Index,LocalSkillCast Cast,double HealRate)>();
        if(on)
        {
            var fighting=atk.Total>0 && def.Total>0;
            void Cast(List<LocalPvpSide> own,List<LocalPvpSide> foe,LocalCombatRules.Side foeSide,bool ownIsAtk,List<(int,LocalSkillCast,double)> list)
            {
                var foeStates=foe.Select(f=>f.Skill!).ToList();
                for(var i=0;i<own.Count;i++)
                {
                    var s=own[i];if(s.Total<=0)continue;
                    var cast=C.Skills!.Rage(s.Skill!,loadouts!.GetValueOrDefault(SkillKey(s)),foeStates,tickNo,fighting,fighting,C.Settings.TickMs);
                    if(cast is null)continue;
                    var solo=Side([s],cityBuffs,formations,loadouts,tickNo,AllNpc(foe));
                    cast.Damage=cast.DamageMultiplier*C.TickLosses(solo,foeSide)*Math.Max(0,1+s.Skill!.Sum("skill",tickNo));
                    s.Skill.SkillDamage+=cast.Damage;
                    if(ownIsAtk)defPending+=cast.Damage;else atkPending+=cast.Damage;
                    list.Add((i,cast,cast.HealMultiplier*C.TickLosses(foeSide,solo)));
                }
            }
            Cast(atkSides,defSides,def,true,atkCasts);Cast(defSides,atkSides,atk,false,defCasts);
        }
        long Whole(ref double pending,long total){var w=(long)Math.Min(total,Math.Floor(pending));pending=w>=total?0:pending-w;return w;}
        var defLoss=Whole(ref defPending,def.Total);var atkLoss=Whole(ref atkPending,atk.Total);
        List<LocalPvpSide> Apply(List<LocalPvpSide> sides,LocalCombatRules.Side side,long loss)
        {
            var dist=LocalCombatRules.Distribute(side.Units,loss);
            var copy=Sides(SidesJson(sides));
            foreach(var (k,c) in dist)
            {
                if(c<=0)continue;
                var s=copy[k/SideKeyFactor];var u=k%SideKeyFactor;
                s.Units[u]=s.Units.GetValueOrDefault(u)-c;s.Wounded[u]=s.Wounded.GetValueOrDefault(u)+c;
            }
            foreach(var s in copy)foreach(var u in s.Units.Where(p=>p.Value<=0).Select(p=>p.Key).ToArray())s.Units.Remove(u);
            return copy;
        }
        var nextAtk=Apply(atkSides,atk,atkLoss);var nextDef=Apply(defSides,def,defLoss);
        // local-combat-skills-v1: healing returns wounded units of this battle to the casting participant.
        void Heal(List<LocalPvpSide> sides,List<(int Index,LocalSkillCast Cast,double HealRate)> casts)
        {
            foreach(var (i,cast,rate) in casts)
            {
                if(cast.HealMultiplier<=0)continue;
                var s=sides[i];var wounded=s.Wounded.Where(p=>p.Value>0).ToDictionary(p=>p.Key,p=>p.Value);
                var back=LocalCombatRules.Distribute(wounded,Math.Min((long)Math.Floor(rate),wounded.Values.Sum()));
                foreach(var (u,c) in back.Where(p=>p.Value>0)){s.Wounded[u]-=c;s.Units[u]=s.Units.GetValueOrDefault(u)+c;}
                cast.Healed=back.Values.Sum();s.Skill!.Healed+=cast.Healed;
            }
        }
        Heal(nextAtk,atkCasts);Heal(nextDef,defCasts);
        var next=battle with{Atk=nextAtk,Def=nextDef,AtkPending=atkPending,DefPending=defPending,
            Ticks=battle.Ticks+1,NextTickMs=checked(battle.NextTickMs+C.Settings.TickMs)};
        // feature/garrison test raid: no attacker object on the map, so no AttackNtf/fight frames naming one.
        if(battle.AttackerMarch==0)return(next,[]);
        var tick=World.Tick;
        var owner=battle.AttackerCharacter;
        var frames=new List<CombatFrame>
        {
            new(battle.TargetX,battle.TargetY,owner,AttackFrame(battle.AttackerMarch,battle.Kind=="field"?battle.DefenderMarch:battle.TargetId,battle.TargetX,battle.TargetY,
                battle.PosX,battle.PosY,defLoss,atkLoss,atkCasts.Select(c=>c.Cast).ToList(),defCasts.Select(c=>c.Cast).ToList(),tick),null),
            new(battle.TargetX,battle.TargetY,owner,FightFrame(battle.AttackerMarch,battle.PosX,battle.PosY,battle.TargetX,battle.TargetY,1f,
                Sum(next.Atk.Select(s=>s.Units)),Sum(battle.Atk.Select(s=>s.Start)),tick,next.Atk.FirstOrDefault()?.Skill),null)
        };
        // local-kvk-combat-v1: no SquareFightNtf for a stronghold (MapFortress/MapPass has no square -> client crash).
        if(battle.Kind is "field" || battle.Kind=="fort" && !IsStrongholdId(battle.TargetId))
            frames.Add(new(battle.TargetX,battle.TargetY,battle.DefenderCharacter>0?battle.DefenderCharacter:owner,FightFrame(battle.Kind=="field"?battle.DefenderMarch:battle.TargetId,
                battle.TargetX,battle.TargetY,battle.PosX,battle.PosY,1f,Sum(next.Def.Select(s=>s.Units)),Sum(battle.Def.Select(s=>s.Start)),tick,next.Def.FirstOrDefault()?.Skill),null));
        // The defending city owner always sees the attack on his city.
        if(battle.Kind=="castle" && battle.DefenderCharacter>0)frames.Add(frames[0] with{Owner=battle.DefenderCharacter});
        return(next,frames);
    }
    private static Dictionary<int,long> Sum(IEnumerable<Dictionary<int,long>> parts)
    {
        var d=new Dictionary<int,long>();
        foreach(var p in parts)foreach(var (u,c) in p)d[u]=d.GetValueOrDefault(u)+c;
        return d;
    }

    // ---------------------------------------------------------------- battle end
    // Losses: a configured share dies directly, the rest goes to the owner's hospital
    // (overflow dies, local-hospital-v1). Survivors return home; the garrison stays.
    private (LocalMarch? Lead,LocalPvpBattle Battle) EndPvpBattle(NpgsqlConnection db,NpgsqlTransaction tx,LocalPvpBattle battle,string outcome,long at,long now,List<CombatFrame> frames)
    {
        var src="local-pvp:"+Key(battle.Id);
        void Losses(LocalPvpSide s,double share)
        {
            var wounded=s.Wounded.Where(p=>p.Value>0).ToDictionary(p=>p.Key,p=>p.Value);
            var dead=new Dictionary<int,long>();
            foreach(var (u,c) in wounded.ToArray())
            {
                var direct=(long)Math.Floor(c*share);
                if(direct>0){dead[u]=direct;wounded[u]=c-direct;}
            }
            if(s.Kind!="npc" && s.Character>0)
            {
                var list=wounded.Where(p=>p.Value>0).Select(p=>(Unit:p.Key,Count:p.Value)).ToArray();
                if(list.Length>0)
                {
                    if(_hospital is not null)
                    {
                        foreach(var r in _hospital.AddWounded(db,tx,s.Character,list,src))
                            if(r.Died>0){dead[r.UnitId]=dead.GetValueOrDefault(r.UnitId)+r.Died;wounded[r.UnitId]-=r.Died;}
                    }
                    else{foreach(var (u,c) in list){dead[u]=dead.GetValueOrDefault(u)+c;wounded[u]=0;}} // without local-hospital-v1 the wounded are lost
                }
            }
            else{foreach(var (u,c) in wounded)dead[u]=dead.GetValueOrDefault(u)+c;wounded.Clear();}
            s.Wounded=wounded.Where(p=>p.Value>0).ToDictionary(p=>p.Key,p=>p.Value);s.Dead=dead.Where(p=>p.Value>0).ToDictionary(p=>p.Key,p=>p.Value);
        }
        // Client rule (war fever dialog): attacking another governor's city, the attacker's severely
        // wounded die at once (attackerCityDeadShare 1.0); the defender keeps the hospital rule.
        foreach(var s in battle.Atk)Losses(s,battle.Kind=="castle"?P.Settings.AttackerCityDeadShare:P.Settings.AttackerDeadShare);
        foreach(var s in battle.Def)Losses(s,s.Kind=="npc"?1:P.Settings.DefenderDeadShare);
        var won=outcome=="won";
        // Plunder (castle, attacker victory): unprotected stock x share, limited by the survivors' load.
        var loot=new List<(long March,int Res,long Amount)>();
        JsonObject? wall=null;
        if(battle.Kind=="castle")
        {
            var owner=battle.DefenderCharacter;
            if(won && P.Settings.PlunderEnabled)loot=Plunder(db,tx,battle,owner,now);
            if(P.Settings.WallEnabled)
            {
                var before=CurrentDurability(db,tx,owner,at);
                var burn=P.Settings.BurnOn=="any" || P.Settings.BurnOn=="win" && won;
                var after=SetWall(db,tx,owner,at,won?-P.WallHit:0,burnUntil:burn?checked(at+P.BurnMs):null);
                wall=new JsonObject{["before"]=before,["after"]=after,["burnUntil"]=burn?at+P.BurnMs:0};
                RawEvent(db,tx,owner,battle.AttackerMarch,"wall",now);
            }
            // Home troops: survivors back into the stock.
            foreach(var city in battle.Def.Where(s=>s.Kind=="city"))foreach(var (u,c) in city.Units)if(c>0)AddStock(db,tx,city.Character,u,c);
        }
        if(battle.Kind=="fort")EndFort(db,tx,battle,won,now,frames);
        // Marches: survivors home (or stay as garrison), wiped out marches leave the map.
        LocalMarch? lead=null;
        foreach(var s in battle.Atk.Concat(battle.Def).Where(s=>s.Kind=="march"))
        {
            var m=Marches(db,tx,"m.id=$1 FOR UPDATE OF m",s.March).SingleOrDefault();
            if(m is null || !m.Active)continue;
            foreach(var u in m.Units)
            {
                var left=s.Units.GetValueOrDefault(u.UnitId);
                if(left<=0)Exec(db,tx,"DELETE FROM local_march_units WHERE march_id=$1 AND unit_id=$2",m.Id,u.UnitId);
                else if(left!=u.Count)Exec(db,tx,"UPDATE local_march_units SET unit_count=$3 WHERE march_id=$1 AND unit_id=$2",m.Id,u.UnitId,left);
            }
            var survivors=Survivors(s);
            var updated=m with{Units=survivors};
            LocalMarch result;
            if(survivors.Length==0)
            {
                if(Exec(db,tx,"UPDATE local_marches SET state='done',credited_ms=$2,updated_ms=$2,report_state='none' WHERE id=$1 AND state<>'done'",m.Id,now)!=1)
                    throw new InvalidDataException("March settlement state changed");
                if(WorldObjectRegistry.Get(db,tx,m.Id) is not null)WorldObjectRegistry.Remove(db,tx,m.Id);
                result=updated with{State="done"};Event(db,tx,result,"home",now);
            }
            else if(m.State=="reinforcing")
            {
                result=updated;Event(db,tx,result,"pvp-garrison",now);
            }
            else
            {
                var (x,y)=m.State=="rallying"?(battle.PosX,battle.PosY):(m.ToX,m.ToY);
                result=GoHome(db,tx,updated with{Purpose="station",ToX=x,ToY=y},x,y,at,"pvp-"+outcome);
            }
            if(m.Id==battle.AttackerMarch)lead=result;
        }
        // local-battle-report-skin-v1: banner of the winning attacker's battle-report skin (1015) over the leading march.
        if(won && battle.AttackerCharacter>0 && lead is {State:not "done"} &&
           BattleReportFrame(battle.AttackerCharacter,lead.Id,battle.RallyId>0?2:1,
               Math.Max(0,battle.Def.Sum(s=>s.Start.Values.Sum()-s.Units.Values.Sum()))) is { } report)
            frames.Add(new(battle.PosX,battle.PosY,battle.AttackerCharacter,report,null));
        Exec(db,tx,"""
            UPDATE local_pvp_battles SET state=$2,end_ms=$3,atk=$4::jsonb,def=$5::jsonb,wall=$6::jsonb,loot=$7::jsonb,report_state=$8,updated_ms=$9 WHERE id=$1 AND state='fighting'
            """,battle.Id,outcome,at,SidesJson(battle.Atk),SidesJson(battle.Def),(object?)wall?.ToJsonString()??DBNull.Value,
            JsonSerializer.Serialize(loot.Select(l=>new{march=l.March,res=l.Res,amount=l.Amount})),_pvpMail is not null?"pending":"skipped",now);
        foreach(var c in Characters(battle))RawEvent(db,tx,c,battle.AttackerMarch,"pvp-end:"+Key(battle.Id),now);
        if(battle.Kind=="castle")TouchCastle(db,tx,battle.DefenderCharacter);
        if(battle.RallyId>0)FinishRally(db,tx,battle.RallyId,now);
        Audit(db,tx,battle.AttackerCharacter>0?battle.AttackerCharacter:battle.DefenderCharacter,"local_pvp_"+outcome,
            $"battle:{battle.Id},kind:{battle.Kind},target:{battle.TargetId},ticks:{battle.Ticks},atk:{battle.Atk.Sum(s=>s.Total)},def:{battle.Def.Sum(s=>s.Total)},loot:{loot.Sum(l=>l.Amount)}",now);
        return(lead,battle with{State=outcome});
    }

    private List<(long March,int Res,long Amount)> Plunder(NpgsqlConnection db,NpgsqlTransaction tx,LocalPvpBattle battle,long owner,long now)
    {
        var result=new List<(long,int,long)>();
        var carriers=battle.Atk.Where(s=>s.Kind=="march" && s.Total>0).Select(s=>(Side:s,Load:(long)Math.Floor(s.Units.Sum(p=>(double)(Rules.Units.TryGetValue(p.Key,out var u)?u.Load:0)*p.Value)))).Where(x=>x.Load>0).ToArray();
        var capacity=carriers.Sum(c=>c.Load);
        if(capacity<=0)return result;
        var protect=P.Settings.StorageProtection?P.Protected(BuildingLevel(db,tx,owner,LocalPvpRules.BuildingStorage)):[0,0,0,0];
        var lootable=new long[4];
        for(var r=0;r<4;r++)
        {
            var amount=Scalar(db,tx,"SELECT amount FROM resources WHERE character_id=$1 AND kind=$2 FOR UPDATE",owner,LocalMarchRules.ResourceKind(r+1)) as long? ?? 0;
            lootable[r]=(long)Math.Floor(Math.Max(0,amount-protect[r])*P.Settings.PlunderShare);
        }
        var total=Math.Min(capacity,lootable.Sum());
        if(total<=0)return result;
        var perRes=LocalCombatRules.Distribute(Enumerable.Range(0,4).Where(r=>lootable[r]>0).ToDictionary(r=>r+1,r=>lootable[r]),total);
        foreach(var (res,amount) in perRes.Where(p=>p.Value>0))
        {
            if(Exec(db,tx,"UPDATE resources SET amount=amount-$3 WHERE character_id=$1 AND kind=$2 AND amount>=$3",owner,LocalMarchRules.ResourceKind(res),amount)!=1)
                throw new InvalidDataException("Plundered resource changed");
            var split=LocalCombatRules.Distribute(Enumerable.Range(0,carriers.Length).ToDictionary(i=>i,i=>carriers[i].Load),amount);
            foreach(var (i,share) in split.Where(p=>p.Value>0))
            {
                Exec(db,tx,"INSERT INTO local_pvp_loot(march_id,res_type,amount,battle_id) VALUES($1,$2,$3,$4) ON CONFLICT(march_id,res_type) DO UPDATE SET amount=local_pvp_loot.amount+EXCLUDED.amount",
                    carriers[i].Side.March,res,share,battle.Id);
                result.Add((carriers[i].Side.March,res,share));
            }
        }
        return result;
    }
    // Settle() hook: loot carried home is credited with the march (exactly once by the state guard).
    private void CreditPvpLoot(NpgsqlConnection db,NpgsqlTransaction tx,LocalMarch m,long now)
    {
        if(Scalar(db,tx,"SELECT to_regclass('local_pvp_loot') IS NOT NULL") is not true)return;
        var rows=new List<(int Res,long Amount)>();
        using(var c=Cmd(db,tx,"SELECT res_type,amount FROM local_pvp_loot WHERE march_id=$1 AND credited_ms IS NULL ORDER BY res_type",m.Id))
        using(var r=c.ExecuteReader())while(r.Read())rows.Add((r.GetInt32(0),r.GetInt64(1)));
        foreach(var (res,amount) in rows)
            if(Exec(db,tx,"UPDATE resources SET amount=amount+$3 WHERE character_id=$1 AND kind=$2",m.Character,LocalMarchRules.ResourceKind(res),amount)!=1)
                throw new InvalidDataException("Owned resource row missing");
        if(rows.Count>0)Exec(db,tx,"UPDATE local_pvp_loot SET credited_ms=$2 WHERE march_id=$1 AND credited_ms IS NULL",m.Id,now);
    }

    // ---------------------------------------------------------------- commands during PvP (recall/stop/redirect hooks)
    // Recall of a march involved in PvP. Returns null when the normal recall applies.
    private LocalMarch? PvpRecall(NpgsqlConnection db,NpgsqlTransaction tx,LocalMarch m,long now)
    {
        if(Pvp is null)return null;
        if(m.State=="fighting" && PvpBattles(db,tx,"(attacker_march=$1 OR defender_march=$1) AND state='fighting' FOR UPDATE",m.Id).SingleOrDefault() is { } fight)
        {
            if(fight.RallyId>0 && fight.AttackerMarch!=m.Id)throw new LocalMarchDeniedException(Forbidden);
            var frames=new List<CombatFrame>();
            foreach(var c in Characters(fight))Scalar(db,tx,"SELECT id FROM characters WHERE id=$1 FOR UPDATE",c);
            EndPvpBattle(db,tx,fight,"retreated",now,now,frames);
            return Marches(db,tx,"m.id=$1",m.Id).Single();
        }
        if(m.State=="reinforcing")
        {
            var owner=WorldCharIds.KindOf(m.TargetId)==WorldObjectKind.Castle?WorldCharIds.CharacterOfCastle(m.TargetId):0;
            if(owner>0 && CastleBattle(db,tx,owner) is not null)throw new LocalMarchDeniedException(Forbidden);
            // local-kvk-season-v1: a stronghold garrison stays while its stronghold is fighting.
            if(IsStrongholdGarrisonTarget(m.TargetId) && Scalar(db,tx,"SELECT state FROM local_pvp_forts WHERE id=$1",m.TargetId) is "fighting")throw new LocalMarchDeniedException(Forbidden);
            return GoHome(db,tx,m with{Purpose="station"},m.ToX,m.ToY,now,"recall");
        }
        if(m.RallyId>0)return RallyRecall(db,tx,m,now);
        return null;
    }
    // Redirect is refused for garrisons, rally members and PvP fights (a barbarian fight keeps its retreat-by-redirect rule).
    private bool PvpBlocksCommand(LocalMarch m)=>Pvp is not null && (m.State is "reinforcing" or "rallying" || m.Purpose is "rally" or "rallyjoin" ||
        m.State=="fighting" && m.Purpose!="attack");
    // CityWallNtf when a burn ends (the client keeps counting down until told otherwise).
    private long _lastWallCheckMs;
    private void AdvanceWallEvents()
    {
        var now=NowMs;var from=_lastWallCheckMs==0?now-1000:_lastWallCheckMs;
        if(now-from<1000)return;
        _lastWallCheckMs=now;
        Run(db=>
        {
            using var tx=db.BeginTransaction();
            using(var c=Cmd(db,tx,"SELECT character_id FROM local_pvp_cities WHERE burn_until_ms>$1 AND burn_until_ms<=$2",from,now))
            {
                var ids=new List<long>();using(var r=c.ExecuteReader())while(r.Read())ids.Add(r.GetInt64(0));
                foreach(var id in ids){RawEvent(db,tx,id,0,"wall",now);TouchCastle(db,tx,id);}
            }
            tx.Commit();return 0;
        });
    }
    private LocalMarch AbortPvp(NpgsqlConnection db,NpgsqlTransaction tx,LocalMarch m,long now)
    {
        if(Pvp is null)return m;
        foreach(var b in PvpBattles(db,tx,"attacker_march=$1 AND state='marching' FOR UPDATE",m.Id))CancelPvp(db,tx,b.Id,now);
        return m with{Purpose="station"};
    }

    // ---------------------------------------------------------------- reports (after the commit)
    public int SettlePvpFollowUps()
    {
        if(Pvp is null)return 0;
        SettleFortRewards(); // local-fort-v1: rewards first, the report shows them
        if(_pvpMail is null)return 0;
        var pending=Read(db=>PvpBattles(db,null,"report_state='pending' ORDER BY id LIMIT 50"));
        var done=0;
        foreach(var b in pending)
        {
            try
            {
                if(b.Kind=="fort" && FortRewardPending(b.Id))continue;
                foreach(var c in Characters(b))
                {
                    var body=Encoding.UTF8.GetBytes(PvpReportJson(b,c).ToJsonString());
                    _pvpMail.SendReport(c,"Battle",body,"",null,"local-pvp:"+Key(b.Id)+":"+Key(c));
                }
                Run(db=>Exec(db,null,"UPDATE local_pvp_battles SET report_state='sent',updated_ms=$2 WHERE id=$1 AND report_state='pending'",b.Id,NowMs));
                done++;
            }
            catch(Exception e) when(e is NpgsqlException or InvalidDataException or ArgumentException or InvalidOperationException or KeyNotFoundException)
            {_logger?.LogWarning("PvP report retained for retry: {Error} {Reason}",e.GetType().Name,e.Message);}
        }
        return done;
    }
    // Battle report body (mail Type "Battle") per recipient, same JSON contract as
    // local-combat-v1. MailHelper.GetBattleReportType: enemy PId != NpcPlayer -> PvP;
    // SelfChar.IsRally -> RallyPVP; SelfChar.CT Castle -> ReinforcePVP (defence); else PersonalPVP.
    public JsonObject PvpReportJson(LocalPvpBattle b,long recipient)
    {
        var mine=b.Atk.Any(s=>s.Character==recipient)?b.Atk:b.Def;
        var enemy=ReferenceEquals(mine,b.Atk)?b.Def:b.Atk;
        var attackerSide=ReferenceEquals(mine,b.Atk);
        var own=mine.Where(s=>s.Character==recipient).ToList();
        if(own.Count==0)own=[mine[0]];
        var lead=own.FirstOrDefault(s=>s.Kind=="city")??own[0];
        // fix/rally-join: the rally captain's report counts every rally member; feature/garrison: the defending city owner's
        // report counts the whole defence (own troops and every garrison). Every other member / garrison owner gets an own
        // report with only the own troops (troops, losses, samples, overview). Plunder stays per member.
        var whole=attackerSide?b.RallyId>0 && recipient==b.AttackerCharacter:b.Kind=="castle" && recipient==b.DefenderCharacter;
        var self=whole?mine.ToList():own;
        var foe=enemy.Count>0?enemy[0]:mine[0];
        long Sum(IEnumerable<LocalPvpSide> sides,Func<LocalPvpSide,Dictionary<int,long>> f)=>sides.Sum(s=>f(s).Values.Sum());
        long Power(IEnumerable<LocalPvpSide> sides,Func<LocalPvpSide,Dictionary<int,long>> f)=>sides.Sum(s=>C.Power(f(s)));
        var won=attackerSide?b.State=="won":b.State is "lost" or "retreated";
        var startSec=b.StartMs/1000;var endSec=Math.Max(startSec,b.EndMs/1000);var endTick=b.StartTick+b.Ticks;
        JsonObject Pt(double x,double y)=>new(){["X"]=Math.Round(x,2),["Y"]=Math.Round(y,2)};
        JsonObject Stat(IEnumerable<LocalPvpSide> sides)
        {
            var list=sides.ToList();
            return new()
            {
                ["Max"]=Sum(list,s=>s.Start),["InitMax"]=Sum(list,s=>s.Start),["Cnt"]=Sum(list,s=>s.Units),["Death"]=Sum(list,s=>s.Dead),["BadHurt"]=Sum(list,s=>s.Wounded),
                ["Hurt"]=0,["Healing"]=list.Sum(s=>s.Skill?.Healed??0),["Power"]=Power(list,s=>s.Dead)+Power(list,s=>s.Wounded),["KillScore"]=0,["Contribute"]=0,["Gt"]=0,["RetreatCnt"]=0,
                ["WarExploits"]=0,["BadReduceCnt"]=0,["DeadReduceCnt"]=0,["UnitStifleBadHurtReduceCnt"]=0
            };
        }
        JsonObject Overview(IEnumerable<LocalPvpSide> sides){var list=sides.ToList();return new(){["Max"]=Sum(list,s=>s.Start),["Cnt"]=Sum(list,s=>s.Units),
            ["Dead"]=Sum(list,s=>s.Dead),["BadHurt"]=Sum(list,s=>s.Wounded),["Hurt"]=0,["KillScore"]=0};}
        var allianceOf=new Dictionary<long,(long Id,string Abbr)>();
        (long Id,string Abbr) Ally(long c)
        {
            if(c<=0)return(0,"");
            if(!allianceOf.TryGetValue(c,out var a))
                allianceOf[c]=a=Read(db=>AllianceInfo(db,null,AllianceIdOf(db,null,c)) is { } i?(i.Id,i.Abbr):(0L,""));
            return a;
        }
        JsonObject Identity(LocalPvpSide s,bool rally,string idt)
        {
            var npc=s.Kind=="npc";var castle=s.Kind=="city";var fort=npc?P.FortByRowId(s.Row):null;
            var a=Ally(s.Character);
            return new()
            {
                ["PId"]=npc?LocalCombatRules.NpcPlayer:WorldCharIds.Castle(s.Character),["CT"]=castle?3:1,["CtId"]=npc?s.Npc:castle?WorldCharIds.Castle(s.Character):s.March,
                ["NpcType"]=fort?.Id??0,["AId"]=a.Id,["PName"]=s.Name,["Abbr"]=a.Abbr,["Avatar"]="",
                ["HId"]=npc?fort?.HeroId??0:s.HeroId,["HLv"]=npc?fort?.HeroLevel??0:s.HeroLevel,["HSt"]=npc?fort?.HeroStar??1:s.HeroStar,["HAw"]=s.HeroAwaked,
                ["HId2"]=s.HeroId2,["HLv2"]=s.HeroLevel2,["HSt2"]=s.HeroStar2,["HAw2"]=s.HeroAwaked2,
                ["IsRally"]=rally,["CastlePos"]=Pt(s.HomeX,s.HomeY),["Idt"]=idt
            };
        }
        var loot=JsonNode.Parse(b.LootJson)!.AsArray().Select(n=>(March:n!["march"]!.GetValue<long>(),Res:n["res"]!.GetValue<int>(),Amount:n["amount"]!.GetValue<long>())).ToList();
        JsonArray Rob(IEnumerable<(long March,int Res,long Amount)> items)=>new(items.GroupBy(l=>l.Res).OrderBy(g=>g.Key)
            .Select(g=>(JsonNode)new JsonObject{["Type"]=1,["SubType"]=g.Key,["Value"]=g.Sum(l=>l.Amount)}).ToArray());
        var selfMarches=own.Where(s=>s.Kind=="march").Select(s=>s.March).ToHashSet();
        var rallyAtk=b.RallyId>0;
        var key=(foe.Kind=="npc"?"npc_":"enemy_")+Key(foe.Kind=="npc"?foe.Npc:foe.Kind=="city"?WorldCharIds.Castle(foe.Character):foe.March);
        var fortRow=foe.Kind=="npc"?P.FortByRowId(foe.Row):null;
        var attack=new JsonObject
        {
            ["CIdt"]=Identity(foe,!attackerSide && rallyAtk,key),
            ["Bts"]=b.StartTick,["Ets"]=endTick,["Pos"]=Pt(b.TargetX,b.TargetY),
            ["Damage"]=Stat(self),["Kill"]=Stat(enemy),
            ["Def"]=won?2:1,["ContrOn"]=false,
            ["NpcKillLoot"]=new JsonArray(),["NpcDamageLoot"]=new JsonArray(),["ExtraLoot"]=new JsonArray(),["NpcAtkExp"]=0,
            ["SelfRobRess"]=attackerSide?Rob(loot.Where(l=>selfMarches.Contains(l.March))):new JsonArray(),
            ["OppsitRobRess"]=attackerSide?new JsonArray():Rob(loot),
            ["ReportShowType"]=1,["StatShowType"]=fortRow?.StatShowType??1,["SelfEquipValue"]=0,["OpsEquipValue"]=0
        };
        if(foe.Kind=="npc")
        {
            // local-fort-v1: like local-combat-v1, BattleReport.ls opens a reward section for every present loot
            // list; only the participant's granted kill loot is sent, with its commander experience.
            attack.Remove("NpcDamageLoot");attack.Remove("ExtraLoot");attack.Remove("NpcKillLoot");
            // Nothing is plundered from a fort: BattleReport.ls (source lines 824, 2195, 2799) opens a rob section for a present list.
            attack.Remove("SelfRobRess");attack.Remove("OppsitRobRess");
            if(attackerSide && FortReward(b.Id,recipient) is { } fortReward)
            {
                if(fortReward.Loot.Length>0)attack["NpcKillLoot"]=new JsonArray(fortReward.Loot.Select(l=>(JsonNode)new JsonObject{["Type"]=l.Type,["SubType"]=l.SubType,["Value"]=l.Value}).ToArray());
                attack["NpcAtkExp"]=fortReward.Exp;
            }
        }
        var me=Ally(lead.Character);
        return new JsonObject
        {
            ["GsId"]=1,["Schema"]=0,["Role"]="",["Bts"]=startSec,["Ets"]=endSec,["Btk"]=b.StartTick,
            ["SelfChar"]=new JsonObject
            {
                ["PId"]=WorldCharIds.Castle(lead.Character),["PName"]=lead.Name,["Abbr"]=me.Abbr,["AId"]=me.Id,["CT"]=lead.Kind=="city"?3:1,
                ["CtId"]=lead.Kind=="city"?WorldCharIds.Castle(lead.Character):lead.March,["Avatar"]="",
                ["IsRally"]=attackerSide && rallyAtk,["IsAuto"]=false,["Idt"]="self_"+Key(lead.Kind=="city"?WorldCharIds.Castle(lead.Character):lead.March),
                ["HId"]=lead.HeroId,["HLv"]=lead.HeroLevel,["HSt"]=lead.HeroStar,["HAw"]=lead.HeroAwaked,
                ["HId2"]=lead.HeroId2,["HLv2"]=lead.HeroLevel2,["HSt2"]=lead.HeroStar2,["HAw2"]=lead.HeroAwaked2,["CastlePos"]=Pt(lead.HomeX,lead.HomeY)
            },
            ["Samples"]=new JsonArray(new JsonObject{["T"]=b.StartTick,["Cnt"]=Sum(self,s=>s.Start)},new JsonObject{["T"]=endTick,["Cnt"]=Sum(self,s=>s.Units)}),
            ["Events"]=new JsonArray(),
            ["Attacks"]=new JsonObject{[key]=attack},
            ["SOv"]=Overview(self),["OOv"]=Overview(enemy)
        };
    }
}
