using System.IO.Compression;
using System.Text.Json;
using Npgsql;
using Rok.Inventory;
using Rok.Persistence;
using Rok.Progression;
using Rok.ProtocolInputs;

// Real-database component checks for local-mail-v1. They write only the
// disposable clone named by the receipt; no native client or network is used.
public static class LocalMailComponentChecks
{
    private sealed class Clock:TimeProvider
    {public DateTimeOffset Current=DateTimeOffset.UtcNow;public override DateTimeOffset GetUtcNow()=>Current;}
    private static int _checks;
    private static void Check(bool value,string why){if(!value)throw new InvalidDataException("Mail check failed: "+why);_checks++;Console.WriteLine("ok "+why);}

    private static List<VersionedProtocolAdapter.GatewayFrame> Frames(VersionedProtocolAdapter protocol,byte[] bytes)
    {
        var frames=new List<VersionedProtocolAdapter.GatewayFrame>();var at=0;
        while(at<bytes.Length)
        {
            if(!protocol.TryDecodeFrame(bytes.AsSpan(at),out var frame,out var used))throw new InvalidDataException("Incomplete server frame");
            frames.Add(frame!);at+=used;
        }
        return frames;
    }
    private static VersionedProtocolAdapter.GatewayFrame Request(VersionedProtocolAdapter protocol,string api,Dictionary<string,object?> fields)
    {
        var bytes=protocol.Frame(api,fields);
        if(!protocol.TryDecodeFrame(bytes,out var frame,out var used) || used!=bytes.Length)throw new InvalidDataException("Request roundtrip");
        return frame!;
    }
    private static object? Sql(string connection,string sql,params object[] args)
    {
        using var db=new NpgsqlConnection(connection);db.Open();using var c=new NpgsqlCommand(sql,db);
        foreach(var a in args)c.Parameters.AddWithValue(a);var v=c.ExecuteScalar();return v is DBNull?null:v;
    }
    private static long Resource(string connection,long character,string kind)=>(long)Sql(connection,"SELECT amount FROM resources WHERE character_id=$1 AND kind=$2",character,kind)!;

    // Mail core without inventory: boxes, fetch/check, status, player mail, push
    // outbox, resource-only attachment payout exactly once, persistence.
    public static void Run(string receipt,string schema,string catalogue,string rulesPath)
    {
        TrainingComponentChecks.ValidateRecoveryTarget(receipt,"native-feature");
        var connection=Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION")!;
        var protocol=new VersionedProtocolAdapter(schema);
        var rules=LocalMailRules.Load(rulesPath)??throw new InvalidDataException("Mail section required");
        Check(rules.Revision=="local-mail-v1" && rules.FirstLoginSystemMails.SequenceEqual([1]),"configured own rule revision and welcome template");
        using(var off=JsonDocument.Parse("{\"clientBuild\":\"1.1.12.20\",\"revision\":\"local-game-v1\",\"buildings\":{\"admitAllOrdinaryRows\":true}}"))
            Check(LocalMailRules.FromRoot(off.RootElement) is null,"no mail section keeps the feature off");
        var mails=LocalMailCatalogue.Load(catalogue);
        Check(mails.RowCount==1096,"all 1096 original systemmail rows loaded");
        try{mails.Template(132);throw new Exception("ambiguous template admitted");}catch(InvalidDataException){Check(true,"ambiguous original template ID refused");}
        var welcome=mails.Template(1);
        Check(welcome.Box=="SystemBox" && welcome.Type==1 && welcome.Param==0 && welcome.RewardId==5001,"original welcome template 1");
        Check(mails.Reward(5001).SequenceEqual([new LocalMailLoot(2,49,1)]),"original reward 5001 is one item 49");
        Check(mails.Reward(5002).Length==3 && mails.Reward(5002).Contains(new LocalMailLoot(1,1,10000)),"original reward 5002 resources and item");
        var clock=new Clock();
        var store=new LocalMailStore(connection,rules,mails,protocol.Encode,null,clock);
        var wire=new LocalMailWire(protocol,store);
        Check(Sql(connection,"SELECT count(*) FROM schema_revisions WHERE revision NOT BETWEEN 1 AND 18 AND revision NOT IN (1001,1002)") is 0L,"no schema_revisions row added");
        using(new LocalMailStore(connection,rules,mails,protocol.Encode,null,clock)){}
        Check(true,"table creation is idempotent");

        // Login and welcome mail (M2).
        var watermark1=store.OutboxWatermark(1);
        var created=store.EnsureLoginMails(1);
        Check(created.Length==1,"first login creates the welcome mail");
        Check(store.EnsureLoginMails(1).Length==0,"welcome mail is sent once only");
        var login=Frames(protocol,wire.Login(1));
        Check(login[0].ApiName=="ApiMailLoginNtf" && (string)login[0].Fields!["LastLoginUdid"]! ==rules.LastLoginUdid,"ApiMailLoginNtf 7922 frame");
        var fetch=Frames(protocol,wire.Handle(Request(protocol,"ApiMailAsyncGetReq",new(){["Box"]="",["Cnt"]=50,["FromTimeStamp"]=0L,["Key"]=""}),1).Bytes);
        Check(fetch.Count==2 && fetch[0].ApiName=="ApiMailsNtf" && fetch[1].ApiName=="ApiCommAck","7920 answers ApiMailsNtf 7921 then CommAck");
        var fetched=((List<object?>)fetch[0].Fields!["mails"]!).Cast<IReadOnlyDictionary<string,object?>>().ToList();
        var welcomeMail=fetched.Single(m=>(string)m["MailId"]! ==created[0].ToString());
        Check((string)welcomeMail["Type"]! =="System" && (string)welcomeMail["Box"]! =="SystemBox","welcome mail type/box");
        var sys=protocol.DecodePayload("MailSys",(byte[])welcomeMail["Body"]!);
        Check(Convert.ToInt32(sys["Type"])==1 && Convert.ToInt32(sys["Param"])==0 && (string)sys["Kvs"]! =="{}","welcome body is MailSys 9002 {1,0}");
        var ts=Convert.ToInt64(welcomeMail["Timestamp"]);
        Check(Math.Abs(ts/1000-clock.Current.ToUnixTimeMilliseconds())<5,"timestamp is microseconds");
        var att=((List<object?>)welcomeMail["Attachments"]!).Cast<IReadOnlyDictionary<string,object?>>().Single();
        var loot=((List<object?>)att["Data"]!).Cast<IReadOnlyDictionary<string,object?>>().Single();
        Check(Convert.ToInt32(att["Status"])==0 && Convert.ToInt32(loot["Type"])==2 && Convert.ToInt32(loot["SubType"])==49 && Convert.ToInt64(loot["Value"])==1,"welcome attachment loot 49x1 unclaimed");
        Check(!welcomeMail.ContainsKey("Tag"),"uncompressed body has no Tag");
        Check(Convert.ToInt32(fetch[0].Fields!["LeftCount"])==0,"single page LeftCount 0");
        var getAck=Frames(protocol,wire.Handle(Request(protocol,"ApiMailGetReq",new(){["Box"]="",["Cnt"]=50,["FromTimeStamp"]=0L,["Key"]=""}),1).Bytes);
        Check(getAck.Single().ApiName=="ApiMailGetAck","7900 answers ApiMailGetAck 7901");

        // Paging: three report mails, page size two.
        clock.Current=clock.Current.AddSeconds(1);
        var rss=wire.RssReportBody(1,1234.5,3,clock.Current.ToUnixTimeSeconds(),10.5f,20.5f);
        var reportIds=Enumerable.Range(0,3).Select(_=>store.SendReport(1,"Rss",rss)).ToArray();
        Check(reportIds.Distinct().Count()==3,"reports stored");
        var page=store.Page(1,"",ts,2);
        Check(page.Mails.Length==2 && page.LeftCount==1,"page size and LeftCount");
        var rest=store.Page(1,"",page.Mails[^1].TimestampUs,2);
        Check(rest.Mails.Length==1 && rest.LeftCount==0 && rest.Mails[0].Id==reportIds[2],"continuation page");
        Check(store.Page(1,"Report",0,50).Mails.Length==3 && store.Page(1,"SystemBox",0,50).Mails.Length==1,"box filter");
        var rssBody=protocol.DecodePayload("MailRss",page.Mails[0].Body);
        Check(Convert.ToInt32(rssBody["Level"])==3 && Convert.ToDouble(rssBody["ResValue"])==1234.5,"report body is MailRss 9001");
        var allTs=store.Page(1,"",0,50).Mails.Select(m=>m.TimestampUs).ToArray();
        Check(allTs.Zip(allTs.Skip(1)).All(p=>p.Second>p.First),"timestamps strictly increase per character");

        // Player mail (M3), receiver by PlayerId and by name.
        clock.Current=clock.Current.AddSeconds(1);
        var watermark2=store.OutboxWatermark(2);
        var body=wire.PlayerBody("Hallo Alpha");
        var send=Frames(protocol,wire.Handle(Request(protocol,"ApiMailSendReq",new(){["Receiver"]="player_1000001",["Title"]="Gruss",["Body"]=body,
            ["SenderInfo"]="{\"Name\":\"spoof\",\"SenderId\":1}",["ReceiverInfo"]="{\"Name\":\"x\",\"ReceiverId\":5,\"Title\":\"Gruss\"}",["IsReply"]=false}),2).Bytes);
        Check(send.Single().ApiName=="ApiCommAck" && Convert.ToInt32(send[0].Fields!["Code"])==1,"7907 accepted with CommAck OK");
        var inbox=store.Page(1,"Inbox",0,50).Mails.Single();
        Check(inbox.Type=="Player" && inbox.Sender=="player_1000002" && inbox.Body.SequenceEqual(body) && inbox.Title=="Gruss","receiver copy in Inbox");
        using(var info=JsonDocument.Parse(inbox.SenderInfo))
            Check(info.RootElement.GetProperty("SenderId").GetInt64()==1000002 && info.RootElement.GetProperty("Name").GetString()=="XpWireBeta","server-built sender info");
        var sentCopy=store.Page(2,"Sent",0,50).Mails.Single();
        Check(sentCopy.Receiver=="player_1000001" && sentCopy.Body.SequenceEqual(body),"sender copy in Sent");
        using(var info=JsonDocument.Parse(sentCopy.ReceiverInfo))
            Check(info.RootElement.GetProperty("ReceiverId").GetInt64()==1000001 && info.RootElement.GetProperty("Name").GetString()=="XpWireAlpha","receiver info corrected");
        // local-avatar-v1: built-in civilization avatar URL instead of "1" (white circle), all MailHelper.SenderInfo fields.
        const string avatarPrefix="http://imimg.lilithcdn.com/roc/img_player_head_civilization_";
        using(var info=JsonDocument.Parse(inbox.SenderInfo))
            Check(info.RootElement.GetProperty("Avatar").GetString()!.StartsWith(avatarPrefix,StringComparison.Ordinal) &&
                  info.RootElement.TryGetProperty("Level",out _) && info.RootElement.TryGetProperty("AllianceId",out _) && info.RootElement.TryGetProperty("Abbr",out _),
                  "sender info: civilization avatar URL, Name/Abbr/SenderId/Level/AllianceId");
        using(var info=JsonDocument.Parse(sentCopy.ReceiverInfo))
            Check(info.RootElement.GetProperty("Avatar").GetString()!.StartsWith(avatarPrefix,StringComparison.Ordinal),"sent view: receiver avatar from the server, not the client value");
        var legacy="{\"Name\":\"XpWireBeta\",\"Abbr\":\"\",\"Avatar\":\"1\",\"SenderId\":1000002,\"Level\":1,\"AllianceId\":0}";
        using(var info=JsonDocument.Parse(store.RepairAvatar(legacy,"SenderId")))
            Check(info.RootElement.GetProperty("Avatar").GetString()!.StartsWith(avatarPrefix,StringComparison.Ordinal) && info.RootElement.GetProperty("Name").GetString()=="XpWireBeta",
                "stored mail with Avatar \"1\" is repaired on delivery");
        Check(store.RepairAvatar("{}","SenderId")=="{}" && store.RepairAvatar("{\"Name\":\"A\",\"AllianceId\":5}","ReceiverId")=="{\"Name\":\"A\",\"AllianceId\":5}" &&
              store.RepairAvatar(inbox.SenderInfo,"SenderId")==inbox.SenderInfo,"repair leaves system/alliance/current info unchanged");
        Check(wire.Entity(inbox)["SenderInfo"] is string delivered && delivered.Contains(avatarPrefix,StringComparison.Ordinal),"delivered entity carries the avatar");
        Check(protocol.DecodePayload("MailPlayer",inbox.Body)["Content"] is byte[] content && System.Text.Encoding.UTF8.GetString(content)=="Hallo Alpha","MailPlayer 9000 body");
        var byName=Frames(protocol,wire.Handle(Request(protocol,"ApiMailSendReq",new(){["Receiver"]="xpwirealpha",["Title"]="Name",["Body"]=body,["SenderInfo"]="{}"}),2).Bytes);
        Check(Convert.ToInt32(byName[0].Fields!["Code"])==1,"receiver by character name");
        var missing=Frames(protocol,wire.Handle(Request(protocol,"ApiMailSendReq",new(){["Receiver"]="player_1999999",["Title"]="x",["Body"]=body,["SenderInfo"]="{}"}),2).Bytes);
        Check(Convert.ToInt32(missing[0].Fields!["Code"])==100,"unknown receiver PlayerNotExsit");
        var self=Frames(protocol,wire.Handle(Request(protocol,"ApiMailSendReq",new(){["Receiver"]="player_1000002",["Title"]="x",["Body"]=body,["SenderInfo"]="{}"}),2).Bytes);
        Check(Convert.ToInt32(self[0].Fields!["Code"])==4,"self mail BadParam");
        var tooLong=Frames(protocol,wire.Handle(Request(protocol,"ApiMailSendReq",new(){["Receiver"]="player_1000001",["Title"]=new string('x',rules.MaxTitleChars+1),["Body"]=body,["SenderInfo"]="{}"}),2).Bytes);
        Check(Convert.ToInt32(tooLong[0].Fields!["Code"])==4,"title limit");
        var find=Frames(protocol,wire.Handle(Request(protocol,"ApiFindPlayerByNameReq",new(){["Name"]="XpWireAlpha"}),2).Bytes).Single();
        Check(find.ApiName=="ApiFindPlayerByNameAck" && Convert.ToInt64(((IReadOnlyDictionary<string,object?>)find.Fields!["Player"]!)["PlayerId"])==1000001,"8021 FindPlayerByName");
        var notFound=Frames(protocol,wire.Handle(Request(protocol,"ApiFindPlayerByNameReq",new(){["Name"]="nobody-here"}),2).Bytes).Single();
        Check(notFound.ApiName=="ApiCommAck" && Convert.ToInt32(notFound.Fields!["Code"])==100,"8021 unknown name");
        Check(store.Contacts(1).SequenceEqual([1000002L]),"senders become contacts");

        // Push outbox: receiver session sees the new copies after its fetch watermark.
        var events=store.EventsAfter(1,page.OutboxWatermark);
        Check(events.Count(e=>e.Mail.Type=="Player")==2,"receiver outbox has both player mails");
        var push=Frames(protocol,wire.Push(events.First(e=>e.Mail.Type=="Player")));
        Check(push[0].ApiName=="ApiMailNtf" && push[1].ApiName=="ApiMailPlayerRecvNtf","push ApiMailNtf 7909 + contact 7943");
        Check(store.EventsAfter(2,watermark2).Count(e=>e.Mail.Box=="Sent")==2,"sender outbox has Sent copies");
        Check(store.EventsAfter(1,events[^1].Id).Length==0,"cursor does not replay");

        // Check (7926), status, boxes, delete, ownership.
        var ids=store.Page(1,"",0,50).Mails.Select(m=>m.Id.ToString()).ToList();
        var check=Frames(protocol,wire.Handle(Request(protocol,"ApiMailCheckReq",new(){["Box"]="",["FromTimeStamp"]=0L,["EndTimeStamp"]=ts,
            ["Ids"]=new[]{created[0].ToString(),"999999999","abc"},["Key"]=""}),1).Bytes).Single();
        Check(check.ApiName=="ApiMailCheckAck" && check.Fields!.GetValueOrDefault("AddMails") is null &&
            ((List<object?>)check.Fields["DelIds"]!).Cast<string>().Order().SequenceEqual(new[]{"999999999","abc"}),"7926 reports missing ids");
        var target=inbox.Id.ToString();
        Check(Frames(protocol,wire.Handle(Request(protocol,"ApiMailChangeStatusReq",new(){["Ids"]=new[]{target},["Status"]=1}),1).Bytes).Single().Fields!["Code"] is 1,"7903 read");
        Check(store.Mail(1,inbox.Id)!.Status==1,"status persisted");
        Check(store.ChangeBox(1,[target],"Archive")==1 && store.Mail(1,inbox.Id)!.Box=="Archive" && store.Mail(1,inbox.Id)!.PrevBox=="Inbox","7904 archive");
        Check(store.RecoverBox(1,[target])==1 && store.Mail(1,inbox.Id)!.Box=="Inbox","7913 recover");
        Check(store.ChangeBox(1,[target],"Nowhere")==4,"unknown box rejected");
        Check(store.Delete(2,[target])==5002 && store.Mail(1,inbox.Id) is not null && store.Page(1,"Inbox",0,50).Mails.Length==2,"foreign delete rejected");
        Check(store.Delete(1,[target])==1 && store.Page(1,"Inbox",0,50).Mails.Length==1,"7902 delete");
        var afterDelete=store.Check(1,"",0,long.MaxValue,[target]);
        Check(afterDelete.Deleted.SequenceEqual([target]) && afterDelete.Add.All(m=>m.Id!=inbox.Id),"deleted id reported by check");
        Check(Frames(protocol,wire.Handle(Request(protocol,"ApiMailBanPlayerListReq",new()),1).Bytes).Single().ApiName=="ApiMailBanPlayerListAck","7935 empty block list");

        // Attachments: resource-only payout exactly once; items need inventory.
        clock.Current=clock.Current.AddSeconds(1);
        var food=Resource(connection,1,"food");var gems=Resource(connection,1,"gems");
        var gift=store.Send(new(1,"SystemBox","System","system","{}",LocalMailStore.PlayerReceiver(1),"{}","",[],
            [new(1,1,1234),new(1,5,5)],"component"));
        var claim=store.ClaimAttachments(1,1,[gift.ToString()],"mail-claim:component-a");
        Check(claim.Success && claim.Resources.Single(r=>r.Type==1).After==food+1234 && Resource(connection,1,"food")==food+1234 && Resource(connection,1,"gems")==gems+5,"resource attachment credited");
        var again=store.ClaimAttachments(1,1,[gift.ToString()],"mail-claim:component-b");
        Check(again.Success && again.Reason=="nothing-to-claim" && Resource(connection,1,"food")==food+1234,"second claim pays nothing");
        Check(store.Mail(1,gift)!.Attachments.Single().Claimed,"attachment marked claimed");
        try{store.ClaimAttachments(2,1,[gift.ToString()],"mail-claim:foreign");throw new Exception("foreign claim");}catch(UnauthorizedAccessException){Check(true,"foreign account claim refused");}
        var race=store.Send(new(1,"SystemBox","System","system","{}",LocalMailStore.PlayerReceiver(1),"{}","",[],[new(1,2,777)],"component"));
        var wood=Resource(connection,1,"wood");
        var results=Enumerable.Range(0,6).AsParallel().Select(i=>store.ClaimAttachments(1,1,[race.ToString()],"mail-claim:race-"+i)).ToArray();
        Check(results.Count(r=>r.Reason=="claimed")==1 && Resource(connection,1,"wood")==wood+777,"concurrent claims pay exactly once");
        var withItem=store.SendSystemMail(1,2,dedupeKey:"component-hall2");
        Check(store.SendSystemMail(1,2,dedupeKey:"component-hall2")==withItem,"dedupe key returns the existing mail");
        var foodBefore=Resource(connection,1,"food");
        var denied=store.ClaimAttachments(1,1,[withItem.ToString()],"mail-claim:no-inventory");
        Check(!denied.Success && denied.Reason=="item-attachments-not-admitted" && Resource(connection,1,"food")==foodBefore && !store.Mail(1,withItem)!.Attachments.Single().Claimed,"item attachment without inventory leaves everything unchanged");
        var claimFrame=Request(protocol,"ApiMailGetAllAttachmentReq",new(){["Ids"]=new[]{gift.ToString()},["Value"]=1});
        Check(wire.Claim(claimFrame,1,1,"mail-claim:wire")!.Reason=="nothing-to-claim","7914 request decoding");
        try{store.Send(new(1,"SystemBox","System","system","{}","","{}","",[],[new(3,1,1)],"component"));throw new Exception("unit loot");}
        catch(InvalidDataException){Check(true,"unadmitted loot types rejected at send");}

        // Compression option (Tag=1, OriLen) round trip.
        var compressRules=rules with{CompressBodiesAboveBytes=8};
        var compressWire=new LocalMailWire(protocol,new LocalMailStore(connection,compressRules,mails,protocol.Encode,null,clock));
        var entity=compressWire.Entity(store.Mail(1,reportIds[0])!);
        using(var input=new MemoryStream((byte[])entity["Body"]!))using(var z=new ZLibStream(input,CompressionMode.Decompress))using(var output=new MemoryStream())
        {z.CopyTo(output);Check((int?)entity["Tag"]==1 && (int?)entity["OriLen"]==rss.Length && output.ToArray().SequenceEqual(rss),"zlib body with Tag/OriLen");}

        // Restart persistence.
        store.Dispose();
        using var reopened=new LocalMailStore(connection,rules,mails,protocol.Encode,null,clock);
        Check(reopened.Mail(1,gift)!.Attachments.Single().Claimed && reopened.Mail(1,created[0])!.Box=="SystemBox" && reopened.EnsureLoginMails(1).Length==0,"state survives reopen");
        Console.WriteLine(JsonSerializer.Serialize(new{mailComponentChecks=_checks,nativeClientAccepted=false}));
    }

    // Item attachments through the shared original inventory continuation.
    public static void RunInventory(VerifiedNativeProtocolInput input,RecoveredNativeRules recovered,string catalogue)
    {
        var connection=Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION")!;
        var root=Environment.GetEnvironmentVariable("ROK_LANDING_ROOT")!;
        var test=Environment.GetEnvironmentVariable("ROK_RETAINED_TEST_ROOT")!;
        var itemCatalog=Path.Combine(root,"data/native-hero-experience-catalog-20260927/tables.json");
        var heroCatalog=Path.Combine(root,"data/native-power-catalog-20260927/tables.json");
        var retained=VerifiedRestoredDocuments.Load(Path.Combine(test,"features/scout-exploration/20261002T094651681779Z-source/after-sql.json"));
        var codec=NativeItemDocumentCodec.FromRecoveredSchema(input,itemCatalog,retained);
        // Same admission as the regular host when the training count migration (1002) is installed.
        var trainingCountHistory=Environment.GetEnvironmentVariable("ROK_TRAINING_COUNT_DDL") is string ddl && Environment.GetEnvironmentVariable("ROK_TRAINING_COUNT_EXPRESSION") is string expression
            ?VerifiedNativeTrainingCountHistoryAdmission.FromCoordinatorPins(ddl,expression):null;
        var speedups=NativeBuildingSpeedups.FromConfiguration(Environment.GetEnvironmentVariable("ROK_RECOVERY_RULE_EXTENSIONS"),codec,retained,itemCatalog,recovered.CityUpgrades,recovered.Input,trainingCountHistory)
            ??throw new InvalidDataException("Configured inventory rules required");
        var hero=NativeHeroDocumentCodec.FromRecoveredSchema(input,heroCatalog,retained);
        using var progression=new NativeHeroXpTransactionStore(connection,hero,codec,itemCatalog);
        progression.AdmitRetainedReadOnlyHistory(retained);progression.Initialize();progression.AdmitRetainedItemContinuation(speedups.Inventory);
        var protocol=new VersionedProtocolAdapter(input);
        var rules=LocalMailRules.Load(Environment.GetEnvironmentVariable("ROK_LOCAL_GAME_RULES"))??throw new InvalidDataException("Mail rules required");
        using var store=new LocalMailStore(connection,rules,LocalMailCatalogue.Load(catalogue),protocol.Encode,speedups.Inventory);
        Check(store.ItemAttachmentsEnabled,"item attachments use the shared inventory");
        void Verify(long account,long character){using var db=new NpgsqlConnection(connection);db.Open();using var tx=db.BeginTransaction();speedups.Inventory.Verify(db,tx,account,character);tx.Rollback();}
        long Item(long character,int id)=>Sql(connection,"SELECT item_count FROM native_item_state WHERE character_id=$1 AND item_id=$2",character,id) is long count?count:0;
        foreach(var character in new long[]{1,2})
        {
            Verify(character,character);Check(true,"inventory baseline verifies for character "+character);
            var boot=progression.ReadBootstrap(character,character);
            var welcome=store.SendSystemMail(character,1,dedupeKey:"component-inventory-welcome");
            var before=Item(character,49);
            var claim=store.ClaimAttachments(character,character,[welcome.ToString()],"mail-claim:inv-"+character);
            Check(claim.Success && claim.ItemEventId>0 && Item(character,49)==before+1,"welcome item 49 granted once for character "+character);
            Verify(character,character);Check(true,"inventory replays the mail claim rule for character "+character);
            var delivery=progression.ReadDeliveryAfter(character,character,boot.Cursor);
            Check(delivery.Events.Any(e=>e.Items is not null && e.Items.Items.Any(i=>i.Id==49 && i.Count==before+1)),"client item delivery carries the new count");
            var replay=store.ClaimAttachments(character,character,[welcome.ToString()],"mail-claim:inv-replay-"+character);
            Check(replay.Reason=="nothing-to-claim" && Item(character,49)==before+1,"replayed claim pays nothing");
            var hall=store.SendSystemMail(character,2,dedupeKey:"component-inventory-hall2");
            var food=Resource(connection,character,"food");var wood=Resource(connection,character,"wood");var speed=Item(character,58);
            var mixed=store.ClaimAttachments(character,character,[hall.ToString()],"mail-claim:inv-mixed-"+character);
            Check(mixed.Success && Resource(connection,character,"food")==food+10000 && Resource(connection,character,"wood")==wood+10000 && Item(character,58)==speed+1,"reward 5002 resources and item in one transaction");
            Verify(character,character);Check(true,"inventory verifies after mixed claim");
            using(var db=new NpgsqlConnection(connection))
            {
                db.Open();
                using(var tx=db.BeginTransaction())
                {
                    using(var c=new NpgsqlCommand("UPDATE local_mail_attachments SET loot='[{\"Type\":2,\"SubType\":49,\"Value\":5}]'::jsonb WHERE claim_key=$1",db,tx)){c.Parameters.AddWithValue("mail-claim:inv-"+character);c.ExecuteNonQuery();}
                    try{speedups.Inventory.Verify(db,tx,character,character);throw new Exception("tampered loot admitted");}
                    catch(InvalidDataException){Check(true,"tampered attachment journal rejected");}
                    tx.Rollback();
                }
                using(var tx=db.BeginTransaction())
                {
                    var orphan=store.Send(new(character,"SystemBox","System","system","{}","","{}","",[],[new(2,49,1)],"component"));
                    using(var c=new NpgsqlCommand("UPDATE local_mail_attachments SET claimed_ms=1,claim_key='orphan',claim_kind='inventory' WHERE mail_id=$1",db,tx)){c.Parameters.AddWithValue(orphan);c.ExecuteNonQuery();}
                    try{speedups.Inventory.Verify(db,tx,character,character);throw new Exception("orphan claim admitted");}
                    catch(InvalidDataException){Check(true,"inventory claim without continuation rejected");}
                    tx.Rollback();
                }
            }
            Verify(character,character);Check(true,"rolled back tampering leaves a valid inventory");
        }
        // Wire path for API7914.
        var gift=store.SendSystemMail(2,1,dedupeKey:"component-inventory-wire");
        var frame=Request(protocol,"ApiMailGetAllAttachmentReq",new(){["Ids"]=new[]{gift.ToString()},["Value"]=1});
        var wire=new LocalMailWire(protocol,store);
        var result=wire.Claim(frame,2,2,"mail-claim:inv-wire")!;
        Check(result.Success && result.ItemEventId>0,"7914 wire claim with item event");
        Console.WriteLine(JsonSerializer.Serialize(new{mailInventoryChecks=_checks,nativeClientAccepted=false}));
    }
}
