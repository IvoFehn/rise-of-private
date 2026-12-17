using System.Security.Cryptography;
using System.Text.Json;
using Npgsql;

// local-sdk-restart-v1 across two real processes on an owned test clone
// (scripts/Test-SdkRestart.ps1): phase "issue" hands out port-profile tokens and exits,
// phase "verify" (new process, same database) must accept the live token for login and
// reconnect, and reject forged, foreign, expired, revoked and re-targeted tokens.
// Uses dedicated profile ids (9100xx); never prints tokens. The state file is deleted.
public static class LocalSdkRestartComponentChecks
{
    private const string Uid="910001",ExpiredUid="910002",RevokedUid="910003",LateUid="910004";
    private const long Player=9_100_001;
    private sealed class FixedClock(DateTimeOffset now):TimeProvider{public override DateTimeOffset GetUtcNow()=>now;}
    private sealed record State(int Pid,string Token,string ExpiresAt,string ExpiredToken,string RevokedToken,string LateToken);

    public static void Run(string phase,string statePath)
    {
        var connection=Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION")??throw new InvalidDataException("Explicit clone connection required");
        var db=new NpgsqlConnectionStringBuilder(connection).Database??"";
        if(!System.Text.RegularExpressions.Regex.IsMatch(db,"^rok_dgwt_[a-f0-9]{32}$"))throw new InvalidDataException("Owned rok_dgwt_* test clone required");
        statePath=Path.GetFullPath(statePath);
        if(phase=="issue"){Issue(connection,statePath);return;}
        if(phase=="verify"){Verify(connection,statePath);return;}
        throw new ArgumentException("phase must be issue or verify");
    }

    private static void Issue(string connection,string statePath)
    {
        if(File.Exists(statePath))throw new InvalidOperationException("State file already exists");
        using var ledger=new LocalSdkTokenLedger(connection);
        var issuer=new LocalSdkCredentialIssuer(null,null,Uid,Player);
        issuer.BindLedger(ledger);
        // A profile added after binding inherits the ledger (AddProfile path).
        var late=issuer.AddProfile(LateUid,Player);
        // Generation issued 25 h ago with 24 h lifetime: expired before the restart.
        var old=new LocalSdkCredentialIssuer(new FixedClock(DateTimeOffset.UtcNow.AddHours(-25)),TimeSpan.FromHours(24),ExpiredUid,Player);
        old.BindLedger(ledger);
        var revoked=new LocalSdkCredentialIssuer(null,null,RevokedUid,Player);
        revoked.BindLedger(ledger);
        var revokedToken=revoked.Current.Token;revoked.Revoke();
        var current=issuer.Current;
        var ok=current.Token.Length==64 && issuer.TryValidate(Acc(Uid,current.Token),out var same) && issuer.IsCurrent(same!) &&
               !revoked.TryValidate(Acc(RevokedUid,revokedToken),out _);
        Console.WriteLine((ok?"PASS":"FAIL")+" issue: process "+Environment.ProcessId+" issued profile token (not printed)");
        Directory.CreateDirectory(Path.GetDirectoryName(statePath)!);
        File.WriteAllText(statePath,JsonSerializer.Serialize(new State(Environment.ProcessId,current.Token,current.ExpiresAt.ToString("O"),
            old.Current.Token,revokedToken,late.Current.Token)));
        if(!ok)Environment.Exit(1);
    }

    private static void Verify(string connection,string statePath)
    {
        var state=JsonSerializer.Deserialize<State>(File.ReadAllText(statePath))??throw new InvalidDataException("State missing");
        File.Delete(statePath);
        var failures=0;
        void Check(string name,bool passed){Console.WriteLine((passed?"PASS ":"FAIL ")+name);if(!passed)failures++;}
        Check("new process (issuer process ended)",state.Pid!=Environment.ProcessId);
        using var ledger=new LocalSdkTokenLedger(connection);
        var issuer=new LocalSdkCredentialIssuer(null,null,Uid,Player);
        var expiredProfile=issuer.AddProfile(ExpiredUid,Player);
        issuer.BindLedger(ledger);
        issuer.AddProfile(RevokedUid,Player);issuer.AddProfile(LateUid,Player);

        Check("token from previous process accepted",issuer.TryValidate(Acc(Uid,state.Token),out var restored) && issuer.IsCurrent(restored!));
        Check("same token and expiry continue (no rotation, no extension)",issuer.Current.Token==state.Token &&
            issuer.Current.ExpiresAt==DateTimeOffset.Parse(state.ExpiresAt,System.Globalization.CultureInfo.InvariantCulture));
        Check("profile added after binding: token accepted after restart",issuer.TryValidate(Acc(LateUid,state.LateToken),out _));
        var reconnect=new NativeGatewaySession(issuer);
        Check("gateway ApiLoginReq ReConnect=true accepted",reconnect.Accept(Login(Uid,state.Token,true),"1.1.12.20") && reconnect.Credential?.AppUid==Uid);
        Check("gateway first login accepted",new NativeGatewaySession(issuer).Accept(Login(Uid,state.Token,false),"1.1.12.20"));
        var forged=Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        Check("forged token rejected",!issuer.TryValidate(Acc(Uid,forged),out _) && !new NativeGatewaySession(issuer).Accept(Login(Uid,forged,true),"1.1.12.20"));
        // A different server (other secret) derives another token for the same generation.
        var foreign=Convert.ToHexString(HMACSHA256.HashData(RandomNumberGenerator.GetBytes(32),
            System.Text.Encoding.UTF8.GetBytes(LocalSdkTokenLedger.Revision+"|"+Uid+"|"+Player+"|0"))).ToLowerInvariant();
        Check("token of a foreign server secret rejected",!issuer.TryValidate(Acc(Uid,foreign),out _));
        Check("token of another profile rejected",!issuer.TryValidate(Acc(ExpiredUid,state.Token),out _));
        Check("expired token rejected after restart",!issuer.TryValidate(Acc(ExpiredUid,state.ExpiredToken),out _) &&
            expiredProfile.Current.Token!=state.ExpiredToken);
        Check("revoked token rejected after restart",!issuer.TryValidate(Acc(RevokedUid,state.RevokedToken),out _));
        Check("wrong AppId rejected",!issuer.TryValidate(new Dictionary<string,object?>{["AppUid"]=Uid,["AppId"]=1,["AppToken"]=state.Token},out _));
        // Revocation is durable: a third process generation never accepts the revoked token.
        issuer.Revoke();
        var third=new LocalSdkCredentialIssuer(null,null,Uid,Player);third.BindLedger(ledger);
        Check("revoked live token rejected by next process",!third.TryValidate(Acc(Uid,state.Token),out _) && third.Current.Token!=state.Token);
        // Same AppUid but another role (profile reconfigured): old token is not retargeted.
        var other=new LocalSdkCredentialIssuer(null,null,LateUid,Player+1);other.BindLedger(ledger);
        Check("token is bound to its role",!other.TryValidate(Acc(LateUid,state.LateToken),out _));
        WireChecks(Check);
        LiveSessionChecks(Check);
        Console.WriteLine(failures==0?"SDK restart checks passed":"SDK restart checks failed: "+failures);
        if(failures!=0)Environment.Exit(1);
    }

    // local-sdk-live-session-v1: natural expiry ends new logins only; a game connection logged in before keeps running until
    // revocation (client test 2026-10-12: both Ceroli players were cut 20 min after login when a reused generation expired).
    private sealed class StepClock(DateTimeOffset start):TimeProvider{public DateTimeOffset Now=start;public override DateTimeOffset GetUtcNow()=>Now;}
    private static void LiveSessionChecks(Action<string,bool> check)
    {
        var clock=new StepClock(DateTimeOffset.UtcNow);
        var issuer=new LocalSdkCredentialIssuer(clock,TimeSpan.FromMinutes(20),"910005",Player);
        var first=issuer.Current;
        var session=new NativeGatewaySession(issuer);
        check("live session: login with the current token",session.Accept(Login("910005",first.Token,false),"1.1.12.20"));
        session.CommitLogin();
        check("live session: playing before expiry",session.HasLiveGame);
        clock.Now=first.ExpiresAt.AddSeconds(1);
        var next=issuer.Current;
        check("live session: expiry rotates the login token",next.Token!=first.Token && !issuer.TryValidate(Acc("910005",first.Token),out _));
        check("live session: expiry does not revoke the old credential",!first.Revoked.IsCancellationRequested);
        check("live session: logged-in game survives expiry",session.HasLiveGame && session.HasLiveSession);
        check("live session: a new connection with the expired token is refused",!new NativeGatewaySession(issuer).Accept(Login("910005",first.Token,false),"1.1.12.20"));
        var fresh=new NativeGatewaySession(issuer);
        check("live session: new token logs in",fresh.Accept(Login("910005",next.Token,false),"1.1.12.20"));
        fresh.CommitLogin();
        issuer.Revoke();
        check("live session: revocation ends the live game",!fresh.HasLiveGame && fresh.Credential!.Revoked.IsCancellationRequested);
        // Dynamic accounts: a second login of the same account revokes the first connection, even after expiry.
        var dyn=issuer.Issue("910006",Player,TimeSpan.FromMinutes(20));
        var dynSession=new NativeGatewaySession(issuer);
        check("live session: dynamic login",dynSession.Accept(Login("910006",dyn.Token,false),"1.1.12.20"));
        dynSession.CommitLogin();
        clock.Now=dyn.ExpiresAt.AddSeconds(1);
        check("live session: dynamic game survives expiry",dynSession.HasLiveGame);
        issuer.Issue("910006",Player,TimeSpan.FromMinutes(20));
        check("live session: new login of the account ends the old game",!dynSession.HasLiveGame);
        // Reconnect after a network break with the cached, meanwhile expired token (client test 2026-10-12: API 14 rejected).
        var clock2=new StepClock(DateTimeOffset.UtcNow);
        var issuer2=new LocalSdkCredentialIssuer(clock2,TimeSpan.FromMinutes(20),"910007",Player);
        var cached=issuer2.Current;
        var s1=new NativeGatewaySession(issuer2);
        check("reconnect: first login",s1.Accept(Login("910007",cached.Token,false),"1.1.12.20"));s1.CommitLogin();
        clock2.Now=cached.ExpiresAt.AddMinutes(1);
        var s2=new NativeGatewaySession(issuer2);
        check("reconnect: expired cached token accepted for ReConnect=true",s2.Accept(Login("910007",cached.Token,true),"1.1.12.20"));
        s2.CommitLogin();
        check("reconnect: resumed connection is a live game",s2.HasLiveGame);
        check("reconnect: expired token still refused for a new login",!new NativeGatewaySession(issuer2).Accept(Login("910007",cached.Token,false),"1.1.12.20"));
        check("reconnect: forged token refused",!new NativeGatewaySession(issuer2).Accept(Login("910007",new string('a',64),true),"1.1.12.20"));
        clock2.Now=cached.ExpiresAt.AddMinutes(21);issuer2.Current.ToString();
        check("reconnect: still accepted more than one lifetime after expiry",new NativeGatewaySession(issuer2).Accept(Login("910007",cached.Token,true),"1.1.12.20"));
        for(var k=0;k<5;k++){clock2.Now=issuer2.Current.ExpiresAt.AddSeconds(1);issuer2.Current.ToString();}
        check("reconnect: refused once more than 4 newer generations expired",!new NativeGatewaySession(issuer2).Accept(Login("910007",cached.Token,true),"1.1.12.20"));
        clock2.Now=cached.ExpiresAt.AddMinutes(1);
        issuer2.Revoke();
        check("reconnect: refused after revocation",!new NativeGatewaySession(issuer2).Accept(Login("910007",cached.Token,true),"1.1.12.20"));
    }

    // API 23 answer and repeat-login kick on the original 1.1.12.20 descriptor.
    private static void WireChecks(Action<string,bool> check)
    {
        var protocol=new VersionedProtocolAdapter(Environment.GetEnvironmentVariable("ROK_PROTOCOL_SCHEMA_PATH")??throw new InvalidDataException("ROK_PROTOCOL_SCHEMA_PATH required"));
        List<VersionedProtocolAdapter.GatewayFrame> Frames(byte[] bytes)
        {
            var list=new List<VersionedProtocolAdapter.GatewayFrame>();var offset=0;
            while(offset<bytes.Length && protocol.TryDecodeFrame(bytes.AsSpan(offset),out var frame,out var consumed)){list.Add(frame!);offset+=consumed;}
            return list;
        }
        var dispatcher=new LocalGatewayDispatcher(protocol,new FreshStartNoActorStore(),new NativeWorldClock());
        var resocket=dispatcher.Reply(new(protocol.ApiId("ApiReSocketLoginReq"),"ApiReSocketLoginReq",new Dictionary<string,object?>()));
        var ack=resocket is null?[]:Frames(resocket);
        check("API 23 ApiReSocketLoginReq answered with CommAck(23,OK) only",ack.Count==1 && ack[0].ApiName=="ApiCommAck" &&
            Convert.ToInt32(ack[0].Fields!["Api"])==23 && Convert.ToInt32(ack[0].Fields!["Code"])==1);

        var registry=new NativeSessionRegistry();
        var sent=new List<(long Connection,byte[] Bytes)>();var closed=new List<long>();
        NativeSessionRegistry.Entry Entry(long connection,long player,bool failing=false)=>new(connection,"1",player,
            b=>{if(failing)throw new IOException("half-open");sent.Add((connection,b));return Task.CompletedTask;},()=>closed.Add(connection));
        registry.Register(Entry(1,Player));registry.Register(Entry(2,Player,failing:true));registry.Register(Entry(3,Player+1));
        var ntf=protocol.Frame("ApiKickNtf",new Dictionary<string,object?>{["PlayerId"]=Player,["SessionId"]=0,["Reason"]=NativeSessionRegistry.RepeatLogin});
        var kicked=registry.KickCharacter(Player,4,ntf).GetAwaiter().GetResult();
        registry.Register(Entry(4,Player));
        var kick=Frames(sent.FirstOrDefault(s=>s.Connection==1).Bytes??[]);
        check("new login ends older sessions of the same character (also a failing half-open one)",kicked==2 && closed.Order().SequenceEqual([1L,2L]));
        check("kicked session receives ApiKickNtf RepeatLogin",kick.Count==1 && kick[0].ApiName=="ApiKickNtf" &&
            Convert.ToInt64(kick[0].Fields!["PlayerId"])==Player && Convert.ToInt32(kick[0].Fields!["Reason"])==2);
        check("other characters and the new session stay registered",registry.Count==2 && registry.Snapshot().Select(e=>e.ConnectionId).Order().SequenceEqual([3L,4L]) &&
            !sent.Any(s=>s.Connection==3));
    }

    private static Dictionary<string,object?> Acc(string uid,string token)=>new(){["AppUid"]=uid,["AppId"]=LocalSdkCredentialIssuer.AppId,["AppToken"]=token};
    private static VersionedProtocolAdapter.GatewayFrame Login(string uid,string token,bool reconnect)=>new(14,"ApiLoginReq",
        new Dictionary<string,object?>{["Acc"]=Acc(uid,token),["Udid"]="sdk-restart-check",["GameVersion"]="1.1.12.20",["ReConnect"]=reconnect});
}
