using System.Globalization;
using System.Text.Json;
using Npgsql;

// Own rule local-item-use-v1 (docs/local-rules/items.md). Section "itemUse" of ROK_LOCAL_GAME_RULES:
//   {"enabled":true,"revision":"local-item-use-v1","chests":true,"choiceChests":true,"actionPoints":true,"renameCost":true}
// Bag uses that the original client sends but no earlier feature answered:
//  - chests (items_items OpType 2/33/37/96 with Target 1 fixed / 2 random) through ApiUseItemReq 100,
//  - choice chests (Target 3 and 4256) through ApiSelectBoxContentReq 97 / ApiSelectBoxOpenReq 99,
//  - action point items (OpType 17) through ApiUseItemReq 100 (ApiPVEInfoNtf 8031),
//  - rename (ApiRenameReq 901): rename item 133 first, otherwise gdconst ITM_Change_Name_Gem gems.
// Every booking is one LocalRewardGranter transaction (ledger local_reward_ledger, inventory kind
// local-reward-r1): the used item is a cost, the content a gain; random results are drawn once and booked.
public sealed record LocalItemUseSettings(string Revision,bool Chests,bool ChoiceChests,bool ActionPoints,bool RenameCost)
{
    public const string Prefix="local-item-use-";
    public static LocalItemUseSettings? Current {get;}=Load(Environment.GetEnvironmentVariable("ROK_LOCAL_GAME_RULES"));
    public static LocalItemUseSettings? Load(string? path)
    {
        if(string.IsNullOrWhiteSpace(path))return null;
        using var doc=JsonDocument.Parse(File.ReadAllBytes(path));
        return Parse(doc.RootElement);
    }
    public static LocalItemUseSettings? Parse(JsonElement root)
    {
        if(!root.TryGetProperty("itemUse",out var s) || !s.GetProperty("enabled").GetBoolean())return null;
        var revision=s.GetProperty("revision").GetString()??"";
        if(!revision.StartsWith(Prefix,StringComparison.Ordinal))throw new InvalidDataException("Item use revision must start with "+Prefix);
        static bool B(JsonElement s,string name)=>s.TryGetProperty(name,out var v) && v.GetBoolean();
        LocalLoot[] group=[];
        if(s.TryGetProperty("groupChests",out var g) && g.GetProperty("enabled").GetBoolean())
        {
            group=g.GetProperty("loots").EnumerateArray().Select(l=>new LocalLoot(l[0].GetInt32(),l[1].GetInt32(),l[2].GetInt64())).ToArray();
            if(group.Length==0 || group.Any(l=>l.Value<=0 || l.Type is not (1 or 2) || l.Type==1 && l.SubType is <1 or >5))
                throw new InvalidDataException("itemUse.groupChests.loots: resource (1,1..5,n) or item (2,id,n) entries required");
        }
        return new(revision,B(s,"chests"),B(s,"choiceChests"),B(s,"actionPoints"),B(s,"renameCost"))
            {Sell=B(s,"sell"),FogItems=B(s,"fogItems"),TrainingCapacity=B(s,"trainingCapacity"),Summons=B(s,"summons"),GroupChestLoots=group};
    }
    // local-item-use-v2 (docs/local-rules/items.md, "local-item-use-v2"): optional switches of the same section.
    public bool Sell {get;init;}
    public bool FogItems {get;init;}
    public bool TrainingCapacity {get;init;}
    public bool Summons {get;init;}
    public LocalLoot[] GroupChestLoots {get;init;}=[];
}

public sealed record LocalItemUseResult(bool Success,int Code,string Reason,LocalLoot[] Loot,LocalRewardResource[] Resources,long ItemEventId,
    (double Before,double After)? ActionPoints=null,string? Name=null)
{
    // local-warbooks-v1: war books created by a war-book chest (ApiWarBooksUpdateNtf before the reward popup).
    public IReadOnlyList<System.Text.Json.Nodes.JsonObject> WarBooks {get;init;}=[];
}

public sealed class LocalItemUseStore
{
    public const string Source="item-use";
    // Original ErrorCode values (message_pb_const): OK 1, BadParam 4, ApiForbid 8, GsResNotEnough 110,
    // GsItemCntLimit 121 ("Du hast nicht genügend Gegenstände."), PlayerNameExist 1013.
    public const int Ok=1,BadParam=4,Forbidden=8,ResNotEnough=110,ItemCntLimit=121;
    public const int MaxCount=9999; // client quantity selector clamps to 1..9999
    public static LocalItemUseStore? Current {get;set;}
    public LocalItemUseSettings Settings {get;}
    public LocalItemUseRules Rules {get;}
    private readonly LocalRewardGranter _rewards;
    private readonly Func<int,int>? _random;
    public long RenameGems {get;}
    public int RenameItem {get;}
    public IReadOnlyDictionary<int,long> ActionPointItems {get;}

    public LocalItemUseStore(LocalItemUseSettings settings,LocalItemUseRules rules,LocalRewardGranter rewards,long renameGems,Func<int,int>? random=null)
    {
        if(!rewards.ItemsEnabled)throw new InvalidDataException("local-item-use-v1 requires the shared item inventory");
        Settings=settings;Rules=rules;_rewards=rewards;_random=random;RenameGems=renameGems;
        // Rename item: items_items ItemID ITM_Change_Name (133). AP items: OpType 17, OpValue AP each.
        RenameItem=rules.Items.Values.Where(r=>r["ItemID"].GetString()=="ITM_Change_Name").Select(r=>r["ID"].GetInt32()).DefaultIfEmpty(133).Min();
        ActionPointItems=rules.Items.Values.Where(r=>r["OpType"].GetInt32()==17 && r["Use"].GetInt32()==1 && r["OpValue"].GetInt64()>0)
            .ToDictionary(r=>r["ID"].GetInt32(),r=>r["OpValue"].GetInt64());
    }

    public bool IsChest(int id)=>Settings.Chests && Rules.Chests.TryGetValue(id,out var c) && c.Kind is LocalItemUseRules.Fixed or LocalItemUseRules.Gacha;
    public bool IsChoice(int id)=>Settings.ChoiceChests && Rules.Chests.TryGetValue(id,out var c) && c.Kind==LocalItemUseRules.Choice;
    public bool IsActionPointItem(int id)=>Settings.ActionPoints && ActionPointItems.ContainsKey(id);

    private static string Key()=>Guid.NewGuid().ToString("N");
    public NpgsqlConnection OpenRewards()=>_rewards.Open();
    // Shared reward booking (also local-shop-extras-v1, LocalShopExtras.cs).
    public LocalRewardGranter Rewards=>_rewards;
    private LocalItemUseResult Book(long account,long character,int item,long count,LocalLoot[] gains,Action<NpgsqlConnection,NpgsqlTransaction>? inTransaction=null,
        object? meta=null,LocalLoot[]? extraCosts=null)
    {
        var costs=new List<LocalLoot>();
        if(count>0)costs.Add(new(2,item,count));
        if(extraCosts is not null)costs.AddRange(extraCosts);
        var result=_rewards.Grant(account,character,Source,item.ToString(CultureInfo.InvariantCulture)+":"+Key(),gains,costs,inTransaction,meta);
        if(!result.Success)
            return new(false,result.Reason switch{"items-not-enough"=>ItemCntLimit,"gems-not-enough" or "resources-not-enough"=>ResNotEnough,"unadmitted-loot"=>Forbidden,_=>Forbidden},
                result.Reason,[],[],0);
        return new(true,Ok,result.Reason,gains,result.Resources,result.ItemEventId);
    }

    // ApiUseItemReq 100 with a fixed or random chest: Cnt chests opened at once, content summed.
    public LocalItemUseResult OpenChest(long account,long character,int item,long count)
    {
        if(!IsChest(item))return new(false,Forbidden,"not-an-admitted-chest",[],[],0);
        if(count is <1 or >MaxCount)return new(false,BadParam,"invalid-count",[],[],0);
        var loot=LocalItemUseRules.Open(Rules.Chests[item],count,_random);
        if(Rules.WarBookChests.Contains(item))
        {
            // local-warbooks-v1: war-book loot becomes war books (local_war_books) in the same booking transaction.
            if(LocalWarBookStore.Current is not { } books)return new(false,Forbidden,"war-books-disabled",[],[],0);
            var bookLoot=loot.Where(l=>l.Type==2 && books.Rules.IsWarBook(l.SubType)).ToArray();
            var created=new List<System.Text.Json.Nodes.JsonObject>();var now=books.NowMs;
            var booked=Book(account,character,item,count,loot.Except(bookLoot).ToArray(),(db,tx)=>
            {
                try{foreach(var l in bookLoot)for(var n=0;n<l.Value;n++)created.Add(books.Grant(db,tx,character,l.SubType,"item-use",now));}
                catch(LocalCommanderDeniedException denied){throw new LocalRewardDenied("war-book-"+denied.Message);}
            },new{rule=Rules.Chests[item].Kind,content=Rules.Chests[item].ContentId,count,warBooks=bookLoot.Sum(l=>l.Value),revision=LocalWarBookRules.Revision});
            return booked.Success?booked with{Loot=loot,WarBooks=created}:booked;
        }
        return Book(account,character,item,count,loot,meta:new{rule=Rules.Chests[item].Kind,content=Rules.Chests[item].ContentId,count});
    }

    // ApiSelectBoxContentReq 97: the original choice list (rewards_select_Rewards, ID = OpValue).
    public LocalLoot[]? ChoiceContent(int item)=>IsChoice(item)?Rules.Chests[item].Choices:null;

    // ApiSelectBoxOpenReq 99: Amount chests, one listed reward (Type, SubType) each, Value x Amount.
    public LocalItemUseResult OpenChoice(long account,long character,int item,long amount,int type,int subType)
    {
        if(!IsChoice(item))return new(false,Forbidden,"not-an-admitted-choice-chest",[],[],0);
        if(amount is <1 or >MaxCount)return new(false,BadParam,"invalid-count",[],[],0);
        var choice=Rules.Chests[item].Choices.FirstOrDefault(c=>c.Type==type && c.SubType==subType);
        if(choice is null)return new(false,BadParam,"not-a-listed-choice",[],[],0);
        LocalLoot gain;
        try{gain=choice with{Value=checked(choice.Value*amount)};}catch(OverflowException){return new(false,BadParam,"choice-overflow",[],[],0);}
        return Book(account,character,item,amount,[gain],meta:new{rule="choice",content=Rules.Chests[item].ContentId,amount,type,subType});
    }

    // ApiUseItemReq 100 with an action point item: AP += OpValue x Cnt (may exceed MaxAP, see AddActionPoints).
    public LocalItemUseResult UseActionPoints(long account,long character,int item,long count,LocalMarchService marches)
    {
        if(!IsActionPointItem(item))return new(false,Forbidden,"not-an-action-point-item",[],[],0);
        if(count is <1 or >MaxCount)return new(false,BadParam,"invalid-count",[],[],0);
        (double Before,double After) ap=default;
        var add=(double)checked(ActionPointItems[item]*count);
        var result=Book(account,character,item,count,[],(db,tx)=>ap=marches.AddActionPoints(db,tx,character,add),new{rule="action-points",count,add});
        return result.Success?result with{ActionPoints=ap}:result;
    }

    // local-item-buffs-v1: ApiUseItemReq 100 with a buff item (OpType 4). Cnt 1, gather items 1-30 (client bag).
    public LocalItemUseResult UseBuff(long account,long character,int item,long count,LocalItemBuffStore buffs)
    {
        if(!buffs.Rules.Items.TryGetValue(item,out var buff))return new(false,Forbidden,"not-a-buff-item",[],[],0);
        if(count<1 || count>buffs.Rules.MaxCount(item))return new(false,BadParam,"invalid-count",[],[],0);
        var now=buffs.NowMs;IReadOnlyList<LocalActiveItemBuff> replaced=[];
        var result=Book(account,character,item,count,[],(db,tx)=>replaced=buffs.Apply(db,tx,character,buff,count,"item-use:"+Key(),now),
            new{rule="buff",revision=buffs.Settings.Revision,buff=buff.BuffId,value=buff.Value,seconds=buff.Seconds,count});
        return result.Success?result with{Reason="buff-"+buff.BuffId.ToString(CultureInfo.InvariantCulture)+(replaced.Count>0?"-replaced":"")}:result;
    }

    // local-city-skins-v2: ApiUseItemReq 100 with a skin item (OpType 28/35/101) of a supported category: unlock/extend
    // and (except 101) equip.
    public LocalItemUseResult UseSkin(long account,long character,int item,long count,LocalCitySkinStore skins)
    {
        if(!skins.Rules.Items.TryGetValue(item,out var skin))return new(false,Forbidden,"not-a-skin-item",[],[],0);
        if(count!=1)return new(false,BadParam,"invalid-count",[],[],0);
        var now=skins.NowMs;
        var result=Book(account,character,item,1,[],(db,tx)=>skins.Unlock(db,tx,character,skin,now),
            new{rule="skin",revision=skins.Settings.Revision,skin=skin.SkinId,category=skins.Rules.CategoryOf(skin.SkinId),seconds=skin.Seconds,apply=skin.Apply});
        return result.Success?result with{Reason="skin-"+skin.SkinId.ToString(CultureInfo.InvariantCulture)}:result;
    }

    // ---------------------------------------------------------------- local-item-use-v2
    public bool IsSellable(int id)=>Settings.Sell && Rules.Recycle.ContainsKey(id);
    public bool IsGroupChest(int id)=>Settings.GroupChestLoots.Length>0 && Rules.GroupChests.Contains(id);
    public bool IsTrainingCapacityItem(int id)=>Settings.TrainingCapacity && Rules.TrainingAdd.ContainsKey(id);
    public bool IsSummon(int id)=>Settings.Summons && Rules.Summons.ContainsKey(id);
    public int FogItem=>Settings.FogItems?Rules.FogItems.Keys.DefaultIfEmpty(0).Min():0;

    // ApiItemSellReq 3513 {ItemId,Cnt}: Cnt items for Cnt x RecycleContent (client shows the reward itself, no 109).
    public LocalItemUseResult Sell(long account,long character,int item,long count)
    {
        if(!IsSellable(item))return new(false,Forbidden,"not-sellable",[],[],0);
        if(count is <1 or >MaxCount)return new(false,BadParam,"invalid-count",[],[],0);
        var loot=Rules.Recycle[item];LocalLoot gain;
        try{gain=loot with{Value=checked(loot.Value*count)};}catch(OverflowException){return new(false,BadParam,"sell-overflow",[],[],0);}
        return Book(account,character,item,count,[gain],meta:new{rule="sell",revision="local-item-use-v2",count});
    }
    // Group chests (OpType 38): content is server-side in the original (box_Group has no content column); own rule: the
    // configured itemUse.groupChests.loots per chest.
    public LocalItemUseResult OpenGroupChest(long account,long character,int item,long count)
    {
        if(!IsGroupChest(item))return new(false,Forbidden,"not-a-group-chest",[],[],0);
        if(count is <1 or >MaxCount)return new(false,BadParam,"invalid-count",[],[],0);
        var loot=Settings.GroupChestLoots.Select(l=>l with{Value=checked(l.Value*count)}).ToArray();
        return Book(account,character,item,count,loot,meta:new{rule="group-chest",revision="local-item-use-v2",count});
    }
    // Training capacity (OpType 29): the same OpValue adds Cnt uses, another one replaces (client asks first).
    public LocalItemUseResult UseTrainingCapacity(long account,long character,int item,long count)
    {
        if(!IsTrainingCapacityItem(item))return new(false,Forbidden,"not-a-training-capacity-item",[],[],0);
        if(count is <1 or >MaxCount)return new(false,BadParam,"invalid-count",[],[],0);
        var add=Rules.TrainingAdd[item];
        return Book(account,character,item,count,[],(db,tx)=>LocalTrainingCapacity.Add(db,tx,character,add,(int)count),
            new{rule="training-capacity",revision="local-item-use-v2",add,count});
    }
    // Fog items (OpType 26 Target 0): ApiOpenFogMapReq 1059 {Info[{X,Y}]}, one item per explore block of OpValue x OpValue tiles.
    public LocalItemUseResult UseFog(long account,long character,IReadOnlyList<(double X,double Y)> blocks,LocalScoutService scouts,out (int X,int Y)[] opened)
    {
        opened=[];
        var item=FogItem;
        if(item==0)return new(false,Forbidden,"fog-items-disabled",[],[],0);
        if(blocks.Count is <1 or >MaxCount)return new(false,BadParam,"invalid-count",[],[],0);
        var size=Rules.FogItems[item];var (cx,cy)=scouts.CityPosition(character);var cells=new List<(int,int)>();
        var result=Book(account,character,item,blocks.Count,[],(db,tx)=>
        {
            foreach(var (x,y) in blocks)cells.AddRange(scouts.Fog.Open(db,tx,character,cx,cy,LocalFogStore.Block(x,y,size)));
        },new{rule="fog",revision="local-item-use-v2",blocks=blocks.Count,size});
        opened=cells.Distinct().ToArray();
        return result;
    }
    // Summon tickets (OpType 24): own rule - elite tickets (OpValue 111/112 = barbarian_Barbarian elite level 1/2) place a
    // rally-only barbarian fort of that level (local-pvp-v1 forts) next to the city; other tickets stay refused.
    public LocalItemUseResult UseSummon(long account,long character,int item,long count,LocalMarchService marches,out long spawned)
    {
        spawned=0;
        if(!IsSummon(item) || Rules.Summons[item] is not (111 or 112) || marches.Pvp is null)return new(false,Forbidden,"summon-not-supported",[],[],0);
        if(count!=1)return new(false,BadParam,"invalid-count",[],[],0);
        var level=Rules.Summons[item]-110;long id=0;
        var result=Book(account,character,item,1,[],(db,tx)=>
        {
            try{id=marches.SummonFort(db,tx,character,level);}
            catch(InvalidOperationException e){throw new LocalRewardDenied("summon-"+e.Message);}
        },new{rule="summon",revision="local-item-use-v2",level});
        spawned=id;return result;
    }

    // ApiRenameReq 901 with cost: the rename item (133) if owned, otherwise RenameGems gems; the rename runs
    // inside the same booking transaction (LocalAccountStore.RenameInTransaction).
    public LocalItemUseResult Rename(long account,long character,string? name,LocalAccountStore accounts)
    {
        var code=accounts.Rules.CharacterNameCode(name);
        if(code!=Ok)return new(false,code,"invalid-name",[],[],0);
        if(accounts.CharacterName(character)==name)return new(true,Ok,"unchanged",[],[],0,Name:name); // no cost for the same name
        long owned;
        using(var db=_rewards.Open())
            owned=LocalRewardGranter.Scalar(db,null,"SELECT item_count FROM native_item_state WHERE character_id=$1 AND item_id=$2 AND expire_raw IS NULL",character,RenameItem) as long? ?? 0;
        var useItem=owned>0;
        int renamed=0;
        var result=Book(account,character,RenameItem,useItem?1:0,[],(db,tx)=>
        {
            renamed=accounts.RenameInTransaction(db,tx,account,character,name);
            if(renamed!=Ok)throw new LocalRewardDenied("rename-"+renamed.ToString(CultureInfo.InvariantCulture));
        },new{rule="rename",item=useItem?RenameItem:0,gems=useItem?0:RenameGems},useItem?null:[new LocalLoot(1,5,RenameGems)]);
        if(!result.Success && result.Reason.StartsWith("rename-",StringComparison.Ordinal))
            return result with{Code=int.Parse(result.Reason[7..],CultureInfo.InvariantCulture)};
        return result.Success?result with{Name=name}:result;
    }
}

// local-item-use-v2: training capacity items (OpType 29). Client (TrainingHandler 8, UIObjectTrainTroops 11): max count =
// floor(TrainLimit x (1 + buff)) + TrainingAdd while TrainingTimes > 0; values from ApiTrainingAddtionNtf 312 and
// ApiTrainingStatusNtf 302 {TrainingAdd,TrainingTimes}. Own rule: a training or promotion start above the building limit
// uses one remaining time (only while Times > 0 and the excess <= Add); the same OpValue adds uses, another replaces.
public static class LocalTrainingCapacity
{
    public static bool Enabled=>LocalItemUseStore.Current?.Settings.TrainingCapacity==true;
    private static void Ensure(NpgsqlConnection db,NpgsqlTransaction? tx)=>LocalRewardGranter.Exec(db,tx,"""
        CREATE TABLE IF NOT EXISTS local_training_capacity(
          character_id bigint PRIMARY KEY REFERENCES characters(id),training_add integer NOT NULL,training_times integer NOT NULL CHECK(training_times>=0),
          revision text NOT NULL,updated_ms bigint NOT NULL);
        """);
    internal static void Add(NpgsqlConnection db,NpgsqlTransaction tx,long character,int add,int count)
    {
        Ensure(db,tx);
        var (oldAdd,oldTimes)=Read(db,tx,character);
        var times=oldTimes>0 && oldAdd==add?checked(oldTimes+count):count;
        LocalRewardGranter.Exec(db,tx,"""
            INSERT INTO local_training_capacity VALUES($1,$2,$3,'local-item-use-v2',$4)
            ON CONFLICT(character_id) DO UPDATE SET training_add=excluded.training_add,training_times=excluded.training_times,updated_ms=excluded.updated_ms
            """,character,add,times,DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    }
    public static (int Add,int Times) Read(NpgsqlConnection db,NpgsqlTransaction? tx,long character)
    {
        if(LocalRewardGranter.Scalar(db,tx,"SELECT to_regclass('local_training_capacity') IS NOT NULL") is not true)return(0,0);
        using var c=LocalRewardGranter.Cmd(db,tx,"SELECT training_add,training_times FROM local_training_capacity WHERE character_id=$1",character);
        using var r=c.ExecuteReader();
        return r.Read() && r.GetInt32(1)>0?(r.GetInt32(0),r.GetInt32(1)):(0,0);
    }
    public static (int Add,int Times) Read(long character)
    {
        if(!Enabled)return(0,0);
        using var db=LocalItemUseStore.Current!.OpenRewards();return Read(db,null,character);
    }
    // Hook of LocalTroopTraining.Begin: extra capacity for a count above the building limit (consumes one use).
    public static long Use(NpgsqlConnection db,NpgsqlTransaction tx,long character,long excess)
    {
        if(!Enabled || excess<=0)return 0;
        var (add,times)=Read(db,tx,character);
        if(times<=0 || excess>add)return 0;
        LocalRewardGranter.Exec(db,tx,"UPDATE local_training_capacity SET training_times=training_times-1,updated_ms=$2 WHERE character_id=$1 AND training_times>0",
            character,DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        return add;
    }
}