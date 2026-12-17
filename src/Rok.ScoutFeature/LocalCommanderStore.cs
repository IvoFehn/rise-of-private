using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Npgsql;
using Rok.Inventory;
using Rok.Persistence;
using Rok.PowerV131;
using Rok.Progression;

public static class LocalCommanderService{public static LocalCommanderStore? Current{get;set;}}

public sealed record LocalCommanderResult(string Operation,string OperationKey,long ItemEventId,long? Gems,
    IReadOnlyList<Dictionary<string,object?>> Heroes,JsonObject Ack,IReadOnlyList<Dictionary<string,object?>>? Pools)
{
    // local-commanders-v2: TavernInfo.LtInfo (legend tavern chests) sent with the pools.
    public Dictionary<string,object?>? LegendInfo {get;init;}
}

// One commander transaction as seen by other own rules (local-formation-v2 war books, hero travel): the hero
// documents, the shared item inventory and the raw connection of the same transaction.
public interface ILocalCommanderOperation
{
    NpgsqlConnection Db {get;}
    NpgsqlTransaction Tx {get;}
    long Character {get;}
    long Now {get;}
    IReadOnlyCollection<int> HeroIds {get;}
    bool HasHero(int heroId);
    JsonObject Hero(int heroId);
    JsonObject? PeekHero(int heroId);
    long Item(int id);
    void ChangeItem(int id,long delta);
    int BuildingLevel(int type);
}

// Own rule local-commanders-v1. Heroes changed by these rules live in an overlay
// (local_commander_heroes) because native_hero_state is a frozen retained
// witness; an overlay row replaces the retained document of the same hero.
// Item changes use the shared inventory continuation with their own ledger.
public sealed class LocalCommanderStore:IDisposable
{
    public const string ItemKind="local-commander-v1";
    public const string SchemaSql="""
        CREATE TABLE IF NOT EXISTS local_commander_ops(
          character_id bigint NOT NULL REFERENCES characters(id),operation_key text NOT NULL,
          operation text NOT NULL,revision text NOT NULL,settings_sha256 text NOT NULL,
          request jsonb NOT NULL,result jsonb NOT NULL,item_command_sha256 text,
          gems_before bigint,gems_after bigint,observed_power bigint,peak bigint,created_ms bigint NOT NULL,
          PRIMARY KEY(character_id,operation_key));
        CREATE TABLE IF NOT EXISTS local_commander_heroes(
          character_id bigint NOT NULL REFERENCES characters(id),hero_id integer NOT NULL,
          revision bigint NOT NULL CHECK(revision>0),message jsonb NOT NULL,message_sha256 text NOT NULL,
          operation_key text NOT NULL,updated_ms bigint NOT NULL,PRIMARY KEY(character_id,hero_id));
        CREATE TABLE IF NOT EXISTS local_commander_tavern(
          character_id bigint NOT NULL REFERENCES characters(id),mode integer NOT NULL,
          next_free_ms bigint NOT NULL,free_day bigint NOT NULL,free_used integer NOT NULL CHECK(free_used>=0),
          draws bigint NOT NULL CHECK(draws>=0),PRIMARY KEY(character_id,mode));
        ALTER TABLE local_commander_tavern ADD COLUMN IF NOT EXISTS pity integer NOT NULL DEFAULT 0;
        ALTER TABLE local_commander_tavern ADD COLUMN IF NOT EXISTS box_progress integer NOT NULL DEFAULT 0;
        ALTER TABLE local_commander_tavern ADD COLUMN IF NOT EXISTS boxes integer NOT NULL DEFAULT 0;
        ALTER TABLE local_commander_tavern ADD COLUMN IF NOT EXISTS daily_day bigint NOT NULL DEFAULT 0;
        ALTER TABLE local_commander_tavern ADD COLUMN IF NOT EXISTS daily_used integer NOT NULL DEFAULT 0;
        CREATE TABLE IF NOT EXISTS local_commander_legend_shop(
          character_id bigint NOT NULL REFERENCES characters(id),period bigint NOT NULL,item_id integer NOT NULL,
          bought bigint NOT NULL CHECK(bought>=0),PRIMARY KEY(character_id,period,item_id));
        """;
    private readonly NpgsqlDataSource _data;
    private readonly NativeBuildingSpeedups _speedups;
    private readonly NativeHeroDocumentCodec _codec;
    private readonly NativePowerStore? _power;
    private readonly Func<long,long> _random;
    private readonly Func<long> _now;
    public LocalCommanderRules Rules {get;}
    public LocalCommanderStore(string connection,LocalCommanderRules rules,NativeBuildingSpeedups speedups,NativeHeroDocumentCodec codec,NativePowerStore? power,
        Func<long,long>? random=null,Func<long>? now=null)
    {
        _data=NpgsqlDataSource.Create(connection);Rules=rules;_speedups=speedups;_codec=codec;_power=power;
        _random=random??(max=>RandomNumberGenerator.GetInt32(checked((int)max)));
        _now=now??(()=>DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    }
    public void Dispose()=>_data.Dispose();
    public static void InitializeSchema(string connection)
    {
        using var db=new NpgsqlConnection(connection);db.Open();using var tx=db.BeginTransaction();
        using(var c=new NpgsqlCommand("SELECT pg_advisory_xact_lock(726519001)",db,tx))c.ExecuteScalar();
        using(var c=new NpgsqlCommand(SchemaSql,db,tx))c.ExecuteNonQuery();
        tx.Commit();
    }
    public static string CommandSha256(NativeItemContinuationCommand command)=>
        NativeItemDocumentCodec.Hash(NativeItemContinuationStore.Canonical(JsonSerializer.SerializeToElement(command)));

    // ---- read side ----
    public Dictionary<string,object?> HeroFields(JsonObject hero)=>_codec.ProtocolFields(_codec.Validate(hero.ToJsonString(),0));
    public IReadOnlyList<JsonObject> OverlayHeroes(long account,long character)
    {
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction(System.Data.IsolationLevel.RepeatableRead);
        Owner(db,tx,account,character,false);
        var result=new List<JsonObject>();
        using(var c=Cmd(db,tx,"SELECT message::text FROM local_commander_heroes WHERE character_id=$1 ORDER BY hero_id",character))
        using(var r=c.ExecuteReader())while(r.Read())result.Add(JsonNode.Parse(r.GetString(0))!.AsObject());
        tx.Commit();return result;
    }
    public IReadOnlyList<Dictionary<string,object?>> TavernPools(long account,long character)
    {
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction(System.Data.IsolationLevel.RepeatableRead);
        Owner(db,tx,account,character,false);
        var op=new Operation(this,db,tx,character,_now());
        var pools=op.Pools();tx.Commit();return pools;
    }
    // ApiTavernInfoAck/Ntf fields: Pools and, with the local-commanders-v2 legend tavern, LtInfo.
    public Dictionary<string,object?> TavernInfo(long account,long character)
    {
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction(System.Data.IsolationLevel.RepeatableRead);
        Owner(db,tx,account,character,false);
        var op=new Operation(this,db,tx,character,_now());
        var info=new Dictionary<string,object?>{["Pools"]=op.Pools().ToArray()};
        if(op.LegendInfo() is { } lt)info["LtInfo"]=lt;
        tx.Commit();return info;
    }
    // ApiLegendTavernProbsReq 5105 -> ApiLegendTavernProbsNtf 5103: configured group weight x original Odds, x 100000.
    public object[] LegendProbabilities()
    {
        var mode=Rules.Legend.Settings.Legend.Modes.FirstOrDefault();
        if(!Rules.Legend.IsLegend(mode) || !Rules.IsDrawMode(mode))throw new LocalCommanderDeniedException(LocalCommanderRules.Forbidden,"legend-tavern-off");
        return Rules.Probabilities(mode).GroupBy(p=>(p.Entry.ItemId,p.Entry.Count))
            .Select(g=>(object)new Dictionary<string,object?>{["ItemId"]=g.Key.ItemId,["ItemCnt"]=g.Key.Count,["Odds"]=(long)Math.Round(g.Sum(x=>x.Probability)*100_000),["IsNew"]=false})
            .ToArray();
    }
    // ApiLegendTavernShopDetailReq 5101 -> ApiLegendTavernShopDetailAck 5102 (own shop of commanders.v2.legend.shop).
    public Dictionary<string,object?> LegendShop(long account,long character)
    {
        if(!Rules.Legend.IsLegend(LocalLegendTavern.LegendPool))throw new LocalCommanderDeniedException(LocalCommanderRules.Forbidden,"legend-tavern-off");
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction(System.Data.IsolationLevel.RepeatableRead);
        Owner(db,tx,account,character,false);
        var now=_now();var period=Rules.Legend.Period(now);
        var bought=new Dictionary<int,long>();
        using(var c=Cmd(db,tx,"SELECT item_id,bought FROM local_commander_legend_shop WHERE character_id=$1 AND period=$2",character,period))
        using(var r=c.ExecuteReader())while(r.Read())bought[r.GetInt32(0)]=r.GetInt64(1);
        tx.Commit();
        var shop=Rules.Legend.Settings.Legend.Shop;
        return new()
        {
            ["Items"]=shop.Select((i,n)=>(object)new Dictionary<string,object?>{["ItemId"]=(long)i.ItemId,["Cnt"]=Math.Max(0,i.Limit-bought.GetValueOrDefault(i.ItemId)),
                ["Limit"]=i.Limit,["Price"]=i.Price,["Order"]=n+1}).ToArray(),
            ["RefreshMode"]=1,["NextRefreshTs"]=Rules.Legend.NextRefresh(now),["CostItemId"]=(long)LocalLegendTavern.LegendMarks
        };
    }

    // ---- commands ----
    public LocalCommanderResult Draw(long account,long character,string key,int mode,int type,int times)=>Execute(account,character,key,"tavern-draw",
        new JsonObject{["Mode"]=mode,["Type"]=type,["Times"]=times},op=>
    {
        if(op.TavernLevel<1)throw new LocalCommanderDeniedException(LocalCommanderRules.Forbidden,"tavern-absent");
        if(!Rules.IsDrawMode(mode))throw new LocalCommanderDeniedException(LocalCommanderRules.Forbidden,"pool-not-admitted");
        var legend=Rules.Legend.IsLegend(mode);var legendRules=Rules.Settings.V2.Legend;
        // local-commanders-v2: legend tavern from City Hall minCityLevel (client TavernData.LegendTavernBoxLv 8).
        if(legend && op.HallLevel<legendRules.MinCityLevel)throw new LocalCommanderDeniedException(LocalCommanderRules.Forbidden,"legend-city-level");
        var cost=Rules.Cost(mode);var tavern=Rules.Tavern(op.TavernLevel);var state=op.Tavern(mode);var day=op.Now/86_400_000;
        if(legend)
        {
            var today=state.DailyDay==day?state.DailyUsed:0;
            if(times<1 || today+times>legendRules.DailyLimit)throw new LocalCommanderDeniedException(LocalCommanderRules.BadParam,"legend-daily-limit");
            state=state with{DailyDay=day,DailyUsed=today+times};
        }
        if(type==LocalCommanderRules.FreeDraw)
        {
            if(times!=1)throw new LocalCommanderDeniedException(LocalCommanderRules.BadParam,"free-single");
            if(mode==LocalCommanderRules.NormalPool)
            {
                var used=state.Day==day?state.Used:0;
                if(used>=tavern.SilverFreeTimes || op.Now<state.Next)throw new LocalCommanderDeniedException(LocalCommanderRules.FreeTimeNotFine,"silver-free-not-ready");
                state=state with{Day=day,Used=used+1,Next=checked(op.Now+Rules.Settings.SilverFreeCooldownSeconds*1000)};
            }
            else if(mode==LocalCommanderRules.SeniorPool)
            {
                if(op.Now<state.Next)throw new LocalCommanderDeniedException(LocalCommanderRules.FreeTimeNotFine,"gold-free-not-ready");
                state=state with{Next=checked(op.Now+tavern.GoldFreeCdSeconds*1000)};
            }
            else if(mode==LocalCommanderRules.EquipPool) // v2: original Free3CD of the Tavern level
            {
                if(op.Now<state.Next)throw new LocalCommanderDeniedException(LocalCommanderRules.FreeTimeNotFine,"equipment-free-not-ready");
                state=state with{Next=checked(op.Now+tavern.EquipFreeCdSeconds*1000)};
            }
            else if(legend)
            {
                if(op.Now<state.Next)throw new LocalCommanderDeniedException(LocalCommanderRules.FreeTimeNotFine,"legend-free-not-ready");
                state=state with{Next=checked(op.Now+legendRules.FreeCooldownSeconds*1000)};
            }
            else throw new LocalCommanderDeniedException(LocalCommanderRules.Forbidden,"free-not-admitted");
        }
        else if(type==LocalCommanderRules.ItemDraw)
        {
            // Legend "open all" (client DrawAll) is bounded by the daily limit instead of maxDrawTimes.
            if(times<1 || times>(legend?legendRules.DailyLimit:Rules.Settings.MaxDrawTimes))throw new LocalCommanderDeniedException(LocalCommanderRules.BadParam,"draw-times");
            op.ChangeItem(cost.ItemId,-times);
        }
        else if(type==LocalCommanderRules.GemDraw)
        {
            var gems=times==1?cost.SoloGems:times==cost.GroupTimes?cost.GroupGems:throw new LocalCommanderDeniedException(LocalCommanderRules.BadParam,"gem-draw-times");
            op.SpendGems(gems);
        }
        else throw new LocalCommanderDeniedException(LocalCommanderRules.BadParam,"draw-type");
        // Own rule local-fte-v1: the first gold draw during the intro yields a full, not yet owned
        // commander (client resume logic expects a second commander after TAVERN_GOLD).
        var introHero=mode==LocalCommanderRules.SeniorPool && state.Draws==0 && LocalFteStore.Current is { } fte && fte.InTutorial(character)
            ?fte.Rules.TavernGoldHeroes.Where(h=>!op.HasHero(h)).Select(h=>Rules.HeroItems.Values.FirstOrDefault(r=>r.HeroId==h && r.Star==1)?.Id).FirstOrDefault(id=>id is not null):null;
        state=state with{Draws=checked(state.Draws+times)};
        JsonArray items=[],original=[],exchanged=[];
        // v2 pity: after pityDraws-1 draws without a Reset=1 group, the next draw comes from such a group.
        var pity=Rules.HasResetGroup(mode)?Rules.Legend.Pity(mode):0;long marks=0;var forcedDraws=0;
        for(var n=0;n<times;n++)
        {
            var guaranteed=pity>0 && state.Pity+1>=pity;
            var drawn=n==0 && introHero is int forced?new LocalCommanderRules.DrawnItem(2,forced,1):Rules.Roll(mode,_random,guaranteed);
            if(pity>0){state=state with{Pity=drawn.Reset?0:state.Pity+1};if(guaranteed)forcedDraws++;}
            var hero=Rules.IsHeroItem(drawn.ItemType,drawn.ItemId);
            if(hero)
            {
                var row=Rules.HeroItems[drawn.ItemId];
                if(op.HasHero(row.HeroId))
                {
                    var (piece,count)=Rules.DuplicatePieces(drawn.ItemId);op.ChangeItem(piece,count);
                    items.Add(Info(piece,count));original.Add(Info(drawn.ItemId,1));exchanged.Add(Info(piece,count));
                }
                else{op.AddHero(Rules.NewHero(drawn.ItemId,op.Now));items.Add(Info(drawn.ItemId,1));}
            }
            else{op.ChangeItem(drawn.ItemId,drawn.Count);items.Add(Info(drawn.ItemId,drawn.Count));}
            if(legend)
            {
                // Own legend rules: marks per result; every BoxDraws draws one chest (TavernInfo.LtInfo).
                marks=checked(marks+Rules.Legend.Marks(hero));
                var progress=state.BoxProgress+1;var boxes=state.Boxes;
                if(progress>=Rules.Legend.BoxDraws){progress-=Rules.Legend.BoxDraws;boxes++;}
                state=state with{BoxProgress=progress,Boxes=boxes};
            }
        }
        if(marks>0)op.ChangeItem(LocalLegendTavern.LegendMarks,marks);
        op.SetTavern(mode,state);
        op.IncludePools=true;
        return new JsonObject{["Items"]=items,["OriItems"]=original,["ExgItems"]=exchanged,["Marks"]=marks,["Pity"]=state.Pity,["ForcedDraws"]=forcedDraws,
            ["Boxes"]=state.Boxes,["BoxProgress"]=state.BoxProgress};
    });
    // Own rule local-fte-v1: ApiFteAddHeroReq(392) at v1 step 80 (TutorialMgr shows hero 23).
    // Only during the intro; an owned hero is not granted twice (no sculpture conversion).
    public LocalCommanderResult FteAddHero(long account,long character,string key)=>Execute(account,character,key,"fte-add-hero",
        new JsonObject(),op=>
    {
        if(LocalFteStore.Current is not { } fte || !fte.InTutorial(character) || fte.Rules.AddHeroId<1)
            throw new LocalCommanderDeniedException(LocalCommanderRules.Forbidden,"not-in-intro");
        var heroId=fte.Rules.AddHeroId;var granted=!op.HasHero(heroId);
        if(granted)
        {
            var item=Rules.HeroItems.Values.FirstOrDefault(r=>r.HeroId==heroId && r.Star==1)??throw new InvalidDataException("Intro hero has no original star-1 row");
            op.AddHero(Rules.NewHero(item.Id,op.Now));
        }
        return new JsonObject{["HeroId"]=heroId,["Granted"]=granted};
    });
    // Explicit local test allocation (CLI fixture only, never a client route or reward).
    public LocalCommanderResult GrantTestItems(long account,long character,string key,IReadOnlyDictionary<int,long> items)=>Execute(account,character,key,"explicit-test-allocation",
        new JsonObject{["Items"]=new JsonArray(items.OrderBy(i=>i.Key).Select(i=>(JsonNode)new JsonObject{["Id"]=i.Key,["Cnt"]=i.Value}).ToArray())},op=>
    {
        foreach(var (id,count) in items)
        {
            if(count<=0)throw new ArgumentException("Positive test allocation required");
            op.ChangeItem(id,count);
        }
        return new JsonObject{["EarnedReward"]=false};
    });
    public LocalCommanderResult Compose(long account,long character,string key,int pieceId)=>Execute(account,character,key,"hero-compose",
        new JsonObject{["PieceId"]=pieceId},op=>
    {
        if(!Rules.Pieces.TryGetValue(pieceId,out var piece) || piece.HeroId<=0 || piece.FusionNum<=0 || !Rules.HeroItems.ContainsKey(piece.FusionId))
            throw new LocalCommanderDeniedException(LocalCommanderRules.BadParam,"not-a-hero-sculpture");
        if(op.HasHero(piece.HeroId))throw new LocalCommanderDeniedException(LocalCommanderRules.Forbidden,"hero-owned");
        op.ChangeItem(pieceId,-piece.FusionNum);
        var hero=Rules.NewHero(piece.FusionId,op.Now);op.AddHero(hero);
        return new JsonObject{["HeroId"]=piece.HeroId};
    });
    public LocalCommanderResult AddExperience(long account,long character,string key,NativeHeroXpRequest request)=>Execute(account,character,key,"hero-experience",
        JsonNode.Parse(request.Json)!,op=>
    {
        var hero=op.Hero(request.HeroId);long experience=0;
        foreach(var item in request.Items)
        {
            if(!Rules.ExperienceItems.TryGetValue(item.Id,out var value))throw new LocalCommanderDeniedException(LocalCommanderRules.BadParam,"not-an-experience-item");
            op.ChangeItem(item.Id,-item.Count);experience=checked(experience+value*item.Count);
        }
        var (before,after)=Rules.AddExperience(hero,experience,op.HallLevel);
        return new JsonObject{["HeroId"]=request.HeroId,["LevelBefore"]=before,["LevelAfter"]=after,["Experience"]=experience};
    });
    // local-combat-v1: barbarian_Barbarian.KillExp for every commander of the winning march;
    // at the level cap the experience is discarded (same rule as experience items).
    public LocalCommanderResult GrantKillExperience(long account,long character,string key,IReadOnlyList<int> heroIds,long experience)=>Execute(account,character,key,"barbarian-kill-exp",
        new JsonObject{["Heroes"]=new JsonArray(heroIds.Distinct().Select(h=>(JsonNode)h).ToArray()),["Experience"]=experience},op=>
    {
        if(experience<=0)throw new LocalCommanderDeniedException(LocalCommanderRules.BadParam,"no-experience");
        var gained=new JsonArray();
        foreach(var id in heroIds.Distinct().Where(op.HasHero))
        {
            try{var (before,after)=Rules.AddExperience(op.Hero(id),experience,op.HallLevel);gained.Add(new JsonObject{["HeroId"]=id,["LevelBefore"]=before,["LevelAfter"]=after});}
            catch(LocalCommanderDeniedException){}
        }
        return new JsonObject{["Heroes"]=gained,["Experience"]=experience};
    });
    public LocalCommanderResult UpgradeSkill(long account,long character,string key,int heroId,int pieceId)=>Execute(account,character,key,"hero-skill",
        new JsonObject{["Id"]=heroId,["PieceId"]=pieceId},op=>
    {
        var hero=op.Hero(heroId);var (cost,slot,level)=Rules.UpgradeSkill(hero,pieceId,_random);
        op.ChangeItem(pieceId,-cost);
        return new JsonObject{["Id"]=heroId,["SkillId"]=slot,["Level"]=level,["Cost"]=cost};
    });
    public LocalCommanderResult UpgradeStar(long account,long character,string key,int heroId,IReadOnlyList<int> pieces)=>Execute(account,character,key,"hero-star",
        new JsonObject{["Id"]=heroId,["Pieces"]=new JsonArray(pieces.Select(p=>(JsonNode)p).ToArray())},op=>
    {
        var hero=op.Hero(heroId);var (before,after,gained)=Rules.UpgradeStar(hero,pieces);
        foreach(var group in pieces.GroupBy(p=>p))op.ChangeItem(group.Key,-group.Count());
        return new JsonObject{["Id"]=heroId,["StarBefore"]=before,["StarAfter"]=after,["StarExp"]=gained};
    });
    public LocalCommanderResult Awaken(long account,long character,string key,int heroId)=>Execute(account,character,key,"hero-awake",
        new JsonObject{["HeroId"]=heroId},op=>{Rules.Awaken(op.Hero(heroId),op.Now);return new JsonObject{["HeroId"]=heroId};});
    public LocalCommanderResult UpgradeTalent(long account,long character,string key,int heroId,int talentId,int? pageIdx)=>Execute(account,character,key,"hero-talent",
        new JsonObject{["Id"]=heroId,["TalentId"]=talentId,["PageIdx"]=pageIdx},op=>
        {Rules.UpgradeTalent(op.Hero(heroId),talentId,pageIdx);return new JsonObject{["Id"]=heroId};});
    public LocalCommanderResult ResetTalents(long account,long character,string key,int heroId,bool buy,int? pageIdx)=>Execute(account,character,key,"hero-talent-reset",
        new JsonObject{["Id"]=heroId,["Buy"]=buy,["PageIdx"]=pageIdx},op=>
    {
        // v1: one original reset item (131), Buy denied. v2: Buy pays the original shop_shop RealPrice of item 131 in gems.
        if(buy && (!Rules.V2 || Rules.Legend.TalentResetGems<=0))throw new LocalCommanderDeniedException(LocalCommanderRules.Forbidden,"gem-reset-unknown");
        Rules.ResetTalents(op.Hero(heroId),pageIdx);
        if(buy)op.SpendGems(Rules.Legend.TalentResetGems);else op.ChangeItem(LocalCommanderRules.TalentResetItem,-1);
        return new JsonObject{["Id"]=heroId,["Gems"]=buy?Rules.Legend.TalentResetGems:0};
    });

    // ---- local-commanders-v2 commands (docs/local-rules/commanders.md) ----
    private void RequireV2(){if(!Rules.V2)throw new LocalCommanderDeniedException(LocalCommanderRules.Forbidden,"commanders-v2-off");}
    // ApiHeroLockReq 373 {Id,Lock}: HeroInfo.Locked (client ChangeHeroLockState); a marker without game effect.
    public LocalCommanderResult LockHero(long account,long character,string key,int heroId,bool locked)=>Execute(account,character,key,"hero-lock",
        new JsonObject{["Id"]=heroId,["Lock"]=locked},op=>{RequireV2();op.Hero(heroId)["Locked"]=locked;return new JsonObject{["Id"]=heroId,["Lock"]=locked};});
    // ApiHeroUpSkillLockReq 400 {Id,Idx}: HeroInfo.SkillUpLock, the slot every sculpture upgrade goes to.
    public LocalCommanderResult LockSkill(long account,long character,string key,int heroId,int index)=>Execute(account,character,key,"hero-skill-lock",
        new JsonObject{["Id"]=heroId,["Idx"]=index},op=>{RequireV2();Rules.LockSkill(op.Hero(heroId),index);return new JsonObject{["Id"]=heroId,["Idx"]=index};});
    // ApiHeroResetSkillReq 399 {Id,Buy}: item 571 (or skillResetGems with Buy), own sculptures refunded.
    public LocalCommanderResult ResetSkills(long account,long character,string key,int heroId,bool buy)=>Execute(account,character,key,"hero-skill-reset",
        new JsonObject{["Id"]=heroId,["Buy"]=buy},op=>
    {
        RequireV2();
        if(buy && Rules.Settings.V2.SkillResetGems<=0)throw new LocalCommanderDeniedException(LocalCommanderRules.Forbidden,"gem-skill-reset-off");
        var (piece,refund,upgrades)=Rules.ResetSkills(op.Hero(heroId));
        if(buy)op.SpendGems(Rules.Settings.V2.SkillResetGems);else op.ChangeItem(LocalLegendTavern.SkillResetItem,-1);
        if(refund>0)op.ChangeItem(piece,refund);
        return new JsonObject{["Id"]=heroId,["Refund"]=refund,["PieceId"]=piece,["Upgrades"]=upgrades};
    });
    // ApiHeroPieceExchangeReq 380 {PieceId,Cnt,TargetId}: universal sculptures -> sculptures of an owned commander.
    public LocalCommanderResult ExchangePieces(long account,long character,string key,int pieceId,long count,int target)=>Execute(account,character,key,"hero-piece-exchange",
        new JsonObject{["PieceId"]=pieceId,["Cnt"]=count,["TargetId"]=target},op=>
    {
        RequireV2();
        var (universal,cost,targetPiece,hero)=Rules.PieceExchange(pieceId,count,target);
        if(!op.HasHero(hero))throw new LocalCommanderDeniedException(LocalCommanderRules.HeroNotFound,"exchange-hero-not-owned");
        op.ChangeItem(universal,-cost);op.ChangeItem(targetPiece,count);
        return new JsonObject{["PieceId"]=universal,["Cost"]=cost,["TargetId"]=targetPiece,["Cnt"]=count};
    });
    // ApiHeroUpgradeTalentOneStepReq 395: node and all prerequisites to their maximum.
    public LocalCommanderResult UpgradeTalentOneStep(long account,long character,string key,int heroId,int talentId,int? pageIdx)=>Execute(account,character,key,"hero-talent-one-step",
        new JsonObject{["Id"]=heroId,["TalentId"]=talentId,["PageIdx"]=pageIdx},op=>
        {RequireV2();var points=Rules.UpgradeTalentOneStep(op.Hero(heroId),talentId,pageIdx);return new JsonObject{["Id"]=heroId,["Points"]=points};});
    // ApiHeroApplyTalentPlanReq 404 -> ApiHeroApplyTalentPlanAck 405 (original Talent_Preset_talent plans).
    public LocalCommanderResult ApplyTalentPlan(long account,long character,string key,int heroId,int planId,int pageIdx)=>Execute(account,character,key,"hero-talent-plan",
        new JsonObject{["HeroId"]=heroId,["PlanId"]=planId,["PageIdx"]=pageIdx},op=>
    {
        RequireV2();var page=Rules.ApplyTalentPlan(op.Hero(heroId),planId,pageIdx);
        return new JsonObject{["HeroId"]=heroId,["PlanId"]=planId,["PageIdx"]=pageIdx,["TalentPage"]=page.DeepClone()};
    });
    // ApiLegendTavernShopBuyReq 5100 {ExchangeId=ItemId,ExchangeCnt}: legend marks 568 x Price, limit per refresh period.
    public LocalCommanderResult LegendShopBuy(long account,long character,string key,long exchangeId,long count)=>Execute(account,character,key,"legend-shop-buy",
        new JsonObject{["ExchangeId"]=exchangeId,["ExchangeCnt"]=count},op=>
    {
        if(!Rules.Legend.IsLegend(LocalLegendTavern.LegendPool))throw new LocalCommanderDeniedException(LocalCommanderRules.Forbidden,"legend-tavern-off");
        var item=exchangeId is > 0 and <= int.MaxValue?Rules.Legend.ShopItem((int)exchangeId):null;
        if(item is null)throw new LocalCommanderDeniedException(LocalCommanderRules.BadParam,"legend-shop-item");
        var period=Rules.Legend.Period(op.Now);var bought=op.ShopBought(period,item.ItemId);
        if(count<1 || bought+count>item.Limit)throw new LocalCommanderDeniedException(LocalCommanderRules.BadParam,"legend-shop-limit");
        op.ChangeItem(LocalLegendTavern.LegendMarks,-checked(item.Price*count));op.ChangeItem(item.ItemId,count);
        op.SetShopBought(period,item.ItemId,bought+count);
        return new JsonObject{["ItemId"]=item.ItemId,["Cnt"]=count,["Marks"]=item.Price*count,["Period"]=period};
    });
    // ApiScriptKVKTavernCycleTaskLootReq 1311 with TaskId 0 (client LegendaryTavernChangeChest): chests -> chosen
    // rewards_select_Rewards entries of SelectBox_ID, Value per chest. Selects carry chests or rewards (both accepted).
    public LocalCommanderResult LegendChest(long account,long character,string key,int taskId,long taskCount,IReadOnlyList<(int Type,int SubType,long Value)> selects)=>Execute(account,character,key,"legend-chest",
        new JsonObject{["TaskId"]=taskId,["TaskCnt"]=taskCount,["Selects"]=new JsonArray(selects.Select(s=>(JsonNode)new JsonObject{["Type"]=s.Type,["SubType"]=s.SubType,["Value"]=s.Value}).ToArray())},op=>
    {
        if(!Rules.Legend.IsLegend(LocalLegendTavern.LegendPool))throw new LocalCommanderDeniedException(LocalCommanderRules.Forbidden,"legend-tavern-off");
        if(taskId!=0 || selects.Count==0)throw new LocalCommanderDeniedException(LocalCommanderRules.BadParam,"legend-chest-task");
        var choices=selects.Select(s=>Rules.Legend.BoxChoices.FirstOrDefault(c=>c.Type==s.Type && c.SubType==s.SubType)).ToArray();
        if(choices.Any(c=>c.Value<=0) || selects.Any(s=>s.Value<1))throw new LocalCommanderDeniedException(LocalCommanderRules.BadParam,"legend-chest-choice");
        // Value = rewards (multiple of the chest Value) or = chests; TaskCnt (total chests) decides when present.
        var asRewards=selects.Select((s,i)=>s.Value%choices[i].Value==0?s.Value/choices[i].Value:-1).ToArray();
        var asChests=selects.Select(s=>s.Value).ToArray();
        var rewardsFit=asRewards.All(c=>c>0) && (taskCount<=0 || asRewards.Sum()==taskCount);
        var chests=rewardsFit?asRewards:taskCount<=0 || asChests.Sum()==taskCount?asChests:throw new LocalCommanderDeniedException(LocalCommanderRules.BadParam,"legend-chest-count");
        var state=op.Tavern(LocalLegendTavern.LegendPool);var total=chests.Sum();
        if(total<1 || total>state.Boxes)throw new LocalCommanderDeniedException(LocalCommanderRules.ItemNotEnough,"legend-chests-missing");
        var granted=new JsonArray();
        for(var i=0;i<selects.Count;i++)
        {
            var amount=checked(chests[i]*choices[i].Value);op.ChangeItem(choices[i].SubType,amount);
            granted.Add(new JsonObject{["Id"]=choices[i].SubType,["Cnt"]=amount});
        }
        op.SetTavern(LocalLegendTavern.LegendPool,state with{Boxes=state.Boxes-(int)total});
        op.IncludePools=true;
        return new JsonObject{["Chests"]=total,["Items"]=granted};
    });
    // Explicit local test state (CLI/fixture only, never a client route): legend chests and progress.
    public LocalCommanderResult SetLegendTestState(long account,long character,string key,int boxes,int progress)=>Execute(account,character,key,"explicit-test-allocation",
        new JsonObject{["LegendBoxes"]=boxes,["LegendProgress"]=progress},op=>
    {
        if(boxes<0 || progress<0 || progress>=Rules.Legend.BoxDraws)throw new ArgumentException("Legend test state out of range");
        var state=op.Tavern(LocalLegendTavern.LegendPool);op.SetTavern(LocalLegendTavern.LegendPool,state with{Boxes=boxes,BoxProgress=progress});
        return new JsonObject{["EarnedReward"]=false};
    });
    public LocalCommanderResult SwitchTalentPage(long account,long character,string key,int heroId,int pageIdx)=>Execute(account,character,key,"hero-talent-switch",
        new JsonObject{["Id"]=heroId,["PageIdx"]=pageIdx},op=>{Rules.SwitchTalentPage(op.Hero(heroId),pageIdx);return new JsonObject{["Id"]=heroId};});
    public LocalCommanderResult RenameTalentPage(long account,long character,string key,int heroId,int pageIdx,string name)=>Execute(account,character,key,"hero-talent-rename",
        new JsonObject{["Id"]=heroId,["PageIdx"]=pageIdx,["Name"]=name},op=>{Rules.RenameTalentPage(op.Hero(heroId),pageIdx,name);return new JsonObject{["Id"]=heroId};});
    // Own rule local-formation-v1 (LocalFormationRules): formation of a commander document (HeroInfo.Formation).
    public LocalCommanderResult SetFormation(long account,long character,string key,LocalFormationRules formation,int heroKvkState,int heroId,int formationId,
        IReadOnlyList<(int Slot,string WarBookId)> slots,bool activate)=>Execute(account,character,key,activate?"hero-formation-set":"hero-formation-archive",
        new JsonObject{["HeroId"]=heroId,["Formation"]=formationId,["Slots"]=new JsonArray(slots.Select(s=>(JsonNode)new JsonObject{["Slot"]=s.Slot,["WarBookId"]=s.WarBookId}).ToArray()),
            ["FormationRevision"]=formation.Settings.Revision,["HeroKvkState"]=heroKvkState},op=>
    {
        formation.RequireOpen(heroKvkState,op.BuildingLevel(formation.Settings.BuildingType));
        return formation.Apply(op.Hero(heroId),formationId,slots,activate,heroKvkState);
    });
    public LocalCommanderResult RemoveFormation(long account,long character,string key,LocalFormationRules formation,int heroKvkState,int heroId)=>
        Execute(account,character,key,"hero-formation-remove",new JsonObject{["HeroId"]=heroId,["FormationRevision"]=formation.Settings.Revision,["HeroKvkState"]=heroKvkState},op=>
    {
        formation.RequireOpen(heroKvkState,op.BuildingLevel(formation.Settings.BuildingType));
        return formation.Remove(op.Hero(heroId));
    });

    // Own rules outside this store (local-formation-v2 war books, hero travel) run their body inside the same commander
    // transaction: hero overlay writes, inventory continuation and the local_commander_ops ledger stay shared.
    public LocalCommanderResult ExecuteExternal(long account,long character,string key,string operation,JsonNode request,Func<ILocalCommanderOperation,JsonObject> body)
        =>Execute(account,character,key,operation,request,op=>body(op));

    private LocalCommanderResult Execute(long account,long character,string key,string operation,JsonNode request,Func<Operation,JsonObject> body)
    {
        if(!Regex.IsMatch(key,"^[A-Za-z0-9_.:-]{1,128}$"))throw new ArgumentException("Unique internal operation key required");
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();
        Owner(db,tx,account,character,true);
        if(Scalar(db,tx,"SELECT EXISTS(SELECT 1 FROM local_commander_ops WHERE character_id=$1 AND operation_key=$2)",character,key) is true)
            throw new InvalidOperationException("Commander operation key reused");
        var inventory=_speedups.Inventory.Verify(db,tx,account,character);
        var op=new Operation(this,db,tx,character,_now());
        var ack=body(op);
        var heroes=op.Changed.Select(h=>_codec.Validate(h.ToJsonString(),0)).ToList();
        var changes=op.ItemChanges();
        long eventId=0;string? commandHash=null;long? observed=null,peak=null;
        void Apply()
        {
            op.WriteGems();
            foreach(var hero in heroes)
                Exec(db,tx,"""
                    INSERT INTO local_commander_heroes(character_id,hero_id,revision,message,message_sha256,operation_key,updated_ms) VALUES($1,$2,1,$3::jsonb,$4,$5,$6)
                    ON CONFLICT(character_id,hero_id) DO UPDATE SET revision=local_commander_heroes.revision+1,message=excluded.message,
                    message_sha256=excluded.message_sha256,operation_key=excluded.operation_key,updated_ms=excluded.updated_ms
                    """,character,hero.HeroId,hero.Json,hero.Sha256,key,op.Now);
            op.WriteTavern();op.WriteShop();
            if(_power is not null){var p=_power.ObserveCommander(db,tx,account,character);observed=p.Observed;peak=p.Peak;}
            var result=new JsonObject{["Ack"]=ack.DeepClone(),["Heroes"]=new JsonArray(heroes.Select(h=>(JsonNode)h.HeroId).ToArray()),
                ["Items"]=new JsonArray(changes.Select(c=>(JsonNode)new JsonObject{["Id"]=c.Id,["Before"]=c.Before,["After"]=c.After}).ToArray())};
            Exec(db,tx,"""
                INSERT INTO local_commander_ops(character_id,operation_key,operation,revision,settings_sha256,request,result,item_command_sha256,gems_before,gems_after,observed_power,peak,created_ms)
                VALUES($1,$2,$3,$4,$5,$6::jsonb,$7::jsonb,$8,$9,$10,$11,$12,$13)
                """,character,key,operation,Rules.Settings.Revision,Rules.Settings.Sha256,request.ToJsonString(),result.ToJsonString(),
                Text(commandHash),Big(op.GemsBefore),Big(op.GemsAfter),Big(observed),Big(peak),op.Now);
        }
        if(changes.Length>0)
        {
            var terms=JsonSerializer.SerializeToElement(new{Revision=Rules.Settings.Revision,Operation=operation,Ledger="local_commander_ops"});
            var command=_speedups.Inventory.Command(account,character,key,inventory.Revision,op.Now,ItemKind,changes,terms);
            commandHash=CommandSha256(command);
            eventId=_speedups.Inventory.Write(db,tx,command,Apply).ItemEventId;
        }
        else Apply();
        tx.Commit();
        var info=op.IncludePools?TavernInfo(account,character):null;
        return new(operation,key,eventId,op.GemsAfter,heroes.Select(h=>_codec.ProtocolFields(h)).ToArray(),ack,
            info is null?null:((object[])info["Pools"]!).Cast<Dictionary<string,object?>>().ToArray())
            {LegendInfo=info?.GetValueOrDefault("LtInfo") as Dictionary<string,object?>};
    }

    // v2 columns: Pity (draws since the last Reset=1 group), legend chest progress/chests and daily legend draws.
    private sealed record TavernState(long Next,long Day,int Used,long Draws,int Pity=0,int BoxProgress=0,int Boxes=0,long DailyDay=0,int DailyUsed=0);
    private sealed class Operation(LocalCommanderStore store,NpgsqlConnection db,NpgsqlTransaction tx,long character,long now):ILocalCommanderOperation
    {
        public long Now=>now;
        public NpgsqlConnection Db=>db;
        public NpgsqlTransaction Tx=>tx;
        public long Character=>character;
        public IReadOnlyCollection<int> HeroIds=>Heroes().Keys;
        // Read without marking the hero as changed (no HeroUpdateNtf, no overlay write).
        public JsonObject? PeekHero(int heroId)=>Heroes().TryGetValue(heroId,out var hero)?hero:null;
        public bool IncludePools {get;set;}
        private Dictionary<int,JsonObject>? _heroes;
        private readonly HashSet<int> _changed=[];
        private readonly Dictionary<int,(long Before,long After)> _items=new();
        private readonly Dictionary<int,TavernState> _tavern=new();
        private readonly HashSet<int> _tavernChanged=[];
        public long? GemsBefore {get;private set;}
        public long? GemsAfter {get;private set;}
        public IEnumerable<JsonObject> Changed=>_changed.Order().Select(id=>Heroes()[id]);
        public int HallLevel=>Scalar(db,tx,"SELECT level FROM buildings WHERE character_id=$1 AND kind='city_hall' ORDER BY id LIMIT 1",character) is int level?level:
            throw new InvalidDataException("Owned City Hall required");
        public int TavernLevel=>(int)(Scalar(db,tx,"SELECT coalesce(max(level),0) FROM buildings WHERE character_id=$1 AND kind=$2",character,LocalCommanderRules.TavernBuildingType.ToString(CultureInfo.InvariantCulture))??0);
        // Highest finished level of a building type (a building under construction from level 0 has level 0).
        public int BuildingLevel(int type)=>(int)(Scalar(db,tx,"SELECT coalesce(max(level),0) FROM buildings WHERE character_id=$1 AND kind=$2",character,type.ToString(CultureInfo.InvariantCulture))??0);
        private Dictionary<int,JsonObject> Heroes()
        {
            if(_heroes is not null)return _heroes;
            _heroes=new();
            using(var c=Cmd(db,tx,"SELECT hero_id,realm_schema,message::text FROM native_hero_state WHERE character_id=$1",character))
            using(var r=c.ExecuteReader())
                while(r.Read())
                {
                    if(r.GetInt64(1)!=0)throw new NotSupportedException("Nonzero hero realm schema has no commander rule");
                    _heroes[r.GetInt32(0)]=JsonNode.Parse(r.GetString(2))!.AsObject();
                }
            using(var c=Cmd(db,tx,"SELECT hero_id,message::text FROM local_commander_heroes WHERE character_id=$1",character))
            using(var r=c.ExecuteReader())while(r.Read())_heroes[r.GetInt32(0)]=JsonNode.Parse(r.GetString(1))!.AsObject();
            return _heroes;
        }
        public bool HasHero(int heroId)=>Heroes().ContainsKey(heroId);
        public JsonObject Hero(int heroId)
        {
            if(!Heroes().TryGetValue(heroId,out var hero))throw new LocalCommanderDeniedException(LocalCommanderRules.HeroNotFound,"hero-not-owned");
            _changed.Add(heroId);return hero;
        }
        public void AddHero(JsonObject hero)
        {
            var id=LocalCommanderRules.Id(hero);
            if(!Heroes().TryAdd(id,hero))throw new InvalidOperationException("Hero already owned");
            _changed.Add(id);
        }
        public long Item(int id)
        {
            if(_items.TryGetValue(id,out var known))return known.After;
            long count=0;
            using(var c=Cmd(db,tx,"SELECT item_count,expire_raw FROM native_item_state WHERE character_id=$1 AND item_id=$2",character,id))
            using(var r=c.ExecuteReader())
                if(r.Read())
                {
                    if(!r.IsDBNull(1))throw new LocalCommanderDeniedException(LocalCommanderRules.Forbidden,"item-expiry-unknown");
                    count=r.GetInt64(0);
                }
            _items[id]=(count,count);return count;
        }
        public void ChangeItem(int id,long delta)
        {
            var current=Item(id);var after=checked(current+delta);
            if(after<0)throw new LocalCommanderDeniedException(LocalCommanderRules.ItemNotEnough,"items-insufficient");
            _items[id]=(_items[id].Before,after);
        }
        public NativeItemCountChange[] ItemChanges()=>_items.Where(p=>p.Value.Before!=p.Value.After).OrderBy(p=>p.Key)
            .Select(p=>new NativeItemCountChange(p.Key,p.Value.Before,p.Value.After)).ToArray();
        public void SpendGems(long amount)
        {
            if(amount<=0)throw new InvalidDataException("Positive gem price required");
            GemsBefore??=Scalar(db,tx,"SELECT amount FROM resources WHERE character_id=$1 AND kind='gems'",character) as long? ?? throw new InvalidDataException("Owned gem balance required");
            var current=GemsAfter??GemsBefore.Value;
            if(current<amount)throw new LocalCommanderDeniedException(LocalCommanderRules.ResourceNotEnough,"gems-insufficient");
            GemsAfter=current-amount;
        }
        public void WriteGems()
        {
            if(GemsAfter is not { } after)return;
            if(Exec(db,tx,"UPDATE resources SET amount=$3 WHERE character_id=$1 AND kind='gems' AND amount=$2",character,GemsBefore!.Value,after)!=1)
                throw new InvalidDataException("Owned gem balance changed");
            LocalProgressBus.Record(db,tx,character,"gems_spent",GemsBefore.Value-after,"local-commander",Guid.NewGuid().ToString("N"),occurredMs:now); // E2 bus
        }
        public TavernState Tavern(int mode)
        {
            if(_tavern.TryGetValue(mode,out var known))return known;
            TavernState state=new(0,now/86_400_000,0,0);
            using(var c=Cmd(db,tx,"SELECT next_free_ms,free_day,free_used,draws,pity,box_progress,boxes,daily_day,daily_used FROM local_commander_tavern WHERE character_id=$1 AND mode=$2",character,mode))
            using(var r=c.ExecuteReader())if(r.Read())state=new(r.GetInt64(0),r.GetInt64(1),r.GetInt32(2),r.GetInt64(3),r.GetInt32(4),r.GetInt32(5),r.GetInt32(6),r.GetInt64(7),r.GetInt32(8));
            _tavern[mode]=state;return state;
        }
        public void SetTavern(int mode,TavernState state){_tavern[mode]=state;_tavernChanged.Add(mode);}
        public void WriteTavern()
        {
            foreach(var mode in _tavernChanged.Order())
            {
                var s=_tavern[mode];
                Exec(db,tx,"""
                    INSERT INTO local_commander_tavern(character_id,mode,next_free_ms,free_day,free_used,draws,pity,box_progress,boxes,daily_day,daily_used) VALUES($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11)
                    ON CONFLICT(character_id,mode) DO UPDATE SET next_free_ms=excluded.next_free_ms,free_day=excluded.free_day,free_used=excluded.free_used,draws=excluded.draws,
                      pity=excluded.pity,box_progress=excluded.box_progress,boxes=excluded.boxes,daily_day=excluded.daily_day,daily_used=excluded.daily_used
                    """,character,mode,s.Next,s.Day,s.Used,s.Draws,s.Pity,s.BoxProgress,s.Boxes,s.DailyDay,s.DailyUsed);
            }
        }
        // local-commanders-v2 legend shop purchases of the current refresh period.
        private readonly Dictionary<(long Period,int Item),long> _shop=new();
        private readonly HashSet<(long Period,int Item)> _shopChanged=[];
        public long ShopBought(long period,int item)
        {
            if(_shop.TryGetValue((period,item),out var known))return known;
            var bought=Scalar(db,tx,"SELECT bought FROM local_commander_legend_shop WHERE character_id=$1 AND period=$2 AND item_id=$3",character,period,item) as long? ?? 0;
            _shop[(period,item)]=bought;return bought;
        }
        public void SetShopBought(long period,int item,long bought){_shop[(period,item)]=bought;_shopChanged.Add((period,item));}
        public void WriteShop()
        {
            foreach(var k in _shopChanged)
                Exec(db,tx,"""
                    INSERT INTO local_commander_legend_shop(character_id,period,item_id,bought) VALUES($1,$2,$3,$4)
                    ON CONFLICT(character_id,period,item_id) DO UPDATE SET bought=excluded.bought
                    """,character,k.Period,k.Item,_shop[k]);
        }
        // Original HeroPool shape: silver shows remaining daily free draws; gold one
        // free draw per original Free1CD; the equipment pool stays closed (v1) or opens with
        // commanders.v2.equipmentTavern (free per Free3CD). v2 legend pools 4/5 carry the
        // daily limit and Version 1 (client TavernHandler.IsLegendTavernOpen).
        public List<Dictionary<string,object?>> Pools()
        {
            var rules=store.Rules;
            var level=Math.Max(1,TavernLevel);var tavern=rules.Tavern(level);var day=now/86_400_000;
            var silver=Tavern(LocalCommanderRules.NormalPool);var used=silver.Day==day?silver.Used:0;var left=Math.Max(0,tavern.SilverFreeTimes-used);
            var gold=Tavern(LocalCommanderRules.SeniorPool);
            var equip=Tavern(LocalCommanderRules.EquipPool);var equipOpen=rules.IsDrawMode(LocalCommanderRules.EquipPool);
            var pools=new List<Dictionary<string,object?>>
            {
                Pool(LocalCommanderRules.NormalPool,left>0?silver.Next:(day+1)*86_400_000,left),
                Pool(LocalCommanderRules.SeniorPool,gold.Next,now>=gold.Next?1:0),
                equipOpen?Pool(LocalCommanderRules.EquipPool,equip.Next,now>=equip.Next?1:0):Pool(LocalCommanderRules.EquipPool,(day+36_500)*86_400_000,0)
            };
            foreach(var mode in rules.Settings.V2.Legend.Modes.Where(m=>rules.Legend.IsLegend(m) && rules.IsDrawMode(m)))
            {
                var s=Tavern(mode);var max=rules.Settings.V2.Legend.DailyLimit;var today=s.DailyDay==day?s.DailyUsed:0;
                var pool=Pool(mode,s.Next,now>=s.Next?1:0);
                pool["DailyLeftTimes"]=Math.Max(0,max-today);pool["DailyMaxTimes"]=max;pool["Version"]=1;
                pools.Add(pool);
            }
            return pools;
            static Dictionary<string,object?> Pool(int mode,long next,long free)=>new(){["Mode"]=mode,["NextFreeTime"]=next,["FreeTimes"]=free};
        }
        public Dictionary<string,object?>? LegendInfo()
        {
            var rules=store.Rules;
            if(!rules.Legend.IsLegend(LocalLegendTavern.LegendPool) || !rules.IsDrawMode(LocalLegendTavern.LegendPool))return null;
            var s=Tavern(LocalLegendTavern.LegendPool);return rules.Legend.Info(s.Boxes,s.BoxProgress);
        }
    }

    private static void Owner(NpgsqlConnection db,NpgsqlTransaction tx,long account,long character,bool locked)
    {
        if(account<1 || character<1 || Scalar(db,tx,"SELECT id FROM characters WHERE id=$1 AND account_id=$2"+(locked?" FOR UPDATE":""),character,account) is not long)
            throw new UnauthorizedAccessException("Foreign commander character");
    }
    private static NpgsqlCommand Cmd(NpgsqlConnection db,NpgsqlTransaction tx,string sql,params object[] args)
    {var c=new NpgsqlCommand(sql,db,tx);foreach(var a in args)if(a is NpgsqlParameter p)c.Parameters.Add(p);else c.Parameters.AddWithValue(a);return c;}
    private static NpgsqlParameter Big(long? v)=>new(){NpgsqlDbType=NpgsqlTypes.NpgsqlDbType.Bigint,Value=v.HasValue?v.Value:DBNull.Value};
    private static NpgsqlParameter Text(string? v)=>new(){NpgsqlDbType=NpgsqlTypes.NpgsqlDbType.Text,Value=(object?)v??DBNull.Value};
    private static object? Scalar(NpgsqlConnection db,NpgsqlTransaction tx,string sql,params object[] args){using var c=Cmd(db,tx,sql,args);return c.ExecuteScalar();}
    private static int Exec(NpgsqlConnection db,NpgsqlTransaction tx,string sql,params object[] args){using var c=Cmd(db,tx,sql,args);return c.ExecuteNonQuery();}
    private static JsonObject Info(int id,long count)=>new(){["Id"]=id,["Cnt"]=count};
}
