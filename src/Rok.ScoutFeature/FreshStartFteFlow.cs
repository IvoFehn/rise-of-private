using System.Collections;
using System.Text.Json;
using Npgsql;

// Server side of the v1 intro (tutorial_config_v1) in the order the original client drives
// it (docs/local-rules/fte.md, step table). Only requests the client really sends are used;
// purely client-side steps (dialogs, camera, fake troops, fight playback) have no traffic.
internal delegate void FteCheck(bool ok,string what,object? detail=null);
internal static class FteFlow
{
    private static object? F(this VersionedProtocolAdapter.GatewayFrame frame,string key)=>frame.Fields?.GetValueOrDefault(key);
    private static Dictionary<string,object?> Pos(int x,int y)=>new(){["X"]=x,["Y"]=y};
    private static string Names(IEnumerable<VersionedProtocolAdapter.GatewayFrame> frames)=>string.Join(",",frames.Select(f=>f.ApiName=="ApiCommAck"?$"ApiCommAck({f.F("Api")}:{f.F("Code")})":f.ApiName));
    private static string Json(object? value){var text=JsonSerializer.Serialize(value);return text.Length>600?text[..600]:text;}

    public static async Task Run(FreshStartComponentChecks.Gateway gateway,VersionedProtocolAdapter protocol,NpgsqlDataSource data,NewCharacterRules rules,
        long account,long character,long playerId,int civilization,List<VersionedProtocolAdapter.GatewayFrame> loginFrames,FteCheck check)
    {
        var fte=rules.Fte!;
        // ---- start: version notification right after LoginAck, empty save point ----
        var loginAt=loginFrames.FindIndex(f=>f.ApiName=="ApiLoginAck");
        var version=loginFrames.FirstOrDefault(f=>f.ApiName=="ApiFteVersionNtf");
        check(version is not null && version.F("V") as string==fte.TutorialVersion && loginFrames.IndexOf(version)==loginAt+1,
            "ApiFteVersionNtf V=v1 directly after LoginAck",Names(loginFrames.Take(4)));
        var state=await gateway.Request("ApiGetValueReq",new(){["Id"]=playerId,["Key"]="FTE_STATE"},"ApiGetValueAck");
        check(state.F("Value") is "" or null,"FTE_STATE empty: NeedStartTutorial starts tutorial_config_v1 at step 0",state.F("Value"));
        var hall=await Scalar<int>(data,"SELECT level FROM buildings WHERE character_id=$1 AND kind='city_hall'",character);
        var kinds=await Strings(data,"SELECT kind||':'||level FROM buildings WHERE character_id=$1 ORDER BY kind",character);
        check(hall==1 && kinds.Contains("6:1") && kinds.Contains("9:1") && !kinds.Any(k=>k.StartsWith("2:") || k.StartsWith("18:") || k.StartsWith("28:")),
            "start city: City Hall 1, wall 1, barracks 1; no farm/tavern/scout camp (FTEReturn2Life_v1)",string.Join(" ",kinds));
        check(await Scalar<long>(data,"SELECT unit_count FROM armies WHERE character_id=$1",character)==(fte.GarrisonCount??rules.Garrison[0].Count) &&
              await Scalar<long>(data,"SELECT amount FROM resources WHERE character_id=$1 AND kind='food'",character)==fte.StartResources.GetValueOrDefault("food",rules.Resources["food"]),
            "start garrison and food as configured for the played intro");
        // Client bootstrap requests that gate later handlers (items, heroes, quests).
        await gateway.Collect("ApiItemListReq",new(),"ApiItemListAck");
        var heroes=await gateway.Collect("ApiHeroListReq",new(),"ApiHeroListAck");
        check(HeroIds(heroes.Last(f=>f.ApiName=="ApiHeroListAck")).SequenceEqual(new[]{rules.Civilizations[civilization].HeroId}),"hero list: only the civilization start commander");
        var quests=await gateway.Collect("ApiQuestListReq",new(),"ApiQuestListNtf");
        var questList=quests.Last(f=>f.ApiName=="ApiQuestListNtf");
        check(StrategicId(questList)==20001,"main quest 20001 (City Hall 2) is the active strategic quest",Json(questList.Fields));
        await gateway.Collect("ApiTechniqueReq",new(),"ApiTechniqueAck");
        await gateway.Collect("ApiGetBuildingListReq",new(),"ApiGetBuildingListAck");
        await gateway.Send("ApiLoginPhaseEndReq",new());
        await gateway.Drain(500);

        // ---- FTEPreStart: both fight replays at start; ApiFteStepReq telemetry ----
        foreach(var fight in new[]{1,2})
        {
            var ack=await gateway.Request("ApiFTEFightReq",new(){["Param"]=fight},"ApiFTEFightAck");
            check(ack.F("Msgs") is IList msgs && msgs.Count>4,$"ApiFTEFightReq {fight} -> local replay",(ack.F("Msgs") as IList)?.Count);
            // Client test fresh-7: the attack popup (steps 58/59, 71/72) needs NpcInfo.BType NpcBar (1).
            var squares=((IList)ack.F("Msgs")!).Cast<Dictionary<string,object?>>()
                .Where(m=>Convert.ToInt32(m["Api"])==protocol.ApiId("ApiSquareUpdateNtf"))
                .Select(m=>protocol.DecodePayload("SquareUpdateNtf",(byte[])m["EncodedPayload"]!))
                .Select(p=>(Dictionary<string,object?>)p["Square"]!)
                .Where(s=>s.GetValueOrDefault("NpcInfo") is Dictionary<string,object?>)
                .Select(s=>(Npc:Convert.ToInt32(((Dictionary<string,object?>)s["NpcInfo"]!).GetValueOrDefault("NpcType")),BType:((Dictionary<string,object?>)s["NpcInfo"]!).GetValueOrDefault("BType")))
                .ToList();
            var barbarians=squares.Where(s=>s.Npc is 212 or 222 or 224).ToList();
            check(barbarians.Count>0 && barbarians.All(s=>s.BType is int b && b==1),$"fight {fight}: attackable barbarians carry NpcInfo.BType NpcBar",
                string.Join(",",squares.Distinct().Select(s=>s.Npc+":"+s.BType)));
        }
        foreach(var (step,key) in new[]{(0,"v1_0"),(1,"v1_1"),(8,"v1_8")})
            await gateway.Send("ApiFteStepReq",FreshStartComponentChecks.FteStep(step,key));

        // ---- steps 7-10: farm at (-7,-8), finish, collect ----
        var farm=await Build(gateway,2,-7,-8,check);
        // Client test fresh-6: without a gatherable amount the collect icon never appears (step 10).
        var peek=await gateway.Exchange("ApiProducePeekReq",new(){["Ids"]=new List<object?>{farm}});
        check(peek.Any(f=>f.ApiName=="ApiProducePeekAck"),"step 10: ApiProducePeekReq (123) answered",Json(peek.LastOrDefault(f=>f.ApiName=="ApiProducePeekAck")?.Fields));
        var foodBefore=await Scalar<long>(data,"SELECT amount FROM resources WHERE character_id=$1 AND kind='food'",character);
        var reap=await gateway.Exchange("ApiProduceReapReq",new(){["Ids"]=new List<object?>{farm}});
        var reaped=await Scalar<long>(data,"SELECT coalesce(sum(amount),0)::bigint FROM local_resource_production_v1_reaps WHERE character_id=$1 AND building_id=$2",character,farm);
        check(reap.Any(f=>f.ApiName=="ApiProduceReapAck") && reaped>=Math.Max(fte.IntroFarmStock,66) &&
              await Scalar<long>(data,"SELECT amount FROM resources WHERE character_id=$1 AND kind='food'",character)>=foodBefore+reaped,
            "step 10: intro farm gatherable at once (>= GatherMin 66), collect pays it",reaped);

        // ---- steps 28-32: barracks training, finish, collect ----
        var barracks="local-barracks-1";
        var begin=await gateway.Exchange("ApiTrainingBeginReq",new(){["BuildingId"]=barracks,["UnitId"]=1,["UnitCount"]=10L,["Seckill"]=false});
        check(!begin.Any(f=>f.ApiName=="ApiCommAck" && f.F("Code") is int c && c!=1),"step 30: ApiTrainingBeginReq 10 T1 accepted",Names(begin));
        var (table,dueMs)=await TrainingJob(data,character);
        check(table is not null,"training job stored ("+table+")",dueMs);
        if(table is not null && dueMs>DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()+3000)
        {
            // Test-only fast-forward of the stored deadline; the real duration is reported, not changed by any rule.
            check(true,"intro training longer than expected; component fixture shortens the wait",(dueMs-DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())/1000+" s");
            await Execute(data,table=="local_troop_training_jobs"?"UPDATE local_troop_training_jobs SET due_ms=$2,start_ms=$2-total_ms WHERE character_id=$1 AND state='queued'":"UPDATE native_training_v87_jobs SET end_ms=$2 WHERE character_id=$1 AND claimed_ms IS NULL",character,DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()+500);
        }
        var ready=await gateway.Drain(4000);
        var end=await gateway.Exchange("ApiTrainingEndReq",new(){["buildingId"]=barracks});
        check(!end.Any(f=>f.ApiName=="ApiCommAck" && f.F("Code") is int c && c!=1) && end.Count>0,"step 32: ApiTrainingEndReq collects the finished units",Names(ready.Concat(end)));

        // ---- steps 34-37: wall 1 -> 2 ----
        await Upgrade(gateway,"local-city-wall",check,"step 36: wall upgrade");
        // ---- steps 40-44: tavern at (-11,6) ----
        await Build(gateway,18,-11,6,check);
        // ---- steps 45-51: tavern gold chest -> full new commander ----
        await gateway.Collect("ApiTavernInfoReq",new(),"ApiTavernInfoAck");
        var draw=await gateway.Exchange("ApiTavernDrawReq",new(){["Mode"]=2,["Type"]=1,["Times"]=1});
        var drawAck=draw.LastOrDefault(f=>f.ApiName=="ApiTavernDrawAck");
        var goldHero=draw.Where(f=>f.ApiName=="ApiHeroUpdateNtf").Select(f=>f.F("HeroId")).OfType<int>().FirstOrDefault();
        check(drawAck is not null && fte.TavernGoldHeroes.Contains(goldHero),"step 46: first gold draw yields intro commander "+goldHero,Names(draw));
        // ---- step 80: ApiFteAddHeroReq -> hero 23 ----
        var added=await gateway.Exchange("ApiFteAddHeroReq",new());
        check(added.Any(f=>f.ApiName=="ApiHeroUpdateNtf" && f.F("HeroId") is int h && h==fte.AddHeroId) &&
              added.Any(f=>f.ApiName=="ApiCommAck" && f.F("Api") is 392 && f.F("Code") is 1),"step 80: ApiFteAddHeroReq grants hero "+fte.AddHeroId,Names(added));
        var again=await gateway.Exchange("ApiFteAddHeroReq",new());
        check(again.Any(f=>f.ApiName=="ApiCommAck" && f.F("Code") is 1) && !again.Any(f=>f.ApiName=="ApiHeroUpdateNtf"),"repeated 392 grants nothing twice",Names(again));
        // ---- steps 85-91: City Hall 1 -> 2, claim quest 20001 ----
        await Upgrade(gateway,"local-town-center",check,"step 88: City Hall upgrade (wire id of building list)");
        var claim=await gateway.Exchange("ApiQuestGetRewardReq",new(){["Id"]=20001},3000);
        check(claim.Any(f=>f.ApiName=="ApiQuestUpdateNtf") && !claim.Any(f=>f.ApiName=="ApiCommAck" && f.F("Code") is int c && c!=1),"step 91: quest 20001 claimed",Names(claim));
        // ---- steps 96-100: scout camp at (-1,-8) -> idle intro scout ----
        var scoutFrames=new List<VersionedProtocolAdapter.GatewayFrame>();
        await Build(gateway,28,-1,-8,check,scoutFrames);
        check(scoutFrames.Any(f=>f.ApiName=="ApiScoutUpdateNtf" && f.F("Scout") is Dictionary<string,object?> s && s["State"] is 1),"scout camp complete -> ApiScoutUpdateNtf idle scout",Names(scoutFrames));
        var firstMap=await gateway.Collect("ApiEnterWorldMapReq",new(),"ApiEnterWorldMapAck");
        var firstCastle=(Dictionary<string,object?>)((Dictionary<string,object?>)firstMap.Last(f=>f.ApiName=="ApiEnterWorldMapAck").F("Castle")!)["Char"]!;
        var firstPos=(Dictionary<string,object?>)firstCastle["Pos"]!;
        var cpos0=(X:(float)firstPos["X"]!,Y:(float)firstPos["Y"]!);
        if(rules.Spawn.WorldPlacement=="ring")
            check(cpos0.X==rules.Spawn.DefaultX && cpos0.Y==rules.Spawn.DefaultY,
                "first new city on an empty world = verified default city position (worldPlacement ring)",$"{cpos0.X},{cpos0.Y}");
        var fog=await gateway.Exchange("ApiFogReq",new());
        var bitmap=fog.LastOrDefault(f=>f.ApiName=="ApiFogInfoNewNtf")?.F("Unlocked") as byte[];
        // Client MAP_SIZE = round(Width 7200 / TerritoryGridWidth 16) = 450 (LocalFogGeometry; the 400 raster crashed fresh-3/4).
        var side=LocalFogGeometry.ClientSide;var world=LocalFogGeometry.WorldCells;
        int OpenCount(byte[] b){var r=new Rok.NativeFogV981.NativeFogRaster(side,b);return r.CellCount-r.ClosedCells();}
        var openBefore=bitmap is null?-1:OpenCount(bitmap);
        var outside=side*side-world*world;
        var scoutRules=LocalScoutSettings.Current;
        var closedFog=scoutRules is {ClosedFog:true} || scoutRules is null && fte.ClosedFog;
        var fogFrame=fog.LastOrDefault(f=>f.ApiName=="ApiFogInfoNewNtf");
        check(bitmap?.Length==LocalFogGeometry.Bytes(side) && fogFrame?.F("Width") is 7200 && fogFrame.F("FogTileSize") is 18,
            "fog bitmap = client MAP_SIZE² bits (round(7200/16)=450 → 25313 bytes), Width 7200, FogTileSize 18",bitmap?.Length);
        if(bitmap?.Length==LocalFogGeometry.Bytes(side))
        {
            var raster=new Rok.NativeFogV981.NativeFogRaster(side,bitmap);
            var cityCell=((int)(float)cpos0.X/18,(int)(float)cpos0.Y/18);
            var outsideOpen=Enumerable.Range(0,side).All(i=>raster.IsOpen(side-1,i) && raster.IsOpen(i,side-1) && raster.IsOpen(world,i));
            var radius=scoutRules?.OpenRadiusCells??fte.FogOpenRadiusCells;
            var citySquare=(radius*2+1)*(radius*2+1);
            if(!closedFog)
                check(openBefore==side*side,"fog off (closedFog=false): raster all open as before",openBefore);
            else if(scoutRules is null && fte.ClosedFogRadiusCells>0)
            {
                var closedSquare=(fte.ClosedFogRadiusCells*2+1)*(fte.ClosedFogRadiusCells*2+1);
                check(outsideOpen && raster.IsOpen(cityCell.Item1,cityCell.Item2) && !raster.IsOpen(cityCell.Item1+fte.FogOpenRadiusCells+1,cityCell.Item2) &&
                      raster.IsOpen(cityCell.Item1+fte.ClosedFogRadiusCells+1,cityCell.Item2) && openBefore==side*side-closedSquare+citySquare,
                    "intro fog: open map, closed square of radius "+fte.ClosedFogRadiusCells+" around the open city square",openBefore);
            }
            else
                check(outsideOpen && raster.IsOpen(cityCell.Item1,cityCell.Item2) && !raster.IsOpen(cityCell.Item1+20,cityCell.Item2) && !raster.IsOpen(0,0) &&
                      !raster.IsOpen(world-1,world-1) && openBefore==outside+citySquare,
                    "closed fog: whole world closed (incl. border), city square open, cells outside the world open",openBefore);
        }
        // ---- steps 101-105: explore -> quest 18 finished (FOG_OPEN) ----
        var map=await gateway.Collect("ApiEnterWorldMapReq",new(),"ApiEnterWorldMapAck");
        var castle=(Dictionary<string,object?>)map.Last(f=>f.ApiName=="ApiEnterWorldMapAck").F("Castle")!;
        var cpos=(Dictionary<string,object?>)((Dictionary<string,object?>)castle["Char"]!)["Pos"]!;
        check(map.Last(f=>f.ApiName=="ApiEnterWorldMapAck").F("Scouts") is IList scouts && scouts.Count==1,"EnterWorldMapAck lists the intro scout");
        // local-scout-v1 travels (3 x (1 + camp SpeedBuff) units/s): a near closed tile keeps the check short.
        var dst=new Dictionary<string,object?>{["X"]=(float)cpos["X"]!+(scoutRules is null?300f:60f),["Y"]=(float)cpos["Y"]!};
        var explore=await gateway.Exchange("ApiExploreReq",new(){["Idx"]=1,["Dst"]=dst},2500);
        static int Unlocked(IEnumerable<VersionedProtocolAdapter.GatewayFrame> frames)=>
            frames.Where(f=>f.ApiName=="ApiUpdateFogInfoNtf").Sum(f=>f.F("Unlocked") is IList l?l.Count:0);
        var accepted=explore.Any(f=>f.ApiName=="ApiCommAck" && f.F("Api") is 1140 && f.F("Code") is 1);
        var later=new List<VersionedProtocolAdapter.GatewayFrame>();
        if(scoutRules is null)
            check(accepted && (fte.ClosedFog?Unlocked(explore)>0:Unlocked(explore)==0) && !explore.Any(f=>f.ApiName=="ApiFogInfoNewNtf"),
                "step 103: ApiExploreReq accepted"+(fte.ClosedFog?", fog block opened by ApiUpdateFogInfoNtf (tile list)":", no fog frame without intro fog"),Names(explore)+" open="+Unlocked(explore));
        else
        {
            check(accepted && explore.Any(f=>f.ApiName=="ApiScoutUpdateNtf" && f.F("Scout") is Dictionary<string,object?> s && s["State"] is 2 && s.ContainsKey("Move")),
                "step 103: ApiExploreReq accepted, scout departs (MapScout Explore with Move)",Names(explore));
            later=await gateway.Drain(30000);
            check(Unlocked(later)>0 && later.Any(f=>f.ApiName=="ApiScoutUpdateNtf" && f.F("Scout") is Dictionary<string,object?> s && s["State"] is 4),
                "scout arrival: ApiUpdateFogInfoNtf opens the explore block, scout returns (State Return)",Names(later)+" open="+Unlocked(later));
        }
        var questPush=explore.Concat(later).Concat(await gateway.Drain(5000)).Where(f=>f.ApiName=="ApiQuestUpdateNtf").ToList();
        check(questPush.Any(f=>Quests(f).Any(q=>q.Id==18 && q.Finished)),"step 105: ApiQuestUpdateNtf quest 18 finished (FOG_OPEN)",Names(questPush));
        // ---- step 109: claim quest 18 ----
        var claim18=await gateway.Exchange("ApiQuestGetRewardReq",new(){["Id"]=18},3000);
        check(!claim18.Any(f=>f.ApiName=="ApiCommAck" && f.F("Code") is int c && c!=1) && claim18.Count>0,"step 109: quest 18 claimed",Names(claim18));
        // ---- step 110: FINISH saves the finished state ----
        await gateway.Send("ApiFteStepReq",FreshStartComponentChecks.FteStep(110,"v1_110"));
        var saved=await gateway.Request("ApiSetValueReq",new(){["Id"]=playerId,["Key"]="FTE_STATE",
            ["Value"]="{\"saveDocVersion\":1,\"tutorialVersion\":\"v1\",\"justFinishStepIndex\":110,\"finishTutorial\":true}"},"ApiCommAck");
        check(saved.F("Code") is 1,"step 110: FTE_STATE finished saved");
        check(await Scalar<long>(data,"SELECT count(*) FROM local_fte_steps WHERE character_id=$1",character)>=5,"ApiFteStepReq telemetry recorded (local_fte_steps)");
        await VerifyFinalCity(gateway,data,rules,character,playerId,check);
    }

    public static async Task VerifyFinalCity(FreshStartComponentChecks.Gateway gateway,NpgsqlDataSource data,NewCharacterRules rules,long character,long playerId,FteCheck check)
    {
        var fte=rules.Fte!;
        var kinds=await Strings(data,"SELECT kind||':'||level FROM buildings WHERE character_id=$1 AND state=1 ORDER BY kind",character);
        check(new[]{"city_hall:2","6:2","9:1","2:1","18:1","28:1"}.All(kinds.Contains),"final city: City Hall 2, wall 2, barracks, farm, tavern, scout camp",string.Join(" ",kinds));
        var state=await gateway.Request("ApiGetValueReq",new(){["Id"]=playerId,["Key"]="FTE_STATE"},"ApiGetValueAck");
        check(LocalFteStore.Finished(state.F("Value") as string),"FTE_STATE finished: the client opens the normal city");
        var heroes=await gateway.Collect("ApiHeroListReq",new(),"ApiHeroListAck");
        var ids=HeroIds(heroes.Last(f=>f.ApiName=="ApiHeroListAck"));
        check(ids.Length==3 && ids.Contains(fte.AddHeroId),"three commanders: start, tavern, intro hero "+fte.AddHeroId,string.Join(",",ids));
        var map=await gateway.Collect("ApiEnterWorldMapReq",new(),"ApiEnterWorldMapAck");
        var fog=await gateway.Exchange("ApiFogReq",new());
        if(LocalScoutSettings.Current is { } scoutRules)
        {
            // local-scout-v1: the scout stays (camp slot) and the explored fog persists after the intro.
            check(map.Last(f=>f.ApiName=="ApiEnterWorldMapAck").F("Scouts") is IList {Count:>=1},"after the intro the camp scout stays listed (local-scout-v1)");
            check(fog.LastOrDefault(f=>f.ApiName=="ApiFogInfoNewNtf")?.F("Unlocked") is byte[] b && b.Length==LocalFogGeometry.Bytes(LocalFogGeometry.ClientSide) &&
                  (!scoutRules.ClosedFog || b.Any(x=>x!=0xff)),"after the intro the persistent fog raster is delivered (local-fog-v1)");
            return;
        }
        check(map.Last(f=>f.ApiName=="ApiEnterWorldMapAck").F("Scouts") is null or IList {Count:0},"after the intro no intro scout is listed (normal scouting rules apply)");
        check(fog.LastOrDefault(f=>f.ApiName=="ApiFogInfoNewNtf")?.F("Unlocked") is byte[] b2 && b2.All(x=>x==0xff),"after the intro the fog is open again (previous behaviour)");
    }

    private static async Task<string> Build(FreshStartComponentChecks.Gateway gateway,int type,int x,int y,FteCheck check,List<VersionedProtocolAdapter.GatewayFrame>? sink=null)
    {
        var frames=await gateway.Exchange("ApiNewBuildingReq",new(){["Type"]=type,["Pos"]=Pos(x,y),["Seckill"]=false});
        var ack=frames.LastOrDefault(f=>f.ApiName=="ApiNewBuildingAck");
        var id=ack?.F("Id") as string??"";
        check(ack is not null && ack.F("Type") is int t && t==type,$"ApiNewBuildingReq type {type} at ({x},{y}) accepted",Names(frames));
        if(!frames.Any(f=>f.ApiName=="ApiCompleteBuildingProgNtf" && f.F("Id") as string==id))
            frames.AddRange(await gateway.Await("ApiCompleteBuildingProgNtf",TimeSpan.FromSeconds(20),f=>f.F("Id") as string==id));
        frames.AddRange(await gateway.Drain(1500));
        sink?.AddRange(frames);
        check(frames.Any(f=>f.ApiName=="ApiCompleteBuildingProgNtf" && f.F("Id") as string==id),$"type {type} complete (EVENT_TUTORIAL_BUILD_FINISH) after the original 2 s");
        return id;
    }
    private static async Task Upgrade(FreshStartComponentChecks.Gateway gateway,string id,FteCheck check,string what)
    {
        var frames=await gateway.Exchange("ApiUpgradeBuildingReq",new(){["Id"]=id,["Seckill"]=false});
        check(!frames.Any(f=>f.ApiName=="ApiCommAck" && f.F("Code") is int c && c!=1),what+" accepted",Names(frames));
        if(!frames.Any(f=>f.ApiName=="ApiCompleteBuildingProgNtf" && f.F("Id") as string==id))
            frames.AddRange(await gateway.Await("ApiCompleteBuildingProgNtf",TimeSpan.FromSeconds(20),f=>f.F("Id") as string==id));
        check(frames.Any(f=>f.ApiName=="ApiCompleteBuildingProgNtf" && f.F("Id") as string==id),what+" complete (EVENT_TUTORIAL_UPGRADE_FINISH)");
        await gateway.Drain(1000);
    }
    private static async Task<(string? Table,long Due)> TrainingJob(NpgsqlDataSource data,long character)
    {
        if(await Scalar<bool>(data,"SELECT to_regclass('public.local_troop_training_jobs') IS NOT NULL") &&
           await Scalar<long>(data,"SELECT count(*) FROM local_troop_training_jobs WHERE character_id=$1",character)>0)
            return("local_troop_training_jobs",await Scalar<long>(data,"SELECT max(due_ms) FROM local_troop_training_jobs WHERE character_id=$1",character));
        if(await Scalar<long>(data,"SELECT count(*) FROM native_training_v87_jobs WHERE character_id=$1",character)>0)
            return("native_training_v87_jobs",await Scalar<long>(data,"SELECT max(end_ms) FROM native_training_v87_jobs WHERE character_id=$1",character));
        return(null,0);
    }
    private static int[] HeroIds(VersionedProtocolAdapter.GatewayFrame list)=>list.F("Heros") is IEnumerable hs?hs.Cast<Dictionary<string,object?>>().Select(h=>Convert.ToInt32(h["HeroId"])).Order().ToArray():[];
    private static int StrategicId(VersionedProtocolAdapter.GatewayFrame list)=>list.F("StrategicQuests") is Dictionary<string,object?> q?Convert.ToInt32(q.GetValueOrDefault("Id")):0;
    private static IEnumerable<(int Id,bool Finished)> Quests(VersionedProtocolAdapter.GatewayFrame f)
    {
        var all=new List<Dictionary<string,object?>>();
        foreach(var key in new[]{"StrategicQuest","StrategicQuests"})if(f.F(key) is Dictionary<string,object?> s)all.Add(s);
        if(f.F("Quests") is IEnumerable qs)all.AddRange(qs.Cast<Dictionary<string,object?>>());
        return all.Select(q=>(Convert.ToInt32(q.GetValueOrDefault("Id")),q.GetValueOrDefault("Stat") is int st && st>=2 || q.GetValueOrDefault("Finished") is true));
    }
    private static Task<T> Scalar<T>(NpgsqlDataSource data,string sql,params object[] values)=>FreshStartComponentChecks.Scalar<T>(data,sql,values);
    private static async Task Execute(NpgsqlDataSource data,string sql,params object[] values)
    {await using var cmd=data.CreateCommand(sql);foreach(var v in values)cmd.Parameters.AddWithValue(v);await cmd.ExecuteNonQueryAsync();}
    private static async Task<List<string>> Strings(NpgsqlDataSource data,string sql,params object[] values)
    {
        await using var cmd=data.CreateCommand(sql);foreach(var v in values)cmd.Parameters.AddWithValue(v);
        var list=new List<string>();await using var r=await cmd.ExecuteReaderAsync();while(await r.ReadAsync())list.Add(r.GetString(0));return list;
    }
}
