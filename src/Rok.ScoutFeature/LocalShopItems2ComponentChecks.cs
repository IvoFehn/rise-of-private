using System.Text.Json;
using Npgsql;
using Rok.Persistence;
using Rok.PowerV131;
using Rok.ProtocolInputs;
using Rok.CityUpgradeV286;

// Real-database component checks for feature/shop-items-2 (scripts/Test-LocalShopItems2.ps1) on an owned disposable
// rok_dgwt_* clone, characters 1 and 2: local-shop-extras-v1 (gift codes 521, growth fund 2111, cards 2109, first-purchase
// reward 6585/6586, ApiIapAck additions), local-item-use-v2 (sell 3513, group chests, training capacity 312, fog items 1059,
// elite summon 1194) and local-wall-commander-v1 (374/385/386/9933, CityWallNtf, city defence with the wall commander).
// Every reply is encoded and decoded with the original protocol schema. No client, no socket.
public static class LocalShopItems2ComponentChecks
{
    private const string ProtectedParent="rok_dgwt_7ef75904134f4c14a5c74f689ded7ef3";
    private static int _passed;
    private static void Check(bool ok,string name)
    {
        if(!ok)throw new InvalidOperationException("SHOP2_CHECK_FAILED "+name);
        _passed++;Console.WriteLine("SHOP2_CHECK_OK "+name);
    }
    // Real clock plus a forward-only offset: the inventory journal stays time ordered with every other store's commits.
    private sealed class ManualTime:TimeProvider
    {
        private TimeSpan _offset=TimeSpan.Zero;
        public DateTimeOffset Now=>DateTimeOffset.UtcNow+_offset;
        public override DateTimeOffset GetUtcNow()=>Now;
        public long Ms=>Now.ToUnixTimeMilliseconds();
        public void Set(long ms){var now=Ms;if(ms>now)_offset+=TimeSpan.FromMilliseconds(ms-now);}
    }
    private sealed record Decoded(string Name,IReadOnlyDictionary<string,object?> Fields);

    public static void Run(string cloneReceipt)
    {
        var connection=Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION")??throw new InvalidDataException("Explicit clone connection required");
        var cfg=new NpgsqlConnectionStringBuilder(connection);
        using(var receipt=JsonDocument.Parse(File.ReadAllBytes(cloneReceipt)))
        {
            var r=receipt.RootElement;
            if(r.GetProperty("purpose").GetString()!="native-feature" || !r.GetProperty("cloneVerified").GetBoolean() ||
               cfg.Database!=r.GetProperty("database").GetString() || cfg.Database==ProtectedParent || cfg.Host!="127.0.0.1")
                throw new InvalidDataException("Matching owned disposable clone required");
        }
        var configPath=Environment.GetEnvironmentVariable("ROK_LOCAL_GAME_RULES")??throw new InvalidDataException("ROK_LOCAL_GAME_RULES required");
        var itemSettings=LocalItemUseSettings.Load(configPath)??throw new InvalidDataException("itemUse must be enabled");
        var extrasSettings=LocalShopExtrasSettings.Load(configPath)??throw new InvalidDataException("shopExtras must be enabled");
        var pvpSettings=LocalPvpSettings.Load(configPath)??throw new InvalidDataException("pvp must be enabled");
        var combatSettings=LocalCombatSettings.Load(configPath)??throw new InvalidDataException("combat must be enabled");
        var marchSettings=LocalMarchSettings.Load(configPath)??throw new InvalidDataException("marches must be enabled");
        if(LocalMarchService.WallCommanders is null)throw new InvalidDataException("wallCommander must be enabled");
        using(var none=JsonDocument.Parse("{\"clientBuild\":\"1.1.12.20\"}"))
            Check(LocalShopExtrasSettings.Parse(none.RootElement) is null && LocalItemUseSettings.Parse(none.RootElement) is null,"without-sections-nothing-enabled");

        // ---- original inputs and stores exactly as the host composes them
        var input=VerifiedNativeProtocolInput.Load(Environment.GetEnvironmentVariable("ROK_PROTOCOL_SCHEMA_PATH")!,
            Environment.GetEnvironmentVariable("ROK_PROTOCOL_RECOVERY_OBSERVATION")!,Environment.GetEnvironmentVariable("ROK_RETAINED_CLIENT_ROOT")!);
        var recovered=new RecoveredNativeRules(VerifiedNativeRuleInput.Load(input,Environment.GetEnvironmentVariable("ROK_RETAINED_CLIENT_ROOT")!,
            Environment.GetEnvironmentVariable("ROK_CONSTRUCTION_CATALOG")!,Environment.GetEnvironmentVariable("ROK_GAME_RULES_PATH")!,
            Environment.GetEnvironmentVariable("ROK_BUILDING_RULES_PATH")!),
            Environment.GetEnvironmentVariable("ROK_ORDINARY_MILITARY_UPGRADE_RULES") is { } military?File.ReadAllBytes(military):null);
        Dictionary<string,JsonElement>[] Table(string name)=>recovered.Input.Table(name);
        var root=Environment.GetEnvironmentVariable("ROK_LANDING_ROOT")!;var test=Environment.GetEnvironmentVariable("ROK_RETAINED_TEST_ROOT")!;
        var itemCatalog=Path.Combine(root,"data/native-hero-experience-catalog-20260927/tables.json");
        var heroCatalog=Path.Combine(root,"data/native-power-catalog-20260927/tables.json");
        var retained=VerifiedRestoredDocuments.Load(Path.Combine(test,"features/scout-exploration/20261002T094651681779Z-source/after-sql.json"));
        var itemCodec=Rok.Inventory.NativeItemDocumentCodec.FromRecoveredSchema(input,itemCatalog,retained);
        var ddl=Environment.GetEnvironmentVariable("ROK_TRAINING_COUNT_DDL");var expression=Environment.GetEnvironmentVariable("ROK_TRAINING_COUNT_EXPRESSION");
        var countHistory=ddl is null || expression is null?null:VerifiedNativeTrainingCountHistoryAdmission.FromCoordinatorPins(ddl,expression);
        var speedups=NativeBuildingSpeedups.FromConfiguration(Environment.GetEnvironmentVariable("ROK_RECOVERY_RULE_EXTENSIONS"),itemCodec,retained,itemCatalog,
            recovered.CityUpgrades,recovered.Input,countHistory)??throw new InvalidDataException("Configured inventory continuation required");
        var heroCodec=NativeHeroDocumentCodec.FromRecoveredSchema(input,heroCatalog,retained);
        using(var progression=new Rok.Progression.NativeHeroXpTransactionStore(connection,heroCodec,itemCodec,itemCatalog))
        {progression.AdmitRetainedReadOnlyHistory(retained);progression.Initialize();progression.AdmitRetainedItemContinuation(speedups.Inventory);}
        var technique=NativeTechniqueResearch.FromConfiguration(Environment.GetEnvironmentVariable("ROK_RECOVERY_RULE_EXTENSIONS"),recovered.Input);
        var power=NativePowerStore.FromRecoveredOriginalInputs(connection,heroCatalog,Environment.GetEnvironmentVariable("ROK_BUILDING_RULES_PATH")!,recovered,technique);
        var commanderRules=new LocalCommanderRules(recovered.Input,LocalGameRules.Current?.Commanders??throw new InvalidDataException("commanders section required"));
        power.Commanders=commanderRules;
        LocalCommanderStore.InitializeSchema(connection);
        power.Initialize([(1L,1L),(2L,2L)]);
        using var commanders=new LocalCommanderStore(connection,commanderRules,speedups,heroCodec,power);
        var time=new ManualTime();
        var hospitalSettings=LocalGameRules.Current.Hospital??throw new InvalidDataException("hospital section required");
        using var hospital=new LocalHospitalStore(connection,new LocalHospitalRules(recovered.Input,hospitalSettings),speedups,power.ObserveLocalTroops,time);
        var protocol=new VersionedProtocolAdapter(input);ItemAction.P=protocol;
        var spawn=LocalGatewayDispatcher.LegacyMapSpawn();
        var worldConfig=(WorldMapConfig.Load(configPath,spawn.X,spawn.Y)??throw new InvalidDataException("worldMap must be enabled")) with{ConsumeItems=false};
        using var world=new WorldMapService(worldConfig,connection,protocol,new NativeWorldClock(),(a,c)=>c*1000,backgroundPump:false);
        world.Initialize();
        var mailRules=LocalMailRules.Load(configPath)??throw new InvalidDataException("mail section required");
        using var mail=new LocalMailStore(connection,mailRules,LocalMailCatalogue.Load(Environment.GetEnvironmentVariable("ROK_CONSTRUCTION_CATALOG")!),protocol.Encode,speedups.Inventory);
        var combat=LocalCombatRules.FromTables(Table,combatSettings);
        using var combatRewards=new LocalRewardGranter(connection,combat.Items.Contains,speedups.Inventory,time);
        using var marches=new LocalMarchService(connection,LocalMarchRules.FromTables(Table,marchSettings),world,protocol,mail,time,new Random(11));
        marches.Initialize();marches.EnableCombat(combat,combatRewards,hospital,commanders,mail);
        marches.EnablePvp(LocalPvpRules.FromTables(Table,pvpSettings with{MaxTicks=30,RequireCastleBuilding=false,CapacityWithoutCastle=25000},combat),mail);
        LocalMarchService.Current=marches;
        var itemRules=new LocalItemUseRules(recovered.Input);
        using var rewards=new LocalRewardGranter(connection,itemRules.Items.ContainsKey,speedups.Inventory,time);
        var store=new LocalItemUseStore(itemSettings,itemRules,rewards,500);
        LocalItemUseStore.Current=store;
        var itemWire=new LocalItemUseWire(protocol,store);
        LocalShopRules.Install(LocalShopRules.Current,recovered.Input);
        var extras=LocalShopExtras.Current??throw new InvalidDataException("shop extras not installed");
        var catalog=LocalShopRules.Catalog??throw new InvalidDataException("fakePayment must be enabled");
        var payWire=new LocalFakePaymentWire(protocol,null!);
        var camps=Table("buildingfunction_scoutcamp").ToDictionary(r=>r["Level"].GetInt32(),r=>new LocalScoutCamp(r["Level"].GetInt32(),r["Scout"].GetInt32(),r["GroupSize"].GetInt32(),r["SpeedBuff"].GetDouble()));
        LocalScoutSettings scoutSettings;
        using(var s=JsonDocument.Parse("""{"scouts":{"enabled":true,"revision":"local-scout-v1","fog":{"closed":true},"firstScoutReady":true}}"""))
            scoutSettings=LocalScoutSettings.Parse(s.RootElement)!;
        using var scouts=new LocalScoutService(connection,scoutSettings,camps,new LocalFogStore(connection,3,scoutSettings.Revision),world,28,time);
        LocalScoutService.Current=scouts;

        using var db=new NpgsqlConnection(connection);db.Open();
        object? Sql(string sql,params object[] args){using var c=new NpgsqlCommand(sql,db);foreach(var a in args)c.Parameters.AddWithValue(a);var v=c.ExecuteScalar();return v is DBNull?null:v;}
        long Item(long ch,int id)=>Sql("SELECT item_count FROM native_item_state WHERE character_id=$1 AND item_id=$2",ch,id) as long? ?? 0;
        long Res(long ch,string kind)=>(long)Sql("SELECT amount FROM resources WHERE character_id=$1 AND kind=$2",ch,kind)!;
        VersionedProtocolAdapter.GatewayFrame Req(string api,Dictionary<string,object?> fields)
        {
            var bytes=protocol.Frame(api,fields);
            if(!protocol.TryDecodeFrame(bytes,out var frame,out _) || frame is null)throw new InvalidDataException("Request did not round-trip");
            return frame with{Fields=frame.Fields??new Dictionary<string,object?>()};
        }
        List<Decoded> Decode(byte[]? bytes)
        {
            var list=new List<Decoded>();
            for(var offset=0;bytes is not null && offset<bytes.Length;)
            {
                if(!protocol.TryDecodeFrame(bytes.AsSpan(offset),out var frame,out var used) || frame is null || used<=0)throw new InvalidDataException("Undecodable frame");
                list.Add(new(frame.ApiName??"",frame.Fields??new Dictionary<string,object?>()));offset+=used;
            }
            return list;
        }
        static long N(object? v)=>Convert.ToInt64(v,System.Globalization.CultureInfo.InvariantCulture);
        static List<IReadOnlyDictionary<string,object?>> L(IReadOnlyDictionary<string,object?> f,string k)=>
            f.GetValueOrDefault(k) is System.Collections.IEnumerable e && f[k] is not string?e.Cast<IReadOnlyDictionary<string,object?>>().ToList():[];
        static IReadOnlyDictionary<string,object?> D(IReadOnlyDictionary<string,object?> f,string k)=>(IReadOnlyDictionary<string,object?>)f[k]!;
        int CommCode(List<Decoded> frames,int api)=>(int)N(frames.Last(d=>d.Name=="ApiCommAck" && N(d.Fields["Api"])==api).Fields["Code"]);
        void Proof(long ch,string label)
        {
            using var tx=db.BeginTransaction();speedups.Inventory.Verify(db,tx,ch,ch);tx.Rollback();
            Check(true,label+": inventory journal verifies");
        }
        var actor1=new PostgresNativeGameStore(connection,1,1);
        (List<Decoded> Frames,LocalIapGrantResult? Result) Pay(string api,Dictionary<string,object?> fields)
        {
            var g=payWire.Grant(Req(api,fields),actor1,Guid.NewGuid().ToString("N"),true);
            if(g.Denial is not null)return(Decode(g.Denial),g.Result);
            return(Decode((g.Before??[]).Concat(g.After!).ToArray()),g.Result);
        }

        // ---- 0. test allocation (explicit, like -FixtureItems shop2)
        var granted=commanders.GrantTestItems(1,1,"shop2-check-items",MultiplayerFixture.ItemFixtureShop2);
        Check(granted.ItemEventId>0 && Item(1,4041)>=10 && Item(1,2901)>=3 && Item(1,181)>=5 && Item(1,161)>=2,"fixture-shop2-items-granted");

        // ---- 1. original tables
        Check(extras.Cards.Count(c=>c.Key!=extras.AmberCardId)==6 && extras.Cards[10000001].ValidSeconds==2592000 && extras.Cards[20000001].ValidSeconds==604800 &&
              extras.Cards.Values.All(c=>c.Daily.Length>0) && extras.FundIapId!="","cards-packagetype3-validtime-dailyitems-and-fund-price");
        Check(itemRules.Recycle.Count>=150 && itemRules.Recycle[4041]==new LocalLoot(1,1,1) && itemRules.Recycle[166]==new LocalLoot(2,7043,1) &&
              itemRules.GroupChests.Count==17 && itemRules.TrainingAdd[184]==1000 && itemRules.FogItems[181]==10 && itemRules.Summons[161]==111,
            "item-recycle-and-optype-families");

        // ---- 2. gift codes (521 -> 522)
        var gemsBefore=Res(1,"gems");var item36=Item(1,36);
        var wrong=Pay("ApiCdKeyLootReq",new(){["AppId"]=1,["OsType"]=2,["ChannelId"]="",["PlayerUuid"]="",["Cdkey"]="NOTACODE00"});
        Check(wrong.Frames.Single().Name=="ApiCdKeyLootAck" && (string)wrong.Frames[0].Fields["Msg"]! =="record_not_found" && Res(1,"gems")==gemsBefore,"gift-code-unknown-record_not_found");
        var good=Pay("ApiCdKeyLootReq",new(){["AppId"]=1,["OsType"]=2,["ChannelId"]="",["PlayerUuid"]="",["Cdkey"]="roklocal01"});
        Check(good.Frames[0].Name=="ApiResourceNtf" && good.Frames[^1].Name=="ApiCdKeyLootAck" && (string)good.Frames[^1].Fields["Msg"]! =="success" &&
              Res(1,"gems")==gemsBefore+1000 && Item(1,36)==item36+5 && good.Result!.ItemEventId>0,"gift-code-success-gems-and-items-once");
        var again=Pay("ApiCdKeyLootReq",new(){["AppId"]=1,["OsType"]=2,["ChannelId"]="",["PlayerUuid"]="",["Cdkey"]="ROKLOCAL01"});
        Check((string)again.Frames.Single().Fields["Msg"]! =="cdkey_already_used" && Res(1,"gems")==gemsBefore+1000,"gift-code-second-use-cdkey_already_used");

        // ---- 3. growth fund
        var fund=extrasSettings.GrowthFund!;
        Dictionary<string,object?> Iap()
        {
            var list=catalog.IapList(_=>0,false);extras.PatchIapList(list,1,catalog);
            return Decode(protocol.Frame("ApiIapAck",list)).Single().Fields.ToDictionary(k=>k.Key,k=>k.Value);
        }
        var iap0=Iap();var gf0=(IReadOnlyDictionary<string,object?>)iap0["GrowthFund"]!;
        Check(N(gf0["Status"])==0 && N(gf0["Type"])==6 && N(gf0["PackageId"])==fund.PackageId && L(gf0,"Rewards").Count==fund.Rewards.Length &&
              L(D(L(gf0,"Rewards")[0],"Loots"),"Loots").Single() is { } loot0 && N(loot0["Value"])==fund.Rewards[0].Gems,"iap-growth-fund-init-with-rewards");
        var claimEarly=Pay("ApiGetIapGrowthFundReq",new(){["Lvl"]=fund.Rewards[0].Level});
        Check(CommCode(claimEarly.Frames,2111)==8,"growth-fund-claim-before-buy-refused");
        var bought=Pay("ApiVoucherPayCheckReq",new(){["PkgId"]=fund.PackageId});
        Check(bought.Frames.Any(f=>f.Name=="ApiIapArrivedNtf" && N(f.Fields["PackageId"])==fund.PackageId) && bought.Frames[^1].Name=="ApiVoucherPayCheckAck" &&
              bought.Frames[^1].Fields["CanUse"] is true,"growth-fund-bought-free-arrival-and-voucher-ack");
        Check(N(((IReadOnlyDictionary<string,object?>)Iap()["GrowthFund"]!)["Status"])==1,"growth-fund-open-after-buy");
        Check(CommCode(Pay("ApiVoucherPayCheckReq",new(){["PkgId"]=fund.PackageId}).Frames,2137)==8,"growth-fund-second-buy-refused");
        var hall=(int)(Sql("SELECT max(level) FROM buildings WHERE character_id=1 AND kind='city_hall'") as int? ?? 0);
        var reachable=fund.Rewards.Where(r=>r.Level<=hall).ToArray();var tooHigh=fund.Rewards.FirstOrDefault(r=>r.Level>hall);
        Check(reachable.Length>0,"fixture-city-hall-"+hall+"-reaches-a-fund-level");
        gemsBefore=Res(1,"gems");
        var claim=Pay("ApiGetIapGrowthFundReq",new(){["Lvl"]=reachable[0].Level});
        var claimAck=claim.Frames[^1];
        Check(claimAck.Name=="ApiGetIapGrowthFundAck" && N(claimAck.Fields["Status"])==1 && ((System.Collections.IEnumerable)claimAck.Fields["Gained"]!).Cast<object>().Select(N).SequenceEqual([reachable[0].Level]) &&
              Res(1,"gems")==gemsBefore+reachable[0].Gems,"growth-fund-claim-typed-2112-gained-and-gems");
        Check(CommCode(Pay("ApiGetIapGrowthFundReq",new(){["Lvl"]=reachable[0].Level}).Frames,2111)==8,"growth-fund-claim-twice-refused");
        if(tooHigh.Level>0)Check(CommCode(Pay("ApiGetIapGrowthFundReq",new(){["Lvl"]=tooHigh.Level}).Frames,2111)==8,"growth-fund-level-above-city-hall-refused");
        Check(L((IReadOnlyDictionary<string,object?>)Iap()["GrowthFund"]!,"Rewards").Single(r=>N(r["Lvl"])==reachable[0].Level)["Gained"] is true,"iap-list-shows-gained");

        // ---- 4. cards
        var iap1=Iap();var cardTab=L(iap1,"List").Single(t=>N(t["Type"])==5);
        var weekly=L(cardTab,"List").Single(p=>N(p["PackageId"])==20000001);
        Check(L(cardTab,"List").Count==6 && N(weekly["CardLastTime"])==604_800_000 && N(weekly["CardExpireTime"])==0 && weekly.ContainsKey("CardClaimTime") &&
              L(D(weekly,"DailyLoots"),"Loots").Count>0,"iap-card-tab-type5-card-fields");
        // local-amber-card-v1: the Heliamber card tab (type 170) only during a Heliamber season (local-endgame-v1 amber).
        Check(L(iap1,"List").All(t=>N(t["Type"])!=LocalShopExtras.AmberTabType) && (extras.AmberCardId==0 || extras.Cards[extras.AmberCardId].Package.TabId==170),
            "amber-card-tab-hidden-without-heliamber-season");
        gemsBefore=Res(1,"gems");
        var buyCard=Pay("ApiVoucherPayCheckReq",new(){["PkgId"]=20000001});
        var cardGems=extras.Cards[20000001].Package.GrantGems;
        Check(buyCard.Frames[^1].Name=="ApiVoucherPayCheckAck" && Res(1,"gems")==gemsBefore+cardGems,"card-bought-free-with-immediate-gems");
        var cardState=L(L(Iap(),"List").Single(t=>N(t["Type"])==5),"List").Single(p=>N(p["PackageId"])==20000001);
        Check(Math.Abs(N(cardState["CardExpireTime"])-(time.Ms+604_800_000))<10_000,"card-expiry-now-plus-validtime");
        var daily=extras.Cards[20000001].Daily.Single();var dailyBefore=Item(1,daily.SubType);
        var cardClaim=Pay("ApiGetIapCardDailyItemReq",new(){["PackageId"]=20000001});
        var cardAck=cardClaim.Frames[^1];
        Check(cardAck.Name=="ApiGetIapCardDailyItemAck" && Math.Abs(N(cardAck.Fields["CardClaimTime"])-time.Ms)<10_000 && L(D(cardAck.Fields,"Loots"),"Loots").Count==1 &&
              Item(1,daily.SubType)==dailyBefore+daily.Value,"card-daily-claim-typed-2110-and-items");
        Check(CommCode(Pay("ApiGetIapCardDailyItemReq",new(){["PackageId"]=20000001}).Frames,2109)==8,"card-second-claim-same-day-refused");
        Check(CommCode(Pay("ApiGetIapCardDailyItemReq",new(){["PackageId"]=30000001}).Frames,2109)==8,"card-not-bought-refused");

        // ---- 5. first purchase reward (6585/6586)
        Dictionary<string,object?> First()=>Decode(protocol.Frame("ApiFirstPayNtf",extras.FirstPayNtf(1)!)).Single().Fields.ToDictionary(k=>k.Key,k=>k.Value);
        Check(N(D(First(),"FirstPay")["Stage"])==10 && N(D(First(),"FirstPay")["Type"])==139 && L(D(D(First(),"FirstPay"),"Loots"),"Loots").Count>0,"first-pay-stage-10-after-purchase");
        Check(Iap()["FirstCharged"] is true,"iap-first-charged-after-purchase");
        Check(CommCode(Pay("ApiGetFirstPayRewardReq",new(){["Level"]=2}).Frames,6585)==8,"first-pay-day2-before-day1-refused");
        gemsBefore=Res(1,"gems");
        var fp1=Pay("ApiGetFirstPayRewardReq",new(){["Level"]=1});
        Check(CommCode(fp1.Frames,6585)==1 && fp1.Frames.Any(f=>f.Name=="ApiFirstPayNtf" && N(D(f.Fields,"FirstPay")["Stage"])==20) &&
              Res(1,"gems")==gemsBefore+extrasSettings.FirstPay!.Day1.Where(l=>l.Type==1 && l.SubType==5).Sum(l=>l.Value),"first-pay-day1-claimed-stage-20");
        time.Set(LocalResetClock.Utc.NextDayResetMs(time.Ms)+1000);
        Check(N(D(First(),"FirstPay")["Stage"])==21,"first-pay-next-day-stage-21");
        var fp2=Pay("ApiGetFirstPayRewardReq",new(){["Level"]=2});
        Check(CommCode(fp2.Frames,6585)==1 && N(D(First(),"FirstPay")["Stage"])==22 && D(First(),"FirstPay")["Complete"] is true,"first-pay-day2-claimed-stage-22-complete");
        // card: next day claimable again
        Check(Pay("ApiGetIapCardDailyItemReq",new(){["PackageId"]=20000001}).Frames[^1].Name=="ApiGetIapCardDailyItemAck","card-claim-next-day");
        Proof(1,"after-shop-extras");

        // ---- 6. item sale (3513)
        ItemAction Use(string api,Dictionary<string,object?> f)=>new(itemWire.Execute(Req(api,f),1,1));
        var food=Res(1,"food");var sold=Use("ApiItemSellReq",new(){["ItemId"]=4041,["Cnt"]=3});
        Check(sold.Code(3513)==1 && Res(1,"food")==food+3 && !sold.Has("ApiOpenItemBoxNtf"),"sell-4041-x3-food-plus-3-no-popup");
        var box=Item(1,7043);var sold2=Use("ApiItemSellReq",new(){["ItemId"]=166,["Cnt"]=1});
        Check(sold2.Code(3513)==1 && Item(1,7043)==box+1 && Item(1,166)==4,"sell-166-gives-gacha-box-7043");
        Check(Use("ApiItemSellReq",new(){["ItemId"]=36,["Cnt"]=1}).Code(3513)==8 && Use("ApiItemSellReq",new(){["ItemId"]=4041,["Cnt"]=0}).Code(3513)==4 &&
              Use("ApiItemSellReq",new(){["ItemId"]=4041,["Cnt"]=999}).Code(3513)==121,"sell-refusals-8-4-121");

        // ---- 7. group chest (OpType 38)
        var wood=Res(1,"wood");var group=Use("ApiUseItemReq",new(){["Id"]=2901,["Cnt"]=1});
        Check(group.Code(100)==1 && group.Has("ApiOpenItemBoxNtf") && Res(1,"wood")==wood+20000 && Item(1,2901)==2,"group-chest-own-loot-with-popup");

        // ---- 8. training capacity (OpType 29, 312)
        var tc=Use("ApiUseItemReq",new(){["Id"]=184,["Cnt"]=2});
        var addNtf=tc.Frames.Single(f=>f.Name=="ApiTrainingAddtionNtf").Fields;
        Check(tc.Code(100)==1 && N(addNtf["TrainingAdd"])==1000 && N(addNtf["TrainingTimes"])==2,"training-capacity-184-add-1000-times-2");
        var tc2=Use("ApiUseItemReq",new(){["Id"]=185,["Cnt"]=1});
        Check(N(tc2.Frames.Single(f=>f.Name=="ApiTrainingAddtionNtf").Fields["TrainingAdd"])==2000 && LocalTrainingCapacity.Read(1)==(2000,1),"training-capacity-other-value-replaces");
        using(var tx=db.BeginTransaction())
        {
            var extra=LocalTrainingCapacity.Use(db,tx,1,1500);var none=LocalTrainingCapacity.Use(db,tx,1,10);
            Check(extra==2000 && none==0 && LocalTrainingCapacity.Read(db,tx,1)==(0,0),"training-capacity-start-above-limit-uses-one-time");
            tx.Rollback();
        }

        // ---- 9. fog items (1059)
        var (cx,cy)=scouts.CityPosition(1);
        var fogX=Math.Floor(cx/16)*16+16*40;var fogY=Math.Floor(cy/16)*16;
        var fog=Use("ApiOpenFogMapReq",new(){["Info"]=new object[]{new Dictionary<string,object?>{["X"]=(float)fogX,["Y"]=(float)fogY}}});
        Check(fog.Code(1059)==1 && Item(1,181)==4 && L(fog.Frames.Single(f=>f.Name=="ApiUpdateFogInfoNtf").Fields,"Unlocked").Count>=100 && scouts.Fog.IsOpen(1,fogX+1,fogY+1),
            "fog-item-opens-10x10-block-and-consumes-one");

        // ---- 10. summon ticket (161 -> elite fort, 1194)
        var summon=Use("ApiUseItemReq",new(){["Id"]=161,["Cnt"]=1});
        var fortId=summon.Frames.Where(f=>f.Name=="ApiSummonEliteBarNtf").Select(f=>N(f.Fields["CharId"])).SingleOrDefault();
        Check(summon.Code(100)==1 && fortId>0 && marches.GetFort(fortId) is {Level:1} && Item(1,161)==1 &&
              (string)Sql("SELECT origin FROM local_pvp_forts WHERE id=$1",fortId)! =="summon:1","summon-161-places-level-1-fort-and-1194");
        Check(Use("ApiUseItemReq",new(){["Id"]=161,["Cnt"]=2}).Code(100)==4,"summon-count-2-refused");
        Proof(1,"after-item-use-v2");

        // ---- 11. wall commander (character 2)
        var heroes2=new List<int>();
        foreach(var t in new[]{"native_hero_state","local_commander_heroes"})
            if(Sql("SELECT to_regclass($1) IS NOT NULL",t) is true)
            {using var c=new NpgsqlCommand($"SELECT hero_id FROM {t} WHERE character_id=2",db);using var r=c.ExecuteReader();while(r.Read())heroes2.Add(r.GetInt32(0));}
        heroes2=heroes2.Distinct().Order().ToList();
        Check(heroes2.Count>=1,"character-2-owns-commanders-"+heroes2.Count);
        var wallWire=new LocalWallCommanderWire(marches);
        List<Decoded> Wall(int api,Dictionary<string,object?> f)=>Decode(wallWire.Handle(Req(api switch{374=>"ApiAssignHeroReq",385=>"ApiGarrisonHeroSaveReq",386=>"ApiGarrisonHeroSaveTopReq",_=>"ApiAssignStripSkillReq"},f),2,2));
        var main=heroes2[^1];var assist=heroes2.Count>1?heroes2[0]:0;
        var a1=Wall(374,new(){["Id"]=main,["Label"]=1});
        var ntf1=a1.Single(f=>f.Name=="ApiCityWallNtf").Fields;
        Check(CommCode(a1,374)==1 && N(ntf1["CurMainHero"])==main && N(ntf1["MainHero"])==main && N(ntf1["CurAssitHero"])==0 && L(ntf1,"HeroSave").Count>=1 &&
              L(ntf1,"HeroSave").All(h=>h.ContainsKey("Index") && h.ContainsKey("MainHero") && h.ContainsKey("AssitHero")),"assign-main-374-citywall-cur-and-saves");
        var a2=Wall(374,new(){["Id"]=assist>0?assist:main,["Label"]=2});
        Check(N(a2.Single(f=>f.Name=="ApiCityWallNtf").Fields["CurAssitHero"])==assist,"assign-assistant-374 (same as main -> 0)");
        Check(CommCode(Wall(374,new(){["Id"]=999999,["Label"]=1}),374)==4,"assign-unowned-hero-refused");
        var lineupMain=assist>0?assist:main;
        var s1=Wall(385,new(){["Index"]=1,["MainHero"]=lineupMain,["AssitHero"]=0});
        var ntfS=s1.Single(f=>f.Name=="ApiCityWallNtf").Fields;
        Check(CommCode(s1,385)==1 && N(L(ntfS,"HeroSave").Single(h=>N(h["Index"])==1)["MainHero"])==lineupMain && N(ntfS["CurMainHero"])==lineupMain,"lineup-1-wins-over-direct-assignment");
        var slots=marches.WallCommanderState(2)!.Slots;
        Check(CommCode(Wall(385,new(){["Index"]=slots+1,["MainHero"]=main,["AssitHero"]=0}),385)==4,"lineup-above-unlocked-slots-refused");
        Check(CommCode(Wall(9933,new(){["SkillId"]=new object[]{1}}),9933)==1,"strip-skill-9933-accepted");
        if(slots>=2)
        {
            Wall(385,new(){["Index"]=2,["MainHero"]=main,["AssitHero"]=0});
            var top=Wall(386,new(){["Index"]=2});
            Check(N(L(top.Single(f=>f.Name=="ApiCityWallNtf").Fields,"HeroSave").Single(h=>N(h["Index"])==1)["MainHero"])==main,"lineup-move-to-top-386");
        }
        else
        {
            Wall(385,new(){["Index"]=1,["MainHero"]=main,["AssitHero"]=0}); // same row, new main (one unlocked slot)
            Check(marches.WallCommanderState(2)!.CurMain==main,"lineup-1-edit-385");
        }
        var state=marches.WallCommanderState(2)!;
        Check(state.CurMain==main,"wall-current-main-after-edits");
        // city defence: character 1 attacks character 2; the city side fights with the wall commander
        if(Sql("SELECT to_regclass('local_alliance_members') IS NOT NULL") is true)Sql("DELETE FROM local_alliance_members WHERE character_id IN (1,2)");
        var castle2=world.Registry.Get(1_000_002)!;
        var marchWire=new LocalMarchWire(marches);
        var dispatch=Decode(marchWire.Handle(Req("ApiDispatchTroopReq",new()
        {
            ["Heros"]=new object[]{new Dictionary<string,object?>{["HeroId"]=14,["Label"]=1,["Level"]=1}},
            ["Units"]=new object[]{new Dictionary<string,object?>{["UnitId"]=1,["Count"]=50L}},["Dst"]=new Dictionary<string,object?>{["X"]=0f,["Y"]=0f},["TargetId"]=castle2.CharId,
            ["Offensive"]=true,["ObstacleMode"]=0,["Tactics"]=0,["ReinforceType"]=0,["AggressiveMove"]=false,["PowerEvaluation"]=0,["MoveBitFlag"]=0L
        }),1,1,2).Bytes);
        var attack=marches.Active(1).FirstOrDefault(m=>m.TargetId==castle2.CharId);
        Check(attack is not null,"city-attack-dispatched "+string.Join(",",dispatch.Select(d=>d.Name)));
        time.Set(attack!.LegEndMs);marches.Advance();
        var battle=marches.PvpBattlesOf(attack.Id).Single();
        var city=battle.Def.FirstOrDefault(s=>s.Kind=="city");
        Check(battle.State is "fighting" or "won" or "lost" && city is not null && city.HeroId==main,"city-defence-uses-wall-commander "+battle.State+" hero="+city?.HeroId);
        Proof(2,"after-wall-commander");

        LocalScoutService.Current=null;LocalMarchService.Current=null;LocalItemUseStore.Current=null;
        Console.WriteLine("SHOP2_COMPONENT_CHECKS_PASSED="+_passed);
    }

    private sealed class ItemAction(LocalItemUseWire.ItemAction action)
    {
        private List<(string Name,IReadOnlyDictionary<string,object?> Fields)>? _frames;
        public static VersionedProtocolAdapter? P;
        public List<(string Name,IReadOnlyDictionary<string,object?> Fields)> Frames=>_frames??=DecodeAll(action.Denial??action.After);
        private static List<(string,IReadOnlyDictionary<string,object?>)> DecodeAll(byte[] bytes)
        {
            var list=new List<(string,IReadOnlyDictionary<string,object?>)>();
            for(var offset=0;offset<bytes.Length;)
            {
                if(!P!.TryDecodeFrame(bytes.AsSpan(offset),out var frame,out var used) || frame is null || used<=0)throw new InvalidDataException("Undecodable item frame");
                list.Add((frame.ApiName??"",frame.Fields??new Dictionary<string,object?>()));offset+=used;
            }
            return list;
        }
        public int Code(int api)=>(int)Convert.ToInt64(Frames.Last(f=>f.Name=="ApiCommAck" && Convert.ToInt64(f.Fields["Api"])==api).Fields["Code"]);
        public bool Has(string name)=>Frames.Any(f=>f.Name==name);
    }
}
