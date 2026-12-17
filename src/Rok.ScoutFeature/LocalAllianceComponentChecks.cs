using System.Collections;
using System.Text.Json;
using Npgsql;
using Rok.Persistence;

// Real-database component checks for local-alliance-v1 with the two characters
// (1 and 2) of the parent database, on an owned test clone only. Writes only to
// the clone named by ROK_NATIVE_POSTGRES_CONNECTION; no native client involved.
public static class LocalAllianceComponentChecks
{
    private const string Parent="rok_dgwt_7ef75904134f4c14a5c74f689ded7ef3";
    private const long P1=1_000_001,P2=1_000_002;
    // Marked fixture jobs of character 1 (inserted directly, not by a job store) and their orphaned help effects.
    private static readonly string[] FixtureCleanup=
    [
        "DELETE FROM native_city_upgrade_v286_outbox WHERE job_id IN (SELECT id FROM native_city_upgrade_v286_jobs WHERE rule_revision='alliance-component-test')",
        "DELETE FROM native_city_upgrade_v286_jobs WHERE rule_revision='alliance-component-test'",
        "DELETE FROM native_construction_v231_outbox WHERE job_id IN (SELECT id FROM native_construction_v231_jobs WHERE rule_revision='alliance-component-test')",
        "DELETE FROM native_construction_v231_jobs WHERE rule_revision='alliance-component-test'",
        "DELETE FROM buildings WHERE character_id=1 AND id='component-alliance-hospital'",
        "DELETE FROM durable_jobs WHERE character_id=1 AND job_key='technique:9901'",
        "DELETE FROM technique_researches WHERE character_id=1 AND technique_id='9901'",
        "DELETE FROM technique_states WHERE character_id=1 AND technique_id='9901'",
        """
        DO $$ BEGIN
         IF to_regclass('public.native_resource_build_v319_jobs') IS NOT NULL THEN
          DELETE FROM native_resource_build_v319_outbox WHERE job_id IN (SELECT id FROM native_resource_build_v319_jobs WHERE rule_revision='alliance-component-test');
          DELETE FROM native_resource_build_v319_jobs WHERE rule_revision='alliance-component-test';
         END IF;
         IF to_regclass('public.local_healing_jobs') IS NOT NULL THEN
          DELETE FROM local_hospital_events WHERE job_id IN (SELECT id FROM local_healing_jobs WHERE rule_revision='alliance-component-test');
          DELETE FROM local_healing_jobs WHERE rule_revision='alliance-component-test';
         END IF;
         IF to_regclass('public.local_alliance_help_effects') IS NOT NULL AND to_regclass('public.native_resource_build_v319_jobs') IS NOT NULL THEN
          DELETE FROM local_alliance_help_effects e WHERE e.job_kind='resource' AND NOT EXISTS(SELECT 1 FROM native_resource_build_v319_jobs j WHERE j.id=e.job_id);
         END IF;
         IF to_regclass('public.local_alliance_help_effects') IS NOT NULL AND to_regclass('public.local_healing_jobs') IS NOT NULL THEN
          DELETE FROM local_alliance_help_effects e WHERE e.job_kind='healing' AND NOT EXISTS(SELECT 1 FROM local_healing_jobs j WHERE j.id=e.job_id);
         END IF;
        END $$
        """,
        "DELETE FROM buildings WHERE character_id=1 AND id='component-alliance-farm'",
        """
        DELETE FROM local_alliance_help_effects e WHERE
         e.job_kind='city' AND NOT EXISTS(SELECT 1 FROM native_city_upgrade_v286_jobs j WHERE j.id=e.job_id) OR
         e.job_kind='construction' AND NOT EXISTS(SELECT 1 FROM native_construction_v231_jobs j WHERE j.id=e.job_id) OR
         e.job_kind='research' AND NOT EXISTS(SELECT 1 FROM technique_researches j WHERE j.id=e.job_id)
        """,
        "UPDATE buildings SET level=2,state=1,build_end_ms=NULL WHERE character_id=1 AND id='local-barracks-1'"
    ];

    public static void Run(string cataloguePath,string schemaPath)
    {
        var connection=Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION")??throw new InvalidDataException("Test clone connection required");
        if(new NpgsqlConnectionStringBuilder(connection).Database==Parent)throw new InvalidDataException("Refusing to write the protected parent database");
        var count=0;
        void Check(bool value,string why){if(!value)throw new InvalidDataException("Alliance check failed: "+why);count++;Console.WriteLine("ok "+count+" "+why);}
        using var data=NpgsqlDataSource.Create(connection);
        object? Sql(string sql,params object?[] values)
        {
            using var db=data.OpenConnection();using var c=new NpgsqlCommand(sql,db);
            foreach(var v in values)c.Parameters.AddWithValue(v??DBNull.Value);return c.ExecuteScalar();
        }
        long Long(string sql,params object?[] values)=>Convert.ToInt64(Sql(sql,values));
        long Gems(long character)=>Long("SELECT amount FROM resources WHERE character_id=$1 AND kind='gems'",character);

        // ---- switch and original rules ----
        var settings=LocalGameRules.Current?.Alliance;
        Check(settings is {Revision:"local-alliance-v1",HelpEnabled:true,HelpPercent:1,HelpMinimumSeconds:60,ChatEnabled:true},"Config enables local-alliance-v1 with help 1%/60 s and chat");
        using(var none=JsonDocument.Parse("{\"clientBuild\":\"1.1.12.20\"}"))Check(LocalAllianceSettings.Load(none.RootElement) is null,"Without the alliance section nothing is enabled");
        var rules=LocalAllianceRules.LoadCatalogue(cataloguePath,settings!);
        Check(rules.CreateGems==(rules.Settings.CreateGemsConstant=="Alliance_Create_Gem_Gray"?1000:500) && rules is {ChangeNameGems:500,ChangeAbbrGems:500,ChangeFlagGems:500,MemberLimit:50,InitHelpCount:4,InviteDailyLimit:100,DailyHelpLimit:100},"Original gdconst/alliancelevel values");
        Check(rules.HelpCount(0)==4 && rules.HelpCount(1)==5 && rules.HelpCount(8)==12 && rules.HelpCount(25)==30,"HelpCnt from buildingfunction_alliancecenter, init 4 without center");
        Check(rules.Allowed(LocalAllianceRules.Disband,6,0) && !rules.Allowed(LocalAllianceRules.Disband,4,1) && rules.Allowed(LocalAllianceRules.Kick,4,0) &&
              !rules.Allowed(LocalAllianceRules.Invite,1,0) && rules.Allowed(LocalAllianceRules.ChangeSetting,4,1) && !rules.Allowed(LocalAllianceRules.ChangeSetting,4,0) &&
              rules.Allowed(LocalAllianceRules.EditName,4,1) && !rules.Allowed(LocalAllianceRules.ChangeTitle,4,2) && !rules.Allowed(LocalAllianceRules.ChangeSetting,4,3) &&
              rules.Allowed(LocalAllianceRules.ChangeInteriorTitle,6,0) && !rules.Allowed(LocalAllianceRules.ChangeInteriorTitle,4,1) &&
              rules.Allowed(LocalAllianceRules.ChangeTitle,4,0,new Dictionary<int,int>{[6]=1<<5}),
              "Client permission rule: Privilege>0 rows by role mask (Interior/Senior may rename, Ares may not appoint), Privilege 0 by R columns, alliance masks honoured");
        Check(rules.PrivilegeMasks.Count==14 && rules.PrivilegeMasks[1]==63 && rules.PrivilegeMasks[3]==31,"alliance_official_privilege masks (bit = category-1, client Utils.CheckBit(Privileges, category-1))");
        using(var schema=JsonDocument.Parse(File.ReadAllBytes(schemaPath)))
        {
            var codes=schema.RootElement.GetProperty("enums").GetProperty(".ErrorCode");
            Check(LocalAllianceCodes.Names.All(p=>codes.GetProperty(p.Key).GetInt32()==p.Value),"Error codes equal the original descriptor");
        }
        Check(LocalAllianceRules.NameError("ab")==1000 && LocalAllianceRules.NameError("bad%name")==1001 && LocalAllianceRules.NameError("Valid Name")==1 &&
              LocalAllianceRules.AbbrError("A")==1002 && LocalAllianceRules.AbbrError("AB!")==1003 && LocalAllianceRules.AbbrError("TEST")==1 && LocalAllianceRules.AbbrError("TOOLONG")==1002,"Name/abbr rules");

        // ---- idempotent fixture reset (owned clone only) ----
        var t0=DateTimeOffset.UtcNow;var clock=new ManualClock(t0);
        new LocalAllianceStore(connection,rules,clock).Dispose();
        // Fixture jobs first; help effects of real (store-created) jobs stay, they are part of those jobs' deadlines.
        foreach(var sql in FixtureCleanup.Concat(new[]{
            "DELETE FROM local_alliance_helps","DELETE FROM local_alliance_help_requests",
            "DELETE FROM local_alliance_events","DELETE FROM local_chat_messages","DELETE FROM local_alliance_invites","DELETE FROM local_alliance_applications",
            "DELETE FROM local_alliance_members","DELETE FROM local_alliances"}))Sql(sql);
        Sql("UPDATE buildings SET level=2,state=1,build_end_ms=NULL WHERE character_id=1 AND id='local-barracks-1'");
        // Explicit test balances (fixture, not a reward).
        Sql("UPDATE resources SET amount=100000 WHERE character_id=1 AND kind='gems'");
        Sql("UPDATE resources SET amount=185700 WHERE character_id=2 AND kind='gems'");
        var store=new LocalAllianceStore(connection,rules,clock);
        var protocol=new VersionedProtocolAdapter(schemaPath);
        var wire=new LocalAllianceWire(protocol,store);
        var verifier=new RequiredFields(schemaPath);

        List<VersionedProtocolAdapter.GatewayFrame> Decode(byte[]? bytes,bool verify=true)
        {
            var frames=new List<VersionedProtocolAdapter.GatewayFrame>();var at=0;bytes??=[];
            while(at<bytes.Length){if(!protocol.TryDecodeFrame(bytes.AsSpan(at),out var f,out var n))throw new InvalidDataException("frame");frames.Add(f!);at+=n;}
            if(verify)foreach(var f in frames)verifier.Verify(protocol,f);
            return frames;
        }
        VersionedProtocolAdapter.GatewayFrame Req(string api,Dictionary<string,object?>? fields=null)=>new(protocol.ApiId(api),api,fields??new Dictionary<string,object?>());
        List<VersionedProtocolAdapter.GatewayFrame> Call(long character,string api,Dictionary<string,object?>? fields=null)=>Decode(wire.Reply(Req(api,fields),(character,character),null));
        int Code(List<VersionedProtocolAdapter.GatewayFrame> frames)=>frames.Last(f=>f.ApiName=="ApiCommAck").Fields!["Code"] is int c?c:-1;
        var cursors=new Dictionary<long,long>{[1]=store.EventWatermark(1),[2]=store.EventWatermark(2)};
        List<VersionedProtocolAdapter.GatewayFrame> Push(long character){var d=wire.Deliver(character,cursors[character]);cursors[character]=d.Cursor;return Decode(d.Bytes);}
        static Dictionary<string,object?> D(object? v)=>(Dictionary<string,object?>)v!;
        static object?[] A(object? v)=>((IEnumerable)v!).Cast<object?>().ToArray();
        // An empty repeated field is absent on the wire.
        static int Len(VersionedProtocolAdapter.GatewayFrame f,string key)=>f.Fields!.TryGetValue(key,out var v) && v is IEnumerable e?e.Cast<object?>().Count():0;

        // ---- create ----
        var gems1=Gems(1);
        var created=Call(1,"ApiAsCreateReq",new(){["Name"]="Local Alpha",["Abbr"]="LA1",["Logo"]="3_25_7",["Lang"]=1,["Desc"]="first",["Open"]=true,["Color"]=2});
        Check(created is [{ApiName:"ApiResourceNtf"},{ApiName:"ApiAsCreateAck"}],"2000 -> 121 wallet + 2209 AsCreateAck");
        var alliance=(long)created[1].Fields!["AllianceId"]!;
        Check(Gems(1)==gems1-rules.CreateGems && store.AllianceOf(1)==alliance && store.Member(1) is {Grade:6,Title:0},"Creator pays the configured creation price and is owner (grade 6)");
        var wallet=A(created[0].Fields!["Res"]);Check(wallet.Any(r=>Convert.ToInt32(D(r)["Type"])==5 && Convert.ToInt64(D(r)["Value"])==gems1-rules.CreateGems),"Wallet frame carries the new gem balance");
        Check(Code(Call(1,"ApiAsCreateReq",new(){["Name"]="Second",["Abbr"]="SEC",["Logo"]="1",["Open"]=true}))==1006,"Second alliance refused (AsPlayerHaveAlliance)");
        Check(Code(Call(2,"ApiAsCreateReq",new(){["Name"]="local alpha",["Abbr"]="XY",["Logo"]="1"}))==1011,"Duplicate name (case-insensitive) refused");
        Check(Code(Call(2,"ApiAsCreateReq",new(){["Name"]="Other",["Abbr"]="la1",["Logo"]="1"}))==1012,"Duplicate abbr refused");
        Sql("UPDATE resources SET amount=100 WHERE character_id=2 AND kind='gems'");
        Check(Code(Call(2,"ApiAsCreateReq",new(){["Name"]="Poor",["Abbr"]="PR",["Logo"]="1"}))==110 && Gems(2)==100 && store.AllianceOf(2)==0,"Missing gems -> GsResNotEnough, nothing changed");
        Sql("UPDATE resources SET amount=185700 WHERE character_id=2 AND kind='gems'");
        Check(Code(Call(2,"ApiAsCheckNameReq",new(){["Name"]="Local Alpha"}))==1011 && Code(Call(2,"ApiAsCheckNameReq",new(){["Name"]="Free Name"}))==1 &&
              Code(Call(2,"ApiAsCheckAbbrReq",new(){["Name"]="LA1"}))==1012 && Code(Call(2,"ApiAsCheckAbbrReq",new(){["Name"]="A%"}))==1003,"2028/2029 check name/abbr");
        var push1=Push(1);Check(push1.Any(f=>f.ApiName=="ApiChatGroupsNtf" && A(f.Fields!["Groups"]).Length==2),"Creator gets ApiChatGroupsNtf with WORLD + AS group");

        // ---- read ----
        var detail=Call(1,"ApiAsDetailInfoReq");
        Check(detail is [{ApiName:"ApiAsDetailInfoAck"}] && (long)detail[0].Fields!["Id"]! ==alliance && Convert.ToInt32(detail[0].Fields!["MemberCnt"])==1 &&
              Convert.ToInt32(detail[0].Fields!["MemberCntMax"])==50 && (long)D(detail[0].Fields!["Owner"])["PlayerId"]! ==P1 && A(detail[0].Fields!["PrivilegesInfo"]).Length==14,"2003 own detail (AllianceId 0)");
        Check(Code(Call(2,"ApiAsDetailInfoReq"))==1007 && Call(2,"ApiAsDetailInfoReq",new(){["AllianceId"]=alliance}) is [{ApiName:"ApiAsDetailInfoAck"}],"2003 without alliance -> 1007, explicit id -> info");
        var list=Call(2,"ApiAsGetAllianceListReq",new(){["Lang"]=0,["Open"]=true});
        Check(list is [{ApiName:"ApiAsGetAllianceListAck"}] && A(list[0].Fields!["List"]).Length==1 && D(A(list[0].Fields!["List"])[0])["applied"] is false,"2023 list (AsBriefInfo)");
        Check(A(Call(2,"ApiAsSearchByPrefixReq",new(){["Prefix"]="local"})[0].Fields!["List"]).Length==1 && A(Call(2,"ApiAsSearchByAbbrReq",new(){["Abbr"]="la1"})[0].Fields!["List"]).Length==1 &&
              Code(Call(2,"ApiAsSearchByPrefixReq",new(){["Prefix"]=""}))==1058,"2017/2019 search, empty prefix -> 1058");
        Check(Call(2,"ApiAsSimpleInfoReq",new(){["Alliance"]=alliance}) is [{ApiName:"ApiAsSimpleInfoAck"} simple] && (string)simple.Fields!["Abbr"]! =="LA1","2167 simple info");
        Check(new[]{("ApiAsShopInfoReq","ApiAsShopInfoAck"),("ApiAsTechniqueInfoReq","ApiAsTechniqueInfoAck"),("ApiAsGiftReq","ApiAsGiftAck"),("ApiAsWarehouseReq","ApiAsWarehouseAck"),
              ("ApiAsGetFastListReq","ApiAsGetFastListAck"),("ApiAsActionRecordReq","ApiAsActionRecordAck")}.All(p=>Call(1,p.Item1) is [var only] && only.ApiName==p.Item2),"Main-page panels answer with the empty state (required fields present)");

        // ---- closed alliance: application and approval ----
        Check(Code(Call(1,"ApiAsOpenReq",new(){["Open"]=false,["AllianceId"]=alliance}))==1 && store.Alliance(alliance) is {Open:false},"2025 owner closes the alliance");
        Check(Push(1).Any(f=>f.ApiName=="ApiAsProfileNtf" && f.Fields!["Open"] is false),"Members get ApiAsProfileNtf");
        Check(Code(Call(2,"ApiAsApplyJoinReq",new(){["AllianceId"]=alliance}))==1009 && store.HasApplied(alliance,2) && store.AllianceOf(2)==0,"2006 closed -> application (AsAddApplyJoinList)");
        Check(Push(1) is var a1 && a1.Any(f=>f.ApiName=="ApiAsApplyJoinNtf" && (long)D(D(f.Fields!["ApplyJoin"])["Player"])["PlayerId"]! ==P2),"Approver gets ApiAsApplyJoinNtf");
        Check(A(Call(1,"ApiAsDetailInfoReq")[0].Fields!["ApplyJoin"]).Length==1 && Len(Call(2,"ApiAsDetailInfoReq",new(){["AllianceId"]=alliance})[0],"ApplyJoin")==0,"Applications visible only to approvers");
        Check(Code(Call(2,"ApiAsApproveReq",new(){["Players"]=new List<object?>{P2},["Action"]=1,["AllianceId"]=alliance}))==1007,"Non-member cannot approve");
        Check(Code(Call(1,"ApiAsApproveReq",new(){["Players"]=new List<object?>{P2},["Action"]=1,["AllianceId"]=alliance}))==1 && store.Member(2) is {Grade:1} m2 && m2.Alliance==alliance && !store.HasApplied(alliance,2),"2007 approve -> member grade 1");
        var push2=Push(2);
        Check(push2.Any(f=>f.ApiName=="ApiAsMemberJoinNtf" && (long)f.Fields!["AllianceId"]! ==alliance) && push2.Any(f=>f.ApiName=="ApiChatGroupsNtf" && A(f.Fields!["Groups"]).Length==2),"Joiner gets ApiAsMemberJoinNtf + chat groups");
        Check(Push(1).Any(f=>f.ApiName=="ApiAsMemberJoinNtf"),"Members get ApiAsMemberJoinNtf");
        var members=Call(2,"ApiAsMemberListReq");
        Check(members is [{ApiName:"ApiAsMemberListAck"}] && A(members[0].Fields!["Members"]).Length==2,"2026 member list with 2 members");
        Check(Convert.ToInt32(members[0].Fields!["R4Num"])==LocalAllianceRules.R4Limit,"2026 R4Num = maximum number of R4 (8), not the current count (AllianceHandler.GetR4Num)");

        // ---- permissions, grades, titles, leader ----
        Check(Code(Call(2,"ApiAsKickReq",new(){["PlayerId"]=P1}))==1005 && Code(Call(2,"ApiAsChangeDescReq",new(){["Desc"]="x"}))==1005 && Code(Call(2,"ApiAsDisbandReq"))==1005,"R1 may not kick/change settings/disband");
        Check(Code(Call(1,"ApiAsChangeGradeReq",new(){["PlayerId"]=P2,["Grade"]=4}))==1 && store.Member(2) is {Grade:4},"2056 owner promotes to R4");
        Check(Push(2).Any(f=>f.ApiName=="ApiAsMemberUpdateNtf" && Convert.ToInt32(f.Fields!["Grade"])==4),"ApiAsMemberUpdateNtf");
        var title=Call(1,"ApiAsChangeTitleReq",new(){["PlayerId"]=P2,["Title"]=1});
        Check(title is [{ApiName:"ApiAsChangeTitleAck"}] && Convert.ToInt32(title[0].Fields!["Code"])==1 && store.Member(2) is {Title:1},"2057 title Interior -> ApiAsChangeTitleAck");
        int TitleCode(long caller,long player,int t)=>Convert.ToInt32(Call(caller,"ApiAsChangeTitleReq",new(){["PlayerId"]=player,["Title"]=t})[0].Fields!["Code"]);
        Check(TitleCode(2,P2,2)==1005 && store.Member(2) is {Title:1},"A Senior officer cannot change their own title (AllianceOfficialAppoint isOpenSelf)");
        Check(Code(Call(2,"ApiAsDisbandReq"))==1005 && Code(Call(2,"ApiAsKickReq",new(){["PlayerId"]=P1}))==1018 && Code(Call(2,"ApiAsChangeDescReq",new(){["Desc"]="officer desc"}))==1,"Officer (R5): no disband, cannot kick owner, may edit notice");
        Check(Code(Call(1,"ApiAsLeaderTransferReq",new(){["ToPlayer"]=P2}))==1 && store.Member(2) is {Grade:6} && store.Member(1) is {Grade:4} && store.Alliance(alliance)!.Owner==2,"2011 leader transfer");
        Check(Push(1).Any(f=>f.ApiName=="ApiAsLeaderTransferNtf" && (long)f.Fields!["ToPlayer"]! ==P2),"ApiAsLeaderTransferNtf");
        Check(store.Member(1) is {Grade:4,Title:0} && TitleCode(1,P2,2)==1005,"Plain R4 without Senior may not hand out titles (GetAppointPermissionLevel 0)");
        if(rules.Social is not null)
        {
            Check(store.ChangePrivilege(2,2,6,LocalAllianceStore.CategorySenior,true).Code==1 && TitleCode(1,P2,2)==1018,"Leader grants Senior to plain R4: permission passes (target owner -> 1018)");
            Check(TitleCode(1,P2,1)==1005,"Only the president hands out Interior (ChangeInteriorTitle)");
            Check(store.ChangePrivilege(2,2,6,LocalAllianceStore.CategorySenior,false).Code==1,"Senior for plain R4 withdrawn");
        }
        Check(Code(Call(2,"ApiAsLeaderTransferReq",new(){["ToPlayer"]=P1}))==1 && store.Member(1) is {Grade:6},"Transfer back");

        // ---- paid settings ----
        gems1=Gems(1);
        var renamed=Call(1,"ApiAsChangeNameReq",new(){["Name"]="Local Beta",["AllianceId"]=alliance});
        Check(renamed is [{ApiName:"ApiResourceNtf"},{ApiName:"ApiCommAck"}] && Code(renamed)==1 && Gems(1)==gems1-500 && store.Alliance(alliance)!.Name=="Local Beta","2010 rename costs 500 gems");
        Check(Code(Call(1,"ApiAsChangeAbbrReq",new(){["Abbr"]="LB"}))==1 && Code(Call(1,"ApiAsChangeLogoReq",new(){["Logo"]="5_10_7",["Color"]=4}))==1 && Gems(1)==gems1-1500 &&
              store.Alliance(alliance) is {Abbr:"LB",Logo:"5_10_7",Color:4},"2013/2014 abbr and flag cost 500 each");
        Check(Code(Call(1,"ApiAsChangeLangReq",new(){["Lang"]=3}))==1 && Code(Call(1,"ApiAsChangeWelcomeReq",new(){["Welcome"]="hi"}))==1 && Code(Call(1,"ApiAsChangeApplyLimitReq",new(){["Power"]=1000L}))==1 &&
              Gems(1)==gems1-1500 && store.Alliance(alliance) is {Lang:3,Welcome:"hi",PowerLimit:1000},"2015/2116/2208 free settings");

        // ---- live alliance identity in existing replies ----
        var login=protocol.Frame("ApiLoginAck",new Dictionary<string,object?>{["PlayerId"]=P1,["ServerId"]=1,["AllianceId"]=0L,["OpenTime"]=0L,["Name"]="x",["Power"]=1L,["Avatar"]="1",
            ["ChatEnv"]="{}",["Civilization"]=1,["RegionId"]=1,["ChatToken"]="",["ChatBiz"]="",["Schema"]=0,["RegisterTime"]=0L,["RechargeSum"]=0d,["LastLogin"]=0L});
        Check(Decode(wire.Prepare(login,1)) is [{ApiName:"ApiLoginAck"} l] && (long)l.Fields!["AllianceId"]! ==alliance,"LoginAck.AllianceId live");
        var castle=new Dictionary<string,object?>{["Char"]=new Dictionary<string,object?>{["Id"]=P1,["Type"]=3,["Pos"]=new Dictionary<string,object?>{["X"]=1f,["Y"]=1f},["Radius"]=1f,
            ["Dir"]=new Dictionary<string,object?>{["X"]=0f,["Y"]=1f},["AllianceId"]=0L},["PlayerId"]=P1,["TownCenterLevel"]=2,["CityWallLevel"]=1,
            ["GuardTower"]=new Dictionary<string,object?>{["HP"]=1,["HPSpeed"]=0,["Interval"]=1L,["NextUpdateTime"]=0L,["Level"]=1,["TickHP"]=1},
            ["Troop"]=new Dictionary<string,object?>{["TroopId"]=0L,["PlayerId"]=P1},["Captain"]=new Dictionary<string,object?>{["PlayerId"]=P1,["PlayerName"]="x",["TroopId"]=0L},
            ["Civilization"]=1,["Durability"]=1d};
        var map=Decode(wire.Prepare(protocol.Frame("ApiEnterWorldMapAck",new Dictionary<string,object?>{["Castle"]=castle}),1),false);
        Check(map is [{ApiName:"ApiEnterWorldMapAck"}] && (long)D(D(map[0].Fields!["Castle"])["Char"])["AllianceId"]! ==alliance && (string)D(D(D(map[0].Fields!["Castle"])["Char"])["Alliance"])["Abbr"]! =="LB","EnterWorldMapAck CharInfo.AllianceId + MapAlliance");
        var otherMap=protocol.Frame("ApiEnterWorldMapAck",new Dictionary<string,object?>{["Castle"]=castle});
        Check(wire.Prepare(otherMap,2).AsSpan().SequenceEqual(otherMap),"Foreign castle stays byte-identical");
        var castleUpdate=Decode(wire.Prepare(protocol.Frame("ApiCastleUpdateNtf",new Dictionary<string,object?>{["Castle"]=castle,["Tick"]=1}),1),false);
        Check(castleUpdate is [{ApiName:"ApiCastleUpdateNtf"}] && (long)D(D(castleUpdate[0].Fields!["Castle"])["Char"])["AllianceId"]! ==alliance,
            "Own ApiCastleUpdateNtf carries the live AllianceId (fix/player-info-alliance)");
        Check(wire.Prepare(login,999_999).AsSpan().SequenceEqual(login),"Character without alliance keeps the original bytes");

        // ---- quit, invite, kick ----
        Check(Code(Call(1,"ApiAsQuitReq"))==1010,"Owner with members cannot quit (AsOwnerCantQuit)");
        Check(Code(Call(2,"ApiAsQuitReq"))==1 && store.AllianceOf(2)==0,"2005 quit");
        Check(Push(1).Any(f=>f.ApiName=="ApiAsMemberQuitNtf" && (long)f.Fields!["PlayerId"]! ==P2),"ApiAsMemberQuitNtf to remaining members");
        Check(Push(2).Any(f=>f.ApiName=="ApiChatGroupsNtf" && A(f.Fields!["Groups"]).Length==1),"Leaver loses the AS chat group");
        Check(Code(Call(1,"ApiAsInviteReq",new(){["PlayerId"]=P2}))==1 && store.InvitesFor(2).Length==1,"2035 invite");
        var invited=Push(2);
        Check(invited.Any(f=>f.ApiName=="ApiAsBeInviteNtf") && invited.Any(f=>f.ApiName=="ApiAsPlayerInviteListNtf" && A(f.Fields!["List"]).Length==1),"Invitee gets ApiAsBeInviteNtf + invite list");
        Check(Call(2,"ApiAsPlayerInviteListReq") is [{ApiName:"ApiAsPlayerInviteListAck"} il] && A(il.Fields!["List"]).Length==1,"2039 player invite list");
        Check(Code(Call(1,"ApiAsCancelInviteReq",new(){["PlayerId"]=P2}))==1 && store.InvitesFor(2).Length==0,"2036 cancel invite");
        Call(1,"ApiAsInviteReq",new(){["PlayerId"]=P2});
        Check(Code(Call(2,"ApiAsRefuseInviteReq",new(){["AllianceId"]=alliance}))==1 && store.InvitesFor(2).Length==0,"2038 refuse invite");
        Call(1,"ApiAsInviteReq",new(){["PlayerId"]=P2});
        Check(Code(Call(2,"ApiAsApplyJoinReq",new(){["AllianceId"]=alliance,["Invited"]=true}))==1 && store.AllianceOf(2)==alliance && store.InvitesFor(2).Length==0,"Invited player joins a closed alliance directly");
        Check(Code(Call(1,"ApiAsKickReq",new(){["PlayerId"]=P2}))==1 && store.AllianceOf(2)==0,"2030 kick");
        Check(Push(2).Any(f=>f.ApiName=="ApiAsMemberKickNtf" && (long)D(f.Fields!["Operator"])["PlayerId"]! ==P1),"Kicked player gets ApiAsMemberKickNtf");
        Call(1,"ApiAsOpenReq",new(){["Open"]=true});
        // Parallel applications: exactly one membership.
        var stores=Enumerable.Range(0,6).Select(_=>new LocalAllianceStore(connection,rules,clock)).ToArray();
        var parallel=stores.Select(s=>Task.Run(()=>s.Apply(2,2,alliance,false).Code)).ToArray();Task.WaitAll(parallel);foreach(var s in stores)s.Dispose();
        Check(parallel.Count(t=>t.Result==1)==1 && parallel.All(t=>t.Result is 1 or 1006) && Long("SELECT count(*) FROM local_alliance_members WHERE character_id=2")==1,"Six parallel joins of an open alliance: one membership");
        Push(1);Push(2);

        // ---- help: city upgrade ----
        var now=clock.GetUtcNow().ToUnixTimeMilliseconds();
        Sql("UPDATE buildings SET state=2,build_end_ms=$1 WHERE character_id=1 AND id='local-barracks-1'",now+3_600_000);
        var cityJob=Long("INSERT INTO native_city_upgrade_v286_jobs(account_id,character_id,building_id,type,x,y,from_level,to_level,start_ms,due_ms,duration_ms,state,rule_revision,terms,terms_sha256) SELECT 1,1,id,9,coalesce(x,0),coalesce(y,0),2,3,$1,$2,3600000,'upgrading','alliance-component-test','{}',repeat('0',64) FROM buildings WHERE character_id=1 AND id='local-barracks-1' RETURNING id",now,now+3_600_000);
        Check(Code(Call(1,"ApiAsHelpRequestReq",new(){["Type"]=1,["Id"]="local-barracks-1",["Level"]=3}))==1,"2048 help request for a running city upgrade");
        Check(Code(Call(1,"ApiAsHelpRequestReq",new(){["Type"]=1,["Id"]="local-city-wall",["Level"]=3}))==8,"Help for a building without a running job is refused");
        var own=Push(1);
        Check(own.Any(f=>f.ApiName=="ApiAsHelpListNtf" && A(f.Fields!["List"]).Length==1) && own.Any(f=>f.ApiName=="ApiAsHelpProgressNtf"),"Requester gets own ApiAsHelpListNtf + ApiAsHelpProgressNtf");
        Check(Push(2).Any(f=>f.ApiName=="ApiAsHelpCanNtf" && f.Fields!["Can"] is true && Convert.ToInt32(f.Fields!["Cnt"])==1),"Members get ApiAsHelpCanNtf");
        var helpList=Call(2,"ApiAsHelpListReq");
        var item=D(A(helpList[0].Fields!["List"])[0]);
        Check(helpList is [{ApiName:"ApiAsHelpListAck"}] && Convert.ToInt32(item["Base"])==4 && Convert.ToInt32(item["Count"])==0 && (string)item["Id"]! =="local-barracks-1","2043 help list (Base = init 4, no Alliance Center)");
        Check(Call(1,"ApiAsHelpCountReq",new(){["Type"]=1,["Id"]="local-barracks-1"}) is [{ApiName:"ApiAsHelpCountNtf"} hc] && Convert.ToInt32(hc.Fields!["MaximumCount"])==4,"8411 -> 8412");
        var helped=Call(2,"ApiAsHelpDoReq",new(){["KeyList"]=new List<object?>(),["IsAuto"]=false});
        Check(helped is [{ApiName:"ApiAsHelpDoAck"}] && Len(helped[0],"List")==0 && Convert.ToInt32(helped[0].Fields!["HelpCnt"])==1,"2045 help all -> ApiAsHelpDoAck");
        Check(Long("SELECT build_end_ms FROM buildings WHERE character_id=1 AND id='local-barracks-1'")==now+3_600_000-60_000 &&
              Long("SELECT count(*) FROM native_city_upgrade_v286_outbox WHERE job_id=$1 AND kind LIKE 'help:%'",cityJob)==1,"Help shortens the upgrade by max(60 s, 1 %) with a help outbox event");
        using(var db=data.OpenConnection())Check(LocalHelpEffects.Reduction(db,null,LocalHelpEffects.City,cityJob)==60_000,"Central help effect recorded");
        Call(1,"ApiAsHelpDoReq",new(){["KeyList"]=new List<object?>{(string)item["Key"]!}});
        Check(Long("SELECT help_count FROM local_alliance_help_requests WHERE job_id=$1",cityJob)==1,"Own request cannot be self-helped");
        Call(2,"ApiAsHelpDoReq",new(){["KeyList"]=new List<object?>{(string)item["Key"]!}});
        Check(Long("SELECT help_count FROM local_alliance_help_requests WHERE job_id=$1",cityJob)==1,"One help per member and request");
        Check(Push(1).Any(f=>f.ApiName=="ApiAsHelpProgressNtf" && A(f.Fields!["Items"]).Any(i=>Convert.ToInt32(D(i)["HelpCnt"])==1 && Convert.ToInt32(D(i)["HelpMax"])==4)),"Requester gets ApiAsHelpProgressNtf 1/4");
        using(var db=data.OpenConnection())Check(LocalHelpEffects.HelpedDue(db,LocalHelpEffects.City,now+3_600_000-60_000).Any(x=>x.Id==cityJob) &&
              !LocalHelpEffects.HelpedDue(db,LocalHelpEffects.City,now+3_600_000-60_001).Any(x=>x.Id==cityJob),"Helped deadline is due exactly at due-help");

        // ---- help: research (durable job) ----
        var revision=(string)Sql("SELECT revision FROM game_rule_snapshots ORDER BY revision LIMIT 1")!;
        Sql("INSERT INTO technique_states(character_id,technique_id,type,native_schema,level,state,updated_ms) VALUES(1,'9901',9901,0,0,2,$1)",now);
        var research=Long("INSERT INTO technique_researches(character_id,technique_id,type,native_schema,from_level,to_level,rule_row_id,started_ms,due_ms,cost_ms,rule_revision) VALUES(1,'9901',9901,0,0,1,1,$1,$2,600000,$3) RETURNING id",now,now+600_000,revision);
        Sql("INSERT INTO durable_jobs(character_id,job_key,kind,due_ms,rule_revision,payload) VALUES(1,'technique:9901','technique_upgrade',$1,$2,jsonb_build_object('researchId',$3::bigint,'techniqueId','9901','type',9901))",now+600_000,revision,research);
        Check(Code(Call(1,"ApiAsHelpRequestReq",new(){["Type"]=3,["Id"]="9901",["Level"]=1}))==1,"2048 help request for a running research");
        Call(2,"ApiAsHelpDoReq",new(){["KeyList"]=new List<object?>()});
        Check(Long("SELECT due_ms FROM technique_researches WHERE id=$1",research)==now+540_000 && Long("SELECT cost_ms FROM technique_researches WHERE id=$1",research)==540_000 &&
              Long("SELECT due_ms FROM durable_jobs WHERE character_id=1 AND job_key='technique:9901' AND completed_ms IS NULL")==now+540_000,"Research help moves due/cost and the durable job together");
        using(var db=data.OpenConnection())Check(540_000+LocalHelpEffects.Reduction(db,null,LocalHelpEffects.Research,research)==600_000,"cost + help = captured original cost (Finish check)");
        Check(Push(1).Any(f=>f.ApiName=="ApiTechniqueNodeNtf" && (string)f.Fields!["Id"]! =="9901" && Convert.ToInt64(f.Fields!["LeftTime"])==540_000),"Requester gets ApiTechniqueNodeNtf with the new LeftTime");

        // ---- help: new construction ----
        Sql("INSERT INTO buildings(character_id,id,kind,level,x,y,state,build_end_ms,native_schema) VALUES(1,'component-alliance-hospital','14',0,-30,-30,3,$1,0)",now+120_000);
        var construction=Long("INSERT INTO native_construction_v231_jobs(account_id,character_id,building_id,type,x,y,start_ms,due_ms,duration_ms,state,rule_revision,terms,terms_sha256) VALUES(1,1,'component-alliance-hospital',14,-30,-30,$1,$2,120000,'building','alliance-component-test','{}',repeat('0',64)) RETURNING id",now,now+120_000);
        Check(Code(Call(1,"ApiAsHelpRequestReq",new(){["Type"]=1,["Id"]="component-alliance-hospital",["Level"]=1}))==1,"2048 help request for a new construction");
        Call(2,"ApiAsHelpDoReq",new(){["KeyList"]=new List<object?>()});
        Check(Long("SELECT build_end_ms FROM buildings WHERE character_id=1 AND id='component-alliance-hospital'")==now+60_000 &&
              Long("SELECT count(*) FROM native_construction_v231_outbox WHERE job_id=$1 AND kind LIKE 'help:%'",construction)==1,"Construction help (min 60 s of 120 s) with widened outbox kind");
        // ---- help: Farm construction (own resource store, 2 s original build time) ----
        if(Sql("SELECT to_regclass('public.native_resource_build_v319_jobs') IS NOT NULL") is not true)Console.WriteLine("SKIPPED resource help: no resource build table on this clone");
        else
        {
            Sql("INSERT INTO buildings(character_id,id,kind,level,x,y,state,build_end_ms,native_schema) VALUES(1,'component-alliance-farm','2',0,-34,-34,3,$1,0)",now+2_000);
            var farm=Long("INSERT INTO native_resource_build_v319_jobs(account_id,character_id,building_id,type,x,y,start_ms,due_ms,duration_ms,state,rule_revision,terms,terms_sha256) VALUES(1,1,'component-alliance-farm',2,-34,-34,$1,$2,2000,'building','alliance-component-test','{}',repeat('0',64)) RETURNING id",now,now+2_000);
            Check(Code(Call(1,"ApiAsHelpRequestReq",new(){["Type"]=1,["Id"]="component-alliance-farm",["Level"]=1,["SubType"]=2}))==1,"2048 help request for a Farm under construction");
            Call(2,"ApiAsHelpDoReq",new(){["KeyList"]=new List<object?>()});
            Check(Long("SELECT build_end_ms FROM buildings WHERE character_id=1 AND id='component-alliance-farm'")==now &&
                  Long("SELECT count(*) FROM native_resource_build_v319_outbox WHERE job_id=$1 AND kind LIKE 'help:%'",farm)==1,"Farm help is capped by the remaining 2 s, with a help outbox event");
            using(var db=data.OpenConnection())Check(LocalHelpEffects.HelpedDue(db,LocalHelpEffects.Resource,now).Any(x=>x.Id==farm) &&
                  Long("SELECT due_ms FROM native_resource_build_v319_jobs WHERE id=$1",farm)==now+2_000,"Helped Farm is due at once; the captured due_ms stays");
        }

        // ---- help: healing (type 4, target = hospital building id) ----
        using(var db=data.OpenConnection())using(var tx=db.BeginTransaction()){LocalHospitalStore.Install(db,tx);tx.Commit();}
        var healing=Long("INSERT INTO local_healing_jobs(account_id,character_id,building_id,units,unit_total,food,wood,stone,gold,gems,start_ms,due_ms,total_ms,state,rule_revision,rule_json) VALUES(1,1,'component-alliance-healing','[{\"UnitId\":1,\"Count\":1}]',1,0,0,0,0,0,$1,$2,600000,'queued','alliance-component-test','{}') RETURNING id",now,now+600_000);
        Check(Code(Call(1,"ApiAsHelpRequestReq",new(){["Type"]=4,["Id"]="local-city-wall",["Level"]=0}))==8,"Healing help for another building is refused");
        Check(Code(Call(1,"ApiAsHelpRequestReq",new(){["Type"]=4,["Id"]="component-alliance-healing",["Level"]=0}))==1,"2048 help request (type 4) for a running healing");
        Call(2,"ApiAsHelpDoReq",new(){["KeyList"]=new List<object?>()});
        Check(Long("SELECT due_ms FROM local_healing_jobs WHERE id=$1",healing)==now+540_000 &&
              Long("SELECT count(*) FROM local_hospital_events WHERE job_id=$1 AND kind='help'",healing)==1,"Healing help shortens due_ms by 60 s and records a hospital event (status push)");
        Sql("UPDATE local_healing_jobs SET state='cancelled',finished_ms=$2 WHERE id=$1",healing,now);
        Check(store.OwnRequests(1).All(r=>r.JobId!=healing),"A cancelled healing closes its request");

        // A completed job closes its request.
        Sql("UPDATE native_city_upgrade_v286_jobs SET state='completed',completed_ms=$2 WHERE id=$1",cityJob,now);
        Check(store.OwnRequests(1).All(r=>r.JobId!=cityJob) && Long("SELECT count(*) FROM local_alliance_help_requests WHERE job_id=$1 AND closed_ms IS NOT NULL",cityJob)==1,"Requests of finished jobs are closed");
        clock.Now=t0.AddMinutes(30);
        Check(Code(Call(1,"ApiAsHelpRequestReq",new(){["Type"]=1,["Id"]="component-alliance-hospital",["Level"]=1}))==8,"No help for an already due job");

        // ---- chat ----
        LocalAllianceOnline.Enter(2);
        var said=Call(1,"ApiChatReq",new(){["Content"]="hello kingdom"});
        Check(said is [{ApiName:"ApiChatNtf"}] && (string)D(said[0].Fields!["Info"])["Content"]! =="hello kingdom" && (long)D(said[0].Fields!["Info"])["AllianceId"]! ==alliance,"8011 -> own ApiChatNtf");
        Check(Push(2).Any(f=>f.ApiName=="ApiChatNtf" && (long)D(f.Fields!["Info"])["PlayerId"]! ==P1),"Online kingdom member gets 8012");
        Check(Call(2,"ApiChatRoomReq") is [{ApiName:"ApiChatRoomAck"} room] && A(room.Fields!["List"]).Length==1,"8013 -> 8014 history");
        Check(Code(Call(1,"ApiChatReq",new(){["Content"]=new string('x',151)}))==4 && Code(Call(1,"ApiChatReq",new(){["Content"]=" "}))==4,"Too long/empty chat refused");
        LocalAllianceOnline.Leave(2);
        Check(Decode(wire.LoginBootstrap(1)) is var boot && boot.Any(f=>f.ApiName=="ApiChatGroupsNtf") && boot.Any(f=>f.ApiName=="ApiAsHelpCanNtf"),"Login bootstrap: chat groups + help indicators");

        // ---- restart persistence and disband ----
        store.Dispose();store=new LocalAllianceStore(connection,rules,clock);wire=new LocalAllianceWire(protocol,store);
        Check(store.Alliance(alliance) is {Name:"Local Beta",Abbr:"LB",Open:true} && store.Members(alliance).Length==2,"State survives a store restart");
        Check(Code(Call(1,"ApiAsDisbandReq"))==1 && store.AllianceOf(1)==0 && store.AllianceOf(2)==0 && store.Alliance(alliance) is null,"2002 disband removes all members");
        Check(Push(2).Any(f=>f.ApiName=="ApiAsDisbandNtf" && (long)f.Fields!["AllianceId"]! ==alliance),"Members get ApiAsDisbandNtf");
        Check(Long("SELECT count(*) FROM local_alliance_help_requests WHERE alliance_id=$1 AND closed_ms IS NULL",alliance)==0,"Disband closes open help requests");
        var again=Call(2,"ApiAsCreateReq",new(){["Name"]="Local Beta",["Abbr"]="LB",["Logo"]="1",["Open"]=true});
        Check(again.Any(f=>f.ApiName=="ApiAsCreateAck"),"Name/abbr of a disbanded alliance can be reused");
        Check(Code(Call(2,"ApiAsQuitReq"))==1 && store.AllianceOf(2)==0,"Sole owner quitting disbands (own rule)");
        // Fixture cleanup: no directly inserted job may stay active for the job stores.
        foreach(var sql in FixtureCleanup)Sql(sql);
        Check(Long("SELECT count(*) FROM native_construction_v231_jobs WHERE rule_revision='alliance-component-test'")==0,"Fixture jobs removed");
        store.Dispose();
        // Real job stores with the recovered original inputs (same switches as Test-LocalResearch).
        if(Environment.GetEnvironmentVariable("ROK_PROTOCOL_RECOVERY_OBSERVATION") is {Length:>0})RunStores(connection,rules,schemaPath,Check);
        else Console.WriteLine("SKIPPED real job store integration (recovered inputs not configured)");
        Console.WriteLine($"LOCAL_ALLIANCE_COMPONENT_CHECKS_PASSED={count}");
    }

    // Character 2 requests, character 1 helps: real CityUpgradeStore, ConstructionStore and
    // ResearchTaskStore/DurableTaskStore complete at the helped deadline.
    private static void RunStores(string connection,LocalAllianceRules rules,string schemaPath,Action<bool,string> check)
    {
        static string Env(string name)=>Environment.GetEnvironmentVariable(name) is {Length:>0} v?v:throw new InvalidDataException("Missing "+name);
        var clientRoot=Env("ROK_RETAINED_CLIENT_ROOT");
        var input=Rok.ProtocolInputs.VerifiedNativeProtocolInput.Load(schemaPath,Env("ROK_PROTOCOL_RECOVERY_OBSERVATION"),clientRoot);
        var ruleInput=Rok.ProtocolInputs.VerifiedNativeRuleInput.Load(input,clientRoot,Env("ROK_CONSTRUCTION_CATALOG"),Env("ROK_GAME_RULES_PATH"),Env("ROK_BUILDING_RULES_PATH"));
        var recovered=new RecoveredNativeRules(ruleInput);
        var technique=NativeTechniqueResearch.FromConfiguration(Env("ROK_RECOVERY_RULE_EXTENSIONS"),ruleInput)??throw new InvalidDataException("Technique rules absent");
        using(var setup=new DurableTaskStore(connection))setup.Initialize(technique);
        var clock=new ManualClock(DateTimeOffset.UtcNow);
        using var data=NpgsqlDataSource.Create(connection);
        object? Sql(string sql,params object?[] values){using var db=data.OpenConnection();using var c=new NpgsqlCommand(sql,db);foreach(var v in values)c.Parameters.AddWithValue(v??DBNull.Value);return c.ExecuteScalar();}
        using var upgrades=new Rok.CityUpgradeV286.CityUpgradeStore(connection,recovered.CityUpgrades,(_,_,_,_,_)=>{},clock);
        using var construction=new Rok.ConstructionV231.ConstructionStore(connection,recovered.Construction,(_,_,_,_,_)=>{},clock);
        using var research=new ResearchTaskStore(connection,technique,clock);
        using var store=new LocalAllianceStore(connection,rules,clock);
        Sql("UPDATE resources SET amount=100000 WHERE character_id=1 AND kind='gems'");
        // Jobs left by an interrupted earlier run complete first (one build queue, one research slot).
        var start=clock.Now;clock.Now=start.AddDays(60);
        upgrades.AdvanceDue();construction.AdvanceDue();
        using(var tasks=new DurableTaskStore(connection))tasks.AdvanceDue(clock.Now.ToUnixTimeMilliseconds());
        clock.Now=start;
        var alliance=store.Create(1,1,"Store Check","SC","1",1,"",true,1,0).AllianceId;
        check(alliance>0 && store.Apply(2,2,alliance,false).Code==1,"Integration alliance: 1 owner, 2 member");
        long Reduction(long duration,long remaining)=>Math.Min(remaining,Math.Max(60_000,duration/100));

        // City upgrade (CityUpgradeStore without speedups).
        Rok.CityUpgradeV286.CityUpgradeResult? up=null;
        var ids=new List<string>();
        using(var db=data.OpenConnection())using(var c=new NpgsqlCommand("SELECT id FROM buildings WHERE character_id=2 AND state=1 ORDER BY level,id",db))using(var r=c.ExecuteReader())while(r.Read())ids.Add(r.GetString(0));
        foreach(var id in ids){var attempt=upgrades.Begin(2,2,id,false,false);if(attempt.Success){up=attempt;break;}}
        check(up is {Success:true},"Character 2 starts a real city upgrade ("+up?.Job?.Building+")");
        var job=up!.Job!;var cursor=upgrades.Delivery(2,2,0,true).Cursor;
        var wireId=job.Building=="1"?"local-town-center":job.Building;
        check(store.RequestHelp(2,2,1,wireId,job.ToLevel,0)==1 && store.Help(1,1,[]).Helped==1,"Help request + help on the real upgrade");
        var helped=checked(job.Due-Reduction(job.Duration,job.Due-clock.GetUtcNow().ToUnixTimeMilliseconds()));
        var delivered=upgrades.Delivery(2,2,cursor);
        check(delivered.Jobs.Any(j=>j.Id==job.Id && j.Deadline==helped),"CityUpgradeStore delivers the helped deadline (EffectiveDue)");
        clock.Now=DateTimeOffset.FromUnixTimeMilliseconds(helped-1);
        check(upgrades.AdvanceDue()==0,"No completion before the helped deadline");
        clock.Now=DateTimeOffset.FromUnixTimeMilliseconds(helped);
        check(upgrades.AdvanceDue()==1 && Sql("SELECT level FROM buildings WHERE character_id=2 AND id=$1",job.Building) is int level && level==job.ToLevel,"Upgrade completes at the helped deadline");
        check(store.OwnRequests(2).Length==0,"Request closes with the finished job");

        // New construction.
        Rok.ConstructionV231.ConstructionResult? built=null;var reasons=new List<string>();
        foreach(var type in new[]{4,5,15,8,19,21,2,3,10,11,12,14,16,18,20,28})
        {
            var reason="";
            for(var x=-22;x<=20 && built is null;x++)
            {
                for(var y=-22;y<=20 && built is null;y++)
                {
                    var attempt=construction.Begin(2,2,type,x,y,false,false);reason=attempt.Reason;
                    // A replayed earlier (completed) construction at the same place is not a new job.
                    if(attempt.Success && !attempt.Replayed)built=attempt;
                    else if(attempt.Reason is not ("occupied-building-position" or "invalid-building-position" or "construction-intent-no-longer-current" or "same-owned-intent"))break;
                }
                if(reason is not ("occupied-building-position" or "invalid-building-position" or "construction-intent-no-longer-current" or "same-owned-intent" or "construction-started"))break;
            }
            reasons.Add(type+":"+reason);
            if(built is not null)break;
        }
        if(built is null && reasons.All(r=>r.EndsWith(":building-count-limit",StringComparison.Ordinal) || r.EndsWith(":unverified-construction-variant",StringComparison.Ordinal)))
            Console.WriteLine("SKIPPED construction integration: character 2 has no free building slot on this reused clone (use a fresh clone)");
        else ConstructionIntegration();
        void ConstructionIntegration()
        {
        check(built is {Success:true},"Character 2 starts a real construction (type "+built?.Job?.Type+"; "+string.Join(",",reasons)+")");
        var cjob=built!.Job!;var ccursor=construction.Delivery(2,2,0,true).Cursor;
        var requested=store.RequestHelp(2,2,1,cjob.Building,1,0);var given=store.Help(1,1,[]);
        check(requested==1 && given.Helped==1,"Help on the real construction (request "+requested+", helped "+given.Helped+", due in "+(cjob.Due-clock.GetUtcNow().ToUnixTimeMilliseconds())+" ms)");
        var chelped=checked(cjob.Due-Reduction(cjob.Duration,cjob.Due-clock.GetUtcNow().ToUnixTimeMilliseconds()));
        check(construction.Delivery(2,2,ccursor).Jobs.Any(j=>j.Id==cjob.Id && j.Due==chelped),"ConstructionStore delivers the helped deadline");
        clock.Now=DateTimeOffset.FromUnixTimeMilliseconds(chelped-1);
        check(construction.AdvanceDue()==0,"No construction completion before the helped deadline");
        clock.Now=DateTimeOffset.FromUnixTimeMilliseconds(chelped);
        check(construction.AdvanceDue()==1 && Sql("SELECT state FROM buildings WHERE character_id=2 AND id=$1",cjob.Building) is int state && state==1,"Construction completes at the helped deadline");
        }

        // Farm/Sawmill build (own resource store, 2 s original build time).
        using(var resources=new Rok.ResourceBuildingsV346.ResourceBuildingStore(connection,recovered.ResourceBuildings,(_,_,_,_,_)=>{},clock))
        {
            resources.AdvanceDue();
            Rok.ResourceBuildingsV346.ResourceBuildingResult? farm=null;var farmReasons=new List<string>();
            foreach(var type in new[]{2,3})
            {
                var reason="";
                for(var x=-22;x<=20 && farm is null && reason is "" or "occupied-building-position" or "invalid-building-position";x++)
                    for(var y=-22;y<=20 && farm is null;y++)
                    {
                        var attempt=resources.Begin(2,2,type,x,y,false,false);reason=attempt.Reason;
                        if(attempt.Success && !attempt.Replayed)farm=attempt;
                        else if(reason is not ("occupied-building-position" or "invalid-building-position"))break;
                    }
                farmReasons.Add(type+":"+reason);
                if(farm is not null)break;
            }
            if(farm is null)Console.WriteLine("SKIPPED resource integration: character 2 cannot start a Farm/Sawmill ("+string.Join(",",farmReasons)+")");
            else
            {
                var fjob=farm.Job!;var fcursor=resources.Delivery(2,2,0,true).Cursor;
                check(resources.AdvanceDue()==0,"Farm/Sawmill not due before its 2 s");
                check(store.RequestHelp(2,2,1,fjob.Building,1,fjob.Type)==1 && store.Help(1,1,[]).Helped==1,"Help on the real Farm/Sawmill build (type "+fjob.Type+")");
                var now2=clock.GetUtcNow().ToUnixTimeMilliseconds();
                check(resources.Delivery(2,2,fcursor).Jobs.Any(j=>j.Id==fjob.Id && j.Due==now2),"ResourceBuildingStore delivers the helped deadline");
                check(resources.AdvanceDue()==1 && Sql("SELECT state FROM buildings WHERE character_id=2 AND id=$1",fjob.Building) is int fstate && fstate==1,"Farm/Sawmill completes at the helped deadline");
                check(store.OwnRequests(2).All(r=>r.JobId!=fjob.Id),"Request closes with the finished Farm/Sawmill");
            }
        }

        // Research (durable job).
        Rok.Persistence.ResearchStartResult? started=null;
        // Pre-existing limitation outside this feature: durable_jobs(character_id,job_key) is unique, so a
        // technique that was researched once cannot start its next level; use a never-researched type.
        foreach(var type in technique.Techniques!.Rows.Select(r=>r.Type).Distinct().Order())
        {
            if(Sql("SELECT EXISTS(SELECT 1 FROM durable_jobs WHERE character_id=2 AND job_key=$1)","technique:"+type.ToString(System.Globalization.CultureInfo.InvariantCulture)) is true)continue;
            var attempt=research.Start(2,2,type.ToString(System.Globalization.CultureInfo.InvariantCulture));if(attempt.Success){started=attempt;break;}if(attempt.Code=="research_queue_full")break;}
        check(started is {Success:true},"Character 2 starts a real research ("+started?.Research?.TechniqueId+")");
        var rjob=started!.Research!;
        check(store.RequestHelp(2,2,3,rjob.TechniqueId,rjob.ToLevel,0)==1 && store.Help(1,1,[]).Helped==1,"Help on the real research");
        var rhelped=checked(rjob.DueMs-Reduction(rjob.CostMs,rjob.DueMs-clock.GetUtcNow().ToUnixTimeMilliseconds()));
        check(research.Read(2,2).Single(n=>n.Id==rjob.TechniqueId).LeftTime==rhelped-clock.GetUtcNow().ToUnixTimeMilliseconds(),"Research node shows the helped remaining time");
        using(var tasks=new DurableTaskStore(connection))
        {
            check(tasks.AdvanceDue(rhelped-1)==0,"No research completion before the helped deadline");
            check(tasks.AdvanceDue(rhelped)==1,"Research completes at the helped deadline (Finish accepts cost+help)");
        }
        check(Sql("SELECT level FROM technique_states WHERE character_id=2 AND technique_id=$1",rjob.TechniqueId) is int tl && tl==rjob.ToLevel,"Technique level stored");
        check(store.Disband(1,1,alliance).Code==1,"Integration alliance disbanded");
    }

    private sealed class ManualClock(DateTimeOffset start):TimeProvider
    {
        public DateTimeOffset Now=start;
        public override DateTimeOffset GetUtcNow()=>Now;
    }

    // Every produced frame must carry all fields the original descriptor marks required.
    internal sealed class RequiredFields
    {
        private readonly Dictionary<string,(string Name,string Type,bool Required,bool Repeated)[]> _messages=new(StringComparer.Ordinal);
        private readonly Dictionary<string,string> _apis=new(StringComparer.Ordinal);
        public RequiredFields(string schemaPath)
        {
            using var doc=JsonDocument.Parse(File.ReadAllBytes(schemaPath));
            foreach(var m in doc.RootElement.GetProperty("messages").EnumerateObject())
                _messages[m.Name]=m.Value.EnumerateArray().Select(f=>(f.GetProperty("name").GetString()!,f.GetProperty("type").GetString()!,
                    f.GetProperty("label").GetString()=="required",f.GetProperty("label").GetString()=="repeated")).ToArray();
            foreach(var a in doc.RootElement.GetProperty("apiMessages").EnumerateObject())_apis[a.Name]=a.Value.GetString()!;
        }
        public void Verify(VersionedProtocolAdapter protocol,VersionedProtocolAdapter.GatewayFrame frame)
        {
            if(frame.ApiName is null || !_apis.TryGetValue(frame.ApiName,out var message))throw new InvalidDataException("Unknown frame");
            Check(message,frame.Fields??new Dictionary<string,object?>(),frame.ApiName);
        }
        private void Check(string message,IReadOnlyDictionary<string,object?> values,string path)
        {
            if(!_messages.TryGetValue(message,out var fields))return;
            foreach(var f in fields)
            {
                var present=values.TryGetValue(f.Name,out var v) && v is not null;
                if(f.Required && !present)throw new InvalidDataException("Required field missing: "+path+"."+f.Name);
                if(!present || !f.Type.StartsWith('.'))continue;
                foreach(var nested in f.Repeated?((IEnumerable)v!).Cast<object?>():[v])
                    if(nested is IReadOnlyDictionary<string,object?> d)Check(f.Type[1..],d,path+"."+f.Name);
            }
        }
    }
}
