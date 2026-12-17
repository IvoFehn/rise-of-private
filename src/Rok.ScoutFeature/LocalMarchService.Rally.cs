using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Npgsql;
using Rok.Persistence;

// local-pvp-v1 rallies (ApiCreateRally 1100, ApiReinforceRally 1108, cancel 1103,
// kick 1112, list 1101) on enemy cities and barbarian forts (barbarian_Barbarian
// Type 2), plus the fort spawner. A rally is a captain march waiting at home
// ('rallying'), joiner marches travelling to the captain's city and waiting there,
// and at PrepareEndTime one rally square (the captain march, IsRally) carrying every
// waiting member to the target. Members keep their own rows; losses, loot and the
// way home stay per member.
public sealed partial class LocalMarchService
{
    // ---------------------------------------------------------------- troop request parsing (same contract as 1012)
    private int ParseTroops(IReadOnlyDictionary<string,object?> f,out List<(int Id,int Label)> picks,out Dictionary<int,long> units)
    {
        picks=new();units=new();
        if(f.GetValueOrDefault("Heros") is not List<object?> heroList || f.GetValueOrDefault("Units") is not List<object?> unitList)return BadParam;
        foreach(var h in heroList)
        {
            if(h is not Dictionary<string,object?> hero || hero.GetValueOrDefault("HeroId") is not int id || id<=0)return BadParam;
            picks.Add((id,hero.GetValueOrDefault("Label") is int l?l:1));
        }
        if(picks.Count(p=>p.Label==1)!=1)return TroopMustHaveHero;
        if(picks.Count>2 || picks.Select(p=>p.Id).Distinct().Count()!=picks.Count || picks.Any(p=>p.Label is not (1 or 2)))return BadParam;
        foreach(var u in unitList)
        {
            if(u is not Dictionary<string,object?> unit || unit.GetValueOrDefault("UnitId") is not int unitId || unit.GetValueOrDefault("Count") is not long count)return BadParam;
            if(count==0)continue;
            if(count<0 || !Rules.Units.ContainsKey(unitId) || !units.TryAdd(unitId,count))return BadParam;
        }
        if(units.Count==0 || units.Values.Sum()<Rules.Settings.MinUnits)return DispatchTroopCnt;
        return Ok;
    }
    // Validates commanders/stock/march slots and inserts one march row (stock taken) in the caller's transaction.
    private LocalMarch NewMarch(NpgsqlConnection db,NpgsqlTransaction tx,long account,long character,List<(int Id,int Label)> picks,Dictionary<int,long> units,
        string state,string purpose,double fromX,double fromY,double toX,double toY,long targetId,long now)
    {
        var owned=OwnedHeroes(db,tx,character);
        var heroes=new List<LocalMarchHero>();
        foreach(var (id,label) in picks)
        {
            if(!owned.TryGetValue(id,out var doc))throw new LocalMarchDeniedException(BadParam);
            heroes.Add(Hero(doc,label));
        }
        if(BusyHeroes(db,tx,character).Overlaps(picks.Select(p=>p.Id)))throw new LocalMarchDeniedException(HeroRepeatDispatch);
        var main=heroes.Single(h=>h.Label==1);
        var hall=HallLevel(db,tx,character);
        long capacity;try{capacity=LocalMarchRules.WithCapacityBuff(Rules.Capacity(main.Level,hall),CapacityBuff(db,tx,character));}catch(InvalidDataException){throw new LocalMarchDeniedException(BadParam);}
        if(units.Values.Sum()>capacity)throw new LocalMarchDeniedException(TroopCapacityLimit);
        if(ActiveCount(db,tx,character)>=Rules.MarchLimit(hall))throw new LocalMarchDeniedException(MarchCntLimit);
        foreach(var (unit,count) in units)if(!TakeStock(db,tx,character,unit,count))throw new LocalMarchDeniedException(DispatchTroopCnt);
        var buffs=LocalBuffs.Current;
        var speed=Rules.MarchSpeed(units.Keys,buffs?.GetBuff(db,tx,character,LocalBuffTypes.MarchSpeed)??0);
        var loadBuff=buffs?.GetBuff(db,tx,character,LocalBuffTypes.TroopsLoad)??0;
        var load=checked((long)Math.Floor(units.Sum(p=>(double)Rules.Units[p.Key].Load*p.Value)*(1+Math.Max(0,loadBuff))));
        var name=(string)Scalar(db,tx,"SELECT name FROM characters WHERE id=$1",character)!;
        var home=WorldObjectRegistry.Get(db,tx,WorldCharIds.Castle(character))??throw new LocalMarchDeniedException(CannotMoveToTarget);
        var travel=state=="moving"?LocalMarchRules.TravelMs(WorldCastlePlacement.Distance(fromX,fromY,toX,toY),speed):0;
        var ruleJson=JsonSerializer.Serialize(new{revision=Rules.Revision,pvp=P.Revision,speed,loadBuff,capacity,marchLimit=Rules.MarchLimit(hall),
            units=units.Select(p=>new{unitId=p.Key,speedValue=Rules.Units[p.Key].Speed,load=Rules.Units[p.Key].Load,count=p.Value})});
        var marchId=WorldCharIds.Sequenced(WorldObjectKind.March,(long)Scalar(db,tx,"SELECT nextval('world_object_march_seq')")!);
        var march=new LocalMarch(marchId,account,character,state,purpose,heroes.ToArray(),units.Select(p=>new LocalMarchUnitCount(p.Key,p.Value)).ToArray(),
            speed,load,fromX,fromY,toX,toY,now,checked(now+travel),1,targetId,0,0,0,0,0,0,0,"none",name,hall,home.X,home.Y,now);
        Exec(db,tx,"""
            INSERT INTO local_marches(id,account_id,character_id,state,purpose,heroes,speed,load_capacity,from_x,from_y,to_x,to_y,leg_start_ms,leg_end_ms,leg,
              target_id,player_name,hall_level,home_x,home_y,rule_revision,rule_json,created_ms,updated_ms)
            VALUES($1,$2,$3,$4,$5,$6::jsonb,$7,$8,$9,$10,$11,$12,$13,$14,1,$15,$16,$17,$18,$19,$20,$21::jsonb,$13,$13)
            """,march.Id,account,character,state,purpose,HeroesJson(march.Heroes),speed,load,fromX,fromY,toX,toY,now,march.LegEndMs,
            targetId,name,hall,home.X,home.Y,Rules.Revision,ruleJson);
        foreach(var u in march.Units)Exec(db,tx,"INSERT INTO local_march_units VALUES($1,$2,$3)",march.Id,u.UnitId,u.Count);
        return march;
    }
    private void ChargeRallyAp(NpgsqlConnection db,NpgsqlTransaction tx,LocalMarch m,int cost,long now)
    {
        if(cost<=0)return;
        var (ap,apMs,_)=PlayerState(db,tx,m.Character,now);
        var current=C.ApAt(ap,apMs,now);
        if(current<cost)throw new LocalMarchDeniedException(PveApNotEnough);
        SetAp(db,tx,m.Character,current-cost,now);
        Exec(db,tx,"INSERT INTO local_pvp_ap(march_id,character_id,cost,state,updated_ms) VALUES($1,$2,$3,'paid',$4)",m.Id,m.Character,cost,now);
        Event(db,tx,m,"pve",now);
    }
    private void RefundRallyAp(NpgsqlConnection db,NpgsqlTransaction tx,LocalMarch m,long now)
    {
        if(Scalar(db,tx,"SELECT cost FROM local_pvp_ap WHERE march_id=$1 AND state='paid' FOR UPDATE",m.Id) is not int cost)return;
        var (ap,apMs,_)=PlayerState(db,tx,m.Character,now);
        if(C.Settings.RefundApWithoutBattle)SetAp(db,tx,m.Character,C.ApAt(ap,apMs,now)+cost,now);
        Exec(db,tx,"UPDATE local_pvp_ap SET state=$2,updated_ms=$3 WHERE march_id=$1",m.Id,C.Settings.RefundApWithoutBattle?"refunded":"consumed",now);
        Event(db,tx,m,"pve",now);
    }

    // ---------------------------------------------------------------- 1100 create
    // single (local-kvk-combat-v1): a direct attack (1012 Offensive) on a KvK stronghold runs as a one-member rally without
    // preparation that launches at once; its capacity is the march itself.
    public LocalMarchResult CreateRally(long account,long character,IReadOnlyDictionary<string,object?> f,bool single=false)
    {
        if(Pvp is null || !P.Settings.RallyEnabled)return new(Forbidden);
        var code=ParseTroops(f,out var picks,out var units);
        if(code!=Ok)return new(code);
        if(f.GetValueOrDefault("TargetId") is not long targetId)return new(BadParam);
        long requested=0,prepare=0;
        if(!single)
        {
            if(f.GetValueOrDefault("PrepareTime") is not long asked)return new(BadParam);
            requested=asked;prepare=P.PrepareMs(requested);
            if(prepare<0)return new(BadParam);
        }
        World.EnsureCastle(character);
        return Run(db=>
        {
            using var tx=db.BeginTransaction();var now=NowMs;
            PvpGate(db,tx);Lock(db,tx,account,character);
            try
            {
                var alliance=AllianceIdOf(db,tx,character);
                if(alliance<=0)throw new LocalMarchDeniedException(AsPlayerNoAlliance);
                var castleLevel=BuildingLevel(db,tx,character,LocalPvpRules.BuildingCastle);
                if(!single && P.Settings.RequireCastleBuilding && castleLevel<=0)throw new LocalMarchDeniedException(RallyErr);
                var capacity=single?units.Values.Sum():P.Rally(castleLevel);
                if(capacity<=0)throw new LocalMarchDeniedException(RallyErr);
                if(units.Values.Sum()>capacity)throw new LocalMarchDeniedException(RallyTroopLimit);
                if(Scalar(db,tx,"SELECT EXISTS(SELECT 1 FROM local_pvp_rallies WHERE captain_character=$1 AND state IN ('preparing','marching','fighting'))",character) is true)
                    throw new LocalMarchDeniedException(PlayerRallyOnlyOnce);
                if(Scalar(db,tx,"SELECT EXISTS(SELECT 1 FROM local_pvp_rallies WHERE alliance_id=$1 AND target_id=$2 AND state IN ('preparing','marching','fighting'))",alliance,targetId) is true)
                    throw new LocalMarchDeniedException(RallyTargetExist);
                string kind;long targetCharacter=0;double tx_,ty_;int apCost=0;
                if(WorldCharIds.KindOf(targetId)==WorldObjectKind.Castle && WorldObjectRegistry.Get(db,tx,targetId) is { } castle)
                {
                    targetCharacter=WorldCharIds.CharacterOfCastle(targetId);
                    if(targetCharacter==character || SameAlliance(db,tx,character,targetCharacter))throw new LocalMarchDeniedException(SameAllianceCantAttack);
                    if(!P.Settings.AttackCastles)throw new LocalMarchDeniedException(TargetCantBeRally);
                    if(ShieldEnd(db,tx,targetCharacter)>now)throw new LocalMarchDeniedException(CantAttackWithShield);
                    kind="castle";(tx_,ty_)=(castle.X,castle.Y);
                }
                else if(Fort(db,tx,targetId,true) is { } fort)
                {
                    if(fort.State!="alive" || fort.ExpiresMs<=now)throw new LocalMarchDeniedException(TargetNoFound);
                    if(fort.RallyId is not null)throw new LocalMarchDeniedException(RallyTargetExist);
                    if(IsStronghold(fort) && Strongholds is { } hooks && hooks.RallyDenial(db,tx,fort.Id,alliance,now) is var sd && sd!=Ok)
                        throw new LocalMarchDeniedException(sd); // local-kvk-combat-v1: own alliance / protection
                    kind="fort";(tx_,ty_)=(fort.X,fort.Y);apCost=P.FortByRowId(fort.RowId)?.CostAp??0;
                }
                else if(P.Details is {BuildingRallyEnabled:true} && Territory is not null && LocalAllianceStore.IsBuildingId(targetId) &&
                        LocalAllianceStore.Building(db,tx,targetId) is { } building)
                {
                    // local-pvp-v2: completed flag/fortress of another alliance (UIObjectAllianceBuildingPopUp1 rally button).
                    if(building.State!="done")throw new LocalMarchDeniedException(TargetCantBeRally);
                    if(building.Alliance==alliance)throw new LocalMarchDeniedException(SameAllianceCantAttack);
                    kind="building";(tx_,ty_)=(building.X,building.Y);
                }
                else throw new LocalMarchDeniedException(TargetCantBeRally);
                if(single && (kind!="fort" || Fort(db,tx,targetId,false) is not { } sf || !IsStronghold(sf)))throw new LocalMarchDeniedException(TargetCannotAttack);
                if(ZoneDenial?.Invoke(character,targetId,tx_,ty_) is int zone)throw new LocalMarchDeniedException(zone); // local-kvk-season-v1 gates
                var home=WorldObjectRegistry.Get(db,tx,WorldCharIds.Castle(character))!;
                var m=NewMarch(db,tx,account,character,picks,units,"rallying","rally",home.X,home.Y,home.X,home.Y,targetId,now);
                ChargeRallyAp(db,tx,m,apCost,now);
                var rally=(long)Scalar(db,tx,"""
                    INSERT INTO local_pvp_rallies(alliance_id,captain_character,captain_march,target_id,target_kind,target_character,target_x,target_y,prepare_ms,
                      prepare_start_ms,prepare_end_ms,capacity,ap_cost,state,rule_revision,rule_json,created_ms,updated_ms)
                    VALUES($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11,$12,$13,'preparing',$14,$15::jsonb,$10,$10) RETURNING id
                    """,alliance,character,m.Id,targetId,kind,targetCharacter,tx_,ty_,prepare,now,checked(now+prepare),capacity,apCost,P.Revision,
                    JsonSerializer.Serialize(new{requested,prepare,factor=P.Settings.PrepareFactor,capacity,apCost}))!;
                Exec(db,tx,"UPDATE local_marches SET rally_id=$2 WHERE id=$1",m.Id,rally);
                if(kind=="fort")Exec(db,tx,"UPDATE local_pvp_forts SET rally_id=$2,updated_ms=$3 WHERE id=$1",targetId,rally,now);
                if(kind=="castle"){BreakShield(db,tx,character,now);StartWarfever(db,tx,character,now);}
                Event(db,tx,m,"dispatch",now);
                RallyNotify(db,tx,rally,now);
                Audit(db,tx,character,single?"local_kvk_single_attack":"local_pvp_rally_create",$"rally:{rally},target:{targetId},prepare:{prepare},units:{units.Values.Sum()}",now);
                if(single)
                {
                    // Launch at once: the captain march leaves for the stronghold within this request.
                    LaunchRally(db,tx,Rallies(db,tx,"id=$1 FOR UPDATE",rally).Single(),now);
                    var launched=Marches(db,tx,"m.id=$1",m.Id).Single();
                    tx.Commit();
                    return new LocalMarchResult(Ok,launched,(tx_,ty_));
                }
                tx.Commit();
                return new LocalMarchResult(Ok,m with{RallyId=rally});
            }
            catch(LocalMarchDeniedException denied){tx.Rollback();return new LocalMarchResult(denied.Code);}
        });
    }

    // ---------------------------------------------------------------- 1108 join
    public LocalMarchResult JoinRally(long account,long character,IReadOnlyDictionary<string,object?> f)
    {
        if(Pvp is null || !P.Settings.RallyEnabled)return new(Forbidden);
        var code=ParseTroops(f,out var picks,out var units);
        if(code!=Ok)return new(code);
        if(f.GetValueOrDefault("RallyCaptain") is not long captainId || WorldCharIds.KindOf(captainId)!=WorldObjectKind.Castle)return new(BadParam);
        var captain=WorldCharIds.CharacterOfCastle(captainId);
        World.EnsureCastle(character);
        return Run(db=>
        {
            using var tx=db.BeginTransaction();var now=NowMs;
            PvpGate(db,tx);Lock(db,tx,account,character);
            try
            {
                var rally=Rallies(db,tx,"captain_character=$1 AND state='preparing' FOR UPDATE",captain).SingleOrDefault()??throw new LocalMarchDeniedException(RallyNoFound);
                if(captain==character)throw new LocalMarchDeniedException(RallyTroopExist);
                if(AllianceIdOf(db,tx,character)!=rally.Alliance)throw new LocalMarchDeniedException(CantRallyReinforce);
                if(rally.PrepareEndMs<=now)throw new LocalMarchDeniedException(RallyNoFound);
                if(Scalar(db,tx,"SELECT EXISTS(SELECT 1 FROM local_marches WHERE rally_id=$1 AND character_id=$2 AND (state='rallying' OR (state='moving' AND purpose='rallyjoin')))",rally.Id,character) is true)
                    throw new LocalMarchDeniedException(RallyTroopExist);
                if(RallyUnits(db,tx,rally.Id)+units.Values.Sum()>rally.Capacity)throw new LocalMarchDeniedException(RallyTroopLimit);
                var target=WorldObjectRegistry.Get(db,tx,captainId)??throw new LocalMarchDeniedException(RallyNoFound);
                var home=WorldObjectRegistry.Get(db,tx,WorldCharIds.Castle(character))!;
                var m=NewMarch(db,tx,account,character,picks,units,"moving","rallyjoin",home.X,home.Y,target.X,target.Y,captainId,now);
                ChargeRallyAp(db,tx,m,rally.ApCost,now);
                Exec(db,tx,"UPDATE local_marches SET rally_id=$2 WHERE id=$1",m.Id,rally.Id);
                m=m with{RallyId=rally.Id};
                WorldObjectRegistry.Create(db,tx,WorldObjectKind.March,character,home.X,home.Y,1f,SquarePayload(m,now),m.Id);
                if(rally.TargetKind=="castle"){BreakShield(db,tx,character,now);StartWarfever(db,tx,character,now);}
                Event(db,tx,m,"dispatch",now);
                RallyNotify(db,tx,rally.Id,now);
                Audit(db,tx,character,"local_pvp_rally_join",$"rally:{rally.Id},march:{m.Id},units:{units.Values.Sum()}",now);
                tx.Commit();
                return new LocalMarchResult(Ok,m,(target.X,target.Y));
            }
            catch(LocalMarchDeniedException denied){tx.Rollback();return new LocalMarchResult(denied.Code);}
        });
    }
    private static long RallyUnits(NpgsqlConnection db,NpgsqlTransaction tx,long rally)=>(long)Scalar(db,tx,"""
        SELECT coalesce(sum(u.unit_count),0)::bigint FROM local_marches m JOIN local_march_units u ON u.march_id=m.id
        WHERE m.rally_id=$1 AND (m.state IN ('rallying','fighting') OR (m.state='moving' AND m.purpose IN ('rallyjoin','rally')))
        """,rally)!;
    private LocalMarch ArriveRallyJoin(NpgsqlConnection db,NpgsqlTransaction tx,LocalMarch m,long at,long now)
    {
        var rally=m.RallyId>0?Rallies(db,tx,"id=$1 FOR UPDATE",m.RallyId).SingleOrDefault():null;
        if(rally is null || rally.State!="preparing")
        {
            RefundRallyAp(db,tx,m,now);
            return AdvanceOne(db,tx,GoHome(db,tx,m with{Purpose="station"},m.ToX,m.ToY,at,"rally-gone"),now);
        }
        var waiting=m with{State="rallying",FromX=m.ToX,FromY=m.ToY,LegStartMs=at,LegEndMs=at};
        Save(db,tx,waiting,now);
        if(WorldObjectRegistry.Get(db,tx,m.Id) is not null)WorldObjectRegistry.Remove(db,tx,m.Id);
        Event(db,tx,waiting,"rally-wait",now);
        RallyNotify(db,tx,rally.Id,now);
        return waiting;
    }

    // ---------------------------------------------------------------- lifecycle: launch at PrepareEndTime (or after the waiting phase)
    // fix/rally-join: like the original (RallyHandler 46/47: RallyState.Waiting, ForceOutTime, CalcLeftMoveTime of
    // Marchs) the rally waits after PrepareEndTime for joiners still on their way to the captain's city, at most
    // rally.maxWaitMs (own rule). Launch time = latest arrival within that limit; joiners arriving later turn back
    // home without battle and without losses (AP refunded). New joins are refused once PrepareEndTime has passed.
    public int AdvanceRallies()
    {
        if(Pvp is null)return 0;
        var now=NowMs;
        var due=Read(db=>Rallies(db,null,"state='preparing' AND prepare_end_ms<=$1 ORDER BY id LIMIT 50",now)
            .Where(r=>RallyLaunchAt(db,null,r)<=now).Select(r=>r.Id).ToArray());
        var n=0;
        foreach(var id in due)
            n+=Run(db=>
            {
                using var tx=db.BeginTransaction();
                PvpGate(db,tx);
                var rally=Rallies(db,tx,"id=$1 AND state='preparing' FOR UPDATE",id).SingleOrDefault();
                if(rally is null || !LaunchRally(db,tx,rally,NowMs)){tx.Rollback();return 0;}
                tx.Commit();return 1;
            });
        return n;
    }
    // Joiners still marching to the captain's city or already waiting there (purpose 'rallyjoin').
    private static List<LocalMarch> RallyJoiners(NpgsqlConnection db,NpgsqlTransaction? tx,long rally,bool forUpdate)=>
        Marches(db,tx,"m.rally_id=$1 AND m.state IN ('moving','rallying') AND m.purpose='rallyjoin' ORDER BY m.id"+(forUpdate?" FOR UPDATE OF m":""),rally);
    // Launch time: PrepareEndTime, or the latest joiner arrival (planned or done; a waiting joiner's leg ends at its
    // arrival) within rally.maxWaitMs after it.
    private long RallyLaunchAt(LocalPvpRally r,IEnumerable<LocalMarch> joiners)
    {
        var limit=r.PrepareEndMs+Math.Max(0,P.Settings.MaxWaitMs);
        return joiners.Select(m=>m.LegEndMs).Where(t=>t<=limit).Append(r.PrepareEndMs).Max();
    }
    private long RallyLaunchAt(NpgsqlConnection db,NpgsqlTransaction? tx,LocalPvpRally r)=>RallyLaunchAt(r,RallyJoiners(db,tx,r.Id,false));
    // False: still waiting for a joiner (nothing changed).
    private bool LaunchRally(NpgsqlConnection db,NpgsqlTransaction tx,LocalPvpRally rally,long now)
    {
        foreach(var c in RallyCharacters(db,tx,rally.Id).Append(rally.TargetCharacter).Where(c=>c>0).Distinct().Order())
            Scalar(db,tx,"SELECT id FROM characters WHERE id=$1 FOR UPDATE",c);
        var joiners=RallyJoiners(db,tx,rally.Id,true);
        var at=RallyLaunchAt(rally,joiners);
        if(at>now)return false;
        var captain=Marches(db,tx,"m.id=$1 FOR UPDATE OF m",rally.CaptainMarch).Single();
        foreach(var m in joiners.Where(j=>j.State=="moving"))
        {
            // Arrived in time (normally already settled by Advance): waits in the captain's city and marches along.
            if(m.LegEndMs<=at){ArriveRallyJoin(db,tx,m,m.LegEndMs,now);continue;}
            // Too late (beyond rally.maxWaitMs): turns back from where it is at launch, no battle, no losses.
            RefundRallyAp(db,tx,m,now);
            var p=Clamp(m.PositionAt(at));
            GoHome(db,tx,m with{Purpose="station"},p.X,p.Y,at,"rally-late");
        }
        var members=Marches(db,tx,"m.rally_id=$1 AND m.state='rallying' ORDER BY m.id FOR UPDATE OF m",rally.Id);
        string? invalid=null;double targetX=rally.TargetX,targetY=rally.TargetY;
        if(rally.TargetKind=="castle")
        {
            var castle=WorldObjectRegistry.Get(db,tx,rally.TargetId);
            invalid=castle is null?"target-gone":SameAlliance(db,tx,rally.CaptainCharacter,rally.TargetCharacter)?"allied":ShieldEnd(db,tx,rally.TargetCharacter)>at?"shielded":null;
            if(castle is not null)(targetX,targetY)=(castle.X,castle.Y);
        }
        else if(rally.TargetKind=="building")
        {
            var building=Territory is null?null:LocalAllianceStore.Building(db,tx,rally.TargetId);
            invalid=building is not {State:"done"}?"target-gone":building.Alliance==rally.Alliance?"allied":null;
            if(building is not null)(targetX,targetY)=(building.X,building.Y);
        }
        else if(Fort(db,tx,rally.TargetId,true) is not {State:"alive"} fort || fort.ExpiresMs<=at)invalid="target-gone";
        if(invalid is not null || captain.State!="rallying")
        {
            EndRallyWithoutBattle(db,tx,rally.Id,captain,at,now,invalid??"captain-gone");
            return true;
        }
        foreach(var m in members)Exec(db,tx,"UPDATE local_pvp_ap SET state='consumed',updated_ms=$2 WHERE march_id=$1 AND state='paid'",m.Id,now);
        var speed=members.Min(m=>m.Speed);
        var gap=rally.TargetKind is "castle" or "building"?P.Settings.AttackDistance:C.Settings.AttackDistance;
        var home=(captain.HomeX,captain.HomeY);
        var d=WorldCastlePlacement.Distance(home.Item1,home.Item2,targetX,targetY);
        var (ax,ay)=d>gap && gap>0?Clamp((targetX+(home.Item1-targetX)/d*gap,targetY+(home.Item2-targetY)/d*gap)):(targetX,targetY);
        var travel=LocalMarchRules.TravelMs(WorldCastlePlacement.Distance(home.Item1,home.Item2,ax,ay),speed);
        var moving=captain with{State="moving",Purpose="rally",FromX=home.Item1,FromY=home.Item2,ToX=ax,ToY=ay,LegStartMs=at,LegEndMs=checked(at+travel),Leg=captain.Leg+1,
            TargetId=rally.TargetId};
        Exec(db,tx,"UPDATE local_marches SET speed=$2 WHERE id=$1",captain.Id,speed);
        moving=moving with{Speed=speed};
        Save(db,tx,moving,now);
        PutRallyObject(db,tx,moving,now);
        Exec(db,tx,"""
            INSERT INTO local_pvp_battles(kind,rally_id,attacker_character,attacker_march,target_id,defender_character,state,target_x,target_y,rule_revision,rule_json,created_ms,updated_ms)
            VALUES($1,$2,$3,$4,$5,$6,'marching',$7,$8,$9,$10::jsonb,$11,$11)
            """,rally.TargetKind is "castle" or "building"?rally.TargetKind:"fort",rally.Id,rally.CaptainCharacter,captain.Id,rally.TargetId,rally.TargetCharacter,targetX,targetY,P.Revision,PvpRuleJson(),now);
        Exec(db,tx,"UPDATE local_pvp_rallies SET state='marching',march_start_ms=$2,updated_ms=$3 WHERE id=$1",rally.Id,at,now);
        foreach(var m in members)Event(db,tx,m.Id==captain.Id?moving:m,"rally-march",now);
        if(rally.TargetCharacter>0)RawEvent(db,tx,rally.TargetCharacter,captain.Id,"under-attack",now);
        RallyNotify(db,tx,rally.Id,now);
        AdvanceOne(db,tx,moving,now);
        return true;
    }
    // Rally square arrival: every waiting member fights together.
    private LocalMarch ArriveRally(NpgsqlConnection db,NpgsqlTransaction tx,LocalMarch m,long at,long now)
    {
        var battle=Pvp is null?null:PvpBattles(db,tx,"attacker_march=$1 AND state='marching' FOR UPDATE",m.Id).SingleOrDefault();
        if(battle is null || battle.RallyId<=0)return PvpGoHome(db,tx,m,at,now,"no-target");
        var members=Marches(db,tx,"m.rally_id=$1 AND m.state='rallying' AND m.id<>$2 ORDER BY m.id FOR UPDATE OF m",battle.RallyId,m.Id);
        foreach(var x in members)
        {
            var moved=x with{FromX=m.ToX,FromY=m.ToY,ToX=m.ToX,ToY=m.ToY,LegStartMs=at,LegEndMs=at};
            Save(db,tx,moved,now);
        }
        var attackers=new List<LocalPvpSide>{MarchSide(m)};attackers.AddRange(members.Select(MarchSide));
        Exec(db,tx,"UPDATE local_pvp_rallies SET state='fighting',battle_id=$2,updated_ms=$3 WHERE id=$1",battle.RallyId,battle.Id,now);
        LocalMarch result;
        if(battle.Kind=="castle")result=StartCastleBattle(db,tx,battle,m,attackers,at,now);
        else if(battle.Kind=="building")result=StartBuildingBattle(db,tx,battle,m,attackers,at,now); // local-pvp-v2
        else result=StartFortBattle(db,tx,battle,m,attackers,at,now);
        RallyNotify(db,tx,battle.RallyId,now);
        return result;
    }
    private LocalMarch StartFortBattle(NpgsqlConnection db,NpgsqlTransaction tx,LocalPvpBattle battle,LocalMarch lead,List<LocalPvpSide> attackers,long at,long now)
    {
        var fort=Fort(db,tx,battle.TargetId,true);
        var row=fort is null?null:P.FortByRowId(fort.RowId);
        if(fort is null || row is null || fort.State!="alive" || fort.ExpiresMs<=at)
        {
            CancelPvp(db,tx,battle.Id,now);
            return EndRallyWithoutBattle(db,tx,battle.RallyId,lead,at,now,"target-gone");
        }
        var side=new LocalPvpSide{Kind="npc",Npc=fort.Id,Row=row.Id,HeroId=row.HeroId,HeroLevel=row.HeroLevel,HeroStar=row.HeroStar,HomeX=fort.X,HomeY=fort.Y,Start=new(fort.Units),Units=new(fort.Units)};
        var defenders=StrongholdDefenders(db,tx,fort,side); // local-kvk-season-v1: player garrisons defend a held stronghold
        var fighting=lead with{State="fighting",FromX=lead.ToX,FromY=lead.ToY,LegStartMs=at,LegEndMs=at};
        Save(db,tx,fighting,now);PutRallyObject(db,tx,fighting,now);
        PutFort(db,tx,fort.Id,now,fort.Units,"fighting");
        var startTick=Math.Max(0,World.Tick-(int)Math.Min(int.MaxValue,(now-at)/NativeWorldClock.IntervalMs));
        ApplyWarfever(db,tx,attackers,at);
        Exec(db,tx,"""
            UPDATE local_pvp_battles SET state='fighting',start_ms=$2,start_tick=$3,next_tick_ms=$4,pos_x=$5,pos_y=$6,target_x=$7,target_y=$8,
              atk=$9::jsonb,def=$10::jsonb,updated_ms=$11 WHERE id=$1 AND state='marching'
            """,battle.Id,at,startTick,checked(at+C.Settings.TickMs),lead.ToX,lead.ToY,fort.X,fort.Y,SidesJson(attackers),SidesJson(defenders),now);
        foreach(var c in attackers.Concat(defenders).Select(a=>a.Character).Where(c=>c>0).Distinct())RawEvent(db,tx,c,lead.Id,"pvp-start:"+Key(battle.Id),now);
        return fighting;
    }
    private void EndFort(NpgsqlConnection db,NpgsqlTransaction tx,LocalPvpBattle battle,bool won,long now,List<CombatFrame> frames)
    {
        var fort=Fort(db,tx,battle.TargetId,true);if(fort is null)return;
        if(won && IsStronghold(fort) && Strongholds is { } hooks)
        {
            // local-kvk-combat-v1: the stronghold stays; the attacking alliance owns it (no NPC garrison afterwards).
            Exec(db,tx,"UPDATE local_pvp_forts SET state='alive',units='{}'::jsonb,rally_id=NULL,updated_ms=$2 WHERE id=$1",fort.Id,now);
            var alliance=AllianceIdOf(db,tx,battle.AttackerCharacter);
            hooks.Captured(db,tx,fort.Id,alliance,battle.Atk.Select(s=>s.Character).Where(c=>c>0).Distinct().ToArray(),battle.Id,now);
            PutFort(db,tx,fort.Id,now,new Dictionary<int,long>(),"alive");
            MarkFortReward(db,tx,battle,now);
            return;
        }
        if(won)
        {
            Exec(db,tx,"UPDATE local_pvp_forts SET state='dead',units='{}'::jsonb,rally_id=NULL,removed_ms=$2,updated_ms=$2 WHERE id=$1",fort.Id,now);
            MarkFortReward(db,tx,battle,now); // local-fort-v1
            if(WorldObjectRegistry.Get(db,tx,fort.Id) is not null)WorldObjectRegistry.Remove(db,tx,fort.Id);
            frames.Add(new(fort.X,fort.Y,battle.AttackerCharacter,_protocol.Frame("ApiCharDisappearNtf",new Dictionary<string,object?>
            {
                ["CharId"]=fort.Id,["Tick"]=World.Tick,["Dead"]=true,["Immediate"]=false,["PlayerId"]=(long)LocalCombatRules.NpcPlayer,
                ["Pos"]=Pos(fort.X,fort.Y),["DeadAnima"]=true,["SquareBeKilled"]=true
            }),fort.Id));
        }
        else
        {
            var row=P.FortByRowId(fort.RowId);
            // local-kvk-season-v1: a held stronghold keeps its empty NPC side after a repelled attack (the player garrison defended it).
            var held=IsStronghold(fort) && Strongholds is { } sh && sh.Held(db,tx,fort.Id);
            var units=held?battle.Def[0].Units:row?.Recover??true?fort.MaxUnits:battle.Def[0].Units;
            Exec(db,tx,"UPDATE local_pvp_forts SET state='alive',units=$2::jsonb,rally_id=NULL,updated_ms=$3 WHERE id=$1",fort.Id,Json(units),now);
            PutFort(db,tx,fort.Id,now,units,"alive");
        }
    }
    // All members go home (cancel, invalid target); AP paid for the rally is refunded.
    private LocalMarch EndRallyWithoutBattle(NpgsqlConnection db,NpgsqlTransaction tx,long rallyId,LocalMarch lead,long at,long now,string reason)
    {
        LocalMarch result=lead;
        foreach(var m in Marches(db,tx,"m.rally_id=$1 AND m.state<>'done' AND (m.state IN ('rallying','fighting') OR m.purpose IN ('rally','rallyjoin')) ORDER BY m.id FOR UPDATE OF m",rallyId))
        {
            RefundRallyAp(db,tx,m,now);
            var p=m.State=="moving"?Clamp(m.PositionAt(at)):(m.ToX,m.ToY);
            var back=GoHome(db,tx,m with{Purpose="station"},p.Item1,p.Item2,at,"rally-"+reason);
            if(m.Id==lead.Id)result=back;
        }
        foreach(var b in PvpBattles(db,tx,"rally_id=$1 AND state='marching'",rallyId))CancelPvp(db,tx,b.Id,now);
        Exec(db,tx,"UPDATE local_pvp_rallies SET state='cancelled',updated_ms=$2 WHERE id=$1 AND state IN ('preparing','marching','fighting')",rallyId,now);
        Exec(db,tx,"UPDATE local_pvp_forts SET rally_id=NULL,updated_ms=$2 WHERE rally_id=$1",rallyId,now);
        RallyNotify(db,tx,rallyId,now);
        Audit(db,tx,lead.Character,"local_pvp_rally_cancel",$"rally:{rallyId},reason:{reason}",now);
        return result;
    }
    // local-pvp-v2: rally on a foreign alliance flag/fortress. Completed alliance buildings take no garrison in
    // local-alliance-territory-v1, so the rally square wins on arrival (0 ticks, like an undefended city); own rule: the building
    // is destroyed (removed with its territory cells, FinishRally). Every member gets the ordinary PvP report.
    private bool _territoryDirty;
    private LocalMarch StartBuildingBattle(NpgsqlConnection db,NpgsqlTransaction tx,LocalPvpBattle battle,LocalMarch lead,List<LocalPvpSide> attackers,long at,long now)
    {
        var building=Territory is null?null:LocalAllianceStore.Building(db,tx,battle.TargetId,true);
        if(building is not {State:"done"} || building.Alliance==AllianceIdOf(db,tx,lead.Character))
        {
            CancelPvp(db,tx,battle.Id,now);
            return EndRallyWithoutBattle(db,tx,battle.RallyId,lead,at,now,"target-gone");
        }
        // The defending side is the building itself, represented by the alliance leader (report "CIdt" and his defence report);
        // it has no troops, so nobody is hurt.
        var leader=Scalar(db,tx,"SELECT owner_id FROM local_alliances WHERE id=$1",building.Alliance) as long? ?? 0;
        var side=new LocalPvpSide{Kind="march",Character=leader,March=building.Id,HomeX=building.X,HomeY=building.Y,
            Name=leader>0?Scalar(db,tx,"SELECT name FROM characters WHERE id=$1",leader) as string??"":""};
        var fighting=lead with{State="fighting",FromX=lead.ToX,FromY=lead.ToY,LegStartMs=at,LegEndMs=at};
        Save(db,tx,fighting,now);PutRallyObject(db,tx,fighting,now);
        var startTick=Math.Max(0,World.Tick-(int)Math.Min(int.MaxValue,(now-at)/NativeWorldClock.IntervalMs));
        Exec(db,tx,"""
            UPDATE local_pvp_battles SET state='fighting',start_ms=$2,start_tick=$3,next_tick_ms=$4,pos_x=$5,pos_y=$6,target_x=$7,target_y=$8,
              atk=$9::jsonb,def=$10::jsonb,updated_ms=$11 WHERE id=$1 AND state='marching'
            """,battle.Id,at,startTick,checked(at+C.Settings.TickMs),lead.ToX,lead.ToY,building.X,building.Y,SidesJson(attackers),SidesJson([side]),now);
        foreach(var c in attackers.Select(a=>a.Character).Distinct())RawEvent(db,tx,c,lead.Id,"pvp-start:"+Key(battle.Id),now);
        var started=PvpBattles(db,tx,"id=$1",battle.Id).Single();
        return EndPvpBattle(db,tx,started,"won",at,now,new List<CombatFrame>()).Lead??fighting;
    }
    private void DestroyRalliedBuilding(NpgsqlConnection db,NpgsqlTransaction tx,LocalPvpRally rally,long now)
    {
        if(Territory is null || LocalAllianceStore.Building(db,tx,rally.TargetId,true) is not {State:"done"} building)return;
        if(Scalar(db,tx,"SELECT state FROM local_pvp_battles WHERE rally_id=$1 ORDER BY id DESC LIMIT 1",rally.Id) as string!="won")return;
        Territory.ExpireLocked(db,tx,building,now); // removes building, map object and notifies its members (territory_removed)
        Exec(db,tx,"UPDATE local_alliance_buildings SET removed_reason='pvp-destroyed' WHERE id=$1",building.Id);
        Audit(db,tx,rally.CaptainCharacter,"local_pvp_building_destroyed",$"rally:{rally.Id},building:{building.Id},alliance:{building.Alliance},type:{building.Type}",now);
        _territoryDirty=true;
    }
    public int PushTerritoryIfDirty()
    {
        if(!_territoryDirty || Territory is null)return 0;
        _territoryDirty=false;return PushTerritory();
    }
    private void FinishRally(NpgsqlConnection db,NpgsqlTransaction tx,long rallyId,long now)
    {
        if(P.Details is {BuildingRallyEnabled:true} && Rallies(db,tx,"id=$1",rallyId).SingleOrDefault() is {TargetKind:"building"} finished)
            DestroyRalliedBuilding(db,tx,finished,now);
        Exec(db,tx,"UPDATE local_pvp_rallies SET state='done',updated_ms=$2 WHERE id=$1 AND state IN ('preparing','marching','fighting')",rallyId,now);
        Exec(db,tx,"UPDATE local_pvp_forts SET rally_id=NULL,updated_ms=$2 WHERE rally_id=$1 AND state IN ('alive','fighting')",rallyId,now);
        RallyNotify(db,tx,rallyId,now);
    }

    // ---------------------------------------------------------------- 1103 cancel, 1112 kick, recall hooks
    public int CancelRally(long account,long character)=>Run(db=>
    {
        using var tx=db.BeginTransaction();var now=NowMs;
        PvpGate(db,tx);Lock(db,tx,account,character);
        var rally=Rallies(db,tx,"captain_character=$1 AND state='preparing' FOR UPDATE",character).SingleOrDefault();
        if(rally is null){tx.Rollback();return RallyNoFound;}
        foreach(var c in RallyCharacters(db,tx,rally.Id).Where(c=>c!=character).Order())Scalar(db,tx,"SELECT id FROM characters WHERE id=$1 FOR UPDATE",c);
        var captain=Marches(db,tx,"m.id=$1 FOR UPDATE OF m",rally.CaptainMarch).Single();
        EndRallyWithoutBattle(db,tx,rally.Id,captain,now,now,"cancelled");
        tx.Commit();return Ok;
    });
    public int KickRallyMember(long account,long character,long kickedPlayer,long kickedTroop)=>Run(db=>
    {
        using var tx=db.BeginTransaction();var now=NowMs;
        PvpGate(db,tx);Lock(db,tx,account,character);
        var rally=Rallies(db,tx,"captain_character=$1 AND state='preparing' FOR UPDATE",character).SingleOrDefault();
        if(rally is null){tx.Rollback();return RallyNoFound;}
        var kicked=WorldCharIds.KindOf(kickedPlayer)==WorldObjectKind.Castle?WorldCharIds.CharacterOfCastle(kickedPlayer):0;
        if(kicked<=0 || kicked==character){tx.Rollback();return BadParam;}
        Scalar(db,tx,"SELECT id FROM characters WHERE id=$1 FOR UPDATE",kicked);
        var targets=Marches(db,tx,"m.rally_id=$1 AND m.character_id=$2 AND (m.state='rallying' OR (m.state='moving' AND m.purpose='rallyjoin')) FOR UPDATE OF m",rally.Id,kicked)
            .Where(m=>kickedTroop<=0 || m.Id==kickedTroop).ToArray();
        if(targets.Length==0){tx.Rollback();return BadTroopId;}
        foreach(var m in targets)
        {
            RefundRallyAp(db,tx,m,now);
            var p=m.State=="moving"?Clamp(m.PositionAt(now)):(m.ToX,m.ToY);
            GoHome(db,tx,m with{Purpose="station"},p.Item1,p.Item2,now,"rally-kicked");
        }
        RallyNotify(db,tx,rally.Id,now);
        tx.Commit();return Ok;
    });
    private LocalMarch? RallyRecall(NpgsqlConnection db,NpgsqlTransaction tx,LocalMarch m,long now)
    {
        var rally=Rallies(db,tx,"id=$1 FOR UPDATE",m.RallyId).SingleOrDefault();
        if(rally is null || rally.State is "done" or "cancelled")return null;
        var member=m.State=="rallying" || m.Purpose is "rally" or "rallyjoin";
        if(!member)return null;
        foreach(var c in RallyCharacters(db,tx,rally.Id).Append(rally.TargetCharacter).Where(c=>c>0).Distinct().Order())Scalar(db,tx,"SELECT id FROM characters WHERE id=$1 FOR UPDATE",c);
        if(m.Id==rally.CaptainMarch)
        {
            // The captain recalls: the whole rally returns (before or while marching).
            if(rally.State is "preparing" or "marching")
            {
                var at=now;
                var lead=Marches(db,tx,"m.id=$1 FOR UPDATE OF m",m.Id).Single();
                return EndRallyWithoutBattle(db,tx,rally.Id,lead,at,now,"recalled");
            }
            throw new LocalMarchDeniedException(Forbidden);
        }
        if(rally.State!="preparing")throw new LocalMarchDeniedException(RallySquareCantMove);
        RefundRallyAp(db,tx,m,now);
        var p=m.State=="moving"?Clamp(m.PositionAt(now)):(m.ToX,m.ToY);
        var back=GoHome(db,tx,m with{Purpose="station"},p.Item1,p.Item2,now,"rally-leave");
        RallyNotify(db,tx,rally.Id,now);
        return back;
    }

    // ---------------------------------------------------------------- presentation
    private void PutRallyObject(NpgsqlConnection db,NpgsqlTransaction tx,LocalMarch captain,long now)
    {
        var members=captain.RallyId>0?Marches(db,tx,"m.rally_id=$1 AND m.state IN ('rallying') AND m.id<>$2 ORDER BY m.id",captain.RallyId,captain.Id):[];
        var square=Square(captain,now);
        square["IsRally"]=true;
        square["Troops"]=new object[]{Troop(captain)}.Concat(members.Select(x=>(object)Troop(x))).ToArray();
        var payload=JsonSerializer.Serialize(new Dictionary<string,object?>{["wire"]="Squares",["fields"]=square});
        var (x,y)=Clamp(captain.State is "moving" or "returning"?(captain.FromX,captain.FromY):(captain.ToX,captain.ToY));
        if(WorldObjectRegistry.Get(db,tx,captain.Id) is not { } o){WorldObjectRegistry.Create(db,tx,WorldObjectKind.March,captain.Character,x,y,1f,payload,captain.Id);return;}
        if(o.X!=x || o.Y!=y)WorldObjectRegistry.Move(db,tx,captain.Id,x,y);
        WorldObjectRegistry.UpdatePayload(db,tx,captain.Id,payload);
    }
    private void RallyNotify(NpgsqlConnection db,NpgsqlTransaction tx,long rallyId,long now)
    {
        var rally=Rallies(db,tx,"id=$1",rallyId).Single();
        var recipients=AllianceMembers(db,tx,rally.Alliance).ToHashSet();
        if(rally.TargetCharacter>0)
        {
            recipients.Add(rally.TargetCharacter);
            foreach(var c in AllianceMembers(db,tx,AllianceIdOf(db,tx,rally.TargetCharacter)))recipients.Add(c);
        }
        foreach(var c in recipients.Order())RawEvent(db,tx,c,rally.CaptainMarch,"rally:"+Key(rally.Id),now);
    }
    private static long[] RallyCharacters(NpgsqlConnection db,NpgsqlTransaction tx,long rally)
    {
        using var c=Cmd(db,tx,"SELECT DISTINCT character_id FROM local_marches WHERE rally_id=$1 AND state<>'done' ORDER BY character_id",rally);
        using var r=c.ExecuteReader();var list=new List<long>();while(r.Read())list.Add(r.GetInt64(0));return list.ToArray();
    }
    public LocalPvpRally? Rally(long id)=>Read(db=>Rallies(db,null,"id=$1",id).SingleOrDefault());
    // 1101: rallies of my alliance, and rallies against me or my alliance.
    public (IReadOnlyList<LocalPvpRally> Mine,IReadOnlyList<LocalPvpRally> Against) RallyList(long character)=>Read(db=>
    {
        var alliance=AllianceIdOf(db,null,character);
        var mine=alliance>0?Rallies(db,null,"alliance_id=$1 AND state IN ('preparing','marching','fighting') ORDER BY id",alliance):[];
        var targets=alliance>0?AllianceMembers(db,null,alliance):[character];
        var against=Rallies(db,null,"target_character=ANY($1) AND state IN ('preparing','marching','fighting') ORDER BY id",targets.Length==0?[character]:targets);
        return((IReadOnlyList<LocalPvpRally>)mine,(IReadOnlyList<LocalPvpRally>)against);
    });
    public bool Rallied(long character,long target)=>Read(db=>AllianceIdOf(db,null,character) is var a && a>0 &&
        Scalar(db,null,"SELECT EXISTS(SELECT 1 FROM local_pvp_rallies WHERE alliance_id=$1 AND target_id=$2 AND state IN ('preparing','marching','fighting'))",a,target) is true);
    // MapRally as read by RallyHandler.BuildRally / BuildRallyTargetInfo (protos 49/50).
    public Dictionary<string,object?> MapRally(LocalPvpRally r)=>Read(db=>
    {
        var now=NowMs;
        var captainCastle=WorldObjectRegistry.Get(db,null,WorldCharIds.Castle(r.CaptainCharacter));
        var captain=Marches(db,null,"m.id=$1",r.CaptainMarch).SingleOrDefault();
        // Troops: every member at the captain's city or in the rally square (captain included).
        var members=Marches(db,null,"m.rally_id=$1 AND (m.state IN ('rallying','fighting') OR (m.state='moving' AND m.purpose='rally')) ORDER BY m.id",r.Id);
        var coming=Marches(db,null,"m.rally_id=$1 AND m.state='moving' AND m.purpose='rallyjoin' ORDER BY m.id",r.Id);
        var ally=AllianceInfo(db,null,r.Alliance);
        var captainName=(string)Scalar(db,null,"SELECT name FROM characters WHERE id=$1",r.CaptainCharacter)!;
        var target=new Dictionary<string,object?>
        {
            ["Type"]=r.TargetKind=="castle"?3:1,["TargetId"]=r.TargetId,["Pos"]=Pos(r.TargetX,r.TargetY),["Avatar"]="",["Heros"]=Array.Empty<object>(),
            ["IsNPC"]=r.TargetKind=="fort",["PlayerId"]=r.TargetKind=="castle"?WorldCharIds.Castle(r.TargetCharacter):(long)LocalCombatRules.NpcPlayer
        };
        if(r.TargetKind=="castle")
        {
            target["Name"]=Scalar(db,null,"SELECT name FROM characters WHERE id=$1",r.TargetCharacter) as string??"";
            target["AsAbbr"]=AllianceInfo(db,null,AllianceIdOf(db,null,r.TargetCharacter))?.Abbr??"";
        }
        else if(r.TargetKind=="building")
        {
            // local-pvp-v2: MapRallyTargetInfo of an alliance building (RallyHandler 49: CharType AllianceBuilding 7 + AllianceBuildingType).
            var building=LocalAllianceStore.Building(db,null,r.TargetId);var owner=building is null?null:AllianceInfo(db,null,building.Alliance);
            target["Type"]=7;target["IsNPC"]=false;target["PlayerId"]=0L;target["AllianceBuildingType"]=building?.Type??1;
            target["Name"]=owner?.Name??"";target["AsAbbr"]=owner?.Abbr??"";target["AsId"]=building?.Alliance??0L;
        }
        else
        {
            target["Name"]="";target["AsAbbr"]="";
            var fort=Fort(db,null,r.TargetId,false);var row=fort is null?null:P.FortByRowId(fort.RowId);
            target["NpcInfo"]=new Dictionary<string,object?>{["NpcType"]=row?.Id??0,["BType"]=LocalPvpRules.NpcBarFort,
                ["DisappearTick"]=fort is null?0:World.Tick+(int)Math.Clamp((fort.ExpiresMs-now)/NativeWorldClock.IntervalMs,0,int.MaxValue/2)};
            target["Heros"]=row is null?Array.Empty<object>():new object[]{new Dictionary<string,object?>{["HeroId"]=row.HeroId,["Label"]=1,["Level"]=row.HeroLevel,["Star"]=row.HeroStar}};
        }
        var rally=new Dictionary<string,object?>
        {
            ["Captain"]=WorldCharIds.Castle(r.CaptainCharacter),["CaptainName"]=captainName,["CaptainPos"]=Pos(captainCastle?.X??0,captainCastle?.Y??0),
            ["CaptainCharId"]=WorldCharIds.Castle(r.CaptainCharacter),["CaptainAsAbbr"]=ally?.Abbr??"",["CaptainAvatar"]="",["TargetInfo"]=target,
            ["Troops"]=members.Select(m=>(object)Troop(m)).ToArray(),["Marchs"]=coming.Select(m=>(object)Square(m,now)).ToArray(),
            ["PrepareStartTime"]=r.PrepareStartMs,["PrepareEndTime"]=r.PrepareEndMs,["MarchStartTime"]=r.MarchStartMs,
            ["TroopLimit"]=r.Capacity,["MarchLimit"]=50,["AllianceId"]=r.Alliance,["Creator"]=WorldCharIds.Castle(r.CaptainCharacter),["RallyType"]=0,["CanReserve"]=false
        };
        // fix/rally-join: waiting phase after PrepareEndTime (RallyHandler 46/47 RallyState.Waiting): planned launch time.
        if(r.State=="preparing" && r.PrepareEndMs<=now && coming.Count>0)rally["ForceOutTime"]=RallyLaunchAt(r,coming.Concat(members.Where(m=>m.Purpose=="rallyjoin")));
        if(r.State is "marching" or "fighting" && captain is {Active:true})
        {
            var square=Square(captain,now);square["IsRally"]=true;
            square["Troops"]=new object[]{Troop(captain)}.Concat(members.Where(m=>m.Id!=captain.Id).Select(m=>(object)Troop(m))).ToArray();
            rally["Square"]=square;
            // Clienttest rallyint-001 ("Kapazitaet 4.316/25.000" for 2.158 units): RallyHandler.ls (source lines 1059-1069)
            // adds Troops + Marchs + Square.Troops - three disjoint lists. Once the rally square is out,
            // its members travel in the square only.
            rally["Troops"]=Array.Empty<object>();
        }
        return rally;
    });

    // ---------------------------------------------------------------- forts (barbarian_Barbarian Type 2)
    public sealed record LocalFort(long Id,int RowId,int Level,double X,double Y,Dictionary<int,long> Units,Dictionary<int,long> MaxUnits,string State,long? RallyId,string Origin,long ExpiresMs);
    private static LocalFort? Fort(NpgsqlConnection db,NpgsqlTransaction? tx,long id,bool forUpdate)
    {
        if(WorldCharIds.KindOf(id)!=WorldObjectKind.Npc || Scalar(db,tx,"SELECT to_regclass('local_pvp_forts') IS NOT NULL") is not true)return null;
        return Forts(db,tx,"id=$1 AND removed_ms IS NULL"+(forUpdate?" FOR UPDATE":""),id).SingleOrDefault();
    }
    private static List<LocalFort> Forts(NpgsqlConnection db,NpgsqlTransaction? tx,string where,params object[] args)
    {
        using var c=Cmd(db,tx,"SELECT id,row_id,level,x,y,units::text,max_units::text,state,rally_id,origin,expires_ms FROM local_pvp_forts WHERE "+where,args);
        using var r=c.ExecuteReader();var list=new List<LocalFort>();
        while(r.Read())list.Add(new(r.GetInt64(0),r.GetInt32(1),r.GetInt32(2),r.GetDouble(3),r.GetDouble(4),Units(r.GetString(5)),Units(r.GetString(6)),r.GetString(7),
            r.IsDBNull(8)?null:r.GetInt64(8),r.GetString(9),r.GetInt64(10)));
        return list;
    }
    public LocalFort? GetFort(long id)=>Read(db=>Fort(db,null,id,false));
    public IReadOnlyList<LocalFort> LiveForts()=>Read(db=>Pvp is null?[]:Forts(db,null,"removed_ms IS NULL ORDER BY id"));
    public IReadOnlyList<LocalFort> SearchForts(long character,int level)
    {
        if(Pvp is null)return [];
        var castle=World.EnsureCastle(character);var now=NowMs;
        return Read(db=>Forts(db,null,"removed_ms IS NULL AND state='alive' AND rally_id IS NULL AND level=$1 AND expires_ms>$2 AND origin NOT LIKE 'stronghold:%'",level,now))
            .OrderBy(f=>WorldCastlePlacement.Distance(f.X,f.Y,castle.X,castle.Y)).ThenBy(f=>f.Id).Take(C.Settings.SearchResults).ToArray();
    }
    public int RefreshForts(bool force=false)
    {
        if(Pvp is null || !P.Settings.FortsEnabled || P.Forts.Count==0)return 0;
        var now=NowMs;
        if(!force && now-_lastFortRefreshMs<C.RefreshSeconds*1000L)return 0;
        _lastFortRefreshMs=now;
        return Run(db=>
        {
            using var tx=db.BeginTransaction();
            Exec(db,tx,"SELECT pg_advisory_xact_lock($1)",FortLock);
            var changes=0;
            foreach(var expired in Forts(db,tx,"removed_ms IS NULL AND state='alive' AND rally_id IS NULL AND expires_ms<=$1",now))
            {
                Exec(db,tx,"UPDATE local_pvp_forts SET state='expired',removed_ms=$2,updated_ms=$2 WHERE id=$1",expired.Id,now);
                if(WorldObjectRegistry.Get(db,tx,expired.Id) is not null)WorldObjectRegistry.Remove(db,tx,expired.Id);
                changes++;
            }
            if(!_fortsRebased)
            {
                // local-world-terrain-npc-v1: forts spawned on blocked terrain before this rule (not in a rally)
                changes+=DespawnBlocked(db,tx,"local_pvp_forts",WorldTerrainObject.Fort,"state='alive' AND rally_id IS NULL",now);
                foreach(var live in Forts(db,tx,"removed_ms IS NULL"))
                {
                    PutFort(db,tx,live.Id,now,live.Units,live.State);
                    LogFort("present",live.Id,live.Level,live.X,live.Y,live.Origin);
                }
                _fortsRebased=true;
            }
            var placement=World.Config.Placement;var fortLevels=P.Forts.Keys.OrderBy(k=>k).ToArray();
            changes+=EnsureNearCastleForts(db,tx,now); // local-fort-v1 test option nearCastleTiles
            foreach(var castle in WorldObjectRegistry.All(db,tx,WorldObjectKind.Castle))
            {
                var origin="fort-castle:"+Key(castle.CharId);
                var have=(long)Scalar(db,tx,"SELECT count(*) FROM local_pvp_forts WHERE origin=$1 AND removed_ms IS NULL",origin)!;
                var home=WorldCastlePlacement.OnHomeMap(db,tx,castle);
                for(var i=have;i<P.Settings.FortsPerCastle;i++)
                {
                    var spot=FreeSpot(db,tx,placement,WorldTerrainObject.Fort,home,()=>
                    {
                        var angle=_random.NextDouble()*Math.PI*2;var rr=placement.MinCastleDistance+_random.NextDouble()*(P.Settings.FortRadius-placement.MinCastleDistance);
                        return(Math.Round(castle.X+Math.Cos(angle)*rr),Math.Round(castle.Y+Math.Sin(angle)*rr));
                    });
                    if(spot is null)break;
                    SpawnFort(db,tx,origin,spot.Value.X,spot.Value.Y,1,now);changes++; // own rule: level 1 near every city
                }
            }
            var global=(long)Scalar(db,tx,"SELECT count(*) FROM local_pvp_forts WHERE origin='global' AND removed_ms IS NULL")!;
            var span=WorldGrid.Extent-2*placement.Margin;
            for(var i=global;i<P.Settings.FortsGlobal;i++)
            {
                var spot=FreeSpot(db,tx,placement,WorldTerrainObject.Fort,true,()=>(Math.Round(placement.Margin+_random.NextDouble()*span),Math.Round(placement.Margin+_random.NextDouble()*span)));
                if(spot is null)break;
                SpawnFort(db,tx,"global",spot.Value.X,spot.Value.Y,fortLevels[_random.Next(fortLevels.Length)],now);changes++; // only loaded levels (local-world-pve-v1: 1-15)
            }
            tx.Commit();return changes;
        });
    }
    private LocalFort SpawnFort(NpgsqlConnection db,NpgsqlTransaction tx,string origin,double x,double y,int level,long now)
    {
        var row=P.Forts[level];
        var id=WorldCharIds.Sequenced(WorldObjectKind.Npc,(long)Scalar(db,tx,"SELECT nextval('world_object_npc_seq')")!);
        var units=row.Units.GroupBy(u=>u.UnitId).ToDictionary(g=>g.Key,g=>g.Sum(u=>u.Count));
        var expires=checked(now+1000L*(row.DisappearSeconds>0?row.DisappearSeconds:86400));
        Exec(db,tx,"INSERT INTO local_pvp_forts(id,row_id,level,x,y,units,max_units,state,origin,created_ms,expires_ms,updated_ms,rule_revision) VALUES($1,$2,$3,$4,$5,$6::jsonb,$6::jsonb,'alive',$7,$8,$9,$8,$10)",
            id,row.Id,level,x,y,Json(units),origin,now,expires,P.Revision);
        var fort=new LocalFort(id,row.Id,level,x,y,units,units,"alive",null,origin,expires);
        WorldObjectRegistry.Create(db,tx,WorldObjectKind.Npc,null,x,y,row.Radius,FortPayload(fort,now),id);
        LogFort("spawned",id,level,x,y,origin);
        return fort;
    }
    public LocalFort SpawnFortAt(double x,double y,int level)=>Run(db=>
    {
        using var tx=db.BeginTransaction();Exec(db,tx,"SELECT pg_advisory_xact_lock($1)",FortLock);
        var f=SpawnFort(db,tx,"explicit",x,y,level,NowMs);tx.Commit();return f;
    });
    private void PutFort(NpgsqlConnection db,NpgsqlTransaction tx,long id,long now,Dictionary<int,long> units,string state)
    {
        if(Fort(db,tx,id,false) is not { } f || WorldObjectRegistry.Get(db,tx,id) is null)return;
        Exec(db,tx,"UPDATE local_pvp_forts SET units=$2::jsonb,state=$3,updated_ms=$4 WHERE id=$1 AND removed_ms IS NULL",id,Json(units),state,now);
        // local-kvk-combat-v1: a stronghold keeps its MapFortress/MapPass look.
        WorldObjectRegistry.UpdatePayload(db,tx,id,IsStronghold(f) && Strongholds is { } hooks?hooks.Payload(db,tx,id,state,now):FortPayload(f with{Units=units,State=state},now));
    }
    private string FortPayload(LocalFort f,long now)=>JsonSerializer.Serialize(new Dictionary<string,object?>{["wire"]="Squares",["fields"]=FortSquare(f,now)});
    // MapSquare of a fort: PlayerId -2, NpcInfo{NpcType=row ID, BType=NpcBarFort 2, DisappearTick absolute}.
    public Dictionary<string,object?> FortSquare(LocalFort f,long now)
    {
        var row=P.FortByRowId(f.RowId)!;
        var disappear=World.Tick+(int)Math.Clamp((f.ExpiresMs-now)/NativeWorldClock.IntervalMs,0,int.MaxValue/2);
        var hero=new Dictionary<string,object?>{["HeroId"]=row.HeroId,["Level"]=row.HeroLevel,["Star"]=row.HeroStar,["Label"]=1,["Awaked"]=false,["Skills"]=Array.Empty<object>()};
        var units=f.MaxUnits.OrderBy(p=>p.Key).Select(p=>(UnitId:p.Key,Count:f.Units.GetValueOrDefault(p.Key),Max:p.Value)).ToArray();
        return new()
        {
            ["Char"]=new Dictionary<string,object?>{["Id"]=f.Id,["Type"]=1,["Pos"]=Pos(f.X,f.Y),["Radius"]=row.Radius,["Dir"]=Pos(0,1),["AllianceId"]=0L},
            ["PlayerId"]=(long)LocalCombatRules.NpcPlayer,["Name"]="",["State"]=1,["IsFighting"]=f.State=="fighting",["TownCenterLevel"]=0,
            ["NpcInfo"]=new Dictionary<string,object?>{["NpcType"]=row.Id,["DisappearTick"]=disappear,["BType"]=LocalPvpRules.NpcBarFort},
            ["Captain"]=new Dictionary<string,object?>{["PlayerId"]=(long)LocalCombatRules.NpcPlayer,["PlayerName"]="",["TroopId"]=f.Id,["Heros"]=new object[]{hero},
                ["Rage"]=new Dictionary<string,object?>{["Cur"]=0L,["Max"]=1000L},["SkillSystem"]=new Dictionary<string,object?>()},
            ["Troops"]=new object[]{new Dictionary<string,object?>
            {
                ["TroopId"]=f.Id,["PlayerId"]=(long)LocalCombatRules.NpcPlayer,["PlayerName"]="",
                ["Heros"]=new object[]{new Dictionary<string,object?>{["HeroId"]=row.HeroId,["Label"]=1,["Level"]=row.HeroLevel,["Star"]=row.HeroStar,["Awaked"]=false}},
                ["HeroLevel"]=row.HeroLevel,["TransferLimit"]=0,["TransferMax"]=0,["TransferUpdateTime"]=0L,
                ["Units"]=units.Select(u=>(object)new Dictionary<string,object?>{["UnitId"]=u.UnitId,["Count"]=u.Count,["MaxCount"]=u.Max}).ToArray(),
                ["SUnits"]=units.Select(u=>(object)new Dictionary<string,object?>{["UnitId"]=u.UnitId,["Count"]=(int)Math.Min(int.MaxValue,u.Count),["MaxCount"]=(int)Math.Min(int.MaxValue,u.Max)}).ToArray()
            }}
        };
    }

    private static List<LocalPvpRally> Rallies(NpgsqlConnection db,NpgsqlTransaction? tx,string where,params object[] args)
    {
        using var c=Cmd(db,tx,"""
            SELECT id,alliance_id,captain_character,captain_march,target_id,target_kind,target_character,target_x,target_y,prepare_ms,prepare_start_ms,prepare_end_ms,
              march_start_ms,capacity,ap_cost,state,coalesce(battle_id,0),created_ms FROM local_pvp_rallies
            """+" WHERE "+where,args);
        using var r=c.ExecuteReader();var list=new List<LocalPvpRally>();
        while(r.Read())list.Add(new(r.GetInt64(0),r.GetInt64(1),r.GetInt64(2),r.GetInt64(3),r.GetInt64(4),r.GetString(5),r.GetInt64(6),r.GetDouble(7),r.GetDouble(8),
            r.GetInt64(9),r.GetInt64(10),r.GetInt64(11),r.GetInt64(12),r.GetInt64(13),r.GetInt32(14),r.GetString(15),r.GetInt64(16),r.GetInt64(17)));
        return list;
    }
}
