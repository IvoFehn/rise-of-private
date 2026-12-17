using Rok.Persistence;

// Gateway side of local-marches-v1: 1012 dispatch, 1007 redirect, 1009 stop,
// 1014 recall, 1010/1050 path preview, 1175 reachability, 920 troop list, 1137 capacity, 1176 search.
// Map objects reach every viewer through the world register fan-out; the owner
// additionally receives TroopIndex (1005), castle troops (1234) and resources.
public sealed class LocalMarchWire(LocalMarchService service)
{
    private VersionedProtocolAdapter P=>service.Protocol;
    public LocalMarchService Service=>service;
    public static bool Handles(int api)=>api is 1012 or 1007 or 1009 or 1014 or 1010 or 1050 or 1175 or 920 or 1137 or 1176 or 1017;
    // Own rule local-reach-v1 (docs/local-rules/forts.md): the open map has no terrain, passes or obstacles yet,
    // so every point inside the map is reachable from every other one on a straight line (same as 1010/1050).
    public static bool Reachable((double X,double Y)? src,(double X,double Y)? dst)=>
        src is { } s && dst is { } d && WorldGrid.Inside(s.X,s.Y) && WorldGrid.Inside(d.X,d.Y);
    // fix/garrison-2/-3: the trading post path request (CarriageHandler 4) names both cities by SrcCharId/DstCharId
    // (WorldMapHandler.SplitCharId of the member ids). Accepted: a map object id, or a character id (its city).
    public static (double X,double Y)? ObjectPosition(WorldObjectRegistry registry,object? id)
    {
        if(id is not long cid || cid<=0)return null;
        if(cid<WorldCharIds.PlayerBase)return registry.Get(WorldCharIds.Castle(cid)) is { } c?(c.X,c.Y):null;
        return registry.Get(cid) is { } o?(o.X,o.Y):null;
    }
    public static string PathSummary(IReadOnlyDictionary<string,object?>? f)
    {
        static string P(object? v)=>v is Dictionary<string,object?> p?$"({p.GetValueOrDefault("X")},{p.GetValueOrDefault("Y")})":"-";
        return f is null?"-":$"SrcCharId={f.GetValueOrDefault("SrcCharId")} DstCharId={f.GetValueOrDefault("DstCharId")} Src={P(f.GetValueOrDefault("Src"))} Dst={P(f.GetValueOrDefault("Dst"))} IsScout={f.GetValueOrDefault("IsScout")}";
    }
    // Decoded 1012/1007/1014 fields for the refusal log: heroes, units, target, destination and flags (no personal data).
    public static string RequestSummary(IReadOnlyDictionary<string,object?>? f)
    {
        if(f is null)return "fields=-";
        static string Items(object? v,Func<Dictionary<string,object?>,string> one)=>v is System.Collections.IEnumerable e && v is not string
            ?"["+string.Join(",",e.Cast<object?>().Select(x=>x is Dictionary<string,object?> d?one(d):"?"))+"]":"-";
        var heroes=Items(f.GetValueOrDefault("Heros"),h=>$"{h.GetValueOrDefault("HeroId")}/L{h.GetValueOrDefault("Label")}");
        var units=Items(f.GetValueOrDefault("Units"),u=>$"{u.GetValueOrDefault("UnitId")}x{u.GetValueOrDefault("Count")}");
        var dst=f.GetValueOrDefault("Dst") is Dictionary<string,object?> p?$"({p.GetValueOrDefault("X")},{p.GetValueOrDefault("Y")})":"-";
        var rest=string.Join(" ",f.Where(p=>p.Key is not ("Heros" or "Units" or "Dst")).OrderBy(p=>p.Key,StringComparer.Ordinal)
            .Select(p=>p.Key+"="+(p.Value is System.Collections.IEnumerable and not string?"[..]":Convert.ToString(p.Value,System.Globalization.CultureInfo.InvariantCulture))));
        return $"heroes={heroes} units={units} dst={dst} {rest}";
    }
    public sealed record Reply(byte[]? Bytes,bool StockChanged=false,bool PassToLegacy=false);
    private byte[] Ack(int api,int code)=>P.Frame("ApiCommAck",new Dictionary<string,object?>{["Api"]=api,["Code"]=code});
    private static (double X,double Y)? Point(object? value)=>value is Dictionary<string,object?> p && p.GetValueOrDefault("X") is float x &&
        p.GetValueOrDefault("Y") is float y && float.IsFinite(x) && float.IsFinite(y)?(x,y):null;

    public Reply Handle(VersionedProtocolAdapter.GatewayFrame frame,long account,long character,int legacyTargetId)
    {
        var now=service.NowMs;
        // 920 carries no payload; the legacy dispatcher adds its own (possibly empty) index and the CommAck.
        if(frame.ApiId==920)return new(IndexFrame(service.Active(character),now),PassToLegacy:true);
        var f=frame.Fields;
        if(f is null || !frame.PayloadFullyKnown || frame.PayloadHasDuplicateScalars)return new(Failure(frame,LocalMarchService.BadParam));
        switch(frame.ApiId)
        {
            case 1012:
            {
                // The historical single-player prototype keeps its own path for its food node.
                if(f.GetValueOrDefault("TargetId") is long legacy && legacy==legacyTargetId)
                    return service.LegacyMarchAllowed(account,character,out var code)?new(null,PassToLegacy:true):new(Failure(frame,code));
                // local-combat-v1: an offensive march is admitted only against a barbarian.
                var npcTarget=service.Combat is not null && f.GetValueOrDefault("TargetId") is long npc && WorldCharIds.KindOf(npc)==WorldObjectKind.Npc;
                // local-pvp-v1: also against foreign cities, marches and occupied fields.
                var pvpTarget=service.Pvp is not null && f.GetValueOrDefault("TargetId") is long pt && (WorldCharIds.KindOf(pt) is WorldObjectKind.Castle or WorldObjectKind.March ||
                    WorldCharIds.KindOf(pt)==WorldObjectKind.Resource && service.Node(pt)?.OccupiedBy is not null);
                if(f.GetValueOrDefault("Offensive") is true && !npcTarget && !pvpTarget)return new(Failure(frame,LocalMarchService.CannotMoveToTarget));
                // local-kvk-combat-v1: a direct attack on a KvK stronghold is a one-member rally that launches at once.
                var strongholdAttack=f.GetValueOrDefault("Offensive") is true && f.GetValueOrDefault("TargetId") is long st && service.IsStrongholdTarget(st);
                var result=strongholdAttack?service.AttackStronghold(account,character,f):service.Dispatch(account,character,f);
                if(!result.Success)return new(Failure(frame,result.Code));
                var m=result.March!;
                service.RememberTag(m.Id,f); // fix/garrison-4: MapTroop.Tag keeps the client's march slot
                return new(P.Frame("ApiDispatchTroopAck",new Dictionary<string,object?>{["Code"]=LocalMarchService.Ok,["Square"]=service.Square(m,now),
                    ["Dst"]=LocalMarchService.Pos(result.Dst!.Value.X,result.Dst.Value.Y)}).Concat(IndexFrame(new[]{m},now)).ToArray(),StockChanged:true);
            }
            case 1007:
            {
                if(f.GetValueOrDefault("TroopId") is not long troop)return new(Failure(frame,LocalMarchService.BadParam));
                if(service.Get(troop) is not {Active:true} known || known.Character!=character)return new(Failure(frame,LocalMarchService.BadTroopId));
                var result=service.Redirect(account,character,troop,f.GetValueOrDefault("TargetId") is long t?t:0,Point(f.GetValueOrDefault("Dst")));
                if(!result.Success)return new(Failure(frame,result.Code));
                var m=result.March!;var src=m.State=="gathering"?(m.ToX,m.ToY):(m.FromX,m.FromY);
                return new(P.Frame("ApiMoveAck",new Dictionary<string,object?>{["Dst"]=LocalMarchService.Pos(m.ToX,m.ToY),
                    ["Troops"]=new object[]{new Dictionary<string,object?>{["TroopId"]=m.Id,["SameTagert"]=false,["Src"]=LocalMarchService.Pos(src.Item1,src.Item2),["IsStraight"]=true}}})
                    .Concat(IndexFrame(new[]{m},now)).ToArray());
            }
            case 1009:
            {
                if(f.GetValueOrDefault("TroopId") is not long troop)return new(Ack(1009,LocalMarchService.BadParam));
                if(service.Get(troop) is not {Active:true} known || known.Character!=character)return new(Ack(1009,LocalMarchService.BadTroopId));
                var result=service.Stop(account,character,troop);
                if(!result.Success)return new(Ack(1009,result.Code));
                var m=result.March!;
                return new(P.Frame("ApiMoveStopNtf",new Dictionary<string,object?>{["CharId"]=m.Id,["Pos"]=LocalMarchService.Pos(m.ToX,m.ToY),["Tick"]=service.World.Tick})
                    .Concat(IndexFrame(new[]{m},now)).Concat(Ack(1009,LocalMarchService.Ok)).ToArray());
            }
            case 1014:
            {
                if(f.GetValueOrDefault("TroopId") is not long troop)return new(Ack(1014,LocalMarchService.BadParam));
                if(service.Get(troop) is not {Active:true} known || known.Character!=character)return new(Ack(1014,LocalMarchService.BadTroopId));
                var result=service.Recall(account,character,troop);
                if(!result.Success)return new(Ack(1014,result.Code));
                return new(IndexFrame(new[]{result.March!},now).Concat(Ack(1014,LocalMarchService.Ok)).ToArray());
            }
            case 1017:
                return new(Ack(1017,LocalMarchService.Forbidden)); // Multi-move is not part of local-marches-v1.
            case 1010:
            case 1050:
            {
                if(f.GetValueOrDefault("IsScout") is true)return new(null,PassToLegacy:true);
                var src=Point(f.GetValueOrDefault("Src"));var dst=Point(f.GetValueOrDefault("Dst"));
                // fix/garrison-2: SrcCharId/DstCharId (trading post path) name map objects; their positions win.
                (double X,double Y)? At(object? id)=>ObjectPosition(service.World.Registry,id);
                if(frame.ApiId==1050){src=At(f.GetValueOrDefault("SrcCharId"))??src;dst=At(f.GetValueOrDefault("DstCharId"))??dst;}
                // Own rule: straight line inside the map (no terrain, passes or obstacles yet).
                var ok=Reachable(src,dst);
                var path=ok?new object[]{LocalMarchService.Pos(src!.Value.X,src.Value.Y),LocalMarchService.Pos(dst!.Value.X,dst.Value.Y)}:Array.Empty<object>();
                if(frame.ApiId==1050)return new(P.Frame("ApiCharMovePathAck",new Dictionary<string,object?>{["Path"]=path}));
                return new(ok?P.Frame("ApiMovePathAck",new Dictionary<string,object?>{["Path"]=path}):Ack(1010,LocalMarchService.Forbidden));
            }
            case 1175:
                // ApiCheckReachReq {Src,Dst} has no own ack. UIObjectMapUISelectTroops proto 51 sends it before the rally
                // troop window and its callback 51/2 reads only CommAck.Code: OK opens MapUISelectTroops (isCreateRally),
                // anything else shows LC_ERROR_NETWORK_ERROR_<Code>. Unreachable = 237 GsCannotMoveToTarget.
                return new(Ack(1175,Reachable(Point(f.GetValueOrDefault("Src")),Point(f.GetValueOrDefault("Dst")))?LocalMarchService.Ok:LocalMarchService.CannotMoveToTarget));
            case 1137:
            {
                var (capacity,used)=service.Capacity(character,f.GetValueOrDefault("CharId") is long c?c:0);
                return new(P.Frame("ApiGetCharTroopCapacityAck",new Dictionary<string,object?>{["Id"]=f.GetValueOrDefault("CharId") is long id?id:0L,
                    ["Capacity"]=capacity,["UsedCount"]=used}));
            }
            case 1176:
            {
                if(f.GetValueOrDefault("ResType") is not int type || f.GetValueOrDefault("Level") is not int level)return new(Ack(1176,LocalMarchService.BadParam));
                var nodes=service.Search(character,type,level);
                return new(P.Frame("ApiSearchRssAck",new Dictionary<string,object?>{["List"]=nodes.Select(n=>(object)new Dictionary<string,object?>
                {
                    ["Pos"]=LocalMarchService.Pos(n.X,n.Y),["CharId"]=n.Id,
                    ["Rss"]=new Dictionary<string,object?>{["Remain"]=n.Remain,["Max"]=n.Max}
                }).ToArray()}));
            }
        }
        return new(null,PassToLegacy:true);
    }

    // The original callbacks of 1012 (WorldMgr.lua 3381) and 1007 read Dst before
    // Code; a bare CommAck would resolve them with a nil Dst and crash the client.
    // So failures answer with the typed ack: DispatchTroopAck{Code,Dst} / MoveAck{Dst,Troops=[]}.
    public byte[] Failure(VersionedProtocolAdapter.GatewayFrame frame,int code)
    {
        var f=frame.Fields;
        // fix/pvpshield: every refusal is logged with its code and the decoded request fields (clienttest pvpshield-001).
        service.Logger?.LogInformation("March refused: API {ApiId} code {Code} ({Reason}) {Fields}",frame.ApiId,code,LocalMarchService.CodeName(code),RequestSummary(f));
        var dst=Point(f?.GetValueOrDefault("Dst"));
        if(f?.GetValueOrDefault("TargetId") is long target && target>0 && service.World.Registry.Get(target) is { } o)dst=(o.X,o.Y);
        var pos=LocalMarchService.Pos(dst?.X??0,dst?.Y??0);
        return frame.ApiId switch
        {
            1012=>P.Frame("ApiDispatchTroopAck",new Dictionary<string,object?>{["Code"]=code,["Dst"]=pos}),
            1007=>P.Frame("ApiMoveAck",new Dictionary<string,object?>{["Dst"]=pos,["Troops"]=Array.Empty<object>()}),
            _=>Ack(frame.ApiId,code)
        };
    }
    public byte[] IndexFrame(IEnumerable<LocalMarch> marches,long now)
    {
        var list=marches.Select(m=>(object)service.Index(m,now)).ToArray();
        return list.Length==0?[]:P.Frame("ApiPlayerTroopIndexNtf",new Dictionary<string,object?>{["List"]=list});
    }
    // Pushed changes since the connection cursor: index updates (and deletes) of
    // the changed marches; StockChanged when troops left or came home.
    public (byte[]? Bytes,long Cursor,bool StockChanged,IReadOnlySet<int> HeroIds) Changes(long character,long cursor)
    {
        var events=service.EventsAfter(character,cursor);
        if(events.Count==0)return(null,cursor,false,new HashSet<int>());
        var now=service.NowMs;
        // local-pvp-v1: events may name other players' marches (rally, garrison); the index only lists own marches.
        var marches=events.Where(e=>e.MarchId>0).Select(e=>e.MarchId).Distinct().Select(id=>service.Get(id)).OfType<LocalMarch>().Where(m=>m.Character==character).ToArray();
        // local-combat-v1: PVEInfo, kill reward and commander updates; wounded/rewards resync troops and resources.
        var bytes=IndexFrame(marches,now).Concat(service.CombatOwnerFrames(character,events)).Concat(service.PvpOwnerFrames(character,events)).Concat(service.FortOwnerFrames(character,events)).ToArray();
        return(bytes,events[^1].Id,events.Any(e=>e.Kind is "dispatch" or "home" or "carriage-in" or "carriage-home" ||e.Kind.StartsWith("battle-end:",StringComparison.Ordinal) ||
            e.Kind.StartsWith("reward:",StringComparison.Ordinal) || e.Kind.StartsWith("pvp-start:",StringComparison.Ordinal) || e.Kind.StartsWith("pvp-end:",StringComparison.Ordinal) ||
            e.Kind.StartsWith("fort-reward:",StringComparison.Ordinal)),service.HeroStateIds(character,events));
    }
    // Absolute balances of all five resources (gathering credits).
    public byte[] Resources(long character)
    {
        var values=service.Balances(character);
        return P.Frame("ApiResourceNtf",new Dictionary<string,object?>{["Res"]=values.Select(v=>(object)new Dictionary<string,object?>{["Type"]=v.Type,["Value"]=v.Value}).ToArray()});
    }
}
