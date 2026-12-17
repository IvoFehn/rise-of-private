// fix/player-info-alliance: player profile (ApiPlayerInfoReq 110) of ANOTHER character.
// The legacy dispatcher answers every 110 with the requester's own city. The original client
// (PlayerInfoHandler.ls proto 6 OnFetchPlayerInfoAck) files the reply under Player.PlayerId and
// dispatches EVENT_PLAYER_INFO_DATA_FETCHED only for a waiting request with that same id, so the
// profile of the requested player (alliance member popup "INFORMATIONEN", city popup) never arrived
// and the requester's own data was refreshed instead. Only the Ack is sent here: no city, resource or
// troop notifications of a foreign city. Kills/statistics are not kept per character yet (zero, own rule).
public sealed partial class LocalAllianceWire
{
    public static long CharacterOf(VersionedProtocolAdapter.GatewayFrame request)=>Character(L(request.Fields,"PlayerId"));
    public byte[]? ForeignPlayerInfo(VersionedProtocolAdapter.GatewayFrame request,long me,Func<long,long,Rok.PowerV131.PowerSnapshot>? power=null)
    {
        if(request.ApiName!="ApiPlayerInfoReq")return null;
        var target=Character(L(request.Fields,"PlayerId"));
        if(target==0 || target==me || store.Player(target) is not { } p)return null;
        Rok.PowerV131.PowerSnapshot? snapshot=null;
        try{snapshot=power?.Invoke(p.Account,target);}
        catch(Exception error) when(error is InvalidDataException or InvalidOperationException or Npgsql.NpgsqlException){snapshot=null;}
        var total=snapshot?.Total??p.Power;
        var basic=Basic(p);basic["Power"]=total;
        var fields=new Dictionary<string,object?>
        {
            ["Player"]=basic,
            ["Power"]=new Dictionary<string,object?>
            {
                ["TroopPower"]=snapshot?.TroopPower??total,["TechniquePower"]=snapshot?.TechniquePower??0L,
                ["BuildingPower"]=snapshot?.BuildingPower??0L,["HeroPower"]=snapshot?.HeroPower??0L
            },
            ["Fight"]=new Dictionary<string,object?>
            {
                ["UnitKill"]=0L,["UnitLost"]=0L,["UnitHealing"]=0L,["FightLose"]=0L,["FightWin"]=0L,
                ["PowerPeak"]=Math.Max(snapshot?.Peak??0L,total),["ScoutTimes"]=0L,["UnitKillScore"]=0L
            },
            ["Res"]=new Dictionary<string,object?>{["RssAll"]=0L,["ResTrade"]=0L,["AsHelp"]=(long)store.HelpsGivenTotal(target)}
        };
        if(p.Alliance!=0 && store.Alliance(p.Alliance) is { } alliance)fields["Alliance"]=AllianceBasic(alliance);
        return protocol.Frame("ApiPlayerInfoAck",fields);
    }

    // PlayerInfoAck.Alliance (AllianceBasic): PlayerInfoHandler proto 6 keeps it when Alliance.Id ~= 0.
    private Dictionary<string,object?> AllianceBasic(LocalAllianceView alliance)=>new()
    {
        ["Id"]=alliance.Id,["Name"]=alliance.Name,["Abbr"]=alliance.Abbr,["Logo"]=alliance.Logo,["Lang"]=alliance.Lang,
        ["Owner"]=Wire(alliance.Owner),["OwnerName"]=store.Player(alliance.Owner)?.Name??"",["Power"]=store.AlliancePower(alliance.Id)
    };
}
