using System.Globalization;
using System.Text.Json;

// Own rules local-pvp-v1 (docs/local-rules/pvp.md): attacks on cities, marches and
// gatherers, garrison (reinforcement), rally, city wall and peace shields. Section
// "pvp" of config/local-game-rules.json; needs "combat" (local-combat-v1), "marches"
// and the shared world map. Absent or enabled=false: foreign castles, marches and
// occupied fields stay refused (237) exactly as before. Original values have
// precedence; 0 in the configuration means "original value".
public sealed record LocalPvpSettings(string Revision,
    bool AttackCastles,bool AttackMarches,bool AttackGatherers,double AttackDistance,double EngageRadius,int MaxChase,bool BreakOwnShield,
    int MaxTicks,double DamageFactor,double AttackerDeadShare,double DefenderDeadShare,bool CityCommanderBonus,double AttackerCityDeadShare,
    bool PlunderEnabled,bool StorageProtection,double PlunderShare,
    bool WallEnabled,double WallHit,string BurnOn,long BurnMs,double BurnDown,long WallIntervalMs,double RepairUp,int RepairCooldownSeconds,int ExtinguishGems,
    bool ShieldEnabled,int[] ShieldItems,
    bool ReinforceEnabled,long CapacityWithoutCenter,
    bool RallyEnabled,long[] PrepareMs,double PrepareFactor,bool RequireCastleBuilding,long CapacityWithoutCastle,long MaxWaitMs,
    bool FortsEnabled,int FortsPerCastle,int FortsGlobal,int FortMaxLevel,double FortRadius,
    bool ReportMail,bool WarfeverEnabled,double WarfeverAtk,int WarfeverBuffId,
    // feature/garrison: garrison leaves with its owner's alliance; explicit test aid "test raid" (barbarian raid on a reinforced city).
    bool GarrisonFollowsAlliance=true,bool TestRaidEnabled=false,long TestRaidDelayMs=60000,int TestRaidLevel=1,
    // feature/garrison: alliance resource help through the trading post (local-transport-v1).
    bool TransportEnabled=true,bool TransportRequireTargetMarket=true,long TransportLimit=0,double TransportSpeed=1.0,
    // local-pvp-v2 (feature/pvp-details, docs/local-rules/pvp.md "local-pvp-v2"): sub-section pvp.details; null = v1 behaviour unchanged.
    LocalPvpDetailsSettings? Details=null)
{
    public const string Prefix="local-pvp-";
    public static LocalPvpSettings? Current {get;}=Load(Environment.GetEnvironmentVariable("ROK_LOCAL_GAME_RULES"));
    public static LocalPvpSettings? Load(string? path)
    {
        if(string.IsNullOrWhiteSpace(path))return null;
        using var doc=JsonDocument.Parse(File.ReadAllBytes(path));
        return Parse(doc.RootElement);
    }
    public static LocalPvpSettings? Parse(JsonElement root)
    {
        if(!root.TryGetProperty("pvp",out var p) || !p.GetProperty("enabled").GetBoolean())return null;
        var revision=p.GetProperty("revision").GetString()??"";
        if(!revision.StartsWith(Prefix,StringComparison.Ordinal))throw new InvalidDataException("PvP rule revision must start with "+Prefix);
        static T Get<T>(JsonElement s,string name,T fallback,Func<JsonElement,T> read)=>s.ValueKind==JsonValueKind.Object && s.TryGetProperty(name,out var v)?read(v):fallback;
        JsonElement Part(JsonElement s,string name)=>s.ValueKind==JsonValueKind.Object && s.TryGetProperty(name,out var x)?x:default;
        var a=Part(p,"attack");var b=Part(p,"battle");var pl=Part(p,"plunder");var w=Part(p,"wall");var sh=Part(p,"shield");
        var re=Part(p,"reinforce");var ra=Part(p,"rally");var fo=Part(ra,"forts");var rp=Part(p,"report");var wf=Part(p,"warfever");
        var raid=Part(re,"testRaid");var tr=Part(p,"transport");
        var s=new LocalPvpSettings(revision,
            Get(a,"castles",true,v=>v.GetBoolean()),Get(a,"marches",true,v=>v.GetBoolean()),Get(a,"gatherers",true,v=>v.GetBoolean()),
            Get(a,"attackDistance",6d,v=>v.GetDouble()),Get(a,"engageRadius",30d,v=>v.GetDouble()),Get(a,"maxChase",3,v=>v.GetInt32()),
            Get(a,"breakOwnShield",true,v=>v.GetBoolean()),
            Get(b,"maxTicks",600,v=>v.GetInt32()),Get(b,"damageFactor",1d,v=>v.GetDouble()),
            Get(b,"attackerDeadShare",0d,v=>v.GetDouble()),Get(b,"defenderDeadShare",0d,v=>v.GetDouble()),Get(b,"cityCommanderBonus",true,v=>v.GetBoolean()),Get(b,"attackerCityDeadShare",1d,v=>v.GetDouble()),
            Get(pl,"enabled",true,v=>v.GetBoolean()),Get(pl,"storageProtection",true,v=>v.GetBoolean()),Get(pl,"shareOfUnprotected",1d,v=>v.GetDouble()),
            Get(w,"enabled",true,v=>v.GetBoolean()),Get(w,"hitOnDefeat",0d,v=>v.GetDouble()),Get(w,"burnOn",(string)"win",v=>v.GetString()??"win"),
            Get(w,"burnMs",0L,v=>v.GetInt64()),Get(w,"burnDownPerInterval",0d,v=>v.GetDouble()),Get(w,"intervalMs",0L,v=>v.GetInt64()),
            Get(w,"repairUp",0d,v=>v.GetDouble()),Get(w,"repairCooldownSeconds",1800,v=>v.GetInt32()),Get(w,"extinguishGems",50,v=>v.GetInt32()),
            Get(sh,"enabled",true,v=>v.GetBoolean()),Get(sh,"items",Array.Empty<int>(),v=>v.EnumerateArray().Select(e=>e.GetInt32()).ToArray()),
            Get(re,"enabled",true,v=>v.GetBoolean()),Get(re,"capacityWithoutCenter",0L,v=>v.GetInt64()),
            Get(ra,"enabled",true,v=>v.GetBoolean()),Get(ra,"prepareMs",new long[]{300000,600000,1800000,28800000},v=>v.EnumerateArray().Select(e=>e.GetInt64()).ToArray()),
            Get(ra,"prepareFactor",1d,v=>v.GetDouble()),Get(ra,"requireCastleBuilding",true,v=>v.GetBoolean()),Get(ra,"capacityWithoutCastle",0L,v=>v.GetInt64()),
            Get(ra,"maxWaitMs",300000L,v=>v.GetInt64()),
            Get(fo,"enabled",true,v=>v.GetBoolean()),Get(fo,"perCastle",1,v=>v.GetInt32()),Get(fo,"globalCount",30,v=>v.GetInt32()),
            Get(fo,"maxLevel",5,v=>v.GetInt32()),Get(fo,"castleRadius",900d,v=>v.GetDouble()),
            Get(rp,"mail",true,v=>v.GetBoolean()),
            Get(wf,"enabled",true,v=>v.GetBoolean()),Get(wf,"attackBonus",0.03,v=>v.GetDouble()),Get(wf,"buffId",3000,v=>v.GetInt32()),
            Get(re,"followsAlliance",true,v=>v.GetBoolean()),Get(raid,"enabled",false,v=>v.GetBoolean()),Get(raid,"delayMs",60000L,v=>v.GetInt64()),Get(raid,"level",1,v=>v.GetInt32()),
            Get(tr,"enabled",true,v=>v.GetBoolean()),Get(tr,"requireTargetMarket",true,v=>v.GetBoolean()),Get(tr,"dailyLimit",0L,v=>v.GetInt64()),Get(tr,"speed",1.0,v=>v.GetDouble()));
        static bool F(double v)=>double.IsFinite(v);
        if(!F(s.AttackDistance) || s.AttackDistance is <0 or >60 || !F(s.EngageRadius) || s.EngageRadius is <1 or >600 || s.MaxChase is <0 or >20 ||
           s.MaxTicks is <1 or >36000 || !F(s.DamageFactor) || s.DamageFactor<=0 || !F(s.AttackerDeadShare) || s.AttackerDeadShare is <0 or >1 ||
           !F(s.DefenderDeadShare) || s.DefenderDeadShare is <0 or >1 || !F(s.AttackerCityDeadShare) || s.AttackerCityDeadShare is <0 or >1 ||
           !F(s.WarfeverAtk) || s.WarfeverAtk is <0 or >1 || s.WarfeverBuffId<=0 || !F(s.PlunderShare) || s.PlunderShare is <0 or >1 ||
           !F(s.WallHit) || s.WallHit<0 || s.BurnOn is not ("win" or "any" or "never") || s.BurnMs<0 || !F(s.BurnDown) || s.BurnDown<0 || s.WallIntervalMs<0 ||
           !F(s.RepairUp) || s.RepairUp<0 || s.RepairCooldownSeconds is <0 or >86400 || s.ExtinguishGems is <0 or >100000 ||
           s.CapacityWithoutCenter<0 || s.PrepareMs.Length==0 || s.PrepareMs.Any(v=>v is <1000 or >86_400_000) || !F(s.PrepareFactor) || s.PrepareFactor is <=0 or >1 ||
           s.CapacityWithoutCastle<0 || s.MaxWaitMs is <0 or >86_400_000 || s.TestRaidDelayMs is <0 or >86_400_000 || s.TestRaidLevel is <1 or >40 || s.TransportLimit<0 ||
           !F(s.TransportSpeed) || s.TransportSpeed is <=0 or >100 || s.FortsPerCastle is <0 or >20 || s.FortsGlobal is <0 or >5000 || s.FortMaxLevel is <1 or >40 || !F(s.FortRadius) || s.FortRadius is <60 or >3600)
            throw new InvalidDataException("Invalid local PvP rules");
        return s with{Details=LocalPvpDetailsSettings.Parse(Part(p,"details"))};
    }
}

// Own rules local-pvp-v2 (feature/pvp-details): newbie shield, daily plunder limit, war alerts (own city and alliance),
// relocation of a city whose wall reaches 0, "stay after battle", kill points / kill statistics, rallies on foreign alliance
// buildings and answers for the aggressive-rally requests. Section pvp.details {enabled, revision "local-pvp-v2", ...};
// absent or enabled=false: every local-pvp-v1 rule stays exactly as before. 0 means "original value" where one exists.
public sealed record LocalPvpDetailsSettings(string Revision,
    bool NewbieEnabled,long NewbieSeconds,int NewbieMaxHall,bool NewbieBreaksOnAttack,
    bool PlunderLimitEnabled,long PlunderDailyLimit,
    bool AlertsEnabled,bool AlertScouts,bool AlertRallies,bool AlertAlliance,
    bool RelocateEnabled,
    bool StayEnabled,
    bool KillStatsEnabled,double[] KillScorePerTier,bool KillJournal,
    bool BuildingRallyEnabled,
    bool AggressiveRallyAnswers)
{
    public const string Prefix="local-pvp-v";
    public static LocalPvpDetailsSettings? Parse(JsonElement d)
    {
        if(d.ValueKind!=JsonValueKind.Object || !d.TryGetProperty("enabled",out var on) || !on.GetBoolean())return null;
        var revision=d.GetProperty("revision").GetString()??"";
        if(revision!="local-pvp-v2")throw new InvalidDataException("pvp.details revision must be local-pvp-v2");
        static T Get<T>(JsonElement s,string name,T fallback,Func<JsonElement,T> read)=>s.ValueKind==JsonValueKind.Object && s.TryGetProperty(name,out var v)?read(v):fallback;
        JsonElement Part(string name)=>d.TryGetProperty(name,out var x)?x:default;
        var nb=Part("newbieShield");var pl=Part("plunderLimit");var al=Part("alerts");var rl=Part("relocation");var st=Part("stayAfterBattle");
        var ks=Part("killStats");var br=Part("buildingRally");var ar=Part("aggressiveRally");
        var s=new LocalPvpDetailsSettings(revision,
            Get(nb,"enabled",true,v=>v.GetBoolean()),Get(nb,"seconds",0L,v=>v.GetInt64()),Get(nb,"maxHallLevel",10,v=>v.GetInt32()),Get(nb,"breaksOnAttack",true,v=>v.GetBoolean()),
            Get(pl,"enabled",true,v=>v.GetBoolean()),Get(pl,"daily",0L,v=>v.GetInt64()),
            Get(al,"enabled",true,v=>v.GetBoolean()),Get(al,"scouts",true,v=>v.GetBoolean()),Get(al,"rallies",true,v=>v.GetBoolean()),Get(al,"alliance",true,v=>v.GetBoolean()),
            Get(rl,"enabled",true,v=>v.GetBoolean()),
            Get(st,"enabled",true,v=>v.GetBoolean()),
            Get(ks,"enabled",true,v=>v.GetBoolean()),Get(ks,"perTier",new[]{0.2,2,4,10,20},v=>v.EnumerateArray().Select(e=>e.GetDouble()).ToArray()),Get(ks,"journal",true,v=>v.GetBoolean()),
            Get(br,"enabled",true,v=>v.GetBoolean()),
            Get(ar,"answers",true,v=>v.GetBoolean()));
        if(s.NewbieSeconds is <0 or >31_536_000 || s.NewbieMaxHall is <1 or >40 || s.PlunderDailyLimit<0 ||
           s.KillScorePerTier.Length!=5 || s.KillScorePerTier.Any(v=>!double.IsFinite(v) || v<0 || v>1000))
            throw new InvalidDataException("Invalid local-pvp-v2 rules");
        return s;
    }
}

public sealed record LocalShieldItem(int ItemId,long Seconds);
public sealed record LocalMarketRow(int Level,double Tax,double Speed,long Capacity);
public sealed record LocalWarfeverRow(int LevelStart,int LevelEnd,long Seconds);
public sealed record LocalFortRow(int Id,int Level,int CostAp,long KillExp,int Display,int DisappearSeconds,float Radius,bool Recover,
    int HeroId,int HeroStar,int HeroLevel,int ReportShowType,int StatShowType,LocalEnemyUnit[] Units);

// Original terms (schema 0 where present): buildingfunction_citywall.ArmyCnt (own reading:
// wall durability), buildingfunction_storage FoodCnt/WoodCnt/StoneCnt/CoinCnt (protected
// amounts, as the client's AnyResourceOutOfProtect), buildingfunction_alliancecenter.DefCapacity
// (reinforcement capacity), buildingfunction_castle.AtkCapacity (rally capacity),
// gdconst Castle_Durability_* / Castle_Burning_LastTime, items_items OpType 8 (shields),
// barbarian_Barbarian Type 2 (forts) with pve_troops_*.
public sealed class LocalPvpRules
{
    public const int BuildingStorage=15,BuildingAllianceCenter=16,BuildingCastle=17,BuildingMarket=19,ShieldOpType=8,NpcBarFort=2;
    public LocalPvpSettings Settings {get;}
    public IReadOnlyDictionary<int,double> WallDurability {get;}
    public IReadOnlyDictionary<int,long[]> StorageProtection {get;} // level -> [food,wood,stone,gold]
    public IReadOnlyDictionary<int,long> ReinforceCapacity {get;}
    public IReadOnlyDictionary<int,long> RallyCapacity {get;}
    public IReadOnlyDictionary<int,LocalShieldItem> ShieldItems {get;}
    public IReadOnlyDictionary<int,LocalFortRow> Forts {get;} // by level
    public IReadOnlyList<LocalWarfeverRow> Warfever {get;} // quickitems_Warfever
    // local-fort-v1: rewards_Rewards lists named by the fort rows' Display (e.g. 30501), ordered by DefaultSortIndex.
    public IReadOnlyDictionary<int,LocalLoot[]> FortDisplay {get;private init;}=new Dictionary<int,LocalLoot[]>();
    public double WallHit {get;}
    public long BurnMs {get;}
    public double BurnDown {get;}
    public long WallIntervalMs {get;}
    public double RepairUp {get;}
    public string Revision=>Settings.Revision;

    private LocalPvpRules(LocalPvpSettings s,Dictionary<int,double> wall,Dictionary<int,long[]> storage,Dictionary<int,long> reinforce,Dictionary<int,long> rally,
        Dictionary<int,LocalShieldItem> shields,Dictionary<int,LocalFortRow> forts,double hit,long burnMs,double burnDown,long interval,double repair,List<LocalWarfeverRow> warfever)
    {
        Warfever=warfever;
        Settings=s;WallDurability=wall;StorageProtection=storage;ReinforceCapacity=reinforce;RallyCapacity=rally;ShieldItems=shields;Forts=forts;
        WallHit=hit;BurnMs=burnMs;BurnDown=burnDown;WallIntervalMs=interval;RepairUp=repair;
    }

    public static LocalPvpRules FromTables(Func<string,Dictionary<string,JsonElement>[]> table,LocalPvpSettings settings,LocalCombatRules combat)
    {
        static int I(Dictionary<string,JsonElement> r,string k)=>r.TryGetValue(k,out var v) && v.ValueKind==JsonValueKind.Number?(int)v.GetDouble():0;
        static double D(Dictionary<string,JsonElement> r,string k)=>r.TryGetValue(k,out var v) && v.ValueKind==JsonValueKind.Number?v.GetDouble():0;
        static string S(Dictionary<string,JsonElement> r,string k)=>r.TryGetValue(k,out var v) && v.ValueKind==JsonValueKind.String?v.GetString()??"":"";
        static bool Zero(Dictionary<string,JsonElement> r)=>!r.TryGetValue("Schema",out var s) || s.GetInt64()==0;
        var wall=table("buildingfunction_citywall").Where(Zero).ToDictionary(r=>I(r,"Level"),r=>D(r,"ArmyCnt"));
        if(wall.GetValueOrDefault(1)<=0)throw new InvalidDataException("Original city wall row missing");
        var storage=ReadStorageProtection(table);
        var reinforce=table("buildingfunction_alliancecenter").Where(Zero).ToDictionary(r=>I(r,"Level"),r=>(long)D(r,"DefCapacity"));
        var rally=table("buildingfunction_castle").Where(Zero).ToDictionary(r=>I(r,"Level"),r=>(long)D(r,"AtkCapacity"));
        if(reinforce.GetValueOrDefault(1)!=15000 || rally.GetValueOrDefault(1)!=25000)throw new InvalidDataException("Original reinforcement/rally capacity differs");
        var shields=new Dictionary<int,LocalShieldItem>();
        foreach(var r in table("items_items").Where(r=>I(r,"OpType")==ShieldOpType && S(r,"ZoneX") is "all" or ""))
            if(D(r,"LastTime")>0 && (settings.ShieldItems.Length==0 || settings.ShieldItems.Contains(I(r,"ID"))))shields.TryAdd(I(r,"ID"),new(I(r,"ID"),(long)D(r,"LastTime")));
        var consts=table("gdconst_const").Where(r=>S(r,"ZoneX") is "all" or "").GroupBy(r=>S(r,"Key")).ToDictionary(g=>g.Key,g=>D(g.First(),"Value"));
        double C(string key){var v=consts.GetValueOrDefault(key);if(v<=0)throw new InvalidDataException("Original constant missing "+key);return v;}
        var hit=settings.WallHit>0?settings.WallHit:C("Castle_Durability_Manual_UpHP");
        var burnMs=settings.BurnMs>0?settings.BurnMs:(long)C("Castle_Burning_LastTime");
        var burnDown=settings.BurnDown>0?settings.BurnDown:C("Castle_Durability_Burning_DownHP");
        var interval=settings.WallIntervalMs>0?settings.WallIntervalMs:(long)C("Castle_Durability_Interval");
        var repair=settings.RepairUp>0?settings.RepairUp:C("Castle_Durability_Manual_UpHP");
        // Forts: barbarian_Barbarian Type 2 with ID = 100 + level (CanRally 1), troops as for barbarians.
        var troops=table("pve_troops_Troops").GroupBy(r=>I(r,"ID")).ToDictionary(g=>g.Key,g=>g.ToArray());
        var enemy=table("pve_troops_EnemyTroops").Where(r=>S(r,"ZoneX") is "all" or "").GroupBy(r=>I(r,"EnemyTroops")).ToDictionary(g=>g.Key,g=>g.First());
        var forts=new Dictionary<int,LocalFortRow>();
        if(settings.FortsEnabled)
            // local-world-pve-v1: levels 11-15 are the rows ID = 110 + level (RallyAP 300); levels 1-10 ID = 100 + level.
            foreach(var r in table("barbarian_Barbarian").Where(r=>I(r,"Type")==2 && (I(r,"ID")==100+I(r,"Level") && I(r,"Level")<=10 || I(r,"ID")==110+I(r,"Level") && I(r,"Level") is >=11 and <=15) &&
                I(r,"CanRally")==1 && I(r,"Level") is >=1 and <=40))
            {
                var level=I(r,"Level");if(level>settings.FortMaxLevel)continue;
                if(!enemy.TryGetValue(I(r,"EnemyTroops"),out var e) || !troops.TryGetValue(I(e,"Troops"),out var rows))continue;
                var units=new List<LocalEnemyUnit>();
                foreach(var t in rows)
                {
                    var unit=I(t,"TroopType");
                    if(!combat.Units.TryGetValue(unit,out var st))throw new InvalidDataException("Original fort unit missing "+unit);
                    double Stat(string key,double base_,string buff)=>(D(t,key)>0?D(t,key):base_)*(1+D(t,buff));
                    // local-fort-v1 test aid: troopFactor < 1 scales the original garrison (explicitly documented, default 1).
                    units.Add(new(unit,(LocalFortSettings.Current??LocalFortSettings.Default).Units((long)D(t,"TroopNum")),Stat("ATK",st.Atk,"ATKBuff"),Stat("DEF",st.Def,"DEFBuff"),Stat("HP",st.Hp,"HPBuff")));
                }
                if(units.Count==0 || units.Any(u=>u.Count<=0))continue;
                // Clienttest rallyint-001 (BattleReport.lua:637, enemy_hero_config nil): Hero1ID is a hero_Hero row ID
                // (fort level 1: 10021 = HeroID 2, Star 1); the client looks commanders up by (HeroID, Star).
                if(!combat.HeroRows.TryGetValue(I(e,"Hero1ID"),out var leader))throw new InvalidDataException("Original fort commander missing in hero_Hero "+I(e,"Hero1ID"));
                forts[level]=new(I(r,"ID"),level,I(r,"RallyAP")>0?I(r,"RallyAP"):I(r,"CostAP"),(long)D(r,"KillExp"),I(r,"Display"),I(r,"DisappearTick"),(float)D(r,"Radius"),
                    I(r,"Recover")==1,leader.HeroId,leader.Star,I(e,"Hero1Level"),I(e,"ReportShowType"),I(e,"StatShowType"),units.ToArray());
            }
        if(settings.FortsEnabled && !forts.ContainsKey(1))throw new InvalidDataException("Original barbarian fort level 1 missing");
        // War fever (Kriegsrausch): quickitems_Warfever Time (s) by city hall LevelStart..LevelEnd (client BuffHandler 52/97).
        var warfever=table("quickitems_Warfever").Select(r=>new LocalWarfeverRow(I(r,"LevelStart"),I(r,"LevelEnd"),(long)D(r,"Time"))).OrderBy(r=>r.LevelStart).ToList();
        if(settings.WarfeverEnabled && (warfever.Count==0 || warfever[0].LevelStart!=10 || warfever[0].Seconds!=60))throw new InvalidDataException("Original war fever table differs");
        var fortDisplayIds=forts.Values.Select(f=>f.Display).ToHashSet();
        var fortDisplay=table("rewards_Rewards").Where(r=>fortDisplayIds.Contains(I(r,"ID"))).GroupBy(r=>I(r,"ID"))
            .ToDictionary(g=>g.Key,g=>g.OrderBy(r=>I(r,"DefaultSortIndex")).Select(r=>new LocalLoot(I(r,"Type"),I(r,"SubType"),(long)D(r,"Value"))).ToArray());
        // feature/garrison (local-transport-v1): trading post buildingfunction_market (Tax, Speed, Capacity by level) and the
        // receive limit rss_transport_limit_trans_limit.TransportLimit (client CarriageHandler 0/18).
        var market=table("buildingfunction_market").Where(Zero).ToDictionary(r=>I(r,"Level"),r=>new LocalMarketRow(I(r,"Level"),D(r,"Tax"),D(r,"Speed"),(long)D(r,"Capacity")));
        if(settings.TransportEnabled && (market.GetValueOrDefault(1) is not { } m1 || m1.Capacity!=10000))throw new InvalidDataException("Original trading post row differs");
        var transportLimit=settings.TransportLimit>0?settings.TransportLimit:
            table("rss_transport_limit_trans_limit").Select(r=>(long)D(r,"TransportLimit")).DefaultIfEmpty(200_000_000).First();
        // local-pvp-v2: gdconst Newbie_Shield_Time_Limit (172 800 s), rss_transport_limit_trans_limit.SnatchLimit (daily plunder limit,
        // shown by the client as CarriageHandler.GetSnatchLimit), training_Training.Tier per unit (kill points).
        long newbie=0,snatch=0;var tiers=new Dictionary<int,int>();
        if(settings.Details is { } details)
        {
            newbie=details.NewbieSeconds>0?details.NewbieSeconds:(long)C("Newbie_Shield_Time_Limit");
            snatch=details.PlunderDailyLimit>0?details.PlunderDailyLimit:
                table("rss_transport_limit_trans_limit").Select(r=>(long)D(r,"SnatchLimit")).DefaultIfEmpty(200_000_000).First();
            foreach(var r in table("training_Training").Where(Zero))tiers[I(r,"Id")]=Math.Clamp(I(r,"Tier"),1,5);
            if(tiers.GetValueOrDefault(1)!=1 || tiers.Count==0)throw new InvalidDataException("Original training tiers missing");
        }
        return new(settings,wall,storage,reinforce,rally,shields,forts,hit,burnMs,burnDown,interval,repair,warfever){FortDisplay=fortDisplay,Market=market,TransportLimit=transportLimit,
            NewbieSeconds=newbie,PlunderDailyLimit=snatch,UnitTier=tiers};
    }
    // local-pvp-v2 (null/0 without pvp.details).
    public LocalPvpDetailsSettings? Details=>Settings.Details;
    public long NewbieSeconds {get;private init;}
    public long PlunderDailyLimit {get;private init;}
    public IReadOnlyDictionary<int,int> UnitTier {get;private init;}=new Dictionary<int,int>();
    public int Tier(int unit)=>UnitTier.GetValueOrDefault(unit,1);
    public IReadOnlyDictionary<int,LocalMarketRow> Market {get;private init;}=new Dictionary<int,LocalMarketRow>();
    public long TransportLimit {get;private init;}
    public LocalMarketRow? MarketRow(int level)=>level<=0?null:Market.TryGetValue(level,out var r)?r:Market.Where(p=>p.Key<=level).OrderBy(p=>p.Key).Select(p=>p.Value).LastOrDefault();

    public double WallMax(int wallLevel)=>WallDurability.TryGetValue(wallLevel,out var v)?v:WallDurability.Where(p=>p.Key<=wallLevel).Select(p=>p.Value).DefaultIfEmpty(WallDurability[1]).Max();
    public long[] Protected(int storageLevel)=>ProtectedAt(StorageProtection,storageLevel);
    // buildingfunction_storage FoodCnt/WoodCnt/StoneCnt/CoinCnt by level (schema 0); also read by the -FixturePvp test fixture.
    public static Dictionary<int,long[]> ReadStorageProtection(Func<string,Dictionary<string,JsonElement>[]> table)
    {
        static double D(Dictionary<string,JsonElement> r,string k)=>r.TryGetValue(k,out var v) && v.ValueKind==JsonValueKind.Number?v.GetDouble():0;
        var storage=table("buildingfunction_storage").Where(r=>!r.TryGetValue("Schema",out var s) || s.GetInt64()==0)
            .ToDictionary(r=>(int)D(r,"Level"),r=>new[]{(long)D(r,"FoodCnt"),(long)D(r,"WoodCnt"),(long)D(r,"StoneCnt"),(long)D(r,"CoinCnt")});
        if(storage.GetValueOrDefault(1) is not { } s1 || s1[0]!=300000)throw new InvalidDataException("Original storage protection differs");
        return storage;
    }
    public static long[] ProtectedAt(IReadOnlyDictionary<int,long[]> storage,int storageLevel)=>storageLevel<=0?[0,0,0,0]:storage.TryGetValue(storageLevel,out var v)?v:
        storage.Where(p=>p.Key<=storageLevel).OrderBy(p=>p.Key).Select(p=>p.Value).LastOrDefault()??[0,0,0,0];
    public long Reinforcement(int centerLevel)=>centerLevel<=0?Settings.CapacityWithoutCenter:ReinforceCapacity.GetValueOrDefault(centerLevel,ReinforceCapacity.Values.Max());
    public long Rally(int castleLevel)=>castleLevel<=0?Settings.CapacityWithoutCastle:RallyCapacity.GetValueOrDefault(castleLevel,RallyCapacity.Values.Max());
    // 0 = no war fever (city hall below the first LevelStart, or switched off).
    public long WarfeverSeconds(int hallLevel)=>!Settings.WarfeverEnabled || Warfever.Count==0?0:
        Warfever.FirstOrDefault(r=>hallLevel>=r.LevelStart && hallLevel<=r.LevelEnd)?.Seconds??(hallLevel>Warfever.Max(r=>r.LevelEnd)?Warfever[^1].Seconds:0);
    public LocalFortRow? FortByRowId(int id)=>Forts.Values.FirstOrDefault(f=>f.Id==id)??_extraForts.GetValueOrDefault(id);
    // local-kvk-combat-v1: garrison rows of KvK strongholds (barbarian_Barbarian rows named by stronghold_Stronghold.BarbarianID).
    private readonly System.Collections.Concurrent.ConcurrentDictionary<int,LocalFortRow> _extraForts=new();
    public void AddFortRow(LocalFortRow row)=>_extraForts[row.Id]=row;
    // One barbarian_Barbarian row with its pve_troops garrison, the same reading as the fort rows above.
    public static LocalFortRow? BuildFortRow(Func<string,Dictionary<string,JsonElement>[]> table,LocalCombatRules combat,int barbarianId)
    {
        static int I(Dictionary<string,JsonElement> r,string k)=>r.TryGetValue(k,out var v) && v.ValueKind==JsonValueKind.Number?(int)v.GetDouble():0;
        static double D(Dictionary<string,JsonElement> r,string k)=>r.TryGetValue(k,out var v) && v.ValueKind==JsonValueKind.Number?v.GetDouble():0;
        static string S(Dictionary<string,JsonElement> r,string k)=>r.TryGetValue(k,out var v) && v.ValueKind==JsonValueKind.String?v.GetString()??"":"";
        var r=table("barbarian_Barbarian").FirstOrDefault(x=>I(x,"ID")==barbarianId);if(r is null)return null;
        var e=table("pve_troops_EnemyTroops").Where(x=>S(x,"ZoneX") is "all" or "").FirstOrDefault(x=>I(x,"EnemyTroops")==I(r,"EnemyTroops"));if(e is null)return null;
        var units=new List<LocalEnemyUnit>();
        foreach(var t in table("pve_troops_Troops").Where(x=>I(x,"ID")==I(e,"Troops")))
        {
            var unit=I(t,"TroopType");
            if(!combat.Units.TryGetValue(unit,out var st))return null;
            double Stat(string key,double base_,string buff)=>(D(t,key)>0?D(t,key):base_)*(1+D(t,buff));
            units.Add(new(unit,(long)D(t,"TroopNum"),Stat("ATK",st.Atk,"ATKBuff"),Stat("DEF",st.Def,"DEFBuff"),Stat("HP",st.Hp,"HPBuff")));
        }
        if(units.Count==0 || units.Any(u=>u.Count<=0) || !combat.HeroRows.TryGetValue(I(e,"Hero1ID"),out var leader))return null;
        return new(I(r,"ID"),Math.Max(1,I(r,"Level")),I(r,"RallyAP")>0?I(r,"RallyAP"):I(r,"CostAP"),(long)D(r,"KillExp"),I(r,"Display"),I(r,"DisappearTick"),(float)D(r,"Radius"),
            I(r,"Recover")==1,leader.HeroId,leader.Star,I(e,"Hero1Level"),I(e,"ReportShowType"),I(e,"StatShowType"),units.ToArray());
    }
    public long PrepareMs(long requested)=>Settings.PrepareMs.Contains(requested)?Math.Max(1000,(long)Math.Ceiling(requested*Settings.PrepareFactor)):-1;
    public static string Key(long id)=>id.ToString(CultureInfo.InvariantCulture);
}
