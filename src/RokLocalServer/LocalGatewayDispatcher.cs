// Only the local synthetic account is represented. Client credentials and packet bodies
// are never persisted or copied into logs.
public sealed partial class LocalGatewayDispatcher(VersionedProtocolAdapter protocol, INativeGameStore store, NativeWorldClock clock,
    NativeRoleServer? roleServer = null, NativeDungeonTransport? dungeonTransport = null)
{
    private readonly NativeDungeonTransport? _dungeonTransport=dungeonTransport ?? (protocol.CompleteRegistry?new(protocol,protocol.SchemaPath):null);
    private readonly NativeRoleServer _roleServer = roleServer ?? NativeRoleServer.Load();
    private long NativePlayerId=>store.PlayerId;
    private NativeCharacterProfile? PendingProfile=>store is PostgresNativeGameStore postgres && postgres.Profile is {AwaitingCivilization:true} profile?profile:null;
    private string NativeNickname => store is PostgresNativeGameStore ? store.Login("").Nickname : Environment.GetEnvironmentVariable("ROK_NATIVE_PROFILE") == "world-sandbox"
        ? "LocalWorldTester" : "LocalTester";
    // The inspected client's .ErrorCode enum maps OK to 1; zero is unset.
    private const int SuccessCode = 1;
    // Exact native map and FogMgr constants from the inspected 1.1.12.20 client.
    private const int NativeWorldExtent = 7200;
    private const int NativeFogTileSize = 18;

    // Shared world map (local-world-v1) active: its registry castle (placed on the
    // spawn tile when free, moved by relocation) is the city position. Otherwise the
    // assigned per-character spawn (own rule new-character-v1); historical
    // characters without an assignment keep the default placement below.
    public static bool SharedWorldPositions { get; set; }
    // BuildingListInfo.BuildingSchema: the client selects its building_Building /
    // building_CountLimitNew rows by this schema. Historical value 1 matches no
    // original row; own rule local-build-rejections-v1 sends 0 (the server's rows).
    public static int ClientBuildingSchema { get; set; } = 1;
    private (float X, float Y, int Extent) MapPlacement() =>
        store is PostgresNativeGameStore postgres && (SharedWorldPositions ? postgres.WorldCastlePosition() : null) is { } castle
            ? (castle.X, castle.Y, NativeWorldExtent)
        : store is PostgresNativeGameStore assigned && assigned.Spawn() is { } spawn
            ? (spawn.X, spawn.Y, NativeWorldExtent) : DefaultMapPlacement();

    // Optional render diagnostic for the inspected 40x40 native map with
    // 180-unit tiles. It changes response coordinates, never stored progress.
    private static (float X, float Y, int Extent) DefaultMapPlacement()
    {
        var value = Environment.GetEnvironmentVariable("ROK_NATIVE_MAP_SPAWN");
        if (string.IsNullOrEmpty(value)) return (3465f, 5265f, NativeWorldExtent);
        var parts = value.Split(',');
        if (parts.Length != 2 || !int.TryParse(parts[0], out var x) ||
            !int.TryParse(parts[1], out var y) || x < 1 || x >= NativeWorldExtent || y < 1 || y >= NativeWorldExtent)
            throw new InvalidOperationException("Invalid diagnostic native map spawn.");
        return (x, y, NativeWorldExtent);
    }

    public (float X, float Y) CityPosition() { var placement = MapPlacement(); return (placement.X, placement.Y); }

    private Dictionary<string, object?> MapPosition()
    {
        var placement = MapPlacement();
        return new() { ["X"] = placement.X, ["Y"] = placement.Y };
    }

    public (long EndMs, TimeSpan Delay)? PendingFarmCompletion()
    {
        if(PendingProfile is not null)return null;
        var owner = store.LoginNative(NativeNickname);
        var farm = store.Farm(owner.AccountId);
        if (farm is null || farm.Completed) return null;
        return (farm.BuildEndMs, TimeSpan.FromMilliseconds(
            Math.Max(1, farm.BuildEndMs - DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())));
    }

    public byte[]? CompletedFarmNotification(long expectedEndMs)
    {
        var owner = store.LoginNative(NativeNickname);
        var farm = store.Farm(owner.AccountId);
        // An explicit completion changes the deadline and already sends211.
        if (farm is null || !farm.Completed || farm.BuildEndMs != expectedEndMs) return null;
        return protocol.Frame("ApiCompleteBuildingProgNtf", FarmInfo(farm))
            .Concat(protocol.Frame("ApiBuildingListNtf", BuildingList(owner)))
            .Concat(ProduceSpeed(owner.AccountId)).ToArray();
    }

    public byte[]? Reply(VersionedProtocolAdapter.GatewayFrame request)
    {
        var response = ReplyPayload(request);
        // Original BuffHandler.HandleBuffNtf lazily builds both config maps.
        // The local account owns no item buffs; an empty group is its real state.
        if (response is not null && request.ApiName == "ApiLoginReq" && PendingProfile is null)
            return response.Concat(FteVersionFrame()).Concat(protocol.Frame("ApiBuffNtf", new Dictionary<string, object?>
            {
                ["Key"] = "item", ["Buff"] = new Dictionary<string, object?> { ["Nodes"] = Array.Empty<object>() }
            })).Concat(TechniqueBuffFrame()).Concat(RiftInfoBootstrap()).ToArray();
        // These original SendRequest calls omit expectedApi. DispatchAck matches
        // them through CommAck.Api; the separate state notification cannot clear
        // their callback by itself (native NetMessageMgr.lua:1001-1002).
        if (response is not null && request.ApiId is 600 or 8030 or 3303 or 9426 or 1004 or 450 or 9803 or 920)
            return response.Concat(protocol.Frame("ApiCommAck", new Dictionary<string, object?>
            { ["Api"] = request.ApiId, ["Code"] = SuccessCode })).ToArray();
        return response;
    }

    // Own rule local-fte-v1: TutorialMgr_FTE.NeedStartTutorial starts tutorial_config_<V> only
    // when ApiFteVersionNtf arrived before the unfinished FTE_STATE is evaluated; without it
    // the client saves a finished FTE_STATE itself. Sent right after LoginAck.
    private byte[] FteVersionFrame()=>LocalFteHooks.TutorialVersion is { } version && store is PostgresNativeGameStore actor &&
        version(actor.PlayerId-1_000_000) is { } name
        ? protocol.Frame("ApiFteVersionNtf", new Dictionary<string, object?> { ["K"] = "tutorial", ["V"] = name }) : [];

    private byte[]? ReplyPayload(VersionedProtocolAdapter.GatewayFrame request)
    {
        // Empty ReSocketLoginReq (API 23): NetMessageMgr sends it when the client reconnects while its
        // socket is still connected and it is logged in ("Use Same Socket"); the session stays as it is.
        // No expectedApi: CommAck(23,OK) only completes the request (local-sdk-restart-v1, docs/specs/reconnect.md).
        if(request.ApiName=="ApiReSocketLoginReq")return CommonReply(request,SuccessCode);
        if (request.Fields is null) return null;
        if(request.ApiId==3005)return DungeonReply(request);
        if(request.ApiId==3006)throw new InvalidDataException("Client cannot send DungeonMapNtf");
        if(request.ApiId==3008)return CommonReply(request,8); // No dungeon context on a direct map request.
        if(request.ApiName=="ApiFteStepReq" && LocalFteHooks.RecordStep is { } recordStep && store is PostgresNativeGameStore fteActor &&
           request.Fields.GetValueOrDefault("Step") is int fteStep)
            recordStep(fteActor.PlayerId-1_000_000,fteStep,request.Fields.GetValueOrDefault("Key") as string??"",request.Fields.GetValueOrDefault("Version") as string??"");
        if(PendingProfile is { } pending)return PendingReply(request,pending);
        // Own rules local-client-values-v1 / local-foreign-city-v1; null when off.
        if(ClientValueReply(request) is { } clientValue)return clientValue;
        if(ForeignBuildingListReply(request) is { } foreignCity)return foreignCity;
        // Own rule local-hero-kvk-v1: requests the client only sends with HeroKvkState > 0; null at state 0.
        if(HeroKvkReply(request) is { } heroKvkReply)return heroKvkReply;
        // Own rule local-idle-requests-v1; null when off or not covered.
        if(IdleRequestReply(request) is { } idleReply)return idleReply;
        if(request.ApiName=="ApiScenarioRiftInfoReq")return RiftInfoReply(request);
        if(store is INativeHeroRoster {PersistedHeroesEnabled:true} roster && request.ApiName is "ApiHeroListReq" or "ApiHeroInfoReq")
            return PersistedHeroReply(request,roster);
        // Original391 has a generic completion callback. Until consumption and
        // XP progression are admitted, resolve it with the original ApiForbid8.
        // An unavailable gameplay action must never return success or mutate.
        if(request.ApiName=="ApiHeroAddExpReq")return CommonReply(request,8);
        if(request.ApiId is 376 or 377 or 394)return CommonReply(request,8);
        if (request.ApiName is "ApiDispatchTroopReq") return DispatchMarch(request);
        if (request.ApiName is "ApiCharMovePathReq") return PreviewMarchPath(request);
        if (request.ApiName is "ApiPlayerTroopsReq")
            return ActiveMarchIndexNotification(store.LoginNative(NativeNickname));
        if (request.ApiName is "ApiAsBattleInfoReq")
            // Original BuildBattleProgress explicitly handles3054 as DONTOPEN.
            return protocol.Frame("ApiAsBattleInfoAck", new Dictionary<string, object?>
            {
                ["Code"] = 3054, ["StartTime"] = 0L, ["EndTime"] = 0L,
                ["EnrollStTm"] = 0L, ["EnrollEndTm"] = 0L,
                ["WarStTm"] = 0L, ["WarEndTm"] = 0L, ["EnableMapSkill"] = false,
                ["EnrollInfo"] = Array.Empty<object>(), ["Room"] = Array.Empty<object>(),
                ["BattleCfg"] = Array.Empty<object>(), ["EvtBattleCfg"] = Array.Empty<object>()
            });
        if (request.ApiName is "ApiGVGPracticeInfoReq")
            // Missing optional Room represents the native ROOM_NONE state.
            return protocol.Frame("ApiGVGPracticeInfoAck", new Dictionary<string, object?>
            {
                ["Code"] = SuccessCode, ["Members1"] = Array.Empty<object>(),
                ["Members2"] = Array.Empty<object>(), ["DungeonRoomInfos"] = Array.Empty<object>(),
                ["AllianceId"] = 0L, ["FlagCnt"] = 0, ["Rank"] = 0, ["InviteMode"] = false
            });
        if (request.ApiName is "ApiDungeonStateEndTmReq")
            return protocol.Frame("ApiDungeonStateEndTmAck", new Dictionary<string, object?>
            { ["Api"] = request.ApiId, ["Code"] = SuccessCode, ["Int1"] = 0L });
        if (request.ApiName is "ApiFTEFightReq")
        {
            if (request.Fields.GetValueOrDefault("Param") is not int fight || fight is not (1 or 2))
                return CommonReply(request, 2);
            var owner = store.LoginNative(NativeNickname);
            var placement = MapPlacement();
            return new LocalTutorialReplay(protocol).Build(fight, store.Army(owner.AccountId), placement.X, placement.Y, NativePlayerId, owner.Nickname);
        }
        if (request.ApiName is "ApiRssTransportStatReq")
            return protocol.Frame("ApiRssTransportStatAck", new Dictionary<string, object?>
            { ["Enable"] = false, ["TransportLimit"] = 0L, ["SnatchLimit"] = 0L,
              ["LostlandTransportLimit"] = 0L, ["LostlandSnatchLimit"] = 0L });
        if (request.ApiName is "ApiInvestigateInfoReq")
            return protocol.Frame("ApiInvestigateInfoAck", new Dictionary<string, object?>
            { ["CaveIds"] = Array.Empty<int>(), ["VillageIds"] = Array.Empty<int>(),
              ["LLVillageIds"] = Array.Empty<int>() });
        if (request.ApiName is "ApiGetFogRecordsReq" or "ApiGetMapAllScoutFogRecordsReq")
            return protocol.Frame("ApiGetFogRecordsAck", new Dictionary<string, object?>
            { ["Records"] = Array.Empty<object>() });
        if (request.ApiName is "ApiGetPlayerScoutFogRecordsReq")
            return protocol.Frame("ApiGetPlayerScoutFogRecordsAck", new Dictionary<string, object?>
            { ["Records"] = Array.Empty<object>() });
        if (request.ApiName is "ApiNewBuildingReq")
        {
            if (request.Fields.GetValueOrDefault("Type") is not int buildingType || buildingType != 2 ||
                request.Fields.GetValueOrDefault("Pos") is not Dictionary<string, object?> position ||
                position.GetValueOrDefault("X") is not int x || position.GetValueOrDefault("Y") is not int y ||
                x < -35 || x > 35 || y < -35 || y > 35)
                return CommonReply(request, 2);
            var farmCity = store.LoginNative(NativeNickname);
            var instant = request.Fields.GetValueOrDefault("Seckill") is true;
            var result = store.CreateFarm(farmCity.AccountId, (int)x, (int)y, instant);
            if (!result.Success || result.Farm is null) return CommonReply(request, 2);
            // Creation precedes the Normal update so original building/tut callbacks
            // observe the genuine Building -> Normal transition even for seckill.
            var reply = protocol.Frame("ApiNewBuildingAck", FarmInfo(result.Farm, building: true));
            if (result.Farm.Completed)
                reply = reply.Concat(protocol.Frame("ApiCompleteBuildingProgNtf", FarmInfo(result.Farm))).ToArray();
            return reply.Concat(protocol.Frame("ApiBuildingListNtf", BuildingList(store.City(farmCity.AccountId)!)))
                .Concat(ProduceSpeed(farmCity.AccountId))
                .Concat(protocol.Frame("ApiResourceNtf", Resources(store.City(farmCity.AccountId)!))).ToArray();
        }
        if (request.ApiName is "ApiProduceReq")
            return ProduceSpeed(store.LoginNative(NativeNickname).AccountId);
        if (request.ApiName is "ApiProducePeekReq" or "ApiProduceReapReq")
        {
            var farmCity = store.LoginNative(NativeNickname);
            var ids = request.Fields.GetValueOrDefault("Ids") as List<object?>;
            var requestedFarm = ids?.Any(id => id as string == LocalStore.NativeFarmId) == true;
            NativeFarm? farm = requestedFarm ? store.Farm(farmCity.AccountId) : null;
            if (request.ApiName is "ApiProduceReapReq")
            {
                if (!requestedFarm) return CommonReply(request, 2);
                var result = store.ReapFarm(farmCity.AccountId);
                if (!result.Success) return CommonReply(request, 2);
                farm = result.Farm;
            }
            var reply = protocol.Frame(request.ApiName is "ApiProducePeekReq" ? "ApiProducePeekAck" : "ApiProduceReapAck",
                new Dictionary<string, object?> { ["List"] = farm is null ? Array.Empty<object>() :
                    new object[] { ProduceItem(farm.Id, farm.Food) } });
            return request.ApiName is "ApiProduceReapReq" ? reply.Concat(
                protocol.Frame("ApiResourceNtf", Resources(store.City(farmCity.AccountId)!))).ToArray() : reply;
        }
        if (request.ApiName is "ApiHeroStoryInfoReq")
            return protocol.Frame("ApiHeroStoryInfoAck", new Dictionary<string, object?>
            { ["HeroChats"] = Array.Empty<object>(), ["GiftTimeMax"] = 0 });
        if (request.ApiName is "ApiKvkLookBackSeasonListReq")
            return protocol.Frame("ApiKvkLookBackSeasonListAck", new Dictionary<string, object?>
            { ["Code"] = SuccessCode, ["Infos"] = Array.Empty<object>() });
        if (request.ApiName is "ApiInvasionMgrInfoReq")
            // Omitted optional Event/Server messages preserve the native None phase.
            return protocol.Frame("ApiInvasionMgrInfoAck", new Dictionary<string, object?>
            { ["KvkStatusX"] = 0 });
        if (request.ApiName is "ApiInvasionMapDataReq")
            return protocol.Frame("ApiInvasionMapDataAck", new Dictionary<string, object?>
            { ["Code"] = SuccessCode, ["ServerId"] = 1, ["PrepareTime"] = 0L, ["BattleTime"] = 0L,
              ["SettleTime"] = 0L, ["EndTime"] = 0L, ["CloseTime"] = 0L, ["FortressPositions"] = Array.Empty<object>() });
        if (request.ApiName is "ApiPlayerViewLevelReq")
            return protocol.Frame("ApiPlayerViewLevelAck", new Dictionary<string, object?>
            { ["Code"] = SuccessCode, ["ViewLevel"] = request.Fields.GetValueOrDefault("ViewLevel") ?? 0L,
              ["Gm"] = false });
        if (request.ApiName is "ApiTTEventListReq")
            return protocol.Frame("ApiTTEventListAck", new Dictionary<string, object?>
            { ["Events"] = Array.Empty<object>() });
        if (request.ApiName is "ApiLLMInfoReq")
            return protocol.Frame("ApiLLMInfoAck", new Dictionary<string, object?>
            { ["Code"] = SuccessCode, ["Stage"] = 0, ["EndTm"] = 0L,
              ["ChapterInfos"] = Array.Empty<object>(), ["KVs"] = Array.Empty<object>() });
        if (request.ApiName is "ApiGetScenarioInfoReq")
            // No assigned scenarios and no running dungeon for the local profile.
            return protocol.Frame("ApiGetScenarioInfoAck", new Dictionary<string, object?>
            { ["List"] = Array.Empty<object>() });
        if (request.ApiName is "ApiResourceReq")
            return protocol.Frame("ApiResourceAck", Resources(store.LoginNative(NativeNickname)));
        if (request.ApiName is "ApiShopExtListReq")
            return protocol.Frame("ApiShopExtListAck", new Dictionary<string, object?>
            { ["List"] = Array.Empty<object>() });
        if (request.ApiName is "ApiPlayerUnitsReq")
        {
            var owner = store.LoginNative(NativeNickname);
            return protocol.Frame("ApiPlayerUnitsAck", new Dictionary<string, object?>
            {
                ["Troops"] = ActiveTroops(owner), ["CastleUnits"] = Units(store.Army(owner.AccountId)),
                ["CampUnits"] = Array.Empty<object>()
            });
        }
        if (request.ApiName is "ApiSetValueReq")
        {
            var success = true;
            if (request.Fields.GetValueOrDefault("Key") as string == "FTE_STATE")
            {
                success = request.Fields.GetValueOrDefault("Id") is long playerId && playerId == NativePlayerId &&
                    request.Fields.GetValueOrDefault("Value") is string value &&
                    store.SaveTutorialState(store.Login(NativeNickname).AccountId, value);
            }
            return protocol.Frame("ApiCommAck", new Dictionary<string, object?>
            { ["Api"] = request.ApiId, ["Code"] = success ? SuccessCode : 2 });
        }
        if (request.ApiName is "ApiStageInfoReq")
            return protocol.Frame("ApiStageInfoNtf", new Dictionary<string, object?>());
        if (request.ApiName is "ApiBattlePassReq")
            return protocol.Frame("ApiBattlePassNtf", new Dictionary<string, object?>
            {
                ["RewardStatus"] = Array.Empty<object>(),
                ["LevelInfo"] = new Dictionary<string, object?>(),
                ["Time"] = new Dictionary<string, object?>(),
                ["Week"] = Array.Empty<object>(),
                ["Season"] = Array.Empty<object>(),
                ["Consts"] = Array.Empty<object>(),
                ["PayType"] = 0,
                ["DailyStatus"] = 0,
                ["MaxLootLevel"] = 0
            });
        if (request.ApiName is "ApiTerritoryOutlineListReq")
            return protocol.Frame("ApiTerritoryOutlineListAck", new Dictionary<string, object?>
            { ["List"] = Array.Empty<object>() });
        if (request.ApiName is "ApiGetEquipmentsListReq")
            return protocol.Frame("ApiGetEquipmentsListAck", new Dictionary<string, object?>
            { ["Equips"] = Array.Empty<object>(), ["AwakeLimit"] = Array.Empty<object>() });
        if (request.ApiName is "ApiTempleTitleReq")
            return protocol.Frame("ApiTempleTitleAck", new Dictionary<string, object?>
            { ["Titles"] = Array.Empty<object>(), ["LineId"] = 0 });
        if (request.ApiName is "ApiTempleDetailInfoReq")
            return protocol.Frame("ApiTempleDetailInfoAck", new Dictionary<string, object?>
            { ["Notice"] = "", ["SkillInfo"] = Array.Empty<object>() });
        if (request.ApiName is "ApiArmyGroupConfReq")
            return protocol.Frame("ApiArmyGroupConfAck", new Dictionary<string, object?>
            { ["Enable"] = false, ["AsMaxGroupNum"] = 0, ["MaxTroopPerGroup"] = 0,
              ["AsMaxReserveNum"] = 0, ["PersonalMaxReserveNum"] = 0, ["MyPermission"] = SuccessCode });
        if (request.ApiName is "ApiImmigrateLimitServerReq")
            return protocol.Frame("ApiImmigrateLimitServerAck", new Dictionary<string, object?>
            { ["Servers"] = Array.Empty<int>(), ["RisingStarServers"] = Array.Empty<int>(),
              [protocol.CompleteRegistry ? "ServerKvkStatus" : "ServerKVKStatus"] = Array.Empty<object>() });
        if (request.ApiName is "ApiGetS0ABTestStatusReq")
            return protocol.Frame("ApiGetS0ABTestStatusAck", new Dictionary<string, object?>
            { ["Switch"] = false, ["HeroUnlockDay"] = 0 });
        if (request.ApiName is "ApiSecondPasswordOpReq")
            return protocol.Frame("ApiSecondPasswordNtf", new Dictionary<string, object?>
            {
                ["CurStatus"] = 0, ["PasswordSeted"] = false,
                ["RelocateSeted"] = false, ["SessionPass"] = true
            });
        if (request.ApiName is "ApiPVEInfoReq")
            return protocol.Frame("ApiPVEInfoNtf", new Dictionary<string, object?>());
        if (request.ApiName is "ApiFogReq")
        {
            var acknowledgement = protocol.Frame("ApiCommAck", new Dictionary<string, object?>
            { ["Api"] = request.ApiId, ["Code"] = SuccessCode });
            var placement = MapPlacement();
            // FogMgr: MAP_SIZE = floor(Width / TerritoryGridWidth + 0.5) (= 450 with the
            // TerritoryGridWidth 16 of ApiEnterWorldMapAck), tiles stay 18 units; InitFogSystem
            // reads MAP_SIZE^2 bits. See LocalFogGeometry (fog crash fresh-3/4).
            var fogCells = LocalFogGeometry.Side(placement.Extent);
            // Own rules local-fte-v1/local-scout-v1: closed fog (explore target for scouts).
            var unlocked = (LocalFteHooks.Fog is { } fteFog && store is PostgresNativeGameStore fogActor && fogCells == LocalFogGeometry.ClientSide
                    ? fteFog(fogActor.PlayerId - 1_000_000, placement.X, placement.Y) : null)
                ?? LocalFogGeometry.AllOpen(fogCells);
            var fog = protocol.Frame("ApiFogInfoNewNtf", new Dictionary<string, object?>
            {
                ["FogTileSize"] = NativeFogTileSize,
                ["Unlocked"] = unlocked,
                ["ServerId"] = 1,
                ["Width"] = placement.Extent,
                ["Height"] = placement.Extent
            });
            return acknowledgement.Concat(fog).ToArray();
        }
        if (request.ApiName is "ApiAsGetAllianceListReq")
            return protocol.Frame("ApiAsGetAllianceListAck", new Dictionary<string, object?>());
        if (request.ApiName is "ApiAsPlayerInviteListReq")
            return protocol.Frame("ApiAsPlayerInviteListAck", new Dictionary<string, object?>());
        if (request.ApiName is "ApiItemExtReq")
            return protocol.Frame("ApiItemExtAck", new Dictionary<string, object?>
            { ["Data"] = System.Text.Encoding.UTF8.GetBytes("{}") });
        if (request.ApiName is "ApiItemListReq")
            return PersistedItemsEnabled?ItemBootstrap().Bytes:protocol.Frame("ApiItemListAck", new Dictionary<string, object?>());
        if (request.ApiName is "ApiGetAreaPlayersReq")
            return protocol.Frame("ApiGetAreaPlayersAck", new Dictionary<string, object?>
            { ["AreaPlayers"] = Array.Empty<int>() });
        if (request.ApiName is "ApiGetValueReq")
        {
            request.Fields.TryGetValue("Id", out var id);
            request.Fields.TryGetValue("Key", out var key);
            var saved = key as string == "FTE_STATE" && id is long playerId && playerId == NativePlayerId
                ? store.TutorialState(store.Login(NativeNickname).AccountId) : "";
            return protocol.Frame("ApiGetValueAck", new Dictionary<string, object?>
            { ["Code"] = SuccessCode, ["Id"] = id ?? 0L, ["Key"] = key ?? "", ["Value"] = saved });
        }
        // Map emotes: six slots per group always; local-emoji-v1 adds catalogue, slots, equip/unequip/use.
        if (EmojiReply(request) is { } emojiReply) return emojiReply;
        if (request.ApiName is "ApiArenaInfoReq")
            return protocol.Frame("ApiArenaInfoAck", new Dictionary<string, object?>());
        // TavernHandler marks an InfoAck as initialized even when Pools is empty.
        // That false bootstrap crashes IsRareFree as soon as a Tavern is built.
        // Until its actual draw state/rules are implemented, use the original
        // error callback; do not invent free draws or NextFreeTime values.
        if (request.ApiName is "ApiTavernInfoReq")
            return CommonReply(request, 8);
        if (request.ApiName is "ApiQueryServerMapInfoReq")
            return protocol.Frame("ApiQueryServerMapInfoAck", new Dictionary<string, object?>());
        if (request.ApiName is "ApiSetRenderModeReq")
            return protocol.Frame("ApiSetRenderModeAck", new Dictionary<string, object?>());
        if (request.ApiName is "ApiGetValue2Req")
        {
            request.Fields.TryGetValue("Id", out var id);
            request.Fields.TryGetValue("Key", out var key);
            return protocol.Frame("ApiGetValue2Ack", new Dictionary<string, object?>
            { ["Code"] = SuccessCode, ["Id"] = id ?? 0L, ["Key"] = key ?? "", ["Value"] = Array.Empty<byte>() });
        }
        if (request.ApiName is "ApiBytesKvGet")
        {
            request.Fields.TryGetValue("Key", out var key);
            return protocol.Frame("ApiBytesKvAck", new Dictionary<string, object?>
            { ["Key"] = key ?? "", ["value"] = Array.Empty<byte>() });
        }
        if (request.ApiName is "ApiCityDesignGetSlotInfoReq")
            return protocol.Frame("ApiCityDesignGetSlotInfoAck", new Dictionary<string, object?>());
        if (request.ApiName is "ApiTechniqueReq")
        {
            if (DurableResearchActor is { } researchActor) return DurableTechniqueReply(request, researchActor);
            return protocol.Frame("ApiTechniqueAck", new Dictionary<string, object?>());
        }
        if (request.ApiName is "ApiTechniqueUpgradeReq" or "ApiTechniqueEndReq")
        {
            if (DurableResearchActor is { } researchActor) return DurableTechniqueReply(request, researchActor);
            return CommonReply(request, 2);
        }
        if (request.ApiName is "ApiLostLandListReq")
            return protocol.Frame("ApiLostLandListNtf", new Dictionary<string, object?>
            {
                ["Id"] = 0,
                ["List"] = Array.Empty<object>(),
                ["Ids"] = Array.Empty<int>(),
                ["KvkPreDiff"] = 0L,
                ["KvkPreOpenList"] = Array.Empty<object>()
            });
        if (request.ApiName is "ApiTitanLandListInfoReq")
            return protocol.Frame("ApiTitanLandListInfoAck", new Dictionary<string, object?>
            { ["Infos"] = Array.Empty<object>() });
        if (request.ApiName is "ApiTitanMatchListReq")
            return protocol.Frame("ApiTitanMatchListAck", new Dictionary<string, object?>
            {
                ["Teams"] = Array.Empty<object>(),
                ["History"] = Array.Empty<object>(),
                ["Tournament"] = Array.Empty<object>()
            });
        if (request.ApiName is "ApiSkinsListReq")
            return protocol.Frame("ApiSkinsListAck", new Dictionary<string, object?>
            {
                ["List"] = Array.Empty<object>(),
                ["Skins"] = Array.Empty<object>(),
                ["SystemAvatarFavs"] = Array.Empty<object>()
            });
        if (request.ApiName is "ApiPaySkinSkillInfoReq")
            return protocol.Frame("ApiPaySkinSkillNtf", new Dictionary<string, object?>
            { ["RecoverCnt"] = 0, ["Auras"] = Array.Empty<object>() });
        if (request.ApiName is "ApiHeroListReq")
        {
            var owner = store.LoginNative(NativeNickname);
            var army = store.Army(owner.AccountId);
            return protocol.Frame("ApiHeroListAck", new Dictionary<string, object?>
            {
                ["Heros"] = new[] { Hero(army) },
                ["Shows"] = new[] { new Dictionary<string, object?>
                {
                    ["HeroId"] = army.HeroId, ["Show"] = true, ["LockDay"] = 0L,
                    ["AvaliableTime"] = 0L, ["VideoSize"] = 0, ["Display"] = 1,
                    ["KvkLimit"] = 0, ["ShowTime"] = 0L
                } },
                ["KvkState"] = LocalHeroKvk.KvkState, // local-hero-kvk-v1, 0 without the section
                ["HeroSeason"] = 0,
                ["TimeLimitHero"] = Array.Empty<object>(),
                ["LimitHero"] = Array.Empty<object>()
            });
        }
        if (request.ApiName is "ApiQuestListReq")
        {
            var acknowledgement = protocol.Frame("ApiCommAck", new Dictionary<string, object?>
            { ["Api"] = request.ApiId, ["Code"] = SuccessCode });
            var notification = protocol.Frame("ApiQuestListNtf", new Dictionary<string, object?>
            {
                ["DailyQuests"] = Array.Empty<object>(),
                ["NormalQuests"] = Array.Empty<object>(),
                ["CompletedQuests"] = Array.Empty<int>(),
                ["Chests"] = Array.Empty<object>(),
                ["QuestScores"] = 0,
                ["UseNext2"] = false
            });
            return acknowledgement.Concat(notification).ToArray();
        }
        if (request.ApiName is "ApiGetBuildingListReq")
            return protocol.Frame("ApiGetBuildingListAck", BuildingList(store.LoginNative(NativeNickname)));
        if (request.ApiName is "ApiUpgradeBuildingReq")
        {
            if(DurableBuildingActor is { } buildingActor)return DurableBuildingReply(request,buildingActor);
            if (!request.Fields.TryGetValue("Id", out var requestedId) ||
                requestedId as string != "local-town-center")
                return protocol.Frame("ApiCommAck", new Dictionary<string, object?>
                { ["Api"] = request.ApiId, ["Code"] = 2 });
            var localCity = store.LoginNative(NativeNickname);
            var upgrade = store.UpgradeNativeCityHall(localCity.AccountId);
            if (!upgrade.Success || upgrade.City is null)
                return protocol.Frame("ApiCommAck", new Dictionary<string, object?>
                { ["Api"] = request.ApiId, ["Code"] = 2 });
            var acknowledgement = protocol.Frame("ApiUpgradeBuildingAck",
                TownCenterInfo(upgrade.City));
            var notification = protocol.Frame("ApiBuildingListNtf", BuildingList(upgrade.City));
            return acknowledgement.Concat(notification)
                .Concat(protocol.Frame("ApiResourceNtf", Resources(upgrade.City))).ToArray();
        }
        if (request.ApiName is "ApiCompleteBuildingProgReq")
        {
            if(DurableBuildingActor is { } buildingActor)return DurableBuildingReply(request,buildingActor);
            if (request.Fields.GetValueOrDefault("Id") as string == LocalStore.NativeFarmId)
            {
                var farmCity = store.LoginNative(NativeNickname);
                var farm = store.CompleteFarm(farmCity.AccountId);
                if (farm is null) return CommonReply(request, 2);
                return CommonReply(request, SuccessCode)
                    .Concat(protocol.Frame("ApiCompleteBuildingProgNtf", FarmInfo(farm)))
                    .Concat(protocol.Frame("ApiBuildingListNtf", BuildingList(farmCity)))
                    .Concat(ProduceSpeed(farmCity.AccountId)).ToArray();
            }
            if (!request.Fields.TryGetValue("Id", out var requestedId) ||
                requestedId as string != "local-town-center")
                return protocol.Frame("ApiCommAck", new Dictionary<string, object?>
                { ["Api"] = request.ApiId, ["Code"] = 2 });
            var localCity = store.Login(NativeNickname);
            return CommonReply(request, SuccessCode)
                .Concat(protocol.Frame("ApiCompleteBuildingProgNtf", TownCenterInfo(localCity)))
                .Concat(protocol.Frame("ApiBuildingListNtf", BuildingList(localCity)))
                .ToArray();
        }
        if (request.ApiName is "ApiPlayerInfoReq")
        {
            if (Environment.GetEnvironmentVariable("ROK_PLAYERINFO_ACK_VARIANT") == "empty")
                return protocol.Frame("ApiPlayerInfoAck", new Dictionary<string, object?>());
            var playerCity = store.LoginNative(NativeNickname);
            _ = store.WorldMarch(playerCity.AccountId);
            playerCity = store.City(playerCity.AccountId)!;
            var playerInfo = protocol.Frame("ApiPlayerInfoAck", new Dictionary<string, object?>
            {
                ["Player"] = new Dictionary<string, object?>
                {
                    ["PlayerId"] = NativePlayerId,
                    ["Name"] = playerCity.Nickname,
                    ["Avatar"] = "1",
                    ["ServerId"] = 1,
                    ["Power"] = 100L,
                    ["TownCenterLevel"] = playerCity.CityHallLevel,
                    ["Civilization"] = NativeCivilization.Of(store)
                },
                // These nested objects are required by the original schema and
                // profile UI (DisplayUIInfo:376/382). Power remains the existing
                // local login fixture value; full power/statistics rules are
                // not implemented by this structural compatibility repair.
                ["Power"] = new Dictionary<string, object?>
                {
                    ["TroopPower"] = 100L, ["TechniquePower"] = 0L,
                    ["BuildingPower"] = 0L, ["HeroPower"] = 0L
                },
                ["Fight"] = new Dictionary<string, object?>
                {
                    ["UnitKill"] = 0L, ["UnitLost"] = 0L, ["UnitHealing"] = 0L,
                    ["FightLose"] = 0L, ["FightWin"] = 0L, ["PowerPeak"] = 100L,
                    ["ScoutTimes"] = 0L, ["UnitKillScore"] = 0L
                },
                ["Res"] = new Dictionary<string, object?>
                {
                    ["RssAll"] = 0L, ["ResTrade"] = 0L, ["AsHelp"] = 0L
                },
                ["Units"] = Units(store.Army(playerCity.AccountId))
            });
            var buildings = protocol.Frame("ApiBuildingListNtf", BuildingList(playerCity));
            return playerInfo.Concat(buildings)
                .Concat(protocol.Frame("ApiResourceNtf", Resources(playerCity)))
                .Concat(protocol.Frame("ApiBuilderNtf", BuilderState(playerCity))).Concat(protocol.Frame("ApiCastleDetailTroopNtf",
                    CastleUnits(store.Army(playerCity.AccountId)))).ToArray();
        }
        if (request.ApiName is "ApiUpdateViewReq")
        {
            var viewCity = store.LoginNative(NativeNickname);
            var viewMarch = store.WorldMarch(viewCity.AccountId);
            viewCity = store.City(viewCity.AccountId)!;
            return protocol.Frame("ApiWorldMapNtf", new Dictionary<string, object?>
            {
                ["Castles"] = new[] { MapCastle(viewCity) },
                ["Squares"] = ActiveSquares(viewCity),
                ["Rss"] = new[] { MarchFood(viewCity, viewMarch, store.Army(viewCity.AccountId)) },
                ["View"] = MapPosition(),
                ["Tick"] = clock.Tick,
                ["Level"] = 1,
                ["RemoveOld"] = false
            });
        }
        if (request.ApiName is "ApiEnterWorldMapReq")
        {
            var mapVariant = Environment.GetEnvironmentVariable("ROK_MAP_ACK_VARIANT");
            if (mapVariant == "empty")
                return protocol.Frame("ApiEnterWorldMapAck", new Dictionary<string, object?>());
            if (mapVariant == "detail-only")
                return protocol.Frame("ApiEnterWorldMapAck", new Dictionary<string, object?>
                {
                    ["DetailTroop"] = new Dictionary<string, object?>
                    { ["MaxLowUnitCapacity"] = 1L }
                });
            var worldCity = store.LoginNative(NativeNickname);
            _ = store.WorldMarch(worldCity.AccountId);
            worldCity = store.City(worldCity.AccountId)!;
            return protocol.Frame("ApiEnterWorldMapAck", new Dictionary<string, object?>
            {
                ["Castle"] = MapCastle(worldCity),
                ["Squares"] = ActiveSquares(worldCity),
                ["Scouts"] = Array.Empty<object>(),
                ["Tick"] = clock.Tick,
                ["Width"] = MapPlacement().Extent,
                ["Height"] = MapPlacement().Extent,
                ["GridWidth"] = 16,
                ["GridHeight"] = 16,
                ["GridV3Width"] = 16,
                ["GridV3Height"] = 16,
                ["TerritoryGridWidth"] = 16,
                ["TerritoryGridHeight"] = 16,
                ["TerritoryGridRadius"] = 8,
                ["NpcLevelMax"] = 1,
                ["RssLevelMax"] = 1,
                ["DetailTroop"] = CastleUnits(store.Army(worldCity.AccountId)),
                ["TickIntv"] = NativeWorldClock.IntervalMs
            }).Concat(ActiveMarchIndexNotification(worldCity, onlyIfActive: true)).ToArray();
        }
        // Distinct character creation is not implemented. Returning the old
        // existing role as a successful new character would make no mutation.
        if (request.ApiName == "ApiAccCreatePlayerReq") return CommonReply(request,2);
        if (request.ApiName == "ApiAccCheckPlayerReq")
        {
            _ = store.Login(NativeNickname);
            return protocol.Frame("ApiAccCheckPlayerAck",new Dictionary<string,object?>
                { ["HasRole"]=true,["RoleId"]=NativePlayerId,["RoleServerId"]=1,["RoleNeedCivInit"]=false });
        }
        if (request.ApiName is not ("ApiAccGetPlayerListReq" or
            "ApiAccLoginPlayerReq" or "ApiLoginReq")) return null;
        var city = store.Login(NativeNickname);
        var player = new Dictionary<string, object?>
        {
            ["PlayerId"] = NativePlayerId,
            ["ServerId"] = 1,
            ["PlayerName"] = city.Nickname,
            ["TownCenterLevel"] = city.CityHallLevel,
            ["AppUid"] = store.AppUid
        };
        return request.ApiName switch
        {
            "ApiAccGetPlayerListReq" => protocol.Frame("ApiAccGetPlayerListAck",
                new Dictionary<string, object?>
                {
                    ["Result"] = "ok",
                    ["Code"] = SuccessCode,
                    ["Players"] = new[] { player },
                    ["Servers"] = new[] { _roleServer.DirectoryRecord() }
                }),
            "ApiAccLoginPlayerReq" => protocol.Frame("ApiAccLoginPlayerAck",
                new Dictionary<string, object?> { ["Result"] = "ok", ["Code"] = SuccessCode }),
            "ApiLoginReq" => protocol.Frame("ApiLoginAck", new Dictionary<string, object?>
            {
                ["PlayerId"] = NativePlayerId,
                ["ServerId"] = 1,
                ["AllianceId"] = 0L,
                ["OpenTime"] = _roleServer.OpenTime,
                ["Name"] = city.Nickname,
                ["Power"] = 100L,
                ["Avatar"] = "1",
                ["Civilization"] = NativeCivilization.Of(store),
                ["OriCivilization"] = NativeCivilization.Of(store),
                ["Schema"] = 0,
                ["CountryId"] = 1,
                ["RegionId"] = 1,
                ["OriServerId"] = 1,
                ["FactionId"] = 0,
                ["SideId"] = 0,
                ["RegisterTime"] = 1700000000L,
                ["RechargeSum"] = 0d,
                ["LastLogin"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                ["ChatEnv"] = "{}", ["CommunityEnv"] = "",
                ["ChatToken"] = "", ["ChatBiz"] = "",
                ["ChatAccesse"] = 0,
                ["TownCenterLevel"] = city.CityHallLevel
            }),
            _ => null
        };
    }

    private Dictionary<string, object?> MapCastle(CityState city) => new()
    {
        ["Char"] = new Dictionary<string, object?>
        {
            ["Id"] = NativePlayerId,
            ["Type"] = 3, // CharType.Castle; Square is 1 in this client.
            ["Pos"] = MapPosition(),
            ["Radius"] = 1f,
            ["Dir"] = new Dictionary<string, object?> { ["X"] = 0f, ["Y"] = 1f },
            ["AllianceId"] = 0L,
            ["CountryId"] = 1
        },
        ["PlayerId"] = NativePlayerId,
        ["Name"] = city.Nickname,
        ["Captain"] = new Dictionary<string, object?>
        {
            ["PlayerId"] = NativePlayerId,
            ["PlayerName"] = city.Nickname,
            ["TroopId"] = 0L,
            ["AppUid"] = store.AppUid,
            ["SkillSystem"] = new Dictionary<string, object?>()
        },
        ["TownCenterLevel"] = city.CityHallLevel,
        ["CityWallLevel"] = 1,
        ["GuardTower"] = new Dictionary<string, object?>
        {
            ["HP"] = 1000, ["HPSpeed"] = 0, ["Interval"] = 1L,
            ["NextUpdateTime"] = 0L, ["Level"] = 1, ["TickHP"] = 1000
        },
        ["Troop"] = new Dictionary<string, object?>
        {
            ["TroopId"] = 0L, ["PlayerId"] = NativePlayerId, ["PlayerName"] = city.Nickname,
            ["Heros"] = Array.Empty<object>(), ["Units"] = Units(store.Army(city.AccountId)),
            ["TransferLimit"] = 0, ["TransferMax"] = 0, ["TransferUpdateTime"] = 0L
        },
        ["Durability"] = 1000d,
        ["MaxDurability"] = 1000d,
        ["HP"] = new Dictionary<string, object?> { ["HP"] = 1000L, ["MaxHP"] = 1000L },
        ["Civilization"] = NativeCivilization.Of(store)
    };

    private static Dictionary<string, object?>[] Units(NativeArmy army) => new[]
    {
        new Dictionary<string, object?>
        {
            ["UnitId"] = army.UnitId, ["Count"] = army.UnitCount, ["MaxCount"] = army.UnitCount,
            ["Hurt"] = 0L, ["BadHurt"] = 0L
        }
    };

    private static Dictionary<string, object?> CastleUnits(NativeArmy army) => new()
    {
        ["Units"] = Units(army), ["LowUnits"] = Array.Empty<object>(),
        ["MaxLowUnitCapacity"] = 0L, ["ExtraBadHurt"] = Array.Empty<object>()
    };

    private static Dictionary<string, object?> Hero(NativeArmy army) => new()
    {
        ["HeroId"] = army.HeroId, ["Level"] = army.HeroLevel, ["Exp"] = 0L,
        ["Star"] = 1, ["StarExp"] = 0L, ["Locked"] = false, ["State"] = 1, ["Awaked"] = false,
        ["CurrentPage"] = 0, ["TalentPoints"] = 0,
        ["Skills"] = new[] { new Dictionary<string, object?>
            { ["Id"] = 1, ["SkillId"] = army.SkillId, ["Level"] = 1 } },
        ["Pages"] = new[] { new Dictionary<string, object?>
            { ["PageIdx"] = 0, ["PageName"] = "Local 1", ["Talents"] = Array.Empty<object>() },
            new Dictionary<string,object?> { ["PageIdx"] = 1, ["PageName"] = "Local 2", ["Talents"] = Array.Empty<object>() },
            new Dictionary<string,object?> { ["PageIdx"] = 2, ["PageName"] = "Local 3", ["Talents"] = Array.Empty<object>() } }
    };

    private Dictionary<string, object?> MapFood(CityState city)
    {
        var placement = MapPlacement();
        return new()
        {
            ["Char"] = new Dictionary<string, object?>
            {
                ["Id"] = 2L,
                ["Type"] = 6, // CharType.Rss
                ["Pos"] = new Dictionary<string, object?> { ["X"] = placement.X + 20f, ["Y"] = placement.Y },
                ["Radius"] = 1f,
                ["Dir"] = new Dictionary<string, object?> { ["X"] = 0f, ["Y"] = 1f },
                ["AllianceId"] = 0L
            },
            // gather_GatherTile, Schema0/Food1/Level1: Amount157500.
            ["ResType"] = 1,
            ["Level"] = 1,
            ["Max"] = 157500d,
            ["Remain"] = Math.Max(0d, 157500d - city.Gathered * 50d),
            ["UpdateTime"] = 0L,
            ["Speed"] = 0d,
            ["Troops"] = Array.Empty<object>()
        };
    }

    private Dictionary<string, object?> Resources(CityState city) => store is PostgresNativeGameStore actor ? actor.BuildingResources(city.AccountId) : new()
    {
        ["Res"] = new[]
        {
            new Dictionary<string, object?> { ["Type"] = 1, ["Value"] = (long)city.Food },
            new Dictionary<string, object?> { ["Type"] = 2, ["Value"] = (long)city.Wood },
            new Dictionary<string, object?> { ["Type"] = 3, ["Value"] = (long)city.Stone },
            new Dictionary<string, object?> { ["Type"] = 4, ["Value"] = 0L },
            new Dictionary<string, object?> { ["Type"] = 5, ["Value"] = 0L }
        }
    };

    private Dictionary<string, object?> BuildingList(CityState city)
    {
        if(DurableBuildingActor is { } actor)return new(){["PlayerId"]=NativePlayerId,["BuildingSchema"]=ClientBuildingSchema,["MaxProgress"]=1,["List"]=actor.BuildingSnapshot(city.AccountId)};
        var farm = store.Farm(city.AccountId);
        var buildings = new List<object> { TownCenterInfo(city) };
        if (farm is not null) buildings.Add(FarmInfo(farm));
        buildings.AddRange(store.StarterBuildings(city.AccountId));
        return new() { ["PlayerId"] = NativePlayerId, ["BuildingSchema"] = ClientBuildingSchema,
            ["MaxProgress"] = 1, ["List"] = buildings.ToArray() };
    }

    private byte[] CommonReply(VersionedProtocolAdapter.GatewayFrame request, int code) =>
        protocol.Frame("ApiCommAck", new Dictionary<string, object?> { ["Api"] = request.ApiId, ["Code"] = code });

    private static Dictionary<string, object?> FarmInfo(NativeFarm farm, bool building = false) => new()
    {
        ["Id"] = farm.Id, ["Type"] = 2, ["Level"] = 1,
        ["Pos"] = new Dictionary<string, object?> { ["X"] = farm.X, ["Y"] = farm.Y },
        ["State"] = building || !farm.Completed ? 3 : 1,
        ["EndTime"] = farm.Completed && !building ? 0L : farm.BuildEndMs,
        ["CostTime"] = 2000L, ["SkinId"] = 0
    };

    private static Dictionary<string, object?> ProduceItem(string id, long value) => new()
    { ["Id"] = id, ["Res"] = new Dictionary<string, object?> { ["Type"] = 1, ["Value"] = value } };

    private byte[] ProduceSpeed(string accountId)
    {
        var farm = store.Farm(accountId);
        return protocol.Frame("ApiProduceSpeedNtf", new Dictionary<string, object?>
        {
            ["SpeedList"] = farm is null ? Array.Empty<object>() : new object[] { ProduceItem(farm.Id, 400L) },
            ["GenList"] = farm is null ? Array.Empty<object>() : new object[] { ProduceItem(farm.Id, farm.Food) }
        });
    }

    private static Dictionary<string, object?> TownCenterInfo(CityState city)
    {
        var position = NativeCityGeometry.TownCenterPosition();
        return new()
        {
                ["Id"] = "local-town-center",
                ["Type"] = 1,
                ["Pos"] = new Dictionary<string, object?>
                { ["X"] = position.X, ["Y"] = position.Y },
                ["Level"] = city.CityHallLevel,
                ["State"] = 1 // BuildingState.Normal in the verified client descriptor.
        };
    }
}
