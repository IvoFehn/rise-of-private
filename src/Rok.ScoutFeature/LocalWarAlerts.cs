using System.Globalization;
using System.Text.Json;
using Npgsql;
using Rok.Persistence;

// local-pvp-v2 war alerts (feature/pvp-details, docs/local-rules/pvp.md "Kriegswarnungen").
// Client contracts (Lua bytecode, read only):
//  - AlertHandler.HandleAlertNtf (proto 8) -> MerageAlert (27): incremental; per Info AbortAlert / UpdateAlert / AddAlert,
//    builder 20 reads Trigger (BuildCharId), Type (AlertType 1 attack, 3 scout, 4 rally), TargetType, ArriveTime (ms, compared
//    with GameTimer.ServerTime = ms in UIObjectAllUIAlertPage 211), Troops (MapTroop: SUnits/Heros/PlayerName/HeroLevel),
//    AlertPos, AttackerAllaince, TriggerName, SelfName, NotInSight, ArmyOwnerId, SelfCharId. ApiAlertDismissNtf (28) {Trigger[]}
//    deletes. ApiAlertReq 8020 (UIObjectAllUIAlertPage 16/17, alert page opened) waits for ApiCommAck.
//  - RallyHandler 11/0 (ApiAllianceAlertAck.List), 23 (ApiAllianceAlertNtf = one AllianceAlertInfo), 24
//    (ApiAllianceAlertDismissNtf {Trigger[]} compared with BuildCharId(AtkerId)); builder 63 reads AtkerId, AtkerName, AtkerPos,
//    AtkerAbbr, AtkerSquare (MapSquare, PlayerId != 0) or AtkerScout, DeferId, DeferCharType, DeferPos, TroopLimit, Troops,
//    Marchs, IsFighting; entries whose AtkerSquare is a rally square are skipped (rallies show in BeRallyList).
// Own rules: an alert exists while an attack march (no rally) or a scout is on its way to a city, or a rally against a city is
// preparing or marching. The defender gets AlertNtf/AlertDismissNtf; every member of the defender's alliance (defender included)
// gets AllianceAlertNtf/AllianceAlertDismissNtf for attacks and scouts. Alerts end on arrival, recall, cancel or relocation.
// The state is recomputed from the marches (polling, own table local_war_alerts) so no other march rule had to change.
public sealed record LocalWarAlert(long Trigger,long Defender,int Type,long ArriveMs,long Attacker,long Alliance);

public sealed partial class LocalMarchService
{
    public const int AlertAttack=1,AlertScout=3,AlertRally=4;
    public const string WarAlertSchemaSql="""
        CREATE TABLE IF NOT EXISTS local_war_alerts(
          trigger_id bigint NOT NULL,defender bigint NOT NULL REFERENCES characters(id),type integer NOT NULL CHECK(type IN (1,3,4)),
          arrive_ms bigint NOT NULL,attacker bigint NOT NULL DEFAULT 0,alliance_id bigint NOT NULL DEFAULT 0,
          created_ms bigint NOT NULL,updated_ms bigint NOT NULL,dismissed_ms bigint,PRIMARY KEY(trigger_id,defender));
        CREATE INDEX IF NOT EXISTS local_war_alerts_open ON local_war_alerts(defender) WHERE dismissed_ms IS NULL;
        """;
    private bool AlertsOn=>Pvp?.Details is {AlertsEnabled:true};

    // Threats as they are now (attack marches, rallies, chasing scouts against cities).
    private List<LocalWarAlert> CurrentThreats(NpgsqlConnection db,NpgsqlTransaction? tx,long now)
    {
        var d=P.Details!;var list=new List<LocalWarAlert>();
        foreach(var b in PvpBattles(db,tx,"kind='castle' AND state='marching' AND coalesce(rally_id,0)=0 AND defender_character>0 ORDER BY id"))
            if(Marches(db,tx,"m.id=$1",b.AttackerMarch).SingleOrDefault() is {State:"moving"} m)
                list.Add(new(m.Id,b.DefenderCharacter,AlertAttack,m.LegEndMs,m.Character,AllianceIdOf(db,tx,b.DefenderCharacter)));
        if(d.AlertRallies)
            foreach(var r in Rallies(db,tx,"target_kind='castle' AND target_character>0 AND state IN ('preparing','marching') ORDER BY id"))
            {
                if(Marches(db,tx,"m.id=$1",r.CaptainMarch).SingleOrDefault() is not {Active:true} captain)continue;
                long arrive;
                if(r.State=="marching" && captain.State=="moving")arrive=captain.LegEndMs;
                else
                {
                    var members=Marches(db,tx,"m.rally_id=$1 AND m.state<>'done'",r.Id);
                    var speed=members.Count==0?captain.Speed:members.Min(x=>x.Speed);
                    arrive=checked(Math.Max(r.PrepareEndMs,now)+LocalMarchRules.TravelMs(WorldCastlePlacement.Distance(captain.HomeX,captain.HomeY,r.TargetX,r.TargetY),speed));
                }
                list.Add(new(captain.Id,r.TargetCharacter,AlertRally,arrive,captain.Character,AllianceIdOf(db,tx,r.TargetCharacter)));
            }
        if(d.AlertScouts && Scalar(db,tx,"SELECT to_regclass('local_scouts') IS NOT NULL") is true &&
           Scalar(db,tx,"SELECT EXISTS(SELECT 1 FROM information_schema.columns WHERE table_name='local_scouts' AND column_name='target_id')") is true)
        {
            var scouts=new List<(long Character,int Idx,long Target,long Arrive)>();
            using(var c=Cmd(db,tx,"SELECT character_id,idx,target_id,leg_end_ms FROM local_scouts WHERE phase='chase' AND target_id>0 ORDER BY character_id,idx"))
            using(var r=c.ExecuteReader())while(r.Read())scouts.Add((r.GetInt64(0),r.GetInt32(1),r.GetInt64(2),r.GetInt64(3)));
            foreach(var (character,idx,target,arrive) in scouts)
            {
                if(WorldCharIds.KindOf(target)!=WorldObjectKind.Castle)continue;
                var defender=WorldCharIds.CharacterOfCastle(target);
                if(defender==character)continue;
                list.Add(new(WorldCharIds.Scout(character,idx),defender,AlertScout,arrive,character,AllianceIdOf(db,tx,defender)));
            }
        }
        return list;
    }
    private static Dictionary<(long Trigger,long Defender),LocalWarAlert> OpenAlerts(NpgsqlConnection db,NpgsqlTransaction? tx,string where="",params object[] args)
    {
        using var c=Cmd(db,tx,"SELECT trigger_id,defender,type,arrive_ms,attacker,alliance_id FROM local_war_alerts WHERE dismissed_ms IS NULL"+where+" ORDER BY created_ms,trigger_id",args);
        using var r=c.ExecuteReader();var map=new Dictionary<(long,long),LocalWarAlert>();
        while(r.Read()){var a=new LocalWarAlert(r.GetInt64(0),r.GetInt64(1),r.GetInt32(2),r.GetInt64(3),r.GetInt64(4),r.GetInt64(5));map[(a.Trigger,a.Defender)]=a;}
        return map;
    }
    // Recomputes the alert set; new/changed and ended alerts become owner events for the defender and the alliance members.
    public int RefreshWarAlerts()
    {
        if(!AlertsOn)return 0;
        return Run(db=>
        {
            using var tx=db.BeginTransaction();var now=NowMs;
            PvpGate(db,tx);
            var current=CurrentThreats(db,tx,now).GroupBy(a=>(a.Trigger,a.Defender)).Select(g=>g.First()).ToList();
            var open=OpenAlerts(db,tx);var n=0;
            foreach(var a in current)
            {
                if(open.TryGetValue((a.Trigger,a.Defender),out var known) && known==a)continue;
                Exec(db,tx,"""
                    INSERT INTO local_war_alerts(trigger_id,defender,type,arrive_ms,attacker,alliance_id,created_ms,updated_ms) VALUES($1,$2,$3,$4,$5,$6,$7,$7)
                    ON CONFLICT(trigger_id,defender) DO UPDATE SET type=EXCLUDED.type,arrive_ms=EXCLUDED.arrive_ms,attacker=EXCLUDED.attacker,alliance_id=EXCLUDED.alliance_id,
                      updated_ms=EXCLUDED.updated_ms,dismissed_ms=NULL
                    """,a.Trigger,a.Defender,a.Type,a.ArriveMs,a.Attacker,a.Alliance,now);
                // An alliance change of the defender while the alert is open: the old alliance drops it.
                if(known is not null && known.Alliance!=a.Alliance)NotifyAlert(db,tx,known,true,now);
                NotifyAlert(db,tx,a,false,now);n++;
            }
            var keys=current.Select(a=>(a.Trigger,a.Defender)).ToHashSet();
            foreach(var gone in open.Values.Where(o=>!keys.Contains((o.Trigger,o.Defender))))
            {
                Exec(db,tx,"UPDATE local_war_alerts SET dismissed_ms=$3,updated_ms=$3 WHERE trigger_id=$1 AND defender=$2",gone.Trigger,gone.Defender,now);
                NotifyAlert(db,tx,gone,true,now);n++;
            }
            tx.Commit();return n;
        });
    }
    private void NotifyAlert(NpgsqlConnection db,NpgsqlTransaction tx,LocalWarAlert a,bool gone,long now)
    {
        var kind=(gone?"alert-:":"alert+:")+Key(a.Trigger)+":"+Key(a.Defender);
        RawEvent(db,tx,a.Defender,0,kind,now);
        if(P.Details!.AlertAlliance && a.Type!=AlertRally && a.Alliance>0)
            foreach(var member in AllianceMembers(db,tx,a.Alliance).Where(c=>c!=a.Defender))RawEvent(db,tx,member,0,kind,now);
    }

    // ---------------------------------------------------------------- presentation
    private static (long Trigger,long Defender)? AlertKey(string kind)
    {
        var parts=kind[7..].Split(':');
        return parts.Length==2 && long.TryParse(parts[0],NumberStyles.None,CultureInfo.InvariantCulture,out var t) &&
            long.TryParse(parts[1],NumberStyles.None,CultureInfo.InvariantCulture,out var d)?(t,d):null;
    }
    // AlertInfo for the defender (AlertHandler builder 20). Null when the trigger is gone.
    private Dictionary<string,object?>? AlertInfo(NpgsqlConnection db,LocalWarAlert a,long now)
    {
        var defenderName=Scalar(db,null,"SELECT name FROM characters WHERE id=$1",a.Defender) as string??"";
        var attackerName=Scalar(db,null,"SELECT name FROM characters WHERE id=$1",a.Attacker) as string??"";
        var ally=AllianceInfo(db,null,AllianceIdOf(db,null,a.Attacker));
        var info=new Dictionary<string,object?>
        {
            ["Trigger"]=a.Trigger,["Type"]=a.Type,["TargetType"]=3,["ArriveTime"]=a.ArriveMs,["Ignore"]=false,["TriggerName"]=attackerName,
            ["SelfName"]=defenderName,["SelfCharId"]=WorldCharIds.Castle(a.Defender),["NotInSight"]=false,
            ["AttackerAllaince"]=new Dictionary<string,object?>{["Id"]=ally?.Id??0L,["Name"]=ally?.Name??"",["Abbr"]=ally?.Abbr??"",["Logo"]=ally?.Logo??""}
        };
        switch(a.Type)
        {
            case AlertAttack:
            {
                if(Marches(db,null,"m.id=$1",a.Trigger).SingleOrDefault() is not {Active:true} m)return null;
                var p=Clamp(m.PositionAt(now));
                info["Troops"]=new object[]{Troop(m)};info["AlertPos"]=Pos(p.X,p.Y);
                break;
            }
            case AlertRally:
            {
                if(Marches(db,null,"m.id=$1",a.Trigger).SingleOrDefault() is not {Active:true} captain)return null;
                var members=captain.RallyId>0?Marches(db,null,"m.rally_id=$1 AND m.state<>'done' AND (m.state IN ('rallying','fighting') OR m.purpose='rally') ORDER BY m.id",captain.RallyId):[captain];
                var p=Clamp(captain.State=="moving"?captain.PositionAt(now):(captain.HomeX,captain.HomeY));
                info["Troops"]=members.Select(x=>(object)Troop(x)).ToArray();info["AlertPos"]=Pos(p.X,p.Y);
                break;
            }
            default:
            {
                var (x,y)=ScoutPosition(db,a.Trigger,now)??(0,0);
                info["Troops"]=Array.Empty<object>();info["AlertPos"]=Pos(x,y);
                break;
            }
        }
        return info;
    }
    private static (double X,double Y)? ScoutPosition(NpgsqlConnection db,long scoutId,long now)
    {
        if(WorldObjectRegistry.Get(db,null,scoutId) is { } o)return(o.X,o.Y);
        return null;
    }
    // AllianceAlertInfo (RallyHandler builder 63). Null for rallies (BeRallyList) and gone triggers.
    private Dictionary<string,object?>? AllianceAlertInfo(NpgsqlConnection db,LocalWarAlert a,long now)
    {
        if(a.Type==AlertRally)return null;
        var castle=WorldObjectRegistry.Get(db,null,WorldCharIds.Castle(a.Defender));if(castle is null)return null;
        var attackerName=Scalar(db,null,"SELECT name FROM characters WHERE id=$1",a.Attacker) as string??"";
        var ally=AllianceInfo(db,null,AllianceIdOf(db,null,a.Attacker));
        var (limit,_)=ReinforceLoad(db,null,a.Defender);
        var inside=Marches(db,null,"m.target_id=$1 AND m.state='reinforcing' ORDER BY m.id",castle.CharId);
        var coming=Marches(db,null,"m.target_id=$1 AND m.state='moving' AND m.purpose='reinforce' ORDER BY m.id",castle.CharId);
        var info=new Dictionary<string,object?>
        {
            ["Type"]=a.Type,["AtkerId"]=a.Trigger,["AtkerName"]=attackerName,["AtkerAvatar"]="",["AtkerAbbr"]=ally?.Abbr??"",
            ["DeferId"]=castle.CharId,["DeferCharType"]=3,["DeferPos"]=Pos(castle.X,castle.Y),["TroopLimit"]=limit,
            ["Troops"]=inside.Select(m=>(object)Troop(m)).ToArray(),["Marchs"]=coming.Select(m=>(object)Square(m,now)).ToArray(),
            ["IsFighting"]=CastleBattle(db,null,a.Defender) is not null,["CanReserve"]=false
        };
        if(a.Type==AlertAttack)
        {
            if(Marches(db,null,"m.id=$1",a.Trigger).SingleOrDefault() is not {Active:true} m)return null;
            var p=Clamp(m.PositionAt(now));
            info["AtkerPos"]=Pos(p.X,p.Y);info["AtkerSquare"]=Square(m,now);
        }
        else
        {
            // The scout as the map shows it (register payload {"wire":"Scouts","fields":MapScout}); without it no entry.
            if(WorldObjectRegistry.Get(db,null,a.Trigger) is not { } o)return null;
            using var doc=JsonDocument.Parse(o.PayloadJson);
            if(!doc.RootElement.TryGetProperty("fields",out var fields))return null;
            info["AtkerPos"]=Pos(o.X,o.Y);info["AtkerScout"]=WorldMapService.ProtocolValue(fields);
        }
        return info;
    }
    private byte[] AlertOwnerFrames(long character,IReadOnlyList<string> kinds)
    {
        if(!AlertsOn)return [];
        var added=kinds.Where(k=>k.StartsWith("alert+:",StringComparison.Ordinal)).Distinct().Select(AlertKey).OfType<(long,long)>().ToList();
        var removed=kinds.Where(k=>k.StartsWith("alert-:",StringComparison.Ordinal)).Distinct().Select(AlertKey).OfType<(long,long)>().ToList();
        if(added.Count==0 && removed.Count==0)return [];
        return Read(db=>
        {
            var now=NowMs;using var output=new MemoryStream();
            var open=OpenAlerts(db,null);var mine=AllianceIdOf(db,null,character);
            var infos=new List<object>();var allianceInfos=new List<Dictionary<string,object?>>();
            foreach(var key in added)
            {
                if(!open.TryGetValue(key,out var a))continue;
                if(a.Defender==character && AlertInfo(db,a,now) is { } info)infos.Add(info);
                if(P.Details!.AlertAlliance && mine>0 && a.Alliance==mine && AllianceAlertInfo(db,a,now) is { } ai)allianceInfos.Add(ai);
            }
            if(infos.Count>0)output.Write(_protocol.Frame("ApiAlertNtf",new Dictionary<string,object?>{["Infos"]=infos.ToArray()}));
            foreach(var ai in allianceInfos)output.Write(_protocol.Frame("ApiAllianceAlertNtf",ai));
            var gone=removed.Where(k=>!open.ContainsKey(k)).ToList();
            var own=gone.Where(k=>k.Item2==character).Select(k=>(object)k.Item1).ToArray();
            if(own.Length>0)output.Write(_protocol.Frame("ApiAlertDismissNtf",new Dictionary<string,object?>{["Trigger"]=own}));
            var all=gone.Select(k=>(object)k.Item1).Distinct().ToArray();
            if(all.Length>0 && P.Details!.AlertAlliance)output.Write(_protocol.Frame("ApiAllianceAlertDismissNtf",new Dictionary<string,object?>{["Trigger"]=all}));
            return output.ToArray();
        });
    }
    // Full own list: login and ApiAlertReq 8020.
    public byte[] AlertListFrame(long character)
    {
        if(!AlertsOn)return [];
        return Read(db=>
        {
            var now=NowMs;
            var infos=OpenAlerts(db,null," AND defender=$1",character).Values.Select(a=>AlertInfo(db,a,now)).OfType<Dictionary<string,object?>>().Cast<object>().ToArray();
            return infos.Length==0?Array.Empty<byte>():_protocol.Frame("ApiAlertNtf",new Dictionary<string,object?>{["Infos"]=infos});
        });
    }
    private byte[] AlertLoginFrames(long character)
    {
        if(!AlertsOn)return [];
        RefreshWarAlerts();
        return AlertListFrame(character);
    }
    // ApiAllianceAlertAck.List (1150): attacks/scouts against every member of the requester's alliance.
    public IReadOnlyList<Dictionary<string,object?>> AllianceAlerts(long character)
    {
        if(!AlertsOn)return [];
        return Read(db=>
        {
            var now=NowMs;var alliance=AllianceIdOf(db,null,character);
            if(alliance<=0)return new List<Dictionary<string,object?>>();
            return OpenAlerts(db,null," AND alliance_id=$1 AND type<>4",alliance).Values.Select(a=>AllianceAlertInfo(db,a,now)).OfType<Dictionary<string,object?>>().ToList();
        });
    }
    public IReadOnlyList<LocalWarAlert> OpenWarAlerts(long defender)=>!AlertsOn?new List<LocalWarAlert>():Read(db=>OpenAlerts(db,null," AND defender=$1",defender).Values.ToList());
}
