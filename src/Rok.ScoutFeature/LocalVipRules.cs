using System.Text.Json;

// local-vip-v1 (own rule on original tables, docs/local-rules/shop-vip.md):
// VIP level = highest vip_VIP row (Schema 0) whose VIP_Point <= VIP points.
// Daily free points = vip_VIP_point[min(consecutive login days, last Day)].
// VIP point items = items_items OpType 23 (OpValue points per item).
// Buffs(level) is the central query for VIP boni; no game system applies
// them yet (each consumer needs its own documented integration).
public sealed class LocalVipRules
{
    public const string Revision="local-vip-v1";
    public sealed record VipLevel(int Level,long Points,int FreeGiftReward,IReadOnlyDictionary<string,double> Buffs);
    private static readonly HashSet<string> NotBuffs=["ID","ZoneX","Level","VIP_Point","Schema","PackageID","FreeGiftReward","enabled_time","price_id",
        "VoucherGiftNum","VoucherAchieveNum","VoucherGiftUnlock"];
    private readonly VipLevel[] _levels;
    private readonly SortedDictionary<int,long> _daily;
    public IReadOnlyDictionary<int,long> PointItems {get;}
    public bool DailyPoints {get;}
    public bool ItemPoints {get;}
    public LocalVipRules(IEnumerable<Dictionary<string,JsonElement>> vip,IEnumerable<Dictionary<string,JsonElement>> daily,
        IEnumerable<Dictionary<string,JsonElement>> items,bool dailyPoints,bool itemPoints)
    {
        DailyPoints=dailyPoints;ItemPoints=itemPoints;
        _levels=vip.Where(r=>r["Schema"].GetInt64()==0).OrderBy(r=>r["Level"].GetInt32()).Select(r=>new VipLevel(r["Level"].GetInt32(),r["VIP_Point"].GetInt64(),
            r["FreeGiftReward"].GetInt32(),r.Where(p=>!NotBuffs.Contains(p.Key) && p.Value.ValueKind==JsonValueKind.Number)
                .ToDictionary(p=>p.Key,p=>p.Value.GetDouble()))).ToArray();
        if(_levels.Length==0 || _levels[0].Level!=0 || _levels[0].Points!=0 || _levels.Select(l=>l.Level).Distinct().Count()!=_levels.Length ||
           _levels.Zip(_levels.Skip(1)).Any(p=>p.First.Points>=p.Second.Points || p.Second.Level!=p.First.Level+1))
            throw new InvalidDataException("Original ascending vip_VIP levels from 0 required");
        _daily=new(daily.ToDictionary(r=>r["Day"].GetInt32(),r=>r["Point"].GetInt64()));
        if(_daily.Count==0 || _daily.Keys.First()!=1 || _daily.Values.Any(v=>v<=0))throw new InvalidDataException("Original vip_VIP_point days required");
        // OpType 23 (151-160) and the "_OPEN" variants OpType 27 (191-200): both default ApiUseItemReq -> ApiVipNtf
        // in the client bag (ItemHandler UseCurItem default branch, feature/troops-items); OpValue = VIP points.
        PointItems=items.Where(r=>r["OpType"].GetInt64() is 23 or 27 && r["OpValue"].GetInt64()>0 && r["Use"].GetInt64()==1).ToDictionary(r=>r["ID"].GetInt32(),r=>r["OpValue"].GetInt64());
    }
    public VipLevel LevelFor(long points)=>_levels.Last(l=>l.Points<=points);
    public int MaxLevel=>_levels[^1].Level;
    public long DailyPointsFor(int consecutiveDays)=>_daily.Last(d=>d.Key<=Math.Max(1,consecutiveDays)).Value;
    // Central buff query (e.g. "BuildingSpeed", "ResearchSpeed", "FoodBoost").
    public IReadOnlyDictionary<string,double> Buffs(long points)=>LevelFor(points).Buffs;
    public double Buff(long points,string key)=>LevelFor(points).Buffs.GetValueOrDefault(key);
}
