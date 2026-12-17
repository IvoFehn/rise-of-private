using System.Text;

// Own rules local-client-values-v1 / local-foreign-city-v1 (docs/local-rules/client-values.md).
// Original client: KVHandler (8035/8036/8037, 8050/8051/8052) and KVBytesHandler
// (9820/9821/9822) store per-player values, e.g. TutorialMgr_Trigger's finished
// trigger tutorials; CityBuildHandler.FetchBuildingList sends 203 with the viewed PlayerId.
public sealed partial class LocalGatewayDispatcher
{
    // Null: rule off or key not covered; the caller keeps the historical reply.
    private byte[]? ClientValueReply(VersionedProtocolAdapter.GatewayFrame request)
    {
        if(LocalClientRules.Values is not { } settings || store is not PostgresNativeGameStore actor || request.Fields is not { } fields)return null;
        var key=fields.GetValueOrDefault("Key") as string;
        // FTE_STATE stays on its accepted character_values path.
        if(key=="FTE_STATE")return null;
        var valid=key is { Length:>0 } && key.Length<=settings.MaxKeyChars;
        // KVHandler always sends the own PlayerId; a foreign Id is never read or written.
        var own=fields.GetValueOrDefault("Id") is long id && id==NativePlayerId;
        switch(request.ApiName)
        {
            case "ApiSetValueReq":
            {
                var ok=valid && own && fields.GetValueOrDefault("Value") is string text && Encoding.UTF8.GetByteCount(text)<=settings.MaxValueBytes;
                if(ok)actor.SaveClientValue(PostgresNativeGameStore.ClientStringValue,key!,Encoding.UTF8.GetBytes((string)fields["Value"]!));
                return CommonReply(request,ok?SuccessCode:4);
            }
            case "ApiGetValueReq":
            {
                var saved=valid && own?actor.ClientValue(PostgresNativeGameStore.ClientStringValue,key!):null;
                return protocol.Frame("ApiGetValueAck",new Dictionary<string,object?>
                {["Code"]=SuccessCode,["Id"]=fields.GetValueOrDefault("Id")??0L,["Key"]=key??"",["Value"]=saved is null?"":Encoding.UTF8.GetString(saved)});
            }
            case "ApiSetValue2Req" when settings.Values2:
            {
                // KVHandler.DoSave2 waits for the CommAck before its next queued value.
                var ok=valid && own && fields.GetValueOrDefault("Value") is byte[] bytes && bytes.Length<=settings.MaxValueBytes;
                if(ok)actor.SaveClientValue(PostgresNativeGameStore.ClientBytesValue,key!,(byte[])fields["Value"]!);
                return CommonReply(request,ok?SuccessCode:4);
            }
            case "ApiGetValue2Req" when settings.Values2:
            {
                var saved=valid && own?actor.ClientValue(PostgresNativeGameStore.ClientBytesValue,key!):null;
                return protocol.Frame("ApiGetValue2Ack",new Dictionary<string,object?>
                {["Code"]=SuccessCode,["Id"]=fields.GetValueOrDefault("Id")??0L,["Key"]=key??"",["Value"]=saved??Array.Empty<byte>()});
            }
            // BytesKv carries no Id; the session's own character is the owner.
            case "ApiBytesKvSet" when settings.BytesKv:
            {
                if(valid && fields.GetValueOrDefault("value") is byte[] bytes && bytes.Length<=settings.MaxValueBytes)
                    actor.SaveClientValue(PostgresNativeGameStore.ClientBytesKvValue,key!,bytes);
                // KVBytesHandler sends without expectedApi; local-idle-requests-v1 completes it with CommAck(9822,OK).
                return LocalClientRules.Idle is not null?CommonReply(request,SuccessCode):Array.Empty<byte>();
            }
            case "ApiBytesKvGet" when settings.BytesKv:
            {
                var saved=valid?actor.ClientValue(PostgresNativeGameStore.ClientBytesKvValue,key!):null;
                return protocol.Frame("ApiBytesKvAck",new Dictionary<string,object?>{["Key"]=key??"",["value"]=saved??Array.Empty<byte>()});
            }
        }
        return null;
    }

    // True when the request asks for another governor's buildings (rule on).
    public bool IsForeignBuildingRequest(VersionedProtocolAdapter.GatewayFrame request)=>
        LocalClientRules.ForeignCity is not null && store is PostgresNativeGameStore && request.ApiName=="ApiGetBuildingListReq" &&
        request.Fields?.GetValueOrDefault("PlayerId") is long player && player!=NativePlayerId;

    private byte[]? ForeignBuildingListReply(VersionedProtocolAdapter.GatewayFrame request)
    {
        if(!IsForeignBuildingRequest(request))return null;
        var player=(long)request.Fields!["PlayerId"]!;
        var list=((PostgresNativeGameStore)store).ForeignBuildingSnapshot(player);
        if(list is null)return CommonReply(request,4);
        return protocol.Frame("ApiGetBuildingListAck",new Dictionary<string,object?>
        {["PlayerId"]=player,["BuildingSchema"]=ClientBuildingSchema,["MaxProgress"]=1,["List"]=list});
    }
}
