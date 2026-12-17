public sealed partial class LocalGatewayDispatcher
{
    private byte[]? PendingReply(VersionedProtocolAdapter.GatewayFrame request,NativeCharacterProfile pending)
    {
        if(pending.KingdomId!=_roleServer.ServerId)throw new InvalidOperationException("Pending role has no supported native server metadata");
        return request.ApiName switch
        {
            "ApiHeartBeatReq"=>protocol.Frame("ApiHeartBeatAck",new Dictionary<string,object?>()),
            // Original TutorialMgr.RecordTracking sends API20 with no callback
            // or expected reply (pc87..92). This telemetry is not a completed
            // tutorial step or a reward claim. No state mutation or success.
            "ApiFteStepReq" or "ApiClientLogReq"=>null,
            // Keep-alive and network statistics have no reply message in the original schema.
            "ApiNetworkHeartBeatReq" or "ApiNetStatReportReq" or "ApiCrcReportReq"=>null,
            // Original HeroHandler requests this list while the culture screen
            // opens. The local world has no configured new-culture promotions.
            "ApiCivilizationNewTagReq"=>protocol.Frame("ApiCivilizationNewTagAck",new Dictionary<string,object?>
                {["Tags"]=Array.Empty<object>(),["ServerTime"]=DateTimeOffset.UtcNow.ToUnixTimeSeconds()}),
            "ApiAccCheckPlayerReq"=>protocol.Frame("ApiAccCheckPlayerAck",new Dictionary<string,object?>
                {["HasRole"]=true,["RoleId"]=NativePlayerId,["RoleServerId"]=_roleServer.ServerId,["RoleNeedCivInit"]=true}),
            "ApiAccGetPlayerListReq"=>protocol.Frame("ApiAccGetPlayerListAck",new Dictionary<string,object?>
            {
                ["Result"]="ok",["Code"]=SuccessCode,["Servers"]=new[]{_roleServer.DirectoryRecord()},
                ["Players"]=new[]{new Dictionary<string,object?>
                {["PlayerId"]=NativePlayerId,["ServerId"]=_roleServer.ServerId,["PlayerName"]=pending.Name,["TownCenterLevel"]=0,["AppUid"]=store.AppUid}}
            }),
            "ApiAccLoginPlayerReq"=>protocol.Frame("ApiAccLoginPlayerAck",new Dictionary<string,object?>{["Result"]="ok",["Code"]=SuccessCode}),
            "ApiLoginReq"=>protocol.Frame("ApiLoginAck",new Dictionary<string,object?>
            {
                ["PlayerId"]=NativePlayerId,["ServerId"]=_roleServer.ServerId,["AllianceId"]=0L,
                ["OpenTime"]=_roleServer.OpenTime,["Name"]=pending.Name,["Power"]=0L,["Avatar"]="1",
                ["Civilization"]=0,["OriCivilization"]=0,["Schema"]=0,["CountryId"]=1,["RegionId"]=_roleServer.Region,
                ["OriServerId"]=_roleServer.ServerId,["FactionId"]=0,["SideId"]=0,["RegisterTime"]=pending.CreatedEpoch,
                ["RechargeSum"]=0d,["LastLogin"]=DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                ["ChatEnv"]="{}",["CommunityEnv"]="",["ChatToken"]="",["ChatBiz"]="",["ChatAccesse"]=0,["TownCenterLevel"]=0
            }),
            // API18 expects LoginAck15 after real initialization. Its rules and
            // city creation have not passed their gate; no success is forged.
            _=>CommonReply(request,2)!
        };
    }
}
