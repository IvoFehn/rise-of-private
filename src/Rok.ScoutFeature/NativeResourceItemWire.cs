using System.Globalization;
using System.Text.Json;
using Rok.CityUpgradeV286;

public sealed class NativeResourceItemWire(VersionedProtocolAdapter protocol,CityUpgradeStore cities)
{
    public byte[] Ack(int api,int code)=>api is 100 or 7993
        ?protocol.Frame("ApiCommAck",new Dictionary<string,object?>{["Api"]=api,["Code"]=code})
        :throw new InvalidDataException("Unknown resource use API");
    public byte[] Resources(NativeResourceBalance[] balances)
    {
        if(balances.Length is <1 or >4 || balances.Any(r=>r.Type is <1 or >4 || r.Value<0) ||
           balances.Select(r=>r.Type).Distinct().Count()!=balances.Length)throw new InvalidDataException("Exact absolute resource balances required");
        return protocol.Frame("ApiResourceNtf",new Dictionary<string,object?>{["Res"]=balances.OrderBy(r=>r.Type)
            .Select(r=>(object)new Dictionary<string,object?>{["Type"]=r.Type,["Value"]=r.Value}).ToArray()});
    }
    public (byte[]? Denial,NativeResourceUseResult? Result) Execute(VersionedProtocolAdapter.GatewayFrame request,INativeGameStore? actor,string key)
    {
        var api=request.ApiId;
        if(api is not (100 or 7993))throw new InvalidDataException("Unknown resource use API");
        if(!cities.ResourceItemsEnabled)return(Ack(api,8),null);
        if(actor is not PostgresNativeGameStore || !long.TryParse(actor.AppUid,out var account) || actor.PlayerId<=1_000_000)
            throw new UnauthorizedAccessException("Authenticated original resource actor required");
        (int Id,long Count)[] selected;
        try
        {
            if(!request.PayloadFullyKnown || request.PayloadHasDuplicateScalars || request.Fields is null)throw new InvalidDataException();
            using var json=JsonDocument.Parse(JsonSerializer.Serialize(request.Fields));var f=json.RootElement;
            if(api==100)
            {
                if(!f.EnumerateObject().Select(p=>p.Name).Order().SequenceEqual(new[]{"Cnt","Id"}))throw new InvalidDataException();
                selected=[(f.GetProperty("Id").GetInt32(),f.GetProperty("Cnt").GetInt64())];
            }
            else
            {
                if(!f.EnumerateObject().Select(p=>p.Name).SequenceEqual(new[]{"Items"}))throw new InvalidDataException();
                selected=f.GetProperty("Items").EnumerateArray().Select(item=>
                {
                    // Ordinary OneKeyUseResItems sets only ItemId (decimal string) and ItemCnt.
                    // Type/SubType belong to choice boxes, outside this sourced family.
                    if(!item.EnumerateObject().Select(p=>p.Name).Order().SequenceEqual(new[]{"ItemCnt","ItemId"}))throw new InvalidDataException();
                    var text=item.GetProperty("ItemId").GetString();
                    if(!int.TryParse(text,NumberStyles.None,CultureInfo.InvariantCulture,out var id) ||
                       text!=id.ToString(CultureInfo.InvariantCulture))throw new InvalidDataException();
                    return(id,item.GetProperty("ItemCnt").GetInt64());
                }).ToArray();
            }
            if(selected.Length is <1 or >24 || selected.Any(i=>i.Id<=0 || i.Count<=0) ||
               selected.Select(i=>i.Id).Distinct().Count()!=selected.Length)throw new InvalidDataException();
        }
        catch(Exception e) when(e is InvalidDataException or JsonException or InvalidOperationException or KeyNotFoundException or OverflowException or FormatException)
        {return(Ack(api,4),null);}
        var result=cities.UseResourceItems(account,checked(actor.PlayerId-1_000_000),api,selected,key);
        return result.Success?(null,result):(Ack(api,8),result); // Local admission denial; original codes unverified.
    }
}
