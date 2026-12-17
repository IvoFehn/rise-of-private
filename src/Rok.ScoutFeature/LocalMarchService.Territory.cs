using Npgsql;
using Rok.Persistence;

// Own rule local-alliance-territory-v1 (docs/local-rules/alliance-territory.md) on the march engine:
// marches with purpose 'build' to an alliance fortress/flag under construction work inside it (state
// 'building', like a garrison), the building's work speed follows the troops inside; at the scheduled
// completion the territory appears and the builders return. Needs local-pvp-v1 (alliance identity).
// Also (own rule, alliance quit/kick): members that left the alliance leave its preparing rallies.
public sealed partial class LocalMarchService
{
    public LocalAllianceStore? Territory {get;private set;}
    public const string TerritorySchemaSql="""
        DO $$
        BEGIN
          IF NOT EXISTS(SELECT 1 FROM pg_constraint WHERE conrelid='local_marches'::regclass AND conname='local_marches_state_check' AND pg_get_constraintdef(oid) LIKE '%building%') THEN
            ALTER TABLE local_marches DROP CONSTRAINT IF EXISTS local_marches_state_check;
            ALTER TABLE local_marches ADD CONSTRAINT local_marches_state_check CHECK(state IN ('moving','gathering','returning','stationed','fighting','reinforcing','rallying','building','done'));
          END IF;
          IF NOT EXISTS(SELECT 1 FROM pg_constraint WHERE conrelid='local_marches'::regclass AND conname='local_marches_purpose_check' AND pg_get_constraintdef(oid) LIKE '%''build''%') THEN
            ALTER TABLE local_marches DROP CONSTRAINT IF EXISTS local_marches_purpose_check;
            ALTER TABLE local_marches ADD CONSTRAINT local_marches_purpose_check CHECK(purpose IN ('gather','station','home','attack','pvp','reinforce','rally','rallyjoin','build'));
          END IF;
        END $$;
        CREATE INDEX IF NOT EXISTS local_marches_build_target ON local_marches(target_id) WHERE state='building' OR (state='moving' AND purpose='build');
        """;

    // Switches the territory on: schema, the alliance store hooks and the world map territory layer.
    public void EnableTerritory(LocalAllianceStore alliances)
    {
        if(Pvp is null)throw new InvalidOperationException("local-alliance-territory-v1 requires local-pvp-v1");
        if(alliances.Rules.Territory is null)throw new InvalidOperationException("Alliance territory rules absent");
        Run(db=>
        {
            using var tx=db.BeginTransaction();
            Exec(db,tx,"SELECT pg_advisory_xact_lock($1)",PvpSchemaLock);
            Exec(db,tx,TerritorySchemaSql);tx.Commit();return 0;
        });
        Territory=alliances;
        LocalAllianceStore.BuildingTroops=BuildingTroopsOf;
        LocalAllianceStore.TerritoryCurrent=alliances;
        alliances.WorldPlacement=World.Config.Placement; // local-world-terrain-npc-v1: flags/fortresses off blocked terrain
        LocalAllianceStore.TerritoryChanged=()=>PushTerritory();
        World.TerritoryProvider=alliances.TerritoryFrames;
        alliances.RefreshAllObjects(); // older payloads (without Captain.SkillSystem/HP) are rewritten
        foreach(var prebuilt in alliances.CompletePendingPrebuilds())_logger?.LogInformation("Alliance territory test prebuild: {Result}",prebuilt); // test seed
    }

    // ---------------------------------------------------------------- targets
    private Target? ResolveBuildTarget(NpgsqlConnection db,NpgsqlTransaction tx,long character,long targetId)
    {
        if(Territory is null || !LocalAllianceStore.IsBuildingId(targetId))return null;
        var b=LocalAllianceStore.Building(db,tx,targetId);
        if(b is null)return null; // a barbarian or fort (combat/pvp rules)
        if(b.State=="removed" || AllianceIdOf(db,tx,character)!=b.Alliance)return new(CannotMoveToTarget);
        // Own rule: completed buildings take no garrison in local-alliance-territory-v1.
        if(!b.Building)return new(LocalAllianceTerritoryRules.CodeNoBuildingForReinforce);
        if(Scalar(db,tx,"SELECT EXISTS(SELECT 1 FROM local_marches WHERE character_id=$1 AND target_id=$2 AND (state='building' OR (state='moving' AND purpose='build')))",character,targetId) is true)
            return new(LocalAllianceTerritoryRules.CodeMarchPlayerLimit); // own rule: one march per player and building
        return new(Ok,"build",b.Id,b.X,b.Y);
    }
    // ArmyCntLimit (troops) and MarchCntLimit (marches) of mapbuilding_MapBuilding, counting marches on their way.
    private void CheckBuildLoad(NpgsqlConnection db,NpgsqlTransaction tx,long building,long units)
    {
        var b=LocalAllianceStore.Building(db,tx,building)??throw new LocalMarchDeniedException(CannotMoveToTarget);
        var config=Territory!.Rules.Territory!.ById[b.ConfigId];
        var marches=Marches(db,tx,"m.target_id=$1 AND (m.state='building' OR (m.state='moving' AND m.purpose='build'))",building);
        if(marches.Count>=config.MarchLimit)throw new LocalMarchDeniedException(MarchCntLimit);
        if(marches.Sum(m=>m.Units.Sum(u=>u.Count))+units>config.ArmyLimit)throw new LocalMarchDeniedException(TargetReinforceTroopLimit);
    }
    private static long BuildTroops(NpgsqlConnection db,NpgsqlTransaction tx,long building,long exclude=0)
        =>(long)Scalar(db,tx,"""
            SELECT coalesce(sum(u.unit_count),0)::bigint FROM local_marches m JOIN local_march_units u ON u.march_id=m.id
            WHERE m.target_id=$1 AND m.state='building' AND m.id<>$2
            """,building,exclude)!;

    // ---------------------------------------------------------------- arrival / leaving
    private LocalMarch ArriveBuild(NpgsqlConnection db,NpgsqlTransaction tx,LocalMarch m,long at,long now)
    {
        var b=Territory is null?null:LocalAllianceStore.Building(db,tx,m.TargetId,true);
        var config=b is null?null:Territory!.Rules.Territory!.ById[b.ConfigId];
        var load=b is null?0:BuildTroops(db,tx,b.Id);
        if(b is null || !b.Building || at>=b.ExpireMs || AllianceIdOf(db,tx,m.Character)!=b.Alliance || load+m.Units.Sum(u=>u.Count)>config!.ArmyLimit)
            return AdvanceOne(db,tx,GoHome(db,tx,m with{Purpose="station"},m.ToX,m.ToY,at,"build-refused"),now);
        var inside=m with{State="building",FromX=b.X,FromY=b.Y,ToX=b.X,ToY=b.Y,LegStartMs=at,LegEndMs=at};
        Save(db,tx,inside,now);
        if(WorldObjectRegistry.Get(db,tx,m.Id) is not null)WorldObjectRegistry.Remove(db,tx,m.Id);
        Event(db,tx,inside,"build",now);
        Territory!.SetTroops(db,tx,b.Id,BuildTroops(db,tx,b.Id),at,now);
        Audit(db,tx,m.Character,"local_alliance_build_arrive",$"march:{m.Id},building:{b.Id},units:{m.Units.Sum(u=>u.Count)}",now);
        return inside;
    }
    // A march leaves a building (recall, redirect, completion, expiry): the work so far is settled first.
    private void LeaveBuild(NpgsqlConnection db,NpgsqlTransaction tx,LocalMarch m,long now)
    {
        if(Territory is null || LocalAllianceStore.Building(db,tx,m.TargetId,true) is not {Building:true} b)return;
        Territory.SetTroops(db,tx,b.Id,BuildTroops(db,tx,b.Id,m.Id),now,now);
    }

    // ---------------------------------------------------------------- completion, expiry, orphans
    public int AdvanceAllianceBuilds()
    {
        if(Territory is null)return 0;
        var now=NowMs;var changed=0;var territory=false;
        var due=Read(db=>LocalAllianceStore.Buildings(db,null,"state='building' AND ((due_ms>0 AND due_ms<=$1) OR expire_ms<=$1) ORDER BY id LIMIT 50",now).Select(b=>b.Id).ToArray());
        foreach(var id in due)
            changed+=Run(db=>
            {
                using var tx=db.BeginTransaction();
                PvpGate(db,tx);
                LocalAllianceStore.LockAlliance(db,tx); // alliance lock before the building row (same order as the alliance store)
                var b=LocalAllianceStore.Building(db,tx,id,true);var at=NowMs;
                if(b is not {Building:true}){tx.Rollback();return 0;}
                var completes=b.DueMs>0 && b.DueMs<=at && b.DueMs<=b.ExpireMs;
                if(!completes && b.ExpireMs>at){tx.Rollback();return 0;}
                var when=completes?b.DueMs:b.ExpireMs;
                foreach(var m in Marches(db,tx,"m.target_id=$1 AND (m.state='building' OR (m.state='moving' AND m.purpose='build')) ORDER BY m.id FOR UPDATE OF m",id))
                {
                    var p=m.State=="moving"?Clamp(m.PositionAt(at)):(m.ToX,m.ToY);
                    GoHome(db,tx,m with{Purpose="station"},p.Item1,p.Item2,m.State=="moving"?at:Math.Max(when,m.LegStartMs),completes?"build-done":"build-expired");
                }
                if(completes){Territory.CompleteLocked(db,tx,b,when,at);territory=true;}
                else Territory.ExpireLocked(db,tx,b,at);
                tx.Commit();return 1;
            });
        // Orphans: builders of removed/finished buildings or of another alliance (quit, kick, disband) go home.
        var orphans=Read(db=>
        {
            if(Scalar(db,null,"SELECT to_regclass('public.local_alliance_buildings') IS NOT NULL") is not true)return Array.Empty<long>();
            using var c=Cmd(db,null,"""
                SELECT m.id FROM local_marches m LEFT JOIN local_alliance_buildings b ON b.id=m.target_id
                LEFT JOIN local_alliance_members am ON am.character_id=m.character_id
                WHERE (m.state='building' OR (m.state='moving' AND m.purpose='build'))
                  AND (b.id IS NULL OR b.state<>'building' OR am.alliance_id IS DISTINCT FROM b.alliance_id) ORDER BY m.id LIMIT 100
                """);
            using var r=c.ExecuteReader();var list=new List<long>();while(r.Read())list.Add(r.GetInt64(0));return list.ToArray();
        });
        foreach(var id in orphans)
            changed+=Run(db=>
            {
                using var tx=db.BeginTransaction();
                PvpGate(db,tx);
                var m=Marches(db,tx,"m.id=$1 FOR UPDATE OF m",id).SingleOrDefault();
                if(m is null || !(m.State=="building" || m is {State:"moving",Purpose:"build"})){tx.Rollback();return 0;}
                var at=NowMs;
                var b=LocalAllianceStore.Building(db,tx,m.TargetId,true);
                if(b is {Building:true} && AllianceIdOf(db,tx,m.Character)==b.Alliance){tx.Rollback();return 0;}
                if(m.State=="building" && b is {Building:true})Territory.SetTroops(db,tx,b.Id,BuildTroops(db,tx,b.Id,m.Id),at,at);
                var p=m.State=="moving"?Clamp(m.PositionAt(at)):(m.ToX,m.ToY);
                GoHome(db,tx,m with{Purpose="station"},p.Item1,p.Item2,at,"build-left");
                Audit(db,tx,m.Character,"local_alliance_build_left",$"march:{m.Id},building:{m.TargetId}",at);
                tx.Commit();return 1;
            });
        if(territory)PushTerritory();
        return changed;
    }

    // ---------------------------------------------------------------- alliance leavers in preparing rallies (own rule)
    public int AdvanceRallyLeavers()
    {
        if(Pvp is null)return 0;
        var candidates=Read(db=>
        {
            if(Scalar(db,null,"SELECT to_regclass('public.local_alliance_members') IS NOT NULL") is not true)return Array.Empty<long>();
            using var c=Cmd(db,null,"""
                SELECT DISTINCT r.id FROM local_pvp_rallies r JOIN local_marches m ON m.rally_id=r.id AND m.state<>'done'
                LEFT JOIN local_alliance_members am ON am.character_id=m.character_id
                WHERE r.state='preparing' AND am.alliance_id IS DISTINCT FROM r.alliance_id ORDER BY r.id LIMIT 20
                """);
            using var r=c.ExecuteReader();var list=new List<long>();while(r.Read())list.Add(r.GetInt64(0));return list.ToArray();
        });
        var n=0;
        foreach(var id in candidates)
            n+=Run(db=>
            {
                using var tx=db.BeginTransaction();var now=NowMs;
                PvpGate(db,tx);
                var rally=Rallies(db,tx,"id=$1 AND state='preparing' FOR UPDATE",id).SingleOrDefault();
                if(rally is null){tx.Rollback();return 0;}
                foreach(var c in RallyCharacters(db,tx,rally.Id).Where(c=>c>0).Distinct().Order())Scalar(db,tx,"SELECT id FROM characters WHERE id=$1 FOR UPDATE",c);
                var captain=Marches(db,tx,"m.id=$1 FOR UPDATE OF m",rally.CaptainMarch).Single();
                if(AllianceIdOf(db,tx,rally.CaptainCharacter)!=rally.Alliance)
                {
                    EndRallyWithoutBattle(db,tx,rally.Id,captain,now,now,"captain-left-alliance");
                    tx.Commit();return 1;
                }
                var left=0;
                foreach(var m in RallyJoiners(db,tx,rally.Id,true).Where(m=>AllianceIdOf(db,tx,m.Character)!=rally.Alliance))
                {
                    RefundRallyAp(db,tx,m,now);
                    var p=m.State=="moving"?Clamp(m.PositionAt(now)):(m.ToX,m.ToY);
                    GoHome(db,tx,m with{Purpose="station"},p.Item1,p.Item2,now,"rally-alliance-left");
                    left++;
                }
                if(left==0){tx.Rollback();return 0;}
                RallyNotify(db,tx,rally.Id,now);
                Audit(db,tx,rally.CaptainCharacter,"local_pvp_rally_alliance_left",$"rally:{rally.Id},left:{left}",now);
                tx.Commit();return left;
            });
        return n;
    }

    // ---------------------------------------------------------------- presentation
    // Troops of a building for MapAllianceBuilding (Troops, Captain, TroopCnt) and MapAllianceBuildingDetail (Troops, Marchs).
    private LocalBuildingTroops BuildingTroopsOf(NpgsqlConnection db,NpgsqlTransaction? tx,long building)
    {
        if(Scalar(db,tx,"SELECT to_regclass('public.local_marches') IS NOT NULL") is not true)return new([],[],[],LocalAllianceStore.EmptyCaptain(),0);
        var now=NowMs;
        var inside=Marches(db,tx,"m.target_id=$1 AND m.state='building' ORDER BY m.id",building);
        var coming=Marches(db,tx,"m.target_id=$1 AND m.state='moving' AND m.purpose='build' ORDER BY m.id",building);
        var captain=inside.FirstOrDefault() is { } first?new Dictionary<string,object?>
        {
            ["PlayerId"]=WorldCharIds.Castle(first.Character),["PlayerName"]=first.PlayerName,["TroopId"]=first.Id,
            ["Heros"]=first.Heroes.Select(h=>(object)new Dictionary<string,object?>{["HeroId"]=h.HeroId,["Level"]=h.Level,["Star"]=h.Star,["Label"]=h.Label,["Awaked"]=h.Awaked}).ToArray(),
            ["Rage"]=new Dictionary<string,object?>{["Cur"]=0L,["Max"]=1000L},["SkillSystem"]=LocalAllianceStore.EmptySkillSystem() // _BuildSkillSystem: no nil check
        }:LocalAllianceStore.EmptyCaptain();
        return new(
            inside.Select(m=>(object)new Dictionary<string,object?>{["Troop"]=Troop(m),["StartTime"]=m.LegStartMs,["FundSpeed"]=0d,["UpdateTime"]=now,["Load"]=0d,
                ["Collected"]=0d,["FundDayGet"]=0d,["FundCurGet"]=0d}).ToArray(),
            inside.Select(m=>(object)Troop(m)).ToArray(),
            coming.Select(m=>(object)Square(m,now)).ToArray(),
            captain,inside.Sum(m=>m.Units.Sum(u=>u.Count)));
    }
    // ApiTerritoryUpdateNtf (WorldMapHandler HandleTerritoryUpdateNtf -> HandleTerritoryList) to every open map view.
    public int PushTerritory()
    {
        if(Territory is null)return 0;
        var n=0;
        foreach(var session in World.Sessions)
        {
            if(session.View is not { } view)continue;
            session.Push(_protocol.Frame("ApiTerritoryUpdateNtf",new Dictionary<string,object?>{["AsTerritorys"]=Territory.TerritoryFrames(view)}));n++;
        }
        _logger?.LogInformation("Alliance territory update pushed to {Views} map views",n);
        return n;
    }
}
