using System.Text.Json;
using System.Text.RegularExpressions;

// Own rule local-alliance-v1 (docs/local-rules/alliance.md), switched by the
// "alliance" section of config/local-game-rules.json (ROK_LOCAL_GAME_RULES).
public sealed record LocalAllianceSettings(string Revision,bool HelpEnabled,int HelpPercent,int HelpMinimumSeconds,
    bool ChatEnabled,int ChatMaxLength,int ChatRoomHistory)
{
    // Own rule local-alliance-ext-v1 (technique, warehouse, gifts, alliance mail); null = previous behaviour.
    public LocalAllianceExtSettings? Ext { get; init; }
    // Own rule local-alliance-territory-v1 (fortress, flags, territory); null = previous behaviour.
    public LocalAllianceTerritorySettings? Territory { get; init; }
    // Own rule local-alliance-v3 (marks, shop, social panels; docs/local-rules/alliance-social.md); null = previous behaviour.
    public LocalAllianceSocialSettings? Social { get; init; }
    // gdconst key of the creation price. The client shows Alliance_Create_Gem_Gray
    // while its switch crealliancegemup is on; the server must charge the shown price.
    public string CreateGemsConstant { get; init; }="Alliance_Create_Gem";
    // Own rule (docs/local-rules/alliance.md, "Allianzmacht live"): interval of the per-session
    // alliance power watch in ms; 0 = off (previous behaviour, power only on the client's own requests).
    public int PowerRefreshMs { get; init; }
    // Own rule local-alliance-member-cap-v1 (docs/local-rules/alliance-member-cap.md): the member cap grows like the
    // client's AllianceHandler.GetMemberMaxCnt breakdown; null = previous behaviour (fixed Alliance_Player_Limit).
    public string? MemberCapRevision { get; init; }
    private static string? MemberCap(JsonElement a)
    {
        if(!a.TryGetProperty("memberCap",out var m) || !m.GetProperty("enabled").GetBoolean())return null;
        var revision=m.TryGetProperty("revision",out var r)?r.GetString()??"":"local-alliance-member-cap-v1";
        if(!Regex.IsMatch(revision,"^local-alliance-member-cap-v[0-9]{1,4}$"))throw new InvalidDataException("Alliance member cap revision must be local-alliance-member-cap-v<n>");
        return revision;
    }
    private static int PowerRefresh(JsonElement a)
    {
        if(!a.TryGetProperty("powerRefresh",out var p) || !p.GetProperty("enabled").GetBoolean())return 0;
        var interval=p.GetProperty("intervalMs").GetInt32();
        if(interval is <500 or >60000)throw new InvalidDataException("Alliance power refresh interval out of range (500..60000 ms)");
        return interval;
    }
    public static LocalAllianceSettings? Load(JsonElement root)
    {
        if(!root.TryGetProperty("alliance",out var a) || !a.GetProperty("enabled").GetBoolean())return null;
        var revision=a.GetProperty("revision").GetString()??"";
        if(!Regex.IsMatch(revision,"^local-alliance-v[0-9]{1,4}$"))throw new InvalidDataException("Local alliance revision must be local-alliance-v<n>");
        var help=a.GetProperty("help");var chat=a.GetProperty("chat");
        var percent=help.GetProperty("percentOfDuration").GetInt32();var minimum=help.GetProperty("minimumSeconds").GetInt32();
        var length=chat.GetProperty("maxLength").GetInt32();var history=chat.GetProperty("roomHistory").GetInt32();
        if(percent is <0 or >100 || minimum is <0 or >86400 || percent==0 && minimum==0)throw new InvalidDataException("Alliance help reduction out of range");
        if(length is <1 or >1000 || history is <0 or >500)throw new InvalidDataException("Alliance chat limits out of range");
        var ext=LocalAllianceExtSettings.Load(a);var territory=LocalAllianceTerritorySettings.Load(a);
        if(territory is not null && ext is not {Warehouse:true})throw new InvalidDataException("Alliance territory needs the alliance warehouse (building costs)");
        var social=LocalAllianceSocialSettings.Load(a);
        if(social is {Shop:true} && ext is not {Warehouse:true})throw new InvalidDataException("Alliance shop needs the alliance warehouse (fund)");
        return new(revision,help.GetProperty("enabled").GetBoolean(),percent,minimum,chat.GetProperty("enabled").GetBoolean(),length,history){Ext=ext,Territory=territory,Social=social,PowerRefreshMs=PowerRefresh(a),MemberCapRevision=MemberCap(a),
            CreateGemsConstant=a.TryGetProperty("createGemsConstant",out var k) && k.GetString() is "Alliance_Create_Gem" or "Alliance_Create_Gem_Gray"?k.GetString()!:"Alliance_Create_Gem"};
    }
}

// Member cap of one alliance and its parts (client order of LC_ALLIANCE_PROFILE_NUMBEROFMEMBER_INFO: total, base, center, flags, technique).
public sealed record LocalAllianceMemberCap(int Total,int Base,int Center,int Flags,int Technique);

// Original table values (gdconst_const, alliancelevel_AllianceLevel,
// buildingfunction_alliancecenter, alliance_official_player,
// alliance_official_privilege) plus the switched own settings.
public sealed class LocalAllianceRules
{
    // alliance_official_player.ID == .AlPermission values of this client.
    public const int ChangeGrade=4,Kick=5,Invite=6,Approve=7,ChangeSetting=12,EditFlag=14,ChangeTitle=15,EditName=17,Disband=18,ChangeInteriorTitle=31;
    public const int Owner=6,Officer=5;
    public LocalAllianceSettings Settings { get; }
    public long CreateGems { get; }
    public long ChangeNameGems { get; }
    public long ChangeAbbrGems { get; }
    public long ChangeFlagGems { get; }
    public int MemberLimit { get; }
    public int InitHelpCount { get; }
    public int InviteDailyLimit { get; }
    public int DailyHelpLimit { get; }
    // alliancegift_AllianceGift level 1 (empty gift panel of a new alliance).
    public int GiftLevelMax { get; }
    public int GiftBoxMax { get; }
    private readonly Dictionary<int,int> _centerHelp;
    private readonly Dictionary<int,(int Privilege,Dictionary<string,bool> Columns)> _functions;
    private readonly Dictionary<(int Grade,int Title),int> _roles;
    public IReadOnlyDictionary<int,int> PrivilegeMasks { get; }
    // Original tables of local-alliance-ext-v1; null when the extension is off.
    public LocalAllianceExtRules? Ext { get; private init; }
    // Original tables of local-alliance-territory-v1; null when the territory is off.
    public LocalAllianceTerritoryRules? Territory { get; private init; }
    // Original tables of local-alliance-v3 social panels; null when off.
    public LocalAllianceSocialRules? Social { get; private init; }
    public const int Research=11;

    private LocalAllianceRules(LocalAllianceSettings settings,Dictionary<string,long> constants,int members,Dictionary<int,int> center,
        Dictionary<int,(int Privilege,Dictionary<string,bool> Columns)> functions,Dictionary<int,int> masks,Dictionary<(int Grade,int Title),int> roles)
    {
        Settings=settings;
        long C(string key)=>constants.TryGetValue(key,out var v)?v:throw new InvalidDataException("Original gdconst "+key+" absent");
        CreateGems=C(settings.CreateGemsConstant);ChangeNameGems=C("Alliance_Change_Name_Cost");ChangeAbbrGems=C("Alliance_Change_SubName_Cost");
        ChangeFlagGems=C("Alliance_Change_Flag_Cost");InitHelpCount=checked((int)C("Alliance_InitHelpCnt"));
        InviteDailyLimit=checked((int)C("Alliance_Invite_Daily_Limit"));DailyHelpLimit=checked((int)C("Alliance_Help_Fund_Limit"));
        GiftLevelMax=checked((int)C("Alliance_Gift_Level1_Max"));GiftBoxMax=checked((int)C("Alliance_Gift_Box1_Max"));
        if(C("Alliance_Player_Limit")!=members)throw new InvalidDataException("Alliance member limits of gdconst and alliancelevel differ");
        MemberLimit=members;_centerHelp=center;_functions=functions;PrivilegeMasks=masks;_roles=roles;
        if(CreateGems<0 || members<1 || InitHelpCount<1 || center.Count==0)throw new InvalidDataException("Unexpected original alliance constants");
    }

    // local-alliance-member-cap-v1. Client 1.1.12.20 AllianceData (ls.dat): MemberBaseCnt 50 (= Alliance_Player_Limit = alliancelevel
    // Player), CenterAddMember 5, AddMemberNeedFlagNum 10; AllianceHandler.GetMemberMaxCnt returns member_max and its parts
    // (fortress + sub fortress) * CenterAddMember, floor(flags / AddMemberNeedFlagNum), BuffHandler.GetBuffValueById(14001),
    // shown by LC_ALLIANCE_PROFILE_NUMBEROFMEMBER_INFO. 14001 = alliancetechnique BuffType of R22 (202) and R36 (217).
    public const int CenterAddMember=5,AddMemberNeedFlagNum=10,MemberCapBuff=14001;
    public bool MemberCapGrows=>Settings.MemberCapRevision is not null;
    public LocalAllianceMemberCap MemberCapOf(int fortresses,int flags,double techniqueBuff)
    {
        if(!MemberCapGrows)return new(MemberLimit,MemberLimit,0,0,0);
        if(fortresses<0 || flags<0 || !double.IsFinite(techniqueBuff) || techniqueBuff<0)throw new ArgumentOutOfRangeException(nameof(fortresses),"Negative member cap parts");
        var center=checked(fortresses*CenterAddMember);var flag=flags/AddMemberNeedFlagNum;var technique=(int)Math.Floor(techniqueBuff+1e-9);
        return new(checked(MemberLimit+center+flag+technique),MemberLimit,center,flag,technique);
    }

    // Help count of a request: the requester's Alliance Center level, else the initial count.
    public int HelpCount(int centerLevel)=>centerLevel>0 && _centerHelp.TryGetValue(centerLevel,out var count)?count:InitHelpCount;

    // Rank 1..4 = grade, 5 = Lv4 officer with title 1..4, 6 = owner (hierarchy for kick/grade changes).
    public static int Rank(int grade,int title)=>grade==Owner?6:grade==4 && title is >=1 and <=4?Officer:grade;
    // Client rule AllianceHandler.CheckOfficerFunctionPermission (1.1.12.20): a row with Privilege > 0 is granted by that
    // category of the member's role mask (alliance_official_privilege_role, per-alliance masks when given, else the table
    // defaults); a row with Privilege 0 by its column R1..R4, R4C/R4W/R4S/R4E for Lv4 titles 1..4, R6 for the owner.
    public bool Allowed(int function,int grade,int title,IReadOnlyDictionary<int,int>? masks=null)
    {
        if(!_functions.TryGetValue(function,out var row))return false;
        if(row.Privilege>0)
            return _roles.TryGetValue((grade,grade==Owner?0:title),out var role) && (masks??PrivilegeMasks).TryGetValue(role,out var mask) && (mask>>(row.Privilege-1)&1)==1;
        var column=grade switch{Owner=>"R6",5=>"R5",4=>title switch{1=>"R4C",2=>"R4W",3=>"R4S",4=>"R4E",_=>"R4"},>=1 and <=3=>"R"+grade,_=>""};
        return row.Columns.TryGetValue(column,out var on) && on;
    }

    public static LocalAllianceRules FromTables(Func<string,IEnumerable<Dictionary<string,JsonElement>>> table,LocalAllianceSettings settings)
    {
        var constants=new Dictionary<string,long>(StringComparer.Ordinal);
        foreach(var row in table("gdconst_const"))
            if(row["Key"].GetString() is {} key && key.StartsWith("Alliance_",StringComparison.Ordinal) && row["ZoneX"].GetString()=="all" && row["Value"].ValueKind==JsonValueKind.Number)
                constants[key]=row["Value"].GetInt64();
        // The gray-release creation price exists only as a zone row; the client still shows it.
        foreach(var row in table("gdconst_const"))
            if(row["Key"].GetString()=="Alliance_Create_Gem_Gray" && row["Value"].ValueKind==JsonValueKind.Number)
                constants["Alliance_Create_Gem_Gray"]=row["Value"].GetInt64();
        var gift=table("alliancegift_AllianceGift").Single(r=>r["GiftLevel"].GetInt32()==1 && r["GiftBoxType"].GetInt32()==1);
        constants["Alliance_Gift_Level1_Max"]=gift["GiftLevelMax"].GetInt64();constants["Alliance_Gift_Box1_Max"]=gift["GiftBoxMax"].GetInt64();
        var members=table("alliancelevel_AllianceLevel").Single(r=>r["IsTitan"].GetInt32()==0 && r["Level"].GetInt32()==1)["Player"].GetInt32();
        var center=table("buildingfunction_alliancecenter").ToDictionary(r=>r["Level"].GetInt32(),r=>r["HelpCnt"].GetInt32());
        var functions=new Dictionary<int,(int,Dictionary<string,bool>)>();
        var columns=new[]{"R1","R2","R3","R4","R4C","R4W","R4S","R4E","R5","R6"};
        foreach(var row in table("alliance_official_player"))
            functions[row["ID"].GetInt32()]=(row["Privilege"].GetInt32(),columns.ToDictionary(c=>c,c=>row[c].GetInt32()==1,StringComparer.Ordinal));
        foreach(var required in new[]{ChangeGrade,Kick,Invite,Approve,ChangeSetting,EditFlag,ChangeTitle,EditName,Disband,ChangeInteriorTitle})
            if(!functions.ContainsKey(required))throw new InvalidDataException("Original alliance permission row absent: "+required);
        // .AsPrivilegesCategory n = bit n-1 (AllianceHandler.IsRolePrivilegeOpen: Utils.CheckBit(Privileges, category-1),
        // CheckBit(value,n) = floor(value/2^n)%2). local-alliance-v3 fix: was bit n (Information read as off, Senior as on).
        var categories=new[]{("Information",1),("Personnel",2),("Interior",3),("Construction",4),("Troops",5),("Senior",6)};
        var masks=table("alliance_official_privilege").ToDictionary(r=>r["Role"].GetInt32(),
            r=>categories.Where(c=>r[c.Item1].GetInt32()==1).Sum(c=>1<<(c.Item2-1)));
        var roles=table("alliance_official_privilege_role").ToDictionary(r=>(r["Grade"].GetInt32(),r["Title"].GetInt32()),r=>r["Role"].GetInt32());
        return new(settings,constants,members,center,functions,masks,roles){Ext=settings.Ext is {} ext?LocalAllianceExtRules.FromTables(table,ext):null,
            Territory=settings.Territory is {} territory?LocalAllianceTerritoryRules.FromTables(table,territory):null,
            Social=settings.Social is {} social?LocalAllianceSocialRules.FromTables(table,social):null};
    }

    public static LocalAllianceRules LoadCatalogue(string path,LocalAllianceSettings settings)
    {
        using var doc=JsonDocument.Parse(File.ReadAllBytes(path));
        var tables=doc.RootElement.GetProperty("tables").EnumerateArray().ToDictionary(t=>t.GetProperty("name").GetString()!,t=>t,StringComparer.Ordinal);
        IEnumerable<Dictionary<string,JsonElement>> Table(string name)
        {
            var t=tables[name];var columns=t.GetProperty("columns").EnumerateArray().Select(c=>c.GetProperty("name").GetString()!).ToArray();
            return t.GetProperty("rows").EnumerateArray().Select(row=>columns.Select((c,i)=>(c,v:row[i].Clone())).ToDictionary(x=>x.c,x=>x.v)).ToArray();
        }
        return FromTables(Table,settings);
    }

    // Own name rules: client input limits are 20 (name) and 4 (abbr) UTF-8 bytes
    // (UIObjectAllianceRename MaxNum); the minimum lengths and the character set are own.
    // Maximum number of R4 members (own rule = client fallback of AllianceHandler.GetR4Num; sent as AsAllianceInfo/AsMemberListAck.R4Num).
    public const int R4Limit=8;
    public static int NameError(string? name)
    {
        if(name is null)return LocalAllianceCodes.NameLength;
        var bytes=System.Text.Encoding.UTF8.GetByteCount(name);
        if(name.Trim()!=name || bytes<3 || bytes>20)return LocalAllianceCodes.NameLength;
        return name.All(c=>char.IsLetterOrDigit(c) || c==' ' || c=='_' || c=='-' || c=='.')?LocalAllianceCodes.Ok:LocalAllianceCodes.NameFormat;
    }
    public static int AbbrError(string? abbr)
    {
        if(abbr is null)return LocalAllianceCodes.AbbrLength;
        var bytes=System.Text.Encoding.UTF8.GetByteCount(abbr);
        if(bytes<2 || bytes>4 || abbr.Length<2)return LocalAllianceCodes.AbbrLength;
        return abbr.All(char.IsLetterOrDigit)?LocalAllianceCodes.Ok:LocalAllianceCodes.AbbrFormat;
    }
}

// .ErrorCode values of client 1.1.12.20 (checked against the descriptor by the component test).
public static class LocalAllianceCodes
{
    public const int Ok=1,BadParam=4,ApiForbid=8,GemsLacking=110;
    public const int NameLength=1000,NameFormat=1001,AbbrLength=1002,AbbrFormat=1003,NoPermission=1005,HaveAlliance=1006,
        NoAlliance=1007,NotFound=1008,Applied=1009,OwnerCantQuit=1010,NameExist=1011,AbbrExist=1012,MemberNotFound=1016,
        GradeTooLow=1018,TitleNotFound=1019,MemberFull=1024,InviteLimit=1044,SearchTooShort=1058,NoOpenAlliance=1060;
    public static readonly IReadOnlyDictionary<string,int> Names=new Dictionary<string,int>
    {
        ["OK"]=Ok,["BadParam"]=BadParam,["ApiForbid"]=ApiForbid,["GsResNotEnough"]=GemsLacking,["AsNameLengthErr"]=NameLength,
        ["AsNameFormatErr"]=NameFormat,["AsAbbrLengthErr"]=AbbrLength,["AsAbbrFormatErr"]=AbbrFormat,["AsNoPermission"]=NoPermission,
        ["AsPlayerHaveAlliance"]=HaveAlliance,["AsPlayerNoAlliance"]=NoAlliance,["AsAllianceNoFound"]=NotFound,["AsAddApplyJoinList"]=Applied,
        ["AsOwnerCantQuit"]=OwnerCantQuit,["AsNameExist"]=NameExist,["AsAbbrExist"]=AbbrExist,["AsMemberNoFound"]=MemberNotFound,
        ["AsGradeTooLower"]=GradeTooLow,["AsTitleNoFound"]=TitleNotFound,["AsMemberFull"]=MemberFull,["AsInviteTimeLimit"]=InviteLimit,
        ["AsSearchTextTooShort"]=SearchTooShort,["AsNoOpenAlliance"]=NoOpenAlliance
    };
}
