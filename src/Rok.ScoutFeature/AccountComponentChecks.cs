using System.Net;
using System.Text.Json;
using Npgsql;
using Rok.PowerV131;

// In-process local-accounts-v1 checks on the fully composed server (before any
// listener starts). Enabled only by ROK_ACCOUNTS_SELF_CHECK=<result.json> on an
// isolated test database clone. Writes results; never prints tokens/passwords.
public static class AccountComponentChecks
{
    public static async Task<bool> Run(string output,IServiceProvider services,NativeQuestProfilesV520 profiles,LocalSdkCredentialIssuer issuer,
        LocalAccountStore store,NativeDispatcherDirectory directory,NativePowerStore power,string connection,
        Func<HttpContext,Task<IResult>> roles,Func<HttpContext,Task<IResult>> register,Func<HttpContext,Task<IResult>> select)
    {
        var results=new List<object>();var failed=0;
        void Check(string name,bool ok,object? detail=null){results.Add(new{name,ok,detail});if(!ok)failed++;}
        var protocol=services.GetRequiredService<VersionedProtocolAdapter>();
        var suffix=Random.Shared.Next(1000,9999).ToString(System.Globalization.CultureInfo.InvariantCulture);
        var nameA="Alpha"+suffix;var nameB="Beta"+suffix;var password=Guid.NewGuid().ToString("N")+"!Aa7";
        try
        {
            store.Initialize();Check("migration-idempotent",true);
            using(var db=new NpgsqlConnection(connection))
            {
                db.Open();using var cmd=new NpgsqlCommand("SELECT checksum FROM local_schema_migrations WHERE name='local-accounts-v1'",db);
                Check("migration-recorded-outside-schema-revisions",cmd.ExecuteScalar() as string==LocalAccountStore.MigrationChecksum);
                using var revisions=new NpgsqlCommand("SELECT count(*) FROM schema_revisions WHERE revision=2001",db);
                Check("schema-revisions-untouched",(long)revisions.ExecuteScalar()! ==0);
            }
            var regA=store.Register(nameA,password);Check("register-a",regA.Success);
            Check("register-duplicate-case-insensitive",store.Register(nameA.ToUpperInvariant(),password).Code=="name-taken");
            Check("register-invalid-format",store.Register("a b",password).Code=="invalid-name-format");
            Check("register-invalid-length",store.Register("ab",password).Code=="invalid-name-length");
            Check("register-short-password",store.Register("Gamma"+suffix,"123").Code=="invalid-password");
            Check("login-ok",store.Login(nameA,password) is {Success:true} l && l.AccountId==regA.AccountId);
            Check("login-wrong-password",store.Login(nameA,"wrong-pass").Code=="invalid-credentials");
            Check("login-unknown",store.Login("Nobody"+suffix,password).Code=="invalid-credentials");
            Check("login-legacy-without-password",store.Login("XpWireAlpha",password).Code=="no-password");

            // HTTP endpoints (loopback only, throttled).
            var endpoints=new LocalAccountEndpoints(store,issuer);
            var (statusB,bodyB)=await Execute(services,endpoints.Register(Context(services,IPAddress.Loopback),new(nameB,password)));
            Check("http-register-b",statusB==200 && bodyB.TryGetProperty("appToken",out var tokenElement) && tokenElement.GetString()!.Length==64,statusB);
            var uidB=bodyB.GetProperty("appUid").GetString()!;var tokenB=bodyB.GetProperty("appToken").GetString()!;
            Check("http-non-loopback-rejected",(await Execute(services,endpoints.Login(Context(services,IPAddress.Parse("192.168.1.20")),new(nameB,password)))).Status==403);
            var throttle=0;for(var i=0;i<6;i++)throttle=(await Execute(services,endpoints.Login(Context(services,IPAddress.Loopback),new(nameA,"wrong-pass")))).Status;
            Check("http-login-throttled",throttle==429,throttle);
            var (statusA,bodyA)=await Execute(services,endpoints.Login(Context(services,IPAddress.Loopback),new(nameA+"x",password)));
            Check("http-login-unknown-401",statusA==401,statusA);

            // Dynamic issuer: token identity, single active login per account.
            var credA1=issuer.Issue(regA.AccountId.ToString(System.Globalization.CultureInfo.InvariantCulture),0,TimeSpan.FromHours(1));
            Check("issuer-validate-dynamic",issuer.TryValidate(Acc(credA1.AppUid,credA1.Token),out var v1) && ReferenceEquals(v1,credA1) && issuer.IsCurrent(credA1));
            var credA2=issuer.Issue(credA1.AppUid,0,TimeSpan.FromHours(1));
            Check("issuer-new-login-revokes-old",credA1.Revoked.IsCancellationRequested && !issuer.TryValidate(Acc(credA1.AppUid,credA1.Token),out _) && !issuer.IsCurrent(credA1));
            Check("issuer-token-of-other-account-rejected",!issuer.TryValidate(Acc(uidB,credA2.Token),out _));
            var legacy1=profiles.Credential(14443);var legacy2=profiles.Credential(14444);
            Check("legacy-port-profiles-still-valid",issuer.TryValidate(Acc(legacy1.AppUid,legacy1.Token),out _) && issuer.TryValidate(Acc(legacy2.AppUid,legacy2.Token),out _) &&
                legacy1.AppUid=="1" && legacy2.AppUid=="2");
            if(store.Rules.PersistentTokens)
            {
                // Simulated restart: a fresh issuer restores the stored token hash.
                var restarted=new LocalSdkCredentialIssuer(null,null,"1",1);restarted.BindPersistence(new LocalAccountSessionPersistence(store));
                Check("persistent-token-after-restart",restarted.TryValidate(Acc(credA2.AppUid,credA2.Token),out var restored) && restarted.IsCurrent(restored!));
                Check("persistent-revoked-token-rejected",!restarted.TryValidate(Acc(credA1.AppUid,credA1.Token),out _));
            }

            // Role directory and WP4 registration without ROK_NATIVE_PENDING_NAMES.
            var (rolesStatus,rolesBody)=await Execute(services,await roles(SdkContext(services,uidB,tokenB,"")));
            Check("roles-empty-for-new-account",rolesStatus==200 && Players(rolesBody).Length==0,rolesStatus);
            var (regStatus,_)=await Execute(services,await register(SdkContext(services,uidB,tokenB,"&server_id=1&region_id="+profiles.Server.Region)));
            Check("register-role-without-pending-names",regStatus==200,regStatus);
            var (regAgain,_)=await Execute(services,await register(SdkContext(services,uidB,tokenB,"&server_id=1&region_id="+profiles.Server.Region)));
            Check("register-role-idempotent",regAgain==200,regAgain);
            var (_,rolesAfter)=await Execute(services,await roles(SdkContext(services,uidB,tokenB,"")));
            var players=Players(rolesAfter);
            Check("roles-show-default-named-pending-role",players.Length==1 && players[0].GetProperty("PlayerName").GetString()==nameB && players[0].GetProperty("TownCenterLevel").GetInt32()==0,
                players.Length==1?players[0].GetProperty("PlayerName").GetString():players.Length);
            var playerB=players.Length==1?players[0].GetProperty("PlayerId").GetInt64():0;
            var (selStatus,_)=await Execute(services,await select(SdkContext(services,uidB,tokenB,$"&player_id={playerB}&server_id=1&region_id={profiles.Server.Region}")));
            Check("login-role-pending",selStatus==200,selStatus);

            // Gateway authentication for several accounts at once (token, not port).
            var credB=issuer.TryValidate(Acc(uidB,tokenB),out var vb)?vb!:throw new InvalidOperationException("B token invalid");
            var sessionA=new NativeGatewaySession(issuer,directory.Resolve);var sessionB=new NativeGatewaySession(issuer,directory.Resolve);
            var sessionL=new NativeGatewaySession(issuer,directory.Resolve);
            Check("gateway-legacy-account-1",sessionL.Accept(Decode(protocol,LoginFrame(protocol,legacy1.AppUid,legacy1.Token)),protocol.Version) && sessionL.Actor?.PlayerId==1_000_001);
            Check("gateway-new-account-b-awaiting-civilization",sessionB.Accept(Decode(protocol,LoginFrame(protocol,uidB,tokenB)),protocol.Version) &&
                sessionB.Actor?.PlayerId==playerB && sessionB.AwaitingCivilization);
            // feature/fresh-start: the original client logs in at the gateway without /register/role;
            // an account without role now gets its default pending role there (EnsureAccountRole).
            Check("gateway-account-a-without-role-gets-pending-role",sessionA.Accept(Decode(protocol,LoginFrame(protocol,credA2.AppUid,credA2.Token)),protocol.Version) &&
                sessionA.AwaitingCivilization && sessionA.Actor?.AppUid==credA2.AppUid);
            Check("gateway-session-cannot-switch-account",!sessionB.Accept(Decode(protocol,LoginFrame(protocol,legacy1.AppUid,legacy1.Token)),protocol.Version));
            Check("gateway-forged-token-rejected",!new NativeGatewaySession(issuer,directory.Resolve).Accept(Decode(protocol,LoginFrame(protocol,uidB,new string('0',64))),protocol.Version));
            var dispatcherB=directory.Create(credB,sessionB.Actor);
            var loginReply=dispatcherB.Reply(Decode(protocol,LoginFrame(protocol,uidB,tokenB)));
            Check("gateway-login-ack-new-account",loginReply is not null && Frames(protocol,loginReply).FirstOrDefault(f=>f.ApiName=="ApiLoginAck") is { } ack &&
                Convert.ToInt64(ack.Fields!["PlayerId"])==playerB && ack.Fields["Name"] as string==nameB,
                loginReply is null?"null":string.Join(",",Frames(protocol,loginReply).Select(f=>f.ApiName)));

            // WP4 rename / name check on B's character, original ErrorCode values.
            var actorB=(PostgresNativeGameStore)sessionB.Actor!;
            int Code(byte[] bytes,int api)=>Convert.ToInt32(Frames(protocol,bytes).Single(f=>f.ApiName=="ApiCommAck" && Convert.ToInt32(f.Fields!["Api"])==api).Fields!["Code"]);
            Check("check-name-free",Code(NativeRenameWire.Reply(protocol,store,Decode(protocol,protocol.Frame("ApiPlayerCheckNameReq",new Dictionary<string,object?>{["Name"]="Free"+suffix})),actorB,out _),923)==1);
            Check("check-name-taken",Code(NativeRenameWire.Reply(protocol,store,Decode(protocol,protocol.Frame("ApiPlayerCheckNameReq",new Dictionary<string,object?>{["Name"]="xpwirebeta"})),actorB,out _),923)==1013);
            Check("check-name-short",Code(NativeRenameWire.Reply(protocol,store,Decode(protocol,protocol.Frame("ApiPlayerCheckNameReq",new Dictionary<string,object?>{["Name"]="ab"})),actorB,out _),923)==1023);
            Check("check-name-long",Code(NativeRenameWire.Reply(protocol,store,Decode(protocol,protocol.Frame("ApiPlayerCheckNameReq",new Dictionary<string,object?>{["Name"]=new string('x',17)})),actorB,out _),923)==1014);
            Check("check-name-format",Code(NativeRenameWire.Reply(protocol,store,Decode(protocol,protocol.Frame("ApiPlayerCheckNameReq",new Dictionary<string,object?>{["Name"]="a b"})),actorB,out _),923)==1015);
            Check("rename-taken",Code(NativeRenameWire.Reply(protocol,store,Decode(protocol,protocol.Frame("ApiRenameReq",new Dictionary<string,object?>{["Name"]="XpWireAlpha"})),actorB,out var none),901)==1013 && none is null);
            var newName="Renamed"+suffix;
            var renameReply=NativeRenameWire.Reply(protocol,store,Decode(protocol,protocol.Frame("ApiRenameReq",new Dictionary<string,object?>{["Name"]=newName})),actorB,out var broadcast);
            var ntf=Frames(protocol,renameReply).FirstOrDefault(f=>f.ApiName=="ApiRenameNtf");
            Check("rename-ok-with-ntf",Code(renameReply,901)==1 && ntf is not null && Convert.ToInt64(ntf.Fields!["PlayerId"])==playerB && ntf.Fields["Name"] as string==newName && broadcast is not null);
            Check("rename-persisted",actorB.Profile.Name==newName);
            // Account whose name is now a character name gets a generated default.
            var regC=store.Register(newName,password);
            Check("default-name-fallback-generated",regC.Success && store.DefaultCharacterName(regC.AccountId,1)==store.Rules.GeneratedName(regC.AccountId,0),
                regC.Success?store.DefaultCharacterName(regC.AccountId,1):regC.Code);

            // Session registry fan-out to other live sessions only.
            var registry=new NativeSessionRegistry();var got=new List<string>();
            registry.Register(new(1,"1",1_000_001,b=>{got.Add("1");return Task.CompletedTask;}));
            registry.Register(new(2,uidB,playerB,b=>{got.Add("2");return Task.CompletedTask;}));
            registry.Register(new(3,"9",9,b=>throw new IOException("closed")));
            Check("registry-broadcast-excludes-sender-and-survives-failure",await registry.Broadcast(broadcast!,2)==1 && got.SequenceEqual(["1"]));

            // Power baseline for configured legacy characters already exists.
            Check("power-baseline-existing-unchanged",!power.EnsureBaseline(1,1));
        }
        catch(Exception error){Check("unexpected-exception",false,error.GetType().Name+": "+error.Message);}
        await File.WriteAllTextAsync(output,JsonSerializer.Serialize(new{revision=store.Rules.Revision,passed=results.Count-failed,failed,results},new JsonSerializerOptions{WriteIndented=true}));
        return failed==0;
    }

    private static Dictionary<string,object?> Acc(string uid,string token)=>new(){["AppUid"]=uid,["AppId"]=LocalSdkCredentialIssuer.AppId,["AppToken"]=token};
    private static byte[] LoginFrame(VersionedProtocolAdapter protocol,string uid,string token)=>protocol.Frame("ApiLoginReq",new Dictionary<string,object?>
        {["Acc"]=Acc(uid,token),["Udid"]="accounts-component-check",["GameVersion"]=protocol.Version});
    private static VersionedProtocolAdapter.GatewayFrame Decode(VersionedProtocolAdapter protocol,byte[] bytes)=>
        protocol.TryDecodeClientFrame(bytes,out var frame,out _)?frame!:throw new InvalidDataException("Client frame");
    private static List<VersionedProtocolAdapter.GatewayFrame> Frames(VersionedProtocolAdapter protocol,byte[] bytes)
    {
        var list=new List<VersionedProtocolAdapter.GatewayFrame>();var offset=0;
        while(offset<bytes.Length && protocol.TryDecodeFrame(bytes.AsSpan(offset),out var frame,out var consumed)){list.Add(frame!);offset+=consumed;}
        return list;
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
}
