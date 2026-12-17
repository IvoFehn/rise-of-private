using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;

// Own rule local-ark-battlefield-v1 (docs/local-rules/ark-of-osiris.md, section "Schlachtfeld"): the Ark of Osiris battlefield
// map as an instance (local-instances-v1, DungeonType AllianceBattle 2) for the duration of a running slot. Enter, own city at the
// side's start position, the map's strongholds (neutral), leave. The result stays the team-power rule of local-ark-v1.
// Original contract 1.1.12.20 (AsBattleFieldMgr / AsBattleFieldHandler / UIObjectGVGApply):
//  GVGApply PROGRESS_STARTED shows GVGApply_BtnEnterBattle; "Enter" when AsBattleFieldHandler.CanJoinBattle(teamIdx): player in
//  EnrollInfo[teamIdx] and no world-brief info. Click -> UpdateCurRunningSession -> SetCurRunningRoom: Room[teamIdx].Dungeon
//  (DungeonInfo, AsBattleRoomInfo field 2) becomes dungeonInfo; its Session the running session. AsBattleFieldMgr.EnterBattleField
//  returns silently without a session. Then plain 3010 LandDungeonMapReq{Session,Troops} -> 3011 {StartTime,EndTime} and wrapped
//  3008 EnterDungeonMapReq -> 3009 {WorldMap{Castle,...},InitPos}: Castle.Char.Id = MyCityId, InitPos the camera start;
//  LoadBattleFieldMap(dungeonInfo.cfgID) = alliancebattle_map ID: terrain "<Map>_map_data" from ez_data_map.lb (MapRow 6 ->
//  1080 units, camera 720x720 around the centre). This client ships GVG_66_3_mini/_5/_6 map data but NOT GVG_66 (map 1):
//  with map 1 the main view stays bare sand (client test arkbf-002), so the shipped mapId is 6 (GVG_66_3_mini). Then wrapped WorldStrongholdListReq 1159, RallyListReq, AllianceAlertReq, ActiveCharListReq, UpdateViewReq 1004.
//  ExitBattleField: plain 3014 ExitDungeonMapReq.
// Positions: BluePoses/RedPoses of alliancebattle_map; buildings of the map schema at the guide positions (Silver primer for a
// map schema, Gold primer for schema 0).
// local-ark-battlefield-v2 (play): marches inside the instance (1012/1007/1009/1014, 1010/1050/1137/1197), occupation of buildings,
// points (3106 AsBattleWorldScoreNtf), the Ark (rune category 3, 1058 RuneUpdateNtf, 3111 AsBattleFlagUpdateNtf), a bot side and the
// result from the points (LocalArkStore.FieldScore). See LocalArkBattlefield.Play.cs.
public sealed record LocalArkBattlefieldSettings(int MapId,int CastleSpacing,double MarchSpeed=4,int OccupySeconds=60,int ArkAppearMinutes=3,
    int ArkPointsPerMinute=200,int BotFirstMinutes=2,int BotEveryMinutes=3,int TickSeconds=5,int ArkDeliveryPoints=500,int BotArkRetakeMinutes=3)
{
    public static LocalArkBattlefieldSettings? Load(string? path)
    {
        if(string.IsNullOrWhiteSpace(path))return null;
        using var doc=JsonDocument.Parse(File.ReadAllBytes(path));
        return Parse(doc.RootElement);
    }
    public static LocalArkBattlefieldSettings? Parse(JsonElement root)
    {
        if(!root.TryGetProperty("arkOfOsiris",out var a) || !a.TryGetProperty("enabled",out var on) || !on.GetBoolean())return null;
        if(!a.TryGetProperty("battlefield",out var b) || !b.GetProperty("enabled").GetBoolean())return null;
        int Opt(string k,int d)=>b.TryGetProperty(k,out var v)?v.GetInt32():d;
        var s=new LocalArkBattlefieldSettings(b.GetProperty("mapId").GetInt32(),b.GetProperty("castleSpacing").GetInt32(),
            b.TryGetProperty("marchSpeed",out var ms)?ms.GetDouble():4,Opt("occupySeconds",60),Opt("arkAppearMinutes",3),Opt("arkPointsPerMinute",200),
            Opt("botFirstMinutes",2),Opt("botEveryMinutes",3),Opt("tickSeconds",5),Opt("arkDeliveryPoints",500),Opt("botArkRetakeMinutes",3));
        if(s.MapId<1 || s.CastleSpacing is <4 or >60)throw new InvalidDataException("arkOfOsiris.battlefield: mapId >= 1, castleSpacing 4..60");
        if(s.MarchSpeed is <=0 or >100 || s.OccupySeconds is <1 or >3600 || s.ArkAppearMinutes<0 || s.ArkPointsPerMinute<0 || s.BotFirstMinutes<0 ||
           s.BotEveryMinutes<1 || s.TickSeconds is <1 or >60 || s.BotArkRetakeMinutes<0)
            throw new InvalidDataException("arkOfOsiris.battlefield: marchSpeed 0..100, occupySeconds 1..3600, tickSeconds 1..60, non-negative minutes/points");
        // local-ark-battlefield-v4 (fights, bot garrisons and attacks, teleport) and local-ark-teams-v1 (teams II/III); all own values.
        var f=b.TryGetProperty("fights",out var fe)?fe:default;
        T F<T>(string k,T d,Func<JsonElement,T> read)=>f.ValueKind==JsonValueKind.Object && f.TryGetProperty(k,out var v)?read(v):d;
        s=s with
        {
            Fights=F("enabled",true,v=>v.GetBoolean()),FightMinSeconds=F("minSeconds",10,v=>v.GetInt32()),FightDeadShare=F("deadShare",0.2,v=>v.GetDouble()),
            BotGarrisonUnit=F("botGarrisonUnit",1,v=>v.GetInt32()),BotGarrisonCount=F("botGarrisonCount",1500L,v=>v.GetInt64()),
            BotAttackFirstMinutes=F("botAttackFirstMinutes",5,v=>v.GetInt32()),BotAttackEveryMinutes=F("botAttackEveryMinutes",4,v=>v.GetInt32()),
            BotAttackCount=F("botAttackCount",1500L,v=>v.GetInt64()),BotHeroId=F("botHeroId",2,v=>v.GetInt32()),BotHeroLevel=F("botHeroLevel",10,v=>v.GetInt32()),
            TeleportLimit=Opt("teleportLimit",10),TeleportRadius=Opt("teleportRadius",30)
        };
        if(s.FightMinSeconds is <1 or >300 || !double.IsFinite(s.FightDeadShare) || s.FightDeadShare is <0 or >1 || s.BotGarrisonCount<0 || s.BotAttackCount<0 ||
           s.BotAttackFirstMinutes<0 || s.BotAttackEveryMinutes<1 || s.BotHeroId<1 || s.BotHeroLevel is <1 or >60 || s.TeleportLimit<0 || s.TeleportRadius<0)
            throw new InvalidDataException("arkOfOsiris.battlefield.fights: minSeconds 1..300, deadShare 0..1, non-negative counts/minutes, botHeroLevel 1..60");
        return s;
    }
    // local-ark-battlefield-v4: fights against garrisons (shared combat formula LocalCombatRules, own result rules).
    public bool Fights {get;init;}=true;
    public int FightMinSeconds {get;init;}=10;
    public double FightDeadShare {get;init;}=0.2;
    public int BotGarrisonUnit {get;init;}=1;
    public long BotGarrisonCount {get;init;}=1500;
    public int BotAttackFirstMinutes {get;init;}=5;
    public int BotAttackEveryMinutes {get;init;}=4;
    public long BotAttackCount {get;init;}=1500;
    public int BotHeroId {get;init;}=2;
    public int BotHeroLevel {get;init;}=10;
    // Teleport inside the battlefield (3018 DungeonMapRelocateReq / wrapped 1030): teleports per side and slot (alliancebattle_mapconst
    // Transmission_limit 10 of schema 10003, all available from the start: own rule) and the target distance beyond the radius of an
    // own-side building (Transmission_Radius 30; own reading).
    public int TeleportLimit {get;init;}=10;
    public int TeleportRadius {get;init;}=30;
}

// First/PerMinute: alliancebattle_stronghold FirstAlliance (first occupation) and PerAlliance (own reading: points per minute held);
// OccupySeconds: alliancebattle_occupy_time.FirstTime of the map schema, else battlefield.occupySeconds (own value);
// the Altar of Osiris (stronghold Type 34) only holds the Ark and cannot be occupied (own rule).
public sealed record LocalArkStronghold(int Id,double X,double Y,int Radius,int First=0,int PerMinute=0,int OccupySeconds=60,bool Occupiable=true,int Type=0);
public sealed record LocalArkBattlefieldRules(LocalArkBattlefieldSettings Settings,int MapId,string Map,int MapSize,(double X,double Y) Blue,
    (double X,double Y) Red,LocalArkStronghold[] Strongholds,int Schema=0)
{
    public const int ViewRowOffset=3*7200; // client GVG view row (KingdomGroupMgr custom range y 21601..28799)
    // local-ark-battlefield-v4: the shared combat formula (local-combat-v1, training_Training stats); null = no fights (v3 behaviour).
    public LocalCombatRules? Combat {get;init;}
    public static LocalArkBattlefieldRules FromTables(Func<string,Dictionary<string,JsonElement>[]> table,LocalArkBattlefieldSettings settings,LocalCombatSettings? combat)
    {
        var rules=FromTables(table,settings);
        return settings.Fights && combat is not null?rules with{Combat=LocalCombatRules.FromTables(table,combat)}:rules;
    }
    public static LocalArkBattlefieldRules FromTables(Func<string,Dictionary<string,JsonElement>[]> table,LocalArkBattlefieldSettings settings)
    {
        static int I(Dictionary<string,JsonElement> r,string k)=>r.TryGetValue(k,out var v) && v.ValueKind==JsonValueKind.Number?(int)v.GetDouble():0;
        static string S(Dictionary<string,JsonElement> r,string k)=>r.TryGetValue(k,out var v) && v.ValueKind==JsonValueKind.String?v.GetString()??"":"";
        static (double,double) P(string text)
        {
            var parts=text.Split(':');
            if(parts.Length!=2)throw new InvalidDataException("Position x:y expected: "+text);
            return(double.Parse(parts[0],CultureInfo.InvariantCulture),double.Parse(parts[1],CultureInfo.InvariantCulture));
        }
        var map=table("alliancebattle_map").FirstOrDefault(r=>I(r,"ID")==settings.MapId)??throw new InvalidDataException("alliancebattle_map row "+settings.MapId+" missing");
        var size=I(map,"MapRow")*180;
        if(size<=0)throw new InvalidDataException("alliancebattle_map.MapRow missing");
        var schema=I(map,"Schema");
        // The client resolves a battlefield building by stronghold_Stronghold (ID, Schema = map Schema): a map with its own schema
        // (map 6 GVG_66_3_mini: 10003) has its own building ids (110-115/123-125) and its guide positions in
        // alliancebattle_Silver_primer (Schema column, plain map coordinates). Map 1 (schema 0) uses the Gold guide (view row).
        var radius=table("stronghold_Stronghold").Where(r=>I(r,"Schema")==schema).GroupBy(r=>I(r,"ID")).ToDictionary(g=>g.Key,g=>I(g.First(),"Radius"));
        var found=new List<LocalArkStronghold>();
        LocalArkStronghold[] Finish()
        {
            var ab=table("alliancebattle_stronghold").GroupBy(r=>I(r,"ID")).ToDictionary(g=>g.Key,g=>g.First());
            var occ=table("alliancebattle_occupy_time").Where(r=>I(r,"Schema")==schema).GroupBy(r=>I(r,"Type")).ToDictionary(g=>g.Key,g=>I(g.First(),"FirstTime"));
            var kind=table("stronghold_Stronghold").Where(r=>I(r,"Schema")==schema).GroupBy(r=>I(r,"ID")).ToDictionary(g=>g.Key,g=>I(g.First(),"Type"));
            return found.Select(x=>x with
            {
                First=ab.TryGetValue(x.Id,out var a)?I(a,"FirstAlliance"):0,PerMinute=ab.TryGetValue(x.Id,out var b)?I(b,"PerAlliance"):0,
                OccupySeconds=occ.TryGetValue(x.Id,out var o) && o>0?o:settings.OccupySeconds,Occupiable=kind.GetValueOrDefault(x.Id)!=34,Type=kind.GetValueOrDefault(x.Id)
            }).ToArray();
        }
        if(schema>0)
        {
            // Per building id the most frequent guide position (one table row lists 111 at 465:581 instead of 465:507).
            var votes=table("alliancebattle_Silver_primer").Where(r=>I(r,"Schema")==schema)
                .SelectMany(r=>S(r,"Position").Split(';',StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries))
                .Where(e=>e.IndexOf('|')>0).Select(e=>(Id:int.Parse(e[..e.IndexOf('|')],CultureInfo.InvariantCulture),Pos:e[(e.IndexOf('|')+1)..]))
                .Where(v=>radius.ContainsKey(v.Id)).GroupBy(v=>v.Id);
            foreach(var g in votes.OrderBy(g=>g.Key))
            {
                var (x,y)=P(g.GroupBy(v=>v.Pos).OrderByDescending(p=>p.Count()).ThenBy(p=>p.Key,StringComparer.Ordinal).First().Key);
                if(x>0 && y>0 && x<size && y<size)found.Add(new(g.Key,x,y,radius[g.Key]));
            }
            if(found.Count==0)throw new InvalidDataException("No stronghold positions in alliancebattle_Silver_primer for schema "+schema);
            return new(settings,settings.MapId,S(map,"Map"),size,P(S(map,"BluePoses")),P(S(map,"RedPoses")),Finish(),schema);
        }
        foreach(var row in table("alliancebattle_Gold_primer"))
            foreach(var entry in S(row,"Position").Split(';',StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries))
            {
                var bar=entry.IndexOf('|');if(bar<=0)continue; // "0.0" = no position
                var id=int.Parse(entry[..bar],CultureInfo.InvariantCulture);
                var (x,y)=P(entry[(bar+1)..]);
                // One table value carries an extra digit ("24|594:222220"); own correction: drop it (point symmetry of the map).
                if(y>=10*ViewRowOffset)y=Math.Floor(y/10);
                y-=ViewRowOffset;
                if(x<=0 || y<=0 || x>=size || y>=size || !radius.ContainsKey(id))continue;
                if(found.Any(f=>f.Id==id && Math.Abs(f.X-x)<12 && Math.Abs(f.Y-y)<12))continue;
                found.Add(new(id,x,y,radius[id]));
            }
        if(found.Count==0)throw new InvalidDataException("No stronghold positions in alliancebattle_Gold_primer");
        return new(settings,settings.MapId,S(map,"Map"),size,P(S(map,"BluePoses")),P(S(map,"RedPoses")),Finish());
    }
}

// One march inside a battlefield instance (memory only; a copy of the request's commanders and troops, own rule: no losses,
// nothing leaves or returns to the home city).
public sealed class LocalArkFieldMarch
{
    public long Id;public long Character;public bool Blue;public long Alliance;public string Name="";
    public List<Dictionary<string,object?>> Heroes=[];public List<(int UnitId,long Count)> Units=[];
    public double FromX,FromY,ToX,ToY,HomeX,HomeY;public long StartMs,EndMs,OccupyEndMs,TargetId;public int TargetIndex=-1;public bool TargetArk;
    public string State="moving"; // moving, returning, occupying, garrison, stationed, carrying, fighting (v4)
    public int Leg;public string Tag="";
    public long FightEndMs; // local-ark-battlefield-v4: end of the running fight at TargetIndex
    public bool Bot=>Character==0; // bot garrison or bot attack march (no fighter, no pool)
    public bool Moving=>State is "moving" or "returning";
    public (double X,double Y) PositionAt(long now)
    {
        if(!Moving)return(ToX,ToY);
        var f=EndMs<=StartMs?1:Math.Clamp((now-StartMs)/(double)(EndMs-StartMs),0,1);
        return(FromX+(ToX-FromX)*f,FromY+(ToY-FromY)*f);
    }
}

// One running slot of one pairing: seats (castle positions) of the members who entered, buildings, marches, points, the Ark.
public sealed class LocalArkRun(LocalArkMatch match,long castleBase)
{
    public LocalArkMatch Match {get;}=match;
    public long CastleBase {get;}=castleBase;
    public ConcurrentDictionary<long,(bool Blue,int Seat)> Seats {get;}=new();
    public long CastleId(bool blue,int seat)=>CastleBase+(blue?1:101)+seat;
    public long StrongholdId(int index)=>CastleBase+1000+index;
    public long ArkId=>CastleBase+2000;
    public long NextMarchId()=>CastleBase+3000+(++_marches);
    private int _marches;
    public long[] Owner=[];public bool[] Taken=[];
    public Dictionary<long,LocalArkFieldMarch> Marches {get;}=[];
    public double BlueScore,RedScore;public long ScoreMs;
    public int ArkState; // 0 not yet, 1 at the altar, 2 carried, 3 delivered into a building
    public long ArkCarrier;public int ArkBuilding=-1;
    public HashSet<long> OnMap {get;}=[];
    public int BotDone;
    public bool Started;
    public long EndMs;
    // local-ark-battlefield-v3: Ark points per side (part of the side score), when the Ark came into a building of its current
    // holder (bot retake timer), who delivered it, personal points per fighter (result page), first commander per fighter (MVP),
    // battle end pushed (and to whom).
    public double BlueArkScore,RedArkScore;
    public long ArkSinceMs;public long ArkHolder;
    public Dictionary<long,(double Building,double Flag,int Occupied)> Personal {get;}=[];
    public Dictionary<long,int> Hero {get;}=[];
    public bool Ended;public HashSet<long> Reported {get;}=[];
    public long ScoreLogMs;
    // Idle home units of each fighter at entry (own rule: the battlefield's troop pool is a copy of them).
    public Dictionary<long,(int UnitId,long Count)[]> HomeUnits {get;}=[];
    // local-ark-battlefield-v4: fights. Dead units per fighter leave the battlefield pool until the slot end (wounded go back to it);
    // kills/losses per fighter (KillScore, Killed/BeKilled, HealingCnt on the result pages); bot attacks sent; battle reports to send
    // outside instance.Gate; teleports used per fighter.
    public Dictionary<long,Dictionary<int,long>> Dead {get;}=[];
    public Dictionary<long,(long Kills,long Lost,long Wounded)> Fight {get;}=[];
    public int BotAttacks;public int Fights;
    public System.Collections.Concurrent.ConcurrentQueue<(long Character,byte[] Body,string Key)> Reports {get;}=new();
    public Dictionary<long,(double X,double Y)> Moved {get;}=[]; // teleported castle positions
    public ConcurrentDictionary<long,bool> Promoted {get;}=new(); // local-ark-teams-v1: promoted reserves -> side (blue)
    public int BlueTeleports,RedTeleports; // teleports used per side (3106 V1/V2RelocateCnt = limit - used)
    public LocalArkStore.Record[] Records=[]; // local-ark-records-v1, built at the battle end
}

public sealed partial class LocalArkBattlefield
{
    public const int WorldStrongholdListReq=1159,DungeonMapRelocateReq=3018;
    private static long _runs;
    // Shared by all connections (one wire per connection): pairing -> instance session.
    private static readonly ConcurrentDictionary<string,string> _byMatch=new(StringComparer.Ordinal);
    private static readonly object _gate=new();
    private readonly VersionedProtocolAdapter protocol;private readonly LocalArkStore store;private readonly LocalArkBattlefieldRules rules;
    private readonly LocalInstanceTransport transport;private readonly LocalInstanceRegistry instances;
    public LocalArkBattlefield(VersionedProtocolAdapter protocol,LocalArkStore store,LocalArkBattlefieldRules rules,LocalInstanceTransport transport,LocalInstanceRegistry instances)
    {
        this.protocol=protocol;this.store=store;this.rules=rules;this.transport=transport;this.instances=instances;
        store.FieldScore=FieldScore; // result from the points (local-ark-battlefield-v2)
    }
    public LocalArkBattlefieldRules Rules=>rules;
    public Action<string>? Log {get;set;}
    // Idle home units of this connection's character (set by the socket from the training snapshot; the checks set their own).
    public Func<(int UnitId,long Count)[]>? HomeUnits {get;set;}
    private byte[] Frame(string api,Dictionary<string,object?> f)=>protocol.Frame(api,f);
    private byte[] Comm(int api,int code)=>transport.CommAck(api,code);
    private static string Key(LocalArkMatch m)=>m.BlueIdx<=1?$"{m.Cycle}:{m.Slot}:{m.Blue}":$"{m.Cycle}:{m.Slot}:{m.Blue}:t{m.BlueIdx}";
    private LocalArkBattlefieldSettings S=>rules.Settings;

    // Room[i].Dungeon while the slot runs (AsBattleRoomStateRunning). The instance lives from the slot start to its end; every
    // fighter (members and commanders of both teams) becomes an instance member. At the slot end the instance is finished
    // (no Room.Dungeon, no new entry), but stays claimed for RetainMinutes so that a member still on the map keeps getting
    // answers and can leave (the battlefield HUD keeps polling); then it is removed.
    public const int RetainMinutes=30;
    public Dictionary<string,object?>? DungeonFor(LocalArkMatch m,long slotStart,long slotEnd,long character,long now)
    {
        Sweep(now);
        if(m.Resolved || now<slotStart || now>=slotEnd)return null;
        LocalInstance instance;
        lock(_gate)
        {
            if(!(_byMatch.TryGetValue(Key(m),out var session) && instances.Get(session) is {Finished:false} existing))
            {
                existing=instances.Create(LocalInstanceMaps.TypeAllianceBattle,rules.MapId,character);
                existing.Members.Clear();
                existing.State=LocalInstanceMaps.StateRunning;existing.StartMs=slotStart;existing.EndMs=slotEnd;
                var run=new LocalArkRun(m,9_300_000_000_000+Interlocked.Increment(ref _runs)*10_000)
                    {Owner=new long[rules.Strongholds.Length],Taken=new bool[rules.Strongholds.Length],ScoreMs=slotStart,EndMs=slotEnd};
                existing.Data=run;
                _byMatch[Key(m)]=existing.Session;
                StartTicks(existing,run);
            }
            instance=existing;
            if(Side(m,character) is not null)lock(instance.Gate)instance.Members.Add(character);
            else if(ReserveSide(m,character) is { } reserve && instance.Data is LocalArkRun run)
            {
                // local-ark-teams-v1, substitute promotion (own rule, after AsBattleFieldHandler.CanJoinBattle: a reserve may join while
                // fewer players of its side are on the battlefield than the team has fighters): the reserve becomes a fighter of the
                // pairing for this slot.
                lock(instance.Gate)
                {
                    var seated=run.Seats.Count(x=>x.Value.Blue==reserve.Blue);
                    if(run.Promoted.ContainsKey(character) || seated<reserve.Fighters)
                    {
                        if(run.Promoted.TryAdd(character,reserve.Blue))
                            Log?.Invoke($"Ark battlefield: reserve character {character} promoted to fighter ({(reserve.Blue?"blue":"red")}, {seated}/{reserve.Fighters} on the map)");
                        instance.Members.Add(character);
                    }
                }
            }
        }
        return transport.DungeonInfo(instance,slotEnd);
    }
    // Side and fighter count of the paired team in whose reserves the character is (null otherwise).
    private (bool Blue,int Fighters)? ReserveSide(LocalArkMatch m,long character)
    {
        var player=LocalInstanceMaps.PlayerId(character);
        foreach(var (alliance,blue,idx) in new[]{(m.Blue,true,m.BlueIdx),(m.Red,false,m.RedIdx)})
        {
            if(alliance<=0)continue;
            if(store.Teams(alliance,m.Cycle).FirstOrDefault(t=>t.Idx==idx) is { } team && team.Reserves.Contains(player))return(blue,team.Fighters);
        }
        return null;
    }
    public void Sweep(long now)
    {
        foreach(var (key,session) in _byMatch.ToArray())
        {
            if(instances.Get(session) is not { } i){_byMatch.TryRemove(key,out _);continue;}
            if(i.EndMs<=now && !i.Finished)i.State=LocalInstanceMaps.StateSuccess;
            if(i.EndMs+RetainMinutes*60_000L<=now){instances.Remove(i);_byMatch.TryRemove(key,out _);}
        }
    }
    // The running instance of a pairing (for the result and the live room score), if any fighter got one.
    private (LocalInstance Instance,LocalArkRun Run)? RunOf(LocalArkMatch m)
        =>_byMatch.TryGetValue(Key(m),out var session) && instances.Get(session) is {Data:LocalArkRun run} i?(i,run):null;
    // Blue/red side of a fighter (members and commanders of the paired team of each alliance, local-ark-teams-v1), null for anyone
    // else. Promoted reserves are members (LocalArkStore.PromoteReserve).
    private bool? Side(LocalArkMatch m,long character)
    {
        var player=LocalInstanceMaps.PlayerId(character);
        foreach(var (alliance,blue,idx) in new[]{(m.Blue,true,m.BlueIdx),(m.Red,false,m.RedIdx)})
        {
            if(alliance<=0)continue;
            var team=store.Teams(alliance,m.Cycle).FirstOrDefault(t=>t.Idx==idx);
            if(team is not null && (team.Members.Contains(player) || team.Commanders.Contains(player)))return blue;
        }
        return null;
    }

    public bool Claims(VersionedProtocolAdapter.GatewayFrame f)
    {
        if(f.ApiId is not (LocalInstanceMaps.LandDungeonMapReq or LocalInstanceMaps.ExitDungeonMapReq or LocalInstanceMaps.DungeonMapReq or DungeonMapRelocateReq))return false;
        return f.Fields?.GetValueOrDefault("Session") is string session && instances.Get(session) is {Type:LocalInstanceMaps.TypeAllianceBattle,Data:LocalArkRun};
    }

    public byte[] Handle(VersionedProtocolAdapter.GatewayFrame f,long account,long character,Action<string>? log=null)
    {
        var fields=f.Fields??new Dictionary<string,object?>();
        var instance=instances.Get((string)fields["Session"]!)!;
        var run=(LocalArkRun)instance.Data!;
        Log??=log;
        switch(f.ApiId)
        {
            case LocalInstanceMaps.LandDungeonMapReq:
                if(!instance.Members.Contains(character) || instance.Finished)return Comm(f.ApiId,LocalInstanceMaps.NotInThisDungeon);
                log?.Invoke($"Ark battlefield land: slot {run.Match.Slot}");
                return Frame("ApiLandDungeonMapAck",new(){["StartTime"]=instance.StartMs,["EndTime"]=instance.EndMs});
            case DungeonMapRelocateReq:
            {
                // Plain 3018 {Session,Pos} (UIObjectGVGCityTeleportPopUp.ReqTeleport): CommAck; the castle moves with wrapped 1036 to all.
                if(!instance.Members.Contains(character))return Comm(f.ApiId,LocalInstanceMaps.NotInThisDungeon);
                int code;List<(long? To,byte[] Bytes)> moved=[];
                lock(instance.Gate)code=Teleport(instance,run,character,Point(fields.GetValueOrDefault("Pos")),store.NowMs,moved,log);
                Fanout(instance,run,moved,null);
                return Comm(f.ApiId,code);
            }
            case LocalInstanceMaps.ExitDungeonMapReq:
                // Own rule: leaving keeps the seat and the marches; the member can enter again while the slot runs.
                lock(instance.Gate)run.OnMap.Remove(character);
                log?.Invoke($"Ark battlefield left: slot {run.Match.Slot}");
                return Comm(f.ApiId,LocalInstanceMaps.CodeOk);
            default:
            {
                var message=transport.Unwrap(f);
                if(!instance.Members.Contains(character))return transport.Wrap(message.Session,Comm(message.Inner.ApiId,LocalInstanceMaps.NotInThisDungeon));
                byte[] inner;List<(long? To,byte[] Bytes)> others;bool ended;var now=store.NowMs;
                lock(instance.Gate)
                {
                    // Everything due until now first (arrivals, occupation, bot, Ark); its pushes go to the others on the map.
                    var due=Advance(instance,run,now);
                    ended=EndIfDue(instance,run,now,due);
                    inner=due.Where(d=>d.To is null || d.To==character).SelectMany(d=>d.Bytes).Concat(Nested(instance,run,message.Inner,character,log,out var extra)).ToArray();
                    others=due.Where(d=>d.To!=character).Concat(extra).ToList();
                    // The battle end for a fighter still on the map who has not got it yet (local-ark-battlefield-v3).
                    if(run.Ended && run.Seats.ContainsKey(character) && run.Reported.Add(character))
                    {
                        inner=inner.Concat(EndFrames(run,character)).ToArray();
                        log?.Invoke($"Ark battlefield end: result page sent to character {character} with its request");
                    }
                }
                Fanout(instance,run,others,character);
                FlushReports(run); // local-ark-battlefield-v4 battle report mails
                if(ended)AfterEnd(run,now);
                var wrapped=transport.Wrap(message.Session,inner);
                // Troop pool on two more channels (client test arkbf2-005: the wrapped 1234 alone left the troop window empty):
                // as a plain 1234 (TrainingHandler.UnitList, read when the troop window has no battlefield session) and as a separate
                // wrapped push after the reply (the channel the live 3106 score uses).
                if(message.Inner.ApiId is LocalInstanceMaps.EnterDungeonMapReq or LocalInstanceMaps.UpdateViewReq or WorldStrongholdListReq or 1012)
                {
                    byte[] pool,home;lock(instance.Gate){pool=Barracks(run,character,"push");home=Barracks(run,character,"plain",full:true);}
                    if(pool.Length>0)
                    {
                        // The plain one carries the full home counts: it lands in the city troop list (TrainingHandler.UnitList).
                        wrapped=wrapped.Concat(home).ToArray();
                        var session=message.Session;
                        LocalInstanceTimers.After(instance,TimeSpan.FromMilliseconds(500),async()=>await LocalInstanceTimers.Send(character,transport.Wrap(session,pool)),
                            e=>Log?.Invoke("Ark battlefield troop pool push failed: "+e.GetType().Name));
                    }
                }
                return wrapped;
            }
        }
    }

    private byte[] Nested(LocalInstance instance,LocalArkRun run,VersionedProtocolAdapter.GatewayFrame inner,long character,Action<string>? log,
        out List<(long? To,byte[] Bytes)> broadcast)
    {
        broadcast=[];
        var f=inner.Fields??new Dictionary<string,object?>();
        var now=store.NowMs;
        switch(inner.ApiId)
        {
            case LocalInstanceMaps.EnterDungeonMapReq:
            {
                var seat=Seat(run,character);
                run.OnMap.Add(character);
                if(HomeUnits is { } home)
                {
                    try{run.HomeUnits[character]=home();}
                    catch(Exception error) when(error is InvalidOperationException or UnauthorizedAccessException or Npgsql.NpgsqlException or InvalidDataException)
                    {log?.Invoke("Ark battlefield troop pool unavailable: "+error.GetType().Name);}
                }
                else log?.Invoke("Ark battlefield troop pool: no home-unit source on this connection");
                var map=transport.WorldMap(rules.Map,LocalInstanceTransport.Tick(instance),[]);
                var castle=Castle(run,character,seat);
                map["Castle"]=castle;
                var pos=(IReadOnlyDictionary<string,object?>)((IReadOnlyDictionary<string,object?>)castle["Char"]!)["Pos"]!;
                log?.Invoke($"Ark battlefield entered: slot {run.Match.Slot}, {(seat.Blue?"blue":"red")} seat {seat.Seat}");
                // Battle state, members (HUD fighters), points, own marches and the Ark right after the map (own order).
                broadcast.Add((null,MapInfo(instance,run)));
                return Frame("ApiEnterDungeonMapAck",new(){["WorldMap"]=map,["TS"]=LocalInstanceMaps.NowMs,["InitPos"]=new Dictionary<string,object?>(pos),["DungeonId"]=rules.MapId})
                    .Concat(State(instance)).Concat(MapInfo(instance,run)).Concat(Score(run)).Concat(Index(run,run.Marches.Values.Where(m=>m.Character==character),now))
                    .Concat(run.ArkState>0?Flag(run,instance,now):Array.Empty<byte>()).Concat(Barracks(run,character)).ToArray();
            }
            case LocalInstanceMaps.UpdateViewReq:
            {
                var view=f.GetValueOrDefault("Pos") as IReadOnlyDictionary<string,object?>;
                log?.Invoke($"Ark battlefield view: {view?.GetValueOrDefault("X")}:{view?.GetValueOrDefault("Y")} level {f.GetValueOrDefault("Level")}");
                // Every seated city incl. the viewer's own (as the world map does: own city always in the view reply), every
                // march on the map, the buildings with their owners, the Ark while it stands at the altar.
                var ntf=new Dictionary<string,object?>
                {
                    ["Castles"]=run.Seats.Select(s=>(object)Castle(run,s.Key,s.Value)).ToArray(),
                    ["Fortresses"]=rules.Strongholds.Select((s,i)=>(object)Fortress(run,s,i)).ToArray(),
                    ["Squares"]=run.Marches.Values.Where(m=>m.State is not "garrison").Select(m=>(object)Square(run,m,now)).ToArray(),
                    ["Runes"]=run.ArkState==1?new object[]{Rune(run,instance)}:Array.Empty<object>(),
                    ["View"]=view is null?LocalInstanceTransport.Pos(rules.MapSize/2.0,rules.MapSize/2.0):new Dictionary<string,object?>(view),
                    ["Tick"]=LocalInstanceTransport.Tick(instance),["Level"]=f.GetValueOrDefault("Level") is int level?level:1,
                    ["RemoveList"]=Array.Empty<object>(),["RemoveOld"]=false
                };
                // The troop pool again with every view reply: during the 3009 processing the client may not yet treat the battlefield
                // as its special session (DungeonMgr.CheckCurSpecialSession / session data), so the pool sent with 3009 alone can miss
                // DungeonData.HandleApiCastleDetailTroopNtf (client test arkbf2-004: troop window still empty).
                return Frame("ApiWorldMapNtf",ntf).Concat(Comm(inner.ApiId,LocalInstanceMaps.CodeOk)).Concat(Barracks(run,character)).ToArray();
            }
            case WorldStrongholdListReq:
                return Frame("ApiWorldStrongholdListAck",new()
                {
                    ["List"]=rules.Strongholds.Select((s,i)=>(object)new Dictionary<string,object?>
                    {
                        ["CharType"]=4,["StrongholdType"]=s.Id,["CharId"]=run.StrongholdId(i),["Pos"]=LocalInstanceTransport.Pos(s.X,s.Y),
                        ["AllianceId"]=run.Owner[i],["Dir"]=LocalInstanceTransport.Pos(0,1),["Buffs"]=Array.Empty<object>(),["Status"]=StrongholdOpen,["StatusEndTime"]=instance.EndMs,
                        ["AreasAround"]=Array.Empty<object>()
                    }).ToArray(),
                    ["ABList"]=Array.Empty<object>()
                })
                // 1159 comes once right after the scene has loaded: state, fighters, points and the troop pool again (frames batched
                // with 3009 may be dropped while the client loads the battlefield scene).
                .Concat(State(instance)).Concat(MapInfo(instance,run)).Concat(Score(run)).Concat(Barracks(run,character)).ToArray();
            default:
                if(Play(instance,run,inner,character,now,log,broadcast) is { } played)return played;
                // Own rule: other requests on the battlefield (rallies, skills, chat helpers ...) are acknowledged without effect.
                // Logged with their fields: the client test shows which further requests the battlefield sends.
                log?.Invoke($"Ark battlefield unhandled: {inner.ApiName} ({inner.ApiId}) {LocalMarchWire.RequestSummary(inner.Fields)}");
                return Comm(inner.ApiId,LocalInstanceMaps.CodeOk);
        }
    }

    // Castle position: the teleported one, else the seat (local-ark-battlefield-v4).
    private (double X,double Y) CastlePos(LocalArkRun run,long character,(bool Blue,int Seat) seat)
        =>run.Moved.TryGetValue(character,out var p)?p:SeatPos(seat.Blue,seat.Seat);
    private (bool Blue,int Seat) Seat(LocalArkRun run,long character)=>run.Seats.GetOrAdd(character,c=>
    {
        var blue=Side(run.Match,c)??(run.Promoted.TryGetValue(c,out var promoted)?promoted:true);
        lock(run.Seats)return(blue,run.Seats.Values.Count(v=>v.Blue==blue && v.Seat>=0));
    });
    // Seat n of a side: rows of five around the side's start position, castleSpacing apart, kept on the map.
    public (double X,double Y) SeatPos(bool blue,int seat)
    {
        var (bx,by)=blue?rules.Blue:rules.Red;var d=rules.Settings.CastleSpacing;
        var x=bx+(seat%5-2)*d;var y=by+(seat/5)*d*(by>rules.MapSize/2.0?-1:1);
        return(Math.Clamp(x,d,rules.MapSize-d),Math.Clamp(y,d,rules.MapSize-d));
    }
    private long AllianceOf(LocalArkRun run,bool blue)=>blue?run.Match.Blue:run.Match.Red;
    // MapAlliance of a side (the bot side "Osiris Guardians [OSR]" as in 3101).
    private Dictionary<string,object?>? AllianceInfo(long alliance)
    {
        if(alliance==0)return null;
        if(alliance<0)return new(){["Id"]=alliance,["Name"]="Osiris Guardians",["Abbr"]="OSR",["Logo"]="1"};
        var a=store.Alliances.Alliance(alliance);
        return a is null?null:new(){["Id"]=alliance,["Name"]=a.Name,["Abbr"]=a.Abbr,["Logo"]=a.Logo};
    }
    private Dictionary<string,object?> CharInfo(long id,int type,double x,double y,float radius,long alliance)
    {
        var c=new Dictionary<string,object?>{["Id"]=id,["Type"]=type,["Pos"]=LocalInstanceTransport.Pos(x,y),["Radius"]=radius,
            ["Dir"]=LocalInstanceTransport.Pos(0,1),["AllianceId"]=alliance};
        if(AllianceInfo(alliance) is { } a)c["Alliance"]=a;
        return c;
    }

    private Dictionary<string,object?> Castle(LocalArkRun run,long character,(bool Blue,int Seat) seat)
    {
        var p=store.Alliances.Player(character);
        var me=LocalInstanceMaps.PlayerId(character);var name=p?.Name??"";var (x,y)=CastlePos(run,character,seat);
        var c=CharInfo(run.CastleId(seat.Blue,seat.Seat),3,x,y,1f,p?.Alliance??0L);c["CountryId"]=1;
        return new()
        {
            ["Char"]=c,
            ["PlayerId"]=me,["Name"]=name,["TownCenterLevel"]=Math.Max(1,p?.HallLevel??1),["CityWallLevel"]=1,["Power"]=p?.Power??0L,
            ["Civilization"]=Math.Max(1,p?.Civilization??1),["Avatar"]=LocalAvatar.Of(character,"1"),
            ["Captain"]=new Dictionary<string,object?>{["PlayerId"]=me,["PlayerName"]=name,["TroopId"]=0L,["AppUid"]="",["SkillSystem"]=new Dictionary<string,object?>()},
            ["GuardTower"]=new Dictionary<string,object?>{["HP"]=1000,["HPSpeed"]=0,["Interval"]=1L,["NextUpdateTime"]=0L,["Level"]=1,["TickHP"]=1000},
            ["Troop"]=new Dictionary<string,object?>{["TroopId"]=0L,["PlayerId"]=me,["PlayerName"]=name,["Heros"]=Array.Empty<object>(),
                ["Units"]=Array.Empty<object>(),["TransferLimit"]=0,["TransferMax"]=0,["TransferUpdateTime"]=0L},
            ["Durability"]=1000d,["MaxDurability"]=1000d,["HP"]=new Dictionary<string,object?>{["HP"]=1000L,["MaxHP"]=1000L}
        };
    }
    // StrongholdStatusAttack (1): open to marches until the slot end. StrongholdStatusRest (2) is a shield for the client
    // (WorldMapHandler.IsFortressInShield; MapUIAltarPopUp.OnAttack then only shows LC_OTHER_ALTAR_SHIELD_TIPS - client test arkbf2-002).
    public const int StrongholdOpen=1;
    // MapFortress (char type Fortress 4) as the KvK strongholds (local-kvk-combat-v1): owner = occupying side, open, full HP.
    private Dictionary<string,object?> Fortress(LocalArkRun run,LocalArkStronghold s,int index)
    {
        var owner=run.Owner.Length>index?run.Owner[index]:0L;
        var garrison=run.Marches.Values.Where(m=>m.State=="garrison" && m.TargetIndex==index).ToList();
        return new()
        {
            ["Char"]=CharInfo(run.StrongholdId(index),4,s.X,s.Y,s.Radius,owner),
            ["Type"]=s.Id,["Troops"]=garrison.Select(m=>(object)Troop(m)).ToArray(),["Status"]=StrongholdOpen,["StatusEndTime"]=run.EndMs,
            ["Territory"]=new Dictionary<string,object?>{["OccupyTime"]=0L,["Radius"]=s.Radius},
            ["Captain"]=garrison.FirstOrDefault() is { } g?Captain(g):new Dictionary<string,object?>{["PlayerId"]=0L,["PlayerName"]="",["TroopId"]=0L,["Heros"]=Array.Empty<object>(),
                ["SkillSystem"]=new Dictionary<string,object?>{["Casting"]=Array.Empty<object>(),["Buffs"]=Array.Empty<object>()}},
            ["HP"]=new Dictionary<string,object?>{["HP"]=1_000_000L,["MaxHP"]=1_000_000L},
            ["IsFighting"]=run.Marches.Values.Any(m=>m.State=="fighting" && m.TargetIndex==index),["Buffs"]=Array.Empty<object>(), // local-ark-battlefield-v4
            ["CanAttackAsIds"]=Array.Empty<object>(),["CanAttackLegionIds"]=Array.Empty<object>(),["ReserveTroops"]=Array.Empty<object>()
        };
    }
}
