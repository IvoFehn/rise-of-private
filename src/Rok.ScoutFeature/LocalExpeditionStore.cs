using System.Globalization;
using Npgsql;

// Durable state of local-expedition-v1 (docs/local-rules/expedition.md). Additive tables only; rewards, gems and items are
// booked through the shared LocalRewardGranter (source "local-expedition"); Expedition medals (ResType Emblem 7) are an own
// balance in local_expedition_v1_players, changed in the same transaction as the ledger row.
public static class LocalExpeditionService{public static LocalExpeditionStore? Current{get;set;}}
public sealed record LocalExpeditionStageState(int CfgId,int Star,int RewardStar,int Wins,long FirstMs,int BestSeconds);
public sealed record LocalExpeditionFinish(bool Success,string Reason,bool First,int Star,int RewardStar,LocalLoot[] FirstLoots,LocalLoot[] Loots,
    long Emblems,LocalRewardResource[] Resources,long ItemEventId);
public sealed record LocalExpeditionClaim(bool Success,string Reason,LocalLoot[] Loots,long Emblems,LocalRewardResource[] Resources,long ItemEventId,int[] Claimed);
public sealed record LocalExpeditionShopState(int Day,int Refreshes,IReadOnlyList<(LocalExpeditionShopItem Item,int Bought)> Items);
public sealed record LocalExpeditionShopResult(bool Success,string Reason,int Code,long Emblems,LocalRewardResource[] Resources,long ItemEventId);

public sealed class LocalExpeditionStore : IDisposable
{
    public const string Source="local-expedition";
    private readonly NpgsqlDataSource _data;
    private readonly TimeProvider _clock;
    public LocalExpeditionRules Rules {get;}
    public LocalRewardGranter Rewards {get;}
    public long NowMs=>_clock.GetUtcNow().ToUnixTimeMilliseconds();
    public int Day=>(int)(NowMs/86_400_000);

    public LocalExpeditionStore(string connection,LocalExpeditionRules rules,LocalRewardGranter rewards,TimeProvider? clock=null)
    {
        _data=NpgsqlDataSource.Create(connection);Rules=rules;Rewards=rewards;_clock=clock??TimeProvider.System;
    }
    public void Dispose()=>_data.Dispose();

    public void Initialize()
    {
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();
        Exec(db,tx,"SELECT pg_advisory_xact_lock(726519140)");
        Exec(db,tx,"""
            CREATE TABLE IF NOT EXISTS local_expedition_v1_stages(
             character_id bigint NOT NULL,cfg_id integer NOT NULL,star integer NOT NULL CHECK(star BETWEEN 0 AND 3),
             reward_star integer NOT NULL DEFAULT 0 CHECK(reward_star BETWEEN 0 AND 3),wins integer NOT NULL DEFAULT 0,
             first_ms bigint NOT NULL,best_seconds integer NOT NULL DEFAULT 0,updated_ms bigint NOT NULL,
             PRIMARY KEY(character_id,cfg_id));
            CREATE TABLE IF NOT EXISTS local_expedition_v1_players(
             character_id bigint PRIMARY KEY,emblems bigint NOT NULL DEFAULT 0 CHECK(emblems>=0),
             shop_day integer NOT NULL DEFAULT 0,shop_refresh integer NOT NULL DEFAULT 0,updated_ms bigint NOT NULL);
            CREATE TABLE IF NOT EXISTS local_expedition_v1_shop(
             character_id bigint NOT NULL,day integer NOT NULL,pool_id integer NOT NULL,bought integer NOT NULL CHECK(bought>=0),
             PRIMARY KEY(character_id,day,pool_id));
            """);
        tx.Commit();
    }

    public IReadOnlyList<LocalExpeditionStageState> Stages(long character)
    {
        using var db=_data.OpenConnection();
        using var c=Cmd(db,null,"SELECT cfg_id,star,reward_star,wins,first_ms,best_seconds FROM local_expedition_v1_stages WHERE character_id=$1 ORDER BY cfg_id",character);
        using var r=c.ExecuteReader();var list=new List<LocalExpeditionStageState>();
        while(r.Read())list.Add(new(r.GetInt32(0),r.GetInt32(1),r.GetInt32(2),r.GetInt32(3),r.GetInt64(4),r.GetInt32(5)));
        return list;
    }
    public LocalExpeditionStageState? Stage(long character,int cfg)=>Stages(character).FirstOrDefault(s=>s.CfgId==cfg);
    public long Emblems(long character)
    {
        using var db=_data.OpenConnection();
        return Scalar(db,null,"SELECT emblems FROM local_expedition_v1_players WHERE character_id=$1",character) as long? ?? 0;
    }
    // King of Exploration (rankings Scenario1): total stars of the character.
    public static long TotalStars(NpgsqlConnection db,long character)=>
        Scalar(db,null,"SELECT to_regclass('public.local_expedition_v1_stages') IS NOT NULL") is true
        ?Convert.ToInt64(Scalar(db,null,"SELECT coalesce(sum(star),0)::bigint FROM local_expedition_v1_stages WHERE character_id=$1",character)):0;

    public int HallLevel(long character)
    {
        using var db=_data.OpenConnection();
        return Scalar(db,null,"SELECT level FROM buildings WHERE character_id=$1 AND id='1'",character) is int h?h:1;
    }
    // Troop pool of the preparation page (own rule): the character's city troops, read only (expedition losses are not
    // deducted); an empty city gets minimumPool units of minimumPoolUnit so every player can try the stages.
    public Dictionary<int,long> Pool(long character)
    {
        using var db=_data.OpenConnection();
        var stock=new Dictionary<int,long>();
        if(Scalar(db,null,"SELECT unit_count FROM armies WHERE character_id=$1 AND unit_id=1",character) is long t1 && t1>0)stock[1]=t1;
        foreach(var (table,filter) in new[]{("native_training_unit_stock","unit_id BETWEEN 2 AND 4"),("local_troop_stock","unit_id>4")})
        {
            if(Scalar(db,null,"SELECT to_regclass($1) IS NOT NULL",table) is not true)continue;
            using var c=Cmd(db,null,$"SELECT unit_id,unit_count FROM {table} WHERE character_id=$1 AND unit_count>0 AND {filter}",character);
            using var r=c.ExecuteReader();
            while(r.Read())stock[r.GetInt32(0)]=stock.GetValueOrDefault(r.GetInt32(0))+r.GetInt64(1);
        }
        foreach(var k in stock.Keys.Where(k=>!Rules.Units.ContainsKey(k)).ToArray())stock.Remove(k);
        if(stock.Values.Sum()<Rules.Settings.MinimumPool && Rules.Units.ContainsKey(Rules.Settings.MinimumPoolUnit))
            stock[Rules.Settings.MinimumPoolUnit]=Math.Max(stock.GetValueOrDefault(Rules.Settings.MinimumPoolUnit),Rules.Settings.MinimumPool);
        return stock;
    }

    public bool CanChallenge(long character,LocalExpeditionStage stage,out int code)
    {
        code=LocalInstanceMaps.CodeOk;
        var hall=HallLevel(character);
        if(hall<Rules.UnlockHall || hall<stage.UnlockLv){code=3050;return false;} // DMScenarioLock
        if(stage.PreStage>0 && (Stage(character,stage.PreStage)?.Star??0)<=0){code=3050;return false;}
        return true;
    }

    // Bookable loot: resources 1..5 and items (only with the inventory continuation); Emblem is the own balance.
    private static LocalLoot[] Admitted(LocalRewardGranter g,IEnumerable<LocalLoot> loots)=>loots.Where(l=>l.Type!=1 || l.SubType!=LocalExpeditionRules.Emblem)
        .Where(l=>l.Type!=2 || g.ItemsEnabled).Where(g.Admitted).ToArray();
    // What the client is shown: exactly the booked loot plus medals.
    private static LocalLoot[] Shown(LocalRewardGranter g,IEnumerable<LocalLoot> loots)=>loots.Where(l=>l.Type==1 && l.SubType==LocalExpeditionRules.Emblem || Admitted(g,[l]).Length==1).ToArray();
    private static long EmblemsOf(IEnumerable<LocalLoot> loots)=>loots.Where(l=>l.Type==1 && l.SubType==LocalExpeditionRules.Emblem).Sum(l=>l.Value);

    private static void AddEmblems(NpgsqlConnection db,NpgsqlTransaction tx,long character,long delta,long now)
    {
        Exec(db,tx,"INSERT INTO local_expedition_v1_players(character_id,emblems,updated_ms) VALUES($1,0,$2) ON CONFLICT(character_id) DO NOTHING",character,now);
        if(delta==0)return;
        var before=(long)Scalar(db,tx,"SELECT emblems FROM local_expedition_v1_players WHERE character_id=$1 FOR UPDATE",character)!;
        if(before+delta<0)throw new LocalRewardDenied("emblems-not-enough");
        Exec(db,tx,"UPDATE local_expedition_v1_players SET emblems=emblems+$2,updated_ms=$3 WHERE character_id=$1",character,delta,now);
    }

    // Result of one finished run. Win: stars (best kept), first-clear reward once (FirstKillReward). Key = instance session.
    public LocalExpeditionFinish Finish(long account,long character,LocalExpeditionStage stage,LocalExpeditionBattle battle,string session)
    {
        var now=NowMs;
        var before=Stage(character,stage.Id);
        var first=battle.Win && (before is null || before.Wins==0);
        var firstLoots=first?Shown(Rewards,stage.FirstKill):[];
        var star=Math.Max(before?.Star??0,battle.Win?battle.FinishedStars.Length:0);
        var rewardStar=before?.RewardStar??0;
        if(!battle.Win)return new(true,"defeat",false,before?.Star??0,rewardStar,[],[],Emblems(character),[],0);
        var gains=Admitted(Rewards,firstLoots);var emblems=EmblemsOf(firstLoots);
        var result=Rewards.Grant(account,character,Source,"run:"+session,gains,inTransaction:(db,tx)=>
        {
            Exec(db,tx,"""
                INSERT INTO local_expedition_v1_stages(character_id,cfg_id,star,reward_star,wins,first_ms,best_seconds,updated_ms)
                VALUES($1,$2,$3,0,1,$4,$5,$4)
                ON CONFLICT(character_id,cfg_id) DO UPDATE SET star=greatest(local_expedition_v1_stages.star,excluded.star),
                  wins=local_expedition_v1_stages.wins+1,
                  best_seconds=CASE WHEN local_expedition_v1_stages.best_seconds=0 THEN excluded.best_seconds ELSE least(local_expedition_v1_stages.best_seconds,excluded.best_seconds) END,
                  updated_ms=excluded.updated_ms
                """,character,stage.Id,battle.FinishedStars.Length,now,battle.Seconds);
            AddEmblems(db,tx,character,emblems,now);
        },meta:new{stage=stage.Id,stars=battle.FinishedStars,first,emblems});
        if(!result.Success)return new(false,result.Reason,false,before?.Star??0,rewardStar,[],[],Emblems(character),[],0);
        return new(true,result.Replayed?"replayed":"win",first,star,rewardStar,firstLoots,[],Emblems(character),result.Resources,result.ItemEventId);
    }

    // 3-star reward (Reward1+2+3) once per stage: CanDirectGetReward = star 3 and reward star below.
    public LocalExpeditionClaim ClaimStarRewards(long account,long character,int? cfg)
    {
        var now=NowMs;
        var open=Stages(character).Where(s=>s.Star==3 && s.RewardStar<3 && (cfg is null || s.CfgId==cfg) && Rules.Stages.ContainsKey(s.CfgId)).ToArray();
        if(open.Length==0)return new(false,"nothing-to-claim",[],Emblems(character),[],0,[]);
        var loots=Shown(Rewards,open.SelectMany(s=>Rules.Stages[s.CfgId].StarReward)).ToArray();
        var gains=Admitted(Rewards,loots);var emblems=EmblemsOf(loots);
        var key="star3:"+string.Join('.',open.Select(s=>s.CfgId.ToString(CultureInfo.InvariantCulture)));
        var result=Rewards.Grant(account,character,Source,key,gains,inTransaction:(db,tx)=>
        {
            foreach(var s in open)
                if(Exec(db,tx,"UPDATE local_expedition_v1_stages SET reward_star=3,updated_ms=$3 WHERE character_id=$1 AND cfg_id=$2 AND star=3 AND reward_star<3",character,s.CfgId,now)!=1)
                    throw new LocalRewardDenied("already-claimed");
            AddEmblems(db,tx,character,emblems,now);
        },meta:new{stages=open.Select(s=>s.CfgId).ToArray(),emblems});
        if(!result.Success || result.Replayed)return new(false,result.Success?"replayed":result.Reason,[],Emblems(character),[],0,[]);
        return new(true,"claimed",loots,Emblems(character),result.Resources,result.ItemEventId,open.Select(s=>s.CfgId).ToArray());
    }

    // ---------------------------------------------------------------- shop (own rule)
    public LocalExpeditionShopState Shop(long character)
    {
        var day=Day;
        using var db=_data.OpenConnection();
        var refresh=0;
        using(var c=Cmd(db,null,"SELECT shop_day,shop_refresh FROM local_expedition_v1_players WHERE character_id=$1",character))
        using(var r=c.ExecuteReader())if(r.Read() && r.GetInt32(0)==day)refresh=r.GetInt32(1);
        var bought=new Dictionary<int,int>();
        using(var c=Cmd(db,null,"SELECT pool_id,bought FROM local_expedition_v1_shop WHERE character_id=$1 AND day=$2",character,day))
        using(var r=c.ExecuteReader())while(r.Read())bought[r.GetInt32(0)]=r.GetInt32(1);
        return new(day,refresh,Rules.ShopOffer(day,refresh).Select(i=>(i,bought.GetValueOrDefault(i.Id))).ToArray());
    }
    public LocalExpeditionShopResult Refresh(long account,long character)
    {
        var state=Shop(character);var now=NowMs;
        if(state.Refreshes>=Rules.ShopRefreshMax)return new(false,"refresh-limit",LocalInstanceMaps.Forbid,Emblems(character),[],0);
        var result=Rewards.Grant(account,character,Source,$"refresh:{state.Day}:{state.Refreshes+1}",[],[new LocalLoot(1,5,Rules.ShopRefreshCost)],(db,tx)=>
        {
            Exec(db,tx,"INSERT INTO local_expedition_v1_players(character_id,emblems,updated_ms) VALUES($1,0,$2) ON CONFLICT(character_id) DO NOTHING",character,now);
            if(Exec(db,tx,"UPDATE local_expedition_v1_players SET shop_day=$2,shop_refresh=$3,updated_ms=$4 WHERE character_id=$1 AND (shop_day<>$2 AND $3=1 OR shop_day=$2 AND shop_refresh=$3-1)",
                character,state.Day,state.Refreshes+1,now)!=1)throw new LocalRewardDenied("refresh-raced");
        });
        if(!result.Success || result.Replayed)return new(false,result.Success?"replayed":result.Reason,result.Reason=="gems-not-enough"?LocalRewardGranter.ResNotEnough:LocalInstanceMaps.Forbid,Emblems(character),[],0);
        return new(true,"refreshed",LocalInstanceMaps.CodeOk,Emblems(character),result.Resources,0);
    }
    public LocalExpeditionShopResult Buy(long account,long character,int poolId)
    {
        var state=Shop(character);var now=NowMs;
        var entry=state.Items.FirstOrDefault(i=>i.Item.Id==poolId);
        if(entry.Item is null)return new(false,"not-offered",313,Emblems(character),[],0); // GsScenarioShopItemNoFound
        if(!Rewards.ItemsEnabled)return new(false,"items-not-admitted",LocalInstanceMaps.Forbid,Emblems(character),[],0);
        if(entry.Item.DailyLimit>0 && entry.Bought>=entry.Item.DailyLimit)return new(false,"limit",LocalInstanceMaps.Forbid,Emblems(character),[],0);
        var item=entry.Item;
        var result=Rewards.Grant(account,character,Source,$"shop:{state.Day}:{state.Refreshes}:{poolId}:{entry.Bought+1}",[new LocalLoot(2,item.ItemId,item.Count)],null,(db,tx)=>
        {
            Exec(db,tx,"INSERT INTO local_expedition_v1_shop(character_id,day,pool_id,bought) VALUES($1,$2,$3,0) ON CONFLICT DO NOTHING",character,state.Day,poolId);
            if(Exec(db,tx,"UPDATE local_expedition_v1_shop SET bought=bought+1 WHERE character_id=$1 AND day=$2 AND pool_id=$3 AND bought=$4",character,state.Day,poolId,entry.Bought)!=1)
                throw new LocalRewardDenied("bought-raced");
            AddEmblems(db,tx,character,-item.Price,now);
        },meta:new{item=item.ItemId,item.Count,item.Price});
        if(!result.Success || result.Replayed)return new(false,result.Success?"replayed":result.Reason,result.Reason=="emblems-not-enough"?LocalRewardGranter.ResNotEnough:LocalInstanceMaps.Forbid,Emblems(character),[],0);
        return new(true,"bought",LocalInstanceMaps.CodeOk,Emblems(character),result.Resources,result.ItemEventId);
    }
    // Explicit test allocation (component checks / fixtures only).
    public void GrantTestEmblems(long character,long amount)
    {
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();
        AddEmblems(db,tx,character,amount,NowMs);tx.Commit();
    }

    private static int Exec(NpgsqlConnection db,NpgsqlTransaction? tx,string sql,params object[] args){using var c=Cmd(db,tx,sql,args);return c.ExecuteNonQuery();}
    private static object? Scalar(NpgsqlConnection db,NpgsqlTransaction? tx,string sql,params object[] args){using var c=Cmd(db,tx,sql,args);var v=c.ExecuteScalar();return v is DBNull?null:v;}
    private static NpgsqlCommand Cmd(NpgsqlConnection db,NpgsqlTransaction? tx,string sql,params object[] args)
    {var c=new NpgsqlCommand(sql,db,tx);foreach(var v in args)c.Parameters.AddWithValue(v);return c;}
}
