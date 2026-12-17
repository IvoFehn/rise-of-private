using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Npgsql;
using Rok.Inventory;
using Rok.Persistence;
using Rok.PowerV131;
using Rok.Progression;
using Rok.ProtocolInputs;

// DB component checks for own rule local-equipment-v1 against a disposable clone
// (scripts/New-TestDatabase.ps1, run via scripts/Run-LocalEquipmentCheck.ps1).
// Real PostgreSQL inventory continuation, commander overlay, power store and the
// original protocol codec; no client and no socket. Not a native acceptance.
public static class LocalEquipmentComponentChecks
{
    private sealed record Setup(LocalEquipmentStore Store,LocalEquipmentRules Rules,NativeBuildingSpeedups Speedups,NativeHeroXpTransactionStore Progression,
        NativePowerStore Power,VersionedProtocolAdapter Protocol,string Connection,Queue<long> Random);
    private static long _now=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    public const string SmithyId="local-equipment-test-smithy";
    // Explicit test allocation (documented in docs/local-rules/equipment.md, never a reward).
    public static readonly IReadOnlyDictionary<int,long> FixtureItems=new Dictionary<int,long>
    {
        [21112]=8,[21113]=2,[21114]=2,[21115]=2,[21116]=2,[21117]=2,[21134]=1,   // blueprints: common set (hero level 10) + one awakenable weapon
        [412]=500,[413]=300,[417]=300,[411]=40,[418]=5,[442]=100,[446]=1,           // materials, one awakening crystal 446 (plain awakening; the client offered no quick awaken in restc-006)
        [22001]=30,                                                              // blueprint fragments (30 -> blueprint 21001)
        [8011]=30,[22112]=30,                                                    // local-equipment-rest-v1 quick forge: material chest (quality 1), fragments of 21112
        [22113]=30,[22134]=30,[8015]=2                                           // client path: 3rd 20113 = quick forge (fragments of 21113), 2nd 20134 = quick forge (fragments of 21134), awaken 20134 without 446 = quick awaken (chest 8015 = quality-5 material 1:1)
    };
    public const long FixtureGold=300_000_000;

    private static Setup Create(string receipt,bool restRules=false)
    {
        var connection=Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION")??throw new InvalidDataException("Connection required");
        TrainingComponentChecks.ValidateRecoveryTarget(receipt,"native-feature");
        var input=VerifiedNativeProtocolInput.Load(Environment.GetEnvironmentVariable("ROK_PROTOCOL_SCHEMA_PATH")!,
            Environment.GetEnvironmentVariable("ROK_PROTOCOL_RECOVERY_OBSERVATION")!,Environment.GetEnvironmentVariable("ROK_RETAINED_CLIENT_ROOT")!);
        var featureRules=Environment.GetEnvironmentVariable("ROK_BUILDING_RULES_PATH")!;
        var recovered=new RecoveredNativeRules(VerifiedNativeRuleInput.Load(input,Environment.GetEnvironmentVariable("ROK_RETAINED_CLIENT_ROOT")!,
            Environment.GetEnvironmentVariable("ROK_CONSTRUCTION_CATALOG")!,Environment.GetEnvironmentVariable("ROK_GAME_RULES_PATH")!,featureRules),
            Environment.GetEnvironmentVariable("ROK_ORDINARY_MILITARY_UPGRADE_RULES") is { } military?File.ReadAllBytes(military):null);
        var root=Environment.GetEnvironmentVariable("ROK_LANDING_ROOT")!;var test=Environment.GetEnvironmentVariable("ROK_RETAINED_TEST_ROOT")!;
        var commanderSettings=LocalGameRules.Current?.Commanders??throw new InvalidDataException("ROK_LOCAL_GAME_RULES with commanders required");
        var configured=LocalGameRules.Current?.Equipment??throw new InvalidDataException("ROK_LOCAL_GAME_RULES with equipment required");
        // The local-equipment-v1 part runs with the rest switches off (forging rolls the tree at once); restRules = as configured.
        var settings=restRules?configured:configured with{TalentTree=false,QuickForge=false,QuickAwaken=false};
        var itemCatalog=Path.Combine(root,"data/native-hero-experience-catalog-20260927/tables.json");
        var heroCatalog=Path.Combine(root,"data/native-power-catalog-20260927/tables.json");
        var retained=VerifiedRestoredDocuments.Load(Path.Combine(test,"features/scout-exploration/20261002T094651681779Z-source/after-sql.json"));
        var items=NativeItemDocumentCodec.FromRecoveredSchema(input,itemCatalog,retained);
        // Same opt-in history admission as the native host (ROK_TRAINING_COUNT_DDL/_EXPRESSION).
        var ddl=Environment.GetEnvironmentVariable("ROK_TRAINING_COUNT_DDL");var expression=Environment.GetEnvironmentVariable("ROK_TRAINING_COUNT_EXPRESSION");
        var countHistory=ddl is null || expression is null?null:VerifiedNativeTrainingCountHistoryAdmission.FromCoordinatorPins(ddl,expression);
        var speedups=NativeBuildingSpeedups.FromConfiguration(Environment.GetEnvironmentVariable("ROK_RECOVERY_RULE_EXTENSIONS"),items,retained,itemCatalog,recovered.CityUpgrades,recovered.Input,countHistory)
            ??throw new InvalidDataException("Configured inventory continuation required");
        var heroes=NativeHeroDocumentCodec.FromRecoveredSchema(input,heroCatalog,retained);
        var progression=new NativeHeroXpTransactionStore(connection,heroes,items,itemCatalog);
        progression.AdmitRetainedReadOnlyHistory(retained);progression.Initialize();progression.AdmitRetainedItemContinuation(speedups.Inventory);
        var rules=new LocalEquipmentRules(recovered.Input,settings);
        LocalCommanderStore.InitializeSchema(connection);LocalEquipmentStore.InitializeSchema(connection);
        var technique=NativeTechniqueResearch.FromConfiguration(Environment.GetEnvironmentVariable("ROK_RECOVERY_RULE_EXTENSIONS"),recovered.Input);
        var power=NativePowerStore.FromRecoveredOriginalInputs(connection,heroCatalog,featureRules,recovered,technique);
        power.Commanders=new LocalCommanderRules(recovered.Input,commanderSettings);power.Equipment=rules;
        LocalBuffs.HeroSource=LocalEquipmentStore.HeroBuffSource(rules);
        var random=new Queue<long>();
        var store=new LocalEquipmentStore(connection,rules,speedups,heroes,power,max=>random.Count>0?Math.Min(random.Dequeue(),max-1):0,()=>_now);
        return new(store,rules,speedups,progression,power,new VersionedProtocolAdapter(input),connection,random);
    }

    public static void Run(string receipt,bool fixture)
    {
        if(fixture){PrepareNative(receipt);return;}
        var checks=0;void Check(bool value,string why){if(!value)throw new InvalidDataException("CHECK FAILED: "+why);checks++;Console.WriteLine("ok "+checks+" "+why);}
        void Denied(Func<LocalEquipmentResult> action,int code,string why)
        {
            try{action();throw new InvalidDataException("CHECK FAILED (not denied): "+why);}
            catch(LocalEquipmentDeniedException e){Check(e.Code==code,why+" -> code "+e.Code);}
        }
        _now=(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()/86_400_000+1)*86_400_000+3_600_000;
        var s=Create(receipt);var store=s.Store;var rules=s.Rules;
        using var db=new NpgsqlConnection(s.Connection);db.Open();
        object? Sql(string sql,params object[] values){using var c=new NpgsqlCommand(sql,db);foreach(var v in values)c.Parameters.AddWithValue(v);return c.ExecuteScalar();}
        string Snapshot()=>(string)Sql("""
            SELECT jsonb_build_object('items',(SELECT jsonb_agg(to_jsonb(t) ORDER BY character_id,item_id) FROM native_item_state t),
              'ops',(SELECT jsonb_agg(to_jsonb(t) ORDER BY character_id,operation_key) FROM local_equipment_ops t),
              'equip',(SELECT jsonb_agg(to_jsonb(t) ORDER BY character_id,equip_id) FROM local_equipment_items t),
              'orders',(SELECT jsonb_agg(to_jsonb(t) ORDER BY character_id,slot) FROM local_equipment_orders t),
              'heroes',(SELECT jsonb_agg(to_jsonb(t) ORDER BY character_id,hero_id) FROM local_commander_heroes t),
              'gold',(SELECT jsonb_agg(to_jsonb(t) ORDER BY character_id,kind) FROM resources t),
              'power',(SELECT jsonb_agg(to_jsonb(t) ORDER BY character_id) FROM native_power_v105_state t))::text
            """)!;
        long Count(int id)=>Sql("SELECT item_count FROM native_item_state WHERE character_id=1 AND item_id=$1",id) as long? ??0;
        long Gold()=>(long)Sql("SELECT amount FROM resources WHERE character_id=1 AND kind='gold'")!;
        JsonObject Hero(int id)=>JsonNode.Parse((string)(Sql("SELECT message::text FROM local_commander_heroes WHERE character_id=1 AND hero_id=$1",id)??
            Sql("SELECT message::text FROM native_hero_state WHERE character_id=1 AND hero_id=$1",id)!))!.AsObject();
        long HeroPower()=>s.Power.Read(1,1).HeroPower;
        Check((long)Sql("SELECT count(*) FROM local_equipment_ops")! ==0,"Fresh clone has no equipment history");

        // --- original tables ---
        var a=rules.Row(20112);
        Check(a is {Type:1,Quality:1,HeroLevel:10,Power:100} && a.Cost.Coin==100000 && a.Cost.BluePrint==21112 && a.Cost.Materials.SequenceEqual(new[]{(412,100L)}),"equipment_equipment 20112 (common weapon) costs/power");
        Check(rules.Row(20001).Cost.Materials.SequenceEqual(new[]{(440,110L),(441,20L),(445,20L)}) && rules.Row(20001).KvkStatus==4,"equipment_equipment 20001 legendary costs, KvK status 4");
        Check(rules.ProduceSeconds[412]==720 && rules.ProduceSeconds.Count==4,"equipment_smithy: 4 materials, 720 s");
        Check(rules.ComposeFormulas[411] is {New:418,Value:4} && rules.ComposeFormulas[22001] is {New:21001,Value:30},"equipment_material: 4 -> 1, 30 fragments -> blueprint");
        Check(rules.DecomposeFormulas[418] is {New:411,Value:4,Coin:20000},"equipment_DecomposeMaterial 418 -> 4x411 for 20000 gold");
        Check(rules.ForgeStages(1).SequenceEqual(new long[]{8900,0,0,0,1100}) && rules.ForgeStages(9)[4]==10000 && rules.CriticalPercent==30,"equipment_forge stages, Equipment_Critical_Probability 30");
        Check(LocalEquipmentRules.WireAwake(0)==0 && LocalEquipmentRules.WireAwake(1)==1 && LocalEquipmentRules.WireAwake(2)==11,"AwakeLevel wire = ParseAwakeLevel inverse");
        Check(rules.TalentTrees.Length>=6,"Special talent trees from talent_hero/hero_Tag: "+string.Join(",",rules.TalentTrees));
        Check(rules.Power(20112,0,0)==100 && rules.Talent(20112)!.Power>100 && rules.Power(20112,1,0)==rules.Talent(20112)!.Power,"Power: base vs special-talent row");

        // --- smithy required ---
        var before=Snapshot();var cursor0=s.Progression.ReadBootstrap(1,1).Cursor;
        Denied(()=>store.Compose(1,1,"e-no-smithy",SmithyId,20112),111,"Compose without Smithy");
        Check(Snapshot()==before,"Denied compose is mutation-free");
        using(var tx=db.BeginTransaction())
        {
            using(var c=new NpgsqlCommand("INSERT INTO buildings(character_id,id,kind,level,x,y,state,build_end_ms,native_schema) VALUES(1,$1,'31',1,-40,40,1,NULL,0)",db,tx))
            {c.Parameters.AddWithValue(SmithyId);c.ExecuteNonQuery();}
            s.Power.ObserveCommander(db,tx,1,1);tx.Commit();
        }
        // Explicit disposable test balance (gold is not set by New-TestDatabase).
        Sql("UPDATE resources SET amount=$1 WHERE character_id=1 AND kind='gold'",FixtureGold);
        Denied(()=>store.Compose(1,1,"e-no-items",SmithyId,20112),121,"Compose without blueprint/materials");
        Denied(()=>store.Compose(1,1,"e-kvk",SmithyId,20001),7009,"KvK-season equipment (KvkStatus 4) not forgeable");
        var grant=store.GrantTestItems(1,1,"e-grant",FixtureItems);
        Check(grant.ItemEventId>0 && Count(21112)==8 && Count(412)==500,"Explicit test allocation through the continuation");
        Sql("UPDATE resources SET amount=0 WHERE character_id=1 AND kind='gold'");
        Denied(()=>store.Compose(1,1,"e-poor",SmithyId,20112),110,"Compose without gold");
        Sql("UPDATE resources SET amount=$1 WHERE character_id=1 AND kind='gold'",FixtureGold);

        // --- compose: normal (stage 0) then special (stage 4) ---
        var wire=new LocalEquipmentWire(s.Protocol,store);
        Frame("ApiComposeEquipmentReq",new(){["BuildingId"]=SmithyId,["EquipmentCfgId"]=20112},out var composeRequest);
        s.Random.Enqueue(0);
        var composed=wire.ExecuteFor(composeRequest,1,1,"e-compose-1");
        Check(composed.Denial is null && composed.Result is {Gold:FixtureGold-100000},"Compose costs original Coin 100000");
        var first=composed.Result!.Ack["EquipId"]!.GetValue<string>();
        Check(first=="20112_1" && Count(21112)==7 && Count(412)==400,"Compose consumes blueprint + 100x412; id cfg_serial");
        Check(ClientCfg(rules,first)==20112,"Client lookup tonumber(Split(Id,'_')[1]) -> equipment_equipment 20112 (SetUIResult cfgData)");
        var composeFrames=Decode(wire.Success(composeRequest,composed.Result));
        Check(composeFrames.Select(f=>f.ApiName).SequenceEqual(new[]{"ApiEquipmentGetNtf","ApiComposeEquipmentAck"}),"Compose replies EquipmentGetNtf then ComposeEquipmentAck");
        Check(WireEquipIds(composeFrames) is {Count:2} composeIds && composeIds.All(id=>ClientCfg(rules,id)==20112),"Every equipment Id in the compose reply resolves in the client lookup");
        Check((int)Sql("SELECT talent_tree FROM local_equipment_items WHERE character_id=1 AND equip_id=$1",first)! ==0 &&
              (int)Sql("SELECT times FROM local_equipment_forge WHERE character_id=1 AND cfg_id=20112")! ==1,"Stage 0: no special talent, forge count 1");
        s.Random.Enqueue(9999);s.Random.Enqueue(0);
        var special=store.Compose(1,1,"e-compose-2",SmithyId,20112);
        var second=special.Ack["EquipId"]!.GetValue<string>();
        Check(second=="20112_2" && special.Ack["Special"]!.GetValue<bool>() && special.Ack["TalentTree"]!.GetValue<int>()==rules.TalentTrees[0],"Stage 4 (11 %): special talent with a random talent tree");
        Check(store.ComposeTimes(1,1,[20112]).Single().Times==0,"Special talent resets the forge count");
        Check(store.List(1,1).Count==2,"Equipment list has both instances");
        var listFrames=Decode(wire.ReadFor(Read("ApiGetEquipmentsListReq",new()),1,1));
        Check(WireEquipIds(listFrames) is {Count:2} listIds && listIds.All(id=>ClientCfg(rules,id)==20112),"Every listed equipment Id resolves in the client lookup");
        Check(LocalEquipmentRules.SerialOf("20112_7",20112)==7 && LocalEquipmentRules.SerialOf("7_20112",20112)==7,"Stored identity: cfg_serial and legacy serial_cfg rows load");
        Check(listFrames.Select(f=>f.ApiName).SequenceEqual(new[]{"ApiEquipComposeProbsNtf","ApiEquipBluePrintDisplayNtf","ApiGetEquipmentsListAck"}),"List replies probabilities, empty hide list and the bag");
        Check(!rules.Settings.Awaken || listFrames[2].Fields!["AwakeLimit"] is IEnumerable<object?> limits &&
              limits.Cast<IReadOnlyDictionary<string,object?>>().Any(l=>Convert.ToInt32(l["K"])==20134 && Convert.ToInt32(l["V"])==rules.Row(20134).ValidAwakeNum),
            "List AwakeLimit carries ValidAwakeNum per equipment (20134 -> "+rules.Row(20134).ValidAwakeNum+"), so the awaken tab lists it");
        // UIObjectBlackSmithsShopSystem shows Prob*100 as "%.1f%%": the wire carries the fraction.
        Check(listFrames[0].Fields!["Probs"] is IEnumerable<object?> probs && probs.Cast<IReadOnlyDictionary<string,object?>>()
            .Any(p=>Convert.ToInt32(p["Times"])==1 && Math.Abs(Convert.ToDouble(p["Prob"])-0.11)<1e-6),"Forge probability 1st time 0.11 (client shows 11.0%)");

        // --- equip / unequip (hero 14) ---
        var level14=LocalCommanderRules.Int(Hero(14),"Level");Console.WriteLine("hero 14 level "+level14);
        var power0=HeroPower();
        Denied(()=>store.Equip(1,1,"e-slot",first,14,2,0),7001,"Weapon into head slot");
        Denied(()=>store.Equip(1,1,"e-hero",first,9999,1,0),155,"Unknown commander");
        Frame("ApiEquipHeroReq",new(){["EquipId"]=first,["HeroId"]=14,["Slot"]=1,["PageIdx"]=0},out var equipRequest);
        var equipped=wire.ExecuteFor(equipRequest,1,1,"e-equip-1");
        Check(equipped.Denial is null,"Equip succeeds");
        Check(Decode(wire.Success(equipRequest,equipped.Result!)).Select(f=>f.ApiName).SequenceEqual(new[]{"ApiHeroUpdateNtf","ApiEquipmentGetNtf","ApiCommAck"}),"Equip replies HeroUpdateNtf, EquipmentGetNtf, CommAck");
        var h14=Hero(14);
        Check(h14["Equipments"]!.AsArray().Single()!["Equipment"]!["Id"]!.GetValue<string>()==first && h14["Equipments"]![0]!["Slot"]!.GetValue<int>()==1,"HeroInfo.Equipments carries the worn instance");
        Check(HeroPower()-power0==100 && s.Power.Read(1,1).Peak>=s.Power.Read(1,1).Total,"Worn equipment adds original Power 100; peak integrated");
        Check(LocalBuffs.GetHeroBuffs(db,null,1,14).GetValueOrDefault(4002)==0.05,"Commander buff: 4002 +0.05 from the worn weapon");
        // local-equipment-combat-v1 (equipment.combatBonus): the worn weapon's attribute joins the leading commander's battle bonus.
        var equipCombat=new LocalFormationCombat(null,false,true).Read(db,null,1,14);
        Check(Math.Abs(equipCombat.Attributes.GetValueOrDefault(4002)-0.05)<1e-9 && equipCombat.Formation==0,"Equipment combat bonus: 4002 +0.05 in the battle bonus of commander 14");
        Check(new LocalFormationCombat(null,false,false).Read(db,null,1,14).IsEmpty,"equipment.combatBonus off: no equipment bonus in battle");
        Check(new LocalFormationCombat(null,false,true).Read(db,null,1,15).IsEmpty || LocalBuffs.GetHeroBuffs(db,null,1,15).Count>0,"A commander without equipment has no equipment battle bonus");
        store.Equip(1,1,"e-equip-2",second,14,1,0);
        Check(Sql("SELECT slot FROM local_equipment_items WHERE character_id=1 AND equip_id=$1",first) is DBNull &&
              Hero(14)["Equipments"]!.AsArray().Single()!["Equipment"]!["Id"]!.GetValue<string>()==second,"Equipping into an occupied slot takes the old instance off");
        var talentPower=rules.Talent(20112)!.Power;
        Check(HeroPower()-power0==talentPower,"Special-talent instance adds equipment_talent.Power "+talentPower);
        Denied(()=>store.Decompose(1,1,"e-decompose-worn",SmithyId,second,false),8,"Worn equipment cannot be decomposed");
        Frame("ApiUnEquipHeroReq",new(){["EquipId"]=second,["HeroId"]=14,["PageIdx"]=0},out var unequipRequest);
        var off=wire.ExecuteFor(unequipRequest,1,1,"e-unequip");
        Check(off.Denial is null && !Hero(14).ContainsKey("Equipments") && HeroPower()==power0,"Unequip removes Equipments and its power");
        store.Equip(1,1,"e-equip-3",first,14,1,0);
        // Hero-level requirement: a level-20 helmet (20103) on a level-10 commander.
        if(level14<20)
        {
            store.GrantTestItems(1,1,"e-grant-20",new Dictionary<int,long>{[21103]=1,[419]=40,[420]=10});
            var helmet=store.Compose(1,1,"e-compose-20",SmithyId,20103).Ack["EquipId"]!.GetValue<string>();
            Denied(()=>store.Equip(1,1,"e-level",helmet,14,2,0),7005,"Hero level below equipment_equipment.HeroLevel 20");
        }

        // --- refine (special talent progress) ---
        var refineCost=rules.RefineCost(20112)!;
        var gold=Gold();s.Random.Enqueue(99);
        Frame("ApiRefineEquipmentReq",new(){["BuildingId"]=SmithyId,["EquipId"]=first,["Quick"]=false},out var refineRequest);
        var refined=wire.ExecuteFor(refineRequest,1,1,"e-refine-1");
        Check(refined.Denial is null && Gold()==gold-refineCost.Coin && (int)Sql("SELECT refine_times FROM local_equipment_items WHERE character_id=1 AND equip_id=$1",first)! ==1,
            "Refine costs equipment_refine Coin "+refineCost.Coin+", roll 99 >= 30: progress 1/4");
        Check(Decode(wire.Success(refineRequest,refined.Result!)).Select(f=>f.ApiName).SequenceEqual(new[]{"ApiHeroUpdateNtf","ApiEquipmentGetNtf","ApiRefineEquipmentAck"}),"Refine of a worn instance updates the hero");
        s.Random.Enqueue(99);store.Refine(1,1,"e-refine-2",SmithyId,first,false,0);
        s.Random.Enqueue(99);store.Refine(1,1,"e-refine-3",SmithyId,first,false,0);
        s.Random.Enqueue(99);s.Random.Enqueue(1);var guaranteed=store.Refine(1,1,"e-refine-4",SmithyId,first,false,0);
        Check(guaranteed.Ack["Special"]!.GetValue<bool>() && guaranteed.Ack["TalentTree"]!.GetValue<int>()==rules.TalentTrees[1],"4th refine (RefineMaxTime) guarantees the special talent");
        Denied(()=>store.Refine(1,1,"e-refine-5",SmithyId,first,false,0),8,"Refine of a special-talent instance");
        Denied(()=>store.Refine(1,1,"e-refine-quick",SmithyId,second,true,0),8,"Quick refine not admitted");
        Check(HeroPower()-power0==talentPower,"Refined special talent switches power to equipment_talent");

        // --- awaken (Q5 weapon 20134, ValidAwakeNum 1) ---
        var awakeCost=rules.AwakeCost(20134,1)!;
        var awakeGrant=awakeCost.Materials.Where(m=>m.Id!=442).ToDictionary(m=>m.Id,m=>m.Count+1);
        if(awakeCost.BluePrint>0)awakeGrant[awakeCost.BluePrint]=awakeGrant.GetValueOrDefault(awakeCost.BluePrint)+1;
        if(awakeGrant.Count>0)store.GrantTestItems(1,1,"e-grant-awake",awakeGrant);
        s.Random.Enqueue(0);var awakenable=store.Compose(1,1,"e-compose-awake",SmithyId,20134).Ack["EquipId"]!.GetValue<string>();
        gold=Gold();var crystals=Count(446);
        var awoke=store.Awaken(1,1,"e-awake",SmithyId,awakenable);
        Check((int)Sql("SELECT awake_level FROM local_equipment_items WHERE character_id=1 AND equip_id=$1",awakenable)! ==1 && Gold()==gold-awakeCost.Coin &&
              Count(446)==crystals-awakeCost.Materials.Where(m=>m.Id==446).Sum(m=>m.Count),"Awaken level 1 costs equipment_expertise (Coin "+awakeCost.Coin+", crystal 446)");
        Check(awoke.Updated.Single()["AwakeLevel"]!.GetValue<int>()==1,"Awakened instance on the wire: AwakeLevel 1");
        Denied(()=>store.Awaken(1,1,"e-awake-2",SmithyId,awakenable),7011,"Beyond ValidAwakeNum");
        Check(rules.Power(20134,0,1)==rules.Row(20134).Power+rules.AwakeBuffs(20134,1).Sum(b=>b.Power),"Awakened power adds equipment_Awakebuff.Power");

        // --- decompose ---
        Denied(()=>store.Decompose(1,1,"e-full",SmithyId,second,true),8,"Gem full return not admitted");
        var c412=Count(412);
        Frame("ApiDecomposeEquipmentReq",new(){["BuildingId"]=SmithyId,["EquipId"]=second},out var decomposeRequest);
        var decomposed=wire.ExecuteFor(decomposeRequest,1,1,"e-decompose");
        var back=rules.Separate(20112,0).Single(m=>m.Id==412).Count;
        Check(decomposed.Denial is null && Count(412)==c412+back && Sql("SELECT 1 FROM local_equipment_items WHERE character_id=1 AND equip_id=$1",second) is null,"Decompose returns equipment_separate "+back+"x412");
        Check(Decode(wire.Success(decomposeRequest,decomposed.Result!)).Select(f=>f.ApiName).SequenceEqual(new[]{"ApiEquipmentDelNtf","ApiDecomposeEquipmentAck"}),"Decompose replies EquipmentDelNtf then DecomposeEquipmentAck");
        Denied(()=>store.Decompose(1,1,"e-decompose-again",SmithyId,second,false),7000,"Decomposed instance is gone");

        // --- materials ---
        var c411=Count(411);var c418=Count(418);
        // Count = input items (client sends formula.Value per compose): 8x411 -> 2x418.
        Frame("ApiComposeEquipMaterialReq",new(){["BuildingId"]=SmithyId,["ItemId"]=411,["Count"]=8},out var materialRequest);
        var material=wire.ExecuteFor(materialRequest,1,1,"e-material");
        Check(material.Denial is null && Count(411)==c411-8 && Count(418)==c418+2,"Material compose Count 8 (inputs): 8x411 -> 2x418");
        var materialAck=Decode(wire.Success(materialRequest,material.Result!)).Last();
        Check(materialAck.ApiName=="ApiComposeEquipMaterialAck" && Convert.ToInt32(materialAck.Fields!["ItemId"])==418 && Convert.ToInt32(materialAck.Fields["Count"])==2,"ComposeEquipMaterialAck reports the product");
        Denied(()=>store.ComposeMaterial(1,1,"e-material-poor",SmithyId,411,100),121,"Material compose beyond stock");
        gold=Gold();store.DecomposeMaterial(1,1,"e-material-split",SmithyId,418,1);
        Check(Count(418)==c418+1 && Count(411)==c411-8+4 && Gold()==gold-20000,"Material decompose 1x418 -> 4x411 for 20000 gold");
        // --- blueprint fragments -> blueprint (equipment_material Type 2, 30 -> 1), as UIObjectEquipMaterial sends it:
        // ComposeEquipMaterial -> EquipHandler.RequestComposeEquipMaterial(buildId, formula.OldMaterial, count) ---
        Check(rules.ComposeFormula(22001) is {Old:22001,New:21001,Value:30,Type:2},"Fragment 22001: 30 -> blueprint 21001");
        Check(rules.ComposeFormulas.Values.Where(f=>f.Type==2).All(f=>f.Value==30 && rules.Equipment.Values.Any(e=>e.Cost.BluePrint==f.New)),
            "Every Type-2 formula turns 30 fragments into a forgeable blueprint");
        var fragmentsBefore=Snapshot();
        foreach(var (bad,count,code,why) in new[]{(22001,0,4,"Count 0"),(22001,29,4,"Count 29 < 30 fragments"),(22001,60,121,"Count 60 with 30 fragments"),
            (21001,30,4,"blueprint is no compose input"),(99999,30,4,"unknown item"),(446,30,4,"no compose formula")})
        {
            Frame("ApiComposeEquipMaterialReq",new(){["BuildingId"]=SmithyId,["ItemId"]=bad,["Count"]=count},out var badRequest);
            var refused=wire.ExecuteFor(badRequest,1,1,"e-blueprint-bad-"+bad+"-"+count);
            var reply=refused.Denial is null?[]:Decode(refused.Denial);
            Check(refused.Result is null && reply.Count==1 && reply[0].ApiName=="ApiCommAck" && Convert.ToInt32(reply[0].Fields!["Api"])==9757 &&
                Convert.ToInt32(reply[0].Fields!["Code"])==code && refused.Reason is not null,"Fragment compose refused with CommAck(9757,"+code+"): "+why+" ("+refused.Reason+")");
        }
        Check(Snapshot()==fragmentsBefore,"Refused fragment composes are mutation-free");
        var blueprintCursor=s.Progression.ReadBootstrap(1,1).Cursor;
        // Exactly the failing client request: ItemId=22001 (formula.OldMaterial), Count=30 (30/30 fragments).
        Frame("ApiComposeEquipMaterialReq",new(){["BuildingId"]=SmithyId,["ItemId"]=22001,["Count"]=30},out var blueprintRequest);
        var blueprint=wire.ExecuteFor(blueprintRequest,1,1,"e-blueprint");
        Check(blueprint.Denial is null && Count(22001)==0 && Count(21001)==1,"30 fragments 22001 compose blueprint 21001 (client request ItemId=22001, Count=30)");
        var blueprintFrames=Decode(wire.Success(blueprintRequest,blueprint.Result!));
        Check(blueprintFrames.Single().ApiName=="ApiComposeEquipMaterialAck" && Convert.ToInt32(blueprintFrames[0].Fields!["ItemId"])==21001 &&
            Convert.ToInt32(blueprintFrames[0].Fields!["Count"])==1,"ComposeEquipMaterialAck{ItemId=21001,Count=1} (client FlyReward of the blueprint)");
        var blueprintDelivery=s.Progression.ReadDeliveryAfter(1,1,blueprintCursor,8);
        Check(blueprintDelivery.Events.Count==1 && blueprintDelivery.Events[0].Items!.Items.Select(i=>(i.Id,i.Count)).Order().SequenceEqual(new[]{(21001,1L),(22001,0L)}),
            "Item push (ItemUpdateNtf event): 21001 -> 1, 22001 -> 0");
        Check((string)Sql("SELECT operation FROM local_equipment_ops WHERE character_id=1 AND operation_key='e-blueprint'")! =="material-compose" &&
            Sql("SELECT item_command_sha256 FROM local_equipment_ops WHERE character_id=1 AND operation_key='e-blueprint'") is string,"Fragment compose ledger row with item command hash");
        var blueprintBoot=s.Progression.ReadBootstrap(1,1).Inventory.Items;
        Check(blueprintBoot.Single(i=>i.Id==21001).Count==1 && !blueprintBoot.Any(i=>i.Id==22001 && i.Count>0),"Item bootstrap (relogin) serves the blueprint, no fragments");
        // Own rule: a Count that is no multiple of Value consumes only whole groups (31 -> 1 blueprint, 1 fragment stays).
        store.GrantTestItems(1,1,"e-grant-fragments-2",new Dictionary<int,long>{[22001]=31});
        Frame("ApiComposeEquipMaterialReq",new(){["BuildingId"]=SmithyId,["ItemId"]=22001,["Count"]=31},out var partialRequest);
        var partial=wire.ExecuteFor(partialRequest,1,1,"e-blueprint-31");
        Check(partial.Denial is null && partial.Result!.Ack["Count"]!.GetValue<int>()==1 && Count(22001)==1 && Count(21001)==2,"Count 31: one blueprint, one fragment remains");

        // --- forging takes the blueprint, never fragments ---
        // 20001 (blueprint 21001, KvkStatus 4) stays locked by maxKvkStatus 0 even with the blueprint (7009 before any cost).
        Denied(()=>store.Compose(1,1,"e-forge-20001",SmithyId,20001),7009,"Legendary 20001 with blueprint 21001: KvK-season lock");
        Check(Count(21001)==2,"KvK-locked forge consumes nothing");
        // KvK-free legendary 20007 (blueprint 21007 from 30x22007): fragments alone do not forge.
        var legend=rules.Row(20007);
        Check(legend is {Quality:5,KvkStatus:0,Visible:true} && legend.Cost.BluePrint==21007 && rules.ComposeFormula(22007).New==21007,
            "equipment_equipment 20007: legendary, KvkStatus 0, blueprint 21007 <- 30x22007");
        var legendGrant=legend.Cost.Materials.ToDictionary(m=>m.Id,m=>m.Count);legendGrant[22007]=30;
        store.GrantTestItems(1,1,"e-grant-legend",legendGrant);
        Denied(()=>store.Compose(1,1,"e-forge-fragments",SmithyId,20007),121,"Forge 20007 with 30 fragments but no blueprint");
        Frame("ApiComposeEquipMaterialReq",new(){["BuildingId"]=SmithyId,["ItemId"]=22007,["Count"]=30},out var legendBlueprintRequest);
        Check(wire.ExecuteFor(legendBlueprintRequest,1,1,"e-blueprint-legend").Denial is null && Count(21007)==1 && Count(22007)==0,"30x22007 -> blueprint 21007");
        var legendGold=Gold();var legendStock=legend.Cost.Materials.ToDictionary(m=>m.Id,m=>Count(m.Id));
        s.Random.Enqueue(0);
        var legendForged=store.Compose(1,1,"e-forge-legend",SmithyId,20007);
        Check(Count(21007)==0 && Gold()==legendGold-legend.Cost.Coin && legend.Cost.Materials.All(m=>Count(m.Id)==legendStock[m.Id]-m.Count) &&
            legendForged.Ack["EquipId"]!.GetValue<string>().StartsWith("20007_",StringComparison.Ordinal),"Forge 20007 consumes blueprint 21007, Coin "+legend.Cost.Coin+" and its materials");

        // --- material orders ---
        var idle=store.Orders(1,1);
        Check(idle.Count==5 && idle.All(o=>(int)o["State"]! ==LocalEquipmentStore.Idle && o["LeftTime"] is 0L && o["TotalTime"] is 0L),"Five idle production slots with LeftTime 0 (EquipHandler proto 134 adds ServerTime)");
        var statusFrames=Decode(wire.ReadFor(Read("ApiGetEquipMaterialOrdersStatusReq",new(){["BuildingId"]=SmithyId}),1,1));
        Check(statusFrames.Select(f=>f.ApiName).SequenceEqual(new[]{"ApiEquipMaterialOrderStatusNtf","ApiCommAck"}) &&
              Convert.ToInt32(statusFrames[1].Fields!["Api"])==9750 && Convert.ToInt32(statusFrames[1].Fields!["Code"])==1,"Order status replies Ntf then CommAck(9750, OK) for the expectedApi-less callback");
        // Exact original request (UIObjectEquipMaterial proto 17): first idle slot, item of the tapped icon, Count 10, no seckill.
        Frame("ApiEquipMaterialOrderAddReq",new(){["BuildingId"]=SmithyId,["Order"]=new Dictionary<string,object?>{["Index"]=1,["ItemId"]=412,["Count"]=10,["Seckill"]=false}},out var addRequest);
        var added=wire.ExecuteFor(addRequest,1,1,"e-order-1");
        Check(added.Denial is null && Decode(wire.Success(addRequest,added.Result!)).Select(f=>f.ApiName).SequenceEqual(new[]{"ApiEquipMaterialOrderStatusNtf","ApiCommAck"}),"Order add replies status then CommAck");
        var orders=store.Orders(1,1);
        Check((int)orders[0]["State"]! ==LocalEquipmentStore.Producing && (long)orders[0]["LeftTime"]! ==720_000 && (long)orders[0]["TotalTime"]! ==720_000,"First order producing for 720 s");
        store.AddOrder(1,1,"e-order-2",SmithyId,2,413,1,false);store.AddOrder(1,1,"e-order-3",SmithyId,3,417,1,false);
        store.AddOrder(1,1,"e-order-4",SmithyId,4,414,1,false);store.AddOrder(1,1,"e-order-5",SmithyId,5,412,1,false);
        Check((int)store.Orders(1,1)[1]["State"]! ==LocalEquipmentStore.Waiting,"Later orders wait (sequential production)");
        Denied(()=>store.AddOrder(1,1,"e-order-6",SmithyId,1,412,1,false),7008,"Sixth order: queue full");
        Denied(()=>store.AddOrder(1,1,"e-order-seckill",SmithyId,1,412,1,true),8,"Gem instant production not admitted");
        Denied(()=>store.AddOrder(1,1,"e-order-bad",SmithyId,1,440,1,false),4,"Only equipment_smithy materials");
        Denied(()=>store.AddOrder(1,1,"e-order-negative",SmithyId,1,412,-1,false),4,"Negative Count refused");
        _now+=721_000;
        orders=store.Orders(1,1);
        Check((int)orders[0]["State"]! ==LocalEquipmentStore.Complete && (int)orders[1]["State"]! ==LocalEquipmentStore.Producing && (long)orders[1]["LeftTime"]! ==719_000,"After 721 s: order 1 complete, order 2 producing");
        store.RemoveOrder(1,1,"e-order-cancel",SmithyId,2,true);
        orders=store.Orders(1,1);
        Check((int)orders[1]["State"]! ==LocalEquipmentStore.Idle && (int)orders[2]["State"]! ==LocalEquipmentStore.Producing && (long)orders[2]["LeftTime"]! ==720_000,"Cancelling the producing order starts the next now");
        store.RemoveOrder(1,1,"e-order-delete",SmithyId,4,false);
        Check((int)store.Orders(1,1)[3]["State"]! ==LocalEquipmentStore.Idle,"Waiting order deleted");
        Denied(()=>store.RemoveOrder(1,1,"e-order-delete-complete",SmithyId,1,false),8,"Complete order must be collected, not deleted");
        var c412b=Count(412);
        Frame("ApiEquipMaterialOrderEndReq",new(){["BuildingId"]=SmithyId},out var endRequest);
        var ended=wire.ExecuteFor(endRequest,1,1,"e-order-end");
        Check(rules.MaterialOrderCount==15,"gdconst One_Group_Material_Produce_Count = 15 (client shows x15 per order)");
        Check(ended.Denial is null && Count(412)==c412b+15 && (int)store.Orders(1,1)[0]["State"]! ==LocalEquipmentStore.Idle,"Collect: +15x412 (original group size), slot 1 idle");
        Check(Decode(wire.Success(endRequest,ended.Result!)).Select(f=>f.ApiName).SequenceEqual(new[]{"ApiEquipMaterialOrderStatusNtf","ApiEquipMaterialOrderEndAck"}),"Collect replies status then EquipMaterialOrderEndAck");
        var restartedOrders=Create(receipt).Store.Orders(1,1);
        Check(JsonSerializer.Serialize(restartedOrders)==JsonSerializer.Serialize(store.Orders(1,1)),"Order queue persists across a new store (restart)");

        // --- equipment pages ---
        store.SavePage(1,1,"e-page-save",14,1,"Seite A");store.RenamePage(1,1,"e-page-rename",1,"Seite B");
        var pages=store.Pages(1,1,[]);
        Check(pages.Single().Name=="Seite B" && pages.Single().Equipments.Single().Equip["Id"]!.GetValue<string>()==first,"Saved page holds the worn instance");
        store.Unequip(1,1,"e-page-off",first,14,0);
        Frame("ApiLoadEquipmentPageReq",new(){["HeroId"]=14,["PageIdx"]=1},out var loadRequest);
        var loaded=wire.ExecuteFor(loadRequest,1,1,"e-page-load");
        Check(loaded.Denial is null && Hero(14)["Equipments"]!.AsArray().Single()!["Equipment"]!["Id"]!.GetValue<string>()==first,"Loading the page re-equips");
        Check(Decode(wire.Success(loadRequest,loaded.Result!)).Last().ApiName=="ApiLoadEquipmentPageAck","LoadEquipmentPageAck");
        store.DeletePages(1,1,"e-page-delete",[1]);
        Denied(()=>store.LoadPage(1,1,"e-page-load-2",14,1),4,"Deleted page");
        Check(Decode(wire.ReadFor(Read("ApiGetEquipmentPagesReq",new()),1,1)).Single().ApiName=="ApiGetEquipmentPagesAck","Pages read");

        // --- local-equipment-rest-v1: talent tree choice (hold), quick forge / refine / awaken, client buff aggregation ---
        {
            var r=Create(receipt,restRules:true);var rs=r.Store;var rr=r.Rules;var rw=new LocalEquipmentWire(r.Protocol,rs);
            Check(rr.Settings is {TalentTree:true,QuickForge:true,QuickAwaken:true,CombatBonus:true},"equipment.talentTree/quickForge/quickAwaken/combatBonus on in the rules file");
            Check(rr.ChoosableTrees.SequenceEqual(LocalEquipmentRules.ClientTrees.Where(rr.TalentTrees.Contains)),"Choosable trees = client panel 1,2,3,4,5,16: "+string.Join(",",rr.ChoosableTrees));
            Check(rw.IsCommand("ApiQuickComposeEquipmentReq") && rw.IsCommand("ApiQuickAwakeEquipmentReq") && rw.IsCommand("ApiComposeEquipmentTalentTreeReq") &&
                  !rw.IsRefused("ApiQuickComposeEquipmentReq") && rw.IsRefused("ApiEquipmentHeroSwitchPageReq"),"Rest switches route 9716/9275/9710 as commands; hero pages stay refused");
            // Hold: a special talent waits for the player's tree.
            rs.GrantTestItems(1,1,"e-rest-grant",new Dictionary<int,long>{[21112]=3,[412]=300});
            r.Random.Enqueue(9999); // stage 4; no tree roll while the choice is held
            Frame("ApiComposeEquipmentReq",new(){["BuildingId"]=SmithyId,["EquipmentCfgId"]=20112},out var holdRequest);
            var holdResult=rw.ExecuteFor(holdRequest,1,1,"e-rest-hold");
            var held=holdResult.Result!.Ack["EquipId"]!.GetValue<string>();
            var holdFrames=Decode(rw.Success(holdRequest,holdResult.Result));
            Check(holdResult.Result.Ack["Hold"]!.GetValue<bool>() && holdFrames.Single().ApiName=="ApiComposeEquipmentAck" && holdFrames[0].Fields!["Hold"] is true &&
                  (string?)holdFrames[0].Fields!["HoldEquipId"]==held && (int)Sql("SELECT talent_tree FROM local_equipment_items WHERE character_id=1 AND equip_id=$1",held)! ==0,
                "Special forge with talentTree: Hold=true, HoldEquipId, tree 0, no EquipmentGetNtf before the choice");
            Denied(()=>rs.Compose(1,1,"e-rest-held-forge",SmithyId,20112),LocalEquipmentRules.HoldPending,"Forging while a choice is pending");
            var holdRead=Decode(rw.ReadFor(Read("ApiGetHoldEquipmentReq",new(){["BuildingId"]=held}),1,1)).Single();
            Check(holdRead.ApiName=="ApiGetHoldEquipmentAck" && (string?)holdRead.Fields!["EquipId"]==held && holdRead.Fields.GetValueOrDefault("Equip") is not null,"9712 (BuildingId = equipment id) returns the held instance");
            Denied(()=>rs.ChooseTree(1,1,"e-rest-tree-bad",SmithyId,held,7),4,"Tree 7 is not on the client panel");
            Frame("ApiComposeEquipmentTalentTreeReq",new(){["BuildingId"]=SmithyId,["EquipId"]=held,["TalentTree"]=2},out var treeRequest);
            var tree=rw.ExecuteFor(treeRequest,1,1,"e-rest-tree");
            var treeFrames=Decode(rw.Success(treeRequest,tree.Result!));
            Check(treeFrames.Select(f=>f.ApiName).SequenceEqual(new[]{"ApiEquipmentGetNtf","ApiComposeEquipmentTalentTreeAck"}) &&
                  (int)Sql("SELECT talent_tree FROM local_equipment_items WHERE character_id=1 AND equip_id=$1",held)! ==2 &&
                  (string?)Decode(rw.ReadFor(Read("ApiGetHoldEquipmentReq",new(){["BuildingId"]=SmithyId}),1,1)).Single().Fields!["EquipId"]=="","9710: tree 2 set, EquipmentGetNtf + TalentTreeAck, hold released");
            // Quick forge: material chest 8011 for 412 and 30 fragments for the blueprint.
            var fragment=rr.ComposeFormulas.Values.First(f=>f.Type==2 && f.New==21112).Old;
            rs.GrantTestItems(1,1,"e-rest-grant-quick",new Dictionary<int,long>{[8011]=30,[fragment]=30,[21112]=2});
            var restC412=Count(412);var c21112=Count(21112);var c8011=Count(8011);var cFrag=Count(fragment);
            List<Dictionary<string,object?>> Groups(params (int Need,(int Id,long Cnt)[] List)[] g)=>g.Select(x=>new Dictionary<string,object?>{["ItemId"]=x.Need,
                ["List"]=x.List.Select(i=>(object)new Dictionary<string,object?>{["Id"]=i.Id,["Cnt"]=i.Cnt}).ToArray()}).ToList();
            Frame("ApiQuickComposeEquipmentReq",new(){["BuildingId"]=SmithyId,["EquipmentCfgId"]=20112,["Materials"]=Groups((21112,[(fragment,30)]),(412,[(412,70),(8011,30)])).Cast<object>().ToArray()},out var quickRequest);
            r.Random.Enqueue(0);
            var quick=rw.ExecuteFor(quickRequest,1,1,"e-rest-quick");
            Check(quick.Denial is null && Count(412)==restC412-70 && Count(8011)==c8011-30 && Count(fragment)==cFrag-30 && Count(21112)==c21112 &&
                  Decode(rw.Success(quickRequest,quick.Result!)).Last().ApiName=="ApiComposeEquipmentAck","9716: blueprint from 30 fragments, 412 from 70 + 30 chests 8011 -> ComposeEquipmentAck");
            Frame("ApiQuickComposeEquipmentReq",new(){["BuildingId"]=SmithyId,["EquipmentCfgId"]=20112,["Materials"]=Groups((412,[(412,10)])).Cast<object>().ToArray()},out var shortRequest);
            var shortResult=rw.ExecuteFor(shortRequest,1,1,"e-rest-quick-short");
            Check(shortResult.Denial is not null && Convert.ToInt32(Decode(shortResult.Denial).Single().Fields!["Code"])==121,"9716: 10 of 100 materials -> 121");
            Frame("ApiQuickComposeEquipmentReq",new(){["BuildingId"]=SmithyId,["EquipmentCfgId"]=20112,["Materials"]=Groups((412,[(999,100)])).Cast<object>().ToArray()},out var badRequest);
            var badResult=rw.ExecuteFor(badRequest,1,1,"e-rest-quick-bad");
            Check(badResult.Denial is not null && Convert.ToInt32(Decode(badResult.Denial).Single().Fields!["Code"])==4,"9716: unrelated source item -> 4");
            // Quick refine (Quick=true with groups) of a fresh instance.
            r.Random.Enqueue(0);var refineMe=rs.Compose(1,1,"e-rest-refine-base",SmithyId,20112).Ack["EquipId"]!.GetValue<string>();
            var refineCostRest=rr.RefineCost(20112)!;
            Frame("ApiRefineEquipmentReq",new(){["BuildingId"]=SmithyId,["EquipId"]=refineMe,["Quick"]=true,
                ["Materials"]=Groups(refineCostRest.Materials.Select(m=>(m.Id,new[]{(m.Id,m.Count)})).ToArray()).Cast<object>().ToArray()},out var quickRefine);
            var refineBefore=(int)Sql("SELECT refine_times FROM local_equipment_items WHERE character_id=1 AND equip_id=$1",refineMe)!;r.Random.Enqueue(99);
            var quickRefined=rw.ExecuteFor(quickRefine,1,1,"e-rest-quick-refine");
            Check(quickRefined.Denial is null && (int)Sql("SELECT refine_times FROM local_equipment_items WHERE character_id=1 AND equip_id=$1",refineMe)! ==refineBefore+1,"Quick refine (Quick=true, groups) admitted with quickForge: one more refine step");
            // Quick awaken (9275 -> 9276).
            var awakeCostRest=rr.AwakeCost(20134,1)!;
            var awakeItems=awakeCostRest.Materials.ToDictionary(m=>m.Id,m=>m.Count);
            if(awakeCostRest.BluePrint>0)awakeItems[awakeCostRest.BluePrint]=awakeItems.GetValueOrDefault(awakeCostRest.BluePrint)+1;
            var forgeItems=rr.Row(20134).Cost.Materials.ToDictionary(m=>m.Id,m=>m.Count);forgeItems[rr.Row(20134).Cost.BluePrint]=1;
            rs.GrantTestItems(1,1,"e-rest-grant-awake",awakeItems.Concat(forgeItems).GroupBy(p=>p.Key).ToDictionary(g=>g.Key,g=>g.Sum(p=>p.Value)));
            r.Random.Enqueue(0);var awakeMe=rs.Compose(1,1,"e-rest-awake-base",SmithyId,20134).Ack["EquipId"]!.GetValue<string>();
            Frame("ApiQuickAwakeEquipmentReq",new(){["BuildingId"]=SmithyId,["EquipId"]=awakeMe,
                ["Materials"]=Groups(awakeCostRest.Materials.Select(m=>(m.Id,new[]{(m.Id,m.Count)})).ToArray()).Cast<object>().ToArray()},out var quickAwake);
            var awoken=rw.ExecuteFor(quickAwake,1,1,"e-rest-quick-awake");
            var awakeFrames=Decode(rw.Success(quickAwake,awoken.Result!));
            Check(awoken.Denial is null && awakeFrames.Last().ApiName=="ApiQuickAwakeEquipmentAck" && (int)Sql("SELECT awake_level FROM local_equipment_items WHERE character_id=1 AND equip_id=$1",awakeMe)! ==1,
                "9275: quick awaken -> ApiQuickAwakeEquipmentAck (9276), awake level 1");
            // Client buff aggregation (HeroHandler.GetHeroEquipmentsBuff): KvK treasures and 90000 never count.
            Check(rr.HeroBuffs(14,[(20201,0,0)]).Count==0 && rr.HeroBuffs(14,[(20112,0,0)]).GetValueOrDefault(4002)==0.05,"Hero buffs: KvK treasure 20201 skipped, normal weapon counted");
            Check(rr.HeroBuffs(14,rr.Equipment.Keys.Where(k=>rr.Equipment[k].Buffs.Any(b=>b.Type==LocalEquipmentRules.SkillEffect)).Take(3).Select(k=>(k,0,0))).Keys.All(k=>k!=LocalEquipmentRules.SkillEffect),
                "Hero buffs never sum skill effect 90000");
        }

        // --- integrity, delivery, persistence ---
        using(var tx=db.BeginTransaction())
        {
            s.Speedups.Inventory.Verify(db,tx,1,1);checks++;
            using(var c=new NpgsqlCommand("UPDATE local_equipment_ops SET item_command_sha256=repeat('0',64) WHERE character_id=1 AND operation_key='e-grant'",db,tx))c.ExecuteNonQuery();
            try{s.Speedups.Inventory.Verify(db,tx,1,1);throw new InvalidDataException("CHECK FAILED: tampered ledger admitted");}
            catch(InvalidDataException e) when(e.Message.StartsWith("Local equipment",StringComparison.Ordinal)){checks++;Console.WriteLine("ok tampered equipment ledger detected");}
            tx.Rollback();
        }
        Check((long)Sql("SELECT count(*) FROM local_equipment_ops WHERE character_id=1 AND item_command_sha256 IS NOT NULL")! ==
            (long)Sql("SELECT count(*) FROM native_item_continuations WHERE character_id=1 AND command->>'Kind'='local-equipment-v1'")!,"Ledger and continuation are one-to-one");
        var delivered=s.Progression.ReadDeliveryAfter(1,1,cursor0,128);
        Check(delivered.Events.Count==(long)Sql("SELECT count(*) FROM local_equipment_ops WHERE character_id=1 AND item_command_sha256 IS NOT NULL")!,"Every committed equipment item change is delivered (ItemUpdateNtf)");
        var restarted=Create(receipt);
        Check(restarted.Store.List(1,1).Select(e=>e["Id"]!.GetValue<string>()).SequenceEqual(store.List(1,1).Select(e=>e["Id"]!.GetValue<string>())),"Equipment persists across a new store (restart)");
        Check(restarted.Store.HeroEquipments(1,1,14).Single().Equip["Id"]!.GetValue<string>()==first,"Worn equipment persists across restart");
        var boot=s.Progression.ReadBootstrap(1,1);
        Check(boot.Inventory.Items.Single(i=>i.Id==412).Count==Count(412),"Retained bootstrap serves the continued material stock");
        Check(s.Power.Read(1,1).Peak>=s.Power.Read(1,1).Total,"Power peak never below the projection");
        Console.WriteLine(JsonSerializer.Serialize(new{localEquipmentComponentChecks=checks,nativeClientAccepted=false}));

        void Frame(string api,Dictionary<string,object?> fields,out VersionedProtocolAdapter.GatewayFrame frame)
        {
            var bytes=s.Protocol.Frame(api,fields);
            if(!s.Protocol.TryDecodeFrame(bytes,out var decoded,out var used) || used!=bytes.Length || decoded is null)throw new InvalidDataException("Request roundtrip failed: "+api);
            frame=decoded;
        }
        VersionedProtocolAdapter.GatewayFrame Read(string api,Dictionary<string,object?> fields){Frame(api,fields,out var f);return f;}
        List<VersionedProtocolAdapter.GatewayFrame> Decode(byte[] bytes)
        {
            var list=new List<VersionedProtocolAdapter.GatewayFrame>();var offset=0;
            while(offset<bytes.Length)
            {
                if(!s.Protocol.TryDecodeFrame(bytes.AsSpan(offset),out var f,out var used) || f is null || used<=0)throw new InvalidDataException("Reply decode failed");
                list.Add(f);offset+=used;
            }
            return list;
        }
    }

    // Mirrors the original client lookup: cfgData = EquipHandler:GetEquipmentCfg(tonumber(Utils.Split(Id,"_")[1])).
    public static int? ClientCfg(LocalEquipmentRules rules,string id)
    {
        if(!int.TryParse(id.Split('_')[0],NumberStyles.None,CultureInfo.InvariantCulture,out var cfg))return null;
        try{rules.Row(cfg);return cfg;}catch(LocalEquipmentDeniedException){return null;}
    }
    // Every SingleEquipment.Id on the wire (EquipmentGetNtf, Compose/Refine/Awake Ack, list, hero equipments).
    public static List<string> WireEquipIds(IEnumerable<VersionedProtocolAdapter.GatewayFrame> frames)
    {
        var ids=new List<string>();
        void Walk(object? value)
        {
            if(value is IReadOnlyDictionary<string,object?> map)
            {
                if(map.TryGetValue("Id",out var id) && id is string s && map.ContainsKey("TalentTree"))ids.Add(s);
                foreach(var v in map.Values)Walk(v);
            }
            else if(value is IEnumerable<object?> list && value is not string)foreach(var v in list)Walk(v);
        }
        foreach(var f in frames)Walk(f.Fields);
        return ids;
    }

    // Native client test preparation on an UNUSED clone: Smithy (City Hall 16 is
    // otherwise required), test gold and the explicit item allocation above.
    private static void PrepareNative(string receipt)
    {
        using(var db=new NpgsqlConnection(Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION")!+";Pooling=false"))
        {
            db.Open();using var active=new NpgsqlCommand("SELECT count(*) FROM pg_stat_activity WHERE datname=current_database() AND pid<>pg_backend_pid()",db);
            if((long)active.ExecuteScalar()! !=0)throw new InvalidOperationException("Fixture requires an unused native test clone");
        }
        _now=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var s=Create(receipt);
        // Free spot next to the parent city's buildings; override with ROK_EQUIPMENT_FIXTURE_X/_Y.
        var x=int.Parse(Environment.GetEnvironmentVariable("ROK_EQUIPMENT_FIXTURE_X")??"-12");var y=int.Parse(Environment.GetEnvironmentVariable("ROK_EQUIPMENT_FIXTURE_Y")??"6");
        using(var db=new NpgsqlConnection(s.Connection))
        {
            db.Open();using var tx=db.BeginTransaction();
            using(var c=new NpgsqlCommand("SELECT count(*) FROM buildings WHERE character_id=1 AND kind='31'",db,tx))
                if((long)c.ExecuteScalar()! ==0)
                    using(var insert=new NpgsqlCommand("INSERT INTO buildings(character_id,id,kind,level,x,y,state,build_end_ms,native_schema) VALUES(1,$1,'31',1,$2,$3,1,NULL,0)",db,tx))
                    {insert.Parameters.AddWithValue(SmithyId);insert.Parameters.AddWithValue(x);insert.Parameters.AddWithValue(y);insert.ExecuteNonQuery();}
            using(var c=new NpgsqlCommand("UPDATE resources SET amount=greatest(amount,$1) WHERE character_id=1 AND kind='gold'",db,tx)){c.Parameters.AddWithValue(FixtureGold);c.ExecuteNonQuery();}
            s.Power.ObserveCommander(db,tx,1,1);tx.Commit();
        }
        var result=s.Store.GrantTestItems(1,1,"explicit-equipment-test-items",FixtureItems);
        Console.WriteLine(JsonSerializer.Serialize(new{fixturePrepared=true,earnedReward=false,nativeClientAccepted=false,character=1,smithy=SmithyId,x,y,gold=FixtureGold,
            items=FixtureItems.Select(g=>new{Id=g.Key,Cnt=g.Value}),result.ItemEventId}));
    }
}
