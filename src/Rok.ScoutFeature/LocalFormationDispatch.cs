using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Npgsql;

// Own rule local-formation-dispatch-v1 (docs/local-rules/formation.md, "Entsenden"): dispatch quests of the Formation
// building from level 10 (client FormationDispatchHandler, UIObjectFormationDispatchPage/-HerosPage). Original inputs:
//  - buildingfunction_formation: DispatchTimes (dispatches per day = DispatchMax), DispatchUp (0.03/0.05/0.07/0.08 =
//    the shown chance of an orange quest, used as tier 1..4), UnlockFunction "…,2" (dispatch unlocked, level 10).
//  - quests_formation_dispatch_quest: per quest class (= CfgId row) CondNum, HeroNum, ApCost, TimeCost.
//  - quests_formation_dispatch_info Type 1: shown quest quality chances (ORANGE/PURPLE/BLUE) Value1..4 per tier.
//  - quests_formation_dispatch_conds: hero conditions per class ({hero_level|hero_rare|hero_awake|hero_talent,v,op},
//    CondCount = number of chosen commanders that must meet it; checked exactly like FormationDispatchQuest.CheckCond).
//  - quests_formation_dispatch_title: DTextId; quests_formation_dispatch_reward: DRewardId (shown reward, Odd weights,
//    Class 2..4 = quest class, Class -1 = dispatch chest, OldList 0 = current list).
// Own rules (the original server logic is not in the client): quality by the shown chances of the building tier, CondNum
// conditions of distinct condition types, the reward row drawn by Odd (war books only of the three selected formations
// when the player selected three, like the "specific" probability list Source 3/4), the reward is exactly the shown row,
// daily refresh at 00:00 UTC, DispatchMax - DispatchDone + 2 open quests, one dispatch point per claimed quest and a
// chest (Class -1 row) per OneGiftPoint points, AP of the quest class spent at the start, commanders bound until claimed.
public sealed class LocalFormationDispatchRules
{
    public const string Revision="local-formation-dispatch-v1";
    public const int DefaultChestPoints=5,ExtraQuests=2,ChestQuestId=-1,UnlockFunction=2;
    // FormationDispatchHandler QuestStateNormal/Progress/Awardable/Finish (Lua lines 4-7).
    public const int StateNormal=0,StateProgress=1,StateAwardable=2,StateFinish=3;
    // Original .ErrorCode values: GsBadQuestId, QuestStatusError, QuestInPorgress, QuestCreditsOut (proto 9/0 shows
    // LC_FORMATION_DISPATCH_NOTICE_TIMESOUT), FormationHeroNotMatch, FormationDispatchHeroRepeat, PVEAPNotEnough.
    public const int BadQuestId=157,QuestStatusError=9111,QuestInProgress=9112,QuestCreditsOut=9113,HeroNotMatch=7026,HeroRepeat=13010,PveApNotEnough=1022;
    public sealed record Quest(int Id,int Class,int CondNum,int HeroNum,double ApCost,long TimeCost);
    public sealed record Cond(int Id,int Class,string Type,int Value,string Op,int Count);
    public sealed record Reward(int Id,int Class,int Group,int Type,int ItemId,long ItemNum,int Odd,int OldList,int BoxGacha,int ItemShow);
    public sealed record Level(int Times,double Up,bool Unlocked);

    public IReadOnlyDictionary<int,Quest> Quests {get;}            // by CfgId
    public IReadOnlyDictionary<int,Quest> QuestsByClass {get;}
    public IReadOnlyDictionary<int,Cond> Conds {get;}
    public IReadOnlyDictionary<int,Reward> Rewards {get;}
    public IReadOnlyList<int> Titles {get;}
    public IReadOnlyDictionary<int,Level> Levels {get;}
    public IReadOnlyList<double> Tiers {get;}
    public IReadOnlyList<(int Class,double[] Chances)> Qualities {get;}
    private readonly Func<int,bool> _isBook;

    public LocalFormationDispatchRules(Func<string,Dictionary<string,JsonElement>[]> table,LocalWarBookRules books)
    {
        static int I(Dictionary<string,JsonElement> r,string k)=>r.TryGetValue(k,out var v) && v.ValueKind==JsonValueKind.Number?(int)v.GetDouble():0;
        static double D(Dictionary<string,JsonElement> r,string k)=>r.TryGetValue(k,out var v) && v.ValueKind==JsonValueKind.Number?v.GetDouble():0;
        static string S(Dictionary<string,JsonElement> r,string k)=>r.TryGetValue(k,out var v) && v.ValueKind==JsonValueKind.String?v.GetString()??"":"";
        _isBook=books.IsWarBook;
        Quests=table("quests_formation_dispatch_quest").Select(r=>new Quest(I(r,"ID"),I(r,"Class"),I(r,"CondNum"),I(r,"HeroNum"),D(r,"ApCost"),(long)D(r,"TimeCost")))
            .ToDictionary(q=>q.Id);
        QuestsByClass=Quests.Values.ToDictionary(q=>q.Class);
        var pattern=new Regex(@"^\{hero_([a-z]+),(\d+),([<>=]+)\}$",RegexOptions.CultureInvariant);
        Conds=table("quests_formation_dispatch_conds").Select(r=>
        {
            var m=pattern.Match(S(r,"Cond"));
            if(!m.Success || m.Groups[1].Value!=S(r,"ConType") || m.Groups[3].Value is not ("<" or ">" or "<=" or ">=" or "="))
                throw new InvalidDataException("Original dispatch condition differs from local-formation-dispatch-v1: "+S(r,"Cond"));
            return new Cond(I(r,"Id"),I(r,"Class"),S(r,"ConType"),int.Parse(m.Groups[2].Value,CultureInfo.InvariantCulture),m.Groups[3].Value,I(r,"CondCount"));
        }).ToDictionary(c=>c.Id);
        Rewards=table("quests_formation_dispatch_reward").Select(r=>new Reward(I(r,"Id"),I(r,"Class"),I(r,"Group"),I(r,"Type"),I(r,"ItemID"),I(r,"ItemNum"),
            I(r,"Odd"),I(r,"OldList"),I(r,"BoxGacha"),I(r,"ItemShow"))).ToDictionary(r=>r.Id);
        Titles=table("quests_formation_dispatch_title").Select(r=>I(r,"Id")).Order().ToArray();
        Levels=table("buildingfunction_formation").ToDictionary(r=>I(r,"Level"),r=>new Level(I(r,"DispatchTimes"),D(r,"DispatchUp"),
            S(r,"UnlockFunction").Split(',',StringSplitOptions.TrimEntries|StringSplitOptions.RemoveEmptyEntries).Contains(UnlockFunction.ToString(CultureInfo.InvariantCulture))));
        Tiers=Levels.Values.Where(l=>l.Unlocked && l.Up>0).Select(l=>l.Up).Distinct().Order().ToArray();
        // FormationDispatchHandler.GetProbabilityList: info Type 1 = quest quality chances (questQuestProbList).
        var classOf=new Dictionary<string,int>{["ORANGE"]=4,["PURPLE"]=3,["BLUE"]=2};
        Qualities=table("quests_formation_dispatch_info").Where(r=>I(r,"Type")==1).OrderBy(r=>I(r,"ID")).Select(r=>
        {
            var name=S(r,"LC_D");var suffix=name[(name.LastIndexOf('_')+1)..];
            if(!classOf.TryGetValue(suffix,out var cls))throw new InvalidDataException("Unknown dispatch quality "+name);
            return(cls,Enumerable.Range(1,4).Select(n=>D(r,"Value"+n)).ToArray());
        }).ToArray();
        // Shape checks: the rule needs exactly these original inputs.
        if(Qualities.Count!=3 || Tiers.Count!=4 || Enumerable.Range(0,4).Any(t=>Math.Abs(Qualities.Sum(q=>q.Chances[t])-1)>1e-9) ||
           Qualities.Any(q=>!QuestsByClass.ContainsKey(q.Class)) || Titles.Count==0 ||
           Conds.Values.Any(c=>c.Type is not ("level" or "rare" or "awake" or "talent")) ||
           Qualities.Any(q=>!Conds.Values.Any(c=>c.Class==q.Class) || !Current(q.Class).Any()) || !Current(-1).Any() ||
           Rewards.Values.Where(r=>r.OldList==0 && r.Odd>0).Any(r=>r.ItemNum<1 || r.ItemId<=0))
            throw new InvalidDataException("Original dispatch tables differ from local-formation-dispatch-v1");
    }
    public bool IsBook(int item)=>_isBook(item);
    // Rows of the current reward list (OldList 0) of a quest class (-1 = chest) with a positive weight.
    public IEnumerable<Reward> Current(int cls)=>Rewards.Values.Where(r=>r.Class==cls && r.OldList==0 && r.Odd>0).OrderBy(r=>r.Id);
    public bool Open(int level)=>Levels.TryGetValue(level,out var l) && l.Unlocked && l.Times>0;
    public int Max(int level)=>Open(level)?Levels[level].Times:0;
    public int Tier(int level)=>Open(level)?Math.Max(0,Tiers.ToList().IndexOf(Levels[level].Up)):0;
    public static long Duration(Quest quest,double factor)=>Math.Max(1L,(long)Math.Round(quest.TimeCost*factor,MidpointRounding.AwayFromZero));

    private static T Weighted<T>(IReadOnlyList<T> items,Func<T,long> weight,Func<int,int> random)
    {
        var total=items.Sum(weight);
        if(total<=0 || total>int.MaxValue)throw new InvalidDataException("Dispatch draw without weights");
        var pick=(long)random((int)total);
        foreach(var item in items){var w=weight(item);if(pick<w)return item;pick-=w;}
        return items[^1];
    }
    public int DrawClass(int level,Func<int,int> random)=>Weighted(Qualities,q=>(long)Math.Round(q.Chances[Tier(level)]*1_000_000),random).Class;
    // CondNum conditions of distinct condition types (types drawn uniformly, then one row of each type uniformly).
    public int[] DrawConds(int cls,Func<int,int> random)
    {
        var pool=Conds.Values.Where(c=>c.Class==cls).OrderBy(c=>c.Id).ToArray();
        var types=pool.Select(c=>c.Type).Distinct().Order(StringComparer.Ordinal).ToList();
        var result=new List<int>();
        for(var n=0;n<QuestsByClass[cls].CondNum && types.Count>0;n++)
        {
            var type=types[random(types.Count)];types.Remove(type);
            var rows=pool.Where(c=>c.Type==type).ToArray();
            result.Add(rows[random(rows.Length)].Id);
        }
        return result.Order().ToArray();
    }
    // Reward row of a quest class or the chest (-1). keepBook: war books allowed by the formation selection.
    public Reward DrawReward(int cls,Func<int,bool> keepBook,Func<int,int> random)
    {
        var rows=Current(cls).ToList();
        var kept=rows.Where(r=>!IsBook(r.ItemId) || keepBook(r.ItemId)).ToList();
        if(kept.Any(r=>IsBook(r.ItemId)))rows=kept;
        return Weighted(rows,r=>r.Odd,random);
    }
    public int DrawTitle(Func<int,int> random)=>Titles[random(Titles.Count)];

    // FormationDispatchQuest.CompOp / CheckCond (Lua 508-547): level = HeroInfo.Level, rare = hero_Hero(star 1).Rare,
    // awake = Awaked ? 1 : 0, talent = any of talent_hero TalentTree1..3 matches.
    public static bool Compare(string op,int a,int b)=>op switch{"<"=>a<b,">"=>a>b,"<="=>a<=b,">="=>a>=b,"="=>a==b,_=>false};
    public static bool Meets(Cond cond,JsonObject hero,int rarity,IReadOnlySet<int> trees)=>cond.Type switch
    {
        "level"=>Compare(cond.Op,LocalCommanderRules.Int(hero,"Level"),cond.Value),
        "rare"=>Compare(cond.Op,rarity,cond.Value),
        "awake"=>Compare(cond.Op,hero["Awaked"]?.GetValue<bool>()==true?1:0,cond.Value),
        "talent"=>trees.Any(t=>Compare(cond.Op,t,cond.Value)),
        _=>false
    };
}

public sealed class LocalFormationDispatchStore(string connection,LocalFormationDispatchRules rules,LocalWarBookStore books,LocalFormationSettings settings)
{
    public static LocalFormationDispatchStore? Current {get;set;}
    public const string SchemaSql="""
        CREATE TABLE IF NOT EXISTS local_formation_dispatch(
          character_id bigint PRIMARY KEY REFERENCES characters(id),day bigint NOT NULL,done integer NOT NULL CHECK(done>=0),
          gift_point integer NOT NULL CHECK(gift_point>=0),next_quest_id integer NOT NULL CHECK(next_quest_id>=0),quests jsonb NOT NULL,
          revision text NOT NULL,updated_ms bigint NOT NULL);
        """;
    public LocalFormationDispatchRules Rules=>rules;
    public LocalFormationSettings Settings=>settings;
    public static void InitializeSchema(string connection)
    {
        using var db=new NpgsqlConnection(connection);db.Open();using var tx=db.BeginTransaction();
        using(var c=new NpgsqlCommand("SELECT pg_advisory_xact_lock(726519049)",db,tx))c.ExecuteScalar();
        using(var c=new NpgsqlCommand(SchemaSql,db,tx))c.ExecuteNonQuery();
        tx.Commit();
    }

    public sealed class State
    {
        public long Day {get;set;}=-1;
        public int Done {get;set;}
        public int Gift {get;set;}
        public int NextId {get;set;}
        public List<JsonObject> Quests {get;}=[];
    }
    private static NpgsqlCommand Cmd(NpgsqlConnection db,NpgsqlTransaction? tx,string sql,params object[] args)
    {var c=new NpgsqlCommand(sql,db,tx);foreach(var a in args)c.Parameters.AddWithValue(a);return c;}
    private static State Load(NpgsqlConnection db,NpgsqlTransaction tx,long character)
    {
        var s=new State();
        using var c=Cmd(db,tx,"SELECT day,done,gift_point,next_quest_id,quests::text FROM local_formation_dispatch WHERE character_id=$1 FOR UPDATE",character);
        using var r=c.ExecuteReader();
        if(!r.Read())return s;
        s.Day=r.GetInt64(0);s.Done=r.GetInt32(1);s.Gift=r.GetInt32(2);s.NextId=r.GetInt32(3);
        s.Quests.AddRange(JsonNode.Parse(r.GetString(4))!.AsArray().Select(q=>q!.AsObject().DeepClone().AsObject()));
        return s;
    }
    private static void Save(NpgsqlConnection db,NpgsqlTransaction tx,long character,State s,long now)
    {
        using var c=Cmd(db,tx,"""
            INSERT INTO local_formation_dispatch(character_id,day,done,gift_point,next_quest_id,quests,revision,updated_ms) VALUES($1,$2,$3,$4,$5,$6::jsonb,$7,$8)
            ON CONFLICT(character_id) DO UPDATE SET day=excluded.day,done=excluded.done,gift_point=excluded.gift_point,next_quest_id=excluded.next_quest_id,
              quests=excluded.quests,revision=excluded.revision,updated_ms=excluded.updated_ms
            """,character,s.Day,s.Done,s.Gift,s.NextId,new JsonArray(s.Quests.Select(q=>(JsonNode)q.DeepClone()).ToArray()).ToJsonString(),
            LocalFormationDispatchRules.Revision,now);
        c.ExecuteNonQuery();
    }
    private static int[] Selection(NpgsqlConnection db,NpgsqlTransaction tx,long character)
    {using var c=Cmd(db,tx,"SELECT formations FROM local_formation_select WHERE character_id=$1",character);return c.ExecuteScalar() is int[] ids?ids:[];}
    private static int Level(NpgsqlConnection db,NpgsqlTransaction tx,long character,int type)
    {
        using var c=Cmd(db,tx,"SELECT coalesce(max(level),0) FROM buildings WHERE character_id=$1 AND kind=$2",character,type.ToString(CultureInfo.InvariantCulture));
        return Convert.ToInt32(c.ExecuteScalar(),CultureInfo.InvariantCulture);
    }
    public static int St(JsonObject q)=>q["St"]!.GetValue<int>();
    public static int Id(JsonObject q)=>q["QuestId"]!.GetValue<int>();
    public bool Open(int heroKvkState,int level)=>heroKvkState>=LocalFormationRules.MinHeroKvkState && rules.Open(level);

    // War books of the selected formations only when three formations are selected (client GetProbabilityList / GetChestPreviewItems).
    private Func<int,bool> KeepBook(int[] selection)=>selection.Length<3?_=>true
        :item=>selection.Any(f=>books.Formation.SameClass(books.Rules.Books[item].Formation,f));

    // Daily refresh (00:00 UTC) and top-up of open quests; returns (day rolled, new quest ids).
    public (bool Rolled,List<int> Created) Refresh(State s,int level,long now,int[] selection)
    {
        var day=LocalWarBookStore.Day(now);var rolled=false;
        if(s.Day!=day)
        {
            // Started quests (progress/awardable) stay until claimed; open and finished ones are replaced.
            s.Quests.RemoveAll(q=>St(q) is LocalFormationDispatchRules.StateNormal or LocalFormationDispatchRules.StateFinish);
            rolled=s.Day>=0;s.Day=day;s.Done=0;
        }
        var created=new List<int>();
        var target=Math.Max(0,rules.Max(level)-s.Done)+LocalFormationDispatchRules.ExtraQuests;
        var open=s.Quests.Count(q=>St(q)==LocalFormationDispatchRules.StateNormal);
        for(;open<target;open++)
        {
            var cls=rules.DrawClass(level,books.Random);var quest=rules.QuestsByClass[cls];
            var reward=rules.DrawReward(cls,KeepBook(selection),books.Random);
            var id=++s.NextId;created.Add(id);
            s.Quests.Add(new JsonObject
            {
                ["CfgId"]=quest.Id,["QuestId"]=id,["Heroes"]=new JsonArray(),
                ["HeroCond"]=new JsonArray(rules.DrawConds(cls,books.Random).Select(c=>(JsonNode)c).ToArray()),
                ["St"]=LocalFormationDispatchRules.StateNormal,["StartS"]=0L,
                ["Duration"]=LocalFormationDispatchRules.Duration(quest,settings.DispatchTimeFactor),
                ["DRewardId"]=reward.Id,["DTextId"]=rules.DrawTitle(books.Random)
            });
        }
        return(rolled,created);
    }
    // FormationDispatchDetail (Lua HandleDispatchDetail lines 59-63, 103-107): times in seconds.
    public JsonObject Detail(State s,int level,IEnumerable<JsonObject>? finished=null)=>new()
    {
        ["NextRefreshS"]=(s.Day+1)*86_400L,
        ["Dispatches"]=new JsonArray(s.Quests.Concat(finished??[]).Select(q=>(JsonNode)q.DeepClone()).ToArray()),
        ["DispatchMax"]=rules.Max(level),["DispatchDone"]=s.Done,
        ["OneGiftPoint"]=settings.DispatchChestPoints,["GiftPoint"]=s.Gift
    };
    // ApiFormationDispatchDetailNtf: ActionQuestId/NewQuestId drive the incremental update (Lua 65-99); both empty = full list.
    public JsonObject Notice(State s,int level,IEnumerable<int> action,IEnumerable<int> created,IEnumerable<JsonObject>? finished=null)=>new()
    {
        ["Open"]=true,["Detail"]=Detail(s,level,finished),
        ["ActionQuestId"]=new JsonArray(action.Select(i=>(JsonNode)i).ToArray()),["NewQuestId"]=new JsonArray(created.Select(i=>(JsonNode)i).ToArray())
    };
    public static Dictionary<string,object?> Closed()=>new(){["Open"]=false,["ActionQuestId"]=Array.Empty<int>(),["NewQuestId"]=Array.Empty<int>()};

    // ApiFormationDispatchDetailReq (every login, building level-up, refresh countdown): generates/refreshes and lists.
    public Dictionary<string,object?> Read(long account,long character,int heroKvkState)
    {
        using var db=new NpgsqlConnection(connection);db.Open();using var tx=db.BeginTransaction();
        using(var c=Cmd(db,tx,"SELECT EXISTS(SELECT 1 FROM characters WHERE id=$1 AND account_id=$2)",character,account))
            if(c.ExecuteScalar() is not true)throw new UnauthorizedAccessException("Character does not belong to the account");
        using(var c=Cmd(db,tx,"SELECT id FROM characters WHERE id=$1 FOR UPDATE",character))c.ExecuteScalar();
        var level=Level(db,tx,character,books.Formation.Settings.BuildingType);
        if(!Open(heroKvkState,level)){tx.Commit();return Closed();}
        var s=Load(db,tx,character);var now=books.NowMs;
        Refresh(s,level,now,Selection(db,tx,character));
        Save(db,tx,character,s,now);
        var notice=Notice(s,level,[],[]);
        tx.Commit();
        return LocalWarBookWire.Fields(notice);
    }

    // ApiFormationDispatchQuestStartReq {Quests[{QuestId, HeroList, CfgId}], OneClick}: every quest open, commanders owned,
    // at home, not bound by another dispatch, at most HeroNum, all conditions met; AP of the quest classes; DispatchDone + n.
    public LocalCommanderResult Start(long account,long character,string key,int heroKvkState,IReadOnlyList<(int QuestId,int CfgId,int[] Heroes)> quests,
        Func<NpgsqlConnection,NpgsqlTransaction,long,double,bool> spendActionPoints)=>books.Commanders.ExecuteExternal(account,character,key,"formation-dispatch-start",
        new JsonObject{["Quests"]=new JsonArray(quests.Select(q=>(JsonNode)new JsonObject{["QuestId"]=q.QuestId,["CfgId"]=q.CfgId,
            ["Heroes"]=new JsonArray(q.Heroes.Select(h=>(JsonNode)h).ToArray())}).ToArray()),["HeroKvkState"]=heroKvkState,["Revision"]=LocalFormationDispatchRules.Revision},op=>
    {
        var level=op.BuildingLevel(books.Formation.Settings.BuildingType);
        if(!Open(heroKvkState,level))throw new LocalCommanderDeniedException(LocalFormationRules.FormationNotOpen,"dispatch-locked");
        if(quests.Count==0 || quests.Select(q=>q.QuestId).Distinct().Count()!=quests.Count)throw new LocalCommanderDeniedException(LocalFormationRules.BadParam,"dispatch-quests");
        var s=Load(op.Db,op.Tx,character);
        var (rolled,created)=Refresh(s,level,op.Now,Selection(op.Db,op.Tx,character));
        if(s.Done+quests.Count>rules.Max(level))throw new LocalCommanderDeniedException(LocalFormationDispatchRules.QuestCreditsOut,"dispatch-times");
        var bound=s.Quests.Where(q=>St(q)==LocalFormationDispatchRules.StateProgress).SelectMany(q=>q["Heroes"]!.AsArray().Select(h=>h!.GetValue<int>())).ToHashSet();
        double ap=0;var started=new List<(JsonObject Quest,int[] Heroes)>();
        foreach(var (questId,cfgId,heroes) in quests)
        {
            var q=s.Quests.FirstOrDefault(x=>Id(x)==questId)??throw new LocalCommanderDeniedException(LocalFormationDispatchRules.BadQuestId,"dispatch-quest-unknown");
            if(cfgId!=0 && cfgId!=q["CfgId"]!.GetValue<int>())throw new LocalCommanderDeniedException(LocalFormationDispatchRules.BadQuestId,"dispatch-cfg");
            if(St(q)!=LocalFormationDispatchRules.StateNormal)throw new LocalCommanderDeniedException(LocalFormationDispatchRules.QuestStatusError,"dispatch-not-open");
            var cfg=rules.Quests[q["CfgId"]!.GetValue<int>()];
            if(heroes.Length<1 || heroes.Length>cfg.HeroNum || heroes.Distinct().Count()!=heroes.Length)
                throw new LocalCommanderDeniedException(LocalFormationDispatchRules.HeroNotMatch,"dispatch-hero-count");
            var docs=new List<(JsonObject Doc,int Id)>();
            foreach(var hero in heroes)
            {
                var doc=op.PeekHero(hero)??throw new LocalCommanderDeniedException(LocalFormationRules.HeroNotFound,"dispatch-hero-not-owned");
                if(doc["State"] is { } state && state.GetValue<int>() is not (0 or 1))throw new LocalCommanderDeniedException(LocalFormationRules.HeroNotHome,"dispatch-hero-not-home");
                if(!bound.Add(hero))throw new LocalCommanderDeniedException(LocalFormationDispatchRules.HeroRepeat,"dispatch-hero-bound");
                docs.Add((doc,hero));
            }
            foreach(var condId in q["HeroCond"]!.AsArray().Select(c=>c!.GetValue<int>()))
            {
                var cond=rules.Conds[condId];
                var met=docs.Count(d=>LocalFormationDispatchRules.Meets(cond,d.Doc,books.Commanders.Rules.Rarity(d.Id),books.Commanders.Rules.TalentTrees(d.Id)));
                if(met<cond.Count)throw new LocalCommanderDeniedException(LocalFormationDispatchRules.HeroNotMatch,"dispatch-condition-"+condId);
            }
            ap+=cfg.ApCost;started.Add((q,heroes));
        }
        if(!spendActionPoints(op.Db,op.Tx,character,ap))throw new LocalCommanderDeniedException(LocalFormationDispatchRules.PveApNotEnough,"dispatch-ap");
        var nowS=op.Now/1000;
        foreach(var (q,heroes) in started)
        {
            q["St"]=LocalFormationDispatchRules.StateProgress;q["StartS"]=nowS;
            q["Duration"]=LocalFormationDispatchRules.Duration(rules.Quests[q["CfgId"]!.GetValue<int>()],settings.DispatchTimeFactor);
            q["Heroes"]=new JsonArray(heroes.Select(h=>(JsonNode)h).ToArray());
        }
        s.Done+=started.Count;
        Save(op.Db,op.Tx,character,s,op.Now);
        var action=rolled?new List<int>():started.Select(x=>Id(x.Quest)).ToList();
        return new JsonObject{["Books"]=new JsonArray(),["PveInfo"]=character,["ApCost"]=ap,
            ["DispatchDetail"]=Notice(s,level,action,rolled?[]:created)};
    });

    // ApiFormationDispatchQuestRewardReq {QuestId}: an awardable quest (start + duration passed) gives its reward row and one
    // dispatch point (refused while the chest is full); QuestId -1 opens the chest when GiftPoint >= OneGiftPoint.
    public LocalCommanderResult Reward(long account,long character,string key,int heroKvkState,int questId)=>books.Commanders.ExecuteExternal(account,character,key,
        "formation-dispatch-reward",new JsonObject{["QuestId"]=questId,["HeroKvkState"]=heroKvkState,["Revision"]=LocalFormationDispatchRules.Revision},op=>
    {
        var level=op.BuildingLevel(books.Formation.Settings.BuildingType);
        if(!Open(heroKvkState,level))throw new LocalCommanderDeniedException(LocalFormationRules.FormationNotOpen,"dispatch-locked");
        var s=Load(op.Db,op.Tx,character);var selection=Selection(op.Db,op.Tx,character);
        var (rolled,created)=Refresh(s,level,op.Now,selection);
        LocalFormationDispatchRules.Reward reward;JsonObject? finished=null;
        if(questId==LocalFormationDispatchRules.ChestQuestId)
        {
            if(s.Gift<settings.DispatchChestPoints)throw new LocalCommanderDeniedException(LocalFormationDispatchRules.QuestStatusError,"dispatch-chest-not-full");
            reward=rules.DrawReward(LocalFormationDispatchRules.ChestQuestId,KeepBook(selection),books.Random);
            s.Gift-=settings.DispatchChestPoints;
        }
        else
        {
            var q=s.Quests.FirstOrDefault(x=>Id(x)==questId)??throw new LocalCommanderDeniedException(LocalFormationDispatchRules.BadQuestId,"dispatch-quest-unknown");
            if(St(q)!=LocalFormationDispatchRules.StateProgress)throw new LocalCommanderDeniedException(LocalFormationDispatchRules.QuestStatusError,"dispatch-not-started");
            if(op.Now/1000<q["StartS"]!.GetValue<long>()+q["Duration"]!.GetValue<long>())
                throw new LocalCommanderDeniedException(LocalFormationDispatchRules.QuestInProgress,"dispatch-running");
            // UIObjectFormationDispatchPage proto 18/2: no claim while the chest is full (LC_FORMATION_DISPATCH_BOX_FULL_NOTICE).
            if(s.Gift>=settings.DispatchChestPoints)throw new LocalCommanderDeniedException(LocalFormationDispatchRules.QuestStatusError,"dispatch-chest-full");
            reward=rules.Rewards[q["DRewardId"]!.GetValue<int>()];
            q["St"]=LocalFormationDispatchRules.StateFinish;s.Gift++;
            s.Quests.Remove(q);finished=q;
        }
        var books2=new List<JsonObject>();var loots=new JsonArray();
        if(rules.IsBook(reward.ItemId))
            for(var n=0;n<reward.ItemNum;n++)books2.Add(books.Grant(op.Db,op.Tx,character,reward.ItemId,"formation-dispatch",op.Now));
        else
        {
            // Own rule: the shown item and count are granted as they are (BoxGacha of the 64052 rows is not drawn).
            op.ChangeItem(reward.ItemId,reward.ItemNum);
            loots.Add(new JsonObject{["Type"]=2,["SubType"]=reward.ItemId,["Value"]=reward.ItemNum});
        }
        Save(op.Db,op.Tx,character,s,op.Now);
        var action=rolled||finished is null?new List<int>():[questId];
        return new JsonObject
        {
            ["Books"]=new JsonArray(books2.Select(b=>(JsonNode)b.DeepClone()).ToArray()),["RewardRow"]=reward.Id,
            ["DispatchDetail"]=Notice(s,level,action,rolled?[]:created,finished is null?null:[finished]),
            ["Reply"]=new JsonObject{["Api"]="ApiFormationDispatchQuestRewardAck",["QuestId"]=new JsonArray(questId),["Loots"]=loots,
                ["Books"]=new JsonArray(books2.Select(b=>(JsonNode)b.DeepClone()).ToArray())}
        };
    });
}
