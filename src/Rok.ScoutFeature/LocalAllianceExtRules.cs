using System.Text.Json;

// Own rule local-alliance-ext-v1 (docs/local-rules/alliance.md, section "A3/A4/Allianzmail"):
// alliance technique + warehouse (A3), alliance gifts (A4) and alliance mail. Optional
// sub-sections "technique", "warehouse", "gifts", "mail" of the "alliance" section of
// config/local-game-rules.json. Absent sub-section = previous behaviour (empty panels).
public sealed record LocalAllianceExtSettings(string Revision,
    bool Technique,bool Critical,bool TechniqueBuffs,
    bool Warehouse,IReadOnlyDictionary<int,long> IncomePerHour,IReadOnlyDictionary<int,long> InitialResources,
    bool Gifts,bool GiftsFromFakePayment,bool GiftIncludeBuyer,IReadOnlyDictionary<int,LocalLoot[]> BigChestLoots,
    IReadOnlyDictionary<int,int> BarbarianGiftTypes,
    bool Mail,int MailMinRank,int MailMaxTitleChars,int MailMaxBodyBytes)
{
    // Warehouse resource types (.ResType): Food 1, Wood 2, Stone 3, Coin 4, Fund 6.
    public static readonly int[] WarehouseTypes=[1,2,3,4,6];
    private static readonly Dictionary<string,int> ResourceNames=new(StringComparer.Ordinal){["food"]=1,["wood"]=2,["stone"]=3,["gold"]=4,["fund"]=6};

    public static LocalAllianceExtSettings? Load(JsonElement alliance)
    {
        bool On(string name,out JsonElement section)=>alliance.TryGetProperty(name,out section) && section.GetProperty("enabled").GetBoolean();
        var technique=On("technique",out var t);var warehouse=On("warehouse",out var w);var gifts=On("gifts",out var g);var mail=On("mail",out var m);
        if(!technique && !warehouse && !gifts && !mail)return null;
        var revision=alliance.TryGetProperty("extRevision",out var r)?r.GetString()??"":"local-alliance-ext-v1";
        if(!System.Text.RegularExpressions.Regex.IsMatch(revision,"^local-alliance-ext-v[0-9]{1,4}$"))throw new InvalidDataException("Alliance extension revision must be local-alliance-ext-v<n>");
        if(technique && !warehouse)throw new InvalidDataException("Alliance technique needs the alliance warehouse (research costs)");
        Dictionary<int,long> Resources(JsonElement section,string name)
        {
            var result=new Dictionary<int,long>();
            if(!section.TryGetProperty(name,out var values))return result;
            foreach(var p in values.EnumerateObject())
            {
                if(!ResourceNames.TryGetValue(p.Name,out var type))throw new InvalidDataException("Unknown alliance resource "+p.Name);
                var v=p.Value.GetInt64();if(v<0 || v>1_000_000_000)throw new InvalidDataException("Alliance resource value out of range");
                result[type]=v;
            }
            return result;
        }
        var income=warehouse?Resources(w,"incomePerHour"):new();var initial=warehouse?Resources(w,"initial"):new();
        if(income.ContainsKey(6))throw new InvalidDataException("Alliance fund has no passive income (donations only)");
        var chests=new Dictionary<int,LocalLoot[]>();var barbarian=new Dictionary<int,int>();
        if(gifts)
        {
            foreach(var p in g.GetProperty("bigChestLoots").EnumerateObject())
                chests[int.Parse(p.Name,System.Globalization.CultureInfo.InvariantCulture)]=p.Value.EnumerateArray()
                    .Select(l=>new LocalLoot(l[0].GetInt32(),l[1].GetInt32(),l[2].GetInt64())).ToArray();
            if(g.TryGetProperty("barbarianGiftTypes",out var b))
                foreach(var p in b.EnumerateObject())barbarian[int.Parse(p.Name,System.Globalization.CultureInfo.InvariantCulture)]=p.Value.GetInt32();
            if(chests.Count==0 || chests.Values.Any(l=>l.Length==0 || l.Any(x=>x.Value<=0)))throw new InvalidDataException("Every big chest type needs loot");
        }
        var minRank=mail?m.GetProperty("minRank").GetInt32():4;
        var title=mail?m.GetProperty("maxTitleChars").GetInt32():60;var body=mail?m.GetProperty("maxBodyBytes").GetInt32():8192;
        if(minRank is <1 or >6 || title is <1 or >200 || body is <1 or >65536)throw new InvalidDataException("Alliance mail limits out of range");
        // Explicit test aid (docs/local-rules/alliance-territory.md): research duration = CostTime x factor; 1 = original.
        var factor=technique && t.TryGetProperty("testDurationFactor",out var d)?d.GetDouble():1;
        if(!double.IsFinite(factor) || factor is <=0 or >1)throw new InvalidDataException("Alliance technique testDurationFactor out of range (0..1]");
        // Explicit test aids of local-alliance-member-cap-v1 (docs/local-rules/alliance-member-cap.md), only for prepared fixtures:
        // points per donation = GetTP x boom x testPointFactor (1 = original), research costs = ceil(cost x testCostFactor) (1 = original).
        var points=technique && t.TryGetProperty("testPointFactor",out var pf)?pf.GetInt32():1;
        var costs=technique && t.TryGetProperty("testCostFactor",out var cf)?cf.GetDouble():1;
        if(points is <1 or >100000)throw new InvalidDataException("Alliance technique testPointFactor out of range (1..100000)");
        if(!double.IsFinite(costs) || costs is <=0 or >1)throw new InvalidDataException("Alliance technique testCostFactor out of range (0..1]");
        return new(revision,technique,technique && t.GetProperty("critical").GetBoolean(),technique && t.GetProperty("buffs").GetBoolean(),
            warehouse,income,initial,gifts,gifts && g.GetProperty("fromFakePayment").GetBoolean(),gifts && g.GetProperty("includeBuyer").GetBoolean(),
            chests,barbarian,mail,minRank,title,body){TechniqueDurationFactor=factor,TechniquePointFactor=points,TechniqueCostFactor=costs};
    }
    public double TechniqueDurationFactor { get; init; }=1;
    public int TechniquePointFactor { get; init; }=1;
    public double TechniqueCostFactor { get; init; }=1;
}

public sealed record LocalAllianceTechRow(int Id,int Type,int Level,int Class,bool Skill,long Fund,long Food,long Wood,long Stone,long Coin,
    long DonateGem,long GetTp,long TechniquePoint,int DonateType,long DonateValue,long CostSeconds,int BuffType,double BuffValue,(int Type,int Level)[] Pre)
{
    // Research cost from the alliance warehouse (.ResType order).
    public (int Type,long Value)[] Costs=>new[]{(6,Fund),(1,Food),(2,Wood),(3,Stone),(4,Coin)}.Where(c=>c.Item2>0).ToArray();
}
public sealed record LocalAllianceGiftLevel(int Level,long LevelMax,long BoxMax,int BoxType);
public sealed record LocalAllianceGiftRow(int Id,int GiftType,int GiftLevel,int GachaId,int LevelPoint,int BoxPoint);
public sealed record LocalAllianceGachaEntry(int Type,int ItemId,long Count,int Odds);

// Original tables for the extension (alliancetechnique_*, alliancegift_*, box_*,
// buffcount_BuffCount, gdconst_const). Only own decisions live in the settings.
public sealed class LocalAllianceExtRules
{
    public LocalAllianceExtSettings Settings { get; }
    public IReadOnlyDictionary<(int Type,int Level),LocalAllianceTechRow> Techniques { get; }
    public IReadOnlyDictionary<int,int> MaxLevel { get; }
    // alliancetechnique_const: DONATE_MAX_CD, EACH_DONATE_CD_TM (s), CRITICAL_2/5/10 (%),
    // COST_GEM_INCREASE, GET_TP, GET_SOLO_FUND, COST_GEM_LIMITE.
    public long DonateMaxCdSeconds { get; }
    public long DonateEachCdSeconds { get; }
    public int Critical2 { get; }
    public int Critical5 { get; }
    public int Critical10 { get; }
    public long GemIncrease { get; }
    public long GemLimit { get; }
    public long DonatePoints { get; }
    public long SoloFund { get; }
    public IReadOnlyDictionary<int,long> WarehouseLimits { get; }
    public IReadOnlyDictionary<int,LocalAllianceGiftLevel> GiftLevels { get; }
    public IReadOnlyDictionary<(int GiftType,int Level),LocalAllianceGiftRow> Gifts { get; }
    public IReadOnlyDictionary<int,LocalAllianceGiftRow> GiftsById { get; }
    public IReadOnlyDictionary<int,LocalAllianceGachaEntry[]> Gacha { get; }
    public IReadOnlyDictionary<int,int> BuffOps { get; }
    public bool ShowGiftPlayer { get; }
    public const long GiftLifetimeMs=86_400_000; // AllianceGiftData.GIFTLOSETIME (client, seconds)

    private LocalAllianceExtRules(LocalAllianceExtSettings settings,Func<string,IEnumerable<Dictionary<string,JsonElement>>> table)
    {
        Settings=settings;
        static int I(Dictionary<string,JsonElement> r,string c)=>r[c].ValueKind==JsonValueKind.Number?checked((int)r[c].GetInt64()):0;
        static long L(Dictionary<string,JsonElement> r,string c)=>r[c].ValueKind==JsonValueKind.Number?r[c].GetInt64():0;
        var techniques=new Dictionary<(int,int),LocalAllianceTechRow>();
        foreach(var r in table("alliancetechnique_technique"))
        {
            var row=new LocalAllianceTechRow(I(r,"ID"),I(r,"Type"),I(r,"Level"),I(r,"Class"),I(r,"Skill")==1,L(r,"Fund"),L(r,"Food"),L(r,"Wood"),L(r,"Stone"),L(r,"Coin"),
                L(r,"DonateGem"),L(r,"GetTP"),L(r,"TechniquePoint"),I(r,"DonateType"),L(r,"DonateValue"),L(r,"CostTime"),I(r,"BuffType"),r["BuffValue"].GetDouble(),
                Enumerable.Range(1,4).Select(i=>(I(r,"PreType"+i),I(r,"PreLevel"+i))).Where(p=>p.Item1>0 && p.Item2>0).ToArray());
            if(row.Id!=row.Type*100+row.Level || row.Level<1 || row.DonateType is <1 or >4 || row.DonateValue<=0 || row.TechniquePoint<=0 || row.GetTp<=0 || row.CostSeconds<=0)
                throw new InvalidDataException("Unexpected original alliance technique row "+row.Id);
            techniques.Add((row.Type,row.Level),row);
        }
        Techniques=techniques;
        MaxLevel=techniques.Keys.GroupBy(k=>k.Item1).ToDictionary(g=>g.Key,g=>g.Max(k=>k.Item2));
        if(MaxLevel.Any(p=>Enumerable.Range(1,p.Value).Any(l=>!techniques.ContainsKey((p.Key,l)))))throw new InvalidDataException("Alliance technique levels must be contiguous");
        var constants=table("alliancetechnique_const").ToDictionary(r=>r["Key"].GetString()!,r=>r["Value"].GetInt64(),StringComparer.Ordinal);
        long C(string key)=>constants.TryGetValue(key,out var v)?v:throw new InvalidDataException("Original alliancetechnique_const "+key+" absent");
        DonateMaxCdSeconds=C("DONATE_MAX_CD");DonateEachCdSeconds=C("EACH_DONATE_CD_TM");
        Critical2=checked((int)C("CRITICAL_2"));Critical5=checked((int)C("CRITICAL_5"));Critical10=checked((int)C("CRITICAL_10"));
        GemIncrease=C("COST_GEM_INCREASE");GemLimit=C("COST_GEM_LIMITE");DonatePoints=C("GET_TP");SoloFund=C("GET_SOLO_FUND");
        if(DonateEachCdSeconds<=0 || DonateMaxCdSeconds<DonateEachCdSeconds || Critical2+Critical5+Critical10>100)throw new InvalidDataException("Unexpected original alliance technique constants");
        var gd=new Dictionary<string,long>(StringComparer.Ordinal);
        foreach(var row in table("gdconst_const"))
            if(row["Key"].GetString() is {} key && row["ZoneX"].GetString()=="all" && row["Value"].ValueKind==JsonValueKind.Number)gd[key]=row["Value"].GetInt64();
        // Own interpretation: the territory gather limits are the warehouse capacity per type.
        WarehouseLimits=new Dictionary<int,long>{[1]=gd["Alliance_Gather_Limit_Food"],[2]=gd["Alliance_Gather_Limit_Wood"],[3]=gd["Alliance_Gather_Limit_Stone"],[4]=gd["Alliance_Gather_Limit_Coin"]};
        ShowGiftPlayer=gd.GetValueOrDefault("Alliance_Gift_Show_Player")==1;
        GiftLevels=table("alliancegift_AllianceGift").Select(r=>new LocalAllianceGiftLevel(I(r,"GiftLevel"),L(r,"GiftLevelMax"),L(r,"GiftBoxMax"),I(r,"GiftBoxType")))
            .ToDictionary(l=>l.Level);
        if(!GiftLevels.ContainsKey(1) || Enumerable.Range(1,GiftLevels.Count).Any(l=>!GiftLevels.ContainsKey(l)))throw new InvalidDataException("Alliance gift levels must start at 1 and be contiguous");
        var gifts=table("alliancegift_Gift").Select(r=>new LocalAllianceGiftRow(I(r,"ID"),I(r,"GiftType"),I(r,"GiftLevel"),I(r,"GachaId"),I(r,"GiftLevelPoint"),I(r,"GiftBoxPoint"))).ToArray();
        GiftsById=gifts.ToDictionary(g=>g.Id);
        Gifts=gifts.GroupBy(g=>(g.GiftType,g.GiftLevel)).ToDictionary(g=>g.Key,g=>g.OrderBy(x=>x.Id).First());
        var boxes=table("box_Box_gacha").GroupBy(r=>I(r,"ID")).ToDictionary(g=>g.Key,g=>g.First());
        var content=table("box_Gacha_content").GroupBy(r=>I(r,"ID")).ToDictionary(g=>g.Key,g=>g.ToArray());
        var items=table("items_items").Select(r=>I(r,"ID")).ToHashSet();
        var gacha=new Dictionary<int,LocalAllianceGachaEntry[]>();
        foreach(var id in gifts.Select(g=>g.GachaId).Distinct())
        {
            // Every original alliance gift box draws exactly one entry (ValueMin=ValueMax=1).
            if(!boxes.TryGetValue(id,out var box) || I(box,"ValueMin")!=1 || I(box,"ValueMax")!=1 || !content.TryGetValue(I(box,"ContentID"),out var rows))
                throw new InvalidDataException("Unexpected original alliance gift gacha "+id);
            var entries=rows.Select(c=>new LocalAllianceGachaEntry(I(c,"Type"),I(c,"ItemID"),L(c,"Count"),I(c,"Odds"))).ToArray();
            if(entries.Length==0 || entries.Any(e=>e.Odds<=0 || e.Count<=0 || !(e.Type==2 && items.Contains(e.ItemId) || e.Type==1 && e.ItemId is >=1 and <=5)))
                throw new InvalidDataException("Unadmitted alliance gift content "+id);
            gacha[id]=entries;
        }
        Gacha=gacha;
        BuffOps=table("buffcount_BuffCount").Where(r=>r["BuffId"].ValueKind==JsonValueKind.Number).GroupBy(r=>I(r,"BuffId")).ToDictionary(g=>g.Key,g=>I(g.First(),"Op"));
        foreach(var (type,loots) in settings.BigChestLoots)
            if(loots.Any(l=>!(l.Type==2 && items.Contains(l.SubType) || l.Type==1 && l.SubType is >=1 and <=5)))throw new InvalidDataException("Unadmitted big chest loot of box type "+type);
        if(settings.Gifts && GiftLevels.Values.Select(l=>l.BoxType).Distinct().Any(b=>!settings.BigChestLoots.ContainsKey(b)))
            throw new InvalidDataException("bigChestLoots needs every original GiftBoxType");
        // Client lookup (AllianceGiftHandler Proto 3): GiftTypeConfig[GiftType] = alliancegift_Gift row with LC_N (name, L505).
        var named=table("alliancegift_Gift").Where(r=>r["LC_N"].ValueKind==JsonValueKind.String && r["LC_N"].GetString()!="").Select(r=>I(r,"GiftType")).ToHashSet();
        foreach(var (level,giftType) in settings.BarbarianGiftTypes)
            if(level<1 || !gifts.Any(g=>g.GiftType==giftType) || !named.Contains(giftType))throw new InvalidDataException("Unknown alliance gift type "+giftType+" for barbarian level "+level);
    }
    public static LocalAllianceExtRules FromTables(Func<string,IEnumerable<Dictionary<string,JsonElement>>> table,LocalAllianceExtSettings settings)=>new(settings,table);

    public LocalAllianceTechRow? Row(int type,int level)=>Techniques.GetValueOrDefault((type,level));
    // Gift row of a gift type at the alliance gift level (highest defined level at or below).
    public LocalAllianceGiftRow? GiftFor(int giftType,int level)
    {
        for(var l=level;l>=1;l--)if(Gifts.TryGetValue((giftType,l),out var row))return row;
        return Gifts.Where(p=>p.Key.GiftType==giftType).OrderBy(p=>p.Key.Level).Select(p=>p.Value).FirstOrDefault();
    }
    // Gem donation price (UIObjectAllianceResearchRequestPage: min(DonateGem + n*COST_GEM_INCREASE, COST_GEM_LIMITE)).
    public long GemPrice(LocalAllianceTechRow row,int gemDonationsToday)=>Math.Min(checked(row.DonateGem+gemDonationsToday*GemIncrease),GemLimit);
    // Critical multiplier from a uniform roll in [0,100): 10x, 5x, 2x, else 1x.
    public int Boom(int roll)=>roll<Critical10?10:roll<Critical10+Critical5?5:roll<Critical10+Critical5+Critical2?2:1;
}
