using System.Text.Json;
using Rok.Persistence;

public sealed partial class PostgresNativeGameStore
{
    public bool DurableResearchEnabled=>_researchTasks is not null;
    public int TechniqueQueueMax=>_techniqueRules?.Techniques?.Execution.MaxActive??0;
    public ResearchStartResult StartTechniqueResearch(string key,string wire,bool seckill,bool discount)
    {
        Own(key);
        if(_researchTasks is null)throw new InvalidOperationException("Durable technique research is not enabled");
        return _researchTasks.Start(_account,_character,wire,seckill,discount);
    }
    // The wire node identity is the declared technique type; the level and the
    // remaining declared time are delivered as their own descriptor fields.
    public Dictionary<string,object?>[] TechniqueNodes(string key)
    {
        Own(key);
        if(_researchTasks is null)throw new InvalidOperationException("Durable technique research is not enabled");
        return _researchTasks.Read(_account,_character).Select(node=>new Dictionary<string,object?>
        {
            ["Id"]=node.Id,["Type"]=node.Type,["Level"]=node.Level,
            ["TotalTime"]=node.TotalTime,["LeftTime"]=node.LeftTime,["StartTime"]=node.StartTime
        }).ToArray();
    }
    // EndReq follows the original client's completion notification. It reads
    // an already completed owned node; the request never advances the worker.
    public Dictionary<string,object?>? CompletedTechniqueNode(string key,string id)
    {
        Own(key);
        if(_researchTasks is null)throw new InvalidOperationException("Durable technique research is not enabled");
        var node=_researchTasks.Read(_account,_character).SingleOrDefault(n=>n.Id==id);
        if(node is null || node.Researching || node.Level<1)return null;
        return new Dictionary<string,object?>
        {
            ["Id"]=node.Id,["Type"]=node.Type,["Level"]=node.Level,
            ["TotalTime"]=node.TotalTime,["LeftTime"]=0L,["StartTime"]=0L
        };
    }
    // Own rule local-research-v1: one original BuffData node per completed
    // technique with a declared buff. Key "technique.<type>" is split by the
    // original BuffHandler.FormatBuffKey into sourceType/sourceId; Expire 0 is
    // the client's permanent value. Null while LocalBuffs is not configured.
    public Dictionary<string,object?>[]? TechniqueBuffNodes(string key)
    {
        Own(key);
        if(_researchTasks is null || LocalBuffs.Current is not { } buffs)return null;
        using var db=_data.OpenConnection();
        return buffs.Entries(db,null,_character).Where(e=>e.Source==LocalBuffs.TechniqueSource).Select(e=>new Dictionary<string,object?>
        {
            ["Key"]=LocalBuffs.TechniqueSource+"."+e.TechniqueType.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["Op"]=e.Op,["Type"]=e.BuffType,["Vf"]=e.Value,["Expire"]=0L
        }).ToArray();
    }
    public long TechniquePower(string key)
    {
        Own(key);
        if(_techniqueEffects is null)throw new InvalidOperationException("Technique rules are not enabled");
        return _techniqueEffects.Read(_account,_character).TechniquePower;
    }
    public long TechniqueEventWatermark()
    {
        if(_researchTasks is null)return 0;
        using var db=_data.OpenConnection();
        return (long)Scalar(db,null,"SELECT coalesce(max(id),0) FROM native_outbox WHERE character_id=$1 AND kind='technique_upgrade'",_character)!;
    }
    public (long Cursor,Dictionary<string,object?>[] Nodes) TechniqueCompletions(long after)
    {
        using var db=_data.OpenConnection();
        using var cmd=Cmd(db,null,"""
            SELECT id,payload::text FROM native_outbox
            WHERE character_id=$1 AND kind='technique_upgrade' AND id>$2 ORDER BY id LIMIT 128
            """,_character,after);
        using var r=cmd.ExecuteReader();var results=new List<Dictionary<string,object?>>();var cursor=after;
        while(r.Read())
        {
            cursor=r.GetInt64(0);using var json=JsonDocument.Parse(r.GetString(1));var p=json.RootElement;
            results.Add(new Dictionary<string,object?>
            {
                ["Id"]=p.GetProperty("techniqueId").GetString()!,
                ["Type"]=p.GetProperty("type").GetInt32(),
                ["Level"]=p.GetProperty("level").GetInt32(),
                ["TotalTime"]=p.GetProperty("costMs").GetInt64(),
                ["LeftTime"]=0L,
                ["StartTime"]=0L
            });
        }
        // Per-connection delivery cursor only. No native application ACK inferred.
        return(cursor,results.ToArray());
    }
}
