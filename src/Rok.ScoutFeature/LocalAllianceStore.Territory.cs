using System.Text.Json;
using Npgsql;
using Rok.Persistence;

public sealed record LocalAllianceBuilding(long Id,long Alliance,int Type,int Num,int ConfigId,double X,double Y,int CellX,int CellY,string State,
    double WorkTotal,double WorkDone,long WorkMs,double SpeedPerMs,long Troops,long DueMs,long ExpireMs,long CreatedMs,long? CompletedMs,long? RemoveMs,long Builder)
{
    public bool Building=>State=="building";
    public bool Done=>State=="done";
    // Remaining work at 'now' (client AllianceBuildHandler.DoBuildProgressClientCalc: remain - speed * (ServerTime - start)).
    public double RemainAt(long now)=>Math.Max(0,WorkTotal-WorkDone-SpeedPerMs*Math.Max(0,now-WorkMs));
}
public sealed record LocalAllianceTerritory(long Alliance,int Color,string Abbr,(int X,int Y)[] Cells);
// Troops of a building (filled by LocalMarchService: marches inside and on their way).
public sealed record LocalBuildingTroops(object[] Troops,object[] MapTroops,object[] Marchs,Dictionary<string,object?> Captain,long Count);
public sealed record LocalTerritoryResult(int Code,long Id=0,(double X,double Y)? Pos=null);

// Own rule local-alliance-territory-v1 (docs/local-rules/alliance-territory.md): alliance fortress and flags.
// Placement, costs, removal and the territory grid live here under the alliance advisory lock; the
// construction by troop marches (arrival, progress, completion) runs in LocalMarchService (march
// transactions) through the static helpers below, which never take the alliance lock themselves except
// on completion (background worker, no character lock held).
public sealed partial class LocalAllianceStore
{
    // Composition hooks (null = feature off / no world map).
    public static Func<NpgsqlConnection,NpgsqlTransaction?,long,LocalBuildingTroops>? BuildingTroops { get; set; }
    public static Action? TerritoryChanged { get; set; }
    // Process-wide instance when the territory is on (like LocalMarchService.Current).
    public static LocalAllianceStore? TerritoryCurrent { get; set; }
    // World placement rules of the map (terrain mask, local-world-terrain-npc-v1); set by LocalMarchService.EnableTerritory.
    public WorldPlacementRules? WorldPlacement { get; set; }
    public const string TestSeedPurpose="explicit-territory-test-fixture";
    private LocalAllianceTerritoryRules T=>Rules.Territory??throw new InvalidOperationException("local-alliance-territory-v1 is off");

    private const string TerritorySchemaSql="""
        CREATE TABLE IF NOT EXISTS local_alliance_buildings(
         id bigint PRIMARY KEY CHECK(id BETWEEN 2000000000000 AND 2999999999999),
         alliance_id bigint NOT NULL REFERENCES local_alliances(id),
         type integer NOT NULL CHECK(type IN (1,2)),num integer NOT NULL CHECK(num>0),config_id integer NOT NULL,
         x double precision NOT NULL,y double precision NOT NULL,cell_x integer NOT NULL,cell_y integer NOT NULL,
         state text NOT NULL CHECK(state IN ('building','done','removed')),
         work_total double precision NOT NULL CHECK(work_total>0),work_done double precision NOT NULL DEFAULT 0 CHECK(work_done>=0),
         work_ms bigint NOT NULL,speed_per_ms double precision NOT NULL DEFAULT 0 CHECK(speed_per_ms>=0),troops bigint NOT NULL DEFAULT 0 CHECK(troops>=0),
         due_ms bigint NOT NULL DEFAULT 0,expire_ms bigint NOT NULL,created_ms bigint NOT NULL,completed_ms bigint,remove_ms bigint,removed_ms bigint,
         removed_reason text,builder_id bigint NOT NULL REFERENCES characters(id),costs jsonb NOT NULL,rule_revision text NOT NULL,rule_json jsonb NOT NULL,
         CHECK((state='removed')=(removed_ms IS NOT NULL)),CHECK((state='done')=(completed_ms IS NOT NULL) OR state='removed'));
        CREATE UNIQUE INDEX IF NOT EXISTS local_alliance_buildings_number ON local_alliance_buildings(alliance_id,type,num) WHERE state<>'removed';
        CREATE INDEX IF NOT EXISTS local_alliance_buildings_live ON local_alliance_buildings(alliance_id) WHERE state<>'removed';
        CREATE TABLE IF NOT EXISTS local_alliance_rem_units(
         char_id bigint PRIMARY KEY,unit_types jsonb NOT NULL,character_id bigint NOT NULL REFERENCES characters(id),updated_ms bigint NOT NULL);
        CREATE TABLE IF NOT EXISTS local_alliance_test_seed(
         alliance_id bigint PRIMARY KEY REFERENCES local_alliances(id),seed_key text NOT NULL UNIQUE,
         extra_members integer NOT NULL CHECK(extra_members BETWEEN 0 AND 100),extra_power bigint NOT NULL CHECK(extra_power>=0),
         purpose text NOT NULL CHECK(purpose='explicit-territory-test-fixture'),earned_reward boolean NOT NULL DEFAULT false CHECK(NOT earned_reward),
         detail jsonb NOT NULL,created_ms bigint NOT NULL);
        ALTER TABLE local_alliance_test_seed ADD COLUMN IF NOT EXISTS prebuilt_state text;
        """;
    private void InstallTerritory(NpgsqlConnection db,NpgsqlTransaction tx)=>Exec(db,tx,TerritorySchemaSql);

    // ---------------------------------------------------------------- reads
    private const string BuildingColumns="id,alliance_id,type,num,config_id,x,y,cell_x,cell_y,state,work_total,work_done,work_ms,speed_per_ms,troops,due_ms,expire_ms,created_ms,completed_ms,remove_ms,builder_id";
    internal static LocalAllianceBuilding[] Buildings(NpgsqlConnection db,NpgsqlTransaction? tx,string where,params object?[] args)
    {
        if(Scalar(db,tx,"SELECT to_regclass('public.local_alliance_buildings') IS NOT NULL") is not true)return [];
        using var c=Cmd(db,tx,$"SELECT {BuildingColumns} FROM local_alliance_buildings WHERE {where}",args);
        using var r=c.ExecuteReader();var list=new List<LocalAllianceBuilding>();
        while(r.Read())list.Add(new(r.GetInt64(0),r.GetInt64(1),r.GetInt32(2),r.GetInt32(3),r.GetInt32(4),r.GetDouble(5),r.GetDouble(6),r.GetInt32(7),r.GetInt32(8),
            r.GetString(9),r.GetDouble(10),r.GetDouble(11),r.GetInt64(12),r.GetDouble(13),r.GetInt64(14),r.GetInt64(15),r.GetInt64(16),r.GetInt64(17),
            r.IsDBNull(18)?null:r.GetInt64(18),r.IsDBNull(19)?null:r.GetInt64(19),r.GetInt64(20)));
        return list.ToArray();
    }
    public static LocalAllianceBuilding? Building(NpgsqlConnection db,NpgsqlTransaction? tx,long id,bool forUpdate=false)
        =>Buildings(db,tx,"id=$1"+(forUpdate?" FOR UPDATE":""),id).SingleOrDefault();
    public LocalAllianceBuilding? Building(long id){using var db=_data.OpenConnection();return Building(db,null,id);}
    public LocalAllianceBuilding[] AllianceBuildings(long alliance){using var db=_data.OpenConnection();return Buildings(db,null,"alliance_id=$1 AND state<>'removed' ORDER BY type DESC,num",alliance);}
    // 243 ApiWorldAsBuildingListReq (StrategicMapHandler, strategic view): every standing alliance building of the kingdom
    // as MapAllianceBuildingV3 {CharId, Pos, Type, AllianceId, AllianceAbbr, AllianceLogo} (finished and under construction).
    public List<Dictionary<string,object?>> StrategicBuildings()
    {
        using var db=_data.OpenConnection();
        var list=new List<Dictionary<string,object?>>();
        foreach(var b in Buildings(db,null,"state IN ('building','done') ORDER BY alliance_id,type DESC,num"))
        {
            if(Alliance(db,null,b.Alliance) is not { } a)continue;
            list.Add(new(){["CharId"]=b.Id,["Pos"]=Pos(b.X,b.Y),["Type"]=b.Type,["AllianceId"]=a.Id,["AllianceAbbr"]=a.Abbr,["AllianceLogo"]=a.Logo,
                ["IsTurret"]=false,["IsOutpost"]=false});
        }
        return list;
    }    public static bool IsBuildingId(long id)=>WorldCharIds.KindOf(id)==WorldObjectKind.Npc;
    // The alliance advisory lock for transactions of other stores (march worker) that change alliance state.
    internal static void LockAlliance(NpgsqlConnection db,NpgsqlTransaction tx)=>Scalar(db,tx,"SELECT pg_advisory_xact_lock($1)",MutationLock);

    // Test fixture boost (local_alliance_test_seed): virtual members/power counted for the requirements and the shown totals.
    private static (int Members,long Power) Boost(NpgsqlConnection db,NpgsqlTransaction? tx,long alliance)
    {
        if(Scalar(db,tx,"SELECT to_regclass('public.local_alliance_test_seed') IS NOT NULL") is not true)return(0,0);
        using var c=Cmd(db,tx,"SELECT extra_members,extra_power FROM local_alliance_test_seed WHERE alliance_id=$1",alliance);
        using var r=c.ExecuteReader();return r.Read()?(r.GetInt32(0),r.GetInt64(1)):(0,0);
    }
    public (int Members,long Power) Boost(long alliance){using var db=_data.OpenConnection();return Boost(db,null,alliance);}
    public int EffectiveMemberCount(long alliance)=>MemberCount(alliance)+Boost(alliance).Members;
    public long EffectivePower(long alliance)=>AlliancePower(alliance)+Boost(alliance).Power;

    // Flag limit: alliancelevel Flag + completed alliance technique levels with buff 14003 (AllianceBuildHandler.GetFlagMaxNum).
    private int FlagLimit(NpgsqlConnection db,NpgsqlTransaction? tx,long alliance)
    {
        var bonus=0d;
        if(Rules.Ext is {} ext && Scalar(db,tx,"SELECT to_regclass('public.local_alliance_techniques') IS NOT NULL") is true)
            foreach(var n in Nodes(db,tx,alliance))
                if(n.Level>0 && ext.Row(n.Type,n.Level) is {BuffType:LocalAllianceTerritoryRules.FlagLimitBuff} row)bonus+=row.BuffValue;
        return T.BaseFlagLimit+(int)Math.Floor(bonus);
    }
    public int FlagLimit(long alliance){using var db=_data.OpenConnection();return FlagLimit(db,null,alliance);}

    // ---------------------------------------------------------------- territory grid
    public static LocalAllianceTerritory[] Territories(NpgsqlConnection db,NpgsqlTransaction? tx,LocalAllianceTerritoryRules rules)
    {
        var result=new List<LocalAllianceTerritory>();
        foreach(var group in Buildings(db,tx,"state='done' ORDER BY alliance_id,id").GroupBy(b=>b.Alliance))
        {
            var a=Alliance(db,tx,group.Key);if(a is null)continue;
            var cells=new HashSet<(int,int)>();
            foreach(var b in group)foreach(var cell in rules.Cells(b.Type,b.CellX,b.CellY))cells.Add(cell);
            result.Add(new(a.Id,a.Color,a.Abbr,cells.OrderBy(c=>c.Item1).ThenBy(c=>c.Item2).ToArray()));
        }
        return result.ToArray();
    }
    public LocalAllianceTerritory[] Territories(){using var db=_data.OpenConnection();return Territories(db,null,T);}
    public int TerritoryCells(long alliance)=>Rules.Territory is null?0:Territories().FirstOrDefault(t=>t.Alliance==alliance)?.Cells.Length??0;
    // MapAsTerritory list for a view rectangle (WorldMapNtf.AsTerritorys / TerritoryUpdateNtf): cells of every alliance in the
    // rectangle widened by the client's TerritoryGridRadius (8 cells), so a camera move never leaves stale cells.
    public object[] TerritoryFrames(WorldRect view)
    {
        if(Rules.Territory is null)return [];
        var margin=8*LocalAllianceTerritoryRules.CellUnits;
        var (x0,y0,x1,y1)=(LocalAllianceTerritoryRules.Cell(view.MinX-margin),LocalAllianceTerritoryRules.Cell(view.MinY-margin),
            LocalAllianceTerritoryRules.Cell(view.MaxX+margin),LocalAllianceTerritoryRules.Cell(view.MaxY+margin));
        return Territories().Select(t=>(object)new Dictionary<string,object?>
        {
            ["AllianceId"]=t.Alliance,["Color"]=t.Color,["Abbr"]=t.Abbr,
            ["List"]=t.Cells.Where(c=>c.X>=x0 && c.X<=x1 && c.Y>=y0 && c.Y<=y1)
                .Select(c=>(object)new Dictionary<string,object?>{["GridPos"]=new Dictionary<string,object?>{["X"]=c.X,["Y"]=c.Y},["Active"]=true}).ToArray()
        }).ToArray();
    }

    // TerritoryOutlineListAck.List (1156; StrategicMapHandler 15/0 -> BuildTerritoryOutlines 35, MapViewLevelMgr 113/114 draw the
    // strategic view from these lines; the client caches the list for 30 min). Own construction: the closed border loops of
    // every alliance's cell set in world units (PosList -> WorldMapHandler.BuildMapPosInfo), no inner indices.
    public object[] TerritoryOutlines()
    {
        if(Rules.Territory is null)return [];
        return Territories().Select(t=>(object)new Dictionary<string,object?>
        {
            ["AllianceId"]=t.Alliance,["Color"]=t.Color,
            ["ActiveLines"]=OutlineLoops(t.Cells).Select(loop=>(object)new Dictionary<string,object?>
                {["PosList"]=loop.Select(p=>(object)Pos(p.X*LocalAllianceTerritoryRules.CellUnits,p.Y*LocalAllianceTerritoryRules.CellUnits)).ToArray()}).ToArray()
        }).ToArray();
    }
    // Border of a cell set as closed loops of grid corners (counter-clockwise, collinear corners removed, first point repeated).
    public static List<(int X,int Y)[]> OutlineLoops(IEnumerable<(int X,int Y)> cells)
    {
        var set=cells.ToHashSet();
        var edges=new Dictionary<(int,int),List<(int,int)>>();
        void Add((int,int) a,(int,int) b){(edges.TryGetValue(a,out var l)?l:edges[a]=new()).Add(b);}
        foreach(var (x,y) in set)
        {
            if(!set.Contains((x,y-1)))Add((x,y),(x+1,y));
            if(!set.Contains((x+1,y)))Add((x+1,y),(x+1,y+1));
            if(!set.Contains((x,y+1)))Add((x+1,y+1),(x,y+1));
            if(!set.Contains((x-1,y)))Add((x,y+1),(x,y));
        }
        var loops=new List<(int X,int Y)[]>();
        foreach(var start in edges.Keys.OrderBy(k=>k.Item2).ThenBy(k=>k.Item1).ToArray())
            while(edges.TryGetValue(start,out var outs) && outs.Count>0)
            {
                var points=new List<(int X,int Y)>{start};var at=start;
                do
                {
                    var list=edges[at];var next=list[0];list.RemoveAt(0);
                    at=next;points.Add(at);
                }
                while(at!=start && edges.TryGetValue(at,out var more) && more.Count>0);
                var simple=new List<(int X,int Y)>();
                for(var i=0;i<points.Count-1;i++)
                {
                    var prev=i==0?points[^2]:points[i-1];var cur=points[i];var nxt=points[i+1];
                    if((cur.X-prev.X)*(nxt.Y-cur.Y)!=(cur.Y-prev.Y)*(nxt.X-cur.X))simple.Add(cur);
                }
                if(simple.Count>=3){simple.Add(simple[0]);loops.Add(simple.ToArray());}
            }
        return loops;
    }

    // ---------------------------------------------------------------- placement (1125 check, 1120 build)
    private sealed record Placement(int Code,LocalAllianceBuildingConfig? Config=null,double X=0,double Y=0,int CellX=0,int CellY=0,(int Type,long Value)[]? Costs=null);
    private Placement Place(NpgsqlConnection db,NpgsqlTransaction tx,LocalAllianceMember actor,int type,int num,double x,double y,long now)
    {
        var rules=T;
        if(type is not (LocalAllianceTerritoryRules.Flag or LocalAllianceTerritoryRules.Fortress))return new(LocalAllianceTerritoryRules.CodeTypeErr);
        if(!Rules.Allowed(type==LocalAllianceTerritoryRules.Fortress?LocalAllianceTerritoryRules.PermissionBuild:LocalAllianceTerritoryRules.PermissionBuildFlag,actor.Grade,actor.Title,Masks(db,tx,actor.Alliance)))
            return new(LocalAllianceCodes.NoPermission);
        if(Scalar(db,tx,"SELECT to_regclass('public.world_objects') IS NOT NULL") is not true)return new(LocalAllianceTerritoryRules.CodeBuildErr);
        var live=Buildings(db,tx,"alliance_id=$1 AND state<>'removed'",actor.Alliance);
        // Flags are numbered by the client (GetFlagTotalNum + 1); a used or missing number takes the next free one.
        if(type==LocalAllianceTerritoryRules.Flag && (num<1 || live.Any(b=>b.Type==type && b.Num==num)))
            num=Enumerable.Range(1,int.MaxValue-1).First(n=>!live.Any(b=>b.Type==type && b.Num==n));
        var config=rules.Config(type,num);
        if(config is null)return new(LocalAllianceTerritoryRules.CodeCfgErr);
        if(type==LocalAllianceTerritoryRules.Fortress && live.Any(b=>b.Type==type))return new(LocalAllianceTerritoryRules.CodeExist);
        if(type==LocalAllianceTerritoryRules.Flag && live.Count(b=>b.Type==type)>=FlagLimit(db,tx,actor.Alliance))return new(LocalAllianceTerritoryRules.CodeNumLimit);
        // AllianceBuildHandler.CanBuild: member_num >= Player, PreBuilding1, fortress: alliance power >= Power.
        var boost=Boost(db,tx,actor.Alliance);
        if(Members(db,tx,actor.Alliance).Length+boost.Members<config.Players)return new(LocalAllianceTerritoryRules.CodeBuildErr);
        if(type==LocalAllianceTerritoryRules.Fortress &&
           Members(db,tx,actor.Alliance).Sum(m=>Player(db,tx,m.Character)?.Power??0)+boost.Power<config.Power)return new(LocalAllianceTerritoryRules.CodeBuildErr);
        if(config.PreBuilding>0)
        {
            var pre=rules.ById.GetValueOrDefault(config.PreBuilding);
            var done=live.Where(b=>b.Done).ToArray();
            if(pre is null || pre.Type==LocalAllianceTerritoryRules.Fortress && !done.Any(b=>b.Type==pre.Type) ||
               pre.Type==LocalAllianceTerritoryRules.Flag && done.Count(b=>b.Type==pre.Type)<pre.Num)return new(LocalAllianceTerritoryRules.CodePreFortress);
        }
        if(!WorldGrid.Inside(x,y))return new(LocalAllianceTerritoryRules.CodeTargetPosInvalid);
        var (cx,cy)=(LocalAllianceTerritoryRules.Cell(x),LocalAllianceTerritoryRules.Cell(y));
        var (px,py)=(LocalAllianceTerritoryRules.CellCentre(cx),LocalAllianceTerritoryRules.CellCentre(cy));
        if(!WorldGrid.Inside(px,py))return new(LocalAllianceTerritoryRules.CodeTargetPosInvalid);
        var all=Buildings(db,tx,"state<>'removed'");
        if(all.Any(b=>b.CellX==cx && b.CellY==cy))return new(LocalAllianceTerritoryRules.CodeSameGrid);
        var gap=rules.Settings.MinObjectDistance;
        var near=WorldObjectRegistry.Query(db,tx,WorldRect.Around(px,py,gap+1));
        if(near.Any(o=>WorldCastlePlacement.Distance(o.X,o.Y,px,py)<gap))return new(LocalAllianceTerritoryRules.CodeCollision);
        // local-world-terrain-npc-v1: no flag/fortress on blocked home-map terrain (131 like a collision); an actor whose
        // city is in a KvK realm (other client map) is not checked.
        if(WorldPlacement is { Terrain: not null } wp &&
           !wp.ObjectTerrainClear(px,py,type==LocalAllianceTerritoryRules.Fortress?WorldTerrainObject.Fortress:WorldTerrainObject.Flag) &&
           !(WorldRealms.Enabled && WorldRealms.KvkRealm(db,tx,actor.Character) is not null))
            return new(LocalAllianceTerritoryRules.CodeCollision);
        var cells=rules.Cells(type,cx,cy).ToHashSet();
        var territories=Territories(db,tx,rules);
        // Foreign territory (and foreign buildings still under construction) must not be touched.
        var foreign=territories.Where(t=>t.Alliance!=actor.Alliance).SelectMany(t=>t.Cells)
            .Concat(all.Where(b=>b.Alliance!=actor.Alliance && b.Building).SelectMany(b=>rules.Cells(b.Type,b.CellX,b.CellY))).ToHashSet();
        if(cells.Overlaps(foreign))return new(LocalAllianceTerritoryRules.CodeEnemyIntersect);
        if(type==LocalAllianceTerritoryRules.Flag && rules.Settings.RequireAdjacentFlags)
        {
            // GsMapAsTerritoryMustIntersect: the new square overlaps or touches (8-neighbourhood) the own completed territory.
            var own=territories.FirstOrDefault(t=>t.Alliance==actor.Alliance)?.Cells.ToHashSet()??[];
            if(!cells.Any(c=>own.Contains(c) || own.Contains((c.X+1,c.Y)) || own.Contains((c.X-1,c.Y)) || own.Contains((c.X,c.Y+1)) || own.Contains((c.X,c.Y-1)) ||
                own.Contains((c.X+1,c.Y+1)) || own.Contains((c.X-1,c.Y-1)) || own.Contains((c.X+1,c.Y-1)) || own.Contains((c.X-1,c.Y+1))))
                return new(LocalAllianceTerritoryRules.CodeMustIntersect);
        }
        var stock=Settle(db,tx,actor.Alliance,now);
        foreach(var (res,value) in config.Costs)
            if(stock.GetValueOrDefault(res)<value)return new(res==6?LocalAllianceTerritoryRules.CodeFundNotEnough:CodeAsResLacking);
        return new(LocalAllianceCodes.Ok,config,px,py,cx,cy,config.Costs);
    }

    // Explicit test seed (prebuiltFortress): a completed fortress and one completed adjacent flag near the owner's city, found with
    // the regular placement rules (Place: permission, members/power, collision, foreign territory, adjacency) on rings around the
    // city; no warehouse booking (test allocation), state 'done', territory immediate. Null when no valid spot exists.
    private string? PrebuildLocked(NpgsqlConnection db,NpgsqlTransaction tx,LocalAllianceMember owner,long now)
    {
        if(Scalar(db,tx,"SELECT to_regclass('public.world_objects') IS NOT NULL") is not true)return "no world register";
        var live=Buildings(db,tx,"alliance_id=$1 AND state<>'removed'",owner.Alliance);
        if(live.Any(b=>b.Type==LocalAllianceTerritoryRules.Fortress))return "fortress exists";
        if(WorldObjectRegistry.Get(db,tx,WorldCharIds.Castle(owner.Character)) is not { } city)return "owner city not on the map";
        Placement? Search(int type,int num,double fromX,double fromY,int first,int last)
        {
            for(var ring=first;ring<=last;ring++)
                for(var k=0;k<24;k++)
                {
                    var a=k*Math.PI/12;var x=fromX+Math.Cos(a)*ring*LocalAllianceTerritoryRules.CellUnits;var y=fromY+Math.Sin(a)*ring*LocalAllianceTerritoryRules.CellUnits;
                    if(!WorldGrid.Inside(x,y))continue;
                    var p=Place(db,tx,owner,type,num,x,y,now);
                    if(p.Code==LocalAllianceCodes.Ok)return p;
                }
            return null;
        }
        var fortress=Search(LocalAllianceTerritoryRules.Fortress,1,city.X,city.Y,6,60);
        if(fortress is null)return "no free fortress spot";
        var fid=InsertDone(db,tx,owner,fortress,now);
        var reach=T.Settings.FortressRadius+T.Settings.FlagRadius+1;
        var flag=Search(LocalAllianceTerritoryRules.Flag,1,fortress.X,fortress.Y,reach,reach+4);
        var flagId=flag is null?0:InsertDone(db,tx,owner,flag,now);
        return $"fortress {fid} at ({fortress.X},{fortress.Y})"+(flag is null?", no free flag spot":$", flag {flagId} at ({flag.X},{flag.Y})");
    }
    private long InsertDone(NpgsqlConnection db,NpgsqlTransaction tx,LocalAllianceMember owner,Placement p,long now)
    {
        var c=p.Config!;var rules=T;
        var id=WorldCharIds.Sequenced(WorldObjectKind.Npc,(long)Scalar(db,tx,"SELECT nextval('world_object_npc_seq')")!);
        Exec(db,tx,"""
            INSERT INTO local_alliance_buildings(id,alliance_id,type,num,config_id,x,y,cell_x,cell_y,state,work_total,work_done,work_ms,expire_ms,created_ms,completed_ms,builder_id,costs,rule_revision,rule_json)
            VALUES($1,$2,$3,$4,$5,$6,$7,$8,$9,'done',$10,$10,$11,$12,$11,$11,$13,'[]'::jsonb,$14,$15::jsonb)
            """,id,owner.Alliance,c.Type,c.Num,c.Id,p.X,p.Y,p.CellX,p.CellY,(double)c.Work,now,checked(now+c.TimeLimitSeconds*1000),owner.Character,rules.Settings.Revision,
            JsonSerializer.Serialize(new{revision=rules.Settings.Revision,configId=c.Id,purpose=TestSeedPurpose,prebuilt=true}));
        var b=Building(db,tx,id)!;
        WorldObjectRegistry.Create(db,tx,WorldObjectKind.Npc,null,b.X,b.Y,Radius(b.Type),BuildingPayload(db,tx,rules,b,now),id);
        Emit(db,tx,MemberIds(db,tx,owner.Alliance),"territory_building",owner.Alliance,id,now);
        return id;
    }

    public LocalTerritoryResult CheckBuild(long account,long character,int type,int num,double x,double y)
        =>Mutate(account,character,(db,tx,now)=>
        {
            var (actor,code)=Officer(db,tx,character,0,0);
            if(actor is null)return new LocalTerritoryResult(code);
            var p=Place(db,tx,actor,type,num,x,y,now);
            return new(p.Code,0,p.Code==LocalAllianceCodes.Ok?(p.X,p.Y):null); // rolled back: a check never changes the warehouse settlement
        },commit:false);

    public LocalTerritoryResult Build(long account,long character,int type,int num,double x,double y)
    {
        var result=Mutate(account,character,(db,tx,now)=>
        {
            var (actor,code)=Officer(db,tx,character,0,0);
            if(actor is null)return new LocalTerritoryResult(code);
            var p=Place(db,tx,actor,type,num,x,y,now);
            if(p.Code!=LocalAllianceCodes.Ok)return new(p.Code);
            var c=p.Config!;var rules=T;
            AddResources(db,tx,actor.Alliance,p.Costs!.Select(v=>(v.Type,-v.Value)).ToArray(),now);
            var id=WorldCharIds.Sequenced(WorldObjectKind.Npc,(long)Scalar(db,tx,"SELECT nextval('world_object_npc_seq')")!);
            var ruleJson=JsonSerializer.Serialize(new{revision=rules.Settings.Revision,configId=c.Id,work=c.Work,timeLimit=c.TimeLimitSeconds,speedFactor=rules.Settings.BuildSpeedFactor,
                radius=rules.RadiusCells(c.Type),curve=c.SpeedCurve.Select(s=>new[]{s.X,s.Y})});
            Exec(db,tx,"""
                INSERT INTO local_alliance_buildings(id,alliance_id,type,num,config_id,x,y,cell_x,cell_y,state,work_total,work_ms,expire_ms,created_ms,builder_id,costs,rule_revision,rule_json)
                VALUES($1,$2,$3,$4,$5,$6,$7,$8,$9,'building',$10,$11,$12,$11,$13,$14::jsonb,$15,$16::jsonb)
                """,id,actor.Alliance,c.Type,c.Num,c.Id,p.X,p.Y,p.CellX,p.CellY,(double)c.Work,now,checked(now+c.TimeLimitSeconds*1000),character,
                JsonSerializer.Serialize(p.Costs!.Select(v=>new[]{v.Type,v.Value})),rules.Settings.Revision,ruleJson);
            var b=Building(db,tx,id)!;
            WorldObjectRegistry.Create(db,tx,WorldObjectKind.Npc,null,b.X,b.Y,Radius(b.Type),BuildingPayload(db,tx,rules,b,now),id);
            // AsResEventBuildAllianceFortress 1 / AsResEventBuildAllianceFlag 3 in the warehouse history.
            Exec(db,tx,"INSERT INTO local_alliance_res_history(alliance_id,character_id,event_type,sub_type,costs,created_ms) VALUES($1,$2,$3,$4,$5::jsonb,$6)",
                actor.Alliance,character,c.Type==LocalAllianceTerritoryRules.Fortress?1:3,c.Num,JsonSerializer.Serialize(p.Costs!.Select(v=>new[]{v.Type,v.Value})),now);
            var members=MemberIds(db,tx,actor.Alliance);
            Emit(db,tx,members,"as_res",actor.Alliance,character,now);
            Emit(db,tx,members,"territory_building",actor.Alliance,id,now);
            Audit(db,tx,character,"local_alliance_building_place",new{allianceId=actor.Alliance,id,type=c.Type,num=c.Num,x=b.X,y=b.Y,
                costs=p.Costs!.Select(v=>new[]{v.Type,v.Value}),revision=rules.Settings.Revision},now);
            return new LocalTerritoryResult(LocalAllianceCodes.Ok,id,(b.X,b.Y));
        });
        return result;
    }
    private static float Radius(int type)=>type==LocalAllianceTerritoryRules.Fortress?12f:6f;

    // ---------------------------------------------------------------- removal (1132) and cancel (1488)
    public LocalTerritoryResult Remove(long account,long character,long id)
    {
        var changed=false;
        var result=Mutate(account,character,(db,tx,now)=>
        {
            var (actor,code)=Officer(db,tx,character,0,LocalAllianceTerritoryRules.PermissionRemove);
            if(actor is null)return new LocalTerritoryResult(code);
            var b=Building(db,tx,id,true);
            if(b is null || b.State=="removed" || b.Alliance!=actor.Alliance)return new(LocalAllianceTerritoryRules.CodeNoFound);
            if(b.RemoveMs is not null)return new(LocalAllianceTerritoryRules.CodeRemoveInCd);
            if(b.Done && b.Type==LocalAllianceTerritoryRules.Flag && T.FlagRemoveSeconds>0)
            {
                // Completed flags are demolished after As_Flag_Remove_CD (RemoveTs; 1488 cancels).
                Exec(db,tx,"UPDATE local_alliance_buildings SET remove_ms=$2 WHERE id=$1",id,checked(now+T.FlagRemoveSeconds*1000));
                RefreshObject(db,tx,T,id,now);
                Emit(db,tx,MemberIds(db,tx,actor.Alliance),"territory_building",actor.Alliance,id,now);
                Audit(db,tx,character,"local_alliance_building_remove_start",new{allianceId=actor.Alliance,id,type=b.Type,num=b.Num},now);
                return new(LocalAllianceCodes.Ok,id);
            }
            // Own rule: the fortress goes last (flags need it as prerequisite).
            if(b.Type==LocalAllianceTerritoryRules.Fortress && Buildings(db,tx,"alliance_id=$1 AND state<>'removed' AND id<>$2",actor.Alliance,id).Length>0)
                return new(LocalAllianceTerritoryRules.CodeBuildErr);
            changed=b.Done;
            RemoveLocked(db,tx,b,"demolished",now);
            Audit(db,tx,character,"local_alliance_building_remove",new{allianceId=actor.Alliance,id,type=b.Type,num=b.Num,state=b.State},now);
            return new(LocalAllianceCodes.Ok,id);
        });
        if(changed)TerritoryChanged?.Invoke();
        return result;
    }
    public LocalTerritoryResult CancelRemove(long account,long character,long id)
        =>Mutate(account,character,(db,tx,now)=>
        {
            var (actor,code)=Officer(db,tx,character,0,LocalAllianceTerritoryRules.PermissionRemove);
            if(actor is null)return new LocalTerritoryResult(code);
            var b=Building(db,tx,id,true);
            if(b is null || b.State=="removed" || b.Alliance!=actor.Alliance)return new(LocalAllianceTerritoryRules.CodeNoFound);
            if(b.RemoveMs is null)return new(LocalAllianceTerritoryRules.CodeCancelRemoveInCd);
            Exec(db,tx,"UPDATE local_alliance_buildings SET remove_ms=NULL WHERE id=$1",id);
            RefreshObject(db,tx,T,id,now);
            Emit(db,tx,MemberIds(db,tx,actor.Alliance),"territory_building",actor.Alliance,id,now);
            return new(LocalAllianceCodes.Ok,id);
        });
    // Removes the building, its map object and notifies the members (marches inside are sent home by LocalMarchService).
    private static void RemoveLocked(NpgsqlConnection db,NpgsqlTransaction tx,LocalAllianceBuilding b,string reason,long now)
    {
        Exec(db,tx,"UPDATE local_alliance_buildings SET state='removed',removed_ms=$2,removed_reason=$3,speed_per_ms=0,due_ms=0 WHERE id=$1",b.Id,now,reason);
        if(WorldObjectRegistry.Get(db,tx,b.Id) is not null)WorldObjectRegistry.Remove(db,tx,b.Id);
        Emit(db,tx,MemberIds(db,tx,b.Alliance),"territory_removed",b.Alliance,b.Id,now);
    }
    // Delayed flag removals (Deliver loop, like CompleteDueTechniques). Returns the number of removals.
    public int CompleteDueRemovals()
    {
        if(Rules.Territory is null)return 0;
        using(var probe=_data.OpenConnection())
            if(Buildings(probe,null,"state<>'removed' AND remove_ms IS NOT NULL AND remove_ms<=$1 LIMIT 1",Now).Length==0)return 0;
        var n=Locked((db,tx,now)=>
        {
            var due=Buildings(db,tx,"state<>'removed' AND remove_ms IS NOT NULL AND remove_ms<=$1 FOR UPDATE",now);
            foreach(var b in due)
            {
                RemoveLocked(db,tx,b,"demolished",now);
                Audit(db,tx,b.Builder,"local_alliance_building_removed",new{allianceId=b.Alliance,id=b.Id,type=b.Type,num=b.Num},now);
            }
            return due.Length;
        });
        if(n>0)TerritoryChanged?.Invoke();
        return n;
    }
    // Alliance dissolution: every building goes (own rule).
    private static void RemoveAllianceBuildings(NpgsqlConnection db,NpgsqlTransaction tx,long alliance,long now)
    {
        foreach(var b in Buildings(db,tx,"alliance_id=$1 AND state<>'removed' FOR UPDATE",alliance))RemoveLocked(db,tx,b,"alliance-disbanded",now);
    }

    // ---------------------------------------------------------------- construction (called inside march transactions)
    // Settles the work done up to 'at' and sets the new troop count/speed; returns the updated row.
    public LocalAllianceBuilding SetTroops(NpgsqlConnection db,NpgsqlTransaction tx,long id,long troops,long at,long now)
    {
        var rules=T;
        var b=Building(db,tx,id,true)??throw new InvalidDataException("Alliance building absent");
        if(!b.Building)return b;
        var config=rules.ById[b.ConfigId];
        var from=Math.Max(b.WorkMs,Math.Min(at,b.ExpireMs));
        var done=Math.Min(b.WorkTotal,b.WorkDone+b.SpeedPerMs*Math.Max(0,from-b.WorkMs));
        var speed=config.WorkPerSecond(troops)*rules.Settings.BuildSpeedFactor/1000d;
        var due=speed>0?checked(from+(long)Math.Ceiling((b.WorkTotal-done)/speed)):0L;
        Exec(db,tx,"UPDATE local_alliance_buildings SET work_done=$2,work_ms=$3,speed_per_ms=$4,troops=$5,due_ms=$6 WHERE id=$1",id,done,from,speed,troops,due);
        RefreshObject(db,tx,rules,id,now);
        return Building(db,tx,id)!;
    }
    // Completion at the scheduled time (background worker): territory, members, map object.
    public void CompleteLocked(NpgsqlConnection db,NpgsqlTransaction tx,LocalAllianceBuilding b,long at,long now)
    {
        Scalar(db,tx,"SELECT pg_advisory_xact_lock($1)",MutationLock);
        Exec(db,tx,"UPDATE local_alliance_buildings SET state='done',work_done=work_total,work_ms=$2,speed_per_ms=0,troops=0,due_ms=0,completed_ms=$2 WHERE id=$1 AND state='building'",b.Id,at);
        RefreshObject(db,tx,T,b.Id,now);
        var members=MemberIds(db,tx,b.Alliance);
        Emit(db,tx,members,"territory_building",b.Alliance,b.Id,now);
        Emit(db,tx,members,"profile",b.Alliance,b.Builder,now); // TerritoryCnt of the alliance profile
        Audit(db,tx,b.Builder,"local_alliance_building_complete",new{allianceId=b.Alliance,id=b.Id,type=b.Type,num=b.Num,at},now);
    }
    // Expired construction (TimeLimit) disappears without refund (own interpretation of TimeLimit).
    public void ExpireLocked(NpgsqlConnection db,NpgsqlTransaction tx,LocalAllianceBuilding b,long now)
    {
        Scalar(db,tx,"SELECT pg_advisory_xact_lock($1)",MutationLock);
        RemoveLocked(db,tx,b,"expired",now);
        Audit(db,tx,b.Builder,"local_alliance_building_expired",new{allianceId=b.Alliance,id=b.Id,type=b.Type,num=b.Num},now);
    }
    public void RefreshObject(NpgsqlConnection db,NpgsqlTransaction tx,long id,long now)=>RefreshObject(db,tx,T,id,now);
    private static void RefreshObject(NpgsqlConnection db,NpgsqlTransaction tx,LocalAllianceTerritoryRules rules,long id,long now)
    {
        var b=Building(db,tx,id);
        if(b is null || b.State=="removed" || WorldObjectRegistry.Get(db,tx,id) is not { } o)return;
        var payload=WorldObjectRegistry.CanonicalPayload(BuildingPayload(db,tx,rules,b,now));
        if(o.PayloadJson!=payload)WorldObjectRegistry.UpdatePayload(db,tx,id,payload);
    }

    // ---------------------------------------------------------------- shapes
    private static Dictionary<string,object?> Pos(double x,double y)=>new(){["X"]=(float)x,["Y"]=(float)y};
    private static Dictionary<string,object?> Durability(LocalAllianceTerritoryRules rules,LocalAllianceBuilding b,long now)
    {
        var max=(double)rules.ById[b.ConfigId].Durable;
        return new(){["State"]=1,["Max"]=max,["Num"]=max,["Speed"]=0d,["NextUpdateTime"]=now,["Interval"]=1000L,["RepairCDEndTime"]=0L,["StateEndTime"]=0L,["OutfireCDEndTime"]=0L};
    }
    // MapAllianceBuildingProg: Remain at StartTime, Speed per millisecond (AllianceBuildHandler 81/86, popup 14: remain/speed*0.001 s).
    private static Dictionary<string,object?> Prog(LocalAllianceBuilding b)=>new()
    {
        ["Max"]=b.WorkTotal,["Remain"]=Math.Max(0,b.WorkTotal-b.WorkDone),["Speed"]=b.SpeedPerMs,["StartTime"]=b.WorkMs,["ExpireTime"]=b.ExpireMs,["DispatchLimit"]=0L
    };
    // AllianceBuildingListAck.BuildingList / TerritoryFlagListAck.List / ListUpdateNtf (AllianceBuildHandler 83).
    public Dictionary<string,object?> BuildingInfo(LocalAllianceBuilding b,long now)
    {
        var info=new Dictionary<string,object?>
        {
            ["Type"]=b.Type,["CharId"]=b.Id,["Pos"]=Pos(b.X,b.Y),["Level"]=1,["Durability"]=Durability(T,b,now),["Active"]=b.Done,["IsFighting"]=false,
            ["No"]=b.Num,["State"]=0,["Remain"]=b.Building?b.RemainAt(now):0d
        };
        if(b.Building)info["Prog"]=Prog(b);
        if(b.RemoveMs is long remove)info["RemoveTs"]=remove;
        return info;
    }
    // MapAllianceBuilding (WorldMapNtf.Buildings, AllianceBuildingUpdateNtf, CharAck.AllianceBuilding).
    private static string BuildingPayload(NpgsqlConnection db,NpgsqlTransaction? tx,LocalAllianceTerritoryRules rules,LocalAllianceBuilding b,long now)
        =>JsonSerializer.Serialize(new Dictionary<string,object?>{["wire"]="Buildings",["fields"]=MapBuilding(db,tx,rules,b,now)});
    public static Dictionary<string,object?> MapBuilding(NpgsqlConnection db,NpgsqlTransaction? tx,LocalAllianceTerritoryRules rules,LocalAllianceBuilding b,long now)
    {
        var a=Alliance(db,tx,b.Alliance);
        var troops=BuildingTroops?.Invoke(db,tx,b.Id)??new LocalBuildingTroops([],[],[],EmptyCaptain(),0);
        var map=new Dictionary<string,object?>
        {
            ["Char"]=new Dictionary<string,object?>{["Id"]=b.Id,["Type"]=7,["Pos"]=Pos(b.X,b.Y),["Radius"]=Radius(b.Type),["Dir"]=Pos(0,1),["AllianceId"]=b.Alliance,
                ["Alliance"]=a is null?null:new Dictionary<string,object?>{["Id"]=a.Id,["Name"]=a.Name,["Abbr"]=a.Abbr,["Logo"]=a.Logo}},
            ["Durability"]=Durability(rules,b,now),["Type"]=b.Type,["TroopCnt"]=troops.Count,
            ["Territory"]=new Dictionary<string,object?>{["OccupyTime"]=b.CompletedMs??0L,["Radius"]=rules.RadiusCells(b.Type),["IsRoot"]=b.Type==LocalAllianceTerritoryRules.Fortress,["Type"]=0},
            ["Troops"]=troops.MapTroops,["Captain"]=troops.Captain,["No"]=b.Num,["IsFighting"]=false,["State"]=0,["Remain"]=b.Building?Math.Max(0,b.WorkTotal-b.WorkDone):0d,
            // WorldMapHandler p122 _BuildMapAllianceBuilding reads HP.MaxHP/HP.HP (as _BuildPass/_BuildFortress); own value: durability.
            ["HP"]=new Dictionary<string,object?>{["HP"]=rules.ById[b.ConfigId].Durable,["MaxHP"]=rules.ById[b.ConfigId].Durable},
            ["Buffs"]=Array.Empty<object>(),["ReserveTroops"]=Array.Empty<object>(),["IsTurret"]=false,["IsTurretAttacking"]=false,["IsOutpost"]=false
        };
        if(b.Building)map["Prog"]=Prog(b);
        if(b.RemoveMs is long remove)map["RemoveTs"]=remove;
        if(a is null)((Dictionary<string,object?>)map["Char"]!).Remove("Alliance");
        return map;
    }
    // WorldMapHandler _BuildMapCaptain (p87) -> _BuildSkillSystem (p84) indexes Captain.SkillSystem without a nil check
    // (client force exit WorldMapHandler.lua:2362 in the territory test of territoryint-002, same as the KvK passes of
    // endgame-016d): every captain carries Heros, Rage and an empty SkillSystem (Casting, Buffs).
    public static Dictionary<string,object?> EmptySkillSystem()=>new(){["Casting"]=Array.Empty<object>(),["Buffs"]=Array.Empty<object>()};
    public static Dictionary<string,object?> EmptyCaptain()=>new(){["PlayerId"]=0L,["PlayerName"]="",["TroopId"]=0L,["Heros"]=Array.Empty<object>(),
        ["Rage"]=new Dictionary<string,object?>{["Cur"]=0L,["Max"]=1000L},["SkillSystem"]=EmptySkillSystem()};
    // Rewrites every map object of a live building (payloads written before a shape fix are replaced at start).
    public int RefreshAllObjects()
    {
        if(Rules.Territory is null)return 0;
        return Locked((db,tx,now)=>
        {
            var live=Buildings(db,tx,"state<>'removed' ORDER BY id");
            foreach(var b in live)RefreshObject(db,tx,T,b.Id,now);
            return live.Length;
        });
    }
    public Dictionary<string,object?>? MapBuilding(long id)
    {
        using var db=_data.OpenConnection();
        return Building(db,null,id) is {State:not "removed"} b?MapBuilding(db,null,T,b,Now):null;
    }
    public LocalBuildingTroops Troops(long id){using var db=_data.OpenConnection();return BuildingTroops?.Invoke(db,null,id)??new([],[],[],EmptyCaptain(),0);}

    // ---------------------------------------------------------------- unit filter (4560 MapReinforceRemUnitReq)
    public int[]? RemUnits(long charId)
    {
        using var db=_data.OpenConnection();
        if(Scalar(db,null,"SELECT to_regclass('public.local_alliance_rem_units') IS NOT NULL") is not true)return null;
        return Scalar(db,null,"SELECT unit_types::text FROM local_alliance_rem_units WHERE char_id=$1",charId) is string json?JsonSerializer.Deserialize<int[]>(json):null;
    }
    // Own castle or a building of the own alliance; the list is stored and echoed (no effect on marches yet).
    public int SetRemUnits(long account,long character,long charId,int[] types)
        =>Mutate(account,character,(db,tx,now)=>
        {
            var own=charId==WorldCharIds.Castle(character) || Building(db,tx,charId) is {State:not "removed"} b && b.Alliance==AllianceOf(db,tx,character);
            if(!own || types.Any(t=>t is <1 or >4) || types.Length>4)return LocalAllianceCodes.ApiForbid;
            Exec(db,tx,"""
                INSERT INTO local_alliance_rem_units(char_id,unit_types,character_id,updated_ms) VALUES($1,$2::jsonb,$3,$4)
                ON CONFLICT(char_id) DO UPDATE SET unit_types=$2::jsonb,character_id=$3,updated_ms=$4
                """,charId,JsonSerializer.Serialize(types.Distinct().Order().ToArray()),character,now);
            return LocalAllianceCodes.Ok;
        });

    // ---------------------------------------------------------------- explicit test seed (ROK_ALLIANCE_TERRITORY_SEED)
    public sealed record TerritorySeed(string Key,long Owner,long[] Members,string Name,string Abbr,long Fund,int ExtraMembers,long ExtraPower,int[] FullTechniques,bool PrebuiltFortress=false);
    // Idempotent per seed key: creates (or reuses) the owner's alliance, adds the members, books the fund and the
    // virtual test members/power (local_alliance_test_seed, purpose explicit-territory-test-fixture, earnedReward=false)
    // and fills the donation points of the listed techniques up to one donation below full.
    public string ApplySeed(TerritorySeed seed)
    {
        if(Rules.Territory is null || Rules.Ext is not {Settings.Warehouse:true} ext)throw new InvalidOperationException("Seed needs territory and warehouse");
        if(seed.ExtraMembers is <0 or >100 || seed.ExtraPower<0 || seed.Fund<0 || seed.Members.Contains(seed.Owner))throw new InvalidDataException("Seed values out of range");
        return Locked((db,tx,now)=>
        {
            if(Scalar(db,tx,"SELECT alliance_id FROM local_alliance_test_seed WHERE seed_key=$1",seed.Key) is long existing)return "seed already applied (alliance "+existing+")";
            foreach(var c in seed.Members.Append(seed.Owner).Distinct().Order())
                if(Scalar(db,tx,"SELECT id FROM characters WHERE id=$1 FOR UPDATE",c) is not long)throw new InvalidDataException("Seed character absent: "+c);
            var owner=Member(db,tx,seed.Owner);
            long alliance;
            if(owner is null)
            {
                alliance=(long)Scalar(db,tx,"INSERT INTO local_alliances(kingdom_id,name,abbr,logo,lang,description,open,color,power_limit,owner_id,created_ms,rule_revision) VALUES($1,$2,$3,'3_25_7',1,'territory test',false,2,0,$4,$5,$6) RETURNING id",
                    Kingdom(db,tx,seed.Owner),seed.Name,seed.Abbr,seed.Owner,now,Rules.Settings.Revision)!;
                Exec(db,tx,"INSERT INTO local_alliance_members(character_id,alliance_id,grade,title,joined_ms) VALUES($1,$2,6,0,$3)",seed.Owner,alliance,now);
            }
            else alliance=owner.Alliance;
            foreach(var m in seed.Members)
            {
                var member=Member(db,tx,m);
                if(member is null)Exec(db,tx,"INSERT INTO local_alliance_members(character_id,alliance_id,grade,title,joined_ms) VALUES($1,$2,1,0,$3)",m,alliance,now);
                else if(member.Alliance!=alliance)throw new InvalidDataException("Seed member is in another alliance: "+m);
            }
            Settle(db,tx,alliance,now);
            Exec(db,tx,"UPDATE local_alliance_resources SET amount=greatest(amount,$2) WHERE alliance_id=$1 AND type=6",alliance,seed.Fund);
            foreach(var type in seed.FullTechniques)
            {
                var node=Node(db,tx,alliance,type);var row=ext.Row(type,node.Level+1)??throw new InvalidDataException("Seed technique without next level: "+type);
                if(node.End>0)continue;
                UpsertNode(db,tx,alliance,node with{Points=Math.Max(node.Points,row.TechniquePoint-row.GetTp)});
            }
            Exec(db,tx,"INSERT INTO local_alliance_test_seed(alliance_id,seed_key,extra_members,extra_power,purpose,detail,created_ms) VALUES($1,$2,$3,$4,$5,$6::jsonb,$7)",
                alliance,seed.Key,seed.ExtraMembers,seed.ExtraPower,TestSeedPurpose,JsonSerializer.Serialize(seed),now);
            // prebuiltFortress: after the boost row (the placement rules count the virtual members/power). At host start the world
            // register (cities) may not exist yet: then the prebuild stays pending until EnableTerritory (CompletePendingPrebuilds).
            var prebuilt=seed.PrebuiltFortress?PrebuildLocked(db,tx,Member(db,tx,seed.Owner)!,now):null;
            if(prebuilt is "no world register" or "owner city not on the map")prebuilt="pending";
            if(prebuilt is not null)Exec(db,tx,"UPDATE local_alliance_test_seed SET prebuilt_state=$2 WHERE alliance_id=$1",alliance,prebuilt);
            Audit(db,tx,seed.Owner,"local_alliance_territory_test_seed",new{allianceId=alliance,seed.Key,seed.Fund,seed.ExtraMembers,seed.ExtraPower,seed.FullTechniques,
                seed.PrebuiltFortress,prebuilt,purpose=TestSeedPurpose,earnedReward=false},now);
            return "seed applied (alliance "+alliance+")"+(prebuilt is null?"":"; prebuilt: "+prebuilt);
        });
    }
    // Pending prebuilds of the test seed once the world register with the cities exists (LocalMarchService.EnableTerritory).
    public string[] CompletePendingPrebuilds()
    {
        if(Rules.Territory is null)return [];
        return Locked((db,tx,now)=>
        {
            var pending=new List<(long Alliance,long Owner)>();
            using(var c=Cmd(db,tx,"SELECT s.alliance_id,a.owner_id FROM local_alliance_test_seed s JOIN local_alliances a ON a.id=s.alliance_id AND a.disbanded_ms IS NULL WHERE s.prebuilt_state='pending' ORDER BY s.alliance_id"))
            using(var r=c.ExecuteReader())while(r.Read())pending.Add((r.GetInt64(0),r.GetInt64(1)));
            var results=new List<string>();
            foreach(var (alliance,owner) in pending)
            {
                var member=Member(db,tx,owner);
                var result=member is null?"owner left":PrebuildLocked(db,tx,member,now)??"nothing";
                Exec(db,tx,"UPDATE local_alliance_test_seed SET prebuilt_state=$2 WHERE alliance_id=$1",alliance,result);
                Audit(db,tx,owner,"local_alliance_territory_test_prebuild",new{allianceId=alliance,result,purpose=TestSeedPurpose,earnedReward=false},now);
                results.Add("alliance "+alliance+": "+result);
            }
            return results.ToArray();
        });
    }
    public static TerritorySeed ParseSeed(string json)
    {
        using var doc=JsonDocument.Parse(json);var r=doc.RootElement;
        return new(r.GetProperty("key").GetString()??throw new InvalidDataException("seed key"),r.GetProperty("owner").GetInt64(),
            r.TryGetProperty("members",out var m)?m.EnumerateArray().Select(x=>x.GetInt64()).ToArray():[],
            r.TryGetProperty("name",out var n)?n.GetString()!:"Territory Test",r.TryGetProperty("abbr",out var a)?a.GetString()!:"TT",
            r.TryGetProperty("fund",out var f)?f.GetInt64():0,r.TryGetProperty("extraMembers",out var e)?e.GetInt32():0,
            r.TryGetProperty("extraPower",out var p)?p.GetInt64():0,r.TryGetProperty("fullTechniques",out var t)?t.EnumerateArray().Select(x=>x.GetInt32()).ToArray():[],
            r.TryGetProperty("prebuiltFortress",out var pf) && pf.GetBoolean());
    }
}
