using System.Collections;
using System.Text.Json;
using System.Text.RegularExpressions;
using Npgsql;
using Rok.Persistence;

// Component checks for the map emotes (local-emoji-v1, docs/local-rules/emoji.md) on an owned disposable
// rok_dgwt_* clone, characters 1 and 2 (scripts/Test-LocalEmoji.ps1). No client, no socket.
// Replays the client paths of the disassembled 1.1.12.20 Lua: EmojiHandler.BuildAllEmojiDetail (List rows
// need an emoji_Emoji config), BuildAllSlotList, UIObjectEmojiPopup.HandleSlots (six slots, 0 or a known id),
// equip/unequip notifications and the ApiMapEmojiNtf fan-out of ApiEmojiUseReq.
public static class LocalEmojiComponentChecks
{
    private const string ProtectedParent="rok_dgwt_7ef75904134f4c14a5c74f689ded7ef3";
    private static int _passed;
    private static void Check(bool ok,string name)
    {
        if(!ok)throw new InvalidOperationException("EMOJI_CHECK_FAILED "+name);
        _passed++;Console.WriteLine("EMOJI_CHECK_OK "+name);
    }
    private sealed record Decoded(string Name,IReadOnlyDictionary<string,object?> Fields);

    public static void Run(string cloneReceipt,string schemaPath,string rulesPath)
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
        var rule=LocalClientRules.Emoji??throw new InvalidDataException("emoji must be enabled in the checked config");

        // A: catalogue, slot rules, configuration parsing (pure).
        var free=LocalEmojiCatalog.Free;
        Check(free.Count==52 && free.Select(e=>e.Id).Distinct().Count()==52 && free.Count(e=>e.Type==1)==6 && free.Count(e=>e.Type==2)==46,"catalogue-52-free-rows-6-graph-46-text");
        Check(free.All(e=>e.LastTime==3 && e.Resource.Length>0) && LocalEmojiCatalog.Find(49) is null && LocalEmojiCatalog.Find(0) is null,"catalogue-values-and-gaps");
        Check(LocalEmojiCatalog.Normalize(1,[]).SequenceEqual(new int[6]) && LocalEmojiCatalog.Normalize(1,[7,1,1,999,2,3,4,5]).SequenceEqual([0,1,0,0,2,3]),"normalize-six-entries-foreign-duplicate-unknown-zero");
        Check(LocalEmojiCatalog.Equip([1,2,3,4,5,6],7,0).Code==501 && LocalEmojiCatalog.Equip([1,0,3,4,5,6],1,0).Code==504 &&
              LocalEmojiCatalog.Equip([1,0,3,4,5,6],999,0).Code==503 && LocalEmojiCatalog.Equip([1,0,3,4,5,6],2,7).Code==503,"equip-error-codes");
        Check(LocalEmojiCatalog.Equip([1,0,3,0,5,6],2,0) is {Code:0,Replaced:0} e0 && e0.Slots.SequenceEqual([1,2,3,0,5,6]) &&
              LocalEmojiCatalog.Equip([1,0,3,4,5,6],2,4) is {Code:0,Replaced:4} e1 && e1.Slots.SequenceEqual([1,0,3,2,5,6]),"equip-first-empty-or-explicit-slot");
        Check(LocalEmojiCatalog.UnEquip([1,2,3,4,5,6],3) is {Code:0} u && u.Slots.SequenceEqual([1,2,0,4,5,6]) && LocalEmojiCatalog.UnEquip([1,2,0,4,5,6],3).Code==504,"unequip-in-place");
        Check(rule.GraphSlots.SequenceEqual([1,2,3,4,5,6]) && rule.TextSlots.SequenceEqual([7,8,9,10,11,12]),"config-default-slots");
        using(var none=JsonDocument.Parse("{}"))Check(LocalEmojiCatalog.Parse(none.RootElement) is null,"without-section-off");
        using(var off=JsonDocument.Parse("{\"emoji\":{\"enabled\":false}}"))Check(LocalEmojiCatalog.Parse(off.RootElement) is null,"disabled-section-off");
        foreach(var bad in new[]{"{\"emoji\":{\"enabled\":true,\"revision\":\"x\",\"defaultSlots\":{\"graph\":[],\"text\":[]}}}",
                                 "{\"emoji\":{\"enabled\":true,\"revision\":\"local-emoji-v1\",\"defaultSlots\":{\"graph\":[7],\"text\":[]}}}",
                                 "{\"emoji\":{\"enabled\":true,\"revision\":\"local-emoji-v1\",\"defaultSlots\":{\"graph\":[1,1],\"text\":[]}}}",
                                 "{\"emoji\":{\"enabled\":true,\"revision\":\"local-emoji-v1\",\"defaultSlots\":{\"graph\":[1,2,3,4,5,6,0],\"text\":[]}}}"})
        {
            using var doc=JsonDocument.Parse(bad);var refused=false;
            try{LocalEmojiCatalog.Parse(doc.RootElement);}catch(InvalidDataException){refused=true;}
            Check(refused,"bad-config-refused "+bad.Length);
        }

        var protocol=new VersionedProtocolAdapter(schemaPath);var clock=new NativeWorldClock();
        var required=Required.Load(schemaPath,out var apiMessages);
        LocalGatewayDispatcher Session(long character)=>new(protocol,new PostgresNativeGameStore(connection,character,character),clock);
        VersionedProtocolAdapter.GatewayFrame Req(string api,Dictionary<string,object?>? fields=null)
        {
            // Message-less requests (ApiEmojiDetailReq) carry no payload; the gateway decodes them to an empty field set.
            if(apiMessages[api] is null)return new(protocol.ApiId(api),api,new Dictionary<string,object?>());
            if(!protocol.TryDecodeFrame(protocol.Frame(api,fields??new()),out var frame,out _) || frame is null)throw new InvalidDataException("Request did not round-trip");
            return frame with{Fields=frame.Fields??new Dictionary<string,object?>()};
        }
        List<Decoded> Decode(byte[]? bytes,string context)
        {
            var list=new List<Decoded>();if(bytes is null)return list;
            for(var offset=0;offset<bytes.Length;)
            {
                if(!protocol.TryDecodeFrame(bytes.AsSpan(offset),out var frame,out var used) || frame is null || used<=0)throw new InvalidDataException("Undecodable frame");
                var d=new Decoded(frame.ApiName??"",frame.Fields??new Dictionary<string,object?>());
                var message=apiMessages.GetValueOrDefault(d.Name)??throw new InvalidDataException("Answer without payload schema: "+d.Name);
                var missing=required.Missing(message,d.Fields);
                if(missing.Count>0)throw new InvalidOperationException($"EMOJI_CHECK_FAILED required-fields {context} {d.Name}: {string.Join(",",missing)}");
                list.Add(d);offset+=used;
            }
            return list;
        }
        static List<IReadOnlyDictionary<string,object?>> L(IReadOnlyDictionary<string,object?> f,string k)=>
            f.GetValueOrDefault(k) is IEnumerable e and not string?e.Cast<IReadOnlyDictionary<string,object?>>().ToList():[];
        static int[] Ints(object? v)=>v is IEnumerable e and not string?e.Cast<object>().Select(Convert.ToInt32).ToArray():[];
        static bool Comm(Decoded d,int api,int code)=>d.Name=="ApiCommAck" && d.Fields["Api"] is int a && a==api && d.Fields["Code"] is int c && c==code;

        // Client replay of the detail Ack: BuildAllEmojiDetail keeps rows with a config (Enable 1), BuildAllSlotList
        // per type, HandleSlots for both show types (slot 0 hidden, else cfg and detail must exist).
        (Dictionary<int,int> Status,Dictionary<int,int[]> Slots) ClientDetail(Decoded ack,string context)
        {
            Check(ack.Name=="ApiEmojiDetailAck","detail-ack "+context);
            var status=new Dictionary<int,int>();
            foreach(var row in L(ack.Fields,"List"))
            {
                var id=Convert.ToInt32(row["EmojiId"]);var e=LocalEmojiCatalog.Find(id);
                Check(e is not null && (string)row["ResId"]! ==e.Resource && Convert.ToInt32(row["Type"])==e.Type && Convert.ToInt64(row["LastTick"])==e.LastTime*1000L,"detail-row-matches-config "+context+" "+id);
                status[id]=Convert.ToInt32(row["Status"]);
            }
            var slots=L(ack.Fields,"Groups").ToDictionary(g=>Convert.ToInt32(g["type"]),g=>Ints(g["Slots"]));
            foreach(var type in new[]{1,2})
            {
                Check(slots.TryGetValue(type,out var s) && s.Length==6,"handle-slots-six-entries "+context+" type "+type);
                foreach(var id in s!)Check(id==0 || LocalEmojiCatalog.Find(id) is {} e && e.Type==type && status.ContainsKey(id),"handle-slots-config-and-detail "+context+" "+id);
            }
            return(status,slots);
        }

        // B: rule off: historical rows, six empty slots (crash fix), no equip/use answers.
        LocalClientRules.Emoji=null;
        try
        {
            var off=ClientDetail(Decode(Session(1).Reply(Req("ApiEmojiDetailReq")),"off").Single(),"off");
            Check(off.Status.Keys.Order().SequenceEqual([1,7]) && off.Slots.Values.All(s=>s.All(x=>x==0)),"rule-off-two-rows-empty-six-slots");
            Check(Session(1).Reply(Req("ApiEmojiEquipReq",new(){["EmojiId"]=13,["SlotIndex"]=0})) is null &&
                  Session(1).Reply(Req("ApiEmojiUseReq",new(){["EmojiId"]=1,["CharId"]=1_000_001L})) is null,"rule-off-no-equip-or-use-answer");
        }
        finally{LocalClientRules.Emoji=rule;}

        // C: defaults for a character without stored slots.
        using(var db=new NpgsqlConnection(connection)){db.Open();using var cmd=new NpgsqlCommand("SELECT to_regclass('local_emoji_slots') IS NOT NULL",db);
            if(cmd.ExecuteScalar() is true){using var del=new NpgsqlCommand("DELETE FROM local_emoji_slots WHERE character_id IN (1,2)",db);del.ExecuteNonQuery();}}
        var s1=Session(1);
        var first=ClientDetail(Decode(s1.Reply(Req("ApiEmojiDetailReq")),"defaults").Single(),"defaults");
        Check(first.Status.Count==52 && first.Slots[1].SequenceEqual([1,2,3,4,5,6]) && first.Slots[2].SequenceEqual([7,8,9,10,11,12]),"defaults-all-free-rows-default-slots");
        Check(first.Status.All(kv=>kv.Value==(kv.Key<=12?2:1)),"defaults-equipped-status-2-others-1");

        // D: equip / unequip (CommAck last, state notifications before).
        List<Decoded> Send(LocalGatewayDispatcher s,string api,Dictionary<string,object?> fields,string context)=>Decode(s.Reply(Req(api,fields)),context);
        var un=Send(s1,"ApiEmojiUnEquipReq",new(){["EmojiId"]=3},"unequip-3");
        Check(un.Select(f=>f.Name).SequenceEqual(["ApiEmojiElemNtf","ApiEmojiEquipNtf","ApiCommAck"]) && Comm(un[2],935,1),"unequip-frames");
        Check(Convert.ToInt32(un[0].Fields["EmojiId"])==3 && Convert.ToInt32(un[0].Fields["Status"])==1 &&
              Convert.ToInt32(un[1].Fields["type"])==1 && Ints(un[1].Fields["Slots"]).SequenceEqual([1,2,0,4,5,6]),"unequip-elem-unlocked-slot-emptied");
        Check(Comm(Send(s1,"ApiEmojiUnEquipReq",new(){["EmojiId"]=3},"unequip-again").Single(),935,504),"unequip-not-equipped-status-error");
        var eq=Send(s1,"ApiEmojiEquipReq",new(){["EmojiId"]=3,["SlotIndex"]=0},"equip-3");
        Check(eq.Select(f=>f.Name).SequenceEqual(["ApiEmojiElemNtf","ApiEmojiEquipNtf","ApiCommAck"]) && Comm(eq[2],934,1) &&
              Convert.ToInt32(eq[0].Fields["Status"])==2 && Ints(eq[1].Fields["Slots"]).SequenceEqual([1,2,3,4,5,6]),"equip-first-empty-slot");
        Check(Comm(Send(s1,"ApiEmojiEquipReq",new(){["EmojiId"]=3,["SlotIndex"]=0},"equip-again").Single(),934,504),"equip-equipped-status-error");
        Check(Comm(Send(s1,"ApiEmojiEquipReq",new(){["EmojiId"]=13,["SlotIndex"]=0},"equip-full").Single(),934,501),"equip-full-max-slot-reached");
        Check(Comm(Send(s1,"ApiEmojiEquipReq",new(){["EmojiId"]=100,["SlotIndex"]=0},"equip-locked").Single(),934,503),"equip-not-owned-invalid");
        var swap=Send(s1,"ApiEmojiEquipReq",new(){["EmojiId"]=13,["SlotIndex"]=2},"equip-swap");
        Check(swap.Select(f=>f.Name).SequenceEqual(["ApiEmojiElemNtf","ApiEmojiElemNtf","ApiEmojiEquipNtf","ApiCommAck"]) &&
              Convert.ToInt32(swap[0].Fields["EmojiId"])==13 && Convert.ToInt32(swap[0].Fields["Status"])==2 &&
              Convert.ToInt32(swap[1].Fields["EmojiId"])==8 && Convert.ToInt32(swap[1].Fields["Status"])==1 &&
              Ints(swap[2].Fields["Slots"]).SequenceEqual([7,13,9,10,11,12]),"equip-explicit-slot-replaces-and-unlocks-old");
        var restart=ClientDetail(Decode(Session(1).Reply(Req("ApiEmojiDetailReq")),"restart").Single(),"restart");
        Check(restart.Slots[2].SequenceEqual([7,13,9,10,11,12]) && restart.Status[13]==2 && restart.Status[8]==1,"slots-persisted-after-restart");
        var other=ClientDetail(Decode(Session(2).Reply(Req("ApiEmojiDetailReq")),"character-2").Single(),"character-2");
        Check(other.Slots[2].SequenceEqual([7,8,9,10,11,12]),"slots-per-character");
        // Without the world service: 932 is completed by CommAck.
        Check(Comm(Send(s1,"ApiEmojiUseReq",new(){["EmojiId"]=13,["CharId"]=1_000_001L},"use-no-world").Single(),932,1) &&
              Comm(Send(s1,"ApiEmojiUseReq",new(){["EmojiId"]=100,["CharId"]=1_000_001L},"use-locked-no-world").Single(),932,503),"use-commack-without-world");

        // E: ApiEmojiUseReq fan-out through the world map service.
        var spawn=LocalGatewayDispatcher.LegacyMapSpawn();
        var worldConfig=WorldMapConfig.Load(rulesPath,spawn.X,spawn.Y)??throw new InvalidDataException("worldMap must be enabled in the checked config");
        using var world=new WorldMapService(worldConfig with{ConsumeItems=false},connection,protocol,clock,(a,c)=>c*1000,backgroundPump:false);
        world.Initialize();
        var a=world.Open(new PostgresNativeGameStore(connection,1,1),Session(1));
        var b=world.Open(new PostgresNativeGameStore(connection,2,2),Session(2));
        var c1=world.Registry.Get(1_000_001)!;
        a.EnterWorldMap();b.EnterWorldMap();
        a.UpdateView(View(c1.X,c1.Y));var bView=b.UpdateView(View(c1.X,c1.Y));
        world.PumpOnce();Drain(protocol,a);var bPushed=Drain(protocol,b);
        // core-100 (client test core100-002: B saw no emote over A's castle): the id under which B's 1004 view announces A's
        // castle (MapObject.CharId -> WorldMapHandler.BuildCharId(CharId) = CharId*100 + session hash 0 -> WorldMgr object)
        // must be exactly the MapEmojiNtf.CharId B receives.
        static IEnumerable<(string Key,object? Value)> Walk(object? v)
        {
            if(v is IReadOnlyDictionary<string,object?> d){foreach(var (k,x) in d){yield return(k,x);foreach(var y in Walk(x))yield return y;}}
            else if(v is System.Collections.IEnumerable e && v is not string && v is not byte[])foreach(var x in e)foreach(var y in Walk(x))yield return y;
        }
        var bViewFrames=new List<Decoded>();
        for(var at=0;bView is {Length:>0} && at<bView.Length;)
        {
            if(!protocol.TryDecodeFrame(bView.AsSpan(at),out var vf,out var vn) || vf is null || vn<=0)break;
            bViewFrames.Add(new(vf.ApiName??"",vf.Fields??new Dictionary<string,object?>()));at+=vn;
        }
        // ApiWorldMapNtf.Castles[].Char.Id (MapCastle.Char = MapObject{Id, Type 3, Pos}) for the castle of A in B's view.
        var viewIds=bViewFrames.Concat(bPushed).Where(f=>f.Name=="ApiWorldMapNtf").SelectMany(f=>Walk(f.Fields))
            .Where(p=>p.Key=="Char" && p.Value is IReadOnlyDictionary<string,object?> ch && ch.GetValueOrDefault("Type") is int t && t==3 && ch.ContainsKey("Id"))
            .Select(p=>Convert.ToInt64(((IReadOnlyDictionary<string,object?>)p.Value!)["Id"])).ToHashSet();
        Check(viewIds.Contains(c1.CharId) && c1.CharId==1_000_001,"viewer-1004-view-announces-castle-a-as-char-id "+c1.CharId+" (castles in view: "+viewIds.Count+")");
        VersionedProtocolAdapter.GatewayFrame Use(int emoji,long target)=>Req("ApiEmojiUseReq",new(){["EmojiId"]=emoji,["CharId"]=target});
        bool IsEmoji(Decoded f,int emoji,long target)=>f.Name=="ApiMapEmojiNtf" &&
            Convert.ToInt32(f.Fields["EmojiId"])==emoji && Convert.ToInt64(f.Fields["CharId"])==target &&
            Convert.ToInt64(f.Fields["Sender"])==1_000_001 && Convert.ToInt32(f.Fields["NeedFilter"])==0;
        bool Got(WorldMapSession s,int emoji,long target)=>Drain(protocol,s).Any(f=>IsEmoji(f,emoji,target));
        // fix/emoji-display: the sender's MapEmojiNtf is part of the direct reply, before the CommAck.
        var use=a.UseEmoji(Use(13,c1.CharId));var own=Decode(use.Reply,"use-world");
        Check(own.Count==2 && IsEmoji(own[0],13,c1.CharId) && Comm(own[1],932,1),"use-world-own-ntf-then-commack-in-reply");
        Check(use.Code==1 && use.InRegistry && use.Others==1 && use.EmojiId==13 && use.Target==c1.CharId,"use-world-result-for-log");
        Check(Drain(protocol,a).Count==0,"use-world-sender-not-pushed-twice");
        Check(Got(b,13,c1.CharId),"use-world-viewer-gets-emoji");
        b.UpdateView(View(c1.X>3600?500:6500,c1.Y>3600?500:6500));Drain(protocol,b);
        var use2=a.UseEmoji(Use(1,c1.CharId));
        Check(IsEmoji(Decode(use2.Reply,"use-world-2")[0],1,c1.CharId) && use2.Others==0 && !Got(b,1,c1.CharId),"use-world-viewer-elsewhere-gets-nothing");
        // A target outside the registry: only the sender's reply carries the notification.
        var loose=a.UseEmoji(Use(7,2));
        Check(IsEmoji(Decode(loose.Reply,"use-loose")[0],7,2) && !loose.InRegistry && loose.Others==0,"use-world-unregistered-target-sender-only");
        Check(Comm(Decode(a.UseEmoji(Use(100,c1.CharId)).Reply,"use-locked").Single(),932,503) && Drain(protocol,a).Count==0 && Drain(protocol,b).Count==0,"use-world-not-owned-invalid-no-broadcast");
        Check(Comm(Decode(a.UseEmoji(Use(1,0)).Reply,"use-no-target").Single(),932,4),"use-world-missing-target-bad-param");
        // core-100: the own castle carries the full home stock in Troop.Units (TrainingHandler.OnMyCastleTroopChanged removes every
        // unit missing there from the barracks list); foreign castles never show another player's troops.
        List<Dictionary<string,object?>> CastleUnits(byte[] view,long castleId)
        {
            var units=new List<Dictionary<string,object?>>();
            for(var at=0;at<view.Length;)
            {
                if(!protocol.TryDecodeFrame(view.AsSpan(at),out var vf,out var vn) || vf is null || vn<=0)break;at+=vn;
                if(vf.ApiName!="ApiWorldMapNtf" || vf.Fields?.GetValueOrDefault("Castles") is not IEnumerable castles)continue;
                foreach(var c in castles.OfType<IReadOnlyDictionary<string,object?>>())
                    if(c.GetValueOrDefault("Char") is IReadOnlyDictionary<string,object?> ch && Convert.ToInt64(ch["Id"])==castleId &&
                       c.GetValueOrDefault("Troop") is IReadOnlyDictionary<string,object?> tr && tr.GetValueOrDefault("Units") is IEnumerable us)
                        units.AddRange(us.OfType<IReadOnlyDictionary<string,object?>>().Select(u=>u.ToDictionary(p=>p.Key,p=>p.Value)));
            }
            return units;
        }
        world.HomeUnits=c=>c==1?[(1,2134L),(5,12L)]:[(1,7L)];
        var aOwn=CastleUnits(a.UpdateView(View(c1.X,c1.Y)),c1.CharId);
        Check(aOwn.Any(u=>Convert.ToInt32(u["UnitId"])==5 && Convert.ToInt64(u["Count"])==12) && aOwn.Any(u=>Convert.ToInt32(u["UnitId"])==1 && Convert.ToInt64(u["Count"])==2134),
            "own-castle-troop-units-carry-full-home-stock (T2 12)");
        Check(!CastleUnits(b.UpdateView(View(c1.X,c1.Y)),c1.CharId).Any(u=>Convert.ToInt32(u["UnitId"])==5),"foreign-castle-shows-no-home-units-of-the-owner");
        world.HomeUnits=null;
        using(var homeData=NpgsqlDataSource.Create(connection))
        {
            var real=Rok.TrainingV105.LocalTroopTraining.HomeUnits(homeData,1);
            using var homeDb=homeData.OpenConnection();
            using var armiesCmd=new NpgsqlCommand("SELECT coalesce(sum(unit_count),0)::bigint FROM armies WHERE character_id=1 AND unit_id=1",homeDb);
            var armies=Convert.ToInt64(armiesCmd.ExecuteScalar());
            Check(real.Any(u=>u.Unit==1 && u.Count>=armies) && real.Select(u=>u.Unit).Distinct().Count()==real.Count,
                "home-units-provider-reads-the-1234-sources, one entry per unit ("+string.Join(",",real.Select(u=>u.Unit+"x"+u.Count))+")");
        }
        world.Close(a);world.Close(b);
        // core-100 test aid emoji.testShowSeconds: LastTick of every emote element (the receiver's display time) only when set.
        var configured=LocalClientRules.Emoji;
        var emojiOne=LocalEmojiCatalog.Find(1)!;
        Check(configured is {TestShowSeconds:null} && Convert.ToInt64(LocalEmojiCatalog.Elem(emojiOne,true)["LastTick"])==emojiOne.LastTime*1000L,"elem-lasttick-original-without-test-aid");
        LocalClientRules.Emoji=configured with{TestShowSeconds=30};
        try{Check(Convert.ToInt64(LocalEmojiCatalog.Elem(emojiOne,true)["LastTick"])==30_000L,"elem-lasttick-test-aid-30s");}
        finally{LocalClientRules.Emoji=configured;}
        using(var aid=JsonDocument.Parse("{\"emoji\":{\"enabled\":true,\"revision\":\"local-emoji-v1\",\"defaultSlots\":{\"graph\":[1,2,3,4,5,6],\"text\":[7,8,9,10,11,12]},\"testShowSeconds\":30}}"))
            Check(LocalEmojiCatalog.Parse(aid.RootElement) is {TestShowSeconds:30},"rules-test-show-seconds-parsed");
        Console.WriteLine("EMOJI_COMPONENT_CHECKS_PASSED="+_passed);
    }

    private static List<Decoded> Drain(VersionedProtocolAdapter protocol,WorldMapSession session)
    {
        var list=new List<Decoded>();
        while(session.Outbox.TryRead(out var bytes))
            for(var offset=0;offset<bytes.Length;)
            {
                if(!protocol.TryDecodeFrame(bytes.AsSpan(offset),out var frame,out var used) || frame is null || used<=0)throw new InvalidDataException("Undecodable world frame");
                list.Add(new(frame.ApiName??"",frame.Fields??new Dictionary<string,object?>()));offset+=used;
            }
        return list;
    }
    private static VersionedProtocolAdapter.GatewayFrame View(double x,double y)=>new(1004,"ApiUpdateViewReq",
        new Dictionary<string,object?>{["Pos"]=new Dictionary<string,object?>{["X"]=(float)x,["Y"]=(float)y},["Level"]=1});

    // Schema-required fields (recursive), as in LocalIdleRequestComponentChecks.
    private sealed class Required
    {
        private readonly Dictionary<string,List<(string Name,string Type,string Label)>> _messages=new(StringComparer.Ordinal);
        public static Required Load(string path,out Dictionary<string,string?> apiMessages)
        {
            var r=new Required();
            using var doc=JsonDocument.Parse(File.ReadAllBytes(path));
            foreach(var m in doc.RootElement.GetProperty("messages").EnumerateObject())
                r._messages[m.Name]=m.Value.EnumerateArray().Select(f=>(f.GetProperty("name").GetString()!,f.GetProperty("type").GetString()!,f.GetProperty("label").GetString()!)).ToList();
            apiMessages=doc.RootElement.GetProperty("apiMessages").EnumerateObject().ToDictionary(p=>p.Name,p=>p.Value.ValueKind==JsonValueKind.String?p.Value.GetString():null);
            return r;
        }
        public List<string> Missing(string message,IReadOnlyDictionary<string,object?> values,string prefix="")
        {
            var missing=new List<string>();
            if(!_messages.TryGetValue(message,out var fields))return missing;
            foreach(var (name,type,label) in fields)
            {
                var present=values.TryGetValue(name,out var v) && v is not null;
                if(label=="required" && !present){missing.Add(prefix+name);continue;}
                if(!present || !type.StartsWith('.') || !_messages.ContainsKey(type[1..]))continue;
                if(v is IReadOnlyDictionary<string,object?> one)missing.AddRange(Missing(type[1..],one,prefix+name+"."));
                else if(v is IEnumerable many and not string)
                    foreach(var item in many.OfType<IReadOnlyDictionary<string,object?>>())missing.AddRange(Missing(type[1..],item,prefix+name+"[]."));
            }
            return missing;
        }
    }
}
