using System.Text.Json;
using Npgsql;
using Rok.CityUpgradeV286;
using Rok.CityUpgradeV294;
using Rok.ConstructionV231;
using Rok.HospitalUpgradeV264;
using Rok.Inventory;
using Rok.Persistence;
using Rok.PowerV131;
using Rok.ProtocolInputs;

// Component checks for local-building-items-v1 (docs/local-rules/building-items.md) on a DISPOSABLE
// copy of a "-Preset hall25" fixture clone: character 1 at City Hall 24 with Wall/Market 24, Castle 17 L1
// and the marked test items 110 x1, 109 x2, 145 x2 (with -FixtureUpgradeItems also Formation 46 L2 and 60019 x10).
// Also local-guard-tower-v1 (Watchtower provisioning, Watchtower 1->2). Real PostgreSQL, real stores, real inventory proof.
// Gem balances are explicit fixtures. Not a native client acceptance.
public static class LocalBuildingItemComponentChecks
{
    private sealed class Clock:TimeProvider
    {public DateTimeOffset Current=DateTimeOffset.UtcNow;public override DateTimeOffset GetUtcNow()=>Current;}

    public static void Run(string baseline,string feature,VerifiedNativeProtocolInput input,RecoveredNativeRules recovered)
    {
        var checks=0;
        void Check(bool value,string why){if(!value)throw new InvalidDataException("FAILED: "+why);checks++;Console.WriteLine("PASS "+why);}
        if(LocalGameRules.Current is not {AllOrdinaryBuildings:true,AdmitItemCostRows:true})
            throw new InvalidDataException("ROK_LOCAL_GAME_RULES with buildings.admitItemCostRows required");
        var connection=Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION")!;
        var rules=recovered.CityUpgrades;

        // 1. Admission of the original item rows; Lost Kingdom, crystal, amber, gem and time-limit rows stay refused.
        var all=recovered.Input.Table("building_Building",schemaZero:true).ToArray();
        var itemRows=all.Where(LocalGameRules.IsItemCostUpgrade).ToArray();
        Check(itemRows.Length==87 && itemRows.All(r=>rules.AdmittedRows.Contains(r["ID"].GetInt32())),
            $"All {itemRows.Length} original item-cost upgrade rows admitted (Level 25 rows, Watchtower 8 L2-25, Castle 17 L2-25, Formation 46 L3-25)");
        Check(rules.Admits(1,25) && rules.Admits(17,2) && rules.Admits(8,2) && rules.Admits(46,3) && rules.Admits(14,25) && rules.Admits(2,25),
            "City Hall 25, Castle 2, Watchtower 2, Formation 3, Hospital 25, Farm 25 admitted");
        Check(!rules.Admits(43,2) && !rules.Admits(44,2) && !rules.Admits(47,2) && !rules.Admits(48,1),
            "Crystal (43/44) and Amber (47/48) Lost Kingdom rows stay refused");
        Check(all.Where(r=>r["LostLand"].GetInt64()!=0 || r["Crystal"].GetInt64()!=0 || r["Amber"].GetInt64()!=0 || r["Gem"].GetInt64()!=0 ||
                r["TimeLimit"].GetInt64()!=0 || r["NeedBagItem"].GetInt64()!=0).All(r=>!rules.AdmittedRows.Contains(r["ID"].GetInt32())),
            "No row with another special cost is admitted");
        var hall25=rules.Row(1,25);
        Check(hall25["ID"].GetInt32()==125 && hall25["ItemType1"].GetInt32()==110 && hall25["ItemCnt1"].GetInt64()==1 &&
              hall25["PreType1"].GetInt32()==6 && hall25["PreLevel1"].GetInt32()==24 && hall25["PreType2"].GetInt32()==19 && hall25["PreLevel2"].GetInt32()==24,
            "Original City Hall 25 row: Book 110 x1, Wall 24, Market 24");
        Check(recovered.Construction.CitySizes[25]==69 && recovered.Construction.CitySizes[24]==61,"City Hall 25 opens the Age 6 city size 69");

        // 2. Stores on the clone (same composition as the host).
        var root=Environment.GetEnvironmentVariable("ROK_LANDING_ROOT")!;
        var test=Environment.GetEnvironmentVariable("ROK_RETAINED_TEST_ROOT")!;
        var itemCatalog=Path.Combine(root,"data/native-hero-experience-catalog-20260927/tables.json");
        var heroCatalog=Path.Combine(root,"data/native-power-catalog-20260927/tables.json");
        var retained=VerifiedRestoredDocuments.Load(Path.Combine(test,"features/scout-exploration/20261002T094651681779Z-source/after-sql.json"));
        var ddl=Environment.GetEnvironmentVariable("ROK_TRAINING_COUNT_DDL");var expression=Environment.GetEnvironmentVariable("ROK_TRAINING_COUNT_EXPRESSION");
        var countHistory=ddl is not null && expression is not null?VerifiedNativeTrainingCountHistoryAdmission.FromCoordinatorPins(ddl,expression):null;
        NativeBuildingSpeedups Speedups()=>NativeBuildingSpeedups.FromConfiguration(Environment.GetEnvironmentVariable("ROK_RECOVERY_RULE_EXTENSIONS"),
            NativeItemDocumentCodec.FromRecoveredSchema(input,itemCatalog,retained),retained,itemCatalog,rules,recovered.Input,countHistory)
            ??throw new InvalidDataException("ROK_RECOVERY_RULE_EXTENSIONS with nativeBuildingSpeedups required");
        var speedups=Speedups();
        var techniques=NativeTechniqueResearch.FromConfiguration(Environment.GetEnvironmentVariable("ROK_RECOVERY_RULE_EXTENSIONS"),recovered.Input);
        using var power=NativePowerStore.FromRecoveredOriginalInputs(connection,heroCatalog,feature,recovered,techniques);
        var commanderRules=new LocalCommanderRules(recovered.Input,LocalGameRules.Current!.Commanders??throw new InvalidDataException("commanders section required"));
        power.Commanders=commanderRules;
        LocalCommanderStore.InitializeSchema(connection);
        power.Initialize(new[]{(1L,1L),(2L,2L)});
        using var commanders=new LocalCommanderStore(connection,commanderRules,speedups,NativeHeroDocumentCodec.FromRecoveredSchema(input,heroCatalog,retained),power);
        var clock=new Clock();
        var cities=new CityUpgradeStore(connection,rules,power.ObserveCityUpgrade,clock,speedups);
        using var constructions=new ConstructionStore(connection,recovered.Construction,power.ObserveConstruction,clock);
        using var hospitals=new HospitalUpgradeStore(connection,recovered.BaseConstruction with{AdmittedTypes=[14]},(_,_,_,_,_)=>{},clock);
        var pricing=new LocalSeckillPricing(recovered.Input.Table("autobuy_Building"));
        LocalShopRules.InstallForTest(null,pricing);
        LocalShopRules.InstallItemShopForTest(new LocalItemShopCatalog(recovered.Input));
        Check(LocalShopRules.SeckillBuildingUpgrades && LocalShopRules.ItemShop!.Find(110)!.UnitGems==2000 && LocalShopRules.ItemShop.Find(109)!.UnitGems==10 &&
              LocalShopRules.ItemShop.Find(145)!.UnitGems==10 && LocalShopRules.ItemShop.Find(60019)!.UnitGems==10,
            "Seckill on; shop_shop RealPrice 110=2000, 109=10, 145=10, 60019=10 gems (client ShopHandler.GetCurrentPrice)");

        using var db=new NpgsqlConnection(connection);db.Open();
        object? Sql(string sql,params object[] values){using var c=new NpgsqlCommand(sql,db);foreach(var v in values)c.Parameters.AddWithValue(v);return c.ExecuteScalar();}
        const long character=1;
        var account=(long)Sql("SELECT account_id FROM characters WHERE id=$1",character)!;
        long Res(string kind)=>(long)Sql("SELECT amount FROM resources WHERE character_id=$1 AND kind=$2",character,kind)!;
        long Item(int id)=>Sql("SELECT item_count FROM native_item_state WHERE character_id=$1 AND item_id=$2",character,id) as long? ?? 0;
        int Level(string id)=>(int)Sql("SELECT level FROM buildings WHERE character_id=$1 AND id=$2",character,id)!;
        string? Building(int type)=>Sql("SELECT id FROM buildings WHERE character_id=$1 AND kind=$2 AND coalesce(state,1)=1 ORDER BY level DESC,id LIMIT 1",
            character,type==1?"city_hall":type.ToString(System.Globalization.CultureInfo.InvariantCulture)) as string;
        string State()=>(string)Sql("""
            SELECT jsonb_build_object('res',(SELECT jsonb_agg(to_jsonb(r) ORDER BY kind) FROM resources r WHERE character_id=$1),
              'items',(SELECT jsonb_agg(to_jsonb(i) ORDER BY item_id) FROM native_item_state i WHERE character_id=$1),
              'cont',(SELECT count(*) FROM native_item_continuations WHERE character_id=$1),
              'jobs',(SELECT jsonb_agg(to_jsonb(j) ORDER BY id) FROM native_city_upgrade_v286_jobs j WHERE character_id=$1),
              'buildings',(SELECT jsonb_agg(to_jsonb(b) ORDER BY id) FROM buildings b WHERE character_id=$1))::text
            """,character)!;
        void VerifyInventory(NativeBuildingSpeedups store,string why){using var tx=db.BeginTransaction();store.Inventory.Verify(db,tx,account,character);tx.Commit();Check(true,why);}
        string Key()=>Guid.NewGuid().ToString("N");
        double Speed(){using var tx=db.BeginTransaction();var s=LocalBuffs.Current?.GetBuff(db,tx,character,LocalBuffTypes.BuildingSpeed)??0;tx.Commit();return s;}
        JsonElement ItemTerms(CityUpgradeJob job)=>JsonDocument.Parse(job.Terms).RootElement.GetProperty("itemCost");

        Check((int)Sql("SELECT level FROM buildings WHERE character_id=$1 AND kind='city_hall'",character)! ==24,"Fixture: City Hall 24");
        Check(Item(110)==1 && Item(109)==2 && Item(145)==2,"Fixture: marked test items 110x1, 109x2, 145x2");
        var castle=Building(17)??throw new InvalidDataException("Fixture castle (17) absent");
        Check(Level(castle)==1,"Fixture: Castle 17 at level 1");
        VerifyInventory(speedups,"Inventory proof of the fixture clone");

        // 3. Castle 1 -> 2 with 2x item 109: items, resources, job and building in one transaction.
        var row172=rules.Row(17,2);var food=Res("food");var wood=Res("wood");
        var a=cities.Begin(account,character,castle,false,false);
        Check(a is {Success:true,Job:{State:"upgrading"}},"Castle 1->2 starts with the owned items ("+a.Reason+")");
        var jobA=a.Job!;var termsA=ItemTerms(jobA);
        Check(Item(109)==0 && Res("food")==food-row172["Food"].GetInt64() && Res("wood")==wood-row172["Wood"].GetInt64(),
            "2x item 109 and the original resources are taken together");
        Check(termsA.GetProperty("itemId").GetInt32()==109 && termsA.GetProperty("required").GetInt64()==2 && termsA.GetProperty("consumed").GetInt64()==2 &&
              termsA.GetProperty("shortfall").GetInt64()==0 && termsA.GetProperty("gems").GetInt64()==0,"Job terms capture the item cost (109 x2, consumed 2)");
        Check((long)Sql("SELECT count(*) FROM native_item_continuations WHERE character_id=$1 AND command->>'Kind'=$2 AND operation_key=$3",
            character,CityUpgradeStore.BuildingItemKind,termsA.GetProperty("operationKey").GetString()!)! ==1,"Exactly one item continuation bound to the job");
        VerifyInventory(speedups,"Inventory proof accepts the item-cost upgrade");
        var cancel=cities.LocalCancelBuilding(account,character,castle,Key());
        Check(!cancel.Success && cancel.Reason=="upgrade-items-consumed" && Item(109)==0,"Cancel of an item-cost upgrade refused ("+cancel.Reason+")");
        clock.Current=DateTimeOffset.FromUnixTimeMilliseconds(jobA.Deadline);
        Check(cities.AdvanceDue()==1 && Level(castle)==2,"Castle completes at its original deadline (level 2)");
        VerifyInventory(speedups,"Inventory proof after completion");

        // 4. Castle 2 -> 3 needs 5x item 109, none owned: normal upgrade refused, nothing changes; wire code 121.
        var before=State();
        var b=cities.Begin(account,character,castle,false,false);
        Check(!b.Success && b.Reason=="insufficient-upgrade-items" && State()==before,"Missing items refuse the normal upgrade without any change");
        var protocol=new VersionedProtocolAdapter(input);
        var wire=new CityUpgradeWire(protocol,constructions,hospitals,cities);
        using(var actor=new PostgresNativeGameStore(connection,account,character,rules:NativeBasisRules.Load(baseline)))
        {
            var bytes=protocol.Frame("ApiUpgradeBuildingReq",new Dictionary<string,object?>{["Id"]=castle,["Seckill"]=false});
            Check(protocol.TryDecodeFrame(bytes,out var frame,out var used) && used==bytes.Length,"Client 205 frame roundtrip");
            var reply=wire.Reply(frame!,actor,out _);
            Check(protocol.TryDecodeFrame(reply,out var ack,out _) && ack!.ApiName=="ApiCommAck" && ack.Fields!["Code"] is 121 && State()==before,
                "Wire answers ApiCommAck GsItemCntLimit 121 (\"Du hast nicht genügend Gegenstände.\")");
        }

        // 5. Castle 2 -> 3 instant: the 5 missing items cost 5x10 gems on top of the original seckill price.
        Sql("UPDATE resources SET amount=10000000 WHERE character_id=$1 AND kind='gems'",character); // explicit fixture
        var row173=rules.Row(17,3);var gems=Res("gems");
        var expected173=5*10+pricing.BuildingInstant(row173["BuildingTime"].GetInt64(),new Dictionary<string,long>(),Speed());
        var c=cities.Begin(account,character,castle,true,false);
        Check(c is {Success:true,Job:{State:"completed"}} && Level(castle)==3 && Item(109)==0,"Instant Castle 2->3 without items completes ("+c.Reason+")");
        Check(gems-Res("gems")==expected173,$"Instant price = 5 x 10 gems + seckill price ({expected173}), paid {gems-Res("gems")}");
        var termsC=ItemTerms(c.Job!);
        Check(termsC.GetProperty("consumed").GetInt64()==0 && termsC.GetProperty("shortfall").GetInt64()==5 && termsC.GetProperty("gems").GetInt64()==50,
            "Instant terms: consumed 0, shortfall 5, item gems 50");
        VerifyInventory(speedups,"Inventory proof accepts an instant upgrade without item change");

        // 5b. Castle 3 -> 4 (8x item 109) instant with 3 owned (explicit test allocation): 3 consumed, 5 bought for 50 gems.
        var grant=commanders.GrantTestItems(account,character,"explicit-building-items-check-109",new Dictionary<int,long>{[109]=3});
        Check(grant.ItemEventId>0 && Item(109)==3,"Explicit test allocation 109 x3");
        var row174=rules.Row(17,4);gems=Res("gems");
        var expected174=5*10+pricing.BuildingInstant(row174["BuildingTime"].GetInt64(),new Dictionary<string,long>(),Speed());
        var p=cities.Begin(account,character,castle,true,false);
        var termsP=p.Job is null?default:ItemTerms(p.Job);
        Check(p is {Success:true,Job:{State:"completed"}} && Level(castle)==4 && Item(109)==0 && gems-Res("gems")==expected174 &&
              termsP.GetProperty("owned").GetInt64()==3 && termsP.GetProperty("consumed").GetInt64()==3 && termsP.GetProperty("shortfall").GetInt64()==5,
            $"Instant Castle 3->4 consumes the 3 owned items and pays 5 x 10 gems (total {expected174}, paid {gems-Res("gems")})");
        Check((long)Sql("SELECT count(*) FROM native_item_continuations WHERE character_id=$1 AND command->>'Kind'=$2",character,CityUpgradeStore.BuildingItemKind)! ==2,
            "Two building item continuations (Castle 2 and Castle 4), none for the item-less instant Castle 3");
        VerifyInventory(speedups,"Inventory proof accepts the partial instant item change");

        // 6. City Hall 24 -> 25 with the Book (110 x1).
        var hallId=Building(1)!;var powerBefore=power.Read(account,character).Total;
        food=Res("food");wood=Res("wood");var stone=Res("stone");
        var h=cities.Begin(account,character,hallId,false,false);
        Check(h is {Success:true,Job:{State:"upgrading",ToLevel:25}},"City Hall 24->25 starts with the Book ("+h.Reason+")");
        Check(Item(110)==0 && Res("food")==food-hall25["Food"].GetInt64() && Res("wood")==wood-hall25["Wood"].GetInt64() && Res("stone")==stone-hall25["Stone"].GetInt64(),
            "Book 110 and the original Hall 25 resources (82.25M food/wood, 36M stone) are taken");
        VerifyInventory(speedups,"Inventory proof accepts the City Hall 25 item cost");
        // Persistence: a new store pair (host restart) reads and validates the captured job and item proof.
        var restartedSpeedups=Speedups();
        using(var restarted=new CityUpgradeStore(connection,rules,power.ObserveCityUpgrade,clock,restartedSpeedups))
        {
            var delivered=restarted.Delivery(account,character,0,true).Jobs.Single(j=>j.Id==h.Job!.Id);
            Check(delivered.State=="upgrading" && ItemTerms(delivered).GetProperty("consumed").GetInt64()==1,"Restarted store delivers the running Hall 25 job with its item terms");
            VerifyInventory(restartedSpeedups,"Restarted inventory proof accepts the Hall 25 item change");
            clock.Current=DateTimeOffset.FromUnixTimeMilliseconds(delivered.Deadline);
            Check(restarted.AdvanceDue()==1,"Restarted store completes City Hall 25 at its original deadline");
        }
        Check((int)Sql("SELECT level FROM buildings WHERE character_id=$1 AND kind='city_hall'",character)! ==25,"City Hall is level 25");
        Check(power.Read(account,character).Total>powerBefore,"City Hall 25 power observed");
        VerifyInventory(speedups,"Inventory proof after City Hall 25");

        // 7. Quarry 24 -> 25 (original row 425: City Hall 25 and a Book; none left). Resources are explicit fixtures so
        // that only the item is missing: normal refused with nothing changed, instant pays 2000 gems for the Book.
        foreach(var kind in new[]{"food","wood","stone","gold"})Sql("UPDATE resources SET amount=100000000 WHERE character_id=$1 AND kind=$2",character,kind);
        Sql("UPDATE resources SET amount=100000000 WHERE character_id=$1 AND kind='gems'",character);
        var quarry=Building(4)!;
        Check(Level(quarry)==24,"Fixture: Quarry at level 24");
        before=State();
        var m=cities.Begin(account,character,quarry,false,false);
        Check(!m.Success && m.Reason=="insufficient-upgrade-items" && State()==before,"Quarry 25 without a Book refused, nothing changed");
        var row425=rules.Row(4,25);gems=Res("gems");
        var expectedQuarry=2000+pricing.BuildingInstant(row425["BuildingTime"].GetInt64(),new Dictionary<string,long>(),Speed());
        var mi=cities.Begin(account,character,quarry,true,false);
        Check(mi is {Success:true,Job:{State:"completed"}} && Level(quarry)==25 && gems-Res("gems")==expectedQuarry,
            $"Instant Quarry 25 pays the missing Book with 2000 gems (total {expectedQuarry}, paid {gems-Res("gems")})");
        VerifyInventory(speedups,"Inventory proof after the instant Quarry 25");

        // 8. local-guard-tower-v1: the Watchtower (type 8) exists from the start; a missing one is provisioned at
        // level 1 (fixed id, 0/0) with the observed peak, idempotently; then its item-cost row 1->2 (145 x2).
        Check(rules.Row(8,1) is var tower1 && tower1["ID"].GetInt32()==801 && tower1["Width"].GetInt32()==0 && tower1["Length"].GetInt32()==0 &&
              tower1["PreType1"].GetInt32()==0 && rules.Row(8,2)["ItemType1"].GetInt32()==145 && rules.Row(8,2)["ItemCnt1"].GetInt64()==2,
            "Original Watchtower rows: 801 footprint 0 without prerequisite, 802 costs item 145 x2");
        using var guardTower=new LocalGuardTower(power,connection);
        const long other=2;
        var otherAccount=(long)Sql("SELECT account_id FROM characters WHERE id=$1",other)!;
        long Towers(long who)=>(long)Sql("SELECT count(*) FROM buildings WHERE character_id=$1 AND kind='8'",who)!;
        Check(Towers(other)==0,"Character 2 (parent state) has no Watchtower");
        var otherPower=power.Read(otherAccount,other).Total;
        Check(guardTower.Ensure(otherAccount,other) && Towers(other)==1 &&
              (int)Sql("SELECT level FROM buildings WHERE character_id=$1 AND id=$2 AND kind='8' AND x=0 AND y=0 AND state=1",other,LocalGuardTower.Id)! ==1,
            "Missing Watchtower provisioned at level 1 (local-guard-tower, 0/0, completed)");
        Check(power.Read(otherAccount,other) is {Total:var towerPower,Peak:var towerPeak} && towerPower==otherPower+tower1["Power"].GetInt64() && towerPeak>=towerPower,
            "Power includes the Watchtower (row 801 Power 5) and the observed peak is kept current");
        var otherState=(string)Sql("SELECT jsonb_agg(to_jsonb(b) ORDER BY id)::text FROM buildings b WHERE character_id=$1",other)!;
        Check(!guardTower.Ensure(otherAccount,other) && (string)Sql("SELECT jsonb_agg(to_jsonb(b) ORDER BY id)::text FROM buildings b WHERE character_id=$1",other)! ==otherState,
            "Second provisioning is a no-op (idempotent login)");
        guardTower.Ensure(account,character); // fixture with -FixtureUpgradeItems already holds it (no-op), plain hall25 gets it here
        var tower=Building(8)??throw new InvalidDataException("Watchtower absent");
        Check(Towers(character)==1 && Level(tower)==1,"Character 1 owns exactly one Watchtower at level 1");
        Check(!guardTower.Ensure(account,character),"Existing Watchtower is never duplicated");
        Check(Item(145)==2,"Fixture: marked test items 145 x2 for Watchtower 1->2");
        var t=cities.Begin(account,character,tower,false,false);
        Check(t is {Success:true,Job:{State:"upgrading",ToLevel:2}} && Item(145)==0 && ItemTerms(t.Job!).GetProperty("consumed").GetInt64()==2,
            "Watchtower 1->2 starts with 2x item 145 ("+t.Reason+")");
        clock.Current=DateTimeOffset.FromUnixTimeMilliseconds(t.Job!.Deadline);
        Check(cities.AdvanceDue()==1 && Level(tower)==2,"Watchtower completes at its original deadline (level 2)");
        before=State();
        var t3=cities.Begin(account,character,tower,false,false);
        Check(!t3.Success && t3.Reason=="insufficient-upgrade-items" && State()==before,"Watchtower 2->3 (145 x5) without items refused, nothing changed");
        VerifyInventory(speedups,"Inventory proof after the Watchtower upgrade");

        // 9. Formation 46 (fixture -FixtureUpgradeItems): level 2 -> 3 with 10x item 60019 (row 4603, City Hall 21).
        if(Building(46) is { } formation)
        {
            var row463=rules.Row(46,3);
            Check(row463["ID"].GetInt32()==4603 && row463["ItemType1"].GetInt32()==60019 && row463["ItemCnt1"].GetInt64()==10 && Level(formation)==2 && Item(60019)==10,
                "Fixture: Formation 46 at level 2 and marked test items 60019 x10 (row 4603)");
            var f=cities.Begin(account,character,formation,false,false);
            Check(f is {Success:true,Job:{State:"upgrading",ToLevel:3}} && Item(60019)==0,"Formation 2->3 starts with 10x item 60019 ("+f.Reason+")");
            clock.Current=DateTimeOffset.FromUnixTimeMilliseconds(f.Job!.Deadline);
            Check(cities.AdvanceDue()==1 && Level(formation)==3,"Formation completes at its original deadline (level 3)");
            VerifyInventory(speedups,"Inventory proof after the Formation upgrade");
        }
        else Console.WriteLine("SKIP Formation 2->3: clone without -FixtureUpgradeItems");
        cities.Dispose();
        Console.WriteLine($"LOCAL_BUILDING_ITEM_CHECKS checks={checks} failures=0 nativeClientAccepted=false");
    }
}
