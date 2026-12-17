using System.Text.Json;
using System.Text.RegularExpressions;

// Own rule local-quests-v1 (docs/local-rules/quests.md). Quest rows, conditions,
// chains (NextID), scores and rewards are the original 1.1.12.20 tables
// quests_Strategic / quests_Quest / quests_DailyQuest / dailyquest_Chest /
// rewards_Rewards. Visibility, daily selection/reset and the mapping of condition
// types to server state are our own documented decisions. No Rok.Quests type is used.
public sealed record LocalQuestSettings(string Revision,int DailyResetUtcHour,bool AchieveUnsupported,int[] DailyTierMinHall,int ProgressPushMs)
{
    public static LocalQuestSettings? Load(JsonElement root)
    {
        if(!root.TryGetProperty("quests",out var q) || !q.GetProperty("enabled").GetBoolean())return null;
        var revision=q.GetProperty("revision").GetString()??"";
        if(!Regex.IsMatch(revision,"^local-quests-v[0-9]{1,4}$"))throw new InvalidDataException("Local quest revision must be local-quests-v<n>");
        var hour=q.GetProperty("dailyResetUtcHour").GetInt32();
        if(hour is <0 or >23)throw new InvalidDataException("dailyResetUtcHour must be 0..23");
        var unsupported=q.GetProperty("unsupportedConditions").GetString() switch
        {
            "block"=>false,"achieved"=>true,
            _=>throw new InvalidDataException("unsupportedConditions must be block or achieved")
        };
        var tiers=q.GetProperty("dailyTierMinHall").EnumerateArray().Select(x=>x.GetInt32()).ToArray();
        if(tiers.Length!=5 || tiers[0]!=1 || tiers.Zip(tiers.Skip(1)).Any(p=>p.Second<=p.First) || tiers[^1]>25)
            throw new InvalidDataException("dailyTierMinHall must be five ascending Hall levels starting at 1");
        var push=q.GetProperty("progressPushMs").GetInt32();
        if(push is <500 or >60000)throw new InvalidDataException("progressPushMs must be 500..60000");
        return new(revision,hour,unsupported,tiers,push);
    }
}

public enum LocalQuestKind{Strategic=1,Normal=2,Daily=3,Chest=4}
public sealed record LocalQuestReward(int Type,int SubType,long Value);
public sealed record LocalQuestDefinition(LocalQuestKind Kind,int Id,int Condition,long Param1,long Param2,long Require,int RewardId,
    IReadOnlyList<LocalQuestReward> Rewards,int Score,int Tier,int NextId,long Order);
public sealed record LocalDailyChest(int Id,int Level,int Score,int RewardId,IReadOnlyList<LocalQuestReward> Rewards);

public sealed class LocalQuestRules
{
    // Condition types mapped to server state or to the local event journal (see quests.md).
    // Condition 1 (AttackBarbarian) only with local-combat-v1 switched on.
    public static readonly IReadOnlySet<int> Supported=new HashSet<int>(new[]{6,7,8,9,10,11,12,13,14,15,16,17,18,19,20,29,30,33,34,36,42,78,79}
        .Concat(LocalCombatSettings.Current is not null?new[]{1}:[]));
    // Set when the local quest store runs; the inventory continuation rule compares
    // a recorded reward with the original table when the revision is still active.
    public static LocalQuestRules? Active { get; set; }

    public LocalQuestSettings Settings { get; }
    public string Revision=>Settings.Revision;
    public IReadOnlyDictionary<int,LocalQuestDefinition> Strategic { get; }
    public IReadOnlyList<int> StrategicChain { get; }
    public IReadOnlyDictionary<int,LocalQuestDefinition> Normal { get; }
    // Normal quests grouped by (ConditionType,Param1), ordered by Param2, Require, ID.
    public IReadOnlyList<LocalQuestDefinition[]> NormalGroups { get; }
    public IReadOnlyDictionary<int,LocalQuestDefinition> Daily { get; }
    public IReadOnlyList<LocalQuestDefinition[]> DailyTiers { get; }
    public IReadOnlyDictionary<int,LocalDailyChest[]> ChestsByLevel { get; }
    public IReadOnlyDictionary<int,LocalDailyChest> Chests { get; }
    public IReadOnlyDictionary<int,int> UnitTypes { get; }

    private LocalQuestRules(LocalQuestSettings settings,Dictionary<int,LocalQuestDefinition> strategic,int[] chain,
        Dictionary<int,LocalQuestDefinition> normal,LocalQuestDefinition[][] groups,Dictionary<int,LocalQuestDefinition> daily,
        LocalQuestDefinition[][] tiers,Dictionary<int,LocalDailyChest[]> chests,Dictionary<int,int> units)
    {
        Settings=settings;Strategic=strategic;StrategicChain=chain;Normal=normal;NormalGroups=groups;Daily=daily;DailyTiers=tiers;
        ChestsByLevel=chests;Chests=chests.Values.SelectMany(c=>c).ToDictionary(c=>c.Id);UnitTypes=units;
    }

    public LocalQuestDefinition? Find(int id)=>Strategic.GetValueOrDefault(id)??Normal.GetValueOrDefault(id)??Daily.GetValueOrDefault(id);
    public LocalQuestDefinition[] DailyTier(int hall)
    {
        var tier=0;
        for(var i=0;i<Settings.DailyTierMinHall.Length;i++)if(hall>=Settings.DailyTierMinHall[i])tier=i;
        return DailyTiers[tier];
    }
    public LocalDailyChest[] ChestsFor(int hall)=>ChestsByLevel[Math.Clamp(hall,1,ChestsByLevel.Keys.Max())];

    private static long N(Dictionary<string,JsonElement> row,string key)
    {
        var v=row[key];
        if(v.ValueKind!=JsonValueKind.Number)throw new InvalidDataException("Numeric original field required: "+key);
        return v.TryGetInt64(out var n)?n:checked((long)v.GetDouble());
    }

    public static LocalQuestRules FromTables(Func<string,IEnumerable<Dictionary<string,JsonElement>>> table,LocalQuestSettings settings)
    {
        var rewards=new Dictionary<int,List<LocalQuestReward>>();
        foreach(var r in table("rewards_Rewards"))
        {
            var id=(int)N(r,"ID");
            if(!rewards.TryGetValue(id,out var list))rewards[id]=list=[];
            list.Add(new((int)N(r,"Type"),(int)N(r,"SubType"),N(r,"Value")));
        }
        IReadOnlyList<LocalQuestReward> Rewards(long id)
        {
            if(id==0)return Array.Empty<LocalQuestReward>();
            if(!rewards.TryGetValue((int)id,out var list) || list.Count==0)throw new InvalidDataException("Original reward rows absent: "+id);
            if(list.Any(x=>x.Type is not (1 or 2 or 3) || x.Value<=0 || x.Type==1 && x.SubType is <1 or >5))
                throw new InvalidDataException("Unadmitted original reward type in "+id);
            return list.AsReadOnly();
        }
        // Main quests: one chain from the lowest Order following NextID until 0.
        var strategic=table("quests_Strategic").Where(r=>N(r,"Schema")==0).Select(r=>new LocalQuestDefinition(LocalQuestKind.Strategic,
            (int)N(r,"ID"),(int)N(r,"ConditionType"),N(r,"Param1"),N(r,"Param2"),N(r,"Require"),(int)N(r,"RewardID"),Rewards(N(r,"RewardID")),
            0,0,(int)N(r,"NextID"),N(r,"Order"))).ToDictionary(q=>q.Id);
        if(strategic.Count==0)throw new InvalidDataException("Original main quests required");
        var chain=new List<int>();var seen=new HashSet<int>();
        for(var id=strategic.Values.MinBy(q=>q.Order)!.Id;id!=0;id=strategic[id].NextId)
        {
            if(!strategic.ContainsKey(id) || !seen.Add(id))throw new InvalidDataException("Main quest chain broken at "+id);
            chain.Add(id);
        }
        // Side quests: ConditionType 0 / RewardID 0 rows are list headers without a task.
        var normal=table("quests_Quest").Where(r=>N(r,"Schema")==0 && N(r,"ConditionType")!=0 && N(r,"RewardID")!=0)
            .Select(r=>new LocalQuestDefinition(LocalQuestKind.Normal,(int)N(r,"ID"),(int)N(r,"ConditionType"),N(r,"Param1"),N(r,"Param2"),
                N(r,"Require"),(int)N(r,"RewardID"),Rewards(N(r,"RewardID")),0,0,0,N(r,"Order1"))).ToDictionary(q=>q.Id);
        if(normal.Count==0 || normal.Values.Any(q=>q.Rewards.Any(x=>x.Type==3)))throw new InvalidDataException("Original side quests with resource/item rewards required");
        var groups=normal.Values.GroupBy(q=>(q.Condition,q.Param1)).OrderBy(g=>g.Key.Condition).ThenBy(g=>g.Key.Param1)
            .Select(g=>g.OrderBy(q=>q.Param2).ThenBy(q=>q.Require).ThenBy(q=>q.Id).ToArray()).ToArray();
        // Daily objectives: the original table lists five blocks; a block ends with its
        // New=1 rows. Discard=1 rows are not offered.
        var tiers=new List<List<LocalQuestDefinition>>{new()};var previousNew=false;
        foreach(var r in table("quests_DailyQuest").Where(r=>N(r,"Schema")==0))
        {
            var isNew=N(r,"New")==1;
            if(previousNew && !isNew)tiers.Add([]);
            previousNew=isNew;
            if(N(r,"Discard")!=0)continue;
            tiers[^1].Add(new(LocalQuestKind.Daily,(int)N(r,"ID"),(int)N(r,"ConditionType"),N(r,"Param1"),N(r,"Param2"),N(r,"Require"),
                (int)N(r,"RewardID"),Rewards(N(r,"RewardID")),(int)N(r,"Score"),tiers.Count,0,N(r,"Order")));
        }
        if(tiers.Count!=5 || tiers.Any(t=>t.Count==0))throw new InvalidDataException("Five original daily objective blocks required");
        var daily=tiers.SelectMany(t=>t).ToDictionary(q=>q.Id);
        // Chests: per Hall level the first five rows (scores 20..100); the second set is UseNext2.
        var chests=table("dailyquest_Chest").Where(r=>N(r,"Schema")==0).GroupBy(r=>(int)N(r,"Level")).ToDictionary(g=>g.Key,
            g=>g.OrderBy(r=>N(r,"ID")).Take(5).Select(r=>new LocalDailyChest((int)N(r,"ID"),g.Key,(int)N(r,"Score"),(int)N(r,"RewardId"),Rewards(N(r,"RewardId")))).ToArray());
        if(!chests.Keys.Order().SequenceEqual(Enumerable.Range(1,25)) ||
           chests.Values.Any(c=>!c.Select(x=>x.Score).SequenceEqual(new[]{20,40,60,80,100}) || c.Any(x=>x.Rewards.Any(r=>r.Type==3))))
            throw new InvalidDataException("Original daily chests 20..100 for Hall 1..25 required");
        var units=table("training_Training").Where(r=>N(r,"Schema")==0).ToDictionary(r=>(int)N(r,"Id"),r=>(int)N(r,"Type"));
        var ids=strategic.Keys.Concat(normal.Keys).Concat(daily.Keys).ToArray();
        if(ids.Distinct().Count()!=ids.Length)throw new InvalidDataException("Quest identifiers must be unique across main/side/daily");
        return new(settings,strategic,chain.ToArray(),normal,groups,daily,tiers.Select(t=>t.ToArray()).ToArray(),chests,units);
    }

    public static LocalQuestRules LoadCatalogue(string path,LocalQuestSettings settings)
    {
        using var doc=JsonDocument.Parse(File.ReadAllBytes(path));
        var tables=doc.RootElement.GetProperty("tables").EnumerateArray().ToDictionary(t=>t.GetProperty("name").GetString()!,t=>t,StringComparer.Ordinal);
        IEnumerable<Dictionary<string,JsonElement>> Table(string name)
        {
            var t=tables[name];var columns=t.GetProperty("columns").EnumerateArray().Select(c=>c.GetProperty("name").GetString()!).ToArray();
            return t.GetProperty("rows").EnumerateArray().Select(row=>columns.Select((c,i)=>(c,v:row[i].Clone())).ToDictionary(x=>x.c,x=>x.v)).ToArray();
        }
        return FromTables(Table,settings);
    }
}

// Owned server state for one character at one moment. Counters come from the
// local event journal; everything else is read directly from the game tables.
public sealed class LocalQuestState
{
    public sealed record Building(int Type,int Level,int State);
    public sealed record Event(string Kind,long Sub,long Amount,long Ms);
    public List<Building> Buildings { get; }=[];
    public Dictionary<int,int> Techniques { get; }=[];
    public List<(int Level,int Star)> Heroes { get; }=[];
    public Dictionary<int,long> TroopsByUnit { get; }=[];
    public List<Event> Events { get; }=[];
    public long Power { get; set; }
    public int Hall=>Buildings.Where(b=>b.Type==1).Select(b=>b.Level).DefaultIfEmpty(1).Max();

    // Conditions 22/24/25 are served only with local-world-discovery-v1 (otherwise unchanged: not served).
    public static bool DiscoveryServed {get;set;}
    private long Count(string kind,Func<long,bool> sub,long since)=>
        Math.Max(0,Events.Where(e=>e.Kind==kind && e.Ms>=since && sub(e.Sub)).Sum(e=>e.Amount));

    // Raw progress, or null when the condition type is not served by this server.
    public long? Progress(LocalQuestDefinition q,IReadOnlyDictionary<int,int> units,long since)
    {
        bool Unit(long unit)=>q.Param1==0 || units.GetValueOrDefault((int)unit)==q.Param1;
        bool Same(long sub)=>q.Param1==0 || sub==q.Param1;
        long Troops()=>TroopsByUnit.Where(t=>q.Param1==0 || units.GetValueOrDefault(t.Key)==q.Param1).Sum(t=>t.Value);
        return q.Condition switch
        {
            // AttackBarbarian (local-combat-v1): defeated barbarians of level >= Param1 (0 = any level).
            1=>Count("barbarian-kill",s=>q.Param1==0 || s>=q.Param1,since),
            6 when q.Param1>0=>Techniques.GetValueOrDefault((int)q.Param1)>=q.Param2?1:0,
            6=>Count("research-done",_=>true,since),
            7 or 79=>Troops(),
            8 when q.Param1>0=>Buildings.Count(b=>b.Type==q.Param1 && b.Level>=q.Param2),
            8=>Count("upgrade-done",_=>true,since),
            9=>Count("harvest",Same,since),
            10=>Count("train-done",Unit,since),
            // GatherResource: resources carried home from map nodes (local marches), Param1 = resource (0 = all).
            11=>Count("gather",Same,since),
            12=>Events.Count(e=>e.Kind=="harvest" && e.Ms>=since && Same(e.Sub)),
            13 or 36=>Buildings.Count(b=>b.Type==q.Param1 && b.Level>=1 && b.State!=3),
            14=>Count("fog",_=>true,since),
            15=>Power,
            // Gacha: tavern draws of pool Param1 (1 silver, 2 gold; 0 = all) from local-commanders-v1.
            16=>Count("gacha",Same,since),
            17=>Heroes.Select(h=>(long)h.Level).DefaultIfEmpty(0).Max(),
            18=>Count("hero-skill",_=>true,since),
            19=>Heroes.Count(h=>h.Star>=q.Param1),
            20=>Count("hero-talent",_=>true,since),
            // local-world-discovery-v1: Scout (scout reports), VisitVillage, InvestigateCave.
            22 when DiscoveryServed=>Count("scout",_=>true,since),
            24 when DiscoveryServed=>Count("village",_=>true,since),
            25 when DiscoveryServed=>Count("cave",_=>true,since),
            // SendTroop: marches sent to the map (gather/station; local marches).
            29=>Count("march",_=>true,since),
            // CureTroop: units healed by local-hospital-v1 (claimed healing jobs).
            30=>Count("cure",_=>true,since),
            33=>Count("train-start",Unit,since),
            // ForgeEquipment: equipment crafted with local-equipment-v1 (all qualities).
            42=>Count("forge",_=>true,since),
            34=>Count("research-start",Same,since),
            78=>Buildings.Count(b=>b.Type==q.Param1 && (b.Level>=q.Param2 || b.State==2 && b.Level+1>=q.Param2)),
            _=>null
        };
    }
}
