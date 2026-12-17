using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Npgsql;
using Rok.Persistence;

// Real-database component checks for local-marches-v1 (WP-3/WP-4) with
// characters 1 and 2. Runs only against an owned disposable rok_dgwt_* clone.
public static class LocalMarchComponentChecks
{
    private const string ProtectedParent="rok_dgwt_7ef75904134f4c14a5c74f689ded7ef3";
    private static int _passed;
    private static void Check(bool ok,string name)
    {
        if(!ok)throw new InvalidOperationException("MARCH_CHECK_FAILED "+name);
        _passed++;Console.WriteLine("MARCH_CHECK_OK "+name);
    }
    private sealed class ManualTime:TimeProvider
    {
        public DateTimeOffset Now=DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow()=>Now;
        public void Set(long ms)=>Now=DateTimeOffset.FromUnixTimeMilliseconds(ms);
    }

    public static void Run(string schemaPath,string configPath,string cataloguePath)
    {
        var connection=Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION")??throw new InvalidDataException("Explicit clone connection required");
        var cfg=new NpgsqlConnectionStringBuilder(connection);
        if(cfg.Host!="127.0.0.1" || !Regex.IsMatch(cfg.Database??"","^rok_dgwt_[a-f0-9]{32}$") || cfg.Database==ProtectedParent)
            throw new InvalidDataException("Owned disposable clone required");
        var settings=LocalMarchSettings.Load(configPath)??throw new InvalidDataException("marches must be enabled in the checked config");
        var rules=LocalMarchRules.FromTables(NewCharacterRules.CatalogueReader(cataloguePath),settings);

        // Original terms.
        Check(rules.MarchSpeed([1],0)==0.85,"t1-infantry-speed-0.85");
        Check(rules.MarchSpeed([1,3],0)==Math.Min(0.85,rules.Units[3].Speed/100) && rules.MarchSpeed([1],0.1)==0.85*1.1,"slowest-unit-and-buff");
        Check(rules.MarchLimit(2)==1 && rules.MarchLimit(5)==2 && rules.MarchLimit(10)==2 && rules.MarchLimit(25)==5,"march-count-from-towncenter-MarchCnt");
        Check(rules.Capacity(1)==500 && rules.Units[1].Load==7,"lead-500-and-t1-load-7");
        Check(rules.CityBase(10)>0 && rules.Capacity(3,10)==rules.Capacity(3)+rules.CityBase(10),
            $"capacity-lead-plus-towncenter-armycnt hall1={rules.CityBase(1)} hall10={rules.CityBase(10)} hall25={rules.CityBase(25)}");
        var food1=rules.Tiles[(1,1)];
        Check(food1.CollectSpeed==138600 && food1.Amount==157500 && food1.LoadRatio==1 && Math.Abs(rules.GatherRate(food1,0)-38.5)<1e-9,"food-l1-tile-and-rate");
        Check(LocalMarchRules.TravelMs(17,0.85)==20000,"travel-ceil-ms");

        var spawn=LocalGatewayDispatcher.LegacyMapSpawn();
        var worldConfig=(WorldMapConfig.Load(configPath,spawn.X,spawn.Y)??throw new InvalidDataException("worldMap must be enabled")) with{ConsumeItems=false,LegacyPrototypeObjects=true};
        var protocol=new VersionedProtocolAdapter(schemaPath);
        var clock=new NativeWorldClock();
        using var world=new WorldMapService(worldConfig,connection,protocol,clock,(a,c)=>c*1000,backgroundPump:false);
        world.Initialize();
        var mailRules=LocalMailRules.Load(configPath);
        using var mail=mailRules is null?null:new LocalMailStore(connection,mailRules,LocalMailCatalogue.Load(cataloguePath),protocol.Encode);
        var time=new ManualTime();
        using var service=new LocalMarchService(connection,rules,world,protocol,mail,time,new Random(7));
        service.Initialize();service.Initialize();
        Check(true,"schema-idempotent");
        var wire=new LocalMarchWire(service);
        LocalCommanderStore.InitializeSchema(connection);
        using var db=new NpgsqlConnection(connection);db.Open();
        object? Sql(string sql,params object[] args)=>WorldObjectRegistry.Scalar(db,null,sql,args);
        // fix/pvpshield: march capacity = Lead(commander level) + ArmyCnt(City Hall), like the client HeroHandler.GetHeroLeadership.
        int Hall(long c)=>Sql("SELECT max(level) FROM buildings WHERE character_id=$1 AND kind='city_hall'",c) is int l?l:1;
        long Res(long c,string kind)=>(long)Sql("SELECT amount FROM resources WHERE character_id=$1 AND kind=$2",c,kind)!;
        long T1(long c)=>(long)Sql("SELECT unit_count FROM armies WHERE character_id=$1 AND unit_id=1",c)!;
        long Stock(long c,int unit)=>Sql("SELECT unit_count FROM native_training_unit_stock WHERE character_id=$1 AND unit_id=$2",c,unit) as long? ?? 0;
        long Marching(long c)=>(long)Sql("SELECT coalesce(sum(u.unit_count),0)::bigint FROM local_march_units u JOIN local_marches m ON m.id=u.march_id WHERE m.character_id=$1 AND m.state<>'done'",c)!;
        // Explicit test fixture: extra commanders (copies of hero 14, level 1) for parallel marches.
        foreach(var (c,h) in new[]{(1L,15),(2L,15),(2L,16)})
        {
            var doc=JsonNode.Parse((string)Sql("SELECT message::text FROM native_hero_state WHERE character_id=$1 AND hero_id=14",c)!)!.AsObject();
            doc["HeroId"]=h;doc["Level"]=1;
            WorldObjectRegistry.Exec(db,null,"INSERT INTO local_commander_heroes VALUES($1,$2,1,$3::jsonb,'test','explicit-march-test-fixture',0) ON CONFLICT DO NOTHING",c,h,doc.ToJsonString());
        }
        var hero1Level=JsonNode.Parse((string)Sql("SELECT message::text FROM native_hero_state WHERE character_id=1 AND hero_id=14")!)!["Level"]!.GetValue<int>();

        // WP-4 field spawn around every castle.
        var spawned=service.RefreshFields(force:true);
        var castle1=world.Registry.Get(1_000_001)!;var castle2=world.Registry.Get(1_000_002)!;
        var live=service.LiveNodes();
        Check(spawned>0 && live.Count(n=>WorldCastlePlacement.Distance(n.X,n.Y,castle1.X,castle1.Y)<=settings.CastleRadius)>=settings.FieldsPerCastle,"fields-spawned-around-castle1");
        Check(live.All(n=>rules.Tiles.ContainsKey((n.ResType,n.Level)) && n.Remain==rules.Tiles[(n.ResType,n.Level)].Amount && world.Registry.Get(n.Id)?.Kind==WorldObjectKind.Resource),"fields-from-original-tiles-in-register");
        Check(live.All(n=>world.Registry.All(WorldObjectKind.Castle).All(c=>WorldCastlePlacement.Distance(c.X,c.Y,n.X,n.Y)>=worldConfig.Placement.MinCastleDistance)),"fields-keep-castle-distance");
        Check(service.RefreshFields(force:true)==0,"refresh-tops-up-only");
        var field1=service.SpawnFieldAt(castle1.X+90,castle1.Y+40,1,1);
        var field2=service.SpawnFieldAt(castle2.X-80,castle2.Y+60,2,2);

        // Sessions: character 1 (owner) and character 2 looking at castle 1.
        LocalGatewayDispatcher Dispatcher(long a,long c)=>new(protocol,new PostgresNativeGameStore(connection,a,c),clock);
        var s1=world.Open(new PostgresNativeGameStore(connection,1,1),Dispatcher(1,1));
        var s2=world.Open(new PostgresNativeGameStore(connection,2,2),Dispatcher(2,2));
        s1.EnterWorldMap();s2.EnterWorldMap();
        s1.UpdateView(View(6000,600));s2.UpdateView(View(castle1.X,castle1.Y));
        world.PumpOnce();Drain(protocol,s1);Drain(protocol,s2);

        // Search 1176 -> nearest free food L1 field first.
        var search=Decode(protocol,wire.Handle(Req(protocol,"ApiSearchRssReq",new(){["ResType"]=1,["Level"]=1}),1,1,2).Bytes!).Single();
        var found=((System.Collections.IEnumerable)search.Fields["List"]!).Cast<IReadOnlyDictionary<string,object?>>().ToArray();
        Check(search.Name=="ApiSearchRssAck" && found.Length>0 && (long)found[0]["CharId"]! ==field1.Id,"search-nearest-food-l1");

        // WP-3 dispatch with commander + troops (wire 1012).
        var t1Before=T1(1);var power1=Marching(1);
        var dispatch=wire.Handle(Req(protocol,"ApiDispatchTroopReq",new()
        {
            ["Heros"]=new object[]{new Dictionary<string,object?>{["HeroId"]=14,["Label"]=1}},
            ["Units"]=new object[]{new Dictionary<string,object?>{["UnitId"]=1,["Count"]=100L}},
            ["Dst"]=new Dictionary<string,object?>{["X"]=0f,["Y"]=0f},["TargetId"]=field1.Id
        }),1,1,2);
        var dispatchFrames=Decode(protocol,dispatch.Bytes!);
        var ack=dispatchFrames.Single(f=>f.Name=="ApiDispatchTroopAck").Fields;
        Check((int)ack["Code"]! ==1 && dispatch.StockChanged && ack.ContainsKey("Square"),"dispatch-ack-ok-with-square");
        var march1=service.Active(1).Single();
        Check(T1(1)==t1Before-100 && Marching(1)==power1+100,"dispatch-takes-stock-power-keeps-marching-units");
        var expectTravel=LocalMarchRules.TravelMs(WorldCastlePlacement.Distance(castle1.X,castle1.Y,field1.X,field1.Y),0.85);
        Check(march1.State=="moving" && march1.Purpose=="gather" && march1.LegEndMs-march1.LegStartMs==expectTravel && march1.Speed==0.85 && march1.LoadCapacity==700,"march-row-speed-capacity");
        var idx=dispatchFrames.Single(f=>f.Name=="ApiPlayerTroopIndexNtf").Fields;
        var entry=((System.Collections.IEnumerable)idx["List"]!).Cast<IReadOnlyDictionary<string,object?>>().Single();
        Check((long)entry["TroopId"]! ==march1.Id && Convert.ToInt32(entry["State"]) ==2 && (long)entry["EndTime"]! ==march1.LegEndMs,"index-moving");
        Check(world.Registry.Get(march1.Id) is {Kind:WorldObjectKind.March} o && o.OwnerCharacterId==1,"march-object-in-register");
        world.PumpOnce();
        Check(Drain(protocol,s1).Any(f=>f.Name=="ApiSquareUpdateNtf") && Drain(protocol,s2).Any(f=>f.Name=="ApiSquareUpdateNtf"),"square-fan-out-owner-and-viewer");
        var enter=Decode(protocol,s1.EnterWorldMap());
        Check(((System.Collections.IEnumerable)enter.Single(f=>f.Name=="ApiEnterWorldMapAck").Fields["Squares"]!).Cast<IReadOnlyDictionary<string,object?>>()
            .Any(s=>(long)((IReadOnlyDictionary<string,object?>)s["Char"]!)["Id"]! ==march1.Id),"enter-world-map-contains-own-march");
        s1.UpdateView(View(6000,600));Drain(protocol,s1);

        // Limits.
        Check(service.Dispatch(1,1,Fields(protocol,15,1,10,field1.Id)).Code==LocalMarchService.MarchCntLimit,"hall2-one-march-limit-164");
        Check(service.Dispatch(2,2,Fields(protocol,14,1,rules.Capacity(JsonNode.Parse((string)Sql("SELECT message::text FROM native_hero_state WHERE character_id=2 AND hero_id=14")!)!["Level"]!.GetValue<int>(),Hall(2))+1,0,castle2.X+30,castle2.Y)).Code==LocalMarchService.TroopCapacityLimit,"capacity-limit-163");
        var legacy=wire.Handle(Req(protocol,"ApiDispatchTroopReq",new(){["Heros"]=new object[]{new Dictionary<string,object?>{["HeroId"]=14,["Label"]=1}},
            ["Units"]=new object[]{new Dictionary<string,object?>{["UnitId"]=1,["Count"]=8L}},["Dst"]=new Dictionary<string,object?>{["X"]=0f,["Y"]=0f},["TargetId"]=2L}),1,1,2);
        Check(!legacy.PassToLegacy && (int)Decode(protocol,legacy.Bytes!).Single().Fields["Code"]! is 164 or 225,"legacy-prototype-respects-limits");
        // Coordinator crash 2026-10-07: the client DispatchAck callback reads Dst before Code.
        // Exact client shape (Heros with Level, 158 units, Dst 0/0, TargetId = field).
        var clientShape=Req(protocol,"ApiDispatchTroopReq",new(){["Heros"]=new object[]{new Dictionary<string,object?>{["HeroId"]=15,["Label"]=1,["Level"]=1}},
            ["Units"]=new object[]{new Dictionary<string,object?>{["UnitId"]=1,["Count"]=158L}},["Dst"]=new Dictionary<string,object?>{["X"]=0f,["Y"]=0f},["TargetId"]=field1.Id,
            ["Offensive"]=false,["ObstacleMode"]=0,["Tactics"]=0,["ReinforceType"]=0,["AggressiveMove"]=false,["PowerEvaluation"]=0,["MoveBitFlag"]=0L});
        var failed=Decode(protocol,wire.Handle(clientShape,1,1,2).Bytes!).Single();
        Check(failed.Name=="ApiDispatchTroopAck" && (int)failed.Fields["Code"]! ==164 && failed.Fields["Dst"] is IReadOnlyDictionary<string,object?> fd &&
              Math.Abs((float)fd["X"]! -(float)field1.X)<0.01,"dispatch-failure-ack-carries-dst");
        Check(ack["Dst"] is IReadOnlyDictionary<string,object?> sd && Math.Abs((float)sd["X"]! -(float)field1.X)<0.01 &&
              ((System.Collections.IEnumerable)((IReadOnlyDictionary<string,object?>)ack["Square"]!)["Troops"]!).Cast<IReadOnlyDictionary<string,object?>>().Single()["TroopId"] is long,"dispatch-success-ack-dst-and-square-troop");
        var badMove=Decode(protocol,wire.Handle(Req(protocol,"ApiMoveReq",new(){["TroopId"]=123L,["Src"]=Pt(1,1),["Dst"]=Pt(castle1.X,castle1.Y)}),1,1,2).Bytes!).Single();
        Check(badMove.Name=="ApiMoveAck" && badMove.Fields.ContainsKey("Dst"),"move-failure-ack-carries-dst");
        Check(Decode(protocol,wire.Failure(Req(protocol,"ApiDispatchTroopReq",new(){["Dst"]=Pt(0,0)}),8)).Single().Fields.ContainsKey("Dst"),"exception-fallback-dispatch-ack-carries-dst");

        // Character 2: two parallel marches (hall 10 -> MarchCnt 2), mixed units.
        var t1b=T1(2);var archers=Stock(2,3);var siege=Stock(2,4);
        var g2=service.Dispatch(2,2,new Dictionary<string,object?>{["Heros"]=new List<object?>{new Dictionary<string,object?>{["HeroId"]=14,["Label"]=1}},
            ["Units"]=new List<object?>{new Dictionary<string,object?>{["UnitId"]=1,["Count"]=50L},new Dictionary<string,object?>{["UnitId"]=3,["Count"]=5L}},["TargetId"]=field2.Id});
        var p2=service.Dispatch(2,2,new Dictionary<string,object?>{["Heros"]=new List<object?>{new Dictionary<string,object?>{["HeroId"]=15,["Label"]=1},new Dictionary<string,object?>{["HeroId"]=16,["Label"]=2}},
            ["Units"]=new List<object?>{new Dictionary<string,object?>{["UnitId"]=4,["Count"]=3L}},["Dst"]=new Dictionary<string,object?>{["X"]=(float)(castle2.X+300),["Y"]=(float)castle2.Y}});
        Check(g2.Success && p2.Success && service.Active(2).Count==2,"two-parallel-marches-character2");
        Check(T1(2)==t1b-50 && Stock(2,3)==archers-5 && Stock(2,4)==siege-3,"all-unit-kinds-taken-from-stock");
        Check(g2.March!.Speed==Math.Min(0.85,rules.Units[3].Speed/100) && g2.March.LoadCapacity==50*7+5*rules.Units[3].Load,"mixed-speed-and-load");
        Check(p2.March!.Speed==rules.Units[4].Speed/100 && p2.March.Heroes.Length==2,"siege-speed-and-assist-commander");
        Check(service.Dispatch(2,2,Fields(protocol,14,1,1,0,castle2.X+40,castle2.Y)).Code==LocalMarchService.HeroRepeatDispatch,"hero-repeat-225");
        Check(service.Dispatch(2,2,new Dictionary<string,object?>{["Heros"]=new List<object?>(),["Units"]=new List<object?>{new Dictionary<string,object?>{["UnitId"]=1,["Count"]=1L}}}).Code==LocalMarchService.TroopMustHaveHero,"hero-required-172");

        // Arrival -> gathering (character 1).
        time.Set(march1.LegEndMs);
        Check(service.Advance()>=1,"advance-arrival");
        var g1=service.Get(march1.Id)!;var node1=service.Node(field1.Id)!;
        Check(g1.State=="gathering" && g1.GatherAmount==700 && node1.OccupiedBy==march1.Id && world.Registry.Get(march1.Id) is null,"gathering-occupies-field");
        Check(g1.GatherEndMs-g1.GatherStartMs==(long)Math.Ceiling(700/38.5*1000) && g1.GatherStartMs==march1.LegEndMs,"gather-duration-from-collectspeed");
        world.PumpOnce();
        var f1=Drain(protocol,s1);
        Check(f1.Any(f=>f.Name=="ApiCharDisappearNtf" && (long)f.Fields["CharId"]! ==march1.Id),"owner-sees-square-disappear");
        Check(Drain(protocol,s2).Any(f=>f.Name=="ApiRssUpdateNtf" && ((System.Collections.IEnumerable)((IReadOnlyDictionary<string,object?>)f.Fields["Rss"]!)["Troops"]!).Cast<object>().Any()),"viewer-sees-field-with-gathering-troop");
        var gIdx=service.Index(g1,time.GetUtcNow().ToUnixTimeMilliseconds());
        Check((int)gIdx["State"]! ==6 && Math.Abs((double)gIdx["CollectSpeed"]!-0.0385)<1e-12 && (long)gIdx["CollectStartTime"]! ==g1.GatherStartMs,"index-gathering-collect-speed-per-ms");
        Check(Decode(protocol,wire.IndexFrame([g1],time.GetUtcNow().ToUnixTimeMilliseconds())).Single().Name=="ApiPlayerTroopIndexNtf","index-gathering-encodes");

        // Partial recall while gathering (character 2).
        time.Set(Math.Max(g2.March.LegEndMs,p2.March.LegStartMs+1));
        service.Advance();
        var g2g=service.Get(g2.March.Id)!;
        Check(g2g.State=="gathering","character2-gathering");
        time.Set(g2g.GatherStartMs+4000);
        var remainBefore=service.Node(field2.Id)!.Remain;
        var recalled=Decode(protocol,wire.Handle(Req(protocol,"ApiReceiveTroopReq",new(){["TroopId"]=g2g.Id}),2,2,2).Bytes!);
        var g2r=service.Get(g2g.Id)!;
        var partial=(long)Math.Floor(g2g.GatherRate*4000/1000);
        Check(recalled.Any(f=>f.Name=="ApiCommAck" && (int)f.Fields["Code"]! ==1) && g2r.State=="returning" && g2r.Carried==partial,"recall-partial-collection");
        Check(service.Node(field2.Id) is {OccupiedBy:null} n2 && n2.Remain==remainBefore-partial,"field-remain-reduced-and-released");

        // Character 1: gather end -> return -> credit exactly once, concurrent workers.
        time.Set(g1.GatherEndMs);service.Advance();
        var back1=service.Get(march1.Id)!;
        Check(back1.State=="returning" && back1.Carried==700 && service.Node(field1.Id)!.Remain==food1.Amount-700,"gather-complete-returning-with-load");
        world.PumpOnce();Check(Drain(protocol,s1).Any(f=>f.Name=="ApiSquareUpdateNtf"),"returning-square-visible");
        var food=Res(1,"food");var cursor=service.Watermark(1)-1;var wood=Res(2,"wood");
        time.Set(back1.LegEndMs+1);
        Parallel.For(0,4,_=>service.Advance());
        service.Advance();
        Check(Res(1,"food")==food+700,"food-credited-exactly-once");
        Check(T1(1)==t1Before && Marching(1)==0 && service.Get(march1.Id)!.State=="done" && world.Registry.Get(march1.Id) is null,"troops-home-object-removed");
        var changes=wire.Changes(1,cursor);
        var del=Decode(protocol,changes.Bytes!).Single().Fields;
        Check(changes.StockChanged && ((System.Collections.IEnumerable)del["List"]!).Cast<IReadOnlyDictionary<string,object?>>().Any(e=>(long)e["TroopId"]! ==march1.Id && Convert.ToInt32(e["Action"])==2),"push-delete-index-on-return");
        Check(Decode(protocol,wire.Resources(1)).Single().Name=="ApiResourceNtf","resource-ntf-encodes");
        if(mail is not null)
        {
            service.SendPendingReports();
            var body=(byte[])Sql("SELECT body FROM local_mails WHERE character_id=1 AND dedupe_key=$1 AND mail_type='Rss' AND box='Report'","local-march-rss:"+march1.Id)!;
            var rss=protocol.DecodePayload("MailRss",body);
            Check(Convert.ToInt32(rss["ResType"])==1 && Convert.ToDouble(rss["ResValue"])==700 && Convert.ToInt32(rss["Level"])==1,"gathering-report-mail-rss");
            Check((long)Sql("SELECT count(*) FROM local_mails WHERE character_id=1 AND dedupe_key=$1","local-march-rss:"+march1.Id)! ==1 && service.SendPendingReports()==0,"report-once");
        }
        else Check(true,"mail-disabled-no-report");

        // Stop and redirect (character 2 station march).
        var p2now=service.Get(p2.March.Id)!;
        if(p2now.State=="moving")
        {
            var mid=p2now.LegStartMs+(p2now.LegEndMs-p2now.LegStartMs)/2;time.Set(Math.Max(mid,time.GetUtcNow().ToUnixTimeMilliseconds()));
            var stop=Decode(protocol,wire.Handle(Req(protocol,"ApiMoveStopReq",new(){["TroopId"]=p2now.Id}),2,2,2).Bytes!);
            var stopped=service.Get(p2now.Id)!;
            Check(stop.Any(f=>f.Name=="ApiMoveStopNtf") && stopped.State=="stationed" && stopped.ToX>castle2.X && stopped.ToX<castle2.X+300,"stop-at-interpolated-position");
        }
        else Check(p2now.State=="stationed","station-march-arrived");
        var redirect=Decode(protocol,wire.Handle(Req(protocol,"ApiMoveReq",new(){["TroopId"]=p2now.Id,["Src"]=Pt(0,0),["Dst"]=Pt(castle2.X+120,castle2.Y+120),["TargetId"]=0L}),2,2,2).Bytes!);
        var moved=service.Get(p2now.Id)!;
        Check(redirect.Any(f=>f.Name=="ApiMoveAck") && moved.State=="moving" && moved.Purpose=="station" && Math.Abs(moved.ToY-(castle2.Y+120))<0.01,"redirect-to-point");
        var path=Decode(protocol,wire.Handle(Req(protocol,"ApiCharMovePathReq",new(){["SrcCharId"]=1_000_002L,["DstCharId"]=field2.Id,["Src"]=Pt(castle2.X,castle2.Y),["Dst"]=Pt(field2.X,field2.Y)}),2,2,2).Bytes!).Single();
        Check(path.Name=="ApiCharMovePathAck" && ((System.Collections.IEnumerable)path.Fields["Path"]!).Cast<object>().Count()==2,"path-preview-1050");
        var path10=Decode(protocol,wire.Handle(Req(protocol,"ApiMovePathReq",new(){["Src"]=Pt(castle2.X,castle2.Y),["Dst"]=Pt(castle2.X+10,castle2.Y)}),2,2,2).Bytes!).Single();
        Check(path10.Name=="ApiMovePathAck","path-preview-1010");
        var cap=Decode(protocol,wire.Handle(Req(protocol,"ApiGetCharTroopCapacityReq",new(){["CharId"]=moved.Id}),2,2,2).Bytes!).Single();
        Check(cap.Name=="ApiGetCharTroopCapacityAck" && (long)cap.Fields["Capacity"]! ==rules.Capacity(1,Hall(2)) && (long)cap.Fields["UsedCount"]! ==3,"capacity-1137");
        var list=wire.Handle(new(920,"ApiPlayerTroopsReq",new Dictionary<string,object?>()),2,2,2);
        var listed=Decode(protocol,list.Bytes!).Single();
        Check(list.PassToLegacy && listed.Name=="ApiPlayerTroopIndexNtf" && ((System.Collections.IEnumerable)listed.Fields["List"]!).Cast<object>().Count()==service.Active(2).Count,"troop-list-920");
        Decode(protocol,wire.Handle(Req(protocol,"ApiReceiveTroopReq",new(){["TroopId"]=moved.Id}),2,2,2).Bytes!);
        Check(service.Get(moved.Id)!.State=="returning","recall-moving-march");

        // Character 2 returns: units back in every stock, partial load credited.
        foreach(var m in service.Active(2))time.Set(Math.Max(time.GetUtcNow().ToUnixTimeMilliseconds(),m.LegEndMs+1));
        service.Advance();
        Check(service.Active(2).Count==0 && T1(2)==t1b && Stock(2,3)==archers && Stock(2,4)==siege && Res(2,"wood")==wood+partial,"character2-all-home-credited");

        // Field depletion removes the object; expiry removes untouched fields.
        var tiny=service.SpawnFieldAt(castle1.X-90,castle1.Y-60,1,1);
        WorldObjectRegistry.Exec(db,null,"UPDATE local_rss_nodes SET remain=50 WHERE id=$1",tiny.Id);
        var d=service.Dispatch(1,1,Fields(protocol,14,1,20,tiny.Id));
        Check(d.Success,"dispatch-to-small-field");
        time.Set(d.March!.LegEndMs);service.Advance();
        var gt=service.Get(d.March.Id)!;
        Check(gt.GatherAmount==50,"load-capped-by-remain");
        time.Set(gt.GatherEndMs);service.Advance();
        Check(service.Node(tiny.Id) is null && world.Registry.Get(tiny.Id) is null,"depleted-field-removed");
        time.Set(service.Get(d.March.Id)!.LegEndMs+1);service.Advance();
        var expiring=service.SpawnFieldAt(castle1.X+150,castle1.Y-150,3,1);
        time.Set(expiring.ExpiresMs+1);service.RefreshFields(force:true);
        Check(service.Node(expiring.Id) is null,"untouched-field-expires");
        Check(service.Dispatch(1,1,Fields(protocol,14,1,5,0,7300,10)).Code==LocalMarchService.MoveDstError,"outside-map-103");

        // Restart persistence: a new service instance continues a stored march.
        var keep=service.Dispatch(1,1,Fields(protocol,14,1,5,0,castle1.X+20,castle1.Y+20));
        using(var restarted=new LocalMarchService(connection,rules,world,protocol,mail,time,new Random(9)))
        {
            restarted.Initialize();
            Check(restarted.Active(1).Single().Id==keep.March!.Id,"march-survives-restart");
            time.Set(keep.March.LegEndMs);restarted.Advance();
            restarted.Recall(1,1,keep.March.Id);time.Set(restarted.Get(keep.March.Id)!.LegEndMs);restarted.Advance();
            Check(restarted.Get(keep.March.Id)!.State=="done" && T1(1)==t1Before,"restarted-service-settles");
        }
        // Historical prototype path (LocalWorldGateway): every 1012 answer carries Dst.
        var legacyAck=Decode(protocol,Dispatcher(1,1).Reply(Req(protocol,"ApiDispatchTroopReq",new(){["Heros"]=new object[]{new Dictionary<string,object?>{["HeroId"]=14,["Label"]=1,["Level"]=hero1Level}},
            ["Units"]=new object[]{new Dictionary<string,object?>{["UnitId"]=1,["Count"]=158L}},["Dst"]=Pt(0,0),["TargetId"]=2L}))!).First(f=>f.Name=="ApiDispatchTroopAck");
        Check(legacyAck.Fields.ContainsKey("Dst"),"legacy-dispatch-ack-carries-dst code="+legacyAck.Fields["Code"]);
        world.Close(s1);world.Close(s2);
        using(var verify=db.BeginTransaction())
        {
            Check((long)WorldObjectRegistry.Scalar(db,verify,"SELECT count(*) FROM local_marches WHERE state='done' AND credited_ms IS NULL")! ==0 &&
                  (long)WorldObjectRegistry.Scalar(db,verify,"SELECT count(*) FROM local_rss_nodes WHERE occupied_by IS NOT NULL")! ==0,"final-consistency");
            verify.Rollback();
        }
        Console.WriteLine("MARCH_COMPONENT_CHECKS_PASSED="+_passed);
    }

    private static Dictionary<string,object?> Pt(double x,double y)=>new(){["X"]=(float)x,["Y"]=(float)y};
    private static Dictionary<string,object?> Fields(VersionedProtocolAdapter protocol,int hero,int unit,long count,long target,double x=0,double y=0)
        =>new(){["Heros"]=new List<object?>{new Dictionary<string,object?>{["HeroId"]=hero,["Label"]=1}},
            ["Units"]=new List<object?>{new Dictionary<string,object?>{["UnitId"]=unit,["Count"]=count}},["TargetId"]=target,["Dst"]=new Dictionary<string,object?>{["X"]=(float)x,["Y"]=(float)y}};
    // Encodes and decodes like a real client request (exact decoded field types).
    private static VersionedProtocolAdapter.GatewayFrame Req(VersionedProtocolAdapter protocol,string api,Dictionary<string,object?> fields)
    {
        var bytes=protocol.Frame(api,fields);
        if(!protocol.TryDecodeFrame(bytes,out var frame,out _) || frame is null)throw new InvalidDataException("Request did not round-trip");
        return frame with{Fields=frame.Fields??new Dictionary<string,object?>()};
    }
    private static VersionedProtocolAdapter.GatewayFrame View(double x,double y)=>new(1004,"ApiUpdateViewReq",
        new Dictionary<string,object?>{["Pos"]=new Dictionary<string,object?>{["X"]=(float)x,["Y"]=(float)y},["Level"]=1});
    private sealed record Decoded(string Name,IReadOnlyDictionary<string,object?> Fields);
    private static List<Decoded> Decode(VersionedProtocolAdapter protocol,byte[] bytes)
    {
        var list=new List<Decoded>();
        for(var offset=0;offset<bytes.Length;)
        {
            if(!protocol.TryDecodeFrame(bytes.AsSpan(offset),out var frame,out var used) || frame is null || used<=0)throw new InvalidDataException("Undecodable march frame");
            list.Add(new(frame.ApiName??"",frame.Fields??new Dictionary<string,object?>()));offset+=used;
        }
        return list;
    }
    private static List<Decoded> Drain(VersionedProtocolAdapter protocol,WorldMapSession session)
    {
        var list=new List<Decoded>();
        while(session.Outbox.TryRead(out var bytes))list.AddRange(Decode(protocol,bytes));
        return list;
    }
}
