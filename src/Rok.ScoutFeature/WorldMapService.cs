using System.Collections.Concurrent;
using System.Text.Json;
using Npgsql;
using Rok.CityUpgradeV286;
using Rok.Persistence;

// Shared multiplayer world map (own rules local-world-v1, docs/local-rules/world-core.md).
// One instance per server process: owns the registry, the session directory and
// the fan-out pump that turns registry change events into per-session frames.
public sealed class WorldMapService:IDisposable
{
    public const string RelocationRuleRevision="local-world-relocation-v1";
    public WorldMapConfig Config {get;}
    public WorldObjectRegistry Registry {get;}
    private readonly VersionedProtocolAdapter _protocol;
    private readonly NativeWorldClock _clock;
    private readonly Func<long,long,long>? _power;
    private readonly CityUpgradeStore? _cities;
    private readonly ILogger? _logger;
    private readonly ConcurrentDictionary<long,WorldMapSession> _sessions=new();
    private readonly CancellationTokenSource _stop=new();
    private readonly object _pumpGate=new();
    private long _cursor,_nextSession;
    private Task? _pump;
    private DateTimeOffset _lastRefresh=DateTimeOffset.MinValue;
    private readonly bool _backgroundPump;

    public WorldMapService(WorldMapConfig config,string connection,VersionedProtocolAdapter protocol,NativeWorldClock clock,
        Func<long,long,long>? power=null,CityUpgradeStore? cities=null,ILogger? logger=null,bool backgroundPump=true)
    {
        Config=config;Registry=new(connection);_protocol=protocol;_clock=clock;_power=power;_cities=cities;_logger=logger;_backgroundPump=backgroundPump;
    }
    public VersionedProtocolAdapter Protocol=>_protocol;
    public int Tick=>_clock.Tick;
    public bool ItemRelocationAvailable=>_cities?.WorldRelocationItemsEnabled==true;
    // local-marches-v1: a character with marches outside cannot relocate (set by LocalMarchService).
    public Func<long,bool>? ActiveMarches {get;set;}
    // core-100: full home troop stock of a character (unit, count) for the own castle's Troop.Units (WorldMapSession.Castle).
    public Func<long,IReadOnlyList<(int Unit,long Count)>>? HomeUnits {get;set;}
    // local-hospital-v1: hospital wounded of the own castle (Unit.BadHurt); null = no hospital feature.
    public Func<long,IReadOnlyDictionary<int,long>>? HomeWounded {get;set;}
    // local-pvp-v1: alliance identity, shield, wall and fight state of a castle (set by LocalMarchService.EnablePvp).
    public Func<long,Dictionary<string,object?>,Dictionary<string,object?>>? CastleDecorator {get;set;}
    public Func<long,long>? ShieldEnd {get;set;} // local-pvp-v1: own shield end (ms) in EnterWorldMapAck.Shield
    public Func<int>? BarfortLevelMax {get;set;} // local-fort-v1: EnterWorldMapAck.BarfortLevelMax (search tab for forts)
    // local-alliance-territory-v1: MapAsTerritory list of a view rectangle (WorldMapNtf.AsTerritorys, TerritoryUpdateNtf).
    public Func<WorldRect,object[]>? TerritoryProvider {get;set;}
    public bool HasMarchesOutside(WorldMapSession session)=>session.Dispatcher.WorldHasActiveMarch() || ActiveMarches?.Invoke(session.Character)==true;
    // local-scout-v1: refusal code while scouts are outside (294 GsMapRelocateHaveScout), null = allowed.
    public Func<long,int?>? RelocationBlock {get;set;}
    // local-kvk-season-v1: point teleport into a Lost Kingdom zone behind a closed gate -> refusal code (null = allowed).
    public Func<long,double,double,int?>? RelocationZone {get;set;}
    // local-scout-v1: own fog raster; a point teleport needs an open target tile (client CheckCanTeleport does the same).
    public Func<long,double,double,bool>? FogOpenAt {get;set;}
    // local-world-discovery-v1: per-viewer villages/caves of a view (WorldMapNtf.Villages/Caves), not in the registry.
    public Func<long,WorldRect,IReadOnlyList<(long CharId,string Wire,Dictionary<string,object?> Fields)>>? DiscoveryProvider {get;set;}
    // Point teleport item: the beginner's teleport while owned and City Hall < 8 (client ItemHandler.NewbieTransCheck,
    // proto 96: GetMyCityLevel < 8 and a beginner item), else the targeted teleport.
    public const int NewbieHallLimit=8;
    public int PointItem(NpgsqlConnection db,NpgsqlTransaction? tx,long character)
    {
        if(Config.NewbieItemId<=0 || WorldObjectRegistry.Scalar(db,tx,"SELECT to_regclass('native_item_state') IS NOT NULL") is not true)return Config.PointItemId;
        if((WorldObjectRegistry.Scalar(db,tx,"SELECT max(level) FROM buildings WHERE character_id=$1 AND kind='city_hall'",character) is int hall?hall:1)>=NewbieHallLimit)return Config.PointItemId;
        return WorldObjectRegistry.Scalar(db,tx,"SELECT item_count FROM native_item_state WHERE character_id=$1 AND item_id=$2 AND expire_raw IS NULL",
            character,Config.NewbieItemId) is long n && n>=1?Config.NewbieItemId:Config.PointItemId;
    }
    public int PointItem(long character){using var db=Registry.Open();return PointItem(db,null,character);}

    // Schema, a castle for every playable character, current castle snapshots.
    public void Initialize()
    {
        Registry.Initialize();
        RepairBlockedCastles();
        using(var db=Registry.Open())
            foreach(var character in WorldCastleSnapshot.PlayableCharacters(db,null))EnsureCastle(character);
        _cursor=Registry.Watermark();
        _lastRefresh=DateTimeOffset.UtcNow;
    }
    // local-world-terrain-v2 one-off repair at server start: castles placed on blocked terrain before the terrain check
    // (e.g. fixture clone chf-scout-001, castle 2 at 3465,5313) move to the nearest free spot; audit local_world_terrain_repairs.
    public IReadOnlyList<(long CharId,double FromX,double FromY,double ToX,double ToY)> RepairBlockedCastles()
    {
        if(Config.Placement.Terrain is null)return [];
        using var db=Registry.Open();using var tx=db.BeginTransaction();
        var moved=WorldCastlePlacement.RepairBlockedCastles(db,tx,Config.Placement);
        tx.Commit();
        foreach(var m in moved)
            _logger?.LogWarning("World castle {CharId} on blocked terrain moved from {FromX},{FromY} to {ToX},{ToY} ({Rule})",m.CharId,m.FromX,m.FromY,m.ToX,m.ToY,WorldTerrainMask.Revision);
        return moved;
    }
    public void Dispose(){_stop.Cancel();try{_pump?.Wait(2000);}catch(AggregateException){}Registry.Dispose();_stop.Dispose();}

    public WorldMapSession Open(INativeGameStore actor,LocalGatewayDispatcher dispatcher)
    {
        if(actor is not PostgresNativeGameStore || !long.TryParse(actor.AppUid,out var account) || account<=0 || actor.PlayerId<=WorldCharIds.PlayerBase)
            throw new UnauthorizedAccessException("Authenticated world map actor required");
        var session=new WorldMapSession(this,Interlocked.Increment(ref _nextSession),account,actor.PlayerId-WorldCharIds.PlayerBase,dispatcher);
        _sessions[session.Id]=session;
        StartPump();
        return session;
    }
    public void Close(WorldMapSession? session){if(session is not null && _sessions.TryRemove(session.Id,out _))session.Complete();}
    public IReadOnlyCollection<WorldMapSession> Sessions=>_sessions.Values.ToArray();

    // Spawn tile of a character created by new-character-v1 (null for historical ones).
    private static (double X,double Y)? AssignedSpawn(NpgsqlConnection db,NpgsqlTransaction tx,long character)
        =>NewCharacterRules.Active?.Spawn.WorldPlacement=="ring"?null:NativeCharacterSpawns.Read(db,tx,character) is { } spawn?(spawn.X,spawn.Y):null;
    public WorldObject EnsureCastle(long character)
    {
        using var db=Registry.Open();using var tx=db.BeginTransaction();
        var castle=WorldCastlePlacement.EnsureCastle(db,tx,character,Config.Placement,"{}",AssignedSpawn(db,tx,character));
        var refreshed=RefreshCastle(db,tx,castle,character)??castle;
        tx.Commit();return refreshed;
    }
    // Writes a new revision only when the visible castle state changed.
    private WorldObject? RefreshCastle(NpgsqlConnection db,NpgsqlTransaction tx,WorldObject castle,long character)
    {
        var old=WorldCastleSnapshot.FromJson(castle.PayloadJson);
        var shield=old?.ShieldEndSeconds ?? (Config.NewbieShieldSeconds>0?DateTimeOffset.UtcNow.ToUnixTimeSeconds()+Config.NewbieShieldSeconds:0);
        var account=WorldObjectRegistry.Scalar(db,tx,"SELECT account_id FROM characters WHERE id=$1",character) as long? ?? 0;
        long power=old?.Power??0;
        try{if(_power is not null && account>0)power=_power(account,character);}
        catch(Exception e) when(e is not OperationCanceledException)
        {_logger?.LogInformation("World castle power unavailable for a character: {Error}",e.GetType().Name);}
        var now=WorldCastleSnapshot.Read(db,tx,character,power,shield);
        if(now is null || now==old)return null;
        return WorldObjectRegistry.UpdatePayload(db,tx,castle.CharId,now.Json(),castle.Revision);
    }
    public void RefreshCastle(long character)
    {
        using var db=Registry.Open();using var tx=db.BeginTransaction();
        if(WorldObjectRegistry.Get(db,tx,WorldCharIds.Castle(character)) is { } castle)RefreshCastle(db,tx,castle,character);
        tx.Commit();
    }
    public WorldCastleSnapshot Snapshot(WorldObject castle)
    {
        if(WorldCastleSnapshot.FromJson(castle.PayloadJson) is { } snapshot)return snapshot;
        using var db=Registry.Open();
        return WorldCastleSnapshot.Read(db,null,castle.OwnerCharacterId??0,0,0)??new("",1,1,0,1,0);
    }

    private void StartPump()
    {
        lock(_pumpGate)
        {
            if(_pump is not null || !_backgroundPump)return;
            _pump=Task.Run(async()=>
            {
                using var timer=new PeriodicTimer(TimeSpan.FromMilliseconds(250));
                try
                {
                    while(await timer.WaitForNextTickAsync(_stop.Token))
                    {
                        try
                        {
                            if(DateTimeOffset.UtcNow-_lastRefresh>=TimeSpan.FromSeconds(Config.CastleRefreshSeconds))
                            {
                                _lastRefresh=DateTimeOffset.UtcNow;
                                using var db=Registry.Open();
                                foreach(var character in WorldCastleSnapshot.PlayableCharacters(db,null))EnsureCastle(character);
                            }
                            PumpOnce();
                        }
                        catch(Exception e) when(e is not OperationCanceledException)
                        {_logger?.LogWarning("World fan-out pass failed: {Error} {Reason} at {Site}",e.GetType().Name,e.Message,
                            e.StackTrace?.Split('\n').Take(4).Select(s=>s.Trim()).Aggregate((a,b)=>a+" | "+b));}
                    }
                }
                catch(OperationCanceledException){}
            });
        }
    }
    // One pass: coalesce new change events per object, load current rows, offer
    // each change to every session. Returns the number of (session,object) targets.
    public int PumpOnce()
    {
        lock(_pumpGate)
        {
            var events=Registry.EventsAfter(_cursor,1024);
            if(events.Count==0)return 0;
            var latest=events.GroupBy(e=>e.CharId).Select(g=>g.Last()).ToArray();
            var current=Registry.GetMany(latest.Select(e=>e.CharId)).ToDictionary(o=>o.CharId);
            var targets=0;
            foreach(var change in latest)
            {
                var obj=current.GetValueOrDefault(change.CharId);
                // A row newer than the event batch is delivered by its own later event.
                var offered=new WorldChange(change.CharId,obj,obj?.Revision??change.Revision,change.X,change.Y);
                // One object whose payload cannot be encoded must not stall the whole fan-out (the cursor would never advance).
                foreach(var session in _sessions.Values)
                {
                    try{if(session.Offer(offered))targets++;}
                    catch(InvalidDataException e)
                    {_logger?.LogWarning("World fan-out skipped object {CharId} kind {Kind}: {Reason}",change.CharId,obj?.Kind.ToString()??"gone",e.Message);}
                }
            }
            _cursor=events[^1].Id;
            return targets;
        }
    }
    public IReadOnlyList<long> Targets(WorldChange change)=>_sessions.Values.Where(s=>s.Wants(change)).Select(s=>s.Id).ToArray();
    // local-combat-v1: transient frames (AttackNtf, SquareFightNtf, death) for every session that
    // sees the point; the owner always gets them. 'forget' drops a dead object from the session.
    public int Broadcast(double x,double y,long? owner,byte[] bytes,long? forget=null)
    {
        var n=0;
        foreach(var session in _sessions.Values)
        {
            if(!session.Sees(x,y) && session.Character!=owner)continue;
            if(forget is { } id && !session.Forget(id) && session.Character!=owner)continue;
            session.Push(bytes);n++;
        }
        return n;
    }

    // local-emoji-v1: ApiMapEmojiNtf for a map emote on 'target' (EmojiHandler.HandleMapEmojiNtf, proto 15):
    // every session that sees the target and the sender (who shows it at once: Sender == own PlayerId).
    // NeedFilter 0: receivers do not restrict it to friendly (alliance) senders. A target outside the
    // registry (client-only object) reaches the sender alone.
    // fix/emoji-display: the sender's own frame is returned for the direct reply (written before the CommAck in
    // the same write, independent of the connection's world push task); only other sessions get it pushed.
    public (byte[] Ntf,int Others,bool InRegistry) Emoji(WorldMapSession sender,long target,int emojiId)
    {
        var bytes=_protocol.Frame("ApiMapEmojiNtf",new Dictionary<string,object?>
        {
            ["EmojiId"]=emojiId,["CharId"]=target,["Sender"]=WorldCharIds.PlayerBase+sender.Character,["NeedFilter"]=0
        });
        if(Registry.Get(target) is not { } o)return(bytes,0,false);
        var others=0;
        foreach(var session in _sessions.Values)
            if(session.Id!=sender.Id && session.Sees(o.X,o.Y)){session.Push(bytes);others++;}
        return(bytes,others,true);
    }

    // Teleport: point (item 44) or random (item 45) through the shared inventory.
    public WorldRelocationOutcome Relocate(WorldMapSession session,int type,double? x,double? y,string key)
    {
        if(!Config.RelocationEnabled || type is not (1 or 2))return WorldRelocationOutcome.Deny(8);
        if(HasMarchesOutside(session))return WorldRelocationOutcome.Deny(206); // GsMapRelocateHaveSquare
        if(RelocationBlock?.Invoke(session.Character) is int blocked)return WorldRelocationOutcome.Deny(blocked);
        if(type==1 && FogOpenAt is { } open && !open(session.Character,x!.Value,y!.Value))return WorldRelocationOutcome.Deny(293); // GsFogTileInvalid
        if(type==1 && RelocationZone?.Invoke(session.Character,x!.Value,y!.Value) is int zone)return WorldRelocationOutcome.Deny(zone); // local-kvk-season-v1
        var randomItem=Config.RandomItemId;
        WorldRelocationPlan Plan(NpgsqlConnection db,NpgsqlTransaction tx)
        {
            WorldCastlePlacement.Lock(db,tx);
            var castle=WorldCastlePlacement.EnsureCastle(db,tx,session.Character,Config.Placement,"{}",AssignedSpawn(db,tx,session.Character));
            (double X,double Y) to;
            if(type==1)
            {
                to=(Math.Round(x!.Value,2),Math.Round(y!.Value,2));
                var check=WorldCastlePlacement.Check(db,tx,Config.Placement,to.X,to.Y,castle.CharId);
                if(check!=WorldPlacementCheck.Free)throw new WorldRelocationDeniedException(check==WorldPlacementCheck.OutsideMap?314:131);
            }
            else to=WorldCastlePlacement.FindRandomFree(db,tx,Config.Placement,Random.Shared,Config.RandomAttempts,castle.CharId)
                ??throw new WorldRelocationDeniedException(316); // GsCantFindPosAround
            return new(castle,type==1?PointItem(db,tx,session.Character):randomItem,type,castle.X,castle.Y,to.X,to.Y,RelocationRuleRevision);
        }
        WorldObject Apply(NpgsqlConnection db,NpgsqlTransaction tx,WorldRelocationPlan plan,long now,int? consumedItem)
        {
            var moved=WorldObjectRegistry.Move(db,tx,plan.Castle.CharId,plan.ToX,plan.ToY,plan.Castle.Revision);
            WorldObjectRegistry.Exec(db,tx,"INSERT INTO world_relocations(account_id,character_id,operation_key,relocate_type,item_id,from_x,from_y,to_x,to_y,castle_revision,rule_revision,created_ms) VALUES($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11,$12)",
                session.Account,session.Character,key,plan.Type,(object?)consumedItem,plan.FromX,plan.FromY,plan.ToX,plan.ToY,moved.Revision,plan.RuleRevision,now);
            return moved;
        }
        try
        {
            WorldObject moved;WorldRelocationPlan used;long itemEvent=0;
            if(Config.ConsumeItems)
            {
                if(_cities is not {WorldRelocationItemsEnabled:true})return WorldRelocationOutcome.Deny(8);
                var result=_cities.RelocateWithItem(session.Account,session.Character,key,Plan,Apply);
                if(!result.Success)return WorldRelocationOutcome.Deny(result.Code);
                moved=result.Castle!;used=result.Plan!;itemEvent=result.ItemEventId;
            }
            else
            {
                using var db=Registry.Open();using var tx=db.BeginTransaction();
                used=Plan(db,tx);moved=Apply(db,tx,used,WorldObjectRegistry.NowMs(),null);tx.Commit();
            }
            return new(true,1,moved,used,itemEvent);
        }
        catch(WorldRelocationDeniedException denied){return WorldRelocationOutcome.Deny(denied.Code);}
    }
    // Explicit, once-only test allocation of teleport items (config testItemGrant).
    public void GrantTestItems(WorldMapSession session)
    {
        if(Config.TestItemGrant<=0 || _cities is not {WorldRelocationItemsEnabled:true})return;
        try{_cities.GrantWorldTeleportTestItems(session.Account,session.Character,Config.TestItemGrant,Config.PointItemId,Config.RandomItemId,Guid.NewGuid().ToString("N"),Config.NewbieItemId);}
        catch(Exception e) when(e is InvalidOperationException or InvalidDataException or UnauthorizedAccessException or NpgsqlException)
        {_logger?.LogInformation("World teleport test allocation skipped: {Error}",e.GetType().Name);}
    }

    // Converts a stored JSON payload into the adapter's dictionary/list/scalar graph.
    public static object? ProtocolValue(JsonElement e)=>e.ValueKind switch
    {
        JsonValueKind.Object=>e.EnumerateObject().ToDictionary(p=>p.Name,p=>ProtocolValue(p.Value)),
        JsonValueKind.Array=>e.EnumerateArray().Select(ProtocolValue).ToList(),
        JsonValueKind.String=>e.GetString(),
        JsonValueKind.Number=>e.TryGetInt64(out var l)?l:e.GetDouble(),
        JsonValueKind.True=>true,JsonValueKind.False=>false,_=>null
    };
}

public sealed record WorldChange(long CharId,WorldObject? Current,long Revision,double X,double Y);
public sealed record WorldRelocationPlan(WorldObject Castle,int ItemId,int Type,double FromX,double FromY,double ToX,double ToY,string RuleRevision);
public sealed record WorldRelocationOutcome(bool Success,int Code,WorldObject? Castle=null,WorldRelocationPlan? Plan=null,long ItemEventId=0)
{
    public static WorldRelocationOutcome Deny(int code)=>new(false,code);
}
public sealed class WorldRelocationDeniedException(int code):Exception("World relocation denied"){public int Code {get;}=code;}
