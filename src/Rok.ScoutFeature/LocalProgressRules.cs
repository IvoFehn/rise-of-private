using System.Globalization;
using System.Text.Json;

// Own rules local-achievements-v1 and local-battle-pass-v1 (docs/local-rules/achievements.md).
// Read from the optional "achievements" and "battlePass" sections of ROK_LOCAL_GAME_RULES.
// Without a section (or with "enabled": false) the feature answers no API at all.
public sealed record LocalProgressLoot(int Type,int SubType,long Value);
public sealed record LocalAchievementSettings(string Revision,int PushSeconds,bool CanClaimAtLogin);
public sealed record LocalBattlePassLevelReward(int Level,LocalProgressLoot? Free,LocalProgressLoot[] Pay);
public sealed record LocalBattlePassSettings(string Revision,int SeasonIdBase,long FirstSeasonStartMs,int Weeks,int[] WeekTiers,
    int[] Classifies,IReadOnlyDictionary<int,int> PayPackages,bool HighPassBonusLevels,bool PaidTaskBonus,bool DailyExp,bool BuyLevels,
    LocalBattlePassLevelReward[] Ladder)
{
    public const long WeekMs=7L*86_400_000;
    public long SeasonMs=>checked(Weeks*WeekMs);
    // Seasons follow each other without gaps from the configured first start.
    public (int SeasonId,long Start,long End)? Season(long nowMs)
    {
        if(nowMs<FirstSeasonStartMs)return null;
        var index=(nowMs-FirstSeasonStartMs)/SeasonMs;
        var start=checked(FirstSeasonStartMs+index*SeasonMs);
        return(checked(SeasonIdBase+(int)index),start,checked(start+SeasonMs));
    }
}

public sealed record LocalProgressRules(LocalAchievementSettings? Achievements,LocalBattlePassSettings? BattlePass)
{
    public const string AchievementRevision="local-achievements-v1";
    public const string BattlePassRevision="local-battle-pass-v1";
    public bool Enabled=>Achievements is not null || BattlePass is not null;

    public static LocalProgressRules? Load(string? path)
    {
        if(string.IsNullOrWhiteSpace(path))return null;
        using var doc=JsonDocument.Parse(File.ReadAllBytes(path));
        var rules=FromRoot(doc.RootElement,Path.GetDirectoryName(Path.GetFullPath(path))!);
        return rules.Enabled?rules:null;
    }

    public static LocalProgressRules FromRoot(JsonElement root,string configDirectory)
    {
        if(root.GetProperty("clientBuild").GetString()!="1.1.12.20")throw new InvalidDataException("Local progress rules require client 1.1.12.20");
        LocalAchievementSettings? achievements=null;LocalBattlePassSettings? pass=null;
        if(root.TryGetProperty("achievements",out var a) && a.GetProperty("enabled").GetBoolean())
        {
            if(a.GetProperty("revision").GetString()!=AchievementRevision)throw new InvalidDataException("Unknown achievement rule revision");
            var push=a.GetProperty("pushSeconds").GetInt32();
            if(push is <1 or >3600)throw new InvalidDataException("Achievement push interval out of range");
            achievements=new(AchievementRevision,push,a.GetProperty("canClaimAtLogin").GetBoolean());
        }
        if(root.TryGetProperty("battlePass",out var b) && b.GetProperty("enabled").GetBoolean())
        {
            if(b.GetProperty("revision").GetString()!=BattlePassRevision)throw new InvalidDataException("Unknown battle pass rule revision");
            var start=DateTimeOffset.Parse(b.GetProperty("firstSeasonStartUtc").GetString()??"",CultureInfo.InvariantCulture,DateTimeStyles.AssumeUniversal).ToUnixTimeMilliseconds();
            var weeks=b.GetProperty("weeks").GetInt32();
            var tiers=b.GetProperty("weekTiers").EnumerateArray().Select(x=>x.GetInt32()).ToArray();
            var classifies=b.GetProperty("classifies").EnumerateArray().Select(x=>x.GetInt32()).ToArray();
            var packages=b.GetProperty("payPackages").EnumerateObject().ToDictionary(p=>int.Parse(p.Name,CultureInfo.InvariantCulture),p=>p.Value.GetInt32());
            // The original client groups weekly missions into BattlePassData.WeekNum = 5 weeks.
            if(weeks!=5 || tiers.Length!=weeks || tiers.Any(t=>t is <1 or >3) || classifies.Length is <1 or >28 ||
               classifies.Distinct().Count()!=classifies.Length || classifies.Any(c=>c is <1 or >28) ||
               packages.Values.Any(v=>v is not (2 or 3)))
                throw new InvalidDataException("Battle pass week plan or pay packages out of range");
            var ladderPath=Path.Combine(configDirectory,b.GetProperty("levelRewardsFile").GetString()??throw new InvalidDataException("Level reward ladder required"));
            pass=new(BattlePassRevision,b.GetProperty("seasonIdBase").GetInt32(),start,weeks,tiers,classifies,packages,
                b.GetProperty("highPassBonusLevels").GetBoolean(),b.GetProperty("paidTaskBonus").GetBoolean(),
                b.GetProperty("dailyExp").GetBoolean(),b.GetProperty("buyLevels").GetBoolean(),LoadLadder(ladderPath));
            if(pass.SeasonIdBase is <1 or >=10000)throw new InvalidDataException("Season id must stay below the client's NewSeasonBeginID 10000");
        }
        return new(achievements,pass);
    }

    // Own reward ladder (the original level rewards are not in the client tables).
    public static LocalBattlePassLevelReward[] LoadLadder(string path)
    {
        using var doc=JsonDocument.Parse(File.ReadAllBytes(path));
        if(doc.RootElement.GetProperty("revision").GetString()!=BattlePassRevision)throw new InvalidDataException("Ladder revision differs");
        static LocalProgressLoot Loot(JsonElement e)=>new(e[0].GetInt32(),e[1].GetInt32(),e[2].GetInt64());
        var levels=doc.RootElement.GetProperty("levels").EnumerateArray().Select(l=>new LocalBattlePassLevelReward(
            l.GetProperty("level").GetInt32(),
            l.TryGetProperty("free",out var f) && f.ValueKind==JsonValueKind.Array?Loot(f):null,
            l.GetProperty("pay").EnumerateArray().Select(Loot).ToArray())).ToArray();
        if(levels.Length==0 || !levels.Select(l=>l.Level).SequenceEqual(Enumerable.Range(1,levels.Length)) ||
           levels.SelectMany(l=>l.Pay.Append(l.Free)).OfType<LocalProgressLoot>().Any(x=>x.Value<=0 || x.Type is not (1 or 2) || x.Type==1 && x.SubType is <1 or >5))
            throw new InvalidDataException("Ladder must list levels 1..n with resource/item loot");
        return levels;
    }
}

// Original tables used by both features (values are authoritative).
public sealed class LocalProgressCatalog
{
    public sealed record Achievement(int Id,int Type,int ConditionType,long Param1,long Param2,string Param3,long Require,long Score,long NewerReward);
    public sealed record ScoreReward(int Id,int Type,long RewardId,long Score);
    public sealed record GreatAchievement(int Id,int[] Subs,long RewardId);
    public sealed record PassTask(int Id,int Type,int ConditionType,long Param1,long Param2,long Score,int Classify,long Require);
    public IReadOnlyDictionary<int,Achievement> Achievements {get;}
    public IReadOnlyDictionary<int,ScoreReward> ScoreRewards {get;}
    public IReadOnlyDictionary<int,GreatAchievement> Greats {get;}
    public IReadOnlyDictionary<int,PassTask> WeekQuests {get;}
    public IReadOnlyDictionary<int,PassTask> SeasonQuests {get;}
    public IReadOnlyDictionary<string,long> PassConsts {get;}
    public IReadOnlyDictionary<int,int> UnitTypes {get;}
    public IReadOnlyDictionary<int,int> HeroRarity {get;}
    private readonly Dictionary<long,LocalProgressLoot[]> _rewards;
    private readonly HashSet<int> _items;

    public LocalProgressCatalog(Func<string,Dictionary<string,JsonElement>[]> table)
    {
        static long L(Dictionary<string,JsonElement> r,string k)=>r[k].ValueKind==JsonValueKind.Number?r[k].GetInt64():0;
        static string S(Dictionary<string,JsonElement> r,string k)=>r[k].ValueKind==JsonValueKind.String?r[k].GetString()??"":"";
        Achievements=table("achievement_Achievement").Select(r=>new Achievement((int)L(r,"ID"),(int)L(r,"Type"),(int)L(r,"ConditionType"),
            L(r,"Param1"),L(r,"Param2"),S(r,"Param3"),L(r,"Require"),L(r,"Score"),L(r,"NewerReward"))).ToDictionary(a=>a.Id);
        ScoreRewards=table("achievement_Reward").Select(r=>new ScoreReward((int)L(r,"ID"),(int)L(r,"Type"),L(r,"RewardID"),L(r,"Score"))).ToDictionary(a=>a.Id);
        Greats=table("achievement_GreatMan").Select(r=>new GreatAchievement((int)L(r,"ID"),
            Enumerable.Range(1,10).Select(i=>(int)L(r,"Param"+i.ToString(CultureInfo.InvariantCulture))).Where(i=>i>0).ToArray(),L(r,"Rewards"))).ToDictionary(g=>g.Id);
        WeekQuests=table("battle_pass_WeekQuest").Select(r=>new PassTask((int)L(r,"ID"),(int)L(r,"Type"),(int)L(r,"ConditionType"),L(r,"Param1"),
            L(r,"Param2"),L(r,"Score"),(int)L(r,"Classify"),L(r,"Require"))).ToDictionary(q=>q.Id);
        SeasonQuests=table("battle_pass_SeasonQuest").Select(r=>new PassTask((int)L(r,"ID"),0,(int)L(r,"ConditionType"),L(r,"Param1"),
            L(r,"Param2"),L(r,"Score"),0,L(r,"Require"))).ToDictionary(q=>q.Id);
        PassConsts=table("battle_pass_const").ToDictionary(r=>S(r,"Key"),r=>L(r,"Value"),StringComparer.Ordinal);
        UnitTypes=table("training_Training").GroupBy(r=>(int)L(r,"Id")).ToDictionary(g=>g.Key,g=>(int)L(g.First(),"Type"));
        HeroRarity=table("hero_Hero").GroupBy(r=>(int)L(r,"HeroID")).ToDictionary(g=>g.Key,g=>(int)g.Max(r=>L(r,"Rare")));
        _rewards=table("rewards_Rewards").GroupBy(r=>L(r,"ID")).ToDictionary(g=>g.Key,g=>g.OrderBy(r=>L(r,"DefaultSortIndex"))
            .Select(r=>new LocalProgressLoot((int)L(r,"Type"),(int)L(r,"SubType"),L(r,"Value"))).ToArray());
        _items=table("items_items").Select(r=>(int)L(r,"ID")).ToHashSet();
        foreach(var key in new[]{"Extra_add_exp","Lv_experience","Daily_experience","High_pass_add_level","Buy_level_cost","Top_level"})
            if(!PassConsts.ContainsKey(key))throw new InvalidDataException("Original battle pass constant missing: "+key);
    }
    public long Const(string key)=>PassConsts[key];
    public LocalProgressLoot[] Reward(long id)=>id==0?[]:_rewards.TryGetValue(id,out var r)?r:throw new InvalidDataException("Unknown original reward group");
    public bool Admitted(LocalProgressLoot l)=>l.Value>0 && (l.Type==1 && l.SubType is >=1 and <=5 || l.Type==2 && _items.Contains(l.SubType));
}
