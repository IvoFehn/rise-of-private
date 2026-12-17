using System.Text.Json;
using System.Text.RegularExpressions;
using Npgsql;
using Rok.Persistence;
using Rok.PowerV131;
using Rok.ProtocolInputs;

// Real-database component checks for local-avatars-v1 (docs/local-rules/items.md, "Avatar und Avatarrahmen") on an owned
// disposable rok_dgwt_* clone (scripts/Test-LocalAvatars.ps1). Every reply is encoded and decoded with the original protocol
// schema. Character 1 receives the marked test items of -FixtureItems buffs (frame item 2001, avatar item 237) plus the
// timed frame item 2247. No client, no socket.
public static class LocalAvatarComponentChecks
{
    private const string ProtectedParent="rok_dgwt_7ef75904134f4c14a5c74f689ded7ef3";
    private static int _passed;
    private static void Check(bool ok,string name)
    {
        if(!ok)throw new InvalidOperationException("AVATAR_CHECK_FAILED "+name);
        _passed++;Console.WriteLine("AVATAR_CHECK_OK "+name);
    }
    private sealed class ManualTime:TimeProvider
    {
        public DateTimeOffset Now=DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow()=>Now;
    }
    private sealed record Decoded(string Name,IReadOnlyDictionary<string,object?> Fields);
    // AvatarHandler proto 24 AvatarStringIsJson (client patterns).
    private static readonly Regex ClientJson=new("^\\{\"avatar\":\"[^\"]+\",\"avatarFrame\":\"[^\"]+\"\\}$");

    public static void Run(string cloneReceipt)
    {
        var connection=Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION")??throw new InvalidDataException("Explicit clone connection required");
        var cfg=new NpgsqlConnectionStringBuilder(connection);
        using(var receipt=JsonDocument.Parse(File.ReadAllBytes(cloneReceipt)))
        {
            var r=receipt.RootElement;
            if(r.GetProperty("purpose").GetString()!="native-feature" || !r.GetProperty("cloneVerified").GetBoolean() ||
               cfg.Database!=r.GetProperty("database").GetString() || cfg.Database==ProtectedParent || cfg.Host!="127.0.0.1")
                throw new InvalidDataException("Matching owned disposable clone required");
        }
        var configPath=Environment.GetEnvironmentVariable("ROK_LOCAL_GAME_RULES")??throw new InvalidDataException("ROK_LOCAL_GAME_RULES required");
        var settings=LocalItemUseSettings.Load(configPath)??throw new InvalidDataException("itemUse must be enabled in the checked config");
        var skinSettings=LocalCitySkinSettings.Load(configPath)??throw new InvalidDataException("citySkins must be enabled in the checked config");
        var avatarSettings=LocalAvatarSettings.Load(configPath)??throw new InvalidDataException("avatars must be enabled in the checked config");

        // ---- original inputs and stores as the host composes them
        var input=VerifiedNativeProtocolInput.Load(Environment.GetEnvironmentVariable("ROK_PROTOCOL_SCHEMA_PATH")!,
            Environment.GetEnvironmentVariable("ROK_PROTOCOL_RECOVERY_OBSERVATION")!,Environment.GetEnvironmentVariable("ROK_RETAINED_CLIENT_ROOT")!);
        var recovered=new RecoveredNativeRules(VerifiedNativeRuleInput.Load(input,Environment.GetEnvironmentVariable("ROK_RETAINED_CLIENT_ROOT")!,
            Environment.GetEnvironmentVariable("ROK_CONSTRUCTION_CATALOG")!,Environment.GetEnvironmentVariable("ROK_GAME_RULES_PATH")!,
            Environment.GetEnvironmentVariable("ROK_BUILDING_RULES_PATH")!),
            Environment.GetEnvironmentVariable("ROK_ORDINARY_MILITARY_UPGRADE_RULES") is { } military?File.ReadAllBytes(military):null);
        var root=Environment.GetEnvironmentVariable("ROK_LANDING_ROOT")!;var test=Environment.GetEnvironmentVariable("ROK_RETAINED_TEST_ROOT")!;
        var itemCatalog=Path.Combine(root,"data/native-hero-experience-catalog-20260927/tables.json");
        var heroCatalog=Path.Combine(root,"data/native-power-catalog-20260927/tables.json");
        var retained=VerifiedRestoredDocuments.Load(Path.Combine(test,"features/scout-exploration/20261002T094651681779Z-source/after-sql.json"));
        var itemCodec=Rok.Inventory.NativeItemDocumentCodec.FromRecoveredSchema(input,itemCatalog,retained);
        var ddl=Environment.GetEnvironmentVariable("ROK_TRAINING_COUNT_DDL");var expression=Environment.GetEnvironmentVariable("ROK_TRAINING_COUNT_EXPRESSION");
        var countHistory=ddl is null || expression is null?null:VerifiedNativeTrainingCountHistoryAdmission.FromCoordinatorPins(ddl,expression);
        var speedups=NativeBuildingSpeedups.FromConfiguration(Environment.GetEnvironmentVariable("ROK_RECOVERY_RULE_EXTENSIONS"),itemCodec,retained,itemCatalog,
            recovered.CityUpgrades,recovered.Input,countHistory)??throw new InvalidDataException("Configured inventory continuation required");
        var heroCodec=NativeHeroDocumentCodec.FromRecoveredSchema(input,heroCatalog,retained);
        using(var progression=new Rok.Progression.NativeHeroXpTransactionStore(connection,heroCodec,itemCodec,itemCatalog))
        {progression.AdmitRetainedReadOnlyHistory(retained);progression.Initialize();progression.AdmitRetainedItemContinuation(speedups.Inventory);}
        var technique=NativeTechniqueResearch.FromConfiguration(Environment.GetEnvironmentVariable("ROK_RECOVERY_RULE_EXTENSIONS"),recovered.Input)
            ??throw new InvalidDataException("Research technique rules required");
        var power=NativePowerStore.FromRecoveredOriginalInputs(connection,heroCatalog,Environment.GetEnvironmentVariable("ROK_BUILDING_RULES_PATH")!,recovered,technique);
        var commanderRules=new LocalCommanderRules(recovered.Input,LocalGameRules.Current?.Commanders??throw new InvalidDataException("commanders section required"));
        power.Commanders=commanderRules;
        LocalCommanderStore.InitializeSchema(connection);
        power.Initialize([(1L,1L),(2L,2L)]);
        using var commanders=new LocalCommanderStore(connection,commanderRules,speedups,heroCodec,power);
        var protocol=new VersionedProtocolAdapter(input);
        var mailRules=LocalMailRules.Load(configPath)??throw new InvalidDataException("mail section required");
        using var mail=new LocalMailStore(connection,mailRules,LocalMailCatalogue.Load(Environment.GetEnvironmentVariable("ROK_CONSTRUCTION_CATALOG")!),protocol.Encode,speedups.Inventory);

        var rules=new LocalItemUseRules(recovered.Input);
        using var rewards=new LocalRewardGranter(connection,rules.Items.ContainsKey,speedups.Inventory);
        var renameGems=recovered.Input.Table("gdconst_const").Where(r=>r["Key"].GetString()=="ITM_Change_Name_Gem").Select(r=>r["Value"].GetInt64()).Single();
        var store=new LocalItemUseStore(settings,rules,rewards,renameGems);
        var time=new ManualTime();
        var skins=new LocalCitySkinStore(connection,skinSettings,new LocalCitySkinRules(recovered.Input,avatars:true),time);
        var avatarRules=new LocalAvatarRules(recovered.Input);
        var avatars=new LocalAvatarStore(connection,avatarSettings,avatarRules,skins,time);
        LocalCitySkinStore.Current=skins;LocalAvatarStore.Current=avatars;LocalAvatar.Resolver=avatars.Effective;
        var wire=new LocalItemUseWire(protocol,store);
        var avatarWire=new LocalAvatarWire(protocol,avatars);

        using var db=new NpgsqlConnection(connection);db.Open();
        object? Sql(string sql,params object[] args){using var c=new NpgsqlCommand(sql,db);foreach(var a in args)c.Parameters.AddWithValue(a);var v=c.ExecuteScalar();return v is DBNull?null:v;}
        long Item(int id)=>Sql("SELECT item_count FROM native_item_state WHERE character_id=1 AND item_id=$1",id) as long? ?? 0;
        int Civ(long character)=>Convert.ToInt32(Sql("SELECT civilization FROM characters WHERE id=$1",character),System.Globalization.CultureInfo.InvariantCulture);
        VersionedProtocolAdapter.GatewayFrame Req(string api,Dictionary<string,object?> fields)
        {
            var bytes=protocol.Frame(api,fields);
            if(!protocol.TryDecodeFrame(bytes,out var frame,out _) || frame is null)throw new InvalidDataException("Request did not round-trip");
            return frame with{Fields=frame.Fields??new Dictionary<string,object?>()};
        }
        List<Decoded> Decode(byte[] bytes)
        {
            var list=new List<Decoded>();
            for(var offset=0;offset<bytes.Length;)
            {
                if(!protocol.TryDecodeFrame(bytes.AsSpan(offset),out var frame,out var used) || frame is null || used<=0)throw new InvalidDataException("Undecodable frame");
                list.Add(new(frame.ApiName??"",frame.Fields??new Dictionary<string,object?>()));offset+=used;
            }
            return list;
        }
        static long N(object? v)=>Convert.ToInt64(v,System.Globalization.CultureInfo.InvariantCulture);
        static List<IReadOnlyDictionary<string,object?>> List(IReadOnlyDictionary<string,object?> f,string k)=>
            f.GetValueOrDefault(k) is System.Collections.IEnumerable e?e.Cast<IReadOnlyDictionary<string,object?>>().ToList():[];
        string Names(byte[] bytes)=>string.Join(",",Decode(bytes).Select(d=>d.Name));
        int Code(byte[] bytes)=>(int)N(Decode(bytes).Last(d=>d.Name=="ApiCommAck").Fields["Code"]);
        LocalItemUseWire.ItemAction Use(int id)=>wire.Execute(Req("ApiUseItemReq",new(){["Id"]=id,["Cnt"]=1L}),1,1);
        byte[] ReAvatar(string avatar,bool gm=false)=>avatarWire.Reply(Req("ApiReAvatarReq",gm?new(){["Avatar"]=avatar,["ByGM"]=true}:new(){["Avatar"]=avatar}),1);
        void InventoryProof(string label)
        {
            using var tx=db.BeginTransaction();speedups.Inventory.Verify(db,tx,1,1);tx.Rollback();
            Check(true,label+": inventory journal verifies (every item change bound to its booking)");
        }
        string Url(string stem)=>avatarRules.Avatars[stem].Url;
        string FrameUrl(string stem)=>avatarRules.Frames[stem].Url;
        var civ1=LocalAvatar.ForCivilization(Civ(1));var civ2=LocalAvatar.ForCivilization(Civ(2));

        // ---- 1. original tables
        var sr=skins.Rules;
        Check(avatarRules.Avatars.Count==67 && avatarRules.Frames.Count==244 && avatarRules.DefaultFrame=="http://imimg.lilithcdn.com/roc/img_ProfileBg220x220_a.png" &&
              avatarRules.Avatars.Values.Count(a=>a.NeedUnlock)==28 && avatarRules.Frames.Values.Count(f=>f.NeedUnlock)==243,
            $"avatar_player {avatarRules.Avatars.Count} avatars (28 NeedUnlock), avatar_avatarFrame Enable 1: {avatarRules.Frames.Count} frames (243 NeedUnlock), default frame img_ProfileBg220x220_a");
        Check(sr.Avatars && sr.CategoryOf(2001)=="avatarframe" && sr.CategoryOf(1009)=="avatar" && !sr.Wearable(2001) && !sr.Wearable(1009) && sr.Wearable(313) &&
              sr.Items[2001] is {SkinId:2001,Seconds:-1,Apply:false} && sr.Items[2247] is {SkinId:2246,Seconds:259200,Apply:false} && sr.Items[237] is {SkinId:1009,Seconds:-1,Apply:false} &&
              sr.Skins.Values.Count(s=>s.Category=="avatarframe")==243 && sr.Skins.Values.Count(s=>s.Category=="avatar")==28 && !sr.Items.ContainsKey(2019),
            $"skin rules with avatar collections: 243 frames (skin_Avatarframe), 28 avatars (skin_Skin), {sr.Items.Count(i=>!sr.Wearable(i.Value.SkinId))} unlock items, OpType 10 (2019) excluded");
        var plainRules=new LocalCitySkinRules(recovered.Input);
        Check(!plainRules.Avatars && !plainRules.Items.ContainsKey(2001) && !plainRules.Skins.ContainsKey(2001) && plainRules.Items.Count==sr.Items.Count(i=>sr.Wearable(i.Value.SkinId)),
            "without local-avatars-v1 the city skin rules are unchanged (no avatar/frame items)");

        // ---- 2. defaults before any choice
        Check(avatars.Stored(1) is null && avatars.Effective(1)==civ1 && LocalAvatar.Of(1,"1")==civ1 && avatars.Effective(2)==civ2,
            "no choice: civilization default URL (local-avatar-v1) for characters 1 and 2");
        var instruction=Decode(avatarWire.Reply(Req("ApiGetSkinInstructionUrlReq",new(){["SkinIds"]=new[]{2001,1009}}),1)).Single();
        Check(instruction.Name=="ApiGetSkinInstructionUrlAck" && List(instruction.Fields,"Urls").Count==0,"ApiGetSkinInstructionUrlReq (profile avatar page): Ack with empty Urls");

        // ---- 3. free avatar + default frame
        var free=LocalAvatar.Json(Url("img_player_head05"),avatarRules.DefaultFrame);
        var r1=ReAvatar(free);
        Check(Names(r1)=="ApiCommAck" && Code(r1)==1 && avatars.Stored(1)==free && avatars.Effective(1)==free && ClientJson.IsMatch(free),
            "ApiReAvatarReq free avatar img_player_head05 + default frame: CommAck 1, stored as client JSON");
        var frameFirst="{\"avatarFrame\":\""+avatarRules.DefaultFrame+"\",\"avatar\":\""+Url("img_player_head03")+"\"}";
        Check(Code(ReAvatar(frameFirst))==1 && avatars.Stored(1)==LocalAvatar.Json(Url("img_player_head03"),avatarRules.DefaultFrame),"frame-first key order accepted, stored avatar first");
        Check(Code(ReAvatar(Url("img_player_head05")))==1 && avatars.Stored(1)==free,"plain URL accepted (default frame)");

        // ---- 4. refusals
        var lockedFrame=LocalAvatar.Json(Url("img_player_head05"),FrameUrl("img_AvatarFrame_1"));
        Check(Code(ReAvatar(lockedFrame))==13840 && Code(ReAvatar(LocalAvatar.Json(Url("img_player_head_Ryu_1"),"null")))==13840 && avatars.Stored(1)==free,
            "locked frame 2001 / locked avatar 1009: 13840, choice unchanged");
        Check(Code(ReAvatar("http://example.invalid/x.png"))==4 && Code(ReAvatar("1"))==4 && Code(ReAvatar(""))==4 &&
              Code(ReAvatar(LocalAvatar.Json(Url("img_player_head05"),"null")))==4 && Code(ReAvatar(LocalAvatar.Json(Url("img_player_head05"),"http://imimg.lilithcdn.com/roc/img_AvatarFrame_x.png")))==4 &&
              Code(ReAvatar(free,gm:true))==8 && avatars.Stored(1)==free,
            "unknown/custom URL, \"1\", empty, \"null\" frame on a plain avatar, unknown frame: 4; ByGM: 8");

        // ---- 5. unlock frame 2001 by item (bag -> ApiUseItemReq)
        var granted=commanders.GrantTestItems(1,1,"avatar-check-items",MultiplayerFixture.ItemFixtureBuffs);
        var extra=commanders.GrantTestItems(1,1,"avatar-check-timed-frame",new SortedDictionary<int,long>{[2247]=1});
        Check(granted.ItemEventId>0 && extra.ItemEventId>0 && Item(2001)>=1 && Item(237)>=1 && Item(2247)>=1,"test allocation -FixtureItems buffs (2001, 237) and 2247 granted");
        Check(wire.Handles(Req("ApiUseItemReq",new(){["Id"]=2001,["Cnt"]=1L})) && wire.Handles(Req("ApiUseItemReq",new(){["Id"]=237,["Cnt"]=1L})),"wire handles frame item 2001 and avatar item 237");
        var i2001=Item(2001);
        var u=Use(2001);var uf=Decode(u.After);
        var ui=List(uf[0].Fields,"Skins");
        Check(u.Denial is null && Names(u.After)=="ApiSkinsInfoNtf,ApiCommAck" && Code(u.After)==1 && Item(2001)==i2001-1 && uf[0].Fields["Category"] as string=="avatarframe" &&
              ui.Count==1 && N(ui[0]["Id"])==2001 && N(ui[0]["Duration"])==-1 && ui[0]["IsOn"] is false,
            "2001 used: item -1, SkinsInfoNtf{avatarframe, [2001 permanent, IsOn false]}, CommAck 1");
        Check(skins.EquippedAll(1).Count==0 || !skins.EquippedAll(1).ContainsKey("avatarframe"),"frame is owned, never 'on' (no castle field, no buff)");
        Check(Code(Use(2001).Denial!) is 8 or 121,"2001 again (permanent owned / none left): refused without booking");
        var applied=wire.Skins(Req("ApiSkinApplyReq",new(){["SkinId"]=2001}),1);
        var off=wire.Skins(Req("ApiSkinOffReq",new(){["Category"]="avatarframe"}),1);
        Check(Code(applied)==8 && Code(off)==8,"ApiSkinApplyReq 2001 / ApiSkinOffReq avatarframe: 8 (choice is ApiReAvatarReq)");
        var withFrame=LocalAvatar.Json(Url("img_player_head05"),FrameUrl("img_AvatarFrame_1"));
        Check(Code(ReAvatar(withFrame))==1 && avatars.Effective(1)==withFrame,"ApiReAvatarReq with the unlocked frame 2001: CommAck 1, effective JSON carries img_AvatarFrame_1");

        // ---- 6. unlock avatar 1009 (own frame)
        var u237=Use(237);var u237f=Decode(u237.After);
        Check(Code(u237.After)==1 && u237f[0].Fields["Category"] as string=="avatar" && List(u237f[0].Fields,"Skins").Single() is var s1009 && N(s1009["Id"])==1009 && N(s1009["Duration"])==-1,
            "237 used: SkinsInfoNtf{avatar, [1009 permanent]} (AutoSkin LastTime 0 = permanent, own rule)");
        var ryu=LocalAvatar.Json(Url("img_player_head_Ryu_1"),"null");
        Check(Code(ReAvatar(LocalAvatar.Json(Url("img_player_head_Ryu_1"),FrameUrl("img_AvatarFrame_1"))))==4 && Code(ReAvatar(ryu))==1 && avatars.Effective(1)==ryu,
            "avatar with own frame (WithFrame 1): frame must be \"null\" (else 4); Ryu_1 + null stored");

        // ---- 7. what other players see
        var lgimUser=new LgimUser(1,"A",1,0,"","",Civ(1));
        Check(lgimUser.Avatar==Url("img_player_head_Ryu_1") && lgimUser.AvatarFrame=="null" && new LgimUser(2,"B",1,0,"","",Civ(2)) is {Avatar:var a2,AvatarFrame:null} && a2==civ2,
            "LGIM user detail: snapInfo.avatar_url = chosen avatar, avatar_frame_url \"null\" (own frame); character 2 civ default without frame");
        using(var sender=JsonDocument.Parse(LocalMailStore.SenderInfoJson(mail.Character(1)!,"",0)))
            Check(sender.RootElement.GetProperty("Avatar").GetString()==ryu,"mail SenderInfo.Avatar = chosen avatar JSON (new mails)");
        var basic=new LocalAllianceWire(protocol,null!).Basic(new LocalAlliancePlayer(1,1,"A",Civ(1),1,10,1,0,"",""));
        Check(basic["Avatar"] as string==ryu,"alliance member PlayerBasic.Avatar = chosen avatar JSON");
        var rank=new LocalRankingWire(protocol,null!).Item(new LocalRankEntry(1_000_001,5,1,new LocalRankPlayer(1,"A",1,10,5,0,"","",0,0,0,0,0),null),"power");
        Check(protocol.DecodePayload("RankDataPlayer",(byte[])rank["Value"]!)["Avatar"] as string==ryu,"ranking RankDataPlayer.Avatar = chosen avatar JSON");
        var login=protocol.Frame("ApiLoginAck",new Dictionary<string,object?>{["PlayerId"]=1_000_001L,["ServerId"]=1,["AllianceId"]=0L,["OpenTime"]=0L,["Name"]="A",["Power"]=1L,["Avatar"]="1",
            ["ChatEnv"]="{}",["Civilization"]=1,["RegionId"]=1,["ChatToken"]="",["ChatBiz"]="",["Schema"]=0,["RegisterTime"]=0L,["RechargeSum"]=0d,["LastLogin"]=0L});
        var own=protocol.Frame("ApiPlayerInfoAck",new Dictionary<string,object?>{["Player"]=new Dictionary<string,object?>{["PlayerId"]=1_000_001L,["Name"]="A",["Avatar"]="1",["ServerId"]=1,["Power"]=1L}});
        var foreign=protocol.Frame("ApiPlayerInfoAck",new Dictionary<string,object?>{["Player"]=new Dictionary<string,object?>{["PlayerId"]=1_000_002L,["Name"]="B",["Avatar"]="1",["ServerId"]=1,["Power"]=1L}});
        var patched=Decode(avatarWire.Prepare(login.Concat(own).Concat(foreign).ToArray(),1));
        Check(patched.Count==3 && patched[0].Fields["Avatar"] as string==ryu && ((IReadOnlyDictionary<string,object?>)patched[1].Fields["Player"]!)["Avatar"] as string==ryu &&
              ((IReadOnlyDictionary<string,object?>)patched[2].Fields["Player"]!)["Avatar"] as string==civ2 && patched[0].Fields["Name"] as string=="A",
            "LoginAck.Avatar and own PlayerInfoAck.Player.Avatar = chosen avatar; foreign profile (character 2) = its civilization default");

        // ---- 8. timed frame 2247 (frame 2246, 3 days) and expiry
        var timedStem=avatarRules.Frames.Single(f=>f.Value.SkinId==2246).Key;
        var t=Use(2247);
        Check(Code(t.After)==1 && skins.Owned(1).Single(s=>s.SkinId==2246).DurationSeconds==259200,"2247 used: frame 2246 owned for 3 days");
        var timedChoice=LocalAvatar.Json(Url("img_player_head05"),FrameUrl(timedStem));
        Check(Code(ReAvatar(timedChoice))==1 && avatars.Effective(1)==timedChoice,"timed frame chosen");
        time.Now=time.Now.AddDays(4);
        Check(avatars.Stored(1)==timedChoice && avatars.Effective(1)==LocalAvatar.Json(Url("img_player_head05"),avatarRules.DefaultFrame),
            "after 4 days: frame 2246 expired -> every viewer gets the default frame (stored choice unchanged)");
        Check(Code(ReAvatar(timedChoice))==13840,"expired frame can no longer be chosen: 13840");
        time.Now=time.Now.AddDays(-4);

        // ---- 9. favourites (SkinHandler proto 192 / SkinsListAck.SystemAvatarFavs)
        var fav=avatarWire.Reply(Req("ApiSystemAvatarFavoriteReq",new(){["Url"]=Url("img_player_head05")}),1);
        var list=Decode(wire.Skins(Req("ApiSkinsListReq",new()),1)).Single();
        var favs=List(list.Fields,"SystemAvatarFavs");
        var owned=List(list.Fields,"Skins").Select(x=>N(x["Id"])).ToHashSet();
        Check(Code(fav)==1 && favs.Count==1 && favs[0]["Url"] as string==Url("img_player_head05") && Math.Abs(N(favs[0]["FavTime"])-time.Now.ToUnixTimeSeconds())<=5 &&
              owned.SetEquals([2001L,1009L,2246L]),
            "favourite avatar: CommAck 1; SkinsListAck lists SystemAvatarFavs {Url, FavTime s} and the owned avatar/frames (2001, 1009, 2246)");
        var unfav=avatarWire.Reply(Req("ApiSystemAvatarFavoriteReq",new(){["Url"]=Url("img_player_head05"),["Cancel"]=true}),1);
        Check(Code(unfav)==1 && avatars.Favorites(1).Length==0 && Code(avatarWire.Reply(Req("ApiSystemAvatarFavoriteReq",new(){["Url"]="http://example.invalid/a.png"}),1))==4,
            "favourite cancelled; unknown URL: 4");

        // ---- 9b. local-city-skins-v3: skin mall, favourites, hero skins, castle effects, photo wall
        {
            var rw=new LocalCitySkinRestWire(protocol,skins);
            byte[] R(string api,Dictionary<string,object?> f)=>rw.Reply(Req(api,f),1);
            Check(LocalCitySkinRest.Handles(Req("ApiSkinMallBuyReq",new(){["Id"]=1})) && LocalCitySkinRest.Handles(Req("ApiUserSpaceQueryPhotoReq",new(){["GsId"]=1,["PlayerId"]=1_000_001L})),
                "skin rest wire handles 8713 and 9453 (citySkins + avatars)");
            Check(sr.CategoryOf(100201)=="heroskin" && sr.HeroOfSkin[100201]==148 && sr.Items[100201] is {SkinId:100201,Apply:false} &&
                  sr.CategoryOf(100100)=="extracastleeffect" && sr.BindOf[100100]==413 && !sr.Wearable(100201),
                "skin_HeroSkin / skin_CastleExtraVfx loaded as collections (unlock items 100201, 100100; bound to hero 148 / castle 413)");
            var shop=Decode(R("ApiSkinMallShopReq",new())).Single();
            var goods=List(shop.Fields,"Items");
            Check(shop.Name=="ApiSkinMallShopAck" && goods.Count>0 && goods.All(g=>N(g["TabId"]) is 100 or 201 && N(g["Price"])==0 && N(g["BuyLimit"])==1 && N(g["HoldLimit"])==1 &&
                      List(g,"Sales").Count==1 && sr.Items.ContainsKey((int)N(g["SkinId"])) && sr.Skins.ContainsKey(sr.Items[(int)N(g["SkinId"])].SkinId)),
                "8711: "+goods.Count+" goods (castle tab 100 / nameplate tab 201), price 0, limits 1, one running sale, SkinId = item of an enabled skin");
            Check(goods.Count==340 && goods.All(g=>N(g["SkinId"])>0 && !LocalCitySkinRest.HotfixRemovedItems.Contains((int)N(g["SkinId"])) &&
                      !LocalCitySkinRest.HotfixRemovedSkins.Contains(sr.Items[(int)N(g["SkinId"])].SkinId)) &&
                  sr.Items.ContainsKey(1111) && sr.Items[1111].SkinId==445,
                "8711 offers only items/skins present after the client hotfix chf.dat (item 1111 / castle skin 445 dropped by CHF_items_items/CHF_skin_Castle): 340 goods");
            var first=goods.First(g=>(string?)g["Category"]=="castle" && N(g["HoldCount"])==0);var goodsId=(int)N(first["Id"]);var bought=sr.Items[(int)N(first["SkinId"])].SkinId;
            var buy=Decode(R("ApiSkinMallBuyReq",new(){["Id"]=goodsId,["Count"]=1L,["Sale"]=1}));
            Check(string.Join(",",buy.Select(b=>b.Name))=="ApiSkinMallUpdateNtf,ApiCommAck" && N(buy[1].Fields["Code"])==1 &&
                  skins.Owned(1).Any(o=>o.SkinId==bought && o.Permanent && !o.IsOn) && N(buy[0].Fields["HoldCount"])==1,
                "8713: castle skin "+bought+" unlocked permanently (not worn), SkinMallUpdateNtf(HoldCount 1) + CommAck 1, no SkinsInfoNtf{castle} (no EVENT_SKIN_PROJECT_CHANGE behind the shop)");
            var relist=Decode(wire.Skins(Req("ApiSkinsListReq",new()),1)).Single();
            Check(relist.Name=="ApiSkinsListAck" && List(relist.Fields,"Skins").Any(s=>N(s["Id"])==bought && s["IsOn"] is not true),
                "8700 after the purchase lists castle skin "+bought+" as owned, not worn (city decoration page reload)");
            Check(Code(R("ApiSkinMallBuyReq",new(){["Id"]=goodsId,["Count"]=1L,["Sale"]=1}))==8,"8713: owned goods again -> 8");
            var favFrames=Decode(R("ApiSkinSetFavoriteReq",new(){["SkinId"]=bought}));
            Check(favFrames.Last().Name=="ApiCommAck" && N(favFrames.Last().Fields["Code"])==1 && List(favFrames[0].Fields,"Skins").Single(s=>N(s["Id"])==bought)["FavoriteTime"] is { } ft && N(ft)>0,
                "8715: favourite stored, SkinInfo.FavoriteTime set");
            Check(Code(R("ApiSkinSetFavoriteReq",new(){["SkinId"]=bought,["Cancel"]=true}))==1 && Code(R("ApiSkinSetFavoriteReq",new(){["SkinId"]=327}))==13840,"8715: cancel 1, unowned 13840");
            Check(Code(R("ApiChangeCastleEffectReq",new(){["CastleSkinId"]=bought,["EffectSkinId"]=0}))==1 &&
                  Code(R("ApiChangeCastleEffectReq",new(){["CastleSkinId"]=413,["EffectSkinId"]=100100}))==13840 &&
                  Code(R("ApiChangeCastleBatchEfxReq",new(){["CastleSkinId"]=bought,["GeneralEfxSkinId"]=0,["TeleportEfxSkinId"]=0}))==1,
                "8710/8717: own castle skin without effect 1; unowned castle skin/effect 13840");
            // Hero skin: an owned commander with a skin row, unlocked by its item.
            // Commander 148 composed from its sculptures as in New-TestDatabase -FixtureHeroSkin (positive path always exercised).
            if(!skins.OwnsHero(1,MultiplayerFixture.HeroSkinFixtureHero))
            {
                var piece=commanders.Rules.Pieces.Values.Where(p=>p.HeroId==MultiplayerFixture.HeroSkinFixtureHero && p.FusionNum>0).OrderBy(p=>p.Id).First();
                commanders.GrantTestItems(1,1,"avatar-check-hero-148-pieces",new SortedDictionary<int,long>{[piece.Id]=piece.FusionNum});
                commanders.Compose(1,1,"avatar-check-hero-148-compose",piece.Id);
            }
            var heroSkin=sr.HeroOfSkin.FirstOrDefault(p=>p.Value==MultiplayerFixture.HeroSkinFixtureHero && skins.OwnsHero(1,p.Value));
            Check(heroSkin.Key==MultiplayerFixture.HeroSkinFixtureItem,"commander 148 owned for the hero-skin path (skin "+heroSkin.Key+")");
            if(heroSkin.Key>0)
            {
                commanders.GrantTestItems(1,1,"avatar-check-hero-skin",new SortedDictionary<int,long>{[heroSkin.Key]=1});
                Check(Code(Use(heroSkin.Key).After)==1 && skins.Owned(1).Any(o=>o.SkinId==heroSkin.Key && !o.IsOn),"hero skin item "+heroSkin.Key+" unlocks without wearing");
                var apply=Decode(R("ApiSkinHeroApplyReq",new(){["HeroId"]=heroSkin.Value,["SkinId"]=new object[]{heroSkin.Key}}));
                Check(apply.Last().Name=="ApiCommAck" && N(apply.Last().Fields["Code"])==1 && List(apply[0].Fields,"Skins").Single(s=>N(s["Id"])==heroSkin.Key)["IsOn"] is true,
                    "8716: hero skin worn by commander "+heroSkin.Value+" (SkinsInfoNtf heroskin IsOn)");
                Check(Code(R("ApiSkinHeroApplyReq",new(){["HeroId"]=heroSkin.Value,["SkinId"]=Array.Empty<object>()}))==1 && !skins.Owned(1).Single(o=>o.SkinId==heroSkin.Key).IsOn,"8716: empty list = default look");
            }
            else Console.WriteLine("note: character 1 owns no commander with a hero skin row (148/140/575/6); positive 8716 path not exercised");
            Check(Code(R("ApiSkinHeroApplyReq",new(){["HeroId"]=99999,["SkinId"]=new object[]{100201}}))==155,"8716: unknown commander -> 155");
            // local-profile-rest-v1: typed acks the client senders wait for (instead of the idle CommAck).
            Check(Decode(LocalProfileRest.Reply(protocol,Req("ApiVersionReq",new()))).Single() is {Name:"ApiVersionAck"} va && List(va.Fields,"List").Single()["V"] as string==LocalProfileRest.Revision &&
                  Decode(LocalProfileRest.Reply(protocol,Req("ApiCityDesignSearchReq",new(){["Keyword"]=""}))).Single().Name=="ApiCityDesignSearchAck" &&
                  Decode(LocalProfileRest.Reply(protocol,Req("ApiGenerateHeroSnapshotReq",new(){["Id"]=148}))).Single().Name=="ApiGenerateHeroSnapshotAck" &&
                  Decode(LocalProfileRest.Reply(protocol,Req("ApiShareCastleReq",new(){["GsId"]=1,["PlayerId"]=1_000_001L}))).Single().Name=="ApiShareCastleAck" &&
                  Decode(LocalProfileRest.Reply(protocol,Req("ApiSharePlayerDefinedCastleReq",new(){["GsId"]=1,["PlayerId"]=1_000_001L,["Data"]=Array.Empty<byte>(),["Index"]=1,["Overwrite"]=false}))).Single().Name=="ApiSharePlayerDefinedCastleAck",
                "2201/8319/8341/2154/2156: typed acks VersionAck, CityDesignSearchAck, GenerateHeroSnapshotAck, ShareCastleAck, SharePlayerDefinedCastleAck");
            // core-100: both share acks are ShareCastleAck{Url required}; the client passes Url to ShareHelper.ShareCity.
            Check(Decode(LocalProfileRest.Reply(protocol,Req("ApiShareCastleReq",new(){["GsId"]=1,["PlayerId"]=1_000_001L}))).Single().Fields.TryGetValue("Url",out var shareUrl) && shareUrl as string=="" &&
                  Decode(LocalProfileRest.Reply(protocol,Req("ApiSharePlayerDefinedCastleReq",new(){["GsId"]=1,["PlayerId"]=1_000_001L,["Data"]=Array.Empty<byte>(),["Index"]=1,["Overwrite"]=false}))).Single().Fields.TryGetValue("Url",out var layoutUrl) && layoutUrl as string=="",
                "2154/2156: ShareCastleAck carries the required Url (empty, no share link service)");
            // local-commander-space-v1 (profile commanders 9400/9401/9402), commander 148 of the hero-skin path.
            {
                var spacePower=1_000_000L;
                var space=new LocalCommanderSpace(connection,name=>recovered.Input.Table(name)){Power=(_,_)=>spacePower};
                byte[] S(string api,Dictionary<string,object?> f)=>space.Reply(protocol,Req(api,f),1);
                static IReadOnlyDictionary<string,object?> Dd(object? v)=>(IReadOnlyDictionary<string,object?>)v!;
                var q0=Decode(S("ApiUserSpaceQueryAppointmentReq",new(){["GsId"]=1,["PlayerId"]=1_000_001L})).Single();
                var slots0=List(q0.Fields,"Slots");
                Check(q0.Name=="ApiUserSpaceQueryAppointmentAck" && slots0.Count==7 && slots0.Count(s=>N(s["SlotState"])>0)==3 && N(q0.Fields["HeroCount"])>=1,
                    "9402: 7 slots, power 1,000,000 opens slots 1-3 (UnlockPower 80k/200k/500k), commanders counted");
                Check(Code(S("ApiUserSpaceAppointmentHeroReq",new(){["Slot"]=4,["HeroId"]=148}))==LocalCommanderSpace.Forbidden &&
                      Code(S("ApiUserSpaceAppointmentHeroReq",new(){["Slot"]=1,["HeroId"]=99999}))==155,"9400: locked slot 8, unknown commander 155");
                var appBytes=S("ApiUserSpaceAppointmentHeroReq",new(){["Slot"]=1,["HeroId"]=148});var app=Decode(appBytes);
                Check(app.Select(a=>a.Name).SequenceEqual(new[]{"ApiBuffNtf","ApiCommAck"}) && Code(appBytes)==1 && app[0].Fields["Key"] as string=="hero_space" &&
                      List(Dd(app[0].Fields["Buff"]),"Nodes").Select(n=>N(n["Type"])).Order().SequenceEqual([10016L,12000L]),"9400: commander 148 in slot 1 -> hero_space bonuses 10016/12000 (+5 %)");
                var q1=Decode(S("ApiUserSpaceQueryAppointmentReq",new(){["GsId"]=1,["PlayerId"]=1_000_001L})).Single();
                var hero=Dd(List(q1.Fields,"Slots").Single(s=>N(s["Slot"])==1)["Hero"]);
                Check(N(hero["HeroId"])==148 && N(hero["Level"])>=1 && hero["TalentInfo"] is not null,"9402: slot 1 shows commander 148 (level, talent page)");
                S("ApiUserSpaceAppointmentHeroReq",new(){["Slot"]=2,["HeroId"]=148});
                var moved=List(Decode(S("ApiUserSpaceQueryAppointmentReq",new(){["GsId"]=1,["PlayerId"]=1_000_001L})).Single().Fields,"Slots");
                Check(!moved.Single(s=>N(s["Slot"])==1).ContainsKey("Hero") || moved.Single(s=>N(s["Slot"])==1)["Hero"] is null,"9400: appointing the same commander to slot 2 moves it");
                Check(Code(S("ApiUserSpaceAppointmentAuthReq",new(){["AuthLevel"]=1}))==1,"9401: visibility stored");
                var other=Decode(space.Reply(protocol,Req("ApiUserSpaceQueryAppointmentReq",new(){["GsId"]=1,["PlayerId"]=1_000_001L}),2)).Single();
                Check(List(other.Fields,"Slots").All(s=>!s.ContainsKey("Hero") || s["Hero"] is null) && N(other.Fields["AuthLevel"])==1,"9402 of another player with AuthLevel 1: commanders hidden");
                using(var bdb=new Npgsql.NpgsqlConnection(connection)){bdb.Open();
                    Check(space.BuffEntries(bdb,null,1).Single().BuffType==2000,"LocalBuffs source hero_space: slot 2 bonus 2000 (+5 % gathering)");
                    spacePower=0;Check(!space.BuffEntries(bdb,null,1).Any(),"Slot bonuses only while the slot is open (power below UnlockPower)");}
            }
            // Photo wall.
            Check(Code(R("ApiUserSpacePhotoWallAuthReq",new(){["AuthLevel"]=2}))==1,"9451: authority stored");
            var photo=Decode(R("ApiUserSpaceQueryPhotoReq",new(){["GsId"]=1,["PlayerId"]=1_000_001L})).Single();
            Check(photo.Name=="ApiUserSpaceQueryPhotoAck" && N(photo.Fields["AuthLevel"])==2 && N(photo.Fields["PhotoCount"])==0 && photo.Fields["Name"] is string nm && nm.Length>0,
                "9453: own wall with stored AuthLevel 2, no photos, name");
            Check(Code(R("ApiUserSpaceUploadPhotoReq",new(){["Slot"]=1,["Url"]=""}))==1 && Code(R("ApiUserSpaceUploadPhotoReq",new(){["Slot"]=1,["Url"]="http://x/y.png"}))==8 &&
                  Code(R("ApiUserSpaceLikePhotoReq",new(){["GsId"]=1,["PlayerId"]=1_000_002L,["slot"]=1}))==8,"9450 delete 1 / upload 8 (no image SDK), 9452 like 8 (no photos)");
        }

        // ---- 10. restart (new store instances) and the switch off
        Check(Code(ReAvatar(withFrame))==1,"frame 2001 chosen again before the restart");
        var skins2=new LocalCitySkinStore(connection,skinSettings,new LocalCitySkinRules(recovered.Input,avatars:true),time);
        var avatars2=new LocalAvatarStore(connection,avatarSettings,new LocalAvatarRules(recovered.Input),skins2,time);
        Check(avatars2.Stored(1)==withFrame && avatars2.Effective(1)==withFrame && skins2.Owned(1).Count(s=>s.Category is "avatar" or "avatarframe")==3,
            "restart: choice and unlocks reloaded from local_avatars / local_city_skins");
        Check(avatars2.Effective(2)==civ2 && avatars2.Stored(2) is null,"character 2 untouched");
        LocalAvatar.Resolver=null;
        Check(LocalAvatar.Of(1,"1")=="1" && LocalAvatar.Of(1,"")=="" && new LgimUser(1,"A",1,0,"","",Civ(1)).Avatar==civ1,"switch off (no resolver): previous values unchanged");
        LocalAvatar.Resolver=avatars.Effective;
        InventoryProof("end");
        Console.WriteLine("AVATAR_CHECKS_PASSED "+_passed);
    }
}
