using System.Text.Json;

// Own rule local-emoji-v1 (docs/local-rules/emoji.md). Map emotes of the original 1.1.12.20 client.
//
// Client (disassembled ls.dat): EmojiHandler.FetchEmojiDetail sends ApiEmojiDetailReq at login; the Ack
// builds AllEmojiDetail from List (only rows whose emoji_Emoji config exists with Enable==1) and
// ListSlotDetail[type] from Groups[].Slots. UIObjectEmojiPopup.HandleSlots (proto 15, lines 239-307)
// iterates the six slots 1..6 of GetEmojiSlotListByType(m_showType): 0 hides a slot, any other value is
// looked up with GetEmojiCfgById and indexed (line 262 cfg.SubType). An empty Slots list therefore gives
// slot=nil -> cfg=nil -> "UIObjectEmojiPopup.lua:262: attempt to index local 'emojiCfg'" (force exit).
// Every group must carry exactly six entries, each 0 or an id of emoji_Emoji with that type.
public sealed record LocalEmoji(int Id,int Type,string Resource,int LastTime);
// TestShowSeconds (core-100, test aid only, emoji.testShowSeconds): display time of every emote in ApiEmojiElem.LastTick instead of
// emoji_Emoji.LastTime, so a second client's slow screenshots can catch the emote. Absent = original value.
public sealed record LocalEmojiSettings(string Revision,int[] GraphSlots,int[] TextSlots,int? TestShowSeconds=null);

public static class LocalEmojiCatalog
{
    public const int Graph=1,Text=2;                         // .EmojiType
    public const int Unlocked=1,Equipping=2;                 // .EmojiStatus (Locking 0)
    public const int SlotCount=6;                            // HandleSlots for i=1,6; editor refuses equip at 6
    public const int MaxSlotReached=501,Invalid=503,StatusError=504; // .ErrorCode GsEmoji*

    // emoji_Emoji rows of exceldata.bin 1.1.12.20 with Enable 1, NeedUnlock 0 and Type Graph/Text
    // (columns Id, Type, Resource, LastTime). These are the emotes every player owns without unlocking.
    // The 242 Graph rows with NeedUnlock 1 (event/shop emotes) and Type 3/4 are not owned locally.
    public static readonly IReadOnlyList<LocalEmoji> Free=
    [
        new(1,1,"Emoji_womanInstructor_like",3),new(2,1,"Emoji_womanInstructor_happy",3),new(3,1,"Emoji_womanInstructor_angry",3),
        new(4,1,"Emoji_womanInstructor_cool",3),new(5,1,"Emoji_womanInstructor_cry",3),new(6,1,"Emoji_womanInstructor_shock",3),
        new(7,2,"LC_MAP_EXPRESSION_CHAT_1",3),new(8,2,"LC_MAP_EXPRESSION_CHAT_2",3),new(9,2,"LC_MAP_EXPRESSION_CHAT_3",3),
        new(10,2,"LC_MAP_EXPRESSION_CHAT_35",3),new(11,2,"LC_MAP_EXPRESSION_CHAT_41",3),new(12,2,"LC_MAP_EXPRESSION_CHAT_4",3),
        new(13,2,"LC_MAP_EXPRESSION_CHAT_17",3),new(14,2,"LC_MAP_EXPRESSION_CHAT_19",3),new(15,2,"LC_MAP_EXPRESSION_CHAT_5",3),
        new(16,2,"LC_MAP_EXPRESSION_CHAT_6",3),new(17,2,"LC_MAP_EXPRESSION_CHAT_7",3),new(18,2,"LC_MAP_EXPRESSION_CHAT_15",3),
        new(19,2,"LC_MAP_EXPRESSION_CHAT_38",3),new(20,2,"LC_MAP_EXPRESSION_CHAT_20",3),new(21,2,"LC_MAP_EXPRESSION_CHAT_21",3),
        new(22,2,"LC_MAP_EXPRESSION_CHAT_22",3),new(23,2,"LC_MAP_EXPRESSION_CHAT_8",3),new(24,2,"LC_MAP_EXPRESSION_CHAT_9",3),
        new(25,2,"LC_MAP_EXPRESSION_CHAT_10",3),new(26,2,"LC_MAP_EXPRESSION_CHAT_18",3),new(27,2,"LC_MAP_EXPRESSION_CHAT_23",3),
        new(28,2,"LC_MAP_EXPRESSION_CHAT_44",3),new(29,2,"LC_MAP_EXPRESSION_CHAT_45",3),new(30,2,"LC_MAP_EXPRESSION_CHAT_46",3),
        new(31,2,"LC_MAP_EXPRESSION_CHAT_47",3),new(32,2,"LC_MAP_EXPRESSION_CHAT_24",3),new(33,2,"LC_MAP_EXPRESSION_CHAT_25",3),
        new(34,2,"LC_MAP_EXPRESSION_CHAT_27",3),new(35,2,"LC_MAP_EXPRESSION_CHAT_31",3),new(36,2,"LC_MAP_EXPRESSION_CHAT_32",3),
        new(37,2,"LC_MAP_EXPRESSION_CHAT_33",3),new(38,2,"LC_MAP_EXPRESSION_CHAT_37",3),new(39,2,"LC_MAP_EXPRESSION_CHAT_34",3),
        new(40,2,"LC_MAP_EXPRESSION_CHAT_36",3),new(41,2,"LC_MAP_EXPRESSION_CHAT_39",3),new(42,2,"LC_MAP_EXPRESSION_CHAT_40",3),
        new(43,2,"LC_MAP_EXPRESSION_CHAT_42",3),new(44,2,"LC_MAP_EXPRESSION_CHAT_11",3),new(45,2,"LC_MAP_EXPRESSION_CHAT_12",3),
        new(46,2,"LC_MAP_EXPRESSION_CHAT_16",3),new(47,2,"LC_MAP_EXPRESSION_CHAT_26",3),new(48,2,"LC_MAP_EXPRESSION_CHAT_29",3),
        new(50,2,"LC_MAP_EXPRESSION_CHAT_13",3),new(51,2,"LC_MAP_EXPRESSION_CHAT_14",3),new(52,2,"LC_MAP_EXPRESSION_CHAT_28",3),
        new(53,2,"LC_MAP_EXPRESSION_CHAT_30",3),
    ];
    private static readonly Dictionary<int,LocalEmoji> ById=Free.ToDictionary(e=>e.Id);
    public static LocalEmoji? Find(int id)=>ById.GetValueOrDefault(id);

    // Six entries, 0 = empty. Shorter input is padded, unknown/foreign-type/duplicate ids become 0.
    public static int[] Normalize(int type,IEnumerable<int>? slots)
    {
        var result=new int[SlotCount];var seen=new HashSet<int>();var i=0;
        foreach(var id in slots??[])
        {
            if(i==SlotCount)break;
            result[i++]=id!=0 && Find(id) is { } e && e.Type==type && seen.Add(id)?id:0;
        }
        return result;
    }

    // Equip into SlotIndex 1..6 (replacing that slot) or, with 0, the first empty slot.
    // Returns the error code (0 = ok) and the emoji that left its slot (0 = none).
    public static (int Code,int[] Slots,int Replaced) Equip(int[] slots,int emojiId,int slotIndex)
    {
        if(Find(emojiId) is not { } e)return(Invalid,slots,0);
        if(slots.Contains(emojiId))return(StatusError,slots,0);
        if(slotIndex is <0 or >SlotCount)return(Invalid,slots,0);
        var at=slotIndex>0?slotIndex-1:Array.IndexOf(slots,0);
        if(at<0)return(MaxSlotReached,slots,0);
        var next=(int[])slots.Clone();var replaced=next[at];next[at]=emojiId;
        return(0,next,replaced);
    }

    // Unequip empties the slot in place (the other slots keep their positions).
    public static (int Code,int[] Slots) UnEquip(int[] slots,int emojiId)
    {
        if(Find(emojiId) is null)return(Invalid,slots);
        var at=Array.IndexOf(slots,emojiId);
        if(at<0)return(StatusError,slots);
        var next=(int[])slots.Clone();next[at]=0;
        return(0,next);
    }

    public static Dictionary<string,object?> Elem(LocalEmoji e,bool equipped)=>new()
    {
        ["EmojiId"]=e.Id,["ResId"]=e.Resource,["Type"]=e.Type,["Status"]=equipped?Equipping:Unlocked,
        // EmojiHandler.GetEmojiDetailByEmojiId (proto 11) derives the same value from emoji_Emoji: LastTime*1000.
        ["LastTick"]=(LocalClientRules.Emoji?.TestShowSeconds??e.LastTime)*1000L
    };
    public static Dictionary<string,object?> Group(int type,int[] slots)=>new(){["type"]=type,["Slots"]=slots};

    public static LocalEmojiSettings? Parse(JsonElement root)
    {
        if(!root.TryGetProperty("emoji",out var s) || !s.GetProperty("enabled").GetBoolean())return null;
        var revision=s.GetProperty("revision").GetString()??"";
        if(!revision.StartsWith("local-emoji-",StringComparison.Ordinal))throw new InvalidDataException("emoji.revision must start with local-emoji-");
        int[] Slots(string name,int type)
        {
            var raw=s.GetProperty("defaultSlots").GetProperty(name).EnumerateArray().Select(v=>v.GetInt32()).ToArray();
            if(raw.Length>SlotCount)throw new InvalidDataException($"emoji.defaultSlots.{name}: at most {SlotCount} entries");
            var normalized=Normalize(type,raw);
            if(!raw.Select((id,i)=>id==normalized[i]).All(x=>x))throw new InvalidDataException($"emoji.defaultSlots.{name}: only distinct free emoji ids of this type or 0");
            return normalized;
        }
        int? show=s.TryGetProperty("testShowSeconds",out var t)?t.GetInt32():null;
        if(show is <1 or >120)throw new InvalidDataException("emoji.testShowSeconds must be 1..120");
        return new(revision,Slots("graph",Graph),Slots("text",Text),show);
    }
}
