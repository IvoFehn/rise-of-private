using System.Globalization;
using System.Text.Json;
using Npgsql;
using Rok.Persistence;
using Rok.ProtocolInputs;

// Real-database component checks for local-event-gacha-v1 (scripts/Test-LocalEventGacha.ps1) on an owned disposable clone,
// character 1 (and 2 for isolation): shipped catalogue pages, EventX/PlayerEvent contracts the client pages read, every request
// flow with costs and gains booked through the WP-X granter and the item continuation, refusals without bookings, restart.
// Every frame is encoded and decoded with the original protocol schema. No client, no listener; writes only the clone.
public static class LocalEventGachaComponentChecks
{
    private const string ProtectedParent="rok_dgwt_7ef75904134f4c14a5c74f689ded7ef3";
    private static int _passed;
    private static void Check(bool ok,string name)
    {
        if(!ok)throw new InvalidOperationException("EVENT_GACHA_CHECK_FAILED "+name);
        _passed++;Console.WriteLine("EVENT_GACHA_CHECK_OK "+name);
    }
    private sealed class ManualTime:TimeProvider
    {
        public DateTimeOffset Now=DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow()=>Now;
    }
    private static IReadOnlyDictionary<string,object?> D(object? v)=>(IReadOnlyDictionary<string,object?>)v!;
    private static List<IReadOnlyDictionary<string,object?>> Lst(object? v)=>v is System.Collections.IEnumerable e and not string and not byte[]?e.Cast<IReadOnlyDictionary<string,object?>>().ToList():[];
    private static long N(object? v)=>v is null?0:Convert.ToInt64(v,CultureInfo.InvariantCulture);

    public static void Run(string cloneReceipt)
    {
        var connection=Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION")??throw new InvalidDataException("Explicit clone connection required");
        var cfg=new NpgsqlConnectionStringBuilder(connection);
        using(var receipt=JsonDocument.Parse(File.ReadAllBytes(cloneReceipt)))
        {
            var r=receipt.RootElement;
            if(r.GetProperty("purpose").GetString()!="native-feature" || cfg.Database!=r.GetProperty("database").GetString() || cfg.Database==ProtectedParent || cfg.Host!="127.0.0.1")
                throw new InvalidDataException("Matching owned disposable clone required");
        }
        var rulesPath=Environment.GetEnvironmentVariable("ROK_LOCAL_GAME_RULES")??throw new InvalidDataException("ROK_LOCAL_GAME_RULES required");
        var settings=LocalEventSettings.Load(rulesPath)??throw new InvalidDataException("events section required");
        // ---- recovered inputs and the inventory continuation (as the host)
        var input=VerifiedNativeProtocolInput.Load(Environment.GetEnvironmentVariable("ROK_PROTOCOL_SCHEMA_PATH")!,
            Environment.GetEnvironmentVariable("ROK_PROTOCOL_RECOVERY_OBSERVATION")!,Environment.GetEnvironmentVariable("ROK_RETAINED_CLIENT_ROOT")!);
        var recovered=new RecoveredNativeRules(VerifiedNativeRuleInput.Load(input,Environment.GetEnvironmentVariable("ROK_RETAINED_CLIENT_ROOT")!,
            Environment.GetEnvironmentVariable("ROK_CONSTRUCTION_CATALOG")!,Environment.GetEnvironmentVariable("ROK_GAME_RULES_PATH")!,
            Environment.GetEnvironmentVariable("ROK_BUILDING_RULES_PATH")!),
            Environment.GetEnvironmentVariable("ROK_ORDINARY_MILITARY_UPGRADE_RULES") is { } military?File.ReadAllBytes(military):null);
        var root=Environment.GetEnvironmentVariable("ROK_LANDING_ROOT")!;var test=Environment.GetEnvironmentVariable("ROK_RETAINED_TEST_ROOT")!;
        var itemCatalog=Path.Combine(root,"data/native-hero-experience-catalog-20260927/tables.json");
        var retained=VerifiedRestoredDocuments.Load(Path.Combine(test,"features/scout-exploration/20261002T094651681779Z-source/after-sql.json"));
        var itemCodec=Rok.Inventory.NativeItemDocumentCodec.FromRecoveredSchema(input,itemCatalog,retained);
        var ddl=Environment.GetEnvironmentVariable("ROK_TRAINING_COUNT_DDL");var expression=Environment.GetEnvironmentVariable("ROK_TRAINING_COUNT_EXPRESSION");
        var countHistory=ddl is null || expression is null?null:VerifiedNativeTrainingCountHistoryAdmission.FromCoordinatorPins(ddl,expression);
        var speedups=NativeBuildingSpeedups.FromConfiguration(Environment.GetEnvironmentVariable("ROK_RECOVERY_RULE_EXTENSIONS"),itemCodec,retained,itemCatalog,
            recovered.CityUpgrades,recovered.Input,countHistory)??throw new InvalidDataException("Configured inventory continuation required");
        var protocol=new VersionedProtocolAdapter(input);
        var (items,tiers,groups)=LocalEventCatalog.OriginalTables(Environment.GetEnvironmentVariable("ROK_CONSTRUCTION_CATALOG")!);
        var time=new ManualTime();
        using var rewards=new LocalRewardGranter(connection,items.Contains,speedups.Inventory,time);
        using var db=new NpgsqlConnection(connection);db.Open();
        object? Sql(string sql,params object[] args){using var c=new NpgsqlCommand(sql,db);foreach(var a in args)c.Parameters.AddWithValue(a);var v=c.ExecuteScalar();return v is DBNull?null:v;}
        long Item(long ch,int id)=>Sql("SELECT item_count FROM native_item_state WHERE character_id=$1 AND item_id=$2",ch,id) as long? ?? 0;
        long Gems(long ch)=>(long)Sql("SELECT amount FROM resources WHERE character_id=$1 AND kind='gems'",ch)!;
        var account=(long)Sql("SELECT account_id FROM characters WHERE id=1")!;
        const long C=1;

        // ---- A: catalogue (shipped config/local-events.json via the rules)
        var catalog=LocalEventCatalog.Load(settings.CatalogPath,rewards.Admitted,groups);
        var gacha=catalog.Events.Where(e=>e.Id.StartsWith("g-",StringComparison.Ordinal)).ToArray();
        Check(gacha.Length==32 && gacha.Count(e=>e.Template==LocalEventTemplate.Gacha)==30 && gacha.Single(e=>e.Id=="g-cabin").Template==LocalEventTemplate.Wheel &&
              gacha.Single(e=>e.Id=="g-jar-info").Template==LocalEventTemplate.Display,"catalogue-32-pages-30-gacha-1-wheel-1-display");
        Check(gacha.Select(e=>e.UiType).Order().SequenceEqual(new[]{"ChocolateGame","ClockGacha","Dice_Dungeon","EquipmentJar","EquipmentJar2","EquipmentLottery","FORTUNECAT",
            "FestivalTurnntableTaskNew","GuessingCoinTask","HeroGacha","MagicCabin","MotherDayGame","PuzzleBox","Bingo","ORDER_BY_DAY","FIREWORK","KONGMING_LANTERN","FIREWORK_NEW","BlindBox","PurchasePlantTree","Christmas","Turkey","ValentinesDay","Red_Packet","CommanderBP_Greek",
            "TreasureBox","Pintu","ORDER_BY_DAY_3","Monopoly","ORDER_BY_DAY_4","WarBookGacha","EquipmentChangeTalent"}.Order()),"page-uitypes");
        Check(gacha.Single(e=>e.Id=="g-warbook").EventName=="WarBookGacha","eventname-routing-warbook (IsEventOpen looks up the name)");
        Check(gacha.Single(e=>e.Id=="g-clock").EventName=="ClockGacha" && gacha.Single(e=>e.Id=="g-cabin").EventName=="MagicCabin","eventname-routing-clock-cabin");
        Check(gacha.Single(e=>e.Id=="g-chocolate").Ranked && gacha.Single(e=>e.Id=="g-chocolate").Gacha!.RankScoreScale==10_000_000_000,"score-page-ranked-scaled");
        var bad=Path.Combine(Path.GetTempPath(),"rok-gacha-bad-"+Guid.NewGuid().ToString("N")+".json");
        try
        {
            File.WriteAllText(bad,"{\"clientBuild\":\"1.1.12.20\",\"revision\":\"local-events-v2\",\"anchor\":{\"mode\":\"first-start\",\"alignToDay\":true},\"reset\":{\"dayOffsetSeconds\":0,\"weekStartsOn\":\"Monday\"},"+
                "\"events\":[{\"id\":\"g-x\",\"template\":\"dice\",\"eventName\":\"X\",\"uiType\":\"Dice_Dungeon\",\"constId\":1,\"schedule\":{\"mode\":\"anchor\",\"durationHours\":24},"+
                "\"gacha\":{\"windows\":[[3,11]],\"retryCost\":[1],\"pools\":[[{\"loot\":[2,34,1],\"weight\":1}]]}}]}");
            var refused=false;try{LocalEventCatalog.Load(bad,rewards.Admitted,groups);}catch(InvalidDataException){refused=true;}
            Check(refused,"invalid-dice-page-refused");
        }
        finally{File.Delete(bad);}

        // ---- B: store, wire, calendar (week A: lottery/dice/hero/cat/coins/chocolate/jar-info; week B: puzzle/clock/jar/cabin/festival/mothersday)
        var store=new LocalEventStore(connection,catalog,rewards,null,time);
        var wire=new LocalEventWire(protocol,store);
        var g=wire.Gacha;
        var seq=0L;g.Random=n=>(int)(seq++%n);
        long A(double h)=>store.AnchorMs+(long)(h*3_600_000);
        time.Now=DateTimeOffset.FromUnixTimeMilliseconds(A(2));
        string Vis()=>string.Join(",",store.Visible().Select(v=>v.Def.Id).Where(id=>id.StartsWith("g-",StringComparison.Ordinal)).Order());
        Check(Vis()=="g-cat,g-chocolate,g-coins,g-dice,g-hero,g-jar-info,g-lottery,g-treasure","calendar-week-a");
        List<VersionedProtocolAdapter.GatewayFrame> Frames(byte[] bytes)
        {
            var list=new List<VersionedProtocolAdapter.GatewayFrame>();var at=0;
            while(at<bytes.Length){if(!protocol.TryDecodeFrame(bytes.AsSpan(at),out var f,out var used))throw new InvalidDataException("Incomplete frame");list.Add(f!);at+=used;}
            return list;
        }
        VersionedProtocolAdapter.GatewayFrame Req(string api,Dictionary<string,object?> fields)
        {
            var bytes=protocol.Frame(api,fields);
            if(!protocol.TryDecodeFrame(bytes,out var f,out _))throw new InvalidDataException("Request roundtrip");
            return f!;
        }
        List<VersionedProtocolAdapter.GatewayFrame> Send(string api,Dictionary<string,object?> fields,long ch=C)
        {
            var r=wire.Handle(Req(api,fields),ch==C?account:(long)Sql("SELECT account_id FROM characters WHERE id=$1",ch)!,ch);
            return Frames(r.Head.Concat(r.Tail).ToArray());
        }
        IReadOnlyDictionary<string,object?> X(string id)=>D(Frames(wire.List([store.Find(id)!.Value.Instance])).Single().Fields!["List"] is System.Collections.IEnumerable l?l.Cast<object>().First():null);
        IReadOnlyDictionary<string,object?> P(string id,long ch=C)=>Lst(Send("ApiPlayerEventReq",new(){["EventIds"]=new List<object?>{id}},ch).Single().Fields!["Events"]).Single();
        Dictionary<string,object?> Custom(IReadOnlyDictionary<string,object?> x)=>JsonSerializer.Deserialize<Dictionary<string,JsonElement>>((byte[])x["CustomData"]!)!.ToDictionary(p=>p.Key,p=>(object?)p.Value);
        void Give(int item,long n){var r=rewards.Grant(account,C,"gacha-component","give-"+item+"-"+Guid.NewGuid().ToString("N"),[new LocalLoot(2,item,n)]);if(!r.Success)throw new InvalidDataException("test grant "+r.Reason);}
        void GiveGems(long n){var r=rewards.Grant(account,C,"gacha-component","gems-"+Guid.NewGuid().ToString("N"),[new LocalLoot(1,5,n)]);if(!r.Success)throw new InvalidDataException("test gems "+r.Reason);}
        GiveGems(200_000);
        Check(Sql("SELECT to_regclass('public.local_event_gacha_state') IS NOT NULL") is true,"state-table-installed");
        foreach(var id in store.Visible().Select(v=>v.Def.Id).Where(id=>id.StartsWith("g-",StringComparison.Ordinal)))
        {
            var x=X(id);var c=D(x["Const"]);
            Check(N(x["TargetServerId"])==1 && !string.IsNullOrEmpty(c["MainName"] as string) && !string.IsNullOrEmpty(c["Info"] as string) && N(c["HQLevel"])<=4 &&
                  x["PreWeekShowX"] is true && N(D(x["PreWeekShow"])["ShowTime"]) is >0 and var st && st<=time.Now.ToUnixTimeSeconds(),id+"-eventx-basics-and-calendar-flags");
        }
        // ---- C: EquipmentLottery (1330)
        {
            var x=X("g-lottery");var cd=Custom(x);
            Check(((JsonElement)cd["DrawItemID"]!).GetInt32()==4144 && ((JsonElement)cd["list"]!).EnumerateArray().Single().GetProperty("sourceType").GetInt32()==126 && Lst(x["Tasks"]).Single()["TaskID"] is not null,"lottery-customdata-hammer-and-free-task");
            var ld=D(P("g-lottery")["EquipGachaLayerData"]);
            var boxes=Lst(ld["Boxes"]);
            Check(boxes.Count==26 && boxes.All(b=>N(b["Pos"])==-1) && boxes.Count(b=>N(b["ID"])==10000)==1 && !boxes.Single(b=>N(b["ID"])==10000).ContainsKey("Loot") &&
                  N(ld["CurrentBigPrizeBoxID"])==-1 && N(ld["SpecialLayerParam"])==5 && Lst(ld["BigPrizeBoxes"]).Select(b=>N(b["BigPrizeBoxID"])).SequenceEqual([1L,2,3,4,5,6]),
                  "lottery-layer0-in-player-event");
            var q=Send("ApiEquipGachaReq",new(){["EventId"]="g-lottery",["Action"]=4});
            Check(q.Single().ApiName=="ApiEquipGachaAck" && Lst(D(q[0].Fields!["LayerData"])["Boxes"]).Select(Sub).SequenceEqual(boxes.Select(Sub)),"lottery-query-same-seeded-layer");
            Check(N(Send("ApiEquipGachaReq",new(){["EventId"]="g-lottery",["Action"]=1,["DrawBoxAtPos"]=3}).Single().Fields!["Code"])==9040,"lottery-draw-without-prize-9040");
            Check(N(Send("ApiEquipGachaReq",new(){["EventId"]="g-lottery",["Action"]=3,["BigPrizeBoxID"]=5}).Single().Fields!["Code"])==9042,"lottery-special-prize-only-on-special-layer");
            var set=Send("ApiEquipGachaReq",new(){["EventId"]="g-lottery",["Action"]=3,["BigPrizeBoxID"]=2});
            Check(set[^1].ApiName=="ApiEquipGachaAck" && N(D(set[^1].Fields!["LayerData"])["CurrentBigPrizeBoxID"])==2,"lottery-set-big-prize");
            Check(N(Send("ApiEquipGachaReq",new(){["EventId"]="g-lottery",["Action"]=1,["DrawBoxAtPos"]=3}).Single().Fields!["Code"])==9045,"lottery-no-hammer-9045");
            var g0=Gems(C);
            var ex=Send("ApiEquipGachaReq",new(){["EventId"]="g-lottery",["Action"]=6,["ItemExchangeCnt"]=3});
            Check(ex[^1].ApiName=="ApiEquipGachaAck" && N(ex[^1].Fields!["ExchangeTimeLeftCurDay"])==17 && Gems(C)==g0-600 && Item(C,4144)==3,"lottery-exchange-3-hammers-600-gems");
            Check(N(Send("ApiEquipGachaReq",new(){["EventId"]="g-lottery",["Action"]=6,["ItemExchangeCnt"]=18}).Single().Fields!["Code"])==9049,"lottery-exchange-daily-limit");
            var free=Send("ApiPlayerEventLootGetReq",new(){["EventId"]="g-lottery",["TaskId"]=1,["LootType"]=1});
            Check(N(free[^1].Fields!["Code"])==1 && Item(C,4144)==4 && Send("ApiPlayerEventLootGetReq",new(){["EventId"]="g-lottery",["TaskId"]=1,["LootType"]=1}).All(f=>f.ApiName!="ApiGsPlayerEventLootNtf"),"lottery-free-daily-hammer-once");
            var one=Send("ApiEquipGachaReq",new(){["EventId"]="g-lottery",["Action"]=1,["DrawBoxAtPos"]=7});
            var ack=one[^1];var opened=Lst(ack.Fields!["BoxesOpen"]);
            Check(ack.ApiName=="ApiEquipGachaAck" && N(ack.Fields!["Code"])==1 && opened.Count==1 && N(opened[0]["Pos"])==7 && Item(C,4144)==3 && one.Any(f=>f.ApiName=="ApiPlayerEventNtf"),"lottery-draw-one-at-pos-7");
            Check(N(Send("ApiEquipGachaReq",new(){["EventId"]="g-lottery",["Action"]=1,["DrawBoxAtPos"]=7}).Single().Fields!["Code"])==9047,"lottery-same-pos-9047");
            Give(4144,30);
            var all=Send("ApiEquipGachaReq",new(){["EventId"]="g-lottery",["Action"]=2})[^1];
            var allOpened=Lst(all.Fields!["BoxesOpen"]);
            Check(all.Fields!["LayerFinished"] is true && N(allOpened[^1]["ID"])==10000 && N(D(allOpened[^1]["Loot"])["SubType"])==21020 && N(all.Fields!["AutoOpenCnt"])==allOpened.Count &&
                  Item(C,4144)==33-allOpened.Count && Item(C,21020)>=1,"lottery-auto-until-treasure-grants-prize");
            var next=Send("ApiEquipGachaReq",new(){["EventId"]="g-lottery",["Action"]=5})[^1];
            var l1=D(next.Fields!["LayerData"]);
            Check(N(l1["CurrentLayer"])==1 && N(l1["CurrentBigPrizeBoxID"])==-1 && l1["CurrentLayerFinished"] is false && N(Lst(l1["BigPrizeBoxes"])[1]["LeftOpenTimes"])==1,"lottery-next-layer-prize-times-left");
        }
        // ---- D: DiceDungeon (1300..1306, 1305)
        {
            var x=X("g-dice");
            Check(((JsonElement)Custom(x)["MaxRedo"]!).GetInt32()==3 && Lst(x["Turntable"]).Select(t=>N(t["Cycle"])).Distinct().Count()==6,"dice-customdata-and-pools");
            var dg=D(P("g-dice")["DiceGacha"]);
            Check(N(dg["Stage"])==1 && N(dg["Dice1"])==0 && !dg.ContainsKey("Loot") && N(dg["NextGemCost"])==0 && N(dg["ReDoTime"])==1 && Lst(D(dg["StageLoots"])["Loots"]).Count==6,"dice-initial-state");
            var g0=Gems(C);
            var r1=Send("ApiPlayerEventGachaDiceRefreshReq",new(){["EventId"]="g-dice",["TargetServerId"]=1});
            Check(r1.Any(f=>f.ApiName=="ApiPlayerEventGachaDiceNtf" && N(f.Fields!["ReqApi"])==1300) && N(r1[^1].Fields!["Code"])==1 && Gems(C)==g0,"dice-first-refresh-free");
            Send("ApiPlayerEventGachaDiceRefreshReq",new(){["EventId"]="g-dice",["TargetServerId"]=1});
            Check(Gems(C)==g0-100,"dice-second-refresh-100-gems");
            seq=0; g.Random=n=>n==6?2:0; // dice 3+3 = 6, inside [3,11]
            var roll=Send("ApiPlayerEventGachaDiceRollReq",new(){["EventId"]="g-dice",["TargetServerId"]=1});
            var rn=D(roll.Single(f=>f.ApiName=="ApiPlayerEventGachaDiceNtf").Fields!["DiceGacha"]);
            Check(N(rn["Dice1"])==3 && N(rn["Dice2"])==3 && rn.ContainsKey("Loot") && N(rn["NextGemCost"])==0,"dice-roll-win-stage-1");
            Check(N(Send("ApiPlayerEventGachaDiceRollReq",new(){["EventId"]="g-dice",["TargetServerId"]=1}).Single().Fields!["Code"])!=1,"dice-roll-after-win-refused");
            Send("ApiPlayerEventGachaDiceNextReq",new(){["EventId"]="g-dice",["TargetServerId"]=1});
            g.Random=n=>0; // 1+1 = 2, outside [4,10]
            var lose=D(Send("ApiPlayerEventGachaDiceRollReq",new(){["EventId"]="g-dice",["TargetServerId"]=1}).Single(f=>f.ApiName=="ApiPlayerEventGachaDiceNtf").Fields!["DiceGacha"]);
            Check(N(lose["Stage"])==2 && !lose.ContainsKey("Loot") && N(lose["NextGemCost"])==100,"dice-stage-2-fail-retry-cost");
            var g1=Gems(C);g.Random=n=>n==6?3:0; // 4+4 = 8
            var again=D(Send("ApiPlayerEventGachaDiceRollReq",new(){["EventId"]="g-dice",["TargetServerId"]=1}).Single(f=>f.ApiName=="ApiPlayerEventGachaDiceNtf").Fields!["DiceGacha"]);
            Check(again.ContainsKey("Loot") && Gems(C)==g1-100,"dice-roll-again-costs-100-and-wins");
            var stageLoot=D(again["Loot"]);var before=Item(C,(int)N(stageLoot["SubType"]));
            var take=Send("ApiPlayerEventGachaDiceLootReq",new(){["EventId"]="g-dice",["TargetServerId"]=1});
            var tn=take.Single(f=>f.ApiName=="ApiPlayerEventGachaDiceNtf").Fields!;
            Check(N(D(tn["Loot"])["SubType"])==N(stageLoot["SubType"]) && Item(C,(int)N(stageLoot["SubType"]))==before+N(stageLoot["Value"]) && N(D(tn["DiceGacha"])["ReDoTime"])==2 && N(D(tn["DiceGacha"])["Stage"])==1,
                  "dice-loot-grants-item-new-run");
        }
        // ---- E: HeroGacha (8681/8685/8683/1352)
        {
            var x=X("g-hero");
            Check(Lst(x["Turntable"]).Any(t=>N(Lst(t["Loots"])[0]["SubType"])==-1) && Lst(x["Tasks"]).All(t=>N(t["DailyRefresh"])==1),"hero-eventx-selected-placeholder-and-daily-tasks");
            var det=Send("ApiEventHeroGachaDetailReq",new()).Single();
            Check(det.ApiName=="ApiEventHeroGachaDetailAck" && det.Fields!["CanSelect"] is true && N(det.Fields!.GetValueOrDefault("SelectedHeroId"))==0 && Lst2(det.Fields!["HeroIds"]).Count==6,"hero-detail-6-heroes-none-selected");
            Check(N(Send("ApiEventHeroGachaReq",new(){["IsMany"]=false}).Single().Fields!["Code"])==8,"hero-draw-without-selection-refused");
            Check(N(Send("ApiEventHeroGachaSelectReq",new(){["HeroId"]=4})[^1].Fields!["Code"])==1 && N(Send("ApiEventHeroGachaDetailReq",new()).Single().Fields!["SelectedHeroId"])==4,"hero-select-4");
            var pe=P("g-hero");
            Check(D(pe["Turntable"]).ContainsKey("PhaseLootCnt") && Lst(pe["Tasks"]).Count==2,"hero-player-turntable-and-buy-tasks");
            var g0=Gems(C);var c0=Item(C,4478);
            var free=Send("ApiEventSpecialItemBuyReq",new(){["EventId"]="g-hero",["TargetServerId"]=1,["BuyCount"]=1,["FreeBuy"]=true});
            Check(N(free[^1].Fields!["Code"])==1 && Item(C,4478)==c0+1 && Gems(C)==g0,"hero-free-item-daily");
            Check(N(Send("ApiEventSpecialItemBuyReq",new(){["EventId"]="g-hero",["TargetServerId"]=1,["BuyCount"]=1,["FreeBuy"]=true}).Single().Fields!["Code"])==8,"hero-free-item-once");
            Send("ApiEventSpecialItemBuyReq",new(){["EventId"]="g-hero",["TargetServerId"]=1,["BuyCount"]=9});
            Check(Item(C,4478)==c0+10 && Gems(C)==g0-900,"hero-buy-9-items-900-gems");
            seq=0;g.Random=n=>(int)(seq++%n);
            var p0=Item(C,10040);
            var ten=Send("ApiEventHeroGachaReq",new(){["IsMany"]=true});
            var loots=Lst(ten[^1].Fields!["Loots"]);
            Check(ten[^1].ApiName=="ApiEventHeroGachaAck" && loots.Count==10 && Item(C,4478)==c0 && Item(C,10040)==p0+loots.Where(l=>N(l["SubType"])==10040).Sum(l=>N(l["Value"])) &&
                  loots.Any(l=>N(l["SubType"])==10040),"hero-10x-draw-sculptures-of-selected");
            var lacking=Item(C,4478)<10;var tenAgain=Send("ApiEventHeroGachaReq",new(){["IsMany"]=true})[^1];
            Check(!lacking || N(tenAgain.Fields!["Code"])==110,"hero-not-enough-items-refused");
        }
        // ---- F: FortuneCat (1213 -> 1214)
        {
            Check(Lst(X("g-cat")["GachaCats"]).Count==5 && N(D(P("g-cat")["GachaCat"])["CurrentCycle"])==1,"cat-cycles-and-state");
            var g0=Gems(C);g.Random=n=>n-1;
            var c1=Send("ApiPlayerEventGachaCatReq",new(){["EventId"]="g-cat"});
            var ntf=c1.Single(f=>f.ApiName=="ApiPlayerEventGachaCatNtf");
            Check(N(Lst(ntf.Fields!["Loots"])[0]["Value"])==100 && Gems(C)==g0+100 && N(c1[^1].Fields!["Code"])==1,"cat-free-pull-max-win");
            Send("ApiPlayerEventGachaCatReq",new(){["EventId"]="g-cat"});
            Check(Gems(C)==g0+100-100+300 && N(D(P("g-cat")["GachaCat"])["CurrentCycle"])==3,"cat-second-pull-costs-100");
        }
        // ---- G: task board + score chests (facts through the store)
        {
            var bx=X("g-coins");
            Check(Lst(bx["Tasks"]).Count(t=>N(t["DailyRefresh"])==1)==4 && Lst(bx["Tasks"]).Count(t=>N(t["DailyRefresh"])==2)==3,"board-daily-and-weekly-tabs");
            store.RecordLogin(C);
            var t1=Lst(P("g-coins")["Tasks"]).Single(t=>N(t["TaskId"])==1);
            Check(N(t1["TaskStatus"])==-1,"board-login-task-claimable");
            var c0=Item(C,4478);var e0=Item(C,7419);
            Check(N(Send("ApiPlayerEventLootGetReq",new(){["EventId"]="g-coins",["TaskId"]=1,["LootType"]=1})[^1].Fields!["Code"])==1 && Item(C,4478)==c0+1 && Item(C,7419)==e0+2,"board-claim-login-with-treasure-chests");
            Check(N(Lst(P("g-coins")["Tasks"]).Single(t=>N(t["TaskId"])==1)["TaskStatus"])==-2,"board-claimed");
            time.Now=time.Now.AddDays(1);store.RecordLogin(C);
            Check(N(Lst(P("g-coins")["Tasks"]).Single(t=>N(t["TaskId"])==1)["TaskStatus"])==-1,"board-next-day-open-again");
            Check(N(Send("ApiPlayerEventLootGetReq",new(){["EventId"]="g-coins",["TaskId"]=3,["LootType"]=1}).Single().Fields!["Code"])==8,"board-unfinished-refused");
            store.TestFacts=(from,to,who)=>new LocalProgressFact[]{new(0,C,"barbarian",0,5,0,1,store.NowMs-1000),new(0,C,"barbarian",0,12,0,1,store.NowMs-900)}
                .Where(f=>f.OccurredMs>=from && f.OccurredMs<to && (who is null || f.Character==who));
            var ch=P("g-chocolate");
            Check(N(ch["TaskScore"])==35 && N(Lst(ch["Tasks"])[0]["TaskStatus"])==-1 && N(Lst(ch["Tasks"])[1]["TaskStatus"])==35,"score-barbarian-points-10-and-25");
            Check(N(Send("ApiPlayerEventLootGetReq",new(){["EventId"]="g-chocolate",["TaskId"]=1,["LootType"]=1})[^1].Fields!["Code"])==1 &&
                  N(Send("ApiPlayerEventLootGetReq",new(){["EventId"]="g-chocolate",["TaskId"]=2,["LootType"]=1}).Single().Fields!["Code"])==8,"score-chest-1-claimed-chest-2-refused");
            var rank=Send("ApiRankRangeReq",new(){["RankName"]=store.Find("g-chocolate")!.Value.Instance.Def.TotalRankKey,["From"]=1L,["To"]=50L}).Single();
            Check(N(D(rank.Fields!["SelfItem"])["Score"])==35L*10_000_000_000,"score-rank-scaled-1e10");
            store.TestFacts=null;
        }
        // ---- K: TreasureBox (100 chest opening routed to the event wire, 7781 box reward with an empty body)
        {
            var x=X("g-treasure");var cd=Custom(x);
            Check((string)x["EventName"]! =="TreasureBox" && N(x.GetValueOrDefault("KvkHeroSeason"))==0 && Lst(x["Tasks"]).Count==8 &&
                  ((JsonElement)cd["groupId"]!).GetInt32()==1 && ((JsonElement)cd["levelScoreItemId"]!).GetInt32()==4453 && ((JsonElement)cd["boxScoreItemId"]!).GetInt32()==4454,
                  "treasure-eventx-name-season-levels-customdata");
            var tb=D(P("g-treasure")["TreasureBox"]);
            Check(N(tb["NextBoxId"])==7419 && N(tb["NextBoxPoint"])==10 && N(tb["CurBoxPoint"])==10,"treasure-initial-first-box-ready");
            Check(wire.FeedsItem(Req("ApiUseItemReq",new(){["Id"]=7419,["Cnt"]=1L})) && !wire.FeedsItem(Req("ApiUseItemReq",new(){["Id"]=7423,["Cnt"]=1L})),"treasure-chest-routing");
            Give(7419,3);var k0=Item(C,7419);var s0=Item(C,4453);var p0=Item(C,4454);var i2=Item(C,2);
            g.Random=n=>0;
            var open=Send("ApiUseItemReq",new(){["Id"]=7419,["Cnt"]=3L});
            var box=open.Single(f=>f.ApiName=="ApiOpenItemBoxNtf");var bl=Lst(box.Fields!["Loots"]);
            Check(open.Select(f=>f.ApiName).TakeLast(3).SequenceEqual(["ApiOpenItemBoxNtf","ApiPlayerEventNtf","ApiCommAck"]) && N(open[^1].Fields!["Code"])==1 && N(open[^1].Fields!["Api"])==100,
                  "treasure-open-frames-popup-1206-ack");
            Check(N(box.Fields!["SrcItem"])==7419 && bl.Any(l=>N(l["SubType"])==4453 && N(l["Value"])==30) && bl.Any(l=>N(l["SubType"])==4454 && N(l["Value"])==6) &&
                  bl.Any(l=>N(l["SubType"])==2 && N(l["Value"])==3),"treasure-popup-points-and-rewards");
            Check(Item(C,7419)==k0-3 && Item(C,2)==i2+3 && Item(C,4453)==s0 && Item(C,4454)==p0,"treasure-chests-used-points-not-in-bag");
            var pt=P("g-treasure");tb=D(pt["TreasureBox"]);
            Check(N(pt["TaskScore"])==30 && N(tb["CurBoxPoint"])==16 && N(Lst(pt["Tasks"])[0]["TaskStatus"])==30,"treasure-level-and-box-points");
            var bytes=protocol.Frame("ApiClaimEventTreasureBoxReq",new Dictionary<string,object?>());
            Check(protocol.TryDecodeFrame(bytes,out var raw,out _) && raw!.ApiId==7781,"treasure-7781-empty-body-decodes");
            List<VersionedProtocolAdapter.GatewayFrame> Claim7781(){var rr=wire.Handle(raw!,account,C);return Frames(rr.Head.Concat(rr.Tail).ToArray());}
            var k1=Item(C,7419);
            var claim=Claim7781();
            tb=D(P("g-treasure")["TreasureBox"]);
            Check(N(claim[^1].Fields!["Api"])==7781 && N(claim[^1].Fields!["Code"])==1 && Item(C,7419)==k1+1 && N(tb["CurBoxPoint"])==6 && N(tb["NextBoxPoint"])>0,"treasure-7781-box-reward-chest");
            Check(N(Claim7781().Single().Fields!["Code"])==8,"treasure-7781-not-enough-points");
            Check(N(Send("ApiUseItemReq",new(){["Id"]=7419,["Cnt"]=11L}).Single().Fields!["Code"])==4,"treasure-open-more-than-10-refused");
            Give(7419,2);Send("ApiUseItemReq",new(){["Id"]=7419,["Cnt"]=2L});
            var m35=Item(C,35);
            Check(N(Lst(P("g-treasure")["Tasks"])[0]["TaskStatus"])==-1 && N(Send("ApiPlayerEventLootGetReq",new(){["EventId"]="g-treasure",["TaskId"]=1,["LootType"]=1})[^1].Fields!["Code"])==1 &&
                  Item(C,35)==m35+1 && N(Lst(P("g-treasure")["Tasks"])[0]["TaskStatus"])==-2,"treasure-level-1-claimed");
        }
        // ---- H: week B pages
        time.Now=DateTimeOffset.FromUnixTimeMilliseconds(A(170));
        Check(Vis()=="g-cabin,g-civdays,g-clock,g-festival,g-jar,g-mothersday,g-pintu,g-puzzle","calendar-week-b");
        // PuzzleBox (5000)
        {
            var x=X("g-puzzle");var cd=Custom(x);
            Check(((JsonElement)cd["LuckyValueBasic"]!).GetInt32()==50 && Lst(x["Turntable"]).Count(t=>N(t["Cycle"])==192060701)==15 && Lst(x["Turntable"]).Count(t=>N(t["Cycle"])==192060703)==1,"puzzle-customdata-and-pools");
            var mg=D(P("g-puzzle")["MaterialGacha"]);
            Check(mg["EventStarted"] is false && D(mg["BigPrizeBoxes"]).ContainsKey("Loot") && Lst(mg["Boxes"]).Count==16 && N(mg["FreeTimeLeft"])==1,"puzzle-initial-state-one-free-draw");
            g.Random=n=>n-1; // big prize on draw 16 (last bigAt weight)
            var st=Send("ApiEquipMaterialGachaReq",new(){["EventId"]="g-puzzle",["Action"]=3})[^1];
            Check(D(st.Fields!["LayerData"])["EventStarted"] is true,"puzzle-start");
            g.Random=n=>0;
            var d1=Send("ApiEquipMaterialGachaReq",new(){["EventId"]="g-puzzle",["Action"]=1,["DrawBoxAtPos"]=0})[^1];
            Check(N(d1.Fields!["CostFreeTime"])==1 && N(Lst(d1.Fields!["BoxesOpen"])[0]["Pos"])==0 && N(D(d1.Fields!["LayerData"])["Luck"])==50,"puzzle-free-draw-luck-50");
            Check(N(Send("ApiEquipMaterialGachaReq",new(){["EventId"]="g-puzzle",["Action"]=1,["DrawBoxAtPos"]=1}).Single().Fields!["Code"])==9703,"puzzle-no-draw-item-9703");
            var g0=Gems(C);
            Send("ApiEquipMaterialGachaReq",new(){["EventId"]="g-puzzle",["Action"]=7,["ItemExchangeCnt"]=20});
            Check(Item(C,4244)==20 && Gems(C)==g0-4000,"puzzle-exchange-20");
            var auto=Send("ApiEquipMaterialGachaReq",new(){["EventId"]="g-puzzle",["Action"]=2})[^1];
            var ld=D(auto.Fields!["LayerData"]);
            Check(auto.Fields!["LayerFinished"] is true && Lst(auto.Fields!.GetValueOrDefault("BoxesAfterFinalPrize")).Count+Lst(auto.Fields!["BoxesOpen"]).Count==15 && Item(C,21010)>=1,"puzzle-auto-finds-big-prize-rest-free");
            Check(N(ld["TotalDrawCnt"])==Lst(auto.Fields!["BoxesOpen"]).Count && Item(C,4244)==20-Lst(auto.Fields!["BoxesOpen"]).Count,"puzzle-draw-items-counted");
            var nx=Send("ApiEquipMaterialGachaReq",new(){["EventId"]="g-puzzle",["Action"]=6})[^1];
            Check(N(D(nx.Fields!["LayerData"])["CurrentLayer"])==2 && D(nx.Fields!["LayerData"])["CurrentLayerFinished"] is false,"puzzle-next-layer");
        }
        // ClockGacha (1348/1349/1352/1205/1398)
        {
            var x=X("g-clock");
            Check(((JsonElement)Custom(x)["TicketItem"]!).GetInt32()==4230 && ((JsonElement)Custom(x)["Buy"]!).GetProperty("RecordTaskId").ValueKind==JsonValueKind.Number && Lst(x["Tasks"]).All(t=>N(t["TaskID"])>=10) && Lst(x["Exchanges"]).Count==1,"clock-customdata-chests-exchange");
            var cg=D(P("g-clock")["ClockGacha"]);
            Check(Lst(cg["Slots"]).Count==12 && Lst(cg["Slots"]).All(s=>s.ContainsKey("RemainNum")) && N(cg["BigTotal"])==4,"clock-player-slots");
            var norm=Send("ApiClockGachaDoRollReq",new(){["EventId"]="g-clock",["PerRoll"]=3}).Single();
            Check(norm.ApiName=="ApiClockGachaDoRollAck" && N(norm.Fields!["Code"])==110 && N(norm.Fields!["FakeRoll"])==3,"clock-no-tickets-typed-refusal");
            var g0=Gems(C);
            var buy=Send("ApiEventSpecialItemBuyReq",new(){["EventId"]="g-clock",["TargetServerId"]=1,["BuyCount"]=5,["Discount"]=true});
            Check(N(buy[^1].Fields!["Code"])==1 && Item(C,4230)==5 && Gems(C)==g0-250,"clock-discount-buy-5");
            Check(N(Send("ApiEventSpecialItemBuyReq",new(){["EventId"]="g-clock",["TargetServerId"]=1,["BuyCount"]=1,["Discount"]=true}).Single().Fields!["Code"])==8,"clock-discount-limit");
            Send("ApiEventSpecialItemBuyReq",new(){["EventId"]="g-clock",["TargetServerId"]=1,["BuyCount"]=50});
            Check(Item(C,4230)==55,"clock-buy-50");
            Check(N(Send("ApiClockGachaSetPerRollReq",new(){["EventId"]="g-clock",["PerRoll"]=5})[^1].Fields!["Code"])==1 && N(D(P("g-clock")["ClockGacha"])["TimesPerRoll"])==5,"clock-per-roll-5");
            g.Random=n=>0;
            var roll=Send("ApiClockGachaDoRollReq",new(){["EventId"]="g-clock",["PerRoll"]=5})[^1];
            var clock=D(roll.Fields!["Clock"]);
            Check(N(roll.Fields!["RealRoll"])==5 && N(roll.Fields!["FakeRoll"])==0 && Lst(D(roll.Fields!["Loots"])["Loots"]).Count==5 && Item(C,4230)==50 &&
                  Lst(clock["Slots"]).Sum(s=>Lst2(s.GetValueOrDefault("LastHitsPos")).Count)==5 && N(clock["TotalGot"])==5,"clock-roll-5");
            var guard=0;
            while(N(D(P("g-clock")["ClockGacha"])["BigGot"])<4 && guard++<20)Send("ApiClockGachaDoRollReq",new(){["EventId"]="g-clock",["PerRoll"]=5});
            var cs=D(P("g-clock")["ClockGacha"]);
            Check(N(cs["BigGot"])==4 && N(Send("ApiClockGachaDoRollReq",new(){["EventId"]="g-clock",["PerRoll"]=1}).Single().Fields!["Code"])==8,"clock-round-finished-no-more-rolls");
            var got=N(cs["TotalGot"]);var left=Item(C,4230);Give(4230,3);var tickets=Item(C,4230);
            Check(got==55-left && Lst(P("g-clock")["Tasks"]).Single(t=>N(t["TaskId"])==10)["TaskStatus"] is var st && N(st)==-1,"clock-chest-10-claimable");
            var multi=Send("ApiPlayerEventMultiLootGetReq",new(){["EventId"]="g-clock",["TaskList"]=new List<object?>{10,11},["LootType"]=1});
            Check(multi[^1].ApiName=="ApiPlayerEventMultiLootGetAck" && N(Lst(P("g-clock")["Tasks"]).Single(t=>N(t["TaskId"])==10)["TaskStatus"])==-2,"clock-chests-claimed-1398");
            var conv=Send("ApiPlayerEventExchangeReq",new(){["EventId"]="g-clock",["ExchangeId"]=1,["Cnt"]=(int)tickets});
            Check(N(conv[^1].Fields!["Code"])==1 && Item(C,4230)==0 && Item(C,4241)>=tickets,"clock-leftover-tickets-converted");
        }
        // EquipmentJar2 (1298/1216/1218)
        {
            var x=X("g-jar");var tt=Lst(x["Turntable"]);
            Check(tt.Count(t=>N(t["Cycle"])==99)==4 && tt.Count(t=>t["BeSelect"] is true)==1 && tt.All(t=>t.ContainsKey("OptionalParam")) && Custom(x).ContainsKey("showBP"),"jar-eventx-choices-selectable");
            Check(N(Send("ApiPlayerEventGachaTurntableReq",new(){["EventId"]="g-jar",["Time5s"]=false}).Single().Fields!["Code"])==8010,"jar-draw-without-choice-8010");
            var sel=Send("ApiEquipmentJarSelectReq",new(){["EventId"]="g-jar",["Selects"]=new List<object?>{new Dictionary<string,object?>{["TargetGachaId"]=8,["SelectGachaId"]=101}}});
            Check(N(sel[^1].Fields!["Code"])==1 && N(Lst(D(P("g-jar")["Turntable"])["Selects"]).Single()["SelectGachaId"])==101,"jar-select-choice-101");
            var g0=Gems(C);g.Random=n=>n-1; // last weight = selectable slot
            var spin=Send("ApiPlayerEventGachaTurntableReq",new(){["EventId"]="g-jar",["Time5s"]=false});
            var ntf=spin.Single(f=>f.ApiName=="ApiPlayerEventGachaTurntableNtf");
            Check(N(Lst(Lst(ntf.Fields!["LootsArray"])[0]["Loots"])[0]["SubType"])==21020 && Gems(C)==g0 && N(spin[^1].Fields!["Code"])==1,"jar-free-spin-hits-chosen-blueprint");
            var five=Send("ApiPlayerEventGachaTurntableReq",new(){["EventId"]="g-jar",["Time5s"]=true});
            Check(Lst(five.Single(f=>f.ApiName=="ApiPlayerEventGachaTurntableNtf").Fields!["LootsArray"]).Count==5 && Gems(C)==g0-1350,"jar-5x-1350-gems");
            Check(N(Send("ApiPlayerEventGachaTurntablePhaseLootReq",new(){["EventId"]="g-jar",["PhaseLoot"]=2}).Single().Fields!["Code"])==8,"jar-phase-needs-10-draws");
            for(var n=0;n<1;n++)Send("ApiPlayerEventGachaTurntableReq",new(){["EventId"]="g-jar",["Time5s"]=true});
            var ph=Send("ApiPlayerEventGachaTurntablePhaseLootReq",new(){["EventId"]="g-jar",["PhaseLoot"]=2});
            Check(N(ph[^1].Fields!["Code"])==1 && (string)D(P("g-jar")["Turntable"])["PhaseLootCnt"]! =="1|0|0","jar-phase-1-claimed");
        }
        // MagicCabin (wheel engine, EventName routing) and festival board
        {
            var x=X("g-cabin");
            Check((string)x["EventName"]! =="MagicCabin" && Lst(x["Turntable"]).Count(t=>N(t["Cycle"])==1)==12,"cabin-wheel-12-slots");
            var spin=Send("ApiPlayerEventGachaTurntableReq",new(){["EventId"]="g-cabin",["Time5s"]=false});
            Check((string)spin.Single(f=>f.ApiName=="ApiPlayerEventGachaTurntableNtf").Fields!["EventName"]! =="MagicCabin","cabin-1217-eventname-magiccabin");
            Check(Lst(X("g-festival")["Tasks"]).Any(t=>N(t["DailyRefresh"])==2),"festival-weekly-tasks");
        }
        // Puzzle (Pintu: 1239 tickets, 1238 start/finish/interrupt) and CivilizationFiveDay (ORDER_BY_DAY_3)
        {
            var x=X("g-pintu");var tasks=Lst(x["Tasks"]);
            var ids=tasks.Select(t=>N(t["TaskID"])).ToHashSet();
            Check(new long[]{1,2,3,4,5,6,10,11,12,13,20,21,22,23,30,31,32,33}.All(ids.Contains) && tasks.All(t=>Lst(t["Loots"]).Count>0) &&
                  Lst(x["TaskGroups"]).Select(t=>N(t.GetValueOrDefault("StartTime"))).SequenceEqual([0L,1,2]) && Lst(x["TaskGroups"]).All(t=>N(t["EndTime"])==7),"pintu-tasks-and-groups-in-day-units");
            var ct=((JsonElement)Custom(x)["task"]!).EnumerateArray().ToArray();
            Check(ct.Length==9 && ct.All(t=>t.GetProperty("MissionId").GetInt32() is >=1 and <=21 && LocalEventGacha.PuzzleImages.Contains(t.GetProperty("image").GetString()!)),"pintu-customdata-missions-full-size-images");
            Check(N(tasks.Single(t=>N(t["TaskID"])==11)["Value"])==43200-180,"pintu-level-value-is-43200-minus-target");
            store.RecordLogin(C);
            var t0=Item(C,289);
            Check(N(Send("ApiPlayerEventLootGetReq",new(){["EventId"]="g-pintu",["TaskId"]=2,["LootType"]=1})[^1].Fields!["Code"])==1 && Item(C,289)==t0+2,"pintu-quest-login-2-pieces");
            Check(N(Send("ApiPlayerEventPintuActiveReq",new(){["EventId"]="g-pintu",["Key"]=20,["ItemId"]=289,["ItemCnt"]=2}).Single().Fields!["Code"])==8,"pintu-puzzle-2-locked-day-1");
            var act=Send("ApiPlayerEventPintuActiveReq",new(){["EventId"]="g-pintu",["Key"]=10,["ItemId"]=289,["ItemCnt"]=1});
            Check(act.Select(f=>f.ApiName).TakeLast(2).SequenceEqual(["ApiPlayerEventNtf","ApiCommAck"]) && N(act[^1].Fields!["Code"])==1 && Item(C,289)==t0+1 &&
                  N(Lst(P("g-pintu")["Tasks"]).Single(t=>N(t["TaskId"])==10)["TaskStatus"])==-1,"pintu-ticket-paid");
            Check(N(Send("ApiPlayerEventPintuActiveReq",new(){["EventId"]="g-pintu",["Key"]=10,["ItemId"]=289,["ItemCnt"]=1}).Single().Fields!["Code"])==8,"pintu-ticket-once");
            Dictionary<string,object?> Play(int key,long seconds,bool start=false,int star=0)=>new(){["EventId"]="g-pintu",["Key"]=key,["Seconds"]=seconds,["Star"]=star,["IsStart"]=start};
            Check(N(Send("ApiPlayerEventPintuReq",Play(11,100)).Single().Fields!["Code"])==8,"pintu-finish-without-start-refused");
            Check(N(Send("ApiPlayerEventPintuReq",Play(12,0,true)).Single().Fields!["Code"])==8,"pintu-level-2-locked");
            Check(N(Send("ApiPlayerEventPintuReq",Play(11,0,true))[^1].Fields!["Code"])==1,"pintu-start-level-1");
            var slow=Send("ApiPlayerEventPintuReq",Play(11,200));var ps=Lst(P("g-pintu")["Tasks"]);
            Check(N(slow[^1].Fields!["Code"])==1 && N(ps.Single(t=>N(t["TaskId"])==11)["TaskStatus"])==0 && N(ps.Single(t=>N(t["TaskId"])==111)["TaskStatus"])==43200-200,"pintu-too-slow-best-time-kept");
            Send("ApiPlayerEventPintuReq",Play(11,0,true));var m35=Item(C,35);
            var win=Send("ApiPlayerEventPintuReq",Play(11,100));ps=Lst(P("g-pintu")["Tasks"]);
            Check(win.Select(f=>f.ApiName).TakeLast(2).SequenceEqual(["ApiPlayerEventNtf","ApiCommAck"]) && N(win[^1].Fields!["Code"])==1 && Item(C,35)==m35+1 &&
                  N(ps.Single(t=>N(t["TaskId"])==11)["TaskStatus"])==-2 && N(ps.Single(t=>N(t["TaskId"])==111)["TaskStatus"])==43200-100,"pintu-solved-reward-1206-before-ack");
            Check(N(Send("ApiPlayerEventPintuReq",Play(12,0,true))[^1].Fields!["Code"])==1 && N(Send("ApiPlayerEventPintuReq",Play(12,30,false,-1))[^1].Fields!["Code"])==1 &&
                  N(Send("ApiPlayerEventPintuReq",Play(12,30)).Single().Fields!["Code"])==8,"pintu-interrupt-clears-start");
            Check(N(Send("ApiPlayerEventLootGetReq",new(){["EventId"]="g-pintu",["TaskId"]=1,["LootType"]=1}).Single().Fields!["Code"])==8,"pintu-final-chest-needs-all-puzzles");
        }
        {
            var x=X("g-civdays");var cg=Lst(x["TaskGroups"]);
            Check(cg.Count==11 && N(cg[0]["TaskGroupID"])==1 && Enumerable.Range(1,10).All(k=>N(cg[k]["TaskGroupID"])==(k+1)/2*10+(k-1)%2+1) &&
                  cg.All(t=>N(t["EndTime"])-N(t.GetValueOrDefault("StartTime"))!=1) && Lst(x["Tasks"]).Count(t=>N(t["GroupId"])==1)==5 && Lst(x["Tasks"]).All(t=>t["LC_Title_Params"] is string),
                  "civ-11-groups-chests-1-5");
            var cd=Custom(x);
            Check(((JsonElement)cd["score"]!).GetInt32()==4011 && cd.ContainsKey("dayTextColorSelect") && cd.ContainsKey("dayTextColorUnSelect"),"civ-customdata-score-colors");
            Check(Lst(x["Tasks"]).Where(t=>N(t["GroupId"])==1).All(t=>N(t["Value"]) is >0 and <100),"civ-chest-thresholds-two-digits");
            store.TestFacts=(from,to,who)=>new LocalProgressFact[]{new(0,C,"train",1,1,0,50,store.NowMs-1000)}.Where(f=>f.OccurredMs>=from && f.OccurredMs<to && (who is null || f.Character==who));
            var pc=P("g-civdays");var ids=Lst(pc["Tasks"]).Select(t=>N(t["TaskId"])).ToArray();
            Check(ids.Order().SequenceEqual([1L,2,3,4,5,101,102]),"civ-day-1-tasks-and-chests-only");
            Check(N(Send("ApiPlayerEventLootGetReq",new(){["EventId"]="g-civdays",["TaskId"]=102,["LootType"]=1})[^1].Fields!["Code"])==1 && N(P("g-civdays")["TaskScore"])==10,"civ-claim-train-score-10");
            Check(N(Send("ApiPlayerEventLootGetReq",new(){["EventId"]="g-civdays",["TaskId"]=1,["LootType"]=1}).Single().Fields!["Code"])==8,"civ-chest-1-needs-20");
            Check(N(Send("ApiPlayerEventLootGetReq",new(){["EventId"]="g-civdays",["TaskId"]=103,["LootType"]=1}).Single().Fields!["Code"])==8,"civ-day-2-task-refused-on-day-1");
            store.TestFacts=null;
            store.RecordLogin(C);
            Check(N(Send("ApiPlayerEventLootGetReq",new(){["EventId"]="g-civdays",["TaskId"]=101,["LootType"]=1})[^1].Fields!["Code"])==1,"civ-claim-login");
            var pc2=P("g-civdays");var m35=Item(C,35);
            Check(N(pc2["TaskScore"])==20 && N(Lst(pc2["Tasks"]).Single(t=>N(t["TaskId"])==1)["TaskStatus"])==-1 &&
                  N(Send("ApiPlayerEventLootGetReq",new(){["EventId"]="g-civdays",["TaskId"]=1,["LootType"]=1})[^1].Fields!["Code"])==1 && Item(C,35)==m35+1,"civ-chest-1-at-score-20");
            time.Now=time.Now.AddDays(1);
            Check(Lst(P("g-civdays")["Tasks"]).Select(t=>N(t["TaskId"])).Contains(103),"civ-day-2-tasks-appear");
            time.Now=DateTimeOffset.FromUnixTimeMilliseconds(A(170));
        }
        // ---- J: week 3 (Bingo, five days, fireworks, lanterns) and week 4 (fireworks new, blind box) of the 28-day page rotation
        void Basics()
        {
            foreach(var id in store.Visible().Select(v=>v.Def.Id).Where(id=>id.StartsWith("g-",StringComparison.Ordinal)))
            {
                var x=X(id);var c=D(x["Const"]);
                Check(N(x["TargetServerId"])==1 && !string.IsNullOrEmpty(c["MainName"] as string) && !string.IsNullOrEmpty(c["Info"] as string) && x["PreWeekShowX"] is true,id+"-eventx-basics");
            }
        }
        time.Now=DateTimeOffset.FromUnixTimeMilliseconds(A(338));
        Check(Vis()=="g-bingo,g-christmas,g-days,g-fireworks,g-kongming,g-plant,g-turkey","calendar-week-3");
        Basics();
        {
            var x=X("g-bingo");
            Check(Lst(x["Tasks"]).Count==24 && ((string)Lst(x["Tasks"])[0]["LC_Title"]!).Split(':').Length==3 && N(x["OnlineTime"])>0,"bingo-16-cells-8-lines-icon-name-desc");
            var b0=D(P("g-bingo")["Bingo"]);
            Check(Lst2(b0.GetValueOrDefault("LinesUnlocked")).Count==0 && Lst(P("g-bingo")["Tasks"]).Count==24,"bingo-player-state-all-tasks");
            store.TestFacts=(from,to,who)=>new LocalProgressFact[]{new(0,C,"train",1,1,0,100,store.NowMs-1000),new(0,C,"barbarian",0,5,0,2,store.NowMs-1000),
                new(0,C,"collect",1,0,0,20000,store.NowMs-1000),new(0,C,"gather",1,1,0,20000,store.NowMs-1000)}.Where(f=>f.OccurredMs>=from && f.OccurredMs<to && (who is null || f.Character==who));
            Check(N(Send("ApiPlayerEventLootGetReq",new(){["EventId"]="g-bingo",["TaskId"]=10001,["LootType"]=1}).Single().Fields!["Code"])==8,"bingo-line-before-cells-refused");
            var m0=Item(C,4025);
            foreach(var cell in new[]{1,2,3,4})Check(N(Send("ApiPlayerEventLootGetReq",new(){["EventId"]="g-bingo",["TaskId"]=cell,["LootType"]=1})[^1].Fields!["Code"])==1,"bingo-cell-"+cell+"-claimed");
            Check(Item(C,4025)==m0+2,"bingo-cell-loot-lantern-material");
            var pb=P("g-bingo");
            Check(Lst2(D(pb["Bingo"])["LinesUnlocked"]).Select(N).SequenceEqual([0L]) && N(Lst(pb["Tasks"]).Single(t=>N(t["TaskId"])==10001)["TaskStatus"])==-1,"bingo-row-1-unlocked-line-0");
            var g36=Item(C,36);
            Check(N(Send("ApiPlayerEventLootGetReq",new(){["EventId"]="g-bingo",["TaskId"]=10001,["LootType"]=1})[^1].Fields!["Code"])==1 && Item(C,36)==g36+2,"bingo-line-reward");
            Check(N(Send("ApiPlayerEventLootGetReq",new(){["EventId"]="g-bingo",["TaskId"]=5,["LootType"]=1}).Single().Fields!["Code"])==8,"bingo-unfinished-cell-refused");
            store.TestFacts=null;
        }
        {
            var x=X("g-days");
            Check(Lst(x["TaskGroups"]).Count==15 && Enumerable.Range(1,5).All(dd=>Lst(x["TaskGroups"]).Count(g=>N(g["Day"])==dd)==3) && Lst(x["Tasks"]).All(t=>N(t["GroupId"])>0) &&
                  ((string)D(x["Const"])["TaskCntLoot"]!).StartsWith("[{res,1,5000}",StringComparison.Ordinal),"days-groups-tasks-chest-loot");
            store.TestFacts=(from,to,who)=>new LocalProgressFact[]{new(0,C,"research",101,1,0,1,store.NowMs-1000)}.Where(f=>f.OccurredMs>=from && f.OccurredMs<to && (who is null || f.Character==who));
            var pd=P("g-days");
            Check(Lst(pd["Tasks"]).Count==15 && N(Lst(pd["Tasks"]).Single(t=>N(t["TaskId"])==2)["TaskStatus"])==-1 && N(pd.GetValueOrDefault("TaskLootStatus"))==0,"days-research-task-claimable");
            Check(N(Send("ApiPlayerEventLootGetReq",new(){["EventId"]="g-days",["TaskId"]=2,["LootType"]=1})[^1].Fields!["Code"])==1,"days-task-claimed");
            Check(N(Send("ApiPlayerEventLootGetReq",new(){["EventId"]="g-days",["LootType"]=2}).Single().Fields!["Code"])==8,"days-chest-only-after-end");
            store.TestFacts=null;
        }
        {
            var x=X("g-fireworks");
            Check(((JsonElement)Custom(x)["fireWorkItemId"]!).GetInt32()==5002 && N(Lst(x["Tasks"])[0]["DailyRefresh"])==1,"fireworks-customdata-and-counter-task");
            var g0=Gems(C);var f0=Item(C,5002);
            Check(N(Send("ApiEventSpecialItemBuyReq",new(){["EventId"]="g-fireworks",["TargetServerId"]=1,["BuyCount"]=3})[^1].Fields!["Code"])==1 && Gems(C)==g0-600 && Item(C,5002)==f0+3 &&
                  N(Lst(P("g-fireworks")["Tasks"])[0]["TaskStatus"])==3,"fireworks-buy-3");
            var food=(long)Sql("SELECT amount FROM resources WHERE character_id=1 AND kind='food'")!;
            var open=Send("ApiOpenFireworksReq",new(){["Id"]=5002,["Cnt"]=2});
            var ack=open[^1];var loots=Lst(ack.Fields!["Loots"]);
            Check(ack.ApiName=="ApiOpenFireworksAck" && N(ack.Fields!["SrcItem"])==5002 && N(loots[0]["Type"])==2 && Item(C,5002)==f0+1 &&
                  (long)Sql("SELECT amount FROM resources WHERE character_id=1 AND kind='food'")! ==food+20000,"fireworks-open-2-contents-item-first");
            Check(N(Send("ApiOpenFireworksReq",new(){["Id"]=5002,["Cnt"]=5}).Single().Fields!["Code"])==121,"fireworks-not-enough");
        }
        {
            Give(4025,1);Give(4026,1);Give(4028,1);
            var x=Send("ApiPlayerEventExchangeReq",new(){["EventId"]="g-kongming",["ExchangeId"]=1,["Cnt"]=1});
            Check(N(x[^1].Fields!["Code"])==1 && Item(C,5004)>=1,"kongming-make-lantern-5004");
            var l0=Item(C,5004);
            var rel=Send("ApiOpenFireworksReq",new(){["Id"]=5004,["Cnt"]=1})[^1];
            Check(rel.ApiName=="ApiOpenFireworksAck" && Item(C,5004)==l0-1,"kongming-release-lantern");
        }

        {
            // Feed pages: ApiUseItemReq 100 of the page's feed item is taken by the event wire only while the page is active.
            Check(wire.FeedsItem(Req("ApiUseItemReq",new(){["Id"]=4065,["Cnt"]=1L})) && !wire.FeedsItem(Req("ApiUseItemReq",new(){["Id"]=34,["Cnt"]=1L})) &&
                  !wire.FeedsItem(Req("ApiUseItemReq",new(){["Id"]=4066,["Cnt"]=1L})),"feed-routing-only-active-page-items");
            var x=X("g-plant");
            Check(Lst(x["Tasks"]).Count==10 && Lst(x["Tasks"]).All(t=>Lst(t.GetValueOrDefault("AddtionLoots")).Count==2) && ((JsonElement)Custom(x)["AddLootUnlock"]!).GetProperty("value").GetInt32()==500,
                  "plant-levels-bonus-column-unlock-price");
            Give(4065,20);var feed0=Item(C,4065);
            var feed=Send("ApiUseItemReq",new(){["Id"]=4065,["Cnt"]=5L});
            var pp=P("g-plant");
            Check(N(feed[^1].Fields!["Code"])==1 && Item(C,4065)==feed0-5 && N(pp["TaskScore"])==50 && N(Lst(pp["Tasks"])[0]["TaskStatus"])==-1 && pp["AddtionLootUnlock"] is not true,"plant-feed-5-score-50-level-1");
            var b0=Item(C,419);
            Check(N(Send("ApiPlayerEventLootGetReq",new(){["EventId"]="g-plant",["TaskId"]=1,["LootType"]=1})[^1].Fields!["Code"])==1 && Item(C,419)==b0,"plant-level-1-without-bonus");
            var g0=Gems(C);
            Check(N(Send("ApiPlayerEventAddtionLootUnlockReq",new(){["EventId"]="g-plant"})[^1].Fields!["Code"])==1 && Gems(C)==g0-500 && Item(C,419)==b0+2 &&
                  P("g-plant")["AddtionLootUnlock"] is true,"plant-bonus-unlock-500-gems-retroactive");
            Check(N(Send("ApiUseItemReq",new(){["Id"]=4065,["Cnt"]=99L}).Single().Fields!["Code"])==121,"plant-feed-not-enough-items");
            Give(271,10);
            Send("ApiUseItemReq",new(){["Id"]=271,["Cnt"]=5L});
            var pc=P("g-christmas");var c0=Item(C,4144);
            Check(pc["AddtionLootUnlock"] is true && N(Send("ApiPlayerEventLootGetReq",new(){["EventId"]="g-christmas",["TaskId"]=1,["LootType"]=1})[^1].Fields!["Code"])==1 && Item(C,4144)==c0+1,
                  "christmas-bonus-column-always-unlocked");
            Check(Lst(X("g-turkey")["Tasks"]).Count==20 && Lst(X("g-turkey")["Exchanges"]).Count==1,"turkey-20-levels-exchange");
        }
        time.Now=DateTimeOffset.FromUnixTimeMilliseconds(A(460));
        {
            var pd=P("g-days");var f0=(long)Sql("SELECT amount FROM resources WHERE character_id=1 AND kind='food'")!;
            Check(N(Send("ApiPlayerEventLootGetReq",new(){["EventId"]="g-days",["LootType"]=2})[^1].Fields!["Code"])==1 &&
                  (long)Sql("SELECT amount FROM resources WHERE character_id=1 AND kind='food'")! ==f0+5000 && N(P("g-days")["TaskLootStatus"])==1,"days-chest-after-end-1-claimed-task");
        }
        time.Now=DateTimeOffset.FromUnixTimeMilliseconds(A(506));
        Check(Vis()=="g-blindbox,g-daynew,g-fireworks2,g-greek,g-monopoly,g-redpacket,g-talent,g-valentine,g-warbook","calendar-week-4");
        Basics();
        {
            var sh=Send("ApiBlindBoxShuffleReq",new(){["Items"]=new List<object?>{1,2,3,4,5,6,7,8}}).Single();
            Check(sh.ApiName=="ApiBlindBoxShuffleAck" && Lst2(sh.Fields!["Items"]).Select(N).Order().SequenceEqual([1L,2,3,4,5,6,7,8]),"blindbox-shuffle-permutation");
            var x=X("g-blindbox");
            Check(Lst(x["Exchanges"]).Count==8 && ((JsonElement)Custom(x)["CountTaskId"]!).GetInt32()==2,"blindbox-exchanges-and-customdata");
            var o=Send("ApiPlayerEventExchangeReq",new(){["EventId"]="g-blindbox",["ExchangeId"]=3,["Cnt"]=1});
            Check(N(o[^1].Fields!["Code"])==1 && N(Lst(P("g-blindbox")["Exchanges"]).Single(e=>N(e["ExchangeId"])==3)["Cnt"])==1 &&
                  N(Lst(P("g-blindbox")["Tasks"]).Single(t=>N(t["TaskId"])==2)["TaskStatus"])==1,"blindbox-open-box-3");
            Check(N(Send("ApiPlayerEventExchangeReq",new(){["EventId"]="g-blindbox",["ExchangeId"]=5,["Cnt"]=1}).Single().Fields!["Code"])==8,"blindbox-no-opening-left");
            store.RecordLogin(C);
            Check(N(Send("ApiPlayerEventLootGetReq",new(){["EventId"]="g-blindbox",["TaskId"]=3,["LootType"]=1})[^1].Fields!["Code"])==1,"blindbox-extra-task-claimed");
            Check(N(Send("ApiPlayerEventExchangeReq",new(){["EventId"]="g-blindbox",["ExchangeId"]=5,["Cnt"]=1})[^1].Fields!["Code"])==1 &&
                  N(Send("ApiPlayerEventExchangeReq",new(){["EventId"]="g-blindbox",["ExchangeId"]=3,["Cnt"]=1}).Single().Fields!["Code"])==8,"blindbox-extra-opening-and-no-reopen");
        }
        {
            var pg=P("g-greek");
            Check(pg["Addtion2LootUnlock"] is true && Lst(X("g-greek")["Tasks"]).All(t=>Lst(t.GetValueOrDefault("Addtion2Loots")).Count==1),"greek-premium-column-free");
            Give(4297,10);Send("ApiUseItemReq",new(){["Id"]=4297,["Cnt"]=5L});
            var m0=Item(C,425);
            Check(N(Send("ApiPlayerEventLootGetReq",new(){["EventId"]="g-greek",["TaskId"]=1,["LootType"]=1})[^1].Fields!["Code"])==1 && Item(C,425)==m0+1,"greek-claim-includes-premium");
            Check(!wire.FeedsItem(Req("ApiUseItemReq",new(){["Id"]=4065,["Cnt"]=1L})),"feed-page-of-other-week-not-routed");
        }
        {
            // WarBookGacha (rest-b13-events): CustomData with DrawLimit, Const colours, PlayerEvent.WarBookGacha present; without the
            // war-book store (formation.warBookRest off in this check) 5170 is refused with CommAck 306 instead of failing.
            var x=X("g-warbook");var cd=Custom(x);var c=D(x["Const"]);
            Check(((JsonElement)cd["DrawLimit"]!).GetInt32()==300 && ((JsonElement)cd["DrawItemID"]!).GetInt32()==4274 && ((JsonElement)cd["EventGemCostPerItem"]!).GetInt32()==200 &&
                  c["MainNameColor"] is string && c["SubNameColor"] is string && x["EventName"] as string=="WarBookGacha","warbook-eventx-customdata-and-colours");
            var wb=D(P("g-warbook")["WarBookGacha"]);
            Check(N(wb["TotalDrawCnt"])==0 && N(wb["SelectedFormationId"])==0 && N(wb["ExchangeTimeLeft"])==20,"warbook-playerevent-field-62");
            if(LocalWarBookRest.Current is null)
                Check(N(Send("ApiWarBookGachaReq",new(){["EventId"]="g-warbook",["Action"]=1}).Single().Fields!["Code"])==306,"warbook-5170-without-war-book-store-306");
            // TalentConversion: CustomData GemCostByType "1".."7" + TaskId, task Value = limit, player task status 0.
            var t=X("g-talent");var tc=Custom(t);
            Check(((JsonElement)tc["GemCostByType"]!).EnumerateObject().Count()==7 && ((JsonElement)tc["TaskId"]!).GetInt32()==1 &&
                  N(Lst(t["Tasks"]).Single()["TaskID"])==1 && N(Lst(t["Tasks"]).Single()["Value"])==3,"talent-eventx-customdata-and-task");
            Check(N(Lst(P("g-talent")["Tasks"]).Single(k=>N(k["TaskId"])==1)["TaskStatus"])==0,"talent-player-task-0");
            var cost=Send("ApiTransferTalentCalcGemCostReq",new(){["EquipIds"]=new List<object?>{"none"}}).Single();
            Check(cost.ApiName=="ApiTransferTalentCalcGemCostAck" && Lst2(cost.Fields!.GetValueOrDefault("EquipGemCosts")).Count==0,"talent-1997-unknown-equipment-empty");
            Check(N(Send("ApiTransferTalentReq",new(){["EquipId"]="none",["NewTalentTree"]=2}).Single().Fields!["Code"])==LocalEventStore.BadParam,"talent-1996-unknown-equipment-badparam");
            // Positive path: a legendary weapon 20134 with the archer tree (equipment table as the equipment store creates it).
            LocalEquipmentStore.InitializeSchema(connection);
            Sql("INSERT INTO local_equipment_items(character_id,equip_id,cfg_id,talent_tree,refine_times,refine_count,awake_level,hero_id,slot,created_ms,operation_key) VALUES(1,'20134_900001',20134,2,0,0,0,NULL,NULL,0,'event-check-talent') ON CONFLICT DO NOTHING");
            LocalEventGacha.TestEquipmentInfo=e=>e==20134?(5,1):null;
            try
            {
                var tc2=Send("ApiTransferTalentCalcGemCostReq",new(){["EquipIds"]=new List<object?>{"20134_900001"}}).Single();
                Check(N(D(Lst2(tc2.Fields!["EquipGemCosts"]).Single())["GemCost"])==1000,"talent-1997-cost-by-type-1000");
                var g0=Gems(C);
                var tr=Send("ApiTransferTalentReq",new(){["EquipId"]="20134_900001",["NewTalentTree"]=1});
                Check(N(tr[^1].Fields!["Code"])==1 && Gems(C)==g0-1000 && (int)Sql("SELECT talent_tree FROM local_equipment_items WHERE character_id=1 AND equip_id='20134_900001'")! ==1 &&
                      N(Lst(P("g-talent")["Tasks"]).Single(k=>N(k["TaskId"])==1)["TaskStatus"])==1,"talent-1996-archer-to-infantry-1000-gems-count-1");
                Check(N(Send("ApiTransferTalentReq",new(){["EquipId"]="20134_900001",["NewTalentTree"]=1}).Single().Fields!["Code"])==LocalEventStore.BadParam &&
                      N(Send("ApiTransferTalentReq",new(){["EquipId"]="20134_900001",["NewTalentTree"]=7}).Single().Fields!["Code"])==LocalEventStore.BadParam,"talent-1996-same-or-unknown-tree-badparam");
            }
            finally{LocalEventGacha.TestEquipmentInfo=null;}
        }
        // Monopoly (1216 roll with walk, 1218 chests) and DayNew (ORDER_BY_DAY_4)
        time.Now=DateTimeOffset.FromUnixTimeMilliseconds(A(506));
        {
            var x=X("g-monopoly");var tt=Lst(x["Turntable"]);
            Check((string)x["EventName"]! =="Monopoly" && tt.Count==33 && tt.Take(28).All(t=>N(t["Cycle"])==1) && N(tt[0]["RMSlotType"])==3 && Lst(tt[0].GetValueOrDefault("Loots")).Count==0 &&
                  N(tt[0]["GemCost"])==100 && tt.All(t=>N(t["TotalTime"])>0 && t.ContainsKey("Times5Cost")) && tt.Skip(28).Select(t=>N(t["Cycle"])).SequenceEqual([2L,3,4,5,6]),
                  "monopoly-board-28-start-and-chests");
            var t0=D(P("g-monopoly")["Turntable"]);
            Check(N(t0["CurrentTime"])==1 && N(t0["AllTime"])==1 && N(t0["CurrentFree"])==1 && N(t0["CurrentHalf"])==1 && (string)t0["PhaseLootCnt"]! =="0" &&
                  N(t0["RichManBase"])==1 && N(t0.GetValueOrDefault("RichManSlotIdx"))==0,"monopoly-initial-state");
            Check(N(Send("ApiPlayerEventGachaTurntableReq",new(){["EventId"]="g-monopoly",["RichManGold"]=true}).Single().Fields!["Code"])==8,"monopoly-gold-without-dice-refused");
            var rq=new Queue<int>();g.Random=n=>rq.Count>0?rq.Dequeue()%n:0;
            List<VersionedProtocolAdapter.GatewayFrame> Roll(bool gold,params int[] dice){foreach(var d in dice)rq.Enqueue(d-1);return Send("ApiPlayerEventGachaTurntableReq",new(){["EventId"]="g-monopoly",["RichManGold"]=gold});}
            IReadOnlyDictionary<string,object?> Rm(List<VersionedProtocolAdapter.GatewayFrame> f)=>D(f.Single(v=>v.ApiName=="ApiPlayerEventGachaTurntableNtf").Fields!["RichMan"]);
            string Walk(IReadOnlyDictionary<string,object?> rm)=>string.Join(";",Lst(rm["Walk"]).Select(w=>N(w["Type"])+","+N(w["Steps"])+","+N(w.GetValueOrDefault("RwdRatio"))));
            var g0=Gems(C);var i35=Item(C,35);
            var r1=Roll(false,1);var rm1=Rm(r1);
            Check(r1.Select(f=>f.ApiName).TakeLast(3).SequenceEqual(["ApiPlayerEventNtf","ApiPlayerEventGachaTurntableNtf","ApiCommAck"]) && N(r1[^1].Fields!["Code"])==1 &&
                  (string)r1.Single(f=>f.ApiName=="ApiPlayerEventGachaTurntableNtf").Fields!["EventName"]! =="Monopoly","monopoly-roll-frames-1206-1217-ack");
            Check(Walk(rm1)=="1,1,1" && N(rm1["RichManSlotIdx"])==1 && N(rm1.GetValueOrDefault("RichManStartSlotIdx"))==0 && Item(C,35)==i35+1 && Gems(C)==g0,"monopoly-free-roll-1-lands-slot-2-loot");
            var r2=Rm(Roll(false,2));
            Check(Walk(r2)=="1,2,1" && N(r2["RichManGoldDice"])==1 && Gems(C)==g0-50,"monopoly-half-price-roll-gold-dice-slot");
            var i2=Item(C,2);var r3=Rm(Roll(true,1));
            Check(Walk(r3)=="2,1,2" && Item(C,2)==i2+2 && N(r3.GetValueOrDefault("RichManGoldDice"))==0 && Gems(C)==g0-50,"monopoly-gold-roll-double-reward");
            var wood=(long)Sql("SELECT amount FROM resources WHERE character_id=1 AND kind='wood'")!;var stone=(long)Sql("SELECT amount FROM resources WHERE character_id=1 AND kind='stone'")!;
            var r4=Rm(Roll(false,2));
            Check(Walk(r4)=="1,2,1;3,3,1" && N(r4["RichManSlotIdx"])==9 && Gems(C)==g0-150 &&
                  (long)Sql("SELECT amount FROM resources WHERE character_id=1 AND kind='wood'")! ==wood+5000 && (long)Sql("SELECT amount FROM resources WHERE character_id=1 AND kind='stone'")! ==stone+15000,
                  "monopoly-pass-reward-and-forward-slot");
            Check(N(Send("ApiPlayerEventGachaTurntablePhaseLootReq",new(){["EventId"]="g-monopoly",["PhaseLoot"]=2}).Single().Fields!["Code"])==8,"monopoly-chest-needs-5-rolls");
            var r5=Rm(Roll(false,1));
            Check(Walk(r5)=="1,1,1" && r5["RichManBackwards"] is true,"monopoly-revert-slot");
            var i36=Item(C,36);var ph=Send("ApiPlayerEventGachaTurntablePhaseLootReq",new(){["EventId"]="g-monopoly",["PhaseLoot"]=2});
            var tp=D(P("g-monopoly")["Turntable"]);
            Check(N(ph[^1].Fields!["Code"])==1 && Item(C,36)==i36+1 && (string)tp["PhaseLootCnt"]! =="2" && N(tp["AllTime"])==6 && N(tp["CurrentTime"])==5,"monopoly-chest-cycle-2-claimed");
            Check(N(Send("ApiPlayerEventGachaTurntablePhaseLootReq",new(){["EventId"]="g-monopoly",["PhaseLoot"]=2}).Single().Fields!["Code"])==8,"monopoly-chest-once");
            var r6=Rm(Roll(false,1));
            Check(Walk(r6)=="1,-1,1" && N(r6["RichManSlotIdx"])==9,"monopoly-backwards-walk-negative-steps");
            // Pure walk rules (no booking): start pass, free slot, double slot.
            var md=(LocalEventGacha.MonopolyDef)store.Find("g-monopoly")!.Value.Instance.Def.Gacha!;
            var js=new System.Text.Json.Nodes.JsonObject{["pos"]=1,["back"]=true};rq.Enqueue(1);
            var (wa,ga,_)=g.MonopolyRoll(md,js,false);
            Check(wa.Single().Steps==-2 && (int)js["pos"]! ==27 && (int)js["gold"]! ==1 && ga.Single().SubType==4478,"monopoly-pass-start-gold-die-wraps");
            js=new System.Text.Json.Nodes.JsonObject{["pos"]=12};rq.Enqueue(1);rq.Enqueue(0);
            (wa,ga,_)=g.MonopolyRoll(md,js,false);
            Check(wa.Length==2 && wa[1].Type==4 && wa[1].Steps==1 && (int)js["pos"]! ==15 && ga.Single().SubType==35 && ga.Single().Value==2,"monopoly-free-slot-extra-roll");
            js=new System.Text.Json.Nodes.JsonObject{["pos"]=7};rq.Enqueue(0);
            g.MonopolyRoll(md,js,false);rq.Enqueue(0);
            (wa,ga,_)=g.MonopolyRoll(md,js,false);
            Check(wa.Single().Ratio==2 && ga.Single().Value==30000 && (int)js["base"]! ==1,"monopoly-double-slot-next-landing-x2");
        }
        {
            var vipBefore=LocalEventGacha.VipOf;var vip=0;LocalEventGacha.VipOf=(_,_)=>vip;
            try
            {
                var x=X("g-daynew");var tasks=Lst(x["Tasks"]);
                Check(Lst(x["TaskGroups"]).Count==15 && Enumerable.Range(1,5).All(dd=>Lst(x["TaskGroups"]).Where(t=>N(t["Day"])==dd && N(t["TaskGroupID"])!=36).Take(3).Count(t=>t.ContainsKey("TaskGroupID"))==3) && tasks.Count(t=>N(t["GroupId"])==36)==10 &&
                      Enumerable.Range(101,10).All(id=>tasks.Any(t=>N(t["TaskID"])==id && Lst(t["Loots"]).Count>0)) && ((JsonElement)Custom(x)["Score"]!).GetInt32()==4012 &&
                      (string)D(x["Const"])["TaskCntLoot"]! =="[{res,1,1000},{res,2,1000}]","daynew-groups-track-score-final");
                // SetUI_DAY_RedPoint (DayNew proto 10): for every day 1..5 the groups of that day (Day == d, not 36) are read as table[1..3].TaskGroupID.
                foreach(var dd in Enumerable.Range(1,5))
                {
                    var dg=Lst(x["TaskGroups"]).Where(t=>N(t["Day"])==dd && N(t["TaskGroupID"])!=36).ToList();
                    Check(dg.Count>=3 && dg.Take(3).All(t=>N(t["TaskGroupID"])>0 && tasks.Any(k=>N(k["GroupId"])==N(t["TaskGroupID"]))),"daynew-redpoint-day-"+dd+"-groups-1-3");
                }
                store.RecordLogin(C);
                var s0=Item(C,4012);
                Check(N(Send("ApiPlayerEventLootGetReq",new(){["EventId"]="g-daynew",["TaskId"]=1,["LootType"]=1})[^1].Fields!["Code"])==1 && Item(C,4012)==s0+10,"daynew-login-task-score-item");
                var pt=Lst(P("g-daynew")["Tasks"]);
                Check(s0==0 && N(pt.Single(t=>N(t["TaskId"])==101)["TaskStatus"])==-1 && N(pt.Single(t=>N(t["TaskId"])==102)["TaskStatus"])==9,"daynew-free-chest-ready-vip-chest-numeric-below-vip-2");
                Check(N(Send("ApiPlayerEventLootGetReq",new(){["EventId"]="g-daynew",["TaskId"]=102,["LootType"]=1}).Single().Fields!["Code"])==8,"daynew-vip-chest-refused-below-vip");
                vip=2;var h0=Item(C,10010);
                Check(N(Lst(P("g-daynew")["Tasks"]).Single(t=>N(t["TaskId"])==102)["TaskStatus"])==-1 &&
                      N(Send("ApiPlayerEventLootGetReq",new(){["EventId"]="g-daynew",["TaskId"]=102,["LootType"]=1})[^1].Fields!["Code"])==1 && Item(C,10010)==h0+5,"daynew-vip-2-chest-sculptures");
                Check(N(Send("ApiPlayerEventLootGetReq",new(){["EventId"]="g-daynew",["TaskId"]=101,["LootType"]=1})[^1].Fields!["Code"])==1,"daynew-free-chest-claimed");
                Check(N(Send("ApiPlayerEventLootGetReq",new(){["EventId"]="g-daynew",["LootType"]=2}).Single().Fields!["Code"])==8,"daynew-final-only-after-end");
                time.Now=DateTimeOffset.FromUnixTimeMilliseconds(A(630));
                var f0=(long)Sql("SELECT amount FROM resources WHERE character_id=1 AND kind='food'")!;var cnt=Item(C,4012);
                Check(N(Send("ApiPlayerEventLootGetReq",new(){["EventId"]="g-daynew",["LootType"]=2})[^1].Fields!["Code"])==1 &&
                      (long)Sql("SELECT amount FROM resources WHERE character_id=1 AND kind='food'")! ==f0+1000*cnt && N(P("g-daynew")["TaskLootStatus"])==1,"daynew-final-chest-x-score-items");
            }
            finally{LocalEventGacha.VipOf=vipBefore;}
        }
        // ---- I: restart persistence and isolation
        time.Now=DateTimeOffset.FromUnixTimeMilliseconds(A(170));
        var restarted=new LocalEventStore(connection,catalog,new LocalRewardGranter(connection,items.Contains,speedups.Inventory,time),null,time);
        var w2=new LocalEventWire(protocol,restarted);
        var after=w2.Player(restarted.States(C,["g-clock"]).Single());
        Check(N(D(after["ClockGacha"])["BigGot"])==4 && N(D(after["ClockGacha"])["TimesPerRoll"])==5,"restart-clock-state-kept");
        Check(N(D(w2.Player(restarted.States(C,["g-puzzle"]).Single())["MaterialGacha"])["CurrentLayer"])==2,"restart-puzzle-layer-kept");
        Check(N(D(w2.Player(restarted.States(2,["g-clock"]).Single())["ClockGacha"])["BigGot"])==0,"character-2-own-state");
        Console.WriteLine("EVENT_GACHA_COMPONENT_CHECKS_PASSED="+_passed);
    }
    private static long Sub(IReadOnlyDictionary<string,object?> b)=>b.GetValueOrDefault("Loot") is IReadOnlyDictionary<string,object?> l?N(l.GetValueOrDefault("SubType")):0;
    private static List<object?> Lst2(object? v)=>v is System.Collections.IEnumerable e and not string?e.Cast<object?>().ToList():[];
}
