using Npgsql;
using Rok.Persistence;

// local-kvk-combat-v1 (docs/local-rules/kvk-combat.md): KvK holy sites, altars and passes are rally targets through the
// fort machinery of local-pvp-v1. A stronghold is a local_pvp_forts row with origin "stronghold:<slot>"; its map object keeps
// the MapFortress/MapPass payload (hook Payload), a won battle hands it to the attacking alliance (hook Captured) instead of
// removing it, and the owner's alliance or an active protection refuses a rally (hook RallyDenial).
public interface ILocalStrongholdHooks
{
    void EnsureForts(NpgsqlConnection db,NpgsqlTransaction tx,LocalPvpRules pvp,LocalCombatRules combat,long now);
    string Payload(NpgsqlConnection db,NpgsqlTransaction tx,long fortId,string state,long now);
    int RallyDenial(NpgsqlConnection db,NpgsqlTransaction tx,long fortId,long alliance,long now);
    void Captured(NpgsqlConnection db,NpgsqlTransaction tx,long fortId,long alliance,IReadOnlyList<long> attackers,long battleId,long now);
    // local-kvk-season-v1 player garrisons: Ok when a member of `alliance` may station troops in the stronghold, else the
    // refusal code; null = no player garrison rule (the old refusal TargetCannotAttack stays).
    int? GarrisonDenial(NpgsqlConnection db,NpgsqlTransaction tx,long fortId,long alliance,long now)=>null;
    // Troop limit (stronghold_Stronghold ArmyCntLimit) and march limit (MarchCntLimit) of a garrison; 0 = none.
    (long TroopLimit,int MarchLimit) GarrisonLimits(NpgsqlConnection db,NpgsqlTransaction? tx,long fortId)=>(0,0);
    // True while an alliance holds the stronghold (a failed attack then leaves its NPC garrison empty).
    bool Held(NpgsqlConnection db,NpgsqlTransaction tx,long fortId)=>false;
}

public sealed partial class LocalMarchService
{
    public static ILocalStrongholdHooks? Strongholds {get;set;}
    // local-kvk-season-v1 zones behind gates: (character, target id, x, y) -> refusal code, null = admitted.
    public static Func<long,long,double,double,int?>? ZoneDenial {get;set;}
    // local-kvk-season-v1: TroopIndexCharInfo of a stronghold that carries a garrison (CharType 4/5, StrongholdType, AsAbbr).
    public static Func<long,Dictionary<string,object?>?>? StrongholdCarrier {get;set;}
    // Won barbarian battle in the battle transaction: character, barbarian level, battle id, time (local-kvk-3 honour).
    public static Action<NpgsqlConnection,NpgsqlTransaction,long,int,long,long>? BarbarianWon {get;set;}
    public const string StrongholdOrigin="stronghold:";
    public static bool IsStronghold(LocalFort f)=>f.Origin.StartsWith(StrongholdOrigin,StringComparison.Ordinal);
    // Stronghold map objects are MapFortress/MapPass (no MapSquare): a SquareFightNtf 1082 naming them crashes the client
    // (WorldMgr.OnMapCharChangedFight L5321 reads charSquare.hp of a char without square). Fight frames skip these ids.
    private volatile HashSet<long> _strongholdIds=[];
    private bool IsStrongholdId(long id)=>_strongholdIds.Contains(id);
    public bool SuppressesFightFrame(long id)=>IsStrongholdId(id); // component checks
    private void EnsureStrongholdForts()
    {
        if(Strongholds is not { } hooks || Pvp is null || Combat is null)return;
        Run(db=>
        {
            using var tx=db.BeginTransaction();
            Exec(db,tx,"SELECT pg_advisory_xact_lock($1)",FortLock);
            hooks.EnsureForts(db,tx,P,C,NowMs);
            var ids=new HashSet<long>();
            using(var c=Cmd(db,tx,"SELECT id FROM local_pvp_forts WHERE origin LIKE 'stronghold:%' AND removed_ms IS NULL"))using(var r=c.ExecuteReader())while(r.Read())ids.Add(r.GetInt64(0));
            _strongholdIds=ids;
            tx.Commit();return 0;
        });
    }
    // 1012 Offensive on a stronghold: single attack (one-member rally without preparation, CreateRally single).
    public bool IsStrongholdTarget(long id)=>Strongholds is not null && Pvp is not null && WorldCharIds.KindOf(id)==WorldObjectKind.Npc && GetFort(id) is { } f && IsStronghold(f);
    public LocalMarchResult AttackStronghold(long account,long character,IReadOnlyDictionary<string,object?> f)=>CreateRally(account,character,f,single:true);
    // ---------------------------------------------------------------- local-kvk-season-v1: player garrisons
    // 1012 Offensive=false on a stronghold held by the own alliance: a reinforcement march (purpose 'reinforce') that waits
    // inside (state 'reinforcing') like a city garrison. Rallies on the stronghold fight the NPC side plus every garrison
    // march (StartFortBattle); losses, wounded and survivors follow the PvP rules of the defending marches.
    private Target? ResolveStrongholdGarrison(NpgsqlConnection db,NpgsqlTransaction tx,long character,long targetId)
    {
        if(Strongholds is not { } hooks || Fort(db,tx,targetId,false) is not { } f || !IsStronghold(f))return null;
        var code=hooks.GarrisonDenial(db,tx,f.Id,AllianceIdOf(db,tx,character),NowMs);
        if(code is null)return null;
        return code==Ok?new(Ok,"reinforce",f.Id,f.X,f.Y):new(code.Value);
    }
    private static bool IsStrongholdGarrisonTarget(long targetId)=>WorldCharIds.KindOf(targetId)==WorldObjectKind.Npc;
    private static List<LocalMarch> GarrisonMarches(NpgsqlConnection db,NpgsqlTransaction? tx,long fortId,bool moving,bool forUpdate=false)=>
        Marches(db,tx,(moving?"m.target_id=$1 AND (m.state='reinforcing' OR (m.state='moving' AND m.purpose='reinforce'))":"m.target_id=$1 AND m.state='reinforcing'")+
            " ORDER BY m.id"+(forUpdate?" FOR UPDATE OF m":""),fortId);
    private void CheckStrongholdReinforce(NpgsqlConnection db,NpgsqlTransaction tx,long character,long fortId,long units)
    {
        var (troopLimit,marchLimit)=Strongholds?.GarrisonLimits(db,tx,fortId)??(0,0);
        var marches=GarrisonMarches(db,tx,fortId,true);
        if(marches.Any(m=>m.Character==character))throw new LocalMarchDeniedException(ReinforceSameTarget);
        if(marchLimit>0 && marches.Count>=marchLimit)throw new LocalMarchDeniedException(MarchCntLimit);
        if(troopLimit>0 && marches.Sum(m=>m.Units.Sum(u=>u.Count))+units>troopLimit)throw new LocalMarchDeniedException(TargetReinforceTroopLimit);
    }
    private LocalMarch ArriveStrongholdGarrison(NpgsqlConnection db,NpgsqlTransaction tx,LocalMarch m,long at,long now)
    {
        var f=Fort(db,tx,m.TargetId,true);
        var ok=f is {State:"alive"} && IsStronghold(f) && Strongholds?.GarrisonDenial(db,tx,f.Id,AllianceIdOf(db,tx,m.Character),at)==Ok;
        if(!ok)return AdvanceOne(db,tx,GoHome(db,tx,m with{Purpose="station"},m.ToX,m.ToY,at,"garrison-refused"),now);
        var inside=m with{State="reinforcing",FromX=f!.X,FromY=f.Y,ToX=f.X,ToY=f.Y,LegStartMs=at,LegEndMs=at};
        Save(db,tx,inside,now);
        if(WorldObjectRegistry.Get(db,tx,m.Id) is not null)WorldObjectRegistry.Remove(db,tx,m.Id);
        Event(db,tx,inside,"reinforce",now);
        Audit(db,tx,m.Character,"local_kvk_garrison",$"march:{m.Id},stronghold:{f.Id},units:{m.Units.Sum(u=>u.Count)}",now);
        return inside;
    }
    // Defending sides of a stronghold battle: the NPC side first (Def[0]), then every garrison march.
    private List<LocalPvpSide> StrongholdDefenders(NpgsqlConnection db,NpgsqlTransaction tx,LocalFort fort,LocalPvpSide npc)
    {
        var sides=new List<LocalPvpSide>{npc};
        if(IsStronghold(fort))sides.AddRange(GarrisonMarches(db,tx,fort.Id,false,true).Select(MarchSide));
        return sides;
    }
    public IReadOnlyList<LocalMarch> StrongholdGarrison(long fortId)=>Read(db=>GarrisonMarches(db,null,fortId,false));
    public IReadOnlyList<LocalMarch> StrongholdGarrisonMoving(long fortId)=>Read(db=>Marches(db,null,"m.target_id=$1 AND m.state='moving' AND m.purpose='reinforce' ORDER BY m.id",fortId));
    // Every garrison (and every march on its way into it) goes home: ownership reset, capture by another alliance, season end.
    public int SendStrongholdGarrisonHome(long fortId)=>Run(db=>
    {
        using var tx=db.BeginTransaction();var now=NowMs;
        PvpGate(db,tx);
        var n=0;
        foreach(var m in GarrisonMarches(db,tx,fortId,true,true))
        {
            var p=m.State=="moving"?Clamp(m.PositionAt(now)):(m.ToX,m.ToY);
            GoHome(db,tx,m with{Purpose="station"},p.Item1,p.Item2,now,"garrison-home");n++;
        }
        tx.Commit();return n;
    });
    // Garrisons whose owner left the holding alliance (or whose stronghold changed hands) go home (like city garrisons).
    public int AdvanceStrongholdGarrisons()
    {
        if(Strongholds is not { } hooks || Pvp is null)return 0;
        var ids=_strongholdIds.ToArray();var n=0;
        foreach(var fortId in ids)
        {
            var stale=Read(db=>
            {
                using var tx=db.BeginTransaction();
                var list=GarrisonMarches(db,tx,fortId,true).Where(m=>hooks.GarrisonDenial(db,tx,fortId,AllianceIdOf(db,tx,m.Character),NowMs)!=Ok).Select(m=>m.Id).ToArray();
                tx.Rollback();return list;
            });
            foreach(var id in stale)
                n+=Run(db=>
                {
                    using var tx=db.BeginTransaction();var now=NowMs;
                    PvpGate(db,tx);
                    var m=Marches(db,tx,"m.id=$1 FOR UPDATE OF m",id).SingleOrDefault();
                    if(m is null || !(m.State=="reinforcing" || m is {State:"moving",Purpose:"reinforce"}) || m.TargetId!=fortId ||
                       hooks.GarrisonDenial(db,tx,fortId,AllianceIdOf(db,tx,m.Character),now)==Ok ||
                       Scalar(db,tx,"SELECT state FROM local_pvp_forts WHERE id=$1",fortId) is "fighting"){tx.Rollback();return 0;}
                    var p=m.State=="moving"?Clamp(m.PositionAt(now)):(m.ToX,m.ToY);
                    GoHome(db,tx,m with{Purpose="station"},p.Item1,p.Item2,now,"garrison-left");
                    tx.Commit();return 1;
                });
        }
        return n;
    }

    // Public entry for the endgame store (component checks, explicit refresh).
    public void RefreshStrongholds()=>EnsureStrongholdForts();
    private long _lastStrongholdRefreshMs;
    public void RefreshStrongholdsPeriodically()
    {
        if(Strongholds is null || NowMs-_lastStrongholdRefreshMs<5000)return;
        _lastStrongholdRefreshMs=NowMs;EnsureStrongholdForts();AdvanceStrongholdGarrisons();
    }
}
