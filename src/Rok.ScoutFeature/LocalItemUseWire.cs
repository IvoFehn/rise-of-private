using System.Globalization;

// Wire of local-item-use-v1 (docs/local-rules/items.md). Order as the client expects it (NetMessageMgr DispatchAck,
// ItemHandler): committed item updates (ApiItemUpdateNtf 103, drained by the caller) -> state pushes (ApiResourceNtf,
// ApiOpenItemBoxNtf 109, ApiPVEInfoNtf 8031, ApiRenameNtf 902) -> ApiCommAck{Api,Code}. Every request is answered.
public sealed class LocalItemUseWire(VersionedProtocolAdapter protocol,LocalItemUseStore store)
{
    public const int UseItem=100,SelectBoxContent=97,SelectBoxOpen=99,Rename=901,ItemSell=3513,OpenFogMap=1059;
    public static readonly string[] V2Requests=["ApiItemSellReq","ApiOpenFogMapReq"]; // local-item-use-v2
    public LocalItemUseStore Store=>store;
    public byte[] Ack(int api,int code)=>protocol.Frame("ApiCommAck",new Dictionary<string,object?>{["Api"]=api,["Code"]=code});
    private static int? Int(object? value)=>value switch{int i=>i,long l when l is >=int.MinValue and <=int.MaxValue=>(int)l,_=>null};
    private static long? Long(object? value)=>value switch{int i=>i,long l=>l,_=>null};
    private static int? ItemText(object? value)=>value is string s && int.TryParse(s,NumberStyles.None,CultureInfo.InvariantCulture,out var id) &&
        s==id.ToString(CultureInfo.InvariantCulture)?id:null;

    // ApiUseItemReq {Id,Cnt} with a chest or an action point item; 97/99 while choice chests are admitted.
    public bool Handles(VersionedProtocolAdapter.GatewayFrame frame)
    {
        if(frame.Fields is not { } f)return frame.ApiId is SelectBoxContent or SelectBoxOpen && store.Settings.ChoiceChests;
        return frame.ApiId switch
        {
            UseItem=>Int(f.GetValueOrDefault("Id")) is { } id && (store.IsChest(id) || store.IsActionPointItem(id) ||
                LocalItemBuffStore.Current?.IsBuffItem(id)==true || LocalCitySkinStore.Current?.IsSkinItem(id)==true ||
                store.IsGroupChest(id) || store.IsTrainingCapacityItem(id) || store.IsSummon(id)), // local-item-use-v2
            SelectBoxContent or SelectBoxOpen=>store.Settings.ChoiceChests,
            ItemSell=>store.Settings.Sell,
            OpenFogMap=>store.FogItem>0 && LocalScoutService.Current is not null,
            _=>false
        };
    }

    public sealed record ItemAction(byte[]? Denial,LocalItemUseResult? Result,byte[] After);

    public ItemAction Execute(VersionedProtocolAdapter.GatewayFrame frame,long account,long character)
    {
        if(!frame.PayloadFullyKnown || frame.PayloadHasDuplicateScalars || frame.Fields is not { } f)return new(Ack(frame.ApiId,LocalItemUseStore.BadParam),null,[]);
        switch(frame.ApiId)
        {
            case SelectBoxContent:
            {
                // Only Id (+ the optional ShowOnly preview flag) are read; the list changes no state.
                if(ItemText(f.GetValueOrDefault("Id")) is not { } id || store.ChoiceContent(id) is not { } choices)
                    return new(Ack(SelectBoxContent,LocalItemUseStore.Forbidden),null,[]);
                return new(null,null,protocol.Frame("ApiSelectBoxContentAck",new Dictionary<string,object?>
                {
                    ["Id"]=id.ToString(CultureInfo.InvariantCulture),
                    ["Loots"]=new Dictionary<string,object?>{["Loots"]=choices.Select(Loot).ToArray()}
                }));
            }
            case SelectBoxOpen:
            {
                if(ItemText(f.GetValueOrDefault("Id")) is not { } id || Long(f.GetValueOrDefault("Amount")) is not { } amount ||
                   Int(f.GetValueOrDefault("Type")) is not { } type || Int(f.GetValueOrDefault("SubType")) is not { } subType ||
                   f.GetValueOrDefault("Choices") is System.Collections.IEnumerable list && list.Cast<object?>().Any())
                    return new(Ack(SelectBoxOpen,LocalItemUseStore.BadParam),null,[]);
                var opened=store.OpenChoice(account,character,id,amount,type,subType);
                return opened.Success?new(null,opened,Pushes(opened,id).Concat(Ack(SelectBoxOpen,LocalItemUseStore.Ok)).ToArray())
                    :new(Ack(SelectBoxOpen,opened.Code),opened,[]);
            }
            case ItemSell:
            {
                // ItemHandler 83: CommAck only; on OK the client builds the reward popup itself (Value x Cnt), so no 109.
                if(Int(f.GetValueOrDefault("ItemId")) is not { } id || Long(f.GetValueOrDefault("Cnt")) is not { } count)
                    return new(Ack(ItemSell,LocalItemUseStore.BadParam),null,[]);
                var sold=store.Sell(account,character,id,count);
                return sold.Success?new(null,sold,Resources(sold.Resources).Concat(Ack(ItemSell,LocalItemUseStore.Ok)).ToArray()):new(Ack(ItemSell,sold.Code),sold,[]);
            }
            case OpenFogMap:
            {
                // FogMgr 79/80: Info[{X,Y}] = world corner of each block; the item id is not sent (own: the fog item).
                var blocks=f.GetValueOrDefault("Info") is System.Collections.IEnumerable e
                    ?e.Cast<object?>().OfType<IReadOnlyDictionary<string,object?>>().Select(d=>(X:Convert.ToDouble(d.GetValueOrDefault("X")??0d,CultureInfo.InvariantCulture),
                        Y:Convert.ToDouble(d.GetValueOrDefault("Y")??0d,CultureInfo.InvariantCulture))).ToArray():[];
                if(LocalScoutService.Current is not { } scouts)return new(Ack(OpenFogMap,LocalItemUseStore.Forbidden),null,[]);
                var used=store.UseFog(account,character,blocks,scouts,out var opened);
                if(!used.Success)return new(Ack(OpenFogMap,used.Code),used,[]);
                var fog=opened.Length==0?[]:protocol.Frame("ApiUpdateFogInfoNtf",new Dictionary<string,object?>
                    {["Unlocked"]=opened.Select(c=>(object)new Dictionary<string,object?>{["X"]=c.X,["Y"]=c.Y}).ToArray(),["Locked"]=Array.Empty<object>()});
                return new(null,used,fog.Concat(Ack(OpenFogMap,LocalItemUseStore.Ok)).ToArray());
            }
            case UseItem:
            {
                if(Int(f.GetValueOrDefault("Id")) is not { } id || Long(f.GetValueOrDefault("Cnt")) is not { } count)
                    return new(Ack(UseItem,LocalItemUseStore.BadParam),null,[]);
                if(store.IsGroupChest(id))
                {
                    var opened=store.OpenGroupChest(account,character,id,count);
                    return opened.Success?new(null,opened,Pushes(opened,id).Concat(Ack(UseItem,LocalItemUseStore.Ok)).ToArray()):new(Ack(UseItem,opened.Code),opened,[]);
                }
                if(store.IsTrainingCapacityItem(id))
                {
                    var used=store.UseTrainingCapacity(account,character,id,count);
                    if(!used.Success)return new(Ack(UseItem,used.Code),used,[]);
                    var (add,times)=LocalTrainingCapacity.Read(character);
                    return new(null,used,protocol.Frame("ApiTrainingAddtionNtf",new Dictionary<string,object?>{["TrainingAdd"]=add,["TrainingTimes"]=times})
                        .Concat(Ack(UseItem,LocalItemUseStore.Ok)).ToArray());
                }
                if(store.IsSummon(id))
                {
                    if(LocalMarchService.Current is not { } summonMarches)return new(Ack(UseItem,LocalItemUseStore.Forbidden),null,[]);
                    var used=store.UseSummon(account,character,id,count,summonMarches,out var fort);
                    if(!used.Success)return new(Ack(UseItem,used.Code),used,[]);
                    var pos=summonMarches.ObjectPosition(fort);
                    var ntf=protocol.Frame("ApiSummonEliteBarNtf",new Dictionary<string,object?>{["CharId"]=fort,
                        ["Pos"]=new Dictionary<string,object?>{["X"]=(float)(pos?.X??0),["Y"]=(float)(pos?.Y??0)}});
                    return new(null,used with{Reason="summon-fort-"+fort.ToString(CultureInfo.InvariantCulture)},Ack(UseItem,LocalItemUseStore.Ok).Concat(ntf).ToArray());
                }
                if(store.IsActionPointItem(id))
                {
                    // Action points live in local-combat-v1 (ApiPVEInfoNtf); without it the item is refused, not ignored.
                    var marches=LocalMarchService.Current;
                    if(marches?.Combat is null)return new(Ack(UseItem,LocalItemUseStore.Forbidden),null,[]);
                    var used=store.UseActionPoints(account,character,id,count,marches);
                    if(!used.Success)return new(Ack(UseItem,used.Code),used,[]);
                    return new(null,used,protocol.Frame("ApiPVEInfoNtf",marches.PveInfoFields(marches.PveInfo(character))).Concat(Ack(UseItem,LocalItemUseStore.Ok)).ToArray());
                }
                if(LocalItemBuffStore.Current is { } buffs && buffs.IsBuffItem(id))
                {
                    // local-item-buffs-v1: item update (caller) -> ApiBuffNtf "item" (the city-buff page needs the HUD slot
                    // before the CommAck) -> CommAck.
                    var used=store.UseBuff(account,character,id,count,buffs);
                    if(!used.Success)return new(Ack(UseItem,used.Code),used,[]);
                    return new(null,used,ItemBuffFrame(character).Concat(Ack(UseItem,LocalItemUseStore.Ok)).ToArray());
                }
                if(LocalCitySkinStore.Current is { } skins && skins.IsSkinItem(id))
                {
                    // local-city-skins-v2: item update (caller) -> ApiSkinsInfoNtf of the item's category -> ApiBuffNtf "skin"
                    // (castle only) -> CommAck.
                    var used=store.UseSkin(account,character,id,count,skins);
                    if(!used.Success)return new(Ack(UseItem,used.Code),used,[]);
                    return new(null,used,SkinFrames(character,skins.ItemCategory(id)).Concat(Ack(UseItem,LocalItemUseStore.Ok)).ToArray());
                }
                var chest=store.OpenChest(account,character,id,count);
                return chest.Success?new(null,chest,Pushes(chest,id).Concat(Ack(UseItem,LocalItemUseStore.Ok)).ToArray())
                    :new(Ack(UseItem,chest.Code),chest,[]);
            }
        }
        return new(Ack(frame.ApiId,LocalItemUseStore.Forbidden),null,[]);
    }

    // local-item-buffs-v1: whole "item" group of running buff items (also at login, only when not empty).
    public byte[] ItemBuffFrame(long character)
    {
        if(LocalItemBuffStore.Current is not { } buffs)return [];
        IReadOnlyList<LocalActiveItemBuff> active;
        using(var db=store.OpenRewards())active=buffs.Active(db,null,character,buffs.NowMs);
        return protocol.Frame("ApiBuffNtf",new Dictionary<string,object?>{["Key"]=LocalItemBuffStore.Source,["Buff"]=LocalItemBuffStore.Nodes(active)});
    }
    public byte[] ItemBuffLogin(long character)
    {
        if(LocalItemBuffStore.Current is not { } buffs)return [];
        using var db=store.OpenRewards();
        return buffs.Active(db,null,character,buffs.NowMs).Count==0?[]:ItemBuffFrame(character);
    }
    // local-city-skins-v2: owned skins of one category (whole category) and, for castle skins, the buffs of the equipped skin
    // (the other categories carry no buffs).
    public byte[] SkinFrames(long character,string category=LocalSkinCategories.Castle)
    {
        if(LocalCitySkinStore.Current is not { } skins)return [];
        var info=protocol.Frame("ApiSkinsInfoNtf",new Dictionary<string,object?>{["Skins"]=skins.SkinInfos(character,category),["Category"]=category});
        return category==LocalSkinCategories.Castle?info.Concat(SkinBuffFrame(character)).ToArray():info;
    }
    public byte[] SkinBuffFrame(long character)=>LocalCitySkinStore.Current is { } skins
        ?protocol.Frame("ApiBuffNtf",new Dictionary<string,object?>{["Key"]=LocalCitySkinStore.Source,["Buff"]=skins.BuffNodes(character)}):[];
    // ApiSkinsListReq 8700 / ApiSkinApplyReq 8704 / ApiSkinOffReq 8705 (supported categories: LocalSkinCategories.All;
    // avatar frames, avatars, chat themes, hero skins ... stay empty / 8).
    public const int SkinsList=8700,SkinApply=8704,SkinOff=8705;
    public static bool HandlesSkins(VersionedProtocolAdapter.GatewayFrame frame)=>LocalCitySkinStore.Current is not null && frame.ApiName is "ApiSkinsListReq" or "ApiSkinApplyReq" or "ApiSkinOffReq";
    public byte[] Skins(VersionedProtocolAdapter.GatewayFrame frame,long character)
    {
        var skins=LocalCitySkinStore.Current??throw new InvalidOperationException("local-city-skins-v1 is disabled");
        var f=frame.Fields??new Dictionary<string,object?>();
        switch(frame.ApiName)
        {
            case "ApiSkinsListReq":
                skins.ExpireEquipped(character);
                // local-avatars-v1: owned avatars/frames are part of Skins; favourite built-in avatars in SystemAvatarFavs.
                return protocol.Frame("ApiSkinsListAck",new Dictionary<string,object?>
                    {["List"]=Array.Empty<object>(),["Skins"]=skins.SkinInfos(character,null),["SystemAvatarFavs"]=LocalAvatarStore.Current?.Favorites(character)??Array.Empty<object>()});
            case "ApiSkinApplyReq":
            {
                if(!frame.PayloadFullyKnown || Int(f.GetValueOrDefault("SkinId")) is not { } skin)return Ack(frame.ApiId,LocalItemUseStore.BadParam);
                var code=skins.Apply(character,skin);
                return code==LocalCitySkinStore.Ok?SkinFrames(character,skins.Rules.CategoryOf(skin)).Concat(Ack(frame.ApiId,code)).ToArray():Ack(frame.ApiId,code);
            }
            default:
            {
                if(!frame.PayloadFullyKnown)return Ack(frame.ApiId,LocalItemUseStore.BadParam);
                var category=f.GetValueOrDefault("Category") as string;
                var code=skins.Off(character,category);
                return code==LocalCitySkinStore.Ok?SkinFrames(character,category!).Concat(Ack(frame.ApiId,code)).ToArray():Ack(frame.ApiId,code);
            }
        }
    }

    private static Dictionary<string,object?> Loot(LocalLoot l)=>new(){["Type"]=l.Type,["SubType"]=l.SubType,["Value"]=l.Value};
    public byte[] Resources(LocalRewardResource[] resources)=>resources.Length==0?[]:protocol.Frame("ApiResourceNtf",new Dictionary<string,object?>
        {["Res"]=resources.OrderBy(r=>r.Type).Select(r=>(object)new Dictionary<string,object?>{["Type"]=r.Type,["Value"]=r.After}).ToArray()});
    // Absolute balances, then the reward popup (HandleOpenItemBoxNtf: SrcItem must be an items_items ID).
    private byte[] Pushes(LocalItemUseResult result,int source)=>Resources(result.Resources)
        // local-warbooks-v1: new war books (HeroFormationHandler.WarBooksUpdate adds them, EVENT_NEW_ITEMS_ADDED) before the popup.
        .Concat(result.WarBooks.Count==0?[]:protocol.Frame("ApiWarBooksUpdateNtf",new Dictionary<string,object?>{["WarBooks"]=LocalWarBookWire.Books(result.WarBooks),["ReRandWBs"]=Array.Empty<object>()}))
        .Concat(protocol.Frame("ApiOpenItemBoxNtf",new Dictionary<string,object?>{["SrcItem"]=source,["Loots"]=result.Loot.Select(Loot).ToArray()})).ToArray();

    // ApiRenameReq with cost: gem balance (if paid), ApiRenameNtf (also broadcast by the caller), CommAck.
    public bool HandlesRename(VersionedProtocolAdapter.GatewayFrame frame)=>store.Settings.RenameCost && frame.ApiName=="ApiRenameReq";
    public (byte[] Reply,byte[]? Broadcast,LocalItemUseResult Result) RenameWithCost(VersionedProtocolAdapter.GatewayFrame frame,long account,long character,long playerId,
        LocalAccountStore accounts)
    {
        if(frame.Fields?.GetValueOrDefault("ByGM") is true)return(Ack(Rename,5),null,new(false,5,"gm-rename",[],[],0));
        var name=frame.Fields?.GetValueOrDefault("Name") as string;
        var result=store.Rename(account,character,name,accounts);
        if(!result.Success)return(Ack(Rename,result.Code),null,result);
        var ntf=protocol.Frame("ApiRenameNtf",new Dictionary<string,object?>{["PlayerId"]=playerId,["Name"]=name});
        return(Resources(result.Resources).Concat(ntf).Concat(Ack(Rename,LocalItemUseStore.Ok)).ToArray(),result.Reason=="unchanged"?null:ntf,result);
    }
}
