using System.Text.Json;

// Own rule local-expedition-v1 (docs/local-rules/expedition.md): Expedition / campaign stages of the original
// ScenarioHandler/ScenarioMgr on the shared instance maps (local-instances-v1). Original terms: scenario_Scenario
// (Schema 0 stages), scenario_Troops -> pve_troops_EnemyTroops -> pve_troops_Troops (enemies), training_Training
// (unit stats), hero_Hero (enemy commanders), rewards_Rewards (FirstKillReward, Reward1..3), gdconst_const
// (SCENARIO_UNLOCK, Scenario_Shop_Refresh_Times, Scenario_Shop_Refresh_Cost_1). The battle itself is an own
// auto-resolve rule (the original server simulation is unknown): see Battle().
public sealed record LocalExpeditionShopItem(int Id,int ItemId,long Count,long Price,int DailyLimit);
public sealed record LocalExpeditionSettings(string Revision,int ResultDelaySeconds,double DamagePerSqrtUnit,double HeroLevelBonus,
    long MinimumPool,int MinimumPoolUnit,int ShopSlots,LocalExpeditionShopItem[] Shop,bool BattleMenu,LocalExpeditionShopItem[] TopShop)
{
    public const int TopSlots=3,TopIdBase=100;
    public static LocalExpeditionSettings? Load(string? path)
    {
        if(string.IsNullOrWhiteSpace(path))return null;
        using var doc=JsonDocument.Parse(File.ReadAllBytes(path));
        return Parse(doc.RootElement);
    }
    public static LocalExpeditionSettings? Parse(JsonElement root)
    {
        if(!root.TryGetProperty("expedition",out var e) || !e.GetProperty("enabled").GetBoolean())return null;
        var revision=e.GetProperty("revision").GetString()??"";
        if(!revision.StartsWith("local-expedition-",StringComparison.Ordinal))throw new InvalidDataException("expedition.revision must start with local-expedition-");
        var delay=e.GetProperty("resultDelaySeconds").GetInt32();
        if(delay is <1 or >120)throw new InvalidDataException("expedition.resultDelaySeconds out of range");
        var factor=e.GetProperty("damagePerSqrtUnit").GetDouble();
        if(!(factor>0 && factor<100))throw new InvalidDataException("expedition.damagePerSqrtUnit out of range");
        var heroBonus=e.TryGetProperty("heroLevelBonus",out var hb)?hb.GetDouble():0;
        if(heroBonus is <0 or >0.1)throw new InvalidDataException("expedition.heroLevelBonus out of range");
        var pool=e.TryGetProperty("minimumPool",out var mp)?mp.GetInt64():0;
        var poolUnit=e.TryGetProperty("minimumPoolUnit",out var mu)?mu.GetInt32():1;
        if(pool is <0 or >10_000_000 || poolUnit<=0)throw new InvalidDataException("expedition.minimumPool out of range");
        var shop=e.GetProperty("shop");
        var slots=shop.GetProperty("slots").GetInt32();
        var items=shop.GetProperty("items").EnumerateArray().Select((x,i)=>new LocalExpeditionShopItem(i+1,x.GetProperty("itemId").GetInt32(),
            x.GetProperty("count").GetInt64(),x.GetProperty("price").GetInt64(),x.GetProperty("dailyLimit").GetInt32())).ToArray();
        // Featured slots 1..3 (UIObjectScenarioShopMainPage.RefershTopItem asserts HeroHandler.Piece2Hero(itemId) for the first
        // three ShopItemInfos): commander sculptures only, ids 101.. (own rule; validated against hero_Piece in FromTables).
        var top=shop.GetProperty("topItems").EnumerateArray().Select((x,i)=>new LocalExpeditionShopItem(TopIdBase+i+1,x.GetProperty("itemId").GetInt32(),
            x.GetProperty("count").GetInt64(),x.GetProperty("price").GetInt64(),x.GetProperty("dailyLimit").GetInt32())).ToArray();
        if(slots is <1 or >30 || items.Length==0 || items.Any(i=>i.Count<=0 || i.Price<=0 || i.DailyLimit<0) ||
           top.Length<TopSlots || top.Any(i=>i.Count<=0 || i.Price<=0 || i.DailyLimit<0))
            throw new InvalidDataException("expedition.shop invalid (topItems needs at least 3 sculptures)");
        return new(revision,delay,factor,heroBonus,pool,poolUnit,Math.Min(slots,items.Length),items,
            !e.TryGetProperty("battleMenu",out var bm) || bm.GetBoolean(),top);
    }
}

public sealed record LocalExpeditionUnit(int UnitId,int Tier,double Atk,double Def,double Hp);
public sealed record LocalExpeditionEnemy(int Index,int ScenarioTroop,int Wave,int HeroId,int HeroStar,int HeroLevel,IReadOnlyDictionary<int,long> Units)
{
    public long Total=>Units.Values.Sum();
}
public sealed record LocalExpeditionStage(int Id,string Map,int StageNo,int Chapter,int StageType,int PreStage,int UnlockLv,int TroopsLimit,int GameTime,
    int Cond2,int Param2,int Cond3,int Param3,LocalLoot[] FirstKill,LocalLoot[] StarReward,LocalExpeditionEnemy[] Enemies,int BossIndex);
// Battle result of the own auto-resolve rule.
public sealed record LocalExpeditionBattle(bool Win,int Seconds,long PlayerStart,long PlayerLost,long EnemyStart,long EnemyLost,int[] FinishedStars,
    IReadOnlyDictionary<int,long> PlayerLosses);

public sealed class LocalExpeditionRules
{
    public const int Emblem=7; // const_pb ResType Emblem (Expedition medals), rewards_Rewards Type 1 SubType 7
    public LocalExpeditionSettings Settings {get;}
    public IReadOnlyDictionary<int,LocalExpeditionStage> Stages {get;}
    public IReadOnlyDictionary<int,LocalExpeditionUnit> Units {get;}
    public IReadOnlySet<int> Items {get;}
    public int UnlockHall {get;}
    public int ShopRefreshMax {get;}
    public long ShopRefreshCost {get;}
    public string Revision=>Settings.Revision;

    private LocalExpeditionRules(LocalExpeditionSettings settings,Dictionary<int,LocalExpeditionStage> stages,Dictionary<int,LocalExpeditionUnit> units,
        HashSet<int> items,int unlockHall,int refreshMax,long refreshCost)
    {Settings=settings;Stages=stages;Units=units;Items=items;UnlockHall=unlockHall;ShopRefreshMax=refreshMax;ShopRefreshCost=refreshCost;}

    // Supported stage types (const_pb ScenarioMode): BattleInTheWild 1, Defeat 2, Occupy 3, Defend 4. Guide 5 (tutorial
    // stages), BadNorth 6 and Rift 7 are not offered (own rule; they need client-side simulations not covered here).
    public static bool Supported(int stageType)=>stageType is >=1 and <=4;

    public static LocalExpeditionRules FromTables(Func<string,Dictionary<string,JsonElement>[]> table,LocalExpeditionSettings settings)
    {
        static int I(Dictionary<string,JsonElement> r,string k)=>r.TryGetValue(k,out var v) && v.ValueKind==JsonValueKind.Number?(int)v.GetDouble():0;
        static double D(Dictionary<string,JsonElement> r,string k)=>r.TryGetValue(k,out var v) && v.ValueKind==JsonValueKind.Number?v.GetDouble():0;
        static string S(Dictionary<string,JsonElement> r,string k)=>r.TryGetValue(k,out var v) && v.ValueKind==JsonValueKind.String?v.GetString()??"":"";
        static bool Zero(Dictionary<string,JsonElement> r)=>!r.TryGetValue("Schema",out var s) || s.ValueKind!=JsonValueKind.Number || s.GetDouble()==0;
        var units=new Dictionary<int,LocalExpeditionUnit>();
        foreach(var r in table("training_Training").Where(Zero))
            units.TryAdd(I(r,"Id"),new(I(r,"Id"),Math.Max(1,I(r,"Tier")),D(r,"Atk"),D(r,"Def"),D(r,"Hp")));
        if(!units.TryGetValue(1,out var t1) || t1.Atk<=0 || t1.Def<=0 || t1.Hp<=0)throw new InvalidDataException("Original T1 unit stats missing");
        var items=table("items_items").Select(r=>I(r,"ID")).Where(id=>id>0).ToHashSet();
        foreach(var s in settings.Shop.Concat(settings.TopShop))if(!items.Contains(s.ItemId))throw new InvalidDataException("expedition.shop item not in items_items: "+s.ItemId);
        var heroIds=table("hero_Hero").Select(r=>I(r,"HeroID")).Where(h=>h>0).ToHashSet();
        // RefershTopItem also reads HeroHandler.GetHeroConfig(Piece2Hero(itemId)).Rare: the sculpture's commander must exist.
        var pieces=table("hero_Piece").Where(r=>I(r,"HeroID")>0 && heroIds.Contains(I(r,"HeroID"))).Select(r=>I(r,"ID")).ToHashSet();
        foreach(var s in settings.TopShop)if(!pieces.Contains(s.ItemId))throw new InvalidDataException("expedition.shop.topItems must be commander sculptures (hero_Piece): "+s.ItemId);
        foreach(var s in settings.Shop)if(pieces.Contains(s.ItemId))throw new InvalidDataException("expedition.shop.items must not hold sculptures (they belong to topItems): "+s.ItemId);
        var rewards=table("rewards_Rewards").GroupBy(r=>I(r,"ID")).ToDictionary(g=>g.Key,
            g=>g.OrderBy(r=>I(r,"DefaultSortIndex")).Select(r=>new LocalLoot(I(r,"Type"),I(r,"SubType"),(long)D(r,"Value"))).ToArray());
        LocalLoot[] Rewards(int id)=>id>0 && rewards.TryGetValue(id,out var l)?l:[];
        var heroRows=table("hero_Hero").GroupBy(r=>I(r,"ID")).ToDictionary(g=>g.Key,g=>(HeroId:I(g.First(),"HeroID"),Star:Math.Max(1,I(g.First(),"Star"))));
        var troops=table("pve_troops_Troops").GroupBy(r=>I(r,"ID")).ToDictionary(g=>g.Key,g=>g.ToArray());
        var enemy=table("pve_troops_EnemyTroops").Where(r=>S(r,"ZoneX") is "all" or "").GroupBy(r=>I(r,"EnemyTroops")).ToDictionary(g=>g.Key,g=>g.First());
        var scenarioTroops=table("scenario_Troops").GroupBy(r=>I(r,"ID")).ToDictionary(g=>g.Key,g=>g.First());
        LocalExpeditionEnemy? Enemy(int index,int scenarioTroop)
        {
            if(!scenarioTroops.TryGetValue(scenarioTroop,out var st) || !enemy.TryGetValue(I(st,"EnemyTroops"),out var e) ||
               !troops.TryGetValue(I(e,"Troops"),out var rows) || !heroRows.TryGetValue(I(e,"Hero1ID"),out var hero))return null;
            var u=new Dictionary<int,long>();
            foreach(var t in rows)
            {
                var unit=I(t,"TroopType");var n=(long)D(t,"TroopNum");
                if(n>0 && units.ContainsKey(unit))u[unit]=u.GetValueOrDefault(unit)+n;
            }
            return u.Count==0?null:new(index,scenarioTroop,Math.Max(1,I(st,"Type")),hero.HeroId,hero.Star,Math.Max(1,I(e,"Hero1Level")),u);
        }
        var stages=new Dictionary<int,LocalExpeditionStage>();
        foreach(var r in table("scenario_Scenario").Where(Zero))
        {
            var type=I(r,"StageType");
            if(!Supported(type) || I(r,"Rule") is not (0 or 1))continue;
            var enemies=new List<LocalExpeditionEnemy>();
            for(var n=1;n<=10;n++)
                if(I(r,"Troops"+n) is var id and >0 && Enemy(enemies.Count+1,id) is { } en)enemies.Add(en);
            var bossIndex=0;
            if(I(r,"BossTarget") is var boss and >0 && Enemy(enemies.Count+1,boss) is { } b){enemies.Add(b);bossIndex=b.Index;}
            if(enemies.Count==0)continue; // stages without readable enemies are not offered
            var star=Rewards(I(r,"Reward1")).Concat(Rewards(I(r,"Reward2"))).Concat(Rewards(I(r,"Reward3"))).ToArray();
            stages[I(r,"ID")]=new(I(r,"ID"),S(r,"Map"),I(r,"Stage"),I(r,"Chapter"),type,I(r,"PreStage"),I(r,"UnlockLv"),Math.Clamp(I(r,"TroopsLimit"),1,5),
                Math.Max(30,I(r,"GameTime")),I(r,"Cond2"),I(r,"Param2"),I(r,"Cond3"),I(r,"Param3"),Rewards(I(r,"FirstKillReward")),star,enemies.ToArray(),bossIndex);
        }
        if(!stages.ContainsKey(1))throw new InvalidDataException("Original expedition stage 1 missing");
        var consts=table("gdconst_const").Where(r=>S(r,"ZoneX") is "all" or "").GroupBy(r=>S(r,"Key")).ToDictionary(g=>g.Key,g=>D(g.First(),"Value"));
        return new(settings,stages,units,items,(int)consts.GetValueOrDefault("SCENARIO_UNLOCK",5),
            (int)consts.GetValueOrDefault("Scenario_Shop_Refresh_Times",5),(long)consts.GetValueOrDefault("Scenario_Shop_Refresh_Cost_1",100));
    }

    // Spawn layout (own rule, instances.md): the client's own Rift positions (scenario_raft_Position 1-5 player rows,
    // 11-15 enemy rows) around the scenario camera default (455,446); more enemies continue the enemy pattern.
    public static readonly (double X,double Y)[] PlayerSpawns=[(449.79,450.02),(452.85,444.74),(456.0,439.4),(445.51,444.08),(448.73,438.46)];
    public static readonly (double X,double Y)[] EnemySpawns=[(456.32,453.75),(459.39,448.47),(462.62,443.23),(463.7,454.61),(467.11,448.68),
        (466.8,442.9),(460.4,457.3),(470.0,451.0),(469.5,445.1),(464.9,459.0),(472.6,447.5)];
    public static (double X,double Y) InitPos=>(455,446);

    // Own auto-resolve rule local-expedition-v1: one-second ticks up to GameTime; per tick each side loses
    // DamagePerSqrtUnit * sqrt(N_attacker) * (avgAtk_attacker / avgDef_defender) * (100 / avgHp_defender) units (the formula family
    // of local-combat-v1), the player side multiplied by (1 + HeroLevelBonus * primary commander level), the enemy side by
    // (1 + HeroLevelBonus * enemy commander level). Waves count as present from the start. Win = enemy destroyed in time.
    public LocalExpeditionBattle Battle(LocalExpeditionStage stage,IReadOnlyDictionary<int,long> player,int playerHeroLevel,bool allHeroesSurvive=true)
    {
        var p=player.Where(x=>x.Value>0 && Units.ContainsKey(x.Key)).ToDictionary(x=>x.Key,x=>(double)x.Value);
        var e=new Dictionary<int,double>();
        foreach(var en in stage.Enemies)foreach(var (u,c) in en.Units)e[u]=e.GetValueOrDefault(u)+c;
        var p0=p.Values.Sum();var e0=e.Values.Sum();
        var enemyLevel=stage.Enemies.Length==0?1:stage.Enemies.Max(x=>x.HeroLevel);
        var pf=1+Settings.HeroLevelBonus*Math.Max(0,playerHeroLevel);var ef=1+Settings.HeroLevelBonus*enemyLevel;
        (double Atk,double Def,double Hp) Avg(Dictionary<int,double> side)
        {
            var n=side.Values.Sum();if(n<=0)return(0,1,1);
            double a=0,d=0,h=0;foreach(var (u,c) in side){var s=Units[u];a+=c*s.Atk;d+=c*s.Def;h+=c*s.Hp;}
            return(a/n,Math.Max(1e-9,d/n),Math.Max(1e-9,h/n));
        }
        static void Take(Dictionary<int,double> side,double loss)
        {
            var n=side.Values.Sum();if(n<=0)return;loss=Math.Min(loss,n);
            foreach(var k in side.Keys.ToArray())side[k]=Math.Max(0,side[k]-loss*side[k]/n);
        }
        var seconds=0;
        while(seconds<stage.GameTime && p.Values.Sum()>=0.5 && e.Values.Sum()>=0.5)
        {
            seconds++;
            var np=p.Values.Sum();var ne=e.Values.Sum();var ap=Avg(p);var ae=Avg(e);
            var toEnemy=pf*Settings.DamagePerSqrtUnit*Math.Sqrt(np)*(ap.Atk/ae.Def)*(100/ae.Hp);
            var toPlayer=ef*Settings.DamagePerSqrtUnit*Math.Sqrt(ne)*(ae.Atk/ap.Def)*(100/ap.Hp);
            Take(e,toEnemy);Take(p,toPlayer);
        }
        var pLeft=(long)Math.Round(p.Values.Sum());var eLeft=(long)Math.Round(e.Values.Sum());
        var win=eLeft==0 && pLeft>0;
        var lost=(long)p0-pLeft;
        var losses=player.Where(x=>x.Value>0 && p.ContainsKey(x.Key)).ToDictionary(x=>x.Key,x=>Math.Max(0,x.Value-(long)Math.Round(p[x.Key])));
        var stars=new List<int>();
        if(win)
        {
            stars.Add(1);
            var dead=p0<=0?100:100.0*lost/p0;
            bool Met(int cond,int param)=>cond switch
            {
                1=>seconds<=param,                   // pass within Param seconds
                2=>dead<=param,                      // losses (dead %) at most Param
                3=>allHeroesSurvive && pLeft>0,      // all commanders survive (own: troop side survives)
                _=>true                              // rally / city / warehouse conditions: met on victory (own rule)
            };
            if(stage.Cond2>0 && Met(stage.Cond2,stage.Param2))stars.Add(2);
            if(stage.Cond3>0 && Met(stage.Cond3,stage.Param3))stars.Add(3);
        }
        return new(win,Math.Max(1,seconds),(long)p0,lost,(long)e0,(long)e0-eLeft,stars.ToArray(),losses);
    }

    // Daily shop offer (own rule): ShopSlots items of the configured pool, rotated by day and refresh count.
    public IReadOnlyList<LocalExpeditionShopItem> ShopOffer(int day,int refresh)
    {
        var pool=Settings.Shop;var n=pool.Length;var start=(int)(((long)day*7+refresh*3)%n);
        var top=Settings.TopShop;var m=top.Length;var topStart=(int)(((long)day+refresh)%m);
        // Order matters: the client treats ShopItemInfos 1..3 as the featured sculptures (top bar), the rest as normal goods.
        return Enumerable.Range(0,LocalExpeditionSettings.TopSlots).Select(i=>top[(topStart+i)%m])
            .Concat(Enumerable.Range(0,Settings.ShopSlots).Select(i=>pool[(start+i)%n])).ToArray();
    }
}
