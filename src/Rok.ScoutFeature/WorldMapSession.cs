using System.Text.Json;
using System.Threading.Channels;
using Rok.Persistence;

public enum WorldViewDecision { None, Update, Disappear }

// Per-connection world view: camera rectangle, objects already sent to this
// client (with revision) and the queue of pushed change frames.
public sealed class WorldMapSession
{
    private readonly WorldMapService _world;
    private readonly object _gate=new();
    private readonly Dictionary<long,long> _known=new();
    private readonly Channel<byte[]> _outbox=Channel.CreateUnbounded<byte[]>(new(){SingleReader=true});
    private bool _entered,_firstView,_legacyShown;
    private int _realm; // local-realms-v1: realm of the own castle (0 while realms are off)
    private WorldRect? _view;
    public long Id {get;}
    public long Account {get;}
    public long Character {get;}
    public long CastleId {get;}
    public LocalGatewayDispatcher Dispatcher {get;}
    public ChannelReader<byte[]> Outbox=>_outbox.Reader;
    public WorldRect? View{get{lock(_gate)return _view;}}
    public IReadOnlyCollection<long> Known{get{lock(_gate)return _known.Keys.ToArray();}}

    public WorldMapSession(WorldMapService world,long id,long account,long character,LocalGatewayDispatcher dispatcher)
    {_world=world;Id=id;Account=account;Character=character;CastleId=WorldCharIds.Castle(character);Dispatcher=dispatcher;}
    internal void Complete()=>_outbox.Writer.TryComplete();
    // local-combat-v1: camera test, transient push and forgetting a dead object.
    public bool Sees(double x,double y){lock(_gate)return _entered && _view is { } v && v.Contains(x,y);}
    public void Push(byte[] bytes)=>_outbox.Writer.TryWrite(bytes);
    public bool Forget(long charId){lock(_gate)return _known.Remove(charId);}
    private VersionedProtocolAdapter P=>_world.Protocol;
    private WorldMapConfig Config=>_world.Config;
    // The single-player prototype march/food (CharId 2) is anchored to the legacy
    // spawn; it is only shown to the character whose castle still stands there.
    private bool LegacyAt(WorldObject? castle)
    {
        var spawn=LocalGatewayDispatcher.LegacyMapSpawn();
        return Config.LegacyPrototypeObjects && castle is not null && castle.X==spawn.X && castle.Y==spawn.Y;
    }

    public static bool Handles(int api)=>api is 1001 or 1092 or 1004 or 1161 or 1190 or 1031 or 1030;
    public byte[] Reply(VersionedProtocolAdapter.GatewayFrame frame)=>frame.ApiId switch
    {
        1001=>EnterWorldMap(),
        1092=>EnterWorldMapSimple(),
        1004 or 1161=>UpdateView(frame),
        1190=>CharReq(frame),
        1031=>RelocateCheck(frame),
        _=>throw new InvalidOperationException("Relocation needs the inventory-gated path")
    };

    public byte[] EnterWorldMap()
    {
        var castle=_world.EnsureCastle(Character);
        _world.GrantTestItems(this);
        var snapshot=_world.Snapshot(castle);
        var legacy=LegacyAt(castle);
        var marches=OwnMarches();
        lock(_gate)
        {
            _realm=castle.Realm;
            _known.Clear();_known[CastleId]=castle.Revision;_entered=true;_firstView=true;_view=null;_legacyShown=legacy;
            foreach(var m in marches)_known[m.CharId]=m.Revision;
        }
        var own=marches.Select(Payload).OfType<WirePayload>().ToArray();
        var squares=(legacy?Dispatcher.WorldLegacySquares():Array.Empty<object>()).Concat(own.Where(p=>p.Wire=="Squares").Select(p=>(object)p.Fields)).ToArray();
        var fields=new Dictionary<string,object?>
        {
            ["Castle"]=Castle(castle),
            ["Squares"]=squares,
            // Own rule local-scout-v1: every scout slot of the camp; otherwise local-fte-v1: the intro scout
            // (idle at the city) once the scout camp stands.
            ["Scouts"]=LocalScoutService.Current is { } scouts?scouts.Scouts(Character).Select(s=>(object)scouts.MapScout(s,scouts.NowMs,0)).ToArray():
                LocalFteStore.Current is { } fte && fte.ScoutAvailable(Character)?new object[]{fte.Scout(Character,(float)castle.X,(float)castle.Y)}:Array.Empty<object>(),
            ["Tick"]=_world.Tick,["Width"]=WorldGrid.Extent,["Height"]=WorldGrid.Extent,
            ["GridWidth"]=16,["GridHeight"]=16,["GridV3Width"]=16,["GridV3Height"]=16,
            ["TerritoryGridWidth"]=16,["TerritoryGridHeight"]=16,["TerritoryGridRadius"]=8,
            ["NpcLevelMax"]=Config.NpcLevelMax,["RssLevelMax"]=Config.RssLevelMax,
            // WorldMgr proto 38: RssSearchHandler.SetMaxLevel(NpcLevelMax, RssLevelMax, BarfortLevelMax); 0 hides the fort search tab.
            ["BarfortLevelMax"]=_world.BarfortLevelMax?.Invoke()??0,
            ["Shield"]=new Dictionary<string,object?>{["CharId"]=castle.CharId,["ShieldEndTime"]=_world.ShieldEnd?.Invoke(Character)??snapshot.ShieldEndSeconds,["Tick"]=_world.Tick},
            ["DetailTroop"]=Dispatcher.WorldDetailTroop(),
            ["TickIntv"]=NativeWorldClock.IntervalMs
        };
        // feature/garrison: own trading post carriages (EnterWorldMapAck.Carriages, MapCarriage).
        if(own.Any(p=>p.Wire=="Carriages"))fields["Carriages"]=own.Where(p=>p.Wire=="Carriages").Select(p=>(object)p.Fields).ToArray();
        var reply=P.Frame("ApiEnterWorldMapAck",fields);
        return legacy?reply.Concat(Dispatcher.WorldActiveMarchIndex()).ToArray():reply;
    }

    // Own rule local-world-simple-v1 (docs/local-rules/world-map.md): 1092 ApiEnterWorldMapSimpleReq, sent by
    // WorldMgr.RefreshSimpleData when the client returns from a dungeon/scenario/Ark (UIObjectMapHudPanel
    // EVENT_FROM_DUNGEON_OR_SCENE_EXITED, AsyncPVPMgr, AsyncAllianceBattleMgr). WorldMapHandler.HandleEnterWorldSimpleMapAck
    // adds PlySqs (own march squares) and Scouts, then WorldMgr resyncs every own char at Tick. Same values as the full
    // EnterWorldMapAck (MapID "" = normal map); the camera view is kept (the next UpdateView refreshes the rest).
    public byte[] EnterWorldMapSimple()
    {
        var castle=_world.EnsureCastle(Character);
        var marches=OwnMarches();
        lock(_gate){foreach(var m in marches)_known[m.CharId]=m.Revision;}
        var own=marches.Select(Payload).OfType<WirePayload>().Where(p=>p.Wire=="Squares").Select(p=>(object)p.Fields).ToArray();
        return P.Frame("ApiEnterWorldMapSimpleAck",new Dictionary<string,object?>
        {
            ["Scouts"]=LocalScoutService.Current is { } scouts?scouts.Scouts(Character).Select(s=>(object)scouts.MapScout(s,scouts.NowMs,0)).ToArray():
                LocalFteStore.Current is { } fte && fte.ScoutAvailable(Character)?new object[]{fte.Scout(Character,(float)castle.X,(float)castle.Y)}:Array.Empty<object>(),
            ["Tick"]=_world.Tick,["MapID"]="",["TickIntv"]=NativeWorldClock.IntervalMs,["PlySqs"]=own
        });
    }
    public byte[] UpdateView(VersionedProtocolAdapter.GatewayFrame frame)
    {
        var f=frame.Fields!;
        if(f.GetValueOrDefault("Pos") is not Dictionary<string,object?> pos || pos.GetValueOrDefault("X") is not float x ||
           pos.GetValueOrDefault("Y") is not float y || !float.IsFinite(x) || !float.IsFinite(y))return Ack(frame.ApiId,4);
        var level=f.GetValueOrDefault("Level") is int l && l>0?l:1;
        var view=Config.View(Math.Clamp(x,0,WorldGrid.Extent-1),Math.Clamp(y,0,WorldGrid.Extent-1),level);
        if(!_entered)_world.EnsureCastle(Character);
        var visible=_world.Registry.Query(view).ToList();
        if(WorldRealms.Enabled && _world.Registry.Get(CastleId) is { } home)
        {
            lock(_gate)_realm=home.Realm;
            visible.RemoveAll(o=>!WorldRealms.Visible(o.Realm,home.Realm)); // local-realms-v1
        }
        if(visible.All(o=>o.CharId!=CastleId) && _world.Registry.Get(CastleId) is { } own)visible.Add(own); // Own city is always known.
        foreach(var m in OwnMarches())if(visible.All(o=>o.CharId!=m.CharId))visible.Add(m); // Own marches too (local-marches-v1).
        var legacy=LegacyAt(visible.SingleOrDefault(o=>o.CharId==CastleId));
        var castles=new List<object>();var lists=new Dictionary<string,List<object>>();
        // local-world-discovery-v1: villages/caves of this viewer (static, revision 1, never in the registry).
        var discovered=_world.DiscoveryProvider?.Invoke(Character,view)??[];
        long[] removed;bool removeOld;
        lock(_gate)
        {
            _entered=true;_view=view;
            removeOld=_firstView && Config.RemoveOldOnEnter;_firstView=false;
            var ids=visible.Select(o=>o.CharId).Concat(discovered.Select(d=>d.CharId)).ToHashSet();
            removed=_known.Keys.Where(k=>!ids.Contains(k)).ToArray();
            foreach(var k in removed)_known.Remove(k);
            foreach(var o in visible)_known[o.CharId]=o.Revision;
            foreach(var d in discovered)_known[d.CharId]=1;
            if(!legacy && _legacyShown)removed=[..removed,2L];
            _legacyShown=legacy;
        }
        foreach(var o in visible)
        {
            if(o.Kind==WorldObjectKind.Castle){castles.Add(Castle(o));continue;}
            if(Payload(o) is not { } p)continue;
            (lists.TryGetValue(p.Wire,out var list)?list:lists[p.Wire]=new()).Add(p.Fields);
        }
        foreach(var d in discovered)(lists.TryGetValue(d.Wire,out var dl)?dl:lists[d.Wire]=new()).Add(d.Fields);
        if(legacy)
        {
            (lists.TryGetValue("Squares",out var sq)?sq:lists["Squares"]=new()).AddRange(Dispatcher.WorldLegacySquares());
            (lists.TryGetValue("Rss",out var rss)?rss:lists["Rss"]=new()).Add(Dispatcher.WorldLegacyFood());
        }
        var ntf=new Dictionary<string,object?>
        {
            ["Castles"]=castles.ToArray(),["View"]=new Dictionary<string,object?>{["X"]=x,["Y"]=y},
            ["Tick"]=_world.Tick,["Level"]=level,["RemoveList"]=removed,["RemoveOld"]=removeOld
        };
        foreach(var (wire,list) in lists)ntf[wire]=list.ToArray();
        // local-alliance-territory-v1: WorldMapHandler.HandleTerritoryInWorldNtf (View, Level, AsTerritorys -> HandleTerritoryList).
        if(_world.TerritoryProvider is { } territory)ntf["AsTerritorys"]=territory(view);
        // local-kvk-season-v1: in the Lost Kingdom the held strongholds' areas replace the home-map alliance territory.
        if(LocalKvkSeasonService.StrongholdTerritory?.Invoke(Character,view) is { } held)ntf["AsTerritorys"]=held;
        return P.Frame("ApiWorldMapNtf",ntf).Concat(Ack(frame.ApiId,1)).ToArray();
    }

    public byte[] CharReq(VersionedProtocolAdapter.GatewayFrame frame)
    {
        if(frame.Fields?.GetValueOrDefault("CharId") is not long id)return Ack(1190,4);
        if(id==2 && LegacyAt(_world.Registry.Get(CastleId)))
            return P.Frame("ApiCharAck",new Dictionary<string,object?>{["CharType"]=6,["Rss"]=Dispatcher.WorldLegacyFood()});
        if(_world.Registry.Get(id) is not { } o)return Ack(1190,2);
        if(o.Kind==WorldObjectKind.Castle)return P.Frame("ApiCharAck",new Dictionary<string,object?>{["CharType"]=3,["Castle"]=Castle(o)});
        if(Payload(o) is not { } p || p.MapCharField is null)return Ack(1190,2);
        return P.Frame("ApiCharAck",new Dictionary<string,object?>{["CharType"]=p.CharType,[p.MapCharField]=p.Fields});
    }

    public byte[] RelocateCheck(VersionedProtocolAdapter.GatewayFrame frame)
    {
        var f=frame.Fields!;
        // UIObjectMapUICityTeleportHandler.CheckCanTeleport (proto 18/0) shows the item named in the ack
        // (teleportItemId = ack.ItemId): the one ApiRelocateReq Point will consume (beginner's teleport first).
        var item=Config.NewbieItemId>0?_world.PointItem(Character):f.GetValueOrDefault("ItemId") is int i?i:Config.PointItemId;
        if(!Config.RelocationEnabled)return CheckAck(8,item);
        if(f.GetValueOrDefault("Pos") is not Dictionary<string,object?> pos || pos.GetValueOrDefault("X") is not float x ||
           pos.GetValueOrDefault("Y") is not float y)return CheckAck(4,item);
        if(_world.HasMarchesOutside(this))return CheckAck(206,item);
        if(_world.RelocationBlock?.Invoke(Character) is int blocked)return CheckAck(blocked,item); // local-scout-v1
        if(_world.FogOpenAt is { } fogOpen && !fogOpen(Character,x,y))return CheckAck(293,item); // GsFogTileInvalid (local-scout-v1)
        if(_world.RelocationZone?.Invoke(Character,x,y) is int zone)return CheckAck(zone,item); // local-kvk-season-v1 gates
        using var db=_world.Registry.Open();
        var check=WorldCastlePlacement.Check(db,null,Config.Placement,x,y,CastleId);
        return CheckAck(check switch{WorldPlacementCheck.Free=>1,WorldPlacementCheck.OutsideMap=>314,_=>131},item);
    }
    private byte[] CheckAck(int code,int item)=>P.Frame("ApiRelocateCheckAck",new Dictionary<string,object?>
        {["Code"]=code,["ItemId"]=item,["SelfAura"]=Array.Empty<object>(),["OtherAura"]=Array.Empty<object>()});

    // Returns (denial) or (success frames: RelocateNtf + CommAck, item event to drain first).
    public (byte[]? Denial,byte[]? Success,long ItemEventId) Relocate(VersionedProtocolAdapter.GatewayFrame frame,string key)
    {
        var f=frame.Fields!;
        var type=f.GetValueOrDefault("Type") is int t?t:0;
        float? x=null,y=null;
        if(f.GetValueOrDefault("Pos") is Dictionary<string,object?> pos && pos.GetValueOrDefault("X") is float px && pos.GetValueOrDefault("Y") is float py){x=px;y=py;}
        if(type==1 && (x is null || y is null))return(Ack(1030,4),null,0);
        var outcome=_world.Relocate(this,type,x,y,key);
        if(!outcome.Success)return(Ack(1030,outcome.Code),null,0);
        var castle=outcome.Castle!;
        lock(_gate)_known[CastleId]=castle.Revision;
        var ntf=P.Frame("ApiRelocateNtf",new Dictionary<string,object?>
        {
            ["Castle"]=Castle(castle),
            ["From"]=new Dictionary<string,object?>{["X"]=(float)outcome.Plan!.FromX,["Y"]=(float)outcome.Plan.FromY},
            ["Type"]=Config.NewbieItemId>0 && outcome.Plan.ItemId==Config.NewbieItemId?4:type==1?2:1 // TeleportType NEWBIE=4, POINT=2, RAND=1
        });
        return(null,ntf.Concat(Ack(1030,1)).ToArray(),outcome.ItemEventId);
    }
    public byte[] RelocateDenial(int code)=>Ack(1030,code);

    // local-emoji-v1: ApiEmojiUseReq 932 {EmojiId, CharId} (UIObjectEmojiPopup.SendNormalEmoji, proto 27, no expectedApi).
    public const int EmojiUseApi=932;
    // Reply = own ApiMapEmojiNtf (HandleMapEmojiNtf shows it at once: Sender == own PlayerId) + CommAck(932,1).
    public sealed record EmojiUse(byte[] Reply,int Code,int EmojiId,long Target,int Others,bool InRegistry);
    public EmojiUse UseEmoji(VersionedProtocolAdapter.GatewayFrame frame)
    {
        var f=frame.Fields??new Dictionary<string,object?>();
        var emoji=f.GetValueOrDefault("EmojiId") is int e?e:0;var target=f.GetValueOrDefault("CharId") is long t?t:0;
        if(!LocalGatewayDispatcher.EmojiUsable(emoji))return new(Ack(EmojiUseApi,LocalEmojiCatalog.Invalid),LocalEmojiCatalog.Invalid,emoji,target,0,false);
        if(target<=0)return new(Ack(EmojiUseApi,4),4,emoji,target,0,false);
        var (ntf,others,inRegistry)=_world.Emoji(this,target,emoji);
        return new(ntf.Concat(Ack(EmojiUseApi,1)).ToArray(),1,emoji,target,others,inRegistry);
    }

    // Fan-out decision for one change; pure apart from the session state read.
    public static WorldViewDecision Decide(bool entered,WorldRect? view,long? knownRevision,bool own,WorldChange change,int realm=0)
    {
        if(!entered)return WorldViewDecision.None;
        if(change.Current is null)return knownRevision is null?WorldViewDecision.None:WorldViewDecision.Disappear;
        if(knownRevision is { } k && k>=change.Current.Revision)return WorldViewDecision.None;
        if(own)return WorldViewDecision.Update;
        // local-realms-v1: an object of another realm is outside every view of this session.
        if(!WorldRealms.Visible(change.Current.Realm,realm))return knownRevision is null?WorldViewDecision.None:WorldViewDecision.Disappear;
        if(view is { } v && v.Contains(change.Current.X,change.Current.Y))return WorldViewDecision.Update;
        return knownRevision is null?WorldViewDecision.None:WorldViewDecision.Disappear;
    }
    public bool Wants(WorldChange change)
    {
        lock(_gate)return Decide(_entered,_view,_known.TryGetValue(change.CharId,out var r)?r:null,Own(change),change,_realm)!=WorldViewDecision.None;
    }
    // Own castle and own marches always reach their owner, wherever the camera is.
    private bool Own(WorldChange change)=>change.CharId==CastleId || change.Current is {Kind:WorldObjectKind.March} m && m.OwnerCharacterId==Character;
    private IReadOnlyList<WorldObject> OwnMarches()=>_world.Registry.All(WorldObjectKind.March).Where(o=>o.OwnerCharacterId==Character).ToArray();
    public bool Offer(WorldChange change)
    {
        WorldViewDecision decision;
        lock(_gate)
        {
            decision=Decide(_entered,_view,_known.TryGetValue(change.CharId,out var r)?r:null,Own(change),change,_realm);
            if(decision==WorldViewDecision.Update)_known[change.CharId]=change.Current!.Revision;
            if(decision==WorldViewDecision.Disappear)_known.Remove(change.CharId);
        }
        if(decision==WorldViewDecision.None)return false;
        var bytes=decision==WorldViewDecision.Disappear?P.Frame("ApiCharDisappearNtf",new Dictionary<string,object?>
        {
            ["CharId"]=change.CharId,["Tick"]=_world.Tick,["Dead"]=false,["Immediate"]=false,
            ["Pos"]=new Dictionary<string,object?>{["X"]=(float)change.X,["Y"]=(float)change.Y}
        }):UpdateFrame(change.Current!);
        if(bytes is not null)_outbox.Writer.TryWrite(bytes);
        return bytes is not null;
    }
    private byte[]? UpdateFrame(WorldObject o)
    {
        if(o.Kind==WorldObjectKind.Castle)return P.Frame("ApiCastleUpdateNtf",new Dictionary<string,object?>{["Castle"]=Castle(o),["Tick"]=_world.Tick});
        if(Payload(o) is not { } p)return null;
        return P.Frame(p.UpdateApi,new Dictionary<string,object?>{[p.UpdateField]=p.Fields,["Tick"]=_world.Tick});
    }
    private Dictionary<string,object?> Castle(WorldObject o)
    {
        var castle=Dispatcher.WorldCastle(o.CharId,o.X,o.Y,_world.Snapshot(o),o.CharId==CastleId);
        // core-100 (client test core100-005: promoted T2 stayed 0 in the barracks window): the own castle's Troop.Units feeds
        // TrainingHandler.OnMyCastleTroopChanged (proto 9), which REMOVES every unit of TrainingHandler.UnitList that is missing
        // here. The legacy castle only listed T1 infantry, so each castle update after a claim deleted the T2+ units the 1234
        // list had just delivered. The own castle now carries the full home stock (the same sources as 1234).
        // Client test pass-d3ff (2026-10-11): with BadHurt 0 and away-only units missing, a castle update erased the hospital
        // wounded of units whose whole stock was marching (6 slingers vanished from the hospital). Same shape as the 1234 list:
        // BadHurt = wounded, units with only wounded listed with Count 0.
        if(o.CharId==CastleId && _world.HomeUnits is { } home && castle.GetValueOrDefault("Troop") is Dictionary<string,object?> troop)
        {
            var wounded=_world.HomeWounded?.Invoke(Character)??new Dictionary<int,long>();
            var stock=home(Character);
            troop["Units"]=stock.Concat(wounded.Keys.Where(id=>stock.All(u=>u.Unit!=id)).Select(id=>(Unit:id,Count:0L))).OrderBy(u=>u.Unit)
                .Select(u=>(object)new Dictionary<string,object?>
                {["UnitId"]=u.Unit,["Count"]=u.Count,["MaxCount"]=u.Count,["Hurt"]=0L,["BadHurt"]=wounded.GetValueOrDefault(u.Unit)}).ToArray();
        }
        if(_world.CastleDecorator is { } decorate && o.OwnerCharacterId is long owner)castle=decorate(owner,castle);
        // local-kingdom-titles-v1: MapCastle.Titles (TempleHandler.SetMyTitle reads the own castle's Titles[1]: king/title).
        if(LocalEndgameService.Current is {TitlesOn:true} endgame && o.OwnerCharacterId is long titled)castle=endgame.DecorateCastleTitle(titled,castle);
        // local-city-skins-v2: MapCastle.CastleSkin/Nameplate/CastleTitle/CastleEfx/TeleportEfx/MarchEfx/BattleReport of the
        // equipped skins (own and foreign castles).
        return LocalCitySkinStore.Current is { } skins && o.OwnerCharacterId is long skinOwner?skins.DecorateCastle(skinOwner,castle):castle;
    }

    // Non-castle payload contract: {"wire":"Squares|Rss|Fortresses|Scouts","fields":{MapSquare|MapRss|...}}.
    // Char.Id/Char.Pos are always taken from the register row.
    private sealed record WirePayload(string Wire,Dictionary<string,object?> Fields,string UpdateApi,string UpdateField,int CharType,string? MapCharField);
    private static WirePayload? Payload(WorldObject o)
    {
        using var doc=JsonDocument.Parse(o.PayloadJson);var root=doc.RootElement;
        if(!root.TryGetProperty("wire",out var w) || !root.TryGetProperty("fields",out var raw) || raw.ValueKind!=JsonValueKind.Object)return null;
        var fields=(Dictionary<string,object?>)WorldMapService.ProtocolValue(raw)!;
        if(fields.GetValueOrDefault("Char") is Dictionary<string,object?> ch)
        {
            ch["Id"]=o.CharId;ch["Pos"]=new Dictionary<string,object?>{["X"]=(float)o.X,["Y"]=(float)o.Y};
        }
        // local-city-skins-v2: MapSquare.MarchEfx/BattleReport of the march owner's equipped skins (own and foreign marches).
        if(w.GetString()=="Squares" && o.Kind==WorldObjectKind.March && o.OwnerCharacterId is long marchOwner && LocalCitySkinStore.Current is { } skins)
            fields=skins.DecorateSquare(marchOwner,fields);
        return w.GetString() switch
        {
            "Squares"=>new("Squares",fields,"ApiSquareUpdateNtf","Square",1,"Square"),
            "Rss"=>new("Rss",fields,"ApiRssUpdateNtf","Rss",6,"Rss"),
            "Fortresses"=>new("Fortresses",fields,"ApiFortressUpdateNtf","Fortress",4,"Fortress"),
            "Passes"=>new("Passes",fields,"ApiPassUpdateNtf","Pass",5,"Pass"), // local-kvk-v1 Lost Kingdom passes
            "Scouts"=>new("Scouts",fields,"ApiScoutUpdateNtf","Scout",8,null),
            "Carriages"=>new("Carriages",fields,"ApiCarriageUpdateNtf","Carriage",12,null), // feature/garrison local-transport-v1
            "Buildings"=>new("Buildings",fields,"ApiAllianceBuildingUpdateNtf","Building",7,"AllianceBuilding"), // local-alliance-territory-v1
            _=>null
        };
    }
    private byte[] Ack(int api,int code)=>P.Frame("ApiCommAck",new Dictionary<string,object?>{["Api"]=api,["Code"]=code});
}
