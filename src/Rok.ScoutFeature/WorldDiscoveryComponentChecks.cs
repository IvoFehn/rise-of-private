using System.Text.Json;
using Npgsql;
using Rok.Persistence;
using Rok.ProtocolInputs;

// Real-database component checks for local-world-discovery-v1 (scripts/Test-WorldDiscovery.ps1) on an owned disposable
// rok_dgwt_* clone with character 1: village/cave catalogue and reward tables, map view (WorldMapNtf.Villages/Caves under open
// fog), discovery by exploration (push + ScoutDiscoverReport mail), village visit 8026 with item booking, cave investigation
// (chase, Investigate state, reward mail 38-40, already-investigated 41), scout loss (mail 37, Dead, retraining), fog item 1059,
// scout fog records 1143/1145, visit-all 8057, auto exploration 1620/1621 + DyConst, object scouting (fort), quests and
// achievement journal, restart. Every frame the client reads is encoded and decoded with the original protocol schema.
public static class WorldDiscoveryComponentChecks
{
    private const string ProtectedParent="rok_dgwt_7ef75904134f4c14a5c74f689ded7ef3";
    private static int _passed;
    private static void Check(bool ok,string name)
    {
        if(!ok)throw new InvalidOperationException("DISCOVERY_CHECK_FAILED "+name);
        _passed++;Console.WriteLine("DISCOVERY_CHECK_OK "+name);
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
        var scoutSettings=LocalScoutSettings.Load(configPath)??throw new InvalidDataException("scouts must be enabled (scripts/new-full-game-rules.py)");
        var ds=scoutSettings.Discovery??throw new InvalidDataException("scouts.discovery must be enabled");

        // ---- A: switch and settings
        using(var none=JsonDocument.Parse("{\"scouts\":{\"enabled\":true,\"revision\":\"local-scout-v1\"}}"))
            Check(LocalScoutSettings.Parse(none.RootElement)?.Discovery is null,"without-discovery-section-off");
        using(var off=JsonDocument.Parse("{\"scouts\":{\"enabled\":true,\"revision\":\"local-scout-v1\",\"discovery\":{\"enabled\":false,\"revision\":\"local-world-discovery-v1\"}}}"))
            Check(LocalScoutSettings.Parse(off.RootElement)?.Discovery is null,"discovery-enabled-false-off");
        using(var bad=JsonDocument.Parse("{\"enabled\":true,\"revision\":\"other-v1\",\"pointsFile\":\"x\"}"))
        {
            var refused=false;try{LocalDiscoverySettings.Parse(bad.RootElement);}catch(InvalidDataException){refused=true;}
            Check(refused,"discovery-revision-prefix-required");
        }
        Check(Path.IsPathRooted(ds.PointsFile) && File.Exists(ds.PointsFile) && ds.Revision.StartsWith(LocalDiscoverySettings.Prefix,StringComparison.Ordinal),"points-file-resolved "+ds.PointsFile);

        // ---- recovered original inputs (as the host)
        var input=VerifiedNativeProtocolInput.Load(Environment.GetEnvironmentVariable("ROK_PROTOCOL_SCHEMA_PATH")!,
            Environment.GetEnvironmentVariable("ROK_PROTOCOL_RECOVERY_OBSERVATION")!,Environment.GetEnvironmentVariable("ROK_RETAINED_CLIENT_ROOT")!);
        var recovered=new RecoveredNativeRules(VerifiedNativeRuleInput.Load(input,Environment.GetEnvironmentVariable("ROK_RETAINED_CLIENT_ROOT")!,
            Environment.GetEnvironmentVariable("ROK_CONSTRUCTION_CATALOG")!,Environment.GetEnvironmentVariable("ROK_GAME_RULES_PATH")!,
            Environment.GetEnvironmentVariable("ROK_BUILDING_RULES_PATH")!),
            Environment.GetEnvironmentVariable("ROK_ORDINARY_MILITARY_UPGRADE_RULES") is { } military?File.ReadAllBytes(military):null);
        Dictionary<string,JsonElement>[] Table(string name)=>recovered.Input.Table(name);
        var root=Environment.GetEnvironmentVariable("ROK_LANDING_ROOT")!;var test=Environment.GetEnvironmentVariable("ROK_RETAINED_TEST_ROOT")!;
        var itemCatalog=Path.Combine(root,"data/native-hero-experience-catalog-20260927/tables.json");
        var retained=VerifiedRestoredDocuments.Load(Path.Combine(test,"features/scout-exploration/20261002T094651681779Z-source/after-sql.json"));
        var itemCodec=Rok.Inventory.NativeItemDocumentCodec.FromRecoveredSchema(input,itemCatalog,retained);
        var ddl=Environment.GetEnvironmentVariable("ROK_TRAINING_COUNT_DDL");var expression=Environment.GetEnvironmentVariable("ROK_TRAINING_COUNT_EXPRESSION");
        var countHistory=ddl is null || expression is null?null:VerifiedNativeTrainingCountHistoryAdmission.FromCoordinatorPins(ddl,expression);
        var speedups=NativeBuildingSpeedups.FromConfiguration(Environment.GetEnvironmentVariable("ROK_RECOVERY_RULE_EXTENSIONS"),itemCodec,retained,itemCatalog,
            recovered.CityUpgrades,recovered.Input,countHistory)??throw new InvalidDataException("Configured inventory continuation required");
        var protocol=new VersionedProtocolAdapter(input);
        var spawn=LocalGatewayDispatcher.LegacyMapSpawn();
        var worldConfig=WorldMapConfig.Load(configPath,spawn.X,spawn.Y)??throw new InvalidDataException("worldMap must be enabled");
        var clock=new NativeWorldClock();
        var time=new ManualTime();
        using var cities=new Rok.CityUpgradeV286.CityUpgradeStore(connection,recovered.CityUpgrades,(db,tx,a,c,j)=>{},speedups:speedups);
        using var world=new WorldMapService(worldConfig with{ConsumeItems=true,LegacyPrototypeObjects=false},connection,protocol,clock,(a,c)=>c*1000,cities,backgroundPump:false);
        world.Initialize();
        var mailRules=LocalMailRules.Load(configPath)??throw new InvalidDataException("mail section required");
        using var mail=new LocalMailStore(connection,mailRules,LocalMailCatalogue.Load(Environment.GetEnvironmentVariable("ROK_CONSTRUCTION_CATALOG")!),protocol.Encode,speedups.Inventory);
        using var db=new NpgsqlConnection(connection);db.Open();
        object? Sql(string sql,params object[] args)=>WorldObjectRegistry.Scalar(db,null,sql,args);
        long Item(int id)=>Sql("SELECT item_count FROM native_item_state WHERE character_id=1 AND item_id=$1",id) as long? ?? 0;
        LocalGatewayDispatcher Dispatcher(long a,long c)=>new(protocol,new PostgresNativeGameStore(connection,a,c),clock);

        // ---- B: catalogue and original tables
        var points=LocalDiscovery.LoadPoints(ds.PointsFile);
        var discovery=new LocalDiscovery(ds,points,Table,protocol.Encode);
        var items=Table("items_items").Select(r=>r["ID"].GetInt32()).ToHashSet();
        using var granter=new LocalRewardGranter(connection,items.Contains,speedups.Inventory,time);
        discovery.Granter=granter;discovery.Admitted=granter.Admitted;
        var villages=points.Where(p=>p.Kind==LocalDiscovery.KindVillage).ToArray();var caves=points.Where(p=>p.Kind==LocalDiscovery.KindCave).ToArray();
        Check(villages.Length>1000 && caves.Length>300 && caves.All(c=>c.Risk is >=1 and <=3),"catalogue-villages-caves-risk "+villages.Length+"/"+caves.Length);
        Check(points.Select(p=>p.CharId).Distinct().Count()==points.Count && points.All(p=>WorldCharIds.KindOf(p.CharId) is null) &&
              villages.Any(v=>caves.Any(c=>c.Id==v.Id)),"charids-disjoint-from-registry-and-each-other-despite-overlapping-ids");
        Check(discovery.AutoMinutes(1)==0 && discovery.AutoMinutes(3)==30 && discovery.AutoMinutes(8)==60 && discovery.FogItemBlock==10,"scoutcamp-autoexplore-and-fog-item-opvalue");
        var vrow=discovery.Row(LocalDiscovery.KindVillage,1);var crow=discovery.Row(LocalDiscovery.KindCave,1);
        Check(vrow.NumDown<=1 && 1<=vrow.NumUp && crow.ExploreTime>0 && discovery.Row(LocalDiscovery.KindCave,1_000_000).NumUp>=99999,"fogevent-rows-by-ordinal");
        var roll=discovery.Roll(LocalDiscovery.KindVillage,1,0.0);
        Check(roll.Loot.Length>0 && roll.Loot.All(granter.Admitted) && roll.Story is >=2 and <=4,"village-roll-bookable-loot "+string.Join(",",roll.Loot.Select(l=>l.Type+":"+l.SubType+"x"+l.Value)));

        // ---- C: scout service on character 1 (explicit fixture: scout camp level 5 = 2 scouts, auto exploration 30 min)
        var camps=Table("buildingfunction_scoutcamp").ToDictionary(r=>r["Level"].GetInt32(),r=>new LocalScoutCamp(r["Level"].GetInt32(),r["Scout"].GetInt32(),r["GroupSize"].GetInt32(),r["SpeedBuff"].GetDouble()));
        var fogStore=new LocalFogStore(connection,scoutSettings.OpenRadiusCells,scoutSettings.Revision);
        using var scouts=new LocalScoutService(connection,scoutSettings,camps,fogStore,world,28,time){Discovery=discovery,Mail=mail};
        world.DiscoveryProvider=scouts.View;
        foreach(var t in new[]{"local_scouts","local_scout_events","local_scout_explores","local_fog_rasters","local_discovery_found","local_discovery_done","local_discovery_auto","local_discovery_losses"})
            Sql("DELETE FROM "+t+" WHERE character_id=1");
        // Village rewards are booked once per (character, village) in the reward ledger (bound to the item journal, never
        // deleted): every run needs a fresh clone.
        Check((long)Sql("SELECT count(*) FROM local_reward_ledger WHERE character_id=1 AND source='village'")! ==0,"fresh-clone-without-village-bookings");
        Sql("DELETE FROM local_discovery_mails WHERE character_id=1");Sql("DELETE FROM local_scout_reports WHERE character_id=1");
        Sql("DELETE FROM buildings WHERE character_id=1 AND kind='28'");
        Sql("INSERT INTO buildings(character_id,id,kind,level,x,y,state,updated_ms) VALUES(1,'discovery-scout-camp','28',5,-1,-8,1,$1)",time.Ms);
        var castle=world.Registry.Get(1_000_001)!;
        var swire=new LocalScoutWire(protocol,scouts,clock);
        Check(scouts.Scouts(1).Count==2 && scouts.DiscoveryOn,"camp-level-5-two-slots-discovery-on");
        if(scouts.Scouts(1).Single(s=>s.Idx==2).Phase=="dead"){scouts.Train(1,2);time.Set(time.Ms+scoutSettings.TrainSeconds*1000L+1);scouts.AdvanceAll();}
        Check(scouts.Scouts(1).All(s=>s.Phase=="idle"),"both-scouts-idle");
        fogStore.Raster(1,castle.X,castle.Y); // closed raster with the open city square
        double Dist(LocalDiscovery.Point p)=>Math.Sqrt((p.X-castle.X)*(p.X-castle.X)+(p.Y-castle.Y)*(p.Y-castle.Y));
        bool OpenNow(LocalDiscovery.Point p)=>fogStore.IsOpen(1,p.X,p.Y);
        var village=villages.Where(v=>!OpenNow(v)).OrderBy(Dist).First();
        var cave=caves.Where(c=>!OpenNow(c) && c.Risk==1).OrderBy(Dist).First();
        Console.WriteLine($"DISCOVERY_FIXTURE castle={castle.X:F0},{castle.Y:F0} village={village.Id}@{village.X:F0},{village.Y:F0} d={Dist(village):F0} cave={cave.Id}@{cave.X:F0},{cave.Y:F0} d={Dist(cave):F0}");

        // ---- D: map view, investigate info, records before discovery
        var session=world.Open(new PostgresNativeGameStore(connection,1,1),Dispatcher(1,1));
        session.EnterWorldMap();
        IReadOnlyDictionary<string,object?> View(double x,double y)=>
            Decode(protocol,session.UpdateView(Req(protocol,"ApiUpdateViewReq",new(){["Pos"]=Pt(x,y),["Level"]=1}))).First(f=>f.Name=="ApiWorldMapNtf").Fields;
        bool InView(IReadOnlyDictionary<string,object?> v,string wire,long id)=>List(v,wire).Any(o=>(long)D(o,"Char")["Id"]! ==id);
        var v0=View(village.X,village.Y);
        Check(!InView(v0,"Villages",village.CharId),"closed-fog-village-not-in-view");
        var info0=Decode(protocol,swire.Handle(Req(protocol,"ApiInvestigateInfoReq",new()),1)).Single();
        Check(info0.Name=="ApiInvestigateInfoAck" && Raw(info0.Fields,"CaveIds").Count==0 && Raw(info0.Fields,"VillageIds").Count==0,"investigate-info-1045-empty");
        var all=Decode(protocol,swire.Handle(Req(protocol,"ApiGetMapAllScoutFogRecordsReq",new()),1)).Single();
        Check(all.Name=="ApiGetMapAllScoutFogRecordsAck" && List(all.Fields,"Records").Count==points.Count &&
              List(all.Fields,"Records").Any(r=>(int)r["CaViId"]! ==cave.Id && (int)r["Type"]! ==10),"map-all-records-1145-every-point");
        var visitClosed=Decode(protocol,swire.ItemReply(Req(protocol,"ApiVisitVillageReq",new(){["CharId"]=village.CharId}),1,1).Tail).Single();
        Check((int)visitClosed.Fields["Code"]! ==LocalScoutService.FogTileInvalid,"visit-under-closed-fog-refused-293");
        var exploreClosed=Decode(protocol,swire.Handle(Req(protocol,"ApiExploreReq",new(){["Idx"]=1,["Dst"]=Pt(0,0),["TargetId"]=cave.CharId}),1)).Single();
        Check((int)exploreClosed.Fields["Code"]! ==LocalScoutService.FogTileInvalid,"cave-under-closed-fog-refused-293");

        // ---- E: discovery by exploration (village block)
        var cursor=scouts.Watermark(1);
        var mailsBefore=(long)Sql("SELECT count(*) FROM local_mails WHERE character_id=1 AND mail_type='ScoutDiscoverReport'")!;
        Decode(protocol,swire.Handle(Req(protocol,"ApiExploreReq",new(){["Idx"]=1,["Dst"]=Pt(village.X,village.Y),["Station"]=false}),1));
        var leg=scouts.Scouts(1).Single(s=>s.Idx==1);time.Set(leg.LegEndMs+1);scouts.AdvanceAll();
        Check(OpenNow(village) && (long)Sql("SELECT count(*) FROM local_discovery_found WHERE character_id=1 AND kind=11 AND point_id=$1 AND source='scout'",village.Id)! ==1,
            "explore-opens-village-and-records-found");
        var push=Decode(protocol,swire.Changes(1,cursor).Bytes);
        Check(push.Any(f=>f.Name=="ApiVillageUpdateNtf" && (long)D(D(f.Fields,"Village"),"Char")["Id"]! ==village.CharId && (int)D(D(f.Fields,"Village"),"Char")["Type"]! ==11 &&
              (int)D(f.Fields,"Village")["Id"]! ==village.Id),"push-village-update-ntf-after-discovery");
        scouts.DeliverDiscoveryMails(); // AdvanceAll already delivers after the commit
        Check((long)Sql("SELECT count(*) FROM local_mails WHERE character_id=1 AND mail_type='ScoutDiscoverReport'")! >mailsBefore &&
              (long)Sql("SELECT count(*) FROM local_discovery_mails WHERE character_id=1 AND state='pending'")! ==0,"discovery-report-mail-sent");
        var discBody=(byte[])Sql("SELECT body FROM local_mails WHERE character_id=1 AND mail_type='ScoutDiscoverReport' ORDER BY id DESC LIMIT 1")!;
        var disc=protocol.DecodePayload("ScoutDiscoverReport",discBody);
        Check(disc.ContainsKey("Pos") && (int)disc["Type"]! is 10 or 11 && (int)disc["CaViId"]! >0,"discovery-mail-body-scoutdiscoverreport");
        var v1=View(village.X,village.Y);
        Check(InView(v1,"Villages",village.CharId),"open-fog-village-in-worldmapntf-villages");
        var rec=Decode(protocol,swire.Handle(Req(protocol,"ApiGetPlayerScoutFogRecordsReq",new()),1)).Single();
        Check(rec.Name=="ApiGetPlayerScoutFogRecordsAck" && List(rec.Fields,"Records").Any(r=>(int)r["CaViId"]! ==village.Id && (long)r["FindTm"]! >0),"player-records-1143-found-village");

        // ---- F: village visit 8026 (books the reward through the inventory continuation)
        scouts.NextRandom=()=>0.0;
        var expect=discovery.Roll(LocalDiscovery.KindVillage,1,0.0).Loot;
        var itemBefore=expect.Where(l=>l.Type==2).ToDictionary(l=>l.SubType,l=>Item(l.SubType));
        var visit=swire.ItemReply(Req(protocol,"ApiVisitVillageReq",new(){["CharId"]=village.CharId}),1,1);
        var tail=Decode(protocol,visit.Tail);
        var ntf=tail.Single(f=>f.Name=="ApiVisitVillageNtf").Fields;
        Check((long)ntf["CharId"]! ==village.CharId && List(D(ntf,"Loots"),"Loots").Count==expect.Length &&
              tail.Any(f=>f.Name=="ApiUpdateInvestigateInfoNtf" && Raw(f.Fields,"VillageIds").Count==1) && tail.Any(f=>f.Name=="ApiCommAck" && (int)f.Fields["Code"]! ==1),
            "visit-8026-visitvillagentf-investigateinfo-ok");
        Check(expect.Where(l=>l.Type==2).All(l=>Item(l.SubType)==itemBefore[l.SubType]+l.Value) && (expect.All(l=>l.Type!=2) || visit.ItemEventId>0),"visit-items-booked-once");
        var again=Decode(protocol,swire.ItemReply(Req(protocol,"ApiVisitVillageReq",new(){["CharId"]=village.CharId}),1,1).Tail).Single();
        Check((int)again.Fields["Code"]! ==LocalScoutService.ScoutStateError && expect.Where(l=>l.Type==2).All(l=>Item(l.SubType)==itemBefore[l.SubType]+l.Value),"second-visit-refused-no-double-reward");
        Check(!InView(View(village.X,village.Y),"Villages",village.CharId),"visited-village-leaves-the-view");
        var info1=Decode(protocol,swire.Handle(Req(protocol,"ApiInvestigateInfoReq",new()),1)).Single().Fields;
        Check(Raw(info1,"VillageIds").Cast<int>().SequenceEqual([village.Id]),"investigate-info-1045-lists-visited-village");
        Check(scouts.InvestigateInfo(1).Villages.SequenceEqual([village.Id]),"investigate-info-lists-visited-village");

        // ---- G: fog item 1059 opens the cave block (item 181 x1 per position)
        granter.Grant(1,1,"discovery-check","fog-items:"+Guid.NewGuid().ToString("N"),[new LocalLoot(2,ds.FogItemId,3)]);
        var fogBefore=Item(ds.FogItemId);
        cursor=scouts.Watermark(1);
        var fogReply=swire.ItemReply(Req(protocol,"ApiOpenFogMapReq",new(){["Info"]=new object[]{Pt(cave.X,cave.Y)}}),1,1);
        var fogHead=Decode(protocol,fogReply.Head);
        Check(fogHead.Single().Name=="ApiUpdateFogInfoNtf" && List(fogHead.Single().Fields,"Unlocked").Count>0 &&
              Decode(protocol,fogReply.Tail).Single().Fields["Code"] is int fc && fc==1 && Item(ds.FogItemId)==fogBefore-1 && OpenNow(cave),"fog-item-1059-opens-block-consumes-one");
        Check(Decode(protocol,swire.Changes(1,cursor).Bytes).Any(f=>f.Name=="ApiCaveUpdateNtf" && (int)D(f.Fields,"Cave")["Id"]! ==cave.Id && (int)D(f.Fields,"Cave")["Type"]! ==0),
            "push-cave-update-ntf-after-fog-item");
        Check(InView(View(cave.X,cave.Y),"Caves",cave.CharId),"open-fog-cave-in-worldmapntf-caves");
        var tooMany=Enumerable.Range(1,(int)Item(ds.FogItemId)+1).Select(i=>(object)Pt(Math.Min(7100,cave.X+100*i),cave.Y)).ToArray();
        var noItems=Decode(protocol,swire.ItemReply(Req(protocol,"ApiOpenFogMapReq",new(){["Info"]=tooMany}),1,1).Tail).Single();
        Check((int)noItems.Fields["Code"]! ==LocalScoutService.ItemUseError && Item(ds.FogItemId)==fogBefore-1,"fog-item-without-enough-items-refused");

        // ---- H: cave investigation
        var s2=scouts.Scouts(1).Single(s=>s.Idx==2);
        cursor=scouts.Watermark(1);
        var dispatch=Decode(protocol,swire.Handle(Req(protocol,"ApiExploreReq",new(){["Idx"]=2,["Dst"]=Pt(0,0),["TargetId"]=cave.CharId}),1));
        var chase=D(dispatch.Single(f=>f.Name=="ApiScoutUpdateNtf").Fields,"Scout");
        Check((int)chase["State"]! ==3 && (long)chase["TargetId"]! ==cave.CharId && (int)chase["TargetCharType"]! ==10 && (int)chase["TargetSubType"]! ==0 &&
              (int)chase["TargetSubId"]! ==cave.Id && dispatch.Any(f=>f.Name=="ApiCommAck" && (int)f.Fields["Code"]! ==1),"cave-dispatch-chase-isgotocave-fields");
        var c1=scouts.Scouts(1).Single(s=>s.Idx==2);time.Set(c1.LegEndMs+1);scouts.AdvanceAll();
        var inv=scouts.Scouts(1).Single(s=>s.Idx==2);
        var invFrame=D(Decode(protocol,swire.ScoutFrame(inv)).Single().Fields,"Scout");
        Check(inv.Phase=="investigate" && (int)invFrame["State"]! ==5 && (long)invFrame["TargetId"]! ==cave.Id && (int)invFrame["InvestigateTickTotal"]! >0 &&
              (int)invFrame["InvestigateTick"]! >0 && inv.WorkEndMs-inv.WorkStartMs==(long)(crow.ExploreTime*ds.CaveSecondsPerExploreTime*1000),
            "arrival-investigate-state-5-ticks "+(inv.WorkEndMs-inv.WorkStartMs)+"ms");
        Check(scouts.AnyOut(1),"investigating-scout-counts-as-out");
        scouts.NextRandom=()=>0.99; // no loss (risk 1 = 0 % anyway)
        time.Set(inv.WorkEndMs+1);scouts.AdvanceAll();
        var back=scouts.Scouts(1).Single(s=>s.Idx==2);
        var caveMail=Sql("SELECT template FROM local_discovery_mails WHERE character_id=1 AND kind='system' ORDER BY id DESC LIMIT 1") as int?;
        Check(back.Phase=="return" && (long)Sql("SELECT count(*) FROM local_discovery_done WHERE character_id=1 AND kind=10 AND point_id=$1",cave.Id)! ==1 &&
              caveMail is >=38 and <=40,"investigation-done-reward-mail-queued-returning "+caveMail);
        var cpush=Decode(protocol,swire.Changes(1,cursor).Bytes);
        Check(cpush.Any(f=>f.Name=="ApiUpdateInvestigateInfoNtf" && Raw(f.Fields,"CaveIds").Count==1),"push-update-investigate-info-cave");
        scouts.DeliverDiscoveryMails();
        var sysMail=(long)Sql("SELECT id FROM local_mails WHERE character_id=1 AND template_id=$1 ORDER BY id DESC LIMIT 1",caveMail!.Value)!;
        Check((long)Sql("SELECT count(*) FROM local_mail_attachments WHERE mail_id=$1",sysMail)! ==1,"cave-reward-mail-with-attachment");
        var sysBody=protocol.DecodePayload("MailSys",(byte[])Sql("SELECT body FROM local_mails WHERE id=$1",sysMail)!);
        Check((int)sysBody["Type"]! ==8 && ((string)sysBody["Kvs"]!).Contains("\"pos\"",StringComparison.Ordinal),"cave-mail-type-8-kvs-pos");
        time.Set(back.LegEndMs+1);scouts.AdvanceAll();
        // already investigated: mail 41, no second reward
        Decode(protocol,swire.Handle(Req(protocol,"ApiExploreReq",new(){["Idx"]=2,["Dst"]=Pt(0,0),["TargetId"]=cave.CharId}),1));
        var c2=scouts.Scouts(1).Single(s=>s.Idx==2);time.Set(c2.LegEndMs+1);scouts.AdvanceAll();
        Check(scouts.Scouts(1).Single(s=>s.Idx==2).Phase=="return" && Sql("SELECT template FROM local_discovery_mails WHERE character_id=1 ORDER BY id DESC LIMIT 1") is int t41 && t41==41 &&
              (long)Sql("SELECT count(*) FROM local_discovery_done WHERE character_id=1 AND kind=10")! ==1,"already-investigated-mail-41-no-second-reward");
        var r2=scouts.Scouts(1).Single(s=>s.Idx==2);time.Set(r2.LegEndMs+1);scouts.AdvanceAll();

        // ---- I: scout loss in a risky cave (explicit random 0), retraining
        var risky=caves.Where(c=>c.Risk==3).OrderBy(Dist).First();
        using(var tx=db.BeginTransaction()){fogStore.Open(db,tx,1,castle.X,castle.Y,LocalFogStore.Block(risky.X,risky.Y,5));tx.Commit();}
        Decode(protocol,swire.Handle(Req(protocol,"ApiExploreReq",new(){["Idx"]=2,["Dst"]=Pt(0,0),["TargetId"]=risky.CharId}),1));
        var rl=scouts.Scouts(1).Single(s=>s.Idx==2);time.Set(rl.LegEndMs+1);scouts.AdvanceAll();
        var ri=scouts.Scouts(1).Single(s=>s.Idx==2);
        scouts.NextRandom=()=>0.0;
        time.Set(ri.WorkEndMs+1);scouts.AdvanceAll();
        var dead=scouts.Scouts(1).Single(s=>s.Idx==2);
        Check(ri.Phase=="investigate" && dead.Phase=="dead" && (long)Sql("SELECT count(*) FROM local_discovery_losses WHERE character_id=1 AND cave_id=$1",risky.Id)! ==1 &&
              Sql("SELECT template FROM local_discovery_mails WHERE character_id=1 ORDER BY id DESC LIMIT 1") is int t37 && t37==37 &&
              (long)Sql("SELECT count(*) FROM local_discovery_done WHERE character_id=1 AND kind=10 AND point_id=$1",risky.Id)! ==0 && world.Registry.Get(WorldCharIds.Scout(1,2)) is null,
            "scout-loss-dead-mail-37-cave-stays-open");
        var train=Decode(protocol,swire.Handle(Req(protocol,"ApiTrainScoutReq",new(){["Idx"]=2}),1));
        Check(train.Any(f=>f.Name=="ApiCommAck" && (int)f.Fields["Code"]! ==1) && scouts.Scouts(1).Single(s=>s.Idx==2).Phase is "training" or "idle","lost-scout-retrains-8029");
        time.Set(time.Ms+scoutSettings.TrainSeconds*1000L+1);scouts.AdvanceAll();
        // recall during an investigation: no result
        Decode(protocol,swire.Handle(Req(protocol,"ApiExploreReq",new(){["Idx"]=2,["Dst"]=Pt(0,0),["TargetId"]=risky.CharId}),1));
        var rc=scouts.Scouts(1).Single(s=>s.Idx==2);time.Set(rc.LegEndMs+1);scouts.AdvanceAll();
        Decode(protocol,swire.Handle(Req(protocol,"ApiReceiveScoutReq",new(){["Idx"]=2}),1));
        Check(scouts.Scouts(1).Single(s=>s.Idx==2).Phase=="return" && (long)Sql("SELECT count(*) FROM local_discovery_done WHERE character_id=1 AND kind=10 AND point_id=$1",risky.Id)! ==0,
            "recall-during-investigation-no-result");
        var rb=scouts.Scouts(1).Single(s=>s.Idx==2);time.Set(rb.LegEndMs+1);scouts.AdvanceAll();

        // ---- J: visit-all 8057 over two more villages (opened through the fog store)
        var more=villages.Where(v=>v.Id!=village.Id && !OpenNow(v)).OrderBy(Dist).Take(2).ToArray();
        using(var tx=db.BeginTransaction()){foreach(var m in more)fogStore.Open(db,tx,1,castle.X,castle.Y,[(LocalFogGeometry.Tile(m.X),LocalFogGeometry.Tile(m.Y))]);tx.Commit();}
        var many=swire.ItemReply(Req(protocol,"ApiVisitVillageManyReq",new()),1,1);
        var manyNtf=Decode(protocol,many.Tail).Single(f=>f.Name=="ApiVisitVillageManyNtf").Fields;
        Check(more.All(m=>Raw(manyNtf,"CharIdList").Contains(m.CharId)) &&
              scouts.InvestigateInfo(1).Villages.Length>=3,"visit-all-8057-claims-found-villages");

        // ---- K: auto exploration
        var dy=Decode(protocol,swire.DyConstFrame()).Single();
        Check(dy.Name=="ApiDyConstNtf" && List(dy.Fields,"Consts").Single() is { } k && (string)k["K"]! =="auto_explore_ab" && (long)k["V"]! ==1,"dyconst-auto-explore-ab-1");
        var autoInfo=Decode(protocol,swire.Handle(Req(protocol,"ApiAutoScoutInfoReq",new()),1));
        var ai=autoInfo.Single(f=>f.Name=="ApiAutoScoutInfoNtf").Fields;
        Check((long)ai["MaxTime"]! ==30*60 && (long)ai["LeftTime"]! ==30*60 && (int)ai["Switch"]! ==0,"auto-info-1620-camp5-30min");
        var on=Decode(protocol,swire.Handle(Req(protocol,"ApiAutoScoutSetSwitchReq",new(){["Switch"]=1}),1));
        Check(on.Any(f=>f.Name=="ApiCommAck" && (int)f.Fields["Code"]! ==1) && (int)on.Single(f=>f.Name=="ApiAutoScoutInfoNtf").Fields["Switch"]! ==1,"auto-switch-on-1621");
        var sentAuto=scouts.AutoTick(1);
        var autos=scouts.Scouts(1).Where(s=>s.Auto && s.Phase=="explore").ToArray();
        Check(sentAuto==2 && autos.Length==2 && autos.Select(a=>(LocalFogGeometry.Tile(a.ToX)/a.GroupSize,LocalFogGeometry.Tile(a.ToY)/a.GroupSize)).Distinct().Count()==2,
            "auto-dispatches-idle-scouts-to-distinct-closed-blocks");
        time.Set(time.Ms+10_000);
        Check(scouts.AutoInfo(1).LeftSeconds==30*60-10,"auto-budget-counts-down-while-on");
        Decode(protocol,swire.Handle(Req(protocol,"ApiAutoScoutSetSwitchReq",new(){["Switch"]=0}),1));
        time.Set(time.Ms+10_000);
        Check(scouts.AutoInfo(1).LeftSeconds==30*60-10 && scouts.AutoTick(1)==0,"auto-off-stops-budget-and-dispatch");
        time.Set(time.Ms+3_600_000);scouts.AdvanceAll();scouts.AdvanceAll(); // the auto explorers arrive and come home
        Check(scouts.Scouts(1).All(s=>s.Phase=="idle"),"auto-explorers-home");
        var synth=LocalFogGeometry.AllOpen(450);LocalFogGeometry.Set(synth,450,200,300,false);
        var near=LocalScoutService.NearestClosedBlock(synth,200*18+9,290*18+9,5,40,new HashSet<(int,int)>());
        Check(near is { } n && LocalFogGeometry.Tile(n.X)/5==40 && LocalFogGeometry.Tile(n.Y)/5==60,"nearest-closed-block-ring-search");

        // ---- L: scouting a holy site (map object, not a castle)
        var fortId=WorldCharIds.Sequenced(WorldObjectKind.Npc,987_654);
        using(var tx=db.BeginTransaction())
        {
            WorldObjectRegistry.Remove(db,tx,fortId);
            WorldObjectRegistry.Create(db,tx,WorldObjectKind.Npc,null,castle.X+60,castle.Y+60,6f,JsonSerializer.Serialize(new Dictionary<string,object?>
            {
                ["wire"]="Fortresses",["fields"]=new Dictionary<string,object?>{["Char"]=new Dictionary<string,object?>{["Type"]=4,["Radius"]=6f,["Dir"]=Pt(0,1),["AllianceId"]=0L},["Type"]=3}
            }),fortId);
            tx.Commit();
        }
        var ready=scouts.Scouts(1).First(s=>s.Phase=="idle");
        var fortDispatch=Decode(protocol,swire.Handle(Req(protocol,"ApiExploreReq",new(){["Idx"]=ready.Idx,["Dst"]=Pt(0,0),["TargetId"]=fortId}),1));
        var fc2=D(fortDispatch.Single(f=>f.Name=="ApiScoutUpdateNtf").Fields,"Scout");
        Check((int)fc2["State"]! ==3 && (int)fc2["TargetCharType"]! ==4,"object-scout-chase-holy-site");
        var fl=scouts.Scouts(1).Single(s=>s.Idx==ready.Idx);time.Set(fl.LegEndMs+1);scouts.AdvanceAll();
        var reportRow=(long)Sql("SELECT id FROM local_scout_reports WHERE character_id=1 AND target_id=$1 ORDER BY id DESC LIMIT 1",fortId)!;
        var reportBody=protocol.DecodePayload("ScoutReportInfo",(byte[])Sql("SELECT scout_body FROM local_scout_reports WHERE id=$1",reportRow)!);
        Console.WriteLine("DISCOVERY_OBJECT_REPORT "+Sql("SELECT summary||' '||scout_type FROM local_scout_reports WHERE id=$1",reportRow)+" keys="+string.Join(",",reportBody.Keys));
        Check((int)D(reportBody,"Char")["Type"]! ==4 && reportBody.GetValueOrDefault("StrongholdType") is int sht && sht==3 && (int)reportBody["TechLevel"]! ==ds.TechLevel &&
              (string)Sql("SELECT state FROM local_scout_reports WHERE id=$1",reportRow)! =="sent","object-scout-report-mail-strongholdtype");
        var fr=scouts.Scouts(1).Single(s=>s.Idx==ready.Idx);time.Set(fr.LegEndMs+1);scouts.AdvanceAll();
        var villageTarget=Decode(protocol,swire.Handle(Req(protocol,"ApiExploreReq",new(){["Idx"]=ready.Idx,["Dst"]=Pt(0,0),["TargetId"]=more[0].CharId}),1)).Single();
        Check((int)villageTarget.Fields["Code"]! ==LocalScoutService.Forbidden,"village-as-scout-target-refused-8");
        using(var tx=db.BeginTransaction()){WorldObjectRegistry.Remove(db,tx,fortId);tx.Commit();}

        // ---- M: quests and achievement journal
        var qrules=LocalQuestState.DiscoveryServed;
        LocalQuestState.DiscoveryServed=true;
        var state=new LocalQuestState();
        using(var c=WorldObjectRegistry.Cmd(db,null,"SELECT kind,point_id,done_ms FROM local_discovery_done WHERE character_id=1"))
        using(var r=c.ExecuteReader())while(r.Read())state.Events.Add(new(r.GetInt32(0)==11?"village":"cave",0,1,r.GetInt64(2)));
        var q24=new LocalQuestDefinition(LocalQuestKind.Normal,1,24,0,0,1,0,[],0,0,0,0);var q25=q24 with{Condition=25};
        var visitedCount=(long)Sql("SELECT count(*) FROM local_discovery_done WHERE character_id=1 AND kind=11")!;
        Check(visitedCount>=3 && state.Progress(q24,new Dictionary<int,int>(),0)==visitedCount && state.Progress(q25,new Dictionary<int,int>(),0)==1,"quest-conditions-24-villages-25-caves");
        LocalQuestState.DiscoveryServed=false;
        Check(state.Progress(q24,new Dictionary<int,int>(),0) is null,"quest-conditions-unserved-without-discovery");
        LocalQuestState.DiscoveryServed=qrules;
        using(var data=NpgsqlDataSource.Create(connection))
        {
            using(var tx=db.BeginTransaction()){WorldObjectRegistry.Exec(db,tx,LocalProgressJournal.Schema);tx.Commit();}
            var journal=new LocalProgressJournal(data,new Dictionary<int,int>(),time);
            journal.Import(1);
            using var pdb=data.OpenConnection();
            Check(journal.Sum(pdb,null,1,LocalProgressKinds.VisitVillage,null)==visitedCount && journal.Sum(pdb,null,1,LocalProgressKinds.InvestigateCave,null)==1 &&
                  journal.Sum(pdb,null,1,LocalProgressKinds.Scout,null)>=1,"achievement-journal-48-49-43");
        }

        // ---- N: restart: state survives, a due investigation is applied by a new instance
        var rs=scouts.Scouts(1).First(s=>s.Phase=="idle");
        var cave2=caves.Where(c=>c.Risk==1 && c.Id!=cave.Id).OrderBy(Dist).First();
        using(var tx=db.BeginTransaction()){fogStore.Open(db,tx,1,castle.X,castle.Y,[(LocalFogGeometry.Tile(cave2.X),LocalFogGeometry.Tile(cave2.Y))]);tx.Commit();}
        Decode(protocol,swire.Handle(Req(protocol,"ApiExploreReq",new(){["Idx"]=rs.Idx,["Dst"]=Pt(0,0),["TargetId"]=cave2.CharId}),1));
        var rleg=scouts.Scouts(1).Single(s=>s.Idx==rs.Idx);time.Set(rleg.LegEndMs+1);scouts.AdvanceAll();
        var rinv=scouts.Scouts(1).Single(s=>s.Idx==rs.Idx);
        time.Set(rinv.WorkEndMs+1);
        using(var restarted=new LocalScoutService(connection,scoutSettings,camps,new LocalFogStore(connection,scoutSettings.OpenRadiusCells,scoutSettings.Revision),world,28,time){Discovery=discovery,Mail=mail,NextRandom=()=>0.5})
        {
            restarted.AdvanceAll();
            Check(rinv.Phase=="investigate" && restarted.Scouts(1).Single(s=>s.Idx==rs.Idx).Phase=="return" && restarted.InvestigateInfo(1).Caves.Length==2 &&
                  restarted.InvestigateInfo(1).Villages.Length>=3,"restart-applies-due-investigation-and-keeps-state");
        }
        world.Close(session);

        // ---- O: switch off: no discovery APIs, cave target stays 8
        var offSettings=scoutSettings with{Discovery=null};
        using(var plain=new LocalScoutService(connection,offSettings,camps,fogStore,world,28,time))
        {
            var pwire=new LocalScoutWire(protocol,plain,clock);
            var idle=plain.Scouts(1).First(s=>s.Phase=="idle" || s.Phase=="return");
            var refused=Decode(protocol,pwire.Handle(Req(protocol,"ApiExploreReq",new(){["Idx"]=idle.Idx,["Dst"]=Pt(0,0),["TargetId"]=cave.CharId}),1)).Single();
            var previous=LocalScoutService.Current;LocalScoutService.Current=plain;
            try{Check(!plain.DiscoveryOn && !LocalScoutWire.Handles(Req(protocol,"ApiInvestigateInfoReq",new())) && !pwire.IsItemApi(Req(protocol,"ApiVisitVillageReq",new(){["CharId"]=1L})) &&
                    (int)refused.Fields["Code"]! ==LocalScoutService.Forbidden && pwire.DyConstFrame().Length==0,"switch-off-everything-as-before");}
            finally{LocalScoutService.Current=previous;}
        }
        Console.WriteLine("WORLD_DISCOVERY_COMPONENT_CHECKS_PASSED="+_passed);
    }

    private static IReadOnlyDictionary<string,object?> D(IReadOnlyDictionary<string,object?> f,string k)=>(IReadOnlyDictionary<string,object?>)f[k]!;
    private static List<IReadOnlyDictionary<string,object?>> List(IReadOnlyDictionary<string,object?> f,string k)=>
        f.GetValueOrDefault(k) is System.Collections.IEnumerable e and not string?e.Cast<object>().OfType<IReadOnlyDictionary<string,object?>>().ToList():[];
    private static List<object> Raw(IReadOnlyDictionary<string,object?> f,string k)=>f.GetValueOrDefault(k) is System.Collections.IEnumerable e and not string?e.Cast<object>().ToList():[];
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
