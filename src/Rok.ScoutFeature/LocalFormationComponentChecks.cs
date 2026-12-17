using System.Collections;
using System.Text.Json;
using System.Text.Json.Nodes;
using Npgsql;
using Rok.Inventory;
using Rok.Persistence;
using Rok.PowerV131;
using Rok.Progression;
using Rok.ProtocolInputs;

// Component checks for the own rules local-hero-kvk-v1 and local-formation-v1 (docs/local-rules/formation.md)
// on a DISPOSABLE copy of a "-Preset hall25 -FixtureUpgradeItems" clone (Formation 46 at level 2 for
// character 1). Real PostgreSQL commander overlay, power store and the original protocol codec; every
// answer is decoded and checked for all schema-required fields. No client, no socket.
public static class LocalFormationComponentChecks
{
    private static long _now=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    private static int _checks;
    private static void Check(bool value,string why){if(!value)throw new InvalidDataException("FORMATION_CHECK_FAILED: "+why);_checks++;Console.WriteLine("ok "+_checks+" "+why);}
    private sealed record Decoded(string Name,IReadOnlyDictionary<string,object?> Fields);

    public static void Run(VerifiedNativeProtocolInput input,RecoveredNativeRules recovered,string featureRules,string schemaPath)
    {
        var connection=Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION")!;
        var root=Environment.GetEnvironmentVariable("ROK_LANDING_ROOT")!;var test=Environment.GetEnvironmentVariable("ROK_RETAINED_TEST_ROOT")!;
        var commanderSettings=LocalGameRules.Current?.Commanders??throw new InvalidDataException("ROK_LOCAL_GAME_RULES with commanders required");
        var formationSettings=LocalGameRules.Current?.Formation??throw new InvalidDataException("ROK_LOCAL_GAME_RULES with formation required");
        var kvk=LocalHeroKvk.Settings??throw new InvalidDataException("ROK_LOCAL_GAME_RULES with heroKvk required");

        // --- 1. rule sections ---
        Check(kvk.Season==2 && kvk.Revision=="local-hero-kvk-v1" && LocalHeroKvk.KvkState==2,"heroKvk.season 2 (default config) -> KvkState 2");
        Check(formationSettings is {Enabled:true,Revision:"local-formation-v1",BuildingType:46,MarchFormation:true,MaxSelection:3},"formation section local-formation-v1");
        using(var none=JsonDocument.Parse("{}"))Check(LocalHeroKvk.Parse(none.RootElement) is null && LocalFormationSettings.Load(none.RootElement) is null,"Without sections: rules off (KvkState stays 0)");
        using(var off=JsonDocument.Parse("{\"heroKvk\":{\"enabled\":false,\"revision\":\"local-hero-kvk-v1\",\"season\":2}}"))Check(LocalHeroKvk.Parse(off.RootElement) is null,"heroKvk.enabled=false -> off");
        foreach(var bad in new[]{"{\"heroKvk\":{\"enabled\":true,\"revision\":\"x\",\"season\":2}}","{\"heroKvk\":{\"enabled\":true,\"revision\":\"local-hero-kvk-v1\",\"season\":4}}",
            "{\"heroKvk\":{\"enabled\":true,\"revision\":\"local-hero-kvk-v1\",\"season\":-1}}"})
        {using var j=JsonDocument.Parse(bad);var refused=false;try{LocalHeroKvk.Parse(j.RootElement);}catch(InvalidDataException){refused=true;}Check(refused,"Refused heroKvk section "+bad);}
        foreach(var bad in new[]{"{\"formation\":{\"enabled\":true,\"revision\":\"local-formation-v1\",\"documentation\":\"\",\"buildingType\":45,\"marchFormation\":true,\"maxSelection\":3}}",
            "{\"formation\":{\"enabled\":true,\"revision\":\"local-formation-v1\",\"documentation\":\"\",\"buildingType\":46,\"marchFormation\":true,\"maxSelection\":4}}",
            "{\"formation\":{\"enabled\":true,\"revision\":\"local-formation-v1\",\"buildingType\":46,\"marchFormation\":true,\"maxSelection\":3}}"})
        {using var j=JsonDocument.Parse(bad);var refused=false;try{LocalFormationSettings.Load(j.RootElement);}catch(InvalidDataException){refused=true;}Check(refused,"Refused formation section "+bad);}

        // --- 2. original table formation_formation ---
        var rules=new LocalFormationRules(recovered.Input,formationSettings);
        Check(rules.Rows.Count==21 && rules.Rows[1] is {Show:true,HeroLevel:1,KvkStatus:1},"formation_formation: 21 rows, ID 1 shown, HeroLevel 1, KvkStatus 1");
        Check(!rules.Selectable(0) && !rules.Selectable(11) && !rules.Selectable(12) && !rules.Selectable(99) && rules.Selectable(1) && rules.Selectable(17),
            "Selectable = InitFormation AllFormations (ID != 0, Show == 1)");
        Check(rules.Rows.Values.Where(r=>r.Show && r.Id>0).All(r=>r.KvkStatus<=LocalFormationRules.MinHeroKvkState),"Every shown formation is open at HeroKvkState 2");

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
        LocalCommanderStore.InitializeSchema(connection);LocalFormationStore.InitializeSchema(connection);
        var technique=NativeTechniqueResearch.FromConfiguration(Environment.GetEnvironmentVariable("ROK_RECOVERY_RULE_EXTENSIONS"),recovered.Input);
        var power=NativePowerStore.FromRecoveredOriginalInputs(connection,root2,featureRules,recovered,technique);power.Commanders=commanderRules;power.Formation=rules;
        using var commanders=new LocalCommanderStore(connection,commanderRules,speedups,heroes,power,max=>0,()=>_now);
        using var store=new LocalFormationStore(connection,rules);
        var protocol=new VersionedProtocolAdapter(input);
        var wire=new LocalFormationWire(protocol,store,commanders);
        var commanderWire=new LocalCommanderWire(protocol,commanders);
        var required=Required.Load(schemaPath,out var apiMessages);

        using var db=new NpgsqlConnection(connection);db.Open();
        object? Sql(string sql,params object[] values){using var c=new NpgsqlCommand(sql,db);foreach(var v in values)c.Parameters.AddWithValue(v);return c.ExecuteScalar();}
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
                    if(missing.Count>0)throw new InvalidDataException($"FORMATION_CHECK_FAILED required-fields {context} {d.Name}: {string.Join(",",missing)}");
                }
                list.Add(d);offset+=used;
            }
            return list;
        }
        bool Comm(Decoded d,int api,int code)=>d.Name=="ApiCommAck" && Convert.ToInt32(d.Fields["Api"])==api && Convert.ToInt32(d.Fields["Code"])==code;
        JsonObject Doc(long character,int hero)=>JsonNode.Parse((string)(Sql("SELECT message::text FROM local_commander_heroes WHERE character_id=$1 AND hero_id=$2",character,hero)??
            Sql("SELECT message::text FROM native_hero_state WHERE character_id=$1 AND hero_id=$2",character,hero)!))!.AsObject();
        string Snapshot()=>(string)Sql("""
            SELECT jsonb_build_object('heroes',(SELECT jsonb_agg(to_jsonb(t) ORDER BY character_id,hero_id) FROM local_commander_heroes t),
              'ops',(SELECT count(*) FROM local_commander_ops),'select',(SELECT jsonb_agg(to_jsonb(t) ORDER BY character_id) FROM local_formation_select t),
              'items',(SELECT jsonb_agg(to_jsonb(t) ORDER BY character_id,item_id) FROM native_item_state t))::text
            """)!;

        var formationLevel=Convert.ToInt32(Sql("SELECT coalesce(max(level),0) FROM buildings WHERE character_id=1 AND kind='46'"));
        Check(formationLevel>=1,"Fixture: character 1 owns the Formation building (level "+formationLevel+")");
        Check(Convert.ToInt64(Sql("SELECT count(*) FROM native_hero_state WHERE message ? 'Formation'"))==0,"Retained hero documents carry no HeroInfo.Formation (state before the rule)");
        var heroId=Convert.ToInt32(Sql("""
            SELECT hero_id FROM (SELECT hero_id,(message->>'Level')::int AS lv FROM native_hero_state WHERE character_id=1
              UNION ALL SELECT hero_id,(message->>'Level')::int FROM local_commander_heroes WHERE character_id=1) h ORDER BY lv DESC,hero_id LIMIT 1
            """));
        Console.WriteLine("character 1 commander "+heroId+" level "+LocalCommanderRules.Int(Doc(1,heroId),"Level"));

        // --- 4. HeroListAck.KvkState and the KvK-only replies of the gateway ---
        var session=new LocalGatewayDispatcher(protocol,new PostgresNativeGameStore(connection,1,1),new NativeWorldClock());
        var heroFields=commanderWire.MergeHeroes([],new PostgresNativeGameStore(connection,1,1));
        var list=Decode(session.HeroListFrame(heroFields),"hero-list").Single();
        Check(list.Name=="ApiHeroListAck" && Convert.ToInt32(list.Fields["KvkState"])==2 && Convert.ToInt32(list.Fields.GetValueOrDefault("HeroSeason")??0)==0,
            "ApiHeroListAck KvkState 2 (HeroSeason/tavern season unchanged 0)");
        var saved=LocalHeroKvk.Settings;
        try
        {
            LocalHeroKvk.Settings=null;
            Check(Convert.ToInt32(Decode(session.HeroListFrame(heroFields),"hero-list-off").Single().Fields.GetValueOrDefault("KvkState")??0)==0,"Rule off: KvkState 0 as before");
            byte[]? offReply;try{offReply=session.Reply(Req("ApiQuickOnlineCheckInfoReq"));}catch(Exception e) when(e is InvalidDataException or InvalidOperationException){offReply=null;}
            Check(offReply is null || !Decode(offReply,"quick-off").Any(f=>Comm(f,2253,13791)),"Rule off: no KvK-only reply for ApiQuickOnlineCheckInfoReq");
        }
        finally{LocalHeroKvk.Settings=saved;}
        Check(Decode(session.Reply(Req("ApiQuickOnlineCheckInfoReq")),"quick").Single() is var q && Comm(q,2253,13791),"ApiQuickOnlineCheckInfoReq -> CommAck AsQuickOnlineCheckNotFound (AllianceStandbyHandler 11/0 'no check')");
        Check(Decode(session.Reply(Req("ApiSkinProjectReq",new(){["SkinId"]=313,["ProjectId"]=1,["Category"]="castle"})),"skin").Single() is var sp && Comm(sp,8709,443),"ApiSkinProjectReq -> CommAck SkinProjectNotOpen");

        // --- 5. login reads (HeroFormationHandler.InitFormation/0 and the building pages) ---
        var before=Snapshot();
        var reads=new (string Req,string[] Frames,Dictionary<string,object?>? Fields)[]
        {
            ("ApiGetWarBooksListReq",["ApiGetWarBooksListAck"],null),("ApiWarBookShopReq",["ApiWarBookShopNtf","ApiCommAck"],null),
            ("ApiGetWarBookPagesReq",["ApiGetWarBookPagesAck"],new(){["Pages"]=Array.Empty<int>()}),("ApiGetFormationSelectReq",["ApiGetFormationSelectAck"],null),
            ("ApiFormationGuaranteeReq",["ApiFormationGuaranteeAck"],null),("ApiFormationDispatchDetailReq",["ApiFormationDispatchDetailNtf"],null),
            ("ApiGetTravelAutoRecycleReq",["ApiGetTravelAutoRecycleAck"],null)
        };
        var answers=new Dictionary<string,List<Decoded>>();
        foreach(var (req,frames,fields) in reads)
        {
            Check(wire.IsRead(req),"Formation read routed: "+req);
            var got=Decode(wire.ReadFor(Req(req,fields),1,1),req);
            Check(got.Select(f=>f.Name).SequenceEqual(frames),req+" -> "+string.Join("+",frames)+" with all required fields");
            answers[req]=got;
        }
        Check(Comm(answers["ApiWarBookShopReq"][1],4909,1),"WarBookShop: CommAck OK clears the callback (proto 101 has no expectedApi)");
        Check(answers["ApiFormationDispatchDetailReq"][0].Fields["Open"] is false,"Dispatch detail Open=false (HandleDispatchDetail returns, dispatch closed)");
        Check(Snapshot()==before,"Reads are mutation-free");

        // --- 6. formation selection (ApiSetFormationSelectReq / ApiGetFormationSelectReq) ---
        var actor1=new PostgresNativeGameStore(connection,1,1);
        Check(Decode(wire.Select(Req("ApiSetFormationSelectReq",new(){["Formation"]=new object[]{1,2,3}}),actor1,_now),"select").Single() is var s1 && Comm(s1,5175,1),"Select 1,2,3 -> CommAck OK");
        Check(store.Selection(1,1).SequenceEqual(new[]{1,2,3}),"Selection stored (local_formation_select)");
        Check(Decode(wire.ReadFor(Req("ApiGetFormationSelectReq"),1,1),"select-get").Single().Fields["Formation"] is IEnumerable sel &&
              sel.Cast<object>().Select(Convert.ToInt32).SequenceEqual(new[]{1,2,3}),"GetFormationSelectAck returns the stored selection");
        foreach(var (ids,why) in new[]{(new object[]{1,2,3,4},"four entries"),(new object[]{0},"id 0"),(new object[]{99},"unknown id"),(new object[]{1,1},"duplicate")})
            Check(Decode(wire.Select(Req("ApiSetFormationSelectReq",new(){["Formation"]=ids}),actor1,_now),"select-bad").Single() is var bad && Comm(bad,5175,LocalFormationRules.FormationNotFound),
                "Selection refused ("+why+") -> 7020");
        Check(store.Selection(1,1).SequenceEqual(new[]{1,2,3}),"Refused selections leave the stored one unchanged");

        // --- 7. commander formation (ApiOnWarBooksReq / ApiSaveFormationArchive / ApiUnFormationHeroReq) ---
        VersionedProtocolAdapter.GatewayFrame On(int formation,params (int Slot,string Id)[] slots)=>Req("ApiOnWarBooksReq",new(){["HeroId"]=heroId,
            ["Archive"]=new Dictionary<string,object?>{["Formation"]=formation,["Archive"]=slots.Select(s=>(object)new Dictionary<string,object?>{["Slot"]=s.Slot,["WarBookId"]=s.Id}).ToArray()}});
        void Denied(VersionedProtocolAdapter.GatewayFrame request,int state,int code,string why)
        {
            var snapshot=Snapshot();
            var (denial,result)=wire.ExecuteFor(request,1,1,"formation-denied-"+Guid.NewGuid().ToString("N"),state);
            Check(result is null && denial is not null && Decode(denial,why).Single() is var d && Comm(d,request.ApiId,code),why+" -> CommAck "+code);
            Check(Snapshot()==snapshot,why+": no change");
        }
        Denied(On(1),0,LocalFormationRules.FormationNotOpen,"HeroKvkState 0");
        Denied(On(1),1,LocalFormationRules.FormationNotOpen,"HeroKvkState 1");
        Denied(On(0),2,LocalFormationRules.FormationNotFound,"Formation 0");
        Denied(On(11),2,LocalFormationRules.FormationNotFound,"Hidden formation 11 (Show 0)");
        Denied(On(99),2,LocalFormationRules.FormationNotFound,"Unknown formation 99");
        Denied(On(1,(1,"74101002_1")),2,LocalFormationRules.WarBookNotFound,"War book in slot 1 (no war books exist)");
        Denied(On(1,(0,"")),2,LocalFormationRules.BadParam,"NoneSlot 0");
        Denied(Req("ApiOnWarBooksReq",new(){["HeroId"]=999999,["Archive"]=new Dictionary<string,object?>{["Formation"]=1}}),2,LocalFormationRules.HeroNotFound,"Unknown commander");
        var stateBefore=Doc(1,heroId)["State"]?.GetValue<int>();
        if(Sql("SELECT 1 FROM local_commander_heroes WHERE character_id=1 AND hero_id=$1",heroId) is null)
            Sql("INSERT INTO local_commander_heroes SELECT character_id,hero_id,1,message,'check','formation-check-copy',$2 FROM native_hero_state WHERE character_id=1 AND hero_id=$1",heroId,_now);
        Sql("UPDATE local_commander_heroes SET message=jsonb_set(message,'{State}','2') WHERE character_id=1 AND hero_id=$1",heroId);
        Denied(On(1),2,LocalFormationRules.HeroNotHome,"Commander not home (State 2)");
        Sql(stateBefore is null?"UPDATE local_commander_heroes SET message=message-'State' WHERE character_id=1 AND hero_id=$1"
            :"UPDATE local_commander_heroes SET message=jsonb_set(message,'{State}',to_jsonb($2::int)) WHERE character_id=1 AND hero_id=$1",
            stateBefore is null?new object[]{heroId}:new object[]{heroId,stateBefore.Value});

        var ops0=Convert.ToInt64(Sql("SELECT count(*) FROM local_commander_ops WHERE character_id=1"));
        var heroPower0=power.Read(1,1).HeroPower;
        var onRequest=On(1,(1,""),(2,""));
        var (noDenial,set)=wire.ExecuteFor(onRequest,1,1,"formation-set-1",2);
        Check(noDenial is null && set is {Operation:"hero-formation-set"},"Formation 1 on commander "+heroId+" committed");
        var setFrames=Decode(wire.Success(onRequest,set!),"on-war-books");
        Check(setFrames.Select(f=>f.Name).SequenceEqual(new[]{"ApiHeroUpdateNtf","ApiCommAck"}) && Comm(setFrames[1],4914,1),"OnWarBooks replies HeroUpdateNtf then CommAck OK (proto 21/1)");
        var wireFormation=(IReadOnlyDictionary<string,object?>)setFrames[0].Fields["Formation"]!;
        Check(Convert.ToInt32(wireFormation["Formation"])==1 && wireFormation["Archive"] is IEnumerable a1 && a1.Cast<IReadOnlyDictionary<string,object?>>().Single() is var e1 &&
              Convert.ToInt32(e1["Formation"])==1,"HeroUpdateNtf HeroInfo.Formation {Formation 1, Archive [1]} (BuildHeroFormation)");
        var doc=Doc(1,heroId);
        Check(LocalFormationRules.Active(doc)==1 && doc["Formation"]!["Archive"]!.AsArray().Count==1,"Overlay document holds the formation");
        Check(Convert.ToInt64(Sql("SELECT count(*) FROM local_commander_ops WHERE character_id=1"))==ops0+1 &&
              (string)Sql("SELECT operation FROM local_commander_ops WHERE character_id=1 AND operation_key='formation-set-1'")! =="hero-formation-set","Exactly one ledger row");
        Check(power.Read(1,1).HeroPower-heroPower0==rules.Rows[1].Power && rules.Rows[1].Power==500 && power.Read(1,1).Peak>=power.Read(1,1).Total,
            "Commander power +formation_formation.Power 500 (client GetHeroPower formationPower), peak integrated");
        var merged=commanderWire.MergeHeroes([],actor1).Single(h=>Convert.ToInt32(h["HeroId"])==heroId);
        Check(merged["Formation"] is IReadOnlyDictionary<string,object?> mf && Convert.ToInt32(mf["Formation"])==1,"Hero list after a restart (overlay merge) carries the formation");
        Check(Decode(session.HeroListFrame([merged]),"hero-list-formation").Single().Fields["Heros"] is IEnumerable hs &&
              hs.Cast<IReadOnlyDictionary<string,object?>>().Single()["Formation"] is IReadOnlyDictionary<string,object?>,"ApiHeroListAck encodes HeroInfo.Formation");

        var archiveRequest=Req("ApiSaveFormationArchive",new(){["HeroId"]=heroId,["Archive"]=new Dictionary<string,object?>{["Formation"]=4}});
        var (archiveDenial,archived)=wire.ExecuteFor(archiveRequest,1,1,"formation-archive-4",2);
        Check(archiveDenial is null && Decode(wire.Success(archiveRequest,archived!),"archive").Select(f=>f.Name).SequenceEqual(new[]{"ApiHeroUpdateNtf","ApiCommAck"}),"SaveFormationArchive 4 committed");
        doc=Doc(1,heroId);
        Check(LocalFormationRules.Active(doc)==1 && doc["Formation"]!["Archive"]!.AsArray().Select(x=>x!["Formation"]!.GetValue<int>()).SequenceEqual(new[]{1,4}),
            "Archive-only save keeps active formation 1, archive [1,4]");
        var (_,second)=wire.ExecuteFor(On(4),1,1,"formation-set-4",2);
        Check(second is not null && LocalFormationRules.Active(Doc(1,heroId))==4 && Doc(1,heroId)["Formation"]!["Archive"]!.AsArray().Count==2,"Switching to formation 4 keeps one archive entry per formation");

        // --- 8. march projection (formation.marchFormation) ---
        var projected=LocalMarchService.ProjectFormation;
        try
        {
            LocalMarchService.ProjectFormation=true;
            var marchHero=LocalMarchService.MarchHero(Doc(1,heroId),1);
            Check(marchHero.Formation==4,"Dispatch-time march hero takes the active formation 4");
            var stored=JsonNode.Parse(LocalMarchService.MarchHeroesJson([marchHero]))!.AsArray().Single()!;
            Check(stored["Formation"]!.GetValue<int>()==4,"local_marches.heroes stores the formation");
            var square=LocalMarchService.WithFormation(new(){["HeroId"]=heroId},marchHero,true);
            var troop=LocalMarchService.WithFormation(new(){["HeroId"]=heroId},marchHero,false);
            Check(square["Formation"] is Dictionary<string,object?> sf && (int)sf["Formation"]! == 4 && (int)troop["FormationId"]! == 4,"MapHeroBase.Formation {Formation 4} and TroopHero.FormationId 4");
            Check(protocol.TryDecodeFrame(protocol.Frame("ApiHeroUpdateNtf",commanders.HeroFields(Doc(1,heroId))),out var _,out _),"Updated HeroInfo still encodes");
            LocalMarchService.ProjectFormation=false;
            var plain=LocalMarchService.MarchHero(Doc(1,heroId),1);
            Check(plain.Formation==0 && !LocalMarchService.WithFormation(new(),marchHero,true).ContainsKey("Formation") &&
                  JsonNode.Parse(LocalMarchService.MarchHeroesJson([plain]))!.AsArray().Single()!["Formation"] is null,"marchFormation off: march payloads unchanged");
        }
        finally{LocalMarchService.ProjectFormation=projected;}

        // --- 9. leave the formation, other character, refused war-book commands ---
        var unRequest=Req("ApiUnFormationHeroReq",new(){["HeroId"]=heroId});
        var (unDenial,removed)=wire.ExecuteFor(unRequest,1,1,"formation-remove",2);
        Check(unDenial is null && Decode(wire.Success(unRequest,removed!),"un").Select(f=>f.Name).SequenceEqual(new[]{"ApiHeroUpdateNtf","ApiCommAck"}),"UnFormationHero committed");
        doc=Doc(1,heroId);
        Check(LocalFormationRules.Active(doc)==0 && doc["Formation"]!["Formation"]!.GetValue<int>()==0 && doc["Formation"]!["Archive"]!.AsArray().Count==2,
            "Without formation: Formation 0 present (SetForamtionShow line 882 compares it), archive kept");
        Check(power.Read(1,1).HeroPower==heroPower0,"Without formation the commander power is back to its base");
        var other=Convert.ToInt32(Sql("SELECT coalesce(max(level),0) FROM buildings WHERE character_id=2 AND kind='46'"));
        var otherHero=Sql("SELECT hero_id FROM native_hero_state WHERE character_id=2 ORDER BY hero_id LIMIT 1");
        if(other==0 && otherHero is int h2)
        {
            var snapshot=Snapshot();
            var (d2,r2)=wire.ExecuteFor(Req("ApiOnWarBooksReq",new(){["HeroId"]=h2,["Archive"]=new Dictionary<string,object?>{["Formation"]=1}}),2,2,"formation-no-building",2);
            Check(r2 is null && d2 is not null && Comm(Decode(d2,"no-building").Single(),4914,LocalFormationRules.FormationNotOpen) && Snapshot()==snapshot,"Character 2 without Formation building -> 7029, no change");
        }
        else Console.WriteLine("skip: character 2 has a Formation building or no commander");
        foreach(var (api,fields,code) in new (string,Dictionary<string,object?>,int)[]
        {
            ("ApiOffWarBookReq",new(){["WarBookId"]="x",["HeroId"]=heroId},7027),("ApiWarBooksSellReq",new(){["WarBookIds"]=new[]{"x"}},7027),
            ("ApiWarBookBuyReq",new(){["Kind"]=1,["Id"]=1,["Num"]=1},7038),("ApiTravelStartReq",new(),8),("ApiSaveWarBookPageReq",new(){["PageIndex"]=1,["PageName"]="a",
                ["FormationArchive"]=new Dictionary<string,object?>{["Formation"]=1}},8)
        })
        {
            Check(wire.IsRefused(api) && Decode(wire.Refuse(Req(api,fields)),api).Single() is var r && Comm(r,protocol.ApiId(api),code),"Refused "+api+" -> CommAck "+code);
        }
        Console.WriteLine("FORMATION_CHECKS_PASSED "+_checks);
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
