using System.Collections;
using System.Text.Json;
using Npgsql;
using Rok.Persistence;
using Rok.PowerV131;
using Rok.ProtocolInputs;
using Rok.ConstructionV231;

// Real-database component checks for local-endgame-v1 on an owned disposable rok_dgwt_* clone
// (scripts/Test-LocalEndgame.ps1; clone from New-TestDatabase.ps1 -Preset equipment so that character 1
// has City Hall 16). Realms, kingdom migration with passports through the inventory continuation,
// Lost Kingdom enter/return/season end, strongholds, crystal factory/research. Every frame is encoded
// and decoded with the original protocol schema. No client, no socket.
public static partial class LocalEndgameComponentChecks
{
    private const string ProtectedParent="rok_dgwt_7ef75904134f4c14a5c74f689ded7ef3";
    private static int _passed;
    private static void Check(bool ok,string name)
    {
        if(!ok)throw new InvalidOperationException("ENDGAME_CHECK_FAILED "+name);
        _passed++;Console.WriteLine("ENDGAME_CHECK_OK "+name);
    }
    private sealed class ManualTime:TimeProvider
    {
        public DateTimeOffset Now=DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow()=>Now;
    }
    private sealed record Decoded(string Name,IReadOnlyDictionary<string,object?> Fields);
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
    private static long N(object? v)=>v is null?0:Convert.ToInt64(v);
    private static IReadOnlyDictionary<string,object?> M(object? v)=>(IReadOnlyDictionary<string,object?>)v!;
    private static object?[] A(object? v)=>v is IEnumerable e and not string?e.Cast<object?>().ToArray():[];
    private static int Code(List<Decoded> frames,int api)=>frames.SingleOrDefault(f=>f.Name=="ApiCommAck" && N(f.Fields["Api"])==api) is { } a?(int)N(a.Fields["Code"]):-1;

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

        // ---- A: settings
        using(var none=JsonDocument.Parse("{\"clientBuild\":\"1.1.12.20\"}"))Check(LocalEndgameSettings.Parse(none.RootElement) is null,"without-section-off");
        using(var off=JsonDocument.Parse("{\"endgame\":{\"enabled\":false}}"))Check(LocalEndgameSettings.Parse(off.RootElement) is null,"enabled-false-off");
        bool Rejects(string json){try{using var d=JsonDocument.Parse(json);LocalEndgameSettings.Parse(d.RootElement);return false;}catch(InvalidDataException){return true;}}
        Check(Rejects("{\"endgame\":{\"enabled\":true,\"revision\":\"x\",\"servers\":[{\"id\":1,\"name\":\"a\"}]}}"),"revision-prefix-required");
        Check(Rejects("{\"endgame\":{\"enabled\":true,\"revision\":\"local-endgame-v1\",\"servers\":[{\"id\":1002,\"name\":\"a\"}]}}"),"servers-start-with-home-1");
        Check(Rejects("{\"endgame\":{\"enabled\":true,\"revision\":\"local-endgame-v1\",\"servers\":[{\"id\":1,\"name\":\"a\"},{\"id\":11601,\"name\":\"L\",\"lostKingdom\":true}],"+
            "\"kvk\":{\"enabled\":true,\"lostKingdomId\":11601,\"mode\":2},\"crystalTech\":{\"enabled\":true}}}"),"crystal-needs-conquer-mode");
        string CrystalJson(string factor)=>"{\"endgame\":{\"enabled\":true,\"revision\":\"local-endgame-v1\",\"servers\":[{\"id\":1,\"name\":\"a\"},{\"id\":11601,\"name\":\"L\",\"lostKingdom\":true}],"+
            "\"kvk\":{\"enabled\":true,\"lostKingdomId\":11601,\"mode\":16},\"crystalTech\":{\"enabled\":true,\"testDurationFactor\":"+factor+"}}}";
        using(var half=JsonDocument.Parse(CrystalJson("0.5")))
            Check(LocalEndgameSettings.Parse(half.RootElement) is {Crystal.TestDurationFactor:0.5,Crystal.Seckill:true} && Rejects(CrystalJson("0")) && Rejects(CrystalJson("1.5")),"crystal-test-duration-factor-0-1");
        Check(Rejects("{\"endgame\":{\"enabled\":true,\"revision\":\"local-endgame-v1\",\"servers\":[{\"id\":1,\"name\":\"a\"},{\"id\":9001,\"name\":\"L\",\"lostKingdom\":true}],"+
            "\"kvk\":{\"enabled\":true,\"lostKingdomId\":9001}}}"),"lost-kingdom-id-in-client-range");
        var fileSettings=LocalEndgameSettings.Load(configPath)??throw new InvalidDataException("endgame must be enabled in the checked config");
        // Test variant: season always running (the shipped anchor schedule starts with 24 h preparation).
        // Sections B-D check the LL1 season (mode 2, schema 401); a --variant crystal rule file (mode 16, schema 105) is
        // normalised to it here, section E derives its own crystal settings.
        var settings=fileSettings with{Kvk=fileSettings.Kvk with{Schedule="always",Mode=2,Schema=401},Crystal=fileSettings.Crystal with{Enabled=false},
            Migration=fileSettings.Migration with{TestPassGrant=5,CooldownSeconds=0}};
        Check(settings.Server(1002) is {MigrationTarget:true,LostKingdom:false} && settings.LostKingdom?.Id==11601 && settings.Kvk.LostKingdomId==11601,"config-servers-1-1002-11601");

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
        var technique=NativeTechniqueResearch.FromConfiguration(Environment.GetEnvironmentVariable("ROK_RECOVERY_RULE_EXTENSIONS"),recovered.Input);
        var power=NativePowerStore.FromRecoveredOriginalInputs(connection,heroCatalog,Environment.GetEnvironmentVariable("ROK_BUILDING_RULES_PATH")!,recovered,technique);
        if(LocalGameRules.Current?.Commanders is { } commanderSettings)power.Commanders=new LocalCommanderRules(recovered.Input,commanderSettings);
        power.Initialize([(1L,1L),(2L,2L)]);
        var protocol=new VersionedProtocolAdapter(input);
        var spawn=LocalGatewayDispatcher.LegacyMapSpawn();
        var worldConfig=WorldMapConfig.Load(configPath,spawn.X,spawn.Y)??throw new InvalidDataException("worldMap must be enabled");
        using var cities=new Rok.CityUpgradeV286.CityUpgradeStore(connection,recovered.CityUpgrades,(db,tx,a,c,j)=>{},speedups:speedups);
        using var db=new NpgsqlConnection(connection);db.Open();
        object? Sql(string sql,params object[] args)=>WorldObjectRegistry.Scalar(db,null,sql,args);

        // ---- B: realms install (additive), role directory
        Check(!WorldRealms.Enabled,"realms-off-before-install");
        LocalEndgameRealms.Install(connection,settings);
        LocalEndgameRealms.Install(connection,settings); // idempotent
        Check(WorldRealms.Enabled && Sql("SELECT count(*) FROM kingdoms WHERE id IN (1,1002,11601)") is 3L &&
              Sql("SELECT count(*) FROM information_schema.columns WHERE table_name='world_objects' AND column_name='realm'") is 1L,"realm-column-and-kingdom-rows");
        Check(Sql("SELECT count(*) FROM world_objects o JOIN characters c ON c.id=o.owner_character_id WHERE o.realm<>c.kingdom_id AND NOT EXISTS(SELECT 1 FROM local_realm_state s WHERE s.character_id=c.id)") is 0L &&
              Sql("SELECT count(*) FROM world_objects WHERE owner_character_id IS NULL AND realm<>0") is 0L or null,"owned-rows-in-owner-realm-nature-shared");
        var role=new NativeRoleServer(1,1,1,"Local Kingdom","Sever_Map_G1_1_v2",0);
        var records=role.DirectoryRecords().ToArray();
        Check(records.Length==2 && records.All(r=>!(bool)r["AllowLifeRelocate"]! && (int)r["Status"]! ==3 && (int)r["DistrictId"]! ==1 && (bool)r["IsVisible"]!) &&
              records.Select(r=>(int)r["ServerId"]!).SequenceEqual(new[]{1,1002}),"directory-1-and-1002-stage-k1-lostkingdom-hidden");
        Check(NativeRoleServer.Realms!.Known(1002) && NativeRoleServer.Realms.Known(1) && !NativeRoleServer.Realms.Known(11601),"role-login-known-servers");

        using var world=new WorldMapService(worldConfig with{ConsumeItems=true,LegacyPrototypeObjects=false},connection,protocol,new NativeWorldClock(),(a,c)=>c*1000,cities,backgroundPump:false);
        world.Initialize();
        var time=new ManualTime();
        using var store=new LocalEndgameStore(connection,settings,Table,(a,c)=>power.Read(a,c).Total,cities,worldConfig.Placement){Time=time,SeasonCore=null,Titles=null}; // local-kvk(-combat)-v1 checks: season core/titles off
        store.RoleServer=role;store.Initialize();store.Initialize();
        var wire=new LocalEndgameWire(protocol,store);
        LocalGatewayDispatcher Dispatcher(long a,long c)=>new(protocol,new PostgresNativeGameStore(connection,a,c),new NativeWorldClock());
        List<Decoded> Call(long a,long c,string api,Dictionary<string,object?> f)=>Decode(protocol,wire.Handle(Req(protocol,api,f),a,c).Bytes);
        var castle1=world.Registry.Get(1_000_001)!;var castle2=world.Registry.Get(1_000_002)!;
        List<Decoded> View(WorldMapSession s,WorldObject at)=>Decode(protocol,s.UpdateView(Req(protocol,"ApiUpdateViewReq",new(){["Pos"]=new Dictionary<string,object?>{["X"]=(float)at.X,["Y"]=(float)at.Y},["Level"]=4})));
        IEnumerable<long> Castles(List<Decoded> v)=>v.Where(f=>f.Name=="ApiWorldMapNtf").SelectMany(f=>A(f.Fields.GetValueOrDefault("Castles"))).Select(c=>N(M(M(c)["Char"])["Id"]));
        Check(castle1.Realm==1 && castle2.Realm==1,"castles-start-in-realm-1");
        var hall1=LocalEndgameStore.Hall(db,null,1);var hall2=LocalEndgameStore.Hall(db,null,2);
        Check(hall1>=16,"fixture-character-1-city-hall-16 ("+hall1+")");

        // ---- C: migration frames (Lua fields of ServerListMainPageNew / KingdomListMainPageNew / TransferServerRulesPage)
        var limit=Call(1,1,"ApiImmigrateLimitServerReq",new());
        Check(limit is [{Name:"ApiImmigrateLimitServerAck"} l] && A(l.Fields.GetValueOrDefault("ServerKvkStatus")).Select(x=>N(M(x)["Id"])).SequenceEqual(new long[]{1,1002}),"562-kvk-status-for-home-kingdoms");
        Check(Call(1,1,"ApiServerListInMatchingReq",new()) is [{Name:"ApiServerListInMatchingAck"}] && Call(1,1,"ApiServerS4Req",new()) is [{Name:"ApiServerS4Ack"}] &&
              Call(1,1,"ApiVisaPointConfigReq",new()) is [{Name:"ApiVisaPointConfigNtf"}],"7534-8413-8415-answered");
        Check(Call(1,1,"ApiImmigrateConstReq",new()) is [{Name:"ApiImmigrateConstNtf"} k] && A(k.Fields["Consts"]).Length==9,"591-consts-9");
        var powerAck=Call(1,1,"ApiImmigratePowerReq",new(){["ServerId"]=1002});
        Check(powerAck is [{Name:"ApiImmigratePowerAck"} p] && N(p.Fields["ServerId"])==1002 && N(p.Fields["Power"])>=power.Read(1,1).Total && N(p.Fields["OpenTime"])==0,"557-power-limit-above-player");
        var need=store.PassportsFor(power.Read(1,1).Total);
        Check(need>=1 && store.PassportsFor(4_000_000)==1 && store.PassportsFor(12_000_000)==2 && store.PassportsFor(200_000_000)==75,"passports-from-immigration_item");
        var info=Call(1,1,"ApiImmigrateInfoReq",new(){["ServerId"]=1002});
        Check(info is [{Name:"ApiImmigrateInfoAck"} i] && N(i.Fields["ItemCnt"])==need && N(i.Fields["CDEndTime"])==0,"560-item-count-and-no-cooldown");
        // V2 kingdom list: switches relocate_version_time/relocate_v2_version_time (legacy page crashed on _v2 map names).
        Check(Decode(protocol,wire.SwitchFrame()) is [{Name:"ApiSwitchFunctionNtf"} sw] && A(sw.Fields["List"]).Select(x=>(string)M(x)["Funciton"]!).SequenceEqual(new[]{"relocate_version_time","relocate_v2_version_time"}) &&
              A(sw.Fields["List"]).All(x=>N(M(x)["Status"])==1),"switch-ntf-v2-kingdom-list");
        Check(Call(1,1,"ApiImmigrateSubscribeReq",new(){["ServerId"]=1002,["Sub"]=true}) is [{Name:"ApiImmigrateSubscribeAck"} sub] && N(sub.Fields["Code"])==1 && N(sub.Fields["ServerId"])==1002,"590-subscribe-ack");
        Check(Call(1,1,"ApiVisaInfoReq",new(){["ServerId"]=1002}) is [{Name:"ApiVisaInfoAck"}] &&
              Call(1,1,"ApiKingdomRecruitMarketListReq",new()) is [{Name:"ApiKingdomRecruitMarketListAck"}] &&
              Call(1,1,"ApiRecruitMarketPlayerListReq",new()) is [{Name:"ApiRecruitMarketPlayerListAck"}] &&
              Call(1,1,"ApiKingdomInviteReceivedListReq",new()) is [{Name:"ApiKingdomInviteReceivedListAck"}] &&
              Code(Call(1,1,"ApiKingdomInviteReq",new(){["PlayerId"]=1_000_002L}),protocol.ApiId("ApiKingdomInviteReq"))==1,"market-and-visa-requests-answered");
        // Server-map button (StrategicViewHUD proto 41): ServerListMainPageNew opens only in the typed HotBattleAck callback.
        Check(Call(1,1,"ApiHotBattleReq",new(){["PlayerId"]=1_000_001L,["ServerId"]=1}) is [{Name:"ApiHotBattleAck"}] && Call(1,1,"ApiWorldAsBuildingListReq",new()) is [{Name:"ApiWorldAsBuildingListAck"}] &&
              Call(1,1,"ApiKVKTaskVillageInfoReq",new()) is [{Name:"ApiKVKTaskVillageInfoAck"}] && Call(1,1,"ApiBulletInfoReq",new()) is [{Name:"ApiBulletInfoAck"}] &&
              Code(Call(1,1,"ApiTradeImmigrationDiscountReq",new()),7995)==1,"strategic-view-requests-typed-acks");
        // Kingdom page: king info 555 and the disabled secondary password 600 (migrate button instead of password button).
        Check(Call(1,1,"ApiTempleSimpleInfoReq",new(){["ServerId"]=1002}) is [{Name:"ApiTempleSimpleInfoAck"} king] && king.Fields["LostLandOpen"] is false && N(king.Fields["KvkStatus"])==0,"555-king-info");
        Check(Call(1,1,"ApiSecondPasswordOpReq",new(){["Type"]=8}) is [{Name:"ApiSecondPasswordNtf"} pw,{Name:"ApiCommAck"}] && N(pw.Fields["CurStatus"])==2 && pw.Fields["SessionPass"] is true &&
              Decode(protocol,wire.SecondPasswordFrame()) is [{Name:"ApiSecondPasswordNtf"} pw2] && N(pw2.Fields["CurStatus"])==2,"600-second-password-disabled");        Check(Code(Call(2,2,"ApiKRelocateReq",new(){["ServerId"]=1002,["ProvinceId"]=0,["Type"]=3}),910)==(hall2>=16?151:371),"910-character-2-hall-or-passports");
        if((Sql("SELECT item_count FROM native_item_state WHERE character_id=1 AND item_id=136 AND expire_raw IS NULL") as long? ?? 0)<need)
            Check(Code(Call(1,1,"ApiKRelocateReq",new(){["ServerId"]=1002,["ProvinceId"]=0,["Type"]=3}),910)==151,"910-without-passports-151");
        Check(Code(Call(1,1,"ApiKRelocateReq",new(){["ServerId"]=4242,["ProvinceId"]=0,["Type"]=3}),910)==335,"910-unknown-server-335");
        Check(Code(Call(1,1,"ApiKRelocateReq",new(){["ServerId"]=11601,["ProvinceId"]=0,["Type"]=3}),910)==335,"910-lost-kingdom-not-a-migration-target");
        long Passports()=>Sql("SELECT item_count FROM native_item_state WHERE character_id=1 AND item_id=136 AND expire_raw IS NULL") as long? ?? 0;
        var beforeGrant=Passports();
        store.GrantTestPassports(1,1);store.GrantTestPassports(1,1);
        Check(Passports()==beforeGrant+5 && Sql("SELECT count(*) FROM native_item_continuations WHERE character_id=1 AND command->>'Kind'=$1",NativeBuildingSpeedups.MigrationTestKind) is 1L,"test-passports-once-5");
        Check(Code(Call(1,1,"ApiKRelocateReq",new(){["ServerId"]=1,["ProvinceId"]=0,["Type"]=3}),910)==377,"910-same-server-377");
        // Alliance rule: a member must leave first (343).
        var inAlliance=LocalEndgameStore.InAlliance(db,null,1);
        if(inAlliance)Check(Code(Call(1,1,"ApiKRelocateReq",new(){["ServerId"]=1002,["ProvinceId"]=0,["Type"]=3}),910)==343,"910-alliance-member-343");
        else
        {
            // Component fixture: 300M gold and 300M food, far above the storehouse protection (client dialog "Excess resources").
            foreach(var kind in new[]{"food","gold"})
                Sql("INSERT INTO resources(character_id,kind,amount) VALUES(1,$1,300000000) ON CONFLICT(character_id,kind) DO UPDATE SET amount=300000000",kind);
            var keep=store.ProtectedResources(db,null,1,out var keptKinds);
            Check(keptKinds==4 && keep.All(k=>k>0 && k<300_000_000),"storage-protection-four-resources-at-hall-16");
            var storeLevel=Sql("SELECT max(level) FROM buildings WHERE character_id=1 AND kind='15' AND coalesce(state,1) IN (1,2)") as int? ?? 0;
            var newCoin=Table("buildingfunction_storage").Single(r=>r["Level"].GetInt32()==storeLevel)["NewCoinCnt"].GetInt64();
            Check(keep[3]==newCoin && (storeLevel!=11 || keep[3]==560_000),"storage-protection-new-columns-like-client (storehouse "+storeLevel+", gold "+keep[3]+")");            var from=world.Registry.Get(1_000_001)!;
            Check(Code(Call(1,1,"ApiKRelocateReq",new(){["ServerId"]=1002,["ProvinceId"]=0,["Type"]=3}),910)==1,"910-migration-ok");
            var moved=world.Registry.Get(1_000_001)!;
            Check((long)Sql("SELECT amount FROM resources WHERE character_id=1 AND kind='gold'")! ==keep[3] && (long)Sql("SELECT amount FROM resources WHERE character_id=1 AND kind='food'")! ==keep[0],
                "unprotected-resources-removed-to-storehouse-protection");
            Check(moved.X!=from.X || moved.Y!=from.Y,"random-position-in-target-kingdom ("+moved.X+","+moved.Y+")");            Check(moved.Realm==1002 && WorldRealms.Home(db,null,1)==1002 && Sql("SELECT kingdom_id FROM characters WHERE id=1") is 1,"castle-realm-1002-home-1002-login-partition-1");
            Check(Passports()==beforeGrant+5-need,"passports-consumed-"+need);
            Check(Sql("SELECT count(*) FROM local_endgame_migrations WHERE character_id=1 AND from_home=1 AND to_home=1002 AND item_count=$1",need) is 1L &&
                  Sql("SELECT count(*) FROM actions WHERE character_id=1 AND kind='local_endgame_migration'") is >=1L,"migration-receipt-and-audit");
            using(var tx=db.BeginTransaction()){speedups.Inventory.Verify(db,tx,1,1);tx.Rollback();}
            Check(true,"inventory-continuation-verifies-after-migration");
            // Login/role/fog frames carry the new kingdom.
            var login=protocol.Frame("ApiLoginAck",new Dictionary<string,object?>{["PlayerId"]=1_000_001L,["ServerId"]=1,["AllianceId"]=0L,["OpenTime"]=0L,["Name"]="x",["Power"]=1L,["Avatar"]="1",
                ["ChatEnv"]="{}",["Civilization"]=1,["RegionId"]=1,["ChatToken"]="",["ChatBiz"]="",["Schema"]=0,["RegisterTime"]=0L,["RechargeSum"]=0d,["LastLogin"]=0L,["OriServerId"]=1});
            var patched=Decode(protocol,wire.Prepare(login,1,1)).Single().Fields;
            Check(N(patched["ServerId"])==1002 && N(patched["OriServerId"])==1002 && N(patched["MyLostLandId"])==11601,"loginack-server-1002-and-lost-land-id");
            var fog=Decode(protocol,wire.Prepare(Dispatcher(1,1).Reply(Req(protocol,"ApiFogReq",new()))!,1,1)).Single(f=>f.Name=="ApiFogInfoNewNtf").Fields;
            Check(N(fog["ServerId"])==1002,"fog-server-id-1002");
            var other=Decode(protocol,wire.Prepare(login,2,2)).Single().Fields;
            Check(N(other["ServerId"])==1 && N(other["OriServerId"])==1,"character-2-unchanged-kingdom-1");
            // Separate map instances: 1 and 2 do not see each other's city, both see shared nature objects.
            var s1=world.Open(new PostgresNativeGameStore(connection,1,1),Dispatcher(1,1));var s2=world.Open(new PostgresNativeGameStore(connection,2,2),Dispatcher(2,2));
            s1.EnterWorldMap();s2.EnterWorldMap();
            var v2=View(s2,castle2);var v1=View(s1,moved);
            Check(!Castles(v2).Contains(1_000_001) && !Castles(v1).Contains(1_000_002) && Castles(v1).Contains(1_000_001),"other-realm-cities-invisible");
            var nature=world.Registry.Query(WorldRect.Around(castle2.X,castle2.Y,3600)).Where(o=>o.Realm==0).Select(o=>o.CharId).ToHashSet();
            var seenBy2=v2.Where(f=>f.Name=="ApiWorldMapNtf").SelectMany(f=>new[]{"Squares","Rss","Fortresses"}.SelectMany(k=>A(f.Fields.GetValueOrDefault(k)))).Select(x=>N(M(M(x)["Char"])["Id"])).ToHashSet();
            Check(nature.Count==0 || nature.Overlaps(seenBy2),"shared-nature-visible");
            Check(WorldMapSession.Decide(true,WorldRect.Around(moved.X,moved.Y,100),null,false,new WorldChange(moved.CharId,moved,moved.Revision,moved.X,moved.Y),1)==WorldViewDecision.None &&
                  WorldMapSession.Decide(true,WorldRect.Around(moved.X,moved.Y,100),5,false,new WorldChange(moved.CharId,moved,moved.Revision+1,moved.X,moved.Y),1)==WorldViewDecision.Disappear &&
                  WorldMapSession.Decide(true,WorldRect.Around(moved.X,moved.Y,100),null,false,new WorldChange(moved.CharId,moved,moved.Revision,moved.X,moved.Y),1002)==WorldViewDecision.Update,"fan-out-respects-realm");
            world.Close(s1);world.Close(s2);
            // Back home with the remaining passports (or a second grant would be needed).
            if(Passports()>=need)
            {
                Check(Code(Call(1,1,"ApiKRelocateReq",new(){["ServerId"]=1,["ProvinceId"]=0,["Type"]=3}),910)==1 && world.Registry.Get(1_000_001)!.Realm==1 && WorldRealms.Home(db,null,1)==1,"migration-back-to-1");
            }
        }

        // ---- local-world-terrain-v1: random spots only between near land points of the client map (local extract)
        var landFile=Path.Combine(root,"local/recovery/map-points/Sever_Map_G1_1_v2.json");
        if(File.Exists(landFile))
        {
            var landRules=worldConfig.Placement with{LandPoints=WorldPlacementRules.LoadLandPoints(landFile)};
            var rnd=new Random(7);var spots=new List<(double X,double Y)>();
            for(var n=0;n<20;n++)if(WorldCastlePlacement.FindRandomFree(db,null,landRules,rnd,256,1_000_002) is { } s)spots.Add(s);
            Check(spots.Count==20 && spots.All(s=>landRules.LandPoints!.Any(p=>WorldCastlePlacement.Distance(p.X,p.Y,s.X,s.Y)<=31)),"random-spot-near-client-land-points");
        }
        else Console.WriteLine("ENDGAME_CHECK_SKIPPED land points file absent: "+landFile);
        // ---- D: Lost Kingdom (schedule always)
        var season=store.Season()!;
        Check(season.Running && season.Id==11601 && season.CloseMs>time.Now.ToUnixTimeMilliseconds(),"season-running");
        var strongholds=store.Strongholds();
        Check(strongholds.Count==settings.Kvk.Strongholds.Length && strongholds.All(o=>o.Realm==11601),"strongholds-in-lost-kingdom-realm");
        var list=Decode(protocol,wire.LostLandList(1)).Single();
        var entry=M(A(list.Fields["List"]).Single());
        Check(list.Name=="ApiLostLandListNtf" && N(list.Fields["Id"])==11601 && N(entry["State"])==3 && (string)entry["MapName"]! =="LostLand_Map_1_2_v2" &&
              N(entry["Mode"])==2 && N(entry["Schema"])==401 && A(entry["Members"]).Length==2,"3304-lost-land-entry");
        Check(Decode(protocol,wire.LostLandInfoNtf()) is [{Name:"ApiLostLandInfoNtf"} info3300] && A(info3300.Fields["Countries"]).Length==2,"3300-countries");
        Check(Code(Call(1,1,"ApiKRelocateReq",new(){["ServerId"]=1,["ProvinceId"]=0,["Type"]=1}),910)==335,"910-lostland-wrong-id-335");
        Check(Code(Call(1,1,"ApiKRelocateReq",new(){["ServerId"]=11601,["ProvinceId"]=0,["Type"]=2}),910)==377,"910-home-when-home-377");
        Check(Code(Call(1,1,"ApiKRelocateReq",new(){["ServerId"]=11601,["ProvinceId"]=0,["Type"]=1}),910)==1,"910-enter-lost-kingdom");
        var inKvk=world.Registry.Get(1_000_001)!;
        Check(inKvk.Realm==11601 && WorldRealms.KvkRealm(db,null,1)==11601 && store.InKvk(1),"castle-in-lost-kingdom-realm");
        if(settings.Kvk.TestEntryNear is { } testEntry)
            Check(WorldCastlePlacement.Distance(inKvk.X,inKvk.Y,testEntry.X,testEntry.Y) is var d && d>=90 && d<=testEntry.MaxDistance,
                $"test-entry-next-to-pass ({inKvk.X:0},{inKvk.Y:0})");
        Check(Code(Call(1,1,"ApiKRelocateReq",new(){["ServerId"]=1002,["ProvinceId"]=0,["Type"]=3}),910)==379,"no-migration-while-in-kvk-379");
        var kvkLogin=protocol.Frame("ApiLoginAck",new Dictionary<string,object?>{["PlayerId"]=1_000_001L,["ServerId"]=1,["AllianceId"]=0L,["OpenTime"]=0L,["Name"]="x",["Power"]=1L,["Avatar"]="1",
            ["ChatEnv"]="{}",["Civilization"]=1,["RegionId"]=1,["ChatToken"]="",["ChatBiz"]="",["Schema"]=0,["RegisterTime"]=0L,["RechargeSum"]=0d,["LastLogin"]=0L});
        var kl=Decode(protocol,wire.Prepare(kvkLogin,1,1)).Single().Fields;
        Check(N(kl["ServerId"])==11601 && N(kl["OriServerId"])==WorldRealms.Home(db,null,1) && kl["EnteredKvk"] is true && N(kl["MyLostLandId"])==11601,"loginack-in-kvk");
        Check(N(kl["CountryId"])==store.CountryOf(1) && store.CountryOf(1)>=1,"loginack-country-of-home-kingdom");
        Check(Call(1,1,"ApiKingdomTechReq",new(){["PlayerId"]=1_000_001L,["LostLandId"]=11601,["CountryId"]=1}) is [{Name:"ApiKingdomTechAck"}] &&
              Code(Call(1,1,"ApiKingdomTechDonatePointReq",new(){["PlayerId"]=1_000_001L,["LostLandId"]=11601}),3535)==1 &&
              Code(Call(1,1,"ApiGuestCanLoginReq",new(){["ServerId"]=1002}),188)==8 && Code(Call(1,1,"ApiGuestCanLoginReq",new(){["ServerId"]=11601}),188)==1,
              "kvk1-kingdom-tech-typed-guest-view-refused-own-realm-ok (coordinate search)");        var s3=world.Open(new PostgresNativeGameStore(connection,1,1),Dispatcher(1,1));s3.EnterWorldMap();
        var near=strongholds[0];
        var kv=Decode(protocol,s3.UpdateView(Req(protocol,"ApiUpdateViewReq",new(){["Pos"]=new Dictionary<string,object?>{["X"]=(float)near.X,["Y"]=(float)near.Y},["Level"]=4})));
        var ntf=kv.Single(f=>f.Name=="ApiWorldMapNtf").Fields;
        Check(A(ntf.GetValueOrDefault("Fortresses")).Length>=1 && A(ntf.GetValueOrDefault("Passes")).Length>=1 &&
              A(ntf.GetValueOrDefault("Fortresses")).All(x=>M(x).ContainsKey("Territory") && M(x).ContainsKey("Captain") && N(M(M(x)["Char"])["Type"])==4),"holy-sites-and-passes-in-view");
        Check(A(ntf.GetValueOrDefault("Fortresses")).Concat(A(ntf.GetValueOrDefault("Passes"))).All(x=>M(M(x)["Captain"]).ContainsKey("SkillSystem") && N(M(M(x)["HP"])["MaxHP"])>0 && M(M(x)["HP"]).ContainsKey("HP")),
              "strongholds-captain-skillsystem-and-hp (WorldMapHandler 2362/3202)");
        Check(!Castles(kv).Contains(1_000_002),"home-cities-invisible-in-kvk");
        world.Close(s3);
        Check(Call(1,1,"ApiWorldStrongholdListReq",new()) is [{Name:"ApiWorldStrongholdListAck"} sl] && A(sl.Fields["List"]).Length==strongholds.Count &&
              Call(1,1,"ApiStrongholdDetailReq",new(){["CharId"]=near.CharId}) is [{Name:"ApiStrongholdDetailAck"}],"1159-1197-answered");
        // Return home consumes item 45 (client "x1 used") when owned: explicit teleport test items first.
        cities.GrantWorldTeleportTestItems(1,1,2,44,45,Guid.NewGuid().ToString("N"));
        long Item45()=>Sql("SELECT item_count FROM native_item_state WHERE character_id=1 AND item_id=45 AND expire_raw IS NULL") as long? ?? 0;
        var item45=Item45();        Check(Code(Call(1,1,"ApiKRelocateReq",new(){["ServerId"]=1,["ProvinceId"]=0,["Type"]=2}),910)==1 && world.Registry.Get(1_000_001)!.Realm==WorldRealms.Home(db,null,1) && !store.InKvk(1),"910-return-home");
        Check(item45<1 || Item45()==item45-1 && Sql("SELECT count(*) FROM local_kvk_moves WHERE character_id=1 AND direction='home' AND item_id=45") is >=1L,"return-home-consumes-item-45 ("+item45+"->"+Item45()+")");
        using(var tx=db.BeginTransaction()){speedups.Inventory.Verify(db,tx,1,1);tx.Rollback();}
        Check(Code(Call(1,1,"ApiLostLandListReq",new()),protocol.ApiId("ApiLostLandListReq"))==1,"3303-answered-with-commack");
        Check(Code(Call(1,1,"ApiKRelocateReq",new(){["ServerId"]=11601,["ProvinceId"]=0,["Type"]=1}),910)==1,"re-enter-for-season-end");
        // Season end (anchor schedule, time after close): the next login brings the city home.
        var anchorStore=new LocalEndgameStore(connection,settings with{Kvk=settings.Kvk with{Schedule="anchor"}},Table,(a,c)=>power.Read(a,c).Total,cities,worldConfig.Placement){Time=time,SeasonCore=null,Titles=null}; // local-kvk(-combat)-v1 checks: season core/titles off
        var anchored=anchorStore.Season()!;
        time.Now=DateTimeOffset.FromUnixTimeMilliseconds(anchored.CloseMs+1000);
        Check(anchorStore.Season()!.State==4 && anchorStore.MyLostLandId(1)==0,"anchor-season-ends");
        Check(anchorStore.ReconcileKvk(1) && world.Registry.Get(1_000_001)!.Realm==WorldRealms.Home(db,null,1) && Sql("SELECT count(*) FROM local_kvk_moves WHERE character_id=1 AND direction='season-end'") is 1L,"season-end-returns-home");
        anchorStore.Dispose();time.Now=DateTimeOffset.UtcNow;
        Check(wire.PreviewEvent(1) is null,"no-preview-while-running");
        var preview=new LocalEndgameWire(protocol,new LocalEndgameStore(connection,settings with{Kvk=settings.Kvk with{Schedule="anchor",AnchorUnixSeconds=DateTimeOffset.UtcNow.ToUnixTimeSeconds()}},Table,(a,c)=>0,cities,worldConfig.Placement){SeasonCore=null,Titles=null}).PreviewEvent(1);
        var evt=Decode(protocol,protocol.Frame("ApiEventListNtf",new Dictionary<string,object?>{["List"]=new object[]{preview!}})).Single();
        var x=M(A(evt.Fields["List"]).Single());
        using(var custom=JsonDocument.Parse((byte[])x["CustomData"]!))
            Check((string)x["UIType"]! =="Preview_8plus1" && N(x["TargetServerId"])==1 && custom.RootElement.GetProperty("KVKAgenda").EnumerateObject().Count()==3,"preview-event-agenda");

        // ---- E: crystal technology (season mode LL4, schema 105)
        var crystalSettings=settings with{Kvk=settings.Kvk with{Mode=16,Schema=105,Strongholds=[]},Crystal=new LocalCrystalSettings(true,"kvk",25,60000)};
        using var crystal=new LocalEndgameStore(connection,crystalSettings,Table,(a,c)=>power.Read(a,c).Total,cities,worldConfig.Placement){Time=time,SeasonCore=null,Titles=null}; // local-kvk(-combat)-v1 checks: season core/titles off
        crystal.Initialize();
        var cw=new LocalEndgameWire(protocol,crystal);
        Check(crystal.CrystalSchema==105 && crystal.KnownTechType(301),"crystal-schema-105");
        Check(crystal.CrystalActive(1),"crystal-active-in-ll4-season");
        List<Decoded> CC(string api,Dictionary<string,object?> f)=>Decode(protocol,cw.Handle(Req(protocol,api,f),1,1).Bytes);
        Check(CC("ApiCrystalTransReq",new(){["Num"]=10}) is var noFactory && Code(noFactory,130)==8,"trans-without-factory-refused");
        Check(Code(CC("ApiKVKTechniqueUpgradeReq",new(){["Id"]="301",["Seckill"]=false}),263)==432,"research-needs-crystal-tech-building");
        // Below City Hall 25 the original hall/count rule refuses the season building (the special gate itself passes).
        ConstructionStore.SpecialAdmission=(c,t)=>t is 43 or 44 && crystal.CrystalActive(c);
        var hallBefore=Sql("SELECT max(level) FROM buildings WHERE character_id=1 AND kind='city_hall'") is int hb?hb:0;
        using(var constructions=new ConstructionStore(connection,recovered.Construction,(dbx,tx,a,c,j)=>{},time))
        {
            var r=constructions.Begin(1,1,43,10,10,false,false);
            Check(hallBefore>=25?r.Success:!r.Success && r.Reason!="unverified-special-construction" && r.Reason!="unverified-construction-variant",
                "season-building-passes-special-gate (hall "+hallBefore+", "+(r.Success?"started":r.Reason)+")");
        }
        // Component fixture (like -Preset hall25 + the client upgrade): City Hall 25, restored at the end of this section.
        Sql("UPDATE buildings SET level=25 WHERE character_id=1 AND kind='city_hall'");
        Sql("INSERT INTO actions(character_id,kind,detail) VALUES(1,'endgame-component-fixture','city hall 25 for the crystal buildings, restored by the component check')");
        long Res(string kind)=>Sql("SELECT amount FROM resources WHERE character_id=1 AND kind=$1",kind) as long? ?? 0;
        foreach(var kind in new[]{"food","wood","stone","gold"}) // component fixture: enough of each resource for both buildings and the conversion
            Sql("INSERT INTO resources(character_id,kind,amount) VALUES(1,$1,20000) ON CONFLICT(character_id,kind) DO UPDATE SET amount=GREATEST(resources.amount,20000)",kind);
        string BuildingId(int type)=>(string)Sql("SELECT id FROM buildings WHERE character_id=1 AND kind=$1",type.ToString())!;
        ConstructionJob BeginSeason(ConstructionStore s,int type)
        {
            // First free 6x6 spot of the City Hall 25 layout; other refusals fail the check.
            for(var y=-20;y<=20;y+=2)for(var x=-20;x<=20;x+=2)
            {
                var r=s.Begin(1,1,type,x,y,false,false);
                if(r.Success)return r.Job!;
                if(r.Reason is not ("occupied-building-position" or "invalid-building-position"))throw new InvalidOperationException("ENDGAME_CHECK_FAILED season-building-begin-"+type+" "+r.Reason);
            }
            throw new InvalidOperationException("ENDGAME_CHECK_FAILED no free spot for "+type);
        }
        // local-construction-retry-v1 + local-crystal-v1: crystal buildings complete through the real construction path.
        using(var constructions=new ConstructionStore(connection,recovered.Construction,power.ObserveConstruction,time))
        {
            var job44=BeginSeason(constructions,44);
            Check(job44.Duration==2000 && JsonDocument.Parse(job44.Terms).RootElement.GetProperty("specialAdmission").GetString()==ConstructionStore.SpecialAdmissionRevision,
                "crystal-tech-44-started-2s-special-admission-captured");
            Check(Code(CC("ApiKVKTechniqueUpgradeReq",new(){["Id"]="301",["Seckill"]=false}),263)==432,"research-refused-while-44-under-construction");
            time.Now=time.Now.AddSeconds(2);
            ConstructionStore.SpecialAdmission=null; // completion relies on the captured flag, not on the season gate
            Check(constructions.AdvanceDue()==1 && Sql("SELECT level FROM buildings WHERE character_id=1 AND kind='44'") is 1 &&
                  Sql("SELECT state FROM native_construction_v231_jobs WHERE id=$1",job44.Id) is "completed" &&
                  Sql("SELECT count(*) FROM native_construction_v231_power_events WHERE job_id=$1",job44.Id) is 1L,"crystal-tech-44-completed-level-1-power-booked");
            ConstructionStore.SpecialAdmission=(c,t)=>t is 43 or 44 && crystal.CrystalActive(c);
            // Crystal factory 43, first completion attempts fail deterministically: back-off, quarantine after 5, no endless retry.
            var job43=BeginSeason(constructions,43);
            time.Now=time.Now.AddSeconds(2);
            var failures=new List<(long Job,int Attempt,bool Quarantined)>();
            using(var failing=new ConstructionStore(connection,recovered.Construction,(_,_,_,_,_)=>throw new InvalidOperationException("crystal-quarantine-probe"),time)
                  {CompletionFailed=(j,e,a,q)=>failures.Add((j,a,q))})
            {
                var thrown=0;
                for(var attempt=0;attempt<5;attempt++)
                {
                    try{failing.AdvanceDue();}catch(InvalidOperationException e) when(e.Message=="crystal-quarantine-probe"){thrown++;}
                    Check(failing.AdvanceDue()==0,"back-off-skips-failed-job-"+attempt); // within the back-off: no attempt, no throw
                    time.Now=time.Now.AddSeconds(61);
                }
                Check(thrown==5 && failures.Count==5 && failures.All(f=>f.Job==job43.Id) && failures.Select(f=>f.Attempt).SequenceEqual(new[]{1,2,3,4,5}) &&
                      failures.Take(4).All(f=>!f.Quarantined) && failures[4].Quarantined,"five-attempts-then-quarantine");
                Check(failing.AdvanceDue()==0 && Sql("SELECT attempts FROM native_construction_v231_quarantine WHERE job_id=$1",job43.Id) is 5 &&
                      Sql("SELECT state FROM native_construction_v231_jobs WHERE id=$1",job43.Id) is "building","quarantined-job-not-retried-stays-building");
            }
            Check(constructions.AdvanceDue()==0,"quarantine-holds-for-every-store");
            // Operator release: deleting the quarantine row lets the next pass complete the job.
            Sql("DELETE FROM native_construction_v231_quarantine WHERE job_id=$1",job43.Id);
            Check(constructions.AdvanceDue()==1 && Sql("SELECT level FROM buildings WHERE character_id=1 AND kind='43'") is 1,"released-job-completes-crystal-factory-43");
        }
        Sql("UPDATE buildings SET level=$1 WHERE character_id=1 AND kind='city_hall'",hallBefore);
        ConstructionStore.SpecialAdmission=null;
        crystal.GrantTestCrystal(1);crystal.GrantTestCrystal(1);
        Check(crystal.Crystal(1)==60000,"test-crystal-once");
        var food=Res("food");
        var trans=CC("ApiCrystalTransReq",new(){["Num"]=100});
        Check(trans.Any(f=>f.Name=="ApiCrystalTransAck") && Res("food")==food-300 && trans.Single(f=>f.Name=="ApiCrystalInfoNtf").Fields is var ci && N(ci["NeedTrans"])==100 &&
              N(ci["Max"])==8000 && N(ci["Speed"])==150 && ci.ContainsKey("SettleTm") && ci.ContainsKey("CanPeak") && ci.ContainsKey("EndTm"),"trans-100-costs-3-each-info-all-fields");
        time.Now=time.Now.AddSeconds(3600);
        var reap=CC("ApiCrystalReapReq",new(){["Ids"]=new[]{BuildingId(43)}});
        Check(reap.First().Name=="ApiCrystalReapAck" && N(M(M(A(reap[0].Fields["List"]).Single())["Res"])["Value"])==100 && crystal.Crystal(1)==60100,"reap-after-1h-100-crystal");
        Check(crystal.TechDurationMs(301,1)==3_600_000,"research-time-costtime-factor-1");
        using(var fast=new LocalEndgameStore(connection,crystalSettings with{Crystal=crystalSettings.Crystal with{TestDurationFactor=0.01}},Table,(a,c)=>0,cities,worldConfig.Placement){SeasonCore=null,Titles=null})
        using(var tiny=new LocalEndgameStore(connection,crystalSettings with{Crystal=crystalSettings.Crystal with{TestDurationFactor=0.0001}},Table,(a,c)=>0,cities,worldConfig.Placement){SeasonCore=null,Titles=null})
            Check(fast.TechDurationMs(301,1)==36_000 && tiny.TechDurationMs(301,1)==1000,"test-duration-factor-0.01-36s-min-1s");
        var tech=CC("ApiKVKTechniqueUpgradeReq",new(){["Id"]="301",["Seckill"]=false});
        var node=tech.Single(f=>f.Name=="ApiKVKTechniqueUpgradeAck").Fields;
        Check((string)node["Id"]! =="301" && N(node["Level"])==0 && N(node["TotalTime"])==3_600_000 && N(node["LeftTime"])==3_600_000 && crystal.Crystal(1)==55100 &&
              tech.First().Name=="ApiResourceNtf" && A(tech.First().Fields["Res"]).Any(x=>N(M(x)["Type"])==9 && N(M(x)["Value"])==55100),"research-301-started-5000-crystal");
        Check(Code(CC("ApiKVKTechniqueUpgradeReq",new(){["Id"]="401",["Seckill"]=false}),263)==417,"one-research-slot");
        Check(Code(CC("ApiKVKTechniqueEndReq",new(){["Id"]="301"}),270)==417,"end-before-due-refused");
        time.Now=time.Now.AddSeconds(3601);
        var end=CC("ApiKVKTechniqueEndReq",new(){["Id"]="301"});
        // 301 grants buff 7005 (no buffcount_BuffCount row): no BuffNtf while the group is empty.
        Check(end is [{Name:"ApiKVKTechniqueEndAck"} e1] && N(e1.Fields["Level"])==1 && N(e1.Fields["TotalTime"])==0 && crystal.CrystalBuffEntries(1).Length==0,
              "research-301-level-1-buff-7005-not-sent");
        Check(CC("ApiKVKTechniqueReq",new()) is [{Name:"ApiKVKTechniqueAck"} all] && A(all.Fields["List"]).Select(n=>N(M(n)["Level"])).SequenceEqual(new long[]{1}),"261-list");
        Check(Code(CC("ApiKVKTechniqueSeckillReq",new(){["Id"]="301"}),267)==8,"seckill-without-pricing-refused");
        var (oldItems,oldPricing)=(LocalSpeedupRuntime.Items,LocalSpeedupRuntime.Pricing);
        var pricing=new LocalSeckillPricing(Table("autobuy_Building"));
        LocalSpeedupRuntime.InstallForTest(oldItems,pricing);
        try
        {
            Check(Code(CC("ApiKVKTechniqueSeckillReq",new(){["Id"]="301"}),267)==4,"seckill-nothing-running");
            Sql("INSERT INTO resources(character_id,kind,amount) VALUES(1,'gems',1000000) ON CONFLICT(character_id,kind) DO UPDATE SET amount=GREATEST(resources.amount,1000000)");
            // Due research completes without 270 (client never asks): the slot is free again, 270 stays idempotent.
            var r302=CC("ApiKVKTechniqueUpgradeReq",new(){["Id"]="302",["Seckill"]=false}).Single(f=>f.Name=="ApiKVKTechniqueUpgradeAck").Fields;
            Check(N(r302["TotalTime"])==7_200_000 && crystal.Crystal(1)==50100,"research-302-needs-301-1-started");
            time.Now=time.Now.AddSeconds(7201);
            Check(CC("ApiKVKTechniqueReq",new()) is [{Name:"ApiKVKTechniqueAck"} lazy] && A(lazy.Fields["List"]).Select(n=>(N(M(n)["Type"]),N(M(n)["Level"]),N(M(n)["TotalTime"]))).SequenceEqual(new[]{(301L,1L,0L),(302L,1L,0L)}),
                "due-research-completes-without-270");
            Check(CC("ApiKVKTechniqueEndReq",new(){["Id"]="302"}) is [{Name:"ApiKVKTechniqueEndAck"} e2,{Name:"ApiBuffNtf"} b2] && N(e2.Fields["Level"])==1 &&
                  A(M(b2.Fields["Buff"])["Nodes"]).Select(n=>M(n)).SingleOrDefault() is { } n302 && N(n302["Type"])==1000 && Math.Abs(Convert.ToDouble(n302["Vf"])-0.05)<1e-9 &&
                  (string)n302["Key"]! =="kvktechnique.302","270-idempotent-buff-302-resource-production-active");
            using(var bdb=crystal.Open())Check(crystal.AllBuffEntries(bdb,null,1).Any(e=>e is {BuffType:1000,Source:"kvktechnique"}) && crystal.AllBuffEntries(bdb,null,2).All(e=>e.Source!="kvktechnique"),"local-buffs-source-kvktechnique");
            // 267: running research completed for gems (local-seckill-v1 price of the remaining seconds).
            Check(CC("ApiKVKTechniqueUpgradeReq",new(){["Id"]="301",["Seckill"]=false}).Any(f=>f.Name=="ApiKVKTechniqueUpgradeAck") && crystal.Crystal(1)==40100,"research-301-2-started-10000-crystal");
            time.Now=time.Now.AddSeconds(600);
            var gems0=Res("gems");var price267=pricing.Price(LocalSeckillPricing.TypeSpeedup,LocalSeckillPricing.SubTypeSpeedupCommon,10800-600);
            var sk=CC("ApiKVKTechniqueSeckillReq",new(){["Id"]="301"});
            Check(price267>0 && sk.Single(f=>f.Name=="ApiKVKTechniqueSeckillAck").Fields is var skn && N(skn["Level"])==2 && N(skn["TotalTime"])==0 && Res("gems")==gems0-price267 &&
                  A(sk.First(f=>f.Name=="ApiResourceNtf").Fields["Res"]).Any(x=>N(M(x)["Type"])==5 && N(M(x)["Value"])==gems0-price267) && sk.Any(f=>f.Name=="ApiBuffNtf"),
                "seckill-267-level-2-gems-"+price267);
            // 263 Seckill: start and complete at once (crystal + gems for CostTime).
            var gems1=Res("gems");var price263=pricing.Price(LocalSeckillPricing.TypeSpeedup,LocalSeckillPricing.SubTypeSpeedupCommon,3600);
            var inst=CC("ApiKVKTechniqueUpgradeReq",new(){["Id"]="401",["Seckill"]=true});
            Check(inst.Single(f=>f.Name=="ApiKVKTechniqueUpgradeAck").Fields is var inn && N(inn["Level"])==1 && N(inn["TotalTime"])==0 && crystal.Crystal(1)==25100 && Res("gems")==gems1-price263 &&
                  inst.Single(f=>f.Name=="ApiBuffNtf").Fields is var ib && A(M(ib["Buff"])["Nodes"]).Any(n=>N(M(n)["Type"])==3001 && Math.Abs(Convert.ToDouble(M(n)["Vf"])-0.01)<1e-9),
                "upgrade-seckill-401-level-1-infantry-attack-buff-gems-"+price263);
            Sql("UPDATE resources SET amount=0 WHERE character_id=1 AND kind='gems'");
            Check(Code(CC("ApiKVKTechniqueUpgradeReq",new(){["Id"]="302",["Seckill"]=true}),263)==111 && crystal.Crystal(1)==25100,"upgrade-seckill-without-gems-111-nothing-paid");
            Sql("UPDATE resources SET amount=$1 WHERE character_id=1 AND kind='gems'",gems1-price263);
            Check(CC("ApiKVKTechniqueReq",new()) is [{Name:"ApiKVKTechniqueAck"} fin] && A(fin.Fields["List"]).Select(n=>(N(M(n)["Type"]),N(M(n)["Level"]))).SequenceEqual(new[]{(301L,2L),(302L,1L),(401L,1L)}),"261-list-after-seckill");
        }
        finally{LocalSpeedupRuntime.InstallForTest(oldItems,oldPricing);}
        // ---- E2: crystal research cost buff, mine work cancel, crystal building upgrades, Heliamber mines (local-amber-v1), season end
        // Research cost buff 16006 (309 Skillful Operation I as fixture level 1 = 1%): 303 costs ceil(5000 x 0.99) = 4950.
        Sql("INSERT INTO local_crystal_tech(character_id,type,level) VALUES(1,309,1) ON CONFLICT(character_id,type) DO UPDATE SET level=1,start_ms=0,total_ms=0,paid=0");
        var c303=crystal.Crystal(1);
        Check(CC("ApiKVKTechniqueUpgradeReq",new(){["Id"]="303",["Seckill"]=false}).Any(f=>f.Name=="ApiKVKTechniqueUpgradeAck") && crystal.Crystal(1)==c303-4950,"research-303-cost-buff-16006-4950");
        Check(CC("ApiKVKTechniqueCancelProgReq",new(){["Id"]="303"}).Any(f=>f.Name=="ApiKVKTechniqueCancelProgAck") && crystal.Crystal(1)==c303,"research-cancel-refunds-paid-4950");
        Sql("DELETE FROM local_crystal_tech WHERE character_id=1 AND type IN (303,309)");
        // Mine work cancel refunds 50% of the resource cost (CRYSTAL_STOP_TRANSFORM_DESC): 101 queued -> 3 x 101 / 2 = 151 food back.
        var food101=Res("food");
        CC("ApiCrystalTransReq",new(){["Num"]=101});
        Check(Res("food")==food101-303 && CC("ApiCrystalCancelReq",new()).Any(f=>f.Name=="ApiCrystalInfoNtf") && Res("food")==food101-303+151 && crystal.FactoryInfo(1).NeedTrans==0,
            "mine-cancel-refunds-50-percent");
        // Crystal Mine 43 level 2: 500 crystal (Schema 0), no instant, paid from the season wallet, completion without wallet.
        Sql("UPDATE buildings SET level=25 WHERE character_id=1 AND kind='city_hall'");
        LocalLostLandResources.Wallet=crystal;
        using(var upgrades=new Rok.CityUpgradeV286.CityUpgradeStore(connection,recovered.CityUpgrades,(dbx,tx,a,c,j)=>{},time,speedups))
        {
            var mine=BuildingId(43);var c43=crystal.Crystal(1);
            // Instant is refused before any charge (unverified-upgrade-variant without seckill pricing, else unverified-special-upgrade).
            Check(upgrades.Begin(1,1,mine,true,false) is {Success:false,Reason:"unverified-upgrade-variant" or "unverified-special-upgrade"} && crystal.Crystal(1)==c43,"crystal-mine-upgrade-instant-refused");
            Sql("UPDATE local_crystal_wallet SET amount=100 WHERE character_id=1");
            Check(upgrades.Begin(1,1,BuildingId(44),false,false).Reason=="insufficient-upgrade-resources","crystal-tech-upgrade-without-crystal-refused");
            Sql("UPDATE local_crystal_wallet SET amount=$1 WHERE character_id=1",c43);
            // Cancel (local-speedup-v1 cancelBuilding) returns the configured share of the captured crystal too.
            if(LocalSpeedupPolicy.Current is {CancelBuilding:true} cancelPolicy)
            {
                var up44=upgrades.Begin(1,1,BuildingId(44),false,false);
                var cancel=upgrades.LocalCancelBuilding(1,1,BuildingId(44),Guid.NewGuid().ToString("N"));
                Check(up44.Success && cancel.Success && crystal.Crystal(1)==c43-500+500*cancelPolicy.CancelRefundPercent/100,
                    "crystal-upgrade-cancel-returns-"+cancelPolicy.CancelRefundPercent+"-percent-crystal ("+cancel.Reason+")");
                Sql("UPDATE local_crystal_wallet SET amount=$1 WHERE character_id=1",c43);
            }
            else Console.WriteLine("ENDGAME_CHECK_SKIPPED crystal-upgrade-cancel (cancelBuilding off in the checked rules)");
            var up=upgrades.Begin(1,1,mine,false,false);
            Check(up is {Success:true,Job:{ } j43} && crystal.Crystal(1)==c43-500 && j43.Duration>0 &&
                  JsonDocument.Parse(j43.Terms).RootElement.GetProperty("lostLandCost").GetProperty("crystal").GetInt64()==500,"crystal-mine-upgrade-2-costs-500-crystal");
            LocalLostLandResources.Wallet=null; // completion relies on the captured costs, not on the season wallet
            time.Now=time.Now.AddMilliseconds(up.Job!.Duration);
            Check(upgrades.AdvanceDue()==1 && Sql("SELECT level FROM buildings WHERE character_id=1 AND kind='43'") is 2,"crystal-mine-level-2-at-deadline");
            Check(upgrades.Begin(1,1,BuildingId(44),false,false).Reason=="unverified-building-upgrade","season-upgrade-refused-without-wallet");
        }
        // Heliamber (local-amber-v1): arena_pve mod, mines 47-49 admitted (50 not), test grant once, mine 47 built, 60/h into the season wallet, level 2 for 5000.
        using(var amber=new LocalEndgameStore(connection,crystalSettings with{Amber=new LocalAmberSettings(true,20000)},Table,(a,c)=>0,cities,worldConfig.Placement){Time=time,SeasonCore=null,Titles=null})
        {
            amber.Initialize();
            var aw=new LocalEndgameWire(protocol,amber);
            var amberInfo=M(A(Decode(protocol,aw.LostLandList(1)).Single().Fields["List"]).Single());
            var plain=M(A(Decode(protocol,cw.LostLandList(1)).Single().Fields["List"]).Single());
            Check(A(amberInfo["Mods"]).Select(M).ToArray() is [var mod] && (string)mod["K"]! =="arena_pve" && (!plain.ContainsKey("Mods") || A(plain["Mods"]).Length==0),
                "lostland-mod-arena-pve-only-with-amber");
            Check(amber.AmberActive(1) && amber.Admits(1,47) && amber.Admits(1,49) && !amber.Admits(1,50) && !crystal.AmberActive(1),"amber-admits-mines-47-49-not-50-without-card");
            amber.GrantTestAmber(1);amber.GrantTestAmber(1);
            long Amber(){using var d=amber.Open();return amber.Balance(d,null,1,LocalLostLandResources.Amber);}
            Check(Amber()==20000,"test-amber-once");
            LocalLostLandResources.Wallet=amber;ConstructionStore.SpecialAdmission=amber.Admits;
            string mine47;
            using(var constructions=new ConstructionStore(connection,recovered.Construction,power.ObserveConstruction,time))
            {
                Check(constructions.Begin(1,1,48,-20,-20,false,false).Reason=="building-prerequisite-unmet","heliamber-mine-48-needs-47-level-10");
                var j47=BeginSeason(constructions,47);
                time.Now=time.Now.AddMilliseconds(j47.Duration);
                Check(constructions.AdvanceDue()==1 && Sql("SELECT level FROM buildings WHERE character_id=1 AND kind='47'") is 1,"heliamber-mine-47-built");
                mine47=BuildingId(47);
            }
            var production=new LocalResourceProductionStore(connection,LocalResourceProductionRules.FromTables(Table,"local-resource-production-v2",false),time);
            Check(production.Snapshot(1,1).Single(v=>v.Building==mine47) is {Type:47,Terms:{ResourceType:18,PerHour:60,Capacity:600}},"heliamber-mine-terms-60-per-hour-600");
            time.Now=time.Now.AddHours(1);
            var reapA=production.Reap(1,1,[mine47]);
            Check(reapA.Items.Single().Harvested==60 && Amber()==20060 && reapA.Wallet["amber"]==20060,"heliamber-reap-60-into-season-wallet");
            using(var upgrades=new Rok.CityUpgradeV286.CityUpgradeStore(connection,recovered.CityUpgrades,(dbx,tx,a,c,j)=>{},time,speedups))
            {
                var up=upgrades.Begin(1,1,mine47,false,false);
                Check(up.Success && Amber()==15060,"heliamber-mine-upgrade-2-costs-5000 ("+up.Reason+")");
                time.Now=time.Now.AddMilliseconds(up.Job!.Duration);
                Check(upgrades.AdvanceDue()==1 && Sql("SELECT level FROM buildings WHERE character_id=1 AND kind='47'") is 2,"heliamber-mine-level-2");
            }
            Check(amber.Balances(1).Contains((LocalLostLandResources.Amber,15060L)),"resource-ntf-heliamber-type-18");

            // local-amber-card-v1: Heliamber Season Supply (IAPConfig_Template 25101501, tab 170) during the Heliamber season,
            // daily Heliamber into the season wallet, unlock of the Heliamber Mine (Extra) 50.
            var granter=new LocalRewardGranter(connection,_=>false,null,time);
            var shop=new LocalShopExtras(new LocalShopExtrasSettings("local-shop-extras-v1",[],null,[],5,null,new LocalAmberCardSettings(25101501,170)),
                Table("IAPConfig_Template"),Table("IAPConfig_IAPTabs"),Table("IAPConfig_IAPPrice"),()=>granter);
            var iapCatalog=new LocalFakePaymentCatalog(new LocalFakePaymentPolicy("voucher-check-direct",9999,false,[]),Table("IAPConfig_Template"),
                Table("IAPConfig_IAPTabs"),Table("IAPConfig_IAPPrice"),new HashSet<int>());
            Check(shop.Cards[25101501] is {ValidSeconds:4233600,Daily:[{Type:1,SubType:18,Value:8000}],Package:{TabId:170,Gem:1050,Limit:1}},"amber-card-49-days-8000-heliamber-1050-gems-limit-1");
            Dictionary<string,object?> Iap(){var l=new Dictionary<string,object?>{["List"]=Array.Empty<object?>()};shop.PatchIapList(l,1,iapCatalog);return l;}
            IReadOnlyDictionary<string,object?>? AmberTab()=>A(Iap()["List"]).Select(M).SingleOrDefault(t=>(int)t["Type"]! ==170);
            LocalShopExtras.AmberSeasonWindow=null;
            Check(AmberTab() is null && shop.BuyCard(1,1,25101501,"m50-off").Reason=="heliamber-season-not-running" && !shop.AmberMineUnlocked(1),
                "amber-card-not-sold-without-heliamber-season");
            LocalShopExtras.AmberSeasonWindow=amber.AmberSeasonWindow;amber.ExtraMineUnlocked=shop.AmberMineUnlocked;
            var cardEntry=AmberTab() is { } amberTab?M(A(amberTab["List"]).Single()):null;
            Check(cardEntry is not null && (int)cardEntry["PackageId"]! ==25101501 && (long)cardEntry["CardLastTime"]! ==4_233_600_000L && (long)cardEntry["CardExpireTime"]! ==0 &&
                  (long)cardEntry["EndTime"]! ==amber.Season()!.CloseMs &&
                  M(A(M(cardEntry["DailyLoots"])["Loots"]).Single()) is var dl && (int)dl["SubType"]! ==18 && (long)dl["Value"]! ==8000 && !amber.Admits(1,50),
                "amber-card-tab-170-during-season-mine-50-still-locked");
            var gemsBefore=Res("gems");
            var bought=shop.BuyCard(1,1,25101501,"m50-buy");
            Check(bought.Code==LocalRewardGranter.Ok && Res("gems")==gemsBefore+1050 && shop.AmberMineUnlocked(1) && amber.Admits(1,50) &&
                  Math.Abs((long)M(A(AmberTab()!["List"]).Single())["CardExpireTime"]! -(time.Now.ToUnixTimeMilliseconds()+4_233_600_000L))<10_000,"amber-card-bought-gems-49-days-unlocks-mine-50 ("+bought.Reason+")");
            Check(shop.BuyCard(1,1,25101501,"m50-again").Reason=="card-sold-out","amber-card-once-per-season");
            var dyIn=protocol.Frame("ApiDyConstNtf",new Dictionary<string,object?>{["Consts"]=new object[]{new Dictionary<string,object?>{["K"]="auto_explore_ab",["V"]=1L}}});
            var dyKeys=A(Decode(protocol,LocalEndgameWire.MergeExtraMineDyConst(protocol,dyIn,true)).Single().Fields["Consts"]).Select(M).Select(k=>(string)k["K"]!).ToArray();
            Check(dyKeys.SequenceEqual(["auto_explore_ab","can_build_green_crystal_ore"]) && LocalEndgameWire.MergeExtraMineDyConst(protocol,dyIn,false).SequenceEqual(dyIn) &&
                  A(Decode(protocol,LocalEndgameWire.MergeExtraMineDyConst(protocol,[],true)).Single().Fields["Consts"]).Length==1,"dyconst-can-build-green-crystal-ore-merged-into-one-frame");
            var amberBeforeClaim=Amber();
            var claim=shop.ClaimCard(1,1,25101501);
            Check(claim.Code==LocalRewardGranter.Ok && Amber()==amberBeforeClaim+8000 && Res("gems")==gemsBefore+1050 &&
                  Sql("SELECT count(*) FROM local_crystal_ops WHERE character_id=1 AND kind='shop-card' AND rule_revision='local-amber-v1'") is 1L,"amber-card-claim-8000-into-season-wallet ("+claim.Reason+")");
            Check(shop.ClaimCard(1,1,25101501).Reason=="card-claimed-today" && Amber()==amberBeforeClaim+8000,"amber-card-second-claim-same-day-refused");
            string mine50;
            using(var constructions=new ConstructionStore(connection,recovered.Construction,power.ObserveConstruction,time))
            {
                var beforeMine=Amber();
                var j50=BeginSeason(constructions,50);
                Check(Amber()==beforeMine-5000,"heliamber-mine-extra-costs-5000-heliamber");
                time.Now=time.Now.AddMilliseconds(j50.Duration);
                Check(constructions.AdvanceDue()==1 && Sql("SELECT level FROM buildings WHERE character_id=1 AND kind='50'") is 1,"heliamber-mine-extra-50-built");
                Check(constructions.Begin(1,1,50,-20,-20,false,false).Reason=="building-count-limit","heliamber-mine-extra-only-one");
                mine50=BuildingId(50);
            }
            Sql("UPDATE local_shop_cards SET expire_ms=0 WHERE character_id=1 AND package_id=25101501");
            Check(!shop.AmberMineUnlocked(1) && amber.Admits(1,50) && production.Snapshot(1,1).Single(v=>v.Building==mine50) is {Type:50,Terms:{ResourceType:18,PerHour:60,Capacity:600}},
                "built-mine-50-stays-admitted-after-card-expiry-60-per-hour");
            LocalShopExtras.AmberSeasonWindow=_=>null;
            Check(shop.ClaimCard(1,1,25101501).Reason=="heliamber-season-not-running" && AmberTab() is null,"amber-card-claim-refused-outside-heliamber-season");
            Check(LocalEndgameWire.IsSeasonAction(Req(protocol,"ApiGetIapCardDailyItemReq",new(){["PackageId"]=25101501})),"card-claim-runs-the-season-end-first");
            // local-amber-trials-v1: Daybreak Trials on the arena formula. Character 1 owns mine 47 level 2 and mine 50 level 1 here.
            var trialsCombat=LocalCombatRules.FromTables(Table,LocalCombatSettings.Load(configPath)??throw new InvalidDataException("combat must be enabled"));
            var trialsArenaRules=new LocalArenaRules(LocalArenaSettings.Load(configPath)??throw new InvalidDataException("arena must be enabled"),trialsCombat,Table);
            var trialsClock=time.Now; // the daily-reward and cooldown checks move the clock; later sections expect it unchanged
            using(var trialsArena=new LocalArenaStore(connection,trialsArenaRules,new LocalRewardGranter(connection,id=>Table("items_items").Any(r=>r["ID"].GetInt32()==id),speedups.Inventory,time)))
            {
                var trialsRules=LocalAmberTrialsRules.FromTables(Table,trialsCombat);
                var trials=new LocalAmberTrials(trialsRules,amber,trialsArena);
                var tw=new LocalAmberTrialsWire(protocol,trials){HomeUnits=()=>[(1,12345L),(3,10L)]};
                var stage1=trialsRules.Stage(1)!;
                Check(trialsRules.MaxStage==300 && stage1.Valor==93 && stage1.TroopLimit==3 && stage1.Enemies.Length==3 && stage1.Enemies.Select(e=>e.PosIdx).SequenceEqual([4,5,6]) &&
                      stage1.Enemies[0].Units.Single().Value==50000 && stage1.Enemies[0].HeroLevel==31 && trialsRules.Stage(300)!.Crucial && trialsRules.Stage(300)!.Enemies.Length==1 &&
                      stage1.Reward.Any(l=>l.Type==1 && l.SubType==18 && l.Value==1000) && stage1.DailyReward.Length==2 && trialsRules.MineValor[1]==200 && trialsRules.MineValor[2]==450 &&
                      trialsRules.BattleSeconds==180 && trialsRules.FailCooldownSeconds==10,"trials-tables-300-stages-enemies-rewards-valor");
                static bool Near(double a,double b)=>Math.Abs(a-b)<1e-9;
                // The decoder leaves empty repeated fields out (AtkTroops, Loots).
                object?[] Loots(object? lootList)=>lootList is null?[]:A(M(lootList).GetValueOrDefault("Loots"));
                Check(trialsRules.Band(2000) is {EnemyFactor:>50} b1 && Near(b1.OwnFactor,0.01) && trialsRules.Band(-100) is var b2 && Near(b2.EnemyFactor,0.9) && Near(b2.OwnFactor,1.25) &&
                      trialsRules.Band(0) is var b3 && Near(b3.EnemyFactor,1) && Near(b3.OwnFactor,1) && trialsRules.Band(-20000) is var b4 && Near(b4.EnemyFactor,0.6) && Near(b4.OwnFactor,1.8) &&
                      trialsRules.Band(100000) is var b5 && Near(b5.EnemyFactor,1) && Near(b5.OwnFactor,1),"trials-valor-gap-bands");
                Check(trials.Valor(1)==650,"trials-valor-650-from-mine-47-l2-and-mine-50-l1");
                var info0=Decode(protocol,tw.InfoNtf(1)).Single();
                Check(info0.Name=="ApiArenaPveInfoNtf" && N(info0.Fields["CurStage"]) ==0 && info0.Fields["CanDailyReward"] is false && N(info0.Fields["WithDrawBuildLevel"]) ==1 && N(info0.Fields["EquipValue"]) ==650,
                    "trials-info-ntf-stage-0-no-daily-mine-50-valor-650");
                // The equipment preset owns few commanders: the lineup takes up to three of them (one troop per commander).
                var heroIds=LocalArenaStore.OwnedHeroes(db,null,1).Keys.OrderBy(x=>x).Take(3).ToList();var n=heroIds.Count;
                Check(n>=1,"trials-fixture-commanders ("+n+")");
                // T1 infantry from the home army; the stage mirrors the lineup, Valor 650 against 93 (band -500..-1) wins.
                object[] Lineup(long count)=>heroIds.Select((h,i)=>(object)Troop(i+1,h,1,count)).ToArray();
                Dictionary<string,object?> Troop(int pos,int hero,int unit,long count)=>new()
                {
                    ["Troop"]=new Dictionary<string,object?>{["Heros"]=new object[]{new Dictionary<string,object?>{["HeroId"]=hero,["Label"]=1,["Level"]=1,["Awaked"]=false,["FormationId"]=0}},
                        ["Units"]=new object[]{new Dictionary<string,object?>{["UnitId"]=unit,["Count"]=count}},["Id"]=-1},["PosIdx"]=pos
                };
                List<Decoded> Wire(string api,Dictionary<string,object?> fields){var r=tw.Handle(Req(protocol,api,fields),1,1);return Decode(protocol,r.Head.Concat(r.Tail).ToArray());}
                var troopAck=Wire("ApiArenaPveGetTroopReq",new(){["StageId"]=1}).Single(x=>x.Name=="ApiArenaPveGetTroopAck");
                var def0=A(troopAck.Fields["DefTroops"]).Select(M).ToArray();
                Check(A(troopAck.Fields.GetValueOrDefault("AtkTroops")).Length==0 && A(troopAck.Fields["Units"]).Select(M).Select(u=>(N(u["UnitId"]),N(u["Count"]))).SequenceEqual([(1L,12345L),(3L,10L)]) &&
                      def0.Length==3 && def0.Select(t=>N(t["PosIdx"])).SequenceEqual([4,5,6]) && N(def0[0]["Power"]) ==93 && N(M(A(M(def0[0]["Troop"])["Units"]).Single())["Count"]) ==50000 &&
                      N(M(A(M(def0[0]["Troop"])["Heros"]).Single())["Level"]) ==31,"trials-get-troop-units-and-stage-1-enemies");
                Check(Code(Wire("ApiArenaPveSetTroopReq",new(){["Troops"]=new object[]{Troop(4,heroIds[0],1,1000)}}),9331)==LocalArenaStore.PosIdxErr &&
                      Code(Wire("ApiArenaPveSetTroopReq",new(){["Troops"]=Enumerable.Range(1,4).Select(i=>(object)Troop(i,heroIds[0],1,10)).ToArray()}),9331)==LocalArenaStore.TroopNumErr,
                    "trials-set-troop-refuses-enemy-side-and-four-troops");
                Check(Code(Wire("ApiArenaPveSetTroopReq",new(){["Troops"]=new object[]{Troop(1,heroIds[0],1,12346)}}),9331)==LocalArenaStore.TroopUnitErr,"trials-set-troop-refuses-more-than-the-home-army");
                Check(Code(Wire("ApiArenaPveSetTroopReq",new(){["Troops"]=Lineup(4000)}),9331)==1 &&
                      A(Wire("ApiArenaPveGetTroopReq",new(){["StageId"]=1}).Single(x=>x.Name=="ApiArenaPveGetTroopAck").Fields.GetValueOrDefault("AtkTroops")).Length==n,"trials-set-troop-saved-lineup");
                Check(Code(Wire("ApiArenaPveFightReq",new(){["StageId"]=2,["SkipReport"]=true}),9325)==LocalAmberTrials.BadParam,"trials-fight-only-the-next-stage");
                var amberBeforeFight=Amber();
                var fight=Wire("ApiArenaPveFightReq",new(){["StageId"]=1,["SkipReport"]=true});
                var fightAck=fight.Single(x=>x.Name=="ApiArenaPveFightAck");
                Check(fightAck.Fields["Win"] is true && A(fightAck.Fields["AtkResults"]).Length==n && A(fightAck.Fields["DefResults"]).Length==n &&
                      (string)M(fightAck.Fields["FightId"])["FightId"]! =="DUMMY" && Loots(fightAck.Fields.GetValueOrDefault("FirstLoots")).Length==stage1.Reward.Length &&
                      Loots(fightAck.Fields.GetValueOrDefault("Loots")).Length==0 && N(M(A(fightAck.Fields["DefResults"]).First())["Total"])==4000,
                    "trials-fast-fight-stage-1-won-with-first-loots (win="+fightAck.Fields["Win"]+", troops="+n+", defHurt="+A(fightAck.Fields["DefResults"]).Select(M).Sum(r=>N(r["Hurt"]))+", atkHurt="+A(fightAck.Fields["AtkResults"]).Select(M).Sum(r=>N(r["Hurt"]))+")");
                var info1=fight.Single(x=>x.Name=="ApiArenaPveInfoNtf");
                Check(N(info1.Fields["CurStage"]) ==1 && info1.Fields["CanDailyReward"] is true && Amber()==amberBeforeFight+1000 &&
                      fight.Any(x=>x.Name=="ApiResourceNtf" && A(x.Fields["Res"]).Select(M).Any(r=>N(r["Type"]) ==18 && N(r["Value"]) ==Amber())) &&
                      Sql("SELECT count(*) FROM local_reward_ledger WHERE character_id=1 AND source='amber-trials-fight'") is 1L,"trials-win-passes-stage-1-books-reward-heliamber-to-wallet");
                Check(Code(Wire("ApiArenaPveFightReq",new(){["StageId"]=1,["SkipReport"]=true}),9325)==LocalAmberTrials.BadParam,"trials-passed-stage-not-fought-again");
                var dailyPreview=Wire("ApiArenaPveNextDailyRewardLootsReq",new()).Single(x=>x.Name=="ApiArenaPveNextDailyRewardLootsAck");
                Check(Loots(dailyPreview.Fields.GetValueOrDefault("Loots")).Length==2,"trials-daily-preview-of-stage-1");
                var daily=Wire("ApiGetArenaPveDailyRewardReq",new());
                var dailyAck=daily.Single(x=>x.Name=="ApiGetArenaPveDailyRewardAck");
                Check(Loots(dailyAck.Fields.GetValueOrDefault("Loots")).Length==2 && daily.Single(x=>x.Name=="ApiArenaPveInfoNtf").Fields["CanDailyReward"] is false &&
                      Sql("SELECT count(*) FROM local_reward_ledger WHERE character_id=1 AND source='amber-trials-daily'") is 1L,"trials-daily-reward-claimed-once");
                Check(Code(Wire("ApiGetArenaPveDailyRewardReq",new()),9327)==LocalAmberTrials.CantDailyReward,"trials-daily-reward-second-claim-13501");
                time.Now=time.Now.AddDays(1);
                Check(Decode(protocol,tw.InfoNtf(1)).Single().Fields["CanDailyReward"] is true && Wire("ApiGetArenaPveDailyRewardReq",new()).Any(x=>x.Name=="ApiGetArenaPveDailyRewardAck"),"trials-daily-reward-next-utc-day");
                // A weak lineup against stage 2 loses: fail cooldown (Gap_Time 10 s), then the stage is fightable again.
                var lose=Wire("ApiArenaPveFightReq",new(){["StageId"]=2,["Troops"]=new object[]{Troop(1,heroIds[0],1,10)}});
                Check(lose.Single(x=>x.Name=="ApiArenaPveFightAck").Fields["Win"] is false && N(lose.Single(x=>x.Name=="ApiArenaPveInfoNtf").Fields["CurStage"])==1 &&
                      Code(Wire("ApiArenaPveFightReq",new(){["StageId"]=2,["SkipReport"]=true}),9325)==LocalAmberTrials.FailCd,"trials-loss-keeps-stage-and-starts-fail-cooldown-13502");
                time.Now=time.Now.AddSeconds(11);
                Check(Wire("ApiArenaPveFightReq",new(){["StageId"]=2,["SkipReport"]=true}).Any(x=>x.Name=="ApiArenaPveFightAck"),"trials-fight-allowed-after-cooldown");
                Sql("UPDATE local_amber_trials SET passed_stage=300,fail_until_ms=0 WHERE character_id=1");
                Check(Code(Wire("ApiArenaPveFightReq",new(){["StageId"]=300,["SkipReport"]=true}),9325)==LocalAmberTrials.BadParam,"trials-cleared-last-stage-not-fought-again");
                Sql("UPDATE local_amber_trials SET passed_stage=1 WHERE character_id=1");
                var infoReply=Wire("ApiGetArenaPveInfoReq",new());
                Check(Code(infoReply,9329)==1 && infoReply.Any(x=>x.Name=="ApiArenaPveInfoNtf"),"trials-info-request-answers-ntf-then-ok");
            }
            time.Now=trialsClock;
            LocalShopExtras.AmberSeasonWindow=null;amber.ExtraMineUnlocked=null;granter.Dispose();
            LocalLostLandResources.Wallet=null;ConstructionStore.SpecialAdmission=null;
        }
        Sql("UPDATE buildings SET level=$1 WHERE character_id=1 AND kind='city_hall'",hallBefore);
        // A later season: crystal, mine work and the Crystal Mine (level 2 with its construction/upgrade history) of an earlier season
        // (stamp of that season) are removed at the first login of the new one (CRYSTAL_FACTORY_NOTICE); the research center stays.
        // Own rule: a mine whose jobs carry help/item/gem effects stays (those ledgers replay against its jobs) - here a help
        // notification on its level-2 upgrade; without it the next season end removes the mine.
        CC("ApiCrystalTransReq",new(){["Num"]=10});
        var oldMine=BuildingId(43);
        const string StaleStamp="INSERT INTO local_lostland_season(character_id,season_open_ms,updated_ms) VALUES(1,1,0) ON CONFLICT(character_id) DO UPDATE SET season_open_ms=1";
        Sql("INSERT INTO native_city_upgrade_v286_outbox(job_id,character_id,kind,payload,created_ms) SELECT id,1,'help:'||md5('season-end-check'),'{}'::jsonb,0 FROM native_city_upgrade_v286_jobs WHERE character_id=1 AND building_id=$1 ORDER BY id LIMIT 1",oldMine);
        Sql(StaleStamp);
        Check(crystal.Crystal(1)>0 && crystal.SeasonEnd(1) && crystal.Crystal(1)==0 && Sql("SELECT count(*) FROM local_crystal_factory WHERE character_id=1") is 0L &&
              Sql("SELECT season_open_ms FROM local_lostland_season WHERE character_id=1") is long seen && seen==crystal.Season()!.OpenMs && !crystal.SeasonEnd(1),
            "later-season-removes-earlier-season-crystal-once");
        Check(Sql("SELECT count(*) FROM buildings WHERE character_id=1 AND kind='43'") is 1L &&
              Sql("SELECT detail->'KeptMines'->0->>'Building' FROM local_crystal_ops WHERE character_id=1 AND kind='season-end' ORDER BY id DESC LIMIT 1") is string keptMine && keptMine==oldMine,
            "season-end-keeps-ledger-bound-crystal-mine");
        Sql("DELETE FROM native_city_upgrade_v286_outbox WHERE character_id=1 AND kind='help:'||md5('season-end-check')");
        Sql(StaleStamp);
        Check(crystal.SeasonEnd(1) && Sql("SELECT count(*) FROM buildings WHERE character_id=1 AND kind='43'") is 0L &&
              Sql("SELECT count(*) FROM native_construction_v231_jobs WHERE character_id=1 AND building_id=$1",oldMine) is 0L &&
              Sql("SELECT count(*) FROM native_city_upgrade_v286_jobs WHERE character_id=1 AND building_id=$1",oldMine) is 0L &&
              Sql("SELECT detail->'RemovedMines'->0->'buildings'->>'level' FROM local_crystal_ops WHERE character_id=1 AND kind='season-end' ORDER BY id DESC LIMIT 1") is "2" &&
              Sql("SELECT count(*) FROM buildings WHERE character_id=1 AND kind='44'") is 1L,
            "later-season-removes-crystal-mine-with-history-keeps-research-center");
        // A session that still saw the earlier season: the first season action of the new one runs the season end (SeasonChange,
        // once per season state), so the mine built afterwards survives the next login; it is built anew from level 1.
        Sql(StaleStamp);
        var session=new LocalEndgameWire(protocol,crystal);
        session.SeasonChange(1);
        Check(Sql("SELECT season_open_ms FROM local_lostland_season WHERE character_id=1") is long fresh && fresh==crystal.Season()!.OpenMs && !session.SeasonChange(1),
            "season-action-after-season-change-refreshes-stamp-once");
        Sql("UPDATE buildings SET level=25 WHERE character_id=1 AND kind='city_hall'");
        ConstructionStore.SpecialAdmission=crystal.Admits;
        using(var constructions=new ConstructionStore(connection,recovered.Construction,power.ObserveConstruction,time))
        {
            var again=BeginSeason(constructions,43);
            time.Now=time.Now.AddMilliseconds(again.Duration);
            Check(constructions.AdvanceDue()==1 && Sql("SELECT level FROM buildings WHERE character_id=1 AND kind='43'") is 1,"crystal-mine-built-anew-next-season");
        }
        ConstructionStore.SpecialAdmission=null;
        Sql("UPDATE buildings SET level=$1 WHERE character_id=1 AND kind='city_hall'",hallBefore);
        Check(!crystal.SeasonEnd(1) && Sql("SELECT count(*) FROM buildings WHERE character_id=1 AND kind='43'") is 1L,"mine-of-the-running-season-survives-login");
        Sql("UPDATE local_crystal_wallet SET amount=500 WHERE character_id=1");
        // Season end before the login replies: unused crystal, the queued mine work and the Crystal Mine are removed once
        // (CRYSTAL_TRANSFORM_DESC, CRYSTAL_FACTORY_NOTICE); outside an active season every crystal login sends both balances as 0.
        CC("ApiCrystalTransReq",new(){["Num"]=10});
        using(var ended=new LocalEndgameStore(connection,crystalSettings with{Kvk=crystalSettings.Kvk with{Schedule="anchor",PrepareHours=0,OpenHours=1,RepeatHours=0}},
              Table,(a,c)=>0,cities,worldConfig.Placement){Time=new ManualTime{Now=time.Now.AddDays(1000)},SeasonCore=null,Titles=null})
        {
            var ew=new LocalEndgameWire(protocol,ended);
            var crystalBefore=crystal.Crystal(1);
            var removedAtLogin=ew.SeasonChange(1);
            var login=Decode(protocol,ew.CrystalLogin(1));
            Check(ended.Season() is {Running:false} && crystalBefore>0 && removedAtLogin && ended.Crystal(1)==0 &&
                  Sql("SELECT count(*) FROM local_crystal_factory WHERE character_id=1") is 0L && Sql("SELECT count(*) FROM buildings WHERE character_id=1 AND kind='43'") is 0L &&
                  login is [{Name:"ApiResourceNtf"} zero] && A(zero.Fields["Res"]).Select(M).All(r=>N(r["Value"])==0) &&
                  Decode(protocol,ew.CrystalLogin(1)) is [{Name:"ApiResourceNtf"}] && !ew.SeasonChange(1) && !ended.SeasonEnd(1),
                "season-end-before-login-removes-crystal-work-and-mine-once-then-zero-balances");
        }
        // ---- F: local-kvk-combat-v1
        var heroCodec=NativeHeroDocumentCodec.FromRecoveredSchema(input,heroCatalog,retained);
        KvkCombat(connection,configPath,settings,Table,recovered,speedups,power,heroCodec,protocol,world,worldConfig,cities,db,Sql);
        // ---- G: local-kvk-season-v1 and local-kingdom-titles-v1 (LocalKvkSeasonComponentChecks.cs)
        KvkSeason(connection,configPath,settings,Table,recovered,speedups,power,heroCodec,protocol,world,worldConfig,cities,db,Sql);
        Console.WriteLine("ENDGAME_CHECKS_PASSED "+_passed);
    }
}
