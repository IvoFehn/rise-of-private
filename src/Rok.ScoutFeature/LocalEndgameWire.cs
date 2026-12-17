using System.Collections;
using Rok.Persistence;

// Own rules local-endgame-v1 (docs/local-rules/endgame.md): protocol side of realms (server ids in
// login/role/fog frames), kingdom migration, crystal technology and the minimal KvK. Response shapes
// follow the original 1.1.12.20 descriptor and the client handlers named at each API.
public sealed partial class LocalEndgameWire(VersionedProtocolAdapter protocol,LocalEndgameStore store)
{
    public LocalEndgameStore Store=>store;
    public sealed record Reply(byte[] Bytes,bool ResourcesChanged=false,long ItemEventId=0);
    private static readonly HashSet<int> MigrationApis=[562,7534,591,8415,8413,557,560,910,7995,7100];
    public bool Handles(int api)=>MigrationApis.Contains(api) || SideAck(api) is not null || HandlesKvk(api) || HandlesCrystal(api);

    // Requests of the V2 kingdom list / recruitment market pages (KingdomListMainPageNew, ImmigrationMarketMainPage,
    // VisaHandler, RecruitPlaza*Handler): answered with the empty typed ack, so no client callback times out.
    // Recruitment market, visas and subscriptions are not implemented.
    private static readonly (string Req,string Ack,string[] Lists)[] SideApis=
    [
        ("ApiImmigrateSubscribeReq","ApiImmigrateSubscribeAck",[]),("ApiVisaInfoReq","ApiVisaInfoAck",[]),
        ("ApiKingdomRecruitMarketListReq","ApiKingdomRecruitMarketListAck",["List","FavoriteServerIds"]),
        ("ApiRecruitMarketPlayerListReq","ApiRecruitMarketPlayerListAck",["List","FavoritePlayerIds"]),
        ("ApiRecruitInfoReq","ApiRecruitInfoAck",[]),("ApiKingdomInviteReceivedListReq","ApiKingdomInviteReceivedListAck",["List"]),
        ("ApiKingdomInviteSentListReq","ApiKingdomInviteSentListAck",["List"]),("ApiKingdomRecruitFavoriteListReq","ApiKingdomRecruitFavoriteListAck",["ServerIds"]),
        ("ApiPlayerRecruitFavoriteListReq","ApiPlayerRecruitFavoriteListAck",["PlayerIds"]),
        ("ApiKingdomRecruitMarketDetailReq",null!,[]),("ApiKingdomRecruitFavoriteSetReq",null!,[]),("ApiPlayerRecruitFavoriteSetReq",null!,[]),
        ("ApiRecruitMarketPlayerInfoSetReq",null!,[]),("ApiKingdomInviteReq",null!,[]),("ApiVisaApplyReq",null!,[]),("ApiVisaCancelApplyReq",null!,[]),
        // Strategic view / server-map button (UIObjectStrategicViewHUD proto 41): LostLandHandler.ReqBattleHotData sends 1500 and
        // launches ServerListMainPageNew only in the typed ApiHotBattleAck callback (proto 4/0 ignores a CommAck).
        ("ApiHotBattleReq","ApiHotBattleAck",["List"]),
        // Further strategic-view requests that timed out in the client log (empty: no alliance buildings, villages, bullet ban).
        ("ApiWorldAsBuildingListReq","ApiWorldAsBuildingListAck",["Buildings"]),("ApiKVKTaskVillageInfoReq","ApiKVKTaskVillageInfoAck",["VInfos"]),
        ("ApiBulletInfoReq","ApiBulletInfoAck",[]),
        // Kingdom page (KingdomListMainPageNew 8/0 waits for EVENT_KING_NAME_FETCHED from AccountServerRoleHandler 16/0).
        ("ApiTempleSimpleInfoReq","ApiTempleSimpleInfoAck",[]),
        // SecondPwdHandler: IsEnableSecondPwd = CurStatus ~= Disabled(2); enabled without RelocateSeted shows
        // "verify secondary password" instead of the migrate button (KingdomListMainPageNew proto 22).
        ("ApiSecondPasswordOpReq","ApiSecondPasswordNtf",[])
    ];
    private Dictionary<int,(string Req,string? Ack,string[] Lists)>? _side;
    private (string Req,string? Ack,string[] Lists)? SideAck(int api)
    {
        if(!store.Settings.Migration.Enabled)return null;
        _side??=SideApis.Select(s=>{try{return(Id:protocol.ApiId(s.Req),S:((string,string?,string[]))(s.Req,s.Ack,s.Lists));}catch(KeyNotFoundException){return(Id:-1,S:default);}})
            .Where(x=>x.Id>0).ToDictionary(x=>x.Id,x=>x.S);
        return _side.TryGetValue(api,out var s)?s:null;
    }
    private byte[] Side(VersionedProtocolAdapter.GatewayFrame frame,(string Req,string? Ack,string[] Lists) s)
    {
        if(s.Ack is null)return Ack(frame.ApiId,1);
        var fields=s.Lists.ToDictionary(k=>k,k=>(object?)Array.Empty<object>());
        if(s.Ack=="ApiVisaInfoAck")fields["Code"]=1;
        if(s.Ack=="ApiImmigrateSubscribeAck")
        {
            fields["Code"]=1;fields["Sub"]=false;fields["ServerId"]=(int)L(frame.Fields,"ServerId");fields["ImmiOpenTime"]=0L; // no subscription kept
        }
        if(s.Ack=="ApiTempleSimpleInfoAck")
        {
            // No king, no KvK, no beginner relocations: the page then shows the normal (same-season) immigration.
            fields["PlayerName"]="";fields["LostLandOpen"]=false;fields["IsKVKMatching"]=false;fields["NewBieRelocateLeft"]=0;
            fields["ServerOpenTime"]=store.RoleServer.OpenTime;fields["KvkStatus"]=0;fields["KVKSpeedUpImmiOpen"]=false;fields["FirstEnterConquer"]=false;
        }
        if(s.Ack=="ApiSecondPasswordNtf")
        {
            // Own rule: the local server has no secondary password -> Disabled, session always verified.
            fields["CurStatus"]=2;fields["PasswordSeted"]=false;fields["RelocateSeted"]=false;fields["SessionPass"]=true;
            return protocol.Frame(s.Ack,fields).Concat(Ack(frame.ApiId,1)).ToArray();
        }
        return protocol.Frame(s.Ack,fields);
    }

    // SwitchFunctionNtf 22 (SwitchFunctionMgr proto 0, IsSwitchOnTime: Status <= ServerTimeSec): the client opens the
    // V2 kingdom list (ServerListMainPageNew/KingdomListMainPageNew, ImmigrateHandler protos 21/22). The legacy
    // KingdomListMainPage indexes KingdomListMainPage_MapNumber_<MapName> and only knows the pre-_v2 maps
    // (crash UIObjectKingdomListMainPage.lua:444 in the client test of 2026-10-07).
    // Login push of the disabled secondary password (a 600 Info answered before the live game uses the old dispatcher reply).
    public byte[] SecondPasswordFrame()=>store.Settings.Migration.Enabled
        ?protocol.Frame("ApiSecondPasswordNtf",D(("CurStatus",2),("PasswordSeted",false),("RelocateSeted",false),("SessionPass",true))):[];
    // extra: switches of other own rules (local-hero-travel-v1: formation_dispatch_visit_enable). SwitchFunctionMgr proto 1
    // replaces its whole switch table with every ApiSwitchFunctionNtf, so all switches travel in one notification.
    public byte[] SwitchFrame(IReadOnlyList<string>? extra=null)
    {
        var keys=(store.Settings.Migration.Enabled?store.Settings.Migration.ClientSwitches:[]).Concat(extra??[]).Distinct(StringComparer.Ordinal).ToArray();
        return keys.Length>0?LocalEndgameWire.Switches(protocol,keys):[];
    }
    public static byte[] Switches(VersionedProtocolAdapter protocol,IReadOnlyList<string> keys)=>
        protocol.Frame("ApiSwitchFunctionNtf",D(("List",keys.Select(k=>(object)D(("Funciton",k),("Status",1L))).ToArray())));

    private byte[] Ack(int api,int code)=>protocol.Frame("ApiCommAck",new Dictionary<string,object?>{["Api"]=api,["Code"]=code});
    private static long L(IReadOnlyDictionary<string,object?>? f,string key)=>f?.GetValueOrDefault(key) is {} v and not string and not IEnumerable?Convert.ToInt64(v):0;
    private static string? S(IReadOnlyDictionary<string,object?>? f,string key)=>f?.GetValueOrDefault(key) as string;
    private static Dictionary<string,object?> D(params (string K,object? V)[] fields)=>fields.ToDictionary(x=>x.K,x=>x.V);

    public Reply Handle(VersionedProtocolAdapter.GatewayFrame frame,long account,long character)
    {
        var f=frame.Fields;
        if(HandlesHonorRank(frame))return HonorRank(frame,character); // local-kvk-combat-v1
        if(HandlesKvk(frame.ApiId) && frame.ApiId!=910)return HandleKvk(frame,account,character);
        if(HandlesCrystal(frame.ApiId))return HandleCrystal(frame,account,character);
        if(SideAck(frame.ApiId) is { } side)return new(Side(frame,side));
        var m=store.Settings.Migration;
        switch(frame.ApiId)
        {
            case 562: // ImmigrateHandler proto 17/0: seed/rising-star lists empty; every home kingdom KvK status 0 (stage K1 with Status 3).
                return new(protocol.Frame("ApiImmigrateLimitServerAck",new Dictionary<string,object?>
                {
                    ["Servers"]=Array.Empty<int>(),["RisingStarServers"]=Array.Empty<int>(),
                    [protocol.CompleteRegistry?"ServerKvkStatus":"ServerKVKStatus"]=store.Settings.Servers.Where(s=>!s.LostKingdom)
                        .Select(s=>(object)D(("Id",s.Id),("Status",store.KvkStatusOf(s.Id)))).ToArray()
                }));
            case 7534: return new(protocol.Frame("ApiServerListInMatchingAck",D(("ServerIds",Array.Empty<int>()))));
            case 8413: return new(protocol.Frame("ApiServerS4Ack",D(("ServerIds",Array.Empty<int>()))));
            case 8415: return new(protocol.Frame("ApiVisaPointConfigNtf",D(("Ranges",Array.Empty<object>()),("Infos",Array.Empty<object>()))));
            case 591: // ImmigrateConstNtf.ConstId order; own values: no register-day limits, generous accept counts.
                return new(protocol.Frame("ApiImmigrateConstNtf",D(("Consts",new long[]{0,999,999,0,0,0,0,999,0}))));
            case 7995: return new(Ack(7995,1)); // trade-immigration discount: no event (TradeImmigrationDiscountNtf never sent)
            case 7100: // RelocateActionReq (immigration log, ImmigrateHandler proto 65): records of this server are not kept.
                return new(protocol.Frame("ApiRelocateActionAck",D(("Records",Array.Empty<object>()))));
            case 557:
            {
                var server=(int)L(f,"ServerId");
                // KingdomListMainPageNew reads Power as the kingdom's power limit (player power must not exceed it).
                return new(protocol.Frame("ApiImmigratePowerAck",new Dictionary<string,object?>
                {
                    ["ServerId"]=server,["Power"]=m.MaxPower>0?m.MaxPower:9_999_999_999L,
                    ["OpenTime"]=0L, // GetServerCanImmigrateTime (proto 4): OpenTime <= 0 = no waiting time
                    ["SpecialForEqu"]=false,["CanSetDiffKvkImmiPower"]=false,["CanDiffKvkImmi"]=false,["DiffKvkImmiLeft"]=0,
                    ["SubscribeImmigrateNum"]=0,["RegisterServerOpenTime"]=0L,["AreaPlayers"]=Array.Empty<int>(),
                    ["SameImmiCur"]=0,["SameImmiMax"]=999,["FirstK4ImmiMaxConst"]=999,["NormalK4ImmiMaxConst"]=999,
                    ["CrossLimmitS2"]=0,["CrossLimmitS3"]=0,["VisaPoint"]=0
                }));
            }
            case 560:
            {
                var info=store.Info(account,character);
                // TransferServerRulesPage: ItemCnt passports needed (item 136), CDEndTime/ImmiCDTime in ms.
                return new(protocol.Frame("ApiImmigrateInfoAck",new Dictionary<string,object?>
                {
                    ["Rank"]=0L,["ItemCnt"]=(long)info.Passports,["CDEndTime"]=info.CooldownEndMs,
                    ["ForbiddenHeros"]=Array.Empty<int>(),["ForbiddenEquips"]=Array.Empty<int>(),["VisaNeedPower"]=0L,
                    ["ImmiCDTime"]=info.CooldownEndMs,["ImmiCDTotal"]=(long)m.CooldownSeconds*1000
                }));
            }
            case 910:
            {
                var type=(int)L(f,"Type");
                if(type is 1 or 2)return HandleKvk(frame,account,character); // KRelocateType LostLand / Home
                if(type!=3)return new(Ack(910,8)); // only KRelocateType.Immigrate
                var result=store.Migrate(account,character,(int)L(f,"ServerId"),Guid.NewGuid().ToString("N"));
                // ImmigrateHandler proto 7/0/0: OK -> ClearAllTroopProfile + CallForRestartGame (re-login in the new kingdom).
                return new(Ack(910,result.Code),ItemEventId:result.ItemEventId);
            }
        }
        return new(Ack(frame.ApiId,8));
    }

    // ---- server ids of the current realm in login/role/fog frames ---------------------------
    private static readonly HashSet<string> Patched=["ApiLoginAck","ApiAccGetPlayerListAck","ApiAccCheckPlayerAck","ApiFogInfoNewNtf","ApiPlayerInfoAck",
        "ApiEventListNtf","ApiEventListUpdateNtf","ApiPlayerEventAck","ApiPlayerEventNtf"];
    public byte[] Prepare(byte[] bytes,INativeGameStore? actor)
    {
        if(actor is not PostgresNativeGameStore || bytes.Length==0)return bytes;
        long account,me;try{(account,me)=LocalAllianceWire.Owner(actor);}catch(UnauthorizedAccessException){return bytes;}
        return Prepare(bytes,account,me);
    }
    public byte[] Prepare(byte[] bytes,long account,long me)
    {
        var frames=new List<(VersionedProtocolAdapter.GatewayFrame Frame,int Offset,int Length)>();
        try
        {
            var at=0;
            while(at<bytes.Length)
            {
                if(!protocol.TryDecodeFrame(bytes.AsSpan(at),out var frame,out var consumed) || frame is null || consumed<=0)return bytes;
                frames.Add((frame,at,consumed));at+=consumed;
            }
        }
        catch(Exception error) when(error is InvalidDataException or KeyNotFoundException or FormatException){return bytes;}
        if(!frames.Any(x=>x.Frame.ApiName is { } n && Patched.Contains(n)))return bytes;
        using var output=new MemoryStream();
        foreach(var (frame,offset,length) in frames)
        {
            var original=bytes.AsSpan(offset,length);
            output.Write(frame.ApiName is { } n && Patched.Contains(n)?Patch(frame,original,account,me)??original.ToArray():original.ToArray());
        }
        return output.ToArray();
    }
    private byte[]? Patch(VersionedProtocolAdapter.GatewayFrame frame,ReadOnlySpan<byte> original,long account,long me)
    {
        if(frame.Fields is null || frame.ApiName is null)return null;
        var fields=frame.Fields.ToDictionary(p=>p.Key,p=>p.Value);
        // Only an exactly reproducible reply is rewritten; no unknown field can be lost.
        if(!protocol.Frame(frame.ApiName,fields).AsSpan().SequenceEqual(original))return null;
        var (realm,home)=store.RealmOf(me);
        switch(frame.ApiName)
        {
            case "ApiLoginAck":
                fields["ServerId"]=realm;fields["OriServerId"]=home;
                PatchLoginKvk(fields,me);
                break;
            case "ApiAccCheckPlayerAck":
                if(fields.ContainsKey("RoleServerId"))fields["RoleServerId"]=home;
                break;
            case "ApiAccGetPlayerListAck":
                if(fields.GetValueOrDefault("Players") is IEnumerable players)
                    fields["Players"]=players.Cast<object?>().Select(p=>p is Dictionary<string,object?> d?Player(d):p).ToArray();
                fields["Servers"]=NativeRoleServer.Realms is null?fields.GetValueOrDefault("Servers"):store.DirectoryRecords();
                break;
            case "ApiFogInfoNewNtf":
                fields["ServerId"]=realm;break;
            case "ApiPlayerInfoAck":
                if(fields.GetValueOrDefault("Player") is Dictionary<string,object?> basic && basic.GetValueOrDefault("PlayerId") is long pid && pid>1_000_000)
                {
                    var (r,h)=store.RealmOf(pid-1_000_000);basic["ServerId"]=r;basic["OriServerId"]=h;
                }
                break;
            case "ApiEventListNtf" or "ApiEventListUpdateNtf" or "ApiPlayerEventAck" or "ApiPlayerEventNtf":
                if(home==1 && !(frame.ApiName=="ApiEventListNtf" && (PreviewEvent(home) is not null || HonorEvent(me) is not null)) &&
                   !(frame.ApiName=="ApiPlayerEventAck" && HonorEvent(me) is not null))return null; // unchanged bytes
                PatchEvents(fields,frame.ApiName,me,home);
                break;
        }
        return protocol.Frame(frame.ApiName,fields);
        Dictionary<string,object?> Player(Dictionary<string,object?> d)
        {
            if(d.GetValueOrDefault("PlayerId") is long pid && pid>1_000_000){var (_,h)=store.RealmOf(pid-1_000_000);d["ServerId"]=h;}
            return d;
        }
    }
}
