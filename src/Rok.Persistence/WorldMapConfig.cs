using System.Text.Json;

namespace Rok.Persistence;

// worldMap section of config/local-game-rules.json (own rules local-world-v1).
// Absent section or enabled=false keeps the previous single-player world flow.
public sealed record WorldMapConfig(bool Enabled,string Revision,WorldPlacementRules Placement,double[] ViewHalfExtentByLevel,
    bool RemoveOldOnEnter,int CastleRefreshSeconds,long NewbieShieldSeconds,bool RelocationEnabled,bool ConsumeItems,
    int PointItemId,int RandomItemId,int RandomAttempts,int TestItemGrant,int NpcLevelMax,int RssLevelMax,bool LegacyPrototypeObjects)
{
    // Own rule local-world-relocation-v2: beginner's teleport (items_items 111 ITM_TELEPORT_4, Target 4) is used
    // for point teleports before the targeted teleport (44) while owned. 0 = not used (previous behaviour).
    public int NewbieItemId {get;init;}
    public static WorldMapConfig? Load(string? path,double? centerX=null,double? centerY=null)
    {
        if(string.IsNullOrWhiteSpace(path))return null;
        using var doc=JsonDocument.Parse(File.ReadAllBytes(path));
        if(!doc.RootElement.TryGetProperty("worldMap",out var w))return null;
        return Parse(w,centerX,centerY);
    }
    public static WorldMapConfig? Parse(JsonElement w,double? centerX=null,double? centerY=null)
    {
        if(!w.GetProperty("enabled").GetBoolean())return null;
        var revision=w.GetProperty("revision").GetString()??"";
        if(!revision.StartsWith("local-world-",StringComparison.Ordinal))throw new InvalidDataException("World map rule revision must start with local-world-");
        JsonElement Section(string name)=>w.TryGetProperty(name,out var s)?s:default;
        T Get<T>(JsonElement s,string name,T fallback,Func<JsonElement,T> read)=>s.ValueKind==JsonValueKind.Object && s.TryGetProperty(name,out var v)?read(v):fallback;
        var view=Section("view");var castle=Section("castle");var relocation=Section("relocation");var enter=Section("enterWorldMap");
        var levels=Get(view,"halfExtentByLevel",new[]{600d,900d,1800d,3600d},v=>v.EnumerateArray().Select(e=>e.GetDouble()).ToArray());
        if(levels.Length is <1 or >16 || levels.Any(l=>!double.IsFinite(l) || l<=0 || l>WorldGrid.Extent))throw new InvalidDataException("Invalid world view extents");
        var config=new WorldMapConfig(true,revision,WorldPlacementRules.FromJson(Section("placement"),centerX,centerY),levels,
            Get(view,"removeOldOnEnter",false,v=>v.GetBoolean()),
            Get(castle,"refreshSeconds",15,v=>v.GetInt32()),Get(castle,"newbieShieldSeconds",0L,v=>v.GetInt64()),
            Get(relocation,"enabled",true,v=>v.GetBoolean()),Get(relocation,"consumeItems",true,v=>v.GetBoolean()),
            Get(relocation,"pointItemId",44,v=>v.GetInt32()),Get(relocation,"randomItemId",45,v=>v.GetInt32()),
            Get(relocation,"randomAttempts",256,v=>v.GetInt32()),Get(relocation,"testItemGrant",0,v=>v.GetInt32()),
            Get(enter,"npcLevelMax",1,v=>v.GetInt32()),Get(enter,"rssLevelMax",1,v=>v.GetInt32()),
            w.TryGetProperty("legacyPrototypeObjects",out var legacy) && legacy.GetBoolean())
            {NewbieItemId=Get(relocation,"newbieItemId",0,v=>v.GetInt32())};
        if(config.CastleRefreshSeconds is <1 or >3600 || config.NewbieShieldSeconds is <0 or >31_536_000 || config.RandomAttempts is <1 or >10_000 ||
           config.TestItemGrant is <0 or >100 || config.PointItemId<=0 || config.RandomItemId<=0 || config.PointItemId==config.RandomItemId ||
           config.NewbieItemId<0 || config.NewbieItemId>0 && (config.NewbieItemId==config.PointItemId || config.NewbieItemId==config.RandomItemId))
            throw new InvalidDataException("Invalid world map rules");
        return config;
    }
    // Own view rule: an axis-aligned square around the camera; the half size is
    // chosen by the client's view Level (1-based, clamped to the configured list).
    public WorldRect View(double x,double y,int level)=>WorldRect.Around(x,y,ViewHalfExtentByLevel[Math.Clamp(level,1,ViewHalfExtentByLevel.Length)-1]);
}
