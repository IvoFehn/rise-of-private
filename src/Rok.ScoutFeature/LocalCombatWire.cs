using Rok.Persistence;

// Gateway side of local-combat-v1: 1178 barbarian search, 8030 PVE info (action
// points, unlocked barbarian level), 907 AP purchase (not offered) and the report
// APIs 409-419. Attacks themselves are marches (LocalMarchWire 1012/1007).
public sealed class LocalCombatWire(LocalMarchService service)
{
    private VersionedProtocolAdapter P=>service.Protocol;
    public LocalMarchService Service=>service;
    public static bool Handles(int api)=>api is 1178 or 8030 or 907 or (>=409 and <=419 and not 414);
    private byte[] Ack(int api,int code)=>P.Frame("ApiCommAck",new Dictionary<string,object?>{["Api"]=api,["Code"]=code});

    public byte[] Handle(VersionedProtocolAdapter.GatewayFrame frame,long account,long character)
    {
        var f=frame.Fields??new Dictionary<string,object?>();
        switch(frame.ApiId)
        {
            case 8030:
                // PveHandler.PVEInfoReq: the callback reads CommAck.Code; the state is the 8031 notification.
                return P.Frame("ApiPVEInfoNtf",service.PveInfoFields(service.PveInfo(character))).Concat(new LocalWorldPveWire(service).CostNtf(character)).Concat(Ack(8030,LocalMarchService.Ok)).ToArray();
            case 907:
                // ApiBuyPveAPReq: local-world-pve-v1 (worldPve.apPurchase); without the rule refused with 8 as before.
                return LocalWorldPveSettings.Current?.ApPurchase is null?Ack(907,LocalMarchService.Forbidden):new LocalWorldPveWire(service).BuyAp(f,character);
            case 1178:
            {
                var type=f.GetValueOrDefault("NpcType") is int t?t:0;var level=f.GetValueOrDefault("Level") is int l?l:0;
                // RssSearchHandler.HandlePointsAfterSearch reads List[].Pos/CharId; an empty list shows "nothing nearby".
                var list=type==LocalCombatRules.NpcBar && level>0?service.SearchBarbarians(character,level).Select(b=>(b.X,b.Y,b.Id)).ToArray():
                    // local-pvp-v1: barbarian forts (NpcBType NpcBarFort 2).
                    type==LocalPvpRules.NpcBarFort && level>0?service.SearchForts(character,level).Select(f=>(f.X,f.Y,f.Id)).ToArray():[];
                return P.Frame("ApiSearchNPCAck",new Dictionary<string,object?>
                {
                    ["List"]=list.Select(b=>(object)new Dictionary<string,object?>{["Pos"]=LocalMarchService.Pos(b.X,b.Y),["CharId"]=b.Id}).ToArray(),
                    ["NpcType"]=type,["Level"]=level
                });
            }
            case 413:
                // BattleReport.ls 36/0/0: Data without Result shows "no records" (no tick log is kept).
                return P.Frame("ApiReportAck",new Dictionary<string,object?>{["Data"]="{}"u8.ToArray()});
            case 419 when new LocalWorldPveWire(service).ReportStat(f,character) is { } stat:
                return stat; // local-world-pve-v1 (worldPve.reportStats): ApiReportL1StatReq statistics page
            default:
                // 409-412, 415-419 (shared/statistics/buff details): the callbacks return early on a CommAck.
                return Ack(frame.ApiId,LocalMarchService.Ok);
        }
    }
}
