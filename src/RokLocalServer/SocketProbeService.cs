using System.Net;
using System.Net.Sockets;
using System.Diagnostics;
using System.Collections.Concurrent;

// Handles selected 1.1.12.20 gateway messages; keeps the unrelated 17088 listener diagnostic.
public sealed class SocketProbeService(ILogger<SocketProbeService> logger,
    VersionedProtocolAdapter protocol, INativeGameStore store,
    LocalGatewayDispatcher dispatcher, NativeWorldClock clock,
    LocalSdkCredentialIssuer? credentials = null,NativeDispatcherDirectory? directory=null,NativeDungeonTransport? dungeonTransport=null) : BackgroundService
{
    private readonly NativeDungeonTransport? _dungeonTransport=dungeonTransport ?? (protocol.CompleteRegistry?new(protocol,protocol.SchemaPath):null);
    private readonly LocalSdkCredentialIssuer _credentials=credentials??LocalSdkPage.Issuer;
    private readonly byte[]? _gatewayGreeting = ParseGreeting(protocol, store);
    private readonly int _gatewayGreetingDelayMs = ParseGreetingDelay();
    private readonly byte[]? _gatewayFollowup = ParseFollowup(protocol);
    private readonly bool _nativeCipher = Environment.GetEnvironmentVariable("ROK_GATEWAY_GREETING_MESSAGE") == "SxNtf";
    private sealed record ConnectionWork(TcpClient Client, TaskCompletionSource Completion);
    private readonly ConcurrentDictionary<long, ConnectionWork> _connections = new();
    private readonly SemaphoreSlim _gatewaySlots = ConnectionSlots("ROK_GATEWAY_MAX_CONNECTIONS", 128);
    private readonly SemaphoreSlim _diagnosticSlots = ConnectionSlots("ROK_DIAGNOSTIC_MAX_CONNECTIONS", 16);
    private long _nextConnectionId;
    private readonly TcpListener[] _listeners =
    [
        new(IPAddress.Loopback, 3101),
        new(IPAddress.Loopback, 17088)
    ];

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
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
                var work = new ConnectionWork(client, new(TaskCreationOptions.RunContinuationsAsynchronously));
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
                    await HandleGatewayAsync(client, protocol, dispatcher, clock, logger, _nativeCipher, _credentials, directory, _dungeonTransport, stoppingToken);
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

    private static SemaphoreSlim ConnectionSlots(string name, int fallback)
    {
        var value = Environment.GetEnvironmentVariable(name);
        var limit = fallback;
        if (!string.IsNullOrEmpty(value) && (!int.TryParse(value, out limit) || limit is < 1 or > 4096))
            throw new InvalidOperationException($"{name} must be between 1 and 4096.");
        return new(limit, limit);
    }

    private static async Task HandleGatewayAsync(TcpClient client, VersionedProtocolAdapter protocol,
        LocalGatewayDispatcher dispatcher, NativeWorldClock clock, ILogger logger, bool encrypted,
        LocalSdkCredentialIssuer credentials, NativeDispatcherDirectory? directory,NativeDungeonTransport? dungeonTransport,CancellationToken stoppingToken)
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
        Task? authExpiry = null;
        Task? buildingTicks = null;
        Task? researchTicks = null;
        Task? itemTicks=null;
        long itemCursor=0;
        long heroCursor=0;
        bool itemBootstrapped=false,heroBootstrapped=false;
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
                logger.LogError("Owned item delivery rejected: {ErrorType}",error.GetType().Name);
                connectionLifetime.Cancel();client.Dispose();
            }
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
        long researchCursor=0;
        async Task SendResearchTicks()
        {
            try
            {
                using var timer=new PeriodicTimer(TimeSpan.FromSeconds(1));
                while(await timer.WaitForNextTickAsync(connectionLifetime.Token))
                {
                    if(!authentication.HasLiveGame)continue;
                    var progress=dispatcher.ResearchProgress(researchCursor);
                    if(progress.Bytes is not null){await WriteReply(progress.Bytes);researchCursor=progress.Cursor;}
                }
            }
            catch(OperationCanceledException) when(connectionLifetime.IsCancellationRequested){}
            catch(IOException){logger.LogInformation("Client disconnected before durable research delivery");}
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
        async Task WriteReply(byte[] bytes,NativeHeroXpRequestTrace.Ticket? xpTraceTicket=null)
        {
            var xpPlaintext=heroXpTrace.PrepareReply(xpTraceTicket,bytes);
            // Diagnostic acceptance profile; the greeting stays unwrapped.
            if (!string.IsNullOrEmpty(containerMode))
                bytes = NativeMessageContainers.Wrap(protocol, bytes, containerMode);
            await writeGate.WaitAsync(connectionLifetime.Token);
            try
            {
                if (sendCipher is not null)
                {
                    bytes = bytes.ToArray();
                    sendCipher.ApplyFrames(bytes);
                }
                try
                {
                    await stream.WriteAsync(bytes, connectionLifetime.Token);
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
                while (await timer.WaitForNextTickAsync(connectionLifetime.Token))
                {
                    var progress = dispatcher.WorldProgress(lastMarch);
                    lastMarch = progress.State;
                    if (progress.Bytes is not null) await WriteReply(progress.Bytes);
                    await WriteReply(clock.Notification(protocol));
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
                        var xpTraceTicket=frame.ApiId==391?heroXpTrace.Record(frame,authentication.PlayerId,isolatedXpFrame):null;
                        if(frame.ApiId==375)talentTrace.Record(frame,authentication.PlayerId,isolatedTalentFrame);
                        if (header == 6 && frame.ApiName == "ApiClientLogReq" &&
                            frame.Fields?.GetValueOrDefault("Data") is byte[] logData)
                            logger.LogInformation("Native large ClientLog payload: {Bytes} bytes, SHA256 {Sha256}",
                                logData.Length, Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(logData)).ToLowerInvariant());
                        if (frame.ApiName == "ApiNewBuildingReq" && frame.Fields is not null)
                        {
                            var position = frame.Fields.GetValueOrDefault("Pos") as Dictionary<string, object?>;
                            logger.LogInformation("Native building placement: type={Type}, x={X}, y={Y}",
                                frame.Fields.GetValueOrDefault("Type"), position?.GetValueOrDefault("X"), position?.GetValueOrDefault("Y"));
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
                        if(frame.ApiName=="ApiLoginReq" && dispatcher.DurableBuildingsEnabled)buildingCursor=dispatcher.BuildingEventWatermark();
                        if(frame.ApiName=="ApiLoginReq" && dispatcher.DurableResearchEnabled)researchCursor=dispatcher.ResearchEventWatermark();
                        var reply = dispatcher.Reply(frame);
                        if (reply is not null)
                        {
                            await WriteReply(reply,xpTraceTicket);
                            if (frame.ApiName == "ApiLoginReq")
                            {
                                authentication.CommitLogin();
                                nativeSession = true;
                                authExpiry ??= ExpireAuthentication();
                                logger.LogInformation("Native connection authenticated for local role");
                                if(authentication.HasLiveGame && dispatcher.DurableBuildingsEnabled)buildingTicks??=SendBuildingTicks();
                                if(authentication.HasLiveGame && dispatcher.DurableResearchEnabled)researchTicks??=SendResearchTicks();
                            }
                            logger.LogInformation("Gateway reply: {Count} bytes for API {ApiId}",
                                reply.Length, frame.ApiId);
                            if (frame.ApiName == "ApiNewBuildingReq" && farmCompletion is null &&
                                dispatcher.PendingFarmCompletion() is { } pending)
                                farmCompletion = SendFarmCompletion(pending.EndMs, pending.Delay);
                            if (frame.ApiName == "ApiEnterWorldMapReq" && worldTicks is null)
                                worldTicks = SendWorldTicks();
                        }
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
            logger.LogError("Gateway handler failed: {ErrorType}; {Stack}",
                error.GetType().Name, error.StackTrace);
        }
        finally
        {
            connectionLifetime.Cancel();
            // Await every owned producer even when one faults during a peer
            // disconnect; no timer may outlive its stream or write semaphore.
            await Task.WhenAll(new[] { farmCompletion, worldTicks, authExpiry, buildingTicks, researchTicks, itemTicks }.OfType<Task>());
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
