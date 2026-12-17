using Rok.Persistence;

// Accessors for the shared world map (local-world-v1). They reuse the verified
// single-player structures; the old 1001/1004 handlers stay untouched and are
// only bypassed when the worldMap switch is enabled.
public sealed partial class LocalGatewayDispatcher
{
    // Historical default spawn (ROK_NATIVE_MAP_SPAWN or 3465/5265), independent of
    // per-character spawns of new-character-v1.
    public static (float X,float Y) LegacyMapSpawn(){var p=DefaultMapPlacement();return(p.X,p.Y);}
    public long WorldPlayerId=>NativePlayerId;
    public int WorldTick=>clock.Tick;

    // Own castle: exact verified MapCastle with registry position and snapshot.
    // Foreign castle: same shape, foreign identity, no garrison details.
    public Dictionary<string,object?> WorldCastle(long charId,double x,double y,WorldCastleSnapshot snapshot,bool own)
    {
        Dictionary<string,object?> castle;
        var playerId=charId; // CastleId == PlayerId == 1_000_000 + characters.id
        if(own)
        {
            var city=store.LoginNative(NativeNickname);
            castle=MapCastle(city);
            if(playerId!=NativePlayerId)throw new UnauthorizedAccessException("Own castle id differs from the bound player");
        }
        else castle=new()
        {
            ["Char"]=new Dictionary<string,object?>(),["PlayerId"]=playerId,
            ["Captain"]=new Dictionary<string,object?>
            {
                ["PlayerId"]=playerId,["PlayerName"]=snapshot.Name,["TroopId"]=0L,["AppUid"]="",
                ["SkillSystem"]=new Dictionary<string,object?>()
            },
            ["GuardTower"]=new Dictionary<string,object?>
            {
                ["HP"]=1000,["HPSpeed"]=0,["Interval"]=1L,["NextUpdateTime"]=0L,["Level"]=1,["TickHP"]=1000
            },
            ["Troop"]=new Dictionary<string,object?>
            {
                ["TroopId"]=0L,["PlayerId"]=playerId,["PlayerName"]=snapshot.Name,["Heros"]=Array.Empty<object>(),
                ["Units"]=Array.Empty<object>(),["TransferLimit"]=0,["TransferMax"]=0,["TransferUpdateTime"]=0L
            },
            ["Durability"]=1000d,["MaxDurability"]=1000d,
            ["HP"]=new Dictionary<string,object?>{["HP"]=1000L,["MaxHP"]=1000L}
        };
        castle["Char"]=new Dictionary<string,object?>
        {
            ["Id"]=charId,["Type"]=3,["Pos"]=new Dictionary<string,object?>{["X"]=(float)x,["Y"]=(float)y},
            ["Radius"]=1f,["Dir"]=new Dictionary<string,object?>{["X"]=0f,["Y"]=1f},["AllianceId"]=0L,["CountryId"]=1
        };
        castle["Name"]=snapshot.Name;
        castle["TownCenterLevel"]=snapshot.HallLevel;
        castle["CityWallLevel"]=snapshot.WallLevel;
        castle["Power"]=snapshot.Power;
        castle["Civilization"]=snapshot.Civilization;
        castle["ShieldEndTime"]=snapshot.ShieldEndSeconds;
        return castle;
    }
    public object[] WorldLegacySquares(){var city=WorldCity();return ActiveSquares(city);}
    public Dictionary<string,object?> WorldLegacyFood(){var city=WorldCity();return MarchFood(city,store.WorldMarch(city.AccountId),store.Army(city.AccountId));}
    public Dictionary<string,object?> WorldDetailTroop()=>CastleUnits(store.Army(store.LoginNative(NativeNickname).AccountId));
    public byte[] WorldActiveMarchIndex()=>ActiveMarchIndexNotification(WorldCity(),onlyIfActive:true);
    public bool WorldHasActiveMarch(){var city=store.LoginNative(NativeNickname);return store.WorldMarch(city.AccountId) is {Completed:false};}
    private CityState WorldCity()
    {
        var city=store.LoginNative(NativeNickname);
        _=store.WorldMarch(city.AccountId);
        return store.City(city.AccountId)!;
    }
}
