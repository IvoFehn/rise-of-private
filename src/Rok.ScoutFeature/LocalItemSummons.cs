using Rok.Persistence;
using Npgsql;

// local-item-use-v2 (docs/local-rules/items.md): summon tickets. Original client: ApiUseItemReq{Id,Cnt} -> CommAck, then
// ApiSummonEliteBarNtf 1194 {CharId,Pos} (NetCallbacks 149: the camera follows the object once it is in view, nil-safe).
// Own rule: the elite ticket places a rally-only barbarian fort (local-pvp-v1 forts, P.Forts level 1/2) on a free spot
// between the minimum castle distance and the fort radius around the owner's city, inside the item booking transaction.
public sealed partial class LocalMarchService
{
    internal long SummonFort(NpgsqlConnection db,NpgsqlTransaction tx,long character,int level)
    {
        if(Pvp is null || !P.Forts.ContainsKey(level))throw new InvalidOperationException("forts-disabled");
        Exec(db,tx,"SELECT pg_advisory_xact_lock($1)",FortLock);
        var castle=WorldObjectRegistry.Get(db,tx,WorldCharIds.Castle(character))??throw new InvalidOperationException("no-castle");
        var placement=World.Config.Placement;var home=WorldCastlePlacement.OnHomeMap(db,tx,castle);
        var spot=FreeSpot(db,tx,placement,WorldTerrainObject.Fort,home,()=>
        {
            var angle=_random.NextDouble()*Math.PI*2;var rr=placement.MinCastleDistance+_random.NextDouble()*Math.Max(1,P.Settings.FortRadius-placement.MinCastleDistance);
            return(Math.Round(castle.X+Math.Cos(angle)*rr),Math.Round(castle.Y+Math.Sin(angle)*rr));
        })??throw new InvalidOperationException("no-free-spot");
        return SpawnFort(db,tx,"summon:"+character.ToString(System.Globalization.CultureInfo.InvariantCulture),spot.X,spot.Y,level,NowMs).Id;
    }
    public (double X,double Y)? ObjectPosition(long id)=>Read(db=>WorldObjectRegistry.Get(db,null,id) is { } o?(o.X,o.Y):((double,double)?)null);
}
