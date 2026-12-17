using Rok.NormalQuestsV378;
using Rok.HospitalUpgradeV264;
using Rok.CityUpgradeV286;
using Rok.CityUpgradeV294;
using Rok.ResourceBuildingsV346;
using Rok.ResourceBuildingsV347;
using Rok.HospitalUpgradeV271;
using Rok.ConstructionV231;
using Rok.ConstructionV240;
using Rok.PowerV131;
using Rok.TrainingV105;
using Rok.TrainingWireV105;
using System.Net;
using System.Net.Sockets;
using System.Diagnostics;
using System.Collections.Concurrent;

// Handles selected 1.1.12.20 gateway messages; keeps the unrelated 17088 listener diagnostic.
public sealed class ScoutFeatureSocket(ILogger<ScoutFeatureSocket> logger,
    VersionedProtocolAdapter protocol, INativeGameStore store, TrainingStore training, NativePowerStore power,
    LocalGatewayDispatcher dispatcher, NativeWorldClock clock,NativeWorldMapAckDefaultV642 worldDefaults,ConstructionStore construction,HospitalUpgradeStore upgrades,CityUpgradeStore cities,ResourceBuildingStore resources,NormalQuestStore quests,Rok.Progression.NativeQuestRewardStore questItems,
    LocalSdkCredentialIssuer? credentials = null,NativeDispatcherDirectory? directory=null,NativeDungeonTransport? dungeonTransport=null,NativeTrainingCancellationStore? cancellation=null,LocalResourceProductionStore? production=null,LocalMailStore? mail=null,WorldMapService? world=null,NativeCharacterInitializer? characterInit=null,LocalQuestStore? localQuests=null,
    NativeSessionRegistry? sessions=null,LocalAccountStore? accountStore=null,LocalAllianceStore? alliances=null,LocalLgimStore? lgim=null) : BackgroundService
{
    private readonly NativeDungeonTransport? _dungeonTransport=dungeonTransport ?? (protocol.CompleteRegistry?new(protocol,protocol.SchemaPath):null);
    private readonly LocalSdkCredentialIssuer _credentials=credentials??LocalSdkPage.Issuer;
    private readonly byte[]? _gatewayGreeting = ParseGreeting(protocol, store);
    private readonly int _gatewayGreetingDelayMs = ParseGreetingDelay();
    private readonly byte[]? _gatewayFollowup = ParseFollowup(protocol);
    private readonly bool _nativeCipher = Environment.GetEnvironmentVariable("ROK_GATEWAY_GREETING_MESSAGE") == "SxNtf";
    private sealed record ConnectionWork(TcpClient Client, int Port, TaskCompletionSource Completion);
    private readonly ConcurrentDictionary<long, ConnectionWork> _connections = new();
    private readonly SemaphoreSlim _gatewaySlots = ConnectionSlots("ROK_GATEWAY_MAX_CONNECTIONS", 128);
    private readonly SemaphoreSlim _diagnosticSlots = ConnectionSlots("ROK_DIAGNOSTIC_MAX_CONNECTIONS", 16);
    // local-login-serial-v1: one login bootstrap at a time. The feature stores create their tables lazily inside the login
    // (CREATE TABLE IF NOT EXISTS); two first logins on a fresh database otherwise race in PostgreSQL and one connection dies.
    private static readonly SemaphoreSlim _loginGate=new(1,1);
    private readonly NativeQuestDisconnectFaultV550 _questFault = new();
    private readonly NativeItemResponseFault _itemFault = new();
    private long _nextConnectionId;
    private readonly TcpListener[] _listeners =
    [
        new(IPAddress.Loopback, 3101),
        new(IPAddress.Loopback, 17088)
    ];

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        // Test switch ROK_TEST_GATEWAY_DROP (docs/specs/reconnect.md): the control pipe may abort open 3101 connections.
        using var gatewayDrop = LocalGatewayTestDrop.Enabled ? LocalGatewayTestDrop.Register(DropGatewayConnections) : null;
        try
        {
            // Include startup in the cleanup scope: failure to bind the second
            // listener must release an already opened first listener.
            foreach (var listener in _listeners)
            {
                listener.Start();
                logger.LogInformation("Listening on 127.0.0.1:{Port}",
                    ((IPEndPoint)listener.LocalEndpoint).Port);
            }
            await Task.WhenAll(_listeners.Select(listener => AcceptAsync(listener, lifetime)));
        }
        finally
        {
            lifetime.Cancel();
            foreach (var listener in _listeners) listener.Stop();
            // Accept loops have ended; no new work can enter the registry.
            // Closing streams also wakes pending reads/writes on shutdown.
            var pending = _connections.Values.ToArray();
            foreach (var work in pending) work.Client.Dispose();
            await Task.WhenAll(pending.Select(work => work.Completion.Task));
        }
    }

    private async Task AcceptAsync(TcpListener listener, CancellationTokenSource lifetime)
    {
        var stoppingToken = lifetime.Token;
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var slots = port == 3101 ? _gatewaySlots : _diagnosticSlots;
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await listener.AcceptTcpClientAsync(stoppingToken); }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
                catch (SocketException error) when (!stoppingToken.IsCancellationRequested &&
                    error.SocketErrorCode is SocketError.ConnectionReset or SocketError.ConnectionAborted)
                {
                    // Windows may report a peer reset before accept returns a
                    // TcpClient. It has no owned connection or admission slot.
                    logger.LogInformation("Local peer ended before accept on {Port}: {SocketCode}",
                        port, error.SocketErrorCode);
                    continue;
                }
                if (!slots.Wait(0))
                {
                    client.Dispose();
                    logger.LogInformation("Rejected local connection on {Port}: connection limit reached", port);
                    continue;
                }
                var id = Interlocked.Increment(ref _nextConnectionId);
                var work = new ConnectionWork(client, port, new(TaskCreationOptions.RunContinuationsAsynchronously));
                if (!_connections.TryAdd(id, work))
                {
                    client.Dispose(); slots.Release();
                    throw new InvalidOperationException("Duplicate local connection identity");
                }
                // Keep synchronous protocol/SQLite work off the accept loop. The
                // registered completion is inserted before scheduling, so even an
                // immediately closing peer cannot escape shutdown tracking.
                _ = Task.Run(() => HandleOwnedClientAsync(id, port, work, slots, stoppingToken));
            }
        }
        catch
        {
            // A fatal listener failure must stop its sibling before WhenAll
            // can finish; otherwise an idle listener would hide the failure.
            lifetime.Cancel();
            throw;
        }
    }

    private int DropGatewayConnections()
    {
        var dropped = LocalGatewayTestDrop.Abort(_connections.Values.Where(work => work.Port == 3101).Select(work => work.Client).ToArray());
        logger.LogInformation("Test switch aborted {Count} gateway connections on 3101", dropped);
        return dropped;
    }

    private async Task HandleOwnedClientAsync(long id, int port, ConnectionWork work,
        SemaphoreSlim slots, CancellationToken stoppingToken)
    {
        try
        {
            using (var client = work.Client)
            {
                logger.LogInformation("Accepted local game connection {ConnectionId} on {Port}", id, port);
                if (port == 3101 && _gatewayGreeting is { Length: > 0 })
                {
                    if (_gatewayGreetingDelayMs > 0)
                        await Task.Delay(_gatewayGreetingDelayMs, stoppingToken);
                    await client.GetStream().WriteAsync(_gatewayGreeting, stoppingToken);
                    logger.LogInformation("Sent experimental gateway greeting of {Count} bytes", _gatewayGreeting.Length);
                }
                if (port == 3101 && _gatewayFollowup is { Length: > 0 })
                {
                    await Task.Delay(1500, stoppingToken);
                    await client.GetStream().WriteAsync(_gatewayFollowup, stoppingToken);
                    logger.LogInformation("Sent experimental gateway followup of {Count} bytes", _gatewayFollowup.Length);
                }
                if (port == 3101)
                {
                    await HandleGatewayAsync(client, protocol, dispatcher, clock,worldDefaults, logger, _nativeCipher, _credentials, directory, _dungeonTransport, training, power, construction, upgrades, cities, resources, quests, questItems, _questFault, _itemFault, cancellation, production, mail, world, characterInit, localQuests, sessions, accountStore, id, alliances, lgim, stoppingToken);
                    return;
                }
                var elapsed = Stopwatch.StartNew();
                var buffer = new byte[4096];
                try
                {
                    using var readTimeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                    readTimeout.CancelAfter(TimeSpan.FromSeconds(30));
                    var count = await client.GetStream().ReadAsync(buffer, readTimeout.Token);
                    if (count == 0)
                    {
                        logger.LogInformation("Client closed {Port} without data after {ElapsedMs} ms",
                            port, elapsed.ElapsedMilliseconds);
                        return;
                    }
                    var format = count >= 3 && buffer[0] == 0x16 && buffer[1] == 0x03
                        ? "tls-client-hello"
                        : count >= 4 && buffer.AsSpan(0, 4).SequenceEqual("GET "u8)
                            ? "http-get"
                            : count >= 4 && buffer.AsSpan(0, 4).SequenceEqual("POST"u8)
                                ? "http-post"
                                : "binary-or-other";
                    logger.LogInformation("First block on {Port}: {Count} bytes, {Format}",
                        port, count, format);
                }
                catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
                {
                    logger.LogInformation("No client data on {Port} after {ElapsedMs} ms", port,
                        elapsed.ElapsedMilliseconds);
                }
                catch (IOException error)
                {
                    var socketCode = (error.InnerException as SocketException)?.SocketErrorCode.ToString() ?? "other";
                    logger.LogInformation("Read ended on {Port} after {ElapsedMs} ms with {SocketCode}",
                        port, elapsed.ElapsedMilliseconds, socketCode);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        catch (Exception error) when (stoppingToken.IsCancellationRequested &&
            error is IOException or SocketException or ObjectDisposedException) { }
        catch (Exception error)
        {
            // One peer (including greeting/write failures) cannot terminate
            // either accept loop. Never log packet/account data here.
            logger.LogInformation("Local connection {ConnectionId} on {Port} ended with {ErrorType}",
                id, port, error.GetType().Name);
        }
        finally
        {
            work.Client.Dispose();
            slots.Release();
            _connections.TryRemove(id, out _);
            work.Completion.TrySetResult();
            logger.LogInformation("Closed local game connection {ConnectionId} on {Port}", id, port);
        }
    }

    // Component checks drive one accepted loopback connection through the exact
    // regular gateway handler without binding the fixed native ports.
    internal Task RunGatewayForComponentCheck(TcpClient client, CancellationToken stoppingToken) =>
        HandleGatewayAsync(client, protocol, dispatcher, clock,worldDefaults, logger, _nativeCipher, _credentials, directory, _dungeonTransport, training, power, construction, upgrades, cities, resources, quests, questItems, _questFault, _itemFault, cancellation, production, mail, world, characterInit, localQuests, sessions, accountStore, Interlocked.Increment(ref _nextConnectionId), alliances, lgim, stoppingToken);

    private static SemaphoreSlim ConnectionSlots(string name, int fallback)
    {
        var value = Environment.GetEnvironmentVariable(name);
        var limit = fallback;
        if (!string.IsNullOrEmpty(value) && (!int.TryParse(value, out limit) || limit is < 1 or > 4096))
            throw new InvalidOperationException($"{name} must be between 1 and 4096.");
        return new(limit, limit);
    }

    private static async Task HandleGatewayAsync(TcpClient client, VersionedProtocolAdapter protocol,
        LocalGatewayDispatcher dispatcher, NativeWorldClock clock,NativeWorldMapAckDefaultV642 worldDefaults, ILogger logger, bool encrypted,
        LocalSdkCredentialIssuer credentials, NativeDispatcherDirectory? directory,NativeDungeonTransport? dungeonTransport,TrainingStore training,NativePowerStore power,ConstructionStore construction,HospitalUpgradeStore upgrades,CityUpgradeStore cities,ResourceBuildingStore resources,NormalQuestStore quests,Rok.Progression.NativeQuestRewardStore questItems,NativeQuestDisconnectFaultV550 questFault,NativeItemResponseFault itemFault,NativeTrainingCancellationStore? cancellation,LocalResourceProductionStore? production,LocalMailStore? mail,WorldMapService? world,NativeCharacterInitializer? characterInit,LocalQuestStore? localQuests,NativeSessionRegistry? sessions,LocalAccountStore? accounts,long connectionId,LocalAllianceStore? alliances,LocalLgimStore? lgim,CancellationToken stoppingToken)
    {
        var stream = client.GetStream();
        var containerMode = Environment.GetEnvironmentVariable("ROK_GATEWAY_CONTAINER");
        if (!string.IsNullOrEmpty(containerMode)) logger.LogInformation("Native container acceptance profile: {Mode}", containerMode);
        var buffer = new byte[64 * 1024];
        var buffered = 0;
        var first = true;
        var tracedPrefix = false;
        var malformedFrames = 0;
        var nativeSession = false;
        var authentication = new NativeGatewaySession(credentials,directory is null?null:directory.Resolve);
        var actorBound=false;
        var sessionRegistered=false;
        var loginHeld=false;
        var coordinateRoutes = new NativeCoordinateRouteWireV860(protocol);
        var idleNet = LocalIdleCatalog.Open(protocol); // local-idle-requests-v2; null when idleRequests.catalog is off
        var fogFixturePath = Environment.GetEnvironmentVariable("ROK_NATIVE_FOG_FIXTURE");
        using var fogFixture = fogFixturePath is null ? null : new ScoutFogProbeWire(protocol, fogFixturePath);
        var progressionCommandPrefix="native-xp:"+Guid.NewGuid().ToString("N")+":";
        long progressionCommandSequence=0;
        long talentCommandSequence=0;
        long pageCommandSequence=0;
        long skillCommandSequence=0;
        var heroXpTrace=new NativeHeroXpRequestTrace(protocol,logger);
        var talentTrace=new NativeTalentAllocationRequestTrace(logger);
        var cipherFixtureRecorded = false;
        // Opposite directions of the original client's initEncrypt(K2, K1).
        var receiveCipher = encrypted ? new NativeTransportCipher(67890U / 3 + 10086U) : null;
        var sendCipher = encrypted ? new NativeTransportCipher((12345U >> 1) + 1024U) : null;
        var elapsed = Stopwatch.StartNew();
        using var connectionLifetime = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        using var writeGate = new SemaphoreSlim(1, 1);
        // Serialize inventory snapshots and events through successful writes.
        // No103 is sent before105, and a repeated105 cannot be overtaken by103.
        using var inventoryGate=new SemaphoreSlim(1,1);
        Task? farmCompletion = null;
        Task? worldTicks = null;
        Task? fogUpdates = null;
        Task? authExpiry = null;
        Task? trainingTicks=null;
        long trainingCursor=0;
        var trainingWire=new NativeTrainingWire(protocol,training,cancellation){Log=text=>logger.LogInformation("{TrainingClaim}",text)};
        // Own rule local-hospital-v1: healing and wounded, only with the hospital switch.
        var hospitalWire=LocalHospitalService.Current is { } hospitalStore?new LocalHospitalWire(protocol,hospitalStore,trainingWire):null;
        long hospitalCursor=0;
        var powerWire=new NativePowerWire(protocol,power);
        var questWire=new NativeQuestItemsWireV404(protocol,quests,questItems);
        var constructionWire=new ResourceBuildingWire(protocol,construction,upgrades,cities,resources);
        var speedupWire=new NativeBuildingSpeedupWire(protocol,cities);
        var purchaseWire=new NativeItemPurchaseWire(protocol,cities);
        var resourceItemWire=new NativeResourceItemWire(protocol,cities);
        using var buildQueueWire=LocalBuildQueueWire.Create(protocol);
        using var buildQueueRentals=buildQueueWire is not null && LocalBuildQueue.Current is {Rental:true} && Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION") is {} rentalConnection
            ?new LocalRewardGranter(rentalConnection,_=>false):null;
        var productionWire=production is null?null:new LocalResourceProductionWire(protocol,production);
        var fakePaymentWire=new LocalFakePaymentWire(protocol,cities); // local-fake-payment-v1
        var vipWire=new LocalVipWire(protocol,cities); // local-vip-v1
        // local-item-use-v1: chests, choice chests (97/99), action point items, rename cost (docs/local-rules/items.md).
        var itemUseWire=LocalItemUseStore.Current is { } itemUseStore?new LocalItemUseWire(protocol,itemUseStore):null;
        var vipShopWire=new LocalVipShopWire(protocol,cities,vipWire); // local-item-shop-v1, local-vip-shop-v1
        var commanderWire=LocalCommanderService.Current is { } commanderStore?new LocalCommanderWire(protocol,commanderStore):null;
        var equipmentWire=LocalEquipmentService.Current is { } equipmentStore?new LocalEquipmentWire(protocol,equipmentStore):null; // local-equipment-v1
        // local-formation-v1 (docs/local-rules/formation.md): needs local-commanders-v1 (HeroInfo.Formation in the overlay).
        var formationWire=LocalFormationService.Current is { } formationStore && LocalCommanderService.Current is { } formationCommanders
            ?new LocalFormationWire(protocol,formationStore,formationCommanders,LocalWarBookStore.Current,LocalHeroTravelStore.Current,
                LocalFormationDispatchStore.Current):null;
        // local-scout-v1 (docs/local-rules/scouts.md): scout slots, exploration, persistent fog; replaces the intro-only scout.
        var scoutWire=world is not null && LocalScoutService.Current is { } scoutService?new LocalScoutWire(protocol,scoutService,clock):null;
        Task? scoutTicks=null;long scoutCursor=0;
        var fteWire=scoutWire is null && LocalFteStore.Current is {Rules.Scouting:true} fteStore?new LocalFteWire(protocol,fteStore,clock):null; // local-fte-v1
        // local-achievements-v1/local-battle-pass-v1: views, claims and periodic progress pushes.
        var progressWire=LocalProgressService.Current is { } progressStore?new LocalProgressWire(protocol,progressStore):null;
        Task? progressTicks=null;LocalAchievementView? achievementsSent=null;LocalPassView? passSent=null;LocalMiniPassView? miniSent=null;
        using var progressGate=new SemaphoreSlim(1,1);
        // local-mail-v1: durable mailbox, cross-session push through its outbox.
        var mailWire=mail is null?null:new LocalMailWire(protocol,mail);
        Task? mailTicks=null;long mailCursor=0;var mailLive=false;
        using var mailGate=new SemaphoreSlim(1,1);
        // local-events-v1: event list/player state, rewards through the WP-X granter.
        var eventWire=LocalEventService.Current is { } eventStore?new LocalEventWire(protocol,eventStore):null;
        // local-arena-v1 / local-lyceum-v1 (LocalArenaWire.cs, LocalLyceumWire.cs): Sunset Canyon, Lyceum of Wisdom.
        var arenaWire=LocalArenaStore.Current is { } arenaStore?new LocalArenaWire(protocol,arenaStore):null;
        // local-amber-trials-v1: Daybreak Trials (arena_pve); the lineup may use this connection's home units.
        var trialsWire=LocalAmberTrials.Current is { } trialsCore?new LocalAmberTrialsWire(protocol,trialsCore):null;
        if(trialsWire is not null)trialsWire.HomeUnits=()=>authentication.Actor is null?[]:trainingWire.Snapshot(authentication.Actor).UnitStocks.Select(u=>(u.Unit,u.Count)).ToArray();
        var lyceumWire=LocalLyceumStore.Current is { } lyceumStore?new LocalLyceumWire(protocol,lyceumStore):null;
        // local-endgame-v1: realms, kingdom migration, crystal technology, minimal KvK (docs/local-rules/endgame.md).
        var endgameWire=LocalEndgameService.Current is { } endgameStore?new LocalEndgameWire(protocol,endgameStore):null;
        if(endgameWire is not null && mail is not null)endgameWire.Store.Mail??=mail; // local-kvk-season-v1 reward mails, king's gifts
        Task? endgameTicks=null;var endgameTick=new LocalEndgameWire.TickState();
        // local-rankings-v1: kingdom leaderboards 227/220 (docs/local-rules/rankings.md).
        var rankingWire=LocalRankingService.Current is { } rankingStore?new LocalRankingWire(protocol,rankingStore):null;
        // local-instances-v1 + local-expedition-v1 (docs/local-rules/instances.md, expedition.md): instance maps and Expedition.
        var instanceTransport=dungeonTransport is null?null:new LocalInstanceTransport(protocol,dungeonTransport);
        var expeditionWire=instanceTransport is not null && LocalExpeditionService.Current is { } expeditionStore
            ?new LocalExpeditionWire(protocol,expeditionStore,instanceTransport,LocalInstanceRegistry.Shared,LocalCommanderService.Current):null;
        // local-ark-v1 (docs/local-rules/ark-of-osiris.md): Ark of Osiris registration, matching, results.
        var arkWire=LocalArkService.Current is { } arkStore?new LocalArkWire(protocol,arkStore):null;
        // local-ark-battlefield-v1: the battlefield map of a running slot (Room.Dungeon, 3010/3014/3005 of an AllianceBattle instance).
        var arkBattlefield=arkWire is not null && instanceTransport is not null && LocalArkService.Battlefield is { } arkMap
            ?new LocalArkBattlefield(protocol,arkWire.Store,arkMap,instanceTransport,LocalInstanceRegistry.Shared):null;
        if(arkWire is not null)arkWire.Battlefield=arkBattlefield;
        // The battlefield troop pool: this character's idle home units (training snapshot) at entry.
        if(arkBattlefield is not null)arkBattlefield.HomeUnits=()=>authentication.Actor is null?[]:trainingWire.Snapshot(authentication.Actor).UnitStocks.Select(u=>(u.Unit,u.Count)).ToArray();
        // local-ceroli-v1 (docs/local-rules/ceroli.md): Ceroli Crisis lobby and TeamDungeon instance maps.
        var ceroliWire=instanceTransport is not null && LocalCeroliService.Current is { } ceroliStore
            ?new LocalCeroliWire(protocol,ceroliStore,instanceTransport,LocalInstanceRegistry.Shared):null;
        if(ceroliWire is not null)ceroliWire.Heroes=()=>ExpeditionHeroes(); // local-ceroli-v1: commander of the player's map troop
        Task? eventTicks=null;string? eventStamp=null;string? eventPlayerStamp=null;
        using var eventGate=new SemaphoreSlim(1,1);
        (long Account,long Character)? MailActor()=>authentication.Actor is PostgresNativeGameStore actor &&
            long.TryParse(actor.AppUid,out var account) && actor.PlayerId>1_000_000?(account,actor.PlayerId-1_000_000):null;
        // ApiDyConstNtf replaces the client's whole DyConst table, so one frame carries every const: local-world-discovery-v1
        // auto_explore_ab, local-world-pve-v1 Report_Stat_Show, local-amber-card-v1 can_build_green_crystal_ore.
        bool? amberGate=null; // can_build_green_crystal_ore as last sent (null: nothing sent yet)
        byte[] DyConstFrame(long? character)
        {
            var unlocked=character is { } c && LocalShopExtras.Current?.AmberMineUnlocked(c)==true;
            var frame=LocalEndgameWire.MergeExtraMineDyConst(protocol,LocalWorldPveWire.MergeDyConst(protocol,scoutWire?.DyConstFrame()??[]),unlocked);
            // Withdrawing the key needs a table-replacing frame, even an empty one.
            if(frame.Length==0 && amberGate==true)frame=protocol.Frame("ApiDyConstNtf",new Dictionary<string,object?>{["Consts"]=Array.Empty<object>()});
            amberGate=unlocked;
            return frame;
        }
        // local-crystal-v1/local-amber-v1 season end (LocalEndgameWire.SeasonChange). Completed jobs of the Crystal Mines are
        // imported into the progress and quest journals first; both imports are idempotent.
        void SeasonChange(long account,long character)
        {
            try
            {
                if(endgameWire!.SeasonChange(character,()=>
                   {
                       try{eventWire?.Store.Bus?.Collect(character);localQuests?.Read(account,character);}
                       catch(Exception error) when(error is not OperationCanceledException)
                       {logger.LogWarning("Journal import before the season end failed: {ErrorType}",error.GetType().Name);}
                   }))
                    logger.LogInformation("Lost Kingdom season end: season resources and Crystal Mines removed");
            }
            catch(Exception error) when(error is InvalidDataException or InvalidOperationException or Npgsql.NpgsqlException)
            {logger.LogError("Season-end removal failed: {ErrorType}",error.GetType().Name);}
        }
        // Own rule local-quests-v1 replaces the single-quest wire when ROK_LOCAL_GAME_RULES enables it.
        var localQuestWire=localQuests is null?null:new LocalQuestWire(protocol,localQuests);
        Task? questTicks=null;
        var localSpeedupWire=new LocalSpeedupWire(protocol,cities); // local-speedup-v1
        // Own rule local-alliance-v1: alliances, help, game-socket chat and the cross-session event outbox.
        var allianceWire=alliances is null?null:new LocalAllianceWire(protocol,alliances)
        {
            CastlePosition=world is null?null:c=>world.Registry.Get(Rok.Persistence.WorldCharIds.Castle(c)) is { } o?(o.X,o.Y):null // fix/garrison-3
        };
        // Own rule local-lgim-v1: LoginAck carries the local LGIM address and personal chat token.
        var lgimWire=lgim is null?null:new LocalLgimWire(protocol,lgim);
        // local-forum-sdk-v1 (test switch): LoginAck.CommunityEnv non-empty -> original forum SDK path with local endpoints.
        var forumWire=LocalForumSdk.Enabled?new LocalForumSdkWire(protocol,message=>logger.LogInformation("{Message}",message)):null;
        // local-avatars-v1: ApiReAvatarReq, skin instruction links, avatar favourites; own avatar in LoginAck/PlayerInfoAck.
        var avatarWire=LocalAvatarStore.Current is { } avatarStore?new LocalAvatarWire(protocol,avatarStore):null;
        Task? allianceTicks=null;long allianceCursor=0;long onlineCharacter=0;
        Task? constructionTicks=null;long constructionCursor=0;long upgradeCursor=0;long cityUpgradeCursor=0;long resourceBuildingCursor=0;
        // local-marches-v1 (docs/local-rules/marches.md): march engine and gathering on the shared world map.
        var marchWire=world is not null && LocalMarchService.Current is { } marchService?new LocalMarchWire(marchService):null;
        // local-combat-v1 (docs/local-rules/combat.md): barbarian search, PVE info and report APIs.
        var combatWire=marchWire?.Service.Combat is not null?new LocalCombatWire(marchWire.Service):null;
        // local-pvp-v1 (docs/local-rules/pvp.md): rallies, garrison, city wall, peace shields.
        var pvpWire=marchWire?.Service.Pvp is not null?new LocalPvpWire(marchWire.Service):null;
        Task? marchTicks=null;long marchCursor=0;
        // Shared world map (local-world-v1): per-connection view and pushed changes.
        WorldMapSession? worldSession=null;Task? worldPush=null;
        async Task SendWorldChanges()
        {
            try
            {
                await foreach(var bytes in worldSession!.Outbox.ReadAllAsync(connectionLifetime.Token))
                    if(authentication.HasLiveGame)await WriteReply(bytes);
            }
            catch(OperationCanceledException) when(connectionLifetime.IsCancellationRequested){}
            catch(Exception error) when(error is IOException or ObjectDisposedException){logger.LogInformation("World fan-out client disconnected");}
        }
        async Task SendFogDiagnosticUpdates()
        {
            try
            {
                using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(100));
                while (await timer.WaitForNextTickAsync(connectionLifetime.Token))
                {
                    if (!authentication.HasLiveGame) continue;
                    if (fogFixture?.PollDiagnosticUpdate() is { } notification)
                    {
                        await WriteReply(notification);
                        fogFixture.ConfirmDelivery();
                        logger.LogInformation("SCOUT_FOG_DIAGNOSTIC_UPDATE x=7 y=13 api=1039");
                    }
                }
            }
            catch (OperationCanceledException) when (connectionLifetime.IsCancellationRequested) { }
            catch (Exception error)
            {
                logger.LogError("Fog diagnostic delivery failed: {ErrorType} {Reason}", error.GetType().Name, error.Message);
                connectionLifetime.Cancel(); client.Dispose();
            }
        }
        async Task SendConstructionTicks()
        {
            try
            {
                // A transient database error (e.g. 53300 too many clients) must not drop the player:
                // cursors only advance after a delivered snapshot, so the next round simply retries.
                while(true)
                {
                try
                {
                using var timer=new PeriodicTimer(TimeSpan.FromMilliseconds(100));
                while(await timer.WaitForNextTickAsync(connectionLifetime.Token))
                {
                    if(!authentication.HasLiveGame)continue;
                    var snapshot=constructionWire.Snapshot(authentication.Actor,constructionCursor);
                    if(snapshot.Cursor>constructionCursor)
                    {
                        if(snapshot.Jobs.Length>0)await WriteReply(constructionWire.Sync(snapshot));
                        constructionCursor=snapshot.Cursor;
                    }
                    var upgrade=constructionWire.UpgradeSnapshot(authentication.Actor,upgradeCursor);
                    if(upgrade.Cursor>upgradeCursor)
                    {
                        if(upgrade.Jobs.Length>0)await WriteReply(constructionWire.UpgradeSync(upgrade));
                        upgradeCursor=upgrade.Cursor;
                    }
                    // API102 and the background pump share snapshot/cursor ownership.
                    // Otherwise item103 can refresh the original UI against an old211.
                    await inventoryGate.WaitAsync(connectionLifetime.Token);
                    try
                    {
                        var city=constructionWire.CitySnapshot(authentication.Actor,cityUpgradeCursor);
                        if(city.Cursor>cityUpgradeCursor)
                        {
                            if(city.Jobs.Length>0)await WriteReply(constructionWire.CitySync(city));
                            cityUpgradeCursor=city.Cursor;
                        }
                    }
                    finally{inventoryGate.Release();}
                    var resource=constructionWire.ResourceSnapshot(authentication.Actor,resourceBuildingCursor);
                    if(resource.Cursor>resourceBuildingCursor)
                    {
                        if(resource.Jobs.Length>0)await WriteReply(constructionWire.ResourceSync(resource));
                        resourceBuildingCursor=resource.Cursor;
                    }
                }
                break;
                }
                catch(Npgsql.NpgsqlException error) when(!connectionLifetime.IsCancellationRequested)
                {
                    logger.LogWarning("Construction delivery retried after database error: {ErrorType} {Reason}",error.GetType().Name,error.Message);
                    await Task.Delay(TimeSpan.FromSeconds(1),connectionLifetime.Token);
                }
                }
            }
            catch(OperationCanceledException) when(connectionLifetime.IsCancellationRequested){}
            catch(Exception error) when(error is IOException or ObjectDisposedException){logger.LogInformation("Native construction client disconnected");}
            catch(Exception error){logger.LogError("Construction delivery failed: {ErrorType} {Reason}",error.GetType().Name,error.Message);connectionLifetime.Cancel();client.Dispose();}
        }
        PowerSnapshot? deliveredPower=null;
        using var trainingGate=new SemaphoreSlim(1,1);
        async Task SendTrainingTicks()
        {
            try
            {
                using var timer=new PeriodicTimer(TimeSpan.FromMilliseconds(250));
                while(await timer.WaitForNextTickAsync(connectionLifetime.Token))
                {
                    if(!authentication.HasLiveGame)continue;
                    await trainingGate.WaitAsync(connectionLifetime.Token);
                    try
                    {
                        var snapshot=trainingWire.Snapshot(authentication.Actor);
                        if(snapshot.Cursor>trainingCursor){await WriteReply(trainingWire.Sync(snapshot));trainingCursor=snapshot.Cursor;}
                        if(hospitalWire is not null)
                        {
                            var hospital=hospitalWire.Snapshot(authentication.Actor,hospitalCursor);
                            if(hospital.Cursor>hospitalCursor){await WriteReply(hospitalWire.Sync(hospital));hospitalCursor=hospital.Cursor;}
                        }
                    }
                    finally{trainingGate.Release();}
                }
            }
            catch(OperationCanceledException) when(connectionLifetime.IsCancellationRequested){}
            catch(Exception error) when(error is IOException or ObjectDisposedException){logger.LogInformation("Native training client disconnected");}
            catch(Exception error){logger.LogError("Training delivery failed: {ErrorType} {Reason}",error.GetType().Name,error.Message);connectionLifetime.Cancel();client.Dispose();}
        }
        Task? buildingTicks = null;
        Task? researchTicks=null;long researchCursor=0;
        using var researchGate=new SemaphoreSlim(1,1);
        async Task SendResearchTicks()
        {
            try
            {
                using var timer=new PeriodicTimer(TimeSpan.FromMilliseconds(250));
                while(await timer.WaitForNextTickAsync(connectionLifetime.Token))
                {
                    if(!authentication.HasLiveGame)continue;
                    await researchGate.WaitAsync(connectionLifetime.Token);
                    try
                    {
                        var progress=dispatcher.ResearchProgress(researchCursor);
                        if(progress.Bytes is not null){await WriteReply(progress.Bytes);researchCursor=progress.Cursor;}
                    }
                    finally{researchGate.Release();}
                }
            }
            catch(OperationCanceledException) when(connectionLifetime.IsCancellationRequested){}
            catch(Exception error) when(error is IOException or ObjectDisposedException){logger.LogInformation("Native research client disconnected");}
            catch(Exception error){logger.LogError("Research delivery failed: {ErrorType} {Reason}",error.GetType().Name,error.Message);connectionLifetime.Cancel();client.Dispose();}
        }
        // local-kvk-season-v1 / local-kingdom-titles-v1: cross-session pushes (titles, buffs, territory), coin delivery, settlement.
        async Task SendEndgameTicks()
        {
            try
            {
                using var timer=new PeriodicTimer(TimeSpan.FromMilliseconds(2000));
                while(await timer.WaitForNextTickAsync(connectionLifetime.Token))
                {
                    if(!authentication.HasLiveGame || endgameWire is null || MailActor() is not { } actor)continue;
                    byte[] bytes;
                    try{bytes=endgameWire.Tick(actor.Account,actor.Character,endgameTick);}
                    catch(Exception error) when(error is InvalidDataException or InvalidOperationException or KeyNotFoundException or Npgsql.NpgsqlException)
                    {logger.LogInformation("Endgame tick skipped: {ErrorType} {Reason}",error.GetType().Name,error.Message);continue;}
                    if(bytes.Length>0)await WriteReply(bytes);
                    // local-amber-card-v1: card expiry or a season change flips the client's Heliamber Mine (Extra) gate in the session.
                    if(LocalShopExtras.Current is {AmberCardId:>0} amberShop && amberGate is { } sent)
                    {
                        byte[] gate;
                        try{gate=amberShop.AmberMineUnlocked(actor.Character)!=sent?DyConstFrame(actor.Character):[];}
                        catch(Exception error) when(error is InvalidDataException or InvalidOperationException or Npgsql.NpgsqlException)
                        {logger.LogInformation("Heliamber gate tick skipped: {ErrorType} {Reason}",error.GetType().Name,error.Message);continue;}
                        if(gate.Length>0)await WriteReply(gate);
                    }
                    // local-amber-trials-v1: Valor, mine 50 level, passed stage and daily flag follow mine upgrades and the UTC day.
                    if(trialsWire is not null && trialsWire.Trials.Active(actor.Character))
                    {
                        byte[] info;
                        try{info=trialsWire.InfoNtfIfChanged(actor.Character);}
                        catch(Exception error) when(error is InvalidDataException or InvalidOperationException or Npgsql.NpgsqlException)
                        {logger.LogInformation("Trials info tick skipped: {ErrorType} {Reason}",error.GetType().Name,error.Message);continue;}
                        if(info.Length>0)await WriteReply(info);
                    }
                }
            }
            catch(OperationCanceledException) when(connectionLifetime.IsCancellationRequested){}
            catch(Exception error) when(error is IOException or ObjectDisposedException){logger.LogInformation("Native endgame client disconnected");}
        }
        async Task SendAllianceTicks()
        {
            try
            {
                using var timer=new PeriodicTimer(TimeSpan.FromMilliseconds(300));
                while(await timer.WaitForNextTickAsync(connectionLifetime.Token))
                {
                    if(!authentication.HasLiveGame || allianceWire is null)continue;
                    var progress=allianceWire.Deliver(authentication.Actor,allianceCursor);
                    if(progress.Bytes is not null)await WriteReply(progress.Bytes);
                    allianceCursor=progress.Cursor;
                    // Own rule: live alliance power for an open alliance window (alliance.powerRefresh).
                    if(onlineCharacter!=0 && allianceWire.PowerRefresh(onlineCharacter) is {} powerRefresh)await WriteReply(powerRefresh);
                }
            }
            catch(OperationCanceledException) when(connectionLifetime.IsCancellationRequested){}
            catch(Exception error) when(error is IOException or ObjectDisposedException){logger.LogInformation("Native alliance client disconnected");}
            catch(Exception error){logger.LogError("Alliance delivery failed: {ErrorType} {Reason}",error.GetType().Name,error.Message);connectionLifetime.Cancel();client.Dispose();}
        }
        Task? itemTicks=null;
        long itemCursor=0;
        long heroCursor=0;
        bool itemBootstrapped=false,heroBootstrapped=false;
        // local-speedup-v1 (own rules, docs/local-rules/speedups.md): speedup items on
        // constructions/trainings/researches, gem completion, cancel, instant starts.
        // Returns false when the frame stays with the previous handlers.
        async Task<bool> LocalSpeedupFrame(VersionedProtocolAdapter.GatewayFrame frame)
        {
            var actor=authentication.Actor;var key=Guid.NewGuid().ToString("N");
            if(frame.ApiName=="ApiCancelBuildingProgReq")
            {
                await inventoryGate.WaitAsync(connectionLifetime.Token);
                try{if(localSpeedupWire.Cancel(frame,actor,key) is not {} cancelled)return false;await WriteReply(cancelled);return true;}
                finally{inventoryGate.Release();}
            }
            if(LocalSpeedupWire.GemTarget(frame,out var gemId) is {} gemTarget)
            {
                await inventoryGate.WaitAsync(connectionLifetime.Token);
                try
                {
                    var result=localSpeedupWire.Gems(gemTarget,gemId!,actor,key);
                    if(!result.Success){await WriteReply(localSpeedupWire.Ack(frame.ApiId,LocalSpeedupWire.Code(result.Reason)));return true;}
                    using var response=new MemoryStream();
                    if(result.Target=="city")
                    {
                        var city=constructionWire.CitySnapshot(actor,cityUpgradeCursor);
                        if(city.Cursor<=cityUpgradeCursor || !city.Jobs.Any(j=>j.Id==result.JobId))throw new InvalidDataException("Committed gem completion delivery absent");
                        response.Write(constructionWire.CitySync(city));cityUpgradeCursor=city.Cursor;
                    }
                    else if(result.Target=="construction")
                        response.Write(constructionWire.Sync(new(0,constructionWire.Snapshot(actor,0,true).Jobs.Where(j=>j.Id==result.JobId).ToArray())));
                    else if(result.Target=="training")response.Write(trainingWire.Sync(trainingWire.Snapshot(actor)));
                    else if(localSpeedupWire.TechniqueNode(actor,gemId!) is {} node)response.Write(protocol.Frame("ApiTechniqueSeckillAck",node));
                    response.Write(localSpeedupWire.Resources(actor));
                    if(result.Target!="research")response.Write(localSpeedupWire.Ack(frame.ApiId,1));
                    await WriteReply(response.ToArray());return true;
                }
                finally{inventoryGate.Release();}
            }
            if(LocalSpeedupWire.IsInstantStart(frame))
            {
                // Normal start under its own gate, then gem completion of that job.
                var plain=localSpeedupWire.WithoutSeckill(frame);byte[] started;var training=LocalSpeedupWire.IsTrainingStart(frame);
                if(training)
                {
                    await trainingGate.WaitAsync(connectionLifetime.Token);
                    try{started=trainingWire.Reply(plain,actor,out var delivered);if(delivered is {} cursor)trainingCursor=cursor;}
                    finally{trainingGate.Release();}
                }
                else
                {
                    await researchGate.WaitAsync(connectionLifetime.Token);
                    try{started=dispatcher.Reply(plain)??[];}
                    finally{researchGate.Release();}
                }
                using var response=new MemoryStream();response.Write(started);
                // The start Ack may follow the troop/resource notifications (310: ApiCastleDetailTroopNtf first).
                var startAck=frame.ApiName switch{"ApiTrainingBeginReq"=>"ApiTrainingBeginAck","ApiPromoteBeginReq"=>"ApiPromoteBeginAck",_=>"ApiTechniqueUpgradeAck"};
                var startedFrames=new List<string?>();
                for(var offset=0;offset<started.Length && protocol.TryDecodeFrame(started.AsSpan(offset),out var decoded,out var used) && used>0;offset+=used)startedFrames.Add(decoded?.ApiName);
                if(startedFrames.Contains(startAck))
                {
                    await inventoryGate.WaitAsync(connectionLifetime.Token);
                    try
                    {
                        var result=localSpeedupWire.Gems(LocalSpeedupWire.InstantTarget(frame),LocalSpeedupWire.InstantId(frame),actor,key);
                        logger.LogInformation("Local instant start {Api}: {Reason}",frame.ApiName,result.Reason);
                        if(result.Success)
                        {
                            if(training)response.Write(trainingWire.Sync(trainingWire.Snapshot(actor)));
                            response.Write(localSpeedupWire.Resources(actor));
                        }
                    }
                    finally{inventoryGate.Release();}
                }
                await WriteReply(response.ToArray());return true;
            }
            if(frame.ApiName=="ApiSpeedupReq" && LocalSpeedupWire.ParseSpeedup(frame) is {} request && localSpeedupWire.SpeedupTarget(request,actor) is {} target)
            {
                await inventoryGate.WaitAsync(connectionLifetime.Token);
                try
                {
                    if(!itemBootstrapped || !heroBootstrapped || !dispatcher.HeroProgressionEnabled){await WriteReply(localSpeedupWire.Ack(102,8));return true;}
                    var action=localSpeedupWire.Items(request,target,actor,key);
                    if(action.Denial is not null){await WriteReply(action.Denial);return true;}
                    var result=action.Result??throw new InvalidDataException("Successful local speedup has no committed transaction");
                    // Same order as the original building path: target state, items, success.
                    using var response=new MemoryStream();
                    if(target=="construction")response.Write(constructionWire.Sync(new(0,constructionWire.Snapshot(actor,0,true).Jobs.Where(j=>j.Id==result.JobId).ToArray())));
                    else if(target=="training")response.Write(trainingWire.Sync(trainingWire.Snapshot(actor)));
                    else if(localSpeedupWire.TechniqueNode(actor,request.Target) is {} node)response.Write(protocol.Frame("ApiTechniqueNodeNtf",node));
                    var nextItem=itemCursor;var nextHero=heroCursor;
                    while(nextItem<result.ItemEventId)
                    {
                        var progress=dispatcher.ProgressionProgress(new(nextItem,nextHero));
                        if(progress.Bytes is null || progress.Cursor.Item<=nextItem)throw new InvalidDataException("Committed local speedup delivery made no progress");
                        response.Write(progress.Bytes);nextItem=progress.Cursor.Item;nextHero=progress.Cursor.Hero;
                    }
                    response.Write(localSpeedupWire.Ack(102,1));
                    await WriteReply(response.ToArray());itemCursor=nextItem;heroCursor=nextHero;
                    return true;
                }
                finally{inventoryGate.Release();}
            }
            return false;
        }
        // local-seckill-v1 (205 Seckill=true): same order as the original building
        // speedup path (building state, resources, success). The completion leaves
        // with its cursor, so the background pump cannot repeat it. Refusals and
        // hospital replies stay unchanged. Caller holds the inventory gate.
        byte[] InstantUpgradeReply(VersionedProtocolAdapter.GatewayFrame frame,out long? cursor)
        {
            cursor=null;
            var reply=constructionWire.Reply(frame,authentication.Actor,out _);
            var frames=new List<(VersionedProtocolAdapter.GatewayFrame Frame,byte[] Bytes)>();
            for(var at=0;at<reply.Length;)
            {
                if(!protocol.TryDecodeFrame(reply.AsSpan(at),out var decoded,out var used) || decoded is null || used<=0)return reply;
                frames.Add((decoded,reply.AsSpan(at,used).ToArray()));at+=used;
            }
            if(frames.Count==0 || frames[0].Frame.ApiName!="ApiUpgradeBuildingAck" || frames[0].Frame.Fields is not {} ack ||
               ack.GetValueOrDefault("State") is not 1 || ack.GetValueOrDefault("Id") is not string id || ack.GetValueOrDefault("Level") is not int level)return reply;
            var city=constructionWire.CitySnapshot(authentication.Actor,cityUpgradeCursor);
            if(!city.Jobs.Any(j=>j.State=="completed" && j.ToLevel==level && (j.Building==id || j.Type==1 && id=="local-town-center")))
                throw new InvalidDataException("Committed instant upgrade delivery absent");
            using var response=new MemoryStream();
            response.Write(constructionWire.CitySync(city));
            foreach(var rest in frames.Skip(1))response.Write(rest.Bytes);
            response.Write(frames[0].Bytes);
            cursor=city.Cursor;
            logger.LogInformation("Local instant upgrade delivered: {Jobs} building notification(s)",city.Jobs.Length);
            return response.ToArray();
        }
        async Task SendItemTicks()
        {
            try
            {
                using var timer=new PeriodicTimer(TimeSpan.FromMilliseconds(500));
                while(await timer.WaitForNextTickAsync(connectionLifetime.Token))
                {
                    if(!authentication.HasLiveGame)continue;
                    await inventoryGate.WaitAsync(connectionLifetime.Token);
                    try
                    {
                        if(dispatcher.HeroProgressionEnabled)
                        {
                            if(!itemBootstrapped || !heroBootstrapped)continue;
                            var progress=dispatcher.ProgressionProgress(new(itemCursor,heroCursor));
                            if(progress.Bytes is not null){await WriteReply(progress.Bytes);itemCursor=progress.Cursor.Item;heroCursor=progress.Cursor.Hero;}
                        }
                        else
                        {
                            var progress=dispatcher.ItemProgress(itemCursor);
                            if(progress.Bytes is not null){await WriteReply(progress.Bytes);itemCursor=progress.Cursor;}
                        }
                    }
                    finally{inventoryGate.Release();}
                }
            }
            catch(OperationCanceledException) when(connectionLifetime.IsCancellationRequested){}
            catch(IOException){logger.LogInformation("Client disconnected before owned item delivery");}
            catch(Exception error) when(error is not OperationCanceledException)
            {
                logger.LogError("Owned item delivery rejected: {ErrorType} {Reason}",error.GetType().Name,error.Message);
                connectionLifetime.Cancel();client.Dispose();
            }
        }
        // Pushes quest progress (ApiQuestUpdateNtf) or a changed list (ApiQuestListNtf) after the first list request.
        async Task SendQuestTicks()
        {
            try
            {
                using var timer=new PeriodicTimer(TimeSpan.FromMilliseconds(localQuestWire!.PushIntervalMs));
                while(await timer.WaitForNextTickAsync(connectionLifetime.Token))
                {
                    if(!authentication.HasLiveGame)continue;
                    await inventoryGate.WaitAsync(connectionLifetime.Token);
                    try{if(localQuestWire.Progress(LocalQuestWire.Owner(authentication.Actor)) is { } push)await WriteReply(push);}
                    finally{inventoryGate.Release();}
                }
            }
            catch(OperationCanceledException) when(connectionLifetime.IsCancellationRequested){}
            catch(Exception error) when(error is IOException or ObjectDisposedException){logger.LogInformation("Native quest client disconnected");}
            catch(Exception error){logger.LogError("Quest progress delivery stopped: {ErrorType} {Reason}",error.GetType().Name,error.Message);}
        }
        long buildingCursor=0;
        async Task SendBuildingTicks()
        {
            try
            {
                using var timer=new PeriodicTimer(TimeSpan.FromSeconds(1));
                while(await timer.WaitForNextTickAsync(connectionLifetime.Token))
                {
                    if(!authentication.HasLiveGame)continue;
                    var progress=dispatcher.BuildingProgress(buildingCursor);
                    if(progress.Bytes is not null){await WriteReply(progress.Bytes);buildingCursor=progress.Cursor;}
                }
            }
            catch(OperationCanceledException) when(connectionLifetime.IsCancellationRequested){}
            catch(IOException){logger.LogInformation("Client disconnected before durable building delivery");}
        }
        async Task ExpireAuthentication()
        {
            using var deadline=CancellationTokenSource.CreateLinkedTokenSource(connectionLifetime.Token,authentication.Revoked);
            try
            {
                while (true)
                {
                    var expiry=authentication.ExpiresAt??throw new InvalidOperationException("Missing native credential deadline");
                    await Task.Delay(TimeSpan.FromMilliseconds(Math.Max(1,
                        (expiry-DateTimeOffset.UtcNow).TotalMilliseconds)),deadline.Token);
                    // local-sdk-live-session-v1: a live game outlasts the credential's expiry; wait for revocation only.
                    if (authentication.HasLiveGame) {await Task.Delay(Timeout.Infinite,deadline.Token);continue;}
                    logger.LogInformation("Native connection credential expired or revoked");
                    connectionLifetime.Cancel();client.Dispose();return;
                }
            }
            catch (OperationCanceledException) when (connectionLifetime.IsCancellationRequested) { }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested)
            {
                logger.LogInformation("Native connection credential revoked");
                connectionLifetime.Cancel();client.Dispose();
            }
        }
        async Task WriteReply(byte[] bytes,NativeHeroXpRequestTrace.Ticket? xpTraceTicket=null,bool foreignView=false)
        {

            await writeGate.WaitAsync(connectionLifetime.Token);
            try
            {
                // local-foreign-city-v1: another governor's building list is final; the
                // owner's building/power/alliance wires must not project their own state into it.
                PreparedPowerReply? prepared=null;
                if(!foreignView)
                {
                byte[] queued;
                // An unexpected stored building state must not close the connection (feature/troops-items):
                // the unprojected original list is sent and the mismatch is logged.
                try{queued=constructionWire.PrepareBootstrap(bytes,authentication.Actor);}
                catch(InvalidDataException error)
                {
                    logger.LogError("Building projection skipped: {Reason}",error.Message);
                    queued=bytes;
                }
                // Own production rule: current ApiProduceSpeedNtf with building lists/infos.
                if(productionWire is not null)queued=productionWire.Prepare(queued,authentication.Actor);
                // local-build-queue-v1: authoritative ApiBuilderNtf after every build change/bootstrap.
                if(buildQueueWire is not null)queued=buildQueueWire.Prepare(queued,authentication.Actor);
                // local-alliance-v1: live AllianceId/name/abbr instead of the fixed 0.
                if(allianceWire is not null)queued=allianceWire.Prepare(queued,authentication.Actor);
                if(lgimWire is not null)queued=lgimWire.Prepare(queued,authentication.Actor);
                if(forumWire is not null)queued=forumWire.Prepare(queued); // local-forum-sdk-v1
                if(avatarWire is not null && MailActor() is { } avatarOwner)queued=avatarWire.Prepare(queued,avatarOwner.Character); // local-avatars-v1
                if(pvpWire is not null)queued=pvpWire.Prepare(queued); // local-pvp-v2 kill points/statistics in profiles
                if(endgameWire is not null)queued=endgameWire.Prepare(queued,authentication.Actor); // local-endgame-v1 server ids
                if(fteWire is not null && authentication.HasLiveGame)queued=fteWire.Prepare(queued,authentication.Actor,dispatcher.CityPosition); // local-fte-v1
                prepared=powerWire.Prepare(queued,authentication.Actor,deliveredPower,authentication.HasLiveGame);
                bytes=prepared.Bytes;
                }
                var xpPlaintext=heroXpTrace.PrepareReply(xpTraceTicket,bytes);
            // Diagnostic acceptance profile; the greeting stays unwrapped.
            if (!string.IsNullOrEmpty(containerMode))
                bytes = NativeMessageContainers.Wrap(protocol, bytes, containerMode);
                if (sendCipher is not null)
                {
                    bytes = bytes.ToArray();
                    sendCipher.ApplyFrames(bytes);
                }
                try
                {
                    await stream.WriteAsync(bytes, connectionLifetime.Token);
                    if(prepared?.Snapshot is not null)deliveredPower=prepared.Snapshot;
                    heroXpTrace.RecordReply(xpTraceTicket,xpPlaintext,bytes,sendCipher is not null,containerMode,true);
                }
                catch(Exception error)
                {
                    heroXpTrace.RecordReply(xpTraceTicket,xpPlaintext,bytes,sendCipher is not null,containerMode,false,error);
                    throw;
                }
            }
            finally { writeGate.Release(); }
        }
        // Owner pushes: TroopIndex changes, and castle troops/resources when troops left or came home.
        byte[] MarchStock(long character)=>trainingWire.Sync(trainingWire.Snapshot(authentication.Actor)).Concat(marchWire!.Resources(character)).ToArray();
        void StartMarchTicks(long character)
        {
            if(marchTicks is not null || marchWire is null)return;
            marchCursor=marchWire.Service.Watermark(character);
            marchTicks=SendMarchTicks();
        }
        // local-scout-v1: owner pushes (fog tiles ApiUpdateFogInfoNtf, ApiScoutUpdateNtf, scout speed buff).
        void StartScoutTicks(long character)
        {
            if(scoutTicks is not null || scoutWire is null)return;
            scoutCursor=scoutWire.Service.Watermark(character);
            scoutTicks=SendScoutTicks();
        }
        async Task SendScoutTicks()
        {
            try
            {
                using var timer=new PeriodicTimer(TimeSpan.FromMilliseconds(250));
                while(await timer.WaitForNextTickAsync(connectionLifetime.Token))
                {
                    if(!authentication.HasLiveGame || scoutWire is null || MailActor() is not { } actor)continue;
                    var (cursor,bytes)=scoutWire.Changes(actor.Character,scoutCursor);
                    if(cursor==scoutCursor)continue;
                    if(bytes.Length>0)await WriteReply(bytes);
                    scoutCursor=cursor;
                }
            }
            catch(OperationCanceledException) when(connectionLifetime.IsCancellationRequested){}
            catch(Exception error) when(error is IOException or ObjectDisposedException){logger.LogInformation("Native scout client disconnected");}
            catch(Exception error) when(error is Npgsql.NpgsqlException or InvalidDataException or InvalidOperationException)
            {logger.LogError("Scout delivery failed: {ErrorType} {Reason}",error.GetType().Name,error.Message);}
        }
        // local-hero-march-state-v1: ApiHeroUpdateNtf for the commanders of a departing/settled march, taken from the
        // full list (retained documents + overlay, as ApiHeroListAck) so retained-only commanders change state too.
        async Task<byte[]> HeroStateUpdates(IReadOnlySet<int> ids)
        {
            if(commanderWire is null || !dispatcher.HeroProgressionEnabled)return [];
            await inventoryGate.WaitAsync(connectionLifetime.Token);
            try
            {
                var merged=commanderWire.MergeHeroes(dispatcher.ProgressionHeroFields().Heroes,authentication.Actor);
                return merged.Where(h=>ids.Contains(Convert.ToInt32(h["HeroId"]))).SelectMany(h=>protocol.Frame("ApiHeroUpdateNtf",h)).ToArray();
            }
            catch(Exception error) when(error is InvalidDataException or InvalidOperationException or UnauthorizedAccessException or Npgsql.NpgsqlException)
            {logger.LogWarning("Commander state update not sent: {ErrorType} {Reason}",error.GetType().Name,error.Message);return [];}
            finally{inventoryGate.Release();}
        }
        async Task SendMarchTicks()
        {
            try
            {
                using var timer=new PeriodicTimer(TimeSpan.FromMilliseconds(250));
                while(await timer.WaitForNextTickAsync(connectionLifetime.Token))
                {
                    if(!authentication.HasLiveGame || marchWire is null || MailActor() is not { } actor)continue;
                    var changes=marchWire.Changes(actor.Character,marchCursor);
                    if(changes.Cursor==marchCursor)continue;
                    var bytes=changes.Bytes??[];
                    if(changes.StockChanged)bytes=bytes.Concat(MarchStock(actor.Character)).ToArray();
                    if(changes.HeroIds.Count>0)bytes=bytes.Concat(await HeroStateUpdates(changes.HeroIds)).ToArray();
                    if(bytes.Length>0)await WriteReply(bytes);
                    marchCursor=changes.Cursor;
                }
            }
            catch(OperationCanceledException) when(connectionLifetime.IsCancellationRequested){}
            catch(Exception error) when(error is IOException or ObjectDisposedException){logger.LogInformation("Native march client disconnected");}
            catch(Exception error){logger.LogError("March delivery failed: {ErrorType} {Reason}",error.GetType().Name,error.Message);connectionLifetime.Cancel();client.Dispose();}
        }
        async Task SendMailTicks()
        {
            try
            {
                using var timer=new PeriodicTimer(TimeSpan.FromMilliseconds(500));
                while(await timer.WaitForNextTickAsync(connectionLifetime.Token))
                {
                    if(!authentication.HasLiveGame || mailWire is null || MailActor() is not { } actor)continue;
                    await mailGate.WaitAsync(connectionLifetime.Token);
                    try
                    {
                        // Until the client's first complete fetch, new mails reach it through that fetch.
                        if(!mailLive)continue;
                        foreach(var e in mailWire.Store.EventsAfter(actor.Character,mailCursor))
                        {
                            await WriteReply(mailWire.Push(e));mailCursor=e.Id;
                        }
                    }
                    finally{mailGate.Release();}
                }
            }
            catch(OperationCanceledException) when(connectionLifetime.IsCancellationRequested){}
            catch(Exception error) when(error is IOException or ObjectDisposedException){logger.LogInformation("Native mail client disconnected");}
            catch(Exception error){logger.LogError("Mail delivery failed: {ErrorType} {Reason}",error.GetType().Name,error.Message);connectionLifetime.Cancel();client.Dispose();}
        }
        async Task HandleMail(VersionedProtocolAdapter.GatewayFrame request,long account,long character)
        {
            if(request.ApiId==7914)
            {
                await inventoryGate.WaitAsync(connectionLifetime.Token);
                try
                {
                    LocalMailClaim? claim;
                    try{claim=mailWire!.Claim(request,account,character,"mail-claim:"+Guid.NewGuid().ToString("N"));}
                    catch(InvalidDataException error){logger.LogInformation("Mail claim rejected: {Reason}",error.Message);claim=null;}
                    if(claim is null || !claim.Success)
                    {
                        if(claim is not null)logger.LogInformation("Mail claim denied: {Reason}",claim.Reason);
                        await WriteReply(mailWire!.Ack(7914,claim is null?LocalMailStore.BadParam:LocalMailStore.Forbidden));return;
                    }
                    // Committed resources and items precede the original SetLoot callback.
                    using var response=new MemoryStream();
                    response.Write(mailWire.Resources(claim));
                    var nextItem=itemCursor;var nextHero=heroCursor;
                    while(claim.ItemEventId>0 && itemBootstrapped && nextItem<claim.ItemEventId)
                    {
                        if(dispatcher.HeroProgressionEnabled)
                        {
                            if(!heroBootstrapped)break;
                            var progress=dispatcher.ProgressionProgress(new(nextItem,nextHero));
                            if(progress.Bytes is null || progress.Cursor.Item<=nextItem)throw new InvalidDataException("Committed mail item delivery made no progress");
                            response.Write(progress.Bytes);nextItem=progress.Cursor.Item;nextHero=progress.Cursor.Hero;
                        }
                        else
                        {
                            var progress=dispatcher.ItemProgress(nextItem);
                            if(progress.Bytes is null || progress.Cursor<=nextItem)throw new InvalidDataException("Committed mail item delivery made no progress");
                            response.Write(progress.Bytes);nextItem=progress.Cursor;
                        }
                    }
                    response.Write(mailWire.Ack(7914,LocalMailStore.Ok));
                    await WriteReply(response.ToArray());itemCursor=nextItem;heroCursor=nextHero;
                    logger.LogInformation("Mail attachments claimed: {Count}, item event {Event}",claim.AttachmentIds.Length,claim.ItemEventId);
                }
                finally{inventoryGate.Release();}
                return;
            }
            await mailGate.WaitAsync(connectionLifetime.Token);
            try
            {
                LocalMailWire.Reply reply;
                try{reply=mailWire!.Handle(request,character);}
                catch(Exception error) when(error is InvalidDataException or ArgumentException or FormatException or OverflowException or InvalidCastException)
                {
                    logger.LogInformation("Mail request rejected: API {ApiId} {ErrorType}",request.ApiId,error.GetType().Name);
                    reply=new(mailWire!.Ack(request.ApiId,LocalMailStore.BadParam));
                }
                await WriteReply(reply.Bytes);
                if(reply.LiveWatermark is long watermark){mailCursor=Math.Max(mailCursor,watermark);mailLive=true;}
            }
            finally{mailGate.Release();}
        }
        // local-expedition-v1: rewards and shop purchases book items; deliveries precede the original callbacks.
        async Task HandleExpedition(VersionedProtocolAdapter.GatewayFrame request,long account,long character)
        {
            await inventoryGate.WaitAsync(connectionLifetime.Token);
            try
            {
                LocalExpeditionReply reply;
                try{reply=expeditionWire!.Handle(request,account,character,request.ApiId==LocalExpeditionWire.GetScenarioTroopReq?ExpeditionHeroes():null);}
                catch(Exception error) when(error is InvalidDataException or ArgumentException or InvalidCastException or InvalidOperationException or OverflowException or Npgsql.NpgsqlException)
                {
                    logger.LogInformation("Expedition request rejected: API {ApiId} {ErrorType}",request.ApiId,error.GetType().Name);
                    reply=new(protocol.Frame("ApiCommAck",new Dictionary<string,object?>{["Api"]=request.ApiId,["Code"]=8}),0,[]);
                }
                using var response=new MemoryStream();
                response.Write(reply.Head);
                var nextItem=itemCursor;var nextHero=heroCursor;
                while(reply.ItemEventId>0 && itemBootstrapped && nextItem<reply.ItemEventId)
                {
                    if(dispatcher.HeroProgressionEnabled)
                    {
                        if(!heroBootstrapped)break;
                        var progress=dispatcher.ProgressionProgress(new(nextItem,nextHero));
                        if(progress.Bytes is null || progress.Cursor.Item<=nextItem)throw new InvalidDataException("Committed expedition item delivery made no progress");
                        response.Write(progress.Bytes);nextItem=progress.Cursor.Item;nextHero=progress.Cursor.Hero;
                    }
                    else
                    {
                        var progress=dispatcher.ItemProgress(nextItem);
                        if(progress.Bytes is null || progress.Cursor<=nextItem)throw new InvalidDataException("Committed expedition item delivery made no progress");
                        response.Write(progress.Bytes);nextItem=progress.Cursor;
                    }
                }
                response.Write(reply.Tail);
                await WriteReply(response.ToArray());itemCursor=nextItem;heroCursor=nextHero;
                logger.LogInformation("Expedition reply: {Count} bytes for API {ApiId}, item event {Item}",response.Length,request.ApiId,reply.ItemEventId);
            }
            finally{inventoryGate.Release();}
        }
        // local-expedition-v1: the full commander list of this connection (retained documents + local-commanders overlay, the
        // same list as ApiHeroListAck) for 3038/3010; null when hero progression is off (the wire then does not check ownership).
        // Caller holds inventoryGate.
        IReadOnlyList<IReadOnlyDictionary<string,object?>>? ExpeditionHeroes()
        {
            if(!dispatcher.HeroProgressionEnabled)return null;
            try
            {
                var retained=dispatcher.ProgressionHeroFields().Heroes;
                return commanderWire is not null?commanderWire.MergeHeroes(retained,authentication.Actor):retained;
            }
            catch(Exception error) when(error is InvalidDataException or InvalidOperationException or UnauthorizedAccessException or Npgsql.NpgsqlException)
            {
                logger.LogInformation("Expedition hero list unavailable: {ErrorType}",error.GetType().Name);
                return null;
            }
        }
        // local-instances-v1: session-wrapped commands (3005) of a running instance; replies go back as 3006 of that session.
        async Task HandleInstanceCommand(VersionedProtocolAdapter.GatewayFrame outer,long account,long character)
        {
            var message=instanceTransport!.Unwrap(outer);
            var instance=LocalInstanceRegistry.Shared.Get(message.Session);
            byte[] inner;
            if(instance is null || !instance.Members.Contains(character))
                inner=instanceTransport.CommAck(message.Inner.ApiId,instance is null?LocalInstanceMaps.DungeonNotFound:LocalInstanceMaps.NotInThisDungeon);
            else if(expeditionWire is not null && expeditionWire.Owns(instance))
            {
                try{inner=expeditionWire.Nested(instance,message.Inner,account,character,text=>logger.LogInformation("{Text}",text));}
                catch(Exception error) when(error is InvalidDataException or ArgumentException or InvalidCastException or InvalidOperationException or OverflowException or Npgsql.NpgsqlException)
                {
                    logger.LogInformation("Instance command rejected: API {ApiId} {ErrorType}",message.Inner.ApiId,error.GetType().Name);
                    inner=instanceTransport.CommAck(message.Inner.ApiId,LocalInstanceMaps.BadParam);
                }
            }
            else inner=instanceTransport.CommAck(message.Inner.ApiId,LocalInstanceMaps.Forbid);
            await WriteReply(instanceTransport.Wrap(message.Session,inner));
            logger.LogInformation("Instance reply: API {ApiId} in session type {Type}, {Count} bytes",message.Inner.ApiId,instance?.Type??0,inner.Length);
        }
        async Task HandleEvent(VersionedProtocolAdapter.GatewayFrame request,long account,long character)
        {
            await inventoryGate.WaitAsync(connectionLifetime.Token);
            try
            {
                LocalEventReply reply;
                try{reply=eventWire!.Handle(request,account,character);}
                catch(Exception error) when(error is InvalidDataException or ArgumentException or FormatException or OverflowException or InvalidCastException)
                {
                    logger.LogInformation("Event request rejected: API {ApiId} {ErrorType}: {Reason}",request.ApiId,error.GetType().Name,error.Message);
                    reply=new(eventWire!.Ack(request.ApiId,LocalEventStore.BadParam),0,[]);
                }
                // Committed resources and items precede the client's callbacks.
                using var response=new MemoryStream();
                response.Write(reply.Head);
                var nextItem=itemCursor;var nextHero=heroCursor;
                while(reply.ItemEventId>0 && itemBootstrapped && nextItem<reply.ItemEventId)
                {
                    if(dispatcher.HeroProgressionEnabled)
                    {
                        if(!heroBootstrapped)break;
                        var progress=dispatcher.ProgressionProgress(new(nextItem,nextHero));
                        if(progress.Bytes is null || progress.Cursor.Item<=nextItem)throw new InvalidDataException("Committed event item delivery made no progress");
                        response.Write(progress.Bytes);nextItem=progress.Cursor.Item;nextHero=progress.Cursor.Hero;
                    }
                    else
                    {
                        var progress=dispatcher.ItemProgress(nextItem);
                        if(progress.Bytes is null || progress.Cursor<=nextItem)throw new InvalidDataException("Committed event item delivery made no progress");
                        response.Write(progress.Bytes);nextItem=progress.Cursor;
                    }
                }
                response.Write(reply.Tail);
                await WriteReply(response.ToArray());itemCursor=nextItem;heroCursor=nextHero;
                logger.LogInformation("Event reply: {Count} bytes for API {ApiId}, item event {Item}",response.Length,request.ApiId,reply.ItemEventId);
            }
            finally{inventoryGate.Release();}
        }
        // local-arena-v1 / local-lyceum-v1: Head (resources), committed item deliveries, Tail (callbacks), as HandleEvent.
        async Task HandleRewardReply(VersionedProtocolAdapter.GatewayFrame request,string feature,Func<LocalEventReply> handle)
        {
            await inventoryGate.WaitAsync(connectionLifetime.Token);
            try
            {
                LocalEventReply reply;
                try{reply=handle();}
                catch(Exception error) when(error is InvalidDataException or ArgumentException or FormatException or OverflowException or InvalidCastException or
                    KeyNotFoundException or InvalidOperationException or UnauthorizedAccessException or Npgsql.NpgsqlException)
                {
                    logger.LogInformation("{Feature} request rejected: API {ApiId} {ErrorType}",feature,request.ApiId,error.GetType().Name);
                    reply=new(protocol.Frame("ApiCommAck",new Dictionary<string,object?>{["Api"]=request.ApiId,["Code"]=4}),0,[]);
                }
                using var response=new MemoryStream();
                response.Write(reply.Head);
                var nextItem=itemCursor;var nextHero=heroCursor;
                while(reply.ItemEventId>0 && itemBootstrapped && nextItem<reply.ItemEventId)
                {
                    if(dispatcher.HeroProgressionEnabled)
                    {
                        if(!heroBootstrapped)break;
                        var progress=dispatcher.ProgressionProgress(new(nextItem,nextHero));
                        if(progress.Bytes is null || progress.Cursor.Item<=nextItem)throw new InvalidDataException("Committed "+feature+" item delivery made no progress");
                        response.Write(progress.Bytes);nextItem=progress.Cursor.Item;nextHero=progress.Cursor.Hero;
                    }
                    else
                    {
                        var progress=dispatcher.ItemProgress(nextItem);
                        if(progress.Bytes is null || progress.Cursor<=nextItem)throw new InvalidDataException("Committed "+feature+" item delivery made no progress");
                        response.Write(progress.Bytes);nextItem=progress.Cursor;
                    }
                }
                response.Write(reply.Tail);
                await WriteReply(response.ToArray());itemCursor=nextItem;heroCursor=nextHero;
                logger.LogInformation("{Feature} reply: {Count} bytes for API {ApiId}, item event {Item}",feature,response.Length,request.ApiId,reply.ItemEventId);
            }
            finally{inventoryGate.Release();}
        }
        // local-alliance-ext-v1: gift openings book items; deliveries precede the original callbacks.
        async Task HandleAllianceGift(VersionedProtocolAdapter.GatewayFrame request,long account,long character)
        {
            await inventoryGate.WaitAsync(connectionLifetime.Token);
            try
            {
                LocalEventReply reply;
                try{reply=allianceWire!.GiftItemReply(request,account,character);}
                catch(Exception error) when(error is InvalidDataException or ArgumentException or InvalidOperationException or UnauthorizedAccessException or Npgsql.NpgsqlException)
                {
                    logger.LogInformation("Alliance gift request rejected: API {ApiId} {ErrorType}",request.ApiId,error.GetType().Name);
                    reply=new(protocol.Frame("ApiCommAck",new Dictionary<string,object?>{["Api"]=request.ApiId,["Code"]=8}),0,[]);
                }
                using var response=new MemoryStream();
                response.Write(reply.Head);
                var nextItem=itemCursor;var nextHero=heroCursor;
                while(reply.ItemEventId>0 && itemBootstrapped && nextItem<reply.ItemEventId)
                {
                    if(dispatcher.HeroProgressionEnabled)
                    {
                        if(!heroBootstrapped)break;
                        var progress=dispatcher.ProgressionProgress(new(nextItem,nextHero));
                        if(progress.Bytes is null || progress.Cursor.Item<=nextItem)throw new InvalidDataException("Committed alliance gift item delivery made no progress");
                        response.Write(progress.Bytes);nextItem=progress.Cursor.Item;nextHero=progress.Cursor.Hero;
                    }
                    else
                    {
                        var progress=dispatcher.ItemProgress(nextItem);
                        if(progress.Bytes is null || progress.Cursor<=nextItem)throw new InvalidDataException("Committed alliance gift item delivery made no progress");
                        response.Write(progress.Bytes);nextItem=progress.Cursor;
                    }
                }
                response.Write(reply.Tail);
                await WriteReply(response.ToArray());itemCursor=nextItem;heroCursor=nextHero;
                logger.LogInformation("Alliance gift reply: API {ApiId}, item event {Item}",request.ApiId,reply.ItemEventId);
            }
            finally{inventoryGate.Release();}
        }
        // local-world-discovery-v1: village visits / fog items book items; deliveries precede the original callbacks.
        async Task HandleScoutItem(VersionedProtocolAdapter.GatewayFrame request,long account,long character)
        {
            await inventoryGate.WaitAsync(connectionLifetime.Token);
            try
            {
                LocalEventReply reply;
                try{reply=scoutWire!.ItemReply(request,account,character);}
                catch(Exception error) when(error is InvalidDataException or ArgumentException or InvalidOperationException or UnauthorizedAccessException or Npgsql.NpgsqlException)
                {
                    logger.LogInformation("Discovery request rejected: API {ApiId} {ErrorType} {Reason}",request.ApiId,error.GetType().Name,error.Message);
                    reply=new(protocol.Frame("ApiCommAck",new Dictionary<string,object?>{["Api"]=request.ApiId,["Code"]=8}),0,[]);
                }
                using var response=new MemoryStream();
                response.Write(reply.Head);
                var nextItem=itemCursor;var nextHero=heroCursor;
                while(reply.ItemEventId>0 && itemBootstrapped && nextItem<reply.ItemEventId)
                {
                    if(dispatcher.HeroProgressionEnabled)
                    {
                        if(!heroBootstrapped)break;
                        var progress=dispatcher.ProgressionProgress(new(nextItem,nextHero));
                        if(progress.Bytes is null || progress.Cursor.Item<=nextItem)throw new InvalidDataException("Committed discovery item delivery made no progress");
                        response.Write(progress.Bytes);nextItem=progress.Cursor.Item;nextHero=progress.Cursor.Hero;
                    }
                    else
                    {
                        var progress=dispatcher.ItemProgress(nextItem);
                        if(progress.Bytes is null || progress.Cursor<=nextItem)throw new InvalidDataException("Committed discovery item delivery made no progress");
                        response.Write(progress.Bytes);nextItem=progress.Cursor;
                    }
                }
                response.Write(reply.Tail);
                await WriteReply(response.ToArray());itemCursor=nextItem;heroCursor=nextHero;
                logger.LogInformation("Discovery reply: API {ApiId}, {Count} bytes, item event {Item}",request.ApiId,response.Length,reply.ItemEventId);
            }
            finally{inventoryGate.Release();}
        }
        async Task SendEventTicks(long character)
        {
            try
            {
                using var timer=new PeriodicTimer(TimeSpan.FromSeconds(5));
                while(await timer.WaitForNextTickAsync(connectionLifetime.Token))
                {
                    if(!authentication.HasLiveGame || eventWire is null)continue;
                    await eventGate.WaitAsync(connectionLifetime.Token);
                    try
                    {
                        var store=eventWire.Store;
                        store.Bus?.Collect(character);
                        // Opened/closed events and a passed daily reset reach every session.
                        var stamp=store.Stamp();
                        if(stamp!=eventStamp)
                        {
                            store.RecordLogin(character);
                            var visible=store.Visible();
                            var before=(eventStamp??"").Split('|').Skip(1).FirstOrDefault()?.Split(',',StringSplitOptions.RemoveEmptyEntries).Select(v=>v.Split('#')[0]).ToHashSet()??[];
                            var removed=before.Except(visible.Select(v=>v.Def.Id)).ToArray();
                            using var push=new MemoryStream();
                            if(removed.Length>0)push.Write(eventWire.Delete(removed));
                            if(visible.Length>0)push.Write(eventWire.Update(visible));
                            if(store.DailyGift(character) is { } gift)push.Write(eventWire.DailyGift("ApiDailyFreeGiftNtf",gift));
                            eventStamp=stamp;
                            if(push.Length>0)await WriteReply(push.ToArray());
                        }
                        // Player state changes (e.g. new Mightiest Governor points) as 1206.
                        var states=store.States(character);
                        var playerStamp=System.Text.Json.JsonSerializer.Serialize(states.Select(s=>new{s.EventId,s.Score,Tasks=s.Tasks.Select(t=>t.Status).ToArray()}));
                        if(playerStamp!=eventPlayerStamp)
                        {
                            if(eventPlayerStamp is not null && states.Length>0)await WriteReply(eventWire.PlayerNtf(states));
                            eventPlayerStamp=playerStamp;
                        }
                    }
                    finally{eventGate.Release();}
                }
            }
            catch(OperationCanceledException) when(connectionLifetime.IsCancellationRequested){}
            catch(Exception error) when(error is IOException or ObjectDisposedException){logger.LogInformation("Native event client disconnected");}
            catch(Exception error){logger.LogError("Event delivery failed: {ErrorType} {Reason}",error.GetType().Name,error.Message);}
        }
        byte[] ProgressLogin(long account,long character)
        {
            using var bytes=new MemoryStream();
            progressWire!.Store.Journal.RecordLogin(character);
            if(progressWire.Store.Rules.Achievements is not null)
            {achievementsSent=progressWire.Store.Achievements(account,character);bytes.Write(progressWire.AchievementLogin(achievementsSent));}
            if(progressWire.Store.Rules.BattlePass is not null && progressWire.Store.BattlePass(account,character) is { } pass)
            {passSent=pass;bytes.Write(progressWire.PassNtf(pass));}
            // local-mini-pass-v1: the Beginner pass appears only after this push (BeginnerBattlePassHandler.CheckAndUpdateEvent).
            // miniSent stays null: the first periodic push repeats the Ntf once the client has finished loading (a push right after
            // LoginAck can be cleared by the loading steps); ApiBattlePassReq 9803 (a loading step) also carries it.
            if(progressWire.Store.MiniPassEnabled && progressWire.Store.MiniPass(account,character) is { } mini)
            {
                var miniBytes=progressWire.MiniNtf(mini);bytes.Write(miniBytes);miniSent=null;
                logger.LogInformation("Mini pass login push: ApiMiniTaskNtf Typ {Typ} level {Level} exp {Exp} end {EndMs} ({Bytes} bytes)",mini.Typ,mini.Level,mini.Exp,mini.EndMs,miniBytes.Length);
            }
            return bytes.ToArray();
        }
        // Changed achievements (ApiAchievementUpdateNtf), changed tasks (ApiBattlePassTaskListNtf)
        // or a changed pass level/pay type/day (ApiBattlePassNtf) since the last push.
        byte[] ProgressPush(long account,long character)
        {
            using var bytes=new MemoryStream();
            if(progressWire!.Store.Rules.Achievements is not null)
            {
                var view=progressWire.Store.Achievements(account,character);
                if(progressWire.AchievementUpdate(view,achievementsSent) is { } update)bytes.Write(update);
                achievementsSent=view;
            }
            if(progressWire.Store.Rules.BattlePass is not null && progressWire.Store.BattlePass(account,character) is { } pass)
            {
                if(passSent is null || passSent.SeasonId!=pass.SeasonId || passSent.PayType!=pass.PayType || passSent.Level!=pass.Level ||
                   passSent.LevelExp!=pass.LevelExp || passSent.DailyStatus!=pass.DailyStatus)bytes.Write(progressWire.PassNtf(pass));
                else if(progressWire.PassTaskUpdate(pass,passSent) is { } tasks)bytes.Write(tasks);
                passSent=pass;
            }
            if(progressWire.Store.MiniPassEnabled && progressWire.Store.MiniPass(account,character) is { } mini)
            {
                if(miniSent is null || miniSent.Exp!=mini.Exp || miniSent.StartMs!=mini.StartMs ||
                   miniSent.Levels.Count(l=>l.FreeGet)!=mini.Levels.Count(l=>l.FreeGet))
                {
                    bytes.Write(progressWire.MiniNtf(mini));
                    logger.LogInformation("Mini pass push: ApiMiniTaskNtf Typ {Typ} level {Level} exp {Exp}",mini.Typ,mini.Level,mini.Exp);
                }
                miniSent=mini;
            }
            return bytes.ToArray();
        }
        async Task SendProgressTicks()
        {
            try
            {
                using var timer=new PeriodicTimer(TimeSpan.FromSeconds(progressWire!.Store.Rules.Achievements?.PushSeconds??15));
                while(await timer.WaitForNextTickAsync(connectionLifetime.Token))
                {
                    if(!authentication.HasLiveGame || MailActor() is not { } actor)continue;
                    await progressGate.WaitAsync(connectionLifetime.Token);
                    try
                    {
                        byte[] bytes;
                        try{bytes=ProgressPush(actor.Account,actor.Character);}
                        catch(Exception error) when(error is InvalidDataException or Npgsql.NpgsqlException or UnauthorizedAccessException)
                        {logger.LogInformation("Progress push skipped: {ErrorType} {Reason}",error.GetType().Name,error.Message);continue;}
                        if(bytes.Length>0)await WriteReply(bytes);
                    }
                    finally{progressGate.Release();}
                }
            }
            catch(OperationCanceledException) when(connectionLifetime.IsCancellationRequested){}
            catch(Exception error) when(error is IOException or ObjectDisposedException){logger.LogInformation("Native progress client disconnected");}
        }
        async Task HandleProgress(VersionedProtocolAdapter.GatewayFrame request,long account,long character)
        {
            // Claims may pay items: hold the inventory gate like API101 and mail claims.
            var claim=LocalProgressWire.IsClaim(request.ApiId);
            if(claim)await inventoryGate.WaitAsync(connectionLifetime.Token);
            try
            {
                await progressGate.WaitAsync(connectionLifetime.Token);
                try
                {
                    LocalProgressWire.Reply reply;
                    var deliverable=itemBootstrapped && (!dispatcher.HeroProgressionEnabled || heroBootstrapped);
                    try{reply=progressWire!.Handle(request,account,character,deliverable);}
                    catch(Exception error) when(error is InvalidDataException or ArgumentException or FormatException or OverflowException or InvalidCastException or UnauthorizedAccessException)
                    {
                        logger.LogInformation("Progress request rejected: API {ApiId} {ErrorType}",request.ApiId,error.GetType().Name);
                        reply=new(progressWire!.Ack(request.ApiId,LocalProgressStore.BadParam));
                    }
                    if(reply.Grant is { Success:false } denied)logger.LogInformation("Progress claim denied: API {ApiId} {Reason}",request.ApiId,denied.Reason);
                    using var response=new MemoryStream();
                    var nextItem=itemCursor;var nextHero=heroCursor;
                    if(reply.Grant is { Success:true } grant)
                    {
                        // Committed resources and items precede the original reward callbacks.
                        response.Write(progressWire.Resources(grant));
                        while(grant.ItemEventId>0 && nextItem<grant.ItemEventId)
                        {
                            if(dispatcher.HeroProgressionEnabled)
                            {
                                var progress=dispatcher.ProgressionProgress(new(nextItem,nextHero));
                                if(progress.Bytes is null || progress.Cursor.Item<=nextItem)throw new InvalidDataException("Committed progress reward made no progress");
                                response.Write(progress.Bytes);nextItem=progress.Cursor.Item;nextHero=progress.Cursor.Hero;
                            }
                            else
                            {
                                var progress=dispatcher.ItemProgress(nextItem);
                                if(progress.Bytes is null || progress.Cursor<=nextItem)throw new InvalidDataException("Committed progress reward made no progress");
                                response.Write(progress.Bytes);nextItem=progress.Cursor;
                            }
                        }
                        logger.LogInformation("Progress reward claimed: API {ApiId} {Keys}, item event {Event}",request.ApiId,string.Join(",",grant.Keys),grant.ItemEventId);
                    }
                    response.Write(reply.Bytes);
                    await WriteReply(response.ToArray());itemCursor=nextItem;heroCursor=nextHero;
                }
                finally{progressGate.Release();}
            }
            finally{if(claim)inventoryGate.Release();}
        }
        async Task SendFarmCompletion(long endMs, TimeSpan delay)
        {
            try
            {
                // TimeSpan-based timers can wake before the epoch deadline
                // (including fractional-ms truncation). Recheck the actual
                // clock so a one-off early wake cannot lose notification211.
                await Task.Delay(delay, connectionLifetime.Token);
                while (endMs - DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() is var remaining && remaining > 0)
                    await Task.Delay(TimeSpan.FromMilliseconds(remaining), connectionLifetime.Token);
                var notification = dispatcher.CompletedFarmNotification(endMs);
                if (notification is not null)
                {
                    await WriteReply(notification);
                    logger.LogInformation("Native farm deadline completed:211/218/125 sent");
                }
            }
            catch (OperationCanceledException) when (connectionLifetime.IsCancellationRequested) { }
            catch (IOException) { logger.LogInformation("Client disconnected before farm completion delivery"); }
        }
        async Task SendWorldTicks()
        {
            (long Id, int Phase) lastMarch = (0, 0);
            try
            {
                using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(NativeWorldClock.IntervalMs));
                logger.LogInformation("Native world clock started:8003 every1000ms");
                var lastTick = clock.Tick;
                while (await timer.WaitForNextTickAsync(connectionLifetime.Token))
                {
                    var progress = dispatcher.WorldProgress(lastMarch);
                    lastMarch = progress.State;
                    if (progress.Bytes is not null) await WriteReply(progress.Bytes);
                    // local-attack-tick-v1: one TickNtf per tick, none skipped when the timer jitters across a second
                    // (AttackNtf buffered for a skipped tick would never be applied); catch-up capped after a stall.
                    var now = clock.Tick;
                    for (var tick = Math.Max(lastTick + 1, now - 4); tick <= now; tick++) await WriteReply(clock.Notification(protocol, tick));
                    lastTick = Math.Max(lastTick, now);
                }
            }
            catch (OperationCanceledException) when (connectionLifetime.IsCancellationRequested) { }
            catch (IOException) { logger.LogInformation("Client disconnected from native world clock"); }
        }
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                using var readTimeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                if (!nativeSession) readTimeout.CancelAfter(TimeSpan.FromSeconds(30));
                var count = await stream.ReadAsync(buffer.AsMemory(buffered), readTimeout.Token);
                if (count == 0)
                {
                    logger.LogInformation("Client closed 3101 after {ElapsedMs} ms", elapsed.ElapsedMilliseconds);
                    // Most likely the client's TrackSocket (rocgate.lilithgame.com:3101, own encryption):
                    // it connects, sends one tracking record and closes; it is no game login.
                    if(buffered>0 && !nativeSession)
                        logger.LogInformation("Closed without a complete gateway frame: {Buffered} bytes buffered (likely TrackSocket probe, docs/specs/reconnect.md)",buffered);
                    return;
                }
                if (first)
                {
                    logger.LogInformation("First block on 3101: {Count} bytes, binary-or-other", count);
                    first = false;
                }
                buffered += count;
                if (!tracedPrefix && buffered >= 8 &&
                    Environment.GetEnvironmentVariable("ROK_GATEWAY_TRACE_PREFIX") == "1")
                {
                    logger.LogInformation("Experimental gateway prefix: {Prefix}",
                        Convert.ToHexString(buffer.AsSpan(0, 8)));
                    tracedPrefix = true;
                }
                while (buffered > 0)
                {
                    if (!NativeGatewayFraming.TryReadHeader(buffer.AsSpan(0, buffered), out var header, out var size)) break;
                    var frameLength = header + size;
                    if (buffered < frameLength)
                    {
                        if (frameLength > buffer.Length) Array.Resize(ref buffer, frameLength);
                        break;
                    }
                    if (header == 6) logger.LogInformation("Native extended frame received: {BodyBytes} body bytes", size);
                    if (receiveCipher is not null)
                    {
                        var originalCiphertext = cipherFixtureRecorded ? null : buffer.AsSpan(0, frameLength).ToArray();
                        receiveCipher.Apply(buffer.AsSpan(header, size));
                        if (!cipherFixtureRecorded)
                        {
                            logger.LogInformation("Native decrypted envelope marker: {Marker}", buffer[header]);
                            // A short pair from the fixed local-test handshake provides
                            // an independent native cipher vector without account data.
                            var captureDir = Environment.GetEnvironmentVariable("ROK_NATIVE_CIPHER_FIXTURE_DIR");
                            if (!string.IsNullOrEmpty(captureDir) && size >= 16)
                            {
                                Directory.CreateDirectory(captureDir);
                                File.WriteAllText(Path.Combine(captureDir, "native-cipher-vector.json"),
                                    System.Text.Json.JsonSerializer.Serialize(new
                                    {
                                        clientVersion = "1.1.12.20", seed = 32716,
                                        ciphertext = Convert.ToHexString(originalCiphertext!.AsSpan(header, 16)),
                                        plaintext = Convert.ToHexString(buffer.AsSpan(header, 16)),
                                        source = "Original EngineDll sendProtobuf after SxNtf; synthetic local SDK identity; no transport bridge"
                                    }));
                            }
                            cipherFixtureRecorded = true;
                        }
                    }
                    VersionedProtocolAdapter.GatewayFrame? frame;
                    int consumed;
                    try
                    {
                        if (!protocol.TryDecodeClientFrame(buffer.AsSpan(0, buffered), out frame,
                                out consumed)) break;
                    }
                    catch (InvalidDataException error) when (malformedFrames < 3)
                    {
                        logger.LogInformation("Skipped unrecognized gateway frame: {Reason}", error.Message);
                        if (Environment.GetEnvironmentVariable("ROK_GATEWAY_TRACE_PREFIX") == "1")
                            logger.LogInformation("Skipped gateway prefix: {Prefix}",
                                Convert.ToHexString(buffer.AsSpan(0, Math.Min(frameLength, 8))));
                        buffered -= frameLength;
                        malformedFrames++;
                        if (buffered > 0) Buffer.BlockCopy(buffer, frameLength, buffer, 0, buffered);
                        continue;
                    }
                    // Only an isolated391 may expose its original envelope.
                    // Container children can be traced as typed391 fields;
                    // their parent may also carry credentials and is excluded.
                    var isolatedXpFrame=frame!.ApiId==391?buffer.AsSpan(0,frameLength).ToArray():null;
                    var isolatedTalentFrame=frame.ApiId==375?buffer.AsSpan(0,frameLength).ToArray():null;
                    var expanded=NativeMessageContainers.Expand(protocol, frame!);
                    // Validate every dungeon member before any sibling command
                    // can reach its dispatcher; malformed batches are atomic.
                    foreach(var command in expanded)
                    {
                        if(command.ApiId==3005)(dungeonTransport??throw new InvalidDataException("Dungeon descriptor capability missing")).DecodeRequest(command);
                        if(command.ApiId==3006)throw new InvalidDataException("Client sent server-only Dungeon notification");
                    }
                    foreach (var message in expanded)
                    {
                        frame = message;
                        logger.LogInformation("Gateway frame: API {ApiId} ({ApiName}), {Count} bytes",
                            frame!.ApiId, frame.ApiName ?? "unknown", consumed);
                        if (Environment.GetEnvironmentVariable("ROK_NATIVE_AUTH_OBSERVE") == "1" &&
                            NativeAuthObservation.Describe(frame, protocol.Version,credentials) is { } authShape)
                            logger.LogInformation("Native auth shape: {Shape}", authShape);
                        if (!authentication.Accept(frame, protocol.Version))
                        {
                            // The original common-ack path resolves even an
                            // explicitly expected LoginAck callback. No state
                            // dispatcher is reached before authorization.
                            await WriteReply(protocol.Frame("ApiCommAck",new Dictionary<string,object?>
                                { ["Api"]=frame.ApiId,["Code"]=2 }));
                            logger.LogInformation("Rejected unauthorized native request API {ApiId}",frame.ApiId);
                            return;
                        }
                        if(!actorBound && directory is not null)
                        {
                            dispatcher=directory.Create(authentication.Credential!,authentication.Actor);
                            actorBound=true;
                        }
                        if(frame.ApiName=="ApiCivilizationInitReq" && characterInit is not null && authentication.AwaitingCivilization)
                        {
                            var init=characterInit.Initialize(authentication.Actor,frame);
                            if(!init.Success)
                            {
                                logger.LogInformation("Civilization initialization refused: {Code}",init.Code);
                                await WriteReply(protocol.Frame("ApiCommAck",new Dictionary<string,object?>{["Api"]=frame.ApiId,["Code"]=2}));
                                continue;
                            }
                            logger.LogInformation("Native civilization initialization: {Code}",init.Code);
                            // Integration wave2 (local-accounts-v1): a role registered through the SDK form gets its power
                            // baseline with the committed civilization (no-op when new-character-v1 already wrote it).
                            if(accounts is not null && authentication.Actor is PostgresNativeGameStore baselineActor &&
                               long.TryParse(baselineActor.AppUid,out var baselineAccount) && power.EnsureBaseline(baselineAccount,baselineActor.PlayerId-1_000_000))
                                logger.LogInformation("Power baseline created after civilization initialization");
                            // Original API18 expects the full LoginAck15. The committed role now
                            // continues through the exact regular login bootstrap below.
                            frame=frame with{ApiId=protocol.ApiId("ApiLoginReq"),ApiName="ApiLoginReq"};
                        }
                        if(frame.ApiName is "ApiLoginReq" or "ApiReSocketLoginReq"){await _loginGate.WaitAsync(connectionLifetime.Token);loginHeld=true;} // local-login-serial-v1
                        // local-crystal-v1/local-amber-v1: the season changed within this session - season end before the first season action.
                        if(endgameWire is not null && authentication.HasLiveGame && LocalEndgameWire.IsSeasonAction(frame) && MailActor() is { } seasonActor)
                            SeasonChange(seasonActor.Account,seasonActor.Character);
                        // local-accounts-v1: rename (901) and name check (923) for the bound character.
                        // local-item-use-v1: a rename consumes the rename item (133) or gdconst ITM_Change_Name_Gem gems in one booking.
                        if((accounts??LocalAccountStore.RenameOnly) is {Rules.RenameEnabled:true} costAccounts && itemUseWire is not null && itemUseWire.HandlesRename(frame) &&
                           authentication.HasLiveGame && authentication.Actor is PostgresNativeGameStore costRenamer && MailActor() is { } renameOwner)
                        {
                            await inventoryGate.WaitAsync(connectionLifetime.Token);
                            try
                            {
                                if(!itemBootstrapped || !heroBootstrapped || !dispatcher.HeroProgressionEnabled){await WriteReply(itemUseWire.Ack(901,8));continue;}
                                var renamedWithCost=itemUseWire.RenameWithCost(frame,renameOwner.Account,renameOwner.Character,costRenamer.PlayerId,costAccounts);
                                logger.LogInformation("Rename with cost: {Reason} code {Code}",renamedWithCost.Result.Reason,renamedWithCost.Result.Code);
                                using var response=new MemoryStream();
                                var nextItem=itemCursor;var nextHero=heroCursor;
                                while(renamedWithCost.Result.Success && nextItem<renamedWithCost.Result.ItemEventId)
                                {
                                    var progress=dispatcher.ProgressionProgress(new(nextItem,nextHero));
                                    if(progress.Bytes is null || progress.Cursor.Item<=nextItem)throw new InvalidDataException("Committed rename item use made no progress");
                                    response.Write(progress.Bytes);nextItem=progress.Cursor.Item;nextHero=progress.Cursor.Hero;
                                }
                                response.Write(renamedWithCost.Reply);
                                await WriteReply(response.ToArray());itemCursor=nextItem;heroCursor=nextHero;
                                if(renamedWithCost.Broadcast is not null && sessions is not null)
                                    logger.LogInformation("Native rename delivered to {Count} other sessions",await sessions.Broadcast(renamedWithCost.Broadcast,connectionId));
                            }
                            finally{inventoryGate.Release();}
                            continue;
                        }
                        if((accounts??LocalAccountStore.RenameOnly) is {Rules.RenameEnabled:true} renameAccounts && frame.ApiName is "ApiRenameReq" or "ApiPlayerCheckNameReq" &&
                           authentication.HasLiveGame && authentication.Actor is PostgresNativeGameStore renamer)
                        {
                            var renameReply=NativeRenameWire.Reply(protocol,renameAccounts,frame,renamer,out var renamed);
                            await WriteReply(renameReply);
                            if(renamed is not null && sessions is not null)
                                logger.LogInformation("Native rename delivered to {Count} other sessions",await sessions.Broadcast(renamed,connectionId));
                            continue;
                        }
                        if(localQuestWire is not null && LocalQuestWire.Handles(frame.ApiName))
                        {
                            await inventoryGate.WaitAsync(connectionLifetime.Token);
                            try
                            {
                                var local=localQuestWire.Handle(frame,authentication.Actor);
                                var questReply=local.Wire;
                                if(questFault.TryCut(client,frame,authentication.Actor,questReply))return;
                                // Committed reward items precede the quest frames and the final CommAck.
                                if(questReply.ItemEventId>itemCursor && itemBootstrapped && heroBootstrapped && dispatcher.HeroProgressionEnabled)
                                {
                                    using var response=new MemoryStream();var nextItem=itemCursor;var nextHero=heroCursor;
                                    while(nextItem<questReply.ItemEventId)
                                    {
                                        var progress=dispatcher.ProgressionProgress(new(nextItem,nextHero));
                                        if(progress.Bytes is null || progress.Cursor.Item<=nextItem)throw new InvalidDataException("Committed quest item delivery made no progress");
                                        response.Write(progress.Bytes);nextItem=progress.Cursor.Item;nextHero=progress.Cursor.Hero;
                                    }
                                    response.Write(questReply.Bytes);
                                    await WriteReply(response.ToArray());itemCursor=nextItem;heroCursor=nextHero;
                                }
                                else await WriteReply(questReply.Bytes);
                                if(local.TroopsChanged)
                                {
                                    await trainingGate.WaitAsync(connectionLifetime.Token);
                                    try{var snapshot=trainingWire.Snapshot(authentication.Actor);await WriteReply(trainingWire.Sync(snapshot));trainingCursor=snapshot.Cursor;}
                                    finally{trainingGate.Release();}
                                }
                                if(localQuestWire.Listed)questTicks??=SendQuestTicks();
                            }
                            finally{inventoryGate.Release();}
                            continue;
                        }
                        // local-ark-battlefield-v1: every 3005/3010/3014 of an AllianceBattle instance (before the Expedition routes).
                        if(arkBattlefield is not null && arkBattlefield.Claims(frame) && authentication.HasLiveGame && MailActor() is { } fieldActor)
                        {
                            byte[] fieldReply;
                            try{fieldReply=arkBattlefield.Handle(frame,fieldActor.Account,fieldActor.Character,text=>logger.LogInformation("{Text}",text));}
                            catch(Exception error) when(error is InvalidDataException or ArgumentException or InvalidCastException or InvalidOperationException or
                                OverflowException or KeyNotFoundException or NullReferenceException or Npgsql.NpgsqlException)
                            {
                                logger.LogInformation("Ark battlefield request rejected: API {ApiId} {ErrorType}",frame.ApiId,error.GetType().Name);
                                fieldReply=protocol.Frame("ApiCommAck",new Dictionary<string,object?>{["Api"]=frame.ApiId,["Code"]=LocalInstanceMaps.BadParam});
                            }
                            await WriteReply(fieldReply);
                            logger.LogInformation("Ark battlefield reply: {Count} bytes for API {ApiId}",fieldReply.Length,frame.ApiId);
                            continue;
                        }
                        // local-ceroli-v1: Td lobby and every 3005/3010/3014 of a TeamDungeon instance (before the Expedition routes).
                        if(ceroliWire is not null && ceroliWire.Claims(frame) && authentication.HasLiveGame && MailActor() is { } ceroliActor)
                        {
                            byte[] ceroliReply;
                            // The map troop's commander comes from the connection's hero list (ExpeditionHeroes needs inventoryGate).
                            await inventoryGate.WaitAsync(connectionLifetime.Token);
                            try{ceroliReply=ceroliWire.Handle(frame,ceroliActor.Account,ceroliActor.Character,text=>logger.LogInformation("{Text}",text));}
                            catch(Exception error) when(error is InvalidDataException or ArgumentException or InvalidCastException or InvalidOperationException or
                                OverflowException or KeyNotFoundException or NullReferenceException or Npgsql.NpgsqlException)
                            {
                                logger.LogInformation("Ceroli request rejected: API {ApiId} {ErrorType}",frame.ApiId,error.GetType().Name);
                                ceroliReply=protocol.Frame("ApiCommAck",new Dictionary<string,object?>{["Api"]=frame.ApiId,["Code"]=LocalInstanceMaps.BadParam});
                            }
                            finally{inventoryGate.Release();}
                            await WriteReply(ceroliReply);
                            logger.LogInformation("Ceroli reply: {Count} bytes for API {ApiId}",ceroliReply.Length,frame.ApiId);
                            continue;
                        }
                        // local-instances-v1 / local-expedition-v1 (docs/local-rules/instances.md, expedition.md).
                        if(instanceTransport is not null && expeditionWire is not null && frame.ApiId==LocalInstanceMaps.DungeonMapReq &&
                           authentication.HasLiveGame && MailActor() is { } instanceActor)
                        {
                            await HandleInstanceCommand(frame,instanceActor.Account,instanceActor.Character);
                            continue;
                        }
                        if(expeditionWire is not null && frame.ApiId==LocalInstanceMaps.LandDungeonMapReq && authentication.HasLiveGame && MailActor() is { } landActor)
                        {
                            // 3010 comes without the session envelope (ScenarioHandler.LandDungeonMapReq); plain 3011 ack.
                            byte[] landReply;
                            await inventoryGate.WaitAsync(connectionLifetime.Token);
                            try{landReply=expeditionWire.LandDirect(frame,landActor.Account,landActor.Character,ExpeditionHeroes(),text=>logger.LogInformation("{Text}",text));}
                            catch(Exception error) when(error is InvalidDataException or ArgumentException or InvalidCastException or InvalidOperationException or OverflowException or Npgsql.NpgsqlException)
                            {
                                logger.LogInformation("Land request rejected: {ErrorType}",error.GetType().Name);
                                landReply=protocol.Frame("ApiCommAck",new Dictionary<string,object?>{["Api"]=frame.ApiId,["Code"]=LocalInstanceMaps.BadParam});
                            }
                            finally{inventoryGate.Release();}
                            await WriteReply(landReply);
                            logger.LogInformation("Expedition reply: {Count} bytes for API {ApiId}",landReply.Length,frame.ApiId);
                            continue;
                        }
                        if(expeditionWire is not null && frame.ApiId==LocalInstanceMaps.ExitDungeonMapReq && authentication.HasLiveGame && MailActor() is { } exitActor)
                        {
                            // Own rule: leaving an instance map ends the member's running Expedition (its result is not booked).
                            if(frame.Fields?.GetValueOrDefault("Session") is string exitSession && LocalInstanceRegistry.Shared.Get(exitSession) is { } exitInstance &&
                               exitInstance.Members.Contains(exitActor.Character) && expeditionWire.Owns(exitInstance))
                                LocalInstanceRegistry.Shared.Remove(exitInstance);
                            await WriteReply(protocol.Frame("ApiCommAck",new Dictionary<string,object?>{["Api"]=frame.ApiId,["Code"]=LocalInstanceMaps.CodeOk}));
                            continue;
                        }
                        if(expeditionWire is not null && LocalExpeditionWire.Handles(frame.ApiId) && authentication.HasLiveGame && MailActor() is { } expeditionActor)
                        {
                            await HandleExpedition(frame,expeditionActor.Account,expeditionActor.Character);
                            continue;
                        }
                        if(arkWire is not null && LocalArkWire.Handles(frame) && authentication.HasLiveGame && MailActor() is { } arkActor)
                        {
                            byte[] arkBytes;
                            try{arkBytes=arkWire.Handle(frame,arkActor.Character,text=>logger.LogInformation("{Text}",text));}
                            catch(Exception error) when(error is InvalidDataException or ArgumentException or InvalidCastException or InvalidOperationException or OverflowException or Npgsql.NpgsqlException)
                            {
                                logger.LogInformation("Ark request rejected: API {ApiId} {ErrorType}",frame.ApiId,error.GetType().Name);
                                arkBytes=protocol.Frame("ApiCommAck",new Dictionary<string,object?>{["Api"]=frame.ApiId,["Code"]=8});
                            }
                            await WriteReply(arkBytes);
                            logger.LogInformation("Ark reply: {Count} bytes for API {ApiId}",arkBytes.Length,frame.ApiId);
                            continue;
                        }
                        if(expeditionWire is {HandlesBattleMenu:true} && frame.ApiId==LocalExpeditionWire.BattleMenuReq && authentication.HasLiveGame && MailActor() is { } menuActor)
                        {
                            await WriteReply(expeditionWire.BattleMenu(menuActor.Character));
                            continue;
                        }
                        // local-rankings-v1: before the event wire, which shares 220 for event leaderboards.
                        if(rankingWire is not null && LocalRankingWire.Handles(frame) && authentication.HasLiveGame && MailActor() is { } rankingActor)
                        {
                            byte[] rankingBytes;
                            try{rankingBytes=rankingWire.Handle(frame,rankingActor.Character);}
                            catch(Exception error) when(error is InvalidDataException or ArgumentException or InvalidCastException or InvalidOperationException or OverflowException or Npgsql.NpgsqlException)
                            {
                                logger.LogInformation("Ranking request rejected: API {ApiId} {ErrorType}",frame.ApiId,error.GetType().Name);
                                rankingBytes=frame.ApiId==227?protocol.Frame("ApiRankTopAck",new Dictionary<string,object?>{["Lists"]=Array.Empty<object>()})
                                    :protocol.Frame("ApiRankListAck",new Dictionary<string,object?>{["List"]=Array.Empty<object>()});
                            }
                            await WriteReply(rankingBytes);
                            continue;
                        }
                        // 243 ApiWorldAsBuildingListReq: the alliance territory wire lists real buildings (endgame keeps the empty list otherwise).
                        if(endgameWire is not null && (endgameWire.Handles(frame.ApiId) || endgameWire.HandlesHonorRank(frame)) &&
                           !(frame.ApiId==243 && allianceWire is not null && allianceWire.Handles(frame.ApiName)) && authentication.HasLiveGame && MailActor() is { } endgameActor)
                        {
                            LocalEndgameWire.Reply endgameReply;
                            try{endgameReply=endgameWire.Handle(frame,endgameActor.Account,endgameActor.Character);}
                            catch(Exception error) when(error is InvalidDataException or ArgumentException or InvalidCastException or InvalidOperationException or KeyNotFoundException or Npgsql.NpgsqlException)
                            {
                                logger.LogInformation("Endgame request rejected: API {ApiId} {ErrorType}",frame.ApiId,error.GetType().Name);
                                endgameReply=new(protocol.Frame("ApiCommAck",new Dictionary<string,object?>{["Api"]=frame.ApiId,["Code"]=8}));
                            }
                            await WriteReply(endgameReply.Bytes);
                            logger.LogInformation("Endgame reply: {Count} bytes for API {ApiId}",endgameReply.Bytes.Length,frame.ApiId);
                            continue;
                        }
                        // local-amber-trials-v1: Daybreak Trials of the Heliamber season (before the idle catalog).
                        if(trialsWire is not null && trialsWire.Handles(frame) && authentication.HasLiveGame && MailActor() is { } trialsActor)
                        {
                            await HandleRewardReply(frame,"Trials",()=>trialsWire.Handle(frame,trialsActor.Account,trialsActor.Character));
                            continue;
                        }
                        // local-arena-v1 (Sunset Canyon, battle menu, kingdom milestones) and local-lyceum-v1 (Lyceum of Wisdom).
                        if(arenaWire is not null && arenaWire.Handles(frame) && authentication.HasLiveGame && MailActor() is { } arenaActor)
                        {
                            await HandleRewardReply(frame,"Arena",()=>arenaWire.Handle(frame,arenaActor.Account,arenaActor.Character));
                            continue;
                        }
                        if(lyceumWire is not null && LocalLyceumWire.Handles(frame) && authentication.HasLiveGame && MailActor() is { } lyceumActor)
                        {
                            await HandleRewardReply(frame,"Lyceum",()=>lyceumWire.Handle(frame,lyceumActor.Account,lyceumActor.Character));
                            continue;
                        }
                        if(mailWire is not null && LocalMailWire.Handles(frame.ApiId) && authentication.HasLiveGame && MailActor() is { } mailActor)
                        {
                            await HandleMail(frame,mailActor.Account,mailActor.Character);
                            continue;
                        }
                        // local-event-gacha-v1: ApiUseItemReq of an active event feed page item goes to the event wire (before item use).
                        if(eventWire is not null && (LocalEventWire.Handles(frame.ApiId) || eventWire.FeedsItem(frame)) && authentication.HasLiveGame && MailActor() is { } eventActor)
                        {
                            await HandleEvent(frame,eventActor.Account,eventActor.Character);
                            continue;
                        }
                        if(progressWire is not null && progressWire.Handles(frame.ApiId) && authentication.HasLiveGame && MailActor() is { } progressActor)
                        {
                            await HandleProgress(frame,progressActor.Account,progressActor.Character);
                            continue;
                        }
                        if(questWire.Handles(frame.ApiName))
                        {
                            await inventoryGate.WaitAsync(connectionLifetime.Token);
                            try
                            {
                                var questReply=questWire.Reply(frame,authentication.Actor);
                                if(questFault.TryCut(client,frame,authentication.Actor,questReply))return;
                                if(questReply.ItemEventId>0)
                                {
                                    while(itemCursor<questReply.ItemEventId)
                                    {
                                        var progress=dispatcher.ProgressionProgress(new(itemCursor,heroCursor));
                                        if(progress.Bytes is null || progress.Cursor.Item<=itemCursor)throw new InvalidDataException("Committed quest item delivery made no progress");
                                        var final=progress.Cursor.Item>=questReply.ItemEventId;
                                        await WriteReply(final?progress.Bytes.Concat(questReply.Bytes).ToArray():progress.Bytes);
                                        itemCursor=progress.Cursor.Item;heroCursor=progress.Cursor.Hero;
                                        if(final)break;
                                    }
                                }
                                else await WriteReply(questReply.Bytes);
                            }
                            finally{inventoryGate.Release();}
                            continue;
                        }
                        if(frame.ApiName=="ApiBuilderBuyReq" && buildQueueWire is not null && LocalBuildQueueWire.Character(authentication.Actor) is {} queueCharacter)
                        {
                            // local-build-queue-v2: original builder rental (150 gems / 48 h), gems only.
                            if(buildQueueRentals is not null && long.TryParse(authentication.Actor!.AppUid,out var rentAccount))
                                await WriteReply(buildQueueWire.Rent(frame,rentAccount,queueCharacter,buildQueueRentals));
                            else await WriteReply(protocol.Frame("ApiCommAck",new Dictionary<string,object?>{["Api"]=frame.ApiId,["Code"]=8})
                                .Concat(buildQueueWire.Notification(queueCharacter)).ToArray());
                            continue;
                        }
                        if(productionWire is not null && productionWire.Handles(frame.ApiName))
                        {
                            var productionReply=productionWire.Reply(frame,authentication.Actor,out var reaped);
                            await WriteReply(productionReply);
                            if(reaped is {Length:>0})logger.LogInformation("Produce reap: {Reap}",reaped);
                            continue;
                        }
                        if(allianceWire is not null && allianceWire.IsItemApi(frame.ApiName) && authentication.HasLiveGame && MailActor() is { } giftActor)
                        {
                            await HandleAllianceGift(frame,giftActor.Account,giftActor.Character); // local-alliance-ext-v1
                            continue;
                        }
                        if(allianceWire is not null && allianceWire.Handles(frame.ApiName))
                        {
                            await WriteReply(allianceWire.Reply(frame,authentication.Actor));
                            continue;
                        }
                        // fix/player-info-alliance: 110 for another character answers with that character's profile
                        // (the dispatcher's own-city reply stays for the own id and unknown ids).
                        if(frame.ApiName=="ApiPlayerInfoReq" && allianceWire is not null && authentication.HasLiveGame && MailActor() is { } infoActor &&
                           allianceWire.ForeignPlayerInfo(frame,infoActor.Character,power.Read) is { } foreignInfo)
                        {
                            await WriteReply(foreignInfo);
                            logger.LogInformation("Player info of character {Target} for character {Character}: {Bytes} bytes",
                                LocalAllianceWire.CharacterOf(frame),infoActor.Character,foreignInfo.Length);
                            continue;
                        }
                        if(LocalSpeedupWire.Policy is not null && await LocalSpeedupFrame(frame))continue; // local-speedup-v1
                        if (frame.ApiName == "ApiNewBuildingReq" && frame.Fields is not null)
                        {
                            var position = frame.Fields.GetValueOrDefault("Pos") as Dictionary<string, object?>;
                            logger.LogInformation("Native building placement: type={Type}, x={X}, y={Y}",
                                frame.Fields.GetValueOrDefault("Type"), position?.GetValueOrDefault("X"), position?.GetValueOrDefault("Y"));
                        }
                        if(frame.ApiName=="ApiUpgradeBuildingReq" && frame.Fields?.GetValueOrDefault("Seckill") is true &&
                           authentication.HasLiveGame && constructionWire.Handles(frame.ApiName))
                        {
                            // local-seckill-v1: the instant job is committed completed; deliver it now.
                            await inventoryGate.WaitAsync(connectionLifetime.Token);
                            try{var instantReply=InstantUpgradeReply(frame,out var instantCursor);await WriteReply(instantReply);if(instantCursor is long next)cityUpgradeCursor=next;}
                            finally{inventoryGate.Release();}
                            continue;
                        }
                        if(constructionWire.Handles(frame.ApiName))
                        {
                            await WriteReply(constructionWire.Reply(frame,authentication.Actor,out _));
                            continue;
                        }
                        if(hospitalWire is not null && LocalHospitalWire.Handles(frame.ApiId) && authentication.HasLiveGame)
                        {
                            await trainingGate.WaitAsync(connectionLifetime.Token);
                            try
                            {
                                var hospitalReply=hospitalWire.Handle(frame,authentication.Actor);
                                await WriteReply(hospitalReply.Bytes);
                                if(hospitalReply.TrainingCursor is { } tc)trainingCursor=tc;
                                if(hospitalReply.HospitalCursor is { } hc)hospitalCursor=hc;
                            }
                            finally{trainingGate.Release();}
                            continue;
                        }
                        if(trainingWire.Handles(frame.ApiId))
                        {
                            await trainingGate.WaitAsync(connectionLifetime.Token);
                            try
                            {
                                var bytes=trainingWire.Reply(frame,authentication.Actor,out var deliveredCursor);
                                await WriteReply(bytes);
                                if(deliveredCursor is { } cursor)trainingCursor=cursor;
                            }
                            finally{trainingGate.Release();}
                            continue;
                        }
                        var xpTraceTicket=frame.ApiId==391?heroXpTrace.Record(frame,authentication.PlayerId,isolatedXpFrame):null;
                        if(frame.ApiId==375)talentTrace.Record(frame,authentication.PlayerId,isolatedTalentFrame);
                        if (header == 6 && frame.ApiName == "ApiClientLogReq" &&
                            frame.Fields?.GetValueOrDefault("Data") is byte[] logData)
                            logger.LogInformation("Native large ClientLog payload: {Bytes} bytes, SHA256 {Sha256}",
                                logData.Length, Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(logData)).ToLowerInvariant());
                        // Own rule local-commanders-v1: tavern and commander progression.
                        if(commanderWire is not null && frame.ApiName=="ApiTavernInfoReq")
                        {
                            await WriteReply(commanderWire.TavernInfo(authentication.Actor));
                            continue;
                        }
                        // local-commanders-v2 reads (legend tavern odds/shop, talent recommendation, assist refusal).
                        if(commanderWire is not null && commanderWire.IsRead(frame.ApiName))
                        {
                            await WriteReply(commanderWire.Read(frame,authentication.Actor));
                            continue;
                        }
                        if(commanderWire is not null && frame.ApiName=="ApiHeroInfoReq" && commanderWire.HeroInfo(frame,authentication.Actor) is { } commanderHero)
                        {
                            await WriteReply(commanderHero);
                            continue;
                        }
                        if(commanderWire is not null && frame.ApiName=="ApiHeroListReq" && dispatcher.HeroProgressionEnabled)
                        {
                            await inventoryGate.WaitAsync(connectionLifetime.Token);
                            try
                            {
                                var heroes=dispatcher.ProgressionHeroFields();
                                await WriteReply(dispatcher.HeroListFrame(commanderWire.MergeHeroes(heroes.Heroes,authentication.Actor)));
                                heroCursor=heroes.Cursor.Hero;heroBootstrapped=true;
                                itemTicks??=SendItemTicks();
                            }
                            finally{inventoryGate.Release();}
                            continue;
                        }
                        if(commanderWire is not null && commanderWire.IsCommand(frame.ApiName))
                        {
                            await inventoryGate.WaitAsync(connectionLifetime.Token);
                            try
                            {
                                if(!itemBootstrapped || !heroBootstrapped || !dispatcher.HeroProgressionEnabled){await WriteReply(commanderWire.Ack(frame.ApiId,8));continue;}
                                var action=commanderWire.Execute(frame,authentication.Actor,"local-commander:"+Guid.NewGuid().ToString("N"));
                                if(action.Denial is not null){await WriteReply(action.Denial);continue;}
                                var result=action.Result??throw new InvalidDataException("Successful commander action has no committed result");
                                // Gems, then committed item events, then hero/tavern state, then the original Ack.
                                using var response=new MemoryStream();
                                if(result.Gems is long gems)response.Write(purchaseWire.Resources(gems));
                                var nextItem=itemCursor;var nextHero=heroCursor;
                                while(nextItem<result.ItemEventId)
                                {
                                    var progress=dispatcher.ProgressionProgress(new(nextItem,nextHero));
                                    if(progress.Bytes is null || progress.Cursor.Item<=nextItem)
                                        throw new InvalidDataException("Committed commander item delivery made no progress");
                                    response.Write(progress.Bytes);nextItem=progress.Cursor.Item;nextHero=progress.Cursor.Hero;
                                }
                                response.Write(commanderWire.Success(frame,result));
                                await WriteReply(response.ToArray());itemCursor=nextItem;heroCursor=nextHero;
                            }
                            finally{inventoryGate.Release();}
                            continue;
                        }
                        // Own rule local-formation-v1: war-book/formation reads, formation selection, refused war-book commands.
                        if(formationWire is not null && authentication.Actor is PostgresNativeGameStore &&
                           (formationWire.IsRead(frame.ApiName) || formationWire.IsRefused(frame.ApiName) || frame.ApiName=="ApiSetFormationSelectReq"))
                        {
                            byte[] formationReply;
                            try
                            {
                                formationReply=formationWire.IsRead(frame.ApiName)?formationWire.Read(frame,authentication.Actor)
                                    :formationWire.IsRefused(frame.ApiName)?formationWire.Refuse(frame)
                                    :formationWire.Select(frame,authentication.Actor,DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                            }
                            catch(Exception error) when(error is InvalidDataException or InvalidOperationException or UnauthorizedAccessException or Npgsql.NpgsqlException)
                            {
                                logger.LogError("Formation request failed: API {ApiId} ({ApiName}): {ErrorType} {Reason}",frame.ApiId,frame.ApiName,error.GetType().Name,error.Message);
                                formationReply=formationWire.Ack(frame.ApiId,8);
                            }
                            logger.LogInformation("Formation reply: API {ApiId} ({ApiName}) {Bytes} bytes",frame.ApiId,frame.ApiName,formationReply.Length);
                            await WriteReply(formationReply);
                            continue;
                        }
                        // Own rule local-formation-v1: commander formation (HeroUpdateNtf + CommAck), same gate as the commander commands.
                        if(formationWire is not null && formationWire.IsCommand(frame.ApiName))
                        {
                            await inventoryGate.WaitAsync(connectionLifetime.Token);
                            try
                            {
                                if(!itemBootstrapped || !heroBootstrapped || !dispatcher.HeroProgressionEnabled){await WriteReply(formationWire.Ack(frame.ApiId,8));continue;}
                                (byte[]? Denial,LocalCommanderResult? Result) action;
                                try{action=formationWire.Execute(frame,authentication.Actor,"local-formation:"+Guid.NewGuid().ToString("N"));}
                                catch(Exception error) when(error is InvalidDataException or InvalidOperationException or UnauthorizedAccessException or Npgsql.NpgsqlException)
                                {
                                    logger.LogError("Formation command failed: API {ApiId} ({ApiName}): {ErrorType} {Reason}",frame.ApiId,frame.ApiName,error.GetType().Name,error.Message);
                                    action=(formationWire.Ack(frame.ApiId,8),null);
                                }
                                if(action.Denial is not null)
                                {
                                    logger.LogInformation("Formation command denied: API {ApiId} ({ApiName})",frame.ApiId,frame.ApiName);
                                    await WriteReply(action.Denial);continue;
                                }
                                var result=action.Result??throw new InvalidDataException("Successful formation action has no committed result");
                                logger.LogInformation("Formation command committed: API {ApiId} ({ApiName}) {Operation} {Ack}",frame.ApiId,frame.ApiName,result.Operation,result.Ack.ToJsonString());
                                // local-warbooks-v1 / local-hero-travel-v1: committed item events (costs, recycling, shop, travel loot)
                                // first, as for the commander commands, then hero/war-book state and the original Ack.
                                using var formationResponse=new MemoryStream();
                                var nextFormationItem=itemCursor;var nextFormationHero=heroCursor;
                                while(nextFormationItem<result.ItemEventId)
                                {
                                    var progress=dispatcher.ProgressionProgress(new(nextFormationItem,nextFormationHero));
                                    if(progress.Bytes is null || progress.Cursor.Item<=nextFormationItem)
                                        throw new InvalidDataException("Committed formation item delivery made no progress");
                                    formationResponse.Write(progress.Bytes);nextFormationItem=progress.Cursor.Item;nextFormationHero=progress.Cursor.Hero;
                                }
                                formationResponse.Write(formationWire.Success(frame,result));
                                await WriteReply(formationResponse.ToArray());itemCursor=nextFormationItem;heroCursor=nextFormationHero;
                            }
                            finally{inventoryGate.Release();}
                            continue;
                        }
                        // Own rule local-world-discovery-v1: village visits (8026/8057) and fog items (1059) book items.
                        if(scoutWire is not null && scoutWire.IsItemApi(frame) && authentication.HasLiveGame && MailActor() is { } discoveryActor)
                        {
                            StartScoutTicks(discoveryActor.Character);
                            await HandleScoutItem(frame,discoveryActor.Account,discoveryActor.Character);
                            continue;
                        }
                        // Own rule local-scout-v1: 8029 train, 1140 explore, 1141 recall, 1050 scout path preview.
                        if(scoutWire is not null && LocalScoutWire.Handles(frame) && authentication.HasLiveGame && MailActor() is { } scoutActor)
                        {
                            StartScoutTicks(scoutActor.Character);
                            byte[] scoutReply;
                            try{scoutReply=scoutWire.Handle(frame,scoutActor.Character);}
                            catch(Exception error) when(error is InvalidDataException or ArgumentException or InvalidOperationException or Npgsql.NpgsqlException)
                            {
                                logger.LogInformation("Scout request rejected: API {ApiId} {ErrorType}",frame.ApiId,error.GetType().Name);
                                scoutReply=protocol.Frame("ApiCommAck",new Dictionary<string,object?>{["Api"]=frame.ApiId,["Code"]=8});
                            }
                            await WriteReply(scoutReply);
                            logger.LogInformation("Scout reply: {Count} bytes for API {ApiId}",scoutReply.Length,frame.ApiId);
                            if(frame.ApiId==1050)logger.LogInformation("Path preview 1050: {Request}",LocalMarchWire.PathSummary(frame.Fields)); // fix/garrison-3
                            continue;
                        }
                        // Own rule local-fte-v1: intro explore (scout camp, closed intro fog, quest 18).
                        if(fteWire is not null && LocalFteWire.Handles(frame.ApiName) && authentication.HasLiveGame &&
                           fteWire.Explore(frame,authentication.Actor,dispatcher.CityPosition()) is { } explored)
                        {
                            await WriteReply(explored);
                            continue;
                        }
                        // Own rule local-equipment-v1: smithy, equipment, materials and equipment pages.
                        if(equipmentWire is not null && equipmentWire.IsRead(frame.ApiName) && authentication.Actor is PostgresNativeGameStore)
                        {
                            await WriteReply(equipmentWire.Read(frame,authentication.Actor));
                            continue;
                        }
                        if(equipmentWire is not null && equipmentWire.IsRefused(frame.ApiName))
                        {
                            await WriteReply(equipmentWire.Ack(frame.ApiId,8));
                            continue;
                        }
                        if(equipmentWire is not null && equipmentWire.IsCommand(frame.ApiName))
                        {
                            await inventoryGate.WaitAsync(connectionLifetime.Token);
                            try
                            {
                                if(!itemBootstrapped || !heroBootstrapped || !dispatcher.HeroProgressionEnabled)
                                {
                                    logger.LogInformation("Equipment request denied: API {ApiId} ({ApiName}) before item/hero bootstrap, Code 8",frame.ApiId,frame.ApiName);
                                    await WriteReply(equipmentWire.Ack(frame.ApiId,8));continue;
                                }
                                (byte[]? Denial,LocalEquipmentResult? Result,string? Reason) action;
                                // Every refusal (rule denial or a rolled-back store failure) is answered with CommAck{Api,Code}.
                                try{action=equipmentWire.Execute(frame,authentication.Actor,"local-equipment:"+Guid.NewGuid().ToString("N"));}
                                catch(Exception error) when(error is InvalidDataException or InvalidOperationException or UnauthorizedAccessException or
                                    Npgsql.NpgsqlException or Rok.Inventory.NativeItemRevisionConflictException or Rok.Inventory.NativeItemOperationConflictException)
                                {
                                    logger.LogError("Equipment request failed: API {ApiId} ({ApiName}) {Fields}: {ErrorType} {Reason}",
                                        frame.ApiId,frame.ApiName,LocalEquipmentWire.Describe(frame),error.GetType().Name,error.Message);
                                    action=(equipmentWire.Ack(frame.ApiId,8),null,error.GetType().Name);
                                }
                                if(action.Denial is not null)
                                {
                                    logger.LogInformation("Equipment request denied: API {ApiId} ({ApiName}) {Fields}: {Reason}",frame.ApiId,frame.ApiName,LocalEquipmentWire.Describe(frame),action.Reason);
                                    await WriteReply(action.Denial);continue;
                                }
                                var result=action.Result??throw new InvalidDataException("Successful equipment action has no committed result");
                                logger.LogInformation("Equipment request committed: API {ApiId} ({ApiName}) {Fields}: {Operation} item event {ItemEventId}",
                                    frame.ApiId,frame.ApiName,LocalEquipmentWire.Describe(frame),result.Operation,result.ItemEventId);
                                // Gold, then committed item events, then hero/equipment state, then the original reply.
                                using var response=new MemoryStream();
                                if(result.Gold is long gold)response.Write(protocol.Frame("ApiResourceNtf",new Dictionary<string,object?>{["Res"]=new object[]{
                                    new Dictionary<string,object?>{["Type"]=4,["Value"]=gold}}}));
                                var nextItem=itemCursor;var nextHero=heroCursor;
                                while(nextItem<result.ItemEventId)
                                {
                                    var progress=dispatcher.ProgressionProgress(new(nextItem,nextHero));
                                    if(progress.Bytes is null || progress.Cursor.Item<=nextItem)
                                        throw new InvalidDataException("Committed equipment item delivery made no progress");
                                    response.Write(progress.Bytes);nextItem=progress.Cursor.Item;nextHero=progress.Cursor.Hero;
                                }
                                response.Write(equipmentWire.Success(frame,result));
                                await WriteReply(response.ToArray());itemCursor=nextItem;heroCursor=nextHero;
                            }
                            finally{inventoryGate.Release();}
                            continue;
                        }
                        if(frame.ApiName=="ApiItemListReq" && dispatcher.PersistedItemsEnabled)
                        {
                            await inventoryGate.WaitAsync(connectionLifetime.Token);
                            try
                            {
                                if(dispatcher.HeroProgressionEnabled)
                                {
                                    var bootstrap=dispatcher.ProgressionBootstrap(true);
                                    await WriteReply(bootstrap.Bytes);itemCursor=bootstrap.Cursor.Item;itemBootstrapped=true;
                                }
                                else
                                {
                                    var bootstrap=dispatcher.ItemBootstrap();
                                    await WriteReply(bootstrap.Bytes);itemCursor=bootstrap.Cursor;
                                }
                                itemTicks??=SendItemTicks();
                            }
                            finally{inventoryGate.Release();}
                            continue;
                        }
                        if(frame.ApiName=="ApiHeroListReq" && dispatcher.HeroProgressionEnabled)
                        {
                            await inventoryGate.WaitAsync(connectionLifetime.Token);
                            try
                            {
                                var bootstrap=dispatcher.ProgressionBootstrap(false);
                                await WriteReply(bootstrap.Bytes);heroCursor=bootstrap.Cursor.Hero;heroBootstrapped=true;
                                itemTicks??=SendItemTicks();
                            }
                            finally{inventoryGate.Release();}
                            continue;
                        }
                        if(pvpWire is not null && pvpWire.ShieldItem(frame) is not null && MailActor() is { } shieldActor)
                        {
                            // Own rule local-pvp-v1: peace shield items (OpType 8) through the shared inventory.
                            await inventoryGate.WaitAsync(connectionLifetime.Token);
                            try
                            {
                                if(!itemBootstrapped || !heroBootstrapped || !dispatcher.HeroProgressionEnabled)
                                {await WriteReply(pvpWire.ItemDenial(frame.ApiId,8));continue;}
                                var used=pvpWire.UseShield(frame,shieldActor.Account,shieldActor.Character,cities,Guid.NewGuid().ToString("N"));
                                if(used.Denial is not null){await WriteReply(used.Denial);continue;}
                                using var response=new MemoryStream();
                                var nextItem=itemCursor;var nextHero=heroCursor;
                                while(nextItem<used.ItemEventId)
                                {
                                    var progress=dispatcher.ProgressionProgress(new(nextItem,nextHero));
                                    if(progress.Bytes is null || progress.Cursor.Item<=nextItem)throw new InvalidDataException("Committed shield item use made no progress");
                                    response.Write(progress.Bytes);nextItem=progress.Cursor.Item;nextHero=progress.Cursor.Hero;
                                }
                                response.Write(used.After!);
                                await WriteReply(response.ToArray());itemCursor=nextItem;heroCursor=nextHero;
                                logger.LogInformation("Peace shield item used");
                            }
                            finally{inventoryGate.Release();}
                            continue;
                        }
                        if(vipWire.Handles(frame))
                        {
                            // Own rule local-vip-v1: daily points and VIP point item use.
                            await inventoryGate.WaitAsync(connectionLifetime.Token);
                            try
                            {
                                var action=vipWire.Execute(frame,authentication.Actor,Guid.NewGuid().ToString("N"),
                                    itemBootstrapped && heroBootstrapped && dispatcher.HeroProgressionEnabled);
                                if(action.Denial is not null){if(action.Denial.Length>0)await WriteReply(action.Denial);continue;}
                                var result=action.Result??throw new InvalidDataException("Successful VIP action has no committed transaction");
                                using var response=new MemoryStream();
                                var nextItem=itemCursor;var nextHero=heroCursor;
                                while(nextItem<result.ItemEventId)
                                {
                                    var progress=dispatcher.ProgressionProgress(new(nextItem,nextHero));
                                    if(progress.Bytes is null || progress.Cursor.Item<=nextItem)
                                        throw new InvalidDataException("Committed VIP item use made no progress");
                                    response.Write(progress.Bytes);nextItem=progress.Cursor.Item;nextHero=progress.Cursor.Hero;
                                }
                                response.Write(action.After);
                                await WriteReply(response.ToArray());itemCursor=nextItem;heroCursor=nextHero;
                            }
                            finally{inventoryGate.Release();}
                            continue;
                        }
                        if(vipShopWire.Handles(frame.ApiId))
                        {
                            // Own rules local-item-shop-v1 / local-vip-shop-v1: lists answer
                            // directly; commands publish balances, item events, then state/Ack.
                            await inventoryGate.WaitAsync(connectionLifetime.Token);
                            try
                            {
                                if(LocalVipShopWire.IsList(frame.ApiId)){await WriteReply(vipShopWire.List(frame,authentication.Actor));continue;}
                                var action=vipShopWire.Execute(frame,authentication.Actor,Guid.NewGuid().ToString("N"),
                                    itemBootstrapped && heroBootstrapped && dispatcher.HeroProgressionEnabled);
                                if(action.Denial is not null){if(action.Denial.Length>0)await WriteReply(action.Denial);continue;}
                                var result=action.Result??throw new InvalidDataException("Successful VIP shop action has no committed transaction");
                                using var response=new MemoryStream();
                                if(action.Before is not null)response.Write(action.Before);
                                var nextItem=itemCursor;var nextHero=heroCursor;
                                while(nextItem<result.ItemEventId)
                                {
                                    var progress=dispatcher.ProgressionProgress(new(nextItem,nextHero));
                                    if(progress.Bytes is null || progress.Cursor.Item<=nextItem)
                                        throw new InvalidDataException("Committed VIP shop delivery made no progress");
                                    response.Write(progress.Bytes);nextItem=progress.Cursor.Item;nextHero=progress.Cursor.Hero;
                                }
                                response.Write(action.After);
                                await WriteReply(response.ToArray());itemCursor=nextItem;heroCursor=nextHero;
                            }
                            finally{inventoryGate.Release();}
                            continue;
                        }
                        if(fakePaymentWire.Handles(frame.ApiId))
                        {
                            // Own rule local-fake-payment-v1: free package delivery, same item
                            // delivery order as API101 (balances, items, then success).
                            await inventoryGate.WaitAsync(connectionLifetime.Token);
                            try
                            {
                                if(!LocalFakePaymentWire.Grants(frame.ApiId)){await WriteReply(fakePaymentWire.List(frame,authentication.Actor));continue;}
                                var action=fakePaymentWire.Grant(frame,authentication.Actor,Guid.NewGuid().ToString("N"),
                                    itemBootstrapped && heroBootstrapped && dispatcher.HeroProgressionEnabled);
                                if(action.Denial is not null){await WriteReply(action.Denial);continue;}
                                var result=action.Result??throw new InvalidDataException("Successful package delivery has no committed transaction");
                                using var response=new MemoryStream();
                                response.Write(action.Before);
                                var nextItem=itemCursor;var nextHero=heroCursor;
                                while(nextItem<result.ItemEventId)
                                {
                                    var progress=dispatcher.ProgressionProgress(new(nextItem,nextHero));
                                    if(progress.Bytes is null || progress.Cursor.Item<=nextItem)
                                        throw new InvalidDataException("Committed package delivery made no progress");
                                    response.Write(progress.Bytes);nextItem=progress.Cursor.Item;nextHero=progress.Cursor.Hero;
                                }
                                response.Write(action.After);
                                // local-amber-card-v1: a bought Heliamber card unlocks the Heliamber Mine (Extra) at once; the client
                                // rebuilds its new-building list on every DyConst notify (EVENT_DY_CONST_NTF_UPDATE).
                                if(LocalShopExtras.Current is {AmberCardId:>0 and var amberCard} && frame.ApiId==LocalFakePaymentWire.VoucherPayCheckReq &&
                                   fakePaymentWire.PackageId(frame)==amberCard && MailActor() is { } buyer)
                                    try{response.Write(DyConstFrame(buyer.Character));}
                                    catch(Exception error) when(error is InvalidDataException or InvalidOperationException or Npgsql.NpgsqlException)
                                    {logger.LogError("DyConst after the Heliamber card failed: {ErrorType} {Reason}",error.GetType().Name,error.Message);}
                                await WriteReply(response.ToArray());itemCursor=nextItem;heroCursor=nextHero;
                                logger.LogInformation("Local fake payment delivered package {PackageId} via API {ApiId}",result.Package?.PackageId,frame.ApiId);
                            }
                            finally{inventoryGate.Release();}
                            continue;
                        }
                        if(frame.ApiName=="ApiItemBuyReq")
                        {
                            await inventoryGate.WaitAsync(connectionLifetime.Token);
                            try
                            {
                                if(!itemBootstrapped || !heroBootstrapped || !dispatcher.HeroProgressionEnabled){await WriteReply(purchaseWire.Ack(8));continue;}
                                var operationKey=Guid.NewGuid().ToString("N");
                                var action=purchaseWire.Execute(frame,authentication.Actor,operationKey);
                                if(action.Denial is not null){await WriteReply(action.Denial);continue;}
                                var result=action.Result??throw new InvalidDataException("Successful purchase has no committed transaction");
                                if(itemFault.TryCut(client,frame,authentication.Actor,operationKey,result.ItemEventId))return;
                                // Publish committed gems/items before the original Ack callback
                                // starts API102. Both commands retain separate transactions.
                                using var response=new MemoryStream();
                                response.Write(purchaseWire.Resources(result.Gems));
                                var nextItem=itemCursor;var nextHero=heroCursor;
                                while(nextItem<result.ItemEventId)
                                {
                                    var progress=dispatcher.ProgressionProgress(new(nextItem,nextHero));
                                    if(progress.Bytes is null || progress.Cursor.Item<=nextItem)
                                        throw new InvalidDataException("Committed purchase delivery made no progress");
                                    response.Write(progress.Bytes);nextItem=progress.Cursor.Item;nextHero=progress.Cursor.Hero;
                                }
                                response.Write(purchaseWire.Ack(1));
                                await WriteReply(response.ToArray());itemCursor=nextItem;heroCursor=nextHero;
                            }
                            finally{inventoryGate.Release();}
                            continue;
                        }
                        // local-avatars-v1: avatar/frame choice, instruction links (profile avatar page), avatar favourites.
                        if(avatarWire is not null && LocalAvatarWire.Handles(frame) && authentication.HasLiveGame && MailActor() is { } avatarActor)
                        {
                            byte[] avatarReply;
                            try{avatarReply=avatarWire.Reply(frame,avatarActor.Character);}
                            catch(Exception error) when(error is InvalidDataException or InvalidOperationException or ArgumentException or Npgsql.NpgsqlException)
                            {
                                logger.LogError("Avatar request failed: API {ApiId}: {ErrorType} {Reason}",frame.ApiId,error.GetType().Name,error.Message);
                                avatarReply=avatarWire.Fallback(frame);
                            }
                            await WriteReply(avatarReply);
                            logger.LogInformation("Avatar request answered: API {ApiId}",frame.ApiId);
                            continue;
                        }
                        // local-city-design-v1: local community layouts (8319 search, 8313 detail, 8311 upload, 8315 copy/share,
                        // 8317 claim, 8333/8335 slot keys, 240 active layout slot); 8316 to the uploader's open sessions on a copy.
                        if(LocalCityDesignService.Handles(frame.ApiName) && authentication.HasLiveGame && MailActor() is { } designActor)
                        {
                            LocalCityDesignService.Outcome designOutcome;
                            try{designOutcome=LocalCityDesignService.Reply(protocol,frame,designActor.Character,message=>logger.LogInformation("{Message}",message));}
                            catch(Exception error) when(error is InvalidDataException or InvalidOperationException or ArgumentException or FormatException or KeyNotFoundException or System.Text.Json.JsonException or Npgsql.NpgsqlException)
                            {
                                logger.LogError("City design request failed: API {ApiId}: {ErrorType} {Reason}",frame.ApiId,error.GetType().Name,error.Message);
                                designOutcome=new(frame.ApiName is "ApiCityDesignActionReq" or "ApiCityDesignInteractionClaimReq"?null:
                                    protocol.Frame("ApiCommAck",new Dictionary<string,object?>{["Api"]=frame.ApiId,["Code"]=LocalCityDesignService.BadParam}));
                            }
                            if(designOutcome.Reply is { } designReply)await WriteReply(designReply);
                            if(designOutcome.NotifyCharacter is { } uploader && designOutcome.Notification is { } designNtf && sessions is not null)
                            {
                                var reached=await sessions.Broadcast(designNtf,null,entry=>entry.PlayerId==uploader+1_000_000);
                                logger.LogInformation("City design interaction notice for character {Character} delivered to {Count} session(s)",uploader,reached);
                            }
                            logger.LogInformation("City design request answered: API {ApiId} ({Reply})",frame.ApiId,designOutcome.Reply is null?"no reply, none expected":"reply");
                            continue;
                        }
                        // local-share-v1: commander/city/layout share keys and the commander snapshot lookup (8341/8343/2154/2156).
                        if(LocalShareService.Handles(frame.ApiName) && authentication.HasLiveGame && MailActor() is { } shareActor)
                        {
                            byte[] shareReply;
                            await inventoryGate.WaitAsync(connectionLifetime.Token);
                            try
                            {
                                shareReply=LocalShareService.Reply(protocol,frame,shareActor.Character,
                                    // Same list as ApiHeroListAck: progression documents + local-commanders overlay, otherwise the
                                    // persisted roster (INativeHeroRoster) + overlay.
                                    heroId=>
                                    {
                                        IReadOnlyList<IReadOnlyDictionary<string,object?>>? heroes=ExpeditionHeroes();
                                        if(heroes is null)
                                        {
                                            var retained=authentication.Actor is INativeHeroRoster {PersistedHeroesEnabled:true} roster?roster.HeroRoster():[];
                                            heroes=commanderWire is not null?commanderWire.MergeHeroes(retained,authentication.Actor):retained;
                                        }
                                        return heroes.FirstOrDefault(h=>h.GetValueOrDefault("HeroId") is { } id && Convert.ToInt32(id)==heroId);
                                    },
                                    heroId=>LocalWarBookStore.Current?.List(shareActor.Account,shareActor.Character).Books
                                        .Where(b=>b["HeroId"] is { } owner && owner.GetValue<int>()==heroId).Select(b=>(object)LocalWarBookWire.Book(b)).ToArray(),
                                    message=>logger.LogInformation("{Message}",message));
                            }
                            catch(Exception error) when(error is InvalidDataException or InvalidOperationException or ArgumentException or FormatException or KeyNotFoundException or Npgsql.NpgsqlException)
                            {
                                logger.LogError("Share request failed: API {ApiId}: {ErrorType} {Reason}",frame.ApiId,error.GetType().Name,error.Message);
                                shareReply=protocol.Frame("ApiCommAck",new Dictionary<string,object?>{["Api"]=frame.ApiId,["Code"]=LocalShareService.BadParam});
                            }
                            finally{inventoryGate.Release();}
                            await WriteReply(shareReply);
                            logger.LogInformation("Share request answered: API {ApiId}",frame.ApiId);
                            continue;
                        }
                        // local-profile-rest-v1: typed acks for version, layout search, snapshot/castle share (2201/8319/8341/2156/2154).
                        if(LocalProfileRest.Handles(frame.ApiName) && authentication.HasLiveGame)
                        {
                            await WriteReply(LocalProfileRest.Reply(protocol,frame));
                            logger.LogInformation("Profile rest request answered: API {ApiId}",frame.ApiId);
                            continue;
                        }
                        // local-commander-space-v1: profile commander slots (9400/9401/9402).
                        if(LocalCommanderSpace.Handles(frame.ApiName) && authentication.HasLiveGame && MailActor() is { } spaceActor)
                        {
                            byte[] spaceReply;
                            try{spaceReply=LocalCommanderSpace.Current!.Reply(protocol,frame,spaceActor.Character);}
                            catch(Exception error) when(error is InvalidDataException or InvalidOperationException or ArgumentException or FormatException or Npgsql.NpgsqlException)
                            {
                                logger.LogError("Commander space request failed: API {ApiId}: {ErrorType} {Reason}",frame.ApiId,error.GetType().Name,error.Message);
                                spaceReply=protocol.Frame("ApiCommAck",new Dictionary<string,object?>{["Api"]=frame.ApiId,["Code"]=LocalCommanderSpace.BadParam});
                            }
                            await WriteReply(spaceReply);
                            logger.LogInformation("Commander space request answered: API {ApiId}",frame.ApiId);
                            continue;
                        }
                        // local-city-skins-v3: skin mall, favourites, hero skins, castle effects, photo wall.
                        if(LocalCitySkinRest.Handles(frame) && authentication.HasLiveGame && MailActor() is { } skinRestActor)
                        {
                            var skinRestWire=new LocalCitySkinRestWire(protocol,LocalCitySkinStore.Current!);
                            byte[] skinRestReply;
                            try{skinRestReply=skinRestWire.Reply(frame,skinRestActor.Character);}
                            catch(Exception error) when(error is InvalidDataException or InvalidOperationException or ArgumentException or FormatException or Npgsql.NpgsqlException or LocalRewardDenied)
                            {
                                logger.LogError("Skin request failed: API {ApiId}: {ErrorType} {Reason}",frame.ApiId,error.GetType().Name,error.Message);
                                skinRestReply=skinRestWire.Fallback(frame);
                            }
                            await WriteReply(skinRestReply);
                            logger.LogInformation("Skin request answered: API {ApiId} ({ApiName})",frame.ApiId,frame.ApiName);
                            continue;
                        }
                        // local-city-skins-v1/-v2: owned skins of every supported category (8700), equip (8704), default look (8705).
                        if(itemUseWire is not null && LocalItemUseWire.HandlesSkins(frame) && authentication.HasLiveGame && MailActor() is { } skinActor)
                        {
                            byte[] skinReply;
                            try{skinReply=itemUseWire.Skins(frame,skinActor.Character);}
                            catch(Exception error) when(error is InvalidDataException or InvalidOperationException or ArgumentException or Npgsql.NpgsqlException)
                            {
                                logger.LogError("City skin request failed: API {ApiId}: {ErrorType} {Reason}",frame.ApiId,error.GetType().Name,error.Message);
                                skinReply=frame.ApiName=="ApiSkinsListReq"?protocol.Frame("ApiSkinsListAck",new Dictionary<string,object?>
                                    {["List"]=Array.Empty<object>(),["Skins"]=Array.Empty<object>(),["SystemAvatarFavs"]=Array.Empty<object>()}):itemUseWire.Ack(frame.ApiId,8);
                            }
                            await WriteReply(skinReply);
                            logger.LogInformation("City skin request answered: API {ApiId}",frame.ApiId);
                            continue;
                        }
                        if(itemUseWire is not null && itemUseWire.Handles(frame) && MailActor() is { } itemUseActor)
                        {
                            // Own rule local-item-use-v1: item events, then state pushes, then the original CommAck.
                            await inventoryGate.WaitAsync(connectionLifetime.Token);
                            try
                            {
                                if(frame.ApiId!=LocalItemUseWire.SelectBoxContent && (!itemBootstrapped || !heroBootstrapped || !dispatcher.HeroProgressionEnabled))
                                {await WriteReply(itemUseWire.Ack(frame.ApiId,8));continue;}
                                LocalItemUseWire.ItemAction action;
                                try{action=itemUseWire.Execute(frame,itemUseActor.Account,itemUseActor.Character);}
                                catch(Exception error) when(error is InvalidDataException or InvalidOperationException or ArgumentException or Npgsql.NpgsqlException or
                                    Rok.Inventory.NativeItemRevisionConflictException or Rok.Inventory.NativeItemOperationConflictException)
                                {
                                    logger.LogError("Item use failed: API {ApiId}: {ErrorType} {Reason}",frame.ApiId,error.GetType().Name,error.Message);
                                    action=new(itemUseWire.Ack(frame.ApiId,8),null,[]);
                                }
                                if(action.Denial is not null)
                                {
                                    logger.LogInformation("Item use denied: API {ApiId}: {Reason}",frame.ApiId,action.Result?.Reason??"request");
                                    await WriteReply(action.Denial);continue;
                                }
                                using var response=new MemoryStream();
                                var nextItem=itemCursor;var nextHero=heroCursor;
                                while(nextItem<(action.Result?.ItemEventId??0))
                                {
                                    var progress=dispatcher.ProgressionProgress(new(nextItem,nextHero));
                                    if(progress.Bytes is null || progress.Cursor.Item<=nextItem)throw new InvalidDataException("Committed item use made no progress");
                                    response.Write(progress.Bytes);nextItem=progress.Cursor.Item;nextHero=progress.Cursor.Hero;
                                }
                                response.Write(action.After);
                                await WriteReply(response.ToArray());itemCursor=nextItem;heroCursor=nextHero;
                                if(action.Result is { } used)logger.LogInformation("Item use committed: API {ApiId}: {Reason}, item event {ItemEventId}",frame.ApiId,used.Reason,used.ItemEventId);
                            }
                            finally{inventoryGate.Release();}
                            continue;
                        }
                        if(frame.ApiId is 100 or 7993)
                        {
                            await inventoryGate.WaitAsync(connectionLifetime.Token);
                            try
                            {
                                if(!itemBootstrapped || !heroBootstrapped || !dispatcher.HeroProgressionEnabled)
                                {await WriteReply(resourceItemWire.Ack(frame.ApiId,8));continue;}
                                var operationKey=Guid.NewGuid().ToString("N");
                                var action=resourceItemWire.Execute(frame,authentication.Actor,operationKey);
                                if(action.Denial is not null){await WriteReply(action.Denial);continue;}
                                var result=action.Result??throw new InvalidDataException("Successful resource use has no committed transaction");
                                if(itemFault.TryCut(client,frame,authentication.Actor,operationKey,result.ItemEventId))return;
                                using var response=new MemoryStream();
                                response.Write(resourceItemWire.Resources(result.Resources!));
                                var nextItem=itemCursor;var nextHero=heroCursor;
                                while(nextItem<result.ItemEventId)
                                {
                                    var progress=dispatcher.ProgressionProgress(new(nextItem,nextHero));
                                    if(progress.Bytes is null || progress.Cursor.Item<=nextItem)
                                        throw new InvalidDataException("Committed resource item delivery made no progress");
                                    response.Write(progress.Bytes);nextItem=progress.Cursor.Item;nextHero=progress.Cursor.Hero;
                                }
                                // Original bag callback checks the cached item count. Its
                                // absolute item103 update must precede successful CommAck.
                                response.Write(resourceItemWire.Ack(frame.ApiId,1));
                                await WriteReply(response.ToArray());itemCursor=nextItem;heroCursor=nextHero;
                            }
                            finally{inventoryGate.Release();}
                            continue;
                        }
                        if(frame.ApiName=="ApiSpeedupReq" && hospitalWire is not null && LocalHospitalWire.IsHealingSpeedup(frame))
                        {
                            // local-hospital-v1: healing speedup items (Type 4). Hospital list
                            // first, then items and the original success Ack in one write.
                            await inventoryGate.WaitAsync(connectionLifetime.Token);
                            try
                            {
                                if(!itemBootstrapped || !heroBootstrapped || !dispatcher.HeroProgressionEnabled){await WriteReply(speedupWire.Ack(8));continue;}
                                var action=hospitalWire.Speedup(frame,authentication.Actor,Guid.NewGuid().ToString("N"));
                                if(action.Denial is not null){await WriteReply(action.Denial);continue;}
                                var result=action.Result??throw new InvalidDataException("Successful healing speedup has no committed transaction");
                                await trainingGate.WaitAsync(connectionLifetime.Token);
                                try
                                {
                                    var hospital=hospitalWire.Snapshot(authentication.Actor,hospitalCursor);
                                    using var response=new MemoryStream();
                                    response.Write(hospitalWire.Sync(hospital));
                                    var nextItem=itemCursor;var nextHero=heroCursor;
                                    while(nextItem<result.ItemEventId)
                                    {
                                        var progress=dispatcher.ProgressionProgress(new(nextItem,nextHero));
                                        if(progress.Bytes is null || progress.Cursor.Item<=nextItem)
                                            throw new InvalidDataException("Committed healing speedup delivery made no progress");
                                        response.Write(progress.Bytes);nextItem=progress.Cursor.Item;nextHero=progress.Cursor.Hero;
                                    }
                                    response.Write(speedupWire.Ack(1));
                                    await WriteReply(response.ToArray());
                                    hospitalCursor=hospital.Cursor;itemCursor=nextItem;heroCursor=nextHero;
                                }
                                finally{trainingGate.Release();}
                            }
                            finally{inventoryGate.Release();}
                            continue;
                        }
                        if(frame.ApiName=="ApiSpeedupReq")
                        {
                            await inventoryGate.WaitAsync(connectionLifetime.Token);
                            try
                            {
                                if(!itemBootstrapped || !heroBootstrapped || !dispatcher.HeroProgressionEnabled){await WriteReply(speedupWire.Ack(8));continue;}
                                var action=speedupWire.Execute(frame,authentication.Actor,Guid.NewGuid().ToString("N"));
                                if(action.Denial is not null){await WriteReply(action.Denial);continue;}
                                var result=action.Result??throw new InvalidDataException("Successful speedup has no committed transaction");
                                // Original item103 refreshes the speedup selection using
                                // the cached building deadline. Deliver211 first, then items
                                // and success together; commit cursors only after the write.
                                var city=constructionWire.CitySnapshot(authentication.Actor,cityUpgradeCursor);
                                if(city.Cursor<=cityUpgradeCursor || !city.Jobs.Any(j=>j.Id==result.Job?.Id))
                                    throw new InvalidDataException("Committed speedup building delivery absent");
                                using var response=new MemoryStream();
                                response.Write(constructionWire.CitySync(city));
                                var nextItem=itemCursor;var nextHero=heroCursor;
                                while(nextItem<result.ItemEventId)
                                {
                                    var progress=dispatcher.ProgressionProgress(new(nextItem,nextHero));
                                    if(progress.Bytes is null || progress.Cursor.Item<=nextItem)
                                        throw new InvalidDataException("Committed speedup delivery made no progress");
                                    response.Write(progress.Bytes);
                                    nextItem=progress.Cursor.Item;nextHero=progress.Cursor.Hero;
                                }
                                response.Write(speedupWire.Ack(1));
                                await WriteReply(response.ToArray());
                                cityUpgradeCursor=city.Cursor;itemCursor=nextItem;heroCursor=nextHero;
                            }
                            finally{inventoryGate.Release();}
                            continue;
                        }
                        if(frame.ApiName=="ApiHeroAddExpReq" && dispatcher.HeroProgressionEnabled)
                        {
                            await inventoryGate.WaitAsync(connectionLifetime.Token);
                            try
                            {
                                if(!itemBootstrapped || !heroBootstrapped)
                                {
                                    await WriteReply(protocol.Frame("ApiCommAck",new Dictionary<string,object?>{["Api"]=frame.ApiId,["Code"]=8}),xpTraceTicket);
                                    continue;
                                }
                                var key=progressionCommandPrefix+checked(++progressionCommandSequence).ToString(System.Globalization.CultureInfo.InvariantCulture);
                                var action=dispatcher.ExecuteHeroXp(frame,key);
                                if(action.Denial is not null){await WriteReply(action.Denial,xpTraceTicket);continue;}
                                var result=action.Result??throw new InvalidDataException("Successful XP action has no committed result");
                                // Drain every predecessor through the committed command.
                                // The final original OK1 follows its state notifications
                                // in one encrypted write; failed writes retain the cursor.
                                while(itemCursor<result.ItemEventId || heroCursor<result.HeroEventId)
                                {
                                    var progress=dispatcher.ProgressionProgress(new(itemCursor,heroCursor));
                                    if(progress.Bytes is null)throw new InvalidDataException("Committed XP delivery made no progress");
                                    var final=progress.Cursor.Item>=result.ItemEventId && progress.Cursor.Hero>=result.HeroEventId;
                                    await WriteReply(final?progress.Bytes.Concat(dispatcher.HeroXpSuccess(frame)).ToArray():progress.Bytes,xpTraceTicket);
                                    itemCursor=progress.Cursor.Item;heroCursor=progress.Cursor.Hero;
                                    if(final)break;
                                }
                            }
                            finally{inventoryGate.Release();}
                            continue;
                        }
                        if(frame.ApiName=="ApiHeroUpgradeTalentReq" && dispatcher.TalentUpgradeEnabled)
                        {
                            await inventoryGate.WaitAsync(connectionLifetime.Token);
                            try
                            {
                                if(!itemBootstrapped || !heroBootstrapped)
                                {
                                    await WriteReply(protocol.Frame("ApiCommAck",new Dictionary<string,object?>{["Api"]=frame.ApiId,["Code"]=8}));
                                    continue;
                                }
                                var key="native-talent:"+progressionCommandPrefix+checked(++talentCommandSequence).ToString(System.Globalization.CultureInfo.InvariantCulture);
                                var action=dispatcher.ExecuteTalentUpgrade(frame,key);
                                if(action.Denial is not null){await WriteReply(action.Denial);continue;}
                                var result=action.Result??throw new InvalidDataException("Successful talent allocation has no committed result");
                                while(heroCursor<result.HeroEventId)
                                {
                                    var progress=dispatcher.ProgressionProgress(new(itemCursor,heroCursor));
                                    if(progress.Bytes is null)throw new InvalidDataException("Committed talent delivery made no progress");
                                    var final=progress.Cursor.Hero>=result.HeroEventId;
                                    await WriteReply(final?progress.Bytes.Concat(dispatcher.HeroXpSuccess(frame)).ToArray():progress.Bytes);
                                    itemCursor=progress.Cursor.Item;heroCursor=progress.Cursor.Hero;
                                    if(final)break;
                                }
                            }
                            finally{inventoryGate.Release();}
                            continue;
                        }
                        if(frame.ApiId==370)
                        {
                            await inventoryGate.WaitAsync(connectionLifetime.Token);
                            try
                            {
                                if(!dispatcher.HeroSkillsEnabled || !itemBootstrapped || !heroBootstrapped)
                                {
                                    await WriteReply(protocol.Frame("ApiCommAck",new Dictionary<string,object?>{["Api"]=370,["Code"]=8}));
                                    continue;
                                }
                                var key="native-skill:"+progressionCommandPrefix+checked(++skillCommandSequence).ToString(System.Globalization.CultureInfo.InvariantCulture);
                                var action=dispatcher.ExecuteHeroSkill(frame,key);
                                if(action.Denial is not null){await WriteReply(action.Denial);continue;}
                                var result=action.Result??throw new InvalidDataException("Successful skill action has no committed result");
                                var success=dispatcher.HeroSkillSuccess(result);
                                while(itemCursor<result.ItemEventId || heroCursor<result.HeroEventId)
                                {
                                    var progress=dispatcher.ProgressionProgress(new(itemCursor,heroCursor));
                                    if(progress.Bytes is null)throw new InvalidDataException("Committed skill delivery made no progress");
                                    var final=progress.Cursor.Item>=result.ItemEventId && progress.Cursor.Hero>=result.HeroEventId;
                                    await WriteReply(final?progress.Bytes.Concat(success).ToArray():progress.Bytes);
                                    itemCursor=progress.Cursor.Item;heroCursor=progress.Cursor.Hero;
                                    if(final)break;
                                }
                            }
                            finally{inventoryGate.Release();}
                            continue;
                        }
                        if(frame.ApiId is 376 or 377 or 394 && dispatcher.TalentPageActionsEnabled)
                        {
                            await inventoryGate.WaitAsync(connectionLifetime.Token);
                            try
                            {
                                if(!itemBootstrapped || !heroBootstrapped)
                                {
                                    await WriteReply(protocol.Frame("ApiCommAck",new Dictionary<string,object?>{["Api"]=frame.ApiId,["Code"]=8}));
                                    continue;
                                }
                                var key="native-page:"+progressionCommandPrefix+checked(++pageCommandSequence).ToString(System.Globalization.CultureInfo.InvariantCulture);
                                var action=dispatcher.ExecuteTalentPage(frame,key);
                                if(action.Denial is not null){await WriteReply(action.Denial);continue;}
                                var result=action.Result??throw new InvalidDataException("Successful page action has no committed result");
                                while(itemCursor<result.ItemEventId || heroCursor<result.HeroEventId)
                                {
                                    var progress=dispatcher.ProgressionProgress(new(itemCursor,heroCursor));
                                    if(progress.Bytes is null)throw new InvalidDataException("Committed page delivery made no progress");
                                    var final=progress.Cursor.Item>=result.ItemEventId && progress.Cursor.Hero>=result.HeroEventId;
                                    await WriteReply(final?progress.Bytes.Concat(dispatcher.HeroXpSuccess(frame)).ToArray():progress.Bytes);
                                    itemCursor=progress.Cursor.Item;heroCursor=progress.Cursor.Hero;
                                    if(final)break;
                                }
                            }
                            finally{inventoryGate.Release();}
                            continue;
                        }
                        if(frame.ApiName is "ApiTechniqueReq" or "ApiTechniqueUpgradeReq" or "ApiTechniqueEndReq")
                        {
                            await researchGate.WaitAsync(connectionLifetime.Token);
                            try
                            {
                                if(dispatcher.Reply(frame) is { } researchReply)await WriteReply(researchReply);
                            }
                            finally{researchGate.Release();}
                            continue;
                        }
                        // local-guard-tower-v1: the Watchtower exists from the start (client has no build path for type 8);
                        // provisioned before the login bootstrap reads the city, also right after ApiCivilizationInitReq.
                        if(frame.ApiName=="ApiLoginReq" && LocalGuardTower.Current is { } guardTower && MailActor() is { } towerActor)
                        {
                            try{if(guardTower.Ensure(towerActor.Account,towerActor.Character))logger.LogInformation("Watchtower provisioned at level 1 ({Revision})",LocalGuardTower.Revision);}
                            catch(Exception error) when(error is InvalidDataException or UnauthorizedAccessException or Npgsql.NpgsqlException)
                            {logger.LogWarning("Watchtower provisioning skipped: {ErrorType}",error.GetType().Name);}
                        }
                        if(frame.ApiName=="ApiLoginReq" && dispatcher.DurableResearchEnabled)researchCursor=dispatcher.ResearchEventWatermark();
                        if(frame.ApiName=="ApiLoginReq" && dispatcher.DurableBuildingsEnabled)buildingCursor=dispatcher.BuildingEventWatermark();
                        // The regular gateway never fabricates diagnostic Scenario replies.
                        // Unsupported sessions are rejected explicitly until their native modules are integrated.
                        if(frame.ApiId is 3005 or 3008 or 3010)
                        {
                            await WriteReply(protocol.Frame("ApiCommAck",new Dictionary<string,object?>
                                { ["Api"]=frame.ApiId,["Code"]=8 }));
                            continue;
                        }
                        if(combatWire is not null && LocalCombatWire.Handles(frame.ApiId) && authentication.HasLiveGame && MailActor() is { } combatActor)
                        {
                            StartMarchTicks(combatActor.Character);
                            byte[] combatBytes;
                            try{combatBytes=combatWire.Handle(frame,combatActor.Account,combatActor.Character);}
                            catch(Exception error) when(error is InvalidDataException or ArgumentException or InvalidCastException or InvalidOperationException or Npgsql.NpgsqlException)
                            {
                                logger.LogInformation("Combat request rejected: API {ApiId} {ErrorType}",frame.ApiId,error.GetType().Name);
                                combatBytes=protocol.Frame("ApiCommAck",new Dictionary<string,object?>{["Api"]=frame.ApiId,["Code"]=8});
                            }
                            await WriteReply(combatBytes);
                            logger.LogInformation("Combat reply: {Count} bytes for API {ApiId}",combatBytes.Length,frame.ApiId);
                            continue;
                        }
                        // local-wall-commander-v1 (LocalWallCommander.cs): wall/garrison commander 374/385/386/9933.
                        if(pvpWire is not null && LocalWallCommanderWire.Handles(frame.ApiId) && authentication.HasLiveGame && MailActor() is { } wallActor)
                        {
                            byte[] wallBytes;
                            try{wallBytes=new LocalWallCommanderWire(pvpWire.Service).Handle(frame,wallActor.Account,wallActor.Character);}
                            catch(Exception error) when(error is InvalidDataException or ArgumentException or InvalidCastException or InvalidOperationException or KeyNotFoundException or Npgsql.NpgsqlException)
                            {
                                logger.LogInformation("Wall commander request rejected: API {ApiId} {ErrorType}",frame.ApiId,error.GetType().Name);
                                wallBytes=protocol.Frame("ApiCommAck",new Dictionary<string,object?>{["Api"]=frame.ApiId,["Code"]=8});
                            }
                            await WriteReply(wallBytes);
                            logger.LogInformation("Wall commander reply: {Count} bytes for API {ApiId}",wallBytes.Length,frame.ApiId);
                            continue;
                        }
                        if(pvpWire is not null && LocalPvpWire.Handles(frame.ApiId) && authentication.HasLiveGame && MailActor() is { } pvpActor)
                        {
                            StartMarchTicks(pvpActor.Character);
                            LocalPvpWire.Reply pvpReply;
                            try{pvpReply=pvpWire.Handle(frame,pvpActor.Account,pvpActor.Character);}
                            catch(Exception error) when(error is InvalidDataException or ArgumentException or InvalidCastException or InvalidOperationException or KeyNotFoundException or Npgsql.NpgsqlException)
                            {
                                logger.LogInformation("PvP request rejected: API {ApiId} {ErrorType}",frame.ApiId,error.GetType().Name);
                                pvpReply=new(protocol.Frame("ApiCommAck",new Dictionary<string,object?>{["Api"]=frame.ApiId,["Code"]=8}));
                            }
                            var pvpBytes=pvpReply.StockChanged?pvpReply.Bytes.Concat(MarchStock(pvpActor.Character)).ToArray():pvpReply.Bytes;
                            await WriteReply(pvpBytes);
                            logger.LogInformation("PvP reply: {Count} bytes for API {ApiId}",pvpBytes.Length,frame.ApiId);
                            continue;
                        }
                        if(marchWire is not null && LocalMarchWire.Handles(frame.ApiId) && authentication.HasLiveGame && MailActor() is { } marchActor)
                        {
                            StartMarchTicks(marchActor.Character);
                            LocalMarchWire.Reply marchReply;
                            try{marchReply=marchWire.Handle(frame,marchActor.Account,marchActor.Character,marchWire.Service.Rules.Settings.LegacyTargetId);}
                            catch(Exception error) when(error is InvalidDataException or ArgumentException or InvalidCastException or Npgsql.NpgsqlException)
                            {
                                logger.LogInformation("March request rejected: API {ApiId} {ErrorType}",frame.ApiId,error.GetType().Name);
                                marchReply=new(marchWire.Failure(frame,8));
                            }
                            if(!marchReply.PassToLegacy)
                            {
                                var marchBytes=marchReply.Bytes??[];
                                if(marchReply.StockChanged)marchBytes=marchBytes.Concat(MarchStock(marchActor.Character)).ToArray();
                                await WriteReply(marchBytes);
                                logger.LogInformation("March reply: {Count} bytes for API {ApiId}",marchBytes.Length,frame.ApiId);
                                if(frame.ApiId==1050)logger.LogInformation("Path preview 1050: {Request}",LocalMarchWire.PathSummary(frame.Fields)); // fix/garrison-3
                                continue;
                            }
                            if(marchReply.Bytes is { Length: >0 } marchPrefix)await WriteReply(marchPrefix);
                        }
                        if(world is not null && WorldMapSession.Handles(frame.ApiId) && authentication.HasLiveGame && authentication.Actor is not null)
                        {
                            worldSession??=world.Open(authentication.Actor,dispatcher);
                            worldPush??=SendWorldChanges();
                            if(frame.ApiId==1030)
                            {
                                await inventoryGate.WaitAsync(connectionLifetime.Token);
                                try
                                {
                                    if(world.Config.ConsumeItems && (!itemBootstrapped || !heroBootstrapped || !dispatcher.HeroProgressionEnabled))
                                    {await WriteReply(worldSession.RelocateDenial(8));continue;}
                                    var relocation=worldSession.Relocate(frame,Guid.NewGuid().ToString("N"));
                                    if(relocation.Denial is not null){await WriteReply(relocation.Denial);continue;}
                                    // Item103 precedes RelocateNtf and the successful CommAck in one write.
                                    using var response=new MemoryStream();
                                    var nextItem=itemCursor;var nextHero=heroCursor;
                                    while(nextItem<relocation.ItemEventId)
                                    {
                                        var progress=dispatcher.ProgressionProgress(new(nextItem,nextHero));
                                        if(progress.Bytes is null || progress.Cursor.Item<=nextItem)throw new InvalidDataException("Committed relocation item delivery made no progress");
                                        response.Write(progress.Bytes);nextItem=progress.Cursor.Item;nextHero=progress.Cursor.Hero;
                                    }
                                    response.Write(relocation.Success!);
                                    // local-scout-v1: the new city square opens in the persistent fog (pushed as fog tiles).
                                    if(scoutWire is not null && MailActor() is { } relocated && world.Registry.Get(Rok.Persistence.WorldCharIds.Castle(relocated.Character)) is { } newCity)
                                        response.Write(scoutWire.FogFrame(scoutWire.Service.RelocationOpened(relocated.Character,newCity.X,newCity.Y)));
                                    await WriteReply(response.ToArray());itemCursor=nextItem;heroCursor=nextHero;
                                    logger.LogInformation("World relocation committed for API 1030");
                                }
                                finally{inventoryGate.Release();}
                                continue;
                            }
                            var worldReply=worldSession.Reply(frame);
                            if(frame.ApiId==1001)
                            {
                                worldReply=worldDefaults.Complete(protocol,worldReply);
                                if(fogFixture is not null)worldReply=fogFixture.CompleteWorldGeometry(worldReply);
                                var trainingSnapshot=trainingWire.Snapshot(authentication.Actor);
                                worldReply=worldReply.Concat(trainingWire.Sync(trainingSnapshot)).ToArray();
                                trainingCursor=trainingSnapshot.Cursor;
                                // local-marches-v1: every active march of the owner after map entry.
                                if(marchWire is not null && MailActor() is { } enterActor)
                                {
                                    StartMarchTicks(enterActor.Character);
                                    worldReply=worldReply.Concat(marchWire.IndexFrame(marchWire.Service.Active(enterActor.Character),marchWire.Service.NowMs)).ToArray();
                                }
                                // local-scout-v1: scout speed buff 6005 (camp SpeedBuff) for the path preview, then owner pushes.
                                if(scoutWire is not null && MailActor() is { } scoutEnter)
                                {
                                    worldReply=worldReply.Concat(scoutWire.BuffFrame(scoutEnter.Character)).ToArray();
                                    StartScoutTicks(scoutEnter.Character);
                                }
                            }
                            await WriteReply(worldReply);
                            logger.LogInformation("World map reply: {Count} bytes for API {ApiId}",worldReply.Length,frame.ApiId);
                            if(frame.ApiId==1001 && worldTicks is null)worldTicks=SendWorldTicks();
                            continue;
                        }
                        // local-emoji-v1: map emote -> ApiMapEmojiNtf to every session seeing the target (and the sender).
                        if(world is not null && frame.ApiId==WorldMapSession.EmojiUseApi && LocalClientRules.Emoji is not null &&
                           authentication.HasLiveGame && authentication.Actor is not null)
                        {
                            worldSession??=world.Open(authentication.Actor,dispatcher);
                            worldPush??=SendWorldChanges();
                            var emojiUse=worldSession.UseEmoji(frame);
                            await WriteReply(emojiUse.Reply);
                            logger.LogInformation("Map emoji {EmojiId} on CharId {Target} from character {Character}: code {Code}, MapEmojiNtf in own reply {Own}, pushed to {Others} other views (target in registry {InRegistry})",
                                emojiUse.EmojiId,emojiUse.Target,worldSession.Character,emojiUse.Code,emojiUse.Code==1,emojiUse.Others,emojiUse.InRegistry);
                            continue;
                        }
                        // local-kvk-v1: a finished season brings the city home before the login replies read its position.
                        if(frame.ApiName=="ApiLoginReq" && endgameWire is not null && MailActor() is { } kvkActor)
                        {
                            try{if(endgameWire.Store.ReconcileKvk(kvkActor.Character))logger.LogInformation("KvK season ended: city returned home");}
                            catch(Exception error) when(error is InvalidDataException or InvalidOperationException or Npgsql.NpgsqlException){logger.LogError("KvK reconcile failed: {ErrorType}",error.GetType().Name);}
                            // local-crystal-v1/local-amber-v1: season-end removal (balances, mine work, Crystal Mines) before the city is read.
                            SeasonChange(kvkActor.Account,kvkActor.Character);
                        }
                        var reply = fogFixture?.Reply(frame,authentication.PlayerId,authentication.Actor) ?? coordinateRoutes.Reply(frame,dispatcher,authentication.PlayerId) ?? dispatcher.Reply(frame);
                        // local-idle-requests-v2: last resort for requests no feature answers (docs/local-rules/idle-requests.md).
                        if(reply is null && idleNet?.Reply(frame) is { } idleReply)
                        {reply=idleReply;logger.LogInformation("Idle catalog reply for API {ApiId} {Api}",frame.ApiId,frame.ApiName);}
                        if (reply is not null)
                        {
                            if(frame.ApiName=="ApiLoginReq")reply=reply.Concat(NativeTimebaseSnapshotV590.Notification(protocol,clock)).ToArray();
                            if(frame.ApiName=="ApiEnterWorldMapReq")
                            {
                                reply=worldDefaults.Complete(protocol,reply);
                                if(fogFixture is not null)reply=fogFixture.CompleteWorldGeometry(reply);
                                // The regular world bootstrap may replace the troop
                                // roster after login. Reapply the durable training
                                // snapshot last so newly trained units survive that
                                // native map-entry update in the client cache.
                                var trainingSnapshot=trainingWire.Snapshot(authentication.Actor);
                                reply=reply.Concat(trainingWire.Sync(trainingSnapshot)).ToArray();
                                trainingCursor=trainingSnapshot.Cursor;
                            }
                            if(frame.ApiName=="ApiPlayerInfoReq")
                            {
                                // The later native player-info bootstrap includes its own troop
                                // roster and can overwrite the map-entry snapshot above. Reapply
                                // the durable roster after that response as well.
                                var trainingSnapshot=trainingWire.Snapshot(authentication.Actor);
                                reply=reply.Concat(trainingWire.Sync(trainingSnapshot)).ToArray();
                                trainingCursor=trainingSnapshot.Cursor;
                            }
                            await WriteReply(reply,xpTraceTicket,dispatcher.IsForeignBuildingRequest(frame));
                            if(frame.ApiName=="ApiFogReq" && authentication.HasLiveGame && fogFixture is not null)fogUpdates??=SendFogDiagnosticUpdates();
                            if (frame.ApiName == "ApiLoginReq")
                            {
                                authentication.CommitLogin();
                                nativeSession = true;
                                if(sessions is not null && !sessionRegistered && authentication.Actor is { } sessionActor)
                                {
                                    // An older session of the same character (half-open after a network loss, or a
                                    // second device) ends with the original KickNtf RepeatLogin (docs/specs/reconnect.md).
                                    var kicked=await sessions.KickCharacter(sessionActor.PlayerId,connectionId,protocol.Frame("ApiKickNtf",new Dictionary<string,object?>
                                        {["PlayerId"]=sessionActor.PlayerId,["SessionId"]=0,["Reason"]=NativeSessionRegistry.RepeatLogin}));
                                    if(kicked>0)logger.LogInformation("Ended {Count} older sessions of the same character (KickNtf RepeatLogin)",kicked);
                                    sessions.Register(new(connectionId,sessionActor.AppUid,sessionActor.PlayerId,bytes=>WriteReply(bytes),
                                        ()=>{connectionLifetime.Cancel();client.Dispose();}));
                                    sessionRegistered=true;
                                }
                                // A role awaiting its civilization has no city, army or resources yet.
                                // Its state snapshots follow the LoginAck of ApiCivilizationInitReq.
                                if(!authentication.AwaitingCivilization)
                                {
                                await trainingGate.WaitAsync(connectionLifetime.Token);
                                try
                                {
                                    var snapshot=trainingWire.Snapshot(authentication.Actor);
                                    await WriteReply(trainingWire.Sync(snapshot));trainingCursor=snapshot.Cursor;
                                    if(hospitalWire is not null)
                                    {
                                        var hospital=hospitalWire.Snapshot(authentication.Actor);
                                        await WriteReply(hospitalWire.Sync(hospital with{ReadyJobsAfter=[]}));hospitalCursor=hospital.Cursor;
                                    }
                                }
                                finally{trainingGate.Release();}
                                if(vipWire.Enabled && authentication.Actor is PostgresNativeGameStore)await WriteReply(vipWire.Login(authentication.Actor)); // local-vip-v1
                                // local-city-design-v1: unclaimed copies of the own layouts (HUD bubble on the build button).
                                if(LocalCityDesignService.Current is not null && MailActor() is { } designLoginActor)
                                {
                                    try
                                    {
                                        if(LocalCityDesignService.LoginNtf(protocol,designLoginActor.Character) is { } designNtf)
                                        {await WriteReply(designNtf);logger.LogInformation("City design interaction notice at login for character {Character}",designLoginActor.Character);}
                                    }
                                    catch(Npgsql.NpgsqlException error){logger.LogError("City design login notice failed: {ErrorType}",error.GetType().Name);}
                                }
                                if(expeditionWire is not null && MailActor() is { } expeditionLogin)await WriteReply(expeditionWire.Login(expeditionLogin.Character)); // local-expedition-v1
                                if(ceroliWire is not null && MailActor() is { } ceroliLogin)ceroliWire.Login(ceroliLogin.Character); // local-ceroli-v1
                                constructionCursor=constructionWire.Snapshot(authentication.Actor,0,true).Cursor;
                                upgradeCursor=constructionWire.UpgradeSnapshot(authentication.Actor,0,true).Cursor;
                                cityUpgradeCursor=constructionWire.CitySnapshot(authentication.Actor,0,true).Cursor;
                                resourceBuildingCursor=constructionWire.ResourceSnapshot(authentication.Actor,0,true).Cursor;
                                }
                                trainingTicks??=SendTrainingTicks();
                                constructionTicks??=SendConstructionTicks();
                                // local-scout-v1: camp completion in the city creates scouts; pushes run from login on.
                                if(authentication.HasLiveGame && !authentication.AwaitingCivilization && scoutWire is not null && MailActor() is { } scoutLogin)
                                {
                                    StartScoutTicks(scoutLogin.Character);
                                    try{await WriteReply(scoutWire.BuffFrame(scoutLogin.Character));}
                                    catch(Exception error) when(error is InvalidDataException or Npgsql.NpgsqlException){logger.LogError("Scout login buff failed: {ErrorType}",error.GetType().Name);}
                                }
                                authExpiry ??= ExpireAuthentication();
                                logger.LogInformation("Native connection authenticated for local role");
                                if(authentication.HasLiveGame && dispatcher.DurableBuildingsEnabled)buildingTicks??=SendBuildingTicks();
                                if(authentication.HasLiveGame && dispatcher.DurableResearchEnabled)researchTicks??=SendResearchTicks();
                                // A role awaiting its civilization gets its mailbox after API18 re-enters this bootstrap.
                                if(authentication.HasLiveGame && !authentication.AwaitingCivilization && mailWire is not null && MailActor() is { } mailLogin)
                                {
                                    try
                                    {
                                        var created=mailWire.Store.EnsureLoginMails(mailLogin.Character);
                                        if(created.Length>0)logger.LogInformation("Local login mails created: {Count}",created.Length);
                                    }
                                    catch(InvalidDataException error){logger.LogError("Local login mails rejected: {Reason}",error.Message);}
                                    await mailGate.WaitAsync(connectionLifetime.Token);
                                    try{mailCursor=mailWire.Store.OutboxWatermark(mailLogin.Character);mailLive=false;await WriteReply(mailWire.Login(mailLogin.Character));}
                                    finally{mailGate.Release();}
                                    mailTicks??=SendMailTicks();
                                }
                                if(authentication.HasLiveGame && allianceWire is not null && authentication.Actor is PostgresNativeGameStore && onlineCharacter==0)
                                {
                                    allianceCursor=allianceWire.Watermark(authentication.Actor);
                                    onlineCharacter=LocalAllianceWire.Owner(authentication.Actor).Character;LocalAllianceOnline.Enter(onlineCharacter);
                                    // The alliance bootstrap never blocks the login itself.
                                    try{await WriteReply(allianceWire.LoginBootstrap(authentication.Actor));}
                                    catch(Exception error) when(error is InvalidDataException or Npgsql.NpgsqlException or InvalidOperationException){logger.LogError("Alliance login bootstrap failed: {ErrorType} {Reason}",error.GetType().Name,error.Message);}
                                    allianceTicks??=SendAllianceTicks();
                                }
                                // local-pvp-v1: own shield and wall state; march pushes (attacks, rallies, garrison) from login on.
                                if(authentication.HasLiveGame && !authentication.AwaitingCivilization && pvpWire is not null && MailActor() is { } pvpLogin)
                                {
                                    try{StartMarchTicks(pvpLogin.Character);await WriteReply(pvpWire.Login(pvpLogin.Character));}
                                    catch(Exception error) when(error is InvalidDataException or Npgsql.NpgsqlException or InvalidOperationException){logger.LogError("PvP login state failed: {ErrorType} {Reason}",error.GetType().Name,error.Message);}
                                }
                                // local-item-buffs-v1 / local-city-skins-v1: running buff items (group "item") and the equipped skin's buffs (group "skin").
                                if(authentication.HasLiveGame && !authentication.AwaitingCivilization && itemUseWire is not null && MailActor() is { } buffLogin)
                                {
                                    try
                                    {
                                        var itemBuffs=itemUseWire.ItemBuffLogin(buffLogin.Character);
                                        if(itemBuffs.Length>0)await WriteReply(itemBuffs);
                                        if(LocalCitySkinStore.Current is { } loginSkins)
                                        {
                                            loginSkins.ExpireEquipped(buffLogin.Character);
                                            if(loginSkins.EquippedSkinId(buffLogin.Character)>0)await WriteReply(itemUseWire.SkinBuffFrame(buffLogin.Character));
                                        }
                                    }
                                    catch(Exception error) when(error is InvalidDataException or Npgsql.NpgsqlException or InvalidOperationException){logger.LogError("Buff item login state failed: {ErrorType} {Reason}",error.GetType().Name,error.Message);}
                                }
                                // local-commander-space-v1: bonus group "hero_space" of the appointed commander slots.
                                if(authentication.HasLiveGame && !authentication.AwaitingCivilization && LocalCommanderSpace.Current is { } heroSpace && MailActor() is { } spaceLogin)
                                {
                                    try{await WriteReply(heroSpace.BuffFrame(protocol,spaceLogin.Character));}
                                    catch(Exception error) when(error is InvalidDataException or Npgsql.NpgsqlException or InvalidOperationException){logger.LogError("Commander space buff login failed: {ErrorType} {Reason}",error.GetType().Name,error.Message);}
                                }
                                // local-civilization-buffs-v1: the civilization bonus group "civilization" (BuffHandler shows only announced bonuses).
                                if(authentication.HasLiveGame && !authentication.AwaitingCivilization && LocalCivilizationBuffs.Current is { } civBuffs && MailActor() is { } civLogin)
                                {
                                    try{await WriteReply(civBuffs.LoginFrame(protocol,civLogin.Character));}
                                    catch(Exception error) when(error is InvalidDataException or Npgsql.NpgsqlException or InvalidOperationException){logger.LogError("Civilization buff login failed: {ErrorType} {Reason}",error.GetType().Name,error.Message);}
                                }
                                // local-events-v1: 1201 after the LoginAck (client needs hasGotFullDataFromServer).
                                if(authentication.HasLiveGame && !authentication.AwaitingCivilization && eventWire is not null && MailActor() is { } eventLogin)
                                {
                                    await eventGate.WaitAsync(connectionLifetime.Token);
                                    try
                                    {
                                        eventWire.Store.Bus?.Collect(eventLogin.Character);
                                        eventWire.Store.RecordLogin(eventLogin.Character);
                                        eventStamp=eventWire.Store.Stamp();
                                        await WriteReply(eventWire.Login(eventLogin.Character));
                                        foreach(var auto in eventWire.Store.GrantAutomatic(eventLogin.Account,eventLogin.Character))
                                        {
                                            await WriteReply(eventWire.Resources(auto));
                                            logger.LogInformation("Local event task auto-granted at login: character {Character}, ledger {Ledger}",eventLogin.Character,auto.LedgerId);
                                        }
                                        // Client HUD shows the event entrance only from City Hall Event_Unlock_Level (4).
                                        logger.LogInformation("Local events pushed: {Count} visible events (1201) for character {Character}",eventWire.Store.Visible().Length,eventLogin.Character);
                                    }
                                    catch(Exception error) when(error is InvalidDataException or Npgsql.NpgsqlException){logger.LogError("Local event login failed: {ErrorType} {Reason}",error.GetType().Name,error.Message);}
                                    finally{eventGate.Release();}
                                    eventTicks??=SendEventTicks(eventLogin.Character);
                                }
                                // local-arena-v1: ApiArenaTicketNtf = AsyncPVPData.OtherInfo, required by AsyncPVPMgr.OpenArenaCondition.
                                if(authentication.HasLiveGame && !authentication.AwaitingCivilization && arenaWire is not null && MailActor() is { } arenaLogin)
                                {
                                    try{arenaWire.Store.Settle();await WriteReply(arenaWire.TicketNtf(arenaLogin.Character));}
                                    catch(Exception error) when(error is InvalidDataException or InvalidOperationException or Npgsql.NpgsqlException)
                                    {logger.LogError("Arena login state failed: {ErrorType} {Reason}",error.GetType().Name,error.Message);}
                                }
                                // local-endgame-v1: test passports (explicit allocation), Lost Kingdom countries, crystal balance/factory.
                                if(authentication.HasLiveGame && !authentication.AwaitingCivilization && endgameWire is not null && MailActor() is { } endgameLogin)
                                {
                                    try
                                    {
                                        endgameWire.Store.GrantTestPassports(endgameLogin.Account,endgameLogin.Character);
                                        var switches=endgameWire.SwitchFrame(formationWire?.ClientSwitches); // V2 kingdom list (relocate_version_time), hero travel
                                        if(switches.Length>0)await WriteReply(switches);
                                        var secondPassword=endgameWire.SecondPasswordFrame(); // no secondary password locally
                                        if(secondPassword.Length>0)await WriteReply(secondPassword);
                                        if(endgameWire.Store.MyLostLandId(endgameLogin.Character)!=0)await WriteReply(endgameWire.LostLandInfoNtf());
                                        var crystal=endgameWire.CrystalLogin(endgameLogin.Character);
                                        if(crystal.Length>0)await WriteReply(crystal);
                                        // local-amber-trials-v1: Valor, passed stage and daily reward before the Lost Kingdom list asks (9329).
                                        if(trialsWire is not null && trialsWire.Trials.Active(endgameLogin.Character))await WriteReply(trialsWire.InfoNtf(endgameLogin.Character));
                                        var honor=endgameWire.HonorLogin(endgameLogin.Character); // local-kvk-combat-v1 honour roll, local-kvk-season-v1 events, title buffs
                                        if(honor.Length>0)await WriteReply(honor);
                                        endgameTicks??=SendEndgameTicks();
                                    }
                                    catch(Exception error) when(error is InvalidDataException or InvalidOperationException or Npgsql.NpgsqlException)
                                    {logger.LogError("Endgame login state failed: {ErrorType} {Reason}",error.GetType().Name,error.Message);}
                                }
                                // local-hero-travel-v1 without local-endgame-v1: the travel switch alone (one ApiSwitchFunctionNtf).
                                else if(authentication.HasLiveGame && !authentication.AwaitingCivilization && endgameWire is null && formationWire?.ClientSwitches is {Count:>0} formationSwitches)
                                    await WriteReply(LocalEndgameWire.Switches(protocol,formationSwitches));
                                // local-world-discovery-v1: DyConst auto_explore_ab (auto exploration switch in the scout camp panel).
                                // local-world-pve-v1: Report_Stat_Show merged into the same (table-replacing) frame.
                                // local-amber-card-v1: can_build_green_crystal_ore while the Heliamber card is active.
                                if(authentication.HasLiveGame && !authentication.AwaitingCivilization &&
                                   (scoutWire is not null || LocalWorldPveSettings.Current?.ReportStats==true || LocalShopExtras.Current?.AmberCardId>0))
                                {
                                    byte[] dyConst;
                                    try{dyConst=DyConstFrame(MailActor()?.Character);}
                                    catch(Exception error) when(error is InvalidDataException or InvalidOperationException or Npgsql.NpgsqlException)
                                    {logger.LogError("DyConst login state failed: {ErrorType} {Reason}",error.GetType().Name,error.Message);dyConst=LocalWorldPveWire.MergeDyConst(protocol,scoutWire?.DyConstFrame()??[]);}
                                    if(dyConst.Length>0)await WriteReply(dyConst);
                                }
                                if(authentication.HasLiveGame && !authentication.AwaitingCivilization && progressWire is not null && MailActor() is { } progressLogin)
                                {
                                    await progressGate.WaitAsync(connectionLifetime.Token);
                                    try{await WriteReply(ProgressLogin(progressLogin.Account,progressLogin.Character));}
                                    catch(Exception error) when(error is InvalidDataException or Npgsql.NpgsqlException or UnauthorizedAccessException)
                                    {logger.LogError("Progress login skipped: {ErrorType} {Reason}",error.GetType().Name,error.Message);}
                                    finally{progressGate.Release();}
                                    progressTicks??=SendProgressTicks();
                                }
                            }
                            logger.LogInformation("Gateway reply: {Count} bytes for API {ApiId}",
                                reply.Length, frame.ApiId);
                            if (frame.ApiName == "ApiNewBuildingReq" && farmCompletion is null &&
                                dispatcher.PendingFarmCompletion() is { } pending)
                                farmCompletion = SendFarmCompletion(pending.EndMs, pending.Delay);
                            if (frame.ApiName == "ApiEnterWorldMapReq" && worldTicks is null)
                                worldTicks = SendWorldTicks();
                        }
                        else if(frame.ApiName=="ApiLoginPhaseEndReq" && authentication.HasLiveGame)
                        {
                            // This native request is fire-and-forget. Its dispatcher result is
                            // null, so send persisted training state as a push after bootstrap.
                            var trainingSnapshot=trainingWire.Snapshot(authentication.Actor);
                            await WriteReply(trainingWire.Sync(trainingSnapshot));
                            trainingCursor=trainingSnapshot.Cursor;
                        }
                        if(loginHeld){_loginGate.Release();loginHeld=false;}
                    }
                    buffered -= consumed;
                    if (buffered > 0) Buffer.BlockCopy(buffer, consumed, buffer, 0, buffered);
                }
                if (buffered == buffer.Length)
                    throw new InvalidDataException("Gateway frame exceeds receive buffer");
            }
        }
        catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
        {
            logger.LogInformation("No further client data on 3101 after {ElapsedMs} ms",
                elapsed.ElapsedMilliseconds);
        }
        catch (InvalidDataException error)
        {
            logger.LogInformation("Rejected malformed gateway frame on 3101: {Reason}", error.Message);
            if (buffered > 0 && Environment.GetEnvironmentVariable("ROK_GATEWAY_TRACE_PREFIX") == "1")
                logger.LogInformation("Rejected gateway prefix: {Prefix}",
                    Convert.ToHexString(buffer.AsSpan(0, Math.Min(buffered, 8))));
        }
        catch (IOException error)
        {
            var socketCode = (error.InnerException as SocketException)?.SocketErrorCode.ToString() ?? "other";
            logger.LogInformation("Read ended on 3101 after {ElapsedMs} ms with {SocketCode}",
                elapsed.ElapsedMilliseconds, socketCode);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            // Do not expose account fields or packet bodies in a diagnostic.
            // A faulted accept loop otherwise remains hidden behind WhenAll
            // while the diagnostic listener continues to run.
            logger.LogError("Gateway handler failed: {ErrorType}{SqlState}; {Stack}",
                error.GetType().Name, error is Npgsql.PostgresException pg?" "+pg.SqlState:"", error.StackTrace);
        }
        finally
        {
            if(sessionRegistered)sessions!.Unregister(connectionId);
            if(loginHeld)_loginGate.Release();
            connectionLifetime.Cancel();
            world?.Close(worldSession);
            // Await every owned producer even when one faults during a peer
            // disconnect; no timer may outlive its stream or write semaphore.
            await Task.WhenAll(new[] { farmCompletion, worldTicks, fogUpdates, authExpiry, buildingTicks,itemTicks,trainingTicks,constructionTicks,researchTicks,mailTicks,worldPush,questTicks,allianceTicks,marchTicks,eventTicks,progressTicks,scoutTicks }.OfType<Task>());
            if(onlineCharacter!=0)LocalAllianceOnline.Leave(onlineCharacter);
        }
    }

    private static byte[]? ParseGreeting(VersionedProtocolAdapter protocol, INativeGameStore store)
    {
        var hex = Environment.GetEnvironmentVariable("ROK_GATEWAY_GREETING_HEX");
        var message = Environment.GetEnvironmentVariable("ROK_GATEWAY_GREETING_MESSAGE");
        if (!string.IsNullOrWhiteSpace(hex) && !string.IsNullOrWhiteSpace(message))
            throw new InvalidOperationException("Choose one experimental gateway greeting source");
        if (!string.IsNullOrWhiteSpace(message))
        {
            if (message == "SxNtf")
                return protocol.Frame("ApiSxNtf", new Dictionary<string, object?>
                {
                    ["K1"] = 12345, ["K2"] = 67890
                });
            if (message == "StreamConnect")
                return protocol.Frame("ApiStreamConnect", new Dictionary<string, object?>());
            if (message == "LostLandListNtf")
                return protocol.Frame("ApiLostLandListNtf", new Dictionary<string, object?>
                {
                    ["Id"] = 0, ["List"] = Array.Empty<object>(),
                    ["Ids"] = Array.Empty<int>(), ["KvkPreDiff"] = 0L,
                    ["KvkPreOpenList"] = Array.Empty<object>()
                });
            if (message == "LoginAck")
            {
                var city = store.Login("LocalTester");
                return protocol.Frame("ApiLoginAck", new Dictionary<string, object?>
                {
                    ["PlayerId"] = 1L,
                    ["ServerId"] = 1,
                    ["Name"] = city.Nickname,
                    ["Civilization"] = NativeCivilization.Of(store),
                    ["TownCenterLevel"] = city.CityHallLevel
                });
            }
            throw new InvalidOperationException("Unsupported experimental gateway greeting message");
        }
        if (string.IsNullOrWhiteSpace(hex)) return null;
        if (hex.Length % 2 != 0 || hex.Length > 128)
            throw new InvalidOperationException("ROK_GATEWAY_GREETING_HEX must encode at most 64 bytes");
        return Convert.FromHexString(hex);
    }

    private static int ParseGreetingDelay()
    {
        var raw = Environment.GetEnvironmentVariable("ROK_GATEWAY_GREETING_DELAY_MS");
        if (string.IsNullOrWhiteSpace(raw)) return 0;
        if (!int.TryParse(raw, out var delay) || delay is < 0 or > 30000)
            throw new InvalidOperationException("ROK_GATEWAY_GREETING_DELAY_MS must be 0..30000");
        return delay;
    }

    private static byte[]? ParseFollowup(VersionedProtocolAdapter protocol)
    {
        var message = Environment.GetEnvironmentVariable("ROK_GATEWAY_FOLLOWUP_MESSAGE");
        if (string.IsNullOrWhiteSpace(message)) return null;
        if (message != "TitanLandListInfoAck")
            throw new InvalidOperationException("Unsupported experimental gateway followup message");
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("ROK_GATEWAY_GREETING_MESSAGE")))
            throw new InvalidOperationException("Experimental gateway followup requires a greeting");
        return protocol.Frame("ApiTitanLandListInfoAck", new Dictionary<string, object?>
        { ["Infos"] = Array.Empty<object>() });
    }
}
