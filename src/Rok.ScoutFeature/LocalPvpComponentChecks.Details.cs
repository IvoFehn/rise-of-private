using System.Text.Json;
using System.Text.Json.Nodes;
using Npgsql;
using Rok.Persistence;
using Rok.PowerV131;
using Rok.ProtocolInputs;

// Real-database component checks for local-pvp-v2 (feature/pvp-details, docs/local-rules/pvp.md) with characters 1 and 2 on
// an owned disposable rok_dgwt_* clone (scripts/Test-LocalPvpDetails.ps1): newbie shield (show, block 5027, break on attack,
// expiry push), war alerts (AlertNtf/AlertDismissNtf, 8020, AllianceAlertNtf/1150/dismiss), kill points and statistics (stats
// table, profile patch, journal), troop power after losses, daily plunder limit (cut, refund, report, 4313), forced relocation
// at wall 0 (incoming attack turns home, RelocateNtf, wall restored), stay after battle (IdleStation) against a barbarian,
// rally on a foreign alliance flag (destroyed), aggressive-rally answers and v1 behaviour without the section.
// Explicit test aids on the clone are marked as such. No client, no socket.
public static partial class LocalPvpComponentChecks
{
    public static void RunDetails(string cloneReceipt)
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
        var details=pvpSettings.Details??throw new InvalidDataException("pvp.details (local-pvp-v2) must be enabled in the checked config");
        var combatSettings=LocalCombatSettings.Load(configPath)??throw new InvalidDataException("combat must be enabled");
        var marchSettings=LocalMarchSettings.Load(configPath)??throw new InvalidDataException("marches must be enabled");
        Check(details.Revision=="local-pvp-v2" && pvpSettings.Revision=="local-pvp-v1","config-pvp-v1-with-details-v2");
        using(var plainDoc=JsonDocument.Parse("{\"pvp\":{\"enabled\":true,\"revision\":\"local-pvp-v1\"}}"))
            Check(LocalPvpSettings.Parse(plainDoc.RootElement) is {Details:null},"without-details-section-v1-only");

        // ---- recovered original inputs, exactly as the host builds them (same as Run)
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
        // Test variants of the own rules (explicit, documented): short battles, rally without Castle, 600 s newbie shield.
        LocalPvpRules Variant(Func<LocalPvpDetailsSettings,LocalPvpDetailsSettings> d,Func<LocalPvpSettings,LocalPvpSettings>? s=null)=>
            LocalPvpRules.FromTables(Table,(s??(x=>x))(pvpSettings with{MaxTicks=30,RequireCastleBuilding=false,CapacityWithoutCastle=25000,PrepareFactor=0.01})
                with{Details=d(details)},combat);
        var rules=LocalPvpRules.FromTables(Table,pvpSettings,combat);
        Check(rules.NewbieSeconds==172_800 && rules.PlunderDailyLimit==200_000_000 && rules.Tier(1)==1 && rules.UnitTier.Values.Distinct().Count()==5,
            "original-newbie-172800-snatchlimit-200m-training-tiers");
        var quick=Variant(d=>d with{NewbieSeconds=600});
        using var service=new LocalMarchService(connection,marchRules,world,protocol,mail,time,new Random(23));
        service.Initialize();
        service.EnableCombat(combat,rewards,hospital,commanders,mail);
        service.EnablePvp(quick,mail);service.EnablePvp(quick,mail);
        using var db=new NpgsqlConnection(connection);db.Open();
        object? Sql(string sql,params object[] args)=>WorldObjectRegistry.Scalar(db,null,sql,args);
        Check(Sql("SELECT to_regclass('local_war_alerts') IS NOT NULL AND to_regclass('local_pvp_kill_stats') IS NOT NULL AND to_regclass('local_pvp_relocations') IS NOT NULL") is true &&
              (string)Sql("SELECT pg_get_constraintdef(oid) FROM pg_constraint WHERE conname='local_pvp_battles_kind_check'")! is var kc && kc.Contains("building"),"v2-schema-idempotent");
        var wire=new LocalMarchWire(service);var pvpWire=new LocalPvpWire(service);
        long Res(long c,string kind)=>(long)Sql("SELECT amount FROM resources WHERE character_id=$1 AND kind=$2",c,kind)!;
        long Rss(long c)=>Res(c,"food")+Res(c,"wood")+Res(c,"stone")+Res(c,"gold");
        long Mails(long c,string prefix)=>(long)Sql("SELECT count(*) FROM local_mails WHERE character_id=$1 AND dedupe_key LIKE $2",c,prefix+"%")!;
        void Home(long c){for(var i=0;i<8;i++){var a=service.Active(c);if(a.Count==0)break;time.Set(a.Max(m=>Math.Max(m.LegEndMs,m.LegStartMs))+1);service.Advance();
            foreach(var x in service.Active(c).Where(x=>x.State is "stationed" or "gathering"))service.Recall(x.Account,x.Character,x.Id);}}
        void Fight(long march){for(var i=0;i<120 && service.Get(march) is {State:"fighting" or "moving"};i++){time.Set(time.Ms+combatSettings.TickMs*10);service.Advance();}}
        List<Decoded> Push(long c,ref long cursor){var ch=wire.Changes(c,cursor);cursor=ch.Cursor;return ch.Bytes is null?[]:Decode(protocol,ch.Bytes);}
        Dictionary<string,object?> Attack(long count,long target,bool stay=false)
        {
            var f=new Dictionary<string,object?>
            {
                ["Heros"]=new object[]{new Dictionary<string,object?>{["HeroId"]=14,["Label"]=1,["Level"]=1}},
                ["Units"]=new object[]{new Dictionary<string,object?>{["UnitId"]=1,["Count"]=count}},["Dst"]=Pt(0,0),["TargetId"]=target,
                ["Offensive"]=true,["ObstacleMode"]=0,["Tactics"]=0,["ReinforceType"]=0,["AggressiveMove"]=false,["PowerEvaluation"]=0,["MoveBitFlag"]=0L
            };
            if(stay)f["IdleStation"]=true;
            return f;
        }
        long Dispatch(long c,Dictionary<string,object?> f,int expect=1)
        {
            var frames=Decode(protocol,wire.Handle(Req(protocol,"ApiDispatchTroopReq",f),c,c,2).Bytes!);
            var ack=frames.First(x=>x.Name is "ApiDispatchTroopAck" or "ApiCommAck");
            var code=(int)ack.Fields["Code"]!;
            if(code!=expect)throw new InvalidOperationException("PVP_CHECK_FAILED dispatch code "+code+" expected "+expect);
            return code==1?(long)List(D(ack.Fields,"Square"),"Troops").Single()["TroopId"]!:0;
        }

        // ---- clean slate on the owned clone (explicit test aids): no alliance, troops home, balances
        if(Sql("SELECT to_regclass('local_alliance_members') IS NOT NULL") is true)Sql("DELETE FROM local_alliance_members WHERE character_id IN (1,2)");
        Home(1);Home(2);
        Sql("UPDATE armies SET unit_count=greatest(unit_count,3000) WHERE character_id IN (1,2) AND unit_id=1");
        foreach(var kind in new[]{"food","wood","stone","gold"})Sql("UPDATE resources SET amount=greatest(amount,20000000) WHERE character_id IN (1,2) AND kind=$1",kind);
        Sql("UPDATE local_pvp_cities SET shield_end_ms=0,shield_item_start_ms=0,shield_item_end_ms=0,warfever_end_ms=0,burn_until_ms=0,newbie_broken_ms=0 WHERE character_id IN (1,2)");
        // Explicit test aids: the raw troop balances above bypass the power peak bookkeeping (peak raised so NativePowerStore.Read
        // accepts them; only differences are checked) and barbarian AP for the stay-after-battle scenario.
        Sql("UPDATE native_power_v105_state SET peak=greatest(peak,1000000000000) WHERE character_id IN (1,2)");
        Sql("UPDATE local_combat_players SET ap=greatest(ap,1000),ap_ms=$1 WHERE character_id=1",time.Ms);
        var createdBefore=(DateTime)Sql("SELECT created_at FROM characters WHERE id=1")!;
        var castle1=world.Registry.Get(1_000_001)!;var castle2=world.Registry.Get(1_000_002)!;
        var hall1=(int)(Sql("SELECT max(level) FROM buildings WHERE character_id=1 AND kind='city_hall'") as int? ?? 1);
        var hall2=(int)(Sql("SELECT max(level) FROM buildings WHERE character_id=2 AND kind='city_hall'") as int? ?? 1);
        Check(hall1<details.NewbieMaxHall && hall2>=details.NewbieMaxHall && service.Active(1).Count==0 && service.Active(2).Count==0,"start-hall1-below-10-hall2-10-no-marches "+hall1+"/"+hall2);
        LocalGatewayDispatcher Dispatcher(long a,long c)=>new(protocol,new PostgresNativeGameStore(connection,a,c),clock);
        var s1=world.Open(new PostgresNativeGameStore(connection,1,1),Dispatcher(1,1));
        var s2=world.Open(new PostgresNativeGameStore(connection,2,2),Dispatcher(2,2));
        s1.EnterWorldMap();s2.EnterWorldMap();

        // ================================================================ A newbie shield
        // Explicit test aid: character 1 is "created now" (manual clock); the 600 s variant replaces 172 800 s.
        Sql("UPDATE characters SET created_at=to_timestamp($1::double precision/1000) WHERE id=1",time.Ms);
        var created=(long)Sql("SELECT (extract(epoch FROM created_at)*1000)::bigint FROM characters WHERE id=1")!;
        var login1=Decode(protocol,pvpWire.Login(1));
        var nb=login1.Single(f=>f.Name=="ApiShieldUpdateNtf").Fields;
        Check((long)nb["ShieldEndTime"]! ==created+600_000 && (long)nb["ShieldItemEndTime"]! ==0 && service.NewbieEnd(2)==0,"newbie-shield-login-shieldupdatentf-ms-hall-below-10-only");
        Check((long)Sql("SELECT newbie_end_ms FROM local_pvp_cities WHERE character_id=1")! ==created+600_000,"newbie-end-published-at-login");
        world.PumpOnce();
        Check(Decode(protocol,s2.CharReq(Req(protocol,"ApiCharReq",new(){["CharId"]=castle1.CharId}))).Single() is {Name:"ApiCharAck"} nca &&
              (long)D(nca.Fields,"Castle")["ShieldEndTime"]! ==created+600_000,"newbie-shield-visible-on-castle");
        var blocked=Decode(protocol,wire.Handle(Req(protocol,"ApiDispatchTroopReq",Attack(10,castle1.CharId)),2,2,2).Bytes!).Single();
        Check((int)blocked.Fields["Code"]! ==LocalMarchService.CantAttackWithShield && Near(D(blocked.Fields,"Dst"),castle1.X,castle1.Y) && service.Active(2).Count==0,
            "attack-on-newbie-5027-with-dst");
        var cursor1=service.Watermark(1);
        var breaker=Dispatch(1,Attack(10,castle2.CharId));
        Check(service.NewbieEnd(1)==0 && (long)Sql("SELECT newbie_broken_ms FROM local_pvp_cities WHERE character_id=1")! ==time.Ms &&
              Push(1,ref cursor1).Any(f=>f.Name=="ApiShieldUpdateNtf" && (long)f.Fields["ShieldEndTime"]! ==0),"own-attack-ends-newbie-shield-with-push");
        Decode(protocol,wire.Handle(Req(protocol,"ApiReceiveTroopReq",new(){["TroopId"]=breaker}),1,1,2).Bytes!);Home(1);
        // expiry: explicit reset of the broken marker, then the clock passes the 600 s
        Sql("UPDATE local_pvp_cities SET newbie_broken_ms=0 WHERE character_id=1");
        Decode(protocol,pvpWire.Login(1));
        Check(service.NewbieEnd(1)==created+600_000,"newbie-shield-active-again-after-test-reset");
        cursor1=service.Watermark(1);
        time.Set(created+600_001);
        Check(service.NewbieTransitions()==1 && service.NewbieTransitions()==0 && service.NewbieEnd(1)==0,"newbie-expiry-transition-once");
        Check(Push(1,ref cursor1).Any(f=>f.Name=="ApiShieldUpdateNtf" && (long)f.Fields["ShieldEndTime"]! ==0),"newbie-expiry-pushes-shieldupdatentf-0");

        // ================================================================ B alerts, kill points, statistics, troop power
        var allianceSettings=LocalGameRules.Current.Alliance??throw new InvalidDataException("alliance section required");
        var allianceRules=LocalAllianceRules.FromTables(n=>Table(n),allianceSettings);
        using var alliances=new LocalAllianceStore(connection,allianceRules,time);
        Sql("UPDATE resources SET amount=amount+10000 WHERE character_id IN (1,2) AND kind='gems'"); // explicit test balance (alliance founding)
        var allianceA=alliances.Create(1,1,"Pvp Two A","PVA","1",1,"",true,1,0).AllianceId;
        Check(allianceA>0 && service.AllianceAlerts(1).Count==0,"defender-alliance-without-alerts");
        // Explicit test aid: the defender holds exactly 300 T1 at home (other stocks emptied for this scenario).
        var savedStock=new List<(string Table,int Unit,long Count)>();
        foreach(var table in new[]{"native_training_unit_stock","local_troop_stock"})
            if(Sql("SELECT to_regclass($1) IS NOT NULL",table) is true)
            {
                using(var c=new NpgsqlCommand($"SELECT unit_id,unit_count FROM {table} WHERE character_id=1 AND unit_count>0",db))using(var r=c.ExecuteReader())
                    while(r.Read())savedStock.Add((table,r.GetInt32(0),r.GetInt64(1)));
                Sql($"UPDATE {table} SET unit_count=0 WHERE character_id=1");
            }
        Sql("UPDATE armies SET unit_count=300 WHERE character_id=1 AND unit_id=1");
        var power1=power.Read(1,1).TroopPower;var power2=power.Read(2,2).TroopPower;
        cursor1=service.Watermark(1);
        var attack=Dispatch(2,Attack(150,castle1.CharId));
        var am=service.Get(attack)!;
        Check(service.RefreshWarAlerts()>=1 && service.OpenWarAlerts(1) is [{Type:1} oa] && oa.Trigger==attack && oa.ArriveMs==am.LegEndMs && oa.Attacker==2 && oa.Alliance==allianceA,
            "attack-alert-open-for-defender");
        var alertFrames=Push(1,ref cursor1);
        var ntf=alertFrames.Single(f=>f.Name=="ApiAlertNtf");
        var info=List(ntf.Fields,"Infos").Single();
        Check((long)info["Trigger"]! ==attack && Convert.ToInt32(info["Type"])==1 && Convert.ToInt32(info["TargetType"])==3 && (long)info["ArriveTime"]! ==am.LegEndMs &&
              (string)info["TriggerName"]! !="" && (long)info["SelfCharId"]! ==castle1.CharId && D(info,"AlertPos").ContainsKey("X") &&
              List(info,"Troops").Single() is var at && List(at,"SUnits").Single()["Count"] is int sc && sc==150 && List(at,"Heros").Count==1,"alertntf-8018-lua-fields");
        var allyNtf=alertFrames.Single(f=>f.Name=="ApiAllianceAlertNtf").Fields;
        Check((long)allyNtf["AtkerId"]! ==attack && (long)allyNtf["DeferId"]! ==castle1.CharId && Convert.ToInt32(allyNtf["DeferCharType"])==3 &&
              (long)D(allyNtf,"AtkerSquare")["PlayerId"]! ==castle2.CharId && D(allyNtf,"AtkerSquare").ContainsKey("Char") && allyNtf.ContainsKey("TroopLimit"),"alliance-alert-ntf-1152-fields");
        var page=Decode(protocol,pvpWire.Handle(Req(protocol,"ApiAlertReq",new()),1,1).Bytes);
        Check(page.Count==2 && page[0].Name=="ApiAlertNtf" && List(page[0].Fields,"Infos").Single()["Trigger"] is long pt && pt==attack &&
              page[1].Name=="ApiCommAck" && (int)page[1].Fields["Code"]! ==1 && (int)page[1].Fields["Api"]! ==8020,"alert-req-8020-list-and-commack");
        var war=Decode(protocol,pvpWire.Handle(Req(protocol,"ApiAllianceAlertReq",new()),1,1).Bytes).Single();
        Check(war.Name=="ApiAllianceAlertAck" && List(war.Fields,"List").Single()["AtkerId"] is long wa && wa==attack,"alliance-alert-1150-list");
        Check(Decode(protocol,pvpWire.Login(1)).Any(f=>f.Name=="ApiAlertNtf"),"login-includes-open-alerts");
        time.Set(am.LegEndMs);service.Advance();
        var battle=service.PvpBattlesOf(attack).Single();
        Check(battle.State=="fighting" && service.RefreshWarAlerts()>=0 && service.OpenWarAlerts(1).Count==0,"alert-ends-on-arrival");
        var dismiss=Push(1,ref cursor1);
        Check(dismiss.Any(f=>f.Name=="ApiAlertDismissNtf" && List2(f.Fields,"Trigger").Contains(attack)) &&
              dismiss.Any(f=>f.Name=="ApiAllianceAlertDismissNtf" && List2(f.Fields,"Trigger").Contains(attack)),"alert-dismiss-8019-and-1153");
        Fight(attack);
        var ended=service.PvpBattlesOf(attack).Single();
        Check(ended.State is "won" or "lost" or "retreated","kill-battle-ended "+ended.State);
        service.Advance();
        var city=ended.Def.Single(s=>s.Kind=="city");var atkSide=ended.Atk.Single();
        var defLost=city.Wounded.Values.Sum()+city.Dead.Values.Sum();var atkLost=atkSide.Wounded.Values.Sum()+atkSide.Dead.Values.Sum();
        var k2=service.KillStats(2);var k1=service.KillStats(1);
        Check(defLost>0 && k2.Kills[0]==defLost && k2.Kill==defLost && k2.Score==(long)Math.Floor(defLost*0.2) && k1.Kills[0]==atkLost && k2.Lost==atkLost && k1.Lost==defLost,
            "kill-points-t1-0.2-both-sides "+defLost+"/"+atkLost);
        Check(k2.Wins+k2.Losses==1 && k1.Wins+k1.Losses==1 && (ended.State=="won"?k2.Wins==1:k1.Wins==1),"fight-win-lose-counted");
        Check((long)Sql("SELECT count(*) FROM local_pvp_details_done WHERE battle_id=$1",ended.Id)! ==1 && service.SettlePvpDetails()==0 && service.KillStats(2).Kill==defLost,
            "kill-stats-exactly-once");
        if(Sql("SELECT to_regclass('local_progress_v1_events') IS NOT NULL") is true)
            Check((long)Sql("SELECT coalesce(sum(amount),0)::bigint FROM local_progress_v1_events WHERE character_id=2 AND source LIKE $1","pvp-kill:"+ended.Id+":%")! ==defLost,
                "kill-units-in-progress-journal");
        // Troop power: defender loses the power of its wounded+dead (hospital does not count), attacker the power of its dead.
        Home(2);
        var after1=power.Read(1,1).TroopPower;var after2=power.Read(2,2).TroopPower;
        Check(after1==power1-combat.Power(Sum2(city.Wounded,city.Dead)) && after2==power2-combat.Power(atkSide.Dead),"troop-power-recalculated-after-losses "+power1+"->"+after1+" "+power2+"->"+after2);
        // profile (ApiPlayerInfoAck of a foreign and of the own player): Fight/Player kill fields patched
        var profile=protocol.Frame("ApiPlayerInfoAck",new Dictionary<string,object?>
        {
            ["Player"]=new Dictionary<string,object?>{["PlayerId"]=castle2.CharId,["Name"]="B",["Avatar"]="1",["ServerId"]=1,["Power"]=1L},
            ["Fight"]=new Dictionary<string,object?>{["UnitKill"]=0L,["UnitLost"]=0L,["UnitHealing"]=0L,["FightLose"]=0L,["FightWin"]=0L,["PowerPeak"]=5L,["ScoutTimes"]=0L,["UnitKillScore"]=0L}
        });
        var patched=Decode(protocol,pvpWire.Prepare(protocol.Frame("ApiCommAck",new Dictionary<string,object?>{["Api"]=1,["Code"]=1}).Concat(profile).ToArray()));
        var fight=D(patched[1].Fields,"Fight");
        Check(patched.Count==2 && patched[0].Name=="ApiCommAck" && (long)fight["UnitKill"]! ==defLost && (long)fight["UnitKillScore"]! ==k2.Score && (long)fight["PowerPeak"]! ==5 &&
              (long)fight["UnitLost"]! ==atkLost && List(fight,"TiersKill").Single(t=>(int)t["Tier"]! ==1)["Kill"] is long tk && tk==defLost &&
              (long)D(patched[1].Fields,"Player")["KillScore"]! ==k2.Score && (long)D(patched[1].Fields,"Player")["Kill"]! ==defLost,"profile-playerinfoack-kill-statistics");

        // ================================================================ F rally on a foreign alliance flag
        Check(alliances.Disband(1,1,allianceA).Code==1,"defender-test-alliance-disbanded");
        service.EnableTerritory(alliances);
        var seed=LocalAllianceStore.ParseSeed("{\"key\":\"pvp2-building-"+time.Ms+"\",\"owner\":1,\"members\":[],\"name\":\"Flag Owner\",\"abbr\":\"FLO\",\"fund\":2000000,"+
            "\"extraMembers\":19,\"extraPower\":2000000,\"fullTechniques\":[101],\"prebuiltFortress\":true}"); // 1 member + 19 = 20 players (fortress row)
        var seeded=alliances.ApplySeed(seed);
        var seededBuildings=alliances.AllianceBuildings(alliances.AllianceOf(1));
        Check(seeded.Contains("prebuilt: fortress",StringComparison.Ordinal) && seededBuildings.Any(b=>b.Done),
            "seed-foreign-alliance-with-completed-flag "+seeded+" "+string.Join(",",seededBuildings.Select(b=>b.Type+":"+b.State)));
        var flag=seededBuildings.Where(b=>b.Done).OrderBy(b=>b.Type==1?0:1).First(); // the flag, else the fortress
        var allianceB=alliances.Create(2,2,"Pvp Two B","PVB","1",1,"",true,1,0).AllianceId;
        Check(allianceB>0,"rally-alliance-b");
        Dictionary<string,object?> RallyReq(long count,long target)=>new()
        {
            ["Heros"]=new object[]{new Dictionary<string,object?>{["HeroId"]=14,["Label"]=1,["Level"]=1}},
            ["Units"]=new object[]{new Dictionary<string,object?>{["UnitId"]=1,["Count"]=count}},["TargetId"]=target,["PrepareTime"]=300000L
        };
        var created2=Decode(protocol,pvpWire.Handle(Req(protocol,"ApiCreateRallyReq",RallyReq(200,flag.Id)),2,2).Bytes);
        Check(created2.Any(f=>f.Name=="ApiCommAck" && (int)f.Fields["Code"]! ==1),"rally-on-foreign-flag-created");
        var rallyList=Decode(protocol,pvpWire.Handle(Req(protocol,"ApiRallyListReq",new()),2,2).Bytes).Single();
        var target=D(List(rallyList.Fields,"RallyList").Single(),"TargetInfo");
        Check(Convert.ToInt32(target["Type"])==7 && Convert.ToInt32(target["AllianceBuildingType"])==flag.Type && (string)target["AsAbbr"]! =="FLO" && (long)target["TargetId"]! ==flag.Id,
            "maprally-targetinfo-alliance-building-7");
        var ownFlag=Decode(protocol,pvpWire.Handle(Req(protocol,"ApiCreateRallyReq",RallyReq(10,alliances.AllianceBuildings(allianceB).FirstOrDefault()?.Id??flag.Id)),1,1).Bytes).Single();
        Check((int)ownFlag.Fields["Code"]! !=1,"rally-on-own-or-without-castle-refused");
        var captain=service.Active(2).Single();
        for(var i=0;i<20 && service.PvpBattlesOf(captain.Id).All(b=>b.State is "marching" or "fighting");i++){time.Set(time.Ms+5000);service.Advance();
            if(service.Get(captain.Id) is {State:"moving"} mv)time.Set(mv.LegEndMs);service.Advance();}
        var fb=service.PvpBattlesOf(captain.Id).Single();
        Check(fb.Kind=="building" && fb.State=="won" && alliances.Building(flag.Id) is {State:"removed"} && world.Registry.Get(flag.Id) is null &&
              (string)Sql("SELECT removed_reason FROM local_alliance_buildings WHERE id=$1",flag.Id)! =="pvp-destroyed","rally-wins-and-destroys-flag");
        service.SettlePvpFollowUps();
        Check(Mails(2,"local-pvp:"+fb.Id+":")==1 && Mails(1,"local-pvp:"+fb.Id+":")==1,"building-rally-reports-attacker-and-owning-alliance-leader");
        Home(2);
        // rally alert: a rally against city 1 is an AlertTypeRally (4) for the defender only (the alliance sees it in BeRallyList)
        cursor1=service.Watermark(1);
        Check(Decode(protocol,pvpWire.Handle(Req(protocol,"ApiCreateRallyReq",RallyReq(100,castle1.CharId)),2,2).Bytes).Any(f=>f.Name=="ApiCommAck" && (int)f.Fields["Code"]! ==1),
            "rally-on-city-created");
        var rallyCaptain=service.Active(2).Single();
        service.RefreshWarAlerts();
        Check(service.OpenWarAlerts(1) is [{Type:4} ra] && ra.Trigger==rallyCaptain.Id && ra.ArriveMs>rallyCaptain.CreatedMs &&
              Push(1,ref cursor1).Single(f=>f.Name=="ApiAlertNtf") is var rn && List(rn.Fields,"Infos").Single()["Trigger"] is long rt && rt==rallyCaptain.Id &&
              service.AllianceAlerts(1).Count==0,"rally-alert-type-4-for-defender");
        Check((int)Decode(protocol,pvpWire.Handle(Req(protocol,"ApiCancelRallyReq",new()),2,2).Bytes).Single().Fields["Code"]! ==1 && service.RefreshWarAlerts()>=1 &&
              service.OpenWarAlerts(1).Count==0 && Push(1,ref cursor1).Any(f=>f.Name=="ApiAlertDismissNtf"),"rally-cancel-dismisses-alert");
        Home(2);

        // ================================================================ C daily plunder limit
        // Explicit test aids: defender without troops (undefended city), limit 300 per day (variant), A above storage protection.
        Sql("UPDATE armies SET unit_count=0 WHERE character_id=1 AND unit_id=1");
        service.EnablePvp(Variant(d=>d with{NewbieSeconds=600,PlunderDailyLimit=300}),mail);
        Check(service.Pvp!.PlunderDailyLimit==300 && Decode(protocol,pvpWire.Handle(Req(protocol,"ApiRssTransportStatReq",new()),2,2).Bytes).Single() is {Name:"ApiRssTransportStatAck"} rts &&
              (long)rts.Fields["SnatchLimit"]! ==300,"rss-transport-stat-4313-snatchlimit-is-plunder-limit");
        var rss1=Rss(1);var usedBefore=service.PlunderedToday(2);
        var p1=Dispatch(2,Attack(200,castle1.CharId));
        time.Set(service.Get(p1)!.LegEndMs);service.Advance();
        var pb=service.PvpBattlesOf(p1).Single();
        var loot1=JsonNode.Parse(pb.LootJson)!.AsArray().Sum(n=>n!["amount"]!.GetValue<long>());
        Check(pb.State=="won" && usedBefore==0 && loot1==300 && service.PlunderedToday(2)==300 && Rss(1)==rss1-300 &&
              (long)Sql("SELECT coalesce(sum(amount),0)::bigint FROM local_pvp_loot WHERE march_id=$1",p1)! ==300,"plunder-cut-to-daily-limit-rest-refunded "+loot1);
        Check((long)Sql("SELECT capped FROM local_pvp_details_done WHERE battle_id=$1",pb.Id)! >0,"plunder-cut-recorded");
        var report=Report(protocol,mailWire,mail,db,2,pb.Id);
        Check(report["Attacks"]!.AsObject().Single().Value!["SelfRobRess"]!.AsArray().Sum(n=>n!["Value"]!.GetValue<long>())==300,"attacker-report-shows-limited-plunder");
        var food2=Res(2,"food");Home(2);
        Check(Res(2,"food")-food2==JsonNode.Parse(pb.LootJson)!.AsArray().Where(n=>n!["res"]!.GetValue<int>()==1).Sum(n=>n!["amount"]!.GetValue<long>()),"limited-loot-credited-at-home");
        // the wall of the undefended city burns; second attack the same day: nothing left to plunder
        Sql("UPDATE local_pvp_cities SET burn_until_ms=0 WHERE character_id=1");
        var rss1b=Rss(1);
        var p2=Dispatch(2,Attack(200,castle1.CharId));
        time.Set(service.Get(p2)!.LegEndMs);service.Advance();
        var pb2=service.PvpBattlesOf(p2).Single();
        Check(pb2.State=="won" && JsonNode.Parse(pb2.LootJson)!.AsArray().Count==0 && Rss(1)==rss1b && service.PlunderedToday(2)==300,"daily-limit-reached-no-more-plunder");
        Home(2);

        // ================================================================ D relocation at wall 0
        service.EnablePvp(Variant(d=>d with{NewbieSeconds=600}),mail);
        var from=world.Registry.Get(castle1.CharId)!;
        var incoming=Dispatch(2,Attack(50,castle1.CharId));
        // Explicit test aid: the wall of city 1 is at 0 while an attack is on its way.
        Sql("UPDATE local_pvp_cities SET durability=0,durability_ms=$1,burn_until_ms=0 WHERE character_id=1",time.Ms);
        cursor1=service.Watermark(1);
        Check(service.RelocateBurnedOut()==1 && service.RelocateBurnedOut()==0,"wall-0-relocates-once");
        var moved=world.Registry.Get(castle1.CharId)!;
        Check((moved.X!=from.X || moved.Y!=from.Y) && service.LastRelocation(1) is {} lr && lr.FromX==from.X && lr.ToX==moved.X,"castle-moved-and-recorded");
        Check(service.CityState(1) is {Burning:false} cs1 && cs1.Durability==cs1.DurabilityMax,"wall-restored-after-relocation");
        Check(service.Get(incoming) is {State:"returning"} && service.PvpBattlesOf(incoming).Single().State=="cancelled","incoming-attack-turns-home-target-moved");
        var relocated=Push(1,ref cursor1);
        var rel=relocated.SingleOrDefault(f=>f.Name=="ApiRelocateNtf")?.Fields;
        Check(rel is not null && Convert.ToInt32(rel["Type"])==5 && Near(D(D(rel,"Castle"),"Char"),"Pos",moved.X,moved.Y) && Near(D(rel,"From"),from.X,from.Y) &&
              (long)D(D(rel,"Castle"),"Char")["Id"]! ==castle1.CharId && relocated.Any(f=>f.Name=="ApiCityWallNtf"),"relocate-ntf-1036-system-type-5");
        Home(2);
        // end to end: a won attack with a huge wall hit (variant) brings the wall to 0 -> relocation in the same advance
        service.EnablePvp(Variant(d=>d with{NewbieSeconds=600},s=>s with{WallHit=1_000_000}),mail);
        var before=world.Registry.Get(castle1.CharId)!;
        var hit=Dispatch(2,Attack(50,castle1.CharId));
        time.Set(service.Get(hit)!.LegEndMs);service.Advance();
        var hb=service.PvpBattlesOf(hit).Single();
        Check(hb.State=="won" && hb.WallJson is { } wj && JsonNode.Parse(wj)!["after"]!.GetValue<double>()==0,"won-attack-huge-wall-hit-to-0 "+hb.State+" "+hb.WallJson);
        time.Set(time.Ms+1500);service.Advance();
        var after=world.Registry.Get(castle1.CharId)!;
        Check((after.X!=before.X || after.Y!=before.Y) && service.CityState(1).Durability>0,"won-attack-wall-0-relocation-end-to-end");
        Home(2);
        castle1=world.Registry.Get(castle1.CharId)!;
        service.EnablePvp(quick,mail);
        // restore the defender's troops (explicit test aid)
        Sql("UPDATE armies SET unit_count=3000 WHERE character_id=1 AND unit_id=1");
        foreach(var (table,unit,count) in savedStock)Sql($"UPDATE {table} SET unit_count=$1 WHERE character_id=1 AND unit_id=$2",count,unit);

        // ================================================================ E stay after battle (IdleStation, barbarian)
        var bar=service.SpawnBarbarianAt(castle1.X+20,castle1.Y+20,1);
        var stay=Dispatch(1,Attack(500,bar.Id,stay:true));
        Check((long)Sql("SELECT count(*) FROM local_pvp_stay WHERE march_id=$1",stay)! ==1,"idle-station-remembered");
        time.Set(service.Get(stay)!.LegEndMs);service.Advance();
        Fight(stay);
        var stayed=service.Get(stay)!;
        Check(stayed.State=="stationed" && stayed.Purpose=="station" && Math.Abs(stayed.ToX-stayed.FromX)<1e-9 && world.Registry.Get(stay) is not null,"stay-after-battle-stationed-at-battle-position");
        Check((long)Sql("SELECT count(*) FROM local_march_events WHERE march_id=$1 AND kind='stay'",stay)! ==1 && service.ApplyStays()==0,"stay-applied-once");
        service.Recall(1,1,stay);Home(1);
        var bar2=service.SpawnBarbarianAt(castle1.X+25,castle1.Y-20,1);
        var noStay=Dispatch(1,Attack(500,bar2.Id));
        time.Set(service.Get(noStay)!.LegEndMs);service.Advance();Fight(noStay);
        Check(service.Get(noStay)!.State is "returning" or "done","without-idle-station-march-goes-home");
        Home(1);

        // ================================================================ G aggressive-rally answers, v1 without details
        var agg=Decode(protocol,pvpWire.Handle(Req(protocol,"ApiGetCanAggressiveRallyCharReq",new(){["CharId"]=castle2.CharId}),2,2).Bytes).Single();
        Check(agg.Name=="ApiGetCanAggressiveRallyCharAck" && List(agg.Fields,"List").Count==0,"aggressive-rally-4861-empty-list");
        var pos=Decode(protocol,pvpWire.Handle(Req(protocol,"ApiGetAggressiveRallyCampPosReq",new(){["CharId"]=castle2.CharId}),2,2).Bytes).Single();
        Check(pos.Name=="ApiGetAggressiveRallyCampPosAck" && Near(D(pos.Fields,"pos"),castle2.X,castle2.Y),"aggressive-rally-4864-pos");
        service.EnablePvp(LocalPvpRules.FromTables(Table,pvpSettings with{Details=null},combat),mail);
        Check(service.NewbieEnd(1)==0 && pvpWire.Prepare(profile).SequenceEqual(profile) &&
              (int)Decode(protocol,pvpWire.Handle(Req(protocol,"ApiAlertReq",new()),1,1).Bytes).Single().Fields["Code"]! ==LocalMarchService.Forbidden &&
              service.AdvancePvpDetails()==0,"without-details-v1-behaviour");
        Sql("UPDATE characters SET created_at=$1 WHERE id=1",createdBefore);
        world.Close(s1);world.Close(s2);
        Console.WriteLine("PVP_DETAILS_COMPONENT_CHECKS_PASSED="+_passed);
    }
    private static Dictionary<int,long> Sum2(Dictionary<int,long> a,Dictionary<int,long> b)
    {
        var d=new Dictionary<int,long>(a);foreach(var (k,v) in b)d[k]=d.GetValueOrDefault(k)+v;return d;
    }
    private static List<long> List2(IReadOnlyDictionary<string,object?> f,string k)=>
        f.GetValueOrDefault(k) is System.Collections.IEnumerable e?e.Cast<object?>().Select(v=>Convert.ToInt64(v)).ToList():[];
    private static bool Near(IReadOnlyDictionary<string,object?> p,string k,double x,double y)=>Near(D(p,k),x,y);
}
