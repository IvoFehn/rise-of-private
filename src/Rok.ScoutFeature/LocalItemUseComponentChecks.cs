using System.Text.Json;
using Npgsql;
using Rok.Persistence;
using Rok.PowerV131;
using Rok.ProtocolInputs;

// Real-database component checks for local-item-use-v1 (docs/local-rules/items.md) on an owned disposable
// rok_dgwt_* clone (scripts/Test-LocalItemUse.ps1): chests, choice chests, action point items, rename with
// item/gems, VIP _OPEN items, refusals and the inventory proof. Every reply is encoded and decoded with the
// original protocol schema. Character 1 receives the marked test items of -FixtureItems all. No client, no socket.
public static class LocalItemUseComponentChecks
{
    private const string ProtectedParent="rok_dgwt_7ef75904134f4c14a5c74f689ded7ef3";
    private static int _passed;
    private static void Check(bool ok,string name)
    {
        if(!ok)throw new InvalidOperationException("ITEM_USE_CHECK_FAILED "+name);
        _passed++;Console.WriteLine("ITEM_USE_CHECK_OK "+name);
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
        var combatSettings=LocalCombatSettings.Load(configPath)??throw new InvalidDataException("combat must be enabled (action points)");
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
        using var world=new WorldMapService(worldConfig,connection,protocol,new NativeWorldClock(),(a,c)=>c*1000,backgroundPump:false);
        world.Initialize();
        var mailRules=LocalMailRules.Load(configPath)??throw new InvalidDataException("mail section required");
        using var mail=new LocalMailStore(connection,mailRules,LocalMailCatalogue.Load(Environment.GetEnvironmentVariable("ROK_CONSTRUCTION_CATALOG")!),protocol.Encode,speedups.Inventory);
        var combatRules=LocalCombatRules.FromTables(Table,combatSettings);
        using var combatRewards=new LocalRewardGranter(connection,combatRules.Items.Contains,speedups.Inventory,time);
        using var marches=new LocalMarchService(connection,LocalMarchRules.FromTables(Table,marchSettings),world,protocol,mail,time,new Random(5));
        marches.Initialize();marches.EnableCombat(combatRules,combatRewards,hospital,commanders,mail);
        LocalMarchService.Current=marches;
        var accountRules=LocalAccountRules.Load(configPath);
        using var accounts=new LocalAccountStore(connection,accountRules);accounts.Initialize();

        var rules=new LocalItemUseRules(recovered.Input);
        var draws=new Queue<int>(Enumerable.Range(0,1000).Select(i=>i*7919));
        int Random(int max)=>draws.Dequeue()%max; // deterministic draws for the check
        // Real clock as in the host: the inventory journal is time ordered with the other stores' commits.
        using var rewards=new LocalRewardGranter(connection,rules.Items.ContainsKey,speedups.Inventory);
        var renameGems=Table("gdconst_const").Where(r=>r["Key"].GetString()=="ITM_Change_Name_Gem").Select(r=>r["Value"].GetInt64()).Single();
        var store=new LocalItemUseStore(settings,rules,rewards,renameGems,Random);
        var wire=new LocalItemUseWire(protocol,store);

        using var db=new NpgsqlConnection(connection);db.Open();
        object? Sql(string sql,params object[] args){using var c=new NpgsqlCommand(sql,db);foreach(var a in args)c.Parameters.AddWithValue(a);var v=c.ExecuteScalar();return v is DBNull?null:v;}
        long Item(int id)=>Sql("SELECT item_count FROM native_item_state WHERE character_id=1 AND item_id=$1",id) as long? ?? 0;
        long Res(string kind)=>(long)Sql("SELECT amount FROM resources WHERE character_id=1 AND kind=$1",kind)!;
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
                if(!protocol.TryDecodeFrame(bytes.AsSpan(offset),out var frame,out var used) || frame is null || used<=0)throw new InvalidDataException("Undecodable item frame");
                list.Add(new(frame.ApiName??"",frame.Fields??new Dictionary<string,object?>()));offset+=used;
            }
            return list;
        }
        static long N(object? v)=>Convert.ToInt64(v,System.Globalization.CultureInfo.InvariantCulture);
        static List<IReadOnlyDictionary<string,object?>> List(IReadOnlyDictionary<string,object?> f,string k)=>
            f.GetValueOrDefault(k) is System.Collections.IEnumerable e?e.Cast<IReadOnlyDictionary<string,object?>>().ToList():[];
        string Names(byte[] bytes)=>string.Join(",",Decode(bytes).Select(d=>d.Name));
        int Code(byte[] bytes)=>(int)N(Decode(bytes).Last(d=>d.Name=="ApiCommAck").Fields["Code"]);
        void InventoryProof(string label)
        {
            using var tx=db.BeginTransaction();speedups.Inventory.Verify(db,tx,1,1);tx.Rollback();
            Check(true,label+": inventory journal verifies (every item change bound to its booking)");
        }

        // ---- 1. original tables
        var chests=rules.Chests.Values;
        Check(chests.Count(c=>c.Kind==LocalItemUseRules.Gacha)>=450 && chests.Count(c=>c.Kind==LocalItemUseRules.Choice)>=110 && chests.Count(c=>c.Kind==LocalItemUseRules.Fixed)>=15,
            $"admitted chests: {chests.Count(c=>c.Kind==LocalItemUseRules.Gacha)} random, {chests.Count(c=>c.Kind==LocalItemUseRules.Choice)} choice, {chests.Count(c=>c.Kind==LocalItemUseRules.Fixed)} fixed; {rules.RefusedChests.Count} refused (other loot types)");
        Check(rules.Chests[5002] is {Kind:"fixed"} fixedBox && fixedBox.Fixed.Contains(new LocalLoot(1,1,10000)) && fixedBox.Fixed.Contains(new LocalLoot(1,2,10000)) && fixedBox.Fixed.Contains(new LocalLoot(2,58,1)),
            "5002 ITM_BOX_2 (OpType 33): rewards_Rewards 5002 = 10 000 food, 10 000 wood, item 58");
        Check(rules.Chests[7003] is {Kind:"gacha"} g && g.Groups.Length==1 && g.Groups[0] is {DrawMin:1,DrawMax:1} g0 && g0.Pool.Length>0 && g0.Pool.All(p=>p.Type==1),
            "7003 ITM_GBOX_3: box_Box_gacha 7003, one weighted draw of resources");
        var multi=rules.Chests.Values.FirstOrDefault(c=>c.Groups.Length>1);
        Check(multi is not null && LocalItemUseRules.Open(multi,1,max=>0).Length>=1,
            $"box_Box_gacha with several rows (e.g. chest {multi?.ItemId}, {multi?.Groups.Length} content groups): every group is drawn");
        Check(rules.Chests[8005] is {Kind:"choice"} choice8005 && choice8005.Choices.Select(x=>x.SubType).SequenceEqual(new[]{64,74,84,94}) && choice8005.Choices.All(x=>x.Type==2 && x.Value==1),
            "8005 ITM_SBOX_5: rewards_select_Rewards 8005 = speedups 64/74/84/94 x1 to choose");
        Check(rules.Chests[8018] is {Kind:"choice"} && rules.Chests[7049] is {Kind:"gacha"} && rules.Chests[7050] is {Kind:"gacha"},"Armour chests: 8018 choice (chest-armour fragments), 7049/7050 random");
        Check(!rules.Chests.ContainsKey(302) && !rules.Chests.ContainsKey(133),"City skin 302 and rename 133 are no chests");
        Check(store.ActionPointItems[124]==100 && store.ActionPointItems[125]==500 && store.ActionPointItems[126]==1000 && store.ActionPointItems[182]==50 && store.RenameItem==133 && store.RenameGems==500,
            "AP items 124/125/126/182 = 100/500/1000/50 (OpValue); rename item 133, ITM_Change_Name_Gem 500");
        var vip=new LocalVipRules(Table("vip_VIP"),Table("vip_VIP_point"),Table("items_items"),true,true);
        Check(vip.PointItems[151]==5 && vip.PointItems[191]==5 && vip.PointItems.Count==20,"VIP point items: OpType 23 (151-160) and _OPEN OpType 27 (191-200)");

        // ---- 2. explicit test items (same allocation as -FixtureItems all)
        var granted=commanders.GrantTestItems(1,1,"item-use-check-items",MultiplayerFixture.ItemFixtureAll);
        Check(granted.ItemEventId>0 && MultiplayerFixture.ItemFixtureAll.All(i=>Item(i.Key)>=i.Value),"test allocation -FixtureItems all granted");
        Sql("UPDATE resources SET amount=1000 WHERE character_id=1 AND kind IN ('food','wood','stone','gold')");
        Sql("UPDATE resources SET amount=600 WHERE character_id=1 AND kind='gems'");

        // ---- 3. fixed chest 5002 x2 through ApiUseItemReq 100
        Check(wire.Handles(Req("ApiUseItemReq",new(){["Id"]=5002,["Cnt"]=2L})) && !wire.Handles(Req("ApiUseItemReq",new(){["Id"]=1,["Cnt"]=1L})) &&
              !wire.Handles(Req("ApiUseItemReq",new(){["Id"]=302,["Cnt"]=1L})) && !wire.Handles(Req("ApiUseItemReq",new(){["Id"]=49,["Cnt"]=1L})),
            "wire handles chests only (resource packs, skins and shields keep their own paths)");
        var box=Item(5002);var item58=Item(58);
        var fixedUse=wire.Execute(Req("ApiUseItemReq",new(){["Id"]=5002,["Cnt"]=2L}),1,1);
        var fixedFrames=Decode(fixedUse.After);
        Check(fixedUse.Denial is null && Names(fixedUse.After)=="ApiResourceNtf,ApiOpenItemBoxNtf,ApiCommAck" && Code(fixedUse.After)==1 &&
              N(fixedFrames[1].Fields["SrcItem"])==5002 && List(fixedFrames[1].Fields,"Loots").Any(l=>N(l["Type"])==1 && N(l["SubType"])==1 && N(l["Value"])==20000),
            "5002 x2: ResourceNtf, OpenItemBoxNtf{SrcItem 5002, Loots}, CommAck 1");
        Check(Item(5002)==box-2 && Item(58)==item58+2 && Res("food")==21000 && Res("wood")==21000 && fixedUse.Result!.ItemEventId>0,"5002 x2: box -2, item 58 +2, food/wood +20 000");

        // ---- 4. random chests
        var gb=Item(7003);var food=Res("food");
        var gacha=wire.Execute(Req("ApiUseItemReq",new(){["Id"]=7003,["Cnt"]=3L}),1,1);
        var loot=gacha.Result!.Loot;
        Check(gacha.Denial is null && Code(gacha.After)==1 && Item(7003)==gb-3 && loot.Length>=1 && loot.All(l=>l.Type==1) && Res("food")+Res("wood")+Res("stone")+Res("gold")>food+21000+1000+1000-1,
            $"7003 x3: three weighted draws booked once ({string.Join(" ",loot.Select(l=>l.SubType+":"+l.Value))})");
        var frag=wire.Execute(Req("ApiUseItemReq",new(){["Id"]=7049,["Cnt"]=1L}),1,1);
        Check(frag.Denial is null && frag.Result!.Loot.All(l=>l.Type==2 && l.SubType is >=22001 and <=22999) && frag.Result.Loot.All(l=>Item(l.SubType)>=l.Value),
            $"7049 armour chest: blueprint fragments delivered ({string.Join(" ",frag.Result!.Loot.Select(l=>l.SubType+"x"+l.Value))})");
        var routine=wire.Execute(Req("ApiUseItemReq",new(){["Id"]=7029,["Cnt"]=1L}),1,1);
        Check(routine.Denial is null && Decode(routine.After).Any(d=>d.Name=="ApiOpenItemBoxNtf" && N(d.Fields["SrcItem"])==7029),"7029 (OpType 37) opens with OpenItemBoxNtf SrcItem 7029");
        var before=Item(7004);
        var tooMany=wire.Execute(Req("ApiUseItemReq",new(){["Id"]=7004,["Cnt"]=before+1}),1,1);
        Check(tooMany.Denial is not null && Code(tooMany.Denial)==121 && Item(7004)==before,"more chests than owned: CommAck 121 (GsItemCntLimit), nothing booked");
        Check(Code(wire.Execute(Req("ApiUseItemReq",new(){["Id"]=7004,["Cnt"]=0L}),1,1).Denial!)==4,"Cnt 0: CommAck 4");

        // ---- 5. choice chests 97 / 99
        var content=wire.Execute(Req("ApiSelectBoxContentReq",new(){["Id"]="8005"}),1,1);
        var list=Decode(content.After).Single();
        Check(content.Denial is null && list.Name=="ApiSelectBoxContentAck" && list.Fields["Id"] as string=="8005" &&
              list.Fields["Loots"] is IReadOnlyDictionary<string,object?> lootList && List(lootList,"Loots").Select(l=>N(l["SubType"])).SequenceEqual(new long[]{64,74,84,94}),
            "97 ApiSelectBoxContentReq 8005 -> ApiSelectBoxContentAck{Id \"8005\", Loots.Loots 64/74/84/94}");
        var c74=Item(74);var c8005=Item(8005);
        var chosen=wire.Execute(Req("ApiSelectBoxOpenReq",new(){["Id"]="8005",["Amount"]=2L,["Type"]=2,["SubType"]=74}),1,1);
        Check(chosen.Denial is null && Names(chosen.After)=="ApiOpenItemBoxNtf,ApiCommAck" && Code(chosen.After)==1 && Item(74)==c74+2 && Item(8005)==c8005-2,
            "99 open 8005 x2 choosing 74: speedup 74 +2, chest -2, OpenItemBoxNtf + CommAck 1");
        Check(Code(wire.Execute(Req("ApiSelectBoxOpenReq",new(){["Id"]="8005",["Amount"]=1L,["Type"]=2,["SubType"]=75}),1,1).Denial!)==4 && Item(8005)==c8005-2,
            "99 with an unlisted choice: CommAck 4, nothing booked");
        Check(Code(wire.Execute(Req("ApiSelectBoxOpenReq",new(){["Id"]="8005",["Amount"]=99L,["Type"]=2,["SubType"]=64}),1,1).Denial!)==121,"99 above the owned count: CommAck 121");
        Check(Code(wire.Execute(Req("ApiSelectBoxContentReq",new(){["Id"]="7003"}),1,1).Denial!)==8,"97 for a non-choice item: CommAck 8 (no timeout)");
        var armour=wire.Execute(Req("ApiSelectBoxContentReq",new(){["Id"]="8018"}),1,1);
        var pick=List((IReadOnlyDictionary<string,object?>)Decode(armour.After).Single().Fields["Loots"]!,"Loots").First();
        var pickId=(int)N(pick["SubType"]);var pickBefore=Item(pickId);
        Check(Code(wire.Execute(Req("ApiSelectBoxOpenReq",new(){["Id"]="8018",["Amount"]=1L,["Type"]=2,["SubType"]=pickId}),1,1).After)==1 && Item(pickId)==pickBefore+N(pick["Value"]),
            $"8018 armour choice chest: fragment {pickId} delivered");

        // ---- 6. action points (ApiPVEInfoNtf 8031)
        Sql("UPDATE local_combat_players SET ap=1000,ap_ms=$1 WHERE character_id=1",time.Now.ToUnixTimeMilliseconds());
        if(Sql("SELECT count(*) FROM local_combat_players WHERE character_id=1") is 0L)
            Sql("INSERT INTO local_combat_players(character_id,ap,ap_ms,bar_level,kills,updated_ms) VALUES(1,1000,$1,1,0,$1)",time.Now.ToUnixTimeMilliseconds());
        var ap124=Item(124);
        var ap=wire.Execute(Req("ApiUseItemReq",new(){["Id"]=124,["Cnt"]=2L}),1,1);
        var pve=Decode(ap.After);
        Check(ap.Denial is null && Names(ap.After)=="ApiPVEInfoNtf,ApiCommAck" && Math.Abs(Convert.ToDouble(pve[0].Fields["AP"])-1200)<0.5 && Item(124)==ap124-2,
            "124 x2: AP 1000 -> 1200, ApiPVEInfoNtf before CommAck 1");
        var full=wire.Execute(Req("ApiUseItemReq",new(){["Id"]=125,["Cnt"]=1L}),1,1);
        Check(full.Denial is null && Math.Abs(Convert.ToDouble(Decode(full.After)[0].Fields["AP"])-1700)<0.5 && Convert.ToDouble(Decode(full.After)[0].Fields["MaxAP"])==1500,
            "125: AP may exceed MaxAP 1500 (client confirms overflow), 1700");
        InventoryProof("after chests, choices and AP");

        // ---- 7. rename: item 133 first, then gems; taken name and missing gems refused without cost
        var name2=(string)Sql("SELECT name FROM characters WHERE id=2")!;
        var r133=Item(133);var gems=Res("gems");
        var taken=wire.RenameWithCost(Req("ApiRenameReq",new(){["Name"]=name2}),1,1,1_000_001,accounts);
        Check(Code(taken.Reply)==1013 && Item(133)==r133 && Res("gems")==gems,"rename to another governor's name: 1013, no item/gem used");
        var first=wire.RenameWithCost(Req("ApiRenameReq",new(){["Name"]="ItemRenameA"}),1,1,1_000_001,accounts);
        Check(Code(first.Reply)==1 && Names(first.Reply)=="ApiRenameNtf,ApiCommAck" && first.Broadcast is not null && Item(133)==r133-1 && Res("gems")==gems &&
              (string)Sql("SELECT name FROM characters WHERE id=1")! =="ItemRenameA" && Decode(first.Broadcast).Single().Fields["Name"] as string=="ItemRenameA",
            "rename with item 133: item -1, name changed, ApiRenameNtf (also broadcast) before CommAck 1");
        Check(Code(wire.RenameWithCost(Req("ApiRenameReq",new(){["Name"]="ItemRenameA"}),1,1,1_000_001,accounts).Reply)==1 && Item(133)==r133-1,"same name again: OK without cost");
        if(Item(133)>0)Check(Code(wire.RenameWithCost(Req("ApiRenameReq",new(){["Name"]="ItemRenameB"}),1,1,1_000_001,accounts).Reply)==1 && Item(133)==0,"rename uses the last item 133");
        var gemsBefore=Res("gems");
        var paid=wire.RenameWithCost(Req("ApiRenameReq",new(){["Name"]="ItemRenameC"}),1,1,1_000_001,accounts);
        var paidFrames=Decode(paid.Reply);
        Check(Code(paid.Reply)==1 && paidFrames[0].Name=="ApiResourceNtf" && List(paidFrames[0].Fields,"Res").Any(x=>N(x["Type"])==5 && N(x["Value"])==gemsBefore-500) &&
              Res("gems")==gemsBefore-500,"rename without item: 500 gems (ITM_Change_Name_Gem), ResourceNtf gems before RenameNtf/CommAck");
        var poor=wire.RenameWithCost(Req("ApiRenameReq",new(){["Name"]="ItemRenameD"}),1,1,1_000_001,accounts);
        Check(Code(poor.Reply)==110 && (string)Sql("SELECT name FROM characters WHERE id=1")! =="ItemRenameC" && Res("gems")==gemsBefore-500,"rename without item and gems: 110, name unchanged");
        InventoryProof("after renames");
        Console.WriteLine($"LOCAL_ITEM_USE_CHECKS={_passed}");
    }
}
