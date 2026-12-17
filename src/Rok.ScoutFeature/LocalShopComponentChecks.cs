using System.Text.Json;
using Npgsql;
using Rok.CityUpgradeV286;
using Rok.Inventory;
using Rok.Persistence;
using Rok.PowerV131;
using Rok.ProtocolInputs;

// Component checks for local-fake-payment-v1 and local-seckill-v1 on a
// disposable native-feature clone. Test balances below are explicit fixtures,
// never gameplay rewards. Not a native client acceptance.
public static class LocalShopComponentChecks
{
    private sealed class Clock:TimeProvider
    {public DateTimeOffset Current=DateTimeOffset.UtcNow;public override DateTimeOffset GetUtcNow()=>Current;}
    public static void Run(string baseline,string feature,VerifiedNativeProtocolInput input,RecoveredNativeRules recovered)
    {
        var checks=0;var passed=new List<string>();
        void Check(bool value,string why){if(!value)throw new InvalidDataException("FAILED: "+why);checks++;passed.Add(why);}
        var connection=Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION")!;
        var rules=LocalShopRules.Load(Environment.GetEnvironmentVariable("ROK_LOCAL_GAME_RULES"))
            ??throw new InvalidDataException("ROK_LOCAL_GAME_RULES with fakePayment/seckill required");
        Check(rules.FakePayment is not null && rules.Seckill is {BuildingUpgrade:true},"Config enables both own rules");

        // 1. Original price formula (expected values from an independent transcription).
        var pricing=new LocalSeckillPricing(recovered.Input.Table("autobuy_Building"));
        foreach(var (priceType,sub,amount,expected) in new (int,int,long,long)[]{
            (2,1,1,3),(2,1,59,3),(2,1,60,3),(2,1,61,6),(2,1,300,15),(2,1,900,40),(2,1,1000,46),(2,1,3600,120),
            (2,1,86400,1500),(2,1,90000,1620),(2,1,1234567,20600),(1,1,1,25),(1,1,1000,25),(1,1,10000,25),
            (1,1,12345,50),(1,2,60000,135),(1,3,7501,50),(1,4,2999,25),(1,4,1000000,3950),(2,1,0,0)})
            Check(pricing.Price(priceType,sub,amount)==expected,$"CalcAutoBuyPrice({priceType},{sub},{amount})={expected}");
        Check(pricing.BuildingInstant(300,new Dictionary<string,long>{["food"]=1000,["gold"]=2999})==15+25+25,"Instant = time + each shortfall");

        // 2. Catalogue and original ApiIapAck encoding.
        var catalog=new LocalFakePaymentCatalog(rules.FakePayment!,recovered.Input);
        LocalShopRules.InstallForTest(catalog,pricing);
        Check(catalog.Packages.Count==26,"26 configured original packages (20 shop + 6 battle pass, local-battle-pass-v1)");
        var gem=catalog.Find(5000011)!;var gemRepeat=catalog.Find(5000012)!;var pack=catalog.Find(1000011)!;
        Check(gem.GrantGems==400 && gem.GrantItems.Length==0 && gem.Limit==1 && gem.IapId.StartsWith("com.lilithgame.",StringComparison.Ordinal),
            "First gem pack: Gem 200 + res5 200, limit 1");
        Check(gemRepeat.GrantGems==240 && gemRepeat.Limit==9999,"Repeat gem pack: 200 + 40, unlimited");
        Check(pack.GrantGems==1050 && pack.GrantItems.Length==8 && pack.Content.Any(c=>c.Type==4),"Value pack: 1050 gems, 8 item kinds, alliance gift listed");
        var protocol=new VersionedProtocolAdapter(input);
        Dictionary<string,object?> Decode(byte[] bytes,string api)
        {
            Check(protocol.TryDecodeFrame(bytes,out var frame,out var used) && used==bytes.Length && frame!.ApiName==api,"Original "+api+" roundtrip");
            return frame!.Fields!.ToDictionary(p=>p.Key,p=>p.Value);
        }
        List<Dictionary<string,object?>> Many(object? value)=>((System.Collections.IEnumerable)value!).Cast<object?>().Select(x=>(Dictionary<string,object?>)x!).ToList();
        var ack=Decode(protocol.Frame("ApiIapAck",catalog.IapList(_=>0,false)),"ApiIapAck");
        var tabs=Many(ack["List"]);
        Check(tabs.Count==3 && tabs.Select(t=>t["Type"]).SequenceEqual(new object?[]{1,3,21}),"Tabs GEM/Package/BattlePass from IAPConfig_IAPTabs");
        // Client 1.1.12.20 IAPHandler.GetRedCount/UpdateSideData iterate these fields of the decoded ack.
        Check(tabs.All(t=>t["Type"] is not (2 or 51)),"No SmallLimited/SmallLimitedNew theme tab (GetRedCount ipairs(data.Themes))");
        Check(tabs.All(t=>t.GetValueOrDefault("List") is System.Collections.IEnumerable list && list.Cast<object?>().Any()),"Every tab carries a non-empty package List");
        Check(tabs.SelectMany(t=>Many(t["List"])).All(p=>p.GetValueOrDefault("Loots") is Dictionary<string,object?>),"Every package carries its Loots message");
        Check(ack.GetValueOrDefault("AccPay") is Dictionary<string,object?> && ack.GetValueOrDefault("Subscribe") is Dictionary<string,object?> &&
              ack.GetValueOrDefault("GrowthFund") is Dictionary<string,object?> fund && Convert.ToInt32(fund["Status"])==2,"AccPay/Subscribe present, GrowthFund Over (Rewards never iterated)");
        Check(ack["AccPay"] is Dictionary<string,object?> accPay && Convert.ToInt32(accPay["Stage"])==-1,"AccPay Stage -1: no empty accumulated-payment side tab (IAPHandler proto 38 line 790)");
        try
        {
            _=new LocalFakePaymentCatalog(rules.FakePayment! with{Tabs=[..rules.FakePayment!.Tabs,new LocalFakePaymentTab(2,[[2000311]])]},recovered.Input);
            Check(false,"SmallLimited theme tab refused");
        }
        catch(InvalidDataException){Check(true,"SmallLimited theme tab refused");}
        Check(Many(tabs[0]["List"]).Select(p=>p["PackageId"]).SequenceEqual(new object?[]{5000011,5000021,5000031,5000041,5000051,5000061}),"Gem tab shows first-purchase packs");

        // 3. Database deliveries.
        using var db=new NpgsqlConnection(connection);db.Open();
        object? Sql(string sql,params object[] values){using var c=new NpgsqlCommand(sql,db);foreach(var v in values)c.Parameters.AddWithValue(v);return c.ExecuteScalar();}
        var character=(long)Sql("SELECT id FROM characters ORDER BY id LIMIT 1")!;
        var account=(long)Sql("SELECT account_id FROM characters WHERE id=$1",character)!;
        long Res(string kind)=>(long)Sql("SELECT amount FROM resources WHERE character_id=$1 AND kind=$2",character,kind)!;
        void SetRes(string kind,long value)=>Sql("UPDATE resources SET amount=$3 WHERE character_id=$1 AND kind=$2",character,kind,value);
        string Snapshot()=>(string)Sql("""
            SELECT jsonb_build_object(
              'resources',(SELECT jsonb_agg(to_jsonb(t) ORDER BY kind) FROM resources t WHERE character_id=$1),
              'buildings',(SELECT jsonb_agg(to_jsonb(t) ORDER BY id) FROM buildings t WHERE character_id=$1),
              'jobs',(SELECT jsonb_agg(to_jsonb(t) ORDER BY id) FROM native_city_upgrade_v286_jobs t WHERE character_id=$1),
              'items',(SELECT jsonb_agg(to_jsonb(t) ORDER BY item_id) FROM native_item_state t WHERE character_id=$1),
              'actions',(SELECT count(*) FROM actions WHERE character_id=$1))::text
            """,character)!;
        var root=Environment.GetEnvironmentVariable("ROK_LANDING_ROOT")!;
        var test=Environment.GetEnvironmentVariable("ROK_RETAINED_TEST_ROOT")!;
        var itemCatalog=Path.Combine(root,"data/native-hero-experience-catalog-20260927/tables.json");
        var heroCatalog=Path.Combine(root,"data/native-power-catalog-20260927/tables.json");
        var retained=VerifiedRestoredDocuments.Load(Path.Combine(test,"features/scout-exploration/20261002T094651681779Z-source/after-sql.json"));
        // Same admitted additive migration history as the host (Program.cs).
        var ddl=Environment.GetEnvironmentVariable("ROK_TRAINING_COUNT_DDL");var expression=Environment.GetEnvironmentVariable("ROK_TRAINING_COUNT_EXPRESSION");
        var countHistory=ddl is not null && expression is not null?VerifiedNativeTrainingCountHistoryAdmission.FromCoordinatorPins(ddl,expression):null;
        var speedups=NativeBuildingSpeedups.FromConfiguration(Environment.GetEnvironmentVariable("ROK_RECOVERY_RULE_EXTENSIONS"),
            NativeItemDocumentCodec.FromRecoveredSchema(input,itemCatalog,retained),retained,itemCatalog,recovered.CityUpgrades,recovered.Input,countHistory);
        using var power=NativePowerStore.FromRecoveredOriginalInputs(connection,heroCatalog,feature,recovered);
        power.Initialize(new[]{(1L,1L),(2L,2L)});
        var clock=new Clock();
        using var cities=new CityUpgradeStore(connection,recovered.CityUpgrades,power.ObserveCityUpgrade,clock,speedups);
        string Key()=>Guid.NewGuid().ToString("N");
        SetRes("gems",0); // Explicit fixture.
        var key=Key();
        var first=cities.GrantIapPackage(account,character,2137,5000011,key);
        Check(first.Success && first.ItemEventId==0 && first.FirstPurchase && Res("gems")==400,"Gem pack delivered for free: +400 gems");
        var replay=cities.GrantIapPackage(account,character,2137,5000011,key);
        Check(replay.Success && replay.Replayed && Res("gems")==400,"Internal replay changes nothing");
        try{cities.GrantIapPackage(account,character,2137,5000021,key);throw new Exception("Conflicting replay accepted");}
        catch(NativeItemOperationConflictException){checks++;}
        var before=Snapshot();
        Check(cities.GrantIapPackage(account,character,2137,5000011,Key()).Reason=="package-sold-out" && Snapshot()==before,"Limit 1 enforced without changes");
        Check(cities.GrantIapPackage(account,character,2137,123,Key()).Reason=="package-not-offered" && Snapshot()==before,"Unconfigured package refused");
        var shown=Many(Many(cities.IapList(account,character)["List"])[0]["List"]);
        Check(shown[0]["PackageId"] is 5000012 && shown[0]["BuyCount"] is 0 && cities.IapList(account,character)["FirstCharged"] is true,"Chain advances to repeat pack after purchase");
        Check(cities.GrantIapPackage(account,character,2137,5000012,Key()).Success && cities.GrantIapPackage(account,character,2137,5000012,Key()).Success &&
            Res("gems")==880,"Unlimited repeat pack twice: +240 each");
        Check((long)Sql("SELECT count(*) FROM actions WHERE character_id=$1 AND kind=$2",character,CityUpgradeStore.FakePaymentAuditKind)! ==3 &&
            (long)Sql("SELECT count(*) FROM local_fake_payment_v1_purchases WHERE character_id=$1",character)! ==3,"Three audited delivery rows");
        try{cities.GrantIapPackage(account,character,2137,5000012,Key(),()=>throw new InvalidOperationException("rollback-iap"));throw new Exception("Fault committed");}
        catch(InvalidOperationException e) when(e.Message=="rollback-iap"){checks++;}
        Check(Res("gems")==880,"Injected precommit failure rolls back the delivery");

        // Wire: original request frames.
        using var actor=new PostgresNativeGameStore(connection,account,character,rules:NativeBasisRules.Load(baseline));
        var wire=new LocalFakePaymentWire(protocol,cities);
        VersionedProtocolAdapter.GatewayFrame Request(string api,Dictionary<string,object?> fields)
        {
            var bytes=protocol.Frame(api,fields);
            Check(protocol.TryDecodeFrame(bytes,out var frame,out var used) && used==bytes.Length,"Original "+api+" request roundtrip");
            return frame!;
        }
        Check(wire.Handles(2101) && wire.Handles(2137) && wire.Handles(2124) && wire.Handles(2126) && !wire.Handles(101),"Wire owns IAP APIs only");
        Decode(wire.List(Request("ApiIapReq",new(){["PayType"]=0}),actor),"ApiIapAck");
        var gemsBefore=Res("gems");
        var action=wire.Grant(Request("ApiVoucherPayCheckReq",new(){["PkgId"]=5000022}),actor,Key(),false);
        Check(action.Denial is null && Res("gems")==gemsBefore+1260,"VoucherPayCheck delivers 1050+210 gems");
        var frames=new List<string?>();var at=0;var after=action.After!;
        while(at<after.Length){Check(protocol.TryDecodeFrame(after.AsSpan(at),out var f,out var used),"Reply frame decodes");frames.Add(f!.ApiName);
            if(f.ApiName=="ApiVoucherPayCheckAck")Check(f.Fields!["CanUse"] is true && Many(f.Fields["Vouchers"]).Single()["VoucherId"] is 0,"Ack makes the original callback return without SDK payment");
            if(f.ApiName=="ApiIapArrivedNtf")Check(f.Fields!["PackageId"] is 5000022,"Arrival names the package");
            at+=used;}
        Check(frames.SequenceEqual(new string?[]{"ApiIapArrivedNtf","ApiVoucherPayCheckAck"}),"Arrival before acknowledgement");
        before=Snapshot();
        var denied=wire.Grant(Request("ApiVoucherPayCheckReq",new(){["PkgId"]=1000011}),actor,Key(),false);
        Check(denied.Denial is not null && Snapshot()==before,"Item pack refused while item delivery is unavailable");

        // local-iap-daily-v1: shop tab "Tagesangebot" (TabType 51) with the Daily section of ApiIapAck.
        var daily=rules.FakePaymentDaily??throw new InvalidDataException("fakePayment.daily must be enabled in the checked config");
        var dailyCatalog=new LocalFakePaymentCatalog(rules.FakePayment!,recovered.Input,null,daily);
        Check(daily.Themes.Length==8 && daily.DefaultHero==10 && dailyCatalog.Daily is not null,"Daily: 8 commander themes, default 10");
        Check(Enumerable.Range(0,7).All(w=>dailyCatalog.DailyPackages(10,w).Select(p=>p.PackageId).SequenceEqual(new[]{2000011+w,2000021+w,2000031+w})) &&
              dailyCatalog.DailyPackages(7,0).Select(p=>p.PackageId).SequenceEqual(new[]{2000311,2000321,2000331}),"Daily chests 1..3 per weekday from IAPConfig_Template blocks");
        Check(dailyCatalog.DailyPackages(10,3).All(p=>p.Limit==1 && p.LimitedCd==86400 && p.GrantItems.Length>0),"Daily chests: limit 1 per UTC day (LimitedCD 86400), items");
        using(var schemaDoc=JsonDocument.Parse(input.CopySchemaBytes()))
        {
            var messages=schemaDoc.RootElement.GetProperty("messages");
            List<string> Missing(string message,Dictionary<string,object?> values,string prefix)
            {
                var missing=new List<string>();
                foreach(var f in messages.GetProperty(message).EnumerateArray())
                {
                    var name=f.GetProperty("name").GetString()!;var type=f.GetProperty("type").GetString()!;
                    var present=values.TryGetValue(name,out var v) && v is not null;
                    if(f.GetProperty("label").GetString()=="required" && !present){missing.Add(prefix+name);continue;}
                    if(!present || !type.StartsWith('.') || !messages.TryGetProperty(type[1..],out _))continue;
                    if(v is Dictionary<string,object?> one)missing.AddRange(Missing(type[1..],one,prefix+name+"."));
                    else if(v is System.Collections.IEnumerable many and not string)
                        foreach(var item in many.OfType<Dictionary<string,object?>>())missing.AddRange(Missing(type[1..],item,prefix+name+"[]."));
                }
                return missing;
            }
            var dailyAck=Decode(protocol.Frame("ApiIapAck",dailyCatalog.IapList(_=>0,false,(10,2,20000))),"ApiIapAck");
            Check(Missing("IapList",dailyAck,"").Count==0,"Daily ApiIapAck carries every schema-required field (recursive)");
            var dailyTabs=Many(dailyAck["List"]);
            Check(dailyTabs.All(t=>t["Type"] is not (2 or 51)),"No TabType 51 entry in List: IAPHandler proto 38 adds the daily tab from Daily.DailyTab (else shown twice)");
            var detail=(Dictionary<string,object?>)dailyAck["Daily"]!;
            var dailyTab=(Dictionary<string,object?>)detail["DailyTab"]!;
            Check(dailyTab["Type"] is 51 && dailyTab["Title"] is string { Length:>0 } &&
                  Many(dailyTab["List"]).Select(p=>p["PackageId"]).SequenceEqual(new object?[]{2000013,2000023,2000033}),"Daily.DailyTab: TabType 51, title, the three chests of the day");
            Check(Many(detail["Themes"]).Count==8 && Many(detail["Themes"]).All(t=>t["Status"] is 1) &&
                  Many(((Dictionary<string,object?>)detail["DailyTab"]!)["List"]).Count==3,"Daily section: Themes (GetRedCount ipairs) and DailyTab (UIObjectAllUIIAPNew proto 122)");
            var plain=Decode(protocol.Frame("ApiIapAck",dailyCatalog.IapList(_=>0,false)),"ApiIapAck");
            Check(!plain.ContainsKey("Daily") && Many(plain["List"]).All(t=>t["Type"] is not 51),"Without the daily key no theme tab (unchanged list)");
            var ntf=Decode(protocol.Frame("ApiIapDailyDetailNtf",dailyCatalog.DailyDetail(7,0,20000,_=>0)),"ApiIapDailyDetailNtf");
            Check(Missing("IapDailyDetailInfo",ntf,"").Count==0,"ApiIapDailyDetailNtf (2130) carries every schema-required field");
        }
        LocalShopRules.InstallForTest(dailyCatalog,pricing);
        try
        {
            Check(!cities.SetIapDailyTheme(account,character,999),"Unknown daily theme refused");
            Check(cities.SetIapDailyTheme(account,character,7) && cities.IapDaily(account,character)["Base"] is Dictionary<string,object?> b7 && b7["ThemeId"] is 7,"Daily theme 7 stored");
            using(var restarted=new CityUpgradeStore(connection,recovered.CityUpgrades,power.ObserveCityUpgrade,clock,speedups))
                Check(restarted.IapList(account,character,true)["Daily"] is Dictionary<string,object?> d7 && d7["Base"] is Dictionary<string,object?> rb && rb["ThemeId"] is 7,
                    "Chosen daily theme survives a new store (restart)");
            var dailyWire=new LocalFakePaymentWire(protocol,cities);
            Check(dailyWire.Handles(2127) && dailyWire.Handles(2128),"Wire owns 2127/2128 with daily enabled");
            if(LocalEventService.Current is null)
            {
                var refused=dailyWire.List(Request("ApiIapSetDailyThemeReq",new(){["ThemeId"]=10}),actor);
                Check(protocol.TryDecodeFrame(refused,out var rf,out _) && rf!.ApiName=="ApiCommAck" && rf.Fields!["Code"] is 4,"Without the daily free gift (events) 2127 is refused");
                Check(!Decode(dailyWire.List(Request("ApiIapReq",new(){["PayType"]=0}),actor),"ApiIapAck").ContainsKey("Daily"),
                    "Without ApiDailyFreeGiftNtf no daily tab (GetRedCount reads DailyFreeGift.Opened)");
            }
        }
        finally{LocalShopRules.InstallForTest(catalog,pricing);}

        // Item packages (shared inventory continuation).
        var itemResult="not-run: ROK_RECOVERY_RULE_EXTENSIONS without nativeBuildingSpeedups";
        if(speedups is not null)
        {
            using(var tx=db.BeginTransaction()){speedups.Inventory.Initialize(db,tx);tx.Commit();}
            long Item(int id)=>Sql("SELECT item_count FROM native_item_state WHERE character_id=$1 AND item_id=$2",character,id) as long? ?? 0;
            var items=pack.GrantItems.ToDictionary(i=>i.Id,i=>Item(i.Id));
            var granted=cities.GrantIapPackage(account,character,2137,1000011,Key());
            Check(granted.Success && granted.ItemEventId>0 && pack.GrantItems.All(i=>Item(i.Id)==items[i.Id]+i.Count),"Value pack items delivered through inventory continuation");
            using(var tx=db.BeginTransaction())
            {
                speedups.Inventory.Verify(db,tx,account,character);
                using(var c=new NpgsqlCommand("UPDATE local_fake_payment_v1_purchases SET terms=jsonb_set(terms,'{PackageId}','1') WHERE character_id=$1 AND package_id=1000011",db,tx))
                {c.Parameters.AddWithValue(character);c.ExecuteNonQuery();}
                try{speedups.Inventory.Verify(db,tx,account,character);throw new Exception("Tampered delivery accepted");}catch(InvalidDataException){checks++;}
                tx.Rollback();
            }
            using(var tx=db.BeginTransaction())
            {
                using(var c=new NpgsqlCommand("DELETE FROM local_fake_payment_v1_purchases WHERE character_id=$1 AND package_id=1000011",db,tx))
                {c.Parameters.AddWithValue(character);c.ExecuteNonQuery();}
                try{speedups.Inventory.Verify(db,tx,account,character);throw new Exception("Orphan delivery accepted");}catch(InvalidDataException){checks++;}
                tx.Rollback();
            }
            // VIP (local-vip-v1) on the same clone; the value pack contained VIP point items.
            var vipRules=new LocalVipRules(recovered.Input.Table("vip_VIP"),recovered.Input.Table("vip_VIP_point"),recovered.Input.Table("items_items"),true,true);
            LocalShopRules.InstallForTest(catalog,pricing,vipRules);
            Check(vipRules.LevelFor(0).Level==0 && vipRules.LevelFor(199).Level==0 && vipRules.LevelFor(200).Level==1 && vipRules.LevelFor(9_000_000).Level==20,"VIP levels from vip_VIP thresholds");
            Check(vipRules.DailyPointsFor(1)==40 && vipRules.DailyPointsFor(8)==200 && vipRules.DailyPointsFor(30)==200,"Daily points by consecutive days");
            Check(vipRules.Buff(1200,"BuildingSpeed")==0.05 && vipRules.Buff(0,"FoodBoost")==0.05 && vipRules.PointItems[155]==100,"Central VIP buff query and point items");
            Check(cities.ClaimVipDailyPoints(account,character,Key()).Reason=="vip-login-required","Daily points need a VIP login state");
            var login=cities.VipLogin(account,character);
            Check(login.Points==0 && login.ConsecutiveDays==1 && cities.VipLogin(account,character).ConsecutiveDays==1,"First VIP login state; same-day login counts once");
            var claim=cities.ClaimVipDailyPoints(account,character,Key());
            Check(claim.Success && claim.State!.Points==40,"Daily free VIP points (day 1: 40)");
            Check(cities.ClaimVipDailyPoints(account,character,Key()).Reason=="vip-points-already-claimed","One claim per UTC day");
            var vipWire=new LocalVipWire(protocol,cities);
            var ntf=Decode(vipWire.Notification(claim.State,clock.Current.ToUnixTimeMilliseconds()),"ApiVipNtf");
            Check(ntf["VipLevel"] is 0 && ntf["VipExp"] is 40L,"ApiVipNtf carries level and points");
            // API 8602: VipHandler.ClaimPoint's callback is resolved only by ApiCommAck{Api=8602}.
            List<VersionedProtocolAdapter.GatewayFrame> Frames(byte[] bytes)
            {
                var list=new List<VersionedProtocolAdapter.GatewayFrame>();var at=0;
                while(at<bytes.Length){Check(protocol.TryDecodeFrame(bytes.AsSpan(at),out var f,out var used),"Complete server frame");list.Add(f!);at+=used;}
                return list;
            }
            Check(vipWire.Handles(Request("ApiVipFreePointGetReq",new())),"Wire owns ApiVipFreePointGetReq");
            var again=vipWire.Execute(Request("ApiVipFreePointGetReq",new()),actor,Key(),true);
            var againFrames=Frames(again.After!);
            Check(again.Denial is null && againFrames[0].ApiName=="ApiVipNtf" && againFrames[0].Fields!["VipExp"] is 40L &&
                againFrames[^1].ApiName=="ApiCommAck" && againFrames[^1].Fields!["Api"] is 8602 && againFrames[^1].Fields!["Code"] is 8,
                "Second 8602 the same day: unchanged ApiVipNtf, then ApiCommAck{8602,8}");
            const int vipItem=155;var have=Item(vipItem);
            Check(have>=5,"Value pack delivered VIP point items");
            Check(vipWire.Handles(Request("ApiUseItemReq",new(){["Id"]=vipItem,["Cnt"]=2L})) && !vipWire.Handles(Request("ApiUseItemReq",new(){["Id"]=1,["Cnt"]=1L})),
                "Only VIP point items leave the resource item route");
            var use=vipWire.Execute(Request("ApiUseItemReq",new(){["Id"]=vipItem,["Cnt"]=2L}),actor,Key(),true);
            Check(use.Denial is null && use.Result!.State!.Points==240 && Item(vipItem)==have-2 && use.Result.ItemEventId>0 &&
                vipRules.LevelFor(use.Result.State.Points).Level==1,"VIP point items used: +200 points, VIP 1");
            before=Snapshot();
            Check(vipWire.Execute(Request("ApiUseItemReq",new(){["Id"]=vipItem,["Cnt"]=1000L}),actor,Key(),true).Denial is not null && Snapshot()==before,"Too many VIP items refused unchanged");
            using(var tx=db.BeginTransaction())
            {
                using(var c=new NpgsqlCommand("UPDATE local_vip_v1_events SET terms=jsonb_set(terms,'{Count}','3') WHERE character_id=$1 AND kind='item-points'",db,tx))
                {c.Parameters.AddWithValue(character);c.ExecuteNonQuery();}
                try{speedups.Inventory.Verify(db,tx,account,character);throw new Exception("Tampered VIP item use accepted");}catch(InvalidDataException){checks++;}
                tx.Rollback();
            }
            Check(cities.GrantIapPackage(account,character,2137,1000011,Key()).Reason=="package-sold-out","Daily limit 1 in the current UTC day");
            clock.Current=clock.Current.AddDays(1);
            Check(cities.GrantIapPackage(account,character,2137,1000011,Key()).Success,"Next UTC day window allows the pack again");
            var nextDay=vipWire.Execute(Request("ApiVipFreePointGetReq",new()),actor,Key(),true);
            var nextFrames=Frames(nextDay.After!);
            Check(nextDay.Denial is null && nextDay.Result!.Success && nextDay.Result.State!.Points==280 &&
                nextFrames[0].ApiName=="ApiVipNtf" && nextFrames[0].Fields!["VipExp"] is 280L && nextFrames[0].Fields!["LastFreePointGet"] is long last && last==clock.Current.ToUnixTimeMilliseconds() &&
                nextFrames[^1].ApiName=="ApiCommAck" && nextFrames[^1].Fields!["Api"] is 8602 && nextFrames[^1].Fields!["Code"] is 1,
                "Next UTC day 8602 claims +40: ApiVipNtf (new LastFreePointGet), then ApiCommAck{8602,1}");
            clock.Current=DateTimeOffset.UtcNow;
            itemResult="passed";
        }

        // 4. Instant building upgrade with gems.
        foreach(var kind in new[]{"food","wood","stone","gold"})SetRes(kind,50_000_000);
        SetRes("gems",0);
        var candidates=new List<string>();
        using(var c=new NpgsqlCommand("SELECT id FROM buildings WHERE character_id=$1 AND coalesce(state,1)=1 AND native_schema=0 ORDER BY id",db))
        {c.Parameters.AddWithValue(character);using var r=c.ExecuteReader();while(r.Read())candidates.Add(r.GetString(0));}
        before=Snapshot();
        var eligible=candidates.Where(id=>cities.Begin(account,character,id,true,false).Reason=="insufficient-upgrade-resources").ToList();
        Check(eligible.Count>=3 && Snapshot()==before,"Without gems every instant request is refused unchanged");
        SetRes("gems",10_000_000);
        var startGems=Res("gems");var startFood=Res("food");
        var instant=cities.Begin(account,character,eligible[0],true,false);
        Check(instant.Success && instant.Job!.State=="completed" && instant.Job.Due==clock.Current.ToUnixTimeMilliseconds() &&
            instant.Job.Start+instant.Job.Duration==instant.Job.Due,"Instant upgrade completes now with the original duration captured");
        var row=recovered.CityUpgrades.Row(instant.Job.Type,instant.Job.ToLevel);
        Check(startGems-Res("gems")==pricing.Price(2,1,row["BuildingTime"].GetInt64()) && startFood-Res("food")==row["Food"].GetInt64(),
            "Gems = original time price; resources = original cost");
        Check((int)Sql("SELECT level FROM buildings WHERE character_id=$1 AND id=$2",character,eligible[0])! ==instant.Job.ToLevel,"Building level raised immediately");
        // Shortfall paid with gems.
        var next=cities.Begin(account,character,eligible[1],false,false);
        Check(next.Success && next.Job!.State=="upgrading","Normal upgrade occupies the single local queue");
        var target=eligible[2];var targetLevel=(int)Sql("SELECT level FROM buildings WHERE character_id=$1 AND id=$2",character,target)!;
        var kindText=(string)Sql("SELECT kind FROM buildings WHERE character_id=$1 AND id=$2",character,target)!;
        var type=kindText=="city_hall"?1:int.Parse(kindText,System.Globalization.CultureInfo.InvariantCulture);
        var targetRow=recovered.CityUpgrades.Row(type,targetLevel+1);
        var foodCost=targetRow["Food"].GetInt64();var missing=Math.Min(foodCost,1234L);
        SetRes("food",foodCost-missing);startGems=Res("gems");
        var shortfall=cities.Begin(account,character,target,true,false);
        Check(shortfall.Success && shortfall.Job!.State=="completed","Instant upgrade ignores the busy queue");
        Check(Res("food")==0 && startGems-Res("gems")==pricing.Price(2,1,targetRow["BuildingTime"].GetInt64())+(missing>0?pricing.Price(1,1,missing):0),
            "Missing food is bought with gems by the original resource price");
        Check(cities.Begin(account,character,eligible.Skip(3).FirstOrDefault()??eligible[0],false,false).Reason is "local-single-construction-queue-full" or "unverified-building-upgrade" or "original-prerequisite-unmet" or "insufficient-upgrade-resources",
            "Normal requests still respect the local queue");
        Check(cities.AdvanceDue()==0,"Instant jobs are never completed twice");
        using(var reopened=new CityUpgradeStore(connection,recovered.CityUpgrades,power.ObserveCityUpgrade,clock,speedups))
            Check(reopened.Delivery(account,character,0,true).Jobs.Count(j=>j.State=="completed" && (j.Id==instant.Job.Id || j.Id==shortfall.Job.Id))==2,
                "Reopened store delivers both completed instant jobs");
        LocalShopRules.InstallForTest(catalog,null);
        Check(cities.Begin(account,character,eligible[0],true,false).Reason=="unverified-upgrade-variant","Seckill switched off restores the old refusal");
        LocalShopRules.InstallForTest(null,pricing);
        Check(!cities.FakePaymentEnabled && cities.GrantIapPackage(account,character,2137,5000012,Key()).Reason=="fake-payment-disabled","Fake payment switched off");
        if(speedups is not null)
            using(var tx=db.BeginTransaction()){speedups.Inventory.Verify(db,tx,account,character);tx.Commit();checks++;passed.Add("Old deliveries stay valid with the rule switched off");}
        Console.WriteLine(JsonSerializer.Serialize(new{passed=true,checks,character,account,itemPackages=itemResult,
            nativeClientAccepted=false,cases=passed}));
    }
}
