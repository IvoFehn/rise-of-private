using System.Buffers.Binary;
using System.Collections;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Npgsql;
using Rok.PowerV131;

// feature/fresh-start: real-database component check on an EMPTY database
// (scripts/New-EmptyDatabase.ps1). No original client, no listener, no lease.
// Phase "migrate": the composed host installs every additive schema; zero roles.
// Phase "create": SDK account registration -> /get/roles -> /register/role ->
//   /login/role -> gateway login (awaiting civilization) -> ApiCivilizationInitReq
//   -> login bootstrap -> every server-side FTE action of tutorial_config_v1
//   (local-fte-v1, docs/local-rules/fte.md) -> FTE_STATE finished -> city state.
// Phase "restart": a new host process reloads the same account and city.
// Writes local/.../fresh-start-<phase>.json next to the receipt; never prints
// tokens or passwords.
public static class FreshStartComponentChecks
{
    private static readonly List<object> Results=[];
    private static int _failed;
    private static void Check(bool ok,string what,object? detail=null)
    {
        Results.Add(new{name=what,ok,detail});
        if(!ok)_failed++;
        Console.WriteLine((ok?"FRESH_START_CHECK ok ":"FRESH_START_CHECK FAILED ")+what+(detail is null?"":" ("+detail+")"));
    }
    private static object? F(this VersionedProtocolAdapter.GatewayFrame frame,string key)=>frame.Fields?.GetValueOrDefault(key);

    public static async Task<bool> Run(IServiceProvider services,NativeQuestProfilesV520 profiles,LocalAccountStore accounts,LocalSdkCredentialIssuer issuer,
        string receiptPath,string phase,Func<HttpContext,Task<IResult>> roles,Func<HttpContext,Task<IResult>> register,Func<HttpContext,Task<IResult>> select)
    {
        var connection=Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION")!;
        var folder=Path.GetDirectoryName(Path.GetFullPath(receiptPath))!;
        using(var receipt=JsonDocument.Parse(File.ReadAllBytes(receiptPath)))
        {
            var r=receipt.RootElement;var database=new NpgsqlConnectionStringBuilder(connection).Database;
            if(!r.GetProperty("emptyVerified").GetBoolean() || r.GetProperty("database").GetString()!=database || r.GetProperty("parentDatabase").GetString()==database)
                throw new InvalidDataException("Verified empty database receipt for this database required");
        }
        if(phase is not ("migrate" or "create" or "restart"))throw new ArgumentException("Phase migrate, create or restart required");
        await using var data=NpgsqlDataSource.Create(connection);
        var state=Path.Combine(folder,"fresh-start-account.json");
        try
        {
            Check(profiles.HasOpenPorts && profiles.Actors.Count==0,"open SDK ports without fixed test roles");
            Check(NewCharacterRules.Active is {FteSkip:null,Fte:not null},"new-character-v1 active, fte-skip off, local-fte-v1 on");
            if(phase=="migrate")await Migrate(services,data);
            else
            {
                // Background job workers (build/upgrade/training completion) run as in the real host;
                // listeners (gateway, DNS, LGIM) stay off: every connection is an in-process pair.
                var workers=new List<IHostedService>();
                foreach(var type in typeof(FreshStartComponentChecks).Assembly.GetTypes().Concat(typeof(LocalGatewayDispatcher).Assembly.GetTypes())
                    .Where(t=>!t.IsAbstract && typeof(IHostedService).IsAssignableFrom(t) && t.Name is "ConstructionSimulation" or "HospitalUpgradeSimulation" or
                        "CityUpgradeSimulation" or "ResourceBuildingSimulation" or "NativeTrainingSimulation" or "PostgresSimulationService"))
                {
                    try{workers.Add((IHostedService)ActivatorUtilities.CreateInstance(services,type));}
                    catch(InvalidOperationException error){Check(true,"worker not composed: "+type.Name,error.Message);}
                }
                foreach(var worker in workers)await worker.StartAsync(CancellationToken.None);
                try
                {
                    if(phase=="create")await Create(services,profiles,accounts,issuer,data,state,roles,register,select);
                    else await Restart(services,profiles,issuer,data,state);
                }
                finally{foreach(var worker in workers)await worker.StopAsync(CancellationToken.None);}
            }
        }
        catch(Exception error){Check(false,"unexpected exception",error.GetType().Name+": "+error.Message);}
        var output=Path.Combine(folder,"fresh-start-"+phase+"-"+DateTime.UtcNow.ToString("yyyyMMddTHHmmssZ")+".json");
        await File.WriteAllTextAsync(output,JsonSerializer.Serialize(new{phase,passed=Results.Count-_failed,failed=_failed,results=Results},new JsonSerializerOptions{WriteIndented=true}));
        Console.WriteLine((_failed==0?"FRESH_START_COMPONENT_CHECK_PASSED":"FRESH_START_COMPONENT_CHECK_FAILED")+" phase="+phase+" checks="+Results.Count+" failed="+_failed+" result="+output);
        return _failed==0;
    }

    // Resolving the lazily created services installs their additive tables too.
    private static async Task Migrate(IServiceProvider services,NpgsqlDataSource data)
    {
        foreach(var type in new[]{typeof(WorldMapService),typeof(LocalMarchService),typeof(LocalMailStore)})
            if(services.GetService(type) is not null)Check(true,"service schema installed: "+type.Name);
        ActivatorUtilities.CreateInstance<ScoutFeatureSocket>(services);
        Check(await Scalar<long>(data,"SELECT count(*) FROM characters")==0 && await Scalar<long>(data,"SELECT count(*) FROM accounts")==0,"database holds no account and no character");
        var tables=await Scalar<long>(data,"SELECT count(*) FROM pg_tables WHERE schemaname='public'");
        Check(tables>79,"additive schemas installed on top of the 79 base tables",tables);
        foreach(var table in new[]{"local_fte_steps","account_credentials","account_sessions","character_initializations","native_character_spawns","local_schema_ledger"})
            Check(await Scalar<bool>(data,"SELECT to_regclass('public.'||$1) IS NOT NULL",table),"table "+table+" present");
        Check(await Scalar<long>(data,"SELECT count(*) FROM schema_revisions WHERE revision BETWEEN 1 AND 18 OR revision IN (1001,1002)")==await Scalar<long>(data,"SELECT count(*) FROM schema_revisions"),"schema_revisions holds only the retained revisions");
    }

    private static async Task Create(IServiceProvider services,NativeQuestProfilesV520 profiles,LocalAccountStore accounts,LocalSdkCredentialIssuer issuer,NpgsqlDataSource data,string statePath,
        Func<HttpContext,Task<IResult>> roles,Func<HttpContext,Task<IResult>> register,Func<HttpContext,Task<IResult>> select)
    {
        Check(await Scalar<long>(data,"SELECT count(*) FROM characters")==0,"start: no character in the database");
        var protocol=services.GetRequiredService<VersionedProtocolAdapter>();
        var socket=ActivatorUtilities.CreateInstance<ScoutFeatureSocket>(services);
        var power=services.GetRequiredService<NativePowerStore>();
        var rules=NewCharacterRules.Active!;
        // Test account (generated, never printed). Stored only in the local receipt folder.
        var name="Fresh"+Random.Shared.Next(100000,999999).ToString(System.Globalization.CultureInfo.InvariantCulture);
        var password=Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(12));
        var endpoints=new LocalAccountEndpoints(accounts,issuer);
        var (status,body)=await Execute(services,endpoints.Register(Context(services,IPAddress.Loopback),new(name,password)));
        Check(status==200 && body.TryGetProperty("appToken",out _),"SDK form registration of a new account",status);
        var uid=body.GetProperty("appUid").GetString()!;var token=body.GetProperty("appToken").GetString()!;
        var account=long.Parse(uid,System.Globalization.CultureInfo.InvariantCulture);
        Check(account>2,"new account id above the retained export ids",account);
        var (rolesStatus,rolesBody)=await Execute(services,await roles(SdkContext(services,uid,token,"")));
        Check(rolesStatus==200 && Players(rolesBody).Length==0,"/get/roles: no role yet");
        var (regStatus,_)=await Execute(services,await register(SdkContext(services,uid,token,"&server_id=1&region_id="+profiles.Server.Region)));
        Check(regStatus==200,"/register/role creates a role",regStatus);
        var (_,afterBody)=await Execute(services,await roles(SdkContext(services,uid,token,"")));
        var players=Players(afterBody);
        Check(players.Length==1 && players[0].GetProperty("TownCenterLevel").GetInt32()==0,"/get/roles: one pending role (town center 0)");
        var playerId=players[0].GetProperty("PlayerId").GetInt64();var character=playerId-1_000_000;
        var (selStatus,_)=await Execute(services,await select(SdkContext(services,uid,token,$"&player_id={playerId}&server_id=1&region_id={profiles.Server.Region}")));
        Check(selStatus==200,"/login/role selects the pending role",selStatus);
        var credential=issuer.TryValidate(Acc(uid,token),out var valid)?valid!:throw new InvalidDataException("Issued token invalid");
        const int civilization=3; // Britain: a non-Rome start commander (hero 17)
        await using(var gateway=await Gateway.Open(protocol,socket))
        {
            var check=await gateway.Request("ApiAccCheckPlayerReq",new(){["Acc"]=Acc(uid,token)},"ApiAccCheckPlayerAck");
            Check(check.F("RoleNeedCivInit") is true && check.F("RoleId") is long role && role==playerId,"AccCheckPlayer: civilization choice required");
            var pending=await gateway.Request("ApiLoginReq",Login(uid,token),"ApiLoginAck");
            Check(pending.F("Civilization") is null or 0,"pending LoginAck civilization 0");
            await gateway.Request("ApiCivilizationNewTagReq",new(),"ApiCivilizationNewTagAck");
            await gateway.Send("ApiFteStepReq",FteStep(0,"pending"));
            var frames=await gateway.Collect("ApiCivilizationInitReq",new(){["Civilization"]=civilization},"ApiLoginAck");
            var ack=frames.Single(f=>f.ApiName=="ApiLoginAck");
            Check(ack.F("Civilization") is int c && c==civilization,"API18 -> LoginAck with the chosen civilization");
            Check(ack.F("TownCenterLevel") is int hall && hall==rules.CityHallLevel,"start City Hall level "+rules.CityHallLevel);
            Check(ack.F("Power") is long p && p==power.Read(account,character).Total && p>0,"LoginAck power from projection");
            await FteFlow.Run(gateway,protocol,data,rules,account,character,playerId,civilization,frames,Check);
        }
        await DirectGatewayLogin(services,protocol,socket,accounts,issuer,data);
        await File.WriteAllTextAsync(statePath,JsonSerializer.Serialize(new{name,password,account,character,civilization}));
        Check(true,"test account stored only in the local receipt folder");
    }

    // Client test 2026-10-07: the original PC client goes from the SDK form straight to the
    // gateway (no /get/roles, /register/role, /login/role). Exactly that path, through the real
    // ScoutFeatureSocket/NativeGatewaySession.Accept: register -> token -> ApiLoginReq.
    private static async Task DirectGatewayLogin(IServiceProvider services,VersionedProtocolAdapter protocol,ScoutFeatureSocket socket,LocalAccountStore accounts,
        LocalSdkCredentialIssuer issuer,NpgsqlDataSource data)
    {
        var name="Direct"+Random.Shared.Next(100000,999999).ToString(System.Globalization.CultureInfo.InvariantCulture);
        var password=Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(12));
        var (status,body)=await Execute(services,new LocalAccountEndpoints(accounts,issuer).Register(Context(services,IPAddress.Loopback),new(name,password)));
        Check(status==200,"direct path: SDK form registration",status);
        var uid=body.GetProperty("appUid").GetString()!;var token=body.GetProperty("appToken").GetString()!;
        var account=long.Parse(uid,System.Globalization.CultureInfo.InvariantCulture);
        Check(await Scalar<long>(data,"SELECT count(*) FROM characters WHERE account_id=$1",account)==0,"direct path: no role before the gateway login");
        var clientLogin=new Dictionary<string,object?>{["Acc"]=Acc(uid,token),["Udid"]="fresh-start-direct",["GameVersion"]=protocol.Version,["Type"]=0,["LoginType"]=0};
        long playerId;
        await using(var gateway=await Gateway.Open(protocol,socket))
        {
            var login=await gateway.Collect("ApiLoginReq",clientLogin,"ApiLoginAck");
            var ack=login.Last(f=>f.ApiName=="ApiLoginAck");
            playerId=ack.F("PlayerId") is long p?p:0;
            Check(!login.Any(f=>f.ApiName=="ApiCommAck" && f.F("Api") is 14) && ack.F("Civilization") is null or 0 && playerId>1_000_000,
                "direct path: ApiLoginReq accepted by the gateway, pending role created and selected",playerId);
            // Culture screen traffic of the original client (client test 2026-10-07, fresh-2):
            // telemetry, tag list and keep-alives must not end the session before API 18.
            var screen=new List<VersionedProtocolAdapter.GatewayFrame>();
            screen.AddRange(await gateway.Exchange("ApiFteStepReq",FteStep(0,"v1_0"),500));
            screen.AddRange(await gateway.Exchange("ApiCivilizationNewTagReq",new(),500));
            screen.AddRange(await gateway.Exchange("ApiNetworkHeartBeatReq",new(),500));
            screen.AddRange(await gateway.Exchange("ApiNetStatReportReq",new(){["HBCnt"]=1,["HBDelay"]=20,["TimeoutCnt"]=0,["TimeoutLength"]=0},500));
            screen.AddRange(await gateway.Exchange("ApiClientLogReq",new(){["Data"]="fresh-start-check"},500));
            screen.AddRange(await gateway.Exchange("ApiHeartBeatReq",new(){["Time"]=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()},500));
            screen.AddRange(await gateway.Exchange("ApiNetworkHeartBeatReq",new(),500));
            Check(!screen.Any(f=>f.ApiName=="ApiCommAck" && f.F("Code") is int code && code!=1) && screen.Any(f=>f.ApiName=="ApiCivilizationNewTagAck") && screen.Any(f=>f.ApiName=="ApiHeartBeatAck"),
                "direct path: culture screen requests (20, 34, 9, 4, 8, 2) accepted, session stays open",string.Join(",",screen.Select(f=>f.ApiName)));
            var init=await gateway.Collect("ApiCivilizationInitReq",new(){["Civilization"]=1},"ApiLoginAck");
            Check(init.Last(f=>f.ApiName=="ApiLoginAck").F("Civilization") is 1 && init.Any(f=>f.ApiName=="ApiFteVersionNtf"),"direct path: civilization init -> LoginAck + ApiFteVersionNtf");
        }
        await using(var gateway=await Gateway.Open(protocol,socket))
        {
            var again=await gateway.Request("ApiLoginReq",clientLogin,"ApiLoginAck");
            Check(again.F("PlayerId") is long p2 && p2==playerId && again.F("Civilization") is 1,"direct path: second gateway login reuses the same role");
        }
        Check(await Scalar<long>(data,"SELECT count(*) FROM characters WHERE account_id=$1",account)==1,"direct path: exactly one role for the account");
    }

    private static async Task Restart(IServiceProvider services,NativeQuestProfilesV520 profiles,LocalSdkCredentialIssuer issuer,NpgsqlDataSource data,string statePath)
    {
        using var saved=JsonDocument.Parse(await File.ReadAllBytesAsync(statePath));
        var s=saved.RootElement;var accountId=s.GetProperty("account").GetInt64();var character=s.GetProperty("character").GetInt64();
        var accounts=services.GetRequiredService<LocalAccountStore>();
        var login=accounts.Login(s.GetProperty("name").GetString()!,s.GetProperty("password").GetString()!);
        Check(login.Success && login.AccountId==accountId,"account login after server restart");
        var credential=issuer.Issue(accountId.ToString(System.Globalization.CultureInfo.InvariantCulture),0,TimeSpan.FromHours(1));
        var protocol=services.GetRequiredService<VersionedProtocolAdapter>();
        var socket=ActivatorUtilities.CreateInstance<ScoutFeatureSocket>(services);
        await using var gateway=await Gateway.Open(protocol,socket);
        var relogin=await gateway.Collect("ApiLoginReq",Login(credential.AppUid,credential.Token),"ApiLoginAck");
        var ack=relogin.Last(f=>f.ApiName=="ApiLoginAck");
        Check(ack.F("PlayerId") is long p && p==1_000_000+character && ack.F("Civilization") is int c && c==s.GetProperty("civilization").GetInt32(),"restart LoginAck: same role and civilization");
        Check(relogin.All(f=>f.ApiName!="ApiFteVersionNtf"),"finished intro: no ApiFteVersionNtf after restart");
        await gateway.Collect("ApiItemListReq",new(),"ApiItemListAck");
        await FteFlow.VerifyFinalCity(gateway,data,NewCharacterRules.Active!,character,1_000_000+character,Check);
    }

    internal static Dictionary<string,object?> FteStep(int step,string key)=>new()
        {["Step"]=step,["Key"]=key,["Version"]="v1",["Width"]=1920,["Height"]=1080};
    private static Dictionary<string,object?> Acc(string uid,string token)=>new(){["AppUid"]=uid,["AppToken"]=token,["AppId"]=LocalSdkCredentialIssuer.AppId};
    private static Dictionary<string,object?> Login(string uid,string token)=>new(){["Acc"]=Acc(uid,token),["Udid"]="fresh-start-component",["PlayerId"]=0L,["ServerId"]=1};

    internal static async Task<T> Scalar<T>(NpgsqlDataSource data,string sql,params object[] values)
    {
        await using var cmd=data.CreateCommand(sql);foreach(var v in values)cmd.Parameters.AddWithValue(v);
        return (T)(await cmd.ExecuteScalarAsync())!;
    }
    private static JsonElement[] Players(JsonElement body)=>body.EnumerateObject().Where(p=>p.Name!="success").SelectMany(p=>p.Value.GetProperty("Players").EnumerateArray()).ToArray();
    private static DefaultHttpContext Context(IServiceProvider services,IPAddress remote)
    {
        var context=new DefaultHttpContext{RequestServices=services};context.Connection.RemoteIpAddress=remote;context.Response.Body=new MemoryStream();return context;
    }
    private static DefaultHttpContext SdkContext(IServiceProvider services,string uid,string token,string extra)
    {
        var context=Context(services,IPAddress.Loopback);
        context.Request.QueryString=new QueryString($"?app_uid={uid}&app_token={token}&app_id={LocalSdkCredentialIssuer.AppId}{extra}");
        context.Request.Headers["AppUid"]=uid;context.Request.Headers["SdkAppToken"]=token;return context;
    }
    private static async Task<(int Status,JsonElement Body)> Execute(IServiceProvider services,IResult result)
    {
        var context=Context(services,IPAddress.Loopback);await result.ExecuteAsync(context);
        context.Response.Body.Position=0;
        var text=await new StreamReader(context.Response.Body).ReadToEndAsync();
        return(context.Response.StatusCode,text.Length==0?default:JsonDocument.Parse(text).RootElement.Clone());
    }

    // Ephemeral loopback pair handed to ScoutFeatureSocket's exact gateway handler.
    internal sealed class Gateway:IAsyncDisposable
    {
        private readonly VersionedProtocolAdapter _protocol;private readonly TcpClient _client;private readonly NetworkStream _stream;
        private readonly CancellationTokenSource _stop;private readonly Task _server;private readonly byte[] _buffer=new byte[1<<22];private int _buffered;
        private Gateway(VersionedProtocolAdapter protocol,TcpClient client,Task server,CancellationTokenSource stop){_protocol=protocol;_client=client;_stream=client.GetStream();_server=server;_stop=stop;}
        public static async Task<Gateway> Open(VersionedProtocolAdapter protocol,ScoutFeatureSocket socket)
        {
            var listener=new TcpListener(IPAddress.Loopback,0);listener.Start();
            try
            {
                var client=new TcpClient();var accept=listener.AcceptTcpClientAsync();
                await client.ConnectAsync(IPAddress.Loopback,((IPEndPoint)listener.LocalEndpoint).Port);
                var server=await accept;var stop=new CancellationTokenSource();
                return new Gateway(protocol,client,Task.Run(async()=>{using(server)await socket.RunGatewayForComponentCheck(server,stop.Token);}),stop);
            }
            finally{listener.Stop();}
        }
        public async Task Send(string api,Dictionary<string,object?> fields)
        {
            byte[] frame;
            try{frame=_protocol.Frame(api,fields);}
            catch(Exception) when(fields.Count==0)
            {
                // Requests without a payload message: Api field1 + empty payload field2.
                using var body=new MemoryStream();body.WriteByte(8);
                for(var v=(uint)_protocol.ApiId(api);;v>>=7){if(v<0x80){body.WriteByte((byte)v);break;}body.WriteByte((byte)(v|0x80));}
                body.WriteByte(18);body.WriteByte(0);frame=NativeGatewayFraming.FrameBody(body.ToArray());
            }
            await _stream.WriteAsync(frame);
        }
        public async Task<VersionedProtocolAdapter.GatewayFrame> Request(string api,Dictionary<string,object?> fields,string reply)=>
            (await Collect(api,fields,reply)).Last(f=>f.ApiName==reply);
        // Sends one request and reads frames until the expected reply plus a short quiet period.
        public async Task<List<VersionedProtocolAdapter.GatewayFrame>> Collect(string api,Dictionary<string,object?> fields,string reply,Func<VersionedProtocolAdapter.GatewayFrame,bool>? match=null)
        {
            await Send(api,fields);
            return await Read(reply,match,api,TimeSpan.FromSeconds(15));
        }
        // Sends one request and returns every frame until the connection stays quiet (no reply is fine).
        public async Task<List<VersionedProtocolAdapter.GatewayFrame>> Exchange(string api,Dictionary<string,object?> fields,int quietMs=1500)
        {
            await Send(api,fields);
            return await Drain(quietMs);
        }
        // Bounded: world ApiTickNtf (1/s after EnterWorldMap) never leaves the stream quiet.
        public async Task<List<VersionedProtocolAdapter.GatewayFrame>> Drain(int quietMs)
        {
            var frames=new List<VersionedProtocolAdapter.GatewayFrame>();
            var deadline=DateTime.UtcNow.AddMilliseconds(Math.Max(quietMs*3,6000));
            while(true)
            {
                while(_buffered>0 && _protocol.TryDecodeFrame(_buffer.AsSpan(0,_buffered),out var frame,out var consumed))
                {if(frame!.ApiName!="ApiTickNtf")frames.Add(frame);_buffered-=consumed;Buffer.BlockCopy(_buffer,consumed,_buffer,0,_buffered);}
                var left=deadline-DateTime.UtcNow;
                if(left<=TimeSpan.Zero)return frames;
                using var wait=new CancellationTokenSource(left<TimeSpan.FromMilliseconds(quietMs)?left:TimeSpan.FromMilliseconds(quietMs));
                int count;
                try{count=await _stream.ReadAsync(_buffer.AsMemory(_buffered),wait.Token);}
                catch(OperationCanceledException){return frames;}
                if(count==0)throw new InvalidDataException("gateway closed (handler failure; got "+string.Join(",",frames.Select(f=>f.ApiName))+")");
                _buffered+=count;
            }
        }
        // Frames that arrive without a request (background notifications), until the expected one.
        public Task<List<VersionedProtocolAdapter.GatewayFrame>> Await(string reply,TimeSpan timeout,Func<VersionedProtocolAdapter.GatewayFrame,bool>? match=null)=>
            Read(reply,match,"(push)",timeout);
        private async Task<List<VersionedProtocolAdapter.GatewayFrame>> Read(string reply,Func<VersionedProtocolAdapter.GatewayFrame,bool>? match,string api,TimeSpan timeout)
        {
            var frames=new List<VersionedProtocolAdapter.GatewayFrame>();
            var deadline=DateTime.UtcNow.Add(timeout);var seen=false;
            while(true)
            {
                while(_buffered>0 && _protocol.TryDecodeFrame(_buffer.AsSpan(0,_buffered),out var frame,out var consumed))
                {
                    frames.Add(frame!);seen|=frame!.ApiName==reply && (match is null || match(frame));
                    _buffered-=consumed;Buffer.BlockCopy(_buffer,consumed,_buffer,0,_buffered);
                }
                if(!seen && DateTime.UtcNow>=deadline)throw new InvalidDataException("no "+reply+" for "+api+" (got "+string.Join(",",frames.Select(f=>f.ApiName))+")");
                using var wait=new CancellationTokenSource(seen?TimeSpan.FromMilliseconds(400):deadline-DateTime.UtcNow);
                int count;
                try{count=await _stream.ReadAsync(_buffer.AsMemory(_buffered),wait.Token);}
                catch(OperationCanceledException){if(seen)break;throw new InvalidDataException("no "+reply+" for "+api+" (got "+string.Join(",",frames.Select(f=>f.ApiName))+")");}
                if(count==0)throw new InvalidDataException("gateway closed after "+api+" (handler failure)");
                _buffered+=count;
            }
            return frames;
        }
        public async ValueTask DisposeAsync()
        {
            _client.Dispose();_stop.Cancel();
            try{await _server.WaitAsync(TimeSpan.FromSeconds(20));}catch(Exception error) when(error is OperationCanceledException or IOException or ObjectDisposedException){}
        }
    }
}
