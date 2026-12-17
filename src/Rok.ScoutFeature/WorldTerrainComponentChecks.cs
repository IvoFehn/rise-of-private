using System.Text.Json;
using Npgsql;
using Rok.Persistence;
using Rok.ProtocolInputs;

// Component checks for local-world-terrain-v2 (docs/local-rules/world-core.md "Geländemaske", scripts/Test-WorldTerrain.ps1):
// the home-map terrain mask from the original client assets, the placement/teleport check, nearest-free placement of a
// preferred position and the one-off repair of castles already on blocked terrain. Owned disposable clone only.
public static class WorldTerrainComponentChecks
{
    private const string ProtectedParent="rok_dgwt_7ef75904134f4c14a5c74f689ded7ef3";
    // Client witnesses: chf-scout-001 castle 2 (client X:578 Y:886) and endgame-015 (X:1029 Y:312) stood inside mountains;
    // castle 1 of chf-scout-001 (X:578 Y:878) rendered normally.
    public static readonly (double X,double Y) MountainCastle=(3465,5313),Endgame015=(6174,1872),NormalCastle=(3465,5265),NormalSpot=(3465,5217);
    private static int _passed;
    private static void Check(bool ok,string name)
    {
        if(!ok)throw new InvalidOperationException("TERRAIN_CHECK_FAILED "+name);
        _passed++;Console.WriteLine("TERRAIN_CHECK_OK "+name);
    }
    private sealed class ManualTime:TimeProvider
    {
        public DateTimeOffset Now=DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow()=>Now;
    }

    // local-world-terrain-npc-v1: barbarians, barbarian forts and resource fields (regular origins 'global', 'castle:',
    // 'fort-castle:') never on blocked terrain over several full refresh rounds; spawns from before the rule are despawned
    // and replaced at the first refresh; engaged and explicit objects stay; the KvK map is not checked.
    private static void CheckSpawns(string connection,string configPath,WorldMapService world,WorldPlacementRules rules,NpgsqlConnection db,VersionedProtocolAdapter protocol,int rounds)
    {
        var mask=rules.Terrain!;var oc=rules.ObjectTerrainClearance;
        Check(oc.Barbarian<rules.TerrainClearance && oc.Resource<rules.TerrainClearance && oc.Fort<rules.TerrainClearance && oc.Flag<rules.TerrainClearance &&
              oc.Fortress<rules.TerrainClearance,$"object-clearance-smaller-than-castle {oc}");
        Check(Enum.GetValues<WorldTerrainObject>().All(k=>!rules.ObjectTerrainClear(MountainCastle.X,MountainCastle.Y,k) && !rules.ObjectTerrainClear(Endgame015.X,Endgame015.Y,k) &&
              rules.ObjectTerrainClear(NormalSpot.X,NormalSpot.Y,k)),"object-kinds-mountain-blocked-normal-spot-free");
        Check(WorldCastlePlacement.CheckObject(db,null,rules,Endgame015.X,Endgame015.Y,WorldTerrainObject.Barbarian)==WorldPlacementCheck.Terrain &&
              WorldCastlePlacement.CheckObject(db,null,rules,Endgame015.X,Endgame015.Y,WorldTerrainObject.Fort)==WorldPlacementCheck.Terrain &&
              WorldCastlePlacement.CheckObject(db,null,rules,Endgame015.X,Endgame015.Y,WorldTerrainObject.Resource)==WorldPlacementCheck.Terrain,"check-object-rejects-mountain");
        Check(WorldCastlePlacement.CheckObject(db,null,rules,Endgame015.X,Endgame015.Y,WorldTerrainObject.Barbarian,homeMap:false)!=WorldPlacementCheck.Terrain,
            "check-object-kvk-map-not-terrain-checked");

        var input=VerifiedNativeProtocolInput.Load(Environment.GetEnvironmentVariable("ROK_PROTOCOL_SCHEMA_PATH")!,
            Environment.GetEnvironmentVariable("ROK_PROTOCOL_RECOVERY_OBSERVATION")!,Environment.GetEnvironmentVariable("ROK_RETAINED_CLIENT_ROOT")!);
        var recovered=new RecoveredNativeRules(VerifiedNativeRuleInput.Load(input,Environment.GetEnvironmentVariable("ROK_RETAINED_CLIENT_ROOT")!,
            Environment.GetEnvironmentVariable("ROK_CONSTRUCTION_CATALOG")!,Environment.GetEnvironmentVariable("ROK_GAME_RULES_PATH")!,
            Environment.GetEnvironmentVariable("ROK_BUILDING_RULES_PATH")!),
            Environment.GetEnvironmentVariable("ROK_ORDINARY_MILITARY_UPGRADE_RULES") is { } military?File.ReadAllBytes(military):null);
        Dictionary<string,JsonElement>[] Table(string name)=>recovered.Input.Table(name);
        var marchRules=LocalMarchRules.FromTables(Table,LocalMarchSettings.Load(configPath)??throw new InvalidDataException("marches must be enabled"));
        var combat=LocalCombatRules.FromTables(Table,LocalCombatSettings.Load(configPath)??throw new InvalidDataException("combat must be enabled"));
        var pvp=LocalPvpRules.FromTables(Table,LocalPvpSettings.Load(configPath)??throw new InvalidDataException("pvp must be enabled"),combat);
        var time=new ManualTime();
        using var service=new LocalMarchService(connection,marchRules,world,protocol,null,time,new Random(23));
        service.Initialize();service.EnableCombat(combat,null,null,null,null);service.EnablePvp(pvp,null);
        object? Sql(string sql,params object[] args)=>WorldObjectRegistry.Scalar(db,null,sql,args);

        // Spawns from before the rule: blocked cells away from every object (scan of the map).
        var blocked=new List<(double X,double Y)>();
        for(var y=300.0;y<6900 && blocked.Count<8;y+=270)
            for(var x=300.0;x<6900 && blocked.Count<8;x+=270)
                if(mask.BlockedAt(x,y) && rules.InsideMargin(x,y) && !world.Registry.Query(WorldRect.Around(x,y,30)).Any())blocked.Add((x,y));
        Check(blocked.Count==8,"eight-blocked-seed-spots");
        var castle1=WorldCharIds.Castle(1).ToString();var castle2=WorldCharIds.Castle(2).ToString();
        var bGlobal=service.SpawnBarbarianAt(blocked[0].X,blocked[0].Y,1).Id;Sql("UPDATE local_barbarians SET origin='global' WHERE id=$1",bGlobal);
        var bCastle=service.SpawnBarbarianAt(blocked[1].X,blocked[1].Y,1).Id;Sql("UPDATE local_barbarians SET origin=$2 WHERE id=$1",bCastle,"castle:"+castle1);
        var bExplicit=service.SpawnBarbarianAt(blocked[2].X,blocked[2].Y,1).Id;
        var bFighting=service.SpawnBarbarianAt(blocked[3].X,blocked[3].Y,1).Id;Sql("UPDATE local_barbarians SET origin='global',state='fighting' WHERE id=$1",bFighting);
        var fGlobal=service.SpawnFortAt(blocked[4].X,blocked[4].Y,1).Id;Sql("UPDATE local_pvp_forts SET origin='global' WHERE id=$1",fGlobal);
        var fCastle=service.SpawnFortAt(blocked[5].X,blocked[5].Y,1).Id;Sql("UPDATE local_pvp_forts SET origin=$2 WHERE id=$1",fCastle,"fort-castle:"+castle2);
        var nGlobal=service.SpawnFieldAt(blocked[6].X,blocked[6].Y,1,1).Id;Sql("UPDATE local_rss_nodes SET origin='global' WHERE id=$1",nGlobal);
        var nCastle=service.SpawnFieldAt(blocked[7].X,blocked[7].Y,1,1).Id;Sql("UPDATE local_rss_nodes SET origin=$2 WHERE id=$1",nCastle,"castle:"+castle1);

        var first=(Fields:service.RefreshFields(force:true),Barbarians:service.RefreshBarbarians(force:true),Forts:service.RefreshForts(force:true));
        bool Gone(string table,long id)=>Sql($"SELECT removed_ms IS NOT NULL FROM {table} WHERE id=$1",id) is true && world.Registry.Get(id) is null;
        Check(Gone("local_barbarians",bGlobal) && Gone("local_barbarians",bCastle) && Sql("SELECT state FROM local_barbarians WHERE id=$1",bGlobal) as string=="expired","repair-despawns-blocked-barbarians");
        Check(Gone("local_pvp_forts",fGlobal) && Gone("local_pvp_forts",fCastle),"repair-despawns-blocked-forts");
        Check(Gone("local_rss_nodes",nGlobal) && Gone("local_rss_nodes",nCastle),"repair-despawns-blocked-fields");
        Check(!Gone("local_barbarians",bExplicit) && !Gone("local_barbarians",bFighting),"repair-keeps-explicit-and-fighting");
        Check(Sql("SELECT count(*) FROM local_world_terrain_despawns WHERE object_id=ANY($1) AND rule_revision=$2",new[]{bGlobal,bCastle,fGlobal,fCastle,nGlobal,nCastle},
              LocalMarchService.TerrainNpcRevision) is 6L,"repair-audit-rows");
        Check(service.RefreshFields(force:true)==0 && service.RefreshBarbarians(force:true)==0 && service.RefreshForts(force:true)==0,
            $"refresh-tops-up-only fields={first.Fields} barbarians={first.Barbarians} forts={first.Forts}");
        using(var tx=db.BeginTransaction()) // test seed cleanup: the 'fighting' seed would otherwise stay on blocked terrain
        {
            WorldObjectRegistry.Exec(db,tx,"UPDATE local_barbarians SET state='expired',removed_ms=$2,updated_ms=$2 WHERE id=$1",bFighting,time.GetUtcNow().ToUnixTimeMilliseconds());
            WorldObjectRegistry.Remove(db,tx,bFighting);tx.Commit();
        }

        // Many spawns: every round expires all regular spawns (time + 30 days) and refreshes; all live regular spawns are checked.
        var seen=new Dictionary<string,HashSet<long>>{["barbarian"]=[],["fort"]=[],["field"]=[]};var nearCastle=0;
        const string Regular="removed_ms IS NULL AND (origin='global' OR origin LIKE 'castle:%' OR origin LIKE 'fort-castle:%')";
        IEnumerable<(long Id,double X,double Y,string Origin)> Live(string table)
        {
            var list=new List<(long,double,double,string)>();
            using var c=WorldObjectRegistry.Cmd(db,null,$"SELECT id,x,y,origin FROM {table} WHERE {Regular}");
            using var r=c.ExecuteReader();while(r.Read())list.Add((r.GetInt64(0),r.GetDouble(1),r.GetDouble(2),r.GetString(3)));
            return list;
        }
        for(var round=0;round<=rounds;round++)
        {
            if(round>0)
            {
                time.Now+=TimeSpan.FromDays(30);
                service.RefreshFields(force:true);service.RefreshBarbarians(force:true);service.RefreshForts(force:true);
            }
            foreach(var (table,kind,key) in new[]{("local_barbarians",WorldTerrainObject.Barbarian,"barbarian"),("local_pvp_forts",WorldTerrainObject.Fort,"fort"),("local_rss_nodes",WorldTerrainObject.Resource,"field")})
                foreach(var o in Live(table))
                {
                    if(!rules.ObjectTerrainClear(o.X,o.Y,kind))Check(false,$"{key}-{o.Id}-on-blocked-terrain ({o.X},{o.Y}) origin {o.Origin} round {round}");
                    if(seen[key].Add(o.Id) && o.Origin!="global")nearCastle++;
                }
        }
        // Quota per round: the global counts plus the per-castle counts; a few failed placements (occupied) are tolerated.
        Check(seen["barbarian"].Count>=0.9*(rounds+1)*combat.Settings.GlobalCount && seen["fort"].Count>=0.9*(rounds+1)*pvp.Settings.FortsGlobal &&
              seen["field"].Count>=0.9*(rounds+1)*marchRules.Settings.GlobalFields,
            $"spawns-never-on-blocked-terrain barbarians={seen["barbarian"].Count} forts={seen["fort"].Count} fields={seen["field"].Count} nearCastle={nearCastle} rounds={rounds+1}");
        Check(service.RefreshFields(force:true)==0 && service.RefreshBarbarians(force:true)==0 && service.RefreshForts(force:true)==0,"refresh-after-rounds-tops-up-only");
        Console.WriteLine($"TERRAIN_SPAWNS barbarians={seen["barbarian"].Count} forts={seen["fort"].Count} fields={seen["field"].Count} nearCastle={nearCastle} clearance={oc}");
    }

    public static void Run(string cloneReceipt)
    {
        var connection=Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION")??throw new InvalidDataException("Explicit clone connection required");
        var cfg=new NpgsqlConnectionStringBuilder(connection);
        using(var receipt=JsonDocument.Parse(File.ReadAllBytes(cloneReceipt)))
        {
            var r=receipt.RootElement;
            if(r.GetProperty("purpose").GetString()!="native-feature" || cfg.Database!=r.GetProperty("database").GetString() || cfg.Database==ProtectedParent || cfg.Host!="127.0.0.1")
                throw new InvalidDataException("Matching owned disposable clone required");
        }
        var configPath=Environment.GetEnvironmentVariable("ROK_LOCAL_GAME_RULES")??throw new InvalidDataException("ROK_LOCAL_GAME_RULES required");
        var spawn=LocalGatewayDispatcher.LegacyMapSpawn();
        var started=DateTime.UtcNow;
        var config=(WorldMapConfig.Load(configPath,spawn.X,spawn.Y)??throw new InvalidDataException("worldMap must be enabled")) with{ConsumeItems=false,LegacyPrototypeObjects=false};
        var rules=config.Placement;
        var mask=rules.Terrain??throw new InvalidDataException("worldMap.placement.terrain must be enabled in the checked config");
        Console.WriteLine($"TERRAIN_MASK maps={string.Join(",",mask.MapTypes)} blockedCells={mask.BlockedCells} placements={mask.Placements} clearance={rules.TerrainClearance} ms={(DateTime.UtcNow-started).TotalMilliseconds:0}");

        // Mask from the client assets.
        var share=mask.BlockedCells/(double)(WorldTerrainMask.Size*WorldTerrainMask.Size);
        Check(mask.Placements>1000 && share is >0.1 and <0.7,$"mask-plausible share={share:0.000}");
        Check(mask.BlockedAt(MountainCastle.X,MountainCastle.Y) && !rules.TerrainClear(MountainCastle.X,MountainCastle.Y),"chf-scout-001-castle2-position-is-mountain");
        Check(mask.BlockedAt(Endgame015.X,Endgame015.Y),"endgame-015-witness-is-mountain");
        Check(rules.TerrainClear(NormalCastle.X,NormalCastle.Y) && rules.TerrainClear(NormalSpot.X,NormalSpot.Y),"chf-scout-001-castle1-and-normal-spot-are-free");
        Check(mask.BlockedAt(5,5) && mask.BlockedAt(-1,10) && mask.BlockedAt(7199,7199),"outer-border-blocked");
        var kvk=rules with{Terrain=null};
        Check(kvk.TerrainClear(MountainCastle.X,MountainCastle.Y),"without-terrain-unchanged");

        var protocol=new VersionedProtocolAdapter(Environment.GetEnvironmentVariable("ROK_PROTOCOL_SCHEMA_PATH")??throw new InvalidDataException("ROK_PROTOCOL_SCHEMA_PATH required"));
        using var world=new WorldMapService(config,connection,protocol,new NativeWorldClock(),(a,c)=>c*1000,backgroundPump:false);
        world.Initialize();
        using var db=new NpgsqlConnection(connection);db.Open();
        var castle1=world.Registry.Get(WorldCharIds.Castle(1))!;var castle2=world.Registry.Get(WorldCharIds.Castle(2))!;
        Check(rules.TerrainClear(castle1.X,castle1.Y) && rules.TerrainClear(castle2.X,castle2.Y),$"castles-after-start-on-free-terrain c1=({castle1.X},{castle1.Y}) c2=({castle2.X},{castle2.Y})");

        // Placement/teleport check: blocked terrain is rejected (1031 -> 131 GsPosInValidCollision).
        Check(WorldCastlePlacement.Check(db,null,rules,MountainCastle.X,MountainCastle.Y,castle2.CharId)==WorldPlacementCheck.Terrain,"placement-check-rejects-mountain");
        Check(WorldCastlePlacement.Check(db,null,rules,MountainCastle.X,MountainCastle.Y)!=WorldPlacementCheck.Terrain,"non-castle-objects-not-terrain-checked");
        var session=world.Open(new PostgresNativeGameStore(connection,1,1),new LocalGatewayDispatcher(protocol,new PostgresNativeGameStore(connection,1,1),new NativeWorldClock()));
        session.EnterWorldMap();
        int CheckCode(double x,double y)=>(int)WorldMapComponentChecks.Decode(protocol,session.RelocateCheck(new(1031,"ApiRelocateCheckReq",
            new Dictionary<string,object?>{["Pos"]=new Dictionary<string,object?>{["X"]=(float)x,["Y"]=(float)y},["ItemId"]=44}))).Single().Fields["Code"]!;
        Check(CheckCode(MountainCastle.X,MountainCastle.Y)==131,"relocate-check-1031-mountain-131");
        var beforeDenied=world.Registry.Get(castle1.CharId)!;
        var point=session.Relocate(new(1030,"ApiRelocateReq",new Dictionary<string,object?>{["Type"]=1,["Pos"]=new Dictionary<string,object?>{["X"]=(float)MountainCastle.X,["Y"]=(float)MountainCastle.Y}}),Guid.NewGuid().ToString("N"));
        Check(point.Denial is not null && (int)WorldMapComponentChecks.Decode(protocol,point.Denial).Single().Fields["Code"]! ==131 &&
              world.Registry.Get(castle1.CharId)!.Revision==beforeDenied.Revision,"relocate-1030-onto-mountain-denied-without-move");
        var freeTarget=WorldCastlePlacement.NearestCandidates(rules,castle1.X+600,castle1.Y-600).First(p=>WorldCastlePlacement.Check(db,null,rules,p.X,p.Y,castle1.CharId)==WorldPlacementCheck.Free);
        Check(CheckCode(freeTarget.X,freeTarget.Y)==1,"relocate-check-1031-free-land-1");
        for(var k=0;k<20;k++)
        {
            var random=session.Relocate(new(1030,"ApiRelocateReq",new Dictionary<string,object?>{["Type"]=2}),Guid.NewGuid().ToString("N"));
            var at=world.Registry.Get(castle1.CharId)!;
            if(random.Success is null || !rules.TerrainClear(at.X,at.Y))Check(false,$"random-teleport-on-free-terrain ({at.X},{at.Y})");
        }
        Check(true,"random-teleport-20x-on-free-terrain");
        // Back to the verified spawn for the following checks (and the clone's later use).
        var home=session.Relocate(new(1030,"ApiRelocateReq",new Dictionary<string,object?>{["Type"]=1,["Pos"]=new Dictionary<string,object?>{["X"]=(float)castle1.X,["Y"]=(float)castle1.Y}}),Guid.NewGuid().ToString("N"));
        Check(home.Success is not null,"relocate-back-to-spawn");
        world.Close(session);

        // Repair: a castle placed on the mountain before this rule (chf-scout-001) moves to the nearest free spot at start.
        using(var tx=db.BeginTransaction())
        {
            var c2=WorldObjectRegistry.Get(db,tx,WorldCharIds.Castle(2))!;
            WorldObjectRegistry.Move(db,tx,c2.CharId,MountainCastle.X,MountainCastle.Y,c2.Revision);
            tx.Commit();
        }
        var repaired=world.RepairBlockedCastles();
        var c2After=world.Registry.Get(WorldCharIds.Castle(2))!;var c1After=world.Registry.Get(WorldCharIds.Castle(1))!;
        var moved=WorldCastlePlacement.Distance(c2After.X,c2After.Y,MountainCastle.X,MountainCastle.Y);
        Check(repaired.Count==1 && repaired[0].CharId==c2After.CharId && rules.TerrainClear(c2After.X,c2After.Y) && moved>0 && moved<=rules.NearestSearchRadius,
            $"repair-moves-mountain-castle-to-nearest-free to=({c2After.X},{c2After.Y}) d={moved:0.#}");
        Check(c1After.X==castle1.X && c1After.Y==castle1.Y,"repair-keeps-free-castle");
        Check(WorldCastlePlacement.Distance(c1After.X,c1After.Y,c2After.X,c2After.Y)>=rules.MinCastleDistance,"repair-keeps-castle-distance");
        Check(WorldObjectRegistry.Scalar(db,null,"SELECT count(*) FROM local_world_terrain_repairs WHERE char_id=$1 AND from_x=$2 AND from_y=$3 AND to_x=$4 AND to_y=$5 AND rule_revision=$6",
            c2After.CharId,MountainCastle.X,MountainCastle.Y,c2After.X,c2After.Y,WorldTerrainMask.Revision) is 1L,"repair-audit-row");
        Check(world.RepairBlockedCastles().Count==0,"repair-idempotent");

        // Preferred positions (new-character spawn / fixture): a mountain spot moves to the nearest free spot, a free one is kept.
        var run=Guid.NewGuid().ToString("N")[..6];
        long NewCharacter(string tag)
        {
            var account=(long)WorldObjectRegistry.Scalar(db,null,"INSERT INTO accounts(login_name) VALUES($1) RETURNING id","terrain-"+tag+"-"+run)!;
            return (long)WorldObjectRegistry.Scalar(db,null,"INSERT INTO characters(account_id,kingdom_id,name,civilization) VALUES($1,1,$2,1) RETURNING id",account,"Ter"+tag+run)!;
        }
        var onMountain=NewCharacter("m");var onLand=NewCharacter("l");
        WorldObject placedMountain,placedLand;
        using(var tx=db.BeginTransaction())
        {
            placedMountain=WorldCastlePlacement.EnsureCastle(db,tx,onMountain,rules,"{}",MountainCastle);
            placedLand=WorldCastlePlacement.EnsureCastle(db,tx,onLand,rules,"{}",NormalSpot);
            tx.Commit();
        }
        var dm=WorldCastlePlacement.Distance(placedMountain.X,placedMountain.Y,MountainCastle.X,MountainCastle.Y);
        var nearest=WorldCastlePlacement.NearestCandidates(rules,MountainCastle.X,MountainCastle.Y).First();
        Check(rules.TerrainClear(placedMountain.X,placedMountain.Y) && dm>0 && dm<=rules.NearestSearchRadius && dm>=WorldCastlePlacement.Distance(nearest.X,nearest.Y,MountainCastle.X,MountainCastle.Y),
            $"preferred-mountain-position-adjusted to=({placedMountain.X},{placedMountain.Y}) d={dm:0.#}");
        Check(placedLand.X==NormalSpot.X && placedLand.Y==NormalSpot.Y,"preferred-free-position-kept");
        using(var tx=db.BeginTransaction())
        {
            var all=WorldObjectRegistry.All(db,tx,WorldObjectKind.Castle);
            Check(all.All(c=>rules.TerrainClear(c.X,c.Y) || WorldRealms.Enabled && WorldRealms.KvkRealm(db,tx,c.OwnerCharacterId??0) is not null),"no-home-castle-on-blocked-terrain");
            var min=all.SelectMany(a=>all.Where(b=>b.CharId>a.CharId).Select(b=>WorldCastlePlacement.Distance(a.X,a.Y,b.X,b.Y))).Min();
            Check(min>=rules.MinCastleDistance,"no-castle-overlap min="+min.ToString("0.#"));
            // Ring search (new characters without a spawn tile) never returns blocked terrain either.
            var ring=WorldCastlePlacement.FindFree(db,tx,rules,WorldCharIds.Castle(onLand));
            Check(ring is { } rs && rules.TerrainClear(rs.X,rs.Y),"ring-search-skips-blocked-terrain");
            tx.Rollback();
        }
        Console.WriteLine($"TERRAIN_RESULT castle1=({c1After.X},{c1After.Y}) castle2=({c2After.X},{c2After.Y}) preferredMountain=({placedMountain.X},{placedMountain.Y})");
        CheckSpawns(connection,configPath,world,rules,db,protocol,rounds:6);
        Console.WriteLine("WORLD_TERRAIN_CHECKS_PASSED="+_passed);
    }
}
