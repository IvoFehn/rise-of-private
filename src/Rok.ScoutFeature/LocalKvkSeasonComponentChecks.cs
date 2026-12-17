using System.Text.Json;
using Npgsql;
using Rok.Persistence;
using Rok.PowerV131;

// local-kvk-season-v1 and local-kingdom-titles-v1 component checks (section G of Test-LocalEndgame.ps1), after the
// local-kvk-combat-v1 section: character 2 stands in the Lost Kingdom, its one-member alliance holds the altar and a pass.
// Opening schedule, zones/gates, player garrison + PvP fight for a held stronghold, honour coins (item 234), season tasks,
// crusader achievement rewards, season shop, alliance/kingdom boards, KvK events, Lost Temple king, titles with buffs,
// kingdom buff, king skill, gifts, endgame outbox tick, territory, settlement with reward mails and season review.
public static partial class LocalEndgameComponentChecks
{
    private static void KvkSeason(string connection,string configPath,LocalEndgameSettings settings,Func<string,Dictionary<string,JsonElement>[]> Table,
        RecoveredNativeRules recovered,NativeBuildingSpeedups speedups,NativePowerStore power,Rok.Persistence.NativeHeroDocumentCodec heroCodec,VersionedProtocolAdapter protocol,
        WorldMapService world,WorldMapConfig worldConfig,Rok.CityUpgradeV286.CityUpgradeStore cities,NpgsqlConnection db,Func<string,object[],object?> Sql)
    {
        // ---- G1: settings
        var core=LocalKvkSeasonSettings.Load(configPath)??throw new InvalidDataException("endgame.kvk.seasonCore must be enabled (scripts/new-endgame-rules.py)");
        var titles=LocalKingdomTitleSettings.Load(configPath)??throw new InvalidDataException("endgame.titles must be enabled (scripts/new-endgame-rules.py)");
        bool Rejects(string json){try{using var d=JsonDocument.Parse(json);LocalKvkSeasonSettings.Parse(d.RootElement);LocalKingdomTitleSettings.Parse(d.RootElement);return false;}catch(InvalidDataException){return true;}}
        Check(Rejects("{\"endgame\":{\"kvk\":{\"seasonCore\":{\"enabled\":true,\"revision\":\"x\"}}}}"),"season-core-revision-prefix");
        Check(Rejects("{\"endgame\":{\"kvk\":{\"seasonCore\":{\"enabled\":true,\"revision\":\"local-kvk-season-v1\",\"zones\":[{\"radius\":500,\"passLevel\":1},{\"radius\":900,\"passLevel\":2}]}}}}"),"season-core-zones-outer-first");
        Check(Rejects("{\"endgame\":{\"kvk\":{\"seasonCore\":{\"enabled\":true,\"revision\":\"local-kvk-season-v1\",\"tasks\":[{\"id\":1,\"kind\":\"dance\",\"goal\":1}]}}}}"),"season-core-task-kind");
        Check(Rejects("{\"endgame\":{\"enabled\":true,\"titles\":{\"enabled\":true,\"revision\":\"local-kingdom-titles-v1\",\"temple\":{\"x\":10,\"y\":10}}}}"),"titles-temple-inside-map");
        using(var off=JsonDocument.Parse("{\"endgame\":{\"kvk\":{\"season\":1}}}"))Check(LocalKvkSeasonSettings.Parse(off.RootElement) is null && LocalKingdomTitleSettings.Parse(off.RootElement) is null,"season-core-and-titles-off-without-section");
        Check(core.Tasks.Length>0 && core.Shop.Length>0 && core.Zones.Length==2 && titles.TempleId>0,"config-season-core-and-titles");

        var time=new ManualTime();
        long Ms()=>time.Now.ToUnixTimeMilliseconds();void Set(long ms){if(ms>Ms())time.Now=DateTimeOffset.FromUnixTimeMilliseconds(ms);}
        var mailRules=LocalMailRules.Load(configPath)??throw new InvalidDataException("mail section required");
        using var mail=new LocalMailStore(connection,mailRules,LocalMailCatalogue.Load(Environment.GetEnvironmentVariable("ROK_CONSTRUCTION_CATALOG")!),protocol.Encode,speedups.Inventory);
        using var store=new LocalEndgameStore(connection,settings,Table,(a,c)=>power.Read(a,c).Total,cities,worldConfig.Placement){Time=time,SeasonCore=core,Titles=titles};
        using var rewards=new LocalRewardGranter(connection,store.IsItem,speedups.Inventory,time);
        store.Mail=mail;store.Rewards=rewards;
        store.Initialize();store.Initialize();
        Check(Sql("SELECT count(*) FROM pg_tables WHERE tablename IN ('local_kvk_settlements','local_kvk_rewards','local_kvk_coin_log','local_kvk_task_progress','local_kvk_shop_buys','local_endgame_outbox','local_kingdom_kings','local_kingdom_titles','local_kingdom_buffs','local_kingdom_skills','local_kingdom_gifts')",[]) is 11L,"season-and-title-tables-additive");
        var wire=new LocalEndgameWire(protocol,store);
        long Acc(long c)=>store.AccountOf(c);
        List<Decoded> W(long c,string api,Dictionary<string,object?> f)=>Decode(protocol,wire.Handle(Req(protocol,api,f),Acc(c),c).Bytes);

        // ---- G2: Lost Temples, one per home kingdom in its own realm (schema-0 row, MapFortress, temple type 3)
        var temples=store.StrongholdStates().Where(s=>LocalEndgameStore.IsTempleSlot(s.Slot)).ToArray();
        Check(temples.Length==store.TempleKingdoms.Length && temples.Select(t=>world.Registry.Get(t.CharId)!.Realm).OrderBy(r=>r).SequenceEqual(store.TempleKingdoms.OrderBy(k=>k)),
            "temple-per-home-kingdom-in-own-realm ("+temples.Length+")");
        using(var doc=JsonDocument.Parse(world.Registry.Get(temples[0].CharId)!.PayloadJson))
            Check(doc.RootElement.GetProperty("wire").GetString()=="Fortresses" && doc.RootElement.GetProperty("fields").GetProperty("Type").GetInt32()==titles.TempleId,"temple-mapfortress-type-"+titles.TempleId);
        Check(Table("stronghold_Stronghold").Single(r=>r["Schema"].GetInt32()==titles.TempleSchema && r["ID"].GetInt32()==titles.TempleId)["Type"].GetInt32()==3,"temple-row-is-client-temple-type-3");

        // March engine with the season hooks.
        var pvpSettings=LocalPvpSettings.Load(configPath)!;var combatSettings=LocalCombatSettings.Load(configPath)!;var marchSettings=LocalMarchSettings.Load(configPath)!;
        var commanderRules=new LocalCommanderRules(recovered.Input,LocalGameRules.Current!.Commanders!);
        using var commanders=new LocalCommanderStore(connection,commanderRules,speedups,heroCodec,power);
        using var hospital=new LocalHospitalStore(connection,new LocalHospitalRules(recovered.Input,LocalGameRules.Current.Hospital!),speedups,power.ObserveLocalTroops,time);
        var combat=LocalCombatRules.FromTables(Table,combatSettings);
        using var combatRewards=new LocalRewardGranter(connection,combat.Items.Contains,speedups.Inventory,time);
        var quick=LocalPvpRules.FromTables(Table,pvpSettings with{MaxTicks=600,RequireCastleBuilding=false,CapacityWithoutCastle=25000},combat);
        using var service=new LocalMarchService(connection,LocalMarchRules.FromTables(Table,marchSettings),world,protocol,mail,time,new Random(29));
        service.Initialize();service.EnableCombat(combat,combatRewards,hospital,commanders,mail);service.EnablePvp(quick,mail);
        LocalMarchService.Strongholds=store;LocalMarchService.StrongholdCarrier=store.StrongholdCarrierInfo;LocalMarchService.ZoneDenial=store.ZoneDenial;
        var oldCurrent=LocalMarchService.Current;LocalMarchService.Current=service;
        store.SendGarrisonsHome=id=>service.SendStrongholdGarrisonHome(id);
        try
        {
            service.RefreshStrongholds();
            Check(Convert.ToInt64(Sql("SELECT count(*) FROM local_pvp_forts WHERE origin LIKE 'stronghold:%' AND removed_ms IS NULL",[]))==settings.Kvk.Strongholds.Length+temples.Length,"temple-fort-rows");
            for(var i=0;i<300 && (service.Active(1).Any() || service.Active(2).Any());i++){Set(Ms()+60_000);service.Advance();}
            var season=store.Season(Ms())!;
            Check(season.Running,"season-running");
            var slots=store.StrongholdStates().Where(s=>!LocalEndgameStore.IsTempleSlot(s.Slot)).ToArray();
            int TypeOf(LocalEndgameStore.StrongholdState s)=>settings.Kvk.Strongholds[s.Slot].Type;
            Dictionary<string,JsonElement> Row(LocalEndgameStore.StrongholdState s)=>Table("stronghold_Stronghold").Single(r=>r["Schema"].GetInt32()==settings.Kvk.Schema && r["ID"].GetInt32()==TypeOf(s));

            // ---- G3: opening schedule (level-4 sanctuary rests until season open + strongholdOpenHours[4])
            var sanctuary=slots.First(s=>Row(s)["Level"].GetInt32()==4);
            var opens=store.StrongholdOpenMs(season,Row(sanctuary));
            using(var tx=db.BeginTransaction())
            {
                using var p=JsonDocument.Parse(store.Payload(db,tx,sanctuary.CharId,"alive",Ms()));var pf=p.RootElement.GetProperty("fields");
                var expectRest=opens>Ms();
                Check(!expectRest || pf.GetProperty("Status").GetInt32()==2 && pf.GetProperty("StatusEndTime").GetInt64()==opens,"sanctuary-rests-until-opening (opens "+opens+")");
                Check(!expectRest || store.RallyDenial(db,tx,sanctuary.CharId,987654,Ms())==5027,"rally-on-unopened-sanctuary-5027");
                tx.Rollback();
            }

            // ---- G4: zones and gates
            Check(store.ZoneOf(core.CenterX,core.CenterY)==2 && store.ZoneOf(core.CenterX,core.CenterY-core.Zones[1].Radius+10)==2 &&
                  store.ZoneOf(core.CenterX+core.Zones[0].Radius-10,core.CenterY)==1 && store.ZoneOf(60,60)==0,"zone-rings");
            var allianceA=store.AllianceOfCharacter(2);
            Check(allianceA>0,"character-2-alliance-from-combat-section");
            var pass2=slots.Single(s=>TypeOf(s)==11);var pass1=slots.Single(s=>TypeOf(s)==10);
            int Unlocked(long a){using var tx=db.BeginTransaction();var u=store.UnlockedZone(db,tx,a,Ms());tx.Rollback();return u;}
            Check(store.StrongholdStates().Single(s=>s.Slot==pass1.Slot).Owner==allianceA && Unlocked(allianceA)==1,"level-1-pass-unlocks-zone-1");
            var inner=world.Registry.Get(slots.Single(s=>TypeOf(s)==4).CharId)!;
            Check(store.ZoneDenial(2,0,inner.X,inner.Y)==LocalEndgameStore.ZoneLocked && store.ZoneDenial(2,pass2.CharId,core.CenterX+600,core.CenterY+600) is null,
                "march-into-zone-2-refused-5026-gate-itself-allowed");
            Check(store.ZoneDenial(1,0,inner.X,inner.Y) is null,"zone-rule-only-in-the-lost-kingdom");
            Sql("UPDATE local_kvk_strongholds SET owner_alliance=$1 WHERE slot=$2",[allianceA,pass2.Slot]);
            Check(Unlocked(allianceA)==2 && store.ZoneDenial(2,0,inner.X,inner.Y) is null,"level-2-pass-unlocks-zone-2");

            // ---- G5: player garrison in the held altar, then a PvP rally against it
            var altar=slots.Single(s=>TypeOf(s)==4);
            Check(store.StrongholdStates().Single(s=>s.Slot==altar.Slot).Owner==allianceA,"altar-held-by-alliance-a");
            using(var tx=db.BeginTransaction())
            {
                Check(store.GarrisonDenial(db,tx,altar.CharId,allianceA,Ms())==1 && store.GarrisonDenial(db,tx,altar.CharId,0,Ms())==153 &&
                      store.GarrisonDenial(db,tx,altar.CharId,allianceA+777,Ms()) is null,"garrison-only-for-the-holding-alliance");
                tx.Rollback();
            }
            Sql("UPDATE armies SET unit_count=greatest(unit_count,3000) WHERE character_id=2 AND unit_id=1",[]);
            var marchWire=new LocalMarchWire(service);List<Decoded> sent=[];
            foreach(var count in new long[]{400,200,100,50})
            {
                sent=Decode(protocol,marchWire.Handle(Req(protocol,"ApiDispatchTroopReq",new()
                {
                    ["Heros"]=new object[]{new Dictionary<string,object?>{["HeroId"]=14,["Label"]=1,["Level"]=1}},
                    ["Units"]=new object[]{new Dictionary<string,object?>{["UnitId"]=1,["Count"]=count}},["TargetId"]=altar.CharId
                }),Acc(2),2,0).Bytes!);
                if(sent.Any(x=>x.Name=="ApiDispatchTroopAck" && N(x.Fields["Code"])==1))break;
            }
            Check(sent.SingleOrDefault(x=>x.Name=="ApiDispatchTroopAck") is { } dta && N(dta.Fields["Code"])==1,"1012-garrison-march-to-held-altar "+string.Join(",",sent.Select(x=>x.Name+(x.Fields.TryGetValue("Code",out var sc)?":"+N(sc):""))));
            var garrison=service.Active(2).Single(m=>m.TargetId==altar.CharId);
            Check(garrison.Purpose=="reinforce","garrison-march-purpose-reinforce");
            var detailMoving=W(2,"ApiStrongholdDetailReq",new(){["CharId"]=altar.CharId}).Single(x=>x.Name=="ApiStrongholdDetailAck");
            Check(A(detailMoving.Fields["Marchs"]).Length==1,"1198-moving-garrison-in-marchs");
            Set(garrison.LegEndMs);service.Advance();
            garrison=service.Get(garrison.Id)!;
            Check(garrison.State=="reinforcing","garrison-arrived-reinforcing");
            var detail=W(2,"ApiStrongholdDetailReq",new(){["CharId"]=altar.CharId}).Single(x=>x.Name=="ApiStrongholdDetailAck");
            Check(A(detail.Fields["Troops"]).Length==1 && N(M(A(detail.Fields["Troops"])[0])["PlayerId"])==1_000_002 && N(M(detail.Fields["Captain"])["TroopId"])==garrison.Id,"1198-garrison-troop-and-captain");
            var index=service.Index(garrison,Ms());
            Check(index["Carrier"] is Dictionary<string,object?> carrier && N(carrier["CharType"])==4 && N(carrier["StrongholdType"])==4 && N(index["State"])==8,"troop-index-carrier-stronghold-state-8");
            Check(Decode(protocol,marchWire.IndexFrame([garrison],Ms())).Count==1,"troop-index-with-stronghold-carrier-encodes");
            // Character 1: own alliance B, enters the Lost Kingdom, single attack on the altar (gates off, protection lifted: fixtures).
            var allianceSettings=LocalGameRules.Current.Alliance!;
            using var alliances=new LocalAllianceStore(connection,LocalAllianceRules.FromTables(n=>Table(n),allianceSettings),time);
            Sql("DELETE FROM local_alliance_members WHERE character_id=1",[]);
            Sql("UPDATE resources SET amount=amount+20000 WHERE character_id=1 AND kind='gems'",[]);
            var tag=new string(Enumerable.Range(0,3).Select(i=>(char)('M'+(int)(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()/(long)Math.Pow(11,i)%11))).ToArray());
            var allianceB=alliances.Create(1,1,"KvK B"+tag,"B"+tag,"1",1,"",true,1,0).AllianceId;
            Check(allianceB>0 && allianceB!=allianceA,"alliance-b-created");
            if(!store.InKvk(1))Check(store.EnterKvk(Acc(1),1,settings.Kvk.LostKingdomId)==1,"character-1-enters-lost-kingdom");
            Sql("UPDATE local_kvk_strongholds SET protect_until_ms=0 WHERE char_id=$1",[altar.CharId]);
            Sql("UPDATE armies SET unit_count=greatest(unit_count,6000) WHERE character_id=1 AND unit_id=1",[]);
            Sql("UPDATE local_combat_players SET ap=1500 WHERE character_id=1",[]);
            store.SeasonCore=core with{Gates=false};
            var tick2=new LocalEndgameWire.TickState();wire.Tick(Acc(2),2,tick2);
            List<Decoded> attack=[];
            foreach(var count in new long[]{5000,3000,2000,1000})
            {
                attack=Decode(protocol,marchWire.Handle(Req(protocol,"ApiDispatchTroopReq",new()
                {
                    ["Heros"]=new object[]{new Dictionary<string,object?>{["HeroId"]=14,["Label"]=1,["Level"]=1}},
                    ["Units"]=new object[]{new Dictionary<string,object?>{["UnitId"]=1,["Count"]=count}},["TargetId"]=altar.CharId,["Offensive"]=true
                }),Acc(1),1,0).Bytes!);
                if(attack.Any(x=>x.Name=="ApiDispatchTroopAck" && N(x.Fields["Code"])==1))break;
            }
            Check(attack.SingleOrDefault(x=>x.Name=="ApiDispatchTroopAck") is { } aa && N(aa.Fields["Code"])==1,"single-attack-on-garrisoned-altar "+string.Join(",",attack.Select(x=>x.Name+(x.Fields.TryGetValue("Code",out var sc2)?":"+N(sc2):""))));
            var attacker=service.Active(1).Single(m=>m.RallyId>0);
            Set(attacker.LegEndMs);service.Advance();
            var fight=service.PvpBattlesOf(attacker.Id).Single();
            Check(fight.Kind=="fort" && fight.Def.Count==2 && fight.Def[0].Kind=="npc" && fight.Def[1].Kind=="march" && fight.Def[1].Character==2,"battle-defenders-npc-side-plus-player-garrison");
            Check(Code(Decode(protocol,marchWire.Handle(Req(protocol,"ApiReceiveTroopReq",new(){["TroopId"]=garrison.Id,["Force"]=false}),Acc(2),2,0).Bytes!),1014)!=1 || service.Get(garrison.Id)!.State!="returning",
                "garrison-stays-while-stronghold-fights");
            for(var i=0;i<700 && service.PvpBattlesOf(attacker.Id).Single().State=="fighting";i++){Set(Ms()+combatSettings.TickMs*5);service.Advance();}
            var ended=service.PvpBattlesOf(attacker.Id).Single();
            var after=store.StrongholdStates().Single(s=>s.Slot==altar.Slot);
            Check(ended.State=="won" && after.Owner==allianceB && service.Get(garrison.Id) is {Active:false} ||
                  ended.State!="won" && after.Owner==allianceA && service.GetFort(altar.CharId)!.Units.Values.Sum()==0,"pvp-fight-for-held-altar "+ended.State+" owner "+after.Owner);
            service.SettlePvpFollowUps();
            Check(Sql("SELECT count(*) FROM local_mails WHERE character_id=2 AND mail_type='Battle' AND deleted_ms IS NULL",[]) is long reports && reports>=1,"garrison-owner-gets-battle-report");
            var captured=ended.State=="won";
            if(captured)Check(store.TaskValue(1,"capture")==1 && store.Honor(1)>0,"capture progress and honour for attacker");
            var tickAfter=Decode(protocol,wire.Tick(Acc(2),2,tick2));
            Check(!captured || tickAfter.Any(x=>x.Name=="ApiTerritoryUpdateNtf" && A(x.Fields["AsTerritorys"]).Length>=1),"territory-update-pushed-to-lost-kingdom-players");
            store.SeasonCore=core;
            for(var i=0;i<300 && (service.Active(1).Any() || service.Active(2).Any());i++){Set(Ms()+60_000);service.Advance();}

            // ---- G6: Season Coins (item 234) for honour, delivered through the inventory
            long Item(long c,int id)=>Sql("SELECT item_count FROM native_item_state WHERE character_id=$1 AND item_id=$2 AND expire_raw IS NULL",[c,id]) as long? ?? 0;
            using(var tx=db.BeginTransaction()){store.AddHonor(db,tx,2,3000,"component","component-honor:"+Guid.NewGuid().ToString("N"),Ms());tx.Commit();}
            var pending=LocalEndgameStore.PendingCoins(db,null,2);
            var coins0=Item(2,LocalEndgameStore.KvkCoinItem);
            Check(pending>=300,"honour-books-pending-coins "+pending);
            store.DeliverCoins(2);
            Check(Item(2,LocalEndgameStore.KvkCoinItem)==coins0+pending && LocalEndgameStore.PendingCoins(db,null,2)==0,"coins-delivered-as-item-234");
            using(var tx=db.BeginTransaction()){speedups.Inventory.Verify(db,tx,Acc(2),2);tx.Rollback();}
            Check(true,"inventory-verifies-after-coin-delivery");

            // ---- G7: alliance and kingdom honour boards (220)
            var aBoard=W(2,"ApiRankRangeReq",new(){["RankName"]=LocalEndgameWire.AllianceKeyPrefix+settings.Kvk.LostKingdomId,["From"]=0L,["To"]=100L}).Single(x=>x.Name=="ApiRankListAck");
            var aRow=M(A(aBoard.Fields["List"]).First());
            var aData=protocol.DecodePayload("RankDataAlliance",(byte[])aRow["Value"]!);
            Check(N(aRow["Id"])==store.AllianceHonorRanking().First().Id && !string.IsNullOrEmpty(aData["Abbr"] as string) && N(M(aBoard.Fields["SelfItem"])["Id"])==allianceA,"220-alliance-board-rankdataalliance");
            var kBoard=W(2,"ApiRankRangeReq",new(){["RankName"]=LocalEndgameWire.KingdomKeyPrefix+settings.Kvk.LostKingdomId,["From"]=0L,["To"]=100L}).Single(x=>x.Name=="ApiRankListAck");
            Check(A(kBoard.Fields["List"]).Length==settings.Kvk.Participants.Length &&
                  A(kBoard.Fields["List"]).All(r=>protocol.DecodePayload("RankDataCountry",(byte[])M(r)["Value"]!) is var cd && N(cd["ServerId"])>0),"220-kingdom-board-rankdatacountry-serverid");

            // ---- G8: KvK events (honour roll, alliance, kingdom, season tasks, shop)
            var events=wire.KvkEvents(2);
            Check(events.Select(e=>(string)e["UIType"]!).SequenceEqual(new[]{"PersonalAchievement","UnionAchievement","KingdomAchievement","KVKKe_Event_Kill","EXCHANGE"}),"kvk-events-five-uitypes");
            Check(Decode(protocol,protocol.Frame("ApiEventListNtf",new Dictionary<string,object?>{["List"]=events.Cast<object>().ToArray(),["Logs"]=Array.Empty<object>()})).Count==1 &&
                  Decode(protocol,protocol.Frame("ApiPlayerEventNtf",new Dictionary<string,object?>{["Events"]=wire.KvkPlayers(2).Cast<object>().ToArray()})).Count==1,"kvk-events-and-states-encode");
            Check(N(events[1]["TargetServerId"])==settings.Kvk.LostKingdomId && N(events[4]["TargetServerId"])==store.RealmOf(2).Home &&
                  A(events[4]["Exchanges"]).All(x=>N(M(A(M(x)["Need"])[0])["SubType"])==LocalEndgameStore.KvkCoinItem),"lost-land-boards-shop-in-home-tab-paid-with-234");
            Check(Decode(protocol,wire.HonorLogin(2)) is var login && login.Any(x=>x.Name=="ApiEventListUpdateNtf" && A(x.Fields["List"]).Length==5) && login.Any(x=>x.Name=="ApiKvkRankInfoNtf"),"login-push-kvk-events-rank-info");

            // ---- G9/G10: season task and crusader achievement claims with rewards
            var lootApi=protocol.ApiId("ApiPlayerEventLootGetReq");
            var tasksId=(string)events[3]["ID"]!;var honorId=(string)events[0]["ID"]!;
            var item34=Item(2,34);
            // Task 1 was claimed without reward in the local-kvk-combat-v1 section; task 2 (3000 honour) pays the configured reward.
            var claimAch=W(2,"ApiPlayerEventLootGetReq",new(){["EventId"]=honorId,["TaskId"]=2,["LootType"]=1});
            Check(Code(claimAch,lootApi)==1 && claimAch.Any(x=>x.Name=="ApiGsPlayerEventLootNtf") && Item(2,34)>item34,"crusader-achievement-2-pays-reward (honour "+store.Honor(2)+")");
            var again=W(2,"ApiPlayerEventLootGetReq",new(){["EventId"]=honorId,["TaskId"]=2,["LootType"]=1});
            Check(Code(again,lootApi)==1 && !again.Any(x=>x.Name=="ApiGsPlayerEventLootNtf") && rewards.Rows(2,"kvk-achievement").Length==1,"crusader-achievement-claimed-once");
            var honorTask=core.Tasks.First(t=>t.Kind=="honor");
            var claimTask=W(2,"ApiPlayerEventLootGetReq",new(){["EventId"]=tasksId,["TaskId"]=honorTask.Id,["LootType"]=1});
            Check(store.Honor(2)>=honorTask.Goal?Code(claimTask,lootApi)==1 && claimTask.Any(x=>x.Name=="ApiGsPlayerEventLootNtf"):Code(claimTask,lootApi)==8,"season-honour-task-claim");
            var barbarian=core.Tasks.FirstOrDefault(t=>t.Kind=="barbarian");
            if(barbarian is not null)Check(Code(W(2,"ApiPlayerEventLootGetReq",new(){["EventId"]=tasksId,["TaskId"]=barbarian.Id,["LootType"]=1}),lootApi)==(store.TaskValue(2,"barbarian")>=barbarian.Goal?1:8),"season-barbarian-task-needs-progress");
            var states=wire.KvkPlayers(2).Single(p=>(string)p["EventId"]! ==tasksId);
            Check(A(states["Tasks"]).Any(t=>N(M(t)["TaskId"])==honorTask.Id && (N(M(t)["TaskStatus"])==-2 || store.Honor(2)<honorTask.Goal)),"season-task-state-claimed");

            // ---- G11: season shop (1205), coins from item 234
            store.DeliverCoins(2);
            var shopId=(string)events[4]["ID"]!;var good=core.Shop[0];
            var coinsBefore=Item(2,LocalEndgameStore.KvkCoinItem);var goodBefore=Item(2,good.ItemId);
            var exchangeApi=protocol.ApiId("ApiPlayerEventExchangeReq");
            if(coinsBefore<good.Price)Check(Code(W(2,"ApiPlayerEventExchangeReq",new(){["EventId"]=shopId,["ExchangeId"]=good.Id,["Cnt"]=1}),exchangeApi)==110,"shop-without-coins-110");
            else
            {
                var buy=W(2,"ApiPlayerEventExchangeReq",new(){["EventId"]=shopId,["ExchangeId"]=good.Id,["Cnt"]=1});
                Check(Code(buy,exchangeApi)==1 && Item(2,LocalEndgameStore.KvkCoinItem)==coinsBefore-good.Price && Item(2,good.ItemId)==goodBefore+good.Count,"shop-buys-good-for-season-coins");
                Check(N(M(A(wire.KvkPlayers(2).Single(p=>(string)p["EventId"]! ==shopId)["Exchanges"]).First())["Cnt"])==1,"shop-count-in-player-event");
            }
            if(good.Limit>0)Check(Code(W(2,"ApiPlayerEventExchangeReq",new(){["EventId"]=shopId,["ExchangeId"]=good.Id,["Cnt"]=good.Limit+1}),exchangeApi)==8,"shop-limit-8");
            Check(Code(W(1,"ApiPlayerEventExchangeReq",new(){["EventId"]=shopId,["ExchangeId"]=good.Id,["Cnt"]=1}),exchangeApi) is 110 or 1,"shop-character-1-pays-or-110");

            // ---- G12: Lost Temple -> king, titles, kingdom buff, king skill, gifts, history (kingdom of character 2)
            var home2=WorldRealms.Home(db,null,2);
            if(WorldRealms.Home(db,null,1)!=home2)
            {
                // Component fixture: both characters in the same home kingdom (character 1 may have migrated in section C).
                using var tx=db.BeginTransaction();WorldRealms.SetHome(db,tx,1,home2,"component-fixture-same-kingdom");tx.Commit();
            }
            var temple=temples.Single(t=>store.TempleKingdomOfSlot(t.Slot)==home2);
            using(var tx=db.BeginTransaction()){store.Captured(db,tx,temple.CharId,allianceA,[2],-9101,Ms());tx.Commit();}
            Check(store.King(home2) is {Character:2} && store.TitleOf(2)==LocalEndgameStore.TitleKing,"temple-capture-makes-alliance-leader-king");
            Check(store.DecorateCastleTitle(2,new Dictionary<string,object?>())["Titles"] is int[] kt && kt.SequenceEqual(new[]{1}) &&
                  !store.DecorateCastleTitle(1,new Dictionary<string,object?>()).ContainsKey("Titles"),"castle-titles-king-only-no-zero");
            var titleState1=new LocalEndgameWire.TickState();wire.Tick(Acc(1),1,titleState1);
            var list=W(2,"ApiTempleTitleReq",new()).Single(x=>x.Name=="ApiTempleTitleAck");
            Check(A(list.Fields["Titles"]).Any(t=>N(M(t)["Title"])==1 && N(M(M(t)["Player"])["PlayerId"])==1_000_002),"553-king-in-title-list");
            var info=W(2,"ApiTempleDetailInfoReq",new()).Single(x=>x.Name=="ApiTempleDetailInfoAck");
            Check(N(M(info.Fields["Alliance"])["Id"])==allianceA && info.Fields.ContainsKey("NextOpenBuffTime") && info.Fields.ContainsKey("LastBuffOpenTime"),"545-temple-detail-with-king-alliance");
            Check(W(1,"ApiTempleSimpleInfoReq",new(){["ServerId"]=home2}).Single(x=>x.Name=="ApiTempleSimpleInfoAck").Fields["PlayerName"] as string==store.Brief(2).Name,"555-king-name");
            var setApi=protocol.ApiId("ApiTempleSetTitleReq");
            Check(Code(W(2,"ApiTempleSetTitleReq",new(){["PlayerId"]=1_000_001L,["Title"]=6,["ServerId"]=home2}),setApi)==1 && store.TitleOf(1)==6,"550-king-appoints-duke");
            using(var bdb=store.Open())
                Check(store.BuffEntries(bdb,null,1).Where(e=>e.Source=="temple_title").Select(e=>(e.BuffType,e.Value)).OrderBy(x=>x.BuffType).SequenceEqual(new[]{(2200,0.1),(4000,0.05)}),"duke-title-buffs-for-holder");
            var pushed=Decode(protocol,wire.Tick(Acc(1),1,titleState1));
            Check(pushed.Any(x=>x.Name=="ApiTempleTitleUpdateNtf" && N(x.Fields["Title"])==6) && pushed.Any(x=>x.Name=="ApiBuffNtf" && (string)x.Fields["Key"]! =="temple_title"),"tick-pushes-title-update-and-buffs");
            var cd=W(2,"ApiTempleSetTitleReq",new(){["PlayerId"]=1_000_001L,["Title"]=7,["ServerId"]=home2}).Single(x=>x.Name=="ApiCommAck");
            Check(titles.TitleCooldownSeconds==0 || N(cd.Fields["Code"])==LocalEndgameStore.TempleTitleUseCD && N(cd.Fields["Int1"])>0,"title-cooldown-4007-int1");
            time.Now=time.Now.AddSeconds(titles.TitleCooldownSeconds+1);
            Check(Code(W(2,"ApiTempleSetTitleReq",new(){["PlayerId"]=1_000_001L,["Title"]=7,["ServerId"]=home2}),setApi)==1 && store.TitleOf(1)==7,"title-changed-after-cooldown");
            Check(Code(W(1,"ApiTempleSetTitleReq",new(){["PlayerId"]=1_000_002L,["Title"]=9,["ServerId"]=home2}),setApi)==LocalEndgameStore.TempleNoPermission,"rank-1-title-cannot-appoint-4001");
            time.Now=time.Now.AddSeconds(titles.TitleCooldownSeconds+1);
            Check(Code(W(2,"ApiTempleCancelTitleReq",new(){["PlayerId"]=1_000_001L,["ServerId"]=home2}),protocol.ApiId("ApiTempleCancelTitleReq"))==1 && store.TitleOf(1)==0,"551-king-cancels-title");
            Sql("UPDATE resources SET amount=amount+20000 WHERE character_id=2 AND kind='gems'",[]);
            var buffApi=protocol.ApiId("ApiTempleOpenBuffReq");
            Check(Code(W(2,"ApiTempleOpenBuffReq",new(){["Id"]=4,["ServerId"]=home2}),buffApi)==1 && store.KingdomBuff(home2).LastBuff==4,"541-kingdom-buff-opened");
            using(var bdb=store.Open())Check(store.BuffEntries(bdb,null,1).Any(e=>e is {Source:"temple",BuffType:1000}),"kingdom-buff-for-kingdom-members");
            Check(Code(W(2,"ApiTempleOpenBuffReq",new(){["Id"]=1,["ServerId"]=home2}),buffApi)==LocalEndgameStore.TempleOpenBuffCD,"kingdom-buff-cooldown-4004");
            Check(Code(W(1,"ApiTempleOpenBuffReq",new(){["Id"]=1,["ServerId"]=home2}),buffApi)==LocalEndgameStore.TempleMustKing,"kingdom-buff-king-only-4106");
            var skill=W(2,"ApiTempleUseSkillReq",new(){["Id"]=1,["ServerId"]=home2,["TargetId"]=0L});
            Check(Code(skill,protocol.ApiId("ApiTempleUseSkillReq"))==1 && skill.Any(x=>x.Name=="ApiTempleSkillInfoNtf") && store.SkillUses(home2).Single().SkillId==1,"576-king-skill-taxes");
            var gifts=W(2,"ApiTempleGetGiftReq",new()).Single(x=>x.Name=="ApiTempleGetGiftAck");
            Check(A(gifts.Fields["Gifts"]).Select(g=>N(M(g)["GiftId"])).SequenceEqual(new long[]{1,2,3,4}),"548-four-gift-levels");
            var giftApi=protocol.ApiId("ApiTempleAssignGiftReq");
            Check(Code(W(2,"ApiTempleAssignGiftReq",new(){["PlayerId"]=1_000_001L,["GiftId"]=1,["ServerId"]=home2}),giftApi)==1 &&
                  Sql("SELECT count(*) FROM local_mails WHERE character_id=1 AND template_id=67",[]) is >=1L,"543-gift-mail-67");
            Check(Code(W(2,"ApiTempleAssignGiftReq",new(){["PlayerId"]=1_000_001L,["GiftId"]=2,["ServerId"]=home2}),giftApi)==LocalEndgameStore.TemplePlayerAssignedGift,"gift-once-per-player-4003");
            Check(A(W(2,"ApiTempleGetGiftReq",new()).Single(x=>x.Name=="ApiTempleGetGiftAck").Fields["Historys"]).Length==1,"gift-history");
            Check(A(W(2,"ApiTempleHistoryReq",new()).Single(x=>x.Name=="ApiTempleHistoryAck").Fields["List"]).Select(h=>N(M(h)["King"])).SequenceEqual(new long[]{1_000_002}),"546-king-history");
            Check(W(2,"ApiKingdomTitleAppointmentInfoReq",new()).Any(x=>x.Name=="ApiKingdomTitleAppointmentInfoNtf"),"2210-appointment-info-push");
            // The temple taken by alliance B: its leader (character 1) is king, the old reign's titles end.
            time.Now=time.Now.AddSeconds(titles.TitleCooldownSeconds+1);
            Check(Code(W(2,"ApiTempleSetTitleReq",new(){["PlayerId"]=1_000_001L,["Title"]=5,["ServerId"]=home2}),setApi)==1,"title-before-reign-change");
            using(var tx=db.BeginTransaction()){store.Captured(db,tx,temple.CharId,allianceB,[1],-9102,Ms());tx.Commit();}
            Check(store.King(home2) is {Character:1} && store.TitleOf(1)==LocalEndgameStore.TitleKing && store.TitleOf(2)==0 &&
                  Sql("SELECT count(*) FROM local_kingdom_titles WHERE kingdom=$1",[home2]) is 0L && store.KingHistories(home2).Count==2,"reign-change-new-king-titles-reset");

            // ---- G15: LLM info, KvK rank info
            Check(W(2,"ApiLLMInfoReq",new()).Single(x=>x.Name=="ApiLLMInfoAck").Fields is var llm && N(llm["Stage"])==0,"3328-llm-info-stage-0");
            Check(W(2,"ApiKvkRankInfoReq",new()).Single(x=>x.Name=="ApiKvkRankInfoAck").Fields is var ri && N(ri["LostLandLevel"])==1 && N(ri["LLScoreMax"])>0,"8990-rank-info-level-1");

            // ---- G16: territory of held Lost Kingdom strongholds (viewer in the Lost Kingdom only)
            var view=WorldRect.Around(core.CenterX,core.CenterY,2400);
            Check(store.TerritoryFrames(2,view) is { } terr && terr.Length>=1 && store.TerritoryFrames(2,view)!.Cast<Dictionary<string,object?>>().All(t=>N(t["AllianceId"])>0 && A(t["List"]).Length>0),
                "territory-frames-of-held-strongholds");
            Check(Decode(protocol,protocol.Frame("ApiTerritoryUpdateNtf",new Dictionary<string,object?>{["AsTerritorys"]=store.TerritoryFrames(2,view)})).Count==1,"territory-frames-encode");

            // ---- G14: settlement (anchor schedule, season closed), reward mails, review
            var anchorSettings=settings with{Kvk=settings.Kvk with{Schedule="anchor",AnchorUnixSeconds=(Ms()-3*3_600_000)/1000,PrepareHours=0,RepeatHours=0}};
            using var closed=new LocalEndgameStore(connection,anchorSettings,Table,(a,c)=>power.Read(a,c).Total,cities,worldConfig.Placement)
                {Time=time,SeasonCore=core with{TestOpenMinutes=60},Titles=titles,Mail=mail,Rewards=rewards,SendGarrisonsHome=id=>service.SendStrongholdGarrisonHome(id)};
            var cs=closed.Season(Ms())!;
            Check(cs.State==4 && cs.Season==season.Season,"anchor-season-closed-same-number");
            var settled=closed.SettleDue(Ms());
            Check(settled.Count==1 && settled[0].Rewards>0,"settlement-books-rewards "+(settled.Count>0?settled[0].Rewards+"/"+settled[0].Mails:"none"));
            Check(closed.SettleDue(Ms()).Count==0 && closed.Settled(season.Season),"settlement-once");
            Check(Sql("SELECT count(*) FROM local_kvk_rewards WHERE season=$1 AND character_id=2 AND kind='personal'",[season.Season]) is 1L &&
                  Sql("SELECT count(*) FROM local_mails WHERE character_id=2 AND mail_type='Event' AND box='SystemBox' AND dedupe_key=$1",["kvk-season:"+season.Season+":personal"]) is 1L,"personal-reward-mail");
            // Clienttest kvk-rest: the season-end mails render through netMailAdjustEventMail (MailHandler proto 59):
            // GetText(Title.Key, unpack(Title.List)) etc. Title {p1} = season, SubTitle {p1} = rank, Body {p1} = rank, {p4} = season.
            foreach(var (kind,n) in new[]{("personal",1),("alliance",2),("kingdom",3)})
            {
                if(Sql("SELECT convert_from(body,'UTF8') FROM local_mails WHERE character_id=2 AND dedupe_key=$1",["kvk-season:"+season.Season+":"+kind]) is not string raw)continue;
                var rank=Convert.ToInt64(Sql("SELECT rank FROM local_kvk_rewards WHERE season=$1 AND character_id=2 AND kind=$2",[season.Season,kind]));
                using var body=JsonDocument.Parse(raw);var b=body.RootElement;
                string L(string part,int i)=>b.GetProperty(part).GetProperty("List")[i].GetString()!;
                Check(b.GetProperty("Title").GetProperty("Key").GetString()=="LC_MAIL_KINGDOMWAR_RANK_TITLE" && L("Title",0)==season.Season.ToString() &&
                      b.GetProperty("SubTitle").GetProperty("Key").GetString()=="LC_MAIL_KINGDOMWAR_RANK_SUBTITLE"+n && L("SubTitle",0)==rank.ToString() &&
                      b.GetProperty("Body").GetProperty("Key").GetString()=="LC_MAIL_KINGDOMWAR_RANK_D"+n && L("Body",0)==rank.ToString() && L("Body",3)==season.Season.ToString() &&
                      JsonDocument.Parse(b.GetProperty("Kvs").GetString()!).RootElement.ValueKind==JsonValueKind.Object,
                      $"season-end-mail-{kind}-params-season-{season.Season}-rank-{rank}");
            }
            Check(Sql("SELECT count(*) FROM local_kvk_strongholds WHERE realm=$1 AND owner_alliance<>0",[settings.Kvk.LostKingdomId]) is 0L,"lost-kingdom-strongholds-reset");
            var cwire=new LocalEndgameWire(protocol,closed);
            var review=Decode(protocol,cwire.Handle(Req(protocol,"ApiKvkLookBackSeasonListReq",new(){["DisableCache"]=false}),Acc(2),2).Bytes).Single();
            var infos=A(review.Fields["Infos"]);
            Check(infos.Length==1 && N(M(infos[0])["OpenTime"])==cs.OpenMs,"3370-review-list");
            var detailAck=Decode(protocol,cwire.Handle(Req(protocol,"ApiKvkLookBackSeasonDetailReq",new(){["Info"]=new Dictionary<string,object?>{["Season"]=1,["OpenTime"]=cs.OpenMs,["CloseTime"]=cs.CloseMs}}),Acc(2),2).Bytes).Single();
            Check(N(detailAck.Fields["Code"])==1 && N(M(detailAck.Fields["Data"])["Total"])>=1 && N(M(detailAck.Fields["Data"])["KillRank"])>=1,"3372-review-detail");
            closed.DeliverCoins(2);
            using(var tx=db.BeginTransaction()){speedups.Inventory.Verify(db,tx,Acc(2),2);speedups.Inventory.Verify(db,tx,Acc(1),1);tx.Rollback();}
            Check(true,"inventory-verifies-after-season");
        }
        finally
        {
            LocalMarchService.Strongholds=null;LocalMarchService.StrongholdCarrier=null;LocalMarchService.ZoneDenial=null;LocalMarchService.Current=oldCurrent;
        }
    }
}
