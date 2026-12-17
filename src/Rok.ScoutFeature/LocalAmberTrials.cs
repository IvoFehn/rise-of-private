using System.Globalization;
using System.Text.Json;
using Npgsql;

// Own rule local-amber-trials-v1 (docs/local-rules/endgame.md): the Lost Kingdom Daybreak Trials (season mod arena_pve, client
// KVKPVECanyonHandler / UIObjectKVKPVECanyon* / AsyncPVPHUD KTYPE.KVK_PVE_CANYON) and Valor (client "armamentValue" = the server's
// EquipValue). Client contract (1.1.12.20):
//  - 9329 ApiGetArenaPveInfoReq (empty, LostLandHandler after the Lost Kingdom list) -> ApiArenaPveInfoNtf 9330 {CurStage,
//    CanDailyReward, WithDrawBuildLevel, EquipValue} (HandleArenaPveInfoNtf keeps a field's old value when it is absent, so every
//    field is sent); nothing else re-requests the info, so the Ntf follows every fight and claim and the login.
//  - 9332 ApiArenaPveGetTroopReq {StageId} -> 9333 {Heros (unread), Units (my units for the lineup), AtkTroops (saved lineup),
//    DefTroops (the stage's enemies)}; 9331 ApiArenaPveSetTroopReq {Troops} -> CommAck (the client keeps the lineup on OK).
//  - 9325 ApiArenaPveFightReq {StageId, Troops (manual fight) or none (fast fight with the saved lineup), SkipReport} -> 9326
//    {AtkResults, DefResults, Win, FightId, FirstLoots, Loots}; the manual fight plays FightId through AsyncPVPMgr (replay file,
//    "DUMMY" shows LC_BATTLEFIELD_JJC_UNUSUAL_NOTICE2), the fast fight shows the result page from the ack alone.
//  - 9327 ApiGetArenaPveDailyRewardReq -> 9328 {Loots}; 9334 ApiArenaPveNextDailyRewardLootsReq -> 9335 {Loots} (preview).
// Tables: kvk_pve_Stage (EquipValue = stage Valor, Enemy1-3, Reward = first clear, DailyReward, IfCrucial, TroopLimit),
// kvk_pve_Enemy (Barbarian, Position 4-6) -> barbarian_Barbarian.EnemyTroops -> pve_troops_EnemyTroops (Hero1ID = hero_Hero row,
// Hero1Level) -> pve_troops_Troops (units), kvk_pve_ExtraBuff (Valor gap bands), kvk_pve_Const (Max_Time, Gap_Time),
// buildingfunction_AmberFactory.EquipValue (Valor per Heliamber mine level), rewards_Rewards.
// Own rules (no server source): Valor = sum of EquipValue over the character's Heliamber mines 47-50 by level; a stage is fought
// only as the next one (passed + 1); the Valor gap (stage - own) picks the ExtraBuff band: BuffValue1 scales the enemy damage
// and BuffValue3 the own damage (BuffType 20000 = bonus, 21000 = malus); a win passes the stage and books its Reward once
// (FirstLoots), a loss starts the Gap_Time cooldown (ArenaPveFailCD 13502); the daily reward is the DailyReward of the highest
// passed stage once per UTC day (ArenaPveCantGetDailyReward 13501); Heliamber loots go to the season wallet. The fight runs on
// the Sunset Canyon formula (LocalArenaRules.Fight, Max_Time seconds). The trial measures Valor, not the army: the stage's
// commanders fight with a mirror of the player's lineup (one enemy troop per own troop with the same units and counts, the
// player's unit stats), so the Valor band alone tips the symmetric fight; the table composition (pve_troops_Troops) is shown
// in the lineup page until a lineup is saved. Needed because the private server's armies know only the recorded unit variants
// and the table enemies (150000 T3 on stage 1) would be unbeatable.
public sealed record LocalTrialsEnemy(int PosIdx,int HeroId,int HeroStar,int HeroLevel,IReadOnlyDictionary<int,long> Units,
    IReadOnlyDictionary<int,(double Atk,double Def,double Hp)> Stats);
public sealed record LocalTrialsStage(int Id,int Valor,int TroopLimit,bool Crucial,string Avatar,LocalLoot[] Reward,LocalLoot[] DailyReward,LocalTrialsEnemy[] Enemies);
public sealed record LocalTrialsBand(int From,int To,double EnemyFactor,double OwnFactor);

public sealed class LocalAmberTrialsRules
{
    public const string Revision="local-amber-trials-v1";
    public IReadOnlyList<LocalTrialsStage> Stages {get;}
    public IReadOnlyList<LocalTrialsBand> Bands {get;}
    public IReadOnlyDictionary<int,int> MineValor {get;}
    public int BattleSeconds {get;}
    public int FailCooldownSeconds {get;}
    private LocalAmberTrialsRules(List<LocalTrialsStage> stages,List<LocalTrialsBand> bands,Dictionary<int,int> mineValor,int battle,int cooldown)
    {Stages=stages;Bands=bands;MineValor=mineValor;BattleSeconds=battle;FailCooldownSeconds=cooldown;}
    public LocalTrialsStage? Stage(int id)=>id>=1 && id<=Stages.Count?Stages[id-1]:null;
    public int MaxStage=>Stages.Count;
    // Band of the Valor gap (stage Valor minus own Valor, as GetExtraBuffStr computes it); outside every band no change.
    public LocalTrialsBand Band(long gap)=>Bands.FirstOrDefault(b=>gap>=b.From && gap<=b.To)??new(0,0,1,1);

    public static LocalAmberTrialsRules FromTables(Func<string,Dictionary<string,JsonElement>[]> table,LocalCombatRules combat)
    {
        static int I(Dictionary<string,JsonElement> r,string k)=>r.TryGetValue(k,out var v) && v.ValueKind==JsonValueKind.Number?(int)v.GetDouble():0;
        static double D(Dictionary<string,JsonElement> r,string k)=>r.TryGetValue(k,out var v) && v.ValueKind==JsonValueKind.Number?v.GetDouble():0;
        static string S(Dictionary<string,JsonElement> r,string k)=>r.TryGetValue(k,out var v) && v.ValueKind==JsonValueKind.String?v.GetString()??"":"";
        var rewards=table("rewards_Rewards").GroupBy(r=>I(r,"ID")).ToDictionary(g=>g.Key,
            g=>g.OrderBy(r=>D(r,"DefaultSortIndex")).Select(r=>new LocalLoot(I(r,"Type"),I(r,"SubType"),(long)D(r,"Value"))).ToArray());
        LocalLoot[] Loots(int id)=>rewards.TryGetValue(id,out var l)?l.Where(x=>x.Value>0).ToArray():[]; // 400015/400180 carry a 0-count row
        var barbarians=table("barbarian_Barbarian").GroupBy(r=>I(r,"ID")).ToDictionary(g=>g.Key,g=>g.First());
        var enemyTroops=table("pve_troops_EnemyTroops").Where(r=>S(r,"ZoneX") is "all" or "").GroupBy(r=>I(r,"EnemyTroops")).ToDictionary(g=>g.Key,g=>g.First());
        var troops=table("pve_troops_Troops").GroupBy(r=>I(r,"ID")).ToDictionary(g=>g.Key,g=>g.ToArray());
        var enemies=table("kvk_pve_Enemy").GroupBy(r=>I(r,"EnemyID")).ToDictionary(g=>g.Key,g=>g.First());
        LocalTrialsEnemy Enemy(int enemyId)
        {
            if(!enemies.TryGetValue(enemyId,out var e))throw new InvalidDataException("kvk_pve_Enemy "+enemyId+" missing");
            if(!barbarians.TryGetValue(I(e,"Barbarian"),out var b))throw new InvalidDataException("barbarian_Barbarian "+I(e,"Barbarian")+" missing for enemy "+enemyId);
            if(!enemyTroops.TryGetValue(I(b,"EnemyTroops"),out var et) || !troops.TryGetValue(I(et,"Troops"),out var rows))
                throw new InvalidDataException("Original enemy troops missing for barbarian "+I(b,"ID"));
            if(!combat.HeroRows.TryGetValue(I(et,"Hero1ID"),out var hero))throw new InvalidDataException("Enemy commander missing in hero_Hero "+I(et,"Hero1ID"));
            var units=new Dictionary<int,long>();var stats=new Dictionary<int,(double,double,double)>();
            foreach(var t in rows)
            {
                var unit=I(t,"TroopType");var count=(long)D(t,"TroopNum");
                if(count<=0)continue;
                var baseStats=combat.Units.TryGetValue(unit,out var u)?(u.Atk,u.Def,u.Hp):(0d,0d,0d);
                double Stat(string key,double base_,string buff)=>(D(t,key)>0?D(t,key):base_)*(1+D(t,buff));
                var s=(Stat("ATK",baseStats.Item1,"ATKBuff"),Stat("DEF",baseStats.Item2,"DEFBuff"),Stat("HP",baseStats.Item3,"HPBuff"));
                if(s.Item1<=0 || s.Item2<=0 || s.Item3<=0)throw new InvalidDataException("Enemy unit "+unit+" of "+enemyId+" has no stats");
                units[unit]=units.GetValueOrDefault(unit)+count;stats[unit]=s;
            }
            if(units.Count==0)throw new InvalidDataException("Enemy "+enemyId+" has no units");
            return new(I(e,"Position"),hero.HeroId,hero.Star,Math.Max(1,I(et,"Hero1Level")),units,stats);
        }
        var stages=new List<LocalTrialsStage>();
        foreach(var r in table("kvk_pve_Stage").OrderBy(r=>I(r,"StageID")))
        {
            var id=I(r,"StageID");
            if(id!=stages.Count+1)throw new InvalidDataException("kvk_pve_Stage ids must be 1..n without gaps");
            var list=new[]{"Enemy1","Enemy2","Enemy3"}.Select(k=>I(r,k)).Where(e=>e>0).Select(Enemy).OrderBy(e=>e.PosIdx).ToArray();
            if(list.Length==0 || list.Any(e=>e.PosIdx is <4 or >6))throw new InvalidDataException("kvk_pve_Stage "+id+" enemies need positions 4..6");
            stages.Add(new(id,I(r,"EquipValue"),Math.Clamp(I(r,"TroopLimit"),1,3),I(r,"IfCrucial")==1,S(r,"StageAvator"),Loots(I(r,"Reward")),Loots(I(r,"DailyReward")),list));
        }
        if(stages.Count==0)throw new InvalidDataException("kvk_pve_Stage rows required");
        // IfSocial rows belong to the map objects of kvk_pve_SocialEvent (not implemented); the stage bands are the others.
        var bands=table("kvk_pve_ExtraBuff").Where(r=>I(r,"IfSocial")==0).Select(r=>new LocalTrialsBand(I(r,"StartInterval"),I(r,"EndInterval"),
            Math.Max(0.01,1+(I(r,"BuffType1")==20000?D(r,"BuffValue1"):I(r,"BuffType1")==21000?-D(r,"BuffValue1"):0)),
            Math.Max(0.01,1+(I(r,"BuffType3")==20000?D(r,"BuffValue3"):I(r,"BuffType3")==21000?-D(r,"BuffValue3"):0)))).ToList();
        var mineValor=table("buildingfunction_AmberFactory").ToDictionary(r=>I(r,"Level"),r=>I(r,"EquipValue"));
        if(mineValor.Count==0)throw new InvalidDataException("buildingfunction_AmberFactory rows required");
        var consts=table("kvk_pve_Const").GroupBy(r=>S(r,"Key")).ToDictionary(g=>g.Key,g=>I(g.First(),"Value"));
        return new(stages,bands,mineValor,Math.Max(1,consts.GetValueOrDefault("Max_Time",180)),Math.Max(0,consts.GetValueOrDefault("Gap_Time",10)));
    }
}

public sealed record LocalTrialsState(int Passed,LocalArenaTroop[] Troops,long FailUntilMs,long ClaimDay);
public sealed record LocalTrialsFight(string Key,int Stage,bool Win,LocalArenaTroop[] AtkTroops,LocalArenaTroop[] DefTroops,
    LocalArenaTroopResult[] AtkResults,LocalArenaTroopResult[] DefResults,LocalLoot[] FirstLoots,LocalArenaBattle Battle,long AtkPower,long DefPower);
public sealed record LocalTrialsOutcome(int Code,string Reason,LocalTrialsFight? Fight=null,LocalRewardResult? Reward=null,LocalLoot[]? Loots=null);

public sealed class LocalAmberTrials
{
    public const int FightSrc=9325,DailyReq=9327,InfoReq=9329,SetTroopReq=9331,GetTroopReq=9332,PreviewReq=9334;
    public const int Ok=1,BadParam=4,Forbidden=8,CantDailyReward=13501,FailCd=13502; // .ErrorCode ArenaPveCantGetDailyReward, ArenaPveFailCD
    public const string FightSource="amber-trials-fight",DailySource="amber-trials-daily";
    public static LocalAmberTrials? Current {get;private set;}
    public static void Install(LocalAmberTrials? trials)=>Current=trials;
    public LocalAmberTrialsRules Rules {get;}
    public LocalEndgameStore Endgame {get;}
    public LocalArenaStore Arena {get;}
    public LocalRewardGranter Rewards=>Arena.Rewards;
    public long NowMs=>Endgame.NowMs;
    public LocalAmberTrials(LocalAmberTrialsRules rules,LocalEndgameStore endgame,LocalArenaStore arena)
    {
        Rules=rules;Endgame=endgame;Arena=arena;
        using var db=endgame.Open();using var tx=db.BeginTransaction();
        LocalRewardGranter.Exec(db,tx,"""
            CREATE TABLE IF NOT EXISTS local_amber_trials(
              character_id bigint PRIMARY KEY REFERENCES characters(id),passed_stage integer NOT NULL DEFAULT 0,troops jsonb,
              fail_until_ms bigint NOT NULL DEFAULT 0,claim_day bigint NOT NULL DEFAULT -1,updated_ms bigint NOT NULL);
            CREATE TABLE IF NOT EXISTS local_amber_trials_fights(
              fight_key text PRIMARY KEY,character_id bigint NOT NULL REFERENCES characters(id),stage integer NOT NULL,win boolean NOT NULL,
              replay bytea,replay_crc bigint NOT NULL DEFAULT 0,created_ms bigint NOT NULL);
            """);
        tx.Commit();
    }
    public bool Active(long character)=>Endgame.AmberActive(character);
    public bool Handles(int api)=>api is FightSrc or DailyReq or InfoReq or SetTroopReq or GetTroopReq or PreviewReq;

    // ---------------------------------------------------------------- state
    public LocalTrialsState State(NpgsqlConnection db,NpgsqlTransaction? tx,long character)
    {
        using var c=LocalRewardGranter.Cmd(db,tx,"SELECT passed_stage,troops::text,fail_until_ms,claim_day FROM local_amber_trials WHERE character_id=$1",character);
        using var r=c.ExecuteReader();
        if(!r.Read())return new(0,[],0,-1);
        return new(r.GetInt32(0),r.IsDBNull(1)?[]:LocalArenaStore.Troops(r.GetString(1)),r.GetInt64(2),r.GetInt64(3));
    }
    private static void Ensure(NpgsqlConnection db,NpgsqlTransaction? tx,long character,long now)=>
        LocalRewardGranter.Exec(db,tx,"INSERT INTO local_amber_trials(character_id,updated_ms) VALUES($1,$2) ON CONFLICT DO NOTHING",character,now);
    // Valor: EquipValue of every Heliamber mine (47-50, not removed) at its level (buildingfunction_AmberFactory).
    public (long Valor,int ExtraMineLevel) Mines(NpgsqlConnection db,NpgsqlTransaction? tx,long character)
    {
        long valor=0;var extra=0;
        using var c=LocalRewardGranter.Cmd(db,tx,"SELECT kind,level FROM buildings WHERE character_id=$1 AND kind IN ('47','48','49','50') AND coalesce(state,1)<>4",character);
        using var r=c.ExecuteReader();
        while(r.Read())
        {
            var level=r.GetInt32(1);
            valor+=Rules.MineValor.GetValueOrDefault(level);
            if(r.GetString(0)=="50")extra=Math.Max(extra,level);
        }
        return(valor,extra);
    }
    public long Valor(long character){using var db=Endgame.Open();return Mines(db,null,character).Valor;}
    public bool CanDaily(LocalTrialsState s,long now)=>s.Passed>=1 && s.ClaimDay<LocalResetClock.Utc.DayIndex(now);
    public int NextStage(LocalTrialsState s)=>Math.Min(s.Passed+1,Rules.MaxStage);

    // ---------------------------------------------------------------- lineup (9331, 9332)
    public int SetTroops(long character,IReadOnlyList<LocalArenaStore.TroopRequest> requests,IReadOnlyList<(int Unit,long Count)>? stock)
    {
        if(!Active(character))return Forbidden;
        using var db=Endgame.Open();using var tx=db.BeginTransaction();
        var state=State(db,tx,character);var stage=Rules.Stage(NextStage(state))!;
        var (code,troops)=Lineup(db,tx,character,stage,requests,stock);
        if(code!=Ok){tx.Rollback();return code;}
        var now=NowMs;Ensure(db,tx,character,now);
        LocalRewardGranter.Exec(db,tx,"UPDATE local_amber_trials SET troops=$2::jsonb,updated_ms=$3 WHERE character_id=$1",character,LocalArenaStore.TroopsJson(troops),now);
        tx.Commit();return Ok;
    }
    // The own side of the canyon is PositionID 1..TroopLimit (kvk_pve_Position), the enemy side 4..6; with a known stock the
    // lineup may not use more of a unit than the home army holds (the HUD caps the picker the same way).
    private (int Code,LocalArenaTroop[] Troops) Lineup(NpgsqlConnection db,NpgsqlTransaction? tx,long character,LocalTrialsStage stage,
        IReadOnlyList<LocalArenaStore.TroopRequest> requests,IReadOnlyList<(int Unit,long Count)>? stock)
    {
        if(requests.Count==0 || requests.Count>stage.TroopLimit)return(LocalArenaStore.TroopNumErr,[]);
        if(requests.Any(t=>t.PosIdx<1 || t.PosIdx>stage.TroopLimit))return(LocalArenaStore.PosIdxErr,[]);
        if(stock is not null)
        {
            var have=stock.GroupBy(u=>u.Unit).ToDictionary(g=>g.Key,g=>g.Sum(u=>u.Count));
            if(requests.SelectMany(t=>t.Units).GroupBy(u=>u.Key).Any(g=>g.Sum(u=>u.Value)>have.GetValueOrDefault(g.Key)))return(LocalArenaStore.TroopUnitErr,[]);
        }
        return Arena.Lineup(db,tx,character,requests);
    }
    private static List<LocalArenaStore.TroopRequest> Requests(IEnumerable<LocalArenaTroop> troops)=>troops.Select(t=>new LocalArenaStore.TroopRequest(t.PosIdx,t.HeroId,t.Hero2,t.Units)).ToList();
    // Enemy troops: the table composition, or (mirror) one troop per own troop with the own troop's units behind the stage's commanders.
    public LocalArenaTroop[] EnemyTroops(LocalTrialsStage stage,IReadOnlyList<LocalArenaTroop>? mirror=null)=>mirror is {Count:>0}
        ?mirror.Select((t,i)=>{var e=stage.Enemies[i%stage.Enemies.Length];return new LocalArenaTroop(4+i,e.HeroId,e.HeroLevel,e.HeroStar,false,0,0,0,false,0,t.Units);}).ToArray()
        :stage.Enemies.Select(e=>new LocalArenaTroop(e.PosIdx,e.HeroId,e.HeroLevel,e.HeroStar,false,0,0,0,false,0,e.Units)).ToArray();

    // ---------------------------------------------------------------- fight (9325)
    // The battle runs in the read phase (lineup, Valor band, enemies); one booking then writes the pass or the cooldown, the fight
    // row and the first-clear loots (Heliamber into the season wallet), so a refused booking leaves no half-paid pass.
    public LocalTrialsOutcome Fight(long account,long character,int stageId,IReadOnlyList<LocalArenaStore.TroopRequest>? requests,IReadOnlyList<(int Unit,long Count)>? stock)
    {
        if(!Active(character))return new(Forbidden,"trials-off");
        var key="t"+Guid.NewGuid().ToString("N");
        LocalTrialsFight fight;long valor;LocalTrialsBand band;
        using(var db=Endgame.Open())
        {
            var state=State(db,null,character);
            if(stageId!=NextStage(state) || state.Passed>=Rules.MaxStage)return new(BadParam,"not-the-next-stage");
            if(state.FailUntilMs>NowMs)return new(FailCd,"fail-cooldown");
            var stage=Rules.Stage(stageId)!;
            // The saved lineup goes through Lineup again: commander level, star and awakening come from the current documents.
            var fast=requests is not {Count:>0};
            var (code,attack)=Lineup(db,null,character,stage,fast?Requests(state.Troops):requests!,fast?null:stock);
            if(code!=Ok)return new(code,fast?"no-lineup":"invalid-lineup");
            valor=Mines(db,null,character).Valor;band=Rules.Band(stage.Valor-valor);
            var overlay=LocalArenaStore.CommanderOverlay(db,null);
            var atk=attack.Select((t,i)=>Arena.Fighter(db,null,t,i,true,character,overlay,band.OwnFactor)).ToArray();
            var enemies=EnemyTroops(stage,attack);
            var def=enemies.Select((t,i)=>Arena.Fighter(db,null,t,i,false,0,overlay,band.EnemyFactor)).ToArray();
            var ticks=Math.Max(1,(int)Math.Round(Rules.BattleSeconds*1000d/Math.Max(100,Arena.Rules.Combat.Settings.TickMs)));
            var battle=Arena.Rules.Fight(atk,def,ticks);
            LocalArenaTroopResult Result(LocalArenaFighter f)=>new(f.Troop.PosIdx,f.Troop.HeroId,f.Troop.Hero2,f.StartTotal,Math.Max(0,f.Lost),f.Healed,(long)Math.Round(f.Kill),(long)Math.Round(f.SkillKill));
            fight=new(key,stage.Id,battle.AttackerWins,attack,enemies,atk.Select(Result).ToArray(),def.Select(Result).ToArray(),
                battle.AttackerWins?stage.Reward:[],battle,Arena.Rules.Power(attack),stage.Valor);
        }
        var amber=fight.FirstLoots.Where(l=>l.Type==1 && l.SubType==LocalLostLandResources.Amber).Sum(l=>l.Value);
        var gains=fight.FirstLoots.Where(l=>!(l.Type==1 && l.SubType==LocalLostLandResources.Amber) && Rewards.Admitted(l)).ToArray();
        var granted=Rewards.Grant(account,character,FightSource,key,gains,null,(db,tx)=>
        {
            var now=NowMs;Ensure(db,tx,character,now);
            LocalRewardGranter.Exec(db,tx,"SELECT 1 FROM local_amber_trials WHERE character_id=$1 FOR UPDATE",character);
            var state=State(db,tx,character);
            if(stageId!=NextStage(state) || state.Passed>=Rules.MaxStage)throw new LocalRewardDenied("stage-changed");
            if(state.FailUntilMs>now)throw new LocalRewardDenied("fail-cooldown");
            if(fight.Win)LocalRewardGranter.Exec(db,tx,"UPDATE local_amber_trials SET passed_stage=GREATEST(passed_stage,$2),troops=$3::jsonb,updated_ms=$4 WHERE character_id=$1",
                character,fight.Stage,LocalArenaStore.TroopsJson(fight.AtkTroops),now);
            else LocalRewardGranter.Exec(db,tx,"UPDATE local_amber_trials SET fail_until_ms=$2,troops=$3::jsonb,updated_ms=$4 WHERE character_id=$1",
                character,now+Rules.FailCooldownSeconds*1000L,LocalArenaStore.TroopsJson(fight.AtkTroops),now);
            LocalRewardGranter.Exec(db,tx,"INSERT INTO local_amber_trials_fights(fight_key,character_id,stage,win,created_ms) VALUES($1,$2,$3,$4,$5)",key,character,fight.Stage,fight.Win,now);
            if(amber>0)
            {
                var wallet=LocalLostLandResources.Wallet??throw new LocalRewardDenied("no-season-wallet");
                LocalRewardGranter.Exec(db,tx,"SELECT 1 FROM characters WHERE id=$1 FOR UPDATE",character);
                wallet.Add(db,tx,character,LocalLostLandResources.Amber,amber,now,FightSource,new{fight=key,stage=fight.Stage});
            }
        },new{rule=LocalAmberTrialsRules.Revision,stage=stageId,valor,band,win=fight.Win});
        if(!granted.Success)return new(granted.Reason switch{"stage-changed"=>BadParam,"fail-cooldown"=>FailCd,_=>Forbidden},granted.Reason);
        return new(Ok,"fought",fight,granted,fight.FirstLoots);
    }
    public void SaveReplay(string key,byte[] replay,uint crc)
    {
        using var db=Endgame.Open();
        LocalRewardGranter.Exec(db,null,"UPDATE local_amber_trials_fights SET replay=$2,replay_crc=$3 WHERE fight_key=$1",key,replay,(long)crc);
    }
    public byte[]? Replay(string key)
    {
        using var db=Endgame.Open();
        return LocalRewardGranter.Scalar(db,null,"SELECT replay FROM local_amber_trials_fights WHERE fight_key=$1",key) as byte[];
    }

    // ---------------------------------------------------------------- daily reward (9327, 9334)
    public LocalLoot[] DailyLoots(LocalTrialsState s)=>Rules.Stage(Math.Max(1,s.Passed))!.DailyReward;
    public LocalTrialsOutcome ClaimDaily(long account,long character)
    {
        if(!Active(character))return new(Forbidden,"trials-off");
        LocalTrialsState state;
        using(var db=Endgame.Open())state=State(db,null,character);
        var now=NowMs;
        if(!CanDaily(state,now))return new(CantDailyReward,"daily-not-claimable");
        var day=LocalResetClock.Utc.DayIndex(now);var loots=DailyLoots(state);
        var amber=loots.Where(l=>l.Type==1 && l.SubType==LocalLostLandResources.Amber).Sum(l=>l.Value);
        var others=loots.Where(l=>!(l.Type==1 && l.SubType==LocalLostLandResources.Amber) && Rewards.Admitted(l)).ToArray();
        var granted=Rewards.Grant(account,character,DailySource,"day:"+day.ToString(CultureInfo.InvariantCulture),others,null,(db,tx)=>
        {
            Ensure(db,tx,character,now);
            var s=State(db,tx,character);
            if(!CanDaily(s,now))throw new LocalRewardDenied("daily-not-claimable");
            LocalRewardGranter.Exec(db,tx,"UPDATE local_amber_trials SET claim_day=$2,updated_ms=$3 WHERE character_id=$1",character,day,now);
            if(amber>0)
            {
                var wallet=LocalLostLandResources.Wallet??throw new LocalRewardDenied("no-season-wallet");
                LocalRewardGranter.Exec(db,tx,"SELECT 1 FROM characters WHERE id=$1 FOR UPDATE",character);
                wallet.Add(db,tx,character,LocalLostLandResources.Amber,amber,now,DailySource,new{day,stage=state.Passed});
            }
        },new{rule=LocalAmberTrialsRules.Revision,stage=state.Passed,day});
        if(granted.Replayed)return new(CantDailyReward,"daily-claimed",Reward:granted);
        if(!granted.Success)return new(granted.Reason=="daily-not-claimable"?CantDailyReward:Forbidden,granted.Reason,Reward:granted);
        return new(Ok,"claimed",null,granted,loots);
    }
}

// Protocol side of local-amber-trials-v1 (frames named after the client handlers above).
public sealed class LocalAmberTrialsWire(VersionedProtocolAdapter protocol,LocalAmberTrials trials)
{
    public const string ReplayPath="/local-trials-replay/";
    public LocalAmberTrials Trials=>trials;
    // Units the lineup may use (ApiArenaPveGetTroopAck.Units -> TrainingHandler.BuildUnit): the connection's home units.
    public Func<IReadOnlyList<(int Unit,long Count)>>? HomeUnits {get;set;}
    public bool Handles(VersionedProtocolAdapter.GatewayFrame frame)=>trials.Handles(frame.ApiId);
    private byte[] Comm(int api,int code)=>protocol.Frame("ApiCommAck",new Dictionary<string,object?>{["Api"]=api,["Code"]=code});
    private static object LootList(IEnumerable<LocalLoot> loots)=>new Dictionary<string,object?>
        {["Loots"]=loots.Select(l=>(object)new Dictionary<string,object?>{["Type"]=l.Type,["SubType"]=l.SubType,["Value"]=l.Value}).ToArray()};
    private static Dictionary<string,object?> Troop(LocalArenaTroop t,int id,long power)=>new()
    {
        ["Troop"]=new Dictionary<string,object?>
        {
            ["Heros"]=LocalArenaWire.Heroes(t),
            ["Units"]=t.Units.OrderBy(u=>u.Key).Select(u=>(object)new Dictionary<string,object?>{["UnitId"]=u.Key,["Count"]=u.Value,["MaxCount"]=u.Value}).ToArray(),
            ["Id"]=id
        },
        ["PosIdx"]=t.PosIdx,["Power"]=power
    };
    // ApiArenaPveInfoNtf: every field, always (HandleArenaPveInfoNtf keeps absent fields).
    private (int Stage,bool Daily,int Extra,long Valor)? _lastInfo;
    private (int Stage,bool Daily,int Extra,long Valor) Info(long character)
    {
        using var db=trials.Endgame.Open();
        var s=trials.State(db,null,character);var (valor,extra)=trials.Mines(db,null,character);
        return(s.Passed,trials.CanDaily(s,trials.NowMs),extra,valor);
    }
    private byte[] Frame((int Stage,bool Daily,int Extra,long Valor) i)
    {
        _lastInfo=i;
        return protocol.Frame("ApiArenaPveInfoNtf",new Dictionary<string,object?>{["CurStage"]=i.Stage,["CanDailyReward"]=i.Daily,["WithDrawBuildLevel"]=i.Extra,["EquipValue"]=i.Valor});
    }
    public byte[] InfoNtf(long character)=>Frame(Info(character));
    // Endgame tick: Valor and the mine 50 level change with mine upgrades, the daily flag with the UTC day; nothing re-requests 9329.
    public byte[] InfoNtfIfChanged(long character){var i=Info(character);return _lastInfo is null || _lastInfo.Value!=i?Frame(i):[];}
    private byte[] Balances(long character)
    {
        var w=LocalLostLandResources.Wallet?.Balances(character);
        return w is {Count:>0}?protocol.Frame("ApiResourceNtf",new Dictionary<string,object?>{["Res"]=w.Select(b=>(object)new Dictionary<string,object?>{["Type"]=b.Type,["Value"]=b.Value}).ToArray()}):[];
    }
    private byte[] Resources(LocalRewardResult? r)=>r is {Resources.Length:>0}
        ?protocol.Frame("ApiResourceNtf",new Dictionary<string,object?>{["Res"]=r.Resources.OrderBy(v=>v.Type).Select(v=>(object)new Dictionary<string,object?>{["Type"]=v.Type,["Value"]=v.After}).ToArray()}):[];

    public LocalEventReply Handle(VersionedProtocolAdapter.GatewayFrame frame,long account,long character)
    {
        var f=frame.Fields??new Dictionary<string,object?>();var api=frame.ApiId;
        // The info is always answered (the client asks after every Lost Kingdom list); the actions need the running season.
        if(api==LocalAmberTrials.InfoReq)return new(InfoNtf(character).Concat(Comm(api,LocalAmberTrials.Ok)).ToArray(),0,[]);
        if(!trials.Active(character))return new(Comm(api,LocalAmberTrials.Forbidden),0,[]);
        switch(api)
        {
            case LocalAmberTrials.GetTroopReq:
            {
                using var db=trials.Endgame.Open();
                var s=trials.State(db,null,character);
                var stage=trials.Rules.Stage((int)L(f,"StageId"))??trials.Rules.Stage(trials.NextStage(s))!;
                var units=(HomeUnits?.Invoke()??[]).Where(u=>u.Count>0).OrderBy(u=>u.Unit)
                    .Select(u=>(object)new Dictionary<string,object?>{["UnitId"]=u.Unit,["Count"]=u.Count,["MaxCount"]=u.Count}).ToArray();
                return new(protocol.Frame("ApiArenaPveGetTroopAck",new Dictionary<string,object?>
                {
                    ["Heros"]=Array.Empty<object>(),["Units"]=units,
                    ["AtkTroops"]=s.Troops.Select((t,i)=>(object)Troop(t,i+1,trials.Arena.Rules.Power(t.Units))).ToArray(),
                    ["DefTroops"]=trials.EnemyTroops(stage,s.Troops).Select((t,i)=>(object)Troop(t,i+1,stage.Valor)).ToArray()
                }),0,[]);
            }
            case LocalAmberTrials.SetTroopReq:return new(Comm(api,trials.SetTroops(character,LocalArenaWire.TroopRequests(f),HomeUnits?.Invoke())),0,[]);
            case LocalAmberTrials.FightSrc:
            {
                var requests=LocalArenaWire.TroopRequests(f);
                var o=trials.Fight(account,character,(int)L(f,"StageId"),requests.Count>0?requests:null,HomeUnits?.Invoke());
                if(o.Code!=LocalAmberTrials.Ok || o.Fight is null)return new(Comm(api,o.Code),0,[]);
                var fight=o.Fight;uint crc=0;string? url=null;
                if(LocalArenaWire.ReplayBase is {Length:>0} b && trials.Arena.Settings.Replay)
                {
                    try
                    {
                        var replay=new LocalArenaReplay(protocol,trials.Arena.Rules).Build(Record(db:null,character,fight),fight.Battle);
                        crc=LocalArenaReplay.Crc32(replay);trials.SaveReplay(fight.Key,replay,crc);url=b.TrimEnd('/')+ReplayPath+fight.Key;
                    }
                    catch(Exception error) when(error is InvalidDataException or KeyNotFoundException or ArgumentException or NpgsqlException){crc=0;url=null;}
                }
                var ack=new Dictionary<string,object?>
                {
                    ["AtkResults"]=fight.AtkResults.Select((r,i)=>(object)LocalArenaWire.TroopResult(r,fight.AtkTroops[i],i+1)).ToArray(),
                    ["DefResults"]=fight.DefResults.Select((r,i)=>(object)LocalArenaWire.TroopResult(r,fight.DefTroops[i],i+1)).ToArray(),
                    ["Win"]=fight.Win,["FightId"]=new Dictionary<string,object?>{["FightId"]=url??"DUMMY",["Crc32"]=url is null?0u:crc},
                    ["FirstLoots"]=LootList(fight.FirstLoots),["Loots"]=LootList([])
                };
                var head=Resources(o.Reward).Concat(fight.FirstLoots.Length>0?Balances(character):[]).ToArray();
                return new(head,o.Reward?.ItemEventId??0,protocol.Frame("ApiArenaPveFightAck",ack).Concat(InfoNtf(character)).ToArray());
            }
            case LocalAmberTrials.DailyReq:
            {
                var o=trials.ClaimDaily(account,character);
                if(o.Code!=LocalAmberTrials.Ok)return new(Comm(api,o.Code),0,[]);
                return new(Resources(o.Reward).Concat(Balances(character)).ToArray(),o.Reward?.ItemEventId??0,
                    protocol.Frame("ApiGetArenaPveDailyRewardAck",new Dictionary<string,object?>{["Loots"]=LootList(o.Loots??[])}).Concat(InfoNtf(character)).ToArray());
            }
            case LocalAmberTrials.PreviewReq:
            {
                using var db=trials.Endgame.Open();
                return new(protocol.Frame("ApiArenaPveNextDailyRewardLootsAck",new Dictionary<string,object?>{["Loots"]=LootList(trials.DailyLoots(trials.State(db,null,character)))}),0,[]);
            }
            default:throw new InvalidDataException("Unhandled trials API");
        }
    }
    // Replay record on the arena shapes: attacker = the player, defender = the stage (bot).
    private LocalArenaFightRecord Record(NpgsqlConnection? db,long character,LocalTrialsFight fight)
    {
        LocalArenaBrief attacker;
        using(var d=trials.Endgame.Open())attacker=trials.Arena.Brief(d,null,character);
        var stage=trials.Rules.Stage(fight.Stage)!;
        var defender=new LocalArenaBrief(0,LocalArenaStore.BotPlayerBase+fight.Stage,"Stage "+fight.Stage.ToString(CultureInfo.InvariantCulture),stage.Avatar,0,"","",fight.DefPower);
        return new(fight.Key,trials.NowMs,attacker,defender,true,fight.Win,0,0,0,0,0,0,0,0,fight.AtkTroops,fight.DefTroops,fight.AtkResults,fight.DefResults,
            fight.AtkPower,fight.DefPower,fight.FirstLoots,fight.Battle.Ticks);
    }
    private static long L(IReadOnlyDictionary<string,object?> f,string k)=>f.GetValueOrDefault(k) is { } v and not string and not System.Collections.IEnumerable?Convert.ToInt64(v,CultureInfo.InvariantCulture):0;
}
