using System.Globalization;
using System.Text.Json;
using Npgsql;

// Own rule local-city-skins-v3 (feature/rest-b12-b15, docs/local-rules/items.md "Profil/Skins-Rest"), active with citySkins and
// avatars (collection categories). Client contracts (1.1.12.20, read only):
//  - 8711 ApiSkinMallShopReq -> typed ApiSkinMallShopAck{Items[SkinMallShopItem]} (SkinHandler P4/P5/P7, sent automatically when
//    the shop button is possible: City Hall >= 8); every item needs exactly one running sale (sale.discount/hot/order are read
//    without nil check), Buy/Hold counts and limits (compared with <=), TabId of skin_mall_Tab, for castle/nameplate SkinId = an
//    items_items ID whose Target is an enabled skin. 8713 ApiSkinMallBuyReq{Id, Count, Sale} -> CommAck (P0/0: Code 1 -> fly reward).
//  - 8715 ApiSkinSetFavoriteReq{SkinId, Cancel} -> CommAck (client sets favoriteTime = ServerTime ms locally); SkinInfo.FavoriteTime.
//  - 8716 ApiSkinHeroApplyReq{HeroId, SkinId[]} -> CommAck, then EVENT_SKIN_DATA_CHANGED; the worn hero skin = owned "heroskin"
//    SkinInfo with IsOn (SkinHandler P228). SkinId[] = [hero skin, optional BattleReportId, optional MarcheffectId] or empty = off.
//  - 8710 ApiChangeCastleEffectReq{CastleSkinId, EffectSkinId, EffectItemId} / 8717 ApiChangeCastleBatchEfxReq{CastleSkinId,
//    GeneralEfxSkinId, TeleportEfxSkinId, ...} -> CommAck; state in SkinInfo.CastleEffect / CastleGeneralEfx / CastleTeleportEfx.
//  - 9451 ApiUserSpacePhotoWallAuthReq{AuthLevel} -> CommAck; 9453 ApiUserSpaceQueryPhotoReq -> ApiUserSpaceQueryPhotoAck (AuthLevel
//    of the viewed player, no photos: uploading needs the Lilith image SDK); 9450 ApiUserSpaceUploadPhotoReq{Slot, Url ""} (delete)
//    -> CommAck 1, with an URL -> 8; 9452 ApiUserSpaceLikePhotoReq -> 8 (no photos exist).
// Own rules: the mall sells every permanent, listed castle skin item (tab 100) and nameplate item (tab 201), price 0 under
// local-fake-payment-v1 (the client checks the SkinMallCoin balance, resource 16, which this server does not keep), limit 1;
// buying unlocks the skin permanently without equipping it (it is worn from the city decoration page). Favourites only for
// owned skins (13840 otherwise). Hero skins are unlocked by their items (100201..100204, AutoSkinNoApply) and worn per hero.
// Castle effects: EffectSkinId must be an owned extracastleeffect bound (BindSkinId) to the castle skin, general/teleport effects
// owned skins of those categories bound to it; 0 = off.
public static class LocalCitySkinRest
{
    public const string Revision="local-city-skins-v3";
    public const string HeroSkin="heroskin",ExtraCastleEffect="extracastleeffect";
    public const int CastleTab=100,NameplateTab=201,PhotoForbidden=8;
    public static readonly string[] Apis=["ApiSkinMallShopReq","ApiSkinMallBuyReq","ApiSkinSetFavoriteReq","ApiSkinHeroApplyReq",
        "ApiChangeCastleEffectReq","ApiChangeCastleBatchEfxReq","ApiUserSpacePhotoWallAuthReq","ApiUserSpaceQueryPhotoReq",
        "ApiUserSpaceUploadPhotoReq","ApiUserSpaceLikePhotoReq"];
    // The installed client loads its hotfix package save/chf.dat (CHFInfo version 639065, crc32 2236407714, size 2836823) over
    // ls.dat: CHF_items_items and CHF_skin_Castle replace GameDatas.items_items / skin_Castle and drop item 1111 (castle skin
    // 445, ITM_AVATARFRAME_1111) and item 71008, and castle skin 445. ItemHandler:GetItemData(1111) is nil at runtime, so a mall
    // good with that SkinId crashes UIObjectExternalsShopMainPage (HasMyItemSameSkinAndPermanent, restb-005 client test).
    // Derived ids only (read from the decoded hotfix tables, no client data in Git); goods with these items/skins are not offered.
    public const string HotfixCrc32="2236407714";
    public static readonly IReadOnlySet<int> HotfixRemovedItems=new HashSet<int>{1111,71008};
    public static readonly IReadOnlySet<int> HotfixRemovedSkins=new HashSet<int>{445};
    public static bool Handles(VersionedProtocolAdapter.GatewayFrame frame)=>LocalCitySkinStore.Current is {Rules.Avatars:true} && Apis.Contains(frame.ApiName);
}

public sealed record LocalMallGoods(int Id,int Tab,string Category,int ItemId,int SkinId);

public sealed partial class LocalCitySkinStore
{
    private List<LocalMallGoods>? _mall;
    public IReadOnlyList<LocalMallGoods> Mall=>_mall??=Rules.Items.Values.Where(i=>i.Seconds<0 && i.OpType==LocalCitySkinRules.OpSkin && Rules.Skins.TryGetValue(i.SkinId,out var s) &&
            !LocalCitySkinRest.HotfixRemovedItems.Contains(i.ItemId) && !LocalCitySkinRest.HotfixRemovedSkins.Contains(i.SkinId) &&
            s.Listed && s.Category is LocalSkinCategories.Castle or LocalSkinCategories.Nameplate)
        .GroupBy(i=>i.SkinId).Select(g=>g.OrderBy(i=>i.ItemId).First()).OrderBy(i=>Rules.Skins[i.SkinId].Category=="castle"?0:1).ThenBy(i=>i.ItemId)
        .Select((i,n)=>new LocalMallGoods(n+1,Rules.Skins[i.SkinId].Category==LocalSkinCategories.Castle?LocalCitySkinRest.CastleTab:LocalCitySkinRest.NameplateTab,
            Rules.Skins[i.SkinId].Category,i.ItemId,i.SkinId)).ToList();
    private volatile bool _restReady;
    private void EnsureRestColumns(NpgsqlConnection db,NpgsqlTransaction? tx)
    {
        if(_restReady)return;
        Exec(db,tx,"SELECT pg_advisory_xact_lock(726519431)");
        Exec(db,tx,"""
            ALTER TABLE local_city_skins ADD COLUMN IF NOT EXISTS favorite_ms bigint NOT NULL DEFAULT 0;
            ALTER TABLE local_city_skins ADD COLUMN IF NOT EXISTS castle_effect integer NOT NULL DEFAULT 0;
            ALTER TABLE local_city_skins ADD COLUMN IF NOT EXISTS general_efx integer NOT NULL DEFAULT 0;
            ALTER TABLE local_city_skins ADD COLUMN IF NOT EXISTS teleport_efx integer NOT NULL DEFAULT 0;
            ALTER TABLE local_city_skins ADD COLUMN IF NOT EXISTS hero_id integer NOT NULL DEFAULT 0;
            CREATE TABLE IF NOT EXISTS local_photo_wall(character_id bigint PRIMARY KEY REFERENCES characters(id),auth_level integer NOT NULL,updated_ms bigint NOT NULL);
            """);
        _restReady=true;
    }
    // Extra SkinInfo fields of local-city-skins-v3 per owned skin (only when set; all optional on the wire).
    public IReadOnlyDictionary<int,(long Favorite,int Effect,int General,int Teleport)> RestFields(long character)
    {
        using var db=Open();EnsureRestColumns(db,null);
        var result=new Dictionary<int,(long,int,int,int)>();
        using var c=Cmd(db,null,"SELECT skin_id,favorite_ms,castle_effect,general_efx,teleport_efx FROM local_city_skins WHERE character_id=$1",character);
        using var r=c.ExecuteReader();
        while(r.Read())result[r.GetInt32(0)]=(r.GetInt64(1),r.GetInt32(2),r.GetInt32(3),r.GetInt32(4));
        return result;
    }
    public static void Decorate(Dictionary<string,object?> info,(long Favorite,int Effect,int General,int Teleport) rest)
    {
        if(rest.Favorite>0)info["FavoriteTime"]=rest.Favorite;
        if(rest.Effect>0)info["CastleEffect"]=rest.Effect;
        if(rest.General>0)info["CastleGeneralEfx"]=rest.General;
        if(rest.Teleport>0)info["CastleTeleportEfx"]=rest.Teleport;
    }

    public int SetFavorite(long character,int skinId,bool cancel)
    {
        using var db=Open();EnsureRestColumns(db,null);using var tx=db.BeginTransaction();
        Lock(db,tx,character);var now=NowMs;
        var owned=Owned(db,tx,character).FirstOrDefault(s=>s.SkinId==skinId);
        if(owned is null || !owned.Valid(now)){tx.Rollback();return SkinNotOwned;}
        Exec(db,tx,"UPDATE local_city_skins SET favorite_ms=$3,updated_ms=$4 WHERE character_id=$1 AND skin_id=$2",character,skinId,cancel?0L:now,now);
        tx.Commit();return Ok;
    }
    // Hero skin worn per commander: exactly one heroskin row of that hero IsOn; empty list = default look.
    public int ApplyHeroSkin(long character,int heroId,IReadOnlyList<int> skinIds,bool ownsHero)
    {
        if(!ownsHero)return LocalCommanderRules.HeroNotFound;
        var heroSkin=skinIds.FirstOrDefault(id=>Rules.CategoryOf(id)==LocalCitySkinRest.HeroSkin);
        if(skinIds.Count>0 && heroSkin==0)return SkinNotExist;
        if(heroSkin>0 && Rules.HeroOfSkin.GetValueOrDefault(heroSkin)!=heroId)return BadParam;
        if(heroSkin>0 && skinIds.Any(id=>id!=heroSkin && id!=Rules.HeroSkinExtras.GetValueOrDefault(heroSkin).Report && id!=Rules.HeroSkinExtras.GetValueOrDefault(heroSkin).March))return BadParam;
        using var db=Open();EnsureRestColumns(db,null);using var tx=db.BeginTransaction();
        Lock(db,tx,character);var now=NowMs;
        if(heroSkin>0)
        {
            var owned=Owned(db,tx,character).FirstOrDefault(s=>s.SkinId==heroSkin);
            if(owned is null || !owned.Valid(now)){tx.Rollback();return SkinNotOwned;}
        }
        var ofHero=Rules.HeroOfSkin.Where(p=>p.Value==heroId).Select(p=>p.Key).ToArray();
        Exec(db,tx,"UPDATE local_city_skins SET is_on=(skin_id=$3),hero_id=$4,updated_ms=$5 WHERE character_id=$1 AND category=$2 AND skin_id=ANY($6)",
            character,LocalCitySkinRest.HeroSkin,heroSkin,heroId,now,ofHero);
        tx.Commit();return Ok;
    }
    // 8710: a castle skin variant (extracastleeffect bound to the castle skin) or 0.
    public int ChangeCastleEffect(long character,int castleSkin,int effect)
    {
        using var db=Open();EnsureRestColumns(db,null);using var tx=db.BeginTransaction();
        Lock(db,tx,character);var now=NowMs;var owned=Owned(db,tx,character);
        if(owned.FirstOrDefault(s=>s.SkinId==castleSkin && s.Category==LocalSkinCategories.Castle) is not { } castle || !castle.Valid(now)){tx.Rollback();return SkinNotOwned;}
        if(effect!=0 && (Rules.BindOf.GetValueOrDefault(effect)!=castleSkin || owned.FirstOrDefault(s=>s.SkinId==effect) is not { } e || !e.Valid(now))){tx.Rollback();return SkinNotOwned;}
        Exec(db,tx,"UPDATE local_city_skins SET castle_effect=$3,updated_ms=$4 WHERE character_id=$1 AND skin_id=$2",character,castleSkin,effect,now);
        TouchCastle(db,tx,character);tx.Commit();return Ok;
    }
    // 8717: general / teleport effect bound to the castle skin (owned) or 0.
    public int ChangeCastleBatch(long character,int castleSkin,int general,int teleport)
    {
        using var db=Open();EnsureRestColumns(db,null);using var tx=db.BeginTransaction();
        Lock(db,tx,character);var now=NowMs;var owned=Owned(db,tx,character);
        if(owned.FirstOrDefault(s=>s.SkinId==castleSkin && s.Category==LocalSkinCategories.Castle) is not { } castle || !castle.Valid(now)){tx.Rollback();return SkinNotOwned;}
        foreach(var id in new[]{general,teleport}.Where(i=>i!=0))
            if(Rules.BindOf.GetValueOrDefault(id)!=castleSkin || owned.FirstOrDefault(s=>s.SkinId==id) is not { } o || !o.Valid(now)){tx.Rollback();return SkinNotOwned;}
        Exec(db,tx,"UPDATE local_city_skins SET general_efx=$3,teleport_efx=$4,updated_ms=$5 WHERE character_id=$1 AND skin_id=$2",character,castleSkin,general,teleport,now);
        TouchCastle(db,tx,character);tx.Commit();return Ok;
    }
    // Mall view: owned (valid) skins count as bought and held.
    public IReadOnlyList<Dictionary<string,object?>> MallItems(long character)
    {
        var now=NowMs;var owned=Owned(character).Where(s=>s.Valid(now)).Select(s=>s.SkinId).ToHashSet();
        var start=now/1000-86_400;var end=now/1000+365L*86_400;
        return Mall.Select(g=>MallItem(g,owned.Contains(g.SkinId),start,end)).ToList();
    }
    public static Dictionary<string,object?> MallItem(LocalMallGoods g,bool owned,long saleStart,long saleEnd)=>new()
    {
        ["Id"]=g.Id,["TabId"]=g.Tab,["Category"]=g.Category,["SkinId"]=g.ItemId,["Price"]=0L,["BindSkinId"]=0,
        ["BuyCount"]=owned?1L:0L,["BuyLimit"]=1L,["HoldCount"]=owned?1L:0L,["HoldLimit"]=1L,
        ["Sales"]=new object[]{new Dictionary<string,object?>{["Id"]=1,["Kind"]=1,["Discount"]=0,["SaleStart"]=saleStart,["SaleEnd"]=saleEnd,["Hot"]=0,["CountDown"]=0,["Order"]=g.Id}}
    };
    // 8713: unlock the goods' skin permanently (no equip). Returns (code, goods).
    public (int Code,LocalMallGoods? Goods) MallBuy(long character,int id,long count)
    {
        var goods=Mall.FirstOrDefault(g=>g.Id==id);
        if(goods is null || count!=1)return(Forbidden,null);
        using var db=Open();using var tx=db.BeginTransaction();
        Lock(db,tx,character);var now=NowMs;
        if(Owned(db,tx,character).Any(s=>s.SkinId==goods.SkinId && s.Valid(now))){tx.Rollback();return(Forbidden,goods);}
        Unlock(db,tx,character,new LocalSkinItem(goods.ItemId,goods.SkinId,-1,false),now);
        tx.Commit();return(Ok,goods);
    }
    // Explicit test allocation (New-TestDatabase -FixtureHeroSkin): the skin of a skin item unlocked exactly as the item would
    // (permanent, not worn); never a reward. Returns the unlocked skin id.
    public int GrantTestSkin(long character,int itemId)
    {
        var item=Rules.Items.TryGetValue(itemId,out var i)?i:throw new InvalidDataException("Not a skin item: "+itemId);
        using var db=Open();using var tx=db.BeginTransaction();
        Lock(db,tx,character);var now=NowMs;
        if(!Owned(db,tx,character).Any(s=>s.SkinId==item.SkinId && s.Valid(now)))Unlock(db,tx,character,item,now);
        tx.Commit();return item.SkinId;
    }
    public bool OwnsHero(long character,int hero)
    {
        using var db=Open();
        return Scalar(db,null,"SELECT EXISTS(SELECT 1 FROM native_hero_state WHERE character_id=$1 AND hero_id=$2) OR (to_regclass('public.local_commander_heroes') IS NOT NULL AND EXISTS(SELECT 1 FROM local_commander_heroes WHERE character_id=$1 AND hero_id=$2))",character,hero) is true;
    }
    public string PlayerName(long character){using var db=Open();return Scalar(db,null,"SELECT name FROM characters WHERE id=$1",character) as string??"";}
    // Photo wall authority (who may see the wall): stored per character.
    public void SetPhotoAuth(long character,int level)
    {
        using var db=Open();EnsureRestColumns(db,null);
        Exec(db,null,"INSERT INTO local_photo_wall(character_id,auth_level,updated_ms) VALUES($1,$2,$3) ON CONFLICT(character_id) DO UPDATE SET auth_level=excluded.auth_level,updated_ms=excluded.updated_ms",
            character,level,NowMs);
    }
    public int PhotoAuth(long character)
    {
        using var db=Open();EnsureRestColumns(db,null);
        return Scalar(db,null,"SELECT auth_level FROM local_photo_wall WHERE character_id=$1",character) is int level?level:0;
    }
}

public sealed class LocalCitySkinRestWire(VersionedProtocolAdapter protocol,LocalCitySkinStore store)
{
    public byte[] Ack(int api,int code)=>protocol.Frame("ApiCommAck",new Dictionary<string,object?>{["Api"]=api,["Code"]=code});
    private byte[] Info(long character,string category)=>protocol.Frame("ApiSkinsInfoNtf",new Dictionary<string,object?>{["Category"]=category,["Skins"]=store.SkinInfos(character,category)});
    public byte[] Fallback(VersionedProtocolAdapter.GatewayFrame frame)=>frame.ApiName switch
    {
        "ApiSkinMallShopReq"=>protocol.Frame("ApiSkinMallShopAck",new Dictionary<string,object?>{["Items"]=Array.Empty<object>()}),
        _=>Ack(frame.ApiId,LocalCitySkinStore.Forbidden)
    };
    public byte[] Reply(VersionedProtocolAdapter.GatewayFrame frame,long character)
    {
        bool ownsHero(int hero)=>store.OwnsHero(character,hero);
        (string,string) player(long who)=>(store.PlayerName(who),LocalAvatar.Of(who,"1"));
        var f=frame.Fields??new Dictionary<string,object?>();
        int I(string k)=>f.TryGetValue(k,out var v) && v is not null and not string?Convert.ToInt32(v,CultureInfo.InvariantCulture):0;
        switch(frame.ApiName)
        {
            case "ApiSkinMallShopReq":
                return protocol.Frame("ApiSkinMallShopAck",new Dictionary<string,object?>{["Items"]=store.MallItems(character).Cast<object>().ToArray()});
            case "ApiSkinMallBuyReq":
            {
                var count=f.TryGetValue("Count",out var c) && c is not null?Convert.ToInt64(c,CultureInfo.InvariantCulture):1;
                var (code,goods)=store.MallBuy(character,I("Id"),count);
                if(code!=LocalCitySkinStore.Ok || goods is null)return Ack(frame.ApiId,code);
                var now=store.NowMs;
                // No ApiSkinsInfoNtf{castle} here: SkinHandler.SkinChangeNtf -> UpdateCurCastleSkin dispatches
                // EVENT_SKIN_PROJECT_CHANGE whenever the worn castle is unchanged, and the city decoration page hidden behind
                // the shop (CitySkinSystemNew, still "open") indexes a stale selection (UpdateCurSkinProject line 5594, nil
                // skinCfg; restb-006 client test). The page reloads the owned list itself (8700) when it is opened again.
                if(goods.Category==LocalSkinCategories.Castle)
                    return [..protocol.Frame("ApiSkinMallUpdateNtf",LocalCitySkinStore.MallItem(goods,true,now/1000-86_400,now/1000+365L*86_400)),..Ack(frame.ApiId,1)];
                return [..Info(character,goods.Category),
                    ..protocol.Frame("ApiSkinMallUpdateNtf",LocalCitySkinStore.MallItem(goods,true,now/1000-86_400,now/1000+365L*86_400)),..Ack(frame.ApiId,1)];
            }
            case "ApiSkinSetFavoriteReq":
            {
                var code=store.SetFavorite(character,I("SkinId"),f.GetValueOrDefault("Cancel") is true);
                if(code!=LocalCitySkinStore.Ok)return Ack(frame.ApiId,code);
                return [..Info(character,store.Rules.CategoryOf(I("SkinId"))),..Ack(frame.ApiId,1)];
            }
            case "ApiSkinHeroApplyReq":
            {
                var ids=(f.GetValueOrDefault("SkinId") as IEnumerable<object?>??[]).Select(v=>Convert.ToInt32(v,CultureInfo.InvariantCulture)).Where(v=>v>0).ToArray();
                var hero=I("HeroId");
                var code=store.ApplyHeroSkin(character,hero,ids,ownsHero(hero));
                if(code!=LocalCitySkinStore.Ok)return Ack(frame.ApiId,code);
                return [..Info(character,LocalCitySkinRest.HeroSkin),..Ack(frame.ApiId,1)];
            }
            case "ApiChangeCastleEffectReq":
            {
                var code=store.ChangeCastleEffect(character,I("CastleSkinId"),I("EffectSkinId"));
                return code!=LocalCitySkinStore.Ok?Ack(frame.ApiId,code):[..Info(character,LocalSkinCategories.Castle),..Ack(frame.ApiId,1)];
            }
            case "ApiChangeCastleBatchEfxReq":
            {
                var code=store.ChangeCastleBatch(character,I("CastleSkinId"),I("GeneralEfxSkinId"),I("TeleportEfxSkinId"));
                return code!=LocalCitySkinStore.Ok?Ack(frame.ApiId,code):[..Info(character,LocalSkinCategories.Castle),..Ack(frame.ApiId,1)];
            }
            case "ApiUserSpacePhotoWallAuthReq":
            {
                var level=I("AuthLevel");
                if(level is <0 or >10)return Ack(frame.ApiId,LocalCitySkinStore.BadParam);
                store.SetPhotoAuth(character,level);return Ack(frame.ApiId,1);
            }
            case "ApiUserSpaceQueryPhotoReq":
            {
                var target=f.TryGetValue("PlayerId",out var p) && p is not null?Convert.ToInt64(p,CultureInfo.InvariantCulture):1_000_000+character;
                var who=target>1_000_000?target-1_000_000:character;
                var (name,avatar)=player(who);
                return protocol.Frame("ApiUserSpaceQueryPhotoAck",new Dictionary<string,object?>{["Name"]=name,["Avatar"]=avatar,["AllianceName"]="",
                    ["AuthLevel"]=store.PhotoAuth(who),["PhotoCount"]=0,["Photos"]=Array.Empty<object>()});
            }
            case "ApiUserSpaceUploadPhotoReq":
                return Ack(frame.ApiId,f.GetValueOrDefault("Url") is string url && url.Length==0?1:LocalCitySkinRest.PhotoForbidden);
            default:
                return Ack(frame.ApiId,LocalCitySkinRest.PhotoForbidden);
        }
    }
}
