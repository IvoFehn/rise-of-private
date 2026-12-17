using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Npgsql;
using Rok.Inventory;
using Rok.Persistence;
using Rok.PowerV131;

public static class LocalEquipmentService{public static LocalEquipmentStore? Current{get;set;}}

public sealed record LocalEquipmentResult(string Operation,string OperationKey,long ItemEventId,long? Gold,
    IReadOnlyList<Dictionary<string,object?>> Heroes,IReadOnlyList<JsonObject> Updated,IReadOnlyList<string> Deleted,JsonObject Ack,
    IReadOnlyList<Dictionary<string,object?>>? Orders);

// Own rule local-equipment-v1. Equipment instances live in local_equipment_items;
// equipped instances are mirrored into HeroInfo.Equipments of the commander
// overlay (local_commander_heroes) in the same transaction. Item changes use the
// shared inventory continuation with a one-to-one ledger (local_equipment_ops).
public sealed class LocalEquipmentStore:IDisposable
{
    public const string ItemKind="local-equipment-v1";
    public const string SchemaSql="""
        CREATE TABLE IF NOT EXISTS local_equipment_ops(
          character_id bigint NOT NULL REFERENCES characters(id),operation_key text NOT NULL,
          operation text NOT NULL,revision text NOT NULL,settings_sha256 text NOT NULL,
          request jsonb NOT NULL,result jsonb NOT NULL,item_command_sha256 text,
          gold_before bigint,gold_after bigint,observed_power bigint,peak bigint,created_ms bigint NOT NULL,
          PRIMARY KEY(character_id,operation_key));
        CREATE TABLE IF NOT EXISTS local_equipment_items(
          character_id bigint NOT NULL REFERENCES characters(id),equip_id text NOT NULL,cfg_id integer NOT NULL,
          talent_tree integer NOT NULL CHECK(talent_tree>=0),refine_times integer NOT NULL CHECK(refine_times>=0),
          refine_count integer NOT NULL CHECK(refine_count>=0),awake_level integer NOT NULL CHECK(awake_level>=0),
          hero_id integer,slot integer CHECK(slot BETWEEN 1 AND 8),created_ms bigint NOT NULL,operation_key text NOT NULL,
          PRIMARY KEY(character_id,equip_id),UNIQUE(character_id,hero_id,slot),CHECK((hero_id IS NULL)=(slot IS NULL)));
        CREATE TABLE IF NOT EXISTS local_equipment_state(
          character_id bigint PRIMARY KEY REFERENCES characters(id),next_serial bigint NOT NULL CHECK(next_serial>0),
          next_order bigint NOT NULL CHECK(next_order>0));
        CREATE TABLE IF NOT EXISTS local_equipment_forge(
          character_id bigint NOT NULL REFERENCES characters(id),cfg_id integer NOT NULL,times integer NOT NULL CHECK(times>=0),
          PRIMARY KEY(character_id,cfg_id));
        CREATE TABLE IF NOT EXISTS local_equipment_orders(
          character_id bigint NOT NULL REFERENCES characters(id),slot integer NOT NULL CHECK(slot>0),seq bigint NOT NULL,
          item_id integer NOT NULL,count integer NOT NULL CHECK(count>0),duration_ms bigint NOT NULL CHECK(duration_ms>0),
          enqueued_ms bigint NOT NULL,start_ms bigint,PRIMARY KEY(character_id,slot),UNIQUE(character_id,seq));
        CREATE TABLE IF NOT EXISTS local_equipment_pages(
          character_id bigint NOT NULL REFERENCES characters(id),page_idx integer NOT NULL CHECK(page_idx>0),
          name text NOT NULL,equipments jsonb NOT NULL,updated_ms bigint NOT NULL,PRIMARY KEY(character_id,page_idx));
        CREATE TABLE IF NOT EXISTS local_equipment_hold(
          character_id bigint PRIMARY KEY REFERENCES characters(id),equip_id text NOT NULL,created_ms bigint NOT NULL);
        """;
    // EquipMaterialOrderStatus.OrderState
    public const int Idle=1,Waiting=2,Producing=3,Complete=4;
    private readonly NpgsqlDataSource _data;
    private readonly NativeBuildingSpeedups _speedups;
    private readonly NativeHeroDocumentCodec _codec;
    private readonly NativePowerStore? _power;
    private readonly Func<long,long> _random;
    private readonly Func<long> _now;
    public LocalEquipmentRules Rules {get;}
    public LocalEquipmentStore(string connection,LocalEquipmentRules rules,NativeBuildingSpeedups speedups,NativeHeroDocumentCodec codec,NativePowerStore? power,
        Func<long,long>? random=null,Func<long>? now=null)
    {
        _data=NpgsqlDataSource.Create(connection);Rules=rules;_speedups=speedups;_codec=codec;_power=power;
        _random=random??(max=>RandomNumberGenerator.GetInt32(checked((int)max)));
        _now=now??(()=>DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    }
    public void Dispose()=>_data.Dispose();
    public static void InitializeSchema(string connection)
    {
        using var db=new NpgsqlConnection(connection);db.Open();using var tx=db.BeginTransaction();
        using(var c=new NpgsqlCommand("SELECT pg_advisory_xact_lock(726519002)",db,tx))c.ExecuteScalar();
        using(var c=new NpgsqlCommand(SchemaSql,db,tx))c.ExecuteNonQuery();
        tx.Commit();
    }
    // Registered as LocalBuffs.HeroSource: bonuses of the equipment a commander wears.
    public static Func<NpgsqlConnection,NpgsqlTransaction?,long,int,IReadOnlyDictionary<int,double>> HeroBuffSource(LocalEquipmentRules rules)=>(db,tx,character,heroId)=>
    {
        using(var exists=new NpgsqlCommand("SELECT to_regclass('public.local_equipment_items') IS NOT NULL",db,tx))
            if(exists.ExecuteScalar() is not true)return new Dictionary<int,double>();
        var worn=new List<(int,int,int)>();
        using var c=new NpgsqlCommand("SELECT cfg_id,talent_tree,awake_level FROM local_equipment_items WHERE character_id=$1 AND hero_id=$2 ORDER BY slot",db,tx);
        c.Parameters.AddWithValue(character);c.Parameters.AddWithValue(heroId);
        using(var r=c.ExecuteReader())while(r.Read())worn.Add((r.GetInt32(0),r.GetInt32(1),r.GetInt32(2)));
        return rules.HeroBuffs(heroId,worn);
    };
    public static string CommandSha256(NativeItemContinuationCommand command)=>
        NativeItemDocumentCodec.Hash(NativeItemContinuationStore.Canonical(JsonSerializer.SerializeToElement(command)));

    // ---- read side ----
    private T Read<T>(long account,long character,Func<Operation,T> read)
    {
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction(System.Data.IsolationLevel.RepeatableRead);
        Owner(db,tx,account,character,false);
        var result=read(new Operation(this,db,tx,character,_now()));tx.Commit();return result;
    }
    public IReadOnlyList<JsonObject> List(long account,long character)=>Read(account,character,op=>op.Equipments().Values.OrderBy(e=>e.Serial).Select(e=>e.Single()).ToList());
    public IReadOnlyList<(JsonObject Equip,int Slot)> HeroEquipments(long account,long character,int heroId)=>Read(account,character,op=>
        op.Equipments().Values.Where(e=>e.Hero==heroId).OrderBy(e=>e.Slot).Select(e=>(e.Single(),e.Slot!.Value)).ToList());
    public IReadOnlyList<(int Cfg,int Times)> ComposeTimes(long account,long character,IReadOnlyList<int> cfgs)=>Read(account,character,op=>
        cfgs.Distinct().Select(c=>(c,op.ForgeTimes(c))).ToList());
    public IReadOnlyList<Dictionary<string,object?>> Orders(long account,long character)=>Read(account,character,op=>op.OrderStatus());
    public IReadOnlyList<(int Page,string Name,IReadOnlyList<(JsonObject Equip,int Slot)> Equipments)> Pages(long account,long character,IReadOnlyList<int> pages)=>Read(account,character,op=>
    {
        var all=op.Equipments();var result=new List<(int,string,IReadOnlyList<(JsonObject,int)>)>();
        foreach(var (page,name,list) in op.Pages())
            if(pages.Count==0 || pages.Contains(page))
                result.Add((page,name,list.Where(p=>all.ContainsKey(p.Id)).Select(p=>(all[p.Id].Single(),p.Slot)).ToList()));
        return result;
    });

    // ---- commands ----
    public LocalEquipmentResult Compose(long account,long character,string key,string building,int cfg,
        IReadOnlyList<(int ItemId,(int Id,long Cnt)[] List)>? substitutes=null)=>Execute(account,character,key,substitutes is null?"equipment-compose":"equipment-quick-compose",
        new JsonObject{["BuildingId"]=building,["EquipmentCfgId"]=cfg,["Substitutes"]=Groups(substitutes)},op=>
    {
        op.RequireSmithy(building);
        RequireNoHold(op);
        var row=Rules.Row(cfg);
        if(!row.Visible)throw new LocalEquipmentDeniedException(LocalEquipmentRules.Forbidden,"equipment-hidden");
        if(row.KvkStatus>Rules.Settings.MaxKvkStatus)throw new LocalEquipmentDeniedException(LocalEquipmentRules.KvkStatusLimit,"equipment-kvk-status");
        if(substitutes is null)op.Pay(row.Cost);else op.PayWithSubstitutes(row.Cost,substitutes);
        var times=op.ForgeTimes(cfg)+1;var stage=Rules.RollForgeStage(times,_random);
        var special=stage==LocalEquipmentRules.SpecialStage && Rules.Talent(cfg) is not null;
        // local-equipment-rest-v1 (talentTree): a special talent is held until the player picks the tree (9710).
        var hold=special && Rules.Settings.TalentTree;
        var equip=op.Create(cfg,special && !hold?Rules.RandomTree(_random):0,special?0:Math.Min(stage,LocalEquipmentRules.RefineMaxTime-1));
        if(hold)op.SetHeld(equip.Id);
        op.SetForgeTimes(cfg,special?0:Math.Min(times,Rules.MaxForgeTimes));
        return new JsonObject{["EquipId"]=equip.Id,["Times"]=times,["Stage"]=stage,["Special"]=special,["TalentTree"]=equip.TalentTree,["Hold"]=hold};
    });
    private static JsonArray? Groups(IReadOnlyList<(int ItemId,(int Id,long Cnt)[] List)>? groups)=>groups is null?null:
        new(groups.Select(g=>(JsonNode)new JsonObject{["ItemId"]=g.ItemId,["List"]=new JsonArray(g.List.Select(s=>(JsonNode)new JsonObject{["Id"]=s.Id,["Cnt"]=s.Cnt}).ToArray())}).ToArray());
    // While a special-talent instance waits for its tree, forging/refining/awakening is refused with 7004
    // (HasEquipmentNeedSelectTalentTree; the client then asks 9712 and reopens the talent choice).
    private void RequireNoHold(Operation op)
    {
        if(Rules.Settings.TalentTree && op.Held() is { } held && op.Equipments().ContainsKey(held))
            throw new LocalEquipmentDeniedException(LocalEquipmentRules.HoldPending,"talent-tree-choice-pending");
    }
    // ApiGetHoldEquipmentReq 9712 (BuildingId is ignored: the client sometimes sends the equipment id there).
    public JsonObject? HoldEquipment(long account,long character)=>Read(account,character,op=>
        Rules.Settings.TalentTree && op.Held() is { } held && op.Equipments().TryGetValue(held,out var e)?e.Single():null);
    // ApiComposeEquipmentTalentTreeReq 9710 {BuildingId, EquipId, TalentTree}: the held instance gets the chosen tree.
    public LocalEquipmentResult ChooseTree(long account,long character,string key,string building,string equipId,int tree)=>Execute(account,character,key,"equipment-talent-tree",
        new JsonObject{["BuildingId"]=building,["EquipId"]=equipId,["TalentTree"]=tree},op=>
    {
        if(!Rules.Settings.TalentTree)throw new LocalEquipmentDeniedException(LocalEquipmentRules.Forbidden,"talent-tree-off");
        if(op.Held()!=equipId)throw new LocalEquipmentDeniedException(LocalEquipmentRules.EquipmentNotFound,"not-held");
        if(!Rules.ChoosableTrees.Contains(tree))throw new LocalEquipmentDeniedException(LocalEquipmentRules.BadParam,"talent-tree");
        var equip=op.Equip(equipId);
        equip.TalentTree=tree;equip.RefineTimes=0;op.Touch(equip);op.SetHeld(null);
        return new JsonObject{["EquipId"]=equipId,["TalentTree"]=tree};
    });
    public LocalEquipmentResult Decompose(long account,long character,string key,string building,string equipId,bool fullReturn)=>Execute(account,character,key,"equipment-decompose",
        new JsonObject{["BuildingId"]=building,["EquipId"]=equipId,["FullReturn"]=fullReturn},op=>
    {
        op.RequireSmithy(building);
        // Own rule: the gem-priced full return (EquipFullReturn_*) is not admitted.
        if(fullReturn)throw new LocalEquipmentDeniedException(LocalEquipmentRules.Forbidden,"full-return-unadmitted");
        var equip=op.Equip(equipId);var row=Rules.Row(equip.Cfg);
        if(!row.CanDecompose)throw new LocalEquipmentDeniedException(LocalEquipmentRules.CannotDecompose,"not-decomposable");
        if(equip.Hero is not null)throw new LocalEquipmentDeniedException(LocalEquipmentRules.Forbidden,"equipped");
        JsonArray list=[];
        foreach(var (id,count) in Rules.Separate(equip.Cfg,equip.Awake)){op.ChangeItem(id,count);list.Add(new JsonObject{["Id"]=id,["Cnt"]=count});}
        op.Delete(equip);
        return new JsonObject{["EquipId"]=equipId,["List"]=list};
    });
    public LocalEquipmentResult Equip(long account,long character,string key,string equipId,int heroId,int slot,int page)=>Execute(account,character,key,"equipment-equip",
        new JsonObject{["EquipId"]=equipId,["HeroId"]=heroId,["Slot"]=slot,["PageIdx"]=page},op=>
    {
        var equip=op.Equip(equipId);var row=Rules.Row(equip.Cfg);var hero=op.Hero(heroId);
        if(!Rules.SlotFits(row.Type,slot))throw new LocalEquipmentDeniedException(LocalEquipmentRules.CannotEquipSlot,"slot");
        if(LocalCommanderRules.Int(hero,"Level")<row.HeroLevel)throw new LocalEquipmentDeniedException(LocalEquipmentRules.CannotEquipLevel,"hero-level");
        if(row.KvkStatus>Rules.Settings.MaxKvkStatus)throw new LocalEquipmentDeniedException(LocalEquipmentRules.KvkStatusLimit,"equipment-kvk-status");
        op.RequireHome(hero);
        if(row.Type==LocalEquipmentRules.TrinketType && op.Equipments().Values.Any(e=>e.Hero==heroId && e.Slot!=slot && e.Id!=equipId && e.Cfg==equip.Cfg))
            throw new LocalEquipmentDeniedException(LocalEquipmentRules.TrinketDuplicate,"trinket-duplicate");
        if(equip.Hero is { } previous && previous!=heroId)op.RequireHome(op.Hero(previous));
        op.Place(equip,heroId,slot);
        return new JsonObject{["EquipId"]=equipId,["HeroId"]=heroId,["Slot"]=slot};
    });
    public LocalEquipmentResult Unequip(long account,long character,string key,string equipId,int heroId,int page)=>Execute(account,character,key,"equipment-unequip",
        new JsonObject{["EquipId"]=equipId,["HeroId"]=heroId,["PageIdx"]=page},op=>
    {
        var equip=op.Equip(equipId);
        if(equip.Hero!=heroId)throw new LocalEquipmentDeniedException(LocalEquipmentRules.EquipmentNotFound,"not-on-hero");
        op.RequireHome(op.Hero(heroId));op.Place(equip,null,null);
        return new JsonObject{["EquipId"]=equipId,["HeroId"]=heroId};
    });
    public LocalEquipmentResult Refine(long account,long character,string key,string building,string equipId,bool quick,int materialGroups,
        IReadOnlyList<(int ItemId,(int Id,long Cnt)[] List)>? substitutes=null)=>Execute(account,character,key,"equipment-refine",
        new JsonObject{["BuildingId"]=building,["EquipId"]=equipId,["Quick"]=quick,["MaterialGroups"]=materialGroups,["Substitutes"]=Groups(substitutes)},op=>
    {
        op.RequireSmithy(building);
        // local-equipment-rest-v1 (quickForge): quick refine pays with the client's substitute groups.
        var quickAdmitted=Rules.Settings.QuickForge && substitutes is not null;
        if(!Rules.Settings.Refine || (quick || materialGroups!=0) && !quickAdmitted)throw new LocalEquipmentDeniedException(LocalEquipmentRules.Forbidden,"refine-variant-unadmitted");
        RequireNoHold(op);
        var equip=op.Equip(equipId);
        var cost=Rules.RefineCost(equip.Cfg)??throw new LocalEquipmentDeniedException(LocalEquipmentRules.Forbidden,"no-refine-row");
        if(equip.TalentTree!=0 || Rules.Talent(equip.Cfg) is null)throw new LocalEquipmentDeniedException(LocalEquipmentRules.Forbidden,"special-talent-present");
        if(quickAdmitted)op.PayWithSubstitutes(cost,substitutes!);else op.Pay(cost);
        // Own rule: each refine adds one progress step (client RefineMaxTime 4);
        // Equipment_Critical_Probability % chance of the special talent, certain at the 4th step.
        var progress=equip.RefineTimes+1;var roll=_random(100);
        var special=progress>=LocalEquipmentRules.RefineMaxTime || roll<Rules.CriticalPercent;
        equip.RefineCount++;
        var hold=special && Rules.Settings.TalentTree;
        if(special){equip.TalentTree=hold?0:Rules.RandomTree(_random);equip.RefineTimes=0;if(hold)op.SetHeld(equip.Id);}
        else equip.RefineTimes=progress;
        op.Touch(equip);
        return new JsonObject{["EquipId"]=equipId,["Special"]=special,["Roll"]=roll,["RefineTimes"]=equip.RefineTimes,["TalentTree"]=equip.TalentTree,["Hold"]=hold};
    });
    public LocalEquipmentResult Awaken(long account,long character,string key,string building,string equipId,
        IReadOnlyList<(int ItemId,(int Id,long Cnt)[] List)>? substitutes=null)=>Execute(account,character,key,substitutes is null?"equipment-awake":"equipment-quick-awake",
        new JsonObject{["BuildingId"]=building,["EquipId"]=equipId,["Substitutes"]=Groups(substitutes)},op=>
    {
        op.RequireSmithy(building);
        if(!Rules.Settings.Awaken)throw new LocalEquipmentDeniedException(LocalEquipmentRules.Forbidden,"awaken-disabled");
        RequireNoHold(op);
        var equip=op.Equip(equipId);var row=Rules.Row(equip.Cfg);
        if(equip.Awake>=row.ValidAwakeNum)throw new LocalEquipmentDeniedException(LocalEquipmentRules.AlreadyAwake,"awake-max");
        var cost=Rules.AwakeCost(equip.Cfg,equip.Awake+1)??throw new LocalEquipmentDeniedException(LocalEquipmentRules.Forbidden,"no-awake-row");
        if(substitutes is null)op.Pay(cost);else op.PayWithSubstitutes(cost,substitutes);
        equip.Awake++;op.Touch(equip);
        return new JsonObject{["EquipId"]=equipId,["AwakeLevel"]=equip.Awake};
    });
    public LocalEquipmentResult ComposeMaterial(long account,long character,string key,string building,int itemId,int count)=>Execute(account,character,key,"material-compose",
        new JsonObject{["BuildingId"]=building,["ItemId"]=itemId,["Count"]=count},op=>
    {
        op.RequireSmithy(building);
        // Materials (4 -> 1) and blueprint fragments (30 -> 1 blueprint) share equipment_material. Count = number of INPUT
        // items: the original client sent Count 30 for one blueprint from 30/30 fragments (client report Net_Error e121 api9757
        // when it was read as products). Products = floor(Count/Value); only whole groups are consumed; Count < Value is BadParam.
        var formula=Rules.ComposeFormula(itemId);
        var products=count/formula.Value;
        if(count<1 || products<1)throw new LocalEquipmentDeniedException(LocalEquipmentRules.BadParam,"compose-count:"+count+"<"+formula.Value);
        var consumed=checked((long)formula.Value*products);
        op.ChangeItem(formula.Old,-consumed);op.ChangeItem(formula.New,products);
        return new JsonObject{["ItemId"]=formula.New,["Count"]=products,["Input"]=formula.Old,["Consumed"]=consumed,["FormulaType"]=formula.Type};
    });
    public LocalEquipmentResult DecomposeMaterial(long account,long character,string key,string building,int itemId,int count)=>Execute(account,character,key,"material-decompose",
        new JsonObject{["BuildingId"]=building,["ItemId"]=itemId,["Count"]=count},op=>
    {
        op.RequireSmithy(building);
        if(count<1 || !Rules.DecomposeFormulas.TryGetValue(itemId,out var formula))throw new LocalEquipmentDeniedException(LocalEquipmentRules.BadParam,"decompose-formula");
        op.SpendGold(checked(formula.Coin*count));op.ChangeItem(formula.Old,-count);
        var produced=checked(formula.Value*count);op.ChangeItem(formula.New,produced);
        return new JsonObject{["ItemId"]=formula.New,["Count"]=produced};
    });
    public LocalEquipmentResult AddOrder(long account,long character,string key,string building,int index,int itemId,int count,bool seckill)=>Execute(account,character,key,"material-order-add",
        new JsonObject{["BuildingId"]=building,["Index"]=index,["ItemId"]=itemId,["Count"]=count,["Seckill"]=seckill},op=>
    {
        op.RequireSmithy(building);
        // Own rule: instant production for gems has no original price; denied.
        if(seckill)throw new LocalEquipmentDeniedException(LocalEquipmentRules.Forbidden,"seckill-unadmitted");
        // The original client (UIObjectEquipMaterial proto 17, OnClickOnItem) sends Count = main-chunk local 49 for the
        // first idle slot: 10 at load, set by InitData to gdconst One_Group_Material_Produce_Count (15) - the "x15" the
        // order shows. The server credits that original group size per order (Rules.MaterialOrderCount, never the
        // client value); Count 0..100 is accepted (client test bpmat-001: Count 10 was denied before).
        if(!Rules.ProduceSeconds.TryGetValue(itemId,out var seconds) || count is <0 or >100)throw new LocalEquipmentDeniedException(LocalEquipmentRules.BadParam,"order-material");
        var slot=op.AddOrder(index,itemId,checked(seconds*1000),Rules.MaterialOrderCount);
        op.IncludeOrders=true;
        return new JsonObject{["Slot"]=slot,["ItemId"]=itemId,["Count"]=Rules.MaterialOrderCount,["DurationMs"]=seconds*1000};
    });
    public LocalEquipmentResult RemoveOrder(long account,long character,string key,string building,int index,bool cancel)=>Execute(account,character,key,cancel?"material-order-cancel":"material-order-delete",
        new JsonObject{["BuildingId"]=building,["OrderIdx"]=index},op=>
    {
        op.RequireSmithy(building);op.RemoveOrder(index);op.IncludeOrders=true;
        return new JsonObject{["OrderIdx"]=index};
    });
    public LocalEquipmentResult CollectOrders(long account,long character,string key,string building)=>Execute(account,character,key,"material-order-end",
        new JsonObject{["BuildingId"]=building},op=>
    {
        op.RequireSmithy(building);
        JsonArray list=[];
        foreach(var (item,count) in op.CollectOrders()){op.ChangeItem(item,count);list.Add(new JsonObject{["Id"]=item,["Cnt"]=(long)count});}
        op.IncludeOrders=true;
        return new JsonObject{["Materials"]=list};
    });
    public LocalEquipmentResult SavePage(long account,long character,string key,int heroId,int page,string name)=>Execute(account,character,key,"equipment-page-save",
        new JsonObject{["HeroId"]=heroId,["PageIdx"]=page,["PageName"]=name},op=>
    {
        op.Hero(heroId,touch:false);
        var list=op.Equipments().Values.Where(e=>e.Hero==heroId).OrderBy(e=>e.Slot).Select(e=>(e.Id,e.Slot!.Value)).ToList();
        op.WritePage(page,name,list);
        return new JsonObject{["PageIdx"]=page,["Count"]=list.Count};
    });
    public LocalEquipmentResult RenamePage(long account,long character,string key,int page,string name)=>Execute(account,character,key,"equipment-page-rename",
        new JsonObject{["PageIdx"]=page,["PageName"]=name},op=>
    {
        var existing=op.Pages().SingleOrDefault(p=>p.Page==page);
        if(existing.Page==0)throw new LocalEquipmentDeniedException(LocalEquipmentRules.BadParam,"page-absent");
        op.WritePage(page,name,existing.List);
        return new JsonObject{["PageIdx"]=page};
    });
    public LocalEquipmentResult DeletePages(long account,long character,string key,IReadOnlyList<int> pages)=>Execute(account,character,key,"equipment-page-delete",
        new JsonObject{["PageIds"]=new JsonArray(pages.Select(p=>(JsonNode)p).ToArray())},op=>
    {
        foreach(var page in pages.Distinct())op.DeletePage(page);
        return new JsonObject{["Count"]=pages.Distinct().Count()};
    });
    // Own rule: loading equips every stored instance that still exists (taking it
    // from another hero at home), clears the hero's other slots and reports the
    // missing ones in ErrEquipIds.
    public LocalEquipmentResult LoadPage(long account,long character,string key,int heroId,int page)=>Execute(account,character,key,"equipment-page-load",
        new JsonObject{["HeroId"]=heroId,["PageIdx"]=page},op=>
    {
        var stored=op.Pages().SingleOrDefault(p=>p.Page==page);
        if(stored.Page==0)throw new LocalEquipmentDeniedException(LocalEquipmentRules.BadParam,"page-absent");
        var hero=op.Hero(heroId);op.RequireHome(hero);var all=op.Equipments();JsonArray missing=[];
        var wanted=stored.List.Where(p=>all.ContainsKey(p.Id)).ToList();
        foreach(var e in all.Values.Where(e=>e.Hero==heroId && !wanted.Any(w=>w.Id==e.Id)).ToList())op.Place(e,null,null);
        foreach(var (id,slot) in stored.List)
        {
            if(!all.TryGetValue(id,out var equip)){missing.Add(id);continue;}
            var row=Rules.Row(equip.Cfg);
            if(!Rules.SlotFits(row.Type,slot) || LocalCommanderRules.Int(hero,"Level")<row.HeroLevel){missing.Add(id);continue;}
            if(equip.Hero is { } other && other!=heroId)op.RequireHome(op.Hero(other));
            if(all.Values.FirstOrDefault(e=>e.Hero==heroId && e.Slot==slot && e.Id!=id) is { } occupant)op.Place(occupant,null,null);
            op.Place(equip,heroId,slot);
        }
        return new JsonObject{["PageIdx"]=page,["ErrEquipIds"]=missing};
    });
    // Explicit local test allocation of one equipment instance with a talent tree (CLI fixture only: the talent-conversion
    // page lists Quality-5 equipment with TalentTree > 0, which forging yields only by chance); never a reward.
    public LocalEquipmentResult GrantTestEquipment(long account,long character,string key,int cfg,int tree)=>Execute(account,character,key,"explicit-test-allocation",
        new JsonObject{["Equipment"]=cfg,["TalentTree"]=tree},op=>
    {
        Rules.Row(cfg);
        if(!Rules.TalentTrees.Contains(tree))throw new ArgumentException("Known talent tree required");
        var equip=op.Create(cfg,tree,0);
        return new JsonObject{["EarnedReward"]=false,["EquipId"]=equip.Id};
    });
    // Explicit local test allocation (CLI fixture only, never a client route or reward).
    public LocalEquipmentResult GrantTestItems(long account,long character,string key,IReadOnlyDictionary<int,long> items)=>Execute(account,character,key,"explicit-test-allocation",
        new JsonObject{["Items"]=new JsonArray(items.OrderBy(i=>i.Key).Select(i=>(JsonNode)new JsonObject{["Id"]=i.Key,["Cnt"]=i.Value}).ToArray())},op=>
    {
        foreach(var (id,count) in items)
        {
            if(count<=0)throw new ArgumentException("Positive test allocation required");
            op.ChangeItem(id,count);
        }
        return new JsonObject{["EarnedReward"]=false};
    });

    private LocalEquipmentResult Execute(long account,long character,string key,string operation,JsonNode request,Func<Operation,JsonObject> body)
    {
        if(!Regex.IsMatch(key,"^[A-Za-z0-9_.:-]{1,128}$"))throw new ArgumentException("Unique internal operation key required");
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();
        Owner(db,tx,account,character,true);
        if(Scalar(db,tx,"SELECT EXISTS(SELECT 1 FROM local_equipment_ops WHERE character_id=$1 AND operation_key=$2)",character,key) is true)
            throw new InvalidOperationException("Equipment operation key reused");
        var inventory=_speedups.Inventory.Verify(db,tx,account,character);
        var op=new Operation(this,db,tx,character,_now());
        op.AnchorOrders();
        var ack=body(op);
        var heroes=op.RebuildHeroes().Select(h=>_codec.Validate(h.ToJsonString(),0)).ToList();
        var changes=op.ItemChanges();
        long eventId=0;string? commandHash=null;long? observed=null,peak=null;
        void Apply()
        {
            op.WriteGold();op.WriteEquipments(key);op.WriteState();op.WriteOrders();op.WriteHeld();
            foreach(var hero in heroes)
                Exec(db,tx,"""
                    INSERT INTO local_commander_heroes(character_id,hero_id,revision,message,message_sha256,operation_key,updated_ms) VALUES($1,$2,1,$3::jsonb,$4,$5,$6)
                    ON CONFLICT(character_id,hero_id) DO UPDATE SET revision=local_commander_heroes.revision+1,message=excluded.message,
                    message_sha256=excluded.message_sha256,operation_key=excluded.operation_key,updated_ms=excluded.updated_ms
                    """,character,hero.HeroId,hero.Json,hero.Sha256,key,op.Now);
            if(_power is not null){var p=_power.ObserveCommander(db,tx,account,character);observed=p.Observed;peak=p.Peak;}
            var result=new JsonObject{["Ack"]=ack.DeepClone(),["Heroes"]=new JsonArray(heroes.Select(h=>(JsonNode)h.HeroId).ToArray()),
                ["Updated"]=new JsonArray(op.Updated().Select(e=>(JsonNode)e.Single()).ToArray()),
                ["Deleted"]=new JsonArray(op.Deleted.Select(d=>(JsonNode)d).ToArray()),
                ["Items"]=new JsonArray(changes.Select(c=>(JsonNode)new JsonObject{["Id"]=c.Id,["Before"]=c.Before,["After"]=c.After}).ToArray())};
            Exec(db,tx,"""
                INSERT INTO local_equipment_ops(character_id,operation_key,operation,revision,settings_sha256,request,result,item_command_sha256,gold_before,gold_after,observed_power,peak,created_ms)
                VALUES($1,$2,$3,$4,$5,$6::jsonb,$7::jsonb,$8,$9,$10,$11,$12,$13)
                """,character,key,operation,Rules.Settings.Revision,Rules.Settings.Sha256,request.ToJsonString(),result.ToJsonString(),
                Text(commandHash),Big(op.GoldBefore),Big(op.GoldAfter),Big(observed),Big(peak),op.Now);
        }
        if(changes.Length>0)
        {
            var terms=JsonSerializer.SerializeToElement(new{Revision=Rules.Settings.Revision,Operation=operation,Ledger="local_equipment_ops"});
            var command=_speedups.Inventory.Command(account,character,key,inventory.Revision,op.Now,ItemKind,changes,terms);
            commandHash=CommandSha256(command);
            eventId=_speedups.Inventory.Write(db,tx,command,Apply).ItemEventId;
        }
        else Apply();
        var orders=op.IncludeOrders?op.OrderStatus():null;
        tx.Commit();
        return new(operation,key,eventId,op.GoldAfter,heroes.Select(h=>_codec.ProtocolFields(h)).ToArray(),
            op.Updated().Select(e=>e.Single()).ToList(),op.Deleted.ToList(),ack,orders);
    }

    private sealed class EquipState(string id,int cfg,long serial,int talentTree,int refineTimes,int refineCount,int awake,int? hero,int? slot,long created,bool isNew)
    {
        public string Id=>id;public int Cfg=>cfg;public long Serial=>serial;public long Created=>created;public bool IsNew=>isNew;
        public int TalentTree{get;set;}=talentTree;public int RefineTimes{get;set;}=refineTimes;public int RefineCount{get;set;}=refineCount;
        public int Awake{get;set;}=awake;public int? Hero{get;set;}=hero;public int? Slot{get;set;}=slot;
        public JsonObject Single()=>LocalEquipmentRules.Single(id,TalentTree,RefineTimes,RefineCount,Awake,Hero??0);
    }
    private sealed class Order(int slot,long seq,int item,int count,long duration,long enqueued,long? start)
    {
        public int Slot=>slot;public long Seq=>seq;public int Item=>item;public int Count=>count;public long Duration=>duration;public long Enqueued=>enqueued;
        public long? Start{get;set;}=start;public long? StoredStart{get;set;}=start;
    }

    private sealed class Operation(LocalEquipmentStore store,NpgsqlConnection db,NpgsqlTransaction tx,long character,long now)
    {
        public long Now=>now;
        public bool IncludeOrders{get;set;}
        private Dictionary<string,EquipState>? _equipments;
        private readonly HashSet<string> _touched=[];
        public readonly List<string> Deleted=[];
        private Dictionary<int,JsonObject>? _heroes;
        private readonly HashSet<int> _affected=[];
        private readonly Dictionary<int,(long Before,long After)> _items=new();
        private (long Serial,long Order)? _state;private bool _stateChanged;
        private readonly Dictionary<int,int> _forge=new();private readonly HashSet<int> _forgeChanged=[];
        private List<Order>? _orders;private bool _ordersChanged;
        public long? GoldBefore{get;private set;}
        public long? GoldAfter{get;private set;}

        public void RequireSmithy(string building)
        {
            if(Scalar(db,tx,"SELECT EXISTS(SELECT 1 FROM buildings WHERE character_id=$1 AND id=$2 AND kind=$3 AND level>=1)",character,building,
                store.Rules.Settings.SmithyBuildingType.ToString(CultureInfo.InvariantCulture)) is not true)
                throw new LocalEquipmentDeniedException(LocalEquipmentRules.BuildingNotFound,"smithy-absent");
        }
        // ---- equipment ----
        public Dictionary<string,EquipState> Equipments()
        {
            if(_equipments is not null)return _equipments;
            _equipments=new(StringComparer.Ordinal);
            using var c=Cmd(db,tx,"SELECT equip_id,cfg_id,talent_tree,refine_times,refine_count,awake_level,hero_id,slot,created_ms FROM local_equipment_items WHERE character_id=$1",character);
            using var r=c.ExecuteReader();
            while(r.Read())
            {
                var id=r.GetString(0);var cfg=r.GetInt32(1);
                _equipments[id]=new(id,cfg,LocalEquipmentRules.SerialOf(id,cfg),r.GetInt32(2),r.GetInt32(3),r.GetInt32(4),r.GetInt32(5),
                    r.IsDBNull(6)?null:r.GetInt32(6),r.IsDBNull(7)?null:r.GetInt32(7),r.GetInt64(8),false);
            }
            return _equipments;
        }
        public EquipState Equip(string id)=>Equipments().TryGetValue(id,out var e)?e:throw new LocalEquipmentDeniedException(LocalEquipmentRules.EquipmentNotFound,"equipment-absent");
        public EquipState Create(int cfg,int talentTree,int refineTimes)
        {
            var (serial,order)=State();var id=LocalEquipmentRules.EquipId(cfg,serial);
            _state=(serial+1,order);_stateChanged=true;
            var e=new EquipState(id,cfg,serial,talentTree,refineTimes,0,0,null,null,now,true);
            Equipments().Add(id,e);_touched.Add(id);return e;
        }
        public void Touch(EquipState e){_touched.Add(e.Id);if(e.Hero is { } h)_affected.Add(h);}
        public void Delete(EquipState e){Equipments().Remove(e.Id);_touched.Remove(e.Id);if(!e.IsNew)Deleted.Add(e.Id);}
        public void Place(EquipState e,int? hero,int? slot)
        {
            if(hero is { } h && slot is { } s && Equipments().Values.FirstOrDefault(x=>x.Hero==h && x.Slot==s && x.Id!=e.Id) is { } occupant)
            {occupant.Hero=null;occupant.Slot=null;Touch(occupant);}
            if(e.Hero is { } old)_affected.Add(old);
            e.Hero=hero;e.Slot=slot;Touch(e);
        }
        public IEnumerable<EquipState> Updated()=>_touched.Order(StringComparer.Ordinal).Select(id=>Equipments()[id]);
        public void WriteEquipments(string key)
        {
            foreach(var id in Deleted)
                if(Exec(db,tx,"DELETE FROM local_equipment_items WHERE character_id=$1 AND equip_id=$2",character,id)!=1)throw new InvalidDataException("Stored equipment vanished");
            var list=Updated().ToList();
            // Clear moved slots first so the unique (hero,slot) constraint holds.
            foreach(var e in list.Where(e=>!e.IsNew))Exec(db,tx,"UPDATE local_equipment_items SET hero_id=NULL,slot=NULL WHERE character_id=$1 AND equip_id=$2",character,e.Id);
            foreach(var e in list)
                Exec(db,tx,"""
                    INSERT INTO local_equipment_items(character_id,equip_id,cfg_id,talent_tree,refine_times,refine_count,awake_level,hero_id,slot,created_ms,operation_key)
                    VALUES($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11)
                    ON CONFLICT(character_id,equip_id) DO UPDATE SET talent_tree=excluded.talent_tree,refine_times=excluded.refine_times,
                    refine_count=excluded.refine_count,awake_level=excluded.awake_level,hero_id=excluded.hero_id,slot=excluded.slot,operation_key=excluded.operation_key
                    """,character,e.Id,e.Cfg,e.TalentTree,e.RefineTimes,e.RefineCount,e.Awake,Int(e.Hero),Int(e.Slot),e.Created,key);
        }
        // ---- heroes (commander overlay) ----
        private Dictionary<int,JsonObject> Heroes()
        {
            if(_heroes is not null)return _heroes;
            _heroes=new();
            using(var c=Cmd(db,tx,"SELECT hero_id,realm_schema,message::text FROM native_hero_state WHERE character_id=$1",character))
            using(var r=c.ExecuteReader())
                while(r.Read())
                {
                    if(r.GetInt64(1)!=0)throw new NotSupportedException("Nonzero hero realm schema has no equipment rule");
                    _heroes[r.GetInt32(0)]=JsonNode.Parse(r.GetString(2))!.AsObject();
                }
            using(var c=Cmd(db,tx,"SELECT hero_id,message::text FROM local_commander_heroes WHERE character_id=$1",character))
            using(var r=c.ExecuteReader())while(r.Read())_heroes[r.GetInt32(0)]=JsonNode.Parse(r.GetString(1))!.AsObject();
            return _heroes;
        }
        public JsonObject Hero(int heroId,bool touch=true)
        {
            if(!Heroes().TryGetValue(heroId,out var hero))throw new LocalEquipmentDeniedException(LocalEquipmentRules.HeroNotFound,"hero-not-owned");
            if(touch)_affected.Add(heroId);return hero;
        }
        // HeroState: 0 Nil, 1 Home; marching/garrisoned commanders keep their equipment.
        public void RequireHome(JsonObject hero)
        {if(hero["State"] is { } s && s.GetValue<int>() is not (0 or 1))throw new LocalEquipmentDeniedException(LocalEquipmentRules.HeroNotHome,"hero-not-home");}
        public IEnumerable<JsonObject> RebuildHeroes()
        {
            foreach(var id in _affected.Order())
            {
                var hero=Hero(id,touch:false);
                var equipped=Equipments().Values.Where(e=>e.Hero==id).OrderBy(e=>e.Slot)
                    .Select(e=>(JsonNode)new JsonObject{["Equipment"]=e.Single(),["Slot"]=e.Slot!.Value}).ToArray();
                if(equipped.Length==0)hero.Remove("Equipments");else hero["Equipments"]=new JsonArray(equipped);
                yield return hero;
            }
        }
        // ---- items, gold ----
        public long Item(int id)
        {
            if(_items.TryGetValue(id,out var known))return known.After;
            long count=0;
            using(var c=Cmd(db,tx,"SELECT item_count,expire_raw FROM native_item_state WHERE character_id=$1 AND item_id=$2",character,id))
            using(var r=c.ExecuteReader())
                if(r.Read())
                {
                    if(!r.IsDBNull(1))throw new LocalEquipmentDeniedException(LocalEquipmentRules.Forbidden,"item-expiry-unknown");
                    count=r.GetInt64(0);
                }
            _items[id]=(count,count);return count;
        }
        public void ChangeItem(int id,long delta)
        {
            var current=Item(id);var after=checked(current+delta);
            if(after<0)throw new LocalEquipmentDeniedException(LocalEquipmentRules.ItemNotEnough,"items-insufficient");
            _items[id]=(_items[id].Before,after);
        }
        public NativeItemCountChange[] ItemChanges()=>_items.Where(p=>p.Value.Before!=p.Value.After).OrderBy(p=>p.Key)
            .Select(p=>new NativeItemCountChange(p.Key,p.Value.Before,p.Value.After)).ToArray();
        public void SpendGold(long amount)
        {
            if(amount<0)throw new InvalidDataException("Negative gold price");
            if(amount==0)return;
            GoldBefore??=Scalar(db,tx,"SELECT amount FROM resources WHERE character_id=$1 AND kind='gold'",character) as long? ?? throw new InvalidDataException("Owned gold balance required");
            var current=GoldAfter??GoldBefore.Value;
            if(current<amount)throw new LocalEquipmentDeniedException(LocalEquipmentRules.ResourceNotEnough,"gold-insufficient");
            GoldAfter=current-amount;
        }
        public void WriteGold()
        {
            if(GoldAfter is not { } after)return;
            if(Exec(db,tx,"UPDATE resources SET amount=$3 WHERE character_id=$1 AND kind='gold' AND amount=$2",character,GoldBefore!.Value,after)!=1)
                throw new InvalidDataException("Owned gold balance changed");
        }
        public void Pay(LocalEquipmentRules.Cost cost)
        {
            SpendGold(cost.Coin);
            if(cost.BluePrint>0)ChangeItem(cost.BluePrint,-1);
            foreach(var (id,count) in cost.Materials)ChangeItem(id,-count);
        }
        // local-equipment-rest-v1: quick forge / quick refine / quick awaken. Each EquipMaterialGroup {ItemId = needed item,
        // List[{Id = source, Cnt}]} pays one requirement with its sources (LocalEquipmentRules.SubstituteCredit); requirements
        // without a group are paid from stock as usual. Unknown groups or sources -> BadParam 4, too little -> ItemNotEnough 121.
        public void PayWithSubstitutes(LocalEquipmentRules.Cost cost,IReadOnlyList<(int ItemId,(int Id,long Cnt)[] List)> groups)
        {
            var needs=new List<(int Item,long Count,bool Blueprint)>();
            if(cost.BluePrint>0)needs.Add((cost.BluePrint,1,true));
            needs.AddRange(cost.Materials.Select(m=>(m.Id,m.Count,false)));
            if(groups.Select(g=>g.ItemId).Distinct().Count()!=groups.Count || groups.Any(g=>needs.All(n=>n.Item!=g.ItemId)))
                throw new LocalEquipmentDeniedException(LocalEquipmentRules.BadParam,"substitute-group");
            SpendGold(cost.Coin);
            foreach(var (item,count,blueprint) in needs)
            {
                var group=groups.FirstOrDefault(g=>g.ItemId==item);
                if(group.List is null){ChangeItem(item,-count);continue;}
                long credit=0;
                foreach(var (source,cnt) in group.List)
                {
                    if(cnt<=0)throw new LocalEquipmentDeniedException(LocalEquipmentRules.BadParam,"substitute-count");
                    var c=store.Rules.SubstituteCredit(item,blueprint,source,cnt);
                    if(c==0 && source!=item && store.Rules.SubstituteCredit(item,blueprint,source,long.MaxValue/2)==0)
                        throw new LocalEquipmentDeniedException(LocalEquipmentRules.BadParam,"substitute-source:"+source.ToString(CultureInfo.InvariantCulture));
                    credit+=c;ChangeItem(source,-cnt);
                }
                if(credit<count)throw new LocalEquipmentDeniedException(LocalEquipmentRules.ItemNotEnough,"substitute-insufficient");
            }
        }
        // ---- local-equipment-rest-v1: held special-talent instance (talent tree choice pending) ----
        private string? _held;private bool _heldLoaded,_heldChanged;
        public string? Held()
        {
            if(_heldLoaded)return _held;
            _heldLoaded=true;
            if(Scalar(db,tx,"SELECT to_regclass('public.local_equipment_hold') IS NOT NULL") is true)
                _held=Scalar(db,tx,"SELECT equip_id FROM local_equipment_hold WHERE character_id=$1",character) as string;
            return _held;
        }
        public void SetHeld(string? id){Held();_held=id;_heldChanged=true;}
        public void WriteHeld()
        {
            if(!_heldChanged)return;
            Exec(db,tx,"DELETE FROM local_equipment_hold WHERE character_id=$1",character);
            if(_held is not null)Exec(db,tx,"INSERT INTO local_equipment_hold(character_id,equip_id,created_ms) VALUES($1,$2,$3)",character,_held,now);
        }
        // ---- counters ----
        private (long Serial,long Order) State()
        {
            if(_state is { } s)return s;
            using var c=Cmd(db,tx,"SELECT next_serial,next_order FROM local_equipment_state WHERE character_id=$1",character);
            using var r=c.ExecuteReader();
            _state=r.Read()?(r.GetInt64(0),r.GetInt64(1)):(1,1);return _state.Value;
        }
        public void WriteState()
        {
            if(!_stateChanged)return;
            Exec(db,tx,"""
                INSERT INTO local_equipment_state(character_id,next_serial,next_order) VALUES($1,$2,$3)
                ON CONFLICT(character_id) DO UPDATE SET next_serial=excluded.next_serial,next_order=excluded.next_order
                """,character,_state!.Value.Serial,_state.Value.Order);
            foreach(var cfg in _forgeChanged.Order())
                Exec(db,tx,"INSERT INTO local_equipment_forge VALUES($1,$2,$3) ON CONFLICT(character_id,cfg_id) DO UPDATE SET times=excluded.times",character,cfg,_forge[cfg]);
        }
        public int ForgeTimes(int cfg)
        {
            if(_forge.TryGetValue(cfg,out var known))return known;
            return _forge[cfg]=Scalar(db,tx,"SELECT times FROM local_equipment_forge WHERE character_id=$1 AND cfg_id=$2",character,cfg) is int t?t:0;
        }
        public void SetForgeTimes(int cfg,int times){ForgeTimes(cfg);_forge[cfg]=times;_forgeChanged.Add(cfg);State();_stateChanged=true;}
        // ---- material orders ----
        private List<Order> Orders()
        {
            if(_orders is not null)return _orders;
            _orders=[];
            using(var c=Cmd(db,tx,"SELECT slot,seq,item_id,count,duration_ms,enqueued_ms,start_ms FROM local_equipment_orders WHERE character_id=$1 ORDER BY seq",character))
            using(var r=c.ExecuteReader())
                // Orders stored under the former one-material rule (count 1) yield the original group size as well.
                while(r.Read())_orders.Add(new(r.GetInt32(0),r.GetInt64(1),r.GetInt32(2),r.GetInt32(3) is 1?store.Rules.MaterialOrderCount:r.GetInt32(3),
                    r.GetInt64(4),r.GetInt64(5),r.IsDBNull(6)?null:r.GetInt64(6)));
            // Sequential production: an order starts when its predecessor ends.
            long? previousEnd=null;
            foreach(var o in _orders){o.Start??=previousEnd;previousEnd=o.Start is { } s?s+o.Duration:null;}
            return _orders;
        }
        private int StateOf(Order o)=>o.Start is not { } s || s>now?Waiting:s+o.Duration>now?Producing:Complete;
        // Persist every start that already lies in the past before changing the queue.
        public void AnchorOrders()
        {
            foreach(var o in Orders())if(o.StoredStart is null && o.Start is { } s && s<=now){o.StoredStart=s;_ordersChanged=true;}
        }
        public List<Dictionary<string,object?>> OrderStatus()
        {
            var list=new List<Dictionary<string,object?>>();
            for(var slot=1;slot<=store.Rules.Settings.OrderSlots;slot++)
            {
                var o=Orders().FirstOrDefault(x=>x.Slot==slot);
                // EquipHandler proto 134 computes endTime = LeftTime + ServerTime for every slot: idle slots carry 0 values.
                if(o is null){list.Add(new(){["Index"]=slot,["State"]=Idle,["ItemId"]=0,["Count"]=0,["TotalTime"]=0L,["LeftTime"]=0L});continue;}
                var state=StateOf(o);
                var left=state==Producing?o.Start!.Value+o.Duration-now:state==Waiting?o.Duration:0;
                list.Add(new(){["Index"]=slot,["State"]=state,["ItemId"]=o.Item,["Count"]=o.Count,["TotalTime"]=o.Duration,["LeftTime"]=left});
            }
            return list;
        }
        public int AddOrder(int index,int item,long duration,int count)
        {
            var used=Orders().Select(o=>o.Slot).ToHashSet();
            var slot=index>=1 && index<=store.Rules.Settings.OrderSlots && !used.Contains(index)?index:
                Enumerable.Range(1,store.Rules.Settings.OrderSlots).FirstOrDefault(s=>!used.Contains(s));
            if(slot==0)throw new LocalEquipmentDeniedException(LocalEquipmentRules.OrderFull,"order-queue-full");
            var (serial,seq)=State();_state=(serial,seq+1);_stateChanged=true;
            var last=Orders().LastOrDefault();long? start=last is null?now:last.Start is { } s && s+last.Duration<=now?now:null;
            Orders().Add(new(slot,seq,item,count,duration,now,start){StoredStart=start});_ordersChanged=true;
            return slot;
        }
        public void RemoveOrder(int index)
        {
            var o=Orders().FirstOrDefault(x=>x.Slot==index)??throw new LocalEquipmentDeniedException(LocalEquipmentRules.OrderNotFound,"order-absent");
            var state=StateOf(o);
            if(state==Complete)throw new LocalEquipmentDeniedException(LocalEquipmentRules.Forbidden,"order-complete");
            var at=Orders().IndexOf(o);Orders().Remove(o);_ordersChanged=true;
            // Own rule: cancelling the producing order starts the next one now; no refund exists (no cost).
            if(state==Producing && at<Orders().Count){Orders()[at].Start=now;Orders()[at].StoredStart=now;}
            Rechain();
        }
        public List<(int Item,int Count)> CollectOrders()
        {
            var done=Orders().Where(o=>StateOf(o)==Complete).ToList();
            foreach(var o in done)Orders().Remove(o);
            if(done.Count>0)_ordersChanged=true;
            return done.GroupBy(o=>o.Item).Select(g=>(g.Key,g.Sum(o=>o.Count))).ToList();
        }
        private void Rechain()
        {
            long? previousEnd=null;
            foreach(var o in Orders()){if(o.StoredStart is null)o.Start=previousEnd;previousEnd=o.Start is { } s?s+o.Duration:null;}
        }
        public void WriteOrders()
        {
            if(!_ordersChanged)return;
            Exec(db,tx,"DELETE FROM local_equipment_orders WHERE character_id=$1",character);
            foreach(var o in Orders())
                Exec(db,tx,"INSERT INTO local_equipment_orders VALUES($1,$2,$3,$4,$5,$6,$7,$8)",character,o.Slot,o.Seq,o.Item,o.Count,o.Duration,o.Enqueued,Big(o.StoredStart));
        }
        // ---- pages ----
        public List<(int Page,string Name,List<(string Id,int Slot)> List)> Pages()
        {
            var result=new List<(int,string,List<(string,int)>)>();
            using var c=Cmd(db,tx,"SELECT page_idx,name,equipments::text FROM local_equipment_pages WHERE character_id=$1 ORDER BY page_idx",character);
            using var r=c.ExecuteReader();
            while(r.Read())
                result.Add((r.GetInt32(0),r.GetString(1),JsonNode.Parse(r.GetString(2))!.AsArray()
                    .Select(n=>(n!["Uid"]!.GetValue<string>(),n["Slot"]!.GetValue<int>())).ToList()));
            return result;
        }
        public void WritePage(int page,string name,IReadOnlyList<(string Id,int Slot)> list)
        {
            if(page<1 || page>store.Rules.Settings.PageSlots || name.Length>64)throw new LocalEquipmentDeniedException(LocalEquipmentRules.BadParam,"page-index");
            var json=new JsonArray(list.Select(p=>(JsonNode)new JsonObject{["Uid"]=p.Id,["Slot"]=p.Slot}).ToArray()).ToJsonString();
            Exec(db,tx,"""
                INSERT INTO local_equipment_pages VALUES($1,$2,$3,$4::jsonb,$5)
                ON CONFLICT(character_id,page_idx) DO UPDATE SET name=excluded.name,equipments=excluded.equipments,updated_ms=excluded.updated_ms
                """,character,page,name,json,now);
        }
        public void DeletePage(int page)
        {
            if(Exec(db,tx,"DELETE FROM local_equipment_pages WHERE character_id=$1 AND page_idx=$2",character,page)!=1)
                throw new LocalEquipmentDeniedException(LocalEquipmentRules.BadParam,"page-absent");
        }
    }

    private static void Owner(NpgsqlConnection db,NpgsqlTransaction tx,long account,long character,bool locked)
    {
        if(account<1 || character<1 || Scalar(db,tx,"SELECT id FROM characters WHERE id=$1 AND account_id=$2"+(locked?" FOR UPDATE":""),character,account) is not long)
            throw new UnauthorizedAccessException("Foreign equipment character");
    }
    private static NpgsqlCommand Cmd(NpgsqlConnection db,NpgsqlTransaction tx,string sql,params object[] args)
    {var c=new NpgsqlCommand(sql,db,tx);foreach(var a in args)if(a is NpgsqlParameter p)c.Parameters.Add(p);else c.Parameters.AddWithValue(a);return c;}
    private static NpgsqlParameter Big(long? v)=>new(){NpgsqlDbType=NpgsqlTypes.NpgsqlDbType.Bigint,Value=v.HasValue?v.Value:DBNull.Value};
    private static NpgsqlParameter Int(int? v)=>new(){NpgsqlDbType=NpgsqlTypes.NpgsqlDbType.Integer,Value=v.HasValue?v.Value:DBNull.Value};
    private static NpgsqlParameter Text(string? v)=>new(){NpgsqlDbType=NpgsqlTypes.NpgsqlDbType.Text,Value=(object?)v??DBNull.Value};
    private static object? Scalar(NpgsqlConnection db,NpgsqlTransaction tx,string sql,params object[] args){using var c=Cmd(db,tx,sql,args);return c.ExecuteScalar();}
    private static int Exec(NpgsqlConnection db,NpgsqlTransaction tx,string sql,params object[] args){using var c=Cmd(db,tx,sql,args);return c.ExecuteNonQuery();}
}
