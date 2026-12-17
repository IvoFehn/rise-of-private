using System.Collections;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Npgsql;
using Rok.Inventory;
using Rok.Persistence;
using Rok.PowerV131;
using Rok.Progression;
using Rok.ProtocolInputs;

// Component checks for local-formation-dispatch-v1 (docs/local-rules/formation.md, "Entsenden") on a DISPOSABLE copy of a
// "-Preset hall25 -FixtureUpgradeItems -FixtureWarBooks -FixtureDispatch" clone (Formation 10, commanders 14/3/15/17/18).
// Real PostgreSQL stores (commander overlay, inventory continuation, war books) and the original protocol codec; every
// answer is decoded and checked for all schema-required fields. Two quests get fixed conditions by SQL (check setup on the
// copy) so the start/claim path does not depend on the random draw; the draw itself is checked statistically.
public static class LocalFormationDispatchComponentChecks
{
    // Simulated clock of every store in the check (commanders, war books, dispatch). Anchored in Run() at 01:00 UTC of the
    // next UTC day, so the start/claim sequence of section 6/7 (2 x TimeCost x factor, at most 2 x 6 h) never crosses 00:00 UTC
    // by accident; the day change is checked explicitly in section 8. ROK_DISPATCH_CHECK_CLOCK_UTC (ISO 8601) replaces the
    // wall clock the anchor is derived from (to show that the result does not depend on the time of day).
    private static long _now;
    private static int _checks;
    private static void Check(bool value,string why){if(!value)throw new InvalidDataException("DISPATCH_CHECK_FAILED: "+why);_checks++;Console.WriteLine("ok "+_checks+" "+why);}
    private sealed record Decoded(string Name,IReadOnlyDictionary<string,object?> Fields);
    private static IReadOnlyDictionary<string,object?>[] List(object? value)=>value is IEnumerable e and not string?e.Cast<IReadOnlyDictionary<string,object?>>().ToArray():[];
    private static int[] IntList(object? value)=>value is IEnumerable e and not string?e.Cast<object>().Select(v=>Convert.ToInt32(v,CultureInfo.InvariantCulture)).ToArray():[];
    private static int I(IReadOnlyDictionary<string,object?> d,string k)=>d.TryGetValue(k,out var v) && v is not null?Convert.ToInt32(v,CultureInfo.InvariantCulture):0;
    private static long L(IReadOnlyDictionary<string,object?> d,string k)=>d.TryGetValue(k,out var v) && v is not null?Convert.ToInt64(v,CultureInfo.InvariantCulture):0;

    public static void Run(VerifiedNativeProtocolInput input,RecoveredNativeRules recovered,string featureRules,string schemaPath)
    {
        var connection=Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION")!;
        var root=Environment.GetEnvironmentVariable("ROK_LANDING_ROOT")!;var test=Environment.GetEnvironmentVariable("ROK_RETAINED_TEST_ROOT")!;
        var commanderSettings=LocalGameRules.Current?.Commanders??throw new InvalidDataException("ROK_LOCAL_GAME_RULES with commanders required");
        var settings=LocalGameRules.Current?.Formation??throw new InvalidDataException("ROK_LOCAL_GAME_RULES with formation required");
        Dictionary<string,JsonElement>[] Table(string name)=>recovered.Input.Table(name);
        var clockText=Environment.GetEnvironmentVariable("ROK_DISPATCH_CHECK_CLOCK_UTC");
        var wall=string.IsNullOrWhiteSpace(clockText)?DateTimeOffset.UtcNow
            :DateTimeOffset.Parse(clockText,CultureInfo.InvariantCulture,DateTimeStyles.AssumeUniversal|DateTimeStyles.AdjustToUniversal);
        var anchor=(LocalWarBookStore.Day(wall.ToUnixTimeMilliseconds())+1)*86_400_000L+3_600_000L;_now=anchor;
        Console.WriteLine($"clock: wall {wall.UtcDateTime:yyyy-MM-ddTHH:mm:ssZ}{(string.IsNullOrWhiteSpace(clockText)?"":" (ROK_DISPATCH_CHECK_CLOCK_UTC)")}, "+
            $"simulated start {DateTimeOffset.FromUnixTimeMilliseconds(anchor).UtcDateTime:yyyy-MM-ddTHH:mm:ssZ}");

        // --- 1. switches ---
        Check(settings is {Enabled:true,WarBooks:true,Dispatch:true},"formation.warBooks and formation.dispatch on in the rules file");
        Check(LocalHeroKvk.KvkState==2,"heroKvk season 2 (formation open)");
        const string Base="\"enabled\":true,\"revision\":\"local-formation-v1\",\"documentation\":\"\",\"buildingType\":46,\"marchFormation\":true,\"maxSelection\":3";
        using(var plain=JsonDocument.Parse("{\"formation\":{"+Base+",\"warBooks\":true}}"))
            Check(LocalFormationSettings.Load(plain.RootElement) is {Dispatch:false,DispatchTimeFactor:1,DispatchChestPoints:LocalFormationDispatchRules.DefaultChestPoints},
                "Without the keys: dispatch off, factor 1, 5 points per chest (v1/v2 behaviour)");
        using(var on=JsonDocument.Parse("{\"formation\":{"+Base+",\"warBooks\":true,\"dispatch\":true,\"dispatchTimeFactor\":0.01,\"dispatchChestPoints\":2}}"))
            Check(LocalFormationSettings.Load(on.RootElement) is {Dispatch:true,DispatchTimeFactor:0.01,DispatchChestPoints:2},"dispatch with test factor 0.01 and 2 chest points");
        foreach(var bad in new[]{",\"dispatch\":true",",\"warBooks\":true,\"dispatchTimeFactor\":0.5",",\"warBooks\":true,\"dispatch\":true,\"dispatchTimeFactor\":0",
            ",\"warBooks\":true,\"dispatch\":true,\"dispatchTimeFactor\":2",",\"warBooks\":true,\"dispatch\":true,\"dispatchChestPoints\":0",",\"warBooks\":true,\"dispatch\":1"})
        {
            using var j=JsonDocument.Parse("{\"formation\":{"+Base+bad+"}}");var refused=false;
            try{LocalFormationSettings.Load(j.RootElement);}catch(Exception e) when(e is InvalidDataException or InvalidOperationException or FormatException){refused=true;}
            Check(refused,"Refused formation section"+bad);
        }

        // --- 2. original tables ---
        var bookRules=new LocalWarBookRules(Table);
        var rules=new LocalFormationDispatchRules(Table,bookRules);
        Check(rules.Quests.Values.Select(q=>(q.Id,q.Class,q.CondNum,q.HeroNum,q.ApCost,q.TimeCost)).OrderBy(q=>q.Id)
            .SequenceEqual(new[]{(10001,1,2,2,20.0,10800L),(10002,2,3,3,30.0,14400L),(10003,3,3,4,60.0,18000L),(10004,4,3,5,150.0,21600L)}),
            "quests_formation_dispatch_quest: 4 classes, CondNum/HeroNum/ApCost/TimeCost 3-6 h");
        Check(!rules.Open(9) && rules.Open(10) && rules.Max(10)==3 && rules.Max(12)==4 && rules.Max(25)==8 && rules.Max(9)==0,
            "buildingfunction_formation: dispatch from level 10 (UnlockFunction 2), DispatchTimes 3/4/8 at 10/12/25");
        Check(rules.Tiers.SequenceEqual(new[]{0.03,0.05,0.07,0.08}) && rules.Tier(10)==0 && rules.Tier(16)==1 && rules.Tier(21)==2 && rules.Tier(25)==3,
            "DispatchUp tiers 0.03/0.05/0.07/0.08 (levels 10/16/21/25)");
        Check(rules.Qualities.Select(q=>q.Class).SequenceEqual(new[]{4,3,2}) && rules.Qualities[0].Chances.SequenceEqual(rules.Tiers) &&
              Math.Abs(rules.Qualities[2].Chances[0]-0.75)<1e-12,"info Type 1: orange = class 4 with exactly the DispatchUp chance, purple 3, blue 2 (75 % at tier 1)");
        Check(rules.Conds.Count==46 && rules.Conds[1] is {Type:"level",Value:10,Op:">=",Count:3,Class:2} && rules.Conds[22] is {Type:"talent",Value:1,Op:"=",Count:1},
            "quests_formation_dispatch_conds: 46 rows, {hero_level,10,>=} x3, {hero_talent,1,=} x1");
        var rewardBooks=rules.Rewards.Values.Where(r=>r.OldList==0 && r.Odd>0 && r.Type==1 && r.ItemId>70_000_000).ToArray();
        Check(rewardBooks.Length>0 && rewardBooks.All(r=>rules.IsBook(r.ItemId)),"Every war-book reward row is a formation_warbook configuration ("+rewardBooks.Length+" rows)");
        Check(rules.Current(2).Any() && rules.Current(3).Any() && rules.Current(4).Any() && rules.Current(-1).Any(),"Current reward lists (OldList 0) for classes 2-4 and the chest (-1)");
        var rng=new Random(4711);int R(int max)=>rng.Next(max);
        var classes=Enumerable.Range(0,20_000).Select(_=>rules.DrawClass(10,R)).GroupBy(c=>c).ToDictionary(g=>g.Key,g=>g.Count()/20_000.0);
        Check(Math.Abs(classes.GetValueOrDefault(4)-0.03)<0.01 && Math.Abs(classes.GetValueOrDefault(3)-0.22)<0.015 && Math.Abs(classes.GetValueOrDefault(2)-0.75)<0.015,
            $"20000 quality draws at level 10: orange {classes.GetValueOrDefault(4):0.000}, purple {classes.GetValueOrDefault(3):0.000}, blue {classes.GetValueOrDefault(2):0.000}");
        foreach(var cls in new[]{2,3,4})
        {
            var conds=Enumerable.Range(0,200).Select(_=>rules.DrawConds(cls,R)).ToArray();
            Check(conds.All(c=>c.Length==3 && c.Select(id=>rules.Conds[id].Type).Distinct().Count()==3 && c.All(id=>rules.Conds[id].Class==cls)),
                $"Class {cls}: three conditions of distinct types of the class");
            var rewards=Enumerable.Range(0,500).Select(_=>rules.DrawReward(cls,_=>true,R)).ToArray();
            Check(rewards.All(r=>r.Class==cls && r.OldList==0),$"Class {cls}: rewards from the current list of the class");
        }
        var formationRulesOnly=new LocalFormationRules(recovered.Input,settings);
        var selected=new[]{1,2,3};
        bool Keep(int item)=>selected.Any(f=>formationRulesOnly.SameClass(bookRules.Books[item].Formation,f));
        var filtered=Enumerable.Range(0,2000).Select(_=>rules.DrawReward(3,Keep,R)).ToArray();
        Check(filtered.Where(r=>rules.IsBook(r.ItemId)).All(r=>Keep(r.ItemId)) && filtered.Any(r=>rules.IsBook(r.ItemId)),
            "With three selected formations: only war books of those formations (Source 3/4 'specific' list)");
        var chest=Enumerable.Range(0,500).Select(_=>rules.DrawReward(-1,_=>true,R)).ToArray();
        Check(chest.All(r=>r.Class==-1) && chest.Any(r=>r.ItemId==60019),"Chest draws Class -1 rows (Q4/Q5 war books, 60019 x100)");
        var hero=new JsonObject{["HeroId"]=3,["Level"]=40,["Awaked"]=false};
        Check(LocalFormationDispatchRules.Meets(rules.Conds[3],hero,4,new HashSet<int>{1,7,11}) && !LocalFormationDispatchRules.Meets(rules.Conds[18],hero,4,new HashSet<int>()) &&
              LocalFormationDispatchRules.Meets(rules.Conds[22],hero,4,new HashSet<int>{1,7,11}) && !LocalFormationDispatchRules.Meets(rules.Conds[23],hero,4,new HashSet<int>{1,7,11}) &&
              LocalFormationDispatchRules.Meets(rules.Conds[11],hero,4,new HashSet<int>()) && !LocalFormationDispatchRules.Meets(rules.Conds[11],hero,3,new HashSet<int>()),
            "CheckCond: level >= 30, awake, talent tree = 1 (not 2), rare >= 4 (not 3) as the client compares");
        Check(LocalFormationDispatchRules.Duration(rules.Quests[10002],1)==14400 && LocalFormationDispatchRules.Duration(rules.Quests[10002],0.01)==144 &&
              LocalFormationDispatchRules.Duration(rules.Quests[10002],1e-9)==1,"Duration = TimeCost x factor (rounded, at least 1 s)");

        // --- 3. stores ---
        var root2=Path.Combine(root,"data/native-power-catalog-20260927/tables.json");
        var retained=VerifiedRestoredDocuments.Load(Path.Combine(test,"features/scout-exploration/20261002T094651681779Z-source/after-sql.json"));
        var itemCatalog=Path.Combine(root,"data/native-hero-experience-catalog-20260927/tables.json");
        var items=NativeItemDocumentCodec.FromRecoveredSchema(input,itemCatalog,retained);
        var ddl=Environment.GetEnvironmentVariable("ROK_TRAINING_COUNT_DDL");var expression=Environment.GetEnvironmentVariable("ROK_TRAINING_COUNT_EXPRESSION");
        var countHistory=ddl is null || expression is null?null:VerifiedNativeTrainingCountHistoryAdmission.FromCoordinatorPins(ddl,expression);
        var speedups=NativeBuildingSpeedups.FromConfiguration(Environment.GetEnvironmentVariable("ROK_RECOVERY_RULE_EXTENSIONS"),items,retained,itemCatalog,recovered.CityUpgrades,recovered.Input,countHistory)
            ??throw new InvalidDataException("Configured inventory continuation required");
        var heroes=NativeHeroDocumentCodec.FromRecoveredSchema(input,root2,retained);
        var progression=new NativeHeroXpTransactionStore(connection,heroes,items,itemCatalog);
        progression.AdmitRetainedReadOnlyHistory(retained);progression.Initialize();progression.AdmitRetainedItemContinuation(speedups.Inventory);
        var commanderRules=new LocalCommanderRules(recovered.Input,commanderSettings);
        LocalCommanderStore.InitializeSchema(connection);LocalFormationStore.InitializeSchema(connection);LocalWarBookStore.InitializeSchema(connection);
        LocalFormationDispatchStore.InitializeSchema(connection);
        var technique=NativeTechniqueResearch.FromConfiguration(Environment.GetEnvironmentVariable("ROK_RECOVERY_RULE_EXTENSIONS"),recovered.Input);
        var formationRules=new LocalFormationRules(recovered.Input,settings){WarBookPower=bookRules.Power};
        var power=NativePowerStore.FromRecoveredOriginalInputs(connection,root2,featureRules,recovered,technique);power.Commanders=commanderRules;power.Formation=formationRules;
        using var commanders=new LocalCommanderStore(connection,commanderRules,speedups,heroes,power,max=>0,()=>_now);
        using var store=new LocalFormationStore(connection,formationRules);
        using var books=new LocalWarBookStore(connection,bookRules,formationRules,commanders,R,()=>_now);
        var dispatch=new LocalFormationDispatchStore(connection,rules,books,settings);
        var protocol=new VersionedProtocolAdapter(input);
        double ap=1000;
        var wire=new LocalFormationWire(protocol,store,commanders,books,null,dispatch){SpendActionPoints=(_,_,_,cost)=>{if(ap<cost)return false;ap-=cost;return true;}};
        var required=Required.Load(schemaPath,out var apiMessages);

        using var db=new NpgsqlConnection(connection);db.Open();
        object? Sql(string sql,params object[] values){using var c=new NpgsqlCommand(sql,db);foreach(var v in values)c.Parameters.AddWithValue(v);var r=c.ExecuteScalar();return r is DBNull?null:r;}
        long Item(int id)=>Sql("SELECT item_count FROM native_item_state WHERE character_id=1 AND item_id=$1",id) as long? ?? 0;
        long Books(int cfg)=>Convert.ToInt64(Sql("SELECT count(*) FROM local_war_books WHERE character_id=1 AND cfg_id=$1",cfg),CultureInfo.InvariantCulture);
        JsonArray Stored()=>JsonNode.Parse((string)Sql("SELECT quests::text FROM local_formation_dispatch WHERE character_id=1")!)!.AsArray();
        int StoredInt(string column)=>Convert.ToInt32(Sql($"SELECT {column} FROM local_formation_dispatch WHERE character_id=1"),CultureInfo.InvariantCulture);
        VersionedProtocolAdapter.GatewayFrame Req(string api,Dictionary<string,object?>? fields=null)
        {
            if(apiMessages[api] is null)return new(protocol.ApiId(api),api,new Dictionary<string,object?>());
            if(!protocol.TryDecodeFrame(protocol.Frame(api,fields??new()),out var frame,out _) || frame is null)throw new InvalidDataException("Request did not round-trip: "+api);
            return frame with{Fields=frame.Fields??new Dictionary<string,object?>()};
        }
        List<Decoded> Decode(byte[]? bytes,string context)
        {
            var list=new List<Decoded>();if(bytes is null)return list;
            for(var offset=0;offset<bytes.Length;)
            {
                if(!protocol.TryDecodeFrame(bytes.AsSpan(offset),out var frame,out var used) || frame is null || used<=0)throw new InvalidDataException("Undecodable frame "+context);
                var d=new Decoded(frame.ApiName??"",frame.Fields??new Dictionary<string,object?>());
                if(apiMessages.GetValueOrDefault(d.Name) is { } message)
                {
                    var missing=required.Missing(message,d.Fields);
                    if(missing.Count>0)throw new InvalidDataException($"DISPATCH_CHECK_FAILED required-fields {context} {d.Name}: {string.Join(",",missing)}");
                }
                list.Add(d);offset+=used;
            }
            return list;
        }
        bool Comm(Decoded d,int api,int code)=>d.Name=="ApiCommAck" && Convert.ToInt32(d.Fields["Api"])==api && Convert.ToInt32(d.Fields["Code"])==code;
        var keyCounter=0;
        List<Decoded> Do(VersionedProtocolAdapter.GatewayFrame request,string why)
        {
            var (denial,result)=wire.ExecuteFor(request,1,1,"dispatch-check-"+(++keyCounter)+"-"+Guid.NewGuid().ToString("N"),2);
            return Decode(denial??wire.Success(request,result!),why);
        }
        string Snapshot()=>(string)Sql("""
            SELECT jsonb_build_object('heroes',(SELECT jsonb_agg(to_jsonb(t) ORDER BY character_id,hero_id) FROM local_commander_heroes t),
              'books',(SELECT jsonb_agg(to_jsonb(t) ORDER BY character_id,id) FROM local_war_books t),
              'dispatch',(SELECT jsonb_agg(to_jsonb(t) ORDER BY character_id) FROM local_formation_dispatch t),
              'items',(SELECT jsonb_agg(to_jsonb(t) ORDER BY character_id,item_id) FROM native_item_state t))::text
            """)!;
        void Denied(VersionedProtocolAdapter.GatewayFrame request,int code,string why)
        {
            var before=Snapshot();var apBefore=ap;var got=Do(request,why);
            Check(got.Count==1 && Comm(got[0],request.ApiId,code),why+" -> CommAck "+code+" ["+string.Join(",",got.Select(g=>g.Name+(g.Name=="ApiCommAck"?":"+g.Fields["Code"]:"")))+"]");
            Check(Snapshot()==before && ap==apBefore,why+": no change");
        }
        Decoded Detail(string why)=>Decode(wire.ReadFor(Req("ApiFormationDispatchDetailReq"),1,1,2),why).Single();
        VersionedProtocolAdapter.GatewayFrame Start(int quest,int cfg,params int[] heroIds)=>Req("ApiFormationDispatchQuestStartReq",new(){["Quests"]=new object[]{
            new Dictionary<string,object?>{["QuestId"]=quest,["CfgId"]=cfg,["HeroList"]=heroIds.Cast<object>().ToArray()}},["OneClick"]=false});
        VersionedProtocolAdapter.GatewayFrame Claim(int quest)=>Req("ApiFormationDispatchQuestRewardReq",new(){["QuestId"]=quest});

        // --- 4. fixture (New-TestDatabase -FixtureDispatch) ---
        var level=Convert.ToInt32(Sql("SELECT coalesce(max(level),0) FROM buildings WHERE character_id=1 AND kind='46'"),CultureInfo.InvariantCulture);
        Check(level>=10,"Character 1 owns the Formation building at level "+level+" (>= 10, -FixtureDispatch)");
        JsonObject Doc(int h)=>JsonNode.Parse((string)(Sql("SELECT message::text FROM local_commander_heroes WHERE character_id=1 AND hero_id=$1",h)??
            Sql("SELECT message::text FROM native_hero_state WHERE character_id=1 AND hero_id=$1",h)??throw new InvalidDataException("DISPATCH_CHECK_FAILED: fixture hero "+h+" absent")))!.AsObject();
        Check(MultiplayerFixture.DispatchFixtureHeroes.All(h=>LocalCommanderRules.Int(Doc(h),"Level")>=40) && Doc(MultiplayerFixture.DispatchAwakenedHero)["Awaked"]!.GetValue<bool>(),
            "Fixture commanders 14/3/15/17/18 at level 40, 14 awakened");
        Check(Convert.ToInt64(Sql("SELECT count(*) FROM local_commander_ops WHERE character_id=1 AND operation_key='explicit-dispatch-fixture-items'"),CultureInfo.InvariantCulture)==1,
            "Dispatch AP items booked as explicit test allocation");
        Sql("DELETE FROM local_formation_dispatch WHERE character_id=1"); // fresh state on the disposable copy

        // --- 5. quest list ---
        var first=Detail("detail");
        var detail=(IReadOnlyDictionary<string,object?>)first.Fields["Detail"]!;var quests=List(detail["Dispatches"]);
        var max=rules.Max(level);
        Check(first.Name=="ApiFormationDispatchDetailNtf" && first.Fields["Open"] is true && I(detail,"DispatchMax")==max && I(detail,"DispatchDone")==0 &&
              quests.Length==max+LocalFormationDispatchRules.ExtraQuests,$"DetailNtf: open, DispatchMax {max}, {quests.Length} open quests (max + 2)");
        Check(L(detail,"NextRefreshS")==(LocalWarBookStore.Day(_now)+1)*86_400 && I(detail,"OneGiftPoint")==settings.DispatchChestPoints && I(detail,"GiftPoint")==0,
            "NextRefreshS = next 00:00 UTC (s), OneGiftPoint from the rules file, GiftPoint 0");
        Check(quests.All(q=>I(q,"St")==0 && rules.Quests.ContainsKey(I(q,"CfgId")) && IntList(q.GetValueOrDefault("HeroCond")).Length==3 &&
              rules.Rewards[I(q,"DRewardId")].Class==rules.Quests[I(q,"CfgId")].Class && rules.Titles.Contains(I(q,"DTextId")) &&
              L(q,"Duration")==LocalFormationDispatchRules.Duration(rules.Quests[I(q,"CfgId")],settings.DispatchTimeFactor)),
            "Every quest: St 0, CfgId of a class, 3 conditions, reward row of its class, title, Duration = TimeCost x factor");
        var again=Detail("detail-again");
        Check(List(((IReadOnlyDictionary<string,object?>)again.Fields["Detail"]!)["Dispatches"]).Select(q=>I(q,"QuestId")).SequenceEqual(quests.Select(q=>I(q,"QuestId"))),
            "Second read: same quests (stored, not regenerated)");
        var restarted=new LocalFormationDispatchStore(connection,rules,books,settings);
        Check(new LocalFormationWire(protocol,store,commanders,books,null,restarted).ReadFor(Req("ApiFormationDispatchDetailReq"),1,1,2).SequenceEqual(wire.ReadFor(Req("ApiFormationDispatchDetailReq"),1,1,2)),
            "New store instance (restart) delivers the same list");
        Check(Decode(wire.ReadFor(Req("ApiFormationDispatchDetailReq"),1,1,1),"season1").Single().Fields["Open"] is false,"heroKvk season 1: Open=false (closed as before)");

        // Check setup on the copy: quest A (class 2: level >= 10 x3, rare >= 4 x3, talent tree 1 x1), quest B (class 2: rare >= 4 x1,
        // awake x1, talent tree 3 x1). Other quests stay as drawn.
        var qa=I(quests[0],"QuestId");var qb=I(quests[1],"QuestId");
        var stored=Stored();
        foreach(var q in stored.Select(n=>n!.AsObject()))
        {
            if(q["QuestId"]!.GetValue<int>()==qa){q["CfgId"]=10002;q["HeroCond"]=new JsonArray(1,13,22);q["DRewardId"]=rules.Current(2).First(r=>rules.IsBook(r.ItemId)).Id;}
            if(q["QuestId"]!.GetValue<int>()==qb){q["CfgId"]=10002;q["HeroCond"]=new JsonArray(11,18,24);q["DRewardId"]=rules.Current(2).First(r=>r.ItemId==60019).Id;}
        }
        Sql("UPDATE local_formation_dispatch SET quests=$1::jsonb WHERE character_id=1",stored.ToJsonString());

        // --- 6. start ---
        Denied(Start(999_999,10002,3,14,15),LocalFormationDispatchRules.BadQuestId,"Unknown quest");
        Denied(Start(qa,10003,3,14,15),LocalFormationDispatchRules.BadQuestId,"Wrong CfgId");
        Denied(Start(qa,10002,3,14,15,17),LocalFormationDispatchRules.HeroNotMatch,"Four commanders for HeroNum 3");
        Denied(Start(qa,10002,15,17,18),LocalFormationDispatchRules.HeroNotMatch,"No commander with talent tree 1 (condition 22)");
        Denied(Start(qa,10002,3,14,999),LocalFormationRules.HeroNotFound,"Foreign commander");
        ap=10;Denied(Start(qa,10002,3,14,15),LocalFormationDispatchRules.PveApNotEnough,"30 AP needed, 10 left");ap=1000;
        var started=Do(Start(qa,10002,3,14,15),"start");
        var startNtf=started.FirstOrDefault(f=>f.Name=="ApiFormationDispatchDetailNtf");
        Check(started.Select(f=>f.Name).SequenceEqual(new[]{"ApiFormationDispatchDetailNtf","ApiCommAck"}) && Comm(started[^1],4032,1) && ap==970 &&
              IntList(startNtf!.Fields.GetValueOrDefault("ActionQuestId")).SequenceEqual(new[]{qa}),"Start: DetailNtf (ActionQuestId = quest) + CommAck OK, 30 AP");
        var running=List(((IReadOnlyDictionary<string,object?>)startNtf.Fields["Detail"]!)["Dispatches"]).Single(q=>I(q,"QuestId")==qa);
        Check(I(running,"St")==1 && L(running,"StartS")==_now/1000 && IntList(running.GetValueOrDefault("Heroes")).SequenceEqual(new[]{3,14,15}) &&
              I((IReadOnlyDictionary<string,object?>)startNtf.Fields["Detail"]!,"DispatchDone")==1,"Quest in progress: St 1, StartS now, Heroes, DispatchDone 1");
        Denied(Start(qb,10002,14,17),LocalFormationDispatchRules.HeroRepeat,"Commander 14 already dispatched");
        Denied(Start(qb,10002,17,18),LocalFormationDispatchRules.HeroNotMatch,"No awakened commander among 17/18 (condition 18)");
        Denied(Claim(qa),LocalFormationDispatchRules.QuestInProgress,"Claim before the duration passed");
        Denied(Claim(qb),LocalFormationDispatchRules.QuestStatusError,"Claim of a quest that was not started");
        Denied(Claim(LocalFormationDispatchRules.ChestQuestId),LocalFormationDispatchRules.QuestStatusError,"Chest with 0 points");
        Check(Convert.ToInt64(Sql("SELECT count(*) FROM local_commander_ops WHERE character_id=1 AND operation='formation-dispatch-start'"),CultureInfo.InvariantCulture)==1,
            "Start booked once in local_commander_ops");

        // --- 7. claim ---
        _now+=L(running,"Duration")*1000+1000;
        Check(LocalWarBookStore.Day(_now)==LocalWarBookStore.Day(anchor),"Claim A on the start day (no 00:00 UTC in between; day change checked in section 8)");
        var row=rules.Rewards[(int)Stored().Single(q=>q!["QuestId"]!.GetValue<int>()==qa)!["DRewardId"]!.GetValue<int>()];
        var bookCount=Books(row.ItemId);
        var claimed=Do(Claim(qa),"claim");
        var ack=claimed[^1];var claimNtf=claimed.Single(f=>f.Name=="ApiFormationDispatchDetailNtf");
        Check(claimed.Select(f=>f.Name).SequenceEqual(new[]{"ApiWarBooksUpdateNtf","ApiFormationDispatchDetailNtf","ApiFormationDispatchQuestRewardAck"}) &&
              IntList(ack.Fields["QuestId"]).SequenceEqual(new[]{qa}) && List(ack.Fields.GetValueOrDefault("Books")).Length==row.ItemNum && Books(row.ItemId)==bookCount+row.ItemNum,
            $"Claim: WarBooksUpdateNtf, DetailNtf, RewardAck with the shown war book {row.ItemId} x{row.ItemNum} (row {row.Id})");
        Check(List(((IReadOnlyDictionary<string,object?>)claimNtf.Fields["Detail"]!)["Dispatches"]).Single(q=>I(q,"QuestId")==qa) is var done && I(done,"St")==3 &&
              IntList(claimNtf.Fields.GetValueOrDefault("ActionQuestId")).SequenceEqual(new[]{qa}) && I((IReadOnlyDictionary<string,object?>)claimNtf.Fields["Detail"]!,"GiftPoint")==1,
            "DetailNtf: quest St 3 (removed by HandleDispatchDetail), GiftPoint 1");
        Check(Stored().All(q=>q!["QuestId"]!.GetValue<int>()!=qa) && StoredInt("gift_point")==1,"Finished quest removed from storage, point stored");
        Denied(Claim(qa),LocalFormationDispatchRules.BadQuestId,"Claim twice");
        var startB=Do(Start(qb,10002,14,18),"start-b");
        Check(Comm(startB[^1],4032,1) && ap==940,"Commander 14 free again: quest B with 14 (awakened) + 18 (talent tree 3), 30 AP");
        _now+=L(List(((IReadOnlyDictionary<string,object?>)startB[0].Fields["Detail"]!)["Dispatches"]).Single(q=>I(q,"QuestId")==qb),"Duration")*1000+1000;
        Check(LocalWarBookStore.Day(_now)==LocalWarBookStore.Day(anchor),"Claim B and chest on the start day");
        Sql("UPDATE local_formation_dispatch SET gift_point=$1 WHERE character_id=1",settings.DispatchChestPoints); // check setup: chest full
        Denied(Claim(qb),LocalFormationDispatchRules.QuestStatusError,"Claim while the chest is full (BOX_FULL_NOTICE)");
        var chestBefore=Snapshot();
        var opened=Do(Claim(LocalFormationDispatchRules.ChestQuestId),"chest");
        Check(opened[^1].Name=="ApiFormationDispatchQuestRewardAck" && IntList(opened[^1].Fields["QuestId"]).SequenceEqual(new[]{-1}) && StoredInt("gift_point")==0 &&
              Snapshot()!=chestBefore && List(opened[^1].Fields.GetValueOrDefault("Books")).Length+List(opened[^1].Fields.GetValueOrDefault("Loots")).Length>=1,"Chest (QuestId -1): reward of a Class -1 row, points - OneGiftPoint");
        var coins=Item(60019);
        var claimB=Do(Claim(qb),"claim-b");
        Check(claimB.Select(f=>f.Name).SequenceEqual(new[]{"ApiFormationDispatchDetailNtf","ApiFormationDispatchQuestRewardAck"}) && Item(60019)==coins+rules.Rewards[I(List(claimB[0].Fields["Detail"] is IReadOnlyDictionary<string,object?> dd?dd["Dispatches"]:null).Single(q=>I(q,"QuestId")==qb),"DRewardId")].ItemNum &&
              List(claimB[^1].Fields.GetValueOrDefault("Loots")).Single() is var loot && I(loot,"SubType")==60019,"Item reward: 60019 booked, Loot in the RewardAck (no war-book update)");

        // --- 8. limits, day change, restart ---
        Sql("UPDATE local_formation_dispatch SET done=$1 WHERE character_id=1",max);
        var open=Stored().Select(n=>n!.AsObject()).First(q=>q["St"]!.GetValue<int>()==0);
        Denied(Start(open["QuestId"]!.GetValue<int>(),open["CfgId"]!.GetValue<int>(),3),LocalFormationDispatchRules.QuestCreditsOut,"No dispatch left today (QuestCreditsOut, client LC_FORMATION_DISPATCH_NOTICE_TIMESOUT)");
        Sql("UPDATE local_formation_dispatch SET done=0 WHERE character_id=1");
        var keep=Stored().Select(n=>n!.AsObject()).First(q=>q["St"]!.GetValue<int>()==0);
        // Start one drawn quest with all five commanders if its conditions allow (otherwise just check the day change).
        var dayBefore=Stored().Select(q=>q!["QuestId"]!.GetValue<int>()).ToHashSet();
        Sql("UPDATE local_formation_dispatch SET quests=jsonb_set(quests,'{0,St}','1') WHERE character_id=1"); // check setup: one quest in progress
        var progressId=Stored()[0]!["QuestId"]!.GetValue<int>();
        _now+=86_400_000;
        var nextDay=Detail("next-day");var nd=(IReadOnlyDictionary<string,object?>)nextDay.Fields["Detail"]!;var ndq=List(nd["Dispatches"]);
        Check(I(nd,"DispatchDone")==0 && ndq.Any(q=>I(q,"QuestId")==progressId && I(q,"St")==1) &&
              ndq.Where(q=>I(q,"St")==0).All(q=>!dayBefore.Contains(I(q,"QuestId"))) && ndq.Count(q=>I(q,"St")==0)==max+LocalFormationDispatchRules.ExtraQuests,
            "00:00 UTC: open quests replaced by new ones, started quest kept, DispatchDone 0");
        var restartedWire=new LocalFormationWire(protocol,store,commanders,books,null,new LocalFormationDispatchStore(connection,rules,books,settings));
        Check(restartedWire.ReadFor(Req("ApiFormationDispatchDetailReq"),1,1,2).SequenceEqual(wire.ReadFor(Req("ApiFormationDispatchDetailReq"),1,1,2)),"Restart after the day change: same list");
        Check(Convert.ToInt64(Sql("SELECT count(*) FROM local_commander_ops WHERE character_id=1 AND operation='formation-dispatch-reward'"),CultureInfo.InvariantCulture)==3,
            "Three claims (2 quests + chest) booked in local_commander_ops");
        Check(wire.ClientSwitches.Contains("formation_dispatch_visit_enable"),"Login switch formation_dispatch_visit_enable sent with dispatch (FormationDispatchHandler.IsEnable)");
        Check(wire.IsRefused("ApiFormationDispatchQuestCancelReq") && Decode(wire.Refuse(Req("ApiFormationDispatchQuestCancelReq",new(){["QuestId"]=keep["QuestId"]!.GetValue<int>()})),"cancel").Single() is var cancel &&
              Comm(cancel,4933,8),"Cancel (not sent by the client) refused with 8");

        // Claim across 00:00 UTC: the running quest finished before midnight and is claimed after it, with no read in between,
        // so the claim itself rolls the day. Started quests survive the refresh; the reply is a full list (ActionQuestId and
        // NewQuestId empty), in which the claimed quest has St 3 and is dropped by HandleDispatchDetail ("St != 3").
        var nextMidnight=(LocalWarBookStore.Day(_now)+1)*86_400_000L;
        var rollIndex=Stored().Select(n=>n!.AsObject()).ToList().FindIndex(q=>q["QuestId"]!.GetValue<int>()==progressId);
        var rollDuration=Stored()[rollIndex]!["Duration"]!.GetValue<long>();
        Sql($"UPDATE local_formation_dispatch SET quests=jsonb_set(quests,'{{{rollIndex},StartS}}',to_jsonb($1::bigint)) WHERE character_id=1",
            nextMidnight/1000-rollDuration-60); // check setup: started so that it finished one minute before 00:00 UTC
        var openBeforeRoll=Stored().Where(q=>q!["St"]!.GetValue<int>()==0).Select(q=>q!["QuestId"]!.GetValue<int>()).ToHashSet();
        var giftBeforeRoll=StoredInt("gift_point");
        _now=nextMidnight+60_000;
        var rollClaim=Do(Claim(progressId),"claim-rollover");
        var rollNtf=rollClaim.Single(f=>f.Name=="ApiFormationDispatchDetailNtf");var rollDetail=(IReadOnlyDictionary<string,object?>)rollNtf.Fields["Detail"]!;
        var rollList=List(rollDetail["Dispatches"]);
        Check(rollClaim[^1].Name=="ApiFormationDispatchQuestRewardAck" && IntList(rollClaim[^1].Fields["QuestId"]).SequenceEqual(new[]{progressId}) &&
              IntList(rollNtf.Fields.GetValueOrDefault("ActionQuestId")).Length==0 && IntList(rollNtf.Fields.GetValueOrDefault("NewQuestId")).Length==0,
            "Claim across 00:00 UTC: RewardAck, DetailNtf as full list (ActionQuestId and NewQuestId empty)");
        Check(rollList.Single(q=>I(q,"QuestId")==progressId) is var rolledQuest && I(rolledQuest,"St")==3 && I(rollDetail,"GiftPoint")==giftBeforeRoll+1 &&
              I(rollDetail,"DispatchDone")==0 && L(rollDetail,"NextRefreshS")==nextMidnight/1000+86_400 &&
              rollList.Where(q=>I(q,"St")==0).All(q=>!openBeforeRoll.Contains(I(q,"QuestId"))) && rollList.Count(q=>I(q,"St")==0)==max+LocalFormationDispatchRules.ExtraQuests,
            "Claim across 00:00 UTC: claimed quest St 3 in the list, point +1, DispatchDone 0, open quests replaced, NextRefreshS next day");
        Check(Stored().All(q=>q!["QuestId"]!.GetValue<int>()!=progressId) && StoredInt("gift_point")==giftBeforeRoll+1,
            "Claim across 00:00 UTC: quest removed from storage, point stored");

        // --- 9. rule off ---
        var off=new LocalFormationWire(protocol,store,commanders,books);
        Check(off.IsRefused("ApiFormationDispatchQuestStartReq") && !off.IsCommand("ApiFormationDispatchQuestRewardReq") && off.ClientSwitches.Count==0 &&
              Decode(off.ReadFor(Req("ApiFormationDispatchDetailReq"),1,1,2),"off").Single().Fields["Open"] is false,
            "formation.dispatch off: Open=false, start/claim refused (8), no switch (behaviour before)");
        Console.WriteLine("DISPATCH_CHECKS_PASSED "+_checks);
    }

    private sealed class Required
    {
        private readonly Dictionary<string,List<(string Name,string Type,string Label)>> _messages=new(StringComparer.Ordinal);
        public static Required Load(string path,out Dictionary<string,string?> apiMessages)
        {
            var r=new Required();
            using var doc=JsonDocument.Parse(File.ReadAllBytes(path));
            foreach(var m in doc.RootElement.GetProperty("messages").EnumerateObject())
                r._messages[m.Name]=m.Value.EnumerateArray().Select(f=>(f.GetProperty("name").GetString()!,f.GetProperty("type").GetString()!,f.GetProperty("label").GetString()!)).ToList();
            apiMessages=doc.RootElement.GetProperty("apiMessages").EnumerateObject().ToDictionary(p=>p.Name,p=>p.Value.ValueKind==JsonValueKind.String?p.Value.GetString():null);
            return r;
        }
        public List<string> Missing(string message,IReadOnlyDictionary<string,object?> values,string prefix="")
        {
            var missing=new List<string>();
            if(!_messages.TryGetValue(message,out var fields))return missing;
            foreach(var (name,type,label) in fields)
            {
                var present=values.TryGetValue(name,out var v) && v is not null;
                if(label=="required" && !present){missing.Add(prefix+name);continue;}
                if(!present || !type.StartsWith('.') || !_messages.ContainsKey(type[1..]))continue;
                if(v is IReadOnlyDictionary<string,object?> one)missing.AddRange(Missing(type[1..],one,prefix+name+"."));
                else if(v is IEnumerable many and not string)
                    foreach(var item in many.OfType<IReadOnlyDictionary<string,object?>>())missing.AddRange(Missing(type[1..],item,prefix+name+"[]."));
            }
            return missing;
        }
    }
}
