using System.Collections;
using System.Text.Json;
using Npgsql;
using Rok.Persistence;
using Rok.PowerV131;
using Rok.ProtocolInputs;

// Real-database component checks for local-alliance-territory-v1 (+ alliance research completion and alliance quit)
// on an owned disposable rok_dgwt_* multiplayer fixture clone (scripts/Test-LocalAllianceTerritory.ps1). Character 1 (A)
// leads the seeded test alliance, character 2 (B) is a member; both use their own wires. Every answer is decoded and
// checked for the schema-required fields. No client, no socket, manual clock.
public static class LocalAllianceTerritoryChecks
{
    private const string ProtectedParent="rok_dgwt_7ef75904134f4c14a5c74f689ded7ef3";
    private const long P1=1_000_001,P2=1_000_002;
    private static int _passed;
    private static void Check(bool ok,string name)
    {
        if(!ok)throw new InvalidOperationException("TERRITORY_CHECK_FAILED "+name);
        _passed++;Console.WriteLine("TERRITORY_CHECK_OK "+name);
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
        var pvpSettings=LocalPvpSettings.Load(configPath)??throw new InvalidDataException("pvp must be enabled");
        var combatSettings=LocalCombatSettings.Load(configPath)??throw new InvalidDataException("combat must be enabled");
        var marchSettings=LocalMarchSettings.Load(configPath)??throw new InvalidDataException("marches must be enabled");
        var schemaPath=Environment.GetEnvironmentVariable("ROK_PROTOCOL_SCHEMA_PATH")!;
        var input=VerifiedNativeProtocolInput.Load(schemaPath,Environment.GetEnvironmentVariable("ROK_PROTOCOL_RECOVERY_OBSERVATION")!,
            Environment.GetEnvironmentVariable("ROK_RETAINED_CLIENT_ROOT")!);
        var protocol=new VersionedProtocolAdapter(input);
        var required=new LocalAllianceComponentChecks.RequiredFields(schemaPath);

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
        using var cities=new Rok.CityUpgradeV286.CityUpgradeStore(connection,recovered.CityUpgrades,(db,tx,a,c,j)=>{},speedups:speedups);
        using var world=new WorldMapService(worldConfig with{ConsumeItems=true,LegacyPrototypeObjects=false},connection,protocol,new NativeWorldClock(),(a,c)=>c*1000,cities,backgroundPump:false);
        world.Initialize();
        var mailRules=LocalMailRules.Load(configPath)??throw new InvalidDataException("mail section required");
        using var mail=new LocalMailStore(connection,mailRules,LocalMailCatalogue.Load(Environment.GetEnvironmentVariable("ROK_CONSTRUCTION_CATALOG")!),protocol.Encode,speedups.Inventory);
        var marchRules=LocalMarchRules.FromTables(Table,marchSettings);
        var combat=LocalCombatRules.FromTables(Table,combatSettings);
        using var rewards=new LocalRewardGranter(connection,combat.Items.Contains,speedups.Inventory,time);
        using var db=new NpgsqlConnection(connection);db.Open();
        object? Sql(string sql,params object[] args)=>WorldObjectRegistry.Scalar(db,null,sql,args);
        long Long(string sql,params object[] args)=>Convert.ToInt64(Sql(sql,args));

        // ---- A: configuration and request routing (client Lua: AllianceBuildHandler 50-57, MapUIAllianceBuildHandler 27, FlagConstructMainPage 12/20)
        var allianceSettings=LocalGameRules.Current.Alliance??throw new InvalidDataException("alliance section required");
        Check(allianceSettings.Territory is {Revision:"local-alliance-territory-v1"} && allianceSettings.Ext is {Warehouse:true,Technique:true},"config-enables-territory-with-warehouse-and-technique");
        // Explicit test aid: research duration factor (the build speed stays original, the manual clock jumps).
        var settings=allianceSettings with{Ext=allianceSettings.Ext! with{TechniqueDurationFactor=0.5}};
        var allianceRules=LocalAllianceRules.FromTables(n=>Table(n),settings);
        var t=allianceRules.Territory!;
        Check(t.Config(2,1) is {Work:1296000,Fund:1000000,Players:20,Power:500000,PreBuilding:0} && t.Config(1,1) is {Work:86400,Fund:50000,PreBuilding:1} &&
              t.BaseFlagLimit==20 && t.FlagRemoveSeconds==300,"original-mapbuilding-alliancelevel-gdconst-values");
        Check(Math.Abs(t.Config(2,1)!.WorkPerSecond(500000)-25)<1e-9 && Math.Abs(t.Config(2,1)!.WorkPerSecond(2000000)-120)<1e-9 && t.Config(2,1)!.WorkPerSecond(9_000_000)==120,
            "speed-curve-x1-x3");
        using var alliances=new LocalAllianceStore(connection,allianceRules,time);
        var pvpRules=LocalPvpRules.FromTables(Table,pvpSettings with{RequireCastleBuilding=false,CapacityWithoutCastle=25000,TestRaidEnabled=false},combat);
        using var service=new LocalMarchService(connection,marchRules,world,protocol,mail,time,new Random(17));
        service.Initialize();service.EnableCombat(combat,rewards,hospital,commanders,mail);service.EnablePvp(pvpRules,mail);
        service.EnableTerritory(alliances);service.EnableTerritory(alliances);
        Check(true,"territory-schema-idempotent");
        var marchWire=new LocalMarchWire(service);var pvpWire=new LocalPvpWire(service);
        var wires=new Dictionary<long,LocalAllianceWire>{[1]=new(protocol,alliances),[2]=new(protocol,alliances)};
        foreach(var api in new[]{"ApiMapBuildCheckReq","ApiBuildAllianceBuildingReq","ApiAllianceBuildingListReq","ApiTerritoryFlagListReq","ApiAsMineListReq",
            "ApiStrongholdListReq","ApiRemoveAllianceBuildingReq","ApiCancelRemoveAllianceBuildingReq","ApiAllianceBuildingDetailReq","ApiTerritoryOutlineListReq","ApiWorldAsBuildingListReq"})
            Check(wires[1].Handles(api),"routed-"+api+"-"+protocol.ApiId(api));
        Check(LocalPvpWire.Handles(protocol.ApiId("ApiMapReinforceRemUnitReq")),"routed-ApiMapReinforceRemUnitReq-4560-pvp");

        // Clean slate on the owned clone: previous alliances end, explicit test troops and balances (restored at the end).
        var saved=new List<(long C,string K,long A)>();
        using(var c=new NpgsqlCommand("SELECT character_id,kind,amount FROM resources WHERE character_id IN (1,2)",db))using(var r=c.ExecuteReader())while(r.Read())saved.Add((r.GetInt64(0),r.GetString(1),r.GetInt64(2)));
        var savedTroops=new Dictionary<long,long>{[1]=Long("SELECT unit_count FROM armies WHERE character_id=1 AND unit_id=1"),[2]=Long("SELECT unit_count FROM armies WHERE character_id=2 AND unit_id=1")};
        foreach(var row in new[]{"DELETE FROM local_alliance_invites","DELETE FROM local_alliance_applications","DELETE FROM local_alliance_members"})Sql(row);
        Sql("UPDATE local_alliances SET disbanded_ms=$1 WHERE disbanded_ms IS NULL",time.Ms);
        Sql("UPDATE armies SET unit_count=greatest(unit_count,5000) WHERE character_id IN (1,2) AND unit_id=1");
        foreach(var kind in new[]{"food","wood","stone","gold"})Sql("UPDATE resources SET amount=greatest(amount,10000000) WHERE character_id IN (1,2) AND kind=$1",kind);
        void Home(long c){for(var i=0;i<12 && service.Active(c).Count>0;i++){time.Set(service.Active(c).Max(m=>m.LegEndMs)+1);service.Advance();}}
        Home(1);Home(2);
        var cursor=new Dictionary<long,long>{[1]=alliances.EventWatermark(1),[2]=alliances.EventWatermark(2)};
        LocalAllianceOnline.Enter(1);LocalAllianceOnline.Enter(2);
        try
        {
        List<Decoded> Answer(byte[]? bytes,string context)
        {
            var frames=new List<Decoded>();bytes??=[];
            for(var at=0;at<bytes.Length;)
            {
                if(!protocol.TryDecodeFrame(bytes.AsSpan(at),out var f,out var n) || f is null || n<=0)throw new InvalidDataException("Undecodable frame "+context);
                try{required.Verify(protocol,f);}catch(InvalidDataException e){throw new InvalidOperationException("TERRITORY_CHECK_FAILED required-fields "+context+": "+e.Message);}
                frames.Add(new(f.ApiName??"",f.Fields??new Dictionary<string,object?>()));at+=n;
            }
            return frames;
        }
        VersionedProtocolAdapter.GatewayFrame Req(string api,Dictionary<string,object?>? fields=null)
        {
            var bytes=protocol.Frame(api,fields??new Dictionary<string,object?>());
            if(!protocol.TryDecodeFrame(bytes,out var frame,out _) || frame is null)throw new InvalidDataException("Request did not round-trip "+api);
            return frame with{Fields=frame.Fields??new Dictionary<string,object?>()};
        }
        List<Decoded> Call(long c,string api,Dictionary<string,object?>? f=null)=>Answer(wires[c].Reply(Req(api,f),(c,c),null),api+"-c"+c);
        List<Decoded> Push(long c){var d=wires[c].Deliver(c,cursor[c]);cursor[c]=d.Cursor;return Answer(d.Bytes,"push-c"+c);}
        int Code(List<Decoded> frames)=>frames.Last(f=>f.Name=="ApiCommAck").Fields["Code"] is int code?code:-1;
        List<Decoded> March(long c,string api,Dictionary<string,object?> f)=>Answer(marchWire.Handle(Req(api,f),c,c,service.Rules.Settings.LegacyTargetId).Bytes,api+"-c"+c);
        List<Decoded> Pvp(long c,string api,Dictionary<string,object?> f)=>Answer(pvpWire.Handle(Req(api,f),c,c).Bytes,api+"-c"+c);
        static Dictionary<string,object?> Pt(double x,double y)=>new(){["X"]=(float)x,["Y"]=(float)y};
        static object?[] A(object? v)=>v is IEnumerable e and not string?e.Cast<object?>().ToArray():[];
        static IReadOnlyDictionary<string,object?> D(object? v)=>(IReadOnlyDictionary<string,object?>)v!;
        (int Hero,int Level) BestHero(long c)
        {
            var best=(0,0);
            foreach(var table in new[]{"native_hero_state","local_commander_heroes"})
            {
                if(Sql("SELECT to_regclass($1) IS NOT NULL",table) is not true)continue;
                using var cmd=new NpgsqlCommand($"SELECT hero_id,coalesce((message->>'Level')::int,1) FROM {table} WHERE character_id=$1",db);cmd.Parameters.AddWithValue(c);
                using var r=cmd.ExecuteReader();while(r.Read())if(r.GetInt32(1)>best.Item2)best=(r.GetInt32(0),r.GetInt32(1));
            }
            return best;
        }
        Dictionary<string,object?> Troops(long c,long target,long count)
        {
            var (hero,level)=BestHero(c);
            count=Math.Min(count,marchRules.Capacity(level)); // leadership of the commander (local-marches-v1)
            return new(){["Heros"]=new object[]{new Dictionary<string,object?>{["HeroId"]=hero,["Label"]=1,["Level"]=level}},
                ["Units"]=new object[]{new Dictionary<string,object?>{["UnitId"]=1,["Count"]=count}},["Dst"]=Pt(0,0),["TargetId"]=target};
        }
        long Fund(long alliance)=>alliances.Warehouse(alliance).Resources.Single(r=>r.Type==6).Value;

        // ---- B: before the seed: empty territory answers (no alliance)
        var empty=Call(1,"ApiAllianceBuildingListReq");
        Check(empty.Single().Name=="ApiAllianceBuildingListAck" && A(empty[0].Fields.GetValueOrDefault("BuildingList")).Length==0,"1126-without-alliance-empty");
        Check(Call(1,"ApiTerritoryFlagListReq").Single().Name=="ApiTerritoryFlagListAck" && Call(2,"ApiAsMineListReq").Single().Name=="ApiAsMineListAck" &&
              Call(2,"ApiStrongholdListReq").Single().Name=="ApiStrongholdListAck","1128-1231-1130-answered");

        // ---- C: explicit test seed (ROK_ALLIANCE_TERRITORY_SEED)
        var seed=LocalAllianceStore.ParseSeed("{\"key\":\"territory-check-"+time.Ms+"\",\"owner\":1,\"members\":[2],\"name\":\"Terr Check\",\"abbr\":\"TRC\",\"fund\":3000000,"+
            "\"extraMembers\":18,\"extraPower\":2000000,\"fullTechniques\":[101]}");
        Check(alliances.ApplySeed(seed).StartsWith("seed applied",StringComparison.Ordinal) && alliances.ApplySeed(seed).StartsWith("seed already applied",StringComparison.Ordinal),"seed-applied-once");
        var alliance=alliances.AllianceOf(1);
        Check(alliance>0 && alliances.AllianceOf(2)==alliance && alliances.Member(1) is {Grade:6} && alliances.Member(2) is {Grade:1},"seed-owner-a-member-b");
        Check(Fund(alliance)>=3_000_000 && (bool)Sql("SELECT NOT earned_reward AND purpose='explicit-territory-test-fixture' FROM local_alliance_test_seed WHERE alliance_id=$1",alliance)!,
            "seed-fund-and-marked-test-allocation");
        var detail=Call(2,"ApiAsDetailInfoReq").Single();
        Check(Convert.ToInt32(detail.Fields["MemberCnt"])==20 && Convert.ToInt64(detail.Fields["Power"])>=500000 && Convert.ToInt64(detail.Fields["TerritoryCnt"])==0,
            "detail-shows-boosted-members-and-power (CanBuild member_num/power)");
        Push(1);Push(2);

        // ---- D: fortress placement
        var castle1=world.EnsureCastle(1);var castle2=world.EnsureCastle(2);
        (double X,double Y)? Free(int type,int num,double fromX,double fromY,long actor)
        {
            for(var ring=6;ring<60;ring++)
                for(var k=0;k<16;k++)
                {
                    var angle=k*Math.PI/8;var x=fromX+Math.Cos(angle)*ring*24;var y=fromY+Math.Sin(angle)*ring*24;
                    if(!WorldGrid.Inside(x,y))continue;
                    if(alliances.CheckBuild(actor,actor,type,num,x,y).Code==1)return(x,y);
                }
            return null;
        }
        var fortressPos=Free(2,1,castle1.X,castle1.Y,1);
        Check(fortressPos is not null,"free-fortress-spot-found "+fortressPos);
        var (fx,fy)=fortressPos!.Value;
        Check(Code(Call(2,"ApiMapBuildCheckReq",new(){["Type"]=2,["No"]=1,["Pos"]=Pt(fx,fy)}))==LocalAllianceCodes.NoPermission,"b-r1-check-fortress-no-permission-1005");
        Check(Code(Call(1,"ApiMapBuildCheckReq",new(){["Type"]=1,["No"]=1,["Pos"]=Pt(fx+200,fy)}))==LocalAllianceTerritoryRules.CodePreFortress,"flag-before-fortress-265");
        Check(Code(Call(1,"ApiMapBuildCheckReq",new(){["Type"]=2,["No"]=1,["Pos"]=Pt(fx,fy)}))==1 && Fund(alliance)>=3_000_000,"a-check-fortress-ok-without-booking");
        var built=Call(1,"ApiBuildAllianceBuildingReq",new(){["Type"]=2,["No"]=1,["Pos"]=Pt(fx,fy)});
        Check(built.Single().Name=="ApiBuildAllianceBuildingAck","a-builds-fortress-1120-ack");
        var fortress=(long)built[0].Fields["CharId"]!;
        var fb=alliances.Building(fortress)!;
        Check(fb is {State:"building",Type:2,Num:1} && Fund(alliance)==3_000_000-1_000_000 && fb.X==LocalAllianceTerritoryRules.CellCentre(fb.CellX),
            "fortress-row-fund-booked-and-snapped-to-grid");
        Check(Long("SELECT count(*) FROM local_alliance_res_history WHERE alliance_id=$1 AND event_type=1",alliance)==1,"warehouse-history-AsResEventBuildAllianceFortress");
        Check(Push(2).Any(f=>f.Name=="ApiAllianceBuildingListUpdateNtf" && (long)f.Fields["CharId"]! ==fortress && f.Fields.ContainsKey("Prog")),"b-gets-list-update-ntf-with-progress");
        Check(Code(Call(1,"ApiBuildAllianceBuildingReq",new(){["Type"]=2,["No"]=1,["Pos"]=Pt(fx+300,fy)}))==LocalAllianceTerritoryRules.CodeExist,"second-fortress-204");
        var obj=world.Registry.Get(fortress)!;
        Dictionary<string,object?> Payload(long id)
        {
            using var doc=JsonDocument.Parse(world.Registry.Get(id)!.PayloadJson);
            return (Dictionary<string,object?>)WorldMapService.ProtocolValue(doc.RootElement.GetProperty("fields"))!;
        }
        Check(obj.Kind==WorldObjectKind.Npc && obj.PayloadJson.Contains("\"Buildings\"",StringComparison.Ordinal),"fortress-on-the-world-register-wire-Buildings");
        // WorldMapHandler p87/p84 (_BuildMapCaptain -> _BuildSkillSystem) and p122 (HP) index without nil checks (force exit lua:2362).
        void Shape(long id,string stage)
        {
            var wire=Answer(protocol.Frame("ApiAllianceBuildingUpdateNtf",new Dictionary<string,object?>{["Building"]=Payload(id),["Tick"]=1}),"shape-"+stage).Single();
            var b=D(wire.Fields["Building"]);var cap=D(b["Captain"]);
            Check(cap.GetValueOrDefault("SkillSystem") is IReadOnlyDictionary<string,object?> && cap.GetValueOrDefault("Rage") is IReadOnlyDictionary<string,object?> &&
                  b.GetValueOrDefault("HP") is IReadOnlyDictionary<string,object?> hp && Convert.ToInt64(hp["MaxHP"])>0 && hp.ContainsKey("HP"),"captain-skillsystem-rage-and-hp-on-the-wire-"+stage);
        }
        Shape(fortress,"under-construction-empty");
        var mapNtf=Answer(protocol.Frame("ApiWorldMapNtf",new Dictionary<string,object?>{["Castles"]=Array.Empty<object>(),["Buildings"]=new object[]{Payload(fortress)},
            ["View"]=Pt(fx,fy),["Tick"]=1,["AsTerritorys"]=alliances.TerritoryFrames(WorldRect.Around(fx,fy,600))}),"worldmap-buildings");
        Check(mapNtf.Single().Name=="ApiWorldMapNtf","worldmap-ntf-with-building-has-required-fields");
        Check(Answer(protocol.Frame("ApiCharAck",new Dictionary<string,object?>{["CharType"]=7,["AllianceBuilding"]=Payload(fortress)}),"char-ack").Count==1,"char-ack-1191-alliance-building");
        var list=Call(1,"ApiAllianceBuildingListReq").Single();
        Check(Convert.ToInt32(list.Fields["FortressNum"])==1 && A(list.Fields["BuildingList"]).Length==1 && Convert.ToInt32(list.Fields["FlagNum"])==0,"1126-lists-fortress");

        // ---- E: construction by marches of A and B
        var detail0=Call(2,"ApiAllianceBuildingDetailReq",new(){["CharId"]=fortress}).Single();
        Check(detail0.Name=="ApiAllianceBuildingDetailAck" && Convert.ToInt64(detail0.Fields["TroopLimit"])==2_000_000 && A(detail0.Fields.GetValueOrDefault("Troops")).Length==0,"1173-detail-empty");
        var sentA=March(1,"ApiDispatchTroopReq",Troops(1,fortress,1500)).Single(f=>f.Name=="ApiDispatchTroopAck");
        Check(Convert.ToInt32(sentA.Fields["Code"])==1 && service.Active(1).Single() is {Purpose:"build"},"a-dispatches-builders-1012");
        Check(Convert.ToInt32(March(1,"ApiDispatchTroopReq",Troops(1,fortress,10)).Single(f=>f.Name=="ApiDispatchTroopAck").Fields["Code"])!=1,"second-march-of-a-refused");
        var sentB=March(2,"ApiDispatchTroopReq",Troops(2,fortress,1000)).Single(f=>f.Name=="ApiDispatchTroopAck");
        Check(Convert.ToInt32(sentB.Fields["Code"])==1,"b-dispatches-builders code "+sentB.Fields["Code"]);
        Check(A(Call(1,"ApiAllianceBuildingDetailReq",new(){["CharId"]=fortress}).Single().Fields.GetValueOrDefault("Marchs")).Length==2,"detail-lists-marches-on-their-way");
        var mA=service.Active(1).Single();var mB=service.Active(2).Single();
        var uA=mA.Units.Sum(u=>u.Count);var uB=mB.Units.Sum(u=>u.Count);
        time.Set(Math.Max(mA.LegEndMs,mB.LegEndMs));service.Advance();
        fb=alliances.Building(fortress)!;
        var cfgF=t.Config(2,1)!;
        Check(service.Get(mA.Id)!.State=="building" && service.Get(mB.Id)!.State=="building" && fb.Troops==uA+uB &&
              Math.Abs(fb.SpeedPerMs-cfgF.WorkPerSecond(uA+uB)*t.Settings.BuildSpeedFactor/1000)<1e-12 && fb.DueMs>time.Ms,"both-marches-inside-speed-from-curve "+fb.SpeedPerMs);
        Check(world.Registry.Get(mA.Id) is null && Convert.ToInt64(Payload(fortress)["TroopCnt"])==uA+uB,"marches-inside-building-object-troopcnt");
        Shape(fortress,"under-construction-with-builders");
        var inside=Call(2,"ApiAllianceBuildingDetailReq",new(){["CharId"]=fortress}).Single();
        Check(A(inside.Fields["Troops"]).Length==2 && A(inside.Fields.GetValueOrDefault("Marchs")).Length==0,"1173-detail-lists-both-troops");
        var index=Answer(marchWire.IndexFrame(service.Active(1),time.Ms),"index").Single();
        Check(Convert.ToInt32(D(A(index.Fields["List"])[0])["State"])==8 && Convert.ToInt32(D(D(A(index.Fields["List"])[0])["Target"])["CharType"])==7,"troop-index-state-8-target-type-7");
        // B recalls half way: work settled, speed falls to A's troops.
        time.Set(time.Ms+(fb.DueMs-time.Ms)/2);
        var halfDone=fb.WorkDone+fb.SpeedPerMs*(time.Ms-fb.WorkMs);
        var recall=March(2,"ApiReceiveTroopReq",new(){["TroopId"]=mB.Id}).Last();
        fb=alliances.Building(fortress)!;
        Check(Convert.ToInt32(recall.Fields["Code"])==1 && service.Get(mB.Id)!.State=="returning" && fb.Troops==uA && Math.Abs(fb.WorkDone-halfDone)<1 &&
              Math.Abs(fb.SpeedPerMs-cfgF.WorkPerSecond(uA)*t.Settings.BuildSpeedFactor/1000)<1e-12,"recall-settles-work-and-slows-down");
        Home(2);
        Check(Long("SELECT unit_count FROM armies WHERE character_id=2 AND unit_id=1")>=5000,"b-builders-home-without-loss");
        // Completion at the scheduled time.
        var due=fb.DueMs;var aw=service.Watermark(1);
        time.Set(due);service.Advance();
        fb=alliances.Building(fortress)!;
        Check(fb is {State:"done",CompletedMs:not null} && service.Get(mA.Id)!.State=="returning","fortress-completes-builders-return");
        Shape(fortress,"completed");
        var cells=alliances.Territories().Single(x=>x.Alliance==alliance).Cells;
        Check(cells.Length==(2*t.Settings.FortressRadius+1)*(2*t.Settings.FortressRadius+1) && cells.Contains((fb.CellX,fb.CellY)),"territory-square-around-fortress "+cells.Length);
        var pushedA=Push(1);var pushedB=Push(2);
        Check(pushedB.Any(f=>f.Name=="ApiAllianceBuildingListUpdateNtf" && (long)f.Fields["CharId"]! ==fortress && f.Fields["Active"] is true) &&
              pushedA.Any(f=>f.Name=="ApiAsProfileNtf"),"members-get-completed-building-and-profile");
        var frames=alliances.TerritoryFrames(WorldRect.Around(fx,fy,600));
        var territoryNtf=Answer(protocol.Frame("ApiTerritoryUpdateNtf",new Dictionary<string,object?>{["AsTerritorys"]=frames}),"territory-ntf").Single();
        var mine=A(territoryNtf.Fields["AsTerritorys"]).Select(D).Single(x=>(long)x["AllianceId"]! ==alliance);
        Check(A(mine["List"]).Length==cells.Length && (string)mine["Abbr"]! =="TRC","territory-update-ntf-for-every-viewer");
        Check(Convert.ToInt64(Call(2,"ApiAsDetailInfoReq").Single().Fields["TerritoryCnt"])==cells.Length,"detail-territory-count");
        // Real map session of B (as ScoutFeatureSocket): UpdateView answers WorldMapNtf with Buildings + AsTerritorys, the push reaches the outbox.
        List<Decoded> Raw(byte[] bytes)
        {
            var list=new List<Decoded>();
            for(var at=0;at<bytes.Length;){if(!protocol.TryDecodeFrame(bytes.AsSpan(at),out var f,out var n) || f is null || n<=0)throw new InvalidDataException("frame");list.Add(new(f.ApiName??"",f.Fields??new Dictionary<string,object?>()));at+=n;}
            return list;
        }
        var s2=world.Open(new PostgresNativeGameStore(connection,2,2),new LocalGatewayDispatcher(protocol,new PostgresNativeGameStore(connection,2,2),new NativeWorldClock()));
        try
        {
            s2.EnterWorldMap();
            var wm=Raw(s2.UpdateView(Req("ApiUpdateViewReq",new(){["Pos"]=Pt(fb.X,fb.Y),["Level"]=1}))).Single(f=>f.Name=="ApiWorldMapNtf");
            var asT=A(wm.Fields.GetValueOrDefault("AsTerritorys")).Select(D).SingleOrDefault(x=>(long)x["AllianceId"]! ==alliance);
            Check(asT is not null && A(asT["List"]).Length==cells.Length && A(asT["List"]).Select(D).All(c=>D(c["GridPos"]).ContainsKey("X") && c["Active"] is true) &&
                  A(wm.Fields.GetValueOrDefault("Buildings")).Select(D).Any(x=>(long)D(x["Char"])["Id"]! ==fortress),"session-worldmap-ntf-buildings-and-territory-cells");
            Check(service.PushTerritory()>=1 && s2.Outbox.TryRead(out var pushedTerritory) &&
                  Raw(pushedTerritory).Single() is {Name:"ApiTerritoryUpdateNtf"} t2 && A(t2.Fields["AsTerritorys"]).Select(D).Any(x=>(long)x["AllianceId"]! ==alliance && A(x["List"]).Length==cells.Length),
                "territory-update-ntf-pushed-to-open-map-view");
        }
        finally{world.Close(s2);}
        var outlines=Call(2,"ApiTerritoryOutlineListReq").Single();
        var outline=A(outlines.Fields["List"]).Select(D).Single(x=>(long)x["AllianceId"]! ==alliance);
        var loop=A(outline["ActiveLines"]).Select(D).Single();var pts=A(loop["PosList"]).Select(D).ToArray();
        var r=t.Settings.FortressRadius;
        Check(outlines.Name=="ApiTerritoryOutlineListAck" && pts.Length==5 && Convert.ToDouble(pts[0]["X"])==(fb.CellX-r)*16 && Convert.ToDouble(pts[0]["Y"])==(fb.CellY-r)*16 &&
              pts.Max(p=>Convert.ToDouble(p["X"]))==(fb.CellX+r+1)*16,"1156-outline-square-loop-in-world-units");
        // 243 strategic view: the alliance fortress listed with abbreviation/logo (MapAllianceBuildingV3).
        var strategic=Call(2,"ApiWorldAsBuildingListReq").Single();
        Check(strategic.Name=="ApiWorldAsBuildingListAck" && A(strategic.Fields["Buildings"]).Select(D).Any(x=>(long)x["CharId"]! ==fortress && (long)x["AllianceId"]! ==alliance &&
              (string)x["AllianceAbbr"]! !="" && Convert.ToInt32(x["Type"])==LocalAllianceTerritoryRules.Fortress),"243-strategic-view-lists-alliance-fortress");        Check(LocalAllianceStore.OutlineLoops([(0,0),(1,0),(0,1),(5,5)]).Count==2 && LocalAllianceStore.OutlineLoops([(0,0),(1,0),(0,1)])[0].Length==7,"outline-loops-l-shape-and-islands");
        Home(1);

        // ---- F: flags
        var fcx=fb.CellX;var fcy=fb.CellY;var reach=t.Settings.FortressRadius+t.Settings.FlagRadius+1;
        Check(Code(Call(1,"ApiMapBuildCheckReq",new(){["Type"]=1,["No"]=1,["Pos"]=Pt(LocalAllianceTerritoryRules.CellCentre(fcx+reach+3),LocalAllianceTerritoryRules.CellCentre(fcy))}))==
              LocalAllianceTerritoryRules.CodeMustIntersect,"detached-flag-188");
        var flagX=LocalAllianceTerritoryRules.CellCentre(fcx+reach);var flagY=LocalAllianceTerritoryRules.CellCentre(fcy);
        var flagCheck=Call(1,"ApiMapBuildCheckReq",new(){["Type"]=1,["No"]=1,["Pos"]=Pt(flagX,flagY)});
        var flagPos=Code(flagCheck)==1?(flagX,flagY):Free(1,1,fx,fy,1)!.Value;
        var flagBuilt=Call(1,"ApiBuildAllianceBuildingReq",new(){["Type"]=1,["No"]=1,["Pos"]=Pt(flagPos.Item1,flagPos.Item2)});
        Check(flagBuilt.Single().Name=="ApiBuildAllianceBuildingAck" && Fund(alliance)==2_000_000-50_000,"adjacent-flag-built-fund-50000");
        var flag=(long)flagBuilt[0].Fields["CharId"]!;
        Shape(flag,"flag-under-construction");
        Check(A(Call(2,"ApiTerritoryFlagListReq").Single().Fields["List"]).Length==1,"1128-lists-flag");
        March(2,"ApiDispatchTroopReq",Troops(2,flag,2000));
        var mF=service.Active(2).Single();time.Set(mF.LegEndMs);service.Advance();
        time.Set(alliances.Building(flag)!.DueMs);service.Advance();
        Check(alliances.Building(flag)!.Done && alliances.Territories().Single(x=>x.Alliance==alliance).Cells.Length>cells.Length,"flag-completes-territory-grows");
        Shape(flag,"flag-completed");
        Home(2);Push(1);Push(2);

        // ---- G: removal rules
        Check(Code(Call(2,"ApiRemoveAllianceBuildingReq",new(){["CharId"]=flag}))==LocalAllianceCodes.NoPermission,"b-remove-no-permission");
        Check(Code(Call(1,"ApiRemoveAllianceBuildingReq",new(){["CharId"]=fortress}))==LocalAllianceTerritoryRules.CodeBuildErr,"fortress-not-before-flags");
        Check(Code(Call(1,"ApiRemoveAllianceBuildingReq",new(){["CharId"]=flag}))==1 && alliances.Building(flag)!.RemoveMs==time.Ms+300_000,"flag-removal-delayed-As_Flag_Remove_CD");
        Check(Push(2).Any(f=>f.Name=="ApiAllianceBuildingListUpdateNtf" && f.Fields.ContainsKey("RemoveTs")),"b-sees-RemoveTs");
        Shape(flag,"flag-removal-pending");
        alliances.RefreshAllObjects();Shape(flag,"after-start-refresh");Shape(fortress,"fortress-after-start-refresh");
        Check(Code(Call(1,"ApiRemoveAllianceBuildingReq",new(){["CharId"]=flag}))==LocalAllianceTerritoryRules.CodeRemoveInCd,"second-remove-2003");
        Check(Code(Call(1,"ApiCancelRemoveAllianceBuildingReq",new(){["CharId"]=flag}))==1 && alliances.Building(flag)!.RemoveMs is null,"cancel-remove-1488");
        Check(Code(Call(1,"ApiCancelRemoveAllianceBuildingReq",new(){["CharId"]=flag}))==LocalAllianceTerritoryRules.CodeCancelRemoveInCd,"cancel-without-removal-2002");
        Call(1,"ApiRemoveAllianceBuildingReq",new(){["CharId"]=flag});
        time.Set(time.Ms+300_000);Push(1);
        Check(alliances.Building(flag)!.State=="removed" && world.Registry.Get(flag) is null && Push(2).Any(f=>f.Name=="ApiAllianceBuildingListDisappearNtf" && (long)f.Fields["CharId"]! ==flag),
            "flag-demolished-after-cd-disappear-ntf");
        Check(alliances.Territories().Single(x=>x.Alliance==alliance).Cells.Length==cells.Length,"territory-back-to-fortress");
        // A flag under construction goes at once; its builders return.
        var flag2Pos=Free(1,2,fx,fy,1)!.Value;
        var flag2=(long)Call(1,"ApiBuildAllianceBuildingReq",new(){["Type"]=1,["No"]=2,["Pos"]=Pt(flag2Pos.X,flag2Pos.Y)}).Single().Fields["CharId"]!;
        March(2,"ApiDispatchTroopReq",Troops(2,flag2,500));
        var mF2=service.Active(2).Single();time.Set(mF2.LegEndMs);service.Advance();
        Check(service.Get(mF2.Id)!.State=="building","builder-inside-flag2");
        Check(Code(Call(1,"ApiRemoveAllianceBuildingReq",new(){["CharId"]=flag2}))==1 && alliances.Building(flag2)!.State=="removed","flag-under-construction-removed-at-once");
        time.Set(time.Ms+1);service.Advance();
        Check(service.Get(mF2.Id)!.State=="returning","orphan-builders-return-home");
        Home(2);Push(1);Push(2);

        // ---- H: 4560 unit filter of an alliance building
        var rem=Pvp(1,"ApiMapReinforceRemUnitReq",new(){["CharId"]=fortress,["RemUnitTypeList"]=new object[]{2,3}});
        Check(rem.Any(f=>f.Name=="ApiMapReinforceRemUnitNtf" && A(f.Fields["RemUnitTypeList"]).Length==2) && Code(rem)==1,"4560-ok-with-ntf");
        Check(A(Call(2,"ApiAllianceBuildingDetailReq",new(){["CharId"]=fortress}).Single().Fields["RemUnitTypeList"]).Length==2,"detail-echoes-rem-units");

        // ---- I: alliance research: R4/R5 recommends and starts, donations fill, completion activates the buff for all
        var ext=allianceRules.Ext!;var row=ext.Row(101,1)!;
        Check(Code(Call(1,"ApiAsSetTechniqueRecommend",new(){["Type"]=101,["RecommendType"]=1}))==1 && Push(2).Any(f=>f.Name=="ApiAsTechniqueRecommendNtf"),"a-recommends-b-sees-it");
        Check(Code(Call(1,"ApiAsTechniqueUpgradeReq",new(){["Type"]=101}))==LocalAllianceCodes.ApiForbid,"research-refused-before-points-full");
        var donated=Call(2,"ApiAsTechDonateReq",new(){["Type"]=101,["Level"]=0,["DonateType"]=1});
        Check(donated.Any(f=>f.Name=="ApiAsTechDonateAck") && alliances.TechNode(alliance,101).Points==row.TechniquePoint,"b-donation-fills-points");
        Check(Push(1).Any(f=>f.Name=="ApiAsTechniqueFullNtf"),"a-gets-technique-full-ntf");
        var fundBefore=Fund(alliance);
        Check(Code(Call(2,"ApiAsTechniqueUpgradeReq",new(){["Type"]=101}))==LocalAllianceCodes.NoPermission,"b-r1-cannot-start-research");
        Check(Code(Call(1,"ApiAsTechniqueUpgradeReq",new(){["Type"]=101}))==1 && Fund(alliance)==fundBefore-row.Fund,"a-starts-research-fund-booked");
        var node=alliances.TechNode(alliance,101);
        Check(node.End-node.Start==(long)Math.Ceiling(row.CostSeconds*1000*0.5),"research-duration-CostTime-x-test-factor");
        Check(Push(2).Any(f=>f.Name=="ApiAsTechniqueNodeNtf" && Convert.ToInt64(f.Fields["EndTime"])>Convert.ToInt64(f.Fields["StartTime"])),"b-sees-running-research");
        time.Set(node.End);
        var doneB=Push(2);
        Check(alliances.TechNode(alliance,101) is {Level:1,Points:0,Start:0,End:0} &&
              doneB.Any(f=>f.Name=="ApiAsTechniqueNodeNtf" && Convert.ToInt64(f.Fields["EndTime"])<=Convert.ToInt64(f.Fields["StartTime"]) && Convert.ToInt32(f.Fields["Level"])==1),
            "research-completes-b-gets-finished-node (EndTime<=StartTime)");
        Check(doneB.Any(f=>f.Name=="ApiBuffNtf" && A(D(f.Fields["Buff"])["Nodes"]).Length>=1) && alliances.BuffEntries(2).Any(e=>e.BuffType==row.BuffType),
            "buff-active-for-member-b");
        Check(Push(1).Any(f=>f.Name=="ApiBuffNtf") && alliances.BuffEntries(1).Any(e=>e.BuffType==row.BuffType),"buff-active-for-leader-a");

        // ---- J: quit: owner cannot leave while members remain; B leaves, its builders go home, buffs end
        Check(Code(Call(1,"ApiAsQuitReq",new(){["AllianceId"]=alliance}))==LocalAllianceCodes.OwnerCantQuit,"owner-quit-refused-1010");
        var flag3Pos=Free(1,3,fx,fy,1)!.Value;
        var flag3=(long)Call(1,"ApiBuildAllianceBuildingReq",new(){["Type"]=1,["No"]=3,["Pos"]=Pt(flag3Pos.X,flag3Pos.Y)}).Single().Fields["CharId"]!;
        March(2,"ApiDispatchTroopReq",Troops(2,flag3,700));
        var mF3=service.Active(2).Single();time.Set(mF3.LegEndMs);service.Advance();
        Check(service.Get(mF3.Id)!.State=="building","b-builds-flag3");
        Check(Code(Call(2,"ApiAsQuitReq",new(){["AllianceId"]=alliance}))==1 && alliances.AllianceOf(2)==0,"b-quits-2005");
        var quitB=Push(2);
        Check(quitB.Any(f=>f.Name=="ApiChatGroupsNtf" && A(f.Fields["Groups"]).Length==1) && quitB.Any(f=>f.Name=="ApiBuffNtf" && A((f.Fields.GetValueOrDefault("Buff") as IReadOnlyDictionary<string,object?>)?.GetValueOrDefault("Nodes")).Length==0),
            "b-loses-alliance-chat-and-buffs");
        Check(Push(1).Any(f=>f.Name=="ApiAsMemberQuitNtf" && (long)f.Fields["PlayerId"]! ==P2),"a-gets-member-quit");
        time.Set(time.Ms+1);service.Advance();
        Check(service.Get(mF3.Id)!.State=="returning" && alliances.Building(flag3)!.Troops==0,"b-builders-leave-the-building-after-quit");
        Home(2);
        Check(A(Call(2,"ApiAllianceBuildingListReq").Single().Fields.GetValueOrDefault("BuildingList")).Length==0 && Code(Call(2,"ApiAsDetailInfoReq"))==LocalAllianceCodes.NoAlliance,
            "b-without-alliance-sees-no-buildings");
        Check(Code(Pvp(2,"ApiMapReinforceRemUnitReq",new(){["CharId"]=fortress,["RemUnitTypeList"]=Array.Empty<object>()}))!=1,"4560-refused-for-foreign-building");
        Check(service.AdvanceRallyLeavers()==0,"rally-leaver-sweep-runs");

        // ---- K: disband removes every building and the territory
        Check(Code(Call(1,"ApiAsDisbandReq",new(){["AllianceId"]=alliance}))==1 && alliances.AllianceBuildings(alliance).Length==0 && world.Registry.Get(fortress) is null &&
              alliances.Territories().All(x=>x.Alliance!=alliance),"disband-removes-buildings-and-territory");
        // ---- L: test seed with prebuiltFortress (completed fortress + adjacent completed flag near character 1)
        var seed2=LocalAllianceStore.ParseSeed("{\"key\":\"territory-check-prebuilt-"+time.Ms+"\",\"owner\":1,\"members\":[2],\"fund\":2000000,\"extraMembers\":18,"+
            "\"extraPower\":2000000,\"fullTechniques\":[101,102,103,104,201,202,301,302],\"prebuiltFortress\":true}");
        var applied=alliances.ApplySeed(seed2);
        var alliance2=alliances.AllianceOf(1);var pre=alliances.AllianceBuildings(alliance2);
        Check(applied.Contains("prebuilt: fortress",StringComparison.Ordinal) && pre.Length==2 && pre.All(b=>b.Done) && pre.Any(b=>b.Type==2) && pre.Any(b=>b.Type==1) &&
              pre.All(b=>world.Registry.Get(b.Id) is not null) && Fund(alliance2)>=2_000_000,"seed-prebuilt-fortress-and-flag-done-without-booking "+applied);
        var preCells=alliances.Territories().Single(x=>x.Alliance==alliance2).Cells;
        Check(preCells.Length>cells.Length && A(Call(2,"ApiTerritoryOutlineListReq").Single().Fields["List"]).Select(D).Any(x=>(long)x["AllianceId"]! ==alliance2),
            "seed-prebuilt-territory-and-outline "+preCells.Length);
        Check(new[]{101,201,301,302}.All(type=>alliances.TechNode(alliance2,type).Points==allianceRules.Ext!.Row(type,1)!.TechniquePoint-allianceRules.Ext.Row(type,1)!.GetTp),
            "seed-fills-every-root-technique-one-donation-below-full");
        foreach(var b in pre)Shape(b.Id,"prebuilt-"+b.Type);
        Check(Code(Call(1,"ApiAsDisbandReq",new(){["AllianceId"]=alliance2}))==1 && alliances.AllianceBuildings(alliance2).Length==0,"prebuilt-alliance-disbanded");
        Console.WriteLine("LOCAL_ALLIANCE_TERRITORY_CHECKS_PASSED="+_passed);
        }
        finally
        {
            LocalAllianceOnline.Leave(1);LocalAllianceOnline.Leave(2);
            foreach(var (c,k,a) in saved)Sql("UPDATE resources SET amount=$3 WHERE character_id=$1 AND kind=$2",c,k,a);
            foreach(var (c,n) in savedTroops)Sql("UPDATE armies SET unit_count=$2 WHERE character_id=$1 AND unit_id=1",c,n);
        }
    }
}
