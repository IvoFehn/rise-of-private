using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Rok.ProtocolInputs;

// Own rule revisions local-commanders-v1 and (optional commanders.v2) local-commanders-v2 (docs/local-rules/commanders.md).
// Every number comes from the original 1.1.12.20 tables; selection procedures,
// timers, unknown probabilities and denial codes are our documented decisions.
public sealed record LocalCommanderSettings(bool Enabled,string Revision,int Season,int ChangeType,long SilverFreeCooldownSeconds,
    int MaxDrawTimes,IReadOnlyDictionary<int,IReadOnlyDictionary<int,double>> GroupWeights,string Sha256,bool StarTokenSameRarity=true)
{
    // Optional local-commanders-v2 object (LocalLegendTavern.cs); absent = v1 behavior.
    public LocalCommanderV2Settings V2 {get;init;}=LocalCommanderV2Settings.Disabled;
    private static readonly string[] Fields=["enabled","revision","documentation","season","changeType","silverFreeCooldownSeconds","maxDrawTimes","groupWeights"];
    // Optional switches of own rules; absent = documented default.
    private static readonly string[] OptionalFields=["starTokenSameRarity","v2"];
    public static LocalCommanderSettings Parse(JsonElement e)
    {
        if(e.ValueKind!=JsonValueKind.Object || !e.EnumerateObject().Select(p=>p.Name).Where(n=>!OptionalFields.Contains(n)).Order(StringComparer.Ordinal).SequenceEqual(Fields.Order(StringComparer.Ordinal)))
            throw new InvalidDataException("Exact local commander settings required");
        var revision=e.GetProperty("revision").GetString()??"";
        if(!revision.StartsWith("local-commanders-",StringComparison.Ordinal))throw new InvalidDataException("Commander revision must start with local-commanders-");
        var weights=new Dictionary<int,IReadOnlyDictionary<int,double>>();
        foreach(var pool in e.GetProperty("groupWeights").EnumerateObject())
        {
            var groups=pool.Value.EnumerateObject().ToDictionary(g=>int.Parse(g.Name,NumberStyles.None,CultureInfo.InvariantCulture),g=>g.Value.GetDouble());
            if(groups.Count==0 || groups.Values.Any(v=>!double.IsFinite(v) || v<=0) || Math.Abs(groups.Values.Sum()-1)>0.001)
                throw new InvalidDataException("Commander pool group weights must be positive and sum to 1");
            weights.Add(int.Parse(pool.Name,NumberStyles.None,CultureInfo.InvariantCulture),groups);
        }
        var settings=new LocalCommanderSettings(e.GetProperty("enabled").GetBoolean(),revision,e.GetProperty("season").GetInt32(),e.GetProperty("changeType").GetInt32(),
            e.GetProperty("silverFreeCooldownSeconds").GetInt64(),e.GetProperty("maxDrawTimes").GetInt32(),weights,
            Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(e.GetRawText()))).ToLowerInvariant(),
            !e.TryGetProperty("starTokenSameRarity",out var sameRarity) || sameRarity.GetBoolean())
            {V2=e.TryGetProperty("v2",out var v2)?LocalCommanderV2Settings.Parse(v2):LocalCommanderV2Settings.Disabled};
        if(settings.SilverFreeCooldownSeconds<0 || settings.MaxDrawTimes is <1 or >100 || settings.ChangeType is <1 or >2 || settings.Season<0)
            throw new InvalidDataException("Commander settings out of range");
        if(settings.V2.Enabled && settings.Revision=="local-commanders-v1")throw new InvalidDataException("commanders.v2 requires revision local-commanders-v2 or later");
        return settings;
    }
}

public sealed class LocalCommanderDeniedException(int code,string reason):Exception(reason){public int Code{get;}=code;}

public sealed class LocalCommanderRules
{
    public const int ItemNotEnough=121,ResourceNotEnough=110,FreeTimeNotFine=154,HeroNotFound=155,StarExpEnough=159,
        SkillLevelLimit=162,HeroLevelLimit=173,TalentNodeNotFound=192,TalentNodeLocked=193,TalentNodeMaxLevel=194,TalentLimit=201,BadParam=4,Forbidden=8;
    public const int TavernBuildingType=18,NormalPool=1,SeniorPool=2,EquipPool=3,FreeDraw=1,GemDraw=2,ItemDraw=3,TalentResetItem=131;
    public sealed record HeroRow(int Id,int HeroId,int Star,int Rare,int PieceId,int PieceNum,long NeedExp,int[] Skills);
    public sealed record PieceRow(int Id,int Rare,int HeroId,int FusionId,int FusionNum,long MaterialExp);
    public sealed record AwakeRow(int HeroId,int Skill,int Target,long AddPower);
    public sealed record TalentRow(int Id,int Node,int Tree,int MaxLevel,int[] Prerequisites);
    public sealed record GachaCost(int Mode,int ItemId,long SoloGems,int GroupTimes,long GroupGems,int GachaId);
    public sealed record GachaEntry(int ItemType,int ItemId,long Count,long Odds);
    public sealed record TavernLevel(int Level,long GoldFreeCdSeconds,long EquipFreeCdSeconds,int SilverFreeTimes);
    // Reset: drawn from a gacha_Gacha group with Reset=1 (own pity rule of local-commanders-v2 resets its counter).
    public sealed record DrawnItem(int ItemType,int ItemId,long Count,bool Reset=false);

    public LocalCommanderSettings Settings {get;}
    private readonly Dictionary<int,HeroRow> _heroItems=new();
    private readonly Dictionary<(int Hero,int Star),HeroRow> _heroStars=new();
    private readonly Dictionary<int,long[]> _levelExp=new();
    private readonly Dictionary<int,int> _levelTalent=new();
    private readonly Dictionary<int,(int LevelLimit,int Talent)> _stars=new();
    private readonly Dictionary<int,int> _townCaps=new();
    private readonly Dictionary<int,PieceRow> _pieces=new();
    private readonly Dictionary<int,long[]> _skillCosts=new();
    private readonly Dictionary<int,int> _skillMax=new();
    private readonly Dictionary<int,AwakeRow> _awake=new();
    private readonly Dictionary<int,long> _xpItems=new();
    private readonly Dictionary<int,TalentRow> _talents=new();
    private readonly Dictionary<int,HashSet<int>> _heroTrees=new();
    private readonly Dictionary<(int Node,int Level),long> _talentPower=new();
    private readonly Dictionary<int,GachaCost> _costs=new();
    private readonly Dictionary<int,List<(int Group,long Weight,bool Reset,List<GachaEntry> Entries)>> _pools=new();
    private readonly Dictionary<int,TavernLevel> _tavern=new();
    private readonly HashSet<int> _itemIds=new();
    public IReadOnlyDictionary<int,HeroRow> HeroItems=>_heroItems;
    // local-commanders-v2 tables and settings (always loaded; inactive unless commanders.v2.enabled).
    public LocalLegendTavern Legend {get;}
    public bool V2=>Settings.V2.Enabled;
    public IReadOnlyDictionary<int,PieceRow> Pieces=>_pieces;
    public IReadOnlyDictionary<int,long> ExperienceItems=>_xpItems;

    public LocalCommanderRules(VerifiedNativeRuleInput input,LocalCommanderSettings settings)
    {
        Settings=settings;
        static int I(Dictionary<string,JsonElement> r,string k)=>r[k].GetInt32();
        static long L(Dictionary<string,JsonElement> r,string k)=>r[k].GetInt64();
        static string S(Dictionary<string,JsonElement> r,string k)=>r[k].ValueKind==JsonValueKind.String?r[k].GetString()!:r[k].GetRawText();
        foreach(var r in input.Table("hero_Hero"))
        {
            var row=new HeroRow(I(r,"ID"),I(r,"HeroID"),I(r,"Star"),I(r,"Rare"),I(r,"PieceID"),I(r,"PieceNum"),L(r,"NeedExp"),
                [I(r,"Skill1"),I(r,"Skill2"),I(r,"Skill3"),I(r,"Skill4")]);
            if(row.HeroId<1 || row.Star is <1 or >6 || row.Rare is <1 or >5 || !_heroItems.TryAdd(row.Id,row))throw new InvalidDataException("Invalid original hero row");
            _heroStars.TryAdd((row.HeroId,row.Star),row);
        }
        foreach(var r in input.Table("hero_HeroExp",schemaZero:true))
        {
            _levelExp.Add(I(r,"Level"),Enumerable.Range(1,5).Select(n=>L(r,"Exp"+n)).ToArray());_levelTalent.Add(I(r,"Level"),I(r,"Talent"));
        }
        foreach(var r in input.Table("hero_Star"))_stars.Add(I(r,"Star"),(I(r,"LevelLimit"),I(r,"Talent")));
        foreach(var r in input.Table("buildingfunction_towncenter",schemaZero:true))_townCaps.Add(I(r,"Level"),I(r,"CommanderLevel"));
        // Client zone: the global PC client 1.1.12.20 also shows ZoneX "us" rows (same rule as local-equipment-v1); client pass
        // 2026-10-11: Minamoto's sculpture 10090 is "us", BERUFEN was refused (not-a-hero-sculpture). "all" rows take precedence.
        static bool Zone(Dictionary<string,JsonElement> r)=>S(r,"ZoneX") is "all" or "us";
        foreach(var r in input.Table("hero_Piece").Where(Zone).OrderBy(r=>S(r,"ZoneX")=="all"?0:1))
            _pieces.TryAdd(I(r,"ID"),new(I(r,"ID"),I(r,"Rare"),I(r,"HeroID"),I(r,"FusionID"),I(r,"FusionNum"),L(r,"MaterialExp")));
        foreach(var r in input.Table("hero_Skill"))_skillCosts.Add(I(r,"SkillNum"),Enumerable.Range(1,5).Select(n=>L(r,"NeedPieceNum"+n)).ToArray());
        foreach(var r in input.Table("skill_Skill"))_skillMax.TryAdd(I(r,"Class"),I(r,"MaxLevel"));
        foreach(var r in input.Table("skill_Passive"))_skillMax.TryAdd(I(r,"Id"),I(r,"MaxLevel"));
        foreach(var r in input.Table("hero_Awake").Where(Zone).OrderBy(r=>S(r,"ZoneX")=="all"?0:1))
            _awake.TryAdd(I(r,"HeroID"),new(I(r,"HeroID"),I(r,"Skill"),I(r,"AwakeTarget"),L(r,"AddPower")));
        foreach(var r in input.Table("items_items"))
        {
            _itemIds.Add(I(r,"ID"));
            if(I(r,"OpType")==16 && L(r,"OpValue")>0)_xpItems.Add(I(r,"ID"),L(r,"OpValue"));
        }
        foreach(var r in input.Table("talent_map"))
            _talents.Add(I(r,"ID"),new(I(r,"ID"),I(r,"Node"),I(r,"TreeType"),I(r,"MaxLv"),S(r,"Condition").Split(';').Select(int.Parse).Where(x=>x!=0).ToArray()));
        foreach(var r in input.Table("talent_hero"))_heroTrees[I(r,"HeroId")]=[I(r,"TalentTree1"),I(r,"TalentTree2"),I(r,"TalentTree3")];
        foreach(var r in input.Table("talent_node"))_talentPower.TryAdd((I(r,"ID"),I(r,"Lv")),L(r,"Power"));
        foreach(var r in input.Table("buildingfunction_tavern"))
            _tavern.Add(I(r,"Level"),new(I(r,"Level"),L(r,"Free1CD"),L(r,"Free3CD"),I(r,"Times2")));
        var heroGacha=input.Table("gacha_HeroGacha").ToDictionary(r=>I(r,"ID"));
        var gacha=input.Table("gacha_Gacha");var groups=input.Table("gacha_Group");
        foreach(var (mode,weights) in settings.GroupWeights)
        {
            // Own interpretation: gacha_HeroGacha row ID equals HeroPoolMode.
            var cost=heroGacha.TryGetValue(mode,out var h)?h:throw new InvalidDataException("Configured pool has no gacha_HeroGacha row");
            if(I(h,"SoloCostType")!=5 || I(h,"GroupCostType")!=5)throw new InvalidDataException("Only gem gacha prices are supported");
            _costs.Add(mode,new(mode,I(h,"SoloItemID"),L(h,"SoloCost"),I(h,"GroupGacha"),L(h,"GroupCost"),I(h,"GachaID")));
            // gacha_Gacha Season "-1" (legend pools 4/5) belongs to every hero season.
            bool InSeason(Dictionary<string,JsonElement> g)=>S(g,"Season").Split(',').Select(v=>(int)double.Parse(v,CultureInfo.InvariantCulture)).Any(v=>v==settings.Season || v==-1);
            var seasonRows=gacha.Where(g=>I(g,"ID")==I(h,"GachaID") && InSeason(g)).ToArray();
            var seasonGroups=seasonRows.Select(g=>I(g,"Group")).ToHashSet();
            if(!seasonGroups.SetEquals(weights.Keys))throw new InvalidDataException("Configured group weights must cover exactly the original season groups");
            var pool=new List<(int,long,bool,List<GachaEntry>)>();
            foreach(var (group,weight) in weights.OrderBy(w=>w.Key))
            {
                // ChangeType 0 (pools 3-5) has no Pelayo variant; silver/gold rows carry 1/2 only.
                var entries=groups.Where(g=>I(g,"Group")==group && S(g,"ZoneX")=="all" && L(g,"Schema")==0 && I(g,"ChangeType") is var ct && (ct==settings.ChangeType || ct==0) && L(g,"Odds")>0)
                    .Select(g=>new GachaEntry(I(g,"ItemType"),I(g,"ItemID"),L(g,"ItemNum"),L(g,"Odds"))).ToList();
                // ItemType 2 is an item row; hero items (SubType 5, ID = hero_Hero.ID) become commanders, every other item is credited.
                if(entries.Count==0 || entries.Any(e=>e.ItemType is not (1 or 2) || e.Count<1 || !_itemIds.Contains(e.ItemId) || _heroItems.ContainsKey(e.ItemId) && e.Count!=1))
                    throw new InvalidDataException("Unsupported original gacha group content");
                pool.Add((group,(long)Math.Round(weight*1_000_000),seasonRows.Any(g=>I(g,"Group")==group && I(g,"Reset")==1),entries));
            }
            _pools.Add(mode,pool);
        }
        if(!_pools.ContainsKey(NormalPool) || !_pools.ContainsKey(SeniorPool) || _tavern.Count==0 || _stars.Count!=6 || _skillCosts.Count==0)
            throw new InvalidDataException("Incomplete original commander tables");
        Legend=new LocalLegendTavern(input,settings.V2);
        if(V2 && (settings.V2.EquipmentTavern && !_pools.ContainsKey(EquipPool) || settings.V2.Legend.Modes.Any(m=>!_pools.ContainsKey(m))))
            throw new InvalidDataException("commanders.v2 pools need groupWeights for HeroPoolMode 3/4/5");
    }

    // ---- static table queries ----
    public HeroRow Hero(int heroId,int star)=>_heroStars.TryGetValue((heroId,star),out var row)?row:throw new InvalidDataException("Unknown original hero/star");
    public int Rarity(int heroId)=>Hero(heroId,1).Rare;
    public long NeedExperience(int heroId,int targetLevel)=>_levelExp.TryGetValue(targetLevel,out var exp)?exp[Rarity(heroId)-1]:0;
    public int LevelCap(int star,int hallLevel)=>Math.Min(_stars[star].LevelLimit,_townCaps.TryGetValue(hallLevel,out var cap)?cap:_stars[star].LevelLimit);
    public int SkillMaxLevel(int skill)=>_skillMax.TryGetValue(skill,out var max) && max>0?max:5;
    public TavernLevel Tavern(int level)=>_tavern.TryGetValue(Math.Clamp(level,1,_tavern.Keys.Max()),out var row)?row:throw new InvalidDataException("Tavern level row absent");
    public GachaCost Cost(int mode)=>_costs.TryGetValue(mode,out var cost)?cost:throw new LocalCommanderDeniedException(Forbidden,"pool-not-admitted");
    // Silver/gold always (v1); equipment and legend pools only with commanders.v2 (local-commanders-v2).
    public bool IsDrawMode(int mode)=>_pools.ContainsKey(mode) && (mode is NormalPool or SeniorPool || V2 && (mode==EquipPool && Settings.V2.EquipmentTavern || Legend.IsLegend(mode)));
    public bool IsHeroItem(int itemType,int itemId)=>itemType==2 && _heroItems.ContainsKey(itemId);
    public bool IsItem(int id)=>_itemIds.Contains(id);
    // Display probabilities of one pool (configured group weight x original Odds share), x 100000 (client LegendaryTavernPopup: Odds/1000 %).
    public IEnumerable<(GachaEntry Entry,double Probability)> Probabilities(int mode)
    {
        var pool=_pools.TryGetValue(mode,out var p)?p:throw new LocalCommanderDeniedException(Forbidden,"pool-not-admitted");
        var total=(double)pool.Sum(g=>g.Weight);
        foreach(var group in pool)
        {
            var odds=(double)group.Entries.Sum(e=>e.Odds);
            foreach(var e in group.Entries)yield return(e,group.Weight/total*e.Odds/odds);
        }
    }
    public AwakeRow? Awake(int heroId)=>_awake.GetValueOrDefault(heroId);
    // talent_hero TalentTree1..3 of a hero (empty without a row); used by local-formation-dispatch-v1 talent conditions.
    public IReadOnlySet<int> TalentTrees(int heroId)=>_heroTrees.TryGetValue(heroId,out var trees)?trees:new HashSet<int>();

    // ---- tavern ----
    // Weighted pick of group (configured own weights), then entry (original Odds).
    // Own pity rule (local-commanders-v2): guaranteed=true restricts the group pick to the Reset=1 groups.
    public DrawnItem Roll(int mode,Func<long,long> next,bool guaranteed=false)
    {
        var pool=_pools.TryGetValue(mode,out var p)?p:throw new LocalCommanderDeniedException(Forbidden,"pool-not-admitted");
        if(guaranteed && pool.Any(g=>g.Reset))pool=pool.Where(g=>g.Reset).ToList();
        var groupTotal=pool.Sum(g=>g.Weight);var pick=next(groupTotal);
        foreach(var group in pool)
        {
            if(pick>=group.Weight){pick-=group.Weight;continue;}
            var total=group.Entries.Sum(e=>e.Odds);var entryPick=next(total);
            foreach(var entry in group.Entries)
            {
                if(entryPick>=entry.Odds){entryPick-=entry.Odds;continue;}
                return new(entry.ItemType,entry.ItemId,entry.Count,group.Reset);
            }
        }
        throw new InvalidOperationException("Weighted selection exhausted");
    }
    public bool HasResetGroup(int mode)=>_pools.TryGetValue(mode,out var p) && p.Any(g=>g.Reset);
    public IEnumerable<GachaEntry> PoolEntries(int mode)=>_pools[mode].SelectMany(g=>g.Entries);

    // ---- hero documents (original HeroInfo JSON) ----
    public JsonObject NewHero(int heroItemId,long nowMs)
    {
        var row=_heroItems.TryGetValue(heroItemId,out var r)?r:throw new InvalidDataException("Unknown original hero item");
        var hero=new JsonObject
        {
            ["HeroId"]=row.HeroId,["Level"]=1,["Exp"]=0L,["Star"]=row.Star,["StarExp"]=0L,["Locked"]=false,["Skills"]=new JsonArray(),
            ["State"]=1,["Awaked"]=false,["Pages"]=new JsonArray(Page(1),Page(0),Page(2)),["CurrentPage"]=1,
            ["TalentPoints"]=_stars[row.Star].Talent,["CreateTime"]=nowMs
        };
        UnlockSkills(hero,row);return hero;
        static JsonObject Page(int index)=>new(){["PageIdx"]=index,["PageName"]="",["Talents"]=new JsonArray()};
    }
    private static void UnlockSkills(JsonObject hero,HeroRow row)
    {
        var skills=hero["Skills"]!.AsArray();
        for(var slot=1;slot<=4;slot++)
            if(row.Skills[slot-1]!=0 && !skills.Any(s=>s!["Id"]!.GetValue<int>()==slot))
                skills.Add(new JsonObject{["Id"]=slot,["SkillId"]=row.Skills[slot-1],["Level"]=1});
    }
    public static int Id(JsonObject hero)=>hero["HeroId"]!.GetValue<int>();
    public static int Int(JsonObject hero,string key)=>hero[key]!.GetValue<int>();
    public static long Long(JsonObject hero,string key)=>hero[key] is { } v?v.GetValue<long>():0;

    // Duplicate hero items become that hero's own sculptures (PieceNum of the drawn row).
    public (int PieceId,long Count) DuplicatePieces(int heroItemId)
    {
        var row=_heroItems[heroItemId];
        if(row.PieceId<=0 || row.PieceNum<=0 || !_pieces.ContainsKey(row.PieceId))throw new InvalidDataException("Hero sculpture conversion absent");
        return(row.PieceId,row.PieceNum);
    }

    public (int Before,int After) AddExperience(JsonObject hero,long experience,int hallLevel)
    {
        var id=Id(hero);var level=Int(hero,"Level");var exp=Long(hero,"Exp");var star=Int(hero,"Star");
        var cap=LevelCap(star,hallLevel);
        if(experience<=0)throw new LocalCommanderDeniedException(BadParam,"positive-experience");
        if(level>=cap && (level>=60 || exp>=NeedExperience(id,level+1)))throw new LocalCommanderDeniedException(HeroLevelLimit,"level-cap");
        var before=level;exp=checked(exp+experience);var talents=Int(hero,"TalentPoints");
        while(level<cap && level<60 && exp>=NeedExperience(id,level+1))
        {exp-=NeedExperience(id,level+1);level++;talents+=_levelTalent.GetValueOrDefault(level);}
        if(level>=cap)exp=level>=60?0:Math.Min(exp,NeedExperience(id,level+1)); // Own rule: overflow at cap is discarded.
        hero["Level"]=level;hero["Exp"]=exp;hero["TalentPoints"]=talents;
        return(before,level);
    }

    // Returns sculpture cost, upgraded slot and its new level; slot choice is random (own rule).
    public (long Cost,int Slot,int Level) UpgradeSkill(JsonObject hero,int pieceId,Func<long,long> next)
    {
        var id=Id(hero);var rare=Rarity(id);var own=Hero(id,1).PieceId;
        var universal=_pieces.TryGetValue(pieceId,out var piece) && piece.HeroId==0 && piece.FusionNum==0 && piece.MaterialExp==0 && piece.Rare==rare;
        if(pieceId!=own && !universal)throw new LocalCommanderDeniedException(BadParam,"sculpture-not-for-hero");
        var skills=hero["Skills"]!.AsArray().Select(s=>s!.AsObject()).ToArray();
        var open=skills.Where(s=>Int(s,"Level")<SkillMaxLevel(Int(s,"SkillId"))).ToArray();
        var done=skills.Sum(s=>Int(s,"Level")-1);
        if(open.Length==0 || !_skillCosts.TryGetValue(done+1,out var costs))throw new LocalCommanderDeniedException(SkillLevelLimit,"skills-maxed");
        // local-commanders-v2: HeroInfo.SkillUpLock (ApiHeroUpSkillLockReq 400) fixes the slot while it is below its maximum.
        var locked=V2 && hero["SkillUpLock"] is { } l?l.GetValue<int>():0;
        var chosen=open.FirstOrDefault(s=>locked>0 && Int(s,"Id")==locked)??open[(int)next(open.Length)];
        var level=Int(chosen,"Level")+1;chosen["Level"]=level;
        if(locked>0 && Int(chosen,"Id")==locked && level>=SkillMaxLevel(Int(chosen,"SkillId")))hero["SkillUpLock"]=0;
        return(costs[rare-1],Int(chosen,"Id"),level);
    }

    // ---- local-commanders-v2 commander rules ----
    // ApiHeroUpSkillLockReq 400 {Id,Idx}: Idx 0 clears; otherwise an unlocked skill slot below its maximum.
    public void LockSkill(JsonObject hero,int index)
    {
        if(index!=0)
        {
            var skill=hero["Skills"]!.AsArray().Select(s=>s!.AsObject()).FirstOrDefault(s=>Int(s,"Id")==index)
                ??throw new LocalCommanderDeniedException(BadParam,"skill-slot-absent");
            if(Int(skill,"Level")>=SkillMaxLevel(Int(skill,"SkillId")))throw new LocalCommanderDeniedException(SkillLevelLimit,"skill-slot-maxed");
        }
        hero["SkillUpLock"]=index;
    }
    // ApiHeroResetSkillReq 399: all skills back to level 1; the own sculptures of every paid upgrade
    // (hero_Skill NeedPieceNum<Rare> of upgrade 1..n) are returned. Legendary and awakened heroes: code 8
    // (client LC_COMMON_HERO_SKILL_CANNOT_RESET_1 for Rare 5; awakening is not reversible).
    public (int PieceId,long Refund,int Upgrades) ResetSkills(JsonObject hero)
    {
        var id=Id(hero);var rare=Rarity(id);
        if(rare>=5 || hero["Awaked"]?.GetValue<bool>()==true)throw new LocalCommanderDeniedException(Forbidden,"skill-reset-not-admitted");
        var skills=hero["Skills"]!.AsArray().Select(s=>s!.AsObject()).ToArray();
        var done=skills.Sum(s=>Int(s,"Level")-1);
        if(done<=0)throw new LocalCommanderDeniedException(Forbidden,"skills-at-level-1");
        long refund=0;
        for(var n=1;n<=done;n++)refund=checked(refund+(_skillCosts.TryGetValue(n,out var c)?c[rare-1]:0));
        foreach(var s in skills)s["Level"]=1;
        hero["SkillUpLock"]=0;
        return(Hero(id,1).PieceId,refund,done);
    }
    // ApiHeroPieceExchangeReq 380 {PieceId=universal 10000+Rare, Cnt, TargetId=hero sculpture} (client HeroSystemCarvingExchange).
    public (int Universal,long Cost,int Target,int HeroId) PieceExchange(int universal,long count,int target)
    {
        if(count is <1 or >100_000)throw new LocalCommanderDeniedException(BadParam,"exchange-count");
        if(!_pieces.TryGetValue(target,out var piece) || piece.HeroId<=0)throw new LocalCommanderDeniedException(BadParam,"exchange-target-not-a-hero-sculpture");
        var rare=Rarity(piece.HeroId);
        if(universal!=LocalLegendTavern.UniversalPieceBase+rare || !_pieces.TryGetValue(universal,out var u) || u.HeroId!=0 || u.Rare!=rare)
            throw new LocalCommanderDeniedException(BadParam,"exchange-source-not-the-universal-sculpture");
        return(universal,checked(count*Settings.V2.PieceExchangeRate),target,piece.HeroId);
    }
    // ApiHeroUpgradeTalentOneStepReq 395: every transitive prerequisite and then the node itself to MaxLv
    // (client GetFastUpgradePathCost); all-or-nothing, code 201 without enough points.
    public int UpgradeTalentOneStep(JsonObject hero,int talentId,int? pageIdx)
    {
        var id=Id(hero);
        if(!_talents.TryGetValue(talentId,out var node) || !_heroTrees.TryGetValue(id,out var trees) || !trees.Contains(node.Tree))
            throw new LocalCommanderDeniedException(TalentNodeNotFound,"talent-outside-hero-trees");
        var (page,levels)=TalentPage(hero,pageIdx);
        if(levels.GetValueOrDefault(talentId)>=node.MaxLevel)throw new LocalCommanderDeniedException(TalentNodeMaxLevel,"talent-max");
        var path=new List<int>();var seen=new HashSet<int>();
        void Visit(int t){if(!seen.Add(t))return;foreach(var pre in _talents[t].Prerequisites)Visit(pre);path.Add(t);}
        Visit(talentId);
        var cost=path.Sum(t=>_talents[t].MaxLevel-levels.GetValueOrDefault(t));
        if(Int(hero,"TalentPoints")-levels.Values.Sum()<cost)throw new LocalCommanderDeniedException(TalentLimit,"no-talent-points");
        foreach(var t in path)levels[t]=_talents[t].MaxLevel;
        page["Talents"]=new JsonArray(levels.OrderBy(x=>x.Key).Select(x=>(JsonNode)new JsonObject{["Id"]=x.Key,["Level"]=x.Value}).ToArray());
        return cost;
    }
    // ApiHeroApplyTalentPlanReq 404: original Talent_Preset_talent plan; the page is rebuilt from scratch in plan order,
    // each node up to its target level while prerequisites are full and points remain (rest of the plan stays open).
    public JsonObject ApplyTalentPlan(JsonObject hero,int planId,int pageIdx)
    {
        var id=Id(hero);var plan=Legend.Plan(id,planId)??throw new LocalCommanderDeniedException(BadParam,"talent-plan-absent");
        var (page,_)=TalentPage(hero,pageIdx);
        var levels=new Dictionary<int,int>();var budget=Int(hero,"TalentPoints");
        foreach(var (talent,target) in plan)
        {
            if(!_talents.TryGetValue(talent,out var node) || !_heroTrees.TryGetValue(id,out var trees) || !trees.Contains(node.Tree))continue;
            if(node.Prerequisites.Any(p=>levels.GetValueOrDefault(p)<_talents[p].MaxLevel))break;
            var level=levels.GetValueOrDefault(talent);var goal=Math.Min(target,node.MaxLevel);
            while(level<goal && levels.Values.Sum()<budget){level++;levels[talent]=level;}
            if(level<goal)break;
        }
        page["Talents"]=new JsonArray(levels.OrderBy(x=>x.Key).Select(x=>(JsonNode)new JsonObject{["Id"]=x.Key,["Level"]=x.Value}).ToArray());
        return page;
    }

    // Star promotion with sculptures/star tokens (hero_Piece.MaterialExp).
    public (int Before,int After,long Gained) UpgradeStar(JsonObject hero,IReadOnlyCollection<int> pieces)
    {
        var id=Id(hero);var star=Int(hero,"Star");
        if(star>=6)throw new LocalCommanderDeniedException(StarExpEnough,"max-star");
        var row=Hero(id,star);if(row.NeedExp<=0)throw new LocalCommanderDeniedException(StarExpEnough,"max-star");
        if(Int(hero,"Level")<_stars[star].LevelLimit)throw new LocalCommanderDeniedException(HeroLevelLimit,"level-below-star-cap");
        if(pieces.Count is <1 or >100)throw new LocalCommanderDeniedException(BadParam,"piece-count");
        long gained=0;var rare=Rarity(id);
        foreach(var p in pieces)
        {
            if(!_pieces.TryGetValue(p,out var piece) || piece.MaterialExp<=0)throw new LocalCommanderDeniedException(BadParam,"not-a-promotion-piece");
            // Star tokens only for their own rarity (items_items.Target, client HeroHandler star material list).
            if(Settings.StarTokenSameRarity && piece.HeroId==0 && piece.Rare!=rare)throw new LocalCommanderDeniedException(BadParam,"star-token-rarity");
            gained=checked(gained+piece.MaterialExp);
        }
        var starExp=checked(Long(hero,"StarExp")+gained);
        if(starExp>=row.NeedExp)
        {
            // Own rule: promotion overflow is discarded; new star unlocks its original skill slots.
            var next=Hero(id,star+1);hero["Star"]=star+1;hero["StarExp"]=0L;
            hero["TalentPoints"]=Int(hero,"TalentPoints")+_stars[star+1].Talent-_stars[star].Talent;
            UnlockSkills(hero,next);return(star,star+1,gained);
        }
        hero["StarExp"]=starExp;return(star,star,gained);
    }

    public void Awaken(JsonObject hero,long nowMs)
    {
        var id=Id(hero);
        if(hero["Awaked"]!.GetValue<bool>() || Awake(id) is null)throw new LocalCommanderDeniedException(Forbidden,"not-awakable");
        var skills=hero["Skills"]!.AsArray().Select(s=>s!.AsObject()).ToArray();
        var expected=Hero(id,Int(hero,"Star")).Skills.Count(s=>s!=0);
        if(skills.Length<4 || skills.Length<expected || skills.Any(s=>Int(s,"Level")<SkillMaxLevel(Int(s,"SkillId"))))
            throw new LocalCommanderDeniedException(SkillLevelLimit,"skills-not-maxed");
        hero["Awaked"]=true;hero["AwakedTime"]=nowMs;
    }

    // ---- talents (original talent_map/talent_hero rules) ----
    private (JsonObject Page,Dictionary<int,int> Levels) TalentPage(JsonObject hero,int? pageIdx)
    {
        var target=pageIdx??Int(hero,"CurrentPage");
        var page=hero["Pages"]!.AsArray().Select(p=>p!.AsObject()).SingleOrDefault(p=>Int(p,"PageIdx")==target)
            ??throw new LocalCommanderDeniedException(BadParam,"talent-page-absent");
        return(page,page["Talents"]!.AsArray().ToDictionary(t=>t!["Id"]!.GetValue<int>(),t=>t!["Level"]!.GetValue<int>()));
    }
    public void UpgradeTalent(JsonObject hero,int talentId,int? pageIdx)
    {
        var id=Id(hero);
        if(!_talents.TryGetValue(talentId,out var node) || !_heroTrees.TryGetValue(id,out var trees) || !trees.Contains(node.Tree))
            throw new LocalCommanderDeniedException(TalentNodeNotFound,"talent-outside-hero-trees");
        var (page,levels)=TalentPage(hero,pageIdx);var level=levels.GetValueOrDefault(talentId);
        if(level>=node.MaxLevel)throw new LocalCommanderDeniedException(TalentNodeMaxLevel,"talent-max");
        if(node.Prerequisites.Any(p=>levels.GetValueOrDefault(p)<_talents[p].MaxLevel))throw new LocalCommanderDeniedException(TalentNodeLocked,"talent-locked");
        if(Int(hero,"TalentPoints")-levels.Values.Sum()<1)throw new LocalCommanderDeniedException(TalentLimit,"no-talent-points");
        var talents=page["Talents"]!.AsArray();
        if(level==0)talents.Add(new JsonObject{["Id"]=talentId,["Level"]=1});
        else talents.Select(t=>t!.AsObject()).Single(t=>Int(t,"Id")==talentId)["Level"]=level+1;
    }
    public void ResetTalents(JsonObject hero,int? pageIdx)
    {
        var (page,levels)=TalentPage(hero,pageIdx);
        if(levels.Count==0)throw new LocalCommanderDeniedException(Forbidden,"page-empty");
        page["Talents"]=new JsonArray();
    }
    public void SwitchTalentPage(JsonObject hero,int pageIdx){_=TalentPage(hero,pageIdx);hero["CurrentPage"]=pageIdx;}
    public void RenameTalentPage(JsonObject hero,int pageIdx,string name)
    {
        if(name.Length>24 || name.Any(char.IsControl))throw new LocalCommanderDeniedException(BadParam,"page-name");
        TalentPage(hero,pageIdx).Page["PageName"]=name;
    }

    // Generic power: original hero_Hero(star1)+hero_HeroExp+skill rows via the
    // pinned scalar catalog, plus active-page talent_node Power and hero_Awake.AddPower.
    public long TalentPower(JsonElement hero)
    {
        var active=hero.GetProperty("CurrentPage").GetInt32();long total=0;
        foreach(var page in hero.GetProperty("Pages").EnumerateArray())
        {
            if(page.GetProperty("PageIdx").GetInt32()!=active || !page.TryGetProperty("Talents",out var talents))continue;
            foreach(var t in talents.EnumerateArray())
            {
                var map=_talents.TryGetValue(t.GetProperty("Id").GetInt32(),out var m)?m:throw new InvalidDataException("Unknown original talent");
                total=checked(total+(_talentPower.TryGetValue((map.Node,t.GetProperty("Level").GetInt32()),out var p)?p:throw new InvalidDataException("Original talent power row absent")));
            }
        }
        return total;
    }
    public long AwakePower(JsonElement hero)=>hero.TryGetProperty("Awaked",out var a) && a.GetBoolean()?Awake(hero.GetProperty("HeroId").GetInt32())?.AddPower??0:0;
}
