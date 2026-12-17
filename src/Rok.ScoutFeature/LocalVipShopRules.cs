using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Npgsql;
using Rok.Inventory;
using Rok.Persistence;
using Rok.ProtocolInputs;

// Own rules local-vip-shop-v1 (docs/local-rules/vip-shop.md), section "vipShop" of
// config/local-game-rules.json (ROK_LOCAL_GAME_RULES). Original values come from
// vip_VIP (FreeGiftReward, PackageID, BlackMarketUnlock, boni), rewards_Rewards,
// buffcount_BuffCount and items_items. The VIP-shop catalogue, the black-market
// pool, the roulette wheel and all refresh windows are own configured values,
// because the 1.1.12.20 client tables contain none of them.
public sealed record LocalVipShopSlot(int Slot,int Type,int SubType,long Price,int Discount,int Amount,int VipLevel,int Weight,int PriceType);
public sealed record LocalBlackMarketOffer(int Id,int Type,int SubType,long Price,int Discount,long Num,int Weight,int Special);
public sealed record LocalRouletteSlot(int Id,long Point,long Weight,string Color,int Rank);
public sealed record LocalVipReward(int Type,int SubType,long Value);

public sealed class LocalVipShopRules
{
    public const string Revision="local-vip-shop-v1";
    public const string BuffSourceKey="vip";
    public const int GemCurrency=5,SpecialPointCurrency=15,NormalPointCurrency=0;
    public static LocalVipShopRules? Current {get;private set;}
    public bool FreeChest {get;}
    public bool PremiumPackages {get;}
    public bool BuffsEnabled {get;}
    public bool ShopEnabled {get;}
    public bool BlackMarketEnabled {get;}
    public bool RouletteEnabled {get;}
    public long ShopRefreshSeconds {get;}
    public long BlackMarketRefreshSeconds {get;}
    public int BlackMarketOffers {get;}
    public long RoulettePrice {get;}
    public bool RouletteFreeDaily {get;}
    public int[] RouletteTimes {get;}
    public IReadOnlyList<LocalVipShopSlot> Slots {get;}
    public IReadOnlyList<LocalBlackMarketOffer> Pool {get;}
    public IReadOnlyList<LocalRouletteSlot> Wheel {get;}
    public IReadOnlyDictionary<string,int> BuffMap {get;}
    public string PolicySha256 {get;}
    private readonly LocalVipRules _vip;
    private readonly Dictionary<int,(long RowId,int FreeGift,int Package,bool BlackMarket)> _levels=[];
    private readonly Dictionary<int,LocalVipReward[]> _chests=[];
    private readonly Dictionary<int,int> _ops;
    private readonly Dictionary<int,Dictionary<string,double>> _rawBuffs=[];

    private LocalVipShopRules(JsonElement section,LocalVipRules vip,IEnumerable<Dictionary<string,JsonElement>> vipRows,
        IEnumerable<Dictionary<string,JsonElement>> rewards,IEnumerable<Dictionary<string,JsonElement>> buffCount,ISet<int> items)
    {
        _vip=vip;
        if(section.GetProperty("revision").GetString()!=Revision)throw new InvalidDataException("Unknown VIP shop revision");
        FreeChest=section.GetProperty("freeChest").GetBoolean();
        PremiumPackages=section.GetProperty("premiumPackages").GetBoolean();
        var buffs=section.GetProperty("buffs");
        BuffsEnabled=buffs.GetProperty("enabled").GetBoolean();
        _ops=buffCount.Where(r=>r["BuffId"].GetInt64()>0).GroupBy(r=>r["BuffId"].GetInt32()).ToDictionary(g=>g.Key,g=>g.First()["Op"].GetInt32());
        var rows=vipRows.Where(r=>r["Schema"].GetInt64()==0).OrderBy(r=>r["Level"].GetInt32()).ToArray();
        var numeric=rows[0].Where(p=>p.Value.ValueKind==JsonValueKind.Number).Select(p=>p.Key).ToHashSet();
        BuffMap=buffs.GetProperty("map").EnumerateObject().ToDictionary(p=>p.Name,p=>p.Value.GetInt32());
        foreach(var (column,id) in BuffMap)
            if(!numeric.Contains(column) || column is "ID" or "Level" or "VIP_Point" or "Schema" or "PackageID" or "FreeGiftReward" || !_ops.ContainsKey(id))
                throw new InvalidDataException("VIP buff mapping must name a vip_VIP bonus column and an original buffcount BuffId: "+column);
        if(BuffMap.Values.Distinct().Count()!=BuffMap.Count)throw new InvalidDataException("One VIP column per buff id");
        foreach(var r in rows)
        {
            var level=r["Level"].GetInt32();
            _levels[level]=(r["ID"].GetInt64(),r["FreeGiftReward"].GetInt32(),checked((int)r["PackageID"].GetInt64()),r["BlackMarketUnlock"].GetInt64()==1);
            _rawBuffs[level]=BuffMap.Keys.ToDictionary(k=>k,k=>r[k].GetDouble());
        }
        if(_levels.Count!=vip.MaxLevel+1)throw new InvalidDataException("vip_VIP levels differ from the VIP rule");
        var rewardRows=rewards.GroupBy(r=>r["ID"].GetInt32()).ToDictionary(g=>g.Key,g=>g.OrderBy(r=>r["DefaultSortIndex"].GetInt64())
            .Select(r=>new LocalVipReward(r["Type"].GetInt32(),r["SubType"].GetInt32(),r["Value"].GetInt64())).ToArray());
        foreach(var (level,row) in _levels)
        {
            if(!rewardRows.TryGetValue(row.FreeGift,out var chest) || chest.Length==0)throw new InvalidDataException("Original free VIP chest absent: "+row.FreeGift);
            if(chest.Any(c=>c.Value<=0 || !Admitted(c.Type,c.SubType,items)))throw new InvalidDataException("Unadmitted free VIP chest content: "+row.FreeGift);
            _chests[level]=chest;
        }
        var shop=section.GetProperty("shop");
        ShopEnabled=shop.GetProperty("enabled").GetBoolean();
        ShopRefreshSeconds=shop.GetProperty("refreshSeconds").GetInt64();
        Slots=shop.GetProperty("slots").EnumerateArray().Select(s=>new LocalVipShopSlot(s.GetProperty("slot").GetInt32(),s.GetProperty("type").GetInt32(),
            s.GetProperty("subType").GetInt32(),s.GetProperty("price").GetInt64(),s.GetProperty("discount").GetInt32(),s.GetProperty("amount").GetInt32(),
            s.GetProperty("vipLevel").GetInt32(),s.GetProperty("weight").GetInt32(),s.GetProperty("priceType").GetInt32())).ToArray();
        if(ShopRefreshSeconds<60 || Slots.Count==0 || Slots.Select(s=>s.Slot).Distinct().Count()!=Slots.Count ||
           Slots.Any(s=>s.Slot<=0 || s.Price<=0 || s.Price>int.MaxValue || s.Amount<=0 || s.VipLevel<0 || s.VipLevel>vip.MaxLevel ||
               s.PriceType!=GemCurrency || !Admitted(s.Type,s.SubType,items)))
            throw new InvalidDataException("VIP shop slots: unique slot, gem price, stock, VIP level and original item/resource required");
        var market=section.GetProperty("blackMarket");
        BlackMarketEnabled=market.GetProperty("enabled").GetBoolean();
        BlackMarketRefreshSeconds=market.GetProperty("refreshSeconds").GetInt64();
        BlackMarketOffers=market.GetProperty("offers").GetInt32();
        Pool=market.GetProperty("pool").EnumerateArray().Select(s=>new LocalBlackMarketOffer(s.GetProperty("id").GetInt32(),s.GetProperty("type").GetInt32(),
            s.GetProperty("subType").GetInt32(),s.GetProperty("price").GetInt64(),s.GetProperty("discount").GetInt32(),s.GetProperty("num").GetInt64(),
            s.GetProperty("weight").GetInt32(),s.GetProperty("special").GetInt32())).ToArray();
        if(BlackMarketRefreshSeconds<60 || BlackMarketOffers<=0 || BlackMarketOffers>Pool.Count || Pool.Select(p=>p.Id).Distinct().Count()!=Pool.Count ||
           Pool.Any(p=>p.Id<=0 || p.Price<=0 || p.Num<=0 || p.Weight<=0 || !Admitted(p.Type,p.SubType,items)))
            throw new InvalidDataException("Black market pool: unique ids, positive price/stock/weight and original content required");
        var wheel=section.GetProperty("roulette");
        RouletteEnabled=wheel.GetProperty("enabled").GetBoolean();
        RoulettePrice=wheel.GetProperty("price").GetInt64();
        RouletteFreeDaily=wheel.GetProperty("freeDaily").GetBoolean();
        RouletteTimes=wheel.GetProperty("times").EnumerateArray().Select(t=>t.GetInt32()).ToArray();
        Wheel=wheel.GetProperty("slots").EnumerateArray().Select(s=>new LocalRouletteSlot(s.GetProperty("id").GetInt32(),s.GetProperty("point").GetInt64(),
            s.GetProperty("weight").GetInt64(),s.GetProperty("color").GetString()??"",s.GetProperty("rank").GetInt32())).ToArray();
        // The original SVIPTurntablePage has exactly eight wheel items.
        if(RoulettePrice<=0 || Wheel.Count!=8 || Wheel.Select(w=>w.Id).Distinct().Count()!=8 || Wheel.Any(w=>w.Point<=0 || w.Weight<=0) ||
           Wheel.Sum(w=>w.Weight)>int.MaxValue || RouletteTimes.Length==0 || RouletteTimes.Any(t=>t is <1 or >50) || RouletteTimes.Distinct().Count()!=RouletteTimes.Length)
            throw new InvalidDataException("Roulette: positive price, eight weighted slots and 1..50 spin counts required");
        PolicySha256=NativeItemDocumentCodec.Hash(NativeItemContinuationStore.Canonical(section));
    }
    private static bool Admitted(int type,int subType,ISet<int> items)=>type==2 && items.Contains(subType) || type==1 && subType is >=1 and <=5;

    public static LocalVipShopRules? Load(string? path,VerifiedNativeRuleInput input,LocalVipRules? vip)
    {
        if(string.IsNullOrWhiteSpace(path))return null;
        using var doc=JsonDocument.Parse(File.ReadAllBytes(path));
        if(!doc.RootElement.TryGetProperty("vipShop",out var section) || !section.GetProperty("enabled").GetBoolean())return null;
        return FromSection(section.Clone(),vip??throw new InvalidDataException("local-vip-shop-v1 requires the local-vip-v1 section"),
            input.Table("vip_VIP"),input.Table("rewards_Rewards"),input.Table("buffcount_BuffCount"),input.Table("items_items").Select(r=>r["ID"].GetInt32()).ToHashSet());
    }
    public static LocalVipShopRules FromSection(JsonElement section,LocalVipRules vip,IEnumerable<Dictionary<string,JsonElement>> vipRows,
        IEnumerable<Dictionary<string,JsonElement>> rewards,IEnumerable<Dictionary<string,JsonElement>> buffCount,ISet<int> items)
        =>new(section,vip,vipRows,rewards,buffCount,items);
    public static void Install(LocalVipShopRules? rules)
    {
        Current=rules;
        // Bonus source for the central LocalBuffs view (build/research/training time).
        LocalBuffs.ConfigureExtra(rules is {BuffsEnabled:true}?rules.BuffEntries:null);
    }

    public LocalVipRules Vip=>_vip;
    public int Level(long points)=>_vip.LevelFor(points).Level;
    public bool BlackMarketUnlocked(long points)=>_levels[Level(points)].BlackMarket;
    // SVIP: the original client opens black market and wheel only at the maximum
    // level; vip_VIP.BlackMarketUnlock marks exactly that row.
    public bool SvipActive(long points)=>(BlackMarketEnabled || RouletteEnabled) && BlackMarketUnlocked(points);
    // Own rule: NormalPoint = VIP points beyond the last vip_VIP threshold minus spins paid.
    public long NormalPoints(long points,long spent)=>Math.Max(0,checked(points-_vip.LevelFor(long.MaxValue).Points-spent));
    public LocalVipReward[] FreeChestFor(long points)=>_chests[Level(points)];
    public IReadOnlyDictionary<int,int> PremiumPackageIds=>_levels.ToDictionary(l=>l.Key,l=>l.Value.Package);

    // Fixed UTC windows of the given length; Next is the end of the current one.
    public static long PeriodStart(long seconds,long nowMs){var span=checked(seconds*1000);return nowMs-nowMs%span;}
    public static long PeriodEnd(long seconds,long nowMs)=>checked(PeriodStart(seconds,nowMs)+seconds*1000);

    // Black market offer set of one character and window: deterministic weighted
    // draw without replacement (seed = SHA-256 of policy, character and window).
    public IReadOnlyList<LocalBlackMarketOffer> Offers(long character,long periodMs)
    {
        var seed=SHA256.HashData(Encoding.UTF8.GetBytes(PolicySha256+"|"+character+"|"+periodMs));
        var pool=Pool.ToList();var result=new List<LocalBlackMarketOffer>();var n=0;
        while(result.Count<BlackMarketOffers)
        {
            var block=SHA256.HashData(seed.Concat(BitConverter.GetBytes(n++)).ToArray());
            var roll=(long)(BitConverter.ToUInt64(block,0)%(ulong)pool.Sum(p=>(long)p.Weight));
            var pick=pool.First(p=>(roll-=p.Weight)<0);
            result.Add(pick);pool.Remove(pick);
        }
        return result.OrderBy(o=>o.Id).ToArray();
    }
    // Uniform roll in [0, total weight); the slot whose weight band contains it wins.
    public long RandomRoll()=>RandomNumberGenerator.GetInt32(checked((int)Wheel.Sum(w=>w.Weight)));
    public LocalRouletteSlot SpinAt(long roll)
    {
        if(roll<0 || roll>=Wheel.Sum(w=>w.Weight))throw new ArgumentOutOfRangeException(nameof(roll));
        return Wheel.First(w=>(roll-=w.Weight)<0);
    }

    // VIP boni of the stored VIP level as LocalBuffs entries (Source "vip";
    // TechniqueType carries the VIP level for the BuffNtf key "vip.<level>").
    public IReadOnlyList<LocalBuffEntry> BuffEntriesFor(long points)
    {
        var level=Level(points);var row=_levels[level];
        return BuffMap.OrderBy(m=>m.Value).Where(m=>_rawBuffs[level][m.Key]>0)
            .Select(m=>new LocalBuffEntry(m.Value,_rawBuffs[level][m.Key],_ops[m.Value],level,level,row.RowId){Source=BuffSourceKey}).ToArray();
    }
    public IEnumerable<LocalBuffEntry> BuffEntries(NpgsqlConnection db,NpgsqlTransaction? tx,long character)
    {
        using(var c=new NpgsqlCommand("SELECT to_regclass('local_vip_v1_state') IS NOT NULL",db,tx))
            if(c.ExecuteScalar() is not true)return [];
        using var q=new NpgsqlCommand("SELECT vip_points FROM local_vip_v1_state WHERE character_id=$1",db,tx);
        q.Parameters.AddWithValue(character);
        return q.ExecuteScalar() is long points?BuffEntriesFor(points):[];
    }
    public Dictionary<string,object?>[] BuffNodes(long points)=>BuffEntriesFor(points).Select(e=>new Dictionary<string,object?>
    {
        ["Key"]=BuffSourceKey+"."+e.TechniqueType.ToString(System.Globalization.CultureInfo.InvariantCulture),
        ["Op"]=e.Op,["Type"]=e.BuffType,["Vf"]=e.Value,["Expire"]=0L
    }).ToArray();
}

// local-item-shop-v1: the original shop list (ApiShopExtListAck) from all
// shop_shop rows, and gem purchases of every Schema-0 row through API 101
// with its RealPrice. Quotes of the older sourced families stay authoritative.
public sealed class LocalItemShopCatalog
{
    public const string Revision="local-item-shop-v1";
    public string PolicySha256 {get;}
    public IReadOnlyList<Dictionary<string,object?>> ExtList {get;}
    private readonly Dictionary<int,NativeShopQuote> _quotes=[];
    public IReadOnlyCollection<NativeShopQuote> Quotes=>_quotes.Values;
    public LocalItemShopCatalog(VerifiedNativeRuleInput input)
        :this(input.Table("shop_shop"),input.Table("items_items"),input.CatalogSha256) { }
    public LocalItemShopCatalog(IEnumerable<Dictionary<string,JsonElement>> shop,IEnumerable<Dictionary<string,JsonElement>> itemRows,string catalogSha256)
    {
        PolicySha256=NativeItemDocumentCodec.Hash(NativeItemContinuationStore.Canonical(JsonSerializer.SerializeToElement(
            new{revision=Revision,schema=0,price="RealPrice",inShop=1})));
        var items=itemRows.ToDictionary(r=>r["ID"].GetInt32());
        var rows=shop.ToArray();
        ExtList=rows.Select(r=>new Dictionary<string,object?>
        {
            ["ItemId"]=r["ID"].GetInt32(),["InShop"]=r["InShop"].GetInt64()==1,["ShopPage"]=r["ShopPage"].GetInt32(),
            ["OriPrice"]=r["OriPrice"].GetInt64(),["Discount"]=r["Discount"].GetString()??"",["RealPrice"]=r["RealPrice"].GetInt64(),
            ["DisplayOrder"]=r["DisplayOrder"].GetInt32(),["Schema"]=r["Schema"].GetInt32()
        }).ToArray();
        static string RowHash(Dictionary<string,JsonElement> row)=>NativeItemDocumentCodec.Hash(NativeItemContinuationStore.Canonical(JsonSerializer.SerializeToElement(row)));
        foreach(var r in rows.Where(r=>r["Schema"].GetInt64()==0 && r["InShop"].GetInt64()==1))
        {
            var id=r["ID"].GetInt32();var price=r["RealPrice"].GetInt64();
            if(!items.TryGetValue(id,out var item) || item["ItemID"].GetString()!=r["ItemID"].GetString() || price<=0)
                throw new InvalidDataException("Original shop row without matching item: "+id);
            _quotes.Add(id,new(id,item["ItemID"].GetString()!,0,price,0,catalogSha256,RowHash(r),RowHash(item),Revision,PolicySha256));
        }
    }
    public NativeShopQuote? Find(int id)=>_quotes.GetValueOrDefault(id);
}
