using System.Text.Json;
using Npgsql;
using Rok.Persistence;
using Rok.PowerV131;

// local-kvk-combat-v1 component checks: stronghold garrison from the original tables, single-member alliance rally on an
// altar of the Lost Kingdom, capture by the alliance (owner, protection, map payload), rally refusal for the owner,
// honour points and stronghold buffs.
public static partial class LocalEndgameComponentChecks
{
    private static void KvkCombat(string connection,string configPath,LocalEndgameSettings settings,Func<string,Dictionary<string,JsonElement>[]> Table,
        RecoveredNativeRules recovered,NativeBuildingSpeedups speedups,NativePowerStore power,Rok.Persistence.NativeHeroDocumentCodec heroCodec,VersionedProtocolAdapter protocol,
        WorldMapService world,WorldMapConfig worldConfig,Rok.CityUpgradeV286.CityUpgradeStore cities,NpgsqlConnection db,Func<string,object[],object?> Sql)
    {
        var pvpSettings=LocalPvpSettings.Load(configPath)??throw new InvalidDataException("pvp must be enabled");
        var combatSettings=LocalCombatSettings.Load(configPath)??throw new InvalidDataException("combat must be enabled");
        var marchSettings=LocalMarchSettings.Load(configPath)??throw new InvalidDataException("marches must be enabled");
        var time=new ManualTime();
        var commanderRules=new LocalCommanderRules(recovered.Input,LocalGameRules.Current?.Commanders??throw new InvalidDataException("commanders section required"));
        LocalCommanderStore.InitializeSchema(connection);
        using var commanders=new LocalCommanderStore(connection,commanderRules,speedups,heroCodec,power);
        var hospitalSettings=LocalGameRules.Current.Hospital??throw new InvalidDataException("hospital section required");
        using var hospital=new LocalHospitalStore(connection,new LocalHospitalRules(recovered.Input,hospitalSettings),speedups,power.ObserveLocalTroops,time);
        var mailRules=LocalMailRules.Load(configPath)??throw new InvalidDataException("mail section required");
        using var mail=new LocalMailStore(connection,mailRules,LocalMailCatalogue.Load(Environment.GetEnvironmentVariable("ROK_CONSTRUCTION_CATALOG")!),protocol.Encode,speedups.Inventory);
        var marchRules=LocalMarchRules.FromTables(Table,marchSettings);
        var combat=LocalCombatRules.FromTables(Table,combatSettings);
        using var rewards=new LocalRewardGranter(connection,combat.Items.Contains,speedups.Inventory,time);
        using var store=new LocalEndgameStore(connection,settings,Table,(a,c)=>power.Read(a,c).Total,cities,worldConfig.Placement){Time=time,SeasonCore=null,Titles=null}; // local-kvk(-combat)-v1 checks: season core/titles off
        store.Initialize();
        LocalMarchService.Strongholds=store;
        try
        {
            // Character 2 enters the Lost Kingdom and founds a one-member alliance (explicit test balance: gems, troops).
            if(!store.InKvk(2))Check(store.EnterKvk(2,2,settings.Kvk.LostKingdomId)==1,"combat-character-2-enters-lost-kingdom");
            var allianceSettings=LocalGameRules.Current.Alliance??throw new InvalidDataException("alliance section required");
            using var alliances=new LocalAllianceStore(connection,LocalAllianceRules.FromTables(n=>Table(n),allianceSettings),time);
            Sql("DELETE FROM local_alliance_members WHERE character_id IN (1,2)",[]);
            Sql("UPDATE resources SET amount=amount+10000 WHERE character_id=2 AND kind='gems'",[]);
            var tag=new string(Enumerable.Range(0,3).Select(i=>(char)('K'+(int)(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()/(long)Math.Pow(13,i)%13))).ToArray());
            var allianceId=alliances.Create(2,2,"KvK "+tag,"K"+tag,"1",1,"",true,1,0).AllianceId;
            Check(allianceId>0,"combat-alliance-created");
            var quick=LocalPvpRules.FromTables(Table,pvpSettings with{MaxTicks=600,RequireCastleBuilding=false,CapacityWithoutCastle=25000},combat);
            using var service=new LocalMarchService(connection,marchRules,world,protocol,mail,time,new Random(23));
            service.Initialize();service.EnableCombat(combat,rewards,hospital,commanders,mail);service.EnablePvp(quick,mail);
            // Garrison from the tables: every stronghold is a fort row (origin stronghold:<slot>) with BarbarianID troops x BarbarianNum.
            var forts=Convert.ToInt64(Sql("SELECT count(*) FROM local_pvp_forts WHERE origin LIKE 'stronghold:%' AND removed_ms IS NULL",[]));
            Check(forts==settings.Kvk.Strongholds.Length,"stronghold-fort-rows "+forts);
            var altarSlot=Array.FindIndex(settings.Kvk.Strongholds,s=>s.Type==4);
            var altar=store.StrongholdStates().Single(s=>s.Slot==altarSlot);
            var row=Table("stronghold_Stronghold").Single(r=>r["Schema"].GetInt32()==settings.Kvk.Schema && r["ID"].GetInt32()==4);
            var (garrisonBarbarian,garrisonCount)=store.Garrison(row); // tables, or the explicit test balance of --variant kvk
            var garrisonRow=LocalPvpRules.BuildFortRow(Table,combat,garrisonBarbarian)!;
            var expected=garrisonRow.Units.Sum(u=>u.Count)*(long)garrisonCount;
            Check(settings.Kvk.TestStrongholdGarrison is not null || garrisonBarbarian==row["BarbarianID"].GetInt32() && garrisonCount==row["BarbarianNum"].GetInt32(),
                "holy-site-garrison-tables-unless-test-balance");
            var fort=service.GetFort(altar.CharId)!;
            Check(store.StrongholdStates().All(s=>service.SuppressesFightFrame(s.CharId)),"no-squarefightntf-for-strongholds (WorldMgr 5321)");
            Check(fort.MaxUnits.Values.Sum()==expected && expected>0,"altar-garrison "+expected+" (barbarian "+garrisonBarbarian+" x "+garrisonCount+")");
            Check(world.Registry.Get(altar.CharId)!.PayloadJson.Contains("\"Fortresses\""),"stronghold-keeps-mapfortress-payload");
            // Explicit test fixture: a small garrison so one march can win quickly.
            Sql("UPDATE local_pvp_forts SET units=$2::jsonb WHERE id=$1",[altar.CharId,JsonSerializer.Serialize(fort.MaxUnits.ToDictionary(p=>p.Key.ToString(),p=>Math.Min(p.Value,20L)))]);
            Sql("UPDATE armies SET unit_count=greatest(unit_count,3000) WHERE character_id=2 AND unit_id=1",[]);
            Sql("UPDATE local_combat_players SET ap=1500 WHERE character_id=2",[]);
            var pvpWire=new LocalPvpWire(service);
            List<Decoded> created=[];
            foreach(var count in new long[]{2000,1500,1000,500})
            {
                created=Decode(protocol,pvpWire.Handle(Req(protocol,"ApiCreateRallyReq",new()
                {
                    ["Heros"]=new object[]{new Dictionary<string,object?>{["HeroId"]=14,["Label"]=1,["Level"]=1}},
                    ["Units"]=new object[]{new Dictionary<string,object?>{["UnitId"]=1,["Count"]=count}},["TargetId"]=altar.CharId,["PrepareTime"]=300000L
                }),2,2).Bytes);
                if(Code(created,1100)==1)break;
            }
            Check(Code(created,1100)==1,"rally-on-altar-1100-ok");
            var captain=service.Active(2).Single(m=>m.RallyId>0);var rally=service.Rally(captain.RallyId)!;
            long Ms()=>time.Now.ToUnixTimeMilliseconds();void Set(long ms){if(ms>Ms())time.Now=DateTimeOffset.FromUnixTimeMilliseconds(ms);}
            Set(rally.PrepareEndMs);service.Advance();
            Set(service.Get(captain.Id)!.LegEndMs);service.Advance();
            // Fan-out encoding during the fight (client test kvkcombat-003: InvalidDataException in the world pump).
            string? EncodeObject(long id)
            {
                if(world.Registry.Get(id) is not { } o)return null;
                try
                {
                    using var d=JsonDocument.Parse(o.PayloadJson);
                    if(!d.RootElement.TryGetProperty("wire",out var w))return null;
                    var (api,field)=w.GetString() switch{"Squares"=>("ApiSquareUpdateNtf","Square"),"Passes"=>("ApiPassUpdateNtf","Pass"),"Fortresses"=>("ApiFortressUpdateNtf","Fortress"),_=>("","")};
                    if(api=="")return null;
                    var fields=(Dictionary<string,object?>)WorldMapService.ProtocolValue(d.RootElement.GetProperty("fields"))!;
                    protocol.Frame(api,new Dictionary<string,object?>{[field]=fields,["Tick"]=0});return null;
                }
                catch(Exception e) when(e is InvalidDataException or KeyNotFoundException or InvalidCastException or ArgumentException){return id+": "+e.Message;}
            }
            var fightErrors=new List<string>();
            for(var i=0;i<700 && service.PvpBattlesOf(captain.Id).SingleOrDefault()?.State=="fighting";i++)
            {
                foreach(var id in new[]{captain.Id,altar.CharId})if(EncodeObject(id) is { } err)fightErrors.Add(err);
                Set(Ms()+combatSettings.TickMs*5);service.Advance();
            }
            foreach(var id in new[]{captain.Id,altar.CharId})if(EncodeObject(id) is { } err)fightErrors.Add("after "+err);
            Check(fightErrors.Count==0,"rally-and-stronghold-objects-encode-during-fight "+string.Join(" ; ",fightErrors.Distinct().Take(4)));
            var battle=service.PvpBattlesOf(captain.Id).Single();
            Check(battle.Kind=="fort" && battle.State=="won","altar-battle-won "+battle.State);
            var owned=store.StrongholdStates().Single(s=>s.Slot==altarSlot);
            Check(owned.Owner==allianceId && owned.OccupiedMs>0 && owned.ProtectUntilMs>Ms(),"altar-owned-by-alliance-and-protected");
            Check(service.GetFort(altar.CharId) is { State:"alive" } f2 && f2.Units.Values.Sum()==0 && world.Registry.Get(altar.CharId) is not null,"stronghold-stays-on-map-without-garrison");
            using(var doc=JsonDocument.Parse(world.Registry.Get(altar.CharId)!.PayloadJson))
            {
                var fields=doc.RootElement.GetProperty("fields");
                Check(doc.RootElement.GetProperty("wire").GetString()=="Fortresses" && fields.GetProperty("Char").GetProperty("AllianceId").GetInt64()==allianceId &&
                      fields.GetProperty("Status").GetInt32()==2 && fields.GetProperty("StatusEndTime").GetInt64()==owned.ProtectUntilMs &&
                      fields.GetProperty("Captain").TryGetProperty("SkillSystem",out _),"payload-owner-protection-skillsystem");
            }
            // Fan-out encoding (client test kvkcombat-003: "World fan-out pass failed: InvalidDataException"): every stronghold
            // payload (open, fighting, owned+protected) must encode as 1025 PassUpdateNtf / 1026 FortressUpdateNtf.
            string? Encode(string json)
            {
                try
                {
                    using var d=JsonDocument.Parse(json);var w=d.RootElement.GetProperty("wire").GetString();
                    var fields=(Dictionary<string,object?>)WorldMapService.ProtocolValue(d.RootElement.GetProperty("fields"))!;
                    protocol.Frame(w=="Passes"?"ApiPassUpdateNtf":"ApiFortressUpdateNtf",new Dictionary<string,object?>{[w=="Passes"?"Pass":"Fortress"]=fields,["Tick"]=0});
                    return null;
                }
                catch(Exception e) when(e is InvalidDataException or KeyNotFoundException or InvalidCastException or ArgumentException){return e.Message;}
            }
            using(var tx=db.BeginTransaction())
            {
                var errors=store.StrongholdStates().SelectMany(s=>new[]{"alive","fighting"}.Select(st=>(s.CharId,st,Encode(store.Payload(db,tx,s.CharId,st,Ms())))))
                    .Where(x=>x.Item3 is not null).Select(x=>x.CharId+"/"+x.st+": "+x.Item3).ToArray();
                Check(errors.Length==0,"stronghold-update-frames-encode "+string.Join(" ; ",errors));
                tx.Rollback();
            }
            using(var tx=db.BeginTransaction())
            {
                Check(store.RallyDenial(db,tx,altar.CharId,allianceId,Ms())==289 && store.RallyDenial(db,tx,altar.CharId,allianceId+999,Ms())==5027,"rally-denied-own-alliance-289-protected-5027");
                var buffs=store.BuffEntries(db,tx,2).ToArray();
                Check(buffs.Any(b=>b.BuffType==row["BuffType1"].GetInt32() && Math.Abs(b.Value-row["BuffValue1"].GetDouble())<1e-9),"altar-buff-for-owner-members "+row["BuffType1"]+"="+row["BuffValue1"]);
                Check(!store.BuffEntries(db,tx,1).Any(),"no-buff-for-non-members");
                tx.Rollback();
            }
            Check(store.Honor(2)==Math.Max(1,row["Level"].GetInt32())*settings.Kvk.HonorPerLevel && store.HonorRanking().First().Character==2,"honour-for-rally-participants "+store.Honor(2));
            service.SettlePvpFollowUps();
            // Client views: 1159 owner/status, 1131 alliance territory list, 1198 CharId, honour roll event + 220 board.
            var wire=new LocalEndgameWire(protocol,store);
            List<Decoded> W(string api,Dictionary<string,object?> f)=>Decode(protocol,wire.Handle(Req(protocol,api,f),2,2).Bytes);
            var sl=W("ApiWorldStrongholdListReq",new()).Single(x=>x.Name=="ApiWorldStrongholdListAck");
            var altarEntry=((System.Collections.IEnumerable)sl.Fields["List"]!).Cast<Dictionary<string,object?>>().Single(e=>N(e["CharId"])==altar.CharId);
            Check(N(altarEntry["AllianceId"])==allianceId && N(altarEntry["Status"])==2 && N(altarEntry["StatusEndTime"])==owned.ProtectUntilMs,"1159-owner-and-protection");
            Check(W("ApiStrongholdListReq",new()) is [{Name:"ApiStrongholdListAck"} own] && ((System.Collections.IEnumerable)own.Fields["List"]!).Cast<Dictionary<string,object?>>().Single() is { } held &&
                  N(held["CharId"])==altar.CharId && N(held["AllianceId"])==allianceId,"1131-alliance-holds-altar");
            Check(W("ApiStrongholdDetailReq",new(){["CharId"]=altar.CharId}) is [{Name:"ApiStrongholdDetailAck"} det] && N(det.Fields["CharId"])==altar.CharId,"1198-charid-matches");
            // UIObjectAllianceFlagConstructMainPage L542 -> _BuildMapCaptain -> _BuildSkillSystem (WorldMapHandler L2362).
            Check(store.StrongholdStates().All(s=>W("ApiStrongholdDetailReq",new(){["CharId"]=s.CharId}) is [{Name:"ApiStrongholdDetailAck"} d] &&
                d.Fields["Captain"] is Dictionary<string,object?> cap && cap.ContainsKey("SkillSystem")),"1198-captain-skillsystem-every-stronghold");
            Check(W("ApiKvkRankInfoReq",new()) is [{Name:"ApiKvkRankInfoAck"}],"8990-typed-8991");
            var honorEvent=wire.HonorEvent(2);
            Check(honorEvent is not null && (string)honorEvent["UIType"]! =="PersonalAchievement" && N(honorEvent["TargetServerId"])==settings.Kvk.LostKingdomId,"honour-roll-event-on-lost-land");
            var key=(string)((Dictionary<string,object?>)honorEvent!["RankPlayer"]!)["RankKey"]!;
            var rankReq=Req(protocol,"ApiRankRangeReq",new(){["RankName"]=key,["From"]=0L,["To"]=100L});
            Check(wire.HandlesHonorRank(rankReq) && !new[]{"as","ks","legion","side","server:"}.Any(s=>key.Contains(s,StringComparison.OrdinalIgnoreCase)),"honour-key-claimed-and-safe "+key);
            var board=Decode(protocol,wire.Handle(rankReq,2,2).Bytes).Single(x=>x.Name=="ApiRankListAck");
            var first=((System.Collections.IEnumerable)board.Fields["List"]!).Cast<Dictionary<string,object?>>().First();
            Check(N(first["Id"])==LocalRankingStore.PlayerId(2) && N(first["Score"])==store.Honor(2) && N(first["Rank"])==1,"220-honour-board-character-2-first");
            // Coordinate search (UIObjectPopupSearchPos -> GetLostLandIdByOrder): 3304 entry carries Order 11001.
            Check(Decode(protocol,wire.LostLandList(2)).Single().Fields["List"] is System.Collections.IEnumerable ll &&
                  ll.Cast<Dictionary<string,object?>>().Single() is { } lle && N(lle["Order"])==LocalEndgameWire.LostLandOrder,"3304-order-for-coordinate-search");
            // Crusader achievements (local-kvk-3): five honour goals, progress in PlayerEvent, claim marks the task.
            var tasks=((System.Collections.IEnumerable)honorEvent["Tasks"]!).Cast<Dictionary<string,object?>>().ToArray();
            Check(tasks.Length==LocalEndgameStore.HonorTaskGoals.Length && tasks.All(t=>((string)t["GetRewardConds"]!).StartsWith("c:glory,",StringComparison.Ordinal)),"crusader-tasks-glory-goals");
            Check(Decode(protocol,wire.HonorLogin(2)) is [{Name:"ApiEventListUpdateNtf"},{Name:"ApiPlayerEventNtf"} pe] &&
                  ((System.Collections.IEnumerable)pe.Fields["Events"]!).Cast<Dictionary<string,object?>>().Single() is { } ps && N(ps["GetRewardCondsValue"])==store.Honor(2),
                  "honour-login-event-and-progress-encode");
            var claimOk=Decode(protocol,wire.Handle(Req(protocol,"ApiPlayerEventLootGetReq",new(){["EventId"]=(string)honorEvent["ID"]!,["TaskId"]=1,["LootType"]=1}),2,2).Bytes);
            var claimLow=Decode(protocol,wire.Handle(Req(protocol,"ApiPlayerEventLootGetReq",new(){["EventId"]=(string)honorEvent["ID"]!,["TaskId"]=5,["LootType"]=1}),2,2).Bytes);
            var lootApi=protocol.ApiId("ApiPlayerEventLootGetReq");
            Check(Code(claimOk,lootApi)==1 && Code(claimLow,lootApi)==8 &&
                  ((System.Collections.IEnumerable)wire.HonorPlayer(2)!["Tasks"]!).Cast<Dictionary<string,object?>>().First()["TaskStatus"] is -2L,"crusader-claim-task-1-claimed-task-5-refused");
            // Barbarian kills in the Lost Kingdom: honor_honor Type 2 (HonorID 100+level, Solo).
            var barHonor=store.BarbarianHonor(1);var before2=store.Honor(2);
            using(var tx=db.BeginTransaction()){store.OnBarbarianWon(db,tx,2,1,-777,Ms());store.OnBarbarianWon(db,tx,1,1,-778,Ms());tx.Commit();}
            Check(barHonor>0 && store.Honor(2)==before2+barHonor && store.Honor(1)==0,"barbarian-kill-honour-only-in-lost-kingdom "+barHonor);
            // Single attack (1012 Offensive) on an unowned pass: Status 1 on the map, one-member rally that leaves at once.
            for(var i=0;i<200 && service.Active(2).Any();i++){Set(Ms()+60_000);service.Advance();}
            var passSlot=Array.FindIndex(settings.Kvk.Strongholds,s=>s.Type==10);
            var pass=store.StrongholdStates().Single(s=>s.Slot==passSlot);
            using(var doc=JsonDocument.Parse(world.Registry.Get(pass.CharId)!.PayloadJson))
                Check(doc.RootElement.GetProperty("fields").GetProperty("Status").GetInt32()==1,"unowned-stronghold-status-1-attackable");
            Sql("UPDATE local_pvp_forts SET units=(SELECT jsonb_object_agg(k,least(v::bigint,20)) FROM jsonb_each_text(max_units) AS e(k,v)) WHERE id=$1",[pass.CharId]);
            var marchWire=new LocalMarchWire(service);List<Decoded> sent=[];
            foreach(var count in new long[]{1000,500,200,100,50})
            {
                sent=Decode(protocol,marchWire.Handle(Req(protocol,"ApiDispatchTroopReq",new()
                {
                    ["Heros"]=new object[]{new Dictionary<string,object?>{["HeroId"]=14,["Label"]=1,["Level"]=1}},
                    ["Units"]=new object[]{new Dictionary<string,object?>{["UnitId"]=1,["Count"]=count}},["TargetId"]=pass.CharId,["Offensive"]=true
                }),2,2,0).Bytes!);
                if(sent.Any(x=>x.Name=="ApiDispatchTroopAck" && N(x.Fields["Code"])==1))break;
            }
            Check(sent.SingleOrDefault(x=>x.Name=="ApiDispatchTroopAck") is { } da && N(da.Fields["Code"])==1,"1012-single-attack-on-pass-accepted "+string.Join(",",sent.Select(x=>x.Name+(x.Fields.TryGetValue("Code",out var sc)?":"+N(sc):""))));
            var single=service.Active(2).Single(m=>m.RallyId>0);
            Check(single.State=="moving" && single.TargetId==pass.CharId,"single-attack-marches-at-once");
            Set(single.LegEndMs);service.Advance();
            for(var i=0;i<700 && service.PvpBattlesOf(single.Id).SingleOrDefault()?.State=="fighting";i++){Set(Ms()+combatSettings.TickMs*5);service.Advance();}
            Check(service.PvpBattlesOf(single.Id).Single().State=="won" && store.StrongholdStates().Single(s=>s.Slot==passSlot).Owner==allianceId,"pass-captured-by-single-attack");
            Check(EncodeObject(pass.CharId) is null && EncodeObject(single.Id) is null,"owned-pass-update-frame-encodes "+EncodeObject(pass.CharId)+EncodeObject(single.Id));
            service.SettlePvpFollowUps();
        }
        finally{LocalMarchService.Strongholds=null;}
    }
}
