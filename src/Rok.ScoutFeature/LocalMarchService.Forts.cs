using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Npgsql;
using Rok.Persistence;

// Own rules local-fort-v1 (docs/local-rules/forts.md) on top of local-pvp-v1 barbarian forts
// (barbarian_Barbarian Type 2): kill rewards for every rally participant, commander kill
// experience, the reward push (ApiBarKillRewardNtf) and an explicit test switch that scales
// the fort garrison. Keys of pvp.rally.forts: "troopFactor" (default 1.0 = original
// pve_troops_Troops.TroopNum) and "rewards" {enabled, displayPicks, killExp}. Without the keys
// rewards are on with the defaults below; enabled=false keeps local-pvp-v1 ("no reward").
public sealed record LocalFortSettings(string Revision,double TroopFactor,bool RewardsEnabled,int DisplayPicks,bool KillExp,int NearCastleTiles=0)
{
    public static readonly LocalFortSettings Default=new("local-fort-v1",1.0,true,2,true);
    public static LocalFortSettings? Current {get;}=Load(Environment.GetEnvironmentVariable("ROK_LOCAL_GAME_RULES"));
    public static LocalFortSettings? Load(string? path)
    {
        if(string.IsNullOrWhiteSpace(path))return null;
        using var doc=JsonDocument.Parse(File.ReadAllBytes(path));
        return Parse(doc.RootElement);
    }
    public static LocalFortSettings? Parse(JsonElement root)
    {
        if(!root.TryGetProperty("pvp",out var p) || !p.TryGetProperty("rally",out var ra) || !ra.TryGetProperty("forts",out var fo) || fo.ValueKind!=JsonValueKind.Object)return null;
        static T Get<T>(JsonElement s,string name,T fallback,Func<JsonElement,T> read)=>s.ValueKind==JsonValueKind.Object && s.TryGetProperty(name,out var v)?read(v):fallback;
        var rw=fo.TryGetProperty("rewards",out var r)?r:default;
        var s=new LocalFortSettings(Get(fo,"revision","local-fort-v1",v=>v.GetString()??"local-fort-v1"),Get(fo,"troopFactor",1d,v=>v.GetDouble()),
            Get(rw,"enabled",true,v=>v.GetBoolean()),Get(rw,"displayPicks",2,v=>v.GetInt32()),Get(rw,"killExp",true,v=>v.GetBoolean()),Get(fo,"nearCastleTiles",0,v=>v.GetInt32()));
        if(!s.Revision.StartsWith("local-fort-",StringComparison.Ordinal) || !double.IsFinite(s.TroopFactor) || s.TroopFactor is <=0 or >1 || s.DisplayPicks is <0 or >20 || s.NearCastleTiles is <0 or >100)
            throw new InvalidDataException("Invalid local fort rules");
        return s;
    }
    // Scaled garrison (explicit test aid when troopFactor < 1), at least one unit per original row.
    public long Units(long original)=>TroopFactor>=1?original:Math.Max(1,(long)Math.Round(original*TroopFactor,MidpointRounding.AwayFromZero));
}

public sealed partial class LocalMarchService
{
    public const string FortRewardSource="local-fort";
    public const string FortSchemaSql="""
        ALTER TABLE local_pvp_battles ADD COLUMN IF NOT EXISTS fort_reward_state text NOT NULL DEFAULT 'none';
        ALTER TABLE local_pvp_battles ADD COLUMN IF NOT EXISTS fort_rewards jsonb NOT NULL DEFAULT '{}';
        CREATE INDEX IF NOT EXISTS local_pvp_battles_fort_reward ON local_pvp_battles(id) WHERE fort_reward_state='pending';
        """;
    private static LocalFortSettings FortRules=>LocalFortSettings.Current??LocalFortSettings.Default;

    // In EndFort (same transaction): a won fort battle owes every participant its reward.
    private void MarkFortReward(NpgsqlConnection db,NpgsqlTransaction tx,LocalPvpBattle battle,long now)
    {
        if(!FortRules.RewardsEnabled || _combatRewards is null && _commanders is null)return;
        Exec(db,tx,"UPDATE local_pvp_battles SET fort_reward_state='pending',updated_ms=$2 WHERE id=$1",battle.Id,now);
    }
    private bool FortRewardPending(long battle)=>Read(db=>Scalar(db,null,"SELECT fort_reward_state='pending' FROM local_pvp_battles WHERE id=$1",battle) is true);

    // Display list (rewards_Rewards of the fort row) picks, deterministic per battle and participant.
    public LocalLoot[] FortLoot(LocalFortRow row,long battle,long character)
    {
        if(Pvp is null || !P.FortDisplay.TryGetValue(row.Display,out var list) || list.Length==0 || FortRules.DisplayPicks==0)return [];
        var state=unchecked((ulong)battle*0x9E3779B97F4A7C15UL^(ulong)character*0xBF58476D1CE4E5B9UL^(ulong)row.Id);
        ulong Next(){var z=state+=0x9E3779B97F4A7C15UL;z=(z^(z>>30))*0xBF58476D1CE4E5B9UL;z=(z^(z>>27))*0x94D049BB133111EBUL;return z^(z>>31);}
        var pool=list.ToList();var loot=new List<LocalLoot>();
        for(var i=0;i<FortRules.DisplayPicks && pool.Count>0;i++){var at=(int)(Next()%(ulong)pool.Count);loot.Add(pool[at]);pool.RemoveAt(at);}
        return loot.Where(l=>_combatRewards?.Admitted(l)??false).GroupBy(l=>(l.Type,l.SubType)).Select(g=>new LocalLoot(g.Key.Type,g.Key.SubType,g.Sum(l=>l.Value)))
            .OrderBy(l=>l.Type).ThenBy(l=>l.SubType).ToArray();
    }

    // After the commit: per participant (rally members with a march) loot through LocalRewardGranter
    // (source local-fort, key fort:<battle>:<character>) and KillExp for its commanders, each exactly once.
    public int SettleFortRewards()
    {
        if(Pvp is null)return 0;
        var pending=Read(db=>PvpBattles(db,null,"fort_reward_state='pending' ORDER BY id LIMIT 20"));
        var done=0;
        foreach(var b in pending)
        {
            try
            {
                var npc=b.Def.FirstOrDefault(s=>s.Kind=="npc");
                var row=npc is null?null:P.FortByRowId(npc.Row);
                var result=new JsonObject();
                foreach(var member in b.Atk.Where(s=>s.Kind=="march" && s.Character>0 && s.Account>0).GroupBy(s=>s.Character))
                {
                    var side=member.First();var character=member.Key;
                    var granted=new JsonArray();long exp=0;
                    if(row is not null && _combatRewards is not null)
                    {
                        var loot=FortLoot(row,b.Id,character);
                        var reward=loot.Length==0?new LocalRewardResult(true,"empty",[],0,false):
                            _combatRewards.Grant(side.Account,character,FortRewardSource,"fort:"+Key(b.Id)+":"+Key(character),loot,meta:new{battle=b.Id,fort=b.TargetId,row=row.Id,rule=FortRules.Revision});
                        if(reward.Success)foreach(var l in loot)granted.Add(new JsonObject{["Type"]=l.Type,["SubType"]=l.SubType,["Value"]=l.Value});
                        else _logger?.LogWarning("Fort reward not granted: {Reason}",reward.Reason);
                    }
                    if(row is not null && FortRules.KillExp && _commanders is not null && row.KillExp>0)
                    {
                        var key="local-fort-exp-"+Key(b.Id)+"-"+Key(character);
                        var heroes=member.SelectMany(s=>new[]{s.HeroId,s.HeroId2}).Where(h=>h>0).Distinct().ToArray();
                        var known=Read(db=>Scalar(db,null,"SELECT to_regclass('local_commander_ops') IS NOT NULL") is true &&
                            Scalar(db,null,"SELECT EXISTS(SELECT 1 FROM local_commander_ops WHERE character_id=$1 AND operation_key=$2)",character,key) is true);
                        if(heroes.Length>0)
                        {
                            try{if(!known)_commanders.GrantKillExperience(side.Account,character,key,heroes,row.KillExp);exp=row.KillExp;}
                            catch(LocalCommanderDeniedException e){_logger?.LogInformation("Fort kill experience skipped: {Reason}",e.Message);}
                        }
                        result[Key(character)]=new JsonObject{["loot"]=granted,["exp"]=exp,["heroes"]=new JsonArray(heroes.Select(h=>(JsonNode)h).ToArray()),["march"]=side.March};
                    }
                    else result[Key(character)]=new JsonObject{["loot"]=granted,["exp"]=0,["heroes"]=new JsonArray(),["march"]=side.March};
                }
                Run(db=>
                {
                    using var tx=db.BeginTransaction();
                    if(Exec(db,tx,"UPDATE local_pvp_battles SET fort_reward_state='granted',fort_rewards=$2::jsonb,updated_ms=$3 WHERE id=$1 AND fort_reward_state='pending'",
                        b.Id,result.ToJsonString(),NowMs)==1)
                        foreach(var (c,v) in result)RawEvent(db,tx,long.Parse(c,CultureInfo.InvariantCulture),v!["march"]!.GetValue<long>(),"fort-reward:"+Key(b.Id),NowMs);
                    tx.Commit();return 0;
                });
                done++;
            }
            catch(Exception e) when(e is NpgsqlException or InvalidDataException or ArgumentException or InvalidOperationException or KeyNotFoundException or UnauthorizedAccessException)
            {_logger?.LogWarning("Fort reward retained for retry: {Error} {Reason}",e.GetType().Name,e.Message);}
        }
        return done;
    }
    // Granted reward of one participant: (loot, commander experience); null before the grant.
    public (LocalLoot[] Loot,long Exp)? FortReward(long battle,long character)=>Read(db=>
    {
        if(Scalar(db,null,"SELECT fort_rewards::text FROM local_pvp_battles WHERE id=$1 AND fort_reward_state='granted'",battle) is not string json)return ((LocalLoot[],long)?)null;
        if(JsonNode.Parse(json)?[Key(character)] is not JsonObject mine)return (Array.Empty<LocalLoot>(),0L);
        var loot=mine["loot"]!.AsArray().Select(n=>new LocalLoot(n!["Type"]!.GetValue<int>(),n["SubType"]!.GetValue<int>(),n["Value"]!.GetValue<long>())).ToArray();
        return (loot,mine["exp"]!.GetValue<long>());
    });
    // Owner push: the original barbarian kill reward popup (WorldMapHandler 471/472) and commander updates.
    public byte[] FortOwnerFrames(long character,IReadOnlyList<LocalMarchEvent> events)
    {
        if(Pvp is null)return [];
        using var output=new MemoryStream();
        foreach(var kind in events.Select(e=>e.Kind).Where(k=>k.StartsWith("fort-reward:",StringComparison.Ordinal)).Distinct())
        {
            if(!long.TryParse(kind[12..],NumberStyles.None,CultureInfo.InvariantCulture,out var id) || FortReward(id,character) is not { } mine)continue;
            var battle=Read(db=>PvpBattles(db,null,"id=$1",id).SingleOrDefault());
            if(battle is null)continue;
            var row=battle.Def.FirstOrDefault(s=>s.Kind=="npc") is { } npc?P.FortByRowId(npc.Row):null;
            if(mine.Loot.Length>0)
                output.Write(_protocol.Frame("ApiBarKillRewardNtf",new Dictionary<string,object?>
                {
                    ["CharId"]=battle.TargetId,["CfgId"]=row?.Id??0,["Pos"]=Pos(battle.TargetX,battle.TargetY),
                    ["Loots"]=mine.Loot.Select(l=>(object)new Dictionary<string,object?>{["Type"]=l.Type,["SubType"]=l.SubType,["Value"]=l.Value}).ToArray(),
                    ["ExtraLoots"]=Array.Empty<object>(),["WarShopRes"]=Array.Empty<object>()
                }));
            if(mine.Exp>0 && _commanders is { } commanders)
            {
                var heroes=battle.Atk.Where(s=>s.Character==character).SelectMany(s=>new[]{s.HeroId,s.HeroId2}).Where(h=>h>0).Distinct();
                foreach(var doc in OverlayHeroes(character,heroes))output.Write(_protocol.Frame("ApiHeroUpdateNtf",commanders.HeroFields(doc)));
            }
        }
        return output.ToArray();
    }
    // Client coordinates: UIHelper.RealToShowPos (proto 143) shows floor(world / 6 + 0.5) ("X:578 Y:878" = world 3465/5265).
    public const double ClientTile=6;
    public static int ClientCoordinate(double world)=>(int)Math.Floor(world/ClientTile+0.5);
    private void LogFort(string what,long id,int level,double x,double y,string origin)=>
        _logger?.LogInformation("Barbarian fort {Id} level {Level} {What} at client X:{ClientX} Y:{ClientY} (world {X},{Y}, origin {Origin})",
            id,level,what,ClientCoordinate(x),ClientCoordinate(y),x,y,origin);
    // Test option pvp.rally.forts.nearCastleTiles = N > 0: every castle keeps one live level 1 fort exactly N client
    // tiles (N x 6 world units) beside it - first free of east, south, west, north (no other map object closer than
    // 3 world units, inside the world) - so it is on screen without dragging. Ignores the regular distance rules.
    private int EnsureNearCastleForts(NpgsqlConnection db,NpgsqlTransaction tx,long now)
    {
        var tiles=FortRules.NearCastleTiles;
        if(tiles<=0 || !P.Forts.ContainsKey(1))return 0;
        var distance=tiles*ClientTile;var changes=0;
        foreach(var castle in WorldObjectRegistry.All(db,tx,WorldObjectKind.Castle))
        {
            var near=Forts(db,tx,"removed_ms IS NULL AND origin LIKE 'near-castle:%'")
                .Any(f=>WorldCastlePlacement.Distance(f.X,f.Y,castle.X,castle.Y)<=distance+ClientTile);
            if(near)continue;
            var home=WorldCastlePlacement.OnHomeMap(db,tx,castle);
            foreach(var (dx,dy) in new[]{(1,0),(0,-1),(-1,0),(0,1)})
            {
                var x=castle.X+dx*distance;var y=castle.Y+dy*distance;
                if(!WorldGrid.Inside(x,y))continue;
                if(home && !World.Config.Placement.ObjectTerrainClear(x,y,WorldTerrainObject.Fort))continue; // local-world-terrain-npc-v1
                if(WorldObjectRegistry.Query(db,tx,WorldRect.Around(x,y,3)).Any(o=>WorldCastlePlacement.Distance(o.X,o.Y,x,y)<3))continue;
                SpawnFort(db,tx,"near-castle:"+Key(castle.CharId),x,y,1,now);changes++;break;
            }
        }
        return changes;
    }
    // EnterWorldMapAck.BarfortLevelMax (WorldMgr proto 38 -> RssSearchHandler.SetMaxLevel): the map search shows
    // its barbarian fort tab only when this is > 0 (UIObjectMapUISearchPopUp proto 8, GetMaxLevel(NpcBarFort)).
    public int BarfortLevelMax=>Pvp is {Settings.FortsEnabled:true} && P.Forts.Count>0?P.Forts.Keys.Max():0;
}