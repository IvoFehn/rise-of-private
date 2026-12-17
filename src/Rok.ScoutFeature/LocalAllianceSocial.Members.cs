using System.Text.Json;
using Npgsql;

// Own rule local-alliance-v3 (docs/local-rules/alliance-social.md): officer rights per role (AsPrivilegesChange 9915/9917),
// member notes (2302/2303), application notification settings (2230/2231) and the honor selection (2195).
// Role ids = alliance_official_privilege_role (Role, Grade, Title); category bit n-1 = .AsPrivilegesCategory n
// (AllianceHandler.IsRolePrivilegeOpen: Utils.CheckBit(Privileges, category-1)).
public sealed partial class LocalAllianceStore
{
    public const int CategoryInformation=1,CategoryPersonnel=2,CategoryAlliance=3,CategoryConstruction=4,CategoryTroops=5,CategorySenior=6;

    private void InstallMembers(NpgsqlConnection db,NpgsqlTransaction tx)
    {
        if(Rules.Social is null)return;
        Exec(db,tx,"""
            CREATE TABLE IF NOT EXISTS local_alliance_privileges(
             alliance_id bigint NOT NULL REFERENCES local_alliances(id) ON DELETE CASCADE,role integer NOT NULL,mask integer NOT NULL CHECK(mask BETWEEN 0 AND 63),
             updated_ms bigint NOT NULL,PRIMARY KEY(alliance_id,role));
            CREATE TABLE IF NOT EXISTS local_alliance_member_notes(
             alliance_id bigint NOT NULL REFERENCES local_alliances(id) ON DELETE CASCADE,character_id bigint NOT NULL REFERENCES characters(id),
             note text NOT NULL,editor_id bigint NOT NULL,updated_ms bigint NOT NULL,PRIMARY KEY(alliance_id,character_id));
            CREATE TABLE IF NOT EXISTS local_alliance_settings(
             alliance_id bigint PRIMARY KEY REFERENCES local_alliances(id) ON DELETE CASCADE,apply_inform boolean NOT NULL DEFAULT false,
             apply_power bigint NOT NULL DEFAULT 1,honor_select text NOT NULL DEFAULT '',updated_ms bigint NOT NULL);
            """);
    }

    // ---- officer rights ----
    private Dictionary<int,int> Masks(NpgsqlConnection db,NpgsqlTransaction? tx,long alliance)
    {
        var masks=Rules.PrivilegeMasks.ToDictionary(p=>p.Key,p=>p.Value);
        if(Rules.Social is null)return masks;
        using var c=Cmd(db,tx,"SELECT role,mask FROM local_alliance_privileges WHERE alliance_id=$1",alliance);
        using var r=c.ExecuteReader();while(r.Read())masks[r.GetInt32(0)]=r.GetInt32(1);
        return masks;
    }
    public IReadOnlyDictionary<int,int> PrivilegeMasks(long alliance){using var db=_data.OpenConnection();return Masks(db,null,alliance);}
    // Category of a member (AllianceHandler.IsHavePrivilege): role from grade/title, then the alliance's mask of that role.
    private bool HasCategory(NpgsqlConnection db,NpgsqlTransaction? tx,LocalAllianceMember m,int category)
        =>Social.Role(m.Grade,m.Title) is {} role && Masks(db,tx,m.Alliance).TryGetValue(role,out var mask) && (mask>>(category-1)&1)==1;
    // ApiAsPrivilegesChangeReq: the leader toggles one category of a customizable role (CanCustom=1).
    public LocalAllianceResult ChangePrivilege(long account,long character,int role,int category,bool on)
        =>Mutate(account,character,(db,tx,now)=>
        {
            var member=Member(db,tx,character);
            if(member is null)return new LocalAllianceResult(LocalAllianceCodes.NoAlliance);
            if(member.Grade!=LocalAllianceRules.Owner)return new(LocalAllianceCodes.NoPermission);
            if(!Social.CustomRoles.Contains(role) || category is <1 or >6)return new(LocalAllianceCodes.BadParam);
            var mask=Masks(db,tx,member.Alliance).GetValueOrDefault(role);
            mask=on?mask|1<<(category-1):mask&~(1<<(category-1));
            Exec(db,tx,"INSERT INTO local_alliance_privileges(alliance_id,role,mask,updated_ms) VALUES($1,$2,$3,$4) ON CONFLICT(alliance_id,role) DO UPDATE SET mask=$3,updated_ms=$4",
                member.Alliance,role,mask,now);
            Emit(db,tx,MemberIds(db,tx,member.Alliance),"privileges",member.Alliance,role,now);
            Audit(db,tx,character,"local_alliance_privilege",new{allianceId=member.Alliance,role,category,on,mask},now);
            return new(LocalAllianceCodes.Ok,member.Alliance);
        });

    // ---- member notes ----
    public IReadOnlyDictionary<long,string> Notes(long alliance)
    {
        if(Rules.Social is null)return new Dictionary<long,string>();
        using var db=_data.OpenConnection();
        using var c=Cmd(db,null,"SELECT character_id,note FROM local_alliance_member_notes WHERE alliance_id=$1",alliance);
        using var r=c.ExecuteReader();var notes=new Dictionary<long,string>();while(r.Read())notes[r.GetInt64(0)]=r.GetString(1);return notes;
    }
    // ApiAsEditMemberNoteReq: Personnel category; the note belongs to the alliance (visible to Personnel holders).
    public LocalAllianceResult EditNote(long account,long character,long target,string? note)
        =>Mutate(account,character,(db,tx,now)=>
        {
            var member=Member(db,tx,character);
            if(member is null)return new LocalAllianceResult(LocalAllianceCodes.NoAlliance);
            if(!HasCategory(db,tx,member,CategoryPersonnel))return new(LocalAllianceCodes.NoPermission);
            if(Member(db,tx,target) is not {} t || t.Alliance!=member.Alliance)return new(LocalAllianceCodes.MemberNotFound);
            note??="";if(note.Length>Social.Settings.NoteChars)return new(LocalAllianceCodes.BadParam);
            if(note.Length==0)Exec(db,tx,"DELETE FROM local_alliance_member_notes WHERE alliance_id=$1 AND character_id=$2",member.Alliance,target);
            else Exec(db,tx,"INSERT INTO local_alliance_member_notes(alliance_id,character_id,note,editor_id,updated_ms) VALUES($1,$2,$3,$4,$5) ON CONFLICT(alliance_id,character_id) DO UPDATE SET note=$3,editor_id=$4,updated_ms=$5",
                member.Alliance,target,note,character,now);
            Emit(db,tx,MemberIds(db,tx,member.Alliance),"note",member.Alliance,target,now);
            return new(LocalAllianceCodes.Ok,member.Alliance);
        });

    // ---- alliance settings: application notification, honor selection ----
    public (bool Inform,long Power,string Honor) AllianceSettings(long alliance)
    {
        if(Rules.Social is null)return(false,1,"");
        using var db=_data.OpenConnection();
        using var c=Cmd(db,null,"SELECT apply_inform,apply_power,honor_select FROM local_alliance_settings WHERE alliance_id=$1",alliance);
        using var r=c.ExecuteReader();return r.Read()?(r.GetBoolean(0),r.GetInt64(1),r.GetString(2)):(false,1,"");
    }
    // ApiAsSetApplyInformReq: Personnel category; stored only (no device notifications on this server).
    public LocalAllianceResult SetApplyInform(long account,long character,bool on,long power)
        =>Mutate(account,character,(db,tx,now)=>
        {
            var member=Member(db,tx,character);
            if(member is null)return new LocalAllianceResult(LocalAllianceCodes.NoAlliance);
            if(!HasCategory(db,tx,member,CategoryPersonnel))return new(LocalAllianceCodes.NoPermission);
            Exec(db,tx,"""
                INSERT INTO local_alliance_settings(alliance_id,apply_inform,apply_power,updated_ms) VALUES($1,$2,$3,$4)
                ON CONFLICT(alliance_id) DO UPDATE SET apply_inform=$2,apply_power=$3,updated_ms=$4
                """,member.Alliance,on,Math.Max(1,power),now);
            return new(LocalAllianceCodes.Ok,member.Alliance);
        });
    // ApiAsHonorSelectReq: the leader picks the displayed honor icon ("<HonorTyp>_<Season>_<Chapter>").
    public LocalAllianceResult SelectHonor(long account,long character,int type,int season,int chapter)
        =>Mutate(account,character,(db,tx,now)=>
        {
            var member=Member(db,tx,character);
            if(member is null)return new LocalAllianceResult(LocalAllianceCodes.NoAlliance);
            if(member.Grade!=LocalAllianceRules.Owner)return new(LocalAllianceCodes.NoPermission);
            var honor=type==0?"":$"{type}_{season}_{chapter}";
            Exec(db,tx,"""
                INSERT INTO local_alliance_settings(alliance_id,honor_select,updated_ms) VALUES($1,$2,$3)
                ON CONFLICT(alliance_id) DO UPDATE SET honor_select=$2,updated_ms=$3
                """,member.Alliance,honor,now);
            return new(LocalAllianceCodes.Ok,member.Alliance);
        });
}

public sealed partial class LocalAllianceWire
{
    private static readonly HashSet<string> MemberApis=new(StringComparer.Ordinal)
        {"ApiAsPrivilegesChangeReq","ApiAsEditMemberNoteReq","ApiAsSetApplyInformReq","ApiAsGetApplyInformReq","ApiAsHonorSelectReq"};
    private bool HandlesMembers(string api)=>store.Rules.Social is not null && MemberApis.Contains(api);

    // AsAllianceInfo.PrivilegesInfo of one alliance (custom masks over the original defaults).
    private object[] Privileges(long alliance)=>(store.Rules.Social is null?store.Rules.PrivilegeMasks:store.PrivilegeMasks(alliance)).OrderBy(p=>p.Key)
        .Select(p=>(object)new Dictionary<string,object?>{["Role"]=p.Key,["Privileges"]=p.Value}).ToArray();
    // Extra fields of AsAllianceInfo (HonorSelect) and AsMemberInfo (Note) when local-alliance-v3 is on.
    private void SocialInfo(Dictionary<string,object?> info,long alliance)
    {
        if(store.Rules.Social is null)return;
        if(store.AllianceSettings(alliance).Honor is {Length:>0} honor)info["HonorSelect"]=honor;
    }
    private void SocialMember(Dictionary<string,object?> member,LocalAllianceMember m,IReadOnlyDictionary<long,string>? notes)
    {
        if(notes is not null && notes.TryGetValue(m.Character,out var note))member["Note"]=note;
    }

    private byte[]? MembersReply(VersionedProtocolAdapter.GatewayFrame request,(long Account,long Character) owner)
    {
        if(request.ApiName is not {} api || !HandlesMembers(api))return null;
        var f=request.Fields;var (account,me)=owner;
        switch(api)
        {
            case "ApiAsPrivilegesChangeReq":
                return Ack(request,store.ChangePrivilege(account,me,(int)L(f,"Role"),(int)L(f,"Privilege"),B(f,"Checked")).Code);
            case "ApiAsEditMemberNoteReq":return Ack(request,store.EditNote(account,me,Character(L(f,"TargetId")),S(f,"Note")).Code);
            case "ApiAsSetApplyInformReq":return Ack(request,store.SetApplyInform(account,me,B(f,"IsInformOn"),L(f,"PowerLimit")).Code);
            case "ApiAsGetApplyInformReq":
            {
                var alliance=store.AllianceOf(me);var s=alliance==0?(false,1L,""):store.AllianceSettings(alliance);
                return protocol.Frame("ApiAsGetApplyInformAck",new Dictionary<string,object?>{["IsInformOn"]=s.Item1,["PowerLimit"]=s.Item2});
            }
            case "ApiAsHonorSelectReq":return Ack(request,store.SelectHonor(account,me,(int)L(f,"HonorTyp"),(int)L(f,"Season"),(int)L(f,"Chapter")).Code);
        }
        return null;
    }
    private byte[] MembersFrame(LocalAllianceEvent e,long me)
    {
        switch(e.Kind)
        {
            case "privileges":return protocol.Frame("ApiAsPrivilegesInfoNtf",new Dictionary<string,object?>{["PrivilegesInfo"]=Privileges(e.Alliance)});
            case "note":
                return protocol.Frame("ApiAsEditMemberNoteNtf",new Dictionary<string,object?>{["TargetId"]=Wire(e.Subject),["Note"]=store.Notes(e.Alliance).GetValueOrDefault(e.Subject,"")});
        }
        return [];
    }
}
