using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Rok.ProtocolInputs;

// Own rule revision local-equipment-v1 (docs/local-rules/equipment.md).
// Costs, times, materials, powers and buffs come from the original 1.1.12.20
// tables (equipment_*, gdconst_const, talent_hero, hero_Tag); the forge
// procedure, queue size, identifiers and denial codes are our documented rules.
public sealed record LocalEquipmentSettings(bool Enabled,string Revision,int SmithyBuildingType,int OrderSlots,int MaxKvkStatus,
    bool Refine,bool Awaken,int AwakeKvkStatus,int PageSlots,string Sha256)
{
    private static readonly string[] Fields=["enabled","revision","documentation","smithyBuildingType","orderSlots","maxKvkStatus","refine","awaken","awakeKvkStatus","pageSlots"];
    // Optional booleans of feature/rest-b12-b15 (docs/local-rules/equipment.md); absent = false = previous behaviour.
    //  combatBonus  local-equipment-combat-v1: worn equipment of the leading commander acts in the local battle.
    //  quickForge   local-equipment-rest-v1: ApiQuickComposeEquipmentReq (forging with substitute materials/gems).
    //  quickAwaken  local-equipment-rest-v1: ApiQuickAwakeEquipmentReq.
    //  talentTree   local-equipment-rest-v1: ApiComposeEquipmentTalentTreeReq / hold selection.
    //  talentConvert local-equipment-rest-v1: equipment talent conversion.
    private static readonly string[] OptionalFields=["combatBonus","quickForge","quickAwaken","talentTree","talentConvert"];
    public bool CombatBonus {get;init;}
    public bool QuickForge {get;init;}
    public bool QuickAwaken {get;init;}
    public bool TalentTree {get;init;}
    public bool TalentConvert {get;init;}
    public static LocalEquipmentSettings Parse(JsonElement e)
    {
        if(e.ValueKind!=JsonValueKind.Object || !e.EnumerateObject().Select(p=>p.Name).Where(n=>!OptionalFields.Contains(n)).Order(StringComparer.Ordinal).SequenceEqual(Fields.Order(StringComparer.Ordinal)))
            throw new InvalidDataException("Exact local equipment settings required");
        foreach(var optional in OptionalFields)
            if(e.TryGetProperty(optional,out var o) && o.ValueKind is not (JsonValueKind.True or JsonValueKind.False))throw new InvalidDataException("equipment."+optional+" must be a boolean");
        bool Opt(string name)=>e.TryGetProperty(name,out var o) && o.GetBoolean();
        var revision=e.GetProperty("revision").GetString()??"";
        if(!revision.StartsWith("local-equipment-",StringComparison.Ordinal))throw new InvalidDataException("Equipment revision must start with local-equipment-");
        var settings=new LocalEquipmentSettings(e.GetProperty("enabled").GetBoolean(),revision,e.GetProperty("smithyBuildingType").GetInt32(),
            e.GetProperty("orderSlots").GetInt32(),e.GetProperty("maxKvkStatus").GetInt32(),e.GetProperty("refine").GetBoolean(),
            e.GetProperty("awaken").GetBoolean(),e.GetProperty("awakeKvkStatus").GetInt32(),e.GetProperty("pageSlots").GetInt32(),
            Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(e.GetRawText()))).ToLowerInvariant())
            {CombatBonus=Opt("combatBonus"),QuickForge=Opt("quickForge"),QuickAwaken=Opt("quickAwaken"),TalentTree=Opt("talentTree"),TalentConvert=Opt("talentConvert")};
        if(settings.SmithyBuildingType!=31 || settings.OrderSlots is <1 or >10 || settings.MaxKvkStatus is <0 or >4 ||
           settings.AwakeKvkStatus is <0 or >4 || settings.PageSlots is <1 or >30)
            throw new InvalidDataException("Equipment settings out of range");
        return settings;
    }
}

public sealed class LocalEquipmentDeniedException(int code,string reason):Exception(reason){public int Code{get;}=code;}

public sealed class LocalEquipmentRules
{
    // Original ErrorCode values (protocol schema 1.1.12.20).
    public const int BadParam=4,Forbidden=8,ResourceNotEnough=110,BuildingNotFound=111,ItemNotEnough=121,HeroNotFound=155,
        EquipmentNotFound=7000,CannotEquipSlot=7001,OrderNotFound=7002,HeroNotHome=7003,CannotEquipLevel=7005,TrinketDuplicate=7006,
        CannotDecompose=7007,OrderFull=7008,KvkStatusLimit=7009,AlreadyAwake=7011;
    // EquipmentSlotType: Weapon..Feet 1..6, Trinket1 7, Trinket2 8; equipment_equipment.Type 7 = trinket.
    public const int TrinketType=7,Trinket1=7,Trinket2=8,SpecialStage=4,SkillEffect=90000,HoldPending=7004;
    // Client EquipData.RefineMaxTime (4) and RefineTimeFactor (25 %).
    public const int RefineMaxTime=4;

    public sealed record Cost(long Coin,int BluePrint,(int Id,long Count)[] Materials);
    public sealed record EquipRow(int Id,int Type,int Quality,int HeroLevel,long Power,int KvkStatus,bool Visible,int SuitGroup,bool CanDecompose,
        int ValidAwakeNum,Cost Cost,(int Type,double Value)[] Buffs);
    public sealed record TalentRow(int Id,long Power,(int Type,double Value)[] Buffs);
    public sealed record AwakeBuff(int AwakeNum,int KvkStatus,long Power,int BuffType,double Blank,double Talent);
    public sealed record SuitRow(int Group,int Count,(int Type,double Value)[] Buffs);
    public sealed record MaterialFormula(int Old,int New,int Value,long Coin,int Type);

    public LocalEquipmentSettings Settings {get;}
    private readonly Dictionary<int,EquipRow> _equipment=new();
    private readonly Dictionary<int,TalentRow> _talents=new();
    private readonly Dictionary<int,Cost> _refine=new();
    private readonly Dictionary<(int Equip,int Awake),(int Id,long Count)[]> _separate=new();
    private readonly Dictionary<(int Equip,int Awake),Cost> _expertise=new();
    private readonly Dictionary<int,List<AwakeBuff>> _awakeBuffs=new();
    private readonly Dictionary<int,List<SuitRow>> _suits=new();
    private readonly Dictionary<int,MaterialFormula> _compose=new();
    private readonly Dictionary<int,MaterialFormula> _decompose=new();
    private readonly Dictionary<int,long> _produce=new();
    private readonly SortedDictionary<int,long[]> _forge=new();
    private readonly Dictionary<int,int[]> _heroTrees=new();
    public int[] TalentTrees {get;}
    public int CriticalPercent {get;}
    public int MaterialOrderCount {get;}
    public IReadOnlyDictionary<int,EquipRow> Equipment=>_equipment;
    public IReadOnlyDictionary<int,long> ProduceSeconds=>_produce;
    public IReadOnlyDictionary<int,MaterialFormula> ComposeFormulas=>_compose;
    public IReadOnlyDictionary<int,MaterialFormula> DecomposeFormulas=>_decompose;

    public LocalEquipmentRules(VerifiedNativeRuleInput input,LocalEquipmentSettings settings)
    {
        Settings=settings;
        static int I(Dictionary<string,JsonElement> r,string k)=>r[k].GetInt32();
        static long L(Dictionary<string,JsonElement> r,string k)=>r[k].GetInt64();
        static double D(Dictionary<string,JsonElement> r,string k)=>r[k].GetDouble();
        static string S(Dictionary<string,JsonElement> r,string k)=>r[k].ValueKind==JsonValueKind.String?r[k].GetString()!:r[k].GetRawText();
        static bool Zone(Dictionary<string,JsonElement> r)=>S(r,"ZoneX") is "all" or "us";
        static (int,long)[] Materials(Dictionary<string,JsonElement> r,int count)=>Enumerable.Range(1,count)
            .Select(n=>(I(r,"Material"+n),L(r,"Value"+n))).Where(m=>m.Item1>0 && m.Item2>0).ToArray();
        static (int,double)[] Buffs(Dictionary<string,JsonElement> r)=>Enumerable.Range(1,3)
            .Select(n=>(I(r,"BuffType"+n),D(r,"BuffValue"+n))).Where(b=>b.Item1!=0).ToArray();
        foreach(var r in input.Table("equipment_equipment"))
        {
            if(!Zone(r))continue;
            var row=new EquipRow(I(r,"ID"),I(r,"Type"),I(r,"Quality"),I(r,"HeroLevel"),L(r,"Power"),I(r,"KvkStatus"),I(r,"IsVisible")==1,I(r,"SuitGroup"),
                I(r,"CanBeDecomposed")==1,I(r,"ValidAwakeNum"),new(L(r,"Coin"),I(r,"BluePrint"),Materials(r,5)),Buffs(r));
            if(row.Type is <1 or >7 || row.Quality is <1 or >5 || !_equipment.TryAdd(row.Id,row))throw new InvalidDataException("Invalid original equipment row");
        }
        foreach(var r in input.Table("equipment_talent"))_talents.Add(I(r,"ID"),new(I(r,"ID"),L(r,"Power"),Buffs(r)));
        foreach(var r in input.Table("equipment_refine"))if(Zone(r))_refine.Add(I(r,"ID"),new(L(r,"Coin"),I(r,"BluePrint"),Materials(r,5)));
        foreach(var r in input.Table("equipment_separate"))
            if(I(r,"Expertise")==0)_separate.TryAdd((I(r,"EquipmentID"),I(r,"AwakeNum")),Materials(r,5));
        foreach(var r in input.Table("equipment_expertise"))
            if(Zone(r))_expertise.TryAdd((I(r,"EquipmentID"),I(r,"AwakeNum")),new(L(r,"Coin"),I(r,"BluePrint"),Materials(r,3)));
        foreach(var r in input.Table("equipment_Awakebuff"))
            if(Zone(r))
            {
                if(!_awakeBuffs.TryGetValue(I(r,"EquipmentID"),out var list))_awakeBuffs[I(r,"EquipmentID")]=list=[];
                list.Add(new(I(r,"AwakeNum"),I(r,"KvkStaus"),L(r,"Power"),I(r,"BuffType"),D(r,"BlankBuffValue"),D(r,"TalentBuffValue")));
            }
        foreach(var r in input.Table("equipment_suit"))
        {
            if(!_suits.TryGetValue(I(r,"SuitGroup"),out var list))_suits[I(r,"SuitGroup")]=list=[];
            list.Add(new(I(r,"SuitGroup"),I(r,"SuitNum"),Buffs(r)));
        }
        foreach(var r in input.Table("equipment_material"))
            if(!_compose.TryAdd(I(r,"OldMaterial"),new(I(r,"OldMaterial"),I(r,"NewMaterial"),I(r,"Value"),0,I(r,"Type"))))
                throw new InvalidDataException("Ambiguous original material compose formula");
        foreach(var r in input.Table("equipment_DecomposeMaterial"))
            if(!_decompose.TryAdd(I(r,"OldMaterial"),new(I(r,"OldMaterial"),I(r,"NewMaterial"),I(r,"Value"),L(r,"Coin"),I(r,"Type"))))
                throw new InvalidDataException("Ambiguous original material decompose formula");
        foreach(var r in input.Table("equipment_smithy"))_produce.Add(I(r,"Material"),L(r,"ProduceTime"));
        foreach(var r in input.Table("equipment_forge"))
            if(I(r,"Type")==0)_forge.Add(I(r,"Times"),Enumerable.Range(0,5).Select(n=>L(r,"Stage"+n)).ToArray());
        var tags=input.Table("hero_Tag").Select(r=>I(r,"Id")).ToHashSet();
        foreach(var r in input.Table("talent_hero"))_heroTrees[I(r,"HeroId")]=[I(r,"TalentTree1"),I(r,"TalentTree2"),I(r,"TalentTree3")];
        TalentTrees=_heroTrees.Values.SelectMany(t=>t).Where(t=>t>0 && tags.Contains(t)).Distinct().Order().ToArray();
        CriticalPercent=input.Table("gdconst_const").Single(r=>S(r,"Key")=="Equipment_Critical_Probability")["Value"].GetInt32();
        // gdconst_const 132 One_Group_Material_Produce_Count (15): the client shows "x15" per order
        // (UIObjectEquipMaterial InitData, main-chunk local 49, fallback 10) and sends it as Count.
        MaterialOrderCount=input.Table("gdconst_const").Single(r=>S(r,"Key")=="One_Group_Material_Produce_Count")["Value"].GetInt32();
        LoadSubstitutes(input);
        if(_equipment.Count==0 || _produce.Count==0 || _forge.Count==0 || _forge.Values.Any(w=>w.Sum()!=10000 || w.Any(x=>x<0)) ||
           !_forge.ContainsKey(1) || TalentTrees.Length==0 || CriticalPercent is <0 or >100 || MaterialOrderCount is <1 or >1000)
            throw new InvalidDataException("Incomplete original equipment tables");
    }

    // ---- table queries ----
    public EquipRow Row(int cfg)=>_equipment.TryGetValue(cfg,out var row)?row:throw new LocalEquipmentDeniedException(BadParam,"unknown-equipment");
    public TalentRow? Talent(int cfg)=>_talents.GetValueOrDefault(cfg);
    public Cost? RefineCost(int cfg)=>_refine.GetValueOrDefault(cfg);
    public Cost? AwakeCost(int cfg,int level)=>_expertise.GetValueOrDefault((cfg,level));
    public (int Id,long Count)[] Separate(int cfg,int awake)=>_separate.TryGetValue((cfg,awake),out var list)?list:
        throw new LocalEquipmentDeniedException(CannotDecompose,"no-separate-row");
    // equipment_material: Type 1 = 4 materials -> next quality, Type 2 = 30 blueprint fragments (22xxx) -> blueprint (21xxx),
    // Type 3 = 10 -> 1. The request names the input (UIObjectEquipMaterial.ComposeEquipMaterial sends formula.OldMaterial).
    public MaterialFormula ComposeFormula(int itemId)=>_compose.TryGetValue(itemId,out var formula)?formula:
        throw new LocalEquipmentDeniedException(BadParam,"compose-formula-unknown:"+itemId.ToString(CultureInfo.InvariantCulture));
    public long[] ForgeStages(int times)=>_forge[Math.Clamp(times,_forge.Keys.Min(),_forge.Keys.Max())];
    public int MaxForgeTimes=>_forge.Keys.Max();
    public bool HeroHasTree(int heroId,int tree)=>tree>0 && _heroTrees.TryGetValue(heroId,out var trees) && trees.Contains(tree);
    public bool SlotFits(int type,int slot)=>type==TrinketType?slot is Trinket1 or Trinket2:slot==type;

    // Original client EquipHandler.ParseAwakeLevel(x)=floor(x/10)+1 for x>0.
    public static int WireAwake(int level)=>level<=0?0:checked((level-1)*10+1);

    // Own rule: forge roll per original equipment_forge (Type 0) row "Times"
    // = crafts of this configuration since its last special talent (+1).
    // Stage 4 = special talent; stages 0..3 become refine progress (RefineTimes).
    public int RollForgeStage(int times,Func<long,long> random)
    {
        var weights=ForgeStages(times);var pick=random(10000);
        for(var stage=0;stage<weights.Length;stage++){if(pick<weights[stage])return stage;pick-=weights[stage];}
        throw new InvalidDataException("Forge weights exhausted");
    }
    public double SpecialProbability(int times)=>ForgeStages(times)[SpecialStage]/10000.0;
    public int RandomTree(Func<long,long> random)=>ChoosableTrees[(int)random(ChoosableTrees.Length)];
    // local-equipment-rest-v1 (equipment.talentTree): the client's talent choice panel (UIObjectBlackSmithsShopSystem
    // BtnTalent1..5, 16) offers infantry 1, archer 2, cavalry 3, integration 4, leadership 5 and vehicle 16 only; with the
    // switch the random special talent and 9710 use exactly these trees. Without it: every talent_hero tree (local-equipment-v1).
    public static readonly int[] ClientTrees=[1,2,3,4,5,16];
    public int[] ChoosableTrees=>Settings.TalentTree?ClientTrees.Where(TalentTrees.Contains).ToArray():TalentTrees;

    // ---- local-equipment-rest-v1: quick forge / quick refine / quick awaken substitutes (EquipHandler P58/P64-66) ----
    // Material chests per quality (EquipHandler main L867 MaterialChoiceChestIds = 8011..8015) and blueprint boxes
    // (equipment_BlueprintBox.BOX_ID) count 1:1; lower materials (equipment_material Type 1 chain) count 1/Value per tier;
    // blueprint fragments (Type 2) 1/30. Own rule: each listed source is consumed exactly as listed, the credit is floored.
    public const int MaterialChestBase=8010;
    private Dictionary<int,int>? _quality;private HashSet<int>? _boxes;
    public void LoadSubstitutes(VerifiedNativeRuleInput input)
    {
        _quality=input.Table("equipment_MaterialQuality").ToDictionary(r=>r["MATERIAL"].GetInt32(),r=>r["QUALITY"].GetInt32());
        _boxes=input.Table("equipment_BlueprintBox").Select(r=>r["BOX_ID"].GetInt32()).ToHashSet();
    }
    public long SubstituteCredit(int need,bool blueprint,int source,long count)
    {
        if(count<=0)return 0;
        if(source==need)return count;
        if(blueprint)
        {
            if(_compose.TryGetValue(source,out var f) && f.Type==2 && f.New==need)return count/f.Value;
            return _boxes is not null && _boxes.Contains(source)?count:0;
        }
        // Ancestors of the needed material (lower tiers) with their factor.
        long factor=1;var tier=need;
        for(var depth=0;depth<8;depth++)
        {
            if(_quality is not null && _quality.TryGetValue(tier,out var q) && source==MaterialChestBase+q)return count/factor;
            if(depth>0 && source==tier)return count/factor;
            var lower=_compose.Values.FirstOrDefault(x=>x.Type==1 && x.New==tier);
            if(lower is null)break;
            factor=checked(factor*lower.Value);tier=lower.Old;
            if(source==tier)return count/factor;
        }
        return 0;
    }

    // ---- power and buffs (equipped equipment only) ----
    public long Power(int cfg,int talentTree,int awake)
    {
        var row=Row(cfg);var power=talentTree!=0 && Talent(cfg) is { } t?t.Power:row.Power;
        foreach(var buff in AwakeBuffs(cfg,awake))power=checked(power+buff.Power);
        return power;
    }
    public IEnumerable<AwakeBuff> AwakeBuffs(int cfg,int awake)=>_awakeBuffs.TryGetValue(cfg,out var list)
        ?list.Where(b=>b.AwakeNum>=1 && b.AwakeNum<=awake && (b.KvkStatus==0 || b.KvkStatus==Settings.AwakeKvkStatus)):[];
    // Commander-bound bonuses: base (or special-talent row when the hero has that
    // talent tree), awakening (talent value when matching) and set bonuses.
    public IReadOnlyDictionary<int,double> HeroBuffs(int heroId,IEnumerable<(int Cfg,int TalentTree,int Awake)> equipped)
    {
        var result=new SortedDictionary<int,double>();
        void Add(int type,double value){if(type!=0)result[type]=result.GetValueOrDefault(type)+value;}
        var groups=new Dictionary<int,int>();
        foreach(var (cfg,tree,awake) in equipped)
        {
            var row=Row(cfg);var match=HeroHasTree(heroId,tree);
            if(Settings.CombatBonus)
            {
                // local-equipment-combat-v1: client HeroHandler.GetHeroEquipmentsBuff (P161): KvK treasures 20201-20203 are
                // skipped (they act only in KvK modes, also not for sets); the talent row only when the hero has the tree, a
                // talent row exists and the base BuffType1 is not 90000 (skill effect); 90000 is never summed; awakening uses
                // the talent value only together with the talent row, otherwise the blank value.
                if(cfg is >=20201 and <=20203)continue;
                var talent=match && Talent(cfg) is { } t && (row.Buffs.Length==0 || row.Buffs[0].Type!=SkillEffect)?t:null;
                foreach(var (type,value) in talent?.Buffs??row.Buffs)if(type!=SkillEffect)Add(type,value);
                foreach(var buff in AwakeBuffs(cfg,awake))if(buff.BuffType!=SkillEffect)Add(buff.BuffType,talent is not null?buff.Talent:buff.Blank);
            }
            else
            {
                foreach(var (type,value) in match && Talent(cfg) is { } t?t.Buffs:row.Buffs)Add(type,value);
                foreach(var buff in AwakeBuffs(cfg,awake))Add(buff.BuffType,match?buff.Talent:buff.Blank);
            }
            if(row.SuitGroup>0)groups[row.SuitGroup]=groups.GetValueOrDefault(row.SuitGroup)+1;
        }
        foreach(var (group,count) in groups)
            if(_suits.TryGetValue(group,out var suits))
                foreach(var suit in suits.Where(s=>s.Count<=count))foreach(var (type,value) in suit.Buffs)Add(type,value);
        return result;
    }

    public static JsonObject Single(string id,int talentTree,int refineTimes,int refineCount,int awake,int heroId)=>new()
        {["Id"]=id,["TalentTree"]=talentTree,["RefineTimes"]=refineTimes,["AwakeLevel"]=WireAwake(awake),["HeroId"]=heroId,["RefineCount"]=refineCount};
    // Original client: cfgId = tonumber(Utils.Split(Id,"_")[1]) (EquipHandler AckHandlerGetEquipmentsList,
    // UIObjectBlackSmithsShopSystem.SetUIResult -> GetEquipmentCfg). Id = "<cfgId>_<serial>".
    public static string EquipId(int cfg,long serial)=>cfg.ToString(CultureInfo.InvariantCulture)+"_"+serial.ToString(CultureInfo.InvariantCulture);
    public static int CfgOf(string equipId)
    {
        var parts=equipId.Split('_');
        return parts.Length==2 && int.TryParse(parts[0],NumberStyles.None,CultureInfo.InvariantCulture,out var cfg)?cfg:throw new LocalEquipmentDeniedException(EquipmentNotFound,"equipment-id");
    }
    // Stored identity: (cfg, serial) of "<cfg>_<serial>", or of a legacy "<serial>_<cfg>" row written before
    // equipment-client-002 (still loads; such ids are not resolvable by the client).
    public static long SerialOf(string equipId,int cfg)
    {
        var parts=equipId.Split('_');
        if(parts.Length==2 && long.TryParse(parts[0],NumberStyles.None,CultureInfo.InvariantCulture,out var a) && long.TryParse(parts[1],NumberStyles.None,CultureInfo.InvariantCulture,out var b))
        {
            if(a==cfg)return b;
            if(b==cfg)return a;
        }
        throw new InvalidDataException("Stored equipment identity differs");
    }
}
