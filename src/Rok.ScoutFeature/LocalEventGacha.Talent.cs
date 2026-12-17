using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

// local-event-gacha-v1, page TalentConversion (template talent-conversion, UIType EquipmentChangeTalent; feature/rest-b13-events,
// docs/local-rules/equipment.md). Client contract (UIObjectAllUIEventMainPage_TalentConversion,
// UIObjectBlackSmithsShopSystem_TalentConversion, EquipHandler 1.1.12.20): reachable only from this event (Go-to button once
// OpenTime <= now), hidden without a smithy; CustomData GemCostByType {"1".."7"} (nil-unsafe) and TaskId; the conversion limit is
// the event task Value (ServerEvent Tasks[TaskID]) and the used count the player task TaskStatus (Finished -1 blocks).
// The list shows equipment of Quality >= 5 with TalentTree > 0. 1997 ApiTransferTalentCalcGemCostReq{EquipIds[]} ->
// ApiTransferTalentCalcGemCostAck{EquipGemCosts[{EquipId, GemCost}]}; 1996 ApiTransferTalentReq{EquipId, NewTalentTree} ->
// ApiCommAck (the client sets the tree itself on OK). Own rules: price per equipment type from GemCostByType (Type capped at 7),
// trees {1,2,3,4,5,16} other than the current one, not for a held instance, limit per event cycle; gems, the new tree and the
// used count are booked in one transaction of the event granter.
public sealed partial class LocalEventGacha
{
    public sealed record TalentDef(string UiType,long[] GemCostByType,int Limit):LocalGachaDef("talent-conversion",UiType)
    {
        public const int TaskId=1;
        public static LocalGachaDef Parse(string uiType,JsonElement e,Func<JsonElement,string,LocalLoot[]> loots,string id)
        {
            var costs=e.GetProperty("gemCostByType").EnumerateArray().Select(v=>v.GetInt64()).ToArray();
            var d=new TalentDef(uiType,costs,Int(e,"limit",3));
            Require(uiType=="EquipmentChangeTalent",id,"uiType must be EquipmentChangeTalent");
            Require(costs.Length==7 && costs.All(c=>c>0),id,"gemCostByType: 7 positive prices (equipment type 1..7)");
            Require(d.Limit is >=1 and <=1000,id,"limit");
            return d;
        }
        public long Cost(int type)=>GemCostByType[Math.Clamp(type,1,7)-1];
    }
    // Equipment quality/type of a configuration: the equipment rules of the running server (unknown cfg -> null instead of
    // the rules' LocalEquipmentDeniedException); component checks without an equipment store supply TestEquipmentInfo.
    public static Func<int,(int Quality,int Type)?>? TestEquipmentInfo {get;set;}
    private static (int Quality,int Type)? EquipInfo(int cfg)
    {
        if(LocalEquipmentService.Current?.Rules is { } rules)
        {
            try{var row=rules.Row(cfg);return (row.Quality,row.Type);}
            catch(LocalEquipmentDeniedException){return null;}
        }
        return TestEquipmentInfo?.Invoke(cfg);
    }
    private static bool TreeAllowed(int tree)=>LocalEquipmentRules.ClientTrees.Contains(tree) &&
        (LocalEquipmentService.Current?.Rules is not { } rules || rules.TalentTrees.Contains(tree));
    private void TalentEventX(Dictionary<string,object?> x,TalentDef d)
    {
        x["CustomData"]=Json(new{GemCostByType=Enumerable.Range(1,7).ToDictionary(t=>t.ToString(CultureInfo.InvariantCulture),t=>d.Cost(t)),TaskId=TalentDef.TaskId});
        x["Tasks"]=new object[]{Task(TalentDef.TaskId,d.Limit,"LC_EVENT_EQUIP_ZH_UI_9","[]",[])};
    }
    private static LocalGachaState TalentState(TalentDef d,Row row)
    {
        var used=I(row.State,"used");
        return new([new LocalTaskState(TalentDef.TaskId,used>=d.Limit?-1:used)],null,null);
    }
    // Equipment of the character (cfg, tree) by id; null when unknown.
    private (int Cfg,int Tree)? Equipment(long character,string id)
    {
        using var db=store.Open();
        if(LocalRewardGranter.Scalar(db,null,"SELECT to_regclass('public.local_equipment_items') IS NOT NULL") is not true)return null;
        using var c=LocalRewardGranter.Cmd(db,null,"SELECT cfg_id,talent_tree FROM local_equipment_items WHERE character_id=$1 AND equip_id=$2",character,id);
        using var r=c.ExecuteReader();
        return r.Read()?(r.GetInt32(0),r.GetInt32(1)):null;
    }
    private LocalEventReply TalentCost(IReadOnlyDictionary<string,object?> f,long character)
    {
        var costs=new List<object>();
        if(First<TalentDef>() is ({ },{ } d))
            foreach(var id in (f.GetValueOrDefault("EquipIds") as IEnumerable<object?>??[]).OfType<string>().Distinct().Take(500))
                if(Equipment(character,id) is ({ } cfg,_) && EquipInfo(cfg) is ({ },{ } type))
                    costs.Add(new Dictionary<string,object?>{["EquipId"]=id,["GemCost"]=d.Cost(type)});
        return new(protocol.Frame("ApiTransferTalentCalcGemCostAck",new Dictionary<string,object?>{["EquipGemCosts"]=costs.ToArray()}),0,[]);
    }
    private LocalEventReply TalentTransfer(IReadOnlyDictionary<string,object?> f,long account,long character)
    {
        if(First<TalentDef>() is not ({ } i,{ } d))return new(Ack(1996,306),0,[]);
        var id=Str(f,"EquipId");var tree=(int)Long(f,"NewTalentTree");
        if(Equipment(character,id) is not ({ } cfg,{ } current) || EquipInfo(cfg) is not ({ } quality,{ } type))return new(Ack(1996,BadParam),0,[]);
        if(quality<5 || current<=0 || tree==current || !TreeAllowed(tree))return new(Ack(1996,BadParam),0,[]);
        var state=Load(store,character,i);var s=Clone(state.State);var used=I(s,"used");
        if(used>=d.Limit)return new(Ack(1996,Forbidden),0,[]);
        s["used"]=used+1;
        var version=state.Version+1;var json=s.ToJsonString();var now=store.NowMs;
        var result=store.Rewards.Grant(account,character,i.Def.Source,i.CycleKey+":g"+version.ToString(CultureInfo.InvariantCulture),[],[new LocalLoot(1,5,d.Cost(type))],(db,tx)=>
        {
            var stored=LocalRewardGranter.Scalar(db,tx,"SELECT version FROM local_event_gacha_state WHERE character_id=$1 AND event_id=$2 AND cycle=$3 FOR UPDATE",character,i.Def.Id,i.Cycle) as long? ?? 0;
            if(stored!=state.Version)throw new LocalRewardDenied("state-changed");
            if(LocalRewardGranter.Scalar(db,tx,"SELECT to_regclass('public.local_equipment_hold') IS NOT NULL") is true &&
               LocalRewardGranter.Scalar(db,tx,"SELECT EXISTS(SELECT 1 FROM local_equipment_hold WHERE character_id=$1 AND equip_id=$2)",character,id) is true)
                throw new LocalRewardDenied("equipment-held");
            using(var c=LocalRewardGranter.Cmd(db,tx,"UPDATE local_equipment_items SET talent_tree=$4 WHERE character_id=$1 AND equip_id=$2 AND talent_tree=$3",character,id,current,tree))
                if(c.ExecuteNonQuery()!=1)throw new LocalRewardDenied("equipment-changed");
            LocalRewardGranter.Exec(db,tx,"""
                INSERT INTO local_event_gacha_state(character_id,event_id,cycle,version,state,updated_ms) VALUES($1,$2,$3,$4,$5::jsonb,$6)
                ON CONFLICT(character_id,event_id,cycle) DO UPDATE SET version=excluded.version,state=excluded.state,updated_ms=excluded.updated_ms
                """,character,i.Def.Id,i.Cycle,version,json,now);
        },new{action="talent-transfer",equip=id,from=current,to=tree});
        if(result.Replayed || !result.Success)
            return new(Ack(1996,result.Reason is "gems-not-enough" or "resources-not-enough"?ResNotEnough:Forbidden),0,[]);
        var a=LocalEventStore.Finish(result,[],i,i.Def.Id,TalentDef.TaskId);
        return Reply(a,character,i.Def.Id,Ack(1996,Ok));
    }
}
