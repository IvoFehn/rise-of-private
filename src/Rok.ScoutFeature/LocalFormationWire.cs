using System.Text.Json;
using System.Text.Json.Nodes;
using Rok.Progression;

// Original 1.1.12.20 formation/war-book messages (HeroFormationHandler.ls, FormationVisitHeroHandler.ls,
// FormationDispatchHandler.ls) for the own rules local-formation-v1, local-warbooks-v1 and local-hero-travel-v1
// (docs/local-rules/formation.md). Every answer matches the client's SendRequest site: the typed Ack when the site
// names an expectedApi, otherwise ApiCommAck{Api,Code} (NetMessageMgr.DispatchAck, proto 35, matches it by Api).
// books == null (formation.warBooks off): no war books exist, every war-book command is refused as in v1.
// travel == null (formation.travel off): hero travel stays locked (local-idle-requests-v1 TravelGetInfoAck).
public sealed class LocalFormationWire(VersionedProtocolAdapter protocol,LocalFormationStore store,LocalCommanderStore commanders,
    LocalWarBookStore? books=null,LocalHeroTravelStore? travel=null,LocalFormationDispatchStore? dispatch=null)
{
    // Sent by HeroFormationHandler.InitFormation/0 on EVENT_GAMELOADING_STEP_DONE when IsEnableFormation, by the
    // Formation building pages and by GameLoadingMgrStep proto 83/7 (dispatch detail, every login).
    private static readonly HashSet<string> Reads=["ApiGetWarBooksListReq","ApiWarBookShopReq","ApiGetWarBookPagesReq","ApiGetFormationSelectReq",
        "ApiFormationGuaranteeReq","ApiFormationDispatchDetailReq","ApiGetTravelAutoRecycleReq"];
    private static readonly HashSet<string> Commands=["ApiOnWarBooksReq","ApiSaveFormationArchive","ApiUnFormationHeroReq"];
    // local-warbooks-v1 commands (answered only with formation.warBooks).
    private static readonly HashSet<string> BookCommands=["ApiOffWarBookReq","ApiWarBooksSellReq","ApiWarBooksLockReq","ApiSelectWarBookReq","ApiReRandWarBookReq",
        "ApiReplaceWarBookBuffReq","ApiWarBookLockAttrReq","ApiResetWarBookRerandTimesReq","ApiWarBookBuyReq"];
    // local-warbook-upgrades-v1 commands (answered only with formation.warBookUpgrades): engrave, sharpen, convert formation.
    private static readonly HashSet<string> UpgradeCommands=["ApiWarBookAddAffixReq","ApiWarBookSmeltReq","ApiWarBookTransFormationReq"];
    // local-hero-travel-v1 commands (answered only with formation.travel).
    private static readonly HashSet<string> TravelCommands=["ApiTravelChoosePartnerReq","ApiTravelStartReq","ApiSetTravelAutoRecycleReq"];
    // local-formation-dispatch-v1 commands (answered only with formation.dispatch).
    private static readonly HashSet<string> DispatchCommands=["ApiFormationDispatchQuestStartReq","ApiFormationDispatchQuestRewardReq"];
    // War books, war-book pages, shop, gacha guarantee and hero travel are not implemented (no war books exist).
    private static readonly Dictionary<string,int> Refused=new()
    {
        ["ApiOffWarBookReq"]=LocalFormationRules.WarBookNotFound,["ApiSelectWarBookReq"]=LocalFormationRules.WarBookNotFound,
        ["ApiWarBooksSellReq"]=LocalFormationRules.WarBookNotFound,["ApiWarBooksLockReq"]=LocalFormationRules.WarBookNotFound,
        ["ApiReRandWarBookReq"]=LocalFormationRules.WarBookNotFound,["ApiReplaceWarBookBuffReq"]=LocalFormationRules.WarBookNotFound,
        ["ApiWarBookLockAttrReq"]=LocalFormationRules.WarBookNotFound,["ApiResetWarBookRerandTimesReq"]=LocalFormationRules.WarBookNotFound,
        ["ApiWarBookAddAffixReq"]=LocalFormationRules.WarBookNotFound,["ApiWarBookSmeltReq"]=LocalFormationRules.WarBookNotFound,
        ["ApiWarBookTransFormationReq"]=LocalFormationRules.WarBookNotFound,["ApiWarBookTransTypeReq"]=LocalFormationRules.WarBookNotFound,
        ["ApiWarBookBuyReq"]=WarBookShopNotFound,["ApiWarBookRefreshReq"]=WarBookShopNotFound,
        ["ApiSaveWarBookPageReq"]=Forbidden,["ApiDelWarBookPagesReq"]=Forbidden,["ApiWarBookPageNameSaveReq"]=Forbidden,["ApiChooseHeroPageReq"]=Forbidden,
        ["ApiFormationGuaranteeSelectReq"]=Forbidden,["ApiFormationGuaranteeTransferInfoReq"]=Forbidden,["ApiFormationGuaranteeTransferReq"]=Forbidden,
        ["ApiSetTravelAutoRecycleReq"]=Forbidden,["ApiTravelStartReq"]=Forbidden,["ApiTravelChoosePartnerReq"]=Forbidden,
        ["ApiFormationDispatchQuestStartReq"]=Forbidden,["ApiFormationDispatchQuestRewardReq"]=Forbidden,
        // Not sent by FormationDispatchHandler 1.1.12.20 (no cancel in the client): refused.
        ["ApiFormationDispatchQuestCancelReq"]=Forbidden
    };
    private const int WarBookShopNotFound=7038,Forbidden=8;
    public LocalWarBookStore? Books=>books;
    public VersionedProtocolAdapter Protocol=>protocol;
    // UIObjectFormationVisitHerosPage proto 1 opens "Helden besuchen" only with SwitchFunctionMgr.IsSwitchOn2
    // ("formation_dispatch_visit_enable") == 1 (otherwise LC_COMMON_EQUIP_GRAYTEST_ERROR_1); sent at login with local-hero-travel-v1.
    // The same switch gates FormationDispatchHandler.IsEnable (Lua 731-736) and UIObjectFormationDispatchPage proto 0
    // (local-formation-dispatch-v1).
    public IReadOnlyList<string> ClientSwitches=>travel is not null || dispatch is not null?["formation_dispatch_visit_enable"]:[];
    public LocalFormationDispatchStore? Dispatch=>dispatch;
    // Hero travel action points: local-combat-v1 (LocalMarchService.SpendActionPoints) unless a component check sets its own.
    public Func<Npgsql.NpgsqlConnection,Npgsql.NpgsqlTransaction,long,double,bool>? SpendActionPoints {get;init;}
    public LocalHeroTravelStore? Travel=>travel;
    // local-warbook-rest-v1 (formation.warBookRest): pages, guarantee, event gacha, gamble, type converter, special shop, refresh.
    public LocalWarBookPages? Pages {get;init;}=LocalWarBookPages.Current;
    public LocalWarBookRest? Rest {get;init;}=LocalWarBookRest.Current;
    // Simple (non-commander) requests answered like reads: page save/delete/rename, guarantee/special-shop lists.
    private static readonly HashSet<string> PageReads=["ApiSaveWarBookPageReq","ApiDelWarBookPagesReq","ApiWarBookPageNameSaveReq"];
    public bool IsRead(string? api)=>api is not null && (Reads.Contains(api) || travel is not null && api=="ApiTravelGetInfoReq" ||
        Pages is not null && PageReads.Contains(api) || Rest is not null && Rest.IsRead(api));
    public bool IsCommand(string? api)=>api is not null && (Commands.Contains(api) || books is not null && BookCommands.Contains(api) ||
        books is not null && store.Rules.Settings.WarBookUpgrades && UpgradeCommands.Contains(api) || travel is not null && TravelCommands.Contains(api) ||
        dispatch is not null && DispatchCommands.Contains(api) || Pages is not null && api=="ApiChooseHeroPageReq" || Rest is not null && Rest.IsCommand(api));
    public bool IsRefused(string? api)=>api is not null && Refused.ContainsKey(api) && !IsCommand(api) && !IsRead(api);
    public byte[] Ack(int api,int code)=>protocol.Frame("ApiCommAck",new Dictionary<string,object?>{["Api"]=api,["Code"]=code});
    public byte[] Refuse(VersionedProtocolAdapter.GatewayFrame request)=>Ack(request.ApiId,Refused[request.ApiName!]);
    private static (long Account,long Character) Owner(INativeGameStore? actor)
    {
        if(actor is not PostgresNativeGameStore || !long.TryParse(actor.AppUid,out var account) || account<=0 || actor.PlayerId<=1_000_000)
            throw new UnauthorizedAccessException("Authenticated original formation actor required");
        return(account,checked(actor.PlayerId-1_000_000));
    }
    private static readonly object[] None=[];

    public byte[] Read(VersionedProtocolAdapter.GatewayFrame request,INativeGameStore? actor){var (account,character)=Owner(actor);return ReadFor(request,account,character);}
    public byte[] ReadFor(VersionedProtocolAdapter.GatewayFrame request,long account,long character,int? heroKvkState=null)
    {
        if(Pages is not null && request.ApiName is "ApiGetWarBookPagesReq" or "ApiSaveWarBookPageReq" or "ApiDelWarBookPagesReq" or "ApiWarBookPageNameSaveReq")
            return PageRead(request,account,character);
        if(Rest is not null && Rest.IsRead(request.ApiName))return Rest.Read(this,request,account,character,heroKvkState??LocalHeroKvk.KvkState);
        return BaseRead(request,account,character,heroKvkState);
    }
    // local-warbook-pages-v1: 6101 typed Ack, 6103/6105/6106 CommAck (protos 125/126/129/131).
    private byte[] PageRead(VersionedProtocolAdapter.GatewayFrame request,long account,long character)
    {
        var f=request.Fields??new Dictionary<string,object?>();var now=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        try
        {
            switch(request.ApiName)
            {
                case "ApiGetWarBookPagesReq":
                    return protocol.Frame("ApiGetWarBookPagesAck",new Dictionary<string,object?>{["Pages"]=Pages!.List(account,character,Ints(f,"Pages"))
                        .Select(p=>(object)LocalWarBookPages.Wire(p)).ToArray()});
                case "ApiSaveWarBookPageReq":
                {
                    if(!request.PayloadFullyKnown || request.PayloadHasDuplicateScalars)return Ack(request.ApiId,4);
                    var archive=f.GetValueOrDefault("FormationArchive") as IReadOnlyDictionary<string,object?>??new Dictionary<string,object?>();
                    var formation=archive.TryGetValue("Formation",out var id) && id is not null?Convert.ToInt32(id):0;
                    var slots=(archive.GetValueOrDefault("Archive") as IEnumerable<object?>??[]).Select(s=>s is IReadOnlyDictionary<string,object?> slot
                        ?(slot.TryGetValue("Slot",out var n) && n is not null?Convert.ToInt32(n):0,slot.GetValueOrDefault("WarBookId") as string??"")
                        :throw new FormatException("War book slot")).ToArray();
                    Pages!.Save(account,character,I(f,"PageIndex"),f.GetValueOrDefault("PageName") as string??"",formation,slots,now);
                    return Ack(request.ApiId,1);
                }
                case "ApiDelWarBookPagesReq":Pages!.Delete(account,character,Ints(f,"Pages"));return Ack(request.ApiId,1);
                default:Pages!.Rename(account,character,I(f,"PageIdx"),f.GetValueOrDefault("Name") as string??"",now);return Ack(request.ApiId,1);
            }
        }
        catch(LocalCommanderDeniedException denied){return Ack(request.ApiId,denied.Code);}
        catch(Exception e) when(e is ArgumentException or KeyNotFoundException or FormatException or InvalidCastException or OverflowException){return Ack(request.ApiId,4);}
    }
    private byte[] BaseRead(VersionedProtocolAdapter.GatewayFrame request,long account,long character,int? heroKvkState)=>request.ApiName switch
    {
        // HeroFormationHandler proto 7/0: RefreshAllWarBook(WarBooks), RefreshAllReRands(ReRandWBs).
        "ApiGetWarBooksListReq"=>WarBookList(account,character),
        // Proto 101: no expectedApi, empty callback; the shop arrives as ApiWarBookShopNtf (proto 102, every shop "or {}").
        // Without war books: no shop sub-message, ShowBuildingGuideIcon (proto 107) then finds no LastRefreshTm (no bubble).
        "ApiWarBookShopReq"=>[..protocol.Frame("ApiWarBookShopNtf",ShopInfo(account,character)),..Ack(request.ApiId,1)],
        // Proto 125/0: BuildAllArchive(Pages); no saved war-book pages.
        "ApiGetWarBookPagesReq"=>protocol.Frame("ApiGetWarBookPagesAck",new Dictionary<string,object?>{["Pages"]=None}),
        // Proto 139/0: FormationSelection = Formation (only sent with a Formation building).
        "ApiGetFormationSelectReq"=>protocol.Frame("ApiGetFormationSelectAck",new Dictionary<string,object?>
            {["Formation"]=store.Selection(account,character).Cast<object>().ToArray()}),
        // Proto 145/0 -> HandleFormationGuaranteeNtf: no war-book gacha, no guarantee counters.
        "ApiFormationGuaranteeReq"=>protocol.Frame("ApiFormationGuaranteeAck",new Dictionary<string,object?>{["GuaranteeTimes"]=None}),
        // FormationDispatchHandler proto 2 sends without callback; proto 3 HandleDispatchDetail returns at Open=false
        // (isFormationDispatchOpen=false). With local-formation-dispatch-v1 the quest list of the day (generated/refreshed on read).
        "ApiFormationDispatchDetailReq"=>protocol.Frame("ApiFormationDispatchDetailNtf",dispatch is null?LocalFormationDispatchStore.Closed()
            :dispatch.Read(account,character,heroKvkState??LocalHeroKvk.KvkState)),
        // FormationVisitHeroHandler proto 60/0: auto-recycle filter (stored with local-hero-travel-v1, otherwise all off).
        "ApiGetTravelAutoRecycleReq"=>protocol.Frame("ApiGetTravelAutoRecycleAck",travel is null
            ?new Dictionary<string,object?>{["Elite"]=false,["Epic"]=false,["NoInscription"]=false,["SingleInscription"]=false}
            :WithDb(db=>travel.AutoRecycle(db,character),account,character)),
        // FormationVisitHeroHandler proto 4/5 (local-hero-travel-v1).
        "ApiTravelGetInfoReq" when travel is not null=>protocol.Frame("ApiTravelGetInfoAck",WithDb(db=>travel.Info(db,character,heroKvkState??LocalHeroKvk.KvkState),account,character)),
        _=>throw new InvalidDataException("Unknown formation read")
    };
    private Dictionary<string,object?> WithDb(Func<Npgsql.NpgsqlConnection,Dictionary<string,object?>> read,long account,long character)
    {
        store.Selection(account,character); // ownership check (throws for a foreign character)
        using var db=new Npgsql.NpgsqlConnection(store.Connection);db.Open();
        return read(db);
    }
    private byte[] WarBookList(long account,long character)
    {
        if(books is null)return protocol.Frame("ApiGetWarBooksListAck",new Dictionary<string,object?>{["WarBooks"]=None,["ReRandWBs"]=None});
        var (list,rerands)=books.List(account,character);
        return protocol.Frame("ApiGetWarBooksListAck",new Dictionary<string,object?>
        {
            ["WarBooks"]=LocalWarBookWire.Books(list),
            ["ReRandWBs"]=rerands.Select(r=>(object)new Dictionary<string,object?>{["Id"]=r.Id,["Buffs"]=Buffs(r.Buffs)}).ToArray()
        });
    }
    private static object[] Buffs(JsonArray buffs)=>buffs.Select(b=>(object)new Dictionary<string,object?>
        {["Type"]=b!["Type"]!.GetValue<int>(),["Val"]=Convert.ToDouble(LocalWarBookWire.Value(b["Val"]),System.Globalization.CultureInfo.InvariantCulture)}).ToArray();
    // WarBookShopInfo: NormalShop of formation_warbook_normal_shop (local-warbooks-v1); random/high shop stay absent.
    private Dictionary<string,object?> ShopInfo(long account,long character)
    {
        if(books is null)return new();
        var (goods,next)=books.Shop(account,character);
        return new(){["NormalShop"]=new Dictionary<string,object?>{["NextRefreshTm"]=next,["Goods"]=goods.Select(g=>(object)Goods(g.Goods,g.Left)).ToArray(),
            ["LastRefreshTm"]=next-86_400_000}};
    }
    // WBGoods as UIObjectFormationShop proto 23 reads it: Item, Cost.Loots[1], Count (purchases left; 0 = sold out), Discount.
    private static Dictionary<string,object?> Goods(LocalWarBookRules.ShopGoods g,int left)=>new()
    {
        ["Id"]=g.Id,["Cost"]=new Dictionary<string,object?>{["Loots"]=new object[]{new Dictionary<string,object?>{["Type"]=2,["SubType"]=g.CostItem,["Value"]=g.CostCount}}},
        ["Count"]=left,["LimitNum"]=g.LimitNum,["Item"]=new Dictionary<string,object?>{["Type"]=2,["SubType"]=g.ItemId,["Value"]=1L},
        ["GoodsType"]=LocalWarBookStore.GoodsNormal,["Discount"]=g.Discount
    };

    // ApiSetFormationSelectReq: proto 140/0 accepts only CommAck Code OK and keeps its own list.
    public byte[] Select(VersionedProtocolAdapter.GatewayFrame request,INativeGameStore? actor,long now)
    {
        var (account,character)=Owner(actor);
        if(!request.PayloadFullyKnown || request.PayloadHasDuplicateScalars || request.Fields is null)return Ack(request.ApiId,4);
        try
        {
            var ids=Ints(request.Fields,"Formation");
            store.Rules.RequireOpen(LocalHeroKvk.KvkState,store.BuildingLevel(account,character));
            store.SetSelection(account,character,ids,now);
            return Ack(request.ApiId,1);
        }
        catch(LocalCommanderDeniedException denied){return Ack(request.ApiId,denied.Code);}
        catch(Exception e) when(e is ArgumentException or KeyNotFoundException or FormatException or InvalidCastException or OverflowException){return Ack(request.ApiId,4);}
    }

    public (byte[]? Denial,LocalCommanderResult? Result) Execute(VersionedProtocolAdapter.GatewayFrame request,INativeGameStore? actor,string key)
    {var (account,character)=Owner(actor);return ExecuteFor(request,account,character,key,LocalHeroKvk.KvkState);}
    public (byte[]? Denial,LocalCommanderResult? Result) ExecuteFor(VersionedProtocolAdapter.GatewayFrame request,long account,long character,string key,int heroKvkState)
    {
        if(!request.PayloadFullyKnown || request.PayloadHasDuplicateScalars || request.Fields is null)return(Ack(request.ApiId,4),null);
        var f=request.Fields;
        try
        {
            switch(request.ApiName)
            {
                case "ApiUnFormationHeroReq":
                    return(null,books is not null?books.RemoveFormation(account,character,key,heroKvkState,I(f,"HeroId"))
                        :commanders.RemoveFormation(account,character,key,store.Rules,heroKvkState,I(f,"HeroId")));
                case "ApiOnWarBooksReq" or "ApiSaveFormationArchive":
                {
                    var hero=I(f,"HeroId");
                    // OnWarBooksReq / SaveFormationArchive: {HeroId, Archive{Formation, Archive[{Slot,WarBookId}]}} (proto 21/0, 22).
                    var archive=f.GetValueOrDefault("Archive") as IReadOnlyDictionary<string,object?>??throw new KeyNotFoundException("Archive");
                    // Optional int32: an unset (0) formation id may be absent on the wire -> 0 -> FormationNotFound.
                    var formation=archive.TryGetValue("Formation",out var id) && id is not null?Convert.ToInt32(id):0;
                    var slots=(archive.GetValueOrDefault("Archive") as IEnumerable<object?>??[]).Select(s=>s is IReadOnlyDictionary<string,object?> slot
                        ?(slot.TryGetValue("Slot",out var n) && n is not null?Convert.ToInt32(n):0,slot.GetValueOrDefault("WarBookId") as string??"")
                        :throw new FormatException("War book slot")).ToArray();
                    var activate=request.ApiName=="ApiOnWarBooksReq";
                    return(null,books is not null?books.SetFormation(account,character,key,heroKvkState,hero,formation,slots,activate)
                        :commanders.SetFormation(account,character,key,store.Rules,heroKvkState,hero,formation,slots,activate));
                }
                // local-warbook-pages-v1: ChooseHeroPageReq {HeroId, PageIndex} (proto 128, CommAck) wears the stored page.
                case "ApiChooseHeroPageReq" when Pages is not null:
                    return(null,Pages.Choose(account,character,key,heroKvkState,I(f,"HeroId"),I(f,"PageIndex")));
            }
            if(Rest is not null && Rest.IsCommand(request.ApiName))return(null,Rest.Execute(this,request,account,character,key,heroKvkState));
            if(books is null)throw new InvalidDataException("War-book command without war-book rule");
            var result=request.ApiName switch
            {
                // OffWarBookReq {WarBookId, HeroId} (proto 77/78).
                "ApiOffWarBookReq"=>books.Off(account,character,key,heroKvkState,I(f,"HeroId"),S(f,"WarBookId")),
                // WarBooksSellReq {WarBookIds, Preview, AutoRecycle} (proto 84); Preview reports the loot only.
                "ApiWarBooksSellReq" when f.GetValueOrDefault("Preview") is true=>null,
                "ApiWarBooksSellReq"=>books.Sell(account,character,key,Strings(f,"WarBookIds")),
                // WarBooksLockReq {Action, WarBooksId, Source} (proto 86).
                "ApiWarBooksLockReq"=>books.Lock(account,character,key,f.GetValueOrDefault("Action") is true,Strings(f,"WarBooksId")),
                "ApiSelectWarBookReq"=>books.Select(account,character,key,Strings(f,"Ids")),
                // ReRandWarBookReq {WarBookId, GiveUp} (proto 108) -> ApiReRandWarBookAck.
                "ApiReRandWarBookReq"=>books.Reroll(account,character,key,S(f,"WarBookId"),f.GetValueOrDefault("GiveUp") is true),
                // ReplaceWarBookBuffReq {WarBookId, IsReplace} (proto 110) -> ApiReplaceWarBookBuffAck.
                "ApiReplaceWarBookBuffReq"=>books.Replace(account,character,key,S(f,"WarBookId"),f.GetValueOrDefault("IsReplace") is true),
                // WarBookLockAttrReq {WarBookId, LockAttr0..2} (proto 112).
                "ApiWarBookLockAttrReq"=>books.LockAttributes(account,character,key,S(f,"WarBookId"),
                    [f.GetValueOrDefault("LockAttr0") is true,f.GetValueOrDefault("LockAttr1") is true,f.GetValueOrDefault("LockAttr2") is true]),
                "ApiResetWarBookRerandTimesReq"=>books.ResetRerolls(account,character,key,S(f,"WarBookId")),
                // local-warbook-upgrades-v1. WarBookAddAffixReq {WarBookId, ItemId = tostring(item)} (proto 108/0, CommAck).
                "ApiWarBookAddAffixReq"=>books.Engrave(account,character,key,S(f,"WarBookId"),ItemText(f,"ItemId")),
                // WarBookSmeltReq {WarBookId, AttrIndex = index - 1} (proto 109/0) -> ApiWarBookSmeltAck; AttrIndex 0 may be absent on the wire.
                "ApiWarBookSmeltReq"=>books.Sharpen(account,character,key,S(f,"WarBookId"),f.TryGetValue("AttrIndex",out var ai) && ai is not null?Convert.ToInt32(ai):0),
                // WarBookTransFormationReq {WarBookId, Formation} (proto 157/0) -> ApiWarBookTransFormationAck.
                "ApiWarBookTransFormationReq"=>books.ConvertFormation(account,character,key,S(f,"WarBookId"),I(f,"Formation")),
                // WarBookBuyReq {Kind, Id, Num} (proto 132).
                "ApiWarBookBuyReq"=>books.Buy(account,character,key,I(f,"Kind"),I(f,"Id"),I(f,"Num")),
                // FormationDispatchQuestStartReq {Quests[{QuestId, HeroList, CfgId}], OneClick} (FormationDispatchHandler proto 9; OneClick unused).
                "ApiFormationDispatchQuestStartReq"=>dispatch!.Start(account,character,key,heroKvkState,DispatchQuests(f),ActionPoints("dispatch-without-action-points")),
                // FormationQuestCommonReq {QuestId} (proto 10; -1 = dispatch chest, UIObjectFormationDispatchPage proto 26/0).
                "ApiFormationDispatchQuestRewardReq"=>dispatch!.Reward(account,character,key,heroKvkState,I(f,"QuestId")),
                "ApiTravelChoosePartnerReq"=>travel!.ChoosePartner(account,character,key,heroKvkState,I(f,"PartnerHeroId")),
                "ApiSetTravelAutoRecycleReq"=>travel!.SetAutoRecycle(account,character,key,f),
                // TravelStartReq {Times, UseType} (FormationVisitHeroHandler proto 14); UseType Ap = 0 may be absent on the wire.
                "ApiTravelStartReq"=>travel!.Start(account,character,key,heroKvkState,f.TryGetValue("Times",out var t) && t is not null?Convert.ToInt32(t):1,
                    f.TryGetValue("UseType",out var u) && u is not null?Convert.ToInt32(u):LocalHeroTravelRules.UseAp,
                    ActionPoints("travel-without-action-points")),
                _=>throw new InvalidDataException("Unknown formation command")
            };
            if(result is null)
            {
                var loot=books.SellPreview(account,character,Strings(f,"WarBookIds"));
                return(protocol.Frame("ApiWarBooksSellAck",new Dictionary<string,object?>{["Loots"]=LocalWarBookWire.Value(LocalWarBookStore.Loots(loot))}),null);
            }
            return(null,result);
        }
        catch(LocalCommanderDeniedException denied){return(Ack(request.ApiId,denied.Code),null);}
        catch(Exception e) when(e is ArgumentException or KeyNotFoundException or FormatException or InvalidCastException or OverflowException or JsonException)
        {return(Ack(request.ApiId,4),null);}
    }
    // HeroUpdateNtf with the new HeroInfo, war-book deletions/updates, shop goods, then the typed Ack or CommAck OK
    // (callbacks 21/1, 22/0, 79/1, 84, 87, 109, 111, 113, 126, 133 check Code == OK or read the typed Ack).
    public byte[] Success(VersionedProtocolAdapter.GatewayFrame request,LocalCommanderResult result)
    {
        using var output=new MemoryStream();
        var ack=result.Ack;
        // local-warbook-rest-v1: gem balance after a gem cost (ApiResourceNtf Type 5) before everything else.
        if(ack["Gems"] is JsonValue gems)output.Write(protocol.Frame("ApiResourceNtf",new Dictionary<string,object?>{["Res"]=new object[]{
            new Dictionary<string,object?>{["Type"]=5,["Value"]=gems.GetValue<long>()}}}));
        foreach(var hero in result.Heroes)output.Write(protocol.Frame("ApiHeroUpdateNtf",hero));
        // local-warbook-rest-v1: extra pushes before the books (e.g. ApiFormationGuaranteeNtf, ApiWarbookGambleNtf, shop updates).
        if(ack["Pre"] is JsonArray pre)
            foreach(var p in pre.OfType<JsonObject>()){var fields=LocalWarBookWire.Fields(p);var api=(string)fields["Api"]!;fields.Remove("Api");output.Write(protocol.Frame(api,fields));}
        if(ack["Deleted"] is JsonArray { Count:>0 } deleted)
            output.Write(protocol.Frame("ApiWarBooksDelNtf",new Dictionary<string,object?>{["Ids"]=deleted.Select(d=>(object)(string)d!).ToArray()}));
        if(ack["Books"] is JsonArray { Count:>0 } changed)
            output.Write(protocol.Frame("ApiWarBooksUpdateNtf",new Dictionary<string,object?>{["WarBooks"]=LocalWarBookWire.Books(changed),["ReRandWBs"]=None}));
        if(ack["Goods"] is JsonObject goods && books is not null)
        {
            var g=books.Rules.Shop.Single(s=>s.Id==goods["Id"]!.GetValue<int>());
            output.Write(protocol.Frame("ApiWarBookGoodsNtf",Goods(g,goods["Left"]!.GetValue<int>())));
        }
        // Hero travel spent action points: ApiPVEInfoNtf 8031 before the Ack (client CanVisit reads PveHandler.GetAP).
        if(ack["PveInfo"] is JsonValue pve && pve.GetValue<long>() is var character && character>0 && LocalMarchService.Current is {Combat:not null} marches)
            output.Write(protocol.Frame("ApiPVEInfoNtf",marches.PveInfoFields(marches.PveInfo(character))));
        // local-formation-dispatch-v1: the changed quest list before the CommAck / RewardAck (HandleDispatchDetail).
        if(ack["DispatchDetail"] is JsonObject detail)output.Write(protocol.Frame("ApiFormationDispatchDetailNtf",LocalWarBookWire.Fields(detail)));
        if(ack["Reply"] is JsonObject reply)
        {
            var api=(string)reply["Api"]!;
            var fields=LocalWarBookWire.Fields(reply);fields.Remove("Api");fields.Remove("Cost");
            if(reply["Wbbs"] is JsonArray wbbs)fields["Wbbs"]=Buffs(wbbs);
            if(reply["WarBooks"] is JsonArray travelled)fields["WarBooks"]=LocalWarBookWire.Books(travelled);
            // ApiWarBookSmeltAck / ApiWarBookTransFormationAck {WarBook} (callbacks 109/0/0 and 157/0/0 BuildSingleWarBook(ack.WarBook)).
            if(reply["WarBook"] is JsonObject single)fields["WarBook"]=LocalWarBookWire.Book(single);
            if(reply["Books"] is JsonArray dispatched)fields["Books"]=LocalWarBookWire.Books(dispatched);
            output.Write(protocol.Frame(api,fields));
        }
        else output.Write(Ack(request.ApiId,1));
        return output.ToArray();
    }
    // Hero travel / dispatch action points: local-combat-v1 (LocalMarchService.SpendActionPoints) unless a check sets its own.
    private Func<Npgsql.NpgsqlConnection,Npgsql.NpgsqlTransaction,long,double,bool> ActionPoints(string why)=>SpendActionPoints??
        (LocalMarchService.Current is {Combat:not null} m?(db,tx,c,cost)=>m.SpendActionPoints(db,tx,c,cost) is not null
            :throw new LocalCommanderDeniedException(LocalHeroTravelRules.TravelLocked,why));
    private static (int QuestId,int CfgId,int[] Heroes)[] DispatchQuests(IReadOnlyDictionary<string,object?> f)=>(f.GetValueOrDefault("Quests") as IEnumerable<object?>??[])
        .Select(q=>q is IReadOnlyDictionary<string,object?> d?(I(d,"QuestId"),d.TryGetValue("CfgId",out var c) && c is not null?Convert.ToInt32(c):0,Ints(d,"HeroList"))
            :throw new FormatException("Dispatch quest")).ToArray();
    private static int I(IReadOnlyDictionary<string,object?> f,string key)=>f.TryGetValue(key,out var v) && v is not null?Convert.ToInt32(v):throw new KeyNotFoundException(key);
    private static int ItemText(IReadOnlyDictionary<string,object?> f,string key)=>f.GetValueOrDefault(key) is string s &&
        int.TryParse(s,System.Globalization.NumberStyles.None,System.Globalization.CultureInfo.InvariantCulture,out var id) && id>0?id:throw new FormatException(key);
    private static string S(IReadOnlyDictionary<string,object?> f,string key)=>f.GetValueOrDefault(key) as string is { Length:>0 } s?s:throw new KeyNotFoundException(key);
    private static string[] Strings(IReadOnlyDictionary<string,object?> f,string key)=>f.GetValueOrDefault(key) switch
    {
        null=>[],string one=>[one],IEnumerable<object?> list=>list.Select(v=>v as string??throw new FormatException(key)).ToArray(),_=>throw new FormatException(key)
    };
    private static int[] Ints(IReadOnlyDictionary<string,object?> f,string key)=>f.GetValueOrDefault(key) switch
    {
        null=>[],IEnumerable<object?> list=>list.Select(v=>Convert.ToInt32(v)).ToArray(),var single=>[Convert.ToInt32(single)]
    };
}
