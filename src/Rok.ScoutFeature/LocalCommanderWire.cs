using System.Text.Json;
using System.Text.Json.Nodes;
using Rok.Progression;

// Original 1.1.12.20 tavern/commander messages for the own rules local-commanders-v1 and (commanders.v2) local-commanders-v2.
public sealed class LocalCommanderWire(VersionedProtocolAdapter protocol,LocalCommanderStore store)
{
    private static readonly HashSet<string> Commands=["ApiTavernDrawReq","ApiHeroComposeReq","ApiHeroAddExpReq","ApiHeroUpgradeSkillReq",
        "ApiHeroUpgradeStarReq","ApiHeroAwakeReq","ApiHeroUpgradeTalentReq","ApiHeroResetTalentReq","ApiHeroSwitchTalentReq","ApiHeroRenameTalentPageReq"];
    // local-commanders-v2 commands (only with commanders.v2.enabled).
    private static readonly HashSet<string> V2Commands=["ApiHeroLockReq","ApiHeroUpSkillLockReq","ApiHeroResetSkillReq","ApiHeroPieceExchangeReq",
        "ApiHeroUpgradeTalentOneStepReq","ApiHeroApplyTalentPlanReq","ApiLegendTavernShopBuyReq","ApiScriptKVKTavernCycleTaskLootReq"];
    // local-commanders-v2 reads without state change (answered by Read; registered in ScoutFeatureSocket next to ApiTavernInfoReq).
    private static readonly HashSet<string> V2Reads=["ApiLegendTavernProbsReq","ApiLegendTavernShopDetailReq","ApiGetHeroTalentRecommendReq",
        "ApiHeroAssistSkillUpReq","ApiHeroAssistSkillCancleReq"];
    // ApiFteAddHeroReq(392) only with the played intro (local-fte-v1); otherwise unchanged (no reply).
    public bool IsCommand(string? api)=>api is not null && (Commands.Contains(api) || store.Rules.V2 && V2Commands.Contains(api) ||
        api=="ApiFteAddHeroReq" && LocalFteStore.Current is not null);
    public bool IsRead(string? api)=>api is not null && store.Rules.V2 && V2Reads.Contains(api);
    public byte[] Ack(int api,int code)=>protocol.Frame("ApiCommAck",new Dictionary<string,object?>{["Api"]=api,["Code"]=code});
    public byte[] Read(VersionedProtocolAdapter.GatewayFrame request,INativeGameStore? actor)
    {
        var (account,character)=Owner(actor);
        try
        {
            return request.ApiName switch
            {
                "ApiLegendTavernProbsReq"=>protocol.Frame("ApiLegendTavernProbsNtf",new Dictionary<string,object?>{["Probs"]=store.LegendProbabilities()}),
                "ApiLegendTavernShopDetailReq"=>protocol.Frame("ApiLegendTavernShopDetailAck",store.LegendShop(account,character)),
                // Own rule: no usage statistics on this server -> empty recommendation (client shows no ranking).
                "ApiGetHeroTalentRecommendReq"=>protocol.Frame("ApiGetHeroTalentRecommendAck",new Dictionary<string,object?>{["Code"]=1,["Infos"]=Array.Empty<object>()}),
                // Commander assist exists only on the TopKVK/S10 maps (HeroAssistHandler.GetCurHeroAssistTypeByCurMap): not offered here.
                _=>Ack(request.ApiId,LocalCommanderRules.Forbidden)
            };
        }
        catch(LocalCommanderDeniedException denied){return Ack(request.ApiId,denied.Code);}
    }
    private static (long Account,long Character) Owner(INativeGameStore? actor)
    {
        if(actor is not PostgresNativeGameStore || !long.TryParse(actor.AppUid,out var account) || account<=0 || actor.PlayerId<=1_000_000)
            throw new UnauthorizedAccessException("Authenticated original commander actor required");
        return(account,checked(actor.PlayerId-1_000_000));
    }

    public byte[] TavernInfo(INativeGameStore? actor){var (account,character)=Owner(actor);return TavernInfoFor(account,character);}
    public byte[] TavernInfoFor(long account,long character)=>protocol.Frame("ApiTavernInfoAck",store.TavernInfo(account,character));
    // Overlay documents replace retained documents of the same hero; new heroes are appended.
    public Dictionary<string,object?>[] MergeHeroes(Dictionary<string,object?>[] retained,INativeGameStore? actor)
    {
        var (account,character)=Owner(actor);
        var merged=retained.ToDictionary(h=>Convert.ToInt32(h["HeroId"]));
        foreach(var hero in store.OverlayHeroes(account,character))merged[LocalCommanderRules.Id(hero)]=store.HeroFields(hero);
        if(LocalMarchService.Current is { } marches)LocalMarchService.ApplyHeroStates(marches.BusyHeroIds(character),merged.Values); // local-hero-march-state-v1
        return merged.OrderBy(p=>p.Key).Select(p=>p.Value).ToArray();
    }
    // Original HeroHandler.HeroInfoReq sends HeroID; only overlay heroes are answered here.
    public byte[]? HeroInfo(VersionedProtocolAdapter.GatewayFrame request,INativeGameStore? actor)
    {
        if(request.Fields?.GetValueOrDefault("HeroID") is not int id)return null;
        var (account,character)=Owner(actor);
        var hero=store.OverlayHeroes(account,character).SingleOrDefault(h=>LocalCommanderRules.Id(h)==id);
        return hero is null?null:protocol.Frame("ApiHeroInfoAck",store.HeroFields(hero));
    }

    public (byte[]? Denial,LocalCommanderResult? Result) Execute(VersionedProtocolAdapter.GatewayFrame request,INativeGameStore? actor,string key)
    {var (account,character)=Owner(actor);return ExecuteFor(request,account,character,key);}
    public (byte[]? Denial,LocalCommanderResult? Result) ExecuteFor(VersionedProtocolAdapter.GatewayFrame request,long account,long character,string key)
    {
        IReadOnlyDictionary<string,object?> f;
        if(request.ApiName=="ApiFteAddHeroReq")
        {
            try{return(null,store.FteAddHero(account,character,key));}
            catch(LocalCommanderDeniedException denied){return(Ack(request.ApiId,denied.Code),null);}
        }
        if(!request.PayloadFullyKnown || request.PayloadHasDuplicateScalars || request.Fields is null)return(Ack(request.ApiId,4),null);
        f=request.Fields;
        try
        {
            var result=request.ApiName switch
            {
                "ApiTavernDrawReq"=>store.Draw(account,character,key,I(f,"Mode"),I(f,"Type"),I(f,"Times")),
                "ApiHeroComposeReq"=>store.Compose(account,character,key,I(f,"PieceId")),
                "ApiHeroAddExpReq"=>store.AddExperience(account,character,key,Xp(f)),
                "ApiHeroUpgradeSkillReq"=>store.UpgradeSkill(account,character,key,I(f,"Id"),I(f,"PieceId")),
                "ApiHeroUpgradeStarReq"=>store.UpgradeStar(account,character,key,I(f,"Id"),
                    f.GetValueOrDefault("Pieces") is IEnumerable<object?> pieces?pieces.Select(p=>Convert.ToInt32(p)).ToArray():[]),
                "ApiHeroAwakeReq"=>store.Awaken(account,character,key,I(f,"HeroId")),
                "ApiHeroUpgradeTalentReq"=>store.UpgradeTalent(account,character,key,I(f,"Id"),I(f,"TalentId"),Optional(f,"PageIdx")),
                "ApiHeroResetTalentReq"=>store.ResetTalents(account,character,key,I(f,"Id"),f.GetValueOrDefault("Buy") is true,Optional(f,"PageIdx")),
                "ApiHeroSwitchTalentReq"=>store.SwitchTalentPage(account,character,key,I(f,"Id"),I(f,"PageIdx")),
                "ApiHeroRenameTalentPageReq"=>store.RenameTalentPage(account,character,key,I(f,"Id"),I(f,"PageIdx"),f.GetValueOrDefault("Name") as string??""),
                "ApiHeroLockReq"=>store.LockHero(account,character,key,I(f,"Id"),f.GetValueOrDefault("Lock") is true),
                "ApiHeroUpSkillLockReq"=>store.LockSkill(account,character,key,I(f,"Id"),I(f,"Idx")),
                "ApiHeroResetSkillReq"=>store.ResetSkills(account,character,key,I(f,"Id"),f.GetValueOrDefault("Buy") is true),
                "ApiHeroPieceExchangeReq"=>store.ExchangePieces(account,character,key,I(f,"PieceId"),Convert.ToInt64(f["Cnt"]),I(f,"TargetId")),
                "ApiHeroUpgradeTalentOneStepReq"=>store.UpgradeTalentOneStep(account,character,key,I(f,"Id"),I(f,"TalentId"),Optional(f,"PageIdx")),
                "ApiHeroApplyTalentPlanReq"=>store.ApplyTalentPlan(account,character,key,I(f,"HeroId"),I(f,"PlanId"),I(f,"PageIdx")),
                "ApiLegendTavernShopBuyReq"=>store.LegendShopBuy(account,character,key,Convert.ToInt64(f["ExchangeId"]),Convert.ToInt64(f["ExchangeCnt"])),
                "ApiScriptKVKTavernCycleTaskLootReq"=>store.LegendChest(account,character,key,I(f,"TaskId"),f.GetValueOrDefault("TaskCnt") is { } cnt?Convert.ToInt64(cnt):0,Loots(f.GetValueOrDefault("Selects"))),
                _=>throw new InvalidDataException("Unknown commander command")
            };
            return(null,result);
        }
        catch(LocalCommanderDeniedException denied){return(Ack(request.ApiId,denied.Code),null);}
        catch(Exception e) when(e is ArgumentException or KeyNotFoundException or FormatException or InvalidCastException or OverflowException or JsonException)
        {return(Ack(request.ApiId,4),null);}
    }
    public byte[] Success(VersionedProtocolAdapter.GatewayFrame request,LocalCommanderResult result)
    {
        using var output=new MemoryStream();
        // Every command first updates the hero. Compose included: the client's ApiHeroComposeAck callback
        // (HeroHandler 133/0) only logs and raises EVENT_HERO_COMPOSE_ACK; the new commander enters HeroMap
        // solely through ApiHeroUpdateNtf (HandleHeroUpdateNtf/BuildHeroInfo "add"). Without it the composed
        // commander vanished from the list (client test cmd2-001).
        foreach(var hero in result.Heroes)output.Write(protocol.Frame("ApiHeroUpdateNtf",hero));
        if(result.Pools is { } pools)
        {
            var info=new Dictionary<string,object?>{["Pools"]=pools.ToArray()};
            if(result.LegendInfo is { } lt)info["LtInfo"]=lt;
            output.Write(protocol.Frame("ApiTavernInfoNtf",info));
        }
        var ack=result.Ack;
        output.Write(request.ApiName switch
        {
            "ApiTavernDrawReq"=>protocol.Frame("ApiTavernDrawAck",new Dictionary<string,object?>{["Items"]=Items(ack["Items"]),["OriItems"]=Items(ack["OriItems"]),["ExgItems"]=Items(ack["ExgItems"])}),
            "ApiHeroApplyTalentPlanReq"=>protocol.Frame("ApiHeroApplyTalentPlanAck",new Dictionary<string,object?>{["HeroId"]=ack["HeroId"]!.GetValue<int>(),
                ["PlanId"]=ack["PlanId"]!.GetValue<int>(),["PageIdx"]=ack["PageIdx"]!.GetValue<int>(),["TalentPage"]=Page(ack["TalentPage"]!.AsObject())}),
            "ApiHeroComposeReq"=>protocol.Frame("ApiHeroComposeAck",result.Heroes.Single()),
            "ApiHeroUpgradeStarReq"=>protocol.Frame("ApiHeroUpgradeStarAck",result.Heroes.Single()),
            "ApiHeroUpgradeSkillReq"=>protocol.Frame("ApiHeroUpgradeSkillAck",new Dictionary<string,object?>
                {["Id"]=ack["Id"]!.GetValue<int>(),["SkillId"]=ack["SkillId"]!.GetValue<int>(),["Level"]=ack["Level"]!.GetValue<int>()}),
            _=>Ack(request.ApiId,1)
        });
        return output.ToArray();
    }
    private static Dictionary<string,object?> Page(JsonObject page)=>new()
    {
        ["PageIdx"]=page["PageIdx"]!.GetValue<int>(),["PageName"]=page["PageName"]?.GetValue<string>()??"",
        ["Talents"]=page["Talents"]!.AsArray().Select(t=>(object)new Dictionary<string,object?>{["Id"]=t!["Id"]!.GetValue<int>(),["Level"]=t["Level"]!.GetValue<int>()}).ToArray()
    };
    // Repeated .Loot of a decoded request: Type, SubType, Value.
    private static IReadOnlyList<(int Type,int SubType,long Value)> Loots(object? list)=>list is IEnumerable<object?> items
        ?items.Select(i=>i is IReadOnlyDictionary<string,object?> d?(Convert.ToInt32(d["Type"]),Convert.ToInt32(d["SubType"]),Convert.ToInt64(d["Value"])):throw new ArgumentException("Loot expected")).ToArray()
        :[];
    private static object[] Items(JsonNode? list)=>list!.AsArray().Select(i=>(object)new Dictionary<string,object?>{["Id"]=i!["Id"]!.GetValue<int>(),["Cnt"]=i["Cnt"]!.GetValue<long>()}).ToArray();
    // Malformed client input is a BadParam reply, never a session fault.
    // The client's quick level (UIObjectHeroUpgrade) sends the batch form: HeroId + Items[{ItemId,ItemCnt}] with the
    // scalar ItemId/ItemCnt left at their protobuf default (absent after decoding); a single item uses the scalars.
    private static NativeHeroXpRequest Xp(IReadOnlyDictionary<string,object?> f)
    {
        var batch=f.GetValueOrDefault("Items") is IEnumerable<object?> rows
            ?rows.Select(r=>r is IReadOnlyDictionary<string,object?> d?new NativeHeroXpCost(Convert.ToInt32(d["ItemId"]),Convert.ToInt32(d["ItemCnt"])):throw new ArgumentException("Items row expected")).ToArray()
            :[];
        return new NativeHeroXpRequest(I(f,"HeroId"),Optional(f,"ItemId")??0,Optional(f,"ItemCnt")??0,batch.Length>0?batch:null);
    }
    private static int I(IReadOnlyDictionary<string,object?> f,string key)=>f.TryGetValue(key,out var v) && v is not null?Convert.ToInt32(v):throw new KeyNotFoundException(key);
    private static int? Optional(IReadOnlyDictionary<string,object?> f,string key)=>f.TryGetValue(key,out var v) && v is not null?Convert.ToInt32(v):null;
}
