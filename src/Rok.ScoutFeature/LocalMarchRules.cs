using System.Globalization;
using System.Text.Json;

// Own rules local-marches-v1 (docs/local-rules/marches.md): march engine (WP-3)
// and gathering (WP-4) on the shared world map. Section "marches" of
// config/local-game-rules.json; absent or enabled=false keeps the old
// single-march prototype only. Original table values have precedence.
public sealed record LocalMarchSettings(string Revision,int ExtraMarchSlots,int MinUnits,bool GatherEnabled,
    double CollectSpeedPeriodSeconds,int FieldsPerCastle,double CastleRadius,int GlobalFields,int MaxLevel,
    IReadOnlyDictionary<int,double> TypeWeights,double[] LevelWeights,int RefreshSeconds,int SearchResults,bool ReportMail,
    int LegacyTargetId)
{
    public const string Prefix="local-marches-";
    public static LocalMarchSettings? Current {get;}=Load(Environment.GetEnvironmentVariable("ROK_LOCAL_GAME_RULES"));
    public static LocalMarchSettings? Load(string? path)
    {
        if(string.IsNullOrWhiteSpace(path))return null;
        using var doc=JsonDocument.Parse(File.ReadAllBytes(path));
        return Parse(doc.RootElement);
    }
    public static LocalMarchSettings? Parse(JsonElement root)
    {
        if(!root.TryGetProperty("marches",out var m) || !m.GetProperty("enabled").GetBoolean())return null;
        var revision=m.GetProperty("revision").GetString()??"";
        if(!revision.StartsWith(Prefix,StringComparison.Ordinal))throw new InvalidDataException("March rule revision must start with "+Prefix);
        T Get<T>(JsonElement s,string name,T fallback,Func<JsonElement,T> read)=>s.ValueKind==JsonValueKind.Object && s.TryGetProperty(name,out var v)?read(v):fallback;
        var g=m.TryGetProperty("gather",out var gather)?gather:default;
        var weights=Get<IReadOnlyDictionary<int,double>>(g,"typeWeights",new Dictionary<int,double>{[1]=30,[2]=30,[3]=20,[4]=15,[5]=5},
            v=>v.EnumerateObject().ToDictionary(p=>int.Parse(p.Name,CultureInfo.InvariantCulture),p=>p.Value.GetDouble()));
        var levels=Get(g,"levelWeights",new[]{40d,25,15,10,6,4},v=>v.EnumerateArray().Select(e=>e.GetDouble()).ToArray());
        var s=new LocalMarchSettings(revision,Get(m,"extraMarchSlots",0,v=>v.GetInt32()),Get(m,"minUnits",1,v=>v.GetInt32()),
            Get(g,"enabled",true,v=>v.GetBoolean()),Get(g,"collectSpeedPeriodSeconds",3600d,v=>v.GetDouble()),
            Get(g,"fieldsPerCastle",12,v=>v.GetInt32()),Get(g,"castleRadius",720d,v=>v.GetDouble()),Get(g,"globalFields",300,v=>v.GetInt32()),
            Get(g,"maxLevel",6,v=>v.GetInt32()),weights,levels,Get(g,"refreshSeconds",900,v=>v.GetInt32()),
            Get(g,"searchResults",10,v=>v.GetInt32()),Get(g,"reportMail",true,v=>v.GetBoolean()),Get(m,"legacyTargetId",2,v=>v.GetInt32()));
        if(s.ExtraMarchSlots is <0 or >10 || s.MinUnits is <1 or >1_000_000 || !double.IsFinite(s.CollectSpeedPeriodSeconds) || s.CollectSpeedPeriodSeconds<=0 ||
           s.FieldsPerCastle is <0 or >200 || s.CastleRadius is <60 or >3600 || s.GlobalFields is <0 or >20000 || s.MaxLevel is <1 or >9 ||
           s.TypeWeights.Count==0 || s.TypeWeights.Any(p=>p.Key is <1 or >5 || p.Value<0 || !double.IsFinite(p.Value)) || s.TypeWeights.Values.Sum()<=0 ||
           s.LevelWeights.Length is <1 or >9 || s.LevelWeights.Any(w=>w<0 || !double.IsFinite(w)) || s.LevelWeights.Take(s.MaxLevel).Sum()<=0 ||
           s.RefreshSeconds is <5 or >86400 || s.SearchResults is <1 or >50)
            throw new InvalidDataException("Invalid local march rules");
        return s;
    }
}

public sealed record LocalMarchUnit(int UnitId,int Type,int Tier,double Speed,long Load);
public sealed record LocalGatherTile(int Id,int Type,int Level,long TimeLimitSeconds,double LoadRatio,double CollectSpeed,double Amount);

// Original terms (schema 0): training_Training Speed/Load, hero_HeroExp Lead,
// buildingfunction_towncenter MarchCnt, gather_GatherTile.
public sealed class LocalMarchRules
{
    public LocalMarchSettings Settings {get;}
    public IReadOnlyDictionary<int,LocalMarchUnit> Units {get;}
    public IReadOnlyDictionary<int,long> LeadByHeroLevel {get;}
    public IReadOnlyDictionary<int,int> MarchCountByHall {get;}
    public IReadOnlyDictionary<(int Type,int Level),LocalGatherTile> Tiles {get;}
    public string Revision=>Settings.Revision;
    private LocalMarchRules(LocalMarchSettings settings,Dictionary<int,LocalMarchUnit> units,Dictionary<int,long> lead,Dictionary<int,int> marches,Dictionary<(int,int),LocalGatherTile> tiles)
    {Settings=settings;Units=units;LeadByHeroLevel=lead;MarchCountByHall=marches;Tiles=tiles;}

    public static LocalMarchRules FromTables(Func<string,Dictionary<string,JsonElement>[]> table,LocalMarchSettings settings)
    {
        static bool Zero(Dictionary<string,JsonElement> r)=>!r.TryGetValue("Schema",out var s) || s.GetInt64()==0;
        var units=new Dictionary<int,LocalMarchUnit>();
        foreach(var r in table("training_Training").Where(Zero))
        {
            var id=r["Id"].GetInt32();var speed=r["Speed"].GetDouble();var load=r["Load"].GetDouble();
            // Rows without a positive speed (e.g. special/defensive units) cannot march.
            if(speed<=0 || load<0 || !double.IsFinite(speed) || load!=Math.Truncate(load))continue;
            units[id]=new(id,r["Type"].GetInt32(),r["Tier"].GetInt32(),speed,(long)load);
        }
        // The verified movement baseline: T1 infantry Speed 85 -> 0.85 world units/s.
        if(!units.TryGetValue(1,out var t1) || t1.Speed!=85 || t1.Load!=7)throw new InvalidDataException("Original T1 infantry march terms differ");
        var lead=table("hero_HeroExp").Where(Zero).ToDictionary(r=>r["Level"].GetInt32(),r=>r["Lead"].GetInt64());
        if(lead.GetValueOrDefault(1)<=0)throw new InvalidDataException("Original commander leadership row missing");
        var marches=table("buildingfunction_towncenter").Where(Zero).ToDictionary(r=>r["Level"].GetInt32(),r=>r["MarchCnt"].GetInt32());
        if(marches.GetValueOrDefault(1)<1)throw new InvalidDataException("Original march count row missing");
        // Client HeroHandler.GetCityBaseCapacity: buildingfunction_towncenter.ArmyCnt of the City Hall level (fix/pvpshield).
        var cityBase=table("buildingfunction_towncenter").Where(Zero).ToDictionary(r=>r["Level"].GetInt32(),r=>r.TryGetValue("ArmyCnt",out var a) && a.ValueKind==JsonValueKind.Number?(long)a.GetDouble():0L);
        var tiles=new Dictionary<(int,int),LocalGatherTile>();
        foreach(var r in table("gather_GatherTile").Where(Zero))
        {
            var type=r["Type"].GetInt32();var level=r["Level"].GetInt32();
            // Only ordinary single-player fields (types 1-5, PlayerNumLimit 1).
            if(type is <1 or >5 || r["PlayerNumLimit"].GetInt32()!=1 || level<1 || level>settings.MaxLevel)continue;
            var tile=new LocalGatherTile(r["ID"].GetInt32(),type,level,r["TimeLimit"].GetInt64(),r["LoadRaito"].GetDouble(),r["CollectSpeed"].GetDouble(),r["Amount"].GetDouble());
            if(tile.LoadRatio<=0 || tile.CollectSpeed<=0 || tile.Amount<=0 || tile.TimeLimitSeconds<=0)throw new InvalidDataException("Unexpected original gather tile "+tile.Id);
            if(!tiles.TryAdd((type,level),tile))throw new InvalidDataException("Ambiguous original gather tile");
        }
        if(settings.GatherEnabled && !tiles.ContainsKey((1,1)))throw new InvalidDataException("Original food field level 1 missing");
        return new(settings,units,lead,marches,tiles){CityBaseByHall=cityBase};
    }

    public int MarchLimit(int hallLevel)=>(MarchCountByHall.TryGetValue(hallLevel,out var n)?n:MarchCountByHall.Where(p=>p.Key<=hallLevel).Select(p=>p.Value).DefaultIfEmpty(1).Max())+Settings.ExtraMarchSlots;
    public long Capacity(int heroLevel)=>LeadByHeroLevel.TryGetValue(heroLevel,out var l)?l:throw new InvalidDataException("No leadership row for commander level");
    // City Hall base troop capacity (buildingfunction_towncenter.ArmyCnt), 0 for an unknown level.
    public IReadOnlyDictionary<int,long> CityBaseByHall {get;private init;}=new Dictionary<int,long>();
    public long CityBase(int hallLevel)=>CityBaseByHall.GetValueOrDefault(hallLevel);
    // March capacity like the client HeroHandler.GetHeroLeadership (1.1.12.20): floor((ArmyCnt(City Hall) + Lead(commander level)
    // + equipAdd) x (1 + talent + item buff + skill + VIP + ... multipliers of buff 12005)). Own rule: the multipliers and equipAdd
    // are not applied yet (0), only the two table bases (fix/pvpshield; before: Lead only, client sent more -> 163).
    public long Capacity(int heroLevel,int hallLevel)=>checked(Capacity(heroLevel)+CityBase(hallLevel));
    // local-item-buffs-v1: the 12005 March_Capacity multiplier of the buff items 120/121, floor (client formula).
    public static long WithCapacityBuff(long capacity,double buff)=>buff<=0 || !double.IsFinite(buff)?capacity:checked((long)Math.Floor(capacity*(1+buff)));

    // Own wire speed rule: slowest unit Speed/100 world units per second x (1+march speed buff).
    public double MarchSpeed(IEnumerable<int> units,double buff)=>units.Select(u=>Units[u].Speed/100d).Min()*(1+Math.Max(0,buff));
    // Own gather rate: CollectSpeed per configured period (default one hour) x (1+gather buffs), resources per second.
    public double GatherRate(LocalGatherTile tile,double buff)=>tile.CollectSpeed/Settings.CollectSpeedPeriodSeconds*(1+Math.Max(0,buff));
    public static long TravelMs(double distance,double speed)
    {
        if(!double.IsFinite(distance) || distance<0 || !double.IsFinite(speed) || speed<=0)throw new ArgumentOutOfRangeException(nameof(distance));
        var ms=Math.Ceiling(distance/speed*1000);
        return Math.Max(1,checked((long)ms));
    }
    public static string ResourceKind(int type)=>type switch{1=>"food",2=>"wood",3=>"stone",4=>"gold",5=>"gems",_=>throw new ArgumentOutOfRangeException(nameof(type))};
    public static int GatherBuff(int type)=>type switch{1=>Rok.Persistence.LocalBuffTypes.FoodGatherSpeed,2=>Rok.Persistence.LocalBuffTypes.WoodGatherSpeed,
        3=>Rok.Persistence.LocalBuffTypes.StoneGatherSpeed,4=>Rok.Persistence.LocalBuffTypes.CoinGatherSpeed,5=>Rok.Persistence.LocalBuffTypes.GemGatherSpeed,_=>0};
}
