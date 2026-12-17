using System.Collections;

// Own rule local-alliance-territory-v1: protocol side of the alliance fortress/flags (AllianceBuildHandler
// protos 50-57, UIObjectMapUIAllianceBuildHandler 27, UIObjectAllianceFlagConstructMainPage 12/20).
// Shapes follow the 1.1.12.20 descriptor; see docs/local-rules/alliance-territory.md.
public sealed partial class LocalAllianceWire
{
    private static readonly HashSet<string> TerritoryApis=new(StringComparer.Ordinal)
    {
        "ApiMapBuildCheckReq","ApiBuildAllianceBuildingReq","ApiAllianceBuildingListReq","ApiTerritoryFlagListReq","ApiAsMineListReq",
        "ApiStrongholdListReq","ApiRemoveAllianceBuildingReq","ApiCancelRemoveAllianceBuildingReq","ApiAllianceBuildingDetailReq",
        "ApiTerritoryOutlineListReq", // strategic view borders (before the dispatcher's empty list)
        "ApiWorldAsBuildingListReq" // strategic view building icons (before the endgame wire's empty list)
    };
    private bool HandlesTerritory(string api)=>store.Rules.Territory is not null && TerritoryApis.Contains(api);
    // Quit/disband change the territory of the whole kingdom (own sole-owner quit disbands).
    private static int TerritoryAfter(int code)
    {
        if(code==LocalAllianceCodes.Ok)LocalAllianceStore.TerritoryChanged?.Invoke();
        return code;
    }
    private static (double X,double Y)? Point(IReadOnlyDictionary<string,object?>? f)=>f?.GetValueOrDefault("Pos") is IReadOnlyDictionary<string,object?> p &&
        p.GetValueOrDefault("X") is { } x and not string && p.GetValueOrDefault("Y") is { } y and not string &&
        double.IsFinite(Convert.ToDouble(x)) && double.IsFinite(Convert.ToDouble(y))?(Convert.ToDouble(x),Convert.ToDouble(y)):null;

    private byte[]? TerritoryReply(VersionedProtocolAdapter.GatewayFrame request,(long Account,long Character) owner)
    {
        if(request.ApiName is not {} api || !HandlesTerritory(api))return null;
        var f=request.Fields;var (account,me)=owner;var now=store.Now;
        switch(api)
        {
            case "ApiMapBuildCheckReq":
            {
                // UIObjectMapUIAllianceBuildHandler 27/0: Code OK = can build, else LC_ERROR_NETWORK_ERROR_<Code>.
                if(Point(f) is not { } p)return Ack(request,LocalAllianceCodes.BadParam);
                return Ack(request,store.CheckBuild(account,me,(int)L(f,"Type"),(int)L(f,"No"),p.X,p.Y).Code);
            }
            case "ApiBuildAllianceBuildingReq":
            {
                if(Point(f) is not { } p)return Ack(request,LocalAllianceCodes.BadParam);
                var r=store.Build(account,me,(int)L(f,"Type"),(int)L(f,"No"),p.X,p.Y);
                // AllianceBuildHandler 55/0 reads CharId (BuildCharId) and resets the territory page timer.
                return r.Code!=LocalAllianceCodes.Ok?Ack(request,r.Code):protocol.Frame("ApiBuildAllianceBuildingAck",new Dictionary<string,object?>{["CharId"]=r.Id});
            }
            case "ApiAllianceBuildingListReq":
            {
                // AllianceBuildHandler 50/0: FlagNum, VeinNum, FortressNum, SubFortressNum, FlagTotalNum, BuildingList, BuildingCnts.
                var alliance=store.AllianceOf(me);
                var all=alliance==0?[]:store.AllianceBuildings(alliance);
                var flags=all.Where(b=>b.Type==LocalAllianceTerritoryRules.Flag).ToArray();
                return protocol.Frame("ApiAllianceBuildingListAck",new Dictionary<string,object?>
                {
                    ["FlagNum"]=flags.Length,["VeinNum"]=0,["VeinResSpeed"]=Array.Empty<object>(),
                    ["BuildingList"]=all.Where(b=>b.Type!=LocalAllianceTerritoryRules.Flag).Select(b=>(object)store.BuildingInfo(b,now)).ToArray(),
                    ["FortressNum"]=all.Count(b=>b.Type==LocalAllianceTerritoryRules.Fortress),["SubFortressNum"]=0,["FlagTotalNum"]=flags.Count(b=>b.Done),
                    ["BuildingCnts"]=all.GroupBy(b=>b.Type).OrderBy(g=>g.Key).Select(g=>(object)new Dictionary<string,object?>{["Type"]=g.Key,["Cnt"]=g.Count()}).ToArray()
                });
            }
            case "ApiTerritoryFlagListReq":
            {
                var alliance=store.AllianceOf(me);
                var flags=alliance==0?[]:store.AllianceBuildings(alliance).Where(b=>b.Type==LocalAllianceTerritoryRules.Flag);
                return protocol.Frame("ApiTerritoryFlagListAck",new Dictionary<string,object?>{["List"]=flags.Select(b=>(object)store.BuildingInfo(b,now)).ToArray()});
            }
            // StrategicMapHandler proto 7 (strategic view): icons of all alliance buildings of the kingdom.
            case "ApiWorldAsBuildingListReq":return protocol.Frame("ApiWorldAsBuildingListAck",new Dictionary<string,object?>{["Buildings"]=store.StrategicBuildings().Cast<object>().ToArray()});
            case "ApiTerritoryOutlineListReq":return protocol.Frame("ApiTerritoryOutlineListAck",new Dictionary<string,object?>{["List"]=store.TerritoryOutlines()});
            case "ApiAsMineListReq":return protocol.Frame("ApiAsMineListAck",new Dictionary<string,object?>{["List"]=Array.Empty<object>()}); // no resource centres
            case "ApiStrongholdListReq":return protocol.Frame("ApiStrongholdListAck",new Dictionary<string,object?>{["List"]=Array.Empty<object>(),["HistoryList"]=Array.Empty<object>()});
            case "ApiRemoveAllianceBuildingReq":return Ack(request,store.Remove(account,me,L(f,"CharId")).Code); // 56/0/0 reads Code
            case "ApiCancelRemoveAllianceBuildingReq":return Ack(request,store.CancelRemove(account,me,L(f,"CharId")).Code); // 57/0 reads Code
            case "ApiAllianceBuildingDetailReq":
            {
                // UIObjectAllianceFlagConstructMainPage 12/0: Building, TroopLimit, MarchLimit, No, FundDayGet, FundLimit,
                // RemUnitTypeList, Troops[].Troop/StartTime/FundSpeed/..., Marchs, ReserveMarchs.
                var id=L(f,"CharId");
                var b=store.Building(id);
                if(b is null || b.State=="removed")return Ack(request,LocalAllianceTerritoryRules.CodeNoFound);
                var map=store.MapBuilding(id)!;var troops=store.Troops(id);var config=store.Rules.Territory!.ById[b.ConfigId];
                return protocol.Frame("ApiAllianceBuildingDetailAck",new Dictionary<string,object?>
                {
                    ["Building"]=map,["Marchs"]=troops.Marchs,["TroopLimit"]=config.ArmyLimit,["MarchLimit"]=config.MarchLimit,["No"]=b.Num,
                    ["Troops"]=troops.Troops,["FundLimit"]=0d,["FundDayGet"]=0d,["RemUnitTypeList"]=store.RemUnits(id)?.Cast<object>().ToArray()??Array.Empty<object>(),
                    ["ReserveMarchs"]=Array.Empty<object>()
                });
            }
        }
        return null;
    }

    private byte[] TerritoryFrame(LocalAllianceEvent e,long me)
    {
        if(store.Rules.Territory is null || store.AllianceOf(me)!=e.Alliance)return [];
        var b=store.Building(e.Subject);if(b is null)return [];
        var now=store.Now;
        // AllianceBuildHandler 74 (update: insert/replace by CharId) and 75 (disappear: remove by CharId).
        return e.Kind switch
        {
            "territory_building" when b.State!="removed"=>protocol.Frame("ApiAllianceBuildingListUpdateNtf",store.BuildingInfo(b,now)),
            "territory_removed"=>protocol.Frame("ApiAllianceBuildingListDisappearNtf",store.BuildingInfo(b,now)),
            _=>[]
        };
    }
}
