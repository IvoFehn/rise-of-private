using System.Security.Cryptography;
using System.Text.Json;

// Optional, non-authoritative diagnostics. Request capture does not invent an
// outcome. Reply capture is restricted to owned XP state/ack frames; no SDK or
// authentication payload is accepted. Diagnostic faults never alter gameplay.
public sealed class NativeHeroXpRequestTrace(VersionedProtocolAdapter protocol,ILogger logger)
{
    private readonly string? _directory=Environment.GetEnvironmentVariable("ROK_NATIVE_HERO_XP_TRACE_DIRECTORY");
    private readonly string _connection=Guid.NewGuid().ToString("N");
    private int _ordinal;
    public sealed class Ticket(int ordinal,long player,string? frameSha256)
    {
        public int Ordinal {get;}=ordinal;
        public long Player {get;}=player;
        public string? FrameSha256 {get;}=frameSha256;
        internal int ReplyOrdinal;
    }
    public Ticket? Record(VersionedProtocolAdapter.GatewayFrame request,long? player,byte[]? isolatedFrame)
    {
        if(string.IsNullOrEmpty(_directory) || request.ApiId!=391 || request.ApiName!="ApiHeroAddExpReq" || player is null)return null;
        try
        {
            // A malformed391 still receives its original denial. Unknown fields
            // cannot be copied to disk, including their raw encoded bytes.
            var safe=new Dictionary<string,object?>();var shape=true;
            foreach(var key in new[]{"HeroId","ItemId","ItemCnt"})
                if(request.Fields?.GetValueOrDefault(key) is int value)safe[key]=value;else shape=false;
            if(request.Fields?.TryGetValue("Items",out var list)==true)
            {
                if(list is IEnumerable<object?> rows)
                {
                    var items=new List<Dictionary<string,object?>>();
                    foreach(var row in rows)
                    {
                        if(row is Dictionary<string,object?> entry && entry.Count==2 && entry.GetValueOrDefault("ItemId") is int id && entry.GetValueOrDefault("ItemCnt") is int count)
                            items.Add(new(){["ItemId"]=id,["ItemCnt"]=count});
                        else{shape=false;break;}
                    }
                    if(shape)safe["Items"]=items;
                }
                else shape=false;
            }
            shape &= request.PayloadFullyKnown && !request.PayloadHasDuplicateScalars && request.Fields is not null && request.Fields.Keys.All(k=>k is "HeroId" or "ItemId" or "ItemCnt" or "Items");
            var raw=shape?isolatedFrame:null;var hash=raw is null?null:Hash(raw);
            var ordinal=checked(++_ordinal);var ticket=new Ticket(ordinal,player.Value,hash);
            Write($"{_connection}-{ordinal}.json",new
            {
                recorded=true,researchOnly=true,requestOnly=true,protocolVersion=protocol.Version,
                processId=Environment.ProcessId,utcMs=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),connection=_connection,ordinal,
                playerId=player,apiId=request.ApiId,apiName=request.ApiName,fields=safe,
                completeKnownShape=shape,isolatedFrame=raw is not null,frameHex=raw is null?null:Convert.ToHexString(raw),frameSha256=hash
            });
            return ticket;
        }
        catch(Exception error){Fault(error);return null;}
    }
    public byte[]? PrepareReply(Ticket? ticket,byte[] plaintext)
    {
        if(ticket is null)return null;
        try
        {
            if(plaintext.Length is < 1 or > 1048576)throw new InvalidDataException("Bounded XP reply required");
            for(var offset=0;offset<plaintext.Length;)
            {
                if(!protocol.TryDecodeClientFrame(plaintext.AsSpan(offset),out var f,out var used) || used<=0 || f is null || !f.PayloadFullyKnown || f.PayloadHasDuplicateScalars)
                    throw new InvalidDataException("Original XP reply frames required");
                if(f.ApiId is not(365 or 103) && !(f.ApiId==1 && f.Fields?.GetValueOrDefault("Api") is int and 391))
                    throw new InvalidDataException("Only owned XP365/103/391-ack may be captured");
                offset+=used;
            }
            return plaintext.ToArray();
        }
        catch(Exception error){Fault(error);return null;}
    }
    public void RecordReply(Ticket? ticket,byte[]? plaintext,byte[] wire,bool encrypted,string? containerMode,bool completed,Exception? error=null)
    {
        if(ticket is null || plaintext is null || string.IsNullOrEmpty(_directory))return;
        try
        {
            var replyOrdinal=checked(++ticket.ReplyOrdinal);
            Write($"{_connection}-{ticket.Ordinal}.reply-{replyOrdinal}.json",new
            {
                recorded=true,researchOnly=true,responseOnly=true,protocolVersion=protocol.Version,
                processId=Environment.ProcessId,utcMs=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),connection=_connection,ordinal=ticket.Ordinal,replyOrdinal,
                playerId=ticket.Player,requestFrameSha256=ticket.FrameSha256,
                plaintextHex=Convert.ToHexString(plaintext),plaintextSha256=Hash(plaintext),
                wireHex=Convert.ToHexString(wire),wireSha256=Hash(wire),encrypted,containerMode,
                socketWriteCompleted=completed,peerReceivedProven=false,errorType=error?.GetType().Name
            });
        }
        catch(Exception diagnosticError){Fault(diagnosticError);}
    }
    private void Write(string name,object value)
    {
        Directory.CreateDirectory(Path.GetFullPath(_directory!));
        using var output=new FileStream(Path.Combine(_directory!,name),FileMode.CreateNew,FileAccess.Write,FileShare.Read);
        JsonSerializer.Serialize(output,value,new JsonSerializerOptions{WriteIndented=true});
    }
    private static string Hash(byte[] bytes)=>Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    private void Fault(Exception error)=>logger.LogWarning("Owned XP diagnostic unavailable: {ErrorType}",error.GetType().Name);
}
