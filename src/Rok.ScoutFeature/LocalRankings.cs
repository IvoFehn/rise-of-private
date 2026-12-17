using System.Collections;
using System.Text.Json;
using Npgsql;

// Own rule local-rankings-v1 (docs/local-rules/rankings.md): the kingdom leaderboards of the original
// ranking window (LeaderboardHandler / UIObjectCityUIRankMainPage / UIObjectCityUIRankPage1) from the
// current database state. Rank names follow LeaderboardHandler.GetRankName (proto 10):
// "<Gs|As>:<serverId>:<Power|KillScore|TownCenter|Flag|ResCollect|Help|Scenario1|Achieve|Tech>".
public sealed record LocalRankingSettings(string Revision,int MaxRange)
{
    public static LocalRankingSettings? Load(string? path)
    {
        if(string.IsNullOrWhiteSpace(path))return null;
        using var doc=JsonDocument.Parse(File.ReadAllBytes(path));
        return Parse(doc.RootElement);
    }
    public static LocalRankingSettings? Parse(JsonElement root)
    {
        if(!root.TryGetProperty("rankings",out var r) || !r.GetProperty("enabled").GetBoolean())return null;
        var revision=r.GetProperty("revision").GetString()??"";
        if(!revision.StartsWith("local-rankings-",StringComparison.Ordinal))throw new InvalidDataException("rankings.revision must start with local-rankings-");
        var range=r.GetProperty("maxRange").GetInt32();
        if(range is <1 or >1000)throw new InvalidDataException("rankings.maxRange out of range");
        return new(revision,range);
    }
}

public static class LocalRankingService{public static LocalRankingStore? Current{get;set;}}

public sealed record LocalRankPlayer(long Character,string Name,int Kingdom,int HallLevel,long Power,long Alliance,string AllianceName,string AllianceAbbr,
    long Kills,long Gathered,long Helps,long Scenario,long Achievement);
public sealed record LocalRankAlliance(long Id,string Name,string Abbr,string Logo,long Owner,string OwnerName,int Kingdom,long Power,long Kills,long Flags,long Tech=0);
// One ranked entity: wire Id (PlayerId or alliance id), raw value, rank 1..n.
public sealed record LocalRankEntry(long Id,long Value,long Rank,LocalRankPlayer? Player,LocalRankAlliance? Alliance);

public sealed class LocalRankingStore(string connection,LocalRankingSettings settings,Func<long,long,long> power,LocalAllianceStore? alliances,
    Func<int,long>? achievementScore) : IDisposable
{
    private readonly NpgsqlDataSource _data=NpgsqlDataSource.Create(connection);
    public LocalRankingSettings Settings=>settings;
    // King of Exploration (Scenario1): total Expedition stars (local-expedition-v1); null keeps 0.
    public static Func<NpgsqlConnection,long,long>? ScenarioScore {get;set;}
    public void Dispose()=>_data.Dispose();
    public static long PlayerId(long character)=>1_000_000+character;
    // achievement_Achievement.Score of a completed achievement (0 for unknown ids).
    public static Func<int,long> AchievementScores(IEnumerable<(int Id,long Score)> rows)
    {var map=rows.ToDictionary(r=>r.Id,r=>r.Score);return id=>map.GetValueOrDefault(id);}

    public static readonly string[] PlayerMetrics=["Power","KillScore","TownCenter","ResCollect","Help","Scenario1","Achieve"];
    public static readonly string[] AllianceMetrics=["Power","KillScore","Flag","Tech"];
    // LeaderboardHandler.OnFetchAck (proto 9) divides these list scores by 1e10 (value plus tie-break below).
    public static bool Scaled(string metric)=>metric is "TownCenter" or "Scenario1" or "Achieve";

    public LocalRankPlayer[] Players(int kingdom)
    {
        using var db=_data.OpenConnection();
        var journal=Exists(db,"local_progress_v1_events");var achievements=Exists(db,"local_achievement_v1_completed");
        var combat=Exists(db,"local_combat_players");var marches=Exists(db,"local_marches");
        var rows=new List<(long Id,long Account,string Name,int Kingdom)>();
        using(var c=new NpgsqlCommand("SELECT id,account_id,name,kingdom_id FROM characters WHERE civilization>0 AND kingdom_id=$1 ORDER BY id",db))
        {
            c.Parameters.AddWithValue(kingdom);using var r=c.ExecuteReader();
            while(r.Read())rows.Add((r.GetInt64(0),r.GetInt64(1),r.GetString(2),r.GetInt32(3)));
        }
        var list=new List<LocalRankPlayer>();
        foreach(var (id,account,name,k) in rows)
        {
            var hall=Scalar(db,"SELECT level FROM buildings WHERE character_id=$1 AND id='1'",id) is int h?h:1;
            long allianceId=0;string allianceName="",abbr="";
            if(alliances is not null && alliances.Player(id) is { } p){allianceId=p.Alliance;allianceName=p.AllianceName;abbr=p.AllianceAbbr;}
            long Sum(string kind)=>journal?Convert.ToInt64(Scalar(db,"SELECT coalesce(sum(amount),0) FROM local_progress_v1_events WHERE character_id=$1 AND kind=$2",id,kind)):0;
            long achieve=0;
            if(achievements && achievementScore is not null)
            {
                using var c=new NpgsqlCommand("SELECT achievement_id FROM local_achievement_v1_completed WHERE character_id=$1",db);
                c.Parameters.AddWithValue(id);using var r=c.ExecuteReader();while(r.Read())achieve+=achievementScore(r.GetInt32(0));
            }
            long playerPower;try{playerPower=power(account,id);}catch(Exception e) when(e is InvalidDataException or InvalidOperationException or UnauthorizedAccessException or KeyNotFoundException){playerPower=0;}
            // Own rule: kill score = defeated barbarians (local_combat_players.kills) + journal kill-units; gathering = resources
            // carried home and credited by local marches (purpose 'gather').
            var kills=(combat?Convert.ToInt64(Scalar(db,"SELECT coalesce(max(kills),0)::bigint FROM local_combat_players WHERE character_id=$1",id)):0)+Sum(LocalProgressKinds.KillUnits);
            var gathered=marches?Convert.ToInt64(Scalar(db,"SELECT coalesce(sum(carried),0)::bigint FROM local_marches WHERE character_id=$1 AND purpose='gather' AND credited_ms IS NOT NULL",id)):0;
            list.Add(new(id,name,k,hall,playerPower,allianceId,allianceName,abbr,kills,gathered,
                alliances?.HelpsGivenTotal(id)??0,ScenarioScore?.Invoke(db,id)??0,achieve));
        }
        return list.ToArray();
    }

    public LocalRankAlliance[] Alliances(int kingdom,LocalRankPlayer[] players)
    {
        if(alliances is null)return [];
        // local-rankings-v2: finished alliance flags (local_alliance_buildings type 1, state done) and research donations
        // (local_alliance_donations.contribution) per alliance; 0 without the tables.
        Dictionary<long,long> flags=[],tech=[];
        using(var db=_data.OpenConnection())
        {
            if(Exists(db,"local_alliance_buildings"))flags=PerAlliance(db,"SELECT alliance_id,count(*)::bigint FROM local_alliance_buildings WHERE type=1 AND state='done' GROUP BY alliance_id");
            if(Exists(db,"local_alliance_donations"))tech=PerAlliance(db,"SELECT alliance_id,coalesce(sum(contribution),0)::bigint FROM local_alliance_donations GROUP BY alliance_id");
        }
        return alliances.Alliances(kingdom,limit:100_000).Select(a=>
        {
            var members=players.Where(p=>p.Alliance==a.Id).ToArray();
            var owner=players.FirstOrDefault(p=>p.Character==a.Owner)?.Name??alliances.Player(a.Owner)?.Name??"";
            return new LocalRankAlliance(a.Id,a.Name,a.Abbr,a.Logo,a.Owner,owner,a.Kingdom,members.Sum(m=>m.Power),members.Sum(m=>m.Kills),
                flags.GetValueOrDefault(a.Id),tech.GetValueOrDefault(a.Id));
        }).ToArray();
    }
    private static Dictionary<long,long> PerAlliance(NpgsqlConnection db,string sql)
    {
        using var c=new NpgsqlCommand(sql,db);using var r=c.ExecuteReader();var map=new Dictionary<long,long>();
        while(r.Read())map[r.GetInt64(0)]=r.GetInt64(1);return map;
    }
    // Tech (K1_TECH_DONATE, "As:<LostlandId>:Tech" from UIObjectKvkResearchPage): the id names the Lost Kingdom, not a home
    // kingdom, so the board lists the alliances of every home kingdom (own rule local-rankings-v2).
    public int[] Kingdoms()
    {
        using var db=_data.OpenConnection();using var c=new NpgsqlCommand("SELECT DISTINCT kingdom_id FROM characters WHERE civilization>0 ORDER BY 1",db);
        using var r=c.ExecuteReader();var list=new List<int>();while(r.Read())list.Add(r.GetInt32(0));return list.ToArray();
    }

    public int KingdomOf(long character)
    {using var db=_data.OpenConnection();return Scalar(db,"SELECT kingdom_id FROM characters WHERE id=$1",character) is int k?k:1;}

    // ---- Player search (local-player-search-v1, docs/local-rules/rankings.md) ----------------------------
    // SearchNameMode (protocol enum): Prefix 1, Full 2, Fuzzy 3, IdName 4. Own rule: case-insensitive name match
    // over characters with a civilization in the kingdom, without the searcher; exact names first, then shorter
    // names, then older characters; at most `limit` results. IdName also matches the PlayerId (1000000+id).
    public const int SearchLimit=50;
    public (LocalRankPlayer Player,int Civilization)[] Search(string text,int mode,int kingdom,long exclude,int limit=SearchLimit)
    {
        text=text.Trim();
        if(text.Length==0)return [];
        var lower=text.ToLowerInvariant();
        var escaped=lower.Replace("\\","\\\\").Replace("%","\\%").Replace("_","\\_");
        var pattern=mode switch{2=>escaped,3 or 4=>"%"+escaped+"%",_=>escaped+"%"};
        long idMatch=mode==4 && long.TryParse(text,System.Globalization.NumberStyles.None,System.Globalization.CultureInfo.InvariantCulture,out var pid)?pid-1_000_000:-1;
        var hits=new List<(long Id,string Name,int Civ)>();
        using(var db=_data.OpenConnection())
        using(var c=new NpgsqlCommand("""
            SELECT id,name,civilization FROM characters WHERE civilization>0 AND kingdom_id=$1 AND id<>$2 AND (lower(name) LIKE $3 OR id=$4)
            ORDER BY (lower(name)=$5) DESC,length(name),id LIMIT $6
            """,db))
        {
            c.Parameters.AddWithValue(kingdom);c.Parameters.AddWithValue(exclude);c.Parameters.AddWithValue(pattern);
            c.Parameters.AddWithValue(idMatch);c.Parameters.AddWithValue(lower);c.Parameters.AddWithValue(limit);
            using var r=c.ExecuteReader();
            while(r.Read())hits.Add((r.GetInt64(0),r.GetString(1),r.GetInt32(2)));
        }
        if(hits.Count==0)return [];
        var players=Players(kingdom).ToDictionary(p=>p.Character);
        return hits.Where(h=>players.ContainsKey(h.Id)).Select(h=>(players[h.Id],h.Civ)).ToArray();
    }

    public static (bool Alliance,int Server,string Metric)? Parse(string? rankName)
    {
        var parts=(rankName??"").Split(':');
        if(parts.Length!=3 || parts[0] is not ("Gs" or "As") || !int.TryParse(parts[1],out var server))return null;
        var alliance=parts[0]=="As";
        if(!(alliance?AllianceMetrics:PlayerMetrics).Contains(parts[2]))return null;
        return (alliance,server,parts[2]);
    }

    // Own rule: value desc, then the older character/alliance (lower id) first; entries with value 0 are not ranked.
    public LocalRankEntry[] Rank(string rankName,(LocalRankPlayer[] Players,LocalRankAlliance[] Alliances)? state=null)
    {
        if(Parse(rankName) is not { } r)return [];
        var players=state?.Players??Players(r.Server);
        if(r.Alliance)
        {
            var list=r.Metric=="Tech"?Kingdoms().SelectMany(k=>Alliances(k,Players(k))).ToArray():state?.Alliances??Alliances(r.Server,players);
            return Order(list.Select(a=>(a.Id,r.Metric switch{"Power"=>a.Power,"KillScore"=>a.Kills,"Tech"=>a.Tech,_=>a.Flags},(LocalRankPlayer?)null,(LocalRankAlliance?)a)));
        }
        return Order(players.Select(p=>(PlayerId(p.Character),r.Metric switch
        {
            "Power"=>p.Power,"KillScore"=>p.Kills,"TownCenter"=>p.HallLevel,"ResCollect"=>p.Gathered,"Help"=>p.Helps,"Scenario1"=>p.Scenario,_=>p.Achievement
        },(LocalRankPlayer?)p,(LocalRankAlliance?)null)));
    }
    private static LocalRankEntry[] Order(IEnumerable<(long Id,long Value,LocalRankPlayer? P,LocalRankAlliance? A)> items)=>
        items.Where(i=>i.Value>0).OrderByDescending(i=>i.Value).ThenBy(i=>i.Id).Select((i,n)=>new LocalRankEntry(i.Id,i.Value,n+1,i.P,i.A)).ToArray();

    private static bool Exists(NpgsqlConnection db,string table)=>Scalar(db,"SELECT to_regclass('public.'||$1) IS NOT NULL",table) is true;
    private static object? Scalar(NpgsqlConnection db,string sql,params object[] values)
    {using var c=new NpgsqlCommand(sql,db);foreach(var v in values)c.Parameters.AddWithValue(v);return c.ExecuteScalar();}
}

// Wire for 227 RankTopReq (LeaderboardHandler protos 0/2) and 220 RankRangeReq (protos 8/9/14).
public sealed class LocalRankingWire(VersionedProtocolAdapter protocol,LocalRankingStore store)
{
    public LocalRankingStore Store=>store;
    // 220 is shared with event leaderboards (LocalEventWire): only kingdom rank names ("Gs:"/"As:") are taken here.
    // local-player-search-v1: 8007 ApiSearchNameReq (UserHandler proto 76) and 8032 ApiSearchPlayerReq (PlayerInfoHandler
    // proto 19 "search governor", AllianceHandler proto 102 invitations, TitleAppointHandler proto 36).
    public const int SearchNameApi=8007,SearchPlayerApi=8032;
    public static bool Handles(VersionedProtocolAdapter.GatewayFrame frame)=>frame.ApiId is 227 or SearchNameApi or SearchPlayerApi ||
        frame.ApiId==220 && LocalRankingStore.Parse(frame.Fields?.GetValueOrDefault("RankName") as string) is not null;

    public byte[] Handle(VersionedProtocolAdapter.GatewayFrame frame,long character)
    {
        var f=frame.Fields??new Dictionary<string,object?>();
        if(frame.ApiId is SearchNameApi or SearchPlayerApi)return Search(frame.ApiId,f,character);
        var players=store.Players(Kingdom(character));
        var self=players.FirstOrDefault(p=>p.Character==character);
        if(frame.ApiId==227)
        {
            var names=(f.GetValueOrDefault("RankNames") is IEnumerable e and not string?e.OfType<string>():[]).Distinct().ToArray();
            var cache=new Dictionary<int,(LocalRankPlayer[],LocalRankAlliance[])>();
            var lists=new List<object>();
            foreach(var name in names)
            {
                if(LocalRankingStore.Parse(name) is not { } parsed)continue;
                if(!cache.TryGetValue(parsed.Server,out var state)){var ps=store.Players(parsed.Server);state=(ps,store.Alliances(parsed.Server,ps));cache[parsed.Server]=state;}
                var ranked=store.Rank(name,state);
                // OnTopRankAck parses SelfItem.Value of every brief (the leader shown on the main page): a brief needs an entry.
                if(ranked.Length==0)continue;
                var top=Item(ranked[0],parsed.Metric);
                lists.Add(new Dictionary<string,object?>{["RankName"]=name,["List"]=new object[]{top},["SelfItem"]=top,["Total"]=(long)ranked.Length});
            }
            return MyselfPoint(self,players).Concat(protocol.Frame("ApiRankTopAck",new Dictionary<string,object?>{["Lists"]=lists.ToArray()})).ToArray();
        }
        var rankName=f.GetValueOrDefault("RankName") as string;
        var from=Math.Max(1,L(f,"From"));var to=Math.Min(L(f,"To"),from+store.Settings.MaxRange-1);
        var reply=new Dictionary<string,object?>{["List"]=Array.Empty<object>()};
        if(LocalRankingStore.Parse(rankName) is { } r)
        {
            var ranked=store.Rank(rankName!,r.Server==self?.Kingdom?(players,store.Alliances(r.Server,players)):null);
            reply["List"]=ranked.Where(x=>x.Rank>=from && x.Rank<=to).Select(x=>(object)Item(x,r.Metric)).ToArray();
            var selfId=L(f,"SelfId");
            if(ranked.FirstOrDefault(x=>x.Id==selfId) is { } mine)reply["SelfItem"]=Item(mine,r.Metric);
        }
        return protocol.Frame("ApiRankListAck",reply);
    }

    // RankTopNtf -> LeaderboardHandler.HandleMyselfPointNtf (proto 13): the own values shown under each list.
    public byte[] MyselfPoint(LocalRankPlayer? self,LocalRankPlayer[] players)
    {
        var members=self is {Alliance:>0}?players.Where(p=>p.Alliance==self.Alliance).ToArray():[];
        var flags=self is {Alliance:>0}?store.Alliances(self.Kingdom,players).FirstOrDefault(a=>a.Id==self.Alliance)?.Flags??0L:0L;
        return protocol.Frame("ApiRankTopNtf",new Dictionary<string,object?>
        {
            ["PlayerPower"]=self?.Power??0L,["PlayerKill"]=self?.Kills??0L,["TownCenterLevel"]=self?.HallLevel??1,
            ["AlliancePower"]=members.Sum(m=>m.Power),["AllianceKill"]=members.Sum(m=>m.Kills),["AllianceFlag"]=flags,
            ["ResCollect"]=self?.Gathered??0L,["Help"]=self?.Helps??0L,["ScenarioTop"]=self?.Scenario??0L,["AchieveScore"]=self?.Achievement??0L,
            ["PlayerKillScore"]=self?.Kills??0L,["AllianceKillScore"]=members.Sum(m=>m.Kills)
        });
    }

    public Dictionary<string,object?> Item(LocalRankEntry e,string metric)
    {
        // Tie-break below 1e10 keeps the ranking order inside equal scaled values.
        var score=LocalRankingStore.Scaled(metric)?checked(e.Value*10_000_000_000L+Math.Max(0,9_999_999_999L-e.Rank)):e.Value;
        byte[] value;
        if(e.Alliance is { } a)
            value=protocol.Encode("RankDataAlliance",new Dictionary<string,object?>{["Name"]=a.Name,["Abbr"]=a.Abbr,["Logo"]=a.Logo,
                ["OwnerId"]=LocalRankingStore.PlayerId(a.Owner),["OwnerName"]=a.OwnerName,["OriServerId"]=a.Kingdom,["Power"]=a.Power,["TerritoryCnt"]=a.Flags});
        else
        {
            var p=e.Player!;
            var data=new Dictionary<string,object?>{["Name"]=p.Name,["Avatar"]=LocalAvatar.Of(p.Character,"1"),["TownCenterLevel"]=p.HallLevel,["OriServerId"]=p.Kingdom};
            // UIObjectCityUIRankPage1 / OnTopRankAck build "[Abbr] AName" only when AName is set.
            if(p.Alliance>0){data["AId"]=p.Alliance;data["AName"]=p.AllianceName;data["Abbr"]=p.AllianceAbbr;}
            value=protocol.Encode("RankDataPlayer",data);
        }
        return new(){["Id"]=e.Id,["Rank"]=e.Rank,["Score"]=score,["Value"]=value,["PreRank"]=e.Rank};
    }

    // ApiSearchPlayerAck: SearchPlayer{Player=PlayerBasic, Abbr}; the list rows of UIObjectAllUIPlayerSearching (proto 6/7)
    // show avatar, [Abbr] name, power, kills, City Hall level and civilization flag (AllianceHandler._BuildPlayer).
    // ApiSearchNameAck: SearchName{Id, name}. Errors answer the empty list (never a timeout).
    public byte[] Search(int api,IReadOnlyDictionary<string,object?> f,long character)
    {
        var name=f.GetValueOrDefault("name") as string??"";
        var mode=(int)L(f,"Mode");
        (LocalRankPlayer Player,int Civilization)[] hits;
        try{var server=(int)L(f,"ServerId");hits=store.Search(name,mode,server>0?server:Kingdom(character),character);}
        catch(Exception e) when(e is InvalidDataException or InvalidOperationException or ArgumentException or OverflowException or Npgsql.NpgsqlException){hits=[];}
        if(api==SearchNameApi)
            return protocol.Frame("ApiSearchNameAck",new Dictionary<string,object?>{["List"]=hits.Select(h=>(object)new Dictionary<string,object?>{
                ["Id"]=LocalRankingStore.PlayerId(h.Player.Character),["name"]=h.Player.Name}).ToArray()});
        return protocol.Frame("ApiSearchPlayerAck",new Dictionary<string,object?>{["List"]=hits.Select(h=>
        {
            var p=h.Player;
            var basic=new Dictionary<string,object?>{["PlayerId"]=LocalRankingStore.PlayerId(p.Character),["Name"]=p.Name,["Avatar"]=LocalAvatar.Of(p.Character,"1"),
                ["ServerId"]=p.Kingdom,["Power"]=p.Power,["Kill"]=p.Kills,["KillScore"]=p.Kills,["TownCenterLevel"]=p.HallLevel,["Civilization"]=h.Civilization,
                ["OriServerId"]=p.Kingdom};
            if(p.Alliance>0){basic["AllianceName"]=p.AllianceName;basic["AllianceAbbr"]=p.AllianceAbbr;}
            return (object)new Dictionary<string,object?>{["Player"]=basic,["Abbr"]=p.AllianceAbbr};
        }).ToArray()});
    }

    private int Kingdom(long character)=>store.KingdomOf(character);
    private static long L(IReadOnlyDictionary<string,object?> f,string key)=>f.GetValueOrDefault(key) is { } v and not string and not IEnumerable?Convert.ToInt64(v):0;
}
