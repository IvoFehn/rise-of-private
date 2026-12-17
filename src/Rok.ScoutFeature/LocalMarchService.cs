using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Npgsql;
using Rok.Persistence;

// Own rules local-marches-v1 (docs/local-rules/marches.md). Durable march engine
// (several marches per character, redirect, stop, recall) and gathering on the
// shared world register. Every state change writes the march row, the register
// object (fan-out source) and one local_march_events row in ONE transaction.
public sealed record LocalMarchHero(int HeroId,int Label,int Level,int Star,bool Awaked,JsonArray Skills)
{
    // Own rule local-formation-v1: active HeroInfo.Formation.Formation of the commander at dispatch (0 = none).
    public int Formation {get;init;}
}
public sealed record LocalMarchUnitCount(int UnitId,long Count);
public sealed record LocalMarch(long Id,long Account,long Character,string State,string Purpose,LocalMarchHero[] Heroes,LocalMarchUnitCount[] Units,
    double Speed,long LoadCapacity,double FromX,double FromY,double ToX,double ToY,long LegStartMs,long LegEndMs,int Leg,
    long TargetId,int ResType,int ResLevel,double GatherAmount,double GatherRate,long GatherStartMs,long GatherEndMs,
    long Carried,string ReportState,string PlayerName,int HallLevel,double HomeX,double HomeY,long CreatedMs)
{
    public bool Active=>State!="done";
    public long RallyId {get;init;} // local-pvp-v1 rally membership (0 = none)
    public (double X,double Y) PositionAt(long now)
    {
        if(State is "gathering" or "fighting" or "reinforcing" or "rallying" or "building")return(ToX,ToY);
        if(State is "stationed" || LegEndMs<=LegStartMs)return(ToX,ToY);
        var f=Math.Clamp((double)(now-LegStartMs)/(LegEndMs-LegStartMs),0,1);
        return(FromX+(ToX-FromX)*f,FromY+(ToY-FromY)*f);
    }
}
public sealed record LocalRssNode(long Id,int ResType,int Level,double Max,double Remain,long? OccupiedBy,double X,double Y,long CreatedMs,long ExpiresMs,long UpdatedMs);
public sealed record LocalMarchResult(int Code,LocalMarch? March=null,(double X,double Y)? Dst=null)
{
    public bool Success=>Code==LocalMarchService.Ok;
}
public sealed record LocalMarchEvent(long Id,long MarchId,string Kind);

public sealed partial class LocalMarchService:IDisposable
{
    // Original .ErrorCode values (1.1.12.20 protocol schema).
    public const int Ok=1,BadParam=4,Forbidden=8,MoveDstError=103,BadTroopId=132,DispatchTroopCnt=133,TroopCapacityLimit=163,
        MarchCntLimit=164,TroopMustHaveHero=172,RssNoPermit=187,HeroRepeatDispatch=225,CannotMoveToTarget=237;
    public const long SchemaLock=726523001,FieldLock=726523002;
    // Names of the .ErrorCode values this engine answers with (refusal log of LocalMarchWire).
    public static string CodeName(int code)=>code switch
    {
        Ok=>"Ok",BadParam=>"BadParam",Forbidden=>"ApiForbid",MoveDstError=>"GsMoveDstError",BadTroopId=>"GsBadTroopId",DispatchTroopCnt=>"GsDispatchTroopCnt",
        TroopCapacityLimit=>"GsTroopCapacityLimit",MarchCntLimit=>"GsMapMarchCntLimit",TroopMustHaveHero=>"GsTroopMustHaveHero",RssNoPermit=>"GsRssNoPermit",
        HeroRepeatDispatch=>"GsHeroRepeatDispatch",CannotMoveToTarget=>"GsCannotMoveToTarget",CantAttackWithShield=>"GsCantAttackWithShield",
        SameAllianceCantAttack=>"GsSameAllianceCantAttack",134=>"GsTargetCannotAttack",_=>"code "+code.ToString(CultureInfo.InvariantCulture)
    };
    public ILogger? Logger=>_logger;
    // Process-wide instance when the "marches" switch is on (like LocalCommanderService).
    public static LocalMarchService? Current {get;set;}
    public LocalMarchRules Rules {get;}
    public WorldMapService World {get;}
    private readonly NpgsqlDataSource _data;
    private readonly LocalMailStore? _mail;
    private readonly VersionedProtocolAdapter _protocol;
    private readonly TimeProvider _time;
    private readonly Random _random;
    private readonly ILogger? _logger;
    private long _lastRefreshMs=long.MinValue;
    private bool _fieldsTerrainChecked; // local-world-terrain-npc-v1: one-off repair at the first refresh after start
    public long NowMs=>_time.GetUtcNow().ToUnixTimeMilliseconds();

    public LocalMarchService(string connection,LocalMarchRules rules,WorldMapService world,VersionedProtocolAdapter protocol,LocalMailStore? mail=null,
        TimeProvider? time=null,Random? random=null,ILogger? logger=null)
    {
        var c=new NpgsqlConnectionStringBuilder(connection);
        if(c.Host!="127.0.0.1" || string.IsNullOrWhiteSpace(c.Password))throw new ArgumentException("Authenticated loopback march storage required");
        _data=NpgsqlDataSource.Create(c.ToString());Rules=rules;World=world;_protocol=protocol;_mail=rules.Settings.ReportMail?mail:null;
        _time=time??TimeProvider.System;_random=random??Random.Shared;_logger=logger;
        world.ActiveMarches=HasActive;
    }
    public void Dispose()=>_data.Dispose();
    public VersionedProtocolAdapter Protocol=>_protocol;

    public const string SchemaSql="""
        CREATE TABLE IF NOT EXISTS local_marches(
          id bigint PRIMARY KEY CHECK(id BETWEEN 3000000000000 AND 3999999999999),
          account_id bigint NOT NULL REFERENCES accounts(id),
          character_id bigint NOT NULL REFERENCES characters(id),
          state text NOT NULL CHECK(state IN ('moving','gathering','returning','stationed','done')),
          purpose text NOT NULL CHECK(purpose IN ('gather','station','home')),
          heroes jsonb NOT NULL,
          speed double precision NOT NULL CHECK(speed>0),
          load_capacity bigint NOT NULL CHECK(load_capacity>=0),
          from_x double precision NOT NULL,from_y double precision NOT NULL,
          to_x double precision NOT NULL,to_y double precision NOT NULL,
          leg_start_ms bigint NOT NULL,leg_end_ms bigint NOT NULL,leg integer NOT NULL CHECK(leg>0),
          target_id bigint NOT NULL DEFAULT 0,res_type integer NOT NULL DEFAULT 0,res_level integer NOT NULL DEFAULT 0,
          gather_amount double precision NOT NULL DEFAULT 0,gather_rate double precision NOT NULL DEFAULT 0,
          gather_start_ms bigint NOT NULL DEFAULT 0,gather_end_ms bigint NOT NULL DEFAULT 0,
          carried bigint NOT NULL DEFAULT 0 CHECK(carried>=0),
          credited_ms bigint,report_state text NOT NULL DEFAULT 'none' CHECK(report_state IN ('none','pending','sent','skipped')),
          report_mail_id bigint,
          player_name text NOT NULL,hall_level integer NOT NULL,home_x double precision NOT NULL,home_y double precision NOT NULL,
          rule_revision text NOT NULL,rule_json jsonb NOT NULL,created_ms bigint NOT NULL,updated_ms bigint NOT NULL,
          CHECK(leg_end_ms>=leg_start_ms),
          CHECK((state='done')=(credited_ms IS NOT NULL)));
        CREATE INDEX IF NOT EXISTS local_marches_active ON local_marches(character_id) WHERE state<>'done';
        CREATE INDEX IF NOT EXISTS local_marches_due ON local_marches(leg_end_ms) WHERE state IN ('moving','returning');
        CREATE INDEX IF NOT EXISTS local_marches_gather_due ON local_marches(gather_end_ms) WHERE state='gathering';
        CREATE TABLE IF NOT EXISTS local_march_units(
          march_id bigint NOT NULL REFERENCES local_marches(id),
          unit_id integer NOT NULL CHECK(unit_id>0),
          unit_count bigint NOT NULL CHECK(unit_count>0),
          PRIMARY KEY(march_id,unit_id));
        CREATE TABLE IF NOT EXISTS local_march_events(
          id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
          character_id bigint NOT NULL,march_id bigint NOT NULL,
          kind text NOT NULL,created_ms bigint NOT NULL);
        CREATE INDEX IF NOT EXISTS local_march_events_character ON local_march_events(character_id,id);
        CREATE TABLE IF NOT EXISTS local_rss_nodes(
          id bigint PRIMARY KEY CHECK(id BETWEEN 1000000000000 AND 1999999999999),
          tile_id integer NOT NULL,res_type integer NOT NULL CHECK(res_type BETWEEN 1 AND 5),level integer NOT NULL CHECK(level>0),
          max_amount double precision NOT NULL CHECK(max_amount>0),remain double precision NOT NULL CHECK(remain>=0),
          occupied_by bigint REFERENCES local_marches(id),origin text NOT NULL,
          x double precision NOT NULL,y double precision NOT NULL,
          created_ms bigint NOT NULL,expires_ms bigint NOT NULL,updated_ms bigint NOT NULL,removed_ms bigint,
          rule_revision text NOT NULL);
        CREATE INDEX IF NOT EXISTS local_rss_nodes_live ON local_rss_nodes(res_type,level) WHERE removed_ms IS NULL;
        CREATE UNIQUE INDEX IF NOT EXISTS local_rss_nodes_one_gatherer ON local_rss_nodes(occupied_by) WHERE occupied_by IS NOT NULL;
        """;
    // Additive, idempotent, no schema_revisions row (retained inventory history).
    public void Initialize()
    {
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();
        Exec(db,tx,"SELECT pg_advisory_xact_lock($1)",SchemaLock);
        WorldObjectRegistry.InitializeSchema(db,tx);
        Exec(db,tx,SchemaSql);tx.Commit();
    }

    // ---------------------------------------------------------------- reads
    public IReadOnlyList<LocalMarch> Active(long character)=>Read(db=>Marches(db,null,"m.character_id=$1 AND m.state<>'done'",character));
    public LocalMarch? Get(long id)=>Read(db=>Marches(db,null,"m.id=$1",id).SingleOrDefault());
    public bool HasActive(long character)=>Read(db=>Scalar(db,null,"SELECT EXISTS(SELECT 1 FROM local_marches WHERE character_id=$1 AND state<>'done')",character) is true);
    public long Watermark(long character)=>Read(db=>(long)Scalar(db,null,"SELECT coalesce(max(id),0)::bigint FROM local_march_events WHERE character_id=$1",character)!);
    public IReadOnlyList<LocalMarchEvent> EventsAfter(long character,long cursor,int limit=256)=>Read(db=>
    {
        using var c=Cmd(db,null,"SELECT id,march_id,kind FROM local_march_events WHERE character_id=$1 AND id>$2 ORDER BY id LIMIT $3",character,cursor,limit);
        using var r=c.ExecuteReader();var list=new List<LocalMarchEvent>();while(r.Read())list.Add(new(r.GetInt64(0),r.GetInt64(1),r.GetString(2)));return list;
    });
    public LocalRssNode? Node(long id)=>Read(db=>Node(db,null,id,false));
    public IReadOnlyList<(int Type,long Value)> Balances(long character)=>Read(db=>Enumerable.Range(1,5)
        .Select(t=>(t,Scalar(db,null,"SELECT amount FROM resources WHERE character_id=$1 AND kind=$2",character,LocalMarchRules.ResourceKind(t)) is long v?v:0L)).ToArray());
    public IReadOnlyList<LocalRssNode> LiveNodes()=>Read(db=>Nodes(db,null,"removed_ms IS NULL"));

    // ---------------------------------------------------------------- dispatch (1012)
    public LocalMarchResult Dispatch(long account,long character,IReadOnlyDictionary<string,object?> f)
    {
        if(f.GetValueOrDefault("Heros") is not List<object?> heroList || f.GetValueOrDefault("Units") is not List<object?> unitList)return new(BadParam);
        var picks=new List<(int Id,int Label)>();
        foreach(var h in heroList)
        {
            if(h is not Dictionary<string,object?> hero || hero.GetValueOrDefault("HeroId") is not int id || id<=0)return new(BadParam);
            picks.Add((id,hero.GetValueOrDefault("Label") is int l?l:1));
        }
        if(picks.Count(p=>p.Label==1)!=1)return new(TroopMustHaveHero);
        if(picks.Count>2 || picks.Select(p=>p.Id).Distinct().Count()!=picks.Count || picks.Any(p=>p.Label is not (1 or 2)))return new(BadParam);
        var units=new Dictionary<int,long>();
        foreach(var u in unitList)
        {
            if(u is not Dictionary<string,object?> unit || unit.GetValueOrDefault("UnitId") is not int unitId || unit.GetValueOrDefault("Count") is not long count)return new(BadParam);
            if(count==0)continue;
            if(count<0 || !Rules.Units.ContainsKey(unitId) || !units.TryAdd(unitId,count))return new(BadParam);
        }
        if(units.Count==0 || units.Values.Sum()<Rules.Settings.MinUnits)return new(DispatchTroopCnt);
        var targetId=f.GetValueOrDefault("TargetId") is long t?t:0;
        (double X,double Y)? dst=f.GetValueOrDefault("Dst") is Dictionary<string,object?> d && d.GetValueOrDefault("X") is float dx && d.GetValueOrDefault("Y") is float dy &&
            float.IsFinite(dx) && float.IsFinite(dy)?(dx,dy):null;
        var castle=World.EnsureCastle(character);
        return Run(db=>
        {
            using var tx=db.BeginTransaction();
            var now=NowMs;
            PvpGate(db,tx);
            Lock(db,tx,account,character);
            var owned=OwnedHeroes(db,tx,character);
            var heroes=new List<LocalMarchHero>();
            foreach(var (id,label) in picks)
            {
                if(!owned.TryGetValue(id,out var doc))return new LocalMarchResult(BadParam);
                heroes.Add(Hero(doc,label));
            }
            if(BusyHeroes(db,tx,character).Overlaps(picks.Select(p=>p.Id)))return new(HeroRepeatDispatch);
            var main=heroes.Single(h=>h.Label==1);
            var hall=HallLevel(db,tx,character);
            long capacity;try{capacity=LocalMarchRules.WithCapacityBuff(Rules.Capacity(main.Level,hall),CapacityBuff(db,tx,character));}catch(InvalidDataException){return new(BadParam);}
            if(units.Values.Sum()>capacity)return new(TroopCapacityLimit);
            if(ActiveCount(db,tx,character)>=Rules.MarchLimit(hall))return new(MarchCntLimit);
            var target=ResolveTarget(db,tx,character,targetId,dst);
            if(target.Code!=Ok)return new(target.Code);
            if(target.Purpose=="home")return new(CannotMoveToTarget);
            if(ZoneDenial?.Invoke(character,target.Id,target.X,target.Y) is int zone)return new(zone); // local-kvk-season-v1 gates
            if(target.Purpose=="reinforce")
            {
                try{CheckReinforce(db,tx,character,target.Id,units.Values.Sum());}
                catch(LocalMarchDeniedException denied){tx.Rollback();return new LocalMarchResult(denied.Code);}
            }
            if(target.Purpose=="build") // local-alliance-territory-v1: troop and march limits of the building
            {
                try{CheckBuildLoad(db,tx,target.Id,units.Values.Sum());}
                catch(LocalMarchDeniedException denied){tx.Rollback();return new LocalMarchResult(denied.Code);}
            }
            foreach(var (unit,count) in units)if(!TakeStock(db,tx,character,unit,count)){tx.Rollback();return new LocalMarchResult(DispatchTroopCnt);}
            var buffs=LocalBuffs.Current;
            var speed=Rules.MarchSpeed(units.Keys,buffs?.GetBuff(db,tx,character,LocalBuffTypes.MarchSpeed)??0);
            var loadBuff=buffs?.GetBuff(db,tx,character,LocalBuffTypes.TroopsLoad)??0;
            var load=checked((long)Math.Floor(units.Sum(p=>(double)Rules.Units[p.Key].Load*p.Value)*(1+Math.Max(0,loadBuff))));
            var name=(string)Scalar(db,tx,"SELECT name FROM characters WHERE id=$1",character)!;
            var home=WorldObjectRegistry.Get(db,tx,castle.CharId)??castle;
            target=Approach(target,home.X,home.Y); // local-combat-v1: stop short of a barbarian
            target=ApproachPvp(target,home.X,home.Y,speed); // local-pvp-v1: meet a march / stop short of a city
            var travel=LocalMarchRules.TravelMs(WorldCastlePlacement.Distance(home.X,home.Y,target.X,target.Y),speed);
            var ruleJson=JsonSerializer.Serialize(new{revision=Rules.Revision,speed,loadBuff,capacity,marchLimit=Rules.MarchLimit(hall),
                units=units.Select(p=>new{unitId=p.Key,speedValue=Rules.Units[p.Key].Speed,load=Rules.Units[p.Key].Load,count=p.Value})});
            var marchId=WorldCharIds.Sequenced(WorldObjectKind.March,(long)Scalar(db,tx,"SELECT nextval('world_object_march_seq')")!);
            var march=new LocalMarch(marchId,account,character,"moving",target.Purpose,heroes.ToArray(),units.Select(p=>new LocalMarchUnitCount(p.Key,p.Value)).ToArray(),
                speed,load,home.X,home.Y,target.X,target.Y,now,checked(now+travel),1,target.Id,target.ResType,target.ResLevel,0,0,0,0,0,"none",name,hall,home.X,home.Y,now);
            Exec(db,tx,"""
                INSERT INTO local_marches(id,account_id,character_id,state,purpose,heroes,speed,load_capacity,from_x,from_y,to_x,to_y,leg_start_ms,leg_end_ms,leg,
                  target_id,res_type,res_level,player_name,hall_level,home_x,home_y,rule_revision,rule_json,created_ms,updated_ms)
                VALUES($1,$2,$3,'moving',$4,$5::jsonb,$6,$7,$8,$9,$10,$11,$12,$13,1,$14,$15,$16,$17,$18,$19,$20,$21,$22::jsonb,$12,$12)
                """,march.Id,account,character,march.Purpose,HeroesJson(march.Heroes),speed,load,home.X,home.Y,target.X,target.Y,now,march.LegEndMs,
                target.Id,target.ResType,target.ResLevel,name,hall,home.X,home.Y,Rules.Revision,ruleJson);
            foreach(var u in march.Units)Exec(db,tx,"INSERT INTO local_march_units VALUES($1,$2,$3)",march.Id,u.UnitId,u.Count);
            WorldObjectRegistry.Create(db,tx,WorldObjectKind.March,character,home.X,home.Y,1f,SquarePayload(march,now),march.Id);
            if(target.Purpose=="attack")
            {
                try{ChargeAttack(db,tx,march,target.Id,now);}
                catch(LocalMarchDeniedException denied){tx.Rollback();return new LocalMarchResult(denied.Code);}
            }
            if(target.Purpose=="pvp")ChargePvp(db,tx,march,target.Id,target.X,target.Y,now); // local-pvp-v1
            Event(db,tx,march,"dispatch",now);
            Audit(db,tx,character,"local_march_dispatch",$"march:{march.Id},target:{target.Id},units:{string.Join(';',march.Units.Select(u=>u.UnitId+"x"+u.Count))}",now);
            tx.Commit();
            return new LocalMarchResult(Ok,march,(target.X,target.Y));
        });
    }

    private sealed record Target(int Code,string Purpose="station",long Id=0,double X=0,double Y=0,int ResType=0,int ResLevel=0);
    private Target ResolveTarget(NpgsqlConnection db,NpgsqlTransaction tx,long character,long targetId,(double X,double Y)? dst)
    {
        if(targetId>0)
        {
            if(targetId==WorldCharIds.Castle(character) && WorldObjectRegistry.Get(db,tx,targetId) is { } home)return new(Ok,"home",targetId,home.X,home.Y);
            if(ResolveBuildTarget(db,tx,character,targetId) is { } build)return build; // local-alliance-territory-v1
            if(ResolvePvpTarget(db,tx,character,targetId) is { } pvp)return pvp; // local-pvp-v1
            if(WorldCharIds.KindOf(targetId)==WorldObjectKind.Npc)return ResolveNpcTarget(db,tx,character,targetId); // local-combat-v1
            if(WorldCharIds.KindOf(targetId)!=WorldObjectKind.Resource || !Rules.Settings.GatherEnabled)return new(CannotMoveToTarget);
            var node=Node(db,tx,targetId,false);
            if(node is null)return new(CannotMoveToTarget);
            if(node.OccupiedBy is not null)return new(RssNoPermit);
            return new(Ok,"gather",node.Id,node.X,node.Y,node.ResType,node.Level);
        }
        if(dst is not { } p || !WorldGrid.Inside(p.X,p.Y))return new(MoveDstError);
        return new(Ok,"station",0,p.X,p.Y);
    }

    // ---------------------------------------------------------------- commands on one march
    public LocalMarchResult Recall(long account,long character,long troopId)=>Mutate(account,character,troopId,(db,tx,m,now)=>
    {
        if(m.State=="returning")return(Ok,m);
        if(PvpRecall(db,tx,m,now) is { } pvp)return(Ok,pvp); // local-pvp-v1: retreat, leave garrison/rally
        var released=Release(db,tx,m,now);
        return(Ok,GoHome(db,tx,released.March,released.X,released.Y,now,"recall"));
    });
    public LocalMarchResult Stop(long account,long character,long troopId)=>Mutate(account,character,troopId,(db,tx,m,now)=>
    {
        if(m.State is not ("moving" or "returning"))return(Forbidden,m);
        if(m.Purpose is "rally" or "rallyjoin")return(Forbidden,m); // local-pvp-v1
        if(m.Purpose=="attack")m=AbortAttack(db,tx,m,now);
        if(m.Purpose=="pvp")m=AbortPvp(db,tx,m,now);
        var (x,y)=Clamp(m.PositionAt(now));
        var stopped=m with{State="stationed",FromX=x,FromY=y,ToX=x,ToY=y,LegStartMs=now,LegEndMs=now,Leg=m.Leg+1,TargetId=0,ResType=0,ResLevel=0,Purpose="station"};
        Save(db,tx,stopped,now);PutObject(db,tx,stopped,now);Event(db,tx,stopped,"stop",now);
        return(Ok,stopped);
    });
    public LocalMarchResult Redirect(long account,long character,long troopId,long targetId,(double X,double Y)? dst)=>Mutate(account,character,troopId,(db,tx,m,now)=>
    {
        if(m.State=="gathering" && targetId==m.TargetId)return(Ok,m);
        if(PvpBlocksCommand(m))return(m.Purpose=="rally"?RallySquareCantMove:Forbidden,m); // local-pvp-v1
        var target=ResolveTarget(db,tx,character,targetId,dst);
        if(target.Code!=Ok)return(target.Code,m);
        if(target.Purpose!="home" && ZoneDenial?.Invoke(character,target.Id,target.X,target.Y) is int zone)return(zone,m); // local-kvk-season-v1 gates
        if(target.Purpose=="reinforce")CheckReinforce(db,tx,character,target.Id,m.Units.Sum(u=>u.Count));
        if(target.Purpose=="build")CheckBuildLoad(db,tx,target.Id,m.Units.Sum(u=>u.Count)); // local-alliance-territory-v1
        // Own rule: a loaded troop must unload at home before it gathers again.
        if(target.Purpose=="gather" && (m.Carried>0 || m.State=="gathering"))return(CannotMoveToTarget,m);
        var released=Release(db,tx,m,now);
        if(target.Purpose=="home")return(Ok,GoHome(db,tx,released.March,released.X,released.Y,now,"redirect"));
        target=Approach(target,released.X,released.Y);
        target=ApproachPvp(target,released.X,released.Y,m.Speed);
        var travel=LocalMarchRules.TravelMs(WorldCastlePlacement.Distance(released.X,released.Y,target.X,target.Y),m.Speed);
        var moved=released.March with{State="moving",Purpose=target.Purpose,FromX=released.X,FromY=released.Y,ToX=target.X,ToY=target.Y,
            LegStartMs=now,LegEndMs=checked(now+travel),Leg=released.March.Leg+1,TargetId=target.Id,ResType=target.ResType,ResLevel=target.ResLevel};
        Save(db,tx,moved,now);PutObject(db,tx,moved,now);
        if(target.Purpose=="attack")ChargeAttack(db,tx,moved,target.Id,now);
        if(target.Purpose=="pvp")ChargePvp(db,tx,moved,target.Id,target.X,target.Y,now);
        Event(db,tx,moved,"redirect",now);
        return(Ok,moved);
    });

    private LocalMarchResult Mutate(long account,long character,long troopId,Func<NpgsqlConnection,NpgsqlTransaction,LocalMarch,long,(int Code,LocalMarch March)> action)
        =>Run(db=>
        {
            using var tx=db.BeginTransaction();
            var now=NowMs;
            PvpGate(db,tx);
            Lock(db,tx,account,character);
            var m=Marches(db,tx,"m.id=$1 AND m.character_id=$2 FOR UPDATE OF m",troopId,character).SingleOrDefault();
            if(m is null || !m.Active)return new LocalMarchResult(BadTroopId);
            // A due transition is applied first so a command never acts on stale state.
            m=AdvanceOne(db,tx,m,now);
            if(!m.Active)return new LocalMarchResult(BadTroopId);
            try
            {
                var (code,result)=action(db,tx,m,now);
                if(code!=Ok){tx.Rollback();return new LocalMarchResult(code,m);}
                tx.Commit();return new LocalMarchResult(Ok,result,(result.ToX,result.ToY));
            }
            catch(LocalMarchDeniedException denied){tx.Rollback();return new LocalMarchResult(denied.Code,m);}
        });

    // Leaves a field (partial collection), or reads the current position.
    private (LocalMarch March,double X,double Y) Release(NpgsqlConnection db,NpgsqlTransaction tx,LocalMarch m,long now)
    {
        if(m.Purpose=="attack")m=AbortAttack(db,tx,m,now); // local-combat-v1: refund before / retreat during the battle
        if(m.Purpose=="pvp")m=AbortPvp(db,tx,m,now); // local-pvp-v1: no battle yet
        if(m.State=="building"){LeaveBuild(db,tx,m,now);return(m,m.ToX,m.ToY);} // local-alliance-territory-v1: work settled, speed recomputed
        if(m.State!="gathering"){var p=Clamp(m.PositionAt(now));return(m,p.X,p.Y);}
        var elapsed=Math.Max(0,now-m.GatherStartMs);
        var collected=(long)Math.Min(m.GatherAmount,Math.Floor(m.GatherRate*elapsed/1000d));
        var done=FinishGather(db,tx,m,collected,now);
        return(done,m.ToX,m.ToY);
    }
    private LocalMarch FinishGather(NpgsqlConnection db,NpgsqlTransaction tx,LocalMarch m,long collected,long now)
    {
        var node=Node(db,tx,m.TargetId,true);
        if(node is not null && node.OccupiedBy==m.Id)
        {
            var remain=Math.Max(0,node.Remain-collected);
            Exec(db,tx,"UPDATE local_rss_nodes SET remain=$2,occupied_by=NULL,updated_ms=$3 WHERE id=$1",node.Id,remain,now);
            var left=node with{Remain=remain,OccupiedBy=null,UpdatedMs=now};
            if(remain<1)RemoveNode(db,tx,left,now);
            else if(WorldObjectRegistry.Get(db,tx,node.Id) is not null)WorldObjectRegistry.UpdatePayload(db,tx,node.Id,NodePayload(left,null,now));
        }
        return m with{Carried=m.Carried+collected,GatherAmount=0,GatherRate=0};
    }
    private LocalMarch GoHome(NpgsqlConnection db,NpgsqlTransaction tx,LocalMarch m,double x,double y,long now,string kind)
    {
        var castle=WorldObjectRegistry.Get(db,tx,WorldCharIds.Castle(m.Character));
        var hx=castle?.X??m.HomeX;var hy=castle?.Y??m.HomeY;
        var travel=LocalMarchRules.TravelMs(WorldCastlePlacement.Distance(x,y,hx,hy),m.Speed);
        var back=m with{State="returning",Purpose="home",FromX=x,FromY=y,ToX=hx,ToY=hy,LegStartMs=now,LegEndMs=checked(now+travel),Leg=m.Leg+1,
            TargetId=WorldCharIds.Castle(m.Character),HomeX=hx,HomeY=hy};
        Save(db,tx,back,now);PutObject(db,tx,back,now);Event(db,tx,back,kind,now);
        return back;
    }

    // ---------------------------------------------------------------- time progression
    // Applies every due transition. Returns the number of transitions committed.
    public int Advance(CancellationToken cancel=default)
    {
        var total=0;
        for(var round=0;round<64 && !cancel.IsCancellationRequested;round++)
        {
            var now=NowMs;
            var due=Read(db=>
            {
                using var c=Cmd(db,null,"""
                    SELECT id FROM local_marches WHERE (state IN ('moving','returning') AND leg_end_ms<=$1) OR (state='gathering' AND gather_end_ms<=$1)
                    ORDER BY id LIMIT 200
                    """,now);
                using var r=c.ExecuteReader();var ids=new List<long>();while(r.Read())ids.Add(r.GetInt64(0));return ids;
            });
            if(due.Count==0)break;
            var progressed=0;
            foreach(var id in due)
            {
                var changed=Run(db=>
                {
                    using var tx=db.BeginTransaction();
                    PvpGate(db,tx);
                    var m=Marches(db,tx,"m.id=$1 FOR UPDATE OF m SKIP LOCKED",id).SingleOrDefault();
                    if(m is null || !m.Active){tx.Rollback();return false;}
                    var next=AdvanceOne(db,tx,m,NowMs);
                    if(next==m){tx.Rollback();return false;}
                    tx.Commit();return true;
                });
                if(changed)progressed++;
            }
            total+=progressed;
            if(progressed==0)break;
        }
        SendPendingReports();
        if(Combat is not null){total+=AdvanceBattles(cancel);SettleCombatFollowUps();}
        if(Pvp is not null){total+=AdvanceRallies();total+=AdvanceGarrisons();total+=AdvanceTestRaids();total+=AdvanceCarriages();total+=AdvancePvpBattles(cancel);total+=AdvancePvpDetails();SettlePvpFollowUps();AdvanceWallEvents();} // local-pvp-v1 (+ local-pvp-v2 details before the reports)
        if(Pvp is not null){total+=AdvanceRallyLeavers();} // alliance quit/kick: waiting rally members and captains leave (own rule)
        if(Territory is not null){total+=AdvanceAllianceBuilds();} // local-alliance-territory-v1
        return total;
    }

    // One due transition (or none) for a locked march; logical times are the
    // scheduled ones, so a late worker produces the same result as a punctual one.
    private LocalMarch AdvanceOne(NpgsqlConnection db,NpgsqlTransaction tx,LocalMarch m,long now)
    {
        if(m.State=="moving" && m.LegEndMs<=now)
        {
            var at=m.LegEndMs;
            if(m.Purpose=="gather")return Arrive(db,tx,m,at,now);
            if(m.Purpose=="attack")return ArriveAttack(db,tx,m,at,now);
            if(m.Purpose=="pvp")return ArrivePvp(db,tx,m,at,now); // local-pvp-v1
            if(m.Purpose=="reinforce")return ArriveReinforce(db,tx,m,at,now);
            if(m.Purpose=="rallyjoin")return ArriveRallyJoin(db,tx,m,at,now);
            if(m.Purpose=="rally")return ArriveRally(db,tx,m,at,now);
            if(m.Purpose=="build")return ArriveBuild(db,tx,m,at,now); // local-alliance-territory-v1
            if(m.Purpose=="home")return Settle(db,tx,m with{State="returning"},now);
            var stationed=m with{State="stationed",FromX=m.ToX,FromY=m.ToY,LegStartMs=at,LegEndMs=at};
            Save(db,tx,stationed,now);PutObject(db,tx,stationed,now);Event(db,tx,stationed,"arrive",now);
            return AdvanceOne(db,tx,stationed,now);
        }
        if(m.State=="gathering" && m.GatherEndMs<=now)
        {
            var done=FinishGather(db,tx,m,(long)Math.Floor(m.GatherAmount),now);
            var back=GoHome(db,tx,done,m.ToX,m.ToY,m.GatherEndMs,"gathered");
            return AdvanceOne(db,tx,back,now);
        }
        if(m.State=="returning" && m.LegEndMs<=now)return Settle(db,tx,m,now);
        return m;
    }
    private LocalMarch Arrive(NpgsqlConnection db,NpgsqlTransaction tx,LocalMarch m,long at,long now)
    {
        var node=Node(db,tx,m.TargetId,true);
        LocalGatherTile? tile=node is null?null:Rules.Tiles.GetValueOrDefault((node.ResType,node.Level));
        var capacity=tile is null?0:(long)Math.Floor(m.LoadCapacity/tile.LoadRatio);
        var amount=node is null?0:Math.Min(capacity,Math.Floor(node.Remain));
        if(node is null || tile is null || node.OccupiedBy is not null || amount<1)
            return AdvanceOne(db,tx,GoHome(db,tx,m,m.ToX,m.ToY,at,"no-field"),now);
        var buffs=LocalBuffs.Current;
        var buff=(buffs?.GetBuff(db,tx,m.Character,LocalBuffTypes.GatherSpeed)??0)+(buffs?.GetBuff(db,tx,m.Character,LocalMarchRules.GatherBuff(node.ResType))??0);
        var rate=Rules.GatherRate(tile,buff);
        var duration=Math.Max(1000,checked((long)Math.Ceiling(amount/rate*1000)));
        var gathering=m with{State="gathering",FromX=m.ToX,FromY=m.ToY,LegStartMs=at,LegEndMs=at,GatherAmount=amount,GatherRate=rate,
            GatherStartMs=at,GatherEndMs=checked(at+duration),ResType=node.ResType,ResLevel=node.Level};
        Exec(db,tx,"UPDATE local_rss_nodes SET occupied_by=$2,updated_ms=$3 WHERE id=$1 AND occupied_by IS NULL",node.Id,m.Id,now);
        Save(db,tx,gathering,now);
        if(WorldObjectRegistry.Get(db,tx,m.Id) is not null)WorldObjectRegistry.Remove(db,tx,m.Id);
        WorldObjectRegistry.UpdatePayload(db,tx,node.Id,NodePayload(node with{OccupiedBy=m.Id},gathering,at));
        Event(db,tx,gathering,"gather",now);
        return AdvanceOne(db,tx,gathering,now);
    }
    // Exactly once: the state guard makes a second settlement a no-op.
    private LocalMarch Settle(NpgsqlConnection db,NpgsqlTransaction tx,LocalMarch m,long now)
    {
        if(Exec(db,tx,"UPDATE local_marches SET state='done',credited_ms=$2,updated_ms=$2,carried=$3,report_state=$4 WHERE id=$1 AND state IN ('moving','returning')",
            m.Id,now,m.Carried,m.Carried>0 && m.ResType>0?(_mail is null?"skipped":"pending"):"none")!=1)
            throw new InvalidDataException("March settlement state changed");
        if(m.Carried>0 && m.ResType>0 &&
           Exec(db,tx,"UPDATE resources SET amount=amount+$3 WHERE character_id=$1 AND kind=$2",m.Character,LocalMarchRules.ResourceKind(m.ResType),m.Carried)!=1)
            throw new InvalidDataException("Owned resource row missing");
        foreach(var u in m.Units)AddStock(db,tx,m.Character,u.UnitId,u.Count);
        if(Pvp is not null)CreditPvpLoot(db,tx,m,now); // local-pvp-v1: plunder carried home
        if(WorldObjectRegistry.Get(db,tx,m.Id) is not null)WorldObjectRegistry.Remove(db,tx,m.Id);
        var done=m with{State="done"};
        Event(db,tx,done,"home",now);
        Audit(db,tx,m.Character,"local_march_home",$"march:{m.Id},res:{m.ResType},carried:{m.Carried},units:{string.Join(';',m.Units.Select(u=>u.UnitId+"x"+u.Count))}",now);
        return done;
    }

    // Gathering report (MailRss 9001) after the committed settlement; the dedupe key
    // makes a retried delivery a no-op.
    public int SendPendingReports()
    {
        if(_mail is null)return 0;
        var pending=Read(db=>Marches(db,null,"m.report_state='pending' ORDER BY m.id LIMIT 50"));
        var sent=0;
        foreach(var m in pending)
        {
            try
            {
                var body=_protocol.Encode("MailRss",new Dictionary<string,object?>{["ResType"]=m.ResType,["ResValue"]=(double)m.Carried,["Level"]=m.ResLevel,
                    ["Time"]=Read(db=>(long)Scalar(db,null,"SELECT credited_ms FROM local_marches WHERE id=$1",m.Id)!)/1000,
                    ["Pos"]=new Dictionary<string,object?>{["X"]=(float)m.FromX,["Y"]=(float)m.FromY}});
                var mail=_mail.SendReport(m.Character,"Rss",body,"",null,"local-march-rss:"+m.Id.ToString(CultureInfo.InvariantCulture));
                Run(db=>Exec(db,null,"UPDATE local_marches SET report_state='sent',report_mail_id=$2 WHERE id=$1 AND report_state='pending'",m.Id,mail));
                sent++;
            }
            catch(Exception e) when(e is NpgsqlException or InvalidDataException or ArgumentException)
            {_logger?.LogWarning("Gathering report retained for retry: {Error}",e.GetType().Name);}
        }
        return sent;
    }

    // ---------------------------------------------------------------- resource fields (WP-4)
    public int RefreshFields(bool force=false)
    {
        if(!Rules.Settings.GatherEnabled)return 0;
        var now=NowMs;
        if(!force && now-_lastRefreshMs<Rules.Settings.RefreshSeconds*1000L)return 0;
        _lastRefreshMs=now;
        return Run(db=>
        {
            using var tx=db.BeginTransaction();
            Exec(db,tx,"SELECT pg_advisory_xact_lock($1)",FieldLock);
            var changes=0;
            foreach(var expired in Nodes(db,tx,"removed_ms IS NULL AND occupied_by IS NULL AND expires_ms<=$1",now)){RemoveNode(db,tx,expired,now);changes++;}
            if(!_fieldsTerrainChecked) // local-world-terrain-npc-v1: fields spawned on blocked terrain before this rule
            {
                changes+=DespawnBlocked(db,tx,"local_rss_nodes",WorldTerrainObject.Resource,"occupied_by IS NULL",now);
                _fieldsTerrainChecked=true;
            }
            var placement=World.Config.Placement;
            foreach(var castle in WorldObjectRegistry.All(db,tx,WorldObjectKind.Castle))
            {
                var origin="castle:"+castle.CharId.ToString(CultureInfo.InvariantCulture);
                var have=(long)Scalar(db,tx,"SELECT count(*) FROM local_rss_nodes WHERE origin=$1 AND removed_ms IS NULL",origin)!;
                var home=WorldCastlePlacement.OnHomeMap(db,tx,castle);
                for(var i=have;i<Rules.Settings.FieldsPerCastle;i++)
                {
                    var spot=FreeSpot(db,tx,placement,WorldTerrainObject.Resource,home,()=>
                    {
                        var angle=_random.NextDouble()*Math.PI*2;var r=placement.MinCastleDistance+_random.NextDouble()*(Rules.Settings.CastleRadius-placement.MinCastleDistance);
                        return(Math.Round(castle.X+Math.Cos(angle)*r),Math.Round(castle.Y+Math.Sin(angle)*r));
                    });
                    if(spot is null)break;
                    SpawnNode(db,tx,origin,spot.Value.X,spot.Value.Y,now);changes++;
                }
            }
            var global=(long)Scalar(db,tx,"SELECT count(*) FROM local_rss_nodes WHERE origin='global' AND removed_ms IS NULL")!;
            var span=WorldGrid.Extent-2*placement.Margin;
            for(var i=global;i<Rules.Settings.GlobalFields;i++)
            {
                var spot=FreeSpot(db,tx,placement,WorldTerrainObject.Resource,true,()=>(Math.Round(placement.Margin+_random.NextDouble()*span),Math.Round(placement.Margin+_random.NextDouble()*span)));
                if(spot is null)break;
                SpawnNode(db,tx,"global",spot.Value.X,spot.Value.Y,now);changes++;
            }
            tx.Commit();return changes;
        });
    }
    // 24 placement attempts. local-world-terrain-npc-v1: samples on blocked home-map terrain (object clearance) are
    // discarded without using up an attempt (at most 32 samples per attempt), so terrain does not thin out a refresh.
    private static (double X,double Y)? FreeSpot(NpgsqlConnection db,NpgsqlTransaction tx,WorldPlacementRules rules,WorldTerrainObject kind,bool homeMap,Func<(double X,double Y)> next)
    {
        const int attempts=24,samplesPerAttempt=32;
        for(int attempt=0,samples=0;attempt<attempts && samples<attempts*samplesPerAttempt;samples++)
        {
            var p=next();
            if(homeMap && rules.InsideMargin(p.X,p.Y) && !rules.ObjectTerrainClear(p.X,p.Y,kind))continue;
            attempt++;
            if(WorldCastlePlacement.CheckObject(db,tx,rules,p.X,p.Y,kind,homeMap)==WorldPlacementCheck.Free)return p;
        }
        return null;
    }
    private LocalRssNode SpawnNode(NpgsqlConnection db,NpgsqlTransaction tx,string origin,double x,double y,long now,int? type=null,int? level=null)
    {
        // The level is picked for the picked type (gems have no tiles above level 6; local-world-pve-v1 raises maxLevel to 8).
        var picked=type??PickType();
        var tile=Rules.Tiles[(picked,level??PickLevel(picked))];
        var obj=WorldObjectRegistry.Create(db,tx,WorldObjectKind.Resource,null,x,y,1f,"{}");
        var node=new LocalRssNode(obj.CharId,tile.Type,tile.Level,tile.Amount,tile.Amount,null,x,y,now,checked(now+tile.TimeLimitSeconds*1000),now);
        Exec(db,tx,"INSERT INTO local_rss_nodes(id,tile_id,res_type,level,max_amount,remain,origin,x,y,created_ms,expires_ms,updated_ms,rule_revision) VALUES($1,$2,$3,$4,$5,$5,$6,$7,$8,$9,$10,$9,$11)",
            node.Id,tile.Id,tile.Type,tile.Level,tile.Amount,origin,x,y,now,node.ExpiresMs,Rules.Revision);
        WorldObjectRegistry.UpdatePayload(db,tx,node.Id,NodePayload(node,null,now));
        return node;
    }
    // Explicit test/administration placement of one field (component checks).
    public LocalRssNode SpawnFieldAt(double x,double y,int type,int level)=>Run(db=>
    {
        using var tx=db.BeginTransaction();Exec(db,tx,"SELECT pg_advisory_xact_lock($1)",FieldLock);
        var node=SpawnNode(db,tx,"explicit",x,y,NowMs,type,level);tx.Commit();return node;
    });
    private int PickType()
    {
        var types=Rules.Settings.TypeWeights.Where(p=>p.Value>0 && Rules.Tiles.Keys.Any(k=>k.Type==p.Key)).ToArray();
        var roll=_random.NextDouble()*types.Sum(p=>p.Value);
        foreach(var (type,weight) in types){if(roll<weight)return type;roll-=weight;}
        return types[^1].Key;
    }
    private int PickLevel(int? type)
    {
        var t=type??1;
        var levels=Enumerable.Range(1,Rules.Settings.MaxLevel).Where(l=>Rules.Tiles.ContainsKey((t,l)) && l<=Rules.Settings.LevelWeights.Length && Rules.Settings.LevelWeights[l-1]>0).ToArray();
        if(levels.Length==0)return 1;
        var roll=_random.NextDouble()*levels.Sum(l=>Rules.Settings.LevelWeights[l-1]);
        foreach(var l in levels){var w=Rules.Settings.LevelWeights[l-1];if(roll<w)return l;roll-=w;}
        return levels[^1];
    }
    private static void RemoveNode(NpgsqlConnection db,NpgsqlTransaction tx,LocalRssNode node,long now)
    {
        Exec(db,tx,"UPDATE local_rss_nodes SET removed_ms=$2,updated_ms=$2 WHERE id=$1 AND removed_ms IS NULL",node.Id,now);
        if(WorldObjectRegistry.Get(db,tx,node.Id) is not null)WorldObjectRegistry.Remove(db,tx,node.Id);
    }

    // local-item-buffs-v1: March_Capacity 12005 of the running buff items (items 120/121). The client
    // (HeroHandler.GetHeroLeadership) reads 12005 only from the "item" source plus talents/skills/VIP/equipment,
    // which the server does not apply yet (0 without buff items).
    private static double CapacityBuff(NpgsqlConnection db,NpgsqlTransaction? tx,long character)
        =>LocalItemBuffStore.Current is { } items?items.Active(db,tx,character,items.NowMs).Where(b=>b.BuffId==LocalBuffTypes.MarchCapacity).Sum(b=>b.Value):0;
    // Search 1176: nearest free live fields of the asked type and level.
    public IReadOnlyList<LocalRssNode> Search(long character,int resType,int level)
    {
        var castle=World.EnsureCastle(character);
        return Read(db=>Nodes(db,null,"removed_ms IS NULL AND occupied_by IS NULL AND res_type=$1 AND level=$2",resType,level))
            .OrderBy(n=>WorldCastlePlacement.Distance(n.X,n.Y,castle.X,castle.Y)).ThenBy(n=>n.Id).Take(Rules.Settings.SearchResults).ToArray();
    }
    // 1137: leadership of a march's main commander, or the best idle commander.
    public (long Capacity,long Used) Capacity(long character,long charId)
    {
        var hall=Read(db=>HallLevel(db,null,character));
        var buff=Read(db=>CapacityBuff(db,null,character));
        if(Get(charId) is { Active:true } m && m.Character==character)
            return(LocalMarchRules.WithCapacityBuff(Rules.Capacity(m.Heroes.Single(h=>h.Label==1).Level,hall),buff),m.Units.Sum(u=>u.Count));
        return Read(db=>
        {
            var busy=BusyHeroes(db,null,character);
            var levels=OwnedHeroes(db,null,character).Where(p=>!busy.Contains(p.Key)).Select(p=>Hero(p.Value,1).Level).ToArray();
            return(levels.Length==0?0:LocalMarchRules.WithCapacityBuff(levels.Max(l=>Rules.LeadByHeroLevel.GetValueOrDefault(l))+Rules.CityBase(hall),buff),0L);
        });
    }

    // ---------------------------------------------------------------- wire payloads (register contract)
    public static Dictionary<string,object?> Pos(double x,double y)=>new(){["X"]=(float)x,["Y"]=(float)y};
    // Own rule local-formation-v1 (formation.marchFormation): the commander formation travels with the march as
    // TroopHero.FormationId and MapHeroBase.Formation (WorldMapHandler proto 86/0 BuildHeroFormationInSquare,
    // WorldMgr.GetCharShapeTypeByHeros reads the main commander's formationId). Off: unchanged payloads.
    public static bool ProjectFormation {get;set;}
    internal static Dictionary<string,object?> WithFormation(Dictionary<string,object?> hero,LocalMarchHero h,bool square)
    {
        if(ProjectFormation && h.Formation>0)
        {
            if(square)hero["Formation"]=new Dictionary<string,object?>{["Formation"]=h.Formation};
            else hero["FormationId"]=h.Formation;
        }
        return hero;
    }
    public Dictionary<string,object?> Troop(LocalMarch m)=>WithTag(new()
    {
        ["TroopId"]=m.Id,["PlayerId"]=WorldCharIds.Castle(m.Character),["PlayerName"]=m.PlayerName,
        ["Heros"]=m.Heroes.Select(h=>(object)WithFormation(new Dictionary<string,object?>{["HeroId"]=h.HeroId,["Label"]=h.Label,["Level"]=h.Level,["Star"]=h.Star,["Awaked"]=h.Awaked},h,false)).ToArray(),
        ["HeroLevel"]=m.Heroes.Single(h=>h.Label==1).Level,["TransferLimit"]=0,["TransferMax"]=0,["TransferUpdateTime"]=0L,
        ["Units"]=m.Units.Select(u=>(object)new Dictionary<string,object?>{["UnitId"]=u.UnitId,["Count"]=u.Count,["MaxCount"]=u.Count}).ToArray(),
        ["SUnits"]=m.Units.Select(u=>(object)new Dictionary<string,object?>{["UnitId"]=u.UnitId,["Count"]=(int)Math.Min(int.MaxValue,u.Count),["MaxCount"]=(int)Math.Min(int.MaxValue,u.Count)}).ToArray(),
        ["TownCenterLevel"]=m.HallLevel
    },m.Id);
    public Dictionary<string,object?> Square(LocalMarch m,long now)
    {
        var playerId=WorldCharIds.Castle(m.Character);
        var moving=m.State is "moving" or "returning";
        var (dx,dy)=(m.ToX-m.FromX,m.ToY-m.FromY);var len=Math.Sqrt(dx*dx+dy*dy);
        var square=new Dictionary<string,object?>
        {
            ["Char"]=new Dictionary<string,object?>{["Id"]=m.Id,["Type"]=1,["Pos"]=Pos(moving?m.FromX:m.ToX,moving?m.FromY:m.ToY),["Radius"]=1f,
                ["Dir"]=len>0.001?Pos(dx/len,dy/len):Pos(1,0),["AllianceId"]=AllianceOfCharacter?.Invoke(m.Character)??0L},
            ["PlayerId"]=playerId,["Name"]=m.PlayerName,["State"]=moving?2:3,["IsFighting"]=m.State=="fighting",["TownCenterLevel"]=m.HallLevel,
            ["Captain"]=new Dictionary<string,object?>{["PlayerId"]=playerId,["PlayerName"]=m.PlayerName,["TroopId"]=m.Id,
                ["Heros"]=m.Heroes.Select(h=>(object)WithFormation(new Dictionary<string,object?>{["HeroId"]=h.HeroId,["Level"]=h.Level,["Star"]=h.Star,["Label"]=h.Label,
                    ["Awaked"]=h.Awaked,["Skills"]=WorldMapService.ProtocolValue(JsonDocument.Parse(h.Skills.ToJsonString()).RootElement)},h,true)).ToArray(),
                ["Rage"]=new Dictionary<string,object?>{["Cur"]=0L,["Max"]=1000L},["SkillSystem"]=new Dictionary<string,object?>()},
            ["Troops"]=new object[]{Troop(m)},
            ["CaptainCastlePos"]=Pos(m.HomeX,m.HomeY)
        };
        if(moving)
        {
            var start=Pos(m.FromX,m.FromY);var end=Pos(m.ToX,m.ToY);
            square["Move"]=new Dictionary<string,object?>
            {
                ["MoveId"]=checked((m.Id-WorldCharIds.MarchBase)*1000+m.Leg%1000),["Pos"]=start,["Path"]=new object[]{start,end},
                ["Speed"]=(float)m.Speed,["PosTs"]=m.LegStartMs,["PathIdx"]=0,["StartTs"]=m.LegStartMs,
                ["Target"]=new Dictionary<string,object?>{["CharId"]=m.TargetId,["PlayerId"]=m.Purpose=="home"?playerId:WorldCharIds.KindOf(m.TargetId)==WorldObjectKind.Castle?m.TargetId:0L,["AllianceId"]=0L}
            };
        }
        return square;
    }
    public string SquarePayload(LocalMarch m,long now)=>JsonSerializer.Serialize(new Dictionary<string,object?>{["wire"]="Squares",["fields"]=Square(m,now)});
    public Dictionary<string,object?> Rss(LocalRssNode n,LocalMarch? gatherer,long updateMs)
    {
        var rss=new Dictionary<string,object?>
        {
            ["Char"]=new Dictionary<string,object?>{["Id"]=n.Id,["Type"]=6,["Pos"]=Pos(n.X,n.Y),["Radius"]=1f,["Dir"]=Pos(0,1),["AllianceId"]=0L},
            ["ResType"]=n.ResType,["Level"]=n.Level,["Max"]=n.Max,["Remain"]=n.Remain,["UpdateTime"]=updateMs,
            ["Speed"]=gatherer is null?0d:gatherer.GatherRate,["Troops"]=Array.Empty<object>()
        };
        if(gatherer is not null)
        {
            rss["PlayerId"]=WorldCharIds.Castle(gatherer.Character);rss["Name"]=gatherer.PlayerName;rss["CaptainCastlePos"]=Pos(gatherer.HomeX,gatherer.HomeY);
            rss["Troops"]=new object[]{new Dictionary<string,object?>{["Troop"]=Troop(gatherer),["StartTime"]=gatherer.GatherStartMs,["Load"]=gatherer.GatherAmount,
                ["Speed"]=gatherer.GatherRate,["Collected"]=0d,["UpdateTime"]=gatherer.GatherStartMs}};
        }
        return rss;
    }
    private string NodePayload(LocalRssNode n,LocalMarch? gatherer,long updateMs)=>JsonSerializer.Serialize(new Dictionary<string,object?>{["wire"]="Rss",["fields"]=Rss(n,gatherer,updateMs)});
    // TroopIndexInfo (1005). Times are epoch milliseconds; CollectSpeed is resources per
    // millisecond (client: collected + CollectSpeed*ratio*(now-CollectStartTime)).
    public Dictionary<string,object?> Index(LocalMarch m,long now)
    {
        var index=new Dictionary<string,object?>{["TroopId"]=m.Id,["Action"]=m.Active?1:2};
        if(!m.Active)return index;
        var gathering=m.State=="gathering";var pos=Clamp(m.PositionAt(now));
        var tile=m.ResType>0?Rules.Tiles.GetValueOrDefault((m.ResType,m.ResLevel)):null;
        var load=tile is null?(double)m.LoadCapacity:Math.Floor(m.LoadCapacity/tile.LoadRatio);
        index["Troop"]=Troop(m);
        index["State"]=m.State switch{"gathering"=>6,"stationed"=>4,"fighting"=>LocalCombatRules.TroopStateAttack,"rallying"=>7,"reinforcing" or "building"=>8,_=>2};
        // fix/garrison-3: a garrison has no square on the map; like a gatherer (carrier = the field) its carrier is the city it
        // sits in (CharType 3 Castle). Clienttest: B's troop list showed no garrison.
        var garrison=m.State=="reinforcing" && WorldCharIds.KindOf(m.TargetId)==WorldObjectKind.Castle;
        // local-kvk-season-v1: a stronghold garrison's carrier is the stronghold (UIObjectAllUITroopsManage GetTargetName:
        // CharType 4 Fortress / 5 Pass, StrongholdType, AsAbbr).
        var strongholdCarrier=m.State=="reinforcing" && WorldCharIds.KindOf(m.TargetId)==WorldObjectKind.Npc?StrongholdCarrier?.Invoke(m.TargetId):null;
        index["Carrier"]=gathering?CharInfo(m.TargetId,m.ToX,m.ToY,6,m.ResType,m.ResLevel)
            :garrison?CharInfo(m.TargetId,m.ToX,m.ToY,3,0,0)
            :strongholdCarrier is { } sc?sc
            :CharInfo(m.Id,m.FromX,m.FromY,1,m.ResType,m.ResLevel);
        if(m.State!="stationed")
            index["Target"]=m.Purpose=="home"?CharInfo(m.TargetId,m.ToX,m.ToY,3,0,0):m.Purpose=="gather"?CharInfo(m.TargetId,m.ToX,m.ToY,6,m.ResType,m.ResLevel)
                :m.Purpose=="attack"?CharInfo(m.TargetId,m.ToX,m.ToY,1,0,0)
                :m.Purpose=="build"?CharInfo(m.TargetId,m.ToX,m.ToY,7,0,0) // CharType AllianceBuilding (local-alliance-territory-v1)
                :m.Purpose is "pvp" or "reinforce" or "rally" or "rallyjoin" && m.TargetId>0?CharInfo(m.TargetId,m.ToX,m.ToY,WorldCharIds.KindOf(m.TargetId)==WorldObjectKind.Castle?3:WorldCharIds.KindOf(m.TargetId)==WorldObjectKind.Resource?6:1,0,0)
                :CharInfo(m.Id,m.ToX,m.ToY,1,0,0);
        index["Pos"]=Pos(pos.X,pos.Y);
        index["Load"]=gathering?m.GatherAmount+m.Carried:load;
        index["Collected"]=(double)m.Carried;
        index["CollectStartTime"]=gathering?m.GatherStartMs:0L;
        index["CollectSpeed"]=gathering?m.GatherRate/1000d:0d;
        index["StartTime"]=gathering?m.GatherStartMs:m.LegStartMs;
        index["EndTime"]=gathering?m.GatherEndMs:m.LegEndMs;
        index["CharId"]=m.Id;index["CharType"]=1;
        return index;
    }
    private static Dictionary<string,object?> CharInfo(long id,double x,double y,int type,int resType,int level)
    {
        var info=new Dictionary<string,object?>{["CharId"]=id,["Pos"]=Pos(x,y),["CharType"]=type};
        if(resType>0){info["ResType"]=resType;info["Level"]=level;}
        return info;
    }

    // ---------------------------------------------------------------- helpers
    private void PutObject(NpgsqlConnection db,NpgsqlTransaction tx,LocalMarch m,long now)
    {
        // local-pvp-v1: a garrison or a waiting rally member is inside a city, not on the map.
        // local-alliance-territory-v1: a march working on an alliance building is inside it as well.
        if(m.State is "reinforcing" or "rallying" or "building"){if(WorldObjectRegistry.Get(db,tx,m.Id) is not null)WorldObjectRegistry.Remove(db,tx,m.Id);return;}
        var (x,y)=m.State is "moving" or "returning"?(m.FromX,m.FromY):(m.ToX,m.ToY);
        (x,y)=Clamp((x,y));
        var payload=SquarePayload(m,now);
        if(WorldObjectRegistry.Get(db,tx,m.Id) is not { } o){WorldObjectRegistry.Create(db,tx,WorldObjectKind.March,m.Character,x,y,1f,payload,m.Id);return;}
        if(o.X!=x || o.Y!=y)WorldObjectRegistry.Move(db,tx,m.Id,x,y);
        WorldObjectRegistry.UpdatePayload(db,tx,m.Id,payload);
    }
    private static (double X,double Y) Clamp((double X,double Y) p)=>(Math.Clamp(p.X,0,WorldGrid.Extent-0.01),Math.Clamp(p.Y,0,WorldGrid.Extent-0.01));
    private static void Save(NpgsqlConnection db,NpgsqlTransaction tx,LocalMarch m,long now)
    {
        if(Exec(db,tx,"""
            UPDATE local_marches SET state=$2,purpose=$3,from_x=$4,from_y=$5,to_x=$6,to_y=$7,leg_start_ms=$8,leg_end_ms=$9,leg=$10,target_id=$11,res_type=$12,res_level=$13,
              gather_amount=$14,gather_rate=$15,gather_start_ms=$16,gather_end_ms=$17,carried=$18,home_x=$19,home_y=$20,updated_ms=$21
            WHERE id=$1 AND state<>'done'
            """,m.Id,m.State,m.Purpose,m.FromX,m.FromY,m.ToX,m.ToY,m.LegStartMs,m.LegEndMs,m.Leg,m.TargetId,m.ResType,m.ResLevel,
            m.GatherAmount,m.GatherRate,m.GatherStartMs,m.GatherEndMs,m.Carried,m.HomeX,m.HomeY,now)!=1)throw new InvalidDataException("March row changed");
    }
    private static void Event(NpgsqlConnection db,NpgsqlTransaction tx,LocalMarch m,string kind,long now)
        =>Exec(db,tx,"INSERT INTO local_march_events(character_id,march_id,kind,created_ms) VALUES($1,$2,$3,$4)",m.Character,m.Id,kind,now);
    private static void Audit(NpgsqlConnection db,NpgsqlTransaction tx,long character,string kind,string detail,long now)
    {
        if(Scalar(db,tx,"SELECT to_regclass('actions') IS NOT NULL") is true)
            Exec(db,tx,"INSERT INTO actions(character_id,kind,detail,created_at) VALUES($1,$2,$3,$4)",character,kind,detail,DateTimeOffset.FromUnixTimeMilliseconds(now));
    }
    private static void Lock(NpgsqlConnection db,NpgsqlTransaction tx,long account,long character)
    {
        if(Scalar(db,tx,"SELECT id FROM characters WHERE id=$1 AND account_id=$2 FOR UPDATE",character,account) is not long)
            throw new UnauthorizedAccessException("Character is not owned by this account");
    }
    private static int HallLevel(NpgsqlConnection db,NpgsqlTransaction? tx,long character)
        =>Scalar(db,tx,"SELECT max(level) FROM buildings WHERE character_id=$1 AND kind='city_hall'",character) is int l?l:1;
    private static long ActiveCount(NpgsqlConnection db,NpgsqlTransaction tx,long character)
    {
        var count=(long)Scalar(db,tx,"SELECT count(*) FROM local_marches WHERE character_id=$1 AND state<>'done'",character)!;
        // Historical prototype march (single-player, table marches) occupies a slot until settled.
        if(Scalar(db,tx,"SELECT to_regclass('marches') IS NOT NULL") is true &&
           Scalar(db,tx,"SELECT EXISTS(SELECT 1 FROM marches WHERE character_id=$1 AND NOT completed)",character) is true)count++;
        return count;
    }
    public bool LegacyMarchAllowed(long account,long character,out int code)
    {
        code=Ok;
        var result=Read(db=>
        {
            using var tx=db.BeginTransaction();
            var c=ActiveCount(db,tx,character)>=Rules.MarchLimit(HallLevel(db,tx,character))?MarchCntLimit:
                Scalar(db,tx,"SELECT hero_id FROM armies WHERE character_id=$1 ORDER BY id LIMIT 1",character) is int hero && BusyHeroes(db,tx,character).Contains(hero)?HeroRepeatDispatch:Ok;
            tx.Rollback();return c;
        });
        code=result;return result==Ok;
    }
    private static HashSet<int> BusyHeroes(NpgsqlConnection db,NpgsqlTransaction? tx,long character)
    {
        var busy=new HashSet<int>();
        using(var c=Cmd(db,tx,"SELECT heroes::text FROM local_marches WHERE character_id=$1 AND state<>'done'",character))
        using(var r=c.ExecuteReader())
            while(r.Read())foreach(var h in JsonNode.Parse(r.GetString(0))!.AsArray())busy.Add(h!["HeroId"]!.GetValue<int>());
        if(Scalar(db,tx,"SELECT to_regclass('marches') IS NOT NULL") is true &&
           Scalar(db,tx,"SELECT EXISTS(SELECT 1 FROM marches WHERE character_id=$1 AND NOT completed)",character) is true &&
           Scalar(db,tx,"SELECT hero_id FROM armies WHERE character_id=$1 ORDER BY id LIMIT 1",character) is int legacy)busy.Add(legacy);
        return busy;
    }
    // Owned commanders: retained native_hero_state, overlaid by local-commanders-v1.
    private static Dictionary<int,JsonObject> OwnedHeroes(NpgsqlConnection db,NpgsqlTransaction? tx,long character)
    {
        var heroes=new Dictionary<int,JsonObject>();
        foreach(var table in new[]{"native_hero_state","local_commander_heroes"})
        {
            if(Scalar(db,tx,"SELECT to_regclass($1) IS NOT NULL",table) is not true)continue;
            using var c=Cmd(db,tx,$"SELECT hero_id,message::text FROM {table} WHERE character_id=$1",character);
            using var r=c.ExecuteReader();
            while(r.Read())heroes[r.GetInt32(0)]=JsonNode.Parse(r.GetString(1))!.AsObject();
        }
        return heroes;
    }
    private static LocalMarchHero Hero(JsonObject doc,int label)
    {
        var skills=doc["Skills"] is JsonArray s?JsonNode.Parse(s.ToJsonString())!.AsArray():new JsonArray();
        return new(doc["HeroId"]!.GetValue<int>(),label,doc["Level"]?.GetValue<int>()??1,doc["Star"]?.GetValue<int>()??1,doc["Awaked"]?.GetValue<bool>()??false,skills)
            {Formation=ProjectFormation?LocalFormationRules.Active(doc):0};
    }
    // Component checks (LocalFormationComponentChecks): the dispatch-time commander projection and its storage round trip.
    internal static LocalMarchHero MarchHero(JsonObject doc,int label)=>Hero(doc,label);
    internal static string MarchHeroesJson(IEnumerable<LocalMarchHero> heroes)=>HeroesJson(heroes);
    private static string HeroesJson(IEnumerable<LocalMarchHero> heroes)=>new JsonArray(heroes.Select(h=>
    {
        var json=new JsonObject{["HeroId"]=h.HeroId,["Label"]=h.Label,["Level"]=h.Level,["Star"]=h.Star,["Awaked"]=h.Awaked,["Skills"]=JsonNode.Parse(h.Skills.ToJsonString())};
        if(h.Formation>0)json["Formation"]=h.Formation; // local-formation-v1, absent for marches without a formation
        return (JsonNode)json;
    }).ToArray()).ToJsonString();

    // Stock locations as in local-troops-v1: unit 1 -> armies, 2-4 -> native_training_unit_stock, others -> local_troop_stock.
    private static bool TakeStock(NpgsqlConnection db,NpgsqlTransaction tx,long character,int unit,long count)
    {
        if(unit==1)
            return Scalar(db,tx,"SELECT count(*) FROM armies WHERE character_id=$1 AND unit_id=1",character) is long n && n==1 &&
                Exec(db,tx,"UPDATE armies SET unit_count=unit_count-$2 WHERE character_id=$1 AND unit_id=1 AND unit_count>=$2",character,count)==1;
        var table=unit<=4?"native_training_unit_stock":"local_troop_stock";
        if(Scalar(db,tx,"SELECT to_regclass($1) IS NOT NULL",table) is not true)return false;
        return Exec(db,tx,$"UPDATE {table} SET unit_count=unit_count-$3 WHERE character_id=$1 AND unit_id=$2 AND unit_count>=$3",character,unit,count)==1;
    }
    private static void AddStock(NpgsqlConnection db,NpgsqlTransaction tx,long character,int unit,long count)
    {
        if(unit==1)
        {
            if(Exec(db,tx,"UPDATE armies SET unit_count=unit_count+$2 WHERE character_id=$1 AND unit_id=1",character,count)!=1)throw new InvalidDataException("Infantry stock target changed");
            return;
        }
        var table=unit<=4?"native_training_unit_stock":"local_troop_stock";
        Exec(db,tx,$"INSERT INTO {table}(character_id,unit_id,unit_count) VALUES($1,$2,$3) ON CONFLICT(character_id,unit_id) DO UPDATE SET unit_count={table}.unit_count+EXCLUDED.unit_count",character,unit,count);
    }

    private const string MarchColumns="""
        m.id,m.account_id,m.character_id,m.state,m.purpose,m.heroes::text,m.speed,m.load_capacity,m.from_x,m.from_y,m.to_x,m.to_y,m.leg_start_ms,m.leg_end_ms,m.leg,
        m.target_id,m.res_type,m.res_level,m.gather_amount,m.gather_rate,m.gather_start_ms,m.gather_end_ms,m.carried,m.report_state,m.player_name,m.hall_level,m.home_x,m.home_y,m.created_ms,
        coalesce((to_jsonb(m)->>'rally_id')::bigint,0)
        """;
    private static List<LocalMarch> Marches(NpgsqlConnection db,NpgsqlTransaction? tx,string where,params object[] args)
    {
        var rows=new List<LocalMarch>();
        using(var c=Cmd(db,tx,"SELECT "+MarchColumns+" FROM local_marches m WHERE "+where,args))
        using(var r=c.ExecuteReader())
            while(r.Read())
            {
                var heroes=JsonNode.Parse(r.GetString(5))!.AsArray().Select(h=>new LocalMarchHero(h!["HeroId"]!.GetValue<int>(),h["Label"]!.GetValue<int>(),
                    h["Level"]!.GetValue<int>(),h["Star"]!.GetValue<int>(),h["Awaked"]!.GetValue<bool>(),h["Skills"] is JsonArray s?JsonNode.Parse(s.ToJsonString())!.AsArray():new JsonArray())
                    {Formation=h["Formation"]?.GetValue<int>()??0}).ToArray();
                rows.Add(new(r.GetInt64(0),r.GetInt64(1),r.GetInt64(2),r.GetString(3),r.GetString(4),heroes,[],r.GetDouble(6),r.GetInt64(7),
                    r.GetDouble(8),r.GetDouble(9),r.GetDouble(10),r.GetDouble(11),r.GetInt64(12),r.GetInt64(13),r.GetInt32(14),r.GetInt64(15),r.GetInt32(16),r.GetInt32(17),
                    r.GetDouble(18),r.GetDouble(19),r.GetInt64(20),r.GetInt64(21),r.GetInt64(22),r.GetString(23),r.GetString(24),r.GetInt32(25),r.GetDouble(26),r.GetDouble(27),r.GetInt64(28)){RallyId=r.GetInt64(29)});
            }
        for(var i=0;i<rows.Count;i++)
        {
            var units=new List<LocalMarchUnitCount>();
            using(var c=Cmd(db,tx,"SELECT unit_id,unit_count FROM local_march_units WHERE march_id=$1 ORDER BY unit_id",rows[i].Id))
            using(var r=c.ExecuteReader())while(r.Read())units.Add(new(r.GetInt32(0),r.GetInt64(1)));
            rows[i]=rows[i] with{Units=units.ToArray()};
        }
        return rows;
    }
    private static LocalRssNode? Node(NpgsqlConnection db,NpgsqlTransaction? tx,long id,bool forUpdate)
        =>Nodes(db,tx,"id=$1 AND removed_ms IS NULL"+(forUpdate?" FOR UPDATE":""),id).SingleOrDefault();
    private static List<LocalRssNode> Nodes(NpgsqlConnection db,NpgsqlTransaction? tx,string where,params object[] args)
    {
        using var c=Cmd(db,tx,"SELECT id,res_type,level,max_amount,remain,occupied_by,x,y,created_ms,expires_ms,updated_ms FROM local_rss_nodes WHERE "+where,args);
        using var r=c.ExecuteReader();var list=new List<LocalRssNode>();
        while(r.Read())list.Add(new(r.GetInt64(0),r.GetInt32(1),r.GetInt32(2),r.GetDouble(3),r.GetDouble(4),r.IsDBNull(5)?null:r.GetInt64(5),
            r.GetDouble(6),r.GetDouble(7),r.GetInt64(8),r.GetInt64(9),r.GetInt64(10)));
        return list;
    }
    private T Run<T>(Func<NpgsqlConnection,T> action){using var db=_data.OpenConnection();return action(db);}
    private T Read<T>(Func<NpgsqlConnection,T> action){using var db=_data.OpenConnection();return action(db);}
    private static NpgsqlCommand Cmd(NpgsqlConnection db,NpgsqlTransaction? tx,string sql,params object?[] args)=>WorldObjectRegistry.Cmd(db,tx,sql,args);
    private static object? Scalar(NpgsqlConnection db,NpgsqlTransaction? tx,string sql,params object?[] args)=>WorldObjectRegistry.Scalar(db,tx,sql,args);
    private static int Exec(NpgsqlConnection db,NpgsqlTransaction? tx,string sql,params object?[] args)=>WorldObjectRegistry.Exec(db,tx,sql,args);
}

public sealed class LocalMarchDeniedException(int code):Exception("March command denied"){public int Code {get;}=code;}

// One process-wide worker: due transitions, field refresh and report delivery.
public sealed class LocalMarchSimulation(LocalMarchService service,ILogger<LocalMarchSimulation> logger):BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try{service.RefreshFields(force:true);service.RefreshBarbarians(force:true);service.RefreshForts(force:true);}
        catch(Exception error) when(error is not OperationCanceledException){logger.LogError("Initial field spawn failed: {Error}",error.GetType().Name);}
        using var timer=new PeriodicTimer(TimeSpan.FromMilliseconds(250));
        try
        {
            while(await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    var n=service.Advance(stoppingToken);
                    if(n>0)logger.LogInformation("Local march transitions: {Count}",n);
                    var f=service.RefreshFields();
                    if(f>0)logger.LogInformation("Local resource fields changed: {Count}",f);
                    var b=service.RefreshBarbarians();
                    if(b>0)logger.LogInformation("Local barbarians changed: {Count}",b);
                    var fo=service.RefreshForts();
                    if(fo>0)logger.LogInformation("Local barbarian forts changed: {Count}",fo);
                    service.RefreshStrongholdsPeriodically(); // local-kvk-combat-v1: protection end -> attackable again
                }
                catch(Exception error) when(error is not OperationCanceledException)
                {logger.LogError("March progression retained for retry: {Error}",error.GetType().Name);}
            }
        }
        catch(OperationCanceledException){}
    }
}
