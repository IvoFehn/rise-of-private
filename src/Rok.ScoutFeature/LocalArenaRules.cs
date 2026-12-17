using System.Globalization;
using System.Text.Json;

// Own rule local-arena-v1 (docs/local-rules/sunset-canyon.md): Sunset Canyon (asynchronous PvP arena). Section "arena" of
// ROK_LOCAL_GAME_RULES; missing or "enabled": false keeps every arena request with the idle safety net exactly as before.
// Needs the "combat" section (local-combat-v1, optional local-combat-skills-v1): the arena battle uses the shared battle
// formula (LocalCombatRules.TickLosses/Distribute/PlayerStats) and commander skills, rage, passives and talents
// (LocalCombatSkills) with own pairing rules (below). Original client tables used: pvp_asynchronous_const (Battle_Time,
// PVP_basic_Score, PVP_K_Constant, Battle_Win_Rewards, Battle_Lose_Rewards), pvp_asynchronous_Postion (16 slots),
// pvp_asynchronous_rank (Type 1 daily / Type 2 season rank rewards), rewards_Rewards, cross_pvp_asynchronous_challenge
// (default gem prices), training units (LocalCombatRules.Units).
public sealed record LocalArenaGemAttempts(bool Enabled,int MaxPerDay,long[] Prices);
public sealed record LocalArenaEvolution(bool Enabled,int[] Achieved,int Active);
public sealed record LocalArenaSettings(string Revision,int UnlockCityHall,int MaxTroops,long MaxUnitsPerTroop,int DailyFree,int TicketItem,
    LocalArenaGemAttempts Gems,int BaseScore,int KFactor,int MinScoreGain,int Opponents,bool Bots,int[] BotHeroes,double[] BotStrength,long BotUnitsPerTroop,
    int MaxTicks,double DamageFactor,int SeasonDays,bool DailyRewards,bool SeasonRewards,bool FightRewards,int RankListSize,int HistoryLimit,
    bool Replay,string ReplayBaseUrl,LocalArenaEvolution Evolution,bool BattleMenu)
{
    public const string RevisionPrefix="local-arena-";
    public static LocalArenaSettings? Current {get;}=Load(Environment.GetEnvironmentVariable("ROK_LOCAL_GAME_RULES"));
    public static LocalArenaSettings? Load(string? path)
    {
        if(string.IsNullOrWhiteSpace(path))return null;
        using var doc=JsonDocument.Parse(File.ReadAllBytes(path));
        return Parse(doc.RootElement);
    }
    public static LocalArenaSettings? Parse(JsonElement root)
    {
        if(!root.TryGetProperty("arena",out var s) || !s.GetProperty("enabled").GetBoolean())return null;
        var revision=s.GetProperty("revision").GetString()??"";
        if(!revision.StartsWith(RevisionPrefix,StringComparison.Ordinal))throw new InvalidDataException("Arena revision must start with "+RevisionPrefix);
        static T Get<T>(JsonElement e,string name,T fallback,Func<JsonElement,T> read)=>e.ValueKind==JsonValueKind.Object && e.TryGetProperty(name,out var v)?read(v):fallback;
        JsonElement Part(string name)=>s.TryGetProperty(name,out var p)?p:default;
        var gems=Part("gemAttempts");var bots=Part("bots");var battle=Part("battle");var rewards=Part("rewards");var replay=Part("replay");var evo=Part("evolution");
        var settings=new LocalArenaSettings(revision,
            Get(s,"unlockCityHall",10,v=>v.GetInt32()),Get(s,"maxTroops",5,v=>v.GetInt32()),Get(s,"maxUnitsPerTroop",300000L,v=>v.GetInt64()),
            Get(s,"dailyFree",5,v=>v.GetInt32()),Get(s,"ticketItem",4024,v=>v.GetInt32()),
            new LocalArenaGemAttempts(Get(gems,"enabled",true,v=>v.GetBoolean()),Get(gems,"maxPerDay",10,v=>v.GetInt32()),
                Get(gems,"prices",Array.Empty<long>(),v=>v.EnumerateArray().Select(x=>x.GetInt64()).ToArray())),
            Get(s,"baseScore",0,v=>v.GetInt32()),Get(s,"kFactor",0,v=>v.GetInt32()),Get(s,"minScoreGain",1,v=>v.GetInt32()),
            Get(s,"opponents",3,v=>v.GetInt32()),
            Get(bots,"enabled",true,v=>v.GetBoolean()),
            Get(bots,"heroes",new[]{12,13,15,16,17,18,22,23,24,25},v=>v.EnumerateArray().Select(x=>x.GetInt32()).ToArray()),
            Get(bots,"strength",new[]{0.7,0.9,1.1},v=>v.EnumerateArray().Select(x=>x.GetDouble()).ToArray()),
            Get(bots,"unitsPerTroop",20000L,v=>v.GetInt64()),
            Get(battle,"maxTicks",0,v=>v.GetInt32()),Get(battle,"damageFactor",1d,v=>v.GetDouble()),
            Get(s,"seasonDays",7,v=>v.GetInt32()),
            Get(rewards,"daily",true,v=>v.GetBoolean()),Get(rewards,"season",true,v=>v.GetBoolean()),Get(rewards,"fight",true,v=>v.GetBoolean()),
            Get(s,"rankListSize",100,v=>v.GetInt32()),Get(s,"historyLimit",20,v=>v.GetInt32()),
            Get(replay,"enabled",false,v=>v.GetBoolean()),Get(replay,"baseUrl","",v=>v.GetString()??""),
            new LocalArenaEvolution(Get(evo,"enabled",true,v=>v.GetBoolean()),
                Get(evo,"achieved",new[]{101,102,103,104,105},v=>v.EnumerateArray().Select(x=>x.GetInt32()).ToArray()),Get(evo,"active",106,v=>v.GetInt32())),
            Get(s,"battleMenu",true,v=>v.GetBoolean()));
        if(settings.UnlockCityHall is <1 or >25 || settings.MaxTroops is <1 or >5 || settings.MaxUnitsPerTroop is <1 or >10_000_000 || settings.DailyFree is <0 or >100 ||
           settings.Gems.MaxPerDay is <0 or >100 || settings.Gems.Prices.Any(p=>p<0) || settings.BaseScore<0 || settings.KFactor<0 || settings.MinScoreGain<0 ||
           settings.Opponents is <1 or >5 || settings.BotHeroes.Length==0 || settings.BotStrength.Length==0 || settings.BotStrength.Any(f=>!double.IsFinite(f) || f is <=0 or >10) ||
           settings.BotUnitsPerTroop is <1 or >10_000_000 || settings.MaxTicks<0 || settings.MaxTicks>3600 || !double.IsFinite(settings.DamageFactor) || settings.DamageFactor<=0 ||
           settings.SeasonDays is <1 or >365 || settings.RankListSize is <1 or >1000 || settings.HistoryLimit is <1 or >200)
            throw new InvalidDataException("Invalid local arena rules");
        if(settings.Replay && settings.ReplayBaseUrl.Length>0 && !Uri.TryCreate(settings.ReplayBaseUrl,UriKind.Absolute,out _))
            throw new InvalidDataException("arena.replay.baseUrl must be an absolute URL");
        return settings;
    }
}

public sealed record LocalArenaPosition(int PosIdx,float X,float Y,float DirX,float DirY);
public sealed record LocalArenaRankReward(int RankFrom,int RankTo,int RewardId,LocalLoot[] Loots);

// One commander troop of a lineup (defence or attack). Units are virtual: the arena never takes or returns city troops.
public sealed record LocalArenaTroop(int PosIdx,int HeroId,int HeroLevel,int HeroStar,bool Awaked,int Hero2,int Hero2Level,int Hero2Star,bool Hero2Awaked,
    int Formation,IReadOnlyDictionary<int,long> Units);

// One fighter of a battle (working state).
public sealed class LocalArenaFighter
{
    public int Slot {get;init;}
    public bool Attacker {get;init;}
    public required LocalArenaTroop Troop {get;init;}
    public Dictionary<int,long> Units {get;init;}=new();
    public Dictionary<int,long> Start {get;init;}=new();
    public double Pending {get;set;}
    public long Lost {get;set;}
    public long Healed {get;set;}
    public double Kill {get;set;}
    public double SkillKill {get;set;}
    public LocalSkillLoadout? Loadout {get;init;}
    public LocalFormationBonus? Formation {get;init;}
    public LocalSkillState? Skill {get;set;}
    public double DamageFactor {get;init;}=1; // local-amber-trials-v1 Valor buff/debuff (kvk_pve_ExtraBuff); 1 in the arena
    public IReadOnlyDictionary<int,(double Atk,double Def,double Hp)>? UnitStats {get;init;} // NPC units with barbarian stats (pve_troops_Troops)
    public long Total=>Units.Values.Sum();
    public long StartTotal=>Start.Values.Sum();
}
// Per-tick log for the replay: who hit whom with how many whole losses, skill casts and deaths.
public sealed record LocalArenaHit(int From,int To,long Loss,LocalSkillCast? Cast);
public sealed record LocalArenaTick(int Tick,LocalArenaHit[] Hits,int[] Dead,long[] Totals);
public sealed record LocalArenaBattle(bool AttackerWins,int Ticks,LocalArenaFighter[] Fighters,LocalArenaTick[] Log);

public sealed class LocalArenaRules
{
    public const string Revision="local-arena-v1";
    public const int ArenaId=1,PositionCount=16;
    public LocalArenaSettings Settings {get;}
    public LocalCombatRules Combat {get;}
    public IReadOnlyList<LocalArenaPosition> Positions {get;}
    public int BaseScore {get;}
    public int KFactor {get;}
    public int MaxTicks {get;}
    public long SeasonMs=>Settings.SeasonDays*86_400_000L;
    public LocalLoot[] WinLoots {get;}
    public LocalLoot[] LoseLoots {get;}
    public IReadOnlyList<LocalArenaRankReward> DailyRewards {get;}
    public IReadOnlyList<LocalArenaRankReward> SeasonRewards {get;}
    public long[] GemPrices {get;}

    public LocalArenaRules(LocalArenaSettings settings,LocalCombatRules combat,Func<string,Dictionary<string,JsonElement>[]> table)
    {
        Settings=settings;Combat=combat;
        static string S(Dictionary<string,JsonElement> r,string k)=>r.TryGetValue(k,out var v) && v.ValueKind==JsonValueKind.String?v.GetString()??"":"";
        static double D(Dictionary<string,JsonElement> r,string k)=>r.TryGetValue(k,out var v) && v.ValueKind==JsonValueKind.Number?v.GetDouble():0;
        var consts=table("pvp_asynchronous_const").GroupBy(r=>S(r,"Key")).ToDictionary(g=>g.Key,g=>D(g.First(),"Value"));
        double Const(string key)=>consts.TryGetValue(key,out var v)?v:throw new InvalidDataException("Original arena constant missing: "+key);
        BaseScore=settings.BaseScore>0?settings.BaseScore:(int)Const("PVP_basic_Score");
        KFactor=settings.KFactor>0?settings.KFactor:(int)Const("PVP_K_Constant");
        MaxTicks=settings.MaxTicks>0?settings.MaxTicks:Math.Max(1,(int)Math.Round(Const("Battle_Time")*1000/Math.Max(100,combat.Settings.TickMs)));
        Positions=table("pvp_asynchronous_Postion").Select(r=>new LocalArenaPosition((int)D(r,"PosIdx"),(float)D(r,"PosX"),(float)D(r,"PosY"),(float)D(r,"DirX"),(float)D(r,"DirY")))
            .OrderBy(p=>p.PosIdx).ToArray();
        if(Positions.Count!=PositionCount || Positions.Select(p=>p.PosIdx).Distinct().Count()!=PositionCount)
            throw new InvalidDataException("pvp_asynchronous_Postion must hold 16 distinct slots (AsyncPVPHandler 4/0 ignores other lists)");
        var rewards=table("rewards_Rewards").GroupBy(r=>(int)D(r,"ID")).ToDictionary(g=>g.Key,
            g=>g.OrderBy(r=>D(r,"DefaultSortIndex")).Select(r=>new LocalLoot((int)D(r,"Type"),(int)D(r,"SubType"),(long)D(r,"Value"))).ToArray());
        LocalLoot[] Loots(int id)=>rewards.TryGetValue(id,out var l)?l:[];
        WinLoots=Loots((int)Const("Battle_Win_Rewards"));LoseLoots=Loots((int)Const("Battle_Lose_Rewards"));
        var ranks=table("pvp_asynchronous_rank").Select(r=>(Type:(int)D(r,"Type"),U:(int)D(r,"Rank_U"),Dn:(int)D(r,"Rank_D"),Id:(int)D(r,"Rewards"))).ToArray();
        // Rank_D is the better (lower) and Rank_U the worse rank of a bracket (row 2: Rank_D 2, Rank_U 3).
        LocalArenaRankReward[] Brackets(int type)=>ranks.Where(r=>r.Type==type).Select(r=>new LocalArenaRankReward(Math.Min(r.U,r.Dn),Math.Max(r.U,r.Dn),r.Id,Loots(r.Id)))
            .OrderBy(r=>r.RankFrom).ToArray();
        DailyRewards=Brackets(1);SeasonRewards=Brackets(2);
        GemPrices=settings.Gems.Prices.Length>0?settings.Gems.Prices
            :table("cross_pvp_asynchronous_challenge").OrderBy(r=>D(r,"PURCHASE_TIMES")).Select(r=>(long)D(r,"PURCHASE_GEM")).ToArray();
        if(settings.Gems.Enabled && GemPrices.Length==0)throw new InvalidDataException("Arena gem attempts need prices");
    }

    public LocalArenaPosition Position(int posIdx)=>Positions.FirstOrDefault(p=>p.PosIdx==posIdx)??Positions[0];
    public long GemPrice(int purchaseNo)=>GemPrices[Math.Clamp(purchaseNo,1,GemPrices.Length)-1];
    public LocalArenaRankReward? RewardFor(IReadOnlyList<LocalArenaRankReward> brackets,int rank)=>rank<=0?null:brackets.FirstOrDefault(b=>rank>=b.RankFrom && rank<=b.RankTo);
    public bool UnitAllowed(int unit)=>Combat.Units.TryGetValue(unit,out var u) && u.Type is >=1 and <=4;
    public long Power(IReadOnlyDictionary<int,long> units)=>Combat.Power(units);
    public long Power(IEnumerable<LocalArenaTroop> troops)=>troops.Sum(t=>Power(t.Units));

    // ---------------------------------------------------------------- score (own rule: Elo with the original K)
    // Expected result of A against B; a win gains max(minScoreGain, round(K x (1 - E))), the loser loses the same
    // amount (never below 0). Bots are virtual: only the real side changes.
    public static double Expected(int a,int b)=>1/(1+Math.Pow(10,(b-a)/400d));
    public (int Attacker,int Defender) ScoreDelta(int attackerScore,int defenderScore,bool attackerWins)
    {
        var e=Expected(attackerScore,defenderScore);
        var delta=attackerWins?Math.Max(Settings.MinScoreGain,(int)Math.Round(KFactor*(1-e))):-Math.Max(Settings.MinScoreGain,(int)Math.Round(KFactor*e));
        var atk=Math.Max(-attackerScore,delta);
        var def=Math.Max(-defenderScore,-delta);
        return(atk,def);
    }

    // ---------------------------------------------------------------- bots (own rule)
    // A bot copies the strength of the challenger: its troops = the challenger's defence lineup (or attack lineup basis)
    // scaled by the slot factor; without a lineup BotUnitsPerTroop units of the challenger's best unit tier. Commander from
    // arena.bots.heroes, level = challenger's best commander level. Deterministic per (character, generation, slot).
    public LocalArenaTroop[] BotLineup(long character,long generation,int slot,IReadOnlyList<LocalArenaTroop> reference,int bestHeroLevel,int bestTier)
    {
        var factor=Settings.BotStrength[Math.Min(slot,Settings.BotStrength.Length-1)];
        var rng=new ArenaRandom(unchecked((ulong)character*0x9E3779B97F4A7C15UL^(ulong)generation*0xBF58476D1CE4E5B9UL^(ulong)(slot+1)));
        var count=reference.Count>0?reference.Count:Math.Min(3,Settings.MaxTroops);
        var heroes=Settings.BotHeroes.OrderBy(_=>rng.Next()).Distinct().Take(count).ToArray();
        var troops=new List<LocalArenaTroop>();
        for(var i=0;i<count;i++)
        {
            IReadOnlyDictionary<int,long> units;
            if(reference.Count>0)
                units=reference[i].Units.ToDictionary(p=>p.Key,p=>Math.Max(1,(long)Math.Round(p.Value*factor)));
            else
            {
                var type=i%3+1;
                var unit=Combat.Units.Values.Where(u=>u.Type==type && u.Tier==Math.Clamp(bestTier,1,5)).OrderBy(u=>u.UnitId).FirstOrDefault()
                    ??Combat.Units.Values.Where(u=>u.Type is >=1 and <=3).OrderBy(u=>u.Tier).ThenBy(u=>u.UnitId).First();
                units=new Dictionary<int,long>{[unit.UnitId]=Math.Max(1,(long)Math.Round(Settings.BotUnitsPerTroop*factor))};
            }
            var hero=heroes.Length>0?heroes[i%heroes.Length]:Settings.BotHeroes[0];
            troops.Add(new LocalArenaTroop(9+i,hero,Math.Clamp(bestHeroLevel,1,60),1,false,0,0,0,false,0,units));
        }
        return troops.ToArray();
    }

    // ---------------------------------------------------------------- battle (own rule, shared formula)
    // Pairing: every living troop attacks one living enemy troop (index i -> enemy i mod n, both lists ordered by slot)
    // in each tick. Losses per pair = LocalCombatRules.TickLosses(own troop, target) x arena damage factor; a troop's
    // losses are the sum of all hits on it (fractions carry over), distributed over its units (Distribute). With
    // local-combat-skills-v1: rage per troop (+attack when it has a target, +hit when it is targeted), active skill
    // damage/heal and buffs exactly as in PvP (LocalCombatSkills.Rage/Apply/Merge). The attacker wins only by defeating
    // every defending troop within MaxTicks (Battle_Time); otherwise the defence holds. No city buffs: the canyon fights
    // with commanders, skills, talents, formation and the chosen virtual units only.
    public LocalArenaBattle Fight(IReadOnlyList<LocalArenaFighter> attackers,IReadOnlyList<LocalArenaFighter> defenders,int? maxTicks=null)
    {
        var all=attackers.Concat(defenders).ToArray();
        var skills=Combat.Skills;
        if(skills is not null)foreach(var f in all)f.Skill??=new LocalSkillState();
        var log=new List<LocalArenaTick>();
        var ticks=0;
        (double Atk,double Def,double Hp) Stats(LocalArenaFighter f,int unit,int tick,bool vsBot)
        {
            var bonus=skills is null?f.Formation:LocalCombatSkills.Merge(f.Formation,f.Loadout);
            var p=f.UnitStats is { } npc && npc.TryGetValue(unit,out var e)?e:Combat.PlayerStats(unit,f.Troop.HeroLevel,null,bonus);
            if(skills is not null)p=LocalCombatSkills.Apply(p,f.Skill,tick);
            return p;
        }
        LocalCombatRules.Side Side(LocalArenaFighter f,int tick)=>new(f.Units.Where(p=>p.Value>0).ToDictionary(p=>p.Key,p=>p.Value),u=>Stats(f,u,tick,false),Settings.DamageFactor*f.DamageFactor);
        for(var tick=1;tick<=(maxTicks??MaxTicks);tick++)
        {
            var atk=attackers.Where(f=>f.Total>0).OrderBy(f=>f.Slot).ToArray();
            var def=defenders.Where(f=>f.Total>0).OrderBy(f=>f.Slot).ToArray();
            if(atk.Length==0 || def.Length==0)break;
            ticks=tick;
            var targets=new Dictionary<LocalArenaFighter,LocalArenaFighter>();
            for(var i=0;i<atk.Length;i++)targets[atk[i]]=def[i%def.Length];
            for(var i=0;i<def.Length;i++)targets[def[i]]=atk[i%atk.Length];
            var targeted=targets.Values.ToHashSet();
            var hits=new List<(LocalArenaFighter From,LocalArenaFighter To,double Damage,LocalSkillCast? Cast,double Heal)>();
            foreach(var f in atk.Concat(def))
            {
                var t=targets[f];
                var own=Side(f,tick);var foe=Side(t,tick);
                var damage=Combat.TickLosses(own,foe);
                LocalSkillCast? cast=null;double heal=0;
                if(skills is not null)
                {
                    var foes=(f.Attacker?def:atk).Select(x=>x.Skill!).ToList();
                    cast=skills.Rage(f.Skill!,f.Loadout,foes,tick,true,targeted.Contains(f),Combat.Settings.TickMs);
                    if(cast is not null)
                    {
                        cast.Damage=cast.DamageMultiplier*damage*Math.Max(0,1+f.Skill!.Sum("skill",tick));
                        f.Skill.SkillDamage+=cast.Damage;
                        heal=cast.HealMultiplier*Combat.TickLosses(foe,own);
                    }
                }
                hits.Add((f,t,damage+(cast?.Damage??0),cast,heal));
            }
            // Whole losses per target, credited to the hitting troops by their share of this tick's damage.
            var byTarget=hits.GroupBy(h=>h.To).ToDictionary(g=>g.Key,g=>g.ToArray());
            var losses=new Dictionary<LocalArenaFighter,long>();
            foreach(var (target,list) in byTarget)
            {
                target.Pending+=list.Sum(h=>h.Damage);
                var total=target.Total;
                var whole=(long)Math.Min(total,Math.Floor(target.Pending));
                target.Pending=whole>=total?0:target.Pending-whole;
                losses[target]=whole;
                var sum=list.Sum(h=>h.Damage);
                foreach(var h in list)
                {
                    var share=sum<=0?0:whole*h.Damage/sum;
                    h.From.Kill+=share;
                    if(h.Cast is not null && h.Damage>0)h.From.SkillKill+=share*(h.Cast.Damage/h.Damage);
                }
            }
            foreach(var (target,whole) in losses)
            {
                if(whole<=0)continue;
                var dist=LocalCombatRules.Distribute(target.Units,whole);
                foreach(var (u,c) in dist)target.Units[u]-=c;
                target.Lost+=whole;
            }
            // Healing (local-combat-skills-v1): units lost in this battle return to the casting troop.
            foreach(var h in hits.Where(h=>h.Cast is {HealMultiplier:>0} && h.From.Total>0))
            {
                var f=h.From;
                var lostByUnit=f.Start.ToDictionary(p=>p.Key,p=>Math.Max(0,p.Value-f.Units.GetValueOrDefault(p.Key))).Where(p=>p.Value>0).ToDictionary(p=>p.Key,p=>p.Value);
                var back=LocalCombatRules.Distribute(lostByUnit,Math.Min((long)Math.Floor(h.Heal),lostByUnit.Values.Sum()));
                foreach(var (u,c) in back.Where(p=>p.Value>0)){f.Units[u]=f.Units.GetValueOrDefault(u)+c;f.Lost-=c;}
                h.Cast!.Healed=back.Values.Sum();f.Healed+=h.Cast.Healed;f.Skill!.Healed+=h.Cast.Healed;
            }
            var dead=all.Where(f=>f.Total<=0 && losses.ContainsKey(f) && losses[f]>0).Select(f=>f.Slot+(f.Attacker?0:100)).ToArray();
            log.Add(new LocalArenaTick(tick,hits.Select(h=>new LocalArenaHit(h.From.Slot+(h.From.Attacker?0:100),h.To.Slot+(h.To.Attacker?0:100),
                losses.GetValueOrDefault(h.To),h.Cast)).ToArray(),dead,all.Select(f=>f.Total).ToArray()));
        }
        var win=defenders.All(f=>f.Total<=0) && attackers.Any(f=>f.Total>0);
        return new LocalArenaBattle(win,ticks,all,log.ToArray());
    }

    public static string Key(long v)=>v.ToString(CultureInfo.InvariantCulture);
    internal sealed class ArenaRandom(ulong state)
    {
        private ulong _s=state;
        public ulong Next(){var z=_s+=0x9E3779B97F4A7C15UL;z=(z^(z>>30))*0xBF58476D1CE4E5B9UL;z=(z^(z>>27))*0x94D049BB133111EBUL;return z^(z>>31);}
        public int Below(int n)=>n<=1?0:(int)(Next()%(ulong)n);
    }
}
