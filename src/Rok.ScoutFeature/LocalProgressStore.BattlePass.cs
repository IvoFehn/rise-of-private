using System.Globalization;
using Npgsql;

public sealed record LocalPassTask(int TaskId,int TaskType,int GroupId,long Status,long Progress,long Require,long Score);
public sealed record LocalPassLevel(int Level,LocalProgressLoot? Free,LocalProgressLoot[] Pay,bool FreeGet,bool PayGet);
public sealed record LocalPassView(int SeasonId,long StartMs,long EndMs,int PayType,long Exp,int Level,long LevelExp,
    LocalPassTask[] Week,LocalPassTask[] Season,LocalPassLevel[] Levels,int DailyStatus,string Day);

// local-battle-pass-v1. Season, week unlocks, task progress, experience and level
// rewards are derived from stored claims, the progress journal, the fake payment
// purchase rows (local-fake-payment-v1) and current state; only claims are written.
public sealed partial class LocalProgressStore
{
    public const int TaskWeek=1,TaskSeason=2;                         // BattlePassData.MissionType*
    public const long Finished=-1,Claimed=-2,Locked=-3;              // EventData.TaskState
    public const int PayFree=1,PayNormal=2,PayHigh=3;                 // BattlePassData.PayType*
    public const int DailyNone=0,DailyFinished=1,DailyClaimed=2;      // BattlePassData.DailyStatus*

    private LocalBattlePassSettings Pass=>Rules.BattlePass??throw new InvalidOperationException("Battle pass disabled");
    private long LvExp=>Catalog.Const("Lv_experience");
    private int Top=>(int)Catalog.Const("Top_level");
    public IEnumerable<int> WeekTaskIds(int week)=>Pass.Classifies.Select(c=>Pass.WeekTiers[week-1]*1000+c).Where(Catalog.WeekQuests.ContainsKey);

    // Condition types of BattlePassData.ConditionDefined; untracked ones stay 0.
    private long PassProgress(LocalProgressCatalog.PassTask t,Func<string,int?,long> sum,long powerGain)=>t.ConditionType switch
    {
        1=>sum(LocalProgressKinds.BarbarianKill,(int)t.Param1),
        10=>sum(LocalProgressKinds.TrainUnits,t.Param1==0?null:(int)t.Param1),
        16=>sum(LocalProgressKinds.TavernChest,(int)t.Param1),
        30=>sum(LocalProgressKinds.HealUnits,null),
        43=>sum(LocalProgressKinds.SpeedupSeconds,null)/60,
        47=>powerGain,
        49=>sum(LocalProgressKinds.CommanderRecruit,(int)t.Param1),
        51=>sum(LocalProgressKinds.LoginDay,null),
        52=>sum(LocalProgressKinds.DailyActivity,null),
        53=>(t.Param1 is 0 or 1?sum(LocalProgressKinds.CollectResource,t.Param2==0?null:(int)t.Param2):0)+
            (t.Param1 is 0 or 2?sum(LocalProgressKinds.GatherResource,t.Param2==0?null:(int)t.Param2):0),
        _=>0
    };

    public LocalPassView? BattlePass(long account,long character)
    {
        var now=NowMs;
        if(Pass.Season(now) is not { } season)return null;
        Journal.Import(character);
        var power=Power(account,character)?.Total;
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();
        Owned(db,tx,account,character);
        var view=PassView(db,tx,character,season,now,power);
        tx.Commit();
        return view;
    }
    private LocalPassView PassView(NpgsqlConnection db,NpgsqlTransaction tx,long character,(int SeasonId,long Start,long End) season,long now,long? power)
    {
        var prefix="bp:"+Text(season.SeasonId)+":";
        var claims=new Dictionary<string,long>(StringComparer.Ordinal);
        using(var c=Cmd(db,tx,"SELECT claim_key,exp FROM local_progress_v1_claims WHERE character_id=$1 AND starts_with(claim_key,$2)",character,prefix))
        using(var r=c.ExecuteReader())while(r.Read())claims[r.GetString(0)]=r.GetInt64(1);
        var payType=PayFree;
        if(Scalar(db,tx,"SELECT to_regclass('public.local_fake_payment_v1_purchases') IS NOT NULL") is true)
            using(var c=Cmd(db,tx,"SELECT package_id FROM local_fake_payment_v1_purchases WHERE character_id=$1 AND created_ms>=$2 AND created_ms<$3",character,season.Start,season.End))
            using(var r=c.ExecuteReader())
                while(r.Read())payType=Math.Max(payType,Pass.PayPackages.GetValueOrDefault(r.GetInt32(0),PayFree));
        var exp=claims.Values.Sum();
        if(payType==PayHigh && Pass.HighPassBonusLevels)exp=checked(exp+Catalog.Const("High_pass_add_level")*LvExp);
        var level=(int)Math.Min(Top,1+exp/LvExp);
        var levelExp=level>=Top?Math.Min(LvExp,exp-(Top-1)*LvExp):exp%LvExp;
        var sums=new Dictionary<(string,int?,long),long>();
        Func<string,int?,long> Window(long from)=>(kind,sub)=>
        {
            if(!sums.TryGetValue((kind,sub,from),out var v))sums[(kind,sub,from)]=v=Journal.Sum(db,tx,character,kind,sub,from,season.End);
            return v;
        };
        LocalPassTask Task(LocalProgressCatalog.PassTask t,int type,int group,long from,bool unlocked,long powerGain)
        {
            var key=prefix+"task:"+Text(type)+":"+Text(group)+":"+Text(t.Id);
            var progress=unlocked?PassProgress(t,Window(from),powerGain):0;
            var status=!unlocked?Locked:claims.ContainsKey(key)?Claimed:progress>=t.Require?Finished:progress;
            return new(t.Id,type,group,status,progress,t.Require,t.Score);
        }
        var weeks=new List<LocalPassTask>();
        for(var week=1;week<=Pass.Weeks;week++)
        {
            var from=season.Start+(week-1)*LocalBattlePassSettings.WeekMs;
            var unlocked=now>=from;
            long gain=0;
            if(unlocked && power is long current)
            {
                // Own rule: "increase power" counts from the first observation in that week.
                Exec(db,tx,"INSERT INTO local_battle_pass_v1_weeks(character_id,season_id,week,power_base,created_ms) VALUES($1,$2,$3,$4,$5) ON CONFLICT DO NOTHING",
                    character,season.SeasonId,week,current,now);
                gain=Math.Max(0,current-(long)Scalar(db,tx,"SELECT power_base FROM local_battle_pass_v1_weeks WHERE character_id=$1 AND season_id=$2 AND week=$3",character,season.SeasonId,week)!);
            }
            weeks.AddRange(WeekTaskIds(week).Select(id=>Task(Catalog.WeekQuests[id],TaskWeek,week,from,unlocked,gain)));
        }
        var seasonTasks=Catalog.SeasonQuests.Values.OrderBy(t=>t.Id).Select(t=>Task(t,TaskSeason,0,season.Start,true,0)).ToArray();
        var levels=Pass.Ladder.Where(l=>l.Level<=Top).Select(l=>new LocalPassLevel(l.Level,l.Free,l.Pay,
            claims.ContainsKey(prefix+"free:"+Text(l.Level)),claims.ContainsKey(prefix+"pay:"+Text(l.Level)))).ToArray();
        var day=DateTimeOffset.FromUnixTimeMilliseconds(now).ToString("yyyyMMdd",CultureInfo.InvariantCulture);
        var daily=!Pass.DailyExp?DailyNone:claims.ContainsKey(prefix+"daily:"+day)?DailyClaimed:DailyFinished;
        return new(season.SeasonId,season.Start,season.End,payType,exp,level,levelExp,weeks.ToArray(),seasonTasks,levels,daily,day);
    }

    private LocalProgressGrant PassGrant(long account,long character,bool itemsDeliverable,Func<LocalPassView,string,(string?,LocalProgressClaimEntry[])> build)
    {
        var now=NowMs;
        if(Pass.Season(now) is not { } season)return LocalProgressGrant.Deny("no-season");
        Journal.Import(character);
        var power=Power(account,character)?.Total;
        return Grant(account,character,itemsDeliverable,(db,tx)=>build(PassView(db,tx,character,season,now,power),"bp:"+Text(season.SeasonId)+":"));
    }

    // API9804: experience of a finished task (Score, plus Extra_add_exp with a paid pass).
    public LocalProgressGrant ClaimPassTask(long account,long character,int taskType,int taskId,int groupId)=>
        PassGrant(account,character,true,(view,prefix)=>
        {
            var task=(taskType==TaskSeason?view.Season:view.Week).FirstOrDefault(t=>t.TaskId==taskId && (taskType==TaskSeason || t.GroupId==groupId));
            if(task is null)return("unknown-task",[]);
            if(task.Status!=Finished)return(task.Status==Claimed?"already-claimed":"not-finished",[]);
            var extra=Pass.PaidTaskBonus && view.PayType>=PayNormal?Catalog.Const("Extra_add_exp"):0;
            return(null,[new(prefix+"task:"+Text(task.TaskType)+":"+Text(task.GroupId)+":"+Text(task.TaskId),[],checked(task.Score+extra))]);
        });

    // API9802: Level 0 claims every reachable level; RewardType 0 all, 1 free, 2 pay.
    public LocalProgressGrant ClaimPassLevels(long account,long character,int level,int rewardType,bool itemsDeliverable)=>
        PassGrant(account,character,itemsDeliverable,(view,prefix)=>
        {
            if(rewardType is <0 or >2 || level<0 || level>view.Level)return("level-not-reached",[]);
            var entries=new List<LocalProgressClaimEntry>();
            foreach(var l in view.Levels.Where(l=>level==0?l.Level<=view.Level:l.Level==level))
            {
                if(rewardType!=2 && !l.FreeGet && l.Free is not null)entries.Add(new(prefix+"free:"+Text(l.Level),[l.Free]));
                if(rewardType!=1 && !l.PayGet && view.PayType>=PayNormal && l.Pay.Length>0)entries.Add(new(prefix+"pay:"+Text(l.Level),l.Pay));
            }
            return entries.Count==0?("nothing-to-claim",[]):(null,entries.ToArray());
        });

    // API9807: own rule, once per UTC day without a daily activity requirement.
    public LocalProgressGrant ClaimPassDaily(long account,long character)=>
        PassGrant(account,character,true,(view,prefix)=>view.DailyStatus!=DailyFinished?("daily-not-claimable",[]):
            (null,[new(prefix+"daily:"+view.Day,[],Catalog.Const("Daily_experience"))]));

    // API9806: own rule, buy `levels` levels for Buy_level_cost gems each.
    public LocalProgressGrant BuyPassLevels(long account,long character,int levels)=>
        PassGrant(account,character,true,(view,prefix)=>
        {
            if(!Pass.BuyLevels)return("buy-levels-disabled",[]);
            if(levels<1 || view.Level+levels>Top)return("level-out-of-range",[]);
            return(null,[new(prefix+"buy:"+Guid.NewGuid().ToString("N"),[],checked(levels*LvExp),checked(levels*Catalog.Const("Buy_level_cost")))]);
        });
}
