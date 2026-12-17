using System.Text.Json;
using Rok.CityUpgradeV286;
public sealed class NativeBuildingSpeedupWire(VersionedProtocolAdapter protocol,CityUpgradeStore cities)
{
    public byte[] Ack(int code)=>protocol.Frame("ApiCommAck",new Dictionary<string,object?>{["Api"]=102,["Code"]=code});
    public (byte[]? Denial,NativeBuildingSpeedupResult? Result) Execute(VersionedProtocolAdapter.GatewayFrame request,INativeGameStore? actor,string key)
    {
        if(!cities.SpeedupsEnabled)return(Ack(8),null);
        if(actor is not PostgresNativeGameStore || !long.TryParse(actor.AppUid,out var account) || actor.PlayerId<=1_000_000)
            throw new UnauthorizedAccessException("Authenticated original speedup actor required");
        string target;List<(int Id,long Count)> items=[];
        try
        {
            if(request.ApiId!=102 || !request.PayloadFullyKnown || request.PayloadHasDuplicateScalars || request.Fields is null)throw new InvalidDataException();
            using var json=JsonDocument.Parse(JsonSerializer.Serialize(request.Fields));var f=json.RootElement;
            var names=f.EnumerateObject().Select(p=>p.Name).ToArray();
            if(names.Any(n=>n is not ("Type" or "Target" or "ItemId" or "ItemCnt" or "Items")) || names.Distinct().Count()!=names.Length ||
               f.GetProperty("Type").GetInt32()!=1)throw new InvalidDataException();
            target=f.GetProperty("Target").GetString()??throw new InvalidDataException();
            var id=f.GetProperty("ItemId").GetInt32();var count=f.GetProperty("ItemCnt").GetInt64();
            if(string.IsNullOrWhiteSpace(target) || target=="1")throw new InvalidDataException();
            if(f.TryGetProperty("Items",out var list) && list.GetArrayLength()>0)
            {
                if(id!=0 || count!=0)throw new InvalidDataException();
                foreach(var row in list.EnumerateArray())
                {
                    if(!row.EnumerateObject().Select(p=>p.Name).Order().SequenceEqual(new[]{"ItemCnt","ItemId"}))throw new InvalidDataException();
                    items.Add((row.GetProperty("ItemId").GetInt32(),row.GetProperty("ItemCnt").GetInt64()));
                }
            }
            else items.Add((id,count));
            if(items.Count>24 || items.Any(i=>i.Id<=0 || i.Count<=0) || items.Select(i=>i.Id).Distinct().Count()!=items.Count)throw new InvalidDataException();
        }
        catch(Exception e) when(e is InvalidDataException or JsonException or InvalidOperationException or KeyNotFoundException or OverflowException or FormatException)
        {return(Ack(4),null);}
        var result=cities.Speedup(account,checked(actor.PlayerId-1_000_000),target=="local-town-center"?"1":target,key,items.ToArray());
        // ApiForbid is explicitly the local admission boundary. Exact original
        // API102 stock/target/overflow denial mappings have not been observed.
        return result.Success?(null,result):(Ack(8),result);
    }
}
