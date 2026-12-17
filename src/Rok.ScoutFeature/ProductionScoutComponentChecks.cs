using System.Text.Json;
using Npgsql;
using Rok.Persistence;
using Rok.PowerV131;
using Rok.ProtocolInputs;

// Real-database component checks for feature/production-scouting on an owned disposable rok_dgwt_* clone
// (scripts/Test-ProductionScout.ps1): local-resource-production-v2 (production bonuses through LocalBuffs and
// buff item windows, client display formula, settlement at bonus changes, no double booking across buff
// start/end/replacement, speed push after ApiBuffNtf) and local-scout-target-v1 (8039 cost, 1140 TargetId chase,
// arrival report mails ScoutReport / ScoutFailReport 217/218 / ScoutAlertReport, shield and alliance refusals,
// own shield break, recall, restart). Every frame and mail body is encoded and decoded with the original schema.
// No client, no socket. Characters 1 (A, target) and 2 (B, scout).
public static class ProductionScoutComponentChecks
{
    private const string ProtectedParent="rok_dgwt_7ef75904134f4c14a5c74f689ded7ef3";
    private const long H=LocalResourceProductionRules.HourMs;
    private static int _passed;
    private static void Check(bool ok,string name)
    {
        if(!ok)throw new InvalidOperationException("PRODSCOUT_CHECK_FAILED "+name);
        _passed++;Console.WriteLine("PRODSCOUT_CHECK_OK "+name);
    }
    private sealed class ManualTime:TimeProvider
    {
        public DateTimeOffset Now=DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow()=>Now;
        public long Ms=>Now.ToUnixTimeMilliseconds();
        public void Set(long ms)=>Now=DateTimeOffset.FromUnixTimeMilliseconds(ms);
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
        var production=LocalGameRules.Current?.ResourceProduction??throw new InvalidDataException("resourceProduction must be enabled");
        var buffSettings=LocalItemBuffSettings.Load(configPath)??throw new InvalidDataException("itemBuffs must be enabled in the checked config");
        var pvpSettings=LocalPvpSettings.Load(configPath)??throw new InvalidDataException("pvp must be enabled");
        var combatSettings=LocalCombatSettings.Load(configPath)??throw new InvalidDataException("combat must be enabled");
        var marchSettings=LocalMarchSettings.Load(configPath)??throw new InvalidDataException("marches must be enabled");
        Check(production is {Revision:"local-resource-production-v2",ApplyBuffs:true},"config-production-v2-apply-buffs");
        using(var doc=JsonDocument.Parse(File.ReadAllBytes(configPath)))
            Check(doc.RootElement.GetProperty("scouts").GetProperty("targets") is var t && LocalScoutTargetSettings.Parse(t) is {Revision:"local-scout-target-v1",TechLevel:5,AntiScoutBuffId:13003},
                "config-scout-targets-section");
        using(var off=JsonDocument.Parse("{\"enabled\":false,\"revision\":\"local-scout-target-v1\"}"))
            Check(LocalScoutTargetSettings.Parse(off.RootElement) is null,"scout-targets-enabled-false-off");
        using(var none=JsonDocument.Parse("{\"resourceProduction\":{\"enabled\":true,\"revision\":\"local-resource-production-v1\",\"produceWhileUpgrading\":false}}"))
        {
            var p=none.RootElement.GetProperty("resourceProduction");
            Check(!(p.TryGetProperty("applyBuffs",out var ab) && ab.GetBoolean()),"v1-config-without-applybuffs-stays-unbuffed");
        }

        // ---- A: pure production rules (client UIObjectBuildingInfo: base + floor(base * GetBuffValueById(100x)))
        Check(LocalResourceProductionRules.Boosted(400,0.25)==500 && LocalResourceProductionRules.Boosted(4000,0.25)==5000 &&
              LocalResourceProductionRules.Boosted(430,0.25)==537 && LocalResourceProductionRules.Boosted(400,0)==400 && LocalResourceProductionRules.Boosted(400,-1)==400,
            "boosted-equals-client-display-floor");
        Check(LocalResourceProductionRules.BuffId(1)==1001 && LocalResourceProductionRules.BuffId(4)==1004 && LocalResourceProductionRules.AllProductionBuff==1000,
            "buff-ids-1001-1004-plus-1000-split");
        var cataloguePath=Environment.GetEnvironmentVariable("ROK_CONSTRUCTION_CATALOG")!;
        var rules=LocalResourceProductionRules.LoadCatalogue(cataloguePath,production.Revision,false,true);
        var time=new ManualTime();
        var t0=time.Ms-time.Ms%1000;time.Set(t0);
        using(var pure=new LocalResourceProductionStore(connection,rules,time))
        {
            var one=new LocalResourceProductionStore.Interval(long.MinValue,long.MaxValue,1);
            var w=new LocalProductionBuffTimeline(0,[(t0+H,t0+2*H,0.25)]);
            Check(pure.Accrue(2,0,t0,t0+3*H,[one],w)==(400+500+400)*H,"accrue-splits-at-buff-window-400-500-400");
            Check(pure.Accrue(2,0,t0,t0+30*H,[one],w)==4000*H,"capacity-without-buff-4000");
            var all=new LocalProductionBuffTimeline(0,[(t0,t0+30*H,0.25)]);
            Check(pure.Accrue(2,0,t0,t0+30*H,[one],all)==5000*H,"capacity-with-buff-5000-client-gatherlimit-x1.25");
            Check(pure.Accrue(2,5000*H,t0+30*H,t0+40*H,[one],LocalProductionBuffTimeline.None)==5000*H,"stock-above-unbuffed-capacity-kept-not-cut");
            var constant=new LocalProductionBuffTimeline(0.1,[(t0,t0+H,0.25)]);
            Check(pure.Accrue(2,0,t0,t0+2*H,[one],constant)==(540+440)*H && Math.Abs(constant.At(t0)-0.35)<1e-12,"constant-plus-item-window-summed");
        }

        // ---- original inputs and stores exactly as the host composes them
        var input=VerifiedNativeProtocolInput.Load(Environment.GetEnvironmentVariable("ROK_PROTOCOL_SCHEMA_PATH")!,
            Environment.GetEnvironmentVariable("ROK_PROTOCOL_RECOVERY_OBSERVATION")!,Environment.GetEnvironmentVariable("ROK_RETAINED_CLIENT_ROOT")!);
        var recovered=new RecoveredNativeRules(VerifiedNativeRuleInput.Load(input,Environment.GetEnvironmentVariable("ROK_RETAINED_CLIENT_ROOT")!,
            cataloguePath,Environment.GetEnvironmentVariable("ROK_GAME_RULES_PATH")!,Environment.GetEnvironmentVariable("ROK_BUILDING_RULES_PATH")!),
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
        var technique=NativeTechniqueResearch.FromConfiguration(Environment.GetEnvironmentVariable("ROK_RECOVERY_RULE_EXTENSIONS"),recovered.Input)
            ??throw new InvalidDataException("Research technique rules required");
        var power=NativePowerStore.FromRecoveredOriginalInputs(connection,heroCatalog,Environment.GetEnvironmentVariable("ROK_BUILDING_RULES_PATH")!,recovered,technique);
        var commanderRules=new LocalCommanderRules(recovered.Input,LocalGameRules.Current.Commanders??throw new InvalidDataException("commanders section required"));
        power.Commanders=commanderRules;
        LocalCommanderStore.InitializeSchema(connection);
        power.Initialize([(1L,1L),(2L,2L)]);
        using var commanders=new LocalCommanderStore(connection,commanderRules,speedups,heroCodec,power);
        var hospitalSettings=LocalGameRules.Current.Hospital??throw new InvalidDataException("hospital section required");
        using var hospital=new LocalHospitalStore(connection,new LocalHospitalRules(recovered.Input,hospitalSettings),speedups,power.ObserveLocalTroops,time);
        var protocol=new VersionedProtocolAdapter(input);
        using var db=new NpgsqlConnection(connection);db.Open();
        object? Sql(string sql,params object[] args)=>WorldObjectRegistry.Scalar(db,null,sql,args);
        long Long(string sql,params object[] args)=>Convert.ToInt64(Sql(sql,args)??0L);

        // LocalBuffs as the host composes it plus the item source; the production store is the change observer.
        using(var buffDb=new NpgsqlConnection(connection)){buffDb.Open();LocalBuffs.Install(buffDb,null);}
        var buffs=new LocalBuffs(technique.Techniques!,NativeTechniqueResearch.BuffOperations(recovered.Input),connection);
        LocalBuffs.Configure(buffs);
        var itemRules=new LocalItemBuffRules(recovered.Input);
        var itemBuffs=new LocalItemBuffStore(connection,buffSettings,itemRules,time);
        LocalItemBuffStore.Current=itemBuffs;LocalBuffs.ConfigureItems(itemBuffs.BuffEntries);
        var store=new LocalResourceProductionStore(connection,rules,time);
        LocalBuffs.ConfigureChangeObserver(store.SettleInTransaction);
        var wire=new LocalResourceProductionWire(protocol,store);
        try
        {
            // ---- B: production of character 1's farm with buff items (food 1001)
            var farm=(string?)Sql("SELECT id FROM buildings WHERE character_id=1 AND native_schema=0 AND kind='2' AND coalesce(state,1)=1 ORDER BY level DESC,id LIMIT 1")
                ??throw new InvalidDataException("Character 1 needs a completed farm");
            var level=Convert.ToInt32(Sql("SELECT level FROM buildings WHERE character_id=1 AND id=$1",farm));
            var terms=rules.Terms(2,level)!;var P=terms.PerHour;var B=LocalResourceProductionRules.Boosted(P,0.25);
            Sql("DELETE FROM local_item_buffs WHERE character_id IN (1,2)");
            Sql("DELETE FROM local_resource_production_v1 WHERE character_id=1"); // rerun on the same clone: no ledger from a later clock
            long Food()=>Long("SELECT coalesce((SELECT amount FROM resources WHERE character_id=1 AND kind='food'),0)");
            LocalResourceProductionView View()=>store.Snapshot(1,1).Single(v=>v.Building==farm);
            long Reap(){var r=store.Reap(1,1,[farm]);return r.Items.Single().Harvested;}
            View();Reap(); // drain whatever accrued before this run
            var start=time.Ms;var food0=Food();var reaped=0L;var reap0=Long("SELECT coalesce(max(id),0) FROM local_resource_production_v1_reaps");
            time.Set(start+H);
            Check(View() is {Amount:var a1,WireSpeed:var s1,Buff:0} && a1==P && s1==P,"farm-one-hour-unbuffed "+P+"/h");
            void UseItem(int id,long at)
            {
                time.Set(at);
                using var tx=db.BeginTransaction();
                itemBuffs.Apply(db,tx,1,itemRules.Items[id],1,"prodscout:"+id+":"+at,at);
                tx.Commit();
            }
            UseItem(102,start+H); // ITM_BUF_FOOD_2: 1001 +25 %, 8 h
            Check(Long("SELECT settled_ms FROM local_resource_production_v1 WHERE character_id=1 AND building_id=$1",farm)==start+H,"item-use-settles-production-before-the-buff-starts");
            var v=View();
            Check(Math.Abs(v.Buff-0.25)<1e-12 && v.WireSpeed==B && v.Capacity==LocalResourceProductionRules.Boosted(terms.Capacity,0.25),"buffed-speed-and-capacity "+B+"/h");
            var speed=Decode(protocol,wire.Speed([v])).Single();
            Check(speed.Name=="ApiProduceSpeedNtf" && Convert.ToInt64(D(List(speed.Fields,"SpeedList")[0],"Res")["Value"])==B,"speed-ntf-carries-boosted-rate");
            time.Set(start+2*H);
            reaped+=Check2(Reap()==P+B,"reap-across-buff-start-exact "+(P+B),P+B);
            time.Set(start+5*H);
            reaped+=Check2(Reap()==3*B,"reap-inside-buff-3h "+3*B,3*B);
            time.Set(start+11*H); // the buff ended at start+9h: 4h buffed + 2h plain
            var expected=Math.Min(terms.Capacity,4*B+2*P);
            Check(View() is {Buff:0,WireSpeed:var plain} && plain==P,"after-buff-end-plain-speed");
            reaped+=Check2(Reap()==expected,"reap-across-buff-end-exact "+expected,expected);
            Check(Reap()==0 && Food()==food0+reaped,"no-double-booking-wallet-equals-sum-of-reaps "+reaped);
            Check(Long("SELECT coalesce(sum(amount),0) FROM local_resource_production_v1_reaps WHERE character_id=1 AND building_id=$1 AND id>$2",farm,reap0)==reaped,
                "reap-ledger-equals-wallet-delta");
            // Replacement (same BuffId 1001): 102 then 101 after 30 min; the first half hour keeps its bonus.
            UseItem(102,start+11*H);
            UseItem(101,start+11*H+H/2); // ITM_BUF_FOOD_1: 24 h
            time.Set(start+12*H+H/2);
            Check(Reap()==B/2+B,"replacement-keeps-settled-half-hour-then-new-window "+(B/2+B));
            // A constant bonus source (LocalBuffs extra, e.g. VIP/research): 1000 Resource_Production +10 % on top.
            using(var tx=db.BeginTransaction()){LocalBuffs.NotifyChanging(db,tx,1,time.Ms);tx.Commit();}
            LocalBuffs.ConfigureExtra((_,_,c)=>c==1?[new LocalBuffEntry(1000,0.10,2,0,0,0){Source="test-constant"}]:[]);
            try
            {
                var both=View();
                Check(Math.Abs(both.Buff-0.35)<1e-12 && both.WireSpeed==LocalResourceProductionRules.Boosted(P,0.35),"resource-production-1000-adds-to-1001 "+both.WireSpeed);
                time.Set(time.Ms+H);
                Check(Reap()==LocalResourceProductionRules.Boosted(P,0.35),"one-hour-with-item-and-constant");
            }
            finally
            {
                using(var tx=db.BeginTransaction()){LocalBuffs.NotifyChanging(db,tx,1,time.Ms);tx.Commit();}
                LocalBuffs.ConfigureExtra(null);
            }
            // Other resources unaffected by the food buff; 1000 would apply to all.
            var others=store.Snapshot(1,1).Where(x=>x.Type!=2).ToArray();
            Check(others.All(o=>o.Buff==0 && o.WireSpeed==(o.Producing?o.Terms.PerHour:0)),"food-buff-does-not-touch-wood-stone-gold");
            // ApiBuffNtf in an outgoing stream is followed by the boosted speeds (item use reply).
            var buffFrame=protocol.Frame("ApiBuffNtf",new Dictionary<string,object?>{["Key"]="item",["Buff"]=new Dictionary<string,object?>{["Nodes"]=Array.Empty<object>()}});
            var ack=protocol.Frame("ApiCommAck",new Dictionary<string,object?>{["Api"]=100,["Code"]=1});
            var prepared=Decode(protocol,wire.Prepare(buffFrame.Concat(ack).ToArray(),(1L,1L)));
            Check(string.Join(",",prepared.Select(p=>p.Name))=="ApiBuffNtf,ApiProduceSpeedNtf,ApiCommAck" &&
                  List(prepared[1].Fields,"SpeedList").Any(s=>(string)s["Id"]! ==farm && Convert.ToInt64(D(s,"Res")["Value"])==B),"buff-ntf-followed-by-speed-ntf-before-commack");
            // Restart: a new store instance continues from the settled ledger.
            time.Set(time.Ms+H);
            using(var restarted=new LocalResourceProductionStore(connection,rules,time))
                Check(restarted.Snapshot(1,1).Single(x=>x.Building==farm).Amount==B,"restart-continues-buffed-accrual");
        }
        finally{LocalBuffs.ConfigureChangeObserver(null);}

        // ---- C: local-scout-target-v1 (B = character 2 scouts A = character 1)
        var spawn=LocalGatewayDispatcher.LegacyMapSpawn();
        var worldConfig=WorldMapConfig.Load(configPath,spawn.X,spawn.Y)??throw new InvalidDataException("worldMap must be enabled");
        var clock=new NativeWorldClock();
        using var world=new WorldMapService(worldConfig with{ConsumeItems=false,LegacyPrototypeObjects=false},connection,protocol,clock,(a,c)=>c*1000,backgroundPump:false);
        world.Initialize();
        world.EnsureCastle(1);world.EnsureCastle(2);
        var mailRules=LocalMailRules.Load(configPath)??throw new InvalidDataException("mail section required");
        using var mail=new LocalMailStore(connection,mailRules,LocalMailCatalogue.Load(cataloguePath),protocol.Encode,speedups.Inventory);
        var mailWire=new LocalMailWire(protocol,mail);
        var marchRules=LocalMarchRules.FromTables(Table,marchSettings);
        var combat=LocalCombatRules.FromTables(Table,combatSettings);
        using var rewards=new LocalRewardGranter(connection,combat.Items.Contains,speedups.Inventory,time);
        using var marches=new LocalMarchService(connection,marchRules,world,protocol,mail,time,new Random(7));
        marches.Initialize();marches.EnableCombat(combat,rewards,hospital,commanders,mail);
        marches.EnablePvp(LocalPvpRules.FromTables(Table,pvpSettings,combat),mail);
        marches.ScoutTowerHp=LocalMarchService.ReadTowerHp(Table);
        Check(marches.ScoutTowerHp[1]==1000 && marches.ScoutTowerHp[10]==12000,"watchtower-hp-guardtower-arrow-num");
        var camps=Table("buildingfunction_scoutcamp").ToDictionary(r=>r["Level"].GetInt32(),r=>new LocalScoutCamp(r["Level"].GetInt32(),r["Scout"].GetInt32(),r["GroupSize"].GetInt32(),r["SpeedBuff"].GetDouble()));
        LocalScoutSettings scoutSettings;
        using(var s=JsonDocument.Parse("""
            {"scouts":{"enabled":true,"revision":"local-scout-v1","fog":{"closed":false},"firstScoutReady":true,
             "targets":{"enabled":true,"revision":"local-scout-target-v1","costGoldPerHallLevel":100,"techLevel":5,"alertTarget":true}}}
            """))scoutSettings=LocalScoutSettings.Parse(s.RootElement)!;
        var fog=new LocalFogStore(connection,3,scoutSettings.Revision);
        using var scouts=new LocalScoutService(connection,scoutSettings,camps,fog,world,28,time){Targets=marches,Mail=mail};
        LocalScoutService.Current=scouts;
        var swire=new LocalScoutWire(protocol,scouts,clock);
        // Explicit test setup on the clone: B owns a scout camp; no shields, no anti-scout buff; no alliances; known gold.
        Sql("DELETE FROM local_scouts WHERE character_id IN (1,2)");Sql("DELETE FROM local_scout_reports WHERE character_id IN (1,2)");
        if(Long("SELECT count(*) FROM buildings WHERE character_id=2 AND kind='28' AND level>=1")==0)
            Sql("INSERT INTO buildings(character_id,id,kind,level,x,y,state,updated_ms) VALUES(2,'prodscout-scout-camp','28',1,-1,-8,1,$1)",time.Ms);
        Sql("UPDATE local_pvp_cities SET shield_end_ms=0,shield_item_start_ms=0,shield_item_end_ms=0 WHERE character_id IN (1,2)");
        Sql("DELETE FROM local_item_buffs WHERE character_id IN (1,2)");
        if(Sql("SELECT to_regclass('local_alliance_members') IS NOT NULL") is true)Sql("DELETE FROM local_alliance_members WHERE character_id IN (1,2)");
        Sql("INSERT INTO resources(character_id,kind,amount) VALUES(2,'gold',100000) ON CONFLICT(character_id,kind) DO UPDATE SET amount=100000");
        var castle1=world.Registry.Get(WorldCharIds.Castle(1))!;var castle2=world.Registry.Get(WorldCharIds.Castle(2))!;
        var hallA=Convert.ToInt32(Sql("SELECT coalesce(max(level),1) FROM buildings WHERE character_id=1 AND kind='city_hall'"));
        var cost=100L*hallA;
        long Gold(long c)=>Long("SELECT coalesce((SELECT amount FROM resources WHERE character_id=$1 AND kind='gold'),0)",c);
        int Ack(List<Decoded> frames,int api)=>(int)frames.Last(f=>f.Name=="ApiCommAck" && (int)f.Fields["Api"]! ==api).Fields["Code"]!;
        List<Decoded> Dispatch(long target)=>Decode(protocol,swire.Handle(Req(protocol,"ApiExploreReq",new(){["Idx"]=1,["Dst"]=Pt(0,0),["TargetId"]=target}),2));
        LocalScout Scout()=>scouts.Scouts(2).Single(s=>s.Idx==1);
        void Arrive(){var s=Scout();time.Set(Math.Max(time.Ms,s.LegEndMs)+1);scouts.AdvanceAll();}
        void Home(){for(var i=0;i<4 && Scout().Phase!="idle";i++){var s=Scout();time.Set(Math.Max(time.Ms,s.LegEndMs)+1);scouts.AdvanceAll();}}
        (string Type,IReadOnlyDictionary<string,object?> Body)? Mail(long character,string key)
        {
            if(Sql("SELECT id FROM local_mails WHERE character_id=$1 AND dedupe_key=$2",character,key) is not long id)return null;
            var entity=mail.Page(character,"Report",0,500).Mails.Single(m=>m.Id==id);
            var decoded=protocol.DecodePayload("MailEntity",protocol.Encode("MailEntity",mailWire.Entity(entity)));
            var type=(string)decoded["Type"]!;
            var message=type switch{"ScoutReport"=>"ScoutReportInfo","ScoutFailReport"=>"ScoutFailReportInfo","ScoutAlertReport"=>"ScoutAlertInfo",_=>throw new InvalidDataException(type)};
            return(type,protocol.DecodePayload(message,(byte[])decoded["Body"]!));
        }
        long LastReport()=>Long("SELECT coalesce(max(id),0) FROM local_scout_reports WHERE character_id=2");
        Check(scouts.Scouts(2).Any(s=>s.Idx==1 && s.Phase=="idle"),"scout-b-ready");

        // 8039 cost
        var costFrame=Decode(protocol,swire.Handle(Req(protocol,"ApiScoutCostReq",new(){["TargetId"]=castle1.CharId}),2)).Single();
        Check(costFrame.Name=="ApiScoutCostAck" && (int)costFrame.Fields["Type"]! ==1 && (int)costFrame.Fields["SubType"]! ==4 && Convert.ToInt64(costFrame.Fields["Value"])==cost,
            "8039-cost-gold-100-per-target-hall-level "+cost);
        Check(LocalScoutWire.Handles(Req(protocol,"ApiScoutCostReq",new(){["TargetId"]=castle1.CharId})),"8039-handled-only-with-targets");
        // refusals: own city 222, non-castle 8, shield 217 (gold untouched), not enough gold 110
        Check(Ack(Dispatch(castle2.CharId),1140)==LocalScoutService.ScoutTargetInvalid && Scout().Phase=="idle","own-city-refused-222");
        Check(Ack(Dispatch(WorldCharIds.Sequenced(WorldObjectKind.Npc,1)),1140)==LocalScoutService.Forbidden,"non-castle-target-stays-8");
        var gold=Gold(2);
        void Shield(long c){using var tx=db.BeginTransaction();marches.ApplyShield(db,tx,c,c,49,3600,"prodscout-shield:"+c+":"+time.Ms,time.Ms);tx.Commit();}
        Shield(1);
        Check(Ack(Dispatch(castle1.CharId),1140)==LocalScoutService.ScoutFailShield && Gold(2)==gold && Scout().Phase=="idle","shielded-target-refused-217-no-cost");
        Sql("UPDATE local_pvp_cities SET shield_end_ms=0 WHERE character_id=1");
        Sql("UPDATE resources SET amount=$1 WHERE character_id=2 AND kind='gold'",cost-1);
        Check(Ack(Dispatch(castle1.CharId),1140)==LocalScoutService.ResNotEnough && Scout().Phase=="idle","not-enough-gold-110");
        Sql("UPDATE resources SET amount=100000 WHERE character_id=2 AND kind='gold'");

        // success: own shield of B breaks, gold paid, chase state, report + alert
        Shield(2);
        Check(marches.ShieldEnd(db,null,2)>time.Ms,"b-has-a-peace-shield-before-dispatch");
        var sent=Dispatch(castle1.CharId);
        var chase=D(sent.Single(f=>f.Name=="ApiScoutUpdateNtf").Fields,"Scout");
        var res=sent.Single(f=>f.Name=="ApiResourceNtf");
        Check(Ack(sent,1140)==1 && (int)chase["State"]! ==LocalScoutService.StateChase && (long)chase["TargetId"]! ==castle1.CharId && (int)chase["TargetCharType"]! ==3 &&
              (long)D(D(chase,"Move"),"Target")["CharId"]! ==castle1.CharId && List(res.Fields,"Res").Any(r=>(int)r["Type"]! ==4 && Convert.ToInt64(r["Value"])==100000-cost),
            "dispatch-chase-state-3-target-and-gold-paid");
        Check(Gold(2)==100000-cost && marches.ShieldEnd(db,null,2)==0,"gold-booked-and-own-shield-broken");
        Check(world.Registry.Get(WorldCharIds.Scout(2,1)) is {Kind:WorldObjectKind.Scout},"chasing-scout-on-map");
        var leg=Scout();
        Check(Math.Abs(leg.LegEndMs-leg.LegStartMs-LocalScoutService.TravelMs(WorldCastlePlacement.Distance(castle2.X,castle2.Y,castle1.X,castle1.Y),leg.Speed))<=1,
            "travel-time-distance-over-scout-speed "+(leg.LegEndMs-leg.LegStartMs)+"ms");
        var stockA=Long("SELECT coalesce((SELECT unit_count FROM armies WHERE character_id=1 AND unit_id=1),0)");
        Arrive();
        var reportId=LastReport();
        Check(Scout().Phase=="return" && (string)Sql("SELECT state FROM local_scout_reports WHERE id=$1",reportId)! =="sent","arrival-report-queued-and-sent-scout-returns");
        var report=Mail(2,"local-scout-report:"+reportId+":scout")!.Value;
        (int Type,long Value)[] plunder;
        using(var tx=db.BeginTransaction()){plunder=marches.Plunderable(db,tx,1);tx.Rollback();}
        Check(report.Type=="ScoutReport" && (long)report.Body["ScoutPlayerId"]! ==castle1.CharId && (int)D(report.Body,"Char")["Type"]! ==3 &&
              (int)report.Body["TechLevel"]! ==5 && (int)report.Body["Tech2Level"]! ==5,"scout-report-mail-type-target-techlevel");
        var ress=List(report.Body,"Ress");
        Check(ress.Count==4 && ress.All(r=>Convert.ToInt64(r["Value"])==plunder.Single(p=>p.Type==(int)r["Type"]!).Value),"report-ress-equals-plunderable "+string.Join("/",plunder.Select(p=>p.Value)));
        var troopUnits=List(D(report.Body,"Troop"),"Units");
        Check(troopUnits.Where(u=>(int)u["UnitId"]! ==1).Sum(u=>Convert.ToInt64(u["Count"]))==stockA,"report-troop-equals-home-stock-t1 "+stockA);
        Check(D(report.Body,"Durability").ContainsKey("Max") && Convert.ToDouble(D(report.Body,"Durability")["Max"])>0,"report-wall-durability");
        var alert=Mail(1,"local-scout-report:"+reportId+":target")!.Value;
        Check(alert.Type=="ScoutAlertReport" && (int)alert.Body["Reason"]! ==1 && (long)D(alert.Body,"ScoutPlayer")["PlayerId"]! ==castle2.CharId,"target-alert-mail-reason-success");
        scouts.AdvanceAll();
        Check(Long("SELECT count(*) FROM local_mails WHERE dedupe_key LIKE $1","local-scout-report:"+reportId+":%")==2,"mails-exactly-once");
        Home();
        Check(Scout().Phase=="idle" && world.Registry.Get(WorldCharIds.Scout(2,1)) is null,"scout-home-idle-off-map");

        // anti-scout item 117 (13003) on A: ScoutFailReport 218, alert BeScoutAnti 3, no report body
        using(var tx=db.BeginTransaction()){itemBuffs.Apply(db,tx,1,itemRules.Items[117],1,"prodscout:117:"+time.Ms,time.Ms);tx.Commit();}
        Check(Ack(Dispatch(castle1.CharId),1140)==1,"anti-scout-does-not-block-dispatch");
        Arrive();
        var anti=LastReport();
        var fail=Mail(2,"local-scout-report:"+anti+":scout")!.Value;
        var antiAlert=Mail(1,"local-scout-report:"+anti+":target")!.Value;
        Check(fail.Type=="ScoutFailReport" && (int)fail.Body["Code"]! ==LocalScoutService.ScoutFailAntiScout && (int)antiAlert.Body["Reason"]! ==3,
            "anti-scout-fail-218-lc-scout-fail-anti-alert-reason-3");
        Home();
        Sql("DELETE FROM local_item_buffs WHERE character_id=1");

        // shield raised during the travel: ScoutFailReport 217, alert BeScoutShield 2
        Check(Ack(Dispatch(castle1.CharId),1140)==1,"dispatch-without-shield");
        Sql("UPDATE local_pvp_cities SET shield_end_ms=$1 WHERE character_id=1",time.Ms+24*3600_000L);
        Arrive();
        var shielded=LastReport();
        Check(Mail(2,"local-scout-report:"+shielded+":scout")!.Value is {Type:"ScoutFailReport"} f2 && (int)f2.Body["Code"]! ==LocalScoutService.ScoutFailShield &&
              (int)Mail(1,"local-scout-report:"+shielded+":target")!.Value.Body["Reason"]! ==2,"shield-on-arrival-fail-217-alert-reason-2");
        Home();
        Sql("UPDATE local_pvp_cities SET shield_end_ms=0 WHERE character_id=1");

        // recall while chasing: return from the midpoint, no report
        var before=LastReport();
        Dispatch(castle1.CharId);
        var mid=Scout();time.Set(mid.LegStartMs+(mid.LegEndMs-mid.LegStartMs)/2);
        var recall=Decode(protocol,swire.Handle(Req(protocol,"ApiReceiveScoutReq",new(){["Idx"]=1}),2));
        Check(Ack(recall,1141)==1 && Scout().Phase=="return" && Scout().TargetId==0,"recall-while-chasing-returns");
        Home();
        Check(LastReport()==before,"recall-produces-no-report");

        // restart: arrival during downtime is applied (once) by a new service instance
        Dispatch(castle1.CharId);
        time.Set(Scout().LegEndMs+1);
        using(var restarted=new LocalScoutService(connection,scoutSettings,camps,new LocalFogStore(connection,3,scoutSettings.Revision),world,28,time){Targets=marches,Mail=mail})
        {
            restarted.AdvanceAll();restarted.AdvanceAll();
            var id=LastReport();
            Check(id>before && Long("SELECT count(*) FROM local_mails WHERE dedupe_key LIKE $1","local-scout-report:"+id+":%")==2,"restart-arrival-reported-once");
        }
        Home();
        // without the target hook (local-scout-v1 only): unchanged refusal 8
        scouts.Targets=null;
        Check(Ack(Dispatch(castle1.CharId),1140)==LocalScoutService.Forbidden,"without-targets-hook-1140-target-stays-8");
        scouts.Targets=marches;
        LocalScoutService.Current=null;LocalItemBuffStore.Current=null;LocalBuffs.ConfigureItems(null);LocalBuffs.Configure(null);
        Console.WriteLine("PRODSCOUT_COMPONENT_CHECKS_PASSED="+_passed);
    }

    private static long Check2(bool ok,string name,long value){Check(ok,name);return value;}
    private static IReadOnlyDictionary<string,object?> D(IReadOnlyDictionary<string,object?> f,string k)=>(IReadOnlyDictionary<string,object?>)f[k]!;
    private static List<IReadOnlyDictionary<string,object?>> List(IReadOnlyDictionary<string,object?> f,string k)=>
        f.GetValueOrDefault(k) is System.Collections.IEnumerable e && f[k] is not string?e.Cast<IReadOnlyDictionary<string,object?>>().ToList():[];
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
