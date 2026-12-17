using System.Text.Json;
using System.Text.Json.Nodes;

// local-event-gacha-v1, page DiceDungeon (UIType Dice_Dungeon, requests 1300 Refresh, 1301 Next, 1302 Roll, 1303 Loot, 1304 Redo,
// 1306 Leave; all PlayerEventGachaDiceReq without an expected Ack). Client contract (UIObjectAllUIEventMainPage_DiceDungeon,
// EventHandler.DiceDungeonNtf): 6 stages, track 1..12, PlayerEvent.DiceGacha always complete (1305 replaces it wholesale),
// DiceGacha.Loot non-nil = current stage won, NextGemCost 0 = free roll. Success = ApiPlayerEventGachaDiceNtf 1305
// {DiceGacha, Loot, ReqApi} + ApiCommAck{Api,OK}; a refusal is a CommAck with an error code only (page stays usable).
public sealed partial class LocalEventGacha
{
    public const int DiceStages=6;
    public sealed record DiceDef(string UiType,int MaxRedo,int MaxRefresh,int CostRefresh,int[][] Windows,int[] RetryCost,WeightedLoot[][] Pools):LocalGachaDef("dice",UiType)
    {
        public static LocalGachaDef Parse(string uiType,JsonElement e,Func<JsonElement,string,LocalLoot[]> loots,string id)
        {
            var d=new DiceDef(uiType,Int(e,"maxRedo",3),Int(e,"maxRefresh",3),Int(e,"costRefresh",100),
                e.GetProperty("windows").EnumerateArray().Select(w=>w.EnumerateArray().Select(v=>v.GetInt32()).ToArray()).ToArray(),
                e.GetProperty("retryCost").EnumerateArray().Select(v=>v.GetInt32()).ToArray(),
                e.GetProperty("pools").EnumerateArray().Select(p=>p.EnumerateArray().Select(v=>new WeightedLoot(One(loots,v.GetProperty("loot"),"pool"),v.GetProperty("weight").GetInt32())).ToArray()).ToArray());
            Require(uiType=="Dice_Dungeon",id,"uiType must be Dice_Dungeon");
            Require(d.Windows.Length==DiceStages && d.Windows.All(w=>w.Length==2 && w[0]>=2 && w[0]<=w[1] && w[1]<=12),id,"6 windows within 2..12");
            Require(d.RetryCost.Length==DiceStages && d.RetryCost.All(c=>c>0),id,"6 positive retry costs (a failed later stage must not look like 'ready')");
            Require(d.Pools.Length==DiceStages && d.Pools.All(p=>p.Length>0 && p.All(w=>w.Weight>0 && w.Loot.Type==2)),id,"6 item pools");
            Require(d.MaxRedo>=1 && d.MaxRefresh>=0 && d.CostRefresh>0,id,"run/refresh values");
            return d;
        }
    }

    // ---- state: {stage, d1, d2, won, loots:[[t,s,v] x6], cost, refresh, redo, day} ----------------------------------
    private static JsonObject DiceRun(DiceDef d,JsonObject s,int redo,Func<IReadOnlyList<long>,int> pick)
    {
        s["stage"]=1;s["d1"]=0;s["d2"]=0;s["won"]=false;s["cost"]=0;s["redo"]=redo;
        s["loots"]=new JsonArray(d.Pools.Select(p=>(JsonNode?)LootNode(p[pick(p.Select(w=>(long)w.Weight).ToArray())].Loot)).ToArray());
        return s;
    }
    private static JsonObject DiceNormalize(DiceDef d,JsonObject s,string day,string seed)
    {
        if(s["loots"] is not JsonArray)
        {
            var rng=Seeded(seed);
            DiceRun(d,s,1,w=>{var roll=rng.NextInt64(w.Sum());var k=0;while(roll>=w[k]){roll-=w[k];k++;}return k;});
            s["refresh"]=0;s["day"]=day;
        }
        if(S(s,"day")!=day && !B(s,"won") && I(s,"d1")+I(s,"d2")==0 && I(s,"stage")==1)
        {s["day"]=day;s["redo"]=1;s["refresh"]=0;}  // own rule: daily reset of runs/refreshes at the start of a run
        return s;
    }
    private static Dictionary<string,object?> DiceData(DiceDef d,JsonObject s)
    {
        var stage=Math.Clamp(I(s,"stage",1),1,DiceStages);var w=d.Windows[stage-1];
        var loots=A(s,"loots").Select(LootOf).ToArray();
        var x=new Dictionary<string,object?>
        {
            ["StageLoots"]=new Dictionary<string,object?>{["Loots"]=Loots(loots)},["RefreshTimes"]=I(s,"refresh"),["Stage"]=stage,
            ["Dice1"]=I(s,"d1"),["Dice2"]=I(s,"d2"),["NextGemCost"]=I(s,"cost"),["PointLow"]=w[0],["PointHigh"]=w[1],["ReDoTime"]=I(s,"redo",1),
        };
        if(B(s,"won"))x["Loot"]=Loot(loots[stage-1]);
        return x;
    }
    private static LocalGachaState DiceState(LocalEventStore store,LocalEventInstance i,DiceDef d,Row row)=>
        new([],null,new Dictionary<string,object?>{["DiceGacha"]=DiceData(d,DiceNormalize(d,Clone(row.State),DayKey(store),i.Def.Id+"|"+i.Cycle+"|"+row.Version))});
    private void DiceEventX(Dictionary<string,object?> x,DiceDef d)
    {
        x["CustomData"]=Json(new{MaxRedo=d.MaxRedo,MaxRefresh=d.MaxRefresh,CostRefresh=d.CostRefresh});
        x["Turntable"]=d.Pools.SelectMany((p,k)=>p.Select(w=>(object)new Dictionary<string,object?>{["Cycle"]=k+1,["Loots"]=new object[]{Loot(w.Loot)},
            ["GemCost"]=0L,["Times5Cost"]=0L,["TotalTime"]=0,["Odd"]=w.Weight})).ToArray();
    }

    private LocalEventReply Dice(int api,IReadOnlyDictionary<string,object?> f,long account,long character)
    {
        LocalEventReply Fail(int code)=>new(Ack(api,code),0,[]);
        if(Active<DiceDef>(Str(f,"EventId")) is not ({ } i,{ } d))return Fail(306);
        var row=Load(store,character,i);
        // Seed of a fresh state = the one shown in 1203 (state version 0).
        var s=DiceNormalize(d,Clone(row.State),DayKey(),i.Def.Id+"|"+i.Cycle+"|"+row.Version);
        var stage=I(s,"stage",1);var won=B(s,"won");var rolled=I(s,"d1")+I(s,"d2")>0;var redo=I(s,"redo",1);
        var gains=new List<LocalLoot>();var costs=new List<LocalLoot>();LocalLoot? ntfLoot=null;
        int Pk(IReadOnlyList<long> w)=>Pick(w);
        switch(api)
        {
            case 1300: // Refresh: only at a fresh run start
            {
                if(stage!=1 || rolled || won || redo>d.MaxRedo || I(s,"refresh")>=d.MaxRefresh)return Fail(Forbidden);
                if(I(s,"refresh")>0)costs.Add(new LocalLoot(1,5,d.CostRefresh));
                s["refresh"]=I(s,"refresh")+1;DiceRun(d,s,redo,Pk);
                break;
            }
            case 1302: // Roll
            {
                if(won || redo>d.MaxRedo)return Fail(Forbidden);
                if(I(s,"cost")>0)costs.Add(new LocalLoot(1,5,I(s,"cost")));
                var d1=Random(6)+1;var d2=Random(6)+1;var w=d.Windows[stage-1];
                s["d1"]=d1;s["d2"]=d2;
                if(d1+d2>=w[0] && d1+d2<=w[1]){s["won"]=true;s["cost"]=0;}
                else s["cost"]=d.RetryCost[stage-1];
                break;
            }
            case 1301: // Next stage
            {
                if(!won || stage>=DiceStages)return Fail(Forbidden);
                s["stage"]=stage+1;s["d1"]=0;s["d2"]=0;s["won"]=false;s["cost"]=0;
                break;
            }
            case 1303: // Loot: take the current stage reward, the run ends
            {
                if(!won)return Fail(Forbidden);
                ntfLoot=LootOf(A(s,"loots")[stage-1]);gains.Add(ntfLoot);
                DiceRun(d,s,redo+1,Pk);
                break;
            }
            case 1304: // Redo after a failed roll
            case 1306: // Leave
            {
                if(won || !rolled)return Fail(Forbidden);
                if(api==1304 && redo>=d.MaxRedo)return Fail(Forbidden);
                DiceRun(d,s,redo+1,Pk);
                break;
            }
            default:return Fail(BadParam);
        }
        var a=Commit(account,character,i,row,s,gains,costs,"dice-"+api);
        if(a.Code!=Ok)return Fail(Code(a,ResNotEnough,Forbidden));
        var ntf=new Dictionary<string,object?>{["DiceGacha"]=DiceData(d,s),["ReqApi"]=api};
        if(ntfLoot is { } l)ntf["Loot"]=Loot(l);
        return Reply(a,character,i.Def.Id,protocol.Frame("ApiPlayerEventGachaDiceNtf",ntf),Ack(api,Ok));
    }
}
