using System.Text.Json;

// Own documented rules local-speedup-v1 (docs/local-rules/speedups.md): speedup
// items and gem completion for running jobs, cancel with refund. Read from the
// same file as LocalGameRules (ROK_LOCAL_GAME_RULES, section "speedups"). A
// missing section or "enabled": false keeps the previous server behavior.
public sealed record LocalSpeedupPolicy(bool ItemOverflowForfeit,bool BuildingItems,bool TrainingItems,bool ResearchItems,
    bool SeckillRunning,bool SeckillNewBuilding,bool SeckillTraining,bool SeckillResearch,bool CancelBuilding,int CancelRefundPercent)
{
    public const string Revision="local-speedup-v1";
    public static LocalSpeedupPolicy? Current {get;private set;} = Load(Environment.GetEnvironmentVariable("ROK_LOCAL_GAME_RULES"));
    public static LocalSpeedupPolicy? Load(string? path)
    {
        if(string.IsNullOrWhiteSpace(path))return null;
        using var doc=JsonDocument.Parse(File.ReadAllBytes(path));var root=doc.RootElement;
        if(root.GetProperty("clientBuild").GetString()!="1.1.12.20")throw new InvalidDataException("Local speedup rules require client 1.1.12.20");
        if(!root.TryGetProperty("speedups",out var s) || !s.GetProperty("enabled").GetBoolean())return null;
        if(s.GetProperty("revision").GetString()!=Revision)throw new InvalidDataException("Unknown speedup revision");
        var overflow=s.GetProperty("itemOverflow").GetString();
        if(overflow is not ("forfeit" or "deny"))throw new InvalidDataException("itemOverflow must be forfeit or deny");
        var refund=s.GetProperty("cancelRefundPercent").GetInt32();
        if(refund is <0 or >100)throw new InvalidDataException("cancelRefundPercent must be 0..100");
        bool B(string name)=>s.GetProperty(name).GetBoolean();
        return new(overflow=="forfeit",B("buildingItems"),B("trainingItems"),B("researchItems"),B("seckillRunning"),
            B("seckillNewBuilding"),B("seckillTraining"),B("seckillResearch"),B("cancelBuilding"),refund);
    }
    // Component checks only.
    internal static void InstallForTest(LocalSpeedupPolicy? policy)=>Current=policy;
    public static LocalSpeedupPolicy AllForTest(int refund=50)=>new(true,true,true,true,true,true,true,true,true,refund);
}

// Original speedup item effects from items_items: OpType 3, SubType 3, OpValue
// seconds; Target (enum EnumItemSpeedupTarget) All=1, Building=2, Training=3,
// Technique=4, Healing=5. An item applies to a job of target T when its
// Target is 1 (general) or T.
public sealed class LocalSpeedupItems
{
    public const int All=1,Building=2,Training=3,Technique=4,Healing=5;
    private readonly Dictionary<int,(int Target,long Seconds)> _items=[];
    public IReadOnlyDictionary<int,(int Target,long Seconds)> Items=>_items;
    public LocalSpeedupItems(IEnumerable<Dictionary<string,JsonElement>> rows)
    {
        foreach(var r in rows)
        {
            if(r["OpType"].GetInt32()!=3 || r["SubType"].GetInt32()!=3)continue;
            var target=r["Target"].GetInt32();var seconds=r["OpValue"].GetInt64();
            if(target is <All or >Healing || seconds<=0)throw new InvalidDataException("Unknown original speedup item "+r["ID"]);
            _items.Add(r["ID"].GetInt32(),(target,seconds));
        }
        if(_items.Count==0)throw new InvalidDataException("Original speedup items required");
    }
    // Throws for unknown, foreign-target, duplicate or non-positive entries.
    public long ReductionMs(int target,IEnumerable<(int Id,long Count)> use)
    {
        long total=0;var ids=new HashSet<int>();
        foreach(var (id,count) in use)
        {
            if(count<=0 || !ids.Add(id))throw new InvalidDataException("Positive unique speedup item counts required");
            if(!_items.TryGetValue(id,out var item) || item.Target!=All && item.Target!=target)
                throw new InvalidDataException("Item "+id+" does not speed up target "+target);
            total=checked(total+checked(checked(item.Seconds*count)*1000));
        }
        if(total<=0)throw new InvalidDataException("Nonempty speedup consumption required");
        return total;
    }
}

// Built from the authenticated original tables at host start (Program.cs).
public static class LocalSpeedupRuntime
{
    public static LocalSpeedupItems? Items {get;private set;}
    public static LocalSeckillPricing? Pricing {get;private set;}
    public static void Install(LocalSpeedupPolicy? policy,Rok.ProtocolInputs.VerifiedNativeRuleInput input)
    {
        if(policy is null)return;
        Items=new(input.Table("items_items"));Pricing=new(input.Table("autobuy_Building"));
    }
    // Component checks only.
    internal static void InstallForTest(LocalSpeedupItems? items,LocalSeckillPricing? pricing){Items=items;Pricing=pricing;}
}
