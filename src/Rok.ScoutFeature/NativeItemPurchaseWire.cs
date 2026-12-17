using System.Text.Json;
using Rok.CityUpgradeV286;

public sealed class NativeItemPurchaseWire(VersionedProtocolAdapter protocol,CityUpgradeStore cities)
{
    public byte[] Ack(int code)=>protocol.Frame("ApiCommAck",new Dictionary<string,object?>{["Api"]=101,["Code"]=code});
    public byte[] Resources(long gems)=>gems<0?throw new InvalidDataException("Negative gem notification"):
        protocol.Frame("ApiResourceNtf",new Dictionary<string,object?>{["Res"]=new object[]{
            new Dictionary<string,object?>{["Type"]=5,["Value"]=gems}}});
    public (byte[]? Denial,NativeShopPurchaseResult? Result) Execute(VersionedProtocolAdapter.GatewayFrame request,INativeGameStore? actor,string key)
    {
        if(!cities.ItemPurchasesEnabled)return(Ack(8),null);
        if(actor is not PostgresNativeGameStore || !long.TryParse(actor.AppUid,out var account) || actor.PlayerId<=1_000_000)
            throw new UnauthorizedAccessException("Authenticated original purchase actor required");
        int id;long count;
        try
        {
            if(request.ApiId!=101 || !request.PayloadFullyKnown || request.PayloadHasDuplicateScalars || request.Fields is null)
                throw new InvalidDataException();
            using var json=JsonDocument.Parse(JsonSerializer.Serialize(request.Fields));var f=json.RootElement;
            // Original ItemHandler.BuyItem sets only Id and Cnt. Expire is unverified.
            if(!f.EnumerateObject().Select(p=>p.Name).Order().SequenceEqual(new[]{"Cnt","Id"}))throw new InvalidDataException();
            id=f.GetProperty("Id").GetInt32();count=f.GetProperty("Cnt").GetInt64();
            if(id<=0 || count<=0)throw new InvalidDataException();
        }
        catch(Exception e) when(e is InvalidDataException or JsonException or InvalidOperationException or KeyNotFoundException or OverflowException or FormatException)
        {return(Ack(4),null);}
        var result=cities.BuyItem(account,checked(actor.PlayerId-1_000_000),id,count,key);
        if(result.Success)return(null,result);
        // Original ItemHandler.BuyItem callback [11,0,0], lines 259-267,
        // handles GsResNotEnough by opening GemLacked. Resolve its value from
        // the pinned original schema (110); overflow/expiry mappings remain unknown.
        if(result.Reason=="insufficient-gems")
            return(protocol.Frame("ApiCommAck",new Dictionary<string,object?>
                {["Api"]=101,["Code"]="GsResNotEnough"}),result);
        return(Ack(8),result); // Explicit local admission boundary.
    }
}
