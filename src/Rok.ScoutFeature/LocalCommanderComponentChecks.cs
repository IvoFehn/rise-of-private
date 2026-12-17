using System.Text.Json;
using System.Text.Json.Nodes;
using Npgsql;
using Rok.Inventory;
using Rok.Persistence;
using Rok.PowerV131;
using Rok.Progression;
using Rok.ProtocolInputs;

// Component checks for own rules local-commanders-v1 and (commanders.v2) local-commanders-v2 against a disposable clone.
// They use the real PostgreSQL inventory continuation, retained hero state,
// power store and original protocol codec; no client or socket is involved.
public static class LocalCommanderComponentChecks
{
    private sealed record Setup(LocalCommanderStore Store,LocalCommanderRules Rules,NativeBuildingSpeedups Speedups,NativeHeroXpTransactionStore Progression,
        NativePowerStore Power,VersionedProtocolAdapter Protocol,string Connection,Queue<long> Random,Func<long> Clock,NativeHeroDocumentCodec Codec);
    private static long _now=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    private static Setup Create(VerifiedNativeProtocolInput input,RecoveredNativeRules recovered,string featureRules,bool commanders=true)
    {
        var connection=Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION")!;
        // Same opt-in military lineage as the native host (ROK_ORDINARY_MILITARY_UPGRADE_RULES).
        if(Environment.GetEnvironmentVariable("ROK_ORDINARY_MILITARY_UPGRADE_RULES") is { } military)recovered=new RecoveredNativeRules(recovered.Input,File.ReadAllBytes(military));
        var root=Environment.GetEnvironmentVariable("ROK_LANDING_ROOT")!;var test=Environment.GetEnvironmentVariable("ROK_RETAINED_TEST_ROOT")!;
        var settings=LocalGameRules.Current?.Commanders??throw new InvalidDataException("ROK_LOCAL_GAME_RULES with commanders required");
        var itemCatalog=Path.Combine(root,"data/native-hero-experience-catalog-20260927/tables.json");
        var heroCatalog=Path.Combine(root,"data/native-power-catalog-20260927/tables.json");
        var retained=VerifiedRestoredDocuments.Load(Path.Combine(test,"features/scout-exploration/20261002T094651681779Z-source/after-sql.json"));
        var items=NativeItemDocumentCodec.FromRecoveredSchema(input,itemCatalog,retained);
        var ddl=Environment.GetEnvironmentVariable("ROK_TRAINING_COUNT_DDL");var expression=Environment.GetEnvironmentVariable("ROK_TRAINING_COUNT_EXPRESSION");
        var countHistory=ddl is null || expression is null?null:VerifiedNativeTrainingCountHistoryAdmission.FromCoordinatorPins(ddl,expression);
        var speedups=NativeBuildingSpeedups.FromConfiguration(Environment.GetEnvironmentVariable("ROK_RECOVERY_RULE_EXTENSIONS"),items,retained,itemCatalog,recovered.CityUpgrades,recovered.Input,countHistory)
            ??throw new InvalidDataException("Configured inventory continuation required");
        var heroes=NativeHeroDocumentCodec.FromRecoveredSchema(input,heroCatalog,retained);
        var progression=new NativeHeroXpTransactionStore(connection,heroes,items,itemCatalog);
        progression.AdmitRetainedReadOnlyHistory(retained);progression.Initialize();progression.AdmitRetainedItemContinuation(speedups.Inventory);
        var rules=new LocalCommanderRules(recovered.Input,settings);
        LocalCommanderStore.InitializeSchema(connection);
        var technique=NativeTechniqueResearch.FromConfiguration(Environment.GetEnvironmentVariable("ROK_RECOVERY_RULE_EXTENSIONS"),recovered.Input);
        var power=NativePowerStore.FromRecoveredOriginalInputs(connection,heroCatalog,featureRules,recovered,technique);
        if(commanders)power.Commanders=rules;
        var random=new Queue<long>();
        var store=new LocalCommanderStore(connection,rules,speedups,heroes,power,max=>random.Count>0?Math.Min(random.Dequeue(),max-1):0,()=>_now);
        return new(store,rules,speedups,progression,power,new VersionedProtocolAdapter(input),connection,random,()=>_now,heroes);
    }

    // Explicit local test allocation for the coordinator's native test (no reward, CLI only).
    public static void PrepareNative(VerifiedNativeProtocolInput input,RecoveredNativeRules recovered,string featureRules)
    {
        using(var db=new NpgsqlConnection(Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION")!+";Pooling=false"))
        {
            db.Open();using var active=new NpgsqlCommand("SELECT count(*) FROM pg_stat_activity WHERE datname=current_database() AND pid<>pg_backend_pid()",db);
            if((long)active.ExecuteScalar()! !=0)throw new InvalidOperationException("Fixture requires an unused native test clone");
        }
        _now=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var s=Create(input,recovered,featureRules);
        var grant=new Dictionary<int,long>{[47]=20,[48]=20,[128]=50,[130]=30,[9988]=10,[9998]=20,[10140]=60,[10002]=40,[10003]=40,[10004]=40,[10005]=40,[10220]=10,[131]=3};
        var result=s.Store.GrantTestItems(1,1,"explicit-commander-test-items",grant);
        // local-commanders-v2: tavern/legend keys, legend marks and chest state (LocalLegendTavern.PrepareFixture).
        var v2=s.Rules.V2?LocalLegendTavern.PrepareFixture(s.Store,1,1,"explicit-commander-test"):[];
        Console.WriteLine(JsonSerializer.Serialize(new{fixturePrepared=true,earnedReward=false,nativeClientAccepted=false,character=1,
            items=grant.Select(g=>new{Id=g.Key,Cnt=g.Value}),result.ItemEventId,v2}));
    }

    public static void Run(VerifiedNativeProtocolInput input,RecoveredNativeRules recovered,string featureRules)
    {
        var checks=0;void Check(bool value,string why){if(!value)throw new InvalidDataException("CHECK FAILED: "+why);checks++;Console.WriteLine("ok "+checks+" "+why);}
        void Denied(Func<LocalCommanderResult> action,int code,string why)
        {
            try{action();throw new InvalidDataException("CHECK FAILED (not denied): "+why);}
            catch(LocalCommanderDeniedException e){Check(e.Code==code,why+" -> code "+e.Code);}
        }
        static bool Throws(Action action){try{action();return false;}catch(InvalidDataException){return true;}}
        // Fixed clock one hour into the next UTC day: no day rollover during the checks.
        _now=(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()/86_400_000+1)*86_400_000+3_600_000;
        var s=Create(input,recovered,featureRules);var store=s.Store;var rules=s.Rules;
        Check(rules.Pieces.TryGetValue(10090,out var minamoto) && minamoto.HeroId==9 && minamoto.FusionId==10091 && minamoto.FusionNum==10,"ZoneX us sculpture 10090 (Minamoto) admitted for BERUFEN");
        using var db=new NpgsqlConnection(s.Connection);db.Open();
        object? Sql(string sql,params object[] values){using var c=new NpgsqlCommand(sql,db);foreach(var v in values)c.Parameters.AddWithValue(v);return c.ExecuteScalar();}
        string Snapshot()=>(string)Sql("""
            SELECT jsonb_build_object('items',(SELECT jsonb_agg(to_jsonb(t) ORDER BY character_id,item_id) FROM native_item_state t),
              'ops',(SELECT jsonb_agg(to_jsonb(t) ORDER BY character_id,operation_key) FROM local_commander_ops t),
              'heroes',(SELECT jsonb_agg(to_jsonb(t) ORDER BY character_id,hero_id) FROM local_commander_heroes t),
              'native',(SELECT jsonb_agg(to_jsonb(t) ORDER BY character_id,hero_id) FROM native_hero_state t),
              'tavern',(SELECT jsonb_agg(to_jsonb(t) ORDER BY character_id,mode) FROM local_commander_tavern t),
              'gems',(SELECT jsonb_agg(to_jsonb(t) ORDER BY character_id,kind) FROM resources t),
              'power',(SELECT jsonb_agg(to_jsonb(t) ORDER BY character_id) FROM native_power_v105_state t))::text
            """)!;
        long Count(int id)=>Sql("SELECT item_count FROM native_item_state WHERE character_id=1 AND item_id=$1",id) as long? ??0;
        long Gems()=>(long)Sql("SELECT amount FROM resources WHERE character_id=1 AND kind='gems'")!;
        JsonObject Hero(int id)=>JsonNode.Parse((string)(Sql("SELECT message::text FROM local_commander_heroes WHERE character_id=1 AND hero_id=$1",id)??
            Sql("SELECT message::text FROM native_hero_state WHERE character_id=1 AND hero_id=$1",id)!))!.AsObject();
        Check((long)Sql("SELECT count(*) FROM local_commander_ops")! ==0,"Fresh clone has no commander history");

        // --- original tables ---
        Check(rules.Tavern(1).SilverFreeTimes==3 && rules.Tavern(1).GoldFreeCdSeconds==259200 && rules.Tavern(25).SilverFreeTimes==10,"buildingfunction_tavern levels");
        Check(rules.Cost(1).ItemId==47 && rules.Cost(2).ItemId==48 && rules.Cost(1).SoloGems==300 && rules.Cost(2).GroupGems==10000,"gacha_HeroGacha keys/prices");
        Check(rules.PoolEntries(1).Any(e=>e.ItemType==2 && e.ItemId==10341) && rules.PoolEntries(2).Count(e=>e.ItemType==2)>=19,"gacha_Group hero contents");
        Check(rules.NeedExperience(14,2)==100 && rules.LevelCap(1,2)==5 && rules.LevelCap(1,10)==10,"hero_HeroExp and town commander caps");
        var newHero=rules.NewHero(10341,_now);
        Check(LocalCommanderRules.Id(newHero)==34 && newHero["Skills"]!.AsArray().Count==1,"New star-1 hero has its one original skill");
        Check(store.HeroFields(newHero)["HeroId"] is int,"New hero is a valid original HeroInfo");
        // Switch commanders.starTokenSameRarity (optional, default true).
        Check(rules.Settings.StarTokenSameRarity,"Configured star token rarity check active");
        var looseRules=new LocalCommanderRules(recovered.Input,rules.Settings with{StarTokenSameRarity=false});
        var star4=looseRules.NewHero(rules.Hero(14,4).Id,_now);star4["Level"]=40;
        Check(looseRules.UpgradeStar(star4,[9987])==(4,4,800L),"Switch off: foreign-rarity token accepted (800 star EXP, star 4 kept)");
        var strict4=rules.NewHero(rules.Hero(14,4).Id,_now);strict4["Level"]=40;
        Denied(()=>{rules.UpgradeStar(strict4,[9987]);return null!;},4,"Switch on: foreign-rarity token rejected at rule level");
        using(var unknown=JsonDocument.Parse("""{"enabled":true,"revision":"local-commanders-v1","documentation":"x","season":0,"changeType":1,"silverFreeCooldownSeconds":600,"maxDrawTimes":50,"groupWeights":{},"bogus":1}"""))
            Check(Throws(()=>LocalCommanderSettings.Parse(unknown.RootElement)),"Unknown commander setting still rejected");

        // --- tavern without building ---
        var before=Snapshot();var power0=s.Power.Read(1,1);var cursor0=s.Progression.ReadBootstrap(1,1).Cursor;
        var pools=store.TavernPools(1,1);
        var v2=rules.V2;
        Check(pools.Take(3).Select(p=>Convert.ToInt32(p["Mode"])).SequenceEqual(new[]{1,2,3}) && pools.Count==(v2?3+rules.Settings.V2.Legend.Modes.Length:3) &&
              pools.All(p=>p.ContainsKey("NextFreeTime") && p.ContainsKey("FreeTimes")),"TavernInfo always carries the three original pools"+(v2?" plus the v2 legend pools":""));
        var info=s.Protocol.Frame("ApiTavernInfoAck",new Dictionary<string,object?>{["Pools"]=pools.ToArray()});
        Check(s.Protocol.TryDecodeFrame(info,out var infoFrame,out _) && infoFrame!.ApiName=="ApiTavernInfoAck","TavernInfoAck encodes/decodes");
        Denied(()=>store.Draw(1,1,"t-no-tavern",2,1,1),8,"Draw without Tavern");
        Check(Snapshot()==before,"Denied draw is mutation-free");

        // Tavern fixture (explicit test row, same shape as a completed construction).
        using(var tx=db.BeginTransaction())
        {
            using(var c=new NpgsqlCommand("INSERT INTO buildings(character_id,id,kind,level,x,y,state,build_end_ms,native_schema) VALUES(1,'local-commander-test-tavern','18',1,40,40,1,NULL,0)",db,tx))c.ExecuteNonQuery();
            s.Power.ObserveCommander(db,tx,1,1);tx.Commit();
        }
        // --- free gold draw: scripted hero roll (last group, first entry) ---
        var gold=rules.PoolEntries(2).Where(e=>e.ItemType==2).ToList();
        s.Random.Enqueue(long.MaxValue);s.Random.Enqueue(0);
        var draw=store.Draw(1,1,"t-gold-free",2,1,1);
        var firstHero=rules.HeroItems[gold[0].ItemId];
        Check(draw.Heroes.Count==1 && Convert.ToInt32(draw.Heroes[0]["HeroId"])==firstHero.HeroId,"Free gold draw grants the rolled new hero "+firstHero.HeroId);
        Check(draw.ItemEventId==0 && draw.Gems is null,"Free draw costs nothing");
        var goldState=(long)Sql("SELECT next_free_ms FROM local_commander_tavern WHERE character_id=1 AND mode=2")!;
        Check(goldState==_now+259200_000L,"Gold free cooldown = original Free1CD of Tavern 1");
        Denied(()=>store.Draw(1,1,"t-gold-free-2",2,1,1),154,"Second free gold draw during cooldown");
        // --- free silver ---
        var silver=store.Draw(1,1,"t-silver-free",1,1,1);
        Check(silver.Pools!.Single(p=>(int)p["Mode"]! ==1)["FreeTimes"] is 2L,"Silver free uses one of three daily draws");
        Denied(()=>store.Draw(1,1,"t-silver-free-2",1,1,1),154,"Silver free cooldown");
        _now+=601_000;store.Draw(1,1,"t-silver-free-3",1,1,1);
        _now+=601_000;store.Draw(1,1,"t-silver-free-4",1,1,1);
        _now+=601_000;
        Denied(()=>store.Draw(1,1,"t-silver-free-5",1,1,1),154,"Silver daily free limit (3 at Tavern 1)");
        // --- gem draws ---
        if(Gems()<300){Denied(()=>store.Draw(1,1,"t-silver-gem-poor",1,2,1),110,"Gem draw without gems");Sql("UPDATE resources SET amount=100000 WHERE character_id=1 AND kind='gems'");}
        var gems=Gems();
        var gem=store.Draw(1,1,"t-silver-gem",1,2,1);
        Check(gem.Gems==gems-300 && Gems()==gems-300,"Silver gem draw costs original SoloCost 300");
        Denied(()=>store.Draw(1,1,"t-silver-gem-3",1,2,3),4,"Gem draw only 1 or original GroupGacha");
        // --- key draws ---
        Denied(()=>store.Draw(1,1,"t-gold-key-none",2,3,1),121,"Key draw without gold keys");
        var grant=store.GrantTestItems(1,1,"t-grant",new Dictionary<int,long>{[47]=10,[48]=5,[128]=60,[9988]=2,[10220]=10,[131]=1});
        Check(grant.ItemEventId>0 && Count(48)==5,"Explicit test allocation through the continuation");
        s.Random.Enqueue(long.MaxValue);s.Random.Enqueue(0);
        var dup=store.Draw(1,1,"t-gold-key-dup",2,3,1);
        var (piece,pieceCount)=rules.DuplicatePieces(gold[0].ItemId);
        Check(Count(48)==4 && dup.Heroes.Count==0 && Count(piece)==pieceCount,"Duplicate hero becomes "+pieceCount+" original sculptures "+piece);
        var dupAck=dup.Ack;
        Check(dupAck["OriItems"]!.AsArray().Count==1 && dupAck["ExgItems"]!.AsArray()[0]!["Id"]!.GetValue<int>()==piece,"Draw ack reports the exchange");
        var ten=store.Draw(1,1,"t-silver-key-10",1,3,10);
        Check(Count(47)==0 && ten.Ack["Items"]!.AsArray().Count==10,"Ten silver keys give ten results");
        // --- wire frames (original descriptor) ---
        var wire=new LocalCommanderWire(s.Protocol,store);
        GatewayFrameRoundtrip("ApiTavernDrawReq",new(){["Mode"]=2,["Type"]=3,["Times"]=1},out var drawRequest);
        Check(drawRequest.ApiName=="ApiTavernDrawReq","Original TavernDrawReq decodes");
        s.Random.Enqueue(0);s.Random.Enqueue(0);
        var wired=wire.ExecuteFor(drawRequest,1,1,"t-wire-draw");
        Check(wired.Denial is null && wired.Result is not null,"Wire draw succeeds");
        var frames=Decode(wire.Success(drawRequest,wired.Result!));
        Check(frames.Select(f=>f.ApiName).SequenceEqual(new[]{"ApiTavernInfoNtf","ApiTavernDrawAck"}),"Draw replies TavernInfoNtf then TavernDrawAck");
        GatewayFrameRoundtrip("ApiTavernDrawReq",new(){["Mode"]=3,["Type"]=1,["Times"]=1},out var equipRequest);
        if(!v2 || !rules.Settings.V2.EquipmentTavern)
        {
            var deniedFrame=Decode(wire.ExecuteFor(equipRequest,1,1,"t-wire-equip").Denial!).Single();
            Check(deniedFrame.ApiName=="ApiCommAck" && Convert.ToInt32(deniedFrame.Fields!["Code"])==8,"Equipment pool stays closed (ApiForbid)");
        }
        else
        {
            // v2: equipment tavern free draw (original Free3CD), gacha_HeroGacha 3 groups 111-113.
            var equipFree=wire.ExecuteFor(equipRequest,1,1,"t-wire-equip");
            Check(equipFree.Denial is null && Decode(wire.Success(equipRequest,equipFree.Result!)).Select(f=>f.ApiName).SequenceEqual(new[]{"ApiTavernInfoNtf","ApiTavernDrawAck"}),
                "v2 equipment tavern: free draw replies TavernInfoNtf then TavernDrawAck");
            var equipNext=(long)Sql("SELECT next_free_ms FROM local_commander_tavern WHERE character_id=1 AND mode=3")!;
            Check(equipNext==_now+rules.Tavern(1).EquipFreeCdSeconds*1000 && equipFree.Result!.Ack["Items"]!.AsArray().Count==1 &&
                  rules.PoolEntries(3).Any(e=>e.ItemId==equipFree.Result.Ack["Items"]![0]!["Id"]!.GetValue<int>()),
                "v2 equipment free cooldown = original Free3CD of Tavern 1 ("+rules.Tavern(1).EquipFreeCdSeconds+" s), item from groups 111-113");
            Denied(()=>store.Draw(1,1,"t-equip-free-2",3,1,1),154,"v2 second equipment free draw during cooldown");
            Denied(()=>store.Draw(1,1,"t-equip-key-none",3,3,1),121,"v2 equipment key draw without key 190");
        }

        // --- compose ---
        Denied(()=>store.Compose(1,1,"t-compose-poor",rules.Hero(103,1).PieceId),121,"Compose without enough sculptures");
        GatewayFrameRoundtrip("ApiHeroComposeReq",new(){["PieceId"]=10220},out var composeRequest);
        var composeWire=wire.ExecuteFor(composeRequest,1,1,"t-compose");var compose=composeWire.Result!;
        Check(composeWire.Denial is null && compose.Heroes.Count==1 && Convert.ToInt32(compose.Heroes[0]["HeroId"])==22 && Count(10220)==0,"10 original sculptures compose hero 22");
        var composeFrames=Decode(wire.Success(composeRequest,compose));
        // Client HeroHandler 133/0 adds nothing on the Ack; the commander enters HeroMap only via ApiHeroUpdateNtf.
        Check(composeFrames.Select(f=>f.ApiName).SequenceEqual(new[]{"ApiHeroUpdateNtf","ApiHeroComposeAck"}) &&
              Convert.ToInt32(composeFrames[0].Fields!["HeroId"])==22,"Compose replies HeroUpdateNtf (adds the commander) then HeroComposeAck");
        Check(store.OverlayHeroes(1,1).Any(h=>LocalCommanderRules.Id(h)==22),"Composed commander is in the hero list source (HeroListReq merge)");
        Denied(()=>store.Compose(1,1,"t-compose-2",10220),8,"Owned hero cannot be composed again");
        // --- experience (hall 2 caps commanders at level 5) ---
        var hero=firstHero.HeroId;
        var books=Count(128);
        var xp=store.AddExperience(1,1,"t-xp",new NativeHeroXpRequest(hero,128,6));
        var h=Hero(hero);long exp=600;var level=1;var talent=0;
        while(level<5 && exp>=rules.NeedExperience(hero,level+1)){exp-=rules.NeedExperience(hero,level+1);level++;talent++;}
        if(level>=5)exp=Math.Min(exp,rules.NeedExperience(hero,level+1));
        Check(LocalCommanderRules.Int(h,"Level")==level && LocalCommanderRules.Long(h,"Exp")==exp && LocalCommanderRules.Int(h,"TalentPoints")==talent && Count(128)==books-6,
            "XP books use original OpValue/hero_HeroExp: level "+level+" exp "+exp);
        // Quick level (client batch form): HeroId + Items, scalars at protobuf default.
        var second=rules.ExperienceItems.Keys.Where(k=>k!=128).Min();var b128=Count(128);var b2=Count(second);
        GatewayFrameRoundtrip("ApiHeroAddExpReq",new(){["HeroId"]=hero,["Items"]=new object[]{new Dictionary<string,object?>{["ItemId"]=128,["ItemCnt"]=1},
            new Dictionary<string,object?>{["ItemId"]=second,["ItemCnt"]=1}}},out var batchRequest);
        var batchWire=wire.ExecuteFor(batchRequest,1,1,"t-xp-batch");
        Check(batchWire.Denial is null && batchWire.Result is not null && Count(128)==b128-1 && Count(second)==b2-1,"Quick-level batch form (Items only) is accepted and consumes each book once");
        GatewayFrameRoundtrip("ApiHeroAddExpReq",new(){["HeroId"]=hero,["ItemId"]=128,["ItemCnt"]=50},out var xpRequest);
        var xpWire=wire.ExecuteFor(xpRequest,1,1,"t-xp-wire");
        Check(LocalCommanderRules.Int(Hero(hero),"Level")==5,"Hall 2 commander level cap 5");
        Check(Decode(wire.Success(xpRequest,xpWire.Result!)).Select(f=>f.ApiName).SequenceEqual(new[]{"ApiHeroUpdateNtf","ApiCommAck"}),"XP replies HeroUpdateNtf then CommAck");
        var capped=false;
        for(var n=0;n<25 && !capped;n++)
            try{store.AddExperience(1,1,"t-xp-cap-"+n,new NativeHeroXpRequest(hero,128,1));}
            catch(LocalCommanderDeniedException e){Check(e.Code==173,"Full experience at level cap -> 173");capped=true;}
        Check(capped && LocalCommanderRules.Int(Hero(hero),"Level")==5,"Experience stops at the town/star cap");
        // --- skills with sculptures ---
        var ownPiece=rules.Hero(hero,1).PieceId;var ownBefore=Count(ownPiece);
        var skill=store.UpgradeSkill(1,1,"t-skill",hero,ownPiece);
        Check(skill.Ack["SkillId"]!.GetValue<int>()==1 && skill.Ack["Level"]!.GetValue<int>()==2 && Count(ownPiece)==ownBefore-skill.Ack["Cost"]!.GetValue<long>(),
            "Skill upgrade consumes original hero_Skill sculptures ("+skill.Ack["Cost"]+")");
        Denied(()=>store.UpgradeSkill(1,1,"t-skill-wrong",hero,10140),4,"Foreign sculpture rejected");
        GatewayFrameRoundtrip("ApiHeroUpgradeSkillReq",new(){["Id"]=hero,["PieceId"]=ownPiece},out var skillRequest);
        Denied(()=>{var r=wire.ExecuteFor(skillRequest,1,1,"t-skill-none");if(r.Denial is not null)throw new LocalCommanderDeniedException(Convert.ToInt32(Decode(r.Denial).Single().Fields!["Code"]),"");return r.Result!;},121,"Insufficient sculptures");
        // --- talents ---
        var trees=recovered.Input.Table("talent_hero").Single(r=>r["HeroId"].GetInt32()==hero);
        var root=recovered.Input.Table("talent_map").First(r=>new[]{"TalentTree1","TalentTree2","TalentTree3"}.Any(t=>trees[t].GetInt32()==r["TreeType"].GetInt32()) && r["Condition"].ToString()=="0");
        var tid=root["ID"].GetInt32();
        store.UpgradeTalent(1,1,"t-talent",hero,tid,null);
        Check(Hero(hero)["Pages"]!.AsArray().Single(p=>p!["PageIdx"]!.GetValue<int>()==1)!["Talents"]!.AsArray().Any(t=>t!["Id"]!.GetValue<int>()==tid),"Talent allocated on current page");
        Denied(()=>store.UpgradeTalent(1,1,"t-talent-foreign",hero,99999,null),192,"Unknown talent");
        store.SwitchTalentPage(1,1,"t-talent-page",hero,2);store.RenameTalentPage(1,1,"t-talent-name",hero,2,"Zwei");
        Check(LocalCommanderRules.Int(Hero(hero),"CurrentPage")==2,"Talent page switch");
        store.SwitchTalentPage(1,1,"t-talent-page-back",hero,1);
        store.ResetTalents(1,1,"t-talent-reset",hero,false,1);
        Check(Count(131)==0 && Hero(hero)["Pages"]!.AsArray().Single(p=>p!["PageIdx"]!.GetValue<int>()==1)!["Talents"]!.AsArray().Count==0,"Talent reset consumes original item 131");
        Denied(()=>store.ResetTalents(1,1,"t-talent-reset-buy",hero,true,1),8,"Gem talent reset denied (price unknown)");
        // --- star promotion of retained hero 14 (level 10 = star-1 cap) ---
        var powerBefore=s.Power.Read(1,1);
        Denied(()=>store.UpgradeStar(1,1,"t-star-rarity",14,[9987]),4,"Star token of another rarity (Target 3 for a rarity-4 hero) rejected");
        var star=store.UpgradeStar(1,1,"t-star",14,[9988]);
        var h14=Hero(14);
        Check(LocalCommanderRules.Int(h14,"Star")==2 && h14["Skills"]!.AsArray().Count==2 && Count(9988)==9,"Hero 14 star 1->2 with an 800-exp token, second skill unlocked");
        Check((long)Sql("SELECT revision FROM native_hero_state WHERE character_id=1 AND hero_id=14")! ==37,"Retained native hero witness unchanged (overlay used)");
        var powerAfter=s.Power.Read(1,1);
        Check(powerAfter.HeroPower-powerBefore.HeroPower==1600 && powerAfter.Peak>=powerAfter.Total,"Unlocked passive 1049 adds original power 1600; peak integrated");
        Denied(()=>store.UpgradeStar(1,1,"t-star-low",hero,[9988]),173,"Star promotion requires the star level cap");
        Denied(()=>store.Awaken(1,1,"t-awake",14),162,"Awakening requires all skills at maximum");
        if(v2)Denied(()=>store.Draw(1,1,"t-legend-low-hall",4,1,1),8,"v2 legend tavern below City Hall "+rules.Settings.V2.Legend.MinCityLevel+" (client LegendTavernBoxLv)");
        // --- full commander path (stars, skills, awakening) via the multiplayer fixture preparation ---
        // Explicit test row change in this disposable clone: City Hall 11 lifts the commander cap to 60.
        using(var tx=db.BeginTransaction())
        {
            using(var c=new NpgsqlCommand("UPDATE buildings SET level=11 WHERE character_id=1 AND kind='city_hall'",db,tx))Check(c.ExecuteNonQuery()==1,"Test City Hall 11 (commander cap 60)");
            s.Power.ObserveCommander(db,tx,1,1);tx.Commit();
        }
        using(var data=NpgsqlDataSource.Create(s.Connection))
        {
            var prepared=MultiplayerFixture.PrepareCommander(data,store,1,1,"awaken-ready",14);
            Check(prepared.Count>10,"Fixture preparation used the regular store operations ("+prepared.Count+")");
        }
        h14=Hero(14);
        var skills14=h14["Skills"]!.AsArray().Select(x=>x!.AsObject()).ToArray();
        Check(LocalCommanderRules.Int(h14,"Star")==4 && LocalCommanderRules.Int(h14,"Level")==40 && skills14.Length==4 &&
              skills14.Sum(x=>rules.SkillMaxLevel(LocalCommanderRules.Int(x,"SkillId"))-LocalCommanderRules.Int(x,"Level"))==1,"awaken-ready: star 4, level 40, one skill level missing");
        Denied(()=>store.Awaken(1,1,"t-awake-early",14),162,"Awakening still needs the last skill level");
        Denied(()=>store.UpgradeStar(1,1,"t-star-rarity-2",14,[9993,9987]),4,"Mixed token list with a foreign rarity rejected");
        var last=store.UpgradeSkill(1,1,"t-skill-last",14,10140);
        Check(last.Ack["Level"]!.GetValue<int>()==5,"Last skill reaches level 5");
        Denied(()=>store.UpgradeSkill(1,1,"t-skill-over",14,10140),162,"All skills at maximum -> 162");
        var heroPowerBefore=s.Power.Read(1,1).HeroPower;
        GatewayFrameRoundtrip("ApiHeroAwakeReq",new(){["HeroId"]=14},out var awakeRequest);
        var awakeWire=wire.ExecuteFor(awakeRequest,1,1,"t-awake-wire");
        Check(awakeWire.Denial is null && Decode(wire.Success(awakeRequest,awakeWire.Result!)).Select(f=>f.ApiName).SequenceEqual(new[]{"ApiHeroUpdateNtf","ApiCommAck"}),
            "Original HeroAwakeReq replies HeroUpdateNtf then CommAck");
        h14=Hero(14);
        Check(h14["Awaked"]!.GetValue<bool>() && LocalCommanderRules.Long(h14,"AwakedTime")==_now,"Hero 14 awakened (Awaked, AwakedTime)");
        Check(s.Power.Read(1,1).HeroPower-heroPowerBefore==rules.Awake(14)!.AddPower,"Awakening adds original hero_Awake.AddPower "+rules.Awake(14)!.AddPower);
        Denied(()=>store.Awaken(1,1,"t-awake-twice",14),8,"Second awakening rejected");
        var need5=rules.Hero(14,4).NeedExp;var tokens5=(int)((need5+799)/800);var talent4=LocalCommanderRules.Int(h14,"TalentPoints");
        var star5=store.UpgradeStar(1,1,"t-star-5",14,Enumerable.Repeat(9988,tokens5).ToArray());
        h14=Hero(14);
        Check(star5.Ack["StarAfter"]!.GetValue<int>()==5 && LocalCommanderRules.Int(h14,"TalentPoints")==talent4+5,"Star 4->5 with "+tokens5+" tokens (NeedExp "+need5+"), +5 talent points (hero_Star)");
        var legendHeroes=new List<int>();
        if(v2)RunV2Checks();
        // --- persistence, delivery, power, history ---
        var boot=s.Progression.ReadBootstrap(1,1);
        Check(boot.Inventory.Items.Single(i=>i.Id==48).Count==Count(48),"Retained bootstrap serves the continued inventory");
        var restarted=Create(input,recovered,featureRules);
        Check(restarted.Store.OverlayHeroes(1,1).Select(LocalCommanderRules.Id).Order().SequenceEqual(new[]{firstHero.HeroId,22,14}.Concat(legendHeroes).Distinct().Order()),"Overlay heroes persist across a new store (restart)");
        if(v2)
        {
            var restartedInfo=restarted.Store.TavernInfo(1,1);var lt=(Dictionary<string,object?>)restartedInfo["LtInfo"]!;
            Check(Convert.ToInt32(lt["GuaranteeCnt"])==Convert.ToInt32(Sql("SELECT boxes FROM local_commander_tavern WHERE character_id=1 AND mode=4")) &&
                  Convert.ToInt32(lt["GuaranteeProg"])==Convert.ToInt32(Sql("SELECT box_progress FROM local_commander_tavern WHERE character_id=1 AND mode=4")) &&
                  (long)Sql("SELECT count(*) FROM local_commander_legend_shop WHERE character_id=1")! >0,"v2 legend chests, progress and shop purchases persist across a new store (restart)");
            var offSettings=rules.Settings with{V2=rules.Settings.V2 with{Enabled=false}};
            var offRules=new LocalCommanderRules(recovered.Input,offSettings);
            Check(!offRules.IsDrawMode(3) && !offRules.IsDrawMode(4) && offRules.IsDrawMode(2) && offRules.Legend.Pity(2)==0,"v2 switch off: equipment/legend pools closed, no pity (v1 behavior)");
            using var offStore=new LocalCommanderStore(s.Connection,offRules,s.Speedups,s.Codec,s.Power,null,s.Clock);
            var offWire=new LocalCommanderWire(s.Protocol,offStore);
            Check(!offWire.IsCommand("ApiHeroLockReq") && !offWire.IsRead("ApiLegendTavernProbsReq") && offWire.IsCommand("ApiTavernDrawReq"),"v2 switch off: v2 requests are not taken (unchanged v1 routing)");
        }
        var plain=Create(input,recovered,featureRules,commanders:false);
        Check(plain.Power.Read(1,1).HeroPower<=powerAfter.HeroPower,"Disabled commanders keep the old Hero14 power path readable");
        using(var tx=db.BeginTransaction())
        {
            s.Speedups.Inventory.Verify(db,tx,1,1);checks++;
            using(var c=new NpgsqlCommand("UPDATE local_commander_ops SET item_command_sha256=repeat('0',64) WHERE character_id=1 AND operation_key='t-grant'",db,tx))c.ExecuteNonQuery();
            try{s.Speedups.Inventory.Verify(db,tx,1,1);throw new InvalidDataException("CHECK FAILED: tampered ledger admitted");}
            catch(InvalidDataException e) when(e.Message.StartsWith("Local commander",StringComparison.Ordinal)){checks++;}
            tx.Rollback();
        }
        Check((long)Sql("SELECT count(*) FROM local_commander_ops WHERE character_id=1 AND item_command_sha256 IS NOT NULL")! ==
            (long)Sql("SELECT count(*) FROM native_item_continuations WHERE character_id=1 AND command->>'Kind'='local-commander-v1'")!,"Ledger and continuation are one-to-one");
        Check(power0.Total<=s.Power.Read(1,1).Total,"Power never decreased by commander actions");
        var delivered=s.Progression.ReadDeliveryAfter(1,1,cursor0,128);
        Check(delivered.Events.Count==(long)Sql("SELECT count(*) FROM local_commander_ops WHERE character_id=1 AND item_command_sha256 IS NOT NULL")! &&
            delivered.Events.All(e=>e.Items is not null && e.Hero is null),"Every committed commander item change is delivered (ItemUpdateNtf)");
        Console.WriteLine(JsonSerializer.Serialize(new{localCommanderComponentChecks=checks,nativeClientAccepted=false}));

        // ---- local-commanders-v2 (commanders.v2) ----
        void RunV2Checks()
        {
            // Skill/sculpture checks use the composed commander 22 (Rare 2); legendary commanders cannot reset skills.
            var legend=rules.Legend;var fh=22;
            Check(legend.BoxDraws==200 && legend.ShopRefreshMs==56L*86_400_000 && legend.SelectBoxId==8044 && legend.BoxChoices.Count>=16 && legend.TalentResetGems==1000,
                "v2 original tables: Guarantee_Cnt 200, Shop_Refresh_Day 56, SelectBox_ID 8044 (rewards_select_Rewards), talent reset 1000 gems (shop_shop)");
            var rare=rules.Rarity(fh);var universal=LocalLegendTavern.UniversalPieceBase+rare;var own=rules.Hero(fh,1).PieceId;
            store.GrantTestItems(1,1,"t-v2-grant",new Dictionary<int,long>{[567]=40,[190]=3,[571]=2,[LocalLegendTavern.LegendMarks]=400,[universal]=20,[own]=100});
            if(Gems()<20_000)Sql("UPDATE resources SET amount=100000 WHERE character_id=1 AND kind='gems'");
            // TavernInfo with legend pools and LtInfo (original TavernInfo/LegendTavernInfo descriptors)
            var infoAck=Decode(wire.TavernInfoFor(1,1)).Single();
            var lt0=(IReadOnlyDictionary<string,object?>)infoAck.Fields!["LtInfo"]!;var pools0=((IEnumerable<object?>)infoAck.Fields["Pools"]!).Cast<IReadOnlyDictionary<string,object?>>().ToArray();
            var p4=pools0.Single(p=>Convert.ToInt32(p["Mode"])==4);
            Check(infoAck.ApiName=="ApiTavernInfoAck" && pools0.Length==5 && Convert.ToInt32(p4["Version"])==1 && Convert.ToInt32(p4["DailyLeftTimes"])==100 &&
                  Convert.ToInt32(lt0["GuaranteeProgMax"])==200 && (string)lt0["SelectBoxId"]! =="8044","v2 TavernInfoAck: 5 pools, legend pool Version 1 / DailyLeftTimes 100, LtInfo chest 0/200 box 8044");
            // legend free draw
            var marks0=Count(LocalLegendTavern.LegendMarks);
            var free=store.Draw(1,1,"t-legend-free",4,1,1);
            var fp=free.Pools!.Single(p=>Convert.ToInt32(p["Mode"])==4);
            Check(free.Ack["Items"]!.AsArray().Count==1 && Count(LocalLegendTavern.LegendMarks)==marks0+free.Ack["Marks"]!.GetValue<long>() && free.Ack["Marks"]!.GetValue<long>()>0 &&
                  Convert.ToInt32(free.LegendInfo!["GuaranteeProg"])==1 && Convert.ToInt64(fp["FreeTimes"])==0 && Convert.ToInt32(fp["DailyLeftTimes"])==99,
                "v2 legend free draw: one result, legend marks 568 credited, chest progress 1/200, free used, daily 99 left");
            Denied(()=>store.Draw(1,1,"t-legend-free-2",4,1,1),154,"v2 second legend free draw within freeCooldownSeconds");
            // pity: random 0 always hits group 121 (Reset 0); the 10th draw without a Reset group is forced into group 122
            var keys0=Count(567);var marks1=Count(LocalLegendTavern.LegendMarks);
            var ten=store.Draw(1,1,"t-legend-key-10",4,3,10);legendHeroes.AddRange(ten.Heroes.Select(h=>Convert.ToInt32(h["HeroId"])));
            var tenItems=ten.Ack["Items"]!.AsArray().Select(i=>i!["Id"]!.GetValue<int>()).ToArray();
            var reset122=rules.PoolEntries(4).Where(e=>e.ItemType==2).Select(e=>e.ItemId).ToHashSet();
            Check(Count(567)==keys0-10 && tenItems.Length==10 && ten.Ack["ForcedDraws"]!.GetValue<int>()==1 && ten.Ack["Pity"]!.GetValue<int>()==1 &&
                  (reset122.Contains(tenItems[8]) || rules.HeroItems.Values.Any(h=>reset122.Contains(h.Id) && h.PieceId==tenItems[8])) && tenItems.Take(8).All(i=>!reset122.Contains(i)),
                "v2 pity 10: draws 1-8 from group 121, draw 9 (10th since the last Reset group) forced into Reset group 122, counter restarts");
            Check(Count(LocalLegendTavern.LegendMarks)==marks1+ten.Ack["Marks"]!.GetValue<long>(),"v2 legend marks of the ten-draw credited ("+ten.Ack["Marks"]+")");
            // chest progress -> chest -> exchange (1311)
            store.SetLegendTestState(1,1,"t-legend-state",0,199);
            var one=store.Draw(1,1,"t-legend-key-1",4,3,1);
            Check(Convert.ToInt32(one.LegendInfo!["GuaranteeCnt"])==1 && Convert.ToInt32(one.LegendInfo["GuaranteeProg"])==0,"v2 draw 200 completes a chest: GuaranteeCnt 1, progress 0/200");
            // Client scenario of cmd2-001: chest sculptures of a commander not yet owned, then "recruit" (compose).
            bool Owned(int hero)=>Sql("SELECT 1 FROM local_commander_heroes WHERE character_id=1 AND hero_id=$1",hero) is not null ||
                Sql("SELECT 1 FROM native_hero_state WHERE character_id=1 AND hero_id=$1",hero) is not null;
            var choice=legend.BoxChoices.First(c=>rules.Pieces.TryGetValue(c.SubType,out var p) && p.HeroId>0 && p.FusionNum==c.Value && !Owned(p.HeroId));
            var before11=Count(choice.SubType);
            GatewayFrameRoundtrip("ApiScriptKVKTavernCycleTaskLootReq",new(){["TargetServerId"]=0,["TaskId"]=0,["TaskCnt"]=1L,
                ["Selects"]=new object[]{new Dictionary<string,object?>{["Type"]=choice.Type,["SubType"]=choice.SubType,["Value"]=choice.Value}}},out var chestRequest);
            var chest=wire.ExecuteFor(chestRequest,1,1,"t-legend-chest");
            Check(chest.Denial is null && Count(choice.SubType)==before11+choice.Value && Convert.ToInt32(chest.Result!.LegendInfo!["GuaranteeCnt"])==0 &&
                  Decode(wire.Success(chestRequest,chest.Result)).Select(f=>f.ApiName).SequenceEqual(new[]{"ApiTavernInfoNtf","ApiCommAck"}),
                "v2 chest exchange 1311: chosen "+choice.SubType+" x"+choice.Value+", chest consumed, TavernInfoNtf then CommAck");
            var chestHero=rules.Pieces[choice.SubType].HeroId;
            GatewayFrameRoundtrip("ApiHeroComposeReq",new(){["PieceId"]=choice.SubType},out var recruitRequest);
            var recruit=wire.ExecuteFor(recruitRequest,1,1,"t-legend-recruit");
            var recruitFrames=Decode(wire.Success(recruitRequest,recruit.Result!));
            Check(recruit.Denial is null && Count(choice.SubType)==before11 && Owned(chestHero) && recruitFrames.Select(f=>f.ApiName).SequenceEqual(new[]{"ApiHeroUpdateNtf","ApiHeroComposeAck"}) &&
                  store.OverlayHeroes(1,1).Any(h=>LocalCommanderRules.Id(h)==chestHero),"v2 chest sculptures recruit commander "+chestHero+": sculptures consumed, HeroUpdateNtf + ComposeAck, in the hero list");
            legendHeroes.Add(chestHero);
            Denied(()=>store.Compose(1,1,"t-legend-recruit-2",choice.SubType),8,"v2 recruiting an owned commander again");
            Denied(()=>store.LegendChest(1,1,"t-legend-chest-2",0,1,[(choice.Type,choice.SubType,choice.Value)]),121,"v2 chest exchange without chest");
            Denied(()=>store.LegendChest(1,1,"t-legend-chest-3",0,1,[(2,47,10)]),4,"v2 chest exchange of an unlisted reward");
            // odds and shop
            var probs=store.LegendProbabilities();
            var oddsSum=probs.Cast<Dictionary<string,object?>>().Sum(p=>(long)p["Odds"]!);
            Check(Math.Abs(oddsSum-100_000)<=probs.Length && Decode(s.Protocol.Frame("ApiLegendTavernProbsNtf",new Dictionary<string,object?>{["Probs"]=probs})).Single().ApiName=="ApiLegendTavernProbsNtf",
                "v2 LegendTavernProbsNtf: "+probs.Length+" entries, odds sum "+oddsSum+" (x100000)");
            var shop=store.LegendShop(1,1);
            Check(((object[])shop["Items"]!).Length==7 && (long)shop["CostItemId"]! ==568 && (long)shop["NextRefreshTs"]!>_now &&
                  Decode(s.Protocol.Frame("ApiLegendTavernShopDetailAck",shop)).Single().ApiName=="ApiLegendTavernShopDetailAck","v2 legend shop detail: 7 items, cost item 568, refresh timestamp");
            var marks2=Count(LocalLegendTavern.LegendMarks);var u4=Count(10004);
            GatewayFrameRoundtrip("ApiLegendTavernShopBuyReq",new(){["ExchangeId"]=10004L,["ExchangeCnt"]=2L},out var buyRequest);
            var buy=wire.ExecuteFor(buyRequest,1,1,"t-legend-buy");
            Check(buy.Denial is null && Count(LocalLegendTavern.LegendMarks)==marks2-120 && Count(10004)==u4+2 &&
                  Decode(wire.Success(buyRequest,buy.Result!)).Select(f=>f.ApiName).SequenceEqual(new[]{"ApiCommAck"}),"v2 shop buy 2 x 10004 for 2 x 60 marks, CommAck");
            Denied(()=>store.LegendShopBuy(1,1,"t-legend-buy-limit",10004,19),4,"v2 shop purchase over the period limit");
            if(Count(LocalLegendTavern.LegendMarks)<2000)Denied(()=>store.LegendShopBuy(1,1,"t-legend-buy-poor",10005,10),121,"v2 shop purchase without enough legend marks");
            // gem draw, daily limit, equipment key and gem draws
            var gems0=Gems();store.Draw(1,1,"t-legend-gem",4,2,1);
            Check(Gems()==gems0-1000,"v2 legend gem draw costs original SoloCost 1000");
            Denied(()=>store.Draw(1,1,"t-legend-daily",4,3,100),4,"v2 legend daily limit 100");
            var keys190=Count(190);var equip=store.Draw(1,1,"t-equip-key",3,3,keys190>3?3:(int)keys190);
            Check(Count(190)==Math.Max(0,keys190-3) && equip.Ack["Items"]!.AsArray().Count==Math.Min(3,(int)keys190),"v2 equipment key draw consumes key 190");
            gems0=Gems();store.Draw(1,1,"t-equip-gem",3,2,1);
            Check(Gems()==gems0-1000,"v2 equipment gem draw costs original SoloCost 1000");
            // lock
            GatewayFrameRoundtrip("ApiHeroLockReq",new(){["Id"]=14,["Lock"]=true},out var lockRequest);
            var lockResult=wire.ExecuteFor(lockRequest,1,1,"t-lock");
            Check(lockResult.Denial is null && Hero(14)["Locked"]!.GetValue<bool>() &&
                  Decode(wire.Success(lockRequest,lockResult.Result!)).Select(f=>f.ApiName).SequenceEqual(new[]{"ApiHeroUpdateNtf","ApiCommAck"}),"v2 HeroLockReq: Locked=true, HeroUpdateNtf then CommAck");
            store.LockHero(1,1,"t-unlock",14,false);
            Check(!Hero(14)["Locked"]!.GetValue<bool>(),"v2 HeroLockReq Lock=false unlocks");
            // skill lock and skill reset (first gold hero, star 1, one skill)
            Denied(()=>store.LockSkill(1,1,"t-skill-lock-absent",fh,3),4,"v2 skill lock on an absent slot");
            store.LockSkill(1,1,"t-skill-lock",fh,1);
            Check(LocalCommanderRules.Int(Hero(fh),"SkillUpLock")==1,"v2 HeroUpSkillLockReq: SkillUpLock 1");
            var locked=store.UpgradeSkill(1,1,"t-skill-locked",fh,own);
            Check(locked.Ack["SkillId"]!.GetValue<int>()==1,"v2 locked slot receives the sculpture upgrade");
            var skillsBefore=Hero(fh)["Skills"]!.AsArray().Sum(x=>LocalCommanderRules.Int(x!.AsObject(),"Level")-1);var ownBefore=Count(own);
            var reset=store.ResetSkills(1,1,"t-skill-reset",fh,false);
            Check(Hero(fh)["Skills"]!.AsArray().All(x=>LocalCommanderRules.Int(x!.AsObject(),"Level")==1) && Count(571)==1 &&
                  Count(own)==ownBefore+reset.Ack["Refund"]!.GetValue<long>() && reset.Ack["Upgrades"]!.GetValue<int>()==skillsBefore && reset.Ack["Refund"]!.GetValue<long>()>0,
                "v2 skill reset: item 571, skills level 1, "+reset.Ack["Refund"]+" own sculptures refunded");
            store.UpgradeSkill(1,1,"t-skill-again",fh,own);gems0=Gems();
            store.ResetSkills(1,1,"t-skill-reset-buy",fh,true);
            Check(Gems()==gems0-rules.Settings.V2.SkillResetGems,"v2 skill reset Buy costs skillResetGems "+rules.Settings.V2.SkillResetGems);
            Denied(()=>store.ResetSkills(1,1,"t-skill-reset-awaked",14,false),8,"v2 skill reset of an awakened commander");
            Denied(()=>store.ResetSkills(1,1,"t-skill-reset-legendary",firstHero.HeroId,false),8,"v2 skill reset of a legendary commander (client LC_COMMON_HERO_SKILL_CANNOT_RESET_1)");
            // sculpture exchange
            var uBefore=Count(universal);var oBefore=Count(own);
            GatewayFrameRoundtrip("ApiHeroPieceExchangeReq",new(){["PieceId"]=universal,["Cnt"]=5L,["TargetId"]=own},out var exchangeRequest);
            var exchange=wire.ExecuteFor(exchangeRequest,1,1,"t-exchange");
            Check(exchange.Denial is null && Count(universal)==uBefore-5 && Count(own)==oBefore+5 &&
                  Decode(wire.Success(exchangeRequest,exchange.Result!)).Select(f=>f.ApiName).SequenceEqual(new[]{"ApiCommAck"}),"v2 sculpture exchange: 5 universal "+universal+" -> 5 own "+own+", CommAck");
            var exchangedOwn=Count(own);var spent=store.UpgradeSkill(1,1,"t-exchange-then-skill",fh,own);
            Check(Count(own)==exchangedOwn-spent.Ack["Cost"]!.GetValue<long>(),"v2 exchanged sculptures pay the next skill upgrade (universal -> own -> skill)");
            Denied(()=>store.ExchangePieces(1,1,"t-exchange-rare",universal==10005?10004:10005,1,own),4,"v2 sculpture exchange with the universal sculpture of another rarity");
            var foreign=rules.Pieces.Values.FirstOrDefault(p=>p.HeroId>0 && p.FusionNum>0 && !legendHeroes.Contains(p.HeroId) && p.HeroId!=fh && p.HeroId!=22 && p.HeroId!=14 &&
                (long)Sql("SELECT count(*) FROM native_hero_state WHERE character_id=1 AND hero_id=$1",p.HeroId)! ==0 && rules.HeroItems.Values.Any(h=>h.HeroId==p.HeroId) && rules.Rarity(p.HeroId)==rare);
            if(foreign is not null)Denied(()=>store.ExchangePieces(1,1,"t-exchange-foreign",universal,1,foreign.Id),155,"v2 sculpture exchange for a commander not owned");
            // talents: one step and plan (hero 14), reset with gems
            var map=recovered.Input.Table("talent_map").ToDictionary(r=>r["ID"].GetInt32());
            var trees14=rules.TalentTrees(14);
            List<int> PathOf(int t){var seen=new List<int>();void V(int x){if(seen.Contains(x))return;foreach(var c in map[x]["Condition"].ToString().Split(';').Select(int.Parse).Where(c=>c!=0))V(c);seen.Add(x);}V(t);return seen;}
            var target=map.Values.Where(r=>trees14.Contains(r["TreeType"].GetInt32())).Select(r=>r["ID"].GetInt32()).Where(t=>PathOf(t).Count>=3).OrderBy(t=>PathOf(t).Count).First();
            var path=PathOf(target);
            store.SwitchTalentPage(1,1,"t-ts-page",14,1);
            GatewayFrameRoundtrip("ApiHeroUpgradeTalentOneStepReq",new(){["Id"]=14,["TalentId"]=target,["PageIdx"]=1},out var oneStepRequest);
            var oneStep=wire.ExecuteFor(oneStepRequest,1,1,"t-one-step");
            var page1=Hero(14)["Pages"]!.AsArray().Single(p=>p!["PageIdx"]!.GetValue<int>()==1)!["Talents"]!.AsArray().ToDictionary(t=>t!["Id"]!.GetValue<int>(),t=>t!["Level"]!.GetValue<int>());
            Check(oneStep.Denial is null && path.All(t=>page1.GetValueOrDefault(t)==map[t]["MaxLv"].GetInt32()) &&
                  Decode(wire.Success(oneStepRequest,oneStep.Result!)).Select(f=>f.ApiName).SequenceEqual(new[]{"ApiHeroUpdateNtf","ApiCommAck"}),
                "v2 talent one step: node "+target+" and "+(path.Count-1)+" prerequisites at MaxLv");
            Denied(()=>store.UpgradeTalentOneStep(1,1,"t-one-step-poor",22,rules.TalentTrees(22).Select(tr=>map.Values.First(r=>r["TreeType"].GetInt32()==tr && r["Condition"].ToString()=="0")["ID"].GetInt32()).First(),null),
                201,"v2 talent one step without talent points");
            GatewayFrameRoundtrip("ApiHeroApplyTalentPlanReq",new(){["HeroId"]=14,["PlanId"]=1,["PageIdx"]=2},out var planRequest);
            var plan=wire.ExecuteFor(planRequest,1,1,"t-plan");
            var planFrames=Decode(wire.Success(planRequest,plan.Result!));
            var planPage=Hero(14)["Pages"]!.AsArray().Single(p=>p!["PageIdx"]!.GetValue<int>()==2)!["Talents"]!.AsArray();
            Check(plan.Denial is null && planFrames.Select(f=>f.ApiName).SequenceEqual(new[]{"ApiHeroUpdateNtf","ApiHeroApplyTalentPlanAck"}) && planPage.Count>0 &&
                  planPage.Any(t=>t!["Id"]!.GetValue<int>()==501) && planPage.Sum(t=>t!["Level"]!.GetValue<int>())<=LocalCommanderRules.Int(Hero(14),"TalentPoints"),
                "v2 talent plan 1 of hero 14 on page 2 (Talent_Preset_talent), "+planPage.Count+" nodes, ApplyTalentPlanAck");
            Denied(()=>store.ApplyTalentPlan(1,1,"t-plan-absent",14,99,2),4,"v2 talent plan that does not exist");
            gems0=Gems();store.ResetTalents(1,1,"t-talent-reset-gems",14,true,2);
            Check(Gems()==gems0-1000 && Hero(14)["Pages"]!.AsArray().Single(p=>p!["PageIdx"]!.GetValue<int>()==2)!["Talents"]!.AsArray().Count==0,"v2 talent reset Buy=true costs 1000 gems (shop_shop item 131)");
            Check(wire.IsRead("ApiHeroAssistSkillUpReq") && wire.IsRead("ApiGetHeroTalentRecommendReq") &&
                  Decode(s.Protocol.Frame("ApiGetHeroTalentRecommendAck",new Dictionary<string,object?>{["Code"]=1,["Infos"]=Array.Empty<object>()})).Single().ApiName=="ApiGetHeroTalentRecommendAck",
                "v2 reads registered: talent recommendation (empty), assist refusal");
        }
        void GatewayFrameRoundtrip(string api,Dictionary<string,object?> fields,out VersionedProtocolAdapter.GatewayFrame frame)
        {
            var bytes=s.Protocol.Frame(api,fields);
            if(!s.Protocol.TryDecodeFrame(bytes,out var decoded,out var used) || used!=bytes.Length || decoded is null)throw new InvalidDataException("Request roundtrip failed: "+api);
            frame=decoded;
        }
        List<VersionedProtocolAdapter.GatewayFrame> Decode(byte[] bytes)
        {
            var list=new List<VersionedProtocolAdapter.GatewayFrame>();var offset=0;
            while(offset<bytes.Length)
            {
                if(!s.Protocol.TryDecodeFrame(bytes.AsSpan(offset),out var f,out var used) || f is null || used<=0)throw new InvalidDataException("Reply decode failed");
                list.Add(f);offset+=used;
            }
            return list;
        }
    }
}
