using System.Globalization;
using Npgsql;

public sealed record LocalAchievementState(int Id,long CurrentParam,long CompletedMs,bool RewardClaimed);
public sealed record LocalGreatState(int Id,int[] CompletedSubs,long CompletedMs,bool Claimed);
public sealed record LocalAchievementView(IReadOnlyDictionary<int,LocalAchievementState> List,int[] OpenedRewards,int[] Wall,
    LocalGreatState[] Greats,IReadOnlyDictionary<int,long> Scores)
{
    public bool CanClaim(LocalProgressCatalog catalog)=>
        List.Values.Any(a=>a.CompletedMs>0 && !a.RewardClaimed && catalog.Achievements[a.Id].NewerReward!=0) ||
        catalog.ScoreRewards.Values.Any(r=>!OpenedRewards.Contains(r.Id) && Scores.GetValueOrDefault(r.Type)>=r.Score) ||
        Greats.Any(g=>g.CompletedMs>0 && !g.Claimed);
}

// local-achievements-v1: progress of achievement_Achievement rows from state
// queries and the progress journal. Completion is sticky: the first observation
// of CurrentParam >= Require stores CompletedTime (ms, client multiplies by 0.001).
public sealed partial class LocalProgressStore
{
    public const int ShowcaseMax=5; // AchievementData.Showcase_MAX

    // Null = condition type not tracked by this server (shown as 0 by the client).
    public long? AchievementParam(LocalProgressCatalog.Achievement a,LocalProgressFacts f,Func<string,int?,long> sum)
    {
        static IEnumerable<long> List(string text)=>text.Split(';',StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries)
            .Select(x=>long.TryParse(x,NumberStyles.Integer,CultureInfo.InvariantCulture,out var v)?v:0).Where(v=>v>0);
        var hero=a.ConditionType==18?List(a.Param3).FirstOrDefault():0;
        return a.ConditionType switch
        {
            2=>f.Technique(a.Param1),                                               // technology type Param1 level
            3=>f.Troops,                                                            // total units
            4=>f.MaxLevel(a.Param1),                                                // building type Param1 level
            5=>sum(LocalProgressKinds.CollectResource,null),                        // collected in city
            6=>sum(LocalProgressKinds.GatherResource,null),                         // gathered on the map
            7=>f.Count(a.Param1,a.Param2),                                          // N buildings of type >= level
            8=>f.Power?.Total,9=>f.Power?.BuildingPower,10=>f.Power?.TechniquePower,11=>f.Power?.TroopPower,12=>f.Power?.HeroPower,
            14=>List(a.Param3).Any(t=>f.Technique(t/100)>=t%100)?1:0,               // any listed technique type*100+level
            16=>a.Param1==1?sum(LocalProgressKinds.SpeedupSeconds,1):sum(LocalProgressKinds.SpeedupSeconds,null),
            18=>f.Heroes.TryGetValue((int)hero,out var h)?h.SkillLevels.GetValueOrDefault((int)a.Param1):0,
            19=>f.Heroes.ContainsKey((int)a.Param1)?1:0,
            20=>f.Heroes.Values.Count(x=>x.Star>=a.Param1),
            21=>f.Heroes.Values.Count(x=>Catalog.HeroRarity.GetValueOrDefault(x.HeroId)==a.Param1),
            22=>f.Heroes.Values.Count(x=>x.Level>=a.Param1),
            24=>List(a.Param3).Select(t=>(long)f.MaxLevel(t)).DefaultIfEmpty(0).Min(),
            39=>sum(LocalProgressKinds.HealUnits,null),
            40=>sum(LocalProgressKinds.KillUnits,null),
            1=>sum(LocalProgressKinds.BarbarianKill,1),
            43=>sum(LocalProgressKinds.Scout,null),
            46=>sum(LocalProgressKinds.TavernChest,null),
            48=>sum(LocalProgressKinds.VisitVillage,null),                          // local-world-discovery-v1
            49=>sum(LocalProgressKinds.InvestigateCave,null),
            47=>f.Count(a.Param1),                                                  // N decorations/buildings of type
            61=>sum(LocalProgressKinds.Teleport,null),
            133=>sum(LocalProgressKinds.LoginDay,null),
            _=>null
        };
    }

    public LocalAchievementView Achievements(long account,long character)
    {
        Journal.Import(character);
        var power=Power(account,character);
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();
        Owned(db,tx,account,character);
        var facts=LocalProgressFacts.Read(db,tx,character,power);
        var now=NowMs;
        var completed=new Dictionary<int,long>();
        using(var c=Cmd(db,tx,"SELECT achievement_id,completed_ms FROM local_achievement_v1_completed WHERE character_id=$1",character))
        using(var r=c.ExecuteReader())while(r.Read())completed[r.GetInt32(0)]=r.GetInt64(1);
        var sums=new Dictionary<(string,int?),long>();
        long Sum(string kind,int? sub)
        {
            if(!sums.TryGetValue((kind,sub),out var v))sums[(kind,sub)]=v=Journal.Sum(db,tx,character,kind,sub);
            return v;
        }
        var list=new Dictionary<int,LocalAchievementState>();
        var claimed=ClaimKeys(db,tx,character,"achieve:");
        foreach(var a in Catalog.Achievements.Values.OrderBy(a=>a.Id))
        {
            var param=AchievementParam(a,facts,Sum);
            if(param is long p && p>=a.Require && !completed.ContainsKey(a.Id))
            {
                Exec(db,tx,"INSERT INTO local_achievement_v1_completed(character_id,achievement_id,completed_ms) VALUES($1,$2,$3) ON CONFLICT DO NOTHING",character,a.Id,now);
                completed[a.Id]=now;
            }
            var done=completed.GetValueOrDefault(a.Id);
            if((param??0)>0 || done>0)
                list[a.Id]=new(a.Id,Math.Max(param??0,done>0?a.Require:0),done,claimed.Contains("achieve:"+Text(a.Id)));
        }
        var scores=list.Values.Where(x=>x.CompletedMs>0).GroupBy(x=>Catalog.Achievements[x.Id].Type)
            .ToDictionary(g=>g.Key,g=>g.Sum(x=>Catalog.Achievements[x.Id].Score));
        scores[0]=scores.Values.Sum();
        var opened=ClaimKeys(db,tx,character,"score:").Select(k=>int.Parse(k[6..],CultureInfo.InvariantCulture)).Order().ToArray();
        var greatClaims=ClaimKeys(db,tx,character,"great:");
        var greats=Catalog.Greats.Values.OrderBy(g=>g.Id).Select(g=>
        {
            var subs=g.Subs.Where(s=>completed.ContainsKey(s)).ToArray();
            var done=subs.Length==g.Subs.Length && subs.Length>0?subs.Max(s=>completed[s]):0;
            return new LocalGreatState(g.Id,subs,done,greatClaims.Contains("great:"+Text(g.Id)));
        }).Where(g=>g.CompletedSubs.Length>0).ToArray();
        var wall=new List<int>();
        using(var c=Cmd(db,tx,"SELECT achievement_id FROM local_achievement_v1_wall WHERE character_id=$1 ORDER BY added_ms,achievement_id",character))
        using(var r=c.ExecuteReader())while(r.Read())wall.Add(r.GetInt32(0));
        tx.Commit();
        return new(list,opened,wall.ToArray(),greats,scores);
    }

    // API9113 (per achievement NewerReward), API9103 (score chest), API9112 (great achievement).
    public LocalProgressGrant ClaimAchievement(long account,long character,string kind,int id,bool itemsDeliverable)
    {
        var view=Achievements(account,character);
        return Grant(account,character,itemsDeliverable,(db,tx)=>
        {
            switch(kind)
            {
                case "achieve":
                    if(!Catalog.Achievements.TryGetValue(id,out var a))return("unknown-achievement",[]);
                    if(view.List.GetValueOrDefault(id) is not {CompletedMs:>0})return("not-completed",[]);
                    return(null,[new("achieve:"+Text(id),Catalog.Reward(a.NewerReward))]);
                case "score":
                    if(!Catalog.ScoreRewards.TryGetValue(id,out var s))return("unknown-score-reward",[]);
                    if(view.Scores.GetValueOrDefault(s.Type)<s.Score)return("score-too-low",[]);
                    return(null,[new("score:"+Text(id),Catalog.Reward(s.RewardId))]);
                case "great":
                    if(!Catalog.Greats.TryGetValue(id,out var g))return("unknown-great-achievement",[]);
                    if(view.Greats.FirstOrDefault(x=>x.Id==id) is not {CompletedMs:>0})return("not-completed",[]);
                    return(null,[new("great:"+Text(id),Catalog.Reward(g.RewardId))]);
                default:throw new ArgumentException("Unknown achievement claim kind");
            }
        });
    }

    // Showcase wall (API9109/9110): completed achievements only, at most five.
    public (int Code,int[] Wall) ChangeWall(long account,long character,int id,bool add)
    {
        var view=Achievements(account,character);
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();
        Owned(db,tx,account,character);
        if(add)
        {
            if(view.List.GetValueOrDefault(id) is not {CompletedMs:>0})return(Forbidden,view.Wall);
            var count=(long)Scalar(db,tx,"SELECT count(*) FROM local_achievement_v1_wall WHERE character_id=$1",character)!;
            if(count>=ShowcaseMax && !view.Wall.Contains(id))return(Forbidden,view.Wall);
            Exec(db,tx,"INSERT INTO local_achievement_v1_wall(character_id,achievement_id,added_ms) VALUES($1,$2,$3) ON CONFLICT DO NOTHING",character,id,NowMs);
        }
        else Exec(db,tx,"DELETE FROM local_achievement_v1_wall WHERE character_id=$1 AND achievement_id=$2",character,id);
        var wall=new List<int>();
        using(var c=Cmd(db,tx,"SELECT achievement_id FROM local_achievement_v1_wall WHERE character_id=$1 ORDER BY added_ms,achievement_id",character))
        using(var r=c.ExecuteReader())while(r.Read())wall.Add(r.GetInt32(0));
        tx.Commit();
        return(Ok,wall.ToArray());
    }

    // Another player's profile (API9105): only stored data, no evaluation.
    public (int[] Wall,(int Type,long Count)[] Types)? PublicAchievements(long character)
    {
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();
        if(Scalar(db,tx,"SELECT id FROM characters WHERE id=$1",character) is not long)return null;
        var wall=new List<int>();var done=new List<int>();
        using(var c=Cmd(db,tx,"SELECT achievement_id FROM local_achievement_v1_wall WHERE character_id=$1 ORDER BY added_ms,achievement_id",character))
        using(var r=c.ExecuteReader())while(r.Read())wall.Add(r.GetInt32(0));
        using(var c=Cmd(db,tx,"SELECT achievement_id FROM local_achievement_v1_completed WHERE character_id=$1",character))
        using(var r=c.ExecuteReader())while(r.Read())done.Add(r.GetInt32(0));
        tx.Commit();
        var types=done.Where(Catalog.Achievements.ContainsKey).GroupBy(i=>Catalog.Achievements[i].Type).OrderBy(g=>g.Key).Select(g=>(g.Key,(long)g.Count())).ToArray();
        return(wall.ToArray(),types);
    }
}
