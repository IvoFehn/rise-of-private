using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Npgsql;
using Rok.Persistence;
using Rok.PowerV131;
using Rok.ProtocolInputs;

// Real-database component checks for feature/garrison on an owned disposable rok_dgwt_* clone (scripts/Test-Garrison.ps1):
// (A) every request of the garrison and trading post chains (client Lua, read only) is routed and every answer carries the
// schema-required fields; (B) reinforcement between alliance members (send, receiver lists, recall by the sender, sending home
// and kick by the receiver, garrison follows the alliance); (C) city defence with the garrison against the test raid
// (both defend, reports for both, survivors stay); (D) alliance resource help through the trading post (local-transport-v1).
// Character 2 (City Hall 10, alliance center) owns the city and the alliance, character 1 is the member. No client, no socket.
public static class GarrisonComponentChecks
{
    private const string ProtectedParent="rok_dgwt_7ef75904134f4c14a5c74f689ded7ef3";
    private static int _passed;
    private static void Check(bool ok,string name)
    {
        if(!ok)throw new InvalidOperationException("GARRISON_CHECK_FAILED "+name);
        _passed++;Console.WriteLine("GARRISON_CHECK_OK "+name);
    }
    private sealed class ManualTime:TimeProvider
    {
        public DateTimeOffset Now=DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow()=>Now;
        public long Ms=>Now.ToUnixTimeMilliseconds();
        public void Set(long ms){if(ms>Ms)Now=DateTimeOffset.FromUnixTimeMilliseconds(ms);}
    }
    private sealed record Decoded(string Name,IReadOnlyDictionary<string,object?> Fields);

    // Requests of the chains (client Lua, read only) and the gateway wire that must answer them.
    private static readonly (string Api,string Wire,string Lua)[] Flow=
    [
        ("ApiReinforceBriefReq","pvp","UIObjectMapUIReinforcePopUp 7, UIObjectCastleReinforceMainPage 7 (CharId, TroopCnt, ReinforceTroopLimit)"),
        ("ApiDispatchTroopReq","march","MapUISelectTroops castleReinforce -> 1012"),
        ("ApiReinforceTroopReq","pvp","UIObjectCityUIAlliCenter 12/0 (Troops, Marchs, TroopLimit, MarchLimit), UIObjectTeleportNotice 11"),
        ("ApiGetOutReinforceReq","pvp","UIObjectCityUIAlliCenter 11/0 (CommAck.Code)"),
        ("ApiReinforceHistoryReq","pvp","UIObjectReinforceHistory 0"),
        ("ApiMapKickReinforceReq","pvp","UIObjectAlliReinforceMainPage 14/7/0, RallyHandler 10 (CommAck.Code)"),
        ("ApiMapReinforceRemUnitReq","pvp","AllianceHandler 195"),
        ("ApiReceiveTroopReq","march","UIObjectCastleReinforceMainPage 11/3 recall (1014)"),
        ("ApiRssTransportStatReq","pvp","CarriageHandler 18 (login GameLoadingMgrStep 83/4)"),
        ("ApiCarriageTaxRateReq","pvp","CarriageHandler 15/16 (UIObjectAllUIMarket 0)"),
        ("ApiCharMovePathReq","march","CarriageHandler 4 path preview"),
        ("ApiDispatchCarriageReq","pvp","CarriageHandler 1 (DispatchCarriageAck.Code, 296)"),
        ("ApiReceiveCarriageReq","pvp","CarriageHandler 2 (recall)"),
        ("ApiPlayerCastleReq","pvp","UIObjectAlliMemerListPopUpCMD 0 -> 0/5 (PlayerCastleAck.CastleCharId -> CastleReinforceMainPage)"),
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
        var schemaPath=Environment.GetEnvironmentVariable("ROK_PROTOCOL_SCHEMA_PATH")!;
        var input=VerifiedNativeProtocolInput.Load(schemaPath,Environment.GetEnvironmentVariable("ROK_PROTOCOL_RECOVERY_OBSERVATION")!,
            Environment.GetEnvironmentVariable("ROK_RETAINED_CLIENT_ROOT")!);
        var protocol=new VersionedProtocolAdapter(input);
        var required=RequiredFields.Load(schemaPath);

        // ---- A: Lua request chains -> routed wire
        foreach(var (api,wireName,lua) in Flow)
        {
            var id=protocol.ApiId(api);
            var routed=LocalCombatWire.Handles(id)?"combat":LocalPvpWire.Handles(id)?"pvp":LocalMarchWire.Handles(id)?"march":WorldMapSession.Handles(id)?"world":"none";
            Check(routed==wireName,$"routed-{api}-{id}-to-{wireName} ({lua}) got {routed}");
        }

        // ---- recovered original inputs, exactly as the host builds them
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

        var rules=LocalPvpRules.FromTables(Table,pvpSettings with{RequireCastleBuilding=false,CapacityWithoutCastle=25000,TestRaidEnabled=false,TransportRequireTargetMarket=true},combat);
        var raidRules=LocalPvpRules.FromTables(Table,pvpSettings with{RequireCastleBuilding=false,CapacityWithoutCastle=25000,TestRaidEnabled=true,TestRaidDelayMs=5000,TestRaidLevel=1,TransportRequireTargetMarket=true},combat);
        using var service=new LocalMarchService(connection,marchRules,world,protocol,mail,time,new Random(31));
        service.Initialize();service.EnableCombat(combat,rewards,hospital,commanders,mail);service.EnablePvp(rules,mail);service.EnablePvp(rules,mail);
        Check(true,"schema-idempotent-with-garrison-and-transport-ddl");
        var wire=new LocalMarchWire(service);var pvpWire=new LocalPvpWire(service);
        var legacy=service.Rules.Settings.LegacyTargetId;
        void Home(long c){for(var i=0;i<8 && service.Active(c).Count>0;i++){time.Set(service.Active(c).Max(m=>m.LegEndMs)+1);service.Advance();}}
        long T1(long c)=>(long)Sql("SELECT unit_count FROM armies WHERE character_id=$1 AND unit_id=1",c)!;
        long Res(long c,string kind)=>(long)Sql("SELECT amount FROM resources WHERE character_id=$1 AND kind=$2",c,kind)!;
        List<Decoded> Answer(byte[]? bytes,string context)
        {
            var frames=Decode(protocol,bytes??[]);
            foreach(var f in frames)
            {
                var missing=required.Missing(MessageOf(input,f.Name),f.Fields);
                if(missing.Count>0)throw new InvalidOperationException($"GARRISON_CHECK_FAILED required-fields {context} {f.Name}: {string.Join(",",missing)}");
            }
            return frames;
        }
        Decoded Pvp(long c,string api,Dictionary<string,object?> fields)=>Answer(pvpWire.Handle(Req(protocol,api,fields),c,c).Bytes,api+"-c"+c).Last();
        List<Decoded> March(long c,string api,Dictionary<string,object?> fields)=>Answer(wire.Handle(Req(protocol,api,fields),c,c,legacy).Bytes,api+"-c"+c);
        Dictionary<string,object?> Reinforce(long count,long target)=>new()
        {
            ["Heros"]=new object[]{new Dictionary<string,object?>{["HeroId"]=14,["Label"]=1,["Level"]=1}},
            ["Units"]=new object[]{new Dictionary<string,object?>{["UnitId"]=1,["Count"]=count}},["Dst"]=Pt(0,0),["TargetId"]=target,["Tag"]="dispatch_troop_2"
        };

        // ---- B: reinforcement between alliance members
        Home(1);Home(2);
        var allianceId=alliances.Create(2,2,"Garrison Check","GAR","1",1,"",true,1,0).AllianceId;
        Check(allianceId>0 && alliances.Apply(1,1,allianceId,false).Code==1,"alliance-owner-2-member-1");
        world.EnsureCastle(1);var castle2=world.Registry.Get(1_000_002)!;
        Sql("UPDATE armies SET unit_count=greatest(unit_count,1000) WHERE character_id=1 AND unit_id=1"); // explicit test troops on the clone
        var stock1=T1(1);
        var brief0=Pvp(1,"ApiReinforceBriefReq",new(){["CharId"]=castle2.CharId});
        Check(brief0.Name=="ApiReinforceBriefAck" && (long)brief0.Fields["ReinforceTroopLimit"]! >0 && (long)brief0.Fields["TroopCnt"]! ==0,"brief-1172-empty-city "+brief0.Fields["ReinforceTroopLimit"]);
        var sent=March(1,"ApiDispatchTroopReq",Reinforce(120,castle2.CharId)).Single(f=>f.Name=="ApiDispatchTroopAck");
        Check((int)sent.Fields["Code"]! ==1 && service.Active(1).Single() is {Purpose:"reinforce"},"reinforce-1012-to-ally-city");
        var g=service.Active(1).Single();
        Check((long)Pvp(1,"ApiReinforceBriefReq",new(){["CharId"]=castle2.CharId}).Fields["TroopCnt"]! ==120,"brief-counts-garrison-on-its-way");
        var coming=Pvp(2,"ApiReinforceTroopReq",new());
        Check(coming.Name=="ApiReinforceTroopAck" && List(coming.Fields,"Marchs").Count==1 && List(coming.Fields,"Troops").Count==0,"receiver-1165-lists-garrison-on-its-way");
        var c2=service.Watermark(2);var c1g=service.Watermark(1);
        time.Set(g.LegEndMs);service.Advance();
        Check(service.Get(g.Id)!.State=="reinforcing","garrison-arrives");
        // fix/garrison-3: B's troop list showed no garrison. Like a gatherer (carrier = field) the garrison's carrier is the city it sits in.
        var gIndex=service.Index(service.Get(g.Id)!,time.Ms);var carrierInfo=(Dictionary<string,object?>)gIndex["Carrier"]!;
        Check((int)gIndex["State"]! ==8 && (long)carrierInfo["CharId"]! ==castle2.CharId && (int)carrierInfo["CharType"]! ==3,"garrison-index-state-8-carrier-is-host-city");
        var pushed1=Answer(wire.Changes(1,c1g).Bytes,"push-garrison-owner").Where(f=>f.Name=="ApiPlayerTroopIndexNtf").SelectMany(f=>List(f.Fields,"List")).ToList();
        Check(pushed1.Any(t=>(long)t["TroopId"]! ==g.Id && Convert.ToInt32(t["State"])==8 && D(t,"Troop").GetValueOrDefault("Tag") as string=="dispatch_troop_2"),"garrison-owner-gets-index-push-state-8-with-client-tag (march slot)");
        var listed=Answer(wire.Handle(new(920,"ApiPlayerTroopsReq",new Dictionary<string,object?>()),1,1,legacy).Bytes,"920").Where(f=>f.Name=="ApiPlayerTroopIndexNtf").SelectMany(f=>List(f.Fields,"List")).ToList();
        Check(listed.Any(t=>(long)t["TroopId"]! ==g.Id),"garrison-in-owner-troop-list-920");
        var inside=Pvp(2,"ApiReinforceTroopReq",new());
        Check(List(inside.Fields,"Troops").Single()["TroopId"] is long tid && tid==g.Id && List(inside.Fields,"Marchs").Count==0 && (long)inside.Fields["TroopLimit"]! >0,
            "receiver-1165-lists-garrison-inside");
        Check(Answer(wire.Changes(2,c2).Bytes,"push-reinforce").Any(f=>f.Name=="ApiBeReinforceNtf"),"be-reinforce-ntf-to-receiver");
        Check(List(Pvp(2,"ApiReinforceHistoryReq",new()).Fields,"Historys").Any(h=>(long)h["TroopCnt"]! ==120),"reinforce-history-1167");
        // sender recall (1014 ApiReceiveTroopReq)
        var recall=March(1,"ApiReceiveTroopReq",new(){["TroopId"]=g.Id}).Last();
        Check(recall.Name=="ApiCommAck" && (int)recall.Fields["Code"]! ==1 && service.Get(g.Id)!.State=="returning","sender-recalls-garrison-1014");
        Home(1);Check(T1(1)==stock1,"recalled-garrison-home-without-loss");
        // receiver sends home (1168) and kick (1370)
        foreach(var (api,name) in new[]{(1168,"ApiGetOutReinforceReq"),(1370,"ApiMapKickReinforceReq")})
        {
            March(1,"ApiDispatchTroopReq",Reinforce(50,castle2.CharId));
            var m=service.Active(1).Single();time.Set(m.LegEndMs);service.Advance();
            var fields=api==1168?new Dictionary<string,object?>{["TroopId"]=m.Id}:new Dictionary<string,object?>{["CharId"]=castle2.CharId,["TroopId"]=m.Id};
            var foreignKick=Pvp(1,name,fields);
            Check((int)foreignKick.Fields["Code"]! !=1 && service.Get(m.Id)!.State=="reinforcing",$"{api}-refused-for-non-owner");
            var ack=Pvp(2,name,fields);
            Check(ack.Name=="ApiCommAck" && (int)ack.Fields["Api"]! ==api && (int)ack.Fields["Code"]! ==1 && service.Get(m.Id)!.State=="returning",$"{api}-receiver-sends-garrison-home");
            Home(1);
        }
        Check(T1(1)==stock1,"sent-home-garrisons-without-loss");
        var remUnit=Pvp(2,"ApiMapReinforceRemUnitReq",new(){["CharId"]=castle2.CharId,["RemUnitTypeList"]=Array.Empty<int>()});
        Check(remUnit.Name=="ApiCommAck" && (int)remUnit.Fields["Api"]! ==4560,"4560-answered");
        // garrison follows the alliance
        March(1,"ApiDispatchTroopReq",Reinforce(40,castle2.CharId));
        var g2=service.Active(1).Single();time.Set(g2.LegEndMs);service.Advance();
        Check(alliances.Quit(1,1,allianceId).Code==1,"member-leaves-alliance");
        time.Set(time.Ms+1000);service.Advance();
        Check(service.Get(g2.Id)!.State=="returning","garrison-returns-when-owner-leaves-alliance");
        Home(1);
        Check(alliances.Apply(1,1,allianceId,false).Code==1,"member-rejoins");

        // ---- C: city defence with the garrison (test raid, explicit test aid)
        service.EnablePvp(raidRules,mail);
        Sql("UPDATE armies SET unit_count=greatest(unit_count,300) WHERE character_id=2 AND unit_id=1");
        var stock2=T1(2);stock1=T1(1);
        March(1,"ApiDispatchTroopReq",Reinforce(200,castle2.CharId));
        var g3=service.Active(1).Single();
        time.Set(g3.LegEndMs);service.Advance();
        var raid=service.PvpBattlesAgainst(castle2.CharId).Last();
        Check(raid.State=="marching" && raid.AttackerMarch==0 && raid.DefenderCharacter==2 && raid.NextTickMs==g3.LegEndMs+5000,"test-raid-scheduled-on-garrison-arrival");
        var c1=service.Watermark(1);c2=service.Watermark(2);
        time.Set(raid.NextTickMs);service.Advance();
        var fight=service.PvpBattlesAgainst(castle2.CharId).Last();
        Check(fight.State=="fighting" && fight.Atk.Single().Kind=="npc" && fight.Def.Any(s=>s.Kind=="city" && s.Character==2) &&
              fight.Def.Any(s=>s.Kind=="march" && s.Character==1 && s.March==g3.Id && s.Start.Values.Sum()==200),"raid-city-and-garrison-defend "+fight.State);
        var refuse=March(1,"ApiReceiveTroopReq",new(){["TroopId"]=g3.Id}).Last();
        Check((int)refuse.Fields["Code"]! !=1 && service.Get(g3.Id)!.State=="reinforcing","garrison-recall-refused-while-city-fights");
        Check((int)Pvp(2,"ApiGetOutReinforceReq",new(){["TroopId"]=g3.Id}).Fields["Code"]! !=1,"send-home-refused-while-city-fights");
        for(var i=0;i<700 && service.PvpBattlesAgainst(castle2.CharId).Last().State=="fighting";i++){time.Set(time.Ms+combatSettings.TickMs*5);service.Advance();}
        var done=service.PvpBattlesAgainst(castle2.CharId).Last();
        Check(done.State is "won" or "lost" or "retreated","raid-ends "+done.State);
        service.SettlePvpFollowUps();service.SettlePvpFollowUps();
        JsonObject? Report(long c,long battle)
        {
            if(Sql("SELECT id FROM local_mails WHERE character_id=$1 AND dedupe_key=$2",c,"local-pvp:"+battle+":"+c) is not long id)return null;
            var e=mail.Page(c,"Report",0,200).Mails.Single(m=>m.Id==id);
            return JsonNode.Parse(Encoding.UTF8.GetString((byte[])protocol.DecodePayload("MailEntity",protocol.Encode("MailEntity",mailWire.Entity(e)))["Body"]!))!.AsObject();
        }
        var repOwner=Report(2,done.Id);var repGarrison=Report(1,done.Id);
        Check(repOwner is not null && repGarrison is not null,"raid-reports-for-city-owner-and-garrison");
        long Max(JsonObject r)=>r["Attacks"]!.AsObject().Single().Value!["Damage"]!["Max"]!.GetValue<long>();
        var defTotal=done.Def.Sum(s=>s.Start.Values.Sum());
        Check(Max(repOwner!)==defTotal && repOwner!["SelfChar"]!["CT"]!.GetValue<int>()==3,$"owner-report-counts-whole-defence {Max(repOwner)}/{defTotal}");
        Check(Max(repGarrison!)==200 && repGarrison!["SelfChar"]!["PId"]!.GetValue<long>()==1_000_001,$"garrison-report-own-troops {Max(repGarrison)}");
        foreach(var (c,r) in new[]{(2L,repOwner),(1L,repGarrison)})
        {
            var (unclassified,missing,_)=LocalCombatComponentChecks.ReportPathViolations(r);
            Check(unclassified.Length+missing.Length==0 && LocalCombatComponentChecks.UnresolvedReportHeroes(combat.HeroConfigs,r).Length==0,
                $"raid-report-client-paths c={c} missing={string.Join(",",missing)}");
        }
        var garrisonSide=done.Def.Single(s=>s.March==g3.Id);var lost1=garrisonSide.Wounded.Values.Sum()+garrisonSide.Dead.Values.Sum();
        var afterRaid=service.Get(g3.Id)!;
        Check(lost1<200?afterRaid.State=="reinforcing" && afterRaid.Units.Sum(u=>u.Count)==200-lost1:afterRaid.State=="done",$"garrison-survivors-stay {afterRaid.State} lost={lost1}");
        var citySide=done.Def.Single(s=>s.Kind=="city");
        Check(T1(2)==stock2-(citySide.Wounded.GetValueOrDefault(1)+citySide.Dead.GetValueOrDefault(1)),"city-troops-back-in-stock-minus-losses");
        Check(Answer(wire.Changes(1,c1).Bytes,"push-raid-c1").Count>=0 && service.EventsAfter(1,c1).Any(e=>e.Kind.StartsWith("pvp-end:",StringComparison.Ordinal)),"garrison-owner-notified-of-battle-end");
        Check(Answer(pvpWire.Handle(Req(protocol,"ApiReinforceTroopReq",new()),2,2).Bytes,"1164-after").Single() is var after1164 &&
              List(after1164.Fields,"Troops").Count==(afterRaid.State=="reinforcing"?1:0),"receiver-list-after-raid");
        if(afterRaid.State=="reinforcing"){March(1,"ApiReceiveTroopReq",new(){["TroopId"]=g3.Id});}
        Home(1);
        Check(T1(1)==stock1-lost1,"garrison-home-minus-own-losses");
        service.EnablePvp(rules,mail);

        // ---- D: alliance resource help through the trading post (local-transport-v1)
        var stat=Pvp(1,"ApiRssTransportStatReq",new());
        Check(stat.Name=="ApiRssTransportStatAck" && stat.Fields["Enable"] is true && (long)stat.Fields["TransportLimit"]! ==rules.TransportLimit && rules.TransportLimit==200_000_000,
            "4314-transport-stat-enabled-original-limit");
        var noMarket=Pvp(1,"ApiDispatchCarriageReq",new(){["PlayerId"]=castle2.CharId,["Res"]=new object[]{new Dictionary<string,object?>{["Type"]=1,["Value"]=1000L}}});
        Check(noMarket.Name=="ApiDispatchCarriageAck" && (int)noMarket.Fields["Code"]! ==LocalMarchService.SelfMarketLevelLimit,"carriage-without-own-trading-post-1299");
        Sql("INSERT INTO buildings(character_id,id,kind,level,x,y,state) VALUES(1,'garrison-test-market-1','19',1,-20,-20,1) ON CONFLICT DO NOTHING"); // explicit test building
        var noTarget=Pvp(1,"ApiDispatchCarriageReq",new(){["PlayerId"]=castle2.CharId,["Res"]=new object[]{new Dictionary<string,object?>{["Type"]=1,["Value"]=1000L}}});
        Check((int)noTarget.Fields["Code"]! ==LocalMarchService.MarketLevelLimit,"carriage-target-without-trading-post-296");
        Sql("INSERT INTO buildings(character_id,id,kind,level,x,y,state) VALUES(2,'garrison-test-market-2','19',1,-20,-20,1) ON CONFLICT DO NOTHING"); // explicit test building
        Sql("UPDATE resources SET amount=amount+20000 WHERE character_id=1 AND kind IN ('food','wood')"); // explicit test balance
        var tax=Pvp(1,"ApiCarriageTaxRateReq",new(){["TargetId"]=castle2.CharId});
        Check(tax.Name=="ApiCarriageTaxRateAck" && Math.Abs((float)tax.Fields["BaseRate"]! -0.35f)<1e-6 && (long)tax.Fields["TransportNum"]! ==0,"4312-tax-rate-market-level-1");
        var tooMuch=Pvp(1,"ApiDispatchCarriageReq",new(){["PlayerId"]=castle2.CharId,["Res"]=new object[]{new Dictionary<string,object?>{["Type"]=1,["Value"]=16000L}}}); // net 16.000-5.600=10.400 > 10.000
        Check((int)tooMuch.Fields["Code"]! ==LocalMarchService.MarketCapacityLimit,"carriage-above-capacity-299");
        // Clienttest ct-garrison-011: travel time 00:00:00. GetPathTime (CarriageHandler 5) = floor(sum of path distances / speed); the request names the
        // cities by SrcCharId/DstCharId, their map positions must win over the (unknown) member positions.
        var c1Pos=world.Registry.Get(1_000_001)!;
        var path=March(1,"ApiCharMovePathReq",new(){["SrcCharId"]=1_000_001L,["DstCharId"]=castle2.CharId,["Src"]=Pt(0,0),["Dst"]=Pt(0,0)}).Single();
        var pts=List(path.Fields,"Path");
        Check(path.Name=="ApiCharMovePathAck" && pts.Count==2 && Math.Abs((float)pts[0]["X"]!-(float)c1Pos.X)<0.01 && Math.Abs((float)pts[1]["Y"]!-(float)castle2.Y)<0.01,"carriage-path-preview-1050-from-char-ids");
        var small=March(1,"ApiCharMovePathReq",new(){["SrcCharId"]=1L,["DstCharId"]=2L,["Src"]=Pt(0,0),["Dst"]=Pt(0,0)}).Single();var spts=List(small.Fields,"Path");
        Check(spts.Count==2 && Math.Abs((float)spts[0]["X"]!-(float)c1Pos.X)<0.01 && Math.Abs((float)spts[1]["X"]!-(float)castle2.X)<0.01,"carriage-path-preview-1050-from-character-ids");
        var memberWire=new LocalAllianceWire(protocol,alliances){CastlePosition=ch=>world.Registry.Get(WorldCharIds.Castle(ch)) is { } o?(o.X,o.Y):null};
        var memberRows=Answer(protocol.Frame("ApiAsMemberListAck",new Dictionary<string,object?>{["Members"]=alliances.Members(allianceId).Select(m=>(object)memberWire.Member(m)).ToArray(),["UpdateTime"]=0L}),"2027").Single();
        Check(List(memberRows.Fields,"Members").Any(m=>m.GetValueOrDefault("Pos") is IReadOnlyDictionary<string,object?> mp && Math.Abs((float)mp["X"]!-(float)castle2.X)<0.01),"member-list-carries-city-position (UIObjectAllUIMarket path Src/Dst)");
        var player=Pvp(2,"ApiPlayerCastleReq",new(){["PlayerId"]=1_000_001L});
        Check(player.Name=="ApiPlayerCastleAck" && (long)player.Fields["CastleCharId"]! ==1_000_001 && (long)player.Fields["PlayerId"]! ==1_000_001,"player-castle-1182-for-member-popup");
        Check(Pvp(2,"ApiPlayerCastleReq",new(){["PlayerId"]=1_000_999L}).Name=="ApiCommAck","player-castle-unknown-player-commack");
        var exact=Pvp(1,"ApiDispatchCarriageReq",new(){["PlayerId"]=castle2.CharId,["Res"]=new object[]{new Dictionary<string,object?>{["Type"]=1,["Value"]=15385L}}});
        Check((int)exact.Fields["Code"]! ==1 && LocalMarchService.Tax(15385,0.35)==5385,"carriage-15385-food-tax-5385-load-10000-accepted (client slider ct-garrison-011)");
        { var ex=(long)D((IReadOnlyDictionary<string,object?>)exact.Fields["Carriage"]!,"Char")["Id"]!; Pvp(1,"ApiReceiveCarriageReq",new(){["CarriageId"]=ex}); time.Set(service.Carriage(ex)!.LegEndMs);service.Advance(); }
        var food1=Res(1,"food");var food2=Res(2,"food");var wood2=Res(2,"wood");
        var c2b=service.Watermark(2);
        var cart=Pvp(1,"ApiDispatchCarriageReq",new(){["PlayerId"]=castle2.CharId,["Res"]=new object[]{new Dictionary<string,object?>{["Type"]=1,["Value"]=4000L},
            new Dictionary<string,object?>{["Type"]=2,["Value"]=2000L}}});
        Check(cart.Name=="ApiDispatchCarriageAck" && (int)cart.Fields["Code"]! ==1 && cart.Fields.GetValueOrDefault("Carriage") is IReadOnlyDictionary<string,object?>,"carriage-dispatched-1057");
        var carriage=(IReadOnlyDictionary<string,object?>)cart.Fields["Carriage"]!;var cid=(long)D(carriage,"Char")["Id"]!;
        Check((long)carriage["TargetId"]! ==castle2.CharId && carriage["Sent"] is false && List(carriage,"Loads").Sum(l=>(long)l["Value"]!)==6000-1400-700 &&
              List(carriage,"PayLoads").Sum(l=>(long)l["Value"]!)==6000 && (int)D(carriage,"Char")["Type"]! ==12,"carriage-maps-loads-net-of-tax");
        Check(Res(1,"food")==food1-4000,"sender-pays-amount");
        var obj=world.Registry.Get(cid);
        Check(obj is not null && JsonNode.Parse(obj.PayloadJson)!["wire"]!.GetValue<string>()=="Carriages","carriage-is-map-object-wire-carriages");
        var ntf=Answer(protocol.Frame("ApiCarriageUpdateNtf",new Dictionary<string,object?>{["Carriage"]=service.CarriageMap(service.Carriage(cid)!),["Tick"]=1}),"carriage-update-ntf").Single();
        Check(ntf.Name=="ApiCarriageUpdateNtf","carriage-update-ntf-encodes-with-required-fields");
        var s1=world.Open(new PostgresNativeGameStore(connection,1,1),new LocalGatewayDispatcher(protocol,new PostgresNativeGameStore(connection,1,1),clock));
        var enter=Decode(protocol,s1.EnterWorldMap()); // EnterWorldMapAck.MapID is completed outside WorldMapSession (unchanged here)
        foreach(var car in List(enter.Single(f=>f.Name=="ApiEnterWorldMapAck").Fields,"Carriages"))
            Check(required.Missing("MapCarriage",car).Count==0,"enter-world-map-carriage-required-fields "+string.Join(",",required.Missing("MapCarriage",car)));
        Check(enter.Single(f=>f.Name=="ApiEnterWorldMapAck").Fields.GetValueOrDefault("Carriages") is System.Collections.IEnumerable list && list.Cast<object>().Count()==1 &&
              !List(enter.Single(f=>f.Name=="ApiEnterWorldMapAck").Fields,"Squares").Any(sq=>(long)D(sq,"Char")["Id"]! ==cid),"enter-world-map-lists-own-carriage-not-as-square");
        world.Close(s1);
        var cart1=service.Carriage(cid)!;
        time.Set(cart1.LegEndMs);service.Advance();
        Check(Res(2,"food")==food2+2600 && Res(2,"wood")==wood2+1300 && service.Carriage(cid)!.State=="back","receiver-gets-load-minus-tax-carriage-returns");
        var push2=wire.Changes(2,c2b);
        Check(push2.StockChanged,"receiver-resources-resynced");
        Check((long)Pvp(1,"ApiCarriageTaxRateReq",new(){["TargetId"]=castle2.CharId}).Fields["TransportNum"]! ==3900,"tax-rate-reports-received-today");
        time.Set(service.Carriage(cid)!.LegEndMs);service.Advance();
        Check(service.Carriage(cid)!.State=="done" && world.Registry.Get(cid) is null,"carriage-home-and-off-map");
        // recall on the way: everything back to the sender, nothing for the receiver
        food1=Res(1,"food");food2=Res(2,"food");
        Pvp(1,"ApiDispatchCarriageReq",new(){["PlayerId"]=castle2.CharId,["Res"]=new object[]{new Dictionary<string,object?>{["Type"]=1,["Value"]=3000L}}});
        var cid2=(long)Sql("SELECT max(id) FROM local_carriages WHERE character_id=1")!;var cc=service.Carriage(cid2)!;
        time.Set(cc.LegStartMs+(cc.LegEndMs-cc.LegStartMs)/2);
        var rc=Pvp(1,"ApiReceiveCarriageReq",new(){["CarriageId"]=cid2});
        Check(rc.Name=="ApiCommAck" && (int)rc.Fields["Code"]! ==1 && service.Carriage(cid2)!.State=="back","carriage-recall-1055");
        time.Set(service.Carriage(cid2)!.LegEndMs);service.Advance();
        Check(Res(1,"food")==food1 && Res(2,"food")==food2 && service.Carriage(cid2)!.State=="done","recalled-carriage-refunds-sender");
        Check((int)Pvp(1,"ApiReceiveCarriageReq",new(){["CarriageId"]=cid2}).Fields["Code"]! ==LocalMarchService.CarriageNotFound,"recall-finished-carriage-297");
        // outside the alliance
        Check(alliances.Quit(1,1,allianceId).Code==1,"member-leaves-for-transport");
        var foreign=Pvp(1,"ApiDispatchCarriageReq",new(){["PlayerId"]=castle2.CharId,["Res"]=new object[]{new Dictionary<string,object?>{["Type"]=1,["Value"]=100L}}});
        Check((int)foreign.Fields["Code"]! ==LocalMarchService.CarriageAllianceLimit,"carriage-outside-alliance-298");
        Check((long)Sql("SELECT count(*) FROM local_carriages WHERE state<>'done'")! ==0 && (long)Sql("SELECT count(*) FROM local_marches WHERE state<>'done' AND character_id IN (1,2)")! ==0,
            "final-consistency");
        Console.WriteLine("GARRISON_COMPONENT_CHECKS_PASSED="+_passed);
    }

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
        return doc.RootElement.GetProperty("apiMessages").TryGetProperty(api,out var m) && m.ValueKind==JsonValueKind.String?m.GetString()!:api.StartsWith("Api",StringComparison.Ordinal)?api[3..]:api;
    }
    private static IReadOnlyDictionary<string,object?> D(IReadOnlyDictionary<string,object?> f,string k)=>(IReadOnlyDictionary<string,object?>)f[k]!;
    private static List<IReadOnlyDictionary<string,object?>> List(IReadOnlyDictionary<string,object?> f,string k)=>
        f.GetValueOrDefault(k) is System.Collections.IEnumerable e?e.Cast<IReadOnlyDictionary<string,object?>>().ToList():[];
    private static Dictionary<string,object?> Pt(double x,double y)=>new(){["X"]=(float)x,["Y"]=(float)y};
    private static VersionedProtocolAdapter.GatewayFrame Req(VersionedProtocolAdapter protocol,string api,Dictionary<string,object?> fields)
    {
        var bytes=protocol.Frame(api,fields);
        if(!protocol.TryDecodeFrame(bytes,out var frame,out _) || frame is null)throw new InvalidDataException("Request did not round-trip "+api);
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
