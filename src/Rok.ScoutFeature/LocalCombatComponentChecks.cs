using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Npgsql;
using Rok.Persistence;
using Rok.PowerV131;
using Rok.ProtocolInputs;

// Real-database component checks for local-combat-v1 (WP-5/6/7) with characters
// 1 and 2 on an owned disposable rok_dgwt_* clone (scripts/Test-LocalCombat.ps1).
// Every answer the client reads is encoded and decoded with the original
// protocol schema and its Lua-required fields are asserted. No client, no socket.
public static class LocalCombatComponentChecks
{
    private const string ProtectedParent="rok_dgwt_7ef75904134f4c14a5c74f689ded7ef3";
    private static int _passed;
    private static void Check(bool ok,string name)
    {
        if(!ok)throw new InvalidOperationException("COMBAT_CHECK_FAILED "+name);
        _passed++;Console.WriteLine("COMBAT_CHECK_OK "+name);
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
        var combatSettings=LocalCombatSettings.Load(configPath)??throw new InvalidDataException("combat must be enabled in the checked config");
        var marchSettings=LocalMarchSettings.Load(configPath)??throw new InvalidDataException("marches must be enabled");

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
        var rules=LocalCombatRules.FromTables(Table,combatSettings);
        LocalWorldPve.ExtendCombat(rules,Table); // local-world-pve-v1 (worldPve.eventBarbarians)
        using var rewards=new LocalRewardGranter(connection,rules.Items.Contains,speedups.Inventory,time);
        using var service=new LocalMarchService(connection,marchRules,world,protocol,mail,time,new Random(11));
        service.Initialize();
        service.EnableCombat(rules,rewards,hospital,commanders,mail);service.EnableCombat(rules,rewards,hospital,commanders,mail);
        Check(true,"schema-idempotent");
        var wire=new LocalMarchWire(service);var combatWire=new LocalCombatWire(service);
        using var db=new NpgsqlConnection(connection);db.Open();
        object? Sql(string sql,params object[] args)=>WorldObjectRegistry.Scalar(db,null,sql,args);
        long T1(long c)=>(long)Sql("SELECT unit_count FROM armies WHERE character_id=$1 AND unit_id=1",c)!;
        long Wounded(long c,int unit)=>Sql("SELECT wounded_count FROM local_wounded_units WHERE character_id=$1 AND unit_id=$2",c,unit) as long? ?? 0;
        long Item(long c,int id)=>Sql("SELECT item_count FROM native_item_state WHERE character_id=$1 AND item_id=$2",c,id) as long? ?? 0;

        // ---- original terms
        var l1=rules.Barbarians[1];
        Check(rules.Barbarians.Count==40 && l1.Id==1 && l1.CostAp==50 && l1.KillExp==100 && l1.KillReward==3001 && l1.Display==30010,"barbarian-rows-1-40-from-table");
        Check(l1.Units.Length==1 && l1.Units[0].UnitId==1 && l1.Units[0].Count==750 && Math.Abs(l1.Units[0].Atk-62*1.01)<1e-9 && l1.HeroId==2 && l1.HeroStar==1 && rules.HeroConfigs.Contains((2,1)),"level1-enemy-troops-750-t1-plus-1pct-leader-hero2");
        Check(rules.Barbarians[10].Units.Select(u=>u.UnitId).SequenceEqual([5,6,7]) && rules.Barbarians[10].TotalUnits==10000,"level10-enemy-troops-t2");
        Check(rules.MaxAp==1500 && rules.ApPerHour==100 && rules.RefreshSeconds==300,"gdconst-ap-and-refresh");
        Check(Math.Abs(rules.ApAt(1000,0,3_600_000)-1100)<1e-9 && rules.ApAt(1490,0,36_000_000)==1500 && rules.ApAt(1600,0,3_600_000)==1600,"ap-regeneration-client-formula");
        var dist=LocalCombatRules.Distribute(new Dictionary<int,long>{[1]=3,[2]=3,[3]=1},4);
        Check(dist.Values.Sum()==4 && dist[1]==2 && dist[2]==2 && dist[3]==0 && LocalCombatRules.Distribute(new Dictionary<int,long>{[1]=2,[5]=1},9).Values.Sum()==3,
            "loss-distribution-largest-remainder-capped");
        var lootA=rules.KillLoot(l1,42,rewards.Admitted);var lootB=rules.KillLoot(l1,42,rewards.Admitted);
        Check(lootA.Length==1 && lootA.SequenceEqual(lootB) && lootA[0].Type==2 && new[]{141,142,143,144,182}.Contains(lootA[0].SubType),"kill-reward-box-3001-deterministic");
        var loot3=rules.KillLoot(rules.Barbarians[3],42,rewards.Admitted);
        Check(loot3.Length==2 && loot3.All(l=>rules.DisplayRewards[rules.Barbarians[3].Display].Contains(l)),"kill-reward-display-picks-without-box");

        // ---- schema upgrade of local_marches
        Check(((string)Sql("SELECT pg_get_constraintdef(oid) FROM pg_constraint WHERE conrelid='local_marches'::regclass AND conname='local_marches_state_check'")!).Contains("fighting") &&
              ((string)Sql("SELECT pg_get_constraintdef(oid) FROM pg_constraint WHERE conrelid='local_marches'::regclass AND conname='local_marches_purpose_check'")!).Contains("attack"),"march-constraints-upgraded");

        // ---- WP-5 spawn around every castle
        var spawned=service.RefreshBarbarians(force:true);
        var castle1=world.Registry.Get(1_000_001)!;var castle2=world.Registry.Get(1_000_002)!;
        var live=service.LiveBarbarians();
        Check(spawned>0 && live.Count(b=>b.Origin=="castle:1000001")==combatSettings.PerCastle && live.Count(b=>b.Origin=="castle:1000001" && b.Level==1)>=1,"barbarians-around-castle1");
        Check(live.Where(b=>b.Origin.StartsWith("castle:")).All(b=>b.Level<=1+combatSettings.LevelsAboveUnlocked),"levels-near-castle-limited-by-unlock");
        Check(live.All(b=>world.Registry.Get(b.Id) is {Kind:WorldObjectKind.Npc}),"barbarians-in-register");
        Check(service.RefreshBarbarians(force:true)==0,"refresh-tops-up-only");
        var bar1=service.SpawnBarbarianAt(castle1.X+60,castle1.Y,1);
        var bar1Locked=service.SpawnBarbarianAt(castle1.X-60,castle1.Y+10,3);
        var bar2=service.SpawnBarbarianAt(castle2.X+60,castle2.Y,1);

        // ---- sessions: character 1 owner, character 2 viewer of castle 1
        LocalGatewayDispatcher Dispatcher(long a,long c)=>new(protocol,new PostgresNativeGameStore(connection,a,c),clock);
        var s1=world.Open(new PostgresNativeGameStore(connection,1,1),Dispatcher(1,1));
        var s2=world.Open(new PostgresNativeGameStore(connection,2,2),Dispatcher(2,2));
        s1.EnterWorldMap();s2.EnterWorldMap();
        var view1=Decode(protocol,s1.UpdateView(View(castle1.X,castle1.Y)));s2.UpdateView(View(castle1.X,castle1.Y));
        world.PumpOnce();Drain(protocol,s1);Drain(protocol,s2);
        var squares=List(view1.Single(f=>f.Name=="ApiWorldMapNtf").Fields,"Squares");
        var bsq=squares.SingleOrDefault(s=>(long)D(s,"Char")["Id"]! ==bar1.Id);
        Check(bsq is not null && (long)bsq["PlayerId"]! ==-2 && (int)D(bsq,"NpcInfo")["NpcType"]! ==1 && (int)D(bsq,"NpcInfo")["BType"]! ==1 &&
              (int)D(bsq,"NpcInfo")["DisappearTick"]! >clock.Tick && List(bsq,"Troops").Single()["TroopId"] is long,"barbarian-mapsquare-npc-fields");
        Check(Decode(protocol,s1.CharReq(Req(protocol,"ApiCharReq",new(){["CharId"]=bar1.Id}))).Single() is {Name:"ApiCharAck"} ca && (int)ca.Fields["CharType"]! ==1,"char-req-barbarian");

        // ---- PVE info 8030, search 1178
        var pve=Decode(protocol,combatWire.Handle(new(8030,"ApiPVEInfoReq",new Dictionary<string,object?>()),1,1));
        var info=pve.Single(f=>f.Name=="ApiPVEInfoNtf").Fields;
        Check((float)info["AP"]! ==1500 && (float)info["MaxAP"]! ==1500 && (float)info["APSpeed"]! ==100 && (int)info["BarLevel"]! ==1 && (long)info["LastSyncTimeStamp"]!>0 &&
              pve.Any(f=>f.Name=="ApiCommAck" && (int)f.Fields["Api"]! ==8030 && (int)f.Fields["Code"]! ==1),"pve-info-8031-and-commack");
        var search=Decode(protocol,combatWire.Handle(Req(protocol,"ApiSearchNPCReq",new(){["NpcType"]=1,["Level"]=1,["Value"]=1,["Nearby"]=true}),1,1)).Single();
        var hits=List(search.Fields,"List");
        var hitDistances=hits.Select(h=>WorldCastlePlacement.Distance((float)D(h,"Pos")["X"]!,(float)D(h,"Pos")["Y"]!,castle1.X,castle1.Y)).ToArray();
        Check(search.Name=="ApiSearchNPCAck" && hits.Any(h=>(long)h["CharId"]! ==bar1.Id) && hitDistances.Zip(hitDistances.Skip(1)).All(p=>p.First<=p.Second+0.01) &&
              hits.All(h=>service.GetBarbarian((long)h["CharId"]!) is {Level:1,State:"alive"}),"search-npc-level1-nearest-first");
        Check(List(Decode(protocol,combatWire.Handle(Req(protocol,"ApiSearchNPCReq",new(){["NpcType"]=2,["Level"]=1}),1,1)).Single().Fields,"List").Count==0,"search-fort-empty");

        // ---- dispatch rejections (exact client request shape; every ack carries Dst)
        Dictionary<string,object?> Attack(int hero,long count,long target,bool offensive=true)=>new()
        {
            ["Heros"]=new object[]{new Dictionary<string,object?>{["HeroId"]=hero,["Label"]=1,["Level"]=1}},
            ["Units"]=new object[]{new Dictionary<string,object?>{["UnitId"]=1,["Count"]=count}},["Dst"]=Pt(0,0),["TargetId"]=target,
            ["Offensive"]=offensive,["ObstacleMode"]=0,["Tactics"]=0,["ReinforceType"]=0,["AggressiveMove"]=false,["PowerEvaluation"]=0,["MoveBitFlag"]=0L
        };
        var locked=Decode(protocol,wire.Handle(Req(protocol,"ApiDispatchTroopReq",Attack(14,50,bar1Locked.Id)),1,1,2).Bytes!).Single();
        Check(locked.Name=="ApiDispatchTroopAck" && (int)locked.Fields["Code"]! ==LocalMarchService.PveLevelLimit && Near(D(locked.Fields,"Dst"),bar1Locked.X,bar1Locked.Y),"locked-level-1021-with-dst");
        var field=service.SpawnFieldAt(castle1.X+30,castle1.Y+90,1,1);
        var offField=Decode(protocol,wire.Handle(Req(protocol,"ApiDispatchTroopReq",Attack(14,50,field.Id)),1,1,2).Bytes!).Single();
        Check((int)offField.Fields["Code"]! ==LocalMarchService.CannotMoveToTarget && offField.Fields.ContainsKey("Dst"),"offensive-to-field-237");
        WorldObjectRegistry.Exec(db,null,"UPDATE local_combat_players SET ap=10,ap_ms=$1 WHERE character_id=1",time.Ms);
        var noAp=Decode(protocol,wire.Handle(Req(protocol,"ApiDispatchTroopReq",Attack(14,50,bar1.Id)),1,1,2).Bytes!).Single();
        Check((int)noAp.Fields["Code"]! ==LocalMarchService.PveApNotEnough && noAp.Fields.ContainsKey("Dst"),"ap-not-enough-1022");
        WorldObjectRegistry.Exec(db,null,"UPDATE local_combat_players SET ap=1500,ap_ms=$1 WHERE character_id=1",time.Ms);

        // ---- WP-6 attack: dispatch, arrival, ticks, victory
        var heroBefore=HeroDoc(db,1,14);
        var t1Before=T1(1);var woundedBefore=Wounded(1,1);
        var cursor=service.Watermark(1);
        var dispatch=wire.Handle(Req(protocol,"ApiDispatchTroopReq",Attack(14,100,bar1.Id)),1,1,2);
        var dframes=Decode(protocol,dispatch.Bytes!);var ack=dframes.Single(f=>f.Name=="ApiDispatchTroopAck").Fields;
        Check((int)ack["Code"]! ==1 && ack["Dst"] is IReadOnlyDictionary<string,object?> && List(D(ack,"Square"),"Troops").Single()["TroopId"] is long,"dispatch-attack-ack-dst-and-troop-id");
        var march=service.Active(1).Single();
        Check(march.Purpose=="attack" && march.TargetId==bar1.Id && T1(1)==t1Before-100 &&
              Math.Abs(WorldCastlePlacement.Distance(march.ToX,march.ToY,bar1.X,bar1.Y)-combatSettings.AttackDistance)<0.01,"attack-march-stops-short");
        Check(Math.Abs(service.PveInfo(1).Ap-1450)<0.01 && service.BattlesOf(march.Id).Single() is {State:"marching",ApState:"paid",ApCost:50},"ap-charged-battle-marching");
        var idx=List(dframes.Single(f=>f.Name=="ApiPlayerTroopIndexNtf").Fields,"List").Single();
        Check((long)D(idx,"Target")["CharId"]! ==bar1.Id && Convert.ToInt32(D(idx,"Target")["CharType"])==1,"index-target-barbarian");
        time.Set(march.LegEndMs);service.Advance();
        var fighting=service.Get(march.Id)!;var battle=service.BattlesOf(march.Id).Single();
        Check(fighting.State=="fighting" && battle.State=="fighting" && battle.ApState=="consumed" && service.GetBarbarian(bar1.Id)!.State=="fighting","battle-started-on-arrival");
        Check(service.Index(fighting,time.Ms)["State"] is int st && st==LocalCombatRules.TroopStateAttack,"index-state-attack-3");
        world.PumpOnce();
        var view2=Drain(protocol,s2);
        Check(view2.Any(f=>f.Name=="ApiSquareUpdateNtf" && (long)D(D(f.Fields,"Square"),"Char")["Id"]! ==bar1.Id && D(f.Fields,"Square")["IsFighting"] is true) &&
              view2.Any(f=>f.Name=="ApiSquareUpdateNtf" && (long)D(D(f.Fields,"Square"),"Char")["Id"]! ==march.Id && D(f.Fields,"Square")["IsFighting"] is true),"viewer-sees-both-squares-fighting");
        var second=Decode(protocol,wire.Handle(Req(protocol,"ApiDispatchTroopReq",Attack(14,10,bar1.Id)),2,2,2).Bytes!).Single(f=>f.Name=="ApiDispatchTroopAck");
        if(LocalWorldPveSettings.Current?.MultiAttack==true)
        {
            // local-world-pve-v1 multiAttack (Test-LocalWorldPve.ps1 checks the shared battle): accepted, recalled before arrival with AP refund.
            Check((int)second.Fields["Code"]! ==1 && service.Active(2).Count==1,"second-attacker-during-battle-accepted-multiattack");
            Decode(protocol,wire.Handle(Req(protocol,"ApiReceiveTroopReq",new(){["TroopId"]=service.Active(2).Single().Id}),2,2,2).Bytes!);
            Check(Math.Abs(service.PveInfo(2).Ap-1500)<0.01 && service.Active(2).All(m=>m.State=="returning"),"second-attacker-recalled-ap-refunded");
        }
        else
        Check((int)second.Fields["Code"]! ==LocalMarchService.TargetCannotAttack && Near(D(second.Fields,"Dst"),bar1.X,bar1.Y) && service.Active(2).Count==0 &&
              Math.Abs(service.PveInfo(2).Ap-1500)<0.01,"second-attacker-during-battle-134");
        // First tick: AttackNtf + SquareFightNtf to the owner and the viewer.
        time.Set(battle.NextTickMs);service.Advance();
        var tickFrames=Drain(protocol,s1);var viewerFrames=Drain(protocol,s2);
        var atk=tickFrames.FirstOrDefault(f=>f.Name=="ApiAttackNtf")?.Fields;
        Check(atk is not null && (long)atk["Attacker"]! ==march.Id && (long)atk["Defender"]! ==bar1.Id && atk["Damage"] is int dmg && dmg>0 && atk["CounterDamage"] is int &&
              atk["Tick"] is int && atk.ContainsKey("Pos") && atk.ContainsKey("AtkPos"),
              "attack-ntf-1016-fields "+(atk is null?"none":string.Join(",",atk.Select(p=>p.Key+"="+p.Value))));
        var fights=tickFrames.Where(f=>f.Name=="ApiSquareFightNtf").Select(f=>f.Fields).ToArray();
        Check(fights.Length==2 && fights.All(f=>f["CharId"] is long && D(D(f,"FightInfo"),"Rage").ContainsKey("Max") && f["Radius"] is float && f.ContainsKey("Pos") && f.ContainsKey("Dir") &&
              f["CaptainTroopId"] is long && List(f,"Troops").Single()["Id"] is long && List(List(f,"Troops").Single(),"Units").Count>0 && f["Tick"] is int),"square-fight-ntf-1082-fields");
        Check(viewerFrames.Any(f=>f.Name=="ApiAttackNtf"),"viewer-receives-attack-ntf");
        var afterTick=service.BattlesOf(march.Id).Single();
        Check(afterTick.Ticks==1 && afterTick.BarUnits.Values.Sum()==750-(int)atk["Damage"]! && afterTick.PlayerUnits.Values.Sum()+afterTick.PlayerWounded.Values.Sum()==100,"tick-persisted-units-conserved");
        // Deterministic replay of the own formula, then run the battle to its end (catch-up allowed).
        var heroLevel=march.Heroes.Single(h=>h.Label==1).Level;
        var expected=Simulate(rules,l1,new Dictionary<int,long>{[1]=100},heroLevel);
        // local-combat-skills-v1 (combat.skills on): the battle additionally runs rage, casts and passives/talents of the march
        // commander and the barbarian leader, so the expectation is the shared engine replay with the inputs TickOnce reads
        // (LocalCombatBonusAbCheck.Simulate = LocalCombatRules.Step). The independent formula above must still equal that
        // engine with skills held off, so the skill-free part stays checked against the documented formula.
        var formulaHolds=true;
        if(rules.Skills is { } skillRules)
        {
            var cityBuffs=rules.CombatBuffs(db,null,1);
            var formation=LocalFormationCombat.Current?.Read(db,null,1,march.Heroes.Single(h=>h.Label==1).HeroId);
            var loadout=skillRules.Read(db,null,1,march.Heroes.Single(h=>h.Label==1).HeroId,march.Heroes.FirstOrDefault(h=>h.Label==2)?.HeroId??0);
            var engineOff=LocalCombatBonusAbCheck.Simulate(rules,l1,new Dictionary<int,long>{[1]=100},heroLevel,cityBuffs,formation,null,withSkills:false);
            formulaHolds=cityBuffs.Count>0 || formation is {IsEmpty:false} ||
                (engineOff.Outcome==expected.Outcome && engineOff.Ticks==expected.Ticks && engineOff.Survivors==expected.Survivors && engineOff.Wounded==expected.Losses);
            var engine=LocalCombatBonusAbCheck.Simulate(rules,l1,new Dictionary<int,long>{[1]=100},heroLevel,cityBuffs,formation,loadout);
            Console.WriteLine($"COMBAT_SKILLS_EXPECTATION formula={expected} engineOff={engineOff with{Skills=null}} engine={engine with{Skills=null}} casts=[{engine.Casts}]");
            expected=new(engine.Outcome,engine.Ticks,engine.Survivors,engine.Wounded);
        }
        var itemBefore=new[]{141,142,143,144,182}.ToDictionary(id=>id,id=>Item(1,id));
        service.BattleReportSkinOf=c=>c==1?77000:0; // local-battle-report-skin-v1: character 1 wears battle-report skin 77000 (test hook)
        var giftHook=new List<(long Character,int Level,string Key)>(); // local-alliance-ext-v1: barbarian gift hook (recorder)
        var oldGiftHook=LocalAllianceHooks.BarbarianKilled;
        LocalAllianceHooks.BarbarianKilled=(c,l,k)=>{giftHook.Add((c,l,k));return 0;};
        for(var i=0;i<40 && service.BattlesOf(march.Id).Single().State=="fighting";i++){time.Set(time.Ms+combatSettings.TickMs*10);service.Advance();}
        var ended=service.BattlesOf(march.Id).Single();
        LocalAllianceHooks.BarbarianKilled=oldGiftHook;
        Check(ended.State!="won" || giftHook.Count==1 && giftHook[0]==(1L,ended.Level,ended.Id.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            $"barbarian-kill-calls-alliance-gift-hook-once (calls={giftHook.Count}, key=battle id)");
        Check(formulaHolds && ended.State==expected.Outcome && ended.Ticks==expected.Ticks && ended.PlayerUnits.Values.Sum()==expected.Survivors &&
              ended.PlayerWounded.Values.Sum()+ended.PlayerDead.Values.Sum()==expected.Losses,$"battle-matches-own-formula outcome={ended.State} ticks={ended.Ticks} survivors={ended.PlayerUnits.Values.Sum()}");
        Check(ended.State=="won" && ended.EndMs==ended.StartMs+(long)ended.Ticks*combatSettings.TickMs,"victory-at-scheduled-tick");
        var endFrames=Drain(protocol,s1);var endViewer=Drain(protocol,s2);
        Check(endFrames.Concat(endViewer).Any(f=>f.Name=="ApiCharDisappearNtf" && (long)f.Fields["CharId"]! ==bar1.Id && f.Fields["Dead"] is true && f.Fields["SquareBeKilled"] is true),"barbarian-disappears-dead");
        var killed=ended.BarStart.Values.Sum()-ended.BarUnits.Values.Sum();
        bool Live(Decoded f)=>f.Name=="ApiLiveBattleReportNtf" && Convert.ToInt64(f.Fields["CharId"])==march.Id && Convert.ToInt32(f.Fields["SkinId"])==77000 &&
            Convert.ToInt32(f.Fields["EvaluationId"])==LocalMarchService.BattleReportEvaluation(1,killed);
        Check(endFrames.Count(Live)==1 && endViewer.Count(Live)==1 && LocalMarchService.BattleReportEvaluation(1,killed)==(killed<=500?5:4),
            "won-battle-sends-1015-with-skin-and-evaluation (owner and viewer, killed "+killed+")");
        service.BattleReportSkinOf=null;
        Check(LocalMarchService.BattleReportEvaluation(1,0)==5 && LocalMarchService.BattleReportEvaluation(1,501)==4 && LocalMarchService.BattleReportEvaluation(1,100_001)==1 &&
              LocalMarchService.BattleReportEvaluation(2,400_000)==10 && LocalMarchService.BattleReportEvaluation(2,5_000_001)==6,"battlereport-evaluation-rows-by-kill-points");
        Check(service.GetBarbarian(bar1.Id)!.State=="dead" && world.Registry.Get(bar1.Id) is null,"barbarian-removed-from-register");
        var back=service.Get(march.Id)!;
        Check(back.State=="returning" && back.Units.Sum(u=>u.Count)==ended.PlayerUnits.Values.Sum(),"survivors-return");
        Check(Wounded(1,1)==woundedBefore+ended.PlayerWounded.Values.Sum() && ended.PlayerWounded.Values.Sum()>0,"wounded-in-hospital");
        Check(service.PveInfo(1).BarLevel==2 && (long)Sql("SELECT kills FROM local_combat_players WHERE character_id=1")! ==1,"bar-level-2-unlocked");

        // ---- follow-ups: reward, commander experience, report mail (each once)
        service.SettleCombatFollowUps(); // Advance() already ran the follow-ups once; this pass must be a no-op.
        var settled=service.BattlesOf(march.Id).Single();
        Check(settled.RewardState=="granted" && settled.RewardLoot.Length>0 && settled.RewardLoot.All(l=>l.Type==2 && itemBefore.ContainsKey(l.SubType)),"kill-reward-granted-from-box-3001");
        Check(settled.RewardLoot.All(l=>Item(1,l.SubType)==itemBefore[l.SubType]+l.Value) &&
              (long)Sql("SELECT count(*) FROM local_reward_ledger WHERE character_id=1 AND source='local-combat' AND grant_key=$1","barbarian:"+settled.Id)! ==1,"reward-items-and-ledger-once");
        var heroAfter=HeroDoc(db,1,14);
        var gained=JsonNode.Parse((string)Sql("SELECT result::text FROM local_commander_ops WHERE character_id=1 AND operation='barbarian-kill-exp' AND operation_key=$1","local-combat-exp-"+settled.Id)!)!["Ack"]!["Heroes"]!.AsArray();
        Check(settled.ExpState=="granted" && settled.ExpAmount==100 && heroAfter is not null && (gained.Count==0 ||
              heroAfter["Level"]!.GetValue<int>()>(heroBefore?["Level"]?.GetValue<int>()??0) || heroAfter["Exp"]!.GetValue<long>()>(heroBefore?["Exp"]?.GetValue<long>()??0)),
              "commander-kill-exp gained="+gained.Count);
        Check(settled.ReportState=="sent" && settled.ReportMailId is long,"report-mail-sent");
        Check(service.SettleCombatFollowUps()==0 && (long)Sql("SELECT count(*) FROM local_mails WHERE character_id=1 AND mail_type='Battle'")! ==1,"follow-ups-once");
        // ---- WP-7 report body as the client reads it
        var mailEntity=mail.Page(1,"Report",0,50).Mails.Single(m=>m.Type=="Battle");
        var entity=mailWire.Entity(mailEntity);
        var encoded=protocol.DecodePayload("MailEntity",protocol.Encode("MailEntity",entity));
        Check((string)encoded["Type"]! =="Battle" && (string)encoded["Box"]! =="Report" && encoded["Body"] is byte[],"mail-entity-battle-report-box");
        var content=JsonNode.Parse(Encoding.UTF8.GetString((byte[])encoded["Body"]!))!.AsObject();
        CheckReport(rules,content,settled,l1,expectWin:true,expectExp:100);
        // ---- owner pushes: index, PVE info (BarLevel 2), kill reward, commander update, troop/resource resync
        var changes=wire.Changes(1,cursor);
        var push=Decode(protocol,changes.Bytes!);
        Check(changes.StockChanged && push.Any(f=>f.Name=="ApiPVEInfoNtf" && (int)f.Fields["BarLevel"]! ==2),"push-pve-info-bar-level");
        var kill=push.SingleOrDefault(f=>f.Name=="ApiBarKillRewardNtf")?.Fields;
        Check(kill is not null && (long)kill["CharId"]! ==bar1.Id && (int)kill["CfgId"]! ==1 && kill["Pos"] is IReadOnlyDictionary<string,object?> &&
              List(kill,"Loots").Count==settled.RewardLoot.Length && List(kill,"Loots").All(l=>l["Type"] is int && l["SubType"] is int && l["Value"] is long),
              "bar-kill-reward-ntf-7602-fields "+(kill is null?"none":string.Join(",",kill.Keys)));
        Check(push.Any(f=>f.Name=="ApiHeroUpdateNtf"),"push-hero-update");
        // ---- quest condition 1 (AttackBarbarian)
        if(LocalGameRules.Current.Quests is { } questSettings)
        {
            using var quests=new LocalQuestStore(connection,LocalQuestRules.FromTables(Table,questSettings),speedups);
            var q=quests.Read(1,1);
            Check(q.Normal.Any(v=>v.Id==6001 && v.Stat>=2 && v.CurrentParam==1),"quest-6001-defeat-barbarian-achieved");
        }
        // ---- home: survivors back in stock exactly once
        time.Set(back.LegEndMs+1);service.Advance();service.Advance();
        Check(service.Get(march.Id)!.State=="done" && T1(1)==t1Before-ended.PlayerWounded.Values.Sum()-ended.PlayerDead.Values.Sum(),"survivors-credited-once");

        // ---- recall before the battle: AP refunded
        var bar1b=service.SpawnBarbarianAt(castle1.X+40,castle1.Y-80,2);
        var apPre=service.PveInfo(1).Ap;
        var r1=service.Dispatch(1,1,Fields(14,20,bar1b.Id));
        Check(r1.Success && Math.Abs(service.PveInfo(1).Ap-(apPre-50))<0.01,"level2-attack-charged-after-unlock");
        var apBeforeRecall=service.PveInfo(1).Ap;
        Decode(protocol,wire.Handle(Req(protocol,"ApiReceiveTroopReq",new(){["TroopId"]=r1.March!.Id}),1,1,2).Bytes!);
        Check(service.BattlesOf(r1.March.Id).Single() is {State:"cancelled",ApState:"refunded"} && service.PveInfo(1).Ap>=apBeforeRecall+49.9 && service.Get(r1.March.Id)!.State=="returning","recall-before-battle-refunds-ap");
        time.Set(service.Get(r1.March.Id)!.LegEndMs+1);service.Advance();
        // ---- retreat during the battle (recall 1014): survivors return, barbarian recovers
        var r2=service.Dispatch(1,1,Fields(14,40,bar1b.Id));
        time.Set(r2.March!.LegEndMs);service.Advance();
        var b2=service.BattlesOf(r2.March.Id).Single();
        time.Set(b2.NextTickMs+combatSettings.TickMs);service.Advance();
        var recall=Decode(protocol,wire.Handle(Req(protocol,"ApiReceiveTroopReq",new(){["TroopId"]=r2.March.Id}),1,1,2).Bytes!);
        var retreated=service.BattlesOf(r2.March.Id).Single();
        Check(recall.Any(f=>f.Name=="ApiCommAck" && (int)f.Fields["Code"]! ==1) && retreated.State=="retreated" && retreated.Ticks>=1 &&
              service.Get(r2.March.Id)!.State=="returning" && service.GetBarbarian(bar1b.Id) is {State:"alive"} rb && rb.Units.SequenceEqual(rb.MaxUnits),"retreat-recall-barbarian-recovers");
        service.SettleCombatFollowUps();
        var retreatReport=service.BattlesOf(r2.March.Id).Single();
        Check(retreatReport is {RewardState:"skipped",ExpState:"skipped",ReportState:"sent"},"retreat-no-reward-report-sent");
        CheckReport(rules,JsonNode.Parse(Encoding.UTF8.GetString((byte[])protocol.DecodePayload("MailEntity",protocol.Encode("MailEntity",
            mailWire.Entity(mail.Page(1,"Report",0,50).Mails.Single(m=>m.Id==retreatReport.ReportMailId))))["Body"]!))!.AsObject(),retreatReport,rules.Barbarians[2],expectWin:false,expectExp:0);
        time.Set(service.Get(r2.March.Id)!.LegEndMs+1);service.Advance();
        Check(service.Get(r2.March.Id)!.State=="done","retreated-march-home");

        // ---- character 2: defeat (own rule test settings: very strong barbarian), all units wounded
        var hard=LocalCombatRules.FromTables(Table,combatSettings with{NpcDamageFactor=20});
        service.EnableCombat(hard,rewards,hospital,commanders,mail);
        if(service.Active(2).FirstOrDefault() is { } leftover){time.Set(leftover.LegEndMs+1);service.Advance();}
        var t1c2=T1(2);var w2=Wounded(2,1);
        var lose=service.Dispatch(2,2,Fields(14,30,bar2.Id));
        Check(lose.Success,"character2-attack-dispatched");
        time.Set(lose.March!.LegEndMs);service.Advance();
        for(var i=0;i<20 && service.BattlesOf(lose.March.Id).Single().State=="fighting";i++){time.Set(time.Ms+combatSettings.TickMs*5);service.Advance();}
        var lost=service.BattlesOf(lose.March.Id).Single();
        Check(lost.State=="lost" && lost.PlayerUnits.Values.Sum()==0 && service.Get(lose.March.Id)!.State=="done" && world.Registry.Get(lose.March.Id) is null,"defeat-march-leaves-map");
        Check(Wounded(2,1)+lost.PlayerDead.Values.Sum()==w2+30 && T1(2)==t1c2-30 && service.GetBarbarian(bar2.Id) is {State:"alive"} rb2 && rb2.Units.SequenceEqual(rb2.MaxUnits),"defeat-all-wounded-barbarian-recovers");
        Check(service.PveInfo(2).BarLevel==1,"defeat-keeps-bar-level");
        service.SettleCombatFollowUps();
        var lostReport=service.BattlesOf(lose.March.Id).Single();
        Check(lostReport is {RewardState:"skipped",ReportState:"sent"},"defeat-report-sent");
        CheckReport(rules,JsonNode.Parse(Encoding.UTF8.GetString((byte[])protocol.DecodePayload("MailEntity",protocol.Encode("MailEntity",
            mailWire.Entity(mail.Page(2,"Report",0,50).Mails.Single(m=>m.Id==lostReport.ReportMailId))))["Body"]!))!.AsObject(),lostReport,l1,expectWin:false,expectExp:0);
        service.EnableCombat(rules,rewards,hospital,commanders,mail);

        // ---- restart: a running battle continues in a new service instance
        var bar1c=service.SpawnBarbarianAt(castle1.X-30,castle1.Y-90,1);
        var keep=service.Dispatch(1,1,Fields(14,30,bar1c.Id));
        time.Set(keep.March!.LegEndMs);service.Advance();
        var before=service.BattlesOf(keep.March.Id).Single();
        using(var restarted=new LocalMarchService(connection,marchRules,world,protocol,mail,time,new Random(5)))
        {
            restarted.Initialize();restarted.EnableCombat(rules,rewards,hospital,commanders,mail);
            time.Set(before.NextTickMs);restarted.Advance();
            Check(restarted.BattlesOf(keep.March.Id).Single().Ticks==before.Ticks+1,"battle-survives-restart");
            for(var i=0;i<60 && restarted.BattlesOf(keep.March.Id).Single().State=="fighting";i++){time.Set(time.Ms+combatSettings.TickMs*10);restarted.Advance();}
            restarted.SettleCombatFollowUps();
            Check(restarted.BattlesOf(keep.March.Id).Single().State is "won" or "lost","restarted-battle-finishes");
            var k=restarted.Get(keep.March.Id)!;
            if(k.State!="done"){time.Set(k.LegEndMs+1);restarted.Advance();}
        }

        // ---- expiry, disabled switch, report APIs
        var expiring=service.SpawnBarbarianAt(castle1.X+150,castle1.Y+150,1);
        WorldObjectRegistry.Exec(db,null,"UPDATE local_barbarians SET expires_ms=$2 WHERE id=$1",expiring.Id,time.Ms-1);
        service.RefreshBarbarians(force:true);
        Check(service.GetBarbarian(expiring.Id)!.State=="expired" && world.Registry.Get(expiring.Id) is null,"untouched-barbarian-expires");
        using(var plain=new LocalMarchService(connection,marchRules,world,protocol,mail,time,new Random(3)))
        {
            plain.Initialize();
            var target=service.LiveBarbarians().First(b=>b.State=="alive" && b.Level==1);
            Check(plain.Dispatch(1,1,Fields(14,5,target.Id)).Code==LocalMarchService.CannotMoveToTarget,"combat-disabled-npc-237");
        }
        Check(Decode(protocol,combatWire.Handle(Req(protocol,"ApiReportL3Req",new(){["Id"]=1L,["GsId"]=1,["SelfIdentity"]="a",["OpsIdentity"]="b",["FromTick"]=0,["Len"]=10}),1,1))
            .Single() is {Name:"ApiReportAck"} l3 && Encoding.UTF8.GetString((byte[])l3.Fields["Data"]!)=="{}","report-l3-414-no-records");
        Check(Decode(protocol,combatWire.Handle(Req(protocol,"ApiReportL1BuffDetailReq",new(){["Id"]=1L,["GsId"]=1,["Identity"]="a"}),1,1)).Single() is {Name:"ApiCommAck"} c412 &&
              (int)c412.Fields["Api"]! ==412 && (int)c412.Fields["Code"]! ==1,"report-l1-buff-commack-ok");
        // local-world-pve-v1 (worldPve.apPurchase): purchases are tested in Test-LocalWorldPve.ps1; a commander-event purchase stays refused.
        Check(LocalWorldPveSettings.Current?.ApPurchase is null
            ?Decode(protocol,combatWire.Handle(Req(protocol,"ApiBuyPveAPReq",new(){["Free"]=false}),1,1)).Single().Fields["Code"] is 8
            :Decode(protocol,combatWire.Handle(Req(protocol,"ApiBuyPveAPReq",new(){["Free"]=false,["HeroId"]=5}),1,1)).Last() is {Name:"ApiCommAck"} buy && buy.Fields["Code"] is 8,"buy-ap-forbidden");
        // local-world-pve-v1 (worldPve section): AP purchase and shared barbarian battles on this engine.
        LocalWorldPveComponentChecks.Run(new(protocol,service,wire,combatWire,()=>time.Ms,time.Set,(sql,args)=>Sql(sql,args),Check,(api,fields)=>Req(protocol,api,fields),
            (hero,count,target)=>Attack(hero,count,target),()=>{Drain(protocol,s1);Drain(protocol,s2);},(castle1.X,castle1.Y)));
        world.Close(s1);world.Close(s2);
        Check((long)Sql("SELECT count(*) FROM local_combat_battles WHERE state IN ('marching','fighting')")! ==0 &&
              (long)Sql("SELECT count(*) FROM local_barbarians WHERE state='fighting'")! ==0,"final-consistency");
        Console.WriteLine("COMBAT_COMPONENT_CHECKS_PASSED="+_passed);
    }

    // Lua-required report fields (BattleReport.ls InitBattleDatas/SetBattleDetailInfo/SetAwards,
    // MailHelper.GetBattleReportType/SetBattleTitle, mail list title proto 36).
    private static void CheckReport(LocalCombatRules rules,JsonObject c,LocalCombatBattle b,LocalBarbarianRow row,bool expectWin,long expectExp)
    {
        bool Num(JsonNode? n)=>n is JsonValue v && v.TryGetValue<double>(out _);
        var self=c["SelfChar"]!.AsObject();
        Check(new[]{"Bts","Ets","Btk"}.All(k=>Num(c[k])) && new[]{"PId","CT","CtId","HId","HLv","HSt","HId2","HLv2","HSt2","AId"}.All(k=>Num(self[k])) &&
              self["PName"] is JsonValue && self["CastlePos"]?["X"] is not null,"report-selfchar-fields b="+b.Id);
        var samples=c["Samples"]!.AsArray();
        Check(samples.Count==2 && samples.All(s=>Num(s!["T"]) && Num(s["Cnt"])) && samples[0]!["T"]!.GetValue<int>()==b.StartTick &&
              samples[1]!["T"]!.GetValue<int>()==b.StartTick+b.Ticks && c["Events"] is JsonArray,"report-samples-timeline b="+b.Id);
        var attacks=c["Attacks"]!.AsObject();
        Check(attacks.Count==1,"report-one-attack b="+b.Id);
        var a=attacks.Single().Value!.AsObject();var id=a["CIdt"]!.AsObject();
        Check(id["PId"]!.GetValue<int>()==LocalCombatRules.NpcPlayer && id["NpcType"]!.GetValue<int>()==row.Id && Num(id["CT"]) && Num(id["CtId"]) && Num(id["AId"]) &&
              Num(id["HId"]) && Num(id["HLv"]) && Num(id["HSt"]),"report-enemy-npc-identity b="+b.Id);
        var stat=new[]{"Max","Cnt","Death","BadHurt","Hurt","Healing","Power","KillScore","Contribute","InitMax","Gt","RetreatCnt","WarExploits","BadReduceCnt","DeadReduceCnt","UnitStifleBadHurtReduceCnt"};
        Check(stat.All(k=>Num(a["Damage"]![k]) && Num(a["Kill"]![k])) && Num(a["Bts"]) && Num(a["Ets"]) && a["Pos"]?["X"] is not null,"report-damage-kill-fields b="+b.Id);
        Check(a["Damage"]!["Max"]!.GetValue<long>()==b.PlayerStart.Values.Sum() && a["Damage"]!["BadHurt"]!.GetValue<long>()==b.PlayerWounded.Values.Sum() &&
              a["Damage"]!["Death"]!.GetValue<long>()==b.PlayerDead.Values.Sum() && a["Kill"]!["Max"]!.GetValue<long>()==b.BarStart.Values.Sum(),"report-losses-match-battle b="+b.Id);
        Check(a["Def"]!.GetValue<int>()==(expectWin?2:1) && (b.RewardLoot.Length==0?a["NpcKillLoot"] is null:a["NpcKillLoot"] is JsonArray loot && loot.Count==b.RewardLoot.Length &&
              loot.All(l=>Num(l!["Type"]) && Num(l["SubType"]) && Num(l["Value"]))) && a["NpcAtkExp"]!.GetValue<long>()==expectExp,"report-result-loot-exp b="+b.Id);
        Check(new[]{"Max","Cnt","Dead","BadHurt","Hurt","KillScore"}.All(k=>Num(c["SOv"]![k]) && Num(c["OOv"]![k])),"report-overview-fields b="+b.Id);
        // Clienttest 2026-10-07 (BattleReport.lua:637, enemy_hero_config nil): every commander the client looks up with
        // HeroHandler.GetHeroConfig(HId, HSt) (= hero_Hero by HeroID and Star) must exist; HId2 0 means "none".
        bool Hero(JsonNode? id,JsonNode? star)=>id!.GetValue<int>()<=0 || rules.HeroConfigs.Contains((id.GetValue<int>(),Math.Max(1,star?.GetValue<int>()??1)));
        Check(Hero(self["HId"],self["HSt"]) && Hero(self["HId2"],self["HSt2"]) && Hero(id["HId"],id["HSt"]) && Hero(id["HId2"],id["HSt2"]) && id["HId"]!.GetValue<int>()>0,
            $"report-hero-configs-resolve self={self["HId"]}/{self["HSt"]} enemy={id["HId"]}/{id["HSt"]} b={b.Id}");
        // Every path the client indexes in a Battle report body (extracted from BattleReport.ls, MailHelper.ls and
        // UIObjectAllUIMailMainPage.ls) is classified; required ones must exist, presence-sensitive ones must stay absent.
        var (unclassified,missing,present)=ReportPathViolations(c);
        Check(unclassified.Length==0,"report-client-paths-classified "+string.Join(",",unclassified));
        Check(missing.Length==0,"report-required-paths-present b="+b.Id+" "+string.Join(",",missing));
        Check(present.Length==0,"report-presence-sensitive-paths-absent b="+b.Id+" "+string.Join(",",present));
    }
    // Shared with the PvP / rally checks: client paths not classified, required paths missing, presence-sensitive paths present.
    // Attacks.* is checked for every attack, not only the first.
    internal static (string[] Unclassified,string[] Missing,string[] Present) ReportPathViolations(JsonObject c)
    {
        static IEnumerable<JsonNode?> At(JsonNode? n,string[] parts,int from)
        {
            if(n is null)yield break;
            if(from==parts.Length){yield return n;yield break;}
            var part=parts[from];
            var next=new List<JsonNode?>();
            if(part=="*"){if(n is JsonObject o)next.AddRange(o.Select(p=>p.Value));else if(n is JsonArray arr)next.AddRange(arr);}
            else if(part=="#"){if(n is JsonArray last && last.Count>0)next.Add(last[^1]);}
            else if(int.TryParse(part,out var i)){if(n is JsonArray list && i>=1 && i<=list.Count)next.Add(list[i-1]);}
            else if(n is JsonObject obj)next.Add(obj[part]);
            foreach(var x in next)foreach(var y in At(x,parts,from+1))yield return y;
        }
        bool Missing(string p){var parts=p.Split('.');return p.Contains('*')?c["Attacks"] is not JsonObject {Count:>0} || ((JsonObject)c["Attacks"]!).Any(a=>!At(a.Value,parts,2).Any(x=>x is not null)):!At(c,parts,0).Any(x=>x is not null);}
        bool Present(string p)=>At(c,p.Split('.'),0).Any(x=>x is not null);
        return(ReportClientPaths.Where(p=>!ReportRequired.Contains(p) && !ReportAbsent.Contains(p) && !ReportOptional.Contains(p)).ToArray(),
            ReportRequired.Where(Missing).ToArray(),ReportAbsent.Where(Present).ToArray());
    }
    // Every commander pair the client resolves with HeroHandler.GetHeroConfig(HId, max(HSt,1)) (SelfChar and
    // every Attacks.*.CIdt, main and assist) that is not a hero_Hero (HeroID, Star); HId 0 means "none".
    internal static string[] UnresolvedReportHeroes(IReadOnlySet<(int HeroId,int Star)> configs,JsonObject c)
    {
        var bad=new List<string>();
        static int I(JsonNode? n)=>n is not JsonValue v?0:v.TryGetValue<int>(out var i)?i:v.TryGetValue<long>(out var l)?(int)l:v.TryGetValue<double>(out var d)?(int)d:0;
        void Pair(string where,JsonObject? o,string id,string star)
        {
            if(o is null){bad.Add(where+":absent");return;}
            var h=I(o[id]);var s=Math.Max(1,o[star] is null?1:I(o[star]));
            if(h>0 && !configs.Contains((h,s)))bad.Add($"{where}.{id}={h}/{s}");
        }
        Pair("SelfChar",c["SelfChar"] as JsonObject,"HId","HSt");Pair("SelfChar",c["SelfChar"] as JsonObject,"HId2","HSt2");
        foreach(var (k,a) in (c["Attacks"] as JsonObject)??new JsonObject())
        {
            Pair("Attacks."+k+".CIdt",a?["CIdt"] as JsonObject,"HId","HSt");Pair("Attacks."+k+".CIdt",a?["CIdt"] as JsonObject,"HId2","HSt2");
        }
        return bad.ToArray();
    }
    // Normalised client paths (Attacks.* = every attack, Samples.1/# = first/last sample).
    private static readonly string[] ReportClientPaths=
    [
        "Attacks","Attacks.*.BeEffectsStat","Attacks.*.Bts","Attacks.*.CIdt","Attacks.*.CIdt.CT","Attacks.*.CIdt.CastlePos","Attacks.*.CIdt.CastlePos.X",
        "Attacks.*.CIdt.CastlePos.Y","Attacks.*.CIdt.NpcType","Attacks.*.CIdt.ShId","Attacks.*.CIdt.AId","Attacks.*.CIdt.PId","Attacks.*.CIdt.CtId",
        "Attacks.*.CIdt.HId","Attacks.*.CIdt.HId2","Attacks.*.CIdt.HLv","Attacks.*.CIdt.HLv2","Attacks.*.CIdt.HSt","Attacks.*.CIdt.HSt2","Attacks.*.CIdt.HAw",
        "Attacks.*.CIdt.HAw2","Attacks.*.CIdt.PName","Attacks.*.CIdt.Abbr","Attacks.*.CIdt.Avatar","Attacks.*.CIdt.GopPhase","Attacks.*.CIdt.AbT",
        "Attacks.*.CIdt.IsTurret","Attacks.*.CIdt.IsOutpost","Attacks.*.CIdt.IsRally","Attacks.*.CIdt.LL19Side","Attacks.*.CIdt.CanyonBuildingType",
        "Attacks.*.CIdt.CTA","Attacks.*.CIdt.CTAE","Attacks.*.CIdt.CAHAH","Attacks.*.CIdt.HSkins","Attacks.*.CIdt.HSkins2","Attacks.*.CIdt.HSS","Attacks.*.CIdt.HSS2",
        "Attacks.*.CIdt.HTJ","Attacks.*.CIdt.HTJ2","Attacks.*.CIdt.HTJS","Attacks.*.CIdt.HTJS2","Attacks.*.CIdt.HTJC","Attacks.*.CIdt.HTJC2","Attacks.*.CIdt.CASS",
        "Attacks.*.CIdt.DYNS","Attacks.*.CIdt.HClt","Attacks.*.CIdt.HClt2","Attacks.*.CIdt.HCte2","Attacks.*.CIdt.HTR","Attacks.*.CIdt.HTR2","Attacks.*.CIdt.Idt",
        "Attacks.*.ContrOn","Attacks.*.Damage","Attacks.*.Damage.BadHurt","Attacks.*.Damage.BadReduceCnt","Attacks.*.Damage.Cnt","Attacks.*.Damage.Contribute",
        "Attacks.*.Damage.DeadReduceCnt","Attacks.*.Damage.Death","Attacks.*.Damage.Gt","Attacks.*.Damage.Healing","Attacks.*.Damage.Hurt","Attacks.*.Damage.KillScore",
        "Attacks.*.Damage.Max","Attacks.*.Damage.Power","Attacks.*.Damage.RetreatCnt","Attacks.*.Damage.WarExploits","Attacks.*.Def","Attacks.*.EffectsStat",
        "Attacks.*.ExtraLoot","Attacks.*.FullLoad","Attacks.*.Kill","Attacks.*.Kill.BadHurt","Attacks.*.Kill.Cnt","Attacks.*.Kill.Contribute","Attacks.*.Kill.Death",
        "Attacks.*.Kill.Gt","Attacks.*.Kill.Healing","Attacks.*.Kill.Hurt","Attacks.*.Kill.InitMax","Attacks.*.Kill.KillScore","Attacks.*.Kill.Max","Attacks.*.Kill.Power",
        "Attacks.*.Kill.UnitStifleBadHurtReduceCnt","Attacks.*.Kill.WarExploits","Attacks.*.KillScoreExtralResource","Attacks.*.NonBindAcc","Attacks.*.NpcAtkExp",
        "Attacks.*.NpcDamageLoot","Attacks.*.NpcKillLoot","Attacks.*.OppsitRobRess","Attacks.*.OpsEquipValue","Attacks.*.Pos","Attacks.*.Pos.X","Attacks.*.Pos.Y",
        "Attacks.*.ReportShowType","Attacks.*.RessSameSide","Attacks.*.RewardLimited","Attacks.*.RobLimits","Attacks.*.SelfEquipValue","Attacks.*.SelfKvkPiety",
        "Attacks.*.SelfRobRess","Attacks.*.SelfRobRess2","Attacks.*.StatShowType","Attacks.*.WarShopRes","Attacks.*.Ets",
        "Btk","Bts","Ets","Events","LLScriptSchema","OOv","OOv.BadHurt","OOv.Cnt","OOv.Dead","OOv.Hurt","OOv.KillScore","OOv.Max",
        "SOv","SOv.BadHurt","SOv.Cnt","SOv.Dead","SOv.Hurt","SOv.KillScore","SOv.Max","STs","Samples","Samples.1","Samples.1.Cnt","Samples.1.T","Samples.#",
        "Samples.#.Cnt","Samples.#.T","Schema","SelfChar","SelfChar.AId","SelfChar.AbT","SelfChar.Abbr","SelfChar.Avatar","SelfChar.CAHAH","SelfChar.CASS",
        "SelfChar.CT","SelfChar.CTA","SelfChar.CTAE","SelfChar.CastlePos","SelfChar.CastlePos.X","SelfChar.CastlePos.Y","SelfChar.CtId","SelfChar.GopPhase",
        "SelfChar.HAw","SelfChar.HAw2","SelfChar.HClt","SelfChar.HClt2","SelfChar.HCte2","SelfChar.HId","SelfChar.HId2","SelfChar.HLv","SelfChar.HLv2",
        "SelfChar.HSS","SelfChar.HSS2","SelfChar.HSkins","SelfChar.HSkins2","SelfChar.HSt","SelfChar.HSt2","SelfChar.HTJ","SelfChar.HTJ2","SelfChar.HTJC",
        "SelfChar.HTJC2","SelfChar.HTJS","SelfChar.HTJS2","SelfChar.HTR","SelfChar.HTR2","SelfChar.IsAuto","SelfChar.IsOutpost","SelfChar.IsRally",
        "SelfChar.IsTurret","SelfChar.PId","SelfChar.PName","SelfChar.ShId","SelfChar.Idt","SpotlightMatch","isConquerSeason","GsId","Role",
        // Fields of other mail types read by the shared mail list item (UIObjectAllUIMailMainPage proto 27 branches by mail type).
        "Level","Name","ResType","barName","difficulty","eliteBarName","extInfo","mail_title","npcType","subTitle","title","type"
    ];
    // Unconditionally read and dereferenced/formatted for a PvE report.
    private static readonly HashSet<string> ReportRequired=
    [
        "Attacks","Attacks.*.Bts","Attacks.*.Ets","Attacks.*.CIdt","Attacks.*.CIdt.CT","Attacks.*.CIdt.CastlePos","Attacks.*.CIdt.CastlePos.X","Attacks.*.CIdt.CastlePos.Y",
        "Attacks.*.CIdt.NpcType","Attacks.*.CIdt.AId","Attacks.*.CIdt.PId","Attacks.*.CIdt.CtId","Attacks.*.CIdt.HId","Attacks.*.CIdt.HLv","Attacks.*.CIdt.HSt",
        "Attacks.*.Damage","Attacks.*.Damage.BadHurt","Attacks.*.Damage.BadReduceCnt","Attacks.*.Damage.Cnt","Attacks.*.Damage.Contribute","Attacks.*.Damage.DeadReduceCnt",
        "Attacks.*.Damage.Death","Attacks.*.Damage.Gt","Attacks.*.Damage.Healing","Attacks.*.Damage.Hurt","Attacks.*.Damage.KillScore","Attacks.*.Damage.Max",
        "Attacks.*.Damage.Power","Attacks.*.Damage.RetreatCnt","Attacks.*.Damage.WarExploits","Attacks.*.Def","Attacks.*.Kill","Attacks.*.Kill.BadHurt","Attacks.*.Kill.Cnt",
        "Attacks.*.Kill.Contribute","Attacks.*.Kill.Death","Attacks.*.Kill.Gt","Attacks.*.Kill.Healing","Attacks.*.Kill.Hurt","Attacks.*.Kill.InitMax",
        "Attacks.*.Kill.KillScore","Attacks.*.Kill.Max","Attacks.*.Kill.Power","Attacks.*.Kill.UnitStifleBadHurtReduceCnt","Attacks.*.Kill.WarExploits",
        "Attacks.*.NpcAtkExp","Attacks.*.OpsEquipValue","Attacks.*.Pos","Attacks.*.Pos.X","Attacks.*.Pos.Y","Attacks.*.ReportShowType","Attacks.*.SelfEquipValue",
        "Attacks.*.StatShowType","Attacks.*.ContrOn","Btk","Bts","Ets","Events","OOv","OOv.BadHurt","OOv.Cnt","OOv.Dead","OOv.Hurt","OOv.KillScore","OOv.Max",
        "SOv","SOv.BadHurt","SOv.Cnt","SOv.Dead","SOv.Hurt","SOv.KillScore","SOv.Max","Samples","Samples.1","Samples.1.Cnt","Samples.1.T","Samples.#",
        "Samples.#.Cnt","Samples.#.T","SelfChar","SelfChar.AId","SelfChar.Abbr","SelfChar.CT","SelfChar.CastlePos","SelfChar.CastlePos.X","SelfChar.CastlePos.Y",
        "SelfChar.CtId","SelfChar.HId","SelfChar.HId2","SelfChar.HLv","SelfChar.HSt","SelfChar.IsAuto","SelfChar.PId","SelfChar.PName"
    ];
    // Guarded by the client (TEST/nil): their mere presence opens a section (rob/piety/war-shop/damage loot,
    // effect statistics, fortress/building identity, rally limits); a PvE report leaves them out.
    private static readonly HashSet<string> ReportAbsent=
    [
        "Attacks.*.BeEffectsStat","Attacks.*.EffectsStat","Attacks.*.ExtraLoot","Attacks.*.KillScoreExtralResource","Attacks.*.NpcDamageLoot",
        "Attacks.*.OppsitRobRess","Attacks.*.SelfKvkPiety","Attacks.*.SelfRobRess","Attacks.*.SelfRobRess2","Attacks.*.WarShopRes","Attacks.*.RobLimits",
        "Attacks.*.FullLoad","Attacks.*.RessSameSide","Attacks.*.RewardLimited","Attacks.*.NonBindAcc","Attacks.*.CIdt.ShId","SelfChar.ShId","STs","SpotlightMatch",
        "Attacks.*.CIdt.LL19Side","Attacks.*.CIdt.CanyonBuildingType","Attacks.*.CIdt.DYNS"
    ];
    // Read with a default (`x or {}`, `x or 0`, math.max(x or 1, 1)), only copied, only used for other
    // char types (AllianceBuilding/AcientBattlefield), set by the client itself, or other mail types.
    private static readonly HashSet<string> ReportOptional=
    [
        "Attacks.*.CIdt.HId2","Attacks.*.CIdt.HLv2","Attacks.*.CIdt.HSt2","Attacks.*.CIdt.HAw","Attacks.*.CIdt.HAw2","Attacks.*.CIdt.PName","Attacks.*.CIdt.Abbr",
        "Attacks.*.CIdt.Avatar","Attacks.*.CIdt.GopPhase","Attacks.*.CIdt.AbT","Attacks.*.CIdt.IsTurret","Attacks.*.CIdt.IsOutpost","Attacks.*.CIdt.IsRally",
        "Attacks.*.CIdt.CTA","Attacks.*.CIdt.CTAE","Attacks.*.CIdt.CAHAH","Attacks.*.CIdt.HSkins","Attacks.*.CIdt.HSkins2","Attacks.*.CIdt.HSS","Attacks.*.CIdt.HSS2",
        "Attacks.*.CIdt.HTJ","Attacks.*.CIdt.HTJ2","Attacks.*.CIdt.HTJS","Attacks.*.CIdt.HTJS2","Attacks.*.CIdt.HTJC","Attacks.*.CIdt.HTJC2","Attacks.*.CIdt.CASS",
        "Attacks.*.CIdt.HClt","Attacks.*.CIdt.HClt2","Attacks.*.CIdt.HCte2","Attacks.*.CIdt.HTR","Attacks.*.CIdt.HTR2","Attacks.*.CIdt.Idt","Attacks.*.NpcKillLoot",
        "LLScriptSchema","Schema","SelfChar.AbT","SelfChar.Avatar","SelfChar.CAHAH","SelfChar.CASS","SelfChar.CTA","SelfChar.CTAE","SelfChar.GopPhase",
        "SelfChar.HAw","SelfChar.HAw2","SelfChar.HClt","SelfChar.HClt2","SelfChar.HCte2","SelfChar.HLv2","SelfChar.HSS","SelfChar.HSS2","SelfChar.HSkins",
        "SelfChar.HSkins2","SelfChar.HSt2","SelfChar.HTJ","SelfChar.HTJ2","SelfChar.HTJC","SelfChar.HTJC2","SelfChar.HTJS","SelfChar.HTJS2","SelfChar.HTR",
        "SelfChar.HTR2","SelfChar.IsOutpost","SelfChar.IsRally","SelfChar.IsTurret","SelfChar.Idt","isConquerSeason","GsId","Role",
        "Level","Name","ResType","barName","difficulty","eliteBarName","extInfo","mail_title","npcType","subTitle","title","type"
    ];

    private sealed record Expected(string Outcome,int Ticks,long Survivors,long Losses);
    // Independent replay of the documented formula (docs/local-rules/combat.md).
    private static Expected Simulate(LocalCombatRules rules,LocalBarbarianRow row,Dictionary<int,long> player,int heroLevel)
    {
        var bar=row.Units.ToDictionary(u=>u.UnitId,u=>u.Count);double pb=0,pp=0;var ticks=0;long lost=0;
        var s=rules.Settings;
        while(true)
        {
            double Sum(Dictionary<int,long> d)=>d.Values.Sum();
            (double A,double D,double H) Avg(Dictionary<int,long> d,Func<int,(double Atk,double Def,double Hp)> st)
            {var n=Sum(d);double a=0,de=0,h=0;foreach(var (u,c) in d){var x=st(u);a+=c*x.Atk;de+=c*x.Def;h+=c*x.Hp;}return(a/n,de/n,h/n);}
            var pa=Avg(player,u=>rules.PlayerStats(u,heroLevel));var ba=Avg(bar,u=>LocalCombatRules.EnemyStats(row,u));
            pb+=s.PlayerDamageFactor*s.DamagePerSqrtUnit*Math.Sqrt(Sum(player))*(pa.A/ba.D)*(100/ba.H);
            pp+=s.NpcDamageFactor*s.DamagePerSqrtUnit*Math.Sqrt(Sum(bar))*(ba.A/pa.D)*(100/pa.H);
            var bl=(long)Math.Min(Sum(bar),Math.Floor(pb));pb=bl>=Sum(bar)?0:pb-bl;
            var pl=(long)Math.Min(Sum(player),Math.Floor(pp));pp=pl>=Sum(player)?0:pp-pl;
            var bd=LocalCombatRules.Distribute(bar,bl);var pd=LocalCombatRules.Distribute(player,pl);
            bar=bar.ToDictionary(p=>p.Key,p=>p.Value-bd[p.Key]);player=player.ToDictionary(p=>p.Key,p=>p.Value-pd[p.Key]);
            lost+=pl;ticks++;
            if(Sum(bar)<=0)return new("won",ticks,(long)Sum(player),lost);
            if(Sum(player)<=0)return new("lost",ticks,0,lost);
            if(ticks>=s.MaxTicks)return new("retreated",ticks,(long)Sum(player),lost);
        }
    }
    private static JsonObject? HeroDoc(NpgsqlConnection db,long character,int hero)
    {
        foreach(var table in new[]{"local_commander_heroes","native_hero_state"})
            if(WorldObjectRegistry.Scalar(db,null,$"SELECT message::text FROM {table} WHERE character_id=$1 AND hero_id=$2",character,hero) is string s)
                return JsonNode.Parse(s)!.AsObject();
        return null;
    }
    private static Dictionary<string,object?> Fields(int hero,long count,long target)=>new()
    {
        ["Heros"]=new List<object?>{new Dictionary<string,object?>{["HeroId"]=hero,["Label"]=1}},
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
            if(!protocol.TryDecodeFrame(bytes.AsSpan(offset),out var frame,out var used) || frame is null || used<=0)throw new InvalidDataException("Undecodable combat frame");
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
