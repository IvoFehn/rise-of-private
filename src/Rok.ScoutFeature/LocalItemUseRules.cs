using System.Security.Cryptography;
using System.Text.Json;
using Rok.ProtocolInputs;

// Own rule local-item-use-v1 (docs/local-rules/items.md): contents of usable chests from the pinned original
// catalogue (items_items OpType/Target/OpValue, rewards_Rewards, box_Box_gacha + box_Gacha_content,
// rewards_select_Rewards). Only loot the shared reward booking can deliver (resources 1-5, plain items_items
// IDs) is admitted; a chest with any other loot type stays refused as a whole (no partial delivery).
public sealed record LocalChestDraw(int Type,int Id,long Count,int Odds,bool Fixed);
// One box_Box_gacha row: ValueMin..ValueMax weighted draws from its ContentID pool (Same 1 = without repetition).
public sealed record LocalChestGroup(int ContentId,LocalChestDraw[] Pool,int DrawMin,int DrawMax,bool Unique);
public sealed record LocalChestRule(int ItemId,string Kind,int ContentId,LocalLoot[] Fixed,LocalChestGroup[] Groups,LocalLoot[] Choices);

public sealed class LocalItemUseRules
{
    public const string Revision="local-item-use-v1";
    public const string Fixed="fixed",Gacha="gacha",Choice="choice";
    private readonly Dictionary<int,LocalChestRule> _chests=[];
    private readonly Dictionary<int,Dictionary<string,JsonElement>> _items;
    public IReadOnlyDictionary<int,LocalChestRule> Chests=>_chests;
    public IReadOnlyDictionary<int,Dictionary<string,JsonElement>> Items=>_items;
    public HashSet<int> RefusedChests {get;}=[];
    // local-warbooks-v1 (AdmitWarBookChests): chests whose content holds war books (formation_warbook IDs).
    public HashSet<int> WarBookChests {get;}=[];
    private readonly Dictionary<int,Dictionary<string,JsonElement>[]> _select,_gacha,_content;

    public LocalItemUseRules(VerifiedNativeRuleInput input)
    {
        _items=input.Table("items_items").ToDictionary(r=>r["ID"].GetInt32());
        // Plain stackable items only: commander cards (OpType 5), equipment pieces (39) and war-book/formation
        // objects (70/71) are documents of their own stores, never a bag count.
        bool IsItem(int id)=>_items.TryGetValue(id,out var row) && row["OpType"].GetInt32() is not (5 or 39 or 70 or 71);
        var rewards=input.Table("rewards_Rewards").GroupBy(r=>r["ID"].GetInt32()).ToDictionary(g=>g.Key,g=>g.ToArray());
        var select=_select=input.Table("rewards_select_Rewards").GroupBy(r=>r["ID"].GetInt32()).ToDictionary(g=>g.Key,g=>g.ToArray());
        // box_Box_gacha may hold several rows (content groups) for one box ID; each row is drawn.
        var gacha=_gacha=input.Table("box_Box_gacha").GroupBy(r=>r["ID"].GetInt32()).ToDictionary(g=>g.Key,g=>g.ToArray());
        var content=_content=input.Table("box_Gacha_content").GroupBy(r=>r["ID"].GetInt32()).ToDictionary(g=>g.Key,g=>g.ToArray());
        static int I(Dictionary<string,JsonElement> r,string k)=>r[k].GetInt32();
        static long L(Dictionary<string,JsonElement> r,string k)=>r[k].GetInt64();
        bool Deliverable(LocalLoot l)=>l.Value>0 && (l.Type==1 && l.SubType is >=1 and <=5 || l.Type==2 && IsItem(l.SubType));
        foreach(var item in _items.Values)
        {
            var op=I(item,"OpType");var target=I(item,"Target");var value=I(item,"OpValue");var id=I(item,"ID");
            if(I(item,"Use")!=1 || item["ZoneX"].GetString()!="all")continue;
            if(op is not (2 or 33 or 37 or 96))continue;
            LocalChestRule? rule=null;
            // Boxes: Target 1 fixed content (rewards_Rewards), 2 random (box_Box_gacha), 3/4256 choice (rewards_select_Rewards).
            if(target==1 && rewards.TryGetValue(value,out var fixedRows))
                rule=new(id,Fixed,value,fixedRows.Select(r=>new LocalLoot(I(r,"Type"),I(r,"SubType"),L(r,"Value"))).ToArray(),[],[]);
            else if(target==2 && gacha.TryGetValue(value,out var boxes) && boxes.All(b=>content.ContainsKey(I(b,"ContentID"))))
            {
                // Fixed 1 = always delivered, Fixed 2 = weighted pool (Odds). First/FirstContent (a special first
                // opening) is not modelled: every opening uses ContentID.
                var groups=boxes.Select(b=>
                {
                    var draws=content[I(b,"ContentID")].Select(r=>new LocalChestDraw(I(r,"Type"),I(r,"ItemID"),L(r,"Count"),I(r,"Odds"),I(r,"Fixed")==1)).ToArray();
                    return(Fixed:draws.Where(d=>d.Fixed).Select(Loot).ToArray(),
                        Group:new LocalChestGroup(I(b,"ContentID"),draws.Where(d=>!d.Fixed && d.Odds>0).ToArray(),I(b,"ValueMin"),I(b,"ValueMax"),I(b,"Same")==1));
                }).ToArray();
                rule=new(id,Gacha,value,groups.SelectMany(g=>g.Fixed).ToArray(),groups.Select(g=>g.Group).ToArray(),[]);
            }
            else if(target is 3 or 4256 && select.TryGetValue(value,out var choices))
                rule=new(id,Choice,value,[],[],choices.Select(r=>new LocalLoot(I(r,"Type"),I(r,"SubType"),L(r,"Value"))).ToArray());
            if(rule is null){RefusedChests.Add(id);continue;}
            var all=rule.Fixed.Concat(rule.Groups.SelectMany(g=>g.Pool).Select(Loot)).Concat(rule.Choices).ToArray();
            if(all.Length==0 || !all.All(Deliverable) ||
               rule.Groups.Any(g=>g.DrawMin<0 || g.DrawMax<g.DrawMin || g.DrawMax>0 && g.Pool.Length==0 || g.Unique && g.Pool.Length<g.DrawMax))
            {RefusedChests.Add(id);continue;}
            _chests[id]=rule;
        }
        // local-item-use-v2: sale (item_recycle_item_recycle, client ItemHandler 83-86 IsItemRecyclable: row present,
        // TradeableTime past, EventName empty; RecycleContent {res|item,SubType,Value} per sold item; the last row of a
        // duplicate ItemId wins like the client's keyed table) and the OpType families of the extra bag uses.
        foreach(var row in input.Table("item_recycle_item_recycle"))
        {
            var id=I(row,"ItemId");var m=System.Text.RegularExpressions.Regex.Match(row["RecycleContent"].GetString()??"",@"^\{\s*(item|res)\s*,\s*(\d+)\s*,\s*(\d+)\s*\}$");
            if(!m.Success || (row["EventName"].GetString()??"")!="" || !_items.ContainsKey(id))continue;
            var loot=new LocalLoot(m.Groups[1].Value=="item"?2:1,int.Parse(m.Groups[2].Value,System.Globalization.CultureInfo.InvariantCulture),
                long.Parse(m.Groups[3].Value,System.Globalization.CultureInfo.InvariantCulture));
            if(Deliverable(loot))Recycle[id]=loot;
        }
        foreach(var item in _items.Values)
        {
            if(I(item,"Use")!=1 || item["ZoneX"].GetString()!="all")continue;
            var id=I(item,"ID");
            switch(I(item,"OpType"))
            {
                case 38:GroupChests.Add(id);break;
                case 29 when L(item,"OpValue")>0:TrainingAdd[id]=(int)L(item,"OpValue");break;
                case 26 when I(item,"Target")==0 && L(item,"OpValue")>0:FogItems[id]=(int)L(item,"OpValue");break;
                case 24:Summons[id]=I(item,"OpValue");break;
            }
        }
    }
    public Dictionary<int,LocalLoot> Recycle {get;}=[];
    public HashSet<int> GroupChests {get;}=[];
    public Dictionary<int,int> TrainingAdd {get;}=[];
    public Dictionary<int,int> FogItems {get;}=[];
    public Dictionary<int,int> Summons {get;}=[];
    // Own rule local-warbooks-v1 (formation.warBooks): the war-book chests of the original catalogue.
    //  - OpType 2, Target 6: choice chest (client ItemHandler proto 96 treats Target 6 like 3), rewards_select_Rewards
    //    (ID = OpValue) lists formation chests (OpType 80), e.g. 62043 "ITM_Warbook_Choose_chest_5";
    //  - OpType 2 or 80, Target 7: random war book, box_Box_gacha (ID = OpValue) -> box_Gacha_content with war-book
    //    item IDs (= formation_warbook IDs), e.g. 62056 "ITM_Warbook_formation_8_purple".
    // Admitted only here (formation.warBooks on); the item-use rule alone keeps refusing them.
    public void AdmitWarBookChests(Func<int,bool> isWarBook)
    {
        static int I(Dictionary<string,JsonElement> r,string k)=>r[k].GetInt32();
        static long L(Dictionary<string,JsonElement> r,string k)=>r[k].GetInt64();
        bool IsItem(int id)=>_items.TryGetValue(id,out var row) && row["OpType"].GetInt32() is not (5 or 39 or 70 or 71);
        bool Deliverable(LocalLoot l)=>l.Value>0 && (l.Type==1 && l.SubType is >=1 and <=5 || l.Type==2 && (IsItem(l.SubType) || isWarBook(l.SubType)));
        foreach(var item in _items.Values)
        {
            var op=I(item,"OpType");var target=I(item,"Target");var value=I(item,"OpValue");var id=I(item,"ID");
            if(I(item,"Use")!=1 || item["ZoneX"].GetString()!="all" || _chests.ContainsKey(id))continue;
            LocalChestRule? rule=null;
            if(op==2 && target==6 && _select.TryGetValue(value,out var choices))
                rule=new(id,Choice,value,[],[],choices.Select(r=>new LocalLoot(I(r,"Type"),I(r,"SubType"),L(r,"Value"))).ToArray());
            else if(op is 2 or 80 && target==7 && _gacha.TryGetValue(value,out var boxes) && boxes.All(b=>_content.ContainsKey(I(b,"ContentID"))))
            {
                var groups=boxes.Select(b=>
                {
                    var draws=_content[I(b,"ContentID")].Select(r=>new LocalChestDraw(I(r,"Type"),I(r,"ItemID"),L(r,"Count"),I(r,"Odds"),I(r,"Fixed")==1)).ToArray();
                    return(Fixed:draws.Where(d=>d.Fixed).Select(Loot).ToArray(),
                        Group:new LocalChestGroup(I(b,"ContentID"),draws.Where(d=>!d.Fixed && d.Odds>0).ToArray(),I(b,"ValueMin"),I(b,"ValueMax"),I(b,"Same")==1));
                }).ToArray();
                rule=new(id,Gacha,value,groups.SelectMany(g=>g.Fixed).ToArray(),groups.Select(g=>g.Group).ToArray(),[]);
            }
            if(rule is null)continue;
            var all=rule.Fixed.Concat(rule.Groups.SelectMany(g=>g.Pool).Select(Loot)).Concat(rule.Choices).ToArray();
            if(all.Length==0 || !all.All(Deliverable) ||
               rule.Groups.Any(g=>g.DrawMin<0 || g.DrawMax<g.DrawMin || g.DrawMax>0 && g.Pool.Length==0 || g.Unique && g.Pool.Length<g.DrawMax))continue;
            _chests[id]=rule;RefusedChests.Remove(id);
            if(all.Any(l=>l.Type==2 && isWarBook(l.SubType)))WarBookChests.Add(id);
        }
    }
    // box_Gacha_content: Type 1 = resource (ItemID = resource type), Type 2 = item.
    public static LocalLoot Loot(LocalChestDraw d)=>new(d.Type,d.Id,d.Count);

    // Weighted draws (RandomNumberGenerator); the result is booked once and never re-rolled.
    public static LocalLoot[] Open(LocalChestRule rule,long count,Func<int,int>? random=null)
    {
        random??=RandomNumberGenerator.GetInt32;
        var loot=new List<LocalLoot>();
        for(var n=0;n<count;n++)
        {
            loot.AddRange(rule.Fixed);
            foreach(var group in rule.Groups)
            {
                var draws=group.DrawMin==group.DrawMax?group.DrawMin:group.DrawMin+random(group.DrawMax-group.DrawMin+1);
                var pool=group.Pool.ToList();
                for(var d=0;d<draws && pool.Count>0;d++)
                {
                    var total=pool.Sum(p=>(long)p.Odds);var pick=(long)random((int)Math.Min(int.MaxValue,total));
                    var chosen=pool[^1];
                    foreach(var p in pool){if(pick<p.Odds){chosen=p;break;}pick-=p.Odds;}
                    loot.Add(Loot(chosen));
                    if(group.Unique)pool.Remove(chosen);
                }
            }
        }
        // Same loot summed (one booking line per resource/item).
        return loot.GroupBy(l=>(l.Type,l.SubType)).Select(g=>new LocalLoot(g.Key.Type,g.Key.SubType,g.Sum(l=>l.Value))).OrderBy(l=>l.Type).ThenBy(l=>l.SubType).ToArray();
    }
}
