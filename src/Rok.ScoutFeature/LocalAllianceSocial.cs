using System.Collections;
using System.Text.Json;
using Npgsql;

// Own rule local-alliance-v3 (docs/local-rules/alliance-social.md): alliance map markers, alliance shop with
// personal alliance credits, and the further social panels of the alliance window. Sub-section "social" of the
// "alliance" section of config/local-game-rules.json; absent or enabled=false = previous behaviour (the
// requests stay with the timeout safety net local-idle-requests-v2, no new tables).
public sealed record LocalAllianceSocialSettings(string Revision,bool Marks,int MarkCommentChars,bool Shop,int ShopLogLimit)
{
    public static LocalAllianceSocialSettings? Load(JsonElement alliance)
    {
        if(!alliance.TryGetProperty("social",out var s) || !s.GetProperty("enabled").GetBoolean())return null;
        var revision=s.TryGetProperty("revision",out var r)?r.GetString()??"":"local-alliance-v3";
        if(!System.Text.RegularExpressions.Regex.IsMatch(revision,"^local-alliance-v[0-9]{1,4}$"))throw new InvalidDataException("Alliance social revision must be local-alliance-v<n>");
        bool On(string name,out JsonElement section)=>s.TryGetProperty(name,out section) && section.GetProperty("enabled").GetBoolean();
        var marks=On("marks",out var m);var shop=On("shop",out var sh);var board=On("board",out var b);var schedule=On("schedule",out var sc);
        int Int(bool on,JsonElement section,string name,int fallback)=>on && section.TryGetProperty(name,out var v)?v.GetInt32():fallback;
        var comment=Int(marks,m,"maxCommentChars",100);var log=Int(shop,sh,"logLimit",50);
        var content=Int(board,b,"maxContentChars",2000);var page=Int(board,b,"pageLimit",20);
        var daily=Int(schedule,sc,"dailyMax",10);var name=Int(schedule,sc,"maxNameChars",60);var desc=Int(schedule,sc,"maxDescChars",500);
        if(comment is <1 or >500 || log is <1 or >500 || content is <1 or >10000 || page is <1 or >100 || daily is <1 or >100 || name is <1 or >200 || desc is <0 or >4000)
            throw new InvalidDataException("Alliance social limits out of range");
        var notes=s.TryGetProperty("maxNoteChars",out var nc)?nc.GetInt32():100;
        if(notes is <1 or >500)throw new InvalidDataException("Alliance note limit out of range");
        return new(revision,marks,comment,shop,log)
            {Board=board,BoardContentChars=content,BoardPageLimit=page,Schedule=schedule,ScheduleDailyMax=daily,ScheduleNameChars=name,ScheduleDescChars=desc,NoteChars=notes};
    }
    // Alliance bulletin board (SpCommentBoard 9500-9509, space type SpAs).
    public bool Board { get; init; }
    public int BoardContentChars { get; init; }=2000;
    public int BoardPageLimit { get; init; }=20;
    // Alliance calendar (AsSchedule 4101-4111).
    public bool Schedule { get; init; }
    public int ScheduleDailyMax { get; init; }=10;
    public int ScheduleNameChars { get; init; }=60;
    public int ScheduleDescChars { get; init; }=500;
    // Member notes (2302), officer rights (9915), application notification (2230/2231), honor selection (2195): always with the section.
    public int NoteChars { get; init; }=100;
}

// allianceshop_AllianceShop row (ZoneX "all"): Slot = .AsShopGoods.LabelType; stocking costs ExPrice of the alliance
// fund per good, buying costs BuyPrice personal alliance credits per good; one good = ItemNum items of ItemID.
public sealed record LocalAllianceShopGoods(int Id,int Slot,int ItemId,long ItemNum,int ExResType,long ExPrice,int BuyResType,long BuyPrice,int Limit);

public sealed class LocalAllianceSocialRules
{
    public LocalAllianceSocialSettings Settings { get; }
    public IReadOnlyDictionary<int,LocalAllianceShopGoods> Goods { get; }
    // allianceshop_Alliancesale: ItemID -> personal credits per item when recycled (AsRecycleReq).
    public IReadOnlyDictionary<int,long> Recycle { get; }
    public const int FundType=6; // .ResType Fund: alliance fund (warehouse) and personal alliance credits (player resource)
    // .AlMark values the alliance category accepts (AlMark1..AlMark33).
    public static bool IsMark(int mark)=>mark is >=1 and <=33;

    private LocalAllianceSocialRules(LocalAllianceSocialSettings settings,Func<string,IEnumerable<Dictionary<string,JsonElement>>> table)
    {
        Settings=settings;
        static int I(Dictionary<string,JsonElement> r,string c)=>r.TryGetValue(c,out var v) && v.ValueKind==JsonValueKind.Number?checked((int)v.GetInt64()):0;
        static long L(Dictionary<string,JsonElement> r,string c)=>r.TryGetValue(c,out var v) && v.ValueKind==JsonValueKind.Number?v.GetInt64():0;
        var goods=new Dictionary<int,LocalAllianceShopGoods>();var recycle=new Dictionary<int,long>();
        if(settings.Shop)
        {
            foreach(var r in table("allianceshop_AllianceShop"))
            {
                // Zone rows (weekly goods of single regions) are not offered (own rule: kingdom zone "all").
                if(!r.TryGetValue("ZoneX",out var zone) || zone.GetString()!="all")continue;
                var g=new LocalAllianceShopGoods(I(r,"ID"),I(r,"Slot"),I(r,"ItemID"),L(r,"ItemNum"),I(r,"ExResType"),L(r,"ExPrice"),I(r,"BuyResType"),L(r,"BuyPrice"),I(r,"Limit_Num"));
                if(g.Id<=0 || g.ItemId<=0 || g.ItemNum<=0 || g.ExPrice<=0 || g.BuyPrice<=0 || g.Slot is <1 or >5 || g.ExResType!=FundType || g.BuyResType!=FundType)
                    throw new InvalidDataException("Unexpected original alliance shop row "+g.Id);
                goods.Add(g.Id,g);
            }
            foreach(var r in table("allianceshop_Alliancesale"))
            {
                if(I(r,"SaleResType")!=FundType || L(r,"SalePrice")<=0)throw new InvalidDataException("Unexpected original alliance recycle row "+I(r,"ID"));
                recycle[I(r,"ItemID")]=L(r,"SalePrice");
            }
            if(goods.Count==0)throw new InvalidDataException("Original alliance shop goods absent");
        }
        Goods=goods;Recycle=recycle;
        // alliance_official_privilege_role: (Grade, Title) -> Role; alliance_official_privilege.CanCustom: roles the leader may change.
        Roles=table("alliance_official_privilege_role").ToDictionary(r=>(I(r,"Grade"),I(r,"Title")),r=>I(r,"Role"));
        CustomRoles=table("alliance_official_privilege").Where(r=>I(r,"CanCustom")==1).Select(r=>I(r,"Role")).ToHashSet();
        if(!Roles.ContainsKey((6,0)) || !Roles.ContainsKey((4,0)) || CustomRoles.Contains(Roles[(6,0)]))throw new InvalidDataException("Unexpected original alliance privilege roles");
    }
    public IReadOnlyDictionary<(int Grade,int Title),int> Roles { get; }
    public IReadOnlySet<int> CustomRoles { get; }
    // Role of a member: leader (6,0), R4 (4,0) and titled officers (4,1..12); R1-R3 have none.
    public int? Role(int grade,int title)=>Roles.TryGetValue((grade,grade==6?0:title),out var role)?role:null;
    public static LocalAllianceSocialRules FromTables(Func<string,IEnumerable<Dictionary<string,JsonElement>>> table,LocalAllianceSocialSettings settings)=>new(settings,table);
}

public sealed record LocalAllianceMark(long Alliance,int Mark,int ServerId,double X,double Y,string Comment,long Character,string PlayerName,long Time,
    string MarkExt,(float X,float Y)[] Teleport,int MarkSkin,long UpdatedSeconds);
public sealed record LocalAllianceShopState(LocalAllianceShopGoods Goods,long Stock,long LastStockSeconds);
public sealed record LocalAllianceShopLog(long Character,string Name,int ItemId,long Num,long TimeSeconds);
public sealed record LocalAllianceShopTrade(int Code,long Credits=-1,long ItemEventId=0);

public sealed partial class LocalAllianceStore
{
    public const int CodeShopItemNotFound=1034,CodeFundLacking=402,CodeCantRecycle=9210;
    private LocalAllianceSocialRules Social=>Rules.Social??throw new InvalidOperationException("local-alliance-v3 social is off");

    private void InstallSocial(NpgsqlConnection db,NpgsqlTransaction tx)
    {
        if(Rules.Social is not {} social)return;
        InstallBoard(db,tx);InstallMembers(db,tx);
        if(social.Settings.Marks)Exec(db,tx,"""
            CREATE TABLE IF NOT EXISTS local_alliance_marks(
             alliance_id bigint NOT NULL REFERENCES local_alliances(id) ON DELETE CASCADE,mark integer NOT NULL CHECK(mark BETWEEN 1 AND 33),
             server_id integer NOT NULL,x double precision NOT NULL,y double precision NOT NULL,comment text NOT NULL,
             character_id bigint NOT NULL REFERENCES characters(id),mark_time bigint NOT NULL DEFAULT 0,mark_ext text NOT NULL DEFAULT '',
             teleport jsonb NOT NULL DEFAULT '[]',mark_skin integer NOT NULL DEFAULT 0,updated_ms bigint NOT NULL,rule_revision text NOT NULL,
             PRIMARY KEY(alliance_id,mark));
            """);
        if(social.Settings.Marks)Exec(db,tx,TroopMarkSql); // local-alliance-troop-marks-v1
        if(social.Settings.Shop)Exec(db,tx,"""
            CREATE TABLE IF NOT EXISTS local_alliance_shop_stock(
             alliance_id bigint NOT NULL REFERENCES local_alliances(id) ON DELETE CASCADE,goods_id integer NOT NULL,
             stock bigint NOT NULL CHECK(stock>=0),last_stock_ms bigint NOT NULL,PRIMARY KEY(alliance_id,goods_id));
            CREATE TABLE IF NOT EXISTS local_alliance_shop_log(
             id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,alliance_id bigint NOT NULL REFERENCES local_alliances(id) ON DELETE CASCADE,
             character_id bigint NOT NULL REFERENCES characters(id),kind integer NOT NULL CHECK(kind IN (1,2,3)),goods_id integer NOT NULL,
             item_id integer NOT NULL,num bigint NOT NULL CHECK(num>0),cost bigint NOT NULL,created_ms bigint NOT NULL,rule_revision text NOT NULL);
            CREATE INDEX IF NOT EXISTS local_alliance_shop_log_alliance ON local_alliance_shop_log(alliance_id,kind,id);
            """);
    }
    // Officer categories of alliance_official_privilege: only roles exist for grade 4 (R4 and titled officers)
    // and grade 6 (leader); R1-R3 have no role and no category (AllianceHandler.IsHavePrivilege).
    private static bool Officer(LocalAllianceMember m)=>m.Grade>=4;

    // ---------------- marks ----------------
    private static LocalAllianceMark[] Marks(NpgsqlConnection db,NpgsqlTransaction? tx,long alliance)
    {
        using var c=Cmd(db,tx,"""
            SELECT m.mark,m.server_id,m.x,m.y,m.comment,m.character_id,coalesce(c.name,''),m.mark_time,m.mark_ext,m.teleport::text,m.mark_skin,m.updated_ms
            FROM local_alliance_marks m LEFT JOIN characters c ON c.id=m.character_id WHERE m.alliance_id=$1 ORDER BY m.mark
            """,alliance);
        using var r=c.ExecuteReader();var list=new List<LocalAllianceMark>();
        while(r.Read())list.Add(new(alliance,r.GetInt32(0),r.GetInt32(1),r.GetDouble(2),r.GetDouble(3),r.GetString(4),r.GetInt64(5),r.GetString(6),r.GetInt64(7),r.GetString(8),
            JsonSerializer.Deserialize<float[][]>(r.GetString(9))!.Select(p=>(p[0],p[1])).ToArray(),r.GetInt32(10),r.GetInt64(11)/1000));
        return list.ToArray();
    }
    public LocalAllianceMark[] Marks(long alliance){using var db=_data.OpenConnection();return Marks(db,null,alliance);}

    // ApiAsSetMarkReq: R4/officers/leader set (or replace) the marker of one .AlMark slot of their alliance.
    public LocalAllianceResult SetMark(long account,long character,int serverId,double x,double y,string? comment,int mark,long time,string? ext,(float X,float Y)[] teleport,int skin)
        =>Mutate(account,character,(db,tx,now)=>
        {
            var social=Social;
            var member=Member(db,tx,character);
            if(member is null)return new LocalAllianceResult(LocalAllianceCodes.NoAlliance);
            if(!HasCategory(db,tx,member,CategoryInformation))return new(LocalAllianceCodes.NoPermission);
            comment??="";
            if(!double.IsFinite(x) || !double.IsFinite(y) || !LocalAllianceSocialRules.IsMark(mark) || comment.Length>social.Settings.MarkCommentChars || (ext?.Length??0)>4096 || teleport.Length>16)
                return new(LocalAllianceCodes.BadParam);
            Exec(db,tx,"""
                INSERT INTO local_alliance_marks(alliance_id,mark,server_id,x,y,comment,character_id,mark_time,mark_ext,teleport,mark_skin,updated_ms,rule_revision)
                VALUES($1,$2,$3,$4,$5,$6,$7,$8,$9,$10::jsonb,$11,$12,$13)
                ON CONFLICT(alliance_id,mark) DO UPDATE SET server_id=$3,x=$4,y=$5,comment=$6,character_id=$7,mark_time=$8,mark_ext=$9,teleport=$10::jsonb,mark_skin=$11,updated_ms=$12,rule_revision=$13
                """,member.Alliance,mark,serverId,x,y,comment,character,Math.Max(0,time),ext??"",JsonSerializer.Serialize(teleport.Select(p=>new[]{p.X,p.Y})),skin,now,social.Settings.Revision);
            Emit(db,tx,MemberIds(db,tx,member.Alliance).Where(m=>m!=character),"marks",member.Alliance,mark,now);
            Audit(db,tx,character,"local_alliance_mark_set",new{allianceId=member.Alliance,mark,x,y},now);
            return new(LocalAllianceCodes.Ok,member.Alliance);
        });
    public LocalAllianceResult CancelMark(long account,long character,int mark)
        =>Mutate(account,character,(db,tx,now)=>
        {
            var member=Member(db,tx,character);
            if(member is null)return new LocalAllianceResult(LocalAllianceCodes.NoAlliance);
            if(!HasCategory(db,tx,member,CategoryInformation))return new(LocalAllianceCodes.NoPermission);
            if(Exec(db,tx,"DELETE FROM local_alliance_marks WHERE alliance_id=$1 AND mark=$2",member.Alliance,mark)>0)
            {
                Emit(db,tx,MemberIds(db,tx,member.Alliance).Where(m=>m!=character),"marks",member.Alliance,mark,now);
                Audit(db,tx,character,"local_alliance_mark_cancel",new{allianceId=member.Alliance,mark},now);
            }
            return new(LocalAllianceCodes.Ok,member.Alliance);
        });

    // ---------------- shop ----------------
    public long PersonalCredits(long character)
    {
        using var db=_data.OpenConnection();
        return Scalar(db,null,"SELECT credits FROM local_alliance_donors WHERE character_id=$1",character) as long? ?? 0;
    }
    public LocalAllianceShopState[] ShopState(long alliance)
    {
        var social=Social;var stock=new Dictionary<int,(long Stock,long Last)>();
        if(alliance!=0)
        {
            using var db=_data.OpenConnection();
            using var c=Cmd(db,null,"SELECT goods_id,stock,last_stock_ms FROM local_alliance_shop_stock WHERE alliance_id=$1",alliance);
            using var r=c.ExecuteReader();while(r.Read())stock[r.GetInt32(0)]=(r.GetInt64(1),r.GetInt64(2));
        }
        return social.Goods.Values.OrderBy(g=>g.Slot).ThenBy(g=>g.Id)
            .Select(g=>new LocalAllianceShopState(g,stock.GetValueOrDefault(g.Id).Stock,stock.GetValueOrDefault(g.Id).Last/1000)).ToArray();
    }
    public LocalAllianceShopLog[] ShopLog(long alliance,int kind)
    {
        using var db=_data.OpenConnection();
        using var c=Cmd(db,null,"""
            SELECT l.character_id,coalesce(c.name,''),l.item_id,l.num,l.created_ms FROM local_alliance_shop_log l LEFT JOIN characters c ON c.id=l.character_id
            WHERE l.alliance_id=$1 AND l.kind=$2 ORDER BY l.id DESC LIMIT $3
            """,alliance,kind,Social.Settings.ShopLogLimit);
        using var r=c.ExecuteReader();var list=new List<LocalAllianceShopLog>();
        while(r.Read())list.Add(new(r.GetInt64(0),r.GetString(1),r.GetInt32(2),r.GetInt64(3),r.GetInt64(4)/1000));
        return list.ToArray();
    }
    // ApiAsShopExchangeReq: officers stock goods; ExPrice x Num from the alliance fund (warehouse type 6).
    public LocalAllianceResult ShopStock(long account,long character,int goodsId,int num)
        =>Mutate(account,character,(db,tx,now)=>
        {
            var social=Social;
            var member=Member(db,tx,character);
            if(member is null)return new LocalAllianceResult(LocalAllianceCodes.NoAlliance);
            if(!HasCategory(db,tx,member,CategoryAlliance))return new(LocalAllianceCodes.NoPermission);
            if(!social.Goods.TryGetValue(goodsId,out var goods))return new(CodeShopItemNotFound);
            if(num is <1 or >9999)return new(LocalAllianceCodes.BadParam);
            var cost=checked(goods.ExPrice*num);
            var stock=Settle(db,tx,member.Alliance,now);
            if(stock.GetValueOrDefault(LocalAllianceSocialRules.FundType)<cost)return new(CodeAsResLacking);
            AddResources(db,tx,member.Alliance,[(LocalAllianceSocialRules.FundType,-cost)],now);
            Exec(db,tx,"""
                INSERT INTO local_alliance_shop_stock(alliance_id,goods_id,stock,last_stock_ms) VALUES($1,$2,$3,$4)
                ON CONFLICT(alliance_id,goods_id) DO UPDATE SET stock=local_alliance_shop_stock.stock+$3,last_stock_ms=$4
                """,member.Alliance,goodsId,(long)num,now);
            Exec(db,tx,"INSERT INTO local_alliance_shop_log(alliance_id,character_id,kind,goods_id,item_id,num,cost,created_ms,rule_revision) VALUES($1,$2,1,$3,$4,$5,$6,$7,$8)",
                member.Alliance,character,goodsId,goods.ItemId,(long)num,cost,now,social.Settings.Revision);
            var members=MemberIds(db,tx,member.Alliance);
            Emit(db,tx,members,"as_res",member.Alliance,character,now);
            Emit(db,tx,members.Where(m=>m!=character),"shop",member.Alliance,goodsId,now);
            Audit(db,tx,character,"local_alliance_shop_stock",new{allianceId=member.Alliance,goodsId,num,cost},now);
            return new(LocalAllianceCodes.Ok,member.Alliance);
        });
    private static void AddCredits(NpgsqlConnection db,NpgsqlTransaction tx,long character,long delta)
    {
        Exec(db,tx,"INSERT INTO local_alliance_donors(character_id) VALUES($1) ON CONFLICT DO NOTHING",character);
        if(Exec(db,tx,"UPDATE local_alliance_donors SET credits=credits+$2 WHERE character_id=$1 AND credits+$2>=0",character,delta)!=1)
            throw new LocalRewardDenied("credits-not-enough");
    }
    // ApiAsShopBuyReq: members buy stocked goods with personal credits; items through the inventory continuation.
    public LocalAllianceShopTrade ShopBuy(long account,long character,int goodsId,int num)
    {
        var social=Social;var rewards=Rewards??throw new InvalidOperationException("Alliance shop requires the reward granter");
        var alliance=AllianceOf(character);
        if(alliance==0)return new(LocalAllianceCodes.NoAlliance);
        if(!social.Goods.TryGetValue(goodsId,out var goods))return new(CodeShopItemNotFound);
        if(num is <1 or >9999)return new(LocalAllianceCodes.BadParam);
        var cost=checked(goods.BuyPrice*num);
        var result=rewards.Grant(account,character,"alliance-shop","buy:"+Guid.NewGuid().ToString("N"),[new LocalLoot(2,goods.ItemId,checked(goods.ItemNum*num))],null,(db,tx)=>
        {
            Scalar(db,tx,"SELECT pg_advisory_xact_lock($1)",MutationLock);
            var now=Now;
            if(Scalar(db,tx,"SELECT alliance_id FROM local_alliance_members WHERE character_id=$1",character) as long? !=alliance)throw new LocalRewardDenied("no-alliance");
            if(Exec(db,tx,"UPDATE local_alliance_shop_stock SET stock=stock-$3 WHERE alliance_id=$1 AND goods_id=$2 AND stock>=$3",alliance,goodsId,(long)num)!=1)
                throw new LocalRewardDenied("stock");
            AddCredits(db,tx,character,-cost);
            Exec(db,tx,"INSERT INTO local_alliance_shop_log(alliance_id,character_id,kind,goods_id,item_id,num,cost,created_ms,rule_revision) VALUES($1,$2,2,$3,$4,$5,$6,$7,$8)",
                alliance,character,goodsId,goods.ItemId,(long)num,cost,now,social.Settings.Revision);
            Emit(db,tx,MemberIds(db,tx,alliance).Where(m=>m!=character),"shop",alliance,goodsId,now);
        },new{goodsId,num,cost,revision=social.Settings.Revision});
        if(!result.Success)return new(result.Reason switch{"stock"=>CodeShopItemNotFound,"credits-not-enough"=>CodeFundLacking,"no-alliance"=>LocalAllianceCodes.NoAlliance,_=>LocalAllianceCodes.ApiForbid});
        return new(LocalAllianceCodes.Ok,PersonalCredits(character),result.ItemEventId);
    }
    // ApiAsRecycleReq: items of allianceshop_Alliancesale become personal credits (SalePrice per item).
    public LocalAllianceShopTrade Recycle(long account,long character,int itemId,long count)
    {
        var social=Social;var rewards=Rewards??throw new InvalidOperationException("Alliance shop requires the reward granter");
        if(!social.Recycle.TryGetValue(itemId,out var price))return new(CodeCantRecycle);
        if(count is <1 or >1_000_000)return new(LocalAllianceCodes.BadParam);
        var credits=checked(price*count);
        var result=rewards.Grant(account,character,"alliance-recycle","recycle:"+Guid.NewGuid().ToString("N"),[],[new LocalLoot(2,itemId,count)],(db,tx)=>
        {
            AddCredits(db,tx,character,credits);
            Exec(db,tx,"INSERT INTO actions(character_id,kind,detail,created_at) VALUES($1,$2,$3,$4)",character,"local_alliance_recycle",
                JsonSerializer.Serialize(new{itemId,count,credits,revision=social.Settings.Revision}),DateTimeOffset.FromUnixTimeMilliseconds(Now));
        },new{itemId,count,credits,revision=social.Settings.Revision});
        if(!result.Success)return new(result.Reason=="items-not-enough"?LocalAllianceCodes.BadParam:LocalAllianceCodes.ApiForbid);
        return new(LocalAllianceCodes.Ok,PersonalCredits(character),result.ItemEventId);
    }
}

public sealed partial class LocalAllianceWire
{
    private static readonly HashSet<string> MarkApis=new(StringComparer.Ordinal){"ApiAsSetMarkReq","ApiAsCancelMarkReq"};
    private static readonly HashSet<string> ShopApis=new(StringComparer.Ordinal){"ApiAsShopExchangeReq","ApiAsShopLogReq"};
    private static readonly HashSet<string> ShopItemApis=new(StringComparer.Ordinal){"ApiAsShopBuyReq","ApiAsRecycleReq"};
    private bool HandlesSocial(string api)=>store.Rules.Social is {} social &&
        (social.Settings.Marks && (MarkApis.Contains(api) || TroopMarkApis.Contains(api)) || social.Settings.Shop && (ShopApis.Contains(api) || ShopItemApis.Contains(api))) || HandlesBoard(api) || HandlesMembers(api);
    private bool IsSocialItemApi(string? api)=>store.Rules.Social is {Settings.Shop:true} && api is not null && ShopItemApis.Contains(api);

    // ---- shapes ----
    private Dictionary<string,object?> MarkInfo(LocalAllianceMark m)=>new()
    {
        ["ServerId"]=m.ServerId,["X"]=m.X,["Y"]=m.Y,["Comment"]=m.Comment,["Mark"]=m.Mark,["UpdateTime"]=m.UpdatedSeconds,
        ["PlayerId"]=Wire(m.Character),["PlayerName"]=m.PlayerName,["Time"]=m.Time,["MarkExt"]=m.MarkExt,["MarkSkin"]=m.MarkSkin,
        ["TeleportPos"]=m.Teleport.Select(p=>(object)new Dictionary<string,object?>{["X"]=p.X,["Y"]=p.Y}).ToArray()
    };
    // AllianceMarkHandler.HandleAllianceMarkUpdate replaces the whole alliance category with List.
    private byte[] MarkUpdate(long alliance)=>protocol.Frame("ApiAsMarkUpdateNtf",new Dictionary<string,object?>
        {["List"]=(alliance==0?[]:store.Marks(alliance)).Select(m=>(object)MarkInfo(m)).ToArray()});
    private static Dictionary<string,object?> Goods(LocalAllianceShopGoods g,bool buy,long num,long last)=>new()
    {
        ["Id"]=g.Id,["Label"]=g.Slot,["Item"]=new Dictionary<string,object?>{["Id"]=g.ItemId,["Cnt"]=g.ItemNum},
        ["ResType"]=buy?g.BuyResType:g.ExResType,["Price"]=buy?g.BuyPrice:g.ExPrice,["Num"]=checked((int)Math.Min(num,int.MaxValue)),["LastExchangeTime"]=last
    };
    // AllianceShopHandler._BuildShopInfo: CanExGoods (stock tab, every original good) and CanBuyGoods (stocked goods, Num = stock).
    private Dictionary<string,object?> ShopInfoFields(long me)
    {
        var state=store.ShopState(store.AllianceOf(me));
        return new()
        {
            ["CanExGoods"]=state.Select(s=>(object)Goods(s.Goods,false,s.Stock,s.LastStockSeconds)).ToArray(),
            ["CanBuyGoods"]=state.Where(s=>s.Stock>0).Select(s=>(object)Goods(s.Goods,true,s.Stock,s.LastStockSeconds)).ToArray()
        };
    }
    // Personal alliance credits = player resource .ResType Fund (CityBuildRssHandler.GetUserRss(Fund), set per type).
    private byte[] CreditsNtf(long credits)=>protocol.Frame("ApiResourceNtf",new Dictionary<string,object?>
        {["Res"]=new object[]{new Dictionary<string,object?>{["Type"]=LocalAllianceSocialRules.FundType,["Value"]=credits}}});

    // ApiResourceNtf with food..gems plus the personal credits (one frame, set per type by the client).
    private byte[] WalletWithCredits(long me)
    {
        var wallet=store.Wallet(me);
        wallet["Res"]=((object[])wallet["Res"]!).Append(new Dictionary<string,object?>{["Type"]=LocalAllianceSocialRules.FundType,["Value"]=store.PersonalCredits(me)}).ToArray();
        return protocol.Frame("ApiResourceNtf",wallet);
    }

    // ---- requests ----
    private byte[]? SocialReply(VersionedProtocolAdapter.GatewayFrame request,(long Account,long Character) owner)
    {
        if(request.ApiName is not {} api || !HandlesSocial(api))return null;
        if(BoardReply(request,owner) is {} board)return board; // bulletin board, calendar
        if(MembersReply(request,owner) is {} members)return members; // rights, notes, settings
        if(TroopMarkReply(request,owner) is {} troopMark)return troopMark; // local-alliance-troop-marks-v1
        var f=request.Fields;var (account,me)=owner;
        switch(api)
        {
            case "ApiAsSetMarkReq":
            {
                var teleport=List(f,"TeleportPos").OfType<IReadOnlyDictionary<string,object?>>()
                    .Select(p=>(Convert.ToSingle(p.GetValueOrDefault("X")??0f),Convert.ToSingle(p.GetValueOrDefault("Y")??0f))).ToArray();
                return Ack(request,store.SetMark(account,me,(int)L(f,"ServerId"),D(f,"X"),D(f,"Y"),S(f,"Comment"),(int)L(f,"Mark"),L(f,"Time"),S(f,"MarkExt"),teleport,(int)L(f,"MarkSkin")).Code)
                    .Concat(MarkUpdate(store.AllianceOf(me))).ToArray();
            }
            case "ApiAsCancelMarkReq":
                return Ack(request,store.CancelMark(account,me,(int)L(f,"Mark")).Code).Concat(MarkUpdate(store.AllianceOf(me))).ToArray();
            case "ApiAsShopExchangeReq":
            {
                var code=store.ShopStock(account,me,(int)L(f,"Id"),(int)L(f,"Num")).Code;
                if(code!=LocalAllianceCodes.Ok)return Ack(request,code);
                var alliance=store.AllianceOf(me);
                return Concat(AsRes(alliance),protocol.Frame("ApiAsShopExchangeAck",ShopInfoFields(me)));
            }
            case "ApiAsShopLogReq":
            {
                var alliance=store.AllianceOf(me);var kind=(int)L(f,"LogType")==2?2:1;
                return protocol.Frame("ApiAsShopLogAck",new Dictionary<string,object?>{["Logs"]=(alliance==0?[]:store.ShopLog(alliance,kind)).Select(l=>(object)new Dictionary<string,object?>
                    {["Id"]=Wire(l.Character),["Name"]=l.Name,["ItemId"]=l.ItemId,["Num"]=checked((int)Math.Min(l.Num,int.MaxValue)),["Time"]=l.TimeSeconds,["Avatar"]=LocalAvatar.Of(l.Character,"1")}).ToArray()});
            }
        }
        return null;
    }
    // ApiAsShopBuyReq / ApiAsRecycleReq: Head = personal credits, item deliveries in between, Tail = Ack.
    private LocalEventReply SocialItemReply(VersionedProtocolAdapter.GatewayFrame request,long account,long me)
    {
        var f=request.Fields;
        if(request.ApiName=="ApiAsShopBuyReq")
        {
            var r=store.ShopBuy(account,me,(int)L(f,"Id"),(int)L(f,"Num"));
            if(r.Code!=LocalAllianceCodes.Ok)return new(Ack(request,r.Code),0,[]);
            return new(CreditsNtf(r.Credits),r.ItemEventId,protocol.Frame("ApiAsShopBuyAck",ShopInfoFields(me)));
        }
        var c=store.Recycle(account,me,(int)L(f,"ItemId"),L(f,"ItemCnt"));
        if(c.Code!=LocalAllianceCodes.Ok)return new(Ack(request,c.Code),0,[]);
        return new(CreditsNtf(c.Credits),c.ItemEventId,Ack(request,LocalAllianceCodes.Ok));
    }
    private static double D(IReadOnlyDictionary<string,object?>? f,string key)=>f?.GetValueOrDefault(key) is {} v and not string and not IEnumerable?Convert.ToDouble(v,System.Globalization.CultureInfo.InvariantCulture):0;

    // ---- push ----
    private byte[] SocialBootstrap(long me)
    {
        if(store.Rules.Social is not {} social)return [];
        var bytes=new List<byte>();
        if(social.Settings.Shop)bytes.AddRange(CreditsNtf(store.PersonalCredits(me)));
        var alliance=store.AllianceOf(me);
        if(social.Settings.Marks && alliance!=0 && store.Marks(alliance).Length>0)bytes.AddRange(MarkUpdate(alliance));
        return bytes.ToArray();
    }
    // A member who just joined receives the current alliance state of the social panels.
    private byte[] SocialJoined(LocalAllianceEvent e,long me)
    {
        if(store.Rules.Social is not {} social || e.Subject!=me || store.AllianceOf(me)!=e.Alliance)return [];
        return social.Settings.Marks?MarkUpdate(e.Alliance):[];
    }
    private byte[] SocialFrame(LocalAllianceEvent e,long me)
    {
        if(store.Rules.Social is not {} social)return [];
        if(e.Kind is "board_add" or "board_new" or "schedule_begin")return BoardFrame(e,me);
        if(e.Kind is "privileges" or "note")return store.AllianceOf(me)==e.Alliance?MembersFrame(e,me):[];
        if(store.AllianceOf(me)!=e.Alliance)return [];
        switch(e.Kind)
        {
            case "marks" when social.Settings.Marks:return MarkUpdate(e.Alliance);
            case "troop_mark" when social.Settings.Marks:return TroopMarkFrame(e,me);
            case "shop" when social.Settings.Shop:return protocol.Frame("ApiAsShopInfoNtf",ShopInfoFields(me));
        }
        return [];
    }
}
