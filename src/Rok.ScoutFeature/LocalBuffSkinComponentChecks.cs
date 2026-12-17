using System.Text.Json;
using Npgsql;
using Rok.Persistence;
using Rok.PowerV131;
using Rok.ProtocolInputs;

// Real-database component checks for local-item-buffs-v1, local-city-skins-v1 and local-world-clock-v1
// (docs/local-rules/items.md, world-core.md) on an owned disposable rok_dgwt_* clone (scripts/Test-LocalBuffSkins.ps1).
// Every reply is encoded and decoded with the original protocol schema. Character 1 receives the marked test items
// of -FixtureItems buffs. No client, no socket.
public static class LocalBuffSkinComponentChecks
{
    private const string ProtectedParent="rok_dgwt_7ef75904134f4c14a5c74f689ded7ef3";
    private static int _passed;
    private static void Check(bool ok,string name)
    {
        if(!ok)throw new InvalidOperationException("BUFF_SKIN_CHECK_FAILED "+name);
        _passed++;Console.WriteLine("BUFF_SKIN_CHECK_OK "+name);
    }
    private sealed class ManualTime:TimeProvider
    {
        public DateTimeOffset Now=DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow()=>Now;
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
        var settings=LocalItemUseSettings.Load(configPath)??throw new InvalidDataException("itemUse must be enabled in the checked config");
        var buffSettings=LocalItemBuffSettings.Load(configPath)??throw new InvalidDataException("itemBuffs must be enabled in the checked config");
        var skinSettings=LocalCitySkinSettings.Load(configPath)??throw new InvalidDataException("citySkins must be enabled in the checked config");
        var clockSettings=LocalWorldClockSettings.Load(configPath)??throw new InvalidDataException("worldClock must be enabled in the checked config");
        var combatSettings=LocalCombatSettings.Load(configPath)??throw new InvalidDataException("combat must be enabled");
        var marchSettings=LocalMarchSettings.Load(configPath)??throw new InvalidDataException("marches must be enabled");

        // ---- original inputs and stores exactly as the host composes them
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
        var technique=NativeTechniqueResearch.FromConfiguration(Environment.GetEnvironmentVariable("ROK_RECOVERY_RULE_EXTENSIONS"),recovered.Input)
            ??throw new InvalidDataException("Research technique rules required");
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
        using var world=new WorldMapService(worldConfig,connection,protocol,new NativeWorldClock(),(a,c)=>c*1000,backgroundPump:false);
        world.Initialize();
        var mailRules=LocalMailRules.Load(configPath)??throw new InvalidDataException("mail section required");
        using var mail=new LocalMailStore(connection,mailRules,LocalMailCatalogue.Load(Environment.GetEnvironmentVariable("ROK_CONSTRUCTION_CATALOG")!),protocol.Encode,speedups.Inventory);
        var combatRules=LocalCombatRules.FromTables(Table,combatSettings);
        using var combatRewards=new LocalRewardGranter(connection,combatRules.Items.Contains,speedups.Inventory,time);
        var marchRules=LocalMarchRules.FromTables(Table,marchSettings);
        using var marches=new LocalMarchService(connection,marchRules,world,protocol,mail,time,new Random(5));
        marches.Initialize();marches.EnableCombat(combatRules,combatRewards,hospital,commanders,mail);
        LocalMarchService.Current=marches;

        // LocalBuffs as the host composes it (research.applyBuffs) plus the two new sources.
        using(var buffDb=new NpgsqlConnection(connection)){buffDb.Open();LocalBuffs.Install(buffDb,null);}
        var buffs=new LocalBuffs(technique.Techniques!,NativeTechniqueResearch.BuffOperations(recovered.Input),connection);
        LocalBuffs.Configure(buffs);

        var rules=new LocalItemUseRules(recovered.Input);
        using var rewards=new LocalRewardGranter(connection,rules.Items.ContainsKey,speedups.Inventory);
        var renameGems=Table("gdconst_const").Where(r=>r["Key"].GetString()=="ITM_Change_Name_Gem").Select(r=>r["Value"].GetInt64()).Single();
        var store=new LocalItemUseStore(settings,rules,rewards,renameGems);
        var buffTime=new ManualTime();
        var itemBuffs=new LocalItemBuffStore(connection,buffSettings,new LocalItemBuffRules(recovered.Input),buffTime);
        var skinTime=new ManualTime();
        var skins=new LocalCitySkinStore(connection,skinSettings,new LocalCitySkinRules(recovered.Input),skinTime);
        LocalItemBuffStore.Current=itemBuffs;LocalCitySkinStore.Current=skins;
        LocalBuffs.ConfigureItems(itemBuffs.BuffEntries);LocalBuffs.ConfigureSkins(skins.BuffEntries);
        var wire=new LocalItemUseWire(protocol,store);

        using var db=new NpgsqlConnection(connection);db.Open();
        object? Sql(string sql,params object[] args){using var c=new NpgsqlCommand(sql,db);foreach(var a in args)c.Parameters.AddWithValue(a);var v=c.ExecuteScalar();return v is DBNull?null:v;}
        long Item(int id)=>Sql("SELECT item_count FROM native_item_state WHERE character_id=1 AND item_id=$1",id) as long? ?? 0;
        VersionedProtocolAdapter.GatewayFrame Req(string api,Dictionary<string,object?> fields)
        {
            var bytes=protocol.Frame(api,fields);
            if(!protocol.TryDecodeFrame(bytes,out var frame,out _) || frame is null)throw new InvalidDataException("Request did not round-trip");
            return frame with{Fields=frame.Fields??new Dictionary<string,object?>()};
        }
        List<Decoded> Decode(byte[] bytes)
        {
            var list=new List<Decoded>();
            for(var offset=0;offset<bytes.Length;)
            {
                if(!protocol.TryDecodeFrame(bytes.AsSpan(offset),out var frame,out var used) || frame is null || used<=0)throw new InvalidDataException("Undecodable frame");
                list.Add(new(frame.ApiName??"",frame.Fields??new Dictionary<string,object?>()));offset+=used;
            }
            return list;
        }
        static long N(object? v)=>Convert.ToInt64(v,System.Globalization.CultureInfo.InvariantCulture);
        static double F(object? v)=>Convert.ToDouble(v,System.Globalization.CultureInfo.InvariantCulture);
        static List<IReadOnlyDictionary<string,object?>> List(IReadOnlyDictionary<string,object?> f,string k)=>
            f.GetValueOrDefault(k) is System.Collections.IEnumerable e?e.Cast<IReadOnlyDictionary<string,object?>>().ToList():[];
        string Names(byte[] bytes)=>string.Join(",",Decode(bytes).Select(d=>d.Name));
        int Code(byte[] bytes)=>(int)N(Decode(bytes).Last(d=>d.Name=="ApiCommAck").Fields["Code"]);
        List<IReadOnlyDictionary<string,object?>> Nodes(byte[] bytes,string key)=>
            Decode(bytes).Where(d=>d.Name=="ApiBuffNtf" && d.Fields["Key"] as string==key).Select(d=>List((IReadOnlyDictionary<string,object?>)d.Fields["Buff"]!,"Nodes")).Single();
        LocalItemUseWire.ItemAction Use(int id,long cnt)=>wire.Execute(Req("ApiUseItemReq",new(){["Id"]=id,["Cnt"]=cnt}),1,1);
        double Buff(int type){using var tx=db.BeginTransaction();var v=buffs.GetBuff(db,tx,1,type);tx.Rollback();return v;}
        void InventoryProof(string label)
        {
            using var tx=db.BeginTransaction();speedups.Inventory.Verify(db,tx,1,1);tx.Rollback();
            Check(true,label+": inventory journal verifies (every item change bound to its booking)");
        }
        // Expected times come from the clock of the store under test. Every ManualTime is frozen at its construction,
        // and `time` (hospital/marches) is built before the slow store setup above, so it can lag buffTime/skinTime by
        // more than any fixed tolerance (BUFF_SKIN_CHECK_FAILED on slow runs). With the store clock the values are exact.
        var buffNowMs=buffTime.Now.ToUnixTimeMilliseconds();
        long BuffExpireS(long endMs)=>(endMs+999)/1000; // LocalItemBuffStore.Node: Expire = end in Unix seconds, rounded up
        var skinNowS=skinTime.Now.ToUnixTimeMilliseconds()/1000; // LocalCitySkinStore: StartTime = StartMs/1000

        // ---- 1. original tables
        var br=itemBuffs.Rules;
        Check(br.Items.Count==22 && br.Items[112] is {BuffId:2000,Value:0.5,Seconds:86400} && br.Items[122] is {BuffId:2000,Seconds:28800} &&
              br.Items[113] is {BuffId:3000,Value:0.05,Seconds:43200} && br.Items[134] is {BuffId:3000,Value:0.1} && br.Items[115] is {BuffId:4000,Value:0.05} &&
              br.Items[117] is {BuffId:13003,Value:0,Seconds:86400} && br.Items[120] is {BuffId:12005,Value:0.25,Seconds:14400} && br.Items[121] is {Value:0.5} &&
              br.Items[101] is {BuffId:1001,Value:0.25,Seconds:86400} && br.Items[919] is {BuffId:20000},
            $"items_items OpType 4: {br.Items.Count} buff items (Target = BuffId, OpValue/10000, LastTime s)");
        Check(br.Exclusive[3000].SetEquals([3000,4000,13003]) && br.Exclusive[4000].SetEquals([3000,4000,13003]) && br.Exclusive[2000].SetEquals([2000]) &&
              br.Exclusive[12005].SetEquals([12005]) && br.MaxCount(112)==30 && br.MaxCount(113)==1,
            "quickitems Group 2 attack/defence/anti-scout exclusive; gather 2000 stackable (Cnt up to 30), all others Cnt 1");
        var sr=skins.Rules;
        // local-city-skins-v2: the rules now also hold the other categories of the city decoration page and chat bubbles
        // (v1 asserted "nameplate items 3001/70000 excluded"); avatar frames stay excluded.
        Check(sr.Items[302] is {SkinId:301,Seconds:259200} && sr.Items[306] is {SkinId:301,Seconds:-1} && sr.Items[327] is {SkinId:313,Seconds:-1} &&
              sr.Skins[313].Buffs.SequenceEqual([(3000,0.03,2),(2200,0.03,2)]) && !sr.Skins.ContainsKey(319) &&
              sr.Skins.Values.Count(x=>x.Category=="castle")==140 && sr.CategoryOf(3001)=="nameplate" && sr.CategoryOf(70000)=="marcheffect" &&
              !sr.Items.ContainsKey(2247) && !sr.Items.ContainsKey(2001),
            $"items_items OpType 28/35/101 -> skins: {sr.Items.Count} skin items, {sr.Skins.Count} enabled skins, 140 castle skins (avatar frames excluded)");

        // ---- 2. explicit test items (same allocation as -FixtureItems buffs)
        var granted=commanders.GrantTestItems(1,1,"buff-skin-check-items",MultiplayerFixture.ItemFixtureBuffs);
        Check(granted.ItemEventId>0 && MultiplayerFixture.ItemFixtureBuffs.All(i=>Item(i.Key)>=i.Value),"test allocation -FixtureItems buffs granted");
        Check(wire.Handles(Req("ApiUseItemReq",new(){["Id"]=112,["Cnt"]=1L})) && wire.Handles(Req("ApiUseItemReq",new(){["Id"]=327,["Cnt"]=1L})) &&
              !wire.Handles(Req("ApiUseItemReq",new(){["Id"]=49,["Cnt"]=1L})) && !wire.Handles(Req("ApiUseItemReq",new(){["Id"]=2247,["Cnt"]=1L})),
            "wire handles buff and skin items (shields and avatar frames keep their own paths)");

        // ---- 3. gather buff 112 x2 (stack), then 122
        var gather0=Buff(2000);var i112=Item(112);
        var g=Use(112,2);var gn=Nodes(g.After,"item");
        Check(g.Denial is null && Names(g.After)=="ApiBuffNtf,ApiCommAck" && Code(g.After)==1 && Item(112)==i112-2 && g.Result!.ItemEventId>0,"112 x2: item -2, ApiBuffNtf before CommAck 1");
        Check(gn.Count==1 && gn[0]["Key"] as string=="item.112" && N(gn[0]["Type"])==2000 && N(gn[0]["Op"])==2 && Math.Abs(F(gn[0]["Vf"])-0.5)<1e-12 &&
              N(gn[0]["Expire"])==BuffExpireS(buffNowMs+2*86400*1000L),
            $"BuffNtf{{Key item, Nodes[Key item.112, Type 2000, Op 2, Vf 0.5, Expire now+48 h (s)]}} (Expire {gn[0].GetValueOrDefault("Expire")}, expected {BuffExpireS(buffNowMs+2*86400*1000L)})");
        Check(Math.Abs(Buff(2000)-gather0-0.5)<1e-12,"LocalBuffs Gather_Speed 2000 +0.5 (gathering rate at gather start)");
        var tile=marchRules.Tiles.Values.First();
        Check(Math.Abs(marchRules.GatherRate(tile,Buff(2000))/marchRules.GatherRate(tile,gather0)-(1+gather0+0.5)/(1+gather0))<1e-9,
            $"gather rate {marchRules.GatherRate(tile,gather0)*3600:0.##}/h -> {marchRules.GatherRate(tile,Buff(2000))*3600:0.##}/h with the item buff");
        var g2=Use(122,1);var gn2=Nodes(g2.After,"item");
        Check(Code(g2.After)==1 && gn2.Single()["Key"] as string=="item.122" && N(gn2.Single()["Expire"])==BuffExpireS(buffNowMs+(2*86400+28800)*1000L),
            $"122 stacks: Expire = previous end + 8 h (BuffData.StackableBuffTargets 2000) (Expire {gn2.Single().GetValueOrDefault("Expire")}, expected {BuffExpireS(buffNowMs+(2*86400+28800)*1000L)})");
        Check(Code(Use(112,31).Denial!)==4 && Code(Use(113,2).Denial!)==4,"Cnt above the client limit (gather 30, others 1): CommAck 4");

        // ---- 4. attack, defence, anti-scout replace each other (quickitems Group 2)
        var a=Use(113,1);var an=Nodes(a.After,"item");
        Check(Code(a.After)==1 && an.Count==2 && an.Any(n=>n["Key"] as string=="item.113" && N(n["Type"])==3000 && Math.Abs(F(n["Vf"])-0.05)<1e-12),
            "113 attack +5 % 12 h: group item now gather + attack");
        var unitInf=1;var plain=combatRules.PlayerStats(unitInf,1);
        var buffed=combatRules.PlayerStats(unitInf,1,combatRules.CombatBuffs(db,null,1));
        Check(combatSettings.CityBuffs && Math.Abs(buffed.Atk/plain.Atk-(1+Buff(3000)+Buff(3001)))<1e-9 && buffed.Atk>plain.Atk,
            $"combat (combat.battle.cityBuffs): T1 infantry attack x{buffed.Atk/plain.Atk:0.####} with Troops_ATK {Buff(3000):0.####} + Infantry_ATK {Buff(3001):0.####}");
        var a2=Use(134,1);var an2=Nodes(a2.After,"item");
        Check(Code(a2.After)==1 && an2.Count(n=>N(n["Type"])==3000)==1 && an2.Any(n=>n["Key"] as string=="item.134" && Math.Abs(F(n["Vf"])-0.1)<1e-12),"134 attack +10 % replaces 113 (one 3000 node)");
        var d=Use(115,1);var dn=Nodes(d.After,"item");
        Check(Code(d.After)==1 && !dn.Any(n=>N(n["Type"])==3000) && dn.Any(n=>n["Key"] as string=="item.115" && N(n["Type"])==4000),"115 defence replaces the attack buff (LC_OTHER_CITYBUFF_REPLACE2)");
        var defBuffed=combatRules.PlayerStats(unitInf,1,combatRules.CombatBuffs(db,null,1));
        Check(defBuffed.Def>plain.Def && Math.Abs(defBuffed.Def/plain.Def-(1+Buff(4000)+Buff(4001)))<1e-9,$"combat: defence x{defBuffed.Def/plain.Def:0.####} with Troops_DEF");
        var s=Use(117,1);var sn=Nodes(s.After,"item");
        Check(Code(s.After)==1 && !sn.Any(n=>N(n["Type"])==4000) && sn.Any(n=>n["Key"] as string=="item.117" && N(n["Type"])==13003 && F(n["Vf"])==0),
            "117 anti-scout replaces defence; node Vf 0 (OpValue 0)");

        // ---- 5. march size 12005 (client HeroHandler.GetHeroLeadership: x (1 + item 12005))
        var capBefore=marches.Capacity(1,0).Capacity;
        var m=Use(120,1);
        var capAfter=marches.Capacity(1,0).Capacity;
        Check(Code(m.After)==1 && capBefore>0 && capAfter==(long)Math.Floor(capBefore*1.25),$"120 march size +25 %: capacity {capBefore} -> {capAfter}");
        var m2=Use(121,1);
        Check(Code(m2.After)==1 && marches.Capacity(1,0).Capacity==(long)Math.Floor(capBefore*1.5) && Nodes(m2.After,"item").Count(n=>N(n["Type"])==12005)==1,"121 replaces 120: +50 %");

        // ---- 6. refusals
        var owned108=Item(108);
        var r108=Use(108,1);
        Check(Code(r108.After)==1 && Item(108)==owned108-1,"108 gold production +25 % 8 h used");
        Check(Item(119)==0 && Code(Use(119,1).Denial!)==121 && itemBuffs.Active(db,null,1,itemBuffs.NowMs).Any(b=>b.BuffId==13003 && b.ItemId==117),
            "119 not owned: CommAck 121, nothing booked (anti-scout 117 keeps running)");
        InventoryProof("after buff items");

        // ---- 7. persistence (new store instance = restart) and expiry
        var restarted=new LocalItemBuffStore(connection,buffSettings,new LocalItemBuffRules(recovered.Input),buffTime);
        var after=restarted.Active(db,null,1,restarted.NowMs);
        Check(after.Select(b=>b.BuffId).OrderBy(x=>x).SequenceEqual([1004,2000,12005,13003]) && wire.ItemBuffLogin(1).Length>0,
            "restart: running buffs 1004/2000/12005/13003 reloaded from local_item_buffs; login sends the item group");
        buffTime.Now=buffTime.Now.AddSeconds(14400+5);
        Check(Math.Abs(marches.Capacity(1,0).Capacity-capBefore)==0 && !itemBuffs.Active(db,null,1,itemBuffs.NowMs).Any(b=>b.BuffId==12005),
            "after 4 h the march size buff expired: capacity back to "+capBefore);
        buffTime.Now=buffTime.Now.AddDays(5);
        Check(itemBuffs.Active(db,null,1,itemBuffs.NowMs).Count==0 && Math.Abs(Buff(2000)-gather0)<1e-12 && wire.ItemBuffLogin(1).Length==0,
            "after 5 days every item buff expired: no LocalBuffs value, no login group");
        buffTime.Now=DateTimeOffset.UtcNow;

        // ---- 8. city skins
        var castleId=WorldCharIds.Castle(1);world.EnsureCastle(1);
        var rev0=WorldObjectRegistry.Get(db,null,castleId)!.Revision;
        var train0=Buff(2200);
        var list0=Decode(wire.Skins(Req("ApiSkinsListReq",new()),1)).Single();
        Check(list0.Name=="ApiSkinsListAck" && List(list0.Fields,"Skins").Count==0,"8700 SkinsListAck without skins");
        Check(Code(wire.Skins(Req("ApiSkinApplyReq",new(){["SkinId"]=313}),1))==13840 && Code(wire.Skins(Req("ApiSkinApplyReq",new(){["SkinId"]=99999}),1))==400,
            "8704 not owned: 13840 SkinNotOwned; unknown skin: 400 GsSkinNotExist");
        var k=Use(327,1);var kf=Decode(k.After);
        Check(k.Denial is null && Names(k.After)=="ApiSkinsInfoNtf,ApiBuffNtf,ApiCommAck" && Code(k.After)==1 && Item(327)==0,"327 used: SkinsInfoNtf, BuffNtf skin, CommAck 1");
        var info=List(kf[0].Fields,"Skins").Single();
        Check(kf[0].Fields["Category"] as string=="castle" && N(info["Id"])==313 && N(info["Duration"])==-1 && info["IsOn"] is true && N(info["StartTime"])==skinNowS,
            $"SkinsInfoNtf{{Category castle, Skins[Id 313, StartTime now (s), Duration -1, IsOn true]}} (StartTime {info.GetValueOrDefault("StartTime")}, expected {skinNowS})");
        var kn=Nodes(k.After,"skin");
        Check(kn.Count==2 && kn.All(n=>n["Key"] as string=="skin.313" && N(n["Expire"])==0) && kn.Any(n=>N(n["Type"])==2200 && Math.Abs(F(n["Vf"])-0.03)<1e-12),
            "BuffNtf{Key skin, Nodes skin.313: 3000 +0.03, 2200 +0.03, Expire 0 (permanent)}");
        Check(Math.Abs(Buff(2200)-train0-0.03)<1e-12 && skins.EquippedSkinId(1)==313,"training speed 2200 +0.03 through LocalBuffs (training/research/building use the sum at job start)");
        var castle=skins.DecorateCastle(1,new Dictionary<string,object?>());
        Check(N(castle["CastleSkin"])==313 && WorldObjectRegistry.Get(db,null,castleId)!.Revision>rev0,"MapCastle.CastleSkin 313; castle revision bumped (ApiCastleUpdateNtf to every viewer)");
        Check(Code(Use(302,1).After)==1 && skins.EquippedSkinId(1)==301 && skins.Owned(1).Count==2,"302 (skin 301, 3 days) equips 301; 313 stays owned");
        var applied=wire.Skins(Req("ApiSkinApplyReq",new(){["SkinId"]=313}),1);
        Check(Names(applied)=="ApiSkinsInfoNtf,ApiBuffNtf,ApiCommAck" && Code(applied)==1 && skins.EquippedSkinId(1)==313 &&
              List(Decode(applied)[0].Fields,"Skins").Count(x=>x["IsOn"] is true)==1,"8704 apply 313: one IsOn entry");
        var off=wire.Skins(Req("ApiSkinOffReq",new(){["Category"]="castle"}),1);
        Check(Code(off)==1 && skins.EquippedSkinId(1)==0 && Nodes(off,"skin").Count==0 && N(skins.DecorateCastle(1,new())["CastleSkin"])==0 && Math.Abs(Buff(2200)-train0)<1e-12,
            "8705 off: default look (CastleSkin 0), skin buff group empty");
        Check(Code(wire.Skins(Req("ApiSkinOffReq",new(){["Category"]="avatarframe"}),1))==8,"8705 unsupported category (avatar frame): 8");
        Check(Code(wire.Skins(Req("ApiSkinApplyReq",new(){["SkinId"]=301}),1))==1,"apply 301 again");
        var restartedSkins=new LocalCitySkinStore(connection,skinSettings,new LocalCitySkinRules(recovered.Input),skinTime);
        var list1=Decode(protocol.Frame("ApiSkinsListAck",new Dictionary<string,object?>{["List"]=Array.Empty<object>(),["Skins"]=restartedSkins.SkinInfos(1),["SystemAvatarFavs"]=Array.Empty<object>()})).Single();
        Check(List(list1.Fields,"Skins").Count==2 && restartedSkins.EquippedSkinId(1)==301,"restart: both skins and the equipped 301 reloaded from local_city_skins");
        skinTime.Now=skinTime.Now.AddSeconds(259200+5);
        Check(skins.ExpireEquipped(1) && skins.EquippedSkinId(1)==0 && List(Decode(wire.Skins(Req("ApiSkinsListReq",new()),1)).Single().Fields,"Skins").Select(x=>N(x["Id"])).SequenceEqual([313L]),
            "after 3 days skin 301 expired: switched off (CastleSkin 0), list keeps the permanent 313");
        skinTime.Now=DateTimeOffset.UtcNow;
        InventoryProof("after skins");

        // ---- 8b. local-city-skins-v2: the other tabs of the city decoration page and the chat bubble
        var nowS2=skinTime.Now.ToUnixTimeSeconds();
        (int Item,int Skin,string Category,string? CastleField,long Duration)[] more=[(3002,3002,"nameplate","Nameplate",-1),(72003,72001,"generalcastleeffect","CastleEfx",-1),
            (71003,71001,"teleporteffect","TeleportEfx",5184000),(70006,70002,"marcheffect","MarchEfx",5184000),(4440,7004,"title","CastleTitle",5184000),
            (77000,77000,"battlereport","BattleReport",-1),(75000,75000,"chatBubble",null,-1)];
        Check(more.All(x=>sr.Items[x.Item].SkinId==x.Skin && sr.CategoryOf(x.Skin)==x.Category && sr.Items[x.Item].Apply && sr.Skins[x.Skin].Buffs.Length==0 && sr.Skins[x.Skin].Listed) &&
              sr.Items[4440].OpType==35 && sr.Items[70007] is {SkinId:70003,Apply:false,OpType:101} &&
              sr.Skins.Values.Count(x=>x.Category=="nameplate")==209 && sr.Skins.Values.Count(x=>x.Category=="title")==14 &&
              sr.Skins.Values.Count(x=>x.Category=="marcheffect")==7 && sr.Skins.Values.Count(x=>x.Category=="chatBubble")==4,
            "v2 tables: nameplate 209, title 14, march effect 7, chat bubble 4 skins; items 3002/72003/71003/70006/4440 (OpType 35)/77000/75000, all listed by the client without SVIP (SVIP 72000/71000/70000, ShowInList-0 70003 and bound 72003 are not); 70007 = OpType 101 (unlock only)");
        Check(more.All(x=>wire.Handles(Req("ApiUseItemReq",new(){["Id"]=x.Item,["Cnt"]=1L}))),"wire handles one item of every v2 category");
        Check(Code(wire.Skins(Req("ApiSkinApplyReq",new(){["SkinId"]=313}),1))==1 && skins.EquippedSkinId(1)==313,"castle skin 313 equipped before the v2 items");
        var vclock=new NativeWorldClock();
        LocalGatewayDispatcher Disp(long a,long c)=>new(protocol,new PostgresNativeGameStore(connection,a,c),vclock);
        world.EnsureCastle(2);
        var viewer=world.Open(new PostgresNativeGameStore(connection,2,2),Disp(2,2));
        viewer.EnterWorldMap();
        var home1=WorldObjectRegistry.Get(db,null,castleId)!;
        VersionedProtocolAdapter.GatewayFrame ViewAt(double x,double y)=>Req("ApiUpdateViewReq",new(){["Pos"]=new Dictionary<string,object?>{["X"]=(float)x,["Y"]=(float)y},["Level"]=1});
        IReadOnlyDictionary<string,object?> SeenCastle()=>
            List(Decode(viewer.UpdateView(ViewAt(home1.X,home1.Y))).Single(f=>f.Name=="ApiWorldMapNtf").Fields,"Castles").Single(c=>N(((IReadOnlyDictionary<string,object?>)c["Char"]!)["Id"])==castleId);
        var seen0=SeenCastle();
        Check(N(seen0["CastleSkin"])==313 && more.All(x=>x.CastleField is null || !seen0.ContainsKey(x.CastleField)),"character 2 sees castle 1: CastleSkin 313, no v2 field yet");
        while(viewer.Outbox.TryRead(out _)){}
        foreach(var x in more)
        {
            var revBefore=WorldObjectRegistry.Get(db,null,castleId)!.Revision;var before=Item(x.Item);
            var u=Use(x.Item,1);var uf=Decode(u.After);
            var infos=List(uf[0].Fields,"Skins");
            Check(u.Denial is null && Names(u.After)=="ApiSkinsInfoNtf,ApiCommAck" && Code(u.After)==1 && Item(x.Item)==before-1 && uf[0].Fields["Category"] as string==x.Category &&
                  infos.Count==1 && N(infos[0]["Id"])==x.Skin && N(infos[0]["Duration"])==x.Duration && infos[0]["IsOn"] is true && Math.Abs(N(infos[0]["StartTime"])-nowS2)<=5,
                $"{x.Item} used: SkinsInfoNtf{{Category {x.Category}, Skins[Id {x.Skin}, Duration {x.Duration}, IsOn]}}, CommAck 1, item -1 (no BuffNtf: no buff columns)");
            Check(skins.EquippedSkinId(1,x.Category)==x.Skin && skins.EquippedSkinId(1)==313 && WorldObjectRegistry.Get(db,null,castleId)!.Revision>revBefore,
                $"{x.Category} {x.Skin} equipped; castle skin 313 untouched; castle revision bumped (ApiCastleUpdateNtf)");
        }
        world.PumpOnce();
        var live=new List<Decoded>();while(viewer.Outbox.TryRead(out var bytes))live.AddRange(Decode(bytes));
        var liveCastle=live.Where(f=>f.Name=="ApiCastleUpdateNtf").Select(f=>(IReadOnlyDictionary<string,object?>)f.Fields["Castle"]!).LastOrDefault();
        Check(liveCastle is not null && N(liveCastle["CastleSkin"])==313 && more.Where(x=>x.CastleField is not null).All(x=>N(liveCastle[x.CastleField!])==x.Skin),
            "live: character 2 receives ApiCastleUpdateNtf with Nameplate 3002, CastleEfx 72001, TeleportEfx 71001, MarchEfx 70002, CastleTitle 7004, BattleReport 77000");
        var seen1=SeenCastle();
        Check(more.Where(x=>x.CastleField is not null).All(x=>N(seen1[x.CastleField!])==x.Skin),"view: MapCastle of character 1 carries every equipped v2 skin (encoded + decoded with the original schema)");
        var square=Decode(protocol.Frame("ApiSquareUpdateNtf",new Dictionary<string,object?>{["Square"]=skins.DecorateSquare(1,new(){["PlayerId"]=1L}),["Tick"]=1L})).Single().Fields;
        var sq=(IReadOnlyDictionary<string,object?>)square["Square"]!;
        Check(N(sq["MarchEfx"])==70002 && N(sq["BattleReport"])==77000 && !skins.DecorateSquare(2,new(){["MarchEfx"]=5}).ContainsKey("MarchEfx"),
            "MapSquare of character 1's marches: MarchEfx 70002, BattleReport 77000 (WorldMapHandler fn 97 GetSquareMarchEfx); without a skin the field is removed");
        var allList=List(Decode(wire.Skins(Req("ApiSkinsListReq",new()),1)).Single().Fields,"Skins");
        // 301 (3 days, used at the real time) is valid again since the check clock went back to now: listed, not on.
        Check(allList.Count==9 && allList.Count(x=>x["IsOn"] is true)==8 && more.All(x=>allList.Any(i=>N(i["Id"])==x.Skin && i["IsOn"] is true)),
            "8700 SkinsListAck: all categories in one list (castle 313/301 + 7 v2 skins; one IsOn per category)");
        Check(Nodes(wire.SkinBuffFrame(1),"skin").Count==2 && skins.BuffEntries(db,null,1).Count()==2,"buffs: still only the castle skin's two nodes (v2 tables have no buff columns)");
        Check(Code(wire.Skins(Req("ApiSkinApplyReq",new(){["SkinId"]=3003}),1))==13840,"8704 nameplate 3003 not owned: 13840");
        var npOff=wire.Skins(Req("ApiSkinOffReq",new(){["Category"]="nameplate"}),1);var npOffF=Decode(npOff);
        Check(Names(npOff)=="ApiSkinsInfoNtf,ApiCommAck" && Code(npOff)==1 && npOffF[0].Fields["Category"] as string=="nameplate" &&
              List(npOffF[0].Fields,"Skins").Single()["IsOn"] is false && skins.EquippedSkinId(1,"nameplate")==0 && skins.EquippedSkinId(1)==313 &&
              !skins.DecorateCastle(1,new()).ContainsKey("Nameplate") && N(skins.DecorateCastle(1,new())["MarchEfx"])==70002,
            "8705 nameplate: default nameplate (field absent), owned list keeps 3002 IsOn false, castle and march effect stay");
        var npOn=wire.Skins(Req("ApiSkinApplyReq",new(){["SkinId"]=3002}),1);
        Check(Names(npOn)=="ApiSkinsInfoNtf,ApiCommAck" && Code(npOn)==1 && N(skins.DecorateCastle(1,new())["Nameplate"])==3002,"8704 nameplate 3002 again: Nameplate 3002");
        var bubbleOff=wire.Skins(Req("ApiSkinOffReq",new(){["Category"]="chatBubble",["SkinId"]=75000}),1);
        Check(Code(bubbleOff)==1 && skins.EquippedSkinId(1,"chatBubble")==0 && Code(wire.Skins(Req("ApiSkinApplyReq",new(){["SkinId"]=75000}),1))==1 && skins.EquippedSkinId(1,"chatBubble")==75000,
            "chat bubble (UIObjectLGIMSkinSetUpPopUp): 8705 {chatBubble, SkinId} off, 8704 on again");
        // OpType 101 (AutoSkinNoApply): unlock only.
        var extra=commanders.GrantTestItems(1,1,"more-skin-check-items",new Dictionary<int,long>{[70007]=1,[3002]=1});
        Check(extra.ItemEventId>0,"test allocation 70007 (OpType 101) and a second 3002");
        var na=Use(70007,1);var naInfo=List(Decode(na.After)[0].Fields,"Skins");
        Check(Code(na.After)==1 && Item(70007)==0 && naInfo.Count==2 && naInfo.Single(i=>N(i["Id"])==70003)["IsOn"] is false &&
              naInfo.Single(i=>N(i["Id"])==70002)["IsOn"] is true && skins.EquippedSkinId(1,"marcheffect")==70002,"70007 (OpType 101): march effect 70003 unlocked, 70002 stays equipped");
        var dup=Use(3002,1);
        Check(Code(dup.Denial!)==8 && Item(3002)==1,"3002 again while 3002 is permanent: CommAck 8, item not booked");
        // restart and expiry
        var restartedMore=new LocalCitySkinStore(connection,skinSettings,new LocalCitySkinRules(recovered.Input),skinTime);
        var eq=restartedMore.EquippedAll(1);
        Check(more.All(x=>eq.TryGetValue(x.Category,out var o) && o.SkinId==x.Skin) && eq["castle"].SkinId==313,"restart: every category's choice reloaded from local_city_skins");
        skinTime.Now=skinTime.Now.AddSeconds(5184000+5);
        Check(skins.ExpireEquipped(1) && skins.EquippedSkinId(1,"title")==0 && !skins.DecorateCastle(1,new()).ContainsKey("CastleTitle") &&
              skins.EquippedSkinId(1,"nameplate")==3002 && !List(Decode(wire.Skins(Req("ApiSkinsListReq",new()),1)).Single().Fields,"Skins").Any(i=>N(i["Id"])==7004),
            "after 60 days title 7004 expired: CastleTitle absent, not listed; permanent skins stay");
        skinTime.Now=DateTimeOffset.UtcNow;
        world.Close(viewer);
        InventoryProof("after v2 skins");

        // ---- 9. world clock local-world-clock-v1
        Sql("DROP TABLE IF EXISTS local_world_clock");
        var t0=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        using(var c1=new LocalWorldClockStore(connection,clockSettings,false,()=>t0))
            Check(c1.Clock.Tick==0 && c1.Started.EpochMs==t0 && c1.PreviousTick==-1,"first start: epoch stored, tick 0");
        using(var c2=new LocalWorldClockStore(connection,clockSettings,false,()=>t0+3_600_000))
        {
            Check(c2.Clock.BaseTick==3600 && c2.Clock.Tick>=3600 && c2.Clock.TickTimestamp(3600)==t0+3_600_000,"restart after 1 h: tick continues at 3600 (not 0), TickTS = wall time");
            Check(Decode(c2.Clock.Notification(protocol)).Single() is {Name:"ApiTickNtf"} tn && N(tn.Fields["Tick"])>=3600,"ApiTickNtf carries the continued tick");
        }
        using(var c3=new LocalWorldClockStore(connection,clockSettings,false,()=>t0+1_000))
            Check(c3.Clock.BaseTick>3600,"restart with the wall clock set back: tick still above the last stored one (monotonic)");
        Check(LocalWorldClockStore.Read(connection) is {LastTick:>3600},"last tick persisted");
        Sql("DROP TABLE IF EXISTS local_world_clock");

        LocalItemBuffStore.Current=null;LocalCitySkinStore.Current=null;LocalBuffs.ConfigureItems(null);LocalBuffs.ConfigureSkins(null);LocalBuffs.Configure(null);
        LocalMarchService.Current=null;
        Console.WriteLine("LOCAL_BUFF_SKIN_CHECKS="+_passed);
    }
}
