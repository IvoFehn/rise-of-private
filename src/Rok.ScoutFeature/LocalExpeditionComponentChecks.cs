using System.Collections;
using System.Text.Json;
using System.Text.RegularExpressions;
using Npgsql;

// Real-database component checks for local-instances-v1 + local-expedition-v1 (docs/local-rules/instances.md, expedition.md)
// with character 1 on an owned disposable rok_dgwt_* clone (scripts/Test-LocalExpedition.ps1). Every request and answer goes
// through the original protocol schema (3005/3006 envelopes through the original NativeDungeonTransport); every answer carries
// all schema-required fields. No client, no socket.
public static class LocalExpeditionComponentChecks
{
    private const string ProtectedParent="rok_dgwt_7ef75904134f4c14a5c74f689ded7ef3";
    private static int _passed;
    private static void Check(bool ok,string name)
    {
        if(!ok)throw new InvalidOperationException("EXPEDITION_CHECK_FAILED "+name);
        _passed++;Console.WriteLine("EXPEDITION_CHECK_OK "+name);
    }
    private sealed record Decoded(string Name,IReadOnlyDictionary<string,object?> Fields,string? Session=null);
    private static IReadOnlyDictionary<string,object?> D(IReadOnlyDictionary<string,object?> f,string k)=>(IReadOnlyDictionary<string,object?>)f[k]!;
    private static List<IReadOnlyDictionary<string,object?>> L(IReadOnlyDictionary<string,object?> f,string k)=>
        f.GetValueOrDefault(k) is IEnumerable e?e.Cast<object?>().OfType<IReadOnlyDictionary<string,object?>>().ToList():[];
    private static long N(object? v)=>v switch{int i=>i,long l=>l,_=>0};

    public static void Run(string cloneReceipt,string schemaPath,string cataloguePath)
    {
        var connection=Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION")??throw new InvalidDataException("Explicit clone connection required");
        var cfg=new NpgsqlConnectionStringBuilder(connection);
        using(var receipt=JsonDocument.Parse(File.ReadAllBytes(cloneReceipt)))
        {
            var r=receipt.RootElement;
            if(r.GetProperty("purpose").GetString()!="native-feature" || cfg.Database!=r.GetProperty("database").GetString() ||
               cfg.Database==ProtectedParent || cfg.Host!="127.0.0.1" || !Regex.IsMatch(cfg.Database??"","^rok_dgwt_[a-f0-9]{32}$"))
                throw new InvalidDataException("Matching owned disposable clone required");
        }
        // A. Switches and rules.
        using(var none=JsonDocument.Parse("{\"clientBuild\":\"1.1.12.20\"}"))Check(LocalExpeditionSettings.Parse(none.RootElement) is null,"without-section-nothing-enabled");
        using(var off=JsonDocument.Parse("{\"expedition\":{\"enabled\":false}}"))Check(LocalExpeditionSettings.Parse(off.RootElement) is null,"disabled-section-nothing-enabled");
        var shipped=LocalExpeditionSettings.Load(Environment.GetEnvironmentVariable("ROK_LOCAL_GAME_RULES"))??throw new InvalidDataException("expedition must be enabled in the checked config");
        Check(shipped.Revision=="local-expedition-v1" && shipped.Shop.Length>=shipped.ShopSlots,"shipped-settings");
        var settings=shipped with{ResultDelaySeconds=1}; // fast result push for the check only
        var reader=NewCharacterRules.CatalogueReader(cataloguePath);
        var rules=LocalExpeditionRules.FromTables(reader,settings);
        var s1=rules.Stages[1];
        Check(s1.Map=="Scenario_1" && s1.StageType==1 && s1.PreStage==0 && s1.TroopsLimit==1 && s1.GameTime==120 &&
              s1.Cond2==1 && s1.Param2==60 && s1.Cond3==2 && s1.Param3==50,"stage-1-original-row");
        Check(s1.Enemies.Length==2 && s1.Enemies[0].Units.GetValueOrDefault(1)==700 && s1.Enemies[0].HeroId>0,"stage-1-enemies-from-pve-tables");
        Check(s1.FirstKill.Any(l=>l.Type==1 && l.SubType==LocalExpeditionRules.Emblem && l.Value==100) && s1.StarReward.Length>=3,"stage-1-rewards-from-rewards-table");
        Check(rules.Stages.Values.All(s=>LocalExpeditionRules.Supported(s.StageType)) && !rules.Stages.ContainsKey(3008) && rules.Stages.Count>=80,"only-supported-stage-types");
        Check(rules.UnlockHall==5 && rules.ShopRefreshMax==5 && rules.ShopRefreshCost==100,"gdconst-unlock-and-shop-refresh");
        var strong=rules.Battle(s1,new Dictionary<int,long>{[1]=20_000},10);
        Check(strong.Win && strong.FinishedStars.SequenceEqual([1,2,3]) && strong.Seconds<=60,"battle-strong-army-three-stars");
        var weak=rules.Battle(s1,new Dictionary<int,long>{[1]=200},1);
        Check(!weak.Win && weak.FinishedStars.Length==0 && weak.PlayerLost==200,"battle-weak-army-defeat");
        var even=rules.Battle(s1,new Dictionary<int,long>{[1]=2_000},1);
        Check(even.Win && even.FinishedStars.Contains(1) && even.PlayerLost>0,"battle-starter-pool-wins-stage-1");
        Check(rules.ShopOffer(10,0).Select(i=>i.Id).Distinct().Count()==settings.ShopSlots+3 && !rules.ShopOffer(10,0).SequenceEqual(rules.ShopOffer(10,1)),"shop-offer-rotates");
        // UIObjectScenarioShopMainPage.RefershTopItem: assert(HeroHandler.Piece2Hero(itemId)) for ShopItemInfos 1..3 (client crash
        // inst-004 when slot 2 held a non-sculpture); the rest must be ordinary goods.
        var pieceHero=reader("hero_Piece").Where(r=>r["HeroID"].GetDouble()>0).GroupBy(r=>(int)r["ID"].GetDouble()).ToDictionary(g=>g.Key,g=>(int)g.First()["HeroID"].GetDouble());
        Check(Enumerable.Range(0,40).All(d=>Enumerable.Range(0,6).All(rf=>
            rules.ShopOffer(d,rf).Take(3).All(i=>pieceHero.ContainsKey(i.ItemId)) && rules.ShopOffer(d,rf).Skip(3).All(i=>!pieceHero.ContainsKey(i.ItemId)))),
            "shop-slots-1-3-always-commander-sculptures");

        // B. Store on the clone.
        using var data=NpgsqlDataSource.Create(connection);
        object? Sql(string sql,params object?[] values){using var db=data.OpenConnection();using var c=new NpgsqlCommand(sql,db);foreach(var v in values)c.Parameters.AddWithValue(v??DBNull.Value);return c.ExecuteScalar();}
        Check(Convert.ToInt64(Sql("SELECT count(*) FROM characters WHERE id=1 AND civilization>0"))==1,"fixture-character-1");
        Sql("UPDATE buildings SET level=greatest(level,6) WHERE character_id=1 AND id='1'");
        Sql("UPDATE resources SET amount=greatest(amount,10000) WHERE character_id=1 AND kind='gems'");
        var items=reader("items_items").Select(r=>r["ID"].GetInt32()).ToHashSet();
        using var rewards=new LocalRewardGranter(connection,items.Contains,null);
        using var store=new LocalExpeditionStore(connection,rules,rewards);
        store.Initialize();store.Initialize();
        Check(Convert.ToInt64(Sql("SELECT count(*) FROM pg_tables WHERE tablename LIKE 'local_expedition_v1_%'"))==3,"schema-idempotent");
        Sql("DELETE FROM local_expedition_v1_stages WHERE character_id=1");Sql("DELETE FROM local_expedition_v1_players WHERE character_id=1");
        Sql("DELETE FROM local_expedition_v1_shop WHERE character_id=1");
        Sql("DELETE FROM local_reward_ledger WHERE character_id=1 AND source=$1",LocalExpeditionStore.Source); // repeatable on one clone
        Check(store.Pool(1).Values.Sum()>=settings.MinimumPool,"pool-at-least-minimum");

        var protocol=new VersionedProtocolAdapter(schemaPath);
        var dungeon=new NativeDungeonTransport(protocol,schemaPath);
        var transport=new LocalInstanceTransport(protocol,dungeon);
        var registry=new LocalInstanceRegistry();
        var wire=new LocalExpeditionWire(protocol,store,transport,registry,null);
        var required=new LocalAllianceComponentChecks.RequiredFields(schemaPath);
        VersionedProtocolAdapter.GatewayFrame Req(string api,Dictionary<string,object?> fields)
        {
            if(!protocol.TryDecodeFrame(protocol.Frame(api,fields),out var frame,out _) || frame is null)throw new InvalidDataException("Request did not round-trip");
            return frame with{Fields=frame.Fields??new Dictionary<string,object?>()};
        }
        List<Decoded> Decode(byte[] bytes,string context)
        {
            var list=new List<Decoded>();
            for(var offset=0;offset<bytes.Length;)
            {
                if(!protocol.TryDecodeFrame(bytes.AsSpan(offset),out var frame,out var used) || frame is null || used<=0)throw new InvalidDataException("Undecodable frame "+context);
                if(frame.ApiId==3006)
                {
                    var n=dungeon.DecodeNotification(frame);
                    required.Verify(protocol,n.Inner);
                    list.Add(new(n.Inner.ApiName??"",n.Inner.Fields??new Dictionary<string,object?>(),n.Session));
                }
                else{required.Verify(protocol,frame);list.Add(new(frame.ApiName??"",frame.Fields??new Dictionary<string,object?>()));}
                offset+=used;
            }
            return list;
        }
        // Session-wrapped request exactly as NetMessageMgr.SendRequest builds it (3005 {Session, Data = bare Msg}).
        VersionedProtocolAdapter.GatewayFrame Wrapped(string session,string api,Dictionary<string,object?> fields)
        {
            var framed=protocol.Frame(api,fields);
            if(!NativeGatewayFraming.TryReadHeader(framed,out var header,out var body))throw new InvalidDataException("Frame header");
            return Req("ApiDungeonMapReq",new(){["Session"]=session,["Data"]=framed.AsSpan(header,body).ToArray()});
        }
        List<Decoded> Nested(LocalInstance instance,string api,Dictionary<string,object?> fields)
        {
            var outer=Wrapped(instance.Session,api,fields);
            var message=transport.Unwrap(outer);
            Check(message.Session==instance.Session && message.Inner.ApiName==api,"envelope-roundtrip-"+api);
            return Decode(transport.Wrap(message.Session,wire.Nested(instance,message.Inner,1,1)),api);
        }

        // C. Lists before playing.
        var info=Decode(wire.Handle(Req("ApiGetScenarioInfoReq",new()),1,1).Head,"3024").Single();
        Check(info.Name=="ApiGetScenarioInfoAck" && L(info.Fields,"List").Count==0 && !info.Fields.ContainsKey("RunningDungeon"),"scenario-info-empty-without-running-dungeon");
        var menu=Decode(wire.BattleMenu(1),"7603");
        Check(menu.Count==2 && menu[0].Name=="ApiBattleMenuNtf" && L(menu[0].Fields,"Battle").Any(b=>N(b["Id"])==1 && N(b["Unlock"])==3) &&
              menu[1].Name=="ApiCommAck" && N(menu[1].Fields["Api"])==7603 && N(menu[1].Fields["Code"])==1,"battle-menu-scenario-unlocked");
        // Other modes ride along on the 7603 answer: a registered row (Sunset Canyon Id 2) and top-level fields (ArenaTimes).
        var rideAlong=true;
        LocalBattleMenu.Register((c,_)=>rideAlong?new(){["Id"]=2,["Unlock"]=3,["Order"]=3}:null);
        LocalBattleMenu.RegisterFields(c=>rideAlong?new(){["ArenaTimes"]=4,["ArenaMaxTimes"]=5}:new());
        var shared=Decode(wire.BattleMenu(1),"7603-shared");rideAlong=false;
        Check(L(shared[0].Fields,"Battle").Any(b=>N(b["Id"])==1) && L(shared[0].Fields,"Battle").Any(b=>N(b["Id"])==2 && N(b["Unlock"])==3) &&
              N(shared[0].Fields["ArenaTimes"])==4 && N(shared[0].Fields["ArenaMaxTimes"])==5,"battle-menu-carries-registered-modes");
        var lockedStart=Decode(wire.Handle(Req("ApiStartScenarioReq",new(){["CfgID"]=2}),1,1).Head,"3020-locked").Single();
        Check(lockedStart.Name=="ApiCommAck" && N(lockedStart.Fields["Code"])==3050,"stage-2-locked-before-stage-1");
        var badStart=Decode(wire.Handle(Req("ApiStartScenarioReq",new(){["CfgID"]=3008}),1,1).Head,"3020-tutorial").Single();
        Check(badStart.Name=="ApiCommAck" && N(badStart.Fields["Code"])==3050,"unsupported-stage-refused");

        // D. One run of stage 1 through the instance map.
        var pushed=new List<byte[]>();
        LocalInstanceMaps.Push=(player,bytes)=>{lock(pushed)pushed.Add(bytes);return Task.FromResult(player==1_000_001?1:0);};
        var start=Decode(wire.Handle(Req("ApiStartScenarioReq",new(){["CfgID"]=1}),1,1).Head,"3020").Single();
        var startInfo=D(start.Fields,"Info");
        Check(start.Name=="ApiStartScenarioAck" && N(startInfo["CfgID"])==1 && N(startInfo["State"])==2 && N(startInfo["Type"])==1 &&
              startInfo["Session"] is string sess && sess.StartsWith("rok-inst-1-") && start.Fields["IsExistDungeon"] is false,"start-ack-init-complete");
        var instance=registry.Get((string)startInfo["Session"]!)!;
        Check(registry.OfMember(1,LocalInstanceMaps.TypeScenario)==instance,"instance-registered-for-member");
        var guest=Nested(instance,"ApiGuestEnterDungeonMapReq",new(){["AllianceId"]=0L}).Single();
        var world=D(guest.Fields,"WorldMap");
        Check(guest.Name=="ApiGuestEnterDungeonMapAck" && guest.Session==instance.Session && L(world,"Squares").Count==2 &&
              world["MapID"] as string=="Scenario_1" && N(guest.Fields["DungeonId"])==1 && D(guest.Fields,"InitPos")["X"] is float,"guest-enter-ack-enemies-wrapped");
        Check(L(world,"Squares").All(sq=>N(sq["PlayerId"])==-2 && D(sq,"NpcInfo")["NpcType"] is int t && t>=1 && L(sq,"Troops").Count==1),"enemy-squares-barbarian-template");
        var view=Nested(instance,"ApiUpdateViewReq",new(){["Pos"]=new Dictionary<string,object?>{["X"]=455f,["Y"]=446f},["Level"]=1}).Single();
        Check(view.Name=="ApiCommAck" && N(view.Fields["Api"])==1004 && N(view.Fields["Code"])==1 && view.Session==instance.Session,"update-view-commack-ok");
        var prepare=Nested(instance,"ApiGetScenarioPrepareInfoReq",new()).Single();
        Check(prepare.Name=="ApiGetScenarioPrepareInfoAck" && L(prepare.Fields,"SpawnPosList").Count==1 && N(L(prepare.Fields,"SpawnPosList")[0]["Type"])==3,"prepare-spawn-positions");
        // Full commander list of the connection (retained documents + overlay, as ApiHeroListAck): a starting commander that is
        // NOT in the local-commanders overlay (client-test finding inst-003: Scipio was refused with CommAck 4).
        IReadOnlyList<IReadOnlyDictionary<string,object?>> heroList=[new Dictionary<string,object?>{["HeroId"]=7,["Level"]=12,["Exp"]=0L,["Star"]=2,
            ["StarExp"]=0L,["Locked"]=false,["State"]=1,["Awaked"]=false,["CurrentPage"]=0,["TalentPoints"]=0}];
        var troops=Decode(wire.Handle(Req("ApiGetScenarioTroopReq",new(){["CfgID"]=1}),1,1,heroList).Head,"3038").Single();
        Check(troops.Name=="ApiGetScenarioTroopAck" && L(troops.Fields,"Units").Sum(u=>N(u["Count"]))>=settings.MinimumPool,"troop-ack-pool");
        Check(L(troops.Fields,"Heros").Select(h=>N(h["HeroId"])).SequenceEqual(new long[]{7}),"troop-ack-lists-connection-commanders");
        // Client sequence after the troop list: (session) 1004 UpdateView again, then the unwrapped 3010.
        var view2=Nested(instance,"ApiUpdateViewReq",new(){["Pos"]=new Dictionary<string,object?>{["X"]=455f,["Y"]=446f},["Level"]=1}).Single();
        Check(view2.Name=="ApiCommAck" && N(view2.Fields["Code"])==1,"second-update-view-commack-ok");
        Dictionary<string,object?> Troop(int pos,long count,int hero=7)=>new(){["Id"]=pos,["Type"]=3,
            ["Heros"]=new object[]{new Dictionary<string,object?>{["HeroId"]=hero,["Label"]=1}},
            ["Units"]=new object[]{new Dictionary<string,object?>{["UnitId"]=1,["Count"]=count}}};
        // 3010 exactly as ScenarioHandler.LandDungeonMapReq sends it: NOT session-wrapped (SendRequest with 4 arguments),
        // msg {Session, ResultPreview, Troops[{Id,Heros,Units,Type}]}; plain 3011 / CommAck reply (client-test finding inst-002).
        Decoded Land(Dictionary<string,object?> fields)
        {
            var reply=Decode(wire.LandDirect(Req("ApiLandDungeonMapReq",fields),1,1,heroList),"3010").Single();
            Check(reply.Session is null,"land-reply-not-wrapped");
            return reply;
        }
        var lost=Land(new(){["Session"]="rok-inst-1-000000000000000000000000",["ResultPreview"]=0f,["Troops"]=new object[]{Troop(1,100)}});
        Check(lost.Name=="ApiCommAck" && N(lost.Fields["Api"])==3010 && N(lost.Fields["Code"])==3004,"land-unknown-session-3004");
        var notOwned=Land(new(){["Session"]=instance.Session,["ResultPreview"]=0f,["Troops"]=new object[]{Troop(1,100,hero:8)}});
        Check(notOwned.Name=="ApiCommAck" && N(notOwned.Fields["Code"])==4 && instance.State==2,"land-commander-not-owned-refused");
        var tooMany=Land(new(){["Session"]=instance.Session,["ResultPreview"]=0f,["Troops"]=new object[]{Troop(1,100),Troop(2,100)}});
        Check(tooMany.Name=="ApiCommAck" && N(tooMany.Fields["Code"])==3008,"land-more-troops-than-limit-refused");
        var over=Land(new(){["Session"]=instance.Session,["ResultPreview"]=0f,["Troops"]=new object[]{Troop(1,store.Pool(1).Values.Sum()+1)}});
        Check(over.Name=="ApiCommAck" && N(over.Fields["Code"])==110,"land-more-units-than-pool-refused");
        var land=Land(new(){["Session"]=instance.Session,["ResultPreview"]=0f,["Troops"]=new object[]{Troop(1,Math.Min(5_000,store.Pool(1).Values.Sum()))}});
        Check(land.Name=="ApiLandDungeonMapAck" && N(land.Fields["EndTime"])-N(land.Fields["StartTime"])==120_000 && instance.State==3,"land-ack-running");
        var landAgain=Land(new(){["Session"]=instance.Session,["ResultPreview"]=0f,["Troops"]=new object[]{Troop(1,100)}});
        Check(landAgain.Name=="ApiLandDungeonMapAck" && N(landAgain.Fields["StartTime"])==N(land.Fields["StartTime"]),"land-repeat-same-times");
        var entered=Nested(instance,"ApiEnterDungeonMapReq",new());
        var enter=entered[0];
        Check(enter.Name=="ApiEnterDungeonMapAck" && L(D(enter.Fields,"WorldMap"),"Squares").Count==3 &&
              L(D(enter.Fields,"WorldMap"),"Squares").Count(sq=>N(sq["PlayerId"])==1_000_001)==1,"enter-ack-with-landed-troop");
        Check(entered.Count==2 && entered[1].Name=="ApiSquareUpdateNtf" && entered[1].Session==instance.Session &&
              N(D(entered[1].Fields,"Square")["PlayerId"])==1_000_001,"landed-troop-square-update-after-enter");
        Check(Nested(instance,"ApiEnterDungeonMapReq",new()).Count==1,"repeated-enter-no-second-square-push");
        var other=Nested(instance,"ApiCastHeroRageSkillReq",new(){["TroopId"]=1L}).Single();
        Check(other.Name=="ApiCommAck" && N(other.Fields["Code"])==1,"rage-skill-accepted");
        for(var i=0;i<60 && instance.State==3;i++)Thread.Sleep(100);
        Thread.Sleep(200);
        var pushes=pushed.SelectMany(b=>Decode(b,"push")).ToList();
        Check(instance.State==4 && pushes.Any(p=>p.Name=="ApiSquareUpdateNtf" && p.Session==instance.Session) &&
              pushes.Count(p=>p.Name=="ApiCharDisappearNtf" && p.Session==instance.Session)==2 &&
              pushes.Single(p=>p.Name=="ApiDungeonUpdateNtf").Session is null &&
              N(pushes.Single(p=>p.Name=="ApiDungeonUpdateNtf").Fields["State"])==4,"result-pushed-success");
        var end=Decode(wire.Handle(Req("ApiEndScenarioReq",new()),1,1) is var er?er.Head.Concat(er.Tail).ToArray():[],"3022");
        var endAck=end.Single(d=>d.Name=="ApiEndScenarioAck");
        Check(L(D(endAck.Fields,"FirstLoots"),"Loots").Any(l=>N(l["SubType"])==7 && N(l["Value"])==100) && ((IEnumerable)endAck.Fields["FinishedStar"]!).Cast<object>().Count()>=1 &&
              N(D(endAck.Fields,"Info")["Star"])>=1 && L(endAck.Fields,"BattleState").Count==1,"end-ack-first-clear-stars");
        Check(end.Any(d=>d.Name=="ApiResourceNtf" && L(d.Fields,"Res").Any(r=>N(r["Type"])==7 && N(r["Value"])==100)),"emblem-ntf-after-first-clear");
        Check(registry.Get(instance.Session) is null && store.Stage(1,1) is {Wins:1,Star:>=1} && store.Emblems(1)==100,"stage-row-and-emblems-booked");
        var info2=Decode(wire.Handle(Req("ApiGetScenarioInfoReq",new()),1,1).Head,"3024b").Single();
        Check(L(info2.Fields,"List").Single() is var row && N(row["CfgID"])==1 && N(row["Star"])>=1,"scenario-info-lists-cleared-stage");
        var start2=Decode(wire.Handle(Req("ApiStartScenarioReq",new(){["CfgID"]=2}),1,1).Head,"3020b").Single();
        Check(start2.Name=="ApiStartScenarioAck","stage-2-unlocked-after-stage-1");
        // Abort (HUD exit): EndScenario before a result books nothing.
        var abort=Decode(wire.Handle(Req("ApiEndScenarioReq",new()),1,1).Head,"3022-abort").Single();
        Check(abort.Name=="ApiEndScenarioAck" && L(D(abort.Fields,"FirstLoots"),"Loots").Count==0 && N(D(abort.Fields,"Info")["Star"])==0 &&
              store.Stage(1,2) is null && registry.OfMember(1)==null,"abort-before-result-books-nothing");
        var noRun=Decode(wire.Handle(Req("ApiEndScenarioReq",new()),1,1).Head,"3022-none").Single();
        Check(noRun.Name=="ApiCommAck" && N(noRun.Fields["Code"])==3005,"end-without-instance-refused");
        // Foreign / unknown session.
        var foreign=registry.Create(LocalInstanceMaps.TypeScenario,1,2);
        Check(!foreign.Members.Contains(1),"foreign-instance-not-member");
        registry.Remove(foreign);

        // E. 3-star reward and shop.
        Sql("UPDATE local_expedition_v1_stages SET star=3 WHERE character_id=1 AND cfg_id=1");
        var claim=wire.Handle(Req("ApiGetScenarioRewardReq",new(){["CfgID"]=1,["All"]=false}),1,1);
        var claimAck=Decode(claim.Tail,"3026").Single();
        Check(claimAck.Name=="ApiGetScenarioRewardAck" && L(D(claimAck.Fields,"Loots"),"Loots").Count>=1 && store.Stage(1,1)!.RewardStar==3,"three-star-reward-claimed-once");
        var again=Decode(wire.Handle(Req("ApiGetScenarioRewardReq",new(){["CfgID"]=1,["All"]=false}),1,1).Head,"3026b").Single();
        Check(again.Name=="ApiCommAck" && N(again.Fields["Code"])==8,"three-star-reward-not-twice");
        var shop=Decode(wire.Handle(Req("ApiGetScenarioShopReq",new()),1,1).Head,"3028").Single();
        Check(shop.Name=="ApiGetScenarioShopAck" && L(shop.Fields,"Items").Count==settings.ShopSlots+3 && N(shop.Fields["RefreshTimeMax"])==5,"shop-list");
        Check(L(shop.Fields,"Items").Take(3).All(i=>pieceHero.ContainsKey((int)N(i["ItemId"]))) && N(L(shop.Fields,"Items")[0]["Id"])>100,"shop-ack-featured-sculptures-first");
        // RefreshNormalItem shows "sold out" only for Limit && LimitCount==0 and the client counts LimitCount down after a buy:
        // ordinary goods carry Limit with the remaining daily count (shipped: once per day, so a bought slot is sold out).
        Check(L(shop.Fields,"Items").Skip(3).All(i=>i["Limit"] is true && N(i["LimitCount"])>=1),"shop-goods-limited-for-sold-out-display");
        var gemsBefore=Convert.ToInt64(Sql("SELECT amount FROM resources WHERE character_id=1 AND kind='gems'"));
        var refreshed=wire.Handle(Req("ApiRefreshScenarioShopReq",new()),1,1);
        var refreshAck=Decode(refreshed.Tail,"3030").Single();
        Check(refreshAck.Name=="ApiRefreshScenarioShopAck" && N(refreshAck.Fields["RefreshTimes"])==1 &&
              Convert.ToInt64(Sql("SELECT amount FROM resources WHERE character_id=1 AND kind='gems'"))==gemsBefore-100,"shop-refresh-costs-100-gems");
        var buy=Decode(wire.Handle(Req("ApiBuyScenarioShopReq",new(){["Id"]=(int)N(L(refreshAck.Fields,"Items")[0]["Id"])}),1,1).Head,"3032").Single();
        Check(buy.Name=="ApiCommAck" && N(buy.Fields["Code"])==8,"shop-buy-without-inventory-continuation-refused");
        var stray=Decode(wire.Handle(Req("ApiBuyScenarioShopReq",new(){["Id"]=999}),1,1).Head,"3032b").Single();
        Check(stray.Name=="ApiCommAck" && N(stray.Fields["Code"])==313,"shop-buy-unknown-id-313");
        // King of Exploration value.
        using(var db=data.OpenConnection())Check(LocalExpeditionStore.TotalStars(db,1)==3,"ranking-scenario-total-stars");
        // Login ends a running instance and sends the medal balance.
        var running=Decode(wire.Handle(Req("ApiStartScenarioReq",new(){["CfgID"]=1}),1,1).Head,"3020c").Single();
        var login=Decode(wire.Login(1),"login").Single();
        Check(running.Name=="ApiStartScenarioAck" && registry.OfMember(1)==null && login.Name=="ApiResourceNtf" &&
              N(L(login.Fields,"Res")[0]["Type"])==7,"login-ends-instance-and-sends-emblems");
        LocalInstanceMaps.Push=null;
        Console.WriteLine("EXPEDITION_COMPONENT_CHECKS_PASSED="+_passed);
    }
}
