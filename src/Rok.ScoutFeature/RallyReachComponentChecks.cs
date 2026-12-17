using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Npgsql;
using Rok.Persistence;
using Rok.PowerV131;
using Rok.ProtocolInputs;

// Real-database component checks for fix/rally-reach on an owned disposable rok_dgwt_* clone
// (scripts/Test-RallyReach.ps1). Replays the request chain the original client sends for a rally on a
// barbarian fort (fort popup -> 1175 CheckReach -> rally troop window -> 1100 -> alliance war tab ->
// march -> battle -> report -> return -> reward) through the gateway wires, and asserts that every
// request of the chain is routed to a handler and every answer carries all schema-required fields
// (a missing required field makes the client force exit). No client, no socket.
public static class RallyReachComponentChecks
{
    private const string ProtectedParent="rok_dgwt_7ef75904134f4c14a5c74f689ded7ef3";
    private static int _passed;
    private static void Check(bool ok,string name)
    {
        if(!ok)throw new InvalidOperationException("RALLY_REACH_CHECK_FAILED "+name);
        _passed++;Console.WriteLine("RALLY_REACH_CHECK_OK "+name);
    }
    private sealed class ManualTime:TimeProvider
    {
        public DateTimeOffset Now=DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow()=>Now;
        public long Ms=>Now.ToUnixTimeMilliseconds();
        public void Set(long ms){if(ms>Ms)Now=DateTimeOffset.FromUnixTimeMilliseconds(ms);}
    }
    private sealed record Decoded(string Name,IReadOnlyDictionary<string,object?> Fields);

    // Requests of the fort rally chain (client Lua, read only) and the gateway wire that must answer them.
    // Order of ScoutFeatureSocket: combat, pvp, march, world session.
    private static readonly (string Api,string Wire,string Lua)[] Flow=
    [
        ("ApiSearchNPCReq","combat","UIObjectMapUISearchPopUp: fort search tab"),
        ("ApiCharReq","world","WorldMapHandler.CharReq: tap on fort / rally square"),
        ("ApiRallyPrecheckReq","pvp","UIObjectMapUISelectTroops 50 -> RallyHandler 0"),
        ("ApiCheckReachReq","march","UIObjectMapUISelectTroops 51 -> callback 51/2 (CommAck.Code)"),
        ("ApiCharMovePathReq","march","UIObjectMapUISelectTroops: path line"),
        ("ApiGetCharTroopCapacityReq","march","WorldMapHandler: troop capacity"),
        ("ApiCreateRallyReq","pvp","UIObjectTroopSelectedPopUpRally 13 -> RallyHandler 1 (CommAck.Code)"),
        ("ApiRallyListReq","pvp","UIObjectAllianceRallyMain 1 -> RallyHandler 6"),
        ("ApiAllianceAlertReq","pvp","UIObjectAllianceRallyMain 1 / login 83/4 -> RallyHandler 11"),
        ("ApiGuestRallyListReq","pvp","RallyHandler 12"),
        ("ApiReinforceRallyReq","pvp","RallyHandler 3 (join)"),
        ("ApiCancelRallyReq","pvp","RallyHandler 7"),
        ("ApiKickRallyReinforceReq","pvp","RallyHandler 9"),
        ("ApiMapKickReinforceReq","pvp","RallyHandler 10"),
        ("ApiMoveRallyReq","pvp","RallyHandler 4"),
        ("ApiRallyChangeTroopReq","pvp","RallyHandler 5"),
        ("ApiCreateRallyFromCampReq","pvp","RallyHandler 2"),
        ("ApiChangeRallyCaptainReq","pvp","WorldMapHandler 262"),
        ("ApiChangeRallyRemUnitReq","pvp","WorldMapHandler 263 (UIObjectRallyListDetail)"),
        ("ApiReceiveTroopReq","march","recall of the rally captain (1014)"),
        ("ApiPlayerTroopsReq","march","troop index"),
    ];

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
        var pvpSettings=LocalPvpSettings.Load(configPath)??throw new InvalidDataException("pvp must be enabled");
        var combatSettings=LocalCombatSettings.Load(configPath)??throw new InvalidDataException("combat must be enabled");
        var marchSettings=LocalMarchSettings.Load(configPath)??throw new InvalidDataException("marches must be enabled");
        var fortSettings=LocalFortSettings.Load(configPath)??LocalFortSettings.Default;

        var schemaPath=Environment.GetEnvironmentVariable("ROK_PROTOCOL_SCHEMA_PATH")!;
        var input=VerifiedNativeProtocolInput.Load(schemaPath,Environment.GetEnvironmentVariable("ROK_PROTOCOL_RECOVERY_OBSERVATION")!,
            Environment.GetEnvironmentVariable("ROK_RETAINED_CLIENT_ROOT")!);
        var protocol=new VersionedProtocolAdapter(input);
        var required=RequiredFields.Load(schemaPath);

        // ---- A: Lua request chain -> routed wire (nothing may stay unanswered)
        foreach(var (api,wireName,lua) in Flow)
        {
            var id=protocol.ApiId(api);
            var routed=LocalCombatWire.Handles(id)?"combat":LocalPvpWire.Handles(id)?"pvp":LocalMarchWire.Handles(id)?"march":WorldMapSession.Handles(id)?"world":"none";
            Check(routed==wireName,$"routed-{api}-{id}-to-{wireName} ({lua}) got {routed}");
        }
        Check(protocol.ApiId("ApiCheckReachReq")==1175 && !LocalPvpWire.Handles(1175) && !LocalCombatWire.Handles(1175),"check-reach-1175-only-march-wire");
        Check(required.Of("CheckReachReq").SetEquals(["Src","Dst"]) && required.Of("CommAck").SetEquals(["Api","Code"]) && !required.HasMessage("CheckReachAck"),
            "schema-check-reach-req-src-dst-answer-is-commack-api-code");

        // ---- recovered original inputs, exactly as the host builds them (same as World2ComponentChecks)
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
        var allianceSettings=LocalGameRules.Current.Alliance??throw new InvalidDataException("alliance section required");
        using var alliances=new LocalAllianceStore(connection,LocalAllianceRules.FromTables(n=>Table(n),allianceSettings),time);
        if(Sql("SELECT to_regclass('local_alliance_members') IS NOT NULL") is true)Sql("DELETE FROM local_alliance_members WHERE character_id IN (1,2)");
        Sql("UPDATE resources SET amount=amount+10000 WHERE character_id=2 AND kind='gems'"); // explicit test balance (alliance founding)

        var rules=LocalPvpRules.FromTables(Table,pvpSettings,combat);
        // Character 2 of the parent clone has no castle building: the capacity of a level 1 castle is granted explicitly.
        var quick=LocalPvpRules.FromTables(Table,pvpSettings with{RequireCastleBuilding=false,CapacityWithoutCastle=25000},combat);
        using var service=new LocalMarchService(connection,marchRules,world,protocol,mail,time,new Random(23));
        service.Initialize();service.EnableCombat(combat,rewards,hospital,commanders,mail);service.EnablePvp(quick,mail);
        var wire=new LocalMarchWire(service);var pvpWire=new LocalPvpWire(service);
        var legacy=service.Rules.Settings.LegacyTargetId;
        for(var i=0;i<6 && service.Active(2).Count>0;i++){time.Set(service.Active(2).Max(m=>m.LegEndMs)+1);service.Advance();}
        var castle2=world.Registry.Get(1_000_002)!;
        var fort=service.SpawnFortAt(castle2.X+90,castle2.Y+90,1);
        List<Decoded> Answer(byte[]? bytes,string context)
        {
            var frames=Decode(protocol,bytes??[]);
            foreach(var f in frames)
            {
                var missing=required.Missing(MessageOf(input,f.Name),f.Fields);
                if(missing.Count>0)throw new InvalidOperationException($"RALLY_REACH_CHECK_FAILED required-fields {context} {f.Name}: {string.Join(",",missing)}");
            }
            return frames;
        }

        // ---- B: 1175 CheckReach (fort popup "Rally" -> UIObjectMapUISelectTroops 51)
        var reach=Answer(wire.Handle(Req(protocol,"ApiCheckReachReq",new(){["Src"]=Pt(castle2.X,castle2.Y),["Dst"]=Pt(fort.X,fort.Y)}),2,2,legacy).Bytes,"1175").Single();
        Check(reach.Name=="ApiCommAck" && (int)reach.Fields["Api"]! ==1175 && (int)reach.Fields["Code"]! ==LocalMarchService.Ok,"check-reach-1175-fort-on-open-map-ok");
        var far=Answer(wire.Handle(Req(protocol,"ApiCheckReachReq",new(){["Src"]=Pt(castle2.X,castle2.Y),["Dst"]=Pt(7100,100)}),2,2,legacy).Bytes,"1175-far").Single();
        Check((int)far.Fields["Code"]! ==LocalMarchService.Ok,"check-reach-1175-far-corner-inside-map-ok");
        var outside=Answer(wire.Handle(Req(protocol,"ApiCheckReachReq",new(){["Src"]=Pt(castle2.X,castle2.Y),["Dst"]=Pt(WorldGrid.Extent+10,50)}),2,2,legacy).Bytes,"1175-out").Single();
        Check(outside.Name=="ApiCommAck" && (int)outside.Fields["Api"]! ==1175 && (int)outside.Fields["Code"]! ==LocalMarchService.CannotMoveToTarget,"check-reach-1175-outside-map-237");
        var badSrc=Answer(wire.Handle(Req(protocol,"ApiCheckReachReq",new(){["Src"]=Pt(-1,-1),["Dst"]=Pt(fort.X,fort.Y)}),2,2,legacy).Bytes,"1175-src").Single();
        Check((int)badSrc.Fields["Code"]! ==LocalMarchService.CannotMoveToTarget,"check-reach-1175-negative-source-237");
        Check(LocalMarchWire.Reachable((castle2.X,castle2.Y),(fort.X,fort.Y)) && !LocalMarchWire.Reachable(null,(fort.X,fort.Y)),"reach-rule-equals-path-preview-rule");

        // ---- C: rally troop window (precheck, path line, capacity) - before an alliance exists the server refuses 1100 with 1007
        var pre=Answer(pvpWire.Handle(Req(protocol,"ApiRallyPrecheckReq",new(){["TargetId"]=fort.Id}),2,2).Bytes,"9997").Single();
        Check(pre.Name=="ApiRallyPrecheckAck" && pre.Fields["Rallied"] is false,"rally-precheck-9997-not-rallied");
        var path=Answer(wire.Handle(Req(protocol,"ApiCharMovePathReq",new(){["Src"]=Pt(castle2.X,castle2.Y),["Dst"]=Pt(fort.X,fort.Y)}),2,2,legacy).Bytes,"1050").Single();
        Check(path.Name=="ApiCharMovePathAck" && List(path.Fields,"Path").Count==2,"char-move-path-1050-straight-line");
        var cap=Answer(wire.Handle(Req(protocol,"ApiGetCharTroopCapacityReq",new(){["CharId"]=0L}),2,2,legacy).Bytes,"1137").Single();
        Check(cap.Name=="ApiGetCharTroopCapacityAck","troop-capacity-1137-answered");
        Sql("UPDATE armies SET unit_count=greatest(unit_count,4000) WHERE character_id=2 AND unit_id=1"); // explicit test troops on the clone
        Sql("UPDATE local_combat_players SET ap=1500 WHERE character_id=2");
        Dictionary<string,object?> Rally(long count)=>new()
        {
            ["Heros"]=new object[]{new Dictionary<string,object?>{["HeroId"]=14,["Label"]=1,["Level"]=1}},
            ["Units"]=new object[]{new Dictionary<string,object?>{["UnitId"]=1,["Count"]=count}},["TargetId"]=fort.Id,["PrepareTime"]=300000L
        };
        var noAlliance=Answer(pvpWire.Handle(Req(protocol,"ApiCreateRallyReq",Rally(500)),2,2).Bytes,"1100-no-alliance").Single();
        Check((int)noAlliance.Fields["Api"]! ==1100 && (int)noAlliance.Fields["Code"]! ==1007,"create-rally-without-alliance-1007");
        var noAlerts=Answer(pvpWire.Handle(Req(protocol,"ApiAllianceAlertReq",new()),2,2).Bytes,"1150-no-alliance").Single();
        Check(noAlerts.Name=="ApiAllianceAlertAck" && List(noAlerts.Fields,"List").Count==0,"alliance-alert-1150-answered-without-alliance");

        // ---- D: freshly founded alliance with one member (as in the client test), rally created
        var tag=new string(Enumerable.Range(0,3).Select(i=>(char)('A'+(int)(time.Ms/(long)Math.Pow(26,i)%26))).ToArray());
        var allianceId=alliances.Create(2,2,"Reach "+tag,"R"+tag,"1",1,"",true,1,0).AllianceId;
        Check(allianceId>0,"alliance-founded");
        var stock=(long)Sql("SELECT unit_count FROM armies WHERE character_id=2 AND unit_id=1")!;
        var cursor=service.Watermark(2);
        List<Decoded> created=[];long count=0;
        foreach(var candidate in new long[]{4000,3000,2000,1500,1000,500}.Where(c=>c<=stock))
        {
            count=candidate;
            created=Answer(pvpWire.Handle(Req(protocol,"ApiCreateRallyReq",Rally(count)),2,2).Bytes,"1100");
            if(created.Any(f=>f.Name=="ApiCommAck" && (int)f.Fields["Code"]! ==1))break;
        }
        Check(created.Any(f=>f.Name=="ApiCommAck" && (int)f.Fields["Api"]! ==1100 && (int)f.Fields["Code"]! ==1) && created.Any(f=>f.Name=="ApiPlayerTroopIndexNtf"),
            "create-rally-1100-ok-with-troop-index count="+count);
        var captain=service.Active(2).Single();var rally=service.Rally(captain.RallyId)!;
        Check(rally.PrepareEndMs-rally.PrepareStartMs==quick.PrepareMs(300000) && quick.PrepareMs(300000)==Math.Max(1000,(long)Math.Ceiling(300000*pvpSettings.PrepareFactor)),
            "prepare-time-5-min-times-prepare-factor "+(rally.PrepareEndMs-rally.PrepareStartMs));
        Check(Answer(pvpWire.Handle(Req(protocol,"ApiRallyPrecheckReq",new(){["TargetId"]=fort.Id}),2,2).Bytes,"9997-after").Single().Fields["Rallied"] is true,"rally-precheck-after-create-rallied");
        Check((int)Answer(wire.Handle(Req(protocol,"ApiCheckReachReq",new(){["Src"]=Pt(castle2.X,castle2.Y),["Dst"]=Pt(fort.X,fort.Y)}),2,2,legacy).Bytes,"1175-again")
            .Single().Fields["Code"]! ==1,"check-reach-unchanged-while-rallied");

        // ---- E: alliance war tab (RallyList 1101, AllianceAlert 1150, GuestRallyList 3122) and live update
        var list=Answer(pvpWire.Handle(Req(protocol,"ApiRallyListReq",new()),2,2).Bytes,"1101").Single();
        var mine=List(list.Fields,"RallyList");
        Check(list.Name=="ApiRallyListAck" && mine.Count==1 && (long)mine[0]["Captain"]! ==1_000_002 && (long)D(mine[0],"TargetInfo")["TargetId"]! ==fort.Id &&
              D(mine[0],"TargetInfo")["IsNPC"] is true && (long)mine[0]["PrepareEndTime"]! ==rally.PrepareEndMs && List(mine[0],"Troops").Count==1,"war-tab-1101-shows-fort-rally");
        // Clienttest rallyint-001: "Kapazitaet gesammelter Buendnistruppen 4.316/25.000" for 2.158 units. RallyHandler.ls
        // (source lines 1059-1069) sums Troops + Marchs + Square.Troops; every unit must be counted exactly once.
        Check(RallyUnits(mine[0])==count && (long)mine[0]["TroopLimit"]! ==rally.Capacity,$"war-tab-capacity-preparing-counts-once {RallyUnits(mine[0])}/{count}");
        var targetHero=List(D(mine[0],"TargetInfo"),"Heros").Single();
        Check(combat.HeroConfigs.Contains(((int)targetHero["HeroId"]!,Math.Max(1,targetHero.GetValueOrDefault("Star") is int ts?ts:1))) && (int)targetHero["HeroId"]! ==2,
            "war-tab-target-hero-is-hero-config-2 "+targetHero["HeroId"]);
        var fortSquare=service.FortSquare(fort,time.Ms);
        var squareHero=(Dictionary<string,object?>)((object[])((Dictionary<string,object?>)fortSquare["Captain"]!)["Heros"]!)[0]!;
        Check((int)squareHero["HeroId"]! ==2 && (int)squareHero["Star"]! ==1 && rules.Forts[1].HeroId==2 && rules.Forts[1].HeroStar==1 && rules.Forts.Values.All(f=>combat.HeroConfigs.Contains((f.HeroId,f.HeroStar))),
            "fort-commanders-are-hero-configs-level1-hero2-star1");
        var alerts=Answer(pvpWire.Handle(Req(protocol,"ApiAllianceAlertReq",new()),2,2).Bytes,"1150").Single();
        Check(alerts.Name=="ApiAllianceAlertAck" && List(alerts.Fields,"List").Count==0,"war-tab-1150-alliance-alert-empty-list");
        var guest=Answer(pvpWire.Handle(Req(protocol,"ApiGuestRallyListReq",new()),2,2).Bytes,"3122").Single();
        Check(guest.Name=="ApiGuestRallyListAck","war-tab-3122-guest-list");
        var update=Answer(wire.Changes(2,cursor).Bytes,"push-create");
        Check(update.Any(f=>f.Name=="ApiRallyUpdateNtf" && (long)f.Fields["Captain"]! ==1_000_002),"rally-update-ntf-pushed-to-member");
        foreach(var (api,name) in new[]{(1113,"ApiChangeRallyCaptainReq"),(1114,"ApiChangeRallyRemUnitReq")})
        {
            var fields=api==1113?new Dictionary<string,object?>{["CharId"]=1_000_002L,["TroopId"]=captain.Id}:new Dictionary<string,object?>{["Initiator"]=1_000_002L};
            var ack=Answer(pvpWire.Handle(Req(protocol,name,fields),2,2).Bytes,name).Single();
            Check(ack.Name=="ApiCommAck" && (int)ack.Fields["Api"]! ==api && (int)ack.Fields["Code"]! ==LocalMarchService.Forbidden,$"rally-detail-{api}-answered-forbidden");
        }

        // ---- F: march after the preparation, battle, report, return, reward
        var cursor2=service.Watermark(2);
        time.Set(rally.PrepareEndMs);service.Advance();
        Check(service.Rally(rally.Id)!.State=="marching","rally-marches-after-prepare-end");
        var marching=List(Answer(pvpWire.Handle(Req(protocol,"ApiRallyListReq",new()),2,2).Bytes,"1101-marching").Single().Fields,"RallyList").Single();
        Check(marching.ContainsKey("Square") && D(marching,"Square")["IsRally"] is true,"war-tab-shows-rally-square-while-marching");
        Check(RallyUnits(marching)==count && List(marching,"Troops").Count==0 && List(D(marching,"Square"),"Troops").Count==1,
            $"war-tab-capacity-marching-counts-once {RallyUnits(marching)}/{count}");
        var pushedMarch=Answer(wire.Changes(2,cursor2).Bytes,"push-march").Where(f=>f.Name=="ApiRallyUpdateNtf").ToList();
        Check(pushedMarch.Count>0 && pushedMarch.All(f=>RallyUnits(f.Fields)==count),"rally-update-ntf-capacity-counts-once");
        time.Set(service.Get(captain.Id)!.LegEndMs);service.Advance();
        for(var i=0;i<700 && service.PvpBattlesOf(captain.Id).Single().State=="fighting";i++){time.Set(time.Ms+combatSettings.TickMs*5);service.Advance();}
        var battle=service.PvpBattlesOf(captain.Id).Single();
        Check(battle.Kind=="fort" && battle.State=="won","fort-battle-won "+battle.State+" garrison="+rules.Forts[1].Units.Sum(u=>u.Count));
        service.SettlePvpFollowUps();service.SettlePvpFollowUps();
        var mailId=Sql("SELECT id FROM local_mails WHERE character_id=2 AND dedupe_key=$1","local-pvp:"+battle.Id+":2");
        Check(mailId is long,"battle-report-mail-for-captain");
        var entity=mail.Page(2,"Report",0,200).Mails.Single(m=>m.Id==(long)mailId!);
        var body=protocol.DecodePayload("MailEntity",protocol.Encode("MailEntity",mailWire.Entity(entity)));
        var report=JsonNode.Parse(Encoding.UTF8.GetString((byte[])body["Body"]!))!.AsObject();
        Check(report["SelfChar"]!["IsRally"]!.GetValue<bool>() && report["Attacks"]!.AsObject().Single().Value!["Def"]!.GetValue<int>()==2,"report-rally-victory");
        // Clienttest rallyint-001: opening this mail force-exited at BattleReport.lua:637 (enemy_hero_config nil, HId 10021).
        var unresolved=LocalCombatComponentChecks.UnresolvedReportHeroes(combat.HeroConfigs,report);
        var enemyIdt=report["Attacks"]!.AsObject().Single().Value!["CIdt"]!;
        Check(unresolved.Length==0 && enemyIdt["HId"]!.GetValue<int>()==2 && enemyIdt["HSt"]!.GetValue<int>()==1 && enemyIdt["NpcType"]!.GetValue<int>()==101,
            "report-all-hero-ids-in-hero-config enemy=2/1 "+string.Join(",",unresolved));
        var (unclassified,missingPaths,presentPaths)=LocalCombatComponentChecks.ReportPathViolations(report);
        Check(unclassified.Length==0 && missingPaths.Length==0,"report-required-client-paths-present "+string.Join(",",missingPaths));
        Check(presentPaths.Length==0,"report-presence-sensitive-paths-absent (rob/loot sections) "+string.Join(",",presentPaths));
        // Stored report written before this fix (enemy commander as hero_Hero row 10021, empty rob lists): repaired on delivery.
        var legacyReport=report.DeepClone().AsObject();var legacyAttack=legacyReport["Attacks"]!.AsObject().Single().Value!.AsObject();
        legacyAttack["CIdt"]!["HId"]=10021;legacyAttack["CIdt"]!["HSt"]=1;legacyAttack["SelfRobRess"]=new JsonArray();legacyAttack["OppsitRobRess"]=new JsonArray();
        var legacyBytes=Encoding.UTF8.GetBytes(legacyReport.ToJsonString());
        var legacyId=mail.SendReport(2,"Battle",legacyBytes,"",null,"legacy-fort-report:"+battle.Id);
        Check(LocalCombatComponentChecks.UnresolvedReportHeroes(combat.HeroConfigs,legacyReport).Length==1,"legacy-report-reproduces-unknown-hero-10021");
        var delivered=JsonNode.Parse(Encoding.UTF8.GetString((byte[])protocol.DecodePayload("MailEntity",protocol.Encode("MailEntity",
            mailWire.Entity(mail.Page(2,"Report",0,200).Mails.Single(m=>m.Id==legacyId))))["Body"]!))!.AsObject();
        Check(LocalCombatComponentChecks.UnresolvedReportHeroes(combat.HeroConfigs,delivered).Length==0 && LocalCombatComponentChecks.ReportPathViolations(delivered).Present.Length==0 &&
              delivered["Attacks"]!.AsObject().Single().Value!["CIdt"]!["HId"]!.GetValue<int>()==2,"legacy-report-repaired-on-delivery");
        Check(((byte[])Sql("SELECT body FROM local_mails WHERE id=$1",legacyId)!).SequenceEqual(legacyBytes),"legacy-report-stored-row-unchanged");
        Check(LocalBattleReportRepair.From(combat).Repair("Battle",Encoding.UTF8.GetBytes(report.ToJsonString())).SequenceEqual(Encoding.UTF8.GetBytes(report.ToJsonString())) &&
              LocalBattleReportRepair.From(combat).Repair("Player",legacyBytes)==legacyBytes,"repair-leaves-correct-and-other-mails-untouched");
        for(var i=0;i<6 && service.Active(2).Count>0;i++){time.Set(service.Active(2).Max(m=>m.LegEndMs)+1);service.Advance();}
        Check(service.Active(2).Count==0 && service.Rally(rally.Id)!.State is not ("preparing" or "marching" or "fighting"),"rally-home-and-closed");
        var pushed=Answer(wire.Changes(2,cursor2).Bytes,"push-end");
        Check(pushed.Any(f=>f.Name=="ApiRallyCancelNtf" && (long)f.Fields["Captain"]! ==1_000_002),"rally-cancel-ntf-removes-war-tab-entry");
        var reward=service.FortReward(battle.Id,2);
        Check(reward is { } rw && (rw.Loot.Length==0 || pushed.Any(f=>f.Name=="ApiBarKillRewardNtf" && (long)f.Fields["CharId"]! ==fort.Id)),"fort-reward-pushed "+(reward?.Loot.Length??-1));
        var after=(long)Sql("SELECT unit_count FROM armies WHERE character_id=2 AND unit_id=1")!;
        var lost=battle.Atk.Where(s=>s.Kind=="march").Sum(s=>s.Wounded.Values.Sum()+s.Dead.Values.Sum());
        Check(after==stock-lost,"troops-home-minus-losses "+after+"/"+stock+"-"+lost);
        var emptyList=Answer(pvpWire.Handle(Req(protocol,"ApiRallyListReq",new()),2,2).Bytes,"1101-end").Single();
        Check(List(emptyList.Fields,"RallyList").Count==0,"war-tab-empty-after-return");

        // ---- G: fix/rally-join - two-player rally (captain 2 = A, member 1 = B), as in clienttest ct-mprally-001
        // (B joined 33 s before PrepareEndTime with an 80 s march and was sent home: no member in the rally, no report for B).
        void HomeAll(long c){for(var i=0;i<8 && service.Active(c).Count>0;i++){time.Set(service.Active(c).Max(m=>m.LegEndMs)+1);service.Advance();}}
        long T1(long c)=>(long)Sql("SELECT unit_count FROM armies WHERE character_id=$1 AND unit_id=1",c)!;
        JsonObject? Report(long c,long battleId)
        {
            if(Sql("SELECT id FROM local_mails WHERE character_id=$1 AND dedupe_key=$2",c,"local-pvp:"+battleId+":"+c) is not long id)return null;
            var e=mail.Page(c,"Report",0,200).Mails.Single(m=>m.Id==id);
            return JsonNode.Parse(Encoding.UTF8.GetString((byte[])protocol.DecodePayload("MailEntity",protocol.Encode("MailEntity",mailWire.Entity(e)))["Body"]!))!.AsObject();
        }
        long Units(Decoded f)=>RallyUnits(f.Fields);
        IReadOnlyDictionary<string,object?> War(long c)=>List(Answer(pvpWire.Handle(Req(protocol,"ApiRallyListReq",new()),c,c).Bytes,"1101-join-c"+c).Single().Fields,"RallyList").Single();
        Dictionary<string,object?> Join(long count)=>new()
        {
            ["Heros"]=new object[]{new Dictionary<string,object?>{["HeroId"]=14,["Label"]=1,["Level"]=1}},
            ["Units"]=new object[]{new Dictionary<string,object?>{["UnitId"]=1,["Count"]=count}},["RallyCaptain"]=1_000_002L
        };
        Dictionary<string,object?> RallyOn(long target,long count,long prepare)=>new()
        {
            ["Heros"]=new object[]{new Dictionary<string,object?>{["HeroId"]=14,["Label"]=1,["Level"]=1}},
            ["Units"]=new object[]{new Dictionary<string,object?>{["UnitId"]=1,["Count"]=count}},["TargetId"]=target,["PrepareTime"]=prepare
        };
        HomeAll(1);HomeAll(2);
        Check(alliances.Apply(1,1,allianceId,false).Code==1,"join-member-1-enters-alliance-of-captain-2");
        world.EnsureCastle(1);service.PveInfo(1);
        Sql("UPDATE armies SET unit_count=greatest(unit_count,1000) WHERE character_id=1 AND unit_id=1");
        Sql("UPDATE armies SET unit_count=greatest(unit_count,2000) WHERE character_id=2 AND unit_id=1");
        Sql("UPDATE local_combat_players SET ap=1500 WHERE character_id IN (1,2)");
        const long CaptainUnits=600,MemberUnits=101;
        // Runs one fort rally to its end and checks battle membership, both reports and both returns.
        void Finish(LocalMarch lead,LocalMarch member,long stock1,long stock2,string tag)
        {
            Check(service.Rally(lead.RallyId)!.State=="marching",$"{tag}-rally-marching");
            var sq=world.Registry.Get(lead.Id);
            Check(sq is not null && JsonNode.Parse(sq.PayloadJson)!["fields"]!["Troops"]!.AsArray().Count==2,$"{tag}-rally-square-carries-both-members");
            var w=War(1);
            Check(RallyUnits(w)==CaptainUnits+MemberUnits && List(w,"Troops").Count==0 && List(D(w,"Square"),"Troops").Count==2,$"{tag}-war-tab-marching-capacity {RallyUnits(w)}");
            time.Set(service.Get(lead.Id)!.LegEndMs);service.Advance();
            var fight=service.PvpBattlesOf(lead.Id).Single();
            Check(fight.Atk.Count==2 && fight.Atk.Any(s=>s.Character==1 && s.Start.Values.Sum()==MemberUnits) && fight.Atk.Any(s=>s.Character==2 && s.Start.Values.Sum()==CaptainUnits),
                $"{tag}-battle-both-members-fight");
            for(var i=0;i<700 && service.PvpBattlesOf(lead.Id).Single().State=="fighting";i++){time.Set(time.Ms+combatSettings.TickMs*5);service.Advance();}
            var done=service.PvpBattlesOf(lead.Id).Single();
            Check(done.State is "won" or "lost" or "retreated",$"{tag}-battle-ends {done.State}");
            service.SettlePvpFollowUps();service.SettlePvpFollowUps();
            var repA=Report(2,done.Id);var repB=Report(1,done.Id);
            Check(repA is not null && repB is not null,$"{tag}-report-for-captain-and-member");
            long Max(JsonObject r)=>r["Attacks"]!.AsObject().Single().Value!["Damage"]!["Max"]!.GetValue<long>();
            Check(repA!["SelfChar"]!["IsRally"]!.GetValue<bool>() && repB!["SelfChar"]!["IsRally"]!.GetValue<bool>(),$"{tag}-reports-israllly");
            Check(Max(repA)==CaptainUnits+MemberUnits && repA["SOv"]!["Max"]!.GetValue<long>()==CaptainUnits+MemberUnits && repA["SelfChar"]!["PId"]!.GetValue<long>()==1_000_002,
                $"{tag}-captain-report-counts-all-members {Max(repA)}");
            Check(Max(repB)==MemberUnits && repB["SOv"]!["Max"]!.GetValue<long>()==MemberUnits && repB["SelfChar"]!["PId"]!.GetValue<long>()==1_000_001 &&
                  repB["SelfChar"]!["CtId"]!.GetValue<long>()==member.Id,$"{tag}-member-report-own-troops {Max(repB)}");
            foreach(var (c,r) in new[]{(2L,repA),(1L,repB)})
            {
                var (unclassified,missing,_)=LocalCombatComponentChecks.ReportPathViolations(r);
                Check(unclassified.Length+missing.Length==0 && LocalCombatComponentChecks.UnresolvedReportHeroes(combat.HeroConfigs,r).Length==0,$"{tag}-report-client-paths c={c}");
            }
            HomeAll(1);HomeAll(2);
            long Lost(long c)=>done.Atk.Where(s=>s.Character==c).Sum(s=>s.Wounded.Values.Sum()+s.Dead.Values.Sum());
            Check(service.Active(1).Count==0 && service.Active(2).Count==0 && T1(1)==stock1-Lost(1) && T1(2)==stock2-Lost(2),
                $"{tag}-both-home-minus-own-losses {T1(1)}/{stock1}-{Lost(1)} {T1(2)}/{stock2}-{Lost(2)}");
        }

        // G1: B joins during the preparation and arrives in time.
        var fortG1=service.SpawnFortAt(castle2.X+90,castle2.Y-90,1);
        var s1=T1(1);var s2=T1(2);var c1=service.Watermark(1);var c2=service.Watermark(2);
        Check(Answer(pvpWire.Handle(Req(protocol,"ApiCreateRallyReq",RallyOn(fortG1.Id,CaptainUnits,28800000)),2,2).Bytes,"1100-g1").Any(f=>f.Name=="ApiCommAck" && (int)f.Fields["Code"]! ==1),
            "g1-captain-creates-rally");
        var leadG1=service.Active(2).Single();var rallyG1=service.Rally(leadG1.RallyId)!;
        var apB=service.PveInfo(1).Ap;
        var joinG1=Answer(pvpWire.Handle(Req(protocol,"ApiReinforceRallyReq",Join(MemberUnits)),1,1).Bytes,"1108-g1");
        Check(joinG1.Any(f=>f.Name=="ApiReinforceRallyAck"),"g1-join-1108-ack");
        var memberG1=service.Active(1).Single();
        var castle1=world.Registry.Get(1_000_001)!;
        var travel=LocalMarchRules.TravelMs(WorldCastlePlacement.Distance(castle1.X,castle1.Y,castle2.X,castle2.Y),memberG1.Speed);
        Check(memberG1.Purpose=="rallyjoin" && memberG1.LegEndMs-memberG1.LegStartMs==travel && Math.Abs(service.PveInfo(1).Ap-(apB-rules.Forts[1].CostAp))<0.01,
            $"g1-member-marches-to-captain-city travel={travel}ms ap-paid");
        Check(memberG1.LegEndMs<rallyG1.PrepareEndMs,"g1-precondition-arrives-before-prepare-end");
        foreach(var c in new long[]{1,2})
        {
            var w=War(c);
            Check(RallyUnits(w)==CaptainUnits+MemberUnits && List(w,"Troops").Count==1 && List(w,"Marchs").Count==1,$"g1-war-tab-1101-counts-coming-member c={c} {RallyUnits(w)}");
        }
        foreach(var (c,cur) in new[]{(1L,c1),(2L,c2)})
        {
            var ntf=Answer(wire.Changes(c,cur).Bytes,"push-g1-c"+c).Where(f=>f.Name=="ApiRallyUpdateNtf").ToList();
            Check(ntf.Count>0 && Units(ntf[^1])==CaptainUnits+MemberUnits,$"g1-rally-update-ntf-with-member c={c}");
        }
        time.Set(memberG1.LegEndMs);service.Advance();
        Check(service.Get(memberG1.Id)!.State=="rallying" && service.Rally(rallyG1.Id)!.State=="preparing","g1-member-waits-in-captain-city");
        var wG1=War(2);
        Check(RallyUnits(wG1)==CaptainUnits+MemberUnits && List(wG1,"Troops").Count==2 && List(wG1,"Marchs").Count==0,$"g1-war-tab-member-arrived {RallyUnits(wG1)}");
        time.Set(rallyG1.PrepareEndMs);service.Advance();
        Check(service.Rally(rallyG1.Id)!.MarchStartMs==rallyG1.PrepareEndMs,"g1-launch-at-prepare-end");
        Finish(leadG1,memberG1,s1,s2,"g1");

        // G2: B joins shortly before PrepareEndTime (march longer than the rest): the rally waits for B (RallyState.Waiting).
        var fortG2=service.SpawnFortAt(castle2.X-90,castle2.Y+90,1);
        s1=T1(1);s2=T1(2);
        Check(Answer(pvpWire.Handle(Req(protocol,"ApiCreateRallyReq",RallyOn(fortG2.Id,CaptainUnits,300000)),2,2).Bytes,"1100-g2").Any(f=>f.Name=="ApiCommAck" && (int)f.Fields["Code"]! ==1),
            "g2-captain-creates-rally");
        var leadG2=service.Active(2).Single();var rallyG2=service.Rally(leadG2.RallyId)!;
        time.Set(rallyG2.PrepareEndMs-1000);
        Check(Answer(pvpWire.Handle(Req(protocol,"ApiReinforceRallyReq",Join(MemberUnits)),1,1).Bytes,"1108-g2").Any(f=>f.Name=="ApiReinforceRallyAck"),"g2-late-join-ack");
        var memberG2=service.Active(1).Single();
        Check(memberG2.LegEndMs>rallyG2.PrepareEndMs && memberG2.LegEndMs<=rallyG2.PrepareEndMs+pvpSettings.MaxWaitMs,"g2-precondition-arrives-after-prepare-end-within-wait");
        var c1b=service.Watermark(1);
        time.Set(rallyG2.PrepareEndMs);service.Advance();
        Check(service.Rally(rallyG2.Id)!.State=="preparing" && service.Get(memberG2.Id) is {State:"moving",Purpose:"rallyjoin"} && service.Get(leadG2.Id)!.State=="rallying",
            "g2-rally-waits-for-member-after-prepare-end");
        var wG2=War(1);
        Check(wG2.GetValueOrDefault("ForceOutTime") is long fo && fo==memberG2.LegEndMs && RallyUnits(wG2)==CaptainUnits+MemberUnits,"g2-war-tab-waiting-forceouttime-member-arrival");
        var lateJoin=Answer(pvpWire.Handle(Req(protocol,"ApiReinforceRallyReq",Join(10)),1,1).Bytes,"1108-g2-again").Single();
        Check(lateJoin.Name=="ApiCommAck" && (int)lateJoin.Fields["Code"]! !=1,"g2-no-new-join-while-waiting");
        time.Set(memberG2.LegEndMs-1);service.Advance();
        Check(service.Rally(rallyG2.Id)!.State=="preparing","g2-still-waiting-before-arrival");
        time.Set(memberG2.LegEndMs);service.Advance();
        Check(service.Rally(rallyG2.Id)!.MarchStartMs==memberG2.LegEndMs,"g2-launch-when-member-arrives");
        Check(Answer(wire.Changes(1,c1b).Bytes,"push-g2").Any(f=>f.Name=="ApiRallyUpdateNtf" && f.Fields.ContainsKey("Square")),"g2-rally-update-ntf-launch-to-member");
        Finish(leadG2,memberG2,s1,s2,"g2");

        // G3: arrival beyond rally.maxWaitMs (here 0): B turns back without battle, without losses, AP refunded, no report for B.
        var noWait=LocalPvpRules.FromTables(Table,pvpSettings with{RequireCastleBuilding=false,CapacityWithoutCastle=25000,MaxWaitMs=0},combat);
        service.EnablePvp(noWait,mail);
        var fortG3=service.SpawnFortAt(castle2.X-90,castle2.Y-90,1);
        s1=T1(1);
        Check(Answer(pvpWire.Handle(Req(protocol,"ApiCreateRallyReq",RallyOn(fortG3.Id,CaptainUnits,300000)),2,2).Bytes,"1100-g3").Any(f=>f.Name=="ApiCommAck" && (int)f.Fields["Code"]! ==1),
            "g3-captain-creates-rally");
        var leadG3=service.Active(2).Single();var rallyG3=service.Rally(leadG3.RallyId)!;
        time.Set(rallyG3.PrepareEndMs-1000);
        var apG3=service.PveInfo(1).Ap;
        Check(Answer(pvpWire.Handle(Req(protocol,"ApiReinforceRallyReq",Join(MemberUnits)),1,1).Bytes,"1108-g3").Any(f=>f.Name=="ApiReinforceRallyAck"),"g3-late-join-ack");
        var memberG3=service.Active(1).Single();
        time.Set(rallyG3.PrepareEndMs);service.Advance();
        Check(service.Rally(rallyG3.Id)!.State=="marching" && service.Get(memberG3.Id) is {State:"returning"} && service.Get(leadG3.Id)!.State is "moving" or "fighting",
            "g3-too-late-member-turns-back-rally-leaves");
        var apAfter=service.PveInfo(1).Ap;
        Check(Sql("SELECT state FROM local_pvp_ap WHERE march_id=$1",memberG3.Id) is string apState && apState==(combatSettings.RefundApWithoutBattle?"refunded":"consumed") &&
              (!combatSettings.RefundApWithoutBattle || apAfter>=apG3-0.01),$"g3-member-ap-refunded {apG3}->{apAfter}");
        time.Set(service.Get(leadG3.Id)!.LegEndMs);service.Advance();
        var fightG3=service.PvpBattlesOf(leadG3.Id).Single();
        Check(fightG3.Atk.Count==1 && fightG3.Atk.Single().Character==2,"g3-battle-without-late-member");
        for(var i=0;i<700 && service.PvpBattlesOf(leadG3.Id).Single().State=="fighting";i++){time.Set(time.Ms+combatSettings.TickMs*5);service.Advance();}
        service.SettlePvpFollowUps();
        HomeAll(1);HomeAll(2);
        Check(T1(1)==s1 && Report(1,fightG3.Id) is null && Report(2,fightG3.Id) is not null,"g3-member-home-without-losses-no-report");
        service.EnablePvp(quick,mail);
        Console.WriteLine("RALLY_REACH_COMPONENT_CHECKS_PASSED="+_passed);
    }

    // Schema-required fields (recursive): the client's protobuf decoder rejects a message without them.
    private sealed class RequiredFields
    {
        private readonly Dictionary<string,List<(string Name,string Type,string Label)>> _messages=new(StringComparer.Ordinal);
        public static RequiredFields Load(string path)
        {
            var r=new RequiredFields();
            using var doc=JsonDocument.Parse(File.ReadAllBytes(path));
            foreach(var m in doc.RootElement.GetProperty("messages").EnumerateObject())
                r._messages[m.Name]=m.Value.EnumerateArray().Select(f=>(f.GetProperty("name").GetString()!,f.GetProperty("type").GetString()!,f.GetProperty("label").GetString()!)).ToList();
            return r;
        }
        public bool HasMessage(string name)=>_messages.ContainsKey(name);
        public HashSet<string> Of(string message)=>_messages[message].Where(f=>f.Label=="required").Select(f=>f.Name).ToHashSet();
        public List<string> Missing(string message,IReadOnlyDictionary<string,object?> values,string prefix="")
        {
            var missing=new List<string>();
            if(!_messages.TryGetValue(message,out var fields))return missing;
            foreach(var (name,type,label) in fields)
            {
                var present=values.TryGetValue(name,out var v) && v is not null;
                if(label=="required" && !present){missing.Add(prefix+name);continue;}
                if(!present || !type.StartsWith('.') || !_messages.ContainsKey(type[1..]))continue;
                if(v is IReadOnlyDictionary<string,object?> one)missing.AddRange(Missing(type[1..],one,prefix+name+"."));
                else if(v is System.Collections.IEnumerable many and not string)
                    foreach(var item in many.OfType<IReadOnlyDictionary<string,object?>>())missing.AddRange(Missing(type[1..],item,prefix+name+"[]."));
            }
            return missing;
        }
    }
    private static string MessageOf(VerifiedNativeProtocolInput input,string api)
    {
        using var doc=JsonDocument.Parse(input.CopySchemaBytes());
        return doc.RootElement.GetProperty("apiMessages").TryGetProperty(api,out var m)?m.GetString()!:api.StartsWith("Api",StringComparison.Ordinal)?api[3..]:api;
    }
    // Units the war tab counts for one MapRally (RallyHandler.ls source lines 1059-1069): Troops + Marchs + Square.Troops.
    internal static long RallyUnits(IReadOnlyDictionary<string,object?> rally)
    {
        static long Units(IReadOnlyDictionary<string,object?> troop)=>List(troop,"Units").Sum(u=>Convert.ToInt64(u["Count"],System.Globalization.CultureInfo.InvariantCulture));
        var total=List(rally,"Troops").Sum(Units)+List(rally,"Marchs").Sum(m=>List(m,"Troops").Sum(Units));
        if(rally.GetValueOrDefault("Square") is IReadOnlyDictionary<string,object?> square)total+=List(square,"Troops").Sum(Units);
        return total;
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
