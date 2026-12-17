using System.Text.Json;
using Rok.CityUpgradeV286;

// Wire for local-speedup-v1 (docs/local-rules/speedups.md). Handles only what
// the own rules admit; everything else stays with the previous handlers.
public sealed class LocalSpeedupWire(VersionedProtocolAdapter protocol,CityUpgradeStore cities)
{
    public static LocalSpeedupPolicy? Policy=>LocalSpeedupPolicy.Current;
    public byte[] Ack(int api,int code)=>protocol.Frame("ApiCommAck",new Dictionary<string,object?>{["Api"]=api,["Code"]=code});
    private static (long Account,long Character) Owner(INativeGameStore? actor)
    {
        if(actor is not PostgresNativeGameStore || !long.TryParse(actor.AppUid,out var account) || account<=0 || actor.PlayerId<=1_000_000)
            throw new UnauthorizedAccessException("Authenticated local speedup actor required");
        return(account,checked(actor.PlayerId-1_000_000));
    }
    public static string StoredBuilding(string wire)=>wire=="local-town-center"?"1":wire;
    // Original error codes (ErrorCode enum of the 1.1.12.20 schema).
    public static int Code(string reason)=>reason switch
    {
        "insufficient-gems" or "insufficient-items-or-unknown-expiry"=>110, // GsResNotEnough
        "invalid-request"=>4,                                               // BadParam
        _=>8                                                                // ApiForbid
    };
    public byte[] Resources(INativeGameStore? actor)
        =>protocol.Frame("ApiResourceNtf",LocalLostLandResources.WithBalances(((PostgresNativeGameStore)actor!).BuildingResources(Owner(actor).Character.ToString(System.Globalization.CultureInfo.InvariantCulture)),Owner(actor).Character));

    // API 102. Returns null when the request belongs to the original building
    // speedup path (running city upgrade) or the own rules are off.
    public sealed record SpeedupRequest(int Type,string Target,(int Id,long Count)[] Items);
    public static SpeedupRequest? ParseSpeedup(VersionedProtocolAdapter.GatewayFrame request)
    {
        try
        {
            if(request.ApiId!=102 || !request.PayloadFullyKnown || request.PayloadHasDuplicateScalars || request.Fields is null)return null;
            using var json=JsonDocument.Parse(JsonSerializer.Serialize(request.Fields));var f=json.RootElement;
            var names=f.EnumerateObject().Select(p=>p.Name).ToArray();
            if(names.Any(n=>n is not ("Type" or "Target" or "ItemId" or "ItemCnt" or "Items")))return null;
            var type=f.GetProperty("Type").GetInt32();var target=f.GetProperty("Target").GetString()??"";
            var id=f.GetProperty("ItemId").GetInt32();var count=f.GetProperty("ItemCnt").GetInt64();
            var items=new List<(int,long)>();
            if(f.TryGetProperty("Items",out var list) && list.GetArrayLength()>0)
            {
                if(id!=0 || count!=0)return null;
                foreach(var row in list.EnumerateArray())items.Add((row.GetProperty("ItemId").GetInt32(),row.GetProperty("ItemCnt").GetInt64()));
            }
            else items.Add((id,count));
            if(string.IsNullOrWhiteSpace(target) || target.Length>128 || items.Count>24 || items.Any(i=>i.Item1<=0 || i.Item2<=0) ||
               items.Select(i=>i.Item1).Distinct().Count()!=items.Count)return null;
            return new(type,target,items.ToArray());
        }
        catch(Exception e) when(e is JsonException or InvalidOperationException or KeyNotFoundException or FormatException or OverflowException){return null;}
    }
    // Target of an own-rule item speedup: construction, training or research.
    public string? SpeedupTarget(SpeedupRequest? request,INativeGameStore? actor)
    {
        var p=Policy;if(p is null || request is null)return null;
        var owner=Owner(actor);
        return request.Type switch
        {
            1 when p.BuildingItems && cities.BuildingTarget(owner.Account,owner.Character,StoredBuilding(request.Target))=="construction"=>"construction",
            2 when p.TrainingItems=>"training",
            3 when p.ResearchItems=>"research",
            _=>null
        };
    }
    public (byte[]? Denial,LocalSpeedupResult? Result) Items(SpeedupRequest request,string target,INativeGameStore? actor,string key)
    {
        var owner=Owner(actor);
        var result=cities.LocalItemSpeedup(owner.Account,owner.Character,target,target=="construction"?StoredBuilding(request.Target):request.Target,key,request.Items);
        return result.Success?(null,result):(Ack(102,Code(result.Reason)),result);
    }

    // API 212 / 304 / 256: gem completion of a running job.
    public static string? GemTarget(VersionedProtocolAdapter.GatewayFrame request,out string? id)
    {
        id=null;var p=Policy;
        if(p is null || !request.PayloadFullyKnown || request.PayloadHasDuplicateScalars || request.Fields is not {} f)return null;
        (string? target,string field)=request.ApiName switch
        {
            "ApiSeckillBuildingReq"=>(p.SeckillRunning?"building":null,"Id"),
            "ApiTrainingSeckillReq"=>(p.SeckillTraining?"training":null,"buildingId"),
            "ApiTechniqueSeckillReq"=>(p.SeckillResearch?"research":null,"Id"),
            _=>((string?)null,"")
        };
        if(target is null || f.Count!=1 || f.GetValueOrDefault(field) is not string value || string.IsNullOrWhiteSpace(value) || value.Length>128)return null;
        id=value;return target;
    }
    public LocalSpeedupResult Gems(string target,string id,INativeGameStore? actor,string key)
    {
        var owner=Owner(actor);
        if(target=="building")
        {
            var stored=StoredBuilding(id);
            target=cities.BuildingTarget(owner.Account,owner.Character,stored)??"none";
            if(target=="none")return new(false,"no-owned-running-job");
            id=stored;
        }
        return cities.LocalGemComplete(owner.Account,owner.Character,target,id,key);
    }

    // API 208: cancel a running upgrade or new construction.
    public byte[]? Cancel(VersionedProtocolAdapter.GatewayFrame request,INativeGameStore? actor,string key)
    {
        if(Policy is not {CancelBuilding:true} || request.ApiName!="ApiCancelBuildingProgReq")return null;
        if(!request.PayloadFullyKnown || request.PayloadHasDuplicateScalars || request.Fields is not {} f || f.Count!=1 || f.GetValueOrDefault("Id") is not string id || id.Length is 0 or >128)
            return Ack(request.ApiId,4);
        var owner=Owner(actor);
        var result=cities.LocalCancelBuilding(owner.Account,owner.Character,StoredBuilding(id),key);
        if(!result.Success)return Ack(request.ApiId,Code(result.Reason));
        // Upgrade: back to the completed level. New construction: the building
        // no longer exists (original BuildingState.NoExist = 4).
        var info=new Dictionary<string,object?>
        {
            ["Id"]=id,["Type"]=result.Type,["Pos"]=new Dictionary<string,object?>{["X"]=result.X,["Y"]=result.Y},
            ["Level"]=result.Level,["State"]=result.Target=="city"?1:4,["EndTime"]=0L,["CostTime"]=0L
        };
        return protocol.Frame("ApiCancelBuildingProgAck",info).Concat(Resources(actor)).ToArray();
    }

    // API 300 / 252 with Seckill=true: start normally, then complete with gems.
    public static bool IsInstantStart(VersionedProtocolAdapter.GatewayFrame request)
        =>Policy is {} p && request.Fields is {} f && f.GetValueOrDefault("Seckill") is true && f.GetValueOrDefault("Discount") is not true &&
          (request.ApiName is "ApiTrainingBeginReq" or "ApiPromoteBeginReq" && p.SeckillTraining || request.ApiName=="ApiTechniqueUpgradeReq" && p.SeckillResearch);
    // The same request with Seckill=false for the existing start handler.
    public VersionedProtocolAdapter.GatewayFrame WithoutSeckill(VersionedProtocolAdapter.GatewayFrame request)
    {
        var fields=request.Fields!.ToDictionary(p=>p.Key,p=>p.Value);fields["Seckill"]=false;
        var bytes=protocol.Frame(request.ApiName!,fields);
        if(!protocol.TryDecodeFrame(bytes,out var frame,out var used) || frame is null || used!=bytes.Length)throw new InvalidDataException("Instant start re-encoding failed");
        return frame;
    }
    // Promotion (310, local-troops-v1) completes like a training job of its building.
    public static bool IsTrainingStart(VersionedProtocolAdapter.GatewayFrame request)=>request.ApiName is "ApiTrainingBeginReq" or "ApiPromoteBeginReq";
    public static string InstantTarget(VersionedProtocolAdapter.GatewayFrame request)=>IsTrainingStart(request)?"training":"research";
    public static string InstantId(VersionedProtocolAdapter.GatewayFrame request)
        =>(IsTrainingStart(request)?request.Fields!.GetValueOrDefault("BuildingId"):request.Fields!.GetValueOrDefault("Id")) as string??"";
    public Dictionary<string,object?>? TechniqueNode(INativeGameStore? actor,string id)
        =>((PostgresNativeGameStore)actor!).TechniqueNodes(Owner(actor).Character.ToString(System.Globalization.CultureInfo.InvariantCulture)).FirstOrDefault(n=>n["Id"] as string==id);
}
