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

// Component checks for local-warbooks-v1, local-formation-combat-v1 and local-hero-travel-v1 (docs/local-rules/formation.md)
// on a DISPOSABLE copy of a "-Preset hall25 -FixtureUpgradeItems -FixtureWarBooks" clone (without -FixtureWarBooks the
// check grants the same marked test allocation itself). Real PostgreSQL stores (commander overlay, inventory continuation,
// power) and the original protocol codec; every answer is decoded and checked for all schema-required fields.
public static class LocalWarBookComponentChecks
{
    private static readonly long _now=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    private static int _checks;
    private static void Check(bool value,string why){if(!value)throw new InvalidDataException("WARBOOK_CHECK_FAILED: "+why);_checks++;Console.WriteLine("ok "+_checks+" "+why);}
    private sealed record Decoded(string Name,IReadOnlyDictionary<string,object?> Fields);

    public static void Run(VerifiedNativeProtocolInput input,RecoveredNativeRules recovered,string featureRules,string schemaPath)
    {
        var connection=Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION")!;
        var root=Environment.GetEnvironmentVariable("ROK_LANDING_ROOT")!;var test=Environment.GetEnvironmentVariable("ROK_RETAINED_TEST_ROOT")!;
        var commanderSettings=LocalGameRules.Current?.Commanders??throw new InvalidDataException("ROK_LOCAL_GAME_RULES with commanders required");
        var formationSettings=LocalGameRules.Current?.Formation??throw new InvalidDataException("ROK_LOCAL_GAME_RULES with formation required");
        Dictionary<string,JsonElement>[] Table(string name)=>recovered.Input.Table(name);

        // --- 1. switches ---
        Check(formationSettings is {Enabled:true,WarBooks:true,CombatBonus:true,Travel:true,WarBookUpgrades:true},"formation.warBooks/combatBonus/travel/warBookUpgrades on in the rules file");
        Check(LocalHeroKvk.KvkState==2,"heroKvk season 2 (formation open)");
        const string Base="\"enabled\":true,\"revision\":\"local-formation-v1\",\"documentation\":\"\",\"buildingType\":46,\"marchFormation\":true,\"maxSelection\":3";
        using(var plain=JsonDocument.Parse("{\"formation\":{"+Base+"}}"))
            Check(LocalFormationSettings.Load(plain.RootElement) is {WarBooks:false,CombatBonus:false,Travel:false},"Without the optional keys: war books, battle bonus, travel off (v1 behaviour)");
        using(var bonusOnly=JsonDocument.Parse("{\"formation\":{"+Base+",\"combatBonus\":true}}"))
            Check(LocalFormationSettings.Load(bonusOnly.RootElement) is {WarBooks:false,CombatBonus:true},"combatBonus alone is allowed (formation bonus without war books)");
        foreach(var bad in new[]{"{\"formation\":{"+Base+",\"travel\":true}}","{\"formation\":{"+Base+",\"warBookUpgrades\":true}}","{\"formation\":{"+Base+",\"dispatch\":true}}","{\"formation\":{"+Base+",\"warBooks\":1}}"})
        {using var j=JsonDocument.Parse(bad);var refused=false;try{LocalFormationSettings.Load(j.RootElement);}catch(Exception e) when(e is InvalidDataException or InvalidOperationException){refused=true;}Check(refused,"Refused formation section "+bad);}

        // --- 2. original war-book tables ---
        var rules=new LocalWarBookRules(Table);
        Check(rules.Books.Count==793 && rules.Books.Values.Count(b=>b.Quality==5)==440 && rules.Books.Values.All(b=>b.Type is >=1 and <=4),"formation_warbook: 793 configurations, 4 slots, quality 3..5");
        Check(rules.Books[74101001] is {Type:1,Formation:1,Quality:4,Power:1200,Affixes:1,Class:74101} && rules.Books[75101002].Affixes==2 && rules.Books[73101010].Affixes==0,
            "74101001: book slot, Bogenformation, quality 4, Power 1200, one inscription (last digit of the ID)");
        Check(rules.Shop.Select(g=>(g.Id,g.ItemId,g.CostItem,g.CostCount,g.LimitNum)).SequenceEqual(new[]{(1,62043,60001,20L,2),(2,62044,60001,5L,20),(3,60019,60001,1L,20),(4,60031,60001,30L,30)}),
            "formation_warbook_normal_shop: 62043/62044/60019/60031 for 60001 (20/5/1/30), daily limits 2/20/20/30");
        Check(rules.RerandomLimit==10 && rules.LockCost1==3 && rules.LockCost2==5 && rules.RerandomItemQuality4==60032 && rules.RerandomItemQuality5==60031 && rules.StockLimit==2000,
            "formation_const: refine limit 10, lock costs 3/5, items 60032 (quality 4) / 60031 (quality 5), stock 2000");
        var gacha=Table("formation_gacha").ToDictionary(r=>r["ID"].GetInt32(),r=>(Type:r["BuffType"].GetInt32(),Val:r["BuffVal"].GetDouble(),Pool:r["PoolId"].GetInt32()));
        var rng=new Random(4711);int R(int max)=>rng.Next(max);
        var made=rules.Create(74101001,7,R);
        var madeBuffs=made["Buffs"]!.AsArray();var madeIds=made["BuffIds"]!.AsArray().Select(i=>i!.GetValue<int>()).ToArray();
        Check((string)made["Id"]! =="74101001_7" && madeBuffs.Count==3 && madeIds.Length==3 && made["Affixs"]!.AsArray().Count==1,"New book: Id cfg_order, three attributes, one inscription");
        Check(madeIds.Select((id,i)=>gacha[id].Type==madeBuffs[i]!["Type"]!.GetValue<int>() && gacha[id].Val==madeBuffs[i]!["Val"]!.GetValue<double>()).All(x=>x),
            "Every attribute is the formation_gacha row named by BuffIds");
        var b1=rules.Books[74101001];
        int[] SlotPools(int s)=>Enumerable.Range(1,9).Where(k=>b1.Odds[k-1]>0).Select(k=>k==1?b1.BasePools[s-1]:b1.VariantPools[k-2][s-1]).ToArray();
        Check(madeIds.Select((id,i)=>SlotPools(i+1).Contains(gacha[id].Pool)).All(x=>x),"Attribute slot s draws from BuffPool<s> or BuffPool<k>_<s> (k with BuffPool<k>_Odd > 0)");
        var fixedBook=rules.Create(74101002,1,R);
        Check(fixedBook["Buffs"]!.AsArray().Select(b=>(b!["Type"]!.GetValue<int>(),b["Val"]!.GetValue<double>())).SequenceEqual(new[]{(3001,0.016),(4002,0.012),(5003,0.015)}),
            "74101002 (only BuffPool1..3 with odds): fixed attributes 3001 1.6 %, 4002 1.2 %, 5003 1.5 %");
        var locked=made.DeepClone().AsObject();locked["LockAttr0"]=true;
        var (rerolled,rerolledIds)=rules.Reroll(locked,R);
        Check(rerolled.Count==3 && JsonNode.DeepEquals(rerolled[0],madeBuffs[0]) && rerolledIds[0]!.GetValue<int>()==madeIds[0],"Refine keeps a locked attribute (slot 1)");
        Check(rules.RerollCost(made)==(60032,1) && rules.RerollCost(locked)==(60032,3),"Refine cost quality 4: 60032 x1, one lock x3");
        locked["LockAttr1"]=true;Check(rules.RerollCost(locked)==(60032,5),"Two locks x5");
        locked["LockAttr2"]=true;Check(Throws(()=>rules.RerollCost(locked),LocalWarBookRules.AttrLimit),"Three locks -> WarBookAttrLimit 7047");
        Check(Throws(()=>rules.RerollCost(rules.Create(73101000,1,R)),LocalWarBookRules.WarBookNotSuit),"Quality 3 cannot be refined (GetReRandItemId nil) -> 7030");
        Check(rules.RecycleLoot(made).Single()==new LocalLoot(2,60001,4) && rules.RecycleLoot(rules.Create(73101000,1,R)).Single()==new LocalLoot(2,60001,1) &&
              rules.RecycleLoot(rules.Create(75101001,1,R)).Single()==new LocalLoot(2,60000,2),"formation_recycle: Q4+1 inscription 60001x4, Q3 60001x1, Q5+1 60000x2");
        Check(MultiplayerFixture.WarBookRestFixtureBooks.All(cfg=>Enumerable.Range(0,40).All(n=>rules.CreateWithExclusiveAffix(cfg,n+1,k=>(n*7+3)%k)["Affixs"]!.AsArray()
                  .Any(a=>rules.Affixes[a!.GetValue<int>()].Type==1))),"Rest fixture books always carry a formation-bound (Type 1) affix (converter list)");
        var travelRules=new LocalHeroTravelRules(Table);
        Check(travelRules.Times(1)==5 && travelRules.Times(2)==6 && travelRules.Times(10)==13 && travelRules.Times(25)==20 && travelRules.ApCost==20,
            "Hero travel: TravelTimes 5/6/13/20 (levels 1/2/10/25, max_times 20), 20 AP each");
        Check(Math.Abs(travelRules.Categories.Sum(c=>c.Probability)-1)<1e-9 && travelRules.Categories[0].Groups.SequenceEqual(new[]{236,237}),"Travel categories gacha_GachaInfo type 4 (sum 100 %), legendary groups 236+237");
        var draws=Enumerable.Range(0,3000).Select(_=>travelRules.Roll(R)).ToArray();
        Check(draws.All(d=>rules.IsWarBook(d.ItemId) || d.ItemId==60019) && draws.Any(d=>d.ItemId==60019) && draws.Any(d=>rules.IsWarBook(d.ItemId) && rules.Books[d.ItemId].Quality==5),
            "3000 travel draws: only war books of gacha 10 and 60019 x15, all categories reachable");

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
        LocalCommanderStore.InitializeSchema(connection);LocalFormationStore.InitializeSchema(connection);LocalWarBookStore.InitializeSchema(connection);LocalHeroTravelStore.InitializeSchema(connection);
        var technique=NativeTechniqueResearch.FromConfiguration(Environment.GetEnvironmentVariable("ROK_RECOVERY_RULE_EXTENSIONS"),recovered.Input);
        var formationRules=new LocalFormationRules(recovered.Input,formationSettings){WarBookPower=rules.Power};
        var power=NativePowerStore.FromRecoveredOriginalInputs(connection,root2,featureRules,recovered,technique);power.Commanders=commanderRules;power.Formation=formationRules;
        using var commanders=new LocalCommanderStore(connection,commanderRules,speedups,heroes,power,max=>0,()=>_now);
        using var store=new LocalFormationStore(connection,formationRules);
        using var books=new LocalWarBookStore(connection,rules,formationRules,commanders,R,()=>_now);
        var travel=new LocalHeroTravelStore(travelRules,books);
        var protocol=new VersionedProtocolAdapter(input);
        double ap=100;
        var wire=new LocalFormationWire(protocol,store,commanders,books,travel){SpendActionPoints=(_,_,_,cost)=>{if(ap<cost)return false;ap-=cost;return true;}};
        var commanderWire=new LocalCommanderWire(protocol,commanders);
        var required=Required.Load(schemaPath,out var apiMessages);

        using var db=new NpgsqlConnection(connection);db.Open();
        object? Sql(string sql,params object[] values){using var c=new NpgsqlCommand(sql,db);foreach(var v in values)c.Parameters.AddWithValue(v);var r=c.ExecuteScalar();return r is DBNull?null:r;}
        long Item(int id)=>Sql("SELECT item_count FROM native_item_state WHERE character_id=1 AND item_id=$1",id) as long? ?? 0;
        long Books()=>Convert.ToInt64(Sql("SELECT count(*) FROM local_war_books WHERE character_id=1"),CultureInfo.InvariantCulture);
        string BookId(int cfg)=>(string)Sql("SELECT id FROM local_war_books WHERE character_id=1 AND cfg_id=$1 ORDER BY seq LIMIT 1",cfg)!;
        JsonObject Book(string id)=>JsonNode.Parse((string)Sql("SELECT book::text FROM local_war_books WHERE character_id=1 AND id=$1",id)!)!.AsObject();
        int Holder(string id)=>Convert.ToInt32(Sql("SELECT hero_id FROM local_war_books WHERE character_id=1 AND id=$1",id),CultureInfo.InvariantCulture);
        JsonObject Doc(int hero)=>JsonNode.Parse((string)(Sql("SELECT message::text FROM local_commander_heroes WHERE character_id=1 AND hero_id=$1",hero)??
            Sql("SELECT message::text FROM native_hero_state WHERE character_id=1 AND hero_id=$1",hero)!))!.AsObject();
        string[] Worn(int hero)=>Doc(hero)["Formation"]?["WarBooks"] is JsonArray w?w.Select(x=>(string)x!["WarBook"]!["Id"]!).ToArray():[];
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
                    if(missing.Count>0)throw new InvalidDataException($"WARBOOK_CHECK_FAILED required-fields {context} {d.Name}: {string.Join(",",missing)}");
                }
                list.Add(d);offset+=used;
            }
            return list;
        }
        bool Comm(Decoded d,int api,int code)=>d.Name=="ApiCommAck" && Convert.ToInt32(d.Fields["Api"])==api && Convert.ToInt32(d.Fields["Code"])==code;
        var keyCounter=0;
        List<Decoded> Do(VersionedProtocolAdapter.GatewayFrame request,string why)
        {
            var (denial,result)=wire.ExecuteFor(request,1,1,"warbook-check-"+(++keyCounter)+"-"+Guid.NewGuid().ToString("N"),2);
            if(denial is not null)return Decode(denial,why);
            return Decode(wire.Success(request,result!),why);
        }
        void Denied(VersionedProtocolAdapter.GatewayFrame request,int code,string why)
        {
            var before=Snapshot();var got=Do(request,why);
            Check(got.Count==1 && Comm(got[0],request.ApiId,code),why+" -> CommAck "+code);
            Check(Snapshot()==before,why+": no change");
        }
        string Snapshot()=>(string)Sql("""
            SELECT jsonb_build_object('heroes',(SELECT jsonb_agg(to_jsonb(t) ORDER BY character_id,hero_id) FROM local_commander_heroes t),
              'books',(SELECT jsonb_agg(to_jsonb(t) ORDER BY character_id,id) FROM local_war_books t),'shop',(SELECT jsonb_agg(to_jsonb(t) ORDER BY character_id,goods_id) FROM local_war_book_shop t),
              'travel',(SELECT jsonb_agg(to_jsonb(t) ORDER BY character_id) FROM local_hero_travel t),
              'items',(SELECT jsonb_agg(to_jsonb(t) ORDER BY character_id,item_id) FROM native_item_state t))::text
            """)!;

        // --- 4. fixture (New-TestDatabase -FixtureWarBooks) ---
        var formationLevel=Convert.ToInt32(Sql("SELECT coalesce(max(level),0) FROM buildings WHERE character_id=1 AND kind='46'"),CultureInfo.InvariantCulture);
        Check(formationLevel>=1,"Character 1 owns the Formation building (level "+formationLevel+")");
        var fromFixture=Convert.ToInt64(Sql("SELECT count(*) FROM local_war_books WHERE character_id=1 AND source='explicit-test-allocation'"),CultureInfo.InvariantCulture);
        if(fromFixture==0)
        {
            Console.WriteLine("note: clone without -FixtureWarBooks; the check grants the same marked test allocation");
            commanders.GrantTestItems(1,1,"warbook-check-items",MultiplayerFixture.WarBookFixtureItems);
            books.GrantTestBooks(1,1,"warbook-check-books",MultiplayerFixture.WarBookFixtureBooks);
        }
        Check(MultiplayerFixture.WarBookFixtureBooks.All(cfg=>Convert.ToInt64(Sql("SELECT count(*) FROM local_war_books WHERE character_id=1 AND cfg_id=$1",cfg),CultureInfo.InvariantCulture)>=1),
            "Fixture war books present (Bogenformation slots 1-4, Q5 slot 1, Q3 slots 1/2)");
        Check(MultiplayerFixture.WarBookFixtureItems.All(i=>Item(i.Key)>=i.Value),"Fixture war-book items present (60000/60001/60031/60032/60033/62011/62043/62044)");
        Check(Convert.ToInt64(Sql("SELECT count(*) FROM local_commander_ops WHERE character_id=1 AND operation='explicit-test-allocation' AND request->>'Purpose'='explicit-war-book-test-fixture'"),CultureInfo.InvariantCulture)>=1,
            "War-book allocation booked as explicit test allocation (local_commander_ops)");

        // --- 5. reads ---
        var list=Decode(wire.ReadFor(Req("ApiGetWarBooksListReq"),1,1),"list").Single();
        Check(list.Name=="ApiGetWarBooksListAck" && ((IEnumerable)list.Fields["WarBooks"]!).Cast<IReadOnlyDictionary<string,object?>>().Count()==Books(),
            "ApiGetWarBooksListAck lists every stored war book (proto 7/0 RefreshAllWarBook)");
        var listed=((IEnumerable)list.Fields["WarBooks"]!).Cast<IReadOnlyDictionary<string,object?>>().Single(b=>(string)b["Id"]! ==BookId(74101001));
        Check(((IEnumerable)listed["Buffs"]!).Cast<IReadOnlyDictionary<string,object?>>().Count()==3 && listed["Buffs"] is IEnumerable bs &&
              bs.Cast<IReadOnlyDictionary<string,object?>>().All(b=>b["Val"] is double),"SingleWarBook on the wire: Buffs {Type, Val double}, BuffIds, Affixs");
        var shopFrames=Decode(wire.ReadFor(Req("ApiWarBookShopReq"),1,1),"shop");
        Check(shopFrames.Select(f=>f.Name).SequenceEqual(new[]{"ApiWarBookShopNtf","ApiCommAck"}) && shopFrames[0].Fields["NormalShop"] is IReadOnlyDictionary<string,object?> normal &&
              ((IEnumerable)normal["Goods"]!).Cast<IReadOnlyDictionary<string,object?>>().Select(g=>Convert.ToInt32(g["Count"])).SequenceEqual(new[]{2,20,20,30}),
            "ApiWarBookShopNtf NormalShop: 4 goods, Count = purchases left today");

        // --- 6. commander formation with war books ---
        var heroId=Convert.ToInt32(Sql("""
            SELECT hero_id FROM (SELECT hero_id,(message->>'Level')::int AS lv FROM native_hero_state WHERE character_id=1 AND hero_id NOT IN (SELECT hero_id FROM local_commander_heroes WHERE character_id=1)
              UNION ALL SELECT hero_id,(message->>'Level')::int FROM local_commander_heroes WHERE character_id=1) h ORDER BY lv DESC,hero_id LIMIT 1
            """),CultureInfo.InvariantCulture);
        var secondHero=Convert.ToInt32(Sql("""
            SELECT hero_id FROM (SELECT hero_id,(message->>'Level')::int AS lv FROM native_hero_state WHERE character_id=1 AND hero_id NOT IN (SELECT hero_id FROM local_commander_heroes WHERE character_id=1)
              UNION ALL SELECT hero_id,(message->>'Level')::int FROM local_commander_heroes WHERE character_id=1) h WHERE hero_id<>$1 ORDER BY lv DESC,hero_id LIMIT 1
            """,heroId),CultureInfo.InvariantCulture);
        Console.WriteLine($"commanders {heroId} and {secondHero}");
        var (s1,s2,s3,s4)=(BookId(74101001),BookId(74201000),BookId(74301000),BookId(74401000));
        VersionedProtocolAdapter.GatewayFrame On(string api,int hero,int formation,params (int Slot,string Id)[] slots)=>Req(api,new(){["HeroId"]=hero,
            ["Archive"]=new Dictionary<string,object?>{["Formation"]=formation,["Archive"]=slots.Select(s=>(object)new Dictionary<string,object?>{["Slot"]=s.Slot,["WarBookId"]=s.Id}).ToArray()}});
        books.GrantTestBooks(1,1,"warbook-check-other-formation",[73102000]); // Keilformation (formation 2) book for the class check
        var keil=BookId(73102000);
        Denied(On("ApiOnWarBooksReq",heroId,1,(2,s1)),LocalWarBookRules.WarBookCanNotSlot,"Book (Type 1) in slot 2");
        Denied(On("ApiOnWarBooksReq",heroId,1,(1,keil)),LocalWarBookRules.WarBookNotSuit,"Keilformation book on the Bogenformation");
        Denied(On("ApiOnWarBooksReq",heroId,1,(1,"74101001_999999")),LocalWarBookRules.WarBookNotFound,"Unknown war book");
        Denied(On("ApiOnWarBooksReq",heroId,1,(1,s1),(2,s1)),LocalWarBookRules.WarBookTrinketDup,"Same war book in two slots");
        var power0=power.Read(1,1).HeroPower;
        var onFrames=Do(On("ApiOnWarBooksReq",heroId,1,(1,s1),(2,s2),(3,s3),(4,s4)),"on-war-books");
        Check(onFrames.Select(f=>f.Name).SequenceEqual(new[]{"ApiHeroUpdateNtf","ApiWarBooksUpdateNtf","ApiCommAck"}) && Comm(onFrames[2],4914,1),
            "OnWarBooks with 4 books: HeroUpdateNtf, WarBooksUpdateNtf, CommAck OK");
        var heroFormation=(IReadOnlyDictionary<string,object?>)onFrames[0].Fields["Formation"]!;
        var heroBooks=((IEnumerable)heroFormation["WarBooks"]!).Cast<IReadOnlyDictionary<string,object?>>().ToArray();
        Check(Convert.ToInt32(heroFormation["Formation"])==1 && heroBooks.Select(b=>Convert.ToInt32(b["Slot"])).SequenceEqual(new[]{1,2,3,4}) &&
              heroBooks.All(b=>Convert.ToInt32(((IReadOnlyDictionary<string,object?>)b["WarBook"]!)["HeroId"])==heroId),"HeroInfo.Formation.WarBooks: four slots, HeroId set (BuildHeroWarBooks)");
        Check(((IEnumerable)onFrames[1].Fields["WarBooks"]!).Cast<IReadOnlyDictionary<string,object?>>().All(b=>Convert.ToInt32(b["HeroId"])==heroId),"WarBooksUpdateNtf carries the new holder");
        Check(new[]{s1,s2,s3,s4}.All(id=>Holder(id)==heroId) && Worn(heroId).SequenceEqual(new[]{s1,s2,s3,s4}),"local_war_books.hero_id and the overlay agree");
        Check(Doc(heroId)["Formation"]!["Archive"]!.AsArray().Single(a=>a!["Formation"]!.GetValue<int>()==1)!["Archive"]!.AsArray().Count==4,"Formation archive keeps slot -> war book");
        Check(power.Read(1,1).HeroPower-power0==500+4*1200,"Commander power + formation 500 + 4 x formation_warbook.Power 1200 (GetHeroPower formationPower+warBookPower)");
        var archiveFrames=Do(On("ApiSaveFormationArchive",heroId,19,(1,keil)),"archive-19");
        Check(archiveFrames.Last() is var aa && Comm(aa,4915,1) && Holder(keil)==0 && Worn(heroId).Length==4,"Archive save of formation 19 (class 2) with the Keil book: stored, nothing worn changes");

        // --- 7. battle bonus (local-formation-combat-v1) ---
        var combat=new LocalFormationCombat(formationRules);
        var bonus=combat.Read(db,null,1,heroId);
        var expected=new Dictionary<int,double>();
        foreach(var id in new[]{s1,s2,s3,s4})foreach(var b in Book(id)["Buffs"]!.AsArray())
        {var t=b!["Type"]!.GetValue<int>();if(LocalFormationCombat.IsAttribute(t))expected[t]=expected.GetValueOrDefault(t)+b["Val"]!.GetValue<double>();}
        Check(bonus.Formation==1 && bonus.WarBooks==4 && Math.Abs(bonus.DamageDealt-0.05)<1e-12 && bonus.DamageTaken==0 &&
              expected.Count==bonus.Attributes.Count && expected.All(e=>Math.Abs(bonus.Attributes[e.Key]-e.Value)<1e-12),
            "Bonus: Bogenformation 10006 +5 % normal damage, attributes = sum of the worn books' 3xxx/4xxx/5xxx buffs");
        var combatRules=LocalCombatRules.FromTables(Table,LocalCombatSettings.Current??throw new InvalidDataException("combat section required"));
        var level=LocalCommanderRules.Int(Doc(heroId),"Level");
        foreach(var unit in new[]{1,2,3,4})
        {
            var plainStats=combatRules.PlayerStats(unit,level,null);var boosted=combatRules.PlayerStats(unit,level,null,bonus);
            var k=combatRules.Units[unit].Type;
            double M(int all)=>Math.Max(0.1,1+bonus.Attributes.GetValueOrDefault(all)+bonus.Attributes.GetValueOrDefault(all+k));
            Check(Math.Abs(boosted.Atk-plainStats.Atk*M(3000)*1.05)<1e-9 && Math.Abs(boosted.Def-plainStats.Def*M(4000))<1e-9 && Math.Abs(boosted.Hp-plainStats.Hp*M(5000))<1e-9,
                $"Unit {unit}: attack x (1+attack buffs) x 1.05, defence/health x (1+buffs)");
        }
        Check(combatRules.PlayerStats(1,level,null,LocalFormationBonus.None)==combatRules.PlayerStats(1,level,null) &&
              combatRules.PlayerStats(1,level,null,null)==combatRules.PlayerStats(1,level,null),"Without bonus (switch off / no formation): stats unchanged");
        var karree=combat.For(new JsonObject{["Formation"]=new JsonObject{["Formation"]=5}});
        Check(Math.Abs(karree.DamageTaken-0.02)<1e-12 && Math.Abs(combatRules.PlayerStats(1,level,null,karree).Hp-combatRules.PlayerStats(1,level,null).Hp/0.98)<1e-9,
            "Karree-Formation 10103: incoming damage x 0.98 (health / 0.98)");
        var linien=combat.For(new JsonObject{["Formation"]=new JsonObject{["Formation"]=6}});
        Check(linien.IsEmpty,"Linienformation (gathering 2001-2004) has no battle effect");
        var army=new Dictionary<int,long>{[1]=1000};
        var enemy=combatRules.Barbarians[5];
        var foe=new LocalCombatRules.Side(enemy.Units.ToDictionary(u=>u.UnitId,u=>u.Count),u=>LocalCombatRules.EnemyStats(enemy,u),combatRules.Settings.NpcDamageFactor);
        var lossPlain=combatRules.TickLosses(new(army,u=>combatRules.PlayerStats(u,level,null),combatRules.Settings.PlayerDamageFactor),foe);
        var lossBoosted=combatRules.TickLosses(new(army,u=>combatRules.PlayerStats(u,level,null,bonus),combatRules.Settings.PlayerDamageFactor),foe);
        Check(lossBoosted>lossPlain*1.05-1e-9,"Barbarian tick: the boosted march deals more losses ("+lossPlain.ToString("0.###",CultureInfo.InvariantCulture)+" -> "+lossBoosted.ToString("0.###",CultureInfo.InvariantCulture)+")");

        // --- 8. off / move / lock / sell ---
        var offFrames=Do(Req("ApiOffWarBookReq",new(){["WarBookId"]=s4,["HeroId"]=heroId}),"off");
        Check(offFrames.Select(f=>f.Name).SequenceEqual(new[]{"ApiHeroUpdateNtf","ApiWarBooksUpdateNtf","ApiCommAck"}) && Holder(s4)==0 && Worn(heroId).Length==3,"OffWarBook: book free, three worn");
        Check(power.Read(1,1).HeroPower-power0==500+3*1200,"Power after taking one book off");
        Denied(Req("ApiOffWarBookReq",new(){["WarBookId"]=s4,["HeroId"]=heroId}),LocalWarBookRules.WarBookNotOnHero,"Off a book the commander does not wear");
        if(secondHero==0)
        {
            // Check setup on the disposable copy: a second commander through the regular path (marked sculptures + hero compose).
            var piece=commanderRules.Pieces.Values.Where(p=>p.HeroId>0 && p.HeroId!=heroId && p.FusionNum>0 && commanderRules.HeroItems.ContainsKey(p.FusionId))
                .OrderBy(p=>p.HeroId).First();
            commanders.GrantTestItems(1,1,"warbook-check-second-pieces",new Dictionary<int,long>{[piece.Id]=piece.FusionNum});
            commanders.Compose(1,1,"warbook-check-second-compose",piece.Id);
            secondHero=piece.HeroId;
            Console.WriteLine("note: second commander "+secondHero+" composed for the move test (check setup)");
        }
        var moveFrames=Do(On("ApiOnWarBooksReq",secondHero,1,(1,s1)),"move");
        Check(moveFrames.Count(f=>f.Name=="ApiHeroUpdateNtf")==2 && Holder(s1)==secondHero && !Worn(heroId).Contains(s1) && Worn(secondHero).SequenceEqual(new[]{s1}),
            "Book worn by commander A moves to commander B (both HeroUpdateNtf) ["+string.Join(",",moveFrames.Select(f=>f.Name+(f.Name=="ApiCommAck"?":"+f.Fields["Code"]:"")))+"]");
        var q3=BookId(73101000);var q3b=BookId(73201000);
        Check(Do(Req("ApiWarBooksLockReq",new(){["Action"]=true,["WarBooksId"]=new object[]{q3}}),"lock").Last() is var l1 && Comm(l1,4919,1) && Book(q3)["Lock"]!.GetValue<bool>(),"Lock");
        Denied(Req("ApiWarBooksSellReq",new(){["WarBookIds"]=new object[]{q3},["Preview"]=false}),LocalWarBookRules.CantSellLocked,"Sell a locked book");
        Denied(Req("ApiWarBooksSellReq",new(){["WarBookIds"]=new object[]{s2},["Preview"]=false}),LocalWarBookRules.CantSellEquipped,"Sell a worn book");
        Do(Req("ApiWarBooksLockReq",new(){["Action"]=false,["WarBooksId"]=new object[]{q3}}),"unlock");
        var before=Snapshot();
        var preview=Do(Req("ApiWarBooksSellReq",new(){["WarBookIds"]=new object[]{q3},["Preview"]=true}),"preview").Single();
        Check(preview.Name=="ApiWarBooksSellAck" && Snapshot()==before,"Sell preview: ApiWarBooksSellAck with the loot, no change");
        var coins=Item(60001);var count=Books();
        var sold=Do(Req("ApiWarBooksSellReq",new(){["WarBookIds"]=new object[]{q3},["Preview"]=false}),"sell");
        Check(sold.Select(f=>f.Name).SequenceEqual(new[]{"ApiWarBooksDelNtf","ApiWarBooksSellAck"}) && Item(60001)==coins+1 && Books()==count-1,
            "Sell Q3: WarBooksDelNtf, SellAck, 60001 +1 (formation_recycle), row deleted");

        // --- 9. refine ---
        Denied(Req("ApiReRandWarBookReq",new(){["WarBookId"]=q3b}),LocalWarBookRules.WarBookNotSuit,"Refine quality 3");
        var stones=Item(60032);var buffsBefore=Book(s3)["Buffs"]!.ToJsonString();
        var rr=Do(Req("ApiReRandWarBookReq",new(){["WarBookId"]=s3}),"rerand");
        Check(rr.Select(f=>f.Name).SequenceEqual(new[]{"ApiHeroUpdateNtf","ApiReRandWarBookAck"}) && ((IEnumerable)rr[1].Fields["Wbbs"]!).Cast<object>().Count()==3 &&
              Item(60032)==stones-1 && Book(s3)["RerandomTimes"]!.GetValue<int>()==1 && Book(s3)["Buffs"]!.ToJsonString()==buffsBefore,
            "Refine worn Q4 book: ReRandWarBookAck 3 attributes, 60032 -1, times 1, attributes unchanged until replace (worn copy synced)");
        Denied(Req("ApiReRandWarBookReq",new(){["WarBookId"]=s3}),LocalWarBookRules.AlreadyRerand,"Refine with a pending result");
        var rr2=Do(Req("ApiReRandWarBookReq",new(){["WarBookId"]=s3,["GiveUp"]=true}),"rerand-giveup");
        var pending=((IEnumerable)rr2.Last().Fields["Wbbs"]!).Cast<IReadOnlyDictionary<string,object?>>().Select(b=>(Convert.ToInt32(b["Type"]),Convert.ToDouble(b["Val"],CultureInfo.InvariantCulture))).ToArray();
        Check(rr2.Last().Name=="ApiReRandWarBookAck" && Item(60032)==stones-2 && Book(s3)["RerandomTimes"]!.GetValue<int>()==2,"GiveUp drops the pending result and refines again");
        var listed2=Decode(wire.ReadFor(Req("ApiGetWarBooksListReq"),1,1),"list2").Single();
        Check(((IEnumerable)listed2.Fields["ReRandWBs"]!).Cast<IReadOnlyDictionary<string,object?>>().Single() is var pend && (string)pend["Id"]! ==s3,"ReRandWBs lists the pending refine (RefreshAllReRands)");
        var replaced=Do(Req("ApiReplaceWarBookBuffReq",new(){["WarBookId"]=s3,["IsReplace"]=true}),"replace");
        Check(replaced.Select(f=>f.Name).SequenceEqual(new[]{"ApiHeroUpdateNtf","ApiWarBooksUpdateNtf","ApiReplaceWarBookBuffAck"}) &&
              Book(s3)["Buffs"]!.AsArray().Select(b=>(b!["Type"]!.GetValue<int>(),b["Val"]!.GetValue<double>())).SequenceEqual(pending) &&
              Sql("SELECT rerand FROM local_war_books WHERE character_id=1 AND id=$1",s3) is null &&
              Doc(heroId)["Formation"]!["WarBooks"]!.AsArray().Single(w=>(string)w!["WarBook"]!["Id"]! ==s3)!["WarBook"]!["Buffs"]!.ToJsonString()==Book(s3)["Buffs"]!.ToJsonString(),
            "Replace: attributes = pending result, worn copy follows, pending cleared");
        Denied(Req("ApiReplaceWarBookBuffReq",new(){["WarBookId"]=s3,["IsReplace"]=true}),LocalWarBookRules.WarBookNotFound,"Replace without pending result");
        var keep=Book(s3)["Buffs"]!.AsArray();
        Check(Do(Req("ApiWarBookLockAttrReq",new(){["WarBookId"]=s3,["LockAttr0"]=true,["LockAttr1"]=true}),"lock-attr").Last() is var la && Comm(la,4936,1) &&
              Book(s3)["LockAttr0"]!.GetValue<bool>() && Book(s3)["LockAttr1"]!.GetValue<bool>(),"Lock attributes 1+2");
        Denied(Req("ApiWarBookLockAttrReq",new(){["WarBookId"]=s3,["LockAttr0"]=true,["LockAttr1"]=true,["LockAttr2"]=true}),LocalWarBookRules.AttrLimit,"Lock all three attributes");
        stones=Item(60032);
        var rr3=Do(Req("ApiReRandWarBookReq",new(){["WarBookId"]=s3}),"rerand-locked");
        var locked3=((IEnumerable)rr3.Last().Fields["Wbbs"]!).Cast<IReadOnlyDictionary<string,object?>>().ToArray();
        Check(Item(60032)==stones-5 && Convert.ToInt32(locked3[0]["Type"])==keep[0]!["Type"]!.GetValue<int>() && Convert.ToDouble(locked3[1]["Val"],CultureInfo.InvariantCulture)==keep[1]!["Val"]!.GetValue<double>(),
            "Refine with two locks: 60032 x5 (RerandomLockCost2), locked attributes kept");
        Do(Req("ApiReplaceWarBookBuffReq",new(){["WarBookId"]=s3,["IsReplace"]=false}),"drop");
        Check(Sql("SELECT rerand FROM local_war_books WHERE character_id=1 AND id=$1",s3) is null && Book(s3)["Buffs"]!.ToJsonString()==keep.ToJsonString(),"Replace false drops the pending result");
        var recast=Item(LocalWarBookRules.RecastItem);
        Check(Do(Req("ApiResetWarBookRerandTimesReq",new(){["WarBookId"]=s3}),"reset").Last() is var rs && Comm(rs,4940,1) && Book(s3)["RerandomTimes"]!.GetValue<int>()==0 &&
              Item(LocalWarBookRules.RecastItem)==recast-1,"Reset refine counter for one 60033");
        Sql("UPDATE local_war_books SET book=jsonb_set(book,'{RerandomTimes}','10') WHERE character_id=1 AND id=$1",s2);
        Denied(Req("ApiReRandWarBookReq",new(){["WarBookId"]=s2}),LocalWarBookRules.RerandomTimeLimit,"Refine after 10 refines");

        // --- 9b. upgrades (local-warbook-upgrades-v1): engrave, sharpen, convert ---
        Check(rules.Enchants.Count==243 && rules.Enchants[61000] is {Type:5,Class:75101,Quality:5,Affix:1101} && rules.Enchants[61112] is {Type:1,Class:0,Quality:4,Affix:122},
            "formation_enchant + items_items OpType 71: 243 inscription items, 61000 -> affix 1101 for class 75101 (Q5), 61112 -> 122 for Q4 books");
        Check(rules.SmeltSteps.Count==17 && rules.SmeltSteps[3001]==0.002 && rules.SmeltSteps[10002]==0.001 && rules.SmeltMax[3001]==0.035 && rules.SmeltItem==60036 && rules.SmeltCount==1,
            "formation_smelt: 17 types, +0.2 % (10002: +0.1 %), maximum 3.5 % (pool 999998), cost 60036 x1");
        Check(rules.TransItem==64050 && rules.TransFragmentItem==64052 && rules.Exchange[(1,2)].SequenceEqual(new[]{75102010,75102011,75102012}) &&
              rules.ExchangeCost[1]==(10,12) && rules.ExchangeCost[2]==(3,5) && rules.ExchangeCost[0]==(1,3) && rules.ExchangeCost[-1]==(1,3),
            "Conversion: stones 64050 (fragments 64052), exchange row (book, formation 2) = 75102010/011/012, costs special 10/12, rare 3/5, ordinary/none 1/3");
        var legend=BookId(75101001);var legend2=BookId(75201002);var epic3=BookId(74301000);
        VersionedProtocolAdapter.GatewayFrame Engrave(string id,int item)=>Req("ApiWarBookAddAffixReq",new(){["WarBookId"]=id,["ItemId"]=item.ToString(CultureInfo.InvariantCulture)});
        Denied(Engrave(epic3,61000),LocalWarBookRules.EnchantCfgErr,"Engrave 61000 (class 75101, Q5) on a Q4 flag");
        Denied(Engrave(legend,60031),LocalWarBookRules.EnchantNotFound,"Engrave with a non-inscription item");
        Denied(Engrave(legend2,61001),LocalCommanderRules.ItemNotEnough,"Engrave with a fitting but missing item (61001, class 75201)");
        var ins=Item(61000);
        var engraved=Do(Engrave(legend,61000),"engrave");
        Check(engraved.Select(f=>f.Name).SequenceEqual(new[]{"ApiWarBooksUpdateNtf","ApiCommAck"}) && Comm(engraved[1],4920,1) && Item(61000)==ins-1 &&
              Book(legend)["Affixs"]!.AsArray().Select(a=>a!.GetValue<int>()).SequenceEqual(new[]{1101}),
            "Engrave 61000 on 75101001: WarBooksUpdateNtf + CommAck OK, inscriptions replaced by [1101], item -1");
        var s1Holder=Holder(s1);
        var engravedWorn=Do(Engrave(s1,61112),"engrave-worn");
        Check(engravedWorn.Select(f=>f.Name).SequenceEqual(new[]{"ApiHeroUpdateNtf","ApiWarBooksUpdateNtf","ApiCommAck"}) && Book(s1)["Affixs"]!.AsArray().Single()!.GetValue<int>()==122 &&
              Doc(s1Holder)["Formation"]!["WarBooks"]!.AsArray().Single(w=>(string)w!["WarBook"]!["Id"]! ==s1)!["WarBook"]!["Affixs"]!.AsArray().Single()!.GetValue<int>()==122,
            "Engrave a worn Q4 book (61112 -> 122): worn copy follows (HeroUpdateNtf)");
        // sharpen
        Denied(Req("ApiWarBookSmeltReq",new(){["WarBookId"]=s2,["AttrIndex"]=1}),LocalWarBookRules.WarBookNotSuit,"Sharpen a Q4 book");
        Denied(Req("ApiWarBookSmeltReq",new(){["WarBookId"]=legend,["AttrIndex"]=5}),LocalFormationRules.BadParam,"Sharpen attribute index 5");
        var lb=Book(legend)["Buffs"]!.AsArray();
        bool Sharpenable(int i)=>rules.SmeltSteps.ContainsKey(lb[i]!["Type"]!.GetValue<int>()) && lb[i]!["Val"]!.GetValue<double>()<rules.SmeltMax[lb[i]!["Type"]!.GetValue<int>()];
        if(!Enumerable.Range(0,lb.Count).Any(Sharpenable))
        {
            // Check setup on the disposable copy: the drawn book has only all-troop attributes; make attribute 2 a sharpenable 3001 2.0 %.
            Sql("UPDATE local_war_books SET book=jsonb_set(book,'{Buffs,1}','{\"Type\":3001,\"Val\":0.02}'::jsonb) WHERE character_id=1 AND id=$1",legend);
            Console.WriteLine("note: no sharpenable attribute drawn; attribute 2 set to 3001 2.0 % (check setup)");
            lb=Book(legend)["Buffs"]!.AsArray();
        }
        var sharp=Enumerable.Range(0,lb.Count).First(i=>rules.SmeltSteps.ContainsKey(lb[i]!["Type"]!.GetValue<int>()) && lb[i]!["Val"]!.GetValue<double>()<rules.SmeltMax[lb[i]!["Type"]!.GetValue<int>()]);
        var sharpType=lb[sharp]!["Type"]!.GetValue<int>();var sharpVal=lb[sharp]!["Val"]!.GetValue<double>();
        foreach(var blunt in Enumerable.Range(0,lb.Count).Where(i=>!rules.SmeltSteps.ContainsKey(lb[i]!["Type"]!.GetValue<int>())).Take(1))
            Denied(Req("ApiWarBookSmeltReq",new(){["WarBookId"]=legend,["AttrIndex"]=blunt}),LocalWarBookRules.AttrLimit,"Sharpen attribute type "+lb[blunt]!["Type"]+" (not in formation_smelt)");
        var whet=Item(60036);
        var smelt=Do(Req("ApiWarBookSmeltReq",new(){["WarBookId"]=legend,["AttrIndex"]=sharp}),"sharpen");
        var expectVal=Math.Round(sharpVal+Math.Min(rules.SmeltSteps[sharpType],rules.SmeltMax[sharpType]-sharpVal),6);
        Check(smelt.Select(f=>f.Name).SequenceEqual(new[]{"ApiWarBooksUpdateNtf","ApiWarBookSmeltAck"}) && Item(60036)==whet-1 &&
              Book(legend)["Buffs"]![sharp]!["Val"]!.GetValue<double>()==expectVal && smelt[1].Fields["WarBook"] is IReadOnlyDictionary<string,object?> sw && (string)sw["Id"]! ==legend &&
              Convert.ToDouble(((IEnumerable)sw["Buffs"]!).Cast<IReadOnlyDictionary<string,object?>>().ElementAt(sharp)["Val"],CultureInfo.InvariantCulture)==expectVal,
            $"Sharpen attribute {sharp} (type {sharpType}): {sharpVal} -> {expectVal}, 60036 -1, ApiWarBookSmeltAck carries the book");
        Sql($"UPDATE local_war_books SET book=jsonb_set(book,'{{Buffs,{sharp},Val}}',to_jsonb($2::float8)) WHERE character_id=1 AND id=$1",legend,rules.SmeltMax[sharpType]-0.0005);
        Do(Req("ApiWarBookSmeltReq",new(){["WarBookId"]=legend,["AttrIndex"]=sharp}),"sharpen-cap");
        Check(Math.Abs(Book(legend)["Buffs"]![sharp]!["Val"]!.GetValue<double>()-rules.SmeltMax[sharpType])<1e-9,"Sharpen near the maximum stops exactly at the maximum ("+rules.SmeltMax[sharpType]+")");
        Denied(Req("ApiWarBookSmeltReq",new(){["WarBookId"]=legend,["AttrIndex"]=sharp}),LocalWarBookRules.AttrLimit,"Sharpen an attribute at its maximum");
        // convert
        commanders.GrantTestItems(1,1,"warbook-check-conversion-stones",new Dictionary<int,long>{[rules.TransItem]=40});
        VersionedProtocolAdapter.GatewayFrame Convert2(string id,int formation)=>Req("ApiWarBookTransFormationReq",new(){["WarBookId"]=id,["Formation"]=formation});
        Denied(Convert2(s2,2),LocalWarBookRules.WarBookNotSuit,"Convert a Q4 book");
        Denied(Convert2(legend,1),LocalWarBookRules.WarBookCfgNotFound,"Convert into its own formation");
        Denied(Convert2(legend,11),LocalWarBookRules.WarBookCfgNotFound,"Convert into a formation without exchange row (11)");
        var stonesT=Item(rules.TransItem);var legendBuffs=Book(legend)["Buffs"]!.ToJsonString();var legendCount=Books();
        var conv=Do(Convert2(legend,2),"convert");
        var converted=BookId(75102011);
        Check(conv.Select(f=>f.Name).SequenceEqual(new[]{"ApiWarBooksDelNtf","ApiWarBooksUpdateNtf","ApiWarBookTransFormationAck"}) &&
              ((IEnumerable)conv[0].Fields["Ids"]!).Cast<string>().Single()==legend && conv[2].Fields["WarBook"] is IReadOnlyDictionary<string,object?> cw && (string)cw["Id"]! ==converted &&
              Item(rules.TransItem)==stonesT-10 && Books()==legendCount && Sql("SELECT count(*) FROM local_war_books WHERE character_id=1 AND id=$1",legend) is 0L &&
              converted.Split('_')[1]==legend.Split('_')[1] && Book(converted)["Buffs"]!.ToJsonString()==legendBuffs &&
              Book(converted)["Affixs"]!.AsArray().Select(a=>a!.GetValue<int>()).SequenceEqual(new[]{2101}),
            "Convert 75101001 (special 1101) to formation 2: DelNtf old Id, UpdateNtf + Ack 75102011_<same seq>, 64050 -10, attributes kept, inscription 1101 -> 2101");
        var l2=Book(legend2);var kinds=l2["Affixs"]!.AsArray().Select(a=>rules.Affixes[a!.GetValue<int>()].Type).ToArray();
        var expectCost=kinds.Length==2?rules.ExchangeCost[kinds.Contains(1)?1:kinds.Contains(2)?2:kinds.Contains(0)?0:-1].Double:-1;
        stonesT=Item(rules.TransItem);
        var conv2=Do(Convert2(legend2,3),"convert-double");
        var converted2=BookId(75203012);
        Check(conv2.Last().Name=="ApiWarBookTransFormationAck" && kinds.Length==2 && Item(rules.TransItem)==stonesT-expectCost &&
              Book(converted2)["Affixs"]!.AsArray().Select(a=>a!.GetValue<int>()).SequenceEqual(l2["Affixs"]!.AsArray().Select(a=>rules.ConvertAffix(a!.GetValue<int>(),3))),
            $"Convert 75201002 (two inscriptions, kinds {string.Join("/",kinds)}) to formation 3: 75203012, cost {expectCost} (Double), formation-bound inscriptions mapped");
        Check(Do(On("ApiOnWarBooksReq",secondHero,2,(1,converted)),"wear-converted").Last() is var wc && Comm(wc,4914,1) && Holder(converted)==secondHero,"Converted book worn in formation 2");
        stonesT=Item(rules.TransItem);
        var conv3=Do(Convert2(converted,1),"convert-worn");
        var back=BookId(75101011);
        Check(conv3.Select(f=>f.Name).SequenceEqual(new[]{"ApiHeroUpdateNtf","ApiWarBooksDelNtf","ApiWarBooksUpdateNtf","ApiWarBookTransFormationAck"}) && Item(rules.TransItem)==stonesT-10 &&
              Holder(back)==0 && Worn(secondHero).Length==0 &&
              !Doc(secondHero)["Formation"]!["Archive"]!.AsArray().Any(a=>a!["Archive"]!.AsArray().Any(x=>(string)x!["WarBookId"]! ==converted)),
            "Convert a worn book back to formation 1: taken off its commander (HeroUpdateNtf), archive slot removed, 75101011");

        // --- 10. shop ---
        coins=Item(60001);var rerandStones=Item(60031);
        var bought=Do(Req("ApiWarBookBuyReq",new(){["Kind"]=2,["Id"]=4,["Num"]=1}),"buy");
        Check(bought.Select(f=>f.Name).SequenceEqual(new[]{"ApiWarBookGoodsNtf","ApiCommAck"}) && Convert.ToInt32(bought[0].Fields["Count"])==29 &&
              Item(60001)==coins-30 && Item(60031)==rerandStones+1,"Buy 60031 for 30 x 60001: GoodsNtf Count 29, items booked");
        Denied(Req("ApiWarBookBuyReq",new(){["Kind"]=1,["Id"]=4,["Num"]=1}),LocalWarBookRules.ShopNotFound,"Random shop (not offered)");
        Denied(Req("ApiWarBookBuyReq",new(){["Kind"]=2,["Id"]=1,["Num"]=3}),LocalWarBookRules.ShopNumLimit,"Above the daily limit 2");
        Denied(Req("ApiWarBookBuyReq",new(){["Kind"]=2,["Id"]=4,["Num"]=29}),LocalWarBookRules.ShopItemNotEnough,"Not enough formation coins");
        Check(Decode(wire.ReadFor(Req("ApiWarBookShopReq"),1,1),"shop2")[0].Fields["NormalShop"] is IReadOnlyDictionary<string,object?> n2 &&
              ((IEnumerable)n2["Goods"]!).Cast<IReadOnlyDictionary<string,object?>>().Single(g=>Convert.ToInt32(g["Id"])==4)["Count"] is var left && Convert.ToInt32(left)==29,
            "Shop after the purchase: 29 left (local_war_book_shop)");

        // --- 10b. shop purchases of the choice chests and recycling of a legendary book (commander transactions before the
        // item-use store writes: the check's commander store runs on a fixed clock) ---
        foreach(var (goodsId,chestId) in new[]{(1,62043),(2,62044)})
        {
            var have=Item(chestId);coins=Item(60001);var price=rules.Shop.Single(g=>g.Id==goodsId).CostCount;
            var buy=Do(Req("ApiWarBookBuyReq",new(){["Kind"]=2,["Id"]=goodsId,["Num"]=1}),"buy-"+chestId);
            Check(buy.Select(f=>f.Name).SequenceEqual(new[]{"ApiWarBookGoodsNtf","ApiCommAck"}) && Item(chestId)==have+1 && Item(60001)==coins-price,
                $"Shop goods {goodsId}: {chestId} +1 for {price} x 60001");
        }
        var gold=Item(60000);count=Books();
        var sold2=Do(Req("ApiWarBooksSellReq",new(){["WarBookIds"]=new object[]{converted2},["Preview"]=false}),"sell-q5");
        Check(sold2.Select(f=>f.Name).SequenceEqual(new[]{"ApiWarBooksDelNtf","ApiWarBooksSellAck"}) && Item(60000)==gold+2 && Books()==count-1,
            "Recycle the converted Q5 book with two inscriptions: 60000 +2 (formation_recycle Q5/2)");

        // --- 11. war-book chests (item use) ---
        var itemSettings=LocalItemUseSettings.Current??throw new InvalidDataException("itemUse section required");
        var itemRules=new LocalItemUseRules(recovered.Input);
        Check(!itemRules.Chests.ContainsKey(62011) && !itemRules.Chests.ContainsKey(62043),"Without war books: war-book chests stay refused (local-item-use-v1 unchanged)");
        itemRules.AdmitWarBookChests(rules.IsWarBook);
        Check(itemRules.WarBookChests.Contains(62011) && itemRules.WarBookChests.Contains(62056) && itemRules.Chests[62043].Kind==LocalItemUseRules.Choice,
            "Admitted: 62011/62056 (Target 7 random war book), 62043 (Target 6 choice)");
        using var rewards=new LocalRewardGranter(connection,itemRules.Items.ContainsKey,speedups.Inventory);
        var itemStore=new LocalItemUseStore(itemSettings,itemRules,rewards,0,R);
        var savedBooks=LocalWarBookStore.Current;
        try
        {
            LocalWarBookStore.Current=books;
            var chests=Item(62011);count=Books();
            var opened=itemStore.OpenChest(1,1,62011,1);
            Console.WriteLine($"chest 62011: success={opened.Success} code={opened.Code} reason={opened.Reason} books={opened.WarBooks.Count} loot={string.Join(",",opened.Loot.Select(l=>l.Type+":"+l.SubType+"x"+l.Value))}");
            Check(opened.Success && opened.WarBooks.Count==1 && Books()==count+1 && Item(62011)==chests-1 && rules.IsWarBook(LocalWarBookRules.ConfigId((string)opened.WarBooks[0]["Id"]!)) &&
                  opened.Loot.Single().SubType==LocalWarBookRules.ConfigId((string)opened.WarBooks[0]["Id"]!),"Use 62011: one war book (box 620111), chest -1, popup loot = the war book item");
            var itemWire=new LocalItemUseWire(protocol,itemStore);
            var choice=itemStore.OpenChoice(1,1,62043,1,2,62056);
            Check(choice.Success && Item(62056)>=1,"Choice chest 62043 -> 62056 (formation 8 purple chest)");
            var formation8=itemStore.OpenChest(1,1,62056,1);
            Check(formation8.Success && formation8.WarBooks.Count==1 && rules.IsWarBook(LocalWarBookRules.ConfigId((string)formation8.WarBooks[0]["Id"]!)),"62056 (OpType 80, Target 7) opens one war book of its box_Gacha_content");
        }
        finally{LocalWarBookStore.Current=savedBooks;}

        // --- 11b. chests end to end over the wire (shop-bought 62043/62044 -> choice -> formation chest -> war book; 62011) ---
        try
        {
            LocalWarBookStore.Current=books;
            var itemWire=new LocalItemUseWire(protocol,itemStore);
            List<Decoded> Use(VersionedProtocolAdapter.GatewayFrame f,string why){var a=itemWire.Execute(f,1,1);return Decode(a.Denial??a.After,why);}
            foreach(var chestId in new[]{62043,62044})
            {
                var have=Item(chestId);
                var content=Use(Req("ApiSelectBoxContentReq",new(){["Id"]=chestId.ToString(CultureInfo.InvariantCulture)}),"content-"+chestId).Single();
                var options=((IEnumerable)((IReadOnlyDictionary<string,object?>)content.Fields["Loots"]!)["Loots"]!).Cast<IReadOnlyDictionary<string,object?>>()
                    .Select(l=>Convert.ToInt32(l["SubType"])).ToArray();
                var pick=options.First(o=>itemStore.IsChest(o));
                Check(content.Name=="ApiSelectBoxContentAck" && options.Length==15,$"SelectBoxContent {chestId}: 15 formation chests (rewards_select_Rewards), pick {pick}");
                have=Item(chestId);var picked=Item(pick);
                var open=Use(Req("ApiSelectBoxOpenReq",new(){["Id"]=chestId.ToString(CultureInfo.InvariantCulture),["Amount"]=1L,["Type"]=2,["SubType"]=pick}),"select-"+chestId);
                Check(open.Last() is var oa && Comm(oa,LocalItemUseWire.SelectBoxOpen,1) && open.Any(f=>f.Name=="ApiOpenItemBoxNtf") && Item(chestId)==have-1 && Item(pick)==picked+1,
                    $"SelectBoxOpen {chestId} -> {pick}: OpenItemBoxNtf + CommAck OK");
                count=Books();
                var used=Use(Req("ApiUseItemReq",new(){["Id"]=pick,["Cnt"]=1L}),"use-"+pick);
                Check(used.Select(f=>f.Name).SequenceEqual(new[]{"ApiWarBooksUpdateNtf","ApiOpenItemBoxNtf","ApiCommAck"}) && Books()==count+1 && Item(pick)==picked,
                    $"UseItem {pick}: one war book (WarBooksUpdateNtf before the reward popup), chest consumed");
            }
            count=Books();var random=Item(62011);
            var r62011=Use(Req("ApiUseItemReq",new(){["Id"]=62011,["Cnt"]=1L}),"use-62011");
            Check(r62011.Select(f=>f.Name).SequenceEqual(new[]{"ApiWarBooksUpdateNtf","ApiOpenItemBoxNtf","ApiCommAck"}) && Books()==count+1 && Item(62011)==random-1,
                "UseItem 62011 over the wire: random war book, chest -1");
        }
        finally{LocalWarBookStore.Current=savedBooks;}

        // --- 12. hero travel ---
        var info=Decode(wire.ReadFor(Req("ApiTravelGetInfoReq"),1,1),"travel-info").Single();
        Check(info.Name=="ApiTravelGetInfoAck" && info.Fields["TravelUnlocked"] is true && Convert.ToInt32(info.Fields["TravelTimeMax"])==travelRules.Times(formationLevel) &&
              Convert.ToInt32(info.Fields.GetValueOrDefault("TravelTimeCur")??0)==0,"TravelGetInfoAck: unlocked, TravelTimeMax = TravelTimes of the building level");
        Denied(Req("ApiTravelStartReq",new(){["Times"]=1}),LocalHeroTravelRules.NoPartner,"Travel without partner");
        Check(Do(Req("ApiTravelChoosePartnerReq",new(){["PartnerHeroId"]=heroId}),"partner").Single().Name=="ApiTravelChoosePartnerAck","ChoosePartner -> ApiTravelChoosePartnerAck");
        Denied(Req("ApiTravelChoosePartnerReq",new(){["PartnerHeroId"]=999999}),LocalHeroTravelRules.HeroNotUnlocked,"Partner not owned");
        count=Books();var apBefore=ap;
        var trip=Do(Req("ApiTravelStartReq",new(){["Times"]=2}),"travel");
        var ack=trip.Last();
        var lootCount=((IEnumerable)ack.Fields["Loots"]!).Cast<object>().Count();
        var travelled=ack.Fields.GetValueOrDefault("WarBooks") is IEnumerable tw?tw.Cast<object>().Count():0;
        Check(ack.Name=="ApiTravelStartAck" && lootCount==2 && ((IEnumerable)ack.Fields["StoryGroupEntryId"]!).Cast<object>().Count()==2 && ap==apBefore-40 && Books()==count+travelled,
            "Travel x2: two loots and story ids, 40 AP, war books stored ("+travelled+")");
        Denied(Req("ApiTravelStartReq",new(){["Times"]=travelRules.Times(formationLevel)}),LocalHeroTravelRules.TimesExhausted,"More travels than left today");
        Denied(Req("ApiTravelStartReq",new(){["Times"]=1,["UseType"]=1}),LocalFormationRules.BadParam,"Gem travel (not offered)");
        ap=5;Denied(Req("ApiTravelStartReq",new(){["Times"]=1}),LocalHeroTravelRules.PveApNotEnough,"Travel without 20 AP");ap=100;
        var info2=Decode(wire.ReadFor(Req("ApiTravelGetInfoReq"),1,1),"travel-info2").Single();
        Check(Convert.ToInt32(info2.Fields["TravelTimeCur"])==2 && Convert.ToInt32(info2.Fields["ParterHeroId"])==heroId &&
              ((IEnumerable)info2.Fields["HistoryList"]!).Cast<object>().Count()==2,"Travel info: 2 used, partner, history of 2");
        Check(Do(Req("ApiSetTravelAutoRecycleReq",new(){["Elite"]=true}),"recycle").Single() is var ar && Comm(ar,5178,1) &&
              Decode(wire.ReadFor(Req("ApiGetTravelAutoRecycleReq"),1,1),"recycle-get").Single().Fields["Elite"] is true,"Auto-recycle filter stored");

        // --- 13. restart, hero list, leave formation, rule off ---
        using(var again=new LocalWarBookStore(connection,rules,formationRules,commanders,R,()=>_now))
            Check(again.List(1,1).Books.Select(b=>b.ToJsonString()).SequenceEqual(books.List(1,1).Books.Select(b=>b.ToJsonString())),"New store instance (restart) lists the same books");
        var merged=commanderWire.MergeHeroes([],new PostgresNativeGameStore(connection,1,1)).Single(h=>Convert.ToInt32(h["HeroId"])==heroId);
        Check(merged["Formation"] is IReadOnlyDictionary<string,object?> mf && ((IEnumerable)mf["WarBooks"]!).Cast<object>().Count()==2,"Hero list after a restart carries the worn books");
        Check(power.Read(1,1).Peak>=power.Read(1,1).Total,"Observed power peak integrated");
        var worn=Worn(heroId);
        var un=Do(Req("ApiUnFormationHeroReq",new(){["HeroId"]=heroId}),"un");
        Check(un.Select(f=>f.Name).SequenceEqual(new[]{"ApiHeroUpdateNtf","ApiWarBooksUpdateNtf","ApiCommAck"}) && worn.All(id=>Holder(id)==0) && Worn(heroId).Length==0,
            "Leaving the formation frees the worn books");
        // --- 12b. local-warbook-rest-v1: pages, guarantee wish, type converter, gem/ticket travel; local-civilization-buffs-v1 ---
        {
            LocalWarBookPages.InitializeSchema(connection);LocalWarBookRest.InitializeSchema(connection);LocalHeroTravelStore.InitializeSchema(connection);
            // Real clock: earlier sections booked item continuations after the fixed check time (continuation time must not go back).
            using var liveCommanders=new LocalCommanderStore(connection,commanderRules,speedups,heroes,power,max=>0,()=>DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            using var liveBooks=new LocalWarBookStore(connection,rules,formationRules,liveCommanders,R,()=>DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            var pages=new LocalWarBookPages(connection,liveBooks);var rest=new LocalWarBookRest(liveBooks,connection);
            var gemTravel=new LocalHeroTravelStore(travelRules,liveBooks){GemAndTicket=true};
            var restWire=new LocalFormationWire(protocol,store,liveCommanders,liveBooks,gemTravel){Pages=pages,Rest=rest,SpendActionPoints=(_,_,_,cost)=>{if(ap<cost)return false;ap-=cost;return true;}};
            var restKey=0;
            List<Decoded> Run(VersionedProtocolAdapter.GatewayFrame request,string why)
            {
                if(restWire.IsRead(request.ApiName))return Decode(restWire.ReadFor(request,1,1,2),why);
                var (denial,result)=restWire.ExecuteFor(request,1,1,"warbook-rest-"+(++restKey)+"-"+Guid.NewGuid().ToString("N"),2);
                return denial is not null?Decode(denial,why):Decode(restWire.Success(request,result!),why);
            }
            Check(restWire.IsRead("ApiSaveWarBookPageReq") && restWire.IsCommand("ApiChooseHeroPageReq") && restWire.IsCommand("ApiWarBookTransTypeReq") &&
                  !restWire.IsRefused("ApiSaveWarBookPageReq") && !restWire.IsRefused("ApiWarBookTransTypeReq") && restWire.IsRefused("ApiWarBookRefreshReq"),
                "warBookRest routing: pages/guarantee as reads, choose page/type converter as commands, shop refresh still refused");
            // Pages (6101-6106).
            var q4=new[]{74101001,74201000,74301000,74401000}.Select(BookId).ToArray();
            var noPages=Run(Req("ApiGetWarBookPagesReq"),"pages-empty").Single();
            Check(noPages.Name=="ApiGetWarBookPagesAck" && (noPages.Fields.GetValueOrDefault("Pages") is not IEnumerable pe || !pe.Cast<object>().Any()),"6101: no pages yet");
            Dictionary<string,object?> Page(int index,string name,int formation,params (int Slot,string Id)[] slots)=>new()
            {
                ["PageIndex"]=index,["PageName"]=name,["FormationArchive"]=new Dictionary<string,object?>{["Formation"]=formation,
                    ["Archive"]=slots.Select(s=>(object)new Dictionary<string,object?>{["Slot"]=s.Slot,["WarBookId"]=s.Id}).ToArray()}
            };
            Check(Comm(Run(Req("ApiSaveWarBookPageReq",Page(1,"Bogen",1,(1,q4[0]),(2,q4[1]),(3,q4[2]),(4,q4[3]))),"page-save").Single(),6103,1),"6103: page 1 saved (Bogenformation, four books) -> CommAck OK");
            Check(Comm(Run(Req("ApiSaveWarBookPageReq",Page(2,"Falsch",1,(2,q4[0]))),"page-slot").Single(),6103,LocalWarBookRules.WarBookCanNotSlot),"6103: book in the wrong slot -> 7021");
            Check(Comm(Run(Req("ApiSaveWarBookPageReq",Page(21,"X",1)),"page-index").Single(),6103,LocalFormationRules.BadParam),"6103: page index 21 -> 4 (20 pages, ALL_ARCHIVE_MAX)");
            Check(Comm(Run(Req("ApiWarBookPageNameSaveReq",new(){["PageIdx"]=1,["Name"]="Bogen 2"}),"page-rename").Single(),6106,1),"6106: rename -> CommAck OK");
            var listedPages=Run(Req("ApiGetWarBookPagesReq"),"pages").Single();
            var page1=((IEnumerable)listedPages.Fields["Pages"]!).Cast<IReadOnlyDictionary<string,object?>>().Single();
            Check(Convert.ToInt32(page1["PageIndex"])==1 && (string?)page1["PageName"]=="Bogen 2" &&
                  ((IEnumerable)((IReadOnlyDictionary<string,object?>)page1["FormationArchive"]!)["Archive"]!).Cast<object>().Count()==4,"6101: page 1 with new name and four slots");
            var pageHero=heroId;
            var chosen=Run(Req("ApiChooseHeroPageReq",new(){["HeroId"]=pageHero,["PageIndex"]=1}),"page-choose");
            Check(chosen.Select(c=>c.Name).SequenceEqual(new[]{"ApiHeroUpdateNtf","ApiWarBooksUpdateNtf","ApiCommAck"}) && Comm(chosen.Last(),6104,1) &&
                  Doc(pageHero)["Formation"]!["Formation"]!.GetValue<int>()==1 && q4.All(id=>Holder(id)==pageHero),"6104: page worn by the commander (HeroUpdateNtf, WarBooksUpdateNtf, CommAck)");
            Check(Comm(Run(Req("ApiChooseHeroPageReq",new(){["HeroId"]=pageHero,["PageIndex"]=5}),"page-unknown").Single(),6104,LocalFormationRules.BadParam),"6104: unknown page -> 4");
            Check(Comm(Run(Req("ApiDelWarBookPagesReq",new(){["Pages"]=new object[]{1}}),"page-del").Single(),6105,1) &&
                  (Run(Req("ApiGetWarBookPagesReq"),"pages-after-del").Single().Fields.GetValueOrDefault("Pages") is not IEnumerable pd || !pd.Cast<object>().Any()),"6105: page deleted");
            Run(Req("ApiUnFormationHeroReq",new(){["HeroId"]=pageHero}),"page-un");
            // Guarantee (4937/4941/1992/1994).
            var g=Run(Req("ApiFormationGuaranteeReq"),"guarantee").Single();
            var times=((IEnumerable)g.Fields["GuaranteeTimes"]!).Cast<IReadOnlyDictionary<string,object?>>().ToArray();
            Check(g.Name=="ApiFormationGuaranteeAck" && times.Length==formationRules.Rows.Values.Count(r=>r.Id>0 && r.Show) &&
                  times.All(t=>Convert.ToInt32(t["Times"])==rules.LittleGuarantee && Convert.ToInt32(t["Type"])==0),"4937: one entry per selectable formation, Times 150, no wish");
            var wish=Run(Req("ApiFormationGuaranteeSelectReq",new(){["FormationId"]=1,["Type"]=1}),"wish");
            Check(wish.Select(w=>w.Name).SequenceEqual(new[]{"ApiFormationGuaranteeNtf","ApiCommAck"}) && Comm(wish[1],4941,1) &&
                  ((IEnumerable)wish[0].Fields["GuaranteeTimes"]!).Cast<IReadOnlyDictionary<string,object?>>().Single(t=>Convert.ToInt32(t["FormationId"])==1)["Type"] is { } wt && Convert.ToInt32(wt)==1,
                "4941: wish stored -> GuaranteeNtf (formation 1 Type 1) + CommAck");
            Check(Comm(Run(Req("ApiFormationGuaranteeSelectReq",new(){["FormationId"]=99,["Type"]=1}),"wish-bad").Single(),4941,LocalFormationRules.FormationNotFound),"4941: unknown formation -> 7020");
            Check(Run(Req("ApiFormationGuaranteeTransferInfoReq"),"transfer-info").Single() is {Name:"ApiFormationGuaranteeTransferInfoAck"} ti && Convert.ToInt32(ti.Fields["Code"])==1 &&
                  Run(Req("ApiFormationGuaranteeTransferReq",new(){["SourceFormationId"]=2}),"transfer").Single() is {Name:"ApiFormationGuaranteeTransferAck"} ta && Convert.ToInt32(ta.Fields["Code"])==8,
                "1992 Code OK without data, 1994 Code 8 (no Formation_Switch event)");
            // Type converter (4942).
            liveCommanders.GrantTestItems(1,1,"warbook-rest-converter",new Dictionary<int,long>{[64001]=1,[64002]=1,[64000]=1});
            // A fresh legendary Bogenformation book (slot 1) through the regular draw (the fixture one was converted in 9b).
            var legendId=(string)liveBooks.GrantTestBooks(1,1,"warbook-rest-legend-"+Guid.NewGuid().ToString("N"),[75101001]).Ack["Books"]![0]!["Id"]!;
            var legendSeq=legendId.Split('_')[1];
            Check(Comm(Run(Req("ApiWarBookTransTypeReq",new(){["WarBookId"]=legendId,["ItemId"]=64002,["Type"]=3}),"type-wrong-item").Single(),4942,LocalWarBookRules.WarBookNotSuit),
                "4942: slot-2 converter on a slot-1 book -> 7030");
            Check(Comm(Run(Req("ApiWarBookTransTypeReq",new(){["WarBookId"]=legendId,["ItemId"]=64001,["Type"]=1}),"type-same").Single(),4942,LocalFormationRules.BadParam),"4942: same slot -> 4");
            Check(Comm(Run(Req("ApiWarBookTransTypeReq",new(){["WarBookId"]=q4[1],["ItemId"]=64000,["Type"]=1}),"type-q4").Single(),4942,LocalWarBookRules.WarBookNotSuit),"4942: epic book -> 7030");
            var convertedFrames=Run(Req("ApiWarBookTransTypeReq",new(){["WarBookId"]=legendId,["ItemId"]=64001,["Type"]=2}),"type");
            var newBook=(IReadOnlyDictionary<string,object?>)convertedFrames.Last().Fields["WarBook"]!;var newId=(string)newBook["Id"]!;
            Check(convertedFrames.Select(c=>c.Name).SequenceEqual(new[]{"ApiWarBooksDelNtf","ApiWarBooksUpdateNtf","ApiWarBookTransTypeAck"}) &&
                  rules.Books[LocalWarBookRules.ConfigId(newId)] is {Type:2,Quality:5,Formation:1} && newId.EndsWith("_"+legendSeq,StringComparison.Ordinal) && Item(64001)==0 &&
                  Convert.ToInt64(Sql("SELECT count(*) FROM local_war_books WHERE character_id=1 AND id=$1",legendId),CultureInfo.InvariantCulture)==0,
                "4942: legendary book becomes slot 2 (new Id, same serial), DelNtf/UpdateNtf before the Ack, converter -1 ("+newId+")");
            // War-book gacha draws with guarantee counters (server side of 5170).
            liveCommanders.GrantTestItems(1,1,"warbook-rest-compass",new Dictionary<int,long>{[LocalWarBookRest.GachaTicket]=11});
            var booksBeforeGacha=Books();
            var drawn=rest.DrawGacha(1,1,"warbook-rest-gacha-"+Guid.NewGuid().ToString("N"),1,10);
            var drawnBooks=drawn.Ack["Books"]!.AsArray().Select(b=>rules.Config((string)b!["Id"]!)).ToArray();
            var legendaries=drawnBooks.Count(b=>b.Quality==5);
            var gAfter=rest.Guarantees(1).Single(t=>Convert.ToInt32(t["FormationId"])==1);
            Check(Books()==booksBeforeGacha+10 && Item(LocalWarBookRest.GachaTicket)==1 && drawnBooks.All(b=>formationRules.SameClass(b.Formation,1)) &&
                  Convert.ToInt32(gAfter["Times"])==(legendaries==0?rules.LittleGuarantee-10:Convert.ToInt32(gAfter["Times"])) && Convert.ToInt32(gAfter["BigTimes"])==legendaries &&
                  Convert.ToInt32(gAfter["Type"])==1,
                "Gacha x10: ten Bogenformation books, 10 compasses, guarantee Times "+gAfter["Times"]+" BigTimes "+gAfter["BigTimes"]+" (wish kept)");
            Check(Throws(()=>rest.DrawGacha(1,1,"warbook-rest-gacha-poor-"+Guid.NewGuid().ToString("N"),1,10),LocalCommanderRules.ItemNotEnough) &&
                  Throws(()=>rest.DrawGacha(1,1,"warbook-rest-gacha-3-"+Guid.NewGuid().ToString("N"),1,3),LocalFormationRules.BadParam),"Gacha: too few compasses 121, count 3 refused");
            // WarBookGacha event page bookings (rest-b13-events): selection 1 core + 5 extras, draws counted per event cycle,
            // gem exchange limited per day.
            {
                string K()=>"wbg-check-"+Guid.NewGuid().ToString("N");const string ev="g-warbook-check";
                var offered=rest.GachaFormations([]);
                Check(offered.Count>=6 && !offered.Contains(0) && offered.Select(f=>formationRules.Rows[f].FormationClass).Distinct().Count()==offered.Count,
                    "WarBookGacha: "+offered.Count+" formations offered, one per class (formation_formation Show, ID > 0)");
                var (defCore,defExtras)=rest.GachaDefault([]);
                Check(defCore==offered[0] && defExtras.SequenceEqual(offered.Skip(1).Take(5)) && rest.WithDefault(rest.EventState(1,ev,0),[]).Formation==defCore,
                    "WarBookGacha: preselection core "+defCore+" + 5 extras until the player picks");
                Check(Throws(()=>rest.EventDraw(1,1,K(),ev,0,1,300,LocalWarBookRest.GachaTicket),LocalWarBookRest.GachaSelectFirstCode),"WarBookGacha: draw before selection -> 9711");
                Check(Throws(()=>rest.EventSelect(1,1,K(),ev,0,offered[0],offered.Skip(1).Take(4).ToArray(),[]),LocalWarBookRest.GachaFormationCode) &&
                      Throws(()=>rest.EventSelect(1,1,K(),ev,0,offered[0],offered.Take(5).ToArray(),[]),LocalWarBookRest.GachaFormationCode),"WarBookGacha: 4 extras or core among extras -> 9712");
                rest.EventSelect(1,1,K(),ev,0,1,offered.Where(f=>f!=1).Take(5).ToArray(),[]);
                var sel=rest.EventState(1,ev,0);
                Check(sel.Formation==1 && sel.Extras.Length==5,"WarBookGacha: selection stored (core 1, 5 extras)");
                liveCommanders.GrantTestItems(1,1,"warbook-gacha-event-compass",new Dictionary<int,long>{[LocalWarBookRest.GachaTicket]=10});
                var wbgBefore=Books();var c0=Item(LocalWarBookRest.GachaTicket);
                var ten=rest.EventDraw(1,1,K(),ev,0,10,300,LocalWarBookRest.GachaTicket);
                var tenBooks=ten.Ack["Books"]!.AsArray().Select(b=>rules.Config((string)b!["Id"]!)).ToArray();
                var lines=new[]{1}.Concat(sel.Extras).ToArray();
                Check(Books()==wbgBefore+10 && Item(LocalWarBookRest.GachaTicket)==c0-10 && rest.EventState(1,ev,0).TotalDraws==10 &&
                      tenBooks.All(b=>lines.Any(f=>formationRules.SameClass(b.Formation,f))) && tenBooks.Where(b=>b.Quality==5).All(b=>formationRules.SameClass(b.Formation,1)),
                    "WarBookGacha x10: books of the core/extra classes (legendary only core), 10 compasses, TotalDrawCnt 10");
                Check(Throws(()=>rest.EventDraw(1,1,K(),ev,0,10,15,LocalWarBookRest.GachaTicket),LocalWarBookRest.GachaDrawLimitCode),"WarBookGacha: DrawLimit reached -> 9710");
                Check(Throws(()=>rest.EventDraw(1,1,K(),ev,0,10,300,LocalWarBookRest.GachaTicket),LocalWarBookRest.GachaItemCode),"WarBookGacha: too few compasses for x10 -> 9703");
                var i0=Item(LocalWarBookRest.GachaTicket);var g0=Convert.ToInt64(Sql("SELECT amount FROM resources WHERE character_id=1 AND kind='gems'"),CultureInfo.InvariantCulture);
                if(g0>=400)
                {
                    var ex=rest.EventExchange(1,1,K(),ev,0,"d1",2,3,200,LocalWarBookRest.GachaTicket);
                    Check(ex.Ack["Gems"]!.GetValue<long>()==g0-400 && Item(LocalWarBookRest.GachaTicket)==i0+2 && ex.Ack["ExchangeLeft"]!.GetValue<int>()==1,"WarBookGacha exchange: 2 compasses for 400 gems, 1 left today");
                    Check(Throws(()=>rest.EventExchange(1,1,K(),ev,0,"d1",2,3,200,LocalWarBookRest.GachaTicket),LocalWarBookRest.GachaExchangeLimitCode),"WarBookGacha exchange: daily limit -> 9704");
                }
                else Check(Throws(()=>rest.EventExchange(1,1,K(),ev,0,"d1",2,3,200,LocalWarBookRest.GachaTicket),LocalCommanderRules.ResourceNotEnough),"WarBookGacha exchange: too few gems -> 110");
            }
            // Gem / ticket travel.
            var gemsBefore=Convert.ToInt64(Sql("SELECT amount FROM resources WHERE character_id=1 AND kind='gems'"),CultureInfo.InvariantCulture);
            var gemTrip=Run(Req("ApiTravelStartReq",new(){["Times"]=1,["UseType"]=LocalHeroTravelRules.UseGem}),"gem-travel");
            var gemAfter=Convert.ToInt64(Sql("SELECT amount FROM resources WHERE character_id=1 AND kind='gems'"),CultureInfo.InvariantCulture);
            Check(gemsBefore<travelRules.GemCostFor(0,1) ? Comm(gemTrip.Single(),5164,110) :
                  gemTrip.First().Name=="ApiResourceNtf" && gemTrip.Last() is {Name:"ApiTravelStartAck"} gt && gt.Fields["UseGem"] is true && gemAfter==gemsBefore-travelRules.GemCostFor(0,1),
                "Gem travel: first costs travel_gem_cost Times 1 ("+travelRules.GemCostFor(0,1)+" gems), ApiResourceNtf before the Ack");
            liveCommanders.GrantTestItems(1,1,"warbook-rest-ticket",new Dictionary<int,long>{[LocalHeroTravelRules.TicketItem]=1});
            var apTicket=ap;var ticketTrip=Run(Req("ApiTravelStartReq",new(){["Times"]=1,["UseType"]=LocalHeroTravelRules.UseTicket}),"ticket-travel");
            Check(ticketTrip.Last().Name=="ApiTravelStartAck" && Item(LocalHeroTravelRules.TicketItem)==0 && ap==apTicket && travelRules.TicketTravels==120 &&
                  ((IEnumerable)ticketTrip.Last().Fields["Loots"]!).Cast<object>().Count()==travelRules.TicketTravels,"Ticket travel: one 8329 = one batch of TravelTicketTimes (120) draws, no AP");
            Check(Comm(Run(Req("ApiTravelStartReq",new(){["Times"]=1,["UseType"]=LocalHeroTravelRules.UseTicket}),"ticket-noPages").Single(),5164,LocalCommanderRules.ItemNotEnough),"Ticket travel without ticket -> 121");
            var gemInfo=Decode(restWire.ReadFor(Req("ApiTravelGetInfoReq"),1,1,2),"gem-info").Single();
            Check(Convert.ToInt32(gemInfo.Fields["GemTravelTimeCur"])==(gemsBefore<travelRules.GemCostFor(0,1)?0:1),"TravelGetInfoAck.GemTravelTimeCur counts today's gem travels");
            // Civilization buffs.
            var civ=new LocalCivilizationBuffs(Table);
            Check(civ.ByCivilization[1].Buffs.Select(b=>(b.Type,b.Value)).OrderBy(b=>b.Type).SequenceEqual(new[]{(2001,0.1),(4001,0.05),(6000,0.05)}),
                "civilization_CivBuff Rome: food gathering +10 %, infantry defence +5 %, march speed +5 %");
            var myCiv=LocalCivilizationBuffs.Civilization(db,null,1);
            var entries=civ.BuffEntries(db,null,1).ToArray();
            Check(myCiv is >=1 and <=15 && entries.Length==civ.ByCivilization[myCiv].Buffs.Length && entries.All(e=>e.Source=="civilization"),"Character 1 (civilization "+myCiv+") gets its CivBuff entries (source civilization)");
            var nodes=(object[])civ.BuffNodes(myCiv)["Nodes"]!;
            Check(nodes.Length==entries.Length && nodes.Cast<Dictionary<string,object?>>().All(n=>((string)n["Key"]!).StartsWith("civilization.",StringComparison.Ordinal) && Convert.ToInt64(n["Expire"])==0),
                "ApiBuffNtf group civilization: one node per bonus, key civilization.<CivBuff ID>, Expire 0");
            LocalBuffs.ConfigureCivilization(civ.BuffEntries);
            try{Check(LocalBuffs.Current is null || LocalBuffs.Current.GetAll(db,null,1).Keys.Intersect(entries.Select(e=>e.BuffType)).Count()==entries.Select(e=>e.BuffType).Distinct().Count(),
                "LocalBuffs.GetAll includes the civilization bonuses");}
            finally{LocalBuffs.ConfigureCivilization(null);}
        }

        var v1=new LocalFormationWire(protocol,store,commanders);
        Check(v1.IsRefused("ApiOffWarBookReq") && !v1.IsCommand("ApiWarBooksSellReq") && !v1.IsRead("ApiTravelGetInfoReq") &&
              (Decode(v1.ReadFor(Req("ApiGetWarBooksListReq"),1,1),"v1-list").Single().Fields.GetValueOrDefault("WarBooks") is not IEnumerable v1Books || !v1Books.Cast<object>().Any()),
            "formation.warBooks off: v1 behaviour (no war books, war-book commands refused, travel locked by idle requests)");
        Console.WriteLine("WARBOOK_CHECKS_PASSED "+_checks);
    }
    private static bool Throws(Action action,int code){try{action();return false;}catch(LocalCommanderDeniedException e){return e.Code==code;}}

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
