using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Npgsql;
using Rok.Persistence;
using Rok.PowerV131;
using Rok.ProtocolInputs;

// Real-database component checks for local-pvp-v1 with characters 1 and 2 on an owned
// disposable rok_dgwt_* clone (scripts/Test-LocalPvp.ps1). Every answer the client reads
// is encoded and decoded with the original protocol schema and its Lua-required fields
// are asserted. Covers city attack (plunder, wall, hospital, reports for both sides),
// shield block (item through the shared inventory), field and gatherer attacks, garrison,
// rally on a barbarian fort with a joiner, captain rally on a city, restart and
// exactly-once settlement. No client, no socket.
public static partial class LocalPvpComponentChecks
{
    private const string ProtectedParent="rok_dgwt_7ef75904134f4c14a5c74f689ded7ef3";
    private static int _passed;
    private static void Check(bool ok,string name)
    {
        if(!ok)throw new InvalidOperationException("PVP_CHECK_FAILED "+name);
        _passed++;Console.WriteLine("PVP_CHECK_OK "+name);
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
        var pvpSettings=LocalPvpSettings.Load(configPath)??throw new InvalidDataException("pvp must be enabled in the checked config");
        var combatSettings=LocalCombatSettings.Load(configPath)??throw new InvalidDataException("combat must be enabled");
        var marchSettings=LocalMarchSettings.Load(configPath)??throw new InvalidDataException("marches must be enabled");
        using(var none=JsonDocument.Parse("{\"clientBuild\":\"1.1.12.20\"}"))Check(LocalPvpSettings.Parse(none.RootElement) is null,"without-pvp-section-nothing-enabled");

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
        using var world=new WorldMapService(worldConfig,connection,protocol,clock,(a,c)=>c*1000,backgroundPump:false);
        world.Initialize();
        var mailRules=LocalMailRules.Load(configPath)??throw new InvalidDataException("mail section required");
        using var mail=new LocalMailStore(connection,mailRules,LocalMailCatalogue.Load(Environment.GetEnvironmentVariable("ROK_CONSTRUCTION_CATALOG")!),protocol.Encode,speedups.Inventory);
        var mailWire=new LocalMailWire(protocol,mail);
        var marchRules=LocalMarchRules.FromTables(Table,marchSettings);
        var combat=LocalCombatRules.FromTables(Table,combatSettings);
        using var rewards=new LocalRewardGranter(connection,combat.Items.Contains,speedups.Inventory,time);
        // Test variant of the own rules: short battles (30 ticks), rally without Castle building (checked separately first).
        var rules=LocalPvpRules.FromTables(Table,pvpSettings,combat);
        var quick=LocalPvpRules.FromTables(Table,pvpSettings with{MaxTicks=30,RequireCastleBuilding=false,CapacityWithoutCastle=25000},combat);
        using var service=new LocalMarchService(connection,marchRules,world,protocol,mail,time,new Random(17));
        service.Initialize();
        service.EnableCombat(combat,rewards,hospital,commanders,mail);
        service.EnablePvp(rules,mail);service.EnablePvp(rules,mail);
        Check(true,"schema-idempotent");
        var wire=new LocalMarchWire(service);var pvpWire=new LocalPvpWire(service);var combatWire=new LocalCombatWire(service);
        using var db=new NpgsqlConnection(connection);db.Open();
        object? Sql(string sql,params object[] args)=>WorldObjectRegistry.Scalar(db,null,sql,args);
        long Res(long c,string kind)=>(long)Sql("SELECT amount FROM resources WHERE character_id=$1 AND kind=$2",c,kind)!;
        long T1(long c)=>(long)Sql("SELECT unit_count FROM armies WHERE character_id=$1 AND unit_id=1",c)!;
        long Wounded(long c)=>(long)Sql("SELECT coalesce(sum(wounded_count),0)::bigint FROM local_wounded_units WHERE character_id=$1",c)!;
        long StockSum(long c)=>T1(c)+(long)Sql("SELECT coalesce(sum(unit_count),0)::bigint FROM native_training_unit_stock WHERE character_id=$1",c)!+
            (Sql("SELECT to_regclass('local_troop_stock') IS NOT NULL") is true?(long)Sql("SELECT coalesce(sum(unit_count),0)::bigint FROM local_troop_stock WHERE character_id=$1 AND unit_id>4",c)!:0);
        long Mails(long c,string prefix)=>(long)Sql("SELECT count(*) FROM local_mails WHERE character_id=$1 AND dedupe_key LIKE $2",c,prefix+"%")!;
        void Home(long c){for(var i=0;i<6;i++){var a=service.Active(c);if(a.Count==0)break;time.Set(a.Max(m=>m.LegEndMs)+1);service.Advance();}}

        // ---- original terms
        Check(rules.WallMax(1)==15000 && rules.WallMax(9)==19750 && rules.WallHit==500 && rules.BurnMs==1_800_000 && rules.BurnDown==2 && rules.WallIntervalMs==2000 && rules.RepairUp==500,
            "wall-terms-citywall-armycnt-and-gdconst");
        Check(rules.Protected(6).SequenceEqual(new long[]{450000,450000,337500,225000}) && rules.Protected(0).All(v=>v==0),"storage-protection-foodcnt-woodcnt-stonecnt-coincnt");
        Check(rules.Reinforcement(8)==150000 && rules.Reinforcement(0)==0 && rules.Rally(1)==25000 && rules.Rally(0)==0,"alliancecenter-defcapacity-castle-atkcapacity");
        Check(rules.ShieldItems.Count==5 && rules.ShieldItems[49].Seconds==28800 && rules.ShieldItems[52].Seconds==2592000,"shield-items-optype8-lasttime");
        Check(rules.Forts.ContainsKey(1) && rules.Forts[1].Id==101 && rules.Forts[1].CostAp==150 && rules.Forts[1].Units.Length>0,"fort-rows-type2-id101");
        Check(rules.PrepareMs(300000)==300000 && rules.PrepareMs(12345)==-1,"rally-prepare-times-client-table");
        Check(rules.WarfeverSeconds(2)==0 && rules.WarfeverSeconds(10)==60 && rules.WarfeverSeconds(13)==120 && rules.WarfeverSeconds(25)==900 && pvpSettings.AttackerCityDeadShare==1,
            "warfever-quickitems-time-by-hall-and-city-dead-share");

        // ---- clean slate for both characters (owned clone): no alliance, troops home
        if(Sql("SELECT to_regclass('local_alliance_members') IS NOT NULL") is true)
        {Sql("DELETE FROM local_alliance_members WHERE character_id IN (1,2)");}
        Home(1);Home(2);
        Check(service.Active(1).Count==0 && service.Active(2).Count==0,"start-without-marches");
        var castle1=world.Registry.Get(1_000_001)!;var castle2=world.Registry.Get(1_000_002)!;
        LocalGatewayDispatcher Dispatcher(long a,long c)=>new(protocol,new PostgresNativeGameStore(connection,a,c),clock);
        var s1=world.Open(new PostgresNativeGameStore(connection,1,1),Dispatcher(1,1));
        var s2=world.Open(new PostgresNativeGameStore(connection,2,2),Dispatcher(2,2));
        s1.EnterWorldMap();s2.EnterWorldMap();
        s1.UpdateView(View(castle2.X,castle2.Y));s2.UpdateView(View(castle2.X,castle2.Y));
        world.PumpOnce();Drain(protocol,s1);Drain(protocol,s2);

        // ---- login state frames (ShieldUpdateNtf 1006, CityWallNtf 1035)
        var login=Decode(protocol,pvpWire.Login(2));
        var wall0=login.Single(f=>f.Name=="ApiCityWallNtf").Fields;
        Check(new[]{"Durability","DurabilityMax","State","RepairCDEndTime","NextUpdateTime","Speed","Interval","MainHero","AssitHero","CurMainHero","CurAssitHero"}.All(wall0.ContainsKey) &&
              (double)wall0["DurabilityMax"]! ==19750 && (int)wall0["State"]! ==1,"login-citywall-ntf-required-fields");
        var shield0=login.Single(f=>f.Name=="ApiShieldUpdateNtf").Fields;
        Check((long)shield0["CharId"]! ==1_000_002 && (long)shield0["ShieldEndTime"]! ==0 && shield0["Tick"] is int,"login-shield-ntf-required-fields");

        // ---- A1: attack a city (char 1 -> char 2) with plunder, wall, hospital and two reports
        Dictionary<string,object?> Attack(long count,long target)=>new()
        {
            ["Heros"]=new object[]{new Dictionary<string,object?>{["HeroId"]=14,["Label"]=1,["Level"]=1}},
            ["Units"]=new object[]{new Dictionary<string,object?>{["UnitId"]=1,["Count"]=count}},["Dst"]=Pt(0,0),["TargetId"]=target,
            ["Offensive"]=true,["ObstacleMode"]=0,["Tactics"]=0,["ReinforceType"]=0,["AggressiveMove"]=false,["PowerEvaluation"]=0,["MoveBitFlag"]=0L
        };
        long Rss(long c)=>Res(c,"food")+Res(c,"wood")+Res(c,"stone")+Res(c,"gold");
        var rss2=Rss(2);var gems2=Res(2,"gems");
        var stock2=StockSum(2);var wounded2=Wounded(2);var t1a=T1(1);var wounded1=Wounded(1);
        var cursor2=service.Watermark(2);
        var dispatch=Decode(protocol,wire.Handle(Req(protocol,"ApiDispatchTroopReq",Attack(150,castle2.CharId)),1,1,2).Bytes!);
        var ack=dispatch.Single(f=>f.Name=="ApiDispatchTroopAck").Fields;
        Check((int)ack["Code"]! ==1 && ack["Dst"] is IReadOnlyDictionary<string,object?> && List(D(ack,"Square"),"Troops").Single()["TroopId"] is long,"city-attack-dispatch-ack-dst-troopid");
        var attack=service.Active(1).Single();
        Check(attack.Purpose=="pvp" && attack.TargetId==castle2.CharId && T1(1)==t1a-150 && service.PvpBattlesOf(attack.Id).Single() is {State:"marching",Kind:"castle",DefenderCharacter:2},
            "city-attack-march-and-battle-marching");
        var idx=List(dispatch.Single(f=>f.Name=="ApiPlayerTroopIndexNtf").Fields,"List").Single();
        Check((long)D(idx,"Target")["CharId"]! ==castle2.CharId && Convert.ToInt32(D(idx,"Target")["CharType"])==3,"index-target-castle-chartype-3");
        time.Set(attack.LegEndMs);service.Advance();
        var fight=service.PvpBattlesOf(attack.Id).Single();
        Check(fight.State=="fighting" && fight.Def.Single(s=>s.Kind=="city").Start.Values.Sum()==stock2 && StockSum(2)==0,"city-defenders-leave-stock-for-battle");
        world.PumpOnce();Drain(protocol,s1);var castleView=Drain(protocol,s2);
        Check(castleView.Any(f=>f.Name=="ApiCastleUpdateNtf" && D(f.Fields,"Castle")["IsFighting"] is true),"castle-update-isfighting-to-viewers");
        // shield cannot be used while the city fights
        Check(Tx(db,(c,t)=>service.ShieldDenial(c,t,2,time.Ms))==LocalMarchService.CastleInFightCantUseShield,"shield-refused-during-city-fight-269");
        time.Set(fight.NextTickMs);service.Advance();
        var tickFrames=Drain(protocol,s1);var defFrames=Drain(protocol,s2);
        var atk=tickFrames.FirstOrDefault(f=>f.Name=="ApiAttackNtf")?.Fields;
        Check(atk is not null && (long)atk["Attacker"]! ==attack.Id && (long)atk["Defender"]! ==castle2.CharId && atk["Damage"] is int && atk["CounterDamage"] is int &&
              atk["Tick"] is int && atk.ContainsKey("Pos") && atk.ContainsKey("AtkPos"),"attack-ntf-1016-fields");
        Check(defFrames.Any(f=>f.Name=="ApiAttackNtf"),"defender-sees-attack-ntf");
        for(var i=0;i<80 && service.PvpBattlesOf(attack.Id).Single().State=="fighting";i++){time.Set(time.Ms+combatSettings.TickMs*10);service.Advance();}
        var ended=service.PvpBattlesOf(attack.Id).Single();
        Check(ended.State is "won" or "lost" or "retreated","city-battle-ends "+ended.State+" ticks="+ended.Ticks);
        var city=ended.Def.Single(s=>s.Kind=="city");var mine=ended.Atk.Single();
        Check(city.Start.Values.Sum()==city.Units.Values.Sum()+city.Wounded.Values.Sum()+city.Dead.Values.Sum() &&
              mine.Start.Values.Sum()==mine.Units.Values.Sum()+mine.Wounded.Values.Sum()+mine.Dead.Values.Sum(),"units-conserved-both-sides");
        Check(StockSum(2)==city.Units.Values.Sum() && Wounded(2)==wounded2+city.Wounded.Values.Sum(),"city-survivors-back-in-stock-wounded-in-hospital");
        // Client rule: an attacker's severely wounded die when attacking another city (no hospital).
        Check(mine.Wounded.Values.Sum()==0 && mine.Dead.Values.Sum()==mine.Start.Values.Sum()-mine.Units.Values.Sum() && Wounded(1)==wounded1,"attacker-city-losses-dead-not-hospital");
        Check(service.WarfeverEnd(1)==0,"no-warfever-below-city-hall-10");
        var loot=JsonNode.Parse(ended.LootJson)!.AsArray();
        var looted=loot.Sum(n=>n!["amount"]!.GetValue<long>());
        if(ended.State=="won")
        {
            var load=(long)(mine.Units.Sum(p=>marchRules.Units[p.Key].Load*p.Value));
            Check(looted>0 && looted<=load && Rss(2)+looted==rss2,"plunder-within-survivor-load-deducted-from-defender");
            Check(Res(2,"food")>=450000 && Res(2,"gems")==gems2,"plunder-keeps-storage-protection-and-gems");
            var w=JsonNode.Parse(ended.WallJson!)!.AsObject();
            Check(w["after"]!.GetValue<double>()==w["before"]!.GetValue<double>()-500 && w["burnUntil"]!.GetValue<long>()==ended.EndMs+1_800_000,"wall-hit-500-and-burning-30min");
        }
        else Check(looted==0,"no-plunder-without-victory");
        var back=service.Get(attack.Id)!;
        Check(back.State is "returning" or "done","attacker-returns-or-wiped");
        // owner pushes for the defender: wall + stock resync
        var push2=wire.Changes(2,cursor2);
        var pushFrames=Decode(protocol,push2.Bytes!);
        Check(push2.StockChanged && (ended.State!="won" || pushFrames.Any(f=>f.Name=="ApiCityWallNtf" && (int)f.Fields["State"]! ==2 && (double)f.Fields["Speed"]! ==-2 &&
              (long)f.Fields["StateEndTime"]! ==ended.EndMs+1_800_000)),"defender-push-wall-burning-and-stock");
        // reports for both sides, exactly once
        service.SettlePvpFollowUps();service.SettlePvpFollowUps();
        Check(Mails(1,"local-pvp:"+ended.Id+":")==1 && Mails(2,"local-pvp:"+ended.Id+":")==1 && service.PvpBattle(ended.Id)!.ReportState=="sent","reports-for-attacker-and-defender-once");
        var atkReport=Report(protocol,mailWire,mail,db,1,ended.Id);
        CheckReport(atkReport,1,ended,attackerSide:true,expectCt:1);
        var atkDamage=atkReport["Attacks"]!.AsObject().Single().Value!["Damage"]!;
        Check(atkDamage["BadHurt"]!.GetValue<long>()==0 && atkDamage["Death"]!.GetValue<long>()==mine.Dead.Values.Sum() && atkDamage["Death"]!.GetValue<long>()>0 &&
              atkReport["SOv"]!["Dead"]!.GetValue<long>()==mine.Dead.Values.Sum() && atkReport["SOv"]!["BadHurt"]!.GetValue<long>()==0,"attacker-report-shows-dead-not-severely-wounded");
        CheckReport(Report(protocol,mailWire,mail,db,2,ended.Id),2,ended,attackerSide:false,expectCt:3);
        // loot credited exactly once at home
        if(back.State=="returning")
        {
            var foodBefore=Res(1,"food");
            time.Set(back.LegEndMs+1);service.Advance();service.Advance();
            var mineLoot=loot.Where(n=>n!["march"]!.GetValue<long>()==attack.Id && n["res"]!.GetValue<int>()==1).Sum(n=>n!["amount"]!.GetValue<long>());
            Check(service.Get(attack.Id)!.State=="done" && Res(1,"food")==foodBefore+mineLoot && T1(1)==t1a-mine.Wounded.Values.Sum()-mine.Dead.Values.Sum(),"loot-and-survivors-credited-once");
            Check((long)Sql("SELECT count(*) FROM local_pvp_loot WHERE march_id=$1 AND credited_ms IS NULL",attack.Id)! ==0,"loot-rows-marked-credited");
        }
        Home(1);

        // ---- wall commands 1033/1034
        var burning=service.CityState(2).Burning;
        if(burning)
        {
            var gemsBefore=Res(2,"gems");
            var ext=Decode(protocol,pvpWire.Handle(Req(protocol,"ApiOutfireCityWallReq",new()),2,2).Bytes);
            Check(ext.Any(f=>f.Name=="ApiCommAck" && (int)f.Fields["Code"]! ==1) && Res(2,"gems")==gemsBefore-50 && !service.CityState(2).Burning &&
                  ext.Any(f=>f.Name=="ApiCityWallNtf" && (int)f.Fields["State"]! ==1),"extinguish-50-gems-1033");
        }
        Check((int)Decode(protocol,pvpWire.Handle(Req(protocol,"ApiOutfireCityWallReq",new()),2,2).Bytes).Single().Fields["Code"]! ==LocalMarchService.Forbidden,"extinguish-refused-when-not-burning");
        var damaged=service.CityState(2) is var cs && cs.Durability<cs.DurabilityMax;
        var rep=Decode(protocol,pvpWire.Handle(Req(protocol,"ApiRepairCityWallReq",new(){["CharId"]=castle2.CharId}),2,2).Bytes);
        if(damaged)
        {
            var repAgain=Decode(protocol,pvpWire.Handle(Req(protocol,"ApiRepairCityWallReq",new(){["CharId"]=castle2.CharId}),2,2).Bytes).Single();
            Check(rep.Any(f=>f.Name=="ApiCommAck" && (int)f.Fields["Code"]! ==1) && rep.Any(f=>f.Name=="ApiCityWallNtf" && (long)f.Fields["RepairCDEndTime"]! ==time.Ms+1_800_000) &&
                  (int)repAgain.Fields["Code"]! ==LocalMarchService.RepairCityWallCd,"repair-plus-500-then-cooldown-174");
        }
        else Check((int)rep.Single().Fields["Code"]! ==LocalMarchService.Forbidden,"repair-refused-at-full-durability");

        // Explicit test balance on the clone (never a gameplay reward): fresh T1 troops for the next scenarios.
        Sql("UPDATE armies SET unit_count=unit_count+500 WHERE character_id IN (1,2) AND unit_id=1");
        // ---- A2: peace shield through the shared inventory blocks attacks
        var granted=rewards.Grant(2,2,"local-pvp-test","pvp-shield-fixture",[new LocalLoot(2,49,1)],meta:new{purpose="explicit-pvp-component-test"});
        Check(granted.Success,"shield-item-test-fixture");
        using var cities=new Rok.CityUpgradeV286.CityUpgradeStore(connection,recovered.CityUpgrades,power.ObserveCityUpgrade,time,speedups);
        var used=pvpWire.UseShield(Req(protocol,"ApiUseItemReq",new(){["Id"]=49,["Cnt"]=1L}),2,2,cities,Guid.NewGuid().ToString("N"));
        var shieldEnd=service.CityState(2).ShieldEndMs;
        Check(used.Denial is null && used.ItemEventId>0 && shieldEnd==time.Ms+28_800_000 &&
              Decode(protocol,used.After!).Any(f=>f.Name=="ApiShieldUpdateNtf" && (long)f.Fields["ShieldEndTime"]! ==shieldEnd),"shield-item-used-8h-shieldupdatentf-ms");
        Check((long)Sql("SELECT count(*) FROM local_pvp_shield_uses WHERE character_id=2")! ==1 &&
              (long)Sql("SELECT coalesce(item_count,0) FROM native_item_state WHERE character_id=2 AND item_id=49")! ==0,"shield-receipt-and-item-consumed");
        var blocked=Decode(protocol,wire.Handle(Req(protocol,"ApiDispatchTroopReq",Attack(10,castle2.CharId)),1,1,2).Bytes!).Single();
        Check((int)blocked.Fields["Code"]! ==LocalMarchService.CantAttackWithShield && Near(D(blocked.Fields,"Dst"),castle2.X,castle2.Y) && service.Active(1).Count==0,"attack-on-shield-5027-with-dst");
        world.PumpOnce();Drain(protocol,s2);
        Check(Decode(protocol,s1.CharReq(Req(protocol,"ApiCharReq",new(){["CharId"]=castle2.CharId}))).Single() is {Name:"ApiCharAck"} ca &&
              (long)D(ca.Fields,"Castle")["ShieldEndTime"]! ==shieldEnd,"castle-shows-shield-end-ms");
        // attacking breaks the own shield (char 2 attacks char 1)
        var cursorW=service.Watermark(2);
        var own=service.Dispatch(2,2,Fields(20,castle1.CharId));
        Check(own.Success && service.CityState(2).ShieldEndMs==0,"own-attack-breaks-shield");
        Check(service.WarfeverEnd(2)==time.Ms+60_000,"city-attack-starts-warfever-60s-hall-10");
        Check(Tx(db,(c,t)=>service.ShieldDenial(c,t,2,time.Ms))==LocalMarchService.WarfeverCantUseShield,"shield-refused-during-warfever-262");
        var buff=Decode(protocol,wire.Changes(2,cursorW).Bytes!).SingleOrDefault(f=>f.Name=="ApiBuffNtf")?.Fields;
        Check(buff is not null && (string)buff["Key"]! =="warfever" && List(D(buff,"Buff"),"Nodes").Single() is var wn && (int)wn["Type"]! ==3000 &&
              (long)wn["Expire"]! ==(time.Ms+60_000)/1000 && Math.Abs((double)wn["Vf"]!-0.03)<1e-9,"warfever-buffntf-3000-expire-seconds");
        Decode(protocol,wire.Handle(Req(protocol,"ApiReceiveTroopReq",new(){["TroopId"]=own.March!.Id}),2,2,2).Bytes!);
        Check(service.PvpBattlesOf(own.March.Id).Single().State=="cancelled","recall-before-arrival-cancels-battle");
        Home(2);
        // core-100: the defender raises a peace shield while an attack marches -> on arrival no battle ("shielded"), the attacker goes home.
        time.Set(Math.Max(time.Ms,service.WarfeverEnd(2))+1);
        Check(rewards.Grant(2,2,"local-pvp-test","pvp-shield-fixture-2",[new LocalLoot(2,49,1)],meta:new{purpose="explicit-pvp-component-test"}).Success,"second-shield-item-test-fixture");
        var late=service.Dispatch(1,1,Fields(20,castle2.CharId));
        Check(late.Success && service.PvpBattlesOf(late.March!.Id).Single().State is not "cancelled","attack-marches-on-unshielded-city");
        var lateShield=pvpWire.UseShield(Req(protocol,"ApiUseItemReq",new(){["Id"]=49,["Cnt"]=1L}),2,2,cities,Guid.NewGuid().ToString("N"));
        Check(lateShield.Denial is null && service.CityState(2).ShieldEndMs>late.March.LegEndMs,"defender-shield-raised-during-the-march");
        time.Set(late.March.LegEndMs+1);service.Advance();
        Check(service.PvpBattlesOf(late.March.Id).Single().State=="cancelled" && service.Get(late.March.Id)!.State is "returning" or "done" &&
              service.CityState(2).ShieldEndMs>time.Ms,"arrival-at-shielded-city-ends-without-battle");
        Home(1);

        // ---- A3: field battle against a stationed march, A4: against a gatherer
        var stationPoint=(castle2.X+40,castle2.Y-40);
        var station=service.Dispatch(2,2,new Dictionary<string,object?>{["Heros"]=new List<object?>{new Dictionary<string,object?>{["HeroId"]=14,["Label"]=1}},
            ["Units"]=new List<object?>{new Dictionary<string,object?>{["UnitId"]=1,["Count"]=30L}},["TargetId"]=0L,["Dst"]=new Dictionary<string,object?>{["X"]=(float)stationPoint.Item1,["Y"]=(float)stationPoint.Item2}});
        time.Set(station.March!.LegEndMs+1);service.Advance();
        Check(service.Get(station.March.Id)!.State=="stationed","target-march-stationed");
        world.PumpOnce();
        var fieldAtk=service.Dispatch(1,1,Fields(80,station.March.Id));
        Check(fieldAtk.Success && service.PvpBattlesOf(fieldAtk.March!.Id).Single().Kind=="field","field-attack-dispatched");
        time.Set(fieldAtk.March.LegEndMs);service.Advance();
        var fb=service.PvpBattlesOf(fieldAtk.March.Id).Single();
        Check(fb.State=="fighting" && service.Get(station.March.Id)!.State=="fighting" && fb.DefenderMarch==station.March.Id,"field-battle-both-fighting");
        for(var i=0;i<40 && service.PvpBattlesOf(fieldAtk.March.Id).Single().State=="fighting";i++){time.Set(time.Ms+combatSettings.TickMs*10);service.Advance();}
        var fe=service.PvpBattlesOf(fieldAtk.March.Id).Single();
        Check(fe.State is "won" or "lost" or "retreated" && service.Get(station.March.Id)!.State is "returning" or "done" && service.Get(fieldAtk.March.Id)!.State is "returning" or "done",
            "field-battle-ends-both-go-home "+fe.State);
        service.SettlePvpFollowUps();
        Check(Mails(1,"local-pvp:"+fe.Id+":")==1 && Mails(2,"local-pvp:"+fe.Id+":")==1,"field-reports-both");
        Home(1);Home(2);
        // gatherer
        var fieldNode=service.SpawnFieldAt(castle1.X+30,castle1.Y-50,1,1); // near the attacker: the gatherer is still collecting on arrival
        Sql("UPDATE armies SET unit_count=unit_count+1000 WHERE character_id=2 AND unit_id=1"); // explicit test balance
        var gather=service.Dispatch(2,2,Fields(800,fieldNode.Id));
        Check(gather.Success,"gatherer-dispatched code="+gather.Code);
        time.Set(gather.March!.LegEndMs+1);service.Advance();
        Check(service.Get(gather.March.Id)!.State=="gathering","gatherer-on-field");
        var gOff=Decode(protocol,wire.Handle(Req(protocol,"ApiDispatchTroopReq",Attack(60,fieldNode.Id)),1,1,2).Bytes!).Single(f=>f.Name=="ApiDispatchTroopAck");
        Check((int)gOff.Fields["Code"]! ==1,"offensive-on-occupied-field-admitted");
        var gAtk=service.Active(1).Single();
        time.Set(gAtk.LegEndMs);service.Advance();
        var gb=service.PvpBattlesOf(gAtk.Id).Single();
        Check(gb.State=="fighting" && gb.DefenderMarch==gather.March.Id && service.Node(fieldNode.Id)?.OccupiedBy is null,"gatherer-leaves-field-and-fights");
        for(var i=0;i<40 && service.PvpBattlesOf(gAtk.Id).Single().State=="fighting";i++){time.Set(time.Ms+combatSettings.TickMs*10);service.Advance();}
        Check(service.PvpBattlesOf(gAtk.Id).Single().State!="fighting" && service.Get(gather.March.Id)!.State is "returning" or "done","gatherer-battle-ends");
        Home(1);Home(2);

        // ---- B: alliance (char 2 owner, char 1 member): same alliance cannot attack, garrison
        var allianceSettings=LocalGameRules.Current.Alliance??throw new InvalidDataException("alliance section required");
        var allianceRules=LocalAllianceRules.FromTables(n=>Table(n),allianceSettings);
        using var alliances=new LocalAllianceStore(connection,allianceRules,time);
        Sql("UPDATE resources SET amount=amount+10000 WHERE character_id=2 AND kind='gems'"); // explicit test balance
        var allianceId=alliances.Create(2,2,"Pvp Check","PVP","1",1,"",true,1,0).AllianceId;
        Check(allianceId>0 && alliances.Apply(1,1,allianceId,false).Code==1,"alliance-2-owner-1-member");
        var same=Decode(protocol,wire.Handle(Req(protocol,"ApiDispatchTroopReq",Attack(10,castle2.CharId)),1,1,2).Bytes!).Single(f=>f.Name=="ApiDispatchTroopAck");
        Check((int)same.Fields["Code"]! ==1 && service.Active(1).Single().Purpose=="reinforce","ally-city-target-becomes-reinforcement");
        var garrison=service.Active(1).Single();
        Check(Decode(protocol,pvpWire.Handle(Req(protocol,"ApiReinforceBriefReq",new(){["CharId"]=castle2.CharId}),1,1).Bytes).Single() is {Name:"ApiReinforceBriefAck"} brief &&
              (long)brief.Fields["ReinforceTroopLimit"]! ==150000 && (long)brief.Fields["TroopCnt"]! ==10 && (long)brief.Fields["CharId"]! ==castle2.CharId,"reinforce-brief-1172-fields");
        var noCenter=Decode(protocol,pvpWire.Handle(Req(protocol,"ApiReinforceBriefReq",new(){["CharId"]=castle1.CharId}),2,2).Bytes).Single();
        Check((long)noCenter.Fields["ReinforceTroopLimit"]! ==0,"reinforce-limit-0-without-alliance-center");
        var cursorG=service.Watermark(2);
        time.Set(garrison.LegEndMs);service.Advance();
        Check(service.Get(garrison.Id)!.State=="reinforcing" && world.Registry.Get(garrison.Id) is null,"garrison-arrives-inside-city");
        Check(service.Index(service.Get(garrison.Id)!,time.Ms)["State"] is int gs && gs==8,"garrison-index-state-reinforce-8");
        var list=Decode(protocol,pvpWire.Handle(Req(protocol,"ApiReinforceTroopReq",new()),2,2).Bytes).Single().Fields;
        Check((long)list["TroopLimit"]! ==150000 && List(list,"Troops").Single()["TroopId"] is long tid && tid==garrison.Id && list.ContainsKey("MarchLimit"),"reinforce-troop-ack-1165-fields");
        Check(Decode(protocol,wire.Changes(2,cursorG).Bytes!).Any(f=>f.Name=="ApiBeReinforceNtf"),"be-reinforce-ntf-to-city-owner");
        Check(List(Decode(protocol,pvpWire.Handle(Req(protocol,"ApiReinforceHistoryReq",new()),2,2).Bytes).Single().Fields,"Historys").Count>=1,"reinforce-history-1167");
        var again=Decode(protocol,wire.Handle(Req(protocol,"ApiDispatchTroopReq",Attack(10,castle2.CharId)),1,1,2).Bytes!).Single();
        Check((int)again.Fields["Code"]! is LocalMarchService.HeroRepeatDispatch or LocalMarchService.ReinforceSameTarget,"second-reinforcement-refused");
        // owner sends the garrison home (1168)
        var out1168=Decode(protocol,pvpWire.Handle(Req(protocol,"ApiGetOutReinforceReq",new(){["TroopId"]=garrison.Id}),2,2).Bytes).Single();
        Check((int)out1168.Fields["Code"]! ==1 && service.Get(garrison.Id)!.State=="returning","get-out-reinforce-1168-sends-home");
        Home(1);

        // ---- C1: rally on a barbarian fort (captain 2, joiner 1), restart while preparing
        var fort=service.SpawnFortAt(castle2.X+90,castle2.Y+90,1);
        Check(world.Registry.Get(fort.Id) is {Kind:WorldObjectKind.Npc},"fort-in-register");
        var fsq=service.FortSquare(fort,time.Ms);
        Check((int)((Dictionary<string,object?>)fsq["NpcInfo"]!)["BType"]! ==2 && (int)((Dictionary<string,object?>)fsq["NpcInfo"]!)["NpcType"]! ==101,"fort-square-npcinfo-bfort-2-type-101");
        var search=Decode(protocol,combatWire.Handle(Req(protocol,"ApiSearchNPCReq",new(){["NpcType"]=2,["Level"]=1,["Value"]=1,["Nearby"]=true}),2,2)).Single();
        Check(List(search.Fields,"List").Any(h=>(long)h["CharId"]! ==fort.Id),"search-fort-1178-type-2");
        var direct=Decode(protocol,wire.Handle(Req(protocol,"ApiDispatchTroopReq",Attack(10,fort.Id)),2,2,2).Bytes!).Single();
        Check((int)direct.Fields["Code"]! ==LocalMarchService.TargetCannotAttack,"fort-direct-attack-134");
        Dictionary<string,object?> RallyReq(long count,long target,long prepare)=>new()
        {
            ["Heros"]=new object[]{new Dictionary<string,object?>{["HeroId"]=14,["Label"]=1,["Level"]=1}},
            ["Units"]=new object[]{new Dictionary<string,object?>{["UnitId"]=1,["Count"]=count}},["TargetId"]=target,["PrepareTime"]=prepare
        };
        var noCastle=Decode(protocol,pvpWire.Handle(Req(protocol,"ApiCreateRallyReq",RallyReq(50,fort.Id,300000)),2,2).Bytes).Single();
        Check(noCastle.Name=="ApiCommAck" && (int)noCastle.Fields["Code"]! ==LocalMarchService.RallyErr,"rally-needs-castle-building-184");
        service.EnablePvp(quick,mail);
        var badTime=Decode(protocol,pvpWire.Handle(Req(protocol,"ApiCreateRallyReq",RallyReq(50,fort.Id,1234)),2,2).Bytes).Single();
        Check((int)badTime.Fields["Code"]! ==LocalMarchService.BadParam,"rally-prepare-time-outside-client-table-refused");
        var apBefore=service.PveInfo(2).Ap;
        var cursorR1=service.Watermark(1);
        var created=Decode(protocol,pvpWire.Handle(Req(protocol,"ApiCreateRallyReq",RallyReq(50,fort.Id,300000)),2,2).Bytes);
        Check(created.Any(f=>f.Name=="ApiCommAck" && (int)f.Fields["Api"]! ==1100 && (int)f.Fields["Code"]! ==1),"create-rally-1100-commack-ok");
        var captain=service.Active(2).Single();
        var rally=service.Rally(captain.RallyId)!;
        Check(captain.State=="rallying" && rally.State=="preparing" && rally.PrepareEndMs==time.Ms+300000 && Math.Abs(service.PveInfo(2).Ap-(apBefore-150))<0.01,"rally-preparing-captain-waits-ap-150");
        Check(service.Index(captain,time.Ms)["State"] is int rs && rs==7 && world.Registry.Get(captain.Id) is null,"captain-index-state-rally-7-not-on-map");
        var listAck=Decode(protocol,pvpWire.Handle(Req(protocol,"ApiRallyListReq",new()),1,1).Bytes).Single();
        var mr=List(listAck.Fields,"RallyList").Single();
        CheckMapRally(mr,captain,fort.Id);
        Check(Decode(protocol,wire.Changes(1,cursorR1).Bytes!).Any(f=>f.Name=="ApiRallyUpdateNtf"),"rally-update-ntf-to-member");
        Check(Decode(protocol,pvpWire.Handle(Req(protocol,"ApiRallyPrecheckReq",new(){["TargetId"]=fort.Id}),1,1).Bytes).Single().Fields["Rallied"] is true,"rally-precheck-9998-rallied");
        var dupe=Decode(protocol,pvpWire.Handle(Req(protocol,"ApiCreateRallyReq",RallyReq(10,fort.Id,300000)),1,1).Bytes).Single();
        Check((int)dupe.Fields["Code"]! is LocalMarchService.RallyTargetExist,"second-rally-same-target-178");
        var join=Decode(protocol,pvpWire.Handle(Req(protocol,"ApiReinforceRallyReq",new(){["Heros"]=new object[]{new Dictionary<string,object?>{["HeroId"]=14,["Label"]=1}},
            ["Units"]=new object[]{new Dictionary<string,object?>{["UnitId"]=1,["Count"]=60L}},["RallyCaptain"]=castle2.CharId}),1,1).Bytes);
        Check(join.Any(f=>f.Name=="ApiReinforceRallyAck" && D(f.Fields,"Square")["Troops"] is not null),"join-rally-1109-square");
        var joiner=service.Active(1).Single();
        Check(joiner.Purpose=="rallyjoin" && joiner.RallyId==rally.Id && joiner.TargetId==castle2.CharId,"joiner-marches-to-captain-city");
        time.Set(joiner.LegEndMs);service.Advance();
        Check(service.Get(joiner.Id)!.State=="rallying","joiner-waits-in-captain-city");
        // restart: a new service instance launches the rally at PrepareEndTime
        using(var restarted=new LocalMarchService(connection,marchRules,world,protocol,mail,time,new Random(5)))
        {
            restarted.Initialize();restarted.EnableCombat(combat,rewards,hospital,commanders,mail);restarted.EnablePvp(quick,mail);
            time.Set(rally.PrepareEndMs);restarted.Advance();
            var launched=restarted.Rally(rally.Id)!;
            Check(launched.State=="marching" && restarted.Get(captain.Id) is {State:"moving",Purpose:"rally"},"rally-launches-after-restart");
            var sq=world.Registry.Get(captain.Id);
            Check(sq is not null && JsonNode.Parse(sq.PayloadJson)!["fields"]!["IsRally"]!.GetValue<bool>() && JsonNode.Parse(sq.PayloadJson)!["fields"]!["Troops"]!.AsArray().Count==2,"rally-square-on-map-isrally-two-troops");
            Check(Decode(protocol,pvpWire.Handle(Req(protocol,"ApiRallyListReq",new()),1,1).Bytes).Single() is var l2 && List(l2.Fields,"RallyList").Single() is var m2 &&
                  m2.ContainsKey("Square") && List(m2,"Troops").Count==0 && List(D(m2,"Square"),"Troops").Count==2 && RallyReachComponentChecks.RallyUnits(m2)==50+60,
                  "rally-list-marching-members-only-in-square-units-counted-once");
            time.Set(restarted.Get(captain.Id)!.LegEndMs);restarted.Advance();
            var rb=restarted.PvpBattlesOf(captain.Id).Single();
            Check(rb.Kind=="fort" && rb.State=="fighting" && rb.Atk.Count==2 && rb.Def.Single().Kind=="npc","fort-battle-two-attackers");
            for(var i=0;i<20 && restarted.PvpBattlesOf(captain.Id).Single().State=="fighting";i++){time.Set(time.Ms+combatSettings.TickMs*10);restarted.Advance();}
            var re=restarted.PvpBattlesOf(captain.Id).Single();
            Check(re.State is "won" or "lost" or "retreated" && restarted.Rally(rally.Id)!.State=="done","fort-rally-ends "+re.State);
            Check(restarted.Get(captain.Id)!.State is "returning" or "done" && restarted.Get(joiner.Id)!.State is "returning" or "done","rally-members-go-home-individually");
            Check(re.State=="won" || restarted.GetFort(fort.Id) is {State:"alive"},"fort-recovers-when-not-killed");
            restarted.SettlePvpFollowUps();
            Check(Mails(1,"local-pvp:"+re.Id+":")==1 && Mails(2,"local-pvp:"+re.Id+":")==1,"fort-rally-reports-both-members");
            var rep2=Report(protocol,mailWire,mail,db,2,re.Id);
            Check(rep2["SelfChar"]!["IsRally"]!.GetValue<bool>() && rep2["Attacks"]!.AsObject().Single().Value!["CIdt"]!["PId"]!.GetValue<long>()==-2,"fort-rally-report-selfchar-israllly-enemy-npc");
            // Clienttest rallyint-001 (BattleReport.lua:637): every commander of both members' reports resolves in hero_Hero,
            // the fort leader is hero_Hero[10021] = HeroID 2 / Star 1, and the PvE path classification holds.
            foreach(var (who,fortRep) in new[]{(2L,rep2),(1L,Report(protocol,mailWire,mail,db,1,re.Id))})
            {
                var unresolved=LocalCombatComponentChecks.UnresolvedReportHeroes(combat.HeroConfigs,fortRep);
                var enemy=fortRep["Attacks"]!.AsObject().Single().Value!["CIdt"]!;
                Check(unresolved.Length==0 && enemy["HId"]!.GetValue<int>()==2 && enemy["HSt"]!.GetValue<int>()==1,
                    $"fort-rally-report-hero-configs-resolve c={who} {string.Join(",",unresolved)}");
                var (unclassified,missing,present)=LocalCombatComponentChecks.ReportPathViolations(fortRep);
                Check(unclassified.Length+missing.Length+present.Length==0,$"fort-rally-report-client-paths c={who} missing={string.Join(",",missing)} present={string.Join(",",present)}");
            }
        }
        Home(1);Home(2);
        // cancel ntf after the rally ended
        var cursorEnd=service.Watermark(1);
        Check(service.Rally(rally.Id)!.State=="done","rally-done");

        // ---- C2: captain rally on a city (char 1 leaves the alliance), cancel and recall rules
        Check(alliances.Quit(1,1,allianceId).Code==1,"char1-leaves-alliance");
        var cityRally=Decode(protocol,pvpWire.Handle(Req(protocol,"ApiCreateRallyReq",RallyReq(40,castle1.CharId,300000)),2,2).Bytes).Single(f=>f.Name=="ApiCommAck");
        Check((int)cityRally.Fields["Code"]! ==1,"rally-on-enemy-city-created");
        var cap2=service.Active(2).Single();
        var against=Decode(protocol,pvpWire.Handle(Req(protocol,"ApiRallyListReq",new()),1,1).Bytes).Single();
        Check(List(against.Fields,"BeRallyList").Count==1 && List(against.Fields,"RallyList").Count==0,"target-sees-be-rally-list");
        var cancel=Decode(protocol,pvpWire.Handle(Req(protocol,"ApiCancelRallyReq",new()),2,2).Bytes).Single();
        Check((int)cancel.Fields["Code"]! ==1 && service.Rally(cap2.RallyId)!.State=="cancelled" && service.Get(cap2.Id)!.State is "returning" or "done","cancel-rally-1103");
        var cursorC=service.Watermark(1);
        Home(2);
        var r2=Decode(protocol,pvpWire.Handle(Req(protocol,"ApiCreateRallyReq",RallyReq(40,castle1.CharId,300000)),2,2).Bytes).Single(f=>f.Name=="ApiCommAck");
        var cap3=service.Active(2).Single();var rally3=service.Rally(cap3.RallyId)!;
        Check((int)r2.Fields["Code"]! ==1,"second-city-rally-created");
        Check(Decode(protocol,wire.Changes(1,cursorC).Bytes!).Any(f=>f.Name=="ApiBeRallyUpdateNtf"),"be-rally-update-ntf-to-target");
        var food1b=Res(1,"food");
        time.Set(rally3.PrepareEndMs);service.Advance();
        Check(service.Rally(rally3.Id)!.State=="marching","city-rally-marching");
        time.Set(service.Get(cap3.Id)!.LegEndMs);service.Advance();
        for(var i=0;i<20 && service.PvpBattlesOf(cap3.Id).Single().State=="fighting";i++){time.Set(time.Ms+combatSettings.TickMs*10);service.Advance();}
        var cb=service.PvpBattlesOf(cap3.Id).Single();
        Check(cb.Kind=="castle" && cb.RallyId==rally3.Id && cb.State is "won" or "lost" or "retreated","city-rally-battle "+cb.State);
        service.SettlePvpFollowUps();
        var defReport=Report(protocol,mailWire,mail,db,1,cb.Id);
        Check(defReport["Attacks"]!.AsObject().Single().Value!["CIdt"]!["IsRally"]!.GetValue<bool>() && defReport["SelfChar"]!["CT"]!.GetValue<int>()==3,"city-rally-defender-report-enemy-isrally");
        Check(Decode(protocol,wire.Changes(1,cursorC).Bytes!).Any(f=>f.Name=="ApiRallyCancelNtf"),"rally-cancel-ntf-after-end");
        Home(2);

        // ---- exactly-once / idempotency
        var credited=(long)Sql("SELECT count(*) FROM local_pvp_loot WHERE credited_ms IS NOT NULL")!;
        service.Advance();service.SettlePvpFollowUps();service.SettlePvpFollowUps();
        Check((long)Sql("SELECT count(*) FROM local_pvp_loot WHERE credited_ms IS NOT NULL")! ==credited &&
              (long)Sql("SELECT count(*) FROM local_pvp_battles WHERE report_state='pending'")! ==0,"no-double-booking-after-repeated-advance");
        Check((long)Sql("SELECT count(*) FROM local_pvp_battles WHERE state IN ('marching','fighting')")! ==0 &&
              (long)Sql("SELECT count(*) FROM local_pvp_rallies WHERE state IN ('preparing','marching','fighting')")! ==0 &&
              (long)Sql("SELECT count(*) FROM local_marches WHERE state<>'done'")! ==0,"final-consistency");
        // switch off: foreign city target as before (237)
        using(var plain=new LocalMarchService(connection,marchRules,world,protocol,mail,time,new Random(3)))
        {
            plain.Initialize();plain.EnableCombat(combat,rewards,hospital,commanders,mail);
            world.CastleDecorator=null;world.ShieldEnd=null;
            Check(plain.Dispatch(1,1,Fields(5,castle2.CharId)).Code==LocalMarchService.CannotMoveToTarget,"pvp-disabled-city-target-237");
        }
        world.Close(s1);world.Close(s2);
        Console.WriteLine("PVP_COMPONENT_CHECKS_PASSED="+_passed);
    }
    private static int Tx(NpgsqlConnection db,Func<NpgsqlConnection,NpgsqlTransaction,int> f){using var tx=db.BeginTransaction();var r=f(db,tx);tx.Rollback();return r;}

    // MapRally fields read by RallyHandler.BuildRally (50) / BuildRallyTargetInfo (49).
    private static void CheckMapRally(IReadOnlyDictionary<string,object?> r,LocalMarch captain,long target)
    {
        Check(r["Captain"] is long c && c==1_000_000+captain.Character && r["CaptainName"] is string && D(r,"CaptainPos").ContainsKey("X") && r["CaptainCharId"] is long &&
              r["CaptainAsAbbr"] is string && r["CaptainAvatar"] is string && r["PrepareStartTime"] is long && r["PrepareEndTime"] is long && r["MarchStartTime"] is long &&
              r["TroopLimit"] is long && r["MarchLimit"] is int,"maprally-required-fields");
        var t=D(r,"TargetInfo");
        Check(t["TargetId"] is long id && id==target && t.ContainsKey("Type") && D(t,"Pos").ContainsKey("X") && t["IsNPC"] is true && D(t,"NpcInfo")["NpcType"] is int,"maprally-targetinfo-fields");
        Check(List(r,"Troops").Single()["TroopId"] is long tr && tr==captain.Id,"maprally-captain-troop");
    }
    // Lua-required report fields (BattleReport.ls 3/4/27/28/38, MailHelper 22/23, mail list 36).
    private static JsonObject Report(VersionedProtocolAdapter protocol,LocalMailWire wire,LocalMailStore mail,NpgsqlConnection db,long character,long battle)
    {
        var id=(long)WorldObjectRegistry.Scalar(db,null,"SELECT id FROM local_mails WHERE character_id=$1 AND dedupe_key=$2",character,"local-pvp:"+battle+":"+character)!;
        var entity=mail.Page(character,"Report",0,200).Mails.Single(m=>m.Id==id);
        var decoded=protocol.DecodePayload("MailEntity",protocol.Encode("MailEntity",wire.Entity(entity)));
        Check((string)decoded["Type"]! =="Battle" && (string)decoded["Box"]! =="Report","pvp-report-mail-entity-battle c="+character);
        return JsonNode.Parse(Encoding.UTF8.GetString((byte[])decoded["Body"]!))!.AsObject();
    }
    private static void CheckReport(JsonObject c,long character,LocalPvpBattle b,bool attackerSide,int expectCt)
    {
        bool Num(JsonNode? n)=>n is JsonValue v && v.TryGetValue<double>(out _);
        var self=c["SelfChar"]!.AsObject();
        Check(new[]{"Bts","Ets","Btk"}.All(k=>Num(c[k])) && new[]{"PId","CT","CtId","HId","HLv","HSt","HId2","HLv2","HSt2","AId"}.All(k=>Num(self[k])) &&
              self["CT"]!.GetValue<int>()==expectCt && self["CastlePos"]?["X"] is not null,"pvp-report-selfchar c="+character);
        var a=c["Attacks"]!.AsObject().Single().Value!.AsObject();var id=a["CIdt"]!.AsObject();
        Check(id["PId"]!.GetValue<long>()!=-2 && Num(id["CT"]) && Num(id["CtId"]) && Num(id["HId"]) && id["PName"] is JsonValue,"pvp-report-enemy-player-identity c="+character);
        var stat=new[]{"Max","Cnt","Death","BadHurt","Hurt","Healing","Power","KillScore","Contribute","InitMax","Gt","RetreatCnt","WarExploits","BadReduceCnt","DeadReduceCnt","UnitStifleBadHurtReduceCnt"};
        Check(stat.All(k=>Num(a["Damage"]![k]) && Num(a["Kill"]![k])) && a["SelfRobRess"] is JsonArray && a["OppsitRobRess"] is JsonArray,"pvp-report-damage-kill-rob c="+character);
        var won=attackerSide?b.State=="won":b.State!="won";
        Check(a["Def"]!.GetValue<int>()==(won?2:1) && c["Samples"]!.AsArray().Count==2,"pvp-report-result c="+character);
        Check(new[]{"Max","Cnt","Dead","BadHurt","Hurt","KillScore"}.All(k=>Num(c["SOv"]![k]) && Num(c["OOv"]![k])),"pvp-report-overview c="+character);
    }
    private static Dictionary<string,object?> Fields(long count,long target)=>new()
    {
        ["Heros"]=new List<object?>{new Dictionary<string,object?>{["HeroId"]=14,["Label"]=1}},
        ["Units"]=new List<object?>{new Dictionary<string,object?>{["UnitId"]=1,["Count"]=count}},["TargetId"]=target,["Dst"]=new Dictionary<string,object?>{["X"]=0f,["Y"]=0f}
    };
    private static bool Near(IReadOnlyDictionary<string,object?> p,double x,double y)=>Math.Abs((float)p["X"]!-(float)x)<0.01 && Math.Abs((float)p["Y"]!-(float)y)<0.01;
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
    private static VersionedProtocolAdapter.GatewayFrame View(double x,double y)=>new(1004,"ApiUpdateViewReq",
        new Dictionary<string,object?>{["Pos"]=new Dictionary<string,object?>{["X"]=(float)x,["Y"]=(float)y},["Level"]=1});
    private static List<Decoded> Decode(VersionedProtocolAdapter protocol,byte[] bytes)
    {
        var list=new List<Decoded>();
        for(var offset=0;offset<bytes.Length;)
        {
            if(!protocol.TryDecodeFrame(bytes.AsSpan(offset),out var frame,out var used) || frame is null || used<=0)throw new InvalidDataException("Undecodable pvp frame");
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
