using System.Globalization;
using System.Text.Json;

// Own rules local-combat-v1 (docs/local-rules/combat.md): barbarians (WP-5),
// battle calculator (WP-6) and battle reports (WP-7). Section "combat" of
// config/local-game-rules.json; needs the "marches" section (local-marches-v1)
// and the shared world map. Absent or enabled=false: NPC targets stay refused
// (237) exactly as before. Original table values have precedence.
public sealed record LocalCombatSettings(string Revision,
    int MaxLevel,int PerCastle,double CastleRadius,int LevelsAboveUnlocked,int GlobalCount,int RefreshSeconds,int LifetimeSeconds,
    int SearchResults,double AttackDistance,double MaxAp,double ApPerHour,bool RefundApWithoutBattle,
    int TickMs,int MaxTicks,double DamagePerSqrtUnit,double PlayerDamageFactor,double NpcDamageFactor,double HeroLevelAttackBonus,bool BarbarianRecovers,
    int DisplayPicks,bool KillExp,bool ReportMail,bool ShowReportLog)
{
    public const string Prefix="local-combat-";
    // Own rule local-item-buffs-v1 (combat.battle.cityBuffs, docs/local-rules/combat.md): player units fight with the
    // city buffs of their owner (LocalBuffs: research, VIP, alliance, KvK, buff items, city skin). Default off.
    public bool CityBuffs {get;init;}
    public static LocalCombatSettings? Current {get;}=Load(Environment.GetEnvironmentVariable("ROK_LOCAL_GAME_RULES"));
    public static LocalCombatSettings? Load(string? path)
    {
        if(string.IsNullOrWhiteSpace(path))return null;
        using var doc=JsonDocument.Parse(File.ReadAllBytes(path));
        return Parse(doc.RootElement);
    }
    public static LocalCombatSettings? Parse(JsonElement root)
    {
        if(!root.TryGetProperty("combat",out var c) || !c.GetProperty("enabled").GetBoolean())return null;
        var revision=c.GetProperty("revision").GetString()??"";
        if(!revision.StartsWith(Prefix,StringComparison.Ordinal))throw new InvalidDataException("Combat rule revision must start with "+Prefix);
        static T Get<T>(JsonElement s,string name,T fallback,Func<JsonElement,T> read)=>s.ValueKind==JsonValueKind.Object && s.TryGetProperty(name,out var v)?read(v):fallback;
        JsonElement Part(string name)=>c.TryGetProperty(name,out var p)?p:default;
        var b=Part("barbarians");var ap=Part("ap");var battle=Part("battle");var rewards=Part("rewards");var report=Part("report");
        var s=new LocalCombatSettings(revision,
            Get(b,"maxLevel",40,v=>v.GetInt32()),Get(b,"perCastle",8,v=>v.GetInt32()),Get(b,"castleRadius",900d,v=>v.GetDouble()),
            Get(b,"levelsAboveUnlocked",1,v=>v.GetInt32()),Get(b,"globalCount",200,v=>v.GetInt32()),Get(b,"refreshSeconds",0,v=>v.GetInt32()),
            Get(b,"lifetimeSeconds",0,v=>v.GetInt32()),Get(b,"searchResults",10,v=>v.GetInt32()),Get(b,"attackDistance",6d,v=>v.GetDouble()),
            Get(ap,"max",0d,v=>v.GetDouble()),Get(ap,"perHour",0d,v=>v.GetDouble()),Get(ap,"refundWithoutBattle",true,v=>v.GetBoolean()),
            Get(battle,"tickMs",1000,v=>v.GetInt32()),Get(battle,"maxTicks",600,v=>v.GetInt32()),Get(battle,"damagePerSqrtUnit",10d,v=>v.GetDouble()),
            Get(battle,"playerDamageFactor",1d,v=>v.GetDouble()),Get(battle,"npcDamageFactor",0.02,v=>v.GetDouble()),
            Get(battle,"heroLevelAttackBonus",0.01,v=>v.GetDouble()),Get(battle,"barbarianRecovers",true,v=>v.GetBoolean()),
            Get(rewards,"displayPicks",2,v=>v.GetInt32()),Get(rewards,"killExp",true,v=>v.GetBoolean()),
            Get(report,"mail",true,v=>v.GetBoolean()),Get(report,"showLog",false,v=>v.GetBoolean()));
        static bool Finite(double v)=>double.IsFinite(v);
        if(s.MaxLevel is <1 or >40 || s.PerCastle is <0 or >100 || s.CastleRadius is <60 or >3600 || s.LevelsAboveUnlocked is <0 or >40 ||
           s.GlobalCount is <0 or >20000 || s.RefreshSeconds is <0 or >86400 || s.LifetimeSeconds is <0 or >604800 || s.SearchResults is <1 or >50 ||
           !Finite(s.AttackDistance) || s.AttackDistance is <0 or >60 || !Finite(s.MaxAp) || s.MaxAp<0 || !Finite(s.ApPerHour) || s.ApPerHour<0 ||
           s.TickMs is <100 or >10000 || s.MaxTicks is <1 or >36000 || !Finite(s.DamagePerSqrtUnit) || s.DamagePerSqrtUnit<=0 ||
           !Finite(s.PlayerDamageFactor) || s.PlayerDamageFactor<=0 || !Finite(s.NpcDamageFactor) || s.NpcDamageFactor<0 ||
           !Finite(s.HeroLevelAttackBonus) || s.HeroLevelAttackBonus is <0 or >1 || s.DisplayPicks is <0 or >20)
            throw new InvalidDataException("Invalid local combat rules");
        return s with{CityBuffs=Get(battle,"cityBuffs",false,v=>v.GetBoolean()),Skills=LocalCombatSkillSettings.Parse(c)};
    }
    // Own rule local-combat-skills-v1 (combat.skills): commander skills, rage, passive skills and talents in battle. Null = off.
    public LocalCombatSkillSettings? Skills {get;init;}
}

public sealed record LocalCombatUnitStats(int UnitId,int Type,int Tier,double Atk,double Def,double Hp,long Power);
public sealed record LocalEnemyUnit(int UnitId,long Count,double Atk,double Def,double Hp);
public sealed record LocalBarbarianRow(int Id,int Level,int CostAp,int KillReward,long KillExp,int Display,int DisappearSeconds,float Radius,bool Recover,
    int HeroId,int HeroStar,int HeroLevel,int ReportShowType,int StatShowType,LocalEnemyUnit[] Units)
{
    public long TotalUnits=>Units.Sum(u=>u.Count);
}
public sealed record LocalGachaContent(int Type,int ItemId,long Count,int Odds);
public sealed record LocalGachaBox(int Id,int ValueMin,int ValueMax,LocalGachaContent[] Content);

// Original terms (schema 0): barbarian_Barbarian (Type 1, canonical row ID = level),
// pve_troops_EnemyTroops/Troops, training_Training, box_Box_gacha/box_Gacha_content,
// rewards_Rewards, gdconst_const (Pve_Max_Ap, Pve_Recovery_Speed, Bar_Refresh_Intv).
public sealed class LocalCombatRules
{
    public const int NpcPlayer=-2,NpcBar=1,TroopStateAttack=3;
    public LocalCombatSettings Settings {get;}
    public IReadOnlyDictionary<int,LocalBarbarianRow> Barbarians {get;}
    public IReadOnlyDictionary<int,LocalCombatUnitStats> Units {get;}
    public IReadOnlyDictionary<int,LocalGachaBox> Boxes {get;}
    public IReadOnlyDictionary<int,LocalLoot[]> DisplayRewards {get;}
    public IReadOnlySet<int> Items {get;}
    // hero_Hero (HeroID, Star) pairs: the client's HeroHandler.GetHeroConfig(heroId, star) index.
    public IReadOnlySet<(int HeroId,int Star)> HeroConfigs {get;private set;}=new HashSet<(int,int)>();
    // hero_Hero row ID -> (HeroID, Star): pve_troops_EnemyTroops.Hero1ID names a row, not a HeroID.
    public IReadOnlyDictionary<int,(int HeroId,int Star)> HeroRows {get;private set;}=new Dictionary<int,(int,int)>();
    public double MaxAp {get;}
    public double ApPerHour {get;}
    public int RefreshSeconds {get;}
    public string Revision=>Settings.Revision;

    private LocalCombatRules(LocalCombatSettings settings,Dictionary<int,LocalBarbarianRow> barbarians,Dictionary<int,LocalCombatUnitStats> units,
        Dictionary<int,LocalGachaBox> boxes,Dictionary<int,LocalLoot[]> display,HashSet<int> items,double maxAp,double apPerHour,int refresh)
    {Settings=settings;Barbarians=barbarians;Units=units;Boxes=boxes;DisplayRewards=display;Items=items;MaxAp=maxAp;ApPerHour=apPerHour;RefreshSeconds=refresh;}

    public static LocalCombatRules FromTables(Func<string,Dictionary<string,JsonElement>[]> table,LocalCombatSettings settings)
    {
        static bool Zero(Dictionary<string,JsonElement> r)=>!r.TryGetValue("Schema",out var s) || s.GetInt64()==0;
        static int I(Dictionary<string,JsonElement> r,string k)=>r.TryGetValue(k,out var v) && v.ValueKind==JsonValueKind.Number?(int)v.GetDouble():0;
        static double D(Dictionary<string,JsonElement> r,string k)=>r.TryGetValue(k,out var v) && v.ValueKind==JsonValueKind.Number?v.GetDouble():0;
        static string S(Dictionary<string,JsonElement> r,string k)=>r.TryGetValue(k,out var v) && v.ValueKind==JsonValueKind.String?v.GetString()??"":"";
        var units=new Dictionary<int,LocalCombatUnitStats>();
        foreach(var r in table("training_Training").Where(Zero))
            units.TryAdd(I(r,"Id"),new(I(r,"Id"),I(r,"Type"),I(r,"Tier"),D(r,"Atk"),D(r,"Def"),D(r,"Hp"),(long)D(r,"Power")));
        if(!units.TryGetValue(1,out var t1) || t1.Atk!=62 || t1.Def!=120 || t1.Hp!=120)throw new InvalidDataException("Original T1 infantry combat terms differ");
        // pve_troops_EnemyTroops.Hero1ID is a hero_Hero row ID (10021 = HeroID 2, Star 1); the client
        // looks commanders up by (HeroID, Star), so reports and squares carry the HeroID.
        var heroRows=table("hero_Hero").GroupBy(r=>I(r,"ID")).ToDictionary(g=>g.Key,g=>(HeroId:I(g.First(),"HeroID"),Star:Math.Max(1,I(g.First(),"Star"))));
        var heroConfigs=heroRows.Values.Select(h=>(h.HeroId,h.Star)).ToHashSet();
        var troops=table("pve_troops_Troops").GroupBy(r=>I(r,"ID")).ToDictionary(g=>g.Key,g=>g.ToArray());
        var enemy=table("pve_troops_EnemyTroops").Where(r=>S(r,"ZoneX") is "all" or "").GroupBy(r=>I(r,"EnemyTroops")).ToDictionary(g=>g.Key,g=>g.First());
        var barbarians=new Dictionary<int,LocalBarbarianRow>();
        // Canonical ordinary barbarian per level: Type 1 with ID = Level (1..40, the
        // rows that carry KillReward 3000+level); formation/event variants are not spawned.
        foreach(var r in table("barbarian_Barbarian").Where(r=>I(r,"Type")==1 && I(r,"ID")==I(r,"Level") && I(r,"Level") is >=1 and <=40))
        {
            var level=I(r,"Level");
            if(level>settings.MaxLevel)continue;
            if(!enemy.TryGetValue(I(r,"EnemyTroops"),out var e) || !troops.TryGetValue(I(e,"Troops"),out var rows))
                throw new InvalidDataException("Original enemy troops missing for barbarian "+I(r,"ID"));
            var list=new List<LocalEnemyUnit>();
            foreach(var t in rows)
            {
                var unit=I(t,"TroopType");
                if(!units.TryGetValue(unit,out var stats))throw new InvalidDataException("Original barbarian unit missing "+unit);
                double Stat(string key,double base_,string buff)=>(D(t,key)>0?D(t,key):base_)*(1+D(t,buff));
                list.Add(new(unit,(long)D(t,"TroopNum"),Stat("ATK",stats.Atk,"ATKBuff"),Stat("DEF",stats.Def,"DEFBuff"),Stat("HP",stats.Hp,"HPBuff")));
            }
            if(list.Count==0 || list.Any(u=>u.Count<=0))throw new InvalidDataException("Unexpected original enemy troops "+I(r,"ID"));
            if(!heroRows.TryGetValue(I(e,"Hero1ID"),out var leader))throw new InvalidDataException("Original barbarian commander missing in hero_Hero "+I(e,"Hero1ID"));
            barbarians.Add(level,new(I(r,"ID"),level,I(r,"CostAP"),I(r,"KillReward"),(long)D(r,"KillExp"),I(r,"Display"),I(r,"DisappearTick"),
                (float)D(r,"Radius"),I(r,"Recover")==1,leader.HeroId,leader.Star,I(e,"Hero1Level"),I(e,"ReportShowType"),I(e,"StatShowType"),list.ToArray()));
        }
        if(!barbarians.ContainsKey(1))throw new InvalidDataException("Original barbarian level 1 missing");
        var content=table("box_Gacha_content").GroupBy(r=>I(r,"ID")).ToDictionary(g=>g.Key,g=>g.Select(r=>new LocalGachaContent(I(r,"Type"),I(r,"ItemID"),(long)D(r,"Count"),I(r,"Odds"))).ToArray());
        var boxes=new Dictionary<int,LocalGachaBox>();
        foreach(var r in table("box_Box_gacha"))
            if(content.TryGetValue(I(r,"ContentID"),out var c))boxes.TryAdd(I(r,"ID"),new(I(r,"ID"),Math.Max(1,I(r,"ValueMin")),Math.Max(1,Math.Max(I(r,"ValueMin"),I(r,"ValueMax"))),c));
        var displayIds=barbarians.Values.Select(b=>b.Display).ToHashSet();
        var display=table("rewards_Rewards").Where(r=>displayIds.Contains(I(r,"ID"))).GroupBy(r=>I(r,"ID"))
            .ToDictionary(g=>g.Key,g=>g.OrderBy(r=>I(r,"DefaultSortIndex")).Select(r=>new LocalLoot(I(r,"Type"),I(r,"SubType"),(long)D(r,"Value"))).ToArray());
        var items=table("items_items").Select(r=>I(r,"ID")).Where(id=>id>0).ToHashSet();
        var consts=table("gdconst_const").Where(r=>S(r,"ZoneX") is "all" or "").GroupBy(r=>S(r,"Key")).ToDictionary(g=>g.Key,g=>D(g.First(),"Value"));
        var maxAp=settings.MaxAp>0?settings.MaxAp:consts.GetValueOrDefault("Pve_Max_Ap");
        var apPerHour=settings.ApPerHour>0?settings.ApPerHour:consts.GetValueOrDefault("Pve_Recovery_Speed");
        var refresh=settings.RefreshSeconds>0?settings.RefreshSeconds:(int)consts.GetValueOrDefault("Bar_Refresh_Intv");
        if(maxAp<=0 || apPerHour<=0 || refresh<=0)throw new InvalidDataException("Original PvE constants missing");
        return new(settings,barbarians,units,boxes,display,items,maxAp,apPerHour,refresh){HeroConfigs=heroConfigs,HeroRows=heroRows,
            Skills=settings.Skills is {Enabled:true} skills?new LocalCombatSkills(table,skills):null};
    }
    // local-combat-skills-v1 (combat.skills): null when switched off; then every battle is exactly local-combat-v1.
    public LocalCombatSkills? Skills {get;private set;}

    public LocalBarbarianRow? ByRowId(int id)=>Barbarians.Values.FirstOrDefault(b=>b.Id==id)??(_extra.TryGetValue(id,out var e)?e.Row:null);
    // local-world-pve-v1 (worldPve.eventBarbarians): additional barbarian_Barbarian rows (e.g. Type 12 thieves) by row ID with
    // their NpcBType; ordinary rows keep BType NpcBar.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<int,(LocalBarbarianRow Row,int BType)> _extra=new();
    public void AddRow(LocalBarbarianRow row,int bType)=>_extra[row.Id]=(row,bType);
    public int BTypeOf(int rowId)=>_extra.TryGetValue(rowId,out var e)?e.BType:NpcBar;
    public IReadOnlyCollection<LocalBarbarianRow> ExtraRows=>_extra.Values.Select(e=>e.Row).ToArray();
    public int MaxLevel=>Barbarians.Keys.Max();
    public long LifetimeMs(LocalBarbarianRow row)=>1000L*(Settings.LifetimeSeconds>0?Settings.LifetimeSeconds:row.DisappearSeconds>0?row.DisappearSeconds:21600);

    // Action points: client PveHandler (APStamp + APSpeed/3600000 * (ServerTime - LastSync), capped at MaxAP).
    public double ApAt(double ap,long apMs,long now)=>ap>=MaxAp?ap:Math.Min(MaxAp,ap+ApPerHour*Math.Max(0,now-apMs)/3_600_000d);

    // ---------------------------------------------------------------- battle (own formula)
    // Per tick and side: losses = factor x perSqrt x sqrt(N_attacker) x (avgAtk_attacker/avgDef_defender) x (100/avgHp_defender),
    // averages weighted by unit counts; fractional losses carry over between ticks.
    public sealed record Side(IReadOnlyDictionary<int,long> Units,Func<int,(double Atk,double Def,double Hp)> Stats,double Factor)
    {
        public long Total=>Units.Values.Sum();
        public (double Atk,double Def,double Hp) Average()
        {
            var n=(double)Total;if(n<=0)return(0,1,1);
            double a=0,d=0,h=0;
            foreach(var (u,c) in Units){var s=Stats(u);a+=c*s.Atk;d+=c*s.Def;h+=c*s.Hp;}
            return(a/n,Math.Max(1e-9,d/n),Math.Max(1e-9,h/n));
        }
    }
    public double TickLosses(Side from,Side to)
    {
        var n=from.Total;if(n<=0 || to.Total<=0)return 0;
        var a=from.Average();var d=to.Average();
        return from.Factor*Settings.DamagePerSqrtUnit*Math.Sqrt(n)*(a.Atk/d.Def)*(100/d.Hp);
    }
    // Whole losses distributed proportionally to the unit counts (largest remainder, ties by unit id).
    public static Dictionary<int,long> Distribute(IReadOnlyDictionary<int,long> units,long losses)
    {
        var result=units.Keys.ToDictionary(u=>u,_=>0L);
        var total=units.Values.Sum();
        losses=Math.Min(losses,total);
        if(losses<=0 || total<=0)return result;
        var shares=units.OrderBy(p=>p.Key).Select(p=>(Unit:p.Key,Count:p.Value,Exact:(double)losses*p.Value/total)).ToArray();
        long given=0;
        foreach(var s in shares){var whole=Math.Min(s.Count,(long)Math.Floor(s.Exact));result[s.Unit]=whole;given+=whole;}
        foreach(var s in shares.OrderByDescending(s=>s.Exact-Math.Floor(s.Exact)).ThenBy(s=>s.Unit))
        {
            if(given>=losses)break;
            if(result[s.Unit]<s.Count){result[s.Unit]++;given++;}
        }
        foreach(var s in shares.OrderBy(s=>s.Unit))
        {
            if(given>=losses)break;
            var room=s.Count-result[s.Unit];var add=Math.Min(room,losses-given);result[s.Unit]+=add;given+=add;
        }
        return result;
    }
    // One barbarian battle tick (pure; LocalMarchService.TickOnce and the A/B replay use exactly this). Without skills
    // (Skills null or skills null) it is the unchanged local-combat-v1 tick.
    public sealed record BarbarianStep(Dictionary<int,long> Bar,Dictionary<int,long> Healthy,Dictionary<int,long> Wounded,double BarPending,double PlayerPending,
        long BarLoss,long PlayerLoss,LocalSkillPair? Skills,LocalSkillCast? PlayerCast,LocalSkillCast? EnemyCast);
    public BarbarianStep Step(LocalBarbarianRow row,IReadOnlyDictionary<int,long> playerUnits,IReadOnlyDictionary<int,long> wounded,IReadOnlyDictionary<int,long> barUnits,
        IReadOnlyDictionary<int,long> barStart,double barPending,double playerPending,int tick,int heroLevel,IReadOnlyDictionary<int,double>? cityBuffs,
        LocalFormationBonus? formation,LocalSkillPair? skills=null,LocalSkillLoadout? player=null,LocalSkillLoadout? npc=null)
    {
        var on=Skills is not null && skills is not null;
        var st=on?skills!.Clone():null;
        var bonus=on?LocalCombatSkills.Merge(formation,player):formation;
        var npcBonus=on?player?.NpcDamage??0:0;
        var p=new Side(playerUnits,u=>on?LocalCombatSkills.Apply(PlayerStats(u,heroLevel,cityBuffs,bonus),st!.P,tick,npcBonus):PlayerStats(u,heroLevel,cityBuffs,bonus),Settings.PlayerDamageFactor);
        var e=new Side(barUnits,u=>on?LocalCombatSkills.Apply(EnemyStats(row,u),st!.E,tick):EnemyStats(row,u),Settings.NpcDamageFactor);
        var toBar=TickLosses(p,e);var toPlayer=TickLosses(e,p);
        barPending+=toBar;playerPending+=toPlayer;
        LocalSkillCast? pc=null,ec=null;
        if(on)
        {
            var fighting=p.Total>0 && e.Total>0;
            pc=Skills!.Rage(st!.P,player,[st.E],tick,fighting,fighting,Settings.TickMs);
            ec=Skills.Rage(st.E,npc,[st.P],tick,fighting,fighting,Settings.TickMs);
            if(pc is not null){pc.Damage=pc.DamageMultiplier*toBar*Math.Max(0,1+st.P.Sum("skill",tick));barPending+=pc.Damage;st.P.SkillDamage+=pc.Damage;}
            if(ec is not null){ec.Damage=ec.DamageMultiplier*toPlayer*Math.Max(0,1+st.E.Sum("skill",tick));playerPending+=ec.Damage;st.E.SkillDamage+=ec.Damage;}
        }
        static long Whole(ref double pending,long total){var w=(long)Math.Min(total,Math.Floor(pending));pending=w>=total?0:pending-w;return w;}
        var barLoss=Whole(ref barPending,e.Total);var playerLoss=Whole(ref playerPending,p.Total);
        var barDist=Distribute(barUnits,barLoss);var playerDist=Distribute(playerUnits,playerLoss);
        var bar=barUnits.ToDictionary(x=>x.Key,x=>x.Value-barDist.GetValueOrDefault(x.Key));
        var healthy=playerUnits.ToDictionary(x=>x.Key,x=>x.Value-playerDist.GetValueOrDefault(x.Key));
        var w=wounded.ToDictionary(x=>x.Key,x=>x.Value);
        foreach(var (u,c) in playerDist)if(c>0)w[u]=w.GetValueOrDefault(u)+c;
        // Healing: wounded of this battle return to the troop; a barbarian leader revives killed units.
        if(pc is {HealMultiplier:>0})
        {
            var back=Distribute(w.Where(x=>x.Value>0).ToDictionary(x=>x.Key,x=>x.Value),Math.Min((long)Math.Floor(pc.HealMultiplier*toPlayer),w.Values.Sum()));
            foreach(var (u,c) in back){w[u]-=c;healthy[u]=healthy.GetValueOrDefault(u)+c;}
            pc.Healed=back.Values.Sum();st!.P.Healed+=pc.Healed;
        }
        if(ec is {HealMultiplier:>0})
        {
            var killed=barStart.ToDictionary(x=>x.Key,x=>Math.Max(0,x.Value-bar.GetValueOrDefault(x.Key))).Where(x=>x.Value>0).ToDictionary(x=>x.Key,x=>x.Value);
            var back=Distribute(killed,Math.Min((long)Math.Floor(ec.HealMultiplier*toBar),killed.Values.Sum()));
            foreach(var (u,c) in back)bar[u]=bar.GetValueOrDefault(u)+c;
            ec.Healed=back.Values.Sum();st!.E.Healed+=ec.Healed;
        }
        return new(bar,healthy,w,barPending,playerPending,barLoss,playerLoss,st,pc,ec);
    }
    public (double Atk,double Def,double Hp) PlayerStats(int unit,int heroLevel)
    {
        var s=Units.TryGetValue(unit,out var u)?u:throw new InvalidDataException("Unknown unit "+unit);
        return(s.Atk*(1+Settings.HeroLevelAttackBonus*Math.Max(0,heroLevel)),s.Def,s.Hp);
    }
    // PlayerStats with city buffs (only when Settings.CityBuffs): attack x (1 + 3000 + 300<type>), defence x
    // (1 + 4000 + 400<type>), health x (1 + 5000 + 500<type>); unit Type 1-4 = infantry, cavalry, archer, siege
    // (buffcount_BuffCount Infantry_ATK 3001 ... Siege_HP 5004). Multipliers never fall below 0.1.
    public (double Atk,double Def,double Hp) PlayerStats(int unit,int heroLevel,IReadOnlyDictionary<int,double>? buffs)
    {
        var s=PlayerStats(unit,heroLevel);
        if(!Settings.CityBuffs || buffs is null || buffs.Count==0)return s;
        var type=Units[unit].Type;var k=type is >=1 and <=4?type:0;
        double M(int all)=>Math.Max(0.1,1+buffs.GetValueOrDefault(all)+(k>0?buffs.GetValueOrDefault(all+k):0));
        return(s.Atk*M(Rok.Persistence.LocalBuffTypes.TroopsAttack),s.Def*M(Rok.Persistence.LocalBuffTypes.TroopsDefense),s.Hp*M(Rok.Persistence.LocalBuffTypes.TroopsHealth));
    }
    // Own rule local-formation-combat-v1: city buffs (when switched on) plus the formation/war-book bonus of the
    // leading commander. Attributes add to the same multipliers as the city buffs; normal damage (10006) raises the
    // attack, damage taken (10103) raises the effective health (incoming damage x (1 - value)). Without a bonus the
    // result is exactly PlayerStats(unit, heroLevel, buffs).
    public (double Atk,double Def,double Hp) PlayerStats(int unit,int heroLevel,IReadOnlyDictionary<int,double>? buffs,LocalFormationBonus? formation)
    {
        if(formation is null || formation.IsEmpty)return PlayerStats(unit,heroLevel,buffs);
        var s=PlayerStats(unit,heroLevel);
        var type=Units[unit].Type;var k=type is >=1 and <=4?type:0;
        double City(int all)=>Settings.CityBuffs && buffs is not null?buffs.GetValueOrDefault(all)+(k>0?buffs.GetValueOrDefault(all+k):0):0;
        double Own(int all)=>formation.Attributes.GetValueOrDefault(all)+(k>0?formation.Attributes.GetValueOrDefault(all+k):0);
        double M(int all)=>Math.Max(0.1,1+City(all)+Own(all));
        return(s.Atk*M(Rok.Persistence.LocalBuffTypes.TroopsAttack)*(1+formation.DamageDealt),s.Def*M(Rok.Persistence.LocalBuffTypes.TroopsDefense),
            s.Hp*M(Rok.Persistence.LocalBuffTypes.TroopsHealth)/Math.Max(0.1,1-formation.DamageTaken));
    }
    // City buffs of a character for one battle tick batch (empty when switched off or without LocalBuffs).
    public IReadOnlyDictionary<int,double> CombatBuffs(Npgsql.NpgsqlConnection db,Npgsql.NpgsqlTransaction? tx,long character)
        =>Settings.CityBuffs && character>0 && Rok.Persistence.LocalBuffs.Current is { } b?b.GetAll(db,tx,character):new Dictionary<int,double>();
    public static (double Atk,double Def,double Hp) EnemyStats(LocalBarbarianRow row,int unit)
    {
        var e=row.Units.First(u=>u.UnitId==unit);return(e.Atk,e.Def,e.Hp);
    }
    public long Power(IReadOnlyDictionary<int,long> units)=>units.Sum(p=>(Units.TryGetValue(p.Key,out var u)?u.Power:0)*p.Value);

    // ---------------------------------------------------------------- rewards
    // KillReward as gacha box (box_Box_gacha -> box_Gacha_content, weighted by Odds,
    // ValueMin..ValueMax draws); without a box: DisplayPicks distinct entries of the
    // Display list (rewards_Rewards). Deterministic per battle (seed).
    public LocalLoot[] KillLoot(LocalBarbarianRow row,long seed,Func<LocalLoot,bool> admitted)
    {
        var rng=new SplitMix(unchecked((ulong)seed*0x9E3779B97F4A7C15UL+(ulong)row.Id));
        var loot=new List<LocalLoot>();
        if(Boxes.TryGetValue(row.KillReward,out var box) && box.Content.Any(c=>c.Odds>0))
        {
            var draws=box.ValueMin+(int)(rng.Next()%(ulong)(box.ValueMax-box.ValueMin+1));
            var pool=box.Content.Where(c=>c.Odds>0).ToArray();var total=pool.Sum(c=>(long)c.Odds);
            for(var i=0;i<draws;i++)
            {
                var roll=(long)(rng.Next()%(ulong)total);
                foreach(var c in pool){if(roll<c.Odds){loot.Add(new(c.Type,c.ItemId,c.Count));break;}roll-=c.Odds;}
            }
        }
        else if(DisplayRewards.TryGetValue(row.Display,out var list) && list.Length>0)
        {
            var pool=list.ToList();
            for(var i=0;i<Settings.DisplayPicks && pool.Count>0;i++){var at=(int)(rng.Next()%(ulong)pool.Count);loot.Add(pool[at]);pool.RemoveAt(at);}
        }
        return loot.Where(admitted).GroupBy(l=>(l.Type,l.SubType)).Select(g=>new LocalLoot(g.Key.Type,g.Key.SubType,g.Sum(l=>l.Value)))
            .OrderBy(l=>l.Type).ThenBy(l=>l.SubType).ToArray();
    }
    private sealed class SplitMix(ulong state)
    {
        private ulong _s=state;
        public ulong Next(){var z=_s+=0x9E3779B97F4A7C15UL;z=(z^(z>>30))*0xBF58476D1CE4E5B9UL;z=(z^(z>>27))*0x94D049BB133111EBUL;return z^(z>>31);}
    }
    public static string Key(long id)=>id.ToString(CultureInfo.InvariantCulture);
}
