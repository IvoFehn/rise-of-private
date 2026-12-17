using System.Text.Json;
using System.Text.RegularExpressions;
using Npgsql;
using Rok.Persistence;

// Real-database component checks for the shared world map (local-world-v1).
// Runs only against an owned disposable rok_dgwt_* clone; never the parent.
public static class WorldMapComponentChecks
{
    private const string ProtectedParent="rok_dgwt_7ef75904134f4c14a5c74f689ded7ef3";
    private static int _passed;
    private static void Check(bool ok,string name)
    {
        if(!ok)throw new InvalidOperationException("WORLD_CHECK_FAILED "+name);
        _passed++;Console.WriteLine("WORLD_CHECK_OK "+name);
    }
    public static void Run(string schemaPath,string configPath)
    {
        var connection=Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION")??throw new InvalidDataException("Explicit clone connection required");
        var cfg=new NpgsqlConnectionStringBuilder(connection);
        if(cfg.Host!="127.0.0.1" || !Regex.IsMatch(cfg.Database??"","^rok_dgwt_[a-f0-9]{32}$") || cfg.Database==ProtectedParent)
            throw new InvalidDataException("Owned disposable clone required");
        var spawn=LocalGatewayDispatcher.LegacyMapSpawn();
        var config=WorldMapConfig.Load(configPath,spawn.X,spawn.Y)??throw new InvalidDataException("worldMap must be enabled in the checked config");
        var free=config with{ConsumeItems=false,LegacyPrototypeObjects=true};
        var protocol=new VersionedProtocolAdapter(schemaPath);
        var clock=new NativeWorldClock();
        var run=Guid.NewGuid().ToString("N")[..8];

        // WP-0: schema, ids, idempotent install.
        using(var registry=new WorldObjectRegistry(connection)){registry.Initialize();registry.Initialize();}
        Check(WorldCharIds.Castle(1)==1_000_001 && WorldCharIds.KindOf(1_000_001)==WorldObjectKind.Castle,"castle-id-equals-player-id");
        Check(WorldCharIds.Scout(1,1)==8_000_000_000_017 && WorldCharIds.KindOf(8_000_000_000_017)==WorldObjectKind.Scout &&
              WorldCharIds.KindOf(8_000_000_000_016)is null,"scout-id-rule-preserved");
        Check(WorldCharIds.KindOf(WorldCharIds.Sequenced(WorldObjectKind.Resource,5))==WorldObjectKind.Resource &&
              WorldCharIds.KindOf(WorldCharIds.Sequenced(WorldObjectKind.Npc,5))==WorldObjectKind.Npc &&
              WorldCharIds.KindOf(WorldCharIds.Sequenced(WorldObjectKind.March,5))==WorldObjectKind.March && WorldCharIds.KindOf(2)is null,"disjoint-id-ranges");

        // Extra playable characters (accounts + civilization + city hall), disposable clone only.
        var extra=new List<long>();
        using(var db=new NpgsqlConnection(connection))
        {
            db.Open();
            for(var i=0;i<4;i++)
            {
                var account=(long)WorldObjectRegistry.Scalar(db,null,"INSERT INTO accounts(login_name) VALUES($1) RETURNING id","world-check-"+run+"-"+i)!;
                var character=(long)WorldObjectRegistry.Scalar(db,null,"INSERT INTO characters(account_id,kingdom_id,name,civilization) VALUES($1,1,$2,$3) RETURNING id",account,"World"+run[..4]+i,1+i%3)!;
                WorldObjectRegistry.Exec(db,null,"INSERT INTO buildings(character_id,id,kind,level,state) VALUES($1,'1','city_hall',$2,1)",character,3+i);
                WorldObjectRegistry.Exec(db,null,"INSERT INTO resources(character_id,kind,amount) SELECT $1,k,0 FROM unnest(ARRAY['food','wood','stone','gold','gems']) k",character);
                WorldObjectRegistry.Exec(db,null,"INSERT INTO armies(character_id,hero_id,hero_level,skill_id,unit_id,unit_count) SELECT $1,hero_id,hero_level,skill_id,unit_id,0 FROM armies WHERE character_id=1 ORDER BY id LIMIT 1",character);
                extra.Add(character);
            }
        }
        using var service=new WorldMapService(free,connection,protocol,clock,(a,c)=>c*1000,backgroundPump:false);
        service.Initialize();
        var castles=service.Registry.All(WorldObjectKind.Castle);
        var c1=castles.Single(c=>c.CharId==1_000_001);var c2=castles.Single(c=>c.CharId==1_000_002);
        Check(c1.X==spawn.X && c1.Y==spawn.Y,"character1-keeps-verified-spawn");
        Check(castles.Count>=6 && extra.All(e=>castles.Any(c=>c.OwnerCharacterId==e)),"castle-for-every-playable-character");
        var minimum=castles.SelectMany(a=>castles.Where(b=>b.CharId>a.CharId).Select(b=>WorldCastlePlacement.Distance(a.X,a.Y,b.X,b.Y))).Min();
        Check(minimum>=free.Placement.MinCastleDistance,"no-castle-overlap min="+minimum);
        var snap2=WorldCastleSnapshot.FromJson(c2.PayloadJson)!;
        Check(snap2.Name=="XpWireBeta" && snap2.HallLevel==10 && snap2.Power==2000 && snap2.Civilization==1,"castle-snapshot-name-hall-power-civ");
        Check(service.EnsureCastle(2).X==c2.X && service.EnsureCastle(2).Y==c2.Y,"ensure-castle-idempotent");
        using(var db=service.Registry.Open())
        {
            Check(WorldCastlePlacement.Check(db,null,free.Placement,c2.X,c2.Y)==WorldPlacementCheck.Occupied,"placement-occupied"); // own spot: terrain-free (local-world-terrain-v2), c2+5 may be within the terrain clearance
            Check(WorldCastlePlacement.Check(db,null,free.Placement,10,10)==WorldPlacementCheck.OutsideMap,"placement-outside-margin");
            Check(WorldCastlePlacement.Check(db,null,free.Placement,c2.X,c2.Y,c2.CharId)==WorldPlacementCheck.Free,"placement-ignores-self");
        }
        // Concurrent placement of new characters never yields the same spot.
        var concurrent=new List<long>();
        using(var db=new NpgsqlConnection(connection))
        {
            db.Open();
            for(var i=0;i<6;i++)
            {
                var account=(long)WorldObjectRegistry.Scalar(db,null,"INSERT INTO accounts(login_name) VALUES($1) RETURNING id","world-par-"+run+"-"+i)!;
                var character=(long)WorldObjectRegistry.Scalar(db,null,"INSERT INTO characters(account_id,kingdom_id,name,civilization) VALUES($1,1,$2,1) RETURNING id",account,"Par"+run[..4]+i)!;
                WorldObjectRegistry.Exec(db,null,"INSERT INTO buildings(character_id,id,kind,level,state) VALUES($1,'1','city_hall',1,1)",character);
                concurrent.Add(character);
            }
        }
        var placed=concurrent.AsParallel().WithDegreeOfParallelism(6).Select(c=>WorldCastlePlacement.EnsureCastle(connection,c,free.Placement)).ToArray();
        Check(placed.Select(p=>(p.X,p.Y)).Distinct().Count()==placed.Length,"parallel-placement-distinct");

        // WP-1: views and fan-out.
        LocalGatewayDispatcher Dispatcher(long account,long character)=>new(protocol,new PostgresNativeGameStore(connection,account,character),clock);
        long AccountOf(long character){using var db=service.Registry.Open();return (long)WorldObjectRegistry.Scalar(db,null,"SELECT account_id FROM characters WHERE id=$1",character)!;}
        var far=extra[^1];
        var a=service.Open(new PostgresNativeGameStore(connection,1,1),Dispatcher(1,1));
        var b=service.Open(new PostgresNativeGameStore(connection,2,2),Dispatcher(2,2));
        var cFar=service.Open(new PostgresNativeGameStore(connection,AccountOf(far),far),Dispatcher(AccountOf(far),far));
        var enter=Decode(protocol,a.EnterWorldMap());
        var ack=enter.Single(f=>f.Name=="ApiEnterWorldMapAck").Fields;
        var ownCastle=(IReadOnlyDictionary<string,object?>)ack["Castle"]!;
        Check(Pos(ownCastle)==((float)c1.X,(float)c1.Y) && (long)ownCastle["PlayerId"]! ==1_000_001 && (int)ack["Width"]! ==7200,"enter-world-map-own-castle");
        // local-world-simple-v1: 1092 after leaving a dungeon/scenario (WorldMgr.RefreshSimpleData) gets the typed ack.
        var simple=Decode(protocol,a.Reply(protocol.TryDecodeFrame(protocol.Frame("ApiEnterWorldMapSimpleReq",new Dictionary<string,object?>()),out var simpleReq,out _)?simpleReq!:throw new InvalidDataException("1092 encode"))).Single();
        Check(simple.Name=="ApiEnterWorldMapSimpleAck" && (string)simple.Fields["MapID"]! =="" && Convert.ToInt32(simple.Fields["Tick"])>=0 && WorldMapSession.Handles(1092),"1092-enter-world-map-simple-typed-ack");        b.EnterWorldMap();cFar.EnterWorldMap();
        var view=Decode(protocol,a.UpdateView(View(1004,c1.X,c1.Y,1)));
        var ntf=view.Single(f=>f.Name=="ApiWorldMapNtf").Fields;
        var ids=Castles(ntf).Select(c=>(long)((IReadOnlyDictionary<string,object?>)c["Char"]!)["Id"]!).ToArray();
        Check(ids.Contains(1_000_001) && ids.Contains(1_000_002),"view-contains-own-and-character2");
        var foreign=Castles(ntf).Single(c=>(long)c["PlayerId"]! ==1_000_002);
        Check((string)foreign["Name"]! =="XpWireBeta" && (int)foreign["TownCenterLevel"]! ==10 && (long)foreign["Power"]! ==2000 && (int)foreign["Civilization"]! ==1,"foreign-castle-name-level-power-civ");
        Check(view.Any(f=>f.Name=="ApiCommAck" && (int)f.Fields["Api"]! ==1004),"update-view-commack");
        static bool HasLegacyFood(IReadOnlyDictionary<string,object?> n)=>n.GetValueOrDefault("Rss") is System.Collections.IEnumerable r &&
            r.Cast<IReadOnlyDictionary<string,object?>>().Any(x=>(long)((IReadOnlyDictionary<string,object?>)x["Char"]!)["Id"]! ==2);
        Check(HasLegacyFood(ntf),"legacy-prototype-food-for-spawn-owner");
        var farCastle=service.Registry.Get(WorldCharIds.Castle(far))!;
        Check(!HasLegacyFood(Decode(protocol,b.UpdateView(View(1161,c2.X,c2.Y,1))).Single(f=>f.Name=="ApiWorldMapNtf").Fields),"no-legacy-food-for-other-characters");
        // Far session looks at an empty area far from all castles.
        Decode(protocol,cFar.UpdateView(View(1004,6500,600,1)));
        Check(!cFar.Known.Contains(1_000_001),"far-view-excludes-character1");
        Drain(protocol,a);Drain(protocol,b);Drain(protocol,cFar);
        service.PumpOnce();Drain(protocol,a);Drain(protocol,b);Drain(protocol,cFar);

        // Move castle 2 a little: A (viewer) and B (owner) receive CastleUpdate, far session nothing.
        var moved=service.Registry.Move(c2.CharId,c2.X+1,c2.Y+1);
        var change=new WorldChange(moved.CharId,moved,moved.Revision,moved.X,moved.Y);
        var targets=service.Targets(change);
        Check(targets.Contains(a.Id) && targets.Contains(b.Id) && !targets.Contains(cFar.Id),"fan-out-targets-viewers-and-owner");
        Check(service.PumpOnce()==2,"pump-delivers-two-targets");
        var aFrames=Drain(protocol,a);
        Check(aFrames.Any(f=>f.Name=="ApiCastleUpdateNtf" && Pos((IReadOnlyDictionary<string,object?>)f.Fields["Castle"]!)==((float)moved.X,(float)moved.Y)),"viewer-gets-castle-update");
        Check(Drain(protocol,b).Any(f=>f.Name=="ApiCastleUpdateNtf") && Drain(protocol,cFar).Count==0,"owner-updated-far-silent");
        // Move castle 2 out of A's view: A gets CharDisappear, B (owner) still CastleUpdate.
        var away=service.Registry.Move(c2.CharId,6000,1200);
        service.PumpOnce();
        Check(Drain(protocol,a).Any(f=>f.Name=="ApiCharDisappearNtf" && (long)f.Fields["CharId"]! ==c2.CharId) && !a.Known.Contains(c2.CharId),"viewer-gets-disappear");
        Check(Drain(protocol,b).Any(f=>f.Name=="ApiCastleUpdateNtf"),"owner-always-updated");
        // Generic registered object (resource field payload) in A's view, then removed.
        var rss=service.Registry.Create(WorldObjectKind.Resource,null,c1.X+30,c1.Y-30,1f,JsonSerializer.Serialize(new
        {
            wire="Rss",fields=new Dictionary<string,object?>
            {
                ["Char"]=new Dictionary<string,object?>{["Id"]=0,["Type"]=6,["Pos"]=new{X=0,Y=0},["Radius"]=1,["Dir"]=new{X=0,Y=1},["AllianceId"]=0},
                ["ResType"]=1,["Level"]=1,["Max"]=157500d,["Remain"]=157500d,["UpdateTime"]=0,["Speed"]=0d,["Troops"]=Array.Empty<object>()
            }
        }));
        service.PumpOnce();
        var rssFrames=Drain(protocol,a);
        Check(rssFrames.Any(f=>f.Name=="ApiRssUpdateNtf" && (long)((IReadOnlyDictionary<string,object?>)((IReadOnlyDictionary<string,object?>)f.Fields["Rss"]!)["Char"]!)["Id"]! ==rss.CharId),"registered-object-fan-out");
        var charAck=Decode(protocol,a.CharReq(new(1190,"ApiCharReq",new Dictionary<string,object?>{["CharId"]=rss.CharId})));
        Check(charAck.Any(f=>f.Name=="ApiCharAck" && (int)f.Fields["CharType"]! ==6),"char-req-registered-object");
        var castleAck=Decode(protocol,a.CharReq(new(1190,"ApiCharReq",new Dictionary<string,object?>{["CharId"]=farCastle.CharId})));
        Check(castleAck.Any(f=>f.Name=="ApiCharAck" && (int)f.Fields["CharType"]! ==3),"char-req-castle");
        service.Registry.Remove(rss.CharId);service.PumpOnce();
        Check(Drain(protocol,a).Any(f=>f.Name=="ApiCharDisappearNtf" && (long)f.Fields["CharId"]! ==rss.CharId),"removed-object-disappears");
        // RemoveList: B looks away from its castle region; previously known castles are removed.
        b.UpdateView(View(1004,c1.X,c1.Y,1));
        var bAway=Decode(protocol,b.UpdateView(View(1004,500,6500,1))).Single(f=>f.Name=="ApiWorldMapNtf").Fields;
        var removeList=((System.Collections.IEnumerable)bAway["RemoveList"]!).Cast<object>().Select(Convert.ToInt64).ToArray();
        Check(removeList.Contains(1_000_001) && !removeList.Contains(c2.CharId),"remove-list-excludes-own-castle");

        // WP-2: relocation without item consumption (item path needs the recovery inventory).
        // local-world-terrain-v2: the nearest terrain-free spot to c1 + (300,300).
        var (targetX,targetY)=WorldCastlePlacement.NearestCandidates(free.Placement,c1.X+300,c1.Y+300).First();
        var check=Decode(protocol,a.RelocateCheck(new(1031,"ApiRelocateCheckReq",new Dictionary<string,object?>{["Pos"]=new Dictionary<string,object?>{["X"]=(float)targetX,["Y"]=(float)targetY},["ItemId"]=44})));
        Check((int)check.Single().Fields["Code"]! ==1,"relocate-check-free");
        var occupied=Decode(protocol,a.RelocateCheck(new(1031,"ApiRelocateCheckReq",new Dictionary<string,object?>{["Pos"]=new Dictionary<string,object?>{["X"]=(float)away.X,["Y"]=(float)away.Y},["ItemId"]=44})));
        Check((int)occupied.Single().Fields["Code"]! ==131,"relocate-check-occupied");
        var outside=Decode(protocol,a.RelocateCheck(new(1031,"ApiRelocateCheckReq",new Dictionary<string,object?>{["Pos"]=new Dictionary<string,object?>{["X"]=5f,["Y"]=5f},["ItemId"]=44})));
        Check((int)outside.Single().Fields["Code"]! ==314,"relocate-check-outside");
        var key=Guid.NewGuid().ToString("N");
        var point=a.Relocate(new(1030,"ApiRelocateReq",new Dictionary<string,object?>{["Type"]=1,["Pos"]=new Dictionary<string,object?>{["X"]=(float)targetX,["Y"]=(float)targetY}}),key);
        var pointFrames=Decode(protocol,point.Success!);
        var relocateNtf=pointFrames.Single(f=>f.Name=="ApiRelocateNtf").Fields;
        Check(Pos((IReadOnlyDictionary<string,object?>)relocateNtf["Castle"]!)==((float)targetX,(float)targetY) &&
              Pos((IReadOnlyDictionary<string,object?>)relocateNtf["From"]!)==((float)c1.X,(float)c1.Y) && (int)relocateNtf["Type"]! ==2,"relocate-point-ntf");
        Check(pointFrames.Any(f=>f.Name=="ApiCommAck" && (int)f.Fields["Api"]! ==1030 && (int)f.Fields["Code"]! ==1),"relocate-point-commack");
        var afterMove=Decode(protocol,a.UpdateView(View(1004,targetX,targetY,1))).Single(f=>f.Name=="ApiWorldMapNtf").Fields;
        Check(((System.Collections.IEnumerable)afterMove["RemoveList"]!).Cast<object>().Select(Convert.ToInt64).Contains(2L) && !HasLegacyFood(afterMove),"legacy-food-removed-after-teleport");
        using(var db=service.Registry.Open())
            Check(WorldObjectRegistry.Scalar(db,null,"SELECT count(*) FROM world_relocations WHERE character_id=1 AND operation_key=$1 AND item_id IS NULL AND to_x=$2 AND to_y=$3",key,Math.Round(targetX,2),Math.Round(targetY,2)) is 1L,"relocation-receipt-persisted");
        service.PumpOnce();
        Check(!Drain(protocol,a).Any(f=>f.Name=="ApiCastleUpdateNtf"),"no-duplicate-own-update-after-relocate-ntf");
        var blocked=a.Relocate(new(1030,"ApiRelocateReq",new Dictionary<string,object?>{["Type"]=1,["Pos"]=new Dictionary<string,object?>{["X"]=(float)away.X,["Y"]=(float)away.Y}}),Guid.NewGuid().ToString("N"));
        Check(blocked.Denial is not null && (int)Decode(protocol,blocked.Denial).Single().Fields["Code"]! ==131,"relocate-into-castle-denied");
        var random=a.Relocate(new(1030,"ApiRelocateReq",new Dictionary<string,object?>{["Type"]=2}),Guid.NewGuid().ToString("N"));
        var randomCastle=service.Registry.Get(1_000_001)!;
        Check(random.Success is not null && free.Placement.InsideMargin(randomCastle.X,randomCastle.Y),"relocate-random");
        var afterAll=service.Registry.All(WorldObjectKind.Castle);
        var minAfter=afterAll.SelectMany(x=>afterAll.Where(y=>y.CharId>x.CharId).Select(y=>WorldCastlePlacement.Distance(x.X,x.Y,y.X,y.Y))).Min();
        Check(minAfter>=free.Placement.MinCastleDistance,"no-overlap-after-relocations");
        var events=service.Registry.EventsAfter(0,4096);
        Check(events.Zip(events.Skip(1)).All(p=>p.First.Id<p.Second.Id && p.First.Revision<p.Second.Revision),"events-and-revisions-monotonic");
        service.Close(a);service.Close(b);service.Close(cFar);
        Check(service.Sessions.Count==0,"sessions-unregistered");
        Console.WriteLine("WORLD_MAP_COMPONENT_CHECKS_PASSED="+_passed);
    }

    // Item path: teleport items 44/45 through the one shared recovered inventory.
    public static void RunItemRelocation(Rok.ProtocolInputs.VerifiedNativeProtocolInput input,RecoveredNativeRules recovered,string configPath)
    {
        var connection=Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION")!;
        var root=Environment.GetEnvironmentVariable("ROK_LANDING_ROOT")!;
        var test=Environment.GetEnvironmentVariable("ROK_RETAINED_TEST_ROOT")!;
        var catalog=Path.Combine(root,"data/native-hero-experience-catalog-20260927/tables.json");
        var heroCatalog=Path.Combine(root,"data/native-power-catalog-20260927/tables.json");
        var retained=Rok.ProtocolInputs.VerifiedRestoredDocuments.Load(Path.Combine(test,"features/scout-exploration/20261002T094651681779Z-source/after-sql.json"));
        var codec=Rok.Inventory.NativeItemDocumentCodec.FromRecoveredSchema(input,catalog,retained);
        // Same admission as the live local-game environment (barracks2 count migration history).
        var ddl=Environment.GetEnvironmentVariable("ROK_TRAINING_COUNT_DDL");var expression=Environment.GetEnvironmentVariable("ROK_TRAINING_COUNT_EXPRESSION");
        var countHistory=ddl is null || expression is null?null:Rok.ProtocolInputs.VerifiedNativeTrainingCountHistoryAdmission.FromCoordinatorPins(ddl,expression);
        var speedups=NativeBuildingSpeedups.FromConfiguration(Environment.GetEnvironmentVariable("ROK_RECOVERY_RULE_EXTENSIONS"),codec,retained,catalog,recovered.CityUpgrades,recovered.Input,countHistory)
            ??throw new InvalidDataException("Configured original inventory rules required");
        var hero=Rok.Persistence.NativeHeroDocumentCodec.FromRecoveredSchema(input,heroCatalog,retained);
        using var progression=new Rok.Progression.NativeHeroXpTransactionStore(connection,hero,codec,catalog);
        progression.AdmitRetainedReadOnlyHistory(retained);progression.Initialize();progression.AdmitRetainedItemContinuation(speedups.Inventory);
        using var cities=new Rok.CityUpgradeV286.CityUpgradeStore(connection,recovered.CityUpgrades,(db,tx,a,c,j)=>{},speedups:speedups);
        var spawn=LocalGatewayDispatcher.LegacyMapSpawn();
        var config=(WorldMapConfig.Load(configPath,spawn.X,spawn.Y)??throw new InvalidDataException("worldMap must be enabled")) with{ConsumeItems=true,LegacyPrototypeObjects=false};
        var protocol=new VersionedProtocolAdapter(input.SchemaPath);
        using var service=new WorldMapService(config,connection,protocol,new NativeWorldClock(),null,cities,null,backgroundPump:false);
        service.Initialize();
        using var db=new NpgsqlConnection(connection);db.Open();
        long Count(int id)=>WorldObjectRegistry.Scalar(db,null,"SELECT item_count FROM native_item_state WHERE character_id=2 AND item_id=$1",id) as long? ?? 0;
        var start=progression.ReadBootstrap(2,2);
        var grant=cities.GrantWorldTeleportTestItems(2,2,2,config.PointItemId,config.RandomItemId,Guid.NewGuid().ToString("N"));
        Check(grant is not null && Count(44)>=2 && Count(45)>=2,"explicit-test-teleport-items-granted");
        Check(cities.GrantWorldTeleportTestItems(2,2,2,config.PointItemId,config.RandomItemId,Guid.NewGuid().ToString("N")) is null,"test-grant-once-only");
        var session=service.Open(new PostgresNativeGameStore(connection,2,2),new LocalGatewayDispatcher(protocol,new PostgresNativeGameStore(connection,2,2),new NativeWorldClock()));
        session.EnterWorldMap();
        var before44=Count(44);var castle=service.Registry.Get(1_000_002)!;
        var target=WorldCastlePlacement.NearestCandidates(config.Placement,castle.X-420,castle.Y+360).First(); // local-world-terrain-v2
        var point=session.Relocate(new(1030,"ApiRelocateReq",new Dictionary<string,object?>{["Type"]=1,["Pos"]=new Dictionary<string,object?>{["X"]=(float)target.X,["Y"]=(float)target.Y}}),Guid.NewGuid().ToString("N"));
        Check(point.Success is not null && point.ItemEventId>0 && Count(44)==before44-1,"point-teleport-consumes-item-44");
        var moved=service.Registry.Get(1_000_002)!;
        Check(moved.X==target.X && moved.Y==target.Y,"castle-moved-with-item");
        var delivery=progression.ReadDeliveryAfter(2,2,start.Cursor);
        Check(delivery.Events.Any(e=>e.Items?.Items.Any(i=>i.Id==44 && i.Count==before44-1)==true),"item-delivery-carries-new-44-count");
        var before45=Count(45);
        var random=session.Relocate(new(1030,"ApiRelocateReq",new Dictionary<string,object?>{["Type"]=2}),Guid.NewGuid().ToString("N"));
        Check(random.Success is not null && Count(45)==before45-1,"random-teleport-consumes-item-45");
        // Step towards the map centre: the random teleport may have placed the castle near an edge (integration wave2).
        static double Step(double x)=>x<3600?100:-100;
        for(var guard=0;Count(44)>0;guard++)
        {
            if(guard>=200)throw new InvalidOperationException("Point teleports did not consume the remaining items");
            var at=service.Registry.Get(1_000_002)!;
            var next=WorldCastlePlacement.NearestCandidates(config.Placement,at.X+Step(at.X),target.Y).First(); // local-world-terrain-v2
            session.Relocate(new(1030,"ApiRelocateReq",new Dictionary<string,object?>{["Type"]=1,["Pos"]=new Dictionary<string,object?>{["X"]=(float)next.X,["Y"]=(float)next.Y}}),Guid.NewGuid().ToString("N"));
        }
        var still=service.Registry.Get(1_000_002)!;
        var noneAt=WorldCastlePlacement.NearestCandidates(config.Placement,still.X+Step(still.X),still.Y).First(); // local-world-terrain-v2
        var none=session.Relocate(new(1030,"ApiRelocateReq",new Dictionary<string,object?>{["Type"]=1,["Pos"]=new Dictionary<string,object?>{["X"]=(float)noneAt.X,["Y"]=(float)noneAt.Y}}),Guid.NewGuid().ToString("N"));
        Check(none.Denial is not null && (int)Decode(protocol,none.Denial).Single().Fields["Code"]! ==151 && service.Registry.Get(1_000_002)!.Revision==still.Revision,"no-item-denied-without-move");
        using(var tx=db.BeginTransaction())
        {
            speedups.Inventory.Verify(db,tx,2,2);tx.Commit();
        }
        Check(true,"inventory-continuation-verifies-relocations");
        Check(progression.ReadBootstrap(2,2).Inventory.Items.Single(i=>i.Id==44).Count==0,"retained-history-and-bootstrap-still-valid");
        using(var tx=db.BeginTransaction())
        {
            WorldObjectRegistry.Exec(db,tx,"INSERT INTO world_relocations(account_id,character_id,operation_key,relocate_type,item_id,from_x,from_y,to_x,to_y,castle_revision,rule_revision,created_ms) VALUES(2,2,'orphan',1,44,1,1,2,2,1,'x',0)");
            try{speedups.Inventory.Verify(db,tx,2,2);throw new InvalidOperationException("Orphan relocation receipt admitted");}
            catch(InvalidDataException e) when(e.Message=="Unlinked item relocation receipts present"){Check(true,"orphan-relocation-receipt-rejected");}
            tx.Rollback();
        }
        service.Close(session);
        Console.WriteLine("WORLD_ITEM_RELOCATION_CHECKS_PASSED="+_passed);
    }
    internal sealed record Decoded(string Name,IReadOnlyDictionary<string,object?> Fields);
    internal static List<Decoded> Decode(VersionedProtocolAdapter protocol,byte[] bytes)
    {
        var list=new List<Decoded>();
        for(var offset=0;offset<bytes.Length;)
        {
            if(!protocol.TryDecodeFrame(bytes.AsSpan(offset),out var frame,out var used) || frame is null || used<=0)throw new InvalidDataException("Undecodable world frame");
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
    private static VersionedProtocolAdapter.GatewayFrame View(int api,double x,double y,int level)=>new(api,api==1004?"ApiUpdateViewReq":"ApiUpdateViewV3Req",
        new Dictionary<string,object?>{["Pos"]=new Dictionary<string,object?>{["X"]=(float)x,["Y"]=(float)y},["Level"]=level});
    private static IEnumerable<IReadOnlyDictionary<string,object?>> Castles(IReadOnlyDictionary<string,object?> ntf)=>
        ntf.GetValueOrDefault("Castles") is System.Collections.IEnumerable list?list.Cast<IReadOnlyDictionary<string,object?>>():[];
    private static (float,float) Pos(IReadOnlyDictionary<string,object?> o)
    {
        var p=o.ContainsKey("Char")?(IReadOnlyDictionary<string,object?>)((IReadOnlyDictionary<string,object?>)o["Char"]!)["Pos"]!:o;
        return((float)p["X"]!,(float)p["Y"]!);
    }
}
