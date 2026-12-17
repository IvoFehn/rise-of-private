using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Npgsql;
using Rok.ProtocolInputs;

namespace Rok.Persistence;

// Normal technique research. The client identifies a technique by its declared
// type, so the wire id is the decimal string of that type; the level is carried
// separately by the node and by this character's own stored state.
//
// Named local policies, none of them claimed as an original server rule:
//   * exactly one research at a time (TechniqueExecutionPolicy.MaxActive);
//   * BuildLevel is read as the required Academy/Campus level, which is what
//     the original client resolves via const_pb.Campus;
//   * a declared PreType/PreLevel is read as an exact type/level prerequisite
//     inside this same table and schema;
//   * declared costs and the declared CostTime are used verbatim, with no
//     rounding or discount; only when the own rule local-research-v1 has
//     configured LocalBuffs, the completed techniques' Research_Speed (2100)
//     shortens CostTime with the original client formula (LocalBuffs);
//   * one durable job completes a research exactly once and writes one outbox
//     event. Cancellation, refunds, offline behaviour and instant completion
//     remain unrecovered and are refused by name.
public sealed class ResearchTaskStore : IDisposable
{
    private const int Revision=VerifiedNativeAdditiveMigrations.TechniqueRevision;
    private const string ActiveKind="technique_upgrade";
    private static readonly string Sql=LoadSql();
    private static readonly string SqlChecksum=Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Sql))).ToLowerInvariant();
    private readonly NpgsqlDataSource _data;
    private readonly NativeBasisRules _rules;
    private readonly TimeProvider _clock;
    public ResearchTaskStore(string connection,NativeBasisRules rules,TimeProvider? clock=null)
    {
        var config=new NpgsqlConnectionStringBuilder(connection);
        if(config.Host!="127.0.0.1" || string.IsNullOrWhiteSpace(config.Password))throw new ArgumentException("Authenticated loopback research store required");
        rules.RequireAcceptedClientDisplay();
        if(rules.Techniques is null)throw new InvalidDataException("Explicit declared technique data and execution policy required");
        _rules=rules;_clock=clock??TimeProvider.System;
        ApplyMigration(connection);
        _data=NpgsqlDataSource.Create(config.ToString());
    }
    public void Dispose()=>_data.Dispose();

    // Applied here and only here, so a database that never enables techniques
    // keeps exactly the schema it had. The durable task tables are a
    // prerequisite; this store never installs them.
    internal static void ApplyMigration(string connection)
    {
        var config=new NpgsqlConnectionStringBuilder(connection);
        using var data=NpgsqlDataSource.Create(config.ToString());
        using var db=data.OpenConnection();using var tx=db.BeginTransaction();
        if(Scalar(db,tx,"SELECT checksum FROM schema_revisions WHERE revision=2") is not string)
            throw new InvalidOperationException("Durable task schema2 required before research");
        if(SqlChecksum!=VerifiedNativeAdditiveMigrations.TechniqueChecksum)
            throw new InvalidDataException("Exact additive research migration required");
        // The old isolated prototype used17. In the composed host17 belongs
        // to quest rewards. Preserve either historical record; new research
        // receives its own explicit revision instead of rewriting reward17.
        if(Scalar(db,tx,"SELECT checksum FROM schema_revisions WHERE revision=17") as string==SqlChecksum)
        {tx.Commit();return;}
        var installed=Scalar(db,tx,"SELECT checksum FROM schema_revisions WHERE revision=$1",Revision) as string;
        if(installed is null)
        {
            using(var command=new NpgsqlCommand(Sql,db,tx))command.ExecuteNonQuery();
            Execute(db,tx,"INSERT INTO schema_revisions(revision,checksum) VALUES($1,$2)",Revision,SqlChecksum);
        }
        else if(installed!=SqlChecksum)throw new InvalidOperationException("Installed research schema changed; explicit new migration required");
        tx.Commit();
    }
    private static string LoadSql()
    {
        using var stream=typeof(ResearchTaskStore).Assembly.GetManifestResourceStream("Rok.Persistence.Migrations.017_native_research.sql")
            ??throw new InvalidOperationException("Missing research migration");
        using var reader=new StreamReader(stream);return reader.ReadToEnd();
    }

    // durable_jobs.job_key is unique per character. Historical jobs carry
    // "technique:<id>" (one per technique, any level); new jobs carry
    // "technique:<id>:<toLevel>" so a technique can be researched again at its
    // next level. Readers locate an open research by payload researchId or job
    // id; a reader that must match the key accepts both forms (JobKeySql).
    public static string JobKey(string techniqueId,int toLevel)=>"technique:"+techniqueId+":"+toLevel.ToString(CultureInfo.InvariantCulture);
    public static bool IsJobKey(string key,string techniqueId)=>key=="technique:"+techniqueId || key.StartsWith("technique:"+techniqueId+":",StringComparison.Ordinal);
    // SQL predicate for a key column and a parameter holding the canonical
    // decimal technique id (validated by Start, so LIKE needs no escaping).
    public static string JobKeySql(string column,string parameter)=>$"({column}='technique:'||{parameter} OR {column} LIKE 'technique:'||{parameter}||':%')";

    public ResearchStartResult Start(long account,long character,string techniqueId,bool seckill=false,bool discount=false)
    {
        if(string.IsNullOrEmpty(techniqueId) || techniqueId.Length>32)
        {LocalRejectionLog.Report("ApiTechniqueUpgradeReq","technique_id_unrecognized");return new(false,"technique_id_unrecognized",null);}
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();Own(db,tx,account,character);
        ResearchStartResult Fail(string code){tx.Commit();LocalRejectionLog.Report("ApiTechniqueUpgradeReq",code,extra:"technique="+techniqueId);return new(false,code,null);}
        if(seckill)return Fail("unverified_technique_instant_completion");
        if(discount)return Fail("unverified_technique_discount");
        if(!long.TryParse(techniqueId,NumberStyles.None,CultureInfo.InvariantCulture,out var parsedType) || parsedType is <1 or >int.MaxValue)
            return Fail("technique_id_unrecognized");
        var type=(int)parsedType;
        if(techniqueId!=type.ToString(CultureInfo.InvariantCulture))return Fail("technique_id_unrecognized");
        var rules=_rules.Techniques!;var schema=rules.Schema;
        if(!rules.HasType(type))return Fail("technique_not_found");
        int level=0;var known=false;long? storedSchema=null;
        using(var c=Cmd(db,tx,"SELECT level,native_schema FROM technique_states WHERE character_id=$1 AND technique_id=$2 FOR UPDATE",character,techniqueId))
        using(var r=c.ExecuteReader())if(r.Read()){level=r.GetInt32(0);known=true;storedSchema=r.GetInt64(1);}
        if(storedSchema is not null && storedSchema!=schema)return Fail("unverified_technique_variant");
        var next=rules.TryTypeLevel(schema,type,checked(level+1));
        if(next is null)return Fail("technique_next_level_absent");
        if(!known && level!=0)return Fail("unverified_technique_variant");
        if(Exists(db,tx,"SELECT EXISTS(SELECT 1 FROM technique_researches WHERE character_id=$1 AND technique_id=$2 AND completed_ms IS NULL)",character,techniqueId))
            return Fail("technique_already_researching");
        if(ActiveResearchCount(db,tx,character)>=rules.Execution.MaxActive)return Fail("research_queue_full");
        foreach(var requirement in next.Prerequisites)
        {
            var satisfied=Scalar(db,tx,"SELECT coalesce(max(level),0)::bigint FROM technique_states WHERE character_id=$1 AND type=$2 AND native_schema=$3 AND state IN (1,2)",character,requirement.Type,schema) is long have && have>=requirement.Level;
            if(!satisfied)return Fail("technique_prerequisite_unmet");
        }
        var academy=PresentAcademyLevel(db,tx,character,rules.Execution);
        if(academy<next.RequiredAcademyLevel)return Fail("technique_academy_requirement_unmet");
        var costs=new[]{("food",next.Costs.Food),("wood",next.Costs.Wood),("gold",next.Costs.Coin),("stone",next.Costs.Stone)};
        foreach(var (kind,amount) in costs)
            if(amount>0 && (Scalar(db,tx,"SELECT amount FROM resources WHERE character_id=$1 AND kind=$2",character,kind) is not long available || available<amount))
                return Fail("not_enough_resources");
        var started=_clock.GetUtcNow().ToUnixTimeMilliseconds();var baseCost=next.DurationMilliseconds;
        var speed=LocalBuffs.Current?.GetBuff(db,tx,character,LocalBuffTypes.ResearchSpeed)??0;
        var cost=LocalBuffs.ApplyRounded(baseCost,speed);var due=checked(started+cost);
        DurableTaskStore.EnsureRule(db,tx,_rules);
        foreach(var (kind,amount) in costs)
            if(amount>0 && Execute(db,tx,"UPDATE resources SET amount=amount-$3 WHERE character_id=$1 AND kind=$2 AND amount>=$3",character,kind,amount)!=1)
                throw new InvalidOperationException("Technique resource reservation changed under owner lock");
        var research=(long)Scalar(db,tx,"""
            INSERT INTO technique_researches(character_id,technique_id,type,native_schema,from_level,to_level,rule_row_id,started_ms,due_ms,cost_ms,rule_revision)
            VALUES($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11) RETURNING id
            """,character,techniqueId,type,schema,level,level+1,next.Id,started,due,cost,_rules.Revision)!;
        LocalBuffs.Record(db,tx,"research",research,character,LocalBuffTypes.ResearchSpeed,speed,baseCost,cost,"round-second",started);
        Execute(db,tx,"""
            INSERT INTO technique_states(character_id,technique_id,type,native_schema,level,state,updated_ms)
            VALUES($1,$2,$3,$4,$5,2,$6)
            ON CONFLICT(character_id,technique_id) DO UPDATE SET state=2,updated_ms=excluded.updated_ms
            """,character,techniqueId,type,schema,level,started);
        DurableTaskStore.Enqueue(db,tx,character,JobKey(techniqueId,level+1),ActiveKind,due,_rules,new{researchId=research,techniqueId,type});
        Execute(db,tx,"INSERT INTO actions(character_id,kind,detail,created_at) VALUES($1,'native_technique_research_start',$2,$3)",character,
            JsonSerializer.Serialize(new{techniqueId,type,fromLevel=level,toLevel=level+1,sourceRowId=next.Id,food=next.Costs.Food,wood=next.Costs.Wood,coin=next.Costs.Coin,stone=next.Costs.Stone,costMs=cost,academyLevel=academy,ruleRevision=_rules.Revision},NativeBasisRules.JsonOptions),
            DateTimeOffset.FromUnixTimeMilliseconds(started));
        tx.Commit();
        return new(true,"technique_research_started",new(research,techniqueId,type,schema,level,level+1,started,due,cost,_rules.Revision));
    }

    public TechniqueNodeState[] Read(long account,long character)
    {
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();Own(db,tx,account,character);
        using var c=Cmd(db,tx,"""
            SELECT s.technique_id,s.type,s.level,r.started_ms,r.due_ms,r.cost_ms
            FROM technique_states s LEFT JOIN technique_researches r
              ON r.character_id=s.character_id AND r.technique_id=s.technique_id AND r.completed_ms IS NULL
            WHERE s.character_id=$1 AND (s.level>0 OR r.id IS NOT NULL) ORDER BY s.type
            """,character);
        var now=_clock.GetUtcNow().ToUnixTimeMilliseconds();var nodes=new List<TechniqueNodeState>();
        using(var r=c.ExecuteReader())
            while(r.Read())
            {
                var researching=!r.IsDBNull(3);
                var started=researching?r.GetInt64(3):0L;var due=researching?r.GetInt64(4):0L;var cost=researching?r.GetInt64(5):0L;
                nodes.Add(new(r.GetString(0),r.GetInt32(1),r.GetInt32(2),cost,researching?Math.Max(0,due-now):0L,started,researching));
            }
        tx.Commit();return nodes.ToArray();
    }

    internal static object Finish(NpgsqlConnection db,NpgsqlTransaction tx,long character,JsonElement job,NativeBasisRules rules,long now)
    {
        var research=job.GetProperty("researchId").GetInt64();
        var techniqueId=job.GetProperty("techniqueId").GetString()!;
        int type,from,to;long schema,rowId,started,due,cost;string revision;
        using(var c=Cmd(db,tx,"SELECT type,native_schema,from_level,to_level,rule_row_id,started_ms,due_ms,cost_ms,rule_revision FROM technique_researches WHERE character_id=$1 AND technique_id=$2 AND id=$3 AND completed_ms IS NULL FOR UPDATE",character,techniqueId,research))
        using(var r=c.ExecuteReader())
        {
            if(!r.Read())throw new InvalidOperationException("Technique research does not match owned task");
            type=r.GetInt32(0);schema=r.GetInt64(1);from=r.GetInt32(2);to=r.GetInt32(3);rowId=r.GetInt64(4);started=r.GetInt64(5);due=r.GetInt64(6);cost=r.GetInt64(7);revision=r.GetString(8);
        }
        var rule=(rules.Techniques ?? throw new InvalidDataException("Captured technique rules missing")).TryTypeLevel(schema,type,to)
            ??throw new InvalidDataException("Captured technique row missing");
        // Own rule local-alliance-v1: alliance helps shortened due and cost together.
        var captured=checked(cost+LocalHelpEffects.Reduction(db,tx,LocalHelpEffects.Research,research));
        if(revision!=rules.Revision || rowId!=rule.Id || checked(started+cost)!=due || now<due || to!=from+1 ||
           captured!=rule.DurationMilliseconds && !LocalBuffs.VerifyRecorded(db,tx,"research",research,character,rule.DurationMilliseconds,captured))
            throw new InvalidDataException("Technique deadline/level/source differs from captured rules");
        LocalBuffs.NotifyChanging(db,tx,character,now); // local-resource-production-v2: production up to now keeps the old level
        if(Execute(db,tx,"UPDATE technique_states SET level=$3,state=1,updated_ms=$4 WHERE character_id=$1 AND technique_id=$2 AND state=2 AND level=$5",character,techniqueId,to,now,from)!=1)
            throw new InvalidOperationException("Technique state changed before durable completion");
        Execute(db,tx,"UPDATE technique_researches SET completed_ms=$1 WHERE id=$2 AND completed_ms IS NULL",now,research);
        Execute(db,tx,"INSERT INTO actions(character_id,kind,detail,created_at) VALUES($1,'native_technique_research_complete',$2,$3)",character,$"research:{research},technique:{techniqueId},level:{to},power:{rule.Power},revision:{revision}",DateTimeOffset.FromUnixTimeMilliseconds(now));
        return new{researchId=research,techniqueId,type,level=to,power=rule.Power,endMs=due,costMs=cost,ruleRevision=revision};
    }

    // The declared Academy/Campus level. A city without that building has 0,
    // matching the original client's GetBuildingObjMaxLv fallback.
    private static long PresentAcademyLevel(NpgsqlConnection db,NpgsqlTransaction tx,long character,NativeTechniqueExecutionPolicy policy)
    {
        using var c=Cmd(db,tx,"SELECT kind,level,coalesce(native_schema,0) FROM buildings WHERE character_id=$1",character);
        using var r=c.ExecuteReader();long best=0;
        while(r.Read())
            if(Type(r.GetString(0))==policy.AcademyType && r.GetInt64(2)==policy.AcademySchema)
                best=Math.Max(best,r.GetInt32(1));
        return best;
    }
    private static long ActiveResearchCount(NpgsqlConnection db,NpgsqlTransaction tx,long character)
        =>(long)Scalar(db,tx,"SELECT count(*) FROM durable_jobs WHERE character_id=$1 AND completed_ms IS NULL AND kind=$2",character,ActiveKind)!;
    private static int Type(string kind)=>kind=="city_hall"?1:int.TryParse(kind,NumberStyles.None,CultureInfo.InvariantCulture,out var type)?type:0;
    private static void Own(NpgsqlConnection db,NpgsqlTransaction tx,long account,long character)
    {if(Scalar(db,tx,"SELECT id FROM characters WHERE id=$1 AND account_id=$2 FOR UPDATE",character,account) is not long)throw new UnauthorizedAccessException("Foreign research character");}
    private static NpgsqlCommand Cmd(NpgsqlConnection db,NpgsqlTransaction? tx,string sql,params object[] values)
    {var c=new NpgsqlCommand(sql,db,tx);foreach(var value in values)c.Parameters.AddWithValue(value);return c;}
    private static object? Scalar(NpgsqlConnection db,NpgsqlTransaction? tx,string sql,params object[] values){using var c=Cmd(db,tx,sql,values);return c.ExecuteScalar();}
    private static int Execute(NpgsqlConnection db,NpgsqlTransaction tx,string sql,params object[] values){using var c=Cmd(db,tx,sql,values);return c.ExecuteNonQuery();}
    private static bool Exists(NpgsqlConnection db,NpgsqlTransaction tx,string sql,params object[] values)=>Scalar(db,tx,sql,values) is true;
}
public sealed record TechniqueNodeState(string Id,int Type,int Level,long TotalTime,long LeftTime,long StartTime,bool Researching);
public sealed record ResearchStartResult(bool Success,string Code,TechniqueResearch? Research);
public sealed record TechniqueResearch(long Id,string TechniqueId,int Type,long Schema,int FromLevel,int ToLevel,long StartedMs,long DueMs,long CostMs,string RuleRevision);
