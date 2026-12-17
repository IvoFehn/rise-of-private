using System.Collections;
using System.Text.Json;
using Npgsql;

// Own rule local-alliance-v3 (docs/local-rules/alliance-social.md): alliance bulletin board (UIObjectAllianceBBS,
// SpComment* 9500-9509, space type SpAs with OwnerId = alliance id) and alliance calendar (AllianceSheduleHandler,
// AsSchedule* 4101-4111). Shapes from the 1.1.12.20 descriptor and the original Lua callbacks.
public sealed record LocalBoardComment(long Alliance,int Idx,int ReplyIdx,long Character,string Name,long PublisherAlliance,string PublisherAbbr,string Content,long CreatedMs);
public sealed record LocalBoardPage(int State,LocalBoardComment[] Top,IReadOnlyDictionary<int,LocalBoardComment[]> Replies,int MaxIdx,int MinIdx);
public sealed record LocalBoardAdded(int Code,LocalBoardComment? Comment=null,int ParentIdx=0);
public sealed record LocalScheduleItem(int Id,long Alliance,long Creator,string CreatorName,string Name,long TimeSeconds,string Desc,bool Confirm,int Reminding,
    int ServerId,float? X,float? Y);

public sealed partial class LocalAllianceStore
{
    public const int SpaceAlliance=2,BoardOpen=0,BoardClose=1;
    public const int CodeBoardState=6003,CodeCommentNotFound=6001,CodeScheduleTime=9205,CodeScheduleDailyMax=9211,CodeScheduleRepeat=9212;

    private void InstallBoard(NpgsqlConnection db,NpgsqlTransaction tx)
    {
        if(Rules.Social is not {} social)return;
        if(social.Settings.Board)Exec(db,tx,"""
            CREATE TABLE IF NOT EXISTS local_alliance_board(
             alliance_id bigint PRIMARY KEY REFERENCES local_alliances(id) ON DELETE CASCADE,state integer NOT NULL CHECK(state IN (0,1)),updated_ms bigint NOT NULL);
            CREATE TABLE IF NOT EXISTS local_alliance_board_comments(
             id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,alliance_id bigint NOT NULL REFERENCES local_alliances(id) ON DELETE CASCADE,
             idx integer NOT NULL CHECK(idx>0),reply_idx integer NOT NULL DEFAULT 0 CHECK(reply_idx>=0),character_id bigint NOT NULL REFERENCES characters(id),
             publisher_alliance bigint NOT NULL DEFAULT 0,publisher_abbr text NOT NULL DEFAULT '',content text NOT NULL,created_ms bigint NOT NULL,
             deleted_ms bigint,rule_revision text NOT NULL,UNIQUE(alliance_id,idx,reply_idx));
            """);
        if(social.Settings.Schedule)Exec(db,tx,"""
            CREATE TABLE IF NOT EXISTS local_alliance_schedule(
             id integer GENERATED ALWAYS AS IDENTITY PRIMARY KEY,alliance_id bigint NOT NULL REFERENCES local_alliances(id) ON DELETE CASCADE,
             creator_id bigint NOT NULL REFERENCES characters(id),name text NOT NULL,description text NOT NULL,time_s bigint NOT NULL,
             confirm boolean NOT NULL DEFAULT false,check_tm integer NOT NULL DEFAULT 0,reminding integer NOT NULL DEFAULT 0,
             server_id integer NOT NULL DEFAULT 0,pos_x real,pos_y real,reminded boolean NOT NULL DEFAULT false,created_ms bigint NOT NULL,
             deleted_ms bigint,rule_revision text NOT NULL);
            CREATE INDEX IF NOT EXISTS local_alliance_schedule_time ON local_alliance_schedule(alliance_id,time_s) WHERE deleted_ms IS NULL;
            """);
    }

    // ---------------- bulletin board ----------------
    private static LocalBoardComment[] Comments(NpgsqlConnection db,NpgsqlTransaction? tx,string where,params object?[] args)
    {
        using var c=Cmd(db,tx,$"""
            SELECT b.alliance_id,b.idx,b.reply_idx,b.character_id,coalesce(c.name,''),b.publisher_alliance,b.publisher_abbr,b.content,b.created_ms
            FROM local_alliance_board_comments b LEFT JOIN characters c ON c.id=b.character_id WHERE b.deleted_ms IS NULL AND {where}
            """,args);
        using var r=c.ExecuteReader();var list=new List<LocalBoardComment>();
        while(r.Read())list.Add(new(r.GetInt64(0),r.GetInt32(1),r.GetInt32(2),r.GetInt64(3),r.GetString(4),r.GetInt64(5),r.GetString(6),r.GetString(7),r.GetInt64(8)));
        return list.ToArray();
    }
    private static int BoardState(NpgsqlConnection db,NpgsqlTransaction? tx,long alliance)
        =>Scalar(db,tx,"SELECT state FROM local_alliance_board WHERE alliance_id=$1",alliance) as int? ?? BoardOpen;
    // SpCommentBoardReq paging (UIObjectAllianceBBS): no edge = newest `limit`; limit>0 = older than the edge (newest first);
    // limit<0 = newer than the edge (closest first). MaxIdx/MinIdx = newest/oldest existing top-level comment.
    public LocalBoardPage? Board(long alliance,int? edge,int limit)
    {
        using var db=_data.OpenConnection();
        if(Alliance(db,null,alliance) is null)return null;
        var max=Math.Min(Math.Abs(limit==0?6:limit),Social.Settings.BoardPageLimit);
        LocalBoardComment[] top;
        if(edge is not {} e || e<=0)top=Comments(db,null,"b.alliance_id=$1 AND b.reply_idx=0 ORDER BY b.idx DESC LIMIT $2",alliance,max);
        else if(limit>=0)top=Comments(db,null,"b.alliance_id=$1 AND b.reply_idx=0 AND b.idx<$2 ORDER BY b.idx DESC LIMIT $3",alliance,e,max);
        else top=Comments(db,null,"b.alliance_id=$1 AND b.reply_idx=0 AND b.idx>$2 ORDER BY b.idx LIMIT $3",alliance,e,max);
        var replies=new Dictionary<int,LocalBoardComment[]>();
        foreach(var t in top)replies[t.Idx]=Comments(db,null,"b.alliance_id=$1 AND b.idx=$2 AND b.reply_idx>0 ORDER BY b.reply_idx",alliance,t.Idx);
        var bounds=Scalar(db,null,"SELECT coalesce(max(idx),0)::text||','||coalesce(min(idx),0)::text FROM local_alliance_board_comments WHERE alliance_id=$1 AND reply_idx=0 AND deleted_ms IS NULL",alliance) as string??"0,0";
        var parts=bounds.Split(',');
        return new(BoardState(db,null,alliance),top,replies,int.Parse(parts[0],System.Globalization.CultureInfo.InvariantCulture),int.Parse(parts[1],System.Globalization.CultureInfo.InvariantCulture));
    }
    private static bool IsJsonObject(string content)
    {
        try{using var doc=JsonDocument.Parse(content);return doc.RootElement.ValueKind==JsonValueKind.Object;}
        catch(JsonException){return false;}
    }
    // SpCommentAddReq: any player of the kingdom may write on an open alliance board (own rule); Content must be the
    // client's JSON object (GenShowListData decodes it). A reply (To.Idx) joins the reply list of its top-level comment.
    public LocalBoardAdded AddComment(long account,long character,long alliance,string? content,int toIdx)
        =>Mutate(account,character,(db,tx,now)=>
        {
            var social=Social;
            var target=Alliance(db,tx,alliance);
            if(target is null)return new LocalBoardAdded(LocalAllianceCodes.NotFound);
            if(target.Kingdom!=Kingdom(db,tx,character))return new(LocalAllianceCodes.ApiForbid);
            if(BoardState(db,tx,alliance)!=BoardOpen)return new(CodeBoardState);
            if(string.IsNullOrEmpty(content) || content.Length>social.Settings.BoardContentChars || !IsJsonObject(content))return new(LocalAllianceCodes.BadParam);
            Exec(db,tx,"INSERT INTO local_alliance_board(alliance_id,state,updated_ms) VALUES($1,0,$2) ON CONFLICT DO NOTHING",alliance,now);
            Scalar(db,tx,"SELECT state FROM local_alliance_board WHERE alliance_id=$1 FOR UPDATE",alliance);
            int idx,reply;
            if(toIdx>0)
            {
                if(Comments(db,tx,"b.alliance_id=$1 AND b.idx=$2 AND b.reply_idx=0",alliance,toIdx).Length==0)return new(CodeCommentNotFound);
                idx=toIdx;reply=(int)Scalar(db,tx,"SELECT coalesce(max(reply_idx),0)+1 FROM local_alliance_board_comments WHERE alliance_id=$1 AND idx=$2",alliance,toIdx)!;
            }
            else{idx=(int)Scalar(db,tx,"SELECT coalesce(max(idx),0)+1 FROM local_alliance_board_comments WHERE alliance_id=$1",alliance)!;reply=0;}
            var own=Member(db,tx,character);var abbr=own is null?"":Alliance(db,tx,own.Alliance)?.Abbr??"";
            var id=(long)Scalar(db,tx,"""
                INSERT INTO local_alliance_board_comments(alliance_id,idx,reply_idx,character_id,publisher_alliance,publisher_abbr,content,created_ms,rule_revision)
                VALUES($1,$2,$3,$4,$5,$6,$7,$8,$9) RETURNING id
                """,alliance,idx,reply,character,own?.Alliance??0L,abbr,content,now,social.Settings.Revision)!;
            var members=MemberIds(db,tx,alliance);
            Emit(db,tx,members.Append(character),"board_add",alliance,id,now);
            Emit(db,tx,members.Where(m=>m!=character),"board_new",alliance,id,now);
            Audit(db,tx,character,"local_alliance_board_add",new{allianceId=alliance,idx,reply},now);
            return new(LocalAllianceCodes.Ok,Comments(db,tx,"b.id=$1",id)[0],reply>0?idx:0);
        });
    public LocalBoardComment? CommentById(long id){using var db=_data.OpenConnection();return Comments(db,null,"b.id=$1",id).FirstOrDefault();}
    // SpCommentDelReq: the author, or R4/officers/leader of the owning alliance (client CheckR4Permission). Deleting a
    // top-level comment removes its replies.
    public LocalAllianceResult DeleteComment(long account,long character,long alliance,int idx,int replyIdx)
        =>Mutate(account,character,(db,tx,now)=>
        {
            var found=Comments(db,tx,"b.alliance_id=$1 AND b.idx=$2 AND b.reply_idx=$3",alliance,idx,replyIdx).FirstOrDefault();
            if(found is null)return new LocalAllianceResult(CodeCommentNotFound);
            var member=Member(db,tx,character);
            if(found.Character!=character && !(member is not null && member.Alliance==alliance && Officer(member)))return new(LocalAllianceCodes.NoPermission);
            if(replyIdx>0)Exec(db,tx,"UPDATE local_alliance_board_comments SET deleted_ms=$4 WHERE alliance_id=$1 AND idx=$2 AND reply_idx=$3 AND deleted_ms IS NULL",alliance,idx,replyIdx,now);
            else Exec(db,tx,"UPDATE local_alliance_board_comments SET deleted_ms=$3 WHERE alliance_id=$1 AND idx=$2 AND deleted_ms IS NULL",alliance,idx,now);
            Audit(db,tx,character,"local_alliance_board_delete",new{allianceId=alliance,idx,replyIdx,author=found.Character},now);
            return new(LocalAllianceCodes.Ok,alliance);
        });
    // SpBoardSetReq: leader and titled officers of the owning alliance (client CheckOfficerPermission) open/close it.
    public LocalAllianceResult SetBoardState(long account,long character,long alliance,int state)
        =>Mutate(account,character,(db,tx,now)=>
        {
            var member=Member(db,tx,character);
            if(member is null || member.Alliance!=alliance)return new LocalAllianceResult(LocalAllianceCodes.NoPermission);
            if(LocalAllianceRules.Rank(member.Grade,member.Title)<LocalAllianceRules.Officer)return new(LocalAllianceCodes.NoPermission);
            if(state is not (BoardOpen or BoardClose))return new(LocalAllianceCodes.BadParam);
            Exec(db,tx,"INSERT INTO local_alliance_board(alliance_id,state,updated_ms) VALUES($1,$2,$3) ON CONFLICT(alliance_id) DO UPDATE SET state=$2,updated_ms=$3",alliance,state,now);
            Audit(db,tx,character,"local_alliance_board_state",new{allianceId=alliance,state},now);
            return new(LocalAllianceCodes.Ok,alliance);
        });
    public int BoardStateOf(long alliance){using var db=_data.OpenConnection();return BoardState(db,null,alliance);}

    // ---------------- calendar ----------------
    private static LocalScheduleItem[] Schedule(NpgsqlConnection db,NpgsqlTransaction? tx,string where,params object?[] args)
    {
        using var c=Cmd(db,tx,$"""
            SELECT s.id,s.alliance_id,s.creator_id,coalesce(c.name,''),s.name,s.time_s,s.description,s.confirm,s.reminding,s.server_id,s.pos_x,s.pos_y
            FROM local_alliance_schedule s LEFT JOIN characters c ON c.id=s.creator_id WHERE s.deleted_ms IS NULL AND {where} ORDER BY s.time_s,s.id
            """,args);
        using var r=c.ExecuteReader();var list=new List<LocalScheduleItem>();
        while(r.Read())list.Add(new(r.GetInt32(0),r.GetInt64(1),r.GetInt64(2),r.GetString(3),r.GetString(4),r.GetInt64(5),r.GetString(6),r.GetBoolean(7),r.GetInt32(8),
            r.GetInt32(9),r.IsDBNull(10)?null:r.GetFloat(10),r.IsDBNull(11)?null:r.GetFloat(11)));
        return list.ToArray();
    }
    public LocalScheduleItem[] ScheduleOf(long alliance,long from,long to)
    {
        using var db=_data.OpenConnection();
        return Schedule(db,null,"s.alliance_id=$1 AND s.time_s>=$2 AND s.time_s<=$3",alliance,from,to);
    }
    public LocalScheduleItem? ScheduleItem(long id){using var db=_data.OpenConnection();return Schedule(db,null,"s.id=$1",(int)id).FirstOrDefault();}
    // AsCreateScheduleItemReq: Information category (R4/officers/leader), name 1..maxNameChars, time in the future,
    // at most dailyMax entries per alliance and UTC day of the event, no second entry at the same second.
    public LocalAllianceResult CreateSchedule(long account,long character,string? name,long time,string? desc,bool confirm,int checkTm,int reminding,int serverId,float? x,float? y)
        =>Mutate(account,character,(db,tx,now)=>
        {
            var social=Social;
            var member=Member(db,tx,character);
            if(member is null)return new LocalAllianceResult(LocalAllianceCodes.NoAlliance);
            if(!HasCategory(db,tx,member,CategoryInformation))return new(LocalAllianceCodes.NoPermission);
            name=name?.Trim();desc??="";
            if(string.IsNullOrEmpty(name) || name.Length>social.Settings.ScheduleNameChars || desc.Length>social.Settings.ScheduleDescChars || reminding is <0 or >1440)
                return new(LocalAllianceCodes.BadParam);
            if(time<=now/1000 || time>now/1000+400L*86400)return new(CodeScheduleTime);
            var day=LocalResetClock.Utc.DayIndex(time*1000);
            var sameDay=Schedule(db,tx,"s.alliance_id=$1 AND s.time_s>=$2 AND s.time_s<$3",member.Alliance,
                LocalResetClock.Utc.DayStartMs(day)/1000,LocalResetClock.Utc.DayStartMs(day+1)/1000);
            if(sameDay.Length>=social.Settings.ScheduleDailyMax)return new(CodeScheduleDailyMax);
            if(sameDay.Any(s=>s.TimeSeconds==time))return new(CodeScheduleRepeat);
            var id=(int)Scalar(db,tx,"""
                INSERT INTO local_alliance_schedule(alliance_id,creator_id,name,description,time_s,confirm,check_tm,reminding,server_id,pos_x,pos_y,created_ms,rule_revision)
                VALUES($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11,$12,$13) RETURNING id
                """,member.Alliance,character,name,desc,time,confirm,checkTm,reminding,serverId,x,y,now,social.Settings.Revision)!;
            Audit(db,tx,character,"local_alliance_schedule_create",new{allianceId=member.Alliance,id,name,time},now);
            return new(LocalAllianceCodes.Ok,member.Alliance);
        });
    public LocalAllianceResult DeleteSchedule(long account,long character,int id)
        =>Mutate(account,character,(db,tx,now)=>
        {
            var member=Member(db,tx,character);
            if(member is null)return new LocalAllianceResult(LocalAllianceCodes.NoAlliance);
            if(!HasCategory(db,tx,member,CategoryInformation))return new(LocalAllianceCodes.NoPermission);
            if(Exec(db,tx,"UPDATE local_alliance_schedule SET deleted_ms=$3 WHERE id=$1 AND alliance_id=$2 AND deleted_ms IS NULL",id,member.Alliance,now)!=1)return new(LocalAllianceCodes.BadParam);
            Audit(db,tx,character,"local_alliance_schedule_delete",new{allianceId=member.Alliance,id},now);
            return new(LocalAllianceCodes.Ok,member.Alliance);
        });
    // Reminder (ApiAsScheduleBeginNtf) once per entry when RemidingMinutes before its time is reached (lazy, every delivery).
    public int DueScheduleReminders()
    {
        if(Rules.Social is not {Settings.Schedule:true})return 0;
        using var probe=_data.OpenConnection();var nowS=Now/1000;
        if(Scalar(probe,null,"SELECT EXISTS(SELECT 1 FROM local_alliance_schedule WHERE deleted_ms IS NULL AND NOT reminded AND reminding>0 AND time_s-reminding*60<=$1 AND time_s>$1)",nowS) is not true)return 0;
        return Locked((db,tx,now)=>
        {
            var due=Schedule(db,tx,"NOT s.reminded AND s.reminding>0 AND s.time_s-s.reminding*60<=$1 AND s.time_s>$1",now/1000);
            foreach(var s in due)
            {
                Exec(db,tx,"UPDATE local_alliance_schedule SET reminded=true WHERE id=$1",s.Id);
                Emit(db,tx,MemberIds(db,tx,s.Alliance),"schedule_begin",s.Alliance,s.Id,now);
            }
            return due.Length;
        });
    }
}

public sealed partial class LocalAllianceWire
{
    private static readonly HashSet<string> BoardApis=new(StringComparer.Ordinal){"ApiSpBoardSetReq","ApiSpCommentBoardReq","ApiSpCommentAddReq","ApiSpCommentDelReq","ApiSpCommentTipOffReq"};
    private static readonly HashSet<string> ScheduleApis=new(StringComparer.Ordinal){"ApiAsScheduleReq","ApiAsCreateScheduleItemReq","ApiAsDelScheduleItemReq"};
    private bool HandlesBoard(string api)=>store.Rules.Social is {} s && (s.Settings.Board && BoardApis.Contains(api) || s.Settings.Schedule && ScheduleApis.Contains(api));

    private static Dictionary<string,object?> Space(long alliance)=>new(){["OwnerId"]=alliance,["Type"]=LocalAllianceStore.SpaceAlliance};
    private Dictionary<string,object?> Comment(LocalBoardComment c,IEnumerable<LocalBoardComment>? replies=null)
    {
        var publisher=new Dictionary<string,object?>{["UserId"]=Wire(c.Character),["Name"]=c.Name,["Avatar"]=LocalAvatar.Of(c.Character,"1"),["AsId"]=c.PublisherAlliance,["AsAbbr"]=c.PublisherAbbr};
        return new()
        {
            ["Idx"]=c.ReplyIdx>0?c.ReplyIdx:c.Idx,["Ts"]=c.CreatedMs,["Content"]=c.Content,["Publisher"]=publisher,
            ["Reply"]=(replies??[]).Select(r=>(object)Comment(r)).ToArray()
        };
    }
    private Dictionary<string,object?> ScheduleItem(LocalScheduleItem s)
    {
        var item=new Dictionary<string,object?>
        {
            ["ID"]=s.Id,["CreatorID"]=Wire(s.Creator),["CreatorName"]=s.CreatorName,["Name"]=s.Name,["Time"]=s.TimeSeconds,["Desc"]=s.Desc,
            ["Confirm"]=s.Confirm,["RemidingMinutes"]=s.Reminding,["Status"]=0,["AllianceID"]=s.Alliance,["ReadyCheckID"]=0L,["ServerId"]=s.ServerId
        };
        if(s.X is {} x && s.Y is {} y)item["Pos"]=new Dictionary<string,object?>{["X"]=x,["Y"]=y};
        return item;
    }
    private static long SpaceOwner(IReadOnlyDictionary<string,object?>? f)
        =>f?.GetValueOrDefault("SpaceId") is IReadOnlyDictionary<string,object?> s && L(s,"Type")==LocalAllianceStore.SpaceAlliance?L(s,"OwnerId"):0;
    private static IReadOnlyDictionary<string,object?>? Sub(IReadOnlyDictionary<string,object?>? f,string key)=>f?.GetValueOrDefault(key) as IReadOnlyDictionary<string,object?>;

    private byte[]? BoardReply(VersionedProtocolAdapter.GatewayFrame request,(long Account,long Character) owner)
    {
        if(request.ApiName is not {} api || !HandlesBoard(api))return null;
        var f=request.Fields;var (account,me)=owner;
        switch(api)
        {
            case "ApiSpCommentBoardReq":
            {
                var alliance=SpaceOwner(f);
                var page=alliance==0?null:store.Board(alliance,f?.GetValueOrDefault("CliEdge") is null?null:(int)L(f,"CliEdge"),(int)L(f,"Limit"));
                if(page is null)return Ack(request,LocalAllianceCodes.NotFound);
                var fields=new Dictionary<string,object?>
                {
                    ["Board"]=new Dictionary<string,object?>{["SpaceId"]=Space(alliance),["State"]=page.State},
                    ["List"]=page.Top.Select(t=>(object)Comment(t,page.Replies.GetValueOrDefault(t.Idx))).ToArray()
                };
                if(page.MaxIdx>0){fields["MaxIdx"]=page.MaxIdx;fields["MinIdx"]=page.MinIdx;}
                return protocol.Frame("ApiSpCommentBoardAck",fields);
            }
            case "ApiSpCommentAddReq":
            {
                var alliance=SpaceOwner(f);
                if(alliance==0)return Ack(request,LocalAllianceCodes.BadParam);
                var added=store.AddComment(account,me,alliance,S(f,"Content"),(int)L(Sub(f,"To"),"Idx"));
                return Ack(request,added.Code);
            }
            case "ApiSpCommentDelReq":
            {
                var alliance=SpaceOwner(f);var ver=Sub(f,"Ver");
                return Ack(request,alliance==0?LocalAllianceCodes.BadParam:store.DeleteComment(account,me,alliance,(int)L(ver,"Idx"),(int)L(ver,"ReplyIdx")).Code);
            }
            case "ApiSpCommentTipOffReq":return Ack(request,LocalAllianceCodes.Ok); // own rule: report is acknowledged only (UI shows the success text)
            case "ApiSpBoardSetReq":
            {
                var board=Sub(f,"Board");var alliance=SpaceOwner(board);
                var code=alliance==0?LocalAllianceCodes.BadParam:store.SetBoardState(account,me,alliance,(int)L(board,"State")).Code;
                return code!=LocalAllianceCodes.Ok?Ack(request,code):protocol.Frame("ApiSpBoardSetAck",new Dictionary<string,object?>{["SpaceId"]=Space(alliance),["State"]=store.BoardStateOf(alliance)});
            }
            case "ApiAsScheduleReq":
            {
                var alliance=store.AllianceOf(me);var from=L(f,"StartTime");var to=f?.GetValueOrDefault("EndTime") is null?long.MaxValue:L(f,"EndTime");
                return protocol.Frame("ApiAsScheduleAck",new Dictionary<string,object?>{["Schedule"]=(alliance==0?[]:store.ScheduleOf(alliance,from,to)).Select(s=>(object)ScheduleItem(s)).ToArray()});
            }
            case "ApiAsCreateScheduleItemReq":
            {
                var pos=Sub(f,"Pos");
                float? x=pos is null?null:Convert.ToSingle(pos.GetValueOrDefault("X")??0f);float? y=pos is null?null:Convert.ToSingle(pos.GetValueOrDefault("Y")??0f);
                return Ack(request,store.CreateSchedule(account,me,S(f,"Name"),L(f,"Time"),S(f,"Desc"),B(f,"Confirm"),(int)L(f,"CheckTm"),(int)L(f,"RemidingMinutes"),(int)L(f,"ServerId"),x,y).Code);
            }
            case "ApiAsDelScheduleItemReq":return Ack(request,store.DeleteSchedule(account,me,(int)L(f,"ID")).Code);
        }
        return null;
    }
    private byte[] BoardFrame(LocalAllianceEvent e,long me)
    {
        if(store.Rules.Social is not {} social)return [];
        switch(e.Kind)
        {
            case "board_add" when social.Settings.Board:
            {
                if(store.CommentById(e.Subject) is not {} c)return [];
                var fields=new Dictionary<string,object?>{["SpaceId"]=Space(c.Alliance),["Comment"]=Comment(c)};
                if(c.ReplyIdx>0)fields["CIdx"]=c.Idx;
                return protocol.Frame("ApiSpCommentAddNtf",fields);
            }
            case "board_new" when social.Settings.Board:
                return store.AllianceOf(me)==e.Alliance?protocol.Frame("ApiSpCommentNewNtf",new Dictionary<string,object?>{["SpaceId"]=Space(e.Alliance)}):[];
            case "schedule_begin" when social.Settings.Schedule:
            {
                if(store.AllianceOf(me)!=e.Alliance || store.ScheduleItem(e.Subject) is not {} s)return [];
                var minutes=Math.Max(0,(s.TimeSeconds-store.Now/1000+59)/60);
                return protocol.Frame("ApiAsScheduleBeginNtf",new Dictionary<string,object?>{["AsId"]=e.Alliance,["CountDown"]=minutes,["Schedule"]=ScheduleItem(s)});
            }
        }
        return [];
    }
}
