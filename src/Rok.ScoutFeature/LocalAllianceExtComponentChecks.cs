using System.Collections;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Npgsql;
using Rok.Inventory;
using Rok.Persistence;
using Rok.Progression;
using Rok.ProtocolInputs;

// Real-database component checks for local-alliance-ext-v1 (technique, warehouse, gifts,
// alliance mail) and the local-lgim-v1 member notices, with characters 1 and 2 of the
// parent database on an owned test clone only. Every produced frame is decoded with the
// original descriptor and checked for required fields and the fields the original Lua
// callbacks read (AllianceResearchHandler, AllianceGiftHandler, AllianceHandler).
public static class LocalAllianceExtComponentChecks
{
    private const string Parent="rok_dgwt_7ef75904134f4c14a5c74f689ded7ef3";
    private const long P1=1_000_001,P2=1_000_002;
    private static readonly string[] Reset=
    [
        "DELETE FROM local_alliance_big_gifts","DELETE FROM local_alliance_gifts","DELETE FROM local_alliance_gift_state",
        "DELETE FROM local_alliance_res_history","DELETE FROM local_alliance_resources","DELETE FROM local_alliance_donations",
        "DELETE FROM local_alliance_donors","DELETE FROM local_alliance_tech_state","DELETE FROM local_alliance_techniques",
        "DELETE FROM local_alliance_helps","DELETE FROM local_alliance_help_requests","DELETE FROM local_alliance_events","DELETE FROM local_chat_messages",
        "DELETE FROM local_alliance_invites","DELETE FROM local_alliance_applications","DELETE FROM local_alliance_members"
    ];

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
        }
        public void Check(bool value,string why){if(!value)throw new InvalidDataException("Alliance extension check failed: "+why);Count++;Console.WriteLine("ok "+Count+" "+why);}
        public object? Sql(string sql,params object?[] values)
        {
            using var db=Data.OpenConnection();using var c=new NpgsqlCommand(sql,db);
            foreach(var v in values)c.Parameters.AddWithValue(v??DBNull.Value);return c.ExecuteScalar();
        }
        public long Long(string sql,params object?[] values)=>Convert.ToInt64(Sql(sql,values));
        public long Res(long character,string kind)=>Long("SELECT amount FROM resources WHERE character_id=$1 AND kind=$2",character,kind);
        // Every frame: exact decode, every descriptor-required field present (recursively).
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
    // Mirror of the client lookup AllianceGiftHandler.GiftTypeConfig (Proto 3, ls.dat 1.1.12.20): pairs over
    // GameDatas.alliancegift_Gift, keyed by row.GiftType, first row per type kept. Node.GiftId indexes this table
    // (GetNormalGiftName L505 .LC_N, GetGiftQuality L198 .GiftType, GetGiftPic .GiftPic).
    private static Dictionary<long,(long GiftType,string LcN,string GiftPic)> ClientGiftTypeConfig(string cataloguePath)
    {
        using var doc=JsonDocument.Parse(File.ReadAllBytes(cataloguePath));
        var table=doc.RootElement.GetProperty("tables").EnumerateArray().Single(t=>t.GetProperty("name").GetString()=="alliancegift_Gift");
        var columns=table.GetProperty("columns").EnumerateArray().Select(c=>c.GetProperty("name").GetString()!).ToList();
        int type=columns.IndexOf("GiftType"),name=columns.IndexOf("LC_N"),pic=columns.IndexOf("GiftPic");
        var result=new Dictionary<long,(long,string,string)>();
        foreach(var row in table.GetProperty("rows").EnumerateArray())
            result.TryAdd(row[type].GetInt64(),(row[type].GetInt64(),row[name].GetString()??"",row[pic].GetString()??""));
        return result;
    }

    private static (LocalAllianceStore Store,LocalAllianceWire Wire,LocalAllianceRules Rules) Open(Harness h,LocalAllianceRules rules,ManualClock clock)
    {
        var store=new LocalAllianceStore(h.Connection,rules,clock);
        return(store,new LocalAllianceWire(h.Protocol,store),rules);
    }
    private static long Fixture(Harness h,LocalAllianceRules rules,ManualClock clock,string name,string abbr)
    {
        new LocalAllianceStore(h.Connection,rules,clock).Dispose();
        foreach(var sql in Reset)h.Sql(sql);
        h.Sql("UPDATE local_alliances SET disbanded_ms=coalesce(disbanded_ms,$1)",clock.Now.ToUnixTimeMilliseconds());
        foreach(var c in new long[]{1,2})
        {
            h.Sql("UPDATE resources SET amount=100000 WHERE character_id=$1 AND kind='gems'",c);
            foreach(var k in new[]{"food","wood","stone","gold"})h.Sql("UPDATE resources SET amount=5000000 WHERE character_id=$1 AND kind=$2",c,k);
        }
        using var store=new LocalAllianceStore(h.Connection,rules,clock);
        var created=store.Create(1,1,name,abbr,"1",1,"ext",true,1,0);
        h.Check(created.Code==1 && store.Apply(2,2,created.AllianceId,false).Code==1,"Fixture: character 1 founds "+abbr+", character 2 joins (R1)");
        return created.AllianceId;
    }

    // ---- core mode: no inventory (items refused), everything else end to end ----
    public static void Run(string cataloguePath,string schemaPath)
    {
        var h=new Harness(schemaPath);
        var settings=LocalGameRules.Current?.Alliance??throw new InvalidDataException("alliance section required");
        h.Check(settings.Ext is {Revision:"local-alliance-ext-v1",Technique:true,Critical:true,TechniqueBuffs:true,Warehouse:true,Gifts:true,GiftsFromFakePayment:true,
            GiftIncludeBuyer:true,Mail:true,MailMinRank:4} ext0 && ext0.IncomePerHour[1]==20000 && ext0.InitialResources[6]==20000 && ext0.BigChestLoots.Count==6,
            "Config enables local-alliance-ext-v1 (technique, warehouse, gifts, mail)");
        using(var none=JsonDocument.Parse("{\"enabled\":true}"))h.Check(LocalAllianceExtSettings.Load(none.RootElement) is null,"Without the sub-sections the extension stays off");
        var rules=LocalAllianceRules.LoadCatalogue(cataloguePath,settings);var ext=rules.Ext!;
        var r10101=ext.Row(101,1)!;
        h.Check(ext is {DonateMaxCdSeconds:36000,DonateEachCdSeconds:1800,Critical2:30,Critical5:15,Critical10:5,GemIncrease:10,GemLimit:200,DonatePoints:100,SoloFund:100},
            "Original alliancetechnique_const values");
        h.Check(r10101 is {Fund:10000,DonateGem:10,GetTp:200,TechniquePoint:150000,DonateType:1,DonateValue:1000,CostSeconds:7200,BuffType:3001} && Math.Abs(r10101.BuffValue-0.005)<1e-12 &&
            ext.MaxLevel[101]==5 && ext.Techniques.Count==460 && ext.Row(105,1)!.Pre.Length==4,"Original alliancetechnique_technique rows (460, 10101, prerequisites of 10501)");
        h.Check(ext.WarehouseLimits[1]==1_000_000 && ext.WarehouseLimits[3]==750_000 && ext.GiftLevels.Count==50 && ext.GiftLevels[1] is {LevelMax:50000,BoxMax:2000000,BoxType:1} &&
            ext.GiftFor(2,1)!.Id==51 && ext.GiftFor(2,1)!.LevelPoint==50 && ext.Gacha[ext.GiftFor(2,1)!.GachaId].Length>0,"Original gift levels, gift rows and gacha (Gift 51 = bundle LV2 at gift level 1)");
        h.Check(ext.GemPrice(r10101,0)==10 && ext.GemPrice(r10101,5)==60 && ext.GemPrice(r10101,100)==200 && ext.Boom(0)==10 && ext.Boom(5)==5 && ext.Boom(20)==2 && ext.Boom(50)==1,
            "Gem price min(DonateGem+n*10,200) and critical bands 5/15/30 %");
        using(var schema=JsonDocument.Parse(File.ReadAllBytes(schemaPath)))
        {
            var codes=schema.RootElement.GetProperty("enums").GetProperty(".ErrorCode");
            h.Check(codes.GetProperty("GsNewAllicanceDonateCD").GetInt32()==LocalAllianceStore.CodeDonateCd && codes.GetProperty("AsAllicanceDonateScoreLimit").GetInt32()==LocalAllianceStore.CodeDonateLimit &&
                codes.GetProperty("AsNoGiftCanGet").GetInt32()==LocalAllianceStore.CodeNoGift,"Error codes equal the original descriptor");
        }

        var clock=new ManualClock(DateTimeOffset.UtcNow);
        var alliance=Fixture(h,rules,clock,"Ext Alpha","EXA");
        var (store,wire,_)=Open(h,rules,clock);
        var roll=99;store.Random=_=>roll;
        VersionedProtocolAdapter.GatewayFrame Req(string api,Dictionary<string,object?>? f=null)=>new(h.Protocol.ApiId(api),api,f??new Dictionary<string,object?>());
        List<VersionedProtocolAdapter.GatewayFrame> Call(long c,string api,Dictionary<string,object?>? f=null)=>h.Decode(wire.Reply(Req(api,f),(c,c),null));
        int Code(List<VersionedProtocolAdapter.GatewayFrame> frames)=>frames.LastOrDefault(f=>f.ApiName=="ApiCommAck")?.Fields!["Code"] is int c?c:-1;
        var cursors=new Dictionary<long,long>{[1]=store.EventWatermark(1),[2]=store.EventWatermark(2)};
        List<VersionedProtocolAdapter.GatewayFrame> Push(long c){var d=wire.Deliver(c,cursors[c]);cursors[c]=d.Cursor;return h.Decode(d.Bytes);}
        long NowS()=>clock.Now.ToUnixTimeMilliseconds()/1000;

        // ---- A3 technique info (AllianceResearchHandler._BuildResearchInfo reads DonateTm/DonateCDTs/DailyDonatePoints/List) ----
        var info=Call(2,"ApiAsTechniqueInfoReq");
        h.Check(info is [{ApiName:"ApiAsTechniqueInfoAck"} i0] && N(i0.Fields!["DonateTm"])==0 && N(i0.Fields!["DonateCDTs"])==0 && A(i0.Fields,"List").Length==0,
            "2077 -> 2078 for a new alliance: DonateTm 0, DonateCDTs 0 (all chances), empty List");

        // ---- donation ----
        var food2=h.Res(2,"food");
        var donated=Call(2,"ApiAsTechDonateReq",new(){["Type"]=101,["Level"]=0,["DonateType"]=1,["Kind"]=0});
        h.Check(donated is [{ApiName:"ApiResourceNtf"},{ApiName:"ApiAsTechDonateAck"} d1] && N(d1.Fields!["IncPoint"])==200 && N(d1.Fields!["IncFund"])==100 &&
            N(d1.Fields!["BoomTm"])==1 && N(d1.Fields!["DonateCDTs"])==NowS()+1800 && N(d1.Fields!["DailyDonatePoints"])==100 &&
            N(D(d1.Fields!["TechNode"])["SciencePoint"])==200 && N(D(d1.Fields!["TechNode"])["Level"])==0 && N(D(d1.Fields!["TechNode"])["Type"])==101,
            "2080 normal donation: wallet + 2081 {TechNode 101 L0 200 points, IncPoint 200, IncFund 100, BoomTm 1, CD +1800 s, daily 100}");
        h.Check(h.Res(2,"food")==food2-1000,"Donation costs DonateValue 1000 food");
        roll=0;
        var crit=Call(2,"ApiAsTechDonateReq",new(){["Type"]=101,["Level"]=0,["DonateType"]=1,["Kind"]=0});
        h.Check(crit is [_, {ApiName:"ApiAsTechDonateAck"} d2] && N(d2.Fields!["BoomTm"])==10 && N(d2.Fields!["IncPoint"])==2000 && N(D(d2.Fields!["TechNode"])["SciencePoint"])==2200 &&
            N(d2.Fields!["DailyDonatePoints"])==1100,"Critical roll: BoomTm 10 multiplies points (2000) and contribution");
        roll=99;
        for(var n=2;n<20;n++)Call(2,"ApiAsTechDonateReq",new(){["Type"]=101,["Level"]=0,["DonateType"]=1,["Kind"]=0});
        h.Check(Code(Call(2,"ApiAsTechDonateReq",new(){["Type"]=101,["Level"]=0,["DonateType"]=1,["Kind"]=0}))==LocalAllianceStore.CodeDonateCd &&
            h.Long("SELECT count(*) FROM local_alliance_donations WHERE character_id=2 AND kind=1")==20,"20 donation chances (36000/1800 s); the 21st -> GsNewAllicanceDonateCD");
        var gems2=h.Res(2,"gems");
        var gem1=Call(2,"ApiAsTechDonateReq",new(){["Type"]=101,["Level"]=0,["DonateType"]=2,["Kind"]=0});
        var gem2=Call(2,"ApiAsTechDonateReq",new(){["Type"]=101,["Level"]=0,["DonateType"]=2,["Kind"]=0});
        h.Check(gem1 is [_, {ApiName:"ApiAsTechDonateAck"} g1] && N(g1.Fields!["DonateTm"])==1 && gem2 is [_, {ApiName:"ApiAsTechDonateAck"} g2] && N(g2.Fields!["DonateTm"])==2 &&
            h.Res(2,"gems")==gems2-10-20,"Gem donations ignore the chances; price 10, then 20 (DonateTm = gem donations today)");
        h.Check(Code(Call(2,"ApiAsTechDonateReq",new(){["Type"]=101,["Level"]=3,["DonateType"]=1,["Kind"]=0}))==LocalAllianceStore.CodeDonateLimit,"Stale level -> AsAllicanceDonateScoreLimit");
        h.Check(Code(Call(1,"ApiAsTechDonateReq",new(){["Type"]=105,["Level"]=0,["DonateType"]=1,["Kind"]=0}))==LocalAllianceStore.CodeDonateLimit,"Locked technique (10501 needs 101..104 level 1) refused");
        var afterInfo=Call(2,"ApiAsTechniqueInfoReq")[0];
        h.Check(N(afterInfo.Fields!["DonateTm"])==2 && N(afterInfo.Fields!["DonateCDTs"])==NowS()+36000 && A(afterInfo.Fields,"List") is [var node] && N(D(node)["SciencePoint"])==6200,
            "2078 after donations: DonateTm 2, DonateCDTs = now+36000 s, node 101 with 6200 points");
        Push(1);Push(2);

        // ---- full donation, research start, warehouse ----
        h.Sql("UPDATE local_alliance_techniques SET points=$2 WHERE alliance_id=$1 AND type=101",alliance,r10101.TechniquePoint-100);
        var fill=Call(1,"ApiAsTechDonateReq",new(){["Type"]=101,["Level"]=0,["DonateType"]=2,["Kind"]=0});
        h.Check(fill is [_, {ApiName:"ApiAsTechDonateAck"} f1] && N(f1.Fields!["IncPoint"])==100 && N(D(f1.Fields!["TechNode"])["SciencePoint"])==r10101.TechniquePoint,"Last donation is capped at TechniquePoint");
        var full=Push(2);
        h.Check(full.Any(f=>f.ApiName=="ApiAsTechniqueFullNtf" && N(f.Fields!["Type"])==101) && full.Any(f=>f.ApiName=="ApiAsResNtf" && N(f.Fields!["AllianceId"])==alliance),
            "Members get 2086 ApiAsTechniqueFullNtf and 2088 ApiAsResNtf (fund)");
        h.Check(Code(Call(1,"ApiAsTechDonateReq",new(){["Type"]=101,["Level"]=0,["DonateType"]=1,["Kind"]=0}))==LocalAllianceStore.CodeDonateLimit,"Full technique accepts no donation");
        var stock=Call(1,"ApiAsWarehouseReq")[0];
        long Stock(VersionedProtocolAdapter.GatewayFrame f,int type)=>A(f.Fields,"Res").Select(D).Where(r=>N(r["Type"])==type).Select(r=>N(r["Value"])).Single();
        h.Check(stock.ApiName=="ApiAsWarehouseAck" && Stock(stock,6)==20000+23*100 && Stock(stock,1)==100000 && A(stock.Fields,"Res").Length==5 &&
            A(stock.Fields,"ResSpeed").Select(D).Any(r=>N(r["Type"])==1 && N(r["Value"])==20000) && A(stock.Fields,"ResLimit").Select(D).Any(r=>N(r["Type"])==3 && N(r["Value"])==750000),
            "2051 -> 2052: initial resources + 100 fund per donation, income per hour, original limits");
        h.Check(Code(Call(2,"ApiAsTechniqueUpgradeReq",new(){["Type"]=101}))==LocalAllianceCodes.NoPermission,"R1 may not start research (alliance_official_player Research = R4+)");
        var start=clock.Now.ToUnixTimeMilliseconds();
        h.Check(Code(Call(1,"ApiAsTechniqueUpgradeReq",new(){["Type"]=101}))==1,"2076 owner starts research -> ApiCommAck OK");
        var started=Push(2);
        h.Check(started.Any(f=>f.ApiName=="ApiAsTechniqueNodeNtf" && N(f.Fields!["Type"])==101 && N(f.Fields!["StartTime"])==start && N(f.Fields!["EndTime"])==start+7_200_000),
            "2079 to members: StartTime/EndTime in ms, CostTime 7200 s");
        var hist=Call(1,"ApiAsWarehouseReq")[0];
        h.Check(Stock(hist,6)==20000+2300-10000 && A(hist.Fields,"History").Select(D).Any(x=>N(x["EventType"])==4 && N(x["SubType"])==101 && N(x["PlayerId"])==P1),
            "Research pays Fund 10000 from the warehouse; history AsResEventTechnique");
        h.Sql("INSERT INTO local_alliance_techniques(alliance_id,type,level,points,rule_revision) VALUES($1,102,0,$2,'component') ON CONFLICT DO NOTHING",alliance,ext.Row(102,1)!.TechniquePoint);
        h.Check(Code(Call(1,"ApiAsTechniqueUpgradeReq",new(){["Type"]=102}))==LocalAllianceCodes.ApiForbid,"One research per alliance at a time");
        h.Check(Code(Call(2,"ApiAsTechDonateReq",new(){["Type"]=101,["Level"]=0,["DonateType"]=1,["Kind"]=0}))==LocalAllianceStore.CodeDonateLimit,"No donation to a running research");

        // ---- persistence, completion, buffs ----
        store.Dispose();(store,wire,_)=Open(h,rules,clock);store.Random=_=>roll;
        h.Check(store.TechNode(alliance,101) is {Level:0,End:>0},"Running research survives a store restart");
        clock.Now=clock.Now.AddMilliseconds(7_200_000-1);
        h.Check(store.CompleteDueTechniques()==0,"No completion before EndTime");
        clock.Now=clock.Now.AddMilliseconds(1);
        var done=Push(2);
        h.Check(done.Any(f=>f.ApiName=="ApiAsTechniqueNodeNtf" && N(f.Fields!["Level"])==1 && N(f.Fields!["EndTime"])==0 && N(f.Fields!["SciencePoint"])==0) &&
            store.TechNode(alliance,101) is {Level:1,Points:0,Start:0,End:0},"Delivery completes the due research: 2079 Level 1, times 0 (client EVENT_AS_RESEARCH_DONE)");
        var buff=done.FirstOrDefault(f=>f.ApiName=="ApiBuffNtf");
        h.Check(buff is not null && (string)buff.Fields!["Key"]! ==LocalAllianceStore.BuffSourceKey &&
            A(D(buff.Fields!["Buff"]),"Nodes").Select(D).Any(x=>N(x["Type"])==3001 && Math.Abs(Convert.ToDouble(x["Vf"])-0.005)<1e-12),"Members get ApiBuffNtf alliance_technique {3001: 0.005}");
        h.Check(store.BuffEntries(2).Single() is {BuffType:3001,Source:LocalAllianceStore.BuffSourceKey} && store.BuffEntries(999_999).Length==0,"LocalBuffs source: completed level row of the member's alliance");
        h.Check(h.Decode(wire.LoginBootstrap(2)).Any(f=>f.ApiName=="ApiBuffNtf"),"Login bootstrap carries the alliance technique buffs");
        h.Check(Code(Call(2,"ApiAsTechDonateReq",new(){["Type"]=101,["Level"]=1,["DonateType"]=2,["Kind"]=0}))==-1,"Donations continue with level 2 (row 10102)");

        // ---- local-alliance-member-cap-v1: cap = 50 + 5 x (fortress + sub fortress) + floor(flags / 10) + technique buff 14001 ----
        h.Check(rules.MemberCapGrows && rules.MemberCapOf(0,0,0) is {Total:50,Base:50} && rules.MemberCapOf(1,0,0).Total==55 && rules.MemberCapOf(0,19,0).Total==51 &&
            rules.MemberCapOf(3,0,0).Total==65 && rules.MemberCapOf(1,25,40) is {Total:97,Center:5,Flags:2,Technique:40},
            "Member cap formula of AllianceHandler.GetMemberMaxCnt (AllianceData MemberBaseCnt 50, CenterAddMember 5, AddMemberNeedFlagNum 10)");
        h.Check(ext.Techniques.Values.Where(r=>r.BuffType==LocalAllianceRules.MemberCapBuff).Select(r=>r.Type).Distinct().OrderBy(t=>t).SequenceEqual([202,217]) &&
            Math.Abs(ext.Row(202,5)!.BuffValue-10)<1e-9 && Math.Abs(ext.Row(217,10)!.BuffValue-30)<1e-9,"Buff 14001 only in R22 (202, max +10) and R36 (217, max +30)");
        using(var bad=JsonDocument.Parse("{\"enabled\":true,\"technique\":{\"enabled\":true,\"critical\":true,\"buffs\":true,\"testPointFactor\":0},\"warehouse\":{\"enabled\":true}}"))
        {
            var aidRefused=false;try{LocalAllianceExtSettings.Load(bad.RootElement);}catch(InvalidDataException){aidRefused=true;}
            h.Check(aidRefused && ext.Settings is {TechniquePointFactor:1,TechniqueCostFactor:1.0},"Test aids testPointFactor/testCostFactor: default 1 (original), out of range refused");
        }
        h.Check(store.MemberCap(alliance) is {Total:50,Technique:0},"New alliance: cap 50 (101 level 1 has no buff 14001)");
        var capRules=LocalAllianceRules.LoadCatalogue(cataloguePath,settings with{Ext=settings.Ext! with{TechniquePointFactor=100_000,TechniqueCostFactor=0.001}});
        using(var capStore=new LocalAllianceStore(h.Connection,capRules,clock))
        {
            var (capLevels,_)=LocalAllianceTechniqueFixture.Complete(capStore,c=>c,alliance,1,[2,1],[(202,5)],
                end=>{if(clock.Now.ToUnixTimeMilliseconds()<end)clock.Now=DateTimeOffset.FromUnixTimeMilliseconds(end);});
            h.Check(capLevels==5 && capStore.TechNode(alliance,202).Level==5,"R22 levels 1..5 researched through donations and research (fixture helper)");
        }
        h.Check(store.MemberCap(alliance) is {Total:60,Technique:10},"R22 level 5 (buff 14001 = 10) -> cap 60");
        var capPush=Push(2);
        h.Check(capPush.Where(f=>f.ApiName=="ApiAsProfileNtf").Select(f=>N(f.Fields!["MemberCntMax"])).LastOrDefault()==60,"Members get ApiAsProfileNtf MemberCntMax 60 after the capacity research");
        using(var capOff=new LocalAllianceStore(h.Connection,LocalAllianceRules.LoadCatalogue(cataloguePath,settings with{MemberCapRevision=null}),clock))
            h.Check(capOff.MemberCap(alliance) is {Total:50,Technique:0},"Without alliance.memberCap: fixed cap 50 (previous behaviour)");
        Push(1);

        // ---- recommend and ranking ----
        h.Check(Code(Call(1,"ApiAsSetTechniqueRecommend",new(){["Type"]=103,["RecommendType"]=1}))==1 && Push(2).Any(f=>f.ApiName=="ApiAsTechniqueRecommendNtf" && N(f.Fields!["Recommend"])==103),
            "2084 recommend (Research permission) -> 2085 to members");
        h.Check(Code(Call(2,"ApiAsSetTechniqueRecommend",new(){["Type"]=104,["RecommendType"]=1}))==LocalAllianceCodes.NoPermission,"R1 cannot recommend");
        var rank=Call(1,"ApiAsRankInAllianceReq",new(){["List"]=new List<object?>{1,3}});
        h.Check(rank is [{ApiName:"ApiAsRankInAllianceAck"} rk] && A(rk.Fields,"List").Length==2 &&
            A(D(A(rk.Fields,"List")[1]),"RankList").Select(D).First() is var top && N(top["PlyId"])==P2 && N(top["Point"])>=2200,"2082 -> 2083 donation ranking (character 2 first)");

        // ---- warehouse accrual ----
        var before=Stock(Call(1,"ApiAsWarehouseReq")[0],1);
        clock.Now=clock.Now.AddHours(1);
        h.Check(Stock(Call(1,"ApiAsWarehouseReq")[0],1)==Math.Min(1_000_000,before+20000),"Warehouse food grows 20000 per hour up to the limit");
        h.Check(Call(1,"ApiAsHarvestResReq") is [{ApiName:"ApiAsHarvestResAck"}],"2054 -> 2055 answers with the warehouse");

        // ---- A4 gifts (core: creation, list, pushes, refusal without inventory) ----
        var cleanup=Push(1).Concat(Push(2)).ToArray();
        var packageRow=new Dictionary<string,JsonElement>{["Title"]=JsonSerializer.SerializeToElement("LC_EVENT_IAP_ACTIVITY2_BUNDLE1_NAME"),["Tab"]=JsonSerializer.SerializeToElement("LC_EVENT_IAP_ACTIVITY2_NAME")};
        var package=new LocalIapPackage(1000011,3,1,"x",1050,1,86400,[(4,2,1),(2,36,8)],packageRow);
        LocalAllianceHooks.Purchased=(c,p,k)=>store.OnPurchase(c,p,k);
        LocalAllianceHooks.Purchased(1,package,"component-a");
        h.Check(h.Long("SELECT count(*) FROM local_alliance_gifts WHERE source='iap' AND alliance_id=$1",alliance)==2,"Purchase hook: {asgift,2,1} -> one gift for each member incl. buyer");
        h.Check(store.OnPurchase(1,package,"component-a")==0,"Same purchase key creates nothing twice");
        var newGift=Push(2).FirstOrDefault(f=>f.ApiName=="ApiAsNewGiftNodeNtf");
        var clientGifts=ClientGiftTypeConfig(cataloguePath);
        h.Check(newGift is not null && N(newGift.Fields!["AllianceId"])==alliance && D(newGift.Fields!["Node"]) is var gn && N(gn["GiftId"])==2 && (string)gn["PlayerName"]! !="" &&
            N(gn["PackageId"])==1000011 && Math.Abs(N(gn["StartTime"])-clock.Now.ToUnixTimeMilliseconds())<1000 && (string)gn["Title"]! =="LC_EVENT_IAP_ACTIVITY2_BUNDLE1_NAME" &&
            h.Long("SELECT gift_id FROM local_alliance_gifts WHERE source='iap' AND alliance_id=$1 LIMIT 1",alliance)==51,
            "2074 ApiAsNewGiftNodeNtf: AllianceId (NetCallbacks routing), GiftId 2 = GiftType (row 51 stays server-side), buyer name, StartTime ms, package title");
        h.Check(clientGifts.TryGetValue(N(D(newGift!.Fields!["Node"])["GiftId"]),out var purchaseCfg) && purchaseCfg.LcN=="LC_ALLIANCE_GIFT_PURCHASEBUNDLE_LV2" && purchaseCfg.GiftType is >=1 and <=6,
            "Client lookup AllianceGiftHandler.GiftTypeConfig[Node.GiftId] (alliancegift_Gift keyed by GiftType): LC_N (GetNormalGiftName L505) and GiftType (GetGiftQuality L198) present");
        var giftAck=Call(2,"ApiAsGiftReq");
        h.Check(giftAck is [{ApiName:"ApiAsGiftAck"} ga] && D(ga.Fields!["Info"]) is var gi && N(gi["GiftLevel"])==1 && N(gi["ProgressMax"])==50000 && N(gi["GiftProgressMax"])==2000000 &&
            N(gi["AllianceId"])==alliance && A(ga.Fields,"MemberGifts").Length==1 && A(ga.Fields,"BigGifts").Length==0,"2065 -> 2066 {Info level 1 with AllianceId, 1 member gift, no big gift}");
        var giftId=N(D(A(giftAck[0].Fields,"MemberGifts")[0])["Id"]);
        store.Rewards=new LocalRewardGranter(h.Connection,_=>true,null);
        var refused=h.Decode(wire.GiftItemReply(Req("ApiAsOpenGiftReq",new(){["Ids"]=new List<object?>{(uint)giftId}}),2,2) is var rr?rr.Head.Concat(rr.Tail).ToArray():null);
        h.Check(Code(refused)==LocalAllianceStore.CodeNoGift && store.Gift(giftId) is {Opened:null},"Without the inventory continuation an item gift stays closed (AsNoGiftCanGet)");
        h.Sql("UPDATE local_alliance_gifts SET created_ms=created_ms-$2 WHERE id=$1",giftId,LocalAllianceExtRules.GiftLifetimeMs);
        var expired=h.Decode(wire.GiftItemReply(Req("ApiAsOpenGiftReq",new(){["Ids"]=new List<object?>{(uint)giftId}}),2,2).Tail);
        h.Check(expired is [{ApiName:"ApiAsOpenGiftAck"} ex] && A(ex.Fields,"Expired").Select(N).SequenceEqual([giftId]) && A(ex.Fields,"Gifts").Length==0,"Gift older than 24 h (GIFTLOSETIME) -> Expired");
        var deleted=Call(2,"ApiAsDeleteGiftReq");
        h.Check(deleted is [{ApiName:"ApiAsDeleteGiftAck"} del] && A(del.Fields,"MemberGifts").Length==0 && h.Long("SELECT count(*) FROM local_alliance_gifts WHERE id=$1 AND deleted_ms IS NOT NULL",giftId)==1,
            "2071 -> 2072 removes expired gifts");
        h.Check(Code(h.Decode(wire.GiftItemReply(Req("ApiAsOpenBigGiftReq"),2,2).Head))==LocalAllianceStore.CodeNoGift,"2069 without a big gift -> AsNoGiftCanGet");
        h.Check(store.OnBarbarianKilled(1,41,"k1")==0,"Barbarian interface: unconfigured level 41 -> nothing");
        // Shipped barbarianGiftTypes (own rule gift-fix-001, alliance.md): every barbarian level 1..40 has a gift type whose
        // client row exists exactly where the Lua indexes it: GiftTypeConfig[GiftType] with LC_N and GiftPic (alliancegift_Gift).
        var shippedBarbarian=settings.Ext!.BarbarianGiftTypes;
        h.Check(shippedBarbarian.Count==40 && Enumerable.Range(1,40).All(l=>shippedBarbarian.TryGetValue(l,out var t) && t==7+(l-1)/8),
            "Shipped barbarianGiftTypes: level 1-8 -> 7, 9-16 -> 8, 17-24 -> 9, 25-32 -> 10, 33-40 -> 11 (barbarian fort gift types 1-5)");
        h.Check(shippedBarbarian.Values.Distinct().All(t=>clientGifts.TryGetValue(t,out var cfg) && cfg.LcN.StartsWith("LC_ALLIANCE_GIFT_BARBARIANFORT_LV",StringComparison.Ordinal) &&
                cfg.GiftPic!="" && ext.GiftFor(t,1) is {} row && ext.Gacha[row.GachaId].Length>0),
            "Every configured barbarian gift type resolves to client GiftTypeConfig[GiftType] (LC_N, GiftPic) and a server gift row with gacha");
        var shippedGifts=store.OnBarbarianKilled(1,1,"shipped-1");
        var shippedPush=Push(2).Where(f=>f.ApiName=="ApiAsNewGiftNodeNtf").Select(f=>D(f.Fields!["Node"])).ToArray();
        var shippedList=A(Call(2,"ApiAsGiftReq")[0].Fields,"MemberGifts").Select(D).ToArray();
        h.Check(shippedGifts>=2 && shippedPush.Length==1 && N(shippedPush[0]["GiftId"])==7 && clientGifts.ContainsKey(N(shippedPush[0]["GiftId"])) &&
                shippedList.Length>0 && shippedList.All(g=>clientGifts.ContainsKey(N(g["GiftId"]))),
            "Shipped rule: barbarian level 1 -> 2074 Node.GiftId 7 and every 2066 MemberGifts GiftId is a GiftTypeConfig key");
        Push(1);
        // Barbarian kill with a configured gift type (barbarianGiftTypes {5: 2}): the hook as wired in Program.cs and called
        // by the combat tick once per won battle (key = battle id) creates one gift for every member, idempotent per key.
        var barbarianRules=LocalAllianceRules.LoadCatalogue(cataloguePath,settings with{Ext=settings.Ext! with{BarbarianGiftTypes=new Dictionary<int,int>{[5]=2}}});
        using(var barbarianStore=new LocalAllianceStore(h.Connection,barbarianRules,clock))
        {
            var oldHook=LocalAllianceHooks.BarbarianKilled;
            LocalAllianceHooks.BarbarianKilled=barbarianStore.OnBarbarianKilled;
            var members=h.Long("SELECT count(*) FROM local_alliance_members WHERE alliance_id=$1",alliance);
            var killGifts=LocalAllianceHooks.BarbarianKilled(1,5,"910001");
            h.Check(killGifts==members && members>=2 && h.Long("SELECT count(*) FROM local_alliance_gifts WHERE source='barbarian' AND source_key='barbarian:910001#0' AND gift_type=2 AND alliance_id=$1",alliance)==members,
                "Barbarian kill level 5 with barbarianGiftTypes {5:2} -> one gift type 2 for every member (source barbarian, key battle id)");
            h.Check(LocalAllianceHooks.BarbarianKilled(1,5,"910001")==0 && LocalAllianceHooks.BarbarianKilled(1,4,"910002")==0,
                "Same battle key creates nothing twice; unconfigured level 4 -> nothing");
            h.Check(Push(2).Where(f=>f.ApiName=="ApiAsNewGiftNodeNtf").Select(f=>N(D(f.Fields!["Node"])["GiftId"])).SequenceEqual([2L]) && clientGifts.ContainsKey(2),
                "Barbarian gift pushes 2074 to the other member with Node.GiftId 2 (GiftType, client GiftTypeConfig key)");
            LocalAllianceHooks.BarbarianKilled=oldHook;
        }

        // ---- alliance mail (R4+ to all members, AllianceBox) ----
        var mailRules=LocalMailRules.Load(Environment.GetEnvironmentVariable("ROK_LOCAL_GAME_RULES"))??throw new InvalidDataException("mail section required");
        using var mail=new LocalMailStore(h.Connection,mailRules,LocalMailCatalogue.Load(cataloguePath),h.Protocol.Encode);
        var mailWire=new LocalMailWire(h.Protocol,mail);
        LocalMailStore.AllianceResolver=store.MailTarget;
        var mailFields=new Dictionary<string,object?>{["Receiver"]="alliance_"+alliance,["Title"]="Rally",["Body"]=mailWire.PlayerBody("Gather at the flag"),
            ["SenderInfo"]="{}",["ReceiverInfo"]="{\"Name\":\"x\",\"ShowIcon\":\"img_icon_AlliReport\",\"GroupMail\":true,\"Evil\":1}"};
        var box2=mail.Page(2,"AllianceBox",0,50).Mails.Length;var sent1=mail.Page(1,"Sent",0,50).Mails.Length;
        var sentMail=h.Decode(mailWire.Handle(Req("ApiMailSendGroupReq",mailFields),1).Bytes);
        h.Check(Code(sentMail)==1,"7924 ApiMailSendGroupReq to alliance_<id> by the owner -> OK");
        var got=mail.Page(2,"AllianceBox",0,50).Mails;
        h.Check(got.Length==box2+1 && got[^1] is {Type:"Player",Box:"AllianceBox",Title:"Rally"} m2 && m2.Receiver=="alliance_"+alliance && m2.SenderInfo.Contains("\"AllianceId\":"+alliance) &&
            !m2.ReceiverInfo.Contains("Evil") && mail.Page(1,"AllianceBox",0,50).Mails.Any(m=>m.Title=="Rally"),"Every member incl. sender gets an AllianceBox copy (type Player, MailPlayer body)");
        h.Check(AllianceMailRendersAsPlayerMail(h,mailWire,got[^1],"Rally","Gather at the flag",alliance),
            "AllianceBox copy renders like PlayerMail: Type Player (not template type Alliance), MailPlayer.Content, SenderInfo Name/Avatar/Abbr/SenderId, ReceiverInfo ShowIcon/GroupMail");
        var sent=mail.Page(1,"Sent",0,50).Mails;
        h.Check(sent.Length==sent1+1 && sent[^1] is {Type:"Player",Box:"Sent",Title:"Rally"} s1 && s1.Receiver=="alliance_"+alliance &&
            s1.ReceiverInfo.Contains("img_icon_AlliReport") && s1.ReceiverInfo.Contains("\"GroupMail\":true") && mail.Page(2,"Sent",0,50).Mails.All(m=>m.Title!="Rally"),
            "Sender gets a Sent copy (GroupMail ReceiverInfo, alliance name); receivers do not");
        h.Check(h.Decode(mailWire.Push(mail.EventsAfter(2,0).Last()))[0].ApiName=="ApiMailNtf","Push uses the mail outbox (ApiMailNtf)");
        // Persistence: a fresh store (server restart) returns the same rows; legacy type "Alliance" rows are retyped on start.
        h.Sql("UPDATE local_mails SET mail_type='Alliance' WHERE id=$1",got[^1].Id);
        using(var restarted=new LocalMailStore(h.Connection,mailRules,LocalMailCatalogue.Load(cataloguePath),h.Protocol.Encode))
            h.Check(restarted.Page(2,"AllianceBox",0,50).Mails is var again && again.Length==got.Length && again[^1] is {Type:"Player",Title:"Rally"} r2 && r2.Id==got[^1].Id &&
                restarted.Page(1,"Sent",0,50).Mails.Any(m=>m.Id==sent[^1].Id),"Restart: AllianceBox and Sent copies persist; legacy type Alliance rows are retyped to Player");
        h.Check(Code(h.Decode(mailWire.Handle(Req("ApiMailSendReq",mailFields),2).Bytes))==LocalAllianceCodes.NoPermission,"R1 member may not mail the alliance (minRank 4)");
        h.Check(Code(h.Decode(mailWire.Handle(Req("ApiMailSendReq",new(mailFields){["Receiver"]="alliance_"+(alliance+1000)}),1).Bytes))==LocalAllianceCodes.NoPermission,"Foreign alliance id refused");
        LocalMailStore.AllianceResolver=null;

        // ---- LGIM member notices (alliance group, push to online members) ----
        RunLgimNotices(h,store,alliance).GetAwaiter().GetResult();

        // ---- disabled extension keeps the previous empty panels ----
        var plain=LocalAllianceRules.LoadCatalogue(cataloguePath,settings with{Ext=null});
        using(var old=new LocalAllianceStore(h.Connection,plain,clock))
        {
            var oldWire=new LocalAllianceWire(h.Protocol,old);
            h.Check(!oldWire.Handles("ApiAsTechDonateReq") && h.Decode(oldWire.Reply(Req("ApiAsTechniqueInfoReq"),(2,2),null)) is [{ApiName:"ApiAsTechniqueInfoAck"} o] &&
                A(o.Fields,"List").Length==0 && old.BuffEntries(2).Length==0,"Without the extension: previous empty state, no new APIs, no buffs");
        }
        LocalAllianceHooks.Purchased=null;
        store.Dispose();
        Console.WriteLine($"LOCAL_ALLIANCE_EXT_COMPONENT_CHECKS_PASSED={h.Count}");
    }

    // Client 1.1.12.20: MailHandler.netMailAdjust dispatches Type "Player" to netMailAdjustPlainText
    // (ApiMailPlayer.Content) and the PlayerMail view; GetMailShowInfo takes avatar/name from
    // SenderInfo (Avatar, Abbr, Name), the subtitle from Title (+ ReceiverInfo.PrefixKey).
    // Type "Alliance" would go to netMailAdjustAlliance (ApiMailSys template) -> "nil".
    private static bool AllianceMailRendersAsPlayerMail(Harness h,LocalMailWire wire,LocalMailEntity m,string title,string content,long alliance)
    {
        var frames=h.Decode(wire.Push(new LocalMailEvent(0,m,null)));
        if(frames is not [{ApiName:"ApiMailNtf"} ntf])return false;
        var e=D(ntf.Fields!["mail"]);
        if((string?)e["Type"]!="Player" || (string?)e["Box"]!="AllianceBox" || (string?)e["Title"]!=title || string.IsNullOrEmpty((string?)e["MailId"]) ||
           (string?)e["Sender"]!=LocalMailStore.PlayerReceiver(1) || N(e["Timestamp"])<=0)return false;
        var body=h.Protocol.DecodePayload("MailPlayer",(byte[])e["Body"]!);
        if(body["Content"] is not byte[] text || System.Text.Encoding.UTF8.GetString(text)!=content)return false;
        using var sender=JsonDocument.Parse((string)e["SenderInfo"]!);var s=sender.RootElement;
        using var receiver=JsonDocument.Parse((string)e["ReceiverInfo"]!);var r=receiver.RootElement;
        return !string.IsNullOrEmpty(s.GetProperty("Name").GetString()) && s.GetProperty("Avatar").GetString()!.StartsWith("http://imimg.lilithcdn.com/roc/img_player_head_civilization_",StringComparison.Ordinal) && !string.IsNullOrEmpty(s.GetProperty("Abbr").GetString()) &&
            s.GetProperty("SenderId").GetInt64()==P1 && s.GetProperty("AllianceId").GetInt64()==alliance &&
            r.GetProperty("ShowIcon").GetString()=="img_icon_AlliReport" && r.GetProperty("GroupMail").GetBoolean() && !string.IsNullOrEmpty(r.GetProperty("Name").GetString());
    }

    private static async Task RunLgimNotices(Harness h,LocalAllianceStore alliances,long alliance)
    {
        var settings=LocalGameRules.Current?.Lgim;
        h.Check(settings?.Notices is {Join:"{name} ist der Allianz beigetreten.",Leave:"{name} hat die Allianz verlassen."},"Config enables LGIM member notices");
        using var lgim=new LocalLgimStore(h.Connection,settings!);
        var listener=new TcpListener(IPAddress.Loopback,0);listener.Start();var port=((IPEndPoint)listener.LocalEndpoint).Port;
        using var stop=new CancellationTokenSource();
        var server=new LocalLgimServer(lgim);var running=server.RunAsync(listener,stop.Token);
        try
        {
            await Task.Delay(1500); // first notice tick takes the watermark (no replay of older changes)
            using var client=new TcpClient();await client.ConnectAsync(IPAddress.Loopback,port);var stream=client.GetStream();
            var login=new PbWriter().Long(Lgim.FType,Lgim.Login).Message(Lgim.FClientInfo,c=>c.Long(1,1))
                .Message(Lgim.FLogin,l=>l.Long(3,P1).String(28,lgim.IssueToken(1))).ToArray();
            await stream.WriteAsync(LgimFrame.Encode(login));
            using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var resp=Pb.Parse(await LgimFrame.ReadAsync(stream,timeout.Token)??[]);
            h.Check(resp.Int(Lgim.FType)==Lgim.LoginResp && resp.Message(Lgim.FResult)?.Long(2)==0,"LGIM login of character 1 (member)");
            var name2=lgim.User(2)!.Name;
            h.Check(alliances.Quit(2,2,alliance).Code==1 && alliances.Apply(2,2,alliance,false).Code==1,"Character 2 leaves and re-joins the alliance");
            var pushes=new List<Pb>();
            while(pushes.Count<2)
            {
                var p=Pb.Parse(await LgimFrame.ReadAsync(stream,timeout.Token)??[]);
                if(p.Int(Lgim.FType)==Lgim.ChatMessagePush)pushes.Add(p.Message(Lgim.FPush)!);
            }
            h.Check(pushes.All(p=>p.Int(1)==Lgim.ConvGroup && p.Long(3)==alliance && p.Long(2)==LocalAllianceStore.PlayerIdBase+2) &&
                pushes[0].String(5)==name2+" hat die Allianz verlassen." && pushes[1].String(5)==name2+" ist der Allianz beigetreten.",
                "Online member gets CHAT_MESSAGE_PUSH in the alliance group: leave, then join notice");
            var (messages,_)=lgim.Messages(Lgim.ConvGroup,alliance,1,0,0);
            h.Check(messages.TakeLast(2).Select(m=>m.Content).SequenceEqual([name2+" hat die Allianz verlassen.",name2+" ist der Allianz beigetreten."]) &&
                messages.TakeLast(2).All(m=>m.Nonce<0),"Notices are persisted in the group history (nonce = -event id, no duplicates)");
            h.Check(await server.PostNoticesAsync()==0,"Re-posting the same changes creates nothing");
        }
        finally{stop.Cancel();try{await running;}catch(OperationCanceledException){}listener.Stop();}
    }

    // ---- recovered mode: inventory continuation, real fake-payment purchase, LocalBuffs ----
    public static void RunInventory(VerifiedNativeProtocolInput input,RecoveredNativeRules recovered,string cataloguePath)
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
        var alliance=Fixture(h,rules,clock,"Ext Inventory","EXI");
        var (store,wire,_)=Open(h,rules,clock);
        var items=recovered.Input.Table("items_items").Select(r=>r["ID"].GetInt32()).ToHashSet();
        using var rewards=new LocalRewardGranter(h.Connection,items.Contains,speedups.Inventory);
        store.Rewards=rewards;store.Random=_=>0;
        var cursors=new Dictionary<long,long>{[1]=store.EventWatermark(1),[2]=store.EventWatermark(2)};
        List<VersionedProtocolAdapter.GatewayFrame> Push(long c){var d=wire.Deliver(c,cursors[c]);cursors[c]=d.Cursor;return h.Decode(d.Bytes);}
        VersionedProtocolAdapter.GatewayFrame Req(string api,Dictionary<string,object?>? f=null)=>new(h.Protocol.ApiId(api),api,f??new Dictionary<string,object?>());

        // Real fake-payment delivery (local-fake-payment-v1) of an original package with {asgift,...}.
        LocalShopRules.Install(LocalShopRules.Current,recovered.Input);
        using var cities=new Rok.CityUpgradeV286.CityUpgradeStore(h.Connection,recovered.CityUpgrades,(_,_,_,_,_)=>{},speedups:speedups);
        Rok.CityUpgradeV286.LocalIapGrantResult? bought=null;string key="";
        foreach(var id in new[]{1000011,1000012,1000013,1000014,1000015})
        {
            key=Guid.NewGuid().ToString("N");var attempt=cities.GrantIapPackage(1,1,2137,id,key);
            if(attempt.Success){bought=attempt;break;}
        }
        if(bought is null){Console.WriteLine("SKIPPED gift checks: all asgift packages of character 1 are sold out today on this clone");store.Dispose();return;}
        var giftType=bought.Package!.Content.Single(c=>c.Type==4).Id;
        h.Check(store.OnPurchase(1,bought.Package,key)==2 && h.Long("SELECT count(*) FROM local_alliance_gifts WHERE alliance_id=$1 AND gift_type=$2",alliance,giftType)==2,
            "Original package "+bought.Package.PackageId+" ({asgift,"+giftType+",1}) creates one gift per member");
        var giftRow=rules.Ext!.GiftFor(giftType,1)!;
        var mine=store.MemberGifts(2).Single();
        h.Sql("UPDATE local_alliance_gift_state SET box_progress=$2 WHERE alliance_id=$1",alliance,rules.Ext.GiftLevels[1].BoxMax-giftRow.BoxPoint);
        h.Sql("INSERT INTO local_alliance_gift_state(alliance_id,box_progress) VALUES($1,$2) ON CONFLICT DO NOTHING",alliance,rules.Ext.GiftLevels[1].BoxMax-giftRow.BoxPoint);
        Push(1);Push(2);
        var drawn=rules.Ext.Gacha[giftRow.GachaId][0];var itemBefore=Item(2,drawn.ItemId);
        var opened=wire.GiftItemReply(Req("ApiAsOpenGiftReq",new(){["Ids"]=new List<object?>{(uint)mine.Id}}),2,2);
        var tail=h.Decode(opened.Tail);
        h.Check(opened.ItemEventId>0 && tail is [{ApiName:"ApiAsOpenGiftAck"} oa] && A(oa.Fields,"Gifts").Select(D).Single() is var og && N(og["ItemId"])==drawn.ItemId &&
            N(og["ItemCnt"])==drawn.Count && og["Opened"] is true && N(og["Point"])==giftRow.LevelPoint && N(og["GiftPoint"])==giftRow.BoxPoint && Item(2,drawn.ItemId)==itemBefore+drawn.Count,
            "2067 opens the gift: drawn item "+drawn.ItemId+" x"+drawn.Count+" booked through the inventory continuation, 2068 node with Point/GiftPoint");
        Verify(2);h.Check(true,"Inventory replays the alliance gift booking (local-reward-r1)");
        var replay=wire.GiftItemReply(Req("ApiAsOpenGiftReq",new(){["Ids"]=new List<object?>{(uint)mine.Id}}),2,2);
        h.Check(replay.ItemEventId==0 && Item(2,drawn.ItemId)==itemBefore+drawn.Count,"Opening twice books nothing");
        var update=Push(1);
        h.Check(update.Any(f=>f.ApiName=="ApiAsGiftUpdateNtf" && N(f.Fields!["AllianceId"])==alliance && N(f.Fields!["Progress"])==giftRow.LevelPoint && N(f.Fields!["GiftProgress"])==0) &&
            update.Any(f=>f.ApiName=="ApiAsNewBigGiftNodeNtf" && N(f.Fields!["AllianceId"])==alliance && N(f.Fields!["Type"])==1),
            "Members get 2073 (level/box progress, AllianceId) and the full box bar creates 2075 big gifts (box type 1)");
        var food2=h.Res(2,"food");var gems2=h.Res(2,"gems");
        var big=wire.GiftItemReply(Req("ApiAsOpenBigGiftReq"),2,2);
        var bigFrames=h.Decode(big.Head.Concat(big.Tail).ToArray());
        h.Check(bigFrames is [{ApiName:"ApiResourceNtf"},{ApiName:"ApiAsOpenBigGiftAck"} ba] && A(D(ba.Fields!["Loots"]),"Loots").Length==3 &&
            h.Res(2,"food")==food2+20000 && h.Res(2,"gems")==gems2+20,"2069 opens the big gift: own bigChestLoots box 1 (food/wood 20000, gems 20)");
        h.Check(store.BigGifts(2).Length==0 && store.BigGifts(1).Length==1,"Each member opens the own big gift once");
        Verify(2);h.Check(true,"Inventory verifies after the big gift");

        // Alliance technique bonus inside LocalBuffs (central buff view of all stores).
        var technique=NativeTechniqueResearch.FromConfiguration(Environment.GetEnvironmentVariable("ROK_RECOVERY_RULE_EXTENSIONS"),recovered.Input)??throw new InvalidDataException("Technique rules absent");
        var buffs=new LocalBuffs(technique.Techniques!,NativeTechniqueResearch.BuffOperations(recovered.Input),h.Connection);
        var without=buffs.GetBuff(2,LocalBuffTypes.InfantryAttack);
        h.Sql("INSERT INTO local_alliance_techniques(alliance_id,type,level,points,rule_revision) VALUES($1,101,2,0,'component') ON CONFLICT(alliance_id,type) DO UPDATE SET level=2",alliance);
        LocalBuffs.ConfigureAlliance(store.BuffEntries);
        try{h.Check(Math.Abs(buffs.GetBuff(2,LocalBuffTypes.InfantryAttack)-without-0.01)<1e-12 && buffs.GetBuff(999_999,LocalBuffTypes.InfantryAttack)==0,
            "LocalBuffs sums alliance technique 101 level 2 (+1 % infantry attack) for members only");}
        finally{LocalBuffs.ConfigureAlliance(null);}
        store.Dispose();
        Console.WriteLine($"LOCAL_ALLIANCE_EXT_INVENTORY_CHECKS_PASSED={h.Count}");
    }
}
