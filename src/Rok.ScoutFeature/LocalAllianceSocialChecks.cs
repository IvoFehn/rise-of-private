using System.Collections;
using System.Text.Json;
using Npgsql;
using Rok.Inventory;
using Rok.Persistence;
using Rok.Progression;
using Rok.ProtocolInputs;

// Real-database component checks for local-alliance-v3 (docs/local-rules/alliance-social.md) with characters
// 1 and 2 of the parent database on an owned test clone only. Every produced frame is decoded with the original
// descriptor and checked for required fields and the fields the original Lua callbacks read.
public static class LocalAllianceSocialChecks
{
    private const string Parent="rok_dgwt_7ef75904134f4c14a5c74f689ded7ef3";
    private const long P1=1_000_001,P2=1_000_002;

    private sealed class ManualClock(DateTimeOffset start):TimeProvider
    {
        public DateTimeOffset Now=start;
        public override DateTimeOffset GetUtcNow()=>Now;
    }
    private sealed class Harness
    {
        public int Count;
        public readonly string Connection;
        public readonly NpgsqlDataSource Data;
        public readonly VersionedProtocolAdapter Protocol;
        private readonly Dictionary<string,(string Name,string Type,bool Required,bool Repeated)[]> _messages=new(StringComparer.Ordinal);
        private readonly Dictionary<string,string> _apis=new(StringComparer.Ordinal);
        public readonly JsonElement Codes;
        public Harness(string schemaPath,VersionedProtocolAdapter? protocol=null)
        {
            Connection=Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION")??throw new InvalidDataException("Test clone connection required");
            if(new NpgsqlConnectionStringBuilder(Connection).Database==Parent)throw new InvalidDataException("Refusing to write the protected parent database");
            Data=NpgsqlDataSource.Create(Connection);Protocol=protocol??new VersionedProtocolAdapter(schemaPath);
            using var doc=JsonDocument.Parse(File.ReadAllBytes(schemaPath));
            foreach(var m in doc.RootElement.GetProperty("messages").EnumerateObject())
                _messages[m.Name]=m.Value.EnumerateArray().Select(f=>(f.GetProperty("name").GetString()!,f.GetProperty("type").GetString()!,
                    f.GetProperty("label").GetString()=="required",f.GetProperty("label").GetString()=="repeated")).ToArray();
            foreach(var a in doc.RootElement.GetProperty("apiMessages").EnumerateObject())_apis[a.Name]=a.Value.GetString()!;
            Codes=doc.RootElement.GetProperty("enums").GetProperty(".ErrorCode").Clone();
        }
        public void Check(bool value,string why){if(!value)throw new InvalidDataException("Alliance social check failed: "+why);Count++;Console.WriteLine("ok "+Count+" "+why);}
        public object? Sql(string sql,params object?[] values)
        {
            using var db=Data.OpenConnection();using var c=new NpgsqlCommand(sql,db);
            foreach(var v in values)c.Parameters.AddWithValue(v??DBNull.Value);return c.ExecuteScalar();
        }
        public long Long(string sql,params object?[] values)=>Convert.ToInt64(Sql(sql,values));
        public int Code(string name)=>Codes.GetProperty(name).GetInt32();
        public List<VersionedProtocolAdapter.GatewayFrame> Decode(byte[]? bytes)
        {
            var frames=new List<VersionedProtocolAdapter.GatewayFrame>();var at=0;bytes??=[];
            while(at<bytes.Length){if(!Protocol.TryDecodeFrame(bytes.AsSpan(at),out var f,out var n) || f is null)throw new InvalidDataException("frame");frames.Add(f);at+=n;}
            foreach(var f in frames)
            {
                if(f.ApiName is null || !_apis.TryGetValue(f.ApiName,out var message))throw new InvalidDataException("Unknown frame");
                Required(message,f.Fields??new Dictionary<string,object?>(),f.ApiName);
            }
            return frames;
        }
        private void Required(string message,IReadOnlyDictionary<string,object?> values,string path)
        {
            if(!_messages.TryGetValue(message,out var fields))return;
            foreach(var f in fields)
            {
                var present=values.TryGetValue(f.Name,out var v) && v is not null;
                if(f.Required && !present)throw new InvalidDataException("Required field missing: "+path+"."+f.Name);
                if(!present || !f.Type.StartsWith('.'))continue;
                foreach(var nested in f.Repeated?((IEnumerable)v!).Cast<object?>():[v])
                    if(nested is IReadOnlyDictionary<string,object?> d)Required(f.Type[1..],d,path+"."+f.Name);
            }
        }
    }
    private static Dictionary<string,object?> D(object? v)=>(Dictionary<string,object?>)v!;
    private static object?[] A(IReadOnlyDictionary<string,object?>? f,string key)=>f is not null && f.TryGetValue(key,out var v) && v is IEnumerable e and not string?e.Cast<object?>().ToArray():[];
    private static long N(object? v)=>Convert.ToInt64(v,System.Globalization.CultureInfo.InvariantCulture);

    private static readonly string[] Reset=
    [
        "DELETE FROM local_alliance_shop_log","DELETE FROM local_alliance_shop_stock","DELETE FROM local_alliance_marks",
        "DELETE FROM local_alliance_helps","DELETE FROM local_alliance_help_requests","DELETE FROM local_alliance_events","DELETE FROM local_chat_messages",
        "DELETE FROM local_alliance_invites","DELETE FROM local_alliance_applications","DELETE FROM local_alliance_members"
    ];
    // Fresh alliance: character 1 founds it, character 2 joins as R1 (all earlier test alliances of the clone are disbanded).
    private static long Fixture(Harness h,LocalAllianceRules rules,ManualClock clock,string name,string abbr)
    {
        new LocalAllianceStore(h.Connection,rules,clock).Dispose();
        foreach(var sql in Reset)h.Sql(sql);
        foreach(var sql in SocialReset)if(h.Sql("SELECT to_regclass($1)::text",sql.Table) is string)h.Sql("DELETE FROM "+sql.Table);
        h.Sql("UPDATE local_alliances SET disbanded_ms=coalesce(disbanded_ms,$1)",clock.Now.ToUnixTimeMilliseconds());
        foreach(var c in new long[]{1,2}){h.Sql("UPDATE resources SET amount=100000 WHERE character_id=$1 AND kind='gems'",c);h.Sql("UPDATE resources SET amount=5000000 WHERE character_id=$1 AND kind='food'",c);}
        using var store=new LocalAllianceStore(h.Connection,rules,clock);
        var created=store.Create(1,1,name,abbr,"1",1,"social",true,1,0);
        h.Check(created.Code==1 && store.Apply(2,2,created.AllianceId,false).Code==1,"Fixture: character 1 founds "+abbr+", character 2 joins (R1)");
        return created.AllianceId;
    }
    // Tables of later social sections (reset only when present).
    private static readonly (string Table,string Section)[] SocialReset=[("local_alliance_board_comments","board"),("local_alliance_board","board"),("local_alliance_schedule","schedule"),("local_alliance_privileges","members"),("local_alliance_member_notes","members"),("local_alliance_settings","members")];

    public static void Run(string cataloguePath,string schemaPath)
    {
        var h=new Harness(schemaPath);
        var settings=LocalGameRules.Current?.Alliance??throw new InvalidDataException("alliance section required");
        h.Check(settings.Social is {Revision:"local-alliance-v3",Marks:true,Shop:true,Board:true,Schedule:true},"Config enables local-alliance-v3 (marks, shop, board, calendar)");
        using(var none=JsonDocument.Parse("{\"enabled\":true}"))h.Check(LocalAllianceSocialSettings.Load(none.RootElement) is null,"Without the social sub-section local-alliance-v3 stays off");
        var rules=LocalAllianceRules.LoadCatalogue(cataloguePath,settings);var social=rules.Social!;
        h.Check(social.Goods.Count==19 && social.Goods[1] is {Slot:1,ItemId:34,ItemNum:1,ExPrice:250,BuyPrice:800,ExResType:6,BuyResType:6} && !social.Goods.ContainsKey(23) &&
            social.Recycle.Count>100,"Original allianceshop_AllianceShop (19 rows of zone all; zone row 23 left out) and allianceshop_Alliancesale");
        h.Check(h.Code("AsShopItemNotFound")==LocalAllianceStore.CodeShopItemNotFound && h.Code("GsFundNotEnough")==LocalAllianceStore.CodeFundLacking &&
            h.Code("AsCantRecycle")==LocalAllianceStore.CodeCantRecycle && h.Code("AsResNotEnough")==LocalAllianceStore.CodeAsResLacking,"Error codes equal the original descriptor");

        var clock=new ManualClock(DateTimeOffset.UtcNow);
        var alliance=Fixture(h,rules,clock,"Social Alpha","SOA");
        using var store=new LocalAllianceStore(h.Connection,rules,clock);
        var wire=new LocalAllianceWire(h.Protocol,store);
        VersionedProtocolAdapter.GatewayFrame Req(string api,Dictionary<string,object?>? f=null)=>new(h.Protocol.ApiId(api),api,f??new Dictionary<string,object?>());
        List<VersionedProtocolAdapter.GatewayFrame> Call(long c,string api,Dictionary<string,object?>? f=null)=>h.Decode(wire.Reply(Req(api,f),(c,c),null));
        int Code(List<VersionedProtocolAdapter.GatewayFrame> frames)=>frames.FirstOrDefault(f=>f.ApiName=="ApiCommAck")?.Fields!["Code"] is int c?c:-1;
        var cursors=new Dictionary<long,long>{[1]=store.EventWatermark(1),[2]=store.EventWatermark(2)};
        List<VersionedProtocolAdapter.GatewayFrame> Push(long c){var d=wire.Deliver(c,cursors[c]);cursors[c]=d.Cursor;return h.Decode(d.Bytes);}

        // ---- marks (AllianceMarkHandler.SetAllianceMark: CommAck; HandleAllianceMarkUpdate replaces the category) ----
        h.Check(wire.Handles("ApiAsSetMarkReq") && wire.Handles("ApiAsCancelMarkReq") && wire.Handles("ApiAsShopBuyReq") && wire.Handles("ApiAsShopExchangeReq") &&
            wire.Handles("ApiAsShopLogReq") && wire.Handles("ApiAsRecycleReq") && wire.IsItemApi("ApiAsShopBuyReq") && wire.IsItemApi("ApiAsRecycleReq"),"Routing: 2089/2090, 2095/2097/2099/2125 (buy/recycle through the inventory path)");
        var mark=new Dictionary<string,object?>{["ServerId"]=1,["X"]=1234.5,["Y"]=2345.5,["Comment"]="Rally here",["Mark"]=1,["Time"]=0L,["MarkExt"]=""};
        h.Check(Code(Call(2,"ApiAsSetMarkReq",mark))==LocalAllianceCodes.NoPermission && store.Marks(alliance).Length==0,"R1 member may not set a marker (AsNoPermission; client: Information category)");
        var set=Call(1,"ApiAsSetMarkReq",mark);
        h.Check(set is [{ApiName:"ApiCommAck"},{ApiName:"ApiAsMarkUpdateNtf"} mu] && Code(set)==1 && A(mu.Fields,"List").Select(D).Single() is var m1 &&
            N(m1["Mark"])==1 && (double)m1["X"]! ==1234.5 && (string)m1["Comment"]! =="Rally here" && N(m1["PlayerId"])==P1 && (string)m1["PlayerName"]! !="" &&
            Math.Abs(N(m1["UpdateTime"])-clock.Now.ToUnixTimeSeconds())<=1,"Leader sets mark 1: CommAck OK + ApiAsMarkUpdateNtf {Mark, X/Y, Comment, PlayerId/Name, UpdateTime s}");
        var seen=Push(2);
        h.Check(seen.Any(f=>f.ApiName=="ApiAsMarkUpdateNtf" && A(f.Fields,"List").Length==1),"Member 2 receives the marker list live");
        h.Check(Push(1).All(f=>f.ApiName!="ApiAsMarkUpdateNtf"),"The setter gets the list with the reply only (no duplicate push)");
        Call(1,"ApiAsSetMarkReq",new(mark){["Mark"]=1,["X"]=10.0,["Comment"]="moved"});
        Call(1,"ApiAsSetMarkReq",new(mark){["Mark"]=33,["Time"]=clock.Now.ToUnixTimeSeconds()+600,["TeleportPos"]=new List<object?>{new Dictionary<string,object?>{["X"]=5f,["Y"]=6f}}});
        h.Check(store.Marks(alliance) is [{Mark:1,X:10.0,Comment:"moved"},{Mark:33,Teleport:[(5f,6f)]} m33] && m33.Time>0,"Same slot replaces; slot 33 stores Time and TeleportPos");
        h.Check(Code(Call(1,"ApiAsSetMarkReq",new(mark){["Mark"]=34}))==LocalAllianceCodes.BadParam && Code(Call(1,"ApiAsSetMarkReq",new(mark){["Comment"]=new string('x',101)}))==LocalAllianceCodes.BadParam,
            "Mark outside AlMark1..33 or comment > maxCommentChars -> BadParam");
        var boot=h.Decode(wire.LoginBootstrap(2));
        h.Check(boot.Any(f=>f.ApiName=="ApiAsMarkUpdateNtf" && A(f.Fields,"List").Length==2),"Login bootstrap delivers the alliance markers");
        var cancel=Call(1,"ApiAsCancelMarkReq",new(){["Mark"]=1});
        h.Check(Code(cancel)==1 && cancel.Last().ApiName=="ApiAsMarkUpdateNtf" && A(cancel.Last().Fields,"List").Length==1 && Push(2).Any(f=>f.ApiName=="ApiAsMarkUpdateNtf" && A(f.Fields,"List").Length==1),
            "2090 removes the marker for everyone");

        // ---- troop marks (local-alliance-troop-marks-v1: 4815/4816/4817, 4819 to the members, MapTroop.TroopMark) ----
        h.Check(wire.Handles("ApiTroopSetMarkReq") && wire.Handles("ApiTroopCancelMarkReq") && wire.Handles("ApiTroopMarkGetReq"),"Routing: troop marks 4815/4816/4817");
        var troop=Rok.Persistence.WorldCharIds.Sequenced(Rok.Persistence.WorldObjectKind.March,8_800_001);
        using(var db=new Npgsql.NpgsqlConnection(h.Connection))
        {
            db.Open();using var tx=db.BeginTransaction();Rok.Persistence.WorldObjectRegistry.InitializeSchema(db,tx);
            if(Rok.Persistence.WorldObjectRegistry.Get(db,tx,troop) is not null)Rok.Persistence.WorldObjectRegistry.Remove(db,tx,troop);
            Rok.Persistence.WorldObjectRegistry.Create(db,tx,Rok.Persistence.WorldObjectKind.March,2,1500,1600,1f,"{\"wire\":\"Squares\",\"fields\":{}}",troop); // check-only map troop of member 2
            tx.Commit();
        }
        var tmark=new Dictionary<string,object?>{["ServerId"]=1,["Comment"]="Ziel",["Mark"]=2,["CharId"]=troop};
        h.Check(Code(Call(2,"ApiTroopSetMarkReq",tmark))==LocalAllianceCodes.NoPermission && store.TroopMarks(troop).Length==0,"R1 member may not mark a troop (Information category)");
        h.Check(Code(Call(1,"ApiTroopSetMarkReq",new(tmark){["CharId"]=troop+7}))==LocalAllianceCodes.NotFound,"Marking a troop that is not on the map -> NotFound");
        var tset=Call(1,"ApiTroopSetMarkReq",tmark);
        h.Check(tset is [{ApiName:"ApiTroopSetMarkAck"} ta] && N(ta.Fields["MarkIndex"])==troop && store.TroopMarks(troop) is [{Mark:2,Comment:"Ziel"} tm] && tm.Alliance==alliance &&
            store.TroopMarkPayload(troop) is [Dictionary<string,object?> tp] && N(tp["AllianceId"])==alliance && N(tp["Mark"])==2 && N(tp["ExpireTime"])>clock.Now.ToUnixTimeSeconds(),
            "Leader marks the troop: TroopSetMarkAck {MarkIndex}, stored, MapTroop.TroopMark payload {AllianceId, Mark, Comment, ExpireTime s}");
        h.Check(Push(2).SingleOrDefault(f=>f.ApiName=="ApiTroopMarkInfoNtf") is {} tn && N(tn.Fields["CharId"])==troop && N(tn.Fields["Action"])==1 && N(tn.Fields["Mark"])==2 &&
            (string)tn.Fields["Comment"]! =="Ziel" && N(tn.Fields["playerId"])==P1 && N(tn.Fields["AllianceId"])==alliance,"Member 2 receives ApiTroopMarkInfoNtf (Action 1) live");
        Push(1);
        var tget=Call(2,"ApiTroopMarkGetReq",new(){["CharId"]=troop,["AllianceId"]=alliance});
        h.Check(tget is [{ApiName:"ApiTroopMarkGetAck"} tg] && tg.Fields["MarkIsValid"] is true && D(tg.Fields["Pos"]) is var tpos && Convert.ToDouble(tpos["X"])==1500,"4817: MarkIsValid with the troop position");
        h.Check(Code(Call(1,"ApiTroopCancelMarkReq",new(){["Mark"]=2,["CharId"]=troop}))==1 && store.TroopMarks(troop).Length==0 && store.TroopMarkPayload(troop).Length==0 &&
            Push(2).Any(f=>f.ApiName=="ApiTroopMarkInfoNtf" && N(f.Fields["Action"])==2),"4816 removes the mark (Ntf Action 2, payload empty)");
        using(var db=new Npgsql.NpgsqlConnection(h.Connection)){db.Open();using var tx=db.BeginTransaction();Rok.Persistence.WorldObjectRegistry.Remove(db,tx,troop);tx.Commit();}
        // ---- shop: stock (officers, alliance fund) ----
        var info=Call(2,"ApiAsShopInfoReq");
        h.Check(info is [{ApiName:"ApiAsShopInfoAck"} si] && A(si.Fields,"CanExGoods").Length==19 && A(si.Fields,"CanBuyGoods").Length==0 &&
            A(si.Fields,"CanExGoods").Select(D).First(g=>N(g["Id"])==1) is var g1 && N(g1["Price"])==250 && N(g1["ResType"])==6 && N(D(g1["Item"])["Id"])==34 && N(g1["Label"])==1,
            "2092 -> 2094: 19 stockable goods (ExPrice, ResType Fund, Item, Label = Slot), nothing to buy yet");
        h.Check(Code(Call(2,"ApiAsShopExchangeReq",new(){["Id"]=1,["Num"]=1}))==LocalAllianceCodes.NoPermission,"R1 may not stock (Alliance category)");
        h.Check(Code(Call(1,"ApiAsShopExchangeReq",new(){["Id"]=999,["Num"]=1}))==LocalAllianceStore.CodeShopItemNotFound,"Unknown goods -> AsShopItemNotFound");
        var fund=store.Warehouse(alliance).Resources.Single(r=>r.Type==6).Value;
        var stocked=Call(1,"ApiAsShopExchangeReq",new(){["Id"]=1,["Num"]=4});
        h.Check(stocked is [{ApiName:"ApiAsResNtf"},{ApiName:"ApiAsShopExchangeAck"} se] && A(se.Fields,"CanBuyGoods").Select(D).Single() is var b1 && N(b1["Id"])==1 && N(b1["Num"])==4 &&
            N(b1["Price"])==800 && store.Warehouse(alliance).Resources.Single(r=>r.Type==6).Value==fund-1000,"2095 stocks 4 x goods 1 for 4 x 250 fund: 2097 lists it with Num 4 and BuyPrice 800");
        h.Check(Push(2).Any(f=>f.ApiName=="ApiAsShopInfoNtf" && A(f.Fields,"CanBuyGoods").Length==1) ,"Members get ApiAsShopInfoNtf (2093)");
        h.Check(Code(Call(1,"ApiAsShopExchangeReq",new(){["Id"]=22,["Num"]=9999}))==LocalAllianceStore.CodeAsResLacking,"Fund too low -> AsResNotEnough (1035)");
        var log=Call(2,"ApiAsShopLogReq",new(){["LogType"]=1});
        h.Check(log is [{ApiName:"ApiAsShopLogAck"} sl] && A(sl.Fields,"Logs").Select(D).Single() is var l1 && N(l1["Id"])==P1 && N(l1["ItemId"])==34 && N(l1["Num"])==4 &&
            Math.Abs(N(l1["Time"])-clock.Now.ToUnixTimeSeconds())<=1,"2099 stock log {Id = player, ItemId, Num, Time s}");

        // ---- shop: buy/recycle without the inventory continuation stay refused (items) ----
        store.Rewards=new LocalRewardGranter(h.Connection,_=>true,null);
        h.Sql("INSERT INTO local_alliance_donors(character_id,credits) VALUES(2,5000) ON CONFLICT(character_id) DO UPDATE SET credits=5000");
        var buy=wire.GiftItemReply(Req("ApiAsShopBuyReq",new(){["Id"]=1,["Num"]=1}),2,2);
        h.Check(Code(h.Decode(buy.Head))==LocalAllianceCodes.ApiForbid && store.PersonalCredits(2)==5000 && h.Long("SELECT stock FROM local_alliance_shop_stock WHERE alliance_id=$1 AND goods_id=1",alliance)==4,
            "Without the inventory continuation a purchase books nothing (credits and stock unchanged)");
        h.Check(h.Decode(wire.LoginBootstrap(2)).Any(f=>f.ApiName=="ApiResourceNtf" && A(f.Fields,"Res").Select(D).Any(r=>N(r["Type"])==6 && N(r["Value"])==5000)),
            "Login bootstrap sends the personal credits as ApiResourceNtf type Fund");
        var donated=Call(2,"ApiAsTechDonateReq",new(){["Type"]=101,["Level"]=0,["DonateType"]=1,["Kind"]=0});
        h.Check(donated is [{ApiName:"ApiResourceNtf"} dw,{ApiName:"ApiAsTechDonateAck"}] && A(dw.Fields,"Res").Select(D).Any(r=>N(r["Type"])==6 && N(r["Value"])==5100),
            "Technique donation: the wallet frame also carries the personal credits (Fund 5000 + 100), so the shop shows them at once");
        var notRecyclable=wire.GiftItemReply(Req("ApiAsRecycleReq",new(){["ItemId"]=34,["ItemCnt"]=1L}),2,2);
        h.Check(Code(h.Decode(notRecyclable.Head))==LocalAllianceStore.CodeCantRecycle,"Recycling an item outside allianceshop_Alliancesale -> AsCantRecycle");

        // ---- bulletin board (UIObjectAllianceBBS; SpaceId{OwnerId = alliance, Type SpAs}) ----
        var space=new Dictionary<string,object?>{["OwnerId"]=alliance,["Type"]=2};
        var empty=Call(2,"ApiSpCommentBoardReq",new(){["SpaceId"]=space,["Limit"]=6});
        h.Check(empty is [{ApiName:"ApiSpCommentBoardAck"} eb] && eb.Fields!.GetValueOrDefault("Board") is Dictionary<string,object?> bd && N(bd["State"])==0 &&
            A(eb.Fields,"List").Length==0 && !eb.Fields.ContainsKey("MaxIdx"),"9502 on an empty board: Board{SpaceId, State Open} (else the input stays disabled), no List, no Max/Min");
        h.Check(Code(Call(2,"ApiSpCommentAddReq",new(){["SpaceId"]=space,["Content"]="plain text"}))==LocalAllianceCodes.BadParam,"Content that is not the client's JSON object is refused (GenShowListData decodes it)");
        Push(1);Push(2);
        for(var n=1;n<=8;n++)h.Check(Code(Call(n%2==0?2:1,"ApiSpCommentAddReq",new(){["SpaceId"]=space,["Content"]="{\"message\":\"m"+n+"\"}"}))==1,"9504 comment "+n+" -> CommAck OK");
        var added=Push(1);
        h.Check(added.Count(f=>f.ApiName=="ApiSpCommentAddNtf")==8 && added.First(f=>f.ApiName=="ApiSpCommentAddNtf") is var an && N(D(an.Fields!["Comment"])["Idx"])==1 &&
            N(D(D(an.Fields!["Comment"])["Publisher"])["UserId"])==P1 && N(D(an.Fields!["SpaceId"])["OwnerId"])==alliance && !an.Fields.ContainsKey("CIdx") &&
            added.Count(f=>f.ApiName=="ApiSpCommentNewNtf")==4,"Members get 9505 for every comment (incl. own) and 9509 (red dot) for the others' comments");
        h.Check(Code(Call(2,"ApiSpCommentAddReq",new(){["SpaceId"]=space,["Content"]="{\"message\":\"re\",\"replyTo\":\"x\"}",["To"]=new Dictionary<string,object?>{["Idx"]=3}}))==1 &&
            Push(1).FirstOrDefault(f=>f.ApiName=="ApiSpCommentAddNtf") is {} reply && N(reply.Fields!["CIdx"])==3 && N(D(reply.Fields!["Comment"])["Idx"])==1,
            "A reply to comment 3 is pushed with CIdx 3 and reply index 1");
        var first=Call(2,"ApiSpCommentBoardReq",new(){["SpaceId"]=space,["Limit"]=6});
        h.Check(first is [{ApiName:"ApiSpCommentBoardAck"} fb] && A(fb.Fields,"List").Select(D).Select(c=>N(c["Idx"])).SequenceEqual(new long[]{8,7,6,5,4,3}) &&
            N(fb.Fields!["MaxIdx"])==8 && N(fb.Fields!["MinIdx"])==1 && A(D(A(fb.Fields,"List")[5]),"Reply").Length==1 && N(D(A(fb.Fields,"List")[0])["Ts"])>1_000_000_000_000,
            "9502 first page: newest 6 (8..3), MaxIdx 8/MinIdx 1, replies embedded, Ts in ms");
        var older=Call(2,"ApiSpCommentBoardReq",new(){["SpaceId"]=space,["CliEdge"]=3,["Limit"]=5});
        var newer=Call(2,"ApiSpCommentBoardReq",new(){["SpaceId"]=space,["CliEdge"]=6,["Limit"]=-5});
        h.Check(A(older[0].Fields,"List").Select(D).Select(c=>N(c["Idx"])).SequenceEqual(new long[]{2,1}) && A(newer[0].Fields,"List").Select(D).Select(c=>N(c["Idx"])).SequenceEqual(new long[]{7,8}),
            "Paging: Limit>0 older than the edge (exclusive, newest first), Limit<0 newer than the edge (closest first)");
        h.Check(Code(Call(2,"ApiSpCommentDelReq",new(){["SpaceId"]=space,["Ver"]=new Dictionary<string,object?>{["Idx"]=1}}))==LocalAllianceCodes.NoPermission,"R1 may not delete a foreign comment");
        h.Check(Code(Call(2,"ApiSpCommentDelReq",new(){["SpaceId"]=space,["Ver"]=new Dictionary<string,object?>{["Idx"]=2}}))==1 &&
            Code(Call(1,"ApiSpCommentDelReq",new(){["SpaceId"]=space,["Ver"]=new Dictionary<string,object?>{["Idx"]=3}}))==1,"Author deletes own comment; leader deletes any comment");
        var afterDelete=Call(1,"ApiSpCommentBoardReq",new(){["SpaceId"]=space,["Limit"]=20});
        h.Check(A(afterDelete[0].Fields,"List").Select(D).Select(c=>N(c["Idx"])).SequenceEqual(new long[]{8,7,6,5,4,1}),"Deleted comments (incl. the reply under 3) are gone");
        h.Check(Code(Call(2,"ApiSpCommentTipOffReq",new(){["SpaceId"]=space,["Ver"]=new Dictionary<string,object?>{["Idx"]=1}}))==1,"9508 report -> CommAck OK");
        h.Check(Code(Call(2,"ApiSpBoardSetReq",new(){["Board"]=new Dictionary<string,object?>{["SpaceId"]=space,["State"]=1}}))==LocalAllianceCodes.NoPermission,"R1 may not close the board");
        var closed=Call(1,"ApiSpBoardSetReq",new(){["Board"]=new Dictionary<string,object?>{["SpaceId"]=space,["State"]=1}});
        h.Check(closed is [{ApiName:"ApiSpBoardSetAck"} cl] && N(cl.Fields!["State"])==1 && Code(Call(2,"ApiSpCommentAddReq",new(){["SpaceId"]=space,["Content"]="{\"message\":\"x\"}"}))==LocalAllianceStore.CodeBoardState,
            "Leader closes the board (9501 State Close); writing is refused with SpBoardStateError");
        Call(1,"ApiSpBoardSetReq",new(){["Board"]=new Dictionary<string,object?>{["SpaceId"]=space,["State"]=0}});

        // ---- calendar (AllianceSheduleHandler; typed 4102, CommAck for create/delete; times in s) ----
        var nowS=clock.Now.ToUnixTimeSeconds();var at=(nowS/900+8)*900;
        var item=new Dictionary<string,object?>{["Name"]="Fort rally",["Time"]=at,["Desc"]="",["Confirm"]=false,["RemidingMinutes"]=15,["ServerId"]=1,
            ["Pos"]=new Dictionary<string,object?>{["X"]=100f,["Y"]=200f}};
        h.Check(Code(Call(2,"ApiAsCreateScheduleItemReq",item))==LocalAllianceCodes.NoPermission,"R1 may not create calendar entries (Information category)");
        h.Check(Code(Call(1,"ApiAsCreateScheduleItemReq",new(item){["Time"]=nowS-60}))==LocalAllianceStore.CodeScheduleTime,"Past time -> AsScheduleTimeInvalid");
        h.Check(Code(Call(1,"ApiAsCreateScheduleItemReq",item))==1 && Code(Call(1,"ApiAsCreateScheduleItemReq",item))==LocalAllianceStore.CodeScheduleRepeat,"Create OK; same time again -> AsScheduleTimeRepeat");
        var range=Call(2,"ApiAsScheduleReq",new(){["StartTime"]=at-1,["EndTime"]=at+1});
        h.Check(range is [{ApiName:"ApiAsScheduleAck"} sa] && A(sa.Fields,"Schedule").Select(D).Single() is var s1 && (string)s1["Name"]! =="Fort rally" && N(s1["Time"])==at &&
            N(s1["CreatorID"])==P1 && (string)s1["Desc"]! =="" && N(s1["AllianceID"])==alliance && D(s1["Pos"]) is var sp && Convert.ToSingle(sp["X"])==100f && N(s1["ID"])>0,
            "4101 (Time-1, Time+1) -> 4102 with the new entry {ID, Time s, Name, Desc, CreatorID, AllianceID, Pos}");
        h.Check(A(Call(2,"ApiAsScheduleReq",new(){["StartTime"]=at+2,["EndTime"]=at+100})[0].Fields,"Schedule").Length==0,"Range filter excludes entries outside [StartTime, EndTime]");
        Push(1);Push(2);
        clock.Now=DateTimeOffset.FromUnixTimeSeconds(at-14*60);
        h.Check(store.DueScheduleReminders()==1 && Push(2).FirstOrDefault(f=>f.ApiName=="ApiAsScheduleBeginNtf") is {} begin && N(begin.Fields!["AsId"])==alliance &&
            N(begin.Fields!["CountDown"])==14 && (string)D(begin.Fields!["Schedule"])["Name"]! =="Fort rally" && store.DueScheduleReminders()==0,
            "RemidingMinutes before the time: one ApiAsScheduleBeginNtf {AsId, CountDown minutes, Schedule} to the members");
        var sid=(int)N(D(A(range[0].Fields,"Schedule")[0])["ID"]);
        h.Check(Code(Call(1,"ApiAsDelScheduleItemReq",new(){["ID"]=sid}))==1 && A(Call(2,"ApiAsScheduleReq",new(){["StartTime"]=0L,["EndTime"]=at+10})[0].Fields,"Schedule").Length==0,
            "4107 deletes the entry");

        // ---- officer rights (9915/9917), member notes (2302/2303), application notification (2230/2231), honor (2195) ----
        var detail=Call(1,"ApiAsDetailInfoReq");
        h.Check(detail is [{ApiName:"ApiAsDetailInfoAck"} di] && A(di.Fields,"PrivilegesInfo").Select(D).ToDictionary(p=>N(p["Role"]),p=>N(p["Privileges"])) is var masks &&
            masks.Count==14 && masks[1]==63 && masks[6]==31,"2004 PrivilegesInfo: category n = bit n-1 (leader 63 incl. Senior, R4 31 without Senior)");
        h.Check(store.ChangeGrade(1,1,alliance,2,4).Code==1,"Leader promotes character 2 to R4 (role 6)");
        h.Check(Code(Call(2,"ApiAsSetMarkReq",new(mark){["Mark"]=2}))==1,"R4 holds the Information category: may set a marker");
        h.Check(Code(Call(2,"ApiAsPrivilegesChangeReq",new(){["PlayerId"]=P2,["Role"]=6,["Privilege"]=1,["Checked"]=false}))==LocalAllianceCodes.NoPermission,"Only the leader changes rights");
        h.Check(Code(Call(1,"ApiAsPrivilegesChangeReq",new(){["PlayerId"]=P1,["Role"]=1,["Privilege"]=1,["Checked"]=false}))==LocalAllianceCodes.BadParam,"Leader role (CanCustom 0) cannot be changed");
        Push(2);
        h.Check(Code(Call(1,"ApiAsPrivilegesChangeReq",new(){["PlayerId"]=P1,["Role"]=6,["Privilege"]=1,["Checked"]=false}))==1 &&
            Push(2).FirstOrDefault(f=>f.ApiName=="ApiAsPrivilegesInfoNtf") is {} pn && A(pn.Fields,"PrivilegesInfo").Select(D).Single(p=>N(p["Role"])==6) is var r6 && N(r6["Privileges"])==30,
            "9915 removes Information from R4: 9917 to the members with role 6 = 30");
        h.Check(Code(Call(2,"ApiAsSetMarkReq",new(mark){["Mark"]=3}))==LocalAllianceCodes.NoPermission && A(Call(1,"ApiAsDetailInfoReq")[0].Fields,"PrivilegesInfo").Select(D).Single(p=>N(p["Role"])==6) is var d6 && N(d6["Privileges"])==30,
            "Server applies the custom rights (R4 may no longer mark); 2004 returns the custom mask");
        Call(1,"ApiAsPrivilegesChangeReq",new(){["PlayerId"]=P1,["Role"]=6,["Privilege"]=1,["Checked"]=true});
        Push(1);Push(2);
        h.Check(Code(Call(2,"ApiAsEditMemberNoteReq",new(){["TargetId"]=P1,["Note"]="Leader, online evenings"}))==1 && Push(1).FirstOrDefault(f=>f.ApiName=="ApiAsEditMemberNoteNtf") is {} nn &&
            N(nn.Fields!["TargetId"])==P1 && (string)nn.Fields["Note"]! =="Leader, online evenings","2302 R4 (Personnel) writes a note: 2303 to the members");
        var list=Call(1,"ApiAsMemberListReq");
        h.Check(A(list[0].Fields,"Members").Select(D).Single(m=>N(D(m["Player"])["PlayerId"])==P1) is var ml && (string)ml["Note"]! =="Leader, online evenings" && ml["Online"] is false or true,
            "2026 member list carries AsMemberInfo.Note (and Online)");
        h.Check(Code(Call(1,"ApiAsSetApplyInformReq",new(){["IsInformOn"]=true,["PowerLimit"]=50000L,["AllianceId"]=alliance}))==1 &&
            Call(2,"ApiAsGetApplyInformReq") is [{ApiName:"ApiAsGetApplyInformAck"} ai] && ai.Fields!["IsInformOn"] is true && N(ai.Fields["PowerLimit"])==50000,
            "2230 stores the application notification, 2231 -> typed 2232 {IsInformOn, PowerLimit}");
        h.Check(Code(Call(1,"ApiAsHonorSelectReq",new(){["Season"]=1,["Chapter"]=2,["HonorTyp"]=3}))==1 && (string)Call(2,"ApiAsDetailInfoReq")[0].Fields!["HonorSelect"]! =="3_1_2",
            "2195 leader selects the honor icon; 2004 HonorSelect \"3_1_2\"");

        // ---- off: previous behaviour ----
        var plain=LocalAllianceRules.LoadCatalogue(cataloguePath,settings with{Social=null});
        using(var old=new LocalAllianceStore(h.Connection,plain,clock))
        {
            var oldWire=new LocalAllianceWire(h.Protocol,old);
            h.Check(!oldWire.Handles("ApiAsSetMarkReq") && !oldWire.Handles("ApiAsShopBuyReq") && !oldWire.IsItemApi("ApiAsShopBuyReq") &&
                h.Decode(oldWire.Reply(Req("ApiAsShopInfoReq"),(2,2),null)) is [{ApiName:"ApiAsShopInfoAck"} o] && A(o.Fields,"CanExGoods").Length==0,
                "Without local-alliance-v3: no new APIs, empty shop as before");
        }
        Console.WriteLine($"LOCAL_ALLIANCE_SOCIAL_CHECKS_PASSED={h.Count}");
    }

    // ---- inventory mode: real purchase and recycling through the inventory continuation ----
    public static void RunInventory(VerifiedNativeProtocolInput input,RecoveredNativeRules recovered)
    {
        var h=new Harness(input.SchemaPath,new VersionedProtocolAdapter(input));
        var root=Environment.GetEnvironmentVariable("ROK_LANDING_ROOT")!;var test=Environment.GetEnvironmentVariable("ROK_RETAINED_TEST_ROOT")!;
        var itemCatalog=Path.Combine(root,"data/native-hero-experience-catalog-20260927/tables.json");
        var heroCatalog=Path.Combine(root,"data/native-power-catalog-20260927/tables.json");
        var retained=VerifiedRestoredDocuments.Load(Path.Combine(test,"features/scout-exploration/20261002T094651681779Z-source/after-sql.json"));
        var codec=NativeItemDocumentCodec.FromRecoveredSchema(input,itemCatalog,retained);
        var trainingCountHistory=Environment.GetEnvironmentVariable("ROK_TRAINING_COUNT_DDL") is string ddl && Environment.GetEnvironmentVariable("ROK_TRAINING_COUNT_EXPRESSION") is string expression
            ?VerifiedNativeTrainingCountHistoryAdmission.FromCoordinatorPins(ddl,expression):null;
        var speedups=NativeBuildingSpeedups.FromConfiguration(Environment.GetEnvironmentVariable("ROK_RECOVERY_RULE_EXTENSIONS"),codec,retained,itemCatalog,recovered.CityUpgrades,recovered.Input,trainingCountHistory)
            ??throw new InvalidDataException("Configured inventory rules required");
        var hero=NativeHeroDocumentCodec.FromRecoveredSchema(input,heroCatalog,retained);
        using var progression=new NativeHeroXpTransactionStore(h.Connection,hero,codec,itemCatalog);
        progression.AdmitRetainedReadOnlyHistory(retained);progression.Initialize();progression.AdmitRetainedItemContinuation(speedups.Inventory);
        void Verify(long c){using var db=new NpgsqlConnection(h.Connection);db.Open();using var tx=db.BeginTransaction();speedups.Inventory.Verify(db,tx,c,c);tx.Rollback();}
        long Item(long c,int id)=>h.Sql("SELECT item_count FROM native_item_state WHERE character_id=$1 AND item_id=$2",c,id) is long n?n:0;
        foreach(var c in new long[]{1,2}){Verify(c);h.Check(true,"Inventory baseline verifies for character "+c);}

        var settings=LocalGameRules.Current?.Alliance??throw new InvalidDataException("alliance section required");
        var rules=LocalAllianceRules.FromTables(name=>recovered.Input.Table(name),settings);
        var clock=new ManualClock(DateTimeOffset.UtcNow);
        var alliance=Fixture(h,rules,clock,"Social Shop","SOS");
        using var store=new LocalAllianceStore(h.Connection,rules,clock);
        var wire=new LocalAllianceWire(h.Protocol,store);
        var items=recovered.Input.Table("items_items").Select(r=>r["ID"].GetInt32()).ToHashSet();
        using var rewards=new LocalRewardGranter(h.Connection,items.Contains,speedups.Inventory);
        store.Rewards=rewards;
        VersionedProtocolAdapter.GatewayFrame Req(string api,Dictionary<string,object?>? f=null)=>new(h.Protocol.ApiId(api),api,f??new Dictionary<string,object?>());
        int Code(List<VersionedProtocolAdapter.GatewayFrame> frames)=>frames.FirstOrDefault(f=>f.ApiName=="ApiCommAck")?.Fields!["Code"] is int c?c:-1;

        h.Check(store.ShopStock(1,1,1,3).Code==1,"Leader stocks 3 x goods 1 (item 34)");
        h.Sql("INSERT INTO local_alliance_donors(character_id,credits) VALUES(2,2000) ON CONFLICT(character_id) DO UPDATE SET credits=2000");
        var before=Item(2,34);
        var buy=wire.GiftItemReply(Req("ApiAsShopBuyReq",new(){["Id"]=1,["Num"]=2}),2,2);
        var head=h.Decode(buy.Head);var tail=h.Decode(buy.Tail);
        h.Check(buy.ItemEventId>0 && head is [{ApiName:"ApiResourceNtf"} rn] && A(rn.Fields,"Res").Select(D).Single() is var cr && N(cr["Type"])==6 && N(cr["Value"])==400 &&
            tail is [{ApiName:"ApiAsShopBuyAck"} ba] && A(ba.Fields,"CanBuyGoods").Select(D).Single() is var left && N(left["Num"])==1 && Item(2,34)==before+2,
            "2097 buys 2 x item 34 for 2 x 800 credits: ResourceNtf Fund 400, item booked, 2098 shows stock 1");
        Verify(2);h.Check(true,"Inventory replays the shop purchase (local-reward-r1)");
        h.Check(Code(h.Decode(wire.GiftItemReply(Req("ApiAsShopBuyReq",new(){["Id"]=1,["Num"]=1}),2,2).Head))==LocalAllianceStore.CodeFundLacking && Item(2,34)==before+2,
            "Too few credits -> GsFundNotEnough, nothing booked");
        h.Sql("UPDATE local_alliance_donors SET credits=100000 WHERE character_id=2");
        h.Check(Code(h.Decode(wire.GiftItemReply(Req("ApiAsShopBuyReq",new(){["Id"]=1,["Num"]=2}),2,2).Head))==LocalAllianceStore.CodeShopItemNotFound,"More than the stock -> AsShopItemNotFound");
        h.Check(store.ShopLog(alliance,2) is [{Character:2,ItemId:34,Num:2}],"Buy log entry for character 2");
        var recyclable=rules.Social!.Recycle.FirstOrDefault(p=>Item(2,p.Key)>0);
        if(recyclable.Key==0 && rules.Social.Recycle.FirstOrDefault(p=>items.Contains(p.Key)) is {Key:>0} grantable)
        {
            // Explicit test allocation (not a game reward): one recyclable item through the same inventory continuation.
            h.Check(rewards.Grant(2,2,"alliance-social-test","fixture:"+Guid.NewGuid().ToString("N"),[new LocalLoot(2,grantable.Key,1)]).Success,"Test allocation: 1 x recyclable item "+grantable.Key);
            recyclable=grantable;
        }
        if(recyclable.Key==0)Console.WriteLine("SKIPPED recycle check: character 2 owns no item of allianceshop_Alliancesale on this clone");
        else
        {
            var credits=store.PersonalCredits(2);var count=Item(2,recyclable.Key);
            var rec=wire.GiftItemReply(Req("ApiAsRecycleReq",new(){["ItemId"]=recyclable.Key,["ItemCnt"]=1L}),2,2);
            h.Check(rec.ItemEventId>0 && Code(h.Decode(rec.Tail))==1 && Item(2,recyclable.Key)==count-1 && store.PersonalCredits(2)==credits+recyclable.Value,
                "2125 recycles 1 x item "+recyclable.Key+" for "+recyclable.Value+" personal credits");
            Verify(2);h.Check(true,"Inventory replays the recycling");
        }
        Console.WriteLine($"LOCAL_ALLIANCE_SOCIAL_INVENTORY_CHECKS_PASSED={h.Count}");
    }
}
