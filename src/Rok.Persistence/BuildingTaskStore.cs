using System.Globalization;
using System.Text.Json;
using Npgsql;

namespace Rok.Persistence;

// Normal numeric-resource upgrades. Item/special currency, instant/discount,
// bonuses and season restrictions require their own verified implementations.
// One explicit local queue policy is used until original queue rules are known.
public sealed class BuildingTaskStore : IDisposable
{
    private readonly NpgsqlDataSource _data;
    private readonly NativeBasisRules _rules;
    private readonly TimeProvider _clock;
    public BuildingTaskStore(string connection,NativeBasisRules rules,TimeProvider? clock=null)
    {
        var config=new NpgsqlConnectionStringBuilder(connection);
        if(config.Host!="127.0.0.1" || string.IsNullOrWhiteSpace(config.Password))throw new ArgumentException("Authenticated loopback building store required");
        rules.RequireAcceptedClientDisplay();
        if(rules.Buildings is null || rules.BuildingExecution is null)throw new InvalidDataException("Explicit original building data and execution policy required");
        _rules=rules;_clock=clock??TimeProvider.System;_data=NpgsqlDataSource.Create(config.ToString());
        try{using var tasks=new DurableTaskStore(connection);tasks.Initialize(rules);}catch{_data.Dispose();throw;}
    }
    public void Dispose()=>_data.Dispose();
    public BuildingStartResult Start(long account,long character,string building,bool instant=false,bool discount=false)
    {
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();Own(db,tx,account,character);
        BuildingStartResult Fail(string code){tx.Commit();LocalRejectionLog.Report("ApiUpgradeBuildingReq",code,building:building);return new(false,code,null);}
        if(instant)return Fail("unverified_instant_upgrade");
        if(discount)return Fail("unverified_resource_discount");
        long schema=0;int type=0,level=0,state=0;bool found;
        using(var c=Cmd(db,tx,"SELECT kind,level,coalesce(state,1),native_schema FROM buildings WHERE character_id=$1 AND id=$2 FOR UPDATE",character,building))
        using(var r=c.ExecuteReader())
        {
            found=r.Read();
            if(found){type=Type(r.GetString(0));level=r.GetInt32(1);state=r.GetInt32(2);schema=r.GetInt64(3);}
        }
        if(!found)return Fail("building_not_found");
        if(level<1)return Fail("unbuilt_building_cannot_upgrade");
        if(level==int.MaxValue)return Fail("building_next_level_absent");
        if(type<1 || schema!=0)return Fail("unverified_building_variant");
        if(state!=1 || Scalar(db,tx,"SELECT EXISTS(SELECT 1 FROM building_constructions WHERE character_id=$1 AND building_id=$2 AND completed_ms IS NULL)",character,building) is true)
            return Fail("building_already_active");
        NativeBuildingRuleRow row;
        try{row=_rules.Buildings!.Resolve(schema,type,checked(level+1));}
        catch(InvalidDataException){return Fail("building_next_level_absent");}
        var n=row.Numbers;
        if(n["Enable"]!=1)return Fail("building_disabled");
        if(n["LostLand"]!=0 || n["TimeLimit"]!=0)return Fail("unverified_season_building");
        if(n["Crystal"]!=0 || n["Amber"]!=0 || n["ItemType1"]!=0 || n["ItemCnt1"]!=0)return Fail("unverified_special_building_cost");
        foreach(var requirement in row.Prerequisites)
        {
            var satisfied=false;
            using(var c=Cmd(db,tx,"SELECT kind,level,coalesce(state,1),native_schema FROM buildings WHERE character_id=$1",character))
            using(var r=c.ExecuteReader())
                while(r.Read())if(Type(r.GetString(0))==requirement.Type && r.GetInt32(1)>=requirement.Level && r.GetInt32(2) is 1 or 2 && r.GetInt64(3)==schema)satisfied=true;
            if(!satisfied)return Fail("building_prerequisite_unmet");
        }
        var active=(long)Scalar(db,tx,"SELECT count(*) FROM durable_jobs WHERE character_id=$1 AND completed_ms IS NULL AND kind IN ('building_upgrade','farm_complete')",character)!;
        if(active>=_rules.BuildingExecution!.MaxActive)return Fail("construction_queue_full");
        var costs=new[]{("food",row.Costs.Food),("wood",row.Costs.Wood),("stone",row.Costs.Stone),("gold",row.Costs.Coin),("gems",row.Costs.Gem)};
        foreach(var (kind,cost) in costs)
            if(cost>0 && (Scalar(db,tx,"SELECT amount FROM resources WHERE character_id=$1 AND kind=$2",character,kind) is not long available || available<cost))return Fail("not_enough_resources");
        var started=_clock.GetUtcNow().ToUnixTimeMilliseconds();var duration=row.DurationMilliseconds;var due=checked(started+duration);
        DurableTaskStore.EnsureRule(db,tx,_rules);
        foreach(var (kind,cost) in costs)
            if(cost>0 && Execute(db,tx,"UPDATE resources SET amount=amount-$3 WHERE character_id=$1 AND kind=$2 AND amount>=$3",character,kind,cost)!=1)
                throw new InvalidOperationException("Building resource reservation changed under owner lock");
        var construction=(long)Scalar(db,tx,"""
            INSERT INTO building_constructions(character_id,building_id,type,schema,from_level,to_level,rule_row_id,started_ms,due_ms,cost_ms,rule_revision)
            VALUES($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11) RETURNING id
            """,character,building,type,schema,level,level+1,n["ID"],started,due,duration,_rules.Revision)!;
        Execute(db,tx,"UPDATE buildings SET state=2,build_end_ms=$3 WHERE character_id=$1 AND id=$2",character,building,due);
        DurableTaskStore.Enqueue(db,tx,character,"building:"+construction,"building_upgrade",due,_rules,new{constructionId=construction,buildingId=building});
        Execute(db,tx,"INSERT INTO actions(character_id,kind,detail,created_at) VALUES($1,'native_building_upgrade_start',$2,$3)",character,
            JsonSerializer.Serialize(new{buildingId=building,fromLevel=level,toLevel=level+1,sourceRowId=n["ID"],costs=row.Costs,ruleRevision=_rules.Revision},NativeBasisRules.JsonOptions),DateTimeOffset.FromUnixTimeMilliseconds(started));
        tx.Commit();return new(true,"building_upgrade_started",new(construction,building,type,schema,level,level+1,started,due,duration,_rules.Revision,false));
    }
    public BuildingConstruction? Read(long account,long character,string building)
    {
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();Own(db,tx,account,character);
        using var c=Cmd(db,tx,"SELECT id,type,schema,from_level,to_level,started_ms,due_ms,cost_ms,rule_revision,completed_ms IS NOT NULL FROM building_constructions WHERE character_id=$1 AND building_id=$2 ORDER BY id DESC LIMIT 1",character,building);
        BuildingConstruction? result;using(var r=c.ExecuteReader())result=r.Read()?new(r.GetInt64(0),building,r.GetInt32(1),r.GetInt64(2),r.GetInt32(3),r.GetInt32(4),r.GetInt64(5),r.GetInt64(6),r.GetInt64(7),r.GetString(8),r.GetBoolean(9)):null;
        tx.Commit();return result;
    }
    internal static object Finish(NpgsqlConnection db,NpgsqlTransaction tx,long character,JsonElement job,NativeBasisRules rules,long now)
    {
        var id=job.GetProperty("constructionId").GetInt64();var building=job.GetProperty("buildingId").GetString()!;
        int type,from,to;long schema,rowId,started,due,cost;string revision;
        using(var c=Cmd(db,tx,"SELECT type,schema,from_level,to_level,rule_row_id,started_ms,due_ms,cost_ms,rule_revision FROM building_constructions WHERE character_id=$1 AND building_id=$2 AND id=$3 AND completed_ms IS NULL FOR UPDATE",character,building,id))
        using(var r=c.ExecuteReader())
        {
            if(!r.Read())throw new InvalidOperationException("Building construction does not match owned task");
            type=r.GetInt32(0);schema=r.GetInt64(1);from=r.GetInt32(2);to=r.GetInt32(3);rowId=r.GetInt64(4);started=r.GetInt64(5);due=r.GetInt64(6);cost=r.GetInt64(7);revision=r.GetString(8);
        }
        var row=rules.Buildings?.Resolve(schema,type,to)??throw new InvalidDataException("Captured building rules missing");
        if(revision!=rules.Revision || rowId!=row.Numbers["ID"] || cost!=row.DurationMilliseconds || checked(started+cost)!=due || now<due || to!=from+1)
            throw new InvalidDataException("Building deadline/level/source differs from captured rules");
        if(Scalar(db,tx,"SELECT kind FROM buildings WHERE character_id=$1 AND id=$2",character,building) is not string kind || Type(kind)!=type)
            throw new InvalidDataException("Building type changed before captured completion");
        if(Execute(db,tx,"UPDATE buildings SET level=$3,state=1,build_end_ms=NULL WHERE character_id=$1 AND id=$2 AND level=$4 AND state=2 AND build_end_ms=$5 AND native_schema=$6",character,building,to,from,due,schema)!=1)
            throw new InvalidOperationException("Building state changed before durable completion");
        Execute(db,tx,"UPDATE building_constructions SET completed_ms=$1 WHERE id=$2 AND completed_ms IS NULL",now,id);
        Execute(db,tx,"INSERT INTO actions(character_id,kind,detail,created_at) VALUES($1,'native_building_upgrade_complete',$2,$3)",character,$"construction:{id},building:{building},level:{to},revision:{revision}",DateTimeOffset.FromUnixTimeMilliseconds(now));
        return new{constructionId=id,buildingId=building,type,level=to,completed=true,endMs=due,costMs=cost,ruleRevision=revision};
    }
    private static int Type(string kind)=>kind=="city_hall"?1:int.TryParse(kind,NumberStyles.None,CultureInfo.InvariantCulture,out var type)?type:0;
    private static void Own(NpgsqlConnection db,NpgsqlTransaction tx,long account,long character)
    {if(Scalar(db,tx,"SELECT id FROM characters WHERE id=$1 AND account_id=$2 FOR UPDATE",character,account) is not long)throw new UnauthorizedAccessException("Foreign building character");}
    private static NpgsqlCommand Cmd(NpgsqlConnection db,NpgsqlTransaction? tx,string sql,params object[] values)
    {var c=new NpgsqlCommand(sql,db,tx);foreach(var value in values)c.Parameters.AddWithValue(value);return c;}
    private static object? Scalar(NpgsqlConnection db,NpgsqlTransaction? tx,string sql,params object[] values){using var c=Cmd(db,tx,sql,values);return c.ExecuteScalar();}
    private static int Execute(NpgsqlConnection db,NpgsqlTransaction tx,string sql,params object[] values){using var c=Cmd(db,tx,sql,values);return c.ExecuteNonQuery();}
}
public sealed record BuildingConstruction(long Id,string BuildingId,int Type,long Schema,int FromLevel,int ToLevel,long StartedMs,long DueMs,long CostMs,string RuleRevision,bool Completed);
public sealed record BuildingStartResult(bool Success,string Code,BuildingConstruction? Construction);
