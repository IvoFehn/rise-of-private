// Map emotes (docs/local-rules/emoji.md, LocalEmojiCatalog).
// Always: ApiEmojiDetailAck carries six slots per group (crash fix for UIObjectEmojiPopup.lua:262).
// Own rule local-emoji-v1 (config "emoji"): all free emotes, configured default slots, persisted
// equip/unequip (934/935) and the CommAck of 932 when no world map service broadcasts it.
public sealed partial class LocalGatewayDispatcher
{
    private byte[]? EmojiReply(VersionedProtocolAdapter.GatewayFrame request)
    {
        var rule=LocalClientRules.Emoji;
        var f=request.Fields??new Dictionary<string,object?>();
        switch(request.ApiName)
        {
            case "ApiEmojiDetailReq":
                return protocol.Frame("ApiEmojiDetailAck",rule is null?LegacyEmojiDetail():EmojiDetail(rule));
            // UIObjectEmojiEditorMainPage proto 17 / UIObjectPlayerSetPanel_Emoji_PC: SendRequest without expectedApi,
            // the callback only completes the request. State arrives as ApiEmojiElemNtf (HandleEmojiElemNtf, proto 13)
            // and ApiEmojiEquipNtf (HandleEmojiEquipNtf, proto 14: replaces ListSlotDetail[type], refreshes the popup).
            case "ApiEmojiEquipReq" when rule is not null && store is PostgresNativeGameStore actor:
            {
                var id=(int)Long(f,"EmojiId");var slot=(int)Long(f,"SlotIndex");
                if(LocalEmojiCatalog.Find(id) is not { } e)return CommonReply(request,LocalEmojiCatalog.Invalid);
                var result=actor.ChangeEmojiSlots(e.Type,Defaults(rule,e.Type),s=>{var r=LocalEmojiCatalog.Equip(s,id,slot);return(r.Code,r.Slots);});
                if(result.Code!=0)return CommonReply(request,result.Code);
                var replaced=result.Before.Zip(result.After).Where(p=>p.First!=p.Second && p.First!=0).Select(p=>p.First);
                return EmojiState(request,e.Type,result.After,[(id,true),..replaced.Select(r=>(r,false))]);
            }
            case "ApiEmojiUnEquipReq" when rule is not null && store is PostgresNativeGameStore actor:
            {
                var id=(int)Long(f,"EmojiId");
                if(LocalEmojiCatalog.Find(id) is not { } e)return CommonReply(request,LocalEmojiCatalog.Invalid);
                var result=actor.ChangeEmojiSlots(e.Type,Defaults(rule,e.Type),s=>LocalEmojiCatalog.UnEquip(s,id));
                if(result.Code!=0)return CommonReply(request,result.Code);
                return EmojiState(request,e.Type,result.After,[(id,false)]);
            }
            // Without the world map service (ScoutFeatureSocket answers 932 there and broadcasts ApiMapEmojiNtf):
            // UIObjectEmojiPopup proto 27 sends without expectedApi -> CommAck.
            case "ApiEmojiUseReq" when rule is not null:
                return CommonReply(request,EmojiUsable((int)Long(f,"EmojiId"))?SuccessCode:LocalEmojiCatalog.Invalid);
        }
        return null;
    }

    // Every free emote can be sent (equipped or from the "more" list of the popup, InitMoreEmojiData proto 3).
    public static bool EmojiUsable(int emojiId)=>LocalEmojiCatalog.Find(emojiId) is not null;

    private static int[] Defaults(LocalEmojiSettings rule,int type)=>type==LocalEmojiCatalog.Graph?rule.GraphSlots:rule.TextSlots;

    public int[] EmojiSlots(int type)=>LocalClientRules.Emoji is not { } rule?new int[LocalEmojiCatalog.SlotCount]:
        store is PostgresNativeGameStore actor?actor.EmojiSlots(type,Defaults(rule,type)):Defaults(rule,type);

    private Dictionary<string,object?> EmojiDetail(LocalEmojiSettings rule)
    {
        var graph=EmojiSlots(LocalEmojiCatalog.Graph);var text=EmojiSlots(LocalEmojiCatalog.Text);
        return new()
        {
            ["List"]=LocalEmojiCatalog.Free.Select(e=>(object)LocalEmojiCatalog.Elem(e,(e.Type==LocalEmojiCatalog.Graph?graph:text).Contains(e.Id))).ToArray(),
            ["Groups"]=new object[]{LocalEmojiCatalog.Group(LocalEmojiCatalog.Graph,graph),LocalEmojiCatalog.Group(LocalEmojiCatalog.Text,text)}
        };
    }

    // Rule off: the historical two rows, but six empty slots per group instead of an empty list.
    private static Dictionary<string,object?> LegacyEmojiDetail()=>new()
    {
        ["List"]=new object[]{LocalEmojiCatalog.Elem(LocalEmojiCatalog.Find(1)!,false),LocalEmojiCatalog.Elem(LocalEmojiCatalog.Find(7)!,false)},
        ["Groups"]=new object[]
        {
            LocalEmojiCatalog.Group(LocalEmojiCatalog.Graph,new int[LocalEmojiCatalog.SlotCount]),
            LocalEmojiCatalog.Group(LocalEmojiCatalog.Text,new int[LocalEmojiCatalog.SlotCount])
        }
    };

    // ElemNtf per changed emote, then the group, then CommAck (completes the pending request last).
    private byte[] EmojiState(VersionedProtocolAdapter.GatewayFrame request,int type,int[] slots,IEnumerable<(int Id,bool Equipped)> changed)
    {
        using var output=new MemoryStream();
        foreach(var (id,equipped) in changed)output.Write(protocol.Frame("ApiEmojiElemNtf",LocalEmojiCatalog.Elem(LocalEmojiCatalog.Find(id)!,equipped)));
        output.Write(protocol.Frame("ApiEmojiEquipNtf",LocalEmojiCatalog.Group(type,slots)));
        output.Write(CommonReply(request,SuccessCode));
        return output.ToArray();
    }
}
