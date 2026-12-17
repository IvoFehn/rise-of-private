using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Npgsql;

// Real-database component checks for local-client-values-v1 and local-foreign-city-v1
// (docs/local-rules/client-values.md) with characters 1 and 2 on an owned disposable
// rok_dgwt_* clone (scripts/Test-LocalClientValues.ps1). Every request and answer is
// encoded/decoded with the original protocol schema. No client, no socket.
public static class LocalClientValueComponentChecks
{
    private const string ProtectedParent="rok_dgwt_7ef75904134f4c14a5c74f689ded7ef3";
    private static int _passed;
    private static void Check(bool ok,string name)
    {
        if(!ok)throw new InvalidOperationException("CLIENT_VALUES_CHECK_FAILED "+name);
        _passed++;Console.WriteLine("CLIENT_VALUES_CHECK_OK "+name);
    }
    private sealed record Decoded(string Name,IReadOnlyDictionary<string,object?> Fields);

    public static void Run(string cloneReceipt,string schemaPath)
    {
        var connection=Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION")??throw new InvalidDataException("Explicit clone connection required");
        var cfg=new NpgsqlConnectionStringBuilder(connection);
        using(var receipt=JsonDocument.Parse(File.ReadAllBytes(cloneReceipt)))
        {
            var r=receipt.RootElement;
            if(r.GetProperty("purpose").GetString()!="native-feature" || cfg.Database!=r.GetProperty("database").GetString() ||
               cfg.Database==ProtectedParent || cfg.Host!="127.0.0.1" || !Regex.IsMatch(cfg.Database??"","^rok_dgwt_[a-f0-9]{32}$"))
                throw new InvalidDataException("Matching owned disposable clone required");
        }
        var settings=LocalClientRules.Values??throw new InvalidDataException("clientValues must be enabled in the checked config");
        Check(LocalClientRules.ForeignCity is not null,"foreign-city-rule-enabled-in-config");
        using(var none=JsonDocument.Parse("{\"clientBuild\":\"1.1.12.20\"}"))
            Check(LocalClientRules.Parse(none.RootElement) is (null,null),"without-sections-nothing-enabled");
        using(var off=JsonDocument.Parse("{\"clientValues\":{\"enabled\":false},\"foreignCityView\":{\"enabled\":false}}"))
            Check(LocalClientRules.Parse(off.RootElement) is (null,null),"disabled-sections-nothing-enabled");

        var protocol=new VersionedProtocolAdapter(schemaPath);var clock=new NativeWorldClock();
        LocalGatewayDispatcher Session(long character,out PostgresNativeGameStore store)
        {store=new PostgresNativeGameStore(connection,character,character);return new(protocol,store,clock);}
        VersionedProtocolAdapter.GatewayFrame Req(string api,Dictionary<string,object?> fields)
        {
            if(!protocol.TryDecodeFrame(protocol.Frame(api,fields),out var frame,out _) || frame is null)throw new InvalidDataException("Request did not round-trip");
            return frame with{Fields=frame.Fields??new Dictionary<string,object?>()};
        }
        List<Decoded> Decode(byte[]? bytes)
        {
            var list=new List<Decoded>();if(bytes is null)return list;
            for(var offset=0;offset<bytes.Length;)
            {
                if(!protocol.TryDecodeFrame(bytes.AsSpan(offset),out var frame,out var used) || frame is null || used<=0)throw new InvalidDataException("Undecodable frame");
                list.Add(new(frame.ApiName??"",frame.Fields??new Dictionary<string,object?>()));offset+=used;
            }
            return list;
        }
        long Rows(string sql,params object[] values)
        {
            using var db=new NpgsqlConnection(connection);db.Open();using var cmd=new NpgsqlCommand(sql,db);
            foreach(var v in values)cmd.Parameters.AddWithValue(v);return Convert.ToInt64(cmd.ExecuteScalar());
        }
        bool Ack(List<Decoded> frames,int api,int code)=>frames.Count==1 && frames[0].Name=="ApiCommAck" &&
            frames[0].Fields["Api"] is int a && a==api && frames[0].Fields["Code"] is int c && c==code;

        const long P1=1_000_001,P2=1_000_002;
        // Same shape as TutorialMgr_Trigger.SaveTriggerTutorialState: JSON of finished trigger tutorials.
        var key="TriggerTutorialState";
        var state="{\"first_march_barbarian\":true,\"view_other_city\":true,\"attack_city\":true,\"talent_page\":true,\"skill_page\":true,\"alliance_page\":true,\"tech_page\":true}";
        var run=Guid.NewGuid().ToString("N")[..8];var runKey=key+"_"+run;

        // CV-1: 8037 stores, repeats are idempotent, answer is CommAck(8037,OK).
        var s1=Session(1,out var a1);
        Check(Ack(Decode(s1.Reply(Req("ApiSetValueReq",new(){["Id"]=P1,["Key"]=runKey,["Value"]=state}))),8037,1),"set-value-commack-ok");
        var firstStamp=Rows("SELECT updated_ms FROM local_client_values WHERE character_id=1 AND kind=1 AND key=$1",runKey);
        Thread.Sleep(5);
        Check(Ack(Decode(s1.Reply(Req("ApiSetValueReq",new(){["Id"]=P1,["Key"]=runKey,["Value"]=state}))),8037,1),"set-value-repeat-ok");
        Check(Rows("SELECT count(*) FROM local_client_values WHERE character_id=1 AND kind=1 AND key=$1",runKey)==1 &&
              Rows("SELECT updated_ms FROM local_client_values WHERE character_id=1 AND kind=1 AND key=$1",runKey)==firstStamp,"set-value-idempotent-one-row-unchanged");
        // Larger update (163-byte class) replaces the stored value.
        var larger=state.TrimEnd('}')+",\"commander_page\":true,\"barbarian_attack\":true}";
        Check(Ack(Decode(s1.Reply(Req("ApiSetValueReq",new(){["Id"]=P1,["Key"]=runKey,["Value"]=larger}))),8037,1),"set-value-update-ok");
        a1.Dispose();

        // CV-2: restart = new store and dispatcher; 8035 returns the value with schema-required fields.
        var r1=Session(1,out var b1);
        var got=Decode(r1.Reply(Req("ApiGetValueReq",new(){["Id"]=P1,["Key"]=runKey})));
        Check(got.Count==1 && got[0].Name=="ApiGetValueAck" && got[0].Fields["Code"] is 1 && got[0].Fields["Id"] is long gid && gid==P1 &&
              got[0].Fields["Key"] as string==runKey && got[0].Fields["Value"] as string==larger,"get-value-after-restart-returns-latest");
        var missing=Decode(r1.Reply(Req("ApiGetValueReq",new(){["Id"]=P1,["Key"]="never_saved_"+run})));
        Check(missing.Single().Fields["Code"] is 1 && missing.Single().Fields.GetValueOrDefault("Value") is null or "","get-value-unknown-key-empty-ok");
        // FTE_STATE remains on character_values.
        var fte=Decode(r1.Reply(Req("ApiGetValueReq",new(){["Id"]=P1,["Key"]="FTE_STATE"}))).Single();
        Check(fte.Fields["Value"] is string fv && fv.Contains("finishTutorial") &&
              Rows("SELECT count(*) FROM local_client_values WHERE key='FTE_STATE'")==0,"fte-state-unchanged-path");

        // CV-3: per character; a foreign Id is neither written nor read.
        var s2=Session(2,out var a2);
        Check(Decode(s2.Reply(Req("ApiGetValueReq",new(){["Id"]=P2,["Key"]=runKey}))).Single().Fields.GetValueOrDefault("Value") is null or "","character-2-isolated");
        Check(Ack(Decode(r1.Reply(Req("ApiSetValueReq",new(){["Id"]=P2,["Key"]=runKey+"_x",["Value"]="1"}))),8037,4) &&
              Rows("SELECT count(*) FROM local_client_values WHERE key=$1",runKey+"_x")==0,"foreign-id-set-rejected");
        Check(Decode(s2.Reply(Req("ApiGetValueReq",new(){["Id"]=P1,["Key"]=runKey}))).Single().Fields.GetValueOrDefault("Value") is null or "","foreign-id-get-empty");
        Check(Ack(Decode(s2.Reply(Req("ApiSetValueReq",new(){["Id"]=P2,["Key"]=runKey,["Value"]="{\"x\":true}"}))),8037,1) &&
              Decode(r1.Reply(Req("ApiGetValueReq",new(){["Id"]=P1,["Key"]=runKey}))).Single().Fields["Value"] as string==larger,"character-2-write-does-not-touch-1");

        // CV-4: limits.
        Check(Ack(Decode(r1.Reply(Req("ApiSetValueReq",new(){["Id"]=P1,["Key"]=new string('k',settings.MaxKeyChars+1),["Value"]="1"}))),8037,4),"key-too-long-badparam");
        Check(Ack(Decode(r1.Reply(Req("ApiSetValueReq",new(){["Id"]=P1,["Key"]="big_"+run,["Value"]=new string('v',settings.MaxValueBytes+1)}))),8037,4),"value-too-large-badparam");

        // CV-5: Value2 (bytes) and BytesKv.
        var blob=Encoding.UTF8.GetBytes("filter:"+run);
        Check(Ack(Decode(r1.Reply(Req("ApiSetValue2Req",new(){["Id"]=P1,["Key"]="FilterSettings_"+run,["Value"]=blob}))),8052,1),"set-value2-commack-ok");
        var r1b=Session(1,out var c1);var g2=Decode(r1b.Reply(Req("ApiGetValue2Req",new(){["Id"]=P1,["Key"]="FilterSettings_"+run}))).Single();
        Check(g2.Name=="ApiGetValue2Ack" && g2.Fields["Code"] is 1 && g2.Fields["Value"] is byte[] gb && gb.SequenceEqual(blob),"get-value2-after-restart");
        var kv=Encoding.UTF8.GetBytes("{\"profiles\":[1,2]}");
        // KVBytesHandler sends 9822 without expectedApi: no frame historically; local-idle-requests-v1 completes it with CommAck(9822,OK).
        var kvSet=r1.Reply(Req("ApiBytesKvSet",new(){["Key"]="TroopProfile_"+run,["value"]=kv}));
        Check(LocalClientRules.Idle is null?kvSet is { Length:0 }:Ack(Decode(kvSet),9822,1),LocalClientRules.Idle is null?"bytes-kv-set-no-frame":"bytes-kv-set-commack-ok-idle-requests");
        var kvAck=Decode(r1b.Reply(Req("ApiBytesKvGet",new(){["Key"]="TroopProfile_"+run}))).Single();
        Check(kvAck.Name=="ApiBytesKvAck" && kvAck.Fields["value"] is byte[] kb && kb.SequenceEqual(kv),"bytes-kv-get-after-restart");
        Check(Decode(s2.Reply(Req("ApiBytesKvGet",new(){["Key"]="TroopProfile_"+run}))).Single().Fields.GetValueOrDefault("value") is null or byte[]{Length:0},"bytes-kv-character-2-isolated");

        // FV-1: foreign city view returns the target's completed buildings with required fields.
        var expected=Rows("SELECT count(*) FROM buildings WHERE character_id=2 AND level>=1 AND coalesce(state,1)<>4");
        Check(r1.IsForeignBuildingRequest(Req("ApiGetBuildingListReq",new(){["PlayerId"]=P2})) &&
              !r1.IsForeignBuildingRequest(Req("ApiGetBuildingListReq",new(){["PlayerId"]=P1})),"foreign-request-detection");
        var foreign=Decode(r1.Reply(Req("ApiGetBuildingListReq",new(){["PlayerId"]=P2,["ViewerId"]=P1}))).Single();
        var list=((IEnumerable<object?>)foreign.Fields["List"]!).Cast<Dictionary<string,object?>>().ToArray();
        Check(foreign.Name=="ApiGetBuildingListAck" && foreign.Fields["PlayerId"] is long fp && fp==P2 && list.Length==expected && expected>1,"foreign-list-player-and-count");
        Check(list.All(b=>b["Id"] is string && b["Type"] is int && b["Level"] is int lv && lv>=1 && b["State"] is int st && st==1 &&
              b["Pos"] is Dictionary<string,object?> p && p["X"] is int && p["Y"] is int),"foreign-list-required-fields");
        var hallLevel=Rows("SELECT level FROM buildings WHERE character_id=2 AND id='1'");
        Check(list.Any(b=>(int)b["Type"]! ==1 && (int)b["Level"]! ==hallLevel && b["Id"] as string=="local-town-center"),"foreign-list-town-hall");
        var wall=Rows("SELECT count(*) FROM buildings WHERE character_id=2 AND kind='6'");
        Check(wall==0 || list.Any(b=>(int)b["Type"]! ==6),"foreign-list-city-wall");
        var ownCount=Rows("SELECT count(*) FROM buildings WHERE character_id=1");
        Check(!list.Any(b=>b["Id"] as string is { } id && id!="local-town-center" && id!="local-city-wall" && id!="local-barracks-1" &&
              Rows("SELECT count(*) FROM buildings WHERE character_id=1 AND id=$1",id)>0) && ownCount>0,"foreign-list-has-no-viewer-buildings");
        Check(Ack(Decode(r1.Reply(Req("ApiGetBuildingListReq",new(){["PlayerId"]=1_000_999L}))),203,4),"unknown-player-badparam");
        var own=Decode(r1.Reply(Req("ApiGetBuildingListReq",new(){["PlayerId"]=P1}))).Single();
        Check(own.Fields["PlayerId"] is long op && op==P1,"own-request-unchanged-own-player");

        // OFF: without the switches the historical replies return.
        var (savedValues,savedForeign)=(LocalClientRules.Values,LocalClientRules.ForeignCity);
        try
        {
            LocalClientRules.Values=null;LocalClientRules.ForeignCity=null;
            Check(Ack(Decode(r1.Reply(Req("ApiSetValueReq",new(){["Id"]=P1,["Key"]="off_"+run,["Value"]="1"}))),8037,1) &&
                  Rows("SELECT count(*) FROM local_client_values WHERE key=$1","off_"+run)==0,"off-set-value-historical");
            Check(Decode(r1.Reply(Req("ApiGetValueReq",new(){["Id"]=P1,["Key"]=runKey}))).Single().Fields.GetValueOrDefault("Value") is null or "","off-get-value-historical-empty");
            Check(!r1.IsForeignBuildingRequest(Req("ApiGetBuildingListReq",new(){["PlayerId"]=P2})) &&
                  Decode(r1.Reply(Req("ApiGetBuildingListReq",new(){["PlayerId"]=P2}))).Single().Fields["PlayerId"] is long hp && hp==P1,"off-building-list-historical");
        }
        finally{LocalClientRules.Values=savedValues;LocalClientRules.ForeignCity=savedForeign;}
        b1.Dispose();a2.Dispose();c1.Dispose();
        Console.WriteLine($"CLIENT_VALUES_CHECKS_PASSED {_passed}");
    }
}
