using System.Collections.Concurrent;
using Npgsql;
using Rok.Persistence;

// fix/garrison-4: MapTroop.Tag. The client marks every troop it sends (DispatchTroopReq/CreateRallyReq/ReinforceRallyReq .Tag,
// UIDataWorldMapMgr "dispatch_troop_<slot>") and keeps the march slot widget (top right "x/3" with the commander portrait,
// UIDataWorldMapMgr.RefreshShowTroopList -> GetTroopInfoByTag) by that tag. WorldMapHandler.HandlePlayerTroopIndexNtf (228)
// rebuilds the troop on every index update and recovers the tag only from TroopIndexInfo.Troop.Tag. Without it the slot of a
// troop vanished at its first update after dispatch, e.g. a garrison arriving in an ally's city (clienttest garrison-004).
public sealed partial class LocalMarchService
{
    private const string TagSchemaSql="""
        CREATE TABLE IF NOT EXISTS local_march_tags(march_id bigint PRIMARY KEY,tag text NOT NULL,created_ms bigint NOT NULL);
        """;
    private readonly ConcurrentDictionary<long,string?> _tags=new();
    private bool _tagSchema;
    private void EnsureTagSchema(NpgsqlConnection db,NpgsqlTransaction? tx)
    {
        if(_tagSchema)return;
        Exec(db,tx,TagSchemaSql);_tagSchema=true;
    }
    // Remembers the client's tag of a freshly dispatched troop (ignored when absent or implausible).
    public void RememberTag(long marchId,IReadOnlyDictionary<string,object?>? request)
    {
        RememberStay(marchId,request); // local-pvp-v2: "stay after battle" (IdleStation)
        if(request?.GetValueOrDefault("Tag") is not string tag || tag.Length is 0 or >64)return;
        _tags[marchId]=tag;
        Run(db=>{EnsureTagSchema(db,null);Exec(db,null,"INSERT INTO local_march_tags(march_id,tag,created_ms) VALUES($1,$2,$3) ON CONFLICT(march_id) DO UPDATE SET tag=EXCLUDED.tag",marchId,tag,NowMs);return 0;});
    }
    private Dictionary<string,object?> WithTag(Dictionary<string,object?> troop,long marchId)
    {
        if(TagOf(marchId) is { } tag)troop["Tag"]=tag;
        if(TroopMarkPayload?.Invoke(marchId) is {Length:>0} marks)troop["TroopMark"]=marks; // local-alliance-troop-marks-v1
        return troop;
    }
    private string? TagOf(long marchId)=>_tags.GetOrAdd(marchId,id=>Read(db=>
    {
        EnsureTagSchema(db,null);
        return Scalar(db,null,"SELECT tag FROM local_march_tags WHERE march_id=$1",id) as string;
    }));
}
