using System.Globalization;
using System.Text.Json;
using Npgsql;
using Rok.Persistence;
using Rok.ProtocolInputs;

// Own rule local-city-skins-v2 (docs/local-rules/items.md, "Stadtgestaltung"). Section "citySkins" of ROK_LOCAL_GAME_RULES:
//   {"enabled":true,"revision":"local-city-skins-v2"}
// Requires "itemUse" (shared booking) and the shared world map for the castle field.
// v1: castle skins (skin_Castle). v2 adds the other tabs of the city decoration page and the chat bubble:
// nameplate (skin_Nameplate), generalcastleeffect (skin_Generalcastleeffect), teleporteffect (skin_TeleportFX),
// marcheffect (skin_Marcheffect), title (skin_Title), battlereport (skin_Battlereport), chatBubble (skin_chatBubble).
// Original terms: items_items OpType 28 Skin (use: unlock + equip), 35 AutoSkin (title items; used from the bag here:
// unlock + equip) and 101 AutoSkinNoApply (unlock only), Use 1, Target = SkinId of an enabled row of one of these tables;
// LastTime = seconds, -1 = permanent. skin_Castle BuffType1..4/BuffValue1..4 = buffs of the equipped castle skin (the
// other tables have no buff columns).
// Client (1.1.12.20): UIObjectCitySkinSystemNew (tabs castle, nameplate, generalcastleeffect, teleporteffect, marcheffect,
// title, battlereport) and UIObjectLGIMSkinSetUpPopUp (chatBubble) send ApiUseItemReq{Id,1} for a locked skin,
// ApiSkinApplyReq{SkinId} to equip and ApiSkinOffReq{Category} for the default look; the owned list comes once from
// ApiSkinsListReq (SkinsListAck.Skins, all categories, category from the client's own skin tables) and later as
// ApiSkinsInfoNtf{Category,Skins} (whole category replaced). SkinInfo times are seconds: StartTime Unix seconds,
// Duration seconds, -1 = permanent. Other players see MapCastle.CastleSkin/Nameplate/CastleTitle/CastleEfx/TeleportEfx/
// MarchEfx/BattleReport and MapSquare.MarchEfx/BattleReport; the chat bubble travels in the sender's chat extra
// (LGIMHelperMsg bubble_skin_id, passed through unchanged by local-lgim-v1).
public sealed record LocalCitySkinSettings(string Revision)
{
    public const string Prefix="local-city-skins-";
    public static LocalCitySkinSettings? Current {get;}=Load(Environment.GetEnvironmentVariable("ROK_LOCAL_GAME_RULES"));
    public static LocalCitySkinSettings? Load(string? path)
    {
        if(string.IsNullOrWhiteSpace(path))return null;
        using var doc=JsonDocument.Parse(File.ReadAllBytes(path));
        return Parse(doc.RootElement);
    }
    public static LocalCitySkinSettings? Parse(JsonElement root)
    {
        if(!root.TryGetProperty("citySkins",out var s) || !s.GetProperty("enabled").GetBoolean())return null;
        var revision=s.GetProperty("revision").GetString()??"";
        if(!revision.StartsWith(Prefix,StringComparison.Ordinal))throw new InvalidDataException("City skin revision must start with "+Prefix);
        return new(revision);
    }
}

// One supported skin category: client category string (SkinHandler.SkinCategory*), original table, MapCastle field
// (WorldMapHandler proto 103) and MapSquare field (proto 97) that carry the equipped skin to every viewer.
public sealed record LocalSkinCategory(string Name,string Table,string? CastleField,string? SquareField);
public static class LocalSkinCategories
{
    public const string Castle="castle",Nameplate="nameplate",CastleEffect="generalcastleeffect",TeleportEffect="teleporteffect",
        MarchEffect="marcheffect",Title="title",BattleReport="battlereport",ChatBubble="chatBubble";
    public static readonly IReadOnlyList<LocalSkinCategory> All=
    [
        new(Castle,"skin_Castle","CastleSkin",null),
        new(Nameplate,"skin_Nameplate","Nameplate",null),
        new(CastleEffect,"skin_Generalcastleeffect","CastleEfx",null),
        new(TeleportEffect,"skin_TeleportFX","TeleportEfx",null),
        new(MarchEffect,"skin_Marcheffect","MarchEfx","MarchEfx"),
        new(Title,"skin_Title","CastleTitle",null),
        new(BattleReport,"skin_Battlereport","BattleReport","BattleReport"),
        new(ChatBubble,"skin_chatBubble",null,null),
    ];
    public static readonly IReadOnlyDictionary<string,LocalSkinCategory> ByName=All.ToDictionary(c=>c.Name,StringComparer.Ordinal);
    // local-avatars-v1 (docs/local-rules/items.md, "Avatar und Avatarrahmen"): collection categories. Owned like the others
    // (SkinsListAck/SkinsInfoNtf, AvatarHandler proto 2/0 -> UnLockedAvatar/UnLockedAvatarFrame), never "on": the choice
    // is the avatar string (ApiReAvatarReq), so ApiSkinApplyReq/ApiSkinOffReq refuse them (not in All/ByName).
    public const string Avatar="avatar",AvatarFrame="avatarframe";
    public static readonly IReadOnlyList<LocalSkinCategory> Collections=
    [
        new(Avatar,"skin_Skin",null,null),
        new(AvatarFrame,"skin_Avatarframe",null,null),
        // local-city-skins-v3: hero skins (worn per commander via ApiSkinHeroApplyReq) and castle skin variants (worn via
        // ApiChangeCastleEffectReq); unlocked by their items, never switched on through ApiSkinApplyReq.
        new(LocalCitySkinRest.HeroSkin,"skin_HeroSkin",null,null),
        new(LocalCitySkinRest.ExtraCastleEffect,"skin_CastleExtraVfx",null,null),
    ];
}

// Listed = the city decoration page lists the skin for a player without SVIP (SkinHandler fn 25 GetSkinCfgByCat: in the
// SVIP categories generalcastleeffect/teleporteffect/marcheffect only rows with SVIP 0 unless VipHandler.IsSVip, i.e.
// SVipIsOn and VIP max level; ShowInList 0 is never listed; BindSkinId > 0 belongs to the castle skin's effects).
public sealed record LocalCastleSkin(int SkinId,string Name,(int BuffType,double Value,int Op)[] Buffs,string Category=LocalSkinCategories.Castle,bool Listed=true);
// Seconds -1 = permanent; Apply false = AutoSkinNoApply (unlock without equipping).
public sealed record LocalSkinItem(int ItemId,int SkinId,long Seconds,bool Apply=true,int OpType=LocalCitySkinRules.OpSkin);
public sealed record LocalOwnedSkin(int SkinId,long StartMs,long DurationSeconds,bool IsOn,string Category=LocalSkinCategories.Castle)
{
    public bool Permanent=>DurationSeconds<0;
    public long EndMs=>Permanent?long.MaxValue:StartMs+DurationSeconds*1000;
    public bool Valid(long now)=>Permanent || EndMs>now;
}

public sealed class LocalCitySkinRules
{
    public const string Category=LocalSkinCategories.Castle;
    public const int OpSkin=28,OpAutoSkin=35,OpAutoSkinNoApply=101;
    // Every enabled skin of every supported category (SkinIds are unique across these tables).
    public IReadOnlyDictionary<int,LocalCastleSkin> Skins {get;}
    public IReadOnlyDictionary<int,LocalSkinItem> Items {get;}
    public bool Avatars {get;}
    public LocalCitySkinRules(VerifiedNativeRuleInput input,bool avatars=false):this(name=>input.Table(name),avatars){}
    public LocalCitySkinRules(Func<string,Dictionary<string,JsonElement>[]> table,bool avatars=false)
    {
        Avatars=avatars;
        static int I(Dictionary<string,JsonElement> r,string k)=>r.TryGetValue(k,out var v) && v.ValueKind==JsonValueKind.Number?(int)v.GetDouble():0;
        static double D(Dictionary<string,JsonElement> r,string k)=>r.TryGetValue(k,out var v) && v.ValueKind==JsonValueKind.Number?v.GetDouble():0;
        static string S(Dictionary<string,JsonElement> r,string k)=>r.TryGetValue(k,out var v) && v.ValueKind==JsonValueKind.String?v.GetString()??"":"";
        var ops=table("buffcount_BuffCount").Where(r=>I(r,"BuffId")>0).GroupBy(r=>I(r,"BuffId")).ToDictionary(g=>g.Key,g=>I(g.First(),"Op"));
        // Client SkinHandler builds its config map from rows with Enable ~= 0; buff types without a buffcount row
        // (5057, 14999, 15005, 90000, 90003) are skipped by the client display and here. Only skin_Castle has buff columns.
        var skins=new Dictionary<int,LocalCastleSkin>();
        foreach(var category in avatars?LocalSkinCategories.All.Concat(LocalSkinCategories.Collections):LocalSkinCategories.All)
            foreach(var r in table(category.Table).Where(r=>(!r.ContainsKey("Enable") || I(r,"Enable")!=0) && S(r,"Category")==category.Name))
            {
                var buffs=Enumerable.Range(1,4).Select(i=>(BuffType:I(r,"BuffType"+i),Value:D(r,"BuffValue"+i)))
                    .Where(b=>b.BuffType>0 && b.Value!=0 && ops.ContainsKey(b.BuffType)).Select(b=>(b.BuffType,b.Value,ops[b.BuffType])).ToArray();
                if(skins.TryGetValue(I(r,"SkinId"),out var other) && other.Category!=category.Name)
                    throw new InvalidDataException("Skin id "+I(r,"SkinId")+" is used by two categories");
                var svipCategory=category.Name is LocalSkinCategories.CastleEffect or LocalSkinCategories.TeleportEffect or LocalSkinCategories.MarchEffect;
                var listed=!(svipCategory && I(r,"SVIP")==1) && !(r.ContainsKey("ShowInList") && I(r,"ShowInList")==0) && I(r,"BindSkinId")<=0;
                skins.TryAdd(I(r,"SkinId"),new(I(r,"SkinId"),S(r,"SkinName"),buffs,category.Name,listed));
            }
        var items=new Dictionary<int,LocalSkinItem>();
        foreach(var r in table("items_items").Where(r=>I(r,"OpType") is OpSkin or OpAutoSkin or OpAutoSkinNoApply && I(r,"Use")==1))
        {
            var skin=I(r,"Target");var seconds=(long)I(r,"LastTime");
            if(!skins.TryGetValue(skin,out var target))continue;
            var collection=!LocalSkinCategories.ByName.ContainsKey(target.Category);
            // local-avatars-v1 own rule: avatar unlock items AutoSkin with LastTime 0 (237, 238, 601-615) are permanent.
            if(collection && seconds==0 && I(r,"OpType")==OpAutoSkin)seconds=-1;
            if(seconds==0 || seconds<-1)continue;
            // Collection skins are only unlocked (never worn through IsOn).
            items[I(r,"ID")]=new(I(r,"ID"),skin,seconds<0?-1:seconds,!collection && I(r,"OpType")!=OpAutoSkinNoApply,I(r,"OpType"));
        }
        if(!items.TryGetValue(302,out var halloween) || halloween.SkinId!=301 || halloween.Seconds!=259200 ||
           !skins[301].Buffs.SequenceEqual([(LocalBuffTypes.InfantryAttack,0.05,2)]))
            throw new InvalidDataException("Original city skin item 302 (skin 301, 3 days, Infantry_ATK +5 %) differs");
        // Pins of the v2 categories (one original item each, as used by -FixtureItems buffs; each skin listed without SVIP).
        (int Item,int Skin,long Seconds,string Category)[] pins=[(3002,3002,-1,LocalSkinCategories.Nameplate),(72003,72001,-1,LocalSkinCategories.CastleEffect),
            (71003,71001,5184000,LocalSkinCategories.TeleportEffect),(70006,70002,5184000,LocalSkinCategories.MarchEffect),(4440,7004,5184000,LocalSkinCategories.Title),
            (77000,77000,-1,LocalSkinCategories.BattleReport),(75000,75000,-1,LocalSkinCategories.ChatBubble)];
        foreach(var p in pins)
            if(!items.TryGetValue(p.Item,out var it) || it.SkinId!=p.Skin || it.Seconds!=p.Seconds || !it.Apply || skins[p.Skin].Category!=p.Category || skins[p.Skin].Buffs.Length!=0 || !skins[p.Skin].Listed)
                throw new InvalidDataException("Original skin item "+p.Item+" ("+p.Category+") differs");
        // local-avatars-v1 pins: frame item 2001 (AutoSkin, permanent frame 2001), timed frame item 2247 (frame 2246, 3 days),
        // avatar item 237 (AutoSkin LastTime 0 -> permanent avatar 1009 img_player_head_Ryu_1).
        if(avatars && (!items.TryGetValue(2001,out var frame) || frame is not {SkinId:2001,Seconds:-1,Apply:false} || skins[2001].Category!=LocalSkinCategories.AvatarFrame ||
                       !items.TryGetValue(2247,out var timed) || timed is not {SkinId:2246,Seconds:259200,Apply:false} ||
                       !items.TryGetValue(237,out var face) || face is not {SkinId:1009,Seconds:-1,Apply:false} || skins[1009].Category!=LocalSkinCategories.Avatar))
            throw new InvalidDataException("Original avatar/frame items 2001/2247/237 differ");
        Skins=skins;Items=items;
        if(avatars)
        {
            // local-city-skins-v3: hero of each hero skin (+ its battle-report / march effect), castle skin of each bound effect.
            HeroOfSkin=table("skin_HeroSkin").ToDictionary(r=>I(r,"SkinId"),r=>I(r,"HeroId"));
            HeroSkinExtras=table("skin_HeroSkin").ToDictionary(r=>I(r,"SkinId"),r=>(Report:I(r,"BattleReportId"),March:I(r,"MarcheffectId")));
            BindOf=new[]{"skin_CastleExtraVfx","skin_Generalcastleeffect","skin_TeleportFX"}.SelectMany(t=>table(t))
                .Where(r=>I(r,"BindSkinId")>0).GroupBy(r=>I(r,"SkinId")).ToDictionary(g=>g.Key,g=>I(g.First(),"BindSkinId"));
        }
    }
    public IReadOnlyDictionary<int,int> HeroOfSkin {get;}=new Dictionary<int,int>();
    public IReadOnlyDictionary<int,(int Report,int March)> HeroSkinExtras {get;}=new Dictionary<int,(int,int)>();
    public IReadOnlyDictionary<int,int> BindOf {get;}=new Dictionary<int,int>();
    public string CategoryOf(int skinId)=>Skins.TryGetValue(skinId,out var s)?s.Category:"";
    // Worn through IsOn (city decoration tabs, chat bubble); avatar/frame collections are not.
    public bool Wearable(int skinId)=>Skins.TryGetValue(skinId,out var s) && LocalSkinCategories.ByName.ContainsKey(s.Category);
}

public sealed partial class LocalCitySkinStore
{
    public const string Source="skin"; // buffcount_BuffSource 13
    public const int Ok=1,BadParam=4,Forbidden=8,SkinNotExist=400,SkinNotOwned=13840;
    public static LocalCitySkinStore? Current {get;set;}
    public LocalCitySkinSettings Settings {get;}
    public LocalCitySkinRules Rules {get;}
    private readonly string _connection;
    private readonly TimeProvider _clock;
    public LocalCitySkinStore(string connection,LocalCitySkinSettings settings,LocalCitySkinRules rules,TimeProvider? clock=null)
    {
        Settings=settings;Rules=rules;_clock=clock??TimeProvider.System;
        var c=new NpgsqlConnectionStringBuilder(connection);
        if(c.Host!="127.0.0.1" || string.IsNullOrWhiteSpace(c.Password))throw new ArgumentException("Authenticated loopback skin storage required");
        _connection=c.ToString();
        using var db=Open();using var tx=db.BeginTransaction();
        Exec(db,tx,"SELECT pg_advisory_xact_lock(726519430)");
        Exec(db,tx,"""
            CREATE TABLE IF NOT EXISTS local_city_skins(
              character_id bigint NOT NULL REFERENCES characters(id),skin_id integer NOT NULL,start_ms bigint NOT NULL,
              duration_s bigint NOT NULL CHECK(duration_s=-1 OR duration_s>0),is_on boolean NOT NULL DEFAULT false,
              revision text NOT NULL,updated_ms bigint NOT NULL,PRIMARY KEY(character_id,skin_id));
            """);
        // v2: one equipped skin per category; v1 rows are castle skins.
        Exec(db,tx,"ALTER TABLE local_city_skins ADD COLUMN IF NOT EXISTS category text NOT NULL DEFAULT 'castle'");
        tx.Commit();
    }
    public long NowMs=>_clock.GetUtcNow().ToUnixTimeMilliseconds();
    public NpgsqlConnection Open(){var db=new NpgsqlConnection(_connection);db.Open();return db;}
    public bool IsSkinItem(int item)=>Rules.Items.ContainsKey(item);
    public string ItemCategory(int item)=>Rules.Items.TryGetValue(item,out var i)?Rules.CategoryOf(i.SkinId):"";

    public IReadOnlyList<LocalOwnedSkin> Owned(NpgsqlConnection db,NpgsqlTransaction? tx,long character)
    {
        if(Scalar(db,tx,"SELECT to_regclass('local_city_skins') IS NOT NULL") is not true)return [];
        var list=new List<LocalOwnedSkin>();
        using var c=Cmd(db,tx,"SELECT skin_id,start_ms,duration_s,is_on,category FROM local_city_skins WHERE character_id=$1 ORDER BY skin_id",character);
        using var r=c.ExecuteReader();
        while(r.Read())list.Add(new(r.GetInt32(0),r.GetInt64(1),r.GetInt64(2),r.GetBoolean(3),r.GetString(4)));
        return list;
    }
    public IReadOnlyList<LocalOwnedSkin> Owned(long character){using var db=Open();return Owned(db,null,character);}
    // Equipped and still valid per category (an expired timed skin falls back to the default look).
    public IReadOnlyDictionary<string,LocalOwnedSkin> EquippedAll(NpgsqlConnection db,NpgsqlTransaction? tx,long character,long now)
        =>Owned(db,tx,character).Where(s=>s.IsOn && s.Valid(now) && Rules.Skins.TryGetValue(s.SkinId,out var k) && k.Category==s.Category)
            .GroupBy(s=>s.Category).ToDictionary(g=>g.Key,g=>g.First(),StringComparer.Ordinal);
    public IReadOnlyDictionary<string,LocalOwnedSkin> EquippedAll(long character){using var db=Open();return EquippedAll(db,null,character,NowMs);}
    public LocalOwnedSkin? Equipped(NpgsqlConnection db,NpgsqlTransaction? tx,long character,long now,string category=LocalSkinCategories.Castle)
        =>EquippedAll(db,tx,character,now).GetValueOrDefault(category);
    public int EquippedSkinId(long character,string category=LocalSkinCategories.Castle){using var db=Open();return Equipped(db,null,character,NowMs,category)?.SkinId??0;}

    // Inside the item booking: unlock (or extend) the skin; OpType 28/35 also equip it (own rule: using a skin item wears
    // it), OpType 101 keeps the current choice of the category.
    public LocalOwnedSkin Unlock(NpgsqlConnection db,NpgsqlTransaction tx,long character,LocalSkinItem item,long now)
    {
        var category=Rules.CategoryOf(item.SkinId);
        var old=Owned(db,tx,character).FirstOrDefault(s=>s.SkinId==item.SkinId);
        if(old is {Permanent:true})throw new LocalRewardDenied("skin-already-permanent");
        long start,duration;
        if(item.Seconds<0){start=now;duration=-1;}
        else if(old is not null && old.Valid(now)){start=old.StartMs;duration=checked(old.DurationSeconds+item.Seconds);} // timed: added to the running time
        else{start=now;duration=item.Seconds;}
        var on=item.Apply || old is {IsOn:true};
        // local-resource-production-v2: only castle skins carry city bonuses; settle production before the worn one changes.
        if(category==LocalSkinCategories.Castle)Rok.Persistence.LocalBuffs.NotifyChanging(db,tx,character,now);
        if(!Rules.Wearable(item.SkinId))on=false;
        if(item.Apply)Exec(db,tx,"UPDATE local_city_skins SET is_on=false,updated_ms=$2 WHERE character_id=$1 AND category=$3 AND is_on",character,now,category);
        Exec(db,tx,"""
            INSERT INTO local_city_skins(character_id,skin_id,start_ms,duration_s,is_on,revision,updated_ms,category) VALUES($1,$2,$3,$4,$5,$6,$7,$8)
            ON CONFLICT(character_id,skin_id) DO UPDATE SET start_ms=excluded.start_ms,duration_s=excluded.duration_s,is_on=excluded.is_on,
              revision=excluded.revision,updated_ms=excluded.updated_ms,category=excluded.category
            """,character,item.SkinId,start,duration,on,Settings.Revision,now,category);
        if(Rules.Wearable(item.SkinId))TouchCastle(db,tx,character);
        return new(item.SkinId,start,duration,on,category);
    }

    // ApiSkinApplyReq{SkinId}: equip an owned, valid skin of any supported category (one per category).
    public int Apply(long character,int skinId)
    {
        if(!Rules.Skins.TryGetValue(skinId,out var skin))return SkinNotExist;
        if(!Rules.Wearable(skinId))return Forbidden; // local-avatars-v1: chosen through ApiReAvatarReq
        using var db=Open();using var tx=db.BeginTransaction();
        Lock(db,tx,character);var now=NowMs;
        var owned=Owned(db,tx,character).FirstOrDefault(s=>s.SkinId==skinId);
        if(owned is null || !owned.Valid(now)){tx.Rollback();return SkinNotOwned;}
        if(skin.Category==LocalSkinCategories.Castle)Rok.Persistence.LocalBuffs.NotifyChanging(db,tx,character,now); // local-resource-production-v2
        Exec(db,tx,"UPDATE local_city_skins SET is_on=(skin_id=$2),updated_ms=$3 WHERE character_id=$1 AND category=$4",character,skinId,now,skin.Category);
        TouchCastle(db,tx,character);tx.Commit();return Ok;
    }
    // ApiSkinOffReq{Category}: back to the default look of that category; unsupported categories -> 8.
    public int Off(long character,string? category)
    {
        if(category is null || !LocalSkinCategories.ByName.ContainsKey(category))return Forbidden;
        using var db=Open();using var tx=db.BeginTransaction();
        Lock(db,tx,character);
        if(category==LocalSkinCategories.Castle)Rok.Persistence.LocalBuffs.NotifyChanging(db,tx,character,NowMs); // local-resource-production-v2
        Exec(db,tx,"UPDATE local_city_skins SET is_on=false,updated_ms=$2 WHERE character_id=$1 AND category=$3 AND is_on",character,NowMs,category);
        TouchCastle(db,tx,character);tx.Commit();return Ok;
    }
    // Expired equipped skins are switched off (lazy, at the next read of the owner); returns true when one changed.
    public bool ExpireEquipped(long character)
    {
        using var db=Open();using var tx=db.BeginTransaction();var now=NowMs;
        var expired=Owned(db,tx,character).Where(s=>s.IsOn && !s.Valid(now)).ToArray();
        if(expired.Length==0){tx.Rollback();return false;}
        Lock(db,tx,character);
        Exec(db,tx,"UPDATE local_city_skins SET is_on=false,updated_ms=$2 WHERE character_id=$1 AND is_on AND duration_s>0 AND start_ms+duration_s*1000<=$2",character,now);
        TouchCastle(db,tx,character);tx.Commit();return true;
    }

    // SkinInfo list: SkinsListAck.Skins (category null = every supported category) or SkinsInfoNtf.Skins of one category;
    // valid skins only, IsOn only for the equipped one of each category.
    public object[] SkinInfos(long character,string? category=LocalSkinCategories.Castle)
    {
        var now=NowMs;
        // local-city-skins-v3 (with avatars): FavoriteTime / CastleEffect / CastleGeneralEfx / CastleTeleportEfx when set.
        var rest=Rules.Avatars?RestFields(character):null;
        return Owned(character).Where(s=>s.Valid(now) && Rules.Skins.TryGetValue(s.SkinId,out var k) && (category is null || k.Category==category))
            .Select(s=>
        {
            var info=new Dictionary<string,object?>{["Id"]=s.SkinId,["StartTime"]=s.StartMs/1000,["Duration"]=s.DurationSeconds,["IsOn"]=s.IsOn};
            if(rest is not null && rest.TryGetValue(s.SkinId,out var r))Decorate(info,r);
            return (object)info;
        }).ToArray();
    }
    // ApiBuffNtf group "skin": buffs of the equipped skins (only castle skins have buffs), node Key "skin.<SkinId>" (own key;
    // the client shows the group only while its city skin id > 0), Expire 0 for permanent skins, else end in Unix seconds.
    public Dictionary<string,object?> BuffNodes(long character)
    {
        using var db=Open();var now=NowMs;
        return new(){["Nodes"]=EquippedAll(db,null,character,now).Values.OrderBy(s=>s.SkinId).SelectMany(on=>Rules.Skins[on.SkinId].Buffs.Select(b=>(object)new Dictionary<string,object?>
        {
            ["Key"]=Source+"."+on.SkinId.ToString(CultureInfo.InvariantCulture),["Op"]=b.Op,["Type"]=b.BuffType,["Vf"]=b.Value,
            ["Expire"]=on.Permanent?0L:(on.EndMs+999)/1000
        })).ToArray()};
    }
    // LocalBuffs source "skin".
    public IEnumerable<LocalBuffEntry> BuffEntries(NpgsqlConnection db,NpgsqlTransaction? tx,long character)
        =>EquippedAll(db,tx,character,NowMs).Values.SelectMany(on=>Rules.Skins[on.SkinId].Buffs.Select(b=>new LocalBuffEntry(b.BuffType,b.Value,b.Op,0,0,on.SkinId){Source=Source})).ToArray();
    // WorldMapService.CastleDecorator: MapCastle.CastleSkin (WorldMapHandler fn 103 -> castle.skinId/originSkinId) and the
    // v2 fields Nameplate, CastleTitle, CastleEfx, TeleportEfx, MarchEfx, BattleReport (only when a skin is equipped; an
    // absent field reads as nil/0 in the client, which clears the look on an update).
    public Dictionary<string,object?> DecorateCastle(long character,Dictionary<string,object?> castle)
    {
        try
        {
            using var db=Open();var on=EquippedAll(db,null,character,NowMs);
            foreach(var c in LocalSkinCategories.All)
            {
                if(c.CastleField is null)continue;
                var id=on.GetValueOrDefault(c.Name)?.SkinId??0;
                if(c.Name==LocalSkinCategories.Castle)castle[c.CastleField]=id;
                else if(id>0)castle[c.CastleField]=id;
                else castle.Remove(c.CastleField);
            }
        }
        catch(NpgsqlException){}
        return castle;
    }
    // WorldMapSession.Payload: MapSquare.MarchEfx/BattleReport of the march owner (WorldMapHandler fn 97 GetSquareMarchEfx).
    public Dictionary<string,object?> DecorateSquare(long character,Dictionary<string,object?> square)
    {
        try
        {
            using var db=Open();var on=EquippedAll(db,null,character,NowMs);
            foreach(var c in LocalSkinCategories.All)
            {
                if(c.SquareField is null)continue;
                if(on.GetValueOrDefault(c.Name)?.SkinId is int id && id>0)square[c.SquareField]=id;else square.Remove(c.SquareField);
            }
        }
        catch(NpgsqlException){}
        return square;
    }

    private static void Lock(NpgsqlConnection db,NpgsqlTransaction tx,long character)
    {if(Scalar(db,tx,"SELECT id FROM characters WHERE id=$1 FOR UPDATE",character) is not long)throw new InvalidDataException("Owned character required");}
    // Every skin change bumps the castle's register revision -> ApiCastleUpdateNtf to every viewer (own marches pick up the
    // march effect with their next square update).
    private static void TouchCastle(NpgsqlConnection db,NpgsqlTransaction tx,long character)
    {
        if(Scalar(db,tx,"SELECT to_regclass('public.world_objects') IS NOT NULL") is not true)return;
        if(WorldObjectRegistry.Get(db,tx,WorldCharIds.Castle(character)) is not null)WorldObjectRegistry.Touch(db,tx,WorldCharIds.Castle(character));
    }
    private static NpgsqlCommand Cmd(NpgsqlConnection db,NpgsqlTransaction? tx,string sql,params object[] values)
    {var c=new NpgsqlCommand(sql,db,tx);foreach(var v in values)c.Parameters.AddWithValue(v);return c;}
    private static void Exec(NpgsqlConnection db,NpgsqlTransaction? tx,string sql,params object[] values){using var c=Cmd(db,tx,sql,values);c.ExecuteNonQuery();}
    private static object? Scalar(NpgsqlConnection db,NpgsqlTransaction? tx,string sql,params object[] values)
    {using var c=Cmd(db,tx,sql,values);var v=c.ExecuteScalar();return v is DBNull?null:v;}
}
