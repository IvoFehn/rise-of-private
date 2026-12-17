using System.Text.Json;

// local-event-gacha-v1, page WarBookGacha (template war-book-gacha; feature/rest-b13-events, docs/local-rules/formation.md
// section 19 and event-gacha.md). Client contract (WarBookGachaHandler, UIObjectAllUIEventMainPage_WarBookGacha,
// UIObjectFormationGachaMainPage 1.1.12.20): EventName and UIType both "WarBookGacha" (IsEventOpen looks up the name,
// GetEventData the UIType); Const.MainNameColor/SubNameColor required; CustomData JSON with DrawLimit (required: the page
// computes DrawLimit - TotalDrawCnt), DrawItemID (4274), EventGemCostPerItem, FormationChoiceID, LegendDrawCnt,
// LegendAffixDrawCnt; PlayerEvent.WarBookGacha (field 62) must exist or the page closes at once. ApiWarBookGachaReq 5170
// {EventId, Action 1 DrawOne / 2 DrawTen / 3 ExchangeItem / 4 SelectFormation, ItemExchangeCnt, FormationId,
// ExtraFormationId[5]} -> ApiWarBookGachaAck 5171 (draws: TotalDrawCnt + WarBooks; exchange: ExchangeTimeLeft required;
// select: SelectedFormationId/SelectedExtraFormationId); failures ApiCommAck{5170, Code} (9703 item, 9710 limit, 9711 select
// first, 9712 formation, 110 gems). Items, gems and the new books are pushed separately (item delivery, ApiResourceNtf,
// ApiWarBooksUpdateNtf). Bookings: LocalWarBookRest.EventSelect/EventDraw/EventExchange (one commander transaction each,
// state table local_war_book_gacha_event; guarantee counters as local-warbook-rest-v1).
public sealed partial class LocalEventGacha
{
    public sealed record WarBookDef(string UiType,int DrawItem,int DrawLimit,int GemPerItem,int ExchangePerDay,int[] Formations):LocalGachaDef("war-book-gacha",UiType)
    {
        public static LocalGachaDef Parse(string uiType,JsonElement e,Func<JsonElement,string,LocalLoot[]> loots,string id)
        {
            var formations=e.TryGetProperty("formations",out var f)?f.EnumerateArray().Select(v=>v.GetInt32()).ToArray():[];
            var d=new WarBookDef(uiType,Int(e,"drawItem",LocalWarBookRest.GachaTicket),Int(e,"drawLimit",300),Int(e,"gemPerItem",200),Int(e,"exchangePerDay",20),formations);
            Require(uiType=="WarBookGacha",id,"uiType must be WarBookGacha");
            loots(JsonDocument.Parse("[[2,"+d.DrawItem+",1]]").RootElement,"draw item");
            Require(d.DrawLimit is >=10 and <=100000 && d.GemPerItem>0 && d.ExchangePerDay is >=1 and <=1000,id,"drawLimit/gemPerItem/exchangePerDay");
            Require(formations.Length==0 || formations.Length>=1+LocalWarBookRest.GachaExtras,id,"formations: empty (all) or at least 6");
            return d;
        }
    }
    private static LocalWarBookRest? WarBooks=>LocalWarBookRest.Current;

    private void WarBookEventX(Dictionary<string,object?> x,WarBookDef d)
    {
        var rest=WarBooks;
        var choice=rest is null?d.Formations:rest.GachaFormations(d.Formations).ToArray();
        var little=rest?.LittleGuarantee??150;
        x["CustomData"]=Json(new{DrawLimit=d.DrawLimit,DrawItemID=d.DrawItem,EventGemCostPerItem=d.GemPerItem,FormationChoiceID=choice,
            LegendDrawCnt=little-1,LegendAffixDrawCnt=9,EventRuleDesc="LC_COMMON_WARBOOK_GACHA_INFO"});
        if(x.GetValueOrDefault("Const") is Dictionary<string,object?> c)
        {
            if(c.GetValueOrDefault("MainNameColor") is null)c["MainNameColor"]="FFFFFF";
            if(c.GetValueOrDefault("SubNameColor") is null)c["SubNameColor"]="FFFFFF";
        }
    }
    private static Dictionary<string,object?> WarBookPlayer(LocalWarBookRest.GachaEventState s,WarBookDef d,string day)=>new()
    {
        ["TotalDrawCnt"]=s.TotalDraws,["SelectedFormationId"]=s.Formation,["SelectedExtraFormationId"]=s.Extras.Select(v=>(object)v).ToArray(),
        ["ExchangeTimeLeft"]=d.ExchangePerDay-(s.ExchangeDay==day?s.Exchanges:0),["Loot"]=Array.Empty<object>(),["WarBooks"]=Array.Empty<object>()
    };
    private static LocalGachaState WarBookState(LocalEventStore store,long character,LocalEventInstance i,WarBookDef d)
    {
        var s=WarBooks is { } rest?rest.WithDefault(rest.EventState(character,i.Def.Id,i.Cycle),d.Formations):new(0,0,[],"",0);
        return new([],null,new Dictionary<string,object?>{["WarBookGacha"]=WarBookPlayer(s,d,DayKey(store))});
    }

    private LocalEventReply WarBookGacha(IReadOnlyDictionary<string,object?> f,long account,long character)
    {
        if(Active<WarBookDef>(Str(f,"EventId")) is not ({ } i,{ } d) || WarBooks is not { } rest)return new(Ack(5170,306),0,[]);
        var action=(int)Long(f,"Action");var key="wbg:"+i.Def.Id+":"+i.CycleKey+":"+Guid.NewGuid().ToString("N");var day=DayKey();
        LocalCommanderResult result;
        try
        {
            switch(action)
            {
                case 1:case 2:result=rest.EventDraw(account,character,key,i.Def.Id,i.Cycle,action==1?1:10,d.DrawLimit,d.DrawItem,d.Formations);break;
                case 3:result=rest.EventExchange(account,character,key,i.Def.Id,i.Cycle,day,(int)Long(f,"ItemExchangeCnt"),d.ExchangePerDay,d.GemPerItem,d.DrawItem);break;
                case 4:
                {
                    var extras=(f.GetValueOrDefault("ExtraFormationId") as IEnumerable<object?>??[]).Where(v=>v is not null).Select(v=>Convert.ToInt32(v,System.Globalization.CultureInfo.InvariantCulture)).ToArray();
                    result=rest.EventSelect(account,character,key,i.Def.Id,i.Cycle,(int)Long(f,"FormationId"),extras,d.Formations);break;
                }
                default:return new(Ack(5170,BadParam),0,[]);
            }
        }
        catch(LocalCommanderDeniedException e){return new(Ack(5170,e.Code==LocalCommanderRules.ResourceNotEnough?ResNotEnough:e.Code),0,[]);}
        var state=rest.WithDefault(rest.EventState(character,i.Def.Id,i.Cycle),d.Formations);
        var ack=WarBookPlayer(state,d,day);
        var head=new MemoryStream();var tail=new MemoryStream();
        if(result.Ack["Gems"] is System.Text.Json.Nodes.JsonValue gems)
            head.Write(protocol.Frame("ApiResourceNtf",new Dictionary<string,object?>{["Res"]=new object[]{new Dictionary<string,object?>{["Type"]=5,["Value"]=gems.GetValue<long>()}}}));
        if(result.Ack["Books"] is System.Text.Json.Nodes.JsonArray { Count:>0 } books)
        {
            var wire=LocalWarBookWire.Books(books);
            tail.Write(protocol.Frame("ApiWarBooksUpdateNtf",new Dictionary<string,object?>{["WarBooks"]=wire,["ReRandWBs"]=Array.Empty<object>()}));
            ack["WarBooks"]=wire;
            if(result.Ack["Loots"] is System.Text.Json.Nodes.JsonArray loots)ack["Loot"]=loots.Select(l=>LocalWarBookWire.Value(l)).ToArray();
        }
        tail.Write(PlayerNtf(character,i.Def.Id));
        tail.Write(protocol.Frame("ApiWarBookGachaAck",ack));
        return new(head.ToArray(),result.ItemEventId,tail.ToArray());
    }
}
