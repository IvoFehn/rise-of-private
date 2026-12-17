using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Npgsql;

// Real-database component checks for local-lgim-v1 on an owned test clone
// (characters 1 and 2 of the parent database). Starts the LGIM server on an
// ephemeral loopback port and drives it with scripts/lgim_test_client.py, which
// encodes/decodes with the ORIGINAL PBIMPack descriptor from ls.dat. No game client.
public static class LocalLgimComponentChecks
{
    private const string Parent="rok_dgwt_7ef75904134f4c14a5c74f689ded7ef3";

    public static async Task Run(string cataloguePath,string schemaPath,string clientScript)
    {
        var connection=Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION")??throw new InvalidDataException("Test clone connection required");
        if(new NpgsqlConnectionStringBuilder(connection).Database==Parent)throw new InvalidDataException("Refusing to write the protected parent database");
        var python=Environment.GetEnvironmentVariable("ROK_TEST_PYTHON")??throw new InvalidDataException("ROK_TEST_PYTHON required");
        var count=0;
        void Check(bool value,string why){if(!value)throw new InvalidDataException("LGIM check failed: "+why);count++;Console.WriteLine("ok "+count+" "+why);}
        using var data=NpgsqlDataSource.Create(connection);
        object? Sql(string sql,params object?[] values)
        {
            using var db=data.OpenConnection();using var c=new NpgsqlCommand(sql,db);
            foreach(var v in values)c.Parameters.AddWithValue(v??DBNull.Value);return c.ExecuteScalar();
        }

        // ---- switch ----
        var settings=LocalGameRules.Current?.Lgim;
        Check(settings is {Revision:"local-lgim-v2",Port:3110,BindHost:"127.0.0.1",MaxLength:512,PullLimit:50} && settings.LanguageChannels.Length>0,"Config enables local-lgim-v2 (127.0.0.1:3110, 512 chars = client MAX_CHAT_MSG_LENGTH, language channels)");
        using(var none=JsonDocument.Parse("{\"clientBuild\":\"1.1.12.20\"}"))Check(LocalLgimSettings.Load(none.RootElement) is null,"Without the lgim section nothing is enabled");
        var allianceSettings=LocalGameRules.Current?.Alliance??throw new InvalidDataException("local-alliance-v1 required");

        // ---- framing (lgim.dll layout) ----
        var frame=LgimFrame.Encode([1,2,3]);
        Check(frame.Length==19 && frame[0]=='W' && frame[1]=='H' && frame[2]=='M' && frame[3]=='P' && frame[4]==0x30 && frame[15]==3 && frame[12]==0,"Frame: WHMP, 0x30, big-endian length at 12");
        Check(LgimFrame.Header(frame) is (false,3),"Header decodes uncompressed length");
        var zipped=(byte[])frame.Clone();zipped[4]=0x31;Check(LgimFrame.Header(zipped).Compressed,"Low nibble 1 = zlib payload");
        try{LgimFrame.Header("XHMP\0\0\0\0\0\0\0\0\0\0\0\0"u8);Check(false,"bad magic");}catch(InvalidDataException){Check(true,"Wrong magic refused");}

        // ---- fixture: alliance of characters 1 and 2 (owned clone only) ----
        var rules=LocalAllianceRules.LoadCatalogue(cataloguePath,allianceSettings);
        using var alliances=new LocalAllianceStore(connection,rules);
        using(var setup=new LocalLgimStore(connection,settings!)){}
        foreach(var sql in new[]{"DELETE FROM local_lgim_messages","DELETE FROM local_lgim_reads","DELETE FROM local_lgim_blocks","DELETE FROM local_lgim_conv_flags","DELETE FROM local_lgim_lang_members"})Sql(sql);
        foreach(var character in new long[]{1,2})if(alliances.AllianceOf(character) is var a && a!=0)
        {
            var account=(long)Sql("SELECT account_id FROM characters WHERE id=$1",character)!;
            if(alliances.Member(character)?.Grade==6 && alliances.MemberCount(a)>1)
                foreach(var m in alliances.Members(a).Where(m=>m.Character!=character))alliances.Kick(account,character,a,m.Character);
            alliances.Quit(account,character,a);
        }
        Sql("UPDATE resources SET amount=GREATEST(amount,100000) WHERE character_id=1 AND kind='gems'");
        var account1=(long)Sql("SELECT account_id FROM characters WHERE id=1")!;var account2=(long)Sql("SELECT account_id FROM characters WHERE id=2")!;
        var abbr="L"+(DateTime.UtcNow.Ticks%900+100);
        var created=alliances.Create(account1,1,"Lgim "+abbr,abbr,"1",1,"lgim test",true,1,0);
        Check(created.Code==LocalAllianceCodes.Ok,"Fixture alliance created by character 1");
        Check(alliances.Apply(account2,2,created.AllianceId,false).Code==LocalAllianceCodes.Ok && alliances.AllianceOf(2)==created.AllianceId,"Character 2 joins the open alliance");
        var kingdom1=Convert.ToInt32(Sql("SELECT kingdom_id FROM characters WHERE id=1"));var kingdom2=Convert.ToInt32(Sql("SELECT kingdom_id FROM characters WHERE id=2"));
        Check(kingdom1==kingdom2,"Characters 1 and 2 share kingdom "+kingdom1);

        // ---- tokens + LoginAck ----
        var store=new LocalLgimStore(connection,settings!);
        var t1=store.IssueToken(1);var t2=store.IssueToken(2);
        Check(store.VerifyToken(t1,1_000_001)==1 && store.VerifyToken(t2,1_000_002)==2,"Personal chat tokens verify for their player");
        Check(store.VerifyToken(t1,1_000_002) is null && store.VerifyToken(t1[..^1]+(t1[^1]=='0'?'1':'0'),1_000_001) is null && store.VerifyToken("",1_000_001) is null,"Foreign/forged/empty token refused");
        var protocol=new VersionedProtocolAdapter(schemaPath);
        var login=protocol.Frame("ApiLoginAck",new Dictionary<string,object?>{["PlayerId"]=1_000_001L,["ServerId"]=kingdom1,["AllianceId"]=0L,["OpenTime"]=0L,["Name"]="x",["Power"]=1L,
            ["Avatar"]="1",["ChatEnv"]="{}",["Civilization"]=1,["RegionId"]=1,["ChatToken"]="",["ChatBiz"]="",["Schema"]=0,["RegisterTime"]=0L,["RechargeSum"]=0d,["LastLogin"]=0L});
        var patched=new LocalLgimWire(protocol,store).Prepare(login,1);
        Check(protocol.TryDecodeFrame(patched,out var ack,out _) && ack!.ApiName=="ApiLoginAck","Patched LoginAck decodes");
        var f=ack!.Fields!;var addr=(Dictionary<string,object?>)f["LgChatAddr"]!;
        Check(Convert.ToInt32(f["ImType"])==2 && store.VerifyToken((string)f["LgPersonalChatToken"]!,1_000_001)==1 && (string)f["ChatToken"]! == (string)f["LgPersonalChatToken"]!,"LoginAck: ImType Lg(2) + valid personal token");
        Check(((System.Collections.IEnumerable)addr["ChatAddr"]!).Cast<object>().SequenceEqual(["127.0.0.1:3110"]) && (string)addr["NameSpace"]! == "local","LoginAck.LgChatAddr.ChatAddr = 127.0.0.1:3110");
        Check(new LocalLgimWire(protocol,store).Prepare(protocol.Frame("ApiCommAck",new Dictionary<string,object?>{["Api"]=1,["Code"]=1}),1).Length>0,"Other frames pass unchanged");

        // ---- live server + original-descriptor client, then a restart ----
        async Task<int> Phase(string phase,Func<string,string>? act=null)
        {
            var listener=new TcpListener(IPAddress.Loopback,0);listener.Start();var port=((IPEndPoint)listener.LocalEndpoint).Port;
            using var stop=new CancellationTokenSource();
            using var serverStore=new LocalLgimStore(connection,settings!);
            var server=new LocalLgimServer(serverStore);var running=server.RunAsync(listener,stop.Token);
            var info=Path.Combine(Path.GetTempPath(),"lgim-check-"+Environment.ProcessId+".json");
            File.WriteAllText(info,JsonSerializer.Serialize(new{port,phase,kingdom=kingdom1,alliance=created.AllianceId,abbr,echo=settings!.EchoToSender,maxLength=settings.MaxLength,languages=settings.LanguageChannels.Select(c=>new{conv=c.ConvId,lang=c.Lang,name=c.Name}).ToArray(),
                tokens=new Dictionary<string,string>{["1"]=serverStore.IssueToken(1),["2"]=serverStore.IssueToken(2)}}));
            try
            {
                var start=new ProcessStartInfo(python){UseShellExecute=false,RedirectStandardInput=act is not null,RedirectStandardOutput=act is not null};
                start.ArgumentList.Add(clientScript);start.ArgumentList.Add(info);
                using var process=Process.Start(start)!;
                if(act is not null)
                    // "ACTION <name>" lines of the client are membership changes done here; the answer goes to its stdin.
                    while(await process.StandardOutput.ReadLineAsync() is {} line)
                    {
                        Console.WriteLine(line);
                        if(line.StartsWith("ACTION ",StringComparison.Ordinal)){await process.StandardInput.WriteLineAsync(act(line[7..]));await process.StandardInput.FlushAsync();}
                    }
                await process.WaitForExitAsync();
                return process.ExitCode;
            }
            finally{File.Delete(info);stop.Cancel();await running;listener.Stop();}
        }
        Check(await Phase("live")==0,"Python LGIM client (original descriptor), phase live: all checks passed");
        Check((long)Sql("SELECT count(*) FROM local_lgim_messages")!>=3 && (long)Sql("SELECT max(seq) FROM local_lgim_messages WHERE conv_type=4")!>=1,"Messages stored in PostgreSQL with per-conversation sequence");
        Check(await Phase("restart")==0,"Phase restart: history, unread state and peer conversation survive a server restart");
        // local-lgim-v2: block list and translation off (fresh block table for this clone).
        Sql("DELETE FROM local_lgim_blocks");Sql("DELETE FROM local_lgim_conv_flags");Sql("DELETE FROM local_lgim_lang_members");
        Check(await Phase("social")==0,"Phase social: block list (add/remove/exists, relation push, send refusals 10/11, push filter) and translation off");
        Check((long)Sql("SELECT count(*) FROM local_lgim_blocks")! == 0,"Block list empty again after the social phase");
        // Alliance group conversation live after join/quit/kick/disband/founding (CONV_UPDATE_PUSH).
        var current=created.AllianceId;
        string Act(string name)
        {
            var code=name switch
            {
                "quit2"=>alliances.Quit(account2,2,current).Code,
                "join2"=>alliances.Apply(account2,2,current,false).Code,
                "kick2"=>alliances.Kick(account1,1,current,2).Code,
                "disband1"=>alliances.Disband(account1,1,current).Code,
                "create1"=>alliances.Create(account1,1,"Lgim "+abbr,abbr,"1",1,"",true,1,0) is var r && r.Code==LocalAllianceCodes.Ok?(current=r.AllianceId)>0?1:0:r.Code,
                _=>-1
            };
            return code==LocalAllianceCodes.Ok?"done "+current:"failed "+code;
        }
        Check(await Phase("membership",Act)==0,"Phase membership: group conversation added/removed live (join, quit, kick, disband, founding)");
        Check(alliances.Disband(account1,1,current).Code==LocalAllianceCodes.Ok,"Second fixture alliance disbanded");
        Console.WriteLine("LGIM component checks passed: "+count);
    }
}
