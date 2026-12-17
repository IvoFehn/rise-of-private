using System.Globalization;
using System.Text.Json;
using Npgsql;
using Rok.Persistence;

// feature/garrison, local-transport-v1 (docs/local-rules/garrison.md): alliance resource help through the trading post
// (building Market 19). Client chain (Lua, read only): login CarriageHandler 18 (4313 RssTransportStat), member list ->
// UIObjectAllUIMarket 0 (4311 CarriageTaxRate, 1050 path with SrcCharId/DstCharId), CarriageHandler 1 (1056
// DispatchCarriage -> DispatchCarriageAck{Code,Carriage}; 296 GsMarketLevelLimit = "target has no trading post"),
// CarriageHandler 2 (1055 ReceiveCarriage = recall). The carriage is a map object (WorldMapNtf/EnterWorldMapAck
// .Carriages, ApiCarriageUpdateNtf). Own rules: the sender pays the chosen amounts, the receiver gets them minus the
// trading post tax (buildingfunction_market.Tax of the sender's level, rounded up); one trip delivers at most Capacity; the
// receiver may get at most TransportLimit (rss_transport_limit_trans_limit) per UTC day; travel = distance / speed
// (speed pvp.transport.speed x (1 + Market.Speed)); the carriage returns empty the same way.
public sealed partial class LocalMarchService
{
    public const int MarketLevelLimit=296,CarriageNotFound=297,CarriageAllianceLimit=298,MarketCapacityLimit=299,RssTransportLimit=422,RssTransportDisable=423,
        SelfMarketLevelLimit=1299,ResNotEnough=110;
    public const string TransportSchemaSql="""
        CREATE TABLE IF NOT EXISTS local_carriages(
          id bigint PRIMARY KEY,character_id bigint NOT NULL REFERENCES characters(id),target_character bigint NOT NULL REFERENCES characters(id),
          state text NOT NULL CHECK(state IN ('out','back','done')),from_x double precision NOT NULL,from_y double precision NOT NULL,
          to_x double precision NOT NULL,to_y double precision NOT NULL,leg_start_ms bigint NOT NULL,leg_end_ms bigint NOT NULL,speed double precision NOT NULL,
          loads jsonb NOT NULL,payloads jsonb NOT NULL,tax double precision NOT NULL,delivered_ms bigint,recv_day bigint NOT NULL DEFAULT 0,
          rule_revision text NOT NULL,created_ms bigint NOT NULL,updated_ms bigint NOT NULL);
        CREATE INDEX IF NOT EXISTS local_carriages_due ON local_carriages(leg_end_ms) WHERE state<>'done';
        CREATE INDEX IF NOT EXISTS local_carriages_recv ON local_carriages(target_character,recv_day) WHERE delivered_ms IS NOT NULL;
        """;
    public sealed record LocalCarriage(long Id,long Character,long Target,string State,double FromX,double FromY,double ToX,double ToY,long LegStartMs,long LegEndMs,
        double Speed,Dictionary<int,long> Loads,Dictionary<int,long> PayLoads,double Tax);
    public sealed record LocalCarriageResult(int Code,LocalCarriage? Carriage=null);

    public static long Tax(long value,double rate)=>Math.Min(value,(long)Math.Ceiling(value*rate-1e-9));
    private bool TransportOn=>Pvp is {Settings.TransportEnabled:true};
    private static long Day(long ms)=>ms/86_400_000;
    private LocalMarketRow? MarketOf(NpgsqlConnection db,NpgsqlTransaction? tx,long character)=>P.MarketRow(BuildingLevel(db,tx,character,LocalPvpRules.BuildingMarket));
    // Net amount the target received today or still has on its way to it.
    private static long Received(NpgsqlConnection db,NpgsqlTransaction? tx,long target,long day)=>(long)Scalar(db,tx,"""
        SELECT coalesce(sum(v.value::bigint),0)::bigint FROM local_carriages c,jsonb_each_text(c.loads) v
        WHERE c.target_character=$1 AND c.recv_day=$2 AND (c.state='out' OR c.delivered_ms IS NOT NULL)
        """,target,day)!;

    // 4313: the client reads TransportLimit (CarriageHandler 18/0); Enable=false hides the trading post functions.
    public (bool Enable,long Limit) TransportStat()=>(TransportOn,TransportOn?P.TransportLimit:0);
    // 4311 {TargetId}: BaseRate/DynamicRate/Space/Param (CarriageHandler 15/0) and the target's received amount today (16/0).
    public (double BaseRate,long TransportNum) CarriageTaxRate(long character,long targetCastle)=>Read(db=>
    {
        if(!TransportOn)return(0d,0L);
        var tax=MarketOf(db,null,character)?.Tax??0;
        var target=WorldCharIds.KindOf(targetCastle)==WorldObjectKind.Castle?WorldCharIds.CharacterOfCastle(targetCastle):0;
        return(tax,target>0?Received(db,null,target,Day(NowMs)):0L);
    });

    // 1056 {PlayerId (target castle/player id), Res[{Type,Value}]}.
    public LocalCarriageResult DispatchCarriage(long account,long character,IReadOnlyDictionary<string,object?> f)
    {
        if(!TransportOn)return Refuse(RssTransportDisable,"transport off");
        if(f.GetValueOrDefault("PlayerId") is not long player || WorldCharIds.KindOf(player)!=WorldObjectKind.Castle)return Refuse(BadParam,"PlayerId "+f.GetValueOrDefault("PlayerId"));
        var target=WorldCharIds.CharacterOfCastle(player);
        var gross=new Dictionary<int,long>();
        if(f.GetValueOrDefault("Res") is not List<object?> list)return Refuse(BadParam,"Res "+f.GetValueOrDefault("Res")?.GetType().Name);
        foreach(var item in list)
        {
            if(item is not Dictionary<string,object?> r || r.GetValueOrDefault("Type") is not int type || type is <1 or >4 || r.GetValueOrDefault("Value") is not long value || value<0)return Refuse(BadParam,"Res item "+string.Join(";",(item as Dictionary<string,object?>)?.Select(p=>p.Key+"="+p.Value+":"+p.Value?.GetType().Name)??[]));
            if(value==0)continue;
            if(!gross.TryAdd(type,value))return Refuse(BadParam,"duplicate type");
        }
        if(gross.Count==0)return Refuse(BadParam,"empty");
        if(target==character)return Refuse(BadParam,"self");
        World.EnsureCastle(character);
        return Run(db=>
        {
            using var tx=db.BeginTransaction();var now=NowMs;
            PvpGate(db,tx);Lock(db,tx,account,character);
            try
            {
                if(Scalar(db,tx,"SELECT id FROM characters WHERE id=$1",target) is not long)throw new LocalMarchDeniedException(TargetNoFound);
                if(AllianceIdOf(db,tx,character)<=0 || !SameAlliance(db,tx,character,target))throw new LocalMarchDeniedException(CarriageAllianceLimit);
                var market=MarketOf(db,tx,character)??throw new LocalMarchDeniedException(SelfMarketLevelLimit);
                if(P.Settings.TransportRequireTargetMarket && MarketOf(db,tx,target) is null)throw new LocalMarchDeniedException(MarketLevelLimit);
                // Clienttest ct-garrison-011 (UIObjectAllUIMarket 5): 15.385 food shows tax -5.385 and load 10.000/10.000, so the tax is rounded up
                // and the trip capacity limits the delivered (net) amount, not the paid one.
                var net=gross.ToDictionary(p=>p.Key,p=>p.Value-Tax(p.Value,market.Tax));
                if(net.Values.Sum()>market.Capacity)throw new LocalMarchDeniedException(MarketCapacityLimit);
                if(Received(db,tx,target,Day(now))+net.Values.Sum()>P.TransportLimit)throw new LocalMarchDeniedException(RssTransportLimit);
                foreach(var (type,value) in gross)
                    if(Exec(db,tx,"UPDATE resources SET amount=amount-$3 WHERE character_id=$1 AND kind=$2 AND amount>=$3",character,LocalMarchRules.ResourceKind(type),value)!=1)
                        throw new LocalMarchDeniedException(ResNotEnough);
                var home=WorldObjectRegistry.Get(db,tx,WorldCharIds.Castle(character))!;
                var dest=WorldObjectRegistry.Get(db,tx,player)??throw new LocalMarchDeniedException(TargetNoFound);
                var speed=P.Settings.TransportSpeed*(1+Math.Max(0,market.Speed));
                var travel=LocalMarchRules.TravelMs(WorldCastlePlacement.Distance(home.X,home.Y,dest.X,dest.Y),speed);
                var id=WorldCharIds.Sequenced(WorldObjectKind.March,(long)Scalar(db,tx,"SELECT nextval('world_object_march_seq')")!);
                var c=new LocalCarriage(id,character,target,"out",home.X,home.Y,dest.X,dest.Y,now,checked(now+travel),speed,net,gross,market.Tax);
                Exec(db,tx,"""
                    INSERT INTO local_carriages(id,character_id,target_character,state,from_x,from_y,to_x,to_y,leg_start_ms,leg_end_ms,speed,loads,payloads,tax,recv_day,rule_revision,created_ms,updated_ms)
                    VALUES($1,$2,$3,'out',$4,$5,$6,$7,$8,$9,$10,$11::jsonb,$12::jsonb,$13,$14,$15,$8,$8)
                    """,id,character,target,home.X,home.Y,dest.X,dest.Y,now,c.LegEndMs,speed,Json(net),Json(gross),market.Tax,Day(now),P.Revision);
                WorldObjectRegistry.Create(db,tx,WorldObjectKind.March,character,home.X,home.Y,1f,CarriagePayload(db,tx,c),id);
                RawEvent(db,tx,character,id,"carriage-out",now);
                Audit(db,tx,character,"local_transport_dispatch",$"carriage:{id},target:{target},gross:{Json(gross)},net:{Json(net)},tax:{market.Tax.ToString(CultureInfo.InvariantCulture)}",now);
                tx.Commit();
                return new LocalCarriageResult(Ok,c);
            }
            catch(LocalMarchDeniedException denied)
            {
                tx.Rollback();
                _logger?.LogInformation("Carriage dispatch denied: code {Code}, target {Target}, res {Res}",denied.Code,target,Json(gross));
                return new LocalCarriageResult(denied.Code);
            }
        });
    }

    private LocalCarriageResult Refuse(int code,string why)
    {
        _logger?.LogInformation("Carriage dispatch denied: code {Code} ({Why})",code,why);
        return new(code);
    }

    // 1055 {CarriageId}: an outbound carriage turns back with its load (refunded at home); a returning one is unaffected.
    public int RecallCarriage(long account,long character,long id)=>Run(db=>
    {
        using var tx=db.BeginTransaction();var now=NowMs;
        PvpGate(db,tx);Lock(db,tx,account,character);
        var c=Carriages(db,tx,"id=$1 AND character_id=$2 FOR UPDATE",id,character).SingleOrDefault();
        if(c is null || c.State=="done"){tx.Rollback();return CarriageNotFound;}
        if(c.State=="back"){tx.Rollback();return Ok;}
        var (x,y)=CarriageAt(c,now);
        var back=c with{State="back",FromX=x,FromY=y,ToX=c.FromX,ToY=c.FromY,LegStartMs=now,
            LegEndMs=checked(now+LocalMarchRules.TravelMs(WorldCastlePlacement.Distance(x,y,c.FromX,c.FromY),c.Speed))};
        SaveCarriage(db,tx,back,now);
        Audit(db,tx,character,"local_transport_recall",$"carriage:{c.Id}",now);
        tx.Commit();return Ok;
    });

    public int AdvanceCarriages()
    {
        if(Pvp is null)return 0;
        var now=NowMs;
        if(Read(db=>Scalar(db,null,"SELECT to_regclass('local_carriages') IS NOT NULL")) is not true)return 0;
        var due=Read(db=>Carriages(db,null,"state<>'done' AND leg_end_ms<=$1 ORDER BY id LIMIT 100",now)).Select(c=>c.Id).ToArray();
        var n=0;
        foreach(var id in due)
            n+=Run(db=>
            {
                using var tx=db.BeginTransaction();
                PvpGate(db,tx);
                var c=Carriages(db,tx,"id=$1 AND state<>'done' FOR UPDATE",id).SingleOrDefault();
                if(c is null || c.LegEndMs>NowMs){tx.Rollback();return 0;}
                if(c.State=="out")
                {
                    // Arrival: the receiver gets the net load; the carriage returns empty the same way.
                    // Own rule: a receiver that left the alliance meanwhile gets nothing; the load goes back to the sender.
                    if(SameAlliance(db,tx,c.Character,c.Target))
                    {
                        foreach(var (type,value) in c.Loads)
                            if(value>0)Exec(db,tx,"UPDATE resources SET amount=amount+$3 WHERE character_id=$1 AND kind=$2",c.Target,LocalMarchRules.ResourceKind(type),value);
                        Exec(db,tx,"UPDATE local_carriages SET delivered_ms=$2 WHERE id=$1",c.Id,c.LegEndMs);
                        RawEvent(db,tx,c.Target,c.Id,"carriage-in",NowMs);
                        Audit(db,tx,c.Target,"local_transport_receive",$"carriage:{c.Id},from:{c.Character},net:{Json(c.Loads)}",NowMs);
                        // fix/garrison-3: the credited amounts in the server log (clienttest check of the receiver's balance).
                        _logger?.LogInformation("Carriage delivered: {Amounts} to char {Target} (carriage {Id} from char {From}, paid {Paid}, tax {Tax})",
                            string.Join(", ",c.Loads.OrderBy(p=>p.Key).Select(p=>"+"+p.Value.ToString(CultureInfo.InvariantCulture)+" "+LocalMarchRules.ResourceKind(p.Key))),
                            c.Target,c.Id,c.Character,string.Join(", ",c.PayLoads.OrderBy(p=>p.Key).Select(p=>p.Value.ToString(CultureInfo.InvariantCulture)+" "+LocalMarchRules.ResourceKind(p.Key))),
                            c.Tax.ToString(CultureInfo.InvariantCulture));
                    }
                    else _logger?.LogInformation("Carriage not delivered: char {Target} left the alliance, carriage {Id} returns the load to char {From}",c.Target,c.Id,c.Character);
                    var back=c with{State="back",FromX=c.ToX,FromY=c.ToY,ToX=c.FromX,ToY=c.FromY,LegStartMs=c.LegEndMs,
                        LegEndMs=checked(c.LegEndMs+(c.LegEndMs-c.LegStartMs))};
                    SaveCarriage(db,tx,back,NowMs);
                }
                else
                {
                    Exec(db,tx,"UPDATE local_carriages SET state='done',updated_ms=$2 WHERE id=$1",c.Id,NowMs);
                    var refund=Scalar(db,tx,"SELECT delivered_ms IS NULL FROM local_carriages WHERE id=$1",c.Id) is true;
                    if(refund)foreach(var (type,value) in c.PayLoads)
                        Exec(db,tx,"UPDATE resources SET amount=amount+$3 WHERE character_id=$1 AND kind=$2",c.Character,LocalMarchRules.ResourceKind(type),value);
                    if(WorldObjectRegistry.Get(db,tx,c.Id) is not null)WorldObjectRegistry.Remove(db,tx,c.Id);
                    RawEvent(db,tx,c.Character,c.Id,"carriage-home",NowMs);
                }
                tx.Commit();return 1;
            });
        return n;
    }
    // A returning carriage that did not deliver (recall, receiver left) keeps delivered_ms NULL: its paid load is refunded at home.
    private void SaveCarriage(NpgsqlConnection db,NpgsqlTransaction tx,LocalCarriage c,long now)
    {
        Exec(db,tx,"UPDATE local_carriages SET state=$2,from_x=$3,from_y=$4,to_x=$5,to_y=$6,leg_start_ms=$7,leg_end_ms=$8,updated_ms=$9 WHERE id=$1",
            c.Id,c.State,c.FromX,c.FromY,c.ToX,c.ToY,c.LegStartMs,c.LegEndMs,now);
        if(WorldObjectRegistry.Get(db,tx,c.Id) is { } o)
        {
            if(o.X!=c.FromX || o.Y!=c.FromY)WorldObjectRegistry.Move(db,tx,c.Id,c.FromX,c.FromY);
            WorldObjectRegistry.UpdatePayload(db,tx,c.Id,CarriagePayload(db,tx,c));
        }
        RawEvent(db,tx,c.Character,c.Id,"carriage-"+c.State,now);
    }
    private static (double X,double Y) CarriageAt(LocalCarriage c,long at)
    {
        if(c.LegEndMs<=c.LegStartMs || at>=c.LegEndMs)return(c.ToX,c.ToY);
        var t=Math.Max(0,(double)(at-c.LegStartMs)/(c.LegEndMs-c.LegStartMs));
        return(c.FromX+(c.ToX-c.FromX)*t,c.FromY+(c.ToY-c.FromY)*t);
    }
    private static List<LocalCarriage> Carriages(NpgsqlConnection db,NpgsqlTransaction? tx,string where,params object[] args)
    {
        using var c=Cmd(db,tx,"SELECT id,character_id,target_character,state,from_x,from_y,to_x,to_y,leg_start_ms,leg_end_ms,speed,loads::text,payloads::text,tax FROM local_carriages WHERE "+where,args);
        using var r=c.ExecuteReader();var list=new List<LocalCarriage>();
        while(r.Read())list.Add(new(r.GetInt64(0),r.GetInt64(1),r.GetInt64(2),r.GetString(3),r.GetDouble(4),r.GetDouble(5),r.GetDouble(6),r.GetDouble(7),
            r.GetInt64(8),r.GetInt64(9),r.GetDouble(10),Units(r.GetString(11)),Units(r.GetString(12)),r.GetDouble(13)));
        return list;
    }
    public LocalCarriage? Carriage(long id)=>Read(db=>Scalar(db,null,"SELECT to_regclass('local_carriages') IS NOT NULL") is true?Carriages(db,null,"id=$1",id).SingleOrDefault():null);
    public Dictionary<string,object?> CarriageMap(LocalCarriage c)=>Read(db=>CarriageMap(db,null,c));
    // MapCarriage: Char (Type 12 Carriage), PlayerId, Loads (net), PayLoads (paid), TargetId (destination city; the own city
    // while returning -> CarriageHandler 8 "retreat" icon), Name, TargetName, Sent, Move, Typ.
    private Dictionary<string,object?> CarriageMap(NpgsqlConnection db,NpgsqlTransaction? tx,LocalCarriage c)
    {
        var back=c.State!="out";
        var (dx,dy)=(c.ToX-c.FromX,c.ToY-c.FromY);var len=Math.Sqrt(dx*dx+dy*dy);
        var playerId=WorldCharIds.Castle(c.Character);
        var dest=back?playerId:WorldCharIds.Castle(c.Target);
        string Name(long ch)=>Scalar(db,tx,"SELECT name FROM characters WHERE id=$1",ch) as string??"";
        object[] Res(Dictionary<int,long> d)=>d.OrderBy(p=>p.Key).Select(p=>(object)new Dictionary<string,object?>{["Type"]=p.Key,["Value"]=back?0L:p.Value}).ToArray();
        var start=Pos(c.FromX,c.FromY);var end=Pos(c.ToX,c.ToY);
        var map=new Dictionary<string,object?>
        {
            ["Char"]=new Dictionary<string,object?>{["Id"]=c.Id,["Type"]=12,["Pos"]=start,["Radius"]=1f,["Dir"]=len>0.001?Pos(dx/len,dy/len):Pos(1,0),
                ["AllianceId"]=AllianceIdOf(db,tx,c.Character)},
            ["PlayerId"]=playerId,["Loads"]=Res(c.Loads),["PayLoads"]=Res(c.PayLoads),["TargetId"]=dest,["Name"]=Name(c.Character),["TargetName"]=Name(c.Target),
            ["Sent"]=back,["Typ"]=0,["IsGiftPack"]=false,
            ["Move"]=new Dictionary<string,object?>
            {
                ["MoveId"]=checked((c.Id-WorldCharIds.MarchBase)*1000+(back?2:1)),["Pos"]=start,["Path"]=new object[]{start,end},["Speed"]=(float)c.Speed,
                ["PosTs"]=c.LegStartMs,["PathIdx"]=0,["StartTs"]=c.LegStartMs,
                ["Target"]=new Dictionary<string,object?>{["CharId"]=dest,["PlayerId"]=dest,["AllianceId"]=0L}
            }
        };
        return map;
    }
    private string CarriagePayload(NpgsqlConnection db,NpgsqlTransaction tx,LocalCarriage c)=>
        JsonSerializer.Serialize(new Dictionary<string,object?>{["wire"]="Carriages",["fields"]=CarriageMap(db,tx,c)});
}
