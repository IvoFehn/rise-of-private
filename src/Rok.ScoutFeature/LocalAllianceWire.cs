using System.Collections;
using System.Text.Json;

// Own rule local-alliance-v1: protocol side of alliances, help and game-socket
// chat. Request/response shapes follow the original 1.1.12.20 descriptor and the
// original client AllianceHandler callbacks; see docs/local-rules/alliance.md.
public sealed partial class LocalAllianceWire(VersionedProtocolAdapter protocol,LocalAllianceStore store)
{
    private static readonly HashSet<string> Apis=new(StringComparer.Ordinal)
    {
        "ApiAsCreateReq","ApiAsCheckNameReq","ApiAsCheckAbbrReq","ApiAsDetailInfoReq","ApiAsGetAllianceListReq","ApiAsSearchByPrefixReq",
        "ApiAsSearchByAbbrReq","ApiAsBatchGetAllianceReq","ApiAsSimpleInfoReq","ApiAsMemberListReq","ApiAsApplyJoinReq","ApiAsJoinOneStepReq",
        "ApiAsCancelApplyJoinReq","ApiAsApproveReq","ApiAsInviteReq","ApiAsCancelInviteReq","ApiAsRefuseInviteReq","ApiAsPlayerInviteListReq",
        "ApiAsQuitReq","ApiAsKickReq","ApiAsDisbandReq","ApiAsChangeGradeReq","ApiAsChangeTitleReq","ApiAsLeaderTransferReq",
        "ApiAsChangeNameReq","ApiAsChangeAbbrReq","ApiAsChangeLogoReq","ApiAsChangeLangReq","ApiAsChangeDescReq","ApiAsOpenReq",
        "ApiAsChangeColorReq","ApiAsChangeWelcomeReq","ApiAsChangeApplyLimitReq","ApiAsRecommendInviteReq","ApiSearchPlayerReq",
        "ApiAsHelpRequestReq","ApiAsHelpListReq","ApiAsHelpDoReq","ApiAsHelpCountReq","ApiChatReq","ApiChatRoomReq",
        // Panels the original main page requests; answered with the empty state (features not implemented).
        "ApiAsShopInfoReq","ApiAsTechniqueInfoReq","ApiAsGiftReq","ApiAsWarehouseReq","ApiAsGetFastListReq","ApiAsActionRecordReq"
    };
    public bool Handles(string? api)=>api is not null && (Apis.Contains(api) &&
        (api is not ("ApiChatReq" or "ApiChatRoomReq") || store.Rules.Settings.ChatEnabled) || HandlesExt(api) || HandlesTerritory(api) || HandlesSocial(api));

    public static (long Account,long Character) Owner(INativeGameStore? actor)
    {
        if(actor is not PostgresNativeGameStore pg || !long.TryParse(pg.AppUid,out var account) || account<=0 || pg.PlayerId<=LocalAllianceStore.PlayerIdBase)
            throw new UnauthorizedAccessException("Authenticated alliance actor required");
        return (account,checked(pg.PlayerId-LocalAllianceStore.PlayerIdBase));
    }
    private static long Character(long playerId)=>playerId>LocalAllianceStore.PlayerIdBase?playerId-LocalAllianceStore.PlayerIdBase:0;
    private static long Wire(long character)=>LocalAllianceStore.PlayerIdBase+character;
    private byte[] Ack(VersionedProtocolAdapter.GatewayFrame request,int code)=>protocol.Frame("ApiCommAck",new Dictionary<string,object?>{["Api"]=request.ApiId,["Code"]=code});
    private static long L(IReadOnlyDictionary<string,object?>? f,string key)=>f?.GetValueOrDefault(key) is {} v and not string and not IEnumerable?Convert.ToInt64(v):0;
    private static string? S(IReadOnlyDictionary<string,object?>? f,string key)=>f?.GetValueOrDefault(key) as string;
    private static bool B(IReadOnlyDictionary<string,object?>? f,string key)=>f?.GetValueOrDefault(key) is true;
    private static IEnumerable<object?> List(IReadOnlyDictionary<string,object?>? f,string key)=>f?.GetValueOrDefault(key) is IEnumerable e and not string?e.Cast<object?>():[];

    // ---- shapes ----
    public Dictionary<string,object?> Basic(LocalAlliancePlayer p)=>new()
    {
        ["PlayerId"]=Wire(p.Character),["Name"]=p.Name,["Avatar"]=LocalAvatar.Of(p.Character,"1"),["ServerId"]=p.Kingdom,["Power"]=p.Power, // local-avatars-v1
        ["TownCenterLevel"]=p.HallLevel,["Civilization"]=p.Civilization,["AllianceName"]=p.AllianceName,["AllianceAbbr"]=p.AllianceAbbr,
        // local-ark-v1: the client reads player.oriServerId (absent = 0) in AllianceHandler.CheckResocialCanJoinAsEvent and
        // marks members of another origin kingdom as not selectable for Ark of Osiris (GVGMemberManage can_select).
        ["OriServerId"]=p.Kingdom
    };
    private Dictionary<string,object?> BasicOf(long character)=>store.Player(character) is {} p?Basic(p):new()
        {["PlayerId"]=Wire(character),["Name"]="",["Avatar"]="1",["ServerId"]=1,["Power"]=0L,["OriServerId"]=1};
    public Dictionary<string,object?> Brief(LocalAllianceView a,long viewer)
    {
        var members=store.Members(a.Id);
        // local-alliance-territory-v1: explicit test fixture boost (virtual members/power, 0 without seed) and territory cells.
        var boost=store.Rules.Territory is null?(Members:0,Power:0L):store.Boost(a.Id);
        return new()
        {
            ["Id"]=a.Id,["Name"]=a.Name,["Abbr"]=a.Abbr,["Logo"]=a.Logo,["Lang"]=a.Lang,["Owner"]=BasicOf(a.Owner),["Server"]=a.Kingdom,
            ["Open"]=a.Open,["Desc"]=a.Desc,["MemberCnt"]=members.Length+boost.Members,["MemberCntMax"]=store.MemberCap(a.Id).Total,
            ["applied"]=viewer!=0 && store.HasApplied(a.Id,viewer),["Power"]=members.Sum(m=>store.Player(m.Character)?.Power??0)+boost.Power,
            ["TerritoryCnt"]=(long)store.TerritoryCells(a.Id),["Color"]=a.Color,["GiftLevel"]=1,["PowerLimit"]=a.PowerLimit,["HomeMemCnt"]=members.Length
        };
    }
    // fix/garrison-3: AsMemberInfo.Pos (optional) = the member's city on the shared map. UIObjectAllUIMarket 0 sends the member
    // positions as Src/Dst of the trading post path (CarriageHandler 4); without it the travel time showed 00:00:00.
    public Func<long,(double X,double Y)?>? CastlePosition {get;init;}
    public Dictionary<string,object?> Member(LocalAllianceMember m)
    {
        var member=new Dictionary<string,object?>
        {
            ["Player"]=BasicOf(m.Character),["Grade"]=m.Grade,["Title"]=m.Title,["JoinTime"]=m.Joined,["HelpCnt"]=(long)store.HelpsGivenTotal(m.Character),
            ["Online"]=LocalAllianceOnline.IsOnline(m.Character),["Status"]=0
        };
        if(CastlePosition?.Invoke(m.Character) is { } p)member["Pos"]=new Dictionary<string,object?>{["X"]=(float)p.X,["Y"]=(float)p.Y};
        if(store.Rules.Social is not null)SocialMember(member,m,store.Notes(m.Alliance)); // local-alliance-v3: member note
        return member;
    }
    public Dictionary<string,object?> Info(LocalAllianceView a,long viewer)
    {
        var info=Brief(a,viewer);info.Remove("applied");info.Remove("GiftLevel");
        var me=store.Member(viewer);var mine=me?.Alliance==a.Id;
        var masks=mine?store.PrivilegeMasks(a.Id):null;
        info["ApplyJoin"]=mine && store.Rules.Allowed(LocalAllianceRules.Approve,me!.Grade,me.Title,masks)
            ?store.Applications(a.Id).Select(x=>(object)new Dictionary<string,object?>{["Player"]=BasicOf(x.Character),["ApplyTime"]=x.Applied}).ToArray():Array.Empty<object>();
        info["Invite"]=mine && store.Rules.Allowed(LocalAllianceRules.Invite,me!.Grade,me.Title,masks)
            ?store.InvitesOf(a.Id).Select(x=>(object)new Dictionary<string,object?>{["Player"]=BasicOf(x.Character),["InviteTime"]=x.Invited}).ToArray():Array.Empty<object>();
        info["WelcomeBody"]=a.Welcome;info["CgCredits"]=0;info["DisbandBlankTS"]=0L;info["CanDBA"]=false;info["KillScore"]=0L;info["Kill"]=0L;
        info["PrivilegesInfo"]=Privileges(a.Id);SocialInfo(info,a.Id); // local-alliance-v3: custom officer rights, honor selection
        info["R4Num"]=LocalAllianceRules.R4Limit; // AllianceHandler.GetR4Num: maximum number of R4 (client default 8), not the countinfo["AsArmoryOpen"]=false;info["AsSkinOpen"]=false;
        return info;
    }
    private Dictionary<string,object?> Profile(LocalAllianceView a)=>new()
    {
        ["AllianceId"]=a.Id,["Name"]=a.Name,["Abbr"]=a.Abbr,["Logo"]=a.Logo,["Desc"]=a.Desc,["Lang"]=a.Lang,["Open"]=a.Open,
        ["Color"]=a.Color,["PowerLimit"]=a.PowerLimit,["MemberCntMax"]=store.MemberCap(a.Id).Total // local-alliance-member-cap-v1
    };
    private Dictionary<string,object?> MapAlliance(LocalAllianceView a)=>new(){["Id"]=a.Id,["Name"]=a.Name,["Abbr"]=a.Abbr,["Logo"]=a.Logo};
    private Dictionary<string,object?> HelpItem(LocalHelpRequest r)
    {
        var owner=store.Player(r.Character);var alliance=store.Alliance(r.Alliance);
        var item=new Dictionary<string,object?>
        {
            ["Type"]=r.Type,["Id"]=r.Target,["Key"]=r.Key,["Count"]=r.Count,["Base"]=r.Max,["Player"]=owner is null?BasicOf(r.Character):Basic(owner),
            ["Level"]=r.Level,["SubType"]=r.SubType,["HelpAdd"]=(long)store.Rules.Settings.HelpMinimumSeconds
        };
        if(alliance is not null)item["Alliance"]=MapAlliance(alliance);
        return item;
    }
    private byte[] HelpCan(long character)
    {
        var member=store.Member(character);if(member is null)return [];
        var count=store.Helpable(character).Length;
        return protocol.Frame("ApiAsHelpCanNtf",new Dictionary<string,object?>{["Can"]=count>0,["Cnt"]=count,["Sp"]=false,["Id"]=member.Alliance});
    }
    private byte[] HelpMine(long character)=>protocol.Frame("ApiAsHelpListNtf",new Dictionary<string,object?>
        {["List"]=store.OwnRequests(character).Select(r=>(object)HelpItem(r)).ToArray()});
    private byte[] HelpProgress(long character)=>protocol.Frame("ApiAsHelpProgressNtf",new Dictionary<string,object?>
        {["Items"]=store.OwnRequests(character).Select(r=>(object)new Dictionary<string,object?>{["Key"]=r.Key,["HelpCnt"]=r.Count,["HelpMax"]=r.Max}).ToArray()});
    private Dictionary<string,object?> HelpList(long character)
    {
        var list=store.Helpable(character);
        return new(){["List"]=list.Select(r=>(object)HelpItem(r)).ToArray(),["HelpCnt"]=store.HelpsToday(character),["MaxHelpCnt"]=store.Rules.DailyHelpLimit};
    }
    private byte[] Invites(long character)=>protocol.Frame("ApiAsPlayerInviteListNtf",new Dictionary<string,object?>{["List"]=InviteData(character)});
    private object[] InviteData(long character)=>store.InvitesFor(character).Select(i=>store.Alliance(i.Alliance) is {} a
        ?(object)new Dictionary<string,object?>{["Info"]=Brief(a,character),["InviteTime"]=i.Invited}:null).OfType<object>().ToArray();
    public byte[] ChatGroups(long character)
    {
        var player=store.Player(character);if(player is null)return [];
        var groups=new List<object>{new Dictionary<string,object?>{["Id"]=(long)player.Kingdom,["Name"]="Kingdom "+player.Kingdom,["Type"]=2}};
        if(player.Alliance!=0)groups.Add(new Dictionary<string,object?>{["Id"]=player.Alliance,["Name"]=player.AllianceAbbr,["Tag"]=player.Alliance,["Type"]=1});
        return protocol.Frame("ApiChatGroupsNtf",new Dictionary<string,object?>{["Groups"]=groups.ToArray()});
    }
    private static Dictionary<string,object?> Chat(LocalChatMessage m)=>new()
    {["PlayerId"]=Wire(m.Character),["Name"]=m.Name,["Content"]=m.Content,["Dates"]=m.Created,["AllianceId"]=m.Alliance,["AllianceAbbr"]=m.Abbr};
    private byte[] Wallet(long character)=>protocol.Frame("ApiResourceNtf",store.Wallet(character));

    // ---- requests ----
    public byte[] Reply(VersionedProtocolAdapter.GatewayFrame request,INativeGameStore? actor)
    {
        (long Account,long Character) owner;
        try{owner=Owner(actor);}catch(UnauthorizedAccessException){return Ack(request,LocalAllianceCodes.ApiForbid);}
        try{return Reply(request,owner,actor);}
        catch(Exception error) when(error is InvalidDataException or InvalidCastException or OverflowException or FormatException or UnauthorizedAccessException or Npgsql.PostgresException)
        {return Ack(request,LocalAllianceCodes.ApiForbid);}
    }

    public byte[] Reply(VersionedProtocolAdapter.GatewayFrame request,(long Account,long Character) owner,INativeGameStore? actor)
    {
        var f=request.Fields;var (account,me)=owner;
        byte[] Result(LocalAllianceResult r)=>r.GemsChanged?Wallet(me).Concat(Ack(request,r.Code)).ToArray():Ack(request,r.Code);
        switch(request.ApiName)
        {
            case "ApiAsCreateReq":
            {
                var r=store.Create(account,me,S(f,"Name"),S(f,"Abbr"),S(f,"Logo"),(int)L(f,"Lang"),S(f,"Desc"),B(f,"Open"),(int)L(f,"Color"),L(f,"PowerLimit"));
                if(r.Code!=LocalAllianceCodes.Ok)return Ack(request,r.Code);
                var created=protocol.Frame("ApiAsCreateAck",new Dictionary<string,object?>{["AllianceId"]=r.AllianceId});
                return r.GemsChanged?Wallet(me).Concat(created).ToArray():created;
            }
            case "ApiAsCheckNameReq":return Ack(request,store.CheckName(S(f,"Name")));
            case "ApiAsCheckAbbrReq":return Ack(request,store.CheckAbbr(S(f,"Name")));
            case "ApiAsDetailInfoReq":
            {
                var id=L(f,"AllianceId");if(id==0)id=store.AllianceOf(me);
                var a=id==0?null:store.Alliance(id);
                return a is null?Ack(request,id==0?LocalAllianceCodes.NoAlliance:LocalAllianceCodes.NotFound):protocol.Frame("ApiAsDetailInfoAck",Info(a,me));
            }
            case "ApiAsGetAllianceListReq":
                return protocol.Frame("ApiAsGetAllianceListAck",new Dictionary<string,object?>{["List"]=store.Alliances(Kingdom(me)).Select(a=>(object)Brief(a,me)).ToArray()});
            case "ApiAsSearchByPrefixReq":
            {
                var prefix=S(f,"Prefix")?.Trim();if(string.IsNullOrEmpty(prefix))return Ack(request,LocalAllianceCodes.SearchTooShort);
                return protocol.Frame("ApiAsSearchByPrefixAck",new Dictionary<string,object?>{["List"]=store.Alliances(Kingdom(me),namePrefix:prefix).Select(a=>(object)Brief(a,me)).ToArray()});
            }
            case "ApiAsSearchByAbbrReq":
            {
                var abbr=S(f,"Abbr")?.Trim();if(string.IsNullOrEmpty(abbr))return Ack(request,LocalAllianceCodes.SearchTooShort);
                return protocol.Frame("ApiAsSearchByAbbrAck",new Dictionary<string,object?>{["List"]=store.Alliances(Kingdom(me),abbr:abbr).Select(a=>(object)Brief(a,me)).ToArray()});
            }
            case "ApiAsBatchGetAllianceReq":
                return protocol.Frame("ApiAsBatchGetAllianceAck",new Dictionary<string,object?>{["List"]=List(f,"List").Take(100).Select(v=>store.Alliance(Convert.ToInt64(v)))
                    .OfType<LocalAllianceView>().Select(a=>(object)Brief(a,me)).ToArray()});
            case "ApiAsSimpleInfoReq":
            {
                var a=store.Alliance(L(f,"Alliance"));
                return a is null?Ack(request,LocalAllianceCodes.NotFound):protocol.Frame("ApiAsSimpleInfoAck",MapAlliance(a));
            }
            case "ApiAsMemberListReq":
            {
                var id=L(f,"AllianceId");if(id==0)id=store.AllianceOf(me);
                if(id==0 || store.Alliance(id) is null)return Ack(request,LocalAllianceCodes.NotFound);
                var members=store.Members(id).Select(Member).ToArray();
                return protocol.Frame("ApiAsMemberListAck",new Dictionary<string,object?>
                {
                    ["Members"]=members.Cast<object>().ToArray(),["UpdateTime"]=store.Now,
                    ["Power"]=members.Sum(m=>(long)((Dictionary<string,object?>)m["Player"]!)["Power"]!)+(store.Rules.Territory is null?0:store.Boost(id).Power),
                    ["DisbandNotice"]=false,["R4Num"]=LocalAllianceRules.R4Limit
                });
            }
            case "ApiAsApplyJoinReq":return Ack(request,store.Apply(account,me,L(f,"AllianceId"),B(f,"Invited")).Code);
            case "ApiAsJoinOneStepReq":return Ack(request,store.JoinAny(account,me).Code);
            case "ApiAsCancelApplyJoinReq":return Ack(request,store.CancelApply(account,me,L(f,"AllianceId")).Code);
            case "ApiAsApproveReq":
                return Ack(request,store.Approve(account,me,L(f,"AllianceId"),List(f,"Players").Select(p=>Character(Convert.ToInt64(p))).Where(c=>c>0).ToArray(),L(f,"Action")!=2).Code);
            case "ApiAsInviteReq":return Ack(request,store.Invite(account,me,L(f,"AllianceId"),Character(L(f,"PlayerId"))).Code);
            case "ApiAsCancelInviteReq":return Ack(request,store.CancelInvite(account,me,L(f,"AllianceId"),Character(L(f,"PlayerId"))).Code);
            case "ApiAsRefuseInviteReq":
            {
                var code=store.RefuseInvite(account,me,L(f,"AllianceId")).Code;
                return Ack(request,code).Concat(Invites(me)).ToArray();
            }
            case "ApiAsPlayerInviteListReq":return protocol.Frame("ApiAsPlayerInviteListAck",new Dictionary<string,object?>{["List"]=InviteData(me)});
            case "ApiAsQuitReq":return Ack(request,TerritoryAfter(store.Quit(account,me,L(f,"AllianceId")).Code));
            case "ApiAsKickReq":return Ack(request,store.Kick(account,me,L(f,"AllianceId"),Character(L(f,"PlayerId"))).Code);
            case "ApiAsDisbandReq":return Ack(request,TerritoryAfter(store.Disband(account,me,L(f,"AllianceId")).Code));
            case "ApiAsChangeGradeReq":return Ack(request,store.ChangeGrade(account,me,L(f,"AllianceId"),Character(L(f,"PlayerId")),(int)L(f,"Grade")).Code);
            case "ApiAsChangeTitleReq":
                return protocol.Frame("ApiAsChangeTitleAck",new Dictionary<string,object?>{["Code"]=store.ChangeTitle(account,me,L(f,"AllianceId"),Character(L(f,"PlayerId")),(int)L(f,"Title")).Code,["CDEndTime"]=0L});
            case "ApiAsLeaderTransferReq":return Ack(request,store.TransferLeader(account,me,L(f,"AllianceId"),Character(L(f,"ToPlayer"))).Code);
            case "ApiAsChangeNameReq":return Result(store.Change(account,me,L(f,"AllianceId"),LocalAllianceStore.Setting.Name,S(f,"Name"),0));
            case "ApiAsChangeAbbrReq":return Result(store.Change(account,me,L(f,"AllianceId"),LocalAllianceStore.Setting.Abbr,S(f,"Abbr"),0));
            case "ApiAsChangeLogoReq":return Result(store.Change(account,me,L(f,"AllianceId"),LocalAllianceStore.Setting.Logo,S(f,"Logo"),0,(int)L(f,"Color")));
            case "ApiAsChangeLangReq":return Result(store.Change(account,me,L(f,"AllianceId"),LocalAllianceStore.Setting.Lang,null,L(f,"Lang")));
            case "ApiAsChangeDescReq":return Result(store.Change(account,me,L(f,"AllianceId"),LocalAllianceStore.Setting.Desc,S(f,"Desc"),0));
            case "ApiAsOpenReq":return Result(store.Change(account,me,L(f,"AllianceId"),LocalAllianceStore.Setting.Open,null,B(f,"Open")?1:0));
            case "ApiAsChangeColorReq":return Result(store.Change(account,me,L(f,"AllianceId"),LocalAllianceStore.Setting.Color,null,L(f,"Color")));
            case "ApiAsChangeWelcomeReq":return Result(store.Change(account,me,L(f,"AllianceId"),LocalAllianceStore.Setting.Welcome,S(f,"Welcome"),0));
            case "ApiAsChangeApplyLimitReq":return Result(store.Change(account,me,L(f,"AllianceId"),LocalAllianceStore.Setting.PowerLimit,null,L(f,"Power")));
            case "ApiAsRecommendInviteReq":
                return protocol.Frame("ApiAsRecommendInviteAck",new Dictionary<string,object?>{["List"]=store.SearchPlayers(Kingdom(me),null,false,true,me).Select(p=>(object)Basic(p)).ToArray()});
            case "ApiSearchPlayerReq":
            {
                var name=S(f,"name")?.Trim();if(string.IsNullOrEmpty(name))return protocol.Frame("ApiSearchPlayerAck",new Dictionary<string,object?>{["List"]=Array.Empty<object>()});
                var players=store.SearchPlayers(Kingdom(me),name,L(f,"Mode")==2,false,me);
                return protocol.Frame("ApiSearchPlayerAck",new Dictionary<string,object?>{["List"]=players.Select(p=>(object)new Dictionary<string,object?>{["Player"]=Basic(p),["Abbr"]=p.AllianceAbbr}).ToArray()});
            }
            case "ApiAsHelpRequestReq":return Ack(request,store.RequestHelp(account,me,(int)L(f,"Type"),S(f,"Id"),(int)L(f,"Level"),(int)L(f,"SubType")));
            case "ApiAsHelpListReq":return protocol.Frame("ApiAsHelpListAck",HelpList(me));
            case "ApiAsHelpDoReq":
            {
                var keys=List(f,"KeyList").OfType<string>().Where(k=>k.Length==32).ToArray();
                store.Help(account,me,keys);
                return protocol.Frame("ApiAsHelpDoAck",HelpList(me));
            }
            case "ApiAsHelpCountReq":
            {
                var type=(int)L(f,"Type");var id=S(f,"Id")??"";var own=store.OwnRequest(me,type,id);
                var max=own?.Max??store.Rules.HelpCount(0);
                return protocol.Frame("ApiAsHelpCountNtf",new Dictionary<string,object?>{["CurrentCount"]=own?.Count??0,["MaximumCount"]=max,["Type"]=type,["Id"]=id});
            }
            case "ApiChatReq":
            {
                var message=store.Chat(account,me,S(f,"Content"));
                if(message is null)return Ack(request,LocalAllianceCodes.BadParam);
                return protocol.Frame("ApiChatNtf",new Dictionary<string,object?>{["Info"]=Chat(message)});
            }
            case "ApiChatRoomReq":
                return protocol.Frame("ApiChatRoomAck",new Dictionary<string,object?>{["List"]=store.ChatRoom(me).Select(m=>(object)Chat(m)).ToArray()});
            case "ApiAsShopInfoReq":return protocol.Frame("ApiAsShopInfoAck",store.Rules.Social is {Settings.Shop:true}?ShopInfoFields(me):new Dictionary<string,object?>()); // local-alliance-v3
            case "ApiAsTechniqueInfoReq":
                if(store.Rules.Ext is {Settings.Technique:true})return TechniqueInfo(me); // local-alliance-ext-v1
                return protocol.Frame("ApiAsTechniqueInfoAck",new Dictionary<string,object?>{["DonateTm"]=0,["DonateCDTs"]=0L});
            case "ApiAsGiftReq":
                if(store.Rules.Ext is {Settings.Gifts:true})return GiftAck("ApiAsGiftAck",me); // local-alliance-ext-v1
                return protocol.Frame("ApiAsGiftAck",new Dictionary<string,object?>{["Info"]=new Dictionary<string,object?>
                    {["GiftLevel"]=1,["Progress"]=0,["ProgressMax"]=store.Rules.GiftLevelMax,["GiftProgress"]=0,["GiftProgressMax"]=store.Rules.GiftBoxMax}});
            case "ApiAsWarehouseReq":
                if(store.Rules.Ext is {Settings.Warehouse:true})return WarehouseAck("ApiAsWarehouseAck",me); // local-alliance-ext-v1
                return protocol.Frame("ApiAsWarehouseAck",new Dictionary<string,object?>{["LastHarvestTime"]=0L});
            case "ApiAsGetFastListReq":return protocol.Frame("ApiAsGetFastListAck",new Dictionary<string,object?>());
            case "ApiAsActionRecordReq":return protocol.Frame("ApiAsActionRecordAck",new Dictionary<string,object?>{["BeginMinIndex"]=0L,["PageIdx"]=0});
        }
        return ExtReply(request,owner)??TerritoryReply(request,owner)??SocialReply(request,owner)??Ack(request,LocalAllianceCodes.ApiForbid);
    }
    private int Kingdom(long character)=>store.Player(character)?.Kingdom??1;

    // ---- push ----
    public long Watermark(INativeGameStore? actor)=>store.EventWatermark(Owner(actor).Character);

    // Login state: chat tabs, help indicators and pending invites.
    public byte[] LoginBootstrap(INativeGameStore? actor)=>LoginBootstrap(Owner(actor).Character);
    public byte[] LoginBootstrap(long me)
    {
        var bytes=new List<byte>();
        if(store.Rules.Settings.ChatEnabled)bytes.AddRange(ChatGroups(me));
        if(store.AllianceOf(me)!=0 && store.Rules.Settings.HelpEnabled){bytes.AddRange(HelpCan(me));bytes.AddRange(HelpMine(me));bytes.AddRange(HelpProgress(me));}
        if(store.InvitesFor(me).Length>0)bytes.AddRange(Invites(me));
        bytes.AddRange(ExtBootstrap(me)); // local-alliance-ext-v1
        bytes.AddRange(SocialBootstrap(me)); // local-alliance-v3
        return bytes.ToArray();
    }

    public (long Cursor,byte[]? Bytes) Deliver(INativeGameStore? actor,long after)=>Deliver(Owner(actor).Character,after);
    public (long Cursor,byte[]? Bytes) Deliver(long me,long after)
    {
        store.CompleteDueTechniques(); // local-alliance-ext-v1: due alliance researches
        store.CompleteDueRemovals(); // local-alliance-territory-v1: delayed flag demolitions
        store.DueScheduleReminders(); // local-alliance-v3: calendar reminders
        var events=store.Events(me,after);
        if(events.Length==0)return(after,null);
        var bytes=new List<byte>();
        foreach(var e in events)bytes.AddRange(Frame(e,me));
        return(events[^1].Id,bytes.Count==0?null:bytes.ToArray());
    }

    // ---- alliance power live (own rule, docs/local-rules/alliance.md "Allianzmacht live") ----
    // No 1.1.12.20 notification carries the alliance power (AsProfileNtf has no Power field); the client
    // takes it only from ApiAsDetailInfoAck/ApiAsMemberListAck. AllianceHandler.ChangePresident (2012)
    // re-requests the member list (forced) when FromPlayer is no known member and afterwards redraws the
    // alliance window (EVENT_ALLIANCE_MEMBER_CHANGE + EVENT_ALLIANCE_BASEINFO_CHANGE). With FromPlayer =
    // ToPlayer = 0 no member, grade or owner is touched. One wire per game connection holds the watch.
    private long _watchAlliance=-1,_watchPower;private long _watchDue;
    public byte[]? PowerRefresh(long me)
    {
        var interval=store.Rules.Settings.PowerRefreshMs;
        if(interval<=0 || Environment.TickCount64<_watchDue)return null;
        _watchDue=Environment.TickCount64+interval;
        return PowerCheck(me);
    }
    // Frame when the summed member power of the own alliance changed since the last check; joining,
    // leaving or switching only sets the baseline (the client loads the new alliance itself).
    public byte[]? PowerCheck(long me)
    {
        var alliance=store.AllianceOf(me);
        var power=alliance==0?0:store.AlliancePower(alliance);
        if(alliance!=_watchAlliance || alliance==0){_watchAlliance=alliance;_watchPower=power;return null;}
        if(power==_watchPower)return null;
        _watchPower=power;
        return protocol.Frame("ApiAsLeaderTransferNtf",new Dictionary<string,object?>{["FromPlayer"]=0L,["ToPlayer"]=0L,["AllianceId"]=alliance});
    }

    public byte[] Frame(LocalAllianceEvent e,long me)
    {
        Dictionary<string,object?> Data(){using var doc=JsonDocument.Parse(e.Data);return doc.RootElement.EnumerateObject().ToDictionary(p=>p.Name,p=>(object?)p.Value.Clone());}
        switch(e.Kind)
        {
            case "join":
                return store.Member(e.Subject) is {} joined && joined.Alliance==e.Alliance
                    ?protocol.Frame("ApiAsMemberJoinNtf",new Dictionary<string,object?>{["Members"]=new object[]{Member(joined)},["AllianceId"]=e.Alliance}).Concat(SocialJoined(e,me)).ToArray():[]; // local-alliance-v3: state of the joiner
            case "quit":return protocol.Frame("ApiAsMemberQuitNtf",new Dictionary<string,object?>{["PlayerId"]=Wire(e.Subject),["AllianceId"]=e.Alliance});
            case "kicked":return protocol.Frame("ApiAsMemberKickNtf",new Dictionary<string,object?>{["AllianceId"]=e.Alliance,["Operator"]=BasicOf(e.Subject)});
            case "disband":return protocol.Frame("ApiAsDisbandNtf",new Dictionary<string,object?>{["AllianceId"]=e.Alliance});
            case "profile":return store.Alliance(e.Alliance) is {} a?protocol.Frame("ApiAsProfileNtf",Profile(a)):[];
            case "member_update":
                return store.Member(e.Subject) is {} m && m.Alliance==e.Alliance
                    ?protocol.Frame("ApiAsMemberUpdateNtf",new Dictionary<string,object?>{["PlayerId"]=Wire(m.Character),["Grade"]=m.Grade,["Title"]=m.Title,["AllianceId"]=e.Alliance}):[];
            case "leader":
            {
                var d=Data();
                return protocol.Frame("ApiAsLeaderTransferNtf",new Dictionary<string,object?>{["FromPlayer"]=Wire(((JsonElement)d["from"]!).GetInt64()),["ToPlayer"]=Wire(((JsonElement)d["to"]!).GetInt64()),["AllianceId"]=e.Alliance});
            }
            case "apply":
            {
                var applied=store.Applications(e.Alliance).Where(x=>x.Character==e.Subject).ToArray();
                return applied.Length==0?[]:protocol.Frame("ApiAsApplyJoinNtf",new Dictionary<string,object?>
                    {["ApplyJoin"]=new Dictionary<string,object?>{["Player"]=BasicOf(e.Subject),["ApplyTime"]=applied[0].Applied},["AllianceId"]=e.Alliance});
            }
            case "apply_delete":
            {
                var players=((JsonElement)Data()["players"]!).EnumerateArray().Select(p=>(object)Wire(p.GetInt64())).ToArray();
                return protocol.Frame("ApiAsApplyJoinDeleteNtf",new Dictionary<string,object?>{["Players"]=players,["AllianceId"]=e.Alliance,["DeleteAll"]=false});
            }
            case "invited":
                return protocol.Frame("ApiAsBeInviteNtf",new Dictionary<string,object?>{["AllianceId"]=e.Alliance}).Concat(Invites(me)).ToArray();
            case "invite":
            {
                var invited=store.InvitesOf(e.Alliance).Where(x=>x.Character==e.Subject).ToArray();
                return invited.Length==0?[]:protocol.Frame("ApiAsInviteNtf",new Dictionary<string,object?>
                    {["Player"]=new Dictionary<string,object?>{["Player"]=BasicOf(e.Subject),["InviteTime"]=invited[0].Invited},["AllianceId"]=e.Alliance});
            }
            case "invite_delete":return protocol.Frame("ApiAsInviteDeleteNtf",new Dictionary<string,object?>{["PlayerId"]=Wire(e.Subject),["AllianceId"]=e.Alliance,["DeleteAll"]=false});
            case "invites":return Invites(me);
            case "help_can":return store.Rules.Settings.HelpEnabled?HelpCan(me):[];
            case "help_mine":return HelpMine(me);
            case "help_progress":return HelpProgress(me);
            case "technique":return store.ResearchNode(me,e.Subject) is {} node?protocol.Frame("ApiTechniqueNodeNtf",node):[];
            case "chat":return store.ChatMessage(e.Subject) is {} message?protocol.Frame("ApiChatNtf",new Dictionary<string,object?>{["Info"]=Chat(message)}):[];
            case "chat_groups":return store.Rules.Settings.ChatEnabled?ChatGroups(me):[];
            case "territory_building" or "territory_removed":return TerritoryFrame(e,me); // local-alliance-territory-v1
        }
        var ext=ExtFrame(e,me);return ext.Length>0?ext:SocialFrame(e,me); // local-alliance-v3
    }

    // ---- live alliance identity in existing replies (instead of the fixed 0) ----
    public byte[] Prepare(byte[] bytes,INativeGameStore? actor)
    {
        if(actor is not PostgresNativeGameStore || bytes.Length==0)return bytes;
        long me;try{me=Owner(actor).Character;}catch(UnauthorizedAccessException){return bytes;}
        return Prepare(bytes,me);
    }
    public byte[] Prepare(byte[] bytes,long me)
    {
        if(bytes.Length==0)return bytes;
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
        if(!frames.Any(x=>x.Frame.ApiName is "ApiLoginAck" or "ApiEnterWorldMapAck" or "ApiWorldMapNtf" or "ApiCastleUpdateNtf" or "ApiPlayerInfoAck" or "ApiGVGPracticeInfoAck"))return bytes;
        var player=store.Player(me);
        if(player is null || player.Alliance==0)return bytes;
        var alliance=store.Alliance(player.Alliance);if(alliance is null)return bytes;
        using var output=new MemoryStream();
        foreach(var (frame,offset,length) in frames)
        {
            var original=bytes.AsSpan(offset,length);
            output.Write(Patch(frame,original,player,alliance)??original.ToArray());
        }
        return output.ToArray();
    }

    private byte[]? Patch(VersionedProtocolAdapter.GatewayFrame frame,ReadOnlySpan<byte> original,LocalAlliancePlayer player,LocalAllianceView alliance)
    {
        if(frame.ApiName is not ("ApiLoginAck" or "ApiEnterWorldMapAck" or "ApiWorldMapNtf" or "ApiCastleUpdateNtf" or "ApiPlayerInfoAck" or "ApiGVGPracticeInfoAck") || frame.Fields is null)return null;
        var fields=frame.Fields.ToDictionary(p=>p.Key,p=>p.Value);
        // Only an exactly reproducible reply is rewritten; no unknown field can be lost.
        if(!protocol.Frame(frame.ApiName,fields).AsSpan().SequenceEqual(original))return null;
        var wire=Wire(player.Character);
        Dictionary<string,object?> Castle(Dictionary<string,object?> castle)
        {
            if(castle.GetValueOrDefault("PlayerId") is not long id || id!=wire || castle.GetValueOrDefault("Char") is not Dictionary<string,object?> c)return castle;
            var copy=new Dictionary<string,object?>(castle);var ch=new Dictionary<string,object?>(c){["AllianceId"]=alliance.Id,["Alliance"]=MapAlliance(alliance)};
            copy["Char"]=ch;return copy;
        }
        switch(frame.ApiName)
        {
            case "ApiLoginAck":fields["AllianceId"]=alliance.Id;break;
            case "ApiGVGPracticeInfoAck":fields["AllianceId"]=alliance.Id;break;
            // fix/player-info-alliance: own castle update after founding/joining (the map popup reads Char.AllianceId).
            case "ApiEnterWorldMapAck" or "ApiCastleUpdateNtf":
                if(fields.GetValueOrDefault("Castle") is not Dictionary<string,object?> castle)return null;
                fields["Castle"]=Castle(castle);break;
            case "ApiWorldMapNtf":
                if(fields.GetValueOrDefault("Castles") is not IEnumerable castles)return null;
                fields["Castles"]=castles.Cast<object?>().Select(c=>c is Dictionary<string,object?> d?(object?)Castle(d):c).ToArray();break;
            case "ApiPlayerInfoAck":
                if(fields.GetValueOrDefault("Player") is not Dictionary<string,object?> p || p.GetValueOrDefault("PlayerId") is not long id || id!=wire)return null;
                fields["Player"]=new Dictionary<string,object?>(p){["AllianceName"]=alliance.Name,["AllianceAbbr"]=alliance.Abbr};
                fields["Alliance"]=AllianceBasic(alliance);
                break;
        }
        return protocol.Frame(frame.ApiName,fields);
    }
}
