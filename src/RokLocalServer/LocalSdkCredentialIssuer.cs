using System.Security.Cryptography;
using System.Text;

// Local SDK credentials. Fixed port profiles keep their rotating per-process
// token (legacy). Accounts (local-accounts-v1) get dynamic tokens issued after a
// name+password check; identity is only the token, never the HTTPS port.
public sealed class LocalSdkCredentialIssuer(TimeProvider? timeProvider = null, TimeSpan? lifetime = null,
    string accountUid="1",long playerId=1)
{
    private readonly Dictionary<string,LocalSdkCredentialIssuer> _profiles=new();
    private readonly Dictionary<string,LocalSdkCredentials> _dynamic=new();
    // local-sdk-live-session-v1: generations of this profile that expired naturally (not revoked); a reconnect may still use them.
    private readonly List<LocalSdkCredentials> _retired=new();
    private const int RetiredKept=4;
    private readonly TimeProvider _clock=timeProvider??TimeProvider.System;
    private readonly TimeSpan _lifetime=ValidateLifetime(lifetime??TestLifetime()??TimeSpan.FromHours(24));
    // Test switch ROK_SDK_PROFILE_TOKEN_MINUTES (1..1440, docs/LOCAL_SERVER_RULES.md local-sdk-live-session-v1): shorter default
    // lifetime of new token generations, to let a token expire inside a client test. Absent: 24 h as before.
    private static TimeSpan? TestLifetime()=>Environment.GetEnvironmentVariable("ROK_SDK_PROFILE_TOKEN_MINUTES") is { Length: > 0 } v
        ?(int.TryParse(v,out var m) && m is >= 1 and <= 1440?TimeSpan.FromMinutes(m):throw new InvalidDataException("ROK_SDK_PROFILE_TOKEN_MINUTES must be 1..1440"))
        :null;
    private readonly object _gate=new();
    private LocalSdkCredentials? _current;
    private ILocalSdkSessionPersistence? _persistence;
    private ILocalSdkTokenLedger? _ledger;
    private DateTimeOffset _currentIssuedAt;
    public const int AppId=2104267; // Observed original Windows SDK APPDeviceInfo.AppID.
    public LocalSdkCredentials Current
    {
        get
        {
            lock(_gate)
            {
                var now=_clock.GetUtcNow();
                if(_current is null || now>=_current.ExpiresAt)
                {
                    // local-sdk-live-session-v1: natural expiry only ends new logins; it does not revoke (revocation closes
                    // live game connections, see LiveAfterLogin). The expired generation stays usable for reconnects (TryValidateReconnect).
                    if(_current is not null){_retired.Add(_current);_retired.RemoveAll(c=>c.Revoked.IsCancellationRequested);if(_retired.Count>RetiredKept)_retired.RemoveAt(0);}
                    if(_ledger is not null)
                    {
                        // local-sdk-restart-v1: same token as before a restart while its generation is live.
                        var generation=_ledger.Current(accountUid,playerId,now,_lifetime);
                        _current=new(accountUid,AppId,generation.Token,generation.ExpiresAt,Guid.NewGuid().ToString("N"),playerId);
                        _currentIssuedAt=generation.IssuedAt;
                    }
                    else _current=new(accountUid,AppId,NewToken(),
                        now.Add(_lifetime),Guid.NewGuid().ToString("N"),playerId);
                }
                return _current;
            }
        }
    }
    public bool TryValidate(IReadOnlyDictionary<string,object?>? acc,out LocalSdkCredentials? credential)
    {
        credential=null;
        if(acc?.GetValueOrDefault("AppUid") is not string uid ||
            acc.GetValueOrDefault("AppId") is not int appId || appId!=AppId ||
            acc.GetValueOrDefault("AppToken") is not string token || token.Length!=64) return false;
        return TryValidateLegacy(uid,token,acc,out credential) || TryValidateDynamic(uid,token,out credential);
    }
    private bool TryValidateLegacy(string uid,string token,IReadOnlyDictionary<string,object?> acc,out LocalSdkCredentials? credential)
    {
        credential=null;
        if(uid!=accountUid)
        {
            LocalSdkCredentialIssuer? profile;lock(_gate)_profiles.TryGetValue(uid,out profile);
            return profile is not null && profile.TryValidateLegacy(uid,token,acc,out credential);
        }
        var issued=Current;
        if(!SameToken(token,issued.Token)) return false;
        credential=issued;return true;
    }
    private bool TryValidateDynamic(string uid,string token,out LocalSdkCredentials? credential)
    {
        credential=null;
        lock(_gate)
        {
            if(_dynamic.TryGetValue(uid,out var active) && Live(active) && SameToken(token,active.Token)){credential=active;return true;}
        }
        // Persistent tokens survive a server restart (optional, own rule).
        if(_persistence is null || _persistence.Find(uid,token) is not { } restored || restored.Expires<=_clock.GetUtcNow())return false;
        lock(_gate)
        {
            if(_dynamic.TryGetValue(uid,out var active) && Live(active))
            {
                if(!SameToken(token,active.Token))return false;
                credential=active;return true;
            }
            credential=new(uid,AppId,token,restored.Expires,Guid.NewGuid().ToString("N"),restored.PlayerId);
            _dynamic[uid]=credential;return true;
        }
    }
    public bool IsCurrent(LocalSdkCredentials credential)
    {
        lock(_gate)
        {
            if(_dynamic.TryGetValue(credential.AppUid,out var active) && ReferenceEquals(active,credential))return Live(active);
        }
        if(credential.AppUid==accountUid)return ReferenceEquals(Current,credential);
        LocalSdkCredentialIssuer? profile;lock(_gate)_profiles.TryGetValue(credential.AppUid,out profile);
        return profile is not null && profile.IsCurrent(credential);
    }
    public LocalSdkCredentialIssuer AddProfile(string uid,long role)
    {
        if(string.IsNullOrWhiteSpace(uid) || role<=0 || uid==accountUid)throw new ArgumentException("Invalid additional SDK profile");
        lock(_gate)
        {
            var profile=new LocalSdkCredentialIssuer(_clock,_lifetime,uid,role);
            if(_ledger is not null)profile.BindLedger(_ledger);
            _profiles.Add(uid,profile);return profile;
        }
    }
    // Own rule local-sdk-restart-v1: port-profile tokens come from the persistent ledger
    // (this issuer and all its profiles). Bind before the first token is handed out.
    public void BindLedger(ILocalSdkTokenLedger ledger)
    {
        ArgumentNullException.ThrowIfNull(ledger);
        LocalSdkCredentialIssuer[] profiles;
        lock(_gate)
        {
            if(_ledger is not null)throw new InvalidOperationException("SDK token ledger already bound");
            if(_current is not null)throw new InvalidOperationException("SDK token ledger must be bound before the first token");
            _ledger=ledger;profiles=_profiles.Values.ToArray();
        }
        foreach(var profile in profiles)profile.BindLedger(ledger);
    }
    public void BindPersistence(ILocalSdkSessionPersistence persistence)
    {
        lock(_gate){if(_persistence is not null)throw new InvalidOperationException("SDK session persistence already bound");_persistence=persistence;}
    }
    // One active dynamic login per account: a new login revokes the previous
    // token, which also closes a game connection still using it.
    public LocalSdkCredentials Issue(string uid,long role,TimeSpan lifetime)
    {
        if(string.IsNullOrWhiteSpace(uid) || role<0 || lifetime<=TimeSpan.Zero || lifetime>TimeSpan.FromDays(30))throw new ArgumentException("Invalid dynamic SDK identity");
        var issued=new LocalSdkCredentials(uid,AppId,NewToken(),_clock.GetUtcNow().Add(lifetime),Guid.NewGuid().ToString("N"),role);
        _persistence?.Save(issued);
        LocalSdkCredentials? previous;
        lock(_gate){_dynamic.TryGetValue(uid,out previous);_dynamic[uid]=issued;}
        previous?.Revoke();
        return issued;
    }
    public void Revoke()
    {
        lock(_gate)
        {
            if(_current is not null)_ledger?.Revoke(accountUid,_currentIssuedAt);
            _current?.Revoke();_current=null;
            foreach(var c in _retired)c.Revoke();
            _retired.Clear();
        }
    }
    // local-sdk-live-session-v1 (docs/local-rules/sdk-restart.md): a connection that logged in with this credential stays live
    // after the credential's natural expiry; only revocation (new login of the account, Revoke) ends it.
    public bool LiveAfterLogin(LocalSdkCredentials credential)=>
        !credential.Revoked.IsCancellationRequested && (IsCurrent(credential) || _clock.GetUtcNow()>=credential.ExpiresAt);
    // local-sdk-live-session-v1: ApiLoginReq{ReConnect=true} after a network break may carry the client's cached token of a
    // generation that has expired meanwhile (client test 2026-10-12: "Rejected unauthorized native request API 14", client stuck in
    // NETZWERKUNTERBRECHUNG). Accepted while not revoked, without a time bound (a live game may outlast many lifetimes; client test
    // 2026-10-12 on b298236: a one-lifetime grace rejected the reconnect again). Fixed profiles keep the last RetiredKept expired
    // generations in memory. Fixed profiles continue with the
    // current generation; dynamic accounts keep their (expired) credential. New logins never take this path.
    public bool TryValidateReconnect(IReadOnlyDictionary<string,object?>? acc,out LocalSdkCredentials? credential)
    {
        if(TryValidate(acc,out credential))return true;
        credential=null;
        if(acc?.GetValueOrDefault("AppUid") is not string uid || acc.GetValueOrDefault("AppId") is not int appId || appId!=AppId ||
            acc.GetValueOrDefault("AppToken") is not string token || token.Length!=64)return false;
        if(uid==accountUid)
        {
            bool retired;
            lock(_gate)retired=_retired.Any(c=>!c.Revoked.IsCancellationRequested && SameToken(token,c.Token));
            if(!retired)return false;
            credential=Current;return true;
        }
        lock(_gate)
        {
            if(_dynamic.TryGetValue(uid,out var active) && !active.Revoked.IsCancellationRequested &&
                SameToken(token,active.Token)){credential=active;return true;}
        }
        LocalSdkCredentialIssuer? profile;lock(_gate)_profiles.TryGetValue(uid,out profile);
        return profile is not null && profile.TryValidateReconnect(acc,out credential);
    }
    private bool Live(LocalSdkCredentials credential)=>!credential.Revoked.IsCancellationRequested && _clock.GetUtcNow()<credential.ExpiresAt;
    private static string NewToken()=>Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
    private static bool SameToken(string a,string b)=>CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a),Encoding.UTF8.GetBytes(b));
    private static TimeSpan ValidateLifetime(TimeSpan value)=>value>TimeSpan.Zero && value<=TimeSpan.FromHours(24)
        ?value:throw new ArgumentOutOfRangeException(nameof(value));
}

public interface ILocalSdkSessionPersistence
{
    void Save(LocalSdkCredentials credential);
    (DateTimeOffset Expires,long PlayerId)? Find(string uid,string token);
}

public sealed record LocalSdkCredentials(string AppUid,int AppId,string Token,DateTimeOffset ExpiresAt,string RunId,long PlayerId=1)
{
    private readonly CancellationTokenSource _revocation=new();
    public CancellationToken Revoked=>_revocation.Token;
    internal void Revoke()=>_revocation.Cancel();
    public override string ToString()=>$"LocalSdkCredentials(AppUid={AppUid}, AppId={AppId}, ExpiresAt={ExpiresAt:O})";
}
