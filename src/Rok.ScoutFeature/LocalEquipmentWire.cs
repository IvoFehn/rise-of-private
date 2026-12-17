using System.Text.Json;
using System.Text.Json.Nodes;
using Rok.Progression;
using System.Globalization;

// Original 1.1.12.20 smithy/equipment messages (EquipHandler.ls) for the own rule local-equipment-v1.
public sealed class LocalEquipmentWire(VersionedProtocolAdapter protocol,LocalEquipmentStore store)
{
    private static readonly HashSet<string> Reads=["ApiGetEquipmentsListReq","ApiGetHeroEquipmentsReq","ApiGetComposeEquipmentTimeReq",
        "ApiGetHoldEquipmentReq","ApiGetEquipMaterialOrdersStatusReq","ApiGetEquipmentPagesReq"];
    private static readonly HashSet<string> Commands=["ApiComposeEquipmentReq","ApiDecomposeEquipmentReq","ApiEquipHeroReq","ApiUnEquipHeroReq",
        "ApiRefineEquipmentReq","ApiAwakeEquipmentReq","ApiComposeEquipMaterialReq","ApiDecomposeEquipMaterialReq","ApiEquipMaterialOrderAddReq",
        "ApiEquipMaterialOrderDelReq","ApiEquipMaterialOrderCancleReq","ApiEquipMaterialOrderEndReq","ApiSaveEquipmentPageReq",
        "ApiLoadEquipmentPageReq","ApiDelEquipmentPagesReq","ApiRenameEquipmentPageReq"];
    // Hold/talent-tree selection, material-substitution forging and per-hero equipment pages are not admitted.
    private static readonly HashSet<string> Refused=["ApiComposeEquipmentTalentTreeReq","ApiQuickComposeEquipmentReq",
        "ApiHeroRenameEquipmentSavePageReq","ApiEquipmentHeroSwitchPageReq","ApiQuickAwakeEquipmentReq"];
    public bool IsRead(string? api)=>api is not null && Reads.Contains(api);
    // local-equipment-rest-v1: quick forge (9716 -> ApiComposeEquipmentAck), quick awaken (9275 -> 9276), talent tree (9710 -> 9711).
    private bool RestCommand(string api)=>api switch
    {
        "ApiQuickComposeEquipmentReq"=>store.Rules.Settings.QuickForge,
        "ApiQuickAwakeEquipmentReq"=>store.Rules.Settings.QuickAwaken,
        "ApiComposeEquipmentTalentTreeReq"=>store.Rules.Settings.TalentTree,
        _=>false
    };
    public bool IsCommand(string? api)=>api is not null && (Commands.Contains(api) || RestCommand(api));
    public bool IsRefused(string? api)=>api is not null && Refused.Contains(api) && !RestCommand(api);
    // ApiGetEquipmentsListAck.AwakeLimit (KVii K=cfg, V=max awake level): EquipHandler P127 -> m_aEquipmentAwakeLimit; the
    // smithy's awaken tab (UIObjectBlackSmithsShopSystem P33) lists only equipment with AwakeLevel < limit, so an empty list
    // hides every item ("no equipment that can be awakened", restc-004 client test). Limit = equipment_equipment.ValidAwakeNum
    // when awakening is on (the server refuses beyond it with 7011).
    public object[] AwakeLimit()=>!store.Rules.Settings.Awaken?[]:store.Rules.Equipment.Values.Where(r=>r.ValidAwakeNum>0).OrderBy(r=>r.Id)
        .Select(r=>(object)new Dictionary<string,object?>{["K"]=r.Id,["V"]=r.ValidAwakeNum}).ToArray();
    public byte[] Ack(int api,int code)=>protocol.Frame("ApiCommAck",new Dictionary<string,object?>{["Api"]=api,["Code"]=code});
    private static (long Account,long Character) Owner(INativeGameStore? actor)
    {
        if(actor is not PostgresNativeGameStore || !long.TryParse(actor.AppUid,out var account) || account<=0 || actor.PlayerId<=1_000_000)
            throw new UnauthorizedAccessException("Authenticated original equipment actor required");
        return(account,checked(actor.PlayerId-1_000_000));
    }

    public byte[] Read(VersionedProtocolAdapter.GatewayFrame request,INativeGameStore? actor){var (account,character)=Owner(actor);return ReadFor(request,account,character);}
    public byte[] ReadFor(VersionedProtocolAdapter.GatewayFrame request,long account,long character)
    {
        var f=request.Fields??new Dictionary<string,object?>();
        try
        {
            switch(request.ApiName)
            {
                case "ApiGetEquipmentsListReq":
                {
                    var equips=store.List(account,character).Select(e=>(object)new Dictionary<string,object?>
                        {["Equip"]=Fields(e),["HeroId"]=e["HeroId"]!.GetValue<int>(),["AwakeLocked"]=false}).ToArray();
                    // Forge probabilities per craft count (own rule: equipment_forge Stage4).
                    var probs=Enumerable.Range(1,store.Rules.MaxForgeTimes).Select(t=>(object)new Dictionary<string,object?>
                        {["Times"]=t,["Prob"]=(float)store.Rules.SpecialProbability(t)}).ToArray();
                    // Own rule: an explicitly empty hide list (EquipHandler.NtfHandlerEquipBluePrintDisplay sets
                    // m_bGetHideFlag), so IsHidenBlueprint/IsHidenEquipment never depend on an unset flag.
                    return Concat(Concat(protocol.Frame("ApiEquipComposeProbsNtf",new Dictionary<string,object?>{["Probs"]=probs}),
                        protocol.Frame("ApiEquipBluePrintDisplayNtf",new Dictionary<string,object?>{["BluePrintIds"]=Array.Empty<object>(),["EquipmentIds"]=Array.Empty<object>()})),
                        protocol.Frame("ApiGetEquipmentsListAck",new Dictionary<string,object?>{["Equips"]=equips,["AwakeLimit"]=AwakeLimit()}));
                }
                case "ApiGetHeroEquipmentsReq":
                {
                    var hero=I(f,"HeroId");
                    return protocol.Frame("ApiGetHeroEquipmentsAck",new Dictionary<string,object?>{["HeroId"]=hero,
                        ["Equipments"]=store.HeroEquipments(account,character,hero).Select(e=>(object)new Dictionary<string,object?>{["Equipment"]=Fields(e.Equip),["Slot"]=e.Slot}).ToArray()});
                }
                case "ApiGetComposeEquipmentTimeReq":
                    return protocol.Frame("ApiGetComposeEquipmentTimeAck",new Dictionary<string,object?>{["ComposeEquipmentTime"]=
                        store.ComposeTimes(account,character,Ints(f,"EquipmentCfgId")).Select(t=>(object)new Dictionary<string,object?>{["K"]=(long)t.Cfg,["V"]=(long)t.Times}).ToArray()});
                case "ApiGetHoldEquipmentReq":
                {
                    // local-equipment-rest-v1 (talentTree): the held special-talent instance (EquipHandler P120 re-opens the choice).
                    var held=store.HoldEquipment(account,character);
                    return protocol.Frame("ApiGetHoldEquipmentAck",held is null?new Dictionary<string,object?>{["EquipId"]=""}
                        :new Dictionary<string,object?>{["EquipId"]=held["Id"]!.GetValue<string>(),["Equip"]=Fields(held)});
                }
                case "ApiGetEquipMaterialOrdersStatusReq":
                    // EquipHandler.RequestGetEquipMaterialOrdersStatus omits expectedApi: its callback is
                    // cleared only by CommAck.Api (otherwise NetMessageMgr "msg timeout" disconnects).
                    return Concat(OrderNtf(store.Orders(account,character)),Ack(request.ApiId,1));
                case "ApiGetEquipmentPagesReq":
                    return protocol.Frame("ApiGetEquipmentPagesAck",new Dictionary<string,object?>{["Pages"]=store.Pages(account,character,Ints(f,"PageIds"))
                        .Select(p=>(object)new Dictionary<string,object?>{["Equipments"]=p.Equipments.Select(e=>(object)new Dictionary<string,object?>
                            {["Equipment"]=Fields(e.Equip),["Slot"]=e.Slot}).ToArray(),["PageName"]=p.Name,["PageIdx"]=p.Page}).ToArray()});
            }
        }
        catch(Exception e) when(e is ArgumentException or KeyNotFoundException or FormatException or InvalidCastException or OverflowException){return Ack(request.ApiId,4);}
        throw new InvalidDataException("Unknown equipment read");
    }

    // Every refusal is answered with ApiCommAck{Api,Code} (Reason is for the server log only); the original
    // callbacks (e.g. AckHandlerComposeEquipMaterial) are cleared by CommAck.Api, otherwise the client waits.
    public (byte[]? Denial,LocalEquipmentResult? Result,string? Reason) Execute(VersionedProtocolAdapter.GatewayFrame request,INativeGameStore? actor,string key)
    {var (account,character)=Owner(actor);return ExecuteFor(request,account,character,key);}
    public (byte[]? Denial,LocalEquipmentResult? Result,string? Reason) ExecuteFor(VersionedProtocolAdapter.GatewayFrame request,long account,long character,string key)
    {
        if(!request.PayloadFullyKnown || request.PayloadHasDuplicateScalars || request.Fields is null)return(Ack(request.ApiId,4),null,"payload-not-exact");
        var f=request.Fields;
        try
        {
            var result=request.ApiName switch
            {
                "ApiComposeEquipmentReq"=>store.Compose(account,character,key,S(f,"BuildingId"),I(f,"EquipmentCfgId")),
                "ApiQuickComposeEquipmentReq"=>store.Compose(account,character,key,S(f,"BuildingId"),I(f,"EquipmentCfgId"),Groups(f)),
                "ApiQuickAwakeEquipmentReq"=>store.Awaken(account,character,key,S(f,"BuildingId"),S(f,"EquipId"),Groups(f)),
                "ApiComposeEquipmentTalentTreeReq"=>store.ChooseTree(account,character,key,S(f,"BuildingId"),S(f,"EquipId"),I(f,"TalentTree")),
                "ApiDecomposeEquipmentReq"=>store.Decompose(account,character,key,S(f,"BuildingId"),S(f,"EquipId"),f.GetValueOrDefault("FullReturn") is true),
                "ApiEquipHeroReq"=>store.Equip(account,character,key,S(f,"EquipId"),I(f,"HeroId"),I(f,"Slot"),I(f,"PageIdx")),
                "ApiUnEquipHeroReq"=>store.Unequip(account,character,key,S(f,"EquipId"),I(f,"HeroId"),I(f,"PageIdx")),
                "ApiRefineEquipmentReq"=>store.Refine(account,character,key,S(f,"BuildingId"),S(f,"EquipId"),f.GetValueOrDefault("Quick") is true,
                    f.GetValueOrDefault("Materials") is IEnumerable<object?> groups?groups.Count():0,
                    store.Rules.Settings.QuickForge && (f.GetValueOrDefault("Quick") is true || f.GetValueOrDefault("Materials") is IEnumerable<object?> { } any && any.Any())?Groups(f):null),
                "ApiAwakeEquipmentReq"=>store.Awaken(account,character,key,S(f,"BuildingId"),S(f,"EquipId")),
                "ApiComposeEquipMaterialReq"=>store.ComposeMaterial(account,character,key,S(f,"BuildingId"),I(f,"ItemId"),I(f,"Count")),
                "ApiDecomposeEquipMaterialReq"=>store.DecomposeMaterial(account,character,key,S(f,"BuildingId"),I(f,"ItemId"),I(f,"Count")),
                "ApiEquipMaterialOrderAddReq"=>Order(f,out var order)?store.AddOrder(account,character,key,S(f,"BuildingId"),I(order,"Index"),I(order,"ItemId"),
                    order.TryGetValue("Count",out var count) && count is not null?Convert.ToInt32(count):1,order.GetValueOrDefault("Seckill") is true):throw new KeyNotFoundException("Order"),
                "ApiEquipMaterialOrderDelReq"=>store.RemoveOrder(account,character,key,S(f,"BuildingId"),I(f,"OrderIdx"),false),
                "ApiEquipMaterialOrderCancleReq"=>store.RemoveOrder(account,character,key,S(f,"BuildingId"),I(f,"OrderIdx"),true),
                "ApiEquipMaterialOrderEndReq"=>store.CollectOrders(account,character,key,S(f,"BuildingId")),
                "ApiSaveEquipmentPageReq"=>store.SavePage(account,character,key,I(f,"HeroId"),I(f,"PageIdx"),S(f,"PageName")),
                "ApiLoadEquipmentPageReq"=>store.LoadPage(account,character,key,I(f,"HeroId"),I(f,"PageIdx")),
                "ApiDelEquipmentPagesReq"=>store.DeletePages(account,character,key,Ints(f,"PageIds")),
                "ApiRenameEquipmentPageReq"=>store.RenamePage(account,character,key,I(f,"PageIdx"),S(f,"PageName")),
                _=>throw new InvalidDataException("Unknown equipment command")
            };
            return(null,result,null);
        }
        catch(LocalEquipmentDeniedException denied){return(Ack(request.ApiId,denied.Code),null,denied.Message);}
        catch(LocalCommanderDeniedException denied){return(Ack(request.ApiId,denied.Code),null,denied.Message);}
        catch(Exception e) when(e is ArgumentException or KeyNotFoundException or FormatException or InvalidCastException or OverflowException or JsonException)
        {return(Ack(request.ApiId,4),null,e.GetType().Name+": "+e.Message);}
    }
    // Scalar request fields for the server log (equipment requests carry no account data).
    public static string Describe(VersionedProtocolAdapter.GatewayFrame request)=>request.Fields is null?"-":
        string.Join(",",request.Fields.Where(f=>f.Value is not IEnumerable<object?> and not IReadOnlyDictionary<string,object?>).Select(f=>f.Key+"="+f.Value));
    // Committed state after the item events: hero updates, changed equipment, then the original reply.
    public byte[] Success(VersionedProtocolAdapter.GatewayFrame request,LocalEquipmentResult result)
    {
        using var output=new MemoryStream();
        foreach(var hero in result.Heroes)output.Write(protocol.Frame("ApiHeroUpdateNtf",hero));
        if(result.Deleted.Count>0)output.Write(protocol.Frame("ApiEquipmentDelNtf",new Dictionary<string,object?>{["Equipments"]=result.Deleted.Cast<object>().ToArray()}));
        var ack=result.Ack;
        var hold=ack["Hold"]?.GetValue<bool>()==true;
        // local-equipment-rest-v1: a newly forged held instance reaches the client list with the chosen tree (9711), not before.
        var updated=hold && request.ApiName is "ApiComposeEquipmentReq" or "ApiQuickComposeEquipmentReq"
            ?result.Updated.Where(e=>e["Id"]!.GetValue<string>()!=ack["EquipId"]!.GetValue<string>()).ToList():result.Updated;
        if(updated.Count>0)output.Write(protocol.Frame("ApiEquipmentGetNtf",new Dictionary<string,object?>{["Equipments"]=updated.Select(e=>(object)Fields(e)).ToArray()}));
        if(result.Orders is { } orders)output.Write(OrderNtf(orders));
        output.Write(request.ApiName switch
        {
            "ApiComposeEquipmentReq" or "ApiRefineEquipmentReq" or "ApiAwakeEquipmentReq" or "ApiQuickComposeEquipmentReq" or "ApiQuickAwakeEquipmentReq"=>protocol.Frame(
                request.ApiName switch{"ApiQuickComposeEquipmentReq"=>"ApiComposeEquipmentAck",_=>request.ApiName.Replace("Req","Ack")},new Dictionary<string,object?>
                {["Hold"]=hold,["Equip"]=Fields(result.Updated.Single(e=>e["Id"]!.GetValue<string>()==ack["EquipId"]!.GetValue<string>())),
                 ["HoldEquipId"]=hold?ack["EquipId"]!.GetValue<string>():""}),
            "ApiComposeEquipmentTalentTreeReq"=>protocol.Frame("ApiComposeEquipmentTalentTreeAck",new Dictionary<string,object?>
                {["Equip"]=Fields(result.Updated.Single(e=>e["Id"]!.GetValue<string>()==ack["EquipId"]!.GetValue<string>()))}),
            "ApiDecomposeEquipmentReq"=>protocol.Frame("ApiDecomposeEquipmentAck",new Dictionary<string,object?>{["EquipId"]=ack["EquipId"]!.GetValue<string>(),["List"]=Items(ack["List"])}),
            "ApiComposeEquipMaterialReq"=>protocol.Frame("ApiComposeEquipMaterialAck",new Dictionary<string,object?>{["ItemId"]=ack["ItemId"]!.GetValue<int>(),["Count"]=ack["Count"]!.GetValue<int>()}),
            "ApiDecomposeEquipMaterialReq"=>protocol.Frame("ApiDecomposeEquipMaterialAck",new Dictionary<string,object?>{["ItemId"]=ack["ItemId"]!.GetValue<int>(),["Count"]=ack["Count"]!.GetValue<int>()}),
            "ApiEquipMaterialOrderEndReq"=>protocol.Frame("ApiEquipMaterialOrderEndAck",new Dictionary<string,object?>{["Materials"]=Items(ack["Materials"])}),
            "ApiLoadEquipmentPageReq"=>protocol.Frame("ApiLoadEquipmentPageAck",new Dictionary<string,object?>{["Code"]=1,
                ["ErrEquipIds"]=ack["ErrEquipIds"]!.AsArray().Select(i=>(object)i!.GetValue<string>()).ToArray()}),
            _=>Ack(request.ApiId,1)
        });
        return output.ToArray();
    }
    public byte[] OrderNtf(IReadOnlyList<Dictionary<string,object?>> orders)=>
        protocol.Frame("ApiEquipMaterialOrderStatusNtf",new Dictionary<string,object?>{["OrdersStatus"]=orders.Cast<object>().ToArray()});
    public static Dictionary<string,object?> Fields(JsonObject e)=>new()
    {
        ["Id"]=e["Id"]!.GetValue<string>(),["TalentTree"]=e["TalentTree"]!.GetValue<int>(),["RefineTimes"]=e["RefineTimes"]!.GetValue<int>(),
        ["AwakeLevel"]=e["AwakeLevel"]!.GetValue<int>(),["HeroId"]=e["HeroId"]!.GetValue<int>(),["RefineCount"]=e["RefineCount"]!.GetValue<int>()
    };
    private static object[] Items(JsonNode? list)=>list!.AsArray().Select(i=>(object)new Dictionary<string,object?>{["Id"]=i!["Id"]!.GetValue<int>(),["Cnt"]=i["Cnt"]!.GetValue<long>()}).ToArray();
    private static byte[] Concat(byte[] a,byte[] b)=>[..a,..b];
    private static bool Order(IReadOnlyDictionary<string,object?> f,out IReadOnlyDictionary<string,object?> order)
    {order=f.GetValueOrDefault("Order") as IReadOnlyDictionary<string,object?>??new Dictionary<string,object?>();return f.GetValueOrDefault("Order") is IReadOnlyDictionary<string,object?>;}
    // EquipMaterialGroup {ItemId, List[ItemInfo{Id, Cnt}]} of quick forge / refine / awaken.
    private static IReadOnlyList<(int ItemId,(int Id,long Cnt)[] List)> Groups(IReadOnlyDictionary<string,object?> f)=>
        (f.GetValueOrDefault("Materials") as IEnumerable<object?>??[]).Select(g=>g is IReadOnlyDictionary<string,object?> d
            ?(I(d,"ItemId"),(d.GetValueOrDefault("List") as IEnumerable<object?>??[]).Select(x=>x is IReadOnlyDictionary<string,object?> i
                ?(I(i,"Id"),i.TryGetValue("Cnt",out var c) && c is not null?Convert.ToInt64(c,CultureInfo.InvariantCulture):0L):throw new FormatException("ItemInfo")).ToArray())
            :throw new FormatException("EquipMaterialGroup")).ToList();
    private static int I(IReadOnlyDictionary<string,object?> f,string key)=>f.TryGetValue(key,out var v) && v is not null?Convert.ToInt32(v):throw new KeyNotFoundException(key);
    private static string S(IReadOnlyDictionary<string,object?> f,string key)=>f.TryGetValue(key,out var v) && v is string s?s:throw new KeyNotFoundException(key);
    private static int[] Ints(IReadOnlyDictionary<string,object?> f,string key)=>f.GetValueOrDefault(key) switch
    {
        null=>[],IEnumerable<object?> list=>list.Select(v=>Convert.ToInt32(v)).ToArray(),var single=>[Convert.ToInt32(single)]
    };
}
