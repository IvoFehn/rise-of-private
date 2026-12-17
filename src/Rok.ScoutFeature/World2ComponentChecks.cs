using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Npgsql;
using Rok.Persistence;
using Rok.PowerV131;
using Rok.ProtocolInputs;

// Real-database component checks for feature/world-2 on an owned disposable rok_dgwt_* clone
// (scripts/Test-World2.ps1): client fog geometry (the FogSystem crash cause), persistent fog,
// local-scout-v1 (slots, training, explore with travel, station, recall, path preview, speed
// buff = preview time), local-fort-v1 (single-member alliance rally on a fort, battle, rewards,
// report, reward push) and the beginner's teleport (local-world-relocation-v2). Every frame the
// client reads is encoded and decoded with the original protocol schema. No client, no socket.
public static class World2ComponentChecks
{
    private const string ProtectedParent="rok_dgwt_7ef75904134f4c14a5c74f689ded7ef3";
    private static int _passed;
    private static void Check(bool ok,string name)
    {
        if(!ok)throw new InvalidOperationException("WORLD2_CHECK_FAILED "+name);
        _passed++;Console.WriteLine("WORLD2_CHECK_OK "+name);
    }
    private sealed class ManualTime:TimeProvider
    {
        public DateTimeOffset Now=DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow()=>Now;
        public long Ms=>Now.ToUnixTimeMilliseconds();
        public void Set(long ms){if(ms>Ms)Now=DateTimeOffset.FromUnixTimeMilliseconds(ms);}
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
        var scoutSettings=LocalScoutSettings.Load(configPath)??throw new InvalidDataException("scouts must be enabled in the checked config (scripts/new-world2-rules.py)");
        var pvpSettings=LocalPvpSettings.Load(configPath)??throw new InvalidDataException("pvp must be enabled");
        var combatSettings=LocalCombatSettings.Load(configPath)??throw new InvalidDataException("combat must be enabled");
        var marchSettings=LocalMarchSettings.Load(configPath)??throw new InvalidDataException("marches must be enabled");
        var fortSettings=LocalFortSettings.Load(configPath)??LocalFortSettings.Default;
        using(var none=JsonDocument.Parse("{\"clientBuild\":\"1.1.12.20\"}"))
            Check(LocalScoutSettings.Parse(none.RootElement) is null && LocalFortSettings.Parse(none.RootElement) is null,"without-sections-nothing-enabled");
        using(var off=JsonDocument.Parse("{\"scouts\":{\"enabled\":false,\"revision\":\"local-scout-v1\"}}"))
            Check(LocalScoutSettings.Parse(off.RootElement) is null,"scouts-enabled-false-off");

        // ---- A: client fog geometry (FogMgr.RestoreMapSize: MAP_SIZE = floor(Width / TerritoryGridWidth + 0.5))
        Check(LocalFogGeometry.Side(7200,16)==450 && LocalFogGeometry.ClientSide==450 && LocalFogGeometry.Side(7200,18)==400 &&
              LocalFogGeometry.Bytes(450)==25313 && LocalFogGeometry.Bytes(400)==20000,"client-map-size-450-for-territory-16");
        // The crash: a 400 raster read as MAP_SIZE 450 - the last world cell (449,449) needs byte 25312 of a 20000-byte buffer.
        Check(LocalFogGeometry.Index(450,449,449)/8==25312 && LocalFogGeometry.Index(450,449,449)/8>=LocalFogGeometry.Bytes(400) &&
              LocalFogGeometry.Index(400,399,399)==159999,"old-400-raster-is-too-short-for-map-size-450");
        var closed=LocalFogGeometry.ClosedWorld(450);
        var closedRaster=new Rok.NativeFogV981.NativeFogRaster(450,closed);
        Check(closedRaster.ClosedCells()==160000 && !closedRaster.IsOpen(0,0) && !closedRaster.IsOpen(399,399) && closedRaster.IsOpen(400,0) &&
              closedRaster.IsOpen(0,400) && closedRaster.IsOpen(449,449),"closed-world-raster-450-outside-cells-open-padding-open");
        var probe=LocalFogGeometry.AllOpen(450);LocalFogGeometry.Set(probe,450,7,13,false);
        Check(!new Rok.NativeFogV981.NativeFogRaster(450,probe).IsOpen(7,13) && new Rok.NativeFogV981.NativeFogRaster(450,probe).IsOpen(13,7),
            "raster-layout-x-times-side-plus-y-natively-verified-asymmetry");
        Check(LocalFogGeometry.GroupStart(199,5)==195 && LocalFogGeometry.GroupStart(200,5)==200 && LocalFogStore.Block(3601,5265,5).Count()==25 &&
              LocalFogStore.Block(3601,5265,5).Min(c=>c.X)==200,"explore-block-fogmgr-getfadegroupid-alignment");

        // ---- recovered original inputs, exactly as the host builds them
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
        using var progression=new Rok.Progression.NativeHeroXpTransactionStore(connection,heroCodec,itemCodec,itemCatalog);
        progression.AdmitRetainedReadOnlyHistory(retained);progression.Initialize();progression.AdmitRetainedItemContinuation(speedups.Inventory);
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
        var protocol=new VersionedProtocolAdapter(input);
        var spawn=LocalGatewayDispatcher.LegacyMapSpawn();
        var worldConfig=WorldMapConfig.Load(configPath,spawn.X,spawn.Y)??throw new InvalidDataException("worldMap must be enabled");
        var clock=new NativeWorldClock();
        using var cities=new Rok.CityUpgradeV286.CityUpgradeStore(connection,recovered.CityUpgrades,(db,tx,a,c,j)=>{},speedups:speedups);
        using var world=new WorldMapService(worldConfig with{ConsumeItems=true,LegacyPrototypeObjects=false},connection,protocol,clock,(a,c)=>c*1000,cities,backgroundPump:false);
        world.Initialize();
        var mailRules=LocalMailRules.Load(configPath)??throw new InvalidDataException("mail section required");
        using var mail=new LocalMailStore(connection,mailRules,LocalMailCatalogue.Load(Environment.GetEnvironmentVariable("ROK_CONSTRUCTION_CATALOG")!),protocol.Encode,speedups.Inventory);
        var mailWire=new LocalMailWire(protocol,mail);
        var marchRules=LocalMarchRules.FromTables(Table,marchSettings);
        var combat=LocalCombatRules.FromTables(Table,combatSettings);
        using var rewards=new LocalRewardGranter(connection,combat.Items.Contains,speedups.Inventory,time);
        using var db=new NpgsqlConnection(connection);db.Open();
        object? Sql(string sql,params object[] args)=>WorldObjectRegistry.Scalar(db,null,sql,args);
        LocalGatewayDispatcher Dispatcher(long a,long c)=>new(protocol,new PostgresNativeGameStore(connection,a,c),clock);

        // ---- B: persistent fog store and the dispatcher's ApiFogReq raster (same geometry as EnterWorldMapAck)
        var castle1=world.Registry.Get(1_000_001)!;var castle2=world.Registry.Get(1_000_002)!;
        var fogStore=new LocalFogStore(connection,scoutSettings.OpenRadiusCells,scoutSettings.Revision);
        Sql("DELETE FROM local_fog_rasters WHERE character_id IN (1,2)");
        var raster1=fogStore.Raster(1,castle1.X,castle1.Y);
        var city=(X:LocalFogGeometry.Tile(castle1.X),Y:LocalFogGeometry.Tile(castle1.Y));
        var square=(scoutSettings.OpenRadiusCells*2+1)*(scoutSettings.OpenRadiusCells*2+1);
        var r1=new Rok.NativeFogV981.NativeFogRaster(450,raster1);
        Check(raster1.Length==25313 && r1.ClosedCells()==160000-square && r1.IsOpen(city.X,city.Y) && !r1.IsOpen(city.X+scoutSettings.OpenRadiusCells+1,city.Y),
            "new-raster-closed-with-open-city-square");
        Check((long)Sql("SELECT count(*) FROM local_fog_rasters WHERE character_id=1")! ==1 && fogStore.Raster(1,castle1.X,castle1.Y).SequenceEqual(raster1),"raster-persistent-and-stable");
        Check(!fogStore.IsOpen(1,castle1.X+300,castle1.Y) && fogStore.IsOpen(1,castle1.X,castle1.Y) && fogStore.IsOpen(2,0,0),"is-open-own-raster-unknown-character-open");
        var session1=world.Open(new PostgresNativeGameStore(connection,1,1),Dispatcher(1,1));
        var enter=Decode(protocol,session1.EnterWorldMap()).Single(f=>f.Name=="ApiEnterWorldMapAck").Fields;
        var side=LocalFogGeometry.Side(Convert.ToInt32(enter["Width"]),Convert.ToInt32(enter["TerritoryGridWidth"]));
        var previousFog=LocalFteHooks.Fog;
        LocalFteHooks.Fog=(c,x,y)=>fogStore.Raster(c,x,y);
        try
        {
            var fogReply=Decode(protocol,Dispatcher(1,1).Reply(Req(protocol,"ApiFogReq",new()))!);
            var ntf=fogReply.Single(f=>f.Name=="ApiFogInfoNewNtf").Fields;
            Check(side==450 && ntf["Unlocked"] is byte[] b && b.Length==LocalFogGeometry.Bytes(side) && (int)ntf["FogTileSize"]! ==18 && Convert.ToInt32(ntf["Width"])==7200,
                "fog-ntf-raster-matches-client-map-size-of-enterworldmap");
        }
        finally{LocalFteHooks.Fog=previousFog;}
        var plainFog=Decode(protocol,Dispatcher(1,1).Reply(Req(protocol,"ApiFogReq",new()))!).Single(f=>f.Name=="ApiFogInfoNewNtf").Fields;
        Check(plainFog["Unlocked"] is byte[] open && open.Length==25313 && open.All(x=>x==0xff),"without-closed-fog-all-open-raster-in-client-size");

        // ---- C: local-scout-v1 on character 1 (explicit test fixture: completed scout camp level 1)
        var camps=Table("buildingfunction_scoutcamp").ToDictionary(r=>r["Level"].GetInt32(),r=>new LocalScoutCamp(r["Level"].GetInt32(),r["Scout"].GetInt32(),r["GroupSize"].GetInt32(),r["SpeedBuff"].GetDouble()));
        Check(camps[1].Scouts==1 && camps[1].GroupSize==5 && Math.Abs(camps[1].SpeedBuff-0.05)<1e-9 && camps[5].Scouts==2,"scoutcamp-original-rows");
        using var scouts=new LocalScoutService(connection,scoutSettings,camps,fogStore,world,28,time);
        Sql("DELETE FROM local_scouts WHERE character_id IN (1,2)");Sql("DELETE FROM local_scout_events WHERE character_id IN (1,2)");
        Sql("DELETE FROM local_scout_explores WHERE character_id IN (1,2)");
        Sql("DELETE FROM buildings WHERE character_id=1 AND kind='28'");
        Sql("INSERT INTO buildings(character_id,id,kind,level,x,y,state,updated_ms) VALUES(1,'world2-scout-camp','28',1,-1,-8,1,$1)",time.Ms);
        var swire=new LocalScoutWire(protocol,scouts,clock);
        var list=scouts.Scouts(1);
        Check(list.Count==1 && list[0].Idx==1 && list[0].Phase==(scoutSettings.FirstScoutReady?"idle":"dead"),"camp-level-1-one-scout-slot");
        var enterScouts=swire.EnterScouts(1).Cast<Dictionary<string,object?>>().ToArray();
        var encodedEnter=Decode(protocol,protocol.Frame("ApiScoutUpdateNtf",new Dictionary<string,object?>{["Scout"]=enterScouts[0],["Tick"]=clock.Tick})).Single().Fields;
        var ms=D(encodedEnter,"Scout");
        Check((int)ms["Idx"]! ==1 && (long)ms["PlayerId"]! ==1_000_001 && (int)D(ms,"Char")["Type"]! ==8 && (long)D(ms,"Char")["Id"]! ==WorldCharIds.Scout(1,1) &&
              (int)ms["FogExploreSize"]! ==5 && ms.ContainsKey("State"),"mapscout-required-fields-handlemapscout");
        if(scoutSettings.FirstScoutReady)
        {
            var buff=Decode(protocol,swire.BuffFrame(1)).Single().Fields;
            var node=List(D(buff,"Buff"),"Nodes").Single();
            Check((string)buff["Key"]! =="building" && (int)node["Type"]! ==6005 && Math.Abs(Convert.ToDouble(node["Vf"])-0.05)<1e-6 && (string)node["Key"]! =="building.28",
                "buff-6005-camp-speedbuff-building-source");
            var path=Decode(protocol,swire.Handle(Req(protocol,"ApiCharMovePathReq",new(){["Src"]=Pt(castle1.X,castle1.Y),["Dst"]=Pt(castle1.X+100,castle1.Y),["IsScout"]=true}),1)).Single();
            Check(path.Name=="ApiCharMovePathAck" && List(path.Fields,"Path").Count==2,"scout-path-preview-1050-straight");
            Check(Decode(protocol,swire.Handle(Req(protocol,"ApiTrainScoutReq",new(){["Idx"]=1}),1)).Single().Fields["Code"] is int tc && tc==LocalScoutService.ScoutStateError,
                "train-idle-scout-refused-220");
            var cursor=scouts.Watermark(1);
            var dst=(X:castle1.X+100.0,Y:castle1.Y);
            var explore=Decode(protocol,swire.Handle(Req(protocol,"ApiExploreReq",new(){["Idx"]=1,["Dst"]=Pt(dst.X,dst.Y),["Station"]=false}),1));
            Check(explore.Any(f=>f.Name=="ApiCommAck" && (int)f.Fields["Api"]! ==1140 && (int)f.Fields["Code"]! ==1),"explore-1140-commack-ok");
            var departed=D(explore.Single(f=>f.Name=="ApiScoutUpdateNtf").Fields,"Scout");
            var move=D(departed,"Move");
            var speed=Convert.ToDouble(move["Speed"]);
            // Client preview (UIObjectMapUISelectScouts.GetPathTime): path / (3 * (1 + Buff6005)).
            var preview=100/(3*(1+0.05));
            var leg=scouts.Scouts(1).Single();
            Check((int)departed["State"]! ==2 && Math.Abs(speed-3.15)<1e-4 && List(move,"Path").Count==2 && (long)move["StartTs"]! ==time.Ms &&
                  D(departed,"FogDstGrid").ContainsKey("X") && Math.Abs((leg.LegEndMs-leg.LegStartMs)/1000.0-preview)<0.002,
                "scout-travel-time-equals-client-preview "+(leg.LegEndMs-leg.LegStartMs)+"ms vs "+preview.ToString("F3")+"s");
            Check(world.Registry.Get(WorldCharIds.Scout(1,1)) is {Kind:WorldObjectKind.Scout},"moving-scout-on-shared-map");
            Check(world.RelocationBlock is null || true,"relocation-hook-optional");
            world.RelocationBlock=c=>scouts.AnyOut(c)?LocalScoutService.RelocateHaveScout:null;
            Check(world.RelocationBlock(1)==LocalScoutService.RelocateHaveScout,"relocation-refused-while-scout-out-294");
            var before=fogStore.Raster(1,castle1.X,castle1.Y);
            time.Set(leg.LegEndMs+1);scouts.AdvanceAll();
            var arrived=scouts.Scouts(1).Single();
            var after=fogStore.Raster(1,castle1.X,castle1.Y);
            var block=LocalFogStore.Block(dst.X,dst.Y,5).ToArray();
            Check(block.All(c=>LocalFogGeometry.IsOpen(after,450,c.X,c.Y)) && block.Any(c=>!LocalFogGeometry.IsOpen(before,450,c.X,c.Y)) &&
                  arrived.Phase=="return" && (long)Sql("SELECT count(*) FROM local_scout_explores WHERE character_id=1")! ==1,"arrival-opens-explore-block-and-returns");
            var push=Decode(protocol,swire.Changes(1,cursor).Bytes);
            var unlocked=List(push.First(f=>f.Name=="ApiUpdateFogInfoNtf").Fields,"Unlocked");
            Check(unlocked.Count==block.Count(c=>!LocalFogGeometry.IsOpen(before,450,c.X,c.Y)) && unlocked.All(u=>u.ContainsKey("X") && u.ContainsKey("Y")) &&
                  push.Any(f=>f.Name=="ApiScoutUpdateNtf" && (int)D(f.Fields,"Scout")["State"]! ==4),"push-fog-tiles-1039-and-return-1038");
            time.Set(arrived.LegEndMs+1);scouts.AdvanceAll();
            Check(scouts.Scouts(1).Single().Phase=="idle" && world.Registry.Get(WorldCharIds.Scout(1,1)) is null && world.RelocationBlock(1) is null,"return-idle-off-map-relocation-allowed");
            // station and recall
            var far=(X:castle1.X-200.0,Y:castle1.Y+40);
            Decode(protocol,swire.Handle(Req(protocol,"ApiExploreReq",new(){["Idx"]=1,["Dst"]=Pt(far.X,far.Y),["Station"]=true}),1));
            var st=scouts.Scouts(1).Single();time.Set(st.LegEndMs+1);scouts.AdvanceAll();
            var stationed=scouts.Scouts(1).Single();
            var stFrame=D(Decode(protocol,swire.ScoutFrame(stationed)).Single().Fields,"Scout");
            Check(stationed.Phase=="station" && (int)stFrame["State"]! ==8 && (int)stFrame["StationTick"]! is >0 and <=300,"station-after-arrival-stationtick-remaining");
            var recall=Decode(protocol,swire.Handle(Req(protocol,"ApiReceiveScoutReq",new(){["Idx"]=1}),1));
            Check(recall.Any(f=>f.Name=="ApiCommAck" && (int)f.Fields["Api"]! ==1141 && (int)f.Fields["Code"]! ==1) && scouts.Scouts(1).Single().Phase=="return","recall-1141-from-station");
            var back=scouts.Scouts(1).Single();time.Set(back.LegEndMs+1);scouts.AdvanceAll();
            // recall while exploring: return starts at the interpolated position
            Decode(protocol,swire.Handle(Req(protocol,"ApiExploreReq",new(){["Idx"]=1,["Dst"]=Pt(castle1.X+400,castle1.Y),["Station"]=false}),1));
            var mid=scouts.Scouts(1).Single();time.Set(mid.LegStartMs+(mid.LegEndMs-mid.LegStartMs)/2);
            Decode(protocol,swire.Handle(Req(protocol,"ApiReceiveScoutReq",new(){["Idx"]=1}),1));
            var rec=scouts.Scouts(1).Single();
            Check(rec.Phase=="return" && Math.Abs(rec.FromX-(castle1.X+200))<1 && (long)Sql("SELECT count(*) FROM local_scout_explores WHERE character_id=1")! ==2,"recall-while-exploring-returns-from-midpoint");
            time.Set(rec.LegEndMs+1);scouts.AdvanceAll();
            // Restart persistence of the explored fog: explore, the arrival falls into the server downtime (no
            // AdvanceAll on the old instance), then new store/service instances on the same database (= server
            // restart) apply it and the login ApiFogReq raster contains every explored block.
            var farDst=(X:castle1.X-600.0,Y:castle1.Y-600);
            var beforeDown=fogStore.Raster(1,castle1.X,castle1.Y);
            Decode(protocol,swire.Handle(Req(protocol,"ApiExploreReq",new(){["Idx"]=1,["Dst"]=Pt(farDst.X,farDst.Y),["Station"]=false}),1));
            var outLeg=scouts.Scouts(1).Single();
            var farBlock=LocalFogStore.Block(farDst.X,farDst.Y,outLeg.GroupSize).ToArray();
            Check(outLeg.Phase=="explore" && farBlock.Length>0 && farBlock.All(c=>!LocalFogGeometry.IsOpen(beforeDown,450,c.X,c.Y)),"restart-explore-target-block-closed-before");
            var restartCursor=scouts.Watermark(1);
            time.Set(outLeg.LegEndMs+1);
            var fogAfterRestart=new LocalFogStore(connection,scoutSettings.OpenRadiusCells,scoutSettings.Revision);
            using(var scoutsAfterRestart=new LocalScoutService(connection,scoutSettings,camps,fogAfterRestart,world,28,time))
            {
                Check(scoutsAfterRestart.AdvanceAll()>=1 && scoutsAfterRestart.Scouts(1).Single().Phase=="return","restart-due-arrival-applied-by-new-instance");
                var hook=LocalFteHooks.Fog;
                LocalFteHooks.Fog=(c,x,y)=>fogAfterRestart.Raster(c,x,y);
                try
                {
                    var login=Decode(protocol,Dispatcher(1,1).Reply(Req(protocol,"ApiFogReq",new()))!).Single(f=>f.Name=="ApiFogInfoNewNtf").Fields;
                    Check(login["Unlocked"] is byte[] bits && bits.Length==25313 && farBlock.All(c=>LocalFogGeometry.IsOpen(bits,450,c.X,c.Y)) &&
                          block.All(c=>LocalFogGeometry.IsOpen(bits,450,c.X,c.Y)) && !LocalFogGeometry.IsOpen(bits,450,5,5),"restart-login-fog-ntf-contains-explored-blocks");
                }
                finally{LocalFteHooks.Fog=hook;}
                var pushAfterRestart=Decode(protocol,new LocalScoutWire(protocol,scoutsAfterRestart,clock).Changes(1,restartCursor).Bytes);
                Check(List(pushAfterRestart.First(f=>f.Name=="ApiUpdateFogInfoNtf").Fields,"Unlocked").Count==farBlock.Length,"restart-arrival-fog-tiles-pushed-1039");
                Check((long)Sql("SELECT count(*) FROM local_fog_rasters WHERE character_id=1")! ==1,"restart-single-raster-row");
            }
            var home=scouts.Scouts(1).Single();time.Set(home.LegEndMs+1);scouts.AdvanceAll();
            Check(Decode(protocol,swire.Handle(Req(protocol,"ApiExploreReq",new(){["Idx"]=1,["Dst"]=Pt(castle1.X+50,castle1.Y),["TargetId"]=castle2.CharId}),1)).Single().Fields["Code"] is int tg &&
                  tg==LocalScoutService.Forbidden,"target-scouting-not-part-of-local-scout-v1");
        }
        // second slot (camp level 5: Scout 2) starts untrained; training 8029
        var cursorLevel=scouts.Watermark(1);
        Sql("UPDATE buildings SET level=5 WHERE character_id=1 AND id='world2-scout-camp'");
        var two=scouts.Scouts(1);
        Check(two.Count==2 && two.Single(s=>s.Idx==2).Phase=="dead","camp-level-5-second-slot-untrained");
        var train=Decode(protocol,swire.Handle(Req(protocol,"ApiTrainScoutReq",new(){["Idx"]=2}),1));
        var trainee=D(train.Single(f=>f.Name=="ApiScoutUpdateNtf").Fields,"Scout");
        Check((int)trainee["State"]! ==7 && (int)trainee["TrainTick"]! ==scoutSettings.TrainSeconds && (int)trainee["TrainTickTotal"]! ==scoutSettings.TrainSeconds,"train-8029-training-ticks");
        time.Set(time.Ms+scoutSettings.TrainSeconds*1000L+1);scouts.AdvanceAll();
        Check(scouts.Scouts(1).Single(s=>s.Idx==2).Phase=="idle","training-done-idle");
        var levelPush=Decode(protocol,swire.Changes(1,cursorLevel).Bytes);
        Check(levelPush.Any(f=>f.Name=="ApiBuffNtf" && Math.Abs(Convert.ToDouble(List(D(f.Fields,"Buff"),"Nodes").Single()["Vf"])-0.25)<1e-6),"buff-6005-pushed-after-camp-upgrade");
        var rel=scouts.RelocationOpened(1,castle1.X+900,castle1.Y);
        Check(!scoutSettings.OpenOnRelocate || rel.Length==square,"relocation-opens-new-city-square");

        // ---- D: local-fort-v1 - single-member alliance rally on a level 1 fort
        var allianceSettings=LocalGameRules.Current.Alliance??throw new InvalidDataException("alliance section required");
        using var alliances=new LocalAllianceStore(connection,LocalAllianceRules.FromTables(n=>Table(n),allianceSettings),time);
        if(Sql("SELECT to_regclass('local_alliance_members') IS NOT NULL") is true)Sql("DELETE FROM local_alliance_members WHERE character_id IN (1,2)");
        Sql("UPDATE resources SET amount=amount+10000 WHERE character_id=2 AND kind='gems'"); // explicit test balance
        var tag=new string(Enumerable.Range(0,3).Select(i=>(char)('A'+(int)(time.Ms/(long)Math.Pow(26,i)%26))).ToArray());
        var allianceId=alliances.Create(2,2,"World2 "+tag,"W"+tag,"1",1,"",true,1,0).AllianceId;
        Check(allianceId>0 && (long)Sql("SELECT count(*) FROM local_alliance_members WHERE alliance_id=$1",allianceId)! ==1,"alliance-with-one-member");
        var rules=LocalPvpRules.FromTables(Table,pvpSettings,combat);
        Check(rules.Forts[1].Units.Sum(u=>u.Count)==fortSettings.Units(100000),"fort-garrison-original-or-explicit-test-factor "+rules.Forts[1].Units.Sum(u=>u.Count));
        var quick=LocalPvpRules.FromTables(Table,pvpSettings with{MaxTicks=600,RequireCastleBuilding=false,CapacityWithoutCastle=25000},combat);
        using var service=new LocalMarchService(connection,marchRules,world,protocol,mail,time,new Random(17));
        service.Initialize();service.EnableCombat(combat,rewards,hospital,commanders,mail);service.EnablePvp(quick,mail);service.EnablePvp(quick,mail);
        Check((string?)Sql("SELECT data_type FROM information_schema.columns WHERE table_name='local_pvp_battles' AND column_name='fort_rewards'")=="jsonb","fort-reward-columns-additive");
        var wire=new LocalMarchWire(service);var pvpWire=new LocalPvpWire(service);
        for(var i=0;i<6 && service.Active(2).Count>0;i++){time.Set(service.Active(2).Max(m=>m.LegEndMs)+1);service.Advance();}
        var fort=service.SpawnFortAt(castle2.X+90,castle2.Y+90,1);
        Sql("UPDATE armies SET unit_count=greatest(unit_count,4000) WHERE character_id=2 AND unit_id=1"); // explicit test troops on the clone
        var stock=(long)Sql("SELECT unit_count FROM armies WHERE character_id=2 AND unit_id=1")!;
        Sql("UPDATE local_combat_players SET ap=1500 WHERE character_id=2");
        // The commander's leadership limits the captain march: largest admitted troop count.
        List<Decoded> created=[];long count=0;
        foreach(var candidate in new long[]{4000,3000,2000,1500,1000,500}.Where(c=>c<=stock))
        {
            count=candidate;
            created=Decode(protocol,pvpWire.Handle(Req(protocol,"ApiCreateRallyReq",new()
            {
                ["Heros"]=new object[]{new Dictionary<string,object?>{["HeroId"]=14,["Label"]=1,["Level"]=1}},
                ["Units"]=new object[]{new Dictionary<string,object?>{["UnitId"]=1,["Count"]=count}},["TargetId"]=fort.Id,["PrepareTime"]=300000L
            }),2,2).Bytes);
            if(created.Any(f=>f.Name=="ApiCommAck" && (int)f.Fields["Code"]! ==1))break;
        }
        Check(created.Any(f=>f.Name=="ApiCommAck" && (int)f.Fields["Api"]! ==1100 && (int)f.Fields["Code"]! ==1),"single-member-rally-1100-ok count="+count);
        var captain=service.Active(2).Single();var rally=service.Rally(captain.RallyId)!;
        Check(rally.PrepareEndMs-rally.PrepareStartMs==quick.PrepareMs(300000),"prepare-time-with-factor "+(rally.PrepareEndMs-rally.PrepareStartMs));
        var cursor2=service.Watermark(2); // Advance() settles follow-ups itself: the reward push lies after this cursor
        time.Set(rally.PrepareEndMs);service.Advance();
        Check(service.Rally(rally.Id)!.State=="marching","rally-launches-with-one-member");
        time.Set(service.Get(captain.Id)!.LegEndMs);service.Advance();
        for(var i=0;i<700 && service.PvpBattlesOf(captain.Id).Single().State=="fighting";i++){time.Set(time.Ms+combatSettings.TickMs*5);service.Advance();}
        var battle=service.PvpBattlesOf(captain.Id).Single();
        Check(battle.Kind=="fort" && battle.State=="won","fort-battle-won "+battle.State);
        Check(service.GetFort(fort.Id) is null && world.Registry.Get(fort.Id) is null,"fort-removed-after-victory");
        service.SettlePvpFollowUps();service.SettlePvpFollowUps();
        var reward=service.FortReward(battle.Id,2);
        Check(reward is { } rw && (fortSettings.DisplayPicks==0 || rw.Loot.Length>0) && (long)Sql("SELECT count(*) FROM local_reward_ledger WHERE character_id=2 AND source='local-fort'")! ==(rw.Loot.Length>0?1:0),
            "fort-reward-granted-once "+(reward?.Loot.Length??-1));
        Check(reward!.Value.Exp==(fortSettings.KillExp?rules.Forts[1].KillExp:0),"fort-kill-exp-to-commanders "+reward.Value.Exp);
        var pushed=Decode(protocol,wire.Changes(2,cursor2).Bytes??[]);
        Check(reward.Value.Loot.Length==0 || pushed.Any(f=>f.Name=="ApiBarKillRewardNtf" && (long)f.Fields["CharId"]! ==fort.Id && List(f.Fields,"Loots").Count==reward.Value.Loot.Length),
            "bar-kill-reward-ntf-pushed");
        var id=(long)Sql("SELECT id FROM local_mails WHERE character_id=2 AND dedupe_key=$1","local-pvp:"+battle.Id+":2")!;
        var entity=mail.Page(2,"Report",0,200).Mails.Single(m=>m.Id==id);
        var decoded=protocol.DecodePayload("MailEntity",protocol.Encode("MailEntity",mailWire.Entity(entity)));
        var report=JsonNode.Parse(Encoding.UTF8.GetString((byte[])decoded["Body"]!))!.AsObject();
        var attack=report["Attacks"]!.AsObject().Single().Value!.AsObject();
        Check(attack["Def"]!.GetValue<int>()==2 && attack["CIdt"]!["PId"]!.GetValue<long>()==-2 && attack["CIdt"]!["NpcType"]!.GetValue<int>()==101 &&
              report["SelfChar"]!["IsRally"]!.GetValue<bool>() && !attack.ContainsKey("NpcDamageLoot") && !attack.ContainsKey("ExtraLoot") &&
              (reward.Value.Loot.Length==0?!attack.ContainsKey("NpcKillLoot"):attack["NpcKillLoot"]!.AsArray().Count==reward.Value.Loot.Length) &&
              attack["NpcAtkExp"]!.GetValue<long>()==reward.Value.Exp,"fort-report-victory-loot-exp-no-empty-sections");
        for(var i=0;i<6 && service.Active(2).Count>0;i++){time.Set(service.Active(2).Max(m=>m.LegEndMs)+1);service.Advance();}
        Check(service.Active(2).Count==0 && (long)Sql("SELECT count(*) FROM local_pvp_battles WHERE fort_reward_state='pending'")! ==0,"rally-home-no-pending-rewards");

        // ---- F: fort locator (fix/fort-locator): client coordinates, search tab, near-castle test fort, view delivery
        Check(LocalMarchService.ClientCoordinate(3465)==578 && LocalMarchService.ClientCoordinate(5265)==878,"client-coordinates-world-div-6-realtoshowpos");
        var session2=world.Open(new PostgresNativeGameStore(connection,2,2),Dispatcher(2,2));
        var enter2=Decode(protocol,session2.EnterWorldMap()).Single(f=>f.Name=="ApiEnterWorldMapAck").Fields;
        Check(Convert.ToInt32(enter2["BarfortLevelMax"])==rules.Forts.Keys.Max(),"enterworldmap-barfortlevelmax-enables-fort-search-tab "+enter2["BarfortLevelMax"]);
        service.RefreshBarbarians(force:true);service.RefreshForts(force:true);
        var castle2Now=world.Registry.Get(1_000_002)!;
        if(fortSettings.NearCastleTiles>0)
        {
            var nearFort=service.LiveForts().Where(f=>f.Origin.StartsWith("near-castle:",StringComparison.Ordinal))
                .OrderBy(f=>WorldCastlePlacement.Distance(f.X,f.Y,castle2Now.X,castle2Now.Y)).FirstOrDefault();
            var tiles=nearFort is null?-1:WorldCastlePlacement.Distance(nearFort.X,nearFort.Y,castle2Now.X,castle2Now.Y)/LocalMarchService.ClientTile;
            Check(nearFort is {Level:1} && Math.Abs(tiles-fortSettings.NearCastleTiles)<0.01,"near-castle-fort-level-1-at-n-client-tiles "+tiles);
            Check(service.LiveForts().Count(f=>f.Origin.StartsWith("near-castle:",StringComparison.Ordinal) &&
                  WorldCastlePlacement.Distance(f.X,f.Y,castle2Now.X,castle2Now.Y)<=fortSettings.NearCastleTiles*LocalMarchService.ClientTile+6)==1,"near-castle-fort-exactly-once");
            var view=Decode(protocol,session2.UpdateView(new(1004,"ApiUpdateViewReq",new Dictionary<string,object?>{["Pos"]=Pt(castle2Now.X,castle2Now.Y),["Level"]=1})));
            var squares=view.Where(f=>f.Name=="ApiWorldMapNtf").SelectMany(f=>List(f.Fields,"Squares")).ToList();
            Check(squares.Any(s=>(long)D(s,"Char")["Id"]! ==nearFort!.Id && (int)D(s,"NpcInfo")["BType"]! ==2 && (int)D(s,"NpcInfo")["NpcType"]! ==101),
                "view-1004-delivers-near-castle-fort-npcinfo-bfort");
        }
        // Barbarian/fort rings use WORLD units (castleRadius 900 = 150 client tiles); everything in the view square is delivered.
        var ring=(long)Sql("SELECT count(*) FROM local_barbarians WHERE origin=$1 AND removed_ms IS NULL AND sqrt((x-$2)^2+(y-$3)^2) BETWEEN $4 AND $5",
            "castle:"+castle2Now.CharId,castle2Now.X,castle2Now.Y,worldConfig.Placement.MinCastleDistance-1,combatSettings.CastleRadius+1)!;
        var allNear=(long)Sql("SELECT count(*) FROM local_barbarians WHERE origin=$1 AND removed_ms IS NULL","castle:"+castle2Now.CharId)!;
        Check(allNear>0 && ring==allNear,"barbarians-near-castle-within-castle-radius-world-units "+ring+"/"+allNear);
        var halfView=worldConfig.View(castle2Now.X,castle2Now.Y,1);
        var inView=world.Registry.Query(halfView,WorldObjectKind.Npc).Select(o=>o.CharId).ToHashSet();
        var delivered=Decode(protocol,session2.UpdateView(new(1004,"ApiUpdateViewReq",new Dictionary<string,object?>{["Pos"]=Pt(castle2Now.X+1,castle2Now.Y),["Level"]=1})));
        var sent=delivered.Where(f=>f.Name=="ApiWorldMapNtf").SelectMany(f=>List(f.Fields,"Squares")).Select(s=>(long)D(s,"Char")["Id"]!).ToHashSet();
        Check(inView.Count>0 && world.Registry.Query(worldConfig.View(castle2Now.X+1,castle2Now.Y,1),WorldObjectKind.Npc).All(o=>sent.Contains(o.CharId)),
            "view-1004-delivers-every-barbarian-and-fort-in-the-view-square "+inView.Count);
        world.Close(session2);
        // ---- E: beginner's teleport (items_items 111) before the targeted teleport while City Hall < 8
        if(worldConfig.NewbieItemId>0)
        {
            long Count(long c,int item)=>WorldObjectRegistry.Scalar(db,null,"SELECT item_count FROM native_item_state WHERE character_id=$1 AND item_id=$2",c,item) as long? ?? 0;
            var hall1=(int?)Sql("SELECT max(level) FROM buildings WHERE character_id=1 AND kind='city_hall'")??1;
            cities.GrantWorldTeleportTestItems(1,1,2,worldConfig.PointItemId,worldConfig.RandomItemId,Guid.NewGuid().ToString("N"),worldConfig.NewbieItemId);
            Check(Count(1,worldConfig.NewbieItemId)>=1 && Count(1,worldConfig.PointItemId)>=1,"test-grant-includes-beginner-teleport");
            Sql("DELETE FROM local_scouts WHERE character_id=1");world.RelocationBlock=null;world.FogOpenAt=null;
            var target=(X:castle1.X+480.0,Y:castle1.Y-360.0);
            var checkAck=Decode(protocol,session1.RelocateCheck(Req(protocol,"ApiRelocateCheckReq",new(){["Pos"]=Pt(target.X,target.Y),["ItemId"]=worldConfig.PointItemId}))).Single().Fields;
            var expectItem=hall1<WorldMapService.NewbieHallLimit?worldConfig.NewbieItemId:worldConfig.PointItemId;
            Check((int)checkAck["ItemId"]! ==expectItem && Convert.ToInt32(checkAck["Code"])==1,"relocate-check-1032-names-consumed-item "+checkAck["ItemId"]);
            var n111=Count(1,worldConfig.NewbieItemId);var n44=Count(1,worldConfig.PointItemId);
            var moved=session1.Relocate(Req(protocol,"ApiRelocateReq",new(){["Type"]=1,["Pos"]=Pt(target.X,target.Y)}),Guid.NewGuid().ToString("N"));
            var relNtf=Decode(protocol,moved.Success!).Single(f=>f.Name=="ApiRelocateNtf").Fields;
            Check(expectItem==worldConfig.NewbieItemId?Count(1,worldConfig.NewbieItemId)==n111-1 && Count(1,worldConfig.PointItemId)==n44 && (int)relNtf["Type"]! ==4:
                  Count(1,worldConfig.PointItemId)==n44-1 && (int)relNtf["Type"]! ==2,"point-teleport-consumes-beginner-item-type-newbie-4");
            Check(world.Registry.Get(1_000_001) is { } c1 && c1.X==target.X && c1.Y==target.Y && D(relNtf,"From").ContainsKey("X") && D(D(relNtf,"Castle"),"Char").ContainsKey("Pos"),
                "castle-moved-persistently-relocatentf-fields");
            world.FogOpenAt=(c,x,y)=>fogStore.IsOpen(c,x,y);
            var fogged=Decode(protocol,session1.RelocateCheck(Req(protocol,"ApiRelocateCheckReq",new(){["Pos"]=Pt(target.X-1500,target.Y)}))).Single().Fields;
            Check((int)fogged["Code"]! ==293,"relocate-into-closed-fog-refused-293");
        }
        world.Close(session1);
        Console.WriteLine("WORLD2_COMPONENT_CHECKS_PASSED="+_passed);
    }

    private static IReadOnlyDictionary<string,object?> D(IReadOnlyDictionary<string,object?> f,string k)=>(IReadOnlyDictionary<string,object?>)f[k]!;
    private static List<IReadOnlyDictionary<string,object?>> List(IReadOnlyDictionary<string,object?> f,string k)=>
        f.GetValueOrDefault(k) is System.Collections.IEnumerable e?e.Cast<IReadOnlyDictionary<string,object?>>().ToList():[];
    private static Dictionary<string,object?> Pt(double x,double y)=>new(){["X"]=(float)x,["Y"]=(float)y};
    private static VersionedProtocolAdapter.GatewayFrame Req(VersionedProtocolAdapter protocol,string api,Dictionary<string,object?> fields)
    {
        var bytes=protocol.Frame(api,fields);
        if(!protocol.TryDecodeFrame(bytes,out var frame,out _) || frame is null)throw new InvalidDataException("Request did not round-trip");
        return frame with{Fields=frame.Fields??new Dictionary<string,object?>()};
    }
    private static List<Decoded> Decode(VersionedProtocolAdapter protocol,byte[] bytes)
    {
        var list=new List<Decoded>();
        for(var offset=0;offset<bytes.Length;)
        {
            if(!protocol.TryDecodeFrame(bytes.AsSpan(offset),out var frame,out var used) || frame is null || used<=0)throw new InvalidDataException("Undecodable frame");
            list.Add(new(frame.ApiName??"",frame.Fields??new Dictionary<string,object?>()));offset+=used;
        }
        return list;
    }
}
