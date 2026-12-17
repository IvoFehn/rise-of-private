using System.Globalization;
using System.Text.Json;
using Rok.ProtocolInputs;

// Own rule revision local-commanders-v2 (docs/local-rules/commanders.md, section "local-commanders-v2").
// Optional object commanders.v2 of config/local-game-rules.json; absent or enabled=false = local-commanders-v1 unchanged.
//   equipmentTavern  HeroPoolMode 3 (EquMaterialPool, gacha_HeroGacha 3: key 190, gems 1000/10000, free per Free3CD)
//   pityDraws        per mode: after N-1 draws without a gacha_Gacha Reset=1 group the N-th draw comes from such a group (0 = off)
//   legend           HeroPoolMode 4 (ScriptPool = client LegendaryTavernMainPage) and 5 (OptionalScriptPool):
//                    key 567, gems 1000/10000, free per freeCooldownSeconds, daily limit, legend marks 568 per result,
//                    chest progress (legend_tavern_const Guarantee_Cnt), chest SelectBox_ID (rewards_select_Rewards),
//                    marks shop (Shop_Refresh_Day), banner legend_tavern_hero_picture
//   pieceExchangeRate universal sculptures (10000+Rare) per hero sculpture (ApiHeroPieceExchangeReq 380)
//   skillResetGems   gem price of ApiHeroResetSkillReq Buy=true (item 571 has no shop_shop row); 0 = Buy denied
public sealed record LocalLegendShopItem(int ItemId,long Price,long Limit);
public sealed record LocalLegendSettings(int[] Modes,int MinCityLevel,long FreeCooldownSeconds,int DailyLimit,long MarksPerHero,long MarksPerItem,
    int BoxDraws,int BannerGroup,IReadOnlyList<LocalLegendShopItem> Shop);
public sealed record LocalCommanderV2Settings(bool Enabled,bool EquipmentTavern,IReadOnlyDictionary<int,int> PityDraws,LocalLegendSettings Legend,
    int PieceExchangeRate,long SkillResetGems)
{
    private static readonly string[] Fields=["enabled","equipmentTavern","pityDraws","legend","pieceExchangeRate","skillResetGems"];
    private static readonly string[] LegendFields=["modes","minCityLevel","freeCooldownSeconds","dailyLimit","marksPerHero","marksPerItem","boxDraws","bannerGroup","shop"];
    public static LocalCommanderV2Settings Disabled {get;}=new(false,false,new Dictionary<int,int>(),new([],0,0,0,0,0,0,0,[]),1,0);
    public static LocalCommanderV2Settings Parse(JsonElement e)
    {
        static void Exact(JsonElement o,string[] names,string what)
        {
            if(o.ValueKind!=JsonValueKind.Object || !o.EnumerateObject().Select(p=>p.Name).Order(StringComparer.Ordinal).SequenceEqual(names.Order(StringComparer.Ordinal)))
                throw new InvalidDataException("Exact local commander v2 settings required: "+what);
        }
        Exact(e,Fields,"v2");var l=e.GetProperty("legend");Exact(l,LegendFields,"v2.legend");
        var pity=e.GetProperty("pityDraws").EnumerateObject().ToDictionary(p=>int.Parse(p.Name,NumberStyles.None,CultureInfo.InvariantCulture),p=>p.Value.GetInt32());
        var shop=l.GetProperty("shop").EnumerateArray().Select(s=>
        {
            Exact(s,["itemId","price","limit"],"v2.legend.shop[]");
            return new LocalLegendShopItem(s.GetProperty("itemId").GetInt32(),s.GetProperty("price").GetInt64(),s.GetProperty("limit").GetInt64());
        }).ToArray();
        var legend=new LocalLegendSettings(l.GetProperty("modes").EnumerateArray().Select(m=>m.GetInt32()).ToArray(),l.GetProperty("minCityLevel").GetInt32(),
            l.GetProperty("freeCooldownSeconds").GetInt64(),l.GetProperty("dailyLimit").GetInt32(),l.GetProperty("marksPerHero").GetInt64(),
            l.GetProperty("marksPerItem").GetInt64(),l.GetProperty("boxDraws").GetInt32(),l.GetProperty("bannerGroup").GetInt32(),shop);
        var s=new LocalCommanderV2Settings(e.GetProperty("enabled").GetBoolean(),e.GetProperty("equipmentTavern").GetBoolean(),pity,legend,
            e.GetProperty("pieceExchangeRate").GetInt32(),e.GetProperty("skillResetGems").GetInt64());
        if(pity.Any(p=>p.Key is <1 or >5 || p.Value is <0 or >1000) || legend.Modes.Any(m=>m is not (4 or 5)) || legend.Modes.Distinct().Count()!=legend.Modes.Length ||
           legend.MinCityLevel is <1 or >25 || legend.FreeCooldownSeconds<0 || legend.DailyLimit is <1 or >10_000 || legend.MarksPerHero<0 || legend.MarksPerItem<0 ||
           legend.BoxDraws is <0 or >100_000 || legend.BannerGroup<0 || shop.Any(i=>i.ItemId<1 || i.Price<1 || i.Limit<1) || shop.Select(i=>i.ItemId).Distinct().Count()!=shop.Length ||
           s.PieceExchangeRate is <1 or >100 || s.SkillResetGems<0)
            throw new InvalidDataException("Local commander v2 settings out of range");
        return s;
    }
}

// Original 1.1.12.20 tables used by local-commanders-v2 beyond the v1 set.
public sealed class LocalLegendTavern
{
    public const int LegendPool=4,OptionalLegendPool=5,LegendMarks=568,SkillResetItem=571,UniversalPieceBase=10000;
    public LocalCommanderV2Settings Settings {get;}
    public int BoxDraws {get;}                       // legend_tavern_const Guarantee_Cnt unless configured
    public long ShopRefreshMs {get;}                 // legend_tavern_const Shop_Refresh_Day
    public int SelectBoxId {get;}                    // legend_tavern_const SelectBox_ID (item 8044, Target 3 choice chest)
    public IReadOnlyList<(int Type,int SubType,long Value)> BoxChoices {get;}  // rewards_select_Rewards ID = SelectBox_ID
    public (int Group,int Hero1,int Hero2,string Banner) Banner {get;}
    public long TalentResetGems {get;}               // shop_shop RealPrice of ITM_Hero_Reset_Talent (item 131)
    private readonly Dictionary<(int Hero,int Plan),(int Id,int Level)[]> _plans=new();
    private readonly HashSet<int> _items=new();

    public LocalLegendTavern(VerifiedNativeRuleInput input,LocalCommanderV2Settings settings)
    {
        Settings=settings;
        static int I(Dictionary<string,JsonElement> r,string k)=>r[k].GetInt32();
        static string S(Dictionary<string,JsonElement> r,string k)=>r[k].ValueKind==JsonValueKind.String?r[k].GetString()!:r[k].GetRawText();
        var consts=input.Table("legend_tavern_const");
        long Const(string key)
        {
            var rows=consts.Where(r=>S(r,"Key")==key).ToArray();
            var row=rows.FirstOrDefault(r=>S(r,"ZoneX")=="all")??rows.FirstOrDefault(r=>S(r,"ZoneX")=="us")??throw new InvalidDataException("legend_tavern_const row absent: "+key);
            return row["Value"].GetInt64();
        }
        BoxDraws=settings.Legend.BoxDraws>0?settings.Legend.BoxDraws:checked((int)Const("Guarantee_Cnt"));
        ShopRefreshMs=checked(Const("Shop_Refresh_Day")*86_400_000);
        SelectBoxId=checked((int)Const("SelectBox_ID"));
        BoxChoices=input.Table("rewards_select_Rewards").Where(r=>I(r,"ID")==SelectBoxId).Select(r=>(I(r,"Type"),I(r,"SubType"),r["Value"].GetInt64())).ToArray();
        foreach(var r in input.Table("items_items"))_items.Add(I(r,"ID"));
        var banner=input.Table("legend_tavern_hero_picture").FirstOrDefault(r=>I(r,"GroupId")==settings.Legend.BannerGroup);
        Banner=banner is null?(0,0,0,""):(I(banner,"GroupId"),I(banner,"ShowHeroId1"),I(banner,"ShowHeroId2"),S(banner,"Banner"));
        var resetTalent=input.Table("shop_shop").FirstOrDefault(r=>S(r,"ItemID")=="ITM_Hero_Reset_Talent" && r["Schema"].GetInt64()==0);
        TalentResetGems=resetTalent is null?0:resetTalent["RealPrice"].GetInt64();
        foreach(var r in input.Table("Talent_Preset_talent"))
        {
            if(S(r,"ZoneX")!="all")continue;
            // Tolerant parse (client ParseTalentPresetTalent skips invalid nodes as well).
            var nodes=new List<(int,int)>();
            foreach(var part in S(r,"Talent").Split(';',StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries))
                if(part.Split(':') is [var id,var level] && int.TryParse(id,NumberStyles.Integer,CultureInfo.InvariantCulture,out var t) &&
                   int.TryParse(level,NumberStyles.Integer,CultureInfo.InvariantCulture,out var l) && t>0 && l>0)nodes.Add((t,l));
            _plans.TryAdd((I(r,"HeroID"),I(r,"PlanID")),nodes.ToArray());
        }
        if(settings.Enabled && (BoxDraws<1 || ShopRefreshMs<=0 || BoxChoices.Count==0 || BoxChoices.Any(c=>c.Type!=2 || !_items.Contains(c.SubType) || c.Value<1) ||
           settings.Legend.Shop.Any(i=>!_items.Contains(i.ItemId))))
            throw new InvalidDataException("Incomplete original legend tavern tables or unknown shop item");
    }
    public bool IsLegend(int mode)=>Settings.Enabled && Settings.Legend.Modes.Contains(mode);
    public bool IsItem(int id)=>_items.Contains(id);
    public (int Id,int Level)[]? Plan(int hero,int plan)=>_plans.GetValueOrDefault((hero,plan));
    public int Pity(int mode)=>Settings.Enabled?Settings.PityDraws.GetValueOrDefault(mode):0;
    public long Period(long nowMs)=>nowMs/ShopRefreshMs;
    public long NextRefresh(long nowMs)=>checked((Period(nowMs)+1)*ShopRefreshMs);
    public LocalLegendShopItem? ShopItem(int id)=>Settings.Legend.Shop.FirstOrDefault(i=>i.ItemId==id);

    // ApiTavernInfoAck.LtInfo (LegendTavernInfo): GuaranteeCnt = chests ready, Prog/ProgMax = draws toward the next chest.
    public Dictionary<string,object?> Info(int boxes,int progress)=>new()
    {
        ["GuaranteeCnt"]=boxes,["GuaranteeProg"]=progress,["GuaranteeProgMax"]=BoxDraws,["ShowHero"]=Banner.Group,
        ["SelectBoxId"]=SelectBoxId.ToString(CultureInfo.InvariantCulture),["ShowHeroIdOne"]=Banner.Hero1,["ShowHeroIdTwo"]=Banner.Hero2,["ShowHeroBanner"]=Banner.Banner
    };
    // Legend marks per draw result (own rule): hero items marksPerHero, every other result marksPerItem.
    public long Marks(bool hero)=>hero?Settings.Legend.MarksPerHero:Settings.Legend.MarksPerItem;

    // Explicit local test allocation for the v2 client test (-FixtureCommander tavern-v2 / --recovery-commander-fixture),
    // never a reward: tavern keys (silver 47, gold 48, equipment 190, legend 567), legend marks 568, skill reset 571,
    // talent reset 131, all universal sculptures 10001-10005, and the legend chest state 1 chest + BoxDraws-3 progress.
    public static readonly IReadOnlyDictionary<int,long> FixtureItems=new Dictionary<int,long>
        {[47]=10,[48]=10,[190]=20,[567]=30,[LegendMarks]=600,[SkillResetItem]=3,[131]=3,[10001]=100,[10002]=100,[10003]=100,[10004]=100,[10005]=100};
    public static List<object> PrepareFixture(LocalCommanderStore store,long account,long character,string keyPrefix)
    {
        if(!store.Rules.V2)throw new InvalidDataException("Commander fixture tavern-v2 requires commanders.v2.enabled (local-commanders-v2)");
        var granted=store.GrantTestItems(account,character,keyPrefix+"-v2-items",FixtureItems);
        var boxes=store.Rules.Legend.IsLegend(LegendPool)?store.SetLegendTestState(account,character,keyPrefix+"-v2-legend",1,store.Rules.Legend.BoxDraws-3):null;
        return
        [
            new{operation="explicit-test-allocation",items=FixtureItems.OrderBy(i=>i.Key).Select(i=>new{id=i.Key,count=i.Value}),granted.ItemEventId},
            new{operation="explicit-test-allocation",legendChests=boxes is null?0:1,legendProgress=boxes is null?0:store.Rules.Legend.BoxDraws-3,legendProgressMax=store.Rules.Legend.BoxDraws}
        ];
    }
}
