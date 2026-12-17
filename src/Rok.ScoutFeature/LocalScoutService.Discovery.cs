using System.Globalization;
using System.Text.Json;
using Npgsql;
using Rok.Persistence;

// Own rule local-world-discovery-v1 (docs/local-rules/scouts.md, section "Entdeckung"): tribal villages and mysterious caves of
// the client map, village visits with rewards, cave investigations with rewards and scout loss, discovery reports, the scout
// fog records of the scout camp panel, auto exploration, fog items (ApiOpenFogMapReq) and scouting forts, holy sites, passes
// and alliance buildings. Section "scouts.discovery" of ROK_LOCAL_GAME_RULES; needs local-scout-v1. Absent/enabled=false:
// every API stays as before (dispatcher answers, TargetId != castle = 8).
// Client contracts (1.1.12.20 bytecode, read only):
// - <MapType>.ls VillagePoints/CavePoints {id,x,y,ext}; cave ext = risk 1..3 (ScoutHandler.GetCaveRisk proto 54).
// - Villages/caves are server map objects: WorldMapNtf.Villages (MapVillage{Char,Id}) / Caves (MapCave{Char,Id,Type}),
//   ApiVillageUpdateNtf/ApiCaveUpdateNtf; MapUIMgr shows the village marker only while not IsVillageInvestigated and the
//   cave progress while IsCaveInvestigating.
// - MapPopupMgr proto 18: tapping a (non radar) village calls ScoutHandler.VisitVillage -> ApiVisitVillageReq{CharId =
//   SplitCharId}; ApiVisitVillageNtf{CharId, Loots{Loots}, Tech} -> OnReceiveVillageGift -> popup with the loot.
// - Cave popup (UIObjectMapUnkownCityPopUp.ClickAdventure) -> ScoutHandler.OpenScoutUI -> ApiExploreReq{TargetId}.
//   HandleMapScout: Investigate (5) uses Tick2Time(InvestigateTick, InvestigateTickTotal); IsCaveInvestigating = state
//   Investigate and targetId == cave id; IsGoToCave = Chase, TargetSubType NormalCav (0), TargetSubId == cave id.
// - ScoutHandler.HandleInvestigateInfoAck/UpdateCaviInfo: ApiInvestigateInfoAck/ApiUpdateInvestigateInfoNtf{CaveIds,
//   VillageIds, LLVillageIds}; UpdateCaviInfo opens the cave popup for GetChar(BuildCharId(caveId)) -> cave CharId = cave id.
// - Scout fog records: ApiGetMapAllScoutFogRecordsAck / ApiGetPlayerScoutFogRecordsAck{Records ScoutDiscoverReport}
//   (ScoutHandler protos 68-74: key floor(X)_floor(Y), Type Village/Cave/other, FindTm); ApiVisitVillageManyReq ->
//   ApiVisitVillageManyNtf{CharIdList, Loots, Techs} (ExploreRewardDialog).
// - Mail: MailData.Type ScoutDiscover = "ScoutDiscoverReport" (body ScoutDiscoverReport, ScoutDiscover renders
//   LC_MAIL_FOG_DISCOVER_1/2 for Cave/Village); systemmail 37 cave fail, 38-40 cave success (story), 41 already investigated
//   (Type 8: MailHandler.GetSystemMailContent formats {p1} from Kvs.pos {X,Y}).
// - Auto exploration: ApiAutoScoutInfoNtf{Switch, MaxTime, LeftTime (s), TimeStarted}, ApiAutoScoutSetSwitchReq{Switch};
//   ScoutHandler.IsOpenAutoExploreSwitch needs DyConst auto_explore_ab V=1 (ApiDyConstNtf), camp level >= first AutoExplore.
// - Fog item: FogMgr protos 92/98 send ApiOpenFogMapReq{Info[PosInfo]} (one block of items_items.OpValue tiles per pos) and
//   call RebuildConnections on CommAck OK.
public sealed record LocalDiscoverySettings(string Revision,string PointsFile,double CaveSecondsPerExploreTime,int[] RiskLossPercent,
    bool DiscoveryMails,int MaxMailsPerExplore,bool AutoExplore,bool AutoExploreDyConst,int AutoSearchRadiusBlocks,bool FogItems,int FogItemId,
    bool ScoutTargets,int TechLevel)
{
    public const string Prefix="local-world-discovery-";
    public static LocalDiscoverySettings? Parse(JsonElement d)
    {
        if(d.ValueKind!=JsonValueKind.Object || !d.TryGetProperty("enabled",out var on) || !on.GetBoolean())return null;
        var revision=d.GetProperty("revision").GetString()??"";
        if(!revision.StartsWith(Prefix,StringComparison.Ordinal))throw new InvalidDataException("Discovery revision must start with "+Prefix);
        static T Get<T>(JsonElement e,string name,T fallback,Func<JsonElement,T> read)=>e.ValueKind==JsonValueKind.Object && e.TryGetProperty(name,out var v)?read(v):fallback;
        var auto=d.TryGetProperty("autoExplore",out var a)?a:default;
        var r=new LocalDiscoverySettings(revision,
            Get(d,"pointsFile","",v=>v.GetString()??""),
            Get(d,"caveSecondsPerExploreTime",1.0,v=>v.GetDouble()),
            Get(d,"riskLossPercent",new[]{0,0,10,25},v=>v.EnumerateArray().Select(x=>x.GetInt32()).ToArray()),
            Get(d,"discoveryMails",true,v=>v.GetBoolean()),Get(d,"maxMailsPerExplore",5,v=>v.GetInt32()),
            Get(auto,"enabled",true,v=>v.GetBoolean()),Get(auto,"dyConst",true,v=>v.GetBoolean()),Get(auto,"searchRadiusBlocks",40,v=>v.GetInt32()),
            Get(d,"fogItems",true,v=>v.GetBoolean()),Get(d,"fogItemId",181,v=>v.GetInt32()),
            Get(d,"scoutTargets",true,v=>v.GetBoolean()),Get(d,"techLevel",5,v=>v.GetInt32()));
        if(string.IsNullOrWhiteSpace(r.PointsFile) || !double.IsFinite(r.CaveSecondsPerExploreTime) || r.CaveSecondsPerExploreTime is <=0 or >3600 ||
           r.RiskLossPercent.Length!=4 || r.RiskLossPercent.Any(p=>p is <0 or >100) || r.MaxMailsPerExplore is <0 or >50 ||
           r.AutoSearchRadiusBlocks is <1 or >200 || r.FogItemId<=0 || r.TechLevel is <0 or >10)
            throw new InvalidDataException("Invalid local world discovery rules");
        return r;
    }
}

// Villages/caves of the client map (scripts/extract-map-discovery-points.py) and the original reward tables
// (fogevent_FogEvent, rewards_Rewards, buildingfunction_scoutcamp.AutoExplore, items_items OpValue of the fog item).
public sealed class LocalDiscovery
{
    public const int KindCave=10,KindVillage=11;
    // Village CharIds get their own range (village and cave ids overlap on the map); caves keep CharId = cave id
    // (ScoutHandler.UpdateCaviInfo: BuildCharId(caveId)).
    public const long VillageCharBase=500_000;
    public sealed record Point(int Kind,int Id,double X,double Y,int Risk)
    {
        public long CharId=>Kind==KindCave?Id:VillageCharBase+Id;
    }
    public sealed record EventRow(int Id,int Kind,int NumDown,int NumUp,int ExploreTime,int[] Rewards,int[] Stories);
    public LocalDiscoverySettings Settings {get;}
    public IReadOnlyList<Point> Points {get;}
    private readonly Dictionary<long,Point> _byChar=new();
    private readonly Dictionary<(int,int),List<Point>> _byTile=new(),_byCell=new();
    private readonly EventRow[] _events;
    private readonly Dictionary<int,LocalLoot[]> _rewards;
    private readonly SortedDictionary<int,int> _autoMinutes=new();
    public int FogItemBlock {get;}
    // Loot the reward paths can book (LocalRewardGranter: resources 1..5, items of items_items).
    public Func<LocalLoot,bool> Admitted {get;set;}=_=>true;
    public Func<string,Dictionary<string,object?>,byte[]> Encode {get;}
    public LocalRewardGranter? Granter {get;set;}

    public LocalDiscovery(LocalDiscoverySettings settings,IReadOnlyList<Point> points,Func<string,Dictionary<string,JsonElement>[]> table,
        Func<string,Dictionary<string,object?>,byte[]> encode)
    {
        Settings=settings;Points=points;Encode=encode;
        foreach(var p in points)
        {
            if(!_byChar.TryAdd(p.CharId,p))throw new InvalidDataException("Duplicate discovery point "+p.CharId);
            Add(_byTile,(LocalFogGeometry.Tile(p.X),LocalFogGeometry.Tile(p.Y)),p);
            Add(_byCell,(WorldGrid.Cell(p.X),WorldGrid.Cell(p.Y)),p);
        }
        static int I(Dictionary<string,JsonElement> r,string k)=>r.TryGetValue(k,out var v) && v.ValueKind==JsonValueKind.Number?v.GetInt32():0;
        _events=table("fogevent_FogEvent").Where(r=>I(r,"Map")==0).Select(r=>new EventRow(I(r,"ID"),I(r,"Type"),I(r,"NumDown"),I(r,"NumUp"),I(r,"ExploreTime"),
            Enumerable.Range(1,5).Select(i=>I(r,"Reward"+i)).ToArray(),Enumerable.Range(1,5).Select(i=>I(r,"Story"+i)).ToArray())).OrderBy(e=>e.NumDown).ToArray();
        if(!_events.Any(e=>e.Kind==KindCave) || !_events.Any(e=>e.Kind==KindVillage))throw new InvalidDataException("Original fogevent_FogEvent rows required");
        _rewards=table("rewards_Rewards").GroupBy(r=>I(r,"ID")).ToDictionary(g=>g.Key,g=>g.Select(r=>new LocalLoot(I(r,"Type"),I(r,"SubType"),I(r,"Value"))).ToArray());
        foreach(var r in table("buildingfunction_scoutcamp"))_autoMinutes[I(r,"Level")]=I(r,"AutoExplore");
        FogItemBlock=table("items_items").Where(r=>I(r,"ID")==settings.FogItemId).Select(r=>I(r,"OpValue")).FirstOrDefault();
        if(settings.FogItems && FogItemBlock is <1 or >50)throw new InvalidDataException("Fog item "+settings.FogItemId+" needs items_items.OpValue 1..50");
    }
    private static void Add(Dictionary<(int,int),List<Point>> index,(int,int) key,Point p){if(!index.TryGetValue(key,out var l))index[key]=l=new();l.Add(p);}

    public static IReadOnlyList<Point> LoadPoints(string path)
    {
        using var doc=JsonDocument.Parse(File.ReadAllBytes(path));
        var root=doc.RootElement;var list=new List<Point>();
        foreach(var v in root.GetProperty("villages").EnumerateArray())list.Add(new(KindVillage,v[0].GetInt32(),v[1].GetDouble(),v[2].GetDouble(),0));
        foreach(var c in root.GetProperty("caves").EnumerateArray())list.Add(new(KindCave,c[0].GetInt32(),c[1].GetDouble(),c[2].GetDouble(),c.GetArrayLength()>3?c[3].GetInt32():0));
        if(list.Count(p=>p.Kind==KindVillage)<10 || list.Count(p=>p.Kind==KindCave)<10 || list.Any(p=>!WorldGrid.Inside(p.X,p.Y) || p.Id<=0 || p.Id>=VillageCharBase))
            throw new InvalidDataException("Discovery point file needs villages and caves inside the world: "+path);
        return list;
    }

    public Point? ByCharId(long charId)=>_byChar.TryGetValue(charId,out var p)?p:null;
    public Point? Find(int kind,int id)=>_byChar.TryGetValue(kind==KindCave?id:VillageCharBase+id,out var p) && p.Kind==kind?p:null;
    public IEnumerable<Point> InTiles(IEnumerable<(int X,int Y)> tiles)=>tiles.SelectMany(t=>_byTile.TryGetValue(t,out var l)?l:[]);
    public IEnumerable<Point> In(WorldRect rect)
    {
        for(var cx=WorldGrid.Cell(rect.MinX);cx<=WorldGrid.Cell(rect.MaxX);cx++)
            for(var cy=WorldGrid.Cell(rect.MinY);cy<=WorldGrid.Cell(rect.MaxY);cy++)
                if(_byCell.TryGetValue((cx,cy),out var l))foreach(var p in l)if(rect.Contains(p.X,p.Y))yield return p;
    }
    // Camp AutoExplore minutes of the camp level (0 = not unlocked).
    public int AutoMinutes(int campLevel)=>_autoMinutes.Where(p=>p.Key<=campLevel).Select(p=>p.Value).LastOrDefault();

    // n-th visit/investigation (1-based) -> fogevent row: NumDown <= n <= NumUp (last row beyond the table).
    public EventRow Row(int kind,int n)=>_events.Where(e=>e.Kind==kind && e.NumDown<=n && n<=e.NumUp).FirstOrDefault()??
        _events.Where(e=>e.Kind==kind && e.NumDown<=n).LastOrDefault()??_events.First(e=>e.Kind==kind);
    // Own rule: one of Reward1..5 at random among those the server can book (troop rewards are skipped);
    // story = Story of the chosen reward. Nothing bookable: 1000 food.
    public (LocalLoot[] Loot,int Story) Roll(int kind,int n,double random)
    {
        var row=Row(kind,n);
        var choices=Enumerable.Range(0,5).Where(i=>_rewards.TryGetValue(row.Rewards[i],out var l) && l.Length>0 && l.All(Admitted)).ToArray();
        if(choices.Length==0)return([new LocalLoot(1,1,1000)],2);
        var pick=choices[Math.Clamp((int)Math.Floor(random*choices.Length),0,choices.Length-1)];
        return(_rewards[row.Rewards[pick]],row.Stories[pick]);
    }
    public Dictionary<string,object?> MapFields(Point p)
    {
        var ch=new Dictionary<string,object?>{["Id"]=p.CharId,["Type"]=p.Kind,["Pos"]=new Dictionary<string,object?>{["X"]=(float)p.X,["Y"]=(float)p.Y},
            ["Radius"]=p.Kind==KindCave?9f:6f,["Dir"]=new Dictionary<string,object?>{["X"]=0f,["Y"]=1f},["AllianceId"]=0L};
        return p.Kind==KindCave?new(){["Char"]=ch,["Id"]=p.Id,["Type"]=0}:new(){["Char"]=ch,["Id"]=p.Id};
    }
    public static Dictionary<string,object?> Record(Point p,long foundMs)=>new()
    {
        ["Pos"]=new Dictionary<string,object?>{["X"]=(float)p.X,["Y"]=(float)p.Y},["Type"]=p.Kind,["CaViId"]=p.Id,["FindTm"]=foundMs
    };
    public static List<object> LootList(IEnumerable<LocalLoot> loot)=>loot.Select(l=>(object)new Dictionary<string,object?>{["Type"]=l.Type,["SubType"]=l.SubType,["Value"]=l.Value}).ToList();
}

public sealed record LocalVisitResult(int Code,LocalDiscovery.Point? Village,LocalLoot[] Loot,LocalRewardResource[] Resources,long ItemEventId);
public sealed record LocalFogItemResult(int Code,(int X,int Y)[] Opened,long ItemEventId);
public sealed record LocalAutoState(int Switch,long MaxSeconds,long LeftSeconds,bool Started);

public sealed partial class LocalScoutService
{
    public const string DiscoverySchema="local-world-discovery-v1";
    public const int ItemUseError=151;
    private const string DiscoverySql="""
        ALTER TABLE local_scouts DROP CONSTRAINT IF EXISTS local_scouts_phase_check;
        ALTER TABLE local_scouts ADD CONSTRAINT local_scouts_phase_check CHECK(phase IN ('dead','training','idle','explore','station','return','chase','investigate'));
        ALTER TABLE local_scouts ADD COLUMN IF NOT EXISTS target_kind integer NOT NULL DEFAULT 0;
        ALTER TABLE local_scouts ADD COLUMN IF NOT EXISTS work_start_ms bigint NOT NULL DEFAULT 0;
        ALTER TABLE local_scouts ADD COLUMN IF NOT EXISTS work_end_ms bigint NOT NULL DEFAULT 0;
        ALTER TABLE local_scouts ADD COLUMN IF NOT EXISTS auto boolean NOT NULL DEFAULT false;
        ALTER TABLE local_scout_events DROP CONSTRAINT IF EXISTS local_scout_events_kind_check;
        ALTER TABLE local_scout_events ADD CONSTRAINT local_scout_events_kind_check CHECK(kind IN ('scout','fog','buff','discover','cavi','auto'));
        CREATE TABLE IF NOT EXISTS local_discovery_found(
         character_id bigint NOT NULL REFERENCES characters(id),kind integer NOT NULL CHECK(kind IN (10,11)),point_id integer NOT NULL,
         found_ms bigint NOT NULL,source text NOT NULL,PRIMARY KEY(character_id,kind,point_id));
        CREATE TABLE IF NOT EXISTS local_discovery_done(
         character_id bigint NOT NULL REFERENCES characters(id),kind integer NOT NULL CHECK(kind IN (10,11)),point_id integer NOT NULL,
         outcome text NOT NULL CHECK(outcome IN ('visited','investigated')),loot jsonb NOT NULL,story integer NOT NULL DEFAULT 0,
         ordinal integer NOT NULL,rule_revision text NOT NULL,done_ms bigint NOT NULL,PRIMARY KEY(character_id,kind,point_id));
        CREATE TABLE IF NOT EXISTS local_discovery_losses(
         id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,character_id bigint NOT NULL REFERENCES characters(id),idx integer NOT NULL,
         cave_id integer NOT NULL,risk integer NOT NULL,lost_ms bigint NOT NULL,rule_revision text NOT NULL);
        CREATE TABLE IF NOT EXISTS local_discovery_mails(
         id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,character_id bigint NOT NULL REFERENCES characters(id),
         kind text NOT NULL CHECK(kind IN ('system','discover')),template integer NOT NULL DEFAULT 0,kvs text NOT NULL DEFAULT '{}',
         body bytea,loot jsonb NOT NULL DEFAULT '[]',state text NOT NULL CHECK(state IN ('pending','sent','skipped')),mail_id bigint,
         created_ms bigint NOT NULL,updated_ms bigint NOT NULL);
        CREATE INDEX IF NOT EXISTS local_discovery_mails_pending ON local_discovery_mails(id) WHERE state='pending';
        CREATE TABLE IF NOT EXISTS local_discovery_auto(
         character_id bigint PRIMARY KEY REFERENCES characters(id),switch integer NOT NULL CHECK(switch IN (0,1)),
         left_ms bigint NOT NULL CHECK(left_ms>=0),day bigint NOT NULL,updated_ms bigint NOT NULL);
        """;
    public LocalDiscovery? Discovery {get;set;}
    public bool DiscoveryOn=>Discovery is not null && Settings.Discovery is not null;
    // Injected for tests (scout loss, reward pick); default uniform random.
    public Func<double> NextRandom {get;set;}=Random.Shared.NextDouble;
    private LocalDiscovery D=>Discovery??throw new InvalidOperationException("local-world-discovery-v1 is off");
    private LocalDiscoverySettings DS=>Settings.Discovery??throw new InvalidOperationException("local-world-discovery-v1 is off");

    // ---------------------------------------------------------------- discovery state
    private static bool Done(NpgsqlConnection db,NpgsqlTransaction? tx,long character,int kind,int id)=>
        WorldObjectRegistry.Scalar(db,tx,"SELECT EXISTS(SELECT 1 FROM local_discovery_done WHERE character_id=$1 AND kind=$2 AND point_id=$3)",character,kind,id) is true;
    private static int DoneCount(NpgsqlConnection db,NpgsqlTransaction? tx,long character,int kind)=>
        Convert.ToInt32(WorldObjectRegistry.Scalar(db,tx,"SELECT count(*) FROM local_discovery_done WHERE character_id=$1 AND kind=$2",character,kind));
    private static HashSet<int> DoneIds(NpgsqlConnection db,NpgsqlTransaction? tx,long character,int kind)
    {
        using var c=WorldObjectRegistry.Cmd(db,tx,"SELECT point_id FROM local_discovery_done WHERE character_id=$1 AND kind=$2",character,kind);
        using var r=c.ExecuteReader();var set=new HashSet<int>();while(r.Read())set.Add(r.GetInt32(0));return set;
    }
    // Records villages/caves under opened tiles as found; new ones are pushed (event 'discover') and, from a scout
    // exploration, reported by ScoutDiscoverReport mails (at most maxMailsPerExplore per arrival).
    private void Discover(NpgsqlConnection db,NpgsqlTransaction tx,long character,IEnumerable<(int X,int Y)> tiles,bool mail,long at)
    {
        var fresh=new List<LocalDiscovery.Point>();
        foreach(var p in D.InTiles(tiles).Distinct())
            if(WorldObjectRegistry.Exec(db,tx,"INSERT INTO local_discovery_found(character_id,kind,point_id,found_ms,source) VALUES($1,$2,$3,$4,$5) ON CONFLICT DO NOTHING",
                character,p.Kind,p.Id,at,mail?"scout":"fog")==1)fresh.Add(p);
        if(fresh.Count==0)return;
        Event(db,tx,character,0,"discover",fresh.Select(p=>(p.Kind,p.Id)).ToArray(),at);
        if(!mail || !DS.DiscoveryMails)return;
        foreach(var p in fresh.Take(DS.MaxMailsPerExplore))
            QueueMail(db,tx,character,"discover",0,"{}",D.Encode("ScoutDiscoverReport",new Dictionary<string,object?>(LocalDiscovery.Record(p,at)){["FindTm"]=at}),[],at);
    }
    // Found = recorded or under open fog now (lazy for the city square, relocation and fog opened before the switch).
    private Dictionary<(int,int),long> Found(NpgsqlConnection db,NpgsqlTransaction tx,long character,long now)
    {
        var raster=Fog.Peek(db,tx,character);
        var found=new Dictionary<(int,int),long>();
        using(var c=WorldObjectRegistry.Cmd(db,tx,"SELECT kind,point_id,found_ms FROM local_discovery_found WHERE character_id=$1",character))
        using(var r=c.ExecuteReader())while(r.Read())found[(r.GetInt32(0),r.GetInt32(1))]=r.GetInt64(2);
        foreach(var p in D.Points)
            if(!found.ContainsKey((p.Kind,p.Id)) && LocalFogStore.OpenAt(raster,p.X,p.Y) &&
               WorldObjectRegistry.Exec(db,tx,"INSERT INTO local_discovery_found(character_id,kind,point_id,found_ms,source) VALUES($1,$2,$3,$4,'fog') ON CONFLICT DO NOTHING",
                   character,p.Kind,p.Id,now)==1)found[(p.Kind,p.Id)]=now;
        return found;
    }
    private void QueueMail(NpgsqlConnection db,NpgsqlTransaction tx,long character,string kind,int template,string kvs,byte[]? body,LocalLoot[] loot,long at)=>
        WorldObjectRegistry.Exec(db,tx,"INSERT INTO local_discovery_mails(character_id,kind,template,kvs,body,loot,state,created_ms,updated_ms) VALUES($1,$2,$3,$4,$5,$6::jsonb,$7,$8,$8)",
            character,kind,template,kvs,(object?)body??DBNull.Value,JsonSerializer.Serialize(loot),Mail is null?"skipped":"pending",at);
    private static string PosKvs(double x,double y)=>JsonSerializer.Serialize(new Dictionary<string,object>{["pos"]=new Dictionary<string,object>{["X"]=Math.Round(x,2),["Y"]=Math.Round(y,2)}});
    // After the commit: queued discovery/cave mails become mails exactly once (dedupe key per row).
    public int DeliverDiscoveryMails()
    {
        if(Mail is not { } mail || !DiscoveryOn)return 0;
        var pending=Run(db=>
        {
            using var c=WorldObjectRegistry.Cmd(db,null,"SELECT id,character_id,kind,template,kvs,body,loot::text FROM local_discovery_mails WHERE state='pending' ORDER BY id LIMIT 50");
            using var r=c.ExecuteReader();var list=new List<(long Id,long Character,string Kind,int Template,string Kvs,byte[]? Body,LocalLoot[] Loot)>();
            while(r.Read())list.Add((r.GetInt64(0),r.GetInt64(1),r.GetString(2),r.GetInt32(3),r.GetString(4),r.IsDBNull(5)?null:(byte[])r.GetValue(5),
                JsonSerializer.Deserialize<LocalLoot[]>(r.GetString(6))??[]));
            return list;
        });
        foreach(var p in pending)
        {
            var key="local-discovery-mail:"+p.Id.ToString(CultureInfo.InvariantCulture);
            var attachments=p.Loot.Select(l=>new LocalMailLoot(l.Type,l.SubType,l.Value)).ToArray();
            var id=p.Kind=="discover"&&p.Body is { } body?mail.SendReport(p.Character,"ScoutDiscoverReport",body,"",null,key):
                mail.SendSystemMailJson(p.Character,p.Template,p.Kvs,attachments,key);
            Run(db=>WorldObjectRegistry.Exec(db,null,"UPDATE local_discovery_mails SET state='sent',mail_id=$2,updated_ms=$3 WHERE id=$1 AND state='pending'",p.Id,id,NowMs));
        }
        return pending.Count;
    }

    // ---------------------------------------------------------------- reads for the wire and the map view
    public (int[] Caves,int[] Villages) InvestigateInfo(long character)=>Tx(character,(db,tx,now)=>
        (DoneIds(db,tx,character,LocalDiscovery.KindCave).Order().ToArray(),DoneIds(db,tx,character,LocalDiscovery.KindVillage).Order().ToArray()));
    public IReadOnlyList<Dictionary<string,object?>> PlayerRecords(long character)=>Tx(character,(db,tx,now)=>
        (IReadOnlyList<Dictionary<string,object?>>)Found(db,tx,character,now).Select(f=>D.Find(f.Key.Item1,f.Key.Item2) is { } p?LocalDiscovery.Record(p,f.Value):null)
            .OfType<Dictionary<string,object?>>().ToList());
    public IReadOnlyList<Dictionary<string,object?>> MapRecords()=>D.Points.Select(p=>LocalDiscovery.Record(p,0)).ToList();
    // WorldMapService.DiscoveryProvider: villages (not visited) and caves under open fog inside the view.
    public IReadOnlyList<(long CharId,string Wire,Dictionary<string,object?> Fields)> View(long character,WorldRect view)
    {
        if(!DiscoveryOn)return [];
        return Run(db=>
        {
            var raster=Fog.Peek(db,null,character);
            var visited=DoneIds(db,null,character,LocalDiscovery.KindVillage);
            return (IReadOnlyList<(long,string,Dictionary<string,object?>)>)D.In(view)
                .Where(p=>LocalFogStore.OpenAt(raster,p.X,p.Y) && !(p.Kind==LocalDiscovery.KindVillage && visited.Contains(p.Id)))
                .Select(p=>(p.CharId,p.Kind==LocalDiscovery.KindCave?"Caves":"Villages",D.MapFields(p))).ToList();
        });
    }

    // ---------------------------------------------------------------- scout to a cave or another map object
    public LocalScoutResult ExploreObject(long character,int idx,long targetId)=>Tx(character,(db,tx,now)=>
    {
        var s=Sync(db,tx,character,now).FirstOrDefault(x=>x.Idx==idx);
        if(s is null)return new LocalScoutResult(BadParam);
        if(s.Phase is not ("idle" or "station" or "return"))return new LocalScoutResult(ScoutStateError,s);
        double tx2,ty2;int kind;
        if(D.ByCharId(targetId) is { } point)
        {
            if(point.Kind!=LocalDiscovery.KindCave)return new LocalScoutResult(Forbidden,s); // villages are visited by tapping (8026)
            if(!LocalFogStore.OpenAt(Fog.Peek(db,tx,character),point.X,point.Y))return new LocalScoutResult(FogTileInvalid,s);
            (tx2,ty2,kind)=(point.X,point.Y,LocalDiscovery.KindCave);
        }
        else
        {
            if(!DS.ScoutTargets || WorldObjectRegistry.Get(db,tx,targetId) is not { } o || TargetCharType(o) is not int ct)return new LocalScoutResult(Forbidden,s);
            (tx2,ty2,kind)=(o.X,o.Y,ct);
        }
        var (fx,fy)=s.Phase=="idle"?City(db,tx,character):s.At(now);
        var speed=Speed(SpeedBuff(db,tx,character));
        var travel=TravelMs(WorldCastlePlacement.Distance(fx,fy,tx2,ty2),speed);
        var moved=Put(db,tx,s with{Phase="chase",X=fx,Y=fy,FromX=fx,FromY=fy,ToX=tx2,ToY=ty2,LegStartMs=now,LegEndMs=checked(now+travel),
            Leg=s.Leg+1,Station=false,StationEndMs=0,Speed=speed,TargetId=targetId,TargetKind=kind,WorkStartMs=0,WorkEndMs=0,Auto=false},now,
            new{speed,travel,target=targetId,kind,rule=DS.Revision});
        return new LocalScoutResult(Ok,moved);
    });
    // Scoutable map objects (registry payload wire): barbarian forts (NPC squares), holy sites, passes, alliance buildings.
    private static int? TargetCharType(WorldObject o)
    {
        using var doc=JsonDocument.Parse(o.PayloadJson);
        var wire=doc.RootElement.TryGetProperty("wire",out var w)?w.GetString():null;
        return wire switch{"Squares" when o.Kind==WorldObjectKind.Npc=>1,"Fortresses"=>4,"Passes"=>5,"Buildings"=>7,_=>null};
    }
    // Arrival at a cave: already investigated -> mail 41 and return; else Investigate for ExploreTime (fogevent row of the
    // next investigation) x caveSecondsPerExploreTime seconds.
    private LocalScout CaveArrival(NpgsqlConnection db,NpgsqlTransaction tx,long character,LocalScout s,long now)
    {
        var at=s.LegEndMs;var cave=D.Find(LocalDiscovery.KindCave,checked((int)s.TargetId));
        if(cave is null || Done(db,tx,character,LocalDiscovery.KindCave,cave.Id))
        {
            QueueMail(db,tx,character,"system",41,PosKvs(s.ToX,s.ToY),null,[],at);
            return ReturnLeg(db,tx,character,s with{X=s.ToX,Y=s.ToY,TargetId=0,TargetKind=0},s.ToX,s.ToY,at,now);
        }
        var row=D.Row(LocalDiscovery.KindCave,DoneCount(db,tx,character,LocalDiscovery.KindCave)+1);
        var ms=(long)Math.Max(1000,Math.Ceiling(Math.Max(1,row.ExploreTime)*DS.CaveSecondsPerExploreTime*1000));
        return Put(db,tx,s with{Phase="investigate",X=cave.X,Y=cave.Y,FromX=cave.X,FromY=cave.Y,ToX=cave.X,ToY=cave.Y,WorkStartMs=at,WorkEndMs=checked(at+ms)},at,
            new{cave=cave.Id,row=row.Id,exploreTime=row.ExploreTime,ms,rule=DS.Revision});
    }
    // End of an investigation: scout loss with riskLossPercent[risk] (mail 37, scout Dead, cave stays open); else reward
    // (fogevent row, one of Reward1..5) as attachment of mail 38/39/40 (Story 2/3/4), cave investigated, return.
    private LocalScout InvestigationEnd(NpgsqlConnection db,NpgsqlTransaction tx,long character,LocalScout s,long now)
    {
        var at=s.WorkEndMs;var cave=D.Find(LocalDiscovery.KindCave,checked((int)s.TargetId))!;
        var loss=DS.RiskLossPercent[Math.Clamp(cave.Risk,0,3)];
        if(loss>0 && NextRandom()*100<loss)
        {
            WorldObjectRegistry.Exec(db,tx,"INSERT INTO local_discovery_losses(character_id,idx,cave_id,risk,lost_ms,rule_revision) VALUES($1,$2,$3,$4,$5,$6)",
                character,s.Idx,cave.Id,cave.Risk,at,DS.Revision);
            QueueMail(db,tx,character,"system",37,PosKvs(cave.X,cave.Y),null,[],at);
            var (cx,cy)=City(db,tx,character);
            return Put(db,tx,s with{Phase="dead",X=cx,Y=cy,TargetId=0,TargetKind=0,WorkStartMs=0,WorkEndMs=0,Station=false,Auto=false},at,new{lost=cave.Id,risk=cave.Risk,rule=DS.Revision});
        }
        var ordinal=DoneCount(db,tx,character,LocalDiscovery.KindCave)+1;
        var (loot,story)=D.Roll(LocalDiscovery.KindCave,ordinal,NextRandom());
        if(WorldObjectRegistry.Exec(db,tx,"INSERT INTO local_discovery_done(character_id,kind,point_id,outcome,loot,story,ordinal,rule_revision,done_ms) VALUES($1,10,$2,'investigated',$3::jsonb,$4,$5,$6,$7) ON CONFLICT DO NOTHING",
               character,cave.Id,JsonSerializer.Serialize(loot),story,ordinal,DS.Revision,at)==1)
        {
            QueueMail(db,tx,character,"system",Math.Clamp(36+story,38,40),PosKvs(cave.X,cave.Y),null,loot,at);
            Event(db,tx,character,s.Idx,"cavi",[(LocalDiscovery.KindCave,cave.Id)],at);
        }
        return ReturnLeg(db,tx,character,s with{X=cave.X,Y=cave.Y,TargetId=0,TargetKind=0,WorkStartMs=0,WorkEndMs=0},cave.X,cave.Y,at,now);
    }
    // Scout report of a fort/holy site/pass/alliance building: what the map shows (Char, troop of the payload), TechLevel
    // techLevel; target gone -> ScoutFailReport 216. Queued in local_scout_reports (DeliverReports sends it).
    private void TargetObjectReport(NpgsqlConnection db,NpgsqlTransaction tx,long character,LocalScout s,long at,long now)
    {
        var o=WorldObjectRegistry.Get(db,tx,s.TargetId);
        Dictionary<string,object?> fields=new();string wire="";
        if(o is not null)
        {
            using var doc=JsonDocument.Parse(o.PayloadJson);
            wire=doc.RootElement.TryGetProperty("wire",out var w)?w.GetString()??"":"";
            if(doc.RootElement.TryGetProperty("fields",out var f) && WorldMapService.ProtocolValue(f) is Dictionary<string,object?> d)fields=d;
        }
        var ch=new Dictionary<string,object?>{["Id"]=s.TargetId,["Type"]=s.TargetKind,["Pos"]=new Dictionary<string,object?>{["X"]=(float)(o?.X??s.ToX),["Y"]=(float)(o?.Y??s.ToY)},
            ["Radius"]=o?.Radius??1f,["Dir"]=new Dictionary<string,object?>{["X"]=0f,["Y"]=1f},
            ["AllianceId"]=fields.GetValueOrDefault("Char") is Dictionary<string,object?> c && c.GetValueOrDefault("AllianceId") is double or long?Convert.ToInt64(c["AllianceId"],CultureInfo.InvariantCulture):0L};
        byte[] body;string type;int code;
        if(o is null)
        {
            (type,code)=("ScoutFailReport",ScoutFailTargetNil);
            body=D.Encode("ScoutFailReportInfo",new Dictionary<string,object?>{["ScoutPlayerId"]=0L,["Name"]="",["Char"]=ch,["PlayerId"]=0L,["Code"]=code});
        }
        else
        {
            (type,code)=("ScoutReport",Ok);
            var report=new Dictionary<string,object?>{["ScoutPlayerId"]=0L,["Name"]="",["Char"]=ch,["PlayerId"]=0L,
                ["TechLevel"]=DS.TechLevel,["Tech2Level"]=DS.TechLevel,["P"]=(float)Math.Clamp(NextRandom(),0,1)};
            // WorldMapService.ProtocolValue: numbers arrive as double (ternary long/double), arrays as List<object?>.
            if(wire is "Fortresses" or "Passes" && fields.GetValueOrDefault("Type") is double or long)report["StrongholdType"]=Convert.ToInt32(fields["Type"],CultureInfo.InvariantCulture);
            if(wire=="Buildings" && fields.GetValueOrDefault("Type") is double or long)report["AllianceBuildingType"]=Convert.ToInt32(fields["Type"],CultureInfo.InvariantCulture);
            if(fields.GetValueOrDefault("Troop") is Dictionary<string,object?> troop)report["Troop"]=troop;
            else if(fields.GetValueOrDefault("Troops") is List<object?> {Count:>0} troops && troops[0] is Dictionary<string,object?> first)report["Troop"]=first;
            if(fields.GetValueOrDefault("Durability") is Dictionary<string,object?> dur)report["Durability"]=dur;
            body=D.Encode("ScoutReportInfo",report);
        }
        WorldObjectRegistry.Exec(db,tx,"""
            INSERT INTO local_scout_reports(character_id,idx,leg,target_id,target_character,code,scout_type,scout_body,target_type,target_body,summary,state,
              rule_revision,arrived_ms,created_ms,updated_ms) VALUES($1,$2,$3,$4,0,$5,$6,$7,NULL,NULL,$8,$9,$10,$11,$12,$12) ON CONFLICT DO NOTHING
            """,character,s.Idx,s.Leg,s.TargetId,code,type,body,"object:"+wire+":"+s.TargetKind.ToString(CultureInfo.InvariantCulture),
            Mail is null?"skipped":"pending",DS.Revision,at,now);
    }

    // ---------------------------------------------------------------- village visits (8026 / 8057)
    public LocalVisitResult VisitVillage(long account,long character,long charId)
    {
        var village=D.ByCharId(charId);
        if(village is not {Kind:LocalDiscovery.KindVillage} || D.Granter is not { } granter)return new(Forbidden,village,[],[],0);
        var gate=Tx<(int Code,int Ordinal)>(character,(db,tx,now)=>
        {
            if(!LocalFogStore.OpenAt(Fog.Peek(db,tx,character),village.X,village.Y))return(FogTileInvalid,0);
            return Done(db,tx,character,LocalDiscovery.KindVillage,village.Id)?(ScoutStateError,0):(Ok,DoneCount(db,tx,character,LocalDiscovery.KindVillage)+1);
        });
        if(gate.Code!=Ok)return new(gate.Code,village,[],[],0);
        var (loot,story)=D.Roll(LocalDiscovery.KindVillage,gate.Ordinal,NextRandom());
        var now=NowMs;
        var result=granter.Grant(account,character,"village","village:"+village.Id.ToString(CultureInfo.InvariantCulture),loot,null,(db,tx)=>
        {
            if(WorldObjectRegistry.Exec(db,tx,"INSERT INTO local_discovery_done(character_id,kind,point_id,outcome,loot,story,ordinal,rule_revision,done_ms) VALUES($1,11,$2,'visited',$3::jsonb,$4,$5,$6,$7) ON CONFLICT DO NOTHING",
                   character,village.Id,JsonSerializer.Serialize(loot),story,gate.Ordinal,DS.Revision,now)!=1)throw new LocalRewardDenied("village-visited");
            WorldObjectRegistry.Exec(db,tx,"INSERT INTO local_discovery_found(character_id,kind,point_id,found_ms,source) VALUES($1,11,$2,$3,'visit') ON CONFLICT DO NOTHING",character,village.Id,now);
        },new{village=village.Id,ordinal=gate.Ordinal,revision=DS.Revision});
        if(!result.Success || result.Replayed)return new(result.Replayed?ScoutStateError:ItemUseError,village,[],[],0);
        return new(Ok,village,loot,result.Resources,result.ItemEventId);
    }
    // ApiVisitVillageManyReq: every found, unvisited village under open fog.
    public IReadOnlyList<LocalVisitResult> VisitAll(long account,long character)
    {
        var open=Tx(character,(db,tx,now)=>
        {
            var visited=DoneIds(db,tx,character,LocalDiscovery.KindVillage);
            return Found(db,tx,character,now).Keys.Where(k=>k.Item1==LocalDiscovery.KindVillage && !visited.Contains(k.Item2)).Select(k=>k.Item2).Order().ToArray();
        });
        return open.Select(id=>VisitVillage(account,character,LocalDiscovery.VillageCharBase+id)).Where(r=>r.Code==Ok).ToList();
    }

    // ---------------------------------------------------------------- fog items (1059)
    public LocalFogItemResult OpenFogItems(long account,long character,IReadOnlyList<(double X,double Y)> positions)
    {
        if(!DS.FogItems || D.Granter is not { } granter || positions.Count is 0 or >100 || positions.Any(p=>!WorldGrid.Inside(p.X,p.Y)))return new(BadParam,[],0);
        (int,int)[] opened=[];
        var result=granter.Grant(account,character,"fog-item","fog:"+Guid.NewGuid().ToString("N"),[],[new LocalLoot(2,DS.FogItemId,positions.Count)],(db,tx)=>
        {
            WorldObjectRegistry.Exec(db,tx,"SELECT pg_advisory_xact_lock($1,$2)",(int)(CharacterLock%int.MaxValue),checked((int)character)); // same lock as Tx
            var (cx,cy)=City(db,tx,character);
            var cells=positions.SelectMany(p=>LocalFogStore.Block(p.X,p.Y,D.FogItemBlock)).Distinct().ToArray();
            opened=Fog.Open(db,tx,character,cx,cy,cells);
            if(DiscoveryOn && opened.Length>0)Discover(db,tx,character,opened,true,NowMs);
        },new{positions=positions.Count,block=D.FogItemBlock,revision=DS.Revision});
        if(!result.Success)return new(ItemUseError,[],0);
        return new(Ok,opened,result.ItemEventId);
    }

    // ---------------------------------------------------------------- auto exploration (1620/1621)
    private const long DayMs=86_400_000;
    private readonly Dictionary<long,long> _autoTicked=new();
    private LocalAutoState AutoRow(NpgsqlConnection db,NpgsqlTransaction tx,long character,long now,bool persist)
    {
        var max=(long)D.AutoMinutes(CampLevel(db,tx,character))*60;
        int sw=0;long left=max*1000,day=now/DayMs,updated=now;bool exists=false;
        using(var c=WorldObjectRegistry.Cmd(db,tx,"SELECT switch,left_ms,day,updated_ms FROM local_discovery_auto WHERE character_id=$1 FOR UPDATE",character))
        using(var r=c.ExecuteReader())
            if(r.Read()){exists=true;sw=r.GetInt32(0);left=r.GetInt64(1);day=r.GetInt64(2);updated=r.GetInt64(3);}
        var changed=false;
        if(exists && day!=now/DayMs){left=max*1000;day=now/DayMs;changed=true;} // own rule: the budget refills every UTC day
        if(sw==1 && left>0){var spent=Math.Clamp(now-updated,0,left);left-=spent;changed|=spent>0;if(left==0)Event(db,tx,character,0,"auto",null,now);}
        left=Math.Min(left,max*1000);
        if(persist && (changed || !exists))
            WorldObjectRegistry.Exec(db,tx,"""
                INSERT INTO local_discovery_auto(character_id,switch,left_ms,day,updated_ms) VALUES($1,$2,$3,$4,$5)
                ON CONFLICT(character_id) DO UPDATE SET switch=EXCLUDED.switch,left_ms=EXCLUDED.left_ms,day=EXCLUDED.day,updated_ms=EXCLUDED.updated_ms
                """,character,sw,left,day,now);
        return new(sw,max,left/1000,sw==1 && left>0);
    }
    public LocalAutoState AutoInfo(long character)=>Tx(character,(db,tx,now)=>AutoRow(db,tx,character,now,true));
    public (int Code,LocalAutoState State) SetAuto(long character,int value)=>Tx(character,(db,tx,now)=>
    {
        var state=AutoRow(db,tx,character,now,true);
        if(value is not (0 or 1))return(BadParam,state);
        if(value==1 && state.MaxSeconds==0)return(Forbidden,state); // camp below the first AutoExplore level
        WorldObjectRegistry.Exec(db,tx,"UPDATE local_discovery_auto SET switch=$2,updated_ms=$3 WHERE character_id=$1",character,value,now);
        Event(db,tx,character,0,"auto",null,now);
        return(Ok,state with{Switch=value,Started=value==1 && state.LeftSeconds>0});
    });
    private void AutoExploreAll(long now)
    {
        if(!DS.AutoExplore)return;
        var active=Run(db=>
        {
            using var c=WorldObjectRegistry.Cmd(db,null,"SELECT character_id FROM local_discovery_auto WHERE switch=1 AND left_ms>0 LIMIT 200");
            using var r=c.ExecuteReader();var list=new List<long>();while(r.Read())list.Add(r.GetInt64(0));return list;
        });
        foreach(var character in active)
        {
            lock(_autoTicked)
            {
                if(_autoTicked.TryGetValue(character,out var last) && now-last<1000)continue;
                _autoTicked[character]=now;
            }
            AutoTick(character);
        }
    }
    // One auto step: budget accounting, then every idle scout explores the nearest block with closed tiles around the city
    // (own rule: ring search over explore blocks up to searchRadiusBlocks, blocks already targeted by another scout skipped).
    public int AutoTick(long character)=>Tx(character,(db,tx,now)=>
    {
        var state=AutoRow(db,tx,character,now,true);
        if(!state.Started)return 0;
        var scouts=Sync(db,tx,character,now);
        var (cx,cy)=City(db,tx,character);
        var raster=Fog.Load(db,tx,character,cx,cy,out _);
        var sent=0;
        foreach(var s in scouts.Where(x=>x.Phase=="idle"))
        {
            var group=Camp(CampLevel(db,tx,character))?.GroupSize??s.GroupSize;
            var busy=Sync(db,tx,character,now).Where(x=>x.Phase=="explore").Select(x=>(LocalFogGeometry.GroupStart(LocalFogGeometry.Tile(x.ToX),group),LocalFogGeometry.GroupStart(LocalFogGeometry.Tile(x.ToY),group))).ToHashSet();
            if(NearestClosedBlock(raster,cx,cy,group,DS.AutoSearchRadiusBlocks,busy) is not { } dst)break;
            ExploreLeg(db,tx,character,s,dst.X,dst.Y,false,now,true);sent++;
        }
        return sent;
    });
    public static (double X,double Y)? NearestClosedBlock(byte[] raster,double cityX,double cityY,int group,int radius,IReadOnlySet<(int,int)> skip)
    {
        var side=LocalFogGeometry.ClientSide;var world=(int)Math.Ceiling(WorldGrid.Extent/18.0);
        var bx0=LocalFogGeometry.GroupStart(LocalFogGeometry.Tile(cityX),group)/group;var by0=LocalFogGeometry.GroupStart(LocalFogGeometry.Tile(cityY),group)/group;
        for(var ring=0;ring<=radius;ring++)
        {
            (double X,double Y)? best=null;double bestD=double.MaxValue;
            for(var dx=-ring;dx<=ring;dx++)for(var dy=-ring;dy<=ring;dy++)
            {
                if(Math.Max(Math.Abs(dx),Math.Abs(dy))!=ring)continue;
                var gx=(bx0+dx)*group;var gy=(by0+dy)*group;
                if(gx<0 || gy<0 || gx>=world || gy>=world || skip.Contains((gx,gy)))continue;
                var closed=false;
                for(var x=gx;x<gx+group && !closed;x++)for(var y=gy;y<gy+group && !closed;y++)
                    if(x<world && y<world && x<side && y<side && !LocalFogGeometry.IsOpen(raster,side,x,y))closed=true;
                if(!closed)continue;
                var px=(gx+group/2.0)*18;var py=(gy+group/2.0)*18;
                px=Math.Clamp(px,1,WorldGrid.Extent-1);py=Math.Clamp(py,1,WorldGrid.Extent-1);
                var d=(px-cityX)*(px-cityX)+(py-cityY)*(py-cityY);
                if(d<bestD){bestD=d;best=(px,py);}
            }
            if(best is not null)return best;
        }
        return null;
    }
}

// Wire side of local-world-discovery-v1.
public sealed partial class LocalScoutWire
{
    private byte[] F(string api,Dictionary<string,object?> fields)=>protocol.Frame(api,fields);
    public byte[] DiscoveryReply(VersionedProtocolAdapter.GatewayFrame frame,long character)
    {
        var f=frame.Fields??new Dictionary<string,object?>();
        switch(frame.ApiId)
        {
            case 1045:
            {
                var (caves,villages)=service.InvestigateInfo(character);
                return F("ApiInvestigateInfoAck",new(){["CaveIds"]=caves.Cast<object>().ToArray(),["VillageIds"]=villages.Cast<object>().ToArray(),["LLVillageIds"]=Array.Empty<object>()});
            }
            case 1143:return F("ApiGetPlayerScoutFogRecordsAck",new(){["Records"]=service.PlayerRecords(character).Cast<object>().ToArray()});
            case 1145:return F("ApiGetMapAllScoutFogRecordsAck",new(){["Records"]=service.MapRecords().Cast<object>().ToArray()});
            case 1620:return AutoFrame(service.AutoInfo(character)).Concat(Ack(1620,LocalScoutService.Ok)).ToArray();
            default:
            {
                var (code,state)=service.SetAuto(character,f.GetValueOrDefault("Switch") is int sw?sw:-1);
                return AutoFrame(state).Concat(Ack(1621,code)).ToArray();
            }
        }
    }
    public byte[] AutoFrame(LocalAutoState s)=>F("ApiAutoScoutInfoNtf",new(){["Switch"]=s.Switch,["MaxTime"]=s.MaxSeconds,["LeftTime"]=s.LeftSeconds,["TimeStarted"]=s.Started});
    // Login: ScoutHandler.IsOpenAutoExploreSwitch reads DyConst auto_explore_ab (V 1); the client replaces its DyConst table
    // with every ApiDyConstNtf, the server sends no other DyConst.
    public byte[] DyConstFrame()=>service.Settings.Discovery is {AutoExplore:true,AutoExploreDyConst:true} && service.DiscoveryOn
        ?F("ApiDyConstNtf",new(){["Consts"]=new object[]{new Dictionary<string,object?>{["K"]="auto_explore_ab",["V"]=1L}}}):[];
    private IEnumerable<byte> DiscoveryFrames(LocalScoutService.Change c,long character)
    {
        if(!service.DiscoveryOn || service.Discovery is not { } d)return [];
        var bytes=new List<byte>();
        foreach(var (kind,id) in c.Discovered)
            if(d.Find(kind,id) is { } p)
                bytes.AddRange(kind==LocalDiscovery.KindCave?F("ApiCaveUpdateNtf",new(){["Cave"]=d.MapFields(p)}):F("ApiVillageUpdateNtf",new(){["Village"]=d.MapFields(p)}));
        if(c.Done.Length>0)bytes.AddRange(InvestigateNtf(c.Done));
        if(c.Auto)bytes.AddRange(AutoFrame(service.AutoInfo(character)));
        return bytes;
    }
    private byte[] InvestigateNtf(IEnumerable<(int Kind,int Id)> done)=>F("ApiUpdateInvestigateInfoNtf",new()
    {
        ["CaveIds"]=done.Where(x=>x.Kind==LocalDiscovery.KindCave).Select(x=>(object)x.Id).ToArray(),
        ["VillageIds"]=done.Where(x=>x.Kind==LocalDiscovery.KindVillage).Select(x=>(object)x.Id).ToArray(),["LLVillageIds"]=Array.Empty<object>()
    });
    // Requests that book items: the socket inserts the item deliveries between Head and Tail (like the alliance gifts).
    public bool IsItemApi(VersionedProtocolAdapter.GatewayFrame frame)=>service.DiscoveryOn && service.Discovery?.Granter is not null &&
        (frame.ApiId is 8026 or 8057 || frame.ApiId==1059 && service.Settings.Discovery?.FogItems==true);
    public LocalEventReply ItemReply(VersionedProtocolAdapter.GatewayFrame frame,long account,long character)
    {
        var f=frame.Fields??new Dictionary<string,object?>();
        switch(frame.ApiId)
        {
            case 8026:
            {
                var id=f.GetValueOrDefault("CharId") is long c?c:0;
                var r=service.VisitVillage(account,character,id);
                if(r.Code!=LocalScoutService.Ok || r.Village is null)return new([],0,Ack(8026,r.Code));
                // ApiVisitVillageNtf.CharId = the SplitCharId the client sent (OnReceiveVillageGift compares BuildCharId(CharId)).
                var tail=F("ApiVisitVillageNtf",new(){["CharId"]=id,["Loots"]=new Dictionary<string,object?>{["Loots"]=LocalDiscovery.LootList(r.Loot).ToArray()}})
                    .Concat(InvestigateNtf([(LocalDiscovery.KindVillage,r.Village.Id)])).Concat(Ack(8026,LocalScoutService.Ok)).ToArray();
                return new(ResourceFrame(character,r.Resources),r.ItemEventId,tail);
            }
            case 8057:
            {
                var all=service.VisitAll(account,character);
                var tail=F("ApiVisitVillageManyNtf",new(){["CharIdList"]=all.Select(r=>(object)r.Village!.CharId).ToArray(),
                        ["Loots"]=LocalDiscovery.LootList(all.SelectMany(r=>r.Loot).GroupBy(l=>(l.Type,l.SubType)).Select(g=>new LocalLoot(g.Key.Type,g.Key.SubType,g.Sum(l=>l.Value)))).ToArray(),
                        ["Techs"]=Array.Empty<object>()})
                    .Concat(all.Count>0?InvestigateNtf(all.Select(r=>(LocalDiscovery.KindVillage,r.Village!.Id))):[]).Concat(Ack(8057,LocalScoutService.Ok)).ToArray();
                return new(all.Count>0?ResourceFrame(character,all.SelectMany(r=>r.Resources).ToArray()):[],all.Select(r=>r.ItemEventId).DefaultIfEmpty(0).Max(),tail);
            }
            default: // 1059 ApiOpenFogMapReq{Info[PosInfo]}
            {
                var positions=(f.GetValueOrDefault("Info") is System.Collections.IEnumerable info and not string?info.Cast<object?>():[]).OfType<IReadOnlyDictionary<string,object?>>()
                    .Select(p=>(X:p.GetValueOrDefault("X") is float x?(double)x:double.NaN,Y:p.GetValueOrDefault("Y") is float y?(double)y:double.NaN)).ToArray();
                var r=service.OpenFogItems(account,character,positions);
                return new(r.Code==LocalScoutService.Ok?FogFrame(r.Opened):[],r.ItemEventId,Ack(1059,r.Code));
            }
        }
    }
    private byte[] ResourceFrame(long character,LocalRewardResource[] changed)=>changed.Length==0?[]:
        F("ApiResourceNtf",new(){["Res"]=service.WalletOf(character).Select(w=>(object)new Dictionary<string,object?>{["Type"]=w.Type,["Value"]=w.Value}).ToArray()});
}
