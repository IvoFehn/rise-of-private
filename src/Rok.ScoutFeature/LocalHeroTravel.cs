using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Npgsql;

// Own rule local-hero-travel-v1 (docs/local-rules/formation.md, "Heldenreise"): "Helden besuchen" of the Formation
// building (client FormationVisitHeroHandler, UIObjectFormationVisitHerosPage). Original inputs:
//  - buildingfunction_formation.TravelTimes (travels per day by building level 1..25; UnlockFunction 1 = from level 1),
//  - travel_const ap_cost (20 action points per travel, client CanVisit: PveHandler.GetAP >= GetVisitAPCost),
//    max_times (20), gacha_id (10 -> gacha_Gacha groups 233..238), gachainfo_id (4 -> gacha_GachaInfo Type 4),
//  - gacha_GachaInfo Type 4: shown probabilities 4.5 % / 16.7 % / 70.5 % / 8.3 % (LC_FORMATION_TRAVEL_WARBOOK_1..3,
//    LC_FORMATION_ITEM_BUILDING_N). Own mapping onto the groups of gacha 10: 1 = legendary (236 + 237, quality 5),
//    2 = epic (235, quality 4), 3 = elite (234, quality 3), 4 = building item (238: 60019 x15). Group 233 (speedups/
//    resources) has no shown probability and is not drawn. Within a group: weighted by gacha_Group.Odds.
//  - travel_item_story / travel_story_group: story text id of each draw (item -> StoryGroup, weighted entry; default 1).
// Own rules: AP only (TravelUseType Gem/Ticket refused), a partner commander is required (TravelNoPartner), the
// count resets at 00:00 UTC, luck points / lucky gifts / lucky partners stay off (LuckyNum 0), last 20 draws as history.
public sealed class LocalHeroTravelRules
{
    public const string Revision="local-hero-travel-v1";
    public const int TravelLocked=9900,TimesExhausted=9901,NoPartner=9902,HeroNotUnlocked=9903,PveApNotEnough=1022;
    // FormationVisitHeroHandler.TravelUseType (Lua lines 37-41): Ap 0, Gem 1, Ticket 2.
    public const int UseAp=0,UseGem=1,UseTicket=2;
    // local-warbook-rest-v1: gem travels (travel_gem_cost per n-th gem travel of the day, at most gem_max_times) and
    // travel tickets (EventChaseHandler.VisitTicketId 8329): one ticket = one ticket travel of
    // event_ChasingShopArmory_const TravelTicketTimes (120) draws ("Ein Reiseticket ermoeglicht 120 Reisen"), no action points,
    // no daily limit; the client sends Times = number of tickets (multi button min(5, owned)).
    public const int TicketItem=8329,DefaultGemCost=100;
    public int GemMaxTimes {get;}
    public int TicketTravels {get;}
    public const int MaxTicketsPerRequest=5;
    public IReadOnlyDictionary<int,long> GemCost {get;}
    public long GemCostFor(int usedToday,int times)=>Enumerable.Range(usedToday+1,times).Sum(n=>GemCost.TryGetValue(n,out var c)?c:DefaultGemCost);
    public const int HistoryLimit=20;
    public sealed record Draw(int ItemType,int ItemId,long Count,int Odds);
    public IReadOnlyDictionary<int,int> TimesByLevel {get;}
    public double ApCost {get;}
    public int MaxTimes {get;}
    public int DefaultStoryGroup {get;}
    public IReadOnlyList<(int Category,double Probability,int[] Groups)> Categories {get;}
    public IReadOnlyDictionary<int,Draw[]> Groups {get;}
    public IReadOnlyDictionary<int,int> StoryGroupOfItem {get;}
    public IReadOnlyDictionary<int,(int Id,int Odds)[]> Stories {get;}
    public IReadOnlyList<(int Id,int[] Heroes,int Weight)> LuckyGroups {get;}

    public LocalHeroTravelRules(Func<string,Dictionary<string,JsonElement>[]> table)
    {
        static int I(Dictionary<string,JsonElement> r,string k)=>r.TryGetValue(k,out var v) && v.ValueKind==JsonValueKind.Number?(int)v.GetDouble():0;
        static double D(Dictionary<string,JsonElement> r,string k)=>r.TryGetValue(k,out var v) && v.ValueKind==JsonValueKind.Number?v.GetDouble():0;
        static string S(Dictionary<string,JsonElement> r,string k)=>r.TryGetValue(k,out var v) && v.ValueKind==JsonValueKind.String?v.GetString()??"":"";
        TimesByLevel=table("buildingfunction_formation").ToDictionary(r=>I(r,"Level"),r=>I(r,"TravelTimes"));
        var consts=table("travel_const").ToDictionary(r=>S(r,"Key"),r=>D(r,"Value"));
        double C(string k)=>consts.TryGetValue(k,out var v)?v:throw new InvalidDataException("Original travel_const missing: "+k);
        ApCost=C("ap_cost");MaxTimes=(int)C("max_times");DefaultStoryGroup=(int)C("default_story_group");
        GemMaxTimes=(int)C("gem_max_times");
        TicketTravels=table("event_ChasingShopArmory_const").Where(r=>S(r,"Key")=="TravelTicketTimes" && S(r,"ZoneX") is "all" or "").Select(r=>(int)D(r,"Value")).DefaultIfEmpty(120).First();GemCost=table("travel_gem_cost").ToDictionary(r=>I(r,"Times"),r=>(long)D(r,"Cost"));
        var gacha=(int)C("gacha_id");var info=(int)C("gachainfo_id");
        var gachaGroups=table("gacha_Gacha").Where(r=>I(r,"ID")==gacha).Select(r=>I(r,"Group")).ToHashSet();
        var shown=table("gacha_GachaInfo").Where(r=>I(r,"Type")==info && S(r,"ZoneX") is "all" or "").OrderBy(r=>I(r,"ID")).Select(r=>(I(r,"ID"),D(r,"Value"))).ToArray();
        int[][] mapping=[[236,237],[235],[234],[238]];
        if(shown.Length!=mapping.Length || mapping.SelectMany(m=>m).Any(g=>!gachaGroups.Contains(g)))throw new InvalidDataException("Original hero travel gacha differs from local-hero-travel-v1");
        Categories=shown.Select((s,i)=>(s.Item1,s.Item2,mapping[i])).ToArray();
        var needed=mapping.SelectMany(m=>m).ToHashSet();
        Groups=table("gacha_Group").Where(r=>needed.Contains(I(r,"Group")) && S(r,"ZoneX") is "all" or "" && I(r,"Schema")==0)
            .GroupBy(r=>I(r,"Group")).ToDictionary(g=>g.Key,g=>g.Select(r=>new Draw(I(r,"ItemType"),I(r,"ItemID"),I(r,"ItemNum"),I(r,"Odds"))).Where(d=>d.Odds>0).ToArray());
        StoryGroupOfItem=table("travel_item_story").GroupBy(r=>I(r,"ItemId")).ToDictionary(g=>g.Key,g=>I(g.First(),"StoryGroup"));
        Stories=table("travel_story_group").GroupBy(r=>I(r,"GroupId")).ToDictionary(g=>g.Key,g=>g.Select(r=>(I(r,"Id"),Math.Max(1,I(r,"Odds")))).ToArray());
        LuckyGroups=table("travel_lucky_group").OrderBy(r=>I(r,"Id")).Select(r=>(I(r,"Id"),Enumerable.Range(1,5).Select(n=>I(r,"Hero"+n)).Where(h=>h>0).ToArray(),I(r,"Weight"))).ToArray();
        if(Groups.Count!=needed.Count || Groups.Values.Any(g=>g.Length==0) || ApCost<=0 || MaxTimes<=0 || !Stories.ContainsKey(DefaultStoryGroup))
            throw new InvalidDataException("Original hero travel tables differ from local-hero-travel-v1");
    }
    public int Times(int buildingLevel)=>Math.Min(MaxTimes,TimesByLevel.GetValueOrDefault(buildingLevel));
    public Draw Roll(Func<int,int> random)
    {
        const int Scale=1_000_000;
        var weights=Categories.Select(c=>(int)Math.Round(c.Probability*Scale)).ToArray();
        var roll=random(weights.Sum());var category=Categories.Count-1;
        for(var i=0;i<weights.Length;i++){if(roll<weights[i]){category=i;break;}roll-=weights[i];}
        var pool=Categories[category].Groups.SelectMany(g=>Groups[g]).ToArray();
        var pick=random(pool.Sum(d=>d.Odds));
        foreach(var d in pool){if(pick<d.Odds)return d;pick-=d.Odds;}
        return pool[^1];
    }
    public int Story(int itemId,Func<int,int> random)
    {
        var group=StoryGroupOfItem.TryGetValue(itemId,out var g) && Stories.ContainsKey(g)?g:DefaultStoryGroup;
        var entries=Stories[group];var pick=random(entries.Sum(e=>e.Odds));
        foreach(var e in entries){if(pick<e.Odds)return e.Id;pick-=e.Odds;}
        return entries[^1].Id;
    }
    // Lucky partner group of the day (rotation by UTC day; display only in local-hero-travel-v1).
    public (int Id,int[] Heroes) Lucky(long day)=>LuckyGroups.Count==0?(0,[]):LuckyGroups[(int)(day%LuckyGroups.Count)] is var l?(l.Id,l.Heroes):(0,[]);
}

public sealed class LocalHeroTravelStore(LocalHeroTravelRules rules,LocalWarBookStore books)
{
    public static LocalHeroTravelStore? Current {get;set;}
    public const string SchemaSql="""
        CREATE TABLE IF NOT EXISTS local_hero_travel(
          character_id bigint PRIMARY KEY REFERENCES characters(id),day bigint NOT NULL,used integer NOT NULL CHECK(used>=0),total bigint NOT NULL CHECK(total>=0),
          partner integer NOT NULL,history jsonb NOT NULL,auto_recycle jsonb NOT NULL,revision text NOT NULL,updated_ms bigint NOT NULL);
        ALTER TABLE local_hero_travel ADD COLUMN IF NOT EXISTS gem_day bigint NOT NULL DEFAULT 0;
        ALTER TABLE local_hero_travel ADD COLUMN IF NOT EXISTS gem_used integer NOT NULL DEFAULT 0;
        """;
    public LocalHeroTravelRules Rules=>rules;
    public static void InitializeSchema(string connection)
    {
        using var db=new NpgsqlConnection(connection);db.Open();using var tx=db.BeginTransaction();
        using(var c=new NpgsqlCommand("SELECT pg_advisory_xact_lock(726519048)",db,tx))c.ExecuteScalar();
        using(var c=new NpgsqlCommand(SchemaSql,db,tx))c.ExecuteNonQuery();
        tx.Commit();
    }
    public sealed record State(long Day,int Used,long Total,int Partner,JsonArray History,JsonObject AutoRecycle,int GemUsed=0);
    // local-warbook-rest-v1 (formation.warBookRest): gem and ticket travels; off = AP only (local-hero-travel-v1).
    public bool GemAndTicket {get;init;}
    private static readonly string[] RecycleKeys=["Elite","Epic","NoInscription","SingleInscription"];
    private static JsonObject DefaultRecycle()=>new(RecycleKeys.Select(k=>KeyValuePair.Create(k,(JsonNode?)false)));
    private static State Load(NpgsqlConnection db,NpgsqlTransaction? tx,long character,long day,bool forUpdate)
    {
        using var c=new NpgsqlCommand("SELECT day,used,total,partner,history::text,auto_recycle::text,gem_day,gem_used FROM local_hero_travel WHERE character_id=$1"+(forUpdate?" FOR UPDATE":""),db,tx);
        c.Parameters.AddWithValue(character);using var r=c.ExecuteReader();
        if(!r.Read())return new(day,0,0,0,[],DefaultRecycle());
        var stored=r.GetInt64(0);
        return new(day,stored==day?r.GetInt32(1):0,r.GetInt64(2),r.GetInt32(3),JsonNode.Parse(r.GetString(4))!.AsArray(),JsonNode.Parse(r.GetString(5))!.AsObject(),r.GetInt64(6)==day?r.GetInt32(7):0);
    }
    private static void Save(NpgsqlConnection db,NpgsqlTransaction tx,long character,State s,long now)
    {
        using var c=new NpgsqlCommand("""
            INSERT INTO local_hero_travel(character_id,day,used,total,partner,history,auto_recycle,revision,updated_ms,gem_day,gem_used) VALUES($1,$2,$3,$4,$5,$6::jsonb,$7::jsonb,$8,$9,$2,$10)
            ON CONFLICT(character_id) DO UPDATE SET day=excluded.day,used=excluded.used,total=excluded.total,partner=excluded.partner,history=excluded.history,
              auto_recycle=excluded.auto_recycle,revision=excluded.revision,updated_ms=excluded.updated_ms,gem_day=excluded.gem_day,gem_used=excluded.gem_used
            """,db,tx);
        foreach(var v in new object[]{character,s.Day,s.Used,s.Total,s.Partner,s.History.ToJsonString(),s.AutoRecycle.ToJsonString(),LocalHeroTravelRules.Revision,now,s.GemUsed})c.Parameters.AddWithValue(v);
        c.ExecuteNonQuery();
    }
    private int Level(NpgsqlConnection db,NpgsqlTransaction? tx,long character)
    {
        using var c=new NpgsqlCommand("SELECT coalesce(max(level),0) FROM buildings WHERE character_id=$1 AND kind=$2",db,tx);
        c.Parameters.AddWithValue(character);c.Parameters.AddWithValue(books.Formation.Settings.BuildingType.ToString(CultureInfo.InvariantCulture));
        return Convert.ToInt32(c.ExecuteScalar(),CultureInfo.InvariantCulture);
    }
    public bool Open(int heroKvkState,int level)=>heroKvkState>=LocalFormationRules.MinHeroKvkState && level>=1 && rules.Times(level)>0;

    // ApiTravelGetInfoAck (FormationVisitHeroHandler proto 5): TravelUnlocked, counts, partner, lucky group, history.
    public Dictionary<string,object?> Info(NpgsqlConnection db,long character,int heroKvkState)
    {
        var now=books.NowMs;var day=LocalWarBookStore.Day(now);var level=Level(db,null,character);
        var s=Load(db,null,character,day,false);var lucky=rules.Lucky(day);
        return new()
        {
            ["HeroList"]=lucky.Heroes.Cast<object>().ToArray(),["ParterHeroId"]=s.Partner,["TravelTimeCur"]=s.Used,
            ["HistoryList"]=s.History.Select(h=>(object)LocalWarBookWire.Fields(h!.AsObject())).ToArray(),["LuckyGroupId"]=lucky.Id,["GemTravelTimeCur"]=s.GemUsed,
            ["TravelTimeMax"]=rules.Times(level),["TravelUnlocked"]=Open(heroKvkState,level),["LuckyNum"]=0
        };
    }
    public Dictionary<string,object?> AutoRecycle(NpgsqlConnection db,long character)
    {
        var s=Load(db,null,character,0,false);
        return RecycleKeys.ToDictionary(k=>k,k=>(object?)(s.AutoRecycle[k]?.GetValue<bool>()==true));
    }

    // ApiTravelChoosePartnerReq {PartnerHeroId}: an owned commander.
    public LocalCommanderResult ChoosePartner(long account,long character,string key,int heroKvkState,int hero)=>books.Commanders.ExecuteExternal(account,character,key,
        "hero-travel-partner",new JsonObject{["PartnerHeroId"]=hero,["Revision"]=LocalHeroTravelRules.Revision},op=>
    {
        if(!Open(heroKvkState,Level(op.Db,op.Tx,character)))throw new LocalCommanderDeniedException(LocalHeroTravelRules.TravelLocked,"travel-locked");
        if(!op.HasHero(hero))throw new LocalCommanderDeniedException(LocalHeroTravelRules.HeroNotUnlocked,"partner-not-owned");
        var s=Load(op.Db,op.Tx,character,LocalWarBookStore.Day(op.Now),true);
        Save(op.Db,op.Tx,character,s with{Partner=hero},op.Now);
        return new JsonObject{["Books"]=new JsonArray(),["Reply"]=new JsonObject{["Api"]="ApiTravelChoosePartnerAck"}};
    });
    // ApiSetTravelAutoRecycleReq {Elite, Epic, NoInscription, SingleInscription}: stored client filter (proto 61/62).
    public LocalCommanderResult SetAutoRecycle(long account,long character,string key,IReadOnlyDictionary<string,object?> fields)=>books.Commanders.ExecuteExternal(account,character,key,
        "hero-travel-auto-recycle",new JsonObject{["Revision"]=LocalHeroTravelRules.Revision},op=>
    {
        var s=Load(op.Db,op.Tx,character,LocalWarBookStore.Day(op.Now),true);
        var filter=new JsonObject(RecycleKeys.Select(k=>KeyValuePair.Create(k,(JsonNode?)(fields.GetValueOrDefault(k) is true))));
        Save(op.Db,op.Tx,character,s with{AutoRecycle=filter},op.Now);
        return new JsonObject{["Books"]=new JsonArray()};
    });

    // ApiTravelStartReq {Times, UseType}: Times travels for Times x ap_cost AP; each draw is one Loot (war books are
    // created in local_war_books), StoryGroupEntryId per draw (BuildLiveTravelStoryItemList, proto 22).
    public LocalCommanderResult Start(long account,long character,string key,int heroKvkState,int times,int useType,Func<NpgsqlConnection,NpgsqlTransaction,long,double,bool> spendActionPoints)=>books.Commanders.ExecuteExternal(account,character,key,
        "hero-travel",new JsonObject{["Times"]=times,["UseType"]=useType,["Revision"]=LocalHeroTravelRules.Revision},op=>
    {
        var level=Level(op.Db,op.Tx,character);
        if(!Open(heroKvkState,level))throw new LocalCommanderDeniedException(LocalHeroTravelRules.TravelLocked,"travel-locked");
        if(useType!=LocalHeroTravelRules.UseAp && !(GemAndTicket && useType is LocalHeroTravelRules.UseGem or LocalHeroTravelRules.UseTicket))
            throw new LocalCommanderDeniedException(LocalFormationRules.BadParam,"travel-use-type");
        var s=Load(op.Db,op.Tx,character,LocalWarBookStore.Day(op.Now),true);
        if(s.Partner==0 || !op.HasHero(s.Partner))throw new LocalCommanderDeniedException(LocalHeroTravelRules.NoPartner,"travel-partner");
        if(times<1)throw new LocalCommanderDeniedException(LocalHeroTravelRules.TimesExhausted,"travel-times");
        long? gemsAfter=null;
        switch(useType)
        {
            case LocalHeroTravelRules.UseAp:
                if(s.Used+times>rules.Times(level))throw new LocalCommanderDeniedException(LocalHeroTravelRules.TimesExhausted,"travel-times");
                if(!spendActionPoints(op.Db,op.Tx,character,rules.ApCost*times))throw new LocalCommanderDeniedException(LocalHeroTravelRules.PveApNotEnough,"travel-ap");
                break;
            case LocalHeroTravelRules.UseGem:
            {
                if(s.GemUsed+times>rules.GemMaxTimes)throw new LocalCommanderDeniedException(LocalHeroTravelRules.TimesExhausted,"travel-gem-times");
                gemsAfter=LocalWarBookRest.SpendGems(op,rules.GemCostFor(s.GemUsed,times),"local-hero-travel");
                break;
            }
            default:
                if(times>LocalHeroTravelRules.MaxTicketsPerRequest)throw new LocalCommanderDeniedException(LocalFormationRules.BadParam,"travel-tickets-per-request");
                if(op.Item(LocalHeroTravelRules.TicketItem)<times)throw new LocalCommanderDeniedException(LocalCommanderRules.ItemNotEnough,"travel-ticket");
                op.ChangeItem(LocalHeroTravelRules.TicketItem,-times);
                break;
        }
        var loots=new JsonArray();var stories=new JsonArray();var created=new List<JsonObject>();var history=s.History.Select(h=>h!.DeepClone()).ToList();
        var draws=useType==LocalHeroTravelRules.UseTicket?checked(times*rules.TicketTravels):times;
        for(var n=0;n<draws;n++)
        {
            var draw=rules.Roll(books.Random);
            if(books.Rules.IsWarBook(draw.ItemId))
                for(var c=0;c<draw.Count;c++)created.Add(books.Grant(op.Db,op.Tx,character,draw.ItemId,"hero-travel",op.Now));
            else op.ChangeItem(draw.ItemId,draw.Count);
            var loot=new JsonObject{["Type"]=2,["SubType"]=draw.ItemId,["Value"]=draw.Count};
            var story=rules.Story(draw.ItemId,books.Random);
            loots.Add(loot);stories.Add(story);
            history.Add(new JsonObject{["PartnerId"]=s.Partner,["StoryGroupEntryId"]=story,["Loots"]=new JsonArray(loot.DeepClone())});
        }
        Save(op.Db,op.Tx,character,s with{Used=s.Used+(useType==LocalHeroTravelRules.UseAp?times:0),GemUsed=s.GemUsed+(useType==LocalHeroTravelRules.UseGem?times:0),Total=s.Total+draws,History=new JsonArray(history.TakeLast(LocalHeroTravelRules.HistoryLimit).ToArray())},op.Now);
        var result=new JsonObject
        {
            ["Books"]=new JsonArray(created.Select(b=>(JsonNode)b.DeepClone()).ToArray()),["PveInfo"]=character,
            ["Reply"]=new JsonObject{["Api"]="ApiTravelStartAck",["Loots"]=loots,["StoryGroupEntryId"]=stories,
                ["WarBooks"]=new JsonArray(created.Select(b=>(JsonNode)b.DeepClone()).ToArray()),["UseGem"]=useType==LocalHeroTravelRules.UseGem,["LuckyNum"]=0,["UseType"]=useType}
        };
        if(gemsAfter is long g)result["Gems"]=g;
        return result;
    });
}
