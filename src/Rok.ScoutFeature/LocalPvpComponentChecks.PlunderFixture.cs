using System.Text.Json;
using System.Text.Json.Nodes;
using Npgsql;
using Rok.Persistence;
using Rok.PowerV131;
using Rok.ProtocolInputs;

// Component check for the two-client test "Plünderung und Friedensschild" on a disposable copy of a
// New-TestDatabase -Preset multiplayer -FixturePvp plunder clone (scripts/Test-PvpPlunderFixture.ps1):
// exactly the click flow of the client test, through the same wire handlers the client reaches.
// B (character 2) uses peace shield item 49, A (character 1) tries to attack B (5027 GsCantAttackWithShield
// with Dst), B attacks A (own shield breaks, war fever), the march arrives within 60 s, B wins and plunders
// exactly the unprotected amount per resource, both reports carry it (SelfRobRess/OppsitRobRess) and the loot
// is credited to B at home. Prints the expected client numbers (PVP_PLUNDER_EXPECT ...). No client, no socket.
public static partial class LocalPvpComponentChecks
{
    public static void RunPlunderFixture(string cloneReceipt)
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
        var pvpSettings=LocalPvpSettings.Load(configPath)??throw new InvalidDataException("pvp must be enabled in the checked config");
        var combatSettings=LocalCombatSettings.Load(configPath)??throw new InvalidDataException("combat must be enabled");
        var marchSettings=LocalMarchSettings.Load(configPath)??throw new InvalidDataException("marches must be enabled");

        // ---- recovered original inputs, exactly as the host builds them (same setup as Run)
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
        var protocol=new VersionedProtocolAdapter(input);
        var spawn=LocalGatewayDispatcher.LegacyMapSpawn();
        var worldConfig=(WorldMapConfig.Load(configPath,spawn.X,spawn.Y)??throw new InvalidDataException("worldMap must be enabled")) with{ConsumeItems=false};
        var clock=new NativeWorldClock();
        // The fixture placed both castles; Initialize must find them unchanged.
        using var world=new WorldMapService(worldConfig,connection,protocol,clock,(a,c)=>c*1000,backgroundPump:false);
        world.Initialize();
        var mailRules=LocalMailRules.Load(configPath)??throw new InvalidDataException("mail section required");
        using var mail=new LocalMailStore(connection,mailRules,LocalMailCatalogue.Load(Environment.GetEnvironmentVariable("ROK_CONSTRUCTION_CATALOG")!),protocol.Encode,speedups.Inventory);
        var mailWire=new LocalMailWire(protocol,mail);
        var marchRules=LocalMarchRules.FromTables(Table,marchSettings);
        var combat=LocalCombatRules.FromTables(Table,combatSettings);
        using var rewards=new LocalRewardGranter(connection,combat.Items.Contains,speedups.Inventory,time);
        var rules=LocalPvpRules.FromTables(Table,pvpSettings,combat);
        using var service=new LocalMarchService(connection,marchRules,world,protocol,mail,time,new Random(17));
        service.Initialize();
        service.EnableCombat(combat,rewards,hospital,commanders,mail);
        service.EnablePvp(rules,mail);
        var wire=new LocalMarchWire(service);var pvpWire=new LocalPvpWire(service);
        using var db=new NpgsqlConnection(connection);db.Open();
        object? Sql(string sql,params object[] args)=>WorldObjectRegistry.Scalar(db,null,sql,args);
        long Res(long c,string kind)=>(long)Sql("SELECT amount FROM resources WHERE character_id=$1 AND kind=$2",c,kind)!;
        long T1(long c)=>(long)Sql("SELECT coalesce(sum(unit_count),0)::bigint FROM armies WHERE character_id=$1 AND unit_id=1",c)!;
        long Mails(long c,string prefix)=>(long)Sql("SELECT count(*) FROM local_mails WHERE character_id=$1 AND dedupe_key LIKE $2",c,prefix+"%")!;
        string[] kinds=["food","wood","stone","gold"];
        const long A=1,B=2;
        Dictionary<string,object?> Attack(long count,long target)=>new()
        {
            ["Heros"]=new object[]{new Dictionary<string,object?>{["HeroId"]=14,["Label"]=1,["Level"]=1}},
            ["Units"]=new object[]{new Dictionary<string,object?>{["UnitId"]=1,["Count"]=count}},["Dst"]=Pt(0,0),["TargetId"]=target,
            ["Offensive"]=true,["ObstacleMode"]=0,["Tactics"]=0,["ReinforceType"]=0,["AggressiveMove"]=false,["PowerEvaluation"]=0,["MoveBitFlag"]=0L
        };

        // ---- fixture state (New-TestDatabase -FixturePvp plunder)
        Check(Sql("SELECT to_regclass('local_alliance_members') IS NOT NULL") is not true ||
              (long)Sql("SELECT count(*) FROM local_alliance_members WHERE character_id IN (1,2)")! ==0,"plunder-fixture-no-alliance-between-a-and-b");
        Check(service.Active(A).Count==0 && service.Active(B).Count==0,"plunder-fixture-no-marches");
        var castleA=world.Registry.Get(WorldCharIds.Castle(A))!;var castleB=world.Registry.Get(WorldCharIds.Castle(B))!;
        var distance=WorldCastlePlacement.Distance(castleA.X,castleA.Y,castleB.X,castleB.Y);
        // local-world-terrain-v2: B is the nearest free spot to "one minimum distance north of A" (moved off blocked terrain).
        Check(distance>=worldConfig.Placement.MinCastleDistance-0.001 && distance<=worldConfig.Placement.MinCastleDistance*MultiplayerFixture.FixtureCastleDistanceFactor+0.001 &&
              worldConfig.Placement.TerrainClear(castleA.X,castleA.Y) && worldConfig.Placement.TerrainClear(castleB.X,castleB.Y),
            $"plunder-fixture-castles-near-each-other-on-free-terrain a=({castleA.X},{castleA.Y}) b=({castleB.X},{castleB.Y}) d={distance:0.##}");
        var capacityB=service.Capacity(B,0).Capacity;var t1B=T1(B);
        // Clienttest pvpshield-001: the client offered and sent all 1 101 infantry (its capacity = ArmyCnt(City Hall) + Lead);
        // the server must admit the same march (before: Lead 900 only -> 163 GsTroopCapacityLimit, no march).
        Check(capacityB>=t1B && capacityB==marchRules.Capacity(3,10),$"plunder-fixture-capacity-covers-all-attacker-infantry capacity={capacityB} t1={t1B} cityBase={marchRules.CityBase(10)}");
        var gap=Math.Min(pvpSettings.AttackDistance,distance);
        var infantryMs=LocalMarchRules.TravelMs(distance-gap,marchRules.MarchSpeed([1],0));
        Check(infantryMs<=60_000,$"plunder-fixture-infantry-march-b-to-a-at-most-60s ms={infantryMs}");
        var otherUnits=new List<int>();
        using(var c=new NpgsqlCommand("SELECT unit_id FROM native_training_unit_stock WHERE character_id=$1 AND unit_count>0 ORDER BY unit_id",db))
        {c.Parameters.AddWithValue(B);using var rd=c.ExecuteReader();while(rd.Read())otherUnits.Add(Convert.ToInt32(rd.GetValue(0)));}
        var mixedMs=LocalMarchRules.TravelMs(distance-gap,marchRules.MarchSpeed(otherUnits.Where(marchRules.Units.ContainsKey).Append(1),0));
        Console.WriteLine($"PVP_PLUNDER_INFO attacker-other-units=[{string.Join(",",otherUnits)}] mixed-march-ms={mixedMs}");
        var shieldItems=(long)Sql("SELECT coalesce(sum(item_count),0)::bigint FROM native_item_state WHERE character_id=$1 AND item_id=49",B)!;
        Check(shieldItems>=1,$"plunder-fixture-attacker-owns-shield-item-49 count={shieldItems}");
        var storageA=(int)(Sql("SELECT max(level) FROM buildings WHERE character_id=$1 AND kind='15' AND coalesce(state,1)=1",A) as int? ?? 0);
        var protect=rules.Protected(storageA);
        var loot=Res(A,"food")-protect[0];
        Check(loot>0 && Enumerable.Range(0,4).All(i=>Res(A,kinds[i])-protect[i]==loot),
            $"plunder-fixture-defender-resources-protection-plus-loot storage={storageA} protection=[{string.Join(",",protect)}] loot={loot}");
        var defendersA=T1(A)+(long)Sql("SELECT coalesce(sum(unit_count),0)::bigint FROM native_training_unit_stock WHERE character_id=$1",A)!;
        Check(defendersA<capacityB,$"plunder-fixture-defender-few-troops a={defendersA} b-capacity={capacityB}");
        var gemsA=Res(A,"gems");

        LocalGatewayDispatcher Dispatcher(long a,long c)=>new(protocol,new PostgresNativeGameStore(connection,a,c),clock);
        var sA=world.Open(new PostgresNativeGameStore(connection,A,A),Dispatcher(A,A));
        var sB=world.Open(new PostgresNativeGameStore(connection,B,B),Dispatcher(B,B));
        sA.EnterWorldMap();sB.EnterWorldMap();
        sA.UpdateView(View(castleB.X,castleB.Y));sB.UpdateView(View(castleA.X,castleA.Y));
        world.PumpOnce();Drain(protocol,sA);Drain(protocol,sB);

        // ---- 1. B uses the peace shield (item 49, 8 h) through the shared inventory
        using var cities=new Rok.CityUpgradeV286.CityUpgradeStore(connection,recovered.CityUpgrades,power.ObserveCityUpgrade,time,speedups);
        var used=pvpWire.UseShield(Req(protocol,"ApiUseItemReq",new(){["Id"]=49,["Cnt"]=1L}),B,B,cities,Guid.NewGuid().ToString("N"));
        var shieldEnd=service.CityState(B).ShieldEndMs;
        Check(used.Denial is null && used.ItemEventId>0 && shieldEnd==time.Ms+28_800_000 &&
              Decode(protocol,used.After!).Any(f=>f.Name=="ApiShieldUpdateNtf" && (long)f.Fields["ShieldEndTime"]! ==shieldEnd) &&
              Decode(protocol,used.After!).Any(f=>f.Name=="ApiCommAck" && (int)f.Fields["Api"]! ==100 && (int)f.Fields["Code"]! ==1),"b-uses-shield-49-8h-shieldupdatentf-ms");
        Check((long)Sql("SELECT coalesce(sum(item_count),0)::bigint FROM native_item_state WHERE character_id=$1 AND item_id=49",B)! ==shieldItems-1,"b-shield-item-consumed-once");
        world.PumpOnce();Drain(protocol,sB);
        var viewA=Drain(protocol,sA);
        Check(Decode(protocol,sA.CharReq(Req(protocol,"ApiCharReq",new(){["CharId"]=castleB.CharId}))).Single() is {Name:"ApiCharAck"} ca &&
              (long)D(ca.Fields,"Castle")["ShieldEndTime"]! ==shieldEnd,"a-sees-castle-b-shield-end-ms");
        Console.WriteLine($"PVP_PLUNDER_INFO a-castle-updates-after-shield={viewA.Count(f=>f.Name=="ApiCastleUpdateNtf")}");

        // ---- 2. A tries to attack B: refused with 5027 GsCantAttackWithShield (with Dst), nothing changes
        var t1A=T1(A);
        var blocked=Decode(protocol,wire.Handle(Req(protocol,"ApiDispatchTroopReq",Attack(Math.Min(50,t1A),castleB.CharId)),A,A,0).Bytes!).Single();
        Check(blocked.Name=="ApiDispatchTroopAck" && (int)blocked.Fields["Code"]! ==LocalMarchService.CantAttackWithShield && Near(D(blocked.Fields,"Dst"),castleB.X,castleB.Y),
            "a-attack-on-shielded-b-5027-with-dst");
        Check(service.Active(A).Count==0 && T1(A)==t1A && service.WarfeverEnd(A)==0 && service.CityState(B).ShieldEndMs==shieldEnd,"refusal-changes-nothing");

        // ---- 3. B attacks A with a full march: B's own shield breaks, war fever starts
        var cursorB=service.Watermark(B);
        var foodB=kinds.ToDictionary(k=>k,k=>Res(B,k));
        var dispatch=Decode(protocol,wire.Handle(Req(protocol,"ApiDispatchTroopReq",Attack(t1B,castleA.CharId)),B,B,0).Bytes!); // exactly what the client sent: all T1 infantry
        Check((int)dispatch.Single(f=>f.Name=="ApiDispatchTroopAck").Fields["Code"]! ==1,"b-attacks-a-with-all-infantry-dispatch-ok count="+t1B);
        var attack=service.Active(B).Single();
        Check(attack.Purpose=="pvp" && service.PvpBattlesOf(attack.Id).Single() is {State:"marching",Kind:"castle",DefenderCharacter:A},"b-attack-is-city-battle");
        Check(service.CityState(B).ShieldEndMs==0,"b-attack-breaks-own-shield");
        var changesB=Decode(protocol,wire.Changes(B,cursorB).Bytes!);
        Check(changesB.Any(f=>f.Name=="ApiShieldUpdateNtf" && (long)f.Fields["ShieldEndTime"]! ==0),"b-gets-shieldupdatentf-0");
        var hallB=(int)(Sql("SELECT max(level) FROM buildings WHERE character_id=$1 AND kind='city_hall'",B) as int? ?? 0);
        Check(rules.WarfeverSeconds(hallB)>0 && service.WarfeverEnd(B)==time.Ms+rules.WarfeverSeconds(hallB)*1000 &&
              Tx(db,(c,t)=>service.ShieldDenial(c,t,B,time.Ms))==LocalMarchService.WarfeverCantUseShield,"b-warfever-blocks-new-shield-262");
        var travel=attack.LegEndMs-time.Ms;
        Check(travel<=60_000,$"b-march-arrives-within-60s ms={travel}");
        world.PumpOnce();Drain(protocol,sB);Drain(protocol,sA);
        Check(Decode(protocol,sA.CharReq(Req(protocol,"ApiCharReq",new(){["CharId"]=castleB.CharId}))).Single() is {Name:"ApiCharAck"} cb &&
              (long)D(cb.Fields,"Castle")["ShieldEndTime"]! ==0,"a-sees-b-shield-gone");

        // ---- 4. arrival, battle, plunder
        time.Set(attack.LegEndMs);service.Advance();
        for(var i=0;i<400 && service.PvpBattlesOf(attack.Id).Single().State is "marching" or "fighting";i++){time.Set(time.Ms+combatSettings.TickMs*5);service.Advance();}
        var ended=service.PvpBattlesOf(attack.Id).Single();
        var mine=ended.Atk.Single();var city=ended.Def.Single(s=>s.Kind=="city");
        Check(ended.State=="won",$"b-wins ticks={ended.Ticks} b-dead={mine.Dead.Values.Sum()} b-left={mine.Units.Values.Sum()} a-wounded={city.Wounded.Values.Sum()} a-dead={city.Dead.Values.Sum()}");
        var lootRows=JsonNode.Parse(ended.LootJson)!.AsArray().Select(n=>(Res:n!["res"]!.GetValue<int>(),Amount:n["amount"]!.GetValue<long>())).ToList();
        var survivorLoad=mine.Units.Sum(p=>marchRules.Units[p.Key].Load*p.Value);
        Check(survivorLoad>=4*loot,$"survivor-load-covers-all-unprotected load={survivorLoad} need={4*loot}");
        Check(Enumerable.Range(1,4).All(r=>lootRows.Where(l=>l.Res==r).Sum(l=>l.Amount)==loot),"plunder-exactly-loot-per-resource "+loot);
        Check(Enumerable.Range(0,4).All(i=>Res(A,kinds[i])==protect[i]) && Res(A,"gems")==gemsA,"defender-left-at-storage-protection-gems-untouched");
        service.SettlePvpFollowUps();
        Check(Mails(A,"local-pvp:"+ended.Id+":")==1 && Mails(B,"local-pvp:"+ended.Id+":")==1,"reports-for-a-and-b-once");
        var reportB=Report(protocol,mailWire,mail,db,B,ended.Id);CheckReport(reportB,B,ended,attackerSide:true,expectCt:1);
        var reportA=Report(protocol,mailWire,mail,db,A,ended.Id);CheckReport(reportA,A,ended,attackerSide:false,expectCt:3);
        bool Rob(JsonNode? list)=>list is JsonArray arr && arr.Count==4 &&
            arr.Select((n,i)=>n!["Type"]!.GetValue<int>()==1 && n["SubType"]!.GetValue<int>()==i+1 && n["Value"]!.GetValue<long>()==loot).All(x=>x);
        var attB=reportB["Attacks"]!.AsObject().Single().Value!;var attA=reportA["Attacks"]!.AsObject().Single().Value!;
        Check(Rob(attB["SelfRobRess"]) && attB["OppsitRobRess"]!.AsArray().Count==0,"report-b-selfrobress-4x-loot");
        Check(Rob(attA["OppsitRobRess"]) && attA["SelfRobRess"]!.AsArray().Count==0,"report-a-oppsitrobress-4x-loot");

        // ---- 5. B home: loot credited exactly once
        var back=service.Get(attack.Id)!;
        Check(back.State=="returning","b-returns");
        time.Set(back.LegEndMs+1);service.Advance();service.Advance();
        Check(service.Get(attack.Id)!.State=="done" && kinds.All(k=>Res(B,k)==foodB[k]+loot) &&
              (long)Sql("SELECT count(*) FROM local_pvp_loot WHERE march_id=$1 AND credited_ms IS NULL",attack.Id)! ==0,"loot-credited-to-b-once-at-home");
        Console.WriteLine($"PVP_PLUNDER_EXPECT castleA=({castleA.X},{castleA.Y}) castleB=({castleB.X},{castleB.Y}) distance={distance:0.##} infantryMarchMs={infantryMs} mixedMarchMs={mixedMs} "+
            $"capacityB={capacityB} t1B={t1B} defendersA={defendersA} storageA={storageA} protection=[{string.Join(",",protect)}] lootPerResource={loot} "+
            $"aBefore=[{string.Join(",",protect.Select(p=>p+loot))}] aAfter=[{string.Join(",",protect)}] ticks={ended.Ticks} bDead={mine.Dead.Values.Sum()} bLeft={mine.Units.Values.Sum()} "+
            $"aWounded={city.Wounded.Values.Sum()} aDead={city.Dead.Values.Sum()} shieldSeconds=28800 warfeverSeconds={rules.WarfeverSeconds(hallB)}");
        world.Close(sA);world.Close(sB);
        Console.WriteLine("PVP_PLUNDER_FIXTURE_CHECKS_PASSED="+_passed);
    }
}
