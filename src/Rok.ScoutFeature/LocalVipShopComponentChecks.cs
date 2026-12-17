using System.Text.Json;
using Npgsql;
using Rok.CityUpgradeV286;
using Rok.Inventory;
using Rok.Persistence;
using Rok.PowerV131;
using Rok.ProtocolInputs;

// Component checks for local-item-shop-v1 and local-vip-shop-v1 on a disposable
// native-feature clone. Balances and VIP points set below are explicit test
// fixtures, never gameplay rewards. Not a native client acceptance.
public static class LocalVipShopComponentChecks
{
    private sealed class Clock:TimeProvider
    {public DateTimeOffset Current=DateTimeOffset.UtcNow;public override DateTimeOffset GetUtcNow()=>Current;}
    public static void Run(string baseline,string feature,VerifiedNativeProtocolInput input,RecoveredNativeRules recovered)
    {
        var checks=0;var passed=new List<string>();var skipped=new List<string>();
        void Check(bool value,string why){if(!value)throw new InvalidDataException("FAILED: "+why);checks++;passed.Add(why);}
        void Throws<T>(Action action,string why) where T:Exception
        {try{action();}catch(T){Check(true,why);return;}throw new InvalidDataException("FAILED (no exception): "+why);}
        var connection=Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION")!;
        var rulesPath=Environment.GetEnvironmentVariable("ROK_LOCAL_GAME_RULES")??throw new InvalidDataException("ROK_LOCAL_GAME_RULES required");
        var shopRules=LocalShopRules.Load(rulesPath)??throw new InvalidDataException("Local shop rules required");
        Check(shopRules.ItemShopPolicy is {ExtList:true,PurchaseAllRows:true} && shopRules.VipShopSection is not null && shopRules.Vip is not null,
            "Config enables local-item-shop-v1 and local-vip-shop-v1");
        var protocol=new VersionedProtocolAdapter(input);
        Dictionary<string,object?> Decode(byte[] bytes,string api)
        {
            Check(protocol.TryDecodeFrame(bytes,out var frame,out var used) && used==bytes.Length && frame!.ApiName==api,"Original "+api+" roundtrip");
            return frame!.Fields!.ToDictionary(p=>p.Key,p=>p.Value);
        }
        List<(string? Api,Dictionary<string,object?> Fields)> Frames(byte[] bytes)
        {
            var list=new List<(string?,Dictionary<string,object?>)>();var at=0;
            while(at<bytes.Length){Check(protocol.TryDecodeFrame(bytes.AsSpan(at),out var f,out var used),"Reply frame decodes");list.Add((f!.ApiName,f.Fields!.ToDictionary(p=>p.Key,p=>p.Value)));at+=used;}
            return list;
        }
        List<Dictionary<string,object?>> Many(object? value)=>((System.Collections.IEnumerable)value!).Cast<object?>().Select(x=>(Dictionary<string,object?>)x!).ToList();
        VersionedProtocolAdapter.GatewayFrame Request(string api,Dictionary<string,object?> fields)
        {
            var bytes=protocol.Frame(api,fields);
            Check(protocol.TryDecodeFrame(bytes,out var frame,out var used) && used==bytes.Length,"Original "+api+" request roundtrip");
            return frame!;
        }

        // ---- S1: original shop list and catalogue ----
        var itemShop=new LocalItemShopCatalog(recovered.Input);
        LocalShopRules.InstallItemShopForTest(itemShop);
        Check(itemShop.ExtList.Count==138 && itemShop.ExtList.Count(r=>r["Schema"] is 0)==69 && itemShop.ExtList.Count(r=>r["Schema"] is 9)==69,
            "ApiShopExtListAck carries all 138 shop_shop rows (69 Schema 0, 69 Schema 9)");
        Check(itemShop.ExtList.Select(r=>(int)r["ShopPage"]!).Distinct().Order().SequenceEqual(new[]{1,2,3,4}),"Shop pages 1-4");
        Check(itemShop.Quotes.Count==69 && itemShop.Find(44)!.UnitGems==1500 && itemShop.Find(60019)!.UnitGems==10 && itemShop.Find(152)!.UnitGems==10,
            "Every Schema-0 row has a RealPrice quote (teleport 1500, formation 10, VIP point item 10)");
        var vipShopWireProbe=new LocalVipShopWire(protocol,null!,null!);
        var ext=Decode(vipShopWireProbe.ShopExtList(),"ApiShopExtListAck");
        var extRows=Many(ext["List"]);
        Check(extRows.Count==138 && extRows.Any(r=>r["ItemId"] is 44 && r["RealPrice"] is 1500L && r["ShopPage"] is 1 && r["InShop"] is true && r["Discount"] is "100%"),
            "Encoded ShopExt rows keep ItemId/InShop/ShopPage/prices/Discount");

        // ---- Database fixture ----
        using var db=new NpgsqlConnection(connection);db.Open();
        object? Sql(string sql,params object[] values){using var c=new NpgsqlCommand(sql,db);foreach(var v in values)c.Parameters.AddWithValue(v);return c.ExecuteScalar();}
        var character=(long)Sql("SELECT id FROM characters ORDER BY id LIMIT 1")!;
        var account=(long)Sql("SELECT account_id FROM characters WHERE id=$1",character)!;
        long Res(string kind)=>(long)Sql("SELECT amount FROM resources WHERE character_id=$1 AND kind=$2",character,kind)!;
        void SetRes(string kind,long value)=>Sql("UPDATE resources SET amount=$3 WHERE character_id=$1 AND kind=$2",character,kind,value);
        long Item(int id)=>Sql("SELECT item_count FROM native_item_state WHERE character_id=$1 AND item_id=$2",character,id) as long? ?? 0;
        string Snapshot()=>(string)Sql("""
            SELECT jsonb_build_object(
              'resources',(SELECT jsonb_agg(to_jsonb(t) ORDER BY kind) FROM resources t WHERE character_id=$1),
              'items',(SELECT jsonb_agg(to_jsonb(t) ORDER BY item_id) FROM native_item_state t WHERE character_id=$1),
              'vip',(SELECT jsonb_agg(to_jsonb(t)) FROM local_vip_v1_state t WHERE character_id=$1),
              'shop',(SELECT jsonb_agg(to_jsonb(t)) FROM local_vip_shop_v1_state t WHERE character_id=$1),
              'events',(SELECT count(*) FROM local_vip_shop_v1_events WHERE character_id=$1),
              'actions',(SELECT count(*) FROM actions WHERE character_id=$1))::text
            """,character)!;
        var root=Environment.GetEnvironmentVariable("ROK_LANDING_ROOT")!;
        var test=Environment.GetEnvironmentVariable("ROK_RETAINED_TEST_ROOT")!;
        var itemCatalog=Path.Combine(root,"data/native-hero-experience-catalog-20260927/tables.json");
        var heroCatalog=Path.Combine(root,"data/native-power-catalog-20260927/tables.json");
        var retained=VerifiedRestoredDocuments.Load(Path.Combine(test,"features/scout-exploration/20261002T094651681779Z-source/after-sql.json"));
        var ddl=Environment.GetEnvironmentVariable("ROK_TRAINING_COUNT_DDL");var expression=Environment.GetEnvironmentVariable("ROK_TRAINING_COUNT_EXPRESSION");
        var countHistory=ddl is not null && expression is not null?VerifiedNativeTrainingCountHistoryAdmission.FromCoordinatorPins(ddl,expression):null;
        var extensions=Environment.GetEnvironmentVariable("ROK_RECOVERY_RULE_EXTENSIONS")??throw new InvalidDataException("ROK_RECOVERY_RULE_EXTENSIONS (item inventory) required");
        var speedups=NativeBuildingSpeedups.FromConfiguration(extensions,NativeItemDocumentCodec.FromRecoveredSchema(input,itemCatalog,retained),
            retained,itemCatalog,recovered.CityUpgrades,recovered.Input,countHistory)??throw new InvalidDataException("nativeBuildingSpeedups required");
        using(var tx=db.BeginTransaction()){speedups.Inventory.Initialize(db,tx);CityUpgradeStore.EnsureVipTables(db,tx);CityUpgradeStore.EnsureVipShopTables(db,tx);tx.Commit();}
        void VerifyInventory(){using var tx=db.BeginTransaction();speedups.Inventory.Verify(db,tx,account,character);tx.Commit();}
        using var power=NativePowerStore.FromRecoveredOriginalInputs(connection,heroCatalog,feature,recovered);
        power.Initialize(new[]{(1L,1L),(2L,2L)});
        var clock=new Clock();
        using var cities=new CityUpgradeStore(connection,recovered.CityUpgrades,power.ObserveCityUpgrade,clock,speedups);
        string Key()=>Guid.NewGuid().ToString("N");
        using var actor=new PostgresNativeGameStore(connection,account,character,rules:NativeBasisRules.Load(baseline));

        // ---- S1: purchases of formerly unadmitted shop rows through API 101 ----
        SetRes("gems",100_000);
        var teleports=Item(44);var before=Snapshot();
        Check(cities.BuyItem(account,character,999_999,1,Key()).Reason=="unadmitted-shop-item" && Snapshot()==before,"Unknown shop id refused unchanged");
        var buy=cities.BuyItem(account,character,44,2,Key());
        Check(buy.Success && Res("gems")==97_000 && Item(44)==teleports+2,"ITM_TELEPORT_1 x2 bought for 2 x 1500 gems");
        Check(((string)Sql("SELECT command->'Terms'->'Quote'->>'Revision' FROM native_item_continuations WHERE character_id=$1 ORDER BY revision DESC LIMIT 1",character)!)==LocalItemShopCatalog.Revision,
            "Receipt quote revision local-item-shop-v1");
        var speed=Item(34);
        Check(cities.BuyItem(account,character,34,1,Key()).Success && Item(34)==speed+1 &&
            (string)Sql("SELECT command->'Terms'->'Quote'->>'Revision' FROM native_item_continuations WHERE character_id=$1 ORDER BY revision DESC LIMIT 1",character)!!=LocalItemShopCatalog.Revision,
            "Sourced speedup family keeps its own older quote");
        Check(cities.BuyItem(account,character,60019,3,Key()).Success && cities.BuyItem(account,character,152,5,Key()).Success,"Formation and VIP point shop rows purchasable");
        SetRes("gems",10);before=Snapshot();
        Check(cities.BuyItem(account,character,52,1,Key()).Reason=="insufficient-gems" && Snapshot()==before,"Too few gems refused unchanged");
        VerifyInventory();Check(true,"Inventory proof accepts local-item-shop-v1 receipts");

        // ---- V1: VIP rules, chest, premium packages, boni ----
        var vipRules=new LocalVipRules(recovered.Input.Table("vip_VIP"),recovered.Input.Table("vip_VIP_point"),recovered.Input.Table("items_items"),true,true);
        var vipShop=LocalVipShopRules.FromSection(shopRules.VipShopSection!.Value,vipRules,recovered.Input.Table("vip_VIP"),recovered.Input.Table("rewards_Rewards"),
            recovered.Input.Table("buffcount_BuffCount"),recovered.Input.Table("items_items").Select(r=>r["ID"].GetInt32()).ToHashSet());
        var catalog=new LocalFakePaymentCatalog(shopRules.FakePayment!,recovered.Input,vipShop.PremiumPackageIds);
        LocalShopRules.InstallForTest(catalog,null,vipRules);
        LocalVipShopRules.Install(vipShop);
        Check(cities.VipShopEnabled && vipShop.Slots.Count==13 && vipShop.Pool.Count==10 && vipShop.Wheel.Count==8,"VIP shop rules loaded from config");
        Check(vipShop.FreeChestFor(0).Select(r=>(r.Type,r.SubType,r.Value)).SequenceEqual(new[]{(2,129,1L),(2,1,1L),(2,7,1L)}),"VIP 0 chest = rewards_Rewards 9001 (Hero XP 2, Food 1, Wood 1)");
        Check(vipShop.FreeChestFor(9_000_000).Length==8 && vipShop.BlackMarketUnlocked(9_000_000) && !vipShop.BlackMarketUnlocked(6_000_000),"VIP 20 chest 9021, BlackMarketUnlock only at VIP 20");
        Check(vipShop.PremiumPackageIds[0]==9000000 && vipShop.PremiumPackageIds[20]==9000030 && vipShop.PremiumPackageIds.Count==21,"Premium package per level from vip_VIP.PackageID");
        var a=vipShop.Offers(character,0);var b=vipShop.Offers(character,0);
        Check(a.Count==6 && a.SequenceEqual(b) && a.Select(o=>o.Id).Distinct().Count()==6,"Black market draw: 6 distinct offers, deterministic per window");
        Check(vipShop.SpinAt(0).Id==1 && vipShop.SpinAt(2999).Id==1 && vipShop.SpinAt(3000).Id==2 && vipShop.SpinAt(9999).Id==8,"Wheel weight bands (3000/2500/.../50)");
        Throws<ArgumentOutOfRangeException>(()=>vipShop.SpinAt(10_000),"Roll outside the weight total refused");
        Check(vipShop.BuffEntriesFor(1199).Count==0 && vipShop.BuffEntriesFor(1200).Single().BuffType==LocalBuffTypes.BuildingSpeed &&
              Math.Abs(vipShop.BuffEntriesFor(3500).Single(e=>e.BuffType==LocalBuffTypes.TrainingSpeed).Value-0.05)<1e-12 &&
              Math.Abs(vipShop.BuffEntriesFor(9_000_000).Single(e=>e.BuffType==LocalBuffTypes.ResearchSpeed).Value-0.2)<1e-12,
            "VIP boni from vip_VIP: VIP3 building 5%, VIP4 training 5%, VIP20 research 20%");
        Check(vipShop.BuffEntriesFor(1200).All(e=>e.Source=="vip" && e.Op==2),"VIP entries carry source vip and the original buffcount Op");

        // The disposable clone retains legitimate play history. Use a fresh
        // component-only UTC window; never delete receipts or reset claim flags.
        var latestShopMs=(long)Sql("""
            SELECT greatest(
              coalesce((SELECT max(created_ms) FROM local_vip_shop_v1_events WHERE character_id=$1),0),
              coalesce((SELECT greatest(last_free_chest_ms,last_free_roulette_ms) FROM local_vip_shop_v1_state WHERE character_id=$1),0))
            """,character)!;
        clock.Current=DateTimeOffset.FromUnixTimeMilliseconds(Math.Max(clock.Current.ToUnixTimeMilliseconds(),
            checked((latestShopMs/86_400_000+1)*86_400_000)));
        var retainedShop=cities.VipShopSnapshot(account,character).Shop;
        var initialSpecialPoints=retainedShop.SpecialPoints;var initialNormalSpent=retainedShop.NormalSpent;
        if((long)Sql("SELECT count(*) FROM local_vip_v1_state WHERE character_id=$1",character)! == 0)
            Check(cities.ClaimFreeVipChest(account,character,Key()).Reason=="vip-login-required","Chest needs a VIP login state");
        else skipped.Add("Missing-login denial: retained character already has legitimate VIP state; no state erased to create this fixture");
        var login=cities.VipLogin(account,character);
        Sql("UPDATE local_vip_v1_state SET vip_points=0 WHERE character_id=$1",character); // explicit fixture
        var chestItems=new[]{129,1,7}.ToDictionary(i=>i,Item);
        var chest=cities.ClaimFreeVipChest(account,character,Key());
        Check(chest.Success && chest.ItemEventId>0 && chestItems.All(p=>Item(p.Key)==p.Value+1) && chest.Shop!.LastFreeChestMs==clock.Current.ToUnixTimeMilliseconds(),
            "Free VIP chest delivered (VIP 0: items 129, 1, 7)");
        before=Snapshot();
        Check(cities.ClaimFreeVipChest(account,character,Key()).Reason=="vip-chest-already-claimed" && Snapshot()==before,"One chest per UTC day, refusal unchanged");
        var vipWire=new LocalVipWire(protocol,cities);
        var shopWire=new LocalVipShopWire(protocol,cities,vipWire);
        var chestRequest=Request("ApiVipGiftGetReq",new());
        void ChestAck(byte[] bytes,int code,string why)
        {
            var frames=Frames(bytes);
            Check(frames.Last().Api=="ApiCommAck" && frames.Last().Fields["Api"] is 8601 &&
                Convert.ToInt32(frames.Last().Fields["Code"])==code && frames.Count(f=>f.Api=="ApiCommAck")==1,why);
        }
        before=Snapshot();
        var unavailableChest=shopWire.Execute(chestRequest,actor,Key(),false);
        Check(unavailableChest.Result is null && unavailableChest.Before is null && unavailableChest.After is null && Snapshot()==before,
            "Undeliverable VIP chest refuses without mutation");
        ChestAck(unavailableChest.Denial!,8,"Undeliverable VIP chest resolves Original callback with CommAck 8601 failure");
        var repeatedChest=shopWire.Execute(chestRequest,actor,Key(),true);
        Check(repeatedChest.Result!.Reason=="vip-chest-already-claimed" && repeatedChest.Before is null && repeatedChest.After is null && Snapshot()==before,
            "Already-claimed VIP chest refuses without duplicate delivery");
        Check(Frames(repeatedChest.Denial!).Any(f=>f.Api=="ApiVipNtf"),"Repeated chest retains unchanged VIP state before failure acknowledgement");
        ChestAck(repeatedChest.Denial!,8,"Already-claimed VIP chest resolves Original callback with CommAck 8601 failure");
        var ntf=Decode(vipWire.Notification(login with{Points=0},clock.Current.ToUnixTimeMilliseconds(),chest.Shop),"ApiVipNtf");
        Check(ntf["LastFreeGiftGetTime"] is long t && t==chest.Shop.LastFreeChestMs && ntf["ExtraAvailable"] is false,"ApiVipNtf carries the chest time; no SVIP below VIP 20");
        clock.Current=clock.Current.AddDays(1);
        var nextChestItems=new[]{129,1,7}.ToDictionary(i=>i,Item);
        var nextChest=shopWire.Execute(chestRequest,actor,Key(),true);
        Check(nextChest.Denial is null && nextChest.Result!.Success && nextChest.Result.ItemEventId>0 &&
            nextChestItems.All(p=>Item(p.Key)==p.Value+1),"Next UTC day: wire chest delivers each configured item once");
        Check(Frames(nextChest.After!).Any(f=>f.Api=="ApiVipNtf"),"Chest state precedes acknowledgement after committed item delivery");
        ChestAck(nextChest.After!,1,"Successful VIP chest resolves Original callback with final CommAck 8601 success");
        VerifyInventory();Check(true,"Inventory proof accepts chest deliveries");

        // Premium package via fake payment needs the VIP level.
        var vipList=Decode(protocol.Frame("ApiVipIapAck",cities.VipIapList(account,character)),"ApiVipIapAck");
        var premiumRows=Many(vipList["List"]);
        long PremiumBought(int id)=>(long)Sql("SELECT count(*) FROM local_fake_payment_v1_purchases WHERE character_id=$1 AND package_id=$2",character,id)!;
        var premiumBefore=vipShop.PremiumPackageIds.Values.ToDictionary(id=>id,PremiumBought);
        Check(premiumRows.Count==21 && premiumRows.Select(p=>Convert.ToInt32(p["PackageId"])).Order().SequenceEqual(vipShop.PremiumPackageIds.Values.Order()),
            "ApiVipIapAck lists every configured premium package exactly once");
        Check(premiumRows.All(p=>Convert.ToInt64(p["BuyCount"])==premiumBefore[Convert.ToInt32(p["PackageId"])]),
            "Premium package BuyCount matches retained purchase receipts");
        Check(cities.GrantIapPackage(account,character,2137,9000005,Key()).Reason=="vip-level-too-low","VIP 5 package refused at VIP 0");
        Sql("UPDATE local_vip_v1_state SET vip_points=6000 WHERE character_id=$1",character);
        if(premiumBefore[9000005]==0){
            var premium=cities.GrantIapPackage(account,character,2137,9000005,Key());
            Check(premium.Success && premium.ItemEventId>0 && PremiumBought(9000005)==premiumBefore[9000005]+1,
                "Unclaimed VIP 5 premium package delivers once at VIP 5");
        }else skipped.Add("VIP 5 positive purchase: retained one-time package already bought; receipt not erased");
        Check(cities.GrantIapPackage(account,character,2137,9000005,Key()).Reason=="package-sold-out","Premium package once (Limited 1, never resets)");
        var premiumAfter=Many(Decode(protocol.Frame("ApiVipIapAck",cities.VipIapList(account,character)),"ApiVipIapAck")["List"]);
        Check(premiumAfter.All(p=>Convert.ToInt64(p["BuyCount"])==premiumBefore[Convert.ToInt32(p["PackageId"])]+
              (Convert.ToInt32(p["PackageId"])==9000005 && premiumBefore[9000005]==0?1:0)),
            "Only the newly bought premium package increments BuyCount; retained purchases remain unchanged");

        // Boni through LocalBuffs: the central view used by build/research/training.
        var technique=NativeTechniqueResearch.FromConfiguration(extensions,recovered.Input);
        var buffResult="not-run: research technique rules unavailable";
        if(technique?.Techniques is not null)
        {
            LocalBuffs.Install(db,null);
            var buffs=new LocalBuffs(technique.Techniques,NativeTechniqueResearch.BuffOperations(recovered.Input),connection);
            LocalBuffs.Configure(buffs);
            Sql("UPDATE local_vip_v1_state SET vip_points=1199 WHERE character_id=$1",character);
            LocalVipShopRules.Install(null);
            var techBuild=buffs.GetBuff(character,LocalBuffTypes.BuildingSpeed);
            LocalVipShopRules.Install(vipShop);
            Check(Math.Abs(buffs.GetBuff(character,LocalBuffTypes.BuildingSpeed)-techBuild)<1e-12,"VIP 2: no building bonus");
            Sql("UPDATE local_vip_v1_state SET vip_points=3500 WHERE character_id=$1",character);
            Check(Math.Abs(buffs.GetBuff(character,LocalBuffTypes.BuildingSpeed)-techBuild-0.05)<1e-12 &&
                  Math.Abs(buffs.GetBuff(character,LocalBuffTypes.TrainingSpeed)-buffs.Entries(db,null,character).Where(e=>e.Source=="technique" && e.BuffType==LocalBuffTypes.TrainingSpeed).Sum(e=>e.Value)-0.05)<1e-12 &&
                  Math.Abs(buffs.GetBuff(character,LocalBuffTypes.ResearchSpeed)-buffs.Entries(db,null,character).Where(e=>e.Source=="technique" && e.BuffType==LocalBuffTypes.ResearchSpeed).Sum(e=>e.Value)-0.05)<1e-12,
                "VIP 4 adds 5% building, training and research speed to LocalBuffs");
            // A normal building upgrade captures the summed bonus in its terms.
            foreach(var kind in new[]{"food","wood","stone","gold"})SetRes(kind,50_000_000);
            var ids=new List<string>();
            using(var c=new NpgsqlCommand("SELECT id FROM buildings WHERE character_id=$1 AND coalesce(state,1)=1 AND native_schema=0 ORDER BY id",db))
            {c.Parameters.AddWithValue(character);using var r=c.ExecuteReader();while(r.Read())ids.Add(r.GetString(0));}
            CityUpgradeResult? started=null;
            foreach(var id in ids){var s=cities.Begin(account,character,id,false,false);if(s.Success){started=s;break;}}
            if(started?.Job is {} job)
            {
                var terms=JsonDocument.Parse((string)Sql("SELECT terms::text FROM native_city_upgrade_v286_jobs WHERE id=$1",job.Id)!).RootElement;
                var row=recovered.CityUpgrades.Row(job.Type,job.ToLevel);var baseMs=checked(row["BuildingTime"].GetInt64()*1000);
                Check(job.Duration==LocalBuffs.ApplyRounded(baseMs,techBuild+0.05) && terms.TryGetProperty("localBuff",out var lb) &&
                      Math.Abs(lb.GetProperty("value").GetDouble()-(techBuild+0.05))<1e-12,"Building upgrade time uses technique + VIP bonus (captured in terms)");
                buffResult="passed";
            }
            else buffResult="building upgrade not startable on this clone; LocalBuffs sums checked";
            LocalBuffs.Configure(null);
        }

        // ---- V2: VIP shop ----
        SetRes("gems",1_000);
        var detail=Decode(protocol.Frame("ApiVipShopDetailAck",cities.VipShopDetail(account,character)),"ApiVipShopDetailAck");
        var slots=Many(detail["Items"]);
        Check(slots.Count==13 && slots.First()["Amount"] is 10 && slots.First()["PriceType"] is 5 && Many(new[]{detail["Refresh"]}).Single()["Next"] is long next &&
              next==LocalVipShopRules.PeriodEnd(86400,clock.Current.ToUnixTimeMilliseconds()),"ApiVipShopDetailAck: 13 slots, stock 10, gem price type, next UTC refresh");
        var s36=Item(36);
        var bought=cities.BuyVipShopSlot(account,character,1,2,36,3,Key());
        Check(bought.Success && Res("gems")==1_000-180 && Item(36)==s36+3,"VIP shop slot 1: 3 x 60-min speedup for 180 gems");
        Check(Many(cities.VipShopDetail(account,character)["Items"]).First()["Amount"] is 7,"Remaining stock 7");
        before=Snapshot();
        Check(cities.BuyVipShopSlot(account,character,6,2,16,1,Key()).Reason=="vip-level-too-low" && Snapshot()==before,"VIP 5 slot refused at VIP 4");
        Check(cities.BuyVipShopSlot(account,character,1,2,37,1,Key()).Reason=="vip-shop-slot-differs","Slot content must match");
        Check(cities.BuyVipShopSlot(account,character,1,2,36,8,Key()).Reason=="vip-shop-sold-out" && Snapshot()==before,"Beyond stock refused unchanged");
        SetRes("gems",59);before=Snapshot();
        Check(cities.BuyVipShopSlot(account,character,1,2,36,1,Key()).Reason=="insufficient-gems" && Snapshot()==before,"Too few gems refused unchanged");
        SetRes("gems",10_000);
        Check(shopWire.Handles(8603) && shopWire.Handles(8605) && shopWire.Handles(8613) && shopWire.Handles(107) && !shopWire.Handles(8602),"Wire owns 107 and 8601-8613 requests");
        var wireBuy=shopWire.Execute(Request("ApiVipShopBuyReq",new(){["SlotId"]=1,["Type"]=2,["SubType"]=36,["Amount"]=7}),actor,Key(),true);
        Check(wireBuy.Denial is null && wireBuy.Result!.ItemEventId>0 && Frames(wireBuy.Before!).Single().Api=="ApiResourceNtf" &&
              Frames(wireBuy.After!).Single() is var ack && ack.Api=="ApiCommAck" && ack.Fields["Api"] is 8605,"Wire buy: gem balance, then CommAck 8605");
        var denied=shopWire.Execute(Request("ApiVipShopBuyReq",new(){["SlotId"]=1,["Type"]=2,["SubType"]=36,["Amount"]=1}),actor,Key(),true);
        Check(denied.Denial is not null && Frames(denied.Denial).Single().Api=="ApiCommAck","Sold-out slot answers a failure CommAck");
        clock.Current=clock.Current.AddDays(1);
        Check(Many(cities.VipShopDetail(account,character)["Items"]).First()["Amount"] is 10,"Next UTC window restores stock");

        // ---- V3/V4: SVIP black market and wheel ----
        Check(cities.BuyBlackMarketOffer(account,character,a[0].Id,1,Key()).Reason=="black-market-locked","Black market locked below VIP 20");
        Check(Many(cities.BlackMarketDetail(account,character)["Items"]).Count==0,"Locked market lists nothing");
        Check(cities.RollVipRoulette(account,character,1,true,Key()).Reason=="roulette-locked","Wheel locked below VIP 20");
        var svipPoints=checked(9050000+initialNormalSpent);
        Sql("UPDATE local_vip_v1_state SET vip_points=$2 WHERE character_id=$1",character,svipPoints); // VIP 20 + 50,000 available NormalPoint
        var vipState=cities.VipLogin(account,character);var snap=cities.VipShopSnapshot(account,character);
        ntf=Decode(vipWire.Notification(vipState,clock.Current.ToUnixTimeMilliseconds(),snap.Shop),"ApiVipNtf");
        Check(ntf["VipLevel"] is 20 && ntf["ExtraAvailable"] is true && ntf["BlackMarketOpen"] is true && ntf["NormalPoint"] is 50000L && ntf["FreeRouletteChance"] is true,
            "VIP 20 ApiVipNtf: SVIP on, market open, NormalPoint 50000, free spin");
        var info=Decode(protocol.Frame("ApiVipRouletteInfoAck",cities.RouletteInfo(account,character)),"ApiVipRouletteInfoAck");
        Check(info["FreeClaimed"] is false && Many(info["Slots"]).Count==8 && info["Price"] is 2000L,"ApiVipRouletteInfoAck: 8 slots, price 2000, free spin open");
        var rolls=new Queue<long>(new long[]{9999,0,3000,5000,7000,8000,9000,9500,9800,9900,9990});
        var free=cities.RollVipRoulette(account,character,0,true,Key(),()=>rolls.Dequeue());
        Check(free.Success && free.Terms!.Roulette.SequenceEqual(new[]{8}) && free.Shop!.SpecialPoints==initialSpecialPoints+5000 && free.Terms.Payment is null,"Free spin: slot 8 adds 5000 SVIP coins to retained balance");
        Check(cities.RollVipRoulette(account,character,1,true,Key()).Reason=="roulette-free-spin-used","One free spin per UTC day");
        Check(cities.RollVipRoulette(account,character,7,false,Key()).Reason=="invalid-roulette-times","Only configured spin counts (1/10/50)");
        var ten=cities.RollVipRoulette(account,character,10,false,Key(),()=>rolls.Dequeue());
        var expected=new[]{1,2,2,3,4,5,6,7,7,8};
        Check(ten.Success && ten.Terms!.Roulette.SequenceEqual(expected) && ten.Shop!.NormalSpent==initialNormalSpent+20000 &&
              ten.Shop.SpecialPoints==initialSpecialPoints+5000+expected.Sum(id=>vipShop.Wheel.Single(w=>w.Id==id).Point) && ten.Terms.Payment!.Before==50000 && ten.Terms.Payment.After==30000,
            "10 spins cost 20000 NormalPoint; coins = sum of slot points");
        before=Snapshot();
        Check(cities.RollVipRoulette(account,character,50,false,Key()).Reason=="insufficient-normal-points" && Snapshot()==before,"50 spins without NormalPoint refused unchanged");
        var wireRoll=shopWire.Execute(Request("ApiVipRouletteRollReq",new(){["Times"]=1,["Free"]=false}),actor,Key(),true);
        var rollFrames=Frames(wireRoll.After!);
        Check(wireRoll.Denial is null && rollFrames.Last().Api=="ApiVipRouletteRollAck" && Many(new[]{rollFrames.Last().Fields}).Single()["Result"] is System.Collections.IEnumerable &&
              rollFrames.Any(f=>f.Api=="ApiVipNtf") && rollFrames.Any(f=>f.Api=="ApiResourceNtf" && Many(f.Fields["Res"]).Single()["Type"] is 15),
            "Wire roll: ApiVipNtf, SVIP coin ResourceNtf (type 15), then RollAck");

        var period=LocalVipShopRules.PeriodStart(86400,clock.Current.ToUnixTimeMilliseconds());
        var offers=vipShop.Offers(character,period);
        var market=Many(Decode(protocol.Frame("ApiVipBlackMarketDetailAck",cities.BlackMarketDetail(account,character)),"ApiVipBlackMarketDetailAck")["Items"]);
        Check(market.Select(m=>m["Id"]).SequenceEqual(offers.Select(o=>(object?)o.Id)),"ApiVipBlackMarketDetailAck lists the window's six offers");
        var offer=offers.OrderBy(o=>o.Price).First();var coins=cities.VipShopSnapshot(account,character).Shop.SpecialPoints;var owned=Item(offer.SubType);
        var market1=cities.BuyBlackMarketOffer(account,character,offer.Id,1,Key());
        Check(market1.Success && market1.Shop!.SpecialPoints==coins-offer.Price && Item(offer.SubType)==owned+1,"Black market purchase pays SVIP coins and delivers the item");
        before=Snapshot();
        Check(cities.BuyBlackMarketOffer(account,character,offer.Id,offer.Num,Key()).Reason=="black-market-sold-out" && Snapshot()==before,"Black market stock enforced");
        var unlisted=vipShop.Pool.First(p=>offers.All(o=>o.Id!=p.Id));
        Check(cities.BuyBlackMarketOffer(account,character,unlisted.Id,1,Key()).Reason=="black-market-offer-not-listed","Unlisted pool entry refused");
        Sql("UPDATE local_vip_shop_v1_state SET special_points=0 WHERE character_id=$1",character); // explicit fixture
        before=Snapshot();
        var rest=offers.First(o=>o.Id!=offer.Id);
        Check(cities.BuyBlackMarketOffer(account,character,rest.Id,1,Key()).Reason=="insufficient-special-points" && Snapshot()==before,"Too few SVIP coins refused unchanged");
        Sql("UPDATE local_vip_shop_v1_state SET special_points=100000 WHERE character_id=$1",character);
        var wireMarket=shopWire.Execute(Request("ApiVipBlackMarketBuyReq",new(){["Id"]=rest.Id,["Count"]=1L}),actor,Key(),true);
        var marketFrames=Frames(wireMarket.After!);
        Check(wireMarket.Denial is null && Frames(wireMarket.Before!).Single().Api=="ApiResourceNtf" && marketFrames[0].Api=="ApiVipBlackMarketItemNtf" &&
              Many(marketFrames[0].Fields["Items"]).Single()["Num"] is long left && left==rest.Num-1 && marketFrames[1].Api=="ApiCommAck",
            "Wire black market: coin balance, ItemNtf with remaining Num, CommAck");
        VerifyInventory();Check(true,"Inventory proof accepts VIP shop and black market deliveries");

        // Tampering and orphans are detected by the inventory proof.
        using(var tx=db.BeginTransaction())
        {
            using(var c=new NpgsqlCommand("UPDATE local_vip_shop_v1_events SET terms=jsonb_set(terms,'{Count}','99') WHERE character_id=$1 AND kind='vip-shop'",db,tx))
            {c.Parameters.AddWithValue(character);c.ExecuteNonQuery();}
            Throws<InvalidDataException>(()=>speedups.Inventory.Verify(db,tx,account,character),"Tampered VIP shop event detected");
            tx.Rollback();
        }
        using(var tx=db.BeginTransaction())
        {
            using(var c=new NpgsqlCommand("DELETE FROM local_vip_shop_v1_events WHERE character_id=$1 AND kind='free-chest'",db,tx))
            {c.Parameters.AddWithValue(character);c.ExecuteNonQuery();}
            Throws<InvalidDataException>(()=>speedups.Inventory.Verify(db,tx,account,character),"Orphan chest delivery detected");
            tx.Rollback();
        }
        try{cities.BuyVipShopSlot(account,character,1,2,36,1,Key(),()=>throw new InvalidOperationException("rollback-vip-shop"));throw new Exception("Fault committed");}
        catch(InvalidOperationException e) when(e.Message=="rollback-vip-shop"){Check(true,"Injected precommit failure rolls back");}

        // Restart persistence and switching off.
        using(var reopened=new CityUpgradeStore(connection,recovered.CityUpgrades,power.ObserveCityUpgrade,clock,speedups))
        {
            var persisted=reopened.VipShopSnapshot(account,character);
            Check(persisted.Shop.SpecialPoints==100000-rest.Price && persisted.Shop.NormalSpent==initialNormalSpent+22000 && persisted.Vip!.Points==svipPoints,"State survives a store restart");
        }
        LocalVipShopRules.Install(null);
        Check(!cities.VipShopEnabled && cities.ClaimFreeVipChest(account,character,Key()).Reason=="vip-free-chest-disabled" && !shopWire.Handles(8603),"Switched off: requests refused, wire inactive");
        VerifyInventory();Check(true,"Old deliveries stay valid with the rule switched off");
        LocalShopRules.InstallForTest(null,null,null);
        Console.WriteLine(JsonSerializer.Serialize(new{passed=true,checks,character,account,buffIntegration=buffResult,nativeClientAccepted=false,cases=passed,skipped}));
    }
}
