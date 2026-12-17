using System.Collections;
using System.Text.Json;
using System.Text.RegularExpressions;
using Npgsql;

// Real-database component checks for local-rankings-v1 (docs/local-rules/rankings.md) with characters 1 and 2
// on an owned disposable rok_dgwt_* clone (scripts/Test-LocalRankings.ps1). Requests/answers go through the
// original protocol schema; every answer carries all schema-required fields (recursive). No client, no socket.
public static class LocalRankingComponentChecks
{
    private const string ProtectedParent="rok_dgwt_7ef75904134f4c14a5c74f689ded7ef3";
    private static int _passed;
    private static void Check(bool ok,string name)
    {
        if(!ok)throw new InvalidOperationException("RANKINGS_CHECK_FAILED "+name);
        _passed++;Console.WriteLine("RANKINGS_CHECK_OK "+name);
    }
    private sealed record Decoded(string Name,IReadOnlyDictionary<string,object?> Fields);
    // The nine lists of UIObjectCityUIRankMainPage (LeaderboardHandler proto 0 sends them in one RankTopReq).
    private static readonly string[] Names=["Gs:1:Power","Gs:1:KillScore","Gs:1:TownCenter","As:1:Power","As:1:KillScore","As:1:Flag","Gs:1:ResCollect","Gs:1:Scenario1","Gs:1:Achieve"];

    public static void Run(string cloneReceipt,string cataloguePath,string schemaPath)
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
        var settings=LocalRankingSettings.Load(Environment.GetEnvironmentVariable("ROK_LOCAL_GAME_RULES"))??throw new InvalidDataException("rankings must be enabled in the checked config");
        using(var none=JsonDocument.Parse("{\"clientBuild\":\"1.1.12.20\"}"))Check(LocalRankingSettings.Parse(none.RootElement) is null,"without-section-nothing-enabled");
        using(var off=JsonDocument.Parse("{\"rankings\":{\"enabled\":false}}"))Check(LocalRankingSettings.Parse(off.RootElement) is null,"disabled-section-nothing-enabled");
        Check(LocalRankingStore.Parse("Gs:1:Power") is (false,1,"Power") && LocalRankingStore.Parse("As:1002:Flag") is (true,1002,"Flag") &&
              LocalRankingStore.Parse("As:1:TownCenter") is null && LocalRankingStore.Parse("event_rank_1") is null && LocalRankingStore.Parse(null) is null,
              "rank-name-format-of-GetRankName");

        using var data=NpgsqlDataSource.Create(connection);
        object? Sql(string sql,params object?[] values){using var db=data.OpenConnection();using var c=new NpgsqlCommand(sql,db);foreach(var v in values)c.Parameters.AddWithValue(v??DBNull.Value);return c.ExecuteScalar();}
        string Name(long character)=>(string)Sql("SELECT name FROM characters WHERE id=$1",character)!;
        Check(Convert.ToInt64(Sql("SELECT count(*) FROM characters WHERE id IN (1,2) AND civilization>0 AND kingdom_id=1"))==2,"fixture-two-characters-in-kingdom-1");
        var hall1=Convert.ToInt32(Sql("SELECT level FROM buildings WHERE character_id=1 AND id='1'"));var hall2=Convert.ToInt32(Sql("SELECT level FROM buildings WHERE character_id=2 AND id='1'"));

        // Alliance fixture: character 1 owns an alliance (created through the alliance store; explicit test gems).
        var allianceRules=LocalAllianceRules.LoadCatalogue(cataloguePath,LocalGameRules.Current?.Alliance??throw new InvalidDataException("alliance section required"));
        using var alliances=new LocalAllianceStore(connection,allianceRules);
        if(alliances.Player(1) is not {Alliance:>0})
        {
            Sql("UPDATE resources SET amount=greatest(amount,100000) WHERE character_id=1 AND kind='gems'");
            var abbr="R"+(char)('A'+Random.Shared.Next(26))+(char)('A'+Random.Shared.Next(26));
            Check(alliances.Create(1,1,"Rank Check "+abbr,abbr,"1",1,"",true,1,0).Code==1,"fixture-alliance-created-for-character-1");
        }
        var p1=alliances.Player(1)!;var p2=alliances.Player(2)!;

        // Power stub: the values the client test showed (35.783 / 24.658); real power comes from NativePowerStore.
        long Power(long account,long character)=>character==1?35_783:character==2?24_658:0;
        var achievements=new Dictionary<int,long>{[1]=5,[2]=10};
        using var store=new LocalRankingStore(connection,settings,Power,alliances,id=>achievements.GetValueOrDefault(id));
        var protocol=new VersionedProtocolAdapter(schemaPath);
        var wire=new LocalRankingWire(protocol,store);
        var required=Required.Load(schemaPath,out var apiMessages);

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
                if(!protocol.TryDecodeFrame(bytes.AsSpan(offset),out var frame,out var used) || frame is null || used<=0)throw new InvalidDataException("Undecodable frame");
                var d=new Decoded(frame.ApiName??"",frame.Fields??new Dictionary<string,object?>());
                var missing=required.Missing(apiMessages[d.Name]!,d.Fields);
                if(missing.Count>0)throw new InvalidOperationException($"RANKINGS_CHECK_FAILED required-fields {context} {d.Name}: {string.Join(",",missing)}");
                list.Add(d);offset+=used;
            }
            return list;
        }
        IReadOnlyDictionary<string,object?> Data(IReadOnlyDictionary<string,object?> item,string message)
        {
            var fields=protocol.DecodePayload(message,(byte[])item["Value"]!);
            var missing=required.Missing(message,fields);
            if(missing.Count>0)throw new InvalidOperationException("RANKINGS_CHECK_FAILED required-fields "+message+": "+string.Join(",",missing));
            return fields;
        }
        static List<IReadOnlyDictionary<string,object?>> L(IReadOnlyDictionary<string,object?> f,string k)=>
            f.GetValueOrDefault(k) is IEnumerable e and not string?e.Cast<IReadOnlyDictionary<string,object?>>().ToList():[];
        static long N(object? v)=>Convert.ToInt64(v);

        // R: routing — kingdom rank names only; event leaderboards keep their 220 (LocalEventWire).
        Check(LocalRankingWire.Handles(Req("ApiRankTopReq",new(){["RankNames"]=Names})) &&
              LocalRankingWire.Handles(Req("ApiRankRangeReq",new(){["RankName"]="Gs:1:Power",["From"]=1L,["To"]=100L})) &&
              !LocalRankingWire.Handles(Req("ApiRankRangeReq",new(){["RankName"]="event_power_1",["From"]=1L,["To"]=100L})),"routing-kingdom-names-only");

        // A: 227 RankTopReq of the ranking window: own values (RankTopNtf) first, then one brief per list with entries.
        var top=Decode(wire.Handle(Req("ApiRankTopReq",new(){["RankNames"]=Names}),1),"227");
        Check(top.Select(t=>t.Name).SequenceEqual(["ApiRankTopNtf","ApiRankTopAck"]),"rank-top-ntf-then-ack");
        var mine=top[0].Fields;
        Check(N(mine["PlayerPower"])==35_783 && N(mine["TownCenterLevel"])==hall1 && N(mine["AlliancePower"])==35_783+(p2.Alliance==p1.Alliance?24_658:0),
              "myself-point-power-level-alliance (Energie statt 0)");
        var briefs=L(top[1].Fields,"Lists").ToDictionary(b=>(string)b["RankName"]!);
        Check(briefs.ContainsKey("Gs:1:Power") && briefs.ContainsKey("Gs:1:TownCenter") && briefs.ContainsKey("As:1:Power"),"briefs-for-power-level-alliance-power");
        Check(!briefs.ContainsKey("Gs:1:Scenario1"),"no-brief-without-entries (SelfItem.Value is parsed)");
        Check(briefs.Values.All(b=>b.ContainsKey("SelfItem")),"every-brief-has-self-item");
        var leader=Data((IReadOnlyDictionary<string,object?>)briefs["Gs:1:Power"]["SelfItem"]!,"RankDataPlayer");
        Check(leader["Name"] as string==Name(1) && N(briefs["Gs:1:Power"]["Total"])==2,"power-leader-is-character-1-of-2");
        Check(leader["AName"] as string==p1.AllianceName && leader["Abbr"] as string==p1.AllianceAbbr,"leader-alliance-name-and-abbr");
        var allianceLeader=Data((IReadOnlyDictionary<string,object?>)briefs["As:1:Power"]["SelfItem"]!,"RankDataAlliance");
        Check(allianceLeader["Abbr"] is string { Length:>0 } && allianceLeader["Name"] is string { Length:>0 } && allianceLeader["OwnerName"] as string==Name(p1.Alliance==0?1:alliances.Alliance(p1.Alliance)!.Owner),
              "alliance-leader-name-abbr-owner");

        // B: 220 RankRangeReq (detail page): order, Score, SelfItem of the asking player.
        List<Decoded> Range(long character,string name,long from=1,long to=100,long self=0)=>
            Decode(wire.Handle(Req("ApiRankRangeReq",new(){["RankName"]=name,["SelfId"]=self==0?LocalRankingStore.PlayerId(character):self,["From"]=from,["To"]=to}),character),"220 "+name);
        var power1=Range(1,"Gs:1:Power").Single();
        var list=L(power1.Fields,"List");
        Check(power1.Name=="ApiRankListAck" && list.Count==2 && N(list[0]["Rank"])==1 && N(list[0]["Id"])==1_000_001 && N(list[0]["Score"])==35_783 &&
              N(list[1]["Rank"])==2 && N(list[1]["Id"])==1_000_002 && N(list[1]["Score"])==24_658,"power-list-order-and-values");
        Check(Data(list[1],"RankDataPlayer")["Name"] as string==Name(2) && N(list[0]["PreRank"])==1,"power-list-names-prerank");
        Check(power1.Fields["SelfItem"] is IReadOnlyDictionary<string,object?> s1 && N(s1["Rank"])==1,"self-item-character-1-rank-1");
        var power2=Range(2,"Gs:1:Power").Single();
        Check(power2.Fields["SelfItem"] is IReadOnlyDictionary<string,object?> s2 && N(s2["Rank"])==2 && N(s2["Score"])==24_658,"self-item-character-2-rank-2");
        Check(L(Range(1,"Gs:1:Power",2,2).Single().Fields,"List").Select(i=>N(i["Rank"])).SequenceEqual([2L]),"range-from-to");
        var level=L(Range(1,"Gs:1:TownCenter").Single().Fields,"List");
        Check(level.Count==2 && level.All(i=>(long)Math.Floor(N(i["Score"])/1e10)==(N(i["Id"])==1_000_001?hall1:hall2)) &&
              (hall1==hall2?N(level[0]["Id"])==1_000_001:N(level[0]["Id"])==(hall1>hall2?1_000_001:1_000_002)),"city-level-score-scaled-1e10 (OnFetchAck modf)");
        var alliancePower=L(Range(1,"As:1:Power",self:p1.Alliance).Single().Fields,"List");
        Check(alliancePower.Count>=1 && alliancePower.Any(i=>N(i["Id"])==p1.Alliance),"alliance-power-list-contains-own-alliance");
        // local-rankings-v2: Flag = finished alliance flags (local_alliance_buildings type 1 done), Tech = research donations.
        bool Has(string table)=>Sql("SELECT to_regclass('public.'||$1) IS NOT NULL",table) is true;
        var flagRows=Has("local_alliance_buildings")?Convert.ToInt64(Sql("SELECT count(*) FROM local_alliance_buildings b JOIN local_alliances a ON a.id=b.alliance_id WHERE b.type=1 AND b.state='done' AND a.kingdom_id=1 AND a.disbanded_ms IS NULL")):0;
        var flagList=L(Range(1,"As:1:Flag").Single().Fields,"List");
        Check(flagRows==0?flagList.Count==0 && !Range(1,"As:1:Flag").Single().Fields.ContainsKey("SelfItem"):flagList.Sum(i=>N(i["Score"]))==flagRows,
              "flags-board-counts-finished-flags rows="+flagRows);
        var ownFlags=p1.Alliance==0 || !Has("local_alliance_buildings")?0:Convert.ToInt64(Sql("SELECT count(*) FROM local_alliance_buildings WHERE alliance_id=$1 AND type=1 AND state='done'",p1.Alliance));
        Check(N(mine["AllianceFlag"])==ownFlags,"myself-point-alliance-flag="+ownFlags);
        Check(LocalRankingStore.Parse("As:1001:Tech") is (true,1001,"Tech") && LocalRankingStore.Parse("Gs:1:Tech") is null,"tech-board-name-alliance-only");
        var techSum=Has("local_alliance_donations")?Convert.ToInt64(Sql("SELECT coalesce(sum(d.contribution),0)::bigint FROM local_alliance_donations d JOIN local_alliances a ON a.id=d.alliance_id WHERE a.disbanded_ms IS NULL AND a.kingdom_id IN (SELECT DISTINCT kingdom_id FROM characters WHERE civilization>0)")):0;
        var techList=L(Range(1,"As:1001:Tech").Single().Fields,"List");
        Check(techList.Sum(i=>N(i["Score"]))==techSum && techList.Zip(techList.Skip(1)).All(p=>N(p.First["Score"])>=N(p.Second["Score"])) &&
              techList.All(i=>Data(i,"RankDataAlliance")["Name"] is string {Length:>0}),"tech-board-research-donations-all-kingdoms sum="+techSum);

        // C: achievements = sum of achievement_Achievement.Score of the completed rows.
        // Same DDL as LocalProgressStore (local-achievements-v1) when the clone never ran it.
        Sql("CREATE TABLE IF NOT EXISTS local_achievement_v1_completed(character_id bigint NOT NULL REFERENCES characters(id),achievement_id integer NOT NULL,completed_ms bigint NOT NULL CHECK(completed_ms>0),PRIMARY KEY(character_id,achievement_id))");
        {
            Sql("DELETE FROM local_achievement_v1_completed WHERE character_id IN (1,2) AND achievement_id IN (1,2)");
            Sql("INSERT INTO local_achievement_v1_completed(character_id,achievement_id,completed_ms) VALUES(2,2,1),(1,1,1)");
            var ach=L(Range(1,"Gs:1:Achieve").Single().Fields,"List");
            Check(ach.Count>=2 && N(ach[0]["Id"])==1_000_002 && (long)Math.Floor(N(ach[0]["Score"])/1e10)==10 && (long)Math.Floor(N(ach[1]["Score"])/1e10)==5,"achievement-score-sum-character-2-first");
            Sql("DELETE FROM local_achievement_v1_completed WHERE character_id IN (1,2) AND achievement_id IN (1,2) AND completed_ms=1");
        }

        // D: unknown rank name -> empty list, no SelfItem.
        var unknown=Decode(wire.Handle(Req("ApiRankRangeReq",new(){["RankName"]="Gs:1:Nothing",["From"]=1L,["To"]=10L}),1),"220-unknown").Single();
        Check(L(unknown.Fields,"List").Count==0 && !unknown.Fields.ContainsKey("SelfItem"),"unknown-name-empty");

        // E: local-player-search-v1 — 8032 ApiSearchPlayerReq / 8007 ApiSearchNameReq (Mode: Prefix 1, Full 2, Fuzzy 3, IdName 4).
        var name2=Name(2);var civ2=Convert.ToInt32(Sql("SELECT civilization FROM characters WHERE id=2"));
        Check(LocalRankingWire.Handles(Req("ApiSearchPlayerReq",new(){["Mode"]=1,["name"]="x"})) && LocalRankingWire.Handles(Req("ApiSearchNameReq",new(){["Mode"]=1,["name"]="x"})),
              "routing-search-player-8032-and-search-name-8007");
        List<Decoded> Find(long character,string api,int mode,string text)=>Decode(wire.Handle(Req(api,new(){["Mode"]=mode,["name"]=text,["ServerId"]=1}),character),api+" "+text);
        var prefix=Find(1,"ApiSearchPlayerReq",1,name2[..Math.Min(3,name2.Length)].ToUpperInvariant()).Single();
        var hits=L(prefix.Fields,"List");
        Check(prefix.Name=="ApiSearchPlayerAck" && hits.Count>=1,"search-prefix-case-insensitive-finds-character-2");
        var hit=hits.Select(h=>(IReadOnlyDictionary<string,object?>)h["Player"]!).First(p=>N(p["PlayerId"])==1_000_002);
        Check(hit["Name"] as string==name2 && N(hit["Power"])==24_658 && N(hit["TownCenterLevel"])==hall2 && N(hit["Civilization"])==civ2 &&
              N(hit["ServerId"])==1 && hit["Avatar"] is string { Length:>0 },"search-result-fields-name-power-level-civilization-avatar");
        var abbrRow=hits.First(h=>N(((IReadOnlyDictionary<string,object?>)h["Player"]!)["PlayerId"])==1_000_002);
        Check((abbrRow.GetValueOrDefault("Abbr") as string??"")==(p2.Alliance>0?p2.AllianceAbbr:""),"search-result-alliance-abbr");
        Check(L(Find(2,"ApiSearchPlayerReq",1,name2).Single().Fields,"List").All(h=>N(((IReadOnlyDictionary<string,object?>)h["Player"]!)["PlayerId"])!=1_000_002),
              "search-excludes-the-searcher");
        Check(L(Find(1,"ApiSearchPlayerReq",2,name2).Single().Fields,"List").Count==1 &&
              (name2.Length<2 || L(Find(1,"ApiSearchPlayerReq",2,name2[..^1]).Single().Fields,"List").Count==0),"search-full-mode-exact-name-only");
        Check(name2.Length<3 || L(Find(1,"ApiSearchPlayerReq",3,name2[1..^1]).Single().Fields,"List").Any(h=>N(((IReadOnlyDictionary<string,object?>)h["Player"]!)["PlayerId"])==1_000_002),
              "search-fuzzy-mode-contains");
        Check(L(Find(1,"ApiSearchPlayerReq",4,"1000002").Single().Fields,"List").Any(h=>N(((IReadOnlyDictionary<string,object?>)h["Player"]!)["PlayerId"])==1_000_002),
              "search-idname-mode-by-player-id");
        Check(L(Find(1,"ApiSearchPlayerReq",1,"%").Single().Fields,"List").Count==0 && L(Find(1,"ApiSearchPlayerReq",1,"  ").Single().Fields,"List").Count==0,
              "search-wildcards-escaped-and-empty-text-no-result");
        var names=Find(1,"ApiSearchNameReq",1,name2).Single();
        Check(names.Name=="ApiSearchNameAck" && L(names.Fields,"List").Any(n=>N(n["Id"])==1_000_002 && n["name"] as string==name2),"search-name-8007-id-and-name");
        Console.WriteLine("RANKINGS_COMPONENT_CHECKS_PASSED="+_passed);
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
