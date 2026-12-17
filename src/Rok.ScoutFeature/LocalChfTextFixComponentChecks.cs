using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;

// Component test for local-chf-text-v1: config parsing, /get/urls transformation, chffileinfo.txt contract and
// file routes over real HTTP on an ephemeral loopback port (never the game/SDK ports), switch-off behaviour.
// No client, no database. Temporary files only in the system temp folder (deleted afterwards).
public static class LocalChfTextFixComponentChecks
{
    public static void Run(string enabledRulesPath,string urlsFixturePath,string shippedRulesPath)
    {
        var checks=0;
        void Check(bool ok,string name){if(!ok)throw new InvalidOperationException("CHF text fix check failed: "+name);checks++;}
        var fixture=File.ReadAllText(urlsFixturePath);

        // Client crc: zlib.crc32(data, 0xffffffff); "123456789" -> 3523400311 (independently computed).
        Check(LocalChfTextFix.Crc32(Encoding.ASCII.GetBytes("123456789"))==3523400311u,"client crc32 test vector");

        // Shipped config (since fa85701): chfTextFix on, version above the original 639064 (read as JSON only; files are local).
        using(var shipped=System.Text.Json.JsonDocument.Parse(File.ReadAllBytes(shippedRulesPath)))
        {
            var s=shipped.RootElement.GetProperty("chfTextFix");
            Check(s.GetProperty("enabled").GetBoolean() && s.GetProperty("version").GetInt64()>639064,"shipped config: chfTextFix enabled above 639064");
            // local-lyceum-help-label-v1: version above the 639065 already delivered (clients holding 639065 must reload),
            // chf.dat = the built package from the CHF directory, never the client's own save file.
            Check(s.GetProperty("version").GetInt64()>=639066,"shipped config: version >= 639066 (help label package)");
            var shippedChf=s.GetProperty("files").EnumerateArray().Single(f=>f.GetProperty("name").GetString()=="chf.dat");
            Check(!shippedChf.TryGetProperty("source",out _) && !shippedChf.TryGetProperty("crc32",out _),"shipped config: chf.dat from the CHF directory (built), not pinned to the client save");
        }
        var temp=Directory.CreateTempSubdirectory("rok-chf-check-");
        try
        {
            var chf=Enumerable.Range(0,4096).Select(i=>(byte)(i*7+3)).ToArray();
            var lc=Encoding.UTF8.GetBytes("PK-synthetic-CHF_lc_scout-Verstärkungen");
            File.WriteAllBytes(Path.Combine(temp.FullName,"chf.dat"),chf);
            File.WriteAllBytes(Path.Combine(temp.FullName,"CHF_lc_scout.dat"),lc);
            var chfCrc=LocalChfTextFix.Crc32(chf).ToString();
            string Section(string files,string extra="")=>
                "{\"chfTextFix\":{\"enabled\":true,\"revision\":\"local-chf-text-v1\",\"version\":639065,\"directory\":"+JsonSerializer.Serialize(temp.FullName)+extra+",\"files\":["+files+"]}}";
            LocalChfTextFix? Parse(string json){using var d=JsonDocument.Parse(json);return LocalChfTextFix.Parse(d.RootElement,temp.FullName);}
            bool Throws(string json){try{Parse(json);return false;}catch(InvalidDataException){return true;}}
            var good="{\"name\":\"chf.dat\",\"crc32\":\""+chfCrc+"\",\"size\":\"4096\"},{\"name\":\"CHF_lc_scout.dat\"},{\"name\":\"CHF_lc_other.dat\",\"crc32\":\"1\",\"size\":\"2\"}";

            Check(Parse("{}") is null,"absent section is off");
            Check(Parse("{\"chfTextFix\":{\"enabled\":false}}") is null,"disabled section is off");
            Check(Throws(Section(good).Replace("local-chf-text-v1","local-chf-text-v0")),"bad revision refused");
            Check(Throws(Section(good).Replace("639065","636900")),"version <= SFListVersion refused");
            Check(Throws(Section("{\"name\":\"CHF_lc_scout.dat\"}")),"missing chf.dat refused");
            Check(Throws(Section("{\"name\":\"chf.dat\"}")),"no CHF_ text file refused");
            Check(Throws(Section(good+",{\"name\":\"chf.dat\"}")),"duplicate name refused");
            Check(Throws(Section(good+",{\"name\":\"../x.dat\",\"crc32\":\"1\",\"size\":\"1\"}")),"path name refused");
            Check(Throws(Section(good+",{\"name\":\"chffileinfo.txt\",\"crc32\":\"1\",\"size\":\"1\"}")),"file info name refused");
            // local-lyceum-help-label-v1: a source that changed under pinned crc32 AND size (the client's own save/chf.dat
            // after it downloaded the patched package) is listed with the configured values and not served.
            var drifted=Parse(Section(good.Replace(chfCrc,"12345")))!;
            Check(drifted.Files[0] is {Name:"chf.dat",Crc32:"12345",Size:"4096",Content:null} && drifted.Warnings.Count==1,"crc mismatch with crc+size pinned: listed only, warned");
            var resized=Parse(Section(good.Replace("\"size\":\"4096\"","\"size\":\"4095\"")))!;
            Check(resized.Files[0] is {Crc32:var rc,Size:"4095",Content:null} && rc==chfCrc && resized.Warnings.Count==1,"size mismatch with crc+size pinned: listed only, warned");
            Check(Throws(Section("{\"name\":\"chf.dat\",\"crc32\":\"12345\"},{\"name\":\"CHF_lc_scout.dat\"}")),"crc mismatch with only crc pinned refused");
            Check(Throws(Section("{\"name\":\"chf.dat\",\"size\":\"4095\"},{\"name\":\"CHF_lc_scout.dat\"}")),"size mismatch with only size pinned refused");
            Check(Throws(Section(good+",{\"name\":\"CHF_lc_missing.dat\"}")),"missing file without crc refused");

            var fix=Parse(Section(good))!;
            Check(fix.Version==639065 && fix.Files.Count==3 && fix.Warnings.Count==0,"enabled section parses");
            Check(fix.Files[0] is {Name:"chf.dat",Size:"4096",Content:not null} && fix.Files[0].Crc32==chfCrc,"chf.dat crc/size from bytes");
            Check(fix.Files[1].Content is not null && fix.Files[1].Crc32==LocalChfTextFix.Crc32(lc).ToString() && fix.Files[1].Size==lc.Length.ToString(),"CHF_lc_scout.dat crc/size from bytes");
            Check(fix.Files[2] is {Content:null,Crc32:"1",Size:"2"},"unavailable file listed only");

            // /get/urls: only Others.CHF.version changes.
            var applied=fix.ApplyToUrls(fixture);
            var before=JsonNode.Parse(fixture)!.AsObject();var after=JsonNode.Parse(applied)!.AsObject();
            var beforeOthers=JsonNode.Parse(before["Others"]!.GetValue<string>())!.AsObject();
            var afterOthers=JsonNode.Parse(after["Others"]!.GetValue<string>())!.AsObject();
            Check(afterOthers["CHF"]!["version"]!.GetValue<long>()==639065,"urls CHF.version = configured version");
            foreach(var key in new[]{"Addr","level","skipLocal","SingleFileTimeout"})
                Check(JsonNode.DeepEquals(beforeOthers["CHF"]![key],afterOthers["CHF"]![key]),"urls CHF."+key+" unchanged");
            Check(((JsonObject)afterOthers["CHF"]!).Count==((JsonObject)beforeOthers["CHF"]!).Count,"urls CHF has no extra field");
            afterOthers["CHF"]!["version"]=beforeOthers["CHF"]!["version"]!.DeepClone();
            Check(JsonNode.DeepEquals(beforeOthers,afterOthers),"urls Others otherwise unchanged");
            before.Remove("Others");after.Remove("Others");
            Check(JsonNode.DeepEquals(before,after),"urls root otherwise unchanged");

            // HTTP routes at the CHF.Addr path.
            Check(LocalChfTextFix.AddrPrefixes(fixture).SequenceEqual(new[]{"/"}),"fixture CHF.Addr path is /");
            RunHttp(fix,fixture,async client=>
            {
                var urls=await Get(client,HttpMethod.Post,"/get/urls");
                Check(urls.Status==200 && Encoding.UTF8.GetString(urls.Body)==applied,"POST /get/urls serves the transformed fixture");
                var info=await Get(client,HttpMethod.Get,"/chffileinfo.txt?t=1");
                Check(info.Status==200,"chffileinfo.txt 200");
                using var doc=JsonDocument.Parse(info.Body);var root=doc.RootElement;
                Check(root.GetProperty("version").ValueKind==JsonValueKind.String && root.GetProperty("version").GetString()=="639065","file info version string");
                var list=root.GetProperty("filelist");
                Check(list.EnumerateObject().Select(p=>p.Name).SequenceEqual(new[]{"chf.dat","CHF_lc_scout.dat","CHF_lc_other.dat"}),"file info lists all configured names");
                foreach(var p in list.EnumerateObject())
                    Check(p.Value.GetProperty("crc32").ValueKind==JsonValueKind.String && p.Value.GetProperty("size").ValueKind==JsonValueKind.String,"file info strings "+p.Name);
                Check(list.GetProperty("chf.dat").GetProperty("crc32").GetString()==chfCrc && list.GetProperty("chf.dat").GetProperty("size").GetString()=="4096","file info chf.dat crc/size");
                var served=await Get(client,HttpMethod.Get,"/chf.dat");
                Check(served.Status==200 && served.Body.SequenceEqual(chf),"chf.dat bytes");
                var lcServed=await Get(client,HttpMethod.Get,"/CHF_lc_scout.dat");
                Check(lcServed.Status==200 && lcServed.Body.SequenceEqual(lc),"CHF_lc_scout.dat bytes");
                Check(LocalChfTextFix.Crc32(lcServed.Body).ToString()==list.GetProperty("CHF_lc_scout.dat").GetProperty("crc32").GetString(),"served bytes match listed crc32");
                Check((await Get(client,HttpMethod.Get,"/CHF_lc_other.dat")).Status==404,"listed-only file 404");
                Check((await Get(client,HttpMethod.Get,"/lc_scout.dat")).Status==404,"unlisted file 404");
                Check((await Get(client,HttpMethod.Post,"/chffileinfo.txt")).Status is 404 or 405,"file info POST not answered");
            });
            // Addr with a sub path: routes move with it.
            var subFixture=fixture.Replace("\\\"CHF\\\":{\\\"Addr\\\":\\\"https://127.0.0.1/\\\"","\\\"CHF\\\":{\\\"Addr\\\":\\\"https://127.0.0.1/chf/\\\"");
            Check(subFixture!=fixture && LocalChfTextFix.AddrPrefixes(subFixture).SequenceEqual(new[]{"/chf/"}),"sub path Addr parsed");
            RunHttp(fix,subFixture,async client=>
            {
                Check((await Get(client,HttpMethod.Get,"/chf/chffileinfo.txt")).Status==200,"sub path file info 200");
                Check((await Get(client,HttpMethod.Get,"/chf/chf.dat")).Status==200,"sub path chf.dat 200");
                Check((await Get(client,HttpMethod.Get,"/chffileinfo.txt")).Status==404,"root file info 404 with sub path");
            });
            // Switch off: byte-identical /get/urls, no CHF routes.
            RunHttp(null,fixture,async client=>
            {
                var urls=await Get(client,HttpMethod.Post,"/get/urls");
                Check(urls.Status==200 && urls.Body.SequenceEqual(Encoding.UTF8.GetBytes(fixture)),"switch off: /get/urls byte-identical");
                Check((await Get(client,HttpMethod.Get,"/chffileinfo.txt")).Status==404,"switch off: chffileinfo.txt 404");
                Check((await Get(client,HttpMethod.Get,"/chf.dat")).Status==404,"switch off: chf.dat 404");
                Check((await Get(client,HttpMethod.Get,"/CHF_lc_scout.dat")).Status==404,"switch off: CHF_lc_scout.dat 404");
            });
        }
        finally{temp.Delete(true);}

        // Test environment rules: the real package (chf.dat built by scripts/Build-ChfTextTable.py from Lilith's 639064
        // file with the Lyceum help label row, the built CHF_lc_scout.dat).
        var real=LocalChfTextFix.Load(enabledRulesPath)??throw new InvalidOperationException("CHF text fix check failed: test rules have chfTextFix disabled");
        Check(real.Version>=639066 && real.Warnings.Count==0,"test rules version >= 639066 without warnings");
        var realChf=real.Files.Single(f=>f.Name=="chf.dat");
        Check(realChf.Content is not null && realChf.Crc32!="2236407714","test rules chf.dat served and not the unpatched 639064 package");
        var textTable=ChfMember(realChf.Content!,"CHF_CHFText_text.ls");
        Check(ChfMember(realChf.Content!,"CHF_CHFHead.ls") is {Length:>0},"test rules chf.dat keeps CHF_CHFHead.ls");
        Check(textTable.AsSpan().IndexOf(Encoding.UTF8.GetBytes("LC_OPERATIONAL_THANKSGIVING_DINNER_NEED_BUTTON\0"))>0,"test rules chf.dat: CHFText_text has the Lyceum help label row");
        Check(textTable.AsSpan().IndexOf(Encoding.UTF8.GetBytes("LC_EVENT_RANK_REWARD_INDIVIDUAL_LEVEL_REWARDS_TIPS6\0"))>0,"test rules chf.dat: CHFText_text keeps Lilith's rows");
        // (strings of 32+ bytes are stored unmasked; shorter ones carry the engine's block mask)
        var realLc=real.Files.Single(f=>f.Name=="CHF_lc_scout.dat");
        Check(realLc.Content is {Length:>4} c && c[0]==(byte)'P' && c[1]==(byte)'K',"test rules CHF_lc_scout.dat present (zip)");
        Check(real.ApplyToUrls(fixture).Contains("\\\"version\\\":"+real.Version),"test rules applied to the fixture");
        Console.WriteLine("CHF test package: "+real.Describe());
        Console.WriteLine($"CHF_TEXT_FIX_COMPONENT_OK checks={checks}");
    }

    // One member of a chf.dat zip with the outer transform removed (byte 0 = 0x1b stays, every full 16-byte block from
    // offset 1 to len-16 XOR 0x63; scripts/chf_lua_chunk.py). Returns the plain Lua chunk (header \x1bLuaQ).
    private static byte[] ChfMember(byte[] package,string name)
    {
        using var zip=new System.IO.Compression.ZipArchive(new MemoryStream(package),System.IO.Compression.ZipArchiveMode.Read);
        var entry=zip.GetEntry(name)??throw new InvalidOperationException("CHF text fix check failed: chf.dat lacks "+name);
        using var stream=entry.Open();using var copy=new MemoryStream();stream.CopyTo(copy);
        var data=copy.ToArray();
        for(var at=1;at<data.Length-16;at+=16)for(var i=at;i<at+16;i++)data[i]^=0x63;
        if(data.Length<5 || data[0]!=0x1b || data[1]!=(byte)'L' || data[2]!=(byte)'u' || data[3]!=(byte)'a' || data[4]!=(byte)'Q')
            throw new InvalidOperationException("CHF text fix check failed: "+name+" is not a chf.dat Lua member");
        return data;
    }

    private static void RunHttp(LocalChfTextFix? fix,string fixture,Func<HttpClient,Task> body)
    {
        var builder=WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(o=>o.Listen(IPAddress.Loopback,0));
        var app=builder.Build();
        // Same composition as Program.cs.
        var served=fix is null?fixture:fix.ApplyToUrls(fixture);
        app.MapMethods("/get/urls",["GET","POST"],()=>Results.Text(served,"application/json"));
        LocalChfTextFix.Map(app,fix,fixture,app.Logger);
        app.StartAsync().GetAwaiter().GetResult();
        try
        {
            var address=app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            using var client=new HttpClient{BaseAddress=new Uri(address)};
            body(client).GetAwaiter().GetResult();
        }
        finally{app.StopAsync().GetAwaiter().GetResult();((IDisposable)app).Dispose();}
    }

    private static async Task<(int Status,byte[] Body)> Get(HttpClient client,HttpMethod method,string path)
    {
        using var request=new HttpRequestMessage(method,path);
        using var response=await client.SendAsync(request);
        return ((int)response.StatusCode,await response.Content.ReadAsByteArrayAsync());
    }
}
