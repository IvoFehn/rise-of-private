using System.Globalization;
using System.Text.Json;
using Npgsql;
using Rok.Persistence;
using Rok.CityUpgradeV286;
using Rok.ConstructionV231;
using Rok.ResourceBuildingsV346;

// Own rule local-alliance-v1, alliance help (API 2043-2050, 2169, 8411/8412).
// A request targets one running owned job: a city upgrade, a new construction
// (also Farm/Sawmill), a normal research or a healing (type 4, target = the
// hospital building id the client sent with the healing). Each member helps a request at most once; each help
// shortens the job's current deadline by max(minimumSeconds, percent of the
// job's original duration), capped by the remaining time. The number of helps
// is buildingfunction_alliancecenter.HelpCnt of the requester's Alliance Center
// level (gdconst Alliance_InitHelpCnt without a center).
public sealed partial class LocalAllianceStore
{
    public const int HelpBuilding=1,HelpTechnique=3,HelpHealing=4;
    private sealed record HelpJob(string Kind,long Id,long Deadline,long Duration);

    // The running job of a wire target, or null.
    private static HelpJob? FindJob(NpgsqlConnection db,NpgsqlTransaction tx,long character,int type,string target,bool forUpdate)
    {
        var lockSql=forUpdate?" FOR UPDATE":"";
        if(type==HelpTechnique)
        {
            if(Scalar(db,tx,"SELECT to_regclass('public.technique_researches') IS NOT NULL") is not true)return null;
            using var c=Cmd(db,tx,"SELECT id,due_ms,cost_ms FROM technique_researches WHERE character_id=$1 AND technique_id=$2 AND completed_ms IS NULL"+lockSql,character,target);
            using var r=c.ExecuteReader();if(!r.Read())return null;
            var id=r.GetInt64(0);var due=r.GetInt64(1);var cost=r.GetInt64(2);r.Close();
            return new(LocalHelpEffects.Research,id,due,checked(cost+LocalHelpEffects.Reduction(db,tx,LocalHelpEffects.Research,id)));
        }
        if(type==HelpHealing)
        {
            if(Scalar(db,tx,"SELECT to_regclass('public.local_healing_jobs') IS NOT NULL") is not true)return null;
            using var c=Cmd(db,tx,"SELECT id,due_ms,total_ms FROM local_healing_jobs WHERE character_id=$1 AND building_id=$2 AND state='queued'"+lockSql,character,target);
            using var r=c.ExecuteReader();return r.Read()?new(LocalHelpEffects.Healing,r.GetInt64(0),r.GetInt64(1),r.GetInt64(2)):null;
        }
        if(type!=HelpBuilding)return null;
        var stored=target=="local-town-center"?"1":target;
        if(Scalar(db,tx,"SELECT to_regclass('public.native_city_upgrade_v286_jobs') IS NOT NULL") is true)
        {
            using var c=Cmd(db,tx,"SELECT j.id,b.build_end_ms,j.duration_ms FROM native_city_upgrade_v286_jobs j JOIN buildings b ON b.character_id=j.character_id AND b.id=j.building_id AND b.state=2 WHERE j.character_id=$1 AND j.building_id=$2 AND j.state='upgrading'"+(forUpdate?" FOR UPDATE OF j,b":""),character,stored);
            using var r=c.ExecuteReader();if(r.Read() && !r.IsDBNull(1))return new(LocalHelpEffects.City,r.GetInt64(0),r.GetInt64(1),r.GetInt64(2));
        }
        if(Scalar(db,tx,"SELECT to_regclass('public.native_construction_v231_jobs') IS NOT NULL") is true)
        {
            using var c=Cmd(db,tx,"SELECT j.id,b.build_end_ms,j.duration_ms FROM native_construction_v231_jobs j JOIN buildings b ON b.character_id=j.character_id AND b.id=j.building_id AND b.state=3 WHERE j.character_id=$1 AND j.building_id=$2 AND j.state='building'"+(forUpdate?" FOR UPDATE OF j,b":""),character,stored);
            using var r=c.ExecuteReader();if(r.Read() && !r.IsDBNull(1))return new(LocalHelpEffects.Construction,r.GetInt64(0),r.GetInt64(1),r.GetInt64(2));
        }
        if(Scalar(db,tx,"SELECT to_regclass('public.native_resource_build_v319_jobs') IS NOT NULL") is true)
        {
            using var c=Cmd(db,tx,"SELECT j.id,b.build_end_ms,j.duration_ms FROM native_resource_build_v319_jobs j JOIN buildings b ON b.character_id=j.character_id AND b.id=j.building_id AND b.state=3 WHERE j.character_id=$1 AND j.building_id=$2 AND j.state='building'"+(forUpdate?" FOR UPDATE OF j,b":""),character,stored);
            using var r=c.ExecuteReader();if(r.Read() && !r.IsDBNull(1))return new(LocalHelpEffects.Resource,r.GetInt64(0),r.GetInt64(1),r.GetInt64(2));
        }
        return null;
    }

    private static LocalHelpRequest ReadRequest(NpgsqlDataReader r)=>new(r.GetInt64(0),r.GetString(1),r.GetInt64(2),r.GetInt64(3),r.GetInt32(4),r.GetString(5),
        r.GetString(6),r.GetInt64(7),r.GetInt32(8),r.GetInt32(9),r.GetInt32(10),r.GetInt32(11),r.GetInt64(12));
    private const string RequestColumns="id,help_key,alliance_id,character_id,type,target,job_kind,job_id,level,sub_type,max_count,help_count,created_ms";

    // Open requests, after closing those whose job ended (completed elsewhere).
    private static List<LocalHelpRequest> OpenRequests(NpgsqlConnection db,NpgsqlTransaction tx,string where,params object?[] args)
    {
        var list=new List<LocalHelpRequest>();
        using(var c=Cmd(db,tx,$"SELECT {RequestColumns} FROM local_alliance_help_requests WHERE closed_ms IS NULL AND {where} ORDER BY id",args))
        using(var r=c.ExecuteReader())while(r.Read())list.Add(ReadRequest(r));
        return list;
    }
    private static bool JobRunning(NpgsqlConnection db,NpgsqlTransaction tx,LocalHelpRequest request)
        =>FindJob(db,tx,request.Character,request.Type,request.Target,false) is {} job && job.Kind==request.JobKind && job.Id==request.JobId;
    private List<LocalHelpRequest> Live(NpgsqlConnection db,NpgsqlTransaction tx,List<LocalHelpRequest> requests,long now)
    {
        var live=new List<LocalHelpRequest>();
        foreach(var request in requests)
        {
            if(request.Count<request.Max && JobRunning(db,tx,request)){live.Add(request);continue;}
            Exec(db,tx,"UPDATE local_alliance_help_requests SET closed_ms=$2 WHERE id=$1 AND closed_ms IS NULL",request.Id,now);
        }
        return live;
    }

    public int RequestHelp(long account,long character,int type,string? target,int level,int subType)
        =>Mutate(account,character,(db,tx,now)=>
        {
            if(!Rules.Settings.HelpEnabled)return LocalAllianceCodes.ApiForbid;
            var member=Member(db,tx,character);
            if(member is null)return LocalAllianceCodes.NoAlliance;
            if(type is not (HelpBuilding or HelpTechnique or HelpHealing) || string.IsNullOrEmpty(target) || target.Length>128)return LocalAllianceCodes.BadParam;
            var job=FindJob(db,tx,character,type,target,true);
            if(job is null || job.Deadline<=now)return LocalAllianceCodes.ApiForbid;
            if(Scalar(db,tx,"SELECT EXISTS(SELECT 1 FROM local_alliance_help_requests WHERE job_kind=$1 AND job_id=$2 AND closed_ms IS NULL)",job.Kind,job.Id) is true)
                return LocalAllianceCodes.Ok;
            var center=Scalar(db,tx,"SELECT max(level) FROM buildings WHERE character_id=$1 AND kind='16' AND coalesce(state,1) IN (1,2)",character) as int? ?? 0;
            var max=Rules.HelpCount(center);
            Exec(db,tx,"INSERT INTO local_alliance_help_requests(help_key,alliance_id,character_id,type,target,job_kind,job_id,level,sub_type,max_count,created_ms,rule_revision) VALUES($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11,$12)",
                Guid.NewGuid().ToString("N"),member.Alliance,character,type,target,job.Kind,job.Id,level,subType,max,now,Rules.Settings.Revision);
            Emit(db,tx,[character],"help_mine",member.Alliance,character,now);
            Emit(db,tx,[character],"help_progress",member.Alliance,character,now);
            Emit(db,tx,MemberIds(db,tx,member.Alliance).Where(m=>m!=character),"help_can",member.Alliance,character,now);
            return LocalAllianceCodes.Ok;
        });

    // Requests the helper can still help (not own, not helped yet).
    public LocalHelpRequest[] Helpable(long character)
    {
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();
        var member=Member(db,tx,character);
        if(member is null){tx.Commit();return [];}
        var result=Live(db,tx,OpenRequests(db,tx,"alliance_id=$1 AND character_id<>$2 AND NOT EXISTS(SELECT 1 FROM local_alliance_helps h WHERE h.request_id=local_alliance_help_requests.id AND h.helper_id=$2)",member.Alliance,character),Now);
        tx.Commit();return result.ToArray();
    }
    public LocalHelpRequest[] OwnRequests(long character)
    {
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();
        var result=Live(db,tx,OpenRequests(db,tx,"character_id=$1",character),Now);tx.Commit();return result.ToArray();
    }
    public LocalHelpRequest? OwnRequest(long character,int type,string target)=>OwnRequests(character).FirstOrDefault(r=>r.Type==type && r.Target==target);
    public int HelpsToday(long character)
    {
        using var db=_data.OpenConnection();var now=Now;
        return checked((int)(long)Scalar(db,null,"SELECT count(*) FROM local_alliance_helps WHERE helper_id=$1 AND helped_ms>=$2",character,now-now%86_400_000)!);
    }

    // Per-help reduction of one job (own rule), capped by the remaining time.
    public long Reduction(long duration,long remaining)
    {
        var percent=duration*Rules.Settings.HelpPercent/100;
        return Math.Max(0,Math.Min(remaining,Math.Max(Rules.Settings.HelpMinimumSeconds*1000L,percent)));
    }

    // Helps the given requests (all helpable ones when keys is empty), each in its own transaction.
    public LocalHelpOutcome Help(long account,long helper,IReadOnlyCollection<string> keys)
    {
        if(!Rules.Settings.HelpEnabled)return new(LocalAllianceCodes.ApiForbid,0);
        var targets=keys.Count==0?Helpable(helper).Select(r=>r.Key).ToArray():keys.Distinct().ToArray();
        var helped=0;var code=LocalAllianceCodes.Ok;
        foreach(var key in targets)
        {
            var result=Mutate(account,helper,(db,tx,now)=>HelpOne(db,tx,helper,key,now));
            if(result==LocalAllianceCodes.Ok)helped++;else if(keys.Count>0)code=result;
        }
        if(helped>0 || keys.Count==0)
            Mutate(account,helper,(db,tx,now)=>{if(Member(db,tx,helper) is {} m)Emit(db,tx,[helper],"help_can",m.Alliance,helper,now);return 0;});
        return new(helped>0?LocalAllianceCodes.Ok:code,helped);
    }

    private int HelpOne(NpgsqlConnection db,NpgsqlTransaction tx,long helper,string key,long now)
    {
        var member=Member(db,tx,helper);
        if(member is null)return LocalAllianceCodes.NoAlliance;
        LocalHelpRequest? request;
        using(var c=Cmd(db,tx,$"SELECT {RequestColumns} FROM local_alliance_help_requests WHERE help_key=$1 AND closed_ms IS NULL FOR UPDATE",key))
        using(var r=c.ExecuteReader())request=r.Read()?ReadRequest(r):null;
        if(request is null || request.Alliance!=member.Alliance || request.Character==helper)return LocalAllianceCodes.BadParam;
        if(Scalar(db,tx,"SELECT EXISTS(SELECT 1 FROM local_alliance_helps WHERE request_id=$1 AND helper_id=$2)",request.Id,helper) is true)return LocalAllianceCodes.ApiForbid;
        // Lock order: advisory lock, helper, requester (job stores lock only the requester).
        Scalar(db,tx,"SELECT id FROM characters WHERE id=$1 FOR UPDATE",request.Character);
        var job=FindJob(db,tx,request.Character,request.Type,request.Target,true);
        if(job is null || job.Kind!=request.JobKind || job.Id!=request.JobId || job.Deadline<=now || request.Count>=request.Max)
        {
            Exec(db,tx,"UPDATE local_alliance_help_requests SET closed_ms=$2 WHERE id=$1",request.Id,now);
            Emit(db,tx,[request.Character],"help_mine",request.Alliance,helper,now);
            return LocalAllianceCodes.ApiForbid;
        }
        var reduction=Reduction(job.Duration,job.Deadline-now);
        if(reduction<=0)return LocalAllianceCodes.ApiForbid;
        var after=checked(job.Deadline-reduction);
        var revision=Scalar(db,tx,"SELECT to_regclass('public.native_item_continuations') IS NOT NULL") is true
            ?(long)Scalar(db,tx,"SELECT coalesce(max(revision),0)::bigint FROM native_item_continuations WHERE character_id=$1",request.Character)!:0L;
        var operation=Guid.NewGuid().ToString("N");
        switch(job.Kind)
        {
            case LocalHelpEffects.City:
            {
                if(Exec(db,tx,"UPDATE buildings SET build_end_ms=$3 WHERE character_id=$1 AND build_end_ms=$2 AND state=2 AND id=(SELECT building_id FROM native_city_upgrade_v286_jobs WHERE id=$4)",request.Character,job.Deadline,after,job.Id)!=1)
                    throw new InvalidDataException("Helped city upgrade building changed");
                CityUpgradeJob row;
                using(var c=Cmd(db,tx,"SELECT "+CityUpgradeStore.JobColumns+" FROM native_city_upgrade_v286_jobs WHERE id=$1",job.Id))
                using(var r=c.ExecuteReader()){r.Read();row=CityUpgradeStore.ReadJob(r);}
                Exec(db,tx,"INSERT INTO native_city_upgrade_v286_outbox(job_id,character_id,kind,payload,created_ms) VALUES($1,$2,$3,$4::jsonb,$5)",
                    job.Id,request.Character,"help:"+operation,JsonSerializer.Serialize(row with{EffectiveDue=after}),now);
                break;
            }
            case LocalHelpEffects.Construction:
            {
                if(Exec(db,tx,"UPDATE buildings SET build_end_ms=$3 WHERE character_id=$1 AND build_end_ms=$2 AND state=3 AND id=(SELECT building_id FROM native_construction_v231_jobs WHERE id=$4)",request.Character,job.Deadline,after,job.Id)!=1)
                    throw new InvalidDataException("Helped construction building changed");
                ConstructionJob row;
                using(var c=Cmd(db,tx,"SELECT id,account_id,character_id,building_id,type,x,y,start_ms,due_ms,duration_ms,state,rule_revision,terms::text,terms_sha256 FROM native_construction_v231_jobs WHERE id=$1",job.Id))
                using(var r=c.ExecuteReader()){r.Read();row=new(r.GetInt64(0),r.GetInt64(1),r.GetInt64(2),r.GetString(3),r.GetInt32(4),r.GetInt32(5),r.GetInt32(6),r.GetInt64(7),r.GetInt64(8),r.GetInt64(9),r.GetString(10),r.GetString(11),r.GetString(12),r.GetString(13));}
                Exec(db,tx,"INSERT INTO native_construction_v231_outbox(job_id,character_id,kind,payload,created_ms) VALUES($1,$2,$3,$4::jsonb,$5)",
                    job.Id,request.Character,"help:"+operation,JsonSerializer.Serialize(row with{Due=after}),now);
                break;
            }
            case LocalHelpEffects.Resource:
            {
                if(Exec(db,tx,"UPDATE buildings SET build_end_ms=$3 WHERE character_id=$1 AND build_end_ms=$2 AND state=3 AND id=(SELECT building_id FROM native_resource_build_v319_jobs WHERE id=$4)",request.Character,job.Deadline,after,job.Id)!=1)
                    throw new InvalidDataException("Helped resource building changed");
                ResourceBuildingJob row;
                using(var c=Cmd(db,tx,"SELECT id,account_id,character_id,building_id,type,x,y,start_ms,due_ms,duration_ms,state,rule_revision,terms::text,terms_sha256 FROM native_resource_build_v319_jobs WHERE id=$1",job.Id))
                using(var r=c.ExecuteReader()){r.Read();row=new(r.GetInt64(0),r.GetInt64(1),r.GetInt64(2),r.GetString(3),r.GetInt32(4),r.GetInt32(5),r.GetInt32(6),r.GetInt64(7),r.GetInt64(8),r.GetInt64(9),r.GetString(10),r.GetString(11),r.GetString(12),r.GetString(13));}
                Exec(db,tx,"INSERT INTO native_resource_build_v319_outbox(job_id,character_id,kind,payload,created_ms) VALUES($1,$2,$3,$4::jsonb,$5)",
                    job.Id,request.Character,"help:"+operation,JsonSerializer.Serialize(row with{Due=after}),now);
                break;
            }
            case LocalHelpEffects.Healing:
                LocalHospitalStore.ApplyHelp(db,tx,request.Character,job.Id,job.Deadline,after,now);
                break;
            default:
            {
                if(Exec(db,tx,"UPDATE technique_researches SET due_ms=$2,cost_ms=cost_ms-$3 WHERE id=$1 AND due_ms=$4 AND completed_ms IS NULL",job.Id,after,reduction,job.Deadline)!=1 ||
                   Exec(db,tx,"UPDATE durable_jobs SET due_ms=$3 WHERE character_id=$1 AND payload->>'researchId'=$2 AND kind='technique_upgrade' AND completed_ms IS NULL AND due_ms=$4",request.Character,job.Id.ToString(System.Globalization.CultureInfo.InvariantCulture),after,job.Deadline)!=1)
                    throw new InvalidDataException("Helped research changed");
                Emit(db,tx,[request.Character],"technique",request.Alliance,job.Id,now);
                break;
            }
        }
        Exec(db,tx,"INSERT INTO local_alliance_help_effects(job_kind,job_id,character_id,request_id,helper_id,reduction_ms,before_due,after_due,item_revision,committed_ms,rule_revision) VALUES($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11)",
            job.Kind,job.Id,request.Character,request.Id,helper,reduction,job.Deadline,after,revision,now,Rules.Settings.Revision);
        Exec(db,tx,"INSERT INTO local_alliance_helps(request_id,helper_id,reduction_ms,helped_ms) VALUES($1,$2,$3,$4)",request.Id,helper,reduction,now);
        var count=request.Count+1;
        Exec(db,tx,"UPDATE local_alliance_help_requests SET help_count=$2,closed_ms=CASE WHEN $2>=max_count THEN $3 ELSE NULL END WHERE id=$1",request.Id,count,now);
        Emit(db,tx,[request.Character],"help_progress",request.Alliance,helper,now);
        Emit(db,tx,[request.Character],"help_mine",request.Alliance,helper,now);
        if(count>=request.Max)Emit(db,tx,MemberIds(db,tx,request.Alliance).Where(m=>m!=request.Character && m!=helper),"help_can",request.Alliance,helper,now);
        Audit(db,tx,helper,"local_alliance_help",new{requestId=request.Id,requester=request.Character,job=job.Kind,jobId=job.Id,reductionMs=reduction,beforeDue=job.Deadline,afterDue=after},now);
        return LocalAllianceCodes.Ok;
    }

    // Node of a research for the requester's client after a help (null when no longer running).
    public Dictionary<string,object?>? ResearchNode(long character,long research)
    {
        using var db=_data.OpenConnection();
        using var c=Cmd(db,null,"SELECT r.technique_id,r.type,r.from_level,r.started_ms,r.due_ms,r.cost_ms FROM technique_researches r WHERE r.id=$1 AND r.character_id=$2 AND r.completed_ms IS NULL",research,character);
        using var r=c.ExecuteReader();if(!r.Read())return null;
        return new(){["Id"]=r.GetString(0),["Type"]=r.GetInt32(1),["Level"]=r.GetInt32(2),["TotalTime"]=r.GetInt64(5),
            ["LeftTime"]=Math.Max(0,r.GetInt64(4)-Now),["StartTime"]=r.GetInt64(3)};
    }

    // ---- chat (game socket, world channel = kingdom) ----
    public LocalChatMessage? Chat(long account,long character,string? content)
    {
        if(!Rules.Settings.ChatEnabled || string.IsNullOrWhiteSpace(content) || content.Length>Rules.Settings.ChatMaxLength)return null;
        return Mutate(account,character,(db,tx,now)=>
        {
            var player=Player(db,tx,character)!;
            var id=(long)Scalar(db,tx,"INSERT INTO local_chat_messages(channel,channel_id,character_id,name,alliance_id,abbr,content,created_ms) VALUES('world',$1,$2,$3,$4,$5,$6,$7) RETURNING id",
                (long)player.Kingdom,character,player.Name,player.Alliance,player.AllianceAbbr,content,now)!;
            var recipients=new List<long>();
            foreach(var online in LocalAllianceOnline.Characters.Where(c=>c!=character))
                if(Scalar(db,tx,"SELECT kingdom_id FROM characters WHERE id=$1",online) is int k && k==player.Kingdom)recipients.Add(online);
            Emit(db,tx,recipients,"chat",player.Alliance,id,now);
            return new LocalChatMessage(id,"world",player.Kingdom,character,player.Name,player.Alliance,player.AllianceAbbr,content,now);
        });
    }
    public LocalChatMessage? ChatMessage(long id)
    {
        using var db=_data.OpenConnection();
        using var c=Cmd(db,null,"SELECT id,channel,channel_id,character_id,name,alliance_id,abbr,content,created_ms FROM local_chat_messages WHERE id=$1",id);
        using var r=c.ExecuteReader();
        return r.Read()?new(r.GetInt64(0),r.GetString(1),r.GetInt64(2),r.GetInt64(3),r.GetString(4),r.GetInt64(5),r.GetString(6),r.GetString(7),r.GetInt64(8)):null;
    }
    public LocalChatMessage[] ChatRoom(long character)
    {
        using var db=_data.OpenConnection();
        var kingdom=(long)(int)Scalar(db,null,"SELECT kingdom_id FROM characters WHERE id=$1",character)!;
        using var c=Cmd(db,null,"SELECT id,channel,channel_id,character_id,name,alliance_id,abbr,content,created_ms FROM (SELECT * FROM local_chat_messages WHERE channel='world' AND channel_id=$1 ORDER BY id DESC LIMIT $2) t ORDER BY id",kingdom,Rules.Settings.ChatRoomHistory);
        using var r=c.ExecuteReader();var list=new List<LocalChatMessage>();
        while(r.Read())list.Add(new(r.GetInt64(0),r.GetString(1),r.GetInt64(2),r.GetInt64(3),r.GetString(4),r.GetInt64(5),r.GetString(6),r.GetString(7),r.GetInt64(8)));
        return list.ToArray();
    }
}
