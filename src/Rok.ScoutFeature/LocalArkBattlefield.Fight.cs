using System.Text;
using System.Text.Json.Nodes;

// local-ark-battlefield-v4 (docs/local-rules/ark-of-osiris.md, "Schlachtfeld v4"): fights on the battlefield, all own rules.
//  - A march that arrives at a building with foreign troops in it (garrison or occupying marches of the other side, bot garrisons
//    included) fights them with the shared local combat formula (LocalCombatRules.TickLosses/Distribute of local-combat-v1, unit
//    stats training_Training, commander level bonus; the defenders' units are one side, keyed per march as in the PvP engine).
//    The fight is computed at its end; it lasts max(fights.minSeconds, ticks x combat tickMs) and is visible meanwhile (square
//    IsFighting, building IsFighting).
//  - Result: the attacker wins when every defender is gone; then the building changes owner at once (first-occupation points as for
//    an occupation, the Ark in it changes side). The attacker loses when its march is gone (it disappears). Neither gone after
//    combat maxTicks: the attacker walks home.
//  - Losses: fights.deadShare of every loss is dead (removed from the fighter's battlefield pool until the slot end), the rest is
//    wounded and goes straight back to the fighter's battlefield pool (no home city change, nothing booked at home).
//  - Bot side: every building it takes holds a bot garrison (fights.botGarrisonUnit x botGarrisonCount); from
//    fights.botAttackFirstMinutes on, every botAttackEveryMinutes a bot march (botAttackCount units) walks from the red start to the
//    blue building nearest to it; the Ark retake of v3 becomes such an attack on the Ark building.
//  - Battle report: a "Battle" report mail (same JSON as the local PvP report) to every real fighter of the fight.
public sealed partial class LocalArkBattlefield
{
    private bool FightsOn=>rules.Combat is not null && S.Fights;
    // Units of a fighter not in its battlefield pool: those in its marches plus its dead (v4); wounded are back in the pool.
    private static Dictionary<int,long> Used(LocalArkRun run,long character)
    {
        var used=run.Marches.Values.Where(m=>m.Character==character).SelectMany(m=>m.Units).GroupBy(u=>u.UnitId).ToDictionary(g=>g.Key,g=>g.Sum(u=>u.Count));
        if(run.Dead.TryGetValue(character,out var dead))foreach(var (u,c) in dead)used[u]=used.GetValueOrDefault(u)+c;
        return used;
    }
    private static readonly string[] Holding=["garrison","occupying"];
    private List<LocalArkFieldMarch> Defenders(LocalArkRun run,int index,long attackerAlliance)
        =>run.Marches.Values.Where(o=>o.TargetIndex==index && o.Alliance!=attackerAlliance && Holding.Contains(o.State)).OrderBy(o=>o.Id).ToList();

    private LocalArkFieldMarch BotMarch(LocalArkRun run,int unit,long count,string state,int index,(double X,double Y) from,(double X,double Y) to)
    {
        var m=new LocalArkFieldMarch
        {
            Id=run.NextMarchId(),Character=0,Blue=false,Alliance=run.Match.Red,Name="Osiris Guardians",
            Heroes=[new Dictionary<string,object?>{["HeroId"]=S.BotHeroId,["Label"]=1,["Level"]=S.BotHeroLevel,["Star"]=1}],
            Units=[(unit,count)],HomeX=rules.Red.X,HomeY=rules.Red.Y,TargetIndex=index,FromX=from.X,FromY=from.Y,ToX=to.X,ToY=to.Y,State=state
        };
        run.Marches[m.Id]=m;
        return m;
    }
    // A bot garrison in a building the bot side has just taken (BotStep, a won bot attack keeps its survivors instead).
    private void BotGarrison(LocalArkRun run,int index)
    {
        if(!FightsOn || run.Match.Red>=0 || S.BotGarrisonCount<=0)return;
        if(run.Marches.Values.Any(m=>m.Bot && m.TargetIndex==index && m.State=="garrison"))return;
        var b=rules.Strongholds[index];
        BotMarch(run,S.BotGarrisonUnit,S.BotGarrisonCount,"garrison",index,(b.X,b.Y),(b.X,b.Y));
    }
    // Bot attacks (own rule): the next blue building, nearest to the red start (the Ark building first when blue holds the Ark).
    private long? BotAttackDue(LocalInstance instance,LocalArkRun run)
    {
        if(!FightsOn || run.Match.Red>=0 || S.BotAttackCount<=0)return null;
        return instance.StartMs+(S.BotAttackFirstMinutes+(long)run.BotAttacks*S.BotAttackEveryMinutes)*60_000L;
    }
    private int BotAttackTarget(LocalArkRun run)
    {
        double D(LocalArkStronghold s)=>Math.Sqrt((rules.Red.X-s.X)*(rules.Red.X-s.X)+(rules.Red.Y-s.Y)*(rules.Red.Y-s.Y));
        if(run.ArkState==3 && run.ArkBuilding>=0 && run.Owner[run.ArkBuilding]==run.Match.Blue)return run.ArkBuilding;
        return rules.Strongholds.Select((s,i)=>(s,i)).Where(p=>p.s.Occupiable && run.Owner[p.i]==run.Match.Blue)
            .Where(p=>!run.Marches.Values.Any(m=>m.Bot && m.TargetIndex==p.i && m.State is "moving" or "fighting"))
            .OrderBy(p=>D(p.s)).Select(p=>p.i).DefaultIfEmpty(-1).First();
    }
    private void BotAttack(LocalInstance instance,LocalArkRun run,int index,long t,List<(long? To,byte[] Bytes)> output,string why)
    {
        if(index<0){Log?.Invoke($"Ark battlefield bot attack ({why}): no blue building to attack");return;}
        var b=rules.Strongholds[index];
        var m=BotMarch(run,S.BotGarrisonUnit,S.BotAttackCount,"moving",index,rules.Red,(b.X,b.Y));
        m.TargetId=run.StrongholdId(index);
        StartLeg(m,rules.Red,(b.X,b.Y),t,"moving");
        Log?.Invoke($"Ark battlefield bot attack ({why}): march {m.Id} with {S.BotAttackCount} units to {b.Id}, arrival in {(m.EndMs-t)/1000}s");
        output.Add((null,SquareUpdate(instance,run,m,t)));
    }

    // Arrival at a building with foreign troops: the fight starts (computed at its end).
    private bool StartFight(LocalInstance instance,LocalArkRun run,LocalArkFieldMarch m,long t,List<(long? To,byte[] Bytes)> output)
    {
        if(!FightsOn || m.TargetIndex<0 || !rules.Strongholds[m.TargetIndex].Occupiable)return false;
        var defenders=Defenders(run,m.TargetIndex,m.Alliance);
        if(defenders.Count==0)return false;
        var sim=Simulate(m,defenders);
        m.State="fighting";m.FightEndMs=t+Math.Max(S.FightMinSeconds*1000L,(long)sim.Ticks*rules.Combat!.Settings.TickMs);
        Log?.Invoke($"Ark battlefield fight at {rules.Strongholds[m.TargetIndex].Id}: march {m.Id} ({Who(m)}, {m.Units.Sum(u=>u.Count)} units) against "+
            $"{defenders.Count} defender(s) ({defenders.Sum(d=>d.Units.Sum(u=>u.Count))} units), ends in {(m.FightEndMs-t)/1000}s");
        output.Add((null,SquareUpdate(instance,run,m,t).Concat(FortressUpdate(instance,run,m.TargetIndex)).ToArray()));
        if(!m.Bot)output.Add((m.Character,Index(run,[m],t)));
        return true;
    }
    private string Who(LocalArkFieldMarch m)=>m.Bot?"bot":(m.Blue?"blue":"red")+" character "+m.Character;
    private static int HeroLevel(LocalArkFieldMarch m)=>(int)Math.Max(1,L(m.Heroes.FirstOrDefault()?.GetValueOrDefault("Level")));

    // Fight of one attacker against the defenders (pure; same tick formula as the PvP engine).
    private sealed record FightResult(int Ticks,Dictionary<int,long> AttackerLoss,List<Dictionary<int,long>> DefenderLoss,bool AttackerGone,bool DefendersGone);
    private FightResult Simulate(LocalArkFieldMarch attacker,List<LocalArkFieldMarch> defenders)
    {
        var c=rules.Combat!;var factor=c.Settings.PlayerDamageFactor;
        var atk=attacker.Units.GroupBy(u=>u.UnitId).ToDictionary(g=>g.Key,g=>g.Sum(u=>u.Count));
        var def=new Dictionary<int,long>();
        for(var i=0;i<defenders.Count;i++)foreach(var u in defenders[i].Units)def[i*10000+u.UnitId]=def.GetValueOrDefault(i*10000+u.UnitId)+u.Count;
        (double,double,double) Stats(int key,int level)=>c.Units.ContainsKey(key%10000)?c.PlayerStats(key%10000,level):(1,1,1);
        var atkLevel=HeroLevel(attacker);
        var atkStart=new Dictionary<int,long>(atk);var defStart=new Dictionary<int,long>(def);
        double ap=0,dp=0;var ticks=0;
        static long Whole(ref double pending,long total){var w=(long)Math.Min(total,Math.Floor(pending));pending=w>=total?0:pending-w;return w;}
        while(ticks<c.Settings.MaxTicks && atk.Values.Sum()>0 && def.Values.Sum()>0)
        {
            ticks++;
            var a=new LocalCombatRules.Side(atk,u=>Stats(u,atkLevel),factor);
            var d=new LocalCombatRules.Side(def,u=>Stats(u,HeroLevel(defenders[u/10000])),factor);
            dp+=c.TickLosses(a,d);ap+=c.TickLosses(d,a);
            var dl=LocalCombatRules.Distribute(def,Whole(ref dp,d.Total));var al=LocalCombatRules.Distribute(atk,Whole(ref ap,a.Total));
            foreach(var (k,v) in dl)def[k]-=v;
            foreach(var (k,v) in al)atk[k]-=v;
        }
        var atkLoss=atkStart.ToDictionary(x=>x.Key,x=>x.Value-atk[x.Key]);
        var defLoss=defenders.Select((_,i)=>defStart.Where(x=>x.Key/10000==i).ToDictionary(x=>x.Key%10000,x=>x.Value-def[x.Key])).ToList();
        return new(ticks,atkLoss,defLoss,atk.Values.Sum()<=0,def.Values.Sum()<=0);
    }

    private void EndFight(LocalInstance instance,LocalArkRun run,LocalArkFieldMarch m,long t,List<(long? To,byte[] Bytes)> output)
    {
        var index=m.TargetIndex;var b=rules.Strongholds[index];var tick=LocalInstanceTransport.Tick(instance);
        var defenders=Defenders(run,index,m.Alliance);
        if(defenders.Count==0)
        {
            // The defenders left (recall) or were beaten meanwhile: an ordinary arrival.
            m.State="moving";m.EndMs=t;Arrive(instance,run,m,t,output);return;
        }
        var sim=Simulate(m,defenders);
        var no=++run.Fights;
        var atkStart=m.Units.ToList();var defStart=defenders.Select(d=>d.Units.ToList()).ToList();
        var atkLost=Apply(run,m,sim.AttackerLoss);
        var defLost=defenders.Select((d,i)=>Apply(run,d,sim.DefenderLoss[i])).ToList();
        AddFight(run,m.Character,defLost.Sum(x=>x.Lost),atkLost.Lost,atkLost.Wounded);
        for(var i=0;i<defenders.Count;i++)AddFight(run,defenders[i].Character,i==0?atkLost.Lost:0,defLost[i].Lost,defLost[i].Wounded);
        var outcome=sim.DefendersGone?"attacker wins":sim.AttackerGone?"defender wins":"no decision, attacker withdraws";
        Log?.Invoke($"Ark battlefield fight {no} at {b.Id}: {outcome} after {sim.Ticks} ticks; attacker {Who(m)} lost {atkLost.Lost} "+
            $"({atkLost.Dead} dead, {atkLost.Wounded} wounded back to the pool), defenders lost {defLost.Sum(x=>x.Lost)} ({defLost.Sum(x=>x.Dead)} dead)");
        QueueReports(run,m,defenders,atkStart,defStart,atkLost,defLost,sim,t,b);
        // Beaten defenders disappear (an occupying one is a map square; a garrison only leaves the building's troop list).
        foreach(var d in defenders.Where(d=>d.Units.Sum(u=>u.Count)<=0).ToList())
        {
            run.Marches.Remove(d.Id);
            if(d.State=="occupying")output.Add((null,Disappear(d.Id,tick)));
            if(!d.Bot)output.Add((d.Character,Frame("ApiPlayerTroopIndexNtf",new(){["List"]=new object[]{new Dictionary<string,object?>{["TroopId"]=d.Id,["Action"]=2}}})
                .Concat(Barracks(run,d.Character)).ToArray()));
            DropArk(instance,run,d,t,output);
        }
        if(sim.AttackerGone)
        {
            run.Marches.Remove(m.Id);
            DropArk(instance,run,m,t,output);
            output.Add((null,Disappear(m.Id,tick).Concat(FortressUpdate(instance,run,index)).ToArray()));
            if(!m.Bot)output.Add((m.Character,Frame("ApiPlayerTroopIndexNtf",new(){["List"]=new object[]{new Dictionary<string,object?>{["TroopId"]=m.Id,["Action"]=2}}})
                .Concat(Barracks(run,m.Character)).ToArray()));
            // A beaten bot attack on the Ark building restarts the v3 retake timer.
            if(m.Bot && run.ArkState==3 && run.ArkBuilding==index)run.ArkSinceMs=t;
            return;
        }
        if(!sim.DefendersGone)
        {
            GoHome(run,m,t);
            if(m.Bot && run.ArkState==3 && run.ArkBuilding==index)run.ArkSinceMs=t;
            output.Add((null,SquareUpdate(instance,run,m,t).Concat(FortressUpdate(instance,run,index)).ToArray()));
            if(!m.Bot)output.Add((m.Character,Index(run,[m],t).Concat(Barracks(run,m.Character)).ToArray()));
            return;
        }
        // Won: the building changes owner at once; the march garrisons it.
        foreach(var d in Defenders(run,index,m.Alliance))
        {
            GoHome(run,d,t);output.Add((null,SquareUpdate(instance,run,d,t)));
            if(!d.Bot)output.Add((d.Character,Index(run,[d],t)));
        }
        Take(run,index,m.Blue,m.Character);m.State="garrison";
        Log?.Invoke($"Ark battlefield: {(m.Bot?"the bot":m.Blue?"blue":"red")} takes {b.Id} by force");
        output.Add((null,Disappear(m.Id,tick).Concat(FortressUpdate(instance,run,index)).Concat(Score(run)).ToArray()));
        if(run.ArkState==2 && run.ArkCarrier==m.Id)Deliver(instance,run,m,index,output);
        else if(run.ArkState==3 && run.ArkBuilding==index)
        {
            run.ArkHolder=m.Character;run.ArkSinceMs=t;
            Log?.Invoke($"Ark battlefield: the Ark changes side with {b.Id} ({(m.Blue?"blue":"red")})");
            output.Add((null,Flag(run,instance,t).Concat(Score(run)).ToArray()));
        }
        if(!m.Bot)output.Add((m.Character,Index(run,[m],t).Concat(Barracks(run,m.Character)).ToArray()));
    }
    // Losses of one march: dead (deadShare, rounded down per unit) leave the fighter's pool until the slot end, wounded return to it.
    private (long Lost,long Dead,long Wounded) Apply(LocalArkRun run,LocalArkFieldMarch m,Dictionary<int,long> loss)
    {
        long lost=0,dead=0;
        for(var i=0;i<m.Units.Count;i++)
        {
            var (unit,count)=m.Units[i];
            var l=Math.Min(count,loss.GetValueOrDefault(unit));if(l<=0)continue;
            loss[unit]=loss.GetValueOrDefault(unit)-l;
            m.Units[i]=(unit,count-l);lost+=l;
            var d=(long)Math.Floor(l*S.FightDeadShare);dead+=d;
            if(!m.Bot && d>0)
            {
                var book=run.Dead.TryGetValue(m.Character,out var x)?x:run.Dead[m.Character]=[];
                book[unit]=book.GetValueOrDefault(unit)+d;
            }
        }
        m.Units.RemoveAll(u=>u.Count<=0);
        return(lost,dead,lost-dead);
    }
    private static void AddFight(LocalArkRun run,long character,long kills,long lost,long wounded)
    {
        if(character<=0)return;
        var f=run.Fight.GetValueOrDefault(character);
        run.Fight[character]=(f.Kills+kills,f.Lost+lost,f.Wounded+wounded);
    }

    // ---------------------------------------------------------------- battle report mail (same JSON contract as the local PvP report)
    private void QueueReports(LocalArkRun run,LocalArkFieldMarch m,List<LocalArkFieldMarch> defenders,List<(int UnitId,long Count)> atkStart,
        List<List<(int UnitId,long Count)>> defStart,(long Lost,long Dead,long Wounded) atkLost,List<(long Lost,long Dead,long Wounded)> defLost,
        FightResult sim,long t,LocalArkStronghold b)
    {
        if(store.Mail is null)return;
        var startSec=(t-Math.Max(S.FightMinSeconds*1000L,(long)sim.Ticks*rules.Combat!.Settings.TickMs))/1000;var endSec=t/1000;
        var atkSide=new FightSide(m,atkStart,atkLost);
        var defSides=defenders.Select((d,i)=>new FightSide(d,defStart[i],defLost[i])).ToList();
        var key=$"{run.CastleBase}:{run.Fights}";
        if(!m.Bot)run.Reports.Enqueue((m.Character,Encoding.UTF8.GetBytes(ReportJson(run,atkSide,defSides,[atkSide],sim.DefendersGone,startSec,endSec,b).ToJsonString()),"ark-fight:"+key+":"+m.Character));
        foreach(var d in defSides.Where(d=>!d.March.Bot).GroupBy(d=>d.March.Character))
            run.Reports.Enqueue((d.Key,Encoding.UTF8.GetBytes(ReportJson(run,d.First(),[atkSide],defSides.Where(x=>x.March.Character==d.Key).ToList(),!sim.DefendersGone,startSec,endSec,b).ToJsonString()),
                "ark-fight:"+key+":"+d.Key));
    }
    private sealed record FightSide(LocalArkFieldMarch March,List<(int UnitId,long Count)> Start,(long Lost,long Dead,long Wounded) Loss)
    {
        public long Max=>Start.Sum(u=>u.Count);
    }
    private JsonObject ReportJson(LocalArkRun run,FightSide lead,List<FightSide> enemy,List<FightSide> self,bool won,long startSec,long endSec,LocalArkStronghold b)
    {
        var c=rules.Combat!;
        long Power(FightSide s,long count)=>s.Max<=0?0:(long)Math.Round(c.Power(s.Start.GroupBy(u=>u.UnitId).ToDictionary(g=>g.Key,g=>g.Sum(u=>u.Count)))*(double)count/s.Max);
        JsonObject Pt(double x,double y)=>new(){["X"]=Math.Round(x,2),["Y"]=Math.Round(y,2)};
        JsonObject Stat(List<FightSide> list)=>new()
        {
            ["Max"]=list.Sum(s=>s.Max),["InitMax"]=list.Sum(s=>s.Max),["Cnt"]=list.Sum(s=>s.Max-s.Loss.Lost),["Death"]=list.Sum(s=>s.Loss.Dead),["BadHurt"]=list.Sum(s=>s.Loss.Wounded),
            ["Hurt"]=0,["Healing"]=0,["Power"]=list.Sum(s=>Power(s,s.Loss.Lost)),["KillScore"]=0,["Contribute"]=0,["Gt"]=0,["RetreatCnt"]=0,
            ["WarExploits"]=0,["BadReduceCnt"]=0,["DeadReduceCnt"]=0,["UnitStifleBadHurtReduceCnt"]=0
        };
        JsonObject Overview(List<FightSide> list)=>new(){["Max"]=list.Sum(s=>s.Max),["Cnt"]=list.Sum(s=>s.Max-s.Loss.Lost),["Dead"]=list.Sum(s=>s.Loss.Dead),
            ["BadHurt"]=list.Sum(s=>s.Loss.Wounded),["Hurt"]=0,["KillScore"]=0};
        (long Id,string Abbr) Ally(LocalArkFieldMarch m)
        {
            if(m.Alliance<0)return(m.Alliance,"OSR");
            var a=store.Alliances.Alliance(m.Alliance);return(m.Alliance,a?.Abbr??"");
        }
        // Bot marches carry a synthetic player id outside the character range (never the NpcPlayer id -2: the report stays PvP).
        long Pid(LocalArkFieldMarch m)=>m.Bot?run.CastleBase+9000:Rok.Persistence.WorldCharIds.Castle(m.Character);
        JsonObject Identity(FightSide s,string idt)
        {
            var m=s.March;var a=Ally(m);var h=m.Heroes.FirstOrDefault();
            return new()
            {
                ["PId"]=Pid(m),["CT"]=1,["CtId"]=m.Id,["NpcType"]=0,["AId"]=a.Id,["PName"]=m.Name,["Abbr"]=a.Abbr,["Avatar"]="",
                ["HId"]=(int)L(h?.GetValueOrDefault("HeroId")),["HLv"]=HeroLevel(m),["HSt"]=(int)Math.Max(1,L(h?.GetValueOrDefault("Star"))),["HAw"]=false,
                ["HId2"]=0,["HLv2"]=0,["HSt2"]=1,["HAw2"]=false,["IsRally"]=false,["CastlePos"]=Pt(m.HomeX,m.HomeY),["Idt"]=idt
            };
        }
        var foe=enemy[0];var key="enemy_"+foe.March.Id;
        var attack=new JsonObject
        {
            ["CIdt"]=Identity(foe,key),["Bts"]=0,["Ets"]=(int)(endSec-startSec),["Pos"]=Pt(b.X,b.Y),
            ["Damage"]=Stat(self),["Kill"]=Stat(enemy),["Def"]=won?2:1,["ContrOn"]=false,
            ["NpcKillLoot"]=new JsonArray(),["NpcDamageLoot"]=new JsonArray(),["ExtraLoot"]=new JsonArray(),["NpcAtkExp"]=0,
            ["SelfRobRess"]=new JsonArray(),["OppsitRobRess"]=new JsonArray(),["ReportShowType"]=1,["StatShowType"]=1,["SelfEquipValue"]=0,["OpsEquipValue"]=0
        };
        var me=lead.March;var ma=Ally(me);var mh=me.Heroes.FirstOrDefault();
        return new JsonObject
        {
            ["GsId"]=1,["Schema"]=0,["Role"]="",["Bts"]=startSec,["Ets"]=endSec,["Btk"]=0,
            ["SelfChar"]=new JsonObject
            {
                ["PId"]=Pid(me),["PName"]=me.Name,["Abbr"]=ma.Abbr,["AId"]=ma.Id,["CT"]=1,["CtId"]=me.Id,["Avatar"]="",["IsRally"]=false,["IsAuto"]=false,
                ["Idt"]="self_"+me.Id,["HId"]=(int)L(mh?.GetValueOrDefault("HeroId")),["HLv"]=HeroLevel(me),["HSt"]=(int)Math.Max(1,L(mh?.GetValueOrDefault("Star"))),["HAw"]=false,
                ["HId2"]=0,["HLv2"]=0,["HSt2"]=1,["HAw2"]=false,["CastlePos"]=Pt(me.HomeX,me.HomeY)
            },
            ["Samples"]=new JsonArray(new JsonObject{["T"]=0,["Cnt"]=self.Sum(s=>s.Max)},new JsonObject{["T"]=(int)(endSec-startSec),["Cnt"]=self.Sum(s=>s.Max-s.Loss.Lost)}),
            ["Events"]=new JsonArray(),["Attacks"]=new JsonObject{[key]=attack},["SOv"]=Overview(self),["OOv"]=Overview(enemy)
        };
    }
    // ---------------------------------------------------------------- teleport (local-ark-battlefield-v4)
    // Client: obelisk popup Teleport (UIObjectMapUIAltarPopUp.OnTransfer) -> wrapped 1031 RelocateCheckReq -> 1032 (ItemId 0) -> plain
    // 3018 DungeonMapRelocateReq{Session,Pos} (or wrapped 1030 for ItemId -1); the castle moves only with wrapped 1036 RelocateNtf
    // {Castle,From}. The remaining count comes from 3106 V1/V2RelocateCnt. Own rule: teleportLimit per side and slot; the target must
    // lie inside the map, within building radius + teleportRadius of a building held by the own side, outside every building's radius
    // and at least castleSpacing/2 away from other castles.
    public const int CantFreeRelocate=3058;private static int PosInvalid=>LocalInstanceMaps.BadParam;
    private int TeleportCheck(LocalArkRun run,long character,(double X,double Y)? pos)
    {
        if(!run.Seats.TryGetValue(character,out var seat) || run.Ended)return LocalInstanceMaps.NotInThisDungeon;
        if((seat.Blue?run.BlueTeleports:run.RedTeleports)>=S.TeleportLimit)return CantFreeRelocate; // DMAllianceBattleCantFreeRelocate
        if(pos is not { } p || p.X<S.CastleSpacing || p.Y<S.CastleSpacing || p.X>rules.MapSize-S.CastleSpacing || p.Y>rules.MapSize-S.CastleSpacing)return PosInvalid;
        var own=AllianceOf(run,seat.Blue);
        if(!rules.Strongholds.Where((s,i)=>s.Occupiable && run.Owner[i]==own).Any(s=>Dist(p,(s.X,s.Y))<=s.Radius+S.TeleportRadius))return PosInvalid;
        if(rules.Strongholds.Any(s=>Dist(p,(s.X,s.Y))<s.Radius))return PosInvalid;
        if(run.Seats.Any(o=>o.Key!=character && Dist(p,CastlePos(run,o.Key,o.Value))<S.CastleSpacing/2.0))return PosInvalid;
        return LocalInstanceMaps.CodeOk;
    }
    // Caller holds instance.Gate.
    private int Teleport(LocalInstance instance,LocalArkRun run,long character,(double X,double Y)? pos,long now,List<(long? To,byte[] Bytes)> output,Action<string>? log)
    {
        var code=TeleportCheck(run,character,pos);
        (bool Blue,int Seat) seat=run.Seats.TryGetValue(character,out var s)?s:(true,0);
        if(code!=LocalInstanceMaps.CodeOk){log?.Invoke($"Ark battlefield teleport refused: character {character} to {pos?.ToString()??"-"}, code {code}");return code;}
        var from=CastlePos(run,character,seat);
        run.Moved[character]=pos!.Value;
        if(seat.Blue)run.BlueTeleports++;else run.RedTeleports++;
        log?.Invoke($"Ark battlefield teleport: character {character} from {from.X:0}:{from.Y:0} to {pos.Value.X:0}:{pos.Value.Y:0}, "+
            $"{S.TeleportLimit-(seat.Blue?run.BlueTeleports:run.RedTeleports)} left for {(seat.Blue?"blue":"red")}");
        output.Add((null,Frame("ApiRelocateNtf",new(){["Castle"]=Castle(run,character,seat),["From"]=LocalInstanceTransport.Pos(from.X,from.Y)})
            .Concat(MapInfo(instance,run)).Concat(Score(run)).ToArray()));
        return LocalInstanceMaps.CodeOk;
    }

    // Outside instance.Gate: the queued battle report mails.
    private void FlushReports(LocalArkRun run)
    {
        if(store.Mail is not { } mail)return;
        while(run.Reports.TryDequeue(out var r))
        {
            try{mail.SendReport(r.Character,"Battle",r.Body,"",null,r.Key);Log?.Invoke($"Ark battlefield fight report mail sent to character {r.Character}");}
            catch(Exception error) when(error is Npgsql.NpgsqlException or InvalidDataException or ArgumentException or InvalidOperationException)
            {Log?.Invoke("Ark battlefield fight report mail failed: "+error.GetType().Name);}
        }
    }
}
