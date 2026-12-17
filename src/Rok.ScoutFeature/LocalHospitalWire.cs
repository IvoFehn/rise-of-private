using System.Text.Json;
using Rok.TrainingWireV105;

// Original hospital transport of client 1.1.12.20 for the own rule
// local-hospital-v1 (HealingHandler.ls): 330 -> 331, 333 seckill, 334 status
// request -> 332 full list, 335 cancel, 336 collect, 337 node on completion,
// ApiSpeedupReq 102 Type 4 (Healing) with items. Replies to 333/335/336 are
// CommAck; their state changes are pushed before the Ack.
public sealed class LocalHospitalWire(VersionedProtocolAdapter protocol,LocalHospitalStore store,NativeTrainingWire training)
{
    public sealed record Reply(byte[] Bytes,long? TrainingCursor,long? HospitalCursor);
    public LocalHospitalStore Store=>store;
    public static bool Handles(int api)=>api is 330 or 333 or 334 or 335 or 336 or 338;
    public static bool IsHealingSpeedup(VersionedProtocolAdapter.GatewayFrame frame)=>
        frame.ApiId==102 && frame.Fields?.GetValueOrDefault("Type") is int type && type==4;
    public static (long Account,long Character) Owner(INativeGameStore? actor)
    {
        if(actor is not PostgresNativeGameStore || !long.TryParse(actor.AppUid,out var account) || account<=0 || actor.PlayerId<=1_000_000)
            throw new UnauthorizedAccessException("Authenticated PostgreSQL actor required.");
        return(account,checked(actor.PlayerId-1_000_000));
    }
    public byte[] Ack(int api,int code)=>protocol.Frame("ApiCommAck",new Dictionary<string,object?>{["Api"]=api,["Code"]=code});
    public Dictionary<string,object?> Status(LocalHealJob job,long now)=>new()
    {
        ["BuildingId"]=job.Building,
        ["List"]=job.Units.Select(u=>(object)new Dictionary<string,object?>{["UnitId"]=u.UnitId,["Count"]=u.Count}).ToArray(),
        ["LeftTime"]=job.State=="queued"?Math.Max(0,job.Due-now):0L,["TotalTime"]=job.Total,
        ["LowUnitsList"]=Array.Empty<object>(),["Extra"]=Array.Empty<object>()
    };
    private static long Now=>DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    public LocalHospitalSnapshot Snapshot(INativeGameStore? actor,long after=0){var o=Owner(actor);return store.Snapshot(o.Account,o.Character,after);}
    // Full replacement list (client HandleHealingStatusNtf), then one
    // ApiHealingNodeNtf for a job that became ready after the given cursor.
    public byte[] Sync(LocalHospitalSnapshot snapshot)
    {
        var now=Now;
        var list=snapshot.Job is { } job?new object[]{Status(job,now)}:Array.Empty<object>();
        var bytes=protocol.Frame("ApiHealingStatusNtf",new Dictionary<string,object?>{["List"]=list});
        if(snapshot.Job is {State:"ready"} ready && snapshot.ReadyJobsAfter.Contains(ready.Id))
            bytes=bytes.Concat(protocol.Frame("ApiHealingNodeNtf",Status(ready,now))).ToArray();
        return bytes;
    }
    private byte[] Gems(long character)=>protocol.Frame("ApiResourceNtf",new Dictionary<string,object?>{["Res"]=new object[]{
        new Dictionary<string,object?>{["Type"]=5,["Value"]=store.Balance(character,"gems")}}});

    public Reply Handle(VersionedProtocolAdapter.GatewayFrame request,INativeGameStore? actor)
    {
        var owner=Owner(actor);
        if(!request.PayloadFullyKnown || request.PayloadHasDuplicateScalars || request.Fields is not { } fields)return new(Ack(request.ApiId,4),null,null);
        if(request.ApiId==338)return new(Ack(338,8),null,null); // Client uses ApiSpeedupReq 102 Type 4.
        if(request.ApiId==334)
        {
            var current=Snapshot(actor);
            return new(protocol.Frame("ApiHealingStatusNtf",new Dictionary<string,object?>{["List"]=current.Job is { } j?new object[]{Status(j,Now)}:Array.Empty<object>()}),null,current.Cursor);
        }
        LocalHealResult result;
        if(request.ApiId==330)
        {
            if(!TryBegin(fields,out var building,out var units,out var instant))return new(Ack(330,4),null,null);
            result=store.Begin(owner.Account,owner.Character,building,units,instant);
        }
        else
        {
            if(fields.Count!=1 || fields.GetValueOrDefault("buildingId") is not string building)return new(Ack(request.ApiId,4),null,null);
            result=request.ApiId switch
            {
                333=>store.Seckill(owner.Account,owner.Character,building),
                335=>store.Cancel(owner.Account,owner.Character,building),
                _=>store.Claim(owner.Account,owner.Character,building)
            };
        }
        if(!result.Success)return new(Ack(request.ApiId,result.Code),null,null);
        // Committed resources, troops (BadHurt) and the hospital list precede the
        // original callback; a replay changes nothing and repeats the same item.
        var trainingSnapshot=training.Snapshot(actor);var hospital=Snapshot(actor);
        using var response=new MemoryStream();
        if(result.Gems is not null)response.Write(Gems(owner.Character));
        if(request.ApiId==330)response.Write(protocol.Frame("ApiHealingBeginAck",new Dictionary<string,object?>{["item"]=Status(result.Job!,Now)}));
        response.Write(training.Sync(trainingSnapshot));
        response.Write(Sync(hospital with{ReadyJobsAfter=[]}));
        if(request.ApiId!=330)response.Write(Ack(request.ApiId,1));
        return new(response.ToArray(),trainingSnapshot.Cursor,hospital.Cursor);
    }
    internal static bool TryBegin(IReadOnlyDictionary<string,object?> fields,out string building,out List<LocalHealUnitCount> units,out bool instant)
    {
        building="";units=[];instant=false;
        try
        {
            using var json=JsonDocument.Parse(JsonSerializer.Serialize(fields));var f=json.RootElement;
            if(f.EnumerateObject().Any(p=>p.Name is not ("BuildingId" or "List" or "Seckill" or "LowUnitList" or "UsePiety" or "Extra")))return false;
            building=f.GetProperty("BuildingId").GetString()??"";instant=f.GetProperty("Seckill").GetBoolean();
            // Low units, spotlight extras and piety belong to other modes; not admitted.
            if(f.TryGetProperty("LowUnitList",out var low) && low.GetArrayLength()>0)return false;
            if(f.TryGetProperty("Extra",out var extra) && extra.GetArrayLength()>0)return false;
            if(f.TryGetProperty("UsePiety",out var piety) && piety.GetBoolean())return false;
            if(!f.TryGetProperty("List",out var list))return false;
            foreach(var unit in list.EnumerateArray())units.Add(new(unit.GetProperty("UnitId").GetInt32(),unit.GetProperty("Count").GetInt64()));
            return building.Length>0;
        }
        catch(Exception e) when(e is JsonException or InvalidOperationException or KeyNotFoundException or FormatException or OverflowException){return false;}
    }

    // ApiSpeedupReq Type 4: parsed like the building path (single item or Items list).
    public (byte[]? Denial,LocalHealResult? Result) Speedup(VersionedProtocolAdapter.GatewayFrame request,INativeGameStore? actor,string key)
    {
        byte[] Deny(int code)=>protocol.Frame("ApiCommAck",new Dictionary<string,object?>{["Api"]=102,["Code"]=code});
        if(!store.SpeedupItemsEnabled)return(Deny(8),null);
        var owner=Owner(actor);
        if(!request.PayloadFullyKnown || request.PayloadHasDuplicateScalars || request.Fields is null || !TryParseSpeedup(request.Fields,out var target,out var items))return(Deny(4),null);
        var result=store.Speedup(owner.Account,owner.Character,target,key,items);
        return result.Success?(null,result):(Deny(result.Code),result);
    }
    internal static bool TryParseSpeedup(IReadOnlyDictionary<string,object?> fields,out string target,out (int Id,long Count)[] parsed)
    {
        target="";parsed=[];var items=new List<(int Id,long Count)>();
        try
        {
            using var json=JsonDocument.Parse(JsonSerializer.Serialize(fields));var f=json.RootElement;
            if(f.EnumerateObject().Any(p=>p.Name is not ("Type" or "Target" or "ItemId" or "ItemCnt" or "Items")) || f.GetProperty("Type").GetInt32()!=4)return false;
            target=f.GetProperty("Target").GetString()??"";
            var id=f.GetProperty("ItemId").GetInt32();var count=f.GetProperty("ItemCnt").GetInt64();
            if(f.TryGetProperty("Items",out var list) && list.GetArrayLength()>0)
            {
                if(id!=0 || count!=0)return false;
                foreach(var row in list.EnumerateArray())items.Add((row.GetProperty("ItemId").GetInt32(),row.GetProperty("ItemCnt").GetInt64()));
            }
            else items.Add((id,count));
            if(string.IsNullOrWhiteSpace(target) || items.Count>24 || items.Any(i=>i.Id<=0 || i.Count<=0) || items.Select(i=>i.Id).Distinct().Count()!=items.Count)return false;
            parsed=items.ToArray();return true;
        }
        catch(Exception e) when(e is JsonException or InvalidOperationException or KeyNotFoundException or OverflowException or FormatException){return false;}
    }
}