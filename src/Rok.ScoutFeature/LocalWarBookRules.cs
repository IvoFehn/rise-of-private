using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

// Own rule local-warbooks-v1 (docs/local-rules/formation.md, section "Kriegsbücher"). Every value comes from the
// original 1.1.12.20 tables; the draw procedure itself is an own rule (the original server logic is not in the client):
//  - formation_warbook: one row per war-book configuration (ID = items_items ID, OpType 70). Type 1..4 = slot
//    (book, instrument, flag, medal), Formation = formation it belongs to (FormationClass match), Quality 3..5,
//    Power (commander power), the last digit of the ID = number of inscriptions (affixes) 0..2 (tens digit = variant).
//  - attributes: three attribute slots s = 1..3 (attack / defence / health). Per slot a pool index k = 1..9 is drawn
//    weighted by BuffPool<k>_Odd; k = 1 uses the slot's base pool BuffPool<s>, k >= 2 the variant BuffPool<k>_<s>.
//    One formation_gacha row (PoolId = pool) is drawn uniformly: WarBookBuff {Type = BuffType, Val = BuffVal},
//    SingleWarBook.BuffIds = the drawn formation_gacha IDs.
//  - inscriptions: N distinct affixes, each from a uniformly chosen non-zero SkillPool1..12 (formation_skill_gacha).
//  - re-roll (refine): same procedure with formation_rerandom (Class, Odds1..9), locked attribute slots keep their
//    value; cost RerandomCostItem2 (60032, quality 4) / RerandomCostItem1 (60031, quality 5) x 1 / RerandomLockCost1 /
//    RerandomLockCost2 (0/1/2 locks, client GetReRandItemId/GetReRandCost), at most RerandomLimit (10) re-rolls.
//  - recycling: formation_recycle (Quality, AffixNum) -> RecycleItemId1 x RecycleItemNum1 (+ Id2 x Num2 when Id2 > 0).
//  - normal shop: formation_warbook_normal_shop (Costs, LimitNum per UTC day, Discount, ItemId).
public sealed class LocalWarBookRules
{
    public const string Revision="local-warbooks-v1";
    public const int Slots=4,AttributeSlots=3,PoolKinds=9;
    // Original .ErrorCode values used by the war-book commands.
    public const int WarBookCanNotSlot=7021,HeroNotHome=7022,WarBookTrinketDup=7024,WarBookNotFound=7027,WarBookNumLimit=7028,WarBookNotSuit=7030,
        CantSellEquipped=7031,CantSellLocked=7032,WarBookNotOnHero=7037,ShopNotFound=7038,ShopItemNotEnough=7039,ShopNumLimit=7040,OffHeroNotHome=7041,
        AlreadyRerand=7042,RerandomTimeLimit=7044,AttrLimit=7047;
    public sealed record Book(int Id,int Type,int Formation,int Class,int Quality,long Power,int HeroLevel,int KvkStatus,int Affixes,
        int[] BasePools,int[][] VariantPools,int[] Odds,int[] SkillPools);
    public sealed record RerollRow(int Class,int[] BasePools,int[][] VariantPools,int[] Odds);
    public sealed record GachaRow(int Id,int Type,double Value);
    public sealed record ShopGoods(int Id,int Order,int CostItem,long CostCount,int LimitNum,int Discount,int ItemId);
    public sealed record Recycle(int Item1,long Count1,int Item2,long Count2);

    public IReadOnlyDictionary<int,Book> Books {get;}
    public IReadOnlyDictionary<int,GachaRow[]> Pools {get;}
    public IReadOnlyDictionary<int,int[]> SkillPools {get;}
    public IReadOnlyDictionary<int,RerollRow> Rerolls {get;}
    public IReadOnlyDictionary<(int Quality,int Affixes),Recycle> Recycling {get;}
    public IReadOnlyList<ShopGoods> Shop {get;}
    public IReadOnlySet<int> AffixIds {get;}
    public IReadOnlyDictionary<int,long> Power {get;}
    public long StockLimit {get;}
    public int RerandomLimit {get;}
    public int RerandomItemQuality5 {get;}
    public int RerandomItemQuality4 {get;}
    public long LockCost1 {get;}
    public long LockCost2 {get;}
    // Client HeroFormationHandler.GetRecastItemId (proto 124): 60033 resets the re-roll counter (own rule: one per reset).
    public const int RecastItem=60033;

    // ---- local-warbook-upgrades-v1 (engrave / convert / sharpen, docs/local-rules/formation.md section 15) ----
    public const string UpgradeRevision="local-warbook-upgrades-v1";
    // Original .ErrorCode values.
    public const int AffixCfgNotFound=7033,EnchantNotFound=7034,WarBookCfgNotFound=7035,EnchantCfgErr=7036;
    // HeroFormationData.WarBookEnhanceItemOpType (= items_items OpType 71 of the inscription items 61000..61271).
    public const int EnchantItemOpType=71;
    // UIObjectFormationEntrancePage.OnInit: quenchBuffValMap = GetBuffValRangeByPool(999998) (proto 160: max BuffVal per BuffType).
    public const int SmeltRangePool=999998;
    public sealed record Affix(int Id,int Type,int Slot,int Formation);
    public sealed record Enchant(int Item,int Type,int Class,int Quality,int Affix);
    public IReadOnlyDictionary<int,Affix> Affixes {get;}
    public IReadOnlyDictionary<(int Formation,int Slot,int Type),int> AffixByFormation {get;}
    public IReadOnlyDictionary<int,Enchant> Enchants {get;}
    public IReadOnlyDictionary<int,double> SmeltSteps {get;}
    public IReadOnlyDictionary<int,double> SmeltMax {get;}
    public int SmeltItem {get;}
    public long SmeltCount {get;}
    public int TransItem {get;}
    public int TransFragmentItem {get;}
    public IReadOnlyDictionary<(int Type,int Formation),int[]> Exchange {get;}
    public IReadOnlyDictionary<int,(long Single,long Double)> ExchangeCost {get;}
    public int LittleGuarantee {get;}
    public int BigGuarantee {get;}
    public IReadOnlyDictionary<int,(int Type,int Formation)> TypeExchange {get;}

    public LocalWarBookRules(Func<string,Dictionary<string,JsonElement>[]> table)
    {
        static int I(Dictionary<string,JsonElement> r,string k)=>r.TryGetValue(k,out var v) && v.ValueKind==JsonValueKind.Number?(int)v.GetDouble():0;
        static double D(Dictionary<string,JsonElement> r,string k)=>r.TryGetValue(k,out var v) && v.ValueKind==JsonValueKind.Number?v.GetDouble():0;
        static string S(Dictionary<string,JsonElement> r,string k)=>r.TryGetValue(k,out var v) && v.ValueKind==JsonValueKind.String?v.GetString()??"":"";
        static int[] Base(Dictionary<string,JsonElement> r)=>Enumerable.Range(1,AttributeSlots).Select(s=>I(r,"BuffPool"+s)).ToArray();
        static int[][] Variants(Dictionary<string,JsonElement> r)=>Enumerable.Range(2,PoolKinds-1).Select(k=>Enumerable.Range(1,AttributeSlots).Select(s=>I(r,$"BuffPool{k}_{s}")).ToArray()).ToArray();
        var books=new Dictionary<int,Book>();
        foreach(var r in table("formation_warbook").Where(r=>S(r,"ZoneX") is "all" or ""))
        {
            var id=I(r,"ID");
            books.Add(id,new(id,I(r,"Type"),I(r,"Formation"),I(r,"Class"),I(r,"Quality"),(long)D(r,"Power"),I(r,"HeroLevel"),I(r,"KvkStatus"),id%10,
                Base(r),Variants(r),Enumerable.Range(1,PoolKinds).Select(k=>I(r,$"BuffPool{k}_Odd")).ToArray(),
                Enumerable.Range(1,12).Select(k=>I(r,"SkillPool"+k)).ToArray()));
        }
        Books=books;
        Pools=table("formation_gacha").GroupBy(r=>I(r,"PoolId")).ToDictionary(g=>g.Key,g=>g.OrderBy(r=>I(r,"ID")).Select(r=>new GachaRow(I(r,"ID"),I(r,"BuffType"),D(r,"BuffVal"))).ToArray());
        SkillPools=table("formation_skill_gacha").GroupBy(r=>I(r,"PoolId")).ToDictionary(g=>g.Key,g=>g.OrderBy(r=>I(r,"ID")).Select(r=>I(r,"AffixId")).ToArray());
        Rerolls=table("formation_rerandom").GroupBy(r=>I(r,"Class")).ToDictionary(g=>g.Key,g=>
        {
            var r=g.First();return new RerollRow(g.Key,Base(r),Variants(r),Enumerable.Range(1,PoolKinds).Select(k=>I(r,"Odds"+k)).ToArray());
        });
        Recycling=table("formation_recycle").ToDictionary(r=>(I(r,"Quality"),I(r,"AffixNum")),r=>new Recycle(I(r,"RecycleItemId1"),I(r,"RecycleItemNum1"),I(r,"RecycleItemId2"),I(r,"RecycleItemNum2")));
        AffixIds=table("formation_affix").Select(r=>I(r,"Id")).ToHashSet();
        var shop=new List<ShopGoods>();
        foreach(var r in table("formation_warbook_normal_shop"))
        {
            // Costs '[{item,60001,20}]' (one item cost per row in 1.1.12.20).
            var m=Regex.Match(S(r,"Costs"),@"^\[\{item,(\d+),(\d+)\}\]$");
            if(!m.Success)throw new InvalidDataException("Unexpected original war-book shop cost: "+S(r,"Costs"));
            shop.Add(new(I(r,"Id"),I(r,"Order"),int.Parse(m.Groups[1].Value,CultureInfo.InvariantCulture),long.Parse(m.Groups[2].Value,CultureInfo.InvariantCulture),
                I(r,"LimitNum"),I(r,"Discount"),I(r,"ItemId")));
        }
        Shop=shop.OrderBy(g=>g.Id).ToArray();
        var consts=table("formation_const").Where(r=>S(r,"ZoneX") is "all" or "").GroupBy(r=>S(r,"Key")).ToDictionary(g=>g.Key,g=>D(g.First(),"Value"));
        double C(string key)=>consts.TryGetValue(key,out var v)?v:throw new InvalidDataException("Original formation_const missing: "+key);
        StockLimit=(long)C("StockLimit");RerandomLimit=(int)C("RerandomLimit");
        RerandomItemQuality5=(int)C("RerandomCostItem1");RerandomItemQuality4=(int)C("RerandomCostItem2");
        LockCost1=(long)C("RerandomLockCost1");LockCost2=(long)C("RerandomLockCost2");
        Power=books.ToDictionary(b=>b.Key,b=>b.Value.Power);
        // local-warbook-upgrades-v1 tables (docs/local-rules/formation.md section 15).
        var affixes=table("formation_affix").ToDictionary(r=>I(r,"Id"),r=>new Affix(I(r,"Id"),I(r,"Type"),I(r,"Slot"),I(r,"Formation_Id")));
        Affixes=affixes;
        AffixByFormation=affixes.Values.Where(a=>a.Formation>0).ToDictionary(a=>(a.Formation,a.Slot,a.Type),a=>a.Id);
        var enchantItems=table("items_items").Where(r=>I(r,"OpType")==EnchantItemOpType).ToDictionary(r=>I(r,"ID"),r=>I(r,"OpValue"));
        Enchants=table("formation_enchant").ToDictionary(r=>I(r,"Enchantid"),r=>new Enchant(I(r,"Enchantid"),I(r,"Type"),I(r,"Classid"),I(r,"Quality"),
            enchantItems.TryGetValue(I(r,"Enchantid"),out var affix)?affix:0));
        SmeltSteps=table("formation_smelt").ToDictionary(r=>I(r,"BuffType"),r=>D(r,"BuffVal"));
        SmeltMax=table("formation_gacha").Where(r=>I(r,"PoolId")==SmeltRangePool).GroupBy(r=>I(r,"BuffType")).ToDictionary(g=>g.Key,g=>g.Max(r=>D(r,"BuffVal")));
        SmeltItem=(int)C("Smelt_Item_Id");SmeltCount=(long)C("Smelt_Item_Value");
        TransItem=(int)C("Trans_Fms_Item_Id");TransFragmentItem=(int)C("Trans_Fms_Item_Fragment_Id");
        // local-warbook-rest-v1: guarantee counter start and the type converter items (formation_type_exchange, items OpType 81).
        LittleGuarantee=(int)C("Little_Guarantee_Num");BigGuarantee=(int)C("Big_Guarantee_Num");
        TypeExchange=table("formation_type_exchange").ToDictionary(r=>I(r,"ItemId"),r=>(Type:I(r,"Type"),Formation:I(r,"Formation")));
        Exchange=table("formation_formation_exchange_warbookid").ToDictionary(r=>(I(r,"Type"),I(r,"Formation")),
            r=>new[]{I(r,"WarbookID_Affix_None"),I(r,"WarbookID_Affix_Single"),I(r,"WarbookID_Affix_Double")});
        ExchangeCost=table("formation_formation_exchange_cost").ToDictionary(r=>I(r,"Affix_Quality"),r=>(Single:(long)I(r,"Single_Affix_Cost"),Double:(long)I(r,"Double_Affix_Cost")));
        // Pinned original shape: 243 inscription items 61000..61271 (OpType 71, OpValue = formation_affix Id), 17 sharpenable
        // attribute types each with a range in pool 999998, exchange targets that are quality-5 war books, cost rows -1/0/1/2.
        if(Enchants.Count!=243 || Enchants.Values.Any(e=>!affixes.ContainsKey(e.Affix) || e.Quality is <3 or >5) || SmeltSteps.Count!=17 ||
           SmeltSteps.Keys.Any(t=>!SmeltMax.ContainsKey(t)) || SmeltItem<=0 || SmeltCount<=0 || TransItem<=0 ||
           Exchange.Values.Any(ids=>ids.Any(id=>!books.TryGetValue(id,out var b) || b.Quality!=5)) || Exchange.Any(e=>e.Value.Select((id,n)=>books[id].Affixes==n).Any(ok=>!ok)) ||
           !new[]{-1,0,1,2}.All(ExchangeCost.ContainsKey) ||
           Exchange.Keys.Select(k=>k.Formation).Distinct().Any(f=>Enumerable.Range(1,4).Any(s=>!AffixByFormation.ContainsKey((f,s,1)) || !AffixByFormation.ContainsKey((f,s,2)))))
            throw new InvalidDataException("Original war-book upgrade tables differ from local-warbook-upgrades-v1");
        // Pinned original shape (1.1.12.20): 793 configurations in 4 slots, every drawn pool present.
        if(books.Count!=793 || books.Values.Any(b=>b.Type is <1 or >Slots || b.Quality is <3 or >5 || b.Affixes is <0 or >2) ||
           books.Values.Any(b=>Usable(b.BasePools,b.VariantPools,b.Odds).Any(p=>!Pools.ContainsKey(p))) || Shop.Count==0 || StockLimit<=0 || RerandomLimit<=0)
            throw new InvalidDataException("Original war-book tables differ from local-warbooks-v1");
    }
    private static IEnumerable<int> Usable(int[] basePools,int[][] variants,int[] odds)
    {
        for(var k=1;k<=PoolKinds;k++)
            if(odds[k-1]>0)for(var s=1;s<=AttributeSlots;s++){var p=k==1?basePools[s-1]:variants[k-2][s-1];if(p>0)yield return p;}
    }

    // "<cfgId>_<order>" (client BuildSingleWarBook, proto 4: Utils.Split(Id, "_"), cfgId = tonumber(part 1)).
    public static int ConfigId(string id)
    {
        var at=id.IndexOf('_');
        return at>0 && int.TryParse(id.AsSpan(0,at),NumberStyles.None,CultureInfo.InvariantCulture,out var cfg)?cfg:0;
    }
    public static string Key(int cfg,long order)=>cfg.ToString(CultureInfo.InvariantCulture)+"_"+order.ToString(CultureInfo.InvariantCulture);
    public Book Config(string id)=>Books.TryGetValue(ConfigId(id),out var b)?b:throw new LocalCommanderDeniedException(WarBookNotFound,"war-book-config");
    public bool IsWarBook(int itemId)=>Books.ContainsKey(itemId);

    private int Pool(int[] basePools,int[][] variants,int[] odds,int slot,Func<int,int> random)
    {
        var options=new List<(int Pool,int Odds)>();
        for(var k=1;k<=PoolKinds;k++)
        {
            var pool=k==1?basePools[slot-1]:variants[k-2][slot-1];
            if(pool>0 && odds[k-1]>0 && Pools.ContainsKey(pool))options.Add((pool,odds[k-1]));
        }
        if(options.Count==0)return 0;
        var roll=random(options.Sum(o=>o.Odds));
        foreach(var o in options){if(roll<o.Odds)return o.Pool;roll-=o.Odds;}
        return options[^1].Pool;
    }
    private (JsonObject Buff,int Id)? Draw(int pool,Func<int,int> random)
    {
        if(pool==0 || !Pools.TryGetValue(pool,out var rows) || rows.Length==0)return null;
        var row=rows[random(rows.Length)];
        return(new JsonObject{["Type"]=row.Type,["Val"]=row.Value},row.Id);
    }

    // A new war book (SingleWarBook document) of configuration cfg.
    public JsonObject Create(int cfg,long order,Func<int,int> random)
    {
        var b=Books.TryGetValue(cfg,out var book)?book:throw new InvalidDataException("Unknown war-book configuration "+cfg);
        var buffs=new JsonArray();var ids=new JsonArray();
        for(var s=1;s<=AttributeSlots;s++)
            if(Draw(Pool(b.BasePools,b.VariantPools,b.Odds,s,random),random) is { } d){buffs.Add(d.Buff);ids.Add(d.Id);}
        var affixes=new List<int>();
        var pools=b.SkillPools.Where(p=>p>0 && SkillPools.ContainsKey(p)).Distinct().ToArray();
        for(var attempt=0;affixes.Count<b.Affixes && pools.Length>0 && attempt<64;attempt++)
        {
            var list=SkillPools[pools[random(pools.Length)]];
            var affix=list[random(list.Length)];
            if(!affixes.Contains(affix))affixes.Add(affix);
        }
        return new JsonObject
        {
            ["Id"]=Key(cfg,order),["HeroId"]=0,["Buffs"]=buffs,["Affixs"]=new JsonArray(affixes.Select(a=>(JsonNode)a).ToArray()),["Lock"]=false,["IsSelected"]=false,
            ["BuffIds"]=ids,["LockAttr0"]=false,["LockAttr1"]=false,["LockAttr2"]=false,["RerandomTimes"]=0,["LittleGuarantee"]=0,["BigGuarantee"]=0
        };
    }

    // Test allocation only: a regular draw whose first affix is replaced by the first formation-bound (Type 1) affix of the
    // book's own skill pools when the draw has none (books without affixes or without such a pool stay unchanged).
    public JsonObject CreateWithExclusiveAffix(int cfg,long order,Func<int,int> random)
    {
        var book=Create(cfg,order,random);
        var list=(book["Affixs"] as JsonArray??[]).Select(a=>a!.GetValue<int>()).ToList();
        if(list.Count==0 || list.Any(a=>Affixes.TryGetValue(a,out var x) && x.Type==1))return book;
        var exclusive=Books[cfg].SkillPools.Where(p=>p>0 && SkillPools.ContainsKey(p)).SelectMany(p=>SkillPools[p])
            .Where(a=>Affixes.TryGetValue(a,out var x) && x.Type==1 && !list.Contains(a)).Select(a=>(int?)a).FirstOrDefault();
        if(exclusive is int e){list[0]=e;book["Affixs"]=new JsonArray(list.Select(a=>(JsonNode)a).ToArray());}
        return book;
    }

    public static bool[] Locks(JsonObject book)=>Enumerable.Range(0,AttributeSlots).Select(i=>book["LockAttr"+i]?.GetValue<bool>()==true).ToArray();
    // Re-roll cost (item, count) of a book with its current locks; quality 3 cannot be refined (GetReRandItemId nil).
    public (int Item,long Count) RerollCost(JsonObject book)
    {
        var b=Config((string)book["Id"]!);
        var item=b.Quality switch{5=>RerandomItemQuality5,4=>RerandomItemQuality4,_=>throw new LocalCommanderDeniedException(WarBookNotSuit,"quality-not-refinable")};
        var locks=Locks(book).Count(l=>l);
        return(item,locks switch{0=>1,1=>LockCost1,2=>LockCost2,_=>throw new LocalCommanderDeniedException(AttrLimit,"all-attributes-locked")});
    }
    // New attribute values for the unlocked slots (locked slots keep their buff and BuffId).
    public (JsonArray Buffs,JsonArray Ids) Reroll(JsonObject book,Func<int,int> random)
    {
        var b=Config((string)book["Id"]!);
        var r=Rerolls.TryGetValue(b.Class,out var row)?row:new RerollRow(b.Class,b.BasePools,b.VariantPools,b.Odds);
        var locks=Locks(book);
        var oldBuffs=book["Buffs"] as JsonArray??[];var oldIds=book["BuffIds"] as JsonArray??[];
        var buffs=new JsonArray();var ids=new JsonArray();
        for(var s=1;s<=AttributeSlots;s++)
        {
            if(locks[s-1] && s<=oldBuffs.Count){buffs.Add(oldBuffs[s-1]!.DeepClone());ids.Add(s<=oldIds.Count?oldIds[s-1]!.DeepClone():0);continue;}
            if(Draw(Pool(r.BasePools,r.VariantPools,r.Odds,s,random),random) is { } d){buffs.Add(d.Buff);ids.Add(d.Id);}
        }
        return(buffs,ids);
    }
    // ---- local-warbook-upgrades-v1 ----
    // Engrave (UIObjectFormationEntrancePage.PrepareEnhanceListData, proto 47): the item's formation_enchant row fits when
    // Quality = book quality and (Type 5 and Classid = book Class, or Type = book slot). The book's inscriptions are
    // replaced by the item's affix (OpValue); original text: "Dadurch werden alle bisherigen Inschriften ... ersetzt".
    public int EngraveAffix(JsonObject book,int item)
    {
        var b=Config((string)book["Id"]!);
        if(!Enchants.TryGetValue(item,out var e))throw new LocalCommanderDeniedException(EnchantNotFound,"not-an-inscription-item");
        if(e.Quality!=b.Quality || !(e.Type==5 && e.Class==b.Class || e.Type!=5 && e.Type==b.Type))throw new LocalCommanderDeniedException(EnchantCfgErr,"inscription-does-not-fit");
        if(!Affixes.ContainsKey(e.Affix))throw new LocalCommanderDeniedException(AffixCfgNotFound,"inscription-affix");
        return e.Affix;
    }
    // Sharpen (UIObjectFormationEntrancePage.ShowQuenchBuffs/CanQuenchBuff, protos 11/12): BuffType listed in formation_smelt
    // and value below the pool-999998 maximum; new value = value + min(BuffVal, max - value). Legendary books only (original text).
    public double SharpenedValue(JsonObject book,int index)
    {
        var b=Config((string)book["Id"]!);
        if(b.Quality!=5)throw new LocalCommanderDeniedException(WarBookNotSuit,"sharpen-not-legendary");
        if(book["Buffs"] is not JsonArray buffs || index<0 || index>=buffs.Count || index>=AttributeSlots)throw new LocalCommanderDeniedException(LocalFormationRules.BadParam,"sharpen-index");
        var type=buffs[index]!["Type"]!.GetValue<int>();var value=buffs[index]!["Val"]!.GetValue<double>();
        if(!SmeltSteps.TryGetValue(type,out var step) || !SmeltMax.TryGetValue(type,out var max) || value>=max-1e-9)
            throw new LocalCommanderDeniedException(AttrLimit,"attribute-not-sharpenable");
        return Math.Round(value+Math.Min(step,max-value),6);
    }
    // Convert to another formation (HeroFormationHandler.GetTransformedWarbookFakeCfgId proto 56, GetWarbookTransformCost proto 158):
    // target configuration from formation_formation_exchange_warbookid (Type, target formation) by number of inscriptions;
    // cost Trans_Fms_Item_Id (64050) x formation_formation_exchange_cost by the best inscription kind (special 1 > rare 2 >
    // ordinary 0 > none -1), Single (0/1 inscription) or Double (2). Same formation class and a lower target formation level: free.
    public (int Target,int Item,long Count) ConvertTarget(JsonObject book,int formation,LocalFormationRules formations)
    {
        var b=Config((string)book["Id"]!);
        if(b.Quality!=5)throw new LocalCommanderDeniedException(WarBookNotSuit,"convert-not-legendary");
        var affixes=(book["Affixs"] as JsonArray??[]).Select(a=>a!.GetValue<int>()).ToArray();
        if(formation==b.Formation || affixes.Length>2 || !Exchange.TryGetValue((b.Type,formation),out var ids))throw new LocalCommanderDeniedException(WarBookCfgNotFound,"convert-target");
        var kinds=affixes.Select(a=>Affixes.TryGetValue(a,out var x)?x.Type:throw new LocalCommanderDeniedException(AffixCfgNotFound,"convert-affix")).ToArray();
        var quality=kinds.Contains(1)?1:kinds.Contains(2)?2:kinds.Contains(0)?0:-1;
        var cost=ExchangeCost[quality];
        long count=affixes.Length==2?cost.Double:cost.Single;
        if(formations.SameClass(b.Formation,formation) && formations.Rows.TryGetValue(b.Formation,out var from) && formations.Rows.TryGetValue(formation,out var to) &&
           to.FormationLevel<from.FormationLevel)count=0;
        return(ids[affixes.Length],TransItem,count);
    }
    // Formation-bound (special 1 / rare 2) inscriptions follow the new formation (same slot and kind); ordinary ones stay.
    public int ConvertAffix(int affix,int formation)=>Affixes.TryGetValue(affix,out var a) && a.Formation>0
        ?AffixByFormation.TryGetValue((formation,a.Slot,a.Type),out var id)?id:throw new LocalCommanderDeniedException(AffixCfgNotFound,"convert-affix-target"):affix;

    public LocalLoot[] RecycleLoot(JsonObject book)
    {
        var b=Config((string)book["Id"]!);var affixes=(book["Affixs"] as JsonArray)?.Count??0;
        if(!Recycling.TryGetValue((b.Quality,affixes),out var r))return [];
        var loot=new List<LocalLoot>();
        if(r.Item1>0 && r.Count1>0)loot.Add(new(2,r.Item1,r.Count1));
        if(r.Item2>0 && r.Count2>0)loot.Add(new(2,r.Item2,r.Count2));
        return loot.ToArray();
    }
}
