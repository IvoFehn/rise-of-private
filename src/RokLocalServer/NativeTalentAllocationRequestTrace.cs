using System.Security.Cryptography;
using System.Text.Json;

// Optional observation of the authenticated native 375 request only. This
// diagnostic has no authority over dispatch, replies, or persisted state.
public sealed class NativeTalentAllocationRequestTrace(ILogger logger)
{
    private readonly string? _directory=Environment.GetEnvironmentVariable("ROK_NATIVE_TALENT_TRACE_DIRECTORY");
    private readonly string _connection=Guid.NewGuid().ToString("N");
    private int _ordinal;

    public void Record(VersionedProtocolAdapter.GatewayFrame request,long? player,byte[]? isolatedFrame)
    {
        if(string.IsNullOrEmpty(_directory) || player is null || request.ApiId!=375 ||
            request.ApiName!="ApiHeroUpgradeTalentReq")return;
        try
        {
            var safe=new Dictionary<string,object?>();
            var shape=request.PayloadFullyKnown && !request.PayloadHasDuplicateScalars && request.Fields is not null &&
                request.Fields.Keys.All(k=>k is "Id" or "TalentId" or "PageIdx" or "AsId" or "PlyId");
            foreach(var key in new[]{"Id","TalentId"})
                if(request.Fields?.GetValueOrDefault(key) is int value)safe[key]=value;else shape=false;
            if(request.Fields?.TryGetValue("PageIdx",out var page)==true)
                if(page is int value)safe["PageIdx"]=value;else shape=false;
            foreach(var key in new[]{"AsId","PlyId"})
                if(request.Fields?.TryGetValue(key,out var optional)==true)
                    if(optional is long value)safe[key]=value;else shape=false;
            // A container parent may carry unrelated data. Only an isolated
            // direct 375 gets a hash; raw request bytes are never persisted.
            var hash=shape && isolatedFrame is not null
                ? Convert.ToHexString(SHA256.HashData(isolatedFrame)).ToLowerInvariant():null;
            var ordinal=checked(++_ordinal);
            Directory.CreateDirectory(Path.GetFullPath(_directory));
            var path=Path.Combine(_directory,$"{_connection}-{ordinal}.json");
            using var output=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.Read);
            JsonSerializer.Serialize(output,new
            {
                recorded=true,researchOnly=true,requestOnly=true,
                processId=Environment.ProcessId,utcMs=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                connection=_connection,ordinal,playerId=player,apiId=request.ApiId,apiName=request.ApiName,
                fields=safe,completeKnownShape=shape,isolatedDirectFrame=hash is not null,
                isolatedFrameLength=hash is null?(int?)null:isolatedFrame!.Length,isolatedFrameSha256=hash
            },new JsonSerializerOptions{WriteIndented=true});
        }
        catch(Exception error){logger.LogWarning("Owned talent diagnostic unavailable: {ErrorType}",error.GetType().Name);}
    }
}
