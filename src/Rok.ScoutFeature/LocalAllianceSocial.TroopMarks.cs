using System.Collections.Concurrent;
using System.Text.Json;
using Npgsql;
using Rok.Persistence;

// Own rule local-alliance-troop-marks-v1 (docs/local-rules/alliance-social.md, "Truppenmarkierungen"), part of the alliance
// map markers (social.marks): leader/R4/officers with the Information category (client gate UIObjectHUDSelectTroop.HasTroopMarkRight
// = AllianceMarkHandler:HaveAllianceMarkRight on the world map) mark a troop on the map (UIObjectBookmarkEdit category
// AllianceTroopMark, AllianceMarkHandler protos 41-43):
//   4815 ApiTroopSetMarkReq {ServerId, Comment, Mark .TMark 1..5, CharId = server id of the troop} -> ApiTroopSetMarkAck {MarkIndex}
//   4816 ApiTroopCancelMarkReq {Mark, CharId}                                                      -> CommAck
//   4817 ApiTroopMarkGetReq {CharId, AllianceId, ...}                                              -> ApiTroopMarkGetAck {MarkIsValid, Pos}
// One mark per alliance and troop (a new mark replaces it), valid for markHours (own rule 8 h), removed with the troop.
// Every online member gets 4819 ApiTroopMarkInfoNtf {CharId, Mark, playerId, Name, Comment, Grade, Action 1 set / 2 removed,
// AllianceId, ExpireTime} (AllianceMarkHandler.HandleAllianceTroopMarkUpdate updates troop.troopMark of the troop in view);
// the troop's map payload carries MapTroop.TroopMark (field 35) so later viewers see the mark as well.
public sealed record LocalTroopMark(long Alliance,long March,int Mark,string Comment,long Character,string Name,int Grade,long ExpireSeconds);

public sealed partial class LocalAllianceStore
{
    public const int TroopMarkHours=8;
    private const string TroopMarkSql="""
        CREATE TABLE IF NOT EXISTS local_alliance_troop_marks(
         alliance_id bigint NOT NULL REFERENCES local_alliances(id) ON DELETE CASCADE,march_id bigint NOT NULL,mark integer NOT NULL CHECK(mark BETWEEN 1 AND 5),
         comment text NOT NULL,character_id bigint NOT NULL REFERENCES characters(id),grade integer NOT NULL,expire_ms bigint NOT NULL,created_ms bigint NOT NULL,
         rule_revision text NOT NULL,PRIMARY KEY(alliance_id,march_id));
        CREATE INDEX IF NOT EXISTS local_alliance_troop_marks_march ON local_alliance_troop_marks(march_id);
        """;
    private static readonly ConcurrentDictionary<long,LocalTroopMark[]> TroopMarkCache=new();

    private static LocalTroopMark[] TroopMarksOf(NpgsqlConnection db,NpgsqlTransaction? tx,long march,long now)
    {
        if(Scalar(db,tx,"SELECT to_regclass('public.local_alliance_troop_marks') IS NOT NULL") is not true)return [];
        using var c=Cmd(db,tx,"""
            SELECT t.alliance_id,t.mark,t.comment,t.character_id,coalesce(c.name,''),t.grade,t.expire_ms FROM local_alliance_troop_marks t
            LEFT JOIN characters c ON c.id=t.character_id WHERE t.march_id=$1 AND t.expire_ms>$2 ORDER BY t.alliance_id
            """,march,now);
        using var r=c.ExecuteReader();var list=new List<LocalTroopMark>();
        while(r.Read())list.Add(new(r.GetInt64(0),march,r.GetInt32(1),r.GetString(2),r.GetInt64(3),r.GetString(4),r.GetInt32(5),r.GetInt64(6)/1000));
        return list.ToArray();
    }
    // MapTroop.TroopMark of a troop (LocalMarchService.TroopMarkPayload): AllianceId, Comment, Mark, ExpireTime (seconds).
    public object[] TroopMarkPayload(long march)
    {
        var now=Now;
        var marks=TroopMarkCache.GetOrAdd(march,id=>{using var db=_data.OpenConnection();return TroopMarksOf(db,null,id,now);});
        return marks.Where(m=>m.ExpireSeconds*1000>now).Select(m=>(object)new Dictionary<string,object?>
            {["AllianceId"]=m.Alliance,["Comment"]=m.Comment,["Mark"]=m.Mark,["ExpireTime"]=m.ExpireSeconds}).ToArray();
    }
    public LocalTroopMark[] TroopMarks(long march){using var db=_data.OpenConnection();return TroopMarksOf(db,null,march,Now);}
    // Map position of a troop on the map (null when it is not a live map troop).
    public (double X,double Y)? TroopPosition(long march){using var db=_data.OpenConnection();return WorldObjectRegistry.Get(db,null,march) is {Kind:WorldObjectKind.March} o?(o.X,o.Y):null;}

    public (int Code,LocalTroopMark? Mark) SetTroopMark(long account,long character,long march,int mark,string? comment)
    {
        var result=Mutate<(int Code,LocalTroopMark? Mark)>(account,character,(db,tx,now)=>
        {
            var social=Social;
            var member=Member(db,tx,character);
            if(member is null)return (LocalAllianceCodes.NoAlliance,null);
            if(!HasCategory(db,tx,member,CategoryInformation))return (LocalAllianceCodes.NoPermission,null);
            comment??="";
            if(mark is <1 or >5 || comment.Length>social.Settings.MarkCommentChars)return (LocalAllianceCodes.BadParam,null);
            if(WorldObjectRegistry.Get(db,tx,march) is not {Kind:WorldObjectKind.March})return (LocalAllianceCodes.NotFound,null);
            Exec(db,tx,TroopMarkSql);
            var expire=now+TroopMarkHours*3_600_000L;
            Exec(db,tx,"""
                INSERT INTO local_alliance_troop_marks(alliance_id,march_id,mark,comment,character_id,grade,expire_ms,created_ms,rule_revision) VALUES($1,$2,$3,$4,$5,$6,$7,$8,$9)
                ON CONFLICT(alliance_id,march_id) DO UPDATE SET mark=$3,comment=$4,character_id=$5,grade=$6,expire_ms=$7,created_ms=$8,rule_revision=$9
                """,member.Alliance,march,mark,comment,character,member.Grade,expire,now,"local-alliance-troop-marks-v1");
            var name=Scalar(db,tx,"SELECT name FROM characters WHERE id=$1",character) as string??"";
            var entry=new LocalTroopMark(member.Alliance,march,mark,comment,character,name,member.Grade,expire/1000);
            Emit(db,tx,MemberIds(db,tx,member.Alliance),"troop_mark",member.Alliance,march,now,new{action=1,mark,comment,character,name,grade=member.Grade,expire=expire/1000});
            Audit(db,tx,character,"local_alliance_troop_mark_set",new{allianceId=member.Alliance,march,mark},now);
            return (LocalAllianceCodes.Ok,entry);
        });
        TroopMarkCache.TryRemove(march,out _);
        return result;
    }
    public int CancelTroopMark(long account,long character,long march,int mark)
    {
        var code=Mutate(account,character,(db,tx,now)=>
        {
            var member=Member(db,tx,character);
            if(member is null)return LocalAllianceCodes.NoAlliance;
            if(!HasCategory(db,tx,member,CategoryInformation))return LocalAllianceCodes.NoPermission;
            Exec(db,tx,TroopMarkSql);
            if(Exec(db,tx,"DELETE FROM local_alliance_troop_marks WHERE alliance_id=$1 AND march_id=$2",member.Alliance,march)>0)
            {
                Emit(db,tx,MemberIds(db,tx,member.Alliance),"troop_mark",member.Alliance,march,now,new{action=2,mark,comment="",character,name="",grade=member.Grade,expire=0L});
                Audit(db,tx,character,"local_alliance_troop_mark_cancel",new{allianceId=member.Alliance,march,mark},now);
            }
            return LocalAllianceCodes.Ok;
        });
        TroopMarkCache.TryRemove(march,out _);
        return code;
    }
}

public sealed partial class LocalAllianceWire
{
    private static readonly HashSet<string> TroopMarkApis=new(StringComparer.Ordinal){"ApiTroopSetMarkReq","ApiTroopCancelMarkReq","ApiTroopMarkGetReq"};

    private byte[]? TroopMarkReply(VersionedProtocolAdapter.GatewayFrame request,(long Account,long Character) owner)
    {
        if(request.ApiName is not {} api || !TroopMarkApis.Contains(api))return null;
        var f=request.Fields;var (account,me)=owner;
        var march=L(f,"CharId");
        switch(api)
        {
            case "ApiTroopSetMarkReq":
            {
                var (code,mark)=store.SetTroopMark(account,me,march,(int)L(f,"Mark"),S(f,"Comment"));
                if(code!=LocalAllianceCodes.Ok)return Ack(request,code);
                LocalMarchService.Current?.RepublishMarch(march); // MapTroop.TroopMark for later viewers
                return protocol.Frame("ApiTroopSetMarkAck",new Dictionary<string,object?>{["MarkIndex"]=march});
            }
            case "ApiTroopCancelMarkReq":
            {
                var code=store.CancelTroopMark(account,me,march,(int)L(f,"Mark"));
                if(code==LocalAllianceCodes.Ok)LocalMarchService.Current?.RepublishMarch(march);
                return Ack(request,code);
            }
            case "ApiTroopMarkGetReq":
            {
                // AllianceMarkHandler 43/0: MarkIsValid (mark of that alliance still set) and the troop position.
                var alliance=L(f,"AllianceId");
                var pos=store.TroopPosition(march);var valid=pos is not null && store.TroopMarks(march).Any(m=>m.Alliance==alliance);
                var fields=new Dictionary<string,object?>{["MarkIsValid"]=valid};
                if(valid && pos is { } p)fields["Pos"]=new Dictionary<string,object?>{["X"]=(float)p.X,["Y"]=(float)p.Y};
                return protocol.Frame("ApiTroopMarkGetAck",fields);
            }
        }
        return null;
    }

    private byte[] TroopMarkFrame(LocalAllianceEvent e,long me)
    {
        if(store.AllianceOf(me)!=e.Alliance)return [];
        using var doc=JsonDocument.Parse(e.Data);var d=doc.RootElement;
        long N(string k)=>d.TryGetProperty(k,out var v) && v.ValueKind==JsonValueKind.Number?v.GetInt64():0;
        string T(string k)=>d.TryGetProperty(k,out var v) && v.ValueKind==JsonValueKind.String?v.GetString()??"":"";
        return protocol.Frame("ApiTroopMarkInfoNtf",new Dictionary<string,object?>
        {
            ["ServerId"]=0,["CharId"]=e.Subject,["Mark"]=(int)N("mark"),["playerId"]=Wire(N("character")),["Name"]=T("name"),["Comment"]=T("comment"),
            ["Grade"]=(int)N("grade"),["Source"]=0,["Action"]=(int)N("action"),["Session"]="",["AllianceId"]=e.Alliance,["ExpireTime"]=N("expire")
        });
    }
}

public sealed partial class LocalMarchService
{
    // local-alliance-troop-marks-v1: MapTroop.TroopMark of a troop (set by the host from the alliance store).
    public static Func<long,object[]>? TroopMarkPayload {get;set;}
    // Rewrites the map object of a live troop (e.g. after a troop mark changed); false when the troop is gone.
    public bool RepublishMarch(long marchId)=>Run(db=>
    {
        using var tx=db.BeginTransaction();
        var m=Marches(db,tx,"m.id=$1 FOR UPDATE OF m",marchId).SingleOrDefault();
        if(m is null || m.State=="done"){tx.Rollback();return false;}
        PutObject(db,tx,m,NowMs);tx.Commit();return true;
    });
}
