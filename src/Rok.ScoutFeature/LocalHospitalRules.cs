using System.Text.Json;
using System.Text.RegularExpressions;
using Rok.ProtocolInputs;

// Own rule local-hospital-v1 (docs/local-rules/hospital.md): wounded storage,
// hospital capacity, healing jobs, instant healing and healing speedup items.
// Optional "hospital" section of ROK_LOCAL_GAME_RULES; absent or disabled = off.
public sealed record LocalHospitalSettings(string Revision,double CostShare,long MinimumHealSeconds,bool Seckill,bool SpeedupItems,bool TestFixture)
{
    public static LocalHospitalSettings? Parse(JsonElement root)
    {
        if(!root.TryGetProperty("hospital",out var h) || !h.GetProperty("enabled").GetBoolean())return null;
        var revision=h.GetProperty("revision").GetString()??"";
        if(!Regex.IsMatch(revision,"^local-hospital-v[0-9]{1,4}$"))throw new InvalidDataException("Local hospital revision must be local-hospital-v<n>");
        var share=h.GetProperty("costShare").GetDouble();
        var minimum=h.GetProperty("minimumHealSeconds").GetInt64();
        if(!double.IsFinite(share) || share<=0 || share>1 || minimum is <1 or >3600)throw new InvalidDataException("Local hospital cost share/minimum time out of range");
        if(h.GetProperty("overflow").GetString()!="die")throw new InvalidDataException("Only the documented overflow rule 'die' is implemented");
        return new(revision,share,minimum,h.GetProperty("seckill").GetBoolean(),h.GetProperty("speedupItems").GetBoolean(),
            h.TryGetProperty("testFixture",out var f) && f.GetBoolean());
    }
}

// Original per-unit terms used for healing (training_Training, schema 0).
public sealed record LocalHealUnit(int UnitId,int Tier,double HealTime,long Food,long Wood,long Stone,long Gold,long Power);
// Costs per unit frozen into a job (ceil(original x CostShare) per resource).
public sealed record LocalHealCost(long Food,long Wood,long Stone,long Gold)
{
    public static LocalHealCost operator*(LocalHealCost c,long n)=>new(checked(c.Food*n),checked(c.Wood*n),checked(c.Stone*n),checked(c.Gold*n));
    public static LocalHealCost operator+(LocalHealCost a,LocalHealCost b)=>new(checked(a.Food+b.Food),checked(a.Wood+b.Wood),checked(a.Stone+b.Stone),checked(a.Gold+b.Gold));
    public IEnumerable<(string Kind,long Amount)> Items()=>[("food",Food),("wood",Wood),("stone",Stone),("gold",Gold)];
}

public sealed class LocalHospitalRules
{
    public const int HospitalBuildingType=14;
    // buffcount_BuffCount: Heal_Speed 2102; BuffHandler.GetBuffHospitalCapcity reads 12013.
    public const int HealSpeedBuff=2102,HospitalCapacityBuff=12013;
    public LocalHospitalSettings Settings {get;}
    public string Revision=>Settings.Revision;
    public IReadOnlyDictionary<int,LocalHealUnit> Units {get;}
    public IReadOnlyDictionary<int,long> Capacity {get;}          // hospital_Training schema 0: level -> Capacity
    public IReadOnlyDictionary<int,long> SpeedupItems {get;}      // item id -> seconds (OpType 3, Target 1 All / 5 Healing)
    public LocalSeckillPricing Pricing {get;}

    public LocalHospitalRules(VerifiedNativeRuleInput input,LocalHospitalSettings settings)
        :this(name=>input.Table(name),settings)
    {
        if(input.CatalogSha256!=VerifiedNativeRuleInput.OriginalCatalogSha256)throw new InvalidDataException("Pinned original catalogue required");
    }
    public LocalHospitalRules(Func<string,Dictionary<string,JsonElement>[]> table,LocalHospitalSettings settings)
    {
        Settings=settings;
        var units=new Dictionary<int,LocalHealUnit>();
        foreach(var r in table("training_Training").Where(r=>r["Schema"].GetInt64()==0))
        {
            long n(string k)=>r[k].GetInt64();
            var heal=r["HealTime"].GetDouble();var id=r["Id"].GetInt32();
            if(!double.IsFinite(heal) || heal<0 || heal>86400 || new[]{"Food","Wood","Stone","Coin"}.Any(k=>n(k)<0) || n("Power")<0)
                throw new InvalidDataException("Unexpected original training row "+id);
            units.Add(id,new(id,r["Tier"].GetInt32(),heal,n("Food"),n("Wood"),n("Stone"),n("Coin"),n("Power")));
        }
        if(units.GetValueOrDefault(1) is not {HealTime:0,Food:50,Wood:50,Power:1} || units.GetValueOrDefault(5) is not {HealTime:1,Food:100,Wood:100})
            throw new InvalidDataException("Original T1/T2 infantry healing terms differ");
        Units=units;
        var capacity=new Dictionary<int,long>();
        foreach(var r in table("hospital_Training").Where(r=>r["Schema"].GetInt64()==0))
        {
            var level=r["Level"].GetInt32();var cap=r["Capacity"].GetInt64();
            if(level<1 || cap<1 || !capacity.TryAdd(level,cap))throw new InvalidDataException("Unexpected original hospital capacity row");
        }
        // The building function table must name the same values (client UI source).
        foreach(var r in table("buildingfunction_hospital"))
            if(capacity.GetValueOrDefault(r["Level"].GetInt32())!=r["ArmyCnt"].GetInt64())throw new InvalidDataException("Hospital capacity tables disagree");
        if(capacity.Count!=25 || capacity[1]!=7500 || capacity[25]!=75000)throw new InvalidDataException("Original hospital capacity table changed");
        Capacity=capacity;
        var items=new Dictionary<int,long>();
        foreach(var r in table("items_items"))
        {
            if(r["OpType"].GetInt32()!=3 || r["SubType"].GetInt32()!=3)continue;
            var target=r["Target"].GetInt32();if(target is not (1 or 5))continue;
            var seconds=r["OpValue"].GetInt64();if(seconds<=0)throw new InvalidDataException("Unexpected original speedup item");
            items.Add(r["ID"].GetInt32(),seconds);
        }
        foreach(var id in Enumerable.Range(91,10))if(!items.ContainsKey(id))throw new InvalidDataException("Original healing speedup items 91-100 required");
        if(items[91]!=60 || items[100]!=86400 || items[34]!=60)throw new InvalidDataException("Original speedup item values changed");
        SpeedupItems=items;
        Pricing=new LocalSeckillPricing(table("autobuy_Building"));
    }

    public bool IsUnit(int unit)=>Units.ContainsKey(unit);
    // Client HealingHandler.GetHealingResCost (proto 22): 0.4 x training cost,
    // rounded up. Own interpretation: rounded per unit, multiplied by the count.
    public LocalHealCost CostPerUnit(int unit)
    {
        var u=Units[unit];long c(long v)=>checked((long)Math.Ceiling(v*Settings.CostShare-1e-9));
        return new(c(u.Food),c(u.Wood),c(u.Stone),c(u.Gold));
    }
    // Client GetHealingCost (proto 28): Time = sum(HealTime x count), then
    // ceil(Time / (1 + Heal_Speed)) seconds. Own minimum: MinimumHealSeconds.
    public (long BaseMs,long Ms) Duration(IEnumerable<(int Unit,long Count)> units,double healSpeed)
    {
        var seconds=0.0;foreach(var (unit,count) in units)seconds+=Units[unit].HealTime*count;
        var baseSeconds=Math.Max(Settings.MinimumHealSeconds,(long)Math.Ceiling(seconds-1e-9));
        var buffed=healSpeed>0?Math.Max(Settings.MinimumHealSeconds,(long)Math.Ceiling(seconds*(1.0/(1.0+healSpeed))-1e-9)):baseSeconds;
        return(checked(baseSeconds*1000),checked(buffed*1000));
    }
    // Client HealingHandler.GetHospitalTotalCapacity (proto 9):
    // floor(sum Capacity(level) x (1 + hospital capacity buff) + 0.5).
    public long TotalCapacity(IEnumerable<int> hospitalLevels,double buff)
    {
        long sum=0;foreach(var level in hospitalLevels)sum=checked(sum+Capacity.GetValueOrDefault(level));
        return buff==0?sum:checked((long)Math.Floor(sum*(1+buff)+0.5));
    }
    public long ReductionMs(IEnumerable<(int Id,long Count)> items)
    {
        long total=0;var seen=new HashSet<int>();
        foreach(var (id,count) in items)
        {
            if(count<=0 || !seen.Add(id) || !SpeedupItems.TryGetValue(id,out var seconds))throw new InvalidDataException("Item is not an admitted healing speedup");
            total=checked(total+checked(seconds*count*1000));
        }
        if(total<=0)throw new InvalidDataException("Nonempty speedup consumption required");
        return total;
    }
    // Instant price (client GetHealingCost secPrice): time price of the buffed
    // duration plus the original resource price of every shortfall.
    public long InstantGems(long seconds,IReadOnlyDictionary<string,long> shortfall)
    {
        long gems=0;
        foreach(var (kind,missing) in shortfall.OrderBy(p=>LocalSeckillPricing.ResourceSubType(p.Key)))
            if(missing>0)gems=checked(gems+Pricing.Price(LocalSeckillPricing.TypeResource,LocalSeckillPricing.ResourceSubType(kind),missing));
        return checked(gems+Pricing.Price(LocalSeckillPricing.TypeSpeedup,LocalSeckillPricing.SubTypeSpeedupCommon,seconds));
    }
}
